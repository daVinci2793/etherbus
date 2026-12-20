using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Security;
using Windows.Win32.Security.Authorization;
using Windows.Win32.Storage.FileSystem;

namespace EtherBus.Service;

/// <summary>
/// Applies a protected owner and DACL to a directory through a handle opened without following reparse points,
/// so a junction or symbolic link planted at the path can never redirect the ACL change.
/// </summary>
[SupportedOSPlatform("windows6.0")]
internal static partial class ProtectedDirectory
{
    private const uint ReadControl = 0x00020000;
    private const uint WriteDac = 0x00040000;
    private const uint WriteOwner = 0x00080000;
    private const uint ReadAttributes = 0x00000080;
    private const uint SePrivilegeEnabled = 0x2;

    [StructLayout(LayoutKind.Sequential)]
    private struct SinglePrivilege
    {
        public uint Count;
        public uint LuidLow;
        public int LuidHigh;
        public uint Attributes;
    }

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AdjustTokenPrivileges(
        nint token, [MarshalAs(UnmanagedType.Bool)] bool disableAll, ref SinglePrivilege state, uint bufferLength, nint previous, nint returnLength);

    // An elevated Administrator token carries SeRestorePrivilege disabled; assigning SYSTEM as owner needs it enabled.
    // LocalSystem already has it enabled, so this is a no-op for the service itself.
    private static void EnableRestorePrivilege()
    {
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        if (!PInvoke.OpenProcessToken(process.SafeHandle, TOKEN_ACCESS_MASK.TOKEN_ADJUST_PRIVILEGES | TOKEN_ACCESS_MASK.TOKEN_QUERY, out var token))
        {
            return;
        }

        using (token)
        {
            if (!PInvoke.LookupPrivilegeValue(null, "SeRestorePrivilege", out LUID luid))
            {
                return;
            }

            var state = new SinglePrivilege { Count = 1, LuidLow = luid.LowPart, LuidHigh = luid.HighPart, Attributes = SePrivilegeEnabled };
            AdjustTokenPrivileges(token.DangerousGetHandle(), false, ref state, (uint)Marshal.SizeOf<SinglePrivilege>(), 0, 0);
        }
    }

    internal static void Secure(string directoryPath, string sddl)
    {
        string fullPath = Path.GetFullPath(directoryPath);
        if (File.Exists(fullPath))
        {
            throw new IOException($"Machine state path must be a directory: '{fullPath}'.");
        }

        if (!Directory.Exists(fullPath))
        {
            Directory.CreateDirectory(fullPath);
        }

        // The handle refers to the object found at the path at open time. Verifying that object and then
        // applying the ACL to the same handle leaves no window for a substitution.
        using SafeFileHandle handle = PInvoke.CreateFile(
            fullPath,
            ReadControl | WriteDac | WriteOwner | ReadAttributes,
            FILE_SHARE_MODE.FILE_SHARE_READ | FILE_SHARE_MODE.FILE_SHARE_WRITE | FILE_SHARE_MODE.FILE_SHARE_DELETE,
            null,
            FILE_CREATION_DISPOSITION.OPEN_EXISTING,
            FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_OPEN_REPARSE_POINT,
            null);
        if (handle.IsInvalid)
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }

        if (!PInvoke.GetFileInformationByHandle(handle, out BY_HANDLE_FILE_INFORMATION info))
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }

        var attributes = (FileAttributes)info.dwFileAttributes;
        if ((attributes & FileAttributes.ReparsePoint) != 0)
        {
            throw new IOException($"Machine state directory must not be a reparse point: '{fullPath}'.");
        }

        if ((attributes & FileAttributes.Directory) == 0)
        {
            throw new IOException($"Machine state path must be a directory: '{fullPath}'.");
        }

        EnableRestorePrivilege();
        ApplySddl(handle, sddl);
    }

    private static unsafe void ApplySddl(SafeFileHandle handle, string sddl)
    {
        PSECURITY_DESCRIPTOR descriptor = default;
        try
        {
            if (!PInvoke.ConvertStringSecurityDescriptorToSecurityDescriptor(sddl, 1, out descriptor, out _))
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            }

            if (!PInvoke.GetSecurityDescriptorOwner(descriptor, out PSID owner, out _))
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            }

            if (!PInvoke.GetSecurityDescriptorDacl(descriptor, out BOOL daclPresent, out ACL* dacl, out _) || !daclPresent)
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            }

            var result = PInvoke.SetSecurityInfo(
                new HANDLE(handle.DangerousGetHandle()),
                SE_OBJECT_TYPE.SE_FILE_OBJECT,
                OBJECT_SECURITY_INFORMATION.OWNER_SECURITY_INFORMATION |
                OBJECT_SECURITY_INFORMATION.DACL_SECURITY_INFORMATION |
                OBJECT_SECURITY_INFORMATION.PROTECTED_DACL_SECURITY_INFORMATION,
                owner,
                default,
                dacl,
                null);
            if (result != WIN32_ERROR.ERROR_SUCCESS)
            {
                throw new Win32Exception((int)result);
            }
        }
        finally
        {
            if (!descriptor.IsNull)
            {
                PInvoke.LocalFree(new HLOCAL(descriptor.Value));
            }
        }
    }
}
