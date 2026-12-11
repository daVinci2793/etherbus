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
    private readonly HashSet<string> _syncedHosts = new(StringComparer.OrdinalIgnoreCase);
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
            var existingSlots = _router.GetStatuses();
            foreach (var existing in existingSlots)
                await _backend.UnmountSlotAsync(existing.Config.SlotIndex, ct).ConfigureAwait(false);
            _router.ClearSlots();
            _slotOwners.Clear();
            if (existingSlots.Count > 0 && validated.Value!.Count > 0)
                await Task.Delay(250, ct).ConfigureAwait(false);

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

            await SyncBindingsToRemoteHostsAsync(validated.Value!, ct).ConfigureAwait(false);
            return Result<GamepadSlotsResponse>.Ok(GetSlotsResponse());
        }
        finally
        {
            _reconfigLock.Release();
        }
    }

    private const int LeaseRenewalIntervalSeconds = 10;
    private const int LeaseTtlMs = 35_000;

    private async Task SyncBindingsToRemoteHostsAsync(IReadOnlyList<GamepadSlotConfig> slots, CancellationToken ct)
    {
        var byHost = slots
            .Where(s => !string.IsNullOrWhiteSpace(s.BoundHostIp) && !string.IsNullOrWhiteSpace(s.BoundHardwareId))
            .GroupBy(s => s.BoundHostIp!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

        var allHosts = new HashSet<string>(_syncedHosts, StringComparer.OrdinalIgnoreCase);
        foreach (var h in byHost.Keys)
        {
            allHosts.Add(h);
            _syncedHosts.Add(h);
        }

        var keyB64 = Convert.ToBase64String(_sharedKey);
        foreach (var hostIp in allHosts)
        {
            byHost.TryGetValue(hostIp, out var hostSlots);
            var orderedSlots = (hostSlots ?? new List<GamepadSlotConfig>())
                .OrderBy(s => s.SlotIndex)
                .ToList();
            var bindings = orderedSlots
                .Select(s => new
                {
                    slotIndex = s.SlotIndex,
                    hardwareId = s.BoundHardwareId!.ToLowerInvariant(),
                    serial = s.BoundSerial,
                    label = s.Label,
                    profile = s.Profile.ToString()
                })
                .ToArray();

            try
            {
                using var tcp = new TcpClient();
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(2));
                await tcp.ConnectAsync(hostIp, 3241, cts.Token).ConfigureAwait(false);

                var localIp = (tcp.Client.LocalEndPoint as IPEndPoint)?.Address.MapToIPv4().ToString() ?? string.Empty;
                var configHash = GamepadSlotRouter.ComputeSlotSyncHash(localIp, GamepadUdpCodec.DefaultUdpPort, _sharedKey, orderedSlots);
                var payload = System.Text.Json.JsonSerializer.Serialize(new
                {
                    targetIp = localIp,
                    udpPort = GamepadUdpCodec.DefaultUdpPort,
                    keyBase64 = keyB64,
                    configHash,
                    leaseTtlMs = LeaseTtlMs,
                    bindings
                }, new System.Text.Json.JsonSerializerOptions
                {
                    DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
                });

                await using var stream = tcp.GetStream();
                var lineBytes = System.Text.Encoding.UTF8.GetBytes($"SET_GAMEPAD_SLOTS {payload}\n");
                await stream.WriteAsync(lineBytes, cts.Token).ConfigureAwait(false);
                await stream.FlushAsync(cts.Token).ConfigureAwait(false);
                _logger.LogDebug("Synced {Count} persistent gamepad slot binding(s) to {Host}:3241 (hash={Hash}, ttl={Ttl}ms).",
                    bindings.Length, hostIp, configHash[..8], LeaseTtlMs);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Could not push SET_GAMEPAD_SLOTS to {Host}:3241 (host may be offline).", hostIp);
            }
        }
    }

    private async Task RunLeaseRenewalLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(LeaseRenewalIntervalSeconds));
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                await _reconfigLock.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    var currentSlots = _router.GetStatuses().Select(s => s.Config).ToList();
                    if (currentSlots.Any(s => !string.IsNullOrWhiteSpace(s.BoundHostIp) && !string.IsNullOrWhiteSpace(s.BoundHardwareId)))
                    {
                        await SyncBindingsToRemoteHostsAsync(currentSlots, ct).ConfigureAwait(false);
                    }
                }
                finally
                {
                    _reconfigLock.Release();
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Normal shutdown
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
        if (OperatingSystem.IsWindows())
        {
            // Disable SIO_UDP_CONNRESET (0x9800000C) so ICMP Port Unreachable from a restarting
            // remote host never throws WSAECONNRESET (10054) and kills ReceiveAsync.
            const int SIO_UDP_CONNRESET = -1744830452;
            udp.Client.IOControl(SIO_UDP_CONNRESET, [0], null);
        }
        _udpClient = udp;
        _logger.LogInformation("GamepadSlotWorker listening on UDP {Port} using {Backend}.", GamepadUdpCodec.DefaultUdpPort, _backend.BackendName);

        var deadManTask = RunDeadManLoopAsync(stoppingToken);
        var leaseRenewalTask = RunLeaseRenewalLoopAsync(stoppingToken);
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                UdpReceiveResult recv;
                try
                {
                    recv = await udp.ReceiveAsync(stoppingToken).ConfigureAwait(false);
                }
                catch (SocketException ex)
                {
                    _logger.LogDebug(ex, "Transient UDP socket error on port {Port}; continuing.", GamepadUdpCodec.DefaultUdpPort);
                    continue;
                }
                var decoded = GamepadUdpCodec.DecodeInputFrame(recv.Buffer, _sharedKey);
                if (!decoded.IsSuccess)
                {
                    _logger.LogDebug("Dropped UDP frame from {Remote}: {Code}", recv.RemoteEndPoint, decoded.ErrorCode);
                    continue;
                }

                var frame = decoded.Value!;
                var decision = _router.ApplyFrame(frame, DateTimeOffset.UtcNow);
                if (!decision.Accepted) continue;

                if (decision.StateToEmit is not null)
                    await _backend.PushStateAsync(frame.SlotIndex, decision.StateToEmit, stoppingToken).ConfigureAwait(false);
                if (decision.ZeroRumble)
                    SendRumblePacket(frame.SlotIndex, 0, 0);

                if (frame.MessageType == GamepadUdpMessageType.Disconnect)
                    _slotOwners.TryRemove(frame.SlotIndex, out _);
                else
                    _slotOwners[frame.SlotIndex] = (recv.RemoteEndPoint, frame.SessionEpoch);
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
            await leaseRenewalTask.ConfigureAwait(false);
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
