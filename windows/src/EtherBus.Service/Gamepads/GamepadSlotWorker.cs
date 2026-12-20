using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using EtherBus.Core;
using EtherBus.Service.Observability;

namespace EtherBus.Service.Gamepads;

/// <summary>
/// Hosted daemon worker managing persistent virtual gamepad slots, authenticated UDP port 3245
/// controller state reception, 100 ms dead-man timeout neutralization, and reverse 30 Hz rumble forwarding.
/// </summary>
public sealed class GamepadSlotWorker : BackgroundService
{
    private const int LeaseRenewalIntervalSeconds = 10;
    private const int LeaseTtlMs = 35_000;
    private const int UdpReceiveErrorBurst = 3;
    private static readonly TimeSpan UdpReceiveErrorBackoff = TimeSpan.FromMilliseconds(100);
    private static readonly JsonSerializerOptions LeaseJsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private sealed record TransportLease(byte[] Key, long RenewedAt);
    private sealed record LeaseGroup(string IdentityKey, IReadOnlyList<string> CandidateHosts, IReadOnlyList<GamepadSlotConfig> Slots);

    private readonly ILogger<GamepadSlotWorker> _logger;
    private readonly ServiceStateStore _stateStore;
    private readonly IVirtualGamepadBackend _backend;
    private readonly GamepadSlotRouter _router = new();
    private readonly RumbleDispatcher _rumbleDispatcher;
    private readonly ConcurrentDictionary<int, (IPEndPoint Endpoint, ulong Epoch)> _slotOwners = new();
    private readonly Dictionary<string, IReadOnlyList<string>> _syncedIdentities = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _reconfigLock = new(1, 1);
    private readonly SemaphoreSlim _routingLock = new(1, 1);
    private readonly byte[] _masterKey;
    private readonly ConcurrentDictionary<string, byte[]> _identityKeys = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<int, TransportLease> _slotKeys = new();
    private readonly RemoteControlClient _controlClient;
    private readonly TimeProvider _clock;
    private readonly long _startedAt;
    private readonly EtherBusTelemetry? _telemetry;
    private readonly LogRateLimiter _udpRejectLogLimiter = new();
    private readonly ConcurrentDictionary<string, ControlHostStatus> _hostStatuses = new(StringComparer.OrdinalIgnoreCase);
    private CancellationToken _serviceStoppingToken;
    private UdpClient? _udpClient;
    private uint _rumbleSeq;
    private volatile string? _configurationError;

    public string? ConfigurationError => _configurationError;

    public GamepadSlotWorker(
        ILogger<GamepadSlotWorker> logger,
        ServiceStateStore stateStore,
        IVirtualGamepadBackend backend,
        RemoteControlClient? controlClient = null,
        TimeProvider? clock = null,
        EtherBusTelemetry? telemetry = null)
    {
        _logger = logger;
        _stateStore = stateStore;
        _backend = backend;
        _masterKey = LoadOrCreateSharedKey(stateStore.StatePath);
        _controlClient = controlClient ?? new RemoteControlClient(new ControlCredentialStore(stateStore));
        _clock = clock ?? TimeProvider.System;
        _startedAt = _clock.GetTimestamp();
        _telemetry = telemetry;
        _telemetry?.RegisterGamepadSlotCountProvider(() => _router.GetStatuses().Count(s => s.State != GamepadSlotState.Unmounted));
        _rumbleDispatcher = new RumbleDispatcher(
            _clock,
            _startedAt,
            SendRumblePacketLocked,
            (slotIndex, ex) => EtherBusLog.GamepadRumbleFlushFailed(_logger, ex, slotIndex),
            maxHz: 30,
            onCoalesced: () => _telemetry?.RecordGamepadRumble("coalesced"));
        _backend.RumbleReceived += OnBackendRumbleReceived;
    }

    public GamepadSlotsResponse GetSlotsResponse()
    {
        var probe = _backend.ProbeAvailability();
        var statuses = _router.GetStatuses();
        return new GamepadSlotsResponse(
            BackendName: _backend.BackendName,
            BackendReady: probe.IsSuccess,
            BackendStatus: probe.IsSuccess ? probe.Value! : probe.ErrorMessage,
            Slots: statuses,
            SupportsRumble: _backend.SupportsRumble,
            Hosts: [.. _hostStatuses.Values.OrderBy(s => s.Host, StringComparer.OrdinalIgnoreCase)]);
    }

    public GamepadLiveStatesResponse GetLiveStatesResponse() =>
        new(_router.GetLiveSnapshots(slotIndex => _slotOwners.ContainsKey(slotIndex)), _clock.GetUtcNow());

    /// <summary>
    /// Fires a bounded (100..450 ms) test rumble pulse to an actively streaming slot without
    /// ever allowing an expiring test timer to cancel newer real game rumble or a newer test pulse.
    /// </summary>
    public Result<bool> TriggerTestRumble(int slotIndex, byte largeMotor, byte smallMotor, int durationMs)
    {
        if (slotIndex is < 1 or > 4)
        {
            return Result<bool>.Fail("INVALID_SLOT", "SlotIndex must be between 1 and 4.");
        }

        if (!_slotOwners.ContainsKey(slotIndex))
        {
            return Result<bool>.Fail("SLOT_NOT_STREAMING", $"Player {slotIndex} is not currently streaming from a remote controller.");
        }

        int clampedDurationMs = Math.Clamp(durationMs, 100, 450);
        long myGeneration = _rumbleDispatcher.SubmitAndAdvanceGeneration(slotIndex, largeMotor, smallMotor);

        if (myGeneration > 0 && (largeMotor > 0 || smallMotor > 0))
        {
            var stopCt = _serviceStoppingToken;
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(clampedDurationMs), _clock, stopCt).ConfigureAwait(false);
                    if (!_rumbleDispatcher.SubmitIfGenerationMatches(slotIndex, myGeneration, 0, 0))
                    {
                        return;
                    }

                    // Send one redundant zero-stop frame 40 ms later for UDP reliability on Linux FF_RUMBLE.
                    await Task.Delay(TimeSpan.FromMilliseconds(40), _clock, stopCt).ConfigureAwait(false);
                    _rumbleDispatcher.SubmitIfGenerationMatches(slotIndex, myGeneration, 0, 0);
                }
                catch (OperationCanceledException)
                {
                    // Service stopping; disposal handles motor cleanup.
                }
            }, CancellationToken.None);
        }

        return Result<bool>.Ok(true);
    }

    public async Task<Result<GamepadSlotsResponse>> ConfigureSlotsAsync(
        IReadOnlyList<GamepadSlotConfig> slots,
        CancellationToken ct,
        GamepadMountOptions? mountOptions = null)
    {
        mountOptions ??= new GamepadMountOptions();
        var validated = GamepadSlotRouter.ValidateSlotSet(slots);
        if (!validated.IsSuccess)
        {
            return Result<GamepadSlotsResponse>.Fail(validated.ErrorCode, validated.ErrorMessage);
        }

        await _reconfigLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var update = _stateStore.Update(state => state with
            {
                Config = (state.Config ?? new ServiceConfig()) with { GamepadSlots = validated.Value! }
            });
            if (!update.IsSuccess)
            {
                return Result<GamepadSlotsResponse>.Fail(update.ErrorCode, update.ErrorMessage);
            }

            // Once persisted, bind local remount to service lifetime so an IPC caller timeout cannot leave slots unmounted.
            var transitionCt = _serviceStoppingToken;
            await _routingLock.WaitAsync(transitionCt).ConfigureAwait(false);
            try
            {
                foreach (int slotIndex in _slotOwners.Keys)
                {
                    StopRumbleAndForgetOwner(slotIndex);
                }

                _identityKeys.Clear();
                _slotKeys.Clear();
                _hostStatuses.Clear();
                var existingSlots = _router.GetStatuses();
                foreach (var existing in existingSlots)
                {
                    await _backend.UnmountSlotAsync(existing.Config.SlotIndex, transitionCt).ConfigureAwait(false);
                }

                _router.ClearSlots();
                if (existingSlots.Count > 0 && validated.Value!.Count > 0)
                {
                    await Task.Delay(250, transitionCt).ConfigureAwait(false);
                }

                var probe = _backend.ProbeAvailability();
                foreach (var slot in validated.Value!)
                {
                    bool slotSupportsRumble = _backend.SupportsRumbleForProfile(slot.Profile);
                    if (!probe.IsSuccess)
                    {
                        _router.RegisterMountedSlot(slot, null, probe.ErrorMessage, slotSupportsRumble);
                        continue;
                    }

                    var mountRes = await _backend.MountSlotAsync(slot, mountOptions, transitionCt).ConfigureAwait(false);
                    if (mountRes.IsSuccess)
                    {
                        _router.RegisterMountedSlot(slot, mountRes.Value, supportsRumble: slotSupportsRumble);
                    }
                    else
                    {
                        _router.RegisterMountedSlot(slot, null, mountRes.ErrorMessage, slotSupportsRumble);
                    }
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

    private async Task SyncBindingsToRemoteHostsAsync(IReadOnlyList<GamepadSlotConfig> slots, CancellationToken ct)
    {
        var hostToFingerprint = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var fingerprintHosts = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
        var pairedResult = _controlClient.Credentials.List();
        if (pairedResult.IsSuccess)
        {
            foreach (var paired in pairedResult.Value!)
            {
                fingerprintHosts[paired.Fingerprint] = paired.Hosts;
                foreach (string knownHost in paired.Hosts)
                {
                    hostToFingerprint[knownHost] = paired.Fingerprint;
                }
            }
        }

        string ResolveIdentityKey(string host) =>
            hostToFingerprint.TryGetValue(host, out string? fingerprint)
                ? $"fp:{fingerprint.ToLowerInvariant()}"
                : $"host:{host.ToLowerInvariant()}";

        var boundSlots = slots
            .Where(s => !string.IsNullOrWhiteSpace(s.BoundHostIp) && !string.IsNullOrWhiteSpace(s.BoundHardwareId))
            .OrderBy(s => s.SlotIndex)
            .ToList();

        var activeGroups = boundSlots
            .GroupBy(s => ResolveIdentityKey(s.BoundHostIp!), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                g => g.Key,
                g =>
                {
                    var ordered = g.OrderBy(s => s.SlotIndex).ToList();
                    var candidates = new List<string>();
                    foreach (var s in ordered)
                    {
                        if (!candidates.Contains(s.BoundHostIp!, StringComparer.OrdinalIgnoreCase))
                        {
                            candidates.Add(s.BoundHostIp!);
                        }
                    }
                    if (g.Key.StartsWith("fp:", StringComparison.OrdinalIgnoreCase) &&
                        fingerprintHosts.TryGetValue(g.Key[3..], out var known))
                    {
                        foreach (string alias in known)
                        {
                            if (!candidates.Contains(alias, StringComparer.OrdinalIgnoreCase))
                            {
                                candidates.Add(alias);
                            }
                        }
                    }
                    return new LeaseGroup(g.Key, candidates, ordered);
                },
                StringComparer.OrdinalIgnoreCase);

        var activeHosts = new HashSet<string>(boundSlots.Select(s => s.BoundHostIp!), StringComparer.OrdinalIgnoreCase);

        var previousSynced = new Dictionary<string, IReadOnlyList<string>>(_syncedIdentities, StringComparer.OrdinalIgnoreCase);
        _syncedIdentities.Clear();
        foreach (var group in activeGroups.Values)
        {
            _syncedIdentities[group.IdentityKey] = group.CandidateHosts;
        }

        var clearingTargets = new Dictionary<string, (string IdentityKey, IReadOnlyList<string> CandidateHosts)>(StringComparer.OrdinalIgnoreCase);
        foreach (var (oldIdentityKey, oldCandidates) in previousSynced)
        {
            string primaryOld = oldCandidates[0];
            string resolvedKey = ResolveIdentityKey(primaryOld);
            if (activeGroups.ContainsKey(oldIdentityKey) || activeGroups.ContainsKey(resolvedKey) || oldCandidates.Any(activeHosts.Contains))
            {
                continue;
            }

            clearingTargets.TryAdd(resolvedKey, (oldIdentityKey, oldCandidates));
        }

        var activePrimaryHosts = new HashSet<string>(activeGroups.Values.Select(g => g.CandidateHosts[0]), StringComparer.OrdinalIgnoreCase);
        foreach (string trackedHost in _hostStatuses.Keys)
        {
            if (!activePrimaryHosts.Contains(trackedHost))
            {
                _hostStatuses.TryRemove(trackedHost, out _);
            }
        }

        bool hasAnyPairedHosts = pairedResult.IsSuccess && pairedResult.Value!.Count > 0;
        var workItems = activeGroups.Values
            .Select(g => (g.IdentityKey, g.CandidateHosts, Slots: (IReadOnlyList<GamepadSlotConfig>?)g.Slots))
            .Concat(clearingTargets.Values.Select(c => (c.IdentityKey, c.CandidateHosts, Slots: (IReadOnlyList<GamepadSlotConfig>?)null)))
            .ToArray();

        await Task.WhenAll(workItems.Select(item =>
            SyncIdentityLeaseAsync(item.IdentityKey, item.CandidateHosts, item.Slots, hasAnyPairedHosts, ct))).ConfigureAwait(false);
    }

    private async Task SyncIdentityLeaseAsync(
        string identityKey,
        IReadOnlyList<string> candidateHosts,
        IReadOnlyList<GamepadSlotConfig>? hostSlots,
        bool hasAnyPairedHosts,
        CancellationToken ct)
    {
        string primaryHost = candidateHosts[0];
        var orderedSlots = (hostSlots ?? [])
            .OrderBy(s => s.SlotIndex)
            .ToList();
        byte[] key = _identityKeys.GetOrAdd(identityKey, _ => CreateRuntimeKey(_masterKey));
        string keyB64 = Convert.ToBase64String(key);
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

        using var leaseSpan = _telemetry?.StartGamepadLeaseRenew(orderedSlots.Count);
        try
        {
            Result<JsonElement> result;
            string attemptedHost = primaryHost;
            if (!hasAnyPairedHosts)
            {
                result = Result<JsonElement>.Fail("NOT_PAIRED", "Pair this host before changing its policy or gamepad slots.");
            }
            else
            {
                result = Result<JsonElement>.Fail("CONTROL_UNAVAILABLE", "No host candidates available.");
                foreach (string candidate in candidateHosts)
                {
                    attemptedHost = candidate;
                    result = await _controlClient.SendAsync(candidate, localIp =>
                    {
                        string configHash = GamepadSlotRouter.ComputeSlotSyncHash(localIp, GamepadUdpCodec.DefaultUdpPort, key, orderedSlots);
                        string payload = JsonSerializer.Serialize(new
                        {
                            targetIp = localIp,
                            udpPort = GamepadUdpCodec.DefaultUdpPort,
                            keyBase64 = keyB64,
                            configHash,
                            leaseTtlMs = LeaseTtlMs,
                            bindings
                        }, LeaseJsonOptions);
                        return $"SET_GAMEPAD_SLOTS {payload}";
                    }, ct).ConfigureAwait(false);

                    if (result.IsSuccess || result.ErrorCode is not ("CONTROL_TIMEOUT" or "CONTROL_UNAVAILABLE"))
                    {
                        break;
                    }
                }
            }

            if (hostSlots is not null)
            {
                _hostStatuses[primaryHost] = new(
                    primaryHost,
                    result.IsSuccess ? null : result.ErrorCode,
                    result.IsSuccess ? "Paired; gamepad lease synchronized." : result.ErrorMessage);
                await _routingLock.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    foreach (var slot in orderedSlots)
                    {
                        if (result.IsSuccess)
                        {
                            _slotKeys[slot.SlotIndex] = new(key, _clock.GetTimestamp());
                        }
                        else if (result.ErrorCode is not ("CONTROL_TIMEOUT" or "CONTROL_UNAVAILABLE"))
                        {
                            StopRumbleAndForgetOwner(slot.SlotIndex);
                            _slotKeys.TryRemove(slot.SlotIndex, out _);
                            await _backend.PushStateAsync(slot.SlotIndex, GamepadInputState.Neutral, ct).ConfigureAwait(false);
                            _identityKeys.TryRemove(identityKey, out _);
                        }
                    }
                }
                finally { _routingLock.Release(); }
            }
            else
            {
                _identityKeys.TryRemove(identityKey, out _);
            }

            _telemetry?.RecordGamepadLeaseRenewal(result.IsSuccess);
            leaseSpan?.SetTag("etherbus.outcome", result.IsSuccess ? "ok" : "error");
            if (!result.IsSuccess)
            {
                leaseSpan?.SetStatus(ActivityStatusCode.Error, result.ErrorCode);
                EtherBusLog.GamepadLeaseSyncFailed(_logger, attemptedHost, result.ErrorCode);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            _telemetry?.RecordGamepadLeaseRenewal(false);
            leaseSpan?.SetTag("etherbus.outcome", "error");
            leaseSpan?.SetStatus(ActivityStatusCode.Error, ex.GetType().Name);
            EtherBusLog.GamepadLeaseSyncException(_logger, ex, primaryHost);
            if (hostSlots is not null)
            {
                _hostStatuses[primaryHost] = new(primaryHost, "CONTROL_UNAVAILABLE", "Gamepad lease could not be synchronized.");
            }
        }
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
                _identityKeys.Clear();
                _router.ClearSlots();
                foreach (var slot in slots)
                {
                    _router.RegisterMountedSlot(slot.Config, slot.ObservedOsSlotIndex, slot.ConflictReason, slot.SupportsRumble);
                }
            }
            finally { _routingLock.Release(); }
            await SyncBindingsToRemoteHostsAsync([.. slots.Select(s => s.Config)], ct).ConfigureAwait(false);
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
        {
            return Result<bool>.Fail("INVALID_SLOT", "SlotIndex must be 1..4.");
        }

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
        _serviceStoppingToken = stoppingToken;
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
                    EtherBusLog.GamepadPersistedConfigFailed(_logger, configured.ErrorCode, configured.ErrorMessage);
                }
            }

            using var udp = new UdpClient(Socket.OSSupportsIPv6 ? AddressFamily.InterNetworkV6 : AddressFamily.InterNetwork);
            if (Socket.OSSupportsIPv6)
            {
                udp.Client.DualMode = true;
            }

            udp.Client.Bind(new IPEndPoint(Socket.OSSupportsIPv6 ? IPAddress.IPv6Any : IPAddress.Any, GamepadUdpCodec.DefaultUdpPort));
            if (OperatingSystem.IsWindows())
            {
                // ICMP Port Unreachable must not end reception when a remote host restarts.
                const int sioUdpConnReset = -1744830452;
                udp.Client.IOControl(sioUdpConnReset, [0], null);
            }
            _udpClient = udp;
            EtherBusLog.GamepadWorkerListening(_logger, GamepadUdpCodec.DefaultUdpPort, _backend.BackendName);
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
            {
                throw new InvalidOperationException("A gamepad worker loop stopped unexpectedly.");
            }
        }
        finally
        {
            _udpClient = null;
            _backend.RumbleReceived -= OnBackendRumbleReceived;
            _rumbleDispatcher.Dispose();
            await _backend.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task ReceiveAsync(UdpClient udp, CancellationToken ct)
    {
        byte[] recvBuffer = new byte[256];
        EndPoint anyRemote = new IPEndPoint(Socket.OSSupportsIPv6 ? IPAddress.IPv6Any : IPAddress.Any, 0);
        int consecutiveSocketErrors = 0;
        while (!ct.IsCancellationRequested)
        {
            SocketReceiveFromResult recv;
            try
            {
                recv = await udp.Client.ReceiveFromAsync(recvBuffer, SocketFlags.None, anyRemote, ct).ConfigureAwait(false);
                consecutiveSocketErrors = 0;
            }
            catch (SocketException ex)
            {
                EtherBusLog.GamepadUdpTransientError(_logger, ex, GamepadUdpCodec.DefaultUdpPort);
                // A lone error (for example an ICMP port-unreachable reset) retries immediately;
                // a persistent fault backs off instead of spinning a core.
                if (++consecutiveSocketErrors > UdpReceiveErrorBurst)
                {
                    await Task.Delay(UdpReceiveErrorBackoff, ct).ConfigureAwait(false);
                }

                continue;
            }
            await _routingLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var decoded = DecodeAuthenticatedFrame(recvBuffer.AsSpan(0, recv.ReceivedBytes));
                if (!decoded.IsSuccess)
                {
                    string rejectOutcome = decoded.ErrorCode switch
                    {
                        "AUTH_FAILED" or "LEASE_REQUIRED" => "invalid_hmac",
                        _ => "malformed"
                    };
                    _telemetry?.RecordGamepadPacket(rejectOutcome);
                    long nowMs = (long)_clock.GetElapsedTime(_startedAt).TotalMilliseconds;
                    if (_udpRejectLogLimiter.TryAcquire(rejectOutcome, nowMs, out long suppressed))
                    {
                        EtherBusLog.GamepadUdpFrameDropped(_logger, decoded.ErrorCode, suppressed);
                        if (string.Equals(rejectOutcome, "invalid_hmac", StringComparison.Ordinal))
                        {
                            EtherBusEventSource.Log.SecurityRejection("udp-gamepad", decoded.ErrorCode);
                        }
                    }
                    continue;
                }

                var frame = decoded.Value!;
                var decision = _router.ApplyFrame(frame, _clock.GetUtcNow(), _clock.GetElapsedTime(_startedAt));
                if (!decision.Accepted)
                {
                    string dropOutcome = decision.DropReason switch
                    {
                        "REDUNDANT_DISCONNECT" => "redundant_disconnect",
                        string r when r.Contains("slot", StringComparison.OrdinalIgnoreCase) => "unmapped_slot",
                        _ => "replay"
                    };
                    _telemetry?.RecordGamepadPacket(dropOutcome);
                    continue;
                }

                _telemetry?.RecordGamepadPacket("accepted");

                if (decision.ZeroRumble)
                {
                    StopRumbleAndForgetOwner(frame.SlotIndex);
                }
                else if (recv.RemoteEndPoint is IPEndPoint remoteEndPoint)
                {
                    _rumbleDispatcher.RunLocked(() => _slotOwners[frame.SlotIndex] = (remoteEndPoint, frame.SessionEpoch));
                }

                if (decision.StateToEmit is not null)
                {
                    await _backend.PushStateAsync(frame.SlotIndex, decision.StateToEmit, ct).ConfigureAwait(false);
                }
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
        {
            return Result<GamepadUdpInputFrame>.Fail("BAD_LENGTH", "Invalid gamepad frame length.");
        }
        // The untrusted slot only selects a key; DecodeInputFrame authenticates the entire header.
        if (!_slotKeys.TryGetValue(datagram[4], out var lease) ||
            _clock.GetElapsedTime(lease.RenewedAt).TotalMilliseconds > LeaseTtlMs)
        {
            return Result<GamepadUdpInputFrame>.Fail("LEASE_REQUIRED", "No current paired gamepad lease.");
        }

        return GamepadUdpCodec.DecodeInputFrame(datagram, lease.Key);
    }

    private void OnBackendRumbleReceived(GamepadRumbleState rumble) =>
        _rumbleDispatcher.Submit(rumble.SlotIndex, rumble.LargeMotor, rumble.SmallMotor);

    private void StopRumbleAndForgetOwner(int slotIndex) =>
        _rumbleDispatcher.StopAndRunLocked(slotIndex, () => _slotOwners.TryRemove(slotIndex, out _));

    private void SendRumblePacketLocked(int slotIndex, byte largeMotor, byte smallMotor)
    {
        var udp = _udpClient;
        if (udp is null || !_slotOwners.TryGetValue(slotIndex, out var owner) ||
            !_slotKeys.TryGetValue(slotIndex, out var lease))
        {
            return;
        }

        if ((largeMotor != 0 || smallMotor != 0) &&
            _clock.GetElapsedTime(lease.RenewedAt).TotalMilliseconds > LeaseTtlMs)
        {
            return;
        }

        uint seq = Interlocked.Increment(ref _rumbleSeq);
        var enc = GamepadUdpCodec.EncodeRumbleFrame(
            new GamepadUdpRumbleFrame(slotIndex, largeMotor, smallMotor, owner.Epoch, seq),
            lease.Key);
        if (!enc.IsSuccess)
        {
            return;
        }

        try
        {
            udp.Send(enc.Value!, enc.Value!.Length, owner.Endpoint);
            _telemetry?.RecordGamepadRumble("sent");
        }
        catch (Exception ex)
        {
            _telemetry?.RecordGamepadRumble("send_error");
            EtherBusLog.GamepadRumbleSendFailed(_logger, ex, slotIndex);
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
                    foreach (int slotIndex in timedOut)
                    {
                        _telemetry?.RecordGamepadDeadman(slotIndex);
                        EtherBusLog.GamepadDeadManTimeout(_logger, slotIndex);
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

    public override void Dispose()
    {
        _backend.RumbleReceived -= OnBackendRumbleReceived;
        _rumbleDispatcher.Dispose();
        base.Dispose();
    }

    internal static byte[] LoadOrCreateSharedKey(string statePath)
    {
        string dir = Path.GetDirectoryName(statePath) ?? AppContext.BaseDirectory;
        string keyPath = Path.Combine(dir, "gamepad.key");
        if (File.Exists(keyPath))
        {
            byte[] existing = File.ReadAllBytes(keyPath);
            if (existing.Length != 32)
            {
                throw new InvalidDataException($"Gamepad key at '{keyPath}' must contain exactly 32 bytes.");
            }

            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(keyPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }

            return existing;
        }

        PrivateStateFile.CreateDirectory(dir);
        byte[] key = RandomNumberGenerator.GetBytes(32);
        PrivateStateFile.WriteAtomic(keyPath, key, overwrite: false);
        return key;
    }

    internal static byte[] CreateRuntimeKey(byte[] masterKey) =>
        HMACSHA256.HashData(masterKey, RandomNumberGenerator.GetBytes(32));
}
