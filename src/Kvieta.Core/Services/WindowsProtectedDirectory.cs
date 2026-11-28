using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace Kvieta.Core.Services;

[SupportedOSPlatform("windows")]
public static class WindowsProtectedDirectory
{
    private static readonly SecurityIdentifier Administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null);
    private static readonly SecurityIdentifier SystemAccount = new(WellKnownSidType.LocalSystemSid, null);
    private const FileSystemRights WriteRights = FileSystemRights.WriteData | FileSystemRights.AppendData |
        FileSystemRights.WriteAttributes | FileSystemRights.WriteExtendedAttributes | FileSystemRights.Delete |
        FileSystemRights.DeleteSubdirectoriesAndFiles | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;

    public static void EnsureKvietaDataDirectory()
    {
        string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Kvieta");
        DirectoryInfo directory = new(path);
        if (directory.Exists && !directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            DirectorySecurity security = directory.GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access);
            if (HasPrivilegedOwner(security) && HasUntrustedWriteAccess(security) &&
                directory.EnumerateFileSystemInfos().All(entry => entry.Name is
                    "InstallerTemp" or "SetupLogs" or "UpdateLogs" or "guardian-install.log" or
                    "security-audit.jsonl" or "security-audit.jsonl.lock"))
            {
                Directory.Move(path, path + ".legacy-" + Guid.NewGuid().ToString("N"));
            }
        }
        Ensure(path);
    }

    public static void Ensure(string path, string? readerSid = null, bool inheritRead = false)
    {
        DirectoryInfo directory = new(path);
        if (!directory.Exists)
        {
            DirectorySecurity security = new();
            security.SetOwner(Administrators);
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            foreach (SecurityIdentifier sid in new[] { Administrators, SystemAccount })
            {
                security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None,
                    AccessControlType.Allow));
            }

            directory.Create(security);
        }

        DirectorySecurity existing = Verify(directory);
        if (readerSid is not null)
        {
            existing.SetAccessRule(new FileSystemAccessRule(new SecurityIdentifier(readerSid),
                FileSystemRights.ReadAndExecute,
                inheritRead ? InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit : InheritanceFlags.None,
                PropagationFlags.None, AccessControlType.Allow));
            directory.SetAccessControl(existing);
        }
    }

    public static void Verify(string path) => Verify(new DirectoryInfo(path));

    public static void VerifyFileIfPresent(string path)
    {
        FileAttributes attributes;
        try { attributes = File.GetAttributes(path); }
        catch (FileNotFoundException) { return; }
        catch (DirectoryNotFoundException) { return; }
        if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
            throw new IOException($"Unsafe protected file: {path}");

        VerifySecurity(new FileInfo(path).GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access), path);
    }

    public static void WriteUserReadable(string path, ReadOnlySpan<byte> content, string readerSid)
    {
        string temporaryPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (FileStream file = new(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                file.Write(content);

            FileSecurity security = new();
            security.SetOwner(Administrators);
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            foreach (SecurityIdentifier sid in new[] { Administrators, SystemAccount })
                security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl, AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(readerSid), FileSystemRights.Read, AccessControlType.Allow));
            new FileInfo(temporaryPath).SetAccessControl(security);
            File.Move(temporaryPath, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporaryPath);
        }
    }

    private static DirectorySecurity Verify(DirectoryInfo directory)
    {
        directory.Refresh();
        if (!directory.Exists || directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            throw new IOException($"Unsafe protected directory: {directory.FullName}");
        }

        DirectorySecurity security = directory.GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access);
        VerifySecurity(security, directory.FullName);
        return security;
    }

    private static void VerifySecurity(FileSystemSecurity security, string path)
    {
        if (!HasPrivilegedOwner(security) || HasUntrustedWriteAccess(security))
        {
            throw new UnauthorizedAccessException($"Unsafe permissions on protected path: {path}");
        }
    }

    private static bool HasPrivilegedOwner(FileSystemSecurity security) =>
        security.GetOwner(typeof(SecurityIdentifier)) is SecurityIdentifier owner && IsPrivileged(owner);

    private static bool HasUntrustedWriteAccess(FileSystemSecurity security) =>
        security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
            .OfType<FileSystemAccessRule>().Any(rule => rule.AccessControlType == AccessControlType.Allow &&
                (rule.FileSystemRights & WriteRights) != 0 && !IsPrivileged(rule.IdentityReference));

    private static bool IsPrivileged(IdentityReference sid) => sid.Equals(Administrators) || sid.Equals(SystemAccount);
}
