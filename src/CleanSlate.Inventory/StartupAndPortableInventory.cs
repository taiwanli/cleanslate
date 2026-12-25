using System.Runtime.Versioning;
using CleanSlate.Core;
using Microsoft.Win32;

namespace CleanSlate.Inventory;

/// <summary>
/// Enumerates startup entries and links them to installed software names.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class StartupItemInventory
{
    private static readonly (string Hive, string Path)[] Keys =
    [
        ("HKCU", @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run"),
        ("HKCU", @"SOFTWARE\Microsoft\Windows\CurrentVersion\RunOnce"),
        ("HKLM", @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run"),
        ("HKLM", @"SOFTWARE\Microsoft\Windows\CurrentVersion\RunOnce"),
        ("HKLM", @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Run"),
    ];

    public IReadOnlyList<StartupItem> Scan(CancellationToken cancellationToken = default)
    {
        var items = new List<StartupItem>();

        foreach (var (hiveName, path) in Keys)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using var root = hiveName == "HKLM" ? Registry.LocalMachine : Registry.CurrentUser;
                using var key = root.OpenSubKey(path);
                if (key is null)
                {
                    continue;
                }

                foreach (var valueName in key.GetValueNames())
                {
                    var data = key.GetValue(valueName) as string;
                    if (string.IsNullOrWhiteSpace(data))
                    {
                        continue;
                    }

                    items.Add(new StartupItem(
                        Name: valueName,
                        Command: data,
                        RegistryPath: $"{hiveName}\\{path}\\{valueName}",
                        Kind: StartupKind.Registry));
                }
            }
            catch
            {
                // skip inaccessible registry startup keys
            }
        }

        // Startup folders
        foreach (var folder in new[]
                 {
                     Environment.GetFolderPath(Environment.SpecialFolder.Startup),
                     Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup),
                 })
        {
            if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
            {
                continue;
            }

            try
            {
                foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.TopDirectoryOnly))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    items.Add(new StartupItem(
                        Name: Path.GetFileNameWithoutExtension(file),
                        Command: file,
                        RegistryPath: file,
                        Kind: StartupKind.Folder));
                }
            }
            catch
            {
                // skip inaccessible startup folders
            }
        }

        return items;
    }

    /// <summary>Find startup items whose name/command references any software name hint.</summary>
    public IReadOnlyList<StartupItem> ForSoftware(IEnumerable<string> nameHints, IEnumerable<StartupItem>? all = null)
    {
        var hints = nameHints.Where(h => !string.IsNullOrWhiteSpace(h)).Select(h => h.Trim()).ToList();
        var source = all ?? Scan();
        return source.Where(s =>
            hints.Any(h =>
                HintMatcher.IsWordMatch(s.Name, h)
                || HintMatcher.IsWordMatch(Path.GetFileNameWithoutExtension(s.Command.Trim('"')), h)
                || HintMatcher.IsWordMatch(s.Command, h))).ToList();
    }

    private static class HintMatcher
    {
        public static bool IsWordMatch(string? text, string? hint)
        {
            if (string.IsNullOrEmpty(text) || string.IsNullOrWhiteSpace(hint))
            {
                return false;
            }

            var h = hint.Trim();
            var index = 0;
            while (index <= text.Length - h.Length)
            {
                var found = text.IndexOf(h, index, StringComparison.OrdinalIgnoreCase);
                if (found < 0)
                {
                    return false;
                }

                var beforeOk = found == 0 || !char.IsLetterOrDigit(text[found - 1]);
                var afterIndex = found + h.Length;
                var afterOk = afterIndex >= text.Length || !char.IsLetterOrDigit(text[afterIndex]);
                if (beforeOk && afterOk)
                {
                    return true;
                }

                index = found + 1;
            }

            return false;
        }
    }
}

public enum StartupKind
{
    Registry,
    Folder,
}

public sealed record StartupItem(string Name, string Command, string RegistryPath, StartupKind Kind);

/// <summary>
/// Heuristic discovery of portable/standalone apps from common directories.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class PortableSoftwareInventory
{
    private static readonly string[] CandidateRoots =
    [
        @"C:\Program Files",
        @"C:\Program Files (x86)",
        @"C:\PortableApps",
        @"D:\PortableApps",
    ];

    private static readonly HashSet<string> SkippedFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "WindowsApps", "Common Files", "Windows Kits", "dotnet", "Microsoft.NET", "ModifiableWindowsApps",
        "Reference Assemblies", "MSBuild", "Internet Explorer", "Windows Defender", "Windows Mail",
        "Windows Media Player", "Windows NT", "Windows Photo Viewer", "Windows Portable Devices",
        "Windows Sidebar", "WindowsPowerShell", "Microsoft", "Google", "Mozilla Firefox", "Mozilla Maintenance Service",
    };

    public IReadOnlyList<SoftwareEntry> Scan(IEnumerable<string> knownNames, int max = 100, CancellationToken cancellationToken = default)
    {
        var known = knownNames
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Select(n => n.Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var results = new Dictionary<string, SoftwareEntry>(StringComparer.OrdinalIgnoreCase);

        foreach (var root in CandidateRoots)
        {
            if (!Directory.Exists(root))
            {
                continue;
            }

            List<string> directories;
            try
            {
                directories = Directory.EnumerateDirectories(root).ToList();
            }
            catch
            {
                continue;
            }

            foreach (var dir in directories)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (results.Count >= max)
                {
                    return results.Values.OrderBy(e => e.DisplayName).ToList();
                }

                var name = Path.GetFileName(dir);
                if (known.Contains(name) || SkippedFolders.Contains(name))
                {
                    continue;
                }

                try
                {
                    if (new DirectoryInfo(dir).Attributes.HasFlag(FileAttributes.ReparsePoint))
                    {
                        continue;
                    }

                    // Portable apps often have main exe without uninstall entry
                    var exes = Directory.GetFiles(dir, "*.exe", SearchOption.TopDirectoryOnly);
                    if (exes.Length == 0 || exes.Length > 30)
                    {
                        continue;
                    }

                    var main = exes.FirstOrDefault(e =>
                    {
                        var n = Path.GetFileNameWithoutExtension(e);
                        return n.Contains(name.Replace(" ", string.Empty), StringComparison.OrdinalIgnoreCase)
                               || name.Contains(n, StringComparison.OrdinalIgnoreCase);
                    }) ?? exes[0];

                    results[dir] = new SoftwareEntry(
                        Id: $"portable:{dir}",
                        DisplayName: name,
                        Publisher: null,
                        Version: TryProductVersion(main),
                        Source: SoftwareSource.Portable,
                        InstallLocation: dir,
                        UninstallString: null,
                        EstimatedSize: EstimateSize(dir),
                        RiskTags: ["Portable", "Heuristic"],
                        CanSilentUninstall: false,
                        IsSystem: false);
                }
                catch
                {
                    // skip inaccessible or malformed app folders
                }
            }
        }

        return results.Values.OrderBy(e => e.DisplayName).ToList();
    }

    private static string? TryProductVersion(string path)
    {
        try
        {
            return System.Diagnostics.FileVersionInfo.GetVersionInfo(path).ProductVersion;
        }
        catch
        {
            return null;
        }
    }

    private static long EstimateSize(string dir)
    {
        try
        {
            var option = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.System | FileAttributes.ReparsePoint,
            };
            return Directory.EnumerateFiles(dir, "*", option)
                .Take(2000)
                .Sum(f => new FileInfo(f).Length);
        }
        catch
        {
            return 0;
        }
    }
}