using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace EtherBus.Service;

internal static partial class PrivateStateFile
{
    internal static void CreateDirectory(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(path);
            return;
        }

        const UnixFileMode mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        Directory.CreateDirectory(path, mode);
        if (new DirectoryInfo(path).LinkTarget is not null)
        {
            throw new IOException($"State directory must not be a symbolic link: '{path}'.");
        }

        File.SetUnixFileMode(path, mode);
    }

    internal static FileStream Open(string path, FileMode mode)
    {
        var options = new FileStreamOptions
        {
            Mode = mode,
            Access = FileAccess.ReadWrite,
            Share = FileShare.None
        };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        return new FileStream(path, options);
    }

    internal static void WriteAtomic(string path, ReadOnlySpan<byte> bytes, bool overwrite)
    {
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = Open(temporary, FileMode.CreateNew))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite);
            SyncParentDirectory(path);
        }
        finally
        {
            if (File.Exists(temporary))
            {
                File.Delete(temporary);
            }
        }
    }

    // The rename is only durable once the directory entry reaches disk (fsync(2) on the parent), which
    // keeps a power cut on an SD card from resurrecting a previous peers file after a revocation.
    private static void SyncParentDirectory(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        string? directory = Path.GetDirectoryName(Path.GetFullPath(path));
        if (string.IsNullOrEmpty(directory))
        {
            return;
        }

        try
        {
            using var handle = NativeOpen(directory, OpenReadOnlyCloexec);
            if (!handle.IsInvalid)
            {
                _ = NativeFsync(handle);
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            // Durability hint only; non-Linux hosts without these libc entry points keep the file-level flush.
        }
    }

    private const int OpenReadOnlyCloexec = 0x80000;

    [LibraryImport("libc", EntryPoint = "open", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static partial SafeFileHandle NativeOpen(string path, int flags);

    [LibraryImport("libc", EntryPoint = "fsync", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static partial int NativeFsync(SafeFileHandle handle);
}
