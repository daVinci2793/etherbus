using EtherBus.Core;

namespace EtherBus.Service;

/// <summary>
/// Cross-platform USB/IP driver and binary health checker.
/// Checks a started USB/IP hub on Windows, and usbip + vhci_hcd kernel module on Linux.
/// </summary>
public sealed class DriverHealthChecker(TimeProvider? timeProvider = null, Func<DriverStatus>? probe = null)
{
    private readonly Lock _gate = new();
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private readonly Func<DriverStatus> _probe = probe ?? Probe;
    private DriverStatus? _cached;
    private long _checkedAt;
    private static readonly string[] UnixUsbIpPaths = ["/usr/sbin/usbip", "/usr/bin/usbip", "/sbin/usbip"];

    public DriverStatus Check()
    {
        lock (_gate)
        {
            if (_cached is not null && _time.GetElapsedTime(_checkedAt) < TimeSpan.FromSeconds(10))
            {
                return _cached;
            }

            try { _cached = _probe(); }
            catch (Exception ex)
            {
                _cached = new DriverStatus(false, OperatingSystem.IsWindows() ? "Windows" : "Linux",
                    null, $"Driver status unavailable: {ex.Message}");
            }
            _checkedAt = _time.GetTimestamp();
            return _cached;
        }
    }

    private static DriverStatus Probe()
    {
        if (OperatingSystem.IsWindowsVersionAtLeast(6))
        {
            string[] candidates =
            [
                Path.Combine(AppContext.BaseDirectory, "usbip.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "EtherBus", "usbip.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "usbip-win2", "usbip.exe")
            ];
            string? exe = candidates.FirstOrDefault(File.Exists);
            if (exe is null)
            {
                return new DriverStatus(
                    IsReady: false,
                    Platform: "Windows",
                    BinaryPath: null,
                    Summary: "usbip-win2 driver binary not found in trusted paths.");
            }

            bool ready = WindowsInstallation.HubExists(requireStarted: true);
            string summary = !ready
                ? "USB/IP tools are present, but no healthy started root hub was found. Install or repair the MSI, then check Device Manager."
                : WindowsInstallation.GetFilterDriverState() switch
                {
                    WindowsInstallation.FilterDriverState.Running =>
                        "USB/IP root hub and upper filter driver (usbip2_filter) are active.",
                    WindowsInstallation.FilterDriverState.RebootPending =>
                        "USB/IP root hub is started; reboot Windows to activate usbip2_filter for full SET_CONFIGURATION/multi-config USB support.",
                    _ =>
                        "USB/IP root hub is started, but usbip2_filter is not installed; repair the MSI and reboot for full SET_CONFIGURATION/multi-config USB support."
                };
            return new DriverStatus(
                IsReady: ready,
                Platform: "Windows",
                BinaryPath: exe,
                Summary: summary);
        }

        string? unixExe = UnixUsbIpPaths.FirstOrDefault(File.Exists);
        bool vhciLoaded = Directory.Exists("/sys/module/vhci_hcd");
        if (unixExe is null)
        {
            return new DriverStatus(false, "Linux", null, "usbip userspace tools not installed (apt install usbip).");
        }

        return new DriverStatus(
            IsReady: vhciLoaded,
            Platform: "Linux",
            BinaryPath: unixExe,
            Summary: vhciLoaded
                ? "Linux usbip + vhci_hcd kernel module active."
                : "usbip found, but vhci_hcd kernel module is not loaded (modprobe vhci-hcd).");
    }

}
