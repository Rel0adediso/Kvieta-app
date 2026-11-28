using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text;
using System.Text.Json;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using Kvieta.Core.Models;
using Kvieta.Core.Services;

namespace Kvieta.App.Services;

public enum ProtectionServiceState
{
    NotInstalled,
    Stopped,
    Running
}

public enum ProtectionVersionCompatibility
{
    NotInstalled,
    Compatible,
    Mismatch,
    Unknown
}

public enum ProtectionHealthIssue
{
    ServiceNotInstalled,
    ServiceStopped,
    ExecutableMissing,
    EnrollmentMissing,
    ProtectedPolicyMissing,
    VersionMismatch,
    VersionUnknown,
    StartupNotAutomatic,
    GuardianSessionMissing
}

public sealed record ProtectionHealthReport(
    ProtectionServiceState ServiceState,
    IReadOnlyList<ProtectionHealthIssue> Issues)
{
    public bool IsHealthy => ServiceState == ProtectionServiceState.Running && Issues.Count == 0;
}

public sealed record ProtectionInstallationIdentity(
    bool InstallerManaged,
    string? ReleaseLabel,
    Version? RegisteredVersion,
    Version? InstalledBinaryVersion,
    ProtectionServiceState GuardianState,
    ProtectionVersionCompatibility Compatibility);

public static class ProtectionServiceManager
{
    private const uint MoveFileDelayUntilReboot = 0x00000004;
    public const string ServiceName = "KvietaGuardian";
    public static string InstallDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
        "Kvieta");
    public static string InstalledExecutablePath => Path.Combine(InstallDirectory, "Kvieta.exe");
    private static string UninstallStagingRoot => Path.GetDirectoryName(InstallDirectory)!;
    public static string ProtectionDataDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "Kvieta");
    public static string EnrollmentPath => Path.Combine(ProtectionDataDirectory, "guardian-enrollment.json");
    public static string ProcessStatePath => Path.Combine(ProtectionDataDirectory, "guardian-process.json");
    public static string ProtectedSettingsPath => Path.Combine(ProtectionDataDirectory, "protected-settings.json");
    public static string PolicyRecoveryBackupPath => Path.Combine(ProtectionDataDirectory, "protected-policy-recovery.json");
    public static string AdministrativeActivityPath => Path.Combine(
        ProtectionDataDirectory,
        "administrative-activity.json");
    public static string PostInstallControlCenterPath => Path.Combine(
        ProtectionDataDirectory,
        "post-install-control-center.pending");
    public static string InstallLogPath => Path.Combine(ProtectionDataDirectory, "guardian-install.log");

    public static bool IsInstallerManaged
    {
        get
        {
            try
            {
                return Registry.LocalMachine.OpenSubKey(@"Software\Kvieta")?.GetValue("InstallerManaged") is int value && value == 1;
            }
            catch
            {
                return false;
            }
        }
    }

    public static string? RegisteredSignerThumbprint =>
        ReadInstallerValue("SignerThumbprint") as string;

    public static string? RegisteredPackageKind =>
        ReadInstallerValue("PackageKind") as string;

    public static string? RegisteredExecutableSha256 =>
        ReadInstallerValue("ExecutableSha256") as string;

    public static ProtectionInstallationIdentity GetInstallationIdentity() => new(
        IsInstallerManaged,
        ReadInstallerValue("InstalledReleaseLabel") as string,
        ReadRegisteredVersion(),
        ReadProductVersion(InstalledExecutablePath),
        GetState(),
        GetVersionCompatibility());

    public static bool IsCommunityClientIdentityValid(
        string? packageKind,
        string? expectedHash,
        string? actualHash,
        Version? registeredVersion,
        Version? clientVersion) =>
        string.Equals(packageKind, "community", StringComparison.OrdinalIgnoreCase) &&
        !string.IsNullOrWhiteSpace(expectedHash) &&
        !string.IsNullOrWhiteSpace(actualHash) &&
        string.Equals(NormalizeHash(expectedHash), NormalizeHash(actualHash), StringComparison.OrdinalIgnoreCase) &&
        registeredVersion is not null &&
        ProductVersionsEqual(clientVersion, registeredVersion);

    public static Version? ReadRegisteredVersionForIdentity() => ReadRegisteredVersion();

    public static Version? ReadProductVersionForIdentity(string filePath) => ReadProductVersion(filePath);

    public static string ComputeSha256(string filePath) =>
        Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(filePath)));

    private static string NormalizeHash(string value) =>
        value.Replace(" ", string.Empty, StringComparison.Ordinal).Trim();

    public static ProtectionVersionCompatibility GetVersionCompatibility()
    {
        if (!File.Exists(InstalledExecutablePath))
        {
            return ProtectionVersionCompatibility.NotInstalled;
        }

        Version? installedBinaryVersion = ReadProductVersion(InstalledExecutablePath);
        Version? currentProcessVersion = ReadProductVersion(Environment.ProcessPath);
        Version? registeredVersion = ReadRegisteredVersion();
        return EvaluateVersionCompatibility(currentProcessVersion, installedBinaryVersion, registeredVersion);
    }

    public static ProtectionVersionCompatibility EvaluateVersionCompatibility(
        Version? currentProcessVersion,
        Version? installedBinaryVersion,
        Version? registeredVersion)
    {
        if (installedBinaryVersion is null || currentProcessVersion is null)
        {
            return ProtectionVersionCompatibility.Unknown;
        }

        return !ProductVersionsEqual(installedBinaryVersion, currentProcessVersion) ||
            registeredVersion is not null && !ProductVersionsEqual(installedBinaryVersion, registeredVersion)
                ? ProtectionVersionCompatibility.Mismatch
                : ProtectionVersionCompatibility.Compatible;
    }

    public static bool RequiresPinForUninstall(ControlSettings settings) =>
            settings.Mode == UsageMode.Family && settings.AdminPin.IsConfigured;

    public static bool RequiresProductRepair(ProtectionHealthReport health) =>
        RequiresProductRepair(health, IsInstallerManaged);

    public static bool RequiresProductRepair(
        ProtectionHealthReport health,
        bool installerManaged) =>
        installerManaged &&
        (health.ServiceState == ProtectionServiceState.NotInstalled ||
         health.Issues.Contains(ProtectionHealthIssue.ExecutableMissing) ||
         health.Issues.Contains(ProtectionHealthIssue.VersionMismatch) ||
         health.Issues.Contains(ProtectionHealthIssue.VersionUnknown) ||
         health.Issues.Contains(ProtectionHealthIssue.StartupNotAutomatic));

    public static bool LaunchProductUninstallWorker(
        bool removeLocalData,
        LanguagePreference language,
        ThemePreference theme)
    {
        if (!IsInstallerManaged || ReadInstallerValue("ProductCode") is not string productCode ||
            !Guid.TryParse(productCode.Trim('{', '}'), out _))
        {
            return false;
        }

        if (!File.Exists(InstalledExecutablePath))
        {
            return false;
        }

        try
        {
            string localDataPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Kvieta");
            string userSid = WindowsIdentity.GetCurrent().User?.Value ?? string.Empty;

            ProcessStartInfo startInfo = new()
            {
                FileName = InstalledExecutablePath,
                UseShellExecute = true,
                Verb = "runas",
                WorkingDirectory = InstallDirectory
            };
            startInfo.ArgumentList.Add("--stage-uninstall-worker");
            startInfo.ArgumentList.Add(productCode);
            startInfo.ArgumentList.Add(removeLocalData ? "1" : "0");
            startInfo.ArgumentList.Add(Convert.ToBase64String(Encoding.UTF8.GetBytes(localDataPath)));
            startInfo.ArgumentList.Add(Convert.ToBase64String(Encoding.UTF8.GetBytes(userSid)));
            startInfo.ArgumentList.Add(language.ToString());
            startInfo.ArgumentList.Add(theme.ToString());
            startInfo.ArgumentList.Add(Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
            using Process? worker = Process.Start(startInfo);
            return worker is not null && worker.WaitForExit(15000) && worker.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    public static bool StageElevatedUninstallWorker(IReadOnlyList<string> workerArguments)
    {
        if (!IsAdministrator() || workerArguments.Count != 7 ||
            !string.Equals(Environment.ProcessPath, InstalledExecutablePath, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(workerArguments[0], ReadInstallerValue("ProductCode") as string, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string directory = Path.Combine(UninstallStagingRoot, "Kvieta-Uninstall-" + Guid.NewGuid().ToString("N"));
        WindowsProtectedDirectory.Ensure(directory);
        string workerPath = Path.Combine(directory, "Kvieta.Uninstall.exe");
        try
        {
            File.Copy(InstalledExecutablePath, workerPath, overwrite: false);
            ProcessStartInfo startInfo = new(workerPath)
            {
                UseShellExecute = false,
                WorkingDirectory = directory
            };
            startInfo.Environment["DOTNET_BUNDLE_EXTRACT_BASE_DIR"] = directory;
            startInfo.ArgumentList.Add("--uninstall-worker");
            foreach (string argument in workerArguments) startInfo.ArgumentList.Add(argument);
            startInfo.ArgumentList.Add(Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
            using Process? worker = Process.Start(startInfo);
            return worker is not null;
        }
        catch
        {
            TryDelete(workerPath);
            throw;
        }
    }

    public static bool IsStagedElevatedUninstallWorker(string productCode)
    {
        string? directory = Path.GetDirectoryName(Environment.ProcessPath);
        if (!IsAdministrator() ||
            !string.Equals(ReadInstallerValue("ProductCode") as string, productCode, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Path.GetFileName(Environment.ProcessPath), "Kvieta.Uninstall.exe", StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Path.GetDirectoryName(directory), UninstallStagingRoot, StringComparison.OrdinalIgnoreCase) ||
            Path.GetFileName(directory)?.StartsWith("Kvieta-Uninstall-", StringComparison.Ordinal) != true)
        {
            return false;
        }

        WindowsProtectedDirectory.Verify(directory!);
        return true;
    }

    public static int RunProductUninstall(string productCode)
    {
        if (!Guid.TryParse(productCode.Trim('{', '}'), out _))
        {
            return 87;
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, "msiexec.exe"),
            Arguments = $"/x {productCode} /passive /norestart",
            UseShellExecute = false,
            CreateNoWindow = true
        };
        const int anotherInstallInProgress = 1618;
        var clock = Stopwatch.StartNew();
        while (true)
        {
            using Process process = Process.Start(startInfo)
                ?? throw new InvalidOperationException("Windows Installer başlatılamadı.");
            process.WaitForExit();
            if (process.ExitCode != anotherInstallInProgress || clock.Elapsed >= TimeSpan.FromSeconds(30))
            {
                return process.ExitCode;
            }

            Thread.Sleep(TimeSpan.FromSeconds(2));
        }
    }

    public static void ScheduleCurrentUninstallWorkerCleanup()
    {
        string? executablePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(executablePath))
        {
            return;
        }

        try
        {
            string actualDirectory = Path.GetDirectoryName(executablePath)!;
            if (string.Equals(Path.GetDirectoryName(actualDirectory), UninstallStagingRoot, StringComparison.OrdinalIgnoreCase) &&
                Path.GetFileName(actualDirectory).StartsWith("Kvieta-Uninstall-", StringComparison.Ordinal) &&
                string.Equals(Path.GetFileName(executablePath), "Kvieta.Uninstall.exe", StringComparison.OrdinalIgnoreCase))
            {
                WindowsProtectedDirectory.Verify(actualDirectory);
                foreach (string entry in Directory.GetFileSystemEntries(actualDirectory, "*", SearchOption.AllDirectories)
                    .OrderByDescending(entry => entry.Length))
                {
                    _ = MoveFileEx(entry, null, MoveFileDelayUntilReboot);
                }
                _ = MoveFileEx(actualDirectory, null, MoveFileDelayUntilReboot);
            }
        }
        catch
        {
            // Uninstall has already finished if staging cleanup cannot be scheduled.
        }
    }

    public static async Task<bool> RunProductRepairAsync(bool requestElevation = true)
    {
        if (!IsInstallerManaged || ReadInstallerValue("ProductCode") is not string productCode ||
            !Guid.TryParse(productCode, out _))
        {
            return false;
        }

        ProcessStartInfo startInfo = new()
        {
            FileName = Path.Combine(Environment.SystemDirectory, "msiexec.exe"),
            UseShellExecute = requestElevation,
            Verb = requestElevation ? "runas" : string.Empty,
            CreateNoWindow = !requestElevation,
            WindowStyle = ProcessWindowStyle.Hidden
        };
        string cachedSource = InstallerRepairSource.Path;
        bool hasCachedSource = File.Exists(cachedSource);
        string package = hasCachedSource ? cachedSource : productCode;
        // The /f switch ignores MSI properties. Keep the process that reports the
        // result and restarts Guardian alive by disabling Restart Manager shutdown.
        foreach (string argument in new[]
        {
            "/i", package, "/qn", "/norestart",
            "REINSTALL=ALL", hasCachedSource ? "REINSTALLMODE=av" : "REINSTALLMODE=a",
            "MSIRESTARTMANAGERCONTROL=Disable"
        })
        {
            startInfo.ArgumentList.Add(argument);
        }
        string logDirectory = Path.Combine(ProtectionDataDirectory, "SetupLogs");
        if (Directory.Exists(logDirectory))
        {
            startInfo.ArgumentList.Add("/L*v");
            startInfo.ArgumentList.Add(Path.Combine(logDirectory, $"Kvieta-repair-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Environment.ProcessId}.log"));
        }

        try
        {
            using Process? process = Process.Start(startInfo);
            if (process is null) return false;
            await process.WaitForExitAsync();
            if (process.ExitCode is not (0 or 3010))
            {
                return false;
            }

            return LoadEnrollment() is null || EnsureServiceRunning();
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    public static ProtectionServiceState GetState()
    {
        try
        {
            using ServiceController controller = new(ServiceName);
            _ = controller.Status;
            return controller.Status == ServiceControllerStatus.Running &&
                File.Exists(EnrollmentPath) &&
                File.Exists(ProtectedSettingsPath)
                ? ProtectionServiceState.Running
                : ProtectionServiceState.Stopped;
        }
        catch (InvalidOperationException)
        {
            return ProtectionServiceState.NotInstalled;
        }
    }

    public static ProtectionHealthReport GetHealthReport()
    {
        List<ProtectionHealthIssue> issues = [];
        ProtectionServiceState state = GetState();
        if (state == ProtectionServiceState.NotInstalled)
        {
            issues.Add(ProtectionHealthIssue.ServiceNotInstalled);
            return new ProtectionHealthReport(state, issues);
        }

        if (state != ProtectionServiceState.Running)
        {
            issues.Add(ProtectionHealthIssue.ServiceStopped);
        }
        if (!File.Exists(InstalledExecutablePath))
        {
            issues.Add(ProtectionHealthIssue.ExecutableMissing);
        }
        if (!File.Exists(EnrollmentPath))
        {
            issues.Add(ProtectionHealthIssue.EnrollmentMissing);
        }
        if (!File.Exists(ProtectedSettingsPath))
        {
            issues.Add(ProtectionHealthIssue.ProtectedPolicyMissing);
        }

        ProtectionVersionCompatibility compatibility = GetVersionCompatibility();
        if (compatibility == ProtectionVersionCompatibility.Mismatch)
        {
            issues.Add(ProtectionHealthIssue.VersionMismatch);
        }
        else if (compatibility == ProtectionVersionCompatibility.Unknown)
        {
            issues.Add(ProtectionHealthIssue.VersionUnknown);
        }

        try
        {
            using ServiceController controller = new(ServiceName);
            if (controller.StartType != ServiceStartMode.Automatic)
            {
                issues.Add(ProtectionHealthIssue.StartupNotAutomatic);
            }
        }
        catch
        {
            if (!issues.Contains(ProtectionHealthIssue.ServiceNotInstalled))
            {
                issues.Add(ProtectionHealthIssue.ServiceStopped);
            }
        }

        // Setup deliberately keeps the management window open before Guardian takes
        // the desktop back. That short hand-off is healthy, not a missing watchdog.
        bool sessionIntentionallyDeferred = File.Exists(PostInstallControlCenterPath);
        if (state == ProtectionServiceState.Running &&
            !sessionIntentionallyDeferred &&
            !HasLiveGuardianSession())
        {
            issues.Add(ProtectionHealthIssue.GuardianSessionMissing);
        }

        return new ProtectionHealthReport(state, issues.Distinct().ToList());
    }

    private static bool HasLiveGuardianSession()
    {
        try
        {
            if (!File.Exists(ProcessStatePath))
            {
                return false;
            }

            GuardianProcessState? state = JsonSerializer.Deserialize<GuardianProcessState>(
                File.ReadAllText(ProcessStatePath));
            if (state is null)
            {
                return false;
            }

            using Process process = Process.GetProcessById(state.ProcessId);
            return !process.HasExited &&
                process.SessionId == state.SessionId &&
                process.StartTime.ToUniversalTime().Ticks == state.StartTimeUtcTicks;
        }
        catch
        {
            return false;
        }
    }

    public static async Task<bool> RunElevatedInstallerAsync(bool install, AdminCredential? replacementCredential = null)
    {
        string executable = Environment.ProcessPath
            ?? throw new InvalidOperationException("Kvieta executable path is unavailable.");
        string payload = string.Empty;
        if (install)
        {
            string userSid = WindowsIdentity.GetCurrent().User?.Value
                ?? throw new InvalidOperationException("Current Windows user SID is unavailable.");
            string settingsPath = new JsonSettingsStore().FilePath;
            string settingsSha256 = ComputeSha256(settingsPath);
            payload = Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(
                new GuardianInstallRequest(userSid, settingsPath, settingsSha256, replacementCredential))));
        }

        ProcessStartInfo startInfo = new()
        {
            FileName = executable,
            Arguments = install ? $"--install-guardian {payload}" : "--remove-guardian",
            UseShellExecute = true,
            Verb = "runas"
        };

        try
        {
            using Process? process = Process.Start(startInfo);
            if (process is null)
            {
                return false;
            }

            using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(90));
            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                return false;
            }
            return process.ExitCode == 0;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    public static int ExecuteInstallerCommand(bool install, string? payload = null)
    {
        if (!IsAdministrator())
        {
            return 5;
        }

        return install ? Install(payload) : Remove();
    }

    public static async Task<bool> RunElevatedAuthorizedStopAsync()
    {
        if (GetState() != ProtectionServiceState.Running)
        {
            return true;
        }

        if (IsAdministrator())
        {
            return ExecuteAuthorizedStopCommand() == 0;
        }

        string? executable = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(executable))
        {
            return false;
        }

        ProcessStartInfo startInfo = new()
        {
            FileName = executable,
            Arguments = "--stop-guardian",
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Hidden
        };

        try
        {
            using Process? process = Process.Start(startInfo);
            if (process is null)
            {
                return false;
            }

            using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(30));
            await process.WaitForExitAsync(timeout.Token);
            return process.ExitCode == 0;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public static int ExecuteProvisioningCommand(string? payload)
    {
        if (!IsAdministrator())
        {
            return 5;
        }

        if (!IsInstallerManaged)
        {
            return 4;
        }

        return ProvisionInstallerManagedGuardian(payload);
    }

    public static int ExecuteAuthorizedStopCommand()
    {
        if (!IsAdministrator())
        {
            return 5;
        }

        try
        {
            StopServiceIfPresent();
            StopTrackedGuardianSessionIfPresent();
            TryDelete(ProcessStatePath);
            return GetState() == ProtectionServiceState.Running ? 1 : 0;
        }
        catch
        {
            return 1;
        }
    }

    public static GuardianEnrollment? LoadEnrollment()
    {
        try
        {
            return File.Exists(EnrollmentPath)
                ? JsonSerializer.Deserialize<GuardianEnrollment>(File.ReadAllText(EnrollmentPath))
                : null;
        }
        catch
        {
            return null;
        }
    }

    public static void MigrateCredentialStorage()
    {
        WindowsProtectedDirectory.EnsureKvietaDataDirectory();
        VerifyGuardianFiles();
        GuardianEnrollment? enrollment = LoadEnrollment();
        if (enrollment is null || string.IsNullOrWhiteSpace(enrollment.UserSid)) return;

        HardenProtectionDataAcl(enrollment.UserSid);
        if (File.Exists(ProtectedSettingsPath))
        {
            ControlSettings settings = Task.Run(
                    () => new JsonSettingsStore(ProtectedSettingsPath, readOnly: true).LoadAsync())
                .GetAwaiter()
                .GetResult();
            SetPolicyTimeZone(settings, settings.EnforcementTimeZoneId);
            File.WriteAllBytes(ProtectedSettingsPath, ProtectionPolicyChannel.CreateProtectedPolicyBytes(settings));
            HardenProtectedPolicyAcl(enrollment.UserSid);
        }
        HardenSensitiveFileAcl(EnrollmentPath);
        string throttlePath = Path.Combine(ProtectionDataDirectory, "guardian-auth-throttle.json");
        if (File.Exists(throttlePath)) HardenSensitiveFileAcl(throttlePath);
    }

    public static void DeactivateGuardianPolicy()
    {
        StopTrackedGuardianSessionIfPresent();
        TryDelete(ProcessStatePath);
        TryDelete(PostInstallControlCenterPath);
        TryDelete(AdministrativeActivityPath);
        TryDelete(PolicyRecoveryBackupPath);
        TryDelete(ProtectedSettingsPath + ".bak");
        ClearManagerDeviceEnrollment();
        TryDelete(ProtectedSettingsPath);
        TryDelete(EnrollmentPath);
    }

    private static int Install(string? payload)
    {
        if (IsInstallerManaged)
        {
            StopServiceIfPresent();
            int provisionResult = ProvisionInstallerManagedGuardian(payload);
            bool restarted = EnsureServiceRunning();
            return provisionResult == 0 && !restarted ? 1 : provisionResult;
        }

        try
        {
            TraceInstallStep("start");
            if (string.IsNullOrWhiteSpace(payload))
            {
                TraceInstallStep("failure.payload-missing");
                return 2;
            }

            GuardianInstallRequest request = JsonSerializer.Deserialize<GuardianInstallRequest>(
                Encoding.UTF8.GetString(Convert.FromBase64String(payload)))
                ?? throw new InvalidOperationException("Guardian enrollment request is invalid.");
            TraceInstallStep("payload.valid");
            ControlSettings settings = ReadProvisioningSettings(request);
            SetPolicyTimeZone(settings, null);
            TraceInstallStep("settings.loaded");
            if (!settings.RequiresGuardian || !settings.AdminPin.IsConfigured)
            {
                TraceInstallStep("failure.policy-not-protected");
                return 3;
            }

            bool alreadyInstalled = GetState() != ProtectionServiceState.NotInstalled;
            TraceInstallStep(alreadyInstalled ? "service.existing" : "service.new");
            StopServiceIfPresent();
            StopTrackedGuardianSessionIfPresent();
            TraceInstallStep("session.stopped");
            Directory.CreateDirectory(InstallDirectory);
            TraceInstallStep("directories.ready");
            HardenProtectionDataAcl(request.UserSid);
            ClearManagerDeviceEnrollment();
            TraceInstallStep("acl.ready");
            File.WriteAllText(EnrollmentPath, JsonSerializer.Serialize(
                new GuardianEnrollment(request.UserSid, request.SettingsPath, settings.AdminPin)));
            HardenSensitiveFileAcl(EnrollmentPath);
            File.WriteAllBytes(ProtectedSettingsPath, ProtectionPolicyChannel.CreateProtectedPolicyBytes(settings));
            HardenProtectedPolicyAcl(request.UserSid);
            File.WriteAllText(PostInstallControlCenterPath, "waiting");
            HardenReadOnlyFileAcl(PostInstallControlCenterPath, request.UserSid);
            TraceInstallStep("policy.ready");

            string source = Environment.ProcessPath
                ?? throw new InvalidOperationException("Kvieta executable path is unavailable.");
            if (!string.Equals(Path.GetFullPath(source), Path.GetFullPath(InstalledExecutablePath), StringComparison.OrdinalIgnoreCase))
            {
                File.Copy(source, InstalledExecutablePath, overwrite: true);
            }
            TraceInstallStep("binary.ready");

            RunSc(
                alreadyInstalled ? "config" : "create",
                ServiceName,
                "binPath=", $"\"{InstalledExecutablePath}\" --guardian-service",
                "start=", "auto",
                "DisplayName=", "Kvieta Protection");
            RunSc("description", ServiceName, "Kvieta protected-session watchdog");
            RunSc("failure", ServiceName, "reset=", "60", "actions=", "restart/3000/restart/3000/restart/3000");
            TraceInstallStep("service.configured");
            RunSc("start", ServiceName);
            ConfigureSafeBootRegistration(true);
            TraceInstallStep("complete");
            return 0;
        }
        catch (Exception exception)
        {
            TraceInstallStep($"failure.{exception.GetType().Name}.{SanitizeInstallLogValue(exception.Message)}");
            return 1;
        }
    }

    private static int ProvisionInstallerManagedGuardian(string? payload)
    {
        GuardianProvisioningSnapshot? snapshot = null;
        try
        {
            TraceInstallStep("provision.start");
            if (string.IsNullOrWhiteSpace(payload))
            {
                TraceInstallStep("provision.failure.payload-missing");
                return 2;
            }

            GuardianInstallRequest request = JsonSerializer.Deserialize<GuardianInstallRequest>(
                Encoding.UTF8.GetString(Convert.FromBase64String(payload)))
                ?? throw new InvalidOperationException("Guardian enrollment request is invalid.");
            ControlSettings settings = ReadProvisioningSettings(request);
            if (!settings.RequiresGuardian || !settings.AdminPin.IsConfigured)
            {
                TraceInstallStep("provision.failure.policy-not-protected");
                return 3;
            }

            WindowsProtectedDirectory.EnsureKvietaDataDirectory();
            VerifyGuardianFiles();
            snapshot = GuardianProvisioningSnapshot.Capture();
            GuardianEnrollment? existingEnrollment = LoadEnrollment();
            string? retainedZone = existingEnrollment?.UserSid == request.UserSid && File.Exists(ProtectedSettingsPath)
                ? JsonSettingsStore.DeserializeSnapshot(File.ReadAllBytes(ProtectedSettingsPath)).EnforcementTimeZoneId
                : null;
            SetPolicyTimeZone(settings, retainedZone);
            if (settings.AdminPin.IsPublicMarker &&
                (existingEnrollment is null ||
                 !string.Equals(existingEnrollment.UserSid, request.UserSid, StringComparison.OrdinalIgnoreCase) ||
                 existingEnrollment.AdminPin is null ||
                 !existingEnrollment.AdminPin.IsConfigured ||
                 existingEnrollment.AdminPin.IsPublicMarker))
            {
                TraceInstallStep("provision.failure.credential-unavailable");
                return 6;
            }
            GuardianEnrollment enrollment = ResolveEnrollmentForProvisioning(
                request,
                settings.AdminPin,
                existingEnrollment);
            HardenProtectionDataAcl(request.UserSid);
            if (!ReferenceEquals(enrollment.AdminPin, existingEnrollment?.AdminPin)) ClearManagerDeviceEnrollment();
            WriteBytesAtomically(
                EnrollmentPath,
                JsonSerializer.SerializeToUtf8Bytes(enrollment));
            HardenSensitiveFileAcl(EnrollmentPath);
            settings.AdminPin = enrollment.AdminPin;
            WriteBytesAtomically(
                ProtectedSettingsPath,
                ProtectionPolicyChannel.CreateProtectedPolicyBytes(settings));
            HardenProtectedPolicyAcl(request.UserSid);
            WriteBytesAtomically(PostInstallControlCenterPath, Encoding.UTF8.GetBytes("waiting"));
            HardenReadOnlyFileAcl(PostInstallControlCenterPath, request.UserSid);
            TryDelete(AdministrativeActivityPath);
            ProtectionPolicyChannel.ResetAuthenticationThrottleAfterProvisioning();
            ConfigureSafeBootRegistration(true);
            TraceInstallStep("provision.complete");
            return 0;
        }
        catch (Exception exception)
        {
            snapshot?.Restore();
            TraceInstallStep($"provision.failure.{exception.GetType().Name}.{SanitizeInstallLogValue(exception.Message)}");
            return 1;
        }
    }

    private static ControlSettings ReadProvisioningSettings(GuardianInstallRequest request)
    {
        _ = new SecurityIdentifier(request.UserSid);
        if (!Path.IsPathFullyQualified(request.SettingsPath) || Path.GetPathRoot(request.SettingsPath)?.Length != 3 ||
            request.SettingsSha256?.Length != 64)
            throw new InvalidDataException("The Guardian settings snapshot identity is missing.");

        byte[] content;
        using (FileStream file = new(request.SettingsPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            if (file.Length is <= 0 or > 2_097_152)
                throw new InvalidDataException("The Guardian settings snapshot length is invalid.");

            content = new byte[checked((int)file.Length)];
            file.ReadExactly(content);
        }

        if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(content), Convert.FromHexString(request.SettingsSha256)))
            throw new InvalidDataException("The Guardian settings snapshot changed before provisioning.");

        ControlSettings settings = JsonSettingsStore.DeserializeSnapshot(content);
        if (request.ReplacementCredential is { IsConfigured: true, IsPublicMarker: false } replacement &&
            settings.Mode == UsageMode.Family)
        {
            settings.AdminPin = replacement;
        }

        return settings;
    }

    internal static void SetPolicyTimeZone(ControlSettings settings, string? previousZone)
    {
        string zone = previousZone ?? TimeZoneInfo.Local.Id;
        for (ControlSettings? policy = settings; policy is not null; policy = policy.PendingChange?.TargetSettings)
        {
            policy.EnforcementTimeZoneId = zone;
        }
    }

    public static bool RestoreAuthoritativePolicyBackup()
    {
        if (!IsAdministrator()) return false;
        WindowsProtectedDirectory.Verify(ProtectionDataDirectory);
        VerifyGuardianFiles();
        GuardianEnrollment enrollment = LoadEnrollment() ??
            throw new InvalidOperationException("No Guardian policy is enrolled.");
        string backupPath = File.Exists(PolicyRecoveryBackupPath) ? PolicyRecoveryBackupPath : ProtectedSettingsPath + ".bak";
        if (!File.Exists(backupPath)) return false;
        bool restart = GetState() == ProtectionServiceState.Running;
        if (restart) StopServiceIfPresent();

        bool restored = false;
        try
        {
            ControlSettings? current = null;
            try { current = JsonSettingsStore.DeserializeSnapshot(File.ReadAllBytes(ProtectedSettingsPath)); }
            catch (Exception exception) when (exception is IOException or InvalidDataException or JsonException) { }
            ControlSettings backup = JsonSettingsStore.DeserializeSnapshot(File.ReadAllBytes(backupPath));
            if (backup.RequiresGuardian && (current is null || backup.Mode == current.Mode))
            {
                backup.AdminPin = enrollment.AdminPin;
                backup.RecoveryCodes = current?.RecoveryCodes ?? [];
                backup.PendingChange = null;
                SetPolicyTimeZone(backup, current?.EnforcementTimeZoneId ?? backup.EnforcementTimeZoneId);
                if (WebGuardService.ApplyDirect(WebGuardService.FromSettings(backup) with { UserSid = enrollment.UserSid }))
                {
                    WriteBytesAtomically(ProtectedSettingsPath, ProtectionPolicyChannel.CreateProtectedPolicyBytes(backup));
                    HardenProtectedPolicyAcl(enrollment.UserSid);
                    restored = true;
                }
            }
        }
        finally
        {
            if (restart && !EnsureServiceRunning()) restored = false;
        }
        return restored;
    }

    public static GuardianEnrollment ResolveEnrollmentForProvisioning(
        GuardianInstallRequest request,
        AdminCredential requestedCredential,
        GuardianEnrollment? existingEnrollment)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(requestedCredential);
        if (!requestedCredential.IsPublicMarker)
        {
            return new GuardianEnrollment(request.UserSid, request.SettingsPath, requestedCredential);
        }

        if (existingEnrollment is null ||
            !string.Equals(existingEnrollment.UserSid, request.UserSid, StringComparison.OrdinalIgnoreCase) ||
            !existingEnrollment.AdminPin.IsConfigured ||
            existingEnrollment.AdminPin.IsPublicMarker)
        {
            throw new InvalidOperationException(
                "The existing Guardian credential is unavailable for protected repair.");
        }

        return existingEnrollment with
        {
            SettingsPath = request.SettingsPath
        };
    }

    private static void WriteBytesAtomically(string path, byte[] content)
    {
        string? directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(directory)) Directory.CreateDirectory(directory);
        string temporaryPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temporaryPath, content);
            File.Move(temporaryPath, path, overwrite: true);
        }
        finally
        {
            TryDelete(temporaryPath);
        }
    }

    private static bool EnsureServiceRunning()
    {
        try
        {
            using ServiceController controller = new(ServiceName);
            controller.Refresh();
            if (controller.Status == ServiceControllerStatus.StopPending)
            {
                controller.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(20));
                controller.Refresh();
            }
            if (controller.Status == ServiceControllerStatus.Stopped)
            {
                controller.Start();
            }
            if (controller.Status != ServiceControllerStatus.Running)
            {
                controller.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(20));
            }
            controller.Refresh();
            return controller.Status == ServiceControllerStatus.Running;
        }
        catch
        {
            return false;
        }
    }

    private sealed record GuardianProvisioningSnapshot(
        byte[]? Enrollment,
        byte[]? ProtectedSettings,
        byte[]? PostInstallMarker)
    {
        public static GuardianProvisioningSnapshot Capture() => new(
            ReadIfPresent(EnrollmentPath),
            ReadIfPresent(ProtectedSettingsPath),
            ReadIfPresent(PostInstallControlCenterPath));

        public void Restore()
        {
            RestoreFile(EnrollmentPath, Enrollment);
            RestoreFile(ProtectedSettingsPath, ProtectedSettings);
            RestoreFile(PostInstallControlCenterPath, PostInstallMarker);
            if (LoadEnrollment() is { } enrollment)
            {
                HardenSensitiveFileAcl(EnrollmentPath);
                if (ProtectedSettings is not null) HardenProtectedPolicyAcl(enrollment.UserSid);
                if (PostInstallMarker is not null) HardenReadOnlyFileAcl(PostInstallControlCenterPath, enrollment.UserSid);
            }
        }

        private static byte[]? ReadIfPresent(string path) =>
            File.Exists(path) ? File.ReadAllBytes(path) : null;

        private static void RestoreFile(string path, byte[]? content)
        {
            if (content is null)
            {
                TryDelete(path);
                return;
            }
            WriteBytesAtomically(path, content);
        }
    }

    private static string SanitizeInstallLogValue(string value) =>
        new(value.Where(character => char.IsAsciiLetterOrDigit(character) || character is ' ' or '.' or '-' or '_' or '(' or ')').ToArray());

    private static void TraceInstallStep(string step)
    {
        try
        {
            WindowsProtectedDirectory.EnsureKvietaDataDirectory();
            WindowsProtectedDirectory.VerifyFileIfPresent(InstallLogPath);
            File.AppendAllText(
                InstallLogPath,
                $"{DateTimeOffset.UtcNow:O} pid={Environment.ProcessId} {step}{Environment.NewLine}");
        }
        catch
        {
            // Installation must not depend on diagnostic logging.
        }
    }

    private static int Remove()
    {
        try
        {
            WindowsProtectedDirectory.EnsureKvietaDataDirectory();
            ClearManagerDeviceEnrollment();
            TryDelete(PolicyRecoveryBackupPath);
            TryDelete(ProtectedSettingsPath + ".bak");
            if (IsInstallerManaged)
            {
                // Windows Installer owns the service registration. Removing protection
                // only clears enrollment; MSI repair and uninstall must remain reliable.
                TryDelete(EnrollmentPath);
                TryDelete(ProcessStatePath);
                TryDelete(PostInstallControlCenterPath);
                TryDelete(ProtectedSettingsPath);
                return 0;
            }

            StopServiceIfPresent();
            RunSc("delete", ServiceName);
            for (int attempt = 0; attempt < 20 && GetState() != ProtectionServiceState.NotInstalled; attempt++)
            {
                Thread.Sleep(250);
            }
            if (GetState() != ProtectionServiceState.NotInstalled)
            {
                return 2;
            }

            TryDelete(EnrollmentPath);
            TryDelete(ProcessStatePath);
            TryDelete(PostInstallControlCenterPath);
            TryDelete(ProtectedSettingsPath);
            ConfigureSafeBootRegistration(false);
            return 0;
        }
        catch
        {
            return 1;
        }
    }

    private static void ClearManagerDeviceEnrollment()
    {
        File.Delete(ManagerDeviceEnrollmentStore.FilePath);
        File.Delete(Path.Combine(ProtectionDataDirectory, "manager-recovery-replay.json"));
    }

    private static void StopServiceIfPresent()
    {
        ServiceController? controller = null;
        try
        {
            controller = new ServiceController(ServiceName);
            _ = controller.Status;
        }
        catch (InvalidOperationException)
        {
            controller?.Dispose();
            return;
        }

        using (controller)
        {
            if (controller.Status != ServiceControllerStatus.Stopped)
            {
                RunSc("stop", ServiceName);
                try
                {
                    controller.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(12));
                }
                catch (System.ServiceProcess.TimeoutException)
                {
                    throw new InvalidOperationException("Kvieta protection service did not stop in time.");
                }
            }
        }
    }

    private static void StopTrackedGuardianSessionIfPresent()
    {
        try
        {
            if (!File.Exists(ProcessStatePath))
            {
                return;
            }

            GuardianProcessState? state = JsonSerializer.Deserialize<GuardianProcessState>(
                File.ReadAllText(ProcessStatePath));
            if (state is null)
            {
                return;
            }

            using Process process = Process.GetProcessById(state.ProcessId);
            string? executablePath = ProcessSecurityHardener.TryGetExecutablePath(process.Id);
            if (process.HasExited ||
                process.SessionId != state.SessionId ||
                process.StartTime.ToUniversalTime().Ticks != state.StartTimeUtcTicks ||
                !string.Equals(
                    Path.GetFullPath(executablePath ?? string.Empty),
                    Path.GetFullPath(InstalledExecutablePath),
                    StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            process.Kill(entireProcessTree: true);
            if (!process.WaitForExit(5000))
            {
                throw new InvalidOperationException("Guardian session did not stop in time.");
            }
        }
        catch (ArgumentException)
        {
            // The tracked process already exited.
        }
        finally
        {
            TryDelete(ProcessStatePath);
        }
    }

    private static void RunSc(string verb, params string[] arguments)
    {
        ProcessStartInfo startInfo = new()
        {
            FileName = Path.Combine(Environment.SystemDirectory, "sc.exe"),
            UseShellExecute = false,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add(verb);
        foreach (string argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using Process process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Windows service manager could not be started.");
        process.WaitForExit();
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"Service operation failed ({verb}, {process.ExitCode}).");
        }
    }

    private static void VerifyGuardianFiles()
    {
        foreach (string path in new[]
        {
            EnrollmentPath, ProtectedSettingsPath, ProtectedSettingsPath + ".bak", ProtectedSettingsPath + ".lock",
            AdministrativeActivityPath, PostInstallControlCenterPath, ProcessStatePath, PolicyRecoveryBackupPath,
            ManagerDeviceEnrollmentStore.FilePath, Path.Combine(ProtectionDataDirectory, "guardian-auth-throttle.json"),
            Path.Combine(ProtectionDataDirectory, "manager-recovery-replay.json"), Path.Combine(ProtectionDataDirectory, "security-audit.jsonl")
        })
        {
            WindowsProtectedDirectory.VerifyFileIfPresent(path);
        }
    }

    private static void HardenProtectionDataAcl(string userSid) =>
        WindowsProtectedDirectory.Ensure(ProtectionDataDirectory, userSid);

    public static void HardenSensitiveFileAcl(string path) => RunIcacls(
        path,
        "/inheritance:r",
        "/grant:r",
        "*S-1-5-18:F",
        "*S-1-5-32-544:F");

    public static void HardenReadOnlyFileAcl(string path, string userSid) => RunIcacls(
        path,
        "/inheritance:r",
        "/grant:r",
        "*S-1-5-18:F",
        "*S-1-5-32-544:F",
        $"*{userSid}:R");

    public static void ConfigureSafeBootRegistration(bool enable)
    {
        if (!OperatingSystem.IsWindows() || !IsAdministrator()) return;

        try
        {
            const string minimalPath = @"SYSTEM\CurrentControlSet\Control\SafeBoot\Minimal";
            const string networkPath = @"SYSTEM\CurrentControlSet\Control\SafeBoot\Network";

            if (enable)
            {
                using var minKey = Registry.LocalMachine.CreateSubKey($@"{minimalPath}\{ServiceName}");
                minKey?.SetValue(null, "Service");

                using var netKey = Registry.LocalMachine.CreateSubKey($@"{networkPath}\{ServiceName}");
                netKey?.SetValue(null, "Service");
            }
            else
            {
                using var minKey = Registry.LocalMachine.OpenSubKey(minimalPath, writable: true);
                minKey?.DeleteSubKeyTree(ServiceName, throwOnMissingSubKey: false);

                using var netKey = Registry.LocalMachine.OpenSubKey(networkPath, writable: true);
                netKey?.DeleteSubKeyTree(ServiceName, throwOnMissingSubKey: false);
            }
        }
        catch { }
    }

    public static void HardenProtectedPolicyAcl(string userSid) => RunIcacls(
        ProtectedSettingsPath,
        "/inheritance:r",
        "/grant:r",
        "*S-1-5-18:F",
        "*S-1-5-32-544:F",
        $"*{userSid}:R");

    private static void RunIcacls(string path, params string[] arguments)
    {
        ProcessStartInfo startInfo = new()
        {
            FileName = Path.Combine(Environment.SystemDirectory, "icacls.exe"),
            UseShellExecute = false,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add(path);
        foreach (string argument in arguments) startInfo.ArgumentList.Add(argument);
        using Process process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Sensitive file permissions could not be configured.");
        process.WaitForExit();
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException("Sensitive file permissions could not be configured.");
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch
        {
            // Service removal has already succeeded; leftover state is inert.
        }
    }

    private static bool IsAdministrator()
    {
        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MoveFileEx(string existingFileName, string? newFileName, uint flags);

    private static object? ReadInstallerValue(string name)
    {
        try
        {
            using RegistryKey? key = Registry.LocalMachine.OpenSubKey(@"Software\Kvieta");
            return key?.GetValue(name);
        }
        catch
        {
            return null;
        }
    }

    private static Version? ReadRegisteredVersion() =>
        ReadInstallerValue("InstalledVersion") is string value && Version.TryParse(value, out Version? version)
            ? NormalizeProductVersion(version)
            : null;

    private static Version? ReadProductVersion(string? path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                return null;
            }

            FileVersionInfo versionInfo = FileVersionInfo.GetVersionInfo(path);
            string? fileVersion = versionInfo.FileVersion?.Split('+')[0];
            if (Version.TryParse(fileVersion, out Version? numericFileVersion))
            {
                return NormalizeProductVersion(numericFileVersion);
            }

            string? productVersion = versionInfo.ProductVersion?.Split('+')[0];
            return Version.TryParse(productVersion, out Version? numericProductVersion)
                ? NormalizeProductVersion(numericProductVersion)
                : null;
        }
        catch
        {
            return null;
        }
    }

    private static bool ProductVersionsEqual(Version? left, Version? right) =>
        NormalizeProductVersion(left) == NormalizeProductVersion(right);

    private static Version? NormalizeProductVersion(Version? version) =>
        version is null
            ? null
            : new Version(version.Major, version.Minor, Math.Max(0, version.Build));
}

public sealed record GuardianInstallRequest(
    string UserSid, string SettingsPath, string? SettingsSha256 = null, AdminCredential? ReplacementCredential = null);
public sealed record GuardianEnrollment(
    string UserSid,
    string SettingsPath,
    AdminCredential AdminPin,
    AdminCredential? PreviousAdminPin = null,
    string? MobilePolicyRoom = null,
    string? MobilePolicyKey = null,
    long MobilePolicySequence = 0,
    string? MobilePolicyPrivateKey = null,
    string? PreviousMobilePolicyRoom = null,
    long PreviousMobilePolicySequence = 0);

public sealed record GuardianProcessState(int ProcessId, int SessionId, long StartTimeUtcTicks);
