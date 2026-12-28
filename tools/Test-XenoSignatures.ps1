# Verify only the first-party Windows binaries. No file is signed, modified or uploaded.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Directory,
    [Parameter(Mandatory)][ValidatePattern('^[0-9a-fA-F]{64}$')][string]$PublisherSha256,
    [switch]$NativeOnly
)
$ErrorActionPreference = 'Stop'
$root = Get-Item -LiteralPath $Directory -Force
if (!$root.PSIsContainer -or $root.PSProvider.Name -ne 'FileSystem' -or
    ($root.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
    throw 'Expected a local signing directory without links.'
}
$files = @('xeno_core.dll', 'gpu/XenoFlowBridge.dll')
if (!$NativeOnly) { $files += 'XenoCapture.exe' }
$digests = @{}
$sha = [Security.Cryptography.SHA256]::Create()
try {
    foreach ($name in $files) {
        $path = $root.FullName
        foreach ($part in $name.Split('/')) {
            $path = Join-Path $path $part
            if ((Get-Item -LiteralPath $path -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) {
                throw "Unexpected link for $name."
            }
        }
        # Keep the verified bytes stable until the hash is recorded.
        $stream = [IO.File]::Open($path, 'Open', 'Read', 'Read')
        try {
            $signature = Get-AuthenticodeSignature -LiteralPath $path
            if ($signature.Status -ne 'Valid' -or $signature.SignatureType -ne 'Authenticode' -or
                !$signature.SignerCertificate -or !$signature.TimeStamperCertificate) {
                throw "A trusted, timestamped embedded Authenticode signature is required for $name."
            }
            $certHash = [BitConverter]::ToString($sha.ComputeHash($signature.SignerCertificate.RawData)).Replace('-', '')
            if ($certHash -ne $PublisherSha256) { throw "Unexpected publisher certificate for $name." }
            $digests[$name] = (Get-FileHash -InputStream $stream -Algorithm SHA256).Hash
        } finally { $stream.Dispose() }
    }
} finally { $sha.Dispose() }
if ($NativeOnly) { return $digests }
Write-Output "Verified the publisher and embedded signatures for $($files.Count) Xeno binaries."
