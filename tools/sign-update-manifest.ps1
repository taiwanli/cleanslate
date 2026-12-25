# Sign a CleanSlate update manifest with the offline RSA private key.
# The private key must never be committed or uploaded to the repository.
# Usage:
#   pwsh -File tools/sign-update-manifest.ps1 -Version 0.6.0 `
#     -AssetPath dist\CleanSlate-portable-win-x64-<stamp>.zip `
#     -DownloadUrl https://github.com/taiwanli/cleanslate/releases/download/v0.6.0/<zip name> `
#     -PrivateKeyPath ..\cleanslate-release-private-key.pem `
#     -OutputPath dist\update-manifest.json
param(
    [Parameter(Mandatory = $true)][string]$Version,
    [Parameter(Mandatory = $true)][string]$AssetPath,
    [Parameter(Mandatory = $true)][string]$DownloadUrl,
    [Parameter(Mandatory = $true)][string]$PrivateKeyPath,
    [string]$OutputPath = "dist\update-manifest.json"
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
Set-Location $root

if (-not (Test-Path -LiteralPath $AssetPath)) { throw "Asset not found: $AssetPath" }
if (-not (Test-Path -LiteralPath $PrivateKeyPath)) { throw "Private key not found: $PrivateKeyPath" }

$normalizedVersion = $Version.Trim().TrimStart('v', 'V')
if ($normalizedVersion -notmatch '^\d+\.\d+\.\d+([+-][0-9A-Za-z.-]+)?$') {
    throw "Invalid version: $Version"
}

$uri = $null
if (-not [Uri]::TryCreate($DownloadUrl.Trim(), [UriKind]::Absolute, [ref]$uri)) {
    throw "Invalid download URL: $DownloadUrl"
}
if ($uri.Scheme -ne [Uri]::UriSchemeHttps -and -not ($uri.Scheme -eq [Uri]::UriSchemeHttp -and $uri.IsLoopback)) {
    throw "DownloadUrl must use HTTPS (loopback HTTP is allowed only for local tests)."
}

$assetName = [IO.Path]::GetFileName($AssetPath)
if ([string]::IsNullOrWhiteSpace($assetName) -or $assetName.Contains('..')) {
    throw "Invalid asset file name."
}

$sha256 = (Get-FileHash -LiteralPath $AssetPath -Algorithm SHA256).Hash.ToLowerInvariant()
$size = (Get-Item -LiteralPath $AssetPath).Length
$payload = "$normalizedVersion`n$assetName`n$sha256`n$($DownloadUrl.Trim())"

$pem = Get-Content -LiteralPath $PrivateKeyPath -Raw
$rsa = [System.Security.Cryptography.RSA]::Create()
try {
    $rsa.ImportFromPem($pem)
    $signatureBytes = $rsa.SignData(
        [Text.Encoding]::UTF8.GetBytes($payload),
        [System.Security.Cryptography.HashAlgorithmName]::SHA256,
        [System.Security.Cryptography.RSASignaturePadding]::Pkcs1)
} finally {
    $rsa.Dispose()
}

$manifest = [ordered]@{
    version = $normalizedVersion
    assetName = $assetName
    downloadUrl = $DownloadUrl.Trim()
    sha256 = $sha256
    signatureAlgorithm = "RSA-SHA256"
    signature = [Convert]::ToBase64String($signatureBytes)
    size = $size
    publishedUtc = [DateTime]::UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ")
}

$fullOutput = [IO.Path]::GetFullPath($OutputPath)
$outDir = Split-Path -Parent $fullOutput
if ($outDir -and -not (Test-Path -LiteralPath $outDir)) {
    New-Item -ItemType Directory -Path $outDir -Force | Out-Null
}
$json = $manifest | ConvertTo-Json -Depth 4
[IO.File]::WriteAllText($fullOutput, $json + "`n", [Text.UTF8Encoding]::new($false))

Write-Host "Manifest written: $OutputPath"
Write-Host "Version: $normalizedVersion"
Write-Host "Asset: $assetName ($size bytes)"
Write-Host "SHA256: $sha256"
Write-Host "Signing payload:"
Write-Host $payload