using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace EtherBus.Core;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum NodeRole
{
    Client = 0,
    Host = 1,
    Both = 2
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum KernelDeviceStatus
{
    Available = 0,
    Attaching = 1,
    Active = 2,
    Reclaiming = 3,
    Error = 4
}

/// <summary>
/// Immutable kernel-derived caller identity extracted from local IPC transport
/// (SO_PEERCRED on Linux; elevated Administrator token on Windows).
/// </summary>
public sealed record IpcPeerIdentity(bool IsAdmin, uint? Uid, uint? Gid)
{
    public static readonly IReadOnlySet<string> AdminOnlyCommands = new HashSet<string>(StringComparer.Ordinal)
    {
        "CreateHubPairingCode",
        "RevokeHubPeer",
        "ForceDetachHubDevice"
    };

    public static bool RequiresAdmin(string command) =>
        !string.IsNullOrEmpty(command) && AdminOnlyCommands.Contains(command);

    public Result<bool> AuthorizeCommand(string command)
    {
        if (RequiresAdmin(command) && !IsAdmin)
        {
            return Result<bool>.Fail("IPC_ADMIN_REQUIRED", $"Command '{command}' requires root/administrator privileges.");
        }

        return Result<bool>.Ok(true);
    }
}

/// <summary>
/// Pure representation of a physical USB device enumerated from Linux sysfs.
/// </summary>
public sealed record PhysicalUsbDevice(
    string BusId,
    string CanonicalSysfsPath,
    string ControllerPath,
    string PortChain,
    string VendorId,
    string ProductId,
    string? SerialNumber,
    byte DeviceClass,
    IReadOnlyList<byte> InterfaceClasses,
    string Description = "")
{
    public const byte UsbClassMassStorage = 0x08;
    public const byte UsbClassHub = 0x09;

    public string HardwareId => $"{VendorId.ToLowerInvariant()}:{ProductId.ToLowerInvariant()}";

    public bool IsImportedVirtualDevice =>
        !string.IsNullOrEmpty(CanonicalSysfsPath) &&
        CanonicalSysfsPath.Contains("/vhci_hcd.", StringComparison.Ordinal);

    public bool IsRootHub => HubSysfsTopology.IsRootHubBusId(BusId);

    public bool IsExcludedByInvariant =>
        IsImportedVirtualDevice || DeviceClass == UsbClassHub || IsRootHub;

    public bool HasMassStorageClass =>
        DeviceClass == UsbClassMassStorage ||
        (InterfaceClasses is not null && InterfaceClasses.Contains(UsbClassMassStorage));
}

/// <summary>
/// Pure Linux sysfs path parser extracting stable controller ancestry and downstream port chain.
/// </summary>
public static partial class HubSysfsTopology
{
    [GeneratedRegex(@"^usb[0-9]+$", RegexOptions.Compiled)]
    private static partial Regex RootHubRegex();

    [GeneratedRegex(@"^[0-9]{1,3}-([0-9]{1,3}(?:\.[0-9]{1,3})*)$", RegexOptions.Compiled)]
    private static partial Regex BusAndPortChainRegex();

    public static bool IsRootHubBusId(string? busId) =>
        !string.IsNullOrWhiteSpace(busId) && RootHubRegex().IsMatch(busId.Trim());

    /// <summary>
    /// Extracts the stable USB host controller sysfs ancestor and downstream port chain
    /// from a canonical `/sys/devices/.../usbN/N-1.3` path.
    /// </summary>
    public static Result<(string ControllerPath, string PortChain)> ExtractControllerAndPortChain(
        string? canonicalSysfsPath,
        string? busId)
    {
        if (string.IsNullOrWhiteSpace(canonicalSysfsPath) || !canonicalSysfsPath.StartsWith("/sys/devices/", StringComparison.Ordinal))
        {
            return Result<(string, string)>.Fail("INVALID_SYSFS_PATH", "Canonical sysfs path must start with '/sys/devices/'.");
        }

        if (canonicalSysfsPath.Contains("/vhci_hcd.", StringComparison.Ordinal))
        {
            return Result<(string, string)>.Fail("VHCI_EXCLUDED", "Virtual VHCI imported devices cannot be hosted.");
        }

        string trimmedBusId = busId?.Trim() ?? string.Empty;
        var busMatch = BusAndPortChainRegex().Match(trimmedBusId);
        if (!busMatch.Success)
        {
            return Result<(string, string)>.Fail("INVALID_BUS_ID", $"Invalid physical USB bus ID '{busId}'.");
        }

        string portChain = busMatch.Groups[1].Value;
        string relative = canonicalSysfsPath["/sys/devices/".Length..].TrimEnd('/');
        string[] segments = relative.Split('/', StringSplitOptions.RemoveEmptyEntries);

        int usbRootIndex = -1;
        for (int i = 0; i < segments.Length; i++)
        {
            if (RootHubRegex().IsMatch(segments[i]))
            {
                usbRootIndex = i;
                break;
            }
        }

        if (usbRootIndex <= 0)
        {
            return Result<(string, string)>.Fail("INVALID_CONTROLLER_PATH", $"Could not determine USB controller ancestor from '{canonicalSysfsPath}'.");
        }

        string controllerPath = string.Join('/', segments.Take(usbRootIndex));
        return Result<(string, string)>.Ok((controllerPath, portChain));
    }
}

/// <summary>
/// Pure USB 2.0/3.0 binary descriptor parser (USB ch9) for Linux `/sys/bus/usb/devices/&lt;busid&gt;/descriptors`.
/// Reads interface classes directly from raw cached descriptors, which remain available in kernel memory
/// even while `usbip-host` is bound and sysfs interface subdirectories are absent.
/// </summary>
public static class UsbDescriptorParser
{
    private const byte DescriptorTypeDevice = 0x01;
    private const byte DescriptorTypeConfiguration = 0x02;
    private const byte DescriptorTypeInterface = 0x04;
    private const int DeviceDescriptorLength = 18;
    private const int MinConfigDescriptorLength = 9;
    private const int MinInterfaceDescriptorLength = 9;

    public static Result<IReadOnlyList<byte>> ParseInterfaceClasses(ReadOnlySpan<byte> rawDescriptors)
    {
        if (rawDescriptors.Length < DeviceDescriptorLength)
        {
            return Result<IReadOnlyList<byte>>.Fail("USB_DESCRIPTOR_TRUNCATED", "Raw USB descriptor buffer is shorter than the 18-byte device descriptor.");
        }

        if (rawDescriptors[0] < DeviceDescriptorLength || rawDescriptors[1] != DescriptorTypeDevice)
        {
            return Result<IReadOnlyList<byte>>.Fail("USB_DESCRIPTOR_MALFORMED", "Raw USB descriptor buffer does not start with a valid device descriptor.");
        }

        byte expectedConfigs = rawDescriptors[17];
        var classes = new List<byte>();
        int offset = 0;
        int seenConfigs = 0;
        while (offset < rawDescriptors.Length)
        {
            byte length = rawDescriptors[offset];
            if (length < 2 || offset + length > rawDescriptors.Length)
            {
                return Result<IReadOnlyList<byte>>.Fail("USB_DESCRIPTOR_MALFORMED", $"Invalid USB descriptor length {length} at offset {offset}.");
            }

            byte descriptorType = rawDescriptors[offset + 1];
            if (descriptorType == DescriptorTypeConfiguration)
            {
                if (length < MinConfigDescriptorLength)
                {
                    return Result<IReadOnlyList<byte>>.Fail("USB_DESCRIPTOR_MALFORMED", $"Invalid USB configuration descriptor length {length} at offset {offset}.");
                }

                ushort totalLength = (ushort)(rawDescriptors[offset + 2] | (rawDescriptors[offset + 3] << 8));
                if (totalLength < length || offset + totalLength > rawDescriptors.Length)
                {
                    return Result<IReadOnlyList<byte>>.Fail("USB_DESCRIPTOR_TRUNCATED",
                        $"USB configuration descriptor at offset {offset} declares wTotalLength={totalLength}, exceeding available buffer ({rawDescriptors.Length - offset} bytes).");
                }

                seenConfigs++;
            }
            else if (descriptorType == DescriptorTypeInterface && length >= MinInterfaceDescriptorLength)
            {
                classes.Add(rawDescriptors[offset + 5]);
            }

            offset += length;
        }

        if (seenConfigs < expectedConfigs)
        {
            return Result<IReadOnlyList<byte>>.Fail("USB_DESCRIPTOR_TRUNCATED",
                $"USB device descriptor declares {expectedConfigs} configuration(s), but only {seenConfigs} were present in sysfs descriptors.");
        }

        return Result<IReadOnlyList<byte>>.Ok(classes);
    }

    /// <summary>
    /// Extracts the first non-zero `bConfigurationValue` from raw USB ch9 sysfs descriptors
    /// (offset 5 of the first Configuration descriptor, type 0x02), or null if absent/malformed.
    /// </summary>
    public static byte? TryExtractFirstConfigurationValue(ReadOnlySpan<byte> rawDescriptors)
    {
        if (rawDescriptors.Length < DeviceDescriptorLength ||
            rawDescriptors[0] < DeviceDescriptorLength ||
            rawDescriptors[1] != DescriptorTypeDevice)
        {
            return null;
        }

        int offset = 0;
        while (offset < rawDescriptors.Length)
        {
            byte length = rawDescriptors[offset];
            if (length < 2 || offset + length > rawDescriptors.Length)
            {
                return null;
            }

            if (rawDescriptors[offset + 1] == DescriptorTypeConfiguration)
            {
                if (length < MinConfigDescriptorLength)
                {
                    return null;
                }

                ushort totalLength = (ushort)(rawDescriptors[offset + 2] | (rawDescriptors[offset + 3] << 8));
                if (totalLength < length || offset + totalLength > rawDescriptors.Length)
                {
                    return null;
                }

                byte configValue = rawDescriptors[offset + 5];
                return configValue > 0 ? configValue : null;
            }

            offset += length;
        }

        return null;
    }
}
