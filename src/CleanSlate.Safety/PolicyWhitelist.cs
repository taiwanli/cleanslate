using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CleanSlate.Safety;

/// <summary>
/// Enterprise-style policy: protected path patterns and software name allow/deny lists.
/// </summary>
public sealed class PolicyWhitelist
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public PolicyDocument Document { get; private set; } = PolicyDocument.Default();

    public static PolicyWhitelist Load(string? path = null)
    {
        var service = new PolicyWhitelist();
        path ??= DefaultPath();
        if (File.Exists(path))
        {
            try
            {
                var doc = JsonSerializer.Deserialize<PolicyDocument>(File.ReadAllText(path), Json);
                if (doc is not null)
                {
                    service.Document = Normalize(doc);
                }
            }
            catch
            {
                // keep default
            }
        }

        return service;
    }

    public void Save(string? path = null)
    {
        path = Path.GetFullPath(path ?? DefaultPath());
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(Document, Json), Encoding.UTF8);
        File.Move(temp, path, overwrite: true);
    }

    public bool IsSoftwareAllowed(string displayName)
    {
        var name = displayName ?? string.Empty;
        if (Document.DenySoftwareNames.Any(d => !string.IsNullOrWhiteSpace(d) && name.Contains(d, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        if (Document.AllowSoftwareNames.Count == 0)
        {
            return true;
        }

        return Document.AllowSoftwareNames.Any(a => !string.IsNullOrWhiteSpace(a) && name.Contains(a, StringComparison.OrdinalIgnoreCase));
    }

    public bool IsPathBlocked(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        var p = PathSafetyPolicy.NormalizePath(path);
        foreach (var rawPattern in Document.BlockedPathPatterns)
        {
            if (string.IsNullOrWhiteSpace(rawPattern))
            {
                continue;
            }

            var trimmed = rawPattern.Trim().Replace('/', '\\');
            if (trimmed.StartsWith(@"\\", StringComparison.Ordinal)
                && !trimmed.StartsWith(@"\\?\", StringComparison.Ordinal)
                && trimmed.Length > 2 && trimmed[2] != '\\')
            {
                // UNC pattern — keep lexical form.
                if (p.Contains(trimmed, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                continue;
            }

            if (trimmed.Length >= 3 && char.IsLetter(trimmed[0]) && trimmed[1] == ':' && trimmed[2] == '\\')
            {
                var endsWithSep = trimmed.EndsWith('\\');
                var np = PathSafetyPolicy.NormalizePath(trimmed);
                if (np.Length == 3 && char.IsLetter(np[0]) && np[1] == ':' && np[2] == '\\'
                    && p.StartsWith(np, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                if (p.Equals(np, StringComparison.OrdinalIgnoreCase)
                    || p.StartsWith(np + "\\", StringComparison.OrdinalIgnoreCase)
                    || p.Contains("\\" + np + "\\", StringComparison.OrdinalIgnoreCase)
                    || (!endsWithSep && p.Contains(np, StringComparison.OrdinalIgnoreCase)))
                {
                    return true;
                }

                continue;
            }

            // Marker patterns such as "\Desktop\" or "OneDrive\".
            if (p.Contains(trimmed, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static PolicyDocument Normalize(PolicyDocument doc) => new(
        BlockedPathPatterns: doc.BlockedPathPatterns ?? [],
        AllowSoftwareNames: doc.AllowSoftwareNames ?? [],
        DenySoftwareNames: doc.DenySoftwareNames ?? [],
        AllowBatchUninstall: doc.AllowBatchUninstall,
        AllowRegistryDelete: doc.AllowRegistryDelete);

    private static string DefaultPath() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CleanSlate", "policy.json");
}

public sealed record PolicyDocument(
    IReadOnlyList<string> BlockedPathPatterns,
    IReadOnlyList<string> AllowSoftwareNames,
    IReadOnlyList<string> DenySoftwareNames,
    bool AllowBatchUninstall,
    bool AllowRegistryDelete)
{
    public static PolicyDocument Default() => new(
        BlockedPathPatterns:
        [
            @"C:\Windows\",
            @"C:\Program Files\WindowsApps\",
            @"\Desktop\",
            @"\Documents\",
            @"\Downloads\",
            @"OneDrive\",
        ],
        AllowSoftwareNames: [],
        DenySoftwareNames: [],
        AllowBatchUninstall: true,
        AllowRegistryDelete: true);
}