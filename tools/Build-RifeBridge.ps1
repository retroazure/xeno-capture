# RIFE v2 models from AmusementClub/vs-mlrt external-models. The SDK folder
# holds the original extracted Microsoft NuGet files, with no executable setup.
param(
    [string]$SdkRoot = (Join-Path $PSScriptRoot '..\artifacts\vendor-sdk\rife'),
    [string]$Msvc = 'C:\Program Files (x86)\Microsoft Visual Studio\2022\BuildTools\VC\Tools\MSVC\14.44.35207',
    [string]$Kit = 'C:\Program Files (x86)\Windows Kits\10',
    [string]$KitVersion = '10.0.22621.0'
)
$ErrorActionPreference = 'Stop'
$SdkRoot = (Resolve-Path -LiteralPath $SdkRoot).Path
$project = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..\XenoCapture')).Path
$output = Join-Path $project 'Native\bin\rife'
$headers = Join-Path $output 'headers'
New-Item -ItemType Directory -Force -Path $headers | Out-Null
$expected = @{
    'bin/x64-win/DirectML.dll' = '9c9e6d822561c6c41b90e6994b3e8857cf1d66dbfb1e0c4c799c7c89b4e92da1'
    'runtimes/win-x64/native/onnxruntime.dll' = 'e7eedec6a6f26dc39dc948276a75ef6d2bee3fff944d874ceed0bbd3b97bff40'
    'runtimes/win-x64/native/onnxruntime_providers_shared.dll' = '265c8daf29637cb259cac8be9f08f2cd45f3883f0f0e4949cbfddd5b4cbec3b6'
    'rife_v2/rife_v4.26.onnx' = 'af25762dfec02a4bbb949decea63988b01fa56c46c0ff9dc66ac8e2f12cbb661'
    'rife_v2/rife_v4.22_lite.onnx' = '2a1eca144923e6f5d9b10c07f8355883361ae378d67539e50bba1616effaa0cc'
}
foreach ($entry in $expected.GetEnumerator()) {
    $file = Join-Path $SdkRoot $entry.Key
    if ((Get-FileHash -LiteralPath $file).Hash -ne $entry.Value) { throw "Unexpected model or library: $file" }
    Copy-Item -LiteralPath $file -Destination $output
}
Copy-Item -LiteralPath (Join-Path $SdkRoot 'LICENSE') -Destination (Join-Path $output 'ONNX-Runtime-LICENSE.txt')
Copy-Item -LiteralPath (Join-Path $SdkRoot 'LICENSE.txt') -Destination (Join-Path $output 'DirectML-LICENSE.txt')
Copy-Item -LiteralPath (Join-Path $SdkRoot 'RIFE-LICENSE.txt') -Destination $output
Copy-Item -LiteralPath (Join-Path $SdkRoot 'microsoft.ai.directml.1.15.4.nupkg.notices.txt') -Destination (Join-Path $output 'DirectML-NOTICES.txt')
Copy-Item -LiteralPath (Join-Path $SdkRoot 'microsoft.ml.onnxruntime.directml.1.24.4.nupkg.notices.txt') -Destination (Join-Path $output 'ONNX-Runtime-NOTICES.txt')
$fxc = Join-Path $Kit "bin\$KitVersion\x64\fxc.exe"
foreach ($kernel in 'Pack','Unpack') {
    & $fxc /nologo /T cs_5_0 /E $kernel /O3 /WX /Vn "rife$kernel" /Fh (Join-Path $headers "Rife$kernel.h") (Join-Path $project 'Shaders\Rife.hlsl')
    if ($LASTEXITCODE -ne 0) { throw 'RIFE shader compilation failed.' }
}
$compiler = Join-Path $Msvc 'bin\Hostx64\x64\cl.exe'
$arguments = @(
    '/nologo', '/std:c++17', '/EHsc', '/O2', '/MT', '/DNDEBUG', '/LD', '/guard:cf',
    "/I$Msvc\include", "/I$Kit\Include\$KitVersion\ucrt", "/I$Kit\Include\$KitVersion\shared",
    "/I$Kit\Include\$KitVersion\um", "/I$Kit\Include\$KitVersion\winrt", "/I$headers",
    "/I$SdkRoot\build\native\include", "/I$SdkRoot\include",
    "/Fo$output\XenoRifeBridge.obj", "/Fe$output\XenoRifeBridge.dll", "$project\Native\XenoRifeBridge.cpp",
    '/link', '/DYNAMICBASE', '/NXCOMPAT', '/GUARD:CF',
    "/LIBPATH:$Msvc\lib\x64", "/LIBPATH:$Kit\Lib\$KitVersion\um\x64", "/LIBPATH:$Kit\Lib\$KitVersion\ucrt\x64",
    'd3d12.lib', 'dxgi.lib'
)
& $compiler @arguments
if ($LASTEXITCODE -ne 0) { throw 'RIFE bridge compilation failed.' }
