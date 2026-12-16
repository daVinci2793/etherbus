using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using EtherBus.Core;

namespace EtherBus.Service.Hub;

/// <summary>
/// Linux USB/IP v1.1.1 (`0x0111`) handshake listener (`OP_REQ_DEVLIST` / `OP_REQ_IMPORT`)
/// bound strictly to configured non-wildcard IPv4 addresses, configuring bounded TCP keepalives
/// before handing off accepted sockets to mainline kernel `usbip-host` via `usbip_sockfd`.
/// </summary>
public sealed class LinuxUsbIpHostListener(
    ILogger<LinuxUsbIpHostListener> logger,
    HubConfiguration config,
    Func<IReadOnlyList<UsbIpDeviceWireDescriptor>> listExportableDevices,
    Func<string, string, Socket, CancellationToken, Task<Result<UsbIpDeviceWireDescriptor>>> importDeviceAsync,
    int port = LinuxUsbIpHostListener.UsbIpPort)
{
    public const int UsbIpPort = 3240;
    public const ushort ProtocolVersion = 0x0111;
    public const ushort OpReqDevList = 0x8005;
    public const ushort OpRepDevList = 0x0005;
    public const ushort OpReqImport = 0x8003;
    public const ushort OpRepImport = 0x0003;
    internal const int WireDescriptorBytes = 312;

    private readonly ILogger<LinuxUsbIpHostListener> _logger = logger;
    private readonly Func<IReadOnlyList<UsbIpDeviceWireDescriptor>> _listExportableDevices = listExportableDevices;
    private readonly Func<string, string, Socket, CancellationToken, Task<Result<UsbIpDeviceWireDescriptor>>> _importDeviceAsync = importDeviceAsync;
    private readonly HubConfiguration _config = config;
    private readonly int _port = port;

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
                listeners.Add(listener);
                _logger.LogInformation("USB/IP host data plane listening on {Endpoint} (trusted LAN/WireGuard boundary).", listener.LocalEndPoint);
            }

            if (listeners.Count == 0)
            {
                return;
            }

            await Task.WhenAll(listeners.Select(l => AcceptLoopAsync(l, ct))).ConfigureAwait(false);
        }
        finally
        {
            foreach (var l in listeners)
            {
                l.Dispose();
            }
        }
    }

    private async Task AcceptLoopAsync(Socket listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            Socket? client = null;
            try
            {
                client = await listener.AcceptAsync(ct).ConfigureAwait(false);
                _ = HandleClientAsync(client, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                client?.Dispose();
                break;
            }
            catch (Exception ex)
            {
                client?.Dispose();
                _logger.LogWarning(ex, "USB/IP accept loop error; backing off briefly.");
                await Task.Delay(TimeSpan.FromMilliseconds(250), ct).ConfigureAwait(false);
            }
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
                _logger.LogWarning("Rejected USB/IP client {RemoteIp}: unsupported protocol version 0x{Version:X4}.", remoteIp, version);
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
                    _logger.LogWarning("Rejected USB/IP client {RemoteIp}: unknown opcode 0x{OpCode:X4}.", remoteIp, opCode);
                    break;
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            _logger.LogDebug("USB/IP handshake timed out for {RemoteIp}.", remoteIp);
        }
        catch (Exception ex) when (ex is SocketException or IOException)
        {
            _logger.LogDebug(ex, "USB/IP handshake error for {RemoteIp}.", remoteIp);
        }
        finally
        {
            client.Dispose();
        }
    }

    private async Task HandleImportAsync(Socket client, string remoteIp, CancellationToken ct)
    {
        byte[] busIdBytes = new byte[32];
        if (!await ReceiveExactAsync(client, busIdBytes, ct).ConfigureAwait(false))
        {
            return;
        }

        int zeroIndex = Array.IndexOf(busIdBytes, (byte)0);
        string busId = Encoding.ASCII.GetString(busIdBytes, 0, zeroIndex >= 0 ? zeroIndex : busIdBytes.Length).Trim();

        ApplyKernelKeepAlives(client, _config);

        var imported = await _importDeviceAsync(busId, remoteIp, client, ct).ConfigureAwait(false);
        if (!imported.IsSuccess)
        {
            _logger.LogInformation("Denied USB/IP import of '{BusId}' for {RemoteIp} ({Code}): {Message}",
                busId, remoteIp, imported.ErrorCode, imported.ErrorMessage);
            await SendImportErrorAsync(client, ct).ConfigureAwait(false);
            return;
        }

        _logger.LogInformation("Handed USB/IP device '{BusId}' to kernel usbip-host for {RemoteIp}.", busId, remoteIp);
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
