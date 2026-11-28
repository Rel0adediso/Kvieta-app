using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using Kvieta.Core.Models;
using Kvieta.Core.Services;

namespace Kvieta.App.Services;

public sealed class KvietaGuardianService : ServiceBase
{
    private const uint InvalidSessionId = 0xFFFFFFFF;
    private static bool _runtimePrepared;
    private CancellationTokenSource? _cancellation;
    private Task? _worker;

    public KvietaGuardianService()
    {
        ServiceName = ProtectionServiceManager.ServiceName;
        // Windows Installer must be able to stop the service during repair and uninstall.
        // The Service Control Manager does not grant SERVICE_STOP to standard users.
        CanStop = true;
        CanShutdown = true;
        AutoLog = false;
    }

    public static void RunService()
    {
        Run(new KvietaGuardianService());
    }

    internal static bool IsServiceLaunchedSession()
    {
        uint serviceProcessId = ProtectionPolicyChannel.GetGuardianServiceProcessId();
        if (serviceProcessId == 0) return false;

        return NtQueryInformationProcess(ProcessSecurityHardener.GetCurrentProcess(), 0, out ProcessBasicInformation information,
                Marshal.SizeOf<ProcessBasicInformation>(), out _) == 0 &&
            information.ParentProcessId == serviceProcessId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessBasicInformation
    {
        private nint _exitStatus;
        private nint _pebAddress;
        private nint _affinityMask;
        private nint _basePriority;
        private nint _processId;
        public nuint ParentProcessId;
    }

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(nint process, int informationClass,
        out ProcessBasicInformation information, int informationSize, out int returnLength);

    protected override void OnStart(string[] args)
    {
        ProtectionServiceManager.MigrateCredentialStorage();
        TryAudit("guardian.service", "started");
        _cancellation = new CancellationTokenSource();
        _worker = Task.WhenAll(
            Task.Run(() => WatchAsync(_cancellation.Token)),
            Task.Run(() => ProtectionPolicyChannel.RunServerAsync(_cancellation.Token)));
    }

    protected override void OnStop()
    {
        TryAudit("guardian.service", "stopped");
        StopWorker();
    }

    protected override void OnShutdown()
    {
        StopWorker();
        base.OnShutdown();
    }

    private void StopWorker()
    {
        _cancellation?.Cancel();
        try
        {
            _worker?.Wait(TimeSpan.FromSeconds(5));
        }
        catch
        {
            // Service shutdown should continue even if a poll was interrupted.
        }

        _worker = null;
        _cancellation?.Dispose();
        _cancellation = null;
    }

    private static readonly SemaphoreSlim WatchWakeGate = new(0, 1);
    private static int _activeWatchedPid;

    public static void TriggerWatchWake()
    {
        try
        {
            if (WatchWakeGate.CurrentCount == 0)
            {
                WatchWakeGate.Release();
            }
        }
        catch { }
    }

    private static void StartProcessWatcher(int pid)
    {
        if (Interlocked.Exchange(ref _activeWatchedPid, pid) == pid)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                using Process p = Process.GetProcessById(pid);
                await p.WaitForExitAsync();
            }
            catch { }
            finally
            {
                Interlocked.CompareExchange(ref _activeWatchedPid, 0, pid);
                TriggerWatchWake();
            }
        });
    }

    private static async Task WatchAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                if (await ApplyDuePersonalRelaxationAsync(cancellationToken))
                {
                    continue;
                }

                EnsureProtectedSession();
            }
            catch
            {
                // The next short poll retries transient logon and desktop transitions.
            }

            try
            {
                await WatchWakeGate.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private static async Task<bool> ApplyDuePersonalRelaxationAsync(CancellationToken cancellationToken)
    {
        await ProtectionPolicyChannel.PolicyWriteGate.WaitAsync(cancellationToken);
        try { return await ApplyDuePersonalRelaxationCoreAsync(cancellationToken); }
        finally { ProtectionPolicyChannel.PolicyWriteGate.Release(); }
    }

    private static async Task<bool> ApplyDuePersonalRelaxationCoreAsync(CancellationToken cancellationToken)
    {
        GuardianEnrollment? enrollment = ProtectionServiceManager.LoadEnrollment();
        if (enrollment is null || !File.Exists(ProtectionServiceManager.ProtectedSettingsPath))
        {
            return false;
        }

        string path = ProtectionServiceManager.ProtectedSettingsPath;
        ControlSettings before = await new JsonSettingsStore(path, readOnly: true).LoadAsync(cancellationToken);
        ControlSettings settings = await new JsonSettingsStore(path).LoadAsync(cancellationToken,
            target => WebGuardService.ApplyDirect(WebGuardService.FromSettings(target) with { UserSid = enrollment.UserSid }));
        if (before.PendingChange is not null && settings.PendingChange is null && settings.RequiresGuardian)
        {
            return true;
        }
        if (settings.RequiresGuardian)
        {
            return false;
        }

        if (!TryGetEnrolledUserEnvironment(enrollment.UserSid, out _, out UserEnvironment? user) || user is null)
        {
            return false;
        }

        if (settings.AdminPin.IsPublicMarker) settings.AdminPin = new AdminCredential();
        using (user)
        {
            string localSettings = Path.Combine(user.LocalAppData, "Kvieta", "settings.json");
            await WindowsIdentity.RunImpersonatedAsync(user.Token,
                () => new JsonSettingsStore(localSettings).SaveAsync(settings, cancellationToken));
        }
        await new SecurityAuditLog().AppendAsync(
            "guardian.personal-relaxation",
            "applied",
            cancellationToken);
        ProtectionServiceManager.DeactivateGuardianPolicy();
        return true;
    }

    private static void EnsureProtectedSession()
    {
        GuardianEnrollment? enrollment = ProtectionServiceManager.LoadEnrollment();
        if (enrollment is null)
        {
            return;
        }

        if (!TryGetEnrolledUserEnvironment(
                enrollment.UserSid,
                out uint sessionId,
                out UserEnvironment? user) ||
            user is null)
        {
            return;
        }

        using (user)
        {
            if (ShouldDeferForPostInstallControlCenter((int)sessionId))
            {
                return;
            }

            if (HasTrackedGuardian((int)sessionId))
            {
                return;
            }

            InitializeUsageState(user);
            int? processId = LaunchProtectedSession(user);
            if (processId is null)
            {
                return;
            }

            try
            {
                using Process process = Process.GetProcessById(processId.Value);
                WriteProcessState(new GuardianProcessState(
                    process.Id,
                    process.SessionId,
                    process.StartTime.ToUniversalTime().Ticks));
                TryAudit("guardian.session", "started");
                StartProcessWatcher(processId.Value);
            }
            catch
            {
                // The launched process exited before it could be tracked; retry next poll.
            }
        }
    }

    private static void InitializeUsageState(UserEnvironment user)
    {
        GuardianUsageStateStore.Verify(user.UserSid);
        if (GuardianUsageStateStore.Exists(user.UserSid)) return;
        UsageLedger initial = WindowsIdentity.RunImpersonated(user.Token, () =>
        {
            try
            {
                string path = Path.Combine(user.LocalAppData, "Kvieta", "usage.json");
                if (File.Exists(path) && new FileInfo(path).Length <= 8_388_608)
                    return new JsonUsageStore(path).LoadAsync().GetAwaiter().GetResult();
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
            {
                // The prior user-owned file is only a one-time history migration.
            }
            return new UsageLedger();
        });
        GuardianUsageStateStore.Save(user.UserSid, initial);
    }

    private static bool ShouldDeferForPostInstallControlCenter(int sessionId)
    {
        string path = ProtectionServiceManager.PostInstallControlCenterPath;
        if (!File.Exists(path))
        {
            return false;
        }

        TimeSpan graceElapsed = DateTime.UtcNow - File.GetCreationTimeUtc(path);
        if (graceElapsed > TimeSpan.FromMinutes(5))
        {
            File.Delete(path);
            return false;
        }

        bool controlCenterProcessAlive = false;
        foreach (Process process in Process.GetProcessesByName("Kvieta"))
        {
            using (process)
            {
                try
                {
                    controlCenterProcessAlive |= process.SessionId == sessionId &&
                        string.Equals(ProcessSecurityHardener.TryGetExecutablePath(process.Id), ProtectionServiceManager.InstalledExecutablePath,
                            StringComparison.OrdinalIgnoreCase);
                }
                catch
                {
                    // Ignore processes that exited or cannot be inspected.
                }
            }
        }
        string state = File.ReadAllText(path).Trim();
        if (controlCenterProcessAlive)
        {
            if (!string.Equals(state, "seen", StringComparison.Ordinal))
            {
                File.WriteAllText(path, "seen");
            }

            return true;
        }

        if (string.Equals(state, "seen", StringComparison.Ordinal) ||
            graceElapsed > TimeSpan.FromSeconds(45))
        {
            File.Delete(path);
            return false;
        }

        // Give setup enough time to close and display the management window.
        return true;
    }

    private static bool TryGetEnrolledUserEnvironment(
        string enrolledUserSid,
        out uint sessionId,
        out UserEnvironment? environment)
    {
        sessionId = InvalidSessionId;
        environment = null;

        List<uint> candidates = [];
        uint consoleSessionId = WTSGetActiveConsoleSessionId();
        if (consoleSessionId != InvalidSessionId)
        {
            candidates.Add(consoleSessionId);
        }

        if (WTSEnumerateSessions(
                IntPtr.Zero,
                0,
                1,
                out IntPtr sessions,
                out int sessionCount))
        {
            try
            {
                int itemSize = Marshal.SizeOf<WtsSessionInfo>();
                for (int index = 0; index < sessionCount; index++)
                {
                    WtsSessionInfo item = Marshal.PtrToStructure<WtsSessionInfo>(
                        IntPtr.Add(sessions, index * itemSize));
                    if (item.State == WtsConnectState.Active && !candidates.Contains(item.SessionId))
                    {
                        candidates.Add(item.SessionId);
                    }
                }
            }
            finally
            {
                WTSFreeMemory(sessions);
            }
        }

        foreach (uint candidate in candidates)
        {
            if (!TryGetUserEnvironment(candidate, out UserEnvironment? user) || user is null)
            {
                continue;
            }

            if (string.Equals(user.UserSid, enrolledUserSid, StringComparison.OrdinalIgnoreCase))
            {
                sessionId = candidate;
                environment = user;
                return true;
            }

            user.Dispose();
        }

        return false;
    }

    internal static SafeAccessTokenHandle? TryGetPolicyUserToken(string userSid)
    {
        using WindowsIdentity caller = WindowsIdentity.GetCurrent();
        if (caller.IsSystem)
        {
            if (!TryGetEnrolledUserEnvironment(userSid, out _, out UserEnvironment? user) || user is null)
                return null;
            using (user)
            {
                return DuplicateTokenEx(user.Token, 0x000C, IntPtr.Zero,
                    SecurityImpersonationLevel.SecurityImpersonation, TokenType.TokenImpersonation, out SafeAccessTokenHandle token)
                    ? token
                    : null;
            }
        }

        if (GetWindowThreadProcessId(GetShellWindow(), out uint shellProcessId) == 0) return null;
        using SafeProcessHandle shell = OpenProcess(0x1000, false, shellProcessId);
        if (shell.IsInvalid || !OpenProcessToken(shell, 0x000E, out SafeAccessTokenHandle desktopToken)) return null;
        using (desktopToken)
        using (WindowsIdentity desktop = new(desktopToken.DangerousGetHandle()))
        {
            if (!string.Equals(desktop.User?.Value, userSid, StringComparison.Ordinal) ||
                new WindowsPrincipal(desktop).IsInRole(WindowsBuiltInRole.Administrator) && caller.User?.Value != userSid)
                return null;

            return DuplicateTokenEx(desktopToken, 0x000C, IntPtr.Zero,
                SecurityImpersonationLevel.SecurityImpersonation, TokenType.TokenImpersonation, out SafeAccessTokenHandle token)
                ? token
                : null;
        }
    }

    [DllImport("user32.dll")]
    private static extern nint GetShellWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint window, out uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, bool inheritHandle, uint processId);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);

    private static bool HasTrackedGuardian(int sessionId)
    {
        try
        {
            if (!File.Exists(ProtectionServiceManager.ProcessStatePath))
            {
                return false;
            }

            GuardianProcessState? state = JsonSerializer.Deserialize<GuardianProcessState>(
                File.ReadAllText(ProtectionServiceManager.ProcessStatePath));
            if (state is null || state.SessionId != sessionId)
            {
                return false;
            }

            using Process process = Process.GetProcessById(state.ProcessId);
            string? executablePath = ProcessSecurityHardener.TryGetExecutablePath(process.Id);
            bool isAlive = !process.HasExited &&
                process.SessionId == sessionId &&
                process.StartTime.ToUniversalTime().Ticks == state.StartTimeUtcTicks &&
                string.Equals(
                    Path.GetFullPath(executablePath ?? string.Empty),
                    Path.GetFullPath(ProtectionServiceManager.InstalledExecutablePath),
                    StringComparison.OrdinalIgnoreCase);

            if (isAlive)
            {
                StartProcessWatcher(state.ProcessId);
            }

            return isAlive;
        }
        catch
        {
            return false;
        }
    }

    private static int? LaunchProtectedSession(UserEnvironment user)
    {
        string executable = ProtectionServiceManager.InstalledExecutablePath;
        if (!File.Exists(executable))
        {
            return null;
        }

        if (!DuplicateTokenEx(
                user.Token,
                0x02000000,
                IntPtr.Zero,
                SecurityImpersonationLevel.SecurityIdentification,
                TokenType.TokenPrimary,
                out SafeAccessTokenHandle primaryToken))
        {
            return null;
        }

        using (primaryToken)
        {
            if (!CreateEnvironmentBlock(out IntPtr environment, primaryToken, false))
            {
                return null;
            }

            try
            {
                string runtime = PrepareSessionRuntime(executable);
                nint cleanEnvironment = CreateSessionEnvironment(environment, runtime);
                StartupInfo startupInfo = new()
                {
                    Cb = Marshal.SizeOf<StartupInfo>(),
                    Desktop = "winsta0\\default"
                };
                string commandLine = $"\"{executable}\" --guardian-session";
                SecurityAttributes processAttributes = new() { Length = Marshal.SizeOf<SecurityAttributes>() };
                SecurityAttributes threadAttributes = new() { Length = Marshal.SizeOf<SecurityAttributes>() };
                try
                {
                    processAttributes.Descriptor = ProcessSecurityHardener.CreateGuardianLaunchDescriptor(thread: false);
                    threadAttributes.Descriptor = ProcessSecurityHardener.CreateGuardianLaunchDescriptor(thread: true);
                    if (CreateProcessAsUser(
                        primaryToken,
                        executable,
                        new StringBuilder(commandLine),
                        ref processAttributes,
                        ref threadAttributes,
                        false,
                        0x00000400,
                        cleanEnvironment,
                        Path.GetDirectoryName(executable),
                        ref startupInfo,
                        out ProcessInformation processInformation))
                    {
                        CloseHandle(processInformation.Process);
                        CloseHandle(processInformation.Thread);
                        return processInformation.ProcessId;
                    }
                }
                finally
                {
                    ProcessSecurityHardener.FreeLaunchDescriptor(processAttributes.Descriptor);
                    ProcessSecurityHardener.FreeLaunchDescriptor(threadAttributes.Descriptor);
                    Marshal.FreeHGlobal(cleanEnvironment);
                }
            }
            finally
            {
                DestroyEnvironmentBlock(environment);
            }
        }

        return null;
    }

    private static string PrepareSessionRuntime(string executable)
    {
        string runtime = Path.Combine(ProtectionServiceManager.InstallDirectory, "GuardianRuntime");
        if (_runtimePrepared) return runtime;

        WindowsProtectedDirectory.Ensure(runtime,
            new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null).Value, inheritRead: true);
        ProcessStartInfo preparation = new(executable, "--prepare-guardian-runtime")
        {
            WorkingDirectory = ProtectionServiceManager.InstallDirectory,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        preparation.Environment["DOTNET_BUNDLE_EXTRACT_BASE_DIR"] = runtime;
        using Process process = Process.Start(preparation) ??
            throw new IOException("The Guardian runtime could not be prepared.");
        if (!process.WaitForExit(15000) || process.ExitCode != 0)
            throw new IOException("The Guardian runtime could not be prepared.");

        _runtimePrepared = true;
        return runtime;
    }

    private static nint CreateSessionEnvironment(nint environment, string runtime)
    {
        List<string> entries = [];
        for (int offset = 0; ;)
        {
            string? entry = Marshal.PtrToStringUni(environment + offset);
            if (string.IsNullOrEmpty(entry)) break;
            offset += (entry.Length + 1) * sizeof(char);
            if (!entry.StartsWith("DOTNET_", StringComparison.OrdinalIgnoreCase) &&
                !entry.StartsWith("CORECLR_", StringComparison.OrdinalIgnoreCase) &&
                !entry.StartsWith("COMPLUS_", StringComparison.OrdinalIgnoreCase) &&
                !entry.StartsWith("COR_", StringComparison.OrdinalIgnoreCase) &&
                !entry.StartsWith("PATH=", StringComparison.OrdinalIgnoreCase))
                entries.Add(entry);
        }

        entries.Add("DOTNET_BUNDLE_EXTRACT_BASE_DIR=" + runtime);
        entries.Add("PATH=" + Environment.SystemDirectory + ";" + Path.GetDirectoryName(Environment.SystemDirectory));
        entries.Sort(StringComparer.OrdinalIgnoreCase);
        return Marshal.StringToHGlobalUni(string.Join('\0', entries) + '\0');
    }

    private static bool TryGetUserEnvironment(uint sessionId, out UserEnvironment? environment)
    {
        environment = null;
        if (!WTSQueryUserToken(sessionId, out SafeAccessTokenHandle token))
        {
            return false;
        }

        if (!CreateEnvironmentBlock(out IntPtr block, token, false))
        {
            token.Dispose();
            return false;
        }

        try
        {
            string? localAppData = ReadEnvironmentVariable(block, "LOCALAPPDATA");
            if (string.IsNullOrWhiteSpace(localAppData))
            {
                token.Dispose();
                return false;
            }

            using WindowsIdentity identity = new(token.DangerousGetHandle());
            string? userSid = identity.User?.Value;
            if (string.IsNullOrWhiteSpace(userSid))
            {
                token.Dispose();
                return false;
            }

            environment = new UserEnvironment(token, localAppData, userSid);
            return true;
        }
        finally
        {
            DestroyEnvironmentBlock(block);
        }
    }

    private static string? ReadEnvironmentVariable(IntPtr block, string name)
    {
        IntPtr cursor = block;
        while (true)
        {
            string? entry = Marshal.PtrToStringUni(cursor);
            if (string.IsNullOrEmpty(entry))
            {
                return null;
            }

            if (entry.StartsWith($"{name}=", StringComparison.OrdinalIgnoreCase))
            {
                return entry[(name.Length + 1)..];
            }

            cursor = IntPtr.Add(cursor, (entry.Length + 1) * sizeof(char));
        }
    }

    private static void WriteProcessState(GuardianProcessState state)
    {
        Directory.CreateDirectory(ProtectionServiceManager.ProtectionDataDirectory);
        string temporaryPath = ProtectionServiceManager.ProcessStatePath + ".tmp";
        File.WriteAllText(temporaryPath, JsonSerializer.Serialize(state));
        File.Move(temporaryPath, ProtectionServiceManager.ProcessStatePath, overwrite: true);
    }

    private static void TryAudit(string eventName, string outcome)
    {
        try
        {
            new SecurityAuditLog().AppendAsync(eventName, outcome).GetAwaiter().GetResult();
        }
        catch
        {
            // Audit storage failure must not stop the watchdog recovery loop.
        }
    }

    private sealed class UserEnvironment(SafeAccessTokenHandle token, string localAppData, string userSid) : IDisposable
    {
        public SafeAccessTokenHandle Token { get; } = token;
        public string LocalAppData { get; } = localAppData;
        public string UserSid { get; } = userSid;
        public void Dispose() => Token.Dispose();
    }


    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        public int Cb;
        public string? Reserved;
        public string? Desktop;
        public string? Title;
        public int X;
        public int Y;
        public int XSize;
        public int YSize;
        public int XCountChars;
        public int YCountChars;
        public int FillAttribute;
        public int Flags;
        public short ShowWindow;
        public short Reserved2;
        public IntPtr ReservedPointer;
        public IntPtr StandardInput;
        public IntPtr StandardOutput;
        public IntPtr StandardError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public IntPtr Process;
        public IntPtr Thread;
        public int ProcessId;
        public int ThreadId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WtsSessionInfo
    {
        public uint SessionId;
        public IntPtr WinStationName;
        public WtsConnectState State;
    }

    private enum WtsConnectState
    {
        Active,
        Connected,
        ConnectQuery,
        Shadow,
        Disconnected,
        Idle,
        Listen,
        Reset,
        Down,
        Init
    }

    private enum SecurityImpersonationLevel { SecurityAnonymous, SecurityIdentification, SecurityImpersonation, SecurityDelegation }
    private enum TokenType { TokenPrimary = 1, TokenImpersonation }

    [DllImport("kernel32.dll")]
    private static extern uint WTSGetActiveConsoleSessionId();

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSQueryUserToken(uint sessionId, out SafeAccessTokenHandle token);

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSEnumerateSessions(
        IntPtr server,
        int reserved,
        int version,
        out IntPtr sessionInfo,
        out int count);

    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(IntPtr memory);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool DuplicateTokenEx(SafeAccessTokenHandle existingToken, uint desiredAccess, IntPtr tokenAttributes,
        SecurityImpersonationLevel impersonationLevel, TokenType tokenType, out SafeAccessTokenHandle newToken);

    [DllImport("userenv.dll", SetLastError = true)]
    private static extern bool CreateEnvironmentBlock(out IntPtr environment, SafeAccessTokenHandle token, bool inherit);

    [DllImport("userenv.dll")]
    private static extern bool DestroyEnvironmentBlock(IntPtr environment);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessAsUser(SafeAccessTokenHandle token, string? applicationName, StringBuilder commandLine,
        ref SecurityAttributes processAttributes, ref SecurityAttributes threadAttributes, bool inheritHandles, uint creationFlags, IntPtr environment,
        string? currentDirectory, ref StartupInfo startupInfo, out ProcessInformation processInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        public int Length;
        public nint Descriptor;
        [MarshalAs(UnmanagedType.Bool)]
        public bool InheritHandle;
    }
}
