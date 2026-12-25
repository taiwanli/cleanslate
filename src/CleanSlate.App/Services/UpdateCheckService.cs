using System.Net.Http;
using System.Reflection;
using System.Text.Json;

namespace CleanSlate.App.Services;

/// <summary>Checks the configured release feed (GitHub Releases API format) for a newer version.</summary>
public sealed class UpdateCheckService
{
    public const string DefaultFeedUrl = "https://api.github.com/repos/taiwanli/cleanslate/releases/latest";

    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(12) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("CleanSlate-Updater/1.0");
        return client;
    }

    public string CurrentVersion => GetCurrentVersion();

    public async Task<ReleaseCheckResult> CheckAsync(string? feedUrl = null, CancellationToken ct = default)
    {
        var url = string.IsNullOrWhiteSpace(feedUrl) ? DefaultFeedUrl : feedUrl.Trim();
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && !(uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)))
        {
            return ReleaseCheckResult.Fail(CurrentVersion, "更新地址必须是 HTTPS 链接。");
        }

        try
        {
            using var response = await Http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                return ReleaseCheckResult.Fail(CurrentVersion, "仓库尚未发布 Release。");
            }

            if (!response.IsSuccessStatusCode)
            {
                return ReleaseCheckResult.Fail(CurrentVersion, $"更新服务返回 HTTP {(int)response.StatusCode}。");
            }

            var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return ReleaseInfoParser.Parse(CurrentVersion, json);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return ReleaseCheckResult.Fail(CurrentVersion, "检查更新超时。");
        }
        catch (Exception ex)
        {
            return ReleaseCheckResult.Fail(CurrentVersion, "检查更新失败：" + ex.Message);
        }
    }

    public static string GetCurrentVersion()
    {
        var asm = typeof(UpdateCheckService).Assembly;
        var info = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                   ?? asm.GetName().Version?.ToString()
                   ?? "0.0.0";
        var plus = info.IndexOf('+');
        return plus > 0 ? info[..plus] : info;
    }
}

public static class ReleaseInfoParser
{
    public static ReleaseCheckResult Parse(string currentVersion, string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return ReleaseCheckResult.Fail(currentVersion, "更新信息格式无效。");
            }

            var tag = root.TryGetProperty("tag_name", out var tagEl) && tagEl.ValueKind == JsonValueKind.String
                ? tagEl.GetString()
                : null;
            var releaseUrl = root.TryGetProperty("html_url", out var urlEl) && urlEl.ValueKind == JsonValueKind.String
                ? urlEl.GetString()
                : null;
            var draft = root.TryGetProperty("draft", out var draftEl) && draftEl.ValueKind == JsonValueKind.True;
            var prerelease = root.TryGetProperty("prerelease", out var preEl) && preEl.ValueKind == JsonValueKind.True;
            var assets = new List<ReleaseAsset>();
            if (root.TryGetProperty("assets", out var assetsEl) && assetsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var assetEl in assetsEl.EnumerateArray())
                {
                    if (assetEl.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    var name = assetEl.TryGetProperty("name", out var nEl) && nEl.ValueKind == JsonValueKind.String ? nEl.GetString() : null;
                    var downloadUrl = assetEl.TryGetProperty("browser_download_url", out var dEl) && dEl.ValueKind == JsonValueKind.String ? dEl.GetString() : null;
                    var size = assetEl.TryGetProperty("size", out var sEl) && sEl.ValueKind == JsonValueKind.Number && sEl.TryGetInt64(out var bytes) ? bytes : 0;
                    if (!string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(downloadUrl))
                    {
                        assets.Add(new ReleaseAsset(name, downloadUrl, size));
                    }
                }
            }

            if (string.IsNullOrWhiteSpace(tag)
                || !Version.TryParse(tag.Trim().TrimStart('v', 'V').Split('-', '+')[0], out var latest)
                || !Version.TryParse(currentVersion.Trim().TrimStart('v', 'V').Split('-', '+')[0], out var current))
            {
                return ReleaseCheckResult.Fail(currentVersion, "无法识别版本号。");
            }

            if (draft || prerelease)
            {
                return new ReleaseCheckResult(false, currentVersion, latest.ToString(), releaseUrl, "最新 Release 为预发布版本，暂不提示更新。", null) { Assets = assets };
            }

            if (latest > current)
            {
                return new ReleaseCheckResult(true, currentVersion, latest.ToString(), releaseUrl, $"发现新版本 {latest}，当前版本 {currentVersion}。", null) { Assets = assets };
            }

            return new ReleaseCheckResult(false, currentVersion, latest.ToString(), releaseUrl, $"当前已是最新版本 {currentVersion}。", null) { Assets = assets };
        }
        catch (Exception ex)
        {
            return ReleaseCheckResult.Fail(currentVersion, "解析更新信息失败：" + ex.Message);
        }
    }
}

public sealed record ReleaseAsset(string Name, string DownloadUrl, long Size);

public sealed record ReleaseCheckResult(
    bool HasUpdate,
    string CurrentVersion,
    string? LatestVersion,
    string? ReleaseUrl,
    string Summary,
    string? Error)
{
    public IReadOnlyList<ReleaseAsset> Assets { get; init; } = [];

    public bool Success => Error is null;

    public static ReleaseCheckResult Fail(string currentVersion, string error) =>
        new(false, currentVersion, null, null, error, error);
}