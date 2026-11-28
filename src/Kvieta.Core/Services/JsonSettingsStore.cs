using System.Text.Json;
using System.Text.Json.Serialization;
using Kvieta.Core.Models;

namespace Kvieta.Core.Services;

public sealed class JsonSettingsStore
{
    private readonly ResilientJsonFile<ControlSettings> _file;
    private readonly bool _readOnly;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public JsonSettingsStore(string? filePath = null, bool readOnly = false)
    {
        string localData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        FilePath = filePath ?? Path.Combine(localData, "Kvieta", "settings.json");
        _file = CreateFile(FilePath);
        _readOnly = readOnly;
    }

    public string FilePath { get; }
    public string BackupPath => _file.BackupPath;
    public bool LastLoadRecoveredFromBackup => _file.LastLoadRecoveredFromBackup;
    public bool LastLoadMigrated => _file.LastLoadMigrated;

    public async Task<ControlSettings> LoadAsync(CancellationToken cancellationToken = default,
        Func<ControlSettings, bool>? reconcileWebGuard = null)
    {
        if (_readOnly)
        {
            return await _file.LoadReadOnlyAsync(cancellationToken);
        }

        if (!File.Exists(FilePath))
        {
            return new ControlSettings();
        }

        ControlSettings settings = await _file.LoadAsync(cancellationToken);

        if (settings.PendingChange is { } pending && pending.ApplyAfterUtc <= DateTimeOffset.UtcNow)
        {
            ControlSettings previous = settings;
            bool needsWebGuard = SettingsPolicyComparer.WebGuardChanged(settings, pending.TargetSettings);
            if (needsWebGuard && reconcileWebGuard?.Invoke(pending.TargetSettings) != true)
                return settings;

            settings = pending.TargetSettings;
            settings.PendingChange = null;
            if (settings.SchemaVersion < 9)
            {
                settings.PersonalProtectionLevel = settings.StrictPersonalMode
                    ? PersonalProtectionLevel.Balanced
                    : PersonalProtectionLevel.Flexible;
            }
            settings.SchemaVersion = 10;
            NormalizePersonalProtection(settings);
            settings.SetupCompleted = true;
            settings.AwarenessTrackingEnabled = settings.Mode == UsageMode.Insights || settings.AwarenessTrackingEnabled;
            try
            {
                await SaveAsync(settings, cancellationToken);
            }
            catch
            {
                if (needsWebGuard) reconcileWebGuard!(previous);
                throw;
            }
        }

        return settings;
    }

    public async Task SaveAsync(ControlSettings settings, CancellationToken cancellationToken = default)
    {
        if (_readOnly)
        {
            throw new InvalidOperationException("Salt okunur ayar deposu değiştirilemez.");
        }

        await _file.SaveAsync(settings, cancellationToken);
    }

    public Task<ControlSettings> UpdateAsync(Func<ControlSettings, ControlSettings> update, CancellationToken cancellationToken = default) =>
        _readOnly
            ? Task.FromException<ControlSettings>(new InvalidOperationException("Salt okunur ayar deposu değiştirilemez."))
            : _file.UpdateAsync(update, cancellationToken);

    public Task<ControlSettings> RestoreBackupAsync(CancellationToken cancellationToken = default) =>
        _readOnly
            ? Task.FromException<ControlSettings>(new InvalidOperationException("Salt okunur ayar deposu değiştirilemez."))
            : _file.RestoreBackupAsync(cancellationToken);

    public static ControlSettings DeserializeSnapshot(ReadOnlySpan<byte> content) =>
        JsonSerializer.Deserialize<ControlSettings>(content, JsonOptions) ??
        throw new InvalidDataException("The settings snapshot is empty.");

    private static ResilientJsonFile<ControlSettings> CreateFile(string path) => new(
        path,
        JsonOptions,
        static () => new ControlSettings(),
        static settings =>
        {
            if (settings.SchemaVersion > 10)
            {
                throw new InvalidDataException($"Desteklenmeyen ayar şeması: {settings.SchemaVersion}");
            }

            bool changed = settings.SchemaVersion < 10;
            if (settings.SchemaVersion < 2)
            {
                settings.SetupCompleted = true;
                settings.Mode = UsageMode.Family;
            }

            if (settings.SchemaVersion < 9)
            {
                settings.PersonalProtectionLevel = settings.StrictPersonalMode
                    ? PersonalProtectionLevel.Balanced
                    : PersonalProtectionLevel.Flexible;
            }

            settings.SchemaVersion = 10;
            changed |= NormalizePersonalProtection(settings);
            if (settings.Mode == UsageMode.Personal &&
                settings.PersonalProtectionLevel == PersonalProtectionLevel.Balanced &&
                string.IsNullOrWhiteSpace(settings.EnforcementTimeZoneId))
            {
                settings.EnforcementTimeZoneId = TimeZoneInfo.Local.Id;
                changed = true;
            }
            changed |= NormalizeLimitAction(settings);
            if (settings.PendingChange?.TargetSettings is { } target && target.SchemaVersion < 10)
            {
                target.PersonalProtectionLevel = target.StrictPersonalMode
                    ? PersonalProtectionLevel.Balanced
                    : PersonalProtectionLevel.Flexible;
                target.SchemaVersion = 10;
            }
            if (settings.PendingChange?.TargetSettings is { } pendingTarget)
            {
                changed |= NormalizePersonalProtection(pendingTarget);
                changed |= NormalizeLimitAction(pendingTarget);
            }
            if (settings.Mode == UsageMode.Insights)
            {
                changed |= !settings.AwarenessTrackingEnabled || settings.PendingChange is not null;
                settings.AwarenessTrackingEnabled = true;
                settings.PendingChange = null;
            }
            settings.WeeklyReductionGoalPercent = settings.WeeklyReductionGoalPercent is 0 or 5 or 10 or 15
                ? settings.WeeklyReductionGoalPercent
                : 0;
            settings.FocusRhythmTargetValue = settings.FocusRhythmTargetKind == FocusRhythmTargetKind.Minutes
                ? Math.Clamp(settings.FocusRhythmTargetValue <= 0 ? 25 : settings.FocusRhythmTargetValue, 5, 240)
                : Math.Clamp(settings.FocusRhythmTargetValue <= 0 ? 1 : settings.FocusRhythmTargetValue, 1, 12);
            settings.UsageRetentionDays = settings.UsageRetentionDays is 30 or 90 or 180
                ? settings.UsageRetentionDays
                : 90;

            settings.WarningMinutes ??= [15, 5, 1];
            settings.Schedule ??= ControlSettings.CreateDefaultSchedule();
            settings.TemporaryAllowances ??= [];
            settings.AppRules ??= [];
            settings.BlockedWebDomains ??= [];
            foreach (AppRule rule in settings.AppRules)
            {
                rule.LauncherExecutablePaths ??= [];
            }
            settings.AdminPin ??= new AdminCredential();
            settings.RecoveryCodes ??= [];
            return new MigrationResult<ControlSettings>(settings, changed);
        });

    private static bool NormalizePersonalProtection(ControlSettings settings)
    {
        PersonalProtectionLevel level = settings.Mode == UsageMode.Personal
            ? settings.PersonalProtectionLevel
            : PersonalProtectionLevel.Balanced;
        bool strict = settings.Mode == UsageMode.Personal && level != PersonalProtectionLevel.Flexible;
        bool changed = settings.PersonalProtectionLevel != level || settings.StrictPersonalMode != strict;
        settings.PersonalProtectionLevel = level;
        settings.StrictPersonalMode = strict;
        return changed;
    }

    private static bool NormalizeLimitAction(ControlSettings settings)
    {
        if (settings.LimitAction != LimitReachedAction.SignOut)
        {
            return false;
        }

        settings.LimitAction = LimitReachedAction.LockWindows;
        return true;
    }
}
