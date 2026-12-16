namespace EtherBus.Core;

/// <summary>
/// Pure hardware quirk helpers (custom USB serial validation and Logitech Unifying receiver detection).
/// </summary>
public static class DeviceQuirks
{
    private static readonly HashSet<string> LogitechReceiverIds = new(StringComparer.OrdinalIgnoreCase)
    {
        "046d:c52b", // Logitech Unifying Receiver
        "046d:c52f", // Logitech Nano Receiver
        "046d:c534", // Logitech Nano Receiver (v2)
        "046d:c548"  // Logitech Bolt Receiver
    };

    public static bool IsLogitechWirelessReceiver(string? hardwareId) =>
        !string.IsNullOrWhiteSpace(hardwareId) && LogitechReceiverIds.Contains(hardwareId.Trim());

    public static Result<string> ValidateCustomSerial(string? serial)
    {
        string trimmed = serial?.Trim() ?? string.Empty;
        if (trimmed.Length is 0 or > 15)
        {
            return Result<string>.Fail("INVALID_SERIAL", "USB serial number must be 1 to 15 printable ASCII characters.");
        }

        if (trimmed.Any(c => c is < (char)0x20 or > (char)0x7E))
        {
            return Result<string>.Fail("INVALID_SERIAL", "USB serial number must contain printable ASCII characters only.");
        }

        return Result<string>.Ok(trimmed);
    }
}
