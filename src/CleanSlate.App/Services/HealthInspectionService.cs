using System.IO;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CleanSlate.Core;
using CleanSlate.Inventory;
using CleanSlate.Leftover;
using CleanSlate.Safety;

namespace CleanSlate.App.Services;

public enum HealthGrade
{
    Suggest,
    Info,
    Protected,
}

public sealed record HealthFinding(
    string Id,
    string Category,
    string Title,
    string Location,
    string Detail,
    HealthGrade Grade,
    string ReviewTarget)
{
    public string GradeText => Grade switch
    {
        HealthGrade.Suggest => "建议处理",
        HealthGrade.Info => "仅提示",
        HealthGrade.Protected => "受保护",
        _ => "仅提示",
    };

    public string DisplayText => $"[{GradeText}] {Category} · {Title} · {Location}";
}

public sealed record HealthStartupEntry(string Fingerprint, string Name, string Command, string Location);

public sealed record HealthSnapshot(
    DateTime Utc,
    int SoftwareCount,
    IReadOnlyList<HealthFinding> Findings,
    IReadOnlyList<HealthStartupEntry> Startups);

public sealed record HealthComparison(
    int NewCount,
    int ResolvedCount,
    int UnchangedCount,
    IReadOnlyList<HealthFinding> NewFindings,
    IReadOnlyList<HealthFinding> ResolvedFindings);

public sealed record HealthInspectionResult(
    bool Ok,
    bool Cancelled,
    HealthSnapshot? Snapshot,
    HealthComparison? Comparison,
    string Summary,
    string? Error = null);

public sealed record ShortcutInspectionInfo(string Name, string Path, string? TargetPath);

/// <summary>
/// Read-only health inspection 2.0. Builds a local snapshot, compares with the previous one,
/// and never deletes or modifies anything.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class HealthInspectionService
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    private readonly string _snapshotRoot;
    private readonly Func<CancellationToken, IReadOnlyList<OrphanCandidate>> _orphans;
    private readonly Func<CancellationToken, IReadOnlyList<LeftoverItem>> _leftovers;
    private readonly Func<CancellationToken, IReadOnlyList<ShortcutInspectionInfo>> _shortcuts;
    private readonly Func<CancellationToken, IReadOnlyList<StartupItem>> _startups;
    private readonly Func<CancellationToken, int> _softwareCount;
    private readonly PolicyWhitelist _policy;

    public HealthInspectionService(
        string? snapshotRoot = null,
        Func<CancellationToken, IReadOnlyList<OrphanCandidate>>? orphanProvider = null,
        Func<CancellationToken, IReadOnlyList<LeftoverItem>>? leftoverProvider = null,
        Func<CancellationToken, IReadOnlyList<ShortcutInspectionInfo>>? shortcutProvider = null,
        Func<CancellationToken, IReadOnlyList<StartupItem>>? startupProvider = null,
        Func<CancellationToken, int>? softwareCountProvider = null,
        PolicyWhitelist? policy = null)
    {
        _snapshotRoot = Path.GetFullPath(snapshotRoot ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "CleanSlate",
            "health"));
        _orphans = orphanProvider ?? DefaultOrphans;
        _leftovers = leftoverProvider ?? (_ => []);
        _shortcuts = shortcutProvider ?? DefaultShortcuts;
        _startups = startupProvider ?? (ct => new StartupItemInventory().Scan(ct));
        _softwareCount = softwareCountProvider ?? DefaultSoftwareCount;
        _policy = policy ?? PolicyWhitelist.Load();
    }

    public string SnapshotDirectory => _snapshotRoot;

    public Task<HealthInspectionResult> InspectAsync(CancellationToken ct = default, Action<string>? progress = null) =>
        Task.Run(() => Inspect(ct, progress), ct);

    public HealthInspectionResult Inspect(CancellationToken ct = default, Action<string>? progress = null)
    {
        try
        {
            progress?.Invoke("正在读取上次巡检快照…");
            ct.ThrowIfCancellationRequested();
            var previous = LoadLatest();
            var findings = new List<HealthFinding>();
            var pathPolicy = new PathSafetyPolicy();

            progress?.Invoke("正在检查孤儿项与残留…");
            ct.ThrowIfCancellationRequested();
            var orphans = _orphans(ct);
            foreach (var candidate in orphans)
            {
                ct.ThrowIfCancellationRequested();
                var protectedByPolicy = pathPolicy.GetProtection(candidate.Location) == PathProtectionLevel.Protected
                    || _policy.IsPathBlocked(candidate.Location)
                    || candidate.Risk == RiskLevel.Protected;
                var grade = protectedByPolicy
                    ? HealthGrade.Protected
                    : candidate.DefaultSelected ? HealthGrade.Suggest : HealthGrade.Info;
                var category = candidate.Kind == OrphanKind.BrokenUninstallEntry ? "新增孤儿项" : "新增残留";
                findings.Add(new HealthFinding(
                    "orphan:" + candidate.Id,
                    category,
                    candidate.DisplayName,
                    candidate.Location,
                    candidate.MatchReason + " · 置信度 " + candidate.Confidence,
                    grade,
                    "deep"));
            }

            ct.ThrowIfCancellationRequested();
            var leftovers = _leftovers(ct);
            foreach (var item in leftovers)
            {
                ct.ThrowIfCancellationRequested();
                var protectedByPolicy = item.Risk == RiskLevel.Protected
                    || !pathPolicy.IsDeletionAllowed(item.PathOrKey)
                    || _policy.IsPathBlocked(item.PathOrKey);
                var grade = protectedByPolicy
                    ? HealthGrade.Protected
                    : item.DefaultSelected ? HealthGrade.Suggest : HealthGrade.Info;
                findings.Add(new HealthFinding(
                    "leftover:" + item.Id,
                    "新增残留",
                    item.MatchReason,
                    item.PathOrKey,
                    item.Kind + " · 置信度 " + item.Confidence + (item.Evidence is null ? string.Empty : " · 证据 " + item.Evidence),
                    grade,
                    "deep"));
            }

            progress?.Invoke("正在检查快捷方式…");
            ct.ThrowIfCancellationRequested();
            foreach (var shortcut in _shortcuts(ct))
            {
                ct.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(shortcut.TargetPath))
                {
                    continue;
                }

                if (File.Exists(shortcut.TargetPath) || Directory.Exists(shortcut.TargetPath))
                {
                    continue;
                }

                var protectedByPolicy = _policy.IsPathBlocked(shortcut.Path)
                    || pathPolicy.GetProtection(shortcut.Path) == PathProtectionLevel.Protected;
                findings.Add(new HealthFinding(
                    "shortcut:" + shortcut.Path,
                    "失效快捷方式",
                    shortcut.Name,
                    shortcut.Path,
                    "目标不存在：" + shortcut.TargetPath,
                    protectedByPolicy ? HealthGrade.Protected : HealthGrade.Suggest,
                    "background"));
            }

            progress?.Invoke("正在对比启动项变化…");
            ct.ThrowIfCancellationRequested();
            var startupItems = _startups(ct);
            var startups = startupItems
                .Select(s => new HealthStartupEntry(
                    Hash(s.Name + "|" + s.Command + "|" + s.RegistryPath),
                    s.Name,
                    s.Command,
                    s.RegistryPath))
                .ToList();

            if (previous is not null)
            {
                var prevMap = previous.Startups.GroupBy(s => s.Fingerprint).ToDictionary(g => g.Key, g => g.First());
                var currMap = startups.GroupBy(s => s.Fingerprint).ToDictionary(g => g.Key, g => g.First());
                foreach (var pair in currMap)
                {
                    if (prevMap.ContainsKey(pair.Key))
                    {
                        continue;
                    }

                    var added = pair.Value;
                    findings.Add(new HealthFinding(
                        "startup:added:" + added.Fingerprint,
                        "启动项变化",
                        "新增启动项：" + added.Name,
                        added.Location,
                        added.Command,
                        HealthGrade.Info,
                        "background"));
                }

                foreach (var pair in prevMap)
                {
                    if (currMap.ContainsKey(pair.Key))
                    {
                        continue;
                    }

                    var removed = pair.Value;
                    findings.Add(new HealthFinding(
                        "startup:removed:" + removed.Fingerprint,
                        "启动项变化",
                        "启动项已移除：" + removed.Name,
                        removed.Location,
                        removed.Command,
                        HealthGrade.Info,
                        "background"));
                }
            }

            ct.ThrowIfCancellationRequested();
            var softwareCount = _softwareCount(ct);
            var snapshot = new HealthSnapshot(DateTime.UtcNow, softwareCount, findings, startups);
            var comparison = Compare(previous, snapshot);
            SaveSnapshot(snapshot);

            var suggest = findings.Count(f => f.Grade == HealthGrade.Suggest);
            var info = findings.Count(f => f.Grade == HealthGrade.Info);
            var prot = findings.Count(f => f.Grade == HealthGrade.Protected);
            var summary = findings.Count == 0
                ? "本次巡检未发现问题。"
                : $"发现 {findings.Count} 项：建议处理 {suggest} · 仅提示 {info} · 受保护 {prot}";
            if (comparison is not null)
            {
                summary += $"；较上次新增 {comparison.NewCount} 项，已消失 {comparison.ResolvedCount} 项";
            }

            return new HealthInspectionResult(true, false, snapshot, comparison, summary);
        }
        catch (OperationCanceledException)
        {
            return new HealthInspectionResult(false, true, null, null, "巡检已取消，未写入快照。");
        }
        catch (Exception ex)
        {
            return new HealthInspectionResult(false, false, null, null, "巡检失败：" + ex.Message, ex.Message);
        }
    }

    private static HealthComparison Compare(HealthSnapshot? previous, HealthSnapshot current)
    {
        if (previous is null)
        {
            return new HealthComparison(0, 0, current.Findings.Count, [], []);
        }

        var prevIds = previous.Findings.Select(f => f.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var currIds = current.Findings.Select(f => f.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var newFindings = current.Findings.Where(f => !prevIds.Contains(f.Id)).ToList();
        var resolved = previous.Findings.Where(f => !currIds.Contains(f.Id)).ToList();
        var unchanged = current.Findings.Count(f => prevIds.Contains(f.Id));
        return new HealthComparison(newFindings.Count, resolved.Count, unchanged, newFindings, resolved);
    }

    private string LatestPath => Path.Combine(_snapshotRoot, "latest.json");
    private string PreviousPath => Path.Combine(_snapshotRoot, "previous.json");

    private HealthSnapshot? LoadLatest()
    {
        try
        {
            if (!File.Exists(LatestPath))
            {
                return null;
            }

            return JsonSerializer.Deserialize<HealthSnapshot>(File.ReadAllText(LatestPath));
        }
        catch
        {
            return null;
        }
    }

    private void SaveSnapshot(HealthSnapshot snapshot)
    {
        try
        {
            Directory.CreateDirectory(_snapshotRoot);
            if (File.Exists(LatestPath))
            {
                File.Copy(LatestPath, PreviousPath, overwrite: true);
            }

            var temp = LatestPath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(snapshot, Json), Encoding.UTF8);
            File.Move(temp, LatestPath, overwrite: true);
        }
        catch
        {
            // Snapshot persistence is best-effort and never blocks the inspection result.
        }
    }

    private static string Hash(string text)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(text));
        return Convert.ToHexString(bytes)[..16].ToLowerInvariant();
    }

    private static IReadOnlyList<OrphanCandidate> DefaultOrphans(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var names = new CompositeSoftwareInventory().Scan(includeStore: true, includeHidden: false, ct)
            .Select(s => s.DisplayName)
            .ToList();
        ct.ThrowIfCancellationRequested();
        var roots = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        }.Where(r => !string.IsNullOrWhiteSpace(r) && Directory.Exists(r) && !r.Contains("Program Files", StringComparison.OrdinalIgnoreCase)).ToList();
        var scanner = new OrphanScanner();
        ct.ThrowIfCancellationRequested();
        return scanner.FindRegistryOrphans().Concat(scanner.FindFolderOrphans(names, roots)).ToList();
    }

    private static int DefaultSoftwareCount(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            return new CompositeSoftwareInventory().Scan(includeStore: true, includeHidden: false, ct).Count;
        }
        catch
        {
            return 0;
        }
    }

    private static IReadOnlyList<ShortcutInspectionInfo> DefaultShortcuts(CancellationToken ct)
    {
        var results = new List<ShortcutInspectionInfo>();
        var shellType = Type.GetTypeFromProgID("WScript.Shell");
        if (shellType is null)
        {
            return results;
        }

        dynamic? shell = null;
        try
        {
            shell = Activator.CreateInstance(shellType);
        }
        catch
        {
            return results;
        }

        if (shell is null)
        {
            return results;
        }

        var roots = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.StartMenu),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu),
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory),
        };

        foreach (var root in roots.Where(r => !string.IsNullOrWhiteSpace(r) && Directory.Exists(r)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(root, "*.lnk", new EnumerationOptions
                {
                    RecurseSubdirectories = true,
                    IgnoreInaccessible = true,
                    MaxRecursionDepth = 3,
                });
            }
            catch
            {
                continue;
            }

            foreach (var file in files)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    dynamic shortcut = shell.CreateShortcut(file);
                    string target = shortcut.TargetPath as string ?? string.Empty;
                    results.Add(new ShortcutInspectionInfo(Path.GetFileNameWithoutExtension(file), file, target));
                }
                catch
                {
                    // skip unreadable shortcut
                }
            }
        }

        return results;
    }
}