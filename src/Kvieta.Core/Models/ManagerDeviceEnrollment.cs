namespace Kvieta.Core.Models;

public sealed record ManagerDeviceEnrollment(
    string DeviceId,
    string DeviceName,
    string PublicKeyPem,
    DateTimeOffset EnrolledAtUtc,
    DateTimeOffset? RevokedAtUtc = null,
    int BrowserTransportVersion = 1)
{
    public bool IsActive => RevokedAtUtc is null;
}
