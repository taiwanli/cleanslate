using System.Text.Json;
using CleanSlate.Core;

namespace CleanSlate.Safety;

/// <summary>
/// Lists, restores, permanently deletes and expires quarantined items. All paths are validated
/// to stay below the quarantine root; category cleanup never touches unrelated directories.
/// </summary>
public sealed class QuarantineManager
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    private readonly QuarantineService _quarantine;
    private readonly QuarantineRestorer _restorer;

    public QuarantineManager(QuarantineService? quarantine = null)
    {
        _quarantine = quarantine ?? new QuarantineService();
        _restorer = new QuarantineRestorer(_quarantine);
    }

    public string Root => _quarantine.Root;

    public IReadOnlyList<QuarantineItemInfo> ListItems()
    {
        var root = Path.GetFullPath(_quarantine.Root);
        if (!Directory.Exists(root))
        {
            return [];
        }

        var items = new List<QuarantineItemInfo>();
        foreach (var metaPath in EnumerateMetaFiles(root))
        {
            var info = TryReadItem(metaPath, root);
            if (info is not null)
            {
                items.Add(info);
            }
        }

        return items
            .OrderByDescending(i => i.UtcTimestamp)
            .ThenByDescending(i => i.JobId, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public long GetTotalBytes() => ListItems().Sum(i => i.SizeBytes);

    public QuarantineRestoreResult RestoreItem(QuarantineItemInfo item)
    {
        if (item is null || string.IsNullOrWhiteSpace(item.QuarantinePath))
        {
            return QuarantineRestoreResult.Fail(item?.QuarantinePath ?? string.Empty, "E_INVALID_ITEM");
        }

        var current = ListItems().FirstOrDefault(i =>
            string.Equals(i.QuarantinePath, item.QuarantinePath, StringComparison.OrdinalIgnoreCase));
        if (current is null)
        {
            return QuarantineRestoreResult.Fail(item.QuarantinePath, "E_ITEM_NOT_FOUND");
        }

        return _restorer.RestoreItem(current.QuarantinePath);
    }

    public QuarantineRestoreSummary RestoreJob(string jobId) => _restorer.RestoreJob(jobId);

    public QuarantineOperationResult DeleteItem(QuarantineItemInfo item)
    {
        if (item is null || string.IsNullOrWhiteSpace(item.ItemDirectory))
        {
            return QuarantineOperationResult.Fail("E_INVALID_ITEM", "Invalid quarantine item.");
        }

        var root = Path.GetFullPath(_quarantine.Root).TrimEnd('\\');
        string itemDir;
        try
        {
            itemDir = Path.GetFullPath(item.ItemDirectory);
        }
        catch (Exception ex)
        {
            return QuarantineOperationResult.Fail("E_PATH", ex.Message);
        }

        // Only allow deleting a timestamp item directory that is a direct child of a job directory.
        var rootPrefix = root + "\\";
        if (!itemDir.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return QuarantineOperationResult.Fail("E_PATH", "Item is outside the quarantine root.");
        }

        var relative = itemDir[rootPrefix.Length..];
        var segments = relative.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length != 2 || !QuarantineService.IsValidJobId(segments[0]) || !QuarantineService.IsValidJobId(segments[1]))
        {
            return QuarantineOperationResult.Fail("E_PATH", "Quarantine item directory depth is invalid.");
        }

        var metaPath = Path.Combine(itemDir, "meta.json");
        if (!File.Exists(metaPath))
        {
            return QuarantineOperationResult.Fail("E_NOT_FOUND", "Quarantine metadata not found.");
        }

        QuarantineRecord? record;
        try
        {
            record = JsonSerializer.Deserialize<QuarantineRecord>(File.ReadAllText(metaPath), JsonOptions);
        }
        catch (Exception ex)
        {
            return QuarantineOperationResult.Fail("E_META", ex.Message);
        }

        if (record is null
            || !IsUnderRoot(root, record.QuarantinePath)
            || !string.Equals(Path.GetDirectoryName(Path.GetFullPath(record.QuarantinePath)), itemDir, StringComparison.OrdinalIgnoreCase))
        {
            return QuarantineOperationResult.Fail("E_META", "Quarantine metadata does not match its directory.");
        }

        long bytes = MeasurePath(record.QuarantinePath);
        try
        {
            if (File.Exists(record.QuarantinePath))
            {
                File.Delete(record.QuarantinePath);
            }
            else if (Directory.Exists(record.QuarantinePath))
            {
                Directory.Delete(record.QuarantinePath, recursive: true);
            }

            File.Delete(metaPath);
            TryDeleteEmptyDirectory(itemDir);
            TryDeleteEmptyDirectory(Path.GetDirectoryName(itemDir)!);
        }
        catch (Exception ex)
        {
            return QuarantineOperationResult.Fail("E_DELETE", ex.Message);
        }

        return QuarantineOperationResult.Ok(bytes, item.QuarantinePath);
    }

    public QuarantinePurgeResult PurgeExpired(int retentionDays, DateTime? utcNow = null)
    {
        if (retentionDays <= 0)
        {
            return new QuarantinePurgeResult(0, 0, 0, [], ["已设置为永久保留"]);
        }

        var cutoff = (utcNow ?? DateTime.UtcNow).ToUniversalTime().AddDays(-retentionDays);
        int deleted = 0, failed = 0;
        long freed = 0;
        var errors = new List<string>();
        foreach (var item in ListItems().Where(i => i.UtcTimestamp < cutoff).ToList())
        {
            var result = DeleteItem(item);
            if (result.Success)
            {
                deleted++;
                freed += result.BytesFreed;
            }
            else
            {
                failed++;
                errors.Add((result.ErrorMessage ?? result.ErrorCode ?? "delete failed") + ": " + item.SourcePath);
            }
        }

        return new QuarantinePurgeResult(deleted, failed, freed, errors, []);
    }

    private static IEnumerable<string> EnumerateMetaFiles(string root)
    {
        try
        {
            return Directory.EnumerateFiles(root, "meta.json", SearchOption.AllDirectories).ToList();
        }
        catch
        {
            return [];
        }
    }

    private static QuarantineItemInfo? TryReadItem(string metaPath, string root)
    {
        try
        {
            var itemDir = Path.GetDirectoryName(Path.GetFullPath(metaPath));
            if (string.IsNullOrWhiteSpace(itemDir) || !IsUnderRoot(root, itemDir))
            {
                return null;
            }

            var record = JsonSerializer.Deserialize<QuarantineRecord>(File.ReadAllText(metaPath), JsonOptions);
            if (record is null || string.IsNullOrWhiteSpace(record.QuarantinePath))
            {
                return null;
            }

            var normalizedQuarantine = Path.GetFullPath(record.QuarantinePath);
            if (!IsUnderRoot(root, normalizedQuarantine)
                || !string.Equals(Path.GetDirectoryName(normalizedQuarantine), itemDir, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            var isFile = File.Exists(normalizedQuarantine);
            var isDir = Directory.Exists(normalizedQuarantine);
            var kind = isDir ? "Folder" : "File";
            return new QuarantineItemInfo(
                JobId: record.JobId,
                SourcePath: record.SourcePath,
                QuarantinePath: normalizedQuarantine,
                ItemDirectory: itemDir,
                Kind: kind,
                Reason: record.Reason,
                UtcTimestamp: record.UtcTimestamp.ToUniversalTime(),
                SizeBytes: isFile || isDir ? MeasurePath(normalizedQuarantine) : 0,
                Restorable: isFile || isDir);
        }
        catch
        {
            return null;
        }
    }

    private static bool IsUnderRoot(string fullRoot, string candidate)
    {
        try
        {
            var rootWithSep = Path.GetFullPath(fullRoot).TrimEnd('\\') + "\\";
            var full = Path.GetFullPath(candidate);
            return full.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static long MeasurePath(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                return new FileInfo(path).Length;
            }

            if (!Directory.Exists(path))
            {
                return 0;
            }

            long total = 0;
            foreach (var file in Directory.EnumerateFiles(path, "*", new EnumerationOptions
                     {
                         RecurseSubdirectories = true,
                         IgnoreInaccessible = true,
                         AttributesToSkip = FileAttributes.ReparsePoint,
                     }))
            {
                try
                {
                    total += new FileInfo(file).Length;
                }
                catch
                {
                    // file disappeared
                }
            }

            return total;
        }
        catch
        {
            return 0;
        }
    }

    private static void TryDeleteEmptyDirectory(string directory)
    {
        try
        {
            if (Directory.Exists(directory) && !Directory.EnumerateFileSystemEntries(directory).Any())
            {
                Directory.Delete(directory);
            }
        }
        catch
        {
            // best effort
        }
    }
}

public sealed record QuarantineItemInfo(
    string JobId,
    string SourcePath,
    string QuarantinePath,
    string ItemDirectory,
    string Kind,
    string Reason,
    DateTime UtcTimestamp,
    long SizeBytes,
    bool Restorable);

public sealed record QuarantineOperationResult(bool Success, long BytesFreed, string? ErrorCode, string? ErrorMessage, string? Path)
{
    public static QuarantineOperationResult Ok(long bytes, string path) => new(true, bytes, null, null, path);

    public static QuarantineOperationResult Fail(string code, string message) => new(false, 0, code, message, null);
}

public sealed record QuarantinePurgeResult(
    int DeletedCount,
    int FailedCount,
    long BytesFreed,
    IReadOnlyList<string> Errors,
    IReadOnlyList<string> Notes);