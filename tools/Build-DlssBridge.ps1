# Optional NVIDIA/DLSS v310.9.16, commit 9981c6350dc58c0ce21f024fd65e31e851c31689.
# Supply the official SDK after reviewing its license. Nothing is downloaded here.
param(
    [string]$SdkRoot = (Join-Path $PSScriptRoot '..\artifacts\vendor-sdk\dlss-310.9.16'),
    [string]$Msvc = 'C:\Program Files (x86)\Microsoft Visual Studio\2022\BuildTools\VC\Tools\MSVC\14.44.35207',
    [string]$Kit = 'C:\Program Files (x86)\Windows Kits\10',
    [string]$KitVersion = '10.0.22621.0'
)
$ErrorActionPreference = 'Stop'
$SdkRoot = (Resolve-Path -LiteralPath $SdkRoot).Path
$project = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..\XenoCapture')).Path
$output = Join-Path $project 'Native\bin\dlss'
$headers = Join-Path $output 'headers'
New-Item -ItemType Directory -Force -Path $headers | Out-Null

# Stage only the exact headers used by this bridge and the release runtime.
$inputs = @{
    'include\nvsdk_ngx_defs_dlssg.h' = 'C29765AB9E0125F9D724AE9811CC2ABE03738D17486EC8EEE80D78A1504549E1'
    'include\nvsdk_ngx_helpers_dlssg_d3d.h' = '6335EBCB95DE39A361E87FE0257D6CE0723E5D8DEAA15DB3B35AFACF2B3F4220'
    'include\nvsdk_ngx_params_dlssg.h' = 'C24FA5AA68FFA2808C828B75CFA32843F1606F80A145F84055AC450D7E6C74AD'
    'lib\Windows_x86_64\rel\nvngx_dlssg.dll' = '8D59D49B36410DD6B62FEF2503A5871D347415BD85D943FA0848563A95DD50C7'
    'include\nvsdk_ngx.h' = 'DC38E7467CF415379C9D12AE1B6E4A494C453ED92720FB53E92AECB523E7B848'
    'include\nvsdk_ngx_defs.h' = 'EA23F33497CD274860D1C25A97644FCE807DCB0037C594547203343103FAD03E'
    'include\nvsdk_ngx_params.h' = '943BC8CC5CDAE03B6303016FBAD3183636F2335AE27A2D18776798C3B4EFABBC'
    'include\nvsdk_ngx_helpers_d3d.h' = 'EC75224F36ED6580BAAF250FA83620405AD81A1D98C2C436654A0C9CF6A6B8BA'
    'lib\Windows_x86_64\x64\nvsdk_ngx_s.lib' = '7B9A5239C1145AF5F645AB472AA066F9EA79DB36AC819562312AAE69D65F3765'
    'lib\Windows_x86_64\rel\nvngx_dlss.dll' = 'D00B5B0AB29C3CA101B70C3A5ECB3A01B7EF33766A3383A28A18623083E6123E'
    'LICENSE.txt' = 'D4216E39EBEF5F9B50A6712EBB37BEEB5379862A67733A9999C651F21592AAF0'
}
foreach ($entry in $inputs.GetEnumerator()) {
    $source = Join-Path $SdkRoot $entry.Key
    if ((Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash -ne $entry.Value) {
        throw "Unexpected NVIDIA/DLSS SDK input $($entry.Key). Use unmodified upstream files with original line endings."
    }
    if ($entry.Key.EndsWith('.h')) { Copy-Item -LiteralPath $source -Destination $headers }
}
$runtime = Join-Path $SdkRoot 'lib\Windows_x86_64\rel\nvngx_dlss.dll'
$signature = Get-AuthenticodeSignature -LiteralPath $runtime
if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Subject -notmatch 'CN=NVIDIA Corporation,') {
    throw 'The NVIDIA DLSS runtime lacks a valid NVIDIA signature.'
}
$fxc = Join-Path $Kit "bin\$KitVersion\x64\fxc.exe"
$generation = Join-Path $SdkRoot 'lib\Windows_x86_64\rel\nvngx_dlssg.dll'
$signature = Get-AuthenticodeSignature -LiteralPath $generation
if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Subject -notmatch 'CN=NVIDIA Corporation,') {
    throw 'The DLSS Frame Generation runtime lacks a valid NVIDIA signature.'
}
& $fxc /nologo /T cs_5_0 /E Prepare /O3 /WX /Vn generationInputs /Fh (Join-Path $headers 'GenerationInputs.h') (Join-Path $project 'Shaders\GenerationInputs.hlsl')
if ($LASTEXITCODE -ne 0) { throw 'DLSS generation input shader failed.' }
& $fxc /nologo /T cs_5_0 /E Prepare /O3 /WX /Vn dlssInputs /Fh (Join-Path $headers 'DlssInputs.h') (Join-Path $project 'Shaders\DlssInputs.hlsl')
if ($LASTEXITCODE -ne 0) { throw 'DLSS input shader compilation failed.' }

$compiler = Join-Path $Msvc 'bin\Hostx64\x64\cl.exe'
$arguments = @(
    '/nologo', '/std:c++17', '/EHsc', '/O2', '/MT', '/DNDEBUG', '/LD', '/guard:cf',
    "/I$Msvc\include", "/I$Kit\Include\$KitVersion\ucrt", "/I$Kit\Include\$KitVersion\shared",
    "/I$Kit\Include\$KitVersion\um", "/I$Kit\Include\$KitVersion\winrt", "/I$headers",
    "/Fo$output\XenoDlssBridge.obj", "/Fe$output\XenoDlssBridge.dll", "$project\Native\XenoDlssBridge.cpp",
    '/link', '/DYNAMICBASE', '/NXCOMPAT', '/GUARD:CF',
    "/LIBPATH:$Msvc\lib\x64", "/LIBPATH:$Kit\Lib\$KitVersion\um\x64", "/LIBPATH:$Kit\Lib\$KitVersion\ucrt\x64",
    "$SdkRoot\lib\Windows_x86_64\x64\nvsdk_ngx_s.lib",
    'd3d11.lib', 'd3d12.lib', 'dxgi.lib', 'advapi32.lib', 'crypt32.lib', 'wintrust.lib', 'shlwapi.lib', 'ole32.lib', 'shell32.lib', 'user32.lib'
)
& $compiler @arguments
if ($LASTEXITCODE -ne 0) { throw 'DLSS bridge compilation failed.' }

Copy-Item -LiteralPath $runtime -Destination $output
Copy-Item -LiteralPath $generation -Destination $output
Copy-Item -LiteralPath (Join-Path $SdkRoot 'LICENSE.txt') -Destination (Join-Path $output 'NVIDIA_DLSS_LICENSE.txt')
