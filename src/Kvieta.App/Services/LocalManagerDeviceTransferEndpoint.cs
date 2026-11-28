using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Kvieta.Core.Models;
using Kvieta.Core.Services;

namespace Kvieta.App.Services;

public sealed class LocalManagerDeviceTransferEndpoint : IAsyncDisposable
{
    private sealed record CurrentDeviceApproval(string CurrentDeviceSignatureBase64);

    private readonly IManagerDeviceEndpointServer _server;
    private readonly ManagerDeviceEnrollment _current;
    private readonly Func<ManagerDeviceTransferRequest, Task<bool>> _transfer;
    private readonly string _routeToken;
    private readonly CancellationTokenSource _expirationCancellation = new();
    private readonly Task _expirationTask;
    private ManagerDeviceTransferRequest? _pending;
    private ManagerDeviceTransferRequest? _confirmed;
    private int _requestConsumed;

    private LocalManagerDeviceTransferEndpoint(
        IManagerDeviceEndpointServer server,
        ManagerDeviceEnrollment current,
        Func<ManagerDeviceTransferRequest, Task<bool>> transfer,
        string routeToken,
        DateTimeOffset expiresAtUtc)
    {
        _server = server;
        _current = current;
        _transfer = transfer;
        _routeToken = routeToken;
        ExpiresAtUtc = expiresAtUtc;
        TransferUri = server.GetBrowserUri(routeToken);
        _expirationTask = StopWhenExpiredAsync(_expirationCancellation.Token);
    }

    public Uri TransferUri { get; }
    public DateTimeOffset ExpiresAtUtc { get; }
    public event Action<string, string>? ProposalReceived;

    public void ConfirmProposal()
    {
        if (DateTimeOffset.UtcNow < ExpiresAtUtc)
            Volatile.Write(ref _confirmed, Volatile.Read(ref _pending));
    }

    public static Task<LocalManagerDeviceTransferEndpoint> StartAsync(
        ManagerDeviceEnrollment current,
        Func<ManagerDeviceTransferRequest, Task<bool>> transfer,
        DateTimeOffset now) => CreateAsync(current, transfer, now, loopback: false);

    internal static LocalManagerDeviceTransferEndpoint StartForLoopbackTest(
        ManagerDeviceEnrollment current, Func<ManagerDeviceTransferRequest, Task<bool>> transfer, DateTimeOffset now) =>
        CreateAsync(current, transfer, now, loopback: true).GetAwaiter().GetResult();

    private static async Task<LocalManagerDeviceTransferEndpoint> CreateAsync(
        ManagerDeviceEnrollment current, Func<ManagerDeviceTransferRequest, Task<bool>> transfer, DateTimeOffset now, bool loopback)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(transfer);
        if (!current.IsActive) throw new InvalidOperationException("The manager device is not active.");
        string routeToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        DateTimeOffset expiresAt = now.ToUniversalTime().AddMinutes(5);
        LocalManagerDeviceTransferEndpoint? endpoint = null;
        Task<LocalNetworkHttpResponse> Handle(LocalNetworkHttpRequest request, CancellationToken cancellation) =>
            endpoint!.HandleRequestAsync(request, cancellation);
        IManagerDeviceEndpointServer server = loopback
            ? LocalNetworkHttpServer.Start(Handle)
            : await ManagerDeviceRelayServer.StartAsync(routeToken, expiresAt, Handle);
        endpoint = new LocalManagerDeviceTransferEndpoint(server, current, transfer, routeToken, expiresAt);
        return endpoint;
    }

    private async Task<LocalNetworkHttpResponse> HandleRequestAsync(
        LocalNetworkHttpRequest request,
        CancellationToken cancellationToken)
    {
        string sitePath = $"/{_routeToken}/";
        string apiPath = $"/{_routeToken}/api";
        if (string.Equals(request.Path, sitePath, StringComparison.Ordinal))
        {
            if (!string.Equals(request.Method, "GET", StringComparison.OrdinalIgnoreCase))
                return new LocalNetworkHttpResponse(HttpStatusCode.MethodNotAllowed);
            return new LocalNetworkHttpResponse(
                HttpStatusCode.OK,
                TextPayload: LocalCompanionSiteContent.CreateHtml(new Uri(TransferUri, "api").AbsoluteUri),
                ContentType: "text/html; charset=utf-8");
        }

        if (!string.Equals(request.Path, apiPath, StringComparison.Ordinal))
            return new LocalNetworkHttpResponse(HttpStatusCode.NotFound);
        if (string.Equals(request.Method, "GET", StringComparison.OrdinalIgnoreCase))
        {
            ManagerDeviceTransferRequest? pending = Volatile.Read(ref _pending);
            return new LocalNetworkHttpResponse(HttpStatusCode.OK, pending is null
                ? new
                {
                    service = "kvieta-transfer-new",
                    currentDeviceId = _current.DeviceId,
                    expiresAtUtc = ExpiresAtUtc
                }
                : (object)new
                {
                    service = "kvieta-transfer-current",
                    request = pending,
                    expiresAtUtc = ExpiresAtUtc,
                    confirmedOnComputer = ReferenceEquals(Volatile.Read(ref _confirmed), pending)
                });
        }

        if (!string.Equals(request.Method, "POST", StringComparison.OrdinalIgnoreCase))
            return new LocalNetworkHttpResponse(HttpStatusCode.MethodNotAllowed);

        ManagerDeviceTransferRequest? existing = Volatile.Read(ref _pending);
        if (existing is null)
        {
            ManagerDeviceTransferRequest? proposal;
            try { proposal = JsonSerializer.Deserialize<ManagerDeviceTransferRequest>(request.Body); }
            catch (JsonException) { return new LocalNetworkHttpResponse(HttpStatusCode.BadRequest); }
            if (proposal is null ||
                !ManagerDeviceTransferService.VerifyNewDeviceProposal(
                    _current, proposal.Replacement, proposal.Transfer, DateTimeOffset.UtcNow) ||
                Interlocked.CompareExchange(ref _pending, proposal, null) is not null)
            {
                return new LocalNetworkHttpResponse(HttpStatusCode.Unauthorized);
            }
            string verificationCode = ManagerDeviceVerificationCode.ForTransfer(proposal.Transfer);
            ProposalReceived?.Invoke(verificationCode, proposal.Replacement.DeviceName);
            return new LocalNetworkHttpResponse(HttpStatusCode.OK, new { accepted = true, next = "current-device" });
        }

        if (!ReferenceEquals(Volatile.Read(ref _confirmed), existing) || DateTimeOffset.UtcNow >= ExpiresAtUtc)
            return new LocalNetworkHttpResponse(HttpStatusCode.Forbidden);

        CurrentDeviceApproval? approval;
        try { approval = JsonSerializer.Deserialize<CurrentDeviceApproval>(request.Body); }
        catch (JsonException) { return new LocalNetworkHttpResponse(HttpStatusCode.BadRequest); }
        if (approval is null)
            return new LocalNetworkHttpResponse(HttpStatusCode.Unauthorized);

        ManagerDeviceTransferRequest completed = existing with
        {
            Transfer = existing.Transfer with
            {
                CurrentDeviceSignatureBase64 = approval.CurrentDeviceSignatureBase64
            }
        };
        if (ManagerDeviceTransferService.CompleteTransfer(
                _current, completed.Replacement, completed.Transfer, DateTimeOffset.UtcNow) is null)
            return new LocalNetworkHttpResponse(HttpStatusCode.Unauthorized);

        if (Interlocked.CompareExchange(ref _requestConsumed, 1, 0) != 0)
            return new LocalNetworkHttpResponse(HttpStatusCode.Unauthorized);

        bool accepted = await _transfer(completed);
        return new LocalNetworkHttpResponse(
            accepted ? HttpStatusCode.OK : HttpStatusCode.Forbidden,
            new { accepted },
            StopAfterResponse: true);
    }

    private async Task StopWhenExpiredAsync(CancellationToken cancellationToken)
    {
        TimeSpan remaining = ExpiresAtUtc - DateTimeOffset.UtcNow;
        if (remaining > TimeSpan.Zero)
        {
            try { await Task.Delay(remaining, cancellationToken); }
            catch (OperationCanceledException) { return; }
        }
        _server.Stop();
    }

    public async ValueTask DisposeAsync()
    {
        _expirationCancellation.Cancel();
        await _server.DisposeAsync();
        try { await _expirationTask; } catch (OperationCanceledException) { }
        _expirationCancellation.Dispose();
    }
}
