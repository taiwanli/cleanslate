using System.ComponentModel;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace CleanSlate.ElevatedHelper;

/// <summary>
/// Client that launches the elevated helper (when needed) and sends one-shot delete requests.
/// Falls back to same-process deletion when already elevated.
/// </summary>
public sealed class ElevatedCleanupClient
{
    private readonly string? _helperExePath;
    private readonly string _token;
    private readonly DateTime _tokenCreatedUtc = DateTime.UtcNow;

    public ElevatedCleanupClient(string? helperExePath = null, string? token = null)
    {
        _helperExePath = helperExePath;
        // Issue 008: high-entropy session token
        _token = token ?? Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
    }

    public async Task<HelperResponse> DeleteFileAsync(string path, CancellationToken ct = default) =>
        await SendAsync(new HelperRequest(HelperProtocol.ProtocolVersion, Guid.NewGuid().ToString("N"), "DeleteFile", path, null, null, _token), ct);

    public async Task<HelperResponse> DeleteFolderAsync(string path, CancellationToken ct = default) =>
        await SendAsync(new HelperRequest(HelperProtocol.ProtocolVersion, Guid.NewGuid().ToString("N"), "DeleteFolder", path, null, null, _token), ct);

    public async Task<HelperResponse> DeleteRegistryKeyAsync(string keyPath, CancellationToken ct = default) =>
        await SendAsync(new HelperRequest(HelperProtocol.ProtocolVersion, Guid.NewGuid().ToString("N"), "DeleteRegistryKey", null, keyPath, null, _token), ct);

    public async Task<HelperResponse> DeleteRegistryValueAsync(string keyPath, string valueName, CancellationToken ct = default) =>
        await SendAsync(new HelperRequest(HelperProtocol.ProtocolVersion, Guid.NewGuid().ToString("N"), "DeleteRegistryValue", null, keyPath, valueName, _token), ct);

    private async Task<HelperResponse> SendAsync(HelperRequest request, CancellationToken ct)
    {
        // Prefer in-process when elevated
        if (IsCurrentProcessElevated())
        {
            return ExecuteLocal(request);
        }

        if (string.IsNullOrWhiteSpace(_helperExePath) || !File.Exists(_helperExePath))
        {
            return new HelperResponse(false, request.RequestId, "E_HELPER_MISSING", "Elevated helper executable not found.", _helperExePath);
        }

        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = _helperExePath,
                Arguments = "--token " + QuoteArgument(_token),
                UseShellExecute = true,
                Verb = "runas",
                CreateNoWindow = true,
            };
            using var process = System.Diagnostics.Process.Start(psi);
            if (process is null)
            {
                return new HelperResponse(false, request.RequestId, "E_HELPER_START", "Failed to start elevated helper.", null);
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(45));

            await using var client = new NamedPipeClientStream(".", HelperProtocol.GetPipeName(_token), PipeDirection.InOut, PipeOptions.Asynchronous);
            await client.ConnectAsync(TimeSpan.FromSeconds(15), timeoutCts.Token);

            var json = JsonSerializer.Serialize(request, HelperProtocol.Json) + "\n";
            var bytes = Encoding.UTF8.GetBytes(json);
            await client.WriteAsync(bytes, timeoutCts.Token);
            await client.FlushAsync(timeoutCts.Token);

            using var reader = new StreamReader(client, Encoding.UTF8, leaveOpen: true);
            var line = await reader.ReadLineAsync(timeoutCts.Token);
            if (string.IsNullOrWhiteSpace(line))
            {
                return new HelperResponse(false, request.RequestId, "E_EMPTY_RESPONSE", "Helper returned empty response.", null);
            }

            var response = JsonSerializer.Deserialize<HelperResponse>(line, HelperProtocol.Json);
            if (response is null)
            {
                return new HelperResponse(false, request.RequestId, "E_PARSE", "Invalid helper response.", line);
            }

            if (!string.Equals(response.RequestId, request.RequestId, StringComparison.Ordinal))
            {
                return new HelperResponse(false, request.RequestId, "E_RESPONSE_MISMATCH", "Helper response id mismatch.", response.RequestId);
            }

            return response;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return new HelperResponse(false, request.RequestId, "E_UAC_CANCELLED", "Elevation was cancelled.", ex.Message);
        }
        catch (Win32Exception ex)
        {
            return new HelperResponse(false, request.RequestId, "E_HELPER_START", ex.Message, ex.NativeErrorCode.ToString());
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new HelperResponse(false, request.RequestId, "E_HELPER_TIMEOUT", "Elevated helper did not respond in time.", null);
        }
        catch (TimeoutException)
        {
            return new HelperResponse(false, request.RequestId, "E_HELPER_TIMEOUT", "Elevated helper did not respond in time.", null);
        }
        catch (Exception ex)
        {
            return new HelperResponse(false, request.RequestId, "E_HELPER_FAIL", ex.Message, ex.GetType().Name);
        }
    }

    private static HelperResponse ExecuteLocal(HelperRequest request) => ElevatedHelperProgram.ExecuteCore(request);

    private static string QuoteArgument(string value)
    {
        if (value.Length == 0)
        {
            return "\"\"";
        }

        if (!value.Any(c => char.IsWhiteSpace(c) || c == '"'))
        {
            return value;
        }

        var sb = new StringBuilder("\"");
        for (var i = 0; i < value.Length; i++)
        {
            var backslashes = 0;
            while (i < value.Length && value[i] == '\\')
            {
                backslashes++;
                i++;
            }

            if (i == value.Length)
            {
                sb.Append('\\', backslashes * 2);
                break;
            }

            if (value[i] == '"')
            {
                sb.Append('\\', backslashes * 2 + 1);
                sb.Append('"');
            }
            else
            {
                sb.Append('\\', backslashes);
                sb.Append(value[i]);
            }
        }

        sb.Append('"');
        return sb.ToString();
    }

    private static bool IsCurrentProcessElevated()
    {
        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        var principal = new System.Security.Principal.WindowsPrincipal(identity);
        return principal.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
    }
}