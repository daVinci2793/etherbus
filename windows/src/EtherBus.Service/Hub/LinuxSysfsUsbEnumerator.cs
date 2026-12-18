using System.Globalization;
using EtherBus.Core;
using EtherBus.Service.Observability;

namespace EtherBus.Service.Hub;

/// <summary>
/// Reads `/sys/bus/usb/devices` on Linux, resolving canonical symlinks (`realpath`) to enforce
/// unconditional `/vhci_hcd.` anti-recursion exclusion and extract reboot-stable `ControllerPath` + `PortChain`.
/// </summary>
public sealed class LinuxSysfsUsbEnumerator(
    ILogger? logger = null,
    string sysfsUsbDevicesRoot = "/sys/bus/usb/devices",
    Func<string, string?>? resolveCanonicalPath = null)
{
    private readonly string _sysfsUsbDevicesRoot = sysfsUsbDevicesRoot;
    private readonly ILogger? _logger = logger;
    private readonly Func<string, string?> _resolveCanonicalPath = resolveCanonicalPath ?? ResolveCanonicalPath;

    public IReadOnlyList<PhysicalUsbDevice> Enumerate()
    {
        if (!Directory.Exists(_sysfsUsbDevicesRoot))
        {
            return [];
        }

        var devices = new List<PhysicalUsbDevice>();
        foreach (string entry in Directory.EnumerateFileSystemEntries(_sysfsUsbDevicesRoot))
        {
            string busId = Path.GetFileName(entry);
            if (string.IsNullOrEmpty(busId) || busId.Contains(':'))
            {
                continue;
            }

            var dev = ReadDeviceEntry(entry, busId);
            if (dev is not null)
            {
                devices.Add(dev);
            }
        }

        return devices;
    }

    public PhysicalUsbDevice? EnumerateSingle(string busId)
    {
        if (string.IsNullOrWhiteSpace(busId) || busId.Contains(':') || busId.Contains('/') || busId.Contains('\\'))
        {
            return null;
        }

        string entry = Path.Combine(_sysfsUsbDevicesRoot, busId);
        return Directory.Exists(entry) ? ReadDeviceEntry(entry, busId) : null;
    }

    private PhysicalUsbDevice? ReadDeviceEntry(string entry, string busId)
    {
        // Resolve symlink FIRST without opening any sysfs attribute files: Linux serial_show() /
        // manufacturer_show() / product_show() acquire usb_lock_device(), which deadlocks if a
        // same-host vhci_hcd loopback device is mid-enumeration waiting for usbip_sockfd handoff.
        string? canonicalPath = _resolveCanonicalPath(entry);
        if (canonicalPath is null)
        {
            if (_logger is not null)
            {
                EtherBusLog.SysfsPathUnresolved(_logger, busId);
            }

            return null;
        }

        if (canonicalPath.Contains("/vhci_hcd.", StringComparison.Ordinal))
        {
            bool isRootHub = HubSysfsTopology.IsRootHubBusId(busId);
            return new PhysicalUsbDevice(
                BusId: busId,
                CanonicalSysfsPath: canonicalPath,
                ControllerPath: string.Empty,
                PortChain: string.Empty,
                VendorId: isRootHub ? "1d6b" : "0000",
                ProductId: isRootHub ? "0002" : "0000",
                SerialNumber: null,
                DeviceClass: isRootHub ? PhysicalUsbDevice.UsbClassHub : (byte)0x00,
                InterfaceClasses: [],
                Description: isRootHub ? "vhci_hcd USB/IP Virtual Host Controller" : "vhci_hcd Imported Virtual USB Device");
        }

        string? vidHex = ReadTrimmed(Path.Combine(entry, "idVendor"));
        string? pidHex = ReadTrimmed(Path.Combine(entry, "idProduct"));
        if (string.IsNullOrEmpty(vidHex) || string.IsNullOrEmpty(pidHex))
        {
            return null;
        }

        string? devClassRaw = ReadTrimmed(Path.Combine(entry, "bDeviceClass"));
        if (string.IsNullOrEmpty(devClassRaw) ||
            !byte.TryParse(devClassRaw, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte devClass))
        {
            if (_logger is not null)
            {
                EtherBusLog.SysfsInvalidDeviceClass(_logger, busId);
            }

            return null;
        }

        string? serial = ReadTrimmed(Path.Combine(entry, "serial"));
        string? manufacturer = ReadTrimmed(Path.Combine(entry, "manufacturer"));
        string? product = ReadTrimmed(Path.Combine(entry, "product"));
        string description = string.Join(" ", new[] { manufacturer, product }.Where(s => !string.IsNullOrWhiteSpace(s)));
        if (string.IsNullOrWhiteSpace(description))
        {
            description = $"USB Device {vidHex.ToLowerInvariant()}:{pidHex.ToLowerInvariant()}";
        }

        var interfaceClassesRes = ReadInterfaceClasses(entry, busId);
        if (!interfaceClassesRes.IsSuccess)
        {
            if (_logger is not null)
            {
                EtherBusLog.SysfsInterfaceClassError(_logger, busId, interfaceClassesRes.ErrorMessage);
            }

            return null;
        }
        var interfaceClasses = interfaceClassesRes.Value!;
        if (devClass == 0x00 && interfaceClasses.Count == 0)
        {
            if (_logger is not null)
            {
                EtherBusLog.SysfsMissingInterfaceClasses(_logger, busId);
            }

            return null;
        }

        string controllerPath = string.Empty;
        string portChain = string.Empty;
        if (!HubSysfsTopology.IsRootHubBusId(busId))
        {
            var topology = HubSysfsTopology.ExtractControllerAndPortChain(canonicalPath, busId);
            if (topology.IsSuccess)
            {
                controllerPath = topology.Value.ControllerPath;
                portChain = topology.Value.PortChain;
            }
            else if (_logger is not null)
            {
                EtherBusLog.SysfsTopologySkipped(_logger, busId, canonicalPath, topology.ErrorMessage);
            }
        }

        return new PhysicalUsbDevice(
            BusId: busId,
            CanonicalSysfsPath: canonicalPath,
            ControllerPath: controllerPath,
            PortChain: portChain,
            VendorId: vidHex.ToLowerInvariant(),
            ProductId: pidHex.ToLowerInvariant(),
            SerialNumber: string.IsNullOrWhiteSpace(serial) ? null : serial,
            DeviceClass: devClass,
            InterfaceClasses: interfaceClasses,
            Description: description);
    }

    public Result<UsbIpDeviceWireDescriptor> ReadWireDescriptor(string busId)
    {
        var validated = DeviceLifecycleEngine.ValidateBusId(busId);
        if (!validated.IsSuccess)
        {
            return Result<UsbIpDeviceWireDescriptor>.Fail(validated.ErrorCode, validated.ErrorMessage);
        }

        string devDir = Path.Combine(_sysfsUsbDevicesRoot, validated.Value!);
        if (!Directory.Exists(devDir))
        {
            return Result<UsbIpDeviceWireDescriptor>.Fail("DEVICE_NOT_FOUND", $"USB device '{validated.Value}' is no longer present in sysfs.");
        }

        try
        {
            string? canonical = _resolveCanonicalPath(devDir);
            if (canonical is null)
            {
                return Result<UsbIpDeviceWireDescriptor>.Fail("SYSFS_CANONICAL_ERROR", $"Could not resolve canonical sysfs path for '{validated.Value}'.");
            }

            uint busNum = ParseUInt(ReadTrimmed(Path.Combine(devDir, "busnum")));
            uint devNum = ParseUInt(ReadTrimmed(Path.Combine(devDir, "devnum")));
            uint speed = ParseUsbIpSpeed(ReadTrimmed(Path.Combine(devDir, "speed")));
            ushort vid = ParseHexUShort(ReadTrimmed(Path.Combine(devDir, "idVendor")));
            ushort pid = ParseHexUShort(ReadTrimmed(Path.Combine(devDir, "idProduct")));
            ushort bcd = ParseHexUShort(ReadTrimmed(Path.Combine(devDir, "bcdDevice")));
            byte devClass = ParseHexByte(ReadTrimmed(Path.Combine(devDir, "bDeviceClass")));
            byte devSubClass = ParseHexByte(ReadTrimmed(Path.Combine(devDir, "bDeviceSubClass")));
            byte devProto = ParseHexByte(ReadTrimmed(Path.Combine(devDir, "bDeviceProtocol")));
            byte cfgVal = ParseByte(ReadTrimmed(Path.Combine(devDir, "bConfigurationValue")));
            byte numCfgs = ParseByte(ReadTrimmed(Path.Combine(devDir, "bNumConfigurations")));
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
            string descriptorsPath = Path.Combine(devDir, "descriptors");
            if (File.Exists(descriptorsPath))
            {
                const int maxSysfsDescriptorBytes = 65553;
                byte[] raw = ReadVirtualFileBytes(descriptorsPath, maxBytes: maxSysfsDescriptorBytes + 1);
                if (raw.Length > maxSysfsDescriptorBytes)
                {
                    return Result<IReadOnlyList<byte>>.Fail("USB_DESCRIPTOR_TRUNCATED",
                        $"Sysfs descriptors for '{busId}' exceeded {maxSysfsDescriptorBytes} bytes; refusing partial classification.");
                }
                return UsbDescriptorParser.ParseInterfaceClasses(raw);
            }

            var list = new List<byte>();
            string prefix = busId + ":";
            foreach (string sub in Directory.EnumerateDirectories(devDir))
            {
                string name = Path.GetFileName(sub);
                if (!name.StartsWith(prefix, StringComparison.Ordinal))
                {
                    continue;
                }

                string clsPath = Path.Combine(sub, "bInterfaceClass");
                if (!File.Exists(clsPath))
                {
                    return Result<IReadOnlyList<byte>>.Fail("INTERFACE_CLASS_MISSING", $"Missing bInterfaceClass on '{name}'.");
                }

                string cls = File.ReadAllText(clsPath).Trim();
                if (!byte.TryParse(cls, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte parsed))
                {
                    return Result<IReadOnlyList<byte>>.Fail("INTERFACE_CLASS_INVALID", $"Unparseable bInterfaceClass '{cls}' on '{name}'.");
                }

                list.Add(parsed);
            }
            return Result<IReadOnlyList<byte>>.Ok(list);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Result<IReadOnlyList<byte>>.Fail("INTERFACE_CLASS_READ_ERROR", ex.Message);
        }
    }

    private static List<(byte Class, byte SubClass, byte Protocol)> ReadInterfaceTuples(
        string devDir, string busId, byte configValue)
    {
        string prefix = $"{busId}:{configValue}.";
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
            string resolved = target is not null ? Path.GetFullPath(target.FullName) : Path.GetFullPath(path);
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
    internal static byte[] ReadVirtualFileBytes(string filePath, int maxBytes)
    {
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var ms = new MemoryStream(256);
        byte[] buf = new byte[4096];
        int total = 0;
        while (total < maxBytes)
        {
            int toRead = Math.Min(buf.Length, maxBytes - total);
            int read = fs.Read(buf, 0, toRead);
            if (read <= 0)
            {
                break;
            }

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
        byte.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte v) ? v : (byte)0;

    private static ushort ParseHexUShort(string? s) =>
        ushort.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ushort v) ? v : (ushort)0;

    private static byte ParseByte(string? s) =>
        byte.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out byte v) ? v : (byte)0;

    private static uint ParseUInt(string? s) =>
        uint.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out uint v) ? v : 0u;
}
