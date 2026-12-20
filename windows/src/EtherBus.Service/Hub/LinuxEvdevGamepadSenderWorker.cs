using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading.Channels;
using EtherBus.Core;
using EtherBus.Service.Observability;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace EtherBus.Service.Hub;

/// <summary>
/// Headless Linux evdev gamepad sender worker. Holds authoritative PC-pushed gamepad slot leases
/// strictly in memory, reconciles connected USB and Bluetooth physical gamepads via hotplug and
/// periodic checks, streams authenticated 56-byte EBGP UDP 3245 input frames, and applies
/// authenticated 36-byte EBRB reverse rumble frames via Linux EV_FF.
/// </summary>
public sealed class LinuxEvdevGamepadSenderWorker(
    ILogger<LinuxEvdevGamepadSenderWorker> logger,
    ILinuxEvdevEnumerator enumerator,
    ILinuxEvdevStreamAdapter streamAdapter,
    TimeProvider? timeProvider = null) : BackgroundService, IGamepadLeaseCoordinator
{
    private const int PollTimeoutMs = 20;
    private const int HeartbeatIntervalMs = 100;
    private const uint SequenceRolloverThreshold = 0xFFFF_0000u;

    private readonly ILogger<LinuxEvdevGamepadSenderWorker> _logger = logger;
    private readonly ILinuxEvdevEnumerator _enumerator = enumerator;
    private readonly ILinuxEvdevStreamAdapter _streamAdapter = streamAdapter;
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private readonly Lock _leaseLock = new();
    private readonly Channel<bool> _reconcileSignals = Channel.CreateBounded<bool>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropOldest });

    private GamepadLeaseSnapshot _lease = GamepadLeaseSnapshot.Empty;
    private byte[]? _activeKey;
    private byte[]? _activeRumbleKey;
    private UdpClient? _leaseUdpClient;
    private CancellationTokenSource? _rumbleCts;
    private Task? _rumbleTask;

    private readonly ConcurrentDictionary<int, ActiveSlotStream> _activeStreams = new();
    private readonly Dictionary<int, GamepadSlotStreamState> _slotStates = new();
    private readonly Dictionary<int, string?> _slotErrors = new();
    private readonly Dictionary<int, (string DeviceKey, string Name, bool SupportsRumble)> _slotMatches = new();
    private volatile PhysicalGamepadDescriptor[] _detectedSnapshot = [];

    private long _totalPacketsSent;
    private long _totalRumbleApplied;
    private Action? _onLeaseChanged;

    internal void RegisterLeaseChangedCallback(Action onLeaseChanged) => _onLeaseChanged = onLeaseChanged;

    private long GetMonotonicMs() =>
        (long)(_timeProvider.GetTimestamp() * 1000.0 / _timeProvider.TimestampFrequency);

    public bool IsUsbDeviceClaimedByGamepadLease(string hardwareId, string? serialNumber)
    {
        using var guard = _leaseLock.EnterScope();
        return GamepadLeaseEngine.IsDeviceClaimedByLease(_lease, hardwareId, serialNumber, GetMonotonicMs());
    }

    public void NotifyTopologyChanged() => _reconcileSignals.Writer.TryWrite(true);

    public IReadOnlyList<PhysicalGamepadSummary> GetDetectedGamepads()
    {
        // Refresh synchronously when empty or on-demand so CLI/LIST queries always reflect current controllers.
        var current = RefreshDetectedGamepads();
        return [.. current.Select(static g => new PhysicalGamepadSummary(
            g.DeviceKey,
            g.HardwareId,
            g.Name,
            g.SerialNumber,
            g.Transport.ToString().ToLowerInvariant(),
            g.SupportsRumble,
            g.UsbBusId))];
    }

    public (long PacketsSent, long RumbleFramesApplied, int ActiveStreams) GetTelemetryCounts() =>
        (Interlocked.Read(ref _totalPacketsSent), Interlocked.Read(ref _totalRumbleApplied), _activeStreams.Count);

    public GamepadLeasePublicStatus GetPublicLeaseStatus()
    {
        using var guard = _leaseLock.EnterScope();
        long nowMs = GetMonotonicMs();
        double expiresIn = _lease.Status == GamepadLeaseStatus.Synced && _lease.LeaseExpiresAtMs > nowMs
            ? Math.Round((_lease.LeaseExpiresAtMs - nowMs) / 1000.0, 1)
            : 0.0;

        var slots = new List<GamepadSlotLeaseSummary>(_lease.Bindings.Count);
        foreach (var b in _lease.Bindings)
        {
            _slotStates.TryGetValue(b.SlotIndex, out var st);
            _slotErrors.TryGetValue(b.SlotIndex, out string? err);
            _slotMatches.TryGetValue(b.SlotIndex, out var m);
            long pkt = _activeStreams.TryGetValue(b.SlotIndex, out var active) ? Interlocked.Read(ref active.PacketsSent) : 0;
            long rmb = active is not null ? Interlocked.Read(ref active.RumbleApplied) : 0;
            slots.Add(new GamepadSlotLeaseSummary(
                b.SlotIndex,
                b.HardwareId,
                b.Serial,
                b.Label,
                st,
                string.IsNullOrEmpty(m.DeviceKey) ? null : m.DeviceKey,
                string.IsNullOrEmpty(m.Name) ? null : m.Name,
                m.SupportsRumble,
                pkt,
                rmb,
                err));
        }

        return new GamepadLeasePublicStatus(
            _lease.Status,
            _lease.OwnerClientId,
            _lease.DestinationIp,
            _lease.UdpPort,
            expiresIn,
            slots);
    }

    public Result<GamepadLeaseApplyAction> ApplySetGamepadSlots(
        string clientId,
        string remoteIp,
        string jsonPayload,
        Func<string, bool> isClientStillAuthorized)
    {
        var parsed = GamepadLeaseEngine.ParseSetGamepadSlotsPayload(jsonPayload);
        if (!parsed.IsSuccess)
        {
            return Result<GamepadLeaseApplyAction>.Fail(parsed.ErrorCode, parsed.ErrorMessage);
        }

        try
        {
            GamepadLeaseApplyAction action;
            bool leaseTopologyChanged = false;
            using (_leaseLock.EnterScope())
            {
                // Revalidate credential inside _leaseLock to prevent an in-flight request from installing
                // a lease after a concurrent UNPAIR or admin peer revocation.
                if (!isClientStillAuthorized(clientId))
                {
                    return Result<GamepadLeaseApplyAction>.Fail("UNAUTHORIZED", "Peer credential is no longer authorized.");
                }

                long nowMs = GetMonotonicMs();
                var applied = GamepadLeaseEngine.ApplyLease(_lease, _activeKey, clientId, remoteIp, parsed.Value!, nowMs);
                if (!applied.IsSuccess)
                {
                    return Result<GamepadLeaseApplyAction>.Fail(applied.ErrorCode, applied.ErrorMessage);
                }

                action = applied.Value!.Action;
                _lease = applied.Value.NextSnapshot;

                if (action is GamepadLeaseApplyAction.Reconfigure or GamepadLeaseApplyAction.Clear)
                {
                    if (_activeKey is not null && !ReferenceEquals(_activeKey, applied.Value.ActiveKey))
                    {
                        CryptographicOperations.ZeroMemory(_activeKey);
                    }

                    _activeKey = applied.Value.ActiveKey;
                    leaseTopologyChanged = true;
                }
            }

            if (leaseTopologyChanged)
            {
                if (_logger.IsEnabled(LogLevel.Information))
                {
                    string actionName = action.ToString();
                    EtherBusLog.GamepadSenderLeaseUpdated(_logger, clientId, actionName, parsed.Value!.Bindings.Count);
                }
                _onLeaseChanged?.Invoke();
                _reconcileSignals.Writer.TryWrite(true);
            }

            return Result<GamepadLeaseApplyAction>.Ok(action);
        }
        finally
        {
            if (parsed.Value!.SharedKey is not null)
            {
                CryptographicOperations.ZeroMemory(parsed.Value.SharedKey);
            }
        }
    }

    public void RevokePeer(string clientId)
    {
        bool revoked;
        using (_leaseLock.EnterScope())
        {
            (revoked, _lease) = GamepadLeaseEngine.RevokeOwner(_lease, clientId);
            if (revoked && _activeKey is not null)
            {
                CryptographicOperations.ZeroMemory(_activeKey);
                _activeKey = null;
            }
        }

        if (revoked)
        {
            EtherBusLog.GamepadSenderLeaseRevoked(_logger, clientId);
            _onLeaseChanged?.Invoke();
            _reconcileSignals.Writer.TryWrite(true);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await ReconcileOnceAsync(stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Gamepad sender reconciliation pass failed.");
                }

                using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                var waitSignal = _reconcileSignals.Reader.WaitToReadAsync(delayCts.Token).AsTask();
                var waitTimer = Task.Delay(TimeSpan.FromSeconds(1), delayCts.Token);
                var completed = await Task.WhenAny(waitSignal, waitTimer).ConfigureAwait(false);
                await delayCts.CancelAsync().ConfigureAwait(false);
                if (completed == waitSignal)
                {
                    while (_reconcileSignals.Reader.TryRead(out _)) { }
                }
            }
        }
        finally
        {
            await StopAllStreamsAndTransportAsync().ConfigureAwait(false);
            using (_leaseLock.EnterScope())
            {
                if (_activeKey is not null)
                {
                    CryptographicOperations.ZeroMemory(_activeKey);
                    _activeKey = null;
                }
            }
        }
    }

    internal async Task ReconcileOnceAsync(CancellationToken ct)
    {
        GamepadLeaseSnapshot snapshot;
        byte[]? keyCopy = null;
        bool expiredNow = false;

        using (_leaseLock.EnterScope())
        {
            long nowMs = GetMonotonicMs();
            var exp = GamepadLeaseEngine.TickExpiry(_lease, nowMs);
            if (exp.Expired)
            {
                expiredNow = true;
                _lease = exp.NextSnapshot;
                if (_activeKey is not null)
                {
                    CryptographicOperations.ZeroMemory(_activeKey);
                    _activeKey = null;
                }
            }

            snapshot = _lease;
            if (_activeKey is not null)
            {
                keyCopy = (byte[])_activeKey.Clone();
            }
        }

        if (expiredNow)
        {
            EtherBusLog.GamepadSenderLeaseExpired(_logger);
            _onLeaseChanged?.Invoke();
        }

        try
        {
            if (snapshot.Status != GamepadLeaseStatus.Synced ||
                keyCopy is null ||
                string.IsNullOrWhiteSpace(snapshot.DestinationIp) ||
                !IPAddress.TryParse(snapshot.DestinationIp, out var destIp))
            {
                await StopAllStreamsAndTransportAsync().ConfigureAwait(false);
                using (_leaseLock.EnterScope())
                {
                    _slotStates.Clear();
                    _slotErrors.Clear();
                    _slotMatches.Clear();
                }
                return;
            }

            var detected = RefreshDetectedGamepads();
            var match = GamepadLeaseEngine.MatchControllers(snapshot.Bindings, detected);
            var targetEndpoint = new IPEndPoint(destIp, snapshot.UdpPort);

            // Stop unmatched or key-rotated streams BEFORE recreating the shared UDP transport so
            // exiting streams can still transmit Disconnect frames on the previous socket cleanly.
            foreach (var (slotIndex, running) in _activeStreams.ToArray())
            {
                bool stillMatched = match.MatchedBySlot.TryGetValue(slotIndex, out var desired) &&
                    string.Equals(running.DevicePath, desired.DevicePath, StringComparison.Ordinal) &&
                    running.Destination.Equals(targetEndpoint) &&
                    CryptographicOperations.FixedTimeEquals(running.SharedKey, keyCopy) &&
                    !running.RunTask.IsCompleted;

                if (!stillMatched)
                {
                    await StopSlotStreamAsync(slotIndex, running).ConfigureAwait(false);
                }
            }

            EnsureLeaseUdpTransport(destIp.AddressFamily, keyCopy, ct);

            foreach (var binding in snapshot.Bindings)
            {
                int slot = binding.SlotIndex;
                if (match.AmbiguousSlots.Contains(slot))
                {
                    using (_leaseLock.EnterScope())
                    {
                        _slotStates[slot] = GamepadSlotStreamState.Ambiguous;
                        _slotErrors[slot] = $"Multiple identical {binding.HardwareId} controllers attached without serial binding.";
                        _slotMatches.Remove(slot);
                    }
                    continue;
                }

                if (!match.MatchedBySlot.TryGetValue(slot, out var desc))
                {
                    using (_leaseLock.EnterScope())
                    {
                        _slotStates[slot] = GamepadSlotStreamState.WaitingForController;
                        _slotErrors[slot] = null;
                        _slotMatches.Remove(slot);
                    }
                    continue;
                }

                if (_activeStreams.ContainsKey(slot))
                {
                    continue;
                }

                var opened = _streamAdapter.Open(desc);
                if (!opened.IsSuccess)
                {
                    using (_leaseLock.EnterScope())
                    {
                        _slotStates[slot] = GamepadSlotStreamState.Error;
                        _slotErrors[slot] = opened.ErrorMessage;
                        _slotMatches[slot] = (desc.DeviceKey, desc.Name, desc.SupportsRumble);
                    }
                    continue;
                }

                var streamCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                byte[] slotKey = (byte[])keyCopy.Clone();
                var stream = new ActiveSlotStream(
                    slot,
                    desc,
                    opened.Value!,
                    _leaseUdpClient!,
                    targetEndpoint,
                    slotKey,
                    streamCts);

                stream.RunTask = Task.Run(() => RunSlotStreamLoop(stream), CancellationToken.None);
                _activeStreams[slot] = stream;
                using (_leaseLock.EnterScope())
                {
                    _slotStates[slot] = GamepadSlotStreamState.Streaming;
                    _slotErrors[slot] = null;
                    _slotMatches[slot] = (desc.DeviceKey, desc.Name, opened.Value!.SupportsRumble);
                }
                if (_logger.IsEnabled(LogLevel.Information))
                {
                    string destText = targetEndpoint.ToString();
                    string driverText = desc.KernelDriver ?? "unknown";
                    string layoutText = desc.ButtonConvention.ToString();
                    EtherBusLog.GamepadSenderStreamStarted(
                        _logger,
                        slot,
                        desc.DeviceKey,
                        desc.Name,
                        driverText,
                        layoutText,
                        destText);
                }
            }
        }
        finally
        {
            if (keyCopy is not null)
            {
                CryptographicOperations.ZeroMemory(keyCopy);
            }
        }
    }

    private PhysicalGamepadDescriptor[] RefreshDetectedGamepads()
    {
        var list = _enumerator.EnumerateGamepads().ToArray();
        _detectedSnapshot = list;
        return list;
    }

    private void EnsureLeaseUdpTransport(AddressFamily family, byte[] sharedKey, CancellationToken ct)
    {
        bool sameKey = _activeRumbleKey is not null &&
            _activeRumbleKey.Length == sharedKey.Length &&
            CryptographicOperations.FixedTimeEquals(_activeRumbleKey, sharedKey);

        if (_leaseUdpClient is not null &&
            _leaseUdpClient.Client.AddressFamily == family &&
            sameKey &&
            _rumbleTask is not null &&
            !_rumbleTask.IsCompleted)
        {
            return;
        }

        StopRumbleTransportOnly();
        var bindAny = family == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any;
        var client = new UdpClient(new IPEndPoint(bindAny, 0));
        _leaseUdpClient = client;
        _activeRumbleKey = (byte[])sharedKey.Clone();
        _rumbleCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        byte[] rxKey = (byte[])sharedKey.Clone();
        var token = _rumbleCts.Token;
        _rumbleTask = Task.Run(() => RunRumbleReceiveLoopAsync(client, rxKey, token), CancellationToken.None);
    }

    private async Task RunRumbleReceiveLoopAsync(UdpClient client, byte[] sharedKey, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                UdpReceiveResult result;
                try
                {
                    result = await client.ReceiveAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (SocketException)
                {
                    if (ct.IsCancellationRequested) { break; }
                    await Task.Delay(50, ct).ConfigureAwait(false);
                    continue;
                }

                var decoded = GamepadUdpCodec.DecodeRumbleFrame(result.Buffer, sharedKey);
                if (!decoded.IsSuccess)
                {
                    continue;
                }

                var frame = decoded.Value!;
                if (!_activeStreams.TryGetValue(frame.SlotIndex, out var stream))
                {
                    continue;
                }

                if (!stream.Destination.Address.Equals(result.RemoteEndPoint.Address))
                {
                    continue;
                }

                if (stream.TryAcceptRumble(frame.SessionEpoch, frame.SequenceNumber, frame.LargeMotor, frame.SmallMotor))
                {
                    Interlocked.Increment(ref _totalRumbleApplied);
                }
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(sharedKey);
        }
    }

    private void RunSlotStreamLoop(ActiveSlotStream stream)
    {
        var mapper = new LinuxEvdevGamepadMapper(
            stream.Descriptor.AxisCalibrations,
            stream.Descriptor.ButtonConvention);
        ushort[] axisCodes = [.. stream.Descriptor.AxisCalibrations.Keys];
        var ct = stream.Cts.Token;

        try
        {
            // Initial EVIOCGKEY + EVIOCGABS snapshot so held buttons/axes at connect time are reflected immediately.
            var initSnap = stream.Session.ReadKernelSnapshot(axisCodes);
            var initState = mapper.SynchronizeFromKernelSnapshot(initSnap.ActiveKeyBits, initSnap.AxisValues);
            SendFrame(stream, GamepadUdpMessageType.State, initState);

            var events = new EvdevRawEvent[64];
            long lastSendTimestamp = Stopwatch.GetTimestamp();

            while (!ct.IsCancellationRequested)
            {
                int count = stream.Session.PollAndReadEvents(events, PollTimeoutMs);
                if (count < 0)
                {
                    break;
                }

                bool sentThisTick = false;
                for (int i = 0; i < count; i++)
                {
                    var ev = events[i];
                    var emitted = mapper.ApplyEvent(ev.Type, ev.Code, ev.Value);
                    if (mapper.NeedsResync)
                    {
                        // Drain remaining queued pre-drop events from the non-blocking evdev fd before
                        // querying EVIOCGKEY/EVIOCGABS so stale historical events cannot overwrite the snapshot.
                        for (int drainPass = 0; drainPass < 32 && !ct.IsCancellationRequested; drainPass++)
                        {
                            int drained = stream.Session.PollAndReadEvents(events, timeoutMs: 0);
                            if (drained <= 0)
                            {
                                break;
                            }
                        }

                        var resyncSnap = stream.Session.ReadKernelSnapshot(axisCodes);
                        var resyncState = mapper.SynchronizeFromKernelSnapshot(resyncSnap.ActiveKeyBits, resyncSnap.AxisValues);
                        SendFrame(stream, GamepadUdpMessageType.State, resyncState);
                        lastSendTimestamp = Stopwatch.GetTimestamp();
                        sentThisTick = true;
                        break;
                    }

                    if (emitted is not null)
                    {
                        SendFrame(stream, GamepadUdpMessageType.State, emitted);
                        lastSendTimestamp = Stopwatch.GetTimestamp();
                        sentThisTick = true;
                    }
                }

                if (!sentThisTick && Stopwatch.GetElapsedTime(lastSendTimestamp).TotalMilliseconds >= HeartbeatIntervalMs)
                {
                    SendFrame(stream, GamepadUdpMessageType.Heartbeat, mapper.CurrentState);
                    lastSendTimestamp = Stopwatch.GetTimestamp();
                }
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug(ex, "Gamepad sender stream exited for slot {Slot} ({Path}).", stream.SlotIndex, stream.DevicePath);
            }
        }
        finally
        {
            // Always stop physical rumble and transmit redundant Disconnect frames so the receiver neutralizes promptly.
            try { stream.Session.ApplyRumble(0, 0); } catch { }
            for (int i = 0; i < 3; i++)
            {
                try { SendFrame(stream, GamepadUdpMessageType.Disconnect, GamepadInputState.Neutral); } catch { break; }
                if (i < 2) { Thread.Sleep(5); }
            }

            // Value-checked removal avoids evicting a replacement stream; Dispose owns Cts/Session/SharedKey cleanup.
            _activeStreams.TryRemove(new KeyValuePair<int, ActiveSlotStream>(stream.SlotIndex, stream));
            stream.Dispose();
            EtherBusLog.GamepadSenderStreamStopped(_logger, stream.SlotIndex, stream.Descriptor.DeviceKey);
            _reconcileSignals.Writer.TryWrite(true);
        }
    }

    private void SendFrame(ActiveSlotStream stream, GamepadUdpMessageType msgType, GamepadInputState state)
    {
        (ulong epoch, uint seq) = stream.NextSequence(allowEpochRollover: msgType != GamepadUdpMessageType.Disconnect);
        var encoded = GamepadUdpCodec.EncodeInputFrame(
            new GamepadUdpInputFrame(msgType, stream.SlotIndex, epoch, seq, state),
            stream.SharedKey);
        if (!encoded.IsSuccess)
        {
            return;
        }

        byte[] payload = encoded.Value!;
        stream.UdpClient.Send(payload, payload.Length, stream.Destination);
        Interlocked.Increment(ref stream.PacketsSent);
        Interlocked.Increment(ref _totalPacketsSent);
    }

    private async Task StopSlotStreamAsync(int slotIndex, ActiveSlotStream stream)
    {
        _activeStreams.TryRemove(new KeyValuePair<int, ActiveSlotStream>(slotIndex, stream));
        try { await stream.Cts.CancelAsync().ConfigureAwait(false); } catch { }
        try { await stream.RunTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
        if (stream.RunTask.IsCompleted)
        {
            stream.Dispose();
        }
    }

    private async Task StopAllStreamsAndTransportAsync()
    {
        foreach (var (slotIndex, stream) in _activeStreams.ToArray())
        {
            await StopSlotStreamAsync(slotIndex, stream).ConfigureAwait(false);
        }

        StopRumbleTransportOnly();
    }

    private void StopRumbleTransportOnly()
    {
        try { _rumbleCts?.Cancel(); } catch { }
        try { _leaseUdpClient?.Dispose(); } catch { }
        _leaseUdpClient = null;
        if (_activeRumbleKey is not null)
        {
            CryptographicOperations.ZeroMemory(_activeRumbleKey);
            _activeRumbleKey = null;
        }
        try { _rumbleTask?.Wait(TimeSpan.FromSeconds(1)); } catch { }
        _rumbleTask = null;
        _rumbleCts?.Dispose();
        _rumbleCts = null;
    }

    private sealed class ActiveSlotStream(
        int slotIndex,
        PhysicalGamepadDescriptor descriptor,
        ILinuxEvdevStreamSession session,
        UdpClient udpClient,
        IPEndPoint destination,
        byte[] sharedKey,
        CancellationTokenSource cts) : IDisposable
    {
        private readonly Lock _seqLock = new();
        private ulong _sessionEpoch = GenerateNonZeroEpoch();
        private uint _sequenceNumber;
        private ulong _lastRumbleEpoch;
        private uint _lastRumbleSeq;

        public int SlotIndex { get; } = slotIndex;
        public PhysicalGamepadDescriptor Descriptor { get; } = descriptor;
        public string DevicePath => Descriptor.DevicePath;
        public ILinuxEvdevStreamSession Session { get; } = session;
        public UdpClient UdpClient { get; } = udpClient;
        public IPEndPoint Destination { get; } = destination;
        public byte[] SharedKey { get; } = sharedKey;
        public CancellationTokenSource Cts { get; } = cts;
        public Task RunTask { get; set; } = Task.CompletedTask;
        public long PacketsSent;
        public long RumbleApplied;

        public (ulong Epoch, uint Seq) NextSequence(bool allowEpochRollover = true)
        {
            using var guard = _seqLock.EnterScope();
            if (allowEpochRollover && _sequenceNumber >= SequenceRolloverThreshold)
            {
                _sessionEpoch = GenerateNonZeroEpoch();
                _sequenceNumber = 0;
            }

            _sequenceNumber++;
            return (_sessionEpoch, _sequenceNumber);
        }

        public bool TryAcceptRumble(ulong epoch, uint seq, byte largeMotor, byte smallMotor)
        {
            using (_seqLock.EnterScope())
            {
                if (epoch == 0 || epoch != _sessionEpoch)
                {
                    return false;
                }

                if (epoch == _lastRumbleEpoch && seq <= _lastRumbleSeq)
                {
                    return false;
                }

                _lastRumbleEpoch = epoch;
                _lastRumbleSeq = seq;
            }

            if (Session.ApplyRumble(largeMotor, smallMotor))
            {
                Interlocked.Increment(ref RumbleApplied);
                return true;
            }

            return false;
        }

        private int _disposed;

        private static ulong GenerateNonZeroEpoch()
        {
            Span<byte> buf = stackalloc byte[8];
            ulong value;
            do
            {
                RandomNumberGenerator.Fill(buf);
                value = BitConverter.ToUInt64(buf);
            }
            while (value == 0);
            return value;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            Cts.Dispose();
            Session.Dispose();
            CryptographicOperations.ZeroMemory(SharedKey);
        }
    }
}
