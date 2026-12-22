#requires -Version 5.1
<#
.SYNOPSIS
  Registers Deno Video Player with Windows so the user can:
    - Right-click any media file -> Open with -> Deno Video Player
    - Set Deno Video Player as the default app for chosen extensions
    - Launch from Desktop shortcut and Start Menu

  All registration is HKCU-only (per-user). No UAC, no admin needed.

.DESCRIPTION
  Run once after `dotnet publish` (or after `dotnet build`). The script:
    1. Resolves the path to DenoVideoPlayer.exe (-ExePath optional override)
    2. Registers HKCU\Software\Classes\Applications\DenoVideoPlayer.exe
       with SupportedTypes for video/audio extensions so the EXE
       shows up under Explorer's "Open with" menu
    3. Adds type-specific Deno Video Player ProgIDs to video/audio
       HKCU\...\OpenWithProgids so Windows offers it in the "Open with"
       dialog without making audio look like video. Images stay opt-in from
       the app Settings screen.
    4. Creates a Desktop shortcut
    5. Creates a Start Menu shortcut

.PARAMETER ExePath
  Absolute path to DenoVideoPlayer.exe. If omitted, auto-detected.

.PARAMETER NoDesktop
  Skip Desktop shortcut.

.PARAMETER NoStartMenu
  Skip Start Menu shortcut.

.PARAMETER Uninstall
  Remove the registrations and shortcuts that point at this copy.

.PARAMETER RegistryRoot
  Tests only. An HKCU subkey that stands in for HKCU.

.PARAMETER FolderRoot
  Tests only. A folder whose Desktop, Programs and AppData subfolders stand in
  for the user's Desktop, Start Menu and %APPDATA%.

.EXAMPLE
  pwsh -ExecutionPolicy Bypass -File .\tools\install.ps1
  pwsh -ExecutionPolicy Bypass -File .\tools\install.ps1 -Uninstall
#>

[CmdletBinding(DefaultParameterSetName = 'User')]
param(
    [Parameter(Position = 0)]
    [string]$ExePath,
    [switch]$NoDesktop,
    [switch]$NoStartMenu,
    [switch]$Uninstall,
    [Parameter(Mandatory = $true, ParameterSetName = 'Isolated')]
    [string]$RegistryRoot,
    [Parameter(Mandatory = $true, ParameterSetName = 'Isolated')]
    [string]$FolderRoot
)

$ErrorActionPreference = "Stop"

# Resolve script root robustly.
if ([string]::IsNullOrWhiteSpace($PSScriptRoot)) {
    $scriptRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
} else {
    $scriptRoot = $PSScriptRoot
}
# -LiteralPath everywhere: a folder name such as "Player [1]" is not a wildcard pattern.
$repoRoot = (Resolve-Path -LiteralPath (Join-Path $scriptRoot "..")).ProviderPath

if ($RegistryRoot) {
    $RegistryPrefix = $RegistryRoot.TrimEnd('\') + '\'
    $DesktopDir  = Join-Path $FolderRoot 'Desktop'
    $ProgramsDir = Join-Path $FolderRoot 'Programs'
    $AppDataDir  = Join-Path $FolderRoot 'AppData'
} else {
    $RegistryPrefix = ''
    $DesktopDir  = [Environment]::GetFolderPath('Desktop')
    $ProgramsDir = [Environment]::GetFolderPath('Programs')
    $AppDataDir  = [Environment]::GetFolderPath('ApplicationData')
}
$HkcuDrive = "HKCU:\$RegistryPrefix"

$VideoExt = @('.mp4','.mkv','.mov','.webm','.avi','.m4v','.ts','.mts','.m2ts','.wmv','.flv','.3gp')
$AudioExt = @('.mp3','.wav','.flac','.aac','.m4a','.mka','.ogg','.opus','.wma','.alac')
$ImageExt = @('.jpg','.jpeg','.png','.webp','.bmp','.gif')
$DefaultExt = $VideoExt + $AudioExt
$AllExt   = $VideoExt + $AudioExt + $ImageExt
$VideoProgId = 'DenoVideoPlayer.Video'
$AudioProgId = 'DenoVideoPlayer.Audio'
$ImageProgId = 'DenoVideoPlayer.Image'
$CompatibilityProgId = 'DenoVideoPlayer.Media'
$LegacyProgId = 'DenoPlayer.Media'
$CurrentProgIds = @($VideoProgId, $AudioProgId, $ImageProgId)

$AppRegKey  = "${HkcuDrive}Software\Classes\Applications\DenoVideoPlayer.exe"
$LegacyAppRegKey = "${HkcuDrive}Software\Classes\Applications\DenoPlayer.exe"
$DesktopLnk = Join-Path $DesktopDir 'Deno Video Player.lnk'
$StartMenuLnk = Join-Path $ProgramsDir 'Deno Video Player.lnk'
$LegacyDesktopLnk = Join-Path $DesktopDir 'Deno Player.lnk'
$LegacyStartMenuLnk = Join-Path $ProgramsDir 'Deno Player.lnk'

$ExeCandidates = @(
    (Join-Path $repoRoot 'publish\DenoVideoPlayer-win-x64\DenoVideoPlayer.exe'),
    (Join-Path $repoRoot 'publish\DenoVideoPlayer-win-x64-fxdep\DenoVideoPlayer.exe'),
    (Join-Path $repoRoot 'bin\x64\Release\net8.0-windows\win-x64\publish\DenoVideoPlayer.exe'),
    (Join-Path $repoRoot 'bin\x64\Release\net8.0-windows\DenoVideoPlayer.exe'),
    (Join-Path $repoRoot 'bin\x64\Debug\net8.0-windows\DenoVideoPlayer.exe'),
    (Join-Path $repoRoot 'bin\Release\net8.0-windows\win-x64\publish\DenoVideoPlayer.exe'),
    (Join-Path $repoRoot 'bin\Release\net8.0-windows\publish\DenoVideoPlayer.exe'),
    (Join-Path $repoRoot 'bin\Release\net8.0-windows\DenoVideoPlayer.exe'),
    (Join-Path $repoRoot 'bin\Debug\net8.0-windows\DenoVideoPlayer.exe'),
    (Join-Path $repoRoot 'DenoVideoPlayer.exe')
)

function Find-Exe {
    if ($ExePath) {
        if (-not (Test-Path -LiteralPath $ExePath)) { throw "ExePath not found: $ExePath" }
        return (Resolve-Path -LiteralPath $ExePath).ProviderPath
    }
    foreach ($c in $ExeCandidates) {
        if (Test-Path -LiteralPath $c) { return (Resolve-Path -LiteralPath $c).ProviderPath }
    }
    throw "DenoVideoPlayer.exe not found. Build first: `dotnet build -c Release`. Or pass -ExePath."
}

# The app saves the file types chosen in Settings (AppSettings.RegisteredExtensions), so a
# re-run keeps that choice. An empty list is a choice too.
function Get-SelectedExtensions {
    foreach ($folder in 'DenoVideoPlayer', 'DenoPlayer') {
        $path = Join-Path $AppDataDir "$folder\settings.json"
        try {
            if (-not (Test-Path -LiteralPath $path)) { continue }
            $saved = (Get-Content -LiteralPath $path -Raw -Encoding UTF8 | ConvertFrom-Json).registeredExtensions
            if ($saved -isnot [array]) { break }
            $chosen = @($saved | ForEach-Object { '.' + ([string]$_).Trim().TrimStart('.') })
            return @($AllExt | Where-Object { $chosen -contains $_ })
        } catch {
            Write-Warning "Could not read $path; registering the default file types."
            break
        }
    }
    return $DefaultExt
}

function New-Shortcut([string]$target, [string]$lnk, [string]$workdir, [string]$desc) {
    $wsh = New-Object -ComObject WScript.Shell
    $sc = $wsh.CreateShortcut($lnk)
    $sc.TargetPath       = $target
    $sc.WorkingDirectory = $workdir
    $sc.Description      = $desc
    $sc.IconLocation     = "$target,0"
    $sc.Save()
}

function Get-ProgIdForExtension([string]$ext) {
    $normalized = $ext.Trim().ToLowerInvariant()
    if ($VideoExt -contains $normalized) { return $VideoProgId }
    if ($AudioExt -contains $normalized) { return $AudioProgId }
    if ($ImageExt -contains $normalized) { return $ImageProgId }
    return $CompatibilityProgId
}

function Get-IconReference([string]$exe, [string]$relativeIconPath) {
    $work = Split-Path $exe -Parent
    $iconPath = Join-Path $work $relativeIconPath
    if (Test-Path -LiteralPath $iconPath) { return ('"' + $iconPath + '",0') }
    return ('"' + $exe + '",0')
}

function Register-ProgId(
    [string]$progId,
    [string]$typeName,
    [string]$friendlyTypeName,
    [string]$iconReference,
    [string]$exe,
    [bool]$hideFromOpenWith = $false
) {
    $progIdKey = "${HkcuDrive}Software\Classes\$progId"
    if (-not (Test-Path $progIdKey)) {
        New-Item -Path $progIdKey -Force | Out-Null
    }
    if ($hideFromOpenWith) {
        New-ItemProperty -Path $progIdKey -Name 'NoOpenWith' -Value '' -PropertyType String -Force | Out-Null
    } else {
        Remove-ItemProperty -Path $progIdKey -Name 'NoOpenWith' -ErrorAction SilentlyContinue
    }
    Set-ItemProperty -Path $progIdKey `
        -Name '(Default)' -Value $typeName -Force
    Set-ItemProperty -Path $progIdKey `
        -Name 'FriendlyTypeName' -Value $friendlyTypeName -Force
    if (-not (Test-Path "$progIdKey\DefaultIcon")) {
        New-Item -Path "$progIdKey\DefaultIcon" -Force | Out-Null
    }
    Set-ItemProperty -Path "$progIdKey\DefaultIcon" `
        -Name '(Default)' -Value $iconReference -Force
    if (-not (Test-Path "$progIdKey\shell\open\command")) {
        New-Item -Path "$progIdKey\shell\open\command" -Force | Out-Null
    }
    Set-ItemProperty -Path "$progIdKey\shell\open\command" `
        -Name '(Default)' -Value ('"' + $exe + '" "%1"') -Force
}

function Notify-AssociationChanged {
    if (-not ('DenoVideoPlayer.ShellNativeMethods' -as [type])) {
        Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
namespace DenoVideoPlayer {
    public static class ShellNativeMethods {
        [DllImport("shell32.dll")]
        public static extern void SHChangeNotify(uint eventId, uint flags, IntPtr item1, IntPtr item2);
    }
}
'@
    }
    [DenoVideoPlayer.ShellNativeMethods]::SHChangeNotify(0x08000000, 0, [IntPtr]::Zero, [IntPtr]::Zero)
}

function Install-DenoVideoPlayer {
    $exe = Find-Exe
    $work = Split-Path $exe -Parent
    Write-Host ">>> Registering Deno Video Player" -ForegroundColor Cyan
    Write-Host "    exe: $exe" -ForegroundColor DarkGray

    $registry = [Microsoft.Win32.Registry]::CurrentUser
    $openWithProg  = 'Applications\DenoVideoPlayer.exe'
    $capabilities  = 'Software\DenoVideoPlayer\Capabilities'
    $legacyProgId = $LegacyProgId
    $legacyOpenWithProg = 'Applications\DenoPlayer.exe'
    $legacyCapabilities = 'Software\DenoPlayer\Capabilities'
    $selected = @(Get-SelectedExtensions)

    Remove-Item -Path "$HkcuDrive$legacyCapabilities" -Recurse -Force -ErrorAction SilentlyContinue

    # 1) HKCU Application key — "Open with" menu / SupportedTypes
    if (-not (Test-Path $AppRegKey)) {
        New-Item -Path $AppRegKey -Force | Out-Null
    }
    Set-ItemProperty -Path $AppRegKey -Name 'FriendlyAppName' -Value 'Deno Video Player' -Force
    Remove-ItemProperty -Path $AppRegKey -Name 'NoOpenWith' -ErrorAction SilentlyContinue
    if (-not (Test-Path "$AppRegKey\shell\open\command")) {
        New-Item -Path "$AppRegKey\shell\open\command" -Force | Out-Null
    }
    Set-ItemProperty -Path "$AppRegKey\shell\open\command" -Name '(Default)' `
        -Value ('"' + $exe + '" "%1"') -Force
    Remove-Item -Path "$AppRegKey\SupportedTypes" -Recurse -Force -ErrorAction SilentlyContinue
    New-Item -Path "$AppRegKey\SupportedTypes" -Force | Out-Null
    foreach ($e in $selected) {
        Set-ItemProperty -Path "$AppRegKey\SupportedTypes" -Name $e -Value '' -Force
    }

    # Keep old choices working, but do not advertise the compatibility alias again.
    if (-not (Test-Path $LegacyAppRegKey)) {
        New-Item -Path $LegacyAppRegKey -Force | Out-Null
    }
    Set-ItemProperty -Path $LegacyAppRegKey -Name 'FriendlyAppName' -Value 'Deno Video Player' -Force
    New-ItemProperty -Path $LegacyAppRegKey -Name 'NoOpenWith' -Value '' -PropertyType String -Force | Out-Null
    if (-not (Test-Path "$LegacyAppRegKey\shell\open\command")) {
        New-Item -Path "$LegacyAppRegKey\shell\open\command" -Force | Out-Null
    }
    Set-ItemProperty -Path "$LegacyAppRegKey\shell\open\command" -Name '(Default)' `
        -Value ('"' + $exe + '" "%1"') -Force

    # 2) ProgIDs — required to be selectable as real default apps.
    # Split by media kind so Explorer fallback icons do not make audio look like video.
    Register-ProgId `
        -progId $VideoProgId `
        -typeName 'Deno Video Player Video File' `
        -friendlyTypeName 'Deno Video Player Video' `
        -iconReference (Get-IconReference $exe 'Assets\Icons\file-video.ico') `
        -exe $exe
    Register-ProgId `
        -progId $AudioProgId `
        -typeName 'Deno Video Player Audio File' `
        -friendlyTypeName 'Deno Video Player Audio' `
        -iconReference (Get-IconReference $exe 'Assets\Icons\file-audio.ico') `
        -exe $exe
    Register-ProgId `
        -progId $ImageProgId `
        -typeName 'Deno Video Player Image File' `
        -friendlyTypeName 'Deno Video Player Image' `
        -iconReference (Get-IconReference $exe 'Assets\Icons\file-image.ico') `
        -exe $exe
    Register-ProgId `
        -progId $CompatibilityProgId `
        -typeName 'Deno Video Player Media File' `
        -friendlyTypeName 'Deno Video Player Media' `
        -iconReference ('"' + $exe + '",0') `
        -exe $exe `
        -hideFromOpenWith $true
    Register-ProgId `
        -progId $LegacyProgId `
        -typeName 'Deno Video Player Media File' `
        -friendlyTypeName 'Deno Video Player Media' `
        -iconReference ('"' + $exe + '",0') `
        -exe $exe `
        -hideFromOpenWith $true

    # 3) Capabilities + RegisteredApplications — Settings "기본 앱"에 등장
    if (-not (Test-Path "$HkcuDrive$capabilities")) {
        New-Item -Path "$HkcuDrive$capabilities" -Force | Out-Null
    }
    Set-ItemProperty -Path "$HkcuDrive$capabilities" `
        -Name 'ApplicationName' -Value 'Deno Video Player' -Force
    Set-ItemProperty -Path "$HkcuDrive$capabilities" `
        -Name 'ApplicationDescription' `
        -Value 'Lightweight local media shell player (mpv backend)' -Force
    Set-ItemProperty -Path "$HkcuDrive$capabilities" `
        -Name 'ApplicationIcon' -Value ('"' + $exe + '",0') -Force

    Remove-Item -Path "$HkcuDrive$capabilities\FileAssociations" -Recurse -Force -ErrorAction SilentlyContinue
    New-Item -Path "$HkcuDrive$capabilities\FileAssociations" -Force | Out-Null
    foreach ($e in $selected) {
        Set-ItemProperty -Path "$HkcuDrive$capabilities\FileAssociations" `
            -Name $e -Value (Get-ProgIdForExtension $e) -Force
    }
    # Force on an existing registry key erases its contents, including other apps.
    $registeredKey = "${HkcuDrive}Software\RegisteredApplications"
    if (-not (Test-Path $registeredKey)) {
        New-Item -Path $registeredKey -Force | Out-Null
    }
    Remove-ItemProperty -Path $registeredKey `
        -Name 'Deno Player' -ErrorAction SilentlyContinue
    Set-ItemProperty -Path $registeredKey `
        -Name 'Deno Video Player' -Value $capabilities -Force

    # 4) Advertise only the media-kind ProgID per extension, preserving other apps.
    #    Use the .NET API to remove our old value names containing backslashes.
    foreach ($e in $AllExt) {
        $sub = $registry.CreateSubKey("${RegistryPrefix}Software\Classes\$e\OpenWithProgids", $true)
        try {
            $sub.DeleteValue($legacyProgId, $false)
            $sub.DeleteValue($legacyOpenWithProg, $false)
            $sub.DeleteValue($openWithProg, $false)
            foreach ($progId in $CurrentProgIds) {
                $sub.DeleteValue($progId, $false)
            }
            $sub.DeleteValue($CompatibilityProgId, $false)
            if ($selected -contains $e) {
                $sub.SetValue((Get-ProgIdForExtension $e), [byte[]]@(),
                              [Microsoft.Win32.RegistryValueKind]::None)
            }
        } finally { $sub.Close() }
    }

    # 5) Shortcuts
    if (-not $NoDesktop) {
        if (Test-Path -LiteralPath $LegacyDesktopLnk) { Remove-Item -LiteralPath $LegacyDesktopLnk -Force }
        New-Shortcut -target $exe -lnk $DesktopLnk -workdir $work -desc 'Deno Video Player — local media shell'
        Write-Host "    desktop:    $DesktopLnk" -ForegroundColor DarkGray
    }
    if (-not $NoStartMenu) {
        if (Test-Path -LiteralPath $LegacyStartMenuLnk) { Remove-Item -LiteralPath $LegacyStartMenuLnk -Force }
        New-Shortcut -target $exe -lnk $StartMenuLnk -workdir $work -desc 'Deno Video Player — local media shell'
        Write-Host "    start menu: $StartMenuLnk" -ForegroundColor DarkGray
    }

    if (-not $RegistryRoot) { Notify-AssociationChanged }

    Write-Host ">>> Done." -ForegroundColor Green
    Write-Host ""
    Write-Host "How to use:" -ForegroundColor Yellow
    Write-Host "  1) Double-click 'Deno Video Player' on the Desktop, or"
    Write-Host "  2) In Explorer, right-click a media file -> 'Open with' -> 'Deno Video Player'"
    Write-Host "  3) To make Deno Video Player the default for an extension, use Windows"
    Write-Host "     Settings -> Apps -> Default apps, or in 'Open with' dialog tick"
    Write-Host "     'Always use this app'."
}

function Test-OwnExecutable([string]$reference) {
    $executable = $reference.Trim()
    if ($executable.StartsWith('"')) {
        $end = $executable.IndexOf('"', 1)
        $executable = if ($end -lt 0) { $executable.Substring(1) } else { $executable.Substring(1, $end - 1) }
    }
    try { $full = [IO.Path]::GetFullPath($executable) } catch { return $false }
    $own = @(if ($ExePath) { $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($ExePath) } else { $ExeCandidates })
    # A copy updated in place may still be registered under the player's former file name.
    $own += $own | ForEach-Object { Join-Path (Split-Path $_ -Parent) 'DenoPlayer.exe' }
    # Both sides go through GetFullPath, which also expands 8.3 short names.
    return @($own | ForEach-Object { [IO.Path]::GetFullPath($_) }) -contains $full
}

# Same ownership rule as FileAssociationService.UnregisterApplicationCore: an entry that
# now points at another installation stays; a key without the value is our own leftover.
function Test-OwnRegistration([string]$subKey, [string]$valueName) {
    $key = [Microsoft.Win32.Registry]::CurrentUser.OpenSubKey("$RegistryPrefix$subKey")
    if ($null -eq $key) { return $true }
    try { $value = $key.GetValue($valueName) } finally { $key.Close() }
    if ($value -isnot [string]) { return $true }
    return Test-OwnExecutable $value
}

function Uninstall-DenoVideoPlayer {
    Write-Host ">>> Removing Deno Video Player registrations" -ForegroundColor Cyan
    $registry = [Microsoft.Win32.Registry]::CurrentUser

    # Decide ownership before anything is removed.
    $ownedProgIds = @($CurrentProgIds + $CompatibilityProgId + $LegacyProgId |
        Where-Object { Test-OwnRegistration "Software\Classes\$_\shell\open\command" '' })
    $ownsApp = Test-OwnRegistration 'Software\Classes\Applications\DenoVideoPlayer.exe\shell\open\command' ''
    $ownsLegacyApp = Test-OwnRegistration 'Software\Classes\Applications\DenoPlayer.exe\shell\open\command' ''
    $ownsCapabilities = Test-OwnRegistration 'Software\DenoVideoPlayer\Capabilities' 'ApplicationIcon'
    $ownsLegacyCapabilities = Test-OwnRegistration 'Software\DenoPlayer\Capabilities' 'ApplicationIcon'

    $openWithNames = $ownedProgIds
    $ownedKeys = @($ownedProgIds | ForEach-Object { "Software\Classes\$_" })
    if ($ownsApp) {
        $openWithNames += 'Applications\DenoVideoPlayer.exe'
        $ownedKeys += 'Software\Classes\Applications\DenoVideoPlayer.exe'
    }
    if ($ownsLegacyApp) {
        $openWithNames += 'Applications\DenoPlayer.exe'
        $ownedKeys += 'Software\Classes\Applications\DenoPlayer.exe'
    }

    foreach ($e in $AllExt) {
        $sub = $registry.OpenSubKey("${RegistryPrefix}Software\Classes\$e\OpenWithProgids", $true)
        if ($null -eq $sub) { continue }
        try {
            foreach ($name in $openWithNames) { $sub.DeleteValue($name, $false) }
        } finally { $sub.Close() }
    }

    $registered = $registry.OpenSubKey("${RegistryPrefix}Software\RegisteredApplications", $true)
    if ($registered) {
        try {
            if ($ownsCapabilities -and $registered.GetValue('Deno Video Player') -eq 'Software\DenoVideoPlayer\Capabilities') {
                $registered.DeleteValue('Deno Video Player', $false)
            }
            if ($ownsLegacyCapabilities -and $registered.GetValue('Deno Player') -eq 'Software\DenoPlayer\Capabilities') {
                $registered.DeleteValue('Deno Player', $false)
            }
        } finally { $registered.Close() }
    }
    if ($ownsCapabilities) { $ownedKeys += 'Software\DenoVideoPlayer\Capabilities' }
    if ($ownsLegacyCapabilities) { $ownedKeys += 'Software\DenoPlayer\Capabilities' }

    foreach ($path in $ownedKeys) {
        if (Test-Path "$HkcuDrive$path") {
            $registry.DeleteSubKeyTree("$RegistryPrefix$path", $false)
            Write-Host "    removed $path" -ForegroundColor DarkGray
        }
    }
    foreach ($path in 'Software\DenoVideoPlayer', 'Software\DenoPlayer') {
        $key = $registry.OpenSubKey("$RegistryPrefix$path")
        if ($null -eq $key) { continue }
        $empty = $key.SubKeyCount -eq 0 -and $key.ValueCount -eq 0
        $key.Close()
        if ($empty) { $registry.DeleteSubKey("$RegistryPrefix$path", $false) }
    }

    $shell = New-Object -ComObject WScript.Shell
    foreach ($lnk in $DesktopLnk, $StartMenuLnk, $LegacyDesktopLnk, $LegacyStartMenuLnk) {
        if ((Test-Path -LiteralPath $lnk) -and (Test-OwnExecutable $shell.CreateShortcut($lnk).TargetPath)) {
            Remove-Item -LiteralPath $lnk -Force
        }
    }
    if (-not $RegistryRoot) { Notify-AssociationChanged }
    Write-Host ">>> Done." -ForegroundColor Green
    Write-Host "Note: file associations that were explicitly set as 'Always use this app'"
    Write-Host "      live under HKCU\\Software\\Microsoft\\Windows\\CurrentVersion\\Explorer\\FileExts\\<ext>\\UserChoice"
    Write-Host "      and Windows protects them. Change them via Settings -> Apps -> Default apps."
}

if ($Uninstall) { Uninstall-DenoVideoPlayer } else { Install-DenoVideoPlayer }
