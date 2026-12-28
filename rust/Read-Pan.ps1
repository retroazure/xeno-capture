# Read an isolated series of Xeno --benchmark-pan reports without running
# either build. Set Vfg to the requested multiplier, or omit it for other modes.
param(
    [Parameter(Mandatory)][string[]]$Report,
    [ValidateSet(2, 3, 4)][int]$Vfg,
    [switch]$CombinedWarp
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$display = $null
foreach ($item in $Report) {
    $file = Get-Item -LiteralPath $item
    if ($file.PSIsContainer -or $file.Length -gt 4MB) { throw 'Expected a small JSON timing report.' }
    if (Test-Path -LiteralPath (Join-Path $file.DirectoryName 'failure.txt')) { throw 'A test failed in this folder.' }
    $result = Get-Content -LiteralPath $file.FullName -Raw | ConvertFrom-Json
    if ($result.result -ne 'PASS') { throw 'Incomplete presentation test.' }
    $p = $result.pan
    $screen = "$($p.Width)x$($p.Height)@$($p.refreshHz)"
    if ($null -eq $display) { $display = $screen }
    if ($display -ne $screen) { throw 'Separate the results by display and refresh rate.' }

    # Warp can modify either category. It never adds an extra presentation.
    $count = $p.sources + $p.generatedFrames + $p.repeatedFrames + $p.predictions
    if ($count -ne $p.accepted -or $p.sources -lt 1 -or $p.vfgFrames -gt $p.generatedFrames -or
        $p.warpedVfgFrames -gt $p.vfgFrames -or $p.warpedFrames -gt $count) {
        throw 'Inconsistent presentation counters.'
    }
    if ($p.fps -le 0) { throw 'Invalid presentation rate.' }
    $seconds = ($count - 1) / $p.fps
    $shutdownMs = $null
    $closeReport = Join-Path $file.DirectoryName 'shutdown.json'
    if (Test-Path -LiteralPath $closeReport) {
        $closeFile = Get-Item -LiteralPath $closeReport
        if ($closeFile.PSIsContainer -or $closeFile.Length -gt 4KB) { throw 'Invalid shutdown report.' }
        $close = Get-Content -LiteralPath $closeReport -Raw | ConvertFrom-Json
        if (!$close.completed -or $close.DiagnosticConnected -or $close.LiveRenderers -ne 0 -or
            $close.LiveBuffers -ne 0 -or $close.elapsedMs -lt 0 -or $close.elapsedMs -ge 8000) {
            throw 'Playback did not finish cleanup within the shutdown budget.'
        }
        $shutdownMs = [math]::Round($close.elapsedMs, 2)
    } elseif ($p.PSObject.Properties.Name -contains 'durationMs') {
        throw 'Missing shutdown report.'
    }
    $status = 'Recorded'
    if ($Vfg) {
        $prefix = "$Vfg" + [char]0xD7
        if (!$p.FrameGenerationStatus.StartsWith($prefix) -or $p.FrameGenerationStatus -notlike '*NVIDIA VFG*' -or
            $p.FrameGenerationStatus -like '*limited*' -or $p.vfgFrames -eq 0 -or
            $p.vfgFrames -ne $p.generatedFrames -or $p.predictions -gt 0) {
            $status = 'Fallback'
        } elseif (($CombinedWarp -and $p.warpedVfgFrames -eq 0) -or (!$CombinedWarp -and $p.warpedFrames -gt 0)) {
            $status = 'Warp mismatch'
        } elseif ([math]::Abs($p.vfgFrames - $p.sources * ($Vfg - 1)) -gt $Vfg -or
                  $p.fps -lt (60 * $Vfg - 0.1) -or $p.FrameWaitTimeouts -gt 0 -or
                  $p.repeatedFrames -gt 0 -or $p.gapsOver25 -gt 0 -or $p.dropped -gt 0) {
            $status = 'Check cadence'
        } else {
            $status = 'Provider matched'
        }
    }
    # A silent stall before the first or after the last callback is absent
    # from interval percentiles. Never accept a truncated 12-second window.
    if ($seconds -lt 11.9) { $status = 'Incomplete window' }
    [pscustomobject]@{
        Run = $file.Directory.Name
        Seconds = [math]::Round($seconds, 3)
        Display = $screen
        Check = $status
        Provider = $p.FrameGenerationStatus
        Upscale = $p.DlssStatus
        AiVideo = $p.AiVideoStatus
        FPS = [math]::Round($p.fps, 2)
        Sources = $p.sources
        Generated = $p.generatedFrames
        VfgFrames = $p.vfgFrames
        Predictions = $p.predictions
        Warped = $p.warpedFrames
        Repeats = $p.repeatedFrames
        Dropped = $p.dropped
        P50 = $p.p50
        P95 = $p.p95
        P99 = $p.p99
        Maximum = $p.maxGapMs
        Over25 = $p.gapsOver25
        AgeP95 = $p.sourceAgeP95Ms
        WaitTimeouts = $p.FrameWaitTimeouts
        ShutdownMs = $shutdownMs
        RefreshP99 = $p.displayRefreshP99
    }
}
