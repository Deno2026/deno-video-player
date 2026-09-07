param(
    [Parameter(Mandatory=$true)][string]$ProbeExe,
    [Parameter(Mandatory=$true)][string]$PlayerA,
    [Parameter(Mandatory=$true)][string]$PlayerB,
    [Parameter(Mandatory=$true)][string]$Fixture,
    [Parameter(Mandatory=$true)][string]$ResultsDirectory,
    [int]$Pairs = 5
)
$ErrorActionPreference = 'Stop'
$probePath = (Resolve-Path -LiteralPath $ProbeExe).Path
$aPath = (Resolve-Path -LiteralPath $PlayerA).Path
$bPath = (Resolve-Path -LiteralPath $PlayerB).Path
$fixturePath = (Resolve-Path -LiteralPath $Fixture).Path
New-Item -ItemType Directory -Path $ResultsDirectory -Force | Out-Null
$resultRoot = (Resolve-Path -LiteralPath $ResultsDirectory).Path
for ($pairIndex = 1; $pairIndex -le $Pairs; $pairIndex++) {
    # AB, BA alternation reduces one-sided order/cache drift. Fresh processes,
    # shared engine/fixture/runtime, no standby-cache flush or security changes.
    $order = if ($pairIndex % 2) { @('A','B') } else { @('B','A') }
    foreach ($variant in $order) {
        $body = if ($variant -eq 'A') { $aPath } else { $bPath }
        $resultFile = Join-Path $resultRoot ('{0}-{1:D2}.json' -f $variant,$pairIndex)
        if (Test-Path -LiteralPath $resultFile) { throw "Result already exists: $resultFile" }
        & $probePath $body $fixturePath $resultFile
        if ($LASTEXITCODE -ne 0) { throw "Probe failed: $variant / $pairIndex" }
        $receipt = Get-Content -LiteralPath $resultFile -Raw -Encoding UTF8 | ConvertFrom-Json
        if (-not $receipt.success -or $receipt.error -or $receipt.unhandledError -or
            -not $receipt.productLoggerNotStarted -or -not $receipt.fullscreenRestored -or
            -not $receipt.enginePausedForInteractionTests -or -not $receipt.seedIdentityPreserved) {
            throw "Probe verification failed: $resultFile"
        }
        Write-Output ('{0}-{1:D2}: first frame {2:N1} ms; private memory {3:N1} MiB; background ticks {4}' -f
            $variant,$pairIndex,$receipt.openToPlaybackRestartMs,$receipt.playing.totalPrivateMiB,$receipt.backgroundPointerTicks2s)
    }
}
