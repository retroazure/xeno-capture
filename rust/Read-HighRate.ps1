# Include incomplete / failed high-rate stages. A passing test that used a
# lower multiplier must not count as a successful requested-rate sample.
param([Parameter(Mandatory)][string[]]$Directory)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
foreach ($path in $Directory) {
    $dir = Get-Item -LiteralPath $path
    $report = Join-Path $dir.FullName 'results.json'
    $finished = (Test-Path -LiteralPath $report) -and !(Test-Path -LiteralPath (Join-Path $dir.FullName 'failure.txt'))
    if (!$finished) { $report = Join-Path $dir.FullName 'high-rate-stage.json' }
    $file = Get-Item -LiteralPath $report
    if ($file.PSIsContainer -or $file.Length -gt 1MB) { throw 'Invalid high-rate report.' }
    $data = Get-Content -Raw -LiteralPath $report | ConvertFrom-Json
    if ($finished -and ($data.result -ne 'PASS' -or $data.highRateDisconnect -ne 'pass')) {
        throw 'Missing high-rate cleanup.'
    }
    foreach ($factor in 2..4) {
        $key = "highRate60x$factor"
        $active = $fps = $p99 = $generated = $null
        if ($data.PSObject.Properties.Name -notcontains $key) {
            $check = 'Missing'
        } elseif ($data.$key -is [string]) {
            $check = 'Skipped'
        } else {
            $sample = $data.$key
            $active = $sample.effectiveMultiplier
            $fps = [math]::Round($sample.outputFps, 2)
            $generated = [math]::Round($sample.generatedFps, 2)
            $p99 = [math]::Round($sample.presentationGapP99Ms, 3)
            $changed = $sample.PSObject.Properties.Name -contains 'framesByFactor' -and
                @($sample.framesByFactor.PSObject.Properties.Name).Count -gt 1
            if ($changed) {
                $check = 'Mixed rates'
            } elseif ($sample.outputFps -le 60 * $active * 0.85 -or
                $sample.generatedFps -le 60 * ($active - 1) * 0.55) {
                $check = 'Below active rate'
            } elseif ($active -ne $factor -or $sample.status -like '*limited*') {
                $check = 'Fallback'
            } elseif (($sample.PSObject.Properties.Name -contains 'repeats' -and $sample.repeats -gt 0) -or
                $sample.outputFps -lt 60 * $factor * 0.99 -or
                $sample.generatedFps -lt 60 * ($factor - 1) * 0.99) {
                $check = 'Check cadence'
            } else {
                $check = 'Within 1 percent'
            }
        }
        [pscustomobject]@{
            Run = $dir.Name
            Completed = $finished
            Hz = $data.highRateScreenRefreshHz
            Requested = $factor
            EndedAt = $active
            FPS = $fps
            GeneratedFPS = $generated
            P99 = $p99
            Check = $check
        }
    }
}
