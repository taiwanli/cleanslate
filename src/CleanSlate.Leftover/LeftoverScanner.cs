using System.Text.RegularExpressions;
using CleanSlate.Core;
using CleanSlate.Safety;

namespace CleanSlate.Leftover;

/// <summary>
/// Scans file-system leftovers under known app data roots using simple name matching.
/// Registry/service scanning is a follow-up; this covers MVP FS residuals.
/// </summary>
public sealed class LeftoverScanner
{
    private static readonly PathSafetyPolicy Policy = new();
    private readonly PathMatcher _matcher = new();

    public IReadOnlyList<LeftoverItem> ScanDirectories(
        IEnumerable<string> rootDirectories,
        IEnumerable<string> nameHints,
        CancellationToken cancellationToken = default,
        int maxItems = 2000)
    {
        var hints = nameHints
            .Where(h => !string.IsNullOrWhiteSpace(h))
            .Select(h => h.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (hints.Count == 0)
        {
            return [];
        }

        var items = new List<LeftoverItem>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var root in rootDirectories)
        {
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
            {
                continue;
            }

            cancellationToken.ThrowIfCancellationRequested();
            // Files directly under the scan root (e.g. %LOCALAPPDATA%\MyApp.log) are siblings of the first-level folders.
            foreach (var file in EnumerateFilesSafe(root))
            {
                if (items.Count >= maxItems)
                {
                    break;
                }

                cancellationToken.ThrowIfCancellationRequested();
                if (MatchesAny(file, hints) && seen.Add(file))
                {
                    items.Add(CreateItem(LeftoverKind.File, file, hints));
                }
            }

            var stack = new Stack<string>();
            PushSubdirectories(root, stack);

            while (stack.Count > 0 && items.Count < maxItems)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var dir = stack.Pop();
                try
                {
                    if (new DirectoryInfo(dir).Attributes.HasFlag(FileAttributes.ReparsePoint))
                    {
                        continue;
                    }
                }
                catch
                {
                    continue;
                }

                if (MatchesAny(dir, hints))
                {
                    if (seen.Add(dir))
                    {
                        items.Add(CreateItem(LeftoverKind.Folder, dir, hints));
                    }

                    // Quarantining the folder covers its children; do not offer duplicate nested items.
                    continue;
                }

                foreach (var file in EnumerateFilesSafe(dir))
                {
                    if (items.Count >= maxItems)
                    {
                        break;
                    }

                    cancellationToken.ThrowIfCancellationRequested();
                    if (!MatchesAny(file, hints))
                    {
                        continue;
                    }

                    if (seen.Add(file))
                    {
                        items.Add(CreateItem(LeftoverKind.File, file, hints));
                    }
                }

                PushSubdirectories(dir, stack);
            }
        }

        return items
            .OrderBy(i => i.Kind)
            .ThenBy(i => i.PathOrKey, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private LeftoverItem CreateItem(LeftoverKind kind, string path, IReadOnlyList<string> hints)
    {
        var matched = hints.First(h => Matches(h, path));
        var confidence = ComputeConfidence(path, matched);
        var risk = Policy.EvaluateRisk(path, kind, confidence);
        var protection = Policy.GetProtection(path);

        return new LeftoverItem(
            Id: $"{kind}:{path}",
            Kind: kind,
            PathOrKey: path,
            MatchReason: $"Name matches '{matched}'",
            Confidence: confidence,
            Risk: risk,
            DefaultSelected: Policy.CanDefaultSelect(risk, confidence),
            Recoverable: protection == PathProtectionLevel.Protected
                ? Recoverability.None
                : Recoverability.Quarantine);
    }

    private static int ComputeConfidence(string path, string hint)
    {
        var name = Path.GetFileName(path.TrimEnd('\\')) ?? string.Empty;
        if (name.Equals(hint, StringComparison.OrdinalIgnoreCase))
        {
            return 90;
        }

        if (HintMatcher.IsWordMatch(name, hint))
        {
            return 75;
        }

        return 50;
    }

    private bool MatchesAny(string path, IReadOnlyList<string> hints)
    {
        foreach (var hint in hints)
        {
            if (Matches(hint, path))
            {
                return true;
            }
        }

        return false;
    }

    private bool Matches(string hint, string path)
    {
        if (hint.Contains('*') || hint.Contains('\\') || hint.Contains('/'))
        {
            return _matcher.Matches(path, hint);
        }

        var name = Path.GetFileName(path.TrimEnd('\\')) ?? string.Empty;
        return HintMatcher.IsWordMatch(name, hint);
    }

    private static void PushSubdirectories(string directory, Stack<string> stack)
    {
        try
        {
            foreach (var sub in Directory.EnumerateDirectories(directory, "*", new EnumerationOptions
            {
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.System | FileAttributes.ReparsePoint,
            }))
            {
                stack.Push(sub);
            }
        }
        catch
        {
            // ignore inaccessible folders
        }
    }

    private static IEnumerable<string> EnumerateFilesSafe(string directory)
    {
        var option = new EnumerationOptions
        {
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.System | FileAttributes.ReparsePoint,
        };

        IEnumerable<string> enumerable;
        try
        {
            enumerable = Directory.EnumerateFiles(directory, "*", option).ToList();
        }
        catch
        {
            yield break;
        }

        foreach (var path in enumerable)
        {
            yield return path;
        }
    }
}

internal sealed class PathMatcher
{
    private static readonly Regex EnvToken = new(@"%([A-Za-z0-9_()]+)%", RegexOptions.Compiled);

    public bool Matches(string path, string pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern))
        {
            return false;
        }

        var expanded = Expand(pattern);
        var normalizedPath = path.Replace('/', '\\');
        var normalizedPattern = expanded.Replace('/', '\\');

        if (normalizedPattern.Contains('*'))
        {
            var regex = "^" + Regex.Escape(normalizedPattern)
                .Replace(@"\*\*", ".*", StringComparison.Ordinal)
                .Replace(@"\*", @"[^\\]*", StringComparison.Ordinal) + "$";
            return Regex.IsMatch(normalizedPath, regex, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        }

        return normalizedPath.Contains(normalizedPattern, StringComparison.OrdinalIgnoreCase);
    }

    private static string Expand(string pattern)
    {
        return EnvToken.Replace(pattern, m =>
        {
            var name = m.Groups[1].Value;
            var value = Environment.GetEnvironmentVariable(name);
            return string.IsNullOrEmpty(value) ? m.Value : value.TrimEnd('\\');
        });
    }
}