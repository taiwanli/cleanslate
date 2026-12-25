using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CleanSlate.Safety;

/// <summary>
/// Moves files to quarantine (or recycle bin later) and records undo metadata.
/// </summary>
public sealed class QuarantineService
{
    private readonly string _root;
    private readonly PathSafetyPolicy _policy = new();

    public QuarantineService(string? rootDirectory = null)
    {
        _root = Path.GetFullPath(rootDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "CleanSlate",
            "quarantine"));
        Directory.CreateDirectory(_root);
    }

    public string Root => _root;

    public static bool IsValidJobId(string? jobId)
    {
        if (string.IsNullOrWhiteSpace(jobId) || jobId.Length > 80)
        {
            return false;
        }

        if (jobId is "." or ".." || jobId.Trim() != jobId)
        {
            return false;
        }

        return jobId.IndexOfAny(Path.GetInvalidFileNameChars()) < 0
            && !jobId.Contains('/')
            && !jobId.Contains('\\');
    }

    public QuarantineResult QuarantineFile(string sourcePath, string jobId, string reason)
    {
        if (!IsValidJobId(jobId))
        {
            return QuarantineResult.Fail(sourcePath, "E_JOB_ID", "Invalid job id.");
        }

        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
        {
            return QuarantineResult.Fail(sourcePath, "E_NOT_FOUND", "File not found.");
        }

        if (!_policy.IsDeletionAllowed(sourcePath))
        {
            return QuarantineResult.Fail(sourcePath, "E_PATH_PROTECTED", "Path is protected.");
        }

        var safeName = Path.GetFileName(sourcePath);
        if (string.IsNullOrWhiteSpace(safeName))
        {
            return QuarantineResult.Fail(sourcePath, "E_NAME", "Invalid file name.");
        }

        // A user file named meta.json must not overwrite our restore metadata.
        var destName = safeName.Equals("meta.json", StringComparison.OrdinalIgnoreCase)
            ? "meta.payload.json"
            : safeName;

        var destDir = CreateItemDirectory(jobId);
        var destPath = Path.Combine(destDir, destName);

        try
        {
            File.Move(sourcePath, destPath, overwrite: false);
        }
        catch (Exception ex)
        {
            TryDeleteEmptyDirectory(destDir);
            return QuarantineResult.Fail(sourcePath, "E_QUARANTINE_FAILED", ex.Message);
        }

        var record = new QuarantineRecord(
            SourcePath: Path.GetFullPath(sourcePath),
            QuarantinePath: destPath,
            JobId: jobId,
            Reason: reason,
            UtcTimestamp: DateTime.UtcNow);

        try
        {
            WriteMetadata(destDir, record);
        }
        catch (Exception ex)
        {
            // Never leave a quarantined file without restore metadata.
            try
            {
                File.Move(destPath, sourcePath, overwrite: false);
                TryDeleteEmptyDirectory(destDir);
            }
            catch
            {
                // Keep the quarantined copy rather than risk data loss.
            }

            return QuarantineResult.Fail(sourcePath, "E_META", ex.Message);
        }

        return QuarantineResult.Ok(record);
    }

    /// <summary>Move a folder into quarantine and write restore metadata.</summary>
    public QuarantineResult QuarantineFolder(string sourcePath, string jobId, string reason)
    {
        if (!IsValidJobId(jobId))
        {
            return QuarantineResult.Fail(sourcePath, "E_JOB_ID", "Invalid job id.");
        }

        if (string.IsNullOrWhiteSpace(sourcePath) || !Directory.Exists(sourcePath))
        {
            return QuarantineResult.Fail(sourcePath, "E_NOT_FOUND", "Folder not found.");
        }

        if (!_policy.IsDeletionAllowed(sourcePath))
        {
            return QuarantineResult.Fail(sourcePath, "E_PATH_PROTECTED", "Path is protected.");
        }

        var trimmedSource = sourcePath.TrimEnd('\\', '/');
        var safeName = Path.GetFileName(trimmedSource);
        if (string.IsNullOrWhiteSpace(safeName))
        {
            return QuarantineResult.Fail(sourcePath, "E_NAME", "Invalid folder name.");
        }

        var destDir = CreateItemDirectory(jobId);
        var destPath = Path.Combine(destDir, safeName);

        try
        {
            MoveDirectoryCrossVolume(trimmedSource, destPath);
        }
        catch (Exception ex)
        {
            TryDeleteEmptyDirectory(destDir);
            return QuarantineResult.Fail(sourcePath, "E_QUARANTINE_FAILED", ex.Message);
        }

        var record = new QuarantineRecord(
            SourcePath: Path.GetFullPath(trimmedSource),
            QuarantinePath: destPath,
            JobId: jobId,
            Reason: reason,
            UtcTimestamp: DateTime.UtcNow);

        try
        {
            WriteMetadata(destDir, record);
        }
        catch (Exception ex)
        {
            // Try to put the folder back so it is not left without metadata.
            try
            {
                MoveDirectoryCrossVolume(destPath, trimmedSource);
                TryDeleteEmptyDirectory(destDir);
            }
            catch
            {
                // Keep the copy in quarantine rather than risk data loss.
            }

            return QuarantineResult.Fail(sourcePath, "E_META", ex.Message);
        }

        return QuarantineResult.Ok(record);
    }

    public bool Restore(string quarantinePath)
    {
        if (string.IsNullOrWhiteSpace(quarantinePath) || !File.Exists(quarantinePath))
        {
            return false;
        }

        var fullQuarantine = Path.GetFullPath(quarantinePath);
        if (!IsUnderRoot(fullQuarantine))
        {
            return false;
        }

        var dir = Path.GetDirectoryName(fullQuarantine)!;
        var metaPath = Path.Combine(dir, "meta.json");
        if (!File.Exists(metaPath))
        {
            return false;
        }

        QuarantineRecord? record;
        try
        {
            record = JsonSerializer.Deserialize<QuarantineRecord>(File.ReadAllText(metaPath), JsonOptions);
        }
        catch
        {
            return false;
        }

        if (record is null
            || !record.QuarantinePath.Equals(fullQuarantine, StringComparison.OrdinalIgnoreCase)
            || !_policy.IsDeletionAllowed(record.SourcePath))
        {
            return false;
        }

        var dest = Path.GetFullPath(record.SourcePath);
        var destDir = Path.GetDirectoryName(dest);
        if (!string.IsNullOrEmpty(destDir))
        {
            Directory.CreateDirectory(destDir);
        }

        if (File.Exists(dest) || Directory.Exists(dest))
        {
            return false;
        }

        try
        {
            File.Move(fullQuarantine, dest, overwrite: false);
        }
        catch
        {
            return false;
        }

        TryDeleteFile(metaPath);
        TryDeleteEmptyDirectory(dir);
        TryDeleteEmptyDirectory(Path.GetDirectoryName(dir)!);
        return true;
    }

    internal bool RestoreFolder(QuarantineRecord record)
    {
        if (string.IsNullOrWhiteSpace(record.QuarantinePath)
            || string.IsNullOrWhiteSpace(record.SourcePath)
            || !Directory.Exists(record.QuarantinePath)
            || !IsUnderRoot(Path.GetFullPath(record.QuarantinePath))
            || !_policy.IsDeletionAllowed(record.SourcePath))
        {
            return false;
        }

        var dest = Path.GetFullPath(record.SourcePath);
        if (Directory.Exists(dest) || File.Exists(dest))
        {
            return false;
        }

        var parent = Path.GetDirectoryName(dest);
        if (!string.IsNullOrEmpty(parent))
        {
            Directory.CreateDirectory(parent);
        }

        try
        {
            MoveDirectoryCrossVolume(record.QuarantinePath, dest);
        }
        catch
        {
            return false;
        }

        var itemDir = Path.GetDirectoryName(record.QuarantinePath);
        if (!string.IsNullOrEmpty(itemDir))
        {
            TryDeleteFile(Path.Combine(itemDir, "meta.json"));
            TryDeleteEmptyDirectory(itemDir);
            TryDeleteEmptyDirectory(Path.GetDirectoryName(itemDir)!);
        }

        return true;
    }

    private bool IsUnderRoot(string fullPath)
    {
        var rootWithSep = _root.TrimEnd('\\') + "\\";
        return fullPath.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase);
    }

    private string CreateItemDirectory(string jobId)
    {
        var jobDir = Path.Combine(_root, jobId);
        Directory.CreateDirectory(jobDir);

        for (var attempt = 0; attempt < 32; attempt++)
        {
            var stamp = DateTime.UtcNow.ToString("yyyyMMddHHmmssfff") + "-" + Guid.NewGuid().ToString("N")[..8];
            var dir = Path.Combine(jobDir, stamp);
            if (!Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
                return dir;
            }
        }

        throw new IOException("Unable to allocate a unique quarantine folder.");
    }

    private static void WriteMetadata(string destDir, QuarantineRecord record)
    {
        var metaPath = Path.Combine(destDir, "meta.json");
        var tempPath = Path.Combine(destDir, "meta.json.tmp");
        File.WriteAllText(tempPath, JsonSerializer.Serialize(record, JsonOptions));
        File.Move(tempPath, metaPath, overwrite: true);
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>Directory.Move fails across volumes — copy, verify size+hash, delete source.</summary>
    internal static void MoveDirectoryCrossVolume(string sourcePath, string destPath)
    {
        if (new DirectoryInfo(sourcePath).Attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            throw new IOException("Folder is a reparse point; refusing to move it.");
        }

        try
        {
            Directory.Move(sourcePath, destPath);
            return;
        }
        catch (IOException)
        {
            // possibly cross-volume; fall through to copy+verify
        }
        catch (UnauthorizedAccessException)
        {
            // fall through
        }

        List<string> dirs;
        List<string> files;
        try
        {
            (dirs, files) = CollectTree(sourcePath);
            CopyDirectory(sourcePath, destPath, dirs, files);
            VerifyCopiedTree(sourcePath, destPath, dirs, files);
        }
        catch
        {
            try { if (Directory.Exists(destPath)) Directory.Delete(destPath, true); } catch { }
            throw;
        }

        Directory.Delete(sourcePath, true);
    }

    private static (List<string> Dirs, List<string> Files) CollectTree(string source)
    {
        var dirs = new List<string>();
        var files = new List<string>();
        var option = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = false,
            AttributesToSkip = 0,
        };

        foreach (var dir in Directory.EnumerateDirectories(source, "*", option))
        {
            if (new DirectoryInfo(dir).Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                throw new IOException("Folder contains a reparse point: " + dir);
            }

            dirs.Add(dir);
        }

        foreach (var file in Directory.EnumerateFiles(source, "*", option))
        {
            var attributes = File.GetAttributes(file);
            if (attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                throw new IOException("Folder contains a reparse point: " + file);
            }

            files.Add(file);
        }

        return (dirs, files);
    }

    private static void CopyDirectory(string source, string dest, IReadOnlyList<string> dirs, IReadOnlyList<string> files)
    {
        Directory.CreateDirectory(dest);
        foreach (var dir in dirs)
        {
            Directory.CreateDirectory(Path.Combine(dest, Path.GetRelativePath(source, dir)));
        }

        foreach (var file in files)
        {
            var target = Path.Combine(dest, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: false);
            File.SetLastWriteTimeUtc(target, File.GetLastWriteTimeUtc(file));
        }
    }

    private static void VerifyCopiedTree(string source, string dest, IReadOnlyList<string> dirs, IReadOnlyList<string> files)
    {
        foreach (var dir in dirs)
        {
            var target = Path.Combine(dest, Path.GetRelativePath(source, dir));
            if (!Directory.Exists(target))
            {
                throw new IOException("Cross-volume quarantine verify failed (missing folder).");
            }
        }

        long total = 0;
        foreach (var file in files)
        {
            var target = Path.Combine(dest, Path.GetRelativePath(source, file));
            if (!File.Exists(target) || new FileInfo(file).Length != new FileInfo(target).Length)
            {
                throw new IOException("Cross-volume quarantine verify failed (size mismatch).");
            }

            if (!HashEquals(file, target))
            {
                throw new IOException("Cross-volume quarantine verify failed (hash mismatch).");
            }

            total++;
        }

        if (total != files.Count)
        {
            throw new IOException("Cross-volume quarantine verify failed (file count mismatch).");
        }
    }

    private static bool HashEquals(string a, string b)
    {
        using var sa = File.OpenRead(a);
        using var sb = File.OpenRead(b);
        Span<byte> ha = stackalloc byte[32];
        Span<byte> hb = stackalloc byte[32];
        SHA256.HashData(sa, ha);
        SHA256.HashData(sb, hb);
        return CryptographicOperations.FixedTimeEquals(ha, hb);
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private static void TryDeleteEmptyDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path) && !Directory.EnumerateFileSystemEntries(path).Any())
            {
                Directory.Delete(path);
            }
        }
        catch
        {
            // best effort cleanup
        }
    }
}

public sealed record QuarantineRecord(
    string SourcePath,
    string QuarantinePath,
    string JobId,
    string Reason,
    DateTime UtcTimestamp);

public sealed record QuarantineResult(
    bool Success,
    QuarantineRecord? Record,
    string? ErrorCode,
    string? ErrorMessage)
{
    public static QuarantineResult Ok(QuarantineRecord record) => new(true, record, null, null);

    public static QuarantineResult Fail(string path, string code, string message) =>
        new(false, null, code, $"{message} ({path})");
}