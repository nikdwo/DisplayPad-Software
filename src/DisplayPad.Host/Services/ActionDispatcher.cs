using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using DisplayPad.Shared.Dto;
using DisplayPad.Shared.Models;

namespace DisplayPad.Host.Services;

public interface IRemoteAgentClient
{
    void Configure(string host, int port, string token, string certificateFingerprint);
    Task<ExecuteResponse> ExecuteAsync(KeyAction action, CancellationToken cancellationToken = default);
    Task<PingResponse?> PingAsync(CancellationToken cancellationToken = default);
}

public sealed class ActionDispatcher : IRemoteAgentClient, IDisposable
{
    private sealed record Connection(HttpClient Http, Uri Address, string Token)
    {
        public HttpRequestMessage Request(HttpMethod method, string path)
        {
            var request = new HttpRequestMessage(method, new Uri(Address, path));
            request.Headers.Add("X-Auth-Token", Token);
            return request;
        }
    }

    private readonly Func<string, HttpClient> _createClient;
    private Connection? _connection;
    private (string Host, int Port, string Token, string Fingerprint) _configuration;
    private OperationErrorCode _configurationError = OperationErrorCode.RemoteMissingFingerprint;

    public ActionDispatcher() : this(CreatePinnedClient) { }

    internal ActionDispatcher(Func<string, HttpClient> createClient) => _createClient = createClient;

    public void Configure(string host, int port, string token, string certificateFingerprint)
    {
        var fingerprint = NormalizeFingerprint(certificateFingerprint);
        var key = (host, port, token, fingerprint);
        if (key == _configuration) return;
        Connection? next = null;
        if (!TryGetAddress(host, port, out var address))
            _configurationError = OperationErrorCode.RemoteInvalidAddress;
        else if (fingerprint.Length != 64)
            _configurationError = OperationErrorCode.RemoteMissingFingerprint;
        else
            next = new Connection(_createClient(fingerprint), address, token);

        _configuration = key;
        Interlocked.Exchange(ref _connection, next)?.Http.Dispose();
    }

    internal static bool TryGetAddress(string? host, int port,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out Uri? address)
    {
        address = null;
        if (port is < 1 or > 65535 || string.IsNullOrWhiteSpace(host)) return false;
        var name = host.Trim();
        if (name.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) name = name[8..];
        if (name.IndexOfAny(['/', '\\', '?', '#', '@']) >= 0 || name.Any(char.IsWhiteSpace)) return false;

        // The agent displays NAME:PORT. Accept it only if both port fields agree.
        int separator = name.LastIndexOf(':');
        if (Uri.CheckHostName(name) == UriHostNameType.IPv6)
            name = $"[{name.Trim('[', ']')}]";
        else if (separator >= 0)
        {
            if (!int.TryParse(name.AsSpan(separator + 1), System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out int pastedPort) || pastedPort != port)
                return false;
            name = name[..separator];
        }
        return Uri.CheckHostName(name) != UriHostNameType.Unknown &&
               Uri.TryCreate($"https://{name}:{port}/", UriKind.Absolute, out address);
    }

    private static HttpClient CreatePinnedClient(string fingerprint)
    {
        var handler = new HttpClientHandler
        {
            UseProxy = false,
            ServerCertificateCustomValidationCallback = (_, certificate, _, _) =>
            {
                if (certificate is null) return false;
                var actual = SHA256.HashData(certificate.GetRawCertData());
                return CryptographicOperations.FixedTimeEquals(actual, Convert.FromHexString(fingerprint));
            }
        };
        return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5) };
    }

    public async Task<ExecuteResponse> ExecuteAsync(KeyAction action, CancellationToken cancellationToken = default)
    {
        var connection = Volatile.Read(ref _connection);
        if (connection is null)
            return new ExecuteResponse { ErrorCode = _configurationError };
        try
        {
            if (action.Type == KeyActionType.LaunchProgram)
            {
                using var capabilityRequest = connection.Request(HttpMethod.Get, "/ping");
                using var capabilityResponse = await connection.Http.SendAsync(capabilityRequest, cancellationToken);
                if (!capabilityResponse.IsSuccessStatusCode)
                    return new ExecuteResponse
                    {
                        ErrorCode = OperationErrorCode.RemoteHttpError,
                        ErrorParameters = [((int)capabilityResponse.StatusCode).ToString()]
                    };
                var capabilities = await capabilityResponse.Content.ReadFromJsonAsync<PingResponse>(cancellationToken);
                if (capabilities is null)
                    return new ExecuteResponse { ErrorCode = OperationErrorCode.RemoteNetworkError };
                if (!capabilities.SupportsProgramLaunch)
                    return new ExecuteResponse { ErrorCode = OperationErrorCode.AgentProgramUpdateRequired };
            }
            if (connection != Volatile.Read(ref _connection))
                return new ExecuteResponse { ErrorCode = OperationErrorCode.RemoteConnectionChanged };
            using var request = connection.Request(HttpMethod.Post, "/execute");
            request.Content = JsonContent.Create(new { Action = RemoteFields(action) });
            using var response = await connection.Http.SendAsync(request, cancellationToken);
            var result = await response.Content.ReadFromJsonAsync<ExecuteResponse>(cancellationToken: cancellationToken);
            return result ?? new ExecuteResponse
            {
                Success = false,
                ErrorCode = OperationErrorCode.RemoteHttpError,
                ErrorParameters = new[] { ((int)response.StatusCode).ToString() }
            };
        }
        catch (Exception ex) when (IsRequestError(ex))
        {
            if (connection != Volatile.Read(ref _connection))
                return new ExecuteResponse { ErrorCode = OperationErrorCode.RemoteConnectionChanged };
            return new ExecuteResponse
            {
                Success = false,
                ErrorCode = OperationErrorCode.RemoteNetworkError,
                Error = ex.Message
            };
        }
    }

    public async Task<PingResponse?> PingAsync(CancellationToken cancellationToken = default)
    {
        var connection = Volatile.Read(ref _connection);
        if (connection is null) return null;
        try
        {
            using var request = connection.Request(HttpMethod.Get, "/ping");
            using var response = await connection.Http.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode) return null;
            var ping = await response.Content.ReadFromJsonAsync<PingResponse>(cancellationToken: cancellationToken);
            return connection == Volatile.Read(ref _connection) ? ping : null;
        }
        catch (Exception ex) when (IsRequestError(ex))
        {
            return null;
        }
    }

    // Keep the existing ExecuteRequest wire format, including the enum converter.
    // Callers may also supply legacy actions with unrelated or sensitive fields.
    private static object RemoteFields(KeyAction action) => action.Type switch
    {
        KeyActionType.Hotkey => new { action.Type, action.Hotkey },
        KeyActionType.Command => new { action.Type, action.CommandLine, action.WorkingDirectory },
        KeyActionType.LaunchProgram when action.ProgramPath?.Trim().EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) == true
            => new { action.Type, action.ProgramPath },
        KeyActionType.LaunchProgram => new { action.Type, action.ProgramPath, action.ProgramArguments, action.WorkingDirectory },
        _ => new { action.Type }
    };

    private static bool IsRequestError(Exception ex) =>
        ex is HttpRequestException or OperationCanceledException or ObjectDisposedException or JsonException or FormatException;

    private static string NormalizeFingerprint(string? value) =>
        new((value ?? "").Where(char.IsAsciiHexDigit).Select(char.ToUpperInvariant).ToArray());

    public void Dispose() => Interlocked.Exchange(ref _connection, null)?.Http.Dispose();
}
