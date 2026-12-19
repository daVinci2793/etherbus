using System.Text.RegularExpressions;

namespace EtherBus.Core;

public enum VirtualGamepadProfile
{
    Xbox360,
    XboxOne,
    DualSense,
    SwitchPro
}

public enum GamepadSlotState
{
    Unmounted,
    Idle,
    Active,
    Disconnected,
    Conflict
}

public sealed record GamepadSlotConfig(
    int SlotIndex,
    string Label,
    VirtualGamepadProfile Profile = VirtualGamepadProfile.Xbox360,
    string? BoundHostIp = null,
    string? BoundHardwareId = null,
    string? BoundSerial = null,
    int DeadManTimeoutMs = 500,
    string? BoundDeviceName = null);

public sealed record GamepadSlotStatus(
    GamepadSlotConfig Config,
    GamepadSlotState State,
    int? ObservedOsSlotIndex = null,
    string? ConflictReason = null,
    DateTimeOffset? LastPacketUtc = null,
    double PacketsPerSecond = 0,
    bool SupportsRumble = false);

public sealed record GamepadSlotLiveSnapshot(
    int SlotIndex,
    GamepadSlotState State,
    GamepadInputState StateSnapshot,
    double PacketsPerSecond,
    long DroppedFrames,
    DateTimeOffset? LastPacketUtc,
    bool SupportsRumble,
    bool HasActiveSender);

public sealed record GamepadLiveStatesResponse(
    IReadOnlyList<GamepadSlotLiveSnapshot> Slots,
    DateTimeOffset CapturedAtUtc);

public sealed record TestGamepadRumblePayload(
    int SlotIndex,
    byte LargeMotor,
    byte SmallMotor,
    int DurationMs = 400);

public sealed record GamepadInputState(
    uint Buttons,
    byte LeftTrigger,
    byte RightTrigger,
    short LeftStickX,
    short LeftStickY,
    short RightStickX,
    short RightStickY)
{
    public static readonly GamepadInputState Neutral = new(0, 0, 0, 0, 0, 0, 0);
}

public sealed record GamepadRumbleState(
    int SlotIndex,
    byte LargeMotor,
    byte SmallMotor,
    DateTimeOffset TimestampUtc);

public static partial class GamepadValidation
{
    [GeneratedRegex(@"^[0-9a-fA-F]{4}:[0-9a-fA-F]{4}$", RegexOptions.Compiled)]
    private static partial Regex HardwareIdRegex();

    public static Result<GamepadSlotConfig> ValidateSlotConfig(GamepadSlotConfig slot)
    {
        if (!Enum.IsDefined(slot.Profile))
        {
            return Result<GamepadSlotConfig>.Fail("INVALID_PROFILE", "Unknown virtual gamepad profile.");
        }

        if (slot.SlotIndex is < 1 or > 4)
        {
            return Result<GamepadSlotConfig>.Fail("INVALID_SLOT_INDEX", $"SlotIndex {slot.SlotIndex} must be between 1 and 4.");
        }

        string label = slot.Label?.Trim() ?? string.Empty;
        if (label.Length is < 1 or > 40)
        {
            return Result<GamepadSlotConfig>.Fail("INVALID_SLOT_LABEL", "Slot label must be 1 to 40 characters.");
        }

        if (slot.DeadManTimeoutMs is < 200 or > 5000)
        {
            return Result<GamepadSlotConfig>.Fail("INVALID_DEADMAN_TIMEOUT", $"DeadManTimeoutMs {slot.DeadManTimeoutMs} must be between 200 and 5000.");
        }

        string? normalizedHost = null;
        if (!string.IsNullOrWhiteSpace(slot.BoundHostIp))
        {
            var hostRes = DeviceLifecycleEngine.ValidateHostAddress(slot.BoundHostIp);
            if (!hostRes.IsSuccess)
            {
                return Result<GamepadSlotConfig>.Fail(hostRes.ErrorCode, hostRes.ErrorMessage);
            }

            normalizedHost = hostRes.Value;
        }

        string? normalizedHwId = null;
        if (!string.IsNullOrWhiteSpace(slot.BoundHardwareId))
        {
            string trimmedHw = slot.BoundHardwareId.Trim().ToLowerInvariant();
            if (!HardwareIdRegex().IsMatch(trimmedHw))
            {
                return Result<GamepadSlotConfig>.Fail("INVALID_HARDWARE_ID", $"BoundHardwareId '{slot.BoundHardwareId}' must be formatted as vid:pid.");
            }

            normalizedHwId = trimmedHw;
        }

        string? normalizedSerial = string.IsNullOrWhiteSpace(slot.BoundSerial) ? null : slot.BoundSerial.Trim();
        string? normalizedDeviceName = normalizedHwId is null
            ? null
            : NormalizeDeviceName(slot.BoundDeviceName, normalizedHwId);
        return Result<GamepadSlotConfig>.Ok(slot with
        {
            Label = label,
            BoundHostIp = normalizedHost,
            BoundHardwareId = normalizedHwId,
            BoundSerial = normalizedSerial,
            BoundDeviceName = normalizedDeviceName
        });
    }

    public static string? NormalizeDeviceName(string? rawName, string? hardwareId = null)
    {
        if (string.IsNullOrWhiteSpace(rawName))
        {
            return null;
        }

        string cleaned = new string([.. rawName.Trim().Where(static c => !char.IsControl(c))]).Trim();
        if (cleaned.Length == 0)
        {
            return null;
        }

        if (cleaned.Length > 120)
        {
            cleaned = cleaned[..120].TrimEnd();
        }

        if (!string.IsNullOrWhiteSpace(hardwareId) &&
            string.Equals(cleaned, hardwareId.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return cleaned;
    }
}
