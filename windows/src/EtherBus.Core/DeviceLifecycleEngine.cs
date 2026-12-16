using System.Net;
using System.Text.RegularExpressions;

namespace EtherBus.Core;

/// <summary>
/// Pure functional decision engine for USB/IP input validation, fail-closed favorite resolution,
/// and deterministic VHCI port reconciliation across sleep/resume and streaming transitions.
/// </summary>
public static partial class DeviceLifecycleEngine
{
    [GeneratedRegex(@"^[0-9]{1,3}-[0-9]{1,3}(\.[0-9]{1,3})*$", RegexOptions.Compiled)]
    private static partial Regex BusIdRegex();

    [GeneratedRegex(@"^[a-zA-Z0-9][a-zA-Z0-9\.\-]{0,252}$", RegexOptions.Compiled)]
    private static partial Regex HostnameRegex();

    [GeneratedRegex(@"Port\s+(\d+):", RegexOptions.Compiled | RegexOptions.IgnoreCase)]
    private static partial Regex PortHeaderRegex();

    [GeneratedRegex(@"usbip://([^:/\s]+)(?::\d+)?/([0-9]+-[0-9]+(?:\.[0-9]+)*)", RegexOptions.Compiled | RegexOptions.IgnoreCase)]
    private static partial Regex UsbIpUriRegex();

    [GeneratedRegex(@"\(([0-9a-fA-F]{4}:[0-9a-fA-F]{4})\)", RegexOptions.Compiled)]
    private static partial Regex HardwareIdParenRegex();

    [GeneratedRegex(@"^[0-9a-fA-F]{4}:[0-9a-fA-F]{4}$", RegexOptions.Compiled)]
    private static partial Regex HardwareIdRegex();

    /// <summary>
    /// Pure parser for `usbip port` stdout on both Windows (usbip-win2) and Linux (vhci_hcd).
    /// </summary>
    public static IReadOnlyList<AttachedUsbDevice> ParseAttachedPorts(string? stdout, DateTimeOffset observedAtUtc)
    {
        if (string.IsNullOrWhiteSpace(stdout))
        {
            return [];
        }

        var result = new List<AttachedUsbDevice>();
        int? currentPort = null;
        string currentDesc = string.Empty;
        string currentHwId = string.Empty;

        foreach (string rawLine in stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            string line = rawLine.Trim();
            var portMatch = PortHeaderRegex().Match(line);
            if (portMatch.Success && int.TryParse(portMatch.Groups[1].Value, out int portNum))
            {
                currentPort = portNum;
                currentDesc = string.Empty;
                currentHwId = string.Empty;
                continue;
            }

            if (currentPort is null)
            {
                continue;
            }

            var uriMatch = UsbIpUriRegex().Match(line);
            if (uriMatch.Success)
            {
                string ip = uriMatch.Groups[1].Value;
                string busId = uriMatch.Groups[2].Value;
                result.Add(new AttachedUsbDevice(
                    Port: currentPort.Value,
                    ServerIp: ip,
                    BusId: busId,
                    Description: string.IsNullOrWhiteSpace(currentDesc) ? $"USB Device {busId}" : currentDesc,
                    HardwareId: currentHwId,
                    AttachedAtUtc: observedAtUtc));
                currentPort = null;
                continue;
            }

            var hwMatch = HardwareIdParenRegex().Match(line);
            if (hwMatch.Success && string.IsNullOrEmpty(currentHwId))
            {
                currentHwId = hwMatch.Groups[1].Value.ToLowerInvariant();
                currentDesc = line.Split('(')[0].Trim().TrimEnd(':').Trim();
            }
        }

        return result;
    }

    public static Result<string> ValidateBusId(string? rawBusId)
    {
        string trimmed = rawBusId?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(trimmed) || !BusIdRegex().IsMatch(trimmed))
        {
            return Result<string>.Fail("INVALID_BUS_ID", $"Invalid USB/IP bus ID '{rawBusId}'.");
        }

        return Result<string>.Ok(trimmed);
    }

    public static Result<string> ValidateHostAddress(string? rawHost)
    {
        string trimmed = rawHost?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(trimmed))
        {
            return Result<string>.Fail("INVALID_HOST", "Host IP or hostname is required.");
        }

        if (IPAddress.TryParse(trimmed, out _))
        {
            return Result<string>.Ok(trimmed);
        }

        if (HostnameRegex().IsMatch(trimmed))
        {
            return Result<string>.Ok(trimmed);
        }

        return Result<string>.Fail("INVALID_HOST", $"Host '{rawHost}' contains invalid characters.");
    }

    public static Result<string> ValidateHardwareId(string? rawHardwareId)
    {
        string trimmed = rawHardwareId?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(trimmed) || !HardwareIdRegex().IsMatch(trimmed))
        {
            return Result<string>.Fail("INVALID_HARDWARE_ID", $"HardwareId '{rawHardwareId}' must be formatted as vid:pid.");
        }

        return Result<string>.Ok(trimmed.ToLowerInvariant());
    }

    /// <summary>
    /// Resolves a saved favorite against currently exported devices on its host.
    /// Survives Android BusId increments (e.g. 1-47 -> 1-64) by matching HardwareId,
    /// and fails closed if the original BusId was recycled by a different VID:PID.
    /// </summary>
    public static Result<RemoteUsbDevice> ResolveFavoriteTarget(
        SavedFavorite favorite,
        IReadOnlyList<RemoteUsbDevice> discoveredOnHost)
    {
        if (discoveredOnHost.Count == 0)
        {
            return Result<RemoteUsbDevice>.Fail("HOST_EMPTY", $"No exported devices found on {favorite.ServerIp}.");
        }

        string expectedHwId = (favorite.HardwareId ?? string.Empty).Trim().ToLowerInvariant();
        var byBusId = discoveredOnHost.FirstOrDefault(d =>
            string.Equals(d.BusId, favorite.BusId, StringComparison.OrdinalIgnoreCase));

        if (byBusId is not null)
        {
            // Fail closed: if the favorite records a HardwareId and the device at BusId does not match it,
            // do not blindly attach a different physical device that recycled the bus ID.
            if (string.IsNullOrEmpty(expectedHwId) ||
                string.Equals(byBusId.HardwareId, expectedHwId, StringComparison.OrdinalIgnoreCase))
            {
                return Result<RemoteUsbDevice>.Ok(byBusId);
            }
        }

        if (!string.IsNullOrEmpty(expectedHwId))
        {
            var hwMatches = discoveredOnHost
                .Where(d => string.Equals(d.HardwareId, expectedHwId, StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (hwMatches.Count == 1)
            {
                return Result<RemoteUsbDevice>.Ok(hwMatches[0]);
            }

            if (hwMatches.Count > 1)
            {
                return Result<RemoteUsbDevice>.Fail(
                    "AMBIGUOUS_HARDWARE_ID",
                    $"Multiple devices on {favorite.ServerIp} match HardwareId {expectedHwId}; refusing ambiguous attach.");
            }
        }

        return Result<RemoteUsbDevice>.Fail(
            "FAVORITE_NOT_FOUND",
            $"Device '{favorite.Description}' ({favorite.BusId}, {expectedHwId}) is not currently exported on {favorite.ServerIp}.");
    }

    /// <summary>
    /// Computes the exact set of VHCI ports to detach and favorites to attach given
    /// live VHCI state, saved favorites, streaming activity, and power state.
    /// </summary>
    public static ReconciliationPlan Reconcile(
        IReadOnlyList<AttachedUsbDevice> liveVhciPorts,
        IReadOnlyList<SavedFavorite> favorites,
        bool isStreamActive,
        bool isPowerSuspended,
        IReadOnlyList<GamepadSlotConfig>? persistentGamepadSlots = null)
    {
        var diagnostics = new List<string>();

        if (isPowerSuspended)
        {
            var allPorts = liveVhciPorts.Select(p => p.Port).Distinct().OrderBy(p => p).ToList();
            if (allPorts.Count > 0)
            {
                diagnostics.Add($"System suspending: detaching {allPorts.Count} active VHCI port(s).");
            }

            return new ReconciliationPlan(allPorts, [], diagnostics);
        }

        var portsToDetach = new List<int>();
        var favoritesToAttach = new List<SavedFavorite>();

        // FR-006: Detach any live raw USB/IP port whose HardwareId is claimed by a persistent virtual gamepad slot
        // (even if not in Favorites or manually attached).
        if (persistentGamepadSlots is { Count: > 0 })
        {
            foreach (var livePort in liveVhciPorts)
            {
                bool claimed = persistentGamepadSlots.Any(s =>
                    !string.IsNullOrEmpty(s.BoundHardwareId) &&
                    !string.IsNullOrEmpty(livePort.HardwareId) &&
                    string.Equals(s.BoundHardwareId, livePort.HardwareId, StringComparison.OrdinalIgnoreCase) &&
                    (string.IsNullOrEmpty(s.BoundHostIp) ||
                     string.Equals(s.BoundHostIp, livePort.ServerIp, StringComparison.OrdinalIgnoreCase)));
                if (claimed)
                {
                    portsToDetach.Add(livePort.Port);
                    diagnostics.Add($"Detaching raw USB/IP port {livePort.Port} ({livePort.HardwareId}): claimed by a persistent gamepad slot.");
                }
            }
        }

        foreach (var fav in favorites)
        {
            var matchingPort = liveVhciPorts.FirstOrDefault(p =>
                string.Equals(p.ServerIp, fav.ServerIp, StringComparison.OrdinalIgnoreCase) &&
                (string.Equals(p.BusId, fav.BusId, StringComparison.OrdinalIgnoreCase) ||
                 (!string.IsNullOrEmpty(fav.HardwareId) &&
                  string.Equals(p.HardwareId, fav.HardwareId, StringComparison.OrdinalIgnoreCase))));

            // FR-006: Never simultaneously raw-attach a controller owned by a Persistent Virtual Gamepad Slot
            bool claimedByVirtualSlot = persistentGamepadSlots is not null && persistentGamepadSlots.Any(s =>
                !string.IsNullOrEmpty(s.BoundHardwareId) &&
                string.Equals(s.BoundHardwareId, fav.HardwareId, StringComparison.OrdinalIgnoreCase) &&
                (string.IsNullOrEmpty(s.BoundHostIp) ||
                 string.Equals(s.BoundHostIp, fav.ServerIp, StringComparison.OrdinalIgnoreCase)));
            if (claimedByVirtualSlot)
            {
                if (matchingPort is not null)
                {
                    portsToDetach.Add(matchingPort.Port);
                    diagnostics.Add($"Detaching raw USB/IP port {matchingPort.Port} for '{fav.Description}' ({fav.HardwareId}): claimed by a persistent gamepad slot.");
                }
                else
                {
                    diagnostics.Add($"Skipping raw USB/IP attach for '{fav.Description}' ({fav.HardwareId}): owned by a persistent gamepad slot.");
                }
                continue;
            }

            bool shouldBeAttached = fav.Policy switch
            {
                FavoriteAttachPolicy.Always => true,
                FavoriteAttachPolicy.OnlyDuringStream => isStreamActive,
                FavoriteAttachPolicy.Manual => false,
                _ => false
            };

            if (shouldBeAttached && matchingPort is null)
            {
                favoritesToAttach.Add(fav);
            }
            else if (!shouldBeAttached && fav.Policy == FavoriteAttachPolicy.OnlyDuringStream && matchingPort is not null)
            {
                portsToDetach.Add(matchingPort.Port);
                diagnostics.Add($"Stream inactive: scheduling detach of stream-only favorite '{fav.Description}' (port {matchingPort.Port}).");
            }
        }

        return new ReconciliationPlan(
            [.. portsToDetach.Distinct().OrderBy(p => p)],
            favoritesToAttach,
            diagnostics);
    }
}
