namespace EtherBus.Core;

public sealed record SlotFrameDecision(
    bool Accepted,
    GamepadSlotStatus UpdatedStatus,
    GamepadInputState? StateToEmit,
    bool ZeroRumble,
    string? DropReason = null);

/// <summary>
/// Pure functional state machine for persistent virtual gamepad slots:
/// validates slot collections, enforces replay/out-of-order rejection, and evaluates dead-man timeouts.
/// </summary>
public sealed class GamepadSlotRouter
{
    private sealed record EpochCursor(ulong Epoch, uint LastSeq);
    private readonly Dictionary<int, EpochCursor> _cursors = new();
    private readonly Dictionary<int, GamepadSlotStatus> _slots = new();

    public static Result<IReadOnlyList<GamepadSlotConfig>> ValidateSlotSet(IReadOnlyList<GamepadSlotConfig> slots)
    {
        if (slots.Count > 4)
            return Result<IReadOnlyList<GamepadSlotConfig>>.Fail("TOO_MANY_SLOTS", "Maximum 4 persistent gamepad slots supported.");

        var normalized = new List<GamepadSlotConfig>(slots.Count);
        var seenIndices = new HashSet<int>();
        var seenBindings = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var raw in slots)
        {
            var res = GamepadValidation.ValidateSlotConfig(raw);
            if (!res.IsSuccess)
                return Result<IReadOnlyList<GamepadSlotConfig>>.Fail(res.ErrorCode, res.ErrorMessage);

            var cfg = res.Value!;
            if (!seenIndices.Add(cfg.SlotIndex))
                return Result<IReadOnlyList<GamepadSlotConfig>>.Fail("DUPLICATE_SLOT_INDEX", $"Duplicate slot index {cfg.SlotIndex}.");

            if (!string.IsNullOrEmpty(cfg.BoundHostIp) && !string.IsNullOrEmpty(cfg.BoundHardwareId))
            {
                var bindingKey = $"{cfg.BoundHostIp}|{cfg.BoundHardwareId}|{cfg.BoundSerial ?? ""}";
                if (!seenBindings.Add(bindingKey))
                    return Result<IReadOnlyList<GamepadSlotConfig>>.Fail("DUPLICATE_BINDING", $"Controller {cfg.BoundHardwareId} is bound to multiple slots.");
            }

            normalized.Add(cfg);
        }

        return Result<IReadOnlyList<GamepadSlotConfig>>.Ok(normalized.OrderBy(s => s.SlotIndex).ToList());
    }

    public void RegisterMountedSlot(GamepadSlotConfig config, int? observedOsSlotIndex, string? conflictReason = null)
    {
        var state = string.IsNullOrWhiteSpace(conflictReason) ? GamepadSlotState.Idle : GamepadSlotState.Conflict;
        _slots[config.SlotIndex] = new GamepadSlotStatus(config, state, observedOsSlotIndex, conflictReason);
    }

    public void ClearSlots()
    {
        _slots.Clear();
        _cursors.Clear();
    }

    public IReadOnlyList<GamepadSlotStatus> GetStatuses() =>
        _slots.Values.OrderBy(s => s.Config.SlotIndex).ToList();

    public SlotFrameDecision ApplyFrame(GamepadUdpInputFrame frame, DateTimeOffset nowUtc)
    {
        if (!_slots.TryGetValue(frame.SlotIndex, out var current))
            return new SlotFrameDecision(false, new GamepadSlotStatus(new GamepadSlotConfig(frame.SlotIndex, $"Slot {frame.SlotIndex}"), GamepadSlotState.Unmounted), null, false, "SLOT_UNMOUNTED");

        if (_cursors.TryGetValue(frame.SlotIndex, out var cursor))
        {
            if (frame.SessionEpoch == cursor.Epoch && frame.SequenceNumber <= cursor.LastSeq)
                return new SlotFrameDecision(false, current, null, false, "REPLAY_OR_OUT_OF_ORDER");
        }

        _cursors[frame.SlotIndex] = new EpochCursor(frame.SessionEpoch, frame.SequenceNumber);

        if (frame.MessageType == GamepadUdpMessageType.Disconnect)
        {
            var disconnected = current with { State = GamepadSlotState.Disconnected, LastPacketUtc = nowUtc, PacketsPerSecond = 0 };
            _slots[frame.SlotIndex] = disconnected;
            return new SlotFrameDecision(true, disconnected, GamepadInputState.Neutral, ZeroRumble: true);
        }

        var nextState = current.State == GamepadSlotState.Conflict ? GamepadSlotState.Conflict : GamepadSlotState.Active;
        var updated = current with { State = nextState, LastPacketUtc = nowUtc };
        _slots[frame.SlotIndex] = updated;
        return new SlotFrameDecision(true, updated, frame.State, ZeroRumble: false);
    }

    public IReadOnlyList<int> EvaluateDeadManTimeouts(DateTimeOffset nowUtc)
    {
        var timedOutSlots = new List<int>();
        foreach (var (slotIndex, status) in _slots.ToList())
        {
            if (status.State != GamepadSlotState.Active || status.LastPacketUtc is null)
                continue;

            var elapsedMs = (nowUtc - status.LastPacketUtc.Value).TotalMilliseconds;
            if (elapsedMs > status.Config.DeadManTimeoutMs)
            {
                _slots[slotIndex] = status with { State = GamepadSlotState.Disconnected, PacketsPerSecond = 0 };
                timedOutSlots.Add(slotIndex);
            }
        }
        return timedOutSlots;
    }
}
