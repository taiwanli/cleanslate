using System.IO.Compression;
using System.Text.Json;
using CleanSlate.AgentRules;
using CleanSlate.App.Services;
using CleanSlate.Core;
using CleanSlate.Inventory;
using CleanSlate.Safety;
using FluentAssertions;
using Xunit;

namespace CleanSlate.UnitTests;

public class UninstallSnapshotTrackerTests
{
    [Fact]
    public void Analyze_returns_surviving_folder_as_unselected_evidence_backed_leftover()
    {
        var root = NewTempDir("snap-root");
        try
        {
            var file = Path.Combine(root, "main.dll");
            File.WriteAllText(file, "12345");
            var entry = NewEntry("SnapApp", root);

            var before = new InstallSnapshot(
                "before", DateTime.UtcNow, [root],
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    [file] = "hash1",
                    [Path.Combine(root, "gone.dll")] = "hash2",
                },
                [root]);
            var after = new InstallSnapshot(
                "after", DateTime.UtcNow, [root],
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [file] = "hash1" },
                [root]);

            var tracker = new UninstallSnapshotTracker();
            var evidence = tracker.Analyze(entry, before, after);

            evidence.Captured.Should().BeTrue();
            evidence.RemovedFileCount.Should().Be(1);
            evidence.AddedFileCount.Should().Be(0);
            evidence.RemainingFileCount.Should().Be(1);
            evidence.TotalBytes.Should().Be(5);
            evidence.Leftovers.Should().ContainSingle();
            var leftover = evidence.Leftovers[0];
            leftover.Kind.Should().Be(LeftoverKind.Folder);
            leftover.PathOrKey.Should().Be(root);
            leftover.Confidence.Should().Be(90);
            leftover.Risk.Should().Be(RiskLevel.Medium);
            leftover.DefaultSelected.Should().BeFalse();
            leftover.SizeBytes.Should().Be(5);
            leftover.Evidence.Should().Contain("卸载前后快照");
            leftover.MatchReason.Should().Contain("仍保留");
        }
        finally
        {
            DeleteTree(root);
        }
    }

    [Fact]
    public void Analyze_returns_removed_folder_as_no_residual()
    {
        var root = NewTempDir("snap-removed");
        var entry = NewEntry("SnapApp", root);
        var before = new InstallSnapshot(
            "before", DateTime.UtcNow, [root],
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                [Path.Combine(root, "main.dll")] = "hash1",
            },
            [root]);
        var after = new InstallSnapshot(
            "after", DateTime.UtcNow, [root],
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            []);

        try
        {
            var evidence = new UninstallSnapshotTracker().Analyze(entry, before, after);
            evidence.Captured.Should().BeTrue();
            evidence.RemovedFileCount.Should().Be(1);
            evidence.Leftovers.Should().BeEmpty();
            evidence.Summary.Should().Contain("未发现残留");
        }
        finally
        {
            DeleteTree(root);
        }
    }

    [Fact]
    public void Analyze_single_file_root_still_present_is_reported_as_file()
    {
        var root = NewTempDir("snap-file");
        var file = Path.Combine(root, "config.ini");
        File.WriteAllText(file, "abc");
        var entry = NewEntry("SnapApp", file);
        var before = new InstallSnapshot(
            "before", DateTime.UtcNow, [file],
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [file] = "hash" },
            []);
        var after = new InstallSnapshot(
            "after", DateTime.UtcNow, [file],
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [file] = "hash" },
            []);

        try
        {
            var evidence = new UninstallSnapshotTracker().Analyze(entry, before, after);
            evidence.Leftovers.Should().ContainSingle();
            evidence.Leftovers[0].Kind.Should().Be(LeftoverKind.File);
            evidence.Leftovers[0].PathOrKey.Should().Be(file);
            evidence.Leftovers[0].SizeBytes.Should().Be(3);
            evidence.TotalBytes.Should().Be(3);
        }
        finally
        {
            DeleteTree(root);
        }
    }

    [Fact]
    public void MergeWithScan_deduplicates_exact_paths_and_keeps_higher_confidence()
    {
        var app = @"C:\Temp\CSApp";
        var snapshot = new LeftoverItem(
            "snap", LeftoverKind.Folder, app, "snapshot", 90, RiskLevel.Medium, false, Recoverability.Quarantine)
        {
            Evidence = "卸载前后快照",
            SizeBytes = 100,
        };
        var scanned = new LeftoverItem(
            "scan", LeftoverKind.Folder, app + "\\", "name", 70, RiskLevel.Low, true, Recoverability.Quarantine)
        {
            SizeBytes = 20,
        };

        var merged = UninstallSnapshotTracker.MergeWithScan([scanned], [snapshot]);

        merged.Should().ContainSingle();
        merged[0].Confidence.Should().Be(90);
        merged[0].Evidence.Should().Contain("卸载前后快照").And.Contain("名称匹配");
        merged[0].MatchReason.Should().Contain("snapshot").And.Contain("name");
        merged[0].SizeBytes.Should().Be(100);
    }

    [Fact]
    public void MergeWithScan_folds_snapshot_child_into_broader_scanned_folder()
    {
        var parent = @"C:\Temp\CSApp";
        var child = parent + @"\cache";
        var snapshotChild = new LeftoverItem(
            "snap", LeftoverKind.Folder, child, "snapshot", 90, RiskLevel.Medium, false, Recoverability.Quarantine)
        {
            Evidence = "卸载前后快照",
            SizeBytes = 30,
        };
        var scannedParent = new LeftoverItem(
            "scan", LeftoverKind.Folder, parent, "name", 70, RiskLevel.Low, true, Recoverability.Quarantine)
        {
            SizeBytes = 10,
        };

        var merged = UninstallSnapshotTracker.MergeWithScan([scannedParent], [snapshotChild]);

        merged.Should().ContainSingle();
        merged[0].PathOrKey.Should().Be(parent);
        merged[0].Confidence.Should().Be(90);
        merged[0].SizeBytes.Should().Be(30);
        merged[0].Evidence.Should().Contain("快照");
    }

    [Fact]
    public void MergeWithScan_drops_scanned_child_covered_by_snapshot_folder()
    {
        var parent = @"C:\Temp\CSApp";
        var scannedChild = new LeftoverItem(
            "scan", LeftoverKind.File, parent + @"\cache\a.dat", "name", 80, RiskLevel.Low, true, Recoverability.Quarantine);
        var snapshotFolder = new LeftoverItem(
            "snap", LeftoverKind.Folder, parent, "snapshot", 90, RiskLevel.Medium, false, Recoverability.Quarantine)
        {
            Evidence = "卸载前后快照",
            SizeBytes = 100,
        };

        var merged = UninstallSnapshotTracker.MergeWithScan([scannedChild], [snapshotFolder]);

        merged.Should().ContainSingle();
        merged[0].PathOrKey.Should().Be(parent);
    }

    [Fact]
    public void MergeWithScan_does_not_treat_registry_key_as_child_of_filesystem_folder()
    {
        var snapshot = new LeftoverItem(
            "snap", LeftoverKind.Folder, @"C:\Temp\CSApp", "snapshot", 90, RiskLevel.Medium, false, Recoverability.Quarantine);
        var registry = new LeftoverItem(
            "reg", LeftoverKind.Registry, @"HKCU\Software\CSApp", "name", 80, RiskLevel.Medium, false, Recoverability.None);

        var merged = UninstallSnapshotTracker.MergeWithScan([registry], [snapshot]);

        merged.Should().HaveCount(2);
    }

    [Fact]
    public void PlanRoots_includes_install_dir_and_product_prefixed_data_dirs_only()
    {
        var install = NewTempDir("snap-install");
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var product = "CsSnap" + Guid.NewGuid().ToString("N")[..8];
        var vendor = "Vendor" + Guid.NewGuid().ToString("N")[..8];
        var productDir = Path.Combine(localAppData, product);
        var productDataDir = Path.Combine(localAppData, product + "Data");
        var vendorDir = Path.Combine(localAppData, vendor);
        try
        {
            Directory.CreateDirectory(productDir);
            Directory.CreateDirectory(productDataDir);
            Directory.CreateDirectory(vendorDir);

            var roots = UninstallSnapshotTracker.PlanRoots(NewEntry(product, install));

            roots.Should().Contain(Path.GetFullPath(install));
            roots.Should().Contain(Path.GetFullPath(productDir));
            roots.Should().Contain(Path.GetFullPath(productDataDir));

            // Reverse-prefix match ("Vendor..." folder vs "Vendor... Pro" product) must not pull in shared vendor folders.
            var reverse = UninstallSnapshotTracker.PlanRoots(NewEntry(vendor + " Pro Suite", install));
            reverse.Should().NotContain(Path.GetFullPath(vendorDir));
        }
        finally
        {
            DeleteTree(install);
            DeleteTree(productDir);
            DeleteTree(productDataDir);
            DeleteTree(vendorDir);
        }
    }

    [Fact]
    public void PlanRoots_skips_drive_root_install_location()
    {
        var entry = NewEntry("Tiny", @"C:\");
        UninstallSnapshotTracker.PlanRoots(entry).Should().NotContain(@"C:\");
    }

    private static SoftwareEntry NewEntry(string name, string location) =>
        new("id-" + name, name, "pub", "1.0", SoftwareSource.Registry, location, null, 0, [], false, false);

    internal static string NewTempDir(string prefix)
    {
        var path = Path.Combine(Path.GetTempPath(), "CleanSlateV04", prefix + "-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    internal static void DeleteTree(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, true);
            else if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
            // best-effort test cleanup
        }
    }
}

public class QuarantineManagerTests
{
    [Fact]
    public void List_restore_item_and_restore_job_roundtrip_for_file_and_folder()
    {
        var root = UninstallSnapshotTrackerTests.NewTempDir("qm-root");
        var work = UninstallSnapshotTrackerTests.NewTempDir("qm-work");
        try
        {
            var file = Path.Combine(work, "a.txt");
            File.WriteAllText(file, "alpha");
            var folder = Path.Combine(work, "cache");
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "b.bin"), "beta-data");

            var q = new QuarantineService(root);
            q.QuarantineFile(file, "job-a", "leftover file").Success.Should().BeTrue();
            q.QuarantineFolder(folder, "job-a", "leftover folder").Success.Should().BeTrue();

            var manager = new QuarantineManager(q);
            var items = manager.ListItems();
            items.Should().HaveCount(2);
            items.Should().OnlyContain(i => i.Restorable && i.JobId == "job-a");
            items.Select(i => i.Kind).Should().Contain("File").And.Contain("Folder");
            manager.GetTotalBytes().Should().Be(5 + 9);

            var fileItem = items.Single(i => i.Kind == "File");
            var restore = manager.RestoreItem(fileItem);
            restore.Success.Should().BeTrue(restore.Error);
            File.Exists(file).Should().BeTrue();
            File.ReadAllText(file).Should().Be("alpha");
            manager.ListItems().Should().ContainSingle();

            var jobSummary = manager.RestoreJob("job-a");
            jobSummary.Restored.Should().Be(1);
            jobSummary.Failed.Should().Be(0);
            Directory.Exists(folder).Should().BeTrue();
            manager.ListItems().Should().BeEmpty();
        }
        finally
        {
            UninstallSnapshotTrackerTests.DeleteTree(root);
            UninstallSnapshotTrackerTests.DeleteTree(work);
        }
    }

    [Fact]
    public void RestoreItem_refuses_to_overwrite_existing_destination()
    {
        var root = UninstallSnapshotTrackerTests.NewTempDir("qm-root");
        var work = UninstallSnapshotTrackerTests.NewTempDir("qm-work");
        try
        {
            var file = Path.Combine(work, "a.txt");
            File.WriteAllText(file, "original");
            var q = new QuarantineService(root);
            var quarantined = q.QuarantineFile(file, "job-b", "leftover");
            quarantined.Success.Should().BeTrue();
            File.WriteAllText(file, "newer-content");

            var manager = new QuarantineManager(q);
            var item = manager.ListItems().Single();
            var result = manager.RestoreItem(item);

            result.Success.Should().BeFalse();
            File.ReadAllText(file).Should().Be("newer-content");
        }
        finally
        {
            UninstallSnapshotTrackerTests.DeleteTree(root);
            UninstallSnapshotTrackerTests.DeleteTree(work);
        }
    }

    [Fact]
    public void DeleteItem_removes_payload_and_returns_freed_bytes()
    {
        var root = UninstallSnapshotTrackerTests.NewTempDir("qm-root");
        var work = UninstallSnapshotTrackerTests.NewTempDir("qm-work");
        try
        {
            var file = Path.Combine(work, "del.txt");
            File.WriteAllText(file, "1234567890");
            var q = new QuarantineService(root);
            q.QuarantineFile(file, "job-del", "leftover").Success.Should().BeTrue();
            var manager = new QuarantineManager(q);
            var item = manager.ListItems().Single();

            var deleted = manager.DeleteItem(item);

            deleted.Success.Should().BeTrue(deleted.ErrorMessage);
            deleted.BytesFreed.Should().Be(10);
            File.Exists(item.QuarantinePath).Should().BeFalse();
            manager.ListItems().Should().BeEmpty();
            Directory.Exists(root).Should().BeTrue();
            Directory.EnumerateFileSystemEntries(root).Should().BeEmpty();
        }
        finally
        {
            UninstallSnapshotTrackerTests.DeleteTree(root);
            UninstallSnapshotTrackerTests.DeleteTree(work);
        }
    }

    [Fact]
    public void DeleteItem_rejects_outside_root_forged_directory_and_tampered_metadata()
    {
        var root = UninstallSnapshotTrackerTests.NewTempDir("qm-root");
        var work = UninstallSnapshotTrackerTests.NewTempDir("qm-work");
        try
        {
            var victim = Path.Combine(work, "victim.txt");
            File.WriteAllText(victim, "keep");
            var manager = new QuarantineManager(new QuarantineService(root));

            var outside = new QuarantineItemInfo(
                "job", victim, victim, work, "File", "forged", DateTime.UtcNow, 4, true);
            manager.DeleteItem(outside).Success.Should().BeFalse();
            File.Exists(victim).Should().BeTrue();

            var badDepth = Path.Combine(root, "..", "job");
            var forgedDepth = new QuarantineItemInfo(
                "job", victim, victim, badDepth, "File", "forged", DateTime.UtcNow, 4, true);
            manager.DeleteItem(forgedDepth).Success.Should().BeFalse();

            var qFile = Path.Combine(work, "real.txt");
            File.WriteAllText(qFile, "real");
            var quarantined = new QuarantineService(root).QuarantineFile(qFile, "job-meta", "leftover");
            quarantined.Success.Should().BeTrue();
            var metaPath = Path.Combine(Path.GetDirectoryName(quarantined.Record!.QuarantinePath)!, "meta.json");
            var meta = JsonSerializer.Deserialize<QuarantineRecord>(File.ReadAllText(metaPath))!;
            var tampered = meta with { QuarantinePath = victim };
            File.WriteAllText(metaPath, JsonSerializer.Serialize(tampered));

            manager.ListItems().Should().BeEmpty();
            manager.DeleteItem(new QuarantineItemInfo(
                meta.JobId, meta.SourcePath, victim, Path.GetDirectoryName(quarantined.Record.QuarantinePath)!,
                "File", meta.Reason, meta.UtcTimestamp, 4, true)).Success.Should().BeFalse();
            File.Exists(victim).Should().BeTrue();
            File.Exists(quarantined.Record.QuarantinePath).Should().BeTrue();
        }
        finally
        {
            UninstallSnapshotTrackerTests.DeleteTree(root);
            UninstallSnapshotTrackerTests.DeleteTree(work);
        }
    }

    [Fact]
    public void PurgeExpired_honors_retention_and_cutoff()
    {
        var root = UninstallSnapshotTrackerTests.NewTempDir("qm-root");
        var work = UninstallSnapshotTrackerTests.NewTempDir("qm-work");
        try
        {
            var file = Path.Combine(work, "old.txt");
            File.WriteAllText(file, "old");
            var q = new QuarantineService(root);
            q.QuarantineFile(file, "job-old", "leftover").Success.Should().BeTrue();
            var manager = new QuarantineManager(q);

            var forever = manager.PurgeExpired(0);
            forever.DeletedCount.Should().Be(0);
            forever.Notes.Should().NotBeEmpty();
            manager.ListItems().Should().ContainSingle();

            var notYet = manager.PurgeExpired(30, DateTime.UtcNow);
            notYet.DeletedCount.Should().Be(0);
            manager.ListItems().Should().ContainSingle();

            var expired = manager.PurgeExpired(30, DateTime.UtcNow.AddDays(31));
            expired.DeletedCount.Should().Be(1);
            expired.FailedCount.Should().Be(0);
            expired.BytesFreed.Should().Be(3);
            manager.ListItems().Should().BeEmpty();
        }
        finally
        {
            UninstallSnapshotTrackerTests.DeleteTree(root);
            UninstallSnapshotTrackerTests.DeleteTree(work);
        }
    }
}

public class StartupItemManagerTests
{
    [Fact]
    public void Disable_rejects_non_standard_registry_paths_and_temporary_folders()
    {
        var root = UninstallSnapshotTrackerTests.NewTempDir("startup-root");
        try
        {
            var manager = new StartupItemManager(root);

            var badKey = manager.Disable(new StartupItem("evil", "cmd", @"HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\Shell Folders", StartupKind.Registry));
            badKey.Success.Should().BeFalse();
            badKey.ErrorCode.Should().Be("E_UNSUPPORTED");

            var tempFile = Path.Combine(root, "not-startup.lnk");
            File.WriteAllText(tempFile, "x");
            var badFolder = manager.Disable(new StartupItem("x", tempFile, tempFile, StartupKind.Folder));
            badFolder.Success.Should().BeFalse();
            badFolder.ErrorCode.Should().Be("E_UNSUPPORTED");
            File.Exists(tempFile).Should().BeTrue();
        }
        finally
        {
            UninstallSnapshotTrackerTests.DeleteTree(root);
        }
    }

    [Fact]
    public void Restore_rejects_missing_id_and_tampered_backup_path()
    {
        var root = UninstallSnapshotTrackerTests.NewTempDir("startup-root");
        var outside = UninstallSnapshotTrackerTests.NewTempDir("startup-outside");
        var startupFolder = Environment.GetFolderPath(Environment.SpecialFolder.Startup);
        var target = Path.Combine(startupFolder, "CleanSlate-tampered-" + Guid.NewGuid().ToString("N") + ".lnk");
        try
        {
            Directory.CreateDirectory(startupFolder);
            var source = Path.Combine(outside, "source.lnk");
            File.WriteAllText(source, "payload");
            var record = new DisabledStartupItem(
                "tampered", "Tampered", source, target, StartupKind.Folder, source, null, null, DateTime.UtcNow);
            File.WriteAllText(Path.Combine(root, "disabled.json"), JsonSerializer.Serialize(new[] { record }));

            var manager = new StartupItemManager(root);
            manager.Restore("missing").Success.Should().BeFalse();
            var restore = manager.Restore("tampered");
            restore.Success.Should().BeFalse();
            restore.ErrorCode.Should().Be("E_BACKUP");
            File.Exists(target).Should().BeFalse();
            File.Exists(source).Should().BeTrue();
        }
        finally
        {
            UninstallSnapshotTrackerTests.DeleteTree(root);
            UninstallSnapshotTrackerTests.DeleteTree(outside);
            try { if (File.Exists(target)) File.Delete(target); } catch { }
        }
    }

    [Fact]
    public void Folder_disable_and_restore_roundtrip_within_startup_folder()
    {
        var root = UninstallSnapshotTrackerTests.NewTempDir("startup-root");
        var startupFolder = Environment.GetFolderPath(Environment.SpecialFolder.Startup);
        var name = "CleanSlate-test-" + Guid.NewGuid().ToString("N")[..10] + ".startupstub";
        var target = Path.Combine(startupFolder, name);
        try
        {
            Directory.CreateDirectory(startupFolder);
            File.WriteAllText(target, "stub");
            var manager = new StartupItemManager(root);
            var item = new StartupItem(Path.GetFileNameWithoutExtension(name), target, target, StartupKind.Folder);

            var disabled = manager.Disable(item);
            disabled.Success.Should().BeTrue(disabled.Message);
            File.Exists(target).Should().BeFalse();
            var record = manager.ListDisabled().Should().ContainSingle().Subject;
            File.Exists(record.BackupPath!).Should().BeTrue();

            var restored = manager.Restore(record.Id);
            restored.Success.Should().BeTrue(restored.Message);
            File.Exists(target).Should().BeTrue();
            manager.ListDisabled().Should().BeEmpty();
        }
        finally
        {
            UninstallSnapshotTrackerTests.DeleteTree(root);
            try { if (File.Exists(target)) File.Delete(target); } catch { }
        }
    }
}

public class AgentBackupAndGateTests
{
    [Fact]
    public void Backup_copies_config_and_credentials_and_records_model_as_manifest_only()
    {
        var backupRoot = UninstallSnapshotTrackerTests.NewTempDir("agent-backup");
        var work = UninstallSnapshotTrackerTests.NewTempDir("agent-work");
        try
        {
            var config = Path.Combine(work, "config.json");
            File.WriteAllText(config, "{\"k\":1}");
            var cred = Path.Combine(work, "credential.json");
            File.WriteAllText(cred, "{\"token\":\"secret\"}");
            var modelDir = Path.Combine(work, "model");
            Directory.CreateDirectory(modelDir);
            File.WriteAllBytes(Path.Combine(modelDir, "weights.bin"), new byte[128]);

            var layers = new[]
            {
                Layer("L3Config", RiskLevel.Low, false, config),
                Layer("L4Credential", RiskLevel.High, false, cred),
                Layer("L5Model", RiskLevel.High, false, modelDir),
            };

            var service = new AgentBackupService(backupRoot);
            var result = service.CreateBackup(layers, "job-1");

            result.Success.Should().BeTrue(result.Summary);
            result.BackupPath.Should().NotBeNullOrWhiteSpace();
            File.Exists(result.BackupPath!).Should().BeTrue();
            result.CopiedFiles.Should().Be(2);
            result.CopiedBytes.Should().BeGreaterThan(0);

            using var zip = ZipFile.OpenRead(result.BackupPath!);
            var names = zip.Entries.Select(e => e.FullName).ToList();
            names.Should().Contain("manifest.json");
            names.Should().Contain("demo/L3Config/config.json");
            names.Should().Contain("demo/L4Credential/credential.json");
            names.Should().NotContain(e => e.Contains("weights.bin", StringComparison.OrdinalIgnoreCase));

            using var reader = new StreamReader(zip.GetEntry("manifest.json")!.Open());
            var manifestJson = reader.ReadToEnd();
            manifestJson.Should().Contain("manifest-only");
            manifestJson.Should().Contain("L5Model");
            var manifest = JsonSerializer.Deserialize<AgentBackupManifest>(manifestJson);
            manifest.Should().NotBeNull();
            manifest!.LayerCount.Should().Be(3);
            manifest.Entries.Single(e => e.LayerName == "L5Model").Mode.Should().Be("manifest-only");
            manifest.Entries.Single(e => e.LayerName == "L4Credential").Mode.Should().Be("copied");

            service.CreateBackup([], "job-empty").Success.Should().BeFalse();
            service.CreateBackup(layers, "bad/id").Success.Should().BeFalse();
        }
        finally
        {
            UninstallSnapshotTrackerTests.DeleteTree(backupRoot);
            UninstallSnapshotTrackerTests.DeleteTree(work);
        }
    }

    [Fact]
    public void Sensitive_agent_cleanup_requires_confirmation_and_existing_backup()
    {
        var baseRoot = UninstallSnapshotTrackerTests.NewTempDir("workflow-root");
        var work = UninstallSnapshotTrackerTests.NewTempDir("workflow-work");
        try
        {
            var cred = Path.Combine(work, "credential.json");
            File.WriteAllText(cred, "{\"token\":\"keep\"}");
            var workflow = new CleanupWorkflowService(
                quarantineRoot: Path.Combine(baseRoot, "quarantine"),
                undoRoot: Path.Combine(baseRoot, "undo"),
                reportDirectory: Path.Combine(baseRoot, "reports"),
                startupRoot: Path.Combine(baseRoot, "startup"),
                agentBackupRoot: Path.Combine(baseRoot, "agent-backup"));
            var sensitive = Layer("L4Credential", RiskLevel.High, false, cred);

            var noConsent = workflow.CleanAgentLayers([sensitive], "job-no-consent");
            noConsent.Deleted.Should().Be(0);
            noConsent.Skipped.Should().Be(1);
            File.Exists(cred).Should().BeTrue();

            var noBackup = workflow.CleanAgentLayers([sensitive], "job-no-backup", allowSensitiveConfirmed: true, backupPath: null);
            noBackup.Deleted.Should().Be(0);
            noBackup.Skipped.Should().Be(1);
            File.Exists(cred).Should().BeTrue();

            var missingZip = workflow.CleanAgentLayers([sensitive], "job-missing-zip", allowSensitiveConfirmed: true, backupPath: Path.Combine(work, "nope.zip"));
            missingZip.Deleted.Should().Be(0);
            File.Exists(cred).Should().BeTrue();

            var backup = workflow.BackupAgentLayers([sensitive], "job-backup");
            backup.Success.Should().BeTrue(backup.Summary);
            var confirmed = workflow.CleanAgentLayers([sensitive], "job-confirmed", allowSensitiveConfirmed: true, backupPath: backup.BackupPath);

            confirmed.Deleted.Should().Be(1);
            confirmed.Skipped.Should().Be(0);
            confirmed.Errors.Should().BeEmpty();
            confirmed.BackupPath.Should().Be(backup.BackupPath);
            File.Exists(cred).Should().BeFalse();
            workflow.Quarantine.ListItems().Should().ContainSingle(i => i.SourcePath == cred && i.Restorable);
        }
        finally
        {
            UninstallSnapshotTrackerTests.DeleteTree(baseRoot);
            UninstallSnapshotTrackerTests.DeleteTree(work);
        }
    }

    private static AgentLayerItem Layer(string layerName, RiskLevel risk, bool defaultSelected, string target) =>
        new("demo", "Demo Agent", layerName, risk, defaultSelected, target, null, true);
}

public class SettingsAndUpdateTests
{
    [Fact]
    public void AppSettings_roundtrip_clamps_negative_retention_and_survives_corruption()
    {
        var dir = UninstallSnapshotTrackerTests.NewTempDir("settings");
        try
        {
            var path = Path.Combine(dir, "settings.json");
            var service = new AppSettingsService(path);
            service.Current.QuarantineRetentionDays.Should().Be(30);
            service.Current.CheckUpdatesOnStartup.Should().BeTrue();

            service.Update(s =>
            {
                s.QuarantineRetentionDays = -5;
                s.CheckUpdatesOnStartup = false;
                s.UpdateFeedUrl = "https://example.test/releases/latest";
            });
            service.Current.QuarantineRetentionDays.Should().Be(0);

            var reloaded = new AppSettingsService(path);
            reloaded.Current.QuarantineRetentionDays.Should().Be(0);
            reloaded.Current.CheckUpdatesOnStartup.Should().BeFalse();
            reloaded.Current.UpdateFeedUrl.Should().Be("https://example.test/releases/latest");

            File.WriteAllText(path, "{ broken json");
            var corrupted = new AppSettingsService(path);
            corrupted.Current.QuarantineRetentionDays.Should().Be(30);
            corrupted.Current.CheckUpdatesOnStartup.Should().BeTrue();
        }
        finally
        {
            UninstallSnapshotTrackerTests.DeleteTree(dir);
        }
    }

    [Fact]
    public void InventoryCache_roundtrips_software_entries_and_ignores_corrupt_file()
    {
        var dir = UninstallSnapshotTrackerTests.NewTempDir("cache");
        try
        {
            var path = Path.Combine(dir, "inventory.json");
            var cache = new InventoryCacheService(path);
            cache.Load().Should().BeEmpty();

            var entry = new SoftwareEntry(
                "id1", "Demo App", "Demo Pub", "1.2.3", SoftwareSource.Portable, @"C:\Demo", null, 1234, ["tag"], false, false)
            {
                QuietUninstallString = "/S",
            };
            cache.Save([entry]);

            var loaded = cache.Load();
            loaded.Should().ContainSingle();
            loaded[0].DisplayName.Should().Be("Demo App");
            loaded[0].Source.Should().Be(SoftwareSource.Portable);
            loaded[0].QuietUninstallString.Should().Be("/S");

            File.WriteAllText(path, "not-json");
            cache.Load().Should().BeEmpty();
        }
        finally
        {
            UninstallSnapshotTrackerTests.DeleteTree(dir);
        }
    }

    [Theory]
    [InlineData("0.3.0", "v0.4.0", false, false, true, "0.4.0")]
    [InlineData("0.4.0", "v0.4.0", false, false, false, "0.4.0")]
    [InlineData("0.4.0", "v0.3.9", false, false, false, "0.3.9")]
    [InlineData("0.4.0-beta.1", "v0.4.0", false, true, false, "0.4.0")]
    [InlineData("0.4.0", "v0.5.0", true, false, false, "0.5.0")]
    public void ReleaseInfoParser_compares_versions_and_skips_draft_or_prerelease(
        string current, string tag, bool draft, bool prerelease, bool expectedUpdate, string expectedLatest)
    {
        var json = JsonSerializer.Serialize(new
        {
            tag_name = tag,
            html_url = "https://github.com/taiwanli/cleanslate/releases/tag/" + tag,
            draft,
            prerelease,
        });

        var result = ReleaseInfoParser.Parse(current, json);

        result.Success.Should().BeTrue(result.Error);
        result.HasUpdate.Should().Be(expectedUpdate);
        result.LatestVersion.Should().Be(expectedLatest);
        result.ReleaseUrl.Should().Contain("/releases/tag/");
    }

    [Fact]
    public async Task ReleaseInfoParser_rejects_invalid_payloads_and_update_check_requires_https()
    {
        var badJson = ReleaseInfoParser.Parse("0.4.0", "not json");
        badJson.Success.Should().BeFalse();
        badJson.Error.Should().NotBeNullOrWhiteSpace();

        var badTag = ReleaseInfoParser.Parse("0.4.0", "{\"tag_name\":\"nightly\"}");
        badTag.Success.Should().BeFalse();

        var svc = new UpdateCheckService();
        var insecure = await svc.CheckAsync("http://example.com/releases/latest");
        insecure.Success.Should().BeFalse();
        insecure.Summary.Should().Contain("HTTPS");
    }

    [Fact]
    public void Diagnostics_zip_contains_environment_settings_and_summaries()
    {
        var root = UninstallSnapshotTrackerTests.NewTempDir("diag-root");
        var outDir = UninstallSnapshotTrackerTests.NewTempDir("diag-out");
        try
        {
            var workflow = new CleanupWorkflowService(
                quarantineRoot: Path.Combine(root, "quarantine"),
                undoRoot: Path.Combine(root, "undo"),
                reportDirectory: Path.Combine(root, "reports"),
                startupRoot: Path.Combine(root, "startup"),
                agentBackupRoot: Path.Combine(root, "agent-backup"));
            var settings = new AppSettingsService(Path.Combine(root, "settings.json"));
            settings.Update(s => s.QuarantineRetentionDays = 14);

            var service = new DiagnosticsService(workflow, settings, outDir);
            var zipPath = service.CreateZip(new DateTime(2026, 12, 25, 10, 0, 0, DateTimeKind.Utc));

            File.Exists(zipPath).Should().BeTrue();
            using var zip = ZipFile.OpenRead(zipPath);
            var names = zip.Entries.Select(e => e.FullName).ToList();
            names.Should().Contain("environment.json");
            names.Should().Contain("settings.json");
            names.Should().Contain("quarantine-summary.json");
            names.Should().Contain("undo-summary.json");

            using var envReader = new StreamReader(zip.GetEntry("environment.json")!.Open());
            var env = envReader.ReadToEnd();
            env.Should().Contain("CleanSlate");

            using var settingsReader = new StreamReader(zip.GetEntry("settings.json")!.Open());
            var savedSettings = JsonSerializer.Deserialize<AppSettings>(settingsReader.ReadToEnd());
            savedSettings.Should().NotBeNull();
            savedSettings!.QuarantineRetentionDays.Should().Be(14);

            // Same timestamp must not overwrite an existing archive.
            var second = service.CreateZip(new DateTime(2026, 12, 25, 10, 0, 0, DateTimeKind.Utc));
            second.Should().NotBe(zipPath);
            File.Exists(second).Should().BeTrue();
        }
        finally
        {
            UninstallSnapshotTrackerTests.DeleteTree(root);
            UninstallSnapshotTrackerTests.DeleteTree(outDir);
        }
    }
}