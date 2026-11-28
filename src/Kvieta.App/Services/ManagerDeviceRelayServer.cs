using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;

namespace Kvieta.App.Services;

internal interface IManagerDeviceEndpointServer : IAsyncDisposable
{
    Uri GetBrowserUri(string routeToken);
    void Stop();
}

internal sealed class ManagerDeviceRelayServer : IManagerDeviceEndpointServer
{
    private static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(6)
    };
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    private readonly string _route;
    private readonly Uri _origin;
    private readonly string _room;
    private readonly string _writeToken;
    private readonly byte[] _key;
    private readonly Uri _browserUri;
    private readonly string _deviceScope;
    private readonly DateTimeOffset _expiresAt;
    private readonly Func<LocalNetworkHttpRequest, CancellationToken, Task<LocalNetworkHttpResponse>> _handler;
    private readonly Dictionary<string, CompletedRequest> _completed = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _serve;

    private ManagerDeviceRelayServer(Uri origin, string route, string room, string writeToken, string readToken, byte[] key, string deviceScope,
        DateTimeOffset expiresAt, Func<LocalNetworkHttpRequest, CancellationToken, Task<LocalNetworkHttpResponse>> handler)
    {
        _route = route;
        _origin = origin;
        _room = room;
        _writeToken = writeToken;
        _key = key;
        _deviceScope = deviceScope;
        _expiresAt = expiresAt;
        _handler = handler;
        _browserUri = new UriBuilder(origin)
        {
            Path = "/manager",
            Fragment = $"room={room}&token={readToken}&key={Convert.ToHexStringLower(key)}"
        }.Uri;
        _serve = Task.Run(ServeAsync);
    }

    internal static async Task<ManagerDeviceRelayServer> StartAsync(string route, DateTimeOffset expiresAt,
        Func<LocalNetworkHttpRequest, CancellationToken, Task<LocalNetworkHttpResponse>> handler, Uri? loopbackTestOrigin = null)
    {
        if (loopbackTestOrigin is not null && (!loopbackTestOrigin.IsLoopback || loopbackTestOrigin.Scheme != Uri.UriSchemeHttp))
            throw new ArgumentException("Test relays must use loopback HTTP.", nameof(loopbackTestOrigin));

        Uri origin = loopbackTestOrigin ?? new Uri(RelayCredentials.Origin);
        string deviceScope = GetDeviceScope();
        string writeToken = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        string readToken = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        string room = RelayCredentials.HashToken(writeToken);
        using HttpRequestMessage request = CreateRequest(origin, HttpMethod.Put, room, writeToken);
        request.Content = JsonContent.Create(new
        {
            readerHash = RelayCredentials.HashToken(readToken),
            expiresAt = expiresAt.ToUnixTimeMilliseconds()
        });
        using HttpResponseMessage result = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        result.EnsureSuccessStatusCode();
        return new ManagerDeviceRelayServer(origin, route, room, writeToken, readToken,
            RandomNumberGenerator.GetBytes(32), deviceScope, expiresAt, handler);
    }

    public Uri GetBrowserUri(string routeToken) => _browserUri;

    public void Stop() => _stop.Cancel();

    private async Task ServeAsync()
    {
        while (!_stop.IsCancellationRequested && DateTimeOffset.UtcNow < _expiresAt)
        {
            try
            {
                using HttpRequestMessage poll = CreateRequest(_origin, HttpMethod.Get, _room, _writeToken, "/requests");
                using HttpResponseMessage response = await Http.SendAsync(poll, HttpCompletionOption.ResponseHeadersRead, _stop.Token);
                if (response.StatusCode == HttpStatusCode.Gone) return;
                if (response.StatusCode == HttpStatusCode.OK)
                {
                    RelayMessage? message = await response.Content.ReadFromJsonAsync<RelayMessage>(WebJson, _stop.Token);
                    if (message is not null && message.Id is { Length: 32 } && message.Id.All(Uri.IsHexDigit))
                    {
                        if (!_completed.TryGetValue(message.Id, out CompletedRequest? completed))
                        {
                            if (_completed.Count >= 20) return;
                            completed = await HandleAsync(message);
                            _completed.Add(message.Id, completed);
                        }

                        using HttpRequestMessage upload = CreateRequest(_origin, HttpMethod.Put, _room, _writeToken, "/response/" + message.Id);
                        upload.Content = JsonContent.Create(new { box = completed.Box });
                        // The owner can close the desktop dialog during a successful handler callback.
                        using HttpResponseMessage result = await Http.SendAsync(upload, HttpCompletionOption.ResponseHeadersRead);
                        if (result.IsSuccessStatusCode && completed.StopAfterResponse) return;
                    }
                }
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { return; }
            catch (Exception exception) when (exception is HttpRequestException or JsonException or OperationCanceledException) { }

            try { await Task.Delay(800, _stop.Token); }
            catch (OperationCanceledException) { return; }
        }
    }

    private async Task<CompletedRequest> HandleAsync(RelayMessage message)
    {
        LocalNetworkHttpResponse response;
        try
        {
            RelayRequest? request = Decode(message);
            response = request is { Method: "GET" or "POST", Body.Length: <= 12000 }
                ? await _handler(new LocalNetworkHttpRequest(request.Method, $"/{_route}/api", request.Body), CancellationToken.None)
                : new(HttpStatusCode.BadRequest);
        }
        catch (Exception exception) when (exception is CryptographicException or FormatException or JsonException)
        {
            response = new(HttpStatusCode.BadRequest);
        }
        catch (Exception)
        {
            response = new(HttpStatusCode.InternalServerError);
        }

        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(new
        {
            status = (int)response.Status,
            payload = response.Payload,
            deviceScope = _deviceScope
        });
        try
        {
            byte[] packed = new byte[12 + payload.Length + 16];
            RandomNumberGenerator.Fill(packed.AsSpan(0, 12));
            using AesGcm aes = new(_key, 16);
            aes.Encrypt(packed.AsSpan(0, 12), payload, packed.AsSpan(12, payload.Length), packed.AsSpan(12 + payload.Length),
                AuthenticationData(message.Id, "response"));
            return new CompletedRequest(Convert.ToBase64String(packed), response.StopAfterResponse);
        }
        finally { CryptographicOperations.ZeroMemory(payload); }
    }

    private RelayRequest? Decode(RelayMessage message)
    {
        if (message.Box is not { Length: >= 40 and <= 16384 }) return null;
        byte[] packed = Convert.FromBase64String(message.Box);
        if (packed.Length < 28) return null;
        byte[] plain = new byte[packed.Length - 28];
        try
        {
            using AesGcm aes = new(_key, 16);
            aes.Decrypt(packed.AsSpan(0, 12), packed.AsSpan(12, plain.Length), packed.AsSpan(12 + plain.Length), plain,
                AuthenticationData(message.Id, "request"));
            return JsonSerializer.Deserialize<RelayRequest>(plain, WebJson);
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    private byte[] AuthenticationData(string id, string direction) =>
        Encoding.UTF8.GetBytes($"kvieta-manager-relay-v1\n{_room}\n{id}\n{direction}");

    private static string GetDeviceScope()
    {
        using RegistryKey? machine = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography");
        string machineId = machine?.GetValue("MachineGuid") as string
            ?? throw new InvalidOperationException("The Windows machine ID is unavailable.");
        using WindowsIdentity user = WindowsIdentity.GetCurrent();
        return RelayCredentials.HashToken($"kvieta-manager-device-scope-v1\n{machineId}\n{user.User}");
    }

    private static HttpRequestMessage CreateRequest(Uri origin, HttpMethod method, string room, string token, string suffix = "")
    {
        HttpRequestMessage request = new(method, new Uri(origin, $"/v1/manager/{room}{suffix}"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return request;
    }

    public async ValueTask DisposeAsync()
    {
        Stop();
        try { await _serve; }
        finally
        {
            CryptographicOperations.ZeroMemory(_key);
            _stop.Dispose();
        }
    }

    private sealed record RelayMessage(string Id, string Box);
    private sealed record RelayRequest(string Method, string Body);
    private sealed record CompletedRequest(string Box, bool StopAfterResponse);
}
