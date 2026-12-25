using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CleanSlate.App.Services;

public sealed class UpdateManifest
{
    public string Version { get; set; } = string.Empty;

    public string AssetName { get; set; } = string.Empty;

    public string DownloadUrl { get; set; } = string.Empty;

    public string Sha256 { get; set; } = string.Empty;

    public string SignatureAlgorithm { get; set; } = "RSA-SHA256";

    public string Signature { get; set; } = string.Empty;

    public long Size { get; set; }

    public DateTime? PublishedUtc { get; set; }
}

public sealed record UpdateDownloadResult(
    bool Ok,
    string Message,
    string? ErrorCode = null,
    UpdateManifest? Manifest = null,
    string? PackagePath = null,
    string? Sha256 = null);

public sealed record UpdateStageResult(bool Ok, string Message, string? PayloadRoot = null, string? ErrorCode = null);

public sealed record UpdateApplyResult(bool Ok, bool RolledBack, string Message, string? BackupPath = null, string? ErrorCode = null);

public sealed record PendingUpdateRecord(
    string Version,
    string PackagePath,
    string PayloadRoot,
    string Sha256,
    bool HasAppSubfolder,
    DateTime Utc);

public sealed record LastInstallRecord(
    string Version,
    string TargetAppDir,
    string BackupDir,
    string AppRoot,
    DateTime Utc);

/// <summary>
/// Signed-manifest self-update: HTTPS + RSA signature + SHA-256 verification, staging, install with rollback.
/// User confirmation is always required by the UI; nothing is downloaded or installed silently.
/// </summary>
public sealed class SelfUpdateService
{
    public const string ManifestAssetName = "update-manifest.json";
    public const long MaxPackageBytes = 512L * 1024 * 1024;
    private const long MaxManifestBytes = 128 * 1024;

    /// <summary>Public key for release update manifests. The matching private key is not stored in the repository.</summary>
    public const string EmbeddedPublicKeyPem = """
        -----BEGIN PUBLIC KEY-----
        MIIBIjANBgkqhkiG9w0BAQEFAAOCAQ8AMIIBCgKCAQEAzxVbKzFcKfAkCv7Japie
        YZWnx9ENcTwyxyR0KhRYoo/ou+GI4hmMTtlKoaFg6mlvl6sKiCdeBIdZglUbxPMp
        s5evwuX39v2uRkEMToT9RZ9drNDV44028jOZD7WVorrutpNqlSgiweEXPLNQRMXR
        MuGkct9EzDD04sD3vCLznd55dirvTMsEMpo8P4j3IUEwXrEWLeASw9WIopecVX00
        P5ZMz50ldkvVCbA1XQUqZ6Bp0eKJ1wBmbhdcgT4VXB/1NqnlRtvsxcx/puiz90gw
        tPBejrUy+oaB0YsEB8kTxb9YRVvExHYSFa/ukWIxuP/kmVUI8MWXI2x1Gqbprd02
        BQIDAQAB
        -----END PUBLIC KEY-----
        """;

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
    };

    private readonly string _stagingRoot;
    private readonly string _publicKeyPem;
    private readonly HttpClient _http;

    public SelfUpdateService(string? stagingRoot = null, string? publicKeyPem = null, HttpClient? httpClient = null)
    {
        _stagingRoot = Path.GetFullPath(stagingRoot ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "CleanSlate",
            "update"));
        _publicKeyPem = string.IsNullOrWhiteSpace(publicKeyPem) ? EmbeddedPublicKeyPem : publicKeyPem;
        _http = httpClient ?? CreateClient();
    }

    public string StagingRoot => _stagingRoot;

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("CleanSlate-Updater/1.0");
        return client;
    }

    public static bool IsAllowedUpdateUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri))
        {
            return false;
        }

        return uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback);
    }

    public static string ComposeSigningPayload(UpdateManifest manifest) =>
        manifest.Version.Trim() + "\n"
        + manifest.AssetName.Trim() + "\n"
        + manifest.Sha256.Trim().ToLowerInvariant() + "\n"
        + manifest.DownloadUrl.Trim();

    public static bool VerifySignature(UpdateManifest manifest, string publicKeyPem)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(manifest.Signature)
                || !string.Equals(manifest.SignatureAlgorithm, "RSA-SHA256", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var signature = Convert.FromBase64String(manifest.Signature.Trim());
            var payload = Encoding.UTF8.GetBytes(ComposeSigningPayload(manifest));
            using var rsa = RSA.Create();
            rsa.ImportFromPem(publicKeyPem);
            return rsa.VerifyData(payload, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        }
        catch
        {
            return false;
        }
    }

    public static string SignManifest(UpdateManifest manifest, string privateKeyPem)
    {
        var payload = Encoding.UTF8.GetBytes(ComposeSigningPayload(manifest));
        using var rsa = RSA.Create();
        rsa.ImportFromPem(privateKeyPem);
        var signature = rsa.SignData(payload, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return Convert.ToBase64String(signature);
    }

    /// <summary>Reads and validates a local manifest file (used by tools/tests and future offline update channels).</summary>
    public UpdateDownloadResult ValidateManifestJson(string json, string? expectedVersion = null)
    {
        try
        {
            var manifest = JsonSerializer.Deserialize<UpdateManifest>(json, Json);
            if (manifest is null)
            {
                return new UpdateDownloadResult(false, "更新清单为空。", "E_UPDATE_MANIFEST");
            }

            var validation = ValidateManifestFields(manifest, expectedVersion);
            if (validation is not null)
            {
                return new UpdateDownloadResult(false, validation, "E_UPDATE_MANIFEST", manifest);
            }

            if (!VerifySignature(manifest, _publicKeyPem))
            {
                return new UpdateDownloadResult(false, "更新清单签名校验失败，已拒绝。", "E_UPDATE_SIGNATURE", manifest);
            }

            return new UpdateDownloadResult(true, "更新清单签名校验通过。", null, manifest);
        }
        catch (Exception ex)
        {
            return new UpdateDownloadResult(false, "解析更新清单失败：" + ex.Message, "E_UPDATE_MANIFEST");
        }
    }

    public async Task<UpdateDownloadResult> DownloadAndVerifyAsync(
        ReleaseCheckResult release,
        string? manifestUrl = null,
        CancellationToken ct = default)
    {
        if (release is null || !release.HasUpdate || string.IsNullOrWhiteSpace(release.LatestVersion))
        {
            return new UpdateDownloadResult(false, "当前没有可下载的新版本。", "E_UPDATE_NONE");
        }

        var manifestAddress = manifestUrl;
        if (string.IsNullOrWhiteSpace(manifestAddress))
        {
            manifestAddress = release.Assets.FirstOrDefault(a => a.Name.Equals(ManifestAssetName, StringComparison.OrdinalIgnoreCase))?.DownloadUrl;
        }

        if (!IsAllowedUpdateUrl(manifestAddress))
        {
            return new UpdateDownloadResult(false, "更新清单地址必须为 HTTPS（或本机回环测试地址）。", "E_UPDATE_URL");
        }

        try
        {
            using var manifestResponse = await _http.GetAsync(manifestAddress, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!manifestResponse.IsSuccessStatusCode)
            {
                return new UpdateDownloadResult(false, $"下载更新清单失败：HTTP {(int)manifestResponse.StatusCode}", "E_UPDATE_MANIFEST");
            }

            var manifestJson = await manifestResponse.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (Encoding.UTF8.GetByteCount(manifestJson) > MaxManifestBytes)
            {
                return new UpdateDownloadResult(false, "更新清单超过大小限制。", "E_UPDATE_MANIFEST");
            }

            var validated = ValidateManifestJson(manifestJson, release.LatestVersion);
            if (!validated.Ok || validated.Manifest is null)
            {
                return validated;
            }

            var manifest = validated.Manifest;
            if (!IsAllowedUpdateUrl(manifest.DownloadUrl))
            {
                return new UpdateDownloadResult(false, "安装包地址必须为 HTTPS（或本机回环测试地址），已拒绝。", "E_UPDATE_URL", manifest);
            }

            var versionDir = Path.Combine(_stagingRoot, SafeSegment(manifest.Version));
            Directory.CreateDirectory(versionDir);
            var packageName = SafeSegment(manifest.AssetName);
            var partPath = Path.Combine(versionDir, packageName + ".part");
            var finalPath = Path.Combine(versionDir, packageName);

            using (var response = await _http.GetAsync(manifest.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
            {
                if (!response.IsSuccessStatusCode)
                {
                    return new UpdateDownloadResult(false, $"下载安装包失败：HTTP {(int)response.StatusCode}", "E_UPDATE_DOWNLOAD", manifest);
                }

                await using var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                await using var output = File.Create(partPath);
                using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buffer = new byte[81920];
                long total = 0;
                while (true)
                {
                    var read = await input.ReadAsync(buffer, ct).ConfigureAwait(false);
                    if (read == 0)
                    {
                        break;
                    }

                    total += read;
                    if (total > MaxPackageBytes)
                    {
                        output.Close();
                        TryDelete(partPath);
                        return new UpdateDownloadResult(false, "安装包超过大小限制，已拒绝。", "E_UPDATE_SIZE", manifest);
                    }

                    sha.AppendData(buffer, 0, read);
                    await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                }

                await output.FlushAsync(ct).ConfigureAwait(false);
                var actualSha = Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
                if (!actualSha.Equals(manifest.Sha256.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    output.Close();
                    TryDelete(partPath);
                    return new UpdateDownloadResult(false, "安装包 SHA-256 校验失败，已删除临时文件并拒绝。", "E_UPDATE_HASH", manifest);
                }

                output.Close();
                File.Move(partPath, finalPath, overwrite: true);
                return new UpdateDownloadResult(true, "安装包下载并校验通过，已暂存。", null, manifest, finalPath, actualSha);
            }
        }
        catch (OperationCanceledException)
        {
            return new UpdateDownloadResult(false, "下载已取消。", "E_CANCELLED");
        }
        catch (Exception ex)
        {
            return new UpdateDownloadResult(false, "下载更新失败：" + ex.Message, "E_UPDATE_DOWNLOAD");
        }
    }

    public UpdateStageResult StageInstall(string packagePath, UpdateManifest manifest)
    {
        try
        {
            if (!File.Exists(packagePath))
            {
                return new UpdateStageResult(false, "安装包不存在。", null, "E_UPDATE_STAGE");
            }

            var actual = ComputeSha256(packagePath);
            if (!actual.Equals(manifest.Sha256.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return new UpdateStageResult(false, "暂存前 SHA-256 校验失败。", null, "E_UPDATE_HASH");
            }

            var payloadRoot = Path.Combine(_stagingRoot, SafeSegment(manifest.Version), "payload");
            if (Directory.Exists(payloadRoot))
            {
                Directory.Delete(payloadRoot, recursive: true);
            }

            Directory.CreateDirectory(payloadRoot);
            var zipFull = Path.GetFullPath(packagePath);
            using (var archive = ZipFile.OpenRead(zipFull))
            {
                foreach (var entry in archive.Entries)
                {
                    var relative = entry.FullName.Replace('/', '\\');
                    if (relative.Contains("..", StringComparison.Ordinal) || Path.IsPathRooted(relative))
                    {
                        Directory.Delete(payloadRoot, recursive: true);
                        return new UpdateStageResult(false, "安装包包含不安全路径，已拒绝。", null, "E_UPDATE_ZIP");
                    }

                    var destination = Path.GetFullPath(Path.Combine(payloadRoot, relative));
                    var payloadPrefix = Path.GetFullPath(payloadRoot).TrimEnd('\\') + "\\";
                    if (!destination.StartsWith(payloadPrefix, StringComparison.OrdinalIgnoreCase))
                    {
                        Directory.Delete(payloadRoot, recursive: true);
                        return new UpdateStageResult(false, "安装包包含目录穿越条目，已拒绝。", null, "E_UPDATE_ZIP");
                    }

                    if (string.IsNullOrEmpty(entry.Name))
                    {
                        Directory.CreateDirectory(destination);
                    }
                    else
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                        entry.ExtractToFile(destination, overwrite: true);
                    }
                }
            }

            var hasApp = File.Exists(Path.Combine(payloadRoot, "App", "CleanSlate.exe"));
            var hasRootExe = File.Exists(Path.Combine(payloadRoot, "CleanSlate.exe"));
            if (!hasApp && !hasRootExe)
            {
                Directory.Delete(payloadRoot, recursive: true);
                return new UpdateStageResult(false, "安装包中未找到 CleanSlate.exe，已拒绝。", null, "E_UPDATE_LAYOUT");
            }

            var record = new PendingUpdateRecord(
                manifest.Version.Trim(),
                Path.GetFullPath(packagePath),
                payloadRoot,
                actual,
                hasApp,
                DateTime.UtcNow);
            Directory.CreateDirectory(_stagingRoot);
            File.WriteAllText(Path.Combine(_stagingRoot, "pending.json"), JsonSerializer.Serialize(record, Json), Encoding.UTF8);
            return new UpdateStageResult(true, $"更新 {record.Version} 已暂存并通过校验，等待用户确认安装。", payloadRoot);
        }
        catch (Exception ex)
        {
            return new UpdateStageResult(false, "暂存更新失败：" + ex.Message, null, "E_UPDATE_STAGE");
        }
    }

    public PendingUpdateRecord? LoadPending()
    {
        try
        {
            var path = Path.Combine(_stagingRoot, "pending.json");
            return File.Exists(path) ? JsonSerializer.Deserialize<PendingUpdateRecord>(File.ReadAllText(path), Json) : null;
        }
        catch
        {
            return null;
        }
    }

    public UpdateApplyResult ApplyStagedUpdate(string appRoot)
    {
        var pending = LoadPending();
        if (pending is null)
        {
            return new UpdateApplyResult(false, false, "没有已暂存的更新。", null, "E_UPDATE_NONE");
        }

        string targetRoot;
        var targetAppDir = string.Empty;
        var backupDir = string.Empty;
        var hadOriginal = false;
        try
        {
            targetRoot = Path.GetFullPath(appRoot);
            var payloadAppDir = pending.HasAppSubfolder ? Path.Combine(pending.PayloadRoot, "App") : pending.PayloadRoot;
            targetAppDir = pending.HasAppSubfolder ? Path.Combine(targetRoot, "App") : targetRoot;

            var stagingPrefix = _stagingRoot.TrimEnd('\\') + "\\";
            if (!Path.GetFullPath(pending.PayloadRoot).StartsWith(stagingPrefix, StringComparison.OrdinalIgnoreCase)
                || !Directory.Exists(payloadAppDir))
            {
                return new UpdateApplyResult(false, false, "暂存负载目录无效。", null, "E_UPDATE_STAGE");
            }

            backupDir = Path.Combine(_stagingRoot, "backups", DateTime.UtcNow.ToString("yyyyMMddHHmmssfff"));
            Directory.CreateDirectory(backupDir);
            hadOriginal = Directory.Exists(targetAppDir);
            if (hadOriginal)
            {
                CopyTree(targetAppDir, backupDir);
            }

            Directory.CreateDirectory(targetAppDir);
            try
            {
                ReplaceTree(payloadAppDir, targetAppDir);
                var record = new LastInstallRecord(pending.Version, targetAppDir, backupDir, targetRoot, DateTime.UtcNow);
                Directory.CreateDirectory(_stagingRoot);
                File.WriteAllText(Path.Combine(_stagingRoot, "last-install.json"), JsonSerializer.Serialize(record, Json), Encoding.UTF8);
                TryDelete(Path.Combine(_stagingRoot, "pending.json"));
                return new UpdateApplyResult(true, false, $"更新 {pending.Version} 已安装。原始版本备份保留在更新暂存目录。", backupDir);
            }
            catch (Exception ex)
            {
                // Failure rollback: restore the exact pre-update tree.
                try
                {
                    if (hadOriginal)
                    {
                        if (Directory.Exists(targetAppDir))
                        {
                            Directory.Delete(targetAppDir, recursive: true);
                        }

                        CopyTree(backupDir, targetAppDir);
                    }
                    else if (Directory.Exists(targetAppDir))
                    {
                        Directory.Delete(targetAppDir, recursive: true);
                    }

                    return new UpdateApplyResult(false, true, "安装失败，已回滚到更新前版本：" + ex.Message, backupDir, "E_UPDATE_APPLY");
                }
                catch (Exception rollbackEx)
                {
                    return new UpdateApplyResult(false, true, $"安装失败且自动回滚失败：{ex.Message}；备份位于 {backupDir}；回滚错误：{rollbackEx.Message}", backupDir, "E_UPDATE_ROLLBACK");
                }
            }
        }
        catch (Exception ex)
        {
            return new UpdateApplyResult(false, false, "准备安装失败：" + ex.Message, string.IsNullOrEmpty(backupDir) ? null : backupDir, "E_UPDATE_APPLY");
        }
    }

    public UpdateApplyResult RollbackLastInstall(string? appRoot = null)
    {
        try
        {
            var path = Path.Combine(_stagingRoot, "last-install.json");
            if (!File.Exists(path))
            {
                return new UpdateApplyResult(false, false, "没有可回滚的上次更新记录。", null, "E_UPDATE_NONE");
            }

            var record = JsonSerializer.Deserialize<LastInstallRecord>(File.ReadAllText(path), Json);
            if (record is null || !Directory.Exists(record.BackupDir))
            {
                return new UpdateApplyResult(false, false, "上次更新的原始备份不存在。", null, "E_UPDATE_BACKUP");
            }

            if (!string.IsNullOrWhiteSpace(appRoot)
                && !Path.GetFullPath(appRoot).Equals(Path.GetFullPath(record.AppRoot), StringComparison.OrdinalIgnoreCase))
            {
                return new UpdateApplyResult(false, false, "回滚目标与上次安装目录不一致，已拒绝。", null, "E_UPDATE_TARGET");
            }

            if (Directory.Exists(record.TargetAppDir))
            {
                Directory.Delete(record.TargetAppDir, recursive: true);
            }

            CopyTree(record.BackupDir, record.TargetAppDir);
            File.Move(path, Path.Combine(_stagingRoot, "last-rollback.json"), overwrite: true);
            return new UpdateApplyResult(true, true, $"已回滚到更新前版本（备份 {record.BackupDir}）。", record.BackupDir);
        }
        catch (Exception ex)
        {
            return new UpdateApplyResult(false, false, "回滚失败：" + ex.Message, null, "E_UPDATE_ROLLBACK");
        }
    }

    private string? ValidateManifestFields(UpdateManifest manifest, string? expectedVersion)
    {
        if (string.IsNullOrWhiteSpace(manifest.Version)
            || string.IsNullOrWhiteSpace(manifest.AssetName)
            || string.IsNullOrWhiteSpace(manifest.DownloadUrl)
            || string.IsNullOrWhiteSpace(manifest.Sha256))
        {
            return "更新清单缺少必填字段。";
        }

        if (!string.IsNullOrWhiteSpace(expectedVersion)
            && !NormalizeVersion(manifest.Version).Equals(NormalizeVersion(expectedVersion), StringComparison.OrdinalIgnoreCase))
        {
            return "更新清单版本与 Release 不一致。";
        }

        if (!System.Text.RegularExpressions.Regex.IsMatch(manifest.Sha256.Trim(), "^[0-9a-fA-F]{64}$"))
        {
            return "更新清单 SHA-256 格式无效。";
        }

        if (manifest.AssetName.IndexOfAny(['/', '\\']) >= 0 || manifest.AssetName.Contains("..", StringComparison.Ordinal))
        {
            return "更新清单文件名无效。";
        }

        return null;
    }

    private static string NormalizeVersion(string v) => v.Trim().TrimStart('v', 'V');

    private static string SafeSegment(string value)
    {
        var cleaned = value.Trim();
        foreach (var c in Path.GetInvalidFileNameChars())
        {
            cleaned = cleaned.Replace(c, '_');
        }

        cleaned = cleaned.Replace("..", "_", StringComparison.Ordinal).Trim('.');
        return string.IsNullOrWhiteSpace(cleaned) ? "update" : cleaned;
    }

    private static string ComputeSha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    private static void ReplaceTree(string source, string destination)
    {
        if (Directory.Exists(destination))
        {
            foreach (var dir in Directory.EnumerateDirectories(destination))
            {
                Directory.Delete(dir, recursive: true);
            }

            foreach (var file in Directory.EnumerateFiles(destination))
            {
                File.Delete(file);
            }
        }

        CopyTree(source, destination);
    }

    private static void CopyTree(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var dir in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
        {
            Directory.CreateDirectory(Path.Combine(destination, Path.GetRelativePath(source, dir)));
        }

        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(destination, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: true);
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // ignore cleanup failure
        }
    }
}