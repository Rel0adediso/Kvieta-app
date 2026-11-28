using System.Diagnostics;
using System.IO;
using Kvieta.Core.Models;
using Kvieta.Core.Services;
using Kvieta.App.Services;

namespace Kvieta.App.ViewModels;

public sealed record FocusSessionClosure(bool Completed, long ActiveSeconds, long TargetSeconds, string Intention);

public sealed class SessionViewModel : ObservableObject, IDisposable
{
    private JsonSettingsStore _settingsStore;
    private readonly JsonUsageStore _usageStore;
    private string? _guardianUsageSid;
    private readonly Stopwatch _tickWatch = Stopwatch.StartNew();
    private readonly ApplicationRuleEnforcer _applicationRuleEnforcer = new();
    private readonly ForegroundApplicationTracker _foregroundApplicationTracker = new();
    private ControlSettings? _settings;
    private SessionEngine? _engine;
    private SessionSnapshot? _snapshot;
    private double _uncommittedSeconds;
    private double _secondsSinceSave;
    private DateTimeOffset? _pauseStartedAt;
    private DateTimeOffset? _pendingApplyAfterUtc;
    private DateTime _settingsLastWriteUtc;
    private string? _persistenceWarning;
    private bool _clockAnomalyAudited;
    private bool _usageSuspendedForAdministration;
    private long _flexibleSessionBaselineSeconds;
    private FocusSessionGoal? _focusGoal;
    private readonly int? _requestedFocusDurationMinutes;
    private string _focusIntention = string.Empty;
    private FocusSessionClosure? _focusClosure;
    private SessionOutcome? _sessionOutcome;
    private readonly HashSet<string> _handledOutcomeIds = new(StringComparer.Ordinal);
    private bool _applicationLimitReachedThisTick;

    public SessionViewModel(
        JsonSettingsStore? settingsStore = null,
        JsonUsageStore? usageStore = null,
        int? focusDurationMinutes = null,
        bool useGuardianUsageState = false)
    {
        _settingsStore = settingsStore ?? new JsonSettingsStore();
        _usageStore = usageStore ?? new JsonUsageStore();
        _guardianUsageSid = useGuardianUsageState ? GuardianUsageStateStore.CurrentUserSid() : null;
        _requestedFocusDurationMinutes = focusDurationMinutes is > 0 ? focusDurationMinutes : null;
    }

    public void Dispose() => _applicationRuleEnforcer.Dispose();

    public event EventHandler? SessionStateChanged;

    public SessionState State => _snapshot?.State ?? SessionState.Ready;
    public bool IsActive => State == SessionState.Active;
    public bool CanStartOrResume =>
        _focusGoal?.IsCompleted != true && State is (SessionState.Ready or SessionState.Paused);
    public bool CanEndSession => State == SessionState.Paused;
    public bool HasFocusSession => _focusGoal is not null && _focusClosure is null;
    public bool HasFocusClosure => _focusClosure is not null;
    public bool CanContinueAfterFocus => HasFocusClosure && IsFlexiblePersonalMode &&
        _sessionOutcome?.CanContinueFocus == true && State is SessionState.Ready or SessionState.Paused;
    public string FocusIntention
    {
        get => _focusIntention;
        set
        {
            string clean = (value ?? string.Empty).Replace('\r', ' ').Replace('\n', ' ');
            SetProperty(ref _focusIntention, clean[..Math.Min(80, clean.Length)]);
        }
    }
    public string FocusClosureTitle => _focusClosure?.Completed == true
        ? _sessionOutcome?.AccessOutcome switch
        {
            SessionOutcomeKind.DailyLimitReached => LocalizationService.Get("FocusCompletedLimitHeadline"),
            SessionOutcomeKind.PlanEnded => LocalizationService.Get("FocusCompletedPlanHeadline"),
            _ => LocalizationService.Get("FocusCompletedHeadline")
        }
        : LocalizationService.Get("FocusEndedEarlyHeadline");
    public string FocusClosureSummary
    {
        get
        {
            if (_focusClosure is null) return string.Empty;
            string summary = string.Format(
                LocalizationService.Get(_focusClosure.Completed ? "FocusCompletedSummary" : "FocusEndedEarlySummary"),
                FormatDuration(_focusClosure.ActiveSeconds));
            string boundary = _sessionOutcome?.AccessOutcome switch
            {
                SessionOutcomeKind.DailyLimitReached => LocalizationService.Get("FocusCompletedLimitDescription"),
                SessionOutcomeKind.PlanEnded => LocalizationService.Get("FocusCompletedPlanDescription"),
                SessionOutcomeKind.ApplicationLimitReached => LocalizationService.Get("FocusCompletedApplicationLimitDescription"),
                _ => string.Empty
            };
            return string.IsNullOrEmpty(boundary) ? summary : $"{summary} {boundary}";
        }
    }
    public SessionOutcome? CurrentOutcome => _sessionOutcome;
    public string FocusClosureGoalProgress
    {
        get
        {
            if (_focusClosure is null || _engine is null) return string.Empty;
            long progress = _engine.Ledger.RhythmFocusTargetKind == FocusRhythmTargetKind.Minutes
                ? _engine.Ledger.FocusCompletedSeconds / 60
                : _engine.Ledger.FocusSessionCount;
            string unit = _engine.Ledger.RhythmFocusTargetKind == FocusRhythmTargetKind.Minutes
                ? LocalizationService.Get("MinuteShort")
                : LocalizationService.Get("FocusSessionsShort");
            return string.Format(LocalizationService.Get("DailyGoalProgressFormat"), progress, _engine.Ledger.RhythmGoalTarget, unit);
        }
    }
    public bool IsBlocked => State is SessionState.TimeExpired or SessionState.OutsideSchedule;
    public bool ShouldShowSessionSurfaces => _settings?.Mode != UsageMode.Insights;
    public bool IsProtectedPersonalMode =>
        _settings?.Mode == UsageMode.Personal &&
        _settings.PersonalProtectionLevel == PersonalProtectionLevel.Protected;
    public bool IsFlexiblePersonalMode =>
        _settings?.Mode == UsageMode.Personal &&
        _settings.PersonalProtectionLevel == PersonalProtectionLevel.Flexible;
    public bool CanRequestExtraTime => _settings is not null &&
        ShouldAllowExtraTimeRequest(_settings, State);
    public bool IsFamilyMode => _settings?.Mode == UsageMode.Family;
    public bool IsPersonalMode => _settings?.Mode == UsageMode.Personal;
    public bool CanPlanTomorrow => _settings is not null &&
        (_settings.Mode == UsageMode.Family ||
         _settings.Mode == UsageMode.Personal &&
         _settings.PersonalProtectionLevel != PersonalProtectionLevel.Flexible);
    public bool IsOutsideSchedule => State == SessionState.OutsideSchedule;
    public bool IsClockRollbackDetected => _engine?.Ledger.ClockRollbackUntilUtc is { } until && until > DateTimeOffset.UtcNow;
    public bool IsRegularOutsideSchedule => IsOutsideSchedule && !IsClockRollbackDetected;
    public LimitReachedAction LimitAction => _settings?.LimitAction ?? LimitReachedAction.ShowBlockScreen;
    public long RemainingSeconds => _focusGoal is not null
        ? FocusRemainingSeconds()
        : Math.Max(0, _snapshot?.RemainingSeconds ?? 0);
    public IReadOnlyList<int> WarningMinutes => _settings?.WarningMinutes ?? [15, 5, 1];
    public string BlockedReasonText => IsBlocked
        ? CurrentStatusExplanation?.WhatHappened ?? string.Empty
        : string.Empty;
    public bool HasBlockedReason => IsBlocked && !string.IsNullOrWhiteSpace(BlockedReasonText);

    public string StateLabel => _focusGoal?.IsCompleted == true
        ? _sessionOutcome?.HasAccessBoundary == true
            ? LocalizationService.Get("FocusCompletedAccessEndedState")
            : LocalizationService.Get("FocusCompletedState")
        : IsRemotelyLocked
            ? (LocalizationService.CurrentLanguage == LanguagePreference.English ? "REMOTELY LOCKED" : "UZAKTAN KİLİTLENDİ")
            : State switch
            {
                SessionState.Active => LocalizationService.Get("StateActive"),
                SessionState.Paused => LocalizationService.Get("StatePaused"),
                SessionState.TimeExpired => LocalizationService.Get("StateExpired"),
                SessionState.OutsideSchedule when IsClockRollbackDetected => LocalizationService.Get("StateClockProtection"),
                SessionState.OutsideSchedule => LocalizationService.Get("StateOutside"),
                _ => LocalizationService.Get("StateReady")
            };

    public bool IsRemotelyLocked => _engine?.Ledger.RemoteLockActive == true;
    public bool CanUnlockLocally => IsPersonalMode && IsRemotelyLocked;
    public bool ShowTimerCard => !IsRemotelyLocked;

    public async Task UnlockLocallyAsync()
    {
        if (_engine is null) return;
        _engine.Ledger.RemoteLockActive = false;
        if (_engine.Ledger.State == SessionState.TimeExpired)
        {
            _engine.Ledger.State = SessionState.Ready;
        }
        await SaveUsageAsync(_engine.Ledger);
        RefreshSnapshot(notifyStateChange: true);
        OnPropertyChanged(nameof(IsRemotelyLocked));
        OnPropertyChanged(nameof(CanUnlockLocally));
        OnPropertyChanged(nameof(ShowTimerCard));
        OnPropertyChanged(nameof(CanStartOrResume));
        OnPropertyChanged(nameof(Headline));
        OnPropertyChanged(nameof(Description));
        OnPropertyChanged(nameof(StatusExplanationText));
    }

    public string Headline => _focusGoal?.IsCompleted == true
        ? FocusClosureTitle
        : IsRemotelyLocked
            ? (LocalizationService.CurrentLanguage == LanguagePreference.English ? "Device locked remotely" : "Bilgisayar uzaktan kilitlendi")
            : State switch
            {
                SessionState.Paused => LocalizationService.Get("HeadlinePaused"),
                SessionState.TimeExpired => LocalizationService.Get("HeadlineExpired"),
                SessionState.OutsideSchedule when IsClockRollbackDetected => LocalizationService.Get("HeadlineClockRollback"),
                SessionState.OutsideSchedule => LocalizationService.Get("HeadlineOutside"),
                SessionState.Active => LocalizationService.Get("HeadlineActive"),
                _ => LocalizationService.Get("HeadlineReady")
            };

    public string Description => _focusGoal?.IsCompleted == true
        ? _sessionOutcome?.HasAccessBoundary == true
            ? FocusClosureSummary
            : LocalizationService.Get("FocusCompletedDescription")
        : IsRemotelyLocked
            ? (LocalizationService.CurrentLanguage == LanguagePreference.English
                ? "This computer was locked remotely from the connected companion phone."
                : "Bu bilgisayar bağlı olan telefondan uzaktan kilitlendi.")
            : _persistenceWarning ?? _snapshot?.Reason ?? "Kullanım bilgileri yükleniyor…";
    public string StatusExplanationText => CurrentStatusExplanation?.AccessibleText ?? string.Empty;
    private SessionStatusExplanation? CurrentStatusExplanation => _settings is null || _engine is null
        ? null
        : SessionStatusExplainer.Explain(
            _settings, _engine.Ledger, State, DateTimeOffset.Now,
            _settings.RequiresGuardian && ProtectionServiceManager.GetState() != ProtectionServiceState.Running);
    public bool HasCountdown => _focusGoal is not null || !IsFlexiblePersonalMode;
    public string TimeMetricLabel => LocalizationService.Get(
        _focusGoal is null && IsFlexiblePersonalMode ? "ElapsedTimeLong" : "RemainingTimeLong");
    public string TimeMetricLabelShort => LocalizationService.Get(
        _focusGoal is null && IsFlexiblePersonalMode ? "KvietaElapsed" : "KvietaRemaining");
    public string RemainingText => _focusGoal is not null
        ? FormatClock(FocusRemainingSeconds())
        : IsFlexiblePersonalMode
        ? FormatClock(Math.Max(0, (_snapshot?.UsedSeconds ?? 0) - _flexibleSessionBaselineSeconds))
        : FormatClock(_snapshot?.RemainingSeconds ?? 0);
    public string UsedText => FormatDuration(_snapshot?.UsedSeconds ?? 0);
    public string LimitText => FormatDuration(_snapshot?.LimitSeconds ?? 0);
    public string UsedDisplayText => $"{LocalizationService.Get("Used")}  {UsedText}";
    public string LimitDisplayText => $"{LocalizationService.Get("Total")}  {LimitText}";
    public string PrimaryActionText => State == SessionState.Paused ? LocalizationService.Get("Resume") : LocalizationService.Get("Start");
    public string PauseDurationText => _pauseStartedAt is null
        ? ""
        : $"{LocalizationService.Get("BreakDuration")} · {FormatClock((long)Math.Max(0, (DateTimeOffset.Now - _pauseStartedAt.Value).TotalSeconds))}";

    public double UsagePercent
    {
        get
        {
            if (_focusGoal is not null)
            {
                return _focusGoal.ProgressPercent();
            }

            long limit = _snapshot?.LimitSeconds ?? 0;
            return limit == 0 ? 0 : Math.Clamp((double)(_snapshot?.UsedSeconds ?? 0) / limit * 100, 0, 100);
        }
    }

    public async Task InitializeAsync()
    {
        ControlSettings settings;
        try
        {
            settings = await _settingsStore.LoadAsync();
        }
        catch
        {
            settings = CreateFailClosedSettings();
            _persistenceWarning = LocalizationService.Get("SettingsRecoveryRequired");
        }
        _settings = settings;
        Services.DopamineTrapWatcher.Instance.UpdateSettings(_settings);
        OnPropertyChanged(nameof(ShouldShowSessionSurfaces));
        OnPropertyChanged(nameof(IsProtectedPersonalMode));
        _settingsLastWriteUtc = GetSettingsLastWriteUtc();
        _pendingApplyAfterUtc = settings.PendingChange?.ApplyAfterUtc;
        UsageLedger ledger = await LoadUsageAsync();
        if (_requestedFocusDurationMinutes is { } requestedMinutes)
        {
            _focusGoal = new FocusSessionGoal(requestedMinutes);
            _focusGoal.Start();
            ledger.ActiveFocusSessionId = Guid.NewGuid();
            ledger.ActiveFocusTargetSeconds = _focusGoal.DurationSeconds;
            ledger.ActiveFocusElapsedSeconds = 0;
        }
        else if (ledger.ActiveFocusSessionId is not null && ledger.ActiveFocusTargetSeconds > 0)
        {
            _focusGoal = FocusSessionGoal.Restore(
                ledger.ActiveFocusTargetSeconds,
                ledger.ActiveFocusElapsedSeconds);
        }
        _engine = new SessionEngine(settings, ledger, DateTimeOffset.Now);
        _flexibleSessionBaselineSeconds = ledger.UsedSeconds;
        _engine.ObserveClock(DateTimeOffset.Now, WindowsMonotonicClock.Uptime, WindowsMonotonicClock.GetBootId());
        _tickWatch.Restart();
        RefreshSnapshot(notifyStateChange: false);
        await SaveAsync();
    }

    public async Task TickAsync()
    {
        if (_engine is null)
        {
            return;
        }

        if (_pendingApplyAfterUtc is not null && _pendingApplyAfterUtc <= DateTimeOffset.UtcNow || GetSettingsLastWriteUtc() > _settingsLastWriteUtc)
            await ReloadSettingsAsync();
        MobileTimeRequest? mobileGrant = IsFamilyMode && _engine.Ledger.LocalDay == DateOnly.FromDateTime(DateTime.Today) && MobileTimeRequestStore.IsAvailable()
            ? MobileTimeRequestStore.TryClaimApproved(_engine.Ledger.BonusMinutes) : null;
        if (mobileGrant?.GrantedMinutes is { } grantedMinutes)
        {
            try
            {
                int targetBonus = mobileGrant.TargetBonusMinutes ?? checked(_engine.Ledger.BonusMinutes + grantedMinutes);
                int missingMinutes = Math.Max(0, targetBonus - _engine.Ledger.BonusMinutes);
                if (missingMinutes > 0) _engine.AddBonusMinutes(missingMinutes, DateTimeOffset.Now);
                RefreshSnapshot(notifyStateChange: true);
                // Unlike the normal best-effort save, a receipt requires a successful disk write.
                await SaveUsageAsync(_engine.Ledger);
                MobileTimeRequestStore.MarkApplied(mobileGrant.Id);
            }
            catch
            {
                MobileTimeRequestStore.ReleaseClaim(mobileGrant.Id);
                throw;
            }
        }

        MobileRemoteAction? remoteAction = MobileRemoteActionStore.TryClaimPending();
        if (remoteAction is not null)
        {
            switch (remoteAction.Command)
            {
                case RemoteSessionCommand.Lock:
                    _engine.Ledger.RemoteLockActive = true;
                    _engine.Ledger.State = SessionState.TimeExpired;
                    _pauseStartedAt = null;
                    RefreshSnapshot(notifyStateChange: true);
                    await SaveUsageAsync(_engine.Ledger);
                    DesktopToastWindow.ShowToast("Uzaktan Yönetim", "Bilgisayar telefondan uzaktan kilitlendi.", "🔒");
                    SystemMediaController.StopPlayback();
                    SystemPowerController.LockWindows();
                    break;
                case RemoteSessionCommand.Pause:
                    if (_engine.Ledger.State == SessionState.Active)
                    {
                        PauseForSystemInterruption();
                        SystemMediaController.StopPlayback();
                        await SaveAsync();
                        DesktopToastWindow.ShowToast("Uzaktan Yönetim", "Telefondan oturuma mola verildi.", "☕");
                    }
                    break;
                case RemoteSessionCommand.Resume:
                    _engine.Ledger.RemoteLockActive = false;
                    if (_engine.Ledger.State is SessionState.Paused or SessionState.Ready or SessionState.TimeExpired)
                    {
                        await StartOrResumeAsync();
                        DesktopToastWindow.ShowToast("Uzaktan Yönetim", "Oturum kilidi telefondan açıldı.", "▶️");
                    }
                    break;
            }
        }

        if (_pendingApplyAfterUtc is not null && _pendingApplyAfterUtc <= DateTimeOffset.UtcNow)
        {
            await ReloadSettingsAsync();
        }
        else if (GetSettingsLastWriteUtc() > _settingsLastWriteUtc)
        {
            await ReloadSettingsAsync();
        }

        TimeSpan elapsed = _tickWatch.Elapsed;
        _tickWatch.Restart();
        ClockChangeKind clockChange = _engine.ObserveClock(
            DateTimeOffset.Now,
            WindowsMonotonicClock.Uptime,
            WindowsMonotonicClock.GetBootId());
        if (clockChange is ClockChangeKind.Rollback or ClockChangeKind.ForwardJump)
        {
            _secondsSinceSave = Math.Max(_secondsSinceSave, 5);
            if (!_clockAnomalyAudited)
            {
                _clockAnomalyAudited = true;
                string auditPath = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "Kvieta",
                    "security-audit.jsonl");
                await new SecurityAuditLog(auditPath).AppendAsync(
                    "clock.anomaly",
                    clockChange == ClockChangeKind.Rollback ? "rollback" : "forward-jump");
            }
        }

        if (_usageSuspendedForAdministration)
        {
            _uncommittedSeconds = 0;
            RefreshSnapshot(notifyStateChange: true);
            if (_secondsSinceSave >= 5)
            {
                _secondsSinceSave = 0;
                await SaveAsync();
            }

            return;
        }

        _applicationLimitReachedThisTick = false;
        ControlSettings? activeSettings = _settings;
        bool applicationRulesChecked = activeSettings is not null &&
            ShouldEnforceApplicationRules(activeSettings, _engine.Ledger.State);
        if (applicationRulesChecked &&
            _applicationRuleEnforcer.Enforce(activeSettings!, _engine.Ledger, elapsed, _engine.Ledger.State))
        {
            _secondsSinceSave = Math.Max(_secondsSinceSave, 5);
        }
        _applicationLimitReachedThisTick = applicationRulesChecked &&
            _applicationRuleEnforcer.ReachedApplicationLimitRuleId is not null;
        if (_settings?.AwarenessTrackingEnabled == true || _settings?.Mode == UsageMode.Insights)
        {
            if (!_engine.Ledger.AwarenessMeasurementAvailable)
            {
                _engine.Ledger.AwarenessMeasurementAvailable = true;
                _secondsSinceSave = Math.Max(_secondsSinceSave, 5);
            }
            if (_foregroundApplicationTracker.Sample(_engine.Ledger, elapsed))
            {
                _secondsSinceSave = Math.Max(_secondsSinceSave, 5);
            }
        }
        _uncommittedSeconds += elapsed.TotalSeconds;
        _secondsSinceSave += elapsed.TotalSeconds;

        if (_uncommittedSeconds >= 1)
        {
            long wholeSeconds = (long)Math.Floor(_uncommittedSeconds);
            _uncommittedSeconds -= wholeSeconds;
            long activeSeconds = _engine.Accrue(TimeSpan.FromSeconds(wholeSeconds), DateTimeOffset.Now);
            AccrueFocus(activeSeconds);
        }

        RefreshSnapshot(notifyStateChange: true);

        if (TryCompleteFocus())
        {
            RefreshSnapshot(notifyStateChange: true);
            await SaveAsync();
            return;
        }

        if (_secondsSinceSave >= 5)
        {
            _secondsSinceSave = 0;
            await SaveAsync();
        }
    }

    public async Task<bool> StartOrResumeAsync()
    {
        if (_engine is null)
        {
            return false;
        }

        bool startingNewFlexibleSession = IsFlexiblePersonalMode && State == SessionState.Ready;
        bool started = _engine.StartOrResume(DateTimeOffset.Now);
        if (started)
        {
            if (startingNewFlexibleSession)
            {
                _flexibleSessionBaselineSeconds = _engine.Ledger.UsedSeconds;
            }
            _pauseStartedAt = null;
            _uncommittedSeconds = 0;
            _tickWatch.Restart();
            RefreshSnapshot(notifyStateChange: true);
            await SaveAsync();
        }

        return started;
    }

    public void ApplyRemoteLock()
    {
        if (_engine is null) return;
        _engine.Ledger.RemoteLockActive = true;
        _engine.Ledger.State = SessionState.TimeExpired;
        _pauseStartedAt = null;
        RefreshSnapshot(notifyStateChange: true);
    }

    public async Task ApplyRemoteResumeAsync()
    {
        if (_engine is null) return;
        _engine.Ledger.RemoteLockActive = false;
        if (_engine.Ledger.State is SessionState.Paused or SessionState.Ready)
        {
            await StartOrResumeAsync();
        }
        else if (_engine.Ledger.State == SessionState.TimeExpired)
        {
            bool hasTimeRemaining = (_snapshot?.RemainingSeconds ?? 0) > 0 || _settings?.Mode == UsageMode.Insights;
            if (hasTimeRemaining)
            {
                _engine.Ledger.State = SessionState.Paused;
                await StartOrResumeAsync();
            }
        }
        RefreshSnapshot(notifyStateChange: true);
    }

    public static bool ShouldEnforceApplicationRules(ControlSettings settings, SessionState state) =>
            settings.Mode != UsageMode.Insights &&
            (settings.Mode != UsageMode.Personal ||
         settings.PersonalProtectionLevel != PersonalProtectionLevel.Flexible ||
         state == SessionState.Active);

    public static bool ShouldAllowExtraTimeRequest(ControlSettings settings, SessionState state) =>
        settings.Mode == UsageMode.Family && state is SessionState.Active or SessionState.Paused or SessionState.TimeExpired ||
        state == SessionState.TimeExpired &&
        settings.Mode == UsageMode.Personal &&
        settings.PersonalProtectionLevel != PersonalProtectionLevel.Flexible &&
        !settings.StrictPersonalMode;

    public void SuspendUsageForAdministration()
    {
        if (_engine is null || _usageSuspendedForAdministration || IsProtectedPersonalMode)
        {
            return;
        }

        CommitPendingActiveTime();
        _usageSuspendedForAdministration = true;
        _secondsSinceSave = Math.Max(_secondsSinceSave, 5);
    }

    public void ResumeUsageAfterAdministration()
    {
        if (!_usageSuspendedForAdministration)
        {
            return;
        }

        _usageSuspendedForAdministration = false;
        _uncommittedSeconds = 0;
        _tickWatch.Restart();
        RefreshSnapshot(notifyStateChange: true);
    }

    public async Task<bool> PauseAsync()
    {
        bool paused = PauseForSystemInterruption();
        if (paused)
        {
            SystemMediaController.StopPlayback();
            await SaveAsync();
        }

        return paused;
    }

    public bool PauseForSystemInterruption()
    {
        if (_engine is null)
        {
            return false;
        }

        CommitPendingActiveTime();
        if (TryCompleteFocus())
        {
            return true;
        }
        bool paused = _engine.Pause(DateTimeOffset.Now);
        if (paused)
        {
            _pauseStartedAt = DateTimeOffset.Now;
            RefreshSnapshot(notifyStateChange: true);
        }

        return paused;
    }

    public async Task EndSessionAsync()
    {
        if (_engine is null)
        {
            return;
        }

        CommitPendingActiveTime();
        string outcomeSource = _engine.Ledger.ActiveFocusSessionId?.ToString("N") ?? $"session-{_engine.Ledger.LocalDay:yyyyMMdd}";
        if (!TryCompleteFocus() && _focusGoal is not null)
        {
            _focusClosure = new FocusSessionClosure(false, _focusGoal.ElapsedSeconds, _focusGoal.DurationSeconds, FocusIntention);
            _engine.EndSession(DateTimeOffset.Now);
            SetOutcomeOnce(SessionOutcomeResolver.Resolve(
                outcomeSource,
                focusCompleted: false,
                focusEndedEarly: true,
                _engine.Ledger.State,
                outsideScheduleIsPlanEnd: !IsClockRollbackDetected));
        }
        else
        {
            _engine.EndSession(DateTimeOffset.Now);
        }
        ClearPersistedFocus();
        _focusGoal = null;
        if (IsFlexiblePersonalMode)
        {
            _flexibleSessionBaselineSeconds = _engine.Ledger.UsedSeconds;
        }
        _pauseStartedAt = null;
        RefreshSnapshot(notifyStateChange: true);
        await SaveAsync();
    }

    public async Task<bool> ContinueAfterFocusAsync()
    {
        if (_engine is null || _focusClosure is null || !CanContinueAfterFocus) return false;
        long targetSeconds = _focusClosure.TargetSeconds;
        _focusClosure = null;
        _sessionOutcome = null;
        FocusIntention = string.Empty;
        _focusGoal = FocusSessionGoal.Restore(targetSeconds, 0);
        _focusGoal.Start();
        _engine.Ledger.ActiveFocusSessionId = Guid.NewGuid();
        _engine.Ledger.ActiveFocusTargetSeconds = targetSeconds;
        _engine.Ledger.ActiveFocusElapsedSeconds = 0;
        bool started = _engine.StartOrResume(DateTimeOffset.Now);
        if (!started)
        {
            ClearPersistedFocus();
            _focusGoal = null;
        }
        RefreshSnapshot(notifyStateChange: true);
        await SaveAsync();
        return started;
    }

    public void DismissFocusClosure()
    {
        _focusClosure = null;
        _sessionOutcome = null;
        FocusIntention = string.Empty;
        RefreshSnapshot(notifyStateChange: true);
    }

    public async Task AddBonusMinutesAsync(int minutes)
    {
        if (_engine is null || (_settings?.Mode == UsageMode.Personal && _settings.StrictPersonalMode))
        {
            return;
        }

        _engine.AddBonusMinutes(minutes, DateTimeOffset.Now);
        RefreshSnapshot(notifyStateChange: true);
        await SaveAsync();
    }

#if KVIETA_DEVELOPMENT_BUILD
    public async Task ForceUnlockForTestingAsync()
    {
        if (_engine is null)
        {
            return;
        }

        CommitPendingActiveTime();
        if (_settings?.PendingChange is { } pending)
        {
            ControlSettings target = pending.TargetSettings;
            target.PendingChange = null;
            target.SchemaVersion = 10;
            target.SetupCompleted = true;
            await _settingsStore.SaveAsync(target);
            _settings = target;
            _pendingApplyAfterUtc = null;
            _settingsLastWriteUtc = GetSettingsLastWriteUtc();
            _engine = new SessionEngine(target, _engine.Ledger, DateTimeOffset.Now);
        }

        _engine.ForceStartForTesting(DateTimeOffset.Now);
        _pauseStartedAt = null;
        _uncommittedSeconds = 0;
        _tickWatch.Restart();
        RefreshSnapshot(notifyStateChange: true);
        await SaveAsync();
    }
#endif

    public async Task SaveAsync()
    {
        if (_engine is null)
        {
            return;
        }

        try
        {
            await SaveUsageAsync(_engine.Ledger);
            if (_persistenceWarning is not null)
            {
                _persistenceWarning = null;
                OnPropertyChanged(nameof(Description));
            }
        }
        catch (Exception exception)
        {
            ReportRuntimeError(exception);
        }
    }

    public void ReportRuntimeError(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        _persistenceWarning = LocalizationService.CurrentLanguage == LanguagePreference.English
            ? "Usage data could not be saved. Kvieta will retry automatically."
            : "Kullanım verisi kaydedilemedi. Kvieta otomatik olarak yeniden deneyecek.";
        OnPropertyChanged(nameof(Description));
    }

    public async Task ReloadSettingsAsync()
    {
        if (_engine is null)
        {
            return;
        }

        bool wasActive = _engine.Ledger.State == SessionState.Active;
        bool wasFlexiblePersonal = IsFlexiblePersonalMode;
        CommitPendingActiveTime();
        await SaveAsync();
        ControlSettings settings;
        try
        {
            settings = await _settingsStore.LoadAsync();
        }
        catch
        {
            settings = _settings ?? CreateFailClosedSettings();
            _persistenceWarning = LocalizationService.Get("SettingsRecoveryRequired");
        }
        _settings = settings;
        Services.DopamineTrapWatcher.Instance.UpdateSettings(_settings);
        OnPropertyChanged(nameof(ShouldShowSessionSurfaces));
        OnPropertyChanged(nameof(IsProtectedPersonalMode));
        OnPropertyChanged(nameof(IsFlexiblePersonalMode));
        _settingsLastWriteUtc = GetSettingsLastWriteUtc();
        _pendingApplyAfterUtc = settings.PendingChange?.ApplyAfterUtc;
        UsageLedger latestLedger = await LoadUsageAsync();
        _engine = new SessionEngine(settings, latestLedger, DateTimeOffset.Now);
        bool enteredFlexiblePersonal = IsFlexiblePersonalMode && !wasFlexiblePersonal;
        if (enteredFlexiblePersonal)
        {
            _flexibleSessionBaselineSeconds = latestLedger.UsedSeconds;
        }
        if (wasActive && !enteredFlexiblePersonal)
        {
            _engine.StartOrResume(DateTimeOffset.Now);
        }

        _tickWatch.Restart();
        RefreshSnapshot(notifyStateChange: true);
        await SaveAsync();
    }

    public async Task SwitchToUserSettingsStoreAsync()
    {
        _guardianUsageSid = null;
        _settingsStore = new JsonSettingsStore();
        await ReloadSettingsAsync();
    }

    public async Task ReloadUsageAfterClearAsync()
    {
        if (_settings is null)
        {
            return;
        }

        bool wasActive = IsActive;
        UsageLedger ledger = await LoadUsageAsync();
        if (ledger.ActiveFocusSessionId is null)
        {
            _focusGoal = null;
        }
        _engine = new SessionEngine(_settings, ledger, DateTimeOffset.Now);
        if (wasActive || _settings.Mode == UsageMode.Insights)
        {
            _engine.StartOrResume(DateTimeOffset.Now);
        }

        _uncommittedSeconds = 0;
        _secondsSinceSave = 0;
        _tickWatch.Restart();
        RefreshSnapshot(notifyStateChange: true);
    }

    public async Task ClearClockAnomalyAsync()
    {
        await _usageStore.ClearClockAnomalyAsync(
            DateTimeOffset.Now,
            WindowsMonotonicClock.Uptime,
            WindowsMonotonicClock.GetBootId());
        await ReloadUsageAfterClearAsync();
    }

    private async Task<UsageLedger> LoadUsageAsync()
    {
        UsageLedger ledger;
        try { ledger = await _usageStore.LoadAsync(); }
        catch (Exception exception) when (_guardianUsageSid is not null &&
            exception is IOException or InvalidDataException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            ledger = new UsageLedger();
        }

        if (_guardianUsageSid is { } sid) GuardianUsageStateStore.Apply(GuardianUsageStateStore.Load(sid), ledger);
        return ledger;
    }

    private async Task SaveUsageAsync(UsageLedger ledger)
    {
        if (_guardianUsageSid is not null && !await ProtectionPolicyChannel.SaveUsageStateAsync(ledger))
            throw new IOException("Guardian could not save the protected usage state.");

        await _usageStore.SaveAsync(ledger);
    }

    private void CommitPendingActiveTime()
    {
        if (_engine is null)
        {
            return;
        }

        TimeSpan elapsed = _tickWatch.Elapsed;
        _tickWatch.Restart();
        if (_usageSuspendedForAdministration)
        {
            _uncommittedSeconds = 0;
            return;
        }

        _uncommittedSeconds += elapsed.TotalSeconds;
        long wholeSeconds = (long)Math.Floor(_uncommittedSeconds);
        _uncommittedSeconds -= wholeSeconds;
        if (wholeSeconds > 0)
        {
            long activeSeconds = _engine.Accrue(TimeSpan.FromSeconds(wholeSeconds), DateTimeOffset.Now);
            AccrueFocus(activeSeconds);
        }
    }

    private void AccrueFocus(long activeSeconds)
    {
        if (_engine is null || _focusGoal is null || activeSeconds <= 0) return;
        _focusGoal.Accrue(activeSeconds);
        if (_engine.Ledger.ActiveFocusSessionId is not null)
        {
            _engine.Ledger.ActiveFocusElapsedSeconds = _focusGoal.ElapsedSeconds;
        }
    }

    private void ClearPersistedFocus()
    {
        if (_engine is null) return;
        _engine.Ledger.ActiveFocusSessionId = null;
        _engine.Ledger.ActiveFocusTargetSeconds = 0;
        _engine.Ledger.ActiveFocusElapsedSeconds = 0;
    }

    private bool TryCompleteFocus()
    {
        if (_engine is null || _focusGoal?.CompleteIfReached() != true) return false;
        string outcomeSource = _engine.Ledger.ActiveFocusSessionId?.ToString("N") ?? $"focus-{_engine.Ledger.LocalDay:yyyyMMdd}";
        if (_focusGoal.DurationSeconds >= RhythmStreakAnalyzer.MinimumCountedFocusSessionMinutes * 60L)
        {
            _engine.Ledger.FocusSessionCount++;
        }
        _engine.Ledger.FocusCompletedSeconds += _focusGoal.DurationSeconds;
        _focusClosure = new FocusSessionClosure(true, _focusGoal.ElapsedSeconds, _focusGoal.DurationSeconds, FocusIntention);
        ClearPersistedFocus();
        _engine.EndSession(DateTimeOffset.Now);
        SetOutcomeOnce(SessionOutcomeResolver.Resolve(
            outcomeSource,
            focusCompleted: true,
            focusEndedEarly: false,
            _engine.Ledger.State,
            applicationLimitReached: _applicationLimitReachedThisTick,
            outsideScheduleIsPlanEnd: !IsClockRollbackDetected));
        return true;
    }

    private void SetOutcomeOnce(SessionOutcome outcome)
    {
        if (_handledOutcomeIds.Add(outcome.EventId))
        {
            _sessionOutcome = outcome;
        }
    }

    public string RotatingThought => LocalizationService.Get($"Thought{(DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 30) % 4}");

    private void RefreshSnapshot(bool notifyStateChange)
    {
        if (_engine is null)
        {
            return;
        }

        SessionState previousState = _snapshot?.State ?? _engine.Ledger.State;
        _snapshot = _engine.GetSnapshot(DateTimeOffset.Now);

        OnPropertyChanged(nameof(RotatingThought));
        OnPropertyChanged(nameof(State));
        OnPropertyChanged(nameof(IsActive));
        OnPropertyChanged(nameof(IsRemotelyLocked));
        OnPropertyChanged(nameof(CanUnlockLocally));
        OnPropertyChanged(nameof(ShowTimerCard));
        OnPropertyChanged(nameof(CanStartOrResume));
        OnPropertyChanged(nameof(CanEndSession));
        OnPropertyChanged(nameof(HasFocusSession));
        OnPropertyChanged(nameof(HasFocusClosure));
        OnPropertyChanged(nameof(CanContinueAfterFocus));
        OnPropertyChanged(nameof(IsBlocked));
        OnPropertyChanged(nameof(CanRequestExtraTime));
        OnPropertyChanged(nameof(CanPlanTomorrow));
        OnPropertyChanged(nameof(IsOutsideSchedule));
        OnPropertyChanged(nameof(IsClockRollbackDetected));
        OnPropertyChanged(nameof(IsRegularOutsideSchedule));
        OnPropertyChanged(nameof(HasCountdown));
        OnPropertyChanged(nameof(TimeMetricLabel));
        OnPropertyChanged(nameof(TimeMetricLabelShort));
        OnPropertyChanged(nameof(BlockedReasonText));
        OnPropertyChanged(nameof(HasBlockedReason));
        OnPropertyChanged(nameof(StateLabel));
        OnPropertyChanged(nameof(Headline));
        OnPropertyChanged(nameof(Description));
        OnPropertyChanged(nameof(StatusExplanationText));
        OnPropertyChanged(nameof(FocusClosureTitle));
        OnPropertyChanged(nameof(FocusClosureSummary));
        OnPropertyChanged(nameof(FocusClosureGoalProgress));
        OnPropertyChanged(nameof(CurrentOutcome));
        OnPropertyChanged(nameof(RemainingText));
        OnPropertyChanged(nameof(UsedText));
        OnPropertyChanged(nameof(LimitText));
        OnPropertyChanged(nameof(UsedDisplayText));
        OnPropertyChanged(nameof(LimitDisplayText));
        OnPropertyChanged(nameof(PrimaryActionText));
        OnPropertyChanged(nameof(PauseDurationText));
        OnPropertyChanged(nameof(UsagePercent));

        if (notifyStateChange && previousState != _snapshot.State)
        {
            SessionStateChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private static ControlSettings CreateFailClosedSettings()
    {
        ControlSettings settings = new()
        {
            SetupCompleted = true,
            Mode = UsageMode.Family,
            DefaultDailyLimitMinutes = 0
        };
        foreach (DaySchedule day in settings.Schedule)
        {
            day.IsEnabled = false;
            day.DailyLimitMinutes = 0;
        }
        return settings;
    }

    private long FocusRemainingSeconds()
    {
        if (_focusGoal is null)
        {
            return 0;
        }

        long focusRemaining = _focusGoal.RemainingSeconds();
        if (IsFlexiblePersonalMode || _snapshot is null)
        {
            return focusRemaining;
        }

        return Math.Min(focusRemaining, Math.Max(0, _snapshot.RemainingSeconds));
    }

    private static string FormatClock(long seconds)
    {
        TimeSpan time = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return time.TotalHours >= 1
            ? $"{(int)time.TotalHours:00}:{time.Minutes:00}:{time.Seconds:00}"
            : $"{time.Minutes:00}:{time.Seconds:00}";
    }

    private static string FormatDuration(long seconds)
    {
        TimeSpan time = TimeSpan.FromSeconds(Math.Max(0, seconds));
        int hours = (int)time.TotalHours;
        string hour = LocalizationService.CurrentLanguage == LanguagePreference.English ? "hr" : "sa";
        string minute = LocalizationService.Get("MinuteShort");
        return hours > 0 ? $"{hours} {hour} {time.Minutes} {minute}" : $"{time.Minutes} {minute}";
    }

    private DateTime GetSettingsLastWriteUtc()
    {
        try
        {
            return File.GetLastWriteTimeUtc(_settingsStore.FilePath);
        }
        catch
        {
            return DateTime.MinValue;
        }
    }
}
