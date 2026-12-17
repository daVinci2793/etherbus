namespace EtherBus.Core;

/// <summary>
/// Pure functional decoder for HIDMaestro output packets across all supported virtual gamepad
/// profiles (Xbox 360, Xbox One/Series BT, DualSense, and Switch Pro).
/// In HIDMaestro HMOutputPacket, ReportId is carried separately and Data contains bytes after ReportId.
/// </summary>
public static class HidMaestroRumbleDecoder
{
    public const byte HidOutputSource = 0;
    public const byte XInputOutputSource = 2;

    private const byte XusbVibrationFlag = 0x02;
    private const byte XboxOneBtReportId = 0x03;
    // Xbox One/Series HID PID enable_actuators bits: 0x08=leftTrig, 0x04=rightTrig, 0x02=leftMain, 0x01=rightMain.
    private const byte XboxOneLeftMainBit = 0x02;
    private const byte XboxOneRightMainBit = 0x01;
    private const byte DualSenseUsbReportId = 0x02;
    private const byte DualSenseBtReportId = 0x31;
    private const byte DualSenseRumbleValidMask = 0x03;

    public static bool UsesDecodedOutputEvent(VirtualGamepadProfile profile) =>
        profile is VirtualGamepadProfile.DualSense or VirtualGamepadProfile.SwitchPro;

    /// <summary>
    /// Returns true for well-known non-rumble output reports (such as Windows xusb22.sys LED-ring
    /// assignment packets on virtual Xbox 360/One slots) so they are ignored quietly without
    /// producing false "unrecognized output" diagnostics.
    /// </summary>
    public static bool IsKnownNonRumbleOutput(
        VirtualGamepadProfile profile,
        byte source,
        byte reportId,
        ReadOnlySpan<byte> data) =>
        source == XInputOutputSource &&
        profile is VirtualGamepadProfile.Xbox360 or VirtualGamepadProfile.XboxOne &&
        data.Length >= 5 &&
        (data[4] & XusbVibrationFlag) == 0;

    /// <summary>
    /// Decodes rumble motor magnitudes from a raw HIDMaestro HMOutputPacket (ReportId + post-ReportId Data).
    /// </summary>
    public static bool TryDecodeOutputPacket(
        VirtualGamepadProfile profile,
        byte source,
        byte reportId,
        ReadOnlySpan<byte> data,
        byte currentLarge,
        byte currentSmall,
        out byte largeMotor,
        out byte smallMotor)
    {
        (largeMotor, smallMotor) = (currentLarge, currentSmall);

        // XInputSetState (5-byte XUSB_SET_STATE: [userIndex, led, left, right, flags]) applies to
        // Xbox 360 and Xbox One/Series (via xinputhid on Windows).
        if (source == XInputOutputSource)
        {
            if (profile is not (VirtualGamepadProfile.Xbox360 or VirtualGamepadProfile.XboxOne))
            {
                return false;
            }

            if (data.Length >= 5 && (data[4] & XusbVibrationFlag) != 0)
            {
                (largeMotor, smallMotor) = (data[2], data[3]);
                return true;
            }
            return false;
        }

        if (source != HidOutputSource)
        {
            return false;
        }

        return profile switch
        {
            VirtualGamepadProfile.Xbox360 => TryDecodeXbox360Hid(data, out largeMotor, out smallMotor),
            VirtualGamepadProfile.XboxOne => TryDecodeXboxOneHid(reportId, data, currentLarge, currentSmall, out largeMotor, out smallMotor),
            VirtualGamepadProfile.DualSense => TryDecodeDualSenseHid(reportId, data, out largeMotor, out smallMotor),
            _ => false
        };
    }

    /// <summary>
    /// Decodes rumble magnitudes from HIDMaestro's HMOutputDecodedEventArgs.Fields dictionary
    /// (used by profiles with declared decoders such as DualSense and Switch Pro).
    /// </summary>
    public static bool TryDecodeNamedFields(
        IReadOnlyDictionary<string, object>? fields,
        out byte largeMotor,
        out byte smallMotor)
    {
        (largeMotor, smallMotor) = (0, 0);
        if (fields is null)
        {
            return false;
        }

        // DualSense USB output reports carry validFlag0 where bits 0..1 enable vibration/haptics;
        // ignore LED-only or trigger-only packets that do not update motor levels.
        if (fields.TryGetValue("validFlag0", out object? validFlagObj) &&
            TryConvertByte(validFlagObj, out byte validFlag0) &&
            (validFlag0 & DualSenseRumbleValidMask) == 0)
        {
            return false;
        }

        bool hasLeft = fields.TryGetValue("leftMotor", out object? leftObj) && TryConvertByte(leftObj, out largeMotor);
        bool hasRight = fields.TryGetValue("rightMotor", out object? rightObj) && TryConvertByte(rightObj, out smallMotor);
        return hasLeft || hasRight;
    }

    private static bool TryDecodeXbox360Hid(ReadOnlySpan<byte> data, out byte largeMotor, out byte smallMotor)
    {
        (largeMotor, smallMotor) = (0, 0);
        if (data.Length >= 5 && data[0] == 0x00 && data[1] == 0x08)
        {
            (largeMotor, smallMotor) = (data[3], data[4]);
            return true;
        }
        return false;
    }

    private static bool TryDecodeXboxOneHid(
        byte reportId,
        ReadOnlySpan<byte> data,
        byte currentLarge,
        byte currentSmall,
        out byte largeMotor,
        out byte smallMotor)
    {
        (largeMotor, smallMotor) = (currentLarge, currentSmall);
        // HIDMaestro strips ReportId into HMOutputPacket.ReportId (0x00 on UMDF2 xbox-series-xs-bt,
        // 0x03 on bluetoothHid). Data is the 8-byte payload after ReportId:
        // [0]=enableMask (bit1=leftMain, bit0=rightMain), [1]=leftTrig, [2]=rightTrig,
        // [3]=leftMain (0..100), [4]=rightMain (0..100), [5]=duration (10ms units), [6]=delay, [7]=loop.
        if (reportId is not (0x00 or XboxOneBtReportId) || data.Length < 6)
        {
            return false;
        }

        byte enableMask = data[0];
        byte duration = data[5];
        bool touchesLeft = (enableMask & XboxOneLeftMainBit) != 0;
        bool touchesRight = (enableMask & XboxOneRightMainBit) != 0;
        if (!touchesLeft && !touchesRight)
        {
            return false;
        }

        if (duration == 0)
        {
            if (touchesLeft)
            {
                largeMotor = 0;
            }

            if (touchesRight)
            {
                smallMotor = 0;
            }

            return true;
        }

        if (touchesLeft)
        {
            largeMotor = (byte)((Math.Min(data[3], (byte)100) * 255 + 50) / 100);
        }

        if (touchesRight)
        {
            smallMotor = (byte)((Math.Min(data[4], (byte)100) * 255 + 50) / 100);
        }

        return true;
    }

    private static bool TryDecodeDualSenseHid(
        byte reportId,
        ReadOnlySpan<byte> data,
        out byte largeMotor,
        out byte smallMotor)
    {
        (largeMotor, smallMotor) = (0, 0);
        // HIDMaestro strips ReportId into HMOutputPacket.ReportId:
        // USB Report 0x02: Data[0]=validFlag0, Data[2]=rightMotor (small), Data[3]=leftMotor (large).
        if (reportId == DualSenseUsbReportId && data.Length >= 4)
        {
            if ((data[0] & DualSenseRumbleValidMask) == 0)
            {
                return false;
            }

            (largeMotor, smallMotor) = (data[3], data[2]);
            return true;
        }

        // Bluetooth Report 0x31: Data[1]=validFlag0, Data[3]=rightMotor (small), Data[4]=leftMotor (large).
        if (reportId == DualSenseBtReportId && data.Length >= 5)
        {
            if ((data[1] & DualSenseRumbleValidMask) == 0)
            {
                return false;
            }

            (largeMotor, smallMotor) = (data[4], data[3]);
            return true;
        }

        return false;
    }

    private static bool TryConvertByte(object? value, out byte result)
    {
        switch (value)
        {
            case byte b:
                result = b;
                return true;
            case int i and >= 0 and <= 255:
                result = (byte)i;
                return true;
            case uint u and <= 255:
                result = (byte)u;
                return true;
            case short s and >= 0 and <= 255:
                result = (byte)s;
                return true;
            case ushort us and <= 255:
                result = (byte)us;
                return true;
            case long l and >= 0 and <= 255:
                result = (byte)l;
                return true;
            default:
                result = 0;
                return false;
        }
    }
}
