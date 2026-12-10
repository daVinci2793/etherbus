using System.Security.Cryptography;
using EtherBus.Core;

namespace EtherBus.Service;

/// <summary>
/// Cross-platform USB/IP driver and binary health checker.
/// Checks usbip-win2 binary + SHA-256 on Windows, and usbip + vhci_hcd kernel module on Linux.
/// </summary>
public sealed class DriverHealthChecker
{
    public DriverStatus Check()
    {
        if (OperatingSystem.IsWindows())
        {
            var candidates = new[]
            {
                Path.Combine(AppContext.BaseDirectory, "usbip.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "EtherBus", "usbip.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "usbip-win2", "usbip.exe")
            };
            var exe = candidates.FirstOrDefault(File.Exists);
            if (exe is null)
            {
                return new DriverStatus(
                    IsReady: false,
                    Platform: "Windows",
                    BinaryPath: null,
                    Summary: "usbip-win2 driver binary not found in trusted paths.");
            }

            var sha256 = ComputeSha256(exe);
            return new DriverStatus(
                IsReady: true,
                Platform: "Windows",
                BinaryPath: exe,
                Summary: $"usbip-win2 ready (SHA-256: {sha256[..12]}...).");
        }

        var unixExe = new[] { "/usr/sbin/usbip", "/usr/bin/usbip", "/sbin/usbip" }.FirstOrDefault(File.Exists);
        var vhciLoaded = Directory.Exists("/sys/module/vhci_hcd");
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

    private static string ComputeSha256(string filePath)
    {
        using var stream = File.OpenRead(filePath);
        return Convert.ToHexString(SHA256.HashData(stream));
    }
}
