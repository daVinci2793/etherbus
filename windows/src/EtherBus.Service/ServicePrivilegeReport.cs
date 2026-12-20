using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Security;

namespace EtherBus.Service;

[SupportedOSPlatform("windows6.0")]
internal static class ServicePrivilegeReport
{
    private const uint SePrivilegeEnabled = 0x2;

    /// <summary>Lists the privileges present in this process token, marking the enabled ones with a trailing '+'.</summary>
    internal static unsafe bool TryRead(out IReadOnlyList<string> privileges, out int win32Error)
    {
        privileges = [];
        win32Error = 0;
        using var currentProcess = System.Diagnostics.Process.GetCurrentProcess();
        if (!PInvoke.OpenProcessToken(currentProcess.SafeHandle, TOKEN_ACCESS_MASK.TOKEN_QUERY, out var token))
        {
            win32Error = Marshal.GetLastPInvokeError();
            return false;
        }

        using (token)
        {
            byte[] buffer = new byte[4096];
            fixed (byte* raw = buffer)
            {
                if (!PInvoke.GetTokenInformation(token, TOKEN_INFORMATION_CLASS.TokenPrivileges, raw, (uint)buffer.Length, out _))
                {
                    win32Error = Marshal.GetLastPInvokeError();
                    return false;
                }
            }

            // TOKEN_PRIVILEGES: DWORD count, then count x { LUID (8 bytes), DWORD attributes }.
            uint count = BinaryPrimitives.ReadUInt32LittleEndian(buffer);
            var names = new List<string>((int)count);
            for (int index = 0; index < count; index++)
            {
                int offset = 4 + index * 12;
                var luid = new LUID
                {
                    LowPart = BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(offset)),
                    HighPart = BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(offset + 4))
                };
                uint attributes = BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(offset + 8));
                names.Add(LookupName(luid) + ((attributes & SePrivilegeEnabled) != 0 ? "+" : string.Empty));
            }

            names.Sort(StringComparer.Ordinal);
            privileges = names;
            return true;
        }
    }

    private static string LookupName(LUID luid)
    {
        Span<char> name = stackalloc char[128];
        uint length = (uint)name.Length;
        return PInvoke.LookupPrivilegeName(null, luid, name, ref length)
            ? new string(name[..(int)length])
            : $"luid:{luid.HighPart}:{luid.LowPart}";
    }
}
