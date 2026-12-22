#requires -Version 5.1
<#
.SYNOPSIS
  Fetches ffmpeg.exe into runtime\ffmpeg\ for Deno Video Player's trim feature.

.DESCRIPTION
  Downloads a static Windows x64 ffmpeg build from BtbN/FFmpeg-Builds
  (LGPL/GPL static binaries; download size varies and can be hundreds of MB). Used by the in-app
  trim feature (lossless stream copy, no re-encode).

  ffmpeg is LGPLv2.1+/GPLv2+. This repo does NOT redistribute ffmpeg;
  this script only automates the download the user could do manually.

.NOTES
  Run from PowerShell:
      pwsh -ExecutionPolicy Bypass -File .\tools\fetch-ffmpeg.ps1
  or:
      powershell -ExecutionPolicy Bypass -File .\tools\fetch-ffmpeg.ps1
#>

[CmdletBinding()]
param(
    [string]$Owner = "BtbN",
    [string]$Repo  = "FFmpeg-Builds",
    [string]$Dest  = "",
    # Static + LGPL (no encoder restrictions for trim use case)
    [string]$Match = "ffmpeg-master-latest-win64-lgpl\.zip$",
    [switch]$SkipIfExists
)

$ErrorActionPreference = "Stop"

# The app reads redirected output as UTF-8; Windows PowerShell writes the system code page by default.
if ([Console]::IsOutputRedirected) { [Console]::OutputEncoding = New-Object System.Text.UTF8Encoding $false }

if ([string]::IsNullOrWhiteSpace($PSScriptRoot)) {
    $scriptRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
} else {
    $scriptRoot = $PSScriptRoot
}
if ([string]::IsNullOrWhiteSpace($Dest)) {
    $Dest = Join-Path $scriptRoot "..\runtime\ffmpeg"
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

function Assert-GitHubAssetDigest($Asset, [string]$Path) {
    $digest = [string]$Asset.digest
    if ([string]::IsNullOrWhiteSpace($digest) -or -not $digest.StartsWith('sha256:')) {
        throw "GitHub did not provide a SHA-256 digest for $($Asset.name). Existing runtime was left unchanged."
    }
    $expected = $digest.Substring('sha256:'.Length).ToUpperInvariant()
    $actual = (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToUpperInvariant()
    if ($actual -ne $expected) {
        throw "SHA-256 verification failed for $($Asset.name). Existing runtime was left unchanged."
    }
    Write-Host ">>> SHA-256 verified." -ForegroundColor DarkGreen
}

function Test-FfmpegExecutable([string]$Path) {
    $process = New-Object System.Diagnostics.Process
    try {
        $process.StartInfo = New-Object System.Diagnostics.ProcessStartInfo
        $process.StartInfo.FileName = $Path
        $process.StartInfo.Arguments = '-version'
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

$destParent = Split-Path $Dest -Parent
if (-not (Test-Path -LiteralPath $destParent)) { New-Item -ItemType Directory -Path $destParent -Force | Out-Null }
$Dest = (Resolve-Path -LiteralPath $destParent).ProviderPath + "\" + (Split-Path $Dest -Leaf)
New-Item -ItemType Directory -Path $Dest -Force | Out-Null

# Downloads and extraction stay inside Dest so a run that was killed leaves nothing
# in %TEMP%; the next run starts by clearing whatever an interrupted run left here.
$work = Join-Path $Dest ".fetch-work"
Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue

$existing = Join-Path $Dest "ffmpeg.exe"
if ($SkipIfExists -and (Test-Path -LiteralPath $existing)) {
    if (Test-FfmpegExecutable $existing) {
        Write-Host ">>> Valid ffmpeg.exe already at $existing - skipping download." -ForegroundColor Yellow
        exit 0
    }
    Write-Warning "Existing ffmpeg.exe failed validation. Downloading a clean replacement."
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

Write-Host ">>> Resolving latest ffmpeg release from $Owner/$Repo ..." -ForegroundColor Cyan
$headers = @{ "User-Agent" = "DenoVideoPlayer-ffmpeg-fetch" }
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
$asset = Get-LatestReleaseAsset $Owner $Repo $Match $headers
if (-not $asset) {
    Write-Error "No matching asset (pattern: $Match). Grab ffmpeg manually from https://ffmpeg.org/download.html and place ffmpeg.exe under $Dest"
    exit 1
}

try {
New-Item -ItemType Directory -Path $work -Force | Out-Null
$tmpZip = Join-Path $work (([Guid]::NewGuid().ToString("N")) + "-" + $asset.name)
Write-Host ">>> Downloading $($asset.name) (large download; size varies by build) ..." -ForegroundColor Cyan
# Invoke-WebRequest -OutFile and Expand-Archive read [ ] in a folder name as wildcards; these .NET calls do not.
$client = New-Object System.Net.WebClient
try {
    $client.Headers['User-Agent'] = $headers['User-Agent']
    $client.DownloadFile([string]$asset.browser_download_url, $tmpZip)
} finally {
    $client.Dispose()
}
Assert-GitHubAssetDigest $asset $tmpZip

$extractDir = Join-Path $work ("extract-" + [Guid]::NewGuid().ToString("N").Substring(0,8))
Write-Host ">>> Extracting ..." -ForegroundColor Cyan
Add-Type -AssemblyName System.IO.Compression.FileSystem
[IO.Compression.ZipFile]::ExtractToDirectory($tmpZip, $extractDir)

$exe = Get-ChildItem -LiteralPath $extractDir -Recurse -Filter "ffmpeg.exe" | Select-Object -First 1
if (-not $exe) {
    throw "ffmpeg.exe not found inside extracted archive. Existing runtime was left unchanged."
}

if (-not (Test-FfmpegExecutable $exe.FullName)) {
    throw "Downloaded ffmpeg.exe failed its version check. Existing runtime was left unchanged."
}

# ffprobe를 먼저 교체하고 ffmpeg.exe를 마지막 ready marker로 교체한다.
$probe = Get-ChildItem -LiteralPath $extractDir -Recurse -Filter "ffprobe.exe" -ErrorAction SilentlyContinue | Select-Object -First 1
if ($probe) {
    Install-FileAtomically $probe.FullName (Join-Path $Dest "ffprobe.exe")
}
Install-FileAtomically $exe.FullName (Join-Path $Dest "ffmpeg.exe")

Write-Host ""
Write-Host ">>> Done. Installed at: $Dest\ffmpeg.exe" -ForegroundColor Green
if (-not (Test-FfmpegExecutable (Join-Path $Dest "ffmpeg.exe"))) {
    throw "Installed ffmpeg.exe failed its version check."
}
}
finally {
    Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue
}
