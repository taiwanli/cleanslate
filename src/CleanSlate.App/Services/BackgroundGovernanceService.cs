using System.Diagnostics;
using System.IO;
using System.Runtime.Versioning;
using System.ServiceProcess;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CleanSlate.Leftover;
using CleanSlate.Safety;
using Microsoft.Win32;

namespace CleanSlate.App.Services;

public sealed record ServiceGovernanceItem(
    string Name,
    string DisplayName,
    int StartType,
    string Account,
    bool Running,
    bool Protected)
{
    public string StartTypeText => StartType switch
    {
        0 => "引导启动",
        1 => "系统启动",
        2 => "自动",
        3 => "手动",
        4 => "已禁用",
        _ => "未知 (" + StartType + ")",
    };

    public string DisplayText => $"{DisplayName} ({Name}) · {StartTypeText} · 账户 {Account} · {(Running ? "运行中" : "已停止")} · {(Protected ? "系统保护" : "可治理")}";
}

public sealed record DisabledServiceRecord(
    string Id,
    string ServiceName,
    string DisplayName,
    int OriginalStart,
    string Account,
    bool WasRunning,
    DateTime UtcDisabled,
    string? JobId)
{
    public string DisplayText => $"{DisplayName} ({ServiceName}) · 原启动类型 {OriginalStart} · 账户 {Account} · {(WasRunning ? "原运行中" : "原已停止")} · {UtcDisabled.ToLocalTime():MM-dd HH:mm}";
}

public sealed record ScheduledTaskGovernanceItem(
    string Name,
    string Path,
    bool Enabled,
    bool Protected)
{
    public string DisplayText => $"{Name} · {Path} · {(Enabled ? "已启用" : "已禁用")} · {(Protected ? "系统保护" : "可治理")}";
}

public sealed record DisabledTaskRecord(
    string Id,
    string Name,
    string TaskPath,
    string BackupXmlPath,
    bool OriginalEnabled,
    DateTime UtcDisabled,
    string? JobId)
{
    public string DisplayText => $"{Name} · {TaskPath} · 备份 {Path.GetFileName(BackupXmlPath)} · {UtcDisabled.ToLocalTime():MM-dd HH:mm}";
}

public sealed record ExtensionGovernanceItem(
    string Browser,
    string Profile,
    string Name,
    string? Version,
    string ExtensionId,
    string InstallPath,
    bool Enabled)
{
    public string DisplayText => $"{Browser} · {Name} {(Version is null ? string.Empty : "v" + Version)} · {Profile} · {(Enabled ? "已启用" : "已禁用")}";
}

public sealed record GovernanceResult(bool Ok, string Message, string? Id = null)
{
    public static GovernanceResult Success(string message, string? id = null) => new(true, message, id);

    public static GovernanceResult Fail(string message) => new(false, message);
}

public sealed record ScheduledTaskRaw(string Name, string Path, bool Enabled);

/// <summary>Abstraction over Task Scheduler COM so tests can verify backup/restore without touching real tasks.</summary>
public interface IScheduledTaskBackend
{
    IReadOnlyList<ScheduledTaskRaw> List();

    string? ExportXml(string taskPath);

    bool Disable(string taskPath);

    bool Restore(string taskPath, string xmlFilePath);
}

[SupportedOSPlatform("windows")]
public sealed class ComScheduledTaskBackend : IScheduledTaskBackend
{
    public IReadOnlyList<ScheduledTaskRaw> List()
    {
        var result = new List<ScheduledTaskRaw>();
        try
        {
            var type = Type.GetTypeFromProgID("Schedule.Service");
            if (type is null)
            {
                return result;
            }

            dynamic service = Activator.CreateInstance(type)!;
            service.Connect();
            dynamic root = service.GetFolder("\\");
            dynamic tasks = root.GetTasks(1);
            foreach (dynamic task in tasks)
            {
                try
                {
                    string name = task.Name;
                    string path = task.Path;
                    bool enabled = task.Enabled;
                    result.Add(new ScheduledTaskRaw(name, path, enabled));
                }
                catch
                {
                    // skip individual unreadable task
                }
            }
        }
        catch
        {
            // COM unavailable; caller sees empty list
        }

        return result;
    }

    public string? ExportXml(string taskPath)
    {
        try
        {
            var type = Type.GetTypeFromProgID("Schedule.Service");
            if (type is null)
            {
                return null;
            }

            dynamic service = Activator.CreateInstance(type)!;
            service.Connect();
            dynamic root = service.GetFolder("\\");
            dynamic task = root.GetTask(taskPath.TrimStart('\\'));
            string xml = task.Xml;
            return string.IsNullOrWhiteSpace(xml) ? null : xml;
        }
        catch
        {
            return null;
        }
    }

    public bool Disable(string taskPath)
    {
        try
        {
            var type = Type.GetTypeFromProgID("Schedule.Service");
            if (type is null)
            {
                return false;
            }

            dynamic service = Activator.CreateInstance(type)!;
            service.Connect();
            dynamic root = service.GetFolder("\\");
            dynamic task = root.GetTask(taskPath.TrimStart('\\'));
            task.Enabled = false;
            return true;
        }
        catch
        {
            return false;
        }
    }

    public bool Restore(string taskPath, string xmlFilePath)
    {
        try
        {
            var psi = new ProcessStartInfo("schtasks.exe")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("/Create");
            psi.ArgumentList.Add("/TN");
            psi.ArgumentList.Add(taskPath);
            psi.ArgumentList.Add("/XML");
            psi.ArgumentList.Add(xmlFilePath);
            psi.ArgumentList.Add("/F");
            using var process = Process.Start(psi);
            if (process is null)
            {
                return false;
            }

            process.WaitForExit(30000);
            return process.HasExited && process.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }
}

/// <summary>
/// Governance for Windows services, scheduled tasks and browser extensions.
/// Backs up original service start type/account/state and scheduled task XML before every change.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class BackgroundGovernanceService
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly string _root;
    private readonly IScheduledTaskBackend _tasks;
    private readonly object _gate = new();

    public BackgroundGovernanceService(string? root = null, IScheduledTaskBackend? taskBackend = null)
    {
        _root = Path.GetFullPath(root ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "CleanSlate",
            "governance"));
        _tasks = taskBackend ?? new ComScheduledTaskBackend();
    }

    public string Root => _root;

    public IReadOnlyList<ServiceGovernanceItem> ListServices()
    {
        var cleanup = new ServiceCleanup();
        var result = new List<ServiceGovernanceItem>();
        try
        {
            foreach (var sc in ServiceController.GetServices())
            {
                using (sc)
                {
                    try
                    {
                        var name = sc.ServiceName;
                        var (start, account) = ReadServiceRegistry(name);
                        bool running;
                        try
                        {
                            running = sc.Status is ServiceControllerStatus.Running or ServiceControllerStatus.StartPending;
                        }
                        catch
                        {
                            running = false;
                        }

                        result.Add(new ServiceGovernanceItem(
                            name,
                            sc.DisplayName,
                            start,
                            account,
                            running,
                            cleanup.IsProtected(name)));
                    }
                    catch
                    {
                        // skip unreadable service
                    }
                }
            }
        }
        catch
        {
            // service enumeration failed
        }

        return result.OrderBy(s => s.Protected).ThenBy(s => s.DisplayName, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public IReadOnlyList<DisabledServiceRecord> ListDisabledServices()
    {
        lock (_gate)
        {
            return LoadServices();
        }
    }

    public GovernanceResult DisableService(string serviceName, string? jobId = null)
    {
        var cleanup = new ServiceCleanup();
        if (!ServiceCleanup.IsValidServiceName(serviceName))
        {
            return GovernanceResult.Fail("服务名无效。");
        }

        if (cleanup.IsProtected(serviceName))
        {
            return GovernanceResult.Fail("系统关键服务受保护，禁止禁用。");
        }

        var (originalStart, account) = ReadServiceRegistry(serviceName);
        if (originalStart < 0)
        {
            return GovernanceResult.Fail("无法读取服务启动类型，可能服务不存在或权限不足。");
        }

        if (originalStart == 4)
        {
            return GovernanceResult.Fail("服务已是禁用状态。");
        }

        var wasRunning = false;
        try
        {
            using var sc = new ServiceController(serviceName);
            wasRunning = sc.Status is ServiceControllerStatus.Running or ServiceControllerStatus.StartPending;
        }
        catch
        {
            // status unknown -> treat as not running
        }

        if (wasRunning)
        {
            var stop = cleanup.Stop(serviceName);
            if (!stop.Ok)
            {
                return GovernanceResult.Fail("停止服务失败：" + stop.Message);
            }
        }

        var disable = cleanup.Disable(serviceName, out var capturedStart);
        if (!disable.Ok)
        {
            return GovernanceResult.Fail("禁用服务失败：" + disable.Message);
        }

        var id = Guid.NewGuid().ToString("N")[..12];
        var record = new DisabledServiceRecord(
            id,
            serviceName,
            SafeDisplayName(serviceName),
            capturedStart ?? originalStart,
            account,
            wasRunning,
            DateTime.UtcNow,
            jobId);

        lock (_gate)
        {
            var list = LoadServices();
            list.Add(record);
            SaveServices(list);
        }

        return GovernanceResult.Success($"已禁用服务 {record.DisplayName}（原启动类型 {record.OriginalStart}，账户 {account}，{(wasRunning ? "原为运行中" : "原为已停止")}）。", id);
    }

    public GovernanceResult RestoreService(string id)
    {
        DisabledServiceRecord? record;
        lock (_gate)
        {
            record = LoadServices().FirstOrDefault(r => string.Equals(r.Id, id, StringComparison.OrdinalIgnoreCase));
        }

        if (record is null)
        {
            return GovernanceResult.Fail("未找到已禁用服务记录。");
        }

        var cleanup = new ServiceCleanup();
        if (cleanup.IsProtected(record.ServiceName))
        {
            return GovernanceResult.Fail("系统关键服务受保护，拒绝修改。");
        }

        var restore = cleanup.RestoreStart(record.ServiceName, record.OriginalStart);
        if (!restore.Ok)
        {
            return GovernanceResult.Fail("恢复启动类型失败：" + restore.Message);
        }

        var startNote = string.Empty;
        if (record.WasRunning)
        {
            try
            {
                using var sc = new ServiceController(record.ServiceName);
                if (sc.Status == ServiceControllerStatus.Stopped)
                {
                    sc.Start();
                    sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(15));
                }
            }
            catch (Exception ex)
            {
                return GovernanceResult.Fail("启动类型已恢复，但重新启动服务失败：" + ex.Message + "；记录保留，可重试。");
            }

            startNote = "，已重新启动服务";
        }

        lock (_gate)
        {
            var list = LoadServices();
            list.RemoveAll(r => string.Equals(r.Id, id, StringComparison.OrdinalIgnoreCase));
            SaveServices(list);
        }

        return GovernanceResult.Success($"已恢复服务 {record.DisplayName} 的启动类型 {record.OriginalStart}{startNote}。");
    }

    public IReadOnlyList<ScheduledTaskGovernanceItem> ListScheduledTasks()
    {
        var result = new List<ScheduledTaskGovernanceItem>();
        foreach (var task in _tasks.List())
        {
            if (string.IsNullOrWhiteSpace(task.Path))
            {
                continue;
            }

            result.Add(new ScheduledTaskGovernanceItem(task.Name, task.Path, task.Enabled, IsProtectedTask(task.Path)));
        }

        return result.OrderBy(t => t.Protected).ThenBy(t => t.Path, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public IReadOnlyList<DisabledTaskRecord> ListDisabledTasks()
    {
        lock (_gate)
        {
            return LoadTasks();
        }
    }

    public GovernanceResult DisableScheduledTask(string taskPath, string? jobId = null)
    {
        if (!IsValidTaskPath(taskPath))
        {
            return GovernanceResult.Fail("计划任务路径无效。");
        }

        if (IsProtectedTask(taskPath))
        {
            return GovernanceResult.Fail("系统计划任务受保护，禁止禁用。");
        }

        var xml = _tasks.ExportXml(taskPath);
        if (string.IsNullOrWhiteSpace(xml))
        {
            return GovernanceResult.Fail("导出计划任务 XML 失败，未禁用任务。");
        }

        var tasksDir = Path.Combine(_root, "tasks");
        var id = Guid.NewGuid().ToString("N")[..12];
        var backupPath = Path.Combine(tasksDir, id + ".xml");
        try
        {
            Directory.CreateDirectory(tasksDir);
            File.WriteAllText(backupPath, xml, Encoding.UTF8);
        }
        catch (Exception ex)
        {
            return GovernanceResult.Fail("保存计划任务 XML 备份失败：" + ex.Message);
        }

        if (!_tasks.Disable(taskPath))
        {
            return GovernanceResult.Fail("禁用计划任务失败，备份已保留：" + backupPath);
        }

        var name = taskPath.TrimStart('\\').Split('\\').LastOrDefault() ?? taskPath;
        var record = new DisabledTaskRecord(id, name, taskPath, backupPath, true, DateTime.UtcNow, jobId);
        lock (_gate)
        {
            var list = LoadTasks();
            list.Add(record);
            SaveTasks(list);
        }

        return GovernanceResult.Success($"已禁用计划任务 {taskPath}，XML 已备份。", id);
    }

    public GovernanceResult RestoreScheduledTask(string id)
    {
        DisabledTaskRecord? record;
        lock (_gate)
        {
            record = LoadTasks().FirstOrDefault(r => string.Equals(r.Id, id, StringComparison.OrdinalIgnoreCase));
        }

        if (record is null)
        {
            return GovernanceResult.Fail("未找到已禁用计划任务记录。");
        }

        if (!File.Exists(record.BackupXmlPath))
        {
            return GovernanceResult.Fail("计划任务 XML 备份文件不存在：" + record.BackupXmlPath);
        }

        if (!_tasks.Restore(record.TaskPath, record.BackupXmlPath))
        {
            return GovernanceResult.Fail("恢复计划任务失败，记录保留。");
        }

        lock (_gate)
        {
            var list = LoadTasks();
            list.RemoveAll(r => string.Equals(r.Id, id, StringComparison.OrdinalIgnoreCase));
            SaveTasks(list);
        }

        return GovernanceResult.Success($"已恢复计划任务 {record.TaskPath}。");
    }

    public IReadOnlyList<ExtensionGovernanceItem> ListExtensions()
    {
        const string suffix = ".disabled-cleanslate";
        var inventory = new BrowserExtensionInventory();
        return inventory.Scan()
            .Select(e => new ExtensionGovernanceItem(
                e.Browser,
                e.Profile,
                e.Name,
                e.Version,
                e.ExtensionId,
                e.InstallPath ?? string.Empty,
                !(e.InstallPath ?? string.Empty).EndsWith(suffix, StringComparison.OrdinalIgnoreCase)))
            .ToList();
    }

    public static bool IsProtectedTask(string? taskPath)
    {
        if (string.IsNullOrWhiteSpace(taskPath))
        {
            return true;
        }

        var normalized = taskPath.Trim();
        return normalized.StartsWith(@"\Microsoft\Windows\", StringComparison.OrdinalIgnoreCase)
            || normalized.StartsWith(@"\Microsoft\", StringComparison.OrdinalIgnoreCase)
            || normalized.Equals(@"\Microsoft\Windows", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsValidTaskPath(string? taskPath)
    {
        if (string.IsNullOrWhiteSpace(taskPath) || !taskPath.StartsWith('\\') || taskPath.Length < 2)
        {
            return false;
        }

        return taskPath.IndexOfAny(['"', '\r', '\n', '*', '?']) < 0 && !taskPath.Contains("..", StringComparison.Ordinal);
    }

    private static (int StartType, string Account) ReadServiceRegistry(string serviceName)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + serviceName);
            if (key is null)
            {
                return (-1, string.Empty);
            }

            var start = key.GetValue("Start") is int value ? value : -1;
            var account = key.GetValue("ObjectName", "LocalSystem", RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
            return (start, string.IsNullOrWhiteSpace(account) ? "LocalSystem" : account);
        }
        catch
        {
            return (-1, string.Empty);
        }
    }

    private static string SafeDisplayName(string serviceName)
    {
        try
        {
            using var sc = new ServiceController(serviceName);
            return string.IsNullOrWhiteSpace(sc.DisplayName) ? serviceName : sc.DisplayName;
        }
        catch
        {
            return serviceName;
        }
    }

    private string ServicesIndex => Path.Combine(_root, "disabled-services.json");
    private string TasksIndex => Path.Combine(_root, "disabled-tasks.json");

    private List<DisabledServiceRecord> LoadServices() => LoadJson<DisabledServiceRecord>(ServicesIndex);

    private void SaveServices(List<DisabledServiceRecord> list) => SaveJson(ServicesIndex, list);

    private List<DisabledTaskRecord> LoadTasks() => LoadJson<DisabledTaskRecord>(TasksIndex);

    private void SaveTasks(List<DisabledTaskRecord> list) => SaveJson(TasksIndex, list);

    private static List<T> LoadJson<T>(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return [];
            }

            return JsonSerializer.Deserialize<List<T>>(File.ReadAllText(path), Json) ?? [];
        }
        catch
        {
            return [];
        }
    }

    private static void SaveJson<T>(string path, List<T> list)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(list, Json), Encoding.UTF8);
        File.Move(temp, path, overwrite: true);
    }
}