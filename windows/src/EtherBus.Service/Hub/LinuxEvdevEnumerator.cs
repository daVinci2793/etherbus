using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using EtherBus.Core;
using Microsoft.Extensions.Logging;
using Microsoft.Win32.SafeHandles;

namespace EtherBus.Service.Hub;

/// <summary>
/// Pure managed Linux /dev/input/event* physical gamepad enumerator using kernel evdev ioctls
/// and sysfs topology inspection for anti-loopback exclusion of uinput, vhci_hcd, and unverified UHID nodes.
/// </summary>
public sealed partial class LinuxEvdevEnumerator(
    ILogger<LinuxEvdevEnumerator>? logger = null,
    string devInputRoot = "/dev/input",
    string sysClassInputRoot = "/sys/class/input") : ILinuxEvdevEnumerator
{
    private const int O_RDONLY = 0;
    private const int O_NONBLOCK = 0x800;
    private const int O_CLOEXEC = 0x80000;

    // Verified against Debian 13 <linux/input.h> and asm-generic/ioctl.h (identical on x86_64 and aarch64).
    private const nuint EVIOCGID = 0x80084502;
    private const nuint EVIOCGNAME_256 = 0x81004506;
    private const nuint EVIOCGUNIQ_256 = 0x81004508;
    private const nuint EVIOCGPROP_8 = 0x80084509;
    private const nuint EVIOCGBIT_EV_8 = 0x80084520;
    private const nuint EVIOCGBIT_KEY_96 = 0x80604521;
    private const nuint EVIOCGBIT_ABS_8 = 0x80084523;
    private const nuint EVIOCGBIT_FF_16 = 0x80104535;
    private const nuint EVIOCGABS_BASE = 0x80184540;

    private static readonly ushort[] GamepadAxisCodes =
    [
        EvdevCapabilityClassifier.AbsX,
        EvdevCapabilityClassifier.AbsY,
        EvdevCapabilityClassifier.AbsZ,
        EvdevCapabilityClassifier.AbsRx,
        EvdevCapabilityClassifier.AbsRy,
        EvdevCapabilityClassifier.AbsRz,
        EvdevCapabilityClassifier.AbsGas,
        EvdevCapabilityClassifier.AbsBrake,
        EvdevCapabilityClassifier.AbsHat0X,
        EvdevCapabilityClassifier.AbsHat0Y,
        EvdevCapabilityClassifier.AbsHat2X,
        EvdevCapabilityClassifier.AbsHat2Y
    ];

    [GeneratedRegex(@"^event\d+$", RegexOptions.Compiled)]
    private static partial Regex EventNodeRegex();

    [GeneratedRegex(@"^\d+-[0-9.]+$", RegexOptions.Compiled)]
    private static partial Regex UsbBusIdSegmentRegex();

    [StructLayout(LayoutKind.Sequential)]
    private struct InputId
    {
        public ushort BusType;
        public ushort Vendor;
        public ushort Product;
        public ushort Version;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct InputAbsInfo
    {
        public int Value;
        public int Minimum;
        public int Maximum;
        public int Fuzz;
        public int Flat;
        public int Resolution;
    }

    private sealed class EvdevFdHandle : SafeHandleMinusOneIsInvalid
    {
        public EvdevFdHandle(int fd) : base(ownsHandle: true) => SetHandle(fd);
        protected override bool ReleaseHandle() => close((int)handle) == 0;
    }

    [LibraryImport("libc", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int open(string pathname, int flags);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int close(int fd);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int ioctl(EvdevFdHandle fd, nuint request, out InputId id);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int ioctl(EvdevFdHandle fd, nuint request, out InputAbsInfo absInfo);

    [LibraryImport("libc", SetLastError = true)]
    private static unsafe partial int ioctl(EvdevFdHandle fd, nuint request, byte* buffer);

    private readonly ILogger<LinuxEvdevEnumerator>? _logger = logger;
    private readonly string _devInputRoot = devInputRoot;
    private readonly string _sysClassInputRoot = sysClassInputRoot;

    public IReadOnlyList<PhysicalGamepadDescriptor> EnumerateGamepads()
    {
        if (!OperatingSystem.IsLinux() || !Directory.Exists(_devInputRoot))
        {
            return [];
        }

        string[] entries;
        try
        {
            entries = Directory.GetFiles(_devInputRoot, "event*");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (_logger is not null && _logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug(ex, "Unable to list {DevInputRoot} for gamepad enumeration.", _devInputRoot);
            }
            return [];
        }

        Array.Sort(entries, StringComparer.Ordinal);
        var result = new List<PhysicalGamepadDescriptor>();
        foreach (string devPath in entries)
        {
            string key = Path.GetFileName(devPath);
            if (!EventNodeRegex().IsMatch(key))
            {
                continue;
            }

            var desc = TryInspectEventNode(devPath, key);
            if (desc is not null)
            {
                result.Add(desc);
            }
        }

        return result;
    }

    private unsafe PhysicalGamepadDescriptor? TryInspectEventNode(string devPath, string eventKey)
    {
        string? canonicalSysfsPath = ResolveSysfsDevicePath(eventKey);

        // Quick pre-open anti-loopback check before opening /dev/input/eventN.
        if (string.IsNullOrWhiteSpace(canonicalSysfsPath) ||
            canonicalSysfsPath.Contains("/virtual/input/", StringComparison.Ordinal) ||
            canonicalSysfsPath.Contains("/vhci_hcd.", StringComparison.Ordinal))
        {
            return null;
        }

        int rawFd = open(devPath, O_RDONLY | O_NONBLOCK | O_CLOEXEC);
        if (rawFd < 0)
        {
            return null;
        }

        using var fd = new EvdevFdHandle(rawFd);
        if (ioctl(fd, EVIOCGID, out InputId id) < 0)
        {
            return null;
        }

        string name = ReadIoctlString(fd, EVIOCGNAME_256);
        string? uniq = ReadIoctlString(fd, EVIOCGUNIQ_256);
        if (string.IsNullOrWhiteSpace(uniq))
        {
            uniq = null;
        }

        if (EvdevCapabilityClassifier.IsExcludedVirtualOrLoopback(canonicalSysfsPath, id.BusType, name, uniq))
        {
            return null;
        }

        byte* evBits = stackalloc byte[8];
        byte* keyBits = stackalloc byte[96];
        byte* propBits = stackalloc byte[8];
        byte* absBits = stackalloc byte[8];
        byte* ffBits = stackalloc byte[16];

        new Span<byte>(evBits, 8).Clear();
        new Span<byte>(keyBits, 96).Clear();
        new Span<byte>(propBits, 8).Clear();
        new Span<byte>(absBits, 8).Clear();
        new Span<byte>(ffBits, 16).Clear();

        if (ioctl(fd, EVIOCGBIT_EV_8, evBits) < 0 ||
            ioctl(fd, EVIOCGBIT_KEY_96, keyBits) < 0)
        {
            return null;
        }

        _ = ioctl(fd, EVIOCGPROP_8, propBits);

        if (!EvdevCapabilityClassifier.IsPhysicalGamepad(
                new ReadOnlySpan<byte>(evBits, 8),
                new ReadOnlySpan<byte>(keyBits, 96),
                new ReadOnlySpan<byte>(propBits, 8)))
        {
            return null;
        }

        var calibrations = new Dictionary<ushort, EvdevAxisCalibration>();
        if (EvdevCapabilityClassifier.HasBit(new ReadOnlySpan<byte>(evBits, 8), EvdevCapabilityClassifier.EvAbs) &&
            ioctl(fd, EVIOCGBIT_ABS_8, absBits) >= 0)
        {
            var absSpan = new ReadOnlySpan<byte>(absBits, 8);
            foreach (ushort code in GamepadAxisCodes)
            {
                if (EvdevCapabilityClassifier.HasBit(absSpan, code) &&
                    ioctl(fd, EVIOCGABS_BASE + code, out InputAbsInfo info) >= 0)
                {
                    calibrations[code] = new EvdevAxisCalibration(info.Minimum, info.Maximum, info.Flat, info.Fuzz);
                }
            }
        }

        bool supportsRumble = false;
        if (EvdevCapabilityClassifier.HasBit(new ReadOnlySpan<byte>(evBits, 8), EvdevCapabilityClassifier.EvFf) &&
            ioctl(fd, EVIOCGBIT_FF_16, ffBits) >= 0)
        {
            supportsRumble = EvdevCapabilityClassifier.HasBit(new ReadOnlySpan<byte>(ffBits, 16), EvdevCapabilityClassifier.FfRumble);
        }

        string hardwareId = $"{id.Vendor:x4}:{id.Product:x4}";
        string displayName = GamepadValidation.NormalizeDeviceName(name, hardwareId) ?? $"Linux Gamepad ({hardwareId})";
        var transport = EvdevCapabilityClassifier.ClassifyTransport(id.BusType);
        string? usbBusId = transport == PhysicalGamepadTransport.Usb ? ExtractUsbBusId(canonicalSysfsPath) : null;

        // If EVIOCGUNIQ is blank on a USB gamepad, fall back to the parent USB device's sysfs serial attribute.
        if (uniq is null && usbBusId is not null)
        {
            uniq = TryReadUsbSysfsSerial(usbBusId);
        }

        string? kernelDriver = TryResolveKernelDriver(canonicalSysfsPath);
        var buttonConvention = EvdevCapabilityClassifier.ResolveButtonConvention(kernelDriver);

        return new PhysicalGamepadDescriptor(
            DevicePath: devPath,
            DeviceKey: eventKey,
            HardwareId: hardwareId,
            Name: displayName,
            SerialNumber: uniq,
            Transport: transport,
            SupportsRumble: supportsRumble,
            UsbBusId: usbBusId,
            AxisCalibrations: calibrations,
            ButtonConvention: buttonConvention);
    }

    internal static string? TryResolveKernelDriver(string canonicalSysfsPath)
    {
        if (string.IsNullOrWhiteSpace(canonicalSysfsPath))
        {
            return null;
        }

        try
        {
            string? dir = canonicalSysfsPath;
            for (int depth = 0; depth < 4 && !string.IsNullOrEmpty(dir); depth++)
            {
                string driverLink = Path.Combine(dir, "driver");
                var info = new DirectoryInfo(driverLink);
                if (info.LinkTarget is not null)
                {
                    var resolved = info.ResolveLinkTarget(returnFinalTarget: true);
                    if (resolved is not null && !string.IsNullOrWhiteSpace(resolved.Name))
                    {
                        return resolved.Name;
                    }
                }

                dir = Path.GetDirectoryName(dir);
                if (string.IsNullOrEmpty(dir) ||
                    string.Equals(dir, "/sys/devices", StringComparison.Ordinal) ||
                    string.Equals(dir, "/sys", StringComparison.Ordinal))
                {
                    break;
                }
            }
        }
        catch
        {
            // Fall back to default gamepad.rst convention if sysfs disappears mid-inspection.
        }

        return null;
    }

    private string? ResolveSysfsDevicePath(string eventKey)
    {
        string linkPath = Path.Combine(_sysClassInputRoot, eventKey, "device");
        try
        {
            var resolved = new DirectoryInfo(linkPath).ResolveLinkTarget(returnFinalTarget: true);
            if (resolved is not null)
            {
                return resolved.FullName;
            }
            return Directory.Exists(linkPath) ? Path.GetFullPath(linkPath) : null;
        }
        catch
        {
            return null;
        }
    }

    internal static string? ExtractUsbBusId(string canonicalSysfsPath)
    {
        string? lastMatch = null;
        foreach (string segment in canonicalSysfsPath.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (UsbBusIdSegmentRegex().IsMatch(segment) && DeviceLifecycleEngine.ValidateBusId(segment).IsSuccess)
            {
                lastMatch = segment;
            }
        }

        return lastMatch;
    }

    private static string? TryReadUsbSysfsSerial(string busId)
    {
        string path = Path.Combine("/sys/bus/usb/devices", busId, "serial");
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            string raw = File.ReadAllText(path).Trim();
            return string.IsNullOrWhiteSpace(raw) ? null : raw;
        }
        catch
        {
            return null;
        }
    }

    private static unsafe string ReadIoctlString(EvdevFdHandle fd, nuint request)
    {
        byte* buf = stackalloc byte[256];
        new Span<byte>(buf, 256).Clear();
        int len = ioctl(fd, request, buf);
        if (len <= 0)
        {
            return string.Empty;
        }

        int bounded = Math.Min(len, 256);
        var span = new ReadOnlySpan<byte>(buf, bounded);
        int nul = span.IndexOf((byte)0);
        if (nul >= 0)
        {
            span = span[..nul];
        }

        return Encoding.UTF8.GetString(span).Trim();
    }
}
