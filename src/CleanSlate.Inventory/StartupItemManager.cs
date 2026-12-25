using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32;

namespace CleanSlate.Inventory;

/// <summary>
/// Disables and restores startup entries without deleting them permanently. Registry Run values
/// are saved as typed backups; startup-folder shortcuts are moved into a backup folder.
/// Only the standard Run keys and Startup folders are accepted as targets.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class StartupItemManager
{
    private static readonly (string Hive, string Path)[] RunKeys =
    [
        ("HKCU", @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run"),
        ("HKCU", @"SOFTWARE\Microsoft\Windows\CurrentVersion\RunOnce"),
        ("HKLM", @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run"),
        ("HKLM", @"SOFTWARE\Microsoft\Windows\CurrentVersion\RunOnce"),
        ("HKLM", @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Run"),
    ];

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly string _root;
    private readonly object _gate = new();

    public StartupItemManager(string? rootDirectory = null)
    {
        _root = Path.GetFullPath(rootDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "CleanSlate",
            "startup"));
        Directory.CreateDirectory(_root);
        Directory.CreateDirectory(Path.Combine(_root, "files"));
    }

    public string Root => _root;

    public IReadOnlyList<DisabledStartupItem> ListDisabled()
    {
        lock (_gate)
        {
            return LoadIndex();
        }
    }

    public StartupOperationResult Disable(StartupItem item, string? jobId = null)
    {
        if (item is null || string.IsNullOrWhiteSpace(item.Name) || string.IsNullOrWhiteSpace(item.RegistryPath))
        {
            return StartupOperationResult.Fail("E_INVALID", "无效的启动项。");
        }

        if (item.RegistryPath.StartsWith("HK", StringComparison.OrdinalIgnoreCase))
        {
            return DisableRegistry(item, jobId);
        }

        return DisableFolder(item, jobId);
    }

    public StartupOperationResult Restore(string id)
    {
        DisabledStartupItem? record;
        lock (_gate)
        {
            record = LoadIndex().FirstOrDefault(r => string.Equals(r.Id, id, StringComparison.OrdinalIgnoreCase));
        }

        if (record is null)
        {
            return StartupOperationResult.Fail("E_NOT_FOUND", "未找到已禁用的启动项。");
        }

        return record.Kind == StartupKind.Folder
            ? RestoreFolder(record)
            : RestoreRegistry(record);
    }

    private StartupOperationResult DisableRegistry(StartupItem item, string? jobId)
    {
        if (!TryParseRunValue(item.RegistryPath, out var hiveName, out var subKey, out var valueName))
        {
            return StartupOperationResult.Fail("E_UNSUPPORTED", "只允许禁用标准 Run/RunOnce 启动项。");
        }

        try
        {
            using var root = OpenHive(hiveName);
            using var key = root.OpenSubKey(subKey, writable: true);
            if (key is null)
            {
                return StartupOperationResult.Fail("E_NOT_FOUND", "启动项注册表键不存在。");
            }

            var data = key.GetValue(valueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            if (data is not (string or string[]))
            {
                return StartupOperationResult.Fail("E_KIND", "不支持的启动项值类型。");
            }

            var kind = key.GetValueKind(valueName);
            var record = new DisabledStartupItem(
                Id: Guid.NewGuid().ToString("N")[..12],
                Name: item.Name,
                Command: item.Command,
                RegistryPath: item.RegistryPath,
                Kind: StartupKind.Registry,
                BackupPath: null,
                RegistryValueKind: kind,
                RegistryDataJson: JsonSerializer.Serialize(data, Json),
                UtcDisabled: DateTime.UtcNow)
            {
                JobId = jobId,
            };

            lock (_gate)
            {
                var list = LoadIndex();
                list.Add(record);
                SaveIndex(list);
            }

            try
            {
                key.DeleteValue(valueName, throwOnMissingValue: true);
            }
            catch (Exception ex)
            {
                RemoveRecord(record.Id);
                return StartupOperationResult.Fail("E_DELETE", "禁用启动项失败：" + ex.Message);
            }

            return StartupOperationResult.Ok("已禁用：" + item.Name);
        }
        catch (UnauthorizedAccessException)
        {
            return StartupOperationResult.Fail("E_ACCESS", "需要管理员权限才能禁用此启动项。");
        }
        catch (Exception ex)
        {
            return StartupOperationResult.Fail("E_FAIL", ex.Message);
        }
    }

    private StartupOperationResult DisableFolder(StartupItem item, string? jobId)
    {
        var source = item.RegistryPath;
        if (!IsStartupFolderFile(source) || !File.Exists(source))
        {
            return StartupOperationResult.Fail("E_UNSUPPORTED", "只允许禁用启动文件夹中的快捷方式。");
        }

        var backupFile = Path.Combine(_root, "files", Guid.NewGuid().ToString("N")[..12] + Path.GetExtension(source));
        var record = new DisabledStartupItem(
            Id: Guid.NewGuid().ToString("N")[..12],
            Name: item.Name,
            Command: item.Command,
            RegistryPath: source,
            Kind: StartupKind.Folder,
            BackupPath: backupFile,
            RegistryValueKind: null,
            RegistryDataJson: null,
            UtcDisabled: DateTime.UtcNow)
        {
            JobId = jobId,
        };

        try
        {
            File.Move(source, backupFile, overwrite: false);
        }
        catch (Exception ex)
        {
            return StartupOperationResult.Fail("E_MOVE", ex.Message);
        }

        try
        {
            lock (_gate)
            {
                var list = LoadIndex();
                list.Add(record);
                SaveIndex(list);
            }
        }
        catch (Exception ex)
        {
            try { File.Move(backupFile, source, overwrite: false); } catch { }
            return StartupOperationResult.Fail("E_INDEX", ex.Message);
        }

        return StartupOperationResult.Ok("已禁用：" + item.Name);
    }

    private StartupOperationResult RestoreRegistry(DisabledStartupItem record)
    {
        if (!TryParseRunValue(record.RegistryPath, out var hiveName, out var subKey, out var valueName))
        {
            return StartupOperationResult.Fail("E_UNSUPPORTED", "备份记录的目标不在标准 Run 路径中。");
        }

        if (string.IsNullOrWhiteSpace(record.RegistryDataJson) || record.RegistryValueKind is null)
        {
            return StartupOperationResult.Fail("E_BACKUP", "备份数据不完整。");
        }

        try
        {
            using var root = OpenHive(hiveName);
            using var key = root.CreateSubKey(subKey, writable: true);
            if (key.GetValue(valueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames) is not null)
            {
                return StartupOperationResult.Fail("E_EXISTS", "同名启动项已存在，未覆盖。");
            }

            using var doc = JsonDocument.Parse(record.RegistryDataJson);
            object data = doc.RootElement.ValueKind == JsonValueKind.Array
                ? doc.RootElement.EnumerateArray().Select(e => e.GetString() ?? string.Empty).ToArray()
                : doc.RootElement.GetString() ?? string.Empty;
            key.SetValue(valueName, data, record.RegistryValueKind.Value);
            RemoveRecord(record.Id);
            return StartupOperationResult.Ok("已恢复：" + record.Name);
        }
        catch (UnauthorizedAccessException)
        {
            return StartupOperationResult.Fail("E_ACCESS", "需要管理员权限才能恢复此启动项。");
        }
        catch (Exception ex)
        {
            return StartupOperationResult.Fail("E_FAIL", ex.Message);
        }
    }

    private StartupOperationResult RestoreFolder(DisabledStartupItem record)
    {
        if (string.IsNullOrWhiteSpace(record.BackupPath)
            || !File.Exists(record.BackupPath)
            || !IsStartupFolderFile(record.RegistryPath)
            || !IsBackupFile(record.BackupPath))
        {
            return StartupOperationResult.Fail("E_BACKUP", "启动项备份文件不存在或目标无效。");
        }

        if (File.Exists(record.RegistryPath))
        {
            return StartupOperationResult.Fail("E_EXISTS", "目标位置已有同名文件，未覆盖。");
        }

        try
        {
            var dir = Path.GetDirectoryName(record.RegistryPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            File.Move(record.BackupPath, record.RegistryPath, overwrite: false);
            RemoveRecord(record.Id);
            return StartupOperationResult.Ok("已恢复：" + record.Name);
        }
        catch (Exception ex)
        {
            return StartupOperationResult.Fail("E_FAIL", ex.Message);
        }
    }

    private bool IsBackupFile(string backupPath)
    {
        try
        {
            var filesRoot = Path.GetFullPath(Path.Combine(_root, "files")).TrimEnd('\\');
            var full = Path.GetFullPath(backupPath);
            var parent = Path.GetDirectoryName(full);
            return !string.IsNullOrWhiteSpace(parent)
                   && string.Equals(Path.GetFullPath(parent).TrimEnd('\\'), filesRoot, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private void RemoveRecord(string id)
    {
        lock (_gate)
        {
            var list = LoadIndex();
            list.RemoveAll(r => string.Equals(r.Id, id, StringComparison.OrdinalIgnoreCase));
            SaveIndex(list);
        }
    }

    private List<DisabledStartupItem> LoadIndex()
    {
        var path = IndexPath;
        if (!File.Exists(path))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<List<DisabledStartupItem>>(File.ReadAllText(path), Json) ?? [];
        }
        catch
        {
            return [];
        }
    }

    private void SaveIndex(List<DisabledStartupItem> list)
    {
        var path = IndexPath;
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(list, Json));
        File.Move(temp, path, overwrite: true);
    }

    private string IndexPath => Path.Combine(_root, "disabled.json");

    private static bool TryParseRunValue(string registryPath, out string hiveName, out string subKey, out string valueName)
    {
        hiveName = string.Empty;
        subKey = string.Empty;
        valueName = string.Empty;
        foreach (var (hive, path) in RunKeys)
        {
            var prefix = hive + "\\" + path + "\\";
            if (registryPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                hiveName = hive;
                subKey = path;
                valueName = registryPath[prefix.Length..];
                return valueName.Length > 0;
            }
        }

        return false;
    }

    private static RegistryKey OpenHive(string hiveName) =>
        hiveName == "HKLM" ? Registry.LocalMachine : Registry.CurrentUser;

    private static bool IsStartupFolderFile(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            {
                return false;
            }

            var full = Path.GetFullPath(path);
            var parent = Path.GetDirectoryName(full);
            if (string.IsNullOrWhiteSpace(parent))
            {
                return false;
            }

            foreach (var folder in new[]
                     {
                         Environment.GetFolderPath(Environment.SpecialFolder.Startup),
                         Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup),
                     })
            {
                if (string.IsNullOrWhiteSpace(folder))
                {
                    continue;
                }

                if (string.Equals(Path.GetFullPath(parent).TrimEnd('\\'), Path.GetFullPath(folder).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }
        catch
        {
            // ignore
        }

        return false;
    }
}

public sealed record DisabledStartupItem(
    string Id,
    string Name,
    string Command,
    string RegistryPath,
    StartupKind Kind,
    string? BackupPath,
    RegistryValueKind? RegistryValueKind,
    string? RegistryDataJson,
    DateTime UtcDisabled)
{
    /// <summary>Optional cleanup-job id linking this disable action to the history/recovery center.</summary>
    public string? JobId { get; init; }
}

public sealed record StartupOperationResult(bool Success, string Message, string? ErrorCode = null)
{
    public static StartupOperationResult Ok(string message) => new(true, message);

    public static StartupOperationResult Fail(string code, string message) => new(false, message, code);
}