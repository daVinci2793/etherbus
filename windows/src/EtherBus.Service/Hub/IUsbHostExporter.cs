using System.Net.Sockets;
using EtherBus.Core;

namespace EtherBus.Service.Hub;

public sealed record UsbIpDeviceWireDescriptor(
    string SysfsPath,
    string BusId,
    uint BusNum,
    uint DevNum,
    uint Speed,
    ushort VendorId,
    ushort ProductId,
    ushort BcdDevice,
    byte DeviceClass,
    byte DeviceSubClass,
    byte DeviceProtocol,
    byte ConfigurationValue,
    byte NumConfigurations,
    byte NumInterfaces,
    IReadOnlyList<(byte Class, byte SubClass, byte Protocol)> Interfaces);

/// <summary>
/// Platform host-exporter seam for enumerating local physical USB devices, binding/unbinding
/// mainline kernel `usbip-host`, managing `match_busid` ownership, and handing off accepted sockets.
/// </summary>
public interface IUsbHostExporter
{
    bool IsHostDriverAvailable(out string diagnosticMessage);
    IReadOnlyList<PhysicalUsbDevice> EnumeratePhysicalDevices();
    PhysicalUsbDevice? EnumeratePhysicalDevice(string busId) =>
        EnumeratePhysicalDevices().FirstOrDefault(d => string.Equals(d.BusId, busId, StringComparison.Ordinal));
    IReadOnlyList<string> ReadKernelMatchBusIds();
    bool TryReadKernelMatchBusIds(out IReadOnlyList<string> busIds)
    {
        busIds = ReadKernelMatchBusIds();
        return true;
    }
    Result<LinuxUsbIpKernelStatus> ReadKernelDeviceStatus(string busId);
    Result<UsbIpDeviceWireDescriptor> ReadWireDescriptor(string busId);
    Result<bool> BindDevice(string busId);
    Result<bool> UnbindDevice(string busId);
    Result<bool> RemoveMatchBusId(string busId);
    Result<bool> HandoffSocketToKernel(string busId, Socket acceptedSocket);
    Result<bool> RequestKernelDisconnect(string busId);
    void EnsureDeviceConfigured(string busId) { }
}
