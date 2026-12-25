using System.Runtime.Versioning;
using System.ServiceProcess;
using CleanSlate.Core;
using Microsoft.Win32;

namespace CleanSlate.Leftover;

/// <summary>
/// Scans COM registration, firewall rules, and environment variables related to an app.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class ComFirewallEnvScanner
{
    private static readonly string[] ComRoots =
    [
        @"SOFTWARE\Classes\CLSID",
        @"SOFTWARE\WOW6432Node\Classes\CLSID",
    ];

    private static readonly HashSet<string> CriticalEnvironmentVariables = new(StringComparer.OrdinalIgnoreCase)
    {
        "PATH", "PATHEXT", "TEMP", "TMP", "USERPROFILE", "USERNAME", "USERDOMAIN", "HOMEDRIVE", "HOMEPATH",
        "APPDATA", "LOCALAPPDATA", "PROGRAMFILES", "PROGRAMFILES(X86)", "PROGRAMW6432", "PROGRAMDATA",
        "SYSTEMROOT", "WINDIR", "COMSPEC", "OS", "PROCESSOR_ARCHITECTURE", "NUMBER_OF_PROCESSORS",
        "PUBLIC", "ALLUSERSPROFILE", "COMPUTERNAME", "LOGONSERVER", "SESSIONNAME", "PSMODULEPATH",
        "COMMONPROGRAMFILES", "COMMONPROGRAMFILES(X86)", "COMMONPROGRAMW6432", "DRIVERDATA",
    };

    public IReadOnlyList<LeftoverItem> ScanCom(IEnumerable<string> nameHints, int max = 80, CancellationToken ct = default)
    {
        var hints = Normalize(nameHints);
        var items = new List<LeftoverItem>();
        if (hints.Count == 0)
        {
            return items;
        }

        foreach (var hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
        {
            foreach (var rootPath in ComRoots)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    using var root = hive.OpenSubKey(rootPath);
                    if (root is null)
                    {
                        continue;
                    }

                    foreach (var clsid in root.GetSubKeyNames())
                    {
                        ct.ThrowIfCancellationRequested();
                        try
                        {
                            using var key = root.OpenSubKey(clsid);
                            if (key is null)
                            {
                                continue;
                            }

                            var name = key.GetValue(null) as string ?? string.Empty;
                            string? server = null;
                            using (var inproc = key.OpenSubKey("InprocServer32"))
                            {
                                server = inproc?.GetValue(null) as string;
                            }

                            if (string.IsNullOrWhiteSpace(server))
                            {
                                using var local = key.OpenSubKey("LocalServer32");
                                server = local?.GetValue(null) as string;
                            }

                            if (string.IsNullOrWhiteSpace(server))
                            {
                                continue;
                            }

                            var expandedServer = ExtractExecutablePath(server);
                            if (expandedServer.StartsWith(@"C:\Windows\", StringComparison.OrdinalIgnoreCase))
                            {
                                continue;
                            }

                            var serverName = Path.GetFileNameWithoutExtension(expandedServer);
                            var match = hints.FirstOrDefault(h =>
                                HintMatcher.IsWordMatch(name, h)
                                || HintMatcher.IsWordMatch(serverName, h));
                            if (match is null)
                            {
                                continue;
                            }

                            var keyPath = $"{hive.Name}\\{rootPath}\\{clsid}";
                            if (RegistryPathGuard.IsProtected(keyPath))
                            {
                                continue;
                            }

                            items.Add(new LeftoverItem(
                                Id: $"com:{keyPath}",
                                Kind: LeftoverKind.Com,
                                PathOrKey: keyPath,
                                MatchReason: $"COM registration matches '{match}'",
                                Confidence: 70,
                                Risk: RiskLevel.High,
                                DefaultSelected: false,
                                Recoverable: Recoverability.None));

                            if (items.Count >= max)
                            {
                                return items;
                            }
                        }
                        catch
                        {
                            // skip malformed COM entries
                        }
                    }
                }
                catch
                {
                    // skip inaccessible roots
                }
            }
        }

        return items;
    }

    public IReadOnlyList<LeftoverItem> ScanFirewall(IEnumerable<string> nameHints, int max = 40, CancellationToken ct = default)
    {
        var hints = Normalize(nameHints);
        var items = new List<LeftoverItem>();
        var rulePath = @"SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters\FirewallPolicy\FirewallRules";
        if (hints.Count == 0)
        {
            return items;
        }

        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(rulePath);
            if (key is null)
            {
                return items;
            }

            foreach (var valueName in key.GetValueNames())
            {
                ct.ThrowIfCancellationRequested();
                var data = key.GetValue(valueName) as string;
                if (string.IsNullOrWhiteSpace(data))
                {
                    continue;
                }

                var ruleName = ExtractField(data, "Name");
                if (string.IsNullOrWhiteSpace(ruleName) || ruleName.StartsWith('@'))
                {
                    continue;
                }

                var appPath = ExtractField(data, "App");
                var appName = string.IsNullOrWhiteSpace(appPath)
                    ? string.Empty
                    : Path.GetFileNameWithoutExtension(appPath.Trim('"'));

                var match = hints.FirstOrDefault(h =>
                    HintMatcher.IsWordMatch(ruleName, h) || HintMatcher.IsWordMatch(appName, h));
                if (match is null)
                {
                    continue;
                }

                items.Add(new LeftoverItem(
                    Id: $"fw:{valueName}",
                    Kind: LeftoverKind.Other,
                    PathOrKey: valueName,
                    MatchReason: $"Firewall rule '{ruleName}' matches '{match}'",
                    Confidence: 65,
                    Risk: RiskLevel.High,
                    DefaultSelected: false,
                    Recoverable: Recoverability.None));

                if (items.Count >= max)
                {
                    break;
                }
            }
        }
        catch
        {
            // may need elevation
        }

        return items;
    }

    public IReadOnlyList<LeftoverItem> ScanEnvironmentVariables(IEnumerable<string> nameHints, int max = 40, CancellationToken ct = default)
    {
        var hints = Normalize(nameHints);
        var items = new List<LeftoverItem>();
        if (hints.Count == 0)
        {
            return items;
        }

        foreach (var scope in new[] { EnvironmentVariableTarget.User, EnvironmentVariableTarget.Machine })
        {
            ct.ThrowIfCancellationRequested();
            System.Collections.IDictionary vars;
            try
            {
                vars = Environment.GetEnvironmentVariables(scope);
            }
            catch
            {
                continue;
            }

            foreach (System.Collections.DictionaryEntry entry in vars)
            {
                var name = entry.Key?.ToString() ?? string.Empty;
                if (CriticalEnvironmentVariables.Contains(name))
                {
                    continue;
                }

                var match = hints.FirstOrDefault(h => HintMatcher.IsWordMatch(name, h));
                if (match is null)
                {
                    continue;
                }

                items.Add(new LeftoverItem(
                    Id: $"env:{scope}:{name}",
                    Kind: LeftoverKind.Other,
                    PathOrKey: $"{scope}:{name}",
                    MatchReason: $"Environment variable name matches '{match}'",
                    Confidence: 75,
                    Risk: RiskLevel.High,
                    DefaultSelected: false,
                    Recoverable: Recoverability.None));

                if (items.Count >= max)
                {
                    return items;
                }
            }
        }

        return items;
    }

    public IReadOnlyList<LeftoverItem> ScanAll(IEnumerable<string> nameHints, CancellationToken ct = default) =>
        ScanCom(nameHints, ct: ct)
            .Concat(ScanFirewall(nameHints, ct: ct))
            .Concat(ScanEnvironmentVariables(nameHints, ct: ct))
            .ToList();

    private static string ExtractExecutablePath(string server)
    {
        var s = server.Trim();
        string raw;
        if (s.StartsWith('"'))
        {
            var end = s.IndexOf('"', 1);
            raw = end > 1 ? s[1..end] : s.Trim('"');
        }
        else
        {
            var exeIdx = s.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
            raw = exeIdx > 0 ? s[..(exeIdx + 4)] : s.Split(' ')[0];
        }

        return Environment.ExpandEnvironmentVariables(raw).Trim().Trim('"');
    }

    private static string ExtractField(string data, string fieldName)
    {
        var prefix = fieldName + "=";
        foreach (var part in data.Split('|'))
        {
            if (part.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return part[prefix.Length..].Trim();
            }
        }

        return string.Empty;
    }

    private static IReadOnlyList<string> Normalize(IEnumerable<string> nameHints) =>
        nameHints.Where(h => !string.IsNullOrWhiteSpace(h)).Select(h => h.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
}

/// <summary>
/// Service stop / disable / restore via ServiceController (delete needs elevated helper).
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class ServiceCleanup
{
    private static readonly HashSet<string> CriticalServices = new(StringComparer.OrdinalIgnoreCase)
    {
        "RpcSs", "RpcEptMapper", "DcomLaunch", "LSM", "SamSs", "Schedule", "EventLog", "Winmgmt",
        "PlugPlay", "Power", "ProfSvc", "UserManager", "gpsvc", "lsass", "services", "csrss",
        "smss", "wininit", "winlogon", "System", "TrustedInstaller", "BFE", "MpsSvc", "Dhcp",
        "Dnscache", "nsi", "AudioSrv", "Audiosrv", "LanmanWorkstation", "WlanSvc", "wscsvc",
        "SecurityHealthService", "BrokerInfrastructure", "CoreMessagingRegistrar",
    };

    public bool IsProtected(string serviceName) => IsProtectedService(serviceName);

    public ServiceActionResult Stop(string serviceName)
    {
        if (!IsValidServiceName(serviceName))
        {
            return ServiceActionResult.Fail(serviceName ?? string.Empty, "E_NAME", "Invalid service name");
        }

        if (IsProtectedService(serviceName))
        {
            return ServiceActionResult.Fail(serviceName, "E_PROTECTED", "System service is protected");
        }

        try
        {
            using var sc = new ServiceController(serviceName);
            if (sc.Status == ServiceControllerStatus.Stopped)
            {
                return ServiceActionResult.FromOk(serviceName, "Already stopped");
            }

            sc.Stop();
            sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(15));
            return ServiceActionResult.FromOk(serviceName, "Stopped");
        }
        catch (Exception ex)
        {
            return ServiceActionResult.Fail(serviceName, "E_STOP", ex.Message);
        }
    }

    public ServiceActionResult Disable(string serviceName) => Disable(serviceName, out _);

    public ServiceActionResult Disable(string serviceName, out int? originalStart)
    {
        originalStart = null;
        if (!IsValidServiceName(serviceName))
        {
            return ServiceActionResult.Fail(serviceName ?? string.Empty, "E_NAME", "Invalid service name");
        }

        if (IsProtectedService(serviceName))
        {
            return ServiceActionResult.Fail(serviceName, "E_PROTECTED", "System service is protected");
        }

        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(
                @$"SYSTEM\CurrentControlSet\Services\{serviceName}", writable: true);
            if (key is null)
            {
                return ServiceActionResult.Fail(serviceName, "E_NOT_FOUND", "Service key not found");
            }

            var original = key.GetValue("Start");
            originalStart = original is int value ? value : null;
            key.SetValue("Start", 4); // Disabled
            return ServiceActionResult.FromOk(serviceName, "Disabled; original Start=" + (original?.ToString() ?? "?"));
        }
        catch (Exception ex)
        {
            return ServiceActionResult.Fail(serviceName, "E_DISABLE", ex.Message);
        }
    }

    public ServiceActionResult RestoreStart(string serviceName, int originalStart)
    {
        if (!IsValidServiceName(serviceName))
        {
            return ServiceActionResult.Fail(serviceName ?? string.Empty, "E_NAME", "Invalid service name");
        }

        if (originalStart is < 0 or > 4)
        {
            return ServiceActionResult.Fail(serviceName, "E_VALUE", "Invalid start value");
        }

        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(
                @$"SYSTEM\CurrentControlSet\Services\{serviceName}", writable: true);
            if (key is null)
            {
                return ServiceActionResult.Fail(serviceName, "E_NOT_FOUND", "Service key not found");
            }

            key.SetValue("Start", originalStart);
            return ServiceActionResult.FromOk(serviceName, "Start restored to " + originalStart);
        }
        catch (Exception ex)
        {
            return ServiceActionResult.Fail(serviceName, "E_RESTORE", ex.Message);
        }
    }

    public static bool IsValidServiceName(string? serviceName) =>
        !string.IsNullOrWhiteSpace(serviceName)
        && serviceName.Length <= 256
        && serviceName.IndexOfAny(['\\', '/', '\0']) < 0
        && serviceName is not "." and not "..";

    private static bool IsProtectedService(string serviceName)
    {
        if (CriticalServices.Contains(serviceName))
        {
            return true;
        }

        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + serviceName);
            var imagePath = key?.GetValue("ImagePath") as string ?? string.Empty;
            var expanded = Environment.ExpandEnvironmentVariables(imagePath).Trim().Trim('"');
            return string.IsNullOrWhiteSpace(expanded)
                || expanded.StartsWith(@"C:\Windows\", StringComparison.OrdinalIgnoreCase)
                || expanded.StartsWith(@"\SystemRoot\", StringComparison.OrdinalIgnoreCase)
                || expanded.StartsWith(@"system32\", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return true;
        }
    }
}

public sealed record ServiceActionResult(bool Ok, string ServiceName, string? Code, string? Message)
{
    public static ServiceActionResult FromOk(string name, string message) => new(true, name, null, message);

    public static ServiceActionResult Fail(string name, string code, string message) => new(false, name, code, message);
}