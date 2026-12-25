using System.Security.Cryptography;
using System.Text.Json;

namespace CleanSlate.Safety;

/// <summary>
/// Relocates installed folders to another drive with a verifiable rollback journal.
/// </summary>
public sealed class SoftwareRelocator
{
    private readonly string _relocateRoot;
    private readonly string _indexPath;

    public SoftwareRelocator(string? relocateRoot = null)
    {
        _relocateRoot = Path.GetFullPath(relocateRoot ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "CleanSlate",
            "relocate"));
        _indexPath = Path.Combine(_relocateRoot, "journals.json");
    }

    public string RelocateRoot => _relocateRoot;

    public IReadOnlyList<RelocationRecord> ListJournals()
    {
        var records = LoadIndex();
        var result = new List<RelocationRecord>(records.Count);
        foreach (var record in records)
        {
            var status = record.Status;
            try
            {
                if (File.Exists(record.JournalPath))
                {
                    var journal = JsonSerializer.Deserialize<RelocationJournal>(File.ReadAllText(record.JournalPath));
                    if (journal is not null)
                    {
                        status = journal.Status;
                    }
                }
            }
            catch
            {
                // keep indexed status
            }

            result.Add(record with { Status = status });
        }

        return result.OrderByDescending(r => r.Utc).ToList();
    }

    private List<RelocationRecord> LoadIndex()
    {
        try
        {
            if (!File.Exists(_indexPath))
            {
                return [];
            }

            return JsonSerializer.Deserialize<List<RelocationRecord>>(File.ReadAllText(_indexPath)) ?? [];
        }
        catch
        {
            return [];
        }
    }

    private void SaveIndex(List<RelocationRecord> records)
    {
        try
        {
            Directory.CreateDirectory(_relocateRoot);
            File.WriteAllText(_indexPath, JsonSerializer.Serialize(records, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch
        {
            // Index is best-effort; local journal remains authoritative.
        }
    }

    private void IndexJournal(RelocationJournal journal, string journalPath)
    {
        var records = LoadIndex();
        records.RemoveAll(r => r.JournalPath.Equals(journalPath, StringComparison.OrdinalIgnoreCase));
        records.Add(new RelocationRecord(
            journal.Source,
            journal.Destination,
            journal.BackupRoot,
            journalPath,
            journal.Utc,
            journal.Mode,
            journal.Status));
        SaveIndex(records);
    }

    public RelocationResult Relocate(string sourceDirectory, string destinationDirectory, bool copyMode = true)
    {
        if (string.IsNullOrWhiteSpace(sourceDirectory) || string.IsNullOrWhiteSpace(destinationDirectory))
        {
            return RelocationResult.Fail(sourceDirectory ?? string.Empty, "E_ARG", "Source and destination are required.");
        }

        string source;
        string destination;
        try
        {
            source = Path.GetFullPath(sourceDirectory).TrimEnd('\\');
            destination = Path.GetFullPath(destinationDirectory).TrimEnd('\\');
        }
        catch (Exception ex)
        {
            return RelocationResult.Fail(sourceDirectory, "E_PATH", ex.Message);
        }

        if (!Directory.Exists(source))
        {
            return RelocationResult.Fail(source, "E_SRC_MISSING", "Source directory not found.");
        }

        var policy = new PathSafetyPolicy();
        if (policy.GetProtection(source) != PathProtectionLevel.None)
        {
            return RelocationResult.Fail(source, "E_PATH_PROTECTED", "Source path is protected.");
        }

        if (policy.GetProtection(destination) != PathProtectionLevel.None)
        {
            return RelocationResult.Fail(destination, "E_PATH_PROTECTED", "Destination path is protected.");
        }

        if (source.Equals(destination, StringComparison.OrdinalIgnoreCase)
            || IsSameOrNested(source, destination)
            || IsSameOrNested(destination, source))
        {
            return RelocationResult.Fail(destination, "E_DEST_OVERLAP", "Source and destination must not be the same or nested.");
        }

        if (File.Exists(destination))
        {
            return RelocationResult.Fail(destination, "E_DEST", "Destination is an existing file.");
        }

        if (Directory.Exists(destination) && Directory.EnumerateFileSystemEntries(destination).Any())
        {
            return RelocationResult.Fail(destination, "E_DEST_NOT_EMPTY", "Destination directory is not empty.");
        }

        try
        {
            if (new DirectoryInfo(source).Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                return RelocationResult.Fail(source, "E_REPARSE", "Source directory is a reparse point.");
            }
        }
        catch (Exception ex)
        {
            return RelocationResult.Fail(source, "E_SRC", ex.Message);
        }

        List<string> dirs;
        List<string> files;
        Dictionary<string, long> expectedSizes;
        long sourceSize;
        try
        {
            (dirs, files) = CollectTree(source);
            expectedSizes = files.ToDictionary(
                f => Path.GetRelativePath(source, f),
                f => new FileInfo(f).Length,
                StringComparer.OrdinalIgnoreCase);
            sourceSize = expectedSizes.Values.Sum();
        }
        catch (Exception ex)
        {
            return RelocationResult.Fail(source, "E_SRC", ex.Message);
        }

        var backupRoot = Path.Combine(_relocateRoot, DateTime.UtcNow.ToString("yyyyMMddHHmmssfff") + "-" + Guid.NewGuid().ToString("N")[..6]);
        if (!HasFreeSpace(destination, sourceSize + 16 * 1024 * 1024))
        {
            return RelocationResult.Fail(destination, "E_DISK_SPACE", "Not enough free space on the destination drive.");
        }

        if (!HasFreeSpace(backupRoot, sourceSize + 16 * 1024 * 1024))
        {
            return RelocationResult.Fail(backupRoot, "E_DISK_SPACE", "Not enough free space for the rollback backup.");
        }

        var journalPath = Path.Combine(destination, ".cleanslate-relocate.json");
        var journal = new RelocationJournal(
            Source: source,
            Destination: destination,
            BackupRoot: backupRoot,
            Utc: DateTime.UtcNow,
            Mode: copyMode ? "CopyReplace" : "Move",
            Status: "InProgress");

        try
        {
            Directory.CreateDirectory(destination);
            File.WriteAllText(journalPath, JsonSerializer.Serialize(journal));

            CopyDirectory(source, destination, dirs, files);
            VerifyCopiedTree(source, destination, dirs, files);

            var originalBackup = Path.Combine(backupRoot, "original");
            Directory.CreateDirectory(backupRoot);
            CopyDirectory(source, originalBackup, dirs, files);
            VerifyCopiedTree(source, originalBackup, dirs, files);

            journal = journal with { Status = "Copied" };
            File.WriteAllText(journalPath, JsonSerializer.Serialize(journal));

            Directory.Delete(source, recursive: true);

            journal = journal with { Status = "Completed" };
            File.WriteAllText(journalPath, JsonSerializer.Serialize(journal));
            IndexJournal(journal, journalPath);
            return RelocationResult.Ok(journal, journalPath);
        }
        catch (Exception ex)
        {
            journal = journal with { Status = "Failed" };
            try
            {
                if (Directory.Exists(destination))
                {
                    File.WriteAllText(journalPath, JsonSerializer.Serialize(journal));
                }
            }
            catch
            {
                // ignore
            }

            // If the rollback backup is complete, make sure the source is intact before cleaning up.
            var originalBackup = Path.Combine(backupRoot, "original");
            var backupComplete = IsBackupComplete(originalBackup, expectedSizes);
            var sourceIntact = Directory.Exists(source) && IsBackupComplete(source, expectedSizes);
            if (!sourceIntact && backupComplete)
            {
                try
                {
                    if (Directory.Exists(source))
                    {
                        Directory.Delete(source, recursive: true);
                    }

                    var (bDirs, bFiles) = CollectTree(originalBackup);
                    CopyDirectory(originalBackup, source, bDirs, bFiles);
                    VerifyCopiedTree(originalBackup, source, bDirs, bFiles);
                    sourceIntact = true;
                }
                catch
                {
                    sourceIntact = false;
                }
            }

            if (sourceIntact)
            {
                try
                {
                    if (Directory.Exists(destination))
                    {
                        Directory.Delete(destination, recursive: true);
                    }
                }
                catch
                {
                    // ignore cleanup failure
                }

                try
                {
                    if (Directory.Exists(backupRoot))
                    {
                        Directory.Delete(backupRoot, recursive: true);
                    }
                }
                catch
                {
                    // ignore cleanup failure
                }
            }

            return RelocationResult.Fail(source, "E_RELOCATE_FAIL", ex.Message);
        }
    }

    private static bool IsBackupComplete(string root, IReadOnlyDictionary<string, long> expectedFiles)
    {
        if (!Directory.Exists(root))
        {
            return false;
        }

        try
        {
            var count = 0;
            foreach (var pair in expectedFiles)
            {
                var target = Path.Combine(root, pair.Key);
                if (!File.Exists(target) || new FileInfo(target).Length != pair.Value)
                {
                    return false;
                }

                count++;
            }

            return count == expectedFiles.Count;
        }
        catch
        {
            return false;
        }
    }

    public RelocationResult Rollback(string journalPath)
    {
        string fullJournalPath;
        try
        {
            fullJournalPath = Path.GetFullPath(journalPath);
        }
        catch (Exception ex)
        {
            return RelocationResult.Fail(journalPath, "E_JOURNAL", ex.Message);
        }

        if (!File.Exists(fullJournalPath))
        {
            return RelocationResult.Fail(fullJournalPath, "E_JOURNAL_MISSING", "Journal not found.");
        }

        RelocationJournal? journal;
        try
        {
            journal = JsonSerializer.Deserialize<RelocationJournal>(File.ReadAllText(fullJournalPath));
        }
        catch (Exception ex)
        {
            return RelocationResult.Fail(fullJournalPath, "E_JOURNAL", ex.Message);
        }

        if (journal is null
            || string.IsNullOrWhiteSpace(journal.Source)
            || string.IsNullOrWhiteSpace(journal.Destination)
            || string.IsNullOrWhiteSpace(journal.BackupRoot))
        {
            return RelocationResult.Fail(fullJournalPath, "E_JOURNAL", "Invalid journal.");
        }

        string source;
        string destination;
        string backupRoot;
        try
        {
            source = Path.GetFullPath(journal.Source).TrimEnd('\\');
            destination = Path.GetFullPath(journal.Destination).TrimEnd('\\');
            backupRoot = Path.GetFullPath(journal.BackupRoot).TrimEnd('\\');
        }
        catch (Exception ex)
        {
            return RelocationResult.Fail(fullJournalPath, "E_JOURNAL", ex.Message);
        }

        var expectedJournal = Path.Combine(destination, ".cleanslate-relocate.json");
        if (!fullJournalPath.Equals(expectedJournal, StringComparison.OrdinalIgnoreCase))
        {
            return RelocationResult.Fail(fullJournalPath, "E_JOURNAL", "Journal does not belong to the recorded destination.");
        }

        var relocateRootWithSep = Path.GetFullPath(_relocateRoot).TrimEnd('\\') + "\\";
        if (!backupRoot.StartsWith(relocateRootWithSep, StringComparison.OrdinalIgnoreCase))
        {
            return RelocationResult.Fail(fullJournalPath, "E_JOURNAL", "Backup path is outside the CleanSlate backup root.");
        }

        var policy = new PathSafetyPolicy();
        if (policy.GetProtection(source) != PathProtectionLevel.None)
        {
            return RelocationResult.Fail(source, "E_PATH_PROTECTED", "Source path is protected.");
        }

        if (source.Equals(destination, StringComparison.OrdinalIgnoreCase)
            || IsSameOrNested(source, destination)
            || IsSameOrNested(destination, source))
        {
            return RelocationResult.Fail(destination, "E_DEST_OVERLAP", "Source and destination overlap.");
        }

        var originalBackup = Path.Combine(backupRoot, "original");
        if (!Directory.Exists(originalBackup))
        {
            return RelocationResult.Fail(originalBackup, "E_BACKUP_MISSING", "Rollback backup not found.");
        }

        try
        {
            var (dirs, files) = CollectTree(originalBackup);

            // Restore the original source from the verified backup, replacing any partial source.
            if (Directory.Exists(source))
            {
                Directory.Delete(source, recursive: true);
            }

            var parent = Path.GetDirectoryName(source);
            if (!string.IsNullOrEmpty(parent))
            {
                Directory.CreateDirectory(parent);
            }

            CopyDirectory(originalBackup, source, dirs, files);
            VerifyCopiedTree(originalBackup, source, dirs, files);

            if (Directory.Exists(destination))
            {
                Directory.Delete(destination, recursive: true);
            }

            if (Directory.Exists(backupRoot))
            {
                Directory.Delete(backupRoot, recursive: true);
            }

            var rolledBack = journal with { Status = "RolledBack" };
            IndexJournal(rolledBack, fullJournalPath);
            return RelocationResult.Ok(rolledBack, fullJournalPath);
        }
        catch (Exception ex)
        {
            return RelocationResult.Fail(fullJournalPath, "E_ROLLBACK", ex.Message);
        }
    }

    private static bool IsSameOrNested(string parent, string child)
    {
        var parentWithSep = parent.TrimEnd('\\') + "\\";
        return child.StartsWith(parentWithSep, StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasFreeSpace(string pathForDrive, long requiredBytes)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(pathForDrive));
            if (string.IsNullOrEmpty(root))
            {
                return true;
            }

            return new DriveInfo(root).AvailableFreeSpace >= requiredBytes;
        }
        catch
        {
            return true;
        }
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
                throw new IOException("Directory contains a reparse point: " + dir);
            }

            dirs.Add(dir);
        }

        foreach (var file in Directory.EnumerateFiles(source, "*", option))
        {
            if (File.GetAttributes(file).HasFlag(FileAttributes.ReparsePoint))
            {
                throw new IOException("Directory contains a reparse point: " + file);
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
            if (!Directory.Exists(Path.Combine(dest, Path.GetRelativePath(source, dir))))
            {
                throw new IOException("Relocation verify failed (missing folder).");
            }
        }

        foreach (var file in files)
        {
            var target = Path.Combine(dest, Path.GetRelativePath(source, file));
            if (!File.Exists(target) || new FileInfo(file).Length != new FileInfo(target).Length)
            {
                throw new IOException("Relocation verify failed (size mismatch).");
            }

            using var a = File.OpenRead(file);
            using var b = File.OpenRead(target);
            var ha = SHA256.HashData(a);
            var hb = SHA256.HashData(b);
            if (!CryptographicOperations.FixedTimeEquals(ha, hb))
            {
                throw new IOException("Relocation verify failed (hash mismatch).");
            }
        }
    }
}

public sealed record RelocationJournal(
    string Source,
    string Destination,
    string BackupRoot,
    DateTime Utc,
    string Mode,
    string Status);

public sealed record RelocationRecord(
    string Source,
    string Destination,
    string BackupRoot,
    string JournalPath,
    DateTime Utc,
    string Mode,
    string Status);

public sealed record RelocationResult(bool Success, RelocationJournal? Journal, string? JournalPath, string? ErrorCode, string? ErrorMessage)
{
    public static RelocationResult Ok(RelocationJournal journal, string journalPath) => new(true, journal, journalPath, null, null);

    public static RelocationResult Fail(string path, string code, string message) =>
        new(false, null, null, code, $"{message} ({path})");
}