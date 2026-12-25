using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CleanSlate.AgentRules;

/// <summary>
/// Hot-updates rule packs from a remote URL or local/network path with optional SHA256 check.
/// </summary>
public sealed class RulePackUpdater
{
    public const int MaxRulePackBytes = 5 * 1024 * 1024;

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };

    public async Task<RulePackUpdateResult> UpdateFromUrlAsync(
        string url,
        string destinationPath,
        string? expectedSha256 = null,
        CancellationToken cancellationToken = default)
    {
        if (!TryValidateHttpsUrl(url, out var uri, out var urlError))
        {
            return RulePackUpdateResult.Fail("E_URL", urlError);
        }

        try
        {
            using var response = await Http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return RulePackUpdateResult.Fail("E_HTTP", $"HTTP {(int)response.StatusCode}");
            }

            if (response.Content.Headers.ContentLength is > MaxRulePackBytes)
            {
                return RulePackUpdateResult.Fail("E_SIZE", "Rule pack exceeds size limit.");
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            var bytes = await ReadLimitedAsync(stream, MaxRulePackBytes, cancellationToken);
            if (bytes is null)
            {
                return RulePackUpdateResult.Fail("E_SIZE", "Rule pack exceeds size limit.");
            }

            return ApplyBytes(bytes, destinationPath, expectedSha256, url);
        }
        catch (Exception ex)
        {
            return RulePackUpdateResult.Fail("E_UPDATE", ex.Message);
        }
    }

    public RulePackUpdateResult UpdateFromFile(string sourcePath, string destinationPath, string? expectedSha256 = null)
    {
        try
        {
            if (!File.Exists(sourcePath))
            {
                return RulePackUpdateResult.Fail("E_SRC", "Source rule pack not found.");
            }

            var info = new FileInfo(sourcePath);
            if (info.Length > MaxRulePackBytes)
            {
                return RulePackUpdateResult.Fail("E_SIZE", "Rule pack exceeds size limit.");
            }

            var bytes = File.ReadAllBytes(sourcePath);
            return ApplyBytes(bytes, destinationPath, expectedSha256, sourcePath);
        }
        catch (Exception ex)
        {
            return RulePackUpdateResult.Fail("E_SRC", ex.Message);
        }
    }

    private static RulePackUpdateResult ApplyBytes(byte[] bytes, string destinationPath, string? expectedSha256, string source)
    {
        if (bytes is null || bytes.Length == 0)
        {
            return RulePackUpdateResult.Fail("E_JSON", "Rule pack is empty.");
        }

        if (bytes.Length > MaxRulePackBytes)
        {
            return RulePackUpdateResult.Fail("E_SIZE", "Rule pack exceeds size limit.");
        }

        var actual = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        if (!string.IsNullOrWhiteSpace(expectedSha256)
            && !actual.Equals(expectedSha256.Trim().ToLowerInvariant(), StringComparison.Ordinal))
        {
            return RulePackUpdateResult.Fail("E_HASH", $"SHA256 mismatch: {actual}");
        }

        // Validate JSON and rule semantics before touching the installed pack.
        try
        {
            using var _ = JsonDocument.Parse(bytes);
            var loaded = new AgentRuleLoader().LoadJson(Encoding.UTF8.GetString(bytes));
            if (!loaded.Success)
            {
                return RulePackUpdateResult.Fail("E_RULE_INVALID", loaded.ErrorMessage ?? "Invalid rule pack.");
            }
        }
        catch (Exception ex)
        {
            return RulePackUpdateResult.Fail("E_JSON", ex.Message);
        }

        string fullDest;
        try
        {
            fullDest = Path.GetFullPath(destinationPath);
            if (Directory.Exists(fullDest))
            {
                return RulePackUpdateResult.Fail("E_DEST", "Destination is a directory.");
            }

            var dir = Path.GetDirectoryName(fullDest);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }

            // Backup previous pack before replacement.
            if (File.Exists(fullDest))
            {
                File.Copy(fullDest, fullDest + ".bak", overwrite: true);
            }

            var temp = fullDest + ".tmp-" + Guid.NewGuid().ToString("N")[..8];
            try
            {
                File.WriteAllBytes(temp, bytes);
                File.Move(temp, fullDest, overwrite: true);
            }
            finally
            {
                try { if (File.Exists(temp)) File.Delete(temp); } catch { }
            }

            return RulePackUpdateResult.Ok(fullDest, actual, source);
        }
        catch (Exception ex)
        {
            return RulePackUpdateResult.Fail("E_WRITE", ex.Message);
        }
    }

    /// <summary>CDN path entry that reuses validation/write pipeline.</summary>
    public RulePackUpdateResult ApplyForCdn(byte[] bytes, string destinationPath, string? expectedSha256, string source) =>
        ApplyBytes(bytes, destinationPath, expectedSha256, source);

    internal static bool TryValidateHttpsUrl(string? url, out Uri uri, out string error)
    {
        uri = null!;
        error = "URL must be an absolute HTTPS URL.";
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var parsed))
        {
            return false;
        }

        if (parsed.Scheme == Uri.UriSchemeHttps
            || (parsed.Scheme == Uri.UriSchemeHttp && parsed.IsLoopback))
        {
            uri = parsed;
            error = string.Empty;
            return true;
        }

        return false;
    }

    internal static async Task<byte[]?> ReadLimitedAsync(Stream stream, int maxBytes, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        var buffer = new byte[81920];
        while (true)
        {
            var read = await stream.ReadAsync(buffer, ct);
            if (read <= 0)
            {
                break;
            }

            if (ms.Length + read > maxBytes)
            {
                return null;
            }

            ms.Write(buffer, 0, read);
        }

        return ms.ToArray();
    }
}

public sealed record RulePackUpdateResult(
    bool Success,
    string? DestinationPath,
    string? Sha256,
    string? Source,
    string? ErrorCode,
    string? ErrorMessage)
{
    public static RulePackUpdateResult Ok(string dest, string sha256, string source) =>
        new(true, dest, sha256, source, null, null);

    public static RulePackUpdateResult Fail(string code, string message) =>
        new(false, null, null, null, code, message);
}