using System.Text;
using System.Text.Json;

namespace CleanSlate.Safety;

public enum PolicyAuditKind
{
    PolicyChange,
    Blocked,
}

public sealed record PolicyAuditEntry(
    DateTime Utc,
    PolicyAuditKind Kind,
    string Operation,
    string Target,
    string Reason,
    string? Detail = null)
{
    public string DisplayText => $"{Utc.ToLocalTime():yyyy-MM-dd HH:mm} · {(Kind == PolicyAuditKind.Blocked ? "拦截" : "策略变更")} · {Operation} · {Target} · {Reason}";
}

/// <summary>
/// Append-only local audit trail for policy changes and blocked actions.
/// Records operation metadata only — never file contents.
/// </summary>
public sealed class PolicyAuditLog
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private readonly string _path;
    private readonly object _gate = new();

    public PolicyAuditLog(string? auditRoot = null)
    {
        var root = Path.GetFullPath(auditRoot ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "CleanSlate",
            "audit"));
        _path = Path.Combine(root, "policy-audit.jsonl");
    }

    public string LogPath => _path;

    public void RecordChange(string operation, string detail)
    {
        Append(new PolicyAuditEntry(DateTime.UtcNow, PolicyAuditKind.PolicyChange, operation, "policy", detail));
    }

    public void RecordBlocked(string operation, string target, string reason)
    {
        Append(new PolicyAuditEntry(DateTime.UtcNow, PolicyAuditKind.Blocked, operation, target, reason));
    }

    public IReadOnlyList<PolicyAuditEntry> Recent(int limit = 50)
    {
        try
        {
            if (!File.Exists(_path))
            {
                return [];
            }

            var lines = File.ReadAllLines(_path).Where(l => !string.IsNullOrWhiteSpace(l)).ToList();
            var result = new List<PolicyAuditEntry>();
            foreach (var line in lines.AsEnumerable().Reverse().Take(Math.Max(1, limit)))
            {
                try
                {
                    var entry = JsonSerializer.Deserialize<PolicyAuditEntry>(line, Json);
                    if (entry is not null)
                    {
                        result.Add(entry);
                    }
                }
                catch
                {
                    // skip a corrupt line without losing the rest
                }
            }

            return result;
        }
        catch
        {
            return [];
        }
    }

    private void Append(PolicyAuditEntry entry)
    {
        try
        {
            lock (_gate)
            {
                var dir = Path.GetDirectoryName(_path);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                File.AppendAllText(_path, JsonSerializer.Serialize(entry, Json) + Environment.NewLine, Encoding.UTF8);
            }
        }
        catch
        {
            // Audit failure must not crash cleanup; UI still shows policy state.
        }
    }
}