using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using EtherBus.Core;

namespace EtherBus.Service.Hub;

public sealed record HubExportedDeviceSummary(
    string BusId,
    string VendorId,
    string ProductId,
    string Description,
    string KernelStatus,
    string? ActiveRemoteIp,
    string PolicyOutcome,
    string? RuleId,
    string ControllerPath = "",
    string PortChain = "");

/// <summary>
/// Exact v2-compatible pinned-TLS TCP 3246 control plane server matching `RemoteControlClient.cs`
/// and `UsbIpBackend.cs` verbatim (`PAIR` with 5-attempt lockout, `VERIFY`, `UNPAIR`, and `LIST`
/// with lowercase `busid`).
/// </summary>
public sealed class HubControlPlaneServer(
    ILogger<HubControlPlaneServer> logger,
    HubIdentityStore identityStore,
    HubConfiguration config,
    Func<IReadOnlyList<HubExportedDeviceSummary>> listExportedDevices,
    TimeProvider? timeProvider = null,
    int port = HubControlPlaneServer.ControlPort)
{
    public const int ControlPort = RemoteControlClient.TlsPort;
    private const int MaxLineBytes = 8192;

    private readonly ILogger<HubControlPlaneServer> _logger = logger;
    private readonly HubIdentityStore _identityStore = identityStore;
    private readonly HubConfiguration _config = config;
    private readonly Func<IReadOnlyList<HubExportedDeviceSummary>> _listExportedDevices = listExportedDevices;
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private readonly Lock _pairingGate = new();
    private readonly int _port = port;
    private HubPairingCode? _activePairingCode;

    public int BoundPort { get; private set; }

    public Result<(string SixDigitCode, string ServerFingerprint, int TtlSeconds)> CreatePairingCode(
        int ttlSeconds = HubPairingCode.DefaultTtlSeconds)
    {
        string code = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");
        long nowMs = GetMonotonicMs();
        var created = HubPairingCodeEngine.CreateFromCode(code, nowMs, ttlSeconds);
        if (!created.IsSuccess)
        {
            return Result<(string, string, int)>.Fail(created.ErrorCode, created.ErrorMessage);
        }

        lock (_pairingGate)
        {
            _activePairingCode = created.Value;
        }

        string fingerprint = _identityStore.GetServerFingerprint();
        _logger.LogInformation("Generated single-use 6-digit hub pairing code (TTL={Ttl}s, MaxAttempts={Max}).",
            ttlSeconds, HubPairingCode.MaxFailedAttempts);
        return Result<(string, string, int)>.Ok((code, fingerprint, ttlSeconds));
    }

    public async Task RunAsync(CancellationToken ct)
    {
        var listeners = new List<TcpListener>();
        try
        {
            foreach (string bindAddress in _config.BindAddresses ?? [])
            {
                var listener = new TcpListener(IPAddress.Parse(bindAddress), _port);
                listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                listener.Start(16);
                BoundPort = ((IPEndPoint)listener.LocalEndpoint).Port;
                listeners.Add(listener);
                _logger.LogInformation("Hub pinned-TLS control plane listening on {Endpoint}.", listener.LocalEndpoint);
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
                l.Stop();
            }
        }
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient? client = null;
            try
            {
                client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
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
                _logger.LogWarning(ex, "Hub control plane accept error; backing off briefly.");
                await Task.Delay(TimeSpan.FromMilliseconds(250), ct).ConfigureAwait(false);
            }
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            string remoteIp = (client.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString() ?? "unknown";
            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(TimeSpan.FromSeconds(10));

                await using var tls = new SslStream(client.GetStream(), leaveInnerStreamOpen: false);
                await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = _identityStore.GetOrCreateServerCertificate(),
                    ClientCertificateRequired = false,
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                    CertificateRevocationCheckMode = X509RevocationMode.NoCheck
                }, deadline.Token).ConfigureAwait(false);

                string? line = await ReadBoundedLineAsync(tls, deadline.Token).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(line))
                {
                    return; // Inspection connection (client disconnected after checking certificate fingerprint).
                }

                string responseJson = DispatchCommandLine(line, remoteIp);
                byte[] payload = Encoding.UTF8.GetBytes(responseJson + "\n");
                await tls.WriteAsync(payload, deadline.Token).ConfigureAwait(false);
                await tls.FlushAsync(deadline.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                _logger.LogDebug("Hub control connection timed out for {RemoteIp}.", remoteIp);
            }
            catch (Exception ex) when (ex is IOException or SocketException or AuthenticationException)
            {
                _logger.LogDebug(ex, "Hub control connection closed for {RemoteIp}.", remoteIp);
            }
        }
    }

    internal string DispatchCommandLine(string line, string remoteIp)
    {
        string trimmed = line.Trim();
        HubPairedClientSummary? authenticatedClient = null;

        if (trimmed.StartsWith("AUTH ", StringComparison.Ordinal))
        {
            string rest = trimmed["AUTH ".Length..];
            int spaceIdx = rest.IndexOf(' ');
            if (spaceIdx <= 0)
            {
                return JsonSerializer.Serialize(new { status = "UNAUTHORIZED" });
            }

            string token = rest[..spaceIdx];
            authenticatedClient = _identityStore.AuthenticateToken(token);
            if (authenticatedClient is null)
            {
                _logger.LogWarning("Rejected unauthorized hub control request from {RemoteIp}.", remoteIp);
                return JsonSerializer.Serialize(new { status = "UNAUTHORIZED" });
            }

            trimmed = rest[(spaceIdx + 1)..].Trim();
        }

        if (trimmed.StartsWith("PAIR ", StringComparison.Ordinal))
        {
            return HandlePair(trimmed["PAIR ".Length..].Trim(), remoteIp);
        }

        if (authenticatedClient is null)
        {
            _logger.LogWarning("Rejected unauthenticated hub control command from {RemoteIp}.", remoteIp);
            return JsonSerializer.Serialize(new { status = "UNAUTHORIZED" });
        }

        if (string.Equals(trimmed, "VERIFY", StringComparison.Ordinal))
        {
            return JsonSerializer.Serialize(new
            {
                status = "OK",
                role = _config.Role.ToString().ToLowerInvariant(),
                maxBoundDevices = _config.MaxBoundDevices
            });
        }

        if (string.Equals(trimmed, "UNPAIR", StringComparison.Ordinal))
        {
            _identityStore.RevokeClient(authenticatedClient.ClientId);
            _logger.LogInformation("Peer {ClientName} ({ClientId}) unpaired from {RemoteIp}.",
                authenticatedClient.Name, authenticatedClient.ClientId, remoteIp);
            return JsonSerializer.Serialize(new { status = "OK" });
        }

        if (string.Equals(trimmed, "LIST", StringComparison.Ordinal))
        {
            var exported = _listExportedDevices()
                .Where(d =>
                    string.Equals(d.PolicyOutcome, nameof(HubPolicyOutcome.Allowed), StringComparison.Ordinal) &&
                    !string.Equals(d.KernelStatus, "Unbound", StringComparison.Ordinal))
                .Select(d => new
                {
                    busid = d.BusId,
                    vid = d.VendorId,
                    pid = d.ProductId,
                    description = d.Description,
                    kernelStatus = d.KernelStatus,
                    activeRemoteIp = d.ActiveRemoteIp
                })
                .ToArray();

            return JsonSerializer.Serialize(new { status = "OK", devices = exported });
        }

        return JsonSerializer.Serialize(new { status = "UNSUPPORTED_COMMAND", message = "Unsupported hub control command." });
    }

    private string HandlePair(string jsonPayload, string remoteIp)
    {
        try
        {
            using var doc = JsonDocument.Parse(jsonPayload);
            string? code = doc.RootElement.TryGetProperty("code", out var c) ? c.GetString() : null;
            string name = doc.RootElement.TryGetProperty("name", out var n) ? n.GetString() ?? "EtherBus-Client" : "EtherBus-Client";

            PairingVerificationResult verification;
            lock (_pairingGate)
            {
                verification = HubPairingCodeEngine.VerifyAttempt(_activePairingCode, code, GetMonotonicMs());
                _activePairingCode = verification.UpdatedCode;
            }

            if (verification.Outcome != PairingVerificationOutcome.Valid)
            {
                _logger.LogWarning("Rejected hub PAIR attempt from {RemoteIp}: {Outcome}.", remoteIp, verification.Outcome);
                return JsonSerializer.Serialize(new
                {
                    status = verification.Outcome == PairingVerificationOutcome.LockedOut ? "LOCKED_OUT" : "DENIED",
                    message = "Invalid, expired, or locked pairing code."
                });
            }

            var (client, token) = _identityStore.EnrollClient(name);
            _logger.LogInformation("Paired new hub control client '{Name}' ({ClientId}) from {RemoteIp}.",
                client.Name, client.ClientId, remoteIp);
            return JsonSerializer.Serialize(new
            {
                status = "OK",
                serverId = _identityStore.GetServerFingerprint(),
                clientId = client.ClientId,
                token
            });
        }
        catch (JsonException)
        {
            return JsonSerializer.Serialize(new { status = "DENIED", message = "Invalid pairing payload." });
        }
    }

    private long GetMonotonicMs() =>
        (long)(_timeProvider.GetTimestamp() * 1000.0 / _timeProvider.TimestampFrequency);

    private static async Task<string?> ReadBoundedLineAsync(Stream stream, CancellationToken ct)
    {
        var bytes = new List<byte>(256);
        byte[] next = new byte[1];
        while (await stream.ReadAsync(next, ct).ConfigureAwait(false) != 0)
        {
            if (next[0] == '\n')
            {
                break;
            }

            if (bytes.Count >= MaxLineBytes)
            {
                throw new IOException("Control request exceeded 8192-byte limit.");
            }

            bytes.Add(next[0]);
        }

        return bytes.Count == 0 ? null : Encoding.UTF8.GetString([.. bytes]);
    }
}
