# Compare two isolated diagnostic prefixes. Reads reports only.
param(
    [Parameter(Mandatory)][string]$Reference,
    [Parameter(Mandatory)][string]$Candidate,
    [switch]$IncludeVfg
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
function Read-XenoReport([string]$prefix, [string]$test) {
    $directory = Get-Item -LiteralPath "$prefix-$test"
    if (Test-Path -LiteralPath (Join-Path $directory.FullName 'failure.txt')) {
        throw "$test has a failure report."
    }
    $file = Join-Path $directory.FullName 'results.json'
    $report = Get-Content -LiteralPath $file -Raw | ConvertFrom-Json
    if ($test -ne 'engine' -and $report.result -ne 'PASS') { throw "$test did not pass." }
    return $report
}
function Get-XenoImages([string]$prefix) {
    $images = @{}
    foreach ($file in (Get-ChildItem -LiteralPath "$prefix-gpu" -Filter '*.png' -File)) {
        $images[$file.Name] = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash
    }
    if ($images.Count -eq 0) { throw 'No reference images.' }
    return $images
}
if ((Resolve-Path -LiteralPath "$Reference-engine").Path -eq (Resolve-Path -LiteralPath "$Candidate-engine").Path) {
    throw 'Select separate diagnostic runs.'
}
$old = Read-XenoReport $Reference engine
$new = Read-XenoReport $Candidate engine
foreach ($key in 'choices','clock','pixels','motion','controls') {
    if ($old.$key -notmatch '^[A-F0-9]{64}$' -or $old.$key -ne $new.$key) { throw "Different $key results." }
}
$oldGpu = Read-XenoReport $Reference gpu
$newGpu = Read-XenoReport $Candidate gpu
foreach ($key in 'hardwareOpticalFlowActive','staticHudDifferences','midpointMeanAbsoluteError',
                 'confident1080pPairs','confidentPairsIn16MotionSamples','sceneCutFallback',
                 'latePhaseDoesNotRewind','sourceFrameIdentity') {
    if ($oldGpu.$key -ne $newGpu.$key) { throw "Different GPU result for $key." }
}
foreach ($key in 'surfaceBytesAt640x360','surfaceBytesAt1080p') {
    if ($newGpu.$key -gt $oldGpu.$key) { throw "Increased GPU allocation for $key." }
}
$a = Get-XenoImages $Reference
$b = Get-XenoImages $Candidate
if ($a.Count -ne $b.Count) { throw 'Different GPU image counts.' }
foreach ($key in $a.Keys) {
    if ($b[$key] -ne $a[$key]) { throw "Different GPU output in $key." }
}
$refWarp = Read-XenoReport $Reference pixels
$newWarp = Read-XenoReport $Candidate pixels
foreach ($key in 'held','warped','diagonalHeld','diagonalError') {
    if ($refWarp.$key -ne $newWarp.$key) { throw "Different Warp result for $key." }
}
if (($refWarp.combined | ConvertTo-Json -Compress) -ne ($newWarp.combined | ConvertTo-Json -Compress)) {
    throw 'Different combined Warp phases.'
}
Write-Output "Matched five deterministic fixtures, $($a.Count) GPU images, motion checks and Warp. No larger test surfaces."
if ($IncludeVfg) {
    $prior = Read-XenoReport $Reference vfg
    $current = Read-XenoReport $Candidate vfg
    $phases = 0
    foreach ($model in 'Medium','HighMedium','HighLow','MediumLow') {
        foreach ($factor in 2..8) {
            $key = "$model-$factor"
            if ($prior.$key.Count -ne ($factor - 1) -or $current.$key.Count -ne ($factor - 1)) {
                throw "Missing VFG phases for $key."
            }
            for ($i = 0; $i -lt ($factor - 1); ++$i) {
                $expected = $prior.$key[$i]
                $actual = $current.$key[$i]
                if ($actual.step -ne ($i + 1) -or $actual.step -ne $expected.step -or
                    $null -eq $actual.error -or $actual.error -ne $expected.error) {
                    throw "VFG output differs for $key phase $($i + 1)."
                }
                ++$phases
            }
        }
    }
    if ($prior.layoutReuse -ne 'PASS' -or $current.layoutReuse -ne 'PASS' -or
        $prior.verifiedPanWithWarp.error -ne $current.verifiedPanWithWarp.error -or
        $prior.verifiedPanWithWarp.unshifted -ne $current.verifiedPanWithWarp.unshifted) {
        throw 'VFG layout reuse or Warp quality changed.'
    }
    Write-Output "Matched all $phases VFG phase errors, layout reuse and verified pan with Warp."
}
