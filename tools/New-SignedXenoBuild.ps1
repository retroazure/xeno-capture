# Windows SDK signer for first-party Xeno binaries. Never export a key.
[CmdletBinding(DefaultParameterSetName='Sign')]
param(
    [Parameter(Mandatory, ParameterSetName='Check')][switch]$CheckOnly,
    [Parameter(Mandatory, ParameterSetName='Sign')][ValidatePattern('^[0-9a-fA-F]{64}$')][string]$PublisherSha256,
    [Parameter(Mandatory, ParameterSetName='Sign')][uri]$TimestampUrl,
    [Parameter(ParameterSetName='Sign')][string]$AndroidUsbArchive
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$root = Split-Path -Parent $PSScriptRoot
$kits = Join-Path ([Environment]::GetFolderPath('ProgramFilesX86')) 'Windows Kits\10\bin'
$tool = Get-ChildItem -LiteralPath $kits -Directory | Where-Object { $_.Name -match '^10\.0\.\d+\.0$' } |
    Sort-Object { [version]$_.Name } -Descending |
    ForEach-Object { Join-Path $_.FullName 'x64\signtool.exe' } |
    Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } | Select-Object -First 1
if (!$tool) { throw 'Install Windows SDK Signing Tools for Desktop Apps.' }
$signature = Get-AuthenticodeSignature -LiteralPath $tool
if ($signature.Status -ne 'Valid' -or
    $signature.SignerCertificate.Subject -notmatch '(^|, )O=Microsoft Corporation(,|$)') {
    throw 'Windows SDK SignTool failed publisher verification.'
}

# Select by the SHA-256 fingerprint of the public certificate. Only count
# store entries in check mode. Do not print certificate identities or keys.
$sha = [Security.Cryptography.SHA256]::Create()
try {
    $certificates = @(Get-ChildItem -LiteralPath Cert:\CurrentUser\My -CodeSigningCert |
        Where-Object { $_.HasPrivateKey -and $_.Subject -ne $_.Issuer -and
            $_.NotBefore -le [datetime]::Now -and $_.NotAfter -gt [datetime]::Now })
    if ($CheckOnly) {
        Write-Output "Microsoft SignTool verified. Current-user signing candidates = $($certificates.Count)."
        return
    }
    $match = @($certificates | Where-Object {
        [BitConverter]::ToString($sha.ComputeHash($_.RawData)).Replace('-', '') -eq $PublisherSha256
    })
} finally { $sha.Dispose() }
if ($match.Count -ne 1 -or !$match[0].Verify()) {
    throw 'A matching trusted code-signing certificate is required in CurrentUser\My.'
}
if (!$TimestampUrl.IsAbsoluteUri -or $TimestampUrl.Scheme -ne 'https' -or
    $TimestampUrl.UserInfo -or $TimestampUrl.Query -or $TimestampUrl.Fragment) {
    throw 'Use an HTTPS RFC 3161 timestamp service URL without credentials or a query.'
}
$selector = $match[0].Thumbprint
$timestamp = $TimestampUrl.AbsoluteUri

function Invoke-XenoSignature([string]$Path) {
    if ((Get-Item -LiteralPath $Path -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) {
        throw 'Refusing to sign a link.'
    }
    # SignTool uses the certificate thumbprint as a store selector only.
    & $tool sign /q /s My /sha1 $selector /fd SHA256 /tr $timestamp /td SHA256 $Path
    if ($LASTEXITCODE -ne 0) { throw 'Signing or timestamping failed.' }
    & $tool verify /q /pa /tw $Path
    if ($LASTEXITCODE -ne 0) { throw 'Signature or timestamp verification failed.' }
}

$artifacts = Join-Path $root 'artifacts'
$stage = Join-Path $artifacts 'rust-open-standalone'
$final = Join-Path $artifacts 'rust-signed-standalone'
if ((Test-Path -LiteralPath $stage) -or (Test-Path -LiteralPath $final)) {
    throw 'Use a clean checkout. Existing build folders will not be overwritten.'
}
$build = Join-Path $root 'build.ps1'
& $build -Rust -Standalone
foreach ($relative in 'xeno_core.dll','gpu/XenoFlowBridge.dll') {
    $path = $stage
    foreach ($segment in $relative.Split('/')) {
        $path = Join-Path $path $segment
        if ((Get-Item -LiteralPath $path -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) {
            throw 'Unexpected link in the build output.'
        }
    }
    Invoke-XenoSignature $path
}
# The executable here still expects unsigned hashes. Only distribute $final.
& $build -Rust -Standalone -SignedNativeDirectory $stage -PublisherSha256 $PublisherSha256 -AndroidUsbArchive $AndroidUsbArchive
Invoke-XenoSignature (Join-Path $final 'XenoCapture.exe')
& (Join-Path $PSScriptRoot 'Test-XenoSignatures.ps1') -Directory $final -PublisherSha256 $PublisherSha256
Write-Output "Signed Xeno output verified in $final"
