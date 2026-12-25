using System.Runtime.Versioning;
using System.ServiceProcess;
using CleanSlate.Core;
using CleanSlate.Safety;
using Microsoft.Win32;

namespace CleanSlate.Leftover;

/// <summary>
/// Scans service, scheduled task, and shortcut leftovers related to an uninstalled app.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class AdvancedLeftoverScanner
{
    private readonly PathSafetyPolicy _policy = new();

    public IReadOnlyList<LeftoverItem> ScanServices(IEnumerable<string> nameHints, CancellationToken cancellationToken = default)
    {
        var hints = NormalizeHints(nameHints);
        var items = new List<LeftoverItem>();
        if (hints.Count == 0)
        {
            return items;
        }

        try
        {
            foreach (var service in ServiceController.GetServices())
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var match = hints.FirstOrDefault(h =>
                        HintMatcher.IsWordMatch(service.ServiceName, h)
                        || HintMatcher.IsWordMatch(service.DisplayName, h));
                    if (match is null)
                    {
                        continue;
                    }

                    // Never offer services that ship with Windows.
                    if (IsWindowsService(service.ServiceName))
                    {
                        continue;
                    }

                    items.Add(new LeftoverItem(
                        Id: $"svc:{service.ServiceName}",
                        Kind: LeftoverKind.Service,
                        PathOrKey: service.ServiceName,
                        MatchReason: $"Service name matches '{match}'",
                        Confidence: 80,
                        Risk: RiskLevel.High,
                        DefaultSelected: false,
                        Recoverable: Recoverability.None));
                }
                finally
                {
                    service.Dispose();
                }
            }
        }
        catch
        {
            // Service enumeration may fail without elevation
        }

        return items;
    }

    public IReadOnlyList<LeftoverItem> ScanScheduledTasks(IEnumerable<string> nameHints, CancellationToken cancellationToken = default)
    {
        var hints = NormalizeHints(nameHints);
        var items = new List<LeftoverItem>();
        if (hints.Count == 0)
        {
            return items;
        }

        var taskRoots = new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "Tasks"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Microsoft", "Windows", "Tasks"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Microsoft", "Windows", "Tasks"),
        };

        foreach (var root in taskRoots.Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            List<string> files;
            try
            {
                files = Directory.EnumerateFiles(root, "*", new EnumerationOptions
                {
                    RecurseSubdirectories = true,
                    IgnoreInaccessible = true,
                    AttributesToSkip = FileAttributes.System | FileAttributes.ReparsePoint,
                }).ToList();
            }
            catch
            {
                continue;
            }

            foreach (var file in files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var rel = Path.GetRelativePath(root, file);
                if (rel.StartsWith(@"Microsoft\Windows\", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var name = Path.GetFileNameWithoutExtension(file);
                var match = hints.FirstOrDefault(h => HintMatcher.IsWordMatch(name, h));
                if (match is null)
                {
                    continue;
                }

                var protection = _policy.GetProtection(file);
                items.Add(new LeftoverItem(
                    Id: $"task:{file}",
                    Kind: LeftoverKind.Task,
                    PathOrKey: file,
                    MatchReason: $"Task name matches '{match}'",
                    Confidence: 75,
                    Risk: protection == PathProtectionLevel.Protected ? RiskLevel.Protected : RiskLevel.Medium,
                    DefaultSelected: false,
                    Recoverable: protection == PathProtectionLevel.Protected
                        ? Recoverability.None
                        : Recoverability.Quarantine));
            }
        }

        return items;
    }

    public IReadOnlyList<LeftoverItem> ScanShortcuts(IEnumerable<string> nameHints, CancellationToken cancellationToken = default)
    {
        var hints = NormalizeHints(nameHints);
        var items = new List<LeftoverItem>();
        if (hints.Count == 0)
        {
            return items;
        }

        var roots = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu),
            Environment.GetFolderPath(Environment.SpecialFolder.StartMenu),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory),
            Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
        };

        foreach (var root in roots.Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            List<string> files;
            try
            {
                files = Directory.EnumerateFiles(root, "*.lnk", new EnumerationOptions
                {
                    RecurseSubdirectories = true,
                    IgnoreInaccessible = true,
                    MaxRecursionDepth = 3,
                    AttributesToSkip = FileAttributes.System | FileAttributes.ReparsePoint,
                }).ToList();
            }
            catch
            {
                continue;
            }

            foreach (var file in files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var name = Path.GetFileNameWithoutExtension(file);
                var match = hints.FirstOrDefault(h => HintMatcher.IsWordMatch(name, h));
                if (match is null)
                {
                    continue;
                }

                var confidence = 85;
                var risk = _policy.EvaluateRisk(file, LeftoverKind.Shortcut, confidence);
                var protection = _policy.GetProtection(file);
                items.Add(new LeftoverItem(
                    Id: $"lnk:{file}",
                    Kind: LeftoverKind.Shortcut,
                    PathOrKey: file,
                    MatchReason: $"Shortcut name matches '{match}'",
                    Confidence: confidence,
                    Risk: risk,
                    DefaultSelected: _policy.CanDefaultSelect(risk, confidence),
                    Recoverable: protection == PathProtectionLevel.Protected
                        ? Recoverability.None
                        : Recoverability.Quarantine));
            }
        }

        return items;
    }

    public IReadOnlyList<LeftoverItem> ScanAllAdvanced(IEnumerable<string> nameHints, CancellationToken cancellationToken = default)
    {
        return ScanServices(nameHints, cancellationToken)
            .Concat(ScanScheduledTasks(nameHints, cancellationToken))
            .Concat(ScanShortcuts(nameHints, cancellationToken))
            .ToList();
    }

    private static bool IsWindowsService(string serviceName)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Services\" + serviceName);
            var imagePath = key?.GetValue("ImagePath") as string ?? string.Empty;
            if (string.IsNullOrWhiteSpace(imagePath))
            {
                return true;
            }

            var expanded = Environment.ExpandEnvironmentVariables(imagePath).Trim().Trim('"');
            return expanded.StartsWith(@"C:\Windows\", StringComparison.OrdinalIgnoreCase)
                || expanded.StartsWith(@"\SystemRoot\", StringComparison.OrdinalIgnoreCase)
                || expanded.StartsWith(@"system32\", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return true;
        }
    }

    private static IReadOnlyList<string> NormalizeHints(IEnumerable<string> nameHints) =>
        nameHints
            .Where(h => !string.IsNullOrWhiteSpace(h))
            .Select(h => h.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
}

/// <summary>
/// Scans registry leftovers under HKCU/HKLM Software vendor/product keys.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class RegistryLeftoverScanner
{
    private static readonly string[] Roots =
    [
        @"SOFTWARE",
        @"SOFTWARE\WOW6432Node",
    ];

    public IReadOnlyList<LeftoverItem> Scan(IEnumerable<string> nameHints, int maxItems = 200, CancellationToken cancellationToken = default)
    {
        var hints = nameHints
            .Where(h => !string.IsNullOrWhiteSpace(h))
            .Select(h => h.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var items = new List<LeftoverItem>();
        if (hints.Count == 0)
        {
            return items;
        }

        foreach (var hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
        {
            foreach (var rootPath in Roots)
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var root = hive.OpenSubKey(rootPath);
                if (root is null)
                {
                    continue;
                }

                string[] vendors;
                try
                {
                    vendors = root.GetSubKeyNames();
                }
                catch
                {
                    continue;
                }

                foreach (var vendor in vendors)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (items.Count >= maxItems)
                    {
                        return items;
                    }

                    var vendorKeyPath = $"{hive.Name}\\{rootPath}\\{vendor}";
                    if (IsSystemContainer(vendor))
                    {
                        continue;
                    }

                    try
                    {
                        using var vendorKey = root.OpenSubKey(vendor);
                        if (vendorKey is null)
                        {
                            continue;
                        }

                        var products = vendorKey.GetSubKeyNames();
                        var vendorMatch = hints.FirstOrDefault(h => HintMatcher.IsWordMatch(vendor, h));
                        var addedProduct = false;

                        foreach (var product in products)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            var productKeyPath = $"{vendorKeyPath}\\{product}";
                            if (RegistryPathGuard.IsProtected(productKeyPath))
                            {
                                continue;
                            }

                            var productMatch = hints.FirstOrDefault(h => HintMatcher.IsWordMatch(product, h));
                            if (productMatch is null)
                            {
                                continue;
                            }

                            items.Add(CreateRegistryItem(hive.Name, productKeyPath, $"Product key matches '{productMatch}'", 90));
                            addedProduct = true;
                            if (items.Count >= maxItems)
                            {
                                return items;
                            }
                        }

                        if (!addedProduct && vendorMatch is not null && !RegistryPathGuard.IsProtected(vendorKeyPath))
                        {
                            // Single-app key with settings subkeys (e.g. HKCU\Software\WinRAR).
                            items.Add(CreateRegistryItem(hive.Name, vendorKeyPath, $"Key name matches '{vendorMatch}'", 85));
                        }
                    }
                    catch
                    {
                        // skip unreadable keys
                    }
                }
            }
        }

        return items;
    }

    private static bool IsSystemContainer(string vendor) =>
        vendor.Equals("Microsoft", StringComparison.OrdinalIgnoreCase)
        || vendor.Equals("Classes", StringComparison.OrdinalIgnoreCase)
        || vendor.Equals("Policies", StringComparison.OrdinalIgnoreCase)
        || vendor.Equals("Clients", StringComparison.OrdinalIgnoreCase)
        || vendor.Equals("RegisteredApplications", StringComparison.OrdinalIgnoreCase)
        || vendor.Equals("Windows", StringComparison.OrdinalIgnoreCase);

    private static LeftoverItem CreateRegistryItem(string hiveName, string keyPath, string reason, int confidence) =>
        new(
            Id: $"reg:{keyPath}",
            Kind: LeftoverKind.Registry,
            PathOrKey: keyPath,
            MatchReason: reason,
            Confidence: confidence,
            Risk: RiskLevel.Medium,
            DefaultSelected: false,
            Recoverable: Recoverability.None);
}