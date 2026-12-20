using System.Buffers.Binary;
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
        string hubStateDir = Path.Combine(_tempDir, "hub-state");
        string clientStateDir = Path.Combine(_tempDir, "client-state");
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
        var (SixDigitCode, ServerFingerprint, TtlSeconds) = server.CreatePairingCode(60).Value;
        for (int i = 0; i < 5; i++)
        {
            var badPair = await controlClient.PairAsync(new PairHostPayload("127.0.0.1", inspected.Value.Fingerprint, "999999"), cts.Token);
            Assert.False(badPair.IsSuccess);
        }
        // Even the real code must fail now that 5 failed attempts locked it out
        var afterLockout = await controlClient.PairAsync(new PairHostPayload("127.0.0.1", inspected.Value.Fingerprint, SixDigitCode), cts.Token);
        Assert.False(afterLockout.IsSuccess);

        // 3. Generate fresh code and pair via real RemoteControlClient
        var freshCode = server.CreatePairingCode(60).Value;
        var paired = await controlClient.PairAsync(new PairHostPayload("127.0.0.1", freshCode.ServerFingerprint, freshCode.SixDigitCode), cts.Token);
        Assert.True(paired.IsSuccess);

        // 4. Query via real UsbIpBackend.QueryHostAsync -> uses authenticated TCP 3246 LIST and sees ONLY Allowed device!
        using var backend = new UsbIpBackend(NullLogger<UsbIpBackend>.Instance, controlClient);
        var hostQuery = await backend.QueryHostAsync(
            "127.0.0.1",
            controlPort: 1, // unreachable TCP 3241 proves TLS 3246 LIST succeeded without falling back
            usbIpPort: 1,
            controlTimeout: TimeSpan.FromSeconds(3),
            usbIpTimeout: TimeSpan.FromSeconds(1),
            ct: cts.Token);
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
        string stateDir = Path.Combine(_tempDir, "ipc-state");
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
        using var gamepadWorker = new Service.Gamepads.GamepadSlotWorker(
            NullLogger<Service.Gamepads.GamepadSlotWorker>.Instance,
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
        foreach (string adminCmd in IpcPeerIdentity.AdminOnlyCommands)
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

        byte[] devListBytes = LinuxUsbIpHostListener.BuildDevListReply([descriptor]);
        Assert.Equal(12 + LinuxUsbIpHostListener.WireDescriptorBytes + 4, devListBytes.Length);
        Assert.Equal(LinuxUsbIpHostListener.ProtocolVersion, BinaryPrimitives.ReadUInt16BigEndian(devListBytes.AsSpan(0, 2)));
        Assert.Equal(LinuxUsbIpHostListener.OpRepDevList, BinaryPrimitives.ReadUInt16BigEndian(devListBytes.AsSpan(2, 2)));
        Assert.Equal(1u, BinaryPrimitives.ReadUInt32BigEndian(devListBytes.AsSpan(8, 4)));

        byte[] importBytes = LinuxUsbIpHostListener.BuildImportReplySuccess(descriptor);
        Assert.Equal(8 + LinuxUsbIpHostListener.WireDescriptorBytes, importBytes.Length);
        Assert.Equal(LinuxUsbIpHostListener.OpRepImport, BinaryPrimitives.ReadUInt16BigEndian(importBytes.AsSpan(2, 2)));
        Assert.Equal(0u, BinaryPrimitives.ReadUInt32BigEndian(importBytes.AsSpan(4, 4)));
        Assert.Equal("1-1.3", Encoding.ASCII.GetString(importBytes, 8 + 256, 5));

        await Task.CompletedTask;
    }

    [Fact]
    public async Task LinuxUsbIpHostListener_DoesNotAppendErrorReply_WhenHandoffFailsAfterReplySent()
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

        var cfg = new HubConfiguration(SchemaVersion: 1, Role: NodeRole.Host, BindAddresses: ["127.0.0.1"]);
        var listener = new LinuxUsbIpHostListener(
            NullLogger<LinuxUsbIpHostListener>.Instance,
            cfg,
            () => [descriptor],
            async (_, _, sock, ct) =>
            {
                await LinuxUsbIpHostListener.SendAllAsync(sock, LinuxUsbIpHostListener.BuildImportReplySuccess(descriptor), ct);
                return new UsbIpImportOutcome(
                    Result<UsbIpDeviceWireDescriptor>.Fail("USBIP_HANDOFF_FAILED", "simulated kernel failure"),
                    ReplyAlreadySent: true);
            },
            port: 0);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var runTask = listener.RunAsync(cts.Token);
        await WaitUntilAsync(() => listener.BoundPort > 0, cts.Token);

        using var client = new TcpClient();
        await client.ConnectAsync("127.0.0.1", listener.BoundPort, cts.Token);
        await using var stream = client.GetStream();

        byte[] req = new byte[40];
        BinaryPrimitives.WriteUInt16BigEndian(req.AsSpan(0, 2), LinuxUsbIpHostListener.ProtocolVersion);
        BinaryPrimitives.WriteUInt16BigEndian(req.AsSpan(2, 2), LinuxUsbIpHostListener.OpReqImport);
        Encoding.ASCII.GetBytes("1-1.3").CopyTo(req, 8);
        await stream.WriteAsync(req, cts.Token);
        await stream.FlushAsync(cts.Token);

        using var ms = new MemoryStream();
        await stream.CopyToAsync(ms, cts.Token);
        // Must receive ONLY the 320-byte OP_REP_IMPORT reply, never an appended 8-byte error trailer.
        Assert.Equal(8 + LinuxUsbIpHostListener.WireDescriptorBytes, ms.Length);

        cts.Cancel();
        await Task.WhenAny(runTask, Task.Delay(1000));
    }

    [Fact]
    public async Task LinuxUsbIpHostListener_EnforcesConcurrentClientCap()
    {
        var cfg = new HubConfiguration(SchemaVersion: 1, Role: NodeRole.Host, BindAddresses: ["127.0.0.1"]);
        var listener = new LinuxUsbIpHostListener(
            NullLogger<LinuxUsbIpHostListener>.Instance,
            cfg,
            () => [],
            (_, _, _, _) => Task.FromResult(new UsbIpImportOutcome(Result<UsbIpDeviceWireDescriptor>.Fail("NONE", "none"))),
            port: 0,
            maxConcurrentClients: 1);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var runTask = listener.RunAsync(cts.Token);
        await WaitUntilAsync(() => listener.BoundPort > 0, cts.Token);

        // Hold the sole permit open by connecting and not sending the 8-byte header yet.
        using var holder = new TcpClient();
        await holder.ConnectAsync("127.0.0.1", listener.BoundPort, cts.Token);
        await Task.Delay(100, cts.Token);

        // Second concurrent connection must be closed immediately by the cap gate.
        using var rejected = new TcpClient();
        await rejected.ConnectAsync("127.0.0.1", listener.BoundPort, cts.Token);
        byte[] buf = new byte[8];
        int read = await rejected.GetStream().ReadAsync(buf, cts.Token);
        Assert.Equal(0, read);

        cts.Cancel();
        await Task.WhenAny(runTask, Task.Delay(1000));
    }

    [Fact]
    public async Task LinuxUsbIpHostListener_DropsSourcesOutsideAllowedClientCidrs()
    {
        var cfg = new HubConfiguration(
            SchemaVersion: 1,
            Role: NodeRole.Host,
            BindAddresses: ["127.0.0.1"],
            AllowedClientCidrs: ["192.0.2.0/24"]);
        int devListCalls = 0;
        var listener = new LinuxUsbIpHostListener(
            NullLogger<LinuxUsbIpHostListener>.Instance,
            cfg,
            () =>
            {
                Interlocked.Increment(ref devListCalls);
                return [];
            },
            (_, _, _, _) => Task.FromResult(new UsbIpImportOutcome(Result<UsbIpDeviceWireDescriptor>.Fail("NONE", "none"))),
            port: 0);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var runTask = listener.RunAsync(cts.Token);
        await WaitUntilAsync(() => listener.BoundPort > 0, cts.Token);

        using var rejected = new TcpClient();
        await rejected.ConnectAsync("127.0.0.1", listener.BoundPort, cts.Token);
        byte[] devListRequest = [0x01, 0x11, 0x80, 0x05, 0, 0, 0, 0];
        await rejected.GetStream().WriteAsync(devListRequest, cts.Token);
        byte[] buf = new byte[8];
        int read;
        try
        {
            read = await rejected.GetStream().ReadAsync(buf, cts.Token);
        }
        catch (IOException)
        {
            read = 0; // an immediate close with unread request bytes surfaces as a reset
        }

        Assert.Equal(0, read);
        Assert.Equal(0, Volatile.Read(ref devListCalls));

        cts.Cancel();
        await Task.WhenAny(runTask, Task.Delay(1000));
    }

    [Fact]
    public async Task HubControlPlaneServer_EnforcesConcurrentClientCap()
    {
        string hubStateDir = Path.Combine(_tempDir, "cap-hub-state");
        using var hubIdentity = new HubIdentityStore(hubStateDir);
        var hubConfig = new HubConfiguration(SchemaVersion: 1, Role: NodeRole.Host, BindAddresses: ["127.0.0.1"]);
        var server = new HubControlPlaneServer(
            NullLogger<HubControlPlaneServer>.Instance,
            hubIdentity,
            hubConfig,
            () => [],
            port: 0,
            maxConcurrentClients: 1);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var serverTask = server.RunAsync(cts.Token);
        await WaitUntilAsync(() => server.BoundPort > 0, cts.Token);

        // Hold the single permit open before TLS handshake completes.
        using var holder = new TcpClient();
        await holder.ConnectAsync("127.0.0.1", server.BoundPort, cts.Token);
        await Task.Delay(100, cts.Token);

        // Second client must be disconnected immediately.
        using var rejected = new TcpClient();
        await rejected.ConnectAsync("127.0.0.1", server.BoundPort, cts.Token);
        byte[] buf = new byte[8];
        int read = await rejected.GetStream().ReadAsync(buf, cts.Token);
        Assert.Equal(0, read);

        cts.Cancel();
        await Task.WhenAny(serverTask, Task.Delay(1000));
    }

    [Fact]
    public async Task UsbIpBackend_ReadBoundedLineAsync_RejectsOversizedPayload()
    {
        byte[] valid = Encoding.UTF8.GetBytes("{\"status\":\"OK\",\"devices\":[]}\r\n");
        using (var okStream = new MemoryStream(valid))
        {
            var okRes = await UsbIpBackend.ReadBoundedLineAsync(okStream, 128, CancellationToken.None);
            Assert.True(okRes.IsSuccess);
            Assert.Equal("{\"status\":\"OK\",\"devices\":[]}", okRes.Value);
        }

        byte[] oversized = Encoding.UTF8.GetBytes(new string('A', 200) + "\n");
        using (var badStream = new MemoryStream(oversized))
        {
            var failRes = await UsbIpBackend.ReadBoundedLineAsync(badStream, 128, CancellationToken.None);
            Assert.False(failRes.IsSuccess);
            Assert.Equal("CONTROL_BOUNDS", failRes.ErrorCode);
        }

        // Verify UDP discovery probe wire contract matches Android ControlPlaneServer.PROBE_MESSAGE.
        Assert.Equal("USBANYWHERE_DISCOVERY_PROBE", LanHostDiscovery.ProbeMessage);
    }

    [Fact]
    public void HubIdentityStore_ExposesPeersStateErrorAndKeepsPeerWhenRevokeCannotPersist()
    {
        string corruptDir = Path.Combine(_tempDir, "peers-state-error");
        Directory.CreateDirectory(corruptDir);
        File.WriteAllText(Path.Combine(corruptDir, "hub-peers.json"), "{broken-json");
        using var corrupt = new HubIdentityStore(corruptDir, NullLogger<HubIdentityStore>.Instance);
        Assert.NotNull(corrupt.PeersStateError);

        string dir = Path.Combine(_tempDir, "revoke-persist-first");
        using var store = new HubIdentityStore(dir, NullLogger<HubIdentityStore>.Instance);
        Assert.Null(store.PeersStateError);
        var (client, token) = store.TryEnrollClient("test-pc").Value;
        string peersPath = Path.Combine(dir, "hub-peers.json");
        File.Delete(peersPath);
        Directory.CreateDirectory(peersPath);

        var revoked = store.TryRevokeClient(client.ClientId);

        Assert.False(revoked.IsSuccess);
        Assert.Equal("PEERS_PERSIST_FAILED", revoked.ErrorCode);
        Assert.True(store.IsClientAuthorized(client.ClientId));
        Assert.NotNull(store.AuthenticateToken(token));
    }

    [Fact]
    public void HubIdentityStore_FailsClosedAndPreservesCorruptCertAndPeersFiles()
    {
        string corruptDir = Path.Combine(_tempDir, "corrupt-identity");
        Directory.CreateDirectory(corruptDir);
        string certPath = Path.Combine(corruptDir, "hub-tls.pfx");
        string peersPath = Path.Combine(corruptDir, "hub-peers.json");
        byte[] corruptCertBytes = Encoding.UTF8.GetBytes("not-a-valid-pfx");
        string corruptPeersText = "{broken-json";
        File.WriteAllBytes(certPath, corruptCertBytes);
        File.WriteAllText(peersPath, corruptPeersText);

        using var store = new HubIdentityStore(corruptDir, NullLogger<HubIdentityStore>.Instance);
        Assert.NotNull(store.HealthError);

        // Must fail closed on cert load and preserve corrupt hub-tls.pfx byte-for-byte.
        Assert.Throws<InvalidDataException>(() => store.GetOrCreateServerCertificate());
        Assert.Equal(corruptCertBytes, File.ReadAllBytes(certPath));

        // Must refuse peer mutations and preserve corrupt hub-peers.json byte-for-byte.
        var enroll = store.TryEnrollClient("test-pc");
        Assert.False(enroll.IsSuccess);
        Assert.Equal("PEERS_STATE_CORRUPT", enroll.ErrorCode);
        Assert.Equal(corruptPeersText, File.ReadAllText(peersPath));

        var revoke = store.TryRevokeClient("any-id");
        Assert.False(revoke.IsSuccess);
        Assert.Equal("PEERS_STATE_CORRUPT", revoke.ErrorCode);
        Assert.Equal(corruptPeersText, File.ReadAllText(peersPath));

        // Structurally valid JSON with null or malformed peer entries must also fail closed without overwriting.
        string malformedDir = Path.Combine(_tempDir, "malformed-peers");
        Directory.CreateDirectory(malformedDir);
        string malformedPeersPath = Path.Combine(malformedDir, "hub-peers.json");
        const string malformedJson = "[{}]";
        File.WriteAllText(malformedPeersPath, malformedJson);
        using var malformedStore = new HubIdentityStore(malformedDir, NullLogger<HubIdentityStore>.Instance);
        Assert.NotNull(malformedStore.HealthError);
        Assert.Null(malformedStore.AuthenticateToken("0123456789abcdef0123456789abcdef"));
        Assert.False(malformedStore.TryEnrollClient("test-pc").IsSuccess);
        Assert.Equal(malformedJson, File.ReadAllText(malformedPeersPath));

        // Public-only PKCS#12 (no private key) must also fail closed without overwriting hub-tls.pfx.
        string pubOnlyDir = Path.Combine(_tempDir, "public-only-pfx");
        Directory.CreateDirectory(pubOnlyDir);
        string pubOnlyCertPath = Path.Combine(pubOnlyDir, "hub-tls.pfx");
        using (var ecdsa = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256))
        {
            var req = new System.Security.Cryptography.X509Certificates.CertificateRequest(
                "CN=EtherBus-PublicOnly", ecdsa, System.Security.Cryptography.HashAlgorithmName.SHA256);
            using var selfSigned = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(1));
            using var pubOnlyCert = System.Security.Cryptography.X509Certificates.X509CertificateLoader.LoadCertificate(selfSigned.RawData);
            byte[] pubOnlyPfx = pubOnlyCert.Export(System.Security.Cryptography.X509Certificates.X509ContentType.Pfx);
            File.WriteAllBytes(pubOnlyCertPath, pubOnlyPfx);
            using var pubOnlyStore = new HubIdentityStore(pubOnlyDir, NullLogger<HubIdentityStore>.Instance);
            Assert.Throws<InvalidDataException>(() => pubOnlyStore.GetOrCreateServerCertificate());
            Assert.NotNull(pubOnlyStore.HealthError);
            Assert.Equal(pubOnlyPfx, File.ReadAllBytes(pubOnlyCertPath));
        }
    }

    [Fact]
    public void HubIdentityStore_SaveOwnedBusIds_SkipsUnchangedSetsAndRewritesChangedOnes()
    {
        string stateDir = Path.Combine(_tempDir, "owned-busids-write-skip");
        Directory.CreateDirectory(stateDir);
        string ownedPath = Path.Combine(stateDir, "hub-owned-busids.json");
        using var identity = new HubIdentityStore(stateDir);

        identity.SaveOwnedBusIds(["1-1.4", "1-1.3"]);
        var sentinel = new DateTime(2001, 2, 3, 4, 5, 6, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(ownedPath, sentinel);

        identity.SaveOwnedBusIds(["1-1.3", "1-1.4"]);
        Assert.Equal(sentinel, File.GetLastWriteTimeUtc(ownedPath));

        identity.SaveOwnedBusIds(["1-1.3"]);
        Assert.NotEqual(sentinel, File.GetLastWriteTimeUtc(ownedPath));
        Assert.Equal(["1-1.3"], identity.LoadOwnedBusIds());

        File.Delete(ownedPath);
        identity.SaveOwnedBusIds(["1-1.3"]);
        Assert.True(File.Exists(ownedPath));
    }

    [Fact]
    public async Task HubHostWorker_ReconcileStartupAsync_DisconnectsOrphanedSessionExactlyOnce()
    {
        string stateDir = Path.Combine(_tempDir, "startup-orphan");
        Directory.CreateDirectory(stateDir);
        using var identity = new HubIdentityStore(stateDir);
        identity.SaveOwnedBusIds(["1-1.3"]);

        string hubConfigPath = Path.Combine(_tempDir, "hub-startup.json");
        File.WriteAllText(hubConfigPath, """
            {
              "schemaVersion": 1,
              "role": "host",
              "bindAddresses": ["127.0.0.1"],
              "allowlistRules": [
                { "id": "r1", "label": "Adapter", "hardwareId": "0403:6001" }
              ]
            }
            """);

        var exporter = new CountingOrphanExporter();
        var loader = new HubConfigurationLoader(NullLogger<HubConfigurationLoader>.Instance, hubConfigPath);
        var loaded = loader.Load();
        Assert.True(loaded.IsSuccess, loaded.ErrorMessage);

        var worker = new HubHostWorker(
            NullLogger<HubHostWorker>.Instance,
            NullLoggerFactory.Instance,
            loader,
            exporter,
            identity);

        typeof(HubHostWorker)
            .GetField("_config", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .SetValue(worker, loaded.Value!);

        await worker.ReconcileStartupAsync(CancellationToken.None);

        Assert.Equal(1, exporter.DisconnectCalls);
        var summary = Assert.Single(worker.GetDeviceSummaries());
        Assert.Equal(nameof(KernelDeviceStatus.Reclaiming), summary.KernelStatus);
    }

    [Fact]
    public async Task HubHostWorker_ReconcileStartupAsync_DoesNotAdoptExternalDeviceBound_AndRejectsHotSwap()
    {
        string stateDir = Path.Combine(_tempDir, "bind-race-safety");
        Directory.CreateDirectory(stateDir);
        using var identity = new HubIdentityStore(stateDir);

        string hubConfigPath = Path.Combine(_tempDir, "hub-bind-race.json");
        File.WriteAllText(hubConfigPath, """
            {
              "schemaVersion": 1,
              "role": "host",
              "bindAddresses": ["127.0.0.1"],
              "allowlistRules": [
                {
                  "id": "r1",
                  "label": "Port 1.3",
                  "controllerPath": "pci0000:00/0000:00:14.0",
                  "portChain": "1.3",
                  "allowMassStorage": false
                }
              ]
            }
            """);

        var allowed = new PhysicalUsbDevice(
            BusId: "1-1.3",
            CanonicalSysfsPath: "/sys/devices/pci0000:00/0000:00:14.0/usb1/1-1/1-1.3",
            ControllerPath: "pci0000:00/0000:00:14.0",
            PortChain: "1.3",
            VendorId: "0403",
            ProductId: "6001",
            SerialNumber: null,
            DeviceClass: 0x00,
            InterfaceClasses: [0xFF],
            Description: "FTDI Adapter");

        var swappedMassStorage = allowed with
        {
            VendorId = "058f",
            ProductId = "6387",
            InterfaceClasses = [PhysicalUsbDevice.UsbClassMassStorage],
            Description = "Swapped Mass Storage"
        };

        var loader = new HubConfigurationLoader(NullLogger<HubConfigurationLoader>.Instance, hubConfigPath);
        var loaded = loader.Load();
        Assert.True(loaded.IsSuccess, loaded.ErrorMessage);

        // Case 1: External tool binds busId during the unlocked gap -> EXTERNAL_DEVICE_BOUND must NOT adopt ownership.
        var extExporter = new BindRaceExporter(
            initialDevice: allowed,
            preBindDevice: allowed,
            postBindDevice: allowed,
            bindResult: Result<bool>.Fail("EXTERNAL_DEVICE_BOUND", "externally bound"),
            externalMatchAfterBind: true);
        var extWorker = new HubHostWorker(NullLogger<HubHostWorker>.Instance, NullLoggerFactory.Instance, loader, extExporter, identity);
        typeof(HubHostWorker).GetField("_config", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.SetValue(extWorker, loaded.Value!);
        await extWorker.ReconcileStartupAsync(CancellationToken.None);
        Assert.Empty(identity.LoadOwnedBusIds());

        // Case 2: Device hot-swaps to denied Mass Storage before bind -> BindDevice must never be invoked.
        var swapExporter = new BindRaceExporter(
            initialDevice: allowed,
            preBindDevice: swappedMassStorage,
            postBindDevice: swappedMassStorage,
            bindResult: Result<bool>.Ok(true),
            externalMatchAfterBind: false);
        var swapWorker = new HubHostWorker(NullLogger<HubHostWorker>.Instance, NullLoggerFactory.Instance, loader, swapExporter, identity);
        typeof(HubHostWorker).GetField("_config", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.SetValue(swapWorker, loaded.Value!);
        await swapWorker.ReconcileStartupAsync(CancellationToken.None);
        Assert.Equal(0, swapExporter.BindCalls);
        Assert.Empty(identity.LoadOwnedBusIds());
        var summary = Assert.Single(swapWorker.GetDeviceSummaries());
        Assert.Equal(nameof(HubPolicyOutcome.DeniedMassStorage), summary.PolicyOutcome);
    }

    [Fact]
    public async Task NamedPipeIpcServer_DetachAll_AttemptsRemainingPortsAfterFirstFailure()
    {
        string stateDir = Path.Combine(_tempDir, "detach-all-state");
        Directory.CreateDirectory(stateDir);
        var stateStore = new ServiceStateStore(NullLogger<ServiceStateStore>.Instance, Path.Combine(stateDir, "state.json"));
        var detachedPorts = new List<string>();
        const string twoPortsStdout = """
            Port 00: <Port in Use> at Full Speed(12Mbps)
                   Vendor : Product (1234:5678)
                   1-1 -> usbip://192.0.2.10:3240/1-1
            Port 01: <Port in Use> at Full Speed(12Mbps)
                   Vendor : Product (1234:5679)
                   1-2 -> usbip://192.0.2.10:3240/1-2
            """;

        using var backend = new UsbIpBackend(
            NullLogger<UsbIpBackend>.Instance,
            () => "fake-usbip",
            (_, args, _) =>
            {
                if (args[0] == "port")
                {
                    return Task.FromResult(Result<string>.Ok(twoPortsStdout));
                }

                if (args[0] == "detach")
                {
                    string port = args[2];
                    detachedPorts.Add(port);
                    return Task.FromResult(port == "0"
                        ? Result<string>.Fail("USBIP_ERROR", "simulated port 0 busy")
                        : Result<string>.Ok("detached"));
                }

                return Task.FromResult(Result<string>.Ok(string.Empty));
            });

        var creds = new ControlCredentialStore(stateStore);
        using var gamepadWorker = new Service.Gamepads.GamepadSlotWorker(
            NullLogger<Service.Gamepads.GamepadSlotWorker>.Instance,
            stateStore,
            new NullVirtualGamepadBackend(),
            new RemoteControlClient(creds));

        var ipc = new NamedPipeIpcServer(
            NullLogger<NamedPipeIpcServer>.Instance,
            backend,
            stateStore,
            new LanHostDiscovery(NullLogger<LanHostDiscovery>.Instance),
            new DriverHealthChecker(),
            gamepadWorker);

        var res = await ipc.DispatchAsync(new IpcRequest("da-1", IpcCommands.DetachAll), CancellationToken.None);
        Assert.False(res.Ok);
        Assert.Equal("DETACH_PARTIAL_FAILURE", res.ErrorCode);
        Assert.Equal(["0", "1"], detachedPorts);
        var remaining = Assert.Single(ipc.BuildSnapshot().AttachedDevices);
        Assert.Equal(0, remaining.Port);
    }

    [Fact]
    public async Task ReconcilerWorker_DetachesManuallyAttachedPortsOnSleepWithoutFavoritesOrSlots()
    {
        string stateDir = Path.Combine(_tempDir, "sleep-detach-state");
        Directory.CreateDirectory(stateDir);
        var stateStore = new ServiceStateStore(NullLogger<ServiceStateStore>.Instance, Path.Combine(stateDir, "state.json"));
        var detachedPorts = new List<string>();
        const string singlePortStdout = """
            Port 00: <Port in Use> at Full Speed(12Mbps)
                   Vendor : Product (1234:5678)
                   1-1 -> usbip://192.0.2.10:3240/1-1
            """;

        using var backend = new UsbIpBackend(
            NullLogger<UsbIpBackend>.Instance,
            () => "fake-usbip",
            (_, args, _) =>
            {
                if (args[0] == "port")
                {
                    return Task.FromResult(Result<string>.Ok(singlePortStdout));
                }

                if (args[0] == "detach")
                {
                    detachedPorts.Add(args[2]);
                    return Task.FromResult(Result<string>.Ok("detached"));
                }

                return Task.FromResult(Result<string>.Ok(string.Empty));
            });

        var creds = new ControlCredentialStore(stateStore);
        using var gamepadWorker = new Service.Gamepads.GamepadSlotWorker(
            NullLogger<Service.Gamepads.GamepadSlotWorker>.Instance,
            stateStore,
            new NullVirtualGamepadBackend(),
            new RemoteControlClient(creds));

        var ipc = new NamedPipeIpcServer(
            NullLogger<NamedPipeIpcServer>.Instance,
            backend,
            stateStore,
            new LanHostDiscovery(NullLogger<LanHostDiscovery>.Instance),
            new DriverHealthChecker(),
            gamepadWorker);

        ipc.SetPowerSuspended(true);
        var reconciler = new ReconcilerWorker(NullLogger<ReconcilerWorker>.Instance, ipc, backend);
        await reconciler.ReconcileOnceAsync(CancellationToken.None);

        Assert.Equal(["0"], detachedPorts);
    }

    [Fact]
    public void ControlCommandLine_VersionOutput_SupportsTextAndJsonOffline()
    {
        Assert.True(ControlCommandLine.IsRequested(["--version"]));
        Assert.True(ControlCommandLine.IsRequested(["-V"]));
        Assert.True(ControlCommandLine.IsRequested(["--hub-cli", "--version"]));

        var info = ControlCommandLine.GetVersionInfo();
        Assert.Equal("EtherBus.Service", info.Product);
        Assert.False(string.IsNullOrWhiteSpace(info.Version));
        Assert.False(string.IsNullOrWhiteSpace(info.InformationalVersion));

        string text = ControlCommandLine.FormatVersionOutput(info, asJson: false);
        Assert.Contains("EtherBus.Service", text, StringComparison.Ordinal);
        Assert.Contains("Runtime:", text, StringComparison.Ordinal);

        string json = ControlCommandLine.FormatVersionOutput(info, asJson: true);
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        Assert.Equal(info.Version, doc.RootElement.GetProperty("version").GetString());
        Assert.Equal(info.InformationalVersion, doc.RootElement.GetProperty("informationalVersion").GetString());
    }

    private sealed class BindRaceExporter(
        PhysicalUsbDevice initialDevice,
        PhysicalUsbDevice preBindDevice,
        PhysicalUsbDevice postBindDevice,
        Result<bool> bindResult,
        bool externalMatchAfterBind) : IUsbHostExporter
    {
        private bool _externalMatchVisible;
        public int BindCalls { get; private set; }
        public int UnbindCalls { get; private set; }
        public bool IsHostDriverAvailable(out string diagnosticMessage) { diagnosticMessage = "ok"; return true; }
        public IReadOnlyList<PhysicalUsbDevice> EnumeratePhysicalDevices() => [initialDevice];
        public PhysicalUsbDevice? EnumeratePhysicalDevice(string busId) => BindCalls == 0 ? preBindDevice : postBindDevice;
        public IReadOnlyList<string> ReadKernelMatchBusIds() => _externalMatchVisible ? [initialDevice.BusId] : [];
        public Result<LinuxUsbIpKernelStatus> ReadKernelDeviceStatus(string busId) => Result<LinuxUsbIpKernelStatus>.Ok(LinuxUsbIpKernelStatus.Available);
        public Result<UsbIpDeviceWireDescriptor> ReadWireDescriptor(string busId) => Result<UsbIpDeviceWireDescriptor>.Fail("NONE", "none");
        public Result<bool> BindDevice(string busId)
        {
            BindCalls++;
            if (externalMatchAfterBind)
            {
                _externalMatchVisible = true;
            }
            return bindResult;
        }
        public Result<bool> UnbindDevice(string busId) { UnbindCalls++; return Result<bool>.Ok(true); }
        public Result<bool> RemoveMatchBusId(string busId) => Result<bool>.Ok(true);
        public Result<bool> HandoffSocketToKernel(string busId, Socket acceptedSocket) => Result<bool>.Ok(true);
        public Result<bool> RequestKernelDisconnect(string busId) => Result<bool>.Ok(true);
    }

    private sealed class CountingOrphanExporter : IUsbHostExporter
    {
        public int DisconnectCalls { get; private set; }
        public bool IsHostDriverAvailable(out string diagnosticMessage) { diagnosticMessage = "ok"; return true; }
        public IReadOnlyList<PhysicalUsbDevice> EnumeratePhysicalDevices() =>
        [
            new PhysicalUsbDevice(
                BusId: "1-1.3",
                CanonicalSysfsPath: "/sys/devices/pci0000:00/0000:00:14.0/usb1/1-1/1-1.3",
                ControllerPath: "/sys/devices/pci0000:00/0000:00:14.0",
                PortChain: "1.3",
                VendorId: "0403",
                ProductId: "6001",
                SerialNumber: null,
                DeviceClass: 0x00,
                InterfaceClasses: [0xFF],
                Description: "FTDI Adapter")
        ];
        public IReadOnlyList<string> ReadKernelMatchBusIds() => ["1-1.3"];
        public Result<LinuxUsbIpKernelStatus> ReadKernelDeviceStatus(string busId) => Result<LinuxUsbIpKernelStatus>.Ok(LinuxUsbIpKernelStatus.Used);
        public Result<UsbIpDeviceWireDescriptor> ReadWireDescriptor(string busId) => Result<UsbIpDeviceWireDescriptor>.Fail("NONE", "none");
        public Result<bool> BindDevice(string busId) => Result<bool>.Ok(true);
        public Result<bool> UnbindDevice(string busId) => Result<bool>.Ok(true);
        public Result<bool> RemoveMatchBusId(string busId) => Result<bool>.Ok(true);
        public Result<bool> HandoffSocketToKernel(string busId, Socket acceptedSocket) => Result<bool>.Ok(true);
        public Result<bool> RequestKernelDisconnect(string busId)
        {
            DisconnectCalls++;
            return Result<bool>.Ok(true);
        }
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, CancellationToken ct)
    {
        while (!predicate())
        {
            await Task.Delay(25, ct).ConfigureAwait(false);
        }
    }

    private sealed class FakeHostExporter : IUsbHostExporter
    {
        public bool IsHostDriverAvailable(out string diagnosticMessage) { diagnosticMessage = "fake"; return true; }
        public IReadOnlyList<PhysicalUsbDevice> EnumeratePhysicalDevices() => [];
        public IReadOnlyList<string> ReadKernelMatchBusIds() => [];
        public Result<LinuxUsbIpKernelStatus> ReadKernelDeviceStatus(string busId) => Result<LinuxUsbIpKernelStatus>.Ok(LinuxUsbIpKernelStatus.Available);
        public Result<UsbIpDeviceWireDescriptor> ReadWireDescriptor(string busId) => Result<UsbIpDeviceWireDescriptor>.Fail("NONE", "none");
        public Result<bool> BindDevice(string busId) => Result<bool>.Ok(true);
        public Result<bool> UnbindDevice(string busId) => Result<bool>.Ok(true);
        public Result<bool> RemoveMatchBusId(string busId) => Result<bool>.Ok(true);
        public Result<bool> HandoffSocketToKernel(string busId, Socket acceptedSocket) => Result<bool>.Ok(true);
        public Result<bool> RequestKernelDisconnect(string busId) => Result<bool>.Ok(true);
    }
}
