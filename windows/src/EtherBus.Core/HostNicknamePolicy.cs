using System.Net;
using System.Text.RegularExpressions;

namespace EtherBus.Core;

/// <summary>
/// Pure validation, canonicalization, and resolution policy for fingerprint-keyed host nicknames.
/// Keying paired host nicknames by verified SHA-256 TLS fingerprint ensures labels follow
/// cryptographic host identity across DHCP/VLAN IP migrations and cannot follow recycled IPs.
/// </summary>
public static partial class HostNicknamePolicy
{
    public const int MaxLength = 48;
    public const int MaxEntries = 64;

    public static bool IsValidFingerprint(string? fingerprint) =>
        !string.IsNullOrWhiteSpace(fingerprint) && FingerprintRegex().IsMatch(fingerprint.Trim());

    public static Result<string> NormalizeFingerprint(string? fingerprint)
    {
        string trimmed = fingerprint?.Trim() ?? string.Empty;
        if (!FingerprintRegex().IsMatch(trimmed))
        {
            return Result<string>.Fail("INVALID_FINGERPRINT", "Host fingerprint must be a 64-character hex SHA-256 digest.");
        }

        return Result<string>.Ok(trimmed.ToLowerInvariant());
    }

    /// <summary>
    /// Validates a user-supplied nickname. Empty or whitespace clears the nickname (returns Ok(null)).
    /// </summary>
    public static Result<string?> ValidateAndNormalize(string? rawNickname)
    {
        if (string.IsNullOrWhiteSpace(rawNickname))
        {
            return Result<string?>.Ok(null);
        }

        string trimmed = rawNickname.Trim();
        if (trimmed.Length > MaxLength)
        {
            return Result<string?>.Fail("INVALID_NICKNAME", $"Host nickname must be {MaxLength} characters or fewer.");
        }

        foreach (char c in trimmed)
        {
            if (char.IsControl(c))
            {
                return Result<string?>.Fail("INVALID_NICKNAME", "Host nickname cannot contain control characters.");
            }
        }

        return Result<string?>.Ok(trimmed);
    }

    /// <summary>
    /// Validates and canonicalizes an IP address or hostname so equivalent spellings match consistently.
    /// </summary>
    public static Result<string> CanonicalizeHostAddress(string? rawHost)
    {
        var validated = DeviceLifecycleEngine.ValidateHostAddress(rawHost);
        if (!validated.IsSuccess)
        {
            return validated;
        }

        string value = validated.Value!;
        if (IPAddress.TryParse(value, out var ip))
        {
            return Result<string>.Ok(ip.ToString());
        }

        return Result<string>.Ok(value.ToLowerInvariant());
    }

    /// <summary>
    /// Returns a clean, validated, case-insensitive copy of a persisted nickname map.
    /// Invalid keys or values are dropped defensively.
    /// </summary>
    public static IReadOnlyDictionary<string, string> SanitizePersistedMap(IReadOnlyDictionary<string, string>? raw)
    {
        var clean = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (raw is null || raw.Count == 0)
        {
            return clean;
        }

        foreach (var (key, value) in raw)
        {
            if (clean.Count >= MaxEntries)
            {
                break;
            }

            var fp = NormalizeFingerprint(key);
            if (!fp.IsSuccess)
            {
                continue;
            }

            var nick = ValidateAndNormalize(value);
            if (!nick.IsSuccess || nick.Value is null)
            {
                continue;
            }

            clean[fp.Value!] = nick.Value;
        }

        return clean;
    }

    /// <summary>
    /// Pure copy-on-write mutation applying or clearing a nickname for a verified fingerprint.
    /// </summary>
    public static Result<IReadOnlyDictionary<string, string>> ApplyNickname(
        IReadOnlyDictionary<string, string>? current,
        string fingerprint,
        string? rawNickname)
    {
        var fpRes = NormalizeFingerprint(fingerprint);
        if (!fpRes.IsSuccess)
        {
            return Result<IReadOnlyDictionary<string, string>>.Fail(fpRes.ErrorCode, fpRes.ErrorMessage);
        }

        var nickRes = ValidateAndNormalize(rawNickname);
        if (!nickRes.IsSuccess)
        {
            return Result<IReadOnlyDictionary<string, string>>.Fail(nickRes.ErrorCode, nickRes.ErrorMessage);
        }

        var next = new Dictionary<string, string>(SanitizePersistedMap(current), StringComparer.OrdinalIgnoreCase);
        string key = fpRes.Value!;

        if (nickRes.Value is null)
        {
            next.Remove(key);
            return Result<IReadOnlyDictionary<string, string>>.Ok(next);
        }

        if (!next.ContainsKey(key) && next.Count >= MaxEntries)
        {
            return Result<IReadOnlyDictionary<string, string>>.Fail(
                "NICKNAME_LIMIT",
                $"Maximum of {MaxEntries} host nicknames reached. Clear an existing nickname first.");
        }

        next[key] = nickRes.Value;
        return Result<IReadOnlyDictionary<string, string>>.Ok(next);
    }

    public static IReadOnlyDictionary<string, string> RemoveFingerprint(
        IReadOnlyDictionary<string, string>? current,
        string? fingerprint)
    {
        var next = new Dictionary<string, string>(SanitizePersistedMap(current), StringComparer.OrdinalIgnoreCase);
        if (NormalizeFingerprint(fingerprint) is { IsSuccess: true } fp)
        {
            next.Remove(fp.Value!);
        }

        return next;
    }

    public static bool AreEqual(IReadOnlyDictionary<string, string>? left, IReadOnlyDictionary<string, string>? right)
    {
        int leftCount = left?.Count ?? 0;
        int rightCount = right?.Count ?? 0;
        if (leftCount != rightCount)
        {
            return false;
        }

        if (leftCount == 0)
        {
            return true;
        }

        foreach (var (key, value) in left!)
        {
            string? match = null;
            bool found = false;
            foreach (var (rKey, rVal) in right!)
            {
                if (string.Equals(key, rKey, StringComparison.OrdinalIgnoreCase))
                {
                    match = rVal;
                    found = true;
                    break;
                }
            }

            if (!found || !string.Equals(value, match, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Resolves a paired host's verified nickname for any known alias address.
    /// Returns null if the address is not paired or has no nickname set.
    /// </summary>
    public static (string? Nickname, string? Fingerprint) ResolveForHost(
        string? hostAddress,
        IReadOnlyList<PairedHost>? pairedHosts,
        IReadOnlyDictionary<string, string>? nicknames)
    {
        if (string.IsNullOrWhiteSpace(hostAddress) || pairedHosts is null || pairedHosts.Count == 0)
        {
            return (null, null);
        }

        string needle = CanonicalizeHostAddress(hostAddress) is { IsSuccess: true } canon
            ? canon.Value!
            : hostAddress.Trim();

        PairedHost? matched = pairedHosts.FirstOrDefault(p =>
            p.Hosts.Any(h =>
            {
                string candidate = CanonicalizeHostAddress(h) is { IsSuccess: true } c ? c.Value! : h.Trim();
                return string.Equals(candidate, needle, StringComparison.OrdinalIgnoreCase);
            }));

        if (matched is null)
        {
            return (null, null);
        }

        string? nickname = LookupByFingerprint(matched.Fingerprint, nicknames);
        return (nickname, matched.Fingerprint);
    }

    public static string? LookupByFingerprint(string? fingerprint, IReadOnlyDictionary<string, string>? nicknames)
    {
        if (string.IsNullOrWhiteSpace(fingerprint) || nicknames is null || nicknames.Count == 0)
        {
            return null;
        }

        foreach (var (k, v) in nicknames)
        {
            if (string.Equals(k, fingerprint, StringComparison.OrdinalIgnoreCase))
            {
                var valid = ValidateAndNormalize(v);
                return valid.IsSuccess ? valid.Value : null;
            }
        }

        return null;
    }

    [GeneratedRegex("^[0-9a-fA-F]{64}$")]
    private static partial Regex FingerprintRegex();
}
