using System.IO;
using System.Security.Principal;
using System.Text.Json;
using Kvieta.Core.Models;
using Kvieta.Core.Services;

namespace Kvieta.App.Services;

internal static class GuardianUsageStateStore
{
    private static string PathFor(string userSid) => Path.Combine(
        ProtectionServiceManager.ProtectionDataDirectory, $"usage-{new SecurityIdentifier(userSid).Value}.json");

    public static string CurrentUserSid()
    {
        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        return identity.User?.Value ?? throw new InvalidOperationException("The Windows user SID is unavailable.");
    }

    public static bool Exists(string userSid) => File.Exists(PathFor(userSid));

    public static void Verify(string userSid) => WindowsProtectedDirectory.VerifyFileIfPresent(PathFor(userSid));

    public static UsageLedger Load(string userSid) =>
        JsonSerializer.Deserialize<UsageLedger>(File.ReadAllBytes(PathFor(userSid))) ??
        throw new InvalidDataException("The protected usage state is empty.");

    public static UsageLedger Capture(UsageLedger ledger)
    {
        UsageLedger state = new();
        Apply(ledger, state);
        return state;
    }

    public static void Apply(UsageLedger state, UsageLedger ledger)
    {
        ledger.LocalDay = state.LocalDay;
        ledger.UsedSeconds = state.UsedSeconds;
        ledger.BonusMinutes = state.BonusMinutes;
        ledger.AppUsedSeconds = new Dictionary<Guid, long>(state.AppUsedSeconds);
        ledger.State = state.State;
        ledger.LastUpdatedUtc = state.LastUpdatedUtc;
        ledger.ClockRollbackUntilUtc = state.ClockRollbackUntilUtc;
        ledger.LastTrustedUtc = state.LastTrustedUtc;
        ledger.EstimatedBootUtc = state.EstimatedBootUtc;
        ledger.LastMonotonicMilliseconds = state.LastMonotonicMilliseconds;
        ledger.LastBootId = state.LastBootId;
        ledger.LastUtcOffsetMinutes = state.LastUtcOffsetMinutes;
        ledger.LastClockChange = state.LastClockChange;
        ledger.ClockChangeDetectedAtUtc = state.ClockChangeDetectedAtUtc;
        ledger.ClockAnomalyRequiresRecovery = state.ClockAnomalyRequiresRecovery;
        ledger.RemoteLockActive = state.RemoteLockActive;
        ledger.LastRemoteCommandId = state.LastRemoteCommandId;
    }

    public static void Save(string userSid, UsageLedger ledger)
    {
        string path = PathFor(userSid);
        WindowsProtectedDirectory.WriteUserReadable(path, JsonSerializer.SerializeToUtf8Bytes(Capture(ledger)), userSid);
    }

    public static void ClearClockAnomaly(string userSid)
    {
        WindowsProtectedDirectory.Verify(ProtectionServiceManager.ProtectionDataDirectory);
        Verify(userSid);
        if (!Exists(userSid)) return;
        UsageLedger ledger = Load(userSid);
        ClockIntegrityMonitor.ClearAnomaly(ledger, DateTimeOffset.Now, WindowsMonotonicClock.Uptime, WindowsMonotonicClock.GetBootId());
        Save(userSid, ledger);
    }
}
