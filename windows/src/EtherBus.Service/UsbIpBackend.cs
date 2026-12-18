using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using EtherBus.Core;
using EtherBus.Service.Observability;

namespace EtherBus.Service;

/// <summary>
/// Thread-safe, serialized USB/IP host query and VHCI port management backend.
/// All host/busId inputs pass pure functional validation before any socket or process call.
/// </summary>
public sealed partial class UsbIpBackend : IDisposable
{
    internal const int MaxControlLineBytes = 65_536;
    private readonly ILogger<UsbIpBackend> _logger;
    private readonly SemaphoreSlim _mutationLock = new(1, 1);
    private readonly Func<string?> _resolveExecutable;
    private readonly Func<string, IReadOnlyList<string>, CancellationToken, Task<Result<string>>> _runProcess;
    private readonly RemoteControlClient? _controlClient;
    private readonly EtherBusTelemetry? _telemetry;

    public UsbIpBackend(ILogger<UsbIpBackend> logger, RemoteControlClient? controlClient = null, EtherBusTelemetry? telemetry = null)
        : this(logger, ResolveTrustedUsbipExe, RunUsbipProcessAsync)
    {
        _controlClient = controlClient;
        _telemetry = telemetry;
    }

    internal UsbIpBackend(
        ILogger<UsbIpBackend> logger,
        Func<string?> resolveExecutable,
        Func<string, IReadOnlyList<string>, CancellationToken, Task<Result<string>>> runProcess)
    {
        _logger = logger;
        _resolveExecutable = resolveExecutable;
        _runProcess = runProcess;
    }

    public Task<Result<DiscoveredHost>> QueryHostAsync(string rawHost, CancellationToken ct) =>
        QueryHostAsync(
            rawHost,
            controlPort: 3241,
            usbIpPort: 3240,
            controlTimeout: TimeSpan.FromSeconds(3),
            usbIpTimeout: TimeSpan.FromSeconds(2),
            ct: ct);

    internal async Task<Result<DiscoveredHost>> QueryHostAsync(
        string rawHost,
        int controlPort,
        int usbIpPort,
        TimeSpan controlTimeout,
        TimeSpan usbIpTimeout,
        CancellationToken ct)
    {
        using var querySpan = _telemetry?.StartUsbIpClientOp("query");
        try
        {
            var result = await QueryHostCoreAsync(rawHost, controlPort, usbIpPort, controlTimeout, usbIpTimeout, ct).ConfigureAwait(false);
            _telemetry?.RecordUsbIpClientOperation("query", result.IsSuccess);
            querySpan?.SetTag("etherbus.outcome", result.IsSuccess ? "ok" : "error");
            if (!result.IsSuccess)
            {
                querySpan?.SetStatus(ActivityStatusCode.Error, result.ErrorCode);
            }
            return result;
        }
        catch (OperationCanceledException)
        {
            _telemetry?.RecordUsbIpClientOperation("query", false);
            querySpan?.SetTag("etherbus.outcome", "cancelled");
            throw;
        }
    }

    private async Task<Result<DiscoveredHost>> QueryHostCoreAsync(
        string rawHost,
        int controlPort,
        int usbIpPort,
        TimeSpan controlTimeout,
        TimeSpan usbIpTimeout,
        CancellationToken ct)
    {
        var validated = DeviceLifecycleEngine.ValidateHostAddress(rawHost);
        if (!validated.IsSuccess)
        {
            return Result<DiscoveredHost>.Fail(validated.ErrorCode, validated.ErrorMessage);
        }

        string host = validated.Value!;
        var sw = Stopwatch.StartNew();

        // Query paired Linux/symmetric hosts via authenticated pinned-TLS TCP 3246 LIST first;
        // fall back seamlessly to TCP 3241 LIST for existing Android v2 hosts.
        if (_controlClient is not null)
        {
            var paired = _controlClient.Credentials.FindByHost(host);
            if (paired.IsSuccess && paired.Value is not null)
            {
                try
                {
                    using var tlsCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    tlsCts.CancelAfter(controlTimeout);
                    var tlsList = await _controlClient.SendAsync(host, _ => "LIST", tlsCts.Token).ConfigureAwait(false);
                    if (tlsList.IsSuccess)
                    {
                        sw.Stop();
                        string rawJson = tlsList.Value.GetRawText();
                        var devices = ParseControlApiDevices(host, rawJson);
                        var gamepads = ParseControlApiGamepads(host, rawJson);
                        return Result<DiscoveredHost>.Ok(new DiscoveredHost(host, sw.Elapsed.TotalMilliseconds, devices, DateTimeOffset.UtcNow, gamepads));
                    }

                    // Never downgrade pinned-identity mismatch or revoked pairing to plaintext TCP 3241.
                    if (tlsList.ErrorCode is "HOST_IDENTITY_CHANGED" or "UNAUTHORIZED")
                    {
                        return Result<DiscoveredHost>.Fail(tlsList.ErrorCode, tlsList.ErrorMessage);
                    }

                    EtherBusLog.ClientTlsListFallback(_logger, host, controlPort, tlsList.ErrorCode);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    EtherBusLog.ClientTlsListTimeout(_logger, host, controlPort);
                }
            }
        }

        // Query EtherBus Control API (TCP 3241) for structured JSON device list.
        try
        {
            using var tcp = new TcpClient();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(controlTimeout);
            await tcp.ConnectAsync(host, controlPort, cts.Token).ConfigureAwait(false);
            sw.Stop();

            await using var stream = tcp.GetStream();
            byte[] cmd = Encoding.UTF8.GetBytes("LIST\n");
            await stream.WriteAsync(cmd, cts.Token).ConfigureAwait(false);
            await stream.FlushAsync(cts.Token).ConfigureAwait(false);

            var lineRes = await ReadBoundedLineAsync(stream, MaxControlLineBytes, cts.Token).ConfigureAwait(false);
            if (!lineRes.IsSuccess)
            {
                EtherBusLog.ClientTcpQueryFallback(_logger, controlPort, host, lineRes.ErrorMessage);
            }
            else if (!string.IsNullOrWhiteSpace(lineRes.Value))
            {
                var devices = ParseControlApiDevices(host, lineRes.Value);
                return Result<DiscoveredHost>.Ok(new DiscoveredHost(host, sw.Elapsed.TotalMilliseconds, devices, DateTimeOffset.UtcNow));
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException ex)
        {
            EtherBusLog.ClientTcpQueryTimeout(_logger, controlPort, host, ex.Message);
        }
        catch (Exception ex)
        {
            EtherBusLog.ClientTcpQueryFallback(_logger, controlPort, host, ex.Message);
        }

        // Fallback: probe standard USB/IP port 3240 reachability.
        try
        {
            sw.Restart();
            using var tcp = new TcpClient();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(usbIpTimeout);
            await tcp.ConnectAsync(host, usbIpPort, cts.Token).ConfigureAwait(false);
            sw.Stop();
            return Result<DiscoveredHost>.Ok(new DiscoveredHost(host, sw.Elapsed.TotalMilliseconds, [], DateTimeOffset.UtcNow));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return Result<DiscoveredHost>.Fail("HOST_UNREACHABLE", $"Could not reach USB/IP host {host}: {ex.Message}");
        }
    }

    public async Task<Result<string>> AttachDeviceAsync(string rawHost, string rawBusId, CancellationToken ct)
    {
        var hostRes = DeviceLifecycleEngine.ValidateHostAddress(rawHost);
        if (!hostRes.IsSuccess)
        {
            return hostRes;
        }

        var busRes = DeviceLifecycleEngine.ValidateBusId(rawBusId);
        if (!busRes.IsSuccess)
        {
            return busRes;
        }

        string? usbipExe = _resolveExecutable();
        if (usbipExe is null)
        {
            return Result<string>.Fail("DRIVER_MISSING", "usbip.exe was not found in the trusted installation directory.");
        }

        await _mutationLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var existingPorts = await ListAttachedPortsUnlockedAsync(usbipExe, ct).ConfigureAwait(false);
            if (!existingPorts.IsSuccess)
            {
                return Result<string>.Fail(existingPorts.ErrorCode, existingPorts.ErrorMessage);
            }

            var alreadyAttached = existingPorts.Value!.FirstOrDefault(p =>
                string.Equals(p.ServerIp, hostRes.Value!, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(p.BusId, busRes.Value!, StringComparison.OrdinalIgnoreCase));
            if (alreadyAttached is not null)
            {
                EtherBusLog.ClientDeviceAlreadyAttached(_logger, hostRes.Value!, busRes.Value!, alreadyAttached.Port);
                return Result<string>.Ok($"Already attached on port {alreadyAttached.Port}.");
            }

            using var attachSpan = _telemetry?.StartUsbIpClientOp("attach");
            var res = await _runProcess(usbipExe, ["attach", "-r", hostRes.Value!, "-b", busRes.Value!], ct).ConfigureAwait(false);
            _telemetry?.RecordUsbIpClientOperation("attach", res.IsSuccess);
            attachSpan?.SetTag("etherbus.outcome", res.IsSuccess ? "ok" : "error");
            return res;
        }
        finally
        {
            _mutationLock.Release();
        }
    }

    public async Task<Result<string>> DetachPortAsync(int port, CancellationToken ct)
    {
        if (port is < 0 or > 127)
        {
            return Result<string>.Fail("INVALID_PORT", $"Invalid VHCI port {port}.");
        }

        string? usbipExe = _resolveExecutable();
        if (usbipExe is null)
        {
            return Result<string>.Fail("DRIVER_MISSING", "usbip.exe was not found in the trusted installation directory.");
        }

        await _mutationLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var detachSpan = _telemetry?.StartUsbIpClientOp("detach");
            var res = await _runProcess(usbipExe, ["detach", "-p", port.ToString()], ct).ConfigureAwait(false);
            _telemetry?.RecordUsbIpClientOperation("detach", res.IsSuccess);
            detachSpan?.SetTag("etherbus.outcome", res.IsSuccess ? "ok" : "error");
            return res;
        }
        finally
        {
            _mutationLock.Release();
        }
    }

    public async Task<Result<IReadOnlyList<AttachedUsbDevice>>> ListAttachedPortsAsync(CancellationToken ct)
    {
        string? usbipExe = _resolveExecutable();
        if (usbipExe is null)
        {
            return Result<IReadOnlyList<AttachedUsbDevice>>.Fail("DRIVER_MISSING", "USB/IP was not found in the trusted installation directories.");
        }

        await _mutationLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await ListAttachedPortsUnlockedAsync(usbipExe, ct).ConfigureAwait(false);
        }
        finally
        {
            _mutationLock.Release();
        }
    }

    private async Task<Result<IReadOnlyList<AttachedUsbDevice>>> ListAttachedPortsUnlockedAsync(string usbipExe, CancellationToken ct)
    {
        var res = await _runProcess(usbipExe, ["port"], ct).ConfigureAwait(false);
        return res.IsSuccess
            ? Result<IReadOnlyList<AttachedUsbDevice>>.Ok(DeviceLifecycleEngine.ParseAttachedPorts(res.Value, DateTimeOffset.UtcNow))
            : Result<IReadOnlyList<AttachedUsbDevice>>.Fail(res.ErrorCode, res.ErrorMessage);
    }

    private static string? ResolveTrustedUsbipExe()
    {
        if (OperatingSystem.IsWindows())
        {
            string[] winCandidates =
            [
                Path.Combine(AppContext.BaseDirectory, "usbip.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "EtherBus", "usbip.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "usbip-win2", "usbip.exe")
            ];
            return winCandidates.FirstOrDefault(File.Exists);
        }

        string[] unixCandidates =
        [
            "/usr/sbin/usbip",
            "/usr/bin/usbip",
            "/sbin/usbip"
        ];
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
        foreach (string arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        using var proc = new Process { StartInfo = psi };
        return await ProcessRunner.RunAsync(proc, TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
    }

    public void Dispose() => _mutationLock.Dispose();

    internal static async Task<Result<string?>> ReadBoundedLineAsync(Stream stream, int maxBytes, CancellationToken ct)
    {
        var collected = new List<byte>(256);
        byte[] chunk = new byte[1024];
        while (true)
        {
            int read = await stream.ReadAsync(chunk, ct).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            int newlineIdx = Array.IndexOf(chunk, (byte)'\n', 0, read);
            int toTake = newlineIdx >= 0 ? newlineIdx : read;
            if (collected.Count + toTake > maxBytes)
            {
                return Result<string?>.Fail("CONTROL_BOUNDS", $"Control response exceeded {maxBytes}-byte limit.");
            }

            for (int i = 0; i < toTake; i++)
            {
                collected.Add(chunk[i]);
            }

            if (newlineIdx >= 0)
            {
                break;
            }
        }

        if (collected.Count == 0)
        {
            return Result<string?>.Ok(null);
        }

        int len = collected[^1] == '\r' ? collected.Count - 1 : collected.Count;
        return Result<string?>.Ok(Encoding.UTF8.GetString(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(collected)[..len]));
    }

    private static List<RemoteUsbDevice> ParseControlApiDevices(string host, string jsonLine)
    {
        var result = new List<RemoteUsbDevice>();
        using var doc = JsonDocument.Parse(jsonLine);
        if (!doc.RootElement.TryGetProperty("devices", out var arr) || arr.ValueKind != JsonValueKind.Array)
        {
            return result;
        }

        foreach (var el in arr.EnumerateArray())
        {
            string busId = el.TryGetProperty("busid", out var b) ? b.GetString() ?? "" : "";
            if (!DeviceLifecycleEngine.ValidateBusId(busId).IsSuccess)
            {
                continue;
            }

            string vid = el.TryGetProperty("vid", out var v) ? v.GetString() ?? "" : "";
            string pid = el.TryGetProperty("pid", out var p) ? p.GetString() ?? "" : "";
            string desc = el.TryGetProperty("description", out var d) ? d.GetString() ?? $"USB Device {busId}" : $"USB Device {busId}";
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

    internal static List<RemoteGamepadDevice> ParseControlApiGamepads(string host, string jsonLine)
    {
        var result = new List<RemoteGamepadDevice>();
        using var doc = JsonDocument.Parse(jsonLine);
        if (!doc.RootElement.TryGetProperty("gamepads", out var arr) || arr.ValueKind != JsonValueKind.Array)
        {
            return result;
        }

        foreach (var el in arr.EnumerateArray())
        {
            if (el.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            string deviceKey = el.TryGetProperty("deviceKey", out var k) && k.ValueKind == JsonValueKind.String ? k.GetString() ?? "" : "";
            string vid = el.TryGetProperty("vid", out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
            string pid = el.TryGetProperty("pid", out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() ?? "" : "";
            if (string.IsNullOrWhiteSpace(vid) || string.IsNullOrWhiteSpace(pid))
            {
                continue;
            }

            string name = el.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() ?? $"Gamepad {vid}:{pid}" : $"Gamepad {vid}:{pid}";
            string? serial = el.TryGetProperty("serial", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() : null;
            string transport = el.TryGetProperty("transport", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() ?? "usb" : "usb";
            bool supportsRumble = el.TryGetProperty("supportsRumble", out var r) && r.ValueKind == JsonValueKind.True;
            string? usbBusId = el.TryGetProperty("usbBusId", out var b) && b.ValueKind == JsonValueKind.String ? b.GetString() : null;
            result.Add(new RemoteGamepadDevice(host, deviceKey, vid, pid, name, serial, transport, supportsRumble, usbBusId));
        }

        return result;
    }

    public async Task<Result<bool>> SetRemotePolicyAsync(string rawHost, string hardwareId, FavoriteAttachPolicy policy, CancellationToken ct)
    {
        if (!HardwareIdRegex().IsMatch(hardwareId ?? ""))
        {
            return Result<bool>.Fail("INVALID_HARDWARE_ID", "A VID:PID hardware ID is required.");
        }

        var hostRes = DeviceLifecycleEngine.ValidateHostAddress(rawHost);
        if (!hostRes.IsSuccess)
        {
            return Result<bool>.Fail(hostRes.ErrorCode, hostRes.ErrorMessage);
        }

        if (_controlClient is null)
        {
            return Result<bool>.Fail("NOT_PAIRED", "Pair this host before updating its policy.");
        }

        string polStr = policy switch
        {
            FavoriteAttachPolicy.Always => "always",
            FavoriteAttachPolicy.OnlyDuringStream => "stream_only",
            _ => "manual"
        };

        var result = await _controlClient.SendAsync(hostRes.Value!, _ => $"SET_POLICY {hardwareId!.ToLowerInvariant()} {polStr}", ct).ConfigureAwait(false);
        return result.Map(_ => true);
    }

    [System.Text.RegularExpressions.GeneratedRegex("^[0-9a-fA-F]{4}:[0-9a-fA-F]{4}$")]
    private static partial System.Text.RegularExpressions.Regex HardwareIdRegex();
}
