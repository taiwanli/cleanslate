using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using CleanSlate.App.Services;
using CleanSlate.App.ViewModels;
using CleanSlate.Core;
using CleanSlate.Uninstall;
using Microsoft.Win32;
using FluentWindow = Wpf.Ui.Controls.FluentWindow;

namespace CleanSlate.App;

public partial class MainWindow : FluentWindow
{
    private readonly MainViewModel _viewModel = new();
    private ForceRemovalPlan? _lastForcePlan;
    private string _quarantineReturnPage = "Settings";
    private string _currentPage = "Home";
    private bool _initializing = true;
    private bool _startupLoaded;
    private bool _backgroundLoaded;
    private bool _policyLoaded;

    public MainWindow()
    {
        InitializeComponent();
        DataContext = _viewModel;
        SoftwareList.ItemsSource = _viewModel.Software;
        ReviewList.ItemsSource = _viewModel.ReviewItems;
        QuarantineList.ItemsSource = _viewModel.QuarantineItems;
        StartupListBox.ItemsSource = _viewModel.StartupItems;
        DisabledStartupListBox.ItemsSource = _viewModel.DisabledStartupItems;
        HistoryTaskList.ItemsSource = _viewModel.HistoryTasks;
        HistoryItemList.ItemsSource = _viewModel.HistoryItems;
        HistoryPreviewList.ItemsSource = _viewModel.HistoryPreviewLines;
        GovernanceServiceList.ItemsSource = _viewModel.GovernanceServices;
        DisabledServiceList.ItemsSource = _viewModel.DisabledServices;
        GovernanceTaskList.ItemsSource = _viewModel.GovernanceTasks;
        DisabledTaskList.ItemsSource = _viewModel.DisabledTasks;
        GovernanceExtensionList.ItemsSource = _viewModel.GovernanceExtensions;
        PendingDeleteList.ItemsSource = _viewModel.PendingDeletes;
        ProtectedDirList.ItemsSource = _viewModel.ProtectedDirectories;
        PolicyAuditList.ItemsSource = _viewModel.PolicyAuditEntries;
        HealthFindingList.ItemsSource = _viewModel.HealthFindings;

        L.SetCulture("zh-CN");
        if (LangBox is not null && LangBox.Items.Count >= 1) LangBox.SelectedIndex = 0;
        // Check nav AFTER InitializeComponent to avoid NRE in Checked handlers
        if (NavHome is not null) NavHome.IsChecked = true;
        ShowPage("Home");

        _viewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainViewModel.StatusText)) StatusText.Text = _viewModel.StatusText;
            if (e.PropertyName == nameof(MainViewModel.FilteredSoftware))
            {
                SoftwareList.ItemsSource = _viewModel.FilteredSoftware;
                UpdateHomeEmpty();
            }

            ApplyViewModelText(e.PropertyName);
        };
        _viewModel.SoftwareScanStateChanged += (_, _) => UpdateScanUi();
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        VersionText.Text = $"当前版本 {_viewModel.AppVersion}";
        AutoUpdateCheck.IsChecked = _viewModel.CheckUpdatesOnStartup;
        SelectRetention(_viewModel.QuarantineRetentionDays);
        _initializing = false;
        UpdateScanUi();
        UpdateHomeEmpty();
        _viewModel.LoadPolicyUi();
        _policyLoaded = true;
        UpdatePolicyUi();
        RulePackSummaryText.Text = _viewModel.RulePackSummaryText;

        await _viewModel.LoadSoftwareDataAsync();
        UpdateHomeEmpty();
        await _viewModel.CheckForUpdatesOnStartupAsync();
        ApplyUpdateInfo(_viewModel.UpdateSummary, _viewModel.UpdateUrl);
        RulePackSummaryText.Text = _viewModel.RulePackSummaryText;
        UpdatePolicyUi();
    }

    private void SelectRetention(int days)
    {
        var tag = days.ToString();
        foreach (var item in RetentionBox.Items)
        {
            if (item is ComboBoxItem { Tag: string value } && value == tag)
            {
                RetentionBox.SelectedItem = item;
                return;
            }
        }

        RetentionBox.SelectedIndex = 0;
    }

    private void ShowPage(string page)
    {
        // Null-safe: Checked events fire during InitializeComponent before named fields exist
        if (PageHome is null) return;

        var pages = new (string Name, Grid? Page)[]
        {
            ("Home", PageHome),
            ("Deep", PageDeep),
            ("Tools", PageTools),
            ("Settings", PageSettings),
            ("Quarantine", PageQuarantine),
            ("History", PageHistory),
            ("Background", PageBackground),
            ("Health", PageHealth),
            ("Policy", PagePolicy),
        };

        Grid? target = null;
        foreach (var (name, pageControl) in pages)
        {
            if (pageControl is null) continue;
            if (name == page)
            {
                target = pageControl;
            }
            else if (pageControl.Visibility != Visibility.Collapsed)
            {
                pageControl.Visibility = Visibility.Collapsed;
                ResetPageMotion(pageControl);
            }
        }

        var changed = !string.Equals(_currentPage, page, StringComparison.Ordinal);
        _currentPage = page;
        if (target is null) return;

        var wasCollapsed = target.Visibility != Visibility.Visible;
        target.Visibility = Visibility.Visible;

        if (!changed && !wasCollapsed)
        {
            return;
        }

        if (!IsLoaded || !SystemParameters.ClientAreaAnimation)
        {
            ResetPageMotion(target);
            return;
        }

        AnimatePageIn(target);
    }

    private static void AnimatePageIn(Grid page)
    {
        var duration = TimeSpan.FromMilliseconds(200);
        var easing = new CubicEase { EasingMode = EasingMode.EaseOut };

        page.BeginAnimation(OpacityProperty, null);
        page.Opacity = 0.0;
        page.BeginAnimation(
            OpacityProperty,
            new DoubleAnimation(0.0, 1.0, duration) { EasingFunction = easing });

        var translate = page.RenderTransform as TranslateTransform;
        if (translate is null || translate.IsFrozen)
        {
            translate = new TranslateTransform(0.0, 0.0);
            page.RenderTransform = translate;
        }

        translate.BeginAnimation(TranslateTransform.YProperty, null);
        translate.Y = 8.0;
        translate.BeginAnimation(
            TranslateTransform.YProperty,
            new DoubleAnimation(8.0, 0.0, duration) { EasingFunction = easing });
    }

    private static void ResetPageMotion(Grid page)
    {
        page.BeginAnimation(OpacityProperty, null);
        page.Opacity = 1.0;
        if (page.RenderTransform is TranslateTransform translate && !translate.IsFrozen)
        {
            translate.BeginAnimation(TranslateTransform.YProperty, null);
            translate.Y = 0.0;
        }
    }

    private void ApplyViewModelText(string? propertyName)
    {
        switch (propertyName)
        {
            case nameof(MainViewModel.HistorySummaryText):
                if (HistorySummaryText is not null) HistorySummaryText.Text = _viewModel.HistorySummaryText;
                break;
            case nameof(MainViewModel.HistoryPreviewText):
                if (HistoryPreviewText is not null) HistoryPreviewText.Text = _viewModel.HistoryPreviewText;
                break;
            case nameof(MainViewModel.BackgroundSummaryText):
                if (BackgroundSummaryText is not null) BackgroundSummaryText.Text = _viewModel.BackgroundSummaryText;
                break;
            case nameof(MainViewModel.PendingQueueSummaryText):
                if (PendingQueueSummaryText is not null) PendingQueueSummaryText.Text = _viewModel.PendingQueueSummaryText;
                break;
            case nameof(MainViewModel.PolicySummaryText):
                if (PolicySummaryText is not null) PolicySummaryText.Text = _viewModel.PolicySummaryText;
                break;
            case nameof(MainViewModel.PolicyAuditSummaryText):
                if (PolicyAuditSummaryText is not null) PolicyAuditSummaryText.Text = _viewModel.PolicyAuditSummaryText;
                break;
            case nameof(MainViewModel.PolicyBatchSummary):
                if (PolicyBatchSummary is not null) PolicyBatchSummary.Text = _viewModel.PolicyBatchSummary;
                break;
            case nameof(MainViewModel.PolicyRegistrySummary):
                if (PolicyRegistrySummary is not null) PolicyRegistrySummary.Text = _viewModel.PolicyRegistrySummary;
                break;
            case nameof(MainViewModel.PolicyAgentSummary):
                if (PolicyAgentSummary is not null) PolicyAgentSummary.Text = _viewModel.PolicyAgentSummary;
                break;
            case nameof(MainViewModel.PolicyForceSummary):
                if (PolicyForceSummary is not null) PolicyForceSummary.Text = _viewModel.PolicyForceSummary;
                break;
            case nameof(MainViewModel.HealthInspectionSummary):
                if (HealthInspectionSummaryText is not null) HealthInspectionSummaryText.Text = _viewModel.HealthInspectionSummary;
                break;
            case nameof(MainViewModel.HealthInspectionCompare):
                if (HealthInspectionCompareText is not null) HealthInspectionCompareText.Text = _viewModel.HealthInspectionCompare;
                break;
            case nameof(MainViewModel.HealthInspectionBusy):
                if (BtnHealth2Run is not null) BtnHealth2Run.IsEnabled = !_viewModel.HealthInspectionBusy;
                if (BtnHealth2Cancel is not null) BtnHealth2Cancel.IsEnabled = _viewModel.HealthInspectionBusy;
                break;
            case nameof(MainViewModel.PolicyAllowBatch):
            case nameof(MainViewModel.PolicyAllowRegistry):
            case nameof(MainViewModel.PolicyAllowAgentSensitive):
            case nameof(MainViewModel.PolicyAllowForceRemoval):
                UpdatePolicyUi();
                break;
        }
    }

    private void UpdatePolicyUi()
    {
        if (ChkPolicyBatch is null || BtnBatch is null) return;
        if (_initializing) return;
        _initializing = true;
        try
        {
            ChkPolicyBatch.IsChecked = _viewModel.PolicyAllowBatch;
            ChkPolicyRegistry.IsChecked = _viewModel.PolicyAllowRegistry;
            ChkPolicyAgent.IsChecked = _viewModel.PolicyAllowAgentSensitive;
            ChkPolicyForce.IsChecked = _viewModel.PolicyAllowForceRemoval;
        }
        finally
        {
            _initializing = false;
        }

        BtnBatch.IsEnabled = _viewModel.PolicyAllowBatch;
        BtnForcePlan.IsEnabled = _viewModel.PolicyAllowForceRemoval;
        BtnForceExecute.IsEnabled = _viewModel.PolicyAllowForceRemoval;
        BtnLoadSensitiveAgent.IsEnabled = _viewModel.PolicyAllowAgentSensitive;
        if (BtnConfirmClean is not null)
        {
            BtnConfirmClean.IsEnabled = _viewModel.CanCleanupSelection;
        }

        if (PolicySummaryText is not null) PolicySummaryText.Text = _viewModel.PolicySummaryText;
        if (PolicyAuditSummaryText is not null) PolicyAuditSummaryText.Text = _viewModel.PolicyAuditSummaryText;
        if (PolicyBatchSummary is not null) PolicyBatchSummary.Text = _viewModel.PolicyBatchSummary;
        if (PolicyRegistrySummary is not null) PolicyRegistrySummary.Text = _viewModel.PolicyRegistrySummary;
        if (PolicyAgentSummary is not null) PolicyAgentSummary.Text = _viewModel.PolicyAgentSummary;
        if (PolicyForceSummary is not null) PolicyForceSummary.Text = _viewModel.PolicyForceSummary;
    }

    private void ShowHome()
    {
        if (NavHome.IsChecked != true) NavHome.IsChecked = true;
        ShowPage("Home");
    }

    private void ShowDeep()
    {
        if (NavDeep.IsChecked != true) NavDeep.IsChecked = true;
        ShowPage("Deep");
    }

    private void ShowSettings()
    {
        if (NavSettings.IsChecked != true) NavSettings.IsChecked = true;
        ShowPage("Settings");
    }

    private void NavHome_Checked(object sender, RoutedEventArgs e) => ShowPage("Home");

    private void NavDeep_Checked(object sender, RoutedEventArgs e) => ShowPage("Deep");

    private void NavTools_Checked(object sender, RoutedEventArgs e)
    {
        ShowPage("Tools");
        EnsureStartupLoaded();
    }

    private void EnsureStartupLoaded()
    {
        if (_startupLoaded) return;
        _startupLoaded = true;
        _viewModel.LoadStartupItems();
        if (StartupDetail is not null) StartupDetail.Text = _viewModel.StatusText;
    }

    private void NavHistory_Checked(object sender, RoutedEventArgs e)
    {
        ShowPage("History");
        _viewModel.LoadHistory();
    }

    private void NavBackground_Checked(object sender, RoutedEventArgs e)
    {
        ShowPage("Background");
        EnsureStartupLoaded();
        if (_backgroundLoaded) return;
        _backgroundLoaded = true;
        _viewModel.LoadBackground();
    }

    private void NavHealth_Checked(object sender, RoutedEventArgs e) => ShowPage("Health");

    private void NavPolicy_Checked(object sender, RoutedEventArgs e)
    {
        ShowPage("Policy");
        if (!_policyLoaded)
        {
            _policyLoaded = true;
            _viewModel.LoadPolicyUi();
        }

        UpdatePolicyUi();
    }

    private void NavSettings_Checked(object sender, RoutedEventArgs e) => ShowPage("Settings");

    private void UpdateScanUi()
    {
        if (ScanProgress is null || BtnCancelScan is null) return;
        ScanProgress.Visibility = _viewModel.IsSoftwareScanning ? Visibility.Visible : Visibility.Collapsed;
        BtnCancelScan.IsEnabled = _viewModel.IsSoftwareScanning;
        UpdateHomeEmpty();
    }

    private void UpdateHomeEmpty()
    {
        if (HomeEmpty is null || SoftwareList is null) return;
        HomeEmpty.Visibility = _viewModel.Software.Count == 0 && !_viewModel.IsSoftwareScanning
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void DarkToggle_Changed(object sender, RoutedEventArgs e)
    {
        ApplyTheme(DarkToggle?.IsChecked == true);
    }

    private void ApplyTheme(bool dark)
    {
        ThemeSwitcher.Apply(WindowRoot, dark);

        // Keep the window transparent so the FluentWindow backdrop remains visible.
        Background = Brushes.Transparent;
    }

    private void LangBox_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (LangBox?.SelectedItem is ComboBoxItem { Tag: string tag })
        {
            L.SetCulture(tag);
        }
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        _viewModel.SearchText = SearchBox.Text;
        SoftwareList.ItemsSource = _viewModel.FilteredSoftware;
        UpdateHomeEmpty();
    }

    private async void BtnRefresh_Click(object sender, RoutedEventArgs e)
    {
        BtnRefresh.IsEnabled = false;
        try
        {
            await _viewModel.LoadSoftwareDataAsync();
            SoftwareList.ItemsSource = _viewModel.FilteredSoftware;
            UpdateHomeEmpty();
        }
        finally
        {
            BtnRefresh.IsEnabled = true;
        }
    }

    private void BtnCancelScan_Click(object sender, RoutedEventArgs e)
    {
        _viewModel.CancelSoftwareScan();
        UpdateScanUi();
    }

    private async void BtnScan_Click(object sender, RoutedEventArgs e)
    {
        var selected = _viewModel.FilteredSoftware.FirstOrDefault(s => s.IsSelected)
                       ?? _viewModel.FilteredSoftware.FirstOrDefault();
        if (selected is null) { _viewModel.StatusText = "请先选择软件"; return; }
        BtnScan.IsEnabled = false;
        try
        {
            await _viewModel.ScanLeftoversForAsync(selected);
            ShowDeep();
            ResetPipeline();
            if (Step2 is not null) Step2.Foreground = (Brush)FindResource("AccentBrush");
            UpdateConfirmBar();
        }
        finally
        {
            BtnScan.IsEnabled = true;
        }
    }

    private async void BtnOrphans_Click(object sender, RoutedEventArgs e)
    {
        BtnDeepOrphan.IsEnabled = false;
        try
        {
            await _viewModel.ScanOrphansAsync();
            ShowDeep();
            ResetPipeline();
            UpdateConfirmBar();
        }
        finally
        {
            BtnDeepOrphan.IsEnabled = true;
        }
    }

    private void BtnDeepAgent_Click(object sender, RoutedEventArgs e)
    {
        _viewModel.NavigateAgentItemsToReview();
        ShowDeep();
        ResetPipeline();
        if (Step2 is not null) Step2.Foreground = (Brush)FindResource("AccentBrush");
        UpdateConfirmBar();
    }

    private void BtnLoadSensitiveAgent_Click(object sender, RoutedEventArgs e)
    {
        _viewModel.LoadSensitiveAgentLayersToReview();
        ShowDeep();
        ResetPipeline();
        if (Step2 is not null) Step2.Foreground = (Brush)FindResource("AccentBrush");
        UpdateConfirmBar();
        if (_viewModel.ReviewItems.Count == 0)
        {
            MessageBox.Show("没有发现可清理的 Agent 凭据或模型层。", "Agent 保护层", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private async void BtnUninstall_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.DataContext is not SoftwareItemViewModel item) return;
        if (item.IsSystem)
        {
            MessageBox.Show("系统组件受保护，无法卸载。", "简卸", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var button = sender as Button;
        if (button is not null) button.IsEnabled = false;
        try
        {
            _viewModel.StatusText = $"正在分析「{item.DisplayName}」的卸载影响面…";
            var impact = await _viewModel.BuildUninstallImpactAsync(item);
            var dialog = new UninstallImpactWindow(impact) { Owner = this };
            if (dialog.ShowDialog() != true)
            {
                _viewModel.StatusText = "已取消卸载";
                return;
            }

            var toClose = dialog.CloseProcesses && impact is not null
                ? impact.Processes
                : Array.Empty<RelatedProcess>();
            var progress = new Progress<string>(p => _viewModel.StatusText = p);
            var outcome = await _viewModel.UninstallWithSnapshotAsync(item, toClose, progress);
            if (!outcome.Success)
            {
                MessageBox.Show(outcome.Message, "卸载结果", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            ShowDeep();
            ResetPipeline();
            if (Step2 is not null) Step2.Foreground = (Brush)FindResource("AccentBrush");
            UpdateConfirmBar();
            var summary = outcome.Message + " " + outcome.EvidenceSummary;
            _viewModel.StatusText = summary;

            await _viewModel.LoadSoftwareDataAsync();
            _viewModel.StatusText = summary;
            SoftwareList.ItemsSource = _viewModel.FilteredSoftware;
            UpdateHomeEmpty();
        }
        finally
        {
            if (button is not null) button.IsEnabled = true;
        }
    }

    private void BtnDetail_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.DataContext is SoftwareItemViewModel item)
        {
            MessageBox.Show(
                item.DisplayName + "\n发布者：" + (item.Publisher ?? "未知") + "\n版本：" + (item.Version ?? "未知") + "\n安装位置：" + (item.InstallLocation ?? "未知"),
                "详情", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private void BtnClean_Click(object sender, RoutedEventArgs e)
    {
        var selected = _viewModel.ReviewItems.Where(r => r.IsSelected).ToList();
        if (selected.Count == 0) { _viewModel.StatusText = "未选中清理项"; return; }

        if (!_viewModel.PolicyAllowRegistry && selected.Any(r => r.Item is { Kind: LeftoverKind.Registry or LeftoverKind.Com }))
        {
            MessageBox.Show("策略与保护中心已关闭「允许注册表 / COM 删除」。请取消勾选注册表与 COM 项，或先在策略中心开启。", "策略拦截", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var sensitive = selected.Where(r => r.IsSensitiveAgent).ToList();
        string? backupPath = null;
        if (sensitive.Count > 0)
        {
            var lines = string.Join("\n", sensitive.Select((s, i) => $"{i + 1}. [{s.Kind}] {s.PathOrKey}"));
            var first = "以下凭据/模型层属于高风险清理，删除后需要重新登录或重新下载：\n\n" + lines +
                        "\n\n确定后会先导出 ZIP 备份，并在下一步再次确认。是否继续？";
            if (MessageBox.Show(first, "高风险 Agent 清理", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            {
                _viewModel.StatusText = "已取消";
                return;
            }

            var backup = _viewModel.BackupAgentItems(sensitive);
            if (!backup.Success || string.IsNullOrWhiteSpace(backup.BackupPath))
            {
                MessageBox.Show("导出备份失败，已中止清理：\n" + backup.Summary, "备份失败", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            backupPath = backup.BackupPath;
            var second = $"备份已导出：\n{backupPath}\n\n将清理 {selected.Count} 项（其中凭据/模型 {sensitive.Count} 项）。\n原文件会进入隔离区，可恢复。\n\n请再次确认是否继续清理。";
            if (MessageBox.Show(second, "二次确认", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            {
                _viewModel.StatusText = "已取消清理，备份文件保留在：" + backupPath;
                return;
            }
        }
        else
        {
            var high = selected.Count(r => r.RiskLevel is "High" or "Protected");
            var msg = $"将清理 {selected.Count} 项到隔离区（可恢复）。";
            if (high > 0) msg += $"\n含 {high} 项高风险，请再次确认。";
            if (MessageBox.Show(msg, "确认清理", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            {
                _viewModel.StatusText = "已取消";
                return;
            }
        }

        if (Step2 is not null) Step2.Foreground = (Brush)FindResource("AccentBrush");
        var status = _viewModel.RunCleanup(allowSensitiveAgent: sensitive.Count > 0, backupPath: backupPath);
        ShowComplete("清理完成", status + "\n已备份到隔离区，可在「设置 · 安全与恢复」或「隔离区管理」中恢复。");
    }

    private void BtnBatch_Click(object sender, RoutedEventArgs e) => _ = BatchAsync();

    private async Task BatchAsync()
    {
        var selected = _viewModel.Software.Count(s => s.IsSelected && !s.IsSystem);
        if (selected == 0) { _viewModel.StatusText = "请先勾选软件"; return; }
        if (MessageBox.Show("批量卸载 " + selected + " 个软件？", "批量卸载", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
        {
            return;
        }
        BtnBatch.IsEnabled = false;
        try
        {
            var status = await _viewModel.RunBatchUninstallAsync();
            MessageBox.Show(status, "批量卸载", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        finally
        {
            BtnBatch.IsEnabled = true;
        }
    }

    private void BtnExport_Click(object sender, RoutedEventArgs e)
    {
        MessageBox.Show(_viewModel.ExportLastReport(), "报告", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void BtnUndoLog_Click(object sender, RoutedEventArgs e)
    {
        SafetyDetail.Text = _viewModel.LoadUndoJobs();
    }

    private void BtnRestore_Click(object sender, RoutedEventArgs e)
    {
        var status = _viewModel.RestoreLatestQuarantine();
        SafetyDetail.Text = status;
        MessageBox.Show(status, "恢复", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    // ---------- Force removal wizard ----------

    private async void BtnForcePlan_Click(object sender, RoutedEventArgs e)
    {
        var name = _viewModel.Software.FirstOrDefault(s => s.IsSelected)?.DisplayName
                   ?? _viewModel.Software.FirstOrDefault()?.DisplayName;
        if (string.IsNullOrWhiteSpace(name))
        {
            ForceDetail.Text = "请先勾选一个软件，或把文件夹/快捷方式拖入窗口。";
            return;
        }

        BtnForcePlan.IsEnabled = false;
        try
        {
            ForceDetail.Text = $"正在为「{name}」查找痕迹…";
            _lastForcePlan = await Task.Run(() => _viewModel.PlanForceRemovalObject(name));
            ForceDetail.Text = _lastForcePlan.Targets.Count == 0
                ? $"没有为「{name}」找到可清理的痕迹。"
                : $"已为「{name}」找到 {_lastForcePlan.Targets.Count} 个痕迹：文件/文件夹 {_lastForcePlan.Targets.Count(t => t.Kind is ForceRemovalKind.File or ForceRemovalKind.Folder)}，注册表/卸载项 {_lastForcePlan.Targets.Count(t => t.Kind is ForceRemovalKind.RegistryKey or ForceRemovalKind.UninstallEntry)}。点击「打开强制卸载向导」逐项勾选。";
        }
        finally
        {
            BtnForcePlan.IsEnabled = true;
        }
    }

    private async void BtnForceExecute_Click(object sender, RoutedEventArgs e)
    {
        if (_lastForcePlan is null || _lastForcePlan.Targets.Count == 0)
        {
            var name = _viewModel.Software.FirstOrDefault(s => s.IsSelected)?.DisplayName
                       ?? _viewModel.Software.FirstOrDefault()?.DisplayName;
            if (string.IsNullOrWhiteSpace(name))
            {
                ForceDetail.Text = "请先生成痕迹列表，或把文件夹/快捷方式拖入窗口。";
                return;
            }

            _lastForcePlan = await Task.Run(() => _viewModel.PlanForceRemovalObject(name));
        }

        OpenForceRemovalWizard(_lastForcePlan);
    }

    private void OpenForceRemovalWizard(ForceRemovalPlan plan)
    {
        if (plan.Targets.Count == 0)
        {
            ForceDetail.Text = "没有可清理的痕迹。";
            return;
        }

        var dialog = new ForceRemovalWindow(plan, selected => _viewModel.ExecuteForceRemovalDetailed(plan, selected))
        {
            Owner = this,
        };
        dialog.ShowDialog();
        ForceDetail.Text = _viewModel.StatusText;
    }

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void Window_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] paths || paths.Length == 0) return;
        if (NavTools.IsChecked != true) NavTools.IsChecked = true;
        ShowPage("Tools");
        ForceDetail.Text = $"正在为「{paths[0]}」查找痕迹…";
        var plan = await Task.Run(() => _viewModel.PlanForceRemovalObject(paths[0]));
        _lastForcePlan = plan;
        ForceDetail.Text = plan.Targets.Count == 0
            ? $"没有为「{paths[0]}」找到可清理的痕迹。"
            : $"已找到 {plan.Targets.Count} 个痕迹。";
        OpenForceRemovalWizard(plan);
    }

    // ---------- Install monitor ----------

    private async void BtnSnapBefore_Click(object sender, RoutedEventArgs e)
    {
        BtnSnapBefore.IsEnabled = false;
        try { MonitorDetail.Text = await _viewModel.CaptureSnapshotAsync("before"); }
        finally { BtnSnapBefore.IsEnabled = true; }
    }

    private async void BtnSnapAfter_Click(object sender, RoutedEventArgs e)
    {
        BtnSnapAfter.IsEnabled = false;
        try { MonitorDetail.Text = await _viewModel.CaptureSnapshotAsync("after"); }
        finally { BtnSnapAfter.IsEnabled = true; }
    }

    private async void BtnSnapDiff_Click(object sender, RoutedEventArgs e)
    {
        BtnSnapDiff.IsEnabled = false;
        try { MonitorDetail.Text = await _viewModel.FinishInstallMonitorAsync(); }
        finally { BtnSnapDiff.IsEnabled = true; }
    }

    // ---------- Startup management ----------

    private void BtnReloadStartup_Click(object sender, RoutedEventArgs e)
    {
        _viewModel.LoadStartupItems();
        StartupDetail.Text = _viewModel.StatusText;
        _startupLoaded = true;
    }

    private void BtnDisableStartup_Click(object sender, RoutedEventArgs e)
    {
        if (StartupListBox.SelectedItem is not StartupItemViewModel item)
        {
            StartupDetail.Text = "请先在左侧列表选择要禁用的启动项。";
            return;
        }

        var message = _viewModel.DisableStartup(item);
        _startupLoaded = true;
        StartupDetail.Text = message + "；可在右侧「已禁用」列表中选择并恢复。";
    }

    private void BtnRestoreStartup_Click(object sender, RoutedEventArgs e)
    {
        if (DisabledStartupListBox.SelectedItem is not DisabledStartupItemViewModel item)
        {
            StartupDetail.Text = "请先在右侧列表选择要恢复的启动项。";
            return;
        }

        StartupDetail.Text = _viewModel.RestoreStartup(item);
        _startupLoaded = true;
    }

    private void BtnReloadExt_Click(object sender, RoutedEventArgs e)
    {
        ExtensionList.ItemsSource = _viewModel.LoadBrowserExtensions();
        _viewModel.StatusText = "扩展扫描完成";
    }

    private void BtnRelocate_Click(object sender, RoutedEventArgs e)
    {
        var src = RelocSrc.Text?.Trim();
        var dst = RelocDst.Text?.Trim();
        if (string.IsNullOrWhiteSpace(src) || string.IsNullOrWhiteSpace(dst))
        {
            RelocDetail.Text = "请填写源目录与目标目录";
            return;
        }
        RelocDetail.Text = _viewModel.Relocate(src, dst);
    }

    private void BtnRelocRollback_Click(object sender, RoutedEventArgs e)
    {
        var journal = RelocDst.Text?.Trim();
        if (string.IsNullOrWhiteSpace(journal)) { RelocDetail.Text = "将 journal 路径填入目标目录框"; return; }
        RelocDetail.Text = _viewModel.RollbackRelocation(journal);
    }

    // ---------- Quarantine page ----------

    private void OpenQuarantinePage(string returnPage)
    {
        _quarantineReturnPage = returnPage;
        _viewModel.LoadQuarantine();
        RefreshQuarantineUi();
        QuarantineList.SelectedItem = null;
        ShowPage("Quarantine");
    }

    private void RefreshQuarantineUi()
    {
        QuarantineSummaryText.Text = _viewModel.QuarantineTotalText;
        QuarantineExpiredText.Text = _viewModel.QuarantineExpiredText;
        QuarantineHint.Text = _viewModel.QuarantineItems.Count == 0
            ? "隔离区是空的。清理产生的可恢复项会保存在这里。"
            : "恢复会把内容放回原路径；如果原路径已有文件则不会覆盖。永久删除无法恢复。";
    }

    private void BtnOpenQuarantine_Click(object sender, RoutedEventArgs e) => OpenQuarantinePage("Settings");

    private void BtnOpenQuarantineFromComplete_Click(object sender, RoutedEventArgs e) => OpenQuarantinePage("Deep");

    private void BtnQuarantineBack_Click(object sender, RoutedEventArgs e)
    {
        if (_quarantineReturnPage == "Deep")
        {
            ShowDeep();
        }
        else
        {
            ShowSettings();
        }
    }

    private void BtnQuarantineRefresh_Click(object sender, RoutedEventArgs e)
    {
        _viewModel.LoadQuarantine();
        RefreshQuarantineUi();
    }

    private void BtnQuarantineRestore_Click(object sender, RoutedEventArgs e)
    {
        if (QuarantineList.SelectedItem is not QuarantineItemViewModel item)
        {
            QuarantineHint.Text = "请先选择一条隔离项。";
            return;
        }

        var message = _viewModel.RestoreQuarantineItem(item);
        RefreshQuarantineUi();
        MessageBox.Show(message, "恢复隔离项", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void BtnQuarantineRestoreJob_Click(object sender, RoutedEventArgs e)
    {
        if (QuarantineList.SelectedItem is not QuarantineItemViewModel item)
        {
            QuarantineHint.Text = "请先选择一条隔离项，将恢复它所属的整个任务。";
            return;
        }

        var message = _viewModel.RestoreQuarantineJob(item);
        RefreshQuarantineUi();
        MessageBox.Show(message, "恢复隔离任务", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void BtnQuarantineDelete_Click(object sender, RoutedEventArgs e)
    {
        if (QuarantineList.SelectedItem is not QuarantineItemViewModel item)
        {
            QuarantineHint.Text = "请先选择要永久删除的隔离项。";
            return;
        }

        var confirm = MessageBox.Show(
            $"永久删除隔离项？\n\n{item.SourcePath}\n\n此操作无法恢复。",
            "永久删除", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.Yes) return;
        var message = _viewModel.DeleteQuarantineItem(item);
        RefreshQuarantineUi();
        MessageBox.Show(message, "永久删除", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void BtnQuarantinePurge_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel.QuarantineRetentionDays <= 0)
        {
            MessageBox.Show("当前保留策略为永久保留。请先在设置中选择保留天数。", "清理过期项", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var cutoff = DateTime.UtcNow.AddDays(-_viewModel.QuarantineRetentionDays);
        var expired = _viewModel.QuarantineItems.Count(i => i.Info.UtcTimestamp < cutoff);
        if (expired == 0)
        {
            MessageBox.Show("当前没有超过保留期的隔离项。", "清理过期项", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var confirm = MessageBox.Show(
            $"将永久删除 {expired} 项超过 {_viewModel.QuarantineRetentionDays} 天保留期的隔离项，此操作无法恢复。\n\n确认继续？",
            "清理过期项", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.Yes) return;
        var message = _viewModel.PurgeExpiredQuarantine();
        RefreshQuarantineUi();
        MessageBox.Show(message, "清理过期项", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    // ---------- Settings ----------

    private void RetentionBox_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing) return;
        if (RetentionBox.SelectedItem is ComboBoxItem { Tag: string tag } && int.TryParse(tag, out var days))
        {
            _viewModel.QuarantineRetentionDays = days;
            SafetyDetail.Text = days <= 0
                ? "隔离区保留策略已设为永久保留。"
                : $"隔离区保留策略已设为保留 {days} 天；过期项不会自动删除，需在隔离区管理中确认清理。";
        }
    }

    private async void BtnCdnUpdate_Click(object sender, RoutedEventArgs e)
    {
        BtnCdnUpdate.IsEnabled = false;
        try { RuleDetail.Text = await _viewModel.UpdateRulesFromCdnAsync(); }
        finally { BtnCdnUpdate.IsEnabled = true; }
    }

    private void BtnUpdateRules_Click(object sender, RoutedEventArgs e)
    {
        RuleDetail.Text = _viewModel.UpdateAgentRulesInteractive();
    }

    private void BtnImportRules_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "选择 Agent 规则包 JSON",
            Filter = "Agent 规则包 (*.json)|*.json|所有文件 (*.*)|*.*",
            CheckFileExists = true,
        };
        if (dialog.ShowDialog(this) != true) return;

        var preview = _viewModel.PreviewAgentRulesFile(dialog.FileName);
        if (!preview.Success || preview.Rules is null)
        {
            RuleDetail.Text = "规则校验失败：" + preview.ErrorMessage;
            MessageBox.Show(RuleDetail.Text, "规则预览", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        var ruleNames = string.Join("、", preview.Rules.Select(r => r.DisplayName).Take(8));
        var warningText = preview.Warnings.Count == 0
            ? "没有额外安全提示。"
            : "安全调整：\n" + string.Join("\n", preview.Warnings.Take(6));
        var message = $"规则预览：{preview.Rules.Count} 条规则，{preview.Rules.Sum(r => r.Layers.Count)} 个分层。\n包含：{ruleNames}\n\n{warningText}\n\n导入会先备份旧规则，再覆盖当前规则包并重载。确认导入？";
        if (MessageBox.Show(message, "规则预览", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
        {
            return;
        }

        RuleDetail.Text = _viewModel.ApplyAgentRulesFile(dialog.FileName);
    }

    private void AutoUpdateCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (_initializing) return;
        _viewModel.CheckUpdatesOnStartup = AutoUpdateCheck.IsChecked == true;
    }

    private async void BtnCheckUpdate_Click(object sender, RoutedEventArgs e)
    {
        BtnCheckUpdate.IsEnabled = false;
        try
        {
            var result = await _viewModel.CheckForUpdatesAsync(silent: false);
            ApplyUpdateInfo(result.Summary, result.HasUpdate ? result.ReleaseUrl : null);
        }
        finally
        {
            BtnCheckUpdate.IsEnabled = true;
        }
    }

    private void ApplyUpdateInfo(string summary, string? url)
    {
        if (UpdateDetail is null) return;
        UpdateDetail.Text = summary;
        BtnOpenRelease.Visibility = !string.IsNullOrWhiteSpace(url) ? Visibility.Visible : Visibility.Collapsed;
    }

    private void BtnOpenRelease_Click(object sender, RoutedEventArgs e)
    {
        var url = _viewModel.UpdateUrl;
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && !(uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)))
        {
            UpdateDetail.Text = "没有可打开的 HTTPS 发布页。";
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            UpdateDetail.Text = "无法打开浏览器：" + ex.Message;
        }
    }

    private void BtnExportDiag_Click(object sender, RoutedEventArgs e)
    {
        var result = _viewModel.ExportDiagnostics();
        DiagnosticDetail.Text = File.Exists(result) ? "诊断报告已导出：" + result : result;
        MessageBox.Show(DiagnosticDetail.Text, "诊断报告", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    // ---------- Deep review ----------

    private void ReviewItem_Checked(object sender, RoutedEventArgs e) => UpdateConfirmBar();

    private void UpdateConfirmBar()
    {
        if (ConfirmSummary is null) return;
        var selected = _viewModel.ReviewItems.Where(r => r.IsSelected).ToList();
        var n = selected.Count;
        var high = selected.Count(r => r.RiskLevel is "High" or "Protected");
        var sensitive = selected.Count(r => r.IsSensitiveAgent);
        if (n == 0)
        {
            ConfirmSummary.Text = "未选中清理项。可勾选「低风险」项，或先扫描。";
        }
        else if (!_viewModel.PolicyAllowRegistry && selected.Any(r => r.Item is { Kind: LeftoverKind.Registry or LeftoverKind.Com }))
        {
            ConfirmSummary.Text = $"已选 {n} 项，但策略已关闭注册表/COM 删除；请取消勾选相关项或到策略中心开启。";
        }
        else if (sensitive > 0)
        {
            ConfirmSummary.Text = $"将清理 {n} 项（含 {sensitive} 项凭据/模型，需备份并二次确认）· 全部进入隔离区";
        }
        else if (high > 0)
        {
            ConfirmSummary.Text = $"将清理 {n} 项（含 {high} 项高风险）· 全部进入隔离区";
        }
        else
        {
            ConfirmSummary.Text = $"将清理 {n} 项 · 全部进入隔离区，可随时恢复";
        }

        if (BtnConfirmClean is not null && !_initializing)
        {
            BtnConfirmClean.IsEnabled = _viewModel.CanCleanupSelection;
        }
    }

    private void BtnBackHome_Click(object sender, RoutedEventArgs e) => ShowHome();

    private void ShowComplete(string title, string detail)
    {
        CompletePanel.Visibility = Visibility.Visible;
        ReviewList.Visibility = Visibility.Collapsed;
        ConfirmBar.Visibility = Visibility.Collapsed;
        CompleteTitle.Text = title;
        CompleteDetail.Text = detail;
        if (Step1 is not null) Step1.Foreground = (Brush)FindResource("InkSecondaryBrush");
        if (Step2 is not null) Step2.Foreground = (Brush)FindResource("InkSecondaryBrush");
        if (Step3 is not null) Step3.Foreground = (Brush)FindResource("AccentBrush");
    }

    private void ResetPipeline()
    {
        CompletePanel.Visibility = Visibility.Collapsed;
        ReviewList.Visibility = Visibility.Visible;
        ConfirmBar.Visibility = Visibility.Visible;
        if (Step1 is not null) Step1.Foreground = (Brush)FindResource("AccentBrush");
        if (Step2 is not null) Step2.Foreground = (Brush)FindResource("InkSecondaryBrush");
        if (Step3 is not null) Step3.Foreground = (Brush)FindResource("InkSecondaryBrush");
        UpdateConfirmBar();
    }

    private async void BtnHealth_Click(object sender, RoutedEventArgs e)
    {
        BtnHealth.IsEnabled = false;
        try
        {
            await _viewModel.RunHealthCheckAsync();
            UpdateHealthLabels();
        }
        finally
        {
            BtnHealth.IsEnabled = true;
        }
    }

    private async void BtnHealthClean_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel.ReviewItems.Count == 0)
        {
            BtnHealthClean.IsEnabled = false;
            try
            {
                await _viewModel.RunHealthCheckAsync();
                UpdateHealthLabels();
            }
            finally
            {
                BtnHealthClean.IsEnabled = true;
            }
        }

        if (_viewModel.ReviewItems.Count == 0)
        {
            MessageBox.Show("状态良好，没有推荐清理项。", "体检", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        // Jump to review with recommended pre-selected (never auto-select sensitive Agent layers).
        foreach (var item in _viewModel.ReviewItems)
        {
            item.IsSelected = item.DefaultSelected && !item.IsSensitiveAgent;
        }

        ShowDeep();
        ResetPipeline();
        _viewModel.StatusText = "已根据体检结果载入推荐清理项";
    }

    private void UpdateHealthLabels()
    {
        HealthSoft.Text = _viewModel.HealthSoftwareText;
        HealthAgent.Text = _viewModel.HealthAgentText;
        HealthSafe.Text = _viewModel.HealthSafeText;
        HealthSummaryText.Text = _viewModel.HealthSummary;
    }

    private void BtnSelectRecommended_Click(object sender, RoutedEventArgs e)
    {
        foreach (var item in _viewModel.ReviewItems)
        {
            item.IsSelected = !item.IsSensitiveAgent && item.RiskLevel != "Protected"
                              && (item.DefaultSelected || item.RiskLevel == "Low");
        }
        UpdateConfirmBar();
        _viewModel.StatusText = "已选中推荐项（凭据/模型层保持不选）";
    }

    private void BtnSelectAll_Click(object sender, RoutedEventArgs e)
    {
        foreach (var item in _viewModel.ReviewItems)
        {
            if (item.RiskLevel == "Protected" || item.IsSensitiveAgent)
            {
                item.IsSelected = false;
                continue;
            }
            item.IsSelected = true;
        }
        UpdateConfirmBar();
        _viewModel.StatusText = "已全选（系统保护项和凭据/模型层除外）";
    }

    // ---------- History & recovery center ----------

    private void BtnHistoryRefresh_Click(object sender, RoutedEventArgs e) => _viewModel.LoadHistory();

    private void HistoryTaskList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_viewModel is null) return;
        _viewModel.SelectHistoryTask(HistoryTaskList.SelectedItem as HistoryTaskViewModel);
    }

    private void BtnHistoryRestoreTask_Click(object sender, RoutedEventArgs e)
    {
        if (HistoryTaskList.SelectedItem is not HistoryTaskViewModel task)
        {
            HistoryPreviewText.Text = "请先在左侧选择要恢复的历史任务。";
            return;
        }

        if (task.Task.Source == "演示")
        {
            HistoryPreviewText.Text = "演示数据不会执行真实恢复。";
            return;
        }

        _viewModel.RefreshHistoryPreview(task.Task.TaskId);
        var message = $"恢复整个任务？\n\n任务：{task.Task.Title}\n目标：{task.Task.TargetName}\n预览：{_viewModel.HistoryPreviewText}\n\n目标位置已有同名文件时会跳过，不覆盖；确认继续？";
        if (MessageBox.Show(message, "整任务恢复", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;

        var result = _viewModel.RestoreHistoryTask(task);
        SelectHistoryTaskById(task.Task.TaskId);
        ShowRecoveryResult(result);
    }

    private void BtnHistoryRestoreItem_Click(object sender, RoutedEventArgs e)
    {
        if (HistoryTaskList.SelectedItem is not HistoryTaskViewModel task)
        {
            HistoryPreviewText.Text = "请先选择左侧的历史任务。";
            return;
        }

        if (HistoryItemList.SelectedItem is not HistoryItemViewModel item)
        {
            HistoryPreviewText.Text = "请在中间列表选择要恢复的条目。";
            return;
        }

        if (task.Task.Source == "演示")
        {
            HistoryPreviewText.Text = "演示数据不会执行真实恢复。";
            return;
        }

        var message = $"恢复该条目？\n\n条目：{item.Item.ActionLabel}\n目标：{item.Item.Target}\n备注：{item.Item.BlockedReason ?? "无"}\n\n确认恢复？";
        if (MessageBox.Show(message, "单条恢复", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;

        var result = _viewModel.RestoreHistoryItem(task, item);
        SelectHistoryTaskById(task.Task.TaskId);
        ShowRecoveryResult(result);
    }

    private void SelectHistoryTaskById(string taskId)
    {
        var match = _viewModel.HistoryTasks.FirstOrDefault(t => t.Task.TaskId.Equals(taskId, StringComparison.OrdinalIgnoreCase));
        HistoryTaskList.SelectedItem = match ?? _viewModel.HistoryTasks.FirstOrDefault();
    }

    private static void ShowRecoveryResult(RecoveryExecutionResult result)
    {
        var lines = result.Items.Count == 0
            ? result.Message
            : result.Message + "\n\n" + string.Join("\n", result.Items.Take(12).Select(i => $"{i.ActionLabel} · {i.Target}：{i.Outcome}。{i.Message}"));
        if (result.Items.Count > 12) lines += $"\n… 其余 {result.Items.Count - 12} 项已记录在恢复状态中。";
        MessageBox.Show(lines, result.Partial ? "部分恢复" : result.Success ? "恢复完成" : "恢复结果",
            MessageBoxButton.OK, result.Success ? MessageBoxImage.Information : MessageBoxImage.Warning);
    }

    // ---------- Background governance ----------

    private void BtnReloadBackground_Click(object sender, RoutedEventArgs e)
    {
        _viewModel.LoadStartupItems();
        StartupDetail.Text = _viewModel.StatusText;
        _startupLoaded = true;
        _viewModel.LoadBackground();
        MessageBox.Show(_viewModel.BackgroundSummaryText, "后台治理", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void BtnDisableGovernanceService_Click(object sender, RoutedEventArgs e)
    {
        if (GovernanceServiceList.SelectedItem is not ServiceGovernanceItem item)
        {
            MessageBox.Show("请先选择要禁用的服务。", "后台治理", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (item.Protected)
        {
            MessageBox.Show("系统保护服务不可禁用。", "后台治理", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (MessageBox.Show($"禁用服务并停止运行？\n\n{item.DisplayText}\n\n原启动类型和运行状态会保存，可在右侧「已禁用服务」恢复；操作记入恢复中心。", "禁用服务", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        MessageBox.Show(_viewModel.DisableGovernanceService(item), "后台治理", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void BtnRestoreGovernanceService_Click(object sender, RoutedEventArgs e)
    {
        if (DisabledServiceList.SelectedItem is not DisabledServiceRecord record)
        {
            MessageBox.Show("请先选择要恢复的服务。", "后台治理", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (MessageBox.Show($"恢复服务启动类型？\n\n{record.DisplayText}", "恢复服务", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        MessageBox.Show(_viewModel.RestoreGovernanceService(record), "后台治理", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void BtnDisableGovernanceTask_Click(object sender, RoutedEventArgs e)
    {
        if (GovernanceTaskList.SelectedItem is not ScheduledTaskGovernanceItem item)
        {
            MessageBox.Show("请先选择要禁用的计划任务。", "后台治理", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (item.Protected)
        {
            MessageBox.Show("Microsoft 路径下的系统计划任务受保护，不可禁用。", "后台治理", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (MessageBox.Show($"禁用计划任务？\n\n{item.DisplayText}\n\n禁用前会先导出 XML 备份，可在右侧「已禁用任务」恢复。", "禁用计划任务", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        MessageBox.Show(_viewModel.DisableGovernanceTask(item), "后台治理", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void BtnRestoreGovernanceTask_Click(object sender, RoutedEventArgs e)
    {
        if (DisabledTaskList.SelectedItem is not DisabledTaskRecord record)
        {
            MessageBox.Show("请先选择要恢复的计划任务。", "后台治理", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (MessageBox.Show($"用备份 XML 恢复计划任务？\n\n{record.DisplayText}", "恢复计划任务", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        MessageBox.Show(_viewModel.RestoreGovernanceTask(record), "后台治理", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void BtnDisableGovernanceExtension_Click(object sender, RoutedEventArgs e)
    {
        if (GovernanceExtensionList.SelectedItem is not ExtensionGovernanceItem item)
        {
            MessageBox.Show("请先选择要禁用的浏览器扩展。", "后台治理", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (!item.Enabled)
        {
            MessageBox.Show("该扩展已处于禁用状态。", "后台治理", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (MessageBox.Show($"禁用浏览器扩展？\n\n{item.DisplayText}\n\n仅重命名扩展目录并保留原文件，可随时重新启用。", "禁用扩展", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        MessageBox.Show(_viewModel.DisableGovernanceExtension(item), "后台治理", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void BtnEnableGovernanceExtension_Click(object sender, RoutedEventArgs e)
    {
        if (GovernanceExtensionList.SelectedItem is not ExtensionGovernanceItem item)
        {
            MessageBox.Show("请先选择要重新启用的浏览器扩展。", "后台治理", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        MessageBox.Show(_viewModel.EnableGovernanceExtension(item), "后台治理", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void BtnRemoveGovernanceExtension_Click(object sender, RoutedEventArgs e)
    {
        if (GovernanceExtensionList.SelectedItem is not ExtensionGovernanceItem item)
        {
            MessageBox.Show("请先选择要移入隔离区的浏览器扩展。", "后台治理", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (MessageBox.Show($"把扩展目录移入隔离区？\n\n{item.DisplayText}\n\n之后可在隔离区恢复；确认继续？", "移除扩展", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        MessageBox.Show(_viewModel.RemoveGovernanceExtension(item), "后台治理", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void BtnReloadPending_Click(object sender, RoutedEventArgs e)
    {
        _viewModel.LoadPendingDeletes();
        PendingQueueSummaryText.Text = _viewModel.PendingQueueSummaryText;
    }

    private void BtnCancelPending_Click(object sender, RoutedEventArgs e)
    {
        if (PendingDeleteList.SelectedItem is not PendingQueueEntry entry)
        {
            PendingQueueSummaryText.Text = "请先选择一条待重启删除记录。";
            return;
        }

        if (!entry.IsCleanSlateOwned)
        {
            PendingQueueSummaryText.Text = "该条目由其他软件写入，CleanSlate 不会修改它。";
            return;
        }

        if (MessageBox.Show($"取消这条重启后删除？\n\n{entry.SourcePath}\n\n只会移除 CleanSlate 自己写入的这一对条目，其他软件条目保持不变。", "取消待重启删除", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        PendingQueueSummaryText.Text = _viewModel.CancelPendingDelete(entry);
    }

    // ---------- Health inspection 2.0 ----------

    private async void BtnHealth2Run_Click(object sender, RoutedEventArgs e)
    {
        HealthFindingList.ItemsSource = _viewModel.HealthFindings;
        await _viewModel.RunHealthInspection2Async();
        HealthInspectionSummaryText.Text = _viewModel.HealthInspectionSummary;
        HealthInspectionCompareText.Text = _viewModel.HealthInspectionCompare;
        if (!_viewModel.HealthInspectionBusy && _viewModel.HealthFindings.Count > 0)
        {
            var suggest = _viewModel.HealthFindings.Count(f => f.Grade == HealthGrade.Suggest);
            _viewModel.StatusText = $"体检完成：{_viewModel.HealthFindings.Count} 项发现，其中建议处理 {suggest} 项";
        }
    }

    private void BtnHealth2Cancel_Click(object sender, RoutedEventArgs e) => _viewModel.CancelHealthInspection();

    private async void BtnHealth2Go_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel.ReviewItems.Count == 0)
        {
            BtnHealth2Go.IsEnabled = false;
            try
            {
                await _viewModel.RunHealthCheckAsync();
                UpdateHealthLabels();
            }
            finally
            {
                BtnHealth2Go.IsEnabled = true;
            }
        }

        if (_viewModel.ReviewItems.Count == 0)
        {
            MessageBox.Show("没有可跳到审阅的推荐清理项。可先在深度清理页面扫描孤儿残留或软件痕迹。", "软件体检", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        foreach (var item in _viewModel.ReviewItems)
        {
            item.IsSelected = item.DefaultSelected && !item.IsSensitiveAgent;
        }

        ShowDeep();
        ResetPipeline();
        _viewModel.StatusText = "已根据体检结果载入推荐清理项；敏感层保持未选。";
    }

    // ---------- Policy & protection ----------

    private void PolicyToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (_initializing || sender is not CheckBox box) return;
        var value = box.IsChecked == true;
        if (ReferenceEquals(box, ChkPolicyBatch)) _viewModel.PolicyAllowBatch = value;
        else if (ReferenceEquals(box, ChkPolicyRegistry)) _viewModel.PolicyAllowRegistry = value;
        else if (ReferenceEquals(box, ChkPolicyAgent)) _viewModel.PolicyAllowAgentSensitive = value;
        else if (ReferenceEquals(box, ChkPolicyForce)) _viewModel.PolicyAllowForceRemoval = value;
        _policyLoaded = true;
        UpdatePolicyUi();
        PolicyDetail.Text = "策略已保存并立即生效；变更已写入本地审计日志。";
    }

    private void BtnAddProtectDir_Click(object sender, RoutedEventArgs e)
    {
        var message = _viewModel.AddProtectedDirectory(ProtectDirBox.Text);
        PolicyDetail.Text = message;
        if (message.StartsWith("已新增", StringComparison.Ordinal)) ProtectDirBox.Text = string.Empty;
        ProtectedDirList.Items.Refresh();
    }

    private void BtnRemoveProtectDir_Click(object sender, RoutedEventArgs e)
    {
        if (ProtectedDirList.SelectedItem is not string dir)
        {
            PolicyDetail.Text = "请先在列表选择要移除的保护目录。";
            return;
        }

        if (MessageBox.Show($"从保护列表移除该目录？\n\n{dir}\n\n移除后清理流程不再把它视为自定义保护目录，但仍受内置规则保护。", "移除保护目录", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        PolicyDetail.Text = _viewModel.RemoveProtectedDirectory(dir);
        ProtectedDirList.Items.Refresh();
    }

    private void BtnImportPolicy_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "选择 CleanSlate 策略 JSON",
            Filter = "策略文件 (*.json)|*.json|所有文件 (*.*)|*.*",
            CheckFileExists = true,
        };
        if (dialog.ShowDialog(this) != true) return;
        if (MessageBox.Show("导入策略会替换当前保护开关与保护目录，并写入审计日志。隔离区与恢复历史不受影响。确认导入？", "导入策略", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        PolicyDetail.Text = _viewModel.ImportPolicyFile(dialog.FileName);
        ProtectedDirList.Items.Refresh();
        UpdatePolicyUi();
    }

    private void BtnExportPolicy_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog
        {
            Title = "导出当前策略",
            Filter = "策略文件 (*.json)|*.json",
            FileName = "cleanslate-policy.json",
        };
        if (dialog.ShowDialog(this) != true) return;
        PolicyDetail.Text = _viewModel.ExportPolicyFile(dialog.FileName);
    }

    private void BtnResetPolicy_Click(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show("恢复默认保护开关与保护目录？\n\n不会删除隔离区、恢复历史或已搬迁软件。", "恢复默认策略", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        PolicyDetail.Text = _viewModel.ResetPolicyToDefault();
        ProtectedDirList.Items.Refresh();
        UpdatePolicyUi();
    }

    // ---------- Uninstall rule packs ----------

    private void BtnImportUninstallRulePack_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "选择卸载规则包 JSON",
            Filter = "卸载规则包 (*.json)|*.json|所有文件 (*.*)|*.*",
            CheckFileExists = true,
        };
        if (dialog.ShowDialog(this) != true) return;

        var preview = _viewModel.PreviewUninstallRulePack(dialog.FileName);
        if (!preview.Ok)
        {
            UninstallRuleDetail.Text = "规则包校验失败：" + preview.Error;
            MessageBox.Show(UninstallRuleDetail.Text, "卸载规则包", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        var riskText = preview.RiskWarnings.Count == 0 ? "风险提示：无" : "风险提示：\n" + string.Join("\n", preview.RiskWarnings.Take(10));
        var message = $"规则包版本：{preview.Version}\nSHA-256：{preview.Sha256}\n新增 {preview.NewRules.Count} 条 · 修改 {preview.ModifiedRules.Count} 条 · 与内置冲突 {preview.ConflictRules.Count} 条\n\n{riskText}\n\n导入会先备份旧用户规则，再原子替换当前用户规则层。确认导入？";
        if (MessageBox.Show(message, "规则包预览", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;

        var result = _viewModel.ApplyUninstallRulePack(dialog.FileName);
        UninstallRuleDetail.Text = result.Message + (string.IsNullOrWhiteSpace(result.BackupPath) ? string.Empty : " 备份：" + result.BackupPath);
        RulePackSummaryText.Text = _viewModel.RulePackSummaryText;
        MessageBox.Show(UninstallRuleDetail.Text, "卸载规则包", MessageBoxButton.OK, result.Ok ? MessageBoxImage.Information : MessageBoxImage.Warning);
    }

    private void BtnExportUninstallRulePack_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog
        {
            Title = "导出合并后的生效规则",
            Filter = "卸载规则包 (*.json)|*.json",
            FileName = "cleanslate-uninstall-rules.json",
        };
        if (dialog.ShowDialog(this) != true) return;
        var result = _viewModel.ExportUninstallRulePack(dialog.FileName);
        UninstallRuleDetail.Text = result.Message + (string.IsNullOrWhiteSpace(result.Sha256) ? string.Empty : " SHA-256：" + result.Sha256);
        if (result.Ok) MessageBox.Show(UninstallRuleDetail.Text, "导出规则包", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    // ---------- Signed self-update ----------

    private async void BtnDownloadUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show("从 GitHub Release 下载更新清单与安装包，校验 RSA 签名和 SHA-256 后仅暂存，不会自动安装。确认继续？", "下载更新", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        BtnDownloadUpdate.IsEnabled = false;
        try
        {
            UpdateDetail.Text = "正在下载并校验更新…";
            var result = await _viewModel.DownloadAndStageUpdateAsync();
            UpdateDetail.Text = result.Message;
            MessageBox.Show(result.Message, "下载更新", MessageBoxButton.OK, result.Ok ? MessageBoxImage.Information : MessageBoxImage.Warning);
        }
        finally
        {
            BtnDownloadUpdate.IsEnabled = true;
        }
    }

    private void BtnApplyUpdate_Click(object sender, RoutedEventArgs e)
    {
        var pending = _viewModel.PendingUpdate;
        if (pending is null)
        {
            UpdateDetail.Text = "没有已暂存的更新。请先下载并校验更新。";
            return;
        }

        var target = _viewModel.DefaultAppRoot;
        var confirm = $"安装暂存的 CleanSlate {pending.Version}？\n\n目标目录：{target}\n程序子目录：{(pending.HasAppSubfolder ? "App" : "根目录")}\n\n安装前会把现有程序复制到备份目录；替换失败会自动回滚。用户数据、隔离区和历史不会受影响。安装完成后请手动重启应用。\n\n确认安装？";
        if (MessageBox.Show(confirm, "安装暂存更新", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        var result = _viewModel.ApplyStagedUpdate();
        UpdateDetail.Text = result.Message + (string.IsNullOrWhiteSpace(result.BackupPath) ? string.Empty : " 备份：" + result.BackupPath);
        MessageBox.Show(UpdateDetail.Text, result.RolledBack ? "已自动回滚" : "安装结果", MessageBoxButton.OK, result.Ok ? MessageBoxImage.Information : MessageBoxImage.Warning);
    }

    private void BtnRollbackUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show("用上次安装前的备份恢复程序目录？\n\n用户数据与隔离区不受影响。建议在关闭应用后执行；确认继续？", "回滚上次安装", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        var result = _viewModel.RollbackLastUpdate();
        UpdateDetail.Text = result.Message;
        MessageBox.Show(result.Message, "回滚结果", MessageBoxButton.OK, result.Ok ? MessageBoxImage.Information : MessageBoxImage.Warning);
    }

    private void BtnOpenStaging_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var root = _viewModel.Workflow.SelfUpdate.StagingRoot;
            Directory.CreateDirectory(root);
            Process.Start(new ProcessStartInfo(root) { UseShellExecute = true });
            UpdateDetail.Text = "已打开更新暂存目录：" + root;
        }
        catch (Exception ex)
        {
            UpdateDetail.Text = "无法打开暂存目录：" + ex.Message;
        }
    }
}