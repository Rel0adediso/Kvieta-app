using System.IO;
using System.Security.Principal;
using Kvieta.Core.Services;
using Microsoft.Win32;

namespace Kvieta.App.Services;

public sealed record UninstallCleanupResult(bool Succeeded, IReadOnlyList<string> FailedPaths);

public static class UninstallDataCleaner
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string StartupValueName = "Kvieta";

    public static UninstallCleanupResult Clean(string localDataPath, string userSid, bool removeLocalData)
    {
        List<string> failedPaths = [];
        try
        {
            using var token = KvietaGuardianService.TryGetPolicyUserToken(userSid);
            if (token is null) failedPaths.Add("Windows user cleanup");
            else WindowsIdentity.RunImpersonated(token, () =>
            {
                TryRemoveStartupRegistration(userSid, failedPaths);
                if (!SessionTaskManagerControl.TrySetTaskManagerDisabled(false, userSid))
                    failedPaths.Add("Task Manager policy");
                if (removeLocalData)
                    TryDeleteKvietaDirectory(localDataPath, path => IsSafeLocalDataDirectory(path, userSid), failedPaths);
            });
        }
        catch { failedPaths.Add("Windows user cleanup"); }

        try
        {
            if (!WebGuardService.ApplyDirect(new WebGuardPayload(false, false, false, [], userSid))) failedPaths.Add("Web Guard policies / hosts");
        }
        catch { failedPaths.Add("Web Guard policies / hosts"); }

        if (removeLocalData)
        {
            TryDeleteKvietaDirectory(
                ProtectionServiceManager.ProtectionDataDirectory,
                path =>
                {
                    if (!IsSafeProtectionDataDirectory(path)) return false;
                    if (Directory.Exists(path)) WindowsProtectedDirectory.Verify(path);
                    return true;
                },
                failedPaths);
        }

        return new UninstallCleanupResult(failedPaths.Count == 0, failedPaths);
    }

    public static bool IsSafeLocalDataDirectory(string path)
    {
        try
        {
            DirectoryInfo directory = new(Path.GetFullPath(path));
            return string.Equals(directory.Name, "Kvieta", StringComparison.OrdinalIgnoreCase) &&
                   string.Equals(directory.Parent?.Name, "Local", StringComparison.OrdinalIgnoreCase) &&
                   string.Equals(directory.Parent?.Parent?.Name, "AppData", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public static bool IsSafeLocalDataDirectory(string path, string userSid)
    {
        if (!IsSafeLocalDataDirectory(path) || string.IsNullOrWhiteSpace(userSid))
        {
            return false;
        }

        try
        {
            using RegistryKey? profileKey = Registry.LocalMachine.OpenSubKey(
                $@"Software\Microsoft\Windows NT\CurrentVersion\ProfileList\{userSid}");
            string? profilePath = profileKey?.GetValue("ProfileImagePath") as string;
            if (string.IsNullOrWhiteSpace(profilePath))
            {
                return false;
            }

            string expected = Path.GetFullPath(Path.Combine(
                Environment.ExpandEnvironmentVariables(profilePath),
                "AppData",
                "Local",
                "Kvieta"));
            return string.Equals(Path.GetFullPath(path), expected, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public static bool IsSafeProtectionDataDirectory(string path)
    {
        try
        {
            string expected = Path.GetFullPath(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                "Kvieta"));
            return string.Equals(Path.GetFullPath(path), expected, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static void TryDeleteKvietaDirectory(
        string path,
        Func<string, bool> safetyCheck,
        ICollection<string> failedPaths)
    {
        try
        {
            if (!safetyCheck(path))
            {
                failedPaths.Add(path);
                return;
            }
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
            failedPaths.Add(path);
        }
    }

    private static void TryRemoveStartupRegistration(string userSid, ICollection<string> failedPaths)
    {
        if (string.IsNullOrWhiteSpace(userSid) || !userSid.StartsWith("S-1-", StringComparison.Ordinal))
        {
            failedPaths.Add("Windows başlangıç kaydı");
            return;
        }

        try
        {
            using RegistryKey? key = Registry.Users.OpenSubKey($@"{userSid}\{RunKeyPath}", writable: true);
            key?.DeleteValue(StartupValueName, throwOnMissingValue: false);
        }
        catch
        {
            failedPaths.Add("Windows başlangıç kaydı");
        }
    }
}
