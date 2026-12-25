using System.Collections;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using CleanSlate.App;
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
                versionText.Text.Should().Contain("当前版本").And.Contain("0.4.0");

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

                // Dark theme toggle swaps the merged theme dictionary at runtime.
                var darkToggle = window.FindName("DarkToggle").Should().BeOfType<CheckBox>().Subject;
                darkToggle.IsChecked = true;
                window.Background.Should().NotBeNull();
                darkToggle.IsChecked = false;
                window.Background.Should().NotBeNull();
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