namespace EtherBus.Core;

public sealed record SlotFrameDecision(
    bool Accepted,
    GamepadSlotStatus UpdatedStatus,
    GamepadInputState? StateToEmit,
    bool ZeroRumble,
    string? DropReason = null);

/// <summary>
/// Deterministic state machine for persistent virtual gamepad slots:
/// validates slot collections, enforces replay/out-of-order rejection, and evaluates dead-man timeouts.
/// </summary>
public sealed class GamepadSlotRouter
{
    public const int MaxRedundantDisconnectBurst = 4;
    public static readonly TimeSpan RedundantDisconnectWindow = TimeSpan.FromSeconds(2);

    private sealed record EpochCursor(ulong Epoch, uint LastSeq);
    private sealed record DisconnectedEpochWindow(ulong Epoch, uint BaseSeq, TimeSpan DisconnectedAt, byte SeenMask);
    private sealed class PpsWindow
    {
        public TimeSpan WindowStart;
        public int Count;
        public double LastPps;
    }
    private readonly Lock _gate = new();
    private readonly Dictionary<int, EpochCursor> _cursors = new();
    private readonly Dictionary<int, GamepadSlotStatus> _slots = new();
    private readonly Dictionary<int, HashSet<ulong>> _retiredEpochs = new();
    private readonly Dictionary<int, DisconnectedEpochWindow> _disconnectedEpochs = new();
    private readonly Dictionary<int, PpsWindow> _ppsWindows = new();
    private readonly Dictionary<int, TimeSpan> _lastReceived = new();
    private readonly Dictionary<int, GamepadInputState> _latestStates = new();
    private readonly Dictionary<int, long> _droppedFrames = new();

    public static Result<IReadOnlyList<GamepadSlotConfig>> ValidateSlotSet(IReadOnlyList<GamepadSlotConfig>? slots)
    {
        if (slots is null)
        {
            return Result<IReadOnlyList<GamepadSlotConfig>>.Fail("INVALID_SLOTS", "A slot collection is required.");
        }

        if (slots.Count > 4)
        {
            return Result<IReadOnlyList<GamepadSlotConfig>>.Fail("TOO_MANY_SLOTS", "Maximum 4 persistent gamepad slots supported.");
        }

        var normalized = new List<GamepadSlotConfig>(slots.Count);
        var seenIndices = new HashSet<int>();
        var seenBindings = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var raw in slots)
        {
            if (raw is null)
            {
                return Result<IReadOnlyList<GamepadSlotConfig>>.Fail("INVALID_SLOT", "A slot entry cannot be null.");
            }

            var res = GamepadValidation.ValidateSlotConfig(raw);
            if (!res.IsSuccess)
            {
                return Result<IReadOnlyList<GamepadSlotConfig>>.Fail(res.ErrorCode, res.ErrorMessage);
            }

            var cfg = res.Value!;
            if (!seenIndices.Add(cfg.SlotIndex))
            {
                return Result<IReadOnlyList<GamepadSlotConfig>>.Fail("DUPLICATE_SLOT_INDEX", $"Duplicate slot index {cfg.SlotIndex}.");
            }

            if (!string.IsNullOrEmpty(cfg.BoundHostIp) && !string.IsNullOrEmpty(cfg.BoundHardwareId))
            {
                string bindingKey = $"{cfg.BoundHostIp}|{cfg.BoundHardwareId}|{cfg.BoundSerial ?? ""}";
                if (!seenBindings.Add(bindingKey))
                {
                    return Result<IReadOnlyList<GamepadSlotConfig>>.Fail("DUPLICATE_BINDING", $"Controller {cfg.BoundHardwareId} is bound to multiple slots.");
                }
            }

            normalized.Add(cfg);
        }

        return Result<IReadOnlyList<GamepadSlotConfig>>.Ok([.. normalized.OrderBy(s => s.SlotIndex)]);
    }

    public void RegisterMountedSlot(
        GamepadSlotConfig config,
        int? observedOsSlotIndex,
        string? conflictReason = null,
        bool supportsRumble = false)
    {
        lock (_gate)
        {
            var state = string.IsNullOrWhiteSpace(conflictReason) ? GamepadSlotState.Idle : GamepadSlotState.Conflict;
            _slots[config.SlotIndex] = new GamepadSlotStatus(
                config,
                state,
                observedOsSlotIndex,
                conflictReason,
                SupportsRumble: supportsRumble);
        }
    }

    public void ClearSlots()
    {
        lock (_gate)
        {
            _slots.Clear();
            _cursors.Clear();
            _retiredEpochs.Clear();
            _disconnectedEpochs.Clear();
            _ppsWindows.Clear();
            _lastReceived.Clear();
            _latestStates.Clear();
            _droppedFrames.Clear();
        }
    }

    public IReadOnlyList<GamepadSlotLiveSnapshot> GetLiveSnapshots(Func<int, bool> hasActiveSender)
    {
        lock (_gate)
        {
            return
            [
                .. _slots.Values
                    .OrderBy(s => s.Config.SlotIndex)
                    .Select(s => new GamepadSlotLiveSnapshot(
                        SlotIndex: s.Config.SlotIndex,
                        State: s.State,
                        StateSnapshot: s.State == GamepadSlotState.Active
                            ? _latestStates.GetValueOrDefault(s.Config.SlotIndex, GamepadInputState.Neutral)
                            : GamepadInputState.Neutral,
                        PacketsPerSecond: s.PacketsPerSecond,
                        DroppedFrames: _droppedFrames.GetValueOrDefault(s.Config.SlotIndex, 0L),
                        LastPacketUtc: s.LastPacketUtc,
                        SupportsRumble: s.SupportsRumble,
                        HasActiveSender: hasActiveSender(s.Config.SlotIndex)))
            ];
        }
    }

    /// <summary>
    /// Computes a deterministic SHA-256 hex digest over the authoritative slot bindings,
    /// target endpoint, and shared key fingerprint so remote Android hosts can perform
    /// zero-stutter idempotent lease renewals when nothing changed.
    /// </summary>
    public static string ComputeSlotSyncHash(
        string targetIp,
        int udpPort,
        ReadOnlySpan<byte> sharedKey,
        IReadOnlyList<GamepadSlotConfig> hostSlots)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append(targetIp.Trim()).Append('|').Append(udpPort).Append('|');
        sb.Append(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(sharedKey)));
        foreach (var s in hostSlots.OrderBy(x => x.SlotIndex))
        {
            sb.Append('|')
              .Append(s.SlotIndex).Append(':')
              .Append(s.BoundHardwareId?.Trim().ToLowerInvariant() ?? string.Empty).Append(':')
              .Append(s.BoundSerial?.Trim() ?? string.Empty).Append(':')
              .Append(s.Label?.Trim() ?? string.Empty).Append(':')
              .Append((int)s.Profile);
        }
        byte[] bytes = System.Text.Encoding.UTF8.GetBytes(sb.ToString());
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant();
    }

    public IReadOnlyList<GamepadSlotStatus> GetStatuses()
    {
        lock (_gate)
        {
            return [.. _slots.Values.OrderBy(s => s.Config.SlotIndex)];
        }
    }

    public SlotFrameDecision ApplyFrame(GamepadUdpInputFrame frame, DateTimeOffset nowUtc, TimeSpan elapsed)
    {
        lock (_gate)
        {
            if (!_slots.TryGetValue(frame.SlotIndex, out var current))
            {
                return new SlotFrameDecision(false, new GamepadSlotStatus(new GamepadSlotConfig(frame.SlotIndex, $"Slot {frame.SlotIndex}"), GamepadSlotState.Unmounted), null, false, "SLOT_UNMOUNTED");
            }

            if (!_retiredEpochs.TryGetValue(frame.SlotIndex, out var retired))
            {
                retired = new HashSet<ulong>();
                _retiredEpochs[frame.SlotIndex] = retired;
            }
            if (retired.Contains(frame.SessionEpoch))
            {
                // Classify strictly bounded, unseen follow-up Disconnect frames from the sender's teardown
                // burst (anchored to the FIRST accepted Disconnect) as REDUNDANT_DISCONNECT rather than replay.
                if (frame.MessageType == GamepadUdpMessageType.Disconnect &&
                    _disconnectedEpochs.TryGetValue(frame.SlotIndex, out var disc) &&
                    disc.Epoch == frame.SessionEpoch &&
                    frame.SequenceNumber > disc.BaseSeq &&
                    elapsed >= disc.DisconnectedAt &&
                    (elapsed - disc.DisconnectedAt) <= RedundantDisconnectWindow)
                {
                    ulong delta = (ulong)frame.SequenceNumber - disc.BaseSeq;
                    if (delta is >= 1 and <= MaxRedundantDisconnectBurst)
                    {
                        byte bit = (byte)(1 << (int)(delta - 1));
                        if ((disc.SeenMask & bit) == 0)
                        {
                            _disconnectedEpochs[frame.SlotIndex] = disc with { SeenMask = (byte)(disc.SeenMask | bit) };
                            return new SlotFrameDecision(false, current, null, false, "REDUNDANT_DISCONNECT");
                        }
                    }
                }

                return new SlotFrameDecision(false, current, null, false, "RETIRED_EPOCH");
            }

            if (_cursors.TryGetValue(frame.SlotIndex, out var cursor))
            {
                if (frame.SessionEpoch == cursor.Epoch && frame.SequenceNumber <= cursor.LastSeq)
                {
                    return new SlotFrameDecision(false, current, null, false, "REPLAY_OR_OUT_OF_ORDER");
                }

                if (frame.SessionEpoch == cursor.Epoch && frame.SequenceNumber > cursor.LastSeq + 1)
                {
                    long gap = frame.SequenceNumber - cursor.LastSeq - 1;
                    _droppedFrames[frame.SlotIndex] = _droppedFrames.GetValueOrDefault(frame.SlotIndex, 0L) + gap;
                }
                else if (frame.SessionEpoch != cursor.Epoch)
                {
                    retired.Add(cursor.Epoch);
                }
            }

            _cursors[frame.SlotIndex] = new EpochCursor(frame.SessionEpoch, frame.SequenceNumber);

            if (frame.MessageType == GamepadUdpMessageType.Disconnect)
            {
                retired.Add(frame.SessionEpoch);
                _disconnectedEpochs[frame.SlotIndex] = new DisconnectedEpochWindow(frame.SessionEpoch, frame.SequenceNumber, elapsed, SeenMask: 0);
                _ppsWindows.Remove(frame.SlotIndex);
                _lastReceived.Remove(frame.SlotIndex);
                _latestStates[frame.SlotIndex] = GamepadInputState.Neutral;
                var disconnected = current with { State = GamepadSlotState.Disconnected, LastPacketUtc = nowUtc, PacketsPerSecond = 0 };
                _slots[frame.SlotIndex] = disconnected;
                return new SlotFrameDecision(true, disconnected, GamepadInputState.Neutral, ZeroRumble: true);
            }

            _disconnectedEpochs.Remove(frame.SlotIndex);

            if (!_ppsWindows.TryGetValue(frame.SlotIndex, out var win))
            {
                win = new PpsWindow { WindowStart = elapsed, Count = 0, LastPps = 0 };
                _ppsWindows[frame.SlotIndex] = win;
            }
            if (frame.MessageType == GamepadUdpMessageType.State)
            {
                win.Count++;
            }

            double windowElapsedSec = (elapsed - win.WindowStart).TotalSeconds;
            if (windowElapsedSec >= 1.0)
            {
                win.LastPps = Math.Round(win.Count / windowElapsedSec, 1);
                win.Count = 0;
                win.WindowStart = elapsed;
            }

            _latestStates[frame.SlotIndex] = frame.State;

            var nextState = current.State == GamepadSlotState.Conflict ? GamepadSlotState.Conflict : GamepadSlotState.Active;
            var updated = current with { State = nextState, LastPacketUtc = nowUtc, PacketsPerSecond = win.LastPps };
            _slots[frame.SlotIndex] = updated;
            _lastReceived[frame.SlotIndex] = elapsed;
            return new SlotFrameDecision(true, updated, frame.State, ZeroRumble: false);
        }
    }

    public IReadOnlyList<int> EvaluateDeadManTimeouts(TimeSpan elapsed)
    {
        lock (_gate)
        {
            var timedOutSlots = new List<int>();
            foreach (var (slotIndex, status) in _slots.ToList())
            {
                if (status.State != GamepadSlotState.Active || !_lastReceived.TryGetValue(slotIndex, out var lastReceived))
                {
                    continue;
                }

                double elapsedMs = (elapsed - lastReceived).TotalMilliseconds;
                if (elapsedMs > status.Config.DeadManTimeoutMs)
                {
                    _slots[slotIndex] = status with { State = GamepadSlotState.Disconnected, PacketsPerSecond = 0 };
                    _latestStates[slotIndex] = GamepadInputState.Neutral;
                    timedOutSlots.Add(slotIndex);
                }
            }
            return timedOutSlots;
        }
    }
}
