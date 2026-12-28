# Fail closed on extra files (including hidden files), redirected folders,
# mixed versions, a legacy NGX bridge, or an unexpected Android payload.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Directory,
    [switch]$Managed,
    [switch]$WithAndroid,
    [switch]$Preflight
)
$ErrorActionPreference = 'Stop'
$root = Get-Item -LiteralPath $Directory -Force
if (!$root.PSIsContainer -or $root.PSProvider.Name -ne 'FileSystem') { throw 'Expected a package directory.' }
$repo = Split-Path -Parent $PSScriptRoot
$version = ([xml](Get-Content -LiteralPath (Join-Path $repo 'XenoCapture/XenoCapture.csproj') -Raw)).Project.PropertyGroup.Version |
    Where-Object { $_ } | Select-Object -First 1
$own = @('XenoCapture.exe','gpu/XenoFlowBridge.dll')
if ($Managed) { $own += 'gpu/vfg/XenoVfgBridge.dll' } else { $own += 'xeno_core.dll' }
$allowed = @{}
foreach ($name in $own) { $allowed[$name] = $null }
if (!$Managed) { $allowed['RUST PREVIEW.txt'] = $null }
foreach ($name in 'LICENSE','README.md','QUICK START.txt','THIRD-PARTY NOTICES.txt','PRIVACY.md','SIGNING.md') {
    $allowed[$name] = (Get-FileHash -LiteralPath (Join-Path $repo $name)).Hash
}
if ($WithAndroid) {
    $source = Join-Path $repo 'XenoCapture/Engine/AndroidUsbCaptureBackend.cs'
    $entries = Select-String -LiteralPath $source -Pattern '^\s*\("([A-Za-z0-9._-]+)", "([0-9A-F]{64})"\)'
    if ($entries.Count -ne 11) { throw 'Check the Android file manifest.' }
    foreach ($entry in $entries) {
        $allowed["android/" + $entry.Matches[0].Groups[1].Value] = $entry.Matches[0].Groups[2].Value
    }
}
function Test-XenoDirectory([string]$Folder, [string]$Prefix) {
    if ((Get-Item -LiteralPath $Folder -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) {
        throw 'Package cannot contain directory links.'
    }
    foreach ($file in Get-ChildItem -LiteralPath $Folder -Force) {
        $relative = $Prefix + $file.Name
        if ($file.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Package cannot contain links.' }
        if ($file.PSIsContainer) {
            if (!($relative -ceq 'gpu' -or ($Managed -and $relative -ceq 'gpu/vfg') -or
                ($WithAndroid -and $relative -ceq 'android'))) { throw "Unexpected directory $relative." }
            Test-XenoDirectory $file.FullName ($relative + '/')
            continue
        }
        if ($relative -cnotin $allowed.Keys) { throw "Unexpected package file $relative." }
        if ($Preflight) { continue }
        if ($allowed[$relative] -and (Get-FileHash -LiteralPath $file.FullName).Hash -ne $allowed[$relative]) {
            throw "Unexpected file content for $relative."
        }
        if ($relative -in $own) {
            if ($file.VersionInfo.ProductName -cne 'Xeno Capture' -or $file.VersionInfo.ProductVersion -cne $version) {
                throw "Unexpected product or version for $relative."
            }
        }
        $allowed.Remove($relative)
    }
}
Test-XenoDirectory $root.FullName ''
if ($Preflight) { return }
if ($allowed.Count) { throw "Incomplete package. Missing $($allowed.Keys -join ', ')." }
$flow = [Text.Encoding]::ASCII.GetString([IO.File]::ReadAllBytes((Join-Path $root.FullName 'gpu/XenoFlowBridge.dll')))
if ($flow -match 'XenoVsr|NVSDK_NGX|nvngx_' -or $flow -notmatch 'XenoOfCreate' -or
    $flow -notmatch 'XenoOfEvaluate' -or $flow -notmatch 'XenoOfDestroy') { throw 'Unexpected optical flow bridge.' }
Write-Host "Verified open package, Xeno Capture $version, Android helpers = $($WithAndroid.IsPresent)."
