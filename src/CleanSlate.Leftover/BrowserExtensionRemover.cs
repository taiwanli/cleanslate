using CleanSlate.Safety;

namespace CleanSlate.Leftover;

/// <summary>
/// Disables or removes browser extensions (Chromium folder-based; Firefox best-effort).
/// </summary>
public sealed class BrowserExtensionRemover
{
    private const string DisabledSuffix = ".disabled-cleanslate";

    private static readonly string[] ChromiumUserDataRoots =
    [
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Google", "Chrome", "User Data"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "Edge", "User Data"),
    ];

    public ExtensionActionResult DisableChromium(string installPath)
    {
        try
        {
            if (!TryNormalizeExtensionPath(installPath, allowDisabled: false, out var enabled, out var error))
            {
                return ExtensionActionResult.Fail(installPath ?? string.Empty, "E_PATH", error);
            }

            if (!Directory.Exists(enabled))
            {
                var alreadyDisabled = enabled + DisabledSuffix;
                if (Directory.Exists(alreadyDisabled))
                {
                    return ExtensionActionResult.FromOk(enabled, "Already disabled");
                }

                return ExtensionActionResult.Fail(installPath, "E_NOT_FOUND");
            }

            var disabled = enabled + DisabledSuffix;
            if (Directory.Exists(disabled))
            {
                return ExtensionActionResult.Fail(installPath, "E_TARGET_EXISTS", "Disabled copy already exists.");
            }

            Directory.Move(enabled, disabled);
            return ExtensionActionResult.FromOk(enabled, "Disabled (folder renamed)");
        }
        catch (Exception ex)
        {
            return ExtensionActionResult.Fail(installPath, "E_DISABLE", ex.Message);
        }
    }

    public ExtensionActionResult EnableChromium(string installPath)
    {
        try
        {
            if (!TryNormalizeExtensionPath(installPath, allowDisabled: true, out var enabled, out var error))
            {
                return ExtensionActionResult.Fail(installPath ?? string.Empty, "E_PATH", error);
            }

            var disabled = enabled + DisabledSuffix;
            if (!Directory.Exists(disabled))
            {
                if (Directory.Exists(enabled))
                {
                    return ExtensionActionResult.FromOk(enabled, "Already enabled");
                }

                return ExtensionActionResult.Fail(installPath, "E_NOT_FOUND");
            }

            if (Directory.Exists(enabled))
            {
                return ExtensionActionResult.Fail(installPath, "E_TARGET_EXISTS", "Enabled copy already exists.");
            }

            Directory.Move(disabled, enabled);
            return ExtensionActionResult.FromOk(enabled, "Enabled");
        }
        catch (Exception ex)
        {
            return ExtensionActionResult.Fail(installPath, "E_ENABLE", ex.Message);
        }
    }

    public ExtensionActionResult Remove(BrowserExtension extension) => Remove(extension, null);

    public ExtensionActionResult Remove(BrowserExtension extension, string? quarantineRoot)
    {
        if (string.IsNullOrWhiteSpace(extension.InstallPath))
        {
            return ExtensionActionResult.Fail(extension.Name, "E_PATH", "Extension path is missing.");
        }

        if (extension.Browser.Equals("Firefox", StringComparison.OrdinalIgnoreCase))
        {
            // Firefox manages extensions via extensions.json; do not delete profile dirs blindly.
            return ExtensionActionResult.Fail(extension.InstallPath, "E_FIREFOX_MANUAL",
                "Firefox extensions should be removed from about:addons");
        }

        try
        {
            if (!TryNormalizeExtensionPath(extension.InstallPath, allowDisabled: true, out var enabled, out var error))
            {
                return ExtensionActionResult.Fail(extension.InstallPath, "E_PATH", error);
            }

            var target = Directory.Exists(enabled + DisabledSuffix) && !Directory.Exists(enabled)
                ? enabled + DisabledSuffix
                : enabled;
            if (!Directory.Exists(target))
            {
                return ExtensionActionResult.Fail(extension.InstallPath, "E_NOT_FOUND");
            }

            var svc = new QuarantineService(quarantineRoot);
            var jobId = "ext-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss") + "-" + Guid.NewGuid().ToString("N")[..6];
            var result = svc.QuarantineFolder(target, jobId, "Browser extension removal");
            if (!result.Success)
            {
                return ExtensionActionResult.Fail(extension.InstallPath, result.ErrorCode ?? "E_REMOVE", result.ErrorMessage);
            }

            return ExtensionActionResult.FromOk(extension.InstallPath, "Quarantined (recoverable); job=" + jobId);
        }
        catch (Exception ex)
        {
            return ExtensionActionResult.Fail(extension.InstallPath, "E_REMOVE", ex.Message);
        }
    }

    internal static bool TryNormalizeExtensionPath(string? installPath, bool allowDisabled, out string enabled, out string error)
    {
        enabled = string.Empty;
        error = "Path is not a browser extension folder.";

        if (string.IsNullOrWhiteSpace(installPath))
        {
            return false;
        }

        string full;
        try
        {
            full = Path.GetFullPath(installPath.Trim()).TrimEnd('\\');
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }

        if (full.EndsWith(DisabledSuffix, StringComparison.OrdinalIgnoreCase))
        {
            if (!allowDisabled)
            {
                error = "Extension is already disabled.";
                return false;
            }

            full = full[..^DisabledSuffix.Length];
        }

        foreach (var root in ChromiumUserDataRoots)
        {
            var rootWithSep = Path.GetFullPath(root).TrimEnd('\\') + "\\";
            if (!full.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var rel = full[rootWithSep.Length..];
            var parts = rel.Split('\\');
            if (parts.Length == 3
                && (parts[0].Equals("Default", StringComparison.OrdinalIgnoreCase)
                    || parts[0].StartsWith("Profile", StringComparison.OrdinalIgnoreCase))
                && parts[1].Equals("Extensions", StringComparison.OrdinalIgnoreCase)
                && parts[2].Length > 0
                && parts[2] is not "." and not "..")
            {
                enabled = full;
                error = string.Empty;
                return true;
            }
        }

        return false;
    }
}

public sealed record ExtensionActionResult(bool Ok, string Path, string? Code, string? Message)
{
    public static ExtensionActionResult FromOk(string path, string message) => new(true, path, null, message);

    public static ExtensionActionResult Fail(string path, string code, string? message = null) =>
        new(false, path, code, message ?? code);
}