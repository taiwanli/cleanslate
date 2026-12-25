# Optional Authenticode signing for CleanSlate artifacts.
# Usage:
#   pwsh tools/sign-artifacts.ps1 -Path dist\App\CleanSlate*.exe -CertificateThumbprint <sha1>
#   pwsh tools/sign-artifacts.ps1 -Path dist\App\CleanSlate*.exe -PfxPath cert.pfx -PfxPassword <password>
# If neither a certificate thumbprint nor a PFX is supplied the script fails with a clear message.
# Signing is optional for local/dev builds; release builds should pass a certificate and verify the signature.
param(
    [string[]]$Path = @(),
    [string]$CertificateThumbprint = "",
    [string]$PfxPath = "",
    [string]$PfxPassword = "",
    [string]$TimestampUrl = "http://timestamp.digicert.com",
    [string]$SignToolPath = "",
    [switch]$Verify
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
Set-Location $root

if ($Path.Count -eq 0) {
    $defaultTargets = @(
        "dist\App\CleanSlate.exe",
        "dist\App\CleanSlate.dll",
        "dist\App\CleanSlate.Cli.exe",
        "dist\App\CleanSlate.Cli.dll",
        "dist\App\CleanSlate.ElevatedHelper.exe",
        "dist\App\CleanSlate.ElevatedHelper.dll"
    )
    $Path = $defaultTargets | Where-Object { Test-Path $_ }
}

$files = @()
foreach ($item in $Path) {
    if (Test-Path -LiteralPath $item -PathType Container) {
        $files += Get-ChildItem -LiteralPath $item -File | Where-Object { $_.Name -like "CleanSlate*" -and $_.Extension -in ".exe", ".dll" }
    } elseif (Test-Path -LiteralPath $item -PathType Leaf) {
        $files += Get-Item -LiteralPath $item
    } else {
        throw "Signing target not found: $item"
    }
}

if ($files.Count -eq 0) {
    throw "No signing targets found."
}

if (-not $SignToolPath) {
    $cmd = Get-Command "signtool.exe" -ErrorAction SilentlyContinue
    if ($cmd) {
        $SignToolPath = $cmd.Source
    } else {
        $candidates = @(
            "${env:ProgramFiles(x86)}\Windows Kits\10\bin\*\x64\signtool.exe",
            "$env:ProgramFiles\Windows Kits\10\bin\*\x64\signtool.exe"
        )
        $SignToolPath = Get-ChildItem -Path $candidates -ErrorAction SilentlyContinue |
            Sort-Object FullName -Descending | Select-Object -First 1 -ExpandProperty FullName
    }
}
if (-not $SignToolPath -or -not (Test-Path -LiteralPath $SignToolPath)) {
    throw "signtool.exe not found. Install the Windows SDK or pass -SignToolPath."
}

$certArgs = @()
if ($CertificateThumbprint) {
    $thumb = ($CertificateThumbprint -replace "\s", "").ToUpperInvariant()
    $certArgs = @("/sha1", $thumb)
} elseif ($PfxPath) {
    if (-not (Test-Path -LiteralPath $PfxPath)) { throw "PFX file not found: $PfxPath" }
    $certArgs = @("/f", (Resolve-Path -LiteralPath $PfxPath).Path)
    if ($PfxPassword) { $certArgs += @("/p", $PfxPassword) }
} else {
    throw "No certificate supplied. Pass -CertificateThumbprint (cert store) or -PfxPath/-PfxPassword."
}

foreach ($file in $files) {
    $signArgs = @("sign", "/fd", "SHA256", "/tr", $TimestampUrl, "/td", "SHA256") + $certArgs + @($file.FullName)
    & $SignToolPath @signArgs
    if ($LASTEXITCODE -ne 0) { throw "signtool sign failed for $($file.FullName) (exit $LASTEXITCODE)" }
    Write-Host "Signed: $($file.FullName)"

    if ($Verify) {
        & $SignToolPath verify /pa /v $file.FullName | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "signtool verify failed for $($file.FullName) (exit $LASTEXITCODE)" }
        Write-Host "Verified: $($file.FullName)"
    }
}