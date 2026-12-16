using System.Buffers;
using System.ComponentModel;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using EtherBus.Core;

namespace EtherBus.Service;

[SupportedOSPlatform("linux")]
internal sealed partial class UnixIpcEndpoint
{
    internal const string SystemSocketPath = "/run/etherbus/control.sock";
    internal string SocketPath { get; }
    internal uint ServiceUid { get; } = GetEffectiveUid();
    internal uint? ControlGroup { get; }

    internal UnixIpcEndpoint()
    {
        SocketPath = ServiceUid == 0 ? SystemSocketPath : ResolveUserSocketPath();
        ControlGroup = ServiceUid == 0 ? FindControlGroup() : null;
    }

    private static string ResolveUserSocketPath()
    {
        string? runtime = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        string directory = !string.IsNullOrWhiteSpace(runtime) && Path.IsPathFullyQualified(runtime)
            ? runtime
            : LinuxStateStorage.ResolveDirectory(isRoot: false);
        return Path.Combine(directory, "etherbus-runtime", "control.sock");
    }

    internal FileStream AcquireOwnership()
    {
        string directory = Path.GetDirectoryName(SocketPath)!;
        PrivateStateFile.CreateDirectory(directory);
        if (ControlGroup is uint group)
        {
            if (Chown(directory, ServiceUid, group) != 0)
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError(), "Cannot assign the EtherBus IPC group.");
            }

            File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                UnixFileMode.GroupRead | UnixFileMode.GroupExecute);
        }
        return PrivateStateFile.Open(SocketPath + ".lock", FileMode.OpenOrCreate);
    }

    internal async Task RemoveStaleSocketAsync(CancellationToken ct)
    {
        if (!File.Exists(SocketPath))
        {
            return;
        }

        using var probe = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(1));
        try
        {
            await probe.ConnectAsync(new UnixDomainSocketEndPoint(SocketPath), deadline.Token).ConfigureAwait(false);
        }
        catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionRefused)
        {
            File.Delete(SocketPath);
            return;
        }
        throw new IOException("The EtherBus IPC socket is already serving another process.");
    }

    internal void SetSocketPermissions()
    {
        var mode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        if (ControlGroup is uint group)
        {
            if (Chown(SocketPath, ServiceUid, group) != 0)
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError(), "Cannot assign the EtherBus IPC socket group.");
            }

            mode |= UnixFileMode.GroupRead | UnixFileMode.GroupWrite;
        }
        File.SetUnixFileMode(SocketPath, mode);
    }

    internal Result<bool> Authorize(Socket socket) =>
        AuthorizeWithIdentity(socket).Map(_ => true);

    internal Result<IpcPeerIdentity> AuthorizeWithIdentity(Socket socket)
    {
        byte[]? groups = null;
        try
        {
            var (uid, gid) = GetPeerIdentity(socket);
            if (UnixPeerPolicy.IsAllowed(ServiceUid, uid, gid, ControlGroup, []))
            {
                return Result<IpcPeerIdentity>.Ok(new IpcPeerIdentity(IsAdmin: uid == 0, Uid: uid, Gid: gid));
            }

            if (ServiceUid != 0 || ControlGroup is null)
            {
                return Result<IpcPeerIdentity>.Fail("IPC_UNAUTHORIZED", "UID/group is not authorized.");
            }

            // Linux NGROUPS_MAX is 65536. SO_PEERGROUPS is a connect-time kernel snapshot.
            groups = ArrayPool<byte>.Shared.Rent(65536 * sizeof(uint));
            int length = socket.GetRawSocketOption(1, 59, groups.AsSpan(0, 65536 * sizeof(uint)));
            if (!UnixPeerPolicy.IsAllowed(ServiceUid, uid, gid, ControlGroup,
                    MemoryMarshal.Cast<byte, uint>(groups.AsSpan(0, length))))
            {
                return Result<IpcPeerIdentity>.Fail("IPC_UNAUTHORIZED", "UID/group is not authorized.");
            }

            return Result<IpcPeerIdentity>.Ok(new IpcPeerIdentity(IsAdmin: uid == 0, Uid: uid, Gid: gid));
        }
        catch (SocketException ex)
        {
            return Result<IpcPeerIdentity>.Fail("IPC_PEER_CREDENTIALS", ex.Message);
        }
        finally
        {
            if (groups is not null)
            {
                ArrayPool<byte>.Shared.Return(groups);
            }
        }
    }

    internal static (uint Uid, uint Gid) GetPeerIdentity(Socket socket)
    {
        Span<byte> credentials = stackalloc byte[12];
        if (socket.GetRawSocketOption(1, 17, credentials) != credentials.Length)
        {
            throw new SocketException((int)SocketError.AccessDenied);
        }

        return (BitConverter.ToUInt32(credentials[4..8]), BitConverter.ToUInt32(credentials[8..12]));
    }

    internal static Task<NetworkStream> ConnectClientAsync(CancellationToken ct)
    {
        uint uid = GetEffectiveUid();
        string[] paths = uid == 0 ? [SystemSocketPath] : [SystemSocketPath, ResolveUserSocketPath()];
        return ConnectClientAsync(paths, uid, ct);
    }

    internal static Task<NetworkStream> ConnectClientAsync(
        IEnumerable<string> candidatePaths,
        uint uid,
        CancellationToken ct) =>
        ConnectClientAsync(candidatePaths, uid, SystemSocketPath, null, null, ct);

    internal static async Task<NetworkStream> ConnectClientAsync(
        IEnumerable<string> candidatePaths,
        uint uid,
        string systemSocketPath,
        Func<string, CancellationToken, Task<Socket>>? connectSocket,
        Func<Socket, uint>? getPeerUid,
        CancellationToken ct)
    {
        foreach (string path in candidatePaths)
        {
            Socket? socket = null;
            try
            {
                if (connectSocket is not null)
                {
                    socket = await connectSocket(path, ct).ConfigureAwait(false);
                }
                else
                {
                    socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                    await socket.ConnectAsync(new UnixDomainSocketEndPoint(path), ct).ConfigureAwait(false);
                }

                uint expectedUid = string.Equals(path, systemSocketPath, StringComparison.Ordinal) ? 0 : uid;
                uint actualUid = getPeerUid is not null ? getPeerUid(socket) : GetPeerIdentity(socket).Uid;
                if (actualUid != expectedUid)
                {
                    throw new IOException("The IPC server has an unexpected owner.");
                }

                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (SocketException ex) when (
                uid != 0 &&
                string.Equals(path, systemSocketPath, StringComparison.Ordinal) &&
                ex.SocketErrorCode is SocketError.AddressNotAvailable or SocketError.ConnectionRefused or SocketError.AccessDenied)
            {
                socket?.Dispose();
            }
            catch
            {
                socket?.Dispose();
                throw;
            }
        }
        throw new IOException("No EtherBus IPC server is available.");
    }

    private static unsafe uint? FindControlGroup()
    {
        for (int size = 4096; size <= 1024 * 1024; size *= 2)
        {
            byte[] buffer = new byte[size];
            fixed (byte* pointer = buffer)
            {
                int error = GetGroupByName("etherbus", out var group, pointer, (nuint)size, out nint result);
                if (error == 0)
                {
                    return result == 0 ? null : group.Gid;
                }

                if (error != 34)
                {
                    throw new Win32Exception(error, "Cannot resolve the EtherBus IPC group.");
                }
            }
        }
        throw new IOException("The EtherBus IPC group record exceeds the supported size.");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeGroup
    {
        public nint Name;
        public nint Password;
        public uint Gid;
        public nint Members;
    }

    [LibraryImport("libc", EntryPoint = "geteuid")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    internal static partial uint GetEffectiveUid();

    [LibraryImport("libc", EntryPoint = "chown", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static partial int Chown(string path, uint owner, uint group);

    [LibraryImport("libc", EntryPoint = "getgrnam_r", StringMarshalling = StringMarshalling.Utf8)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static unsafe partial int GetGroupByName(string name, out NativeGroup group, byte* buffer, nuint size, out nint result);
}
