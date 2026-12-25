using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using CleanSlate.App.Services;
using CleanSlate.Uninstall;
using FluentWindow = Wpf.Ui.Controls.FluentWindow;

namespace CleanSlate.App;

public sealed class ForceTargetViewModel : INotifyPropertyChanged
{
    private bool _isChecked;
    public event PropertyChangedEventHandler? PropertyChanged;
    public required ForceRemovalTarget Target { get; init; }
    public bool IsChecked
    {
        get => _isChecked;
        set
        {
            if (_isChecked == value) return;
            _isChecked = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsChecked)));
        }
    }

    public string DisplayText => Target.Kind switch
    {
        ForceRemovalKind.Folder => $"[文件夹] {Target.Path}",
        ForceRemovalKind.File => $"[文件] {Target.Path}",
        ForceRemovalKind.RegistryKey => $"[注册表键] {Target.Path}",
        ForceRemovalKind.UninstallEntry => $"[卸载项] {Target.Path}",
        _ => $"[其他] {Target.Path}",
    };
}

public sealed class ForceResultRow
{
    public required string KindText { get; init; }
    public required string Path { get; init; }
    public required string OutcomeText { get; init; }
    public required string Message { get; init; }
}

public partial class ForceRemovalWindow : FluentWindow
{
    private readonly ForceRemovalPlan _plan;
    private readonly Func<IReadOnlyList<string>, ForceRemovalExecutionResult?> _execute;
    private readonly ObservableCollection<ForceTargetViewModel> _fileTargets = new();
    private readonly ObservableCollection<ForceTargetViewModel> _registryTargets = new();
    private bool _executed;

    public ForceRemovalWindow(ForceRemovalPlan plan, Func<IReadOnlyList<string>, ForceRemovalExecutionResult?> execute)
    {
        InitializeComponent();
        ThemeSwitcher.Apply(WindowRoot, ThemeSwitcher.IsDark);
        _plan = plan;
        _execute = execute;
        QueryText.Text = $"目标：{plan.Query}（匹配提示：{string.Join("、", plan.Hints.DefaultIfEmpty("无"))}）";
        foreach (var target in plan.Targets)
        {
            var vm = new ForceTargetViewModel
            {
                Target = target,
                IsChecked = target.Kind is ForceRemovalKind.File or ForceRemovalKind.Folder,
            };
            if (target.Kind is ForceRemovalKind.RegistryKey or ForceRemovalKind.UninstallEntry)
            {
                _registryTargets.Add(vm);
            }
            else
            {
                _fileTargets.Add(vm);
            }
        }

        FileTargetList.ItemsSource = _fileTargets;
        RegistryTargetList.ItemsSource = _registryTargets;
        FileHeader.Text = $"文件与文件夹（{_fileTargets.Count}）";
        RegistryHeader.Text = $"注册表与卸载项（{_registryTargets.Count}）";
        FileHeader.Visibility = _fileTargets.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        FileTargetList.Visibility = _fileTargets.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        RegistryHeader.Visibility = _registryTargets.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        RegistryTargetList.Visibility = _registryTargets.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        EmptyText.Visibility = plan.Targets.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        BtnExecute.IsEnabled = plan.Targets.Count > 0;
        FooterHint.Text = "未执行的项不会改变系统；执行结果会逐条显示。";
        UpdateSelectionSummary();
    }

    private IEnumerable<ForceTargetViewModel> AllTargets => _fileTargets.Concat(_registryTargets);

    private void Target_Checked(object sender, RoutedEventArgs e) => UpdateSelectionSummary();

    private void BtnSelectFiles_Click(object sender, RoutedEventArgs e)
    {
        foreach (var t in _fileTargets) t.IsChecked = true;
        UpdateSelectionSummary();
    }

    private void BtnSelectRegistry_Click(object sender, RoutedEventArgs e)
    {
        foreach (var t in _registryTargets) t.IsChecked = true;
        UpdateSelectionSummary();
    }

    private void BtnClearAll_Click(object sender, RoutedEventArgs e)
    {
        foreach (var t in AllTargets) t.IsChecked = false;
        UpdateSelectionSummary();
    }

    private void UpdateSelectionSummary()
    {
        if (SelectionSummary is null) return;
        var selected = AllTargets.Count(t => t.IsChecked);
        SelectionSummary.Text = $"已勾选 {selected} / {_plan.Targets.Count} 项";
    }

    private void BtnExecute_Click(object sender, RoutedEventArgs e)
    {
        var selected = AllTargets.Where(t => t.IsChecked).Select(t => t.Target.Path).ToList();
        if (selected.Count == 0)
        {
            FooterHint.Text = "请至少勾选一项。";
            return;
        }

        var confirm = MessageBox.Show(
            $"将处理已勾选的 {selected.Count} 项。\n文件和文件夹进入隔离区，注册表项删除前导出备份。\n\n确认继续？",
            "确认强制清理", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.Yes)
        {
            return;
        }

        BtnExecute.IsEnabled = false;
        var result = _execute(selected);
        if (result is null)
        {
            FooterHint.Text = "执行失败，详情见主窗口状态栏。";
            BtnExecute.IsEnabled = true;
            return;
        }

        _executed = true;
        SelectPanel.Visibility = Visibility.Collapsed;
        ResultPanel.Visibility = Visibility.Visible;
        ResultSummary.Text = $"执行完成：已处理 {result.Removed}，跳过 {result.Skipped}，失败 {result.Failed}";
        ResultList.ItemsSource = result.Details.Select(d => new ForceResultRow
        {
            KindText = d.Target.Kind switch
            {
                ForceRemovalKind.Folder => "文件夹",
                ForceRemovalKind.File => "文件",
                ForceRemovalKind.RegistryKey => "注册表键",
                ForceRemovalKind.UninstallEntry => "卸载项",
                _ => "其他",
            },
            Path = d.Target.Path,
            OutcomeText = OutcomeToText(d.Outcome),
            Message = d.Message ?? string.Empty,
        }).ToList();
        BtnExecute.Visibility = Visibility.Collapsed;
        BtnClose.Content = "关闭";
        BtnClose.IsCancel = false;
        FooterHint.Text = "结果已记录到撤销日志与清理报告。";
    }

    private void BtnClose_Click(object sender, RoutedEventArgs e)
    {
        if (!_executed)
        {
            DialogResult = false;
        }

        Close();
    }

    private static string OutcomeToText(string outcome) => outcome switch
    {
        "Quarantined" => "已隔离",
        "Deleted" => "已删除",
        "Skipped" => "已跳过",
        "Failed" => "失败",
        "PendingElevated" => "需要提权",
        _ => outcome,
    };
}