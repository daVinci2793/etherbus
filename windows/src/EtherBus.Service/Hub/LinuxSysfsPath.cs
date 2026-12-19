using System.Runtime.InteropServices;

namespace EtherBus.Service.Hub;

/// <summary>
/// Canonicalizes Linux sysfs paths with intermediate symbolic links (such as
/// /sys/class/input/eventN/device where both eventN and device are symlinks) using
/// POSIX.1-2008 realpath(3). Fails closed (returns null) on Linux when resolution fails.
/// </summary>
internal static partial class LinuxSysfsPath
{
    [LibraryImport("libc", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial IntPtr realpath(string path, IntPtr resolvedPath);

    [LibraryImport("libc")]
    private static partial void free(IntPtr ptr);

    public static string? TryResolveRealPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        if (OperatingSystem.IsLinux())
        {
            IntPtr ptr = realpath(path, IntPtr.Zero);
            if (ptr == IntPtr.Zero)
            {
                return null;
            }

            try
            {
                string? resolved = Marshal.PtrToStringUTF8(ptr);
                return string.IsNullOrWhiteSpace(resolved) ? null : resolved;
            }
            finally
            {
                free(ptr);
            }
        }

        // Non-Linux fallback for unit tests running on Windows/macOS.
        try
        {
            var info = new DirectoryInfo(path);
            var target = info.ResolveLinkTarget(returnFinalTarget: true);
            if (target is not null)
            {
                return Path.GetFullPath(target.FullName);
            }

            return Directory.Exists(path) || File.Exists(path) ? Path.GetFullPath(path) : null;
        }
        catch
        {
            return null;
        }
    }
}
