using System.Security.Cryptography;
using EtherBus.Core;
using EtherBus.Service.Gamepads;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace EtherBus.Tests;

public class GamepadSlotTests
{
    private static byte[] CreateTestKey() => RandomNumberGenerator.GetBytes(32);

    public enum TestAxis { X, Y, Rx, Ry, Z, Rz }
    public enum TestButtons : uint { None = 0 }
    public enum TestHat { None = 8, North = 0, NorthEast, East, SouthEast, South, SouthWest, West, NorthWest }

    public struct TestHidState
    {
        public Dictionary<TestAxis, float> Axes;
        public TestButtons Buttons;
        public TestHat Hat;
    }

    public sealed class TestController : IDisposable
    {
        public TestHidState LastState { get; private set; }
        public bool Disposed { get; private set; }
        public void SubmitState(in TestHidState state) => LastState = state;
        public void Dispose() => Disposed = true;
    }

    [Fact]
    public void HidMaestro_CachedWriterMapsExtremesButtonsAndNeutralHat()
    {
        using var controller = new TestController();
        var write = HidMaestroStateWriter.Create(controller, typeof(TestHidState), typeof(TestAxis), typeof(TestButtons), typeof(TestHat));
        write(new GamepadInputState(0x9501, 0, 255, short.MinValue, short.MaxValue, short.MaxValue, short.MinValue));
        Assert.Equal(0f, controller.LastState.Axes[TestAxis.X]);
        Assert.Equal(0f, controller.LastState.Axes[TestAxis.Y]);
        Assert.Equal(1f, controller.LastState.Axes[TestAxis.Rx]);
        Assert.Equal(1f, controller.LastState.Axes[TestAxis.Ry]);
        Assert.Equal(0f, controller.LastState.Axes[TestAxis.Z]);
        Assert.Equal(1f, controller.LastState.Axes[TestAxis.Rz]);
        Assert.Equal(1537u, (uint)controller.LastState.Buttons);
        Assert.Equal(TestHat.NorthEast, controller.LastState.Hat);
        write(GamepadInputState.Neutral);
        Assert.Equal(TestHat.None, controller.LastState.Hat);
        write(GamepadInputState.Neutral with { Buttons = 0x3000 });
        Assert.Equal(TestHat.None, controller.LastState.Hat);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Backends_UnmountWaitsForInFlightReport_AndRejectsUseAfterDispose(bool linux)
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var unmountStarted = new ManualResetEventSlim();
        int disposed = 0;
        int reports = 0;
        void Write()
        {
            Interlocked.Increment(ref reports);
            entered.Set();
            if (!release.Wait(TimeSpan.FromSeconds(5)))
            {
                throw new TimeoutException();
            }

            Assert.Equal(0, Volatile.Read(ref disposed));
        }

        IVirtualGamepadBackend backend;
        using var controller = new TestController();
        if (linux)
        {
            var adapter = new LinuxUinputBackend(NullLogger<LinuxUinputBackend>.Instance, (_, _, _, _) => Write());
            adapter.RegisterMountedDevice(1, new LinuxUinputBackend.UinputDeviceHandle(42, _ =>
            {
                Interlocked.Increment(ref disposed);
                return true;
            }));
            backend = adapter;
        }
        else
        {
            var adapter = new HidMaestroBackend(NullLogger<HidMaestroBackend>.Instance);
            adapter.RegisterMountedController(1, controller, _ => Write());
            backend = adapter;
        }

        await using (backend)
        {
            var push = Task.Run(async () => await backend.PushStateAsync(1, GamepadInputState.Neutral, CancellationToken.None));
            Task<Result<bool>>? unmount = null;
            try
            {
                Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
                unmount = Task.Run(async () =>
                {
                    unmountStarted.Set();
                    return await backend.UnmountSlotAsync(1, CancellationToken.None);
                });
                Assert.True(unmountStarted.Wait(TimeSpan.FromSeconds(5)));
                Assert.NotSame(unmount, await Task.WhenAny(unmount, Task.Delay(100)));
                Assert.False(controller.Disposed);
                Assert.Equal(0, Volatile.Read(ref disposed));
            }
            finally
            {
                release.Set();
                await push;
                if (unmount is not null)
                {
                    Assert.True((await unmount).IsSuccess);
                }
            }

            int previousReports = reports;
            await backend.PushStateAsync(1, GamepadInputState.Neutral, CancellationToken.None);
            Assert.Equal(previousReports, reports);
            if (linux)
            {
                Assert.Equal(1, disposed);
            }
            else
            {
                Assert.True(controller.Disposed);
            }
        }
        Assert.Equal("BACKEND_DISPOSED", (await backend.MountSlotAsync(new GamepadSlotConfig(1, "P1"), CancellationToken.None)).ErrorCode);
    }

    [Fact]
    public void GamepadSlotWorker_SharedKeyPersistsAndRejectsCorruptKey()
    {
        string statePath = Path.Combine(Path.GetTempPath(), $"etherbus-key-test-{Guid.NewGuid():N}", "state.json");
        try
        {
            byte[] first = GamepadSlotWorker.LoadOrCreateSharedKey(statePath);
            byte[] second = GamepadSlotWorker.LoadOrCreateSharedKey(statePath);

            Assert.Equal(32, first.Length);
            Assert.Equal(first, second);

            File.WriteAllBytes(Path.Combine(Path.GetDirectoryName(statePath)!, "gamepad.key"), new byte[31]);
            Assert.Throws<InvalidDataException>(() => GamepadSlotWorker.LoadOrCreateSharedKey(statePath));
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
    public void GamepadUdpCodec_InputFrame_RoundTripsAndRejectsTampering()
    {
        byte[] key = CreateTestKey();
        var state = new GamepadInputState(Buttons: 0x1001, LeftTrigger: 200, RightTrigger: 255, LeftStickX: -12000, LeftStickY: 32000, RightStickX: 4000, RightStickY: -500);
        var frame = new GamepadUdpInputFrame(GamepadUdpMessageType.State, SlotIndex: 1, SessionEpoch: 99, SequenceNumber: 7, State: state);

        var enc = GamepadUdpCodec.EncodeInputFrame(frame, key);
        Assert.True(enc.IsSuccess);
        Assert.Equal(GamepadUdpCodec.InputFrameLength, enc.Value!.Length);

        var dec = GamepadUdpCodec.DecodeInputFrame(enc.Value!, key);
        Assert.True(dec.IsSuccess);
        Assert.Equal(frame, dec.Value);

        // Tamper 1 bit in payload -> must fail HMAC verification
        byte[] tampered = (byte[])enc.Value!.Clone();
        tampered[20] ^= 0x01;
        var bad = GamepadUdpCodec.DecodeInputFrame(tampered, key);
        Assert.False(bad.IsSuccess);
        Assert.Equal("AUTH_FAILED", bad.ErrorCode);

        // Wrong key -> must fail HMAC verification
        byte[] wrongKey = CreateTestKey();
        Assert.Equal("AUTH_FAILED", GamepadUdpCodec.DecodeInputFrame(enc.Value!, wrongKey).ErrorCode);
    }

    [Fact]
    public void GamepadUdpCodec_RumbleFrame_RoundTripsAndAuthenticates()
    {
        byte[] key = CreateTestKey();
        var rumble = new GamepadUdpRumbleFrame(SlotIndex: 2, LargeMotor: 180, SmallMotor: 90, SessionEpoch: 42, SequenceNumber: 3);

        var enc = GamepadUdpCodec.EncodeRumbleFrame(rumble, key);
        Assert.True(enc.IsSuccess);
        Assert.Equal(GamepadUdpCodec.RumbleFrameLength, enc.Value!.Length);

        var dec = GamepadUdpCodec.DecodeRumbleFrame(enc.Value!, key);
        Assert.True(dec.IsSuccess);
        Assert.Equal(rumble, dec.Value);
    }

    [Fact]
    public void GamepadSlotRouter_ValidatesConstraintsAndRejectsDuplicateBindings()
    {
        var valid = GamepadSlotRouter.ValidateSlotSet([
            new GamepadSlotConfig(1, "Player 1", VirtualGamepadProfile.Xbox360, "192.0.2.10", "2DC8:310B"),
            new GamepadSlotConfig(2, "Player 2", VirtualGamepadProfile.Xbox360, "192.0.2.10", "2DC8:3106")
        ]);
        Assert.True(valid.IsSuccess);
        Assert.Equal("2dc8:310b", valid.Value![0].BoundHardwareId);

        // Duplicate binding across two slots must fail
        var dupBinding = GamepadSlotRouter.ValidateSlotSet([
            new GamepadSlotConfig(1, "P1", VirtualGamepadProfile.Xbox360, "192.0.2.10", "2dc8:310b"),
            new GamepadSlotConfig(2, "P2", VirtualGamepadProfile.Xbox360, "192.0.2.10", "2dc8:310b")
        ]);
        Assert.False(dupBinding.IsSuccess);
        Assert.Equal("DUPLICATE_BINDING", dupBinding.ErrorCode);

        // Out-of-bounds dead-man timeout must fail
        Assert.False(GamepadValidation.ValidateSlotConfig(new GamepadSlotConfig(1, "P1", DeadManTimeoutMs: 50)).IsSuccess);
        Assert.False(GamepadValidation.ValidateSlotConfig(new GamepadSlotConfig(5, "P5")).IsSuccess);
    }

    [Fact]
    public void GamepadSlotRouter_EnforcesReplayWindow_DisconnectNeutralize_AndDeadManTimeout()
    {
        var router = new GamepadSlotRouter();
        router.RegisterMountedSlot(new GamepadSlotConfig(1, "P1", DeadManTimeoutMs: 500), observedOsSlotIndex: 0);

        var t0 = DateTimeOffset.UtcNow;
        var activeState = new GamepadInputState(0x0010, 0, 255, 32767, 0, 0, 0);

        // First packet accepted -> Active
        var d1 = router.ApplyFrame(new GamepadUdpInputFrame(GamepadUdpMessageType.State, 1, 100, 1, activeState), t0, TimeSpan.Zero);
        Assert.True(d1.Accepted);
        Assert.Equal(GamepadSlotState.Active, d1.UpdatedStatus.State);
        Assert.Equal(activeState, d1.StateToEmit);

        // Replay (same epoch, seq <= 1) -> rejected
        var replay = router.ApplyFrame(new GamepadUdpInputFrame(GamepadUdpMessageType.State, 1, 100, 1, activeState), t0.AddMilliseconds(50), TimeSpan.FromMilliseconds(50));
        Assert.False(replay.Accepted);
        Assert.Equal("REPLAY_OR_OUT_OF_ORDER", replay.DropReason);

        // Dead-man timeout after 501 ms -> slot transitions to Disconnected
        Assert.Empty(router.EvaluateDeadManTimeouts(TimeSpan.FromMilliseconds(400)));
        var timedOut = router.EvaluateDeadManTimeouts(TimeSpan.FromMilliseconds(501));
        Assert.Equal([1], timedOut);
        Assert.Equal(GamepadSlotState.Disconnected, router.GetStatuses()[0].State);

        // Explicit disconnect neutralizes state and zeroes rumble
        var d2 = router.ApplyFrame(new GamepadUdpInputFrame(GamepadUdpMessageType.Disconnect, 1, 100, 2, activeState), t0.AddMilliseconds(600), TimeSpan.FromMilliseconds(600));
        Assert.True(d2.Accepted);
        Assert.Equal(GamepadInputState.Neutral, d2.StateToEmit);
        Assert.True(d2.ZeroRumble);

        // ClearSlots removes all mounted slots cleanly (preventing stale slot snap-back on shrink/0)
        router.ClearSlots();
        Assert.Empty(router.GetStatuses());
    }

    [Fact]
    public void Router_RejectsRetiredSessionEpoch_AfterNewEpochOrDisconnect()
    {
        var router = new GamepadSlotRouter();
        router.RegisterMountedSlot(new GamepadSlotConfig(1, "P1"), 0);
        var now = DateTimeOffset.UtcNow;

        Assert.True(router.ApplyFrame(new GamepadUdpInputFrame(GamepadUdpMessageType.State, 1, 100UL, 1, GamepadInputState.Neutral), now, TimeSpan.Zero).Accepted);
        Assert.True(router.ApplyFrame(new GamepadUdpInputFrame(GamepadUdpMessageType.State, 1, 200UL, 1, GamepadInputState.Neutral), now.AddMilliseconds(5), TimeSpan.FromMilliseconds(5)).Accepted);

        // Old epoch 100 is now retired and MUST be rejected even with a higher sequence number
        var replay = router.ApplyFrame(new GamepadUdpInputFrame(GamepadUdpMessageType.State, 1, 100UL, 99, GamepadInputState.Neutral), now.AddMilliseconds(10), TimeSpan.FromMilliseconds(10));
        Assert.False(replay.Accepted);
        Assert.Equal("RETIRED_EPOCH", replay.DropReason);
    }

    [Fact]
    public void Router_ComputesRollingPacketsPerSecond_OverOneSecondWindow()
    {
        var router = new GamepadSlotRouter();
        router.RegisterMountedSlot(new GamepadSlotConfig(1, "P1"), 0);
        var t0 = DateTimeOffset.UtcNow;

        for (uint seq = 1; seq <= 100; seq++)
        {
            router.ApplyFrame(
                new GamepadUdpInputFrame(GamepadUdpMessageType.State, 1, 500UL, seq, GamepadInputState.Neutral),
                t0.AddMilliseconds(seq * 10), TimeSpan.FromMilliseconds(seq * 10));
        }

        // Frame 101 at +1010 ms closes the 1-second rolling window (~100 Hz)
        var res = router.ApplyFrame(
            new GamepadUdpInputFrame(GamepadUdpMessageType.State, 1, 500UL, 101, GamepadInputState.Neutral),
            t0.AddMilliseconds(1010), TimeSpan.FromMilliseconds(1010));
        Assert.True(res.Accepted);
        Assert.True(res.UpdatedStatus.PacketsPerSecond is >= 90.0 and <= 110.0);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(1)]
    public void Router_UsesElapsedTimeWhenUtcJumps(int hours)
    {
        var router = new GamepadSlotRouter();
        router.RegisterMountedSlot(new GamepadSlotConfig(1, "P1", DeadManTimeoutMs: 500), 0);
        var utc = DateTimeOffset.UtcNow;
        router.ApplyFrame(new(GamepadUdpMessageType.State, 1, 42, 1, GamepadInputState.Neutral), utc, TimeSpan.Zero);
        var changed = router.ApplyFrame(new(GamepadUdpMessageType.State, 1, 42, 2, GamepadInputState.Neutral),
            utc.AddHours(hours), TimeSpan.FromSeconds(1));
        Assert.Equal(2, changed.UpdatedStatus.PacketsPerSecond);
        Assert.Equal(utc.AddHours(hours), changed.UpdatedStatus.LastPacketUtc);
        Assert.Empty(router.EvaluateDeadManTimeouts(TimeSpan.FromMilliseconds(1500)));
        Assert.Equal([1], router.EvaluateDeadManTimeouts(TimeSpan.FromMilliseconds(1501)));
    }

    [Fact]
    public void Reconcile_ExcludesAndDetaches_BoundPersistentGamepad_FR006()
    {
        var fav = new SavedFavorite("192.0.2.10", "1-5", "8BitDo Ultimate 2", "2dc8:310b", FavoriteAttachPolicy.Always);
        var live = new[] { new AttachedUsbDevice(1, "192.0.2.10", "1-5", "8BitDo Ultimate 2", "2dc8:310b", DateTimeOffset.UtcNow) };
        var slots = new[] { new GamepadSlotConfig(1, "Purple P1", VirtualGamepadProfile.Xbox360, "192.0.2.10", "2dc8:310b") };

        // Already attached raw port must be detached and NOT re-attached
        var plan = DeviceLifecycleEngine.Reconcile(live, [fav], isStreamActive: true, isPowerSuspended: false, persistentGamepadSlots: slots);
        Assert.Contains(1, plan.PortsToDetach);
        Assert.Empty(plan.FavoritesToAttach);
    }

    [Fact]
    public void HidMaestro_TryParseRumble_DecodesEachSourceLayoutAndRejectsInvalid()
    {
        byte[] xinput = [0x00, 0x08, 0xC8, 0x40, 0x02];
        Assert.True(HidMaestroBackend.TryParseRumble(2, xinput, out byte large, out byte small));
        Assert.Equal((byte)0xC8, large);
        Assert.Equal((byte)0x40, small);

        // Combined LED + vibration flags (0x01 | 0x02) must still decode vibration.
        byte[] xinputCombined = [0x00, 0x0D, 0x90, 0x30, 0x03];
        Assert.True(HidMaestroBackend.TryParseRumble(2, xinputCombined, out large, out small));
        Assert.Equal((byte)0x90, large);
        Assert.Equal((byte)0x30, small);

        // Explicit zero rumble stop with vibration flag (0x02) must decode as (0, 0).
        byte[] xinputStop = [0x00, 0x00, 0x00, 0x00, 0x02];
        Assert.True(HidMaestroBackend.TryParseRumble(2, xinputStop, out large, out small));
        Assert.Equal((byte)0, large);
        Assert.Equal((byte)0, small);

        // WGI LED-only XUSB_SET_STATE probe (flags = 0x01) must NOT be treated as a rumble stop.
        byte[] xinputLedOnly = [0x00, 0x0D, 0x00, 0x00, 0x01];
        Assert.False(HidMaestroBackend.TryParseRumble(2, xinputLedOnly, out _, out _));

        // 4-byte XInput packet missing flags byte must be rejected.
        Assert.False(HidMaestroBackend.TryParseRumble(2, [0x00, 0x08, 0xC8, 0x40], out _, out _));

        byte[] hidOutput = [0x00, 0x08, 0x00, 0xC8, 0x40, 0x00, 0x00, 0x00];
        Assert.True(HidMaestroBackend.TryParseRumble(0, hidOutput, out large, out small));
        Assert.Equal((byte)0xC8, large);
        Assert.Equal((byte)0x40, small);

        Assert.False(HidMaestroBackend.TryParseRumble(2, [0x00, 0x08, 0xC8], out _, out _));
        Assert.False(HidMaestroBackend.TryParseRumble(0, [0x01, 0x02, 0x03, 0x04, 0x05], out _, out _));
        Assert.False(HidMaestroBackend.TryParseRumble(1, hidOutput, out _, out _));
    }

    [Fact]
    public async Task Backends_ReportProfileAwareRumbleSupportAccurately()
    {
        await using var hidMaestro = new HidMaestroBackend(NullLogger<HidMaestroBackend>.Instance);
        Assert.True(hidMaestro.SupportsRumble);
        Assert.True(hidMaestro.SupportsRumbleForProfile(VirtualGamepadProfile.Xbox360));
        Assert.True(hidMaestro.SupportsRumbleForProfile(VirtualGamepadProfile.XboxOne));
        Assert.True(hidMaestro.SupportsRumbleForProfile(VirtualGamepadProfile.DualSense));
        Assert.True(hidMaestro.SupportsRumbleForProfile(VirtualGamepadProfile.SwitchPro));

        await using var linux = new LinuxUinputBackend(NullLogger<LinuxUinputBackend>.Instance);
        Assert.True(linux.SupportsRumble);
        Assert.True(linux.SupportsRumbleForProfile(VirtualGamepadProfile.Xbox360));
        Assert.True(linux.SupportsRumbleForProfile(VirtualGamepadProfile.XboxOne));
        Assert.True(linux.SupportsRumbleForProfile(VirtualGamepadProfile.DualSense));
        Assert.True(linux.SupportsRumbleForProfile(VirtualGamepadProfile.SwitchPro));
    }

    [Fact]
    public void HidMaestroRumbleDecoder_DecodesXboxOneBtDualSenseAndNamedFields()
    {
        // Xbox One/Series UMDF2 (ReportId=0x00) and BT HID (ReportId=0x03):
        // Data is bytes AFTER ReportId: [0]=enableMask (0x02=leftMain, 0x01=rightMain), [1..2]=triggers, [3]=leftMain, [4]=rightMain, [5]=duration
        byte[] xboxOneBoth = [0x03, 0x00, 0x00, 50, 100, 10, 0, 0];
        Assert.True(HidMaestroRumbleDecoder.TryDecodeOutputPacket(VirtualGamepadProfile.XboxOne, 0, 0x00, xboxOneBoth, 0, 0, out byte large, out byte small));
        Assert.Equal((byte)128, large);
        Assert.Equal((byte)255, small);

        // Partial mask (0x02 = leftMain only) preserves existing rightMain motor level
        byte[] xboxOneLeftOnly = [0x02, 0x00, 0x00, 100, 0, 10, 0, 0];
        Assert.True(HidMaestroRumbleDecoder.TryDecodeOutputPacket(VirtualGamepadProfile.XboxOne, 0, 0x03, xboxOneLeftOnly, 128, 255, out large, out small));
        Assert.Equal((byte)255, large);
        Assert.Equal((byte)255, small);

        // Trigger-only updates (0x0C) are ignored regardless of duration so main motors stay intact
        byte[] xboxOneTriggersOnly = [0x0C, 80, 80, 0, 0, 10, 0, 0];
        Assert.False(HidMaestroRumbleDecoder.TryDecodeOutputPacket(VirtualGamepadProfile.XboxOne, 0, 0x03, xboxOneTriggersOnly, 255, 255, out _, out _));
        byte[] xboxOneTriggersZero = [0x0C, 0, 0, 0, 0, 0, 0, 0];
        Assert.False(HidMaestroRumbleDecoder.TryDecodeOutputPacket(VirtualGamepadProfile.XboxOne, 0, 0x03, xboxOneTriggersZero, 255, 255, out _, out _));

        // Duration=0 stops selected main motors cleanly
        byte[] xboxOneStop = [0x03, 0x00, 0x00, 100, 100, 0, 0, 0];
        Assert.True(HidMaestroRumbleDecoder.TryDecodeOutputPacket(VirtualGamepadProfile.XboxOne, 0, 0x03, xboxOneStop, 255, 255, out large, out small));
        Assert.Equal((byte)0, large);
        Assert.Equal((byte)0, small);

        // DualSense USB ReportId=0x02: Data[0]=validFlag0=0x03, Data[2]=rightMotor=0x40, Data[3]=leftMotor=0xC0
        byte[] dsUsb = [0x03, 0x00, 0x40, 0xC0, 0x00];
        Assert.True(HidMaestroRumbleDecoder.TryDecodeOutputPacket(VirtualGamepadProfile.DualSense, 0, 0x02, dsUsb, 0, 0, out large, out small));
        Assert.Equal((byte)0xC0, large);
        Assert.Equal((byte)0x40, small);

        // DualSense USB LED-only packet (validFlag0=0x00) must be ignored
        byte[] dsLedOnly = [0x00, 0x04, 0x00, 0x00, 0x00];
        Assert.False(HidMaestroRumbleDecoder.TryDecodeOutputPacket(VirtualGamepadProfile.DualSense, 0, 0x02, dsLedOnly, 0, 0, out _, out _));

        // DualSense BT ReportId=0x31: Data[1]=validFlag0=0x01, Data[3]=rightMotor=0x22, Data[4]=leftMotor=0x88
        byte[] dsBt = [0x02, 0x01, 0x00, 0x22, 0x88];
        Assert.True(HidMaestroRumbleDecoder.TryDecodeOutputPacket(VirtualGamepadProfile.DualSense, 0, 0x31, dsBt, 0, 0, out large, out small));
        Assert.Equal((byte)0x88, large);
        Assert.Equal((byte)0x22, small);

        // Named fields from HIDMaestro OutputDecoded (DualSense & Switch Pro)
        var switchFields = new Dictionary<string, object> { ["leftMotor"] = (byte)200, ["rightMotor"] = (byte)90 };
        Assert.True(HidMaestroRumbleDecoder.TryDecodeNamedFields(switchFields, out large, out small));
        Assert.Equal((byte)200, large);
        Assert.Equal((byte)90, small);

        var dsDecodedLedOnly = new Dictionary<string, object> { ["validFlag0"] = (byte)0x00, ["leftMotor"] = (byte)0, ["rightMotor"] = (byte)0 };
        Assert.False(HidMaestroRumbleDecoder.TryDecodeNamedFields(dsDecodedLedOnly, out _, out _));

        Assert.True(HidMaestroRumbleDecoder.UsesDecodedOutputEvent(VirtualGamepadProfile.DualSense));
        Assert.True(HidMaestroRumbleDecoder.UsesDecodedOutputEvent(VirtualGamepadProfile.SwitchPro));
        Assert.False(HidMaestroRumbleDecoder.UsesDecodedOutputEvent(VirtualGamepadProfile.Xbox360));
        Assert.False(HidMaestroRumbleDecoder.UsesDecodedOutputEvent(VirtualGamepadProfile.XboxOne));
    }

    [Fact]
    public void UinputForceFeedbackState_HandlesTimingWatchdogRefreshMultiEffectMaxAndEraseStop()
    {
        var ff = new UinputForceFeedbackState();

        // Non-FF_RUMBLE effect types are ignored
        Assert.Null(ff.UploadEffect(0, effectType: 0x51, strongMagnitude: 0xFFFF, weakMagnitude: 0xFFFF));
        Assert.Equal(0, ff.EffectCount);

        // Sustained infinite effect (lengthMs=0) starts immediately and refreshes every 250 ms for Android watchdog
        Assert.Null(ff.UploadEffect(0, UinputForceFeedbackState.FfRumbleType, strongMagnitude: 0x8000, weakMagnitude: 0x4000, lengthMs: 0, delayMs: 0));
        Assert.Equal(new RumbleLevels(0x80, 0x40), ff.HandlePlay(0, repeatCount: 1, now: TimeSpan.Zero));
        Assert.Null(ff.Tick(TimeSpan.FromMilliseconds(200)));
        Assert.Equal(new RumbleLevels(0x80, 0x40), ff.Tick(TimeSpan.FromMilliseconds(250)));

        // Delayed finite effect (delay=50ms, length=100ms, repeat=2 -> active [300ms, 500ms))
        Assert.Null(ff.UploadEffect(1, UinputForceFeedbackState.FfRumbleType, strongMagnitude: 0x2000, weakMagnitude: 0xFF00, lengthMs: 100, delayMs: 50, now: TimeSpan.FromMilliseconds(250)));
        Assert.Null(ff.HandlePlay(1, repeatCount: 2, now: TimeSpan.FromMilliseconds(250)));
        Assert.Equal(20, ff.GetNextPollTimeoutMs(TimeSpan.FromMilliseconds(280), maxWaitMs: 50));
        Assert.Equal(new RumbleLevels(0x80, 0xFF), ff.Tick(TimeSpan.FromMilliseconds(300)));

        // Stopping effect 0 leaves finite effect 1 active until 500ms, then expires cleanly to (0, 0)
        Assert.Equal(new RumbleLevels(0x20, 0xFF), ff.HandlePlay(0, repeatCount: 0, now: TimeSpan.FromMilliseconds(350)));
        Assert.Equal(new RumbleLevels(0, 0), ff.Tick(TimeSpan.FromMilliseconds(500)));

        // Erasing an active effect emits immediate (0, 0) shutoff
        Assert.Equal(new RumbleLevels(0x80, 0x40), ff.HandlePlay(0, repeatCount: 1, now: TimeSpan.FromMilliseconds(600)));
        Assert.Equal(new RumbleLevels(0, 0), ff.EraseEffect(0, now: TimeSpan.FromMilliseconds(610)));
    }

    [Fact]
    public void ComputeSlotSyncHash_IsDeterministic_AndChangesOnAnyMeaningfulMutation()
    {
        byte[] key = [.. Enumerable.Range(1, 32).Select(i => (byte)i)];
        var s1 = new GamepadSlotConfig(1, "Purple P1", VirtualGamepadProfile.Xbox360, "192.0.2.10", "2dc8:310b");
        var s2 = new GamepadSlotConfig(2, "White P2", VirtualGamepadProfile.Xbox360, "192.0.2.10", "2dc8:3106");

        string hA = GamepadSlotRouter.ComputeSlotSyncHash("10.10.10.50", 3245, key, [s1, s2]);
        string hB = GamepadSlotRouter.ComputeSlotSyncHash("10.10.10.50", 3245, key, [s2, s1]); // order-independent
        string hLabelChanged = GamepadSlotRouter.ComputeSlotSyncHash("10.10.10.50", 3245, key, [s1 with { Label = "Player 1" }, s2]);
        string hProfileChanged = GamepadSlotRouter.ComputeSlotSyncHash("10.10.10.50", 3245, key, [s1 with { Profile = VirtualGamepadProfile.DualSense }, s2]);

        Assert.Equal(hA, hB);
        Assert.NotEqual(hA, hLabelChanged);
        Assert.NotEqual(hA, hProfileChanged);
    }

    [Fact]
    public void DeviceLifecycleEngine_ExcludesPersistentSlotDevicesFromRawUsbIpAttach()
    {
        var fav = new SavedFavorite("192.0.2.10", "1-96", "Ultimate 2", "2dc8:310b", FavoriteAttachPolicy.Always);
        var slots = new[] { new GamepadSlotConfig(1, "Player 1", VirtualGamepadProfile.Xbox360, "192.0.2.10", "2dc8:310b") };

        var plan = DeviceLifecycleEngine.Reconcile(
            [],
            [fav],
            isStreamActive: true,
            isPowerSuspended: false,
            persistentGamepadSlots: slots);

        Assert.Empty(plan.FavoritesToAttach);
        Assert.Contains(plan.Diagnostics, d => d.Contains("persistent gamepad slot", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void RumbleRateLimiter_CoalescesHighFrequencyUpdates_AndAlwaysAllowsZeroStop()
    {
        var limiter = new RumbleRateLimiter(maxHz: 30);
        Assert.True(limiter.Submit(1, 200, 100, TimeSpan.Zero).SendNow);
        // 10 ms later (< 33.3 ms) -> deferred, and the caller schedules one flush
        var deferred = limiter.Submit(1, 220, 110, TimeSpan.FromMilliseconds(10));
        Assert.False(deferred.SendNow);
        Assert.NotNull(deferred.FlushAfter);
        // A newer level replaces the pending one without scheduling another flush
        Assert.Null(limiter.Submit(1, 230, 120, TimeSpan.FromMilliseconds(20)).FlushAfter);
        Assert.Equal(new(true, false, default), limiter.TakeDue(1, TimeSpan.FromMilliseconds(30)));
        Assert.Equal(new(true, true, (230, 120)), limiter.TakeDue(1, TimeSpan.FromMilliseconds(40)));
        // Zero-motor shutoff MUST bypass throttle immediately and discard any pending level
        Assert.False(limiter.Submit(1, 50, 50, TimeSpan.FromMilliseconds(45)).SendNow);
        Assert.True(limiter.Submit(1, 0, 0, TimeSpan.FromMilliseconds(46)).SendNow);
        Assert.False(limiter.TakeDue(1, TimeSpan.FromMilliseconds(200)).Pending);
    }

    [Fact]
    public void RumbleRateLimiter_DeliversStartThatImmediatelyFollowsStop()
    {
        var limiter = new RumbleRateLimiter(maxHz: 30);
        Assert.True(limiter.Submit(1, 0, 0, TimeSpan.Zero).SendNow);
        var start = limiter.Submit(1, 255, 255, TimeSpan.FromMilliseconds(1));
        Assert.False(start.SendNow);
        Assert.Equal(new(true, true, (255, 255)), limiter.TakeDue(1, TimeSpan.Zero + start.FlushAfter!.Value + TimeSpan.FromMilliseconds(1)));
    }

    [Fact]
    public void RumbleRateLimiter_CancelDiscardsPendingLevel()
    {
        var limiter = new RumbleRateLimiter(maxHz: 30);
        Assert.True(limiter.Submit(2, 100, 100, TimeSpan.Zero).SendNow);
        Assert.False(limiter.Submit(2, 120, 120, TimeSpan.FromMilliseconds(5)).SendNow);
        limiter.Cancel(2);
        Assert.False(limiter.TakeDue(2, TimeSpan.FromSeconds(1)).Pending);
    }

    [Fact]
    public void RumbleRateLimiter_AdmitsOneConcurrentUpdatePerInterval()
    {
        var limiter = new RumbleRateLimiter();
        int accepted = 0;
        int flushes = 0;
        Parallel.For(0, 1000, _ =>
        {
            var submission = limiter.Submit(1, 128, 128, TimeSpan.Zero);
            if (submission.SendNow)
            {
                Interlocked.Increment(ref accepted);
            }

            if (submission.FlushAfter is not null)
            {
                Interlocked.Increment(ref flushes);
            }
        });
        Assert.Equal(1, accepted);
        Assert.Equal(1, flushes);
    }

    [Fact]
    public async Task EndToEnd_LoopbackUdp_AuthenticatesRoutesAndNeutralizesSlot()
    {
        byte[] key = new byte[32];
        for (int i = 0; i < 32; i++)
        {
            key[i] = (byte)(i + 1);
        }

        await using var backend = new NullVirtualGamepadBackend();
        var slot = new GamepadSlotConfig(1, "Player 1", VirtualGamepadProfile.Xbox360, "127.0.0.1", "2dc8:310b", DeadManTimeoutMs: 500);
        var mountRes = await backend.MountSlotAsync(slot, CancellationToken.None);
        Assert.True(mountRes.IsSuccess);

        var router = new GamepadSlotRouter();
        router.RegisterMountedSlot(slot, mountRes.Value);

        using var receiver = new System.Net.Sockets.UdpClient(new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 0));
        int boundPort = ((System.Net.IPEndPoint)receiver.Client.LocalEndPoint!).Port;
        using var sender = new System.Net.Sockets.UdpClient();

        // Send valid State frame over real loopback UDP
        var expectedState = new GamepadInputState(Buttons: 0x0001, LeftTrigger: 128, RightTrigger: 255, LeftStickX: 16000, LeftStickY: -16000, RightStickX: 0, RightStickY: 0);
        byte[] frameBytes = GamepadUdpCodec.EncodeInputFrame(
            new GamepadUdpInputFrame(GamepadUdpMessageType.State, 1, SessionEpoch: 777, SequenceNumber: 1, expectedState),
            key).Value!;
        await sender.SendAsync(frameBytes, frameBytes.Length, new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, boundPort));

        var recv = await receiver.ReceiveAsync();
        var dec = GamepadUdpCodec.DecodeInputFrame(recv.Buffer, key);
        Assert.True(dec.IsSuccess);
        var decision = router.ApplyFrame(dec.Value!, DateTimeOffset.UtcNow, TimeSpan.Zero);
        Assert.True(decision.Accepted);
        await backend.PushStateAsync(1, decision.StateToEmit!, CancellationToken.None);
        Assert.Equal(expectedState, backend.LastStates[1]);

        // Send Disconnect frame -> slot must neutralize immediately
        byte[] discBytes = GamepadUdpCodec.EncodeInputFrame(
            new GamepadUdpInputFrame(GamepadUdpMessageType.Disconnect, 1, SessionEpoch: 777, SequenceNumber: 2, GamepadInputState.Neutral),
            key).Value!;
        await sender.SendAsync(discBytes, discBytes.Length, new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, boundPort));

        var recvDisc = await receiver.ReceiveAsync();
        var decDisc = GamepadUdpCodec.DecodeInputFrame(recvDisc.Buffer, key);
        var discDecision = router.ApplyFrame(decDisc.Value!, DateTimeOffset.UtcNow, TimeSpan.FromMilliseconds(1));
        Assert.True(discDecision.ZeroRumble);
        await backend.PushStateAsync(1, discDecision.StateToEmit!, CancellationToken.None);
        Assert.Equal(GamepadInputState.Neutral, backend.LastStates[1]);
    }

    [Fact]
    public async Task RumbleDispatcher_DelayedFlushDeliversAfterManyEarlyWakeups()
    {
        var clock = new SteppingTimerClock(maxStepMs: 5);
        var sent = new List<(int Slot, byte Large, byte Small)>();
        var flushed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        using var dispatcher = new RumbleDispatcher(
            clock,
            clock.GetTimestamp(),
            (slot, large, small) =>
            {
                lock (sent)
                {
                    sent.Add((slot, large, small));
                    if (sent.Count == 2)
                    {
                        flushed.TrySetResult(true);
                    }
                }
            },
            maxHz: 30);

        dispatcher.Submit(1, 100, 50);
        clock.AdvanceMs(2);
        dispatcher.Submit(1, 200, 100);
        dispatcher.Submit(1, 250, 200);

        await flushed.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(clock.WakeupCount > 4, $"Expected more than 4 early wakeups, observed {clock.WakeupCount}.");
        lock (sent)
        {
            Assert.Equal(
                [(1, 100, 50), (1, 250, 200)],
                sent);
        }
    }

    [Fact]
    public async Task RumbleDispatcher_ZeroStopCannotBeOvertakenByPendingNonzeroFlush()
    {
        var clock = new ManualTimerClock();
        var sent = new List<(int Slot, byte Large, byte Small)>();
        using var dispatcher = new RumbleDispatcher(
            clock,
            clock.GetTimestamp(),
            (slot, large, small) =>
            {
                lock (sent)
                {
                    sent.Add((slot, large, small));
                }
            },
            maxHz: 30);

        // Initial nonzero rumble sends immediately.
        dispatcher.Submit(1, 100, 100);
        // Second nonzero rumble inside interval is coalesced and schedules a timer.
        clock.AdvanceMs(5);
        dispatcher.Submit(1, 220, 180);

        // Advance past due time, then race a (0, 0) stop before the timer fires.
        clock.AdvanceMs(40);
        dispatcher.Submit(1, 0, 0);
        clock.FireAllPendingTimers();
        await Task.Delay(25);

        lock (sent)
        {
            Assert.Equal([(1, 100, 100), (1, 0, 0)], sent);
        }

        // Also verify StopAndRunLocked serializes against concurrent in-flight Submit calls.
        using var inSend = new ManualResetEventSlim();
        using var releaseSend = new ManualResetEventSlim();
        var ordered = new List<(byte Large, byte Small)>();
        using var blockingDispatcher = new RumbleDispatcher(
            TimeProvider.System,
            TimeProvider.System.GetTimestamp(),
            (_, large, small) =>
            {
                if (large == 180)
                {
                    inSend.Set();
                    releaseSend.Wait(TimeSpan.FromSeconds(5));
                }
                lock (ordered)
                {
                    ordered.Add((large, small));
                }
            },
            maxHz: 30);

        var submitTask = Task.Run(() => blockingDispatcher.Submit(1, 180, 90));
        Assert.True(inSend.Wait(TimeSpan.FromSeconds(2)));
        var stopTask = Task.Run(() => blockingDispatcher.StopAndRunLocked(1));
        await Task.Delay(25);
        releaseSend.Set();
        await Task.WhenAll(submitTask, stopTask);

        lock (ordered)
        {
            Assert.Equal([(180, 90), (0, 0)], ordered);
        }
    }

    [Fact]
    public void GamepadSlotEditor_AddRemoveMoveAndMatch_EnforcesBoundsAndPreservesCustomLabels()
    {
        IReadOnlyList<GamepadSlotConfig> slots = [];

        var r1 = GamepadSlotEditor.AddSlot(slots, "192.0.2.10", "2DC8:3106");
        Assert.True(r1.IsSuccess);
        slots = r1.Value!;
        Assert.Equal("EtherBus Player 1", slots[0].Label);
        Assert.Equal("2dc8:3106", slots[0].BoundHardwareId);

        // Duplicate controller rejected
        var dup = GamepadSlotEditor.AddSlot(slots, "192.0.2.10", "2dc8:3106");
        Assert.False(dup.IsSuccess);
        Assert.Equal("DUPLICATE_BINDING", dup.ErrorCode);

        var r2 = GamepadSlotEditor.AddSlot(slots, "192.0.2.10", "2dc8:310b", "Couch Pad");
        Assert.True(r2.IsSuccess);
        slots = r2.Value!;

        var r3 = GamepadSlotEditor.AddSlot(slots, "192.0.2.10", "045e:028e");
        Assert.True(r3.IsSuccess);
        slots = r3.Value!;

        // Targeted non-FILO removal of Player 1 compacts 2 -> 1 (preserving custom label) and 3 -> 2 (updating default label)
        var removed = GamepadSlotEditor.RemoveSlot(slots, 1);
        Assert.True(removed.IsSuccess);
        slots = removed.Value!;
        Assert.Equal(2, slots.Count);
        Assert.Equal(1, slots[0].SlotIndex);
        Assert.Equal("Couch Pad", slots[0].Label);
        Assert.Equal("2dc8:310b", slots[0].BoundHardwareId);
        Assert.Equal(2, slots[1].SlotIndex);
        Assert.Equal("EtherBus Player 2", slots[1].Label);
        Assert.Equal("045e:028e", slots[1].BoundHardwareId);

        // Move Player 2 up to Player 1
        var moved = GamepadSlotEditor.MoveSlot(slots, 2, -1);
        Assert.True(moved.IsSuccess);
        slots = moved.Value!;
        Assert.Equal("045e:028e", slots[0].BoundHardwareId);
        Assert.Equal("EtherBus Player 1", slots[0].Label);
        Assert.Equal("Couch Pad", slots[1].Label);
        Assert.Equal(2, slots[1].SlotIndex);

        // Fill to MaxSlots (4) and reject 5th
        slots = GamepadSlotEditor.AddSlot(slots, "192.0.2.10").Value!;
        slots = GamepadSlotEditor.AddSlot(slots, "192.0.2.10").Value!;
        var fifth = GamepadSlotEditor.AddSlot(slots, "192.0.2.10");
        Assert.False(fifth.IsSuccess);
        Assert.Equal("SLOT_LIMIT", fifth.ErrorCode);

        // Device lookup & likely gamepad heuristic
        var found = GamepadSlotEditor.FindSlotForDevice(slots, "192.0.2.10", "2DC8:310B");
        Assert.NotNull(found);
        Assert.Equal(2, found.SlotIndex);
        Assert.True(GamepadSlotEditor.IsLikelyGamepad("Ultimate 2", "2dc8:6013"));
        Assert.False(GamepadSlotEditor.IsLikelyGamepad("SanDisk USB Drive", "0781:5583"));
    }

    [Fact]
    public void GamepadSlotEditor_DescribeProfile_MatchesBackendRumbleSupportAndHumanLabels()
    {
        var x360WithRumble = GamepadSlotEditor.DescribeProfile(VirtualGamepadProfile.Xbox360, backendSupportsRumble: true);
        Assert.Equal("Xbox 360 (XInput)", x360WithRumble.DisplayName);
        Assert.True(x360WithRumble.SupportsRumble);

        var x360NoRumble = GamepadSlotEditor.DescribeProfile(VirtualGamepadProfile.Xbox360, backendSupportsRumble: false);
        Assert.False(x360NoRumble.SupportsRumble);

        var dualSense = GamepadSlotEditor.DescribeProfile(VirtualGamepadProfile.DualSense, backendSupportsRumble: true);
        Assert.Equal("DualSense (PS5)", dualSense.DisplayName);
        Assert.True(dualSense.SupportsRumble);

        var switchPro = GamepadSlotEditor.DescribeProfile(VirtualGamepadProfile.SwitchPro, backendSupportsRumble: true);
        Assert.Equal("Switch Pro", switchPro.DisplayName);
        Assert.True(switchPro.SupportsRumble);

        Assert.False(GamepadSlotEditor.DescribeProfile(VirtualGamepadProfile.DualSense, backendSupportsRumble: false).SupportsRumble);
    }

    [Fact]
    public void GamepadSlotEditor_ClassifyDeviceRouting_DistinguishesVirtualSlotPausedFavoriteAndRawModes()
    {
        var slot1 = new GamepadSlotConfig(1, "EtherBus Player 1", VirtualGamepadProfile.Xbox360, "192.0.2.10", "2dc8:3106");

        var slotWithStaleFav = GamepadSlotEditor.ClassifyDeviceRouting(
            isAttachedRaw: false, isFavorite: true, boundSlot: slot1, isLikelyGamepad: true, hostPaired: true);
        Assert.Equal(DeviceRoutingMode.VirtualGamepadSlot, slotWithStaleFav.Mode);
        Assert.Equal(1, slotWithStaleFav.SlotIndex);
        Assert.True(slotWithStaleFav.RawAutoAttachPaused);

        var rawAttached = GamepadSlotEditor.ClassifyDeviceRouting(
            isAttachedRaw: true, isFavorite: true, boundSlot: null, isLikelyGamepad: true, hostPaired: true);
        Assert.Equal(DeviceRoutingMode.RawUsbIpAttached, rawAttached.Mode);
        Assert.False(rawAttached.RawAutoAttachPaused);

        var availablePad = GamepadSlotEditor.ClassifyDeviceRouting(
            isAttachedRaw: false, isFavorite: false, boundSlot: null, isLikelyGamepad: true, hostPaired: true);
        Assert.Equal(DeviceRoutingMode.AvailableGamepad, availablePad.Mode);

        var unpairedPad = GamepadSlotEditor.ClassifyDeviceRouting(
            isAttachedRaw: false, isFavorite: false, boundSlot: null, isLikelyGamepad: true, hostPaired: false);
        Assert.Equal(DeviceRoutingMode.AvailableGenericUsb, unpairedPad.Mode);
    }

    [Fact]
    public void GamepadSlotEditor_ControllerOptions_PreservesOfflineNames_DisambiguatesHosts_AndClearsStaleMetadata()
    {
        // 1. Offline slot with BoundDeviceName renders friendly name even with zero discovered hosts and zero favorites
        var offlineSlot = new GamepadSlotConfig(
            1, "EtherBus Player 1", VirtualGamepadProfile.Xbox360,
            BoundHostIp: "192.0.2.10", BoundHardwareId: "1234:5678",
            BoundSerial: "SER-1", BoundDeviceName: "Example Wireless Gamepad");

        var offlineOptions = GamepadSlotEditor.BuildControllerOptions(hosts: [], favorites: [], slots: [offlineSlot]);
        Assert.Single(offlineOptions);
        Assert.Equal("Example Wireless Gamepad (1234:5678)", offlineOptions[0].Display);
        Assert.Equal(offlineOptions[0], GamepadSlotEditor.FindMatchingOption(offlineOptions, offlineSlot));

        // 2. Same VID:PID on two hosts stays distinct and matches exact (HostIp, HardwareId)
        var hostA = new DiscoveredHost("192.0.2.10", 5, [new RemoteUsbDevice("192.0.2.10", "1-1", "Host-A Gamepad", "1234", "5678")], DateTimeOffset.UtcNow);
        var hostB = new DiscoveredHost("198.51.100.20", 5, [new RemoteUsbDevice("198.51.100.20", "1-2", "Host-B Gamepad", "1234", "5678")], DateTimeOffset.UtcNow);
        var multiOptions = GamepadSlotEditor.BuildControllerOptions([hostA, hostB], favorites: [], slots: [offlineSlot]);
        Assert.Equal(2, multiOptions.Count);
        Assert.Contains(multiOptions, o => o.Display == "Host-A Gamepad (1234:5678) @ 192.0.2.10");
        Assert.Contains(multiOptions, o => o.Display == "Host-B Gamepad (1234:5678) @ 198.51.100.20");
        Assert.Equal("192.0.2.10", GamepadSlotEditor.FindMatchingOption(multiOptions, offlineSlot)?.HostIp);

        // 3. LostFocus with formatted display text does NOT clobber or clear BoundDeviceName/BoundSerial
        var unchanged = GamepadSlotEditor.ApplyControllerSelection(
            offlineSlot, selectedOption: null, isUnassignedSelected: false,
            manualText: "Example Wireless Gamepad (1234:5678)", fallbackHostIp: "192.0.2.10");
        Assert.Equal(offlineSlot, unchanged);

        // 4. Typing a different raw VID:PID clears stale BoundDeviceName and BoundSerial
        var switchedRaw = GamepadSlotEditor.ApplyControllerSelection(
            offlineSlot, selectedOption: null, isUnassignedSelected: false,
            manualText: "ABCD:EF01", fallbackHostIp: "192.0.2.10");
        Assert.Equal("abcd:ef01", switchedRaw.BoundHardwareId);
        Assert.Null(switchedRaw.BoundDeviceName);
        Assert.Null(switchedRaw.BoundSerial);

        // 5. Selecting (Unassigned) clears hardware binding and metadata cleanly
        var unassigned = GamepadSlotEditor.ApplyControllerSelection(
            offlineSlot, selectedOption: null, isUnassignedSelected: true,
            manualText: "(Unassigned)", fallbackHostIp: "192.0.2.10");
        Assert.Null(unassigned.BoundHardwareId);
        Assert.Null(unassigned.BoundDeviceName);
        Assert.Null(unassigned.BoundSerial);

        // 6. BoundDeviceName is pure display metadata: excluded from AreEquivalent and ComputeSlotSyncHash
        var withoutName = offlineSlot with { BoundDeviceName = null };
        Assert.True(GamepadSlotEditor.AreEquivalent([offlineSlot], [withoutName]));
        byte[] key = new byte[32];
        Assert.Equal(
            GamepadSlotRouter.ComputeSlotSyncHash("192.0.2.50", 3245, key, [offlineSlot]),
            GamepadSlotRouter.ComputeSlotSyncHash("192.0.2.50", 3245, key, [withoutName]));
    }

    [Fact]
    public async Task LinuxUinputBackend_PushStateAsync_EmitsAll20EventsInSingleBatch()
    {
        int batchCalls = 0;
        LinuxUinputBackend.InputEvent[]? captured = null;
        await using var backend = new LinuxUinputBackend(
            NullLogger<LinuxUinputBackend>.Instance,
            (_, events) =>
            {
                batchCalls++;
                captured = events.ToArray();
            });
        backend.RegisterMountedDevice(1, new LinuxUinputBackend.UinputDeviceHandle(42, _ => true));

        var state = new GamepadInputState(
            Buttons: 0x0001 | 0x1000, // A + D-Pad Up
            LeftTrigger: 120,
            RightTrigger: 255,
            LeftStickX: 1234,
            LeftStickY: 5000,
            RightStickX: -4321,
            RightStickY: -32768);

        await backend.PushStateAsync(1, state, CancellationToken.None);

        Assert.Equal(1, batchCalls);
        Assert.NotNull(captured);
        Assert.Equal(20, captured.Length);
        Assert.Equal(1, captured[0].Value); // BTN_SOUTH (A) pressed
        Assert.Equal(0, captured[11].Value); // ABS_HAT0X neutral
        Assert.Equal(-1, captured[12].Value); // ABS_HAT0Y up
        Assert.Equal(1234, captured[13].Value); // ABS_X
        Assert.Equal(-5000, captured[14].Value); // ABS_Y inverted
        Assert.Equal(120, captured[15].Value); // ABS_Z (LT)
        Assert.Equal(-4321, captured[16].Value); // ABS_RX
        Assert.Equal(32767, captured[17].Value); // ABS_RY clamped inversion of -32768
        Assert.Equal(255, captured[18].Value); // ABS_RZ (RT)
        Assert.Equal((ushort)0x00, captured[19].Type); // EV_SYN

        // Verify Xbox 360 (045e:028e) X/Y button codes match SDL2/xpad ascending order: X=0x133, Y=0x134.
        await backend.PushStateAsync(1, new GamepadInputState(Buttons: 0x0004, 0, 0, 0, 0, 0, 0), CancellationToken.None);
        Assert.Equal((ushort)0x133, captured[2].Code);
        Assert.Equal(1, captured[2].Value);
        Assert.Equal((ushort)0x134, captured[3].Code);
        Assert.Equal(0, captured[3].Value);

        await backend.PushStateAsync(1, new GamepadInputState(Buttons: 0x0008, 0, 0, 0, 0, 0, 0), CancellationToken.None);
        Assert.Equal(0, captured[2].Value);
        Assert.Equal(1, captured[3].Value);
    }

    [Fact]
    public void GamepadSlotRouter_TracksDroppedFramesLiveSnapshotsAndDeadManNeutralization()
    {
        var router = new GamepadSlotRouter();
        var cfg = new GamepadSlotConfig(1, "P1", VirtualGamepadProfile.Xbox360, "192.0.2.10", "2dc8:3106");
        router.RegisterMountedSlot(cfg, observedOsSlotIndex: 0, supportsRumble: true);

        var t0 = DateTimeOffset.UtcNow;
        var frame1 = new GamepadUdpInputFrame(GamepadUdpMessageType.State, 1, 100UL, 1, new GamepadInputState(0x0001, 0, 0, 1234, -5678, 0, 0));
        var d1 = router.ApplyFrame(frame1, t0, TimeSpan.FromMilliseconds(100));
        Assert.True(d1.Accepted);
        Assert.Equal(0x0001u, d1.StateToEmit!.Buttons);

        // Sequence jump 1 -> 5 records 3 dropped frames.
        var frame5 = new GamepadUdpInputFrame(GamepadUdpMessageType.State, 1, 100UL, 5, new GamepadInputState(0x0001, 50, 0, 1234, -5678, 0, 0));
        var d5 = router.ApplyFrame(frame5, t0.AddMilliseconds(20), TimeSpan.FromMilliseconds(120));
        Assert.True(d5.Accepted);

        var live = router.GetLiveSnapshots(_ => true);
        Assert.Single(live);
        Assert.Equal(3L, live[0].DroppedFrames);
        Assert.Equal(0x0001u, live[0].StateSnapshot.Buttons);
        Assert.True(live[0].HasActiveSender);

        // Dead-man timeout neutralizes live snapshot so tester never freezes on stale held buttons.
        var timedOut = router.EvaluateDeadManTimeouts(TimeSpan.FromMilliseconds(800));
        Assert.Equal([1], timedOut);
        var liveAfterTimeout = router.GetLiveSnapshots(_ => false);
        Assert.Equal(GamepadSlotState.Disconnected, liveAfterTimeout[0].State);
        Assert.Equal(GamepadInputState.Neutral, liveAfterTimeout[0].StateSnapshot);
    }

    [Fact]
    public void RumbleDispatcher_GenerationArbitration_PreventsExpiredTestStopFromCancelingNewerGameRumble()
    {
        var sent = new List<(int Slot, byte Large, byte Small)>();
        var clock = new ManualTimerClock();
        using var dispatcher = new RumbleDispatcher(
            clock,
            clock.GetTimestamp(),
            (slot, l, s) => sent.Add((slot, l, s)),
            maxHz: 30);

        // Test pulse starts at generation 1.
        long testGen = dispatcher.SubmitAndAdvanceGeneration(1, 220, 0);
        Assert.Equal(1L, testGen);
        Assert.Single(sent);
        Assert.Equal((1, (byte)220, (byte)0), sent[0]);

        // Real game rumble arrives 100 ms later -> advances generation to 2.
        clock.AdvanceMs(100);
        dispatcher.Submit(1, 180, 120);
        Assert.Equal(2, sent.Count);
        Assert.Equal((1, (byte)180, (byte)120), sent[1]);

        // Expired test stop timer checks generation 1 -> rejected atomically; game rumble stays intact.
        Assert.False(dispatcher.SubmitIfGenerationMatches(1, testGen, 0, 0));
        Assert.Equal(2, sent.Count);

        // Matching generation stop succeeds cleanly.
        long testGen2 = dispatcher.SubmitAndAdvanceGeneration(1, 0, 200);
        Assert.True(dispatcher.SubmitIfGenerationMatches(1, testGen2, 0, 0));
        Assert.Equal((1, (byte)0, (byte)0), sent[^1]);
    }

    [Fact]
    public void GamepadSlotRouter_ClassifiesBoundedRedundantDisconnectBurst_WithoutWeakeningReplayProtection()
    {
        var router = new GamepadSlotRouter();
        var cfg = new GamepadSlotConfig(1, "P1", VirtualGamepadProfile.Xbox360, "192.0.2.10", "1234:5678");
        router.RegisterMountedSlot(cfg, observedOsSlotIndex: 0, supportsRumble: true);

        var t0 = DateTimeOffset.UtcNow;
        var e0 = TimeSpan.FromSeconds(10);
        Assert.True(router.ApplyFrame(new(GamepadUdpMessageType.State, 1, 500UL, 10, GamepadInputState.Neutral), t0, e0).Accepted);

        // 1st Disconnect retires epoch 500 and anchors BaseSeq = 11.
        var firstDisc = router.ApplyFrame(new(GamepadUdpMessageType.Disconnect, 1, 500UL, 11, GamepadInputState.Neutral), t0, e0 + TimeSpan.FromMilliseconds(10));
        Assert.True(firstDisc.Accepted);
        Assert.True(firstDisc.ZeroRumble);

        // Out-of-order unseen follow-up Disconnects within +1..+4 and <= 2s classify as REDUNDANT_DISCONNECT.
        var disc13 = router.ApplyFrame(new(GamepadUdpMessageType.Disconnect, 1, 500UL, 13, GamepadInputState.Neutral), t0, e0 + TimeSpan.FromMilliseconds(15));
        Assert.False(disc13.Accepted);
        Assert.Equal("REDUNDANT_DISCONNECT", disc13.DropReason);

        var disc12 = router.ApplyFrame(new(GamepadUdpMessageType.Disconnect, 1, 500UL, 12, GamepadInputState.Neutral), t0, e0 + TimeSpan.FromMilliseconds(20));
        Assert.False(disc12.Accepted);
        Assert.Equal("REDUNDANT_DISCONNECT", disc12.DropReason);

        // Replaying the SAME sequence (12) again MUST be rejected as RETIRED_EPOCH (replay), not REDUNDANT_DISCONNECT.
        var replay12 = router.ApplyFrame(new(GamepadUdpMessageType.Disconnect, 1, 500UL, 12, GamepadInputState.Neutral), t0, e0 + TimeSpan.FromMilliseconds(25));
        Assert.False(replay12.Accepted);
        Assert.Equal("RETIRED_EPOCH", replay12.DropReason);

        // State frame on the retired epoch MUST still be rejected as RETIRED_EPOCH.
        var stateOnRetired = router.ApplyFrame(new(GamepadUdpMessageType.State, 1, 500UL, 14, GamepadInputState.Neutral), t0, e0 + TimeSpan.FromMilliseconds(30));
        Assert.False(stateOnRetired.Accepted);
        Assert.Equal("RETIRED_EPOCH", stateOnRetired.DropReason);

        // Beyond +4 anchored burst (seq 16) MUST be rejected as RETIRED_EPOCH (window never slides!).
        var beyondBurst = router.ApplyFrame(new(GamepadUdpMessageType.Disconnect, 1, 500UL, 16, GamepadInputState.Neutral), t0, e0 + TimeSpan.FromMilliseconds(35));
        Assert.False(beyondBurst.Accepted);
        Assert.Equal("RETIRED_EPOCH", beyondBurst.DropReason);

        // After >2s window expires, even an unseen delta (+3 -> seq 14) MUST be rejected as RETIRED_EPOCH.
        var expiredWindow = router.ApplyFrame(new(GamepadUdpMessageType.Disconnect, 1, 500UL, 14, GamepadInputState.Neutral), t0, e0 + TimeSpan.FromSeconds(3));
        Assert.False(expiredWindow.Accepted);
        Assert.Equal("RETIRED_EPOCH", expiredWindow.DropReason);

        // Overflow safety near uint.MaxValue.
        var highBase = router.ApplyFrame(new(GamepadUdpMessageType.Disconnect, 1, 501UL, uint.MaxValue - 1, GamepadInputState.Neutral), t0, e0 + TimeSpan.FromSeconds(5));
        Assert.True(highBase.Accepted);
        var highFollowup = router.ApplyFrame(new(GamepadUdpMessageType.Disconnect, 1, 501UL, uint.MaxValue, GamepadInputState.Neutral), t0, e0 + TimeSpan.FromSeconds(5.1));
        Assert.Equal("REDUNDANT_DISCONNECT", highFollowup.DropReason);
    }

    private sealed class SteppingTimerClock(long maxStepMs) : TimeProvider
    {
        private long _timestampMs;
        private int _wakeups;

        public int WakeupCount => Volatile.Read(ref _wakeups);
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Volatile.Read(ref _timestampMs);
        public void AdvanceMs(long ms) => Interlocked.Add(ref _timestampMs, ms);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new SteppingTimer(this, callback, state);
            if (dueTime != Timeout.InfiniteTimeSpan)
            {
                timer.Schedule(dueTime);
            }

            return timer;
        }

        private sealed class SteppingTimer(SteppingTimerClock owner, TimerCallback callback, object? state) : ITimer
        {
            private int _disposed;

            public void Schedule(TimeSpan dueTime)
            {
                long requestedMs = Math.Max(1L, (long)Math.Ceiling(dueTime.TotalMilliseconds));
                long step = Math.Min(requestedMs, owner._maxStepMs);
                _ = Task.Run(() =>
                {
                    if (Volatile.Read(ref _disposed) != 0)
                    {
                        return;
                    }

                    owner.AdvanceMs(step);
                    Interlocked.Increment(ref owner._wakeups);
                    if (Volatile.Read(ref _disposed) == 0)
                    {
                        callback(state);
                    }
                });
            }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    return false;
                }

                if (dueTime != Timeout.InfiniteTimeSpan)
                {
                    Schedule(dueTime);
                }

                return true;
            }

            public void Dispose() => Interlocked.Exchange(ref _disposed, 1);

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }

        private readonly long _maxStepMs = maxStepMs;
    }

    private sealed class ManualTimerClock : TimeProvider
    {
        private readonly Lock _gate = new();
        private readonly List<(TimerCallback Callback, object? State, ManualTimer Timer)> _pending = [];
        private long _timestampMs;

        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Volatile.Read(ref _timestampMs);
        public void AdvanceMs(long ms) => Interlocked.Add(ref _timestampMs, ms);

        public void FireAllPendingTimers()
        {
            List<(TimerCallback Callback, object? State, ManualTimer Timer)> snapshot;
            lock (_gate)
            {
                snapshot = [.. _pending];
                _pending.Clear();
            }
            foreach (var item in snapshot)
            {
                if (!item.Timer.IsDisposed)
                {
                    item.Callback(item.State);
                }
            }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer();
            if (dueTime != Timeout.InfiniteTimeSpan)
            {
                lock (_gate)
                {
                    _pending.Add((callback, state, timer));
                }
            }
            return timer;
        }

        private sealed class ManualTimer : ITimer
        {
            private int _disposed;
            public bool IsDisposed => Volatile.Read(ref _disposed) != 0;
            public bool Change(TimeSpan dueTime, TimeSpan period) => !IsDisposed;
            public void Dispose() => Interlocked.Exchange(ref _disposed, 1);
            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
