using System.Net.Sockets;
using EtherBus.Core;
using EtherBus.Service;
using Xunit;

namespace EtherBus.Tests;

public class LinuxServiceTests
{
    [Fact]
    public void PeerPolicy_AllowsKernelGroupsButRestrictsPerUserServersToTheirOwner()
    {
        Assert.True(UnixPeerPolicy.IsAllowed(0, 0, 0, null, []));
        Assert.True(UnixPeerPolicy.IsAllowed(0, 1000, 2000, 2000, []));
        Assert.True(UnixPeerPolicy.IsAllowed(0, 1000, 1000, 2000, [1000, 2000]));
        Assert.False(UnixPeerPolicy.IsAllowed(0, 1000, 1000, 2000, [3000]));
        Assert.False(UnixPeerPolicy.IsAllowed(0, 1000, 1000, null, [2000]));
        Assert.True(UnixPeerPolicy.IsAllowed(1000, 1000, 3000, null, []));
        Assert.False(UnixPeerPolicy.IsAllowed(1000, 2000, 2000, 2000, [2000]));
    }

    [Fact]
    public void StateMigration_PreservesPairingAndDoesNotReplayOldStateAfterRestart()
    {
        string directory = Path.Combine(Path.GetTempPath(), "etherbus-migration-" + Guid.NewGuid().ToString("N"));
        string oldDirectory = Path.Combine(directory, "old");
        string newDirectory = Path.Combine(directory, "new");
        Directory.CreateDirectory(oldDirectory);
        try
        {
            byte[] key = [.. Enumerable.Range(1, 32).Select(i => (byte)i)];
            File.WriteAllText(Path.Combine(oldDirectory, "state.json"), "{\"favorites\":[]}");
            File.WriteAllBytes(Path.Combine(oldDirectory, "gamepad.key"), key);
            LinuxStateStorage.PrepareDirectory(oldDirectory, newDirectory);
            Assert.Equal(key, File.ReadAllBytes(Path.Combine(newDirectory, "gamepad.key")));
            Assert.True(File.Exists(Path.Combine(oldDirectory, "gamepad.key")));
            File.WriteAllText(Path.Combine(newDirectory, "state.json"), "{\"favorites\":[],\"config\":{}}");
            LinuxStateStorage.PrepareDirectory(oldDirectory, newDirectory);
            Assert.Contains("config", File.ReadAllText(Path.Combine(newDirectory, "state.json")));
            if (OperatingSystem.IsLinux())
            {
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite,
                    File.GetUnixFileMode(Path.Combine(newDirectory, "gamepad.key")));
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
                    File.GetUnixFileMode(newDirectory));
            }
            File.Delete(Path.Combine(newDirectory, "gamepad.key"));
            Assert.Throws<IOException>(() => LinuxStateStorage.PrepareDirectory(oldDirectory, newDirectory));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public void StateMigration_RejectsConflictsBeforeCopyingAnythingAndResumesIdenticalPartialCopy()
    {
        string directory = Path.Combine(Path.GetTempPath(), "etherbus-migration-" + Guid.NewGuid().ToString("N"));
        string oldDirectory = Path.Combine(directory, "old");
        string newDirectory = Path.Combine(directory, "new");
        Directory.CreateDirectory(oldDirectory);
        Directory.CreateDirectory(newDirectory);
        try
        {
            File.WriteAllText(Path.Combine(oldDirectory, "state.json"), "{\"favorites\":[]}");
            File.WriteAllBytes(Path.Combine(oldDirectory, "gamepad.key"), [1, 2, 3]);
            File.WriteAllBytes(Path.Combine(newDirectory, "gamepad.key"), [4, 5, 6]);
            Assert.Throws<IOException>(() => LinuxStateStorage.PrepareDirectory(oldDirectory, newDirectory));
            Assert.False(File.Exists(Path.Combine(newDirectory, "state.json")));
            Assert.Equal(new byte[] { 4, 5, 6 }, File.ReadAllBytes(Path.Combine(newDirectory, "gamepad.key")));
            File.WriteAllBytes(Path.Combine(newDirectory, "gamepad.key"), [1, 2, 3]);
            LinuxStateStorage.PrepareDirectory(oldDirectory, newDirectory);
            Assert.Equal("{\"favorites\":[]}", File.ReadAllText(Path.Combine(newDirectory, "state.json")));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public void StateMigration_DetectsLegacySourceDriftAfterDowngradeEdit()
    {
        string directory = Path.Combine(Path.GetTempPath(), "etherbus-migration-drift-" + Guid.NewGuid().ToString("N"));
        string oldDirectory = Path.Combine(directory, "old");
        string newDirectory = Path.Combine(directory, "new");
        Directory.CreateDirectory(oldDirectory);
        try
        {
            byte[] initialKey = [.. Enumerable.Range(1, 32).Select(i => (byte)i)];
            File.WriteAllText(Path.Combine(oldDirectory, "state.json"), "{\"favorites\":[]}");
            File.WriteAllBytes(Path.Combine(oldDirectory, "gamepad.key"), initialKey);

            LinuxStateStorage.PrepareDirectory(oldDirectory, newDirectory);

            // Normal post-migration update to the destination state stays valid.
            File.WriteAllText(Path.Combine(newDirectory, "state.json"), "{\"favorites\":[],\"config\":{}}");
            LinuxStateStorage.PrepareDirectory(oldDirectory, newDirectory);

            // Simulate a downgrade modifying the legacy state file.
            File.WriteAllText(Path.Combine(oldDirectory, "state.json"), "{\"favorites\":[\"downgraded\"]}");
            var stateDrift = Assert.Throws<IOException>(() => LinuxStateStorage.PrepareDirectory(oldDirectory, newDirectory));
            Assert.Contains("reconcile", stateDrift.Message, StringComparison.OrdinalIgnoreCase);

            // Once reconciled so both match, startup succeeds again.
            File.WriteAllText(Path.Combine(newDirectory, "state.json"), "{\"favorites\":[\"downgraded\"]}");
            LinuxStateStorage.PrepareDirectory(oldDirectory, newDirectory);

            // Simulate a downgrade replacing the legacy pairing key.
            byte[] downgradeKey = [.. Enumerable.Range(100, 32).Select(i => (byte)i)];
            File.WriteAllBytes(Path.Combine(oldDirectory, "gamepad.key"), downgradeKey);
            var keyDrift = Assert.Throws<IOException>(() => LinuxStateStorage.PrepareDirectory(oldDirectory, newDirectory));
            Assert.Contains("reconcile", keyDrift.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public void StateMigration_TightensWritableLegacyPermissionsAndAllowsReadOnlySource()
    {
        string directory = Path.Combine(Path.GetTempPath(), "etherbus-migration-perms-" + Guid.NewGuid().ToString("N"));
        string writableOld = Path.Combine(directory, "writable-old");
        string writableNew = Path.Combine(directory, "writable-new");
        string readOnlyOld = Path.Combine(directory, "readonly-old");
        string readOnlyNew = Path.Combine(directory, "readonly-new");
        string unauthorizedOld = Path.Combine(directory, "unauth-old");
        string unauthorizedNew = Path.Combine(directory, "unauth-new");
        string ioErrorOld = Path.Combine(directory, "ioerr-old");
        string ioErrorNew = Path.Combine(directory, "ioerr-new");
        Directory.CreateDirectory(writableOld);
        Directory.CreateDirectory(readOnlyOld);
        Directory.CreateDirectory(unauthorizedOld);
        Directory.CreateDirectory(ioErrorOld);
        try
        {
            const UnixFileMode expectedPrivateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            const UnixFileMode permissiveMode =
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;

            byte[] key = [.. Enumerable.Range(1, 32).Select(i => (byte)i)];
            string legacyState = Path.Combine(writableOld, "state.json");
            string legacyKey = Path.Combine(writableOld, "gamepad.key");
            File.WriteAllText(legacyState, "{\"favorites\":[]}");
            File.WriteAllBytes(legacyKey, key);

            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(legacyState, permissiveMode);
                File.SetUnixFileMode(legacyKey, permissiveMode);
                LinuxStateStorage.PrepareDirectory(writableOld, writableNew);
                Assert.Equal(expectedPrivateMode, File.GetUnixFileMode(legacyState));
                Assert.Equal(expectedPrivateMode, File.GetUnixFileMode(legacyKey));
                Assert.Equal(expectedPrivateMode, File.GetUnixFileMode(Path.Combine(writableNew, "state.json")));
                Assert.Equal(expectedPrivateMode, File.GetUnixFileMode(Path.Combine(writableNew, "gamepad.key")));
            }
            else
            {
                var tightened = new List<(string Path, UnixFileMode Mode)>();
                LinuxStateStorage.PrepareDirectory(writableOld, writableNew, (path, mode) => tightened.Add((path, mode)));
                Assert.Equal(2, tightened.Count);
                Assert.All(tightened, entry => Assert.Equal(expectedPrivateMode, entry.Mode));
            }

            File.WriteAllText(Path.Combine(readOnlyOld, "state.json"), "{\"favorites\":[]}");
            File.WriteAllBytes(Path.Combine(readOnlyOld, "gamepad.key"), key);
            LinuxStateStorage.PrepareDirectory(readOnlyOld, readOnlyNew,
                (_, _) => throw new IOException("Read-only file system", 30));
            Assert.Equal(key, File.ReadAllBytes(Path.Combine(readOnlyNew, "gamepad.key")));
            Assert.True(File.Exists(Path.Combine(readOnlyNew, "migration-v1.complete")));

            File.WriteAllText(Path.Combine(unauthorizedOld, "state.json"), "{\"favorites\":[]}");
            LinuxStateStorage.PrepareDirectory(unauthorizedOld, unauthorizedNew,
                (_, _) => throw new UnauthorizedAccessException("Operation not permitted"));
            Assert.Equal("{\"favorites\":[]}", File.ReadAllText(Path.Combine(unauthorizedNew, "state.json")));

            File.WriteAllText(Path.Combine(ioErrorOld, "state.json"), "{\"favorites\":[]}");
            Assert.Throws<IOException>(() => LinuxStateStorage.PrepareDirectory(ioErrorOld, ioErrorNew,
                (_, _) => throw new IOException("Input/output error", 5)));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public void StateMigration_AcceptsLegacyPlainFilenameMarker()
    {
        string directory = Path.Combine(Path.GetTempPath(), "etherbus-migration-legacy-marker-" + Guid.NewGuid().ToString("N"));
        string oldDirectory = Path.Combine(directory, "old");
        string newDirectory = Path.Combine(directory, "new");
        Directory.CreateDirectory(oldDirectory);
        Directory.CreateDirectory(newDirectory);
        try
        {
            File.WriteAllText(Path.Combine(oldDirectory, "state.json"), "{\"favorites\":[]}");
            File.WriteAllBytes(Path.Combine(oldDirectory, "gamepad.key"), [1, 2, 3]);
            File.WriteAllText(Path.Combine(newDirectory, "state.json"), "{\"favorites\":[],\"config\":{}}");
            File.WriteAllBytes(Path.Combine(newDirectory, "gamepad.key"), [1, 2, 3]);
            File.WriteAllText(Path.Combine(newDirectory, "migration-v1.complete"), "state.json\ngamepad.key");

            LinuxStateStorage.PrepareDirectory(oldDirectory, newDirectory);
            Assert.Contains("config", File.ReadAllText(Path.Combine(newDirectory, "state.json")));

            File.Delete(Path.Combine(newDirectory, "gamepad.key"));
            Assert.Throws<IOException>(() => LinuxStateStorage.PrepareDirectory(oldDirectory, newDirectory));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    [Trait("Platform", "Linux")]
    public async Task UnixPeerCredentials_AreReadFromAConnectedKernelSocket()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        string path = Path.Combine(Path.GetTempPath(), "etherbus-peer-" + Guid.NewGuid().ToString("N"));
        using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        using var client = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            listener.Bind(new UnixDomainSocketEndPoint(path));
            listener.Listen(1);
            await client.ConnectAsync(new UnixDomainSocketEndPoint(path));
            using var accepted = await listener.AcceptAsync();
            Assert.Equal(UnixIpcEndpoint.GetEffectiveUid(), UnixIpcEndpoint.GetPeerIdentity(accepted).Uid);
            var authorization = new UnixIpcEndpoint().Authorize(accepted);
            Assert.True(authorization.IsSuccess);
            Assert.True(authorization.Value);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    [Trait("Platform", "Linux")]
    public async Task ConnectClientAsync_FallsBackToUserSocketWhenSystemSocketIsMissingOrRefused()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        string directory = Path.Combine(Path.GetTempPath(), "etherbus-ipc-fallback-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        string missingSystemPath = Path.Combine(directory, "missing.sock");
        string staleSystemPath = Path.Combine(directory, "stale.sock");
        string userPath = Path.Combine(directory, "user.sock");
        using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            using (var stale = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified))
            {
                stale.Bind(new UnixDomainSocketEndPoint(staleSystemPath));
            }

            listener.Bind(new UnixDomainSocketEndPoint(userPath));
            listener.Listen(2);

            uint effectiveUid = UnixIpcEndpoint.GetEffectiveUid();
            uint nonRootUid = effectiveUid == 0 ? 1000u : effectiveUid;
            Func<Socket, uint>? peerUidOverride = effectiveUid == 0 ? _ => nonRootUid : null;

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            Task<Socket> acceptMissingTask = listener.AcceptAsync(cts.Token).AsTask();
            await using (var stream = await UnixIpcEndpoint.ConnectClientAsync(
                [missingSystemPath, userPath], nonRootUid, missingSystemPath, null, peerUidOverride, cts.Token))
            {
                using var accepted = await acceptMissingTask;
                Assert.True(stream.CanRead && stream.CanWrite);
            }

            Task<Socket> acceptStaleTask = listener.AcceptAsync(cts.Token).AsTask();
            await using (var stream = await UnixIpcEndpoint.ConnectClientAsync(
                [staleSystemPath, userPath], nonRootUid, staleSystemPath, null, peerUidOverride, cts.Token))
            {
                using var accepted = await acceptStaleTask;
                Assert.True(stream.CanRead && stream.CanWrite);
            }

            // Root must never fall back to a per-user socket when the system socket is missing.
            await Assert.ThrowsAsync<SocketException>(async () =>
            {
                if (OperatingSystem.IsLinux())
                {
                    await UnixIpcEndpoint.ConnectClientAsync([missingSystemPath, userPath], 0, missingSystemPath, null, peerUidOverride, cts.Token);
                }
            });
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    [Trait("Platform", "Linux")]
    public async Task ConnectClientAsync_FallsBackToUserSocketWhenSystemSocketIsInaccessible()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        string systemPath = UnixIpcEndpoint.SystemSocketPath;
        string directory = Path.Combine(Path.GetTempPath(), "etherbus-ipc-access-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        string userPath = Path.Combine(directory, "user.sock");
        using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            listener.Bind(new UnixDomainSocketEndPoint(userPath));
            listener.Listen(1);

            uint effectiveUid = UnixIpcEndpoint.GetEffectiveUid();
            uint nonRootUid = effectiveUid == 0 ? 1000u : effectiveUid;
            Func<Socket, uint>? peerUidOverride = effectiveUid == 0 ? _ => nonRootUid : null;

            async Task<Socket> ConnectWithDeniedSystem(string path, CancellationToken ct)
            {
                if (path == systemPath)
                {
                    throw new SocketException((int)SocketError.AccessDenied);
                }

                var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                try
                {
                    await socket.ConnectAsync(new UnixDomainSocketEndPoint(path), ct).ConfigureAwait(false);
                    return socket;
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            }

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            Task<Socket> acceptTask = listener.AcceptAsync(cts.Token).AsTask();
            await using (var stream = await UnixIpcEndpoint.ConnectClientAsync(
                [systemPath, userPath],
                nonRootUid,
                systemPath,
                ConnectWithDeniedSystem,
                peerUidOverride,
                cts.Token))
            {
                using var accepted = await acceptTask;
                Assert.True(stream.CanRead && stream.CanWrite);
            }

            // Root must fail closed if the system socket denies access.
            await Assert.ThrowsAsync<SocketException>(async () =>
            {
                if (OperatingSystem.IsLinux())
                {
                    await UnixIpcEndpoint.ConnectClientAsync(
                        [systemPath, userPath],
                        0,
                        systemPath,
                        ConnectWithDeniedSystem,
                        peerUidOverride,
                        cts.Token);
                }
            });
        }
        finally { Directory.Delete(directory, recursive: true); }
    }
}
