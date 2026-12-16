using System.Text.Json;
using EtherBus.Core;

namespace EtherBus.Service;

internal sealed record ControlCredential(string Fingerprint, string ClientId, string Token, string[] Hosts, DateTimeOffset PairedAt)
{
    public PairedHost Public => new(Fingerprint, ClientId, Hosts, PairedAt);
    public override string ToString() => "ControlCredential [private]";
}

public sealed partial class ControlCredentialStore(ServiceStateStore stateStore)
{
    private readonly string _path = Path.Combine(Path.GetDirectoryName(stateStore.StatePath)!, "controllers.json");
    private readonly Lock _gate = new();

    public Result<IReadOnlyList<PairedHost>> List()
    {
        lock (_gate)
        {
            var loaded = Load();
            return loaded.IsSuccess
                ? Result<IReadOnlyList<PairedHost>>.Ok([.. loaded.Value!.Select(c => c.Public)])
                : Result<IReadOnlyList<PairedHost>>.Fail(loaded.ErrorCode, loaded.ErrorMessage);
        }
    }

    internal Result<ControlCredential> Find(string host, string fingerprint)
    {
        lock (_gate)
        {
            var loaded = Load();
            if (!loaded.IsSuccess)
            {
                return Result<ControlCredential>.Fail(loaded.ErrorCode, loaded.ErrorMessage);
            }

            var knownHost = loaded.Value!.FirstOrDefault(c => c.Hosts.Contains(host, StringComparer.OrdinalIgnoreCase));
            if (knownHost is not null && !string.Equals(knownHost.Fingerprint, fingerprint, StringComparison.OrdinalIgnoreCase))
            {
                return Result<ControlCredential>.Fail("HOST_IDENTITY_CHANGED", "Host identity changed. Compare fingerprints and pair again.");
            }

            var credential = loaded.Value!.FirstOrDefault(c => string.Equals(c.Fingerprint, fingerprint, StringComparison.OrdinalIgnoreCase));
            return credential is null
                ? Result<ControlCredential>.Fail("NOT_PAIRED", "Pair this host before changing its policy or gamepad slots.")
                : Result<ControlCredential>.Ok(credential);
        }
    }

    internal Result<PairedHost?> FindByHost(string host)
    {
        lock (_gate)
        {
            var loaded = Load();
            if (!loaded.IsSuccess)
            {
                return Result<PairedHost?>.Fail(loaded.ErrorCode, loaded.ErrorMessage);
            }

            var match = loaded.Value!.FirstOrDefault(c => c.Hosts.Contains(host, StringComparer.OrdinalIgnoreCase));
            return Result<PairedHost?>.Ok(match?.Public);
        }
    }

    internal Result<PairedHost> Save(ControlCredential credential, string host)
    {
        lock (_gate)
        {
            var loaded = Load();
            if (!loaded.IsSuccess)
            {
                return Result<PairedHost>.Fail(loaded.ErrorCode, loaded.ErrorMessage);
            }

            var existing = loaded.Value!.FirstOrDefault(c => string.Equals(c.Fingerprint, credential.Fingerprint, StringComparison.OrdinalIgnoreCase));
            var next = loaded.Value!.Where(c => !string.Equals(c.Fingerprint, credential.Fingerprint, StringComparison.OrdinalIgnoreCase))
                .Select(c => c with { Hosts = [.. c.Hosts.Where(h => !string.Equals(h, host, StringComparison.OrdinalIgnoreCase))] })
                .Where(c => c.Hosts.Length > 0)
                .ToList();
            if (next.Count >= 64)
            {
                return Result<PairedHost>.Fail("PAIRING_LIMIT", "Forget an existing host before pairing another.");
            }

            credential = credential with { Hosts = [.. (existing?.Hosts ?? []).Concat(credential.Hosts).Append(host).Distinct(StringComparer.OrdinalIgnoreCase).TakeLast(16)] };
            next.Add(credential);
            var saved = Write(next);
            return saved.IsSuccess ? Result<PairedHost>.Ok(credential.Public) : Result<PairedHost>.Fail(saved.ErrorCode, saved.ErrorMessage);
        }
    }

    internal Result<PairedHost?> TryAddHostAlias(string fingerprint, string expectedToken, string host)
    {
        var validatedHost = DeviceLifecycleEngine.ValidateHostAddress(host);
        if (!validatedHost.IsSuccess)
        {
            return Result<PairedHost?>.Fail(validatedHost.ErrorCode, validatedHost.ErrorMessage);
        }

        string normalizedHost = validatedHost.Value!;

        lock (_gate)
        {
            var loaded = Load();
            if (!loaded.IsSuccess)
            {
                return Result<PairedHost?>.Fail(loaded.ErrorCode, loaded.ErrorMessage);
            }

            var list = loaded.Value!;
            int index = list.FindIndex(c => string.Equals(c.Fingerprint, fingerprint, StringComparison.OrdinalIgnoreCase));
            if (index < 0)
            {
                return Result<PairedHost?>.Ok(null);
            }

            var existing = list[index];
            if (!string.Equals(existing.Token, expectedToken, StringComparison.Ordinal))
            {
                return Result<PairedHost?>.Ok(null);
            }

            if (existing.Hosts.Contains(normalizedHost, StringComparer.OrdinalIgnoreCase))
            {
                return Result<PairedHost?>.Ok(existing.Public);
            }

            if (list.Any(c =>
                !string.Equals(c.Fingerprint, fingerprint, StringComparison.OrdinalIgnoreCase) &&
                c.Hosts.Contains(normalizedHost, StringComparer.OrdinalIgnoreCase)))
            {
                return Result<PairedHost?>.Ok(null);
            }

            var updated = existing with
            {
                Hosts = [.. existing.Hosts.Append(normalizedHost).Distinct(StringComparer.OrdinalIgnoreCase).TakeLast(16)]
            };
            list[index] = updated;
            var saved = Write(list);
            return saved.IsSuccess
                ? Result<PairedHost?>.Ok(updated.Public)
                : Result<PairedHost?>.Fail(saved.ErrorCode, saved.ErrorMessage);
        }
    }

    public Result<bool> Forget(string host)
    {
        lock (_gate)
        {
            var loaded = Load();
            if (!loaded.IsSuccess)
            {
                return Result<bool>.Fail(loaded.ErrorCode, loaded.ErrorMessage);
            }

            return Write([.. loaded.Value!.Where(c => !c.Hosts.Contains(host, StringComparer.OrdinalIgnoreCase) &&
                !string.Equals(c.Fingerprint, host, StringComparison.OrdinalIgnoreCase))]);
        }
    }

    internal Result<bool> ForgetIfTokenMatches(string fingerprint, string expectedToken)
    {
        lock (_gate)
        {
            var loaded = Load();
            if (!loaded.IsSuccess)
            {
                return Result<bool>.Fail(loaded.ErrorCode, loaded.ErrorMessage);
            }

            var list = loaded.Value!;
            int removed = list.RemoveAll(c =>
                string.Equals(c.Fingerprint, fingerprint, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(c.Token, expectedToken, StringComparison.Ordinal));
            if (removed == 0)
            {
                return Result<bool>.Ok(false);
            }

            var saved = Write(list);
            return saved.IsSuccess ? Result<bool>.Ok(true) : Result<bool>.Fail(saved.ErrorCode, saved.ErrorMessage);
        }
    }

    private Result<List<ControlCredential>> Load()
    {
        try
        {
            if (new FileInfo(_path).Length > 1024 * 1024)
            {
                throw new InvalidDataException();
            }

            var credentials = JsonSerializer.Deserialize<List<ControlCredential>>(File.ReadAllBytes(_path), IpcFraming.JsonOptions);
            if (credentials is null || credentials.Count > 64 || credentials.Any(c =>
                c is null || !RemoteControlClient.IsFingerprint(c.Fingerprint) ||
                !CredentialTokenRegex().IsMatch(c.Token ?? "") ||
                !Guid.TryParse(c.ClientId, out _) || c.Hosts is null || c.Hosts.Length > 16 ||
                c.Hosts.Any(h => !DeviceLifecycleEngine.ValidateHostAddress(h).IsSuccess)))
            {
                throw new InvalidDataException();
            }

            if (credentials.Select(c => c.Fingerprint).Distinct(StringComparer.OrdinalIgnoreCase).Count() != credentials.Count ||
                credentials.SelectMany(c => c.Hosts).Distinct(StringComparer.OrdinalIgnoreCase).Count() != credentials.Sum(c => c.Hosts.Length))
            {
                throw new InvalidDataException();
            }

            return Result<List<ControlCredential>>.Ok(credentials);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return Result<List<ControlCredential>>.Ok([]);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            return Result<List<ControlCredential>>.Fail("PAIRING_STORE_ERROR", "Private pairing state could not be read. Preserve the file and repair its permissions or restore a backup.");
        }
    }

    private Result<bool> Write(List<ControlCredential> credentials)
    {
        try
        {
            PrivateStateFile.CreateDirectory(Path.GetDirectoryName(_path)!);
            PrivateStateFile.WriteAtomic(_path, JsonSerializer.SerializeToUtf8Bytes(credentials, IpcFraming.JsonOptions), overwrite: true);
            return Result<bool>.Ok(true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Result<bool>.Fail("PAIRING_SAVE_ERROR", "Private pairing state could not be saved.");
        }
    }

    [System.Text.RegularExpressions.GeneratedRegex("^[0-9a-f]{32}$")]
    private static partial System.Text.RegularExpressions.Regex CredentialTokenRegex();
}
