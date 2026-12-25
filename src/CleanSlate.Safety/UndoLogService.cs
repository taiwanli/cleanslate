using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CleanSlate.Core;

namespace CleanSlate.Safety;

/// <summary>
/// Persists undo log entries and exports registry .reg backups before deletion.
/// </summary>
public sealed class UndoLogService
{
    private readonly string _root;

    public UndoLogService(string? rootDirectory = null)
    {
        _root = rootDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "CleanSlate",
            "undo");
        Directory.CreateDirectory(_root);
    }

    public string Root => _root;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    public string BeginJob(string jobId, string mode, string? targetName = null)
    {
        var job = new UndoJob(
            JobId: jobId,
            Mode: mode,
            TargetName: targetName,
            UtcStarted: DateTime.UtcNow,
            Items: []);

        var path = JobPath(jobId);
        lock (_gate)
        {
            WriteAtomic(path, JsonSerializer.Serialize(job, JsonOptions));
        }

        return path;
    }

    public void Append(string jobId, UndoLogEntry entry)
    {
        var path = JobPath(jobId);
        lock (_gate)
        {
            var job = Load(jobId);
            if (job is null)
            {
                job = new UndoJob(jobId, "Unknown", null, DateTime.UtcNow, [entry]);
            }
            else
            {
                job = job with { Items = (job.Items ?? []).Append(entry).ToList() };
            }

            WriteAtomic(path, JsonSerializer.Serialize(job, JsonOptions));
        }
    }

    public UndoJob? Load(string jobId)
    {
        var path = JobPath(jobId);
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<UndoJob>(File.ReadAllText(path), JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    public IReadOnlyList<UndoJob> ListJobs()
    {
        if (!Directory.Exists(_root))
        {
            return [];
        }

        var jobs = new List<UndoJob>();
        foreach (var file in Directory.EnumerateFiles(_root, "undo-*.json"))
        {
            try
            {
                var job = JsonSerializer.Deserialize<UndoJob>(File.ReadAllText(file), JsonOptions);
                if (job is not null)
                {
                    jobs.Add(job);
                }
            }
            catch
            {
                // Skip corrupted undo files instead of hiding every other job.
            }
        }

        return jobs.OrderByDescending(j => j.UtcStarted).ToList();
    }

    /// <summary>Export a single registry key to .reg (best-effort via reg.exe).</summary>
    public string? BackupRegistryKey(string keyPath, string jobId)
    {
        try
        {
            if (!QuarantineService.IsValidJobId(jobId) || string.IsNullOrWhiteSpace(keyPath))
            {
                return null;
            }

            var backupDir = Path.Combine(_root, jobId, "reg");
            Directory.CreateDirectory(backupDir);

            // Normalize to reg.exe friendly: HKCU\Software\...
            var normalized = keyPath.Replace('/', '\\');
            if (normalized.StartsWith("HKEY_CURRENT_USER", StringComparison.OrdinalIgnoreCase))
            {
                normalized = "HKCU" + normalized["HKEY_CURRENT_USER".Length..];
            }
            else if (normalized.StartsWith("HKEY_LOCAL_MACHINE", StringComparison.OrdinalIgnoreCase))
            {
                normalized = "HKLM" + normalized["HKEY_LOCAL_MACHINE".Length..];
            }

            var safeName = RegexSafeFile(normalized);
            var outPath = Path.Combine(backupDir, safeName + ".reg");

            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = "reg.exe",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };

            psi.ArgumentList.Add("export");
            psi.ArgumentList.Add(normalized);
            psi.ArgumentList.Add(outPath);
            psi.ArgumentList.Add("/y");

            using var process = System.Diagnostics.Process.Start(psi);
            if (process is null)
            {
                return null;
            }

            if (!process.WaitForExit(10_000))
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                return null;
            }

            var info = new FileInfo(outPath);
            return process.ExitCode == 0 && info.Exists && info.Length > 0 ? outPath : null;
        }
        catch
        {
            return null;
        }
    }

    public void WriteServiceBackup(string jobId, string serviceName, int originalStart)
    {
        if (!QuarantineService.IsValidJobId(jobId))
        {
            return;
        }

        try
        {
            var dir = Path.Combine(_root, jobId);
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, "services.json");
            lock (_gate)
            {
                Dictionary<string, int> map;
                try
                {
                    map = File.Exists(path)
                        ? JsonSerializer.Deserialize<Dictionary<string, int>>(File.ReadAllText(path)) ?? []
                        : [];
                }
                catch
                {
                    map = [];
                }

                map[serviceName] = originalStart;
                WriteAtomic(path, JsonSerializer.Serialize(map, JsonOptions));
            }
        }
        catch
        {
            // best effort
        }
    }

    public IReadOnlyDictionary<string, int> LoadServiceBackups(string jobId)
    {
        try
        {
            if (!QuarantineService.IsValidJobId(jobId))
            {
                return new Dictionary<string, int>();
            }

            var path = Path.Combine(_root, jobId, "services.json");
            if (!File.Exists(path))
            {
                return new Dictionary<string, int>();
            }

            return JsonSerializer.Deserialize<Dictionary<string, int>>(File.ReadAllText(path))
                   ?? new Dictionary<string, int>();
        }
        catch
        {
            return new Dictionary<string, int>();
        }
    }

    private readonly object _gate = new();

    private static void WriteAtomic(string path, string content)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var temp = path + ".tmp";
        File.WriteAllText(temp, content, Encoding.UTF8);
        File.Move(temp, path, overwrite: true);
    }

    private string JobPath(string jobId) => Path.Combine(_root, $"undo-{Sanitize(jobId)}.json");

    private static string Sanitize(string jobId)
    {
        if (string.IsNullOrWhiteSpace(jobId))
        {
            return "invalid";
        }

        foreach (var c in Path.GetInvalidFileNameChars())
        {
            jobId = jobId.Replace(c, '_');
        }

        jobId = jobId.Replace("..", "_", StringComparison.Ordinal).Trim('.');
        return string.IsNullOrWhiteSpace(jobId) ? "invalid" : jobId;
    }

    private static string RegexSafeFile(string keyPath) =>
        Sanitize(keyPath.Replace('\\', '_').Replace('/', '_'));
}

public sealed record UndoJob(
    string JobId,
    string Mode,
    string? TargetName,
    DateTime UtcStarted,
    IReadOnlyList<UndoLogEntry> Items);

public sealed record UndoLogEntry(
    string Action,
    string PathOrKey,
    RiskLevel Risk,
    string Outcome,
    string? BackupPath,
    string? Message,
    DateTime Utc);
