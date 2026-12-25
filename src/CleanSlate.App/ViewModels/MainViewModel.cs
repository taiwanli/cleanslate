using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using CleanSlate.AgentRules;
using CleanSlate.App.Services;
using CleanSlate.Core;
using CleanSlate.Inventory;
using CleanSlate.Leftover;
using CleanSlate.Safety;
using CleanSlate.Uninstall;

namespace CleanSlate.App.ViewModels;

public abstract class ObservableObject : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    protected void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        OnPropertyChanged(name);
        return true;
    }
}

public sealed class SoftwareItemViewModel : ObservableObject
{
    private bool _isSelected;
    public required string Id { get; init; }
    public required string DisplayName { get; init; }
    public string? Publisher { get; init; }
    public string? Version { get; init; }
    public string SizeText { get; init; } = "-";
    public string SourceText { get; init; } = "Desktop";
    public string RiskText { get; init; } = "低风险";
    public string RiskLevel { get; init; } = "Low";
    public string? InstallLocation { get; init; }
    public string? UninstallString { get; init; }
    public bool IsSystem { get; init; }
    public SoftwareEntry? Entry { get; init; }
    public object? Icon { get; init; }
    public bool IsSelected { get => _isSelected; set => Set(ref _isSelected, value); }
}

public sealed class ReviewItemViewModel : ObservableObject
{
    private bool _isSelected;
    public required string PathOrKey { get; init; }
    public required string Kind { get; init; }
    public required string MatchReason { get; init; }
    public int Confidence { get; init; }
    public string RiskLevel { get; init; } = "Medium";
    public string RiskText { get; init; } = "建议确认";
    public string RecoverableText { get; init; } = "隔离区";
    public bool DefaultSelected { get; init; }
    public LeftoverItem? Item { get; init; }
    public AgentLayerItem? AgentItem { get; init; }
    public bool IsAgent => AgentItem is not null;
    public bool IsSensitiveAgent { get; init; }
    public string EvidenceText { get; init; } = "名称匹配";
    public string SizeText { get; init; } = "-";
    public bool IsSelected { get => _isSelected; set => Set(ref _isSelected, value); }
}

public sealed class AgentLayerViewModel : ObservableObject
{
    private bool _isSelected;
    public required string AgentId { get; init; }
    public required string DisplayName { get; init; }
    public required string LayerName { get; init; }
    public required string LayerTitle { get; init; }
    public required string RiskText { get; init; }
    public string RiskLevel { get; init; } = "Medium";
    public required string TargetPath { get; init; }
    public string? Notes { get; init; }
    public bool Expanded { get; init; }
    public bool IsSensitive => AgentLayerClassifier.IsCredentialOrModel(LayerName);
    public string StatusText { get; init; } = "Pending";
    public AgentLayerItem? Item { get; init; }
    public bool IsSelected { get => _isSelected; set => Set(ref _isSelected, value); }
}

public sealed class QuarantineItemViewModel
{
    public required QuarantineItemInfo Info { get; init; }
    public string JobId => Info.JobId;
    public string SourcePath => Info.SourcePath;
    public string Reason => Info.Reason;
    public string KindText => Info.Kind == "Folder" ? "文件夹" : "文件";
    public string SizeText => FormatBytes(Info.SizeBytes);
    public string TimeText => Info.UtcTimestamp.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
    public string StatusText => Info.Restorable ? "可恢复" : "内容缺失";
    public string JobLabel => Info.JobId;
    private static string FormatBytes(long bytes) => MainViewModel.FormatSize(bytes);
}

public sealed class StartupItemViewModel
{
    public required StartupItem Item { get; init; }
    public string Name => Item.Name;
    public string Command => Item.Command;
    public string KindText => Item.Kind == StartupKind.Folder ? "启动文件夹" : "注册表 Run";
    public string Location => Item.RegistryPath;
}

public sealed class DisabledStartupItemViewModel
{
    public required DisabledStartupItem Item { get; init; }
    public string Name => Item.Name;
    public string Command => Item.Command;
    public string KindText => Item.Kind == StartupKind.Folder ? "启动文件夹" : "注册表 Run";
    public string DisabledTimeText => Item.UtcDisabled.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
}

public sealed class HistoryTaskViewModel
{
    public required RecoveryTaskView Task { get; init; }
    public string DisplayText => $"[{Task.Status}] {Task.Title} · {Task.TargetName} · {Task.Utc.ToLocalTime():MM-dd HH:mm}";
    public string SummaryText => Task.Summary + " · 来源：" + Task.Source;
}

public sealed class HistoryItemViewModel
{
    public required RecoveryTaskItemView Item { get; init; }
    public string DisplayText => $"[{Item.Status}] {Item.ActionLabel} · {Item.Target}" + (string.IsNullOrWhiteSpace(Item.BlockedReason) ? string.Empty : " · " + Item.BlockedReason);
}

public sealed record UninstallExecutionOutcome(
    bool Success,
    string Message,
    int LeftoverCount,
    string EvidenceSummary);

public sealed class MainViewModel : ObservableObject
{
    private readonly CleanupWorkflowService _workflow = new();
    private readonly AppSettingsService _settings = new();
    private readonly InventoryCacheService _cache = new();
    private readonly UpdateCheckService _updateChecker = new();
    private readonly DiagnosticsService _diagnostics;

    private string _searchText = string.Empty;
    private string _pageTitle = "Software List";
    private string _statusText = "就绪";
    private string _currentPage = "List";
#if DEBUG
    private bool _useDemoData = true;
#else
    private bool _useDemoData = false;
#endif
    private InstallSnapshot? _beforeSnap;
    private InstallSnapshot? _afterSnap;
    private CancellationTokenSource? _scanCts;
    private int _scanGeneration;
    private bool _isSoftwareScanning;
    private string _quarantineTotalText = "0 B";
    private string _quarantineExpiredText = "无过期项";
    private int _quarantineRetentionDays;
    private string _updateSummary = "尚未检查更新";
    private string? _updateUrl;
    private ReleaseCheckResult? _lastRelease;
    private bool _healthInspectionBusy;
    private string _healthInspectionSummary = "尚未巡检";
    private string _healthInspectionCompare = "完成一次巡检后保存本地快照，下次巡检自动对比。";
    private string _historySummaryText = "暂无历史任务";
    private string _historyPreviewText = "选择一个任务查看恢复预览。";
    private string _backgroundSummaryText = "尚未加载后台治理项";
    private string _pendingQueueSummaryText = "尚未加载待重启删除队列";
    private string _policySummaryText = "当前使用默认策略";
    private string _policyAuditSummaryText = "暂无拦截或策略变更记录";
    private string _policyBatchSummary = "拦截对象：批量卸载入口";
    private string _policyRegistrySummary = "拦截对象：注册表与 COM 删除";
    private string _policyAgentSummary = "拦截对象：Agent L4/L5 敏感层";
    private string _policyForceSummary = "拦截对象：强制卸载";
    private CancellationTokenSource? _healthInspectionCts;

    public ObservableCollection<SoftwareItemViewModel> Software { get; } = new();
    public ObservableCollection<ReviewItemViewModel> ReviewItems { get; } = new();
    public ObservableCollection<AgentLayerViewModel> AgentLayers { get; } = new();
    public ObservableCollection<QuarantineItemViewModel> QuarantineItems { get; } = new();
    public ObservableCollection<StartupItemViewModel> StartupItems { get; } = new();
    public ObservableCollection<DisabledStartupItemViewModel> DisabledStartupItems { get; } = new();
    public ObservableCollection<HistoryTaskViewModel> HistoryTasks { get; } = new();
    public ObservableCollection<HistoryItemViewModel> HistoryItems { get; } = new();
    public ObservableCollection<RecoveryPreviewLine> HistoryPreviewLines { get; } = new();
    public ObservableCollection<ServiceGovernanceItem> GovernanceServices { get; } = new();
    public ObservableCollection<DisabledServiceRecord> DisabledServices { get; } = new();
    public ObservableCollection<ScheduledTaskGovernanceItem> GovernanceTasks { get; } = new();
    public ObservableCollection<DisabledTaskRecord> DisabledTasks { get; } = new();
    public ObservableCollection<ExtensionGovernanceItem> GovernanceExtensions { get; } = new();
    public ObservableCollection<PendingQueueEntry> PendingDeletes { get; } = new();
    public ObservableCollection<string> ProtectedDirectories { get; } = new();
    public ObservableCollection<PolicyAuditEntry> PolicyAuditEntries { get; } = new();
    public ObservableCollection<HealthFinding> HealthFindings { get; } = new();

    public CleanupWorkflowService Workflow => _workflow;

    public event EventHandler? SoftwareScanStateChanged;
    public event EventHandler? HealthUpdated;

    public MainViewModel()
    {
        _diagnostics = new DiagnosticsService(_workflow, _settings);
        _quarantineRetentionDays = _settings.Current.QuarantineRetentionDays;
        if (_useDemoData)
        {
            LoadDemoData();
        }
        else
        {
            LoadCachedSoftware();
        }
    }

    public string SearchText
    {
        get => _searchText;
        set { if (Set(ref _searchText, value)) OnPropertyChanged(nameof(FilteredSoftware)); }
    }

    public string PageTitle { get => _pageTitle; set => Set(ref _pageTitle, value); }
    public string StatusText { get => _statusText; set => Set(ref _statusText, value); }
    public string CurrentPage { get => _currentPage; set => Set(ref _currentPage, value); }
    public bool IsSoftwareScanning { get => _isSoftwareScanning; private set => Set(ref _isSoftwareScanning, value); }

    public string UpdateSummary { get => _updateSummary; private set => Set(ref _updateSummary, value); }
    public string? UpdateUrl { get => _updateUrl; private set => Set(ref _updateUrl, value); }
    public string AppVersion => UpdateCheckService.GetCurrentVersion();

    public bool CheckUpdatesOnStartup
    {
        get => _settings.Current.CheckUpdatesOnStartup;
        set
        {
            if (_settings.Current.CheckUpdatesOnStartup == value) return;
            _settings.Update(s => s.CheckUpdatesOnStartup = value);
            OnPropertyChanged();
        }
    }

    public bool UseDemoData
    {
        get => _useDemoData;
        set { if (Set(ref _useDemoData, value)) LoadSoftwareData(); }
    }

    public string HistorySummaryText { get => _historySummaryText; private set => Set(ref _historySummaryText, value); }
    public string HistoryPreviewText { get => _historyPreviewText; private set => Set(ref _historyPreviewText, value); }
    public string BackgroundSummaryText { get => _backgroundSummaryText; private set => Set(ref _backgroundSummaryText, value); }
    public string PendingQueueSummaryText { get => _pendingQueueSummaryText; private set => Set(ref _pendingQueueSummaryText, value); }
    public string PolicySummaryText { get => _policySummaryText; private set => Set(ref _policySummaryText, value); }
    public string PolicyAuditSummaryText { get => _policyAuditSummaryText; private set => Set(ref _policyAuditSummaryText, value); }
    public string PolicyBatchSummary { get => _policyBatchSummary; private set => Set(ref _policyBatchSummary, value); }
    public string PolicyRegistrySummary { get => _policyRegistrySummary; private set => Set(ref _policyRegistrySummary, value); }
    public string PolicyAgentSummary { get => _policyAgentSummary; private set => Set(ref _policyAgentSummary, value); }
    public string PolicyForceSummary { get => _policyForceSummary; private set => Set(ref _policyForceSummary, value); }
    public string HealthInspectionSummary { get => _healthInspectionSummary; private set => Set(ref _healthInspectionSummary, value); }
    public string HealthInspectionCompare { get => _healthInspectionCompare; private set => Set(ref _healthInspectionCompare, value); }
    public bool HealthInspectionBusy { get => _healthInspectionBusy; private set => Set(ref _healthInspectionBusy, value); }

    public bool PolicyAllowBatch
    {
        get => _workflow.Policy.Document.AllowBatchUninstall;
        set
        {
            if (PolicyAllowBatch == value) return;
            _workflow.UpdatePolicy(d => d with { AllowBatchUninstall = value }, "批量卸载开关", value ? "开启" : "关闭");
            RefreshPolicyUi();
        }
    }

    public bool PolicyAllowRegistry
    {
        get => _workflow.Policy.Document.AllowRegistryDelete;
        set
        {
            if (PolicyAllowRegistry == value) return;
            _workflow.UpdatePolicy(d => d with { AllowRegistryDelete = value }, "注册表删除开关", value ? "开启" : "关闭");
            RefreshPolicyUi();
        }
    }

    public bool PolicyAllowAgentSensitive
    {
        get => _workflow.Policy.Document.AllowAgentSensitive;
        set
        {
            if (PolicyAllowAgentSensitive == value) return;
            _workflow.UpdatePolicy(d => d with { AllowAgentSensitive = value }, "Agent 敏感层开关", value ? "开启" : "关闭");
            RefreshPolicyUi();
        }
    }

    public bool PolicyAllowForceRemoval
    {
        get => _workflow.Policy.Document.AllowForceRemoval;
        set
        {
            if (PolicyAllowForceRemoval == value) return;
            _workflow.UpdatePolicy(d => d with { AllowForceRemoval = value }, "强制卸载开关", value ? "开启" : "关闭");
            RefreshPolicyUi();
        }
    }

    public bool CanBatchUninstall => PolicyAllowBatch;
    public bool CanForceRemoval => PolicyAllowForceRemoval;

    public bool CanCleanupSelection =>
        PolicyAllowRegistry || !ReviewItems.Any(r => r.IsSelected && (r.Item?.Kind == LeftoverKind.Registry || r.Item?.Kind == LeftoverKind.Com));

    public IEnumerable<SoftwareItemViewModel> FilteredSoftware =>
        string.IsNullOrWhiteSpace(SearchText)
            ? Software
            : Software.Where(s =>
                s.DisplayName.Contains(SearchText, StringComparison.OrdinalIgnoreCase)
                || (s.Publisher?.Contains(SearchText, StringComparison.OrdinalIgnoreCase) ?? false));

    public void NavigateList() { CurrentPage = "List"; PageTitle = "Software List"; }
    public void NavigateReview() { CurrentPage = "Review"; PageTitle = "Leftover Review"; }
    public void NavigateAgent() { CurrentPage = "Agent"; PageTitle = "Agent Cleanup"; LoadAgentRulesIfEmpty(); }
    public void NavigateSafety() { CurrentPage = "Safety"; PageTitle = "Safety Center"; }

    private void LoadCachedSoftware()
    {
        var cached = _cache.Load();
        if (cached.Count == 0)
        {
            return;
        }

        ReplaceSoftware(cached);
        StatusText = $"已载入上次扫描结果（{Software.Count} 个），正在后台刷新…";
    }

    /// <summary>Staged async scan: registry first, then Store apps, then portable candidates.</summary>
    public async Task LoadSoftwareDataAsync(CancellationToken ct = default)
    {
        if (_useDemoData)
        {
            LoadDemoData();
            return;
        }

        CancelSoftwareScan();
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _scanCts = cts;
        var generation = ++_scanGeneration;
        var token = cts.Token;
        IsSoftwareScanning = true;
        RaiseScanState();
        try
        {
            StatusText = "正在扫描桌面软件…";
            var desktop = await Task.Run(() => _workflow.LoadSoftware(includeStore: false, includeHidden: false, includePortable: false, ct: token), token).ConfigureAwait(true);
            if (generation != _scanGeneration) return;
            ReplaceSoftware(desktop);
            StatusText = $"已找到 {Software.Count} 个桌面软件，正在补充商店应用…";

            var all = await Task.Run(() => _workflow.LoadSoftware(includeStore: true, includeHidden: false, includePortable: false, ct: token), token).ConfigureAwait(true);
            if (generation != _scanGeneration) return;
            ReplaceSoftware(all);
            StatusText = $"已找到 {Software.Count} 个软件，正在查找便携软件…";
            _cache.Save(Software.Select(s => s.Entry).Where(e => e is not null).Select(e => e!).ToList());

            var knownNames = Software.Select(s => s.DisplayName).ToList();
            var portable = await Task.Run(() => _workflow.LoadPortableSoftware(knownNames, token), token).ConfigureAwait(true);
            if (generation != _scanGeneration) return;
            var existingIds = Software.Select(s => s.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in portable.Where(e => !existingIds.Contains(e.Id)))
            {
                Software.Add(ToSoftwareVm(entry));
            }

            _cache.Save(Software.Select(s => s.Entry).Where(e => e is not null).Select(e => e!).ToList());
            OnPropertyChanged(nameof(FilteredSoftware));
            StatusText = $"扫描完成：共 {Software.Count} 个软件（含商店应用与便携软件）";
        }
        catch (OperationCanceledException)
        {
            if (generation == _scanGeneration)
            {
                StatusText = "已取消扫描，保留当前列表";
            }
        }
        catch (Exception ex)
        {
            if (generation == _scanGeneration)
            {
                StatusText = "扫描失败：" + ex.Message;
#if DEBUG
                if (Software.Count == 0) LoadDemoData();
#endif
            }
        }
        finally
        {
            if (generation == _scanGeneration)
            {
                IsSoftwareScanning = false;
                _scanCts = null;
                cts.Dispose();
                RaiseScanState();
            }
        }
    }

    public void CancelSoftwareScan()
    {
        if (_scanCts is null)
        {
            return;
        }

        _scanGeneration++;
        try { _scanCts.Cancel(); } catch { }
        try { _scanCts.Dispose(); } catch { }
        _scanCts = null;
        IsSoftwareScanning = false;
        StatusText = "已取消扫描，保留当前列表";
        RaiseScanState();
    }

    private void RaiseScanState() => SoftwareScanStateChanged?.Invoke(this, EventArgs.Empty);

    /// <summary>Synchronous scan retained for compatibility and tests.</summary>
    public void LoadSoftwareData()
    {
        if (_useDemoData) { LoadDemoData(); return; }
        try
        {
            StatusText = "Scanning installed software...";
            var entries = _workflow.LoadSoftware(includeStore: true, includeHidden: false);
            ReplaceSoftware(entries);
            _cache.Save(entries);
            StatusText = $"Found {Software.Count} applications (including Store)";
        }
        catch (Exception ex)
        {
            StatusText = "Scan failed: " + ex.Message;
#if DEBUG
            if (Software.Count == 0) LoadDemoData();
#endif
        }
    }

    private void ReplaceSoftware(IReadOnlyList<SoftwareEntry> entries)
    {
        var selected = Software.Where(s => s.IsSelected).Select(s => s.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Software.Clear();
        foreach (var entry in entries)
        {
            var vm = ToSoftwareVm(entry);
            vm.IsSelected = selected.Contains(entry.Id);
            Software.Add(vm);
        }
        OnPropertyChanged(nameof(FilteredSoftware));
    }

    private static SoftwareItemViewModel ToSoftwareVm(SoftwareEntry entry) => new()
    {
        Id = entry.Id,
        DisplayName = entry.DisplayName,
        Publisher = entry.Publisher,
        Version = entry.Version,
        SizeText = FormatSize(entry.EstimatedSize),
        SourceText = SourceToText(entry.Source),
        RiskLevel = entry.IsSystem ? "Protected" : "Low",
        RiskText = entry.IsSystem ? "系统保护" : "低风险",
        InstallLocation = entry.InstallLocation,
        UninstallString = entry.UninstallString,
        IsSystem = entry.IsSystem,
        Entry = entry,
        Icon = TryLoadIcon(entry),
    };

    public void LoadDemoData()
    {
        Software.Clear();
        Software.Add(new SoftwareItemViewModel
        {
            Id = "demo-1", DisplayName = "Example Editor 3.2", Publisher = "Example Soft",
            Version = "3.2.1", SizeText = "245 MB", SourceText = "桌面软件",
            RiskLevel = "Low", RiskText = "低风险",
            InstallLocation = @"C:\Program Files\Example Editor",
            UninstallString = @"C:\Program Files\Example Editor\unins000.exe",
        });
        Software.Add(new SoftwareItemViewModel
        {
            Id = "demo-2", DisplayName = "Claude Code", Publisher = "Anthropic",
            Version = "2.1", SizeText = "88 MB", SourceText = "Agent",
            RiskLevel = "Medium", RiskText = "建议确认",
            InstallLocation = @"C:\Users\Administrator\AppData\Local\Programs\claude-code",
            UninstallString = "msiexec /x {AAAAAAAA-BBBB-CCCC-DDDD-EEEEFFFF0000}",
        });
        Software.Add(new SoftwareItemViewModel
        {
            Id = "demo-3", DisplayName = "System Update Component", Publisher = "Microsoft",
            Version = "10.0", SizeText = "32 MB", SourceText = "系统保护",
            RiskLevel = "Protected", RiskText = "系统保护", IsSystem = true,
            InstallLocation = @"C:\Windows\System32", UninstallString = "",
        });
        OnPropertyChanged(nameof(FilteredSoftware));
        StatusText = $"Loaded {Software.Count} software (demo data)";
    }

    public void ScanLeftoversFor(SoftwareItemViewModel item)
    {
        ReviewItems.Clear();
        if (_useDemoData || item.Entry is null) { LoadDemoReview(); StatusText = $"Found {ReviewItems.Count} leftovers (demo)"; return; }
        try
        {
            StatusText = "Scanning leftovers...";
            foreach (var leftover in _workflow.ScanLeftovers(item.Entry))
            {
                ReviewItems.Add(ToReviewVm(leftover));
            }
            StatusText = $"Found {ReviewItems.Count} leftovers";
        }
        catch (Exception ex) { StatusText = "Leftover scan failed: " + ex.Message; }
    }

    public async Task<string> ScanLeftoversForAsync(SoftwareItemViewModel item)
    {
        if (_useDemoData || item.Entry is null)
        {
            ScanLeftoversFor(item);
            return StatusText;
        }

        ReviewItems.Clear();
        StatusText = "正在扫描残留…";
        try
        {
            var leftover = await Task.Run(() => _workflow.ScanLeftovers(item.Entry!)).ConfigureAwait(true);
            ReviewItems.Clear();
            foreach (var entry in leftover)
            {
                ReviewItems.Add(ToReviewVm(entry));
            }
            StatusText = $"Found {ReviewItems.Count} leftovers";
        }
        catch (Exception ex)
        {
            StatusText = "Leftover scan failed: " + ex.Message;
        }

        return StatusText;
    }

    public void ScanOrphans()
    {
        ReviewItems.Clear();
        try
        {
            StatusText = "Scanning history residuals...";
            foreach (var orphan in _workflow.ScanOrphans())
            {
                ReviewItems.Add(ToOrphanReviewVm(orphan));
            }
            StatusText = $"Found {ReviewItems.Count} history residuals";
        }
        catch (Exception ex) { StatusText = "Orphan scan failed: " + ex.Message; }
    }

    public async Task<string> ScanOrphansAsync()
    {
        StatusText = "正在扫描历史孤儿残留…";
        try
        {
            var orphans = await Task.Run(() => _workflow.ScanOrphans()).ConfigureAwait(true);
            ReviewItems.Clear();
            foreach (var orphan in orphans)
            {
                ReviewItems.Add(ToOrphanReviewVm(orphan));
            }
            StatusText = $"Found {ReviewItems.Count} history residuals";
        }
        catch (Exception ex)
        {
            StatusText = "Orphan scan failed: " + ex.Message;
        }

        return StatusText;
    }

    private ReviewItemViewModel ToOrphanReviewVm(OrphanCandidate orphan)
    {
        var kind = orphan.Kind == OrphanKind.BrokenUninstallEntry
            ? LeftoverKind.Registry
            : LeftoverKind.Folder;
        var leftover = new LeftoverItem(
            Id: orphan.Id,
            Kind: kind,
            PathOrKey: orphan.Location,
            MatchReason: orphan.MatchReason,
            Confidence: orphan.Confidence,
            Risk: orphan.Risk,
            DefaultSelected: orphan.DefaultSelected,
            Recoverable: kind == LeftoverKind.Registry ? Recoverability.None : Recoverability.Quarantine);

        return new ReviewItemViewModel
        {
            PathOrKey = orphan.Location,
            Kind = orphan.Kind.ToString(),
            MatchReason = orphan.MatchReason,
            Confidence = orphan.Confidence,
            RiskLevel = orphan.Risk.ToString(),
            RiskText = RiskToText(orphan.Risk.ToString()),
            RecoverableText = orphan.Risk == RiskLevel.Protected ? "Protected" : "隔离区",
            DefaultSelected = orphan.DefaultSelected,
            IsSelected = orphan.DefaultSelected,
            Item = leftover,
            EvidenceText = "历史孤儿扫描",
        };
    }

    public IReadOnlyList<RelatedProcess> ListRelatedProcesses(SoftwareItemViewModel item)
    {
        if (item.Entry is null) return Array.Empty<RelatedProcess>();
        try { return _workflow.FindRelatedProcesses(item.Entry); }
        catch { return Array.Empty<RelatedProcess>(); }
    }

    public async Task<UninstallImpact?> BuildUninstallImpactAsync(SoftwareItemViewModel item)
    {
        if (item.Entry is null || _useDemoData)
        {
            return null;
        }

        try
        {
            return await Task.Run(() => _workflow.BuildUninstallImpact(item.Entry)).ConfigureAwait(true);
        }
        catch
        {
            return new UninstallImpact(item.Entry, [], [], [], [], []);
        }
    }

    public string RunUninstallWithProcessConfirm(SoftwareItemViewModel item, IReadOnlyList<RelatedProcess> toClose) =>
        RunUninstallWithProcessConfirmAsync(item, toClose).GetAwaiter().GetResult();

    public async Task<string> RunUninstallWithProcessConfirmAsync(SoftwareItemViewModel item, IReadOnlyList<RelatedProcess> toClose)
    {
        if (_useDemoData || item.Entry is null) return "Demo: would uninstall " + item.DisplayName;
        if (item.IsSystem) return "System component is protected";
        try
        {
            StatusText = "Uninstalling " + item.DisplayName + "...";
            var result = await _workflow.UninstallAsync(item.Entry, silent: false, elevate: true, processesToClose: toClose).ConfigureAwait(true);
            var msg = result.Success ? "Uninstalled: " + item.DisplayName : "Uninstall failed: " + result.ErrorMessage;
            StatusText = msg;
            return msg;
        }
        catch (Exception ex) { StatusText = "Uninstall error: " + ex.Message; return StatusText; }
    }

    /// <summary>
    /// Uninstall with automatic before/after snapshots, merge leftover evidence, and populate
    /// the review list before returning. UI navigation happens after this call.
    /// </summary>
    public async Task<UninstallExecutionOutcome> UninstallWithSnapshotAsync(
        SoftwareItemViewModel item,
        IReadOnlyList<RelatedProcess> toClose,
        IProgress<string>? progress = null)
    {
        if (_useDemoData || item.Entry is null)
        {
            ReviewItems.Clear();
            LoadDemoReview();
            return new UninstallExecutionOutcome(true, "演示模式：未实际卸载 " + item.DisplayName, ReviewItems.Count, "演示数据，无真实快照");
        }

        if (item.IsSystem)
        {
            return new UninstallExecutionOutcome(false, "系统组件受保护，无法卸载。", 0, string.Empty);
        }

        try
        {
            var result = await _workflow.UninstallWithSnapshotAsync(item.Entry, silent: false, elevate: true, toClose, progress).ConfigureAwait(true);
            if (!result.Uninstall.Success)
            {
                var error = result.Uninstall.ErrorMessage switch
                {
                    "E_UAC_CANCELLED" => "已取消管理员授权，卸载未执行。",
                    "E_NO_UNINSTALL" => "没有可用的卸载命令。",
                    "E_POLICY_DENIED" => "当前策略禁止卸载该软件。",
                    _ => "卸载失败：" + (result.Uninstall.ErrorMessage ?? "未知错误"),
                };
                StatusText = error;
                return new UninstallExecutionOutcome(false, error, 0, result.Evidence.Summary);
            }

            ReviewItems.Clear();
            foreach (var leftover in result.Leftovers)
            {
                ReviewItems.Add(ToReviewVm(leftover));
            }

            var msg = $"已卸载：{item.DisplayName}。发现 {ReviewItems.Count} 项残留。";
            StatusText = $"{msg} {result.Evidence.Summary}";
            return new UninstallExecutionOutcome(true, msg, ReviewItems.Count, result.Evidence.Summary);
        }
        catch (Exception ex)
        {
            var msg = "卸载出错：" + ex.Message;
            StatusText = msg;
            return new UninstallExecutionOutcome(false, msg, 0, "卸载过程异常，未生成快照证据");
        }
    }

    public async Task<string> RunBatchUninstallAsync()
    {
        if (!_workflow.Policy.Document.AllowBatchUninstall)
        {
            StatusText = "策略已禁用批量卸载";
            return StatusText;
        }
        var selected = Software.Where(s => s.IsSelected && s.Entry is not null && !s.IsSystem).Select(s => s.Entry!).ToList();
        if (selected.Count == 0) { StatusText = "No software selected"; return StatusText; }
        if (_useDemoData) { StatusText = $"Demo: batch uninstall {selected.Count}"; return StatusText; }
        try
        {
            StatusText = $"Batch uninstalling {selected.Count}...";
            var summary = await _workflow.BatchUninstallAsync(selected).ConfigureAwait(true);
            StatusText = $"Batch done: ok={summary.Succeeded} fail={summary.Failed} skip={summary.Skipped}";
            await LoadSoftwareDataAsync().ConfigureAwait(true);
            return StatusText;
        }
        catch (Exception ex) { StatusText = "Batch failed: " + ex.Message; return StatusText; }
    }

    public bool HealthBusy { get; private set; }
    public string HealthSoftwareText { get; private set; } = "—";
    public string HealthAgentText { get; private set; } = "—";
    public string HealthSafeText { get; private set; } = "—";
    public string HealthSummary { get; private set; } = "点击「立即体检」检查可清理项";

    public async Task RunHealthCheckAsync()
    {
        if (HealthBusy) return;
        HealthBusy = true;
        HealthSummary = "正在体检…";
        HealthUpdated?.Invoke(this, EventArgs.Empty);
        try
        {
            var result = await Task.Run(() => _workflow.RunHealthCheck(includeAgent: true)).ConfigureAwait(true);
            ApplyHealthResult(result);
        }
        catch (Exception ex)
        {
            HealthSummary = "体检失败：" + ex.Message;
        }
        finally
        {
            HealthBusy = false;
            HealthUpdated?.Invoke(this, EventArgs.Empty);
        }
    }

    public void RunHealthCheck()
    {
        if (HealthBusy) return;
        HealthBusy = true;
        HealthSummary = "正在体检…";
        try
        {
            var result = _workflow.RunHealthCheck(includeAgent: true);
            ApplyHealthResult(result);
        }
        catch (Exception ex)
        {
            HealthSummary = "体检失败：" + ex.Message;
        }
        finally
        {
            HealthBusy = false;
        }
    }

    private void ApplyHealthResult(HealthCheckResult result)
    {
        HealthSoftwareText = result.SoftwareCount + " 个软件";
        HealthAgentText = FormatSize(result.AgentCacheBytes) + " · " + result.AgentCachePaths + " 处";
        HealthSafeText = result.SafeCount + " 项可安全清理";
        HealthSummary = result.ReviewCount > 0
            ? $"发现 {result.SafeCount} 项推荐清理，{result.ReviewCount} 项建议确认"
            : result.SafeCount > 0
                ? $"发现 {result.SafeCount} 项可安全清理"
                : "状态良好，暂无推荐清理项";
        ReviewItems.Clear();
        foreach (var item in result.RecommendedItems)
        {
            ReviewItems.Add(ToReviewVm(item));
        }
    }

    public void OpenHealthReview()
    {
        if (ReviewItems.Count == 0)
        {
            RunHealthCheck();
        }
    }

    public bool HasSelectedSensitiveAgent => ReviewItems.Any(r => r.IsSelected && r.IsSensitiveAgent);

    public IReadOnlyList<ReviewItemViewModel> SelectedAgentReviewItems =>
        ReviewItems.Where(r => r.IsSelected && r.AgentItem is not null).ToList();

    public AgentBackupResult BackupAgentItems(IEnumerable<ReviewItemViewModel> items, string? jobId = null)
    {
        var layers = items.Where(i => i.AgentItem is not null).Select(i => i.AgentItem!).ToList();
        if (layers.Count == 0)
        {
            return AgentBackupResult.Fail("E_EMPTY", "未选中 Agent 项");
        }

        var result = _workflow.BackupAgentLayers(layers, jobId ?? NewJobId("agentbackup"));
        StatusText = result.Summary;
        return result;
    }

    public string RunCleanup(bool allowSensitiveAgent = false, string? backupPath = null)
    {
        var selected = ReviewItems.Where(r => r.IsSelected).ToList();
        if (selected.Count == 0) { StatusText = "未选中清理项"; return StatusText; }

        var selectedSensitive = selected.Where(r => r.IsSensitiveAgent).ToList();
        if (selectedSensitive.Count > 0)
        {
            if (!allowSensitiveAgent)
            {
                StatusText = "凭据/模型层需要二次确认，未执行清理";
                return StatusText;
            }

            if (string.IsNullOrWhiteSpace(backupPath) || !File.Exists(backupPath))
            {
                StatusText = "凭据/模型层缺少已导出的备份文件，未执行清理";
                return StatusText;
            }
        }

        if (_useDemoData) { StatusText = $"Demo: clean {selected.Count} items"; return StatusText; }

        try
        {
            var parts = new List<string>();
            var agentItems = selected.Where(r => r.AgentItem is not null).ToList();
            if (agentItems.Count > 0)
            {
                var agentResult = _workflow.CleanAgentLayers(
                    agentItems.Select(r => r.AgentItem!).ToList(),
                    NewJobId("agent"),
                    allowSensitiveConfirmed: allowSensitiveAgent,
                    backupPath: backupPath);
                parts.Add($"Agent: 删除 {agentResult.Deleted}，跳过 {agentResult.Skipped}，失败 {agentResult.Errors.Count}");
                if (!string.IsNullOrWhiteSpace(agentResult.BackupPath))
                {
                    parts.Add("备份 " + agentResult.BackupPath);
                }
            }

            var generalItems = selected.Where(r => r.AgentItem is null).Select(r => r.Item).Where(i => i is not null).Select(i => i!).ToList();
            if (generalItems.Count > 0)
            {
                var summary = _workflow.Clean(generalItems, NewJobId("job"));
                parts.Add($"清理：隔离 {summary.Quarantined}，跳过 {summary.Skipped}，失败 {summary.Failed}");
            }

            StatusText = string.Join("；", parts);
            return StatusText;
        }
        catch (Exception ex)
        {
            StatusText = "Clean failed: " + ex.Message;
            return StatusText;
        }
    }

    private static string NewJobId(string prefix) =>
        prefix + "-" + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff") + "-" + Guid.NewGuid().ToString("N")[..6];

    public string ExportLastReport()
    {
        if (_useDemoData) return "Demo mode: disable demo to export";
        try
        {
            var report = new CleanupReport(
                "export-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss"), DateTime.UtcNow, "ManualExport", "session", null,
                ReviewItems.Count(r => r.IsSelected), ReviewItems.Count(r => !r.IsSelected), 0,
                ReviewItems.Select(r => new CleanupReportItem(
                    r.Kind, r.PathOrKey, Enum.Parse<RiskLevel>(r.RiskLevel),
                    r.IsSelected ? "Selected" : "Unselected", r.MatchReason)).ToList());
            var path = _workflow.ExportReport(report);
            StatusText = "Report: " + path;
            return StatusText;
        }
        catch (Exception ex) { StatusText = "Export failed: " + ex.Message; return StatusText; }
    }

    public string LoadUndoJobs()
    {
        try
        {
            var jobs = _workflow.UndoLog.ListJobs();
            if (jobs.Count == 0) { StatusText = "没有撤销日志"; return StatusText; }
            var last = jobs[0];
            StatusText = $"撤销日志 {jobs.Count} 条；最近 {last.JobId} / {last.Mode} / {last.Items.Count} 项";
            return StatusText;
        }
        catch (Exception ex) { StatusText = "读取撤销日志失败：" + ex.Message; return StatusText; }
    }

    public string RestoreLatestQuarantine()
    {
        try
        {
            var folders = _workflow.Restorer.ListJobFolders();
            if (folders.Count == 0) { StatusText = "隔离区为空"; return StatusText; }
            var summary = _workflow.RestoreJob(folders[0]);
            StatusText = $"恢复 {folders[0]}：成功 {summary.Restored}，失败 {summary.Failed}";
            return StatusText;
        }
        catch (Exception ex) { StatusText = "恢复失败：" + ex.Message; return StatusText; }
    }

    // ---------- Quarantine management ----------

    public string QuarantineTotalText { get => _quarantineTotalText; private set => Set(ref _quarantineTotalText, value); }
    public string QuarantineExpiredText { get => _quarantineExpiredText; private set => Set(ref _quarantineExpiredText, value); }

    public int QuarantineRetentionDays
    {
        get => _quarantineRetentionDays;
        set
        {
            var normalized = Math.Max(0, value);
            if (!Set(ref _quarantineRetentionDays, normalized)) return;
            _settings.Update(s => s.QuarantineRetentionDays = normalized);
            RefreshQuarantineSummary();
        }
    }

    public void LoadQuarantine()
    {
        try
        {
            QuarantineItems.Clear();
            foreach (var item in _workflow.Quarantine.ListItems())
            {
                QuarantineItems.Add(new QuarantineItemViewModel { Info = item });
            }

            RefreshQuarantineSummary();
        }
        catch (Exception ex)
        {
            StatusText = "读取隔离区失败：" + ex.Message;
        }
    }

    private void RefreshQuarantineSummary()
    {
        var total = QuarantineItems.Sum(i => i.Info.SizeBytes);
        QuarantineTotalText = $"{QuarantineItems.Count} 项 · {FormatSize(total)}";
        var days = QuarantineRetentionDays;
        if (days <= 0)
        {
            QuarantineExpiredText = "保留策略：永久保留";
            return;
        }

        var cutoff = DateTime.UtcNow.AddDays(-days);
        var expired = QuarantineItems.Count(i => i.Info.UtcTimestamp < cutoff);
        QuarantineExpiredText = expired == 0
            ? $"保留 {days} 天 · 当前无过期项"
            : $"保留 {days} 天 · {expired} 项超过保留期";
    }

    public string RestoreQuarantineItem(QuarantineItemViewModel item)
    {
        var result = _workflow.Quarantine.RestoreItem(item.Info);
        LoadQuarantine();
        var text = result.Success ? "已恢复：" + item.SourcePath : $"恢复失败：{item.SourcePath}（{result.Error}）";
        StatusText = text;
        return text;
    }

    public string RestoreQuarantineJob(QuarantineItemViewModel item)
    {
        var summary = _workflow.Quarantine.RestoreJob(item.JobId);
        LoadQuarantine();
        var text = $"恢复任务 {item.JobId}：成功 {summary.Restored}，失败 {summary.Failed}";
        if (summary.Errors.Count > 0)
        {
            text += "；" + string.Join("；", summary.Errors.Take(3));
        }
        StatusText = text;
        return text;
    }

    public string DeleteQuarantineItem(QuarantineItemViewModel item)
    {
        var result = _workflow.Quarantine.DeleteItem(item.Info);
        LoadQuarantine();
        var text = result.Success
            ? $"已永久删除：{item.SourcePath}（释放 {FormatSize(result.BytesFreed)}）"
            : $"删除失败：{result.ErrorMessage ?? result.ErrorCode}";
        StatusText = text;
        return text;
    }

    public string PurgeExpiredQuarantine()
    {
        var result = _workflow.Quarantine.PurgeExpired(QuarantineRetentionDays);
        LoadQuarantine();
        var text = result.DeletedCount == 0 && result.FailedCount == 0
            ? "没有需要清理的过期隔离项"
            : $"已清理过期项 {result.DeletedCount} 个，释放 {FormatSize(result.BytesFreed)}" +
              (result.FailedCount > 0 ? $"，失败 {result.FailedCount} 个" : string.Empty);
        if (result.Errors.Count > 0)
        {
            text += "；" + string.Join("；", result.Errors.Take(3));
        }
        StatusText = text;
        return text;
    }

    // ---------- Startup management ----------

    public void LoadStartupItems()
    {
        try
        {
            StartupItems.Clear();
            foreach (var item in _workflow.ListStartupItems())
            {
                StartupItems.Add(new StartupItemViewModel { Item = item });
            }

            DisabledStartupItems.Clear();
            foreach (var item in _workflow.ListDisabledStartupItems())
            {
                DisabledStartupItems.Add(new DisabledStartupItemViewModel { Item = item });
            }

            StatusText = $"启动项：{StartupItems.Count} 个启用，{DisabledStartupItems.Count} 个已禁用（可恢复）";
        }
        catch (Exception ex)
        {
            StatusText = "读取启动项失败：" + ex.Message;
        }
    }

    public string DisableStartup(StartupItemViewModel item)
    {
        var result = _workflow.DisableStartupItem(item.Item);
        LoadStartupItems();
        StatusText = result.Message;
        return result.Message;
    }

    public string RestoreStartup(DisabledStartupItemViewModel item)
    {
        var result = _workflow.RestoreStartupItem(item.Item.Id);
        LoadStartupItems();
        StatusText = result.Message;
        return result.Message;
    }

    // ---------- Force removal ----------

    public ForceRemovalPlan PlanForceRemovalObject(string name) => _workflow.PlanForceRemoval(name);

    public string PlanForceRemoval(string name)
    {
        try
        {
            var plan = _workflow.PlanForceRemoval(name);
            StatusText = $"Force plan '{name}': {plan.Targets.Count} traces";
            return StatusText + "\n" + string.Join("\n", plan.Targets.Take(12).Select(t => "  " + t.Kind + ": " + t.Path));
        }
        catch (Exception ex) { StatusText = "Force plan failed: " + ex.Message; return StatusText; }
    }

    public ForceRemovalExecutionResult? ExecuteForceRemovalDetailed(ForceRemovalPlan plan, IEnumerable<string>? selectedPaths = null)
    {
        try
        {
            var result = _workflow.ExecuteForceRemoval(plan, NewJobId("force"), selectedPaths);
            StatusText = $"Force: removed={result.Removed} skipped={result.Skipped} failed={result.Failed}";
            return result;
        }
        catch (Exception ex)
        {
            StatusText = "Force failed: " + ex.Message;
            return null;
        }
    }

    public string ExecuteForceRemoval(ForceRemovalPlan plan, IEnumerable<string>? selectedPaths = null)
    {
        var result = ExecuteForceRemovalDetailed(plan, selectedPaths);
        return StatusText + (result is null ? string.Empty : "\n" + string.Join("\n", result.Details.Take(12).Select(d => $"  [{d.Outcome}] {d.Target.Path}: {d.Message}")));
    }

    // ---------- Install monitor ----------

    public string CaptureSnapshot(string label)
    {
        if (_useDemoData) return "Demo mode: disable demo for install monitor";
        try
        {
            var snap = _workflow.CaptureInstallSnapshot(label);
            if (label == "before") _beforeSnap = snap; else _afterSnap = snap;
            StatusText = $"Snapshot {label}: {snap.Files.Count} files";
            return StatusText;
        }
        catch (Exception ex) { return "Snapshot failed: " + ex.Message; }
    }

    public string DiffSnapshots()
    {
        if (_beforeSnap is null || _afterSnap is null) return "Need before+after snapshots";
        var diff = _workflow.DiffInstallSnapshots(_beforeSnap, _afterSnap);
        StatusText = $"Diff: +{diff.AddedFiles.Count} ~{diff.ChangedFiles.Count} -{diff.RemovedFiles.Count}";
        return StatusText;
    }

    public async Task<string> CaptureSnapshotAsync(string label)
    {
        if (_useDemoData) return "演示模式：不执行真实安装快照";
        try
        {
            StatusText = label == "before" ? "正在记录安装前快照…" : "正在记录安装后快照…";
            var snap = await Task.Run(() => _workflow.CaptureInstallSnapshot(label)).ConfigureAwait(true);
            if (label == "before") _beforeSnap = snap; else _afterSnap = snap;
            StatusText = $"快照（{label}）已记录：{snap.Files.Count} 个文件，{snap.Directories.Count} 个目录";
            return StatusText;
        }
        catch (Exception ex)
        {
            StatusText = "快照失败：" + ex.Message;
            return StatusText;
        }
    }

    /// <summary>Finish monitoring, diff before/after snapshots and write a readable install mapping report.</summary>
    public string FinishInstallMonitor()
    {
        var message = BuildInstallMonitorReport();
        StatusText = message;
        return message;
    }

    private string BuildInstallMonitorReport()
    {
        if (_beforeSnap is null || _afterSnap is null)
        {
            return "请先点击「开始记录」，再运行安装包，最后点击「结束记录」。";
        }

        var diff = _workflow.DiffInstallSnapshots(_beforeSnap, _afterSnap);
        try
        {
            var reportDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "CleanSlate",
                "reports");
            Directory.CreateDirectory(reportDir);
            var path = Path.Combine(reportDir, $"install-monitor-{DateTime.Now:yyyyMMdd-HHmmss}.md");
            var sb = new StringBuilder();
            sb.AppendLine("# CleanSlate 安装监控报告");
            sb.AppendLine();
            sb.AppendLine($"- 生成时间：{DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            sb.AppendLine($"- 扫描范围：{string.Join("；", _beforeSnap.Roots)}");
            sb.AppendLine($"- 新增文件：{diff.AddedFiles.Count}");
            sb.AppendLine($"- 修改文件：{diff.ChangedFiles.Count}");
            sb.AppendLine($"- 移除文件：{diff.RemovedFiles.Count}");
            sb.AppendLine($"- 新增目录：{diff.AddedDirectories.Count}");
            sb.AppendLine($"- 移除目录：{diff.RemovedDirectories.Count}");
            AppendList(sb, "新增文件", diff.AddedFiles);
            AppendList(sb, "修改文件", diff.ChangedFiles);
            AppendList(sb, "移除文件", diff.RemovedFiles);
            AppendList(sb, "新增目录", diff.AddedDirectories);
            AppendList(sb, "移除目录", diff.RemovedDirectories);
            File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
            return $"监控完成：+{diff.AddedFiles.Count} ~{diff.ChangedFiles.Count} -{diff.RemovedFiles.Count}；报告：{path}";
        }
        catch (Exception ex)
        {
            return "生成报告失败：" + ex.Message;
        }
    }

    public async Task<string> FinishInstallMonitorAsync()
    {
        if (_beforeSnap is null || _afterSnap is null)
        {
            return "请先点击「开始记录」，再运行安装包，最后点击「结束记录」。";
        }

        // Build the report and write the file on a worker thread; update the UI-bound status on the caller thread.
        var result = await Task.Run(BuildInstallMonitorReport).ConfigureAwait(true);
        StatusText = result;
        return result;
    }

    private static void AppendList(StringBuilder sb, string title, IReadOnlyList<string> values)
    {
        sb.AppendLine();
        sb.AppendLine($"## {title}（{values.Count}）");
        sb.AppendLine();
        foreach (var value in values.Take(500))
        {
            sb.AppendLine("- " + value);
        }

        if (values.Count > 500)
        {
            sb.AppendLine($"- … 其余 {values.Count - 500} 项见快照 JSON");
        }
    }

    // ---------- Tools ----------

    public IReadOnlyList<BrowserExtension> LoadBrowserExtensions()
    {
        try { return _workflow.LoadBrowserExtensions(); }
        catch { return Array.Empty<BrowserExtension>(); }
    }

    public string Relocate(string source, string dest)
    {
        try
        {
            var result = _workflow.RelocateSoftware(source, dest);
            StatusText = result.Success ? "Relocated: " + result.JournalPath : result.ErrorMessage ?? "Relocate failed";
            return StatusText;
        }
        catch (Exception ex) { return "Relocate failed: " + ex.Message; }
    }

    public string RollbackRelocation(string journalPath)
    {
        try
        {
            var result = _workflow.RollbackRelocation(journalPath);
            StatusText = result.Success ? "Rollback OK" : result.ErrorMessage ?? "Rollback failed";
            return StatusText;
        }
        catch (Exception ex) { return "Rollback failed: " + ex.Message; }
    }

    // ---------- Rules ----------

    public AgentRuleLoadResult PreviewAgentRulesFile(string path)
    {
        var result = _workflow.Loader.LoadFile(path);
        StatusText = result.Success
            ? $"规则预览：{result.Rules?.Count ?? 0} 条规则，{result.Warnings.Count} 条安全提示"
            : "规则校验失败：" + result.ErrorMessage;
        return result;
    }

    public string ApplyAgentRulesFile(string path)
    {
        var result = _workflow.UpdateRulesFromFile(path);
        if (!result.Success)
        {
            StatusText = $"导入规则失败：{result.ErrorCode} {result.ErrorMessage}";
            return StatusText;
        }

        LoadAgentRulesIfEmpty(force: true);
        StatusText = $"规则已导入并重载：{result.DestinationPath}";
        return StatusText;
    }

    public string UpdateAgentRulesInteractive()
    {
        try
        {
            var load = LoadAgentRulesIfEmpty(force: true);
            StatusText = load is null
                ? "规则已从本地重载"
                : load.Success ? $"Rules reloaded: {load.Rules?.Count ?? 0}" : "Rules failed: " + load.ErrorMessage;
            return StatusText;
        }
        catch (Exception ex) { return "Update failed: " + ex.Message; }
    }

    public async Task<string> UpdateRulesFromCdnAsync()
    {
        try
        {
            StatusText = "Checking CDN rules...";
            var result = await _workflow.UpdateRulesFromCdnAsync().ConfigureAwait(true);
            StatusText = result.Success ? "CDN rules updated" : "CDN failed: " + result.ErrorCode + " " + result.ErrorMessage;
            return StatusText;
        }
        catch (Exception ex) { return "CDN error: " + ex.Message; }
    }

    public AgentRuleLoadResult? LoadAgentRulesIfEmpty(bool force = false)
    {
        if (AgentLayers.Count > 0 && !force) return null;
        AgentLayers.Clear();
        if (_useDemoData)
        {
            AgentLayers.Add(new AgentLayerViewModel
            {
                AgentId = "demo", DisplayName = "Demo Agent", LayerName = "L1Cache",
                LayerTitle = L.Get("Layer_L1"), RiskText = L.Get("Risk_Low"),
                TargetPath = @"%APPDATA%\DemoAgent\cache", Notes = "safe", Expanded = true, StatusText = "Demo",
            });
            StatusText = "Agent rules (demo)";
            return null;
        }

        var load = _workflow.LoadAgentRules();
        if (!load.Success || load.Rules is null) { StatusText = "Agent rules failed: " + load.ErrorMessage; return load; }
        foreach (var rule in load.Rules)
        {
            foreach (var layer in _workflow.PlanAgentLayers(rule))
            {
                AgentLayers.Add(new AgentLayerViewModel
                {
                    AgentId = layer.AgentId,
                    DisplayName = layer.DisplayName,
                    LayerName = layer.LayerName,
                    LayerTitle = LayerTitle(layer.LayerName),
                    RiskText = RiskToText(layer.Risk.ToString()),
                    RiskLevel = layer.Risk.ToString(),
                    TargetPath = layer.TargetPath,
                    Notes = layer.Notes,
                    Expanded = layer.Expanded,
                    StatusText = layer.Expanded ? "Ready" : (string.IsNullOrEmpty(layer.TargetPath) ? "Blocked" : "Path missing"),
                    Item = layer,
                    IsSelected = layer.DefaultSelected,
                });
            }
        }
        StatusText = $"Loaded {AgentLayers.Count} agent layers ({load.Rules.Count} rules)";
        return load;
    }

    private ReviewItemViewModel ToAgentReviewVm(AgentLayerViewModel a, bool sensitive)
    {
        var layerItem = a.Item!;
        var summary = AgentTargetSummary.Collect(a.TargetPath);
        var summaryText = summary.FileCount > 0
            ? $"{summary.FileCount} 个文件，{FormatSize(summary.Bytes)}" +
              (summary.LatestWriteUtc is null ? string.Empty : $"，最近修改 {summary.LatestWriteUtc.Value.ToLocalTime():yyyy-MM-dd HH:mm}")
            : "目录为空或不存在";
        var reason = sensitive
            ? $"高风险：{a.LayerTitle} 可能包含登录凭据或模型配置，删除后需要重新登录或重新下载。清理前会导出备份，原文件仍进入隔离区可恢复。当前 {summaryText}"
            : (a.Notes ?? a.DisplayName) + "；" + summaryText;
        var selected = !sensitive && layerItem.DefaultSelected && layerItem.Risk == RiskLevel.Low;
        var leftover = sensitive ? null : new LeftoverItem(
            Id: "agent:" + a.TargetPath,
            Kind: Directory.Exists(a.TargetPath) ? LeftoverKind.Folder : LeftoverKind.File,
            PathOrKey: a.TargetPath,
            MatchReason: reason,
            Confidence: 80,
            Risk: layerItem.Risk,
            DefaultSelected: selected,
            Recoverable: Recoverability.Quarantine)
        {
            Evidence = "Agent 规则分层：" + a.LayerTitle,
            SizeBytes = summary.Bytes,
        };
        return new ReviewItemViewModel
        {
            PathOrKey = a.TargetPath,
            Kind = "Agent · " + a.LayerTitle,
            MatchReason = reason,
            Confidence = 80,
            RiskLevel = sensitive ? "High" : a.RiskLevel,
            RiskText = sensitive ? "高风险 · 需二次确认" : a.RiskText,
            RecoverableText = "隔离区",
            DefaultSelected = selected,
            IsSelected = selected,
            Item = leftover,
            AgentItem = layerItem,
            IsSensitiveAgent = sensitive,
            EvidenceText = "Agent 规则分层：" + a.LayerTitle + " · " + summaryText,
            SizeText = FormatSize(summary.Bytes),
        };
    }

    public void NavigateAgentItemsToReview()
    {
        LoadAgentRulesIfEmpty();
        ReviewItems.Clear();
        foreach (var a in AgentLayers.Where(x => x.Expanded && !string.IsNullOrEmpty(x.TargetPath) && x.Item is not null))
        {
            if (AgentLayerClassifier.IsCredentialOrModel(a.LayerName) || a.RiskLevel == "Protected")
            {
                continue;
            }

            ReviewItems.Add(ToAgentReviewVm(a, sensitive: false));
        }
        StatusText = "已加载 Agent 清理项 " + ReviewItems.Count + " 条（低风险项默认推荐；凭据与模型层请从折叠区单独载入）";
    }

    /// <summary>Loads only L4/L5 credential/model layers, always unselected, for explicit review.</summary>
    public void LoadSensitiveAgentLayersToReview()
    {
        LoadAgentRulesIfEmpty(force: true);
        ReviewItems.Clear();
        foreach (var a in AgentLayers.Where(x => x.Expanded && !string.IsNullOrEmpty(x.TargetPath) && x.Item is not null
                                                 && AgentLayerClassifier.IsCredentialOrModel(x.LayerName)))
        {
            if (a.RiskLevel == "Protected")
            {
                continue;
            }

            ReviewItems.Add(ToAgentReviewVm(a, sensitive: true));
        }

        StatusText = ReviewItems.Count == 0
            ? "没有发现可清理的 Agent 凭据或模型层"
            : $"已载入 {ReviewItems.Count} 项凭据/模型层，全部默认不勾选；清理前必须导出备份并二次确认";
    }

    public string RunAgentCleanup()
    {
        var selected = AgentLayers.Where(a => a.IsSelected && a.Item is not null).Select(a => a.Item!).ToList();
        if (selected.Count == 0) { StatusText = "No agent layers selected"; return StatusText; }
        if (_useDemoData) { StatusText = $"Demo: agent clean {selected.Count}"; return StatusText; }
        try
        {
            var result = _workflow.CleanAgentLayers(selected, NewJobId("agent"));
            StatusText = $"Agent clean: processed={result.Processed} deleted={result.Deleted} skipped={result.Skipped}";
            return StatusText;
        }
        catch (Exception ex) { return "Agent clean failed: " + ex.Message; }
    }

    // ---------- Updates & diagnostics ----------

    public async Task<ReleaseCheckResult> CheckForUpdatesAsync(bool silent = false)
    {
        if (!silent)
        {
            UpdateSummary = "正在检查更新…";
        }

        var result = await _updateChecker.CheckAsync(_settings.Current.UpdateFeedUrl).ConfigureAwait(true);
        _lastRelease = result.HasUpdate ? result : null;
        var summary = result.Summary;
        if (result.HasUpdate)
        {
            var hasManifest = result.Assets.Any(a => a.Name.Equals(SelfUpdateService.ManifestAssetName, StringComparison.OrdinalIgnoreCase));
            summary += hasManifest
                ? " 已发现签名更新清单，可使用应用内下载与暂存。"
                : " 该 Release 未附 update-manifest.json，只能手动下载。";
        }

        UpdateSummary = summary;
        UpdateUrl = result.HasUpdate ? result.ReleaseUrl : null;
        if (!silent || result.HasUpdate)
        {
            StatusText = summary;
        }

        return result;
    }

    public async Task CheckForUpdatesOnStartupAsync()
    {
        if (!_settings.Current.CheckUpdatesOnStartup || _useDemoData)
        {
            return;
        }

        await CheckForUpdatesAsync(silent: true).ConfigureAwait(true);
    }

    public string ExportDiagnostics()
    {
        try
        {
            var path = _diagnostics.CreateZip();
            StatusText = "诊断报告已导出：" + path;
            return path;
        }
        catch (Exception ex)
        {
            StatusText = "导出诊断报告失败：" + ex.Message;
            return StatusText;
        }
    }

    // ---------- History & recovery center ----------

    public void LoadHistory(string? selectTaskId = null)
    {
        var previous = selectTaskId;
        HistoryTasks.Clear();
        if (_useDemoData)
        {
            var demoTask = new RecoveryTaskView(
                "demo-history",
                "示例清理任务",
                "Demo",
                "示例软件",
                DateTime.Now,
                "演示",
                "不可恢复",
                "演示数据，不执行真实恢复",
                false,
                [new RecoveryTaskItemView("demo-item", "demo-history", RecoveryItemKind.History, "示例记录", @"C:\Demo\cache", null, "Quarantined", "记录", false, "演示模式", 0, RiskLevel.Low)]);
            HistoryTasks.Add(new HistoryTaskViewModel { Task = demoTask });
            HistorySummaryText = "演示模式：1 个示例任务";
            SelectHistoryTask(HistoryTasks[0]);
            return;
        }

        try
        {
            foreach (var task in _workflow.Recovery.ListTasks())
            {
                HistoryTasks.Add(new HistoryTaskViewModel { Task = task });
            }

            HistorySummaryText = HistoryTasks.Count == 0
                ? "暂无历史任务。清理、卸载、启动项禁用、后台治理与软件搬迁会出现在这里。"
                : $"共 {HistoryTasks.Count} 个任务 · 可恢复 {HistoryTasks.Count(t => t.Task.HasRestorable)} 个";
        }
        catch (Exception ex)
        {
            HistorySummaryText = "读取历史失败：" + ex.Message;
        }

        var chosen = !string.IsNullOrWhiteSpace(previous)
            ? HistoryTasks.FirstOrDefault(t => t.Task.TaskId.Equals(previous, StringComparison.OrdinalIgnoreCase))
            : null;
        SelectHistoryTask(chosen ?? HistoryTasks.FirstOrDefault());
    }

    public void SelectHistoryTask(HistoryTaskViewModel? task)
    {
        HistoryItems.Clear();
        if (task is not null)
        {
            foreach (var item in task.Task.Items)
            {
                HistoryItems.Add(new HistoryItemViewModel { Item = item });
            }
        }

        RefreshHistoryPreview(task?.Task.TaskId);
    }

    public void RefreshHistoryPreview(string? taskId = null)
    {
        HistoryPreviewLines.Clear();
        var vm = taskId is null
            ? HistoryTasks.FirstOrDefault()
            : HistoryTasks.FirstOrDefault(t => t.Task.TaskId.Equals(taskId, StringComparison.OrdinalIgnoreCase));
        if (vm is null)
        {
            HistoryPreviewText = "选择一个任务查看恢复预览。";
            return;
        }

        if (vm.Task.Source == "演示")
        {
            HistoryPreviewText = "演示数据：不会执行真实恢复。";
            return;
        }

        try
        {
            var preview = _workflow.Recovery.GetPreview(vm.Task.TaskId);
            foreach (var line in preview.Lines)
            {
                HistoryPreviewLines.Add(line);
            }

            HistoryPreviewText = preview.Summary;
        }
        catch (Exception ex)
        {
            HistoryPreviewText = "预览失败：" + ex.Message;
        }
    }

    public RecoveryExecutionResult RestoreHistoryTask(HistoryTaskViewModel task)
    {
        var result = _workflow.Recovery.RestoreTask(task.Task.TaskId);
        LoadHistory(task.Task.TaskId);
        StatusText = result.Message;
        return result;
    }

    public RecoveryExecutionResult RestoreHistoryItem(HistoryTaskViewModel task, HistoryItemViewModel item)
    {
        var result = _workflow.Recovery.RestoreItem(task.Task.TaskId, item.Item.ItemId);
        LoadHistory(task.Task.TaskId);
        StatusText = result.Message;
        return result;
    }

    // ---------- Background governance & pending reboot queue ----------

    public void LoadBackground()
    {
        if (_useDemoData)
        {
            GovernanceServices.Clear();
            DisabledServices.Clear();
            GovernanceTasks.Clear();
            DisabledTasks.Clear();
            GovernanceExtensions.Clear();
            GovernanceServices.Add(new ServiceGovernanceItem("DemoSvc", "示例后台服务", 2, "LocalSystem", true, true));
            GovernanceTasks.Add(new ScheduledTaskGovernanceItem("Demo Task", @"\Microsoft\Windows\Demo\Task", true, true));
            GovernanceExtensions.Add(new ExtensionGovernanceItem("Chrome", "Default", "示例扩展", "1.0", "demo-extension", @"C:\Demo\Extensions\demo", true));
            BackgroundSummaryText = "演示模式：显示受保护的示例项，不修改系统。";
            LoadPendingDeletes();
            return;
        }

        var errors = new List<string>();
        GovernanceServices.Clear();
        DisabledServices.Clear();
        GovernanceTasks.Clear();
        DisabledTasks.Clear();
        GovernanceExtensions.Clear();

        try
        {
            foreach (var item in _workflow.ListGovernanceServices()) GovernanceServices.Add(item);
            foreach (var item in _workflow.ListDisabledServices()) DisabledServices.Add(item);
        }
        catch (Exception ex) { errors.Add("服务：" + ex.Message); }

        try
        {
            foreach (var item in _workflow.ListGovernanceTasks()) GovernanceTasks.Add(item);
            foreach (var item in _workflow.ListDisabledGovernanceTasks()) DisabledTasks.Add(item);
        }
        catch (Exception ex) { errors.Add("计划任务：" + ex.Message); }

        try
        {
            foreach (var item in _workflow.ListGovernanceExtensions()) GovernanceExtensions.Add(item);
        }
        catch (Exception ex) { errors.Add("浏览器扩展：" + ex.Message); }

        BackgroundSummaryText = $"服务 {GovernanceServices.Count} 个（已禁用 {DisabledServices.Count}）· 计划任务 {GovernanceTasks.Count} 个（已禁用 {DisabledTasks.Count}）· 浏览器扩展 {GovernanceExtensions.Count} 个"
            + (errors.Count > 0 ? " · 部分读取失败：" + string.Join("；", errors) : string.Empty);
        StatusText = BackgroundSummaryText;
        LoadPendingDeletes();
    }

    public string DisableGovernanceService(ServiceGovernanceItem item)
    {
        var result = _workflow.DisableGovernanceService(item.Name);
        LoadBackground();
        StatusText = result.Message;
        return result.Message;
    }

    public string RestoreGovernanceService(DisabledServiceRecord record)
    {
        var result = _workflow.RestoreGovernanceService(record.Id);
        LoadBackground();
        StatusText = result.Message;
        return result.Message;
    }

    public string DisableGovernanceTask(ScheduledTaskGovernanceItem item)
    {
        var result = _workflow.DisableGovernanceTask(item.Path);
        LoadBackground();
        StatusText = result.Message;
        return result.Message;
    }

    public string RestoreGovernanceTask(DisabledTaskRecord record)
    {
        var result = _workflow.RestoreGovernanceTask(record.Id);
        LoadBackground();
        StatusText = result.Message;
        return result.Message;
    }

    public string DisableGovernanceExtension(ExtensionGovernanceItem item)
    {
        var result = _workflow.DisableExtension(item);
        LoadBackground();
        StatusText = result.Message ?? (result.Ok ? "扩展已禁用" : "禁用扩展失败");
        return StatusText;
    }

    public string EnableGovernanceExtension(ExtensionGovernanceItem item)
    {
        var result = _workflow.EnableExtension(item);
        LoadBackground();
        StatusText = result.Message ?? (result.Ok ? "扩展已启用" : "启用扩展失败");
        return StatusText;
    }

    public string RemoveGovernanceExtension(ExtensionGovernanceItem item)
    {
        var result = _workflow.RemoveExtension(item);
        LoadBackground();
        StatusText = result.Message ?? (result.Ok ? "扩展已移入隔离区" : "移除扩展失败");
        return StatusText;
    }

    public void LoadPendingDeletes()
    {
        PendingDeletes.Clear();
        if (_useDemoData)
        {
            PendingQueueSummaryText = "演示模式：未读取真实待重启删除队列。";
            return;
        }

        try
        {
            var snapshot = _workflow.ListPendingDeletes();
            foreach (var entry in snapshot.Entries)
            {
                PendingDeletes.Add(entry);
            }

            var owned = snapshot.Entries.Count(e => e.IsCleanSlateOwned);
            PendingQueueSummaryText = $"队列共 {snapshot.Entries.Count} 条（CleanSlate 写入 {owned} 条，其他软件 {snapshot.Entries.Count - owned} 条）"
                + (snapshot.RemovedAfterReboot > 0 ? $" · 重启后已自动清理 {snapshot.RemovedAfterReboot} 条" : string.Empty)
                + (snapshot.StillPresentAfterReboot > 0 ? $" · 重启后仍存在 {snapshot.StillPresentAfterReboot} 条，请检查占用进程" : string.Empty);
        }
        catch (Exception ex)
        {
            PendingQueueSummaryText = "读取待重启删除队列失败：" + ex.Message;
        }
    }

    public string CancelPendingDelete(PendingQueueEntry entry)
    {
        var result = _workflow.CancelPendingDelete(entry);
        LoadPendingDeletes();
        StatusText = result.Message;
        return result.Message;
    }

    // ---------- Policy & protection center ----------

    public void LoadPolicyUi()
    {
        ProtectedDirectories.Clear();
        foreach (var dir in _workflow.Policy.Document.ProtectedDirectories)
        {
            ProtectedDirectories.Add(dir);
        }

        RefreshPolicyUi();
    }

    public void RefreshPolicyUi()
    {
        OnPropertyChanged(nameof(PolicyAllowBatch));
        OnPropertyChanged(nameof(PolicyAllowRegistry));
        OnPropertyChanged(nameof(PolicyAllowAgentSensitive));
        OnPropertyChanged(nameof(PolicyAllowForceRemoval));
        OnPropertyChanged(nameof(CanBatchUninstall));
        OnPropertyChanged(nameof(CanForceRemoval));
        OnPropertyChanged(nameof(CanCleanupSelection));

        var doc = _workflow.Policy.Document;
        PolicySummaryText = $"批量卸载：{(doc.AllowBatchUninstall ? "开" : "关")} · 注册表删除：{(doc.AllowRegistryDelete ? "开" : "关")} · Agent 敏感层：{(doc.AllowAgentSensitive ? "开" : "关")} · 强制卸载：{(doc.AllowForceRemoval ? "开" : "关")} · 自定义保护目录 {doc.ProtectedDirectories.Count} 个";

        PolicyAuditEntries.Clear();
        try
        {
            foreach (var entry in _workflow.Audit.Recent(40))
            {
                PolicyAuditEntries.Add(entry);
            }
        }
        catch
        {
            // audit display is best-effort
        }

        PolicyAuditSummaryText = PolicyAuditEntries.Count == 0
            ? "暂无拦截或策略变更记录"
            : $"最近记录 {PolicyAuditEntries.Count} 条（仅记录操作与路径，不记录文件内容）";
        PolicyBatchSummary = BuildPolicyCardSummary("批量卸载入口", e => e.Operation.Contains("Batch", StringComparison.OrdinalIgnoreCase));
        PolicyRegistrySummary = BuildPolicyCardSummary("注册表与 COM 删除", e => e.Operation.Contains("Registry", StringComparison.OrdinalIgnoreCase));
        PolicyAgentSummary = BuildPolicyCardSummary("Agent L4/L5 敏感层", e => e.Operation.Contains("Agent", StringComparison.OrdinalIgnoreCase));
        PolicyForceSummary = BuildPolicyCardSummary("强制卸载", e => e.Operation.Contains("Force", StringComparison.OrdinalIgnoreCase));
    }

    private string BuildPolicyCardSummary(string what, Func<PolicyAuditEntry, bool> predicate)
    {
        var last = PolicyAuditEntries.FirstOrDefault(e => e.Kind == PolicyAuditKind.Blocked && predicate(e));
        return last is null
            ? $"拦截内容：{what}。最近拦截：暂无"
            : $"拦截内容：{what}。最近拦截：{last.Target}（{last.Reason}，{last.Utc.ToLocalTime():MM-dd HH:mm}）";
    }

    public string AddProtectedDirectory(string rawPath)
    {
        var path = rawPath?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return "请输入本机完全限定目录，例如 D:\\重要资料。";
        }

        string normalized;
        try
        {
            normalized = Path.GetFullPath(path).TrimEnd('\\');
        }
        catch (Exception ex)
        {
            return "路径无效：" + ex.Message;
        }

        if (normalized.Length <= 3)
        {
            return "不能把整个磁盘根目录设为保护目录。";
        }

        if (_workflow.Policy.Document.ProtectedDirectories.Any(d => d.Equals(normalized, StringComparison.OrdinalIgnoreCase)))
        {
            return "该目录已在保护列表中。";
        }

        _workflow.UpdatePolicy(d => d with { ProtectedDirectories = d.ProtectedDirectories.Append(normalized).ToList() }, "新增保护目录", normalized);
        LoadPolicyUi();
        return "已新增保护目录：" + normalized;
    }

    public string RemoveProtectedDirectory(string path)
    {
        _workflow.UpdatePolicy(
            d => d with { ProtectedDirectories = d.ProtectedDirectories.Where(x => !x.Equals(path, StringComparison.OrdinalIgnoreCase)).ToList() },
            "移除保护目录",
            path);
        LoadPolicyUi();
        return "已移除保护目录：" + path;
    }

    public string ResetPolicyToDefault()
    {
        _workflow.ResetPolicy();
        LoadPolicyUi();
        return "已恢复默认策略；隔离区与恢复历史未删除。";
    }

    public string ImportPolicyFile(string path)
    {
        if (!PolicyWhitelist.TryReadFile(path, out var doc, out var error) || doc is null)
        {
            return "导入策略失败：" + (error ?? "未知错误");
        }

        _workflow.UpdatePolicy(_ => doc, "导入策略", Path.GetFileName(path));
        LoadPolicyUi();
        return "策略已导入并生效。";
    }

    public string ExportPolicyFile(string path)
    {
        try
        {
            _workflow.ExportPolicy(path);
            return "策略已导出：" + path;
        }
        catch (Exception ex)
        {
            return "导出策略失败：" + ex.Message;
        }
    }

    // ---------- Uninstall rule packs ----------

    public RulePackSummary RulePackSummary => _workflow.RulePacks.GetSummary();

    public string RulePackSummaryText
    {
        get
        {
            var s = RulePackSummary;
            return $"内置规则 {s.BuiltinCount} 条（v{s.BuiltinVersion}）· 用户规则 {s.UserCount} 条{(s.UserVersion is null ? string.Empty : "（v" + s.UserVersion + "）")} · 生效 {s.EffectiveCount} 条";
        }
    }

    public RulePackPreview PreviewUninstallRulePack(string path, string? expectedSha256 = null) =>
        _workflow.RulePacks.PreviewImport(path, expectedSha256);

    public RulePackImportResult ApplyUninstallRulePack(string path, string? expectedSha256 = null)
    {
        var result = _workflow.RulePacks.ApplyImport(path, expectedSha256);
        StatusText = result.Message;
        return result;
    }

    public RulePackExportResult ExportUninstallRulePack(string path)
    {
        var result = _workflow.RulePacks.ExportEffective(path);
        StatusText = result.Message;
        return result;
    }

    // ---------- Health inspection 2.0 ----------

    public async Task<HealthInspectionResult> RunHealthInspection2Async()
    {
        if (HealthInspectionBusy)
        {
            return new HealthInspectionResult(false, false, null, null, "巡检正在进行中。");
        }

        if (_useDemoData)
        {
            HealthFindings.Clear();
            HealthFindings.Add(new HealthFinding("demo", "新增残留", "示例残留缓存", @"C:\Demo\Cache", "演示数据，不会删除任何文件", HealthGrade.Info, "deep"));
            HealthInspectionSummary = "演示模式：发现 1 项仅提示";
            HealthInspectionCompare = "演示模式不写入快照。";
            return new HealthInspectionResult(true, false, new HealthSnapshot(DateTime.UtcNow, Software.Count, HealthFindings.ToList(), []), null, HealthInspectionSummary);
        }

        HealthInspectionBusy = true;
        _healthInspectionCts?.Dispose();
        _healthInspectionCts = new CancellationTokenSource();
        HealthInspectionSummary = "正在巡检（只读，不删除任何文件）…";
        try
        {
            var progress = new Progress<string>(p => HealthInspectionSummary = p);
            IProgress<string> report = progress;
            var result = await _workflow.CreateHealthInspection().InspectAsync(_healthInspectionCts.Token, p => report.Report(p)).ConfigureAwait(true);
            ApplyHealthInspectionResult(result);
            return result;
        }
        catch (Exception ex)
        {
            HealthInspectionSummary = "巡检失败：" + ex.Message;
            return new HealthInspectionResult(false, false, null, null, HealthInspectionSummary, ex.Message);
        }
        finally
        {
            HealthInspectionBusy = false;
            _healthInspectionCts?.Dispose();
            _healthInspectionCts = null;
        }
    }

    public void CancelHealthInspection()
    {
        _healthInspectionCts?.Cancel();
        HealthInspectionSummary = "正在取消巡检…";
    }

    private void ApplyHealthInspectionResult(HealthInspectionResult result)
    {
        if (result.Cancelled)
        {
            HealthInspectionSummary = result.Summary;
            return;
        }

        if (!result.Ok || result.Snapshot is null)
        {
            HealthInspectionSummary = result.Summary;
            return;
        }

        HealthFindings.Clear();
        foreach (var finding in result.Snapshot.Findings)
        {
            HealthFindings.Add(finding);
        }

        HealthInspectionSummary = result.Summary;
        HealthInspectionCompare = result.Comparison is null
            ? "首次巡检：已保存本地快照，下次巡检将自动对比。"
            : $"对比上次：新增 {result.Comparison.NewCount} 项 · 已消失 {result.Comparison.ResolvedCount} 项 · 未变化 {result.Comparison.UnchangedCount} 项";
        StatusText = result.Summary;
    }

    // ---------- Self update ----------

    public async Task<UpdateDownloadResult> DownloadAndStageUpdateAsync(CancellationToken ct = default)
    {
        if (_useDemoData)
        {
            return new UpdateDownloadResult(false, "演示模式不下载更新。", "E_DEMO");
        }

        if (_lastRelease is null || !_lastRelease.HasUpdate)
        {
            return new UpdateDownloadResult(false, "请先检查更新并确认存在新版本。", "E_UPDATE_NONE");
        }

        UpdateSummary = "正在下载更新清单并校验签名…";
        var download = await _workflow.SelfUpdate.DownloadAndVerifyAsync(_lastRelease, null, ct).ConfigureAwait(true);
        if (!download.Ok || download.Manifest is null || string.IsNullOrWhiteSpace(download.PackagePath))
        {
            UpdateSummary = download.Message;
            StatusText = download.Message;
            return download;
        }

        UpdateSummary = "签名与 SHA-256 已通过，正在暂存安装包…";
        var stage = _workflow.SelfUpdate.StageInstall(download.PackagePath, download.Manifest);
        UpdateSummary = stage.Message;
        StatusText = stage.Message;
        return new UpdateDownloadResult(stage.Ok, stage.Message, stage.ErrorCode, download.Manifest, download.PackagePath, download.Sha256);
    }

    public string DefaultAppRoot
    {
        get
        {
            var baseDir = Path.GetFullPath(AppContext.BaseDirectory).TrimEnd('\\');
            var parent = Path.GetDirectoryName(baseDir);
            return Path.GetFileName(baseDir).Equals("App", StringComparison.OrdinalIgnoreCase) && parent is not null
                ? parent
                : baseDir;
        }
    }

    public UpdateApplyResult ApplyStagedUpdate(string? appRoot = null)
    {
        var result = _workflow.SelfUpdate.ApplyStagedUpdate(appRoot ?? DefaultAppRoot);
        UpdateSummary = result.Message;
        StatusText = result.Message;
        return result;
    }

    public UpdateApplyResult RollbackLastUpdate(string? appRoot = null)
    {
        var result = _workflow.SelfUpdate.RollbackLastInstall(appRoot ?? DefaultAppRoot);
        UpdateSummary = result.Message;
        StatusText = result.Message;
        return result;
    }

    public PendingUpdateRecord? PendingUpdate => _workflow.SelfUpdate.LoadPending();

    // ---------- Shared helpers ----------

    private ReviewItemViewModel ToReviewVm(LeftoverItem leftover) => new()
    {
        PathOrKey = leftover.PathOrKey,
        Kind = leftover.Kind.ToString(),
        MatchReason = leftover.MatchReason,
        Confidence = leftover.Confidence,
        RiskLevel = leftover.Risk.ToString(),
        RiskText = RiskToText(leftover.Risk.ToString()),
        RecoverableText = leftover.Recoverable == Recoverability.Quarantine ? "隔离区" : "-",
        DefaultSelected = leftover.DefaultSelected,
        IsSelected = leftover.DefaultSelected,
        Item = leftover,
        EvidenceText = string.IsNullOrWhiteSpace(leftover.Evidence) ? "名称匹配" : leftover.Evidence!,
        SizeText = FormatSize(leftover.SizeBytes),
    };

    private void LoadDemoReview()
    {
        ReviewItems.Add(new ReviewItemViewModel
        {
            PathOrKey = @"C:\Users\Administrator\AppData\Local\Example Editor\cache",
            Kind = "Folder", MatchReason = "卸载前后快照：安装目录或数据目录仍保留", Confidence = 90,
            RiskLevel = "Medium", RiskText = "建议确认", RecoverableText = "隔离区",
            DefaultSelected = false, IsSelected = false,
            EvidenceText = "卸载前后快照 · 示例残留", SizeText = "12.4 MB",
        });
        ReviewItems.Add(new ReviewItemViewModel
        {
            PathOrKey = @"HKCU\Software\Example Editor",
            Kind = "Registry", MatchReason = "vendor key", Confidence = 75,
            RiskLevel = "Medium", RiskText = "建议确认", RecoverableText = "注册表备份",
            DefaultSelected = false, IsSelected = false,
            EvidenceText = "名称匹配", SizeText = "-",
        });
        ReviewItems.Add(new ReviewItemViewModel
        {
            PathOrKey = @"C:\Users\Administrator\Documents\notes.txt",
            Kind = "File", MatchReason = "weak match", Confidence = 30,
            RiskLevel = "High", RiskText = "高风险", RecoverableText = "需确认",
            DefaultSelected = false, IsSelected = false,
            EvidenceText = "名称匹配（低置信度）", SizeText = "-",
        });
    }

    private static string LayerTitle(string name) => name switch
    {
        "L1Cache" or "L1" => L.Get("Layer_L1"),
        "L2Session" or "L2" => L.Get("Layer_L2"),
        "L3Config" or "L3" => L.Get("Layer_L3"),
        "L4Credential" or "L4" => L.Get("Layer_L4"),
        "L5Model" or "L5" => L.Get("Layer_L5"),
        _ => name,
    };

    public static string FormatSize(long bytes)
    {
        if (bytes <= 0) return "-";
        if (bytes >= 1024L * 1024 * 1024) return $"{bytes / 1024.0 / 1024 / 1024:F2} GB";
        if (bytes >= 1024L * 1024) return $"{bytes / 1024.0 / 1024:F1} MB";
        if (bytes >= 1024) return $"{bytes / 1024.0:F1} KB";
        return $"{bytes} B";
    }

    /// <summary>Extract 32x32 icon from exe/ico; fallback to generated letter tile.</summary>
    public static object? TryLoadIcon(SoftwareEntry entry)
    {
        try
        {
            string? path = entry.InstallLocation;
            if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
            {
                path = null;
            }

            if (path is not null)
            {
                var exe = Directory.EnumerateFiles(path, "*.exe", SearchOption.TopDirectoryOnly)
                    .OrderBy(f => f.Length)
                    .FirstOrDefault();
                if (exe is not null)
                {
                    using var icon = System.Drawing.Icon.ExtractAssociatedIcon(exe);
                    if (icon is not null)
                    {
                        var src = System.Windows.Interop.Imaging.CreateBitmapSourceFromHIcon(
                            icon.Handle,
                            System.Windows.Int32Rect.Empty,
                            System.Windows.Media.Imaging.BitmapSizeOptions.FromWidthAndHeight(32, 32));
                        if (src is not null) { src.Freeze(); return src; }
                    }
                }
            }
        }
        catch
        {
            // fall through
        }

        return null;
    }

    public static string RiskToText(string risk) => risk switch
    {
        "Low" => "低风险",
        "Medium" => "建议确认",
        "High" => "高风险",
        "Protected" => "系统保护",
        _ => risk,
    };

    public static string SourceToText(SoftwareSource source) => source switch
    {
        SoftwareSource.Msi => "MSI 安装",
        SoftwareSource.Store => "商店应用",
        SoftwareSource.Hidden => "隐藏项",
        SoftwareSource.Service => "服务",
        SoftwareSource.Portable => "便携软件",
        _ => "桌面软件",
    };
}