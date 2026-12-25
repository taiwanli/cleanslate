# CleanSlate static checks (offline, no build required).
# Catches regressions that unit tests cannot observe: malformed XML/XAML,
# broken XAML event handlers, certificate validation bypasses, committed private keys,
# duplicated PendingFileRenameOperations writers and version drift.
param()

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
Set-Location $root

$failures = New-Object System.Collections.Generic.List[string]
function Fail([string]$message) { $script:failures.Add($message) }

# 1. Release metadata and bundled artifacts.
& pwsh -NoProfile -File (Join-Path $PSScriptRoot "check-release-readiness.ps1") -Quiet
if ($LASTEXITCODE -ne 0) { Fail "check-release-readiness.ps1 未通过" }

# 2. All project and XAML files must be well-formed XML.
$xmlFiles = Get-ChildItem -Path src, tests, installer -Recurse -File -Include *.csproj, *.xaml, *.props -ErrorAction SilentlyContinue |
    Where-Object { $_.FullName -notmatch '\\(bin|obj)\\' }
foreach ($file in $xmlFiles) {
    try {
        [void][xml](Get-Content -LiteralPath $file.FullName -Raw)
    } catch {
        Fail "XML 解析失败：$($file.FullName) - $($_.Exception.Message)"
    }
}

# 3. Every event handler referenced by MainWindow.xaml must exist in MainWindow.xaml.cs.
$xamlPath = Join-Path $root "src\CleanSlate.App\MainWindow.xaml"
$codePath = Join-Path $root "src\CleanSlate.App\MainWindow.xaml.cs"
if ((Test-Path $xamlPath) -and (Test-Path $codePath)) {
    $xaml = Get-Content -LiteralPath $xamlPath -Raw
    $code = Get-Content -LiteralPath $codePath -Raw
    $handlers = [regex]::Matches($xaml, '(?<![A-Za-z0-9_])(?:Click|Checked|Unchecked|SelectionChanged|TextChanged|Loaded|Drop|DragOver)="([A-Za-z_][A-Za-z0-9_]*)"') |
        ForEach-Object { $_.Groups[1].Value } | Sort-Object -Unique
    foreach ($h in $handlers) {
        if ($code -notmatch ("\b" + [regex]::Escape($h) + "\s*\(")) {
            Fail "MainWindow.xaml 引用了不存在的事件处理器：$h"
        }
    }
}

# 4. No committed private keys and no TLS validation bypasses in product code.
$textFiles = Get-ChildItem -Path src, docs, tools, tests, .github -Recurse -File -Include *.cs, *.ps1, *.json, *.md, *.yml, *.yaml, *.pem -ErrorAction SilentlyContinue |
    Where-Object { $_.FullName -notmatch '\\(bin|obj|TestResults)\\' }
foreach ($file in $textFiles) {
    $text = Get-Content -LiteralPath $file.FullName -Raw -ErrorAction SilentlyContinue
    if ($null -eq $text) { continue }
    if ($text -match '-----BEGIN (RSA )?PRIVATE KEY-----') {
        Fail "仓库中出现私钥 PEM 标记：$($file.FullName)"
    }
    if ($file.FullName -match '\\src\\' -and $text -match 'ServerCertificateValidationCallback\s*=|DangerousAcceptAnyServerCertificateValidator|CertificateValidationCallback\s*=') {
        Fail "产品源码包含证书校验绕过：$($file.FullName)"
    }
}

# 5. Only PendingDeleteQueue.cs may write the PendingFileRenameOperations registry value.
$csFiles = Get-ChildItem -Path src -Recurse -File -Filter *.cs | Where-Object { $_.FullName -notmatch '\\(bin|obj)\\' }
foreach ($file in $csFiles) {
    $text = Get-Content -LiteralPath $file.FullName -Raw
    if ($text -match 'ValueName\s*=\s*"PendingFileRenameOperations"' -and $file.Name -ne "PendingDeleteQueue.cs") {
        Fail "PendingFileRenameOperations 写入逻辑只允许存在于 PendingDeleteQueue.cs：$($file.FullName)"
    }
}

$selfUpdatePath = Join-Path $root "src\CleanSlate.App\Services\SelfUpdateService.cs"
if (Test-Path $selfUpdatePath) {
    $selfUpdate = Get-Content -LiteralPath $selfUpdatePath -Raw
    if ($selfUpdate -match '"http://') { Fail "SelfUpdateService 不得内嵌明文 HTTP 地址" }
    if ($selfUpdate -notmatch 'IsAllowedUpdateUrl') { Fail "SelfUpdateService 缺少地址限制检查" }
}

# 6. New feature services must exist and expose their policy/safety gates.
foreach ($pair in @(
    @("src\CleanSlate.App\Services\RecoveryCenterService.cs", "RestoreTask"),
    @("src\CleanSlate.App\Services\BackgroundGovernanceService.cs", "IsProtectedTask"),
    @("src\CleanSlate.App\Services\UninstallRulePackService.cs", "ProtectedSkipped"),
    @("src\CleanSlate.App\Services\HealthInspectionService.cs", "Cancelled"),
    @("src\CleanSlate.App\Services\SelfUpdateService.cs", "RollbackLastInstall"),
    @("src\CleanSlate.Uninstall\PendingDeleteQueue.cs", "IsCleanSlateOwned"),
    @("src\CleanSlate.Safety\PolicyAuditLog.cs", "RecordBlocked")
)) {
    $path = Join-Path $root $pair[0]
    if (-not (Test-Path -LiteralPath $path)) { Fail "缺少核心文件：$($pair[0])"; continue }
    if ((Get-Content -LiteralPath $path -Raw) -notmatch [regex]::Escape($pair[1])) { Fail "$($pair[0]) 缺少关键成员：$($pair[1])" }
}

if ($failures.Count -gt 0) {
    Write-Host "Static check: FAILED ($($failures.Count))" -ForegroundColor Red
    foreach ($f in $failures) { Write-Host " - $f" -ForegroundColor Red }
    exit 1
}

Write-Host "Static check: OK ($($xmlFiles.Count) XML files, $($handlers.Count) MainWindow handlers, $($csFiles.Count) C# files)"
exit 0