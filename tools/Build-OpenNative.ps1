# Windows x64. No NGX import library or vendor SDK is used in this build.
[CmdletBinding()]
param([switch]$Managed)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$native = Join-Path $root 'XenoCapture\Native'
$engine = Join-Path $root 'rust'
$out = Join-Path $root 'artifacts\open-native'
foreach ($path in (Join-Path $root 'artifacts'), $out, (Join-Path $out 'gpu'),
         $engine, (Join-Path $engine 'target'), (Join-Path $engine 'target\release')) {
    if ((Test-Path -LiteralPath $path) -and
        ((Get-Item -LiteralPath $path -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw 'Unexpected link in the native build directories.'
    }
}
[void][IO.Directory]::CreateDirectory((Join-Path $out 'gpu'))
$programs = [Environment]::GetFolderPath('ProgramFilesX86')
$vswhere = Join-Path $programs 'Microsoft Visual Studio\Installer\vswhere.exe'
$vs = & $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (!$vs) { throw 'Install Visual C++ x64 build tools.' }
$vc = Get-ChildItem -LiteralPath (Join-Path $vs 'VC\Tools\MSVC') -Directory |
    Where-Object { Test-Path -LiteralPath (Join-Path $_.FullName 'bin\Hostx64\x64\cl.exe') } |
    Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1 -ExpandProperty FullName
$kits = Join-Path $programs 'Windows Kits\10'
$sdk = Get-ChildItem -LiteralPath (Join-Path $kits 'Include') -Directory |
    Where-Object { Test-Path -LiteralPath (Join-Path $kits "bin\$($_.Name)\x64\rc.exe") } |
    Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1 -ExpandProperty Name
if (!$vc -or !$sdk) { throw 'Install MSVC and the Windows SDK.' }

$version = ([xml](Get-Content -LiteralPath (Join-Path $root 'XenoCapture\XenoCapture.csproj') -Raw)).Project.PropertyGroup.Version |
    Where-Object { $_ } | Select-Object -First 1
if ($version -notmatch '^\d+\.\d+\.\d+$' -or
    !(Select-String -LiteralPath (Join-Path $engine 'Cargo.toml') -SimpleMatch ('version = "' + $version + '"') -Quiet)) {
    throw 'The Rust and host product versions must match.'
}
$work = Join-Path (Join-Path $root 'artifacts') ([IO.Path]::GetRandomFileName())
[void][IO.Directory]::CreateDirectory($work)
$res = Join-Path $work 'Product.res'
$rc = Join-Path $work 'Product.rc'
@("#define XENO_VERSION $($version.Replace('.', ',')),0", ('#define XENO_VERSION_TEXT "' + $version + '"'),
  (Get-Content -LiteralPath (Join-Path $native 'Product.rc') -Raw)) | Set-Content -LiteralPath $rc -Encoding ASCII
& (Join-Path $kits "bin\$sdk\x64\rc.exe") /nologo /fo $res $rc
if ($LASTEXITCODE) { throw 'Native product resources failed.' }

$binary = Join-Path $work 'XenoFlowBridge.dll'
$includes = @("/I$vc\include", "/I$root\XenoCapture\ThirdParty\NVOF")
$includes += 'ucrt','um','shared','winrt' | ForEach-Object { "/I$kits\Include\$sdk\$_" }
& (Join-Path $vc 'bin\Hostx64\x64\cl.exe') /nologo /std:c++17 /EHsc /O2 /MT /LD /DNDEBUG /DXENO_FLOW_ONLY /guard:cf @includes `
    "/Fo$work\Flow.obj" "/Fe$binary" (Join-Path $native 'XenoGpuBridge.cpp') $res /link /Brepro /DYNAMICBASE /NXCOMPAT `
    "/LIBPATH:$vc\lib\x64" "/LIBPATH:$kits\Lib\$sdk\um\x64" "/LIBPATH:$kits\Lib\$sdk\ucrt\x64" d3d11.lib dxgi.lib
if ($LASTEXITCODE) { throw 'Optical flow build failed.' }
if ($Managed) {
    $managedRoot = Join-Path $root 'artifacts\open-managed'
    if ((Test-Path -LiteralPath $managedRoot) -and ((Get-Item -LiteralPath $managedRoot -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw 'Unexpected managed output link.'
    }
    [void][IO.Directory]::CreateDirectory($managedRoot)
    $vfg = Join-Path $work 'XenoVfgBridge.dll'
    & (Join-Path $vc 'bin\Hostx64\x64\cl.exe') /nologo /std:c++17 /EHsc /O2 /MT /LD /DNDEBUG /guard:cf @includes `
        "/Fo$work\Vfg.obj" "/Fe$vfg" (Join-Path $native 'XenoVfgBridge.cpp') $res /link /Brepro /DYNAMICBASE /NXCOMPAT `
        "/LIBPATH:$vc\lib\x64" "/LIBPATH:$kits\Lib\$sdk\um\x64" "/LIBPATH:$kits\Lib\$sdk\ucrt\x64" d3d11.lib dxgi.lib
    if ($LASTEXITCODE) { throw 'Managed VFG bridge build failed.' }
    $second = @($vfg, '..\open-managed\XenoVfgBridge.dll')
} else {
    Push-Location -LiteralPath $engine
    try {
        & cargo rustc --lib --locked --offline --release --target-dir (Join-Path $engine 'target') -- -C "link-arg=$res"
        if ($LASTEXITCODE) { throw 'Rust engine build failed.' }
    } finally { Pop-Location }
    $second = @((Join-Path $engine 'target\release\xeno_core.dll'), 'xeno_core.dll')
}

foreach ($item in @(@($binary, 'gpu\XenoFlowBridge.dll'), $second)) {
    $dest = Join-Path $out $item[1]
    if (Test-Path -LiteralPath $dest) {
        if ((Get-Item -LiteralPath $dest -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Unexpected component link.' }
        $temp = Join-Path $work ([IO.Path]::GetRandomFileName())
        [IO.File]::Copy($item[0], $temp)
        [IO.File]::Replace($temp, $dest, [NullString]::Value)
    } else { [IO.File]::Copy($item[0], $dest) }
}
Write-Output "Open native components built in $out"
