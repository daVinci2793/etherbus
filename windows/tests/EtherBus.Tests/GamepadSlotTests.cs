using System.Security.Cryptography;
using EtherBus.Core;
using EtherBus.Service.Gamepads;
using Xunit;

namespace EtherBus.Tests;

public class GamepadSlotTests
{
    private static byte[] CreateTestKey() => RandomNumberGenerator.GetBytes(32);

    [Fact]
    public void GamepadUdpCodec_InputFrame_RoundTripsAndRejectsTampering()
    {
        var key = CreateTestKey();
        var state = new GamepadInputState(Buttons: 0x1001, LeftTrigger: 200, RightTrigger: 255, LeftStickX: -12000, LeftStickY: 32000, RightStickX: 4000, RightStickY: -500);
        var frame = new GamepadUdpInputFrame(GamepadUdpMessageType.State, SlotIndex: 1, SessionEpoch: 99, SequenceNumber: 7, State: state);

        var enc = GamepadUdpCodec.EncodeInputFrame(frame, key);
        Assert.True(enc.IsSuccess);
        Assert.Equal(GamepadUdpCodec.InputFrameLength, enc.Value!.Length);

        var dec = GamepadUdpCodec.DecodeInputFrame(enc.Value!, key);
        Assert.True(dec.IsSuccess);
        Assert.Equal(frame, dec.Value);

        // Tamper 1 bit in payload -> must fail HMAC verification
        var tampered = (byte[])enc.Value!.Clone();
        tampered[20] ^= 0x01;
        var bad = GamepadUdpCodec.DecodeInputFrame(tampered, key);
        Assert.False(bad.IsSuccess);
        Assert.Equal("AUTH_FAILED", bad.ErrorCode);

        // Wrong key -> must fail HMAC verification
        var wrongKey = CreateTestKey();
        Assert.Equal("AUTH_FAILED", GamepadUdpCodec.DecodeInputFrame(enc.Value!, wrongKey).ErrorCode);
    }

    [Fact]
    public void GamepadUdpCodec_RumbleFrame_RoundTripsAndAuthenticates()
    {
        var key = CreateTestKey();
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
            new GamepadSlotConfig(1, "Player 1", VirtualGamepadProfile.Xbox360, "10.10.30.175", "2DC8:310B"),
            new GamepadSlotConfig(2, "Player 2", VirtualGamepadProfile.Xbox360, "10.10.30.175", "2DC8:3106")
        ]);
        Assert.True(valid.IsSuccess);
        Assert.Equal("2dc8:310b", valid.Value![0].BoundHardwareId);

        // Duplicate binding across two slots must fail
        var dupBinding = GamepadSlotRouter.ValidateSlotSet([
            new GamepadSlotConfig(1, "P1", VirtualGamepadProfile.Xbox360, "10.10.30.175", "2dc8:310b"),
            new GamepadSlotConfig(2, "P2", VirtualGamepadProfile.Xbox360, "10.10.30.175", "2dc8:310b")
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
        var d1 = router.ApplyFrame(new GamepadUdpInputFrame(GamepadUdpMessageType.State, 1, 100, 1, activeState), t0);
        Assert.True(d1.Accepted);
        Assert.Equal(GamepadSlotState.Active, d1.UpdatedStatus.State);
        Assert.Equal(activeState, d1.StateToEmit);

        // Replay (same epoch, seq <= 1) -> rejected
        var replay = router.ApplyFrame(new GamepadUdpInputFrame(GamepadUdpMessageType.State, 1, 100, 1, activeState), t0.AddMilliseconds(50));
        Assert.False(replay.Accepted);
        Assert.Equal("REPLAY_OR_OUT_OF_ORDER", replay.DropReason);

        // Dead-man timeout after 501 ms -> slot transitions to Disconnected
        Assert.Empty(router.EvaluateDeadManTimeouts(t0.AddMilliseconds(400)));
        var timedOut = router.EvaluateDeadManTimeouts(t0.AddMilliseconds(501));
        Assert.Equal(new[] { 1 }, timedOut);
        Assert.Equal(GamepadSlotState.Disconnected, router.GetStatuses()[0].State);

        // Explicit disconnect neutralizes state and zeroes rumble
        var d2 = router.ApplyFrame(new GamepadUdpInputFrame(GamepadUdpMessageType.Disconnect, 1, 100, 2, activeState), t0.AddMilliseconds(600));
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

        Assert.True(router.ApplyFrame(new GamepadUdpInputFrame(GamepadUdpMessageType.State, 1, 100UL, 1, GamepadInputState.Neutral), now).Accepted);
        Assert.True(router.ApplyFrame(new GamepadUdpInputFrame(GamepadUdpMessageType.State, 1, 200UL, 1, GamepadInputState.Neutral), now.AddMilliseconds(5)).Accepted);

        // Old epoch 100 is now retired and MUST be rejected even with a higher sequence number
        var replay = router.ApplyFrame(new GamepadUdpInputFrame(GamepadUdpMessageType.State, 1, 100UL, 99, GamepadInputState.Neutral), now.AddMilliseconds(10));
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
                t0.AddMilliseconds(seq * 10));
        }

        // Frame 101 at +1010 ms closes the 1-second rolling window (~100 Hz)
        var res = router.ApplyFrame(
            new GamepadUdpInputFrame(GamepadUdpMessageType.State, 1, 500UL, 101, GamepadInputState.Neutral),
            t0.AddMilliseconds(1010));
        Assert.True(res.Accepted);
        Assert.True(res.UpdatedStatus.PacketsPerSecond >= 90.0 && res.UpdatedStatus.PacketsPerSecond <= 110.0);
    }

    [Fact]
    public void Reconcile_ExcludesAndDetaches_BoundPersistentGamepad_FR006()
    {
        var fav = new SavedFavorite("10.10.30.175", "1-5", "8BitDo Ultimate 2", "2dc8:310b", FavoriteAttachPolicy.Always);
        var live = new[] { new AttachedUsbDevice(1, "10.10.30.175", "1-5", "8BitDo Ultimate 2", "2dc8:310b", DateTimeOffset.UtcNow) };
        var slots = new[] { new GamepadSlotConfig(1, "Purple P1", VirtualGamepadProfile.Xbox360, "10.10.30.175", "2dc8:310b") };

        // Already attached raw port must be detached and NOT re-attached
        var plan = DeviceLifecycleEngine.Reconcile(live, new[] { fav }, isStreamActive: true, isPowerSuspended: false, persistentGamepadSlots: slots);
        Assert.Contains(1, plan.PortsToDetach);
        Assert.Empty(plan.FavoritesToAttach);
    }

    [Fact]
    public void HidMaestro_TryParseXInputRumbleReport_DecodesValidAndRejectsInvalid()
    {
        byte[] valid = [0x00, 0x08, 0x00, 0xC8, 0x40, 0x00, 0x00, 0x00];
        Assert.True(HidMaestroBackend.TryParseXInputRumbleReport(valid, out var large, out var small));
        Assert.Equal((byte)0xC8, large);
        Assert.Equal((byte)0x40, small);

        byte[] invalid = [0x01, 0x02, 0x03];
        Assert.False(HidMaestroBackend.TryParseXInputRumbleReport(invalid, out _, out _));
    }

    [Fact]
    public void ComputeSlotSyncHash_IsDeterministic_AndChangesOnAnyMeaningfulMutation()
    {
        var key = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();
        var s1 = new GamepadSlotConfig(1, "Purple P1", VirtualGamepadProfile.Xbox360, "10.10.30.175", "2dc8:310b");
        var s2 = new GamepadSlotConfig(2, "White P2", VirtualGamepadProfile.Xbox360, "10.10.30.175", "2dc8:3106");

        var hA = GamepadSlotRouter.ComputeSlotSyncHash("10.10.10.50", 3245, key, new[] { s1, s2 });
        var hB = GamepadSlotRouter.ComputeSlotSyncHash("10.10.10.50", 3245, key, new[] { s2, s1 }); // order-independent
        var hLabelChanged = GamepadSlotRouter.ComputeSlotSyncHash("10.10.10.50", 3245, key, new[] { s1 with { Label = "Player 1" }, s2 });
        var hProfileChanged = GamepadSlotRouter.ComputeSlotSyncHash("10.10.10.50", 3245, key, new[] { s1 with { Profile = VirtualGamepadProfile.DualSense }, s2 });

        Assert.Equal(hA, hB);
        Assert.NotEqual(hA, hLabelChanged);
        Assert.NotEqual(hA, hProfileChanged);
    }

    [Fact]
    public void DeviceLifecycleEngine_ExcludesPersistentSlotDevicesFromRawUsbIpAttach()
    {
        var fav = new SavedFavorite("10.10.30.175", "1-96", "Ultimate 2", "2dc8:310b", FavoriteAttachPolicy.Always);
        var slots = new[] { new GamepadSlotConfig(1, "Player 1", VirtualGamepadProfile.Xbox360, "10.10.30.175", "2dc8:310b") };

        var plan = DeviceLifecycleEngine.Reconcile(
            Array.Empty<AttachedUsbDevice>(),
            [fav],
            isStreamActive: true,
            isPowerSuspended: false,
            persistentGamepadSlots: slots);

        Assert.Empty(plan.FavoritesToAttach);
        Assert.Contains(plan.Diagnostics, d => d.Contains("persistent gamepad slot", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void RumbleRateLimiter_CapsHighFrequencyUpdates_AndAlwaysAllowsZeroStop()
    {
        var limiter = new EtherBus.Service.Gamepads.RumbleRateLimiter(maxHz: 30);
        var t0 = DateTimeOffset.UtcNow;

        Assert.True(limiter.ShouldSend(1, 200, 100, t0));
        // 10 ms later (< 33.3 ms) -> throttled
        Assert.False(limiter.ShouldSend(1, 220, 110, t0.AddMilliseconds(10)));
        // Zero-motor shutoff MUST bypass throttle immediately
        Assert.True(limiter.ShouldSend(1, 0, 0, t0.AddMilliseconds(12)));
        // After 35 ms -> allowed again
        Assert.True(limiter.ShouldSend(1, 150, 50, t0.AddMilliseconds(50)));
    }

    [Fact]
    public async Task EndToEnd_LoopbackUdp_AuthenticatesRoutesAndNeutralizesSlot()
    {
        var key = new byte[32];
        for (int i = 0; i < 32; i++) key[i] = (byte)(i + 1);

        await using var backend = new NullVirtualGamepadBackend();
        var slot = new GamepadSlotConfig(1, "Player 1", VirtualGamepadProfile.Xbox360, "127.0.0.1", "2dc8:310b", DeadManTimeoutMs: 500);
        var mountRes = await backend.MountSlotAsync(slot, CancellationToken.None);
        Assert.True(mountRes.IsSuccess);

        var router = new GamepadSlotRouter();
        router.RegisterMountedSlot(slot, mountRes.Value);

        using var receiver = new System.Net.Sockets.UdpClient(new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 0));
        var boundPort = ((System.Net.IPEndPoint)receiver.Client.LocalEndPoint!).Port;
        using var sender = new System.Net.Sockets.UdpClient();

        // Send valid State frame over real loopback UDP
        var expectedState = new GamepadInputState(Buttons: 0x0001, LeftTrigger: 128, RightTrigger: 255, LeftStickX: 16000, LeftStickY: -16000, RightStickX: 0, RightStickY: 0);
        var frameBytes = GamepadUdpCodec.EncodeInputFrame(
            new GamepadUdpInputFrame(GamepadUdpMessageType.State, 1, SessionEpoch: 777, SequenceNumber: 1, expectedState),
            key).Value!;
        await sender.SendAsync(frameBytes, frameBytes.Length, new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, boundPort));

        var recv = await receiver.ReceiveAsync();
        var dec = GamepadUdpCodec.DecodeInputFrame(recv.Buffer, key);
        Assert.True(dec.IsSuccess);
        var decision = router.ApplyFrame(dec.Value!, DateTimeOffset.UtcNow);
        Assert.True(decision.Accepted);
        await backend.PushStateAsync(1, decision.StateToEmit!, CancellationToken.None);
        Assert.Equal(expectedState, backend.LastStates[1]);

        // Send Disconnect frame -> slot must neutralize immediately
        var discBytes = GamepadUdpCodec.EncodeInputFrame(
            new GamepadUdpInputFrame(GamepadUdpMessageType.Disconnect, 1, SessionEpoch: 777, SequenceNumber: 2, GamepadInputState.Neutral),
            key).Value!;
        await sender.SendAsync(discBytes, discBytes.Length, new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, boundPort));

        var recvDisc = await receiver.ReceiveAsync();
        var decDisc = GamepadUdpCodec.DecodeInputFrame(recvDisc.Buffer, key);
        var discDecision = router.ApplyFrame(decDisc.Value!, DateTimeOffset.UtcNow);
        Assert.True(discDecision.ZeroRumble);
        await backend.PushStateAsync(1, discDecision.StateToEmit!, CancellationToken.None);
        Assert.Equal(GamepadInputState.Neutral, backend.LastStates[1]);
    }
}
