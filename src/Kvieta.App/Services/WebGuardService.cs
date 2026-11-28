using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using Kvieta.Core.Models;
using Kvieta.Core.Services;

namespace Kvieta.App.Services;

public sealed record WebGuardPayload(
    bool WebGuardEnabled,
    bool SafeSearchEnforced,
    bool BlockShortFormVideo,
    List<string> BlockedWebDomains,
    string? UserSid = null);

public static class WebGuardService
{
    private const string BlockStart = "# >>> KVIETA WEB GUARD >>>";
    private const string BlockEnd = "# <<< KVIETA WEB GUARD <<<";
    private const string FirefoxPolicyPath = @"Software\Policies\Mozilla\Firefox";
    private const string LegacyExtension = "jiaopdjbehhjgokpphdfgmapkobbnmjp;https://clients2.google.com/service/update2/crx";
    private const string LegacyPolicyMigrationValue = "LegacyWebGuardMigration";
    private static readonly string[] ChromiumPolicies = [
        @"Software\Policies\BraveSoftware\Brave", @"Software\Policies\Google\Chrome",
        @"Software\Policies\Microsoft\Edge", @"Software\Policies\Chromium",
        @"Software\Policies\Vivaldi", @"Software\Policies\Opera Software", @"Software\Policies\Opera"
    ];

    [DllImport("dnsapi.dll", EntryPoint = "DnsFlushResolverCache", SetLastError = true)]
    private static extern int DnsFlushResolverCache();

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Auto)]
    private static extern nint SendMessageTimeout(
        nint hWnd,
        uint msg,
        nuint wParam,
        string lParam,
        uint fuFlags,
        uint uTimeout,
        out nuint lpdwResult);

    private const nint HWND_BROADCAST = 0xffff;
    private const uint WM_SETTINGCHANGE = 0x001A;
    private const uint SMTO_ABORTIFHUNG = 0x0002;

    private static string GetHostsPath()
    {
        string systemRoot = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        return Path.Combine(systemRoot, "System32", "drivers", "etc", "hosts");
    }

    public static bool IsAdministrator()
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            using WindowsIdentity identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    public static WebGuardPayload FromSettings(ControlSettings settings) => new(
        settings.WebGuardEnabled,
        settings.SafeSearchEnforced,
        settings.BlockShortFormVideo,
        settings.BlockedWebDomains ?? [],
        WindowsIdentity.GetCurrent().User?.Value);

    public static bool Apply(ControlSettings settings)
    {
        if (!OperatingSystem.IsWindows()) return false;

        WebGuardPayload payload = FromSettings(settings);

        if (!NeedsApply(payload))
        {
            return true;
        }

        if (IsAdministrator())
        {
            return ApplyDirect(payload);
        }

        // Request UAC elevation via self worker process
        return RunElevatedWorker(payload);
    }

    internal static async Task<bool> RestoreLegacyPoliciesAsync(string sid)
    {
        if (!IsAdministrator() || !LegacyPolicyMigrationPending()) return false;
        string userSid = new SecurityIdentifier(sid).Value;
        var enrollment = ProtectionServiceManager.LoadEnrollment();
        string? settingsPath;
        if (File.Exists(ProtectionServiceManager.ProtectedSettingsPath))
        {
            if (enrollment?.UserSid != userSid) return false;
            settingsPath = ProtectionServiceManager.ProtectedSettingsPath;
        }
        else
        {
            using RegistryKey? profile = Registry.LocalMachine.OpenSubKey(
                $@"Software\Microsoft\Windows NT\CurrentVersion\ProfileList\{userSid}");
            string? directory = profile?.GetValue("ProfileImagePath") as string;
            if (string.IsNullOrEmpty(directory)) return false;
            settingsPath = Path.Combine(directory, "AppData", "Local", "Kvieta", "settings.json");
        }
        var settings = await new JsonSettingsStore(settingsPath, readOnly: true).LoadAsync();
        return ApplyDirect(FromSettings(settings) with { UserSid = userSid });
    }

    private static bool NeedsApply(WebGuardPayload payload)
    {
        if (payload.WebGuardEnabled)
        {
            return true;
        }

        try
        {
            string hostsPath = GetHostsPath();
            if (File.Exists(hostsPath) && File.ReadAllText(hostsPath, Encoding.UTF8).Contains(BlockStart, StringComparison.Ordinal))
            {
                return true;
            }

            using RegistryKey? journal = Registry.LocalMachine.OpenSubKey(RegistryPolicyOwner.JournalPath);
            if (journal?.GetValue("State") is string state && state != "{}") return true;
            using RegistryKey? user = OpenUserHive(payload.UserSid, writable: false);
            if (user is not null)
            {
                var userRegistry = new WindowsPolicyRegistry(user);
                if (userRegistry.Read(RegistryPolicyOwner.JournalPath, "State") is string userState && userState != "{}")
                    return true;
                if (LegacyPolicyMigrationPending()) return true;
            }
        }
        catch
        {
        }

        return false;
    }

    private static bool RunElevatedWorker(WebGuardPayload payload)
    {
        try
        {
            string executablePath = Environment.ProcessPath ??
                Process.GetCurrentProcess().MainModule?.FileName ??
                Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Kvieta.exe");

            if (!File.Exists(executablePath))
            {
                return false;
            }

            string json = JsonSerializer.Serialize(payload);
            string base64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(json));

            ProcessStartInfo startInfo = new()
            {
                FileName = executablePath,
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden,
                CreateNoWindow = true
            };
            startInfo.ArgumentList.Add("--apply-web-guard");
            startInfo.ArgumentList.Add(base64);

            using Process? process = Process.Start(startInfo);
            if (process is not null)
            {
                return process.WaitForExit(30000) && process.ExitCode == 0;
            }

            return false;
        }
        catch
        {
            // User clicked No on UAC or elevation was cancelled
            return false;
        }
    }

    public static int ExecuteElevatedWorker(string? payloadBase64)
    {
        if (string.IsNullOrWhiteSpace(payloadBase64))
        {
            return 1;
        }

        try
        {
            byte[] bytes = Convert.FromBase64String(payloadBase64);
            string json = Encoding.UTF8.GetString(bytes);
            WebGuardPayload? payload = JsonSerializer.Deserialize<WebGuardPayload>(json);
            if (payload is null) return 1;

            return ApplyDirect(payload) ? 0 : 1;
        }
        catch
        {
            return 1;
        }
    }

    public static bool ApplyDirect(WebGuardPayload payload)
    {
        if (!OperatingSystem.IsWindows() || !IsAdministrator()) return false;
        payload = Normalize(payload);

        if (!MigrateLegacyBrowserPolicies(payload)) return false;
        bool browserOk = ApplyBrowserPolicies(payload);
        bool hostsOk = ApplyHostsFile(payload);

        try
        {
            _ = SendMessageTimeout(HWND_BROADCAST, WM_SETTINGCHANGE, 0, "Policy", SMTO_ABORTIFHUNG, 2000, out _);
        }
        catch
        {
        }

        return browserOk && hostsOk;
    }

    public static WebGuardPayload Normalize(WebGuardPayload payload) => payload.WebGuardEnabled ? payload : payload with
    {
        SafeSearchEnforced = false,
        BlockShortFormVideo = false,
        BlockedWebDomains = []
    };

    private static bool ApplyHostsFile(WebGuardPayload payload)
    {
        string hostsPath = GetHostsPath();
        if (!File.Exists(hostsPath)) return !payload.WebGuardEnabled;

        try
        {
            string content = File.ReadAllText(hostsPath, Encoding.UTF8);
            string sanitized = RemoveKvietaBlock(content);

            bool shouldBlock = payload.WebGuardEnabled;
            if (shouldBlock && (payload.BlockedWebDomains.Count > 0 || payload.SafeSearchEnforced || payload.BlockShortFormVideo))
            {
                var sb = new StringBuilder(sanitized.TrimEnd());
                sb.AppendLine();
                sb.AppendLine(BlockStart);

                if (payload.SafeSearchEnforced)
                {
                    sb.AppendLine("# Google SafeSearch");
                    sb.AppendLine("216.239.38.120 forcesafesearch.google.com");
                    sb.AppendLine("216.239.38.120 google.com");
                    sb.AppendLine("216.239.38.120 www.google.com");
                    sb.AppendLine("216.239.38.120 google.com.tr");
                    sb.AppendLine("216.239.38.120 www.google.com.tr");

                    sb.AppendLine("# Bing Strict SafeSearch");
                    sb.AppendLine("204.79.197.220 strict.bing.com");
                    sb.AppendLine("204.79.197.220 bing.com");
                    sb.AppendLine("204.79.197.220 www.bing.com");

                    sb.AppendLine("# YouTube Restricted Mode");
                    sb.AppendLine("216.239.38.119 restrict.youtube.com");
                    sb.AppendLine("216.239.38.119 youtube.com");
                    sb.AppendLine("216.239.38.119 www.youtube.com");
                    sb.AppendLine("216.239.38.119 m.youtube.com");
                    sb.AppendLine("216.239.38.119 youtubei.googleapis.com");
                }

                if (payload.BlockShortFormVideo)
                {
                    sb.AppendLine("# Dopamine Trap Protection (TikTok)");
                    sb.AppendLine("0.0.0.0 tiktok.com");
                    sb.AppendLine("0.0.0.0 www.tiktok.com");
                    sb.AppendLine("0.0.0.0 m.tiktok.com");
                    sb.AppendLine("0.0.0.0 v.tiktok.com");
                }

                if (payload.BlockedWebDomains.Count > 0)
                {
                    sb.AppendLine("# Blocked Domains");
                    foreach (string rawDomain in payload.BlockedWebDomains)
                    {
                        string domain = CleanDomain(rawDomain);
                        if (string.IsNullOrWhiteSpace(domain)) continue;

                        sb.AppendLine($"0.0.0.0 {domain}");
                        if (!domain.StartsWith("www.", StringComparison.OrdinalIgnoreCase))
                        {
                            sb.AppendLine($"0.0.0.0 www.{domain}");
                        }
                    }
                }

                sb.AppendLine(BlockEnd);
                sanitized = sb.ToString();
            }

            FileAttributes originalAttributes = File.GetAttributes(hostsPath);
            if ((originalAttributes & FileAttributes.ReadOnly) != 0)
            {
                File.SetAttributes(hostsPath, originalAttributes & ~FileAttributes.ReadOnly);
            }

            string temporary = hostsPath + ".kvieta-" + Guid.NewGuid().ToString("N");
            try
            {
                File.WriteAllText(temporary, sanitized, new UTF8Encoding(false));
                File.Replace(temporary, hostsPath, null);
            }
            finally
            {
                if (File.Exists(temporary)) File.Delete(temporary);
                File.SetAttributes(hostsPath, originalAttributes);
            }

            try { DnsFlushResolverCache(); }
            catch { }

            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string RemoveKvietaBlock(string content)
    {
        int startIndex = content.IndexOf(BlockStart, StringComparison.Ordinal);
        if (startIndex == -1) return content;

        int endIndex = content.IndexOf(BlockEnd, StringComparison.Ordinal);
        if (endIndex < startIndex) throw new InvalidDataException("Incomplete Kvieta hosts block; manual repair required.");

        endIndex += BlockEnd.Length;
        string before = content.Substring(0, startIndex).TrimEnd();
        string after = content.Substring(endIndex).TrimStart();

        return string.IsNullOrEmpty(after)
            ? before + Environment.NewLine
            : before + Environment.NewLine + after;
    }

    private static readonly Regex DomainValidationRegex = new(
        @"^[a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?(\.[a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?)*$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public static string CleanDomain(string input)
    {
        if (string.IsNullOrWhiteSpace(input)) return string.Empty;

        string cleaned = input.Replace("\r", string.Empty)
                              .Replace("\n", string.Empty)
                              .Replace("\t", string.Empty)
                              .Replace(" ", string.Empty)
                              .Trim()
                              .ToLowerInvariant();

        if (cleaned.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            cleaned = cleaned.Substring(8);
        }
        else if (cleaned.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            cleaned = cleaned.Substring(7);
        }

        int slashIndex = cleaned.IndexOf('/');
        if (slashIndex != -1)
        {
            cleaned = cleaned.Substring(0, slashIndex);
        }

        int colonIndex = cleaned.IndexOf(':');
        if (colonIndex != -1)
        {
            cleaned = cleaned.Substring(0, colonIndex);
        }

        return DomainValidationRegex.IsMatch(cleaned) ? cleaned : string.Empty;
    }

    private static (List<string> Chromium, List<string> Firefox) BuildUrlBlocklists(WebGuardPayload payload)
    {
        List<string> chromiumUrlBlocklist = [];
        List<string> firefoxUrlBlocklist = [];

        if (payload.BlockShortFormVideo)
        {
            // Chromium URLBlocklist schema: [scheme://][.]host[:port][/path] (no * wildcards in host or path)
            chromiumUrlBlocklist.AddRange([
                // YouTube Shorts navigations and internal streaming APIs
                ".youtube.com/shorts",
                "www.youtube.com/shorts",
                "youtube.com/shorts",
                "m.youtube.com/shorts",
                "youtu.be/shorts",
                ".youtube.com/youtubei/v1/reel",
                "www.youtube.com/youtubei/v1/reel",
                "youtube.com/youtubei/v1/reel",
                "m.youtube.com/youtubei/v1/reel",
                // Instagram Reels
                ".instagram.com/reels",
                "www.instagram.com/reels",
                "instagram.com/reels",
                ".instagram.com/reel",
                "www.instagram.com/reel",
                "instagram.com/reel",
                ".instagram.com/api/v1/clips",
                "www.instagram.com/api/v1/clips",
                "instagram.com/api/v1/clips",
                // Facebook Reels
                ".facebook.com/reel",
                "www.facebook.com/reel",
                "facebook.com/reel",
                ".facebook.com/reels",
                "www.facebook.com/reels",
                "facebook.com/reels",
                // TikTok
                ".tiktok.com",
                "tiktok.com",
                "www.tiktok.com",
                "m.tiktok.com",
                "v.tiktok.com"
            ]);

            // Firefox WebsiteFilter schema: WebExtension match patterns (*://<host>/<path>)
            firefoxUrlBlocklist.AddRange([
                "*://*.youtube.com/shorts*",
                "*://youtube.com/shorts*",
                "*://m.youtube.com/shorts*",
                "*://*.youtube.com/youtubei/v1/reel*",
                "*://*.instagram.com/reels*",
                "*://instagram.com/reels*",
                "*://*.instagram.com/reel*",
                "*://instagram.com/reel*",
                "*://*.facebook.com/reel*",
                "*://*.facebook.com/reels*",
                "*://facebook.com/reel*",
                "*://facebook.com/reels*",
                "*://*.tiktok.com/*",
                "*://tiktok.com/*"
            ]);
        }

        if (payload.WebGuardEnabled && payload.BlockedWebDomains.Count > 0)
        {
            foreach (string raw in payload.BlockedWebDomains)
            {
                string domain = CleanDomain(raw);
                if (string.IsNullOrWhiteSpace(domain)) continue;

                chromiumUrlBlocklist.Add(domain);

                firefoxUrlBlocklist.Add($"*://*.{domain}/*");
                firefoxUrlBlocklist.Add($"*://{domain}/*");
            }
        }

        return (chromiumUrlBlocklist, firefoxUrlBlocklist);
    }

    private static bool ApplyBrowserPolicies(WebGuardPayload payload)
    {
        var (chromiumUrlBlocklist, firefoxUrlBlocklist) = BuildUrlBlocklists(payload);
        bool allOk = true;
        foreach (string basePath in ChromiumPolicies)
        {
            allOk &= ApplyToRegistryHive(Registry.LocalMachine, basePath, payload, chromiumUrlBlocklist);
        }

        allOk &= ApplyToFirefox(payload, firefoxUrlBlocklist);
        return allOk;
    }

    private static RegistryKey? OpenUserHive(string? sid, bool writable) => sid is null ? null :
        Registry.Users.OpenSubKey(new SecurityIdentifier(sid).Value, writable);

    private static bool IsMirrored(IPolicyRegistry machine, IPolicyRegistry user, string path, string name, object value) =>
        Equals(machine.Read(path, name), value) && Equals(user.Read(path, name), value);

    private static bool LegacyPolicyMigrationPending()
    {
        using RegistryKey? installer = Registry.LocalMachine.OpenSubKey(@"Software\Kvieta");
        return installer?.GetValue(LegacyPolicyMigrationValue) is 1;
    }

    private static bool MigrateLegacyBrowserPolicies(WebGuardPayload payload)
    {
        try
        {
            if (payload.UserSid is not { } sid) return !LegacyPolicyMigrationPending();
            using var impersonationToken = KvietaGuardianService.TryGetPolicyUserToken(sid);
            if (impersonationToken is null) return !LegacyPolicyMigrationPending();
            var machine = new WindowsPolicyRegistry(Registry.LocalMachine);
            var user = new UserBrowserPolicyRegistry(sid, impersonationToken);
            using RegistryPolicyOwner userOwner = new(user, acceptsJournalEntry: IsBrowserPolicyValue);
            if (!LegacyPolicyMigrationPending())
            {
                userOwner.RestoreAll();
                return true;
            }

            var domains = new HashSet<string>(payload.BlockedWebDomains, StringComparer.OrdinalIgnoreCase);
            bool hasLegacyEvidence = payload.WebGuardEnabled || ChromiumPolicies.Any(path =>
                IsMirrored(machine, user, path + @"\ExtensionInstallForcelist", "1", LegacyExtension));
            if (File.Exists(GetHostsPath()))
            {
                string hosts = File.ReadAllText(GetHostsPath());
                int start = hosts.IndexOf(BlockStart, StringComparison.Ordinal);
                int end = start < 0 ? -1 : hosts.IndexOf(BlockEnd, start, StringComparison.Ordinal);
                if (end > start)
                {
                    hasLegacyEvidence = true;
                    string previousBlock = hosts[start..end];
                    int customDomains = previousBlock.IndexOf("# Blocked Domains", StringComparison.Ordinal);
                    if (customDomains >= 0)
                        foreach (Match match in Regex.Matches(previousBlock[customDomains..], @"(?m)^0\.0\.0\.0 ([a-z0-9.-]+)\r?$"))
                            domains.Add(match.Groups[1].Value);
                }
            }
            var legacy = payload with { WebGuardEnabled = true, BlockShortFormVideo = true, BlockedWebDomains = [.. domains] };
            var (chromium, firefox) = BuildUrlBlocklists(legacy);
            using RegistryPolicyOwner machineOwner = new(machine);

            void RestoreMirror(string path, string name, object value, RegistryValueKind kind = RegistryValueKind.String)
            {
                if (!hasLegacyEvidence || !IsMirrored(machine, user, path, name, value)) return;
                machineOwner.AdoptLegacy(path, name, value, kind);
                userOwner.AdoptLegacy(path, name, value, kind);
                machineOwner.Set(path, name, null);
                userOwner.Set(path, name, null);
            }
            void RestoreList(string path, List<string> expected)
            {
                var known = expected.ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (string name in user.Names(path))
                    if (int.TryParse(name, out int slot) && slot > 0 && user.Read(path, name) is string value && known.Contains(value))
                        RestoreMirror(path, name, value);
            }

            foreach (string path in ChromiumPolicies)
            {
                RestoreList(path + @"\URLBlocklist", chromium);
                RestoreMirror(path + @"\ExtensionInstallForcelist", "1", LegacyExtension);
                RestoreMirror(path, "ForceGoogleSafeSearch", 1, RegistryValueKind.DWord);
                RestoreMirror(path, "ForceYouTubeRestrict", 2, RegistryValueKind.DWord);
                RestoreMirror(path, "DnsOverHttpsMode", "off");
                RestoreMirror(path, "BuiltInDnsClientEnabled", 0, RegistryValueKind.DWord);
            }
            RestoreList(FirefoxPolicyPath + @"\WebsiteFilter\Block", firefox);
            RestoreMirror(FirefoxPolicyPath + @"\DNSOverHTTPS", "Enabled", 0, RegistryValueKind.DWord);
            RestoreMirror(FirefoxPolicyPath + @"\DNSOverHTTPS", "Locked", 1, RegistryValueKind.DWord);
            userOwner.RestoreAll();
            using RegistryKey? installer = Registry.LocalMachine.OpenSubKey(@"Software\Kvieta", writable: true);
            installer?.DeleteValue(LegacyPolicyMigrationValue, false);
            return true;
        }
        catch { return false; }
    }

    private sealed class UserBrowserPolicyRegistry(string sid, Microsoft.Win32.SafeHandles.SafeAccessTokenHandle token) : IPolicyRegistry
    {
        private T WithUserHive<T>(bool writable, Func<IPolicyRegistry, T> action) =>
            WindowsIdentity.RunImpersonated(token, () =>
            {
                using RegistryKey root = OpenUserHive(sid, writable) ??
                    throw new InvalidOperationException("The browser policy user's registry hive is unavailable.");
                return action(new WindowsPolicyRegistry(root));
            });

        public object? Read(string path, string name) => WithUserHive(false, registry => registry.Read(path, name));
        public RegistryValueKind Kind(string path, string name) => WithUserHive(false, registry => registry.Kind(path, name));
        public string[] Names(string path) => WithUserHive(false, registry => registry.Names(path));
        public void Write(string path, string name, object value, RegistryValueKind kind) =>
            WithUserHive(true, registry => { registry.Write(path, name, value, kind); return true; });
        public void Delete(string path, string name) =>
            WithUserHive(true, registry => { registry.Delete(path, name); return true; });
    }

    private static bool IsBrowserPolicyValue(string path, string name)
    {
        foreach (string browser in ChromiumPolicies)
        {
            if (string.Equals(path, browser, StringComparison.OrdinalIgnoreCase))
                return name is "ForceGoogleSafeSearch" or "ForceYouTubeRestrict" or "DnsOverHttpsMode" or "BuiltInDnsClientEnabled";
            if (string.Equals(path, browser + @"\ExtensionInstallForcelist", StringComparison.OrdinalIgnoreCase))
                return name == "1";
            if (string.Equals(path, browser + @"\URLBlocklist", StringComparison.OrdinalIgnoreCase))
                return IsPolicySlot(name);
        }
        if (string.Equals(path, FirefoxPolicyPath + @"\DNSOverHTTPS", StringComparison.OrdinalIgnoreCase))
            return name is "Enabled" or "Locked";
        return string.Equals(path, FirefoxPolicyPath + @"\WebsiteFilter\Block", StringComparison.OrdinalIgnoreCase) &&
            IsPolicySlot(name);
    }

    private static bool IsPolicySlot(string name) => name is { Length: > 0 and <= 10 } &&
        name.All(char.IsAsciiDigit) && int.TryParse(name, out int slot) && slot > 0;

    private static bool ApplyToRegistryHive(RegistryKey root, string basePath, WebGuardPayload payload, List<string> urlBlocklist)
    {
        try
        {
            using RegistryPolicyOwner owner = new(root);
            owner.Set(basePath, "DnsOverHttpsMode", payload.WebGuardEnabled ? "off" : null);
            owner.Set(basePath, "BuiltInDnsClientEnabled", payload.WebGuardEnabled ? 0 : null, RegistryValueKind.DWord);
            owner.Set(basePath, "ForceGoogleSafeSearch", payload.WebGuardEnabled && payload.SafeSearchEnforced ? 1 : null, RegistryValueKind.DWord);
            owner.Set(basePath, "ForceYouTubeRestrict", payload.WebGuardEnabled && payload.SafeSearchEnforced ? 2 : null, RegistryValueKind.DWord);
            owner.SetList(basePath + @"\URLBlocklist", urlBlocklist);
            owner.Set(basePath + @"\ExtensionInstallForcelist", "1", null);
            return true;
        }
        catch { return false; }
    }

    private static bool ApplyToFirefox(WebGuardPayload payload, List<string> urlBlocklist)
    {
        try
        {
            using RegistryPolicyOwner owner = new(Registry.LocalMachine);
            const string path = FirefoxPolicyPath;
            owner.Set(path + @"\DNSOverHTTPS", "Enabled", payload.WebGuardEnabled ? 0 : null, RegistryValueKind.DWord);
            owner.Set(path + @"\DNSOverHTTPS", "Locked", payload.WebGuardEnabled ? 1 : null, RegistryValueKind.DWord);
            owner.SetList(path + @"\WebsiteFilter\Block", urlBlocklist);
            return true;
        }
        catch { return false; }
    }
}
