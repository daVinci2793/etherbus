using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using EtherBus.Core;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace EtherBus.Service.Gamepads;

/// <summary>
/// Thread-safe 30 Hz rumble rate-limiter. Motor stops are sent immediately; non-zero updates
/// inside the interval are coalesced so the latest requested level is sent when it elapses.
/// </summary>
public sealed class RumbleRateLimiter
{
    private readonly TimeSpan _minInterval;
    private readonly Dictionary<int, TimeSpan> _lastSent = new();
    private readonly Dictionary<int, (byte Large, byte Small)> _pending = new();
    private readonly Lock _gate = new();

    public RumbleRateLimiter(int maxHz = 30)
    {
        _minInterval = TimeSpan.FromMilliseconds(1000.0 / Math.Clamp(maxHz, 1, 120));
    }

    /// <summary>
    /// Returns <see cref="RumbleSubmission.SendNow"/> when the update may be sent immediately.
    /// Otherwise the update becomes the slot's pending level; <see cref="RumbleSubmission.FlushAfter"/>
    /// is set only when the caller must schedule a flush for a newly pending slot.
    /// </summary>
    public RumbleSubmission Submit(int slotIndex, byte largeMotor, byte smallMotor, TimeSpan elapsed)
    {
        lock (_gate)
        {
            if ((largeMotor != 0 || smallMotor != 0) &&
                _lastSent.TryGetValue(slotIndex, out var prev) && elapsed - prev < _minInterval)
            {
                var flushNeeded = !_pending.ContainsKey(slotIndex);
                _pending[slotIndex] = (largeMotor, smallMotor);
                return new(false, flushNeeded ? _minInterval - (elapsed - prev) : null);
            }

            _pending.Remove(slotIndex);
            _lastSent[slotIndex] = elapsed;
            return new(true, null);
        }
    }

    /// <summary>Takes the slot's pending level once its interval has elapsed.</summary>
    public RumbleFlush TakeDue(int slotIndex, TimeSpan elapsed)
    {
        lock (_gate)
        {
            if (!_pending.TryGetValue(slotIndex, out var pending)) return new(false, false, default);
            if (_lastSent.TryGetValue(slotIndex, out var prev) && elapsed - prev < _minInterval) return new(true, false, default);
            _pending.Remove(slotIndex);
            _lastSent[slotIndex] = elapsed;
            return new(true, true, pending);
        }
    }

    public void Cancel(int slotIndex)
    {
        lock (_gate)
            _pending.Remove(slotIndex);
    }
}

public readonly record struct RumbleSubmission(bool SendNow, TimeSpan? FlushAfter);

public readonly record struct RumbleFlush(bool Pending, bool Due, (byte Large, byte Small) Level);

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
    private readonly SemaphoreSlim _routingLock = new(1, 1);
    private readonly Lock _rumbleSendGate = new();
    private readonly byte[] _masterKey;
    private sealed record TransportLease(byte[] Key, long RenewedAt);
    private readonly ConcurrentDictionary<string, byte[]> _hostKeys = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<int, TransportLease> _slotKeys = new();
    private readonly RemoteControlClient _controlClient;
    private readonly TimeProvider _clock;
    private readonly long _startedAt;
    private readonly ConcurrentDictionary<string, ControlHostStatus> _hostStatuses = new(StringComparer.OrdinalIgnoreCase);
    private UdpClient? _udpClient;
    private uint _rumbleSeq;
    private volatile string? _configurationError;

    public string? ConfigurationError => _configurationError;

    public GamepadSlotWorker(
        ILogger<GamepadSlotWorker> logger,
        ServiceStateStore stateStore,
        IVirtualGamepadBackend backend,
        RemoteControlClient? controlClient = null,
        TimeProvider? clock = null)
    {
        _logger = logger;
        _stateStore = stateStore;
        _backend = backend;
        _masterKey = LoadOrCreateSharedKey(stateStore.StatePath);
        _controlClient = controlClient ?? new RemoteControlClient(new ControlCredentialStore(stateStore));
        _clock = clock ?? TimeProvider.System;
        _startedAt = _clock.GetTimestamp();
        _backend.RumbleReceived += OnBackendRumbleReceived;
    }

    public GamepadSlotsResponse GetSlotsResponse()
    {
        var probe = _backend.ProbeAvailability();
        return new GamepadSlotsResponse(
            BackendName: _backend.BackendName,
            BackendReady: probe.IsSuccess,
            BackendStatus: probe.IsSuccess ? probe.Value! : probe.ErrorMessage,
            Slots: _router.GetStatuses(),
            SupportsRumble: _backend.SupportsRumble,
            Hosts: _hostStatuses.Values.OrderBy(s => s.Host, StringComparer.OrdinalIgnoreCase).ToArray());
    }

    public async Task<Result<GamepadSlotsResponse>> ConfigureSlotsAsync(IReadOnlyList<GamepadSlotConfig> slots, CancellationToken ct)
    {
        var validated = GamepadSlotRouter.ValidateSlotSet(slots);
        if (!validated.IsSuccess)
            return Result<GamepadSlotsResponse>.Fail(validated.ErrorCode, validated.ErrorMessage);

        await _reconfigLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var update = _stateStore.Update(state => state with
            {
                Config = (state.Config ?? new ServiceConfig()) with { GamepadSlots = validated.Value! }
            });
            if (!update.IsSuccess)
                return Result<GamepadSlotsResponse>.Fail(update.ErrorCode, update.ErrorMessage);

            await _routingLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                foreach (var slotIndex in _slotOwners.Keys)
                    StopRumbleAndForgetOwner(slotIndex);
                _hostKeys.Clear();
                _slotKeys.Clear();
                _hostStatuses.Clear();
                var existingSlots = _router.GetStatuses();
                foreach (var existing in existingSlots)
                    await _backend.UnmountSlotAsync(existing.Config.SlotIndex, ct).ConfigureAwait(false);
                _router.ClearSlots();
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
            }
            finally
            {
                _routingLock.Release();
            }

            await SyncBindingsToRemoteHostsAsync(validated.Value!, ct).ConfigureAwait(false);
            _configurationError = null;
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
        _syncedHosts.Clear();
        foreach (var h in byHost.Keys)
        {
            allHosts.Add(h);
            _syncedHosts.Add(h);
        }

        await Task.WhenAll(allHosts.Select(async hostIp =>
        {
            byHost.TryGetValue(hostIp, out var hostSlots);
            var orderedSlots = (hostSlots ?? new List<GamepadSlotConfig>())
                .OrderBy(s => s.SlotIndex)
                .ToList();
            var key = _hostKeys.GetOrAdd(hostIp, _ => CreateRuntimeKey(_masterKey));
            var keyB64 = Convert.ToBase64String(key);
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
                var result = await _controlClient.SendAsync(hostIp, localIp =>
                {
                    var configHash = GamepadSlotRouter.ComputeSlotSyncHash(localIp, GamepadUdpCodec.DefaultUdpPort, key, orderedSlots);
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
                    return $"SET_GAMEPAD_SLOTS {payload}";
                }, ct).ConfigureAwait(false);
                if (hostSlots is not null)
                {
                    _hostStatuses[hostIp] = new(hostIp, result.IsSuccess ? null : result.ErrorCode,
                        result.IsSuccess ? "Paired; gamepad lease synchronized." : result.ErrorMessage);
                    await _routingLock.WaitAsync(ct).ConfigureAwait(false);
                    try
                    {
                        foreach (var slot in orderedSlots)
                        {
                            if (result.IsSuccess)
                                _slotKeys[slot.SlotIndex] = new(key, _clock.GetTimestamp());
                            else if (result.ErrorCode is not ("CONTROL_TIMEOUT" or "CONTROL_UNAVAILABLE"))
                            {
                                StopRumbleAndForgetOwner(slot.SlotIndex);
                                _slotKeys.TryRemove(slot.SlotIndex, out _);
                                await _backend.PushStateAsync(slot.SlotIndex, GamepadInputState.Neutral, ct).ConfigureAwait(false);
                                _hostKeys.TryRemove(hostIp, out _);
                            }
                        }
                    }
                    finally { _routingLock.Release(); }
                }
                else _hostKeys.TryRemove(hostIp, out _);
                if (!result.IsSuccess)
                    _logger.LogDebug("Gamepad lease sync to {Host} failed: {Code}", hostIp, result.ErrorCode);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception)
            {
                if (hostSlots is not null)
                    _hostStatuses[hostIp] = new(hostIp, "CONTROL_UNAVAILABLE", "Gamepad lease could not be synchronized.");
            }
        })).ConfigureAwait(false);
    }

    public async Task RefreshControlAuthorizationAsync(CancellationToken ct)
    {
        await _reconfigLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            IReadOnlyList<GamepadSlotStatus> slots;
            await _routingLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                slots = _router.GetStatuses();
                foreach (var slot in slots)
                {
                    StopRumbleAndForgetOwner(slot.Config.SlotIndex);
                    await _backend.PushStateAsync(slot.Config.SlotIndex, GamepadInputState.Neutral, ct).ConfigureAwait(false);
                }
                _slotKeys.Clear();
                _hostKeys.Clear();
                _router.ClearSlots();
                foreach (var slot in slots)
                    _router.RegisterMountedSlot(slot.Config, slot.ObservedOsSlotIndex, slot.ConflictReason);
            }
            finally { _routingLock.Release(); }
            await SyncBindingsToRemoteHostsAsync(slots.Select(s => s.Config).ToArray(), ct).ConfigureAwait(false);
        }
        finally { _reconfigLock.Release(); }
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

        await _routingLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            StopRumbleAndForgetOwner(slotIndex);
            await _backend.PushStateAsync(slotIndex, GamepadInputState.Neutral, ct).ConfigureAwait(false);
            return Result<bool>.Ok(true);
        }
        finally { _routingLock.Release(); }
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        WorkerSupervision.RunAsync(RunAsync, _logger, stoppingToken);

    private async Task RunAsync(CancellationToken stoppingToken)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        try
        {
            var loaded = _stateStore.Load();
            var configuredSlots = loaded.IsSuccess ? loaded.Value!.Config?.GamepadSlots ?? [] : [];
            if (configuredSlots.Count > 0)
            {
                var configured = await ConfigureSlotsAsync(configuredSlots, stoppingToken).ConfigureAwait(false);
                if (!configured.IsSuccess)
                {
                    _configurationError = configured.ErrorMessage;
                    _logger.LogError("Persisted gamepad slots could not be configured: {ErrorCode} {ErrorMessage}",
                        configured.ErrorCode, configured.ErrorMessage);
                }
            }

            using var udp = new UdpClient(Socket.OSSupportsIPv6 ? AddressFamily.InterNetworkV6 : AddressFamily.InterNetwork);
            if (Socket.OSSupportsIPv6) udp.Client.DualMode = true;
            udp.Client.Bind(new IPEndPoint(Socket.OSSupportsIPv6 ? IPAddress.IPv6Any : IPAddress.Any, GamepadUdpCodec.DefaultUdpPort));
            if (OperatingSystem.IsWindows())
            {
                // ICMP Port Unreachable must not end reception when a remote host restarts.
                const int sioUdpConnReset = -1744830452;
                udp.Client.IOControl(sioUdpConnReset, [0], null);
            }
            _udpClient = udp;
            _logger.LogInformation("GamepadSlotWorker listening on UDP {Port} using {Backend}.", GamepadUdpCodec.DefaultUdpPort, _backend.BackendName);
            var receiving = ReceiveAsync(udp, lifetime.Token);
            var deadMan = RunDeadManLoopAsync(lifetime.Token);
            var leases = RunLeaseRenewalLoopAsync(lifetime.Token);
            try
            {
                await Task.WhenAny(receiving, deadMan, leases).ConfigureAwait(false);
            }
            finally
            {
                lifetime.Cancel();
                await Task.WhenAll(receiving, deadMan, leases).ConfigureAwait(false);
            }
            if (!stoppingToken.IsCancellationRequested)
                throw new InvalidOperationException("A gamepad worker loop stopped unexpectedly.");
        }
        finally
        {
            _udpClient = null;
            _backend.RumbleReceived -= OnBackendRumbleReceived;
            await _backend.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task ReceiveAsync(UdpClient udp, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            UdpReceiveResult recv;
            try
            {
                recv = await udp.ReceiveAsync(ct).ConfigureAwait(false);
            }
            catch (SocketException ex)
            {
                _logger.LogDebug(ex, "Transient UDP socket error on port {Port}; continuing.", GamepadUdpCodec.DefaultUdpPort);
                continue;
            }
            await _routingLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var decoded = DecodeAuthenticatedFrame(recv.Buffer);
                if (!decoded.IsSuccess)
                {
                    _logger.LogDebug("Dropped UDP frame from {Remote}: {Code}", recv.RemoteEndPoint, decoded.ErrorCode);
                    continue;
                }

                var frame = decoded.Value!;
                var decision = _router.ApplyFrame(frame, _clock.GetUtcNow(), _clock.GetElapsedTime(_startedAt));
                if (!decision.Accepted) continue;

                if (decision.ZeroRumble)
                    StopRumbleAndForgetOwner(frame.SlotIndex);
                else
                {
                    lock (_rumbleSendGate)
                        _slotOwners[frame.SlotIndex] = (recv.RemoteEndPoint, frame.SessionEpoch);
                }
                if (decision.StateToEmit is not null)
                    await _backend.PushStateAsync(frame.SlotIndex, decision.StateToEmit, ct).ConfigureAwait(false);
            }
            finally
            {
                _routingLock.Release();
            }
        }
    }

    internal Result<GamepadUdpInputFrame> DecodeAuthenticatedFrame(ReadOnlySpan<byte> datagram)
    {
        if (datagram.Length != GamepadUdpCodec.InputFrameLength)
            return Result<GamepadUdpInputFrame>.Fail("BAD_LENGTH", "Invalid gamepad frame length.");
        // The untrusted slot only selects a key; DecodeInputFrame authenticates the entire header.
        if (!_slotKeys.TryGetValue(datagram[4], out var lease) ||
            _clock.GetElapsedTime(lease.RenewedAt).TotalMilliseconds > LeaseTtlMs)
            return Result<GamepadUdpInputFrame>.Fail("LEASE_REQUIRED", "No current paired gamepad lease.");
        return GamepadUdpCodec.DecodeInputFrame(datagram, lease.Key);
    }

    private void OnBackendRumbleReceived(GamepadRumbleState rumble)
    {
        var submission = _rumbleLimiter.Submit(rumble.SlotIndex, rumble.LargeMotor, rumble.SmallMotor, _clock.GetElapsedTime(_startedAt));
        if (submission.SendNow)
            SendRumblePacket(rumble.SlotIndex, rumble.LargeMotor, rumble.SmallMotor);
        else if (submission.FlushAfter is { } delay)
            _ = FlushPendingRumbleAsync(rumble.SlotIndex, delay);
    }

    private async Task FlushPendingRumbleAsync(int slotIndex, TimeSpan delay)
    {
        try
        {
            for (var attempt = 0; attempt < 4; attempt++)
            {
                await Task.Delay(delay, _clock).ConfigureAwait(false);
                switch (_rumbleLimiter.TakeDue(slotIndex, _clock.GetElapsedTime(_startedAt)))
                {
                    case { Due: true, Level: var level }:
                        SendRumblePacket(slotIndex, level.Large, level.Small);
                        return;
                    case { Pending: false }:
                        return;
                }
                delay = TimeSpan.FromMilliseconds(2);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed flushing coalesced rumble for slot {Slot}", slotIndex);
        }
    }

    private void SendRumblePacket(int slotIndex, byte largeMotor, byte smallMotor)
    {
        lock (_rumbleSendGate)
            SendRumblePacketLocked(slotIndex, largeMotor, smallMotor);
    }

    private void StopRumbleAndForgetOwner(int slotIndex)
    {
        _rumbleLimiter.Cancel(slotIndex);
        lock (_rumbleSendGate)
        {
            SendRumblePacketLocked(slotIndex, 0, 0);
            _slotOwners.TryRemove(slotIndex, out _);
        }
    }

    private void SendRumblePacketLocked(int slotIndex, byte largeMotor, byte smallMotor)
    {
        var udp = _udpClient;
        if (udp is null || !_slotOwners.TryGetValue(slotIndex, out var owner) ||
            !_slotKeys.TryGetValue(slotIndex, out var lease))
            return;
        if ((largeMotor != 0 || smallMotor != 0) &&
            _clock.GetElapsedTime(lease.RenewedAt).TotalMilliseconds > LeaseTtlMs)
            return;

        var seq = Interlocked.Increment(ref _rumbleSeq);
        var enc = GamepadUdpCodec.EncodeRumbleFrame(
            new GamepadUdpRumbleFrame(slotIndex, largeMotor, smallMotor, owner.Epoch, seq),
            lease.Key);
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
                await _routingLock.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    var timedOut = _router.EvaluateDeadManTimeouts(_clock.GetElapsedTime(_startedAt));
                    foreach (var slotIndex in timedOut)
                    {
                        _logger.LogWarning("Gamepad slot {Slot} exceeded dead-man timeout; neutralizing inputs and rumble.", slotIndex);
                        StopRumbleAndForgetOwner(slotIndex);
                        await _backend.PushStateAsync(slotIndex, GamepadInputState.Neutral, ct).ConfigureAwait(false);
                    }
                }
                finally { _routingLock.Release(); }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Clean shutdown
        }
    }

    internal static byte[] LoadOrCreateSharedKey(string statePath)
    {
        var dir = Path.GetDirectoryName(statePath) ?? AppContext.BaseDirectory;
        var keyPath = Path.Combine(dir, "gamepad.key");
        if (File.Exists(keyPath))
        {
            var existing = File.ReadAllBytes(keyPath);
            if (existing.Length != 32)
                throw new InvalidDataException($"Gamepad key at '{keyPath}' must contain exactly 32 bytes.");
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(keyPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            return existing;
        }

        PrivateStateFile.CreateDirectory(dir);
        var key = RandomNumberGenerator.GetBytes(32);
        PrivateStateFile.WriteAtomic(keyPath, key, overwrite: false);
        return key;
    }

    internal static byte[] CreateRuntimeKey(byte[] masterKey) =>
        HMACSHA256.HashData(masterKey, RandomNumberGenerator.GetBytes(32));
}
