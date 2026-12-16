using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using EtherBus.Core;

namespace EtherBus.Service;

/// <summary>
/// Cross-platform LAN USB/IP host discovery combining fast UDP 3241 broadcast probes
/// (wire-compatible with Android servers) and bounded parallel TCP 3240/3241 /24 subnet checks.
/// </summary>
public sealed class LanHostDiscovery(ILogger<LanHostDiscovery> logger)
{
    private const int DiscoveryPort = 3241;
    private const int UsbipPort = 3240;
    private const string ProbeMessage = "USBANYWHERE_DISCOVER";
    private const int MaxTcpConcurrency = 64;

    private readonly ILogger<LanHostDiscovery> _logger = logger;

    public async Task<ScanLanResult> ScanAsync(CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var discovered = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var udpTask = ProbeUdpBroadcastAsync(TimeSpan.FromMilliseconds(750), ct);
        var tcpTask = ProbeLocalSubnetsTcpAsync(ct);

        var udpHosts = await udpTask.ConfigureAwait(false);
        foreach (string ip in udpHosts)
        {
            discovered.Add(ip);
        }

        var tcpHosts = await tcpTask.ConfigureAwait(false);
        foreach (string ip in tcpHosts)
        {
            discovered.Add(ip);
        }

        sw.Stop();
        var ordered = discovered.OrderBy(ip => ip, StringComparer.OrdinalIgnoreCase).ToList();
        _logger.LogInformation("LAN scan completed in {ElapsedMs:F0} ms; found {Count} host(s).", sw.Elapsed.TotalMilliseconds, ordered.Count);
        return new ScanLanResult(ordered, sw.Elapsed.TotalMilliseconds);
    }

    private static async Task<IReadOnlyList<string>> ProbeUdpBroadcastAsync(TimeSpan timeout, CancellationToken ct)
    {
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var udp = new UdpClient { EnableBroadcast = true };
            byte[] payload = Encoding.UTF8.GetBytes(ProbeMessage);
            await udp.SendAsync(payload, payload.Length, new IPEndPoint(IPAddress.Broadcast, DiscoveryPort)).ConfigureAwait(false);

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeout);
            while (!cts.IsCancellationRequested)
            {
                var recv = await udp.ReceiveAsync(cts.Token).ConfigureAwait(false);
                string text = Encoding.UTF8.GetString(recv.Buffer);
                if (text.StartsWith("USBANYWHERE_SERVER:", StringComparison.OrdinalIgnoreCase) ||
                    text.StartsWith("ETHERBUS_SERVER:", StringComparison.OrdinalIgnoreCase))
                {
                    found.Add(recv.RemoteEndPoint.Address.ToString());
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Expected at end of discovery window
        }
        catch
        {
            // Ignore socket errors on restricted interfaces
        }

        return [.. found];
    }

    private static async Task<IReadOnlyList<string>> ProbeLocalSubnetsTcpAsync(CancellationToken ct)
    {
        var candidates = new List<string>();
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up ||
                ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
            {
                continue;
            }

            foreach (var addr in ni.GetIPProperties().UnicastAddresses)
            {
                if (addr.Address.AddressFamily != AddressFamily.InterNetwork)
                {
                    continue;
                }

                byte[] bytes = addr.Address.GetAddressBytes();
                if (bytes[0] == 169 && bytes[1] == 254)
                {
                    continue; // skip APIPA
                }

                for (int host = 1; host <= 254; host++)
                {
                    if (host == bytes[3])
                    {
                        continue;
                    }

                    candidates.Add($"{bytes[0]}.{bytes[1]}.{bytes[2]}.{host}");
                }
                break; // one /24 per active NIC
            }
        }

        if (candidates.Count == 0)
        {
            return [];
        }

        using var sem = new SemaphoreSlim(MaxTcpConcurrency, MaxTcpConcurrency);
        var tasks = candidates.Select(ip => ProbeHostTcpAsync(ip, sem, ct)).ToArray();
        string?[] results = await Task.WhenAll(tasks).ConfigureAwait(false);
        return [.. results.Where(ip => ip is not null).Cast<string>()];
    }

    private static async Task<string?> ProbeHostTcpAsync(string ip, SemaphoreSlim sem, CancellationToken ct)
    {
        await sem.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            foreach (int port in new[] { UsbipPort, DiscoveryPort })
            {
                try
                {
                    using var tcp = new TcpClient();
                    using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    cts.CancelAfter(300);
                    await tcp.ConnectAsync(ip, port, cts.Token).ConfigureAwait(false);
                    return ip;
                }
                catch
                {
                    // Try next port
                }
            }
            return null;
        }
        finally
        {
            sem.Release();
        }
    }
}
