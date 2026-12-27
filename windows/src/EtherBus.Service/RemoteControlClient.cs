using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using EtherBus.Core;
using EtherBus.Service.Observability;

namespace EtherBus.Service;

public sealed partial class RemoteControlClient(ControlCredentialStore credentials, EtherBusTelemetry? telemetry = null)
{
    public const int TlsPort = 3246;
    internal int Port { get; init; } = TlsPort;
    internal TimeSpan RequestTimeout { get; init; } = Timeout;
    internal ControlCredentialStore Credentials => credentials;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    internal static bool IsFingerprint(string? value) =>
        value is not null && FingerprintRegex().IsMatch(value);

    public async Task<Result<ControlIdentity>> InspectAsync(string host, CancellationToken ct)
    {
        var result = await ExchangeAsync(host, null, null, null, ct).ConfigureAwait(false);
        return result.IsSuccess
            ? Result<ControlIdentity>.Ok(new(result.Value!.Fingerprint))
            : Result<ControlIdentity>.Fail(result.ErrorCode, result.ErrorMessage);
    }

    public async Task<Result<PairedHost>> PairAsync(PairHostPayload payload, CancellationToken ct)
    {
        if (!IsFingerprint(payload.Fingerprint) || !PairingCodeRegex().IsMatch(payload.Code ?? ""))
        {
            return Result<PairedHost>.Fail("PAIRING_INPUT", "Confirm the displayed fingerprint and enter the six-digit host pairing code.");
        }

        var existing = credentials.Find(payload.Host.Trim(), payload.Fingerprint);
        string prefix = existing.IsSuccess ? $"AUTH {existing.Value!.Token} " : "";
        var result = await ExchangeAsync(payload.Host, payload.Fingerprint, _ =>
            prefix + "PAIR " + JsonSerializer.Serialize(new { code = payload.Code, name = Environment.MachineName }),
            null, ct).ConfigureAwait(false);
        if (!result.IsSuccess)
        {
            return Result<PairedHost>.Fail(result.ErrorCode, result.ErrorMessage);
        }

        try
        {
            var body = result.Value!.Body;
            string token = body.GetProperty("token").GetString()!;
            string clientId = body.GetProperty("clientId").GetString()!;
            if (!PairingTokenRegex().IsMatch(token) || !Guid.TryParse(clientId, out _) ||
                !string.Equals(body.GetProperty("serverId").GetString(), result.Value.Fingerprint, StringComparison.OrdinalIgnoreCase))
            {
                throw new JsonException();
            }

            var saved = credentials.Save(new(result.Value.Fingerprint, clientId, token, [], DateTimeOffset.UtcNow), payload.Host.Trim());
            return saved.IsSuccess ? saved : Result<PairedHost>.Fail(saved.ErrorCode,
                "Pairing succeeded on the host, but local saving failed. Revoke this PC on the host before retrying.");
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or ArgumentException)
        {
            return Result<PairedHost>.Fail("CONTROL_PROTOCOL", "Host returned an invalid pairing response.");
        }
    }

    public async Task<Result<RemoteHostMetricsSummary>> QueryMetricsAsync(string host, CancellationToken ct)
    {
        var response = await SendReadOnlyAsync(host, _ => "METRICS", ct).ConfigureAwait(false);
        if (!response.IsSuccess)
        {
            if (string.Equals(response.ErrorCode, "UNSUPPORTED_COMMAND", StringComparison.Ordinal))
            {
                return Result<RemoteHostMetricsSummary>.Fail(
                    "REMOTE_METRICS_UNSUPPORTED",
                    "Remote host does not support authenticated METRICS inspection yet.");
            }

            return Result<RemoteHostMetricsSummary>.Fail(response.ErrorCode, response.ErrorMessage);
        }

        try
        {
            var summary = JsonSerializer.Deserialize<RemoteHostMetricsSummary>(response.Value.GetRawText(), IpcFraming.JsonOptions);
            if (summary is null ||
                string.IsNullOrWhiteSpace(summary.Platform) ||
                summary.UptimeSeconds < 0 ||
                summary.ActiveSessions < 0 ||
                summary.ExportedDevices < 0)
            {
                return Result<RemoteHostMetricsSummary>.Fail("CONTROL_PROTOCOL", "Remote host returned an invalid or incomplete metrics payload.");
            }

            return Result<RemoteHostMetricsSummary>.Ok(summary);
        }
        catch (JsonException)
        {
            return Result<RemoteHostMetricsSummary>.Fail("CONTROL_PROTOCOL", "Remote host returned malformed metrics JSON.");
        }
    }

    /// <summary>
    /// Side-effect-free migration preflight: connects to <paramref name="newHost"/>, pins the exact
    /// expected TLS fingerprint, and authenticates with <paramref name="expectedToken"/> via VERIFY
    /// on the same TLS connection without mutating local credentials on success or failure.
    /// </summary>
    internal async Task<Result<bool>> VerifyMigrationTargetAsync(
        string newHost,
        string expectedFingerprint,
        string expectedToken,
        CancellationToken ct)
    {
        if (!IsFingerprint(expectedFingerprint) || !PairingTokenRegex().IsMatch(expectedToken))
        {
            return Result<bool>.Fail("PAIRING_INPUT", "Invalid fingerprint or credential token.");
        }

        var result = await ExchangeAsync(
            newHost,
            expectedFingerprint,
            _ => $"AUTH {expectedToken} VERIFY",
            store: null,
            ct,
            allowCredentialMutation: false).ConfigureAwait(false);
        return result.IsSuccess
            ? Result<bool>.Ok(true)
            : Result<bool>.Fail(result.ErrorCode, result.ErrorMessage);
    }

    public Task<Result<JsonElement>> SendAsync(string host, Func<string, string> command, CancellationToken ct) =>
        SendInternalAsync(host, command, allowCredentialMutation: true, ct);

    private Task<Result<JsonElement>> SendReadOnlyAsync(string host, Func<string, string> command, CancellationToken ct) =>
        SendInternalAsync(host, command, allowCredentialMutation: false, ct);

    private async Task<Result<JsonElement>> SendInternalAsync(
        string host,
        Func<string, string> command,
        bool allowCredentialMutation,
        CancellationToken ct)
    {
        using var span = telemetry?.StartControlTlsRpc("RPC", ActivityKind.Client);
        var result = await ExchangeAsync(host, null, command, credentials, ct, allowCredentialMutation).ConfigureAwait(false);
        string outcome = result.IsSuccess
            ? "ok"
            : result.ErrorCode switch
            {
                "UNAUTHORIZED" => "unauthorized",
                "HOST_IDENTITY_CHANGED" => "identity_changed",
                "CONTROL_TIMEOUT" => "timeout",
                _ => "error"
            };
        telemetry?.RecordControlTlsRequest("outbound", outcome);
        span?.SetTag("etherbus.outcome", outcome);
        if (!result.IsSuccess)
        {
            span?.SetStatus(ActivityStatusCode.Error, result.ErrorCode);
            if (result.ErrorCode is "UNAUTHORIZED" or "HOST_IDENTITY_CHANGED")
            {
                EtherBusEventSource.Log.SecurityRejection("tls-control-client", result.ErrorCode);
            }
        }
        return result.IsSuccess ? Result<JsonElement>.Ok(result.Value!.Body) :
            Result<JsonElement>.Fail(result.ErrorCode, result.ErrorMessage);
    }

    public async Task<Result<IReadOnlyList<PairedHost>>> VerifyPairedHostsAsync(CancellationToken ct)
    {
        var listed = credentials.List();
        if (!listed.IsSuccess || listed.Value!.Count == 0)
        {
            return listed;
        }

        using var gate = new SemaphoreSlim(4, 4);
        await Task.WhenAll(listed.Value.Select(async paired =>
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                foreach (string alias in paired.Hosts)
                {
                    using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    probeCts.CancelAfter(TimeSpan.FromMilliseconds(1500));
                    var probe = await SendAsync(alias, _ => "VERIFY", probeCts.Token).ConfigureAwait(false);
                    if (probe.IsSuccess || probe.ErrorCode is not ("CONTROL_TIMEOUT" or "CONTROL_UNAVAILABLE"))
                    {
                        break;
                    }
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // Offline or slow host retains its local pairing safely.
            }
            finally
            {
                gate.Release();
            }
        })).ConfigureAwait(false);

        return credentials.List();
    }

    public async Task<Result<bool>> ForgetAsync(ForgetHostPayload payload, CancellationToken ct)
    {
        if (!payload.LocalOnly)
        {
            var revoked = await SendAsync(payload.Host, _ => "UNPAIR", ct).ConfigureAwait(false);
            if (!revoked.IsSuccess && revoked.ErrorCode is not ("UNAUTHORIZED" or "NOT_PAIRED"))
            {
                return Result<bool>.Fail(revoked.ErrorCode, revoked.ErrorMessage);
            }
        }
        return credentials.Forget(payload.Host.Trim());
    }

    private sealed record Exchange(string Fingerprint, JsonElement Body)
    {
        public override string ToString() => "Control exchange [private]";
    }

    private async Task<Result<Exchange>> ExchangeAsync(
        string host,
        string? pin,
        Func<string, string>? command,
        ControlCredentialStore? store,
        CancellationToken ct,
        bool allowCredentialMutation = true)
    {
        var validated = DeviceLifecycleEngine.ValidateHostAddress(host);
        if (!validated.IsSuccess)
        {
            return Result<Exchange>.Fail(validated.ErrorCode, validated.ErrorMessage);
        }

        host = validated.Value!;
        string? fingerprint = null;
        ControlCredential? credential = null;
        Result<ControlCredential>? authorization = null;
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(RequestTimeout);
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(host, Port, deadline.Token).ConfigureAwait(false);
            await using var tls = new SslStream(tcp.GetStream(), leaveInnerStreamOpen: false);
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = host,
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                AllowRenegotiation = false,
                AllowTlsResume = false,
                RemoteCertificateValidationCallback = (_, certificate, _, _) =>
                {
                    if (certificate is null)
                    {
                        return false;
                    }

                    fingerprint = Convert.ToHexStringLower(SHA256.HashData(certificate.GetRawCertData()));
                    if (pin is not null)
                    {
                        return string.Equals(pin, fingerprint, StringComparison.OrdinalIgnoreCase);
                    }

                    if (store is null)
                    {
                        return command is null; // Inspection sends no application data.
                    }

                    var found = store.Find(host, fingerprint);
                    authorization = found;
                    credential = found.Value;
                    return found.IsSuccess;
                }
            }, deadline.Token).ConfigureAwait(false);

            if (command is null)
            {
                return Result<Exchange>.Ok(new(fingerprint!, default));
            }

            string localAddress = ((IPEndPoint)tcp.Client.LocalEndPoint!).Address.ToString();
            string line = command(localAddress);
            if (credential is not null)
            {
                line = $"AUTH {credential.Token} {line}";
            }

            if (line.Contains('\n') || line.Contains('\r') || Encoding.UTF8.GetByteCount(line) > 8192)
            {
                return Result<Exchange>.Fail("CONTROL_BOUNDS", "Control request exceeds protocol limits.");
            }

            await tls.WriteAsync(Encoding.UTF8.GetBytes(line + "\n"), deadline.Token).ConfigureAwait(false);
            await tls.FlushAsync(deadline.Token).ConfigureAwait(false);
            var bytes = new List<byte>();
            byte[] next = new byte[1];
            while (await tls.ReadAsync(next, deadline.Token).ConfigureAwait(false) != 0 && next[0] != '\n')
            {
                if (bytes.Count == 8192)
                {
                    return Result<Exchange>.Fail("CONTROL_BOUNDS", "Control response exceeds protocol limits.");
                }

                bytes.Add(next[0]);
            }
            using var document = JsonDocument.Parse(bytes.ToArray());
            var body = document.RootElement;
            string? status = body.TryGetProperty("status", out var statusProp) && statusProp.ValueKind == JsonValueKind.String
                ? statusProp.GetString()
                : body.TryGetProperty("devices", out var devicesProp) && devicesProp.ValueKind == JsonValueKind.Array
                    ? "OK"
                    : null;
            if (status != "OK")
            {
                if (allowCredentialMutation && status == "UNAUTHORIZED" && credential is not null)
                {
                    credentials.ForgetIfTokenMatches(credential.Fingerprint, credential.Token);
                }

                string? wireMessage = body.TryGetProperty("message", out var msgProp) && msgProp.ValueKind == JsonValueKind.String
                    ? msgProp.GetString()
                    : null;
                bool isUnsupported = string.Equals(status, "UNSUPPORTED_COMMAND", StringComparison.Ordinal) ||
                    (string.Equals(status, "ERROR", StringComparison.Ordinal) &&
                     string.Equals(wireMessage, "Unknown command", StringComparison.OrdinalIgnoreCase));

                if (status == "UNAUTHORIZED")
                {
                    return Result<Exchange>.Fail("UNAUTHORIZED", "Pairing was revoked or is missing. Pair this PC again.");
                }

                if (string.Equals(status, "HUB_STATE_ERROR", StringComparison.Ordinal))
                {
                    return Result<Exchange>.Fail("HUB_STATE_ERROR", "The remote hub could not read its pairing state. The pairing on this PC is kept.");
                }

                if (isUnsupported)
                {
                    return Result<Exchange>.Fail("UNSUPPORTED_COMMAND", "Remote host does not support this control command.");
                }

                if (string.Equals(status, "LEASE_BUSY", StringComparison.Ordinal))
                {
                    return Result<Exchange>.Fail(
                        "LEASE_BUSY",
                        wireMessage ?? "Another paired host currently holds an active gamepad lease on this hub.");
                }

                return Result<Exchange>.Fail("CONTROL_DENIED",
                    "Host rejected the request. Check pairing, export permissions and gamepad lease ownership on the remote host.");
            }
            if (allowCredentialMutation && credential is not null && !credential.Hosts.Contains(host, StringComparer.OrdinalIgnoreCase))
            {
                var saved = credentials.TryAddHostAlias(credential.Fingerprint, credential.Token, host);
                if (!saved.IsSuccess)
                {
                    return Result<Exchange>.Fail(saved.ErrorCode, saved.ErrorMessage);
                }
            }
            return Result<Exchange>.Ok(new(fingerprint!, body.Clone()));
        }
        catch (AuthenticationException)
        {
            if (authorization is { IsSuccess: false } rejected)
            {
                return Result<Exchange>.Fail(rejected.ErrorCode, rejected.ErrorMessage);
            }

            return Result<Exchange>.Fail(pin is null ? "CONTROL_TLS" : "HOST_IDENTITY_CHANGED",
                pin is null ? "TLS authentication failed." : "Host identity changed. Inspect and compare its fingerprint again.");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return Result<Exchange>.Fail("CONTROL_TIMEOUT", "TLS control request timed out.");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is IOException or SocketException or JsonException or InvalidOperationException or KeyNotFoundException)
        {
            return Result<Exchange>.Fail("CONTROL_UNAVAILABLE", "TLS control is unavailable or returned an invalid response. Start or update EtherBus on the remote host.");
        }
    }

    [GeneratedRegex("^[0-9a-fA-F]{64}$")]
    private static partial Regex FingerprintRegex();

    [GeneratedRegex("^[0-9]{6}$")]
    private static partial Regex PairingCodeRegex();

    [GeneratedRegex("^[0-9a-f]{32}$")]
    private static partial Regex PairingTokenRegex();
}
