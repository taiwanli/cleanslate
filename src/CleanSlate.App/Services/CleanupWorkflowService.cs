using System.IO;
using System.Runtime.Versioning;
using CleanSlate.AgentRules;
using CleanSlate.Core;
using CleanSlate.ElevatedHelper;
using CleanSlate.Inventory;
using CleanSlate.Leftover;
using CleanSlate.Safety;
using CleanSlate.Uninstall;

namespace CleanSlate.App.Services;

/// <summary>
/// Orchestrates inventory, uninstall, leftover scan, quarantine, undo log and report export.
/// </summary>
public sealed class CleanupWorkflowService
{
    private readonly ElevatedCleanupClient _elevated = new(
        helperExePath: Path.Combine(AppContext.BaseDirectory, "CleanSlate.ElevatedHelper.exe"));

    private readonly CleanupReportExporter _reportExporter = new();
    private readonly UndoLogService _undoLog;
    private readonly HistoryStore _history;
    private readonly QuarantineRestorer _restorer;
    private readonly AgentRuleLoader _agentLoader = new();
    private readonly AgentCleanupPlanner _agentPlanner = new();
    private readonly ProjectAgentResidualScanner _projectAgentScanner = new();
    private readonly BatchUninstallService _batchUninstall;
    private readonly ForceRemovalPlanner _forceRemoval = new();
    private readonly ForceRemovalExecutor _forceExecutor = new();
    private readonly DelayedFileDeleter _delayedDeleter;
    private readonly InstallMonitor _installMonitor = new();
    private readonly BrowserExtensionInventory _browserExtensions = new();
    private readonly SoftwareRelocator _relocator;
    private readonly PolicyWhitelist _policy;
    private readonly PolicyAuditLog _audit;
    private readonly string? _policyPath;
    private readonly RulePackUpdater _ruleUpdater = new();
    private readonly UninstallSnapshotTracker _snapshotTracker = new();
    private readonly QuarantineManager _quarantineManager;
    private readonly StartupItemManager _startupManager;
    private readonly AgentBackupService _agentBackup;
    private readonly BackgroundGovernanceService _background;
    private readonly UninstallRulePackService _rulePacks;
    private readonly RecoveryCenterService _recovery;
    private readonly SelfUpdateService _selfUpdate;
    private readonly string? _healthSnapshotRoot;
    private readonly string? _reportDirectory;
    private RulePackWatcher? _ruleWatcher;
    private string? _ruleWatcherPath;
    private InstallSnapshot? _monitorBefore;

    public CleanupWorkflowService(
        string? quarantineRoot = null,
        string? undoRoot = null,
        string? reportDirectory = null,
        string? startupRoot = null,
        string? agentBackupRoot = null,
        string? historyPath = null,
        string? pendingRoot = null,
        string? backgroundRoot = null,
        string? relocateRoot = null,
        string? auditRoot = null,
        string? policyPath = null,
        string? builtinRulePackPath = null,
        string? userRulePackPath = null,
        string? healthSnapshotRoot = null,
        string? updateStagingRoot = null,
        IScheduledTaskBackend? scheduledTaskBackend = null,
        Func<string, string, RegistryRestoreOutcome>? registryRestore = null,
        Func<string, int, GovernanceResult>? serviceRestore = null)
    {
        var quarantine = new QuarantineService(quarantineRoot);
        _quarantineManager = new QuarantineManager(quarantine);
        _restorer = new QuarantineRestorer(quarantine);
        _undoLog = new UndoLogService(undoRoot);
        _startupManager = new StartupItemManager(startupRoot);
        _agentBackup = new AgentBackupService(agentBackupRoot);
        _history = new HistoryStore(historyPath);
        _delayedDeleter = new DelayedFileDeleter(pendingRoot);
        _relocator = new SoftwareRelocator(relocateRoot);
        _policyPath = policyPath;
        _policy = PolicyWhitelist.Load(policyPath);
        _audit = new PolicyAuditLog(auditRoot);
        _batchUninstall = new BatchUninstallService(policy: _policy);
        _background = new BackgroundGovernanceService(backgroundRoot, scheduledTaskBackend);
        _rulePacks = new UninstallRulePackService(builtinRulePackPath, userRulePackPath);
        _selfUpdate = new SelfUpdateService(updateStagingRoot);
        _healthSnapshotRoot = healthSnapshotRoot;
        _recovery = new RecoveryCenterService(
            _undoLog,
            _quarantineManager,
            _startupManager,
            _relocator,
            _history,
            recoveryStateRoot(backgroundRoot),
            registryRestore,
            serviceRestore,
            _background);
        _reportDirectory = reportDirectory is null ? null : Path.GetFullPath(reportDirectory);

        static string? recoveryStateRoot(string? bgRoot) =>
            bgRoot is null ? null : Path.Combine(Path.GetFullPath(bgRoot), "recovery-state");
    }

    public event Action<AgentRuleLoadResult>? AgentRulesReloaded;

    public UndoLogService UndoLog => _undoLog;

    public HistoryStore History => _history;

    public QuarantineRestorer Restorer => _restorer;

    public QuarantineManager Quarantine => _quarantineManager;

    public DelayedFileDeleter DelayedDeleter => _delayedDeleter;

    public ForceRemovalPlanner ForceRemoval => _forceRemoval;

    public InstallMonitor Monitor => _installMonitor;

    public PolicyWhitelist Policy => _policy;

    public AgentRuleLoader Loader => _agentLoader;

    public PolicyAuditLog Audit => _audit;

    public BackgroundGovernanceService Background => _background;

    public UninstallRulePackService RulePacks => _rulePacks;

    public RecoveryCenterService Recovery => _recovery;

    public SelfUpdateService SelfUpdate => _selfUpdate;

    public StartupItemManager Startup => _startupManager;

    public SoftwareRelocator Relocator => _relocator;

    public void ReloadPolicy() => _policy.Reload(_policyPath);

    public void SavePolicy(string operation, string detail)
    {
        _policy.Save(_policyPath);
        _audit.RecordChange(operation, detail);
    }

    public void UpdatePolicy(Func<PolicyDocument, PolicyDocument> updater, string operation, string detail)
    {
        _policy.Update(updater);
        _policy.Save(_policyPath);
        _audit.RecordChange(operation, detail);
    }

    public void ResetPolicy()
    {
        _policy.ResetToDefault();
        _policy.Save(_policyPath);
        _audit.RecordChange("恢复默认策略", "恢复默认保护目录与开关；隔离区与恢复历史保持不变");
    }

    public void ExportPolicy(string destinationPath)
    {
        _policy.Save(destinationPath);
    }

    public HealthInspectionService CreateHealthInspection() => new(
        _healthSnapshotRoot,
        orphanProvider: _ =>
        {
            var names = LoadSoftware(includeStore: true, includeHidden: false).Select(s => s.DisplayName).ToList();
            return ScanOrphans(names);
        },
        leftoverProvider: _ => RunHealthCheck(includeAgent: true).RecommendedItems,
        startupProvider: ct => new StartupItemInventory().Scan(ct),
        softwareCountProvider: _ =>
        {
            try
            {
                return LoadSoftware(includeStore: true, includeHidden: false).Count;
            }
            catch
            {
                return 0;
            }
        },
        policy: _policy);

    [SupportedOSPlatform("windows")]
    public IReadOnlyList<SoftwareEntry> LoadSoftware(bool includeStore = true, bool includeHidden = false, bool includePortable = false, CancellationToken ct = default)
    {
        var inventory = new CompositeSoftwareInventory();
        var items = inventory.Scan(includeStore, includeHidden, ct).ToList();

        if (includePortable)
        {
            try
            {
                var portable = new PortableSoftwareInventory();
                items.AddRange(portable.Scan(items.Select(i => i.DisplayName), max: 30, cancellationToken: ct));
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // portable is heuristic
            }
        }

        return items;
    }

    [SupportedOSPlatform("windows")]
    public IReadOnlyList<SoftwareEntry> LoadPortableSoftware(IEnumerable<string> knownNames, CancellationToken ct = default)
    {
        try
        {
            return new PortableSoftwareInventory().Scan(knownNames, max: 30, cancellationToken: ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return [];
        }
    }

    [SupportedOSPlatform("windows")]
    public IReadOnlyList<StartupItem> LoadStartupItems(CancellationToken ct = default) => new StartupItemInventory().Scan(ct);

    [SupportedOSPlatform("windows")]
    public IReadOnlyList<StartupItem> StartupFor(SoftwareEntry entry)
    {
        // Use only the product display name; publisher hints match unrelated products from the same vendor.
        return new StartupItemInventory().ForSoftware([entry.DisplayName]);
    }

    [SupportedOSPlatform("windows")]
    public UninstallImpact BuildUninstallImpact(SoftwareEntry entry)
    {
        var nameHints = new[] { entry.DisplayName };
        var advanced = new AdvancedLeftoverScanner();
        return new UninstallImpact(
            Software: entry,
            Processes: FindRelatedProcesses(entry),
            StartupItems: StartupFor(entry),
            Services: advanced.ScanServices(nameHints),
            ScheduledTasks: advanced.ScanScheduledTasks(nameHints),
            BrowserExtensions: BrowserExtensionsFor(entry.DisplayName));
    }

    [SupportedOSPlatform("windows")]
    public IReadOnlyList<StartupItem> ListStartupItems(CancellationToken ct = default)
    {
        var disabled = _startupManager.ListDisabled();
        return new StartupItemInventory().Scan(ct)
            .Where(s => !disabled.Any(d => string.Equals(d.RegistryPath, s.RegistryPath, StringComparison.OrdinalIgnoreCase)))
            .ToList();
    }

    [SupportedOSPlatform("windows")]
    public IReadOnlyList<DisabledStartupItem> ListDisabledStartupItems() => _startupManager.ListDisabled();

    [SupportedOSPlatform("windows")]
    public StartupOperationResult DisableStartupItem(StartupItem item, string? jobId = null)
    {
        jobId ??= "startup-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss") + "-" + Guid.NewGuid().ToString("N")[..4];
        _undoLog.BeginJob(jobId, "Startup", item.Name);
        var result = _startupManager.Disable(item, jobId);
        _undoLog.Append(jobId, new UndoLogEntry(
            "DisableStartup",
            item.RegistryPath,
            RiskLevel.Medium,
            result.Success ? "Disabled" : "Fail",
            null,
            result.Message,
            DateTime.UtcNow));
        return result;
    }

    [SupportedOSPlatform("windows")]
    public StartupOperationResult RestoreStartupItem(string id) => _startupManager.Restore(id);

    /// <summary>List processes that would be closed (issue 006) — never auto-kill.</summary>
    public IReadOnlyList<RelatedProcess> FindRelatedProcesses(SoftwareEntry entry)
    {
        var executor = new UninstallExecutor();
        return executor.FindRelatedProcesses([entry.DisplayName], entry.InstallLocation);
    }

    public UninstallResult Uninstall(SoftwareEntry entry, bool silent = true, bool elevate = true, IEnumerable<RelatedProcess>? processesToClose = null)
    {
        var start = DateTime.UtcNow;
        if (entry.IsSystem)
        {
            return new UninstallResult(false, -1, UninstallKind.Unknown, "E_PROTECTED", silent, DateTime.UtcNow - start);
        }

        if (!_policy.IsSoftwareAllowed(entry.DisplayName))
        {
            return new UninstallResult(false, -1, UninstallKind.Unknown, "E_POLICY_DENIED", silent, DateTime.UtcNow - start);
        }

        var command = UninstallCommandParser.FromSoftwareEntry(entry);
        if (command is null)
        {
            return new UninstallResult(false, -1, UninstallKind.Unknown, "E_NO_UNINSTALL", silent, DateTime.UtcNow - start);
        }

        var executor = new UninstallExecutor();

        // Issue 006: only terminate processes the user explicitly approved
        if (processesToClose is not null)
        {
            executor.TerminateProcesses(processesToClose);
        }

        return executor.ExecuteAsync(command, silent, elevate).GetAwaiter().GetResult();
    }

    /// <summary>Async uninstall entry point that does not block the UI thread.</summary>
    public async Task<UninstallResult> UninstallAsync(
        SoftwareEntry entry,
        bool silent = true,
        bool elevate = true,
        IEnumerable<RelatedProcess>? processesToClose = null,
        CancellationToken ct = default)
    {
        var start = DateTime.UtcNow;
        if (entry.IsSystem)
        {
            return new UninstallResult(false, -1, UninstallKind.Unknown, "E_PROTECTED", silent, DateTime.UtcNow - start);
        }

        if (!_policy.IsSoftwareAllowed(entry.DisplayName))
        {
            return new UninstallResult(false, -1, UninstallKind.Unknown, "E_POLICY_DENIED", silent, DateTime.UtcNow - start);
        }

        var command = UninstallCommandParser.FromSoftwareEntry(entry);
        if (command is null)
        {
            return new UninstallResult(false, -1, UninstallKind.Unknown, "E_NO_UNINSTALL", silent, DateTime.UtcNow - start);
        }

        var executor = new UninstallExecutor();
        if (processesToClose is not null)
        {
            executor.TerminateProcesses(processesToClose);
        }

        return await executor.ExecuteAsync(command, silent, elevate, ct).ConfigureAwait(false);
    }

    public Task<BatchUninstallSummary> BatchUninstallAsync(IReadOnlyList<SoftwareEntry> targets, bool silent = true, CancellationToken ct = default)
    {
        if (!_policy.Document.AllowBatchUninstall)
        {
            _audit.RecordBlocked("BatchUninstall", $"{targets.Count} 个软件", "策略已关闭批量卸载");
            var results = targets
                .Select(t => new BatchUninstallResult(t.DisplayName, false, "E_POLICY_BATCH", "Batch uninstall is disabled by policy"))
                .ToList();
            return Task.FromResult(new BatchUninstallSummary(0, 0, results.Count, results));
        }

        return _batchUninstall.RunAsync(targets, silent, ct);
    }

    /// <summary>
    /// Full trusted-uninstall loop: capture a bounded before snapshot, run the uninstaller,
    /// capture an after snapshot, then merge snapshot evidence with name-based leftover scans.
    /// Snapshot failure never blocks the uninstall itself.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public async Task<UninstallWithSnapshotResult> UninstallWithSnapshotAsync(
        SoftwareEntry entry,
        bool silent = false,
        bool elevate = true,
        IEnumerable<RelatedProcess>? processesToClose = null,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        IReadOnlyList<string> roots;
        try
        {
            roots = UninstallSnapshotTracker.PlanRoots(entry);
        }
        catch
        {
            roots = [];
        }

        InstallSnapshot? before = null;
        var snapshotRootsCaptured = roots.Count > 0;
        if (snapshotRootsCaptured)
        {
            try
            {
                progress?.Report("正在记录卸载前快照…");
                before = await Task.Run(() => _snapshotTracker.Capture("uninstall-before", roots, ct), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return new UninstallWithSnapshotResult(
                    new UninstallResult(false, -1, UninstallKind.Unknown, "E_CANCELLED", silent, TimeSpan.Zero),
                    [], UninstallResidualEvidence.None("已取消：未执行卸载"));
            }
            catch (Exception ex)
            {
                before = null;
                progress?.Report("卸载前快照失败，继续卸载：" + ex.Message);
            }
        }

        progress?.Report("正在运行卸载程序…");
        var result = await UninstallAsync(entry, silent, elevate, processesToClose, ct).ConfigureAwait(false);
        if (!result.Success)
        {
            return new UninstallWithSnapshotResult(result, [], UninstallResidualEvidence.None("卸载未成功，未执行残留扫描"));
        }

        progress?.Report("正在扫描残留并对比卸载后快照…");
        var scanned = await Task.Run(() => ScanLeftovers(entry), ct).ConfigureAwait(false);

        UninstallResidualEvidence evidence;
        if (before is not null && roots.Count > 0)
        {
            try
            {
                var after = await Task.Run(() => _snapshotTracker.Capture("uninstall-after", roots, ct), ct).ConfigureAwait(false);
                evidence = _snapshotTracker.Analyze(entry, before, after, ct);
            }
            catch (Exception ex)
            {
                evidence = UninstallResidualEvidence.None("卸载后快照失败：" + ex.Message);
            }
        }
        else
        {
            evidence = UninstallResidualEvidence.None("未找到可快照的安装目录或数据目录，仅使用名称扫描");
        }

        var merged = UninstallSnapshotTracker.MergeWithScan(scanned, evidence.Leftovers);
        progress?.Report(evidence.Summary);
        return new UninstallWithSnapshotResult(result, merged, evidence);
    }

    public IReadOnlyList<LeftoverItem> ScanLeftovers(SoftwareEntry entry)
    {
        var pathPolicy = new PathSafetyPolicy();
        var ruleResult = _rulePacks.ScanForSoftware(entry, pathPolicy, _policy);
        if (ruleResult.Matched)
        {
            foreach (var skippedPath in ruleResult.ProtectedSkipped)
            {
                _audit.RecordBlocked("RulePackScan", skippedPath, "受保护路径策略覆盖规则包");
            }

            return ruleResult.Items;
        }

        var fsScanner = new LeftoverScanner();
        var advanced = new AdvancedLeftoverScanner();
        var regScanner = new RegistryLeftoverScanner();
        var comScanner = new ComFirewallEnvScanner();

        // Only the product display name is used as a hint; publisher names are too broad and match unrelated products.
        var distinct = string.IsNullOrWhiteSpace(entry.DisplayName)
            ? []
            : new List<string> { entry.DisplayName.Trim() };

        var items = new List<LeftoverItem>();
        items.AddRange(fsScanner.ScanDirectories(DefaultScanRoots(), distinct));
        items.AddRange(advanced.ScanAllAdvanced(distinct));
        items.AddRange(regScanner.Scan(distinct, maxItems: 80));
        items.AddRange(comScanner.ScanAll(distinct));
        return items;
    }

    public IReadOnlyList<LeftoverItem> ScanProjectAgentResiduals(string workspaceRoot) =>
        _projectAgentScanner.Scan(workspaceRoot);

    [SupportedOSPlatform("windows")]
    public CleanupSummary Clean(IReadOnlyList<LeftoverItem> items, string jobId, string? targetName = null)
    {
        var quarantine = new QuarantineService(_quarantineManager.Root);
        var policy = new PathSafetyPolicy();
        var reportItems = new List<CleanupReportItem>();
        int quarantined = 0, skipped = 0, failed = 0;

        _undoLog.BeginJob(jobId, "Cleanup", targetName);

        foreach (var item in items)
        {
            if (item.Risk == RiskLevel.Protected
                || !policy.IsDeletionAllowed(item.PathOrKey)
                || _policy.IsPathBlocked(item.PathOrKey))
            {
                skipped++;
                var blockReason = _policy.IsPathBlocked(item.PathOrKey)
                    ? "Blocked by user policy"
                    : "Protected or blocked by safety policy";
                _audit.RecordBlocked("Cleanup", item.PathOrKey, blockReason);
                reportItems.Add(ToReportItem(item, "Skipped", blockReason));
                _undoLog.Append(jobId, ToUndo(item, "Skip", null, blockReason));
                continue;
            }

            try
            {
                switch (item.Kind)
                {
                    case LeftoverKind.Folder when Directory.Exists(item.PathOrKey):
                    {
                        var result = quarantine.QuarantineFolder(item.PathOrKey, jobId, item.MatchReason);
                        if (result.Success)
                        {
                            quarantined++;
                            reportItems.Add(ToReportItem(item, "Quarantined", result.Record?.QuarantinePath));
                            _undoLog.Append(jobId, ToUndo(item, "QuarantineFolder", result.Record?.QuarantinePath, "Moved to quarantine"));
                        }
                        else
                        {
                            failed++;
                            reportItems.Add(ToReportItem(item, "Failed", result.ErrorMessage));
                            _undoLog.Append(jobId, ToUndo(item, "Fail", null, result.ErrorMessage));
                        }

                        break;
                    }

                    case LeftoverKind.File when File.Exists(item.PathOrKey):
                    {
                        try
                        {
                            var result = quarantine.QuarantineFile(item.PathOrKey, jobId, item.MatchReason);
                            if (result.Success)
                            {
                                quarantined++;
                                reportItems.Add(ToReportItem(item, "Quarantined", result.Record?.QuarantinePath));
                                _undoLog.Append(jobId, ToUndo(item, "QuarantineFile", result.Record?.QuarantinePath, "Moved to quarantine"));
                            }
                            else if (_delayedDeleter.ScheduleDelete(item.PathOrKey, false, jobId))
                            {
                                quarantined++;
                                reportItems.Add(ToReportItem(item, "DelayedDelete", "Scheduled on reboot (file in use)"));
                                _undoLog.Append(jobId, ToUndo(item, "DelayedDelete", null, "PendingFileRenameOperations"));
                            }
                            else
                            {
                                failed++;
                                reportItems.Add(ToReportItem(item, "Failed", result.ErrorMessage));
                                _undoLog.Append(jobId, ToUndo(item, "Fail", null, result.ErrorMessage));
                            }
                        }
                        catch (IOException ex)
                        {
                            if (_delayedDeleter.ScheduleDelete(item.PathOrKey, false, jobId))
                            {
                                quarantined++;
                                reportItems.Add(ToReportItem(item, "DelayedDelete", ex.Message));
                                _undoLog.Append(jobId, ToUndo(item, "DelayedDelete", null, "PendingFileRenameOperations"));
                            }
                            else
                            {
                                failed++;
                                reportItems.Add(ToReportItem(item, "Failed", ex.Message));
                            }
                        }

                        break;
                    }

                    case LeftoverKind.Shortcut when File.Exists(item.PathOrKey):
                    {
                        var result = quarantine.QuarantineFile(item.PathOrKey, jobId, item.MatchReason);
                        if (result.Success)
                        {
                            quarantined++;
                            reportItems.Add(ToReportItem(item, "Quarantined", result.Record?.QuarantinePath));
                            _undoLog.Append(jobId, ToUndo(item, "QuarantineShortcut", result.Record?.QuarantinePath, null));
                        }
                        else
                        {
                            failed++;
                            reportItems.Add(ToReportItem(item, "Failed", result.ErrorMessage));
                        }

                        break;
                    }

                    case LeftoverKind.Task when File.Exists(item.PathOrKey):
                    {
                        var result = quarantine.QuarantineFile(item.PathOrKey, jobId, item.MatchReason);
                        if (result.Success)
                        {
                            quarantined++;
                            reportItems.Add(ToReportItem(item, "Quarantined", result.Record?.QuarantinePath));
                            _undoLog.Append(jobId, ToUndo(item, "QuarantineTask", result.Record?.QuarantinePath, null));
                        }
                        else
                        {
                            failed++;
                            reportItems.Add(ToReportItem(item, "Failed", result.ErrorMessage));
                            _undoLog.Append(jobId, ToUndo(item, "Fail", null, result.ErrorMessage));
                        }

                        break;
                    }

                    case LeftoverKind.Registry:
                    {
                        if (!_policy.Document.AllowRegistryDelete)
                        {
                            skipped++;
                            _audit.RecordBlocked("Cleanup-Registry", item.PathOrKey, "策略已关闭注册表删除");
                            reportItems.Add(ToReportItem(item, "Skipped", "Policy disables registry delete"));
                            _undoLog.Append(jobId, ToUndo(item, "Skip", null, "Policy"));
                            break;
                        }

                        string? backup = null;
                        if (item.PathOrKey.StartsWith("HK", StringComparison.OrdinalIgnoreCase))
                        {
                            backup = _undoLog.BackupRegistryKey(item.PathOrKey, jobId);
                        }

                        if (string.IsNullOrWhiteSpace(backup))
                        {
                            skipped++;
                            reportItems.Add(ToReportItem(item, "Skipped", "Registry backup failed; not deleted"));
                            _undoLog.Append(jobId, ToUndo(item, "Skip", null, "Backup failed"));
                            break;
                        }

                        var response = DeleteRegistryItem(item).GetAwaiter().GetResult();
                        if (response.Ok)
                        {
                            quarantined++;
                            reportItems.Add(ToReportItem(item, "Deleted", response.Message));
                            _undoLog.Append(jobId, ToUndo(item, "DeleteRegistry", backup, response.Message));
                        }
                        else if (response.Code is "E_KEY_PROTECTED" or "E_NOT_FOUND")
                        {
                            skipped++;
                            reportItems.Add(ToReportItem(item, "Skipped", $"{response.Code}: {response.Message}"));
                            _undoLog.Append(jobId, ToUndo(item, "Skip", backup, response.Message));
                        }
                        else
                        {
                            failed++;
                            reportItems.Add(ToReportItem(item, "Failed", $"{response.Code}: {response.Message}"));
                            _undoLog.Append(jobId, ToUndo(item, "Fail", backup, response.Message));
                        }

                        break;
                    }

                    case LeftoverKind.Service:
                    {
                        // Stop + disable without deleting the service binary blindly
                        var svc = new ServiceCleanup();
                        var stop = svc.Stop(item.PathOrKey);
                        int? originalStart = null;
                        var disable = stop.Ok ? svc.Disable(item.PathOrKey, out originalStart) : stop;
                        if (disable.Ok)
                        {
                            quarantined++;
                            reportItems.Add(ToReportItem(item, "ServiceDisabled", disable.Message));
                            if (originalStart is int startValue)
                            {
                                _undoLog.WriteServiceBackup(jobId, item.PathOrKey, startValue);
                            }

                            _undoLog.Append(jobId, ToUndo(item, "ServiceDisable", originalStart?.ToString(), disable.Message));
                        }
                        else
                        {
                            skipped++;
                            reportItems.Add(ToReportItem(item, "Skipped", $"{disable.Code}: {disable.Message}"));
                            _undoLog.Append(jobId, ToUndo(item, "Skip", null, disable.Message));
                        }

                        break;
                    }

                    case LeftoverKind.Com:
                    {
                        if (!_policy.Document.AllowRegistryDelete)
                        {
                            skipped++;
                            _audit.RecordBlocked("Cleanup-Registry", item.PathOrKey, "策略已关闭注册表删除");
                            reportItems.Add(ToReportItem(item, "Skipped", "Policy disables registry delete"));
                            _undoLog.Append(jobId, ToUndo(item, "Skip", null, "Policy"));
                            break;
                        }

                        var backup = _undoLog.BackupRegistryKey(item.PathOrKey, jobId);
                        if (string.IsNullOrWhiteSpace(backup))
                        {
                            skipped++;
                            reportItems.Add(ToReportItem(item, "Skipped", "Registry backup failed; not deleted"));
                            _undoLog.Append(jobId, ToUndo(item, "Skip", null, "Backup failed"));
                            break;
                        }

                        var response = DeleteRegistryItem(item).GetAwaiter().GetResult();
                        if (response.Ok)
                        {
                            quarantined++;
                            reportItems.Add(ToReportItem(item, "Deleted", response.Message));
                            _undoLog.Append(jobId, ToUndo(item, "DeleteCom", backup, response.Message));
                        }
                        else if (response.Code is "E_KEY_PROTECTED" or "E_NOT_FOUND")
                        {
                            skipped++;
                            reportItems.Add(ToReportItem(item, "Skipped", $"{response.Code}: {response.Message}"));
                            _undoLog.Append(jobId, ToUndo(item, "Skip", backup, response.Message));
                        }
                        else
                        {
                            failed++;
                            reportItems.Add(ToReportItem(item, "Failed", $"{response.Code}: {response.Message}"));
                            _undoLog.Append(jobId, ToUndo(item, "Fail", backup, response.Message));
                        }

                        break;
                    }

                    default:
                        skipped++;
                        reportItems.Add(ToReportItem(item, "Skipped", "Unsupported kind or missing target"));
                        break;
                }
            }
            catch (Exception ex)
            {
                failed++;
                reportItems.Add(ToReportItem(item, "Failed", ex.Message));
                _undoLog.Append(jobId, ToUndo(item, "Fail", null, ex.Message));
            }
        }

        var report = new CleanupReport(
            JobId: jobId,
            UtcTimestamp: DateTime.UtcNow,
            Mode: "Cleanup",
            TargetName: targetName,
            QuarantineRoot: quarantine.Root,
            Succeeded: quarantined,
            Skipped: skipped,
            Failed: failed,
            Items: reportItems);

        var jsonPath = _reportExporter.ExportJson(report, ReportDirectory());
        var htmlPath = _reportExporter.ExportHtml(report, ReportDirectory());

        try
        {
            _history.InsertJob(jobId, "Cleanup", targetName, quarantined, skipped, failed, htmlPath);
            foreach (var ri in reportItems)
            {
                _history.InsertItem(jobId, ri.Kind, ri.PathOrKey, ri.Risk.ToString(), ri.Outcome, ri.Message);
            }
        }
        catch
        {
            // history is best-effort
        }

        return new CleanupSummary(quarantined, skipped, failed, quarantine.Root, jsonPath, htmlPath);
    }

    [SupportedOSPlatform("windows")]
    public IReadOnlyList<OrphanCandidate> ScanOrphans(IEnumerable<string>? installedNames = null)
    {
        var scanner = new OrphanScanner();
        var names = (installedNames ?? LoadSoftware().Select(s => s.DisplayName)).ToList();
        var roots = DefaultScanRoots()
            .Where(r => !r.Contains("Program Files", StringComparison.OrdinalIgnoreCase))
            .ToList();

        return scanner.FindRegistryOrphans().Concat(scanner.FindFolderOrphans(names, roots)).ToList();
    }

    public AgentRuleLoadResult LoadAgentRules(string? path = null)
    {
        var resolved = ResolveAgentRulesPath(path);
        if (resolved is null)
        {
            return AgentRuleLoadResult.Fail("E_RULE_NOT_FOUND", "agent-rules.json not found");
        }

        if (_ruleWatcher is null || !string.Equals(_ruleWatcherPath, resolved, StringComparison.OrdinalIgnoreCase))
        {
            _ruleWatcher?.Dispose();
            _ruleWatcherPath = resolved;
            _ruleWatcher = new RulePackWatcher(resolved);
            _ruleWatcher.Reloaded += result => AgentRulesReloaded?.Invoke(result);
        }

        return _agentLoader.LoadFile(resolved);
    }

    public string? ResolveAgentRulesPath(string? path = null)
    {
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(path))
        {
            candidates.Add(path);
        }

        // Install/package layout first (issue 001): {app}\rules\agent-rules.json
        candidates.Add(Path.Combine(AppContext.BaseDirectory, "rules", "agent-rules.json"));
        candidates.Add(Path.Combine(AppContext.BaseDirectory, "docs", "api", "agent-rules.json"));
        candidates.Add(Path.Combine(AppContext.BaseDirectory, "agent-rules.json"));
        candidates.Add(Path.Combine(AppContext.BaseDirectory, "docs", "api", "agent-rules.sample.json"));
        candidates.Add(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "docs", "api", "agent-rules.json")));

        return candidates.FirstOrDefault(File.Exists);
    }

    public QuarantineRestoreSummary RestoreJob(string jobId) => _restorer.RestoreJob(jobId);

    public ForceRemovalPlan PlanForceRemoval(string nameOrPath) => _forceRemoval.Build(nameOrPath, []);

    public ForceRemovalExecutionResult ExecuteForceRemoval(ForceRemovalPlan plan, string jobId, IEnumerable<string>? selectedPaths = null)
    {
        if (!_policy.Document.AllowForceRemoval)
        {
            _audit.RecordBlocked("ForceRemoval", plan.Query, "策略已关闭强制卸载");
            var blockedDetails = plan.Targets
                .Select(t => new ForceRemovalItemResult(t, "Skipped", "策略已关闭强制卸载"))
                .ToList();
            return new ForceRemovalExecutionResult(0, plan.Targets.Count, 0, blockedDetails);
        }

        var allowed = selectedPaths?.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var policySkippedTargets = plan.Targets
            .Where(t => _policy.IsPathBlocked(t.Path) && (allowed is null || allowed.Contains(t.Path)))
            .ToList();
        foreach (var blocked in policySkippedTargets)
        {
            _audit.RecordBlocked("ForceRemoval", blocked.Path, "位于自定义保护目录，已跳过");
        }

        var filteredPlan = plan with
        {
            Targets = plan.Targets.Where(t => !_policy.IsPathBlocked(t.Path)).ToList(),
        };
        var result = _forceExecutor.Execute(filteredPlan, jobId, includeRegistry: false, allowedPaths: allowed);

        // Handle registry / uninstall entries through elevated helper (with backup).
        int regRemoved = 0, regSkipped = policySkippedTargets.Count, regFailed = 0;
        var details = result.Details.ToList();
        details.AddRange(policySkippedTargets.Select(t => new ForceRemovalItemResult(t, "Skipped", "位于自定义保护目录，已跳过")));

        foreach (var target in filteredPlan.Targets)
        {
            if (target.Kind is not (ForceRemovalKind.RegistryKey or ForceRemovalKind.UninstallEntry))
            {
                continue;
            }

            if (allowed is not null && !allowed.Contains(target.Path))
            {
                continue;
            }

            if (_policy.IsPathBlocked(target.Path))
            {
                regSkipped++;
                continue;
            }

            try
            {
                string? backup = _undoLog.BackupRegistryKey(target.Path, jobId);
                var response = DeleteRegistryItem(new LeftoverItem(
                    Id: "force:" + target.Path,
                    Kind: LeftoverKind.Registry,
                    PathOrKey: target.Path,
                    MatchReason: "ForceRemoval:" + target.Hint,
                    Confidence: 80,
                    Risk: RiskLevel.High,
                    DefaultSelected: false,
                    Recoverable: Recoverability.None)).GetAwaiter().GetResult();

                if (response.Ok)
                {
                    regRemoved++;
                    details.Add(new ForceRemovalItemResult(target, "Deleted", response.Message));
                    _undoLog.Append(jobId, ToUndoPath(target.Path, "DeleteRegistry", backup, response.Message));
                }
                else
                {
                    regSkipped++;
                    details.Add(new ForceRemovalItemResult(target, "Skipped", response.Message));
                }
            }
            catch (Exception ex)
            {
                regFailed++;
                details.Add(new ForceRemovalItemResult(target, "Failed", ex.Message));
            }
        }

        return new ForceRemovalExecutionResult(
            result.Removed + regRemoved,
            result.Skipped + regSkipped,
            result.Failed + regFailed,
            details);
    }

    public InstallSnapshot CaptureInstallSnapshot(string label) => _installMonitor.Capture(label);

    public InstallDiff DiffInstallSnapshots(InstallSnapshot before, InstallSnapshot after) =>
        _installMonitor.Diff(before, after);

    public InstallSnapshot? MonitorBefore
    {
        get => _monitorBefore;
        set => _monitorBefore = value;
    }

    public IReadOnlyList<BrowserExtension> LoadBrowserExtensions() => _browserExtensions.Scan();

    public IReadOnlyList<BrowserExtension> BrowserExtensionsFor(string name) =>
        _browserExtensions.ForSoftware([name]);

    public RelocationResult RelocateSoftware(string source, string dest) =>
        _relocator.Relocate(source, dest, copyMode: true);

    public RelocationResult RollbackRelocation(string journalPath) => _relocator.Rollback(journalPath);

    public Task<RulePackUpdateResult> UpdateRulesFromUrlAsync(string url, string? sha256 = null, CancellationToken ct = default)
    {
        var dest = ResolveAgentRulesPath() ?? Path.Combine(AppContext.BaseDirectory, "docs", "api", "agent-rules.json");
        return _ruleUpdater.UpdateFromUrlAsync(url, dest, sha256, ct);
    }

    public async Task<RulePackUpdateResult> UpdateRulesFromCdnAsync(CancellationToken ct = default)
    {
        var dest = ResolveAgentRulesPath() ?? Path.Combine(AppContext.BaseDirectory, "docs", "api", "agent-rules.json");
        var current = RulePackCdnClient.ComputeLocalSha256(dest);
        var cdn = new RulePackCdnClient();
        return await cdn.UpdateAsync(dest, current, ct);
    }

    public RulePackUpdateResult UpdateRulesFromFile(string sourcePath, string? sha256 = null) =>
        _ruleUpdater.UpdateFromFile(sourcePath, ResolveAgentRulesPath() ?? Path.Combine(AppContext.BaseDirectory, "docs", "api", "agent-rules.json"), sha256);

    public bool ScheduleDelayedDelete(string path, bool folder = false, string? sourceTask = null) =>
        _delayedDeleter.ScheduleDelete(path, folder, sourceTask);

    public PendingQueueSnapshot ListPendingDeletes() => _delayedDeleter.ListQueue();

    public PendingQueueCancelResult CancelPendingDelete(PendingQueueEntry entry) => _delayedDeleter.CancelEntry(entry);

    public IReadOnlyList<ServiceGovernanceItem> ListGovernanceServices() => _background.ListServices();

    public IReadOnlyList<DisabledServiceRecord> ListDisabledServices() => _background.ListDisabledServices();

    public GovernanceResult DisableGovernanceService(string serviceName)
    {
        var jobId = "svc-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss") + "-" + Guid.NewGuid().ToString("N")[..4];
        _undoLog.BeginJob(jobId, "Service", serviceName);
        var result = _background.DisableService(serviceName, jobId);
        _undoLog.Append(jobId, new UndoLogEntry(
            "DisableService",
            serviceName,
            RiskLevel.High,
            result.Ok ? "Disabled" : "Fail",
            result.Id,
            result.Message,
            DateTime.UtcNow));
        return result;
    }

    public GovernanceResult RestoreGovernanceService(string id) => _background.RestoreService(id);

    public IReadOnlyList<ScheduledTaskGovernanceItem> ListGovernanceTasks() => _background.ListScheduledTasks();

    public IReadOnlyList<DisabledTaskRecord> ListDisabledGovernanceTasks() => _background.ListDisabledTasks();

    public GovernanceResult DisableGovernanceTask(string taskPath)
    {
        var jobId = "task-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss") + "-" + Guid.NewGuid().ToString("N")[..4];
        _undoLog.BeginJob(jobId, "ScheduledTask", taskPath);
        var result = _background.DisableScheduledTask(taskPath, jobId);
        _undoLog.Append(jobId, new UndoLogEntry(
            "DisableScheduledTask",
            taskPath,
            RiskLevel.High,
            result.Ok ? "Disabled" : "Fail",
            result.Id,
            result.Message,
            DateTime.UtcNow));
        return result;
    }

    public GovernanceResult RestoreGovernanceTask(string id) => _background.RestoreScheduledTask(id);

    public IReadOnlyList<ExtensionGovernanceItem> ListGovernanceExtensions() => _background.ListExtensions();

    public ExtensionActionResult DisableExtension(ExtensionGovernanceItem item)
    {
        if (!item.Enabled)
        {
            return ExtensionActionResult.FromOk(item.InstallPath, "Already disabled");
        }

        var jobId = "ext-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss") + "-" + Guid.NewGuid().ToString("N")[..4];
        _undoLog.BeginJob(jobId, "Extension", item.Name);
        var result = new BrowserExtensionRemover().DisableChromium(item.InstallPath);
        _undoLog.Append(jobId, new UndoLogEntry(
            "DisableExtension",
            item.InstallPath,
            RiskLevel.Low,
            result.Ok ? "Disabled" : "Fail",
            null,
            result.Message,
            DateTime.UtcNow));
        return result;
    }

    public ExtensionActionResult EnableExtension(ExtensionGovernanceItem item)
    {
        var jobId = "ext-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss") + "-" + Guid.NewGuid().ToString("N")[..4];
        _undoLog.BeginJob(jobId, "Extension", item.Name);
        var result = new BrowserExtensionRemover().EnableChromium(item.InstallPath);
        _undoLog.Append(jobId, new UndoLogEntry(
            "EnableExtension",
            item.InstallPath,
            RiskLevel.Low,
            result.Ok ? "Enabled" : "Fail",
            null,
            result.Message,
            DateTime.UtcNow));
        return result;
    }

    public ExtensionActionResult RemoveExtension(ExtensionGovernanceItem item)
    {
        var jobId = "ext-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss") + "-" + Guid.NewGuid().ToString("N")[..4];
        var browserExt = new BrowserExtension(item.Browser, item.Profile, item.ExtensionId, item.Name, item.Version, item.InstallPath);
        var result = new BrowserExtensionRemover().Remove(browserExt, _quarantineManager.Root);
        if (!result.Ok)
        {
            _audit.RecordBlocked("RemoveExtension", item.InstallPath, result.Message ?? "移除扩展失败");
        }

        return result;
    }

    public IReadOnlyList<AgentLayerItem> PlanAgentLayers(AgentCleanupRule rule) =>
        _agentPlanner.BuildPlan(rule);

    public AgentBackupResult BackupAgentLayers(IEnumerable<AgentLayerItem> layers, string jobId) =>
        _agentBackup.CreateBackup(layers, jobId);

    /// <summary>
    /// Clean Agent layers. L4/L5 credential/model layers are skipped unless the caller passes
    /// both an explicit confirmation flag and an existing backup archive path.
    /// </summary>
    public AgentCleanupResult CleanAgentLayers(
        IEnumerable<AgentLayerItem> layers,
        string jobId,
        bool allowSensitiveConfirmed = false,
        string? backupPath = null)
    {
        var layerList = layers.ToList();
        var quarantine = new QuarantineService(_quarantineManager.Root);
        int processed = 0, deleted = 0, skipped = 0;
        var errors = new List<string>();
        var reportItems = new List<CleanupReportItem>();
        _undoLog.BeginJob(jobId, "Agent", layerList.FirstOrDefault()?.DisplayName);

        var backupReady = allowSensitiveConfirmed
                          && !string.IsNullOrWhiteSpace(backupPath)
                          && File.Exists(backupPath);

        foreach (var layer in layerList)
        {
            processed++;
            var sensitive = AgentLayerClassifier.IsCredentialOrModel(layer.LayerName);
            if (sensitive && !_policy.Document.AllowAgentSensitive)
            {
                skipped++;
                const string policyReason = "策略已关闭 Agent 敏感层清理（L4/L5）";
                _audit.RecordBlocked("CleanupAgentSensitive", layer.TargetPath, policyReason);
                reportItems.Add(new CleanupReportItem("Agent:" + layer.LayerName, layer.TargetPath, layer.Risk, "Skipped", layer.Notes, policyReason));
                _undoLog.Append(jobId, new UndoLogEntry("Skip", layer.TargetPath, layer.Risk, policyReason, null, layer.Notes, DateTime.UtcNow));
                continue;
            }

            if (sensitive && !backupReady)
            {
                skipped++;
                var reason = allowSensitiveConfirmed
                    ? "L4/L5 require an existing exported backup archive"
                    : "L4/L5 require explicit second confirmation";
                reportItems.Add(new CleanupReportItem("Agent:" + layer.LayerName, layer.TargetPath, layer.Risk, "Skipped", layer.Notes, reason));
                _undoLog.Append(jobId, new UndoLogEntry("Skip", layer.TargetPath, layer.Risk, reason, null, layer.Notes, DateTime.UtcNow));
                continue;
            }

            if (!layer.Expanded)
            {
                skipped++;
                reportItems.Add(new CleanupReportItem("Agent:" + layer.LayerName, layer.TargetPath, layer.Risk, "Skipped", null, "Path not found"));
                continue;
            }

            if (_policy.IsPathBlocked(layer.TargetPath))
            {
                skipped++;
                _audit.RecordBlocked("CleanupAgent", layer.TargetPath, "位于受保护目录或被用户策略阻止");
                reportItems.Add(new CleanupReportItem("Agent:" + layer.LayerName, layer.TargetPath, layer.Risk, "Skipped", null, "Blocked by policy"));
                _undoLog.Append(jobId, new UndoLogEntry("Skip", layer.TargetPath, layer.Risk, "Blocked by policy", null, layer.LayerName, DateTime.UtcNow));
                continue;
            }

            var backupNote = sensitive ? "backup=" + backupPath : null;
            try
            {
                if (File.Exists(layer.TargetPath))
                {
                    var r = quarantine.QuarantineFile(layer.TargetPath, jobId, layer.LayerName);
                    if (r.Success)
                    {
                        deleted++;
                        reportItems.Add(new CleanupReportItem("Agent:" + layer.LayerName, layer.TargetPath, layer.Risk, "Quarantined", backupNote ?? r.Record?.QuarantinePath));
                        _undoLog.Append(jobId, new UndoLogEntry("QuarantineFile", layer.TargetPath, layer.Risk, "Quarantined", r.Record?.QuarantinePath, backupNote, DateTime.UtcNow));
                    }
                    else
                    {
                        skipped++;
                        reportItems.Add(new CleanupReportItem("Agent:" + layer.LayerName, layer.TargetPath, layer.Risk, "Skipped", null, r.ErrorMessage));
                    }
                }
                else if (Directory.Exists(layer.TargetPath)
                         && (layer.LayerName.Contains("Cache", StringComparison.OrdinalIgnoreCase)
                             || layer.LayerName.Equals("L2Session", StringComparison.OrdinalIgnoreCase)
                             || sensitive))
                {
                    var r = quarantine.QuarantineFolder(layer.TargetPath, jobId, layer.LayerName);
                    if (r.Success)
                    {
                        deleted++;
                        reportItems.Add(new CleanupReportItem("Agent:" + layer.LayerName, layer.TargetPath, layer.Risk, "Quarantined", backupNote ?? r.Record?.QuarantinePath));
                        _undoLog.Append(jobId, new UndoLogEntry("QuarantineFolder", layer.TargetPath, layer.Risk, "Quarantined", r.Record?.QuarantinePath, backupNote, DateTime.UtcNow));
                    }
                    else
                    {
                        skipped++;
                        reportItems.Add(new CleanupReportItem("Agent:" + layer.LayerName, layer.TargetPath, layer.Risk, "Skipped", null, r.ErrorMessage));
                    }
                }
                else if (Directory.Exists(layer.TargetPath))
                {
                    skipped++;
                    reportItems.Add(new CleanupReportItem("Agent:" + layer.LayerName, layer.TargetPath, layer.Risk, "Skipped", layer.Notes, "Layer folder kept (not auto-deleted)"));
                }
                else
                {
                    skipped++;
                }
            }
            catch (Exception ex)
            {
                errors.Add($"{layer.LayerName}: {ex.Message}");
                reportItems.Add(new CleanupReportItem("Agent:" + layer.LayerName, layer.TargetPath, layer.Risk, "Failed", null, ex.Message));
            }
        }

        var report = new CleanupReport(
            JobId: jobId,
            UtcTimestamp: DateTime.UtcNow,
            Mode: "Agent",
            TargetName: layerList.FirstOrDefault()?.DisplayName,
            QuarantineRoot: quarantine.Root,
            Succeeded: deleted,
            Skipped: skipped,
            Failed: errors.Count,
            Items: reportItems);

        _reportExporter.ExportJson(report, ReportDirectory());
        _reportExporter.ExportHtml(report, ReportDirectory());

        return new AgentCleanupResult(processed, deleted, skipped, errors) { BackupPath = backupPath };
    }

    /// <summary>Software health check (S3) — aggregates safe leftovers, agent caches, old apps.</summary>
    public HealthCheckResult RunHealthCheck(bool includeAgent = true)
    {
        long agentBytes = 0;
        int agentPaths = 0;
        var recommended = new List<LeftoverItem>();
        var pathPolicy = new PathSafetyPolicy();

        if (includeAgent)
        {
            var rules = LoadAgentRules();
            if (rules.Success && rules.Rules is not null)
            {
                foreach (var rule in rules.Rules)
                {
                    foreach (var layer in PlanAgentLayers(rule))
                    {
                        if (AgentLayerClassifier.IsCredentialOrModel(layer.LayerName))
                        {
                            continue;
                        }

                        if (!layer.Expanded || string.IsNullOrEmpty(layer.TargetPath))
                        {
                            continue;
                        }

                        var protection = pathPolicy.GetProtection(layer.TargetPath);
                        if (protection == PathProtectionLevel.Protected || layer.Risk == RiskLevel.Protected)
                        {
                            continue;
                        }

                        var risk = protection == PathProtectionLevel.Shared && layer.Risk < RiskLevel.High
                            ? RiskLevel.High
                            : layer.Risk;
                        var kind = Directory.Exists(layer.TargetPath) ? LeftoverKind.Folder : LeftoverKind.File;
                        agentPaths++;
                        agentBytes += SafeDirSize(layer.TargetPath);
                        recommended.Add(new LeftoverItem(
                            Id: "health-agent:" + layer.TargetPath,
                            Kind: kind,
                            PathOrKey: layer.TargetPath,
                            MatchReason: layer.DisplayName + " " + layer.LayerName,
                            Confidence: 85,
                            Risk: risk,
                            DefaultSelected: layer.DefaultSelected && pathPolicy.CanDefaultSelect(risk, 85),
                            Recoverable: Recoverability.Quarantine));
                    }
                }
            }
        }

        // Temp user cache folder under LocalAppData\CleanSlate only — conservative
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        foreach (var name in new[] { "Temp", "CrashDumps", "Diagnostics" })
        {
            var dir = Path.Combine(local, name);
            if (!Directory.Exists(dir))
            {
                continue;
            }

            try
            {
                foreach (var sub in Directory.EnumerateDirectories(dir).Take(20))
                {
                    var size = SafeDirSize(sub);
                    if (size < 1_000_000)
                    {
                        continue;
                    }

                    recommended.Add(new LeftoverItem(
                        Id: "health-temp:" + sub,
                        Kind: LeftoverKind.Folder,
                        PathOrKey: sub,
                        MatchReason: "Temporary cache folder",
                        Confidence: 60,
                        Risk: RiskLevel.Medium,
                        DefaultSelected: false,
                        Recoverable: Recoverability.Quarantine));
                }
            }
            catch
            {
                // ignore
            }
        }

        var softwareCount = 0;
        try
        {
            softwareCount = LoadSoftware(true, false).Count;
        }
        catch
        {
            // ignore
        }

        return new HealthCheckResult(
            SoftwareCount: softwareCount,
            AgentCachePaths: agentPaths,
            AgentCacheBytes: agentBytes,
            RecommendedItems: recommended,
            SafeCount: recommended.Count(i => i.DefaultSelected),
            ReviewCount: recommended.Count(i => !i.DefaultSelected));
    }

    private static long SafeDirSize(string path)
    {
        try
        {
            long total = 0;
            foreach (var file in Directory.EnumerateFiles(path, "*", new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                MaxRecursionDepth = 5,
            }))
            {
                total += new FileInfo(file).Length;
                if (total > 20L * 1024 * 1024 * 1024)
                {
                    break;
                }
            }

            return total;
        }
        catch
        {
            return 0;
        }
    }
    public string ExportReport(CleanupReport report)
    {
        var dir = ReportDirectory();
        _reportExporter.ExportJson(report, dir);
        return _reportExporter.ExportHtml(report, dir);
    }

    private async Task<HelperResponse> DeleteRegistryItem(LeftoverItem item)
    {
        var path = item.PathOrKey.Replace('/', '\\').Trim();
        if (!path.StartsWith("HK", StringComparison.OrdinalIgnoreCase))
        {
            return new HelperResponse(false, item.Id, "E_KIND", "Not a registry item", path);
        }

        // Items are registry keys (product keys, CLSIDs, Uninstall entries). Never fall back to
        // deleting a same-named value under the parent key: that reports success while the key remains.
        return await _elevated.DeleteRegistryKeyAsync(RegistryPathGuard.Normalize(path));
    }

    private static UndoLogEntry ToUndo(LeftoverItem item, string action, string? backup, string? message) =>
        new(action, item.PathOrKey, item.Risk, action, backup, message, DateTime.UtcNow);

    private static UndoLogEntry ToUndoPath(string path, string action, string? backup, string? message) =>
        new(action, path, RiskLevel.High, action, backup, message, DateTime.UtcNow);

    private static List<string> DefaultScanRoots()
    {
        var roots = new List<string>();
        foreach (var folder in new[]
                 {
                     Environment.SpecialFolder.LocalApplicationData,
                     Environment.SpecialFolder.ApplicationData,
                     Environment.SpecialFolder.CommonApplicationData,
                     Environment.SpecialFolder.ProgramFiles,
                     Environment.SpecialFolder.ProgramFilesX86,
                 })
        {
            var root = Environment.GetFolderPath(folder);
            if (!string.IsNullOrWhiteSpace(root) && Directory.Exists(root))
            {
                roots.Add(root);
            }
        }

        return roots;
    }

    private string ReportDirectory() =>
        _reportDirectory ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CleanSlate", "reports");

    private static CleanupReportItem ToReportItem(LeftoverItem item, string outcome, string? message) =>
        new(item.Kind.ToString(), item.PathOrKey, item.Risk, outcome, item.MatchReason, message);
}

public sealed record CleanupSummary(
    int Quarantined,
    int Skipped,
    int Failed,
    string QuarantineRoot,
    string? JsonReportPath = null,
    string? HtmlReportPath = null);


public sealed record HealthCheckResult(int SoftwareCount, int AgentCachePaths, long AgentCacheBytes, IReadOnlyList<LeftoverItem> RecommendedItems, int SafeCount, int ReviewCount);

public sealed record UninstallWithSnapshotResult(
    UninstallResult Uninstall,
    IReadOnlyList<LeftoverItem> Leftovers,
    UninstallResidualEvidence Evidence);

public sealed record UninstallImpact(
    SoftwareEntry Software,
    IReadOnlyList<RelatedProcess> Processes,
    IReadOnlyList<StartupItem> StartupItems,
    IReadOnlyList<LeftoverItem> Services,
    IReadOnlyList<LeftoverItem> ScheduledTasks,
    IReadOnlyList<BrowserExtension> BrowserExtensions)
{
    public int TotalReferences =>
        Processes.Count + StartupItems.Count + Services.Count + ScheduledTasks.Count + BrowserExtensions.Count;
}
