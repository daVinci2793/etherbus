using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using EtherBus.Core;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace EtherBus.Service.Gamepads;

/// <summary>
/// Pure 30 Hz rumble rate-limiter that always permits immediate (0, 0) motor-stop packets.
/// </summary>
public sealed class RumbleRateLimiter
{
    private readonly TimeSpan _minInterval;
    private readonly Dictionary<int, DateTimeOffset> _lastSentUtc = new();

    public RumbleRateLimiter(int maxHz = 30)
    {
        _minInterval = TimeSpan.FromMilliseconds(1000.0 / Math.Clamp(maxHz, 1, 120));
    }

    public bool ShouldSend(int slotIndex, byte largeMotor, byte smallMotor, DateTimeOffset nowUtc)
    {
        if (largeMotor == 0 && smallMotor == 0)
        {
            _lastSentUtc[slotIndex] = nowUtc;
            return true;
        }

        if (_lastSentUtc.TryGetValue(slotIndex, out var prev) && (nowUtc - prev) < _minInterval)
            return false;

        _lastSentUtc[slotIndex] = nowUtc;
        return true;
    }
}

/// <summary>
/// Hosted daemon worker managing persistent virtual gamepad slots, authenticated UDP port 3245
/// controller state reception, 100 ms dead-man timeout neutralization, and reverse 30 Hz rumble forwarding.
/// </summary>
public sealed class GamepadSlotWorker : BackgroundService
{
    private readonly ILogger<GamepadSlotWorker> _logger;
    private readonly ServiceStateStore _stateStore;
    private readonly IVirtualGamepadBackend _backend;
    private readonly GamepadSlotRouter _router = new();
    private readonly RumbleRateLimiter _rumbleLimiter = new(maxHz: 30);
    private readonly ConcurrentDictionary<int, (IPEndPoint Endpoint, ulong Epoch)> _slotOwners = new();
    private readonly SemaphoreSlim _reconfigLock = new(1, 1);
    private readonly byte[] _sharedKey;
    private UdpClient? _udpClient;
    private uint _rumbleSeq;

    public GamepadSlotWorker(
        ILogger<GamepadSlotWorker> logger,
        ServiceStateStore stateStore,
        IVirtualGamepadBackend backend)
    {
        _logger = logger;
        _stateStore = stateStore;
        _backend = backend;
        _sharedKey = LoadOrCreateSharedKey(stateStore.StatePath);
        _backend.RumbleReceived += OnBackendRumbleReceived;
    }

    public GamepadSlotsResponse GetSlotsResponse()
    {
        var probe = _backend.ProbeAvailability();
        return new GamepadSlotsResponse(
            BackendName: _backend.BackendName,
            BackendReady: probe.IsSuccess,
            BackendStatus: probe.IsSuccess ? probe.Value! : probe.ErrorMessage,
            Slots: _router.GetStatuses());
    }

    public async Task<Result<GamepadSlotsResponse>> ConfigureSlotsAsync(IReadOnlyList<GamepadSlotConfig> slots, CancellationToken ct)
    {
        var validated = GamepadSlotRouter.ValidateSlotSet(slots);
        if (!validated.IsSuccess)
            return Result<GamepadSlotsResponse>.Fail(validated.ErrorCode, validated.ErrorMessage);

        await _reconfigLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            foreach (var existing in _router.GetStatuses())
                await _backend.UnmountSlotAsync(existing.Config.SlotIndex, ct).ConfigureAwait(false);
            _router.ClearSlots();
            _slotOwners.Clear();

            var probe = _backend.ProbeAvailability();
            foreach (var slot in validated.Value!)
            {
                if (!probe.IsSuccess)
                {
                    _router.RegisterMountedSlot(slot, null, probe.ErrorMessage);
                    continue;
                }

                var mountRes = await _backend.MountSlotAsync(slot, ct).ConfigureAwait(false);
                if (mountRes.IsSuccess)
                    _router.RegisterMountedSlot(slot, mountRes.Value);
                else
                    _router.RegisterMountedSlot(slot, null, mountRes.ErrorMessage);
            }

            var loaded = _stateStore.Load();
            var nextCfg = (loaded.Config ?? new ServiceConfig()) with { GamepadSlots = validated.Value! };
            _stateStore.Save(new PersistedServiceState(loaded.Favorites, nextCfg));
            return Result<GamepadSlotsResponse>.Ok(GetSlotsResponse());
        }
        finally
        {
            _reconfigLock.Release();
        }
    }

    public async Task<Result<bool>> NeutralizeSlotAsync(int slotIndex, CancellationToken ct)
    {
        if (slotIndex is < 1 or > 4)
            return Result<bool>.Fail("INVALID_SLOT", "SlotIndex must be 1..4.");

        await _backend.PushStateAsync(slotIndex, GamepadInputState.Neutral, ct).ConfigureAwait(false);
        SendRumblePacket(slotIndex, 0, 0);
        return Result<bool>.Ok(true);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var loaded = _stateStore.Load();
        var configuredSlots = loaded.Config?.GamepadSlots ?? Array.Empty<GamepadSlotConfig>();
        if (configuredSlots.Count > 0)
            await ConfigureSlotsAsync(configuredSlots, stoppingToken).ConfigureAwait(false);

        using var udp = new UdpClient(new IPEndPoint(IPAddress.Any, GamepadUdpCodec.DefaultUdpPort));
        _udpClient = udp;
        _logger.LogInformation("GamepadSlotWorker listening on UDP {Port} using {Backend}.", GamepadUdpCodec.DefaultUdpPort, _backend.BackendName);

        var deadManTask = RunDeadManLoopAsync(stoppingToken);
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var recv = await udp.ReceiveAsync(stoppingToken).ConfigureAwait(false);
                var decoded = GamepadUdpCodec.DecodeInputFrame(recv.Buffer, _sharedKey);
                if (!decoded.IsSuccess)
                {
                    _logger.LogDebug("Dropped UDP frame from {Remote}: {Code}", recv.RemoteEndPoint, decoded.ErrorCode);
                    continue;
                }

                var frame = decoded.Value!;
                var decision = _router.ApplyFrame(frame, DateTimeOffset.UtcNow);
                if (!decision.Accepted) continue;

                if (frame.MessageType == GamepadUdpMessageType.Disconnect)
                    _slotOwners.TryRemove(frame.SlotIndex, out _);
                else
                    _slotOwners[frame.SlotIndex] = (recv.RemoteEndPoint, frame.SessionEpoch);

                if (decision.StateToEmit is not null)
                    await _backend.PushStateAsync(frame.SlotIndex, decision.StateToEmit, stoppingToken).ConfigureAwait(false);
                if (decision.ZeroRumble)
                    SendRumblePacket(frame.SlotIndex, 0, 0);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Clean shutdown
        }
        finally
        {
            _udpClient = null;
            await deadManTask.ConfigureAwait(false);
            await _backend.DisposeAsync().ConfigureAwait(false);
        }
    }

    private void OnBackendRumbleReceived(GamepadRumbleState rumble)
    {
        if (!_rumbleLimiter.ShouldSend(rumble.SlotIndex, rumble.LargeMotor, rumble.SmallMotor, rumble.TimestampUtc))
            return;

        SendRumblePacket(rumble.SlotIndex, rumble.LargeMotor, rumble.SmallMotor);
    }

    private void SendRumblePacket(int slotIndex, byte largeMotor, byte smallMotor)
    {
        var udp = _udpClient;
        if (udp is null || !_slotOwners.TryGetValue(slotIndex, out var owner))
            return;

        var seq = Interlocked.Increment(ref _rumbleSeq);
        var enc = GamepadUdpCodec.EncodeRumbleFrame(
            new GamepadUdpRumbleFrame(slotIndex, largeMotor, smallMotor, owner.Epoch, seq),
            _sharedKey);
        if (!enc.IsSuccess) return;

        try
        {
            udp.Send(enc.Value!, enc.Value!.Length, owner.Endpoint);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed sending rumble packet to slot {Slot}", slotIndex);
        }
    }

    private async Task RunDeadManLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(100));
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                var timedOut = _router.EvaluateDeadManTimeouts(DateTimeOffset.UtcNow);
                foreach (var slotIndex in timedOut)
                {
                    _logger.LogWarning("Gamepad slot {Slot} exceeded dead-man timeout; neutralizing inputs and rumble.", slotIndex);
                    await _backend.PushStateAsync(slotIndex, GamepadInputState.Neutral, ct).ConfigureAwait(false);
                    SendRumblePacket(slotIndex, 0, 0);
                    _slotOwners.TryRemove(slotIndex, out _);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Clean shutdown
        }
    }

    private static byte[] LoadOrCreateSharedKey(string statePath)
    {
        var dir = Path.GetDirectoryName(statePath) ?? AppContext.BaseDirectory;
        var keyPath = Path.Combine(dir, "gamepad.key");
        try
        {
            if (File.Exists(keyPath))
            {
                var bytes = File.ReadAllBytes(keyPath);
                if (bytes.Length == 32) return bytes;
            }
            Directory.CreateDirectory(dir);
            var key = RandomNumberGenerator.GetBytes(32);
            File.WriteAllBytes(keyPath, key);
            return key;
        }
        catch
        {
            return RandomNumberGenerator.GetBytes(32);
        }
    }
}
