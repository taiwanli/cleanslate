using CleanSlate.Core;

namespace CleanSlate.AgentRules;

/// <summary>
/// Finds project-level agent leftover directories (.claude, .cursor, ...) under a workspace root.
/// </summary>
public sealed class ProjectAgentResidualScanner
{
    private static readonly string[] Markers =
    [
        ".claude",
        ".cursor",
        ".codex",
        ".continue",
        ".aider",
        ".codeium",
        ".windsurf",
        ".trae",
        ".mimo",
        ".agent",
    ];

    public IReadOnlyList<LeftoverItem> Scan(string workspaceRoot, CancellationToken cancellationToken = default)
    {
        var items = new List<LeftoverItem>();
        if (string.IsNullOrWhiteSpace(workspaceRoot) || !Directory.Exists(workspaceRoot))
        {
            return items;
        }

        IEnumerable<string> directories;
        IEnumerable<string> claudeFiles;
        try
        {
            directories = Directory.EnumerateDirectories(workspaceRoot);
            claudeFiles = Directory.EnumerateFiles(workspaceRoot, "CLAUDE.md", SearchOption.TopDirectoryOnly);
        }
        catch
        {
            return items;
        }

        try
        {
            foreach (var dir in directories)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var name = Path.GetFileName(dir);
                if (!Markers.Contains(name, StringComparer.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (new DirectoryInfo(dir).Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    continue;
                }

                items.Add(new LeftoverItem(
                    Id: $"proj:{dir}",
                    Kind: LeftoverKind.Folder,
                    PathOrKey: dir,
                    MatchReason: "Project-level agent config folder",
                    Confidence: 80,
                    Risk: RiskLevel.Medium,
                    DefaultSelected: false,
                    Recoverable: Recoverability.Quarantine));
            }
        }
        catch
        {
            // ignore enumeration races
        }

        try
        {
            foreach (var file in claudeFiles)
            {
                cancellationToken.ThrowIfCancellationRequested();
                items.Add(new LeftoverItem(
                    Id: $"proj:{file}",
                    Kind: LeftoverKind.File,
                    PathOrKey: file,
                    MatchReason: "Agent instruction file (keep unless user confirms)",
                    Confidence: 60,
                    Risk: RiskLevel.High,
                    DefaultSelected: false,
                    Recoverable: Recoverability.Quarantine));
            }
        }
        catch
        {
            // ignore enumeration races
        }

        return items;
    }
}