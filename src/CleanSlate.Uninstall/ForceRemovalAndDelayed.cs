using System.Runtime.Versioning;
using System.Text.RegularExpressions;
using CleanSlate.Core;
using CleanSlate.Safety;
using Microsoft.Win32;

namespace CleanSlate.Uninstall;

/// <summary>
/// Force-removal wizard: traces leftovers for an app from a path/shortcut/name without running uninstaller.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class ForceRemovalPlanner
{
    private static readonly HashSet<string> UnsafeFolderHints = new(StringComparer.OrdinalIgnoreCase)
    {
        "Temp", "Tmp", "Programs", "Common Files", "Packages", "Microsoft", "Windows", "Google", "Apple", "Adobe",
        "Mozilla", "JetBrains", "NVIDIA", "NVIDIA Corporation", "Intel", "AMD", "Realtek", "Oracle", "Docker",
        "GitHub", "Valve", "Tencent", "Alibaba", "Baidu", "ByteDance", "Xiaomi", "Huawei", "Samsung",
        "Logitech", "Dell", "HP", "Lenovo", "ASUS", "Steam",
    };

    public ForceRemovalPlan Build(string nameOrPath, IEnumerable<string> extraHints, CancellationToken cancellationToken = default)
    {
        var hints = new List<string>();
        if (!string.IsNullOrWhiteSpace(nameOrPath))
        {
            var trimmed = nameOrPath.Trim().TrimEnd('\\', '/');
            var withoutExt = Path.GetFileNameWithoutExtension(trimmed);
            var withExt = Path.GetFileName(trimmed);
            if (IsSafeHint(withoutExt))
            {
                hints.Add(withoutExt);
            }

            if (IsSafeHint(withExt))
            {
                hints.Add(withExt);
            }
        }

        hints.AddRange(extraHints.Where(IsSafeHint).Select(h => h.Trim()));
        hints = hints.Distinct(StringComparer.OrdinalIgnoreCase).Where(h => h.Length >= 3).ToList();

        var targets = new List<ForceRemovalTarget>();

        // File system roots
        foreach (var root in new[]
                 {
                     Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                     Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                     Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                     Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                     Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                 })
        {
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
            {
                continue;
            }

            foreach (var hint in hints)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (UnsafeFolderHints.Contains(hint))
                {
                    continue;
                }

                var dir = Path.Combine(root, hint);
                try
                {
                    if (Directory.Exists(dir) && !new DirectoryInfo(dir).Attributes.HasFlag(FileAttributes.ReparsePoint))
                    {
                        targets.Add(new ForceRemovalTarget(ForceRemovalKind.Folder, dir, hint));
                    }
                }
                catch
                {
                    // skip inaccessible directory
                }

                var file = Path.Combine(root, hint + ".log");
                if (File.Exists(file))
                {
                    targets.Add(new ForceRemovalTarget(ForceRemovalKind.File, file, hint));
                }
            }
        }

        // Registry Software keys (per-product keys only; never whole vendor/system containers)
        foreach (var hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
        {
            foreach (var softPath in new[] { "SOFTWARE", @"SOFTWARE\WOW6432Node" })
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    using var soft = hive.OpenSubKey(softPath);
                    if (soft is null)
                    {
                        continue;
                    }

                    foreach (var vendor in soft.GetSubKeyNames())
                    {
                        foreach (var hint in hints)
                        {
                            // Issue 009: exact or word-boundary only (avoid substring false positives)
                            if (!IsNameMatch(vendor, hint))
                            {
                                continue;
                            }

                            var rawPath = $"{hive.Name}\\{softPath}\\{vendor}";
                            var normalized = RegistryPathGuard.Normalize(rawPath);
                            if (RegistryPathGuard.IsProtected(normalized))
                            {
                                continue;
                            }

                            targets.Add(new ForceRemovalTarget(ForceRemovalKind.RegistryKey, normalized, hint));
                        }
                    }
                }
                catch
                {
                    // skip inaccessible registry root
                }
            }
        }

        // Uninstall entries (HKLM/HKCU, 64-bit and WOW6432Node) whose display name matches
        foreach (var (hive, basePath) in new[]
                 {
                     (Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"),
                     (Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall"),
                     (Registry.CurrentUser, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"),
                 })
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using var uninstall = hive.OpenSubKey(basePath);
                if (uninstall is null)
                {
                    continue;
                }

                var hiveShort = ReferenceEquals(hive, Registry.LocalMachine) ? "HKLM" : "HKCU";
                foreach (var sub in uninstall.GetSubKeyNames())
                {
                    try
                    {
                        using var key = uninstall.OpenSubKey(sub);
                        var display = key?.GetValue("DisplayName") as string;
                        if (string.IsNullOrWhiteSpace(display))
                        {
                            continue;
                        }

                        if (hints.Any(h => IsNameMatch(display, h)))
                        {
                            targets.Add(new ForceRemovalTarget(
                                ForceRemovalKind.UninstallEntry,
                                $@"{hiveShort}\{basePath}\{sub}",
                                display));
                        }
                    }
                    catch
                    {
                        // skip unreadable uninstall entry
                    }
                }
            }
            catch
            {
                // skip inaccessible uninstall root
            }
        }

        return new ForceRemovalPlan(
            Query: nameOrPath,
            Hints: hints,
            Targets: targets.DistinctBy(t => t.Path, StringComparer.OrdinalIgnoreCase).ToList());
    }

    private static bool IsSafeHint(string? hint)
    {
        if (string.IsNullOrWhiteSpace(hint))
        {
            return false;
        }

        var h = hint.Trim();
        if (h is "." or "..")
        {
            return false;
        }

        return h.IndexOfAny(['\\', '/', ':', '*', '?', '"', '<', '>', '|']) < 0;
    }

    private static bool IsNameMatch(string value, string hint)
    {
        if (string.IsNullOrWhiteSpace(value) || string.IsNullOrWhiteSpace(hint))
        {
            return false;
        }

        if (value.Equals(hint, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return Regex.IsMatch(
            value,
            "\\b" + Regex.Escape(hint) + "\\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }
}

public enum ForceRemovalKind
{
    Folder,
    File,
    RegistryKey,
    UninstallEntry,
}

public sealed record ForceRemovalTarget(ForceRemovalKind Kind, string Path, string Hint);

public sealed record ForceRemovalPlan(string Query, IReadOnlyList<string> Hints, IReadOnlyList<ForceRemovalTarget> Targets);

/// <summary>
/// Schedules deletion of locked files on next reboot via PendingFileRenameOperations.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class DelayedFileDeleter
{
    private readonly PathSafetyPolicy _policy = new();

    public bool ScheduleDelete(string path, bool isFolder = false)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return false;
            }

            var trimmed = path.Trim();
            if (!Path.IsPathFullyQualified(trimmed) || trimmed.StartsWith(@"\\", StringComparison.Ordinal))
            {
                return false;
            }

            var normalized = Path.GetFullPath(trimmed);
            if (!_policy.IsDeletionAllowed(normalized))
            {
                return false;
            }

            if (!File.Exists(normalized) && !Directory.Exists(normalized))
            {
                return false;
            }

            // Mark delete-on-reboot for files; folders need children first
            if (isFolder && Directory.Exists(normalized))
            {
                var info = new DirectoryInfo(normalized);
                if (info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    return false;
                }

                var any = false;
                var options = new EnumerationOptions
                {
                    RecurseSubdirectories = true,
                    IgnoreInaccessible = true,
                    AttributesToSkip = FileAttributes.ReparsePoint,
                };
                foreach (var file in Directory.EnumerateFiles(normalized, "*", options))
                {
                    any |= ScheduleFile(file);
                }

                return any;
            }

            if (isFolder)
            {
                return false;
            }

            return ScheduleFile(normalized);
        }
        catch
        {
            return false;
        }
    }

    public IReadOnlyList<string> ListPending()
    {
        var list = new List<string>();
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Session Manager");
            var value = key?.GetValue("PendingFileRenameOperations") as string[];
            if (value is not null)
            {
                list.AddRange(value.Where(v => !string.IsNullOrWhiteSpace(v)));
            }
        }
        catch
        {
            // ignore
        }

        return list;
    }

    private static bool ScheduleFile(string path)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Control\Session Manager",
                writable: true);
            if (key is null)
            {
                return false;
            }

            var existing = key.GetValue("PendingFileRenameOperations") as string[] ?? [];
            // REG_MULTI_SZ pairs: source = \??\C:\path , dest = "" (empty) means delete on reboot.
            // Do NOT embed '\0' in entries — MultiString already null-separates.
            var src = @"\??\" + path.TrimEnd('\\');
            var dst = string.Empty;

            for (var i = 0; i < existing.Length - 1; i += 2)
            {
                if (existing[i].Equals(src, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            var next = existing.Concat(new[] { src, dst }).ToArray();
            key.SetValue("PendingFileRenameOperations", next, RegistryValueKind.MultiString);
            return true;
        }
        catch
        {
            return false;
        }
    }
}