using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CleanSlate.Core;
using CleanSlate.Safety;

namespace CleanSlate.ElevatedHelper;

public static class HelperProtocol
{
    public const string PipeName = "CleanSlate.Elevated";
    public const int ProtocolVersion = 1;

    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false,
    };

    /// <summary>Per-session pipe name derived from the token so concurrent helpers do not collide.</summary>
    public static string GetPipeName(string? token)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return PipeName;
        }

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(token));
        return PipeName + "." + Convert.ToHexString(hash, 0, 8);
    }
}

public sealed record HelperRequest(
    int Version,
    string RequestId,
    string Action, // DeleteFile | DeleteFolder | DeleteRegistryKey | DeleteRegistryValue | Ping
    string? Path,
    string? KeyPath,
    string? ValueName,
    string Token);

public sealed record HelperResponse(
    bool Ok,
    string RequestId,
    string? Code,
    string? Message,
    string? Detail);

/// <summary>
/// Runs elevated. Accepts one-shot JSON requests over a named pipe and performs deletions.
/// </summary>
public static class ElevatedHelperProgram
{
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan IoTimeout = TimeSpan.FromSeconds(15);

    public static int Main(string[] args)
    {
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (args[i] == "--token")
            {
                Environment.SetEnvironmentVariable("CLEANSLATE_HELPER_TOKEN", args[i + 1]);
            }
        }

        return Run(args);
    }

    public static int Run(string[] args)
    {
        var expectedToken = Environment.GetEnvironmentVariable("CLEANSLATE_HELPER_TOKEN");

        // Issue 008: ACL the pipe so only the current user can connect.
        var pipeSecurity = new PipeSecurity();
        var current = WindowsIdentity.GetCurrent().User;
        if (current is not null)
        {
            pipeSecurity.AddAccessRule(new PipeAccessRule(current, PipeAccessRights.ReadWrite | PipeAccessRights.CreateNewInstance, AccessControlType.Allow));
        }

        pipeSecurity.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl,
            AccessControlType.Deny));

        var pipeName = HelperProtocol.GetPipeName(expectedToken);
        using var server = NamedPipeServerStreamAcl.Create(
            pipeName,
            PipeDirection.InOut,
            1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous,
            0,
            0,
            pipeSecurity);

        try
        {
            using var connectCts = new CancellationTokenSource(ConnectTimeout);
            server.WaitForConnectionAsync(connectCts.Token).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException)
        {
            return 1;
        }

        using var reader = new StreamReader(server, Encoding.UTF8, leaveOpen: true);
        using var writer = new StreamWriter(server, Encoding.UTF8, leaveOpen: true) { AutoFlush = true };

        string? line;
        try
        {
            using var readCts = new CancellationTokenSource(IoTimeout);
            line = reader.ReadLineAsync(readCts.Token).AsTask().GetAwaiter().GetResult();
        }
        catch (OperationCanceledException)
        {
            return 1;
        }

        if (string.IsNullOrWhiteSpace(line))
        {
            writer.WriteLine(JsonSerializer.Serialize(new HelperResponse(false, "?", "E_EMPTY", "No request", null), HelperProtocol.Json));
            return 1;
        }

        HelperRequest? request;
        try
        {
            request = JsonSerializer.Deserialize<HelperRequest>(line, HelperProtocol.Json);
        }
        catch (Exception ex)
        {
            writer.WriteLine(JsonSerializer.Serialize(new HelperResponse(false, "?", "E_PARSE", ex.Message, null), HelperProtocol.Json));
            return 1;
        }

        if (request is null)
        {
            writer.WriteLine(JsonSerializer.Serialize(new HelperResponse(false, "?", "E_PARSE", "null request", null), HelperProtocol.Json));
            return 1;
        }

        var response = Execute(request, expectedToken);
        writer.WriteLine(JsonSerializer.Serialize(response, HelperProtocol.Json));
        return response.Ok ? 0 : 2;
    }

    public static HelperResponse Execute(HelperRequest request, string? expectedToken)
    {
        if (!IsElevated())
        {
            return new HelperResponse(false, request.RequestId, "E_NOT_ELEVATED", "Helper is not running as administrator.", null);
        }

        if (request.Version != HelperProtocol.ProtocolVersion)
        {
            return new HelperResponse(false, request.RequestId, "E_VERSION", "Unsupported protocol version.", null);
        }

        // Issue 008: fail closed. Both the issued token and the presented token must be present and equal.
        if (!TokenUtil.IsTokenValid(request.Token, expectedToken))
        {
            return new HelperResponse(false, request.RequestId, "E_TOKEN_INVALID", "Missing or invalid token.", null);
        }

        return ExecuteCore(request);
    }

    /// <summary>Action dispatcher shared by the elevated pipe server and the in-process elevated client.</summary>
    public static HelperResponse ExecuteCore(HelperRequest request)
    {
        try
        {
            return request.Action switch
            {
                "Ping" => new HelperResponse(true, request.RequestId, null, "pong", null),
                "DeleteFile" => DeleteFile(request),
                "DeleteFolder" => DeleteFolder(request),
                "DeleteRegistryKey" => DeleteRegistryKey(request),
                "DeleteRegistryValue" => DeleteRegistryValue(request),
                _ => new HelperResponse(false, request.RequestId, "E_ACTION", $"Unknown action {request.Action}", null),
            };
        }
        catch (Exception ex)
        {
            return new HelperResponse(false, request.RequestId, "E_FAIL", ex.Message, ex.GetType().Name);
        }
    }

    private static HelperResponse DeleteFile(HelperRequest request)
    {
        var path = request.Path;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return new HelperResponse(false, request.RequestId, "E_NOT_FOUND", "File not found.", path);
        }

        if (!SafetyGate.CanDeletePath(path))
        {
            return new HelperResponse(false, request.RequestId, "E_PATH_PROTECTED", "Path is protected.", path);
        }

        File.Delete(path);
        return new HelperResponse(true, request.RequestId, null, "File deleted.", path);
    }

    private static HelperResponse DeleteFolder(HelperRequest request)
    {
        var path = request.Path;
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
        {
            return new HelperResponse(false, request.RequestId, "E_NOT_FOUND", "Folder not found.", path);
        }

        if (!SafetyGate.CanDeletePath(path))
        {
            return new HelperResponse(false, request.RequestId, "E_PATH_PROTECTED", "Path is protected.", path);
        }

        try
        {
            if (new DirectoryInfo(path).Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                return new HelperResponse(false, request.RequestId, "E_PATH_PROTECTED", "Refusing to delete a reparse point.", path);
            }
        }
        catch (Exception ex)
        {
            return new HelperResponse(false, request.RequestId, "E_FAIL", ex.Message, ex.GetType().Name);
        }

        Directory.Delete(path, recursive: true);
        return new HelperResponse(true, request.RequestId, null, "Folder deleted.", path);
    }

    private static HelperResponse DeleteRegistryKey(HelperRequest request)
    {
        var keyPath = request.KeyPath;
        if (string.IsNullOrWhiteSpace(keyPath))
        {
            return new HelperResponse(false, request.RequestId, "E_KEY", "Missing key path.", null);
        }

        if (!SafetyGate.CanDeleteRegistry(keyPath))
        {
            return new HelperResponse(false, request.RequestId, "E_KEY_PROTECTED", "Registry key is protected.", keyPath);
        }

        var normalized = RegistryPathGuard.Normalize(keyPath);
        if (!RegistryPathGuard.TrySplitHive(normalized, out var hive, out var subKey))
        {
            return new HelperResponse(false, request.RequestId, "E_KEY", "Invalid key path.", keyPath);
        }

        var root = ResolveHive(hive);
        if (root is null)
        {
            return new HelperResponse(false, request.RequestId, "E_HIVE", "Unsupported registry hive.", keyPath);
        }

        using (var existing = root.OpenSubKey(subKey))
        {
            if (existing is null)
            {
                return new HelperResponse(false, request.RequestId, "E_NOT_FOUND", "Key not found.", keyPath);
            }
        }

        root.DeleteSubKeyTree(subKey, throwOnMissingSubKey: false);
        return new HelperResponse(true, request.RequestId, null, "Key deleted.", keyPath);
    }

    private static HelperResponse DeleteRegistryValue(HelperRequest request)
    {
        var keyPath = request.KeyPath;
        if (string.IsNullOrWhiteSpace(keyPath) || string.IsNullOrWhiteSpace(request.ValueName))
        {
            return new HelperResponse(false, request.RequestId, "E_KEY", "Missing key path or value name.", null);
        }

        if (!SafetyGate.CanDeleteRegistry(keyPath))
        {
            return new HelperResponse(false, request.RequestId, "E_KEY_PROTECTED", "Registry key is protected.", keyPath);
        }

        var normalized = RegistryPathGuard.Normalize(keyPath);
        if (!RegistryPathGuard.TrySplitHive(normalized, out var hive, out var subKey))
        {
            return new HelperResponse(false, request.RequestId, "E_KEY", "Invalid key path.", keyPath);
        }

        var root = ResolveHive(hive);
        if (root is null)
        {
            return new HelperResponse(false, request.RequestId, "E_HIVE", "Unsupported registry hive.", keyPath);
        }

        using var key = root.OpenSubKey(subKey, writable: true);
        if (key is null)
        {
            return new HelperResponse(false, request.RequestId, "E_NOT_FOUND", "Key not found.", keyPath);
        }

        try
        {
            key.DeleteValue(request.ValueName, throwOnMissingValue: true);
        }
        catch (ArgumentException)
        {
            return new HelperResponse(false, request.RequestId, "E_NOT_FOUND", "Value not found.", $"{keyPath}\\{request.ValueName}");
        }

        return new HelperResponse(true, request.RequestId, null, "Value deleted.", $"{keyPath}\\{request.ValueName}");
    }

    private static Microsoft.Win32.RegistryKey? ResolveHive(string hive) => hive switch
    {
        "HKLM" => Microsoft.Win32.Registry.LocalMachine,
        "HKCU" => Microsoft.Win32.Registry.CurrentUser,
        _ => null,
    };

    private static bool IsElevated()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var principal = new WindowsPrincipal(identity);
        return principal.IsInRole(WindowsBuiltInRole.Administrator);
    }
}

/// <summary>Hard safety rails for elevated deletion.</summary>
public static class SafetyGate
{
    private static readonly PathSafetyPolicy Policy = new();

    public static bool CanDeletePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        try
        {
            var trimmed = path.Trim();
            if (trimmed.StartsWith(@"\\", StringComparison.Ordinal) || trimmed.StartsWith("//", StringComparison.Ordinal))
            {
                return false; // no UNC / device paths in elevated helper
            }

            if (!Path.IsPathFullyQualified(trimmed))
            {
                return false;
            }

            var full = Path.GetFullPath(trimmed);
            if (full.StartsWith(@"\\?\", StringComparison.Ordinal))
            {
                full = full[4..];
            }

            if (full.StartsWith(@"C:\ProgramData\Microsoft\", StringComparison.OrdinalIgnoreCase)
                || full.Equals(@"C:\ProgramData\Microsoft", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            return Policy.IsDeletionAllowed(full);
        }
        catch
        {
            return false;
        }
    }

    public static bool CanDeleteRegistry(string? keyPath)
    {
        if (string.IsNullOrWhiteSpace(keyPath))
        {
            return false;
        }

        return !RegistryPathGuard.IsProtected(keyPath);
    }
}

public static class TokenUtil
{
    /// <summary>Fail-closed shared-secret comparison.</summary>
    public static bool IsTokenValid(string? provided, string? expected)
    {
        if (string.IsNullOrWhiteSpace(provided) || string.IsNullOrWhiteSpace(expected))
        {
            return false;
        }

        var a = Encoding.UTF8.GetBytes(provided);
        var b = Encoding.UTF8.GetBytes(expected);
        return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
    }

    public static bool CryptographicEquals(string a, string b)
    {
        var ba = Encoding.UTF8.GetBytes(a);
        var bb = Encoding.UTF8.GetBytes(b);
        return ba.Length == bb.Length && CryptographicOperations.FixedTimeEquals(ba, bb);
    }
}