# Read synthetic mixed-motion reports only. This never launches the app.
param([Parameter(Mandatory)][string]$Candidate)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
foreach ($test in 'plain', 'profile', 'settled', 'qprofile', 'vdl', 'vad') {
    $directory = Get-Item -LiteralPath "$Candidate-$test"
    $report = Join-Path $directory.FullName 'results.json'
    if ((Test-Path -LiteralPath (Join-Path $directory.FullName 'failure.txt')) -or
        (Get-Item -LiteralPath $report).Length -gt 4MB) { throw "Invalid $test report." }
    $p = (Get-Content -LiteralPath $report -Raw | ConvertFrom-Json).pan
    $useVfg = $test -ne 'vad'
    $useAi = $test -notin 'plain','vdl'
    $warmup = if ($test -eq 'settled') { 5000 } else { 1500 }
    if (!$p.deviceClock -or !$p.mixed -or $p.panPairs -ne 0 -or $p.durationMs -lt 11900 -or
        $p.warmupMs -ne $warmup -or $p.MotionQuality -ne 3 -or $p.SmoothSourcePacing -or
        $p.sources -lt 714 -or $p.dropped -ne 0 -or $p.fallbackSources -gt 0 -or
        $p.repeatedFrames -gt 0 -or $p.gapsOver25 -gt 0 -or $p.FrameWaitTimeouts -gt 0 -or
        $p.fps -lt 118.8 -or [math]::Abs($p.generatedFrames - $p.sources) -gt 8) {
        throw "Check source delivery, test settings or motion timing in $test."
    }
    if ($useVfg -and ($p.vfgFrames -ne $p.generatedFrames -or $p.warpedVfgFrames -le 0)) {
        throw "Missing VFG or combined Frame Warp in $test."
    }
    if ($useAi) {
        $size = if ($test -eq 'qprofile') { '2560' + [char]0xd7 + '1440' } else { '3840' + [char]0xd7 + '2160' }
        if ($p.AiVideoStatus -notlike "High bitrate*$size" -or $p.aiGenerated -le 0 -or
            ($useVfg -and $p.aiVfg -ne $p.aiGenerated) -or
            ($test -eq 'settled' -and $p.aiVfg -ne $p.vfgFrames)) {
            throw "Check SR resolution and concurrent AI and generation in $test."
        }
    }
    if ($test -eq 'vdl' -and (!$p.DlssActive -or $p.DlssStatus -notlike 'DLAA*')) { throw 'DLAA inactive.' }
    $close = Get-Content -LiteralPath (Join-Path $directory.FullName 'shutdown.json') -Raw | ConvertFrom-Json
    if (!$close.completed -or $close.LiveRenderers -ne 0 -or $close.LiveBuffers -ne 0 -or
        $close.DiagnosticConnected -or $close.elapsedMs -ge 8000) { throw "Check shutdown in $test." }
    [pscustomobject]@{
        Run = $test
        FPS = [math]::Round($p.fps, 2)
        Source = $p.sources
        Generated = $p.generatedFrames
        WithAI = $p.aiGenerated
        P99ms = $p.p99
        StopMs = $close.elapsedMs
        Provider = $p.FrameGenerationStatus
        AI = $p.AiVideoStatus
    }
}
