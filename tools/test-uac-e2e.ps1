# End-to-end UAC test for the elevated helper pipe flow.
# Run from a NON-elevated PowerShell so the UAC prompt is shown. The script:
#   1. builds CleanSlate.ElevatedHelper
#   2. compiles a throwaway harness that calls ElevatedCleanupClient.DeleteFileAsync on a temp file
#   3. waits for the response: accept the UAC prompt -> target file must be deleted
#      (pass -ExpectCancel and click "No" to test the cancellation path instead)
#
# Usage:
#   pwsh tools/test-uac-e2e.ps1                 # accept UAC -> file deleted
#   pwsh tools/test-uac-e2e.ps1 -ExpectCancel   # click "No" on UAC -> E_UAC_CANCELLED
#   pwsh tools/test-uac-e2e.ps1 -CheckOnly      # build helper + compile harness only, do not trigger UAC
param(
    [string]$Configuration = "Release",
    [switch]$ExpectCancel,
    [switch]$CheckOnly,
    [switch]$KeepHarness,
    [int]$TimeoutSeconds = 120
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
Set-Location $root

if (-not $CheckOnly) {
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = [Security.Principal.WindowsPrincipal]::new($identity)
    if ($principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        throw "当前 PowerShell 已提权。UAC 端到端测试必须从非管理员窗口启动，才能观察到 UAC 提示。`n如需验证交互，请以标准用户（或未提权的管理员窗口）运行本脚本。"
    }
}

$helperProj = Join-Path $root "src\CleanSlate.ElevatedHelper\CleanSlate.ElevatedHelper.csproj"
$helperExe = Join-Path $root "src\CleanSlate.ElevatedHelper\bin\$Configuration\net8.0-windows\CleanSlate.ElevatedHelper.exe"
if (-not $CheckOnly -or -not (Test-Path -LiteralPath $helperExe)) {
    Write-Host "Building elevated helper ($Configuration)..."
    & powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $root "tools\dotnet-env.ps1") build $helperProj -c $Configuration --nologo
    if ($LASTEXITCODE -ne 0) { throw "Helper build failed with exit $LASTEXITCODE" }
}
if (-not (Test-Path -LiteralPath $helperExe)) {
    throw "Helper executable not found after build: $helperExe"
}

$harnessDir = Join-Path $env:TEMP ("CleanSlateUacHarness-" + [Guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Path $harnessDir | Out-Null
$escapedProj = [Security.SecurityElement]::Escape($helperProj)
$csproj = @"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net8.0-windows</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
  </PropertyGroup>
  <ItemGroup>
    <ProjectReference Include="$escapedProj" />
  </ItemGroup>
</Project>
"@
[System.IO.File]::WriteAllText((Join-Path $harnessDir "UacHarness.csproj"), $csproj, [System.Text.UTF8Encoding]::new($false))
$program = @'
using System.Security.Principal;
using CleanSlate.ElevatedHelper;

if (args.Length < 3)
{
    Console.Error.WriteLine("usage: UacHarness <helperExe> <targetFile> <expectCancel:0|1>");
    return 2;
}

var helper = args[0];
var target = args[1];
var expectCancel = args[2] == "1";
var principal = new WindowsPrincipal(WindowsIdentity.GetCurrent());
if (principal.IsInRole(WindowsBuiltInRole.Administrator))
{
    Console.Error.WriteLine("HARNESS_ELEVATED: run this harness from a non-elevated process");
    return 3;
}

var client = new ElevatedCleanupClient(helper);
try
{
    var response = await client.DeleteFileAsync(target);
    if (expectCancel)
    {
        var cancelled = response.Code == "E_UAC_CANCELLED" && File.Exists(target);
        Console.WriteLine($"RESULT|{(cancelled ? "PASS" : "FAIL")}|cancel|{response.Code}|{response.Message}|exists={File.Exists(target)}");
        return cancelled ? 0 : 1;
    }

    var deleted = response.Ok && !File.Exists(target);
    Console.WriteLine($"RESULT|{(deleted ? "PASS" : "FAIL")}|delete|{response.Code}|{response.Message}|exists={File.Exists(target)}");
    return deleted ? 0 : 1;
}
catch (Exception ex)
{
    Console.WriteLine($"RESULT|FAIL|exception|{ex.GetType().Name}|{ex.Message}");
    return 1;
}
'@
[System.IO.File]::WriteAllText((Join-Path $harnessDir "Program.cs"), $program, [System.Text.UTF8Encoding]::new($false))

$dotnetEnv = Join-Path $root "tools\dotnet-env.ps1"
$workDir = $null
try {
    if ($CheckOnly) {
        Write-Host "Compiling UAC harness (check only)..."
        & powershell -NoProfile -ExecutionPolicy Bypass -File $dotnetEnv build (Join-Path $harnessDir "UacHarness.csproj") -c $Configuration --nologo
        if ($LASTEXITCODE -ne 0) { throw "UAC harness compile failed with exit $LASTEXITCODE" }
        Write-Host "UAC e2e check completed: helper built and harness compiled. No UAC prompt was triggered."
        return
    }

    $workDir = Join-Path $env:TEMP ("CleanSlateUacTarget-" + [Guid]::NewGuid().ToString("N"))
    New-Item -ItemType Directory -Path $workDir | Out-Null
    $target = Join-Path $workDir "payload.txt"
    [System.IO.File]::WriteAllText($target, "CleanSlate UAC e2e")
    $expectFlag = if ($ExpectCancel) { "1" } else { "0" }
    $argLine = "-NoProfile -ExecutionPolicy Bypass -File `"$dotnetEnv`" run --project `"$(Join-Path $harnessDir 'UacHarness.csproj')`" -c $Configuration -- `"$helperExe`" `"$target`" $expectFlag"
    Write-Host "Launching harness from non-elevated process. Accept the UAC prompt (or click No with -ExpectCancel)..."
    $proc = Start-Process -FilePath "powershell" -ArgumentList $argLine -PassThru -NoNewWindow
    if (-not $proc.WaitForExit($TimeoutSeconds * 1000)) {
        try { Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue } catch { }
        throw "UAC e2e timed out after $TimeoutSeconds seconds."
    }
    $code = $proc.ExitCode
    if ($code -ne 0) { throw "UAC e2e failed (exit $code)." }
    if ($ExpectCancel) {
        if (-not (Test-Path -LiteralPath $target)) { throw "Target file disappeared even though UAC was expected to be cancelled." }
        Write-Host "PASS: UAC cancellation returned E_UAC_CANCELLED and target file was preserved."
    } else {
        if (Test-Path -LiteralPath $target) { throw "UAC e2e reported success but target file still exists." }
        Write-Host "PASS: elevated helper deleted the target file after UAC consent."
    }
}
finally {
    if (-not $KeepHarness) {
        try { Remove-Item -LiteralPath $harnessDir -Recurse -Force -ErrorAction SilentlyContinue } catch { }
    } else {
        Write-Host "Harness kept at: $harnessDir"
    }
    if (-not $CheckOnly -and $workDir -and (Test-Path -LiteralPath $workDir) -and -not $KeepHarness) {
        try { Remove-Item -LiteralPath $workDir -Recurse -Force -ErrorAction SilentlyContinue } catch { }
    }
}