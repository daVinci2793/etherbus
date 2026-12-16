using System.Globalization;
using System.Net.Sockets;
using EtherBus.Core;
using Microsoft.Extensions.Logging;

namespace EtherBus.Service.Hub;

/// <summary>
/// Mainline Linux `usbip-host` sysfs driver wrapper handling device bind/unbind with rollback,
/// explicit `match_busid` add/del lifecycle, `usbip_status` inspection, `usbip_sockfd` handoff,
/// and `-1` async kernel teardown.
/// </summary>
public sealed class LinuxUsbIpHostExporter(
    ILogger<LinuxUsbIpHostExporter> logger,
    string usbDevicesRoot = "/sys/bus/usb/devices",
    string usbipHostDriverRoot = "/sys/bus/usb/drivers/usbip-host",
    string genericUsbDriverRoot = "/sys/bus/usb/drivers/usb") : IUsbHostExporter
{
    private readonly ILogger<LinuxUsbIpHostExporter> _logger = logger;
    private readonly LinuxSysfsUsbEnumerator _enumerator = new(logger, usbDevicesRoot);
    private readonly string _usbDevicesRoot = usbDevicesRoot;
    private readonly string _usbipHostDriverRoot = usbipHostDriverRoot;
    private readonly string _genericUsbDriverRoot = genericUsbDriverRoot;

    public bool IsHostDriverAvailable(out string diagnosticMessage)
    {
        if (!OperatingSystem.IsLinux())
        {
            diagnosticMessage = "Linux usbip-host exporter is only supported on Linux.";
            return false;
        }

        if (!Directory.Exists(_usbipHostDriverRoot) || !File.Exists(Path.Combine(_usbipHostDriverRoot, "match_busid")))
        {
            diagnosticMessage = "Linux kernel module 'usbip-host' is not loaded (run 'modprobe usbip-host' or configure /etc/modules-load.d/).";
            return false;
        }

        diagnosticMessage = "usbip-host kernel driver ready.";
        return true;
    }

    public IReadOnlyList<PhysicalUsbDevice> EnumeratePhysicalDevices() => _enumerator.Enumerate();

    public Result<UsbIpDeviceWireDescriptor> ReadWireDescriptor(string busId) => _enumerator.ReadWireDescriptor(busId);

    public IReadOnlyList<string> ReadKernelMatchBusIds()
    {
        var path = Path.Combine(_usbipHostDriverRoot, "match_busid");
        if (!File.Exists(path))
            return Array.Empty<string>();

        try
        {
            var raw = File.ReadAllText(path);
            return raw.Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not read {Path}", path);
            return Array.Empty<string>();
        }
    }

    public Result<LinuxUsbIpKernelStatus> ReadKernelDeviceStatus(string busId)
    {
        var validated = DeviceLifecycleEngine.ValidateBusId(busId);
        if (!validated.IsSuccess)
            return Result<LinuxUsbIpKernelStatus>.Fail(validated.ErrorCode, validated.ErrorMessage);

        var statusPath = Path.Combine(_usbDevicesRoot, validated.Value!, "usbip_status");
        if (!File.Exists(statusPath))
            return Result<LinuxUsbIpKernelStatus>.Fail("NOT_BOUND", $"Device '{validated.Value}' is not currently bound to usbip-host.");

        try
        {
            var text = File.ReadAllText(statusPath).Trim();
            if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var code) ||
                !Enum.IsDefined(typeof(LinuxUsbIpKernelStatus), code))
            {
                return Result<LinuxUsbIpKernelStatus>.Fail("INVALID_KERNEL_STATUS", $"Unexpected usbip_status '{text}' for '{validated.Value}'.");
            }

            return Result<LinuxUsbIpKernelStatus>.Ok((LinuxUsbIpKernelStatus)code);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Result<LinuxUsbIpKernelStatus>.Fail("SYSFS_READ_ERROR", $"Failed to read usbip_status for '{validated.Value}': {ex.Message}");
        }
    }

    public Result<bool> BindDevice(string busId)
    {
        var validated = DeviceLifecycleEngine.ValidateBusId(busId);
        if (!validated.IsSuccess)
            return Result<bool>.Fail(validated.ErrorCode, validated.ErrorMessage);

        busId = validated.Value!;
        var statusPath = Path.Combine(_usbDevicesRoot, busId, "usbip_status");
        if (File.Exists(statusPath))
            return Result<bool>.Fail("EXTERNAL_DEVICE_BOUND", $"Device '{busId}' is already bound to usbip-host externally; refusing takeover.");

        var addedMatch = false;
        var unboundGeneric = false;
        try
        {
            // Mainline Linux stub_main.c stores raw bytes verbatim without stripping '\n'; write exact busId without newline.
            File.WriteAllText(Path.Combine(_usbipHostDriverRoot, "match_busid"), $"add {busId}");
            addedMatch = true;

            var currentDriverLink = Path.Combine(_usbDevicesRoot, busId, "driver");
            if (Directory.Exists(currentDriverLink))
            {
                var unbindPath = Path.Combine(currentDriverLink, "unbind");
                if (File.Exists(unbindPath))
                {
                    File.WriteAllText(unbindPath, busId);
                    unboundGeneric = true;
                }
            }

            File.WriteAllText(Path.Combine(_usbipHostDriverRoot, "bind"), busId);
            if (!File.Exists(statusPath))
                throw new IOException($"usbip_status attribute did not appear for '{busId}' after bind.");

            _logger.LogInformation("Bound physical USB device {BusId} to mainline usbip-host.", busId);
            return Result<bool>.Ok(true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogError(ex, "Failed to bind {BusId} to usbip-host; rolling back match_busid and restoring generic driver.", busId);
            if (addedMatch)
                TryWriteSysfs(Path.Combine(_usbipHostDriverRoot, "match_busid"), $"del {busId}");
            if (unboundGeneric)
                TryWriteSysfs(Path.Combine(_genericUsbDriverRoot, "bind"), busId);
            return Result<bool>.Fail("USBIP_BIND_FAILED", $"Failed to bind '{busId}' to usbip-host: {ex.Message}");
        }
    }

    public Result<bool> UnbindDevice(string busId)
    {
        var validated = DeviceLifecycleEngine.ValidateBusId(busId);
        if (!validated.IsSuccess)
            return Result<bool>.Fail(validated.ErrorCode, validated.ErrorMessage);

        busId = validated.Value!;
        try
        {
            // Canonical torvalds/linux tools/usb/usbip/src/usbip_unbind.c sequence:
            // unbind from usbip-host -> del <busId> from match_busid -> trigger usbip-host/rebind (reattaches generic usb & clears slot).
            var statusPath = Path.Combine(_usbDevicesRoot, busId, "usbip_status");
            if (File.Exists(statusPath))
                File.WriteAllText(Path.Combine(_usbipHostDriverRoot, "unbind"), busId);

            var removedMatch = RemoveMatchBusId(busId);
            if (!removedMatch.IsSuccess)
                return removedMatch;

            var rebindPath = Path.Combine(_usbipHostDriverRoot, "rebind");
            if (Directory.Exists(Path.Combine(_usbDevicesRoot, busId)))
            {
                if (File.Exists(rebindPath))
                    TryWriteSysfs(rebindPath, busId);
                else
                    TryWriteSysfs(Path.Combine(_genericUsbDriverRoot, "bind"), busId);
            }

            _logger.LogInformation("Unbound physical USB device {BusId} from usbip-host and cleared match_busid.", busId);
            return Result<bool>.Ok(true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Result<bool>.Fail("USBIP_UNBIND_FAILED", $"Failed to unbind '{busId}': {ex.Message}");
        }
    }

    public Result<bool> RemoveMatchBusId(string busId)
    {
        var validated = DeviceLifecycleEngine.ValidateBusId(busId);
        if (!validated.IsSuccess)
            return Result<bool>.Fail(validated.ErrorCode, validated.ErrorMessage);

        var matchPath = Path.Combine(_usbipHostDriverRoot, "match_busid");
        if (!File.Exists(matchPath))
            return Result<bool>.Ok(true);

        try
        {
            File.WriteAllText(matchPath, $"del {validated.Value}");
            return Result<bool>.Ok(true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Result<bool>.Fail("MATCH_BUSID_REMOVE_FAILED", $"Failed to clear match_busid for '{validated.Value}': {ex.Message}");
        }
    }

    public Result<bool> HandoffSocketToKernel(string busId, Socket acceptedSocket)
    {
        var validated = DeviceLifecycleEngine.ValidateBusId(busId);
        if (!validated.IsSuccess)
            return Result<bool>.Fail(validated.ErrorCode, validated.ErrorMessage);

        var sockfdPath = Path.Combine(_usbDevicesRoot, validated.Value!, "usbip_sockfd");
        if (!File.Exists(sockfdPath))
            return Result<bool>.Fail("NOT_BOUND", $"usbip_sockfd is not present for '{validated.Value}'.");

        var handle = acceptedSocket.SafeHandle;
        bool addedRef = false;
        try
        {
            handle.DangerousAddRef(ref addedRef);
            int fd = checked((int)handle.DangerousGetHandle());
            File.WriteAllText(sockfdPath, $"{fd}\n");
            return Result<bool>.Ok(true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException or OverflowException)
        {
            return Result<bool>.Fail("USBIP_HANDOFF_FAILED", $"Kernel rejected usbip_sockfd handoff for '{validated.Value}': {ex.Message}");
        }
        finally
        {
            if (addedRef)
                handle.DangerousRelease();
        }
    }

    public Result<bool> RequestKernelDisconnect(string busId)
    {
        var validated = DeviceLifecycleEngine.ValidateBusId(busId);
        if (!validated.IsSuccess)
            return Result<bool>.Fail(validated.ErrorCode, validated.ErrorMessage);

        var sockfdPath = Path.Combine(_usbDevicesRoot, validated.Value!, "usbip_sockfd");
        if (!File.Exists(sockfdPath))
            return Result<bool>.Ok(true);

        try
        {
            File.WriteAllText(sockfdPath, "-1\n");
            return Result<bool>.Ok(true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Result<bool>.Fail("USBIP_DISCONNECT_FAILED", $"Failed to write -1 to usbip_sockfd for '{validated.Value}': {ex.Message}");
        }
    }

    private void TryWriteSysfs(string path, string content)
    {
        try
        {
            if (File.Exists(path))
                File.WriteAllText(path, content);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Best-effort sysfs write to {Path} failed.", path);
        }
    }
}
