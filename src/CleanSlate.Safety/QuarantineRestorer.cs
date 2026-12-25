using System.IO;
using System.Text.Json;
using CleanSlate.Core;

namespace CleanSlate.Safety;

/// <summary>
/// Restores quarantined items and supports multi-file undo for a job.
/// </summary>
public sealed class QuarantineRestorer
{
    private readonly QuarantineService _quarantine;

    public QuarantineRestorer(QuarantineService? quarantine = null)
    {
        _quarantine = quarantine ?? new QuarantineService();
    }

    public QuarantineRestoreResult RestoreFile(string quarantinePath)
    {
        var ok = _quarantine.Restore(quarantinePath);
        return ok
            ? QuarantineRestoreResult.Ok(quarantinePath)
            : QuarantineRestoreResult.Fail(quarantinePath, "E_RESTORE_FAILED");
    }

    /// <summary>Restore one quarantined file or folder identified by its stored payload path.</summary>
    public QuarantineRestoreResult RestoreItem(string quarantinePath)
    {
        if (string.IsNullOrWhiteSpace(quarantinePath))
        {
            return QuarantineRestoreResult.Fail(quarantinePath ?? string.Empty, "E_PATH");
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(quarantinePath);
        }
        catch (Exception ex)
        {
            return QuarantineRestoreResult.Fail(quarantinePath, ex.Message);
        }

        var itemDir = Path.GetDirectoryName(fullPath);
        if (string.IsNullOrWhiteSpace(itemDir))
        {
            return QuarantineRestoreResult.Fail(fullPath, "E_PATH");
        }

        var metaPath = Path.Combine(itemDir, "meta.json");
        if (!File.Exists(metaPath))
        {
            return QuarantineRestoreResult.Fail(fullPath, "E_META");
        }

        QuarantineRecord? record;
        try
        {
            record = JsonSerializer.Deserialize<QuarantineRecord>(File.ReadAllText(metaPath), new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
            });
        }
        catch (Exception ex)
        {
            return QuarantineRestoreResult.Fail(fullPath, "E_META: " + ex.Message);
        }

        if (record is null
            || !string.Equals(Path.GetFullPath(record.QuarantinePath), fullPath, StringComparison.OrdinalIgnoreCase))
        {
            return QuarantineRestoreResult.Fail(fullPath, "E_META_MISMATCH");
        }

        if (File.Exists(fullPath))
        {
            return _quarantine.Restore(fullPath)
                ? QuarantineRestoreResult.Ok(fullPath)
                : QuarantineRestoreResult.Fail(fullPath, "E_RESTORE_FAILED");
        }

        if (Directory.Exists(fullPath))
        {
            return _quarantine.RestoreFolder(record)
                ? QuarantineRestoreResult.Ok(fullPath)
                : QuarantineRestoreResult.Fail(fullPath, "E_RESTORE_FAILED_OR_DESTINATION_EXISTS");
        }

        return QuarantineRestoreResult.Fail(fullPath, "E_PAYLOAD_MISSING");
    }

    public QuarantineRestoreSummary RestoreJob(string jobId)
    {
        if (!QuarantineService.IsValidJobId(jobId))
        {
            return new QuarantineRestoreSummary(0, 1, ["Invalid job id: " + jobId]);
        }

        var root = _quarantine.Root;
        var jobDir = Path.Combine(root, jobId);
        if (!Directory.Exists(jobDir))
        {
            return new QuarantineRestoreSummary(0, 0, ["Job quarantine folder not found: " + jobDir]);
        }

        int restored = 0, failed = 0;
        var errors = new List<string>();
        var metaFiles = Directory.EnumerateFiles(jobDir, "meta.json", SearchOption.AllDirectories).ToList();

        foreach (var meta in metaFiles)
        {
            if (!File.Exists(meta))
            {
                continue;
            }

            try
            {
                var record = JsonSerializer.Deserialize<QuarantineRecord>(File.ReadAllText(meta));
                if (record is null)
                {
                    failed++;
                    errors.Add("Invalid metadata: " + meta);
                    continue;
                }

                if (File.Exists(record.QuarantinePath))
                {
                    if (_quarantine.Restore(record.QuarantinePath))
                    {
                        restored++;
                    }
                    else
                    {
                        failed++;
                        errors.Add(record.SourcePath);
                    }
                }
                else if (Directory.Exists(record.QuarantinePath))
                {
                    if (_quarantine.RestoreFolder(record))
                    {
                        restored++;
                    }
                    else
                    {
                        failed++;
                        errors.Add(record.SourcePath + " (restore failed or destination exists)");
                    }
                }
                else
                {
                    failed++;
                    errors.Add(record.QuarantinePath + " missing");
                }
            }
            catch (Exception ex)
            {
                failed++;
                errors.Add(ex.Message);
            }
        }

        TryRemoveEmptyTree(jobDir);
        return new QuarantineRestoreSummary(restored, failed, errors);
    }

    public IReadOnlyList<string> ListJobFolders()
    {
        if (!Directory.Exists(_quarantine.Root))
        {
            return [];
        }

        return Directory.GetDirectories(_quarantine.Root)
            .Select(d => Path.GetFileName(d))
            .Where(n => n is not null)
            .Select(n => n!)
            .OrderByDescending(n => Directory.GetLastWriteTimeUtc(Path.Combine(_quarantine.Root, n)))
            .ThenByDescending(n => n, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static void TryRemoveEmptyTree(string dir)
    {
        try
        {
            if (!Directory.Exists(dir))
            {
                return;
            }

            foreach (var sub in Directory.EnumerateDirectories(dir, "*", SearchOption.AllDirectories)
                         .OrderByDescending(d => d.Length))
            {
                if (!Directory.EnumerateFileSystemEntries(sub).Any())
                {
                    Directory.Delete(sub);
                }
            }

            if (!Directory.EnumerateFileSystemEntries(dir).Any())
            {
                Directory.Delete(dir);
            }
        }
        catch
        {
            // best effort cleanup
        }
    }
}

public sealed record QuarantineRestoreResult(bool Success, string Path, string? Error)
{
    public static QuarantineRestoreResult Ok(string path) => new(true, path, null);

    public static QuarantineRestoreResult Fail(string path, string error) => new(false, path, error);
}

public sealed record QuarantineRestoreSummary(int Restored, int Failed, IReadOnlyList<string> Errors);