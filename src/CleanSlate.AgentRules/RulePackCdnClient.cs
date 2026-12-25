using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CleanSlate.AgentRules;

/// <summary>
/// Official rule-pack CDN source: versioned manifest + package with SHA256 integrity.
/// Default endpoints are overridable via policy/local config.
/// </summary>
public sealed class RulePackCdnClient
{
    /// <summary>Primary official CDN (placeholder corporate/public bucket). Override in production.</summary>
    public const string DefaultManifestUrl = "https://cdn.cleanslate.app/rules/manifest.json";

    public const string FallbackManifestUrl = "https://raw.githubusercontent.com/cleanslate-rules/agent-rules/main/manifest.json";

    private const int MaxManifestBytes = 1024 * 1024;
    private const int MaxRulePackBytes = RulePackUpdater.MaxRulePackBytes;

    private static readonly string[] AllowedDownloadHosts =
    [
        "cdn.cleanslate.app",
        "raw.githubusercontent.com",
        "github.com",
        "objects.githubusercontent.com",
    ];

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(45) };

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public string ManifestUrl { get; }

    public RulePackCdnClient(string? manifestUrl = null)
    {
        ManifestUrl = string.IsNullOrWhiteSpace(manifestUrl) ? DefaultManifestUrl : manifestUrl;
    }

    public async Task<RulePackCdnCheckResult> CheckAsync(CancellationToken ct = default)
    {
        try
        {
            var manifestJson = await FetchManifestStringAsync(ManifestUrl, ct);
            if (manifestJson is null)
            {
                manifestJson = await FetchManifestStringAsync(FallbackManifestUrl, ct);
            }

            if (manifestJson is null)
            {
                return RulePackCdnCheckResult.Fail("E_CDN_UNREACHABLE", $"Cannot reach manifest: {ManifestUrl}");
            }

            var manifest = JsonSerializer.Deserialize<RulePackManifest>(manifestJson, Json);
            if (manifest is null || string.IsNullOrWhiteSpace(manifest.DownloadUrl))
            {
                return RulePackCdnCheckResult.Fail("E_MANIFEST", "Invalid CDN manifest.");
            }

            if (!RulePackUpdater.TryValidateHttpsUrl(manifest.DownloadUrl, out var downloadUri, out var urlError)
                || !IsAllowedDownloadHost(ManifestUrl, downloadUri))
            {
                return RulePackCdnCheckResult.Fail("E_MANIFEST_URL", urlError.Length > 0 ? urlError : "Download host is not allowed.");
            }

            return RulePackCdnCheckResult.Ok(manifest, manifestJson);
        }
        catch (Exception ex)
        {
            return RulePackCdnCheckResult.Fail("E_CDN", ex.Message);
        }
    }

    public async Task<RulePackUpdateResult> UpdateAsync(
        string destinationPath,
        string? currentSha256 = null,
        CancellationToken ct = default)
    {
        try
        {
            var check = await CheckAsync(ct);
            if (!check.Success || check.Manifest is null)
            {
                return RulePackUpdateResult.Fail(check.ErrorCode ?? "E_CDN", check.ErrorMessage ?? "CDN check failed");
            }

            var manifest = check.Manifest;
            if (string.IsNullOrWhiteSpace(manifest.Sha256))
            {
                return RulePackUpdateResult.Fail("E_HASH_MISSING", "Manifest must provide a SHA256 hash.");
            }

            if (!string.IsNullOrWhiteSpace(currentSha256)
                && currentSha256.Equals(manifest.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                return RulePackUpdateResult.Ok(destinationPath, manifest.Sha256, "cdn:up-to-date");
            }

            if (!RulePackUpdater.TryValidateHttpsUrl(manifest.DownloadUrl, out var downloadUri, out var urlError)
                || !IsAllowedDownloadHost(ManifestUrl, downloadUri))
            {
                return RulePackUpdateResult.Fail("E_MANIFEST_URL", urlError.Length > 0 ? urlError : "Download host is not allowed.");
            }

            var bytes = await FetchBytesAsync(downloadUri, MaxRulePackBytes, ct);
            if (bytes is null)
            {
                return RulePackUpdateResult.Fail("E_DOWNLOAD", $"Cannot download {manifest.DownloadUrl}");
            }

            var updater = new RulePackUpdater();
            return updater.ApplyForCdn(bytes, destinationPath, manifest.Sha256, "cdn:" + manifest.DownloadUrl);
        }
        catch (Exception ex)
        {
            return RulePackUpdateResult.Fail("E_UPDATE", ex.Message);
        }
    }

    public static string? ComputeLocalSha256(string filePath)
    {
        try
        {
            if (!File.Exists(filePath))
            {
                return null;
            }

            using var stream = File.OpenRead(filePath);
            return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
        }
        catch
        {
            return null;
        }
    }

    private bool IsAllowedDownloadHost(string manifestUrl, Uri downloadUri)
    {
        if (AllowedDownloadHosts.Contains(downloadUri.Host, StringComparer.OrdinalIgnoreCase))
        {
            return true;
        }

        return Uri.TryCreate(manifestUrl, UriKind.Absolute, out var manifestUri)
            && manifestUri.Host.Equals(downloadUri.Host, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<string?> FetchManifestStringAsync(string url, CancellationToken ct)
    {
        if (!RulePackUpdater.TryValidateHttpsUrl(url, out var uri, out _))
        {
            return null;
        }

        var bytes = await FetchBytesAsync(uri, MaxManifestBytes, ct);
        return bytes is null ? null : Encoding.UTF8.GetString(bytes);
    }

    private static async Task<byte[]?> FetchBytesAsync(Uri uri, int maxBytes, CancellationToken ct)
    {
        try
        {
            using var response = await Http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            if (response.Content.Headers.ContentLength is > int.MaxValue)
            {
                return null;
            }

            if (response.Content.Headers.ContentLength is { } length && length > maxBytes)
            {
                return null;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            return await RulePackUpdater.ReadLimitedAsync(stream, maxBytes, ct);
        }
        catch
        {
            return null;
        }
    }
}

public sealed record RulePackManifest(
    string Version,
    string? DownloadUrl,
    string? Sha256,
    DateTime? PublishedUtc,
    string? Notes);

public sealed record RulePackCdnCheckResult(
    bool Success,
    RulePackManifest? Manifest,
    string? RawManifestJson,
    string? ErrorCode,
    string? ErrorMessage)
{
    public static RulePackCdnCheckResult Ok(RulePackManifest manifest, string raw) =>
        new(true, manifest, raw, null, null);

    public static RulePackCdnCheckResult Fail(string code, string message) =>
        new(false, null, null, code, message);
}