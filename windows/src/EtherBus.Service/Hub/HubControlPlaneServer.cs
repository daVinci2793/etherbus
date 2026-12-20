using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using EtherBus.Core;
using EtherBus.Service.Observability;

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
/// and `UsbIpBackend.cs` verbatim (`PAIR` with 5-attempt lockout, `VERIFY`, `UNPAIR`, `LIST`
/// with lowercase `busid`, and Phase 2 authenticated `METRICS`).
/// </summary>
public sealed class HubControlPlaneServer(
    ILogger<HubControlPlaneServer> logger,
    HubIdentityStore identityStore,
    HubConfiguration config,
    Func<IReadOnlyList<HubExportedDeviceSummary>> listExportedDevices,
    TimeProvider? timeProvider = null,
    int port = HubControlPlaneServer.ControlPort,
    EtherBusTelemetry? telemetry = null,
    Func<RemoteHostMetricsSummary>? getMetricsSummary = null,
    int maxConcurrentClients = HubControlPlaneServer.DefaultMaxConcurrentClients,
    IGamepadLeaseCoordinator? gamepadLeaseCoordinator = null)
{
    public const int ControlPort = RemoteControlClient.TlsPort;
    public const int DefaultMaxConcurrentClients = 32;
    private const int MaxLineBytes = 8192;

    private static readonly JsonSerializerOptions MetricsJsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly ILogger<HubControlPlaneServer> _logger = logger;
    private readonly HubIdentityStore _identityStore = identityStore;
    private readonly HubConfiguration _config = config;
    private readonly Func<IReadOnlyList<HubExportedDeviceSummary>> _listExportedDevices = listExportedDevices;
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private readonly Lock _pairingGate = new();
    private readonly int _port = port;
    private readonly int _maxConcurrentClients = Math.Max(1, maxConcurrentClients);
    private readonly EtherBusTelemetry? _telemetry = telemetry;
    private readonly Func<RemoteHostMetricsSummary>? _getMetricsSummary = getMetricsSummary;
    private readonly IGamepadLeaseCoordinator? _gamepadLeaseCoordinator = gamepadLeaseCoordinator;
    private readonly LogRateLimiter _capLogLimiter = new();
    private readonly LogRateLimiter _sourceLogLimiter = new();
    private readonly PeerSourceRules _sourceRules = PeerSourceRules.FromConfig(config.AllowedClientCidrs);
    private HubPairingCode? _activePairingCode;

    public int BoundPort { get; private set; }

    private bool AdmitSource(TcpClient client)
    {
        var remote = (client.Client.RemoteEndPoint as IPEndPoint)?.Address;
        var verdict = _sourceRules.Evaluate(remote);
        if (verdict == PeerSourceVerdict.Allowed)
        {
            return true;
        }

        if (_sourceLogLimiter.TryAcquire(verdict.ToString(), GetMonotonicMs(), out long suppressed))
        {
            string remoteText = remote?.ToString() ?? "unknown";
            if (verdict == PeerSourceVerdict.Denied)
            {
                EtherBusLog.HubControlSourceRejected(_logger, remoteText, suppressed);
            }
            else
            {
                EtherBusLog.HubControlSourceOutsidePrivateRanges(_logger, remoteText, suppressed);
            }
        }

        return verdict != PeerSourceVerdict.Denied;
    }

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
        EtherBusLog.HubPairingCodeGenerated(_logger, ttlSeconds, HubPairingCode.MaxFailedAttempts);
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
                if (_logger.IsEnabled(LogLevel.Information))
                {
                    string endpoint = listener.LocalEndpoint?.ToString() ?? string.Empty;
                    EtherBusLog.HubControlPlaneListening(_logger, endpoint);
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
                l.Stop();
            }
        }
    }

    private async Task AcceptLoopAsync(
        TcpListener listener,
        SemaphoreSlim clientPermits,
        Lock tasksGate,
        HashSet<Task> activeClients,
        CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient? client = null;
            try
            {
                client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                if (!AdmitSource(client))
                {
                    client.Dispose();
                    continue;
                }

                if (!clientPermits.Wait(0))
                {
                    string remoteIp = (client.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString() ?? "unknown";
                    client.Dispose();
                    if (_capLogLimiter.TryAcquire("cap", GetMonotonicMs(), out long suppressed))
                    {
                        EtherBusLog.HubControlClientCapReached(_logger, remoteIp, _maxConcurrentClients, suppressed);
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
                EtherBusLog.HubControlPlaneAcceptError(_logger, ex);
                await Task.Delay(TimeSpan.FromMilliseconds(250), ct).ConfigureAwait(false);
            }
        }
    }

    private async Task HandleClientWithPermitAsync(
        TcpClient client,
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
            EtherBusLog.HubControlPlaneAcceptError(_logger, ex);
        }
        finally
        {
            clientPermits.Release();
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
                EtherBusLog.HubControlConnectionTimedOut(_logger, remoteIp);
            }
            catch (Exception ex) when (ex is IOException or SocketException or AuthenticationException)
            {
                EtherBusLog.HubControlConnectionClosed(_logger, ex, remoteIp);
            }
        }
    }

    internal string DispatchCommandLine(string line, string remoteIp)
    {
        string trimmed = line.Trim();
        string initialVerb = ExtractSafeControlVerb(trimmed);
        using var span = _telemetry?.StartControlTlsRpc(initialVerb, ActivityKind.Server);
        HubPairedClientSummary? authenticatedClient = null;

        if (trimmed.StartsWith("AUTH ", StringComparison.Ordinal))
        {
            string rest = trimmed["AUTH ".Length..];
            int spaceIdx = rest.IndexOf(' ');
            if (spaceIdx <= 0)
            {
                _telemetry?.RecordControlTlsRequest("inbound", "unauthorized");
                span?.SetTag("etherbus.outcome", "unauthorized");
                span?.SetStatus(ActivityStatusCode.Error, "UNAUTHORIZED");
                EtherBusEventSource.Log.SecurityRejection("tls-control-server", "malformed_auth");
                return JsonSerializer.Serialize(new { status = "UNAUTHORIZED" });
            }

            string token = rest[..spaceIdx];
            authenticatedClient = _identityStore.AuthenticateToken(token);
            if (authenticatedClient is null)
            {
                if (_identityStore.PeersStateError is not null)
                {
                    // A damaged peers file is a host fault. UNAUTHORIZED would make clients discard a valid token.
                    _telemetry?.RecordControlTlsRequest("inbound", "error");
                    span?.SetTag("etherbus.outcome", "error");
                    span?.SetStatus(ActivityStatusCode.Error, "HUB_STATE_ERROR");
                    return JsonSerializer.Serialize(new { status = "HUB_STATE_ERROR", message = "Hub pairing state is unavailable." });
                }

                _telemetry?.RecordControlTlsRequest("inbound", "unauthorized");
                span?.SetTag("etherbus.outcome", "unauthorized");
                span?.SetStatus(ActivityStatusCode.Error, "UNAUTHORIZED");
                EtherBusEventSource.Log.SecurityRejection("tls-control-server", "invalid_token");
                EtherBusLog.HubControlUnauthorizedRequest(_logger, remoteIp);
                return JsonSerializer.Serialize(new { status = "UNAUTHORIZED" });
            }

            trimmed = rest[(spaceIdx + 1)..].Trim();
        }

        if (trimmed.StartsWith("PAIR ", StringComparison.Ordinal))
        {
            string pairResp = HandlePair(trimmed["PAIR ".Length..].Trim(), remoteIp);
            bool pairOk = pairResp.Contains("\"OK\"", StringComparison.Ordinal);
            _telemetry?.RecordControlTlsRequest("inbound", pairOk ? "ok" : "unauthorized");
            span?.SetTag("etherbus.outcome", pairOk ? "ok" : "unauthorized");
            if (!pairOk)
            {
                span?.SetStatus(ActivityStatusCode.Error, "PAIR_DENIED");
                EtherBusEventSource.Log.SecurityRejection("tls-control-server", "pair_denied");
            }
            return pairResp;
        }

        if (authenticatedClient is null)
        {
            _telemetry?.RecordControlTlsRequest("inbound", "unauthorized");
            span?.SetTag("etherbus.outcome", "unauthorized");
            span?.SetStatus(ActivityStatusCode.Error, "UNAUTHORIZED");
            EtherBusEventSource.Log.SecurityRejection("tls-control-server", "missing_auth");
            EtherBusLog.HubControlUnauthenticatedCommand(_logger, remoteIp);
            return JsonSerializer.Serialize(new { status = "UNAUTHORIZED" });
        }

        if (string.Equals(trimmed, "VERIFY", StringComparison.Ordinal))
        {
            _telemetry?.RecordControlTlsRequest("inbound", "ok");
            span?.SetTag("etherbus.outcome", "ok");
            return JsonSerializer.Serialize(new
            {
                status = "OK",
                role = _config.Role.ToString().ToLowerInvariant(),
                maxBoundDevices = _config.MaxBoundDevices
            });
        }

        if (string.Equals(trimmed, "UNPAIR", StringComparison.Ordinal))
        {
            var revoked = _identityStore.TryRevokeClient(authenticatedClient.ClientId);
            if (!revoked.IsSuccess)
            {
                _telemetry?.RecordControlTlsRequest("inbound", "error");
                span?.SetTag("etherbus.outcome", "error");
                span?.SetStatus(ActivityStatusCode.Error, revoked.ErrorCode);
                return JsonSerializer.Serialize(new { status = "ERROR", message = revoked.ErrorMessage });
            }

            _gamepadLeaseCoordinator?.RevokePeer(authenticatedClient.ClientId);
            _telemetry?.RecordControlTlsRequest("inbound", "ok");
            span?.SetTag("etherbus.outcome", "ok");
            EtherBusLog.HubControlPeerUnpaired(_logger, authenticatedClient.Name, authenticatedClient.ClientId, remoteIp);
            return JsonSerializer.Serialize(new { status = "OK" });
        }

        if (trimmed.StartsWith("SET_GAMEPAD_SLOTS ", StringComparison.Ordinal))
        {
            if (_gamepadLeaseCoordinator is null)
            {
                _telemetry?.RecordControlTlsRequest("inbound", "error");
                span?.SetTag("etherbus.outcome", "error");
                return JsonSerializer.Serialize(new { status = "UNSUPPORTED_COMMAND", message = "Gamepad sender is not active on this node." });
            }

            string payload = trimmed["SET_GAMEPAD_SLOTS ".Length..].Trim();
            var applied = _gamepadLeaseCoordinator.ApplySetGamepadSlots(
                authenticatedClient.ClientId,
                remoteIp,
                payload,
                _identityStore.IsClientAuthorized);

            if (!applied.IsSuccess)
            {
                _telemetry?.RecordControlTlsRequest("inbound", "error");
                span?.SetTag("etherbus.outcome", "error");
                span?.SetStatus(ActivityStatusCode.Error, applied.ErrorCode);
                return JsonSerializer.Serialize(new { status = applied.ErrorCode, message = applied.ErrorMessage });
            }

            _telemetry?.RecordControlTlsRequest("inbound", "ok");
            span?.SetTag("etherbus.outcome", "ok");
            return JsonSerializer.Serialize(new
            {
                status = "OK",
                action = applied.Value.ToString().ToUpperInvariant()
            });
        }

        if (string.Equals(trimmed, "LIST", StringComparison.Ordinal))
        {
            _telemetry?.RecordControlTlsRequest("inbound", "ok");
            span?.SetTag("etherbus.outcome", "ok");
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

            var gamepads = (_gamepadLeaseCoordinator?.GetDetectedGamepads() ?? [])
                .Select(g =>
                {
                    string[] parts = g.HardwareId.Split(':');
                    return new
                    {
                        deviceKey = g.DeviceKey,
                        vid = parts.Length == 2 ? parts[0] : string.Empty,
                        pid = parts.Length == 2 ? parts[1] : string.Empty,
                        hardwareId = g.HardwareId,
                        name = g.Name,
                        serial = g.SerialNumber,
                        transport = g.Transport,
                        supportsRumble = g.SupportsRumble,
                        usbBusId = g.UsbBusId
                    };
                })
                .ToArray();

            return JsonSerializer.Serialize(new { status = "OK", devices = exported, gamepads });
        }

        if (string.Equals(trimmed, "METRICS", StringComparison.Ordinal))
        {
            _telemetry?.RecordControlTlsRequest("inbound", "ok");
            span?.SetTag("etherbus.outcome", "ok");
            var summary = _getMetricsSummary is not null
                ? _getMetricsSummary()
                : new RemoteHostMetricsSummary(
                    Status: "OK",
                    Platform: OperatingSystem.IsLinux() ? "linux" : "windows",
                    UptimeSeconds: 0,
                    ActiveSessions: 0,
                    ExportedDevices: _listExportedDevices().Count(d =>
                        string.Equals(d.PolicyOutcome, nameof(HubPolicyOutcome.Allowed), StringComparison.Ordinal)));
            return JsonSerializer.Serialize(summary, MetricsJsonOptions);
        }

        _telemetry?.RecordControlTlsRequest("inbound", "error");
        span?.SetTag("etherbus.outcome", "error");
        span?.SetStatus(ActivityStatusCode.Error, "UNSUPPORTED_COMMAND");
        return JsonSerializer.Serialize(new { status = "UNSUPPORTED_COMMAND", message = "Unsupported hub control command." });
    }

    private static string ExtractSafeControlVerb(string trimmed)
    {
        string body = trimmed;
        if (body.StartsWith("AUTH ", StringComparison.Ordinal))
        {
            string rest = body["AUTH ".Length..];
            int spaceIdx = rest.IndexOf(' ');
            if (spaceIdx <= 0)
            {
                return "AUTH";
            }
            body = rest[(spaceIdx + 1)..].Trim();
        }

        if (body.StartsWith("PAIR ", StringComparison.Ordinal))
        {
            return "PAIR";
        }

        if (body.StartsWith("SET_GAMEPAD_SLOTS ", StringComparison.Ordinal))
        {
            return "SET_GAMEPAD_SLOTS";
        }

        return body is "VERIFY" or "UNPAIR" or "LIST" or "METRICS" ? body : "OTHER";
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
                EtherBusLog.HubControlPairRejected(_logger, remoteIp, verification.Outcome);
                return JsonSerializer.Serialize(new
                {
                    status = verification.Outcome == PairingVerificationOutcome.LockedOut ? "LOCKED_OUT" : "DENIED",
                    message = "Invalid, expired, or locked pairing code."
                });
            }

            var enrolled = _identityStore.TryEnrollClient(name);
            if (!enrolled.IsSuccess)
            {
                return JsonSerializer.Serialize(new { status = "ERROR", message = enrolled.ErrorMessage });
            }

            var (client, token) = enrolled.Value;
            EtherBusLog.HubControlPeerPaired(_logger, client.Name, client.ClientId, remoteIp);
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
