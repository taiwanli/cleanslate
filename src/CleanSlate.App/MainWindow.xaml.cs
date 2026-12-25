using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using CleanSlate.App.Services;
using CleanSlate.App.ViewModels;
using CleanSlate.Uninstall;
using Microsoft.Win32;

namespace CleanSlate.App;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel = new();
    private ForceRemovalPlan? _lastForcePlan;
    private string _quarantineReturnPage = "Settings";
    private bool _initializing = true;
    private bool _startupLoaded;

    public MainWindow()
    {
        InitializeComponent();
        DataContext = _viewModel;
        SoftwareList.ItemsSource = _viewModel.Software;
        ReviewList.ItemsSource = _viewModel.ReviewItems;
        QuarantineList.ItemsSource = _viewModel.QuarantineItems;
        StartupListBox.ItemsSource = _viewModel.StartupItems;
        DisabledStartupListBox.ItemsSource = _viewModel.DisabledStartupItems;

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

        await _viewModel.LoadSoftwareDataAsync();
        UpdateHomeEmpty();
        await _viewModel.CheckForUpdatesOnStartupAsync();
        ApplyUpdateInfo(_viewModel.UpdateSummary, _viewModel.UpdateUrl);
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
        if (PageHome is not null) PageHome.Visibility = page == "Home" ? Visibility.Visible : Visibility.Collapsed;
        if (PageDeep is not null) PageDeep.Visibility = page == "Deep" ? Visibility.Visible : Visibility.Collapsed;
        if (PageTools is not null) PageTools.Visibility = page == "Tools" ? Visibility.Visible : Visibility.Collapsed;
        if (PageSettings is not null) PageSettings.Visibility = page == "Settings" ? Visibility.Visible : Visibility.Collapsed;
        if (PageQuarantine is not null) PageQuarantine.Visibility = page == "Quarantine" ? Visibility.Visible : Visibility.Collapsed;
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
        if (!_startupLoaded)
        {
            _startupLoaded = true;
            _viewModel.LoadStartupItems();
            StartupDetail.Text = _viewModel.StatusText;
        }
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
        var dark = DarkToggle?.IsChecked == true;
        var uri = dark
            ? new Uri("pack://application:,,,/CleanSlate;component/Themes/GlassNeu.Dark.xaml", UriKind.Absolute)
            : new Uri("pack://application:,,,/CleanSlate;component/Themes/GlassNeu.xaml", UriKind.Absolute);
        var dict = new ResourceDictionary { Source = uri };
        if (Resources.MergedDictionaries.Count == 0) Resources.MergedDictionaries.Add(dict);
        else Resources.MergedDictionaries[0] = dict;
        Background = (Brush)FindResource("BgCanvasBrush");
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
}