# Offline only. Compare the synthetic recordings and verify the corresponding
# Windows lifecycle diagnostics. Does not launch Xeno or access a capture card.
param(
    [Parameter(Mandatory)][string]$Reference,
    [Parameter(Mandatory)][string]$Candidate
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

function Read-MediaCheck([string]$prefix, [string]$name) {
    $dir = Get-Item -LiteralPath "$prefix-$name"
    if (Test-Path -LiteralPath (Join-Path $dir.FullName 'failure.txt')) { throw "$name failed." }
    $report = Get-Item -LiteralPath (Join-Path $dir.FullName 'results.json')
    if ($report.Length -gt 4MB -or $report.PSIsContainer) { throw "Invalid $name report." }
    Get-Content -Raw -LiteralPath $report.FullName | ConvertFrom-Json
}

function Test-Recordings($report) {
    if ($report.result -ne 'PASS' -or $report.resizeColorAndAspect -ne 'PASS' -or
        $report.cpuResize.Count -ne 6 -or $report.captures.Count -ne 3 -or
        $report.highDefinition.Count -ne 4) { throw 'Incomplete recording results.' }
    foreach ($fps in 30,60,120) {
        $items = @($report.captures | Where-Object { $_.sourceFps -eq $fps })
        if ($items.Count -ne 1 -or $items[0].droppedFrames -ne 0 -or
            $items[0].output.Samples -lt 2 -or [math]::Abs($items[0].output.SampleFps - $fps) -gt 0.1) {
            throw "Check the $fps FPS recording."
        }
    }
    foreach ($layout in 'Nv12','Yuy2') {
        foreach ($height in 1080,1440) {
            $items = @($report.highDefinition | Where-Object { $_.layout -eq $layout -and $_.output.Height -eq $height })
            if ($items.Count -ne 1) { throw "Missing or duplicate $layout ${height}p recording." }
            $item = $items[0]
            if ($item.submittedFrames -ne 180 -or $item.droppedFrames -ne 0 -or $item.writtenFrames -ne 180 -or
                $item.output.Samples -ne 180 -or $item.output.Width -ne $height * 16 / 9 -or
                $item.output.Numerator -ne 60000 -or $item.output.Denominator -ne 1001 -or
                [math]::Abs($item.output.SampleFps - 60000 / 1001) -gt 0.01) {
                throw "Check the $layout ${height}p recording."
            }
        }
    }
}

if ((Resolve-Path -LiteralPath "$Reference-record").Path -eq (Resolve-Path -LiteralPath "$Candidate-record").Path) {
    throw 'Select separate diagnostic runs.'
}
$old = Read-MediaCheck $Reference record
$new = Read-MediaCheck $Candidate record
Test-Recordings $old
Test-Recordings $new
foreach ($i in 0..5) {
    if ($old.cpuResize[$i] -notmatch '^[0-9A-F]{64}$' -or $old.cpuResize[$i] -ne $new.cpuResize[$i]) {
        throw "Different CPU resize output for fixture $i."
    }
}
Write-Output 'Matched six CPU resize patterns and checked all seven recordings in both builds.'

$close = Read-MediaCheck $Candidate shutdown
foreach ($key in 'captureStopBeforeStart','recordingStopBeforeStart','existingRecordingPreserved','lateCloseObserver',
    'syntheticHotUnplug','closeAndReconnectPowerRequests','closeDuringRecordingFinalizesMp4','reconnectRejectsStaleFrameAndFailure') {
    if ($close.$key -ne 'pass') { throw "Failed lifecycle check $key." }
}
if ($close.captureConcurrentStopCycles -lt 64 -or $close.audioConcurrentStopCycles -lt 3 -or
    $close.previewCloseWhileSubmittingCycles -lt 12 -or $close.idleWindowRepeatedCloseCycles -lt 4 -or
    $close.powerRequestsAfterShutdown -ne 0 -or $close.pooledBuffersAfterShutdown -ne 0 -or
    $close.mediaFoundationWorkersAfterShutdown -ne 0) { throw 'Incomplete shutdown or retained resources.' }
$workers = Read-MediaCheck $Candidate sched
if ($workers.result -ne 'PASS' -or !$workers.affinityRestored -or $workers.activeRegistrationsAfterTest -ne 0 -or
    $workers.failedReverts -ne 0 -or $workers.missingTaskFallback -ne 'pass') { throw 'MMCSS cleanup failed.' }
$phone = Read-MediaCheck $Candidate android
if (!$phone.passed -or !$phone.usbProtocol -or !$phone.protectedHelperFiles -or !$phone.mediaPeerIdentity -or
    !$phone.isolatedListeners -or !$phone.stoppedWhileWaiting) { throw 'Phone protocol or helper isolation failed.' }
Write-Output 'Checked shutdown, audio, scheduling and the simulated phone protocol.'

$share = Read-MediaCheck $Candidate share
$exits = @($share.samples | Where-Object { $_.stage -eq 'exit' })
$displays = @($share.samples | Where-Object { $_.stage -eq 'fullscreen' })
if (!$share.passed -or $share.captureItems -ne 1 -or $displays.Count -lt 1 -or $exits.Count -ne 2 * $displays.Count) {
    throw 'Incomplete shared-window sequence.'
}
foreach ($sample in $exits) {
    if ($sample.frames -lt 1 -or $sample.missing -ne 0 -or $sample.flashes -ne 0) { throw 'Check fullscreen exit frames.' }
}
$theme = Get-Content -Raw -LiteralPath "$Candidate-theme/appearance-result.txt"
if ($theme.Trim() -ne 'PASS') { throw 'Appearance or preferences failed.' }
$native = Read-MediaCheck $Candidate native
if ($native.result -ne 'PASS') { throw 'Native pacing did not pass.' }
foreach ($key in 'fullscreen','fullscreenImmediate','fullscreenPerformance') {
    $mode = $native.nativeSourcePlayback.$key
    if ($mode.sourcePresentations -lt 179 -or $mode.missingSourceFrames -ne 0 -or
        $mode.outputGapsOver25Ms -ne 0 -or $mode.generatedPresentations -ne 0 -or
        $mode.frameWaitTimeouts -ne 0) { throw "Check native pacing in $key." }
}
Write-Output "Checked preferences, $($exits.Count) shared-window exits and three native fullscreen modes."
