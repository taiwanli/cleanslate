using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CleanSlate.Inventory;

/// <summary>
/// Install monitor: snapshot file/registry markers before and after an installer to map changes.
/// </summary>
public sealed class InstallMonitor
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public InstallSnapshot Capture(string label, IEnumerable<string>? roots = null, CancellationToken ct = default)
    {
        var scanRoots = (roots ?? DefaultRoots()).ToList();
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var dirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var dirOptions = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            MaxRecursionDepth = 3,
            AttributesToSkip = FileAttributes.ReparsePoint,
        };
        var fileOptions = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            MaxRecursionDepth = 3,
            AttributesToSkip = FileAttributes.ReparsePoint,
        };

        foreach (var root in scanRoots)
        {
            ct.ThrowIfCancellationRequested();
            if (files.Count >= 200_000)
            {
                break;
            }

            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
            {
                continue;
            }

            try
            {
                foreach (var dir in Directory.EnumerateDirectories(root, "*", dirOptions))
                {
                    ct.ThrowIfCancellationRequested();
                    dirs.Add(dir);
                    if (dirs.Count >= 200_000)
                    {
                        break;
                    }
                }
            }
            catch
            {
                // skip inaccessible or disappearing directories
            }

            try
            {
                foreach (var file in Directory.EnumerateFiles(root, "*", fileOptions))
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        var info = new FileInfo(file);
                        files[file] = $"{info.Length}:{info.LastWriteTimeUtc.Ticks}";
                    }
                    catch
                    {
                        // skip file that vanished or is unreadable
                    }

                    if (files.Count >= 200_000)
                    {
                        break;
                    }
                }
            }
            catch
            {
                // skip inaccessible or disappearing files
            }
        }

        return new InstallSnapshot(
            Label: label,
            Utc: DateTime.UtcNow,
            Roots: scanRoots,
            Files: files,
            Directories: dirs.ToList());
    }

    public InstallDiff Diff(InstallSnapshot before, InstallSnapshot after)
    {
        var beforeFiles = before.Files ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var afterFiles = after.Files ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var beforeDirs = before.Directories ?? [];
        var afterDirs = after.Directories ?? [];
        var addedFiles = afterFiles.Keys.Where(k => !beforeFiles.ContainsKey(k)).ToList();
        var removedFiles = beforeFiles.Keys.Where(k => !afterFiles.ContainsKey(k)).ToList();
        var changedFiles = beforeFiles
            .Where(kv => afterFiles.TryGetValue(kv.Key, out var v) && v != kv.Value)
            .Select(kv => kv.Key)
            .ToList();
        var addedDirs = afterDirs.Where(d => !beforeDirs.Contains(d)).ToList();
        var removedDirs = beforeDirs.Where(d => !afterDirs.Contains(d)).ToList();

        return new InstallDiff(
            BeforeLabel: before.Label,
            AfterLabel: after.Label,
            AddedFiles: addedFiles,
            ChangedFiles: changedFiles,
            RemovedFiles: removedFiles,
            AddedDirectories: addedDirs,
            RemovedDirectories: removedDirs);
    }

    public string Save(InstallSnapshot snapshot, string directory)
    {
        Directory.CreateDirectory(directory);
        var safeLabel = Sanitize(snapshot.Label);
        var path = Path.Combine(directory, $"snapshot-{safeLabel}-{snapshot.Utc:yyyyMMddHHmmss}.json");
        File.WriteAllText(path, JsonSerializer.Serialize(snapshot, Json), Encoding.UTF8);
        return path;
    }

    public InstallSnapshot? Load(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                return null;
            }

            return JsonSerializer.Deserialize<InstallSnapshot>(File.ReadAllText(path), Json);
        }
        catch
        {
            return null;
        }
    }

    private static IEnumerable<string> DefaultRoots()
    {
        yield return Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        yield return Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        yield return Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        yield return Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        yield return Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
    }

    private static string Sanitize(string s)
    {
        if (string.IsNullOrWhiteSpace(s))
        {
            return "snapshot";
        }

        foreach (var c in Path.GetInvalidFileNameChars())
        {
            s = s.Replace(c, '_');
        }

        s = s.Trim().TrimEnd('.');
        if (s.Length > 50)
        {
            s = s[..50];
        }

        return s.Length == 0 ? "snapshot" : s;
    }
}

public sealed record InstallSnapshot(
    string Label,
    DateTime Utc,
    IReadOnlyList<string> Roots,
    Dictionary<string, string> Files,
    IReadOnlyList<string> Directories);

public sealed record InstallDiff(
    string BeforeLabel,
    string AfterLabel,
    IReadOnlyList<string> AddedFiles,
    IReadOnlyList<string> ChangedFiles,
    IReadOnlyList<string> RemovedFiles,
    IReadOnlyList<string> AddedDirectories,
    IReadOnlyList<string> RemovedDirectories)
{
    public int TotalChanges => AddedFiles.Count + ChangedFiles.Count + RemovedFiles.Count
                               + AddedDirectories.Count + RemovedDirectories.Count;
}
