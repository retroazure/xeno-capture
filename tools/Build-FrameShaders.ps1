param([string]$Compiler = 'C:\Program Files (x86)\Windows Kits\10\bin\10.0.22621.0\x64\fxc.exe')
$ErrorActionPreference = 'Stop'
$shaderDirectory = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..\XenoCapture\Shaders')).Path
if (-not (Test-Path -LiteralPath $Compiler -PathType Leaf)) { throw 'Pass the x64 Windows SDK fxc.exe path with -Compiler.' }
foreach ($entry in @('Downsample','Compare','Motion','Hardware','Predict','Synthesize','SynthesizeSlow','RifeDetail','Pan')) {
    & $Compiler /nologo /T cs_5_0 /E $entry /O3 /Fo (Join-Path $shaderDirectory ('Frame' + $entry + '.cso')) (Join-Path $shaderDirectory 'FrameInterpolation.hlsl')
    if ($LASTEXITCODE -ne 0) { throw ('Shader compilation failed: ' + $entry) }
}
foreach ($shader in @(
    @{ Name = 'PreviewVertex'; Profile = 'vs_4_0'; Entry = 'Vertex'; Defines = @() }
    @{ Name = 'PreviewPixel'; Profile = 'ps_4_0'; Entry = 'Preview'; Defines = @() }
    @{ Name = 'PreviewYuy2'; Profile = 'ps_4_0'; Entry = 'UnpackYuy2'; Defines = @() }
    @{ Name = 'PreviewAiPixel'; Profile = 'ps_4_0'; Entry = 'Preview'; Defines = @('/D', 'AI_RESAMPLING=1') }
    @{ Name = 'PreviewHud'; Profile = 'ps_4_0'; Entry = 'Restore'; Defines = @('/D', 'RESTORE_HUD=1') }
    @{ Name = 'PreviewAiHud'; Profile = 'ps_4_0'; Entry = 'Restore'; Defines = @('/D', 'RESTORE_HUD=1', '/D', 'AI_RESAMPLING=1') }
)) {
    $defines = $shader.Defines
    & $Compiler /nologo /T $shader.Profile /E $shader.Entry /O3 @defines /Fo (Join-Path $shaderDirectory ($shader.Name + '.cso')) (Join-Path $shaderDirectory 'Preview.hlsl')
    if ($LASTEXITCODE -ne 0) { throw ('Shader compilation failed: ' + $shader.Name) }
}
foreach ($suffix in @('', 'Ai')) {
    $defines = if ($suffix) { @('/D', 'AI_RESAMPLING=1') } else { @() }
    & $Compiler /nologo /T ps_5_0 /E Warp /O3 @defines /Fo (Join-Path $shaderDirectory ("FrameWarp$suffix.cso")) (Join-Path $shaderDirectory 'FrameWarp.hlsl')
    if ($LASTEXITCODE -ne 0) { throw "Frame warp shader compilation failed: $suffix" }
}
& $Compiler /nologo /T ps_4_0 /E Scale /O3 /Fo (Join-Path $shaderDirectory 'RecordingScale.cso') (Join-Path $shaderDirectory 'RecordingScale.hlsl')
if ($LASTEXITCODE -ne 0) { throw 'Recording scale shader compilation failed.' }
Get-ChildItem -LiteralPath $shaderDirectory -File | Where-Object Name -ne 'SHA256SUMS.txt' | ForEach-Object { $_.Name + ' ' + (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash } | Set-Content -LiteralPath (Join-Path $shaderDirectory 'SHA256SUMS.txt')
