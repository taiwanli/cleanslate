using System.IO;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.ServiceProcess;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using CleanSlate.Core;
using CleanSlate.Safety;
using Microsoft.Win32;

namespace CleanSlate.App.Services;

public sealed class UninstallRulePackFile
{
    public int SchemaVersion { get; set; } = 1;

    public string Name { get; set; } = string.Empty;

    public string Version { get; set; } = string.Empty;

    public DateTime? UpdatedUtc { get; set; }

    public string? Sha256 { get; set; }

    public List<UninstallRule> Rules { get; set; } = [];
}

public sealed class UninstallRule
{
    public string Id { get; set; } = string.Empty;

    public string DisplayName { get; set; } = string.Empty;

    public List<string> MatchNames { get; set; } = [];

    public string? Publisher { get; set; }

    public string? SilentUninstallArgs { get; set; }

    public List<string> Processes { get; set; } = [];

    public List<string> LeftoverPaths { get; set; } = [];

    public List<string> RegistryKeys { get; set; } = [];

    public List<string> Services { get; set; } = [];

    public List<string> ScheduledTasks { get; set; } = [];

    public List<string> RiskNotes { get; set; } = [];

    public string? Source { get; set; }
}

public sealed record RuleScanResult(
    bool Matched,
    UninstallRule? Rule,
    IReadOnlyList<LeftoverItem> Items,
    IReadOnlyList<string> ProtectedSkipped);

public sealed record RulePackPreview(
    bool Ok,
    string? Error,
    string FilePath,
    string Sha256,
    string Version,
    IReadOnlyList<UninstallRule> NewRules,
    IReadOnlyList<UninstallRule> ModifiedRules,
    IReadOnlyList<UninstallRule> ConflictRules,
    IReadOnlyList<string> RiskWarnings);

public sealed record RulePackImportResult(
    bool Ok,
    string Message,
    string? ErrorCode,
    RulePackPreview? Preview,
    string? BackupPath);

public sealed record RulePackExportResult(bool Ok, string Message, string? Path, string? Sha256, int RuleCount);

public sealed record RulePackSummary(string BuiltinVersion, int BuiltinCount, int UserCount, int EffectiveCount, string? UserVersion);

/// <summary>
/// Generic uninstall rule packs: silent args, processes, leftover folders/files, registry keys, services, tasks.
/// Built-in and user layers are merged conservatively; protected-path policy always overrides rules.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class UninstallRulePackService
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly JsonSerializerOptions ReadJson = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    private readonly string _builtinPath;
    private readonly string _userPath;

    public UninstallRulePackService(string? builtinPath = null, string? userPath = null)
    {
        _builtinPath = Path.GetFullPath(builtinPath ?? ResolveBuiltinPath());
        _userPath = Path.GetFullPath(userPath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "CleanSlate",
            "rules",
            "uninstall-rules-user.json"));
    }

    public string BuiltinPath => _builtinPath;

    public string UserPath => _userPath;

    private static string ResolveBuiltinPath()
    {
        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "rules", "uninstall-rules.json"),
            Path.Combine(AppContext.BaseDirectory, "docs", "rules", "uninstall-rules.json"),
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "docs", "rules", "uninstall-rules.json")),
        };
        return candidates.FirstOrDefault(File.Exists) ?? candidates[0];
    }

    public RulePackSummary GetSummary()
    {
        var builtin = LoadPackFile(_builtinPath);
        var user = LoadPackFile(_userPath);
        var effective = MergeEffective(builtin.Rules, user.Rules);
        return new RulePackSummary(
            string.IsNullOrWhiteSpace(builtin.Version) ? "none" : builtin.Version,
            builtin.Rules.Count,
            user.Rules.Count,
            effective.Count,
            string.IsNullOrWhiteSpace(user.Version) ? null : user.Version);
    }

    public IReadOnlyList<UninstallRule> LoadEffectiveRules()
    {
        var builtin = LoadPackFile(_builtinPath);
        var user = LoadPackFile(_userPath);
        return MergeEffective(builtin.Rules, user.Rules);
    }

    public UninstallRule? Match(string? displayName, string? publisher = null)
    {
        if (string.IsNullOrWhiteSpace(displayName))
        {
            return null;
        }

        var rules = LoadEffectiveRules();
        var name = displayName.Trim();
        return rules.FirstOrDefault(r =>
            !string.IsNullOrWhiteSpace(r.Id)
            && r.MatchNames.Any(n => IsNameHit(name, n))
            && (string.IsNullOrWhiteSpace(r.Publisher)
                || string.IsNullOrWhiteSpace(publisher)
                || publisher.Contains(r.Publisher.Trim(), StringComparison.OrdinalIgnoreCase)
                || r.Publisher.Contains(publisher.Trim(), StringComparison.OrdinalIgnoreCase)));
    }

    public RuleScanResult ScanForSoftware(SoftwareEntry entry, PathSafetyPolicy pathPolicy, PolicyWhitelist policy)
    {
        var rule = Match(entry.DisplayName, entry.Publisher);
        if (rule is null)
        {
            return new RuleScanResult(false, null, [], []);
        }

        var items = new List<LeftoverItem>();
        var skipped = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var raw in rule.LeftoverPaths)
        {
            var expanded = ExpandPath(raw);
            if (string.IsNullOrWhiteSpace(expanded))
            {
                continue;
            }

            if (!pathPolicy.IsDeletionAllowed(expanded) || policy.IsPathBlocked(expanded))
            {
                skipped.Add(expanded);
                continue;
            }

            if (Directory.Exists(expanded))
            {
                Add(new LeftoverItem(
                    "rule:" + rule.Id + ":dir:" + expanded,
                    LeftoverKind.Folder,
                    expanded,
                    "规则包：" + rule.DisplayName,
                    90,
                    RiskLevel.High,
                    DefaultSelected: false,
                    Recoverability.Quarantine) { Evidence = "rule:" + rule.Id });
            }
            else if (File.Exists(expanded))
            {
                Add(new LeftoverItem(
                    "rule:" + rule.Id + ":file:" + expanded,
                    LeftoverKind.File,
                    expanded,
                    "规则包：" + rule.DisplayName,
                    90,
                    RiskLevel.High,
                    DefaultSelected: false,
                    Recoverability.Quarantine) { Evidence = "rule:" + rule.Id });
            }
        }

        foreach (var rawKey in rule.RegistryKeys)
        {
            var key = rawKey.Trim();
            if (string.IsNullOrWhiteSpace(key))
            {
                continue;
            }

            if (!pathPolicy.IsDeletionAllowed(key) || policy.IsPathBlocked(key))
            {
                skipped.Add(key);
                continue;
            }

            if (RegistryKeyExists(key))
            {
                Add(new LeftoverItem(
                    "rule:" + rule.Id + ":reg:" + key,
                    LeftoverKind.Registry,
                    key,
                    "规则包：" + rule.DisplayName,
                    90,
                    RiskLevel.High,
                    DefaultSelected: false,
                    Recoverability.None) { Evidence = "rule:" + rule.Id });
            }
        }

        foreach (var service in rule.Services)
        {
            if (string.IsNullOrWhiteSpace(service) || !ServiceExists(service))
            {
                continue;
            }

            Add(new LeftoverItem(
                "rule:" + rule.Id + ":svc:" + service,
                LeftoverKind.Service,
                service.Trim(),
                "规则包：" + rule.DisplayName,
                90,
                RiskLevel.High,
                DefaultSelected: false,
                Recoverability.None) { Evidence = "rule:" + rule.Id });
        }

        var tasksRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "Tasks");
        foreach (var task in rule.ScheduledTasks)
        {
            if (string.IsNullOrWhiteSpace(task))
            {
                continue;
            }

            var relative = task.Trim().TrimStart('\\');
            if (relative.Contains("..", StringComparison.Ordinal))
            {
                continue;
            }

            var full = Path.Combine(tasksRoot, relative);
            if (!File.Exists(full) && !Directory.Exists(full))
            {
                continue;
            }

            if (!pathPolicy.IsDeletionAllowed(full) || policy.IsPathBlocked(full))
            {
                skipped.Add(full);
                continue;
            }

            Add(new LeftoverItem(
                "rule:" + rule.Id + ":task:" + full,
                LeftoverKind.Task,
                full,
                "规则包：" + rule.DisplayName,
                90,
                RiskLevel.High,
                DefaultSelected: false,
                Recoverability.Quarantine) { Evidence = "rule:" + rule.Id });
        }

        return new RuleScanResult(true, rule, items, skipped);

        void Add(LeftoverItem item)
        {
            if (seen.Add(item.PathOrKey))
            {
                items.Add(item);
            }
        }
    }

    public RulePackPreview PreviewImport(string filePath, string? expectedSha256 = null)
    {
        var full = Path.GetFullPath(filePath);
        if (!File.Exists(full))
        {
            return new RulePackPreview(false, "规则文件不存在。", full, string.Empty, string.Empty, [], [], [], []);
        }

        var sha = ComputeSha256(full);
        if (!string.IsNullOrWhiteSpace(expectedSha256)
            && !string.Equals(sha, expectedSha256.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return new RulePackPreview(false, "SHA-256 校验失败，文件可能已变化。", full, sha, string.Empty, [], [], [], []);
        }

        UninstallRulePackFile pack;
        try
        {
            pack = JsonSerializer.Deserialize<UninstallRulePackFile>(File.ReadAllText(full), ReadJson)
                   ?? new UninstallRulePackFile();
        }
        catch (Exception ex)
        {
            return new RulePackPreview(false, "规则文件不是有效 JSON：" + ex.Message, full, sha, string.Empty, [], [], [], []);
        }

        var validation = ValidatePack(pack);
        if (validation is not null)
        {
            return new RulePackPreview(false, validation, full, sha, pack.Version ?? string.Empty, [], [], [], []);
        }

        var builtin = LoadPackFile(_builtinPath);
        var existingUser = LoadPackFile(_userPath);
        var builtinIds = builtin.Rules.Select(r => r.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var userIds = existingUser.Rules.Select(r => r.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var added = new List<UninstallRule>();
        var modified = new List<UninstallRule>();
        var conflicts = new List<UninstallRule>();
        var warnings = new List<string>();

        foreach (var rule in pack.Rules)
        {
            if (userIds.Contains(rule.Id))
            {
                modified.Add(rule);
            }
            else if (builtinIds.Contains(rule.Id))
            {
                conflicts.Add(rule);
            }
            else
            {
                added.Add(rule);
            }

            warnings.AddRange(CheckRisks(rule));
        }

        return new RulePackPreview(true, null, full, sha, pack.Version ?? string.Empty, added, modified, conflicts, warnings);
    }

    public RulePackImportResult ApplyImport(string filePath, string? expectedSha256 = null)
    {
        var preview = PreviewImport(filePath, expectedSha256);
        if (!preview.Ok)
        {
            return new RulePackImportResult(false, preview.Error ?? "导入失败。", "E_RULE_IMPORT", preview, null);
        }

        string? backupPath = null;
        try
        {
            var pack = JsonSerializer.Deserialize<UninstallRulePackFile>(File.ReadAllText(preview.FilePath), ReadJson)!;
            if (File.Exists(_userPath))
            {
                var backupDir = Path.Combine(Path.GetDirectoryName(_userPath)!, "backups");
                Directory.CreateDirectory(backupDir);
                backupPath = Path.Combine(backupDir, $"uninstall-rules-{DateTime.UtcNow:yyyyMMddHHmmss}-{preview.Sha256[..8]}.json");
                File.Copy(_userPath, backupPath, overwrite: false);
            }

            var dir = Path.GetDirectoryName(_userPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var temp = _userPath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(pack, Json), Encoding.UTF8);
            File.Move(temp, _userPath, overwrite: true);
            return new RulePackImportResult(true, $"已导入规则包 {pack.Version}（{pack.Rules.Count} 条）。", null, preview, backupPath);
        }
        catch (Exception ex)
        {
            return new RulePackImportResult(false, "写入用户规则失败：" + ex.Message, "E_RULE_WRITE", preview, backupPath);
        }
    }

    public RulePackExportResult ExportEffective(string destinationPath)
    {
        try
        {
            var builtin = LoadPackFile(_builtinPath);
            var user = LoadPackFile(_userPath);
            var effective = MergeEffective(builtin.Rules, user.Rules);
            var pack = new UninstallRulePackFile
            {
                SchemaVersion = 1,
                Name = "CleanSlate effective uninstall rules",
                Version = string.IsNullOrWhiteSpace(user.Version) ? (string.IsNullOrWhiteSpace(builtin.Version) ? "1.0.0" : builtin.Version) : user.Version,
                UpdatedUtc = DateTime.UtcNow,
                Rules = effective.Select(CloneRule).ToList(),
            };
            var payload = JsonSerializer.Serialize(pack, Json);
            pack.Sha256 = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload))).ToLowerInvariant();

            var full = Path.GetFullPath(destinationPath);
            var dir = Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            File.WriteAllText(full, JsonSerializer.Serialize(pack, Json), Encoding.UTF8);
            var fileSha = ComputeSha256(full);
            return new RulePackExportResult(true, $"已导出 {effective.Count} 条规则。", full, fileSha, effective.Count);
        }
        catch (Exception ex)
        {
            return new RulePackExportResult(false, "导出失败：" + ex.Message, null, null, 0);
        }
    }

    private static string? ValidatePack(UninstallRulePackFile pack)
    {
        if (pack.SchemaVersion != 1)
        {
            return $"不支持的规则包 SchemaVersion={pack.SchemaVersion}（仅支持 1）。";
        }

        if (string.IsNullOrWhiteSpace(pack.Version))
        {
            return "规则包缺少版本号 Version。";
        }

        if (pack.Rules.Count == 0)
        {
            return "规则包没有规则。";
        }

        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rule in pack.Rules)
        {
            if (string.IsNullOrWhiteSpace(rule.Id) || string.IsNullOrWhiteSpace(rule.DisplayName))
            {
                return "每条规则必须包含 Id 和 DisplayName。";
            }

            if (!ids.Add(rule.Id))
            {
                return "规则 Id 重复：" + rule.Id;
            }

            if (rule.MatchNames.Count == 0 || rule.MatchNames.Any(string.IsNullOrWhiteSpace))
            {
                return $"规则 {rule.Id} 的 MatchNames 不能为空。";
            }
        }

        return null;
    }

    private static IEnumerable<string> CheckRisks(UninstallRule rule)
    {
        var notes = new List<string>();
        if (!string.IsNullOrWhiteSpace(rule.SilentUninstallArgs)
            && Regex.IsMatch(rule.SilentUninstallArgs, @"\b(cmd|powershell|pwsh|del|rmdir|format)\b", RegexOptions.IgnoreCase))
        {
            notes.Add($"规则 {rule.Id} 的静默参数包含脚本或删除命令，请人工核对。");
        }

        var safety = new PathSafetyPolicy();
        foreach (var path in rule.LeftoverPaths)
        {
            var expanded = ExpandPath(path);
            if (string.IsNullOrWhiteSpace(expanded) || !Path.IsPathFullyQualified(expanded))
            {
                notes.Add($"规则 {rule.Id} 的残留路径不是完全限定路径：{path}");
            }
            else if (!safety.IsDeletionAllowed(expanded))
            {
                notes.Add($"规则 {rule.Id} 包含受保护路径，将被保护策略跳过：{expanded}");
            }
        }

        foreach (var key in rule.RegistryKeys)
        {
            if (IsBroadRegistryContainer(key))
            {
                notes.Add($"规则 {rule.Id} 的注册表键范围过宽，将被注册表保护策略跳过：{key}");
            }
        }

        return notes;
    }

    private static bool IsBroadRegistryContainer(string key)
    {
        var normalized = key.Trim().TrimEnd('\\');
        var parts = normalized.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
        {
            return true;
        }

        if (parts.Length <= 2 && (parts[0].Equals("HKLM", StringComparison.OrdinalIgnoreCase)
                                  || parts[0].Equals("HKEY_LOCAL_MACHINE", StringComparison.OrdinalIgnoreCase)
                                  || parts[0].Equals("HKCU", StringComparison.OrdinalIgnoreCase)
                                  || parts[0].Equals("HKEY_CURRENT_USER", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return normalized.EndsWith(@"\CurrentVersion\Uninstall", StringComparison.OrdinalIgnoreCase)
            || normalized.EndsWith(@"\CurrentVersion\Run", StringComparison.OrdinalIgnoreCase);
    }

    private static List<UninstallRule> MergeEffective(IReadOnlyList<UninstallRule> builtin, IReadOnlyList<UninstallRule> user)
    {
        var map = new Dictionary<string, UninstallRule>(StringComparer.OrdinalIgnoreCase);
        foreach (var rule in builtin)
        {
            var clone = CloneRule(rule);
            clone.Source = "builtin";
            map[clone.Id] = clone;
        }

        foreach (var rule in user)
        {
            if (map.TryGetValue(rule.Id, out var existing))
            {
                map[rule.Id] = MergeStricter(existing, rule);
            }
            else
            {
                var clone = CloneRule(rule);
                clone.Source = "user";
                map[rule.Id] = clone;
            }
        }

        return map.Values.OrderBy(r => r.DisplayName, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static UninstallRule MergeStricter(UninstallRule builtin, UninstallRule user) => new()
    {
        Id = builtin.Id,
        DisplayName = string.IsNullOrWhiteSpace(user.DisplayName) ? builtin.DisplayName : user.DisplayName,
        MatchNames = Union(builtin.MatchNames, user.MatchNames),
        Publisher = string.IsNullOrWhiteSpace(user.Publisher) ? builtin.Publisher : user.Publisher,
        SilentUninstallArgs = string.IsNullOrWhiteSpace(user.SilentUninstallArgs) ? builtin.SilentUninstallArgs : user.SilentUninstallArgs,
        Processes = Union(builtin.Processes, user.Processes),
        LeftoverPaths = Union(builtin.LeftoverPaths, user.LeftoverPaths),
        RegistryKeys = Union(builtin.RegistryKeys, user.RegistryKeys),
        Services = Union(builtin.Services, user.Services),
        ScheduledTasks = Union(builtin.ScheduledTasks, user.ScheduledTasks),
        RiskNotes = Union(builtin.RiskNotes, user.RiskNotes),
        Source = "stricter-merge",
    };

    private static List<string> Union(IEnumerable<string> a, IEnumerable<string> b) =>
        a.Concat(b).Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    private static UninstallRule CloneRule(UninstallRule r) => new()
    {
        Id = r.Id,
        DisplayName = r.DisplayName,
        MatchNames = [.. r.MatchNames],
        Publisher = r.Publisher,
        SilentUninstallArgs = r.SilentUninstallArgs,
        Processes = [.. r.Processes],
        LeftoverPaths = [.. r.LeftoverPaths],
        RegistryKeys = [.. r.RegistryKeys],
        Services = [.. r.Services],
        ScheduledTasks = [.. r.ScheduledTasks],
        RiskNotes = [.. r.RiskNotes],
        Source = r.Source,
    };

    private static UninstallRulePackFile LoadPackFile(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return new UninstallRulePackFile();
            }

            return JsonSerializer.Deserialize<UninstallRulePackFile>(File.ReadAllText(path), ReadJson)
                   ?? new UninstallRulePackFile();
        }
        catch
        {
            return new UninstallRulePackFile();
        }
    }

    private static string ExpandPath(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        var expanded = Environment.ExpandEnvironmentVariables(raw.Trim());
        try
        {
            return Path.IsPathFullyQualified(expanded) ? Path.GetFullPath(expanded) : string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static bool IsNameHit(string displayName, string hint)
    {
        if (string.IsNullOrWhiteSpace(hint))
        {
            return false;
        }

        var h = hint.Trim();
        if (displayName.Equals(h, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return Regex.IsMatch(
            displayName,
            "(?<![A-Za-z0-9])" + Regex.Escape(h) + "(?![A-Za-z0-9])",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    private static bool RegistryKeyExists(string keyPath)
    {
        try
        {
            var parts = keyPath.Trim().Replace('/', '\\').Split('\\', 2);
            if (parts.Length < 1)
            {
                return false;
            }

            RegistryKey? root = parts[0].ToUpperInvariant() switch
            {
                "HKLM" or "HKEY_LOCAL_MACHINE" => Registry.LocalMachine,
                "HKCU" or "HKEY_CURRENT_USER" => Registry.CurrentUser,
                "HKCR" or "HKEY_CLASSES_ROOT" => Registry.ClassesRoot,
                "HKU" or "HKEY_USERS" => Registry.Users,
                _ => null,
            };

            if (root is null)
            {
                return false;
            }

            if (parts.Length == 1)
            {
                return true;
            }

            using var key = root.OpenSubKey(parts[1]);
            return key is not null;
        }
        catch
        {
            return false;
        }
    }

    private static bool ServiceExists(string serviceName)
    {
        try
        {
            return ServiceController.GetServices().Any(s => s.ServiceName.Equals(serviceName.Trim(), StringComparison.OrdinalIgnoreCase));
        }
        catch
        {
            return false;
        }
    }

    public static string ComputeSha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
}