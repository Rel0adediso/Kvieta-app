using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text;
using System.Runtime.InteropServices;
using System.Globalization;
using Kvieta.Core.Models;
using Kvieta.Core.Services;
using Kvieta.App.Services;

namespace Kvieta.App.ViewModels;

public enum RhythmFirstStepAction
{
    None,
    EnableMeasurement,
    StartFocus,
    ReviewPlan,
    ReviewSummary,
    RetryData
}

public sealed partial class MainViewModel : ObservableObject
{
    private static readonly JsonSerializerOptions IndentedJsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };
    private static readonly JsonSerializerOptions ComparableJsonOptions = new()
    {
        Converters = { new JsonStringEnumConverter() }
    };
    private static readonly string DefaultSettingsPath = new JsonSettingsStore().FilePath;
    private readonly JsonSettingsStore _settingsStore;
    private readonly JsonUsageStore _usageStore;
    private DispatcherTimer? _updateCheckTimer;
    private ControlSettings _settings = new();
    private int _selectedPageIndex;
    private string _deviceName = string.Empty;
    private int _defaultDailyLimitMinutes;
    private string _limitAction = "Windows'u kilitle";
    private string _themeMode = "Sistem";
    private string _languageMode = "Türkçe";
    private bool _animationsEnabled = true;
    private bool _startWithWindows;
    private bool _awarenessTrackingEnabled;
    private bool _strictPersonalMode;
    private PersonalProtectionLevel _personalProtectionLevel = PersonalProtectionLevel.Balanced;
    private string _reductionGoal = "Hedef yok";
    private string _retentionPeriod = "90 gün";
    private UsageMode _usageMode = UsageMode.Family;
    private string _changeDelay = "1 saat";
    private bool _isSidebarExpanded = true;
    private bool _isRhythmBaselineReady;
    private bool _isRhythmGoalMet;
    private string _statusMessage = "Hazır";
    private AppRuleRow? _selectedAppRule;
    private int _usedTodayMinutes;
    private UsageLedger? _lastUsageLedger;
    private string _selectedHistoryDaySummaryText = "—";
    private AdminCredential? _stagedAdminCredential;
    private List<RecoveryCodeRecord>? _stagedRecoveryCodes;
    private string _dailyRhythmGoal = "25 dk odak";
    private string _selectedRhythmDayText = "—";
    private int? _suggestedReductionPercent;
    private bool _usageReadFailed;
    private string? _usageReadFailureMessage;
    private bool _localWriteFailed;
    private string? _localWriteFailureMessage;
    private AppCategoryUsageRow? _selectedApplicationCategory;
    private bool _isPhonePaired;
    private string? _pairedPhoneName;
    private string _phoneCompanionStatusText = "Kvieta Mobil'e Bağla";
    private string _phoneCompanionBadgeText = "Bağla";
    private string _phoneCompanionStatusDetail = "";

    public MainViewModel(JsonSettingsStore? settingsStore = null, JsonUsageStore? usageStore = null)
    {
        _settingsStore = settingsStore ?? new JsonSettingsStore();
        _usageStore = usageStore ?? new JsonUsageStore();
        DashboardEndpoint.GlobalStoreChanged += () =>
        {
            var app = System.Windows.Application.Current;
            if (app?.Dispatcher is not null && !app.Dispatcher.HasShutdownStarted)
            {
                app.Dispatcher.InvokeAsync(RefreshPhoneCompanionState);
            }
            else
            {
                RefreshPhoneCompanionState();
            }
        };
        RefreshPhoneCompanionState();
    }

    public ObservableCollection<DayScheduleRow> ScheduleRows { get; } = [];
    public ObservableCollection<TemporaryAllowanceRow> TemporaryAllowances { get; } = [];
    public ObservableCollection<AppRuleRow> AppRules { get; } = [];
    public ObservableCollection<string> BlockedWebDomains { get; } = [];
    public ObservableCollection<string> LimitActions { get; } = [];
    public ObservableCollection<string> ThemeModes { get; } = [];
    public IReadOnlyList<string> LanguageModes { get; } = ["Türkçe", "English"];
    public ObservableCollection<string> ChangeDelayOptions { get; } = [];
    public ObservableCollection<string> ReductionGoalOptions { get; } = [];
    public ObservableCollection<string> DailyRhythmGoalOptions { get; } = [];
    public ObservableCollection<string> RetentionOptions { get; } = [];
    public ObservableCollection<UsageHistoryDayRow> HistoryDays { get; } = [];
    public ObservableCollection<AppUsageHistoryRow> TodayApplications { get; } = [];
    public IEnumerable<AppUsageHistoryRow> TopTodayApplications => TodayApplications.Take(3);
    public ObservableCollection<AppUsageHistoryRow> HistoryApplications { get; } = [];
    public ObservableCollection<AppUsageHistoryRow> HistoryAllApplications { get; } = [];
    public ObservableCollection<AppCategoryUsageRow> ApplicationCategories { get; } = [];
    public ObservableCollection<AppUsageHistoryRow> FilteredApplications { get; } = [];
    public ObservableCollection<UsageHistoryEventRow> HistoryEvents { get; } = [];
    public ObservableCollection<RhythmDayRow> RhythmDays { get; } = [];

    public AppCategoryUsageRow? SelectedApplicationCategory
    {
        get => _selectedApplicationCategory;
        set
        {
            if (SetProperty(ref _selectedApplicationCategory, value))
            {
                RefreshFilteredApplications();
                OnPropertyChanged(nameof(SelectedApplicationCategoryName));
            }
        }
    }

    public string SelectedApplicationCategoryName => SelectedApplicationCategory?.Name ?? L("Uygulamalar", "Applications");
    public string ApplicationTopCategoryName { get; private set; } = "—";
    public string ApplicationTopCategoryUsageText { get; private set; } = "—";
    public string ApplicationMostUsedName { get; private set; } = "—";
    public string ApplicationMostUsedUsageText { get; private set; } = "—";
    public string ApplicationRisingName { get; private set; } = "—";
    public string ApplicationRisingChangeText { get; private set; } = "—";
    public bool HasApplicationUsage => HistoryAllApplications.Count > 0;
    public bool HasNoApplicationUsage => !HasApplicationUsage;

    public int SelectedPageIndex
    {
        get => _selectedPageIndex;
        set
        {
            if (SetProperty(ref _selectedPageIndex, !HasScheduledPlan && value == 1 ? 0 : value))
                OnPropertyChanged(nameof(SelectedNavigationIndex));
        }
    }

    // Keep page identities stable for guides and internal links; History belongs to Today.
    public int SelectedNavigationIndex
    {
        get => SelectedPageIndex switch { 2 => 1, 1 => 2, 4 => 3, _ => 0 };
        set
        {
            if (value is < 0 or > 3) return;
            SelectedPageIndex = value switch { 1 => 2, 2 => 1, 3 => 4, _ => 0 };
            OnPropertyChanged(nameof(SelectedNavigationIndex));
        }
    }

    public bool IsPhonePaired
    {
        get => _isPhonePaired;
        private set
        {
            if (SetProperty(ref _isPhonePaired, value))
            {
                OnPropertyChanged(nameof(IsPhoneUnpaired));
                OnPropertyChanged(nameof(PhoneCompanionCardTitle));
                OnPropertyChanged(nameof(PhoneCompanionCardDescription));
                OnPropertyChanged(nameof(PhoneCompanionCardButtonText));
                OnPropertyChanged(nameof(PhoneCompanionSidebarTooltip));
            }
        }
    }

    public bool IsPhoneUnpaired => !IsPhonePaired;

    public string? PairedPhoneName
    {
        get => _pairedPhoneName;
        private set
        {
            if (SetProperty(ref _pairedPhoneName, value))
            {
                OnPropertyChanged(nameof(PhoneCompanionSidebarTooltip));
            }
        }
    }

    public string PhoneCompanionStatusText
    {
        get => _phoneCompanionStatusText;
        private set => SetProperty(ref _phoneCompanionStatusText, value);
    }

    public string PhoneCompanionBadgeText
    {
        get => _phoneCompanionBadgeText;
        private set => SetProperty(ref _phoneCompanionBadgeText, value);
    }

    public string PhoneCompanionStatusDetail
    {
        get => _phoneCompanionStatusDetail;
        private set => SetProperty(ref _phoneCompanionStatusDetail, value);
    }

    public string PhoneCompanionCardTitle => IsPhonePaired
        ? L("Kvieta Mobil Aktif", "Kvieta Mobile Active")
        : L("Kvieta Mobil ile Kontrolü Yanına Al", "Take Control With You: Kvieta Mobile");

    public string PhoneCompanionCardDescription => IsPhonePaired
        ? L("Kullanım özetleri ve uzaktan kilit senkronize ediliyor.", "Usage summaries and remote lock are synchronized.")
        : L("Telefonundan kullanım sürelerini takip et, ek süre taleplerini anında yanıtla ve bilgisayarı uzaktan kilitle.", "Track usage times from your phone, answer extra-time requests instantly, and remotely lock the computer.");

    public string PhoneCompanionCardButtonText => IsPhonePaired
        ? L("Yönet / Yeni Cihaz", "Manage / Pair New")
        : L("Kvieta Mobil'e Bağla", "Connect Kvieta Mobile");

    public string PhoneCompanionSidebarTooltip => IsPhonePaired
        ? $"{PhoneCompanionStatusText} · {PhoneCompanionBadgeText}"
        : L("Kvieta Mobil'e Bağla (QR)", "Connect Kvieta Mobile (QR)");

    public void RefreshPhoneCompanionState()
    {
        try
        {
            DashboardStore? store = DashboardRelay.Load(DashboardRelay.StorePath);
            bool paired = store?.Phone is not null;
            string? name = store?.Phone?.Name;

            IsPhonePaired = paired;
            PairedPhoneName = name;
            if (paired)
            {
                PhoneCompanionStatusText = string.IsNullOrWhiteSpace(name)
                    ? L("Kvieta Mobil", "Kvieta Mobile")
                    : name;
                PhoneCompanionBadgeText = L("Bağlı ✓", "Connected ✓");
                PhoneCompanionStatusDetail = L("Kullanım özetleri ve uzaktan kilit senkronize ediliyor.", "Usage summaries and remote lock synchronized.");
            }
            else
            {
                PhoneCompanionStatusText = L("Kvieta Mobil'e Bağla", "Connect Kvieta Mobile");
                PhoneCompanionBadgeText = L("Bağla", "Connect");
                PhoneCompanionStatusDetail = L("Telefonundan takip et ve uzaktan kilitle.", "Follow from phone and lock remotely.");
            }
        }
        catch
        {
            IsPhonePaired = false;
            PairedPhoneName = null;
            PhoneCompanionStatusText = L("Kvieta Mobil'e Bağla", "Connect Kvieta Mobile");
            PhoneCompanionBadgeText = L("Bağla", "Connect");
            PhoneCompanionStatusDetail = string.Empty;
        }

        OnPropertyChanged(nameof(PhoneCompanionCardTitle));
        OnPropertyChanged(nameof(PhoneCompanionCardDescription));
        OnPropertyChanged(nameof(PhoneCompanionCardButtonText));
        OnPropertyChanged(nameof(PhoneCompanionSidebarTooltip));
    }

    public string DeviceName
    {
        get => _deviceName;
        set => SetProperty(ref _deviceName, value);
    }

    public int DefaultDailyLimitMinutes
    {
        get => _defaultDailyLimitMinutes;
        set
        {
            if (SetProperty(ref _defaultDailyLimitMinutes, Math.Clamp(value, 0, 1440)))
            {
                RefreshOverview();
            }
        }
    }

    public string LimitAction
    {
        get => _limitAction;
        set => SetProperty(ref _limitAction, value);
    }

    public string ThemeMode
    {
        get => _themeMode;
        set => SetProperty(ref _themeMode, value);
    }

    public string LanguageMode
    {
        get => _languageMode;
        set => SetProperty(ref _languageMode, value);
    }

    public bool IsSidebarExpanded
    {
        get => _isSidebarExpanded;
        set => SetProperty(ref _isSidebarExpanded, value);
    }

    public bool StartWithWindows
    {
        get => _startWithWindows;
        set => SetProperty(ref _startWithWindows, value);
    }

    public bool AnimationsEnabled
    {
        get => _animationsEnabled;
        set => SetProperty(ref _animationsEnabled, value);
    }

    public bool AwarenessTrackingEnabled
    {
        get => _awarenessTrackingEnabled;
        set => SetProperty(ref _awarenessTrackingEnabled, value);
    }

    public bool StrictPersonalMode
    {
        get => _strictPersonalMode;
        set => SetProperty(ref _strictPersonalMode, value);
    }

    public PersonalProtectionLevel PersonalProtectionLevel
    {
        get => _personalProtectionLevel;
        private set
        {
            if (SetProperty(ref _personalProtectionLevel, value))
            {
                StrictPersonalMode = value != PersonalProtectionLevel.Flexible;
                OnPropertyChanged(nameof(UsageModeText));
                OnPropertyChanged(nameof(IsGuardianRequired));
                OnPropertyChanged(nameof(IsFlexiblePersonalMode));
                OnPropertyChanged(nameof(HasScheduledPlan));
                OnPropertyChanged(nameof(HasPersonalChangeDelay));
                OnPropertyChanged(nameof(TodayDescriptionText));
                if (!HasScheduledPlan && SelectedPageIndex == 1)
                {
                    SelectedPageIndex = 0;
                }
            }
        }
    }

    public string ReductionGoal
    {
        get => _reductionGoal;
        set
        {
            if (SetProperty(ref _reductionGoal, value) && _lastUsageLedger is not null)
            {
                BuildRhythm(_lastUsageLedger);
            }
        }
    }

    public string RetentionPeriod
    {
        get => _retentionPeriod;
        set => SetProperty(ref _retentionPeriod, value);
    }

    public UsageMode SelectedUsageMode
    {
        get => _usageMode;
        private set
        {
            if (SetProperty(ref _usageMode, value))
            {
                OnPropertyChanged(nameof(UsageModeText));
                OnPropertyChanged(nameof(IsPersonalMode));
                OnPropertyChanged(nameof(IsFamilyMode));
                OnPropertyChanged(nameof(IsInsightsMode));
                OnPropertyChanged(nameof(IsGuardianRequired));
                OnPropertyChanged(nameof(HasRestrictions));
                OnPropertyChanged(nameof(IsFlexiblePersonalMode));
                OnPropertyChanged(nameof(HasScheduledPlan));
                OnPropertyChanged(nameof(HasPersonalChangeDelay));
                OnPropertyChanged(nameof(TodayDescriptionText));
                OnPropertyChanged(nameof(RhythmPlanMetricLabel));
                RefreshDailyRhythmGoalOptions();
                if (value == UsageMode.Insights && SelectedPageIndex == 1)
                {
                    SelectedPageIndex = 0;
                }
            }
        }
    }

    public string UsageModeText => SelectedUsageMode == UsageMode.Personal
        ? $"{ModeDisplayName(SelectedUsageMode)} · {PersonalLevelDisplayName(PersonalProtectionLevel)}"
        : ModeDisplayName(SelectedUsageMode);
    public string BuildInformationText =>
        $"Kvieta {BuildInfo.DisplayVersion} · {LocalizationService.Get(BuildInfo.IsDevelopmentBuild ? "DevelopmentTestBuild" : "PublicReleaseBuild")} · {BuildInfo.DisplayRevision}";
    public string InstallationInformationText
    {
        get
        {
            ProtectionInstallationIdentity identity = ProtectionServiceManager.GetInstallationIdentity();
            if (!identity.InstallerManaged)
            {
                return L("Windows Installer kaydı yok", "No Windows Installer registration");
            }

            string release = identity.ReleaseLabel is { Length: > 0 } releaseLabel
                ? BuildInfo.ToDisplayReleaseName(releaseLabel)
                : identity.RegisteredVersion?.ToString(3) ?? "unknown";
            string guardian = identity.InstalledBinaryVersion?.ToString(3) ?? "unknown";
            string compatibility = identity.Compatibility switch
            {
                ProtectionVersionCompatibility.Compatible => L("eşleşiyor", "matched"),
                ProtectionVersionCompatibility.Mismatch => L("sürüm uyuşmazlığı", "version mismatch"),
                _ => L("doğrulanamadı", "unverified")
            };
            return $"Installer {release} · Guardian {guardian} · {compatibility}";
        }
    }

    private bool _isCheckingForUpdates;
    public bool IsCheckingForUpdates
    {
        get => _isCheckingForUpdates;
        private set => SetProperty(ref _isCheckingForUpdates, value);
    }

    private bool _isUpdateAvailable;
    private bool _isGuardianUpdateAvailable;
    public bool IsGuardianUpdateAvailable
    {
        get => _isGuardianUpdateAvailable;
        private set
        {
            if (SetProperty(ref _isGuardianUpdateAvailable, value))
                OnPropertyChanged(nameof(UpdateBadgeText));
        }
    }

    public bool IsUpdateAvailable
    {
        get => _isUpdateAvailable;
        private set
        {
            if (SetProperty(ref _isUpdateAvailable, value))
            {
                OnPropertyChanged(nameof(UpdateBadgeText));
            }
        }
    }

    private string? _latestVersionLabel;
    public string? LatestVersionLabel
    {
        get => _latestVersionLabel;
        private set => SetProperty(ref _latestVersionLabel, value);
    }

    private string? _updateReleaseUrl;
    public string? UpdateReleaseUrl
    {
        get => _updateReleaseUrl;
        private set => SetProperty(ref _updateReleaseUrl, value);
    }

    private string? _updateDownloadUrl;
    public string? UpdateDownloadUrl
    {
        get => _updateDownloadUrl;
        private set
        {
            if (SetProperty(ref _updateDownloadUrl, value)) OnPropertyChanged(nameof(UpdateBadgeText));
        }
    }

    private string _updateStatusText = string.Empty;
    public string UpdateStatusText
    {
        get => string.IsNullOrWhiteSpace(_updateStatusText)
            ? L("Güncellemeleri denetle", "Check for updates")
            : _updateStatusText;
        private set => SetProperty(ref _updateStatusText, value);
    }

    private bool _isDownloadingUpdate;
    public bool IsDownloadingUpdate
    {
        get => _isDownloadingUpdate;
        private set
        {
            if (SetProperty(ref _isDownloadingUpdate, value))
            {
                OnPropertyChanged(nameof(UpdateBadgeText));
            }
        }
    }

    private double _updateDownloadPercent;
    public double UpdateDownloadPercent
    {
        get => _updateDownloadPercent;
        private set
        {
            if (SetProperty(ref _updateDownloadPercent, value))
            {
                OnPropertyChanged(nameof(UpdateBadgeText));
            }
        }
    }

    private string? _downloadedInstallerPath;
    private StableUpdatePackage? _stablePackage;
    public string? DownloadedInstallerPath
    {
        get => _downloadedInstallerPath;
        private set
        {
            if (SetProperty(ref _downloadedInstallerPath, value))
            {
                OnPropertyChanged(nameof(IsUpdateReadyToInstall));
                OnPropertyChanged(nameof(UpdateBadgeText));
            }
        }
    }

    public bool IsUpdateReadyToInstall => !string.IsNullOrWhiteSpace(DownloadedInstallerPath) && File.Exists(DownloadedInstallerPath);

    public string UpdateBadgeText
    {
        get
        {
            if (IsGuardianUpdateAvailable) return L("İndirme sayfasını aç", "Open download page");
            if (IsDownloadingUpdate)
            {
                return string.Format(L("İndiriliyor... %{0:F0}", "Downloading... {0:F0}%"), UpdateDownloadPercent);
            }
            if (IsUpdateReadyToInstall)
            {
                return L("Güncellemeyi yükle", "Install update");
            }
            if (IsUpdateAvailable)
            {
                return string.Format(UpdateCheckService.IsOfficialDownloadUrl(UpdateDownloadUrl)
                    ? L("Yeni sürüm: {0} · İndir", "New version: {0} · Download")
                    : L("Yeni sürüm: {0} · İndirme sayfasını aç", "New version: {0} · Open download page"), LatestVersionLabel ?? "Update");
            }
            return string.Empty;
        }
    }

    public async Task StartOrApplyUpdateAsync()
    {
        if (IsGuardianUpdateAvailable && UpdateReleaseUrl is { } guardianRelease && UpdateCheckService.IsOfficialReleaseUrl(guardianRelease))
        {
            try { Process.Start(new ProcessStartInfo(guardianRelease) { UseShellExecute = true }); }
            catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                StatusMessage = L("İndirme sayfası açılamadı.", "Could not open the download page.");
            }
            return;
        }
        if (IsCheckingForUpdates || IsDownloadingUpdate || !IsUpdateAvailable) return;
        if (IsUpdateReadyToInstall && !string.IsNullOrWhiteSpace(DownloadedInstallerPath))
        {
            if (!UpdateCheckService.ApplyUpdate(DownloadedInstallerPath, _stablePackage))
                StatusMessage = L("Güncelleme doğrulanamadı veya başlatılamadı.", "The update could not be verified or started.");
            return;
        }

        if (string.IsNullOrWhiteSpace(UpdateDownloadUrl))
        {
            return;
        }

        // If not a direct binary, open web page
        if (!UpdateCheckService.IsOfficialDownloadUrl(UpdateDownloadUrl))
        {
            try
            {
                if (UpdateCheckService.IsOfficialReleaseUrl(UpdateReleaseUrl))
                    Process.Start(new ProcessStartInfo(UpdateReleaseUrl!) { UseShellExecute = true });
            }
            catch { }
            return;
        }

        await DownloadAvailableUpdateAsync();
    }

    private async Task DownloadAvailableUpdateAsync()
    {
        string? downloadUrl = UpdateDownloadUrl;
        if (IsCheckingForUpdates || IsDownloadingUpdate || !IsUpdateAvailable ||
            IsUpdateReadyToInstall || !UpdateCheckService.IsOfficialDownloadUrl(downloadUrl)) return;

        IsDownloadingUpdate = true;
        UpdateDownloadPercent = 0;
        try
        {
            var progress = new Progress<double>(percent => UpdateDownloadPercent = percent);
            string? localFile = _stablePackage is { } stablePackage
                ? await UpdateCheckService.DownloadStableAsync(stablePackage, progress).ConfigureAwait(true)
                : await UpdateCheckService.DownloadUpdateAsync(downloadUrl!, progress).ConfigureAwait(true);
            DownloadedInstallerPath = localFile;
        }
        catch (Exception ex)
        {
            StatusMessage = $"{L("Güncelleme indirilemedi", "Update download failed")}: {ex.Message}";
        }
        finally
        {
            IsDownloadingUpdate = false;
        }
    }

    public string LocalDataHealthText =>
        _usageReadFailed
            ? L("Okunamadı", "Unreadable")
            : _settingsStore.LastLoadRecoveredFromBackup || _usageStore.LastLoadRecoveredFromBackup
            ? L("Yedekten kurtarıldı", "Recovered from backup")
            : _settingsStore.LastLoadMigrated || _usageStore.LastLoadMigrated
                ? L("Taşındı ve doğrulandı", "Migrated and verified")
                : L("Doğrulandı", "Verified");
    public string MeasurementHealthText => _usageReadFailed
        ? L("Hata", "Error")
        : !AwarenessTrackingEnabled
            ? L("Kullanıcı tarafından kapalı", "Disabled by user")
            : _lastUsageLedger is null || !_lastUsageLedger.AwarenessMeasurementAvailable
                ? L("İlk ölçüm bekleniyor", "Waiting for first measurement")
                : DateTimeOffset.UtcNow - _lastUsageLedger.LastUpdatedUtc > TimeSpan.FromHours(24)
                    ? L("Güncel değil", "Not current")
                    : L("Çalışıyor", "Working");
    public string MeasurementHealthDetailText => _usageReadFailed
        ? _usageReadFailureMessage ?? L("Yerel kullanım verisi okunamadı.", "Local usage data could not be read.")
        : !AwarenessTrackingEnabled
            ? L("Ölçüm isteğe bağlı olarak kapatıldı; plan ve koruma çalışmaya devam eder.", "Measurement was disabled by choice; plans and protection keep working.")
            : _lastUsageLedger is null || !_lastUsageLedger.AwarenessMeasurementAvailable
                ? L("Henüz yerel gözlem kaydı oluşmadı.", "No local observation has been recorded yet.")
                : string.Format(L("Son ölçüm: {0:g}", "Last measurement: {0:g}"), _lastUsageLedger.LastUpdatedUtc.ToLocalTime());
    public string LocalSaveHealthText => _localWriteFailed
        ? L("Kaydetme hatası", "Save error")
        : _usageReadFailed
            ? L("Okuma hatası", "Read error")
            : _settingsStore.LastLoadRecoveredFromBackup || _usageStore.LastLoadRecoveredFromBackup
                ? L("Yedekten kurtarıldı", "Recovered from backup")
                : _lastUsageLedger is null || _lastUsageLedger.LastUpdatedUtc == DateTimeOffset.MinValue
                    ? L("Henüz kayıt yok", "Not saved yet")
                    : DateTimeOffset.UtcNow - _lastUsageLedger.LastUpdatedUtc > TimeSpan.FromHours(24)
                        ? L("Eski kayıt", "Stale save")
                        : L("Yerelde kayıtlı", "Saved locally");
    public string LocalSaveHealthDetailText => _localWriteFailed
        ? _localWriteFailureMessage ?? L("Son yerel yazma tamamlanamadı.", "The latest local write did not complete.")
        : _usageReadFailed
            ? _usageReadFailureMessage ?? L("Yerel veri okunamadı.", "Local data could not be read.")
            : _lastUsageLedger is null || _lastUsageLedger.LastUpdatedUtc == DateTimeOffset.MinValue
                ? L("İlk kullanım kaydı bekleniyor.", "Waiting for the first usage save.")
                : string.Format(L("Son yerel kayıt: {0:g}", "Latest local save: {0:g}"), _lastUsageLedger.LastUpdatedUtc.ToLocalTime());
    public bool IsPersonalMode => SelectedUsageMode == UsageMode.Personal;
    public bool IsFamilyMode => SelectedUsageMode == UsageMode.Family;
    public bool IsInsightsMode => SelectedUsageMode == UsageMode.Insights;
    public bool IsFlexiblePersonalMode =>
        IsPersonalMode && PersonalProtectionLevel == PersonalProtectionLevel.Flexible;
    public bool IsGuardianRequired =>
        IsFamilyMode ||
        IsPersonalMode && PersonalProtectionLevel == PersonalProtectionLevel.Protected;
    public bool HasRestrictions => SelectedUsageMode != UsageMode.Insights;
    public bool HasPersonalChangeDelay => IsPersonalMode && !IsFlexiblePersonalMode;
    public bool HasScheduledPlan => HasRestrictions;
    public string TodayDescriptionText => IsInsightsMode
        ? L("Bugünkü gerçek uygulama kullanımını tek bakışta gör.", "See today's actual application usage at a glance.")
        : IsFlexiblePersonalMode
            ? L("Manuel odak oturumunu istediğin zaman başlat, duraklat veya bitir.", "Start, pause, or end a manual focus session whenever you want.")
            : LocalizationService.Get("TodayDescription");
    public string RhythmPlanMetricLabel => LocalizationService.Get(IsInsightsMode ? "RhythmObservedDays" : "RhythmPlanAligned");

    public string ChangeDelay
    {
        get => _changeDelay;
        set => SetProperty(ref _changeDelay, value);
    }

    public string StatusMessage
    {
        get => _statusMessage;
        set
        {
            if (SetProperty(ref _statusMessage, value))
            {
                OnPropertyChanged(nameof(HeaderStatusText));
            }
        }
    }

    public AppRuleRow? SelectedAppRule
    {
        get => _selectedAppRule;
        set => SetProperty(ref _selectedAppRule, value);
    }

    public int UsedTodayMinutes
    {
        get => _usedTodayMinutes;
        set
        {
            if (SetProperty(ref _usedTodayMinutes, Math.Max(0, value)))
            {
                RefreshOverview();
            }
        }
    }

    public string UsedTodayText => FormatMinutes(UsedTodayMinutes);
    public string TodayLimitText => IsInsightsMode
        ? L("Sınırsız", "Unlimited")
        : IsFlexiblePersonalMode ? L("Manuel", "Manual") : FormatMinutes(GetTodayLimit());
    public string UsedTodayDisplayText => $"{LocalizationService.Get("Used")}  {UsedTodayText}";
    public string TodayLimitDisplayText => $"{LocalizationService.Get("Total")}  {TodayLimitText}";
    public string RemainingText => IsInsightsMode
        ? L("Sınırsız", "Unlimited")
        : IsFlexiblePersonalMode ? L("Manuel", "Manual") : FormatMinutes(Math.Max(0, GetTodayLimit() - UsedTodayMinutes));
    public double UsagePercent => IsInsightsMode || IsFlexiblePersonalMode || GetTodayLimit() == 0
        ? 0
        : Math.Clamp((double)UsedTodayMinutes / GetTodayLimit() * 100, 0, 100);
    public int BlockedAppCount => AppRules.Count(rule => rule.ToModel().Mode == AppRuleMode.Blocked);
    public int RuleCount => AppRules.Count;
    public bool HasNoAppRules => AppRules.Count == 0;

    private bool _webGuardEnabled;
    public bool WebGuardEnabled
    {
        get => _webGuardEnabled;
        set
        {
            if (SetProperty(ref _webGuardEnabled, value))
            {
                OnPropertyChanged(nameof(HasWebRestrictions));
                OnPropertyChanged(nameof(BlockedWebDomainCount));
            }
        }
    }

    private bool _safeSearchEnforced;
    public bool SafeSearchEnforced
    {
        get => _safeSearchEnforced;
        set
        {
            if (SetProperty(ref _safeSearchEnforced, value))
            {
                if (value && !WebGuardEnabled)
                {
                    WebGuardEnabled = true;
                }
                OnPropertyChanged(nameof(HasWebRestrictions));
            }
        }
    }

    private bool _blockShortFormVideo;
    public bool BlockShortFormVideo
    {
        get => _blockShortFormVideo;
        set
        {
            if (SetProperty(ref _blockShortFormVideo, value))
            {
                if (value && !WebGuardEnabled)
                {
                    WebGuardEnabled = true;
                }
                OnPropertyChanged(nameof(HasWebRestrictions));
            }
        }
    }

    private string _newBlockedDomain = string.Empty;
    public string NewBlockedDomain
    {
        get => _newBlockedDomain;
        set => SetProperty(ref _newBlockedDomain, value);
    }

    public int BlockedWebDomainCount => BlockedWebDomains.Count;
    public bool HasWebRestrictions => WebGuardEnabled && (BlockedWebDomains.Count > 0 || SafeSearchEnforced || BlockShortFormVideo);

    public void AddBlockedWebDomain(string domain)
    {
        string cleaned = Services.WebGuardService.CleanDomain(domain);
        if (!string.IsNullOrWhiteSpace(cleaned) && !BlockedWebDomains.Contains(cleaned, StringComparer.OrdinalIgnoreCase))
        {
            BlockedWebDomains.Add(cleaned);
            OnPropertyChanged(nameof(BlockedWebDomainCount));
            OnPropertyChanged(nameof(HasWebRestrictions));
        }
    }

    public void RemoveBlockedWebDomain(string domain)
    {
        string cleaned = Services.WebGuardService.CleanDomain(domain);
        string? existing = BlockedWebDomains.FirstOrDefault(d => string.Equals(d, cleaned, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            BlockedWebDomains.Remove(existing);
            OnPropertyChanged(nameof(BlockedWebDomainCount));
            OnPropertyChanged(nameof(HasWebRestrictions));
        }
    }
    public string CurrentWindowStatus { get; private set; } = "Program yükleniyor…";
    public string CurrentStatusExplanation { get; private set; } = "—";
    public string SettingsPath => _settingsStore.FilePath;
    public bool HasAdminPin => (_stagedAdminCredential ?? _settings.AdminPin).IsConfigured;
    public string AdminPinActionText => HasAdminPin ? LocalizationService.Get("ChangePin") : LocalizationService.Get("CreatePin");
    public bool HasPendingChange => _settings.PendingChange is not null;
    public string HeaderStatusText => HasPendingChange
        ? LocalizationService.Get("PendingChangesHeader")
        : StatusMessage;
    public bool AppliedStartWithWindows => _settings.StartWithWindows;
    public string PendingChangeText => _settings.PendingChange is null
        ? string.Empty
        : $"{LocalizationService.Get("PendingChangeUntil")} {_settings.PendingChange.ApplyAfterUtc.ToLocalTime():dd.MM HH:mm}";
    public string PendingApplyTimeText => _settings.PendingChange is null
        ? string.Empty
        : _settings.PendingChange.ApplyAfterUtc.ToLocalTime().ToString("dd.MM · HH:mm");
    public string PendingChangeDetails => BuildPendingChangeDetails();
    public string HistoryWeekTotalText { get; private set; } = "—";
    public string HistoryDailyAverageText { get; private set; } = "—";
    public string HistoryMostUsedAppText { get; private set; } = "—";
    public string TodayChangeText { get; private set; } = "—";
    public string NextPlanText { get; private set; } = "—";
    public string RhythmBaselineText { get; private set; } = "0/7";
    public string RhythmWeekChangeText { get; private set; } = "—";
    public string RhythmPlanAlignedText { get; private set; } = "—";
    public string RhythmReclaimedText { get; private set; } = "—";
    public string RhythmFocusText { get; private set; } = "—";
    public string RhythmInsightText { get; private set; } = "—";
    public string RhythmGoalStatusText { get; private set; } = "—";
    public string RhythmPeakHourText { get; private set; } = "—";
    public string RhythmPeakHourDetailText { get; private set; } = "—";
    public string RhythmWeekPatternText { get; private set; } = "—";
    public string RhythmWeekPatternDetailText { get; private set; } = "—";
    public string RhythmStreakText { get; private set; } = "0";
    public string RhythmBestStreakText { get; private set; } = "0";
    public string RhythmProtectorText { get; private set; } = "0/2";
    public string RhythmTodayProgressText { get; private set; } = "—";
    public string RhythmSuggestionPreviewText { get; private set; } = "—";
    public string RhythmComparisonPeriodText { get; private set; } = "—";
    public string RhythmMetricExplanationText { get; private set; } = "—";
    public string RhythmFirstStepTitle { get; private set; } = "—";
    public string RhythmFirstStepText { get; private set; } = "—";
    public string RhythmFirstStepActionText { get; private set; } = "—";
    public RhythmFirstStepAction RhythmNextAction { get; private set; }
    public bool HasRhythmFirstStep => RhythmNextAction != RhythmFirstStepAction.None;
    public string RhythmWeekSymbolsText { get; private set; } = "—";
    public bool CanApplyRhythmSuggestion { get; private set; }
    public int? RhythmReachedMilestone { get; private set; }
    public string SelectedRhythmDayText
    {
        get => _selectedRhythmDayText;
        private set => SetProperty(ref _selectedRhythmDayText, value);
    }
    public bool HasHistoryApplications => HistoryApplications.Count > 0;
    public bool HasNoHistoryApplications => !HasHistoryApplications;
    public bool HasHistoryEvents => HistoryEvents.Count > 0;
    public bool HasNoHistoryEvents => !HasHistoryEvents;
    public bool HasTodayApplications => TodayApplications.Count > 0;
    public bool HasNoTodayApplications => !HasTodayApplications;
    public string SelectedHistoryDaySummaryText
    {
        get => _selectedHistoryDaySummaryText;
        private set => SetProperty(ref _selectedHistoryDaySummaryText, value);
    }
    public bool IsRhythmBaselineReady => _isRhythmBaselineReady;
    public bool IsRhythmGoalMet => _isRhythmGoalMet;

    public async Task InitializeAsync()
    {
        try
        {
            _settings = await _settingsStore.LoadAsync();
            _stagedAdminCredential = null;
            _stagedRecoveryCodes = null;
            bool settingsRecovered = _settingsStore.LastLoadRecoveredFromBackup;
            DeviceName = _settings.DeviceName is "Kardeş Bilgisayarı" or "Oyun Bilgisayarı" or "Bu Bilgisayar" or "This Computer"
                ? LocalizationService.Get("DefaultDeviceName")
                : _settings.DeviceName;
            DefaultDailyLimitMinutes = _settings.DefaultDailyLimitMinutes;
            LimitAction = ToDisplayAction(_settings.LimitAction);
            ThemeMode = ToDisplayTheme(_settings.Theme);
            LanguageMode = _settings.Language == LanguagePreference.English ? "English" : "Türkçe";
            AnimationsEnabled = MotionService.UserAnimationsEnabled;
            StartWithWindows = _settings.StartWithWindows;
            AwarenessTrackingEnabled = _settings.AwarenessTrackingEnabled;
            StrictPersonalMode = _settings.StrictPersonalMode;
            PersonalProtectionLevel = _settings.PersonalProtectionLevel;
            ReductionGoal = ToDisplayGoal(_settings.WeeklyReductionGoalPercent);
            DailyRhythmGoal = ToDisplayDailyRhythmGoal(_settings.FocusRhythmTargetKind, _settings.FocusRhythmTargetValue);
            RetentionPeriod = ToDisplayRetention(_settings.UsageRetentionDays);
            SelectedUsageMode = _settings.Mode;
            ChangeDelay = ToDisplayDelay(_settings.PersonalChangeDelayMinutes);
            RefreshLocalizedCollections(_settings.LimitAction, _settings.Theme, _settings.WeeklyReductionGoalPercent);
            RefreshRetentionOptions(_settings.UsageRetentionDays);
            NotifyPendingChange();
            OnPropertyChanged(nameof(HasAdminPin));
            OnPropertyChanged(nameof(AdminPinActionText));

            LoadPolicyRows(_settings);
            Services.DopamineTrapWatcher.Instance.UpdateSettings(_settings);

            await ReloadUsageAsync();
            bool usageRecovered = _usageStore.LastLoadRecoveredFromBackup;
            RefreshOverview();
            StatusMessage = _usageReadFailed
                ? $"{L("Kullanım verisi okunamadı", "Usage data could not be read")}: {_usageReadFailureMessage}"
                : settingsRecovered || usageRecovered
                    ? L("Veriler son sağlam yedekten kurtarıldı", "Data was recovered from the last known good backup")
                    : L("Ayarlar yüklendi", "Settings loaded");

            StartUpdateCheckTimer();
        }
        catch (Exception exception)
        {
            StatusMessage = $"{L("Ayarlar okunamadı", "Could not read settings")}: {exception.Message}";
        }
    }

    private void StartUpdateCheckTimer()
    {
        if (_updateCheckTimer is not null ||
            System.Windows.Application.Current?.Dispatcher is not { } dispatcher ||
            dispatcher.HasShutdownStarted) return;

        _updateCheckTimer = new DispatcherTimer(DispatcherPriority.Background, dispatcher)
        {
            Interval = TimeSpan.FromSeconds(4)
        };
        _updateCheckTimer.Tick += async (_, _) =>
        {
            _updateCheckTimer.Interval = TimeSpan.FromHours(6);
            await CheckForUpdatesAsync();
        };
        _updateCheckTimer.Start();
    }

    public async Task CheckForUpdatesAsync(bool isManual = false)
    {
        if (IsCheckingForUpdates || IsDownloadingUpdate) return;
        bool downloadAfterCheck = false;
        IsCheckingForUpdates = true;
        UpdateStatusText = L("Denetleniyor...", "Checking...");
        try
        {
            UpdateCheckResult result = await UpdateCheckService.CheckForUpdatesAsync().ConfigureAwait(true);
            if (result.IsUpdateAvailable && result.StablePackage is { } stable &&
                stable.GuardianRevision != BuildInfo.GuardianRevision)
            {
                ClearUpdateOffer();
                UpdateReleaseUrl = stable.ReleaseUrl;
                IsGuardianUpdateAvailable = true;
                IsUpdateAvailable = true;
                UpdateStatusText = L("Guardian güncellemesi hazır", "Guardian update is available");
                return;
            }
            if (result.HasError && !result.IsUpdateAvailable && IsGuardianUpdateAvailable)
            {
                UpdateStatusText = L("Guardian güncellemesi hazır", "Guardian update is available");
                return;
            }
            IsGuardianUpdateAvailable = false;

            if (AutomaticUpdateService.Enabled)
            {
                ClearUpdateOffer();
                if (StartupUpdate.ReadyVersion(Version.Parse(BuildInfo.AssemblyVersion), DateTimeOffset.UtcNow) is not null)
                {
                    UpdateStatusText = L("Güncelleme sonraki açılışta kurulacak", "Update installs on next launch");
                    return;
                }
                if (await StartupUpdate.RequestTaskAsync(StartupUpdate.PrepareTask))
                {
                    UpdateStatusText = L("Otomatik güncellemeler açık", "Automatic updates are on");
                    return;
                }
            }
            if (result.IsUpdateAvailable)
            {
                if (!string.Equals(UpdateDownloadUrl, result.DownloadUrl, StringComparison.Ordinal) ||
                    _stablePackage?.Sha256 != result.StablePackage?.Sha256)
                {
                    DownloadedInstallerPath = null;
                }
                IsUpdateAvailable = true;
                _stablePackage = result.StablePackage;
                if (result.PreparedInstallerPath != null)
                    DownloadedInstallerPath = result.PreparedInstallerPath;
                LatestVersionLabel = result.ReleaseName ?? result.LatestVersion;
                UpdateReleaseUrl = result.ReleaseUrl;
                UpdateDownloadUrl = result.DownloadUrl;
                UpdateStatusText = result.PreparedInstallerPath != null
                    ? L("Güncelleme hazır (çevrimdışı)", "Update ready (offline)")
                    : string.Format(L("Yeni sürüm mevcut ({0})", "New version available ({0})"), LatestVersionLabel);
                downloadAfterCheck = !IsUpdateReadyToInstall && UpdateCheckService.IsOfficialDownloadUrl(UpdateDownloadUrl);
            }
            else if (result.HasError)
            {
                ClearUpdateOffer();
                UpdateStatusText = L("Güncelleme doğrulanamadı", "Could not verify update");
            }
            else
            {
                ClearUpdateOffer();
                UpdateStatusText = L("Kvieta güncel", "Kvieta is up to date");
            }
        }
        catch
        {
            ClearUpdateOffer();
            UpdateStatusText = L("Kontrol edilemedi", "Could not check");
        }
        finally
        {
            IsCheckingForUpdates = false;
        }

        if (downloadAfterCheck && IsUpdateAvailable && !IsUpdateReadyToInstall)
        {
            await DownloadAvailableUpdateAsync();
        }
    }

    private void ClearUpdateOffer()
    {
        _stablePackage = null;
        DownloadedInstallerPath = null;
        IsUpdateAvailable = false;
        LatestVersionLabel = null;
        UpdateReleaseUrl = null;
        UpdateDownloadUrl = null;
    }

    public async Task ReloadUsageAsync()
    {
        DateOnly today = DateOnly.FromDateTime(DateTime.Today);
        try
        {
            UsageLedger ledger = await _usageStore.LoadAsync();
            _usageReadFailed = false;
            _usageReadFailureMessage = null;
            _lastUsageLedger = ledger;
            UsedTodayMinutes = ledger.LocalDay == today
                ? (int)((IsInsightsMode ? ledger.AwarenessUsedSeconds : ledger.UsedSeconds) / 60)
                : 0;
            BuildUsageHistory(ledger);
            BuildRhythm(ledger);
        }
        catch (Exception exception)
        {
            _usageReadFailed = true;
            _usageReadFailureMessage = exception.Message;
            UsageLedger unavailable = new() { LocalDay = today };
            _lastUsageLedger = unavailable;
            UsedTodayMinutes = 0;
            BuildUsageHistory(unavailable);
            BuildRhythm(unavailable);
        }

        NotifyRuntimeHealth();
    }

    public async Task MarkTodaySummaryReviewedAsync()
    {
        await _usageStore.MarkSummaryReviewedAsync(DateOnly.FromDateTime(DateTime.Today));
        await ReloadUsageAsync();
        StatusMessage = L("Günlük özet değerlendirildi; bugünün ritmine işlendi.", "Daily summary reviewed and recorded in today's rhythm.");
    }

    public async Task<bool> EnableAwarenessMeasurementAsync()
    {
        try
        {
            _settings = await _settingsStore.UpdateAsync(current =>
            {
                current.AwarenessTrackingEnabled = true;
                return current;
            });
            AwarenessTrackingEnabled = true;
            if (_lastUsageLedger is not null) BuildRhythm(_lastUsageLedger);
            _localWriteFailed = false;
            _localWriteFailureMessage = null;
            NotifyRuntimeHealth();
            StatusMessage = L("Yerel ölçüm etkinleştirildi.", "Local measurement enabled.");
            return true;
        }
        catch (Exception exception)
        {
            _localWriteFailed = true;
            _localWriteFailureMessage = exception.Message;
            NotifyRuntimeHealth();
            StatusMessage = $"{L("Ölçüm etkinleştirilemedi", "Measurement could not be enabled")}: {exception.Message}";
            return false;
        }
    }

    public async Task<bool> ApplyRhythmSuggestionAsync()
    {
        if (!CanApplyRhythmSuggestion || SuggestedReductionPercent() is not { } target) return false;
        _settings = await _settingsStore.UpdateAsync(current =>
        {
            current.WeeklyReductionGoalPercent = target;
            return current;
        });
        ReductionGoal = ToDisplayGoal(target);
        if (_lastUsageLedger is not null) BuildRhythm(_lastUsageLedger);
        return true;
    }

    private DateTimeOffset _nextLocalWebGuardRetry;

    public async Task<bool> ApplyPendingIfDueAsync()
    {
        if (_settings.PendingChange is null || _settings.PendingChange.ApplyAfterUtc > DateTimeOffset.UtcNow)
        {
            return false;
        }

        bool guardianOwnsPolicy = _settings.RequiresGuardian && File.Exists(ProtectionServiceManager.ProtectedSettingsPath);
        if (!guardianOwnsPolicy && _nextLocalWebGuardRetry > DateTimeOffset.UtcNow) return false;
        ControlSettings updated;
        try
        {
            updated = await _settingsStore.LoadAsync(reconcileWebGuard: guardianOwnsPolicy ? null : WebGuardService.Apply);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            StatusMessage = L("Bekleyen değişiklik kaydedilemedi.", "The pending change could not be saved.");
            return false;
        }
        if (updated.PendingChange is not null)
        {
            if (!guardianOwnsPolicy)
            {
                _nextLocalWebGuardRetry = DateTimeOffset.UtcNow.AddMinutes(15);
                StatusMessage = L("Bekleyen değişiklik için web koruması uygulanamadı.", "Could not apply web protection for the pending change.");
            }
            return false;
        }
        _nextLocalWebGuardRetry = default;
        _settings = updated;
        StartWithWindows = _settings.StartWithWindows;
        AwarenessTrackingEnabled = _settings.AwarenessTrackingEnabled;
        StrictPersonalMode = _settings.StrictPersonalMode;
        PersonalProtectionLevel = _settings.PersonalProtectionLevel;
        ReductionGoal = ToDisplayGoal(_settings.WeeklyReductionGoalPercent);
        DailyRhythmGoal = ToDisplayDailyRhythmGoal(_settings.FocusRhythmTargetKind, _settings.FocusRhythmTargetValue);
        RetentionPeriod = ToDisplayRetention(_settings.UsageRetentionDays);
        SelectedUsageMode = _settings.Mode;
        ChangeDelay = ToDisplayDelay(_settings.PersonalChangeDelayMinutes);
        LoadPolicyRows(_settings);
        NotifyPendingChange();
        OnPropertyChanged(nameof(HasAdminPin));
        OnPropertyChanged(nameof(AdminPinActionText));
        RefreshOverview();
        StatusMessage = L("Bekleyen değişiklik uygulandı", "Pending change applied");
        OnPropertyChanged(nameof(AppliedStartWithWindows));
        return true;
    }

    public async Task<bool> SaveAsync()
    {
        try
        {
            if (IsGuardianRequired && !HasAdminPin)
            {
                StatusMessage = L("Korumalı kullanım için yönetici PIN'i oluştur.", "Create an administrator PIN for protected mode.");
                return false;
            }

            List<DaySchedule> schedule = [];
            foreach (DayScheduleRow row in ScheduleRows)
            {
                if (!row.TryBuild(out DaySchedule day))
                {
                    StatusMessage = $"{row.DayName}: {L("saat HH:mm biçiminde olmalı", "time must use HH:mm format")}.";
                    return false;
                }

                schedule.Add(day);
            }

            ControlSettings desired = new()
            {
                SchemaVersion = 10,
                SetupCompleted = true,
                Mode = SelectedUsageMode,
                DeviceName = string.IsNullOrWhiteSpace(DeviceName) ? LocalizationService.Get("DefaultDeviceName") : DeviceName.Trim(),
                DefaultDailyLimitMinutes = DefaultDailyLimitMinutes,
                LimitAction = FromDisplayAction(LimitAction),
                Theme = FromDisplayTheme(ThemeMode),
                Language = FromDisplayLanguage(LanguageMode),
                StartWithWindows = StartWithWindows,
                AwarenessTrackingEnabled = SelectedUsageMode == UsageMode.Insights || AwarenessTrackingEnabled,
                UsageRetentionDays = FromDisplayRetention(RetentionPeriod),
                PersonalChangeDelayMinutes = FromDisplayDelay(ChangeDelay),
                StrictPersonalMode = StrictPersonalMode,
                EnforcementTimeZoneId = _settings.EnforcementTimeZoneId,
                PersonalProtectionLevel = PersonalProtectionLevel,
                WeeklyReductionGoalPercent = FromDisplayGoal(ReductionGoal),
                FocusRhythmTargetKind = FromDisplayDailyRhythmGoal(DailyRhythmGoal).Kind,
                FocusRhythmTargetValue = FromDisplayDailyRhythmGoal(DailyRhythmGoal).Value,
                AdminPin = _stagedAdminCredential ?? _settings.AdminPin,
                RecoveryCodes = CloneRecoveryCodes(_stagedRecoveryCodes ?? _settings.RecoveryCodes),
                WarningMinutes = [15, 5, 1],
                Schedule = schedule,
                TemporaryAllowances = TemporaryAllowances.Select(row => row.ToModel()).ToList(),
                AppRules = AppRules.Select(row => row.ToModel()).ToList(),
                WebGuardEnabled = WebGuardEnabled,
                BlockedWebDomains = BlockedWebDomains.ToList(),
                SafeSearchEnforced = SafeSearchEnforced,
                BlockShortFormVideo = BlockShortFormVideo
            };
            if (_settings.Mode != UsageMode.Family && desired.Mode == UsageMode.Family &&
                (!desired.AdminPin.IsConfigured || !desired.RecoveryCodes.Any(code => code.UsedAtUtc is null)))
            {
                StatusMessage = L(
                    "Aile koruması kaydedilmeden önce PIN ve kurtarma kodu hazırlığını tamamla.",
                    "Complete PIN and recovery-code preparation before saving Family protection.");
                return false;
            }
            bool policyChanged = !SettingsEquivalent(_settings, desired);

            if (_settings.Mode == UsageMode.Personal && desired.Mode != UsageMode.Family &&
                _settings.PersonalProtectionLevel != PersonalProtectionLevel.Flexible &&
                SettingsPolicyComparer.HasRelaxation(_settings, desired))
            {
                ControlSettings immediate = CloneSettings(desired);
                immediate.Mode = _settings.Mode;
                immediate.DefaultDailyLimitMinutes = _settings.DefaultDailyLimitMinutes;
                immediate.LimitAction = _settings.LimitAction;
                immediate.StartWithWindows = _settings.StartWithWindows;
                immediate.PersonalChangeDelayMinutes = _settings.PersonalChangeDelayMinutes;
                immediate.StrictPersonalMode = _settings.StrictPersonalMode || desired.StrictPersonalMode;
                immediate.PersonalProtectionLevel = (PersonalProtectionLevel)Math.Max(
                    (int)_settings.PersonalProtectionLevel,
                    (int)desired.PersonalProtectionLevel);
                immediate.Schedule = CloneSchedule(_settings.Schedule);
                immediate.TemporaryAllowances = CloneTemporaryAllowances(_settings.TemporaryAllowances);
                immediate.AppRules = CloneAppRules(_settings.AppRules);
                immediate.WebGuardEnabled = _settings.WebGuardEnabled;
                immediate.SafeSearchEnforced = _settings.SafeSearchEnforced;
                immediate.BlockShortFormVideo = _settings.BlockShortFormVideo;
                immediate.BlockedWebDomains = [.. _settings.BlockedWebDomains];
                desired.PendingChange = null;
                immediate.PendingChange = new PendingPolicyChange
                {
                    RequestedAtUtc = DateTimeOffset.UtcNow,
                    ApplyAfterUtc = DateTimeOffset.UtcNow.AddMinutes(_settings.PersonalChangeDelayMinutes),
                    TargetSettings = desired
                };
                _settings = immediate;
                await SaveUserSettingsAsync(_settings);
                bool webGuardAppliedDelay = Services.WebGuardService.Apply(_settings);
                Services.DopamineTrapWatcher.Instance.UpdateSettings(_settings);
                _stagedAdminCredential = null;
                _stagedRecoveryCodes = null;
                await _usageStore.TrimHistoryAsync(_settings.UsageRetentionDays);
                if (policyChanged)
                {
                    await RecordPolicyChangeAsync();
                }
                OnPropertyChanged(nameof(AppliedStartWithWindows));
                StartWithWindows = _settings.StartWithWindows;
                SelectedUsageMode = _settings.Mode;
                PersonalProtectionLevel = _settings.PersonalProtectionLevel;
                LoadPolicyRows(_settings);
                NotifyPendingChange();
                RefreshOverview();
                _localWriteFailed = false;
                _localWriteFailureMessage = null;
                NotifyRuntimeHealth();
                StatusMessage = webGuardAppliedDelay ? BuildPendingStatusMessage() :
                    L("Bekleyen değişiklik kaydedildi, ancak web koruması uygulanamadı. Yönetici onayını ve politikaları kontrol et.", "Pending change saved, but web protection could not be applied. Check administrator approval and policies.");
                return true;
            }

            if (SelectedUsageMode == UsageMode.Personal && _settings.PendingChange is { } existingPending)
            {
                ControlSettings updatedTarget = CloneSettings(existingPending.TargetSettings);
                MergeImmediateChangesIntoPendingTarget(_settings, desired, updatedTarget);
                desired.PendingChange = new PendingPolicyChange
                {
                    Id = existingPending.Id,
                    RequestedAtUtc = existingPending.RequestedAtUtc,
                    ApplyAfterUtc = existingPending.ApplyAfterUtc,
                    TargetSettings = updatedTarget
                };
            }
            else
            {
                desired.PendingChange = null;
            }
            _settings = desired;

            await SaveUserSettingsAsync(_settings);
            bool webGuardApplied = Services.WebGuardService.Apply(_settings);
            Services.DopamineTrapWatcher.Instance.UpdateSettings(_settings);
            _stagedAdminCredential = null;
            _stagedRecoveryCodes = null;
            await _usageStore.TrimHistoryAsync(_settings.UsageRetentionDays);
            if (policyChanged)
            {
                await RecordPolicyChangeAsync();
            }
            OnPropertyChanged(nameof(AppliedStartWithWindows));
            NotifyPendingChange();
            RefreshOverview();
            _localWriteFailed = false;
            _localWriteFailureMessage = null;
            NotifyRuntimeHealth();
            if (!webGuardApplied)
            {
                StatusMessage = L("Ayarlar kaydedildi, ancak web koruması uygulanamadı veya geri alınamadı. Yönetici onayını ve sistem politikalarını kontrol et.", "Settings saved, but web protection could not be applied or restored. Check administrator approval and system policies.");
            }
            else if (_settings.BlockShortFormVideo || _settings.WebGuardEnabled)
            {
                StatusMessage = webGuardApplied
                    ? L("Kaydedildi · Kısa video engelinin geçerli olması için tarayıcını yeniden başlat.", "Saved · Restart your browser for short video blocking to take effect.")
                    : L("Kaydedildi, ancak web koruması için yönetici onayı verilmedi.", "Saved, but administrator approval was not granted for web protection.");
            }
            else
            {
                StatusMessage = $"{L("Kaydedildi", "Saved")} · {DateTime.Now:HH:mm:ss}";
            }
            return true;
        }
        catch (Exception exception)
        {
            _localWriteFailed = true;
            _localWriteFailureMessage = exception.Message;
            NotifyRuntimeHealth();
            StatusMessage = $"{L("Kaydetme başarısız", "Save failed")}: {exception.Message}";
            return false;
        }
    }

    public void AddApplication(string executablePath) =>
        AddApplication(executablePath, AppRuleMode.Blocked, 60);

    public void AddApplication(string executablePath, AppRuleMode mode, int dailyLimitMinutes)
    {
        if (mode == AppRuleMode.Unlimited)
        {
            AddCapturedApplication(new AppRule { ExecutablePath = Path.GetFullPath(executablePath) }, mode, dailyLimitMinutes);
            return;
        }
        AddCapturedApplication(ApplicationIdentityService.CaptureRule(executablePath), mode, dailyLimitMinutes);
    }

    public void AddCapturedApplication(AppRule rule, AppRuleMode mode, int dailyLimitMinutes)
    {
        AppRuleRow? existingRule = AppRules.FirstOrDefault(row =>
            string.Equals(row.ExecutablePath, rule.ExecutablePath, StringComparison.OrdinalIgnoreCase));
        if (mode == AppRuleMode.Unlimited)
        {
            if (existingRule is not null) AppRules.Remove(existingRule);
            RefreshOverview();
            StatusMessage = L(
                "Uygulama sınırsız bırakıldı · Uygulamak için Kaydet'e bas.",
                "Application left unrestricted · Press Save to apply it.");
            return;
        }

        rule.Mode = mode;
        rule.DailyLimitMinutes = Math.Clamp(dailyLimitMinutes, 0, 1440);
        if (existingRule is not null)
        {
            int index = AppRules.IndexOf(existingRule);
            rule.Id = existingRule.Id;
            AppRules[index] = new AppRuleRow(rule);
        }
        else
        {
            AppRules.Add(new AppRuleRow(rule));
        }


        RefreshOverview();
        StatusMessage = L(
            "Uygulama kuralı hazır · Uygulamak için Kaydet'e bas.",
            "Application rule is ready · Press Save to apply it.");
    }

    public string DailyRhythmGoal
    {
        get => _dailyRhythmGoal;
        set => SetProperty(ref _dailyRhythmGoal, value);
    }

    public string? FindApplicationRulePath(string applicationName) => AppRules
        .FirstOrDefault(rule => string.Equals(rule.Name, applicationName, StringComparison.CurrentCultureIgnoreCase))
        ?.ExecutablePath;

    public string BuildRhythmShareText() => L(
        $"Kvieta Haftalık Ritim · Seri {RhythmStreakText} · En iyi {RhythmBestStreakText} · Haftalık değişim {RhythmWeekChangeText} · Veriler yalnız cihazımda işlendi.",
        $"Kvieta Weekly Rhythm · Streak {RhythmStreakText} · Best {RhythmBestStreakText} · Weekly change {RhythmWeekChangeText} · Data processed only on my device.");

    public void AddTemporaryAllowance(TemporaryAllowance allowance)
    {
        TemporaryAllowances.Add(new TemporaryAllowanceRow(allowance));
        RefreshOverview();
    }

    public void RemoveTemporaryAllowance(TemporaryAllowanceRow allowance)
    {
        TemporaryAllowances.Remove(allowance);
        RefreshOverview();
    }

    public void RemoveSelectedApplication()
    {
        RemoveApplication(SelectedAppRule);
    }

    public void RemoveApplication(AppRuleRow? rule)
    {
        if (rule is null)
        {
            StatusMessage = L("Önce kaldırılacak uygulamayı seç.", "Select an application to remove first.");
            return;
        }

        AppRules.Remove(rule);
        if (ReferenceEquals(SelectedAppRule, rule))
        {
            SelectedAppRule = null;
        }

        RefreshOverview();
        StatusMessage = L(
            "Uygulama kuralı kaldırıldı · Uygulamak için Kaydet'e bas.",
            "Application rule removed · Press Save to apply the change.");
    }

    public Task<bool> VerifyAdminPinAsync(string pin)
    {
        return IsFamilyMode && ProtectionServiceManager.GetState() == ProtectionServiceState.Running
            ? ProtectionPolicyChannel.VerifyPinAsync(pin)
            : Task.FromResult(AdminPinService.Verify(pin, _settings.AdminPin));
    }

    public string ExportSettingsJson()
    {
        return JsonSerializer.Serialize(_settings, IndentedJsonOptions);
    }

    public ControlSettings CreateSettingsSnapshot() => CloneSettings(_settings);

    public async Task RestoreSettingsAsync(ControlSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        await SaveUserSettingsAsync(CloneSettings(settings));
        await InitializeAsync();
    }

    public async Task RestoreLastKnownGoodSettingsAsync()
    {
        await _settingsStore.RestoreBackupAsync();
        await MarkTodayRhythmExcusedAsync();
        await InitializeAsync();
    }

    public Task MarkTodayRhythmExcusedAsync() =>
        _usageStore.MarkRhythmExcusedAsync(DateOnly.FromDateTime(DateTime.Today));

    public async Task ClearClockAnomalyAsync()
    {
        await _usageStore.ClearClockAnomalyAsync(
            DateTimeOffset.Now,
            WindowsMonotonicClock.Uptime,
            WindowsMonotonicClock.GetBootId());
        await MarkTodayRhythmExcusedAsync();
        await ReloadUsageAsync();
    }

    public async Task<string> ExportUsageJsonAsync()
    {
        UsageLedger ledger = await _usageStore.LoadAsync();
        List<DailyUsageRecord> days = BuildExportDays(ledger);
        var export = new
        {
            ExportedAtUtc = DateTimeOffset.UtcNow,
            RetentionDays = _settings.UsageRetentionDays,
            Days = days.OrderBy(day => day.LocalDay).Select(day => new
            {
                Date = day.LocalDay,
                SessionSeconds = day.UsedSeconds,
                ForegroundSeconds = day.AwarenessUsedSeconds,
                day.FocusSessionCount,
                day.FocusCompletedSeconds,
                RhythmOutcome = day.RhythmOutcome?.ToString(),
                Applications = day.Applications.Select(app => new { app.Name, app.UsedSeconds }),
                ForegroundApplications = day.ForegroundApplications.Select(app => new { app.Name, app.UsedSeconds }),
                HourlyForegroundSeconds = day.AwarenessHourlyUsedSeconds
            })
        };
        return JsonSerializer.Serialize(export, IndentedJsonOptions);
    }

    public async Task<DataInventorySummary> GetDataInventoryAsync()
    {
        UsageLedger ledger = await _usageStore.LoadAsync();
        return DataInventoryAnalyzer.Analyze(_settings, ledger);
    }

    public async Task DeleteDataAsync(DataDeletionScope scope)
    {
        UsageLedger ledger = scope switch
        {
            DataDeletionScope.DetailedUsage => await _usageStore.ClearDetailedUsageAsync(),
            DataDeletionScope.RhythmSummary => await _usageStore.ResetRhythmAsync(),
            _ => await _usageStore.ClearAsync()
        };
        _lastUsageLedger = ledger;
        UsedTodayMinutes = ledger.LocalDay == DateOnly.FromDateTime(DateTime.Today)
            ? (int)((IsInsightsMode ? ledger.AwarenessUsedSeconds : ledger.UsedSeconds) / 60)
            : 0;
        BuildUsageHistory(ledger);
        BuildRhythm(ledger);
        NotifyRuntimeHealth();
        StatusMessage = LocalizationService.Get("DataDeleted");
    }

    public async Task<string> ExportUsageCsvAsync()
    {
        UsageLedger ledger = await _usageStore.LoadAsync();
        List<DailyUsageRecord> days = BuildExportDays(ledger);

        StringBuilder csv = new("date,type,name,seconds,minutes\r\n");
        foreach (DailyUsageRecord day in days.OrderBy(item => item.LocalDay))
        {
            AppendCsvRow(csv, day.LocalDay, "session_total", string.Empty, day.UsedSeconds);
            AppendCsvRow(csv, day.LocalDay, "foreground_total", string.Empty, day.AwarenessUsedSeconds);
            foreach (AppUsageRecord application in day.Applications.OrderByDescending(item => item.UsedSeconds))
            {
                AppendCsvRow(csv, day.LocalDay, "rule_application", application.Name, application.UsedSeconds);
            }
            foreach (AwarenessAppUsageRecord application in day.ForegroundApplications.OrderByDescending(item => item.UsedSeconds))
            {
                AppendCsvRow(csv, day.LocalDay, "foreground_application", application.Name, application.UsedSeconds);
            }
            foreach ((int hour, long seconds) in day.AwarenessHourlyUsedSeconds.OrderBy(item => item.Key))
            {
                AppendCsvRow(csv, day.LocalDay, "foreground_hour", $"{hour:00}:00-{(hour + 1) % 24:00}:00", seconds);
            }
        }
        return csv.ToString();
    }

    private List<DailyUsageRecord> BuildExportDays(UsageLedger ledger)
    {
        List<DailyUsageRecord> days = [.. ledger.History];
        Dictionary<Guid, string> ruleNames = _settings.AppRules.ToDictionary(rule => rule.Id, rule => rule.Name);
        foreach (AppUsageRecord application in days.SelectMany(day => day.Applications))
        {
            if (string.IsNullOrWhiteSpace(application.Name))
            {
                application.Name = ruleNames.GetValueOrDefault(
                    application.RuleId,
                    L("Silinmiş uygulama", "Deleted application"));
            }
        }
        if (ledger.LocalDay == DateOnly.FromDateTime(DateTime.Today))
        {
            days.RemoveAll(day => day.LocalDay == ledger.LocalDay);
            days.Add(new DailyUsageRecord
            {
                LocalDay = ledger.LocalDay,
                UsedSeconds = ledger.UsedSeconds,
                AwarenessUsedSeconds = ledger.AwarenessUsedSeconds,
                FocusSessionCount = ledger.FocusSessionCount,
                FocusCompletedSeconds = ledger.FocusCompletedSeconds,
                AwarenessHourlyUsedSeconds = new Dictionary<int, long>(ledger.AwarenessHourlyUsedSeconds),
                Applications = ledger.AppUsedSeconds.Select(item => new AppUsageRecord
                {
                    RuleId = item.Key,
                    Name = ruleNames.GetValueOrDefault(item.Key, L("Uygulama", "Application")),
                    UsedSeconds = item.Value
                }).ToList(),
                ForegroundApplications = ledger.ForegroundAppUsedSeconds.Select(item => new AwarenessAppUsageRecord
                {
                    ApplicationId = item.Key,
                    Name = Path.GetFileNameWithoutExtension(item.Key),
                    UsedSeconds = item.Value
                }).ToList()
            });
        }
        return days;
    }

    public async Task<string> ExportDiagnosticsJsonAsync()
    {
        UsageLedger ledger = await _usageStore.LoadAsync();
        ProtectionHealthReport health = ProtectionServiceManager.GetHealthReport();
        DateTimeOffset healthCheckedAtUtc = DateTimeOffset.UtcNow;
        ProtectionInstallationIdentity installation = ProtectionServiceManager.GetInstallationIdentity();
        List<SecurityAuditEntry> auditEntries = [];
        async Task<string> ReadAuditSource(SecurityAuditLog source)
        {
            try
            {
                if (!File.Exists(source.FilePath)) return "MissingOrUnavailable";
                auditEntries.AddRange(await source.ReadRecentAsync());
                return "Read";
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return "ReadFailed";
            }
        }
        string securityAudit = await ReadAuditSource(new SecurityAuditLog());
        string lifecycleAudit = await ReadAuditSource(new SecurityAuditLog(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Kvieta", "lifecycle-audit.jsonl")));

        var report = new
        {
            GeneratedAtUtc = DateTimeOffset.UtcNow,
            Application = new
            {
                Version = BuildInfo.Version,
                BuildInfo.InformationalVersion,
                BuildInfo.Flavor,
                BuildInfo.RepositoryCommit,
                BuildInfo.IsRepositoryDirty,
                OperatingSystem = RuntimeInformation.OSDescription,
                ProcessArchitecture = RuntimeInformation.ProcessArchitecture.ToString()
            },
            Settings = new
            {
                _settings.SchemaVersion,
                _settings.Mode,
                _settings.SetupCompleted,
                _settings.UsageRetentionDays,
                HasAdminPin = _settings.AdminPin.IsConfigured,
                HasPendingChange = _settings.PendingChange is not null,
                ScheduleCount = _settings.Schedule.Count,
                ApplicationRuleCount = _settings.AppRules.Count,
                TemporaryAllowanceCount = _settings.TemporaryAllowances.Count,
                RecoveredFromBackup = _settingsStore.LastLoadRecoveredFromBackup,
                MigratedOnLoad = _settingsStore.LastLoadMigrated
            },
            Usage = new
            {
                ledger.SchemaVersion,
                ledger.LocalDay,
                HistoryDayCount = ledger.History.Count,
                ledger.ClockAnomalyRequiresRecovery,
                ledger.LastClockChange,
                RecoveredFromBackup = _usageStore.LastLoadRecoveredFromBackup,
                MigratedOnLoad = _usageStore.LastLoadMigrated
            },
            Guardian = new
            {
                CheckedAtUtc = healthCheckedAtUtc,
                ServiceState = health.ServiceState.ToString(),
                health.IsHealthy,
                Issues = health.Issues.Select(issue => issue.ToString()).ToList(),
                VersionCompatibility = installation.Compatibility.ToString(),
                installation.InstallerManaged,
                installation.ReleaseLabel,
                RegisteredInstallerVersion = installation.RegisteredVersion?.ToString(),
                InstalledBinaryVersion = installation.InstalledBinaryVersion?.ToString()
            },
            AuditSources = new { Security = securityAudit, Lifecycle = lifecycleAudit },
            RecentSecurityEvents = auditEntries.OrderBy(entry => entry.OccurredAtUtc).TakeLast(100).ToList()
        };
        return JsonSerializer.Serialize(report, IndentedJsonOptions);
    }

    public async Task ClearUsageHistoryAsync()
    {
        UsageLedger empty = await _usageStore.ClearAsync();
        _lastUsageLedger = empty;
        BuildUsageHistory(empty);
        BuildRhythm(empty);
        UsedTodayMinutes = 0;
        StatusMessage = L(
            "Kullanım geçmişi ve Ritim Serisi bu cihazdan silindi; plan ve koruma ayarların değişmedi",
            "Usage history and the Rhythm Streak were deleted from this device; plans and protection settings were unchanged");
    }

    private static void AppendCsvRow(StringBuilder csv, DateOnly date, string type, string name, long seconds)
    {
        string safeName = name.Length > 0 && name[0] is '=' or '+' or '-' or '@' or '\t' or '\r'
            ? $"'{name}"
            : name;
        string escapedName = $"\"{safeName.Replace("\"", "\"\"")}\"";
        csv.Append(date.ToString("yyyy-MM-dd"))
            .Append(',').Append(type)
            .Append(',').Append(escapedName)
            .Append(',').Append(seconds)
            .Append(',').Append((seconds / 60d).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture))
            .Append("\r\n");
    }

    public async Task<bool> SetAdminPinAsync(string pin)
    {
        AdminCredential previousCredential = _settings.AdminPin;
        _settings.AdminPin = AdminPinService.Create(pin);
        OnPropertyChanged(nameof(HasAdminPin));
        OnPropertyChanged(nameof(AdminPinActionText));
        if (await SaveAsync())
        {
            return true;
        }

        _settings.AdminPin = previousCredential;
        OnPropertyChanged(nameof(HasAdminPin));
        OnPropertyChanged(nameof(AdminPinActionText));
        return false;
    }

    public async Task<IReadOnlyList<string>> GenerateRecoveryCodesAsync()
    {
        IReadOnlyList<string> codes = RecoveryCodeService.Generate(_settings);
        await SaveUserSettingsAsync(_settings);
        return codes;
    }

    public int UnusedRecoveryCodeCount => _settings.RecoveryCodes.Count(code => code.UsedAtUtc is null);

    public Task SetUsageModeAsync(UsageMode mode, string? newPin = null) =>
        SetUsageModeAsync(
            mode,
            mode == UsageMode.Personal ? PersonalProtectionLevel : PersonalProtectionLevel.Balanced,
            newPin);

    public async Task SetUsageModeAsync(
        UsageMode mode,
        PersonalProtectionLevel personalProtectionLevel,
        string? newPin = null,
        AdminCredential? newCredential = null)
    {
        PersonalProtectionLevel normalizedPersonalLevel = mode == UsageMode.Personal
            ? personalProtectionLevel
            : PersonalProtectionLevel.Balanced;
        bool personalTightening = SelectedUsageMode == UsageMode.Personal &&
            mode == UsageMode.Personal &&
            (int)normalizedPersonalLevel > (int)PersonalProtectionLevel;
        bool personalRelaxation = SelectedUsageMode == UsageMode.Personal &&
            (mode != UsageMode.Personal &&
             !(mode == UsageMode.Family && PersonalProtectionLevel == PersonalProtectionLevel.Protected) ||
             mode == UsageMode.Personal && (int)normalizedPersonalLevel < (int)PersonalProtectionLevel);
        if (personalRelaxation)
        {
            ControlSettings target = CloneSettings(_settings.PendingChange?.TargetSettings ?? _settings);
            target.Mode = mode;
            target.PersonalProtectionLevel = normalizedPersonalLevel;
            target.StrictPersonalMode = mode == UsageMode.Personal &&
                normalizedPersonalLevel != PersonalProtectionLevel.Flexible;
            target.AwarenessTrackingEnabled = mode == UsageMode.Insights || target.AwarenessTrackingEnabled;
            target.PendingChange = null;
            if (!string.IsNullOrWhiteSpace(newPin))
            {
                target.AdminPin = AdminPinService.Create(newPin);
            }
            else if (newCredential is not null)
            {
                target.AdminPin = newCredential;
            }

            _settings.PendingChange = new PendingPolicyChange
            {
                RequestedAtUtc = DateTimeOffset.UtcNow,
                ApplyAfterUtc = DateTimeOffset.UtcNow.AddMinutes(_settings.PersonalChangeDelayMinutes),
                TargetSettings = target
            };
            await SaveUserSettingsAsync(_settings);
            NotifyPendingChange();
            RefreshOverview();
            StatusMessage = BuildPendingStatusMessage();
            return;
        }

        if (!string.IsNullOrWhiteSpace(newPin))
        {
            _settings.AdminPin = AdminPinService.Create(newPin);
            OnPropertyChanged(nameof(HasAdminPin));
            OnPropertyChanged(nameof(AdminPinActionText));
        }
        else if (newCredential is not null)
        {
            _settings.AdminPin = newCredential;
            OnPropertyChanged(nameof(HasAdminPin));
            OnPropertyChanged(nameof(AdminPinActionText));
        }

        if (personalTightening)
        {
            _settings.PendingChange = null;
        }

        SelectedUsageMode = mode;
        PersonalProtectionLevel = normalizedPersonalLevel;
        if (mode == UsageMode.Insights)
        {
            AwarenessTrackingEnabled = true;
        }
        if (mode != UsageMode.Personal)
        {
            _settings.PendingChange = null;
        }
        if (!await SaveAsync()) return;
        StatusMessage = mode switch
        {
            UsageMode.Family => L("Aile kullanımına geçildi", "Switched to family use"),
            UsageMode.Insights => L("Farkındalık kullanımına geçildi · Kısıtlama yok", "Switched to insights · No restrictions"),
            _ => L("Kişisel kullanıma geçildi", "Switched to personal mode")
        };
    }

    public void StageUsageMode(
        UsageMode mode,
        PersonalProtectionLevel personalProtectionLevel,
        string? newPin = null,
        AdminCredential? newCredential = null)
    {
        PersonalProtectionLevel normalizedPersonalLevel = mode == UsageMode.Personal
            ? personalProtectionLevel
            : PersonalProtectionLevel.Balanced;

        if (mode != UsageMode.Family)
        {
            _stagedRecoveryCodes = null;
        }

        if (!string.IsNullOrWhiteSpace(newPin))
        {
            _stagedAdminCredential = AdminPinService.Create(newPin);
        }
        else if (newCredential is not null)
        {
            _stagedAdminCredential = newCredential;
        }

        SelectedUsageMode = mode;
        PersonalProtectionLevel = normalizedPersonalLevel;
        if (mode == UsageMode.Insights)
        {
            AwarenessTrackingEnabled = true;
        }

        OnPropertyChanged(nameof(HasAdminPin));
        OnPropertyChanged(nameof(AdminPinActionText));
        RefreshOverview();
        StatusMessage = L(
            "Mod seçildi · Uygulamak için Kaydet'e bas.",
            "Mode selected · Press Save to apply.");
    }

    public IReadOnlyList<string> PrepareStagedFamilyRecoveryCodes()
    {
        ControlSettings staging = new();
        IReadOnlyList<string> plainCodes = RecoveryCodeService.Generate(staging);
        _stagedRecoveryCodes = CloneRecoveryCodes(staging.RecoveryCodes);
        return plainCodes;
    }

    public void DiscardStagedFamilyRecoveryCodes() => _stagedRecoveryCodes = null;

    public void RefreshOverview()
    {
        ControlSettings previewSettings = BuildPreviewSettings();
        ScheduleStatus status = ScheduleEvaluator.Evaluate(previewSettings, DateTimeOffset.Now);
        CurrentWindowStatus = IsInsightsMode
            ? L("Sadece yerel ölçüm açık · Hiçbir kısıtlama uygulanmıyor", "Local tracking only · No restrictions are applied")
            : IsFlexiblePersonalMode
                ? L("Manuel odak · Kontrol sende", "Manual focus · You're in control")
            : status.Reason;
        UsageLedger previewLedger = _lastUsageLedger ?? new UsageLedger();
        SessionState previewState = previewLedger.State;
        CurrentStatusExplanation = IsInsightsMode
            ? L("Yerel ölçüm açık; kısıtlama veya uzaktan izin uygulanmıyor.", "Local tracking is active; no restrictions or remote approval are applied.")
            : IsFlexiblePersonalMode && !previewLedger.RemoteLockActive
                ? L("Esnek moddasın; dilediğin an odak oturumu başlatabilir veya mola verebilirsin.", "You're in flexible mode; start a focus session or take a break whenever you want.")
            : SessionStatusExplainer.Explain(
                previewSettings,
                previewLedger,
                previewState,
                DateTimeOffset.Now,
                previewSettings.RequiresGuardian && ProtectionServiceManager.GetState() != ProtectionServiceState.Running).AccessibleText;
        foreach (AppRuleRow rule in AppRules)
        {
            rule.RefreshPreview(previewSettings, previewLedger, previewState);
        }

        OnPropertyChanged(nameof(CurrentWindowStatus));
        OnPropertyChanged(nameof(CurrentStatusExplanation));
        OnPropertyChanged(nameof(UsedTodayText));
        OnPropertyChanged(nameof(TodayLimitText));
        OnPropertyChanged(nameof(RemainingText));
        OnPropertyChanged(nameof(UsagePercent));
        OnPropertyChanged(nameof(UsedTodayDisplayText));
        OnPropertyChanged(nameof(TodayLimitDisplayText));
        OnPropertyChanged(nameof(BlockedAppCount));
        OnPropertyChanged(nameof(RuleCount));
        OnPropertyChanged(nameof(HasNoAppRules));
        OnPropertyChanged(nameof(PendingChangeText));
        OnPropertyChanged(nameof(PendingChangeDetails));
        NotifyTodayPresentation();
    }

    private void BuildUsageHistory(UsageLedger ledger)
    {
        DateOnly today = DateOnly.FromDateTime(DateTime.Today);
        DateOnly? selectedHistoryDay = HistoryDays.FirstOrDefault(day => day.IsSelected)?.Day;
        List<DailyUsageRecord> records = ledger.History
            .Where(item => item.LocalDay >= today.AddDays(-6) && item.LocalDay < today)
            .ToList();
        if (ledger.LocalDay == today)
        {
            Dictionary<Guid, string> names = _settings.AppRules.ToDictionary(rule => rule.Id, rule => rule.Name);
            records.Add(new DailyUsageRecord
            {
                LocalDay = today,
                UsedSeconds = ledger.UsedSeconds,
                BonusMinutes = ledger.BonusMinutes,
                BreakCount = ledger.BreakCount,
                LimitReachedCount = ledger.LimitReachedCount,
                ExtraTimeGrantCount = ledger.ExtraTimeGrantCount,
                AwarenessUsedSeconds = ledger.AwarenessUsedSeconds,
                AwarenessHourlyUsedSeconds = new Dictionary<int, long>(ledger.AwarenessHourlyUsedSeconds),
                Applications = ledger.AppUsedSeconds.Select(item => new AppUsageRecord
                {
                    RuleId = item.Key,
                    Name = names.GetValueOrDefault(item.Key, L("Uygulama", "Application")),
                    UsedSeconds = item.Value
                }).ToList(),
                ForegroundApplications = ledger.ForegroundAppUsedSeconds.Select(item => new AwarenessAppUsageRecord
                {
                    ApplicationId = item.Key,
                    Name = Path.GetFileNameWithoutExtension(item.Key),
                    UsedSeconds = item.Value
                }).ToList()
            });
        }

        Dictionary<DateOnly, DailyUsageRecord> byDay = records
            .GroupBy(item => item.LocalDay)
            .ToDictionary(group => group.Key, group => group.Last());
        BuildTodayOverview(byDay, today);
        long maximum = Math.Max(1, byDay.Values.Select(item => IsInsightsMode ? item.AwarenessUsedSeconds : item.UsedSeconds).DefaultIfEmpty(0).Max());
        HistoryDays.Clear();
        for (int offset = 6; offset >= 0; offset--)
        {
            DateOnly day = today.AddDays(-offset);
            DailyUsageRecord record = byDay.GetValueOrDefault(day) ?? new DailyUsageRecord { LocalDay = day };
            long displaySeconds = IsInsightsMode ? record.AwarenessUsedSeconds : record.UsedSeconds;
            HistoryDays.Add(new UsageHistoryDayRow
            {
                Day = day,
                UsedSeconds = displaySeconds,
                RelativePercent = Math.Clamp(displaySeconds * 100d / maximum, 0, 100),
                BreakCount = record.BreakCount,
                LimitReachedCount = record.LimitReachedCount,
                ExtraTimeGrantCount = record.ExtraTimeGrantCount
            });
        }

        Dictionary<string, DoubleCollection> trends = records
            .SelectMany(record => record.ForegroundApplications
                .Where(app => !ForegroundApplicationTracker.IsIgnoredProcessName(app.ApplicationId) && !ForegroundApplicationTracker.IsIgnoredProcessName(app.Name))
                .Select(application => new
                {
                    record.LocalDay,
                    application.Name,
                    application.UsedSeconds
                }))
            .GroupBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToDictionary(
                group => group.Key,
                group => new DoubleCollection(Enumerable.Range(0, 7)
                    .Select(offset => (double)group.Where(item => item.LocalDay == today.AddDays(offset - 6)).Sum(item => item.UsedSeconds))),
                StringComparer.CurrentCultureIgnoreCase);
        foreach (DoubleCollection trend in trends.Values)
        {
            trend.Freeze();
        }

        List<AppUsageHistoryRow> applications = records
            .SelectMany(item => item.ForegroundApplications.Where(app => !ForegroundApplicationTracker.IsIgnoredProcessName(app.ApplicationId) && !ForegroundApplicationTracker.IsIgnoredProcessName(app.Name)))
            .GroupBy(
                item => string.IsNullOrWhiteSpace(item.ApplicationId) ? item.Name : item.ApplicationId,
                StringComparer.OrdinalIgnoreCase)
            .Select(group =>
            {
                AwarenessAppUsageRecord representative = group.First();
                return CreateAppUsageRow(
                    0,
                    representative.Name,
                    group.Sum(item => item.UsedSeconds),
                    0,
                    trends.GetValueOrDefault(representative.Name),
                    representative.ApplicationId);
            })
            .OrderByDescending(item => item.UsedSeconds)
            .ToList();
        long maximumApp = Math.Max(1, applications.Select(item => item.UsedSeconds).DefaultIfEmpty(0).Max());
        List<AppUsageHistoryRow> rankedApplications = applications
            .Select((application, index) => CreateAppUsageRow(
                index + 1,
                application.Name,
                application.UsedSeconds,
                Math.Clamp(application.UsedSeconds * 100d / maximumApp, 0, 100),
                application.TrendValues,
                application.ApplicationId))
            .ToList();
        HistoryAllApplications.Clear();
        foreach (AppUsageHistoryRow application in rankedApplications)
        {
            HistoryAllApplications.Add(application);
        }

        BuildApplicationsOverview(rankedApplications);

        HistoryApplications.Clear();
        foreach (AppUsageHistoryRow application in rankedApplications.Take(3))
        {
            HistoryApplications.Add(application);
        }

        HistoryEvents.Clear();
        foreach (UsageEventRecord historyEvent in ledger.RecentEvents.OrderByDescending(item => item.OccurredAtUtc).Take(5))
        {
            HistoryEvents.Add(new UsageHistoryEventRow { Event = historyEvent });
        }

        int elapsedWeekDays = ((int)today.DayOfWeek + 6) % 7 + 1;
        DateOnly weekStart = today.AddDays(-(elapsedWeekDays - 1));
        long weekSeconds = records
            .Where(item => item.LocalDay >= weekStart)
            .Sum(item => IsInsightsMode ? item.AwarenessUsedSeconds : item.UsedSeconds);
        HistoryWeekTotalText = UsageHistoryFormatting.FormatDuration(weekSeconds);
        HistoryDailyAverageText = UsageHistoryFormatting.FormatDuration(weekSeconds / elapsedWeekDays);
        HistoryMostUsedAppText = rankedApplications.FirstOrDefault()?.Name ?? "—";
        OnPropertyChanged(nameof(HistoryWeekTotalText));
        OnPropertyChanged(nameof(HistoryDailyAverageText));
        OnPropertyChanged(nameof(HistoryMostUsedAppText));
        OnPropertyChanged(nameof(HasHistoryApplications));
        OnPropertyChanged(nameof(HasNoHistoryApplications));
        OnPropertyChanged(nameof(HasHistoryEvents));
        OnPropertyChanged(nameof(HasNoHistoryEvents));
        UsageHistoryDayRow? dayToSelect = (selectedHistoryDay is { } preservedDay
            ? HistoryDays.FirstOrDefault(day => day.Day == preservedDay)
            : null) ?? HistoryDays.LastOrDefault();
        if (dayToSelect is not null)
        {
            SelectHistoryDay(dayToSelect);
        }
    }

    private void BuildApplicationsOverview(IReadOnlyList<AppUsageHistoryRow> applications)
    {
        string? selectedKey = SelectedApplicationCategory?.Key;
        ApplicationUsageOverview overview = ApplicationUsageOverviewBuilder.Build(applications);

        ApplicationCategories.Clear();
        foreach (AppCategoryUsageRow category in overview.Categories)
        {
            ApplicationCategories.Add(category);
        }

        SelectedApplicationCategory = selectedKey is null
            ? null
            : overview.Categories.FirstOrDefault(category => category.Key == selectedKey);
        if (SelectedApplicationCategory is null)
        {
            RefreshFilteredApplications();
        }

        ApplicationTopCategoryName = overview.TopCategory?.Name ?? "—";
        ApplicationTopCategoryUsageText = overview.TopCategory?.UsedText ?? L("Henüz veri yok", "No data yet");
        ApplicationMostUsedName = overview.MostUsed?.Name ?? "—";
        ApplicationMostUsedUsageText = overview.MostUsed?.UsedText ?? L("Henüz veri yok", "No data yet");
        ApplicationRisingName = overview.FastestRising?.Name ?? L("Belirgin yükseliş yok", "No clear rise");
        ApplicationRisingChangeText = overview.FastestRising is not null
            ? $"+{UsageHistoryFormatting.FormatDuration((long)overview.FastestRisingIncrease)} · {L("düne göre", "vs yesterday")}"
            : L("Son iki gün arasında artış ölçülmedi", "No increase measured between the last two days");

        OnPropertyChanged(nameof(ApplicationTopCategoryName));
        OnPropertyChanged(nameof(ApplicationTopCategoryUsageText));
        OnPropertyChanged(nameof(ApplicationMostUsedName));
        OnPropertyChanged(nameof(ApplicationMostUsedUsageText));
        OnPropertyChanged(nameof(ApplicationRisingName));
        OnPropertyChanged(nameof(ApplicationRisingChangeText));
        OnPropertyChanged(nameof(HasApplicationUsage));
        OnPropertyChanged(nameof(HasNoApplicationUsage));
    }

    private void RefreshFilteredApplications()
    {
        FilteredApplications.Clear();
        IEnumerable<AppUsageHistoryRow> applications = HistoryAllApplications;
        if (SelectedApplicationCategory is { } category)
        {
            applications = applications.Where(application =>
                AppUsageHistoryRow.ApplicationCategoryKey(application.Name) == category.Key);
        }

        foreach (AppUsageHistoryRow application in applications)
        {
            FilteredApplications.Add(application);
        }
    }

    private void BuildTodayOverview(IReadOnlyDictionary<DateOnly, DailyUsageRecord> byDay, DateOnly today)
    {
        DailyUsageRecord current = byDay.GetValueOrDefault(today) ?? new DailyUsageRecord { LocalDay = today };
        DailyUsageRecord previous = byDay.GetValueOrDefault(today.AddDays(-1)) ?? new DailyUsageRecord { LocalDay = today.AddDays(-1) };
        long currentSeconds = IsInsightsMode ? current.AwarenessUsedSeconds : current.UsedSeconds;
        long previousSeconds = IsInsightsMode ? previous.AwarenessUsedSeconds : previous.UsedSeconds;

        TodayChangeText = previousSeconds <= 0
            ? currentSeconds <= 0
                ? L("Henüz karşılaştırma yok", "No comparison yet")
                : L("Bugünün ilk kullanım verisi oluşuyor", "Today's first usage data is taking shape")
            : $"{(currentSeconds <= previousSeconds ? "↓" : "↑")} %{Math.Abs(currentSeconds - previousSeconds) * 100d / previousSeconds:0} · {L("düne göre", "vs yesterday")}";

        IEnumerable<(string ApplicationId, string Name, long UsedSeconds)> currentApplications = (current.ForegroundApplications.Count > 0
            ? current.ForegroundApplications.Select(item => (item.ApplicationId, item.Name, item.UsedSeconds))
            : current.Applications.Select(item => (ApplicationId: string.Empty, item.Name, item.UsedSeconds)))
            .Where(item => !ForegroundApplicationTracker.IsIgnoredProcessName(item.ApplicationId) && !ForegroundApplicationTracker.IsIgnoredProcessName(item.Name));
        List<(string ApplicationId, string Name, long UsedSeconds)> ranked = currentApplications
            .GroupBy(item => (item.ApplicationId, item.Name))
            .Select(group => (group.Key.ApplicationId, group.Key.Name, UsedSeconds: group.Sum(item => item.UsedSeconds)))
            .OrderByDescending(item => item.UsedSeconds)
            .ToList();
        long maximum = Math.Max(1, ranked.Select(item => item.UsedSeconds).DefaultIfEmpty(0).Max());
        TodayApplications.Clear();
        foreach (((string applicationId, string name, long usedSeconds), int index) in ranked.Select((item, index) => (item, index)))
        {
            TodayApplications.Add(CreateAppUsageRow(
                index + 1,
                name,
                usedSeconds,
                Math.Clamp(usedSeconds * 100d / maximum, 0, 100),
                applicationId: applicationId));
        }

        NextPlanText = BuildNextPlanText(DateTimeOffset.Now);
        BuildTodayPresentation(current, previous);
        OnPropertyChanged(nameof(TodayChangeText));
        OnPropertyChanged(nameof(NextPlanText));
        OnPropertyChanged(nameof(HasTodayApplications));
        OnPropertyChanged(nameof(HasNoTodayApplications));
        OnPropertyChanged(nameof(TopTodayApplications));
    }

    private string BuildNextPlanText(DateTimeOffset now)
    {
        ControlSettings previewSettings = BuildPreviewSettings();
        if (IsInsightsMode)
        {
            return L("Yerel ölçüm gün boyu açık", "Local measurement is on all day");
        }
        if (IsFlexiblePersonalMode)
        {
            return L("İstediğin zaman odak başlat", "Start a focus whenever you want");
        }

        ScheduleStatus status = ScheduleEvaluator.Evaluate(previewSettings, now);
        if (status.IsAllowed && status.AllowedUntil is { } allowedUntil)
        {
            return $"{L("Şimdi açık", "Open now")} · {allowedUntil:HH:mm} {L("kadar", "until")}";
        }

        DateTimeOffset? nextStart = previewSettings.Schedule
            .Where(day => day.IsEnabled)
            .SelectMany(day => Enumerable.Range(0, 8)
                .Select(offset => now.Date.AddDays(offset))
                .Where(date => date.DayOfWeek == day.Day)
                .Select(date => new DateTimeOffset(date.Add(day.AllowedFrom.ToTimeSpan()), now.Offset)))
            .Concat(previewSettings.TemporaryAllowances
                .Select(item => new DateTimeOffset(item.Date.ToDateTime(item.AllowedFrom), now.Offset)))
            .Where(candidate => candidate > now)
            .OrderBy(candidate => candidate)
            .Cast<DateTimeOffset?>()
            .FirstOrDefault();
        return nextStart is { } start
            ? $"{L("Sıradaki plan", "Next plan")} · {start:ddd HH:mm}"
            : L("Yaklaşan plan yok", "No upcoming plan");
    }

    private void BuildRhythm(UsageLedger ledger)
    {
        ControlSettings rhythmSettings = CloneSettings(_settings);
        rhythmSettings.WeeklyReductionGoalPercent = FromDisplayGoal(ReductionGoal);
        RhythmSummary summary = RhythmAnalyzer.Analyze(rhythmSettings, ledger, DateOnly.FromDateTime(DateTime.Today));
        RhythmStreakSummary streak = RhythmStreakAnalyzer.Analyze(rhythmSettings, ledger, DateOnly.FromDateTime(DateTime.Today));
        IReadOnlyList<RhythmDayResult> recentDays = RhythmStreakAnalyzer.BuildRecentDays(
            rhythmSettings, ledger, DateOnly.FromDateTime(DateTime.Today));
        if (_isRhythmBaselineReady != summary.IsBaselineReady)
        {
            _isRhythmBaselineReady = summary.IsBaselineReady;
            OnPropertyChanged(nameof(IsRhythmBaselineReady));
        }

        bool goalMet = FromDisplayGoal(ReductionGoal) > 0 && summary.IsGoalMet;
        if (_isRhythmGoalMet != goalMet)
        {
            _isRhythmGoalMet = goalMet;
            OnPropertyChanged(nameof(IsRhythmGoalMet));
        }

        RhythmBaselineText = summary.IsBaselineReady
            ? UsageHistoryFormatting.FormatDuration(summary.BaselineDailyAverageSeconds)
            : $"{summary.BaselineDays}/7 {L("gün", "days")}";
        RhythmWeekChangeText = summary.WeekChangePercent is { } change
            ? change <= 0
                ? $"↓ %{Math.Abs(change):0}"
                : $"↑ %{change:0}"
            : "—";
        RhythmPlanAlignedText = summary.CurrentObservedDays == 0
            ? "—"
            : IsInsightsMode
                ? $"{summary.CurrentObservedDays}/7 {L("gün", "days")}"
                : $"{summary.PlanAlignedDays}/{summary.CurrentObservedDays} {L("gün", "days")}";
        RhythmReclaimedText = summary.IsBaselineReady
            ? UsageHistoryFormatting.FormatDuration(summary.ReclaimedSeconds)
            : "—";
        RhythmFocusText = summary.FocusCompletedSeconds > 0
            ? UsageHistoryFormatting.FormatDuration(summary.FocusCompletedSeconds)
            : "—";
        RhythmStreakText = $"{streak.CurrentStreak} {L("gün", "days")}";
        RhythmBestStreakText = $"{streak.BestStreak} {L("gün", "days")}";
        RhythmProtectorText = $"{streak.Protectors}/2";
        RhythmReachedMilestone = streak.ReachedMilestone;

        RhythmDays.Clear();
        foreach (RhythmDayResult day in recentDays)
        {
            RhythmDays.Add(new RhythmDayRow { Result = day });
        }
        RhythmDayRow? todayRow = RhythmDays.LastOrDefault();
        if (todayRow is not null)
        {
            todayRow.IsSelected = true;
            SelectedRhythmDayText = todayRow.DetailText;
            RhythmTodayProgressText = $"{todayRow.GoalText} · {todayRow.ProgressText}";
            (FocusRhythmTargetKind Kind, int Value) draft = FromDisplayDailyRhythmGoal(DailyRhythmGoal);
            if (todayRow.Result.Goal == RhythmGoalKind.CompleteFocus &&
                (todayRow.Result.FocusTargetKind != draft.Kind || todayRow.Result.Target != draft.Value))
            {
                RhythmTodayProgressText += L(" · yeni hedef yarın", " · new goal tomorrow");
            }
        }
        RhythmWeekSymbolsText = string.Join("  ", RhythmDays.Select(day => $"{day.DayText} {day.SymbolText}"));

        if (_usageReadFailed)
        {
            RhythmInsightText = L(
                "Kullanım dosyası ve yedeği okunamadı; mevcut olmayan veriden sonuç üretilmedi.",
                "The usage file and its backup could not be read; no result was inferred from unavailable data.");
        }
        else if (_usageStore.LastLoadRecoveredFromBackup)
        {
            RhythmInsightText = L(
                "Ana kullanım dosyası okunamadı; ritim son sağlam yerel yedekten kurtarıldı.",
                "The primary usage file was unreadable; rhythm data was recovered from the last healthy local backup.");
        }
        else if (summary.MeasurementState == RhythmMeasurementState.Disabled)
        {
            RhythmInsightText = L(
                "Ritim farkındalığını açtığında karşılaştırmalar yalnız cihazında oluşur.",
                "Enable rhythm awareness to build private, on-device comparisons.");
        }
        else if (summary.MeasurementState == RhythmMeasurementState.NoData)
        {
            RhythmInsightText = L(
                "Ölçüm açık, fakat henüz geçerli bir gözlem kaydedilmedi; bu değer sıfır dakika anlamına gelmez.",
                "Measurement is on, but no valid observation has been recorded yet; this does not mean zero minutes.");
        }
        else if (summary.MeasurementState == RhythmMeasurementState.Cleared)
        {
            RhythmInsightText = L(
                "Kullanım geçmişi silindi; önceki dönem yok sayıldı ve yeni başlangıç ritmi sıfırdan oluşacak.",
                "Usage history was cleared; the previous period was discarded and a new starting rhythm will be built from scratch.");
        }
        else if (summary.MeasurementState == RhythmMeasurementState.ConfirmedZero)
        {
            RhythmInsightText = L(
                $"Ölçüm çalıştı; son dönemde {summary.CurrentObservedDays} geçerli günde ön plan süresi kaydedilmedi.",
                $"Measurement worked; no foreground time was recorded across {summary.CurrentObservedDays} valid days in the current period.");
        }
        else if (summary.MeasurementState == RhythmMeasurementState.Collecting)
        {
            RhythmInsightText = L(
                $"Başlangıç ritmin oluşuyor · {summary.BaselineDays}/7 gün tamamlandı.",
                $"Your starting rhythm is taking shape · {summary.BaselineDays}/7 days complete.");
        }
        else if (summary.WeekChangePercent is { } weeklyChange)
        {
            RhythmInsightText = weeklyChange <= 0
                ? L($"Günlük ortalaman önceki haftaya göre %{Math.Abs(weeklyChange):0} daha sakin.", $"Your daily average is {Math.Abs(weeklyChange):0}% lighter than last week.")
                : L($"Günlük ortalaman önceki haftaya göre %{weeklyChange:0} yükseldi; yalnızca fark etmen yeterli.", $"Your daily average rose {weeklyChange:0}% from last week; noticing it is enough.");
        }
        else
        {
            RhythmInsightText = L("Karşılaştırma için bir önceki haftanın verisi bekleniyor.", "Waiting for a previous week to compare.");
        }

        if (summary.RisingApplication is { } rising && summary.IsBaselineReady)
        {
            RhythmInsightText += L($" En çok yükselen: {rising}.", $" Biggest increase: {rising}.");
        }
        if (summary.FallingApplication is { } falling && summary.IsBaselineReady)
        {
            RhythmInsightText += L($" En çok azalan: {falling}.", $" Biggest decrease: {falling}.");
        }

        bool hasComparablePeriods = summary.CurrentObservedDays >= 3 && summary.PreviousObservedDays >= 3;
        _suggestedReductionPercent = summary.IsBaselineReady && hasComparablePeriods && summary.WeekChangePercent is > 0
            ? summary.WeekChangePercent >= 20 ? 10 : 5
            : null;
        CanApplyRhythmSuggestion = _suggestedReductionPercent is { } suggestion &&
            suggestion != _settings.WeeklyReductionGoalPercent;
        RhythmSuggestionPreviewText = _suggestedReductionPercent is { } suggested
            ? L(
                $"Dayanak: {summary.CurrentObservedDays} geçerli gün · {_settings.WeeklyReductionGoalPercent}% → {suggested}% daha az · yalnız bu hedef şimdi değişir",
                $"Basis: {summary.CurrentObservedDays} valid days · {_settings.WeeklyReductionGoalPercent}% → {suggested}% less · only this goal changes now")
            : _usageReadFailed
                ? L("Veri okunamadığı için öneri kapalı.", "Suggestion is disabled because the data could not be read.")
                : summary.MeasurementState == RhythmMeasurementState.Disabled
                    ? L("Ölçüm kapalı olduğu için öneri oluşturulmadı.", "No suggestion was created because measurement is off.")
                    : summary.BaselineDays < 7
                        ? L($"Öneri için {7 - summary.BaselineDays} geçerli gün daha gerekli.", $"{7 - summary.BaselineDays} more valid days are needed for a suggestion.")
                        : !hasComparablePeriods
                            ? L("Öneri için mevcut ve önceki dönemde en az üçer geçerli gün gerekli.", "A suggestion needs at least three valid days in both the current and previous periods.")
                            : L("Yeni öneri için anlamlı bir yükseliş bekleniyor.", "Waiting for a meaningful increase before offering a new suggestion.");

        CultureInfo periodCulture = CultureInfo.GetCultureInfo(
            _settings.Language == LanguagePreference.English ? "en-US" : "tr-TR");
        RhythmComparisonPeriodText = L(
            $"Karşılaştırma · {summary.CurrentPeriodFrom.ToString("dd MMM", periodCulture)}–{summary.CurrentPeriodUntil.ToString("dd MMM", periodCulture)}: {summary.CurrentObservedDays}/7 geçerli gün · önceki {summary.PreviousPeriodFrom.ToString("dd MMM", periodCulture)}–{summary.PreviousPeriodUntil.ToString("dd MMM", periodCulture)}: {summary.PreviousObservedDays}/7",
            $"Comparison · {summary.CurrentPeriodFrom.ToString("MMM dd", periodCulture)}–{summary.CurrentPeriodUntil.ToString("MMM dd", periodCulture)}: {summary.CurrentObservedDays}/7 valid days · previous {summary.PreviousPeriodFrom.ToString("MMM dd", periodCulture)}–{summary.PreviousPeriodUntil.ToString("MMM dd", periodCulture)}: {summary.PreviousObservedDays}/7");
        RhythmMetricExplanationText = L(
            "Farkındalık ön plandaki uygulama süresini; kural sayacı yalnız eşleşen uygulama erişimini; odak ise etkin odak oturumunu ölçer.",
            "Awareness measures foreground app time; the rule counter measures only matching app access; focus measures an active focus session.");
        BuildRhythmFirstStep(summary);

        RhythmGoalStatusText = FromDisplayGoal(ReductionGoal) == 0
            ? BuildStreakStatus(streak)
            : !summary.IsBaselineReady
                ? L("Hedefin başlangıç ritmi tamamlanınca devreye girecek.", "Your goal will begin after the starting rhythm is ready.")
                : summary.IsGoalMet
                    ? L($"Hedef ritminde · günlük {UsageHistoryFormatting.FormatDuration(summary.GoalDailySeconds)}", $"On target · {UsageHistoryFormatting.FormatDuration(summary.GoalDailySeconds)} daily")
                    : L($"Nazik hedef · günlük {UsageHistoryFormatting.FormatDuration(summary.GoalDailySeconds)}", $"Gentle target · {UsageHistoryFormatting.FormatDuration(summary.GoalDailySeconds)} daily");

        RhythmPeakHourText = summary.PeakHour is { } peakHour
            ? $"{peakHour:00}:00–{(peakHour + 1) % 24:00}:00"
            : L("Veri oluşuyor", "Building data");
        RhythmPeakHourDetailText = summary.PeakHour is not null
            ? UsageHistoryFormatting.FormatDuration(summary.PeakHourSeconds)
            : L("Saatlik ölçüm yeni başladı", "Hourly tracking has just started");
        RhythmWeekPatternText = summary.WeekendDifferencePercent is { } weekendDifference
            ? weekendDifference >= 0
                ? L($"Hafta sonu +%{weekendDifference:0}", $"Weekend +{weekendDifference:0}%")
                : L($"Hafta içi +%{Math.Abs(weekendDifference):0}", $"Weekdays +{Math.Abs(weekendDifference):0}%")
            : L("Veri oluşuyor", "Building data");
        RhythmWeekPatternDetailText = summary.WeekendDifferencePercent is not null
            ? L(
                $"Hafta içi {UsageHistoryFormatting.FormatDuration(summary.WeekdayDailyAverageSeconds)} · hafta sonu {UsageHistoryFormatting.FormatDuration(summary.WeekendDailyAverageSeconds)}",
                $"Weekdays {UsageHistoryFormatting.FormatDuration(summary.WeekdayDailyAverageSeconds)} · weekend {UsageHistoryFormatting.FormatDuration(summary.WeekendDailyAverageSeconds)}")
            : L($"{summary.WeekdayObservedDays} hafta içi · {summary.WeekendObservedDays} hafta sonu günü", $"{summary.WeekdayObservedDays} weekday · {summary.WeekendObservedDays} weekend days");

        OnPropertyChanged(nameof(RhythmBaselineText));
        OnPropertyChanged(nameof(RhythmWeekChangeText));
        OnPropertyChanged(nameof(RhythmPlanAlignedText));
        OnPropertyChanged(nameof(RhythmReclaimedText));
        OnPropertyChanged(nameof(RhythmFocusText));
        OnPropertyChanged(nameof(RhythmInsightText));
        OnPropertyChanged(nameof(RhythmGoalStatusText));
        OnPropertyChanged(nameof(RhythmPeakHourText));
        OnPropertyChanged(nameof(RhythmPeakHourDetailText));
        OnPropertyChanged(nameof(RhythmWeekPatternText));
        OnPropertyChanged(nameof(RhythmWeekPatternDetailText));
        OnPropertyChanged(nameof(RhythmStreakText));
        OnPropertyChanged(nameof(RhythmBestStreakText));
        OnPropertyChanged(nameof(RhythmProtectorText));
        OnPropertyChanged(nameof(RhythmTodayProgressText));
        OnPropertyChanged(nameof(RhythmSuggestionPreviewText));
        OnPropertyChanged(nameof(RhythmComparisonPeriodText));
        OnPropertyChanged(nameof(RhythmMetricExplanationText));
        OnPropertyChanged(nameof(RhythmFirstStepTitle));
        OnPropertyChanged(nameof(RhythmFirstStepText));
        OnPropertyChanged(nameof(RhythmFirstStepActionText));
        OnPropertyChanged(nameof(RhythmNextAction));
        OnPropertyChanged(nameof(HasRhythmFirstStep));
        OnPropertyChanged(nameof(RhythmWeekSymbolsText));
        OnPropertyChanged(nameof(CanApplyRhythmSuggestion));
        OnPropertyChanged(nameof(RhythmReachedMilestone));
    }

    private void NotifyRuntimeHealth()
    {
        OnPropertyChanged(nameof(LocalDataHealthText));
        OnPropertyChanged(nameof(MeasurementHealthText));
        OnPropertyChanged(nameof(MeasurementHealthDetailText));
        OnPropertyChanged(nameof(LocalSaveHealthText));
        OnPropertyChanged(nameof(LocalSaveHealthDetailText));
    }

    private void BuildRhythmFirstStep(RhythmSummary summary)
    {
        if (_usageReadFailed)
        {
            SetRhythmFirstStep(
                L("Veriye ulaşılamıyor", "Data is unavailable"),
                L("Ritim sonuçları tahmin edilmedi. Dosya erişimini düzelttikten sonra yeniden dene.", "Rhythm results were not guessed. Try again after fixing file access."),
                RhythmFirstStepAction.RetryData,
                L("Yeniden dene", "Try again"));
            return;
        }

        if (summary.MeasurementState == RhythmMeasurementState.Disabled)
        {
            SetRhythmFirstStep(
                L("İlk adım: yerel ölçümü aç", "First step: enable local measurement"),
                L("Veri yalnız bu cihazda tutulur. Ölçümü reddetmen planları ve korumayı devre dışı bırakmaz.", "Data stays on this device. Declining measurement does not disable plans or protection."),
                RhythmFirstStepAction.EnableMeasurement,
                L("Ölçümü etkinleştir", "Enable measurement"));
            return;
        }

        if (summary.MeasurementState == RhythmMeasurementState.Ready && !_usageStore.LastLoadRecoveredFromBackup)
        {
            SetRhythmFirstStep("—", "—", RhythmFirstStepAction.None, "—");
            return;
        }

        RhythmFirstStepAction action = IsInsightsMode
            ? RhythmFirstStepAction.ReviewSummary
            : IsFamilyMode
                ? RhythmFirstStepAction.ReviewPlan
                : RhythmFirstStepAction.StartFocus;
        string actionText = action switch
        {
            RhythmFirstStepAction.ReviewSummary => L("Bugünü değerlendir", "Review today"),
            RhythmFirstStepAction.ReviewPlan => L("Bugünkü planı incele", "Review today's plan"),
            _ => L("25 dk odak başlat", "Start 25 min focus")
        };
        string detail = _usageStore.LastLoadRecoveredFromBackup
            ? L("Veri yerel yedekten kurtarıldı. Devam etmeden önce bugünkü akışı gözden geçir.", "Data was recovered from a local backup. Review today's flow before continuing.")
            : summary.MeasurementState == RhythmMeasurementState.Cleared
                ? L("Geçmiş silme tamamlandı. Yeni ritim ancak bundan sonraki ölçülmüş günlerden oluşur.", "History deletion is complete. A new rhythm will use only measured days from now on.")
                : summary.MeasurementState == RhythmMeasurementState.ConfirmedZero
                ? L("Bu gerçek bir ölçülmüş sıfırdır; iyileşme yüzdesi olarak yorumlanmadı.", "This is a confirmed measured zero; it was not presented as an improvement percentage.")
                : L($"{summary.BaselineDays}/7 geçerli gün hazır. Küçük bir adım at; ritim gerisini baskı kurmadan tamamlar.", $"{summary.BaselineDays}/7 valid days are ready. Take one small step and let rhythm fill in without pressure.");
        SetRhythmFirstStep(
            L("İlk haftan şekilleniyor", "Your first week is taking shape"),
            detail,
            action,
            actionText);
    }

    private void SetRhythmFirstStep(
        string title,
        string text,
        RhythmFirstStepAction action,
        string actionText)
    {
        RhythmFirstStepTitle = title;
        RhythmFirstStepText = text;
        RhythmNextAction = action;
        RhythmFirstStepActionText = actionText;
    }

    public void SelectRhythmDay(RhythmDayRow selected)
    {
        foreach (RhythmDayRow row in RhythmDays) row.IsSelected = ReferenceEquals(row, selected);
        SelectedRhythmDayText = selected.DetailText;
    }

    private int? SuggestedReductionPercent() => _suggestedReductionPercent;

    private string BuildStreakStatus(RhythmStreakSummary streak)
    {
        string goal = streak.Goal switch
        {
            RhythmGoalKind.ReviewSummary => L("günlük özeti incele", "review the daily summary"),
            RhythmGoalKind.CompleteFocus => L("bir odak oturumu tamamla", "complete a focus session"),
            _ => L("günlük dengeni koru", "keep your daily balance")
        };
        string today = streak.TodayOutcome switch
        {
            RhythmDayOutcome.Success => L("Bugünün ritmi tamamlandı", "Today's rhythm is complete"),
            RhythmDayOutcome.Rest => L("Bugün dinlenme günü", "Today is a rest day"),
            RhythmDayOutcome.Excused => L("Bugün ritmi etkilemeyecek", "Today will not affect your rhythm"),
            RhythmDayOutcome.Protected => L("Ritim Koruyucu kullanıldı", "Rhythm Protector used"),
            RhythmDayOutcome.Unobserved => L("Bugün henüz değerlendirilemiyor", "Today cannot be evaluated yet"),
            _ => L($"Bugünün hedefi: {goal}", $"Today's goal: {goal}")
        };
        string milestone = streak.ReachedMilestone is { } value
            ? L($" · {value} günlük filiz", $" · {value}-day sprout")
            : string.Empty;
        int recentSuccesses = RhythmDays.Count(day => day.Result.Outcome == RhythmDayOutcome.Success);
        string comeback = streak.CurrentStreak == 0 && recentSuccesses > 0
            ? L($" · Son 7 günde {recentSuccesses} gerçek başarı; bugün küçük bir adımla dön", $" · {recentSuccesses} real wins in the last 7 days; return with one small step today")
            : string.Empty;
        return $"{today} · {L("Seri", "Streak")} {streak.CurrentStreak} · {L("En iyi", "Best")} {streak.BestStreak} · {L("Koruyucu", "Protector")} {streak.Protectors}/2{milestone}{comeback}";
    }

    private async Task RecordPolicyChangeAsync()
    {
        UsageLedger ledger = await _usageStore.LoadAsync();
        ledger.RecentEvents.Add(new UsageEventRecord
        {
            OccurredAtUtc = DateTimeOffset.UtcNow,
            Kind = UsageEventKind.PolicyChanged
        });
        if (ledger.RecentEvents.Count > 200)
        {
            ledger.RecentEvents.RemoveRange(0, ledger.RecentEvents.Count - 200);
        }
        await _usageStore.SaveAsync(ledger);
        _lastUsageLedger = ledger;
        BuildUsageHistory(ledger);
    }

    public void SelectHistoryDay(UsageHistoryDayRow selectedDay)
    {
        foreach (UsageHistoryDayRow day in HistoryDays)
        {
            day.IsSelected = ReferenceEquals(day, selectedDay);
        }

        SelectedHistoryDaySummaryText = selectedDay.SummaryText;
    }

    private static AppUsageHistoryRow CreateAppUsageRow(
        int rank,
        string name,
        long usedSeconds,
        double relativePercent,
        DoubleCollection? trendValues = null,
        string applicationId = "")
    {
        ImageSource? cachedIcon = ApplicationIconProvider.GetCachedIcon(name);
        AppUsageHistoryRow row = new()
        {
            Rank = rank,
            ApplicationId = applicationId,
            Name = name,
            UsedSeconds = usedSeconds,
            RelativePercent = relativePercent,
            Icon = cachedIcon,
            FallbackBrush = ApplicationIconProvider.GetFallbackBrush(name),
            TrendValues = trendValues ?? []
        };

        if (cachedIcon is null)
        {
            _ = Task.Run(async () =>
            {
                ImageSource? icon = await ApplicationIconProvider.GetIconAsync(name).ConfigureAwait(false);
                if (icon is not null && System.Windows.Application.Current?.Dispatcher is { } dispatcher)
                {
                    await dispatcher.InvokeAsync(() => row.Icon = icon);
                }
            });
        }

        return row;
    }

    private static bool SettingsEquivalent(ControlSettings left, ControlSettings right)
    {
        ControlSettings leftCopy = CloneSettings(left);
        ControlSettings rightCopy = CloneSettings(right);
        leftCopy.PendingChange = null;
        rightCopy.PendingChange = null;
        return JsonSerializer.Serialize(leftCopy, ComparableJsonOptions) ==
            JsonSerializer.Serialize(rightCopy, ComparableJsonOptions);
    }

    private static void MergeImmediateChangesIntoPendingTarget(
        ControlSettings current,
        ControlSettings desired,
        ControlSettings target)
    {
        if (current.Mode != desired.Mode) target.Mode = desired.Mode;
        if (current.DeviceName != desired.DeviceName) target.DeviceName = desired.DeviceName;
        if (current.DefaultDailyLimitMinutes != desired.DefaultDailyLimitMinutes) target.DefaultDailyLimitMinutes = desired.DefaultDailyLimitMinutes;
        if (current.LimitAction != desired.LimitAction) target.LimitAction = desired.LimitAction;
        if (current.Theme != desired.Theme) target.Theme = desired.Theme;
        if (current.Language != desired.Language) target.Language = desired.Language;
        if (current.StartWithWindows != desired.StartWithWindows) target.StartWithWindows = desired.StartWithWindows;
        if (current.AwarenessTrackingEnabled != desired.AwarenessTrackingEnabled) target.AwarenessTrackingEnabled = desired.AwarenessTrackingEnabled;
        if (current.UsageRetentionDays != desired.UsageRetentionDays) target.UsageRetentionDays = desired.UsageRetentionDays;
        if (current.PersonalChangeDelayMinutes != desired.PersonalChangeDelayMinutes) target.PersonalChangeDelayMinutes = desired.PersonalChangeDelayMinutes;
        if (current.StrictPersonalMode != desired.StrictPersonalMode) target.StrictPersonalMode = desired.StrictPersonalMode;
        if (current.PersonalProtectionLevel != desired.PersonalProtectionLevel) target.PersonalProtectionLevel = desired.PersonalProtectionLevel;
        if (current.WeeklyReductionGoalPercent != desired.WeeklyReductionGoalPercent) target.WeeklyReductionGoalPercent = desired.WeeklyReductionGoalPercent;
        if (!JsonEquivalent(current.AdminPin, desired.AdminPin)) target.AdminPin = desired.AdminPin;
        if (!JsonEquivalent(current.WarningMinutes, desired.WarningMinutes)) target.WarningMinutes = [.. desired.WarningMinutes];
        if (current.WebGuardEnabled != desired.WebGuardEnabled) target.WebGuardEnabled = desired.WebGuardEnabled;
        if (current.SafeSearchEnforced != desired.SafeSearchEnforced) target.SafeSearchEnforced = desired.SafeSearchEnforced;
        if (current.BlockShortFormVideo != desired.BlockShortFormVideo) target.BlockShortFormVideo = desired.BlockShortFormVideo;
        if (!(current.BlockedWebDomains ?? []).SequenceEqual(desired.BlockedWebDomains ?? [], StringComparer.OrdinalIgnoreCase))
            target.BlockedWebDomains = [.. (desired.BlockedWebDomains ?? [])];

        MergeChangedItems(
            current.Schedule,
            desired.Schedule,
            target.Schedule,
            item => item.Day,
            CloneDaySchedule);
        MergeChangedItems(
            current.TemporaryAllowances,
            desired.TemporaryAllowances,
            target.TemporaryAllowances,
            item => item.Id,
            CloneTemporaryAllowance);
        MergeChangedItems(
            current.AppRules,
            desired.AppRules,
            target.AppRules,
            item => item.Id,
            CloneAppRule);
    }

    private static void MergeChangedItems<T, TKey>(
        IReadOnlyCollection<T> current,
        IReadOnlyCollection<T> desired,
        List<T> target,
        Func<T, TKey> keySelector,
        Func<T, T> clone)
        where TKey : notnull
    {
        Dictionary<TKey, T> currentByKey = current.ToDictionary(keySelector);
        Dictionary<TKey, T> desiredByKey = desired.ToDictionary(keySelector);

        foreach (TKey removedKey in currentByKey.Keys.Except(desiredByKey.Keys))
        {
            target.RemoveAll(item => EqualityComparer<TKey>.Default.Equals(keySelector(item), removedKey));
        }

        foreach ((TKey key, T desiredItem) in desiredByKey)
        {
            if (currentByKey.TryGetValue(key, out T? currentItem) && JsonEquivalent(currentItem, desiredItem))
            {
                continue;
            }

            int targetIndex = target.FindIndex(item => EqualityComparer<TKey>.Default.Equals(keySelector(item), key));
            if (targetIndex >= 0)
            {
                target[targetIndex] = clone(desiredItem);
            }
            else
            {
                target.Add(clone(desiredItem));
            }
        }
    }

    private static bool JsonEquivalent<T>(T left, T right) =>
        JsonSerializer.Serialize(left) == JsonSerializer.Serialize(right);

    public async Task CancelPendingChangeAsync()
    {
        if (_settings.PendingChange is null)
        {
            return;
        }

        _settings.PendingChange = null;
        await SaveUserSettingsAsync(_settings);
        NotifyPendingChange();
        StatusMessage = L("Bekleyen değişiklik iptal edildi", "Pending change canceled");
    }

#if KVIETA_DEVELOPMENT_BUILD
    public async Task<bool> ForceApplyPendingForTestingAsync()
    {
        if (_settings.PendingChange is null)
        {
            StatusMessage = L("Atlanacak bekleyen değişiklik yok", "There is no pending change to skip");
            return false;
        }

        _settings.PendingChange.ApplyAfterUtc = DateTimeOffset.UtcNow.AddSeconds(-1);
        await SaveUserSettingsAsync(_settings);
        await InitializeAsync();
        StatusMessage = L("Test atlaması · Bekleyen değişiklik hemen uygulandı", "Test bypass · Pending change applied now");
        return true;
    }
#endif

    public void ChangeLanguage(LanguagePreference language)
    {
        bool usesDefaultDeviceName = DeviceName is "Kardeş Bilgisayarı" or "Oyun Bilgisayarı" or "Bu Bilgisayar" or "This Computer";
        int changeDelayMinutes = FromDisplayDelay(ChangeDelay);
        int reductionGoalPercent = FromDisplayGoal(ReductionGoal);
        int retentionDays = FromDisplayRetention(RetentionPeriod);
        LimitReachedAction currentAction = FromDisplayAction(LimitAction);
        ThemePreference currentTheme = FromDisplayTheme(ThemeMode);
        List<DaySchedule> schedule = ScheduleRows.Select(row =>
        {
            row.TryBuild(out DaySchedule day);
            return day;
        }).ToList();
        List<AppRule> rules = AppRules.Select(row => row.ToModel()).ToList();

        LocalizationService.SetLanguage(System.Windows.Application.Current, language);
        if (usesDefaultDeviceName)
        {
            DeviceName = LocalizationService.Get("DefaultDeviceName");
        }
        RefreshLocalizedCollections(currentAction, currentTheme, reductionGoalPercent);
        RefreshRetentionOptions(retentionDays);
        ChangeDelay = ToDisplayDelay(changeDelayMinutes);

        ScheduleRows.Clear();
        foreach (DaySchedule day in schedule)
        {
            ScheduleRows.Add(new DayScheduleRow(day));
        }

        AppRules.Clear();
        foreach (AppRule rule in rules)
        {
            AppRules.Add(new AppRuleRow(rule));
        }

        OnPropertyChanged(nameof(AdminPinActionText));
        OnPropertyChanged(nameof(UsageModeText));
        OnPropertyChanged(nameof(BuildInformationText));
        OnPropertyChanged(nameof(InstallationInformationText));
        OnPropertyChanged(nameof(TodayDescriptionText));
        OnPropertyChanged(nameof(RhythmPlanMetricLabel));
        NotifyPendingChange();
        if (_lastUsageLedger is not null)
        {
            BuildUsageHistory(_lastUsageLedger);
            BuildRhythm(_lastUsageLedger);
        }
        RefreshOverview();
        RefreshPhoneCompanionState();
        StatusMessage = language == LanguagePreference.English ? "Language changed" : "Dil değiştirildi";
    }

    private void RefreshLocalizedCollections(LimitReachedAction action, ThemePreference theme, int reductionGoalPercent)
    {
        LimitActions.Clear();
        LimitActions.Add(LocalizationService.Get("BlockScreen"));
        LimitActions.Add(LocalizationService.Get("WindowsLock"));
        ThemeModes.Clear();
        ThemeModes.Add(LocalizationService.Get("System"));
        ThemeModes.Add(LocalizationService.Get("Light"));
        ThemeModes.Add(LocalizationService.Get("Dark"));
        LimitAction = ToDisplayAction(action);
        ThemeMode = ToDisplayTheme(theme);
        int delayMinutes = FromDisplayDelay(ChangeDelay);
        ChangeDelayOptions.Clear();
        ChangeDelayOptions.Add(LocalizationService.Get("Delay15Minutes"));
        ChangeDelayOptions.Add(LocalizationService.Get("Delay1Hour"));
        ChangeDelayOptions.Add(LocalizationService.Get("DelayNextDay"));
        ChangeDelay = ToDisplayDelay(delayMinutes);
        ReductionGoalOptions.Clear();
        ReductionGoalOptions.Add(ToDisplayGoal(0));
        ReductionGoalOptions.Add(ToDisplayGoal(5));
        ReductionGoalOptions.Add(ToDisplayGoal(10));
        ReductionGoalOptions.Add(ToDisplayGoal(15));
        ReductionGoal = ToDisplayGoal(reductionGoalPercent);
        RefreshDailyRhythmGoalOptions();
    }

    private void RefreshDailyRhythmGoalOptions()
    {
        (FocusRhythmTargetKind kind, int value) selected = FromDisplayDailyRhythmGoal(DailyRhythmGoal);
        DailyRhythmGoalOptions.Clear();
        if (IsFlexiblePersonalMode)
        {
            DailyRhythmGoalOptions.Add(ToDisplayDailyRhythmGoal(FocusRhythmTargetKind.Minutes, 10));
            DailyRhythmGoalOptions.Add(ToDisplayDailyRhythmGoal(FocusRhythmTargetKind.Minutes, 25));
            DailyRhythmGoalOptions.Add(ToDisplayDailyRhythmGoal(FocusRhythmTargetKind.Minutes, 50));
            DailyRhythmGoalOptions.Add(ToDisplayDailyRhythmGoal(FocusRhythmTargetKind.Sessions, 1));
            DailyRhythmGoalOptions.Add(ToDisplayDailyRhythmGoal(FocusRhythmTargetKind.Sessions, 2));
            DailyRhythmGoal = ToDisplayDailyRhythmGoal(selected.kind, selected.value);
        }
        else
        {
            DailyRhythmGoalOptions.Add(IsInsightsMode
                ? L("Günlük özeti değerlendir", "Review daily summary")
                : L("Günlük dengeni koru", "Keep daily balance"));
            DailyRhythmGoal = DailyRhythmGoalOptions[0];
        }
    }

    private void RefreshRetentionOptions(int retentionDays)
    {
        RetentionOptions.Clear();
        RetentionOptions.Add(ToDisplayRetention(30));
        RetentionOptions.Add(ToDisplayRetention(90));
        RetentionOptions.Add(ToDisplayRetention(180));
        RetentionPeriod = ToDisplayRetention(retentionDays);
    }

    private void NotifyPendingChange()
    {
        OnPropertyChanged(nameof(HasPendingChange));
        OnPropertyChanged(nameof(HeaderStatusText));
        OnPropertyChanged(nameof(PendingChangeText));
        OnPropertyChanged(nameof(PendingApplyTimeText));
        OnPropertyChanged(nameof(PendingChangeDetails));
    }

    private string BuildPendingStatusMessage()
    {
        PendingPolicyChange? pending = _settings.PendingChange;
        if (pending is null)
        {
            return string.Empty;
        }

        List<DayOfWeek> changedDays = GetChangedScheduleDays(_settings, pending.TargetSettings);
        string subject = changedDays.Count switch
        {
            1 => $"{GetDayName(changedDays[0])} {L("planı", "plan")}",
            > 1 => $"{changedDays.Count} {L("günün planı", "day plans")}",
            _ => L("Kural değişikliği", "Rule change")
        };
        return $"{subject} {L("bekliyor", "is waiting")} · {pending.ApplyAfterUtc.ToLocalTime():dd.MM HH:mm}";
    }

    private string BuildPendingChangeDetails()
    {
        PendingPolicyChange? pending = _settings.PendingChange;
        if (pending is null)
        {
            return string.Empty;
        }

        List<string> details = [];
        if (_settings.Mode != pending.TargetSettings.Mode)
        {
            string currentMode = ModeDisplayName(_settings.Mode);
            string targetMode = ModeDisplayName(pending.TargetSettings.Mode);
            details.Add($"• {LocalizationService.Get("UsageMode")} · {currentMode} → {targetMode}");
        }

        Dictionary<DayOfWeek, DaySchedule> currentDays = _settings.Schedule.ToDictionary(day => day.Day);
        foreach (DaySchedule targetDay in pending.TargetSettings.Schedule.OrderBy(day => day.Day == DayOfWeek.Sunday ? 7 : (int)day.Day))
        {
            if (!currentDays.TryGetValue(targetDay.Day, out DaySchedule? currentDay))
            {
                continue;
            }

            List<string> changes = [];
            if (currentDay.IsEnabled != targetDay.IsEnabled)
            {
                changes.Add(targetDay.IsEnabled ? L("açılacak", "will be enabled") : L("kapatılacak", "will be disabled"));
            }

            if (currentDay.DailyLimitMinutes != targetDay.DailyLimitMinutes)
            {
                changes.Add($"{L("limit", "limit")} {currentDay.DailyLimitMinutes} → {targetDay.DailyLimitMinutes} {LocalizationService.Get("MinuteShort")}");
            }

            if (currentDay.AllowedFrom != targetDay.AllowedFrom || currentDay.AllowedUntil != targetDay.AllowedUntil)
            {
                changes.Add($"{currentDay.AllowedFrom:HH\\:mm}–{currentDay.AllowedUntil:HH\\:mm} → {targetDay.AllowedFrom:HH\\:mm}–{targetDay.AllowedUntil:HH\\:mm}");
            }

            if (changes.Count > 0)
            {
                DateTimeOffset firstImpact = GetFirstImpact(targetDay, pending.ApplyAfterUtc.ToLocalTime());
                details.Add($"• {GetDayName(targetDay.Day)} · {string.Join(", ", changes)} · {L("ilk etki", "first effect")} {firstImpact:dd.MM HH:mm}");
            }
        }

        Dictionary<Guid, TemporaryAllowance> currentAllowances = _settings.TemporaryAllowances.ToDictionary(item => item.Id);
        foreach (TemporaryAllowance allowance in pending.TargetSettings.TemporaryAllowances.OrderBy(item => item.Date).ThenBy(item => item.AllowedFrom))
        {
            if (!currentAllowances.TryGetValue(allowance.Id, out TemporaryAllowance? current) ||
                current.Date != allowance.Date || current.AllowedFrom != allowance.AllowedFrom ||
                current.AllowedUntil != allowance.AllowedUntil || current.BonusMinutes != allowance.BonusMinutes)
            {
                string note = string.IsNullOrWhiteSpace(allowance.Note) ? string.Empty : $" · {allowance.Note}";
                details.Add($"• {L("Geçici izin", "Temporary allowance")} · {allowance.Date:dd.MM} {allowance.AllowedFrom:HH\\:mm}–{allowance.AllowedUntil:HH\\:mm} · +{allowance.BonusMinutes} {LocalizationService.Get("MinuteShort")}{note}");
            }
        }

        if (_settings.StartWithWindows != pending.TargetSettings.StartWithWindows)
        {
            details.Add($"• {LocalizationService.Get("StartWithWindows")} · {(pending.TargetSettings.StartWithWindows ? LocalizationService.Get("Enabled") : L("Kapalı", "Off"))}");
        }

        if (_settings.StrictPersonalMode != pending.TargetSettings.StrictPersonalMode)
        {
            details.Add($"• {LocalizationService.Get("StrictPersonalMode")} · {(pending.TargetSettings.StrictPersonalMode ? LocalizationService.Get("Enabled") : L("Kapatılacak", "Will be disabled"))}");
        }

        if (_settings.PersonalChangeDelayMinutes != pending.TargetSettings.PersonalChangeDelayMinutes)
        {
            details.Add($"• {LocalizationService.Get("RelaxationDelay")} · {FormatDelay(_settings.PersonalChangeDelayMinutes)} → {FormatDelay(pending.TargetSettings.PersonalChangeDelayMinutes)}");
        }

        Dictionary<string, AppRule> currentRules = _settings.AppRules.ToDictionary(rule => rule.ExecutablePath, StringComparer.OrdinalIgnoreCase);
        Dictionary<string, AppRule> targetRules = pending.TargetSettings.AppRules.ToDictionary(rule => rule.ExecutablePath, StringComparer.OrdinalIgnoreCase);
        foreach (AppRule targetRule in pending.TargetSettings.AppRules)
        {
            if (!currentRules.TryGetValue(targetRule.ExecutablePath, out AppRule? currentRule) ||
                currentRule.Mode != targetRule.Mode ||
                currentRule.DailyLimitMinutes != targetRule.DailyLimitMinutes)
            {
                details.Add($"• {targetRule.Name} · {L("uygulama kuralı değişecek", "application rule will change")}");
            }
        }

        foreach (AppRule currentRule in _settings.AppRules)
        {
            if (!targetRules.ContainsKey(currentRule.ExecutablePath))
            {
                details.Add($"• {currentRule.Name} · {L("uygulama kuralı kaldırılacak", "application rule will be removed")}");
            }
        }

        if (details.Count == 0)
        {
            details.Add($"• {L("Kural ayarları güncellenecek", "Rule settings will be updated")}");
        }

        return string.Join(Environment.NewLine, details);
    }

    private static string FormatDelay(int minutes) => minutes switch
    {
        1440 => LocalizationService.Get("DelayNextDay"),
        60 => LocalizationService.Get("Delay1Hour"),
        15 => LocalizationService.Get("Delay15Minutes"),
        _ => $"{minutes} {LocalizationService.Get("MinuteShort")}"
    };

    private static List<DayOfWeek> GetChangedScheduleDays(ControlSettings current, ControlSettings target)
    {
        Dictionary<DayOfWeek, DaySchedule> currentDays = current.Schedule.ToDictionary(day => day.Day);
        return target.Schedule
            .Where(day => currentDays.TryGetValue(day.Day, out DaySchedule? old) &&
                (old.IsEnabled != day.IsEnabled || old.DailyLimitMinutes != day.DailyLimitMinutes || old.AllowedFrom != day.AllowedFrom || old.AllowedUntil != day.AllowedUntil))
            .Select(day => day.Day)
            .Distinct()
            .ToList();
    }

    private static DateTimeOffset GetFirstImpact(DaySchedule targetDay, DateTimeOffset applyAt)
    {
        DateTime localDate = applyAt.LocalDateTime.Date;
        for (int offset = 0; offset <= 7; offset++)
        {
            DateTime date = localDate.AddDays(offset);
            if (date.DayOfWeek != targetDay.Day)
            {
                continue;
            }

            DateTime candidate = date.Add(targetDay.AllowedFrom.ToTimeSpan());
            if (candidate >= applyAt.LocalDateTime)
            {
                return new DateTimeOffset(candidate, applyAt.Offset);
            }

            if (offset == 0 && targetDay.IsEnabled)
            {
                return applyAt;
            }
        }

        return applyAt;
    }

    private static string GetDayName(DayOfWeek day) => new DayScheduleRow(new DaySchedule { Day = day }).DayName;

    private void LoadPolicyRows(ControlSettings settings)
    {
        ScheduleRows.Clear();
        foreach (DaySchedule schedule in settings.Schedule.OrderBy(item => item.Day == DayOfWeek.Sunday ? 7 : (int)item.Day))
        {
            ScheduleRows.Add(new DayScheduleRow(schedule));
        }

        TemporaryAllowances.Clear();
        foreach (TemporaryAllowance allowance in settings.TemporaryAllowances
                     .Where(item => item.Date >= DateOnly.FromDateTime(DateTime.Today))
                     .OrderBy(item => item.Date)
                     .ThenBy(item => item.AllowedFrom))
        {
            TemporaryAllowances.Add(new TemporaryAllowanceRow(allowance));
        }

        AppRules.Clear();
        foreach (AppRule rule in settings.AppRules)
        {
            AppRules.Add(new AppRuleRow(rule));
        }

        WebGuardEnabled = settings.WebGuardEnabled;
        SafeSearchEnforced = settings.SafeSearchEnforced;
        BlockShortFormVideo = settings.BlockShortFormVideo;
        WebGuardEnabled = settings.WebGuardEnabled; // Preserve the master switch after child setters.
        BlockedWebDomains.Clear();
        foreach (string domain in settings.BlockedWebDomains ?? [])
        {
            BlockedWebDomains.Add(domain);
        }
        OnPropertyChanged(nameof(BlockedWebDomainCount));
        OnPropertyChanged(nameof(HasWebRestrictions));
    }

    private static int FromDisplayDelay(string delay) => delay switch
    {
        var value when value == LocalizationService.Get("Delay15Minutes") => 15,
        var value when value == LocalizationService.Get("DelayNextDay") => 1440,
        _ => 60
    };

    private static string ToDisplayDelay(int minutes) => minutes switch
    {
        15 => LocalizationService.Get("Delay15Minutes"),
        1440 => LocalizationService.Get("DelayNextDay"),
        _ => LocalizationService.Get("Delay1Hour")
    };

    private static int FromDisplayGoal(string goal) => goal switch
    {
        var value when value == ToDisplayGoal(5) => 5,
        var value when value == ToDisplayGoal(10) => 10,
        var value when value == ToDisplayGoal(15) => 15,
        _ => 0
    };

    private static string ToDisplayGoal(int percent) => percent == 0
        ? LocalizationService.Get("RhythmNoGoal")
        : string.Format(LocalizationService.Get("RhythmGoalLessFormat"), percent);

    private static (FocusRhythmTargetKind Kind, int Value) FromDisplayDailyRhythmGoal(string value) =>
        SupportedDailyRhythmGoals.FirstOrDefault(option =>
            string.Equals(ToDisplayDailyRhythmGoal(option.Kind, option.Value), value, StringComparison.CurrentCulture)) is var selected &&
        selected != default
            ? selected
            : (FocusRhythmTargetKind.Minutes, 25);

    private static readonly (FocusRhythmTargetKind Kind, int Value)[] SupportedDailyRhythmGoals =
    [
        (FocusRhythmTargetKind.Minutes, 10),
        (FocusRhythmTargetKind.Minutes, 25),
        (FocusRhythmTargetKind.Minutes, 50),
        (FocusRhythmTargetKind.Sessions, 1),
        (FocusRhythmTargetKind.Sessions, 2)
    ];

    private static string ToDisplayDailyRhythmGoal(FocusRhythmTargetKind kind, int value) => kind switch
    {
        FocusRhythmTargetKind.Sessions => L($"{value} odak oturumu (min 5 dk)", $"{value} focus session{(value == 1 ? string.Empty : "s")} (5 min min)"),
        _ => L($"{value} dk odak", $"{value} min focus")
    };

    private static int FromDisplayRetention(string retention) => retention switch
    {
        var value when value == ToDisplayRetention(30) => 30,
        var value when value == ToDisplayRetention(180) => 180,
        _ => 90
    };

    private static string ToDisplayRetention(int days) => string.Format(LocalizationService.Get("RetentionDaysFormat"), days);

    private static string ModeDisplayName(UsageMode mode) => mode switch
    {
        UsageMode.Insights => LocalizationService.Get("InsightsModeShort"),
        UsageMode.Personal => LocalizationService.Get("PersonalModeShort"),
        _ => LocalizationService.Get("FamilyModeShort")
    };

    private static string PersonalLevelDisplayName(PersonalProtectionLevel level) => level switch
    {
        PersonalProtectionLevel.Flexible => LocalizationService.Get("PersonalFlexible"),
        PersonalProtectionLevel.Protected => LocalizationService.Get("PersonalProtected"),
        _ => LocalizationService.Get("PersonalBalanced")
    };

    private static DaySchedule CloneDaySchedule(DaySchedule day) => new()
    {
        Day = day.Day,
        IsEnabled = day.IsEnabled,
        AllowedFrom = day.AllowedFrom,
        AllowedUntil = day.AllowedUntil,
        DailyLimitMinutes = day.DailyLimitMinutes
    };

    private static List<DaySchedule> CloneSchedule(IEnumerable<DaySchedule> schedule) =>
        schedule.Select(CloneDaySchedule).ToList();

    private static AppRule CloneAppRule(AppRule rule) => new()
    {
        Id = rule.Id,
        Name = rule.Name,
        ExecutablePath = rule.ExecutablePath,
        OriginalFileName = rule.OriginalFileName,
        ProductName = rule.ProductName,
        PublisherName = rule.PublisherName,
        PublisherThumbprint = rule.PublisherThumbprint,
        Sha256 = rule.Sha256,
        RequireSha256 = rule.RequireSha256,
        PackageFamilyName = rule.PackageFamilyName,
        IncludeChildProcesses = rule.IncludeChildProcesses,
        LauncherExecutablePaths = [.. rule.LauncherExecutablePaths],
        Mode = rule.Mode,
        DailyLimitMinutes = rule.DailyLimitMinutes
    };

    private static List<AppRule> CloneAppRules(IEnumerable<AppRule> rules) =>
        rules.Select(CloneAppRule).ToList();

    private static TemporaryAllowance CloneTemporaryAllowance(TemporaryAllowance item) => new()
    {
        Id = item.Id,
        Date = item.Date,
        AllowedFrom = item.AllowedFrom,
        AllowedUntil = item.AllowedUntil,
        BonusMinutes = item.BonusMinutes,
        Note = item.Note
    };

    private static List<TemporaryAllowance> CloneTemporaryAllowances(IEnumerable<TemporaryAllowance> allowances) =>
        allowances.Select(CloneTemporaryAllowance).ToList();

    private static ControlSettings CloneSettings(ControlSettings settings) => new()
    {
        SchemaVersion = settings.SchemaVersion,
        SetupCompleted = settings.SetupCompleted,
        Mode = settings.Mode,
        DeviceName = settings.DeviceName,
        DefaultDailyLimitMinutes = settings.DefaultDailyLimitMinutes,
        LimitAction = settings.LimitAction,
        Theme = settings.Theme,
        Language = settings.Language,
        StartWithWindows = settings.StartWithWindows,
        AwarenessTrackingEnabled = settings.AwarenessTrackingEnabled,
        UsageRetentionDays = settings.UsageRetentionDays,
        PersonalChangeDelayMinutes = settings.PersonalChangeDelayMinutes,
        StrictPersonalMode = settings.StrictPersonalMode,
        EnforcementTimeZoneId = settings.EnforcementTimeZoneId,
        PersonalProtectionLevel = settings.PersonalProtectionLevel,
        WeeklyReductionGoalPercent = settings.WeeklyReductionGoalPercent,
        FocusRhythmTargetKind = settings.FocusRhythmTargetKind,
        FocusRhythmTargetValue = settings.FocusRhythmTargetValue,
        AdminPin = new AdminCredential
        {
            Version = settings.AdminPin.Version,
            Iterations = settings.AdminPin.Iterations,
            SaltBase64 = settings.AdminPin.SaltBase64,
            HashBase64 = settings.AdminPin.HashBase64
        },
        RecoveryCodes = CloneRecoveryCodes(settings.RecoveryCodes),
        WarningMinutes = [.. settings.WarningMinutes],
        Schedule = CloneSchedule(settings.Schedule),
        TemporaryAllowances = CloneTemporaryAllowances(settings.TemporaryAllowances),
        AppRules = CloneAppRules(settings.AppRules),
        WebGuardEnabled = settings.WebGuardEnabled,
        BlockedWebDomains = [.. (settings.BlockedWebDomains ?? [])],
        SafeSearchEnforced = settings.SafeSearchEnforced,
        BlockShortFormVideo = settings.BlockShortFormVideo,
        PendingChange = settings.PendingChange is null
            ? null
            : new PendingPolicyChange
            {
                Id = settings.PendingChange.Id,
                RequestedAtUtc = settings.PendingChange.RequestedAtUtc,
                ApplyAfterUtc = settings.PendingChange.ApplyAfterUtc,
                TargetSettings = CloneSettings(settings.PendingChange.TargetSettings)
            }
    };

    private static List<RecoveryCodeRecord> CloneRecoveryCodes(IEnumerable<RecoveryCodeRecord> codes) => codes.Select(code => new RecoveryCodeRecord
    {
        Id = code.Id,
        Iterations = code.Iterations,
        SaltBase64 = code.SaltBase64,
        HashBase64 = code.HashBase64,
        CreatedAtUtc = code.CreatedAtUtc,
        UsedAtUtc = code.UsedAtUtc
    }).ToList();

    private ControlSettings BuildPreviewSettings()
    {
        List<DaySchedule> schedule = [];
        foreach (DayScheduleRow row in ScheduleRows)
        {
            if (row.TryBuild(out DaySchedule day))
            {
                schedule.Add(day);
            }
        }

        return new ControlSettings
        {
            Mode = SelectedUsageMode,
            DeviceName = DeviceName,
            DefaultDailyLimitMinutes = DefaultDailyLimitMinutes,
            Schedule = schedule.Count == 0 ? ControlSettings.CreateDefaultSchedule() : schedule,
            TemporaryAllowances = TemporaryAllowances.Select(row => row.ToModel()).ToList(),
            AppRules = AppRules.Select(row => row.ToModel()).ToList(),
            WebGuardEnabled = WebGuardEnabled,
            BlockedWebDomains = BlockedWebDomains.ToList(),
            SafeSearchEnforced = SafeSearchEnforced,
            BlockShortFormVideo = BlockShortFormVideo
        };
    }

    private int GetTodayLimit()
    {
        DayScheduleRow? today = ScheduleRows.FirstOrDefault(row => row.Day == DateTime.Today.DayOfWeek);
        int regular = today is { IsEnabled: true } ? today.DailyLimitMinutes : 0;
        int temporary = TemporaryAllowances
            .Where(item => item.Date == DateOnly.FromDateTime(DateTime.Today))
            .Sum(item => item.BonusMinutes);
        return Math.Clamp(regular + temporary, 0, 1440);
    }

    private Task SaveUserSettingsAsync(ControlSettings settings)
    {
        bool isDefaultUserStore = string.Equals(
            Path.GetFullPath(_settingsStore.FilePath),
            Path.GetFullPath(DefaultSettingsPath),
            StringComparison.OrdinalIgnoreCase);
        return _settingsStore.SaveAsync(
            isDefaultUserStore && File.Exists(ProtectionServiceManager.ProtectedSettingsPath)
                ? ProtectionPolicyChannel.CreatePublicPolicy(settings)
                : settings);
    }

    private static string FormatMinutes(int minutes)
    {
        int hours = minutes / 60;
        int remainder = minutes % 60;
        string hour = LocalizationService.CurrentLanguage == LanguagePreference.English ? "hr" : "sa";
        string minute = LocalizationService.Get("MinuteShort");
        return hours > 0 ? $"{hours} {hour} {remainder} {minute}" : $"{remainder} {minute}";
    }

    private static string ToDisplayAction(LimitReachedAction action) => action switch
    {
        LimitReachedAction.ShowBlockScreen => LocalizationService.Get("BlockScreen"),
        LimitReachedAction.LockWindows => LocalizationService.Get("WindowsLock"),
        _ => LocalizationService.Get("WindowsLock")
    };

    private static LimitReachedAction FromDisplayAction(string action) => action switch
    {
        var value when value == LocalizationService.Get("BlockScreen") => LimitReachedAction.ShowBlockScreen,
        var value when value == LocalizationService.Get("WindowsLock") => LimitReachedAction.LockWindows,
        _ => LimitReachedAction.LockWindows
    };

    public static ThemePreference FromDisplayTheme(string theme) => theme switch
    {
        var value when value == LocalizationService.Get("Light") => ThemePreference.Light,
        var value when value == LocalizationService.Get("Dark") => ThemePreference.Dark,
        _ => ThemePreference.System
    };

    private static string ToDisplayTheme(ThemePreference theme) => theme switch
    {
        ThemePreference.Light => LocalizationService.Get("Light"),
        ThemePreference.Dark => LocalizationService.Get("Dark"),
        _ => LocalizationService.Get("System")
    };

    public static LanguagePreference FromDisplayLanguage(string language) => language == "English"
        ? LanguagePreference.English
        : LanguagePreference.Turkish;

    private static string L(string turkish, string english) =>
        LocalizationService.CurrentLanguage == LanguagePreference.English ? english : turkish;
}
