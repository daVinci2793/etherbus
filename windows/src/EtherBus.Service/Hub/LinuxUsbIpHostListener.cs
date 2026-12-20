using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using EtherBus.Core;
using EtherBus.Service.Observability;

namespace EtherBus.Service.Hub;

public sealed record UsbIpImportOutcome(
    Result<UsbIpDeviceWireDescriptor> Result,
    bool ReplyAlreadySent = false);

/// <summary>
/// Linux USB/IP v1.1.1 (`0x0111`) handshake listener (`OP_REQ_DEVLIST` / `OP_REQ_IMPORT`)
/// bound strictly to configured non-wildcard IPv4 addresses, configuring bounded TCP keepalives
/// before handing off accepted sockets to mainline kernel `usbip-host` via `usbip_sockfd`.
/// </summary>
public sealed class LinuxUsbIpHostListener(
    ILogger<LinuxUsbIpHostListener> logger,
    HubConfiguration config,
    Func<IReadOnlyList<UsbIpDeviceWireDescriptor>> listExportableDevices,
    Func<string, string, Socket, CancellationToken, Task<UsbIpImportOutcome>> importDeviceAsync,
    int port = LinuxUsbIpHostListener.UsbIpPort,
    EtherBusTelemetry? telemetry = null,
    int maxConcurrentClients = LinuxUsbIpHostListener.DefaultMaxConcurrentClients)
{
    public const int UsbIpPort = 3240;
    public const int DefaultMaxConcurrentClients = 16;
    public const ushort ProtocolVersion = 0x0111;
    public const ushort OpReqDevList = 0x8005;
    public const ushort OpRepDevList = 0x0005;
    public const ushort OpReqImport = 0x8003;
    public const ushort OpRepImport = 0x0003;
    internal const int WireDescriptorBytes = 312;

    private readonly ILogger<LinuxUsbIpHostListener> _logger = logger;
    private readonly Func<IReadOnlyList<UsbIpDeviceWireDescriptor>> _listExportableDevices = listExportableDevices;
    private readonly Func<string, string, Socket, CancellationToken, Task<UsbIpImportOutcome>> _importDeviceAsync = importDeviceAsync;
    private readonly HubConfiguration _config = config;
    private readonly int _port = port;
    private readonly int _maxConcurrentClients = Math.Max(1, maxConcurrentClients);
    private readonly EtherBusTelemetry? _telemetry = telemetry;
    private readonly LogRateLimiter _capLogLimiter = new();
    private readonly LogRateLimiter _sourceLogLimiter = new();
    private readonly PeerSourceRules _sourceRules = PeerSourceRules.FromConfig(config.AllowedClientCidrs);

    public int BoundPort { get; private set; }

    private bool AdmitSource(Socket client)
    {
        var remote = (client.RemoteEndPoint as IPEndPoint)?.Address;
        var verdict = _sourceRules.Evaluate(remote);
        if (verdict == PeerSourceVerdict.Allowed)
        {
            return true;
        }

        long nowMs = Stopwatch.GetTimestamp() * 1000L / Stopwatch.Frequency;
        if (_sourceLogLimiter.TryAcquire(verdict.ToString(), nowMs, out long suppressed))
        {
            string remoteText = remote?.ToString() ?? "unknown";
            if (verdict == PeerSourceVerdict.Denied)
            {
                EtherBusLog.UsbIpSourceRejected(_logger, remoteText, suppressed);
            }
            else
            {
                EtherBusLog.UsbIpSourceOutsidePrivateRanges(_logger, remoteText, suppressed);
            }
        }

        return verdict != PeerSourceVerdict.Denied;
    }

    public async Task RunAsync(CancellationToken ct)
    {
        var listeners = new List<Socket>();
        try
        {
            foreach (string bindAddress in _config.BindAddresses ?? [])
            {
                var ip = IPAddress.Parse(bindAddress);
                var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                listener.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                listener.Bind(new IPEndPoint(ip, _port));
                listener.Listen(16);
                BoundPort = ((IPEndPoint)listener.LocalEndPoint!).Port;
                listeners.Add(listener);
                if (_logger.IsEnabled(LogLevel.Information))
                {
                    string endpoint = listener.LocalEndPoint?.ToString() ?? string.Empty;
                    EtherBusLog.UsbIpDataPlaneListening(_logger, endpoint);
                }
            }

            if (listeners.Count == 0)
            {
                return;
            }

            using var clientPermits = new SemaphoreSlim(_maxConcurrentClients, _maxConcurrentClients);
            var tasksGate = new Lock();
            var activeClients = new HashSet<Task>();
            try
            {
                await Task.WhenAll(listeners.Select(l => AcceptLoopAsync(l, clientPermits, tasksGate, activeClients, ct))).ConfigureAwait(false);
            }
            finally
            {
                Task[] pending;
                lock (tasksGate)
                {
                    pending = [.. activeClients];
                }

                if (pending.Length > 0)
                {
                    await Task.WhenAll(pending).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            foreach (var l in listeners)
            {
                l.Dispose();
            }
        }
    }

    private async Task AcceptLoopAsync(
        Socket listener,
        SemaphoreSlim clientPermits,
        Lock tasksGate,
        HashSet<Task> activeClients,
        CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            Socket? client = null;
            try
            {
                client = await listener.AcceptAsync(ct).ConfigureAwait(false);
                if (!AdmitSource(client))
                {
                    client.Dispose();
                    continue;
                }

                if (!clientPermits.Wait(0))
                {
                    string remoteIp = (client.RemoteEndPoint as IPEndPoint)?.Address.ToString() ?? "unknown";
                    client.Dispose();
                    long nowMs = Stopwatch.GetTimestamp() * 1000L / Stopwatch.Frequency;
                    if (_capLogLimiter.TryAcquire("cap", nowMs, out long suppressed))
                    {
                        EtherBusLog.UsbIpClientCapReached(_logger, remoteIp, _maxConcurrentClients, suppressed);
                    }
                    continue;
                }

                var clientTask = HandleClientWithPermitAsync(client, clientPermits, ct);
                lock (tasksGate)
                {
                    activeClients.Add(clientTask);
                }
                _ = clientTask.ContinueWith(
                    static (completed, state) =>
                    {
                        var (gate, set) = ((Lock, HashSet<Task>))state!;
                        lock (gate)
                        {
                            set.Remove(completed);
                        }
                    },
                    (tasksGate, activeClients),
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                client?.Dispose();
                break;
            }
            catch (Exception ex)
            {
                client?.Dispose();
                EtherBusLog.UsbIpAcceptError(_logger, ex);
                await Task.Delay(TimeSpan.FromMilliseconds(250), ct).ConfigureAwait(false);
            }
        }
    }

    private async Task HandleClientWithPermitAsync(
        Socket client,
        SemaphoreSlim clientPermits,
        CancellationToken ct)
    {
        try
        {
            await HandleClientAsync(client, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Normal shutdown
        }
        catch (Exception ex)
        {
            EtherBusLog.UsbIpAcceptError(_logger, ex);
        }
        finally
        {
            clientPermits.Release();
        }
    }

    internal async Task HandleClientAsync(Socket client, CancellationToken ct)
    {
        string remoteIp = (client.RemoteEndPoint as IPEndPoint)?.Address.ToString() ?? "unknown";
        try
        {
            using var handshakeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            handshakeCts.CancelAfter(TimeSpan.FromSeconds(5));

            byte[] header = new byte[8];
            if (!await ReceiveExactAsync(client, header, handshakeCts.Token).ConfigureAwait(false))
            {
                return;
            }

            ushort version = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(0, 2));
            ushort opCode = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(2, 2));
            if (version != ProtocolVersion)
            {
                _telemetry?.RecordHubAttach("protocol_error", 0.0);
                EtherBusLog.UsbIpUnsupportedVersion(_logger, remoteIp, version);
                return;
            }

            switch (opCode)
            {
                case OpReqDevList:
                    await SendDevListReplyAsync(client, _listExportableDevices(), handshakeCts.Token).ConfigureAwait(false);
                    break;

                case OpReqImport:
                    await HandleImportAsync(client, remoteIp, handshakeCts.Token).ConfigureAwait(false);
                    break;

                default:
                    _telemetry?.RecordHubAttach("protocol_error", 0.0);
                    EtherBusLog.UsbIpUnknownOpcode(_logger, remoteIp, opCode);
                    break;
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            EtherBusLog.UsbIpHandshakeTimedOut(_logger, remoteIp);
        }
        catch (Exception ex) when (ex is SocketException or IOException)
        {
            EtherBusLog.UsbIpHandshakeError(_logger, ex, remoteIp);
        }
        finally
        {
            client.Dispose();
        }
    }

    private async Task HandleImportAsync(Socket client, string remoteIp, CancellationToken ct)
    {
        long startedAt = Stopwatch.GetTimestamp();
        string correlationId = CorrelationIdPolicy.GenerateInternal();
        using var span = _telemetry?.StartHubImport();
        span?.SetTag("etherbus.correlation_id", correlationId);
        using var scope = _logger.BeginScope(new Dictionary<string, object> { ["CorrelationId"] = correlationId });
        byte[] busIdBytes = new byte[32];
        if (!await ReceiveExactAsync(client, busIdBytes, ct).ConfigureAwait(false))
        {
            double failMs = Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds;
            _telemetry?.RecordHubAttach("protocol_error", failMs);
            span?.SetTag("etherbus.outcome", "protocol_error");
            return;
        }

        int zeroIndex = Array.IndexOf(busIdBytes, (byte)0);
        string busId = Encoding.ASCII.GetString(busIdBytes, 0, zeroIndex >= 0 ? zeroIndex : busIdBytes.Length).Trim();

        ApplyKernelKeepAlives(client, _config);

        var importOutcome = await _importDeviceAsync(busId, remoteIp, client, ct).ConfigureAwait(false);
        var imported = importOutcome.Result;
        double elapsedMs = Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds;
        if (!imported.IsSuccess)
        {
            string outcome = imported.ErrorCode switch
            {
                "DEVICE_NOT_EXPORTED" => "not_exported",
                "DEVICE_GONE" => "device_gone",
                "DEVICE_POLICY_DENIED" => "policy_denied",
                _ => "handoff_failed"
            };
            _telemetry?.RecordHubAttach(outcome, elapsedMs);
            span?.SetTag("etherbus.outcome", outcome);
            span?.SetStatus(ActivityStatusCode.Error, imported.ErrorCode);
            EtherBusEventSource.Log.UsbIpHandoff(correlationId, outcome, elapsedMs);
            if (string.Equals(outcome, "policy_denied", StringComparison.Ordinal))
            {
                EtherBusEventSource.Log.SecurityRejection("usbip-host", imported.ErrorCode);
            }
            EtherBusLog.UsbIpImportDenied(_logger, busId, remoteIp, imported.ErrorCode, imported.ErrorMessage);
            // Never append an error reply after OP_REP_IMPORT success bytes were already written on this socket.
            if (!importOutcome.ReplyAlreadySent)
            {
                await SendImportErrorAsync(client, ct).ConfigureAwait(false);
            }
            return;
        }

        _telemetry?.RecordHubAttach("ok", elapsedMs);
        span?.SetTag("etherbus.outcome", "ok");
        EtherBusEventSource.Log.UsbIpHandoff(correlationId, "ok", elapsedMs);
        EtherBusLog.UsbIpImportHandedOff(_logger, busId, remoteIp);
    }

    internal static void ApplyKernelKeepAlives(Socket socket, HubConfiguration config)
    {
        socket.NoDelay = true;
        socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
        socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, config.TcpKeepAliveIdleSeconds);
        socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, config.TcpKeepAliveIntervalSeconds);
        socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, config.TcpKeepAliveRetryCount);

        try
        {
            socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.TypeOfService, HubSocketTuning.IpTosLowDelay);
        }
        catch (SocketException)
        {
            // Best-effort QoS DSCP/TOS hint; ignore on restricted stacks.
        }

        if (OperatingSystem.IsLinux())
        {
            try
            {
                // RFC 5482 TCP_USER_TIMEOUT ensures active unacked URB streams also abort cleanly on silent link blackholes.
                int userTimeoutMs = HubSocketTuning.ComputeTcpUserTimeoutMs(config);
                socket.SetRawSocketOption(
                    HubSocketTuning.LinuxSolTcp,
                    HubSocketTuning.LinuxTcpUserTimeoutOption,
                    BitConverter.GetBytes(userTimeoutMs));
            }
            catch (SocketException)
            {
                // Keepalive options remain active even if kernel rejects TCP_USER_TIMEOUT.
            }
        }
    }

    internal static byte[] BuildImportReplySuccess(UsbIpDeviceWireDescriptor descriptor)
    {
        byte[] payload = new byte[8 + WireDescriptorBytes];
        BinaryPrimitives.WriteUInt16BigEndian(payload.AsSpan(0, 2), ProtocolVersion);
        BinaryPrimitives.WriteUInt16BigEndian(payload.AsSpan(2, 2), OpRepImport);
        BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(4, 4), 0);
        WriteDeviceDescriptor(payload.AsSpan(8, WireDescriptorBytes), descriptor);
        return payload;
    }

    internal static byte[] BuildDevListReply(IReadOnlyList<UsbIpDeviceWireDescriptor> devices)
    {
        int totalBytes = 12 + devices.Sum(d => WireDescriptorBytes + (d.Interfaces.Count * 4));
        byte[] payload = new byte[totalBytes];
        BinaryPrimitives.WriteUInt16BigEndian(payload.AsSpan(0, 2), ProtocolVersion);
        BinaryPrimitives.WriteUInt16BigEndian(payload.AsSpan(2, 2), OpRepDevList);
        BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(4, 4), 0);
        BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(8, 4), (uint)devices.Count);

        int offset = 12;
        foreach (var dev in devices)
        {
            WriteDeviceDescriptor(payload.AsSpan(offset, WireDescriptorBytes), dev);
            offset += WireDescriptorBytes;
            foreach (var (Class, SubClass, Protocol) in dev.Interfaces)
            {
                payload[offset] = Class;
                payload[offset + 1] = SubClass;
                payload[offset + 2] = Protocol;
                payload[offset + 3] = 0;
                offset += 4;
            }
        }

        return payload;
    }

    internal static void WriteDeviceDescriptor(Span<byte> dest, UsbIpDeviceWireDescriptor dev)
    {
        dest.Clear();
        WriteNullTerminatedAscii(dest[..256], dev.SysfsPath);
        WriteNullTerminatedAscii(dest.Slice(256, 32), dev.BusId);
        BinaryPrimitives.WriteUInt32BigEndian(dest.Slice(288, 4), dev.BusNum);
        BinaryPrimitives.WriteUInt32BigEndian(dest.Slice(292, 4), dev.DevNum);
        BinaryPrimitives.WriteUInt32BigEndian(dest.Slice(296, 4), dev.Speed);
        BinaryPrimitives.WriteUInt16BigEndian(dest.Slice(300, 2), dev.VendorId);
        BinaryPrimitives.WriteUInt16BigEndian(dest.Slice(302, 2), dev.ProductId);
        BinaryPrimitives.WriteUInt16BigEndian(dest.Slice(304, 2), dev.BcdDevice);
        dest[306] = dev.DeviceClass;
        dest[307] = dev.DeviceSubClass;
        dest[308] = dev.DeviceProtocol;
        dest[309] = dev.ConfigurationValue;
        dest[310] = dev.NumConfigurations;
        dest[311] = dev.NumInterfaces;
    }

    private static void WriteNullTerminatedAscii(Span<byte> target, string value)
    {
        byte[] bytes = Encoding.ASCII.GetBytes(value);
        int len = Math.Min(bytes.Length, target.Length - 1);
        bytes.AsSpan(0, len).CopyTo(target);
        target[len] = 0;
    }

    private static async Task SendDevListReplyAsync(Socket client, IReadOnlyList<UsbIpDeviceWireDescriptor> devices, CancellationToken ct)
    {
        byte[] reply = BuildDevListReply(devices);
        await SendAllAsync(client, reply, ct).ConfigureAwait(false);
    }

    private static async Task SendImportErrorAsync(Socket client, CancellationToken ct)
    {
        byte[] reply = new byte[8];
        BinaryPrimitives.WriteUInt16BigEndian(reply.AsSpan(0, 2), ProtocolVersion);
        BinaryPrimitives.WriteUInt16BigEndian(reply.AsSpan(2, 2), OpRepImport);
        BinaryPrimitives.WriteUInt32BigEndian(reply.AsSpan(4, 4), 1);
        await SendAllAsync(client, reply, ct).ConfigureAwait(false);
    }

    internal static async Task SendAllAsync(Socket socket, ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        int offset = 0;
        while (offset < data.Length)
        {
            int sent = await socket.SendAsync(data[offset..], SocketFlags.None, ct).ConfigureAwait(false);
            if (sent <= 0)
            {
                throw new IOException("Socket closed while writing USB/IP reply.");
            }

            offset += sent;
        }
    }

    private static async Task<bool> ReceiveExactAsync(Socket socket, Memory<byte> buffer, CancellationToken ct)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int read = await socket.ReceiveAsync(buffer[offset..], SocketFlags.None, ct).ConfigureAwait(false);
            if (read == 0)
            {
                return false;
            }

            offset += read;
        }
        return true;
    }
}
