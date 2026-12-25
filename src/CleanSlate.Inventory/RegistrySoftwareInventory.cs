using System.Runtime.Versioning;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using CleanSlate.Core;

namespace CleanSlate.Inventory;

/// <summary>
/// Enumerates installed software from registry Uninstall keys (HKLM/HKCU, WOW6432Node).
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class RegistrySoftwareInventory
{
    private static readonly string[] UninstallKeyPaths =
    [
        @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall",
        @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall",
    ];

    private static readonly string[] RootKeyNames = ["HKLM", "HKCU"];

    public IReadOnlyList<SoftwareEntry> Scan(CancellationToken cancellationToken = default)
    {
        var results = new Dictionary<string, SoftwareEntry>(StringComparer.OrdinalIgnoreCase);

        foreach (var rootName in RootKeyNames)
        {
            using var root = rootName == "HKLM" ? Registry.LocalMachine : Registry.CurrentUser;
            foreach (var uninstallPath in UninstallKeyPaths)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    using var uninstallKey = root.OpenSubKey(uninstallPath);
                    if (uninstallKey is null)
                    {
                        continue;
                    }

                    foreach (var subKeyName in uninstallKey.GetSubKeyNames())
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        try
                        {
                            using var subKey = uninstallKey.OpenSubKey(subKeyName);
                            if (subKey is null)
                            {
                                continue;
                            }

                            var entry = ReadEntry(rootName, uninstallPath, subKeyName, subKey);
                            if (entry is not null)
                            {
                                results[entry.Id] = entry;
                            }
                        }
                        catch
                        {
                            // skip unreadable uninstall entries
                        }
                    }
                }
                catch
                {
                    // skip inaccessible uninstall roots
                }
            }
        }

        return results.Values
            .OrderBy(e => e.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    private static SoftwareEntry? ReadEntry(string rootName, string uninstallPath, string keyName, RegistryKey key)
    {
        var displayName = key.GetValue("DisplayName") as string;
        var hasDisplayName = !string.IsNullOrWhiteSpace(displayName);
        if (!hasDisplayName)
        {
            // Entries without a display name are hidden system/patch entries; never show a bare GUID as normal software.
            var quietOnly = key.GetValue("QuietUninstallString") as string ?? key.GetValue("UninstallString") as string;
            if (string.IsNullOrWhiteSpace(quietOnly))
            {
                return null;
            }

            displayName = keyName;
        }

        var publisher = key.GetValue("Publisher") as string;
        var version = key.GetValue("DisplayVersion") as string;
        var installLocation = key.GetValue("InstallLocation") as string;
        var uninstallString = key.GetValue("UninstallString") as string;
        var quietUninstallString = key.GetValue("QuietUninstallString") as string;
        var systemComponent = IsFlagOne(key.GetValue("SystemComponent"));
        var parentKeyName = key.GetValue("ParentKeyName") as string;
        var noRemove = IsFlagOne(key.GetValue("NoRemove"));
        var windowsInstaller = IsFlagOne(key.GetValue("WindowsInstaller"));
        var estimatedSize = key.GetValue("EstimatedSize") is int size && size > 0
            ? size * 1024L
            : key.GetValue("EstimatedSize") is long longSize && longSize > 0
                ? longSize * 1024L
                : 0L;

        var source = !hasDisplayName || systemComponent || !string.IsNullOrEmpty(parentKeyName)
            ? SoftwareSource.Hidden
            : windowsInstaller
                ? SoftwareSource.Msi
                : SoftwareSource.Registry;

        var riskTags = new List<string>();
        if (systemComponent)
        {
            riskTags.Add("SystemComponent");
        }

        if (noRemove)
        {
            riskTags.Add("NoRemove");
        }

        if (!string.IsNullOrEmpty(parentKeyName))
        {
            riskTags.Add("Bundle");
        }

        if (!hasDisplayName)
        {
            riskTags.Add("Hidden");
        }

        var canSilent = !string.IsNullOrWhiteSpace(quietUninstallString)
            || DetectSilent(uninstallString);

        var id = $"{rootName}\\{uninstallPath}\\{keyName}";

        return new SoftwareEntry(
            Id: id,
            DisplayName: displayName!.Trim(),
            Publisher: Normalize(publisher),
            Version: Normalize(version),
            Source: source,
            InstallLocation: Normalize(installLocation),
            UninstallString: Normalize(uninstallString),
            EstimatedSize: estimatedSize,
            RiskTags: riskTags,
            CanSilentUninstall: canSilent,
            IsSystem: systemComponent || noRemove)
        {
            QuietUninstallString = Normalize(quietUninstallString),
        };
    }

    private static bool IsFlagOne(object? value) => value switch
    {
        int i => i == 1,
        long l => l == 1,
        string s => s.Trim() is "1" || s.Trim().Equals("true", StringComparison.OrdinalIgnoreCase),
        _ => false,
    };

    private static string? Normalize(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static bool DetectSilent(string? uninstallString)
    {
        if (string.IsNullOrWhiteSpace(uninstallString))
        {
            return false;
        }

        // Common silent flags: /S (NSIS), /quiet /qn (MSI), /verysilent (Inno)
        return Regex.IsMatch(
            uninstallString,
            @"(\s(/S|/silent|/verysilent|/quiet|/qn|/s)\b)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }
}