using System.Diagnostics;
using System.IO;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using CleanSlate.Core;
using CleanSlate.Inventory;
using CleanSlate.Leftover;
using CleanSlate.Safety;

namespace CleanSlate.App.Services;

public enum RecoveryItemKind
{
    Quarantine,
    Registry,
    Service,
    Startup,
    Relocation,
    DelayedDelete,
    History,
    GovernanceService,
    GovernanceTask,
}

public sealed record RegistryRestoreOutcome(bool Ok, string Message);

public sealed record RecoveryTaskItemView(
    string ItemId,
    string TaskId,
    RecoveryItemKind Kind,
    string ActionLabel,
    string Target,
    string? BackupPath,
    string Outcome,
    string Status,
    bool CanRestore,
    string? BlockedReason,
    long SizeBytes,
    RiskLevel Risk,
    int? OriginalStart = null,
    string? StartupRecordId = null,
    string? GovernanceRecordId = null);

public sealed record RecoveryTaskView(
    string TaskId,
    string Title,
    string Mode,
    string TargetName,
    DateTime Utc,
    string Source,
    string Status,
    string Summary,
    bool HasRestorable,
    IReadOnlyList<RecoveryTaskItemView> Items);

public sealed record RecoveryPreviewLine(
    string ItemId,
    string Action,
    string Target,
    string State,
    string Message);

public sealed record RecoveryPreview(bool CanRestore, string Summary, IReadOnlyList<RecoveryPreviewLine> Lines);

public sealed record RecoveryItemResult(
    string ItemId,
    string ActionLabel,
    string Target,
    string Outcome,
    string Message);

public sealed record RecoveryExecutionResult(
    bool Success,
    bool Partial,
    int Restored,
    int Skipped,
    int Failed,
    string Message,
    IReadOnlyList<RecoveryItemResult> Items);

public sealed record PersistedRecoveryItem(string TaskId, string ItemId, string Status, string Message, DateTime Utc);

/// <summary>
/// Unified timeline and recovery for cleanup, uninstall, force removal, startup changes and relocations.
/// Conflicting destinations are skipped — existing files are never overwritten.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class RecoveryCenterService
{
    private readonly UndoLogService _undo;
    private readonly QuarantineManager _quarantine;
    private readonly StartupItemManager _startup;
    private readonly SoftwareRelocator _relocator;
    private readonly HistoryStore _history;
    private readonly string _statePath;
    private readonly object _gate = new();
    private readonly Func<string, string, RegistryRestoreOutcome> _registryRestore;
    private readonly Func<string, int, GovernanceResult> _serviceRestore;
    private readonly BackgroundGovernanceService? _governance;

    public RecoveryCenterService(
        UndoLogService undo,
        QuarantineManager quarantine,
        StartupItemManager startup,
        SoftwareRelocator relocator,
        HistoryStore history,
        string? stateRoot = null,
        Func<string, string, RegistryRestoreOutcome>? registryRestore = null,
        Func<string, int, GovernanceResult>? serviceRestore = null,
        BackgroundGovernanceService? governance = null)
    {
        _undo = undo;
        _quarantine = quarantine;
        _startup = startup;
        _relocator = relocator;
        _history = history;
        _governance = governance;
        var root = Path.GetFullPath(stateRoot ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "CleanSlate",
            "recovery"));
        _statePath = Path.Combine(root, "recovery-state.json");
        _registryRestore = registryRestore ?? DefaultRestoreRegistry;
        _serviceRestore = serviceRestore ?? DefaultRestoreService;
    }

    public IReadOnlyList<RecoveryTaskView> ListTasks()
    {
        var states = LoadState();
        var tasks = new List<RecoveryTaskView>();

        var disabledStartup = _startup.ListDisabled();
        var disabledServices = _governance?.ListDisabledServices() ?? [];
        var disabledTasks = _governance?.ListDisabledTasks() ?? [];
        var coveredJobIds = disabledStartup.Select(s => s.JobId)
            .Concat(disabledServices.Select(s => s.JobId))
            .Concat(disabledTasks.Select(s => s.JobId))
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Select(id => id!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var job in _undo.ListJobs())
        {
            if (coveredJobIds.Contains(job.JobId))
            {
                continue;
            }

            tasks.Add(BuildUndoTask(job, states));
        }

        foreach (var group in disabledStartup.GroupBy(s => string.IsNullOrWhiteSpace(s.JobId) ? "startup:" + s.Id : s.JobId!))
        {
            tasks.Add(BuildStartupTask(group.Key, group.ToList(), states));
        }

        foreach (var group in disabledServices.GroupBy(s => string.IsNullOrWhiteSpace(s.JobId) ? "svc:" + s.Id : s.JobId!))
        {
            tasks.Add(BuildGovernanceServiceTask(group.Key, group.ToList(), states));
        }

        foreach (var group in disabledTasks.GroupBy(s => string.IsNullOrWhiteSpace(s.JobId) ? "task:" + s.Id : s.JobId!))
        {
            tasks.Add(BuildGovernanceTaskTask(group.Key, group.ToList(), states));
        }

        foreach (var record in _relocator.ListJournals())
        {
            tasks.Add(BuildRelocationTask(record, states));
        }

        var existingIds = tasks.Select(t => t.TaskId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var row in _history.ListJobs(100))
            {
                if (existingIds.Contains(row.JobId))
                {
                    continue;
                }

                var items = _history.ListItems(row.JobId)
                    .Select((item, index) => new RecoveryTaskItemView(
                        ItemId: "hist:" + index,
                        TaskId: row.JobId,
                        Kind: RecoveryItemKind.History,
                        ActionLabel: item.Kind,
                        Target: item.PathOrKey,
                        BackupPath: null,
                        Outcome: item.Outcome,
                        Status: item.Outcome,
                        CanRestore: false,
                        BlockedReason: "历史记录未保存可恢复备份",
                        SizeBytes: 0,
                        Risk: Enum.TryParse<RiskLevel>(item.Risk, true, out var risk) ? risk : RiskLevel.Low))
                    .ToList();

                var date = DateTime.TryParse(row.Utc, out var parsed) ? parsed.ToUniversalTime() : DateTime.MinValue;
                tasks.Add(new RecoveryTaskView(
                    TaskId: row.JobId,
                    Title: ModeTitle(row.Mode),
                    Mode: row.Mode,
                    TargetName: row.TargetName ?? "未命名任务",
                    Utc: date,
                    Source: "历史库",
                    Status: "仅历史",
                    Summary: $"成功 {row.Succeeded} · 跳过 {row.Skipped} · 失败 {row.Failed}",
                    HasRestorable: false,
                    Items: items));
            }
        }
        catch
        {
            // History DB is optional for the timeline.
        }

        return tasks.OrderByDescending(t => t.Utc).ToList();
    }

    public RecoveryPreview GetPreview(string taskId)
    {
        var task = FindTask(taskId);
        if (task is null)
        {
            return new RecoveryPreview(false, "任务不存在。", []);
        }

        var lines = new List<RecoveryPreviewLine>();
        var restorableCount = 0;
        var conflictCount = 0;

        foreach (var item in task.Items)
        {
            if (item.Status == "已恢复")
            {
                lines.Add(new RecoveryPreviewLine(item.ItemId, item.ActionLabel, item.Target, "已恢复", "该项已经恢复，不会重复执行。"));
                continue;
            }

            if (!IsRestorableKind(item.Kind))
            {
                lines.Add(new RecoveryPreviewLine(item.ItemId, item.ActionLabel, item.Target, "不支持恢复", item.BlockedReason ?? "不可恢复项。"));
                continue;
            }

            var block = EvaluateBlock(item);
            if (block is null)
            {
                restorableCount++;
                lines.Add(new RecoveryPreviewLine(item.ItemId, item.ActionLabel, item.Target, "就绪", "恢复前检查通过。"));
            }
            else
            {
                conflictCount++;
                lines.Add(new RecoveryPreviewLine(item.ItemId, item.ActionLabel, item.Target, block.StartsWith("冲突", StringComparison.Ordinal) ? "冲突" : "不可用", block));
            }
        }

        var summary = restorableCount == 0
            ? (conflictCount > 0 ? $"没有可安全恢复的项，{conflictCount} 项存在冲突或备份缺失。" : "该任务没有可恢复项。")
            : $"可恢复 {restorableCount} 项" + (conflictCount > 0 ? $"，{conflictCount} 项会被跳过（不覆盖已有文件）。" : "，目标路径无冲突。");
        return new RecoveryPreview(restorableCount > 0, summary, lines);
    }

    public RecoveryExecutionResult RestoreItem(string taskId, string itemId)
    {
        var task = FindTask(taskId);
        if (task is null)
        {
            return new RecoveryExecutionResult(false, false, 0, 0, 1, "任务不存在。", []);
        }

        var item = task.Items.FirstOrDefault(i => string.Equals(i.ItemId, itemId, StringComparison.OrdinalIgnoreCase));
        if (item is null)
        {
            return new RecoveryExecutionResult(false, false, 0, 0, 1, "恢复项不存在。", []);
        }

        if (item.Status == "已恢复")
        {
            return new RecoveryExecutionResult(false, false, 0, 1, 0, "该项已恢复，未重复执行。", []);
        }

        if (!IsRestorableKind(item.Kind))
        {
            return new RecoveryExecutionResult(false, false, 0, 1, 0, item.BlockedReason ?? "该项不支持恢复。", []);
        }

        var block = EvaluateBlock(item);
        if (block is not null)
        {
            return new RecoveryExecutionResult(false, false, 0, 1, 0, block, []);
        }

        var result = ExecuteOne(task, item);
        PersistItemState(task.TaskId, item.ItemId, result.Outcome == "已恢复" ? "Restored" : "Failed", result.Message);
        return new RecoveryExecutionResult(
            Success: result.Outcome == "已恢复",
            Partial: false,
            Restored: result.Outcome == "已恢复" ? 1 : 0,
            Skipped: result.Outcome == "跳过" ? 1 : 0,
            Failed: result.Outcome == "失败" ? 1 : 0,
            Message: result.Outcome == "已恢复" ? "恢复成功。" : "恢复未完成：" + result.Message,
            Items: [result]);
    }

    public RecoveryExecutionResult RestoreTask(string taskId)
    {
        var task = FindTask(taskId);
        if (task is null)
        {
            return new RecoveryExecutionResult(false, false, 0, 0, 1, "任务不存在。", []);
        }

        var results = new List<RecoveryItemResult>();
        int restored = 0, skipped = 0, failed = 0;

        foreach (var item in task.Items)
        {
            if (item.Status == "已恢复")
            {
                continue;
            }

            if (!IsRestorableKind(item.Kind))
            {
                continue;
            }

            var block = EvaluateBlock(item);
            if (block is not null)
            {
                skipped++;
                var outcome = block.StartsWith("冲突", StringComparison.Ordinal) ? "跳过" : "失败";
                if (outcome == "失败")
                {
                    failed++;
                    skipped--;
                }

                results.Add(new RecoveryItemResult(item.ItemId, item.ActionLabel, item.Target, outcome, block));
                PersistItemState(task.TaskId, item.ItemId, outcome == "跳过" ? "Skipped" : "Failed", block);
                continue;
            }

            var result = ExecuteOne(task, item);
            results.Add(result);
            if (result.Outcome == "已恢复")
            {
                restored++;
                PersistItemState(task.TaskId, item.ItemId, "Restored", result.Message);
            }
            else if (result.Outcome == "跳过")
            {
                skipped++;
                PersistItemState(task.TaskId, item.ItemId, "Skipped", result.Message);
            }
            else
            {
                failed++;
                PersistItemState(task.TaskId, item.ItemId, "Failed", result.Message);
            }
        }

        if (restored == 0 && skipped == 0 && failed == 0)
        {
            return new RecoveryExecutionResult(false, false, 0, 0, 0, "没有需要恢复的项。", results);
        }

        var success = failed == 0 && skipped == 0 && restored > 0;
        var partial = (failed > 0 || skipped > 0) && restored > 0;
        var message = success
            ? $"整任务恢复完成：{restored} 项。"
            : $"恢复未完全成功：成功 {restored} 项，跳过 {skipped} 项，失败 {failed} 项。";
        return new RecoveryExecutionResult(success, partial, restored, skipped, failed, message, results);
    }

    private RecoveryTaskView? FindTask(string taskId) =>
        ListTasks().FirstOrDefault(t => string.Equals(t.TaskId, taskId, StringComparison.OrdinalIgnoreCase));

    private RecoveryTaskView BuildUndoTask(UndoJob job, Dictionary<string, PersistedRecoveryItem> states)
    {
        var quarantineByPath = new Dictionary<string, QuarantineItemInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in _quarantine.ListItems())
        {
            quarantineByPath[item.QuarantinePath] = item;
        }

        var serviceBackups = _undo.LoadServiceBackups(job.JobId);
        var items = new List<RecoveryTaskItemView>();
        var index = 0;

        foreach (var entry in job.Items ?? [])
        {
            var itemId = "undo:" + index;
            index++;
            RecoveryTaskItemView item;

            if (entry.Action.StartsWith("Quarantine", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(entry.BackupPath))
            {
                var qPath = entry.BackupPath!;
                if (quarantineByPath.TryGetValue(qPath, out var q))
                {
                    item = new RecoveryTaskItemView(
                        itemId, job.JobId, RecoveryItemKind.Quarantine, "隔离文件恢复", q.SourcePath, q.QuarantinePath,
                        entry.Outcome, "待恢复", true, null, q.SizeBytes, entry.Risk);
                }
                else
                {
                    var restored = states.TryGetValue(StateKey(job.JobId, itemId), out var st) && st.Status == "Restored";
                    item = new RecoveryTaskItemView(
                        itemId, job.JobId, RecoveryItemKind.Quarantine, "隔离文件恢复", entry.PathOrKey, qPath,
                        entry.Outcome, restored ? "已恢复" : "备份缺失", false, restored ? null : "隔离区中已找不到该项，可能已恢复或已清理。", 0, entry.Risk);
                }
            }
            else if (entry.Action is "DeleteRegistry" or "DeleteCom" && !string.IsNullOrWhiteSpace(entry.BackupPath))
            {
                var exists = File.Exists(entry.BackupPath);
                item = new RecoveryTaskItemView(
                    itemId, job.JobId, RecoveryItemKind.Registry, "注册表备份恢复", entry.PathOrKey, entry.BackupPath,
                    entry.Outcome, exists ? "待恢复" : "备份缺失", exists, exists ? null : "注册表 .reg 备份文件不存在。", 0, entry.Risk);
            }
            else if (entry.Action == "ServiceDisable" && serviceBackups.TryGetValue(entry.PathOrKey, out var start))
            {
                var cleanup = new ServiceCleanup();
                var blocked = cleanup.IsProtected(entry.PathOrKey) ? "系统关键服务受保护，拒绝恢复。" : null;
                item = new RecoveryTaskItemView(
                    itemId, job.JobId, RecoveryItemKind.Service, "服务启动类型恢复", entry.PathOrKey, start.ToString(),
                    entry.Outcome, blocked is null ? "待恢复" : "受保护", blocked is null, blocked, 0, entry.Risk, OriginalStart: start);
            }
            else if (entry.Action == "DelayedDelete")
            {
                item = new RecoveryTaskItemView(
                    itemId, job.JobId, RecoveryItemKind.DelayedDelete, "重启后删除", entry.PathOrKey, null,
                    entry.Outcome, "排队中", false, "已加入重启删除队列，无法直接撤销；可在后台治理页查看或取消。", 0, entry.Risk);
            }
            else
            {
                item = new RecoveryTaskItemView(
                    itemId, job.JobId, RecoveryItemKind.History, entry.Action, entry.PathOrKey, entry.BackupPath,
                    entry.Outcome, "记录", false, entry.Outcome is "Skip" or "Fail" ? "清理时未执行或失败，无可恢复项。" : "该动作没有可恢复备份。", 0, entry.Risk);
            }

            items.Add(ApplyState(item, states));
        }

        return FinalizeTask(
            TaskId: job.JobId,
            Title: ModeTitle(job.Mode),
            Mode: job.Mode,
            TargetName: job.TargetName ?? "未命名任务",
            Utc: job.UtcStarted.ToUniversalTime(),
            Source: "撤销日志",
            items);
    }

    private RecoveryTaskView BuildStartupTask(string taskId, List<DisabledStartupItem> records, Dictionary<string, PersistedRecoveryItem> states)
    {
        var items = new List<RecoveryTaskItemView>();
        foreach (var record in records)
        {
            var itemId = "startup:" + record.Id;
            var backupExists = record.Kind != StartupKind.Folder
                || (!string.IsNullOrWhiteSpace(record.BackupPath) && File.Exists(record.BackupPath));
            var blocked = backupExists ? null : "启动项备份文件不存在。";
            var item = new RecoveryTaskItemView(
                itemId,
                taskId,
                RecoveryItemKind.Startup,
                record.Kind == StartupKind.Folder ? "启动文件夹快捷方式恢复" : "注册表启动项恢复",
                record.RegistryPath,
                record.BackupPath,
                "Disabled",
                blocked is null ? "待恢复" : "备份缺失",
                blocked is null,
                blocked,
                0,
                RiskLevel.Medium,
                StartupRecordId: record.Id);
            items.Add(ApplyState(item, states));
        }

        var first = records.Min(r => r.UtcDisabled);
        var names = string.Join("、", records.Select(r => r.Name).Take(3));
        return FinalizeTask(taskId, "启动项禁用", "Startup", names, first.ToUniversalTime(), "启动项备份", items);
    }

    private RecoveryTaskView BuildGovernanceServiceTask(string taskId, List<DisabledServiceRecord> records, Dictionary<string, PersistedRecoveryItem> states)
    {
        var cleanup = new ServiceCleanup();
        var items = new List<RecoveryTaskItemView>();
        foreach (var record in records)
        {
            var itemId = "svc:" + record.Id;
            var blocked = cleanup.IsProtected(record.ServiceName) ? "系统关键服务受保护，拒绝恢复。" : null;
            var item = new RecoveryTaskItemView(
                itemId,
                taskId,
                RecoveryItemKind.GovernanceService,
                "服务启动类型与状态恢复",
                record.ServiceName,
                record.Id,
                "Disabled",
                blocked is null ? "待恢复" : "受保护",
                blocked is null,
                blocked,
                0,
                RiskLevel.High,
                OriginalStart: record.OriginalStart,
                GovernanceRecordId: record.Id);
            items.Add(ApplyState(item, states));
        }

        var names = string.Join("、", records.Select(r => r.DisplayName).Take(3));
        return FinalizeTask(taskId, "服务禁用", "Service", names, records.Min(r => r.UtcDisabled).ToUniversalTime(), "后台治理备份", items);
    }

    private RecoveryTaskView BuildGovernanceTaskTask(string taskId, List<DisabledTaskRecord> records, Dictionary<string, PersistedRecoveryItem> states)
    {
        var items = new List<RecoveryTaskItemView>();
        foreach (var record in records)
        {
            var itemId = "govtask:" + record.Id;
            var backupExists = File.Exists(record.BackupXmlPath);
            var blocked = backupExists ? null : "计划任务 XML 备份文件不存在。";
            var item = new RecoveryTaskItemView(
                itemId,
                taskId,
                RecoveryItemKind.GovernanceTask,
                "计划任务 XML 恢复",
                record.TaskPath,
                record.BackupXmlPath,
                "Disabled",
                blocked is null ? "待恢复" : "备份缺失",
                blocked is null,
                blocked,
                0,
                RiskLevel.High,
                GovernanceRecordId: record.Id);
            items.Add(ApplyState(item, states));
        }

        var names = string.Join("、", records.Select(r => r.Name).Take(3));
        return FinalizeTask(taskId, "计划任务禁用", "ScheduledTask", names, records.Min(r => r.UtcDisabled).ToUniversalTime(), "后台治理备份", items);
    }

    private RecoveryTaskView BuildRelocationTask(RelocationRecord record, Dictionary<string, PersistedRecoveryItem> states)
    {
        var taskId = "reloc:" + record.JournalPath;
        var itemId = "reloc:" + record.JournalPath;
        var originalBackup = Path.Combine(record.BackupRoot, "original");
        var can = record.Status == "Completed" && File.Exists(record.JournalPath) && Directory.Exists(originalBackup);
        var reason = can
            ? null
            : record.Status == "RolledBack"
                ? "该搬迁已回滚。"
                : "搬迁日志或原始备份缺失，状态为 " + record.Status + "。";

        var item = ApplyState(new RecoveryTaskItemView(
            itemId,
            taskId,
            RecoveryItemKind.Relocation,
            "软件搬迁移回原目录",
            record.Source + " → " + record.Destination,
            record.JournalPath,
            record.Status,
            can ? "待恢复" : "不可用",
            can,
            reason,
            0,
            RiskLevel.High), states);

        return FinalizeTask(taskId, "软件搬迁", "Relocate", record.Source, record.Utc.ToUniversalTime(), "搬迁日志", [item]);
    }

    private static RecoveryTaskItemView ApplyState(RecoveryTaskItemView item, Dictionary<string, PersistedRecoveryItem> states)
    {
        if (states.TryGetValue(StateKey(item.TaskId, item.ItemId), out var st))
        {
            if (st.Status == "Restored")
            {
                return item with { Status = "已恢复", CanRestore = false, BlockedReason = null };
            }

            if (st.Status is "Failed" or "Skipped")
            {
                return item with { Status = st.Status == "Failed" ? "上次恢复失败" : "上次恢复跳过", BlockedReason = st.Message };
            }
        }

        return item;
    }

    private static RecoveryTaskView FinalizeTask(string TaskId, string Title, string Mode, string TargetName, DateTime Utc, string Source, List<RecoveryTaskItemView> items)
    {
        var restorable = items.Count(i => i.CanRestore);
        var restored = items.Count(i => i.Status == "已恢复");
        var failed = items.Count(i => i.Status == "上次恢复失败");
        var skipped = items.Count(i => i.Status == "上次恢复跳过");
        string status;
        if (restorable > 0)
        {
            status = restored > 0 ? "部分恢复" : "可恢复";
        }
        else if (restored > 0 && failed == 0 && skipped == 0)
        {
            status = "已恢复";
        }
        else if (restored > 0 || failed > 0 || skipped > 0)
        {
            status = "部分恢复";
        }
        else
        {
            status = "不可恢复";
        }

        var totalBytes = items.Sum(i => i.SizeBytes);
        var summary = $"{items.Count} 项 · 可恢复 {restorable} 项 · 已恢复 {restored} 项";
        if (totalBytes > 0)
        {
            summary += " · 涉及 " + FormatBytes(totalBytes);
        }

        return new RecoveryTaskView(TaskId, Title, Mode, TargetName, Utc, Source, status, summary, restorable > 0, items);
    }

    private static bool IsRestorableKind(RecoveryItemKind kind) =>
        kind is RecoveryItemKind.Quarantine or RecoveryItemKind.Registry or RecoveryItemKind.Service
            or RecoveryItemKind.Startup or RecoveryItemKind.Relocation
            or RecoveryItemKind.GovernanceService or RecoveryItemKind.GovernanceTask;

    private string? EvaluateBlock(RecoveryTaskItemView item)
    {
        switch (item.Kind)
        {
            case RecoveryItemKind.Quarantine:
            {
                var q = _quarantine.ListItems().FirstOrDefault(i =>
                    string.Equals(i.QuarantinePath, item.BackupPath, StringComparison.OrdinalIgnoreCase));
                if (q is null)
                {
                    return "备份缺失：隔离区中找不到该项。";
                }

                if (File.Exists(q.SourcePath) || Directory.Exists(q.SourcePath))
                {
                    return "冲突：目标路径已存在，未覆盖：" + q.SourcePath;
                }

                return null;
            }

            case RecoveryItemKind.Registry:
                return File.Exists(item.BackupPath) ? null : "备份缺失：注册表备份文件不存在。";

            case RecoveryItemKind.Service:
                return item.OriginalStart is null ? "备份缺失：没有记录原始启动类型。" : null;

            case RecoveryItemKind.GovernanceService:
            {
                var rec = _governance?.ListDisabledServices().FirstOrDefault(r => r.Id == item.GovernanceRecordId);
                if (rec is null)
                {
                    return "备份缺失：服务禁用记录不存在。";
                }

                return new ServiceCleanup().IsProtected(rec.ServiceName) ? "受保护：系统关键服务禁止恢复操作。" : null;
            }

            case RecoveryItemKind.GovernanceTask:
            {
                var rec = _governance?.ListDisabledTasks().FirstOrDefault(r => r.Id == item.GovernanceRecordId);
                if (rec is null)
                {
                    return "备份缺失：计划任务禁用记录不存在。";
                }

                if (!File.Exists(rec.BackupXmlPath))
                {
                    return "备份缺失：计划任务 XML 备份文件不存在。";
                }

                return BackgroundGovernanceService.IsProtectedTask(rec.TaskPath)
                    ? "受保护：系统计划任务禁止恢复操作。"
                    : null;
            }

            case RecoveryItemKind.Startup:
            {
                var record = _startup.ListDisabled().FirstOrDefault(r => r.Id == item.StartupRecordId);
                if (record is null)
                {
                    return "备份缺失：启动项备份记录不存在。";
                }

                if (record.Kind == StartupKind.Folder && (string.IsNullOrWhiteSpace(record.BackupPath) || !File.Exists(record.BackupPath)))
                {
                    return "备份缺失：启动文件夹快捷方式备份不存在。";
                }

                if (record.Kind == StartupKind.Folder && File.Exists(record.RegistryPath))
                {
                    return "冲突：启动文件夹已有同名文件，未覆盖。";
                }

                return null;
            }

            case RecoveryItemKind.Relocation:
            {
                if (!File.Exists(item.BackupPath))
                {
                    return "备份缺失：搬迁日志不存在。";
                }

                if (item.Status is "已回滚" or "RolledBack")
                {
                    return "该搬迁已回滚。";
                }

                return null;
            }

            default:
                return item.BlockedReason ?? "不支持恢复。";
        }
    }

    private RecoveryItemResult ExecuteOne(RecoveryTaskView task, RecoveryTaskItemView item)
    {
        try
        {
            switch (item.Kind)
            {
                case RecoveryItemKind.Quarantine:
                {
                    var q = _quarantine.ListItems().FirstOrDefault(i =>
                        string.Equals(i.QuarantinePath, item.BackupPath, StringComparison.OrdinalIgnoreCase));
                    if (q is null)
                    {
                        return new RecoveryItemResult(item.ItemId, item.ActionLabel, item.Target, "失败", "隔离项不存在。");
                    }

                    var result = _quarantine.RestoreItem(q);
                    return new RecoveryItemResult(
                        item.ItemId, item.ActionLabel, item.Target,
                        result.Success ? "已恢复" : "失败",
                        result.Success ? "已恢复到原路径。" : (result.Error ?? "恢复失败"));
                }

                case RecoveryItemKind.Registry:
                {
                    var result = _registryRestore(item.BackupPath!, item.Target);
                    return new RecoveryItemResult(item.ItemId, item.ActionLabel, item.Target, result.Ok ? "已恢复" : "失败", result.Message);
                }

                case RecoveryItemKind.Service:
                {
                    var result = _serviceRestore(item.Target, item.OriginalStart!.Value);
                    return new RecoveryItemResult(item.ItemId, item.ActionLabel, item.Target, result.Ok ? "已恢复" : "失败", result.Message);
                }

                case RecoveryItemKind.GovernanceService:
                {
                    if (_governance is null || string.IsNullOrWhiteSpace(item.GovernanceRecordId))
                    {
                        return new RecoveryItemResult(item.ItemId, item.ActionLabel, item.Target, "失败", "治理服务不可用。");
                    }

                    var result = _governance.RestoreService(item.GovernanceRecordId);
                    return new RecoveryItemResult(item.ItemId, item.ActionLabel, item.Target, result.Ok ? "已恢复" : "失败", result.Message);
                }

                case RecoveryItemKind.GovernanceTask:
                {
                    if (_governance is null || string.IsNullOrWhiteSpace(item.GovernanceRecordId))
                    {
                        return new RecoveryItemResult(item.ItemId, item.ActionLabel, item.Target, "失败", "治理服务不可用。");
                    }

                    var result = _governance.RestoreScheduledTask(item.GovernanceRecordId);
                    return new RecoveryItemResult(item.ItemId, item.ActionLabel, item.Target, result.Ok ? "已恢复" : "失败", result.Message);
                }

                case RecoveryItemKind.Startup:
                {
                    var result = _startup.Restore(item.StartupRecordId!);
                    var skipped = result.ErrorCode is "E_EXISTS";
                    return new RecoveryItemResult(
                        item.ItemId, item.ActionLabel, item.Target,
                        result.Success ? "已恢复" : skipped ? "跳过" : "失败",
                        result.Message);
                }

                case RecoveryItemKind.Relocation:
                {
                    var result = _relocator.Rollback(item.BackupPath!);
                    return new RecoveryItemResult(
                        item.ItemId, item.ActionLabel, item.Target,
                        result.Success ? "已恢复" : "失败",
                        result.Success ? "已迁回原目录并恢复原始备份。" : (result.ErrorMessage ?? "回滚失败"));
                }

                default:
                    return new RecoveryItemResult(item.ItemId, item.ActionLabel, item.Target, "跳过", "不支持恢复。");
            }
        }
        catch (Exception ex)
        {
            return new RecoveryItemResult(item.ItemId, item.ActionLabel, item.Target, "失败", ex.Message);
        }
    }

    private static RegistryRestoreOutcome DefaultRestoreRegistry(string backupPath, string targetKey)
    {
        try
        {
            if (!File.Exists(backupPath))
            {
                return new RegistryRestoreOutcome(false, "注册表备份文件不存在。");
            }

            var psi = new ProcessStartInfo("reg.exe")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("import");
            psi.ArgumentList.Add(backupPath);
            using var process = Process.Start(psi);
            if (process is null)
            {
                return new RegistryRestoreOutcome(false, "无法启动 reg.exe。");
            }

            if (!process.WaitForExit(15000))
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                return new RegistryRestoreOutcome(false, "reg import 超时。");
            }

            var error = process.StandardError.ReadToEnd();
            return process.ExitCode == 0
                ? new RegistryRestoreOutcome(true, "注册表备份已导入：" + targetKey)
                : new RegistryRestoreOutcome(false, "reg import 失败（可能需要管理员权限）：" + error.Trim());
        }
        catch (Exception ex)
        {
            return new RegistryRestoreOutcome(false, "注册表恢复失败：" + ex.Message);
        }
    }

    private static GovernanceResult DefaultRestoreService(string serviceName, int originalStart)
    {
        var cleanup = new ServiceCleanup();
        if (cleanup.IsProtected(serviceName))
        {
            return GovernanceResult.Fail("系统关键服务受保护，拒绝恢复。");
        }

        var result = cleanup.RestoreStart(serviceName, originalStart);
        return new GovernanceResult(result.Ok, result.Message ?? string.Empty);
    }

    private static string ModeTitle(string? mode) => mode switch
    {
        "Cleanup" => "清理任务",
        "Agent" => "Agent 清理",
        "ForceRemoval" => "强制卸载",
        "Startup" => "启动项禁用",
        "Relocate" => "软件搬迁",
        "Uninstall" => "卸载任务",
        _ => string.IsNullOrWhiteSpace(mode) ? "任务" : mode!,
    };

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024)
        {
            return bytes + " B";
        }

        if (bytes < 1024 * 1024)
        {
            return (bytes / 1024.0).ToString("0.0") + " KB";
        }

        if (bytes < 1024L * 1024 * 1024)
        {
            return (bytes / (1024.0 * 1024)).ToString("0.0") + " MB";
        }

        return (bytes / (1024.0 * 1024 * 1024)).ToString("0.00") + " GB";
    }

    private static string StateKey(string taskId, string itemId) => taskId + "|" + itemId;

    private Dictionary<string, PersistedRecoveryItem> LoadState()
    {
        lock (_gate)
        {
            try
            {
                if (!File.Exists(_statePath))
                {
                    return new Dictionary<string, PersistedRecoveryItem>(StringComparer.OrdinalIgnoreCase);
                }

                var list = JsonSerializer.Deserialize<List<PersistedRecoveryItem>>(File.ReadAllText(_statePath)) ?? [];
                return list
                    .GroupBy(i => StateKey(i.TaskId, i.ItemId), StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.Last(), StringComparer.OrdinalIgnoreCase);
            }
            catch
            {
                return new Dictionary<string, PersistedRecoveryItem>(StringComparer.OrdinalIgnoreCase);
            }
        }
    }

    private void PersistItemState(string taskId, string itemId, string status, string message)
    {
        lock (_gate)
        {
            try
            {
                var states = LoadState();
                states[StateKey(taskId, itemId)] = new PersistedRecoveryItem(taskId, itemId, status, message, DateTime.UtcNow);
                var dir = Path.GetDirectoryName(_statePath);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                var temp = _statePath + ".tmp";
                File.WriteAllText(temp, JsonSerializer.Serialize(states.Values.ToList(), new JsonSerializerOptions { WriteIndented = true }), Encoding.UTF8);
                File.Move(temp, _statePath, overwrite: true);
            }
            catch
            {
                // State file is best-effort; quarantine/startup indexes remain authoritative.
            }
        }
    }
}