namespace EtherBus.Core;

public enum DeviceRoutingMode
{
    VirtualGamepadSlot,
    RawUsbIpAttached,
    AvailableGamepad,
    AvailableGenericUsb
}

public sealed record DeviceRoutingSummary(
    DeviceRoutingMode Mode,
    int? SlotIndex,
    bool RawAutoAttachPaused);

public sealed record VirtualGamepadProfileInfo(
    VirtualGamepadProfile Profile,
    string DisplayName,
    string CapabilitySummary,
    bool SupportsRumble);

/// <summary>
/// Pure functional operations for managing the ordered list of persistent virtual gamepad slots
/// (1..MaxSlots) with explicit add, targeted remove, reorder, and device opt-in helpers.
/// </summary>
public static class GamepadSlotEditor
{
    public const int MaxSlots = 4;

    private static readonly HashSet<string> KnownGamepadVendorIds = new(StringComparer.OrdinalIgnoreCase)
    {
        "045e", // Microsoft (Xbox)
        "054c", // Sony (DualShock / DualSense)
        "057e", // Nintendo (Switch Pro / Joy-Con)
        "2dc8", // 8BitDo
        "28de", // Valve (Steam Controller)
        "0e6f", // PDP
        "24c6", // PowerA
        "0f0d", // Hori
        "20d6", // PowerA / BDA
        "1532", // Razer
        "0738", // Mad Catz
        "1038", // SteelSeries
        "3537", // GameSir
        "2f24", // Flydigi
    };

    private static readonly string[] GamepadKeywords =
    [
        "controller",
        "gamepad",
        "xbox",
        "dualsense",
        "dualshock",
        "8bitdo",
        "pro controller",
        "joystick",
        "fightstick",
        "arcade stick",
    ];

    public static Result<IReadOnlyList<GamepadSlotConfig>> AddSlot(
        IReadOnlyList<GamepadSlotConfig> current,
        string? defaultHostIp = null,
        string? boundHardwareId = null,
        string? label = null)
    {
        ArgumentNullException.ThrowIfNull(current);
        if (current.Count >= MaxSlots)
        {
            return Result<IReadOnlyList<GamepadSlotConfig>>.Fail(
                "SLOT_LIMIT",
                $"Up to {MaxSlots} persistent virtual gamepad slots are supported (Windows XInput OS limit).");
        }

        string? normalizedHw = string.IsNullOrWhiteSpace(boundHardwareId)
            ? null
            : boundHardwareId.Trim().ToLowerInvariant();
        if (normalizedHw is not null)
        {
            var existing = current.FirstOrDefault(s =>
                string.Equals(s.BoundHardwareId, normalizedHw, StringComparison.OrdinalIgnoreCase) &&
                (string.IsNullOrWhiteSpace(defaultHostIp) ||
                 string.IsNullOrWhiteSpace(s.BoundHostIp) ||
                 string.Equals(s.BoundHostIp, defaultHostIp.Trim(), StringComparison.OrdinalIgnoreCase)));
            if (existing is not null)
            {
                return Result<IReadOnlyList<GamepadSlotConfig>>.Fail(
                    "DUPLICATE_BINDING",
                    $"Controller '{normalizedHw}' is already assigned to Player {existing.SlotIndex}.");
            }
        }

        int nextIndex = current.Count + 1;
        string nextLabel = string.IsNullOrWhiteSpace(label) ? $"EtherBus Player {nextIndex}" : label.Trim();
        string? nextHost = string.IsNullOrWhiteSpace(defaultHostIp) ? null : defaultHostIp.Trim();
        var next = current.ToList();
        next.Add(new GamepadSlotConfig(
            SlotIndex: nextIndex,
            Label: nextLabel,
            Profile: VirtualGamepadProfile.Xbox360,
            BoundHostIp: nextHost,
            BoundHardwareId: normalizedHw));
        return Result<IReadOnlyList<GamepadSlotConfig>>.Ok(Renumber(next));
    }

    public static Result<IReadOnlyList<GamepadSlotConfig>> RemoveSlot(
        IReadOnlyList<GamepadSlotConfig> current,
        int slotIndex)
    {
        ArgumentNullException.ThrowIfNull(current);
        int idx = FindIndex(current, slotIndex);
        if (idx < 0)
        {
            return Result<IReadOnlyList<GamepadSlotConfig>>.Fail("SLOT_NOT_FOUND", $"Slot {slotIndex} was not found.");
        }

        var next = current.ToList();
        next.RemoveAt(idx);
        return Result<IReadOnlyList<GamepadSlotConfig>>.Ok(Renumber(next));
    }

    public static Result<IReadOnlyList<GamepadSlotConfig>> MoveSlot(
        IReadOnlyList<GamepadSlotConfig> current,
        int slotIndex,
        int delta)
    {
        ArgumentNullException.ThrowIfNull(current);
        if (delta is not (-1 or 1))
        {
            return Result<IReadOnlyList<GamepadSlotConfig>>.Fail("INVALID_MOVE", "Move delta must be -1 or +1.");
        }

        int idx = FindIndex(current, slotIndex);
        if (idx < 0)
        {
            return Result<IReadOnlyList<GamepadSlotConfig>>.Fail("SLOT_NOT_FOUND", $"Slot {slotIndex} was not found.");
        }

        int targetIdx = idx + delta;
        if (targetIdx < 0 || targetIdx >= current.Count)
        {
            return Result<IReadOnlyList<GamepadSlotConfig>>.Fail("OUT_OF_RANGE", "Slot cannot move further in that direction.");
        }

        var next = current.ToList();
        (next[idx], next[targetIdx]) = (next[targetIdx], next[idx]);
        return Result<IReadOnlyList<GamepadSlotConfig>>.Ok(Renumber(next));
    }

    public static bool AreEquivalent(IReadOnlyList<GamepadSlotConfig> a, IReadOnlyList<GamepadSlotConfig> b)
    {
        if (a.Count != b.Count)
        {
            return false;
        }

        for (int i = 0; i < a.Count; i++)
        {
            var left = a[i];
            var right = b[i];
            if (left.SlotIndex != right.SlotIndex ||
                left.Profile != right.Profile ||
                !string.Equals(left.Label?.Trim() ?? "", right.Label?.Trim() ?? "", StringComparison.Ordinal) ||
                !string.Equals(left.BoundHostIp?.Trim() ?? "", right.BoundHostIp?.Trim() ?? "", StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(left.BoundHardwareId?.Trim() ?? "", right.BoundHardwareId?.Trim() ?? "", StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(left.BoundSerial?.Trim() ?? "", right.BoundSerial?.Trim() ?? "", StringComparison.Ordinal))
            {
                return false;
            }
        }
        return true;
    }

    public static GamepadSlotConfig? FindSlotForDevice(
        IReadOnlyList<GamepadSlotConfig>? slots,
        string serverIp,
        string? hardwareId)
    {
        if (slots is null || slots.Count == 0 || string.IsNullOrWhiteSpace(hardwareId))
        {
            return null;
        }

        return slots.FirstOrDefault(s =>
            !string.IsNullOrWhiteSpace(s.BoundHardwareId) &&
            string.Equals(s.BoundHardwareId, hardwareId.Trim(), StringComparison.OrdinalIgnoreCase) &&
            (string.IsNullOrWhiteSpace(s.BoundHostIp) ||
             string.Equals(s.BoundHostIp, serverIp.Trim(), StringComparison.OrdinalIgnoreCase)));
    }

    public static VirtualGamepadProfileInfo DescribeProfile(
        VirtualGamepadProfile profile,
        bool backendSupportsRumble) =>
        profile switch
        {
            VirtualGamepadProfile.Xbox360 => new VirtualGamepadProfileInfo(
                profile,
                "Xbox 360 (XInput)",
                backendSupportsRumble
                    ? "Rumble supported; Windows XInput games identify this slot as an Xbox 360 Controller."
                    : "Input only on this OS; Windows XInput games identify this slot as an Xbox 360 Controller.",
                backendSupportsRumble),
            VirtualGamepadProfile.XboxOne => new VirtualGamepadProfileInfo(
                profile,
                "Xbox One / Series",
                backendSupportsRumble
                    ? "Rumble supported via XInput and Bluetooth HID report 0x03."
                    : "Input only on this OS.",
                backendSupportsRumble),
            VirtualGamepadProfile.DualSense => new VirtualGamepadProfileInfo(
                profile,
                "DualSense (PS5)",
                backendSupportsRumble
                    ? "Rumble supported; exposes a distinct controller name in SDL and DirectInput games."
                    : "Input only on this OS; exposes a distinct controller name in SDL and DirectInput games.",
                backendSupportsRumble),
            VirtualGamepadProfile.SwitchPro => new VirtualGamepadProfileInfo(
                profile,
                "Switch Pro",
                backendSupportsRumble
                    ? "Rumble supported; exposes a distinct controller name in SDL and DirectInput games."
                    : "Input only on this OS; exposes a distinct controller name in SDL and DirectInput games.",
                backendSupportsRumble),
            _ => new VirtualGamepadProfileInfo(
                profile,
                profile.ToString(),
                "Input only.",
                false)
        };

    public static DeviceRoutingSummary ClassifyDeviceRouting(
        bool isAttachedRaw,
        bool isFavorite,
        GamepadSlotConfig? boundSlot,
        bool isLikelyGamepad,
        bool hostPaired)
    {
        if (boundSlot is not null)
        {
            return new DeviceRoutingSummary(
                DeviceRoutingMode.VirtualGamepadSlot,
                boundSlot.SlotIndex,
                RawAutoAttachPaused: isFavorite);
        }

        if (isAttachedRaw)
        {
            return new DeviceRoutingSummary(
                DeviceRoutingMode.RawUsbIpAttached,
                SlotIndex: null,
                RawAutoAttachPaused: false);
        }

        if (hostPaired && isLikelyGamepad)
        {
            return new DeviceRoutingSummary(
                DeviceRoutingMode.AvailableGamepad,
                SlotIndex: null,
                RawAutoAttachPaused: false);
        }

        return new DeviceRoutingSummary(
            DeviceRoutingMode.AvailableGenericUsb,
            SlotIndex: null,
            RawAutoAttachPaused: false);
    }

    public static bool IsLikelyGamepad(string? description, string? hardwareId)
    {
        if (!string.IsNullOrWhiteSpace(hardwareId))
        {
            int colon = hardwareId.IndexOf(':');
            if (colon == 4 && KnownGamepadVendorIds.Contains(hardwareId[..4]))
            {
                return true;
            }
        }

        if (!string.IsNullOrWhiteSpace(description))
        {
            foreach (string keyword in GamepadKeywords)
            {
                if (description.Contains(keyword, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static int FindIndex(IReadOnlyList<GamepadSlotConfig> slots, int slotIndex)
    {
        for (int i = 0; i < slots.Count; i++)
        {
            if (slots[i].SlotIndex == slotIndex)
            {
                return i;
            }
        }
        return -1;
    }

    private static List<GamepadSlotConfig> Renumber(List<GamepadSlotConfig> slots)
    {
        var result = new List<GamepadSlotConfig>(slots.Count);
        for (int i = 0; i < slots.Count; i++)
        {
            var item = slots[i];
            int newIndex = i + 1;
            string? label = item.Label;
            if (string.Equals(label?.Trim(), $"EtherBus Player {item.SlotIndex}", StringComparison.Ordinal))
            {
                label = $"EtherBus Player {newIndex}";
            }

            result.Add(item with { SlotIndex = newIndex, Label = label ?? $"EtherBus Player {newIndex}" });
        }
        return result;
    }
}
