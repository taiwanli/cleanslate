using System.Windows;
using CleanSlate.App.Services;
using FluentWindow = Wpf.Ui.Controls.FluentWindow;

namespace CleanSlate.App;

public partial class UninstallImpactWindow : FluentWindow
{
    private readonly UninstallImpact? _impact;

    public UninstallImpactWindow(UninstallImpact? impact)
    {
        InitializeComponent();
        ThemeSwitcher.Apply(WindowRoot, ThemeSwitcher.IsDark);
        _impact = impact;
        if (impact is null)
        {
            SoftwareText.Text = "演示模式：不执行真实卸载与影响分析。";
            SummaryText.Text = "当前为示例数据，不会修改系统。";
            ProcessHeader.Visibility = Visibility.Collapsed;
            StartupHeader.Visibility = Visibility.Collapsed;
            ServiceHeader.Visibility = Visibility.Collapsed;
            TaskHeader.Visibility = Visibility.Collapsed;
            ExtensionHeader.Visibility = Visibility.Collapsed;
            EmptyText.Visibility = Visibility.Visible;
            CloseProcessesCheck.Visibility = Visibility.Collapsed;
            return;
        }

        SoftwareText.Text = $"{impact.Software.DisplayName}" +
                            (string.IsNullOrWhiteSpace(impact.Software.Publisher) ? string.Empty : $" · {impact.Software.Publisher}") +
                            (string.IsNullOrWhiteSpace(impact.Software.InstallLocation) ? string.Empty : $"\n安装位置：{impact.Software.InstallLocation}");
        SummaryText.Text = impact.TotalReferences == 0
            ? "关联影响：未发现额外关联项"
            : $"关联影响：进程 {impact.Processes.Count} · 启动项 {impact.StartupItems.Count} · 服务 {impact.Services.Count} · 计划任务 {impact.ScheduledTasks.Count} · 浏览器扩展 {impact.BrowserExtensions.Count}";

        BindSection(ProcessHeader, ProcessList, "相关进程", impact.Processes.Select(p => $"{p.Name}（PID {p.Id}）").ToList());
        BindSection(StartupHeader, StartupList, "启动项", impact.StartupItems.Select(s => $"{s.Name} — {s.Command}").ToList());
        BindSection(ServiceHeader, ServiceList, "服务", impact.Services.Select(s => $"{s.PathOrKey} — {s.MatchReason}").ToList());
        BindSection(TaskHeader, TaskList, "计划任务", impact.ScheduledTasks.Select(s => $"{s.PathOrKey} — {s.MatchReason}").ToList());
        BindSection(ExtensionHeader, ExtensionList, "浏览器扩展", impact.BrowserExtensions.Select(e => $"{e.Browser} · {e.Name}").ToList());

        if (impact.Processes.Count == 0)
        {
            CloseProcessesCheck.Visibility = Visibility.Collapsed;
            CloseProcessesCheck.IsEnabled = false;
        }

        EmptyText.Visibility = impact.TotalReferences == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    public bool CloseProcesses => CloseProcessesCheck.IsChecked == true && _impact?.Processes.Count > 0;

    private static void BindSection(System.Windows.Controls.TextBlock header, System.Windows.Controls.ItemsControl list, string title, IReadOnlyList<string> lines)
    {
        if (lines.Count == 0)
        {
            header.Visibility = Visibility.Collapsed;
            list.Visibility = Visibility.Collapsed;
            return;
        }

        header.Text = $"{title}（{lines.Count}）";
        list.ItemsSource = lines;
    }

    private void BtnContinue_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
        Close();
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}