using System.Windows;
using CleanSlate.App.Services;
using CleanSlate.Safety;
using FluentWindow = Wpf.Ui.Controls.FluentWindow;

namespace CleanSlate.App;

public partial class DisclaimerWindow : FluentWindow
{
    public DisclaimerWindow()
    {
        InitializeComponent();
        ThemeSwitcher.Apply(WindowRoot, ThemeSwitcher.IsDark);
        DisclaimerBody.Text = Disclaimer.ChineseText;
        ChkAgree.Checked += (_, _) => BtnAgree.IsEnabled = true;
        ChkAgree.Unchecked += (_, _) => BtnAgree.IsEnabled = false;
    }

    private void BtnAgree_Click(object sender, RoutedEventArgs e)
    {
        if (ChkAgree.IsChecked != true)
        {
            return;
        }

        Disclaimer.MarkAccepted(Disclaimer.DefaultSettingsPath());
        DialogResult = true;
        Close();
    }

    private void BtnDecline_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
