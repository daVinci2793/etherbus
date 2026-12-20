using System.Text.Json;
using EtherBus.Core;
using EtherBus.Service;
using EtherBus.Service.Gamepads;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace EtherBus.Tests;

public sealed class GamepadDriverInstallGateTests
{
    [Fact]
    public void DriverInstallIsGrantedToAdministratorPeersOnly()
    {
        Assert.True(GamepadMountOptions.ForPeer(new IpcPeerIdentity(IsAdmin: true, Uid: null, Gid: null)).AllowDriverInstall);
        Assert.False(GamepadMountOptions.ForPeer(new IpcPeerIdentity(IsAdmin: false, Uid: null, Gid: null)).AllowDriverInstall);
        Assert.False(GamepadMountOptions.ForPeer(null).AllowDriverInstall);
        Assert.False(new GamepadMountOptions().AllowDriverInstall);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConfigureGamepadSlots_PassesPeerPrivilegeToTheBackend(bool isAdmin)
    {
        string directory = Path.Combine(Path.GetTempPath(), $"etherbus-driver-gate-{Guid.NewGuid():N}");
        try
        {
            var store = new ServiceStateStore(NullLogger<ServiceStateStore>.Instance, Path.Combine(directory, "state.json"));
            await using var backend = new RecordingBackend();
            using var worker = new GamepadSlotWorker(NullLogger<GamepadSlotWorker>.Instance, store, backend);
            using var usbip = new UsbIpBackend(NullLogger<UsbIpBackend>.Instance);
            var server = new NamedPipeIpcServer(NullLogger<NamedPipeIpcServer>.Instance, usbip, store,
                new LanHostDiscovery(NullLogger<LanHostDiscovery>.Instance), new DriverHealthChecker(), worker);

            var request = new IpcRequest("slots", IpcCommands.ConfigureGamepadSlots,
                JsonSerializer.Serialize(new ConfigureGamepadSlotsPayload([new GamepadSlotConfig(1, "Player 1")]), IpcFraming.JsonOptions));
            var response = await server.DispatchAsync(request, new IpcPeerIdentity(isAdmin, null, null), CancellationToken.None);

            Assert.True(response.Ok);
            Assert.Equal(isAdmin, Assert.Single(backend.Options).AllowDriverInstall);
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Fact]
    public async Task StartupAndInternalReconfiguration_DoNotInstallDrivers()
    {
        string directory = Path.Combine(Path.GetTempPath(), $"etherbus-driver-gate-{Guid.NewGuid():N}");
        try
        {
            var store = new ServiceStateStore(NullLogger<ServiceStateStore>.Instance, Path.Combine(directory, "state.json"));
            await using var backend = new RecordingBackend();
            using var worker = new GamepadSlotWorker(NullLogger<GamepadSlotWorker>.Instance, store, backend);

            Assert.True((await worker.ConfigureSlotsAsync([new GamepadSlotConfig(1, "Player 1")], CancellationToken.None)).IsSuccess);

            Assert.False(Assert.Single(backend.Options).AllowDriverInstall);
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    private sealed class RecordingBackend : IVirtualGamepadBackend
    {
        public List<GamepadMountOptions> Options { get; } = [];
        public string BackendName => "Recording";
        public event Action<GamepadRumbleState>? RumbleReceived;
        public Result<string> ProbeAvailability() => Result<string>.Ok("ready");

        public Task<Result<int?>> MountSlotAsync(GamepadSlotConfig slot, CancellationToken ct) =>
            MountSlotAsync(slot, new GamepadMountOptions(), ct);

        public Task<Result<int?>> MountSlotAsync(GamepadSlotConfig slot, GamepadMountOptions options, CancellationToken ct)
        {
            Options.Add(options);
            return Task.FromResult(Result<int?>.Ok(slot.SlotIndex - 1));
        }

        public Task<Result<bool>> UnmountSlotAsync(int slotIndex, CancellationToken ct) => Task.FromResult(Result<bool>.Ok(true));
        public ValueTask PushStateAsync(int slotIndex, GamepadInputState state, CancellationToken ct) => ValueTask.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public void Raise(GamepadRumbleState state) => RumbleReceived?.Invoke(state);
    }
}
