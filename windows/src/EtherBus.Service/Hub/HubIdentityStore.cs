using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using EtherBus.Core;
using EtherBus.Service.Observability;

namespace EtherBus.Service.Hub;

public sealed record HubPairedClient(
    string ClientId,
    string Name,
    string TokenHash,
    DateTimeOffset PairedAtUtc);

public sealed record HubPairedClientSummary(
    string ClientId,
    string Name,
    DateTimeOffset PairedAtUtc);

/// <summary>
/// Persists the hub's self-signed TLS 1.3 identity certificate and paired 32-hex client token hashes
/// strictly inside `$STATE_DIRECTORY` (`/var/lib/etherbus/`, mode 0600), never under `/etc/etherbus/`.
/// Fails closed if existing certificate or peer state files are corrupted instead of silently overwriting them.
/// </summary>
public sealed class HubIdentityStore : IDisposable
{
    private readonly string _certPath;
    private readonly string _peersPath;
    private readonly string _ownedBusIdsPath;
    private readonly Lock _gate = new();
    private byte[]? _lastPersistedOwnedBusIds;
    private readonly ILogger<HubIdentityStore>? _logger;
    private X509Certificate2? _certificate;
    private List<HubPairedClient> _clients = [];
    private string? _certLoadError;
    private string? _peersLoadError;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    public string? HealthError
    {
        get
        {
            lock (_gate)
            {
                return _certLoadError ?? _peersLoadError;
            }
        }
    }

    public string? PeersStateError
    {
        get
        {
            lock (_gate)
            {
                return _peersLoadError;
            }
        }
    }

    public HubIdentityStore(string stateDirectory, ILogger<HubIdentityStore>? logger = null)
    {
        _logger = logger;
        PrivateStateFile.CreateDirectory(stateDirectory);
        _certPath = Path.Combine(stateDirectory, "hub-tls.pfx");
        _peersPath = Path.Combine(stateDirectory, "hub-peers.json");
        _ownedBusIdsPath = Path.Combine(stateDirectory, "hub-owned-busids.json");
        LoadPeers();
    }

    public X509Certificate2 GetOrCreateServerCertificate()
    {
        lock (_gate)
        {
            if (_certificate is not null)
            {
                return _certificate;
            }

            if (File.Exists(_certPath))
            {
                try
                {
                    byte[] pfxBytes = File.ReadAllBytes(_certPath);
                    var loadedCert = X509CertificateLoader.LoadPkcs12(pfxBytes, password: null);
                    try
                    {
                        using var ecdsaKey = loadedCert.GetECDsaPrivateKey();
                        using var rsaKey = loadedCert.GetRSAPrivateKey();
                        if (!loadedCert.HasPrivateKey || (ecdsaKey is null && rsaKey is null))
                        {
                            throw new InvalidDataException("Hub TLS certificate PKCS#12 file does not contain a usable server private key.");
                        }
                    }
                    catch
                    {
                        loadedCert.Dispose();
                        throw;
                    }

                    _certificate = loadedCert;
                    _certLoadError = null;
                    return _certificate;
                }
                catch (Exception ex)
                {
                    _certLoadError = $"Existing hub TLS certificate '{_certPath}' could not be loaded: {ex.Message}";
                    if (_logger is not null)
                    {
                        EtherBusLog.HubCertLoadFailed(_logger, ex);
                    }
                    throw new InvalidDataException(_certLoadError, ex);
                }
            }

            using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var req = new CertificateRequest("CN=EtherBus-Hub", ecdsa, HashAlgorithmName.SHA256);
            req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
            req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, false));
            req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
                new OidCollection { new("1.3.6.1.5.5.7.3.1") }, false));

            var now = DateTimeOffset.UtcNow;
            using var ephemeral = req.CreateSelfSigned(now.AddMinutes(-5), now.AddYears(10));
            byte[] exported = ephemeral.Export(X509ContentType.Pfx);
            PrivateStateFile.WriteAtomic(_certPath, exported, overwrite: false);
            _certificate = X509CertificateLoader.LoadPkcs12(exported, password: null);
            _certLoadError = null;
            return _certificate;
        }
    }

    public string GetServerFingerprint()
    {
        var cert = GetOrCreateServerCertificate();
        return Convert.ToHexStringLower(SHA256.HashData(cert.RawData));
    }

    public Result<(HubPairedClientSummary Client, string PlaintextToken)> TryEnrollClient(string clientName)
    {
        string safeName = string.IsNullOrWhiteSpace(clientName) ? "EtherBus-Client" : clientName.Trim();
        if (safeName.Length > 64)
        {
            safeName = safeName[..64];
        }

        string token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)); // 32 lowercase hex chars
        string clientId = Guid.NewGuid().ToString("D");
        var record = new HubPairedClient(clientId, safeName, HashToken(token), DateTimeOffset.UtcNow);

        lock (_gate)
        {
            if (_peersLoadError is not null)
            {
                return Result<(HubPairedClientSummary, string)>.Fail("PEERS_STATE_CORRUPT", _peersLoadError);
            }

            var updated = new List<HubPairedClient>(_clients) { record };
            var persisted = TrySavePeersLocked(updated);
            if (!persisted.IsSuccess)
            {
                return Result<(HubPairedClientSummary, string)>.Fail(persisted.ErrorCode, persisted.ErrorMessage);
            }

            _clients = updated;
        }

        return Result<(HubPairedClientSummary, string)>.Ok(
            (new HubPairedClientSummary(record.ClientId, record.Name, record.PairedAtUtc), token));
    }

    public (HubPairedClientSummary Client, string PlaintextToken) EnrollClient(string clientName)
    {
        var result = TryEnrollClient(clientName);
        if (!result.IsSuccess)
        {
            throw new InvalidOperationException(result.ErrorMessage);
        }

        return result.Value;
    }

    public HubPairedClientSummary? AuthenticateToken(string? candidateToken)
    {
        if (string.IsNullOrWhiteSpace(candidateToken) || candidateToken.Length != 32)
        {
            return null;
        }

        byte[] candidateHashBytes = Encoding.ASCII.GetBytes(HashToken(candidateToken));
        lock (_gate)
        {
            if (_peersLoadError is not null)
            {
                return null;
            }

            foreach (var client in _clients)
            {
                byte[] expectedBytes = Encoding.ASCII.GetBytes(client.TokenHash);
                if (expectedBytes.Length == candidateHashBytes.Length &&
                    CryptographicOperations.FixedTimeEquals(expectedBytes, candidateHashBytes))
                {
                    return new HubPairedClientSummary(client.ClientId, client.Name, client.PairedAtUtc);
                }
            }
        }

        return null;
    }

    public IReadOnlyList<HubPairedClientSummary> ListClients()
    {
        lock (_gate)
        {
            return [.. _clients.Select(c => new HubPairedClientSummary(c.ClientId, c.Name, c.PairedAtUtc))];
        }
    }

    public Result<bool> TryRevokeClient(string clientId)
    {
        lock (_gate)
        {
            if (_peersLoadError is not null)
            {
                return Result<bool>.Fail("PEERS_STATE_CORRUPT", _peersLoadError);
            }

            var remaining = _clients
                .Where(c => !string.Equals(c.ClientId, clientId, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (remaining.Count == _clients.Count)
            {
                return Result<bool>.Fail("PEER_NOT_FOUND", $"Paired client '{clientId}' was not found.");
            }

            // Persist first so a failed write leaves memory and disk both holding the peer.
            var persisted = TrySavePeersLocked(remaining);
            if (!persisted.IsSuccess)
            {
                return Result<bool>.Fail(persisted.ErrorCode, persisted.ErrorMessage);
            }

            _clients = remaining;
            return Result<bool>.Ok(true);
        }
    }

    public bool RevokeClient(string clientId) => TryRevokeClient(clientId).IsSuccess;

    public bool IsClientAuthorized(string clientId)
    {
        if (string.IsNullOrWhiteSpace(clientId))
        {
            return false;
        }

        lock (_gate)
        {
            return _peersLoadError is null &&
                _clients.Any(c => string.Equals(c.ClientId, clientId, StringComparison.OrdinalIgnoreCase));
        }
    }

    public HashSet<string> LoadOwnedBusIds()
    {
        lock (_gate)
        {
            if (!File.Exists(_ownedBusIdsPath))
            {
                return new HashSet<string>(StringComparer.Ordinal);
            }

            try
            {
                var list = JsonSerializer.Deserialize<List<string>>(File.ReadAllText(_ownedBusIdsPath), JsonOptions);
                return list is null
                    ? new HashSet<string>(StringComparer.Ordinal)
                    : new HashSet<string>(list, StringComparer.Ordinal);
            }
            catch
            {
                return new HashSet<string>(StringComparer.Ordinal);
            }
        }
    }

    public void SaveOwnedBusIds(IReadOnlyCollection<string> busIds)
    {
        byte[] bytes = EncodeOwnedBusIds(busIds);
        lock (_gate)
        {
            // Reconcile passes call this every few seconds with an unchanged set; rewriting
            // (temp file, fsync, rename) would only wear flash storage.
            if (_lastPersistedOwnedBusIds is not null &&
                bytes.AsSpan().SequenceEqual(_lastPersistedOwnedBusIds) &&
                File.Exists(_ownedBusIdsPath))
            {
                return;
            }

            PrivateStateFile.WriteAtomic(_ownedBusIdsPath, bytes, overwrite: true);
            _lastPersistedOwnedBusIds = bytes;
        }
    }

    private static byte[] EncodeOwnedBusIds(IReadOnlyCollection<string> busIds) =>
        JsonSerializer.SerializeToUtf8Bytes(busIds.OrderBy(b => b, StringComparer.Ordinal).ToArray(), JsonOptions);

    private void LoadPeers()
    {
        if (!File.Exists(_peersPath))
        {
            return;
        }

        try
        {
            var loaded = JsonSerializer.Deserialize<List<HubPairedClient>>(File.ReadAllText(_peersPath), JsonOptions)
                ?? throw new InvalidDataException("Hub peers file contained null JSON.");
            foreach (var client in loaded)
            {
                if (client is null ||
                    string.IsNullOrWhiteSpace(client.ClientId) ||
                    client.Name is null ||
                    !IsValidSha256Hex(client.TokenHash))
                {
                    throw new InvalidDataException("Hub peers file contained a null or malformed peer entry.");
                }
            }
            _clients = loaded;
            _peersLoadError = null;
        }
        catch (Exception ex)
        {
            _peersLoadError = $"Existing hub peers file '{_peersPath}' could not be loaded: {ex.Message}";
            _clients = [];
            if (_logger is not null)
            {
                EtherBusLog.HubPeersParseFailed(_logger, ex, _peersPath);
            }
        }
    }

    private static bool IsValidSha256Hex(string? value)
    {
        if (value is null || value.Length != 64)
        {
            return false;
        }

        foreach (char c in value)
        {
            bool isHex = c is (>= '0' and <= '9') or (>= 'a' and <= 'f') or (>= 'A' and <= 'F');
            if (!isHex)
            {
                return false;
            }
        }

        return true;
    }

    private Result<bool> TrySavePeersLocked(IReadOnlyList<HubPairedClient> clients)
    {
        try
        {
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(clients, JsonOptions);
            PrivateStateFile.WriteAtomic(_peersPath, bytes, overwrite: true);
            return Result<bool>.Ok(true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Result<bool>.Fail("PEERS_PERSIST_FAILED", $"Hub peers file '{_peersPath}' could not be written: {ex.Message}");
        }
    }

    private static string HashToken(string token) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    public void Dispose()
    {
        lock (_gate)
        {
            _certificate?.Dispose();
            _certificate = null;
        }
    }
}
