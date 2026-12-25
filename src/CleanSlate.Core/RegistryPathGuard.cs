using System.Text.RegularExpressions;

namespace CleanSlate.Core;

/// <summary>
/// Normalizes registry key paths and decides which keys are safe to delete.
/// The rules are shared by the in-process safety policy and the elevated helper.
/// </summary>
public static class RegistryPathGuard
{
    private static readonly Regex ClsidKeyPattern = new(
        @"^(?:WOW6432Node\\)?Classes\\CLSID\\\{[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}\}(?:\\|$)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex UninstallEntryPattern = new(
        @"^(?:WOW6432Node\\)?(?:Microsoft\\)?Windows\\CurrentVersion\\Uninstall\\[^\\]+(?:\\|$)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    public static string Normalize(string? keyPath)
    {
        if (string.IsNullOrWhiteSpace(keyPath))
        {
            return string.Empty;
        }

        var k = keyPath.Trim().Replace('/', '\\');
        while (k.Contains(@"\\", StringComparison.Ordinal))
        {
            k = k.Replace(@"\\", @"\", StringComparison.Ordinal);
        }

        k = k.TrimEnd('\\');
        var idx = k.IndexOf('\\');
        var hiveRaw = idx < 0 ? k : k[..idx];
        var rest = idx < 0 ? string.Empty : k[(idx + 1)..];
        var hive = hiveRaw.ToUpperInvariant() switch
        {
            "HKCU" or "HKEY_CURRENT_USER" => "HKCU",
            "HKLM" or "HKEY_LOCAL_MACHINE" => "HKLM",
            "HKCR" or "HKEY_CLASSES_ROOT" => "HKCR",
            "HKU" or "HKEY_USERS" => "HKU",
            "HKCC" or "HKEY_CURRENT_CONFIG" => "HKCC",
            _ => hiveRaw.ToUpperInvariant(),
        };

        return rest.Length == 0 ? hive : hive + "\\" + rest;
    }

    public static bool TrySplitHive(string? keyPath, out string hive, out string subKey)
    {
        var normalized = Normalize(keyPath);
        var idx = normalized.IndexOf('\\');
        if (idx <= 0)
        {
            hive = normalized;
            subKey = string.Empty;
            return false;
        }

        hive = normalized[..idx];
        subKey = normalized[(idx + 1)..];
        return true;
    }

    public static bool IsSupportedHive(string hive) => hive is "HKLM" or "HKCU";

    /// <summary>
    /// True when the key is critical, too broad, or outside the supported hives and must never be deleted.
    /// </summary>
    public static bool IsProtected(string? keyPath)
    {
        var k = Normalize(keyPath);
        if (k.Length == 0)
        {
            return true;
        }

        if (!TrySplitHive(k, out var hive, out var rest) || !IsSupportedHive(hive) || rest.Length == 0)
        {
            return true;
        }

        // Uninstall entries and per-GUID COM registrations are the only keys allowed below otherwise protected trees.
        var sub = rest.StartsWith(@"SOFTWARE\", StringComparison.OrdinalIgnoreCase) ? rest[9..] : rest;
        if (UninstallEntryPattern.IsMatch(sub) || ClsidKeyPattern.IsMatch(sub))
        {
            return false;
        }

        // Hives and high-level containers.
        if (rest.Equals("SYSTEM", StringComparison.OrdinalIgnoreCase)
            || rest.StartsWith(@"SYSTEM\", StringComparison.OrdinalIgnoreCase)
            || rest.Equals("SAM", StringComparison.OrdinalIgnoreCase)
            || rest.StartsWith(@"SAM\", StringComparison.OrdinalIgnoreCase)
            || rest.Equals("SECURITY", StringComparison.OrdinalIgnoreCase)
            || rest.StartsWith(@"SECURITY\", StringComparison.OrdinalIgnoreCase)
            || rest.Equals("HARDWARE", StringComparison.OrdinalIgnoreCase)
            || rest.Equals("SOFTWARE", StringComparison.OrdinalIgnoreCase)
            || rest.Equals(@"SOFTWARE\Policies", StringComparison.OrdinalIgnoreCase)
            || rest.StartsWith(@"SOFTWARE\Policies\", StringComparison.OrdinalIgnoreCase)
            || rest.Equals(@"SOFTWARE\Classes", StringComparison.OrdinalIgnoreCase)
            || rest.StartsWith(@"SOFTWARE\Classes\", StringComparison.OrdinalIgnoreCase)
            || rest.Equals(@"SOFTWARE\WOW6432Node", StringComparison.OrdinalIgnoreCase)
            || rest.Equals(@"SOFTWARE\WOW6432Node\Classes", StringComparison.OrdinalIgnoreCase)
            || rest.StartsWith(@"SOFTWARE\WOW6432Node\Classes\", StringComparison.OrdinalIgnoreCase)
            || rest.Equals(@"SOFTWARE\WOW6432Node\Policies", StringComparison.OrdinalIgnoreCase)
            || rest.StartsWith(@"SOFTWARE\WOW6432Node\Policies\", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // Microsoft / Windows configuration trees (uninstall entries and CLSIDs already returned above).
        if (rest.Equals(@"SOFTWARE\Microsoft", StringComparison.OrdinalIgnoreCase)
            || rest.StartsWith(@"SOFTWARE\Microsoft\", StringComparison.OrdinalIgnoreCase)
            || rest.Equals(@"SOFTWARE\WOW6432Node\Microsoft", StringComparison.OrdinalIgnoreCase)
            || rest.StartsWith(@"SOFTWARE\WOW6432Node\Microsoft\", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // Single-level keys are usually a single app (e.g. HKCU\Software\WinRAR), but
        // well-known multi-product vendor containers must not be removed as a whole.
        var segments = rest.Split('\\');
        if (segments.Length < 2)
        {
            return true;
        }

        var offset = sub.StartsWith(@"WOW6432Node\", StringComparison.OrdinalIgnoreCase) ? 2 : 1;
        if (segments.Length <= offset)
        {
            return true;
        }

        if (segments.Length == offset + 1 && ProtectedVendorContainers.Contains(segments[offset]))
        {
            return true;
        }

        return false;
    }

    private static readonly HashSet<string> ProtectedVendorContainers = new(StringComparer.OrdinalIgnoreCase)
    {
        "Google", "Apple", "Adobe", "Mozilla", "JetBrains", "NVIDIA", "NVIDIA Corporation",
        "Intel", "AMD", "Realtek", "Oracle", "Docker", "GitHub", "Valve", "Epic Games",
        "Tencent", "Alibaba", "Baidu", "ByteDance", "Xiaomi", "Huawei", "Samsung",
        "Logitech", "Dell", "HP", "Lenovo", "ASUS", "Steam",
    };

    public static bool IsAllowed(string? keyPath) => !IsProtected(keyPath);
}