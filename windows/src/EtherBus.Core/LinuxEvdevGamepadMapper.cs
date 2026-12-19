using System.Text.RegularExpressions;

namespace EtherBus.Core;

/// <summary>
/// Pure classification and anti-loopback rules for Linux /dev/input/event* devices.
/// </summary>
public static partial class EvdevCapabilityClassifier
{
    public const ushort EvSyn = 0x00;
    public const ushort EvKey = 0x01;
    public const ushort EvRel = 0x02;
    public const ushort EvAbs = 0x03;
    public const ushort EvFf = 0x15;

    public const ushort SynReport = 0x00;
    public const ushort SynDropped = 0x03;

    public const ushort BusUsb = 0x03;
    public const ushort BusBluetooth = 0x05;
    public const ushort BusVirtual = 0x06;

    public const ushort BtnSouth = 0x130; // BTN_GAMEPAD / A
    public const ushort BtnEast = 0x131;  // B
    public const ushort BtnNorth = 0x133; // Y
    public const ushort BtnWest = 0x134;  // X
    public const ushort BtnTl = 0x136;
    public const ushort BtnTr = 0x137;
    public const ushort BtnTl2 = 0x138;
    public const ushort BtnTr2 = 0x139;
    public const ushort BtnSelect = 0x13a;
    public const ushort BtnStart = 0x13b;
    public const ushort BtnMode = 0x13c;
    public const ushort BtnThumbL = 0x13d;
    public const ushort BtnThumbR = 0x13e;
    public const ushort BtnDpadUp = 0x220;
    public const ushort BtnDpadDown = 0x221;
    public const ushort BtnDpadLeft = 0x222;
    public const ushort BtnDpadRight = 0x223;

    public const ushort AbsX = 0x00;
    public const ushort AbsY = 0x01;
    public const ushort AbsZ = 0x02;
    public const ushort AbsRx = 0x03;
    public const ushort AbsRy = 0x04;
    public const ushort AbsRz = 0x05;
    public const ushort AbsGas = 0x09;
    public const ushort AbsBrake = 0x0a;
    public const ushort AbsHat0X = 0x10;
    public const ushort AbsHat0Y = 0x11;
    public const ushort AbsHat2X = 0x14;
    public const ushort AbsHat2Y = 0x15;

    public const ushort FfRumble = 0x50;
    public const ushort InputPropAccelerometer = 0x06;

    [GeneratedRegex(@"^([0-9a-fA-F]{2}:){5}[0-9a-fA-F]{2}$", RegexOptions.Compiled)]
    private static partial Regex BluetoothMacRegex();

    public static bool HasBit(ReadOnlySpan<byte> bitmask, int bit)
    {
        if (bit < 0)
        {
            return false;
        }

        int byteIndex = bit >> 3;
        return byteIndex < bitmask.Length && (bitmask[byteIndex] & (1 << (bit & 7))) != 0;
    }

    public static bool IsExcludedVirtualOrLoopback(
        string? canonicalSysfsPath,
        ushort busType,
        string? deviceName,
        string? uniqueId)
    {
        if (busType == BusVirtual)
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(deviceName) &&
            deviceName.TrimStart().StartsWith("EtherBus Virtual Pad", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(canonicalSysfsPath))
        {
            return true;
        }

        // All /dev/uinput devices live under /sys/devices/virtual/input/ regardless of spoofed BusType.
        if (canonicalSysfsPath.Contains("/virtual/input/", StringComparison.Ordinal))
        {
            return true;
        }

        // Never re-stream USB/IP imported virtual devices on symmetric role=both nodes.
        if (canonicalSysfsPath.Contains("/vhci_hcd.", StringComparison.Ordinal))
        {
            return true;
        }

        // BlueZ BLE HOGP controllers use /sys/devices/virtual/misc/uhid/; fail closed unless proven Bluetooth MAC.
        if (canonicalSysfsPath.Contains("/virtual/misc/uhid/", StringComparison.Ordinal))
        {
            return busType != BusBluetooth ||
                   string.IsNullOrWhiteSpace(uniqueId) ||
                   !BluetoothMacRegex().IsMatch(uniqueId.Trim());
        }

        // Reject any other /sys/devices/virtual/ path by default.
        if (canonicalSysfsPath.Contains("/sys/devices/virtual/", StringComparison.Ordinal))
        {
            return true;
        }

        return false;
    }

    public static bool IsPhysicalGamepad(
        ReadOnlySpan<byte> evBits,
        ReadOnlySpan<byte> keyBits,
        ReadOnlySpan<byte> propBits)
    {
        // Reject IMU/accelerometer sub-nodes (e.g., DualSense motion sensors).
        if (HasBit(propBits, InputPropAccelerometer))
        {
            return false;
        }

        if (!HasBit(evBits, EvKey))
        {
            return false;
        }

        // Standard Linux gamepad ABI (docs.kernel.org/input/gamepad.html): BTN_SOUTH (BTN_GAMEPAD)
        // is required for both analog and digital-only retro gamepads, excluding keyboards/mice/power buttons.
        return HasBit(keyBits, BtnSouth);
    }

    public static PhysicalGamepadTransport ClassifyTransport(ushort busType) => busType switch
    {
        BusUsb => PhysicalGamepadTransport.Usb,
        BusBluetooth => PhysicalGamepadTransport.Bluetooth,
        _ => PhysicalGamepadTransport.Unknown
    };

    /// <summary>
    /// Resolves whether a Linux kernel driver reports Xbox X/Y using legacy BTN_X (0x133) / BTN_Y (0x134)
    /// (verified in mainline drivers/input/joystick/xpad.c and xpadneo) or Documentation/input/gamepad.rst
    /// positional BTN_WEST (0x134) / BTN_NORTH (0x133) (hid-playstation, hid-nintendo).
    /// </summary>
    public static EvdevButtonConvention ResolveButtonConvention(string? kernelDriver)
    {
        if (string.IsNullOrWhiteSpace(kernelDriver))
        {
            return EvdevButtonConvention.LinuxGamepadSpec;
        }

        return kernelDriver.Trim().ToLowerInvariant() switch
        {
            "xpad" or "xpad-noone" or "xpadneo" or "hid-xpadneo" or
            "microsoft" or "hid-microsoft" or "xone-gip-gamepad" or "hid-steam"
                => EvdevButtonConvention.XpadLegacyXY,
            _ => EvdevButtonConvention.LinuxGamepadSpec
        };
    }
}

/// <summary>
/// Pure, deterministic mapper from Linux evdev events (EV_KEY, EV_ABS, EV_SYN) and axis
/// calibrations to canonical EtherBus GamepadInputState.
/// </summary>
public sealed class LinuxEvdevGamepadMapper(
    IReadOnlyDictionary<ushort, EvdevAxisCalibration> calibrations,
    EvdevButtonConvention buttonConvention = EvdevButtonConvention.LinuxGamepadSpec)
{
    private const uint MaskA = 0x0001;
    private const uint MaskB = 0x0002;
    private const uint MaskX = 0x0004;
    private const uint MaskY = 0x0008;
    private const uint MaskLb = 0x0010;
    private const uint MaskRb = 0x0020;
    private const uint MaskBack = 0x0040;
    private const uint MaskStart = 0x0080;
    private const uint MaskGuide = 0x0100;
    private const uint MaskLs = 0x0200;
    private const uint MaskRs = 0x0400;
    private const uint MaskDpadUp = 0x1000;
    private const uint MaskDpadDown = 0x2000;
    private const uint MaskDpadLeft = 0x4000;
    private const uint MaskDpadRight = 0x8000;

    private readonly IReadOnlyDictionary<ushort, EvdevAxisCalibration> _calibrations = calibrations;
    private readonly EvdevButtonConvention _buttonConvention = buttonConvention;
    // Prefer standard Linux ABS_Z / ABS_RZ triggers, falling back to ABS_BRAKE/ABS_GAS or ABS_HAT2Y/ABS_HAT2X.
    private readonly ushort? _leftTriggerAxis = ResolveAxis(calibrations, EvdevCapabilityClassifier.AbsZ, EvdevCapabilityClassifier.AbsBrake, EvdevCapabilityClassifier.AbsHat2Y);
    private readonly ushort? _rightTriggerAxis = ResolveAxis(calibrations, EvdevCapabilityClassifier.AbsRz, EvdevCapabilityClassifier.AbsGas, EvdevCapabilityClassifier.AbsHat2X);

    private uint _nonDpadButtons;
    private uint _digitalDpadBits;
    private uint _hatDpadBits;
    private byte _leftTrigger;
    private byte _rightTrigger;
    private short _leftStickX;
    private short _leftStickY;
    private short _rightStickX;
    private short _rightStickY;
    private bool _dirty;
    private bool _awaitingResync;

    public bool NeedsResync => _awaitingResync;

    public GamepadInputState CurrentState => new(
        Buttons: _nonDpadButtons | _digitalDpadBits | _hatDpadBits,
        LeftTrigger: _leftTrigger,
        RightTrigger: _rightTrigger,
        LeftStickX: _leftStickX,
        LeftStickY: _leftStickY,
        RightStickX: _rightStickX,
        RightStickY: _rightStickY);

    /// <summary>
    /// Synchronizes full key and axis state from kernel EVIOCGKEY and EVIOCGABS snapshots
    /// (called on device open and after SYN_DROPPED).
    /// </summary>
    public GamepadInputState SynchronizeFromKernelSnapshot(
        ReadOnlySpan<byte> activeKeyBits,
        IReadOnlyDictionary<ushort, int> currentAxisValues)
    {
        _nonDpadButtons = 0;
        _digitalDpadBits = 0;
        _hatDpadBits = 0;
        _leftTrigger = 0;
        _rightTrigger = 0;
        _leftStickX = 0;
        _leftStickY = 0;
        _rightStickX = 0;
        _rightStickY = 0;

        ushort[] keyCodes =
        [
            EvdevCapabilityClassifier.BtnSouth, EvdevCapabilityClassifier.BtnEast,
            EvdevCapabilityClassifier.BtnWest, EvdevCapabilityClassifier.BtnNorth,
            EvdevCapabilityClassifier.BtnTl, EvdevCapabilityClassifier.BtnTr,
            EvdevCapabilityClassifier.BtnTl2, EvdevCapabilityClassifier.BtnTr2,
            EvdevCapabilityClassifier.BtnSelect, EvdevCapabilityClassifier.BtnStart,
            EvdevCapabilityClassifier.BtnMode, EvdevCapabilityClassifier.BtnThumbL,
            EvdevCapabilityClassifier.BtnThumbR,
            EvdevCapabilityClassifier.BtnDpadUp, EvdevCapabilityClassifier.BtnDpadDown,
            EvdevCapabilityClassifier.BtnDpadLeft, EvdevCapabilityClassifier.BtnDpadRight
        ];

        foreach (ushort code in keyCodes)
        {
            if (EvdevCapabilityClassifier.HasBit(activeKeyBits, code))
            {
                ApplyKey(code, 1);
            }
        }

        foreach (var (axisCode, axisVal) in currentAxisValues)
        {
            ApplyAbs(axisCode, axisVal);
        }

        _awaitingResync = false;
        _dirty = false;
        return CurrentState;
    }

    /// <summary>
    /// Applies a single Linux input_event. Returns a new GamepadInputState when SYN_REPORT
    /// finishes a changed frame; sets NeedsResync when SYN_DROPPED occurs.
    /// </summary>
    public GamepadInputState? ApplyEvent(ushort type, ushort code, int value)
    {
        if (type == EvdevCapabilityClassifier.EvSyn)
        {
            if (code == EvdevCapabilityClassifier.SynDropped)
            {
                _awaitingResync = true;
                _dirty = false;
                return null;
            }

            if (code == EvdevCapabilityClassifier.SynReport)
            {
                if (_awaitingResync || !_dirty)
                {
                    return null;
                }

                _dirty = false;
                return CurrentState;
            }

            return null;
        }

        if (_awaitingResync)
        {
            return null;
        }

        if (type == EvdevCapabilityClassifier.EvKey)
        {
            if (ApplyKey(code, value))
            {
                _dirty = true;
            }
        }
        else if (type == EvdevCapabilityClassifier.EvAbs)
        {
            if (ApplyAbs(code, value))
            {
                _dirty = true;
            }
        }

        return null;
    }

    private bool ApplyKey(ushort code, int value)
    {
        bool pressed = value != 0;
        switch (code)
        {
            case EvdevCapabilityClassifier.BtnSouth: return SetBit(ref _nonDpadButtons, MaskA, pressed);
            case EvdevCapabilityClassifier.BtnEast: return SetBit(ref _nonDpadButtons, MaskB, pressed);
            case EvdevCapabilityClassifier.BtnNorth:
                return SetBit(ref _nonDpadButtons, _buttonConvention == EvdevButtonConvention.XpadLegacyXY ? MaskX : MaskY, pressed);
            case EvdevCapabilityClassifier.BtnWest:
                return SetBit(ref _nonDpadButtons, _buttonConvention == EvdevButtonConvention.XpadLegacyXY ? MaskY : MaskX, pressed);
            case EvdevCapabilityClassifier.BtnTl: return SetBit(ref _nonDpadButtons, MaskLb, pressed);
            case EvdevCapabilityClassifier.BtnTr: return SetBit(ref _nonDpadButtons, MaskRb, pressed);
            case EvdevCapabilityClassifier.BtnSelect: return SetBit(ref _nonDpadButtons, MaskBack, pressed);
            case EvdevCapabilityClassifier.BtnStart: return SetBit(ref _nonDpadButtons, MaskStart, pressed);
            case EvdevCapabilityClassifier.BtnMode: return SetBit(ref _nonDpadButtons, MaskGuide, pressed);
            case EvdevCapabilityClassifier.BtnThumbL: return SetBit(ref _nonDpadButtons, MaskLs, pressed);
            case EvdevCapabilityClassifier.BtnThumbR: return SetBit(ref _nonDpadButtons, MaskRs, pressed);
            case EvdevCapabilityClassifier.BtnDpadUp: return SetBit(ref _digitalDpadBits, MaskDpadUp, pressed);
            case EvdevCapabilityClassifier.BtnDpadDown: return SetBit(ref _digitalDpadBits, MaskDpadDown, pressed);
            case EvdevCapabilityClassifier.BtnDpadLeft: return SetBit(ref _digitalDpadBits, MaskDpadLeft, pressed);
            case EvdevCapabilityClassifier.BtnDpadRight: return SetBit(ref _digitalDpadBits, MaskDpadRight, pressed);
            case EvdevCapabilityClassifier.BtnTl2 when _leftTriggerAxis is null:
                byte lt = pressed ? (byte)255 : (byte)0;
                if (lt == _leftTrigger) { return false; }
                _leftTrigger = lt;
                return true;
            case EvdevCapabilityClassifier.BtnTr2 when _rightTriggerAxis is null:
                byte rt = pressed ? (byte)255 : (byte)0;
                if (rt == _rightTrigger) { return false; }
                _rightTrigger = rt;
                return true;
            default:
                return false;
        }
    }

    private bool ApplyAbs(ushort code, int value)
    {
        if (code == EvdevCapabilityClassifier.AbsHat0X)
        {
            uint next = (_hatDpadBits & ~(MaskDpadLeft | MaskDpadRight))
                | (value < 0 ? MaskDpadLeft : 0u)
                | (value > 0 ? MaskDpadRight : 0u);
            if (next == _hatDpadBits) { return false; }
            _hatDpadBits = next;
            return true;
        }

        if (code == EvdevCapabilityClassifier.AbsHat0Y)
        {
            uint next = (_hatDpadBits & ~(MaskDpadUp | MaskDpadDown))
                | (value < 0 ? MaskDpadUp : 0u)
                | (value > 0 ? MaskDpadDown : 0u);
            if (next == _hatDpadBits) { return false; }
            _hatDpadBits = next;
            return true;
        }

        if (_leftTriggerAxis == code)
        {
            byte scaled = ScaleTrigger(value, _calibrations.GetValueOrDefault(code));
            if (scaled == _leftTrigger) { return false; }
            _leftTrigger = scaled;
            return true;
        }

        if (_rightTriggerAxis == code)
        {
            byte scaled = ScaleTrigger(value, _calibrations.GetValueOrDefault(code));
            if (scaled == _rightTrigger) { return false; }
            _rightTrigger = scaled;
            return true;
        }

        switch (code)
        {
            case EvdevCapabilityClassifier.AbsX:
                short lx = ScaleStick(value, _calibrations.GetValueOrDefault(code), invertY: false);
                if (lx == _leftStickX) { return false; }
                _leftStickX = lx;
                return true;
            case EvdevCapabilityClassifier.AbsY:
                short ly = ScaleStick(value, _calibrations.GetValueOrDefault(code), invertY: true);
                if (ly == _leftStickY) { return false; }
                _leftStickY = ly;
                return true;
            case EvdevCapabilityClassifier.AbsRx:
                short rx = ScaleStick(value, _calibrations.GetValueOrDefault(code), invertY: false);
                if (rx == _rightStickX) { return false; }
                _rightStickX = rx;
                return true;
            case EvdevCapabilityClassifier.AbsRy:
                short ry = ScaleStick(value, _calibrations.GetValueOrDefault(code), invertY: true);
                if (ry == _rightStickY) { return false; }
                _rightStickY = ry;
                return true;
            default:
                return false;
        }
    }

    public static short ScaleStick(int rawValue, EvdevAxisCalibration? cal, bool invertY)
    {
        int min = cal is not null && cal.Maximum > cal.Minimum ? cal.Minimum : -32768;
        int max = cal is not null && cal.Maximum > cal.Minimum ? cal.Maximum : 32767;

        double normalized = Math.Clamp((rawValue - (double)min) / (max - (double)min), 0.0, 1.0);
        int signed = (int)Math.Round(normalized * 65535.0 - 32768.0);
        if (invertY)
        {
            signed = -signed;
        }

        return (short)Math.Clamp(signed, short.MinValue, short.MaxValue);
    }

    public static byte ScaleTrigger(int rawValue, EvdevAxisCalibration? cal)
    {
        int min = cal is not null && cal.Maximum > cal.Minimum ? cal.Minimum : 0;
        int max = cal is not null && cal.Maximum > cal.Minimum ? cal.Maximum : 255;

        double normalized = Math.Clamp((rawValue - (double)min) / (max - (double)min), 0.0, 1.0);
        return (byte)Math.Clamp((int)Math.Round(normalized * 255.0), 0, 255);
    }

    private static ushort? ResolveAxis(IReadOnlyDictionary<ushort, EvdevAxisCalibration> cals, params ushort[] candidates)
    {
        foreach (ushort candidate in candidates)
        {
            if (cals.ContainsKey(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    private static bool SetBit(ref uint bits, uint mask, bool set)
    {
        uint next = set ? (bits | mask) : (bits & ~mask);
        if (next == bits)
        {
            return false;
        }
        bits = next;
        return true;
    }
}
