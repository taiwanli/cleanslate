using System.Collections;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using CleanSlate.App;
using CleanSlate.App.Controls;
using CleanSlate.App.Services;
using CleanSlate.App.ViewModels;
using CleanSlate.Core;
using CleanSlate.Uninstall;
using FluentAssertions;
using Xunit;

namespace CleanSlate.UiSmokeTests;

public class MainWindowSmokeTests
{
    [Fact]
    public void MainWindow_constructs_loads_demo_data_and_navigates_pages()
    {
        RunOnSta(() =>
        {
            var window = new MainWindow();
            try
            {
                var vm = window.DataContext.Should().BeOfType<MainViewModel>().Subject;
                vm.UseDemoData = true;

                window.Show();
                PumpDispatcher();

                window.Title.Should().Be("简卸 CleanSlate");
                var softwareList = window.FindName("SoftwareList").Should().BeOfType<ListBox>().Subject;
                softwareList.Items.Count.Should().Be(3);
                var homeEmpty = window.FindName("HomeEmpty").Should().BeOfType<TextBlock>().Subject;
                homeEmpty.Visibility.Should().Be(Visibility.Collapsed);

                var versionText = window.FindName("VersionText").Should().BeOfType<TextBlock>().Subject;
                versionText.Text.Should().Contain("当前版本").And.Contain("0.6.0");

                var btnScan = window.FindName("BtnScan").Should().BeOfType<Button>().Subject;
                ButtonMotion.GetIsEnabled(btnScan).Should().BeTrue();
                SpotlightBehavior.GetIsEnabled(btnScan).Should().BeTrue();

                var navSettings = window.FindName("NavSettings").Should().BeOfType<RadioButton>().Subject;
                navSettings.IsChecked = true;
                window.FindName("PageSettings").Should().BeOfType<Grid>().Subject.Visibility.Should().Be(Visibility.Visible);
                window.FindName("PageHome").Should().BeOfType<Grid>().Subject.Visibility.Should().Be(Visibility.Collapsed);

                var navDeep = window.FindName("NavDeep").Should().BeOfType<RadioButton>().Subject;
                navDeep.IsChecked = true;
                window.FindName("PageDeep").Should().BeOfType<Grid>().Subject.Visibility.Should().Be(Visibility.Visible);
                window.FindName("ReviewList").Should().BeOfType<ListBox>().Subject.ItemsSource.Should().NotBeNull();
                window.FindName("PageQuarantine").Should().BeOfType<Grid>().Subject.Visibility.Should().Be(Visibility.Collapsed);

                var navHome = window.FindName("NavHome").Should().BeOfType<RadioButton>().Subject;
                navHome.IsChecked = true;
                window.FindName("PageHome").Should().BeOfType<Grid>().Subject.Visibility.Should().Be(Visibility.Visible);

                // Dark theme applies an overlay below the Window so FluentWindow style stays valid.
                var darkToggle = window.FindName("DarkToggle").Should().BeOfType<CheckBox>().Subject;
                var root = window.FindName("WindowRoot").Should().BeOfType<Grid>().Subject;
                ((SolidColorBrush)root.FindResource("InkPrimaryBrush")).Color.Should().Be(Color.FromRgb(0x0F, 0x1C, 0x2E));
                darkToggle.IsChecked = true;
                window.Background.Should().NotBeNull();
                ((SolidColorBrush)root.FindResource("InkPrimaryBrush")).Color.Should().Be(Color.FromRgb(0xEA, 0xF2, 0xFF));
                root.FindResource("GlassPanelStrongBrush").Should().NotBeNull();
                darkToggle.IsChecked = false;
                window.Background.Should().NotBeNull();
                ((SolidColorBrush)root.FindResource("InkPrimaryBrush")).Color.Should().Be(Color.FromRgb(0x0F, 0x1C, 0x2E));
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void UninstallImpactWindow_shows_sections_and_hides_process_checkbox_by_default()
    {
        RunOnSta(() =>
        {
            var entry = new SoftwareEntry(
                "id", "Demo App", "Demo Pub", "1.0", SoftwareSource.Registry, @"C:\Demo", null, 0, [], false, false);
            var impact = new UninstallImpact(
                entry,
                [new RelatedProcess(42, "demo.exe", @"C:\Demo\demo.exe", "name match")],
                [],
                [],
                [],
                []);

            var window = new UninstallImpactWindow(impact);
            window.CloseProcesses.Should().BeFalse();
            window.FindName("SummaryText").Should().BeOfType<TextBlock>().Subject.Text.Should().Contain("进程 1");
            var check = window.FindName("CloseProcessesCheck").Should().BeOfType<CheckBox>().Subject;
            check.Visibility.Should().Be(Visibility.Visible);

            var empty = new UninstallImpactWindow(null);
            empty.CloseProcesses.Should().BeFalse();
            empty.FindName("CloseProcessesCheck").Should().BeOfType<CheckBox>().Subject.Visibility
                .Should().Be(Visibility.Collapsed);
        });
    }

    [Fact]
    public void ForceRemovalWindow_defaults_file_items_checked_and_registry_items_unchecked()
    {
        RunOnSta(() =>
        {
            var plan = new ForceRemovalPlan(
                "Demo",
                ["Demo"],
                [
                    new ForceRemovalTarget(ForceRemovalKind.Folder, @"C:\Demo\App", "hint"),
                    new ForceRemovalTarget(ForceRemovalKind.RegistryKey, @"HKCU\Software\Demo", "hint"),
                ]);
            var window = new ForceRemovalWindow(plan, _ => null);

            var fileList = window.FindName("FileTargetList").Should().BeOfType<ItemsControl>().Subject;
            var registryList = window.FindName("RegistryTargetList").Should().BeOfType<ItemsControl>().Subject;
            var files = fileList.ItemsSource.Should().BeAssignableTo<IEnumerable>().Subject.Cast<ForceTargetViewModel>().ToList();
            var registry = registryList.ItemsSource.Should().BeAssignableTo<IEnumerable>().Subject.Cast<ForceTargetViewModel>().ToList();

            files.Should().ContainSingle();
            files[0].IsChecked.Should().BeTrue();
            registry.Should().ContainSingle();
            registry[0].IsChecked.Should().BeFalse();
            window.FindName("BtnExecute").Should().BeOfType<Button>().Subject.IsEnabled.Should().BeTrue();

            var empty = new ForceRemovalWindow(new ForceRemovalPlan("none", [], []), _ => null);
            empty.FindName("BtnExecute").Should().BeOfType<Button>().Subject.IsEnabled.Should().BeFalse();
        });
    }

    [Fact]
    public void Theme_token_dictionaries_keep_identical_keys()
    {
        RunOnSta(() =>
        {
            var light = LoadThemeDictionary("src/CleanSlate.App/Themes/Tokens.Light.xaml");
            var dark = LoadThemeDictionary("src/CleanSlate.App/Themes/Tokens.Dark.xaml");
            var lightKeys = light.Keys.Cast<object>().Select(k => k.ToString()).OrderBy(k => k).ToList();
            var darkKeys = dark.Keys.Cast<object>().Select(k => k.ToString()).OrderBy(k => k).ToList();
            darkKeys.Should().Equal(lightKeys);

            foreach (var key in new[]
                     {
                         "InkPrimaryBrush", "BgCanvasBrush", "WindowCanvasBrush", "GlassPanelStrongBrush",
                         "GlassRowBrush", "ControlStrokeBrush", "FocusRingBrush", "DangerTextBrush",
                         "RiskBadgeWarnForegroundBrush", "ScrollThumbBrush",
                     })
            {
                light.Contains(key).Should().BeTrue();
                dark.Contains(key).Should().BeTrue();
            }
        });
    }

    [Fact]
    public void Secondary_windows_follow_dark_theme_and_show_in_glass_style()
    {
        RunOnSta(() =>
        {
            var main = new MainWindow();
            ForceRemovalWindow? force = null;
            try
            {
                main.Show();
                PumpDispatcher();
                var darkToggle = main.FindName("DarkToggle").Should().BeOfType<CheckBox>().Subject;
                darkToggle.IsChecked = true;

                var plan = new ForceRemovalPlan(
                    "Demo",
                    ["Demo"],
                    [
                        new ForceRemovalTarget(ForceRemovalKind.Folder, @"C:\Demo\App", "hint"),
                        new ForceRemovalTarget(ForceRemovalKind.RegistryKey, @"HKCU\Software\Demo", "hint"),
                    ]);
                force = new ForceRemovalWindow(plan, _ => null);
                force.Show();
                PumpDispatcher();
                force.FindName("FileTargetList").Should().NotBeNull();
                var root = force.FindName("WindowRoot").Should().BeOfType<Grid>().Subject;
                ((SolidColorBrush)root.FindResource("InkPrimaryBrush")).Color.Should().Be(Color.FromRgb(0xEA, 0xF2, 0xFF));
                force.Close();
                force = null;

                darkToggle.IsChecked = false;
            }
            finally
            {
                force?.Close();
                if (main.FindName("DarkToggle") is CheckBox toggle)
                {
                    toggle.IsChecked = false;
                }

                main.Close();
            }
        });
    }

    private static ResourceDictionary LoadThemeDictionary(string relativePath)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, relativePath);
            if (File.Exists(candidate))
            {
                return (ResourceDictionary)System.Windows.Markup.XamlReader.Parse(File.ReadAllText(candidate));
            }

            dir = dir.Parent;
        }

        throw new FileNotFoundException($"Could not locate {relativePath} from {AppContext.BaseDirectory}");
    }

    private static void PumpDispatcher()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(
            DispatcherPriority.ApplicationIdle,
            new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }

    private static void RunOnSta(Action action)
    {
        Exception? captured = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                captured = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (captured is not null)
        {
            ExceptionDispatchInfo.Capture(captured).Throw();
        }
    }
}