using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using EtherBus.Core;

namespace EtherBus.Service;

/// <summary>
/// Thread-safe, serialized USB/IP host query and VHCI port management backend.
/// All host/busId inputs pass pure functional validation before any socket or process call.
/// </summary>
public sealed class UsbIpBackend
{
    private readonly ILogger<UsbIpBackend> _logger;
    private readonly SemaphoreSlim _mutationLock = new(1, 1);

    public UsbIpBackend(ILogger<UsbIpBackend> logger)
    {
        _logger = logger;
    }

    public async Task<Result<DiscoveredHost>> QueryHostAsync(string rawHost, CancellationToken ct)
    {
        var validated = DeviceLifecycleEngine.ValidateHostAddress(rawHost);
        if (!validated.IsSuccess)
            return Result<DiscoveredHost>.Fail(validated.ErrorCode, validated.ErrorMessage);

        var host = validated.Value!;
        var sw = Stopwatch.StartNew();

        // Query EtherBus Control API (TCP 3241) first for structured JSON device list.
        try
        {
            using var tcp = new TcpClient();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(3));
            await tcp.ConnectAsync(host, 3241, cts.Token).ConfigureAwait(false);
            sw.Stop();

            await using var stream = tcp.GetStream();
            var cmd = Encoding.UTF8.GetBytes("LIST\n");
            await stream.WriteAsync(cmd, cts.Token).ConfigureAwait(false);
            await stream.FlushAsync(cts.Token).ConfigureAwait(false);

            using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
            var line = await reader.ReadLineAsync(cts.Token).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(line))
            {
                var devices = ParseControlApiDevices(host, line);
                return Result<DiscoveredHost>.Ok(new DiscoveredHost(host, sw.Elapsed.TotalMilliseconds, devices, DateTimeOffset.UtcNow));
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug("TCP 3241 query to {Host} fell back: {Message}", host, ex.Message);
        }

        // Fallback: probe standard USB/IP port 3240 reachability.
        try
        {
            sw.Restart();
            using var tcp = new TcpClient();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(2));
            await tcp.ConnectAsync(host, 3240, cts.Token).ConfigureAwait(false);
            sw.Stop();
            return Result<DiscoveredHost>.Ok(new DiscoveredHost(host, sw.Elapsed.TotalMilliseconds, Array.Empty<RemoteUsbDevice>(), DateTimeOffset.UtcNow));
        }
        catch (Exception ex)
        {
            return Result<DiscoveredHost>.Fail("HOST_UNREACHABLE", $"Could not reach USB/IP host {host}: {ex.Message}");
        }
    }

    public async Task<Result<string>> AttachDeviceAsync(string rawHost, string rawBusId, CancellationToken ct)
    {
        var hostRes = DeviceLifecycleEngine.ValidateHostAddress(rawHost);
        if (!hostRes.IsSuccess) return hostRes;

        var busRes = DeviceLifecycleEngine.ValidateBusId(rawBusId);
        if (!busRes.IsSuccess) return busRes;

        var usbipExe = ResolveTrustedUsbipExe();
        if (usbipExe is null)
            return Result<string>.Fail("DRIVER_MISSING", "usbip.exe was not found in the trusted installation directory.");

        await _mutationLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var existingPorts = await ListAttachedPortsUnlockedAsync(usbipExe, ct).ConfigureAwait(false);
            var alreadyAttached = existingPorts.FirstOrDefault(p =>
                string.Equals(p.ServerIp, hostRes.Value!, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(p.BusId, busRes.Value!, StringComparison.OrdinalIgnoreCase));
            if (alreadyAttached is not null)
            {
                _logger.LogInformation("Device {Host}/{BusId} is already attached on VHCI port {Port}; skipping duplicate attach.",
                    hostRes.Value!, busRes.Value!, alreadyAttached.Port);
                return Result<string>.Ok($"Already attached on port {alreadyAttached.Port}.");
            }

            return await RunUsbipProcessAsync(usbipExe, ["attach", "-r", hostRes.Value!, "-b", busRes.Value!], ct).ConfigureAwait(false);
        }
        finally
        {
            _mutationLock.Release();
        }
    }

    public async Task<Result<string>> DetachPortAsync(int port, CancellationToken ct)
    {
        if (port < 0 || port > 127)
            return Result<string>.Fail("INVALID_PORT", $"Invalid VHCI port {port}.");

        var usbipExe = ResolveTrustedUsbipExe();
        if (usbipExe is null)
            return Result<string>.Fail("DRIVER_MISSING", "usbip.exe was not found in the trusted installation directory.");

        await _mutationLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await RunUsbipProcessAsync(usbipExe, ["detach", "-p", port.ToString()], ct).ConfigureAwait(false);
        }
        finally
        {
            _mutationLock.Release();
        }
    }

    public async Task<IReadOnlyList<AttachedUsbDevice>> ListAttachedPortsAsync(CancellationToken ct)
    {
        var usbipExe = ResolveTrustedUsbipExe();
        if (usbipExe is null)
            return Array.Empty<AttachedUsbDevice>();

        return await ListAttachedPortsUnlockedAsync(usbipExe, ct).ConfigureAwait(false);
    }

    private static async Task<IReadOnlyList<AttachedUsbDevice>> ListAttachedPortsUnlockedAsync(string usbipExe, CancellationToken ct)
    {
        var res = await RunUsbipProcessAsync(usbipExe, ["port"], ct).ConfigureAwait(false);
        return res.IsSuccess
            ? DeviceLifecycleEngine.ParseAttachedPorts(res.Value, DateTimeOffset.UtcNow)
            : Array.Empty<AttachedUsbDevice>();
    }

    private static string? ResolveTrustedUsbipExe()
    {
        if (OperatingSystem.IsWindows())
        {
            var winCandidates = new[]
            {
                Path.Combine(AppContext.BaseDirectory, "usbip.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "EtherBus", "usbip.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "usbip-win2", "usbip.exe")
            };
            return winCandidates.FirstOrDefault(File.Exists);
        }

        var unixCandidates = new[]
        {
            "/usr/sbin/usbip",
            "/usr/bin/usbip",
            "/sbin/usbip"
        };
        return unixCandidates.FirstOrDefault(File.Exists);
    }

    private static async Task<Result<string>> RunUsbipProcessAsync(string exePath, IReadOnlyList<string> args, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exePath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var arg in args)
            psi.ArgumentList.Add(arg);

        using var proc = Process.Start(psi);
        if (proc is null)
            return Result<string>.Fail("PROC_START_FAILED", "Failed to start usbip.exe.");

        var stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
        var stderrTask = proc.StandardError.ReadToEndAsync(ct);
        await proc.WaitForExitAsync(ct).ConfigureAwait(false);

        var stdout = (await stdoutTask.ConfigureAwait(false)).Trim();
        var stderr = (await stderrTask.ConfigureAwait(false)).Trim();

        return proc.ExitCode == 0
            ? Result<string>.Ok(stdout)
            : Result<string>.Fail("USBIP_ERROR", string.IsNullOrWhiteSpace(stderr) ? stdout : stderr);
    }

    private static IReadOnlyList<RemoteUsbDevice> ParseControlApiDevices(string host, string jsonLine)
    {
        var result = new List<RemoteUsbDevice>();
        using var doc = JsonDocument.Parse(jsonLine);
        if (!doc.RootElement.TryGetProperty("devices", out var arr) || arr.ValueKind != JsonValueKind.Array)
            return result;

        foreach (var el in arr.EnumerateArray())
        {
            var busId = el.TryGetProperty("busid", out var b) ? b.GetString() ?? "" : "";
            if (!DeviceLifecycleEngine.ValidateBusId(busId).IsSuccess) continue;

            var vid = el.TryGetProperty("vid", out var v) ? v.GetString() ?? "" : "";
            var pid = el.TryGetProperty("pid", out var p) ? p.GetString() ?? "" : "";
            var desc = el.TryGetProperty("description", out var d) ? d.GetString() ?? $"USB Device {busId}" : $"USB Device {busId}";
            FavoriteAttachPolicy? hostPolicy = el.TryGetProperty("policy", out var pol) ? pol.GetString()?.ToLowerInvariant() switch
            {
                "always" => FavoriteAttachPolicy.Always,
                "stream_only" => FavoriteAttachPolicy.OnlyDuringStream,
                "manual" => FavoriteAttachPolicy.Manual,
                _ => null
            } : null;
            result.Add(new RemoteUsbDevice(host, busId, desc, vid, pid, hostPolicy));
        }

        return result;
    }

    public async Task SetRemotePolicyAsync(string rawHost, string hardwareId, FavoriteAttachPolicy policy, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(hardwareId)) return;
        var hostRes = DeviceLifecycleEngine.ValidateHostAddress(rawHost);
        if (!hostRes.IsSuccess) return;

        var polStr = policy switch
        {
            FavoriteAttachPolicy.Always => "always",
            FavoriteAttachPolicy.OnlyDuringStream => "stream_only",
            _ => "manual"
        };

        try
        {
            using var tcp = new TcpClient();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(2));
            await tcp.ConnectAsync(hostRes.Value!, 3241, cts.Token).ConfigureAwait(false);
            await using var stream = tcp.GetStream();
            var cmd = Encoding.UTF8.GetBytes($"SET_POLICY {hardwareId.Trim().ToLowerInvariant()} {polStr}\n");
            await stream.WriteAsync(cmd, cts.Token).ConfigureAwait(false);
            await stream.FlushAsync(cts.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug("Best-effort SET_POLICY to {Host} skipped: {Msg}", hostRes.Value, ex.Message);
        }
    }
}
