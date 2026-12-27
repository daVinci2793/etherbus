using System.Diagnostics;
using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using EtherBus.Core;
using EtherBus.Service;
using EtherBus.Service.Gamepads;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace EtherBus.Tests;

public class EtherBusTests
{
    [Fact]
    public void SnapshotContent_IgnoresObservationsButDetectsDeviceChanges()
    {
        var device = new RemoteUsbDevice("192.0.2.1", "1-2", "Controller", "1234", "5678");
        var first = new ServiceSnapshot(1, 123, "test", false, false,
            [new AttachedUsbDevice(1, device.ServerIp, device.BusId, device.Description, device.HardwareId, DateTimeOffset.UtcNow)],
            [new DiscoveredHost(device.ServerIp, 2, [device], DateTimeOffset.UtcNow)], [], DateTimeOffset.UtcNow,
            new ServiceConfig(GamepadSlots: [new GamepadSlotConfig(1, "Player")]));
        var polled = first with
        {
            Version = 99,
            CapturedAtUtc = first.CapturedAtUtc.AddMinutes(1),
            AttachedDevices = [first.AttachedDevices[0] with { AttachedAtUtc = first.CapturedAtUtc.AddMinutes(1) }],
            DiscoveredHosts = [first.DiscoveredHosts[0] with { LatencyMs = 8, LastQueriedUtc = first.CapturedAtUtc.AddMinutes(1) }],
            Config = first.Config! with { GamepadSlots = [new GamepadSlotConfig(1, "Player")] }
        };
        Assert.True(SnapshotContent.Equal(first, polled));
        Assert.False(SnapshotContent.Equal(first, polled with { AttachedDevices = [] }));
        Assert.False(SnapshotContent.Equal(first, polled with { PortEnumerationError = "Driver missing." }));
        Assert.False(SnapshotContent.Equal(first, polled with
        {
            DiscoveredHosts = [polled.DiscoveredHosts[0] with { Devices = [device with { HostPolicy = FavoriteAttachPolicy.Manual }] }]
        }));
    }

    [Fact]
    public async Task SidecarLifetime_StopsOnOwnerIdentityMismatchOrShutdownSignal()
    {
        using var owner = Process.GetCurrentProcess();
        using var shutdown = new EventWaitHandle(false, EventResetMode.ManualReset);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await WindowsServiceWorker.WaitForOwnerExitAsync(owner, 1, shutdown, timeout.Token);
        var waiting = WindowsServiceWorker.WaitForOwnerExitAsync(owner, owner.StartTime.ToUniversalTime().Ticks, shutdown, timeout.Token);
        Assert.False(waiting.IsCompleted);
        shutdown.Set();
        await waiting;
        Assert.False(owner.HasExited);
    }

    [Fact]
    public void DriverHealth_CachesProbeUntilMonotonicDeadline()
    {
        var clock = new ProbeClock();
        int probes = 0;
        var checker = new DriverHealthChecker(clock, () =>
        {
            probes++;
            return new DriverStatus(true, "test", null, "ready");
        });
        checker.Check();
        checker.Check();
        Assert.Equal(1, probes);
        clock.Timestamp = TimeSpan.FromSeconds(10).Ticks;
        checker.Check();
        Assert.Equal(2, probes);
    }

    private sealed class ProbeClock : TimeProvider
    {
        internal long Timestamp;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Timestamp;
    }

    [Fact]
    public async Task UsbIpBackend_UnknownPortsPreventDuplicateAttachPlanning()
    {
        var commands = new List<string>();
        using var backend = new UsbIpBackend(
            NullLogger<UsbIpBackend>.Instance,
            () => "usbip",
            (_, args, _) =>
            {
                commands.Add(args[0]);
                return Task.FromResult(Result<string>.Fail("USBIP_ERROR", "Driver unavailable."));
            });

        var snapshot = await backend.ListAttachedPortsAsync(CancellationToken.None);
        var attached = await backend.AttachDeviceAsync("127.0.0.1", "1-2", CancellationToken.None);

        Assert.False(snapshot.IsSuccess);
        Assert.False(attached.IsSuccess);
        Assert.Equal("USBIP_ERROR", attached.ErrorCode);
        Assert.Equal(["port", "port"], commands);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WorkerSupervision_ExitsOnFaultButNotRequestedShutdown(bool shuttingDown)
    {
        int exitCode = 0;
        using var stopping = new CancellationTokenSource();
        if (shuttingDown)
        {
            stopping.Cancel();
        }

        await WorkerSupervision.RunAsync(
            _ => Task.FromException(new OperationCanceledException()),
            NullLogger.Instance, stopping.Token, code => exitCode = code);

        Assert.Equal(shuttingDown ? 0 : 1, exitCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProcessRunner_TerminatesTimedOutOrCanceledChild(bool cancelCaller)
    {
        var info = new ProcessStartInfo
        {
            FileName = OperatingSystem.IsWindows()
                ? Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe")
                : "/bin/sh",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        if (OperatingSystem.IsWindows())
        {
            foreach (string? arg in new[] { "-NoProfile", "-NonInteractive", "-Command", "Start-Sleep -Seconds 30" })
            {
                info.ArgumentList.Add(arg);
            }
        }
        else
        {
            info.ArgumentList.Add("-c");
            info.ArgumentList.Add("sleep 30");
        }

        using var process = new Process { StartInfo = info };
        using var cts = new CancellationTokenSource();
        if (cancelCaller)
        {
            cts.CancelAfter(TimeSpan.FromMilliseconds(300));
        }

        var run = ProcessRunner.RunAsync(process,
            cancelCaller ? TimeSpan.FromSeconds(10) : TimeSpan.FromMilliseconds(300), cts.Token);
        if (cancelCaller)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        }
        else
        {
            Assert.Equal("USBIP_TIMEOUT", (await run).ErrorCode);
        }

        Assert.True(process.HasExited);
    }

    [Fact]
    public async Task ProcessRunner_BoundsOutputAndTerminatesTheWriter()
    {
        var info = new ProcessStartInfo
        {
            FileName = OperatingSystem.IsWindows()
                ? Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe")
                : "/bin/sh",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        string[] arguments = OperatingSystem.IsWindows()
            ? ["-NoProfile", "-NonInteractive", "-Command", "[Console]::Write(('x' * 600000)); Start-Sleep -Seconds 30"]
            : ["-c", "head -c 600000 /dev/zero; sleep 30"];
        foreach (string? argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }

        using var process = new Process { StartInfo = info };

        var result = await ProcessRunner.RunAsync(process, TimeSpan.FromSeconds(10), CancellationToken.None);

        Assert.Equal("PROC_OUTPUT_ERROR", result.ErrorCode);
        Assert.True(process.HasExited);
    }

    [Fact]
    public void Result_MapAndBind_PropagateFailureWithoutThrowing()
    {
        var ok = Result<int>.Ok(21).Map(x => x * 2);
        Assert.True(ok.IsSuccess);
        Assert.Equal(42, ok.Value);

        var fail = Result<int>.Fail("E_TEST", "boom").Map(x => x * 2).Bind(x => Result<string>.Ok(x.ToString()));
        Assert.False(fail.IsSuccess);
        Assert.Equal("E_TEST", fail.ErrorCode);
        Assert.Equal("boom", fail.ErrorMessage);
    }

    [Theory]
    [InlineData("1-64", true)]
    [InlineData("2-1.3", true)]
    [InlineData("1-64; calc.exe", false)]
    [InlineData("", false)]
    public void ValidateBusId_EnforcesStrictFormat(string busId, bool expectedOk)
    {
        Assert.Equal(expectedOk, DeviceLifecycleEngine.ValidateBusId(busId).IsSuccess);
    }

    [Theory]
    [InlineData("192.0.2.10", true)]
    [InlineData("shield-tv.local", true)]
    [InlineData("192.0.2.10 && whoami", false)]
    [InlineData("", false)]
    public void ValidateHostAddress_EnforcesStrictFormat(string host, bool expectedOk)
    {
        Assert.Equal(expectedOk, DeviceLifecycleEngine.ValidateHostAddress(host).IsSuccess);
    }

    [Fact]
    public void ResolveFavoriteTarget_SurvivesAndroidBusIdIncrement_AndFailsClosedOnRecycledBusId()
    {
        var fav = new SavedFavorite("192.0.2.10", "1-47", "8BitDo Ultimate 2", "2dc8:310b", FavoriteAttachPolicy.OnlyDuringStream);

        var bumpedList = new[]
        {
            new RemoteUsbDevice("192.0.2.10", "1-64", "Ultimate Wireless", "2dc8", "3109"),
            new RemoteUsbDevice("192.0.2.10", "1-65", "Ultimate 2", "2dc8", "310b")
        };
        var resolved = DeviceLifecycleEngine.ResolveFavoriteTarget(fav, bumpedList);
        Assert.True(resolved.IsSuccess);
        Assert.Equal("1-65", resolved.Value!.BusId);

        var recycledList = new[]
        {
            new RemoteUsbDevice("192.0.2.10", "1-47", "Portable SSD T5", "04e8", "61f5")
        };
        var failClosed = DeviceLifecycleEngine.ResolveFavoriteTarget(fav, recycledList);
        Assert.False(failClosed.IsSuccess);
        Assert.Equal("FAVORITE_NOT_FOUND", failClosed.ErrorCode);
    }

    [Fact]
    public void Reconcile_HandlesStreamTransitionsAndPowerSuspend()
    {
        var favStream = new SavedFavorite("192.0.2.10", "1-65", "Ultimate 2", "2dc8:310b", FavoriteAttachPolicy.OnlyDuringStream);
        var favAlways = new SavedFavorite("192.0.2.10", "1-64", "Ultimate Wireless", "2dc8:3109", FavoriteAttachPolicy.Always);
        var favManual = new SavedFavorite("192.0.2.10", "1-66", "Manual Pad", "045e:028e", FavoriteAttachPolicy.Manual);
        var favs = new[] { favStream, favAlways, favManual };

        var onStart = DeviceLifecycleEngine.Reconcile([], favs, isStreamActive: true, isPowerSuspended: false);
        Assert.Empty(onStart.PortsToDetach);
        Assert.Equal(2, onStart.FavoritesToAttach.Count);

        var attached = new[]
        {
            new AttachedUsbDevice(0, "192.0.2.10", "1-64", "Ultimate Wireless", "2dc8:3109", DateTimeOffset.UtcNow),
            new AttachedUsbDevice(1, "192.0.2.10", "1-65", "Ultimate 2", "2dc8:310b", DateTimeOffset.UtcNow)
        };
        var onStop = DeviceLifecycleEngine.Reconcile(attached, favs, isStreamActive: false, isPowerSuspended: false);
        Assert.Equal([1], onStop.PortsToDetach);
        Assert.Empty(onStop.FavoritesToAttach);

        var onSuspend = DeviceLifecycleEngine.Reconcile(attached, favs, isStreamActive: true, isPowerSuspended: true);
        Assert.Equal([0, 1], onSuspend.PortsToDetach);
        Assert.Empty(onSuspend.FavoritesToAttach);
    }

    [Fact]
    public void StreamDetection_DistinguishesActiveStreamFromIdleDaemon()
    {
        // Idle Sunshine service (no UDP media ports bound) -> not streaming
        Assert.Null(StreamDetection.DetectActiveStreamingProvider(["sunshine"], [], 47989));

        // Active Sunshine session (UDP 47998 bound) -> streaming
        Assert.Equal("sunshine", StreamDetection.DetectActiveStreamingProvider(["sunshine"], [47998], 47989));

        // Custom base port (48010 -> 48019..48021)
        Assert.Equal("apollo", StreamDetection.DetectActiveStreamingProvider(["apollo"], [48019], 48010));
    }

    [Fact]
    public void UsbIdsCatalog_ParsesAndResolvesVendorAndProductNames()
    {
        const string sample = """
            # Comment line
            2dc8  8BitDo
            	310b  Ultimate 2 Wireless Controller
            046d  Logitech, Inc.
            	c52b  Unifying Receiver
            C 00  (Defined at Interface level)
            """;

        using var reader = new StringReader(sample);
        var catalog = UsbIdsCatalog.Parse(reader);
        Assert.Equal(2, catalog.VendorCount);
        Assert.Equal(2, catalog.ProductCount);
        Assert.Equal("8BitDo Ultimate 2 Wireless Controller", catalog.LookupDisplayName("2dc8", "310b"));
        Assert.Equal("Logitech, Inc. Unifying Receiver", catalog.LookupDisplayName("046d", "c52b"));
    }

    [Fact]
    public void DeviceQuirks_DetectsLogitechAndValidatesSerials()
    {
        Assert.True(DeviceQuirks.IsLogitechWirelessReceiver("046d:c52b"));
        Assert.False(DeviceQuirks.IsLogitechWirelessReceiver("2dc8:310b"));

        Assert.True(DeviceQuirks.ValidateCustomSerial("8BITDO-01").IsSuccess);
        Assert.False(DeviceQuirks.ValidateCustomSerial("").IsSuccess);
        Assert.False(DeviceQuirks.ValidateCustomSerial("1234567890123456").IsSuccess);
    }

    [Fact]
    public void ParseAttachedPorts_ExtractsWindowsAndLinuxUsbIpPortOutput()
    {
        const string sample = """
            Imported USB devices
            ====================
            Port 00: <Port in Use> at Full Speed(12Mbps)
                   8BitDo : Ultimate 2 (2dc8:310b)
                   1-1 -> usbip://192.0.2.10:3240/1-65
                       -> remote bus/dev 001/065
            """;

        var parsed = DeviceLifecycleEngine.ParseAttachedPorts(sample, DateTimeOffset.UtcNow);
        Assert.Single(parsed);
        Assert.Equal(0, parsed[0].Port);
        Assert.Equal("192.0.2.10", parsed[0].ServerIp);
        Assert.Equal("1-65", parsed[0].BusId);
        Assert.Equal("2dc8:310b", parsed[0].HardwareId);
    }

    [Fact]
    public async Task IpcFraming_RoundTripsAndRejectsOversizedHeader()
    {
        using var ms = new MemoryStream();
        await IpcFraming.WriteFrameAsync(ms, new IpcRequest("req-1", IpcCommands.GetHealth), CancellationToken.None);

        ms.Position = 0;
        var decoded = await IpcFraming.ReadFrameAsync<IpcRequest>(ms, CancellationToken.None);
        Assert.True(decoded.IsSuccess);
        Assert.Equal("req-1", decoded.Value!.RequestId);

        using var badMs = new MemoryStream(BitConverter.GetBytes(IpcConstants.MaxFrameBytes + 1));
        var badRes = await IpcFraming.ReadFrameAsync<IpcRequest>(badMs, CancellationToken.None);
        Assert.False(badRes.IsSuccess);
        Assert.Equal("FRAME_BOUNDS", badRes.ErrorCode);
    }

    [Fact]
    public async Task IpcFraming_OversizedResponseIsReplacedByBoundedError()
    {
        var oversized = new IpcResponse("req-big", true, PayloadJson: new string('x', IpcConstants.MaxFrameBytes));
        Assert.False(IpcFraming.EncodeFrame(oversized).IsSuccess);

        using var ms = new MemoryStream(IpcFraming.EncodeResponseFrameBounded(oversized));
        var decoded = await IpcFraming.ReadFrameAsync<IpcResponse>(ms, CancellationToken.None);
        Assert.True(decoded.IsSuccess);
        Assert.Equal("req-big", decoded.Value!.RequestId);
        Assert.False(decoded.Value.Ok);
        Assert.Equal("RESPONSE_TOO_LARGE", decoded.Value.ErrorCode);

        var hugeId = new IpcResponse(new string('i', IpcConstants.MaxFrameBytes), true);
        using var idStream = new MemoryStream(IpcFraming.EncodeResponseFrameBounded(hugeId));
        var idDecoded = await IpcFraming.ReadFrameAsync<IpcResponse>(idStream, CancellationToken.None);
        Assert.True(idDecoded.IsSuccess);
        Assert.Equal(string.Empty, idDecoded.Value!.RequestId);
        Assert.Equal("RESPONSE_TOO_LARGE", idDecoded.Value.ErrorCode);
    }

    [Fact]
    public async Task IpcTransportListener_AnswersOversizedDispatchResultWithErrorFrame()
    {
        using var tcpListener = new TcpListener(IPAddress.Loopback, 0);
        tcpListener.Start();
        int port = ((IPEndPoint)tcpListener.LocalEndpoint).Port;

        using var client = new TcpClient();
        var connectTask = client.ConnectAsync(IPAddress.Loopback, port);
        using var serverClient = await tcpListener.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(2));
        await connectTask.WaitAsync(TimeSpan.FromSeconds(2));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var transport = new IpcTransportListener(NullLogger.Instance, _ => TimeSpan.FromSeconds(5));
        var serverTask = transport.HandleStreamClientAsync(
            serverClient.GetStream(),
            () => serverClient.Connected,
            (req, _) => Task.FromResult(new IpcResponse(req.RequestId, true, PayloadJson: new string('x', IpcConstants.MaxFrameBytes))),
            cts.Token);

        await using var clientStream = client.GetStream();
        await IpcFraming.WriteFrameAsync(clientStream, new IpcRequest("big-1", IpcCommands.GetSnapshot), cts.Token);
        var readRes = await IpcFraming.ReadFrameAsync<IpcResponse>(clientStream, cts.Token);

        Assert.True(readRes.IsSuccess);
        Assert.Equal("big-1", readRes.Value!.RequestId);
        Assert.Equal("RESPONSE_TOO_LARGE", readRes.Value.ErrorCode);

        client.Close();
        await serverTask.WaitAsync(TimeSpan.FromSeconds(2));
    }

    [Fact]
    [Trait("Platform", "Windows")]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public void PipeSecurityFactory_EnforcesLeastPrivilegeAcls()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var security = PipeSecurityFactory.BuildPipeSecurity();
        var rules = security.GetAccessRules(includeExplicit: true, includeInherited: false, typeof(SecurityIdentifier))
            .OfType<PipeAccessRule>()
            .ToList();

        var interactiveSid = new SecurityIdentifier(WellKnownSidType.InteractiveSid, null);
        var networkSid = new SecurityIdentifier(WellKnownSidType.NetworkSid, null);

        var interactiveRule = rules.Single(r => r.IdentityReference.Equals(interactiveSid) && r.AccessControlType == AccessControlType.Allow);
        Assert.True(interactiveRule.PipeAccessRights.HasFlag(PipeAccessRights.ReadData));
        Assert.True(interactiveRule.PipeAccessRights.HasFlag(PipeAccessRights.WriteData));
        Assert.False(interactiveRule.PipeAccessRights.HasFlag(PipeAccessRights.CreateNewInstance));

        var networkDeny = rules.Single(r => r.IdentityReference.Equals(networkSid) && r.AccessControlType == AccessControlType.Deny);
        Assert.Equal(PipeAccessRights.FullControl, networkDeny.PipeAccessRights);
    }

    [Fact]
    public void ServiceStateStore_PersistsFavoritesAndConfigAtomically()
    {
        string tempPath = Path.Combine(Path.GetTempPath(), $"etherbus-state-test-{Guid.NewGuid():N}", "state.json");
        try
        {
            var store = new ServiceStateStore(NullLogger<ServiceStateStore>.Instance, tempPath);
            var fav = new SavedFavorite("192.0.2.10", "1-65", "Ultimate 2", "2dc8:310b", FavoriteAttachPolicy.OnlyDuringStream);
            var cfg = new ServiceConfig(AutoScanOnStart: false, AutoConnectFavorites: true, SunshineHandoff: true, AutoDetachOnSleep: true, DefaultHostIp: "192.0.2.10", SunshinePort: 47990);

            Assert.True(store.Update(_ => new PersistedServiceState([fav], cfg)).IsSuccess);
            var loaded = store.Load();
            Assert.True(loaded.IsSuccess);
            var reloaded = loaded.Value!;
            Assert.Single(reloaded.Favorites);
            Assert.NotNull(reloaded.Config);
            Assert.Equal(47990, reloaded.Config!.SunshinePort);
            Assert.False(File.Exists(tempPath + ".tmp"));
        }
        finally
        {
            string? dir = Path.GetDirectoryName(tempPath);
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    [Fact]
    public void ServiceStateStore_UpdateDoesNotReplaceUnreadableState()
    {
        string tempPath = Path.Combine(Path.GetTempPath(), $"etherbus-invalid-state-test-{Guid.NewGuid():N}", "state.json");
        const string invalidJson = "{ invalid json";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(tempPath)!);
            File.WriteAllText(tempPath, invalidJson);
            var store = new ServiceStateStore(NullLogger<ServiceStateStore>.Instance, tempPath);

            var result = store.Update(state => state with { Favorites = [] });

            Assert.False(result.IsSuccess);
            Assert.Equal("STATE_LOAD_ERROR", result.ErrorCode);
            Assert.Equal(invalidJson, File.ReadAllText(tempPath));
        }
        finally
        {
            string? dir = Path.GetDirectoryName(tempPath);
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    [Fact]
    [Trait("Platform", "Windows")]
    public void ServiceStateStore_SeparatesPortableAndMachineStatePaths()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string commonAppData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);

        Assert.Equal(
            Path.Combine(localAppData, "EtherBus", "state.json"),
            ServiceStateStore.ResolveDefaultStatePath(machineService: false));
        Assert.Equal(
            Path.Combine(commonAppData, "EtherBus", "state.json"),
            ServiceStateStore.ResolveDefaultStatePath(machineService: true));
    }

    [Theory]
    [InlineData("{ invalid json")]
    [InlineData("{\"favorites\":null}")]
    [InlineData("{\"favorites\":[],\"config\":{\"gamepadSlots\":[{\"slotIndex\":9,\"label\":\"Invalid\"}]}}")]
    public async Task RejectedState_IsVisibleInHealthAndDoesNotReplaceMountedSlots(string invalidState)
    {
        string directory = Path.Combine(Path.GetTempPath(), $"etherbus-health-test-{Guid.NewGuid():N}");
        string statePath = Path.Combine(directory, "state.json");
        await using var backend = new NullVirtualGamepadBackend();
        try
        {
            var store = new ServiceStateStore(NullLogger<ServiceStateStore>.Instance, statePath);
            using var worker = new GamepadSlotWorker(NullLogger<GamepadSlotWorker>.Instance, store, backend);
            Assert.True((await worker.ConfigureSlotsAsync([new GamepadSlotConfig(1, "Existing")], CancellationToken.None)).IsSuccess);
            File.WriteAllText(statePath, invalidState);
            Assert.False(store.Load().IsSuccess);
            Assert.NotNull(store.HealthError);

            using var usbip = new UsbIpBackend(NullLogger<UsbIpBackend>.Instance);
            var server = new NamedPipeIpcServer(NullLogger<NamedPipeIpcServer>.Instance, usbip, store,
                new LanHostDiscovery(NullLogger<LanHostDiscovery>.Instance), new DriverHealthChecker(), worker);
            var response = await server.DispatchAsync(new IpcRequest("health", IpcCommands.GetHealth), CancellationToken.None);
            var health = JsonSerializer.Deserialize<ServiceHealth>(response.PayloadJson!, IpcFraming.JsonOptions)!;
            Assert.False(string.IsNullOrEmpty(health.ConfigurationError));

            var changed = await worker.ConfigureSlotsAsync([new GamepadSlotConfig(2, "Replacement")], CancellationToken.None);
            Assert.False(changed.IsSuccess);
            Assert.Contains(1, backend.LastStates.Keys);
            Assert.DoesNotContain(2, backend.LastStates.Keys);
            Assert.Equal(invalidState, File.ReadAllText(statePath));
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
    public async Task IpcUpdateConfig_PreservesWorkerOwnedGamepadSlots()
    {
        string statePath = Path.Combine(Path.GetTempPath(), $"etherbus-ipc-state-test-{Guid.NewGuid():N}", "state.json");
        var backend = new NullVirtualGamepadBackend();
        try
        {
            var store = new ServiceStateStore(NullLogger<ServiceStateStore>.Instance, statePath);
            using var worker = new GamepadSlotWorker(NullLogger<GamepadSlotWorker>.Instance, store, backend);
            var server = new NamedPipeIpcServer(
                NullLogger<NamedPipeIpcServer>.Instance,
                new UsbIpBackend(NullLogger<UsbIpBackend>.Instance),
                store,
                new LanHostDiscovery(NullLogger<LanHostDiscovery>.Instance),
                new DriverHealthChecker(),
                worker);

            var initial = await server.DispatchAsync(new IpcRequest("initial", IpcCommands.GetConfig), CancellationToken.None);
            Assert.True(initial.Ok);
            long snapshotVersion = server.BuildSnapshot().Version;
            server.SetStreamActive(false);
            server.SetPowerSuspended(false);
            Assert.Equal(snapshotVersion, server.BuildSnapshot().Version);
            server.SetStreamActive(true);
            Assert.Equal(snapshotVersion + 1, server.BuildSnapshot().Version);
            server.SetStreamActive(true);
            Assert.Equal(snapshotVersion + 1, server.BuildSnapshot().Version);
            var staleConfig = JsonSerializer.Deserialize<ServiceConfig>(initial.PayloadJson!, IpcFraming.JsonOptions)!;

            var slots = new[] { new GamepadSlotConfig(1, "Player 1", BoundHardwareId: "2dc8:310b") };
            var configured = await server.DispatchAsync(
                new IpcRequest("slots", IpcCommands.ConfigureGamepadSlots, JsonSerializer.Serialize(new ConfigureGamepadSlotsPayload(slots), IpcFraming.JsonOptions)),
                CancellationToken.None);
            Assert.True(configured.Ok);
            Assert.Contains(1, backend.LastStates.Keys);

            var firstFavorite = new SavedFavorite("192.0.2.10", "1-1", "First", "1234:5678", FavoriteAttachPolicy.Manual);
            var secondFavorite = new SavedFavorite("192.0.2.11", "1-2", "Second", "1234:5679", FavoriteAttachPolicy.Manual);
            var replacementFavorite = firstFavorite with { Description = "First updated" };
            foreach (var favorite in new[] { firstFavorite, secondFavorite, replacementFavorite })
            {
                var saved = await server.DispatchAsync(
                    new IpcRequest("favorite", IpcCommands.SaveFavorite, JsonSerializer.Serialize(favorite, IpcFraming.JsonOptions)),
                    CancellationToken.None);
                Assert.True(saved.Ok);
            }

            var updated = await server.DispatchAsync(
                new IpcRequest("settings", IpcCommands.UpdateConfig, JsonSerializer.Serialize(staleConfig with
                {
                    AutoConnectFavorites = false,
                    GamepadSlots = [new GamepadSlotConfig(9, "", DeadManTimeoutMs: 1)]
                }, IpcFraming.JsonOptions)),
                CancellationToken.None);

            Assert.True(updated.Ok);
            var persisted = store.Load().Value!.Config;
            Assert.False(persisted!.AutoConnectFavorites);
            Assert.Equal(slots, persisted.GamepadSlots);
            Assert.Equal(
                ["First updated", "Second"],
                store.Load().Value!.Favorites.Select(f => f.Description).OrderBy(description => description, StringComparer.Ordinal));
        }
        finally
        {
            await backend.DisposeAsync();
            string? dir = Path.GetDirectoryName(statePath);
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task QueryHostAsync_ControlTimeoutFallsBackToUsbIpPort()
    {
        using var controlListener = new TcpListener(IPAddress.Loopback, 0);
        using var usbIpListener = new TcpListener(IPAddress.Loopback, 0);
        controlListener.Start();
        usbIpListener.Start();
        int controlPort = ((IPEndPoint)controlListener.LocalEndpoint).Port;
        int usbIpPort = ((IPEndPoint)usbIpListener.LocalEndpoint).Port;

        var backend = new UsbIpBackend(NullLogger<UsbIpBackend>.Instance);
        var query = backend.QueryHostAsync(
            "127.0.0.1",
            controlPort,
            usbIpPort,
            TimeSpan.FromMilliseconds(500),
            TimeSpan.FromSeconds(1),
            CancellationToken.None);

        using var controlClient = await controlListener.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(2));
        using var fallbackClient = await usbIpListener.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(2));
        var result = await query.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.True(result.IsSuccess);
        Assert.Empty(result.Value!.Devices);
    }

    [Fact]
    public async Task QueryHostAsync_CallerCancellationIsPropagated()
    {
        using var controlListener = new TcpListener(IPAddress.Loopback, 0);
        using var usbIpListener = new TcpListener(IPAddress.Loopback, 0);
        controlListener.Start();
        usbIpListener.Start();
        int controlPort = ((IPEndPoint)controlListener.LocalEndpoint).Port;
        int usbIpPort = ((IPEndPoint)usbIpListener.LocalEndpoint).Port;
        using var cancellation = new CancellationTokenSource();

        var backend = new UsbIpBackend(NullLogger<UsbIpBackend>.Instance);
        var query = backend.QueryHostAsync(
            "127.0.0.1",
            controlPort,
            usbIpPort,
            TimeSpan.FromSeconds(2),
            TimeSpan.FromSeconds(1),
            cancellation.Token);

        using var controlClient = await controlListener.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(2));
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => query);
        Assert.False(usbIpListener.Pending());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("   ")]
    [InlineData("not-a-vid-pid")]
    [InlineData("1234:zzzz")]
    public void ServiceConfigurationValidation_RejectsNullOrMalformedHardwareId(string? hardwareId)
    {
        var fav = new SavedFavorite("192.0.2.10", "1-1", "Pad", hardwareId!, FavoriteAttachPolicy.Manual);
        var result = ServiceConfigurationValidation.Validate(new PersistedServiceState([fav]));

        Assert.False(result.IsSuccess);
        Assert.Equal("INVALID_HARDWARE_ID", result.ErrorCode);
    }

    [Fact]
    public void ServiceConfigurationValidation_AllowsLegacyEmptyHardwareId()
    {
        var fav = new SavedFavorite("192.0.2.10", "1-1", "Legacy Pad", "", FavoriteAttachPolicy.Manual);
        var result = ServiceConfigurationValidation.Validate(new PersistedServiceState([fav]));

        Assert.True(result.IsSuccess);
    }

    [Fact]
    public async Task GetSnapshot_ReturnsDegradedSnapshotWithPortEnumerationError_WhenPortListFails()
    {
        string statePath = Path.Combine(Path.GetTempPath(), $"etherbus-degraded-snap-{Guid.NewGuid():N}", "state.json");
        await using var gamepadBackend = new NullVirtualGamepadBackend();
        try
        {
            var store = new ServiceStateStore(NullLogger<ServiceStateStore>.Instance, statePath);
            using var worker = new GamepadSlotWorker(NullLogger<GamepadSlotWorker>.Instance, store, gamepadBackend);
            using var usbip = new UsbIpBackend(
                NullLogger<UsbIpBackend>.Instance,
                () => "usbip",
                (_, _, _) => Task.FromResult(Result<string>.Fail("USBIP_ERROR", "VHCI driver is not installed.")));
            var server = new NamedPipeIpcServer(
                NullLogger<NamedPipeIpcServer>.Instance,
                usbip,
                store,
                new LanHostDiscovery(NullLogger<LanHostDiscovery>.Instance),
                new DriverHealthChecker(),
                worker);

            var response = await server.DispatchAsync(new IpcRequest("snap-1", IpcCommands.GetSnapshot), CancellationToken.None);

            Assert.True(response.Ok);
            var snapshot = JsonSerializer.Deserialize<ServiceSnapshot>(response.PayloadJson!, IpcFraming.JsonOptions)!;
            Assert.Empty(snapshot.AttachedDevices);
            Assert.Equal("VHCI driver is not installed.", snapshot.PortEnumerationError);
            Assert.NotNull(snapshot.Config);
        }
        finally
        {
            string? dir = Path.GetDirectoryName(statePath);
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task ConfigureGamepadSlots_PublishesNormalizedSortedSlotsToSnapshotConfig()
    {
        string statePath = Path.Combine(Path.GetTempPath(), $"etherbus-norm-slots-{Guid.NewGuid():N}", "state.json");
        await using var gamepadBackend = new NullVirtualGamepadBackend();
        try
        {
            var store = new ServiceStateStore(NullLogger<ServiceStateStore>.Instance, statePath);
            using var worker = new GamepadSlotWorker(NullLogger<GamepadSlotWorker>.Instance, store, gamepadBackend);
            using var usbip = new UsbIpBackend(NullLogger<UsbIpBackend>.Instance);
            var server = new NamedPipeIpcServer(
                NullLogger<NamedPipeIpcServer>.Instance,
                usbip,
                store,
                new LanHostDiscovery(NullLogger<LanHostDiscovery>.Instance),
                new DriverHealthChecker(),
                worker);

            var rawSlots = new[]
            {
                new GamepadSlotConfig(2, "  Player Two  ", VirtualGamepadProfile.Xbox360, BoundHostIp: " 192.0.2.10 ", BoundHardwareId: " 2DC8:3106 ", BoundSerial: "  SER-2  "),
                new GamepadSlotConfig(1, "  Player One  ", VirtualGamepadProfile.Xbox360, BoundHostIp: " 192.0.2.10 ", BoundHardwareId: " 2DC8:310B ", BoundSerial: "   ")
            };

            var configured = await server.DispatchAsync(
                new IpcRequest("cfg-1", IpcCommands.ConfigureGamepadSlots,
                    JsonSerializer.Serialize(new ConfigureGamepadSlotsPayload(rawSlots), IpcFraming.JsonOptions)),
                CancellationToken.None);

            Assert.True(configured.Ok);
            var snapshotSlots = server.BuildSnapshot().Config!.GamepadSlots!;
            Assert.Equal(2, snapshotSlots.Count);
            Assert.Equal(1, snapshotSlots[0].SlotIndex);
            Assert.Equal("Player One", snapshotSlots[0].Label);
            Assert.Equal("192.0.2.10", snapshotSlots[0].BoundHostIp);
            Assert.Equal("2dc8:310b", snapshotSlots[0].BoundHardwareId);
            Assert.Null(snapshotSlots[0].BoundSerial);
            Assert.Equal(2, snapshotSlots[1].SlotIndex);
            Assert.Equal("Player Two", snapshotSlots[1].Label);
            Assert.Equal("2dc8:3106", snapshotSlots[1].BoundHardwareId);
            Assert.Equal("SER-2", snapshotSlots[1].BoundSerial);
        }
        finally
        {
            string? dir = Path.GetDirectoryName(statePath);
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task IpcTransportListener_BoundsStalledCommandDispatchWithTimeout()
    {
        Assert.Equal(TimeSpan.FromSeconds(30), IpcTransportListener.GetCommandTimeout(IpcCommands.ScanLan));
        Assert.Equal(TimeSpan.FromSeconds(15), IpcTransportListener.GetCommandTimeout(IpcCommands.GetSnapshot));

        using var tcpListener = new TcpListener(IPAddress.Loopback, 0);
        tcpListener.Start();
        int port = ((IPEndPoint)tcpListener.LocalEndpoint).Port;

        using var client = new TcpClient();
        var connectTask = client.ConnectAsync(IPAddress.Loopback, port);
        using var serverClient = await tcpListener.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(2));
        await connectTask.WaitAsync(TimeSpan.FromSeconds(2));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var transport = new IpcTransportListener(NullLogger.Instance, _ => TimeSpan.FromMilliseconds(100));
        var serverTask = transport.HandleStreamClientAsync(
            serverClient.GetStream(),
            () => serverClient.Connected,
            async (req, ct) =>
            {
                await Task.Delay(TimeSpan.FromSeconds(10), ct);
                return new IpcResponse(req.RequestId, true);
            },
            cts.Token);

        await using var clientStream = client.GetStream();
        await IpcFraming.WriteFrameAsync(clientStream, new IpcRequest("slow-1", IpcCommands.GetSnapshot), cts.Token);
        var readRes = await IpcFraming.ReadFrameAsync<IpcResponse>(clientStream, cts.Token);

        Assert.True(readRes.IsSuccess);
        Assert.False(readRes.Value!.Ok);
        Assert.Equal("COMMAND_TIMEOUT", readRes.Value.ErrorCode);

        client.Close();
        await serverTask.WaitAsync(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public void PairingDisplay_FormatsFingerprintsInTwoAlignedRowsAndFallbackChunks()
    {
        const string sha256Hex = "a1b2c3d4e5f6071890ab12cd34ef56780123456789abcdef1122334455667788";
        var rows = PairingDisplay.FormatFingerprintRows(sha256Hex);
        Assert.Equal(2, rows.Count);
        Assert.Equal("A1B2C3D4 E5F60718 90AB12CD 34EF5678", rows[0]);
        Assert.Equal("01234567 89ABCDEF 11223344 55667788", rows[1]);

        var shortRows = PairingDisplay.FormatFingerprintRows("ab cd:ef-012345");
        Assert.Single(shortRows);
        Assert.Equal("ABCDEF01 2345", shortRows[0]);

        Assert.Empty(PairingDisplay.FormatFingerprintRows("   "));
    }

    [Fact]
    public void PairingDisplay_ShortFingerprintTruncatesOverEightHexChars()
    {
        Assert.Equal("A1B2C3D4...", PairingDisplay.ShortFingerprint("a1b2c3d4e5f60718"));
        Assert.Equal("A1B2C3D4", PairingDisplay.ShortFingerprint("a1b2c3d4"));
        Assert.Equal("ABCD", PairingDisplay.ShortFingerprint("ab:cd"));
        Assert.Equal(string.Empty, PairingDisplay.ShortFingerprint(""));
    }

    [Theory]
    [InlineData("123456", "123456")]
    [InlineData("123 456", "123456")]
    [InlineData(" 123-456 ", "123456")]
    [InlineData("00-01 02", "000102")]
    public void PairingDisplay_NormalizePairingCodeAcceptsSixAsciiDigits(string raw, string expected)
    {
        var result = PairingDisplay.NormalizePairingCode(raw);
        Assert.True(result.IsSuccess);
        Assert.Equal(expected, result.Value);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("12345")]
    [InlineData("1234567")]
    [InlineData("12345a")]
    [InlineData("١٢٣٤٥٦")]
    public void PairingDisplay_NormalizePairingCodeRejectsInvalidInput(string? raw)
    {
        var result = PairingDisplay.NormalizePairingCode(raw);
        Assert.False(result.IsSuccess);
        Assert.Equal("INVALID_PAIRING_CODE", result.ErrorCode);
        Assert.Equal("Enter the six-digit code shown on the host.", result.ErrorMessage);
    }

    [Fact]
    public void PairingDisplay_FormatPairingCodeDisplaySplitsSixDigits()
    {
        Assert.Equal("123 456", PairingDisplay.FormatPairingCodeDisplay("123456"));
        Assert.Equal("123 456", PairingDisplay.FormatPairingCodeDisplay("123-456"));
        Assert.Equal("123", PairingDisplay.FormatPairingCodeDisplay("123"));
        Assert.Equal(string.Empty, PairingDisplay.FormatPairingCodeDisplay("  "));
    }

    [Theory]
    [InlineData("", "")]
    [InlineData("12", "12")]
    [InlineData("123", "123")]
    [InlineData("1234", "123 4")]
    [InlineData("123456", "123 456")]
    [InlineData("12a3-45b678", "123 456")]
    public void PairingDisplay_FormatPartialPairingCodeAutoInsertsSpaceAfterThreeDigits(string raw, string expected)
    {
        Assert.Equal(expected, PairingDisplay.FormatPartialPairingCode(raw));
    }
}
