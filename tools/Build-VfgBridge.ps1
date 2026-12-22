# Build the bridge alone by default. Local testing can also stage a licensed runtime.
param(
    [string]$Runtime,
    [string]$Licenses,
    [string]$Msvc = 'C:\Program Files (x86)\Microsoft Visual Studio\2022\BuildTools\VC\Tools\MSVC\14.44.35207',
    [string]$Kit = 'C:\Program Files (x86)\Windows Kits\10',
    [string]$KitVersion = '10.0.22621.0'
)
$ErrorActionPreference = 'Stop'
$project = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..\XenoCapture')).Path
$output = Join-Path $project 'Native\bin\vfg'
New-Item -ItemType Directory -Force -Path $output | Out-Null
if ([bool]$Runtime -ne [bool]$Licenses) { throw 'Supply both Runtime and Licenses or neither.' }
if ($Runtime) {
    $expected = @{
        'nvngx_vsr.dll' = '0CC98643A76C05CA6D73EC81A898D545B18E5C080667D72854A1BFAEBD56E1ED'
        'nvVFXVideoSuperRes.dll' = '93601175949D0F5B5C033D6C9E58CA465A45EF1DD961EAEA34D4FFB979F72850'
        'cudart64_12.dll' = '663B5FE65AA6C654B8B085A879F49DEB19F2CB033B8F2FF8DFFD06CDEFE0D1DB'
        'NVCVImage.dll' = '689A64586C804468127647B7ED24ACC36A9A9780502FFE95AD11AA4FE3286A39'
        'nvngxruntime.dll' = 'D2DBD1993000A2EED2C7AD8CD417FFC738EA180003DAACF190E737121869D637'
        'NVVideoEffects.dll' = 'C6B042FC57BDB6BEA88C9C52CB951582377D3F1643ACF52A52D197195A1EA8F4'
        'nvVFXVideoFrameGeneration.dll' = '270CF4FFF9329908F9770D306CB51B910EE04323AF5520CD02A98A2E22ABA795'
    }
    foreach ($entry in $expected.GetEnumerator()) {
        $source = Join-Path $Runtime $entry.Key
        $signature = Get-AuthenticodeSignature -LiteralPath $source
        if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Subject -notmatch 'CN=NVIDIA Corporation,' -or
            (Get-FileHash -LiteralPath $source).Hash -ne $entry.Value) { throw "Unexpected VFX file: $source" }
        Copy-Item -LiteralPath $source -Destination $output
    }
    foreach ($name in 'NVIDIA-Open-Model-License-Agreements-24-10-2025.pdf','NVIDIA-Software-License-Agreement-2025.05.05.pdf',
        'product-specific-terms-for-nvidia-ai-products-2025.05.05.pdf','THIRD_PARTY.md','ThirdPartyLicenses_VFX_SDK.txt') {
        Copy-Item -LiteralPath (Join-Path $Licenses $name) -Destination $output
    }
}
$compiler = Join-Path $Msvc 'bin\Hostx64\x64\cl.exe'
$arguments = @(
    '/nologo', '/std:c++17', '/EHsc', '/O2', '/MT', '/DNDEBUG', '/LD', '/guard:cf',
    "/I$Msvc\include", "/I$Kit\Include\$KitVersion\ucrt", "/I$Kit\Include\$KitVersion\shared",
    "/I$Kit\Include\$KitVersion\um", "/I$Kit\Include\$KitVersion\winrt",
    "/Fo$output\XenoVfgBridge.obj", "/Fe$output\XenoVfgBridge.dll", "$project\Native\XenoVfgBridge.cpp",
    '/link', '/DYNAMICBASE', '/NXCOMPAT', '/GUARD:CF',
    "/LIBPATH:$Msvc\lib\x64", "/LIBPATH:$Kit\Lib\$KitVersion\um\x64", "/LIBPATH:$Kit\Lib\$KitVersion\ucrt\x64"
)
& $compiler @arguments
if ($LASTEXITCODE -ne 0) { throw 'VFG bridge compilation failed.' }
