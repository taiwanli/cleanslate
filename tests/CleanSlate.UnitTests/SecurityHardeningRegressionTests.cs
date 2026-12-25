using CleanSlate.AgentRules;
using CleanSlate.Core;
using CleanSlate.ElevatedHelper;
using CleanSlate.Inventory;
using CleanSlate.Leftover;
using CleanSlate.Safety;
using CleanSlate.Uninstall;
using FluentAssertions;
using Xunit;

namespace CleanSlate.UnitTests;

public class SecurityHardeningRegressionTests
{
    [Fact]
    public void Helper_token_check_fails_closed()
    {
        TokenUtil.IsTokenValid("secret", "secret").Should().BeTrue();
        TokenUtil.IsTokenValid("wrong", "secret").Should().BeFalse();
        TokenUtil.IsTokenValid("secret", null).Should().BeFalse();
        TokenUtil.IsTokenValid(null, "secret").Should().BeFalse();
        TokenUtil.IsTokenValid("", "").Should().BeFalse();
        TokenUtil.IsTokenValid("secret", "secret-longer").Should().BeFalse();
    }

    [Fact]
    public void Helper_pipe_name_is_derived_from_token()
    {
        var a = HelperProtocol.GetPipeName("token-a");
        var b = HelperProtocol.GetPipeName("token-b");
        a.Should().Be(HelperProtocol.GetPipeName("token-a"));
        a.Should().NotBe(b);
        a.Should().StartWith(HelperProtocol.PipeName);
        HelperProtocol.GetPipeName("").Should().Be(HelperProtocol.PipeName);
    }

    [Fact]
    public void Helper_safety_gate_blocks_protected_paths_and_registry()
    {
        SafetyGate.CanDeletePath(@"C:\Windows\System32\drivers\etc\hosts").Should().BeFalse();
        SafetyGate.CanDeletePath(@"C:\Windows").Should().BeFalse();
        SafetyGate.CanDeletePath(@"C:\Program Files").Should().BeFalse();
        SafetyGate.CanDeletePath(@"C:\").Should().BeFalse();
        SafetyGate.CanDeletePath(@"\\server\share\file.txt").Should().BeFalse();
        SafetyGate.CanDeletePath(@"C:\ProgramData\Microsoft\Crypto\key").Should().BeFalse();
        SafetyGate.CanDeletePath(@"C:\Windows\System32\..\win.ini").Should().BeFalse();

        SafetyGate.CanDeleteRegistry(@"HKLM\SOFTWARE\Microsoft").Should().BeFalse();
        SafetyGate.CanDeleteRegistry(@"HKLM\SOFTWARE\WOW6432Node\Microsoft").Should().BeFalse();
        SafetyGate.CanDeleteRegistry(@"HKLM\SOFTWARE\Google").Should().BeFalse();
        SafetyGate.CanDeleteRegistry(@"HKCR\CLSID\{11111111-1111-1111-1111-111111111111}").Should().BeFalse();
        SafetyGate.CanDeleteRegistry(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{11111111-1111-1111-1111-111111111111}").Should().BeTrue();
        SafetyGate.CanDeleteRegistry(@"HKLM\SOFTWARE\Classes\CLSID\{11111111-1111-1111-1111-111111111111}").Should().BeTrue();
    }

    [Fact]
    public void Helper_core_reports_missing_registry_targets_without_false_success()
    {
        var keyResult = ElevatedHelperProgram.ExecuteCore(new HelperRequest(
            HelperProtocol.ProtocolVersion, "r1", "DeleteRegistryKey", null,
            @"HKCU\SOFTWARE\CleanSlateRegressionMissing\Product", null, "t"));
        keyResult.Ok.Should().BeFalse();
        keyResult.Code.Should().Be("E_NOT_FOUND");

        var valueResult = ElevatedHelperProgram.ExecuteCore(new HelperRequest(
            HelperProtocol.ProtocolVersion, "r2", "DeleteRegistryValue", null,
            @"HKCU\SOFTWARE\CleanSlateRegressionMissing", "Value", "t"));
        valueResult.Ok.Should().BeFalse();
        valueResult.Code.Should().Be("E_NOT_FOUND");
    }

    [Fact]
    public void Browser_extension_remover_refuses_arbitrary_directories()
    {
        var dir = Path.Combine(Path.GetTempPath(), "CleanSlateExtTest", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var remover = new BrowserExtensionRemover();
            remover.DisableChromium(dir).Ok.Should().BeFalse();
            remover.EnableChromium(dir).Ok.Should().BeFalse();
            var remove = remover.Remove(new BrowserExtension("Chrome", "Default", "abc", "Ext", "1.0", dir));
            remove.Ok.Should().BeFalse();
            remove.Code.Should().Be("E_PATH");
            Directory.Exists(dir).Should().BeTrue();
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Force_removal_planner_sanitizes_hints_and_skips_protected_registry_roots()
    {
        var planner = new ForceRemovalPlanner();
        var plan = planner.Build("App", [@"..\Windows", @"a\b", "..", "."]);
        plan.Hints.Should().NotContain(h => h.Contains('\\') || h == ".." || h == ".");
        plan.Targets.Should().OnlyContain(t =>
            !t.Path.Contains(@"..\", StringComparison.Ordinal) && !t.Path.EndsWith(@"\..", StringComparison.Ordinal));
        foreach (var target in plan.Targets.Where(t => t.Kind is ForceRemovalKind.RegistryKey or ForceRemovalKind.UninstallEntry))
        {
            RegistryPathGuard.IsProtected(target.Path).Should().BeFalse(target.Path);
        }
    }

    [Fact]
    public void Msi_parser_converts_install_switch_to_uninstall_and_adds_quiet_flags()
    {
        var cmd = UninstallCommandParser.Parse("MsiExec.exe /I{A1B2C3D4-E5F6-7890-ABCD-EF1234567890}");
        cmd.Arguments.Should().StartWith("/X{A1B2C3D4-E5F6-7890-ABCD-EF1234567890}");
        cmd.Arguments.Should().NotContain("/I{");
        cmd.SilentArguments.Should().Contain("/X{A1B2C3D4-E5F6-7890-ABCD-EF1234567890}");
        cmd.SilentArguments.Should().Contain("/qn");
        cmd.SilentArguments.Should().Contain("/norestart");

        var quiet = UninstallCommandParser.Parse(
            "MsiExec.exe /I{A1B2C3D4-E5F6-7890-ABCD-EF1234567890}",
            "MsiExec.exe /I{A1B2C3D4-E5F6-7890-ABCD-EF1234567890}");
        quiet.SilentArguments.Should().Contain("/X{A1B2C3D4-E5F6-7890-ABCD-EF1234567890}");
        quiet.SilentArguments.Should().Contain("/qn");
    }

    [Fact]
    public void Path_safety_policy_normalizes_dot_segments_before_protection_check()
    {
        var policy = new PathSafetyPolicy();
        policy.GetProtection(@"C:\Windows\System32\..\win.ini").Should().Be(PathProtectionLevel.Protected);
        policy.GetProtection(@"C:\Windows\System32\foo\..\..\..\Windows\System32").Should().Be(PathProtectionLevel.Protected);
        policy.GetProtection(@"C:\Temp\CleanSlateNormal").Should().Be(PathProtectionLevel.None);
        policy.GetProtection(@"\\?\C:\Windows\System32\cmd.exe").Should().Be(PathProtectionLevel.Protected);
        policy.GetProtection(@"C:\ProgramData\Microsoft\Windows\Start Menu\Programs").Should().Be(PathProtectionLevel.Protected);
    }

    [Fact]
    public void Registry_guard_blocks_wow6432_vendor_container_but_allows_product_subkey()
    {
        RegistryPathGuard.IsProtected(@"HKLM\SOFTWARE\WOW6432Node\Google").Should().BeTrue();
        RegistryPathGuard.IsProtected(@"HKLM\SOFTWARE\WOW6432Node\Google\Chrome").Should().BeFalse();
        RegistryPathGuard.IsProtected(@"HKLM\SOFTWARE\WOW6432Node\Microsoft").Should().BeTrue();
        RegistryPathGuard.IsProtected(@"HKLM\SOFTWARE\Policies").Should().BeTrue();
    }

    [Fact]
    public async Task Batch_uninstall_respects_policy_switch()
    {
        var dir = Path.Combine(Path.GetTempPath(), "CleanSlateBatchPolicy", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var policyPath = Path.Combine(dir, "policy.json");
        File.WriteAllText(policyPath, """{"BlockedPathPatterns":[],"AllowSoftwareNames":[],"DenySoftwareNames":[],"AllowBatchUninstall":false,"AllowRegistryDelete":true}""");
        try
        {
            var service = new BatchUninstallService(policy: PolicyWhitelist.Load(policyPath));
            var entry = new SoftwareEntry(
                "id", "Sample App", null, "1.0", SoftwareSource.Registry, null, @"C:\nope\unins000.exe", 0, [], false, false);
            var summary = await service.RunAsync([entry]);
            summary.Skipped.Should().Be(1);
            summary.Results[0].Code.Should().Be("E_POLICY_BATCH");
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Rule_updater_rejects_rule_pack_with_empty_rules()
    {
        var dir = Path.Combine(Path.GetTempPath(), "CleanSlateRuleUpd2", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var updater = new RulePackUpdater();
            var bytes = System.Text.Encoding.UTF8.GetBytes("""{"schemaVersion":1,"rules":[]}""");
            var r = updater.ApplyForCdn(bytes, Path.Combine(dir, "rules.json"), null, "test");
            r.Success.Should().BeFalse();
            r.ErrorCode.Should().Be("E_RULE_INVALID");
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Install_monitor_load_returns_null_for_corrupt_json()
    {
        var dir = Path.Combine(Path.GetTempPath(), "CleanSlateSnap", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "bad.json");
            File.WriteAllText(path, "{ not json");
            var monitor = new InstallMonitor();
            monitor.Load(path).Should().BeNull();
            monitor.Load(Path.Combine(dir, "missing.json")).Should().BeNull();
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Orphan_registry_candidates_point_at_registry_keys()
    {
        var orphans = new OrphanScanner().FindRegistryOrphans();
        foreach (var o in orphans.Where(o => o.Kind == OrphanKind.BrokenUninstallEntry))
        {
            o.Location.Should().StartWith("HK");
            o.Location.Should().Contain(@"\Uninstall\");
        }
    }
}