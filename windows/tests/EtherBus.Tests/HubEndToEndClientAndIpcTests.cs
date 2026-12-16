using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using EtherBus.Core;
using EtherBus.Service;
using EtherBus.Service.Hub;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace EtherBus.Tests;

public sealed class HubEndToEndClientAndIpcTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"etherbus-hub-test-{Guid.NewGuid():N}");

    public HubEndToEndClientAndIpcTests() => Directory.CreateDirectory(_tempDir);

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public async Task ControlPlaneServer_WorksEndToEndWithRemoteControlClientAndUsbIpBackendAndEnforcesLockout()
    {
        var hubStateDir = Path.Combine(_tempDir, "hub-state");
        var clientStateDir = Path.Combine(_tempDir, "client-state");
        Directory.CreateDirectory(clientStateDir);

        using var hubIdentity = new HubIdentityStore(hubStateDir);
        var hubConfig = new HubConfiguration(
            SchemaVersion: 1,
            Role: NodeRole.Host,
            BindAddresses: ["127.0.0.1"]);

        var fakeDevices = new[]
        {
            new HubExportedDeviceSummary("1-1.3", "0403", "6001", "Boiler-RS485", "Available", null, nameof(HubPolicyOutcome.Allowed), "port-3"),
            new HubExportedDeviceSummary("1-1.4", "0781", "5583", "Blocked-Disk", "Unbound", null, nameof(HubPolicyOutcome.DeniedMassStorage), null)
        };

        var server = new HubControlPlaneServer(
            NullLogger<HubControlPlaneServer>.Instance,
            hubIdentity,
            hubConfig,
            () => fakeDevices,
            port: 0);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var serverTask = server.RunAsync(cts.Token);
        await WaitUntilAsync(() => server.BoundPort > 0, cts.Token);

        var clientStateStore = new ServiceStateStore(NullLogger<ServiceStateStore>.Instance, Path.Combine(clientStateDir, "state.json"));
        var clientCreds = new ControlCredentialStore(clientStateStore);
        var controlClient = new RemoteControlClient(clientCreds) { Port = server.BoundPort };

        // 1. Inspect certificate fingerprint
        var inspected = await controlClient.InspectAsync("127.0.0.1", cts.Token);
        Assert.True(inspected.IsSuccess);
        Assert.Equal(hubIdentity.GetServerFingerprint(), inspected.Value!.Fingerprint);

        // 2. Verify 5-attempt lockout on bad 6-digit pairing codes
        var lockoutCode = server.CreatePairingCode(60).Value;
        for (int i = 0; i < 5; i++)
        {
            var badPair = await controlClient.PairAsync(new PairHostPayload("127.0.0.1", inspected.Value.Fingerprint, "999999"), cts.Token);
            Assert.False(badPair.IsSuccess);
        }
        // Even the real code must fail now that 5 failed attempts locked it out
        var afterLockout = await controlClient.PairAsync(new PairHostPayload("127.0.0.1", inspected.Value.Fingerprint, lockoutCode.SixDigitCode), cts.Token);
        Assert.False(afterLockout.IsSuccess);

        // 3. Generate fresh code and pair via real RemoteControlClient
        var freshCode = server.CreatePairingCode(60).Value;
        var paired = await controlClient.PairAsync(new PairHostPayload("127.0.0.1", freshCode.ServerFingerprint, freshCode.SixDigitCode), cts.Token);
        Assert.True(paired.IsSuccess);

        // 4. Query via real UsbIpBackend.QueryHostAsync -> uses authenticated TCP 3246 LIST and sees ONLY Allowed device!
        using var backend = new UsbIpBackend(NullLogger<UsbIpBackend>.Instance, controlClient);
        var hostQuery = await backend.QueryHostAsync(
            "127.0.0.1",
            cts.Token,
            controlPort: 1, // unreachable TCP 3241 proves TLS 3246 LIST succeeded without falling back
            usbIpPort: 1,
            controlTimeout: TimeSpan.FromSeconds(3),
            usbIpTimeout: TimeSpan.FromSeconds(1));
        Assert.True(hostQuery.IsSuccess);
        var dev = Assert.Single(hostQuery.Value!.Devices);
        Assert.Equal("1-1.3", dev.BusId);
        Assert.Equal("0403", dev.VendorId);
        Assert.Equal("6001", dev.ProductId);
        Assert.Equal("Boiler-RS485", dev.Description);

        // 5. Unpair cleanly revokes peer on hub
        var forgotten = await controlClient.ForgetAsync(new ForgetHostPayload("127.0.0.1"), cts.Token);
        Assert.True(forgotten.IsSuccess);
        Assert.Empty(hubIdentity.ListClients());

        cts.Cancel();
        await Task.WhenAny(serverTask, Task.Delay(1000));
    }

    [Fact]
    public async Task NamedPipeIpcServer_EnforcesRootOnlyAdminCommandsAndRejectsMissingCredentialsConcurrently()
    {
        var stateDir = Path.Combine(_tempDir, "ipc-state");
        Directory.CreateDirectory(stateDir);
        var stateStore = new ServiceStateStore(NullLogger<ServiceStateStore>.Instance, Path.Combine(stateDir, "state.json"));
        using var hubIdentity = new HubIdentityStore(stateDir);
        var fakeExporter = new FakeHostExporter();
        var configLoader = new HubConfigurationLoader(NullLogger<HubConfigurationLoader>.Instance, Path.Combine(_tempDir, "missing-hub.json"));
        var hubWorker = new HubHostWorker(
            NullLogger<HubHostWorker>.Instance,
            NullLoggerFactory.Instance,
            configLoader,
            fakeExporter,
            hubIdentity);

        using var backend = new UsbIpBackend(NullLogger<UsbIpBackend>.Instance);
        var creds = new ControlCredentialStore(stateStore);
        using var gamepadWorker = new EtherBus.Service.Gamepads.GamepadSlotWorker(
            NullLogger<EtherBus.Service.Gamepads.GamepadSlotWorker>.Instance,
            stateStore,
            new NullVirtualGamepadBackend(),
            new RemoteControlClient(creds));

        var ipc = new NamedPipeIpcServer(
            NullLogger<NamedPipeIpcServer>.Instance,
            backend,
            stateStore,
            new LanHostDiscovery(NullLogger<LanHostDiscovery>.Instance),
            new DriverHealthChecker(),
            gamepadWorker,
            hubWorker: hubWorker);

        var rootPeer = new IpcPeerIdentity(IsAdmin: true, Uid: 0, Gid: 0);
        var groupPeer = new IpcPeerIdentity(IsAdmin: false, Uid: 1000, Gid: 998);

        // Concurrent non-root, missing-credential, and root calls across all admin commands
        var tasks = new List<Task>();
        foreach (var adminCmd in IpcPeerIdentity.AdminOnlyCommands)
        {
            tasks.Add(Task.Run(async () =>
            {
                var noCreds = await ipc.DispatchAsync(new IpcRequest("r1", adminCmd), peerIdentity: null, CancellationToken.None);
                Assert.False(noCreds.Ok);
                Assert.Equal("IPC_CREDENTIALS_UNAVAILABLE", noCreds.ErrorCode);

                var nonRoot = await ipc.DispatchAsync(new IpcRequest("r2", adminCmd), groupPeer, CancellationToken.None);
                Assert.False(nonRoot.Ok);
                Assert.Equal("IPC_ADMIN_REQUIRED", nonRoot.ErrorCode);

                // Root passes authorization gate (reaches handler, e.g., HUB_NOT_ACTIVE / BAD_PAYLOAD rather than IPC_ADMIN_REQUIRED)
                var asRoot = await ipc.DispatchAsync(new IpcRequest("r3", adminCmd), rootPeer, CancellationToken.None);
                Assert.NotEqual("IPC_ADMIN_REQUIRED", asRoot.ErrorCode);
                Assert.NotEqual("IPC_CREDENTIALS_UNAVAILABLE", asRoot.ErrorCode);
            }));
        }

        // Read-only commands succeed for non-root etherbus group member
        var status = await ipc.DispatchAsync(new IpcRequest("s1", IpcCommands.GetHubStatus), groupPeer, CancellationToken.None);
        Assert.True(status.Ok);
        var devices = await ipc.DispatchAsync(new IpcRequest("d1", IpcCommands.ListHubDevices), groupPeer, CancellationToken.None);
        Assert.True(devices.Ok);

        await Task.WhenAll(tasks);
    }

    [Fact]
    public async Task LinuxUsbIpHostListener_ServesDevListAndImportWireProtocolV0111()
    {
        var descriptor = new UsbIpDeviceWireDescriptor(
            SysfsPath: "/sys/devices/pci0000:00/0000:00:14.0/usb1/1-1.3",
            BusId: "1-1.3",
            BusNum: 1,
            DevNum: 4,
            Speed: 2,
            VendorId: 0x0403,
            ProductId: 0x6001,
            BcdDevice: 0x0600,
            DeviceClass: 0x00,
            DeviceSubClass: 0x00,
            DeviceProtocol: 0x00,
            ConfigurationValue: 1,
            NumConfigurations: 1,
            NumInterfaces: 1,
            Interfaces: [(0xFF, 0xFF, 0xFF)]);

        var devListBytes = LinuxUsbIpHostListener.BuildDevListReply([descriptor]);
        Assert.Equal(12 + LinuxUsbIpHostListener.WireDescriptorBytes + 4, devListBytes.Length);
        Assert.Equal(LinuxUsbIpHostListener.ProtocolVersion, BinaryPrimitives.ReadUInt16BigEndian(devListBytes.AsSpan(0, 2)));
        Assert.Equal(LinuxUsbIpHostListener.OpRepDevList, BinaryPrimitives.ReadUInt16BigEndian(devListBytes.AsSpan(2, 2)));
        Assert.Equal(1u, BinaryPrimitives.ReadUInt32BigEndian(devListBytes.AsSpan(8, 4)));

        var importBytes = LinuxUsbIpHostListener.BuildImportReplySuccess(descriptor);
        Assert.Equal(8 + LinuxUsbIpHostListener.WireDescriptorBytes, importBytes.Length);
        Assert.Equal(LinuxUsbIpHostListener.OpRepImport, BinaryPrimitives.ReadUInt16BigEndian(importBytes.AsSpan(2, 2)));
        Assert.Equal(0u, BinaryPrimitives.ReadUInt32BigEndian(importBytes.AsSpan(4, 4)));
        Assert.Equal("1-1.3", Encoding.ASCII.GetString(importBytes, 8 + 256, 5));

        await Task.CompletedTask;
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, CancellationToken ct)
    {
        while (!predicate())
            await Task.Delay(25, ct).ConfigureAwait(false);
    }

    private sealed class FakeHostExporter : IUsbHostExporter
    {
        public bool IsHostDriverAvailable(out string diagnosticMessage) { diagnosticMessage = "fake"; return true; }
        public IReadOnlyList<PhysicalUsbDevice> EnumeratePhysicalDevices() => Array.Empty<PhysicalUsbDevice>();
        public IReadOnlyList<string> ReadKernelMatchBusIds() => Array.Empty<string>();
        public Result<LinuxUsbIpKernelStatus> ReadKernelDeviceStatus(string busId) => Result<LinuxUsbIpKernelStatus>.Ok(LinuxUsbIpKernelStatus.Available);
        public Result<UsbIpDeviceWireDescriptor> ReadWireDescriptor(string busId) => Result<UsbIpDeviceWireDescriptor>.Fail("NONE", "none");
        public Result<bool> BindDevice(string busId) => Result<bool>.Ok(true);
        public Result<bool> UnbindDevice(string busId) => Result<bool>.Ok(true);
        public Result<bool> RemoveMatchBusId(string busId) => Result<bool>.Ok(true);
        public Result<bool> HandoffSocketToKernel(string busId, Socket acceptedSocket) => Result<bool>.Ok(true);
        public Result<bool> RequestKernelDisconnect(string busId) => Result<bool>.Ok(true);
    }
}
