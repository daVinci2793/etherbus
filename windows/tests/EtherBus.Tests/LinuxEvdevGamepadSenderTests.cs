using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using EtherBus.Core;
using EtherBus.Service.Hub;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace EtherBus.Tests;

public sealed class LinuxEvdevGamepadSenderTests
{
    [Fact]
    public void EvdevCapabilityClassifier_EnforcesAntiLoopbackAndBluetoothUhidProvenance()
    {
        // Local /dev/uinput virtual pad (even spoofing BUS_USB) must ALWAYS be excluded.
        Assert.True(EvdevCapabilityClassifier.IsExcludedVirtualOrLoopback(
            "/sys/devices/virtual/input/input12",
            EvdevCapabilityClassifier.BusUsb,
            "Microsoft X-Box 360 pad",
            null));

        // Imported USB/IP virtual device on role=both node must be excluded.
        Assert.True(EvdevCapabilityClassifier.IsExcludedVirtualOrLoopback(
            "/sys/devices/platform/vhci_hcd.0/usb3/3-1/3-1:1.0/input/input14",
            EvdevCapabilityClassifier.BusUsb,
            "8BitDo Wired",
            null));

        // Unverified userspace UHID fake (non-BT bus or missing BT MAC) must fail closed.
        Assert.True(EvdevCapabilityClassifier.IsExcludedVirtualOrLoopback(
            "/sys/devices/virtual/misc/uhid/0003:045E:028E.0001/input/input15",
            EvdevCapabilityClassifier.BusUsb,
            "Fake UHID",
            null));
        Assert.True(EvdevCapabilityClassifier.IsExcludedVirtualOrLoopback(
            "/sys/devices/virtual/misc/uhid/0005:054C:0CE6.0002/input/input16",
            EvdevCapabilityClassifier.BusBluetooth,
            "Fake UHID No MAC",
            "not-a-mac"));

        // Verified BlueZ BLE HOGP controller under uhid with BUS_BLUETOOTH + valid MAC is allowed.
        Assert.False(EvdevCapabilityClassifier.IsExcludedVirtualOrLoopback(
            "/sys/devices/virtual/misc/uhid/0005:054C:0CE6.0003/input/input17",
            EvdevCapabilityClassifier.BusBluetooth,
            "DualSense Wireless Controller",
            "00:11:22:33:44:55"));

        // Physical USB gamepad under PCI/platform xHCI is allowed.
        const string piUsbPath = "/sys/devices/platform/scb/fd500000.pcie/pci0000:00/0000:00:00.0/0000:01:00.0/usb1/1-1/1-1.2/1-1.2:1.0/input/input5";
        Assert.False(EvdevCapabilityClassifier.IsExcludedVirtualOrLoopback(
            piUsbPath,
            EvdevCapabilityClassifier.BusUsb,
            "8BitDo Ultimate 2C",
            "EB-TEST-0001"));
        Assert.Equal("1-1.2", LinuxEvdevEnumerator.ExtractUsbBusId(piUsbPath));
    }

    [Fact]
    public void EvdevCapabilityClassifier_AcceptsDigitalOnlyAndRejectsAccelerometersAndKeyboards()
    {
        byte[] evKeyOnly = new byte[8];
        evKeyOnly[0] |= 1 << EvdevCapabilityClassifier.EvKey;

        byte[] gamepadKeys = new byte[96];
        gamepadKeys[EvdevCapabilityClassifier.BtnSouth >> 3] |= 1 << (EvdevCapabilityClassifier.BtnSouth & 7);

        byte[] emptyProps = new byte[8];
        byte[] accelProps = new byte[8];
        accelProps[0] |= 1 << EvdevCapabilityClassifier.InputPropAccelerometer;

        // Digital-only retro USB pad (EV_KEY + BTN_SOUTH, no EV_ABS) is valid per Linux gamepad.html.
        Assert.True(EvdevCapabilityClassifier.IsPhysicalGamepad(evKeyOnly, gamepadKeys, emptyProps));

        // Accelerometer IMU sub-node (DualSense motion) is rejected even if bits overlap.
        Assert.False(EvdevCapabilityClassifier.IsPhysicalGamepad(evKeyOnly, gamepadKeys, accelProps));

        // Standard keyboard (no BTN_SOUTH) is rejected.
        byte[] keyboardKeys = new byte[96];
        keyboardKeys[28 >> 3] |= 1 << (28 & 7); // KEY_ENTER
        Assert.False(EvdevCapabilityClassifier.IsPhysicalGamepad(evKeyOnly, keyboardKeys, emptyProps));
    }

    [Fact]
    public void LinuxEvdevGamepadMapper_NormalizesUnsignedAxesInvertsYAndRecoversFromSynDropped()
    {
        // DualSense-style unsigned 0..255 sticks & HAT2 triggers
        var cals = new Dictionary<ushort, EvdevAxisCalibration>
        {
            [EvdevCapabilityClassifier.AbsX] = new(0, 255),
            [EvdevCapabilityClassifier.AbsY] = new(0, 255),
            [EvdevCapabilityClassifier.AbsRx] = new(0, 255),
            [EvdevCapabilityClassifier.AbsRy] = new(0, 255),
            [EvdevCapabilityClassifier.AbsHat2Y] = new(0, 255),
            [EvdevCapabilityClassifier.AbsHat2X] = new(0, 255),
            [EvdevCapabilityClassifier.AbsHat0X] = new(-1, 1),
            [EvdevCapabilityClassifier.AbsHat0Y] = new(-1, 1)
        };

        var mapper = new LinuxEvdevGamepadMapper(cals);

        // Push stick full UP (raw ABS_Y = 0 in Linux top-down) -> must invert to +32767 in XInput bottom-up.
        Assert.Null(mapper.ApplyEvent(EvdevCapabilityClassifier.EvAbs, EvdevCapabilityClassifier.AbsY, 0));
        Assert.Null(mapper.ApplyEvent(EvdevCapabilityClassifier.EvAbs, EvdevCapabilityClassifier.AbsX, 255));
        Assert.Null(mapper.ApplyEvent(EvdevCapabilityClassifier.EvAbs, EvdevCapabilityClassifier.AbsHat2Y, 255));
        Assert.Null(mapper.ApplyEvent(EvdevCapabilityClassifier.EvKey, EvdevCapabilityClassifier.BtnSouth, 1));
        Assert.Null(mapper.ApplyEvent(EvdevCapabilityClassifier.EvAbs, EvdevCapabilityClassifier.AbsHat0Y, -1));

        var state = mapper.ApplyEvent(EvdevCapabilityClassifier.EvSyn, EvdevCapabilityClassifier.SynReport, 0);
        Assert.NotNull(state);
        Assert.Equal(short.MaxValue, state.LeftStickY);
        Assert.Equal(short.MaxValue, state.LeftStickX);
        Assert.Equal(255, state.LeftTrigger);
        Assert.Equal(0x1001u, state.Buttons); // A (0x0001) | D-pad Up (0x1000)

        // Simulate kernel ring-buffer overflow (SYN_DROPPED) -> mapper must ignore partial events until resynced.
        Assert.Null(mapper.ApplyEvent(EvdevCapabilityClassifier.EvSyn, EvdevCapabilityClassifier.SynDropped, 0));
        Assert.True(mapper.NeedsResync);
        Assert.Null(mapper.ApplyEvent(EvdevCapabilityClassifier.EvKey, EvdevCapabilityClassifier.BtnEast, 1));
        Assert.Null(mapper.ApplyEvent(EvdevCapabilityClassifier.EvSyn, EvdevCapabilityClassifier.SynReport, 0));

        // Full EVIOCGKEY + EVIOCGABS resync clears NeedsResync and adopts exact kernel state.
        byte[] activeKeys = new byte[96];
        activeKeys[EvdevCapabilityClassifier.BtnEast >> 3] |= 1 << (EvdevCapabilityClassifier.BtnEast & 7);
        var resynced = mapper.SynchronizeFromKernelSnapshot(
            activeKeys,
            new Dictionary<ushort, int> { [EvdevCapabilityClassifier.AbsY] = 255 }); // Full DOWN -> -32768 (or -32767)
        Assert.False(mapper.NeedsResync);
        Assert.Equal(0x0002u, resynced.Buttons); // Only B held; stale A cleared.
        Assert.True(resynced.LeftStickY <= -32767);
    }

    [Fact]
    public void GamepadLeaseEngine_EnforcesMultiPcBusyExpiryRevocationAndSerialDisambiguation()
    {
        byte[] keyA = RandomNumberGenerator.GetBytes(32);
        byte[] keyB = RandomNumberGenerator.GetBytes(32);
        string reqJsonA = JsonSerializer.Serialize(new
        {
            targetIp = "192.0.2.10",
            udpPort = 3245,
            keyBase64 = Convert.ToBase64String(keyA),
            configHash = "hash-a",
            leaseTtlMs = 20_000,
            bindings = new[]
            {
                new { slotIndex = 1, hardwareId = "2dc8:3106", serial = (string?)"SER-1", label = "P1", profile = "Xbox360" },
                new { slotIndex = 2, hardwareId = "2dc8:3106", serial = (string?)null, label = "P2", profile = "Xbox360" }
            }
        });

        var parsedA = GamepadLeaseEngine.ParseSetGamepadSlotsPayload(reqJsonA);
        Assert.True(parsedA.IsSuccess, parsedA.ErrorMessage);

        var applied = GamepadLeaseEngine.ApplyLease(GamepadLeaseSnapshot.Empty, null, "pc-a", "192.0.2.10", parsedA.Value!, nowMs: 1_000);
        Assert.True(applied.IsSuccess);
        Assert.Equal(GamepadLeaseApplyAction.Reconfigure, applied.Value!.Action);

        // Same client + same configHash -> NOOP_RENEW extends expiry without reconfiguring.
        var renewed = GamepadLeaseEngine.ApplyLease(applied.Value.NextSnapshot, applied.Value.ActiveKey, "pc-a", "192.0.2.10", parsedA.Value!, nowMs: 10_000);
        Assert.True(renewed.IsSuccess);
        Assert.Equal(GamepadLeaseApplyAction.NoopRenew, renewed.Value!.Action);
        Assert.Equal(30_000, renewed.Value.NextSnapshot.LeaseExpiresAtMs);

        // Different paired client while lease is active -> LEASE_BUSY.
        var parsedB = GamepadLeaseEngine.ParseSetGamepadSlotsPayload(JsonSerializer.Serialize(new
        {
            udpPort = 3245,
            keyBase64 = Convert.ToBase64String(keyB),
            configHash = "hash-b",
            leaseTtlMs = 20_000,
            bindings = new[] { new { slotIndex = 1, hardwareId = "2dc8:3106", label = "P1" } }
        }));
        var contended = GamepadLeaseEngine.ApplyLease(renewed.Value.NextSnapshot, renewed.Value.ActiveKey, "pc-b", "192.0.2.20", parsedB.Value!, nowMs: 15_000);
        Assert.False(contended.IsSuccess);
        Assert.Equal("LEASE_BUSY", contended.ErrorCode);

        // Expiry at monotonic deadline allows takeover cleanly.
        var exp = GamepadLeaseEngine.TickExpiry(renewed.Value.NextSnapshot, nowMs: 30_000);
        Assert.True(exp.Expired);
        Assert.Equal(GamepadLeaseStatus.Expired, exp.NextSnapshot.Status);
        var takeover = GamepadLeaseEngine.ApplyLease(exp.NextSnapshot, null, "pc-b", "192.0.2.20", parsedB.Value!, nowMs: 30_001);
        Assert.True(takeover.IsSuccess);
        Assert.Equal("pc-b", takeover.Value!.NextSnapshot.OwnerClientId);

        // Serial-aware disambiguation: 3 identical VID:PID devices -> slot 1 matches SER-1, slot 2 fails closed (Ambiguous).
        var devs = new List<PhysicalGamepadDescriptor>
        {
            MakeGamepad("event1", "2dc8:3106", "SER-1"),
            MakeGamepad("event2", "2dc8:3106", null),
            MakeGamepad("event3", "2dc8:3106", null)
        };
        var match = GamepadLeaseEngine.MatchControllers(parsedA.Value!.Bindings, devs);
        Assert.Single(match.MatchedBySlot);
        Assert.Equal("event1", match.MatchedBySlot[1].DeviceKey);
        Assert.Contains(2, match.AmbiguousSlots);
    }

    [Fact]
    public void GamepadSlotEditor_PreservesDistinctSerialsAndBluetoothTagsFromDiscoveredGamepads()
    {
        var host = new DiscoveredHost(
            "192.0.2.50",
            2.5,
            [],
            DateTimeOffset.UtcNow,
            Gamepads:
            [
                new RemoteGamepadDevice("192.0.2.50", "event5", "054c", "0ce6", "DualSense", "00:11:22:33:44:55", "bluetooth", true),
                new RemoteGamepadDevice("192.0.2.50", "event6", "054c", "0ce6", "DualSense", "00:11:22:33:44:66", "bluetooth", true)
            ]);

        var options = GamepadSlotEditor.BuildControllerOptions([host], null, null);
        Assert.Equal(2, options.Count);
        Assert.Contains(options, o => o.Serial == "00:11:22:33:44:55" && o.Display.Contains("[BT]", StringComparison.Ordinal));
        Assert.Contains(options, o => o.Serial == "00:11:22:33:44:66" && o.Display.Contains("#00:11:22:33:44:66", StringComparison.Ordinal));

        var slot = new GamepadSlotConfig(1, "Player 1");
        var updated = GamepadSlotEditor.ApplyControllerSelection(slot, options[1], false, null, null);
        Assert.Equal("054c:0ce6", updated.BoundHardwareId);
        Assert.Equal("00:11:22:33:44:66", updated.BoundSerial);
    }

    [Fact]
    public async Task LinuxEvdevGamepadSenderWorker_StreamsInputAppliesRumbleAndStopsOnRevoke()
    {
        using var receiver = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        int rxPort = ((IPEndPoint)receiver.Client.LocalEndPoint!).Port;
        byte[] sharedKey = RandomNumberGenerator.GetBytes(32);

        var pad = MakeGamepad("event5", "2dc8:3106", "SER-42");
        var fakeEnum = new FakeEvdevEnumerator([pad]);
        var fakeSession = new FakeEvdevStreamSession(pad.DevicePath);
        var fakeAdapter = new FakeEvdevStreamAdapter(fakeSession);

        var worker = new LinuxEvdevGamepadSenderWorker(
            NullLogger<LinuxEvdevGamepadSenderWorker>.Instance,
            fakeEnum,
            fakeAdapter);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await worker.StartAsync(cts.Token);
        try
        {
            string payload = JsonSerializer.Serialize(new
            {
                targetIp = "127.0.0.1",
                udpPort = rxPort,
                keyBase64 = Convert.ToBase64String(sharedKey),
                configHash = "cfg-live",
                leaseTtlMs = 30_000,
                bindings = new[]
                {
                    new { slotIndex = 1, hardwareId = "2dc8:3106", serial = "SER-42", label = "P1", profile = "Xbox360" }
                }
            });

            var res = worker.ApplySetGamepadSlots("client-1", "127.0.0.1", payload, _ => true);
            Assert.True(res.IsSuccess, res.ErrorMessage);
            Assert.True(worker.IsUsbDeviceClaimedByGamepadLease("2dc8:3106", "SER-42"));

            // Enqueue button A + stick right + SYN_REPORT and verify authenticated 56-byte EBGP frame arrives.
            fakeSession.Enqueue(
                new EvdevRawEvent(EvdevCapabilityClassifier.EvKey, EvdevCapabilityClassifier.BtnSouth, 1),
                new EvdevRawEvent(EvdevCapabilityClassifier.EvAbs, EvdevCapabilityClassifier.AbsX, 32767),
                new EvdevRawEvent(EvdevCapabilityClassifier.EvSyn, EvdevCapabilityClassifier.SynReport, 0));

            GamepadUdpInputFrame? sawPressed = null;
            IPEndPoint? senderEndpoint = null;
            for (int i = 0; i < 20; i++)
            {
                var pkt = await receiver.ReceiveAsync(cts.Token);
                senderEndpoint = pkt.RemoteEndPoint;
                var dec = GamepadUdpCodec.DecodeInputFrame(pkt.Buffer, sharedKey);
                Assert.True(dec.IsSuccess, dec.ErrorMessage);
                if (dec.Value!.State.Buttons == 0x0001u && dec.Value.State.LeftStickX == 32767)
                {
                    sawPressed = dec.Value;
                    break;
                }
            }
            Assert.NotNull(sawPressed);
            Assert.NotNull(senderEndpoint);

            // Send authenticated 36-byte EBRB rumble frame stamped with the stream's active SessionEpoch.
            ulong activeEpoch = sawPressed.SessionEpoch;
            byte[] wrongEpochRumble = GamepadUdpCodec.EncodeRumbleFrame(
                new GamepadUdpRumbleFrame(1, LargeMotor: 99, SmallMotor: 99, SessionEpoch: activeEpoch ^ 1, SequenceNumber: 1),
                sharedKey).Value!;
            await receiver.SendAsync(wrongEpochRumble, senderEndpoint!, cts.Token);

            byte[] rumbleBytes = GamepadUdpCodec.EncodeRumbleFrame(
                new GamepadUdpRumbleFrame(1, LargeMotor: 200, SmallMotor: 100, SessionEpoch: activeEpoch, SequenceNumber: 1),
                sharedKey).Value!;
            await receiver.SendAsync(rumbleBytes, senderEndpoint!, cts.Token);

            // Also send stale sequence 1 -> must be ignored.
            await receiver.SendAsync(rumbleBytes, senderEndpoint!, cts.Token);

            var deadline = DateTime.UtcNow.AddSeconds(3);
            while (DateTime.UtcNow < deadline && fakeSession.RumbleHistory.IsEmpty)
            {
                await Task.Delay(25, cts.Token);
            }

            Assert.DoesNotContain((99, 99), fakeSession.RumbleHistory);
            Assert.Contains((200, 100), fakeSession.RumbleHistory);

            // Revoke peer using different letter case (OrdinalIgnoreCase) -> stream must stop, zero rumble, send Disconnect.
            worker.RevokePeer("CLIENT-1");
            Assert.False(worker.IsUsbDeviceClaimedByGamepadLease("2dc8:3106", "SER-42"));

            bool sawDisconnect = false;
            for (int i = 0; i < 30; i++)
            {
                using var rxCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
                rxCts.CancelAfter(TimeSpan.FromSeconds(2));
                var pkt = await receiver.ReceiveAsync(rxCts.Token);
                var dec = GamepadUdpCodec.DecodeInputFrame(pkt.Buffer, sharedKey);
                if (dec.IsSuccess && dec.Value!.MessageType == GamepadUdpMessageType.Disconnect)
                {
                    sawDisconnect = true;
                    break;
                }
            }
            Assert.True(sawDisconnect);
            Assert.Contains((0, 0), fakeSession.RumbleHistory);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    private static PhysicalGamepadDescriptor MakeGamepad(string key, string hwid, string? serial) =>
        new(
            DevicePath: $"/dev/input/{key}",
            DeviceKey: key,
            HardwareId: hwid,
            Name: "Test Controller",
            SerialNumber: serial,
            Transport: PhysicalGamepadTransport.Usb,
            SupportsRumble: true,
            UsbBusId: "1-1.2",
            AxisCalibrations: new Dictionary<ushort, EvdevAxisCalibration>
            {
                [EvdevCapabilityClassifier.AbsX] = new(-32768, 32767),
                [EvdevCapabilityClassifier.AbsY] = new(-32768, 32767),
                [EvdevCapabilityClassifier.AbsZ] = new(0, 255),
                [EvdevCapabilityClassifier.AbsRz] = new(0, 255)
            });

    private sealed class FakeEvdevEnumerator(IReadOnlyList<PhysicalGamepadDescriptor> pads) : ILinuxEvdevEnumerator
    {
        public IReadOnlyList<PhysicalGamepadDescriptor> EnumerateGamepads() => pads;
    }

    private sealed class FakeEvdevStreamAdapter(FakeEvdevStreamSession session) : ILinuxEvdevStreamAdapter
    {
        public Result<ILinuxEvdevStreamSession> Open(PhysicalGamepadDescriptor descriptor) => Result<ILinuxEvdevStreamSession>.Ok(session);
    }

    private sealed class FakeEvdevStreamSession(string path) : ILinuxEvdevStreamSession
    {
        private readonly ConcurrentQueue<EvdevRawEvent> _queue = new();
        public ConcurrentQueue<(int Large, int Small)> RumbleHistory { get; } = new();
        public string DevicePath { get; } = path;
        public bool SupportsRumble => true;

        public void Enqueue(params EvdevRawEvent[] events)
        {
            foreach (var e in events)
            {
                _queue.Enqueue(e);
            }
        }

        public EvdevKernelSnapshot ReadKernelSnapshot(IReadOnlyCollection<ushort> axisCodes) =>
            new(new byte[96], new Dictionary<ushort, int>());

        public int PollAndReadEvents(Span<EvdevRawEvent> destination, int timeoutMs)
        {
            int count = 0;
            while (count < destination.Length && _queue.TryDequeue(out var ev))
            {
                destination[count++] = ev;
            }
            if (count == 0)
            {
                Thread.Sleep(Math.Min(timeoutMs, 10));
            }
            return count;
        }

        public bool ApplyRumble(byte largeMotor, byte smallMotor)
        {
            RumbleHistory.Enqueue((largeMotor, smallMotor));
            return true;
        }

        public void Dispose() { }
    }
}
