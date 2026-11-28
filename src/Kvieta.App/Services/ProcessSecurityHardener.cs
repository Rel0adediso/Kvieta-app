using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Kvieta.App.Services;

public static class ProcessSecurityHardener
{
    private const int SDDL_REVISION_1 = 1;
    private const int DACL_SECURITY_INFORMATION = 0x00000004;

    // Deny:
    // PROCESS_TERMINATE (0x0001)
    // PROCESS_SUSPEND_RESUME (0x0800)
    // PROCESS_VM_WRITE (0x0020)
    // PROCESS_VM_OPERATION (0x0008)
    // WRITE_DAC (0x00040000)
    // WRITE_OWNER (0x00080000)
    // Deny mask = 0x000C0829
    //
    // SDDL:
    // D:P
    // (A;;GA;;;SY) -> Allow SYSTEM Generic All
    // (A;;GA;;;BA) -> Allow Builtin Administrators Generic All
    // (D;;0x000C0829;;;WD) -> Deny Terminate/Suspend/VM_Write/WriteDAC to Everyone
    // (A;;0x00121400;;;WD) -> Allow Query/Synchronize and READ_CONTROL to Everyone
    private const string HardenedProcessSddl = "D:P(A;;GA;;;SY)(A;;GA;;;BA)(D;;0x000C0829;;;WD)(A;;0x00121400;;;WD)";

    internal static nint CreateGuardianLaunchDescriptor(bool thread)
    {
        string queryRights = thread ? "0x00120800" : "0x00121400";
        string descriptor = $"O:SYG:SYD:P(A;;GA;;;SY)(A;;GA;;;BA)(A;;{queryRights};;;WD)";
        return ConvertStringSecurityDescriptorToSecurityDescriptor(descriptor, SDDL_REVISION_1, out nint result, out _)
            ? result
            : throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
    }

    internal static void FreeLaunchDescriptor(nint descriptor)
    {
        if (descriptor != 0) _ = LocalFree(descriptor);
    }

    internal static string? TryGetExecutablePath(int processId)
    {
        using SafeProcessHandle handle = OpenProcess(0x1000, false, processId);
        if (handle.IsInvalid) return null;
        StringBuilder path = new(32768);
        uint length = (uint)path.Capacity;
        return QueryFullProcessImageName(handle, 0, path, ref length) ? path.ToString() : null;
    }

    public static bool ProtectCurrentProcess()
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        try
        {
            IntPtr pSd = IntPtr.Zero;
            if (!ConvertStringSecurityDescriptorToSecurityDescriptor(
                HardenedProcessSddl,
                SDDL_REVISION_1,
                out pSd,
                out _))
            {
                return false;
            }

            try
            {
                IntPtr currentProcess = GetCurrentProcess();
                return SetKernelObjectSecurity(currentProcess, DACL_SECURITY_INFORMATION, pSd);
            }
            finally
            {
                if (pSd != IntPtr.Zero)
                {
                    LocalFree(pSd);
                }
            }
        }
        catch
        {
            return false;
        }
    }

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptor(
        string stringSecurityDescriptor,
        int stringSdRevision,
        out IntPtr securityDescriptor,
        out uint securityDescriptorSize);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetKernelObjectSecurity(
        IntPtr handle,
        int securityInformation,
        IntPtr securityDescriptor);

    [DllImport("kernel32.dll")]
    internal static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, bool inheritHandle, int processId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageName(SafeProcessHandle process, uint flags, StringBuilder path, ref uint length);
}
