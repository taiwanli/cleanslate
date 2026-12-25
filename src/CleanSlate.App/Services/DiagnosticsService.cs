using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace CleanSlate.App.Services;

/// <summary>
/// Builds a local diagnostics ZIP containing environment data, settings, recent logs, quarantine
/// summary, undo job summary and recent cleanup reports. No network upload is performed.
/// </summary>
public sealed class DiagnosticsService
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
    };

    private readonly string _outputDirectory;
    private readonly CleanupWorkflowService _workflow;
    private readonly AppSettingsService _settings;

    public DiagnosticsService(
        CleanupWorkflowService workflow,
        AppSettingsService settings,
        string? outputDirectory = null)
    {
        _workflow = workflow;
        _settings = settings;
        _outputDirectory = Path.GetFullPath(outputDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "CleanSlate",
            "diagnostics"));
    }

    public string CreateZip(DateTime? utcNow = null)
    {
        Directory.CreateDirectory(_outputDirectory);
        var stamp = (utcNow ?? DateTime.UtcNow).ToString("yyyyMMdd-HHmmss");
        var zipPath = Path.Combine(_outputDirectory, $"CleanSlate-diagnostics-{stamp}.zip");
        if (File.Exists(zipPath))
        {
            zipPath = Path.Combine(_outputDirectory, $"CleanSlate-diagnostics-{stamp}-{Guid.NewGuid():N}.zip");
        }

        using var fs = new FileStream(zipPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Create);

        var appVersion = UpdateCheckService.GetCurrentVersion();
        WriteJson(zip, "environment.json", new
        {
            Application = "CleanSlate",
            Version = appVersion,
            Os = Environment.OSVersion.ToString(),
            OsArchitecture = System.Runtime.InteropServices.RuntimeInformation.OSArchitecture.ToString(),
            ProcessArchitecture = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString(),
            DotNet = Environment.Version.ToString(),
            Machine = Environment.MachineName,
            User = Environment.UserName,
            Utc = DateTime.UtcNow,
            Culture = System.Globalization.CultureInfo.CurrentUICulture.Name,
        });

        WriteJson(zip, "settings.json", _settings.Current);

        try
        {
            var quarantine = _workflow.Quarantine.ListItems()
                .Select(i => new
                {
                    i.JobId,
                    i.Kind,
                    i.SourcePath,
                    i.Reason,
                    Utc = i.UtcTimestamp,
                    i.SizeBytes,
                    i.Restorable,
                })
                .ToList();
            WriteJson(zip, "quarantine-summary.json", new
            {
                Root = _workflow.Quarantine.Root,
                TotalBytes = quarantine.Sum(i => i.SizeBytes),
                Count = quarantine.Count,
                Items = quarantine,
            });
        }
        catch (Exception ex)
        {
            WriteText(zip, "quarantine-summary.error.txt", ex.ToString());
        }

        try
        {
            var jobs = _workflow.UndoLog.ListJobs().Take(20).Select(j => new
            {
                j.JobId,
                j.Mode,
                j.TargetName,
                j.UtcStarted,
                ItemCount = j.Items?.Count ?? 0,
                Failures = j.Items?.Where(i => i.Action is "Fail" or "Skip" or "Skipped")
                    .Select(i => new { i.Action, Path = i.PathOrKey, i.Message })
                    .Take(50)
                    .ToList(),
            }).ToList();
            WriteJson(zip, "undo-summary.json", jobs);
        }
        catch (Exception ex)
        {
            WriteText(zip, "undo-summary.error.txt", ex.ToString());
        }

        // Diagnostic only: include the last few cleanup report JSON files if they exist.
        try
        {
            var reportDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "CleanSlate",
                "reports");
            if (Directory.Exists(reportDir))
            {
                foreach (var report in Directory.EnumerateFiles(reportDir, "*.json")
                             .OrderByDescending(File.GetLastWriteTimeUtc)
                             .Take(3))
                {
                    AddFileIfSmall(zip, "reports/" + Path.GetFileName(report), report, 2 * 1024 * 1024);
                }
            }
        }
        catch
        {
            // reports are optional
        }

        try
        {
            var logPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "CleanSlate",
                "logs",
                "startup.log");
            if (File.Exists(logPath))
            {
                var lines = ReadTailLines(logPath, 200);
                WriteText(zip, "logs/startup.tail.log", string.Join(Environment.NewLine, lines));
            }
        }
        catch
        {
            // logs are optional
        }

        return zipPath;
    }

    private static void WriteJson(ZipArchive zip, string name, object value) =>
        WriteText(zip, name, JsonSerializer.Serialize(value, Json));

    private static void WriteText(ZipArchive zip, string name, string content)
    {
        var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
        using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
        writer.Write(content);
    }

    private static void AddFileIfSmall(ZipArchive zip, string entryName, string sourcePath, long maxBytes)
    {
        try
        {
            var info = new FileInfo(sourcePath);
            if (!info.Exists || info.Length > maxBytes)
            {
                return;
            }

            var entry = zip.CreateEntry(entryName, CompressionLevel.Optimal);
            using var output = entry.Open();
            using var input = File.OpenRead(sourcePath);
            input.CopyTo(output);
        }
        catch
        {
            // skip unreadable report
        }
    }

    private static IReadOnlyList<string> ReadTailLines(string path, int maxLines)
    {
        var queue = new Queue<string>(maxLines + 1);
        foreach (var line in File.ReadLines(path))
        {
            queue.Enqueue(line);
            if (queue.Count > maxLines)
            {
                queue.Dequeue();
            }
        }

        return queue.ToList();
    }
}