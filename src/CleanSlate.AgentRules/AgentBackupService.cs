using System.IO.Compression;
using System.Text;
using System.Text.Json;
using CleanSlate.Core;

namespace CleanSlate.AgentRules;

/// <summary>
/// Exports a ZIP backup before confirmed Agent cleanup. Session/config/credential files are
/// copied; large model layers are recorded as a manifest (the quarantine still keeps the
/// original files for restore). Total copied content is capped to avoid filling the disk.
/// </summary>
public sealed class AgentBackupService
{
    public const long MaxCopiedBytes = 2L * 1024 * 1024 * 1024;

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
    };

    private readonly string _root;

    public AgentBackupService(string? rootDirectory = null)
    {
        _root = Path.GetFullPath(rootDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "CleanSlate",
            "agent-backups"));
    }

    public string Root => _root;

    public AgentBackupResult CreateBackup(IEnumerable<AgentLayerItem> layers, string jobId)
    {
        if (string.IsNullOrWhiteSpace(jobId) || jobId.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            return AgentBackupResult.Fail("E_JOB", "Invalid job id.");
        }

        var list = layers.Where(l => l is not null).DistinctBy(l => l.TargetPath, StringComparer.OrdinalIgnoreCase).ToList();
        if (list.Count == 0)
        {
            return AgentBackupResult.Fail("E_EMPTY", "No Agent layers selected for backup.");
        }

        string? zipPath = null;
        try
        {
            Directory.CreateDirectory(_root);
            var safeJob = jobId.Replace('.', '_');
            zipPath = Path.Combine(_root, $"agent-backup-{safeJob}.zip");
            if (File.Exists(zipPath))
            {
                zipPath = Path.Combine(_root, $"agent-backup-{safeJob}-{Guid.NewGuid():N}.zip");
            }

            var manifest = new List<AgentBackupEntry>();
            long copiedBytes = 0;
            int copiedFiles = 0;
            bool limitHit = false;

            using (var fs = new FileStream(zipPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
            {
                var usedEntryNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var layer in list)
                {
                    var entry = new AgentBackupEntry(
                        layer.AgentId, layer.DisplayName, layer.LayerName, layer.TargetPath,
                        layer.Risk.ToString(), 0, 0, "missing", layer.Notes);

                    if (string.IsNullOrWhiteSpace(layer.TargetPath)
                        || (!File.Exists(layer.TargetPath) && !Directory.Exists(layer.TargetPath)))
                    {
                        manifest.Add(entry);
                        continue;
                    }

                    var isModel = layer.LayerName.StartsWith("L5", StringComparison.OrdinalIgnoreCase);
                    if (isModel)
                    {
                        var pathSummary = AgentTargetSummary.Collect(layer.TargetPath);
                        manifest.Add(entry with
                        {
                            Mode = "manifest-only",
                            FileCount = pathSummary.FileCount,
                            Bytes = pathSummary.Bytes,
                            Notes = AppendNote(layer.Notes, "模型层仅记录清单，原文件由隔离区保留可恢复"),
                        });
                        continue;
                    }

                    if (limitHit)
                    {
                        manifest.Add(entry with { Mode = "size-limit", Notes = AppendNote(layer.Notes, "备份总量超过上限，未复制") });
                        continue;
                    }

                    int layerFiles = 0;
                    long layerBytes = 0;
                    var basePrefix = SafeSegment(layer.AgentId) + "/" + SafeSegment(layer.LayerName);

                    if (File.Exists(layer.TargetPath))
                    {
                        var info = new FileInfo(layer.TargetPath);
                        if (copiedBytes + info.Length > MaxCopiedBytes)
                        {
                            limitHit = true;
                            manifest.Add(entry with { Mode = "size-limit", FileCount = 1, Bytes = info.Length, Notes = AppendNote(layer.Notes, "备份总量超过上限，未复制") });
                            continue;
                        }

                        var entryName = UniqueName(usedEntryNames, basePrefix + "/" + SafeSegment(info.Name));
                        AddFile(zip, entryName, layer.TargetPath);
                        copiedBytes += info.Length;
                        copiedFiles++;
                        layerFiles = 1;
                        layerBytes = info.Length;
                    }
                    else
                    {
                        var files = EnumerateFilesSafe(layer.TargetPath);
                        foreach (var file in files)
                        {
                            long length;
                            try { length = new FileInfo(file).Length; } catch { continue; }
                            if (copiedBytes + length > MaxCopiedBytes)
                            {
                                limitHit = true;
                                break;
                            }

                            var rel = Path.GetRelativePath(layer.TargetPath, file);
                            var entryName = UniqueName(usedEntryNames, basePrefix + "/" + string.Join('/', rel.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Select(SafeSegment)));
                            AddFile(zip, entryName, file);
                            copiedBytes += length;
                            copiedFiles++;
                            layerFiles++;
                            layerBytes += length;
                        }
                    }

                    manifest.Add(entry with
                    {
                        Mode = limitHit ? "copied-partial" : "copied",
                        FileCount = layerFiles,
                        Bytes = layerBytes,
                        Notes = AppendNote(layer.Notes, "剩余内容仍保留在隔离区可恢复"),
                    });
                }

                var manifestEntry = zip.CreateEntry("manifest.json", CompressionLevel.Optimal);
                using var writer = new StreamWriter(manifestEntry.Open(), new UTF8Encoding(false));
                writer.Write(JsonSerializer.Serialize(new AgentBackupManifest(jobId, DateTime.UtcNow, list.Count, copiedFiles, copiedBytes, manifest), Json));
            }

            var summary = $"已导出 Agent 备份：{copiedFiles} 个文件，{UninstallSnapshotFormatter.FormatBytes(copiedBytes)}" +
                          (limitHit ? "（达到 2 GB 上限，其余仅记录清单）" : string.Empty);
            return new AgentBackupResult(true, zipPath, summary, copiedFiles, copiedBytes, null);
        }
        catch (Exception ex)
        {
            try
            {
                if (zipPath is not null && File.Exists(zipPath))
                {
                    File.Delete(zipPath);
                }
            }
            catch
            {
                // ignore partial-file cleanup failure
            }

            return AgentBackupResult.Fail("E_BACKUP", ex.Message);
        }
    }

    private static void AddFile(ZipArchive zip, string entryName, string source)
    {
        var entry = zip.CreateEntry(entryName, CompressionLevel.Fastest);
        using var output = entry.Open();
        using var input = File.OpenRead(source);
        input.CopyTo(output);
    }

    private static IEnumerable<string> EnumerateFilesSafe(string root)
    {
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System,
            MaxRecursionDepth = 6,
        };
        try
        {
            return Directory.EnumerateFiles(root, "*", options).Take(20_000).ToList();
        }
        catch
        {
            return [];
        }
    }

    private static string SafeSegment(string value)
    {
        var cleaned = new string(value.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '_').ToArray());
        cleaned = cleaned.Trim('.');
        var reserved = new[] { "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "LPT1", "LPT2", "LPT3" };
        if (string.IsNullOrWhiteSpace(cleaned)) cleaned = "item";
        if (reserved.Contains(cleaned, StringComparer.OrdinalIgnoreCase)) cleaned = "_" + cleaned;
        return cleaned.Length > 80 ? cleaned[..80] : cleaned;
    }

    private static string UniqueName(HashSet<string> used, string name)
    {
        var candidate = name;
        var i = 2;
        while (!used.Add(candidate))
        {
            var ext = Path.GetExtension(name);
            candidate = name[..^ext.Length] + "-" + i++ + ext;
        }

        return candidate;
    }

    private static string? AppendNote(string? notes, string addition) =>
        string.IsNullOrWhiteSpace(notes) ? addition : notes + "；" + addition;
}

public static class AgentTargetSummary
{
    public static AgentPathSummary Collect(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return new AgentPathSummary(0, 0, null);
        }

        try
        {
            if (File.Exists(path))
            {
                var info = new FileInfo(path);
                return new AgentPathSummary(1, info.Length, info.LastWriteTimeUtc);
            }

            if (!Directory.Exists(path))
            {
                return new AgentPathSummary(0, 0, null);
            }

            int files = 0;
            long bytes = 0;
            DateTime? latest = null;
            foreach (var file in Directory.EnumerateFiles(path, "*", new EnumerationOptions
                     {
                         RecurseSubdirectories = true,
                         IgnoreInaccessible = true,
                         AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System,
                         MaxRecursionDepth = 4,
                     }).Take(20_000))
            {
                try
                {
                    var info = new FileInfo(file);
                    files++;
                    bytes += info.Length;
                    if (latest is null || info.LastWriteTimeUtc > latest) latest = info.LastWriteTimeUtc;
                }
                catch
                {
                    // skip vanishing file
                }
            }

            return new AgentPathSummary(files, bytes, latest);
        }
        catch
        {
            return new AgentPathSummary(0, 0, null);
        }
    }
}

public sealed record AgentPathSummary(int FileCount, long Bytes, DateTime? LatestWriteUtc);

public sealed record AgentBackupManifest(
    string JobId,
    DateTime CreatedUtc,
    int LayerCount,
    int CopiedFiles,
    long CopiedBytes,
    IReadOnlyList<AgentBackupEntry> Entries);

public sealed record AgentBackupEntry(
    string AgentId,
    string DisplayName,
    string LayerName,
    string TargetPath,
    string Risk,
    int FileCount,
    long Bytes,
    string Mode,
    string? Notes);

public sealed record AgentBackupResult(
    bool Success,
    string? BackupPath,
    string Summary,
    int CopiedFiles,
    long CopiedBytes,
    string? ErrorCode)
{
    public static AgentBackupResult Ok(string path, string summary, int files, long bytes) =>
        new(true, path, summary, files, bytes, null);

    public static AgentBackupResult Fail(string code, string message) =>
        new(false, null, message, 0, 0, code);
}

/// <summary>Formatting helper shared by Agent backup summaries.</summary>
public static class UninstallSnapshotFormatter
{
    public static string FormatBytes(long bytes) =>
        bytes >= 1024L * 1024 * 1024
            ? $"{bytes / 1024.0 / 1024 / 1024:F2} GB"
            : bytes >= 1024L * 1024
                ? $"{bytes / 1024.0 / 1024:F1} MB"
                : bytes >= 1024
                    ? $"{bytes / 1024.0:F1} KB"
                    : $"{bytes} B";
}