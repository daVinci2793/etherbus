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
        string needle = HostNicknamePolicy.CanonicalizeHostAddress(host) is { IsSuccess: true } c ? c.Value! : host.Trim();
        lock (_gate)
        {
            var loaded = Load();
            if (!loaded.IsSuccess)
            {
                return Result<PairedHost?>.Fail(loaded.ErrorCode, loaded.ErrorMessage);
            }

            var match = loaded.Value!.FirstOrDefault(c => c.Hosts.Any(h =>
                string.Equals(
                    HostNicknamePolicy.CanonicalizeHostAddress(h) is { IsSuccess: true } ch ? ch.Value! : h.Trim(),
                    needle,
                    StringComparison.OrdinalIgnoreCase)));
            return Result<PairedHost?>.Ok(match?.Public);
        }
    }

    internal Result<ControlCredential?> FindByFingerprint(string fingerprint)
    {
        var fpRes = HostNicknamePolicy.NormalizeFingerprint(fingerprint);
        if (!fpRes.IsSuccess)
        {
            return Result<ControlCredential?>.Fail(fpRes.ErrorCode, fpRes.ErrorMessage);
        }

        lock (_gate)
        {
            var loaded = Load();
            if (!loaded.IsSuccess)
            {
                return Result<ControlCredential?>.Fail(loaded.ErrorCode, loaded.ErrorMessage);
            }

            var match = loaded.Value!.FirstOrDefault(c =>
                string.Equals(c.Fingerprint, fpRes.Value!, StringComparison.OrdinalIgnoreCase));
            return Result<ControlCredential?>.Ok(match);
        }
    }

    internal Result<(PairedHost Updated, string[] PreviousHosts)> MigrateHost(
        string fingerprint,
        string expectedToken,
        string oldHost,
        string newHost,
        bool keepOldAlias)
    {
        var fpRes = HostNicknamePolicy.NormalizeFingerprint(fingerprint);
        if (!fpRes.IsSuccess)
        {
            return Result<(PairedHost, string[])>.Fail(fpRes.ErrorCode, fpRes.ErrorMessage);
        }

        var oldRes = HostNicknamePolicy.CanonicalizeHostAddress(oldHost);
        if (!oldRes.IsSuccess)
        {
            return Result<(PairedHost, string[])>.Fail(oldRes.ErrorCode, oldRes.ErrorMessage);
        }

        var newRes = HostNicknamePolicy.CanonicalizeHostAddress(newHost);
        if (!newRes.IsSuccess)
        {
            return Result<(PairedHost, string[])>.Fail(newRes.ErrorCode, newRes.ErrorMessage);
        }

        string fp = fpRes.Value!;
        string oldCanon = oldRes.Value!;
        string newCanon = newRes.Value!;
        if (string.Equals(oldCanon, newCanon, StringComparison.OrdinalIgnoreCase))
        {
            return Result<(PairedHost, string[])>.Fail("MIGRATION_NOOP", "New host address must differ from the current host address.");
        }

        lock (_gate)
        {
            var loaded = Load();
            if (!loaded.IsSuccess)
            {
                return Result<(PairedHost, string[])>.Fail(loaded.ErrorCode, loaded.ErrorMessage);
            }

            var list = loaded.Value!;
            int index = list.FindIndex(c => string.Equals(c.Fingerprint, fp, StringComparison.OrdinalIgnoreCase));
            if (index < 0)
            {
                return Result<(PairedHost, string[])>.Fail("NOT_PAIRED", "Paired host entry no longer exists.");
            }

            var existing = list[index];
            if (!string.Equals(existing.Token, expectedToken, StringComparison.Ordinal))
            {
                return Result<(PairedHost, string[])>.Fail("CREDENTIAL_CHANGED", "Host pairing changed while migrating. Retry the migration.");
            }

            bool ownsOld = existing.Hosts.Any(h =>
                string.Equals(
                    HostNicknamePolicy.CanonicalizeHostAddress(h) is { IsSuccess: true } ch ? ch.Value! : h.Trim(),
                    oldCanon,
                    StringComparison.OrdinalIgnoreCase));
            if (!ownsOld)
            {
                return Result<(PairedHost, string[])>.Fail("HOST_NOT_OWNED", $"Host '{oldCanon}' is not associated with the selected paired peer.");
            }

            bool conflict = list.Any(c =>
                !string.Equals(c.Fingerprint, fp, StringComparison.OrdinalIgnoreCase) &&
                c.Hosts.Any(h =>
                    string.Equals(
                        HostNicknamePolicy.CanonicalizeHostAddress(h) is { IsSuccess: true } ch ? ch.Value! : h.Trim(),
                        newCanon,
                        StringComparison.OrdinalIgnoreCase)));
            if (conflict)
            {
                return Result<(PairedHost, string[])>.Fail("HOST_CONFLICT", $"Host '{newCanon}' is already paired with a different device fingerprint.");
            }

            string[] previousHosts = [.. existing.Hosts];
            var nextHosts = new List<string> { newCanon };
            foreach (string h in existing.Hosts)
            {
                string canon = HostNicknamePolicy.CanonicalizeHostAddress(h) is { IsSuccess: true } ch ? ch.Value! : h.Trim();
                if (string.Equals(canon, newCanon, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!keepOldAlias && string.Equals(canon, oldCanon, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!nextHosts.Contains(canon, StringComparer.OrdinalIgnoreCase))
                {
                    nextHosts.Add(canon);
                }
            }

            if (nextHosts.Count > 16)
            {
                return Result<(PairedHost, string[])>.Fail(
                    "HOST_ALIAS_LIMIT",
                    "This peer already has the maximum of 16 host aliases. Uncheck 'Keep previous IP' to replace it.");
            }

            var updated = existing with { Hosts = [.. nextHosts] };
            list[index] = updated;
            var saved = Write(list);
            return saved.IsSuccess
                ? Result<(PairedHost, string[])>.Ok((updated.Public, previousHosts))
                : Result<(PairedHost, string[])>.Fail(saved.ErrorCode, saved.ErrorMessage);
        }
    }

    internal Result<PairedHost> RemoveHostAlias(string fingerprint, string expectedToken, string aliasToRemove)
    {
        var fpRes = HostNicknamePolicy.NormalizeFingerprint(fingerprint);
        if (!fpRes.IsSuccess)
        {
            return Result<PairedHost>.Fail(fpRes.ErrorCode, fpRes.ErrorMessage);
        }

        var aliasRes = HostNicknamePolicy.CanonicalizeHostAddress(aliasToRemove);
        if (!aliasRes.IsSuccess)
        {
            return Result<PairedHost>.Fail(aliasRes.ErrorCode, aliasRes.ErrorMessage);
        }

        string fp = fpRes.Value!;
        string target = aliasRes.Value!;

        lock (_gate)
        {
            var loaded = Load();
            if (!loaded.IsSuccess)
            {
                return Result<PairedHost>.Fail(loaded.ErrorCode, loaded.ErrorMessage);
            }

            var list = loaded.Value!;
            int index = list.FindIndex(c =>
                string.Equals(c.Fingerprint, fp, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(c.Token, expectedToken, StringComparison.Ordinal));
            if (index < 0)
            {
                return Result<PairedHost>.Fail("CREDENTIAL_CHANGED", "Host pairing changed during migration cleanup.");
            }

            var existing = list[index];
            string[] nextHosts = [.. existing.Hosts.Where(h =>
            {
                string canon = HostNicknamePolicy.CanonicalizeHostAddress(h) is { IsSuccess: true } ch ? ch.Value! : h.Trim();
                return !string.Equals(canon, target, StringComparison.OrdinalIgnoreCase);
            })];
            if (nextHosts.Length == 0)
            {
                return Result<PairedHost>.Ok(existing.Public);
            }

            var updated = existing with { Hosts = nextHosts };
            list[index] = updated;
            var saved = Write(list);
            return saved.IsSuccess
                ? Result<PairedHost>.Ok(updated.Public)
                : Result<PairedHost>.Fail(saved.ErrorCode, saved.ErrorMessage);
        }
    }

    internal Result<bool> RestoreHosts(string fingerprint, string expectedToken, string[] previousHosts)
    {
        lock (_gate)
        {
            var loaded = Load();
            if (!loaded.IsSuccess)
            {
                return Result<bool>.Fail(loaded.ErrorCode, loaded.ErrorMessage);
            }

            var list = loaded.Value!;
            int index = list.FindIndex(c =>
                string.Equals(c.Fingerprint, fingerprint, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(c.Token, expectedToken, StringComparison.Ordinal));
            if (index < 0)
            {
                return Result<bool>.Ok(false);
            }

            list[index] = list[index] with { Hosts = [.. previousHosts] };
            return Write(list);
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
