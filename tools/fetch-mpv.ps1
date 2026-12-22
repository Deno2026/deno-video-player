#requires -Version 5.1
<#
.SYNOPSIS
  Fetches mpv.exe into runtime\mpv\ for Deno Video Player.

.DESCRIPTION
  Downloads the mpv build published with Deno Video Player releases
  (upstream mpv plus tools\mpv-patches, verified against a pinned SHA-256),
  extracts it, and keeps mpv.exe (and any sibling DLLs) under runtime\mpv\.
  If that build cannot be installed, it falls back to the latest x86_64
  community build from zhongfly/mpv-winbuild, unless -DenoBuildOnly is set.

  mpv itself is GPLv2+ / LGPLv2.1+. See tools\mpv-patches\README.md for the
  patch and the exact sources of the Deno build.

.NOTES
  Run from PowerShell:
      pwsh -ExecutionPolicy Bypass -File .\tools\fetch-mpv.ps1
  or:
      powershell -ExecutionPolicy Bypass -File .\tools\fetch-mpv.ps1
#>

[CmdletBinding()]
param(
    [string]$Owner = "zhongfly",
    [string]$Repo  = "mpv-winbuild",
    [string]$Dest  = "",
    [string]$Match = "mpv-x86_64-(?!.*v3-).*\.7z$",
    [string]$DenoBuildUrl = "https://github.com/Deno2026/deno-video-player/releases/download/v0.5.5/mpv-deno-x86_64-v0.42.0-298-g98a00b207.7z",
    [string]$DenoBuildSha256 = "4f3879d26eb679a6cf9836192fc280a3cfe75ff0345770cd5c9daab62c0b3000",
    [switch]$DenoBuildOnly,  # fail instead of falling back to the community build
    [switch]$SkipIfExists  # skip download if mpv.exe already exists in Dest
)

$ErrorActionPreference = "Stop"

# The app reads redirected output as UTF-8; Windows PowerShell writes the system code page by default.
if ([Console]::IsOutputRedirected) { [Console]::OutputEncoding = New-Object System.Text.UTF8Encoding $false }

# $PSScriptRoot is empty when this file is dot-sourced before -File runs.
# Resolve it ourselves so default Dest works in every shell.
if ([string]::IsNullOrWhiteSpace($PSScriptRoot)) {
    $scriptRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
} else {
    $scriptRoot = $PSScriptRoot
}
if ([string]::IsNullOrWhiteSpace($Dest)) {
    $Dest = Join-Path $scriptRoot "..\runtime\mpv"
}

# Make Dest absolute.
$destParent = Split-Path $Dest -Parent
if (-not (Test-Path -LiteralPath $destParent)) { New-Item -ItemType Directory -Path $destParent -Force | Out-Null }
$Dest = (Resolve-Path -LiteralPath $destParent).ProviderPath + "\" + (Split-Path $Dest -Leaf)
New-Item -ItemType Directory -Path $Dest -Force | Out-Null

# Downloads and extraction stay inside Dest so a run that was killed leaves nothing
# in %TEMP%; the next run starts by clearing whatever an interrupted run left here.
$work = Join-Path $Dest ".fetch-work"
Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue

function Find-7Zip {
    # 우선순위: 1) tools/7zr.exe (번들된 standalone, 사용자 7-Zip 설치 불필요)
    #         2) system 7-Zip
    $candidates = @(
        (Join-Path $scriptRoot "7zr.exe"),
        "$env:ProgramFiles\7-Zip\7z.exe",
        "${env:ProgramFiles(x86)}\7-Zip\7z.exe",
        (Get-Command 7z -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Source)
    ) | Where-Object { $_ -and (Test-Path -LiteralPath $_) }
    return $candidates | Select-Object -First 1
}

function Install-FileAtomically([string]$Source, [string]$Destination) {
    $dir = Split-Path $Destination -Parent
    New-Item -ItemType Directory -Path $dir -Force | Out-Null
    # $work is on the same volume and is cleared by the next run if this one is killed mid-copy.
    $temp = Join-Path $work ([IO.Path]::GetFileName($Destination) + '.' + [Guid]::NewGuid().ToString('N') + '.tmp')
    $backup = $temp + '.bak'
    try {
        Copy-Item -LiteralPath $Source -Destination $temp -Force
        if (Test-Path -LiteralPath $Destination) {
            [IO.File]::Replace($temp, $Destination, $backup, $true)
            Remove-Item -LiteralPath $backup -Force -ErrorAction SilentlyContinue
        } else {
            Move-Item -LiteralPath $temp -Destination $Destination
        }
    } finally {
        Remove-Item -LiteralPath $temp -Force -ErrorAction SilentlyContinue
        Remove-Item -LiteralPath $backup -Force -ErrorAction SilentlyContinue
    }
}

function Get-GitHubAssetSha256($Asset) {
    $digest = [string]$Asset.digest
    if ([string]::IsNullOrWhiteSpace($digest) -or -not $digest.StartsWith('sha256:')) {
        throw "GitHub did not provide a SHA-256 digest for $($Asset.name). Existing runtime was left unchanged."
    }
    return $digest.Substring('sha256:'.Length)
}

function Assert-Sha256([string]$Name, [string]$Path, [string]$Expected) {
    $actual = (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToUpperInvariant()
    if ($actual -ne $Expected.ToUpperInvariant()) {
        throw "SHA-256 verification failed for $Name. Existing runtime was left unchanged."
    }
    Write-Host ">>> SHA-256 verified." -ForegroundColor DarkGreen
}

function Test-MpvExecutable([string]$Path) {
    $process = New-Object System.Diagnostics.Process
    try {
        $process.StartInfo = New-Object System.Diagnostics.ProcessStartInfo
        $process.StartInfo.FileName = $Path
        $process.StartInfo.Arguments = '--version'
        $process.StartInfo.UseShellExecute = $false
        $process.StartInfo.CreateNoWindow = $true
        $process.StartInfo.RedirectStandardOutput = $true
        $process.StartInfo.RedirectStandardError = $true
        if (-not $process.Start()) { return $false }
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        if (-not $process.WaitForExit(15000)) {
            try { $process.Kill() } catch {}
            return $false
        }
        $text = ([string]$stdout.Result + [string]$stderr.Result).Trim()
        if ($text.Length -gt 0) { Write-Host (($text -split '\r?\n')[0]) }
        return $process.ExitCode -eq 0
    } catch {
        return $false
    } finally {
        $process.Dispose()
    }
}

$existingMpv = Join-Path $Dest "mpv.exe"
if ($SkipIfExists -and (Test-Path -LiteralPath $existingMpv)) {
    if (Test-MpvExecutable $existingMpv) {
        Write-Host ">>> Valid mpv.exe already at $existingMpv - skipping download." -ForegroundColor Yellow
        exit 0
    }
    Write-Warning "Existing mpv.exe failed validation. Downloading a clean replacement."
}

function Get-LatestReleaseAssetFromWeb([string]$Owner, [string]$Repo, [string]$Match, $Headers) {
    # github.com release pages are not covered by the unauthenticated REST API quota (60/hour per IP).
    $latest = Invoke-WebRequest -UseBasicParsing -Method Head -Headers $Headers -Uri "https://github.com/$Owner/$Repo/releases/latest"
    $finalUri = $latest.BaseResponse.ResponseUri
    if (-not $finalUri) { $finalUri = $latest.BaseResponse.RequestMessage.RequestUri }
    $tagPage = [regex]::Match($finalUri.AbsoluteUri, '^(?<repo>https://github\.com/[^/]+/[^/]+)/releases/tag/(?<tag>[^/?#]+)')
    if (-not $tagPage.Success) { throw "Unexpected latest release address: $($finalUri.AbsoluteUri)" }
    $html = [string](Invoke-WebRequest -UseBasicParsing -Headers $Headers -Uri "$($tagPage.Groups['repo'].Value)/releases/expanded_assets/$($tagPage.Groups['tag'].Value)").Content

    foreach ($link in [regex]::Matches($html, 'href="(?<path>/[^"]+/releases/download/[^"/]+/(?<name>[^"/]+))"')) {
        $name = [Uri]::UnescapeDataString($link.Groups['name'].Value)
        if ($name -notmatch $Match) { continue }
        $digestPattern = 'digest for ' + [regex]::Escape($name) + '"[^>]*?value="(?<digest>sha256:[0-9a-fA-F]{64})"'
        $digest = [regex]::Match($html, $digestPattern)
        if (-not $digest.Success) { throw "The release page lists no SHA-256 digest for $name." }
        return [pscustomobject]@{
            name = $name
            browser_download_url = 'https://github.com' + $link.Groups['path'].Value
            digest = $digest.Groups['digest'].Value
        }
    }
    return $null
}

function Get-LatestReleaseAsset([string]$Owner, [string]$Repo, [string]$Match, $Headers) {
    try {
        $asset = Get-LatestReleaseAssetFromWeb $Owner $Repo $Match $Headers
        if ($asset) { return $asset }
        Write-Warning "Release page lists no asset matching the pattern; trying the GitHub API."
    } catch {
        Write-Warning "Release page lookup failed ($($_.Exception.Message)); trying the GitHub API."
    }
    $rel = Invoke-RestMethod -Headers $Headers -Uri "https://api.github.com/repos/$Owner/$Repo/releases/latest"
    return $rel.assets | Where-Object { $_.name -match $Match } | Select-Object -First 1
}

# Invoke-WebRequest in Windows PowerShell 5.1 can wait forever on a stalled body,
# which would use up the app's whole wait before the fallback could run.
function Save-Url([string]$Url, [string]$Path, [int]$TimeoutSec) {
    $uri = [Uri]$Url
    if ($uri.IsFile) {
        Copy-Item -LiteralPath $uri.LocalPath -Destination $Path
        return
    }
    Add-Type -AssemblyName System.Net.Http
    $client = New-Object System.Net.Http.HttpClient
    try {
        $client.Timeout = [TimeSpan]::FromSeconds($TimeoutSec)
        $client.DefaultRequestHeaders.UserAgent.ParseAdd("DenoVideoPlayer-mpv-fetch")
        $response = $client.GetAsync($Url).GetAwaiter().GetResult()
        [void]$response.EnsureSuccessStatusCode()
        [IO.File]::WriteAllBytes($Path, $response.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult())
    } finally {
        $client.Dispose()
    }
}

function Install-MpvArchive([string]$Name, [string]$Url, [string]$Sha256) {
    New-Item -ItemType Directory -Path $work -Force | Out-Null
    $tmp7z = Join-Path $work (([Guid]::NewGuid().ToString("N")) + "-" + $Name)
    $extractDir = $null
    try {
        Write-Host ">>> Downloading $Name ..." -ForegroundColor Cyan
        Save-Url $Url $tmp7z 300
        Assert-Sha256 $Name $tmp7z $Sha256

        $sz = Find-7Zip
        if (-not $sz) {
            throw "7-Zip not found (bundled tools\7zr.exe is missing). Existing runtime was left unchanged."
        }

        $extractDir = Join-Path $work ("extract-" + [Guid]::NewGuid().ToString("N").Substring(0,8))
        New-Item -ItemType Directory -Path $extractDir -Force | Out-Null
        Write-Host ">>> Extracting with 7-Zip ..." -ForegroundColor Cyan
        & $sz x -y "-o$extractDir" $tmp7z | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "7-Zip extraction failed with exit code $LASTEXITCODE" }

        $exe = Get-ChildItem -LiteralPath $extractDir -Recurse -Filter "mpv.exe" | Select-Object -First 1
        if (-not $exe) {
            throw "mpv.exe not found inside extracted archive. Existing runtime was left unchanged."
        }

        if (-not (Test-MpvExecutable $exe.FullName)) {
            throw "Downloaded mpv.exe failed its version check. Existing runtime was left unchanged."
        }

        # Sibling DLLs first, executable last. A valid final mpv.exe is the ready marker.
        $exeDir = Split-Path $exe.FullName -Parent
        Get-ChildItem -LiteralPath $exeDir -Filter "*.dll" -ErrorAction SilentlyContinue | ForEach-Object {
            Install-FileAtomically $_.FullName (Join-Path $Dest $_.Name)
        }
        Install-FileAtomically $exe.FullName (Join-Path $Dest "mpv.exe")

        Write-Host ""
        Write-Host ">>> Done. Installed at: $Dest\mpv.exe" -ForegroundColor Green
        if (-not (Test-MpvExecutable (Join-Path $Dest "mpv.exe"))) {
            throw "Installed mpv.exe failed its version check."
        }
    }
    finally {
        Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue
    }
}

$headers = @{ "User-Agent" = "DenoVideoPlayer-mpv-fetch" }
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

try {
    Write-Host ">>> Resolving latest mpv build for Deno Video Player ..." -ForegroundColor Cyan
    $denoName = [Uri]::UnescapeDataString(([Uri]$DenoBuildUrl).Segments[-1])
    Install-MpvArchive $denoName $DenoBuildUrl $DenoBuildSha256
} catch {
    if ($DenoBuildOnly) { throw }
    Write-Warning "The Deno mpv build could not be installed ($($_.Exception.Message)); using the community build."

    Write-Host ">>> Resolving latest mpv release from $Owner/$Repo ..." -ForegroundColor Cyan
    $asset = Get-LatestReleaseAsset $Owner $Repo $Match $headers
    if (-not $asset) {
        Write-Error "No matching asset (pattern: $Match). Grab mpv manually from https://mpv.io/installation/ and place mpv.exe under $Dest"
        exit 1
    }
    Install-MpvArchive $asset.name $asset.browser_download_url (Get-GitHubAssetSha256 $asset)
}
