using System.Text.RegularExpressions;
using CleanSlate.Core;
using CleanSlate.Safety;

namespace CleanSlate.AgentRules;

/// <summary>
/// Resolves agent rule path patterns and builds layered cleanup plan items.
/// Issue 002: each layer must have its own relative path; layers never map to the agent root.
/// </summary>
public sealed class AgentCleanupPlanner
{
    private readonly PathSafetyPolicy _policy = new();

    public IReadOnlyList<AgentLayerItem> BuildPlan(
        AgentCleanupRule rule,
        bool onlySelectedLayers = false,
        ISet<string>? selectedLayerNames = null)
    {
        var items = new List<AgentLayerItem>();
        var roots = ExpandRoots(rule.PathPatterns);

        foreach (var layer in rule.Layers)
        {
            if (onlySelectedLayers && selectedLayerNames is not null && !selectedLayerNames.Contains(layer.Name))
            {
                continue;
            }

            var sensitive = AgentLayerClassifier.IsCredentialOrModel(layer.Name);
            var risk = sensitive && layer.Risk is RiskLevel.Low or RiskLevel.Medium
                ? RiskLevel.High
                : layer.Risk;
            var defaultSelected = sensitive ? false : layer.DefaultSelected;

            // Issue 002: no layer-specific path => not executable
            if (string.IsNullOrWhiteSpace(layer.RelativePath))
            {
                items.Add(new AgentLayerItem(
                    AgentId: rule.AgentId,
                    DisplayName: rule.DisplayName,
                    LayerName: layer.Name,
                    Risk: risk,
                    DefaultSelected: false,
                    TargetPath: string.Empty,
                    Notes: string.IsNullOrWhiteSpace(layer.Notes)
                        ? "Layer has no relativePath — execution blocked"
                        : layer.Notes + " (no relativePath — blocked)",
                    Expanded: false));
                continue;
            }

            foreach (var root in roots)
            {
                if (!TryCombineLayerPath(root, layer.RelativePath!, out var target, out var error))
                {
                    items.Add(new AgentLayerItem(
                        AgentId: rule.AgentId,
                        DisplayName: rule.DisplayName,
                        LayerName: layer.Name,
                        Risk: risk,
                        DefaultSelected: false,
                        TargetPath: string.Empty,
                        Notes: error,
                        Expanded: false));
                    continue;
                }

                if (_policy.GetProtection(target) == PathProtectionLevel.Protected)
                {
                    items.Add(new AgentLayerItem(
                        AgentId: rule.AgentId,
                        DisplayName: rule.DisplayName,
                        LayerName: layer.Name,
                        Risk: RiskLevel.Protected,
                        DefaultSelected: false,
                        TargetPath: string.Empty,
                        Notes: "Layer resolves to a protected path — execution blocked",
                        Expanded: false));
                    continue;
                }

                items.Add(new AgentLayerItem(
                    AgentId: rule.AgentId,
                    DisplayName: rule.DisplayName,
                    LayerName: layer.Name,
                    Risk: risk,
                    DefaultSelected: defaultSelected,
                    TargetPath: target,
                    Notes: layer.Notes,
                    Expanded: Directory.Exists(target) || File.Exists(target)));
            }
        }

        return items;
    }

    /// <summary>Join root + relative layer path; block path traversal or absolute paths outside root.</summary>
    public static string CombineLayerPath(string root, string relativePath)
    {
        if (!TryCombineLayerPath(root, relativePath, out var target, out var error))
        {
            throw new InvalidOperationException(error);
        }

        return target;
    }

    internal static bool TryCombineLayerPath(string root, string relativePath, out string target, out string error)
    {
        target = string.Empty;
        error = "Invalid layer path";

        if (string.IsNullOrWhiteSpace(root) || !Path.IsPathFullyQualified(root))
        {
            error = "Layer root is not an absolute path — execution blocked";
            return false;
        }

        var normalizedRoot = Path.GetFullPath(root).TrimEnd('\\');
        if (normalizedRoot.Length == 0 || (normalizedRoot.Length == 2 && normalizedRoot[1] == ':'))
        {
            error = "Layer root must not be a drive root — execution blocked";
            return false;
        }

        if (string.IsNullOrWhiteSpace(relativePath))
        {
            error = "Layer has no relativePath — execution blocked";
            return false;
        }

        var rel = relativePath.Trim().Replace('/', '\\');
        if (rel.StartsWith('\\')
            || Path.IsPathRooted(rel)
            || rel.Contains(':', StringComparison.Ordinal)
            || rel.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
            || rel.Contains('*', StringComparison.Ordinal)
            || rel.Contains('?', StringComparison.Ordinal))
        {
            error = "Layer relativePath is not a simple relative path — execution blocked";
            return false;
        }

        var segments = rel.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0
            || segments.Any(s => s is "." or ".." || s.Trim().Length == 0 || s != s.Trim())
            || rel.Contains("..", StringComparison.Ordinal))
        {
            error = "Layer relativePath must not contain '.' or '..' — execution blocked";
            return false;
        }

        try
        {
            var combined = Path.GetFullPath(Path.Combine(normalizedRoot, string.Join('\\', segments)));
            var rootWithSep = normalizedRoot + "\\";
            if (!combined.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase))
            {
                error = "Layer path escapes its root — execution blocked";
                return false;
            }

            target = combined;
            error = string.Empty;
            return true;
        }
        catch (Exception ex)
        {
            error = "Invalid layer path: " + ex.Message;
            return false;
        }
    }

    public IReadOnlyList<string> ExpandRoots(IEnumerable<string> patterns)
    {
        var roots = new List<string>();
        foreach (var pattern in patterns)
        {
            if (string.IsNullOrWhiteSpace(pattern))
            {
                continue;
            }

            var expanded = Environment.ExpandEnvironmentVariables(pattern.Trim());
            if (expanded.Contains('%'))
            {
                continue;
            }

            expanded = expanded.Replace('/', '\\');

            // Strip trailing wildcards for directory roots
            expanded = Regex.Replace(expanded, @"[\\*]+$", string.Empty);
            if (expanded.EndsWith(":", StringComparison.Ordinal))
            {
                expanded += "\\";
            }

            if (string.IsNullOrWhiteSpace(expanded) || !Path.IsPathFullyQualified(expanded))
            {
                continue;
            }

            string full;
            try
            {
                full = Path.GetFullPath(expanded).TrimEnd('\\');
            }
            catch
            {
                continue;
            }

            if (full.Length <= 2 || (full.Length == 3 && full[1] == ':'))
            {
                continue;
            }

            if (_policy.GetProtection(full) == PathProtectionLevel.Protected)
            {
                continue;
            }

            if (!roots.Contains(full, StringComparer.OrdinalIgnoreCase))
            {
                roots.Add(full);
            }
        }

        return roots;
    }

    public IReadOnlyList<string> EnumerateTargets(AgentLayerItem item, int max = 200)
    {
        var results = new List<string>();
        if (!item.Expanded || string.IsNullOrWhiteSpace(item.TargetPath))
        {
            return results;
        }

        try
        {
            if (File.Exists(item.TargetPath))
            {
                results.Add(item.TargetPath);
                return results;
            }

            if (!Directory.Exists(item.TargetPath))
            {
                return results;
            }

            foreach (var file in Directory.EnumerateFiles(item.TargetPath, "*", new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                MaxRecursionDepth = 4,
                AttributesToSkip = FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint,
            }))
            {
                results.Add(file);
                if (results.Count >= max)
                {
                    break;
                }
            }
        }
        catch
        {
            // ignore IO races
        }

        return results;
    }
}

public sealed record AgentLayerItem(
    string AgentId,
    string DisplayName,
    string LayerName,
    RiskLevel Risk,
    bool DefaultSelected,
    string TargetPath,
    string? Notes,
    bool Expanded);

public sealed record AgentCleanupResult(
    int Processed,
    int Deleted,
    int Skipped,
    IReadOnlyList<string> Errors)
{
    public string? BackupPath { get; init; }
}