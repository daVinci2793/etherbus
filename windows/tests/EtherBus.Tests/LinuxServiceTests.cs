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
            var key = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();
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
    [Trait("Platform", "Linux")]
    public async Task UnixPeerCredentials_AreReadFromAConnectedKernelSocket()
    {
        if (!OperatingSystem.IsLinux()) return;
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
}
