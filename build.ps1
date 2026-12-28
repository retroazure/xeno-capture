param(
    [switch]$Standalone,
    [string]$AndroidUsbArchive,
    [switch]$Rust,
    [switch]$LegacyGpu,
    [switch]$NoRestore,
    [string]$SignedNativeDirectory,
    [string]$PublisherSha256
)
$ErrorActionPreference = 'Stop'

function Open-VerifiedAndroidArchive([string]$path) {
    $file = [IO.File]::OpenRead((Resolve-Path -LiteralPath $path).Path)
    try {
        if ($file.Length -gt 16MB -or (Get-FileHash -InputStream $file -Algorithm SHA256).Hash -ne
            'B12A2C4EE8BE317422451FC7DCF8EE20A71B5EA7EF9AD73DDD825A25316227A5') {
            throw 'Use the verified official scrcpy 5.0.1 Windows x64 ZIP.'
        }
        $file.Position = 0
        Add-Type -AssemblyName System.IO.Compression
        return [IO.Compression.ZipArchive]::new($file, [IO.Compression.ZipArchiveMode]::Read)
    } catch {
        $file.Dispose()
        throw
    }
}

function Write-AndroidEntry($entry, [string]$folder) {
    $destination = Join-Path $folder $entry.Name
    $temporary = Join-Path $folder ([IO.Path]::GetRandomFileName())
    $created = $false
    try {
        $output = [IO.File]::Open($temporary, [IO.FileMode]::CreateNew)
        $created = $true
        try {
            $inputStream = $entry.Open()
            try { $inputStream.CopyTo($output) }
            finally { $inputStream.Dispose() }
        } finally { $output.Dispose() }

        # Replace the directory entry so staging never writes through an existing hard link.
        if (Test-Path -LiteralPath $destination) {
            if ((Get-Item -LiteralPath $destination -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) {
                throw 'Unexpected Android helper file link.'
            }
            [IO.File]::Replace($temporary, $destination, [NullString]::Value)
        } else {
            [IO.File]::Move($temporary, $destination)
        }
        $created = $false
    } finally {
        if ($created) { [IO.File]::Delete($temporary) }
    }
}

$projectPath = Join-Path $PSScriptRoot 'XenoCapture\XenoCapture.csproj'
$artifactsPath = Join-Path $PSScriptRoot 'artifacts'
$engine = Join-Path $PSScriptRoot 'rust'
$variant = if ($Standalone) { 'standalone' } else { 'portable' }
if (!$LegacyGpu) { $variant = "open-$variant" }
if ($Rust) { $variant = "rust-$variant" }
$signingArgs = @()
if ($SignedNativeDirectory -or $PublisherSha256) {
    if ($LegacyGpu -or !$Rust -or !$Standalone -or !$SignedNativeDirectory -or !$PublisherSha256) {
        throw 'Signed packaging requires -Rust -Standalone, -SignedNativeDirectory and -PublisherSha256.'
    }
    $signedRoot = (Get-Item -LiteralPath $SignedNativeDirectory -Force).FullName
    if ($signedRoot -match '[;,%$*?]' -or $signedRoot.StartsWith('\\')) {
        throw 'Use a local signing directory without MSBuild metacharacters.'
    }
    $verify = Join-Path $PSScriptRoot 'tools/Test-XenoSignatures.ps1'
    $nativeHashes = & $verify -Directory $signedRoot -PublisherSha256 $PublisherSha256 -NativeOnly
    $signingArgs = @("-p:XenoSignedNativeDirectory=$signedRoot")
    $variant = 'rust-signed-standalone'
}
$publishPath = Join-Path $artifactsPath $variant
if ($SignedNativeDirectory -and (Test-Path -LiteralPath $publishPath)) {
    throw 'Signed packaging requires a fresh output directory.'
}
foreach ($directory in $artifactsPath, $publishPath) {
    if ((Test-Path -LiteralPath $directory) -and
        ((Get-Item -LiteralPath $directory -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw 'Unexpected publish directory link.'
    }
}

$archive = $null
try {
    if (!$LegacyGpu -and (Test-Path -LiteralPath $publishPath)) {
        # Never publish over stale content, a linked subdirectory or a prior signed stage.
        & (Join-Path $PSScriptRoot 'tools/Test-OpenPackage.ps1') -Directory $publishPath -Managed:(!$Rust) -WithAndroid:([bool]$AndroidUsbArchive) -Preflight
    }
    if ($AndroidUsbArchive) { $archive = Open-VerifiedAndroidArchive $AndroidUsbArchive }
    if (!$LegacyGpu -and !$SignedNativeDirectory) {
        & (Join-Path $PSScriptRoot 'tools/Build-OpenNative.ps1') -Managed:(!$Rust)
    } elseif ($Rust -and !$SignedNativeDirectory) {
        $target = Join-Path $engine 'target'
        foreach ($path in $engine, $target, (Join-Path $target 'release')) {
            if ((Test-Path -LiteralPath $path) -and
                ((Get-Item -LiteralPath $path -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
                throw 'Unexpected Rust directory link.'
            }
        }
        Push-Location -LiteralPath $engine
        try {
            & cargo build --offline --locked --release --target-dir $target
            if ($LASTEXITCODE -ne 0) { throw 'Rust engine build failed.' }
        } finally { Pop-Location }
    }
    $engineFlags = @("-p:XenoRust=$($Rust.IsPresent)", "-p:XenoOpenRuntime=$(!$LegacyGpu)")
    if ($NoRestore) { $engineFlags += '--no-restore' }
    if ($Standalone) {
        & dotnet publish $projectPath @engineFlags @signingArgs -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=None -o $publishPath --nologo
    } else {
        & dotnet publish $projectPath @engineFlags -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -p:DebugType=None -o $publishPath --nologo
    }
    if ($LASTEXITCODE -ne 0) { throw 'Xeno Capture build failed.' }
    if ($SignedNativeDirectory) {
        $published = & $verify -Directory $publishPath -PublisherSha256 $PublisherSha256 -NativeOnly
        foreach ($name in $nativeHashes.Keys) {
            if ($nativeHashes[$name] -ne $published[$name]) { throw "Published file changed for $name." }
        }
        Write-Warning 'The executable still requires signing. Run tools/Test-XenoSignatures.ps1 on the final folder after signing.'
    }
    if ($Rust) {
        $guide = Join-Path $publishPath 'RUST PREVIEW.txt'
        if ((Test-Path -LiteralPath $guide) -and
            ((Get-Item -LiteralPath $guide -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw 'Unexpected Rust preview guide link.'
        }
        $sourceGuide = Join-Path $engine 'RUST PREVIEW.txt'
        if ($SignedNativeDirectory) {
            $notes = ((Get-Content -LiteralPath $sourceGuide -Raw) -split 'This is an unsigned local preview\.', 2)[0]
            Set-Content -LiteralPath $guide -Value $notes.TrimEnd() -Encoding UTF8
        } else {
            Copy-Item -LiteralPath $sourceGuide -Destination $guide
        }
    }

    if ($archive) {
        $helperDirectory = [IO.Directory]::CreateDirectory((Join-Path $publishPath 'android'))
        if ($helperDirectory.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Unexpected Android helper directory link.' }
        $entries = @($archive.Entries | Where-Object {
            $_.FullName -match '^scrcpy-win64-v5\.0\.1/[^/\\]+$' -and $_.Name -notmatch '\.(bat|vbs)$'
        })
        if ($entries.Count -ne 14) { throw 'The Android helper ZIP layout differs from the expected package.' }
        $legacyAdb = @('adb.exe', 'AdbWinApi.dll', 'AdbWinUsbApi.dll')
        foreach ($entry in $entries) {
            if ($entry.Name -notin $legacyAdb) { Write-AndroidEntry $entry $helperDirectory.FullName }
        }
    }
} finally {
    if ($archive) { $archive.Dispose() }
}
if (!$LegacyGpu) {
    foreach ($name in 'LICENSE','README.md','QUICK START.txt','THIRD-PARTY NOTICES.txt','PRIVACY.md','SIGNING.md') {
        $destination = Join-Path $publishPath $name
        if ((Test-Path -LiteralPath $destination) -and
            ((Get-Item -LiteralPath $destination -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw 'Unexpected link in documentation.'
        }
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot $name) -Destination $destination
    }
    & (Join-Path $PSScriptRoot 'tools/Test-OpenPackage.ps1') -Directory $publishPath -Managed:(!$Rust) -WithAndroid:([bool]$AndroidUsbArchive)
}
Write-Output (Join-Path $publishPath 'XenoCapture.exe')
