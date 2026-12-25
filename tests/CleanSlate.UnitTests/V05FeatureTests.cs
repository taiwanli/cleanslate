using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CleanSlate.AgentRules;
using CleanSlate.App.Services;
using CleanSlate.Core;
using CleanSlate.Inventory;
using CleanSlate.Safety;
using CleanSlate.Uninstall;
using FluentAssertions;
using Xunit;

namespace CleanSlate.UnitTests;

internal static class V05TestHelpers
{
    public static string NewTempDir(string prefix)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"cleanslate-v05-{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    public static void DeleteTree(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
            else if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
            // best effort cleanup
        }
    }

    public static string RepoFile(string relative)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, relative);
            if (File.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }

        throw new FileNotFoundException("找不到仓库文件：" + relative);
    }

    public static CleanupWorkflowService NewWorkflow(string root, string? policyPath = null) => new(
        quarantineRoot: Path.Combine(root, "quarantine"),
        undoRoot: Path.Combine(root, "undo"),
        reportDirectory: Path.Combine(root, "reports"),
        startupRoot: Path.Combine(root, "startup"),
        agentBackupRoot: Path.Combine(root, "agent-backup"),
        historyPath: Path.Combine(root, "history.db"),
        pendingRoot: Path.Combine(root, "pending"),
        backgroundRoot: Path.Combine(root, "background"),
        relocateRoot: Path.Combine(root, "relocate"),
        auditRoot: Path.Combine(root, "audit"),
        policyPath: policyPath ?? Path.Combine(root, "policy.json"),
        builtinRulePackPath: RepoFile(Path.Combine("docs", "rules", "uninstall-rules.json")),
        userRulePackPath: Path.Combine(root, "rules", "user-rules.json"),
        healthSnapshotRoot: Path.Combine(root, "health"),
        updateStagingRoot: Path.Combine(root, "update"));

    public static LeftoverItem FileItem(string path, string id = "item-1") =>
        new(id, LeftoverKind.File, path, "测试残留", 90, RiskLevel.Low, true, Recoverability.Quarantine);
}

public class PendingDeleteQueueTests
{
    private sealed class MemoryStore : IPendingOperationsStore
    {
        public List<string> Values { get; } = [];

        public string[] Read() => Values.ToArray();

        public bool Write(string[] values)
        {
            Values.Clear();
            Values.AddRange(values);
            return true;
        }
    }

    [Fact]
    public void Schedule_marks_ownership_and_cancel_removes_only_own_pair()
    {
        var root = V05TestHelpers.NewTempDir("pending");
        try
        {
            var file = Path.Combine(root, "locked.tmp");
            File.WriteAllText(file, "data");
            var store = new MemoryStore();
            store.Values.AddRange([@"\??\C:\External\keep.tmp", string.Empty]);
            var deleter = new DelayedFileDeleter(Path.Combine(root, "state"), store);

            deleter.ScheduleDelete(file, isFolder: false, sourceTask: "job-77").Should().BeTrue();

            var snapshot = deleter.ListQueue();
            snapshot.Entries.Should().HaveCount(2);
            snapshot.Entries.Should().Contain(e => !e.IsCleanSlateOwned && e.SourcePath.EndsWith("keep.tmp", StringComparison.OrdinalIgnoreCase));
            var own = snapshot.Entries.Single(e => e.IsCleanSlateOwned);
            own.SourceTask.Should().Be("job-77");
            own.IsDelete.Should().BeTrue();
            own.StillExistsAfterReboot.Should().BeFalse(); // newly scheduled in the current boot session
            own.DisplayText.Should().Contain("job-77");

            var cancel = deleter.CancelEntry(own);
            cancel.Ok.Should().BeTrue(cancel.Message);
            store.Values.Should().Contain(v => v.Contains("keep.tmp", StringComparison.OrdinalIgnoreCase));
            store.Values.Should().NotContain(v => v.Contains("locked.tmp", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            V05TestHelpers.DeleteTree(root);
        }
    }

    [Fact]
    public void Cancel_rejects_entries_written_by_other_software_and_keeps_registry_data()
    {
        var root = V05TestHelpers.NewTempDir("pending-external");
        try
        {
            var store = new MemoryStore();
            store.Values.AddRange([@"\??\C:\External\other.tmp", string.Empty]);
            var deleter = new DelayedFileDeleter(Path.Combine(root, "state"), store);
            var entry = deleter.ListQueue().Entries.Single();

            entry.IsCleanSlateOwned.Should().BeFalse();
            var result = deleter.CancelEntry(entry);

            result.Ok.Should().BeFalse();
            store.Values.Should().HaveCount(2);
        }
        finally
        {
            V05TestHelpers.DeleteTree(root);
        }
    }

    [Fact]
    public void Schedule_rejects_relative_missing_or_non_qualified_paths()
    {
        var root = V05TestHelpers.NewTempDir("pending-invalid");
        try
        {
            var store = new MemoryStore();
            var deleter = new DelayedFileDeleter(root, store);
            deleter.ScheduleDelete("relative\\file.tmp").Should().BeFalse();
            deleter.ScheduleDelete(Path.Combine(root, "missing.tmp")).Should().BeFalse();
            store.Values.Should().BeEmpty();
        }
        finally
        {
            V05TestHelpers.DeleteTree(root);
        }
    }
}

public class PolicyCenterTests
{
    [Fact]
    public void Protected_directory_blocks_clean_and_writes_audit_without_touching_file()
    {
        var root = V05TestHelpers.NewTempDir("policy-clean");
        try
        {
            var policyPath = Path.Combine(root, "policy.json");
            var protectedDir = Path.Combine(root, "keep");
            Directory.CreateDirectory(protectedDir);
            var file = Path.Combine(protectedDir, "important.txt");
            File.WriteAllText(file, "keep me");
            var workflow = V05TestHelpers.NewWorkflow(root, policyPath);
            workflow.UpdatePolicy(d => d with { ProtectedDirectories = [protectedDir] }, "新增保护目录", protectedDir);

            File.Exists(policyPath).Should().BeTrue();
            workflow.Policy.IsPathBlocked(file).Should().BeTrue();

            var summary = workflow.Clean([V05TestHelpers.FileItem(file)], "job-protected");

            summary.Skipped.Should().Be(1);
            summary.Quarantined.Should().Be(0);
            File.Exists(file).Should().BeTrue();
            File.ReadAllText(file).Should().Be("keep me");
            workflow.Audit.Recent(20).Should().Contain(e => e.Kind == PolicyAuditKind.Blocked && e.Target == file);
        }
        finally
        {
            V05TestHelpers.DeleteTree(root);
        }
    }

    [Fact]
    public async Task Disabled_switches_block_force_removal_batch_and_sensitive_agent_even_with_confirmation()
    {
        var root = V05TestHelpers.NewTempDir("policy-switches");
        try
        {
            var workflow = V05TestHelpers.NewWorkflow(root);
            workflow.UpdatePolicy(
                d => d with { AllowBatchUninstall = false, AllowRegistryDelete = false, AllowAgentSensitive = false, AllowForceRemoval = false },
                "测试开关",
                "all off");

            var file = Path.Combine(root, "agent-model.bin");
            File.WriteAllText(file, "model");
            var plan = new ForceRemovalPlan("Demo", [], [new ForceRemovalTarget(ForceRemovalKind.File, file, "test")]);
            var forced = workflow.ExecuteForceRemoval(plan, "job-force");
            forced.Removed.Should().Be(0);
            forced.Skipped.Should().Be(1);
            File.Exists(file).Should().BeTrue();

            var entry = new SoftwareEntry("id1", "Demo App", "Demo", "1.0", SoftwareSource.Msi, root, "msiexec /x {id}", 100, [], false, false);
            var batch = await workflow.BatchUninstallAsync([entry]);
            batch.Results.Should().ContainSingle();
            batch.Results[0].Code.Should().Be("E_POLICY_BATCH");

            var backup = Path.Combine(root, "backup.zip");
            File.WriteAllText(backup, "zip");
            var layer = new AgentLayerItem("demo", "DemoAgent", "L5-model", RiskLevel.High, false, file, "model", Expanded: true);
            var agent = workflow.CleanAgentLayers([layer], "job-agent", allowSensitiveConfirmed: true, backupPath: backup);
            agent.Skipped.Should().Be(1);
            agent.Deleted.Should().Be(0);
            File.Exists(file).Should().BeTrue();

            var regItem = new LeftoverItem("reg-policy", LeftoverKind.Registry, @"HKCU\Software\CleanSlatePolicyDemo", "reg", 80, RiskLevel.Medium, false, Recoverability.None);
            var regSummary = workflow.Clean([regItem], "job-reg-policy");
            regSummary.Skipped.Should().Be(1);
            regSummary.Quarantined.Should().Be(0);

            var recent = workflow.Audit.Recent(30);
            recent.Should().Contain(e => e.Operation == "CleanupAgentSensitive" && e.Kind == PolicyAuditKind.Blocked);
            recent.Should().Contain(e => e.Operation == "Cleanup-Registry" && e.Kind == PolicyAuditKind.Blocked && e.Target == @"HKCU\Software\CleanSlatePolicyDemo");
            recent.Should().Contain(e => e.Operation == "ForceRemoval" && e.Kind == PolicyAuditKind.Blocked && e.Target == "Demo");
            recent.Should().Contain(e => e.Operation == "BatchUninstall" && e.Kind == PolicyAuditKind.Blocked);

            // Persisted switches must round-trip through policy.json.
            workflow.Policy.Reload(Path.Combine(root, "policy.json"));
            workflow.Policy.Document.AllowForceRemoval.Should().BeFalse();
            workflow.Policy.Document.AllowBatchUninstall.Should().BeFalse();
            workflow.Policy.Document.AllowRegistryDelete.Should().BeFalse();
            workflow.Policy.Document.AllowAgentSensitive.Should().BeFalse();
        }
        finally
        {
            V05TestHelpers.DeleteTree(root);
        }
    }

    [Fact]
    public void Update_normalizes_duplicate_directories_and_try_read_rejects_invalid_json()
    {
        var root = V05TestHelpers.NewTempDir("policy-doc");
        try
        {
            var dir = Path.Combine(root, "protected");
            var policy = PolicyWhitelist.Load(Path.Combine(root, "missing.json"));
            policy.Document.AllowBatchUninstall.Should().BeTrue();
            policy.Document.AllowAgentSensitive.Should().BeTrue();
            policy.Document.AllowForceRemoval.Should().BeTrue();

            policy.Update(d => d with { ProtectedDirectories = [dir, dir + "\\", dir.ToUpperInvariant()] });
            policy.Document.ProtectedDirectories.Should().ContainSingle();

            var export = Path.Combine(root, "export.json");
            policy.Save(export);
            PolicyWhitelist.TryReadFile(export, out var loaded, out var error).Should().BeTrue(error);
            loaded!.ProtectedDirectories.Should().ContainSingle();

            var bad = Path.Combine(root, "bad.json");
            File.WriteAllText(bad, "{not-json");
            PolicyWhitelist.TryReadFile(bad, out _, out var badError).Should().BeFalse();
            badError.Should().NotBeNullOrWhiteSpace();

            policy.ResetToDefault();
            policy.Document.ProtectedDirectories.Should().BeEmpty();
        }
        finally
        {
            V05TestHelpers.DeleteTree(root);
        }
    }
}

public class RecoveryCenterTests
{
    [Fact]
    public void Clean_job_is_restorable_and_partial_restore_skips_conflicting_targets()
    {
        var root = V05TestHelpers.NewTempDir("recovery");
        try
        {
            var workflow = V05TestHelpers.NewWorkflow(root);
            var fileA = Path.Combine(root, "a.txt");
            var fileB = Path.Combine(root, "b.txt");
            File.WriteAllText(fileA, "old-a");
            File.WriteAllText(fileB, "old-b");
            var clean = workflow.Clean([V05TestHelpers.FileItem(fileA, "i1"), V05TestHelpers.FileItem(fileB, "i2")], "job-partial", "Demo");
            clean.Quarantined.Should().Be(2);

            var tasks = workflow.Recovery.ListTasks();
            var task = tasks.Single(t => t.TaskId == "job-partial");
            task.Items.Should().HaveCount(2);
            task.HasRestorable.Should().BeTrue();

            // Recreate one target so the restore must skip it instead of overwriting.
            File.WriteAllText(fileA, "new-a");
            var preview = workflow.Recovery.GetPreview("job-partial");
            preview.CanRestore.Should().BeTrue();
            preview.Lines.Should().Contain(l => l.State == "冲突");
            preview.Summary.Should().Contain("跳过");

            var result = workflow.Recovery.RestoreTask("job-partial");
            result.Success.Should().BeFalse();
            result.Partial.Should().BeTrue();
            result.Restored.Should().Be(1);
            result.Skipped.Should().Be(1);
            result.Failed.Should().Be(0);
            File.ReadAllText(fileA).Should().Be("new-a");
            File.ReadAllText(fileB).Should().Be("old-b");

            var persisted = Path.Combine(root, "background", "recovery-state", "recovery-state.json");
            File.Exists(persisted).Should().BeTrue();
            var stateText = File.ReadAllText(persisted);
            stateText.Should().Contain("Restored");
            stateText.Should().Contain("Skipped");

            var reloaded = workflow.Recovery.ListTasks().Single(t => t.TaskId == "job-partial");
            reloaded.Items.Should().Contain(i => i.Status == "已恢复");
            reloaded.Items.Should().Contain(i => i.Status == "上次恢复跳过");
        }
        finally
        {
            V05TestHelpers.DeleteTree(root);
        }
    }

    [Fact]
    public void Registry_and_service_restores_use_injected_delegates_without_touching_real_system()
    {
        var root = V05TestHelpers.NewTempDir("recovery-delegates");
        try
        {
            var undo = new UndoLogService(Path.Combine(root, "undo"));
            var quarantine = new QuarantineManager(new QuarantineService(Path.Combine(root, "quarantine")));
            var startup = new StartupItemManager(Path.Combine(root, "startup"));
            var relocator = new SoftwareRelocator(Path.Combine(root, "relocate"));
            var history = new HistoryStore(Path.Combine(root, "history.db"));

            var regBackup = Path.Combine(root, "demo.reg");
            File.WriteAllText(regBackup, "REGEDIT4");
            undo.BeginJob("job-reg", "Uninstall", "RegDemo");
            undo.Append("job-reg", new UndoLogEntry("DeleteRegistry", @"HKCU\Software\CleanSlateDemo", RiskLevel.Medium, "Deleted", regBackup, null, DateTime.UtcNow));

            undo.BeginJob("job-svc", "Uninstall", "SvcDemo");
            undo.WriteServiceBackup("job-svc", "CleanSlateDemoService", 2);
            undo.Append("job-svc", new UndoLogEntry("ServiceDisable", "CleanSlateDemoService", RiskLevel.High, "Disabled", null, null, DateTime.UtcNow));

            var regCalls = 0;
            var svcCalls = 0;
            var recovery = new RecoveryCenterService(
                undo, quarantine, startup, relocator, history,
                stateRoot: Path.Combine(root, "recovery"),
                registryRestore: (backupPath, targetKey) => { regCalls++; return new RegistryRestoreOutcome(File.Exists(backupPath) && targetKey.Contains("CleanSlateDemo"), "imported"); },
                serviceRestore: (name, start) => { svcCalls++; return GovernanceResult.Success($"restored {name}->{start}"); });

            var regResult = recovery.RestoreTask("job-reg");
            regResult.Success.Should().BeTrue(regResult.Message + " | calls=" + regCalls);
            regCalls.Should().Be(1);

            var svcResult = recovery.RestoreTask("job-svc");
            svcResult.Success.Should().BeTrue(svcResult.Message + " | calls=" + svcCalls);
            svcCalls.Should().Be(1);

            var svcTask = recovery.ListTasks().Single(t => t.TaskId == "job-svc");
            svcTask.Items.Should().ContainSingle(i => i.OriginalStart == 2);
        }
        finally
        {
            V05TestHelpers.DeleteTree(root);
        }
    }
}

public class UninstallRulePackTests
{
    private static string WritePack(string path, string version, params UninstallRule[] rules)
    {
        var pack = new UninstallRulePackFile
        {
            SchemaVersion = 1,
            Name = "Test Pack",
            Version = version,
            UpdatedUtc = DateTime.UtcNow,
            Rules = rules.ToList(),
        };
        File.WriteAllText(path, JsonSerializer.Serialize(pack, new JsonSerializerOptions { WriteIndented = true }), Encoding.UTF8);
        return path;
    }

    [Fact]
    public void Builtin_pack_loads_and_matches_known_software()
    {
        var root = V05TestHelpers.NewTempDir("rules-builtin");
        try
        {
            var service = new UninstallRulePackService(
                builtinPath: V05TestHelpers.RepoFile(Path.Combine("docs", "rules", "uninstall-rules.json")),
                userPath: Path.Combine(root, "user.json"));
            var summary = service.GetSummary();
            summary.BuiltinCount.Should().BeGreaterOrEqualTo(5);
            summary.BuiltinVersion.Should().Be("1.0.0");

            var rule = service.Match("7-Zip 23.01 (x64)", "Igor Pavlov");
            rule.Should().NotBeNull();
            rule!.SilentUninstallArgs.Should().Contain("/S");
            service.Match("Totally Unknown App", "Nobody").Should().BeNull();
        }
        finally
        {
            V05TestHelpers.DeleteTree(root);
        }
    }

    [Fact]
    public void Scan_filters_missing_and_protected_paths_and_reports_skipped()
    {
        var root = V05TestHelpers.NewTempDir("rules-scan");
        try
        {
            var builtin = Path.Combine(root, "builtin.json");
            var user = Path.Combine(root, "user.json");
            var appDir = Path.Combine(root, "App");
            var leftover = Path.Combine(appDir, "cache");
            var keepDir = Path.Combine(root, "keep");
            Directory.CreateDirectory(leftover);
            Directory.CreateDirectory(keepDir);
            File.WriteAllText(Path.Combine(leftover, "a.tmp"), "x");
            File.WriteAllText(Path.Combine(keepDir, "important.txt"), "x");

            WritePack(builtin, "1.0.0", new UninstallRule
            {
                Id = "demo-app",
                DisplayName = "Demo App",
                MatchNames = ["Demo App"],
                LeftoverPaths = [leftover, keepDir, "relative\\skip", Path.Combine(root, "missing-dir")],
                RegistryKeys = [@"HKCU\Software\CleanSlateNonExistent\Demo"],
                Services = ["CleanSlateNonExistentService"],
                ScheduledTasks = [@"\CleanSlateNonExistentTask"],
            });

            var packService = new UninstallRulePackService(builtin, user);
            var policy = PolicyWhitelist.Load(Path.Combine(root, "missing-policy.json"));
            policy.Update(d => d with { ProtectedDirectories = [keepDir] });
            var entry = new SoftwareEntry("id", "Demo App", "Demo", "1.0", SoftwareSource.Msi, appDir, null, 10, [], false, false);

            var result = packService.ScanForSoftware(entry, new PathSafetyPolicy(), policy);

            result.Matched.Should().BeTrue();
            result.Items.Should().ContainSingle(i => i.PathOrKey == leftover && i.Kind == LeftoverKind.Folder);
            result.ProtectedSkipped.Should().Contain(p => p.Contains("keep", StringComparison.OrdinalIgnoreCase));
            result.Items.Should().NotContain(i => i.PathOrKey.Contains("missing-dir", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            V05TestHelpers.DeleteTree(root);
        }
    }

    [Fact]
    public void Import_preview_classifies_rules_warns_about_risk_and_backups_previous_user_layer()
    {
        var root = V05TestHelpers.NewTempDir("rules-import");
        try
        {
            var builtin = Path.Combine(root, "builtin.json");
            var user = Path.Combine(root, "user", "user.json");
            WritePack(builtin, "1.0.0", new UninstallRule { Id = "builtin-a", DisplayName = "Builtin A", MatchNames = ["Builtin A"] });
            var service = new UninstallRulePackService(builtin, user);

            var first = WritePack(Path.Combine(root, "first.json"), "2.0.0",
                new UninstallRule
                {
                    Id = "user-a",
                    DisplayName = "User A",
                    MatchNames = ["User A"],
                    SilentUninstallArgs = "cmd /c del /Q",
                    LeftoverPaths = ["relative\\cache"],
                    RegistryKeys = [@"HKCU\Software"],
                });
            var preview = service.PreviewImport(first);
            preview.Ok.Should().BeTrue(preview.Error);
            preview.NewRules.Should().ContainSingle(r => r.Id == "user-a");
            preview.RiskWarnings.Should().NotBeEmpty();
            preview.RiskWarnings.Should().Contain(w => w.Contains("静默参数"));
            var sha = UninstallRulePackService.ComputeSha256(first);

            service.ApplyImport(first, "0000000000000000000000000000000000000000000000000000000000000000").Ok.Should().BeFalse();
            service.ApplyImport(first, sha).Ok.Should().BeTrue();
            var summary = service.GetSummary();
            summary.UserCount.Should().Be(1);
            summary.UserVersion.Should().Be("2.0.0");

            var second = WritePack(Path.Combine(root, "second.json"), "2.1.0",
                new UninstallRule { Id = "user-a", DisplayName = "User A", MatchNames = ["User A", "User A Pro"] },
                new UninstallRule { Id = "builtin-a", DisplayName = "Conflict", MatchNames = ["Builtin A"] });
            var preview2 = service.PreviewImport(second);
            preview2.Ok.Should().BeTrue(preview2.Error);
            preview2.ModifiedRules.Should().ContainSingle(r => r.Id == "user-a");
            preview2.ConflictRules.Should().ContainSingle(r => r.Id == "builtin-a");

            var applied = service.ApplyImport(second);
            applied.Ok.Should().BeTrue(applied.Message);
            applied.BackupPath.Should().NotBeNullOrWhiteSpace();
            File.Exists(applied.BackupPath).Should().BeTrue();

            var exported = Path.Combine(root, "export.json");
            var exportResult = service.ExportEffective(exported);
            exportResult.Ok.Should().BeTrue(exportResult.Message);
            exportResult.RuleCount.Should().BeGreaterOrEqualTo(2);
            exportResult.Sha256.Should().Be(UninstallRulePackService.ComputeSha256(exported));
        }
        finally
        {
            V05TestHelpers.DeleteTree(root);
        }
    }
}

public class BackgroundGovernanceTests
{
    private sealed class FakeTaskBackend : IScheduledTaskBackend
    {
        public List<ScheduledTaskRaw> Tasks { get; } = [];
        public int DisableCalls { get; private set; }
        public int RestoreCalls { get; private set; }
        public string? LastRestoreXml { get; private set; }
        public bool DisableResult { get; set; } = true;

        public IReadOnlyList<ScheduledTaskRaw> List() => Tasks;

        public string? ExportXml(string taskPath) => "<Task />";

        public bool Disable(string taskPath)
        {
            DisableCalls++;
            return DisableResult;
        }

        public bool Restore(string taskPath, string xmlFilePath)
        {
            RestoreCalls++;
            LastRestoreXml = xmlFilePath;
            return true;
        }
    }

    [Theory]
    [InlineData(@"\Microsoft\Windows\Demo\Task", true)]
    [InlineData(@"\Microsoft\Windows", true)]
    [InlineData(@"\Microsoft\Custom\Task", true)]
    [InlineData(@"\CleanSlateTest\Demo", false)]
    [InlineData("Demo", false)]
    [InlineData("", true)]
    public void Protected_task_detection_covers_microsoft_tree_and_rejects_invalid(string path, bool expected)
    {
        BackgroundGovernanceService.IsProtectedTask(path).Should().Be(expected);
    }

    [Fact]
    public void Task_disable_backs_up_xml_restore_uses_backup_and_missing_backup_keeps_record()
    {
        var root = V05TestHelpers.NewTempDir("governance");
        try
        {
            var backend = new FakeTaskBackend();
            backend.Tasks.Add(new ScheduledTaskRaw("Windows Update", @"\Microsoft\Windows\Update\Scan", true));
            backend.Tasks.Add(new ScheduledTaskRaw("Demo Task", @"\CleanSlateTest\DemoTask", true));
            var service = new BackgroundGovernanceService(root, backend);

            var listed = service.ListScheduledTasks();
            listed.Should().Contain(t => t.Path == @"\Microsoft\Windows\Update\Scan" && t.Protected);
            listed.Should().Contain(t => t.Path == @"\CleanSlateTest\DemoTask" && !t.Protected);

            service.DisableScheduledTask(@"\Microsoft\Windows\Update\Scan").Ok.Should().BeFalse();
            backend.DisableCalls.Should().Be(0);

            var disabled = service.DisableScheduledTask(@"\CleanSlateTest\DemoTask", "task-123");
            disabled.Ok.Should().BeTrue(disabled.Message);
            backend.DisableCalls.Should().Be(1);
            var record = service.ListDisabledTasks().Single();
            record.JobId.Should().Be("task-123");
            File.Exists(record.BackupXmlPath).Should().BeTrue();
            record.DisplayText.Should().Contain("DemoTask");

            var restored = service.RestoreScheduledTask(record.Id);
            restored.Ok.Should().BeTrue(restored.Message);
            backend.RestoreCalls.Should().Be(1);
            backend.LastRestoreXml.Should().Be(record.BackupXmlPath);
            service.ListDisabledTasks().Should().BeEmpty();

            // Missing backup must keep the record so the user can repair it manually.
            var second = service.DisableScheduledTask(@"\CleanSlateTest\DemoTask");
            second.Ok.Should().BeTrue(second.Message);
            var secondRecord = service.ListDisabledTasks().Single();
            File.Delete(secondRecord.BackupXmlPath);
            service.RestoreScheduledTask(secondRecord.Id).Ok.Should().BeFalse();
            service.ListDisabledTasks().Should().ContainSingle();
        }
        finally
        {
            V05TestHelpers.DeleteTree(root);
        }
    }

    [Fact]
    public void Service_disable_rejects_invalid_or_missing_service_without_side_effects()
    {
        var root = V05TestHelpers.NewTempDir("governance-svc");
        try
        {
            var service = new BackgroundGovernanceService(root, new FakeTaskBackend());
            service.DisableService("").Ok.Should().BeFalse();
            service.DisableService("CleanSlateNoSuchService_9f4c").Ok.Should().BeFalse();
            service.ListDisabledServices().Should().BeEmpty();
        }
        finally
        {
            V05TestHelpers.DeleteTree(root);
        }
    }
}

public class HealthInspectionV2Tests
{
    private static HealthInspectionService NewService(
        string root,
        Func<CancellationToken, IReadOnlyList<LeftoverItem>>? leftovers = null,
        Func<CancellationToken, IReadOnlyList<StartupItem>>? startups = null)
    {
        var policy = PolicyWhitelist.Load(Path.Combine(root, "missing-policy.json"));
        return new HealthInspectionService(
            snapshotRoot: Path.Combine(root, "health"),
            orphanProvider: _ => [],
            leftoverProvider: leftovers ?? (_ => []),
            shortcutProvider: _ => [],
            startupProvider: startups ?? (_ => []),
            softwareCountProvider: _ => 3,
            policy: policy);
    }

    [Fact]
    public async Task Zero_findings_returns_clear_summary_and_writes_snapshot()
    {
        var root = V05TestHelpers.NewTempDir("health-zero");
        try
        {
            var service = NewService(root);
            var result = await service.InspectAsync();

            result.Ok.Should().BeTrue(result.Error);
            result.Cancelled.Should().BeFalse();
            result.Snapshot!.Findings.Should().BeEmpty();
            result.Summary.Should().Contain("未发现问题");
            result.Comparison!.NewCount.Should().Be(0);
            File.Exists(Path.Combine(root, "health", "latest.json")).Should().BeTrue();
        }
        finally
        {
            V05TestHelpers.DeleteTree(root);
        }
    }

    [Fact]
    public void Findings_are_graded_and_startup_changes_compare_with_previous_snapshot()
    {
        var root = V05TestHelpers.NewTempDir("health-grade");
        try
        {
            var windowsDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            var protectedPath = Path.Combine(windowsDir, "cleanslate-health-probe.tmp");
            Func<CancellationToken, IReadOnlyList<LeftoverItem>> leftovers = _ =>
            [
                new LeftoverItem("l-protected", LeftoverKind.File, protectedPath, "受保护测试", 90, RiskLevel.Low, true, Recoverability.Quarantine),
                new LeftoverItem("l-suggest", LeftoverKind.File, Path.Combine(root, "suggest.tmp"), "建议测试", 90, RiskLevel.Low, true, Recoverability.Quarantine),
            ];
            var service = NewService(root, leftovers: leftovers);

            var first = service.Inspect();
            first.Ok.Should().BeTrue(first.Error);
            first.Snapshot!.Findings.Should().Contain(f => f.Id == "leftover:l-protected" && f.Grade == HealthGrade.Protected);
            first.Snapshot.Findings.Should().Contain(f => f.Id == "leftover:l-suggest" && f.Grade == HealthGrade.Suggest);
            first.Comparison!.NewCount.Should().Be(0);
            first.Comparison.UnchangedCount.Should().Be(2);

            var withStartup = NewService(root, leftovers: leftovers, startups: _ => [new StartupItem("NewApp", "newapp.exe", @"HKCU\Run\NewApp", StartupKind.Registry)]);
            var second = withStartup.Inspect();
            second.Ok.Should().BeTrue(second.Error);
            second.Snapshot!.Findings.Should().Contain(f => f.Category == "启动项变化" && f.Title.Contains("新增启动项"));
            second.Snapshot.Findings.Where(f => f.Category == "启动项变化").Should().OnlyContain(f => f.Grade == HealthGrade.Info);
            second.Comparison!.NewCount.Should().Be(1);
            second.Comparison.UnchangedCount.Should().Be(2);
            second.Comparison.ResolvedCount.Should().Be(0);

            var withoutStartup = NewService(root, leftovers: leftovers);
            var third = withoutStartup.Inspect();
            third.Snapshot!.Findings.Should().Contain(f => f.Title.Contains("启动项已移除"));
            third.Comparison!.NewCount.Should().Be(1);
            third.Comparison.ResolvedCount.Should().Be(1);
            third.Comparison.UnchangedCount.Should().Be(2);
        }
        finally
        {
            V05TestHelpers.DeleteTree(root);
        }
    }

    [Fact]
    public void Cancelled_inspection_does_not_write_snapshot()
    {
        var root = V05TestHelpers.NewTempDir("health-cancel");
        try
        {
            var service = NewService(root);
            using var cts = new CancellationTokenSource();
            cts.Cancel();

            var result = service.Inspect(cts.Token);

            result.Cancelled.Should().BeTrue();
            result.Ok.Should().BeFalse();
            result.Summary.Should().Contain("取消");
            File.Exists(Path.Combine(root, "health", "latest.json")).Should().BeFalse();
        }
        finally
        {
            V05TestHelpers.DeleteTree(root);
        }
    }
}

public class SelfUpdateTests
{
    private static (string PublicPem, string PrivatePem) NewKeyPair()
    {
        using var rsa = RSA.Create(2048);
        return (rsa.ExportSubjectPublicKeyInfoPem(), rsa.ExportPkcs8PrivateKeyPem());
    }

    private static UpdateManifest CloneManifest(UpdateManifest manifest) =>
        JsonSerializer.Deserialize<UpdateManifest>(JsonSerializer.Serialize(manifest))!;

    private static UpdateManifest SignedManifest(string privatePem, string sha256)
    {
        var manifest = new UpdateManifest
        {
            Version = "0.5.0",
            AssetName = "CleanSlate-portable.zip",
            DownloadUrl = "https://github.com/taiwanli/cleanslate/releases/download/v0.5.0/CleanSlate-portable.zip",
            Sha256 = sha256,
            Size = 1234,
            PublishedUtc = DateTime.UtcNow,
        };
        manifest.Signature = SelfUpdateService.SignManifest(manifest, privatePem);
        return manifest;
    }

    [Fact]
    public void Signature_roundtrip_rejects_tampered_manifest_and_plain_http_update_url()
    {
        var (publicPem, privatePem) = NewKeyPair();
        var manifest = SignedManifest(privatePem, new string('a', 64));

        SelfUpdateService.VerifySignature(manifest, publicPem).Should().BeTrue();
        var tamperedSha = CloneManifest(manifest);
        tamperedSha.Sha256 = new string('b', 64);
        SelfUpdateService.VerifySignature(tamperedSha, publicPem).Should().BeFalse();
        var tamperedVersion = CloneManifest(manifest);
        tamperedVersion.Version = "9.9.9";
        SelfUpdateService.VerifySignature(tamperedVersion, publicPem).Should().BeFalse();
        var tamperedAlgorithm = CloneManifest(manifest);
        tamperedAlgorithm.SignatureAlgorithm = "none";
        SelfUpdateService.VerifySignature(tamperedAlgorithm, publicPem).Should().BeFalse();

        var service = new SelfUpdateService(stagingRoot: V05TestHelpers.NewTempDir("update-validate"), publicKeyPem: publicPem);
        try
        {
            var json = JsonSerializer.Serialize(manifest);
            service.ValidateManifestJson(json, "0.5.0").Ok.Should().BeTrue();
            var wrongVersion = service.ValidateManifestJson(json, "0.6.0");
            wrongVersion.Ok.Should().BeFalse();
            wrongVersion.ErrorCode.Should().Be("E_UPDATE_MANIFEST");
            var tampered = service.ValidateManifestJson(json.Replace(new string('a', 64), new string('c', 64), StringComparison.Ordinal), "0.5.0");
            tampered.Ok.Should().BeFalse();
            tampered.ErrorCode.Should().Be("E_UPDATE_SIGNATURE");

            SelfUpdateService.IsAllowedUpdateUrl("http://example.com/update-manifest.json").Should().BeFalse();
            SelfUpdateService.IsAllowedUpdateUrl("http://127.0.0.1:9000/update-manifest.json").Should().BeTrue();
            SelfUpdateService.IsAllowedUpdateUrl("https://github.com/taiwanli/cleanslate/releases/latest").Should().BeTrue();
        }
        finally
        {
            V05TestHelpers.DeleteTree(service.StagingRoot);
        }
    }

    [Fact]
    public void Release_parser_reads_assets_for_manifest_discovery()
    {
        var json = """
        {
          "tag_name": "v0.5.0",
          "html_url": "https://github.com/taiwanli/cleanslate/releases/tag/v0.5.0",
          "draft": false,
          "prerelease": false,
          "assets": [
            { "name": "update-manifest.json", "browser_download_url": "https://github.com/taiwanli/cleanslate/releases/download/v0.5.0/update-manifest.json", "size": 512 },
            { "name": "CleanSlate-portable.zip", "browser_download_url": "https://github.com/taiwanli/cleanslate/releases/download/v0.5.0/CleanSlate-portable.zip", "size": 2048 }
          ]
        }
        """;
        var result = ReleaseInfoParser.Parse("0.4.0", json);
        result.Success.Should().BeTrue(result.Error);
        result.HasUpdate.Should().BeTrue();
        result.Assets.Should().HaveCount(2);
        result.Assets.Should().Contain(a => a.Name == SelfUpdateService.ManifestAssetName && a.Size == 512);
    }

    [Fact]
    public void Stage_rejects_hash_mismatch_and_zip_slip_and_apply_then_rollback_restores_backup()
    {
        var root = V05TestHelpers.NewTempDir("update-stage");
        try
        {
            var (publicPem, privatePem) = NewKeyPair();
            var service = new SelfUpdateService(Path.Combine(root, "staging"), publicPem);

            var package = Path.Combine(root, "package.zip");
            using (var zip = ZipFile.Open(package, ZipArchiveMode.Create))
            {
                WriteZipEntry(zip, "App/CleanSlate.exe", "v2");
                WriteZipEntry(zip, "App/new.txt", "new-file");
            }

            var goodSha = UninstallRulePackService.ComputeSha256(package);
            var badManifest = SignedManifest(privatePem, new string('0', 64));
            var badStage = service.StageInstall(package, badManifest);
            badStage.Ok.Should().BeFalse();
            badStage.ErrorCode.Should().Be("E_UPDATE_HASH");

            var slipPackage = Path.Combine(root, "slip.zip");
            using (var zip = ZipFile.Open(slipPackage, ZipArchiveMode.Create))
            {
                WriteZipEntry(zip, "App/CleanSlate.exe", "v2");
                WriteZipEntry(zip, "../evil.txt", "escape");
            }

            var slipManifest = SignedManifest(privatePem, UninstallRulePackService.ComputeSha256(slipPackage));
            var slipStage = service.StageInstall(slipPackage, slipManifest);
            slipStage.Ok.Should().BeFalse();
            slipStage.ErrorCode.Should().Be("E_UPDATE_ZIP");
            File.Exists(Path.Combine(root, "evil.txt")).Should().BeFalse();
            File.Exists(Path.Combine(root, "staging", "0.5.0", "evil.txt")).Should().BeFalse();

            var manifest = SignedManifest(privatePem, goodSha);
            var staged = service.StageInstall(package, manifest);
            staged.Ok.Should().BeTrue(staged.Message);
            File.Exists(Path.Combine(staged.PayloadRoot!, "App", "CleanSlate.exe")).Should().BeTrue();
            service.LoadPending().Should().NotBeNull();

            var appRoot = Path.Combine(root, "installed");
            Directory.CreateDirectory(Path.Combine(appRoot, "App"));
            File.WriteAllText(Path.Combine(appRoot, "App", "CleanSlate.exe"), "v1");
            File.WriteAllText(Path.Combine(appRoot, "App", "user-note.txt"), "original");
            var userData = Path.Combine(root, "local-user-data.txt");
            File.WriteAllText(userData, "keep");

            var applied = service.ApplyStagedUpdate(appRoot);
            applied.Ok.Should().BeTrue(applied.Message);
            applied.RolledBack.Should().BeFalse();
            File.ReadAllText(Path.Combine(appRoot, "App", "CleanSlate.exe")).Should().Be("v2");
            File.Exists(Path.Combine(appRoot, "App", "new.txt")).Should().BeTrue();
            applied.BackupPath.Should().NotBeNullOrWhiteSpace();
            File.ReadAllText(Path.Combine(applied.BackupPath!, "CleanSlate.exe")).Should().Be("v1");
            service.LoadPending().Should().BeNull();

            var rolledBack = service.RollbackLastInstall(appRoot);
            rolledBack.Ok.Should().BeTrue(rolledBack.Message);
            rolledBack.RolledBack.Should().BeTrue();
            File.ReadAllText(Path.Combine(appRoot, "App", "CleanSlate.exe")).Should().Be("v1");
            File.Exists(Path.Combine(appRoot, "App", "new.txt")).Should().BeFalse();
            File.ReadAllText(userData).Should().Be("keep");

            // Rollback target mismatch must be refused.
            var otherRoot = Path.Combine(root, "other-install");
            Directory.CreateDirectory(otherRoot);
            File.WriteAllText(Path.Combine(root, "staging", "last-install.json"), File.ReadAllText(Path.Combine(root, "staging", "last-rollback.json")));
            service.RollbackLastInstall(otherRoot).Ok.Should().BeFalse();
        }
        finally
        {
            V05TestHelpers.DeleteTree(root);
        }
    }

    private static void WriteZipEntry(ZipArchive zip, string name, string content)
    {
        var entry = zip.CreateEntry(name);
        using var writer = new StreamWriter(entry.Open(), Encoding.UTF8);
        writer.Write(content);
    }
}