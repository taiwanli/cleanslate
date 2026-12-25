using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using CleanSlate.Safety;
using Microsoft.Win32;

namespace CleanSlate.Uninstall;

public sealed record PendingQueueRecord(string Path, string RawSource, string? SourceTask, DateTime AddedUtc);

public sealed record LockingProcessInfo(int ProcessId, string AppName);

public sealed record PendingQueueEntry(
    int PairIndex,
    string RawSource,
    string SourcePath,
    string? Destination,
    bool IsDelete,
    bool IsCleanSlateOwned,
    string? SourceTask,
    DateTime? AddedUtc,
    bool StillExistsAfterReboot,
    IReadOnlyList<LockingProcessInfo> LockingProcesses)
{
    public string OperandText => IsDelete ? "重启后删除" : "重启后重命名";

    public string LockerText => LockingProcesses.Count == 0
        ? "未检测到占用进程"
        : string.Join("、", LockingProcesses.Select(p => $"{p.AppName} (PID {p.ProcessId})"));

    public string DisplayText
    {
        get
        {
            var origin = IsCleanSlateOwned
                ? $"来源 {SourceTask ?? "CleanSlate"}"
                : "其他软件写入（不可取消）";
            var added = AddedUtc is null ? string.Empty : $" · 加入 {AddedUtc.Value.ToLocalTime():MM-dd HH:mm}";
            var reboot = StillExistsAfterReboot ? " · 重启后仍存在" : string.Empty;
            return $"{SourcePath} · {OperandText} · {origin}{added}{reboot} · 占用：{LockerText}";
        }
    }
}

public sealed record PendingQueueSnapshot(
    IReadOnlyList<PendingQueueEntry> Entries,
    int RemovedAfterReboot,
    int StillPresentAfterReboot);

public sealed record PendingQueueCancelResult(bool Ok, string Message);

/// <summary>Storage abstraction for PendingFileRenameOperations so tests never touch the real registry value.</summary>
public interface IPendingOperationsStore
{
    string[] Read();

    bool Write(string[] values);
}

[SupportedOSPlatform("windows")]
public sealed class RegistryPendingOperationsStore : IPendingOperationsStore
{
    private const string KeyPath = @"SYSTEM\CurrentControlSet\Control\Session Manager";
    private const string ValueName = "PendingFileRenameOperations";

    public string[] Read()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(KeyPath);
            return key?.GetValue(ValueName) as string[] ?? [];
        }
        catch
        {
            return [];
        }
    }

    public bool Write(string[] values)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(KeyPath, writable: true);
            if (key is null)
            {
                return false;
            }

            if (values.Length == 0)
            {
                key.DeleteValue(ValueName, throwOnMissingValue: false);
            }
            else
            {
                key.SetValue(ValueName, values, RegistryValueKind.MultiString);
            }

            return true;
        }
        catch
        {
            return false;
        }
    }
}

/// <summary>
/// Schedules deletion of locked files on next reboot via PendingFileRenameOperations.
/// CleanSlate records the entries it owns so cancellation never removes entries written by other software.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class DelayedFileDeleter
{
    private readonly PathSafetyPolicy _policy = new();
    private readonly IPendingOperationsStore _store;
    private readonly string _stateRoot;
    private readonly object _gate = new();

    public DelayedFileDeleter(string? stateRoot = null, IPendingOperationsStore? store = null)
    {
        _stateRoot = Path.GetFullPath(stateRoot ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "CleanSlate",
            "pending"));
        _store = store ?? new RegistryPendingOperationsStore();
    }

    public bool ScheduleDelete(string path, bool isFolder = false, string? sourceTask = null)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return false;
            }

            var trimmed = path.Trim();
            if (!Path.IsPathFullyQualified(trimmed) || trimmed.StartsWith(@"\\", StringComparison.Ordinal))
            {
                return false;
            }

            var normalized = Path.GetFullPath(trimmed);
            if (!_policy.IsDeletionAllowed(normalized))
            {
                return false;
            }

            if (!File.Exists(normalized) && !Directory.Exists(normalized))
            {
                return false;
            }

            // Mark delete-on-reboot for files; folders need children first.
            if (isFolder && Directory.Exists(normalized))
            {
                var info = new DirectoryInfo(normalized);
                if (info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    return false;
                }

                var any = false;
                var options = new EnumerationOptions
                {
                    RecurseSubdirectories = true,
                    IgnoreInaccessible = true,
                    AttributesToSkip = FileAttributes.ReparsePoint,
                };
                foreach (var file in Directory.EnumerateFiles(normalized, "*", options))
                {
                    any |= ScheduleFile(file, sourceTask);
                }

                return any;
            }

            if (isFolder)
            {
                return false;
            }

            return ScheduleFile(normalized, sourceTask);
        }
        catch
        {
            return false;
        }
    }

    public IReadOnlyList<string> ListPending() => _store.Read().Where(v => !string.IsNullOrWhiteSpace(v)).ToList();

    public PendingQueueSnapshot ListQueue()
    {
        lock (_gate)
        {
            var raw = _store.Read();
            var records = LoadRecords();
            var recordByRaw = records
                .GroupBy(r => r.RawSource, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

            var entries = new List<PendingQueueEntry>();
            for (var i = 0; i + 1 < raw.Length; i += 2)
            {
                var sourceRaw = raw[i];
                var destRaw = raw[i + 1];
                if (string.IsNullOrWhiteSpace(sourceRaw))
                {
                    continue;
                }

                var isDelete = string.IsNullOrEmpty(destRaw);
                var sourcePath = NormalizeSourceRaw(sourceRaw);
                recordByRaw.TryGetValue(sourceRaw, out var record);
                var owned = isDelete && record is not null;
                var lockers = isDelete && PathExists(sourcePath)
                    ? RestartManagerQuery.Query(sourcePath)
                    : [];

                entries.Add(new PendingQueueEntry(
                    PairIndex: i,
                    RawSource: sourceRaw,
                    SourcePath: sourcePath,
                    Destination: isDelete ? null : destRaw,
                    IsDelete: isDelete,
                    IsCleanSlateOwned: owned,
                    SourceTask: owned ? record?.SourceTask : null,
                    AddedUtc: owned ? record?.AddedUtc : null,
                    StillExistsAfterReboot: false,
                    LockingProcesses: lockers));
            }

            // Reconcile previously scheduled entries with the post-reboot file system.
            var removedAfterReboot = 0;
            var stillAfterReboot = 0;
            var bootUtc = DateTime.UtcNow - TimeSpan.FromMilliseconds(Environment.TickCount64);
            var keptRecords = new List<PendingQueueRecord>();
            foreach (var record in records)
            {
                var exists = PathExists(record.Path);
                if (!exists)
                {
                    removedAfterReboot++;
                    continue;
                }

                if (record.AddedUtc < bootUtc)
                {
                    stillAfterReboot++;
                    var idx = entries.FindIndex(e => e.IsCleanSlateOwned
                        && e.RawSource.Equals(record.RawSource, StringComparison.OrdinalIgnoreCase));
                    if (idx >= 0)
                    {
                        entries[idx] = entries[idx] with { StillExistsAfterReboot = true };
                    }
                }

                keptRecords.Add(record);
            }

            if (keptRecords.Count != records.Count)
            {
                SaveRecords(keptRecords);
            }

            return new PendingQueueSnapshot(entries, removedAfterReboot, stillAfterReboot);
        }
    }

    public PendingQueueCancelResult CancelEntry(PendingQueueEntry entry)
    {
        if (!entry.IsCleanSlateOwned || !entry.IsDelete)
        {
            return new PendingQueueCancelResult(false, "该条目不是 CleanSlate 写入，不能从队列取消。");
        }

        lock (_gate)
        {
            var raw = _store.Read().ToList();
            var targetIndex = -1;
            for (var i = 0; i + 1 < raw.Count; i += 2)
            {
                if (raw[i].Equals(entry.RawSource, StringComparison.OrdinalIgnoreCase)
                    && string.IsNullOrEmpty(raw[i + 1]))
                {
                    targetIndex = i;
                    break;
                }
            }

            if (targetIndex < 0)
            {
                RemoveRecord(entry.RawSource);
                return new PendingQueueCancelResult(false, "队列条目已不存在，可能已被系统处理。");
            }

            raw.RemoveRange(targetIndex, 2);
            if (!_store.Write(raw.ToArray()))
            {
                return new PendingQueueCancelResult(false, "写入待删除队列失败，可能需要管理员权限。");
            }

            RemoveRecord(entry.RawSource);
            return new PendingQueueCancelResult(true, "已从待重启删除队列移除该条目。");
        }
    }

    private bool ScheduleFile(string path, string? sourceTask)
    {
        var normalized = Path.GetFullPath(path);
        var src = @"\??\" + normalized.TrimEnd('\\');
        var existing = _store.Read();

        for (var i = 0; i + 1 < existing.Length; i += 2)
        {
            if (existing[i].Equals(src, StringComparison.OrdinalIgnoreCase))
            {
                Remember(normalized, src, sourceTask);
                return true;
            }
        }

        var next = existing.Concat(new[] { src, string.Empty }).ToArray();
        if (!_store.Write(next))
        {
            return false;
        }

        Remember(normalized, src, sourceTask);
        return true;
    }

    private void Remember(string path, string rawSource, string? sourceTask)
    {
        lock (_gate)
        {
            var records = LoadRecords();
            if (records.Any(r => r.RawSource.Equals(rawSource, StringComparison.OrdinalIgnoreCase)))
            {
                return;
            }

            records.Add(new PendingQueueRecord(path, rawSource, sourceTask, DateTime.UtcNow));
            SaveRecords(records);
        }
    }

    private void RemoveRecord(string rawSource)
    {
        var records = LoadRecords();
        records.RemoveAll(r => r.RawSource.Equals(rawSource, StringComparison.OrdinalIgnoreCase));
        SaveRecords(records);
    }

    private string StateFile => Path.Combine(_stateRoot, "queue.json");

    private List<PendingQueueRecord> LoadRecords()
    {
        try
        {
            if (!File.Exists(StateFile))
            {
                return [];
            }

            return JsonSerializer.Deserialize<List<PendingQueueRecord>>(File.ReadAllText(StateFile)) ?? [];
        }
        catch
        {
            return [];
        }
    }

    private void SaveRecords(List<PendingQueueRecord> records)
    {
        try
        {
            Directory.CreateDirectory(_stateRoot);
            File.WriteAllText(StateFile, JsonSerializer.Serialize(records, new JsonSerializerOptions { WriteIndented = true }), Encoding.UTF8);
        }
        catch
        {
            // Index is best-effort; registry entries still show up as foreign entries.
        }
    }

    private static string NormalizeSourceRaw(string raw)
    {
        var value = raw.Trim();
        if (value.StartsWith(@"\??\", StringComparison.Ordinal))
        {
            value = value[4..];
        }

        return value.Replace('/', '\\');
    }

    private static bool PathExists(string path)
    {
        try
        {
            return File.Exists(path) || Directory.Exists(path);
        }
        catch
        {
            return false;
        }
    }
}

internal static class RestartManagerQuery
{
    private const int ErrorMoreData = 234;
    private const int MaxProcesses = 128;

    [StructLayout(LayoutKind.Sequential)]
    private struct FILETIME
    {
        public uint Low;
        public uint High;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RM_UNIQUE_PROCESS
    {
        public int ProcessId;
        public FILETIME ProcessStartTime;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct RM_PROCESS_INFO
    {
        public RM_UNIQUE_PROCESS Process;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string AppName;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string ServiceShortName;

        public int ApplicationType;
        public uint AppStatus;
        public uint TSSessionId;

        [MarshalAs(UnmanagedType.Bool)]
        public bool Restartable;
    }

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmStartSession(out uint pSessionHandle, int dwSessionFlags, StringBuilder strSessionKey);

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmRegisterResources(
        uint pSessionHandle,
        uint nFiles,
        string[]? rgsFilenames,
        uint nApplications,
        IntPtr? rgApplications,
        uint nServices,
        IntPtr? rgsServiceNames);

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmGetList(
        uint dwSessionHandle,
        out uint pnProcInfoNeeded,
        ref uint pnProcInfo,
        [In, Out] RM_PROCESS_INFO[]? rgAffectedApps,
        out uint lpdwRebootReasons);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmEndSession(uint pSessionHandle);

    public static IReadOnlyList<LockingProcessInfo> Query(string path)
    {
        var handle = 0u;
        try
        {
            var key = new StringBuilder(33);
            if (RmStartSession(out handle, 0, key) != 0)
            {
                return [];
            }

            if (RmRegisterResources(handle, 1, [path], 0, null, 0, null) != 0)
            {
                return [];
            }

            var needed = 0u;
            var count = 0u;
            var result = RmGetList(handle, out needed, ref count, null, out _);
            if (result == 0)
            {
                return [];
            }

            if (result != ErrorMoreData || needed == 0)
            {
                return [];
            }

            count = Math.Min(needed, MaxProcesses);
            var info = new RM_PROCESS_INFO[count];
            result = RmGetList(handle, out needed, ref count, info, out _);
            if (result != 0)
            {
                return [];
            }

            return info.Take((int)count)
                .Where(i => i.Process.ProcessId > 0)
                .Select(i => new LockingProcessInfo(i.Process.ProcessId, string.IsNullOrWhiteSpace(i.AppName) ? $"PID {i.Process.ProcessId}" : i.AppName))
                .DistinctBy(p => p.ProcessId)
                .ToList();
        }
        catch
        {
            return [];
        }
        finally
        {
            if (handle != 0)
            {
                RmEndSession(handle);
            }
        }
    }
}