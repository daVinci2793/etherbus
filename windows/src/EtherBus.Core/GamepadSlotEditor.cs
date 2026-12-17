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

public sealed record ControllerPickerOption(
    string Display,
    string? DeviceName,
    string HardwareId,
    string? HostIp);

/// <summary>
/// Pure functional operations for managing the ordered list of persistent virtual gamepad slots
/// (1..MaxSlots) with explicit add, targeted remove, reorder, and device opt-in helpers.
/// </summary>
public static partial class GamepadSlotEditor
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
        string? label = null,
        string? boundDeviceName = null)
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
        string? nextDeviceName = normalizedHw is null
            ? null
            : GamepadValidation.NormalizeDeviceName(boundDeviceName, normalizedHw);
        var next = current.ToList();
        next.Add(new GamepadSlotConfig(
            SlotIndex: nextIndex,
            Label: nextLabel,
            Profile: VirtualGamepadProfile.Xbox360,
            BoundHostIp: nextHost,
            BoundHardwareId: normalizedHw,
            BoundDeviceName: nextDeviceName));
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

    public static IReadOnlyList<ControllerPickerOption> BuildControllerOptions(
        IReadOnlyList<DiscoveredHost>? hosts,
        IReadOnlyList<SavedFavorite>? favorites,
        IReadOnlyList<GamepadSlotConfig>? slots)
    {
        var raw = new List<(string? DeviceName, string HardwareId, string? HostIp)>();
        var seen = new HashSet<(string Host, string Hw)>();

        void TryAdd(string? hostIp, string? hardwareId, string? deviceName)
        {
            if (string.IsNullOrWhiteSpace(hardwareId))
            {
                return;
            }

            string normalizedHw = hardwareId.Trim().ToLowerInvariant();
            string? normalizedHost = string.IsNullOrWhiteSpace(hostIp) ? null : hostIp.Trim();
            var key = (normalizedHost?.ToLowerInvariant() ?? string.Empty, normalizedHw);
            if (!seen.Add(key))
            {
                return;
            }

            string? normalizedName = GamepadValidation.NormalizeDeviceName(deviceName, normalizedHw);
            raw.Add((normalizedName, normalizedHw, normalizedHost));
        }

        if (hosts is not null)
        {
            foreach (var h in hosts)
            {
                foreach (var d in h.Devices)
                {
                    TryAdd(h.ServerIp, d.HardwareId, d.Description);
                }
            }
        }

        if (favorites is not null)
        {
            foreach (var f in favorites)
            {
                TryAdd(f.ServerIp, f.HardwareId, f.Description);
            }
        }

        if (slots is not null)
        {
            foreach (var s in slots)
            {
                TryAdd(s.BoundHostIp, s.BoundHardwareId, s.BoundDeviceName);
            }
        }

        var hwCounts = raw
            .GroupBy(static r => r.HardwareId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(static g => g.Key, static g => g.Count(), StringComparer.OrdinalIgnoreCase);

        var options = new List<ControllerPickerOption>(raw.Count);
        foreach (var (deviceName, hw, hostIp) in raw)
        {
            string baseLabel = deviceName is not null ? $"{deviceName} ({hw})" : hw;
            string display = hwCounts[hw] > 1 && !string.IsNullOrEmpty(hostIp)
                ? $"{baseLabel} @ {hostIp}"
                : baseLabel;
            options.Add(new ControllerPickerOption(display, deviceName, hw, hostIp));
        }

        return options;
    }

    public static ControllerPickerOption? FindMatchingOption(
        IReadOnlyList<ControllerPickerOption> options,
        GamepadSlotConfig slot)
    {
        if (string.IsNullOrWhiteSpace(slot.BoundHardwareId))
        {
            return null;
        }

        string targetHw = slot.BoundHardwareId.Trim();
        if (!string.IsNullOrWhiteSpace(slot.BoundHostIp))
        {
            string targetHost = slot.BoundHostIp.Trim();
            var exact = options.FirstOrDefault(o =>
                string.Equals(o.HardwareId, targetHw, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(o.HostIp, targetHost, StringComparison.OrdinalIgnoreCase));
            if (exact is not null)
            {
                return exact;
            }
        }

        return options.FirstOrDefault(o =>
            string.Equals(o.HardwareId, targetHw, StringComparison.OrdinalIgnoreCase));
    }

    public static GamepadSlotConfig ApplyControllerSelection(
        GamepadSlotConfig current,
        ControllerPickerOption? selectedOption,
        bool isUnassignedSelected,
        string? manualText,
        string? fallbackHostIp)
    {
        if (isUnassignedSelected)
        {
            return current with
            {
                BoundHardwareId = null,
                BoundDeviceName = null,
                BoundSerial = null
            };
        }

        if (selectedOption is not null)
        {
            bool sameHw = string.Equals(current.BoundHardwareId, selectedOption.HardwareId, StringComparison.OrdinalIgnoreCase);
            string? resolvedHost = selectedOption.HostIp ?? current.BoundHostIp ?? fallbackHostIp;
            bool sameHost = string.Equals(current.BoundHostIp ?? "", resolvedHost ?? "", StringComparison.OrdinalIgnoreCase);
            string? resolvedName = selectedOption.DeviceName ?? (sameHw ? current.BoundDeviceName : null);
            return current with
            {
                BoundHardwareId = selectedOption.HardwareId,
                BoundHostIp = resolvedHost,
                BoundDeviceName = resolvedName,
                BoundSerial = sameHw && sameHost ? current.BoundSerial : null
            };
        }

        string trimmed = manualText?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(trimmed) || string.Equals(trimmed, "(Unassigned)", StringComparison.OrdinalIgnoreCase))
        {
            return current with
            {
                BoundHardwareId = null,
                BoundDeviceName = null,
                BoundSerial = null
            };
        }

        // Only commit a manually entered complete VID:PID; never overwrite from an unchanged display string on LostFocus.
        var match = ExactHardwareIdRegex().Match(trimmed);
        if (!match.Success)
        {
            return current;
        }

        string typedHw = match.Groups[1].Value.ToLowerInvariant();
        if (string.Equals(current.BoundHardwareId, typedHw, StringComparison.OrdinalIgnoreCase))
        {
            return current;
        }

        return current with
        {
            BoundHardwareId = typedHw,
            BoundHostIp = current.BoundHostIp ?? fallbackHostIp,
            BoundDeviceName = null,
            BoundSerial = null
        };
    }

    [System.Text.RegularExpressions.GeneratedRegex("\\A([0-9a-fA-F]{4}:[0-9a-fA-F]{4})\\z")]
    private static partial System.Text.RegularExpressions.Regex ExactHardwareIdRegex();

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
