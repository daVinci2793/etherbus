using System.Globalization;
using EtherBus.Core;
using Microsoft.Extensions.Logging;

namespace EtherBus.Service.Hub;

/// <summary>
/// Reads `/sys/bus/usb/devices` on Linux, resolving canonical symlinks (`realpath`) to enforce
/// unconditional `/vhci_hcd.` anti-recursion exclusion and extract reboot-stable `ControllerPath` + `PortChain`.
/// </summary>
public sealed class LinuxSysfsUsbEnumerator(ILogger? logger = null, string sysfsUsbDevicesRoot = "/sys/bus/usb/devices")
{
    private readonly string _sysfsUsbDevicesRoot = sysfsUsbDevicesRoot;
    private readonly ILogger? _logger = logger;

    public IReadOnlyList<PhysicalUsbDevice> Enumerate()
    {
        if (!Directory.Exists(_sysfsUsbDevicesRoot))
            return Array.Empty<PhysicalUsbDevice>();

        var devices = new List<PhysicalUsbDevice>();
        foreach (var entry in Directory.EnumerateFileSystemEntries(_sysfsUsbDevicesRoot))
        {
            var busId = Path.GetFileName(entry);
            if (string.IsNullOrEmpty(busId) || busId.Contains(':'))
                continue;

            var vidHex = ReadTrimmed(Path.Combine(entry, "idVendor"));
            var pidHex = ReadTrimmed(Path.Combine(entry, "idProduct"));
            if (string.IsNullOrEmpty(vidHex) || string.IsNullOrEmpty(pidHex))
                continue;

            var canonicalPath = ResolveCanonicalPath(entry);
            if (canonicalPath is null)
            {
                _logger?.LogWarning("Skipping USB device {BusId}: could not resolve canonical sysfs path (fail-closed).", busId);
                continue;
            }

            var devClassRaw = ReadTrimmed(Path.Combine(entry, "bDeviceClass"));
            if (string.IsNullOrEmpty(devClassRaw) ||
                !byte.TryParse(devClassRaw, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var devClass))
            {
                _logger?.LogWarning("Skipping USB device {BusId}: missing or invalid bDeviceClass (fail-closed).", busId);
                continue;
            }

            var serial = ReadTrimmed(Path.Combine(entry, "serial"));
            var manufacturer = ReadTrimmed(Path.Combine(entry, "manufacturer"));
            var product = ReadTrimmed(Path.Combine(entry, "product"));
            var description = string.Join(" ", new[] { manufacturer, product }.Where(s => !string.IsNullOrWhiteSpace(s)));
            if (string.IsNullOrWhiteSpace(description))
                description = $"USB Device {vidHex.ToLowerInvariant()}:{pidHex.ToLowerInvariant()}";

            var interfaceClassesRes = ReadInterfaceClasses(entry, busId);
            if (!interfaceClassesRes.IsSuccess)
            {
                _logger?.LogWarning("Skipping USB device {BusId}: {Reason} (fail-closed).", busId, interfaceClassesRes.ErrorMessage);
                continue;
            }
            var interfaceClasses = interfaceClassesRes.Value!;
            if (devClass == 0x00 && interfaceClasses.Count == 0)
            {
                _logger?.LogWarning("Skipping USB device {BusId}: interface-defined device (class 0x00) has no readable interface classes (fail-closed).", busId);
                continue;
            }

            string controllerPath = string.Empty;
            string portChain = string.Empty;
            if (!canonicalPath.Contains("/vhci_hcd.", StringComparison.Ordinal) &&
                !HubSysfsTopology.IsRootHubBusId(busId))
            {
                var topology = HubSysfsTopology.ExtractControllerAndPortChain(canonicalPath, busId);
                if (topology.IsSuccess)
                {
                    controllerPath = topology.Value.ControllerPath;
                    portChain = topology.Value.PortChain;
                }
                else
                {
                    _logger?.LogDebug("Skipping topology extraction for {BusId} ({Path}): {Reason}",
                        busId, canonicalPath, topology.ErrorMessage);
                }
            }

            devices.Add(new PhysicalUsbDevice(
                BusId: busId,
                CanonicalSysfsPath: canonicalPath,
                ControllerPath: controllerPath,
                PortChain: portChain,
                VendorId: vidHex.ToLowerInvariant(),
                ProductId: pidHex.ToLowerInvariant(),
                SerialNumber: string.IsNullOrWhiteSpace(serial) ? null : serial,
                DeviceClass: devClass,
                InterfaceClasses: interfaceClasses,
                Description: description));
        }

        return devices;
    }

    public Result<UsbIpDeviceWireDescriptor> ReadWireDescriptor(string busId)
    {
        var validated = DeviceLifecycleEngine.ValidateBusId(busId);
        if (!validated.IsSuccess)
            return Result<UsbIpDeviceWireDescriptor>.Fail(validated.ErrorCode, validated.ErrorMessage);

        var devDir = Path.Combine(_sysfsUsbDevicesRoot, validated.Value!);
        if (!Directory.Exists(devDir))
            return Result<UsbIpDeviceWireDescriptor>.Fail("DEVICE_NOT_FOUND", $"USB device '{validated.Value}' is no longer present in sysfs.");

        try
        {
            var canonical = ResolveCanonicalPath(devDir);
            if (canonical is null)
                return Result<UsbIpDeviceWireDescriptor>.Fail("SYSFS_CANONICAL_ERROR", $"Could not resolve canonical sysfs path for '{validated.Value}'.");
            var busNum = ParseUInt(ReadTrimmed(Path.Combine(devDir, "busnum")));
            var devNum = ParseUInt(ReadTrimmed(Path.Combine(devDir, "devnum")));
            var speed = ParseUsbIpSpeed(ReadTrimmed(Path.Combine(devDir, "speed")));
            var vid = ParseHexUShort(ReadTrimmed(Path.Combine(devDir, "idVendor")));
            var pid = ParseHexUShort(ReadTrimmed(Path.Combine(devDir, "idProduct")));
            var bcd = ParseHexUShort(ReadTrimmed(Path.Combine(devDir, "bcdDevice")));
            var devClass = ParseHexByte(ReadTrimmed(Path.Combine(devDir, "bDeviceClass")));
            var devSubClass = ParseHexByte(ReadTrimmed(Path.Combine(devDir, "bDeviceSubClass")));
            var devProto = ParseHexByte(ReadTrimmed(Path.Combine(devDir, "bDeviceProtocol")));
            var cfgVal = ParseByte(ReadTrimmed(Path.Combine(devDir, "bConfigurationValue")));
            var numCfgs = ParseByte(ReadTrimmed(Path.Combine(devDir, "bNumConfigurations")));
            var interfaces = ReadInterfaceTuples(devDir, validated.Value!, cfgVal);

            return Result<UsbIpDeviceWireDescriptor>.Ok(new UsbIpDeviceWireDescriptor(
                SysfsPath: canonical,
                BusId: validated.Value!,
                BusNum: busNum,
                DevNum: devNum,
                Speed: speed,
                VendorId: vid,
                ProductId: pid,
                BcdDevice: bcd,
                DeviceClass: devClass,
                DeviceSubClass: devSubClass,
                DeviceProtocol: devProto,
                ConfigurationValue: cfgVal,
                NumConfigurations: numCfgs,
                NumInterfaces: (byte)Math.Min(interfaces.Count, byte.MaxValue),
                Interfaces: interfaces));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Result<UsbIpDeviceWireDescriptor>.Fail("SYSFS_READ_ERROR", $"Failed reading sysfs descriptor for '{validated.Value}': {ex.Message}");
        }
    }

    internal static uint ParseUsbIpSpeed(string? speedStr) => speedStr?.Trim() switch
    {
        "1.5" => 1,
        "12" => 2,
        "480" => 3,
        "5000" => 5,
        "10000" => 6,
        "20000" => 6,
        _ => 0
    };

    private static Result<IReadOnlyList<byte>> ReadInterfaceClasses(string devDir, string busId)
    {
        try
        {
            // Prefer raw cached USB descriptors (`/sys/bus/usb/devices/<busid>/descriptors`) because they
            // remain present even when usbip-host is bound and sysfs interface subdirs are detached.
            var descriptorsPath = Path.Combine(devDir, "descriptors");
            if (File.Exists(descriptorsPath))
            {
                const int maxSysfsDescriptorBytes = 65553;
                var raw = ReadVirtualFileBytes(descriptorsPath, maxBytes: maxSysfsDescriptorBytes + 1);
                if (raw.Length > maxSysfsDescriptorBytes)
                {
                    return Result<IReadOnlyList<byte>>.Fail("USB_DESCRIPTOR_TRUNCATED",
                        $"Sysfs descriptors for '{busId}' exceeded {maxSysfsDescriptorBytes} bytes; refusing partial classification.");
                }
                return UsbDescriptorParser.ParseInterfaceClasses(raw);
            }

            var list = new List<byte>();
            var prefix = busId + ":";
            foreach (var sub in Directory.EnumerateDirectories(devDir))
            {
                var name = Path.GetFileName(sub);
                if (!name.StartsWith(prefix, StringComparison.Ordinal))
                    continue;
                var clsPath = Path.Combine(sub, "bInterfaceClass");
                if (!File.Exists(clsPath))
                    return Result<IReadOnlyList<byte>>.Fail("INTERFACE_CLASS_MISSING", $"Missing bInterfaceClass on '{name}'.");
                var cls = File.ReadAllText(clsPath).Trim();
                if (!byte.TryParse(cls, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var parsed))
                    return Result<IReadOnlyList<byte>>.Fail("INTERFACE_CLASS_INVALID", $"Unparseable bInterfaceClass '{cls}' on '{name}'.");
                list.Add(parsed);
            }
            return Result<IReadOnlyList<byte>>.Ok(list);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Result<IReadOnlyList<byte>>.Fail("INTERFACE_CLASS_READ_ERROR", ex.Message);
        }
    }

    private static IReadOnlyList<(byte Class, byte SubClass, byte Protocol)> ReadInterfaceTuples(
        string devDir, string busId, byte configValue)
    {
        var prefix = $"{busId}:{configValue}.";
        var matches = Directory.EnumerateDirectories(devDir)
            .Select(p => (Path: p, Name: Path.GetFileName(p)))
            .Where(x => x.Name.StartsWith(prefix, StringComparison.Ordinal))
            .OrderBy(x => x.Name, StringComparer.Ordinal);

        var list = new List<(byte, byte, byte)>();
        foreach (var (path, _) in matches)
        {
            list.Add((
                ParseHexByte(ReadTrimmed(Path.Combine(path, "bInterfaceClass"))),
                ParseHexByte(ReadTrimmed(Path.Combine(path, "bInterfaceSubClass"))),
                ParseHexByte(ReadTrimmed(Path.Combine(path, "bInterfaceProtocol")))));
        }
        return list;
    }

    private static string? ResolveCanonicalPath(string path)
    {
        try
        {
            var info = new DirectoryInfo(path);
            var target = info.ResolveLinkTarget(returnFinalTarget: true);
            var resolved = target is not null ? Path.GetFullPath(target.FullName) : Path.GetFullPath(path);
            return resolved.StartsWith("/sys/devices/", StringComparison.Ordinal) ? resolved : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Reads a Linux `/sys/` virtual binary attribute until EOF without trusting `st_size`
    /// (`sysfs` reports 65553 for `descriptors`, which causes `File.ReadAllBytes` to throw `EndOfStreamException`).
    /// </summary>
    private static byte[] ReadVirtualFileBytes(string filePath, int maxBytes)
    {
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var ms = new MemoryStream(256);
        var buf = new byte[4096];
        int total = 0;
        while (total < maxBytes)
        {
            int toRead = Math.Min(buf.Length, maxBytes - total);
            int read = fs.Read(buf, 0, toRead);
            if (read <= 0)
                break;
            ms.Write(buf, 0, read);
            total += read;
        }
        return ms.ToArray();
    }

    private static string? ReadTrimmed(string filePath)
    {
        try
        {
            return File.Exists(filePath) ? File.ReadAllText(filePath).Trim() : null;
        }
        catch
        {
            return null;
        }
    }

    private static byte ParseHexByte(string? s) =>
        byte.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var v) ? v : (byte)0;

    private static ushort ParseHexUShort(string? s) =>
        ushort.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var v) ? v : (ushort)0;

    private static byte ParseByte(string? s) =>
        byte.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : (byte)0;

    private static uint ParseUInt(string? s) =>
        uint.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : 0u;
}
