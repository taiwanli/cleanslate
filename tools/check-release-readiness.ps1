# CleanSlate release readiness checklist (static, offline).
# Verifies version consistency, changelog, bundled rule pack, update public key,
# and presence of the release/update scripts. Exits non-zero on any violation.
param(
    [switch]$Quiet
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
Set-Location $root

$failures = New-Object System.Collections.Generic.List[string]
function Fail([string]$message) { $script:failures.Add($message) }
function Check([bool]$condition, [string]$message) { if (-not $condition) { Fail $message } }

function Read-Text([string]$relative) {
    $path = Join-Path $root $relative
    if (-not (Test-Path -LiteralPath $path)) { Fail "缺少文件：$relative"; return "" }
    return (Get-Content -LiteralPath $path -Raw)
}

$props = Read-Text "Directory.Build.props"
$iss = Read-Text "installer\CleanSlate.iss"
$buildInstaller = Read-Text "tools\build-installer.ps1"
$changelog = Read-Text "CHANGELOG.md"
$readme = Read-Text "README.md"
$smoke = Read-Text "tests\CleanSlate.UiSmokeTests\MainWindowSmokeTests.cs"

$m1 = [regex]::Match($props, '<Version>\s*([0-9]+\.[0-9]+\.[0-9]+[^<]*)\s*</Version>')
$m2 = [regex]::Match($iss, '#define\s+MyAppVersion\s+"([^"]+)"')
$m3 = [regex]::Match($buildInstaller, '\[string\]\$Version\s*=\s*"([^"]+)"')
$m4 = [regex]::Match($smoke, '当前版本"\)\.And\.Contain\("([^"]+)"\)')

$versions = @($m1.Groups[1].Value, $m2.Groups[1].Value, $m3.Groups[1].Value, $m4.Groups[1].Value)
$version = $m1.Groups[1].Value
Check ($version -match '^[0-9]+\.[0-9]+\.[0-9]+$') "Directory.Build.props 中的版本号无效：'$version'"
foreach ($v in $versions) { Check ($v -eq $version) "版本号不一致：$($versions -join ' / ')" }
Check ($changelog -match [regex]::Escape("## [$version]")) "CHANGELOG.md 缺少 ## [$version] 条目"
Check ($readme -match [regex]::Escape("SemVer：``$version``")) "README.md 未声明 SemVer：$version"

$rulesPath = Join-Path $root "docs\rules\uninstall-rules.json"
if (-not (Test-Path -LiteralPath $rulesPath)) {
    Fail "缺少内置卸载规则包 docs\rules\uninstall-rules.json"
} else {
    try {
        $pack = Get-Content -LiteralPath $rulesPath -Raw | ConvertFrom-Json
        Check ($pack.schemaVersion -eq 1) "内置规则包 schemaVersion 必须为 1"
        Check (-not [string]::IsNullOrWhiteSpace($pack.version)) "内置规则包缺少 version"
        Check ($pack.rules.Count -ge 5) "内置规则包至少应包含 5 条规则，当前 $($pack.rules.Count) 条"
        $ids = @($pack.rules | ForEach-Object { $_.id })
        Check (($ids | Sort-Object -Unique).Count -eq $ids.Count) "内置规则包存在重复 id"
        foreach ($r in $pack.rules) {
            Check (-not [string]::IsNullOrWhiteSpace($r.id)) "规则缺少 id"
            Check (-not [string]::IsNullOrWhiteSpace($r.displayName)) "规则 $($r.id) 缺少 displayName"
            Check ($r.matchNames.Count -ge 1) "规则 $($r.id) 的 matchNames 为空"
        }
    } catch {
        Fail "内置规则包不是有效 JSON：$($_.Exception.Message)"
    }
}

foreach ($required in @(
    "docs\release\update-public-key.pem",
    "docs\release\update-manifest.schema.json",
    "docs\release\update-manifest.example.json",
    "tools\sign-update-manifest.ps1",
    "tools\static-check.ps1",
    "tools\publish-portable.ps1",
    "tools\build-installer.ps1",
    ".github\workflows\ci.yml"
)) {
    Check (Test-Path -LiteralPath (Join-Path $root $required)) "缺少发布文件：$required"
}

$pubKeyPath = Join-Path $root "docs\release\update-public-key.pem"
if (Test-Path -LiteralPath $pubKeyPath) {
    $pub = Get-Content -LiteralPath $pubKeyPath -Raw
    Check ($pub -match 'BEGIN PUBLIC KEY' -and $pub -notmatch 'PRIVATE KEY') "update-public-key.pem 必须是公钥且不能包含私钥"
}

$selfUpdate = Read-Text "src\CleanSlate.App\Services\SelfUpdateService.cs"
Check ($selfUpdate -match 'EmbeddedPublicKeyPem') "SelfUpdateService 缺少内嵌公钥"
Check ($selfUpdate -match 'RSASignaturePadding\]::Pkcs1|RSASignaturePadding\.Pkcs1') "SelfUpdateService 缺少 RSA PKCS#1 验签实现"
Check ($selfUpdate -match 'E_UPDATE_ZIP') "SelfUpdateService 缺少 Zip Slip 拒绝逻辑"
Check ($selfUpdate -match 'E_UPDATE_HASH') "SelfUpdateService 缺少 SHA-256 拒绝逻辑"

$ci = Read-Text ".github\workflows\ci.yml"
foreach ($needle in @("UnitTests", "IntegrationTests", "UiSmokeTests", "static-check.ps1", "check-release-readiness.ps1", "publish-portable.ps1", "upload-artifact")) {
    Check ($ci -match [regex]::Escape($needle)) "CI 工作流缺少步骤或引用：$needle"
}

$publish = Read-Text "tools\publish-portable.ps1"
Check ($publish -match 'uninstall-rules\.json') "publish-portable.ps1 未复制内置卸载规则包"

if ($failures.Count -gt 0) {
    Write-Host "Release readiness: FAILED ($($failures.Count))" -ForegroundColor Red
    foreach ($f in $failures) { Write-Host " - $f" -ForegroundColor Red }
    exit 1
}

if (-not $Quiet) {
    Write-Host "Release readiness: OK"
    Write-Host "Version: $version"
    Write-Host "Rule pack: $($pack.version) ($($pack.rules.Count) rules)"
    Write-Host "Update public key: docs/release/update-public-key.pem"
}
exit 0