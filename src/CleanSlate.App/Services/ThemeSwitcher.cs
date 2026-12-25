using System.Collections;
using System.Runtime.CompilerServices;
using System.Windows;

namespace CleanSlate.App.Services;

/// <summary>
/// Applies light/dark theme brushes as local resources on a window's content root.
/// Keeping the overlay below the Window avoids re-evaluating FluentWindow's style
/// (which would try to change AllowsTransparency after the HWND exists).
/// </summary>
public static class ThemeSwitcher
{
    private static readonly ConditionalWeakTable<FrameworkElement, HashSet<object>> RootKeys = new();

    public static bool IsDark { get; private set; }

    public static void Apply(FrameworkElement root, bool dark)
    {
        IsDark = dark;

        var keys = RootKeys.GetOrCreateValue(root);
        foreach (var key in keys)
        {
            root.Resources.Remove(key);
        }

        keys.Clear();

        var sources = new (Uri Source, bool RequiresApplication)[]
        {
            (
                new Uri(
                    dark
                        ? "pack://application:,,,/CleanSlate;component/Themes/Tokens.Dark.xaml"
                        : "pack://application:,,,/CleanSlate;component/Themes/Tokens.Light.xaml",
                    UriKind.Absolute),
                false),
            (
                new Uri(
                    dark
                        ? "pack://application:,,,/Wpf.Ui;component/Resources/Theme/Dark.xaml"
                        : "pack://application:,,,/Wpf.Ui;component/Resources/Theme/Light.xaml",
                    UriKind.Absolute),
                true),
        };

        foreach (var (uri, requiresApplication) in sources)
        {
            if (requiresApplication && Application.Current is null)
            {
                continue;
            }

            var source = new ResourceDictionary { Source = uri };
            foreach (DictionaryEntry entry in source)
            {
                if (entry.Key is null)
                {
                    continue;
                }

                root.Resources[entry.Key] = entry.Value;
                keys.Add(entry.Key);
            }
        }
    }
}