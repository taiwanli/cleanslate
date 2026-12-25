# Build CleanSlate installer (Inno Setup)
# Prerequisites: Inno Setup 6 (ISCC.exe). Publish output at dist\App (self-contained).
# Usage:
#   pwsh tools/build-installer.ps1 [-Version 0.4.0] [-SkipPublish]
#   pwsh tools/build-installer.ps1 -Sign -CertificateThumbprint <sha1>
#   pwsh tools/build-installer.ps1 -Sign -PfxPath cert.pfx -PfxPassword <password>
param(
    [string]$Version = "0.4.0",
    [switch]$SkipPublish,
    [switch]$Sign,
    [string]$CertificateThumbprint = "",
    [string]$PfxPath = "",
    [string]$PfxPassword = "",
    [string]$TimestampUrl = "http://timestamp.digicert.com"
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
Set-Location $root

$isscc = @(
    "C:\Program Files (x86)\Inno Setup 6\ISCC.exe",
    "C:\Program Files\Inno Setup 6\ISCC.exe",
    "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe"
) | Where-Object { Test-Path $_ } | Select-Object -First 1

if (-not $isscc) {
    throw "ISCC.exe not found. Install Inno Setup 6 first."
}

if (-not $SkipPublish) {
    Write-Host "Publishing self-contained app..."
    $publishParams = @{ Configuration = "Release"; Output = "dist"; Runtime = "win-x64"; Sign = $Sign }
    if ($Sign) {
        $publishParams["CertificateThumbprint"] = $CertificateThumbprint
        $publishParams["PfxPath"] = $PfxPath
        $publishParams["PfxPassword"] = $PfxPassword
        $publishParams["TimestampUrl"] = $TimestampUrl
    }
    & "$PSScriptRoot\publish-portable.ps1" @publishParams
}

if (-not (Test-Path "dist\App\CleanSlate.exe")) {
    throw "dist\App\CleanSlate.exe missing — publish first."
}

New-Item -ItemType Directory -Force -Path "dist\installer" | Out-Null
Write-Host "Compiling installer with $isscc ..."
& $isscc "/DMyAppVersion=$Version" "installer\CleanSlate.iss"
if ($LASTEXITCODE -ne 0) { throw "ISCC failed with exit $LASTEXITCODE" }

$installers = @(Get-ChildItem "dist\installer\*.exe")
if ($Sign -and $installers.Count -gt 0) {
    $signParams = @{ Path = ($installers | ForEach-Object { $_.FullName }); TimestampUrl = $TimestampUrl }
    if ($CertificateThumbprint) { $signParams["CertificateThumbprint"] = $CertificateThumbprint }
    if ($PfxPath) { $signParams["PfxPath"] = $PfxPath }
    if ($PfxPassword) { $signParams["PfxPassword"] = $PfxPassword }
    & "$PSScriptRoot\sign-artifacts.ps1" @signParams
}

$installers | ForEach-Object {
    $hash = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash
    Set-Content -LiteralPath ($_.FullName + ".sha256") -Value "$hash  $($_.Name)" -Encoding ascii
    Write-Host "Installer: $($_.FullName) ($([math]::Round($_.Length/1MB,1)) MB)"
    Write-Host "SHA256: $hash"
}