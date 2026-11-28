using System.Text.Json.Serialization;

namespace Kvieta.Core.Models;

public enum LimitReachedAction
{
    ShowBlockScreen,
    LockWindows,
    // Kept for settings-file compatibility. JsonSettingsStore migrates it to LockWindows.
    SignOut
}

public enum ThemePreference
{
    System,
    Light,
    Dark
}

public enum LanguagePreference
{
    Turkish,
    English
}

public enum UsageMode
{
    [JsonStringEnumMemberName("Protected")]
    Family,

    [JsonStringEnumMemberName("Personal")]
    Personal,

    [JsonStringEnumMemberName("Awareness")]
    Insights
}

public enum PersonalProtectionLevel
{
    Flexible,
    Balanced,

    [JsonStringEnumMemberName("Guarded")]
    Protected
}

public enum FocusRhythmTargetKind
{
    Minutes,
    Sessions
}

public sealed class ControlSettings
{
    public int SchemaVersion { get; set; } = 10;
    public bool SetupCompleted { get; set; }
    public UsageMode Mode { get; set; } = UsageMode.Family;
    public string DeviceName { get; set; } = "Bu Bilgisayar";
    public int DefaultDailyLimitMinutes { get; set; } = 180;
    public LimitReachedAction LimitAction { get; set; } = LimitReachedAction.LockWindows;
    public ThemePreference Theme { get; set; } = ThemePreference.System;
    public LanguagePreference Language { get; set; } = LanguagePreference.Turkish;
    public bool StartWithWindows { get; set; }
    public bool AwarenessTrackingEnabled { get; set; }
    public int UsageRetentionDays { get; set; } = 90;
    public int PersonalChangeDelayMinutes { get; set; } = 60;
    public bool StrictPersonalMode { get; set; }
    public string? EnforcementTimeZoneId { get; set; }
    public PersonalProtectionLevel PersonalProtectionLevel { get; set; } = PersonalProtectionLevel.Balanced;
    public int WeeklyReductionGoalPercent { get; set; }
    public FocusRhythmTargetKind FocusRhythmTargetKind { get; set; } = FocusRhythmTargetKind.Minutes;
    public int FocusRhythmTargetValue { get; set; } = 25;
    public PendingPolicyChange? PendingChange { get; set; }
    public AdminCredential AdminPin { get; set; } = new();
    public List<RecoveryCodeRecord> RecoveryCodes { get; set; } = [];
    public List<int> WarningMinutes { get; set; } = [15, 5, 1];
    public List<DaySchedule> Schedule { get; set; } = CreateDefaultSchedule();
    public List<TemporaryAllowance> TemporaryAllowances { get; set; } = [];
    public List<AppRule> AppRules { get; set; } = [];
    public bool WebGuardEnabled { get; set; }
    public List<string> BlockedWebDomains { get; set; } = [];
    public bool SafeSearchEnforced { get; set; }
    public bool BlockShortFormVideo { get; set; }

    [JsonIgnore]
    public bool RequiresGuardian =>
        Mode == UsageMode.Family ||
        Mode == UsageMode.Personal && PersonalProtectionLevel == PersonalProtectionLevel.Protected;

    public static List<DaySchedule> CreateDefaultSchedule()
    {
        return Enum.GetValues<DayOfWeek>()
            .Select(day => new DaySchedule
            {
                Day = day,
                IsEnabled = true,
                AllowedFrom = day is DayOfWeek.Saturday or DayOfWeek.Sunday
                    ? new TimeOnly(10, 0)
                    : new TimeOnly(9, 0),
                AllowedUntil = day is DayOfWeek.Saturday or DayOfWeek.Sunday
                    ? new TimeOnly(23, 0)
                    : new TimeOnly(21, 0),
                DailyLimitMinutes = day is DayOfWeek.Saturday or DayOfWeek.Sunday ? 300 : 180
            })
            .OrderBy(item => item.Day == DayOfWeek.Sunday ? 7 : (int)item.Day)
            .ToList();
    }
}

public sealed class RecoveryCodeRecord
{
    public string Id { get; set; } = string.Empty;
    public int Iterations { get; set; }
    public string SaltBase64 { get; set; } = string.Empty;
    public string HashBase64 { get; set; } = string.Empty;
    public DateTimeOffset CreatedAtUtc { get; set; }
    public DateTimeOffset? UsedAtUtc { get; set; }
}

public sealed class TemporaryAllowance
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public DateOnly Date { get; set; } = DateOnly.FromDateTime(DateTime.Today.AddDays(1));
    public TimeOnly AllowedFrom { get; set; } = new(18, 0);
    public TimeOnly AllowedUntil { get; set; } = new(21, 0);
    public int BonusMinutes { get; set; } = 60;
    public string Note { get; set; } = string.Empty;
}

public sealed class PendingPolicyChange
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public DateTimeOffset RequestedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset ApplyAfterUtc { get; set; }
    public ControlSettings TargetSettings { get; set; } = new();
}
