using System.Runtime.Versioning;
using CleanSlate.Core;
using CleanSlate.Safety;

namespace CleanSlate.Inventory;

/// <summary>
/// Captures bounded before/after snapshots around an uninstall and turns paths that survived
/// the uninstaller into evidence-backed leftovers. Roots are limited to the install directory
/// and product-named data directories to keep scans fast and relevant.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class UninstallSnapshotTracker
{
    private readonly InstallMonitor _monitor;
    private readonly PathSafetyPolicy _policy = new();

    public UninstallSnapshotTracker(InstallMonitor? monitor = null)
    {
        _monitor = monitor ?? new InstallMonitor();
    }

    private static readonly HashSet<string> SharedDataFolderNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "microsoft", "google", "apple", "adobe", "mozilla", "packages", "programs", "temp", "windows",
        "common files", "internet explorer", "application data", "local settings", "desktop", "documents",
    };

    public static IReadOnlyList<string> PlanRoots(SoftwareEntry entry)
    {
        var roots = new List<string>();
        var policy = new PathSafetyPolicy();

        if (!string.IsNullOrWhiteSpace(entry.InstallLocation))
        {
            var install = TryNormalize(entry.InstallLocation);
            if (install is not null && Directory.Exists(install)
                && !IsDriveRoot(install)
                && policy.IsDeletionAllowed(install))
            {
                roots.Add(install);
            }
        }

        var normalizedName = NormalizeName(entry.DisplayName);
        if (normalizedName.Length >= 4)
        {
            foreach (var baseFolder in new[]
                     {
                         Environment.SpecialFolder.LocalApplicationData,
                         Environment.SpecialFolder.ApplicationData,
                         Environment.SpecialFolder.CommonApplicationData,
                     })
            {
                var basePath = Environment.GetFolderPath(baseFolder);
                if (string.IsNullOrWhiteSpace(basePath) || !Directory.Exists(basePath))
                {
                    continue;
                }

                try
                {
                    foreach (var dir in Directory.EnumerateDirectories(basePath))
                    {
                        var rawFolderName = Path.GetFileName(dir);
                        var folderName = NormalizeName(rawFolderName);
                        if (folderName.Length < 4 || SharedDataFolderNames.Contains(rawFolderName)
                            || SharedDataFolderNames.Contains(folderName))
                        {
                            continue;
                        }

                        // Only exact product match or product-prefixed folders (e.g. "ExampleEditor" ->
                        // "ExampleEditorData"). Never match shorter vendor folders like "Google" or "Microsoft".
                        var matches = folderName.Equals(normalizedName, StringComparison.OrdinalIgnoreCase)
                            || folderName.StartsWith(normalizedName, StringComparison.OrdinalIgnoreCase);
                        if (!matches)
                        {
                            continue;
                        }

                        var normalized = TryNormalize(dir);
                        if (normalized is not null && policy.IsDeletionAllowed(normalized)
                            && !IsCoveredBy(roots, normalized))
                        {
                            roots.Add(normalized);
                        }
                    }
                }
                catch
                {
                    // inaccessible data directory
                }
            }
        }

        return roots.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    public InstallSnapshot Capture(string label, IReadOnlyList<string> roots, CancellationToken ct = default) =>
        _monitor.Capture(label, roots, ct);

    /// <summary>
    /// Compare before/after snapshots and keep paths that existed before and still exist after.
    /// The topmost surviving root becomes one actionable folder leftover (or file leftover when
    /// the target was a single file).
    /// </summary>
    public UninstallResidualEvidence Analyze(
        SoftwareEntry entry,
        InstallSnapshot? before,
        InstallSnapshot? after,
        CancellationToken ct = default)
    {
        if (before is null || after is null)
        {
            return UninstallResidualEvidence.None("卸载前后快照未完整采集");
        }

        var beforeFiles = new Dictionary<string, string>(
            before.Files ?? new Dictionary<string, string>(), StringComparer.OrdinalIgnoreCase);
        var afterFiles = new Dictionary<string, string>(
            after.Files ?? new Dictionary<string, string>(), StringComparer.OrdinalIgnoreCase);
        var diff = _monitor.Diff(before, after);
        var leftovers = new List<LeftoverItem>();
        long totalBytes = 0;
        var remainingFileCount = 0;

        foreach (var root in before.Roots ?? [])
        {
            ct.ThrowIfCancellationRequested();
            var normalizedRoot = TryNormalize(root);
            if (normalizedRoot is null)
            {
                continue;
            }

            if (File.Exists(normalizedRoot))
            {
                if (beforeFiles.ContainsKey(normalizedRoot) && afterFiles.ContainsKey(normalizedRoot))
                {
                    var fileSize = SafeFileSize(normalizedRoot);
                    totalBytes += fileSize;
                    remainingFileCount++;
                    leftovers.Add(new LeftoverItem(
                        Id: "snapshot:file:" + normalizedRoot,
                        Kind: LeftoverKind.File,
                        PathOrKey: normalizedRoot,
                        MatchReason: "卸载前后快照：卸载后文件仍存在",
                        Confidence: 90,
                        Risk: RiskLevel.Medium,
                        DefaultSelected: false,
                        Recoverable: Recoverability.Quarantine)
                    {
                        Evidence = $"卸载前后快照 · 卸载前存在且卸载后仍保留 · {FormatBytes(fileSize)}",
                        SizeBytes = fileSize,
                    });
                }

                continue;
            }

            if (!Directory.Exists(normalizedRoot))
            {
                continue;
            }

            var prefix = normalizedRoot.TrimEnd('\\') + "\\";
            var remainingFilesInRoot = afterFiles.Keys
                .Where(k => k.Equals(normalizedRoot, StringComparison.OrdinalIgnoreCase)
                            || k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                .ToList();
            var existedBefore = beforeFiles.Keys.Any(k =>
                k.Equals(normalizedRoot, StringComparison.OrdinalIgnoreCase)
                || k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                || (before.Directories ?? []).Any(d =>
                    d.Equals(normalizedRoot, StringComparison.OrdinalIgnoreCase)
                    || d.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));

            if (!existedBefore || remainingFilesInRoot.Count == 0)
            {
                continue;
            }

            if (!_policy.IsDeletionAllowed(normalizedRoot))
            {
                continue;
            }

            long size = 0;
            foreach (var file in remainingFilesInRoot)
            {
                size += SafeFileSize(file);
            }

            totalBytes += size;
            remainingFileCount += remainingFilesInRoot.Count;
            leftovers.Add(new LeftoverItem(
                Id: "snapshot:folder:" + normalizedRoot,
                Kind: LeftoverKind.Folder,
                PathOrKey: normalizedRoot,
                MatchReason: "卸载前后快照：安装目录或数据目录仍保留",
                Confidence: 90,
                Risk: RiskLevel.Medium,
                DefaultSelected: false,
                Recoverable: Recoverability.Quarantine)
            {
                Evidence = $"卸载前后快照 · 卸载前存在且卸载后仍保留 {remainingFilesInRoot.Count} 个文件 · {FormatBytes(size)}",
                SizeBytes = size,
            });
        }

        var summary = leftovers.Count == 0
            ? $"快照对比完成：未发现残留目录；卸载已移除 {diff.RemovedFiles.Count} 个文件"
            : $"快照对比完成：{leftovers.Count} 处残留（{remainingFileCount} 个文件，{FormatBytes(totalBytes)}）；卸载已移除 {diff.RemovedFiles.Count} 个文件，新增 {diff.AddedFiles.Count} 个文件";

        return new UninstallResidualEvidence(
            Captured: true,
            Roots: before.Roots ?? [],
            Leftovers: leftovers,
            RemovedFileCount: diff.RemovedFiles.Count,
            AddedFileCount: diff.AddedFiles.Count,
            RemainingFileCount: remainingFileCount,
            TotalBytes: totalBytes,
            Summary: summary,
            Error: null);
    }

    /// <summary>
    /// Merge name-based scan results with snapshot evidence. Snapshot entries win on exact path;
    /// children of a snapshot folder are folded into that folder, and a broader scan folder
    /// absorbs nested snapshot entries.
    /// </summary>
    public static IReadOnlyList<LeftoverItem> MergeWithScan(
        IReadOnlyList<LeftoverItem> scanned,
        IReadOnlyList<LeftoverItem> snapshotLeftovers)
    {
        var result = new List<LeftoverItem>();

        foreach (var snapshot in snapshotLeftovers)
        {
            var parent = result.FirstOrDefault(r =>
                r.Kind == LeftoverKind.Folder && IsSameOrChild(snapshot.PathOrKey, r.PathOrKey));
            if (parent is not null)
            {
                if (SamePath(parent.PathOrKey, snapshot.PathOrKey))
                {
                    result.Remove(parent);
                }
                else
                {
                    // An existing snapshot folder already covers this child.
                    continue;
                }
            }

            var children = result.Where(r => IsSameOrChild(r.PathOrKey, snapshot.PathOrKey)).ToList();
            foreach (var child in children)
            {
                result.Remove(child);
            }

            result.Add(snapshot);
        }

        foreach (var scan in scanned)
        {
            var existingExact = result.FindIndex(r => SamePath(r.PathOrKey, scan.PathOrKey));
            if (existingExact >= 0)
            {
                var existing = result[existingExact];
                var mergedEvidence = string.IsNullOrWhiteSpace(existing.Evidence)
                    ? "卸载前后快照 + 名称匹配"
                    : existing.Evidence + " + 名称匹配";
                result[existingExact] = existing with
                {
                    Confidence = Math.Max(existing.Confidence, scan.Confidence),
                    Evidence = mergedEvidence,
                    MatchReason = existing.MatchReason + "；" + scan.MatchReason,
                };
                continue;
            }

            // A broader existing folder already covers this scanned item.
            if (result.Any(r => r.Kind == LeftoverKind.Folder
                                && IsSameOrChild(scan.PathOrKey, r.PathOrKey)))
            {
                continue;
            }

            // Scanned folder is broader than existing snapshot children: fold them into it.
            var children = result.Where(r => IsSameOrChild(r.PathOrKey, scan.PathOrKey)).ToList();
            if (scan.Kind == LeftoverKind.Folder && children.Count > 0)
            {
                foreach (var child in children)
                {
                    result.Remove(child);
                }

                var childBytes = children.Sum(c => c.SizeBytes);
                var childCount = children.Count;
                result.Add(scan with
                {
                    Confidence = Math.Max(scan.Confidence, 90),
                    Evidence = string.IsNullOrWhiteSpace(scan.Evidence)
                        ? $"名称匹配 + 卸载前后快照（覆盖 {childCount} 处快照残留）"
                        : scan.Evidence + $" + 快照（覆盖 {childCount} 处）",
                    SizeBytes = Math.Max(scan.SizeBytes, childBytes),
                });
                continue;
            }

            result.Add(scan);
        }

        return result;
    }

    private static bool SamePath(string first, string second) =>
        TryNormalize(first) is { } a && TryNormalize(second) is { } b
            ? a.TrimEnd('\\').Equals(b.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)
            : string.Equals(first, second, StringComparison.OrdinalIgnoreCase);

    internal static bool IsSameOrChild(string candidate, string parent)
    {
        var c = TryNormalize(candidate);
        var p = TryNormalize(parent);
        if (c is null || p is null)
        {
            return false;
        }

        if (c.Equals(p, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var prefix = p.TrimEnd('\\') + "\\";
        return c.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsCoveredBy(IReadOnlyList<string> roots, string candidate) =>
        roots.Any(r => IsSameOrChild(candidate, r));

    private static string? TryNormalize(string? path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return null;
            }

            var trimmed = path.Trim();
            return Path.IsPathFullyQualified(trimmed) ? Path.GetFullPath(trimmed) : null;
        }
        catch
        {
            return null;
        }
    }

    private static bool IsDriveRoot(string fullPath)
    {
        var root = Path.GetPathRoot(fullPath);
        return !string.IsNullOrWhiteSpace(root)
               && fullPath.TrimEnd('\\').Equals(root.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeName(string? name) =>
        new string((name ?? string.Empty).Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();

    private static long SafeFileSize(string path)
    {
        try
        {
            return new FileInfo(path).Length;
        }
        catch
        {
            return 0;
        }
    }

    internal static string FormatBytes(long bytes) =>
        bytes >= 1024L * 1024 * 1024
            ? $"{bytes / 1024.0 / 1024 / 1024:F2} GB"
            : bytes >= 1024L * 1024
                ? $"{bytes / 1024.0 / 1024:F1} MB"
                : bytes >= 1024
                    ? $"{bytes / 1024.0:F1} KB"
                    : $"{bytes} B";
}

public sealed record UninstallResidualEvidence(
    bool Captured,
    IReadOnlyList<string> Roots,
    IReadOnlyList<LeftoverItem> Leftovers,
    int RemovedFileCount,
    int AddedFileCount,
    int RemainingFileCount,
    long TotalBytes,
    string Summary,
    string? Error)
{
    public static UninstallResidualEvidence None(string reason) =>
        new(false, [], [], 0, 0, 0, 0, reason, null);
}