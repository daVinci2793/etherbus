using System.Net;
using System.Net.Sockets;

namespace EtherBus.Core;

/// <summary>
/// IPv4 or IPv6 network in CIDR notation. Host bits are cleared on parse so equal networks compare equal.
/// </summary>
public readonly record struct IpCidr(IPAddress Network, int PrefixLength)
{
    public static Result<IpCidr> Parse(string? text)
    {
        string trimmed = text?.Trim() ?? string.Empty;
        if (trimmed.Length == 0)
        {
            return Result<IpCidr>.Fail("CIDR_EMPTY", "CIDR entry is empty.");
        }

        int slash = trimmed.IndexOf('/', StringComparison.Ordinal);
        string addressText = slash < 0 ? trimmed : trimmed[..slash];
        if (!IPAddress.TryParse(addressText, out var parsed) || addressText.Contains('%', StringComparison.Ordinal))
        {
            return Result<IpCidr>.Fail("CIDR_INVALID_ADDRESS", $"'{text}' does not contain a valid IP address.");
        }

        var address = PeerSourcePolicy.Normalize(parsed);
        int maxPrefix = address.AddressFamily == AddressFamily.InterNetwork ? 32 : 128;
        int prefix = maxPrefix;
        if (slash >= 0)
        {
            string prefixText = trimmed[(slash + 1)..];
            if (parsed.IsIPv4MappedToIPv6 ||
                !int.TryParse(prefixText, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out prefix) ||
                prefix > maxPrefix)
            {
                return Result<IpCidr>.Fail("CIDR_INVALID_PREFIX", $"'{text}' has an invalid prefix length (expected 0..{maxPrefix}).");
            }
        }

        return Result<IpCidr>.Ok(new IpCidr(MaskHostBits(address, prefix), prefix));
    }

    public bool Contains(IPAddress candidate)
    {
        var normalized = PeerSourcePolicy.Normalize(candidate);
        if (normalized.AddressFamily != Network.AddressFamily)
        {
            return false;
        }

        return MaskHostBits(normalized, PrefixLength).Equals(Network);
    }

    public override string ToString() => $"{Network}/{PrefixLength}";

    private static IPAddress MaskHostBits(IPAddress address, int prefixLength)
    {
        byte[] bytes = address.GetAddressBytes();
        for (int i = 0; i < bytes.Length; i++)
        {
            int bitsInByte = Math.Clamp(prefixLength - (i * 8), 0, 8);
            int mask = bitsInByte == 0 ? 0 : (0xFF << (8 - bitsInByte)) & 0xFF;
            bytes[i] &= (byte)mask;
        }

        return new IPAddress(bytes);
    }
}

public enum PeerSourceVerdict
{
    /// <summary>The source matches the configured allow list, or the default private ranges.</summary>
    Allowed,

    /// <summary>No allow list is configured and the source is outside the private ranges; the caller logs and proceeds.</summary>
    AllowedOutsidePrivateRanges,

    /// <summary>An allow list is configured and the source is not part of it.</summary>
    Denied
}

/// <summary>
/// Pure source-address policy for network listeners. A configured allow list is enforced. Without one,
/// every source is accepted and the verdict reports whether it lies within the private ranges, so
/// existing routed or tunneled deployments keep working while the condition stays visible.
/// </summary>
public sealed record PeerSourceRules(IReadOnlyList<IpCidr>? Enforced)
{
    public static PeerSourceRules Advisory { get; } = new((IReadOnlyList<IpCidr>?)null);

    /// <summary>
    /// Builds rules from `allowedClientCidrs`. Null or empty selects advisory mode; an entry that fails
    /// to parse selects an empty enforced list so a malformed rule denies everything.
    /// </summary>
    public static PeerSourceRules FromConfig(IReadOnlyList<string>? cidrs)
    {
        if (cidrs is null || cidrs.Count == 0)
        {
            return Advisory;
        }

        var parsed = new List<IpCidr>(cidrs.Count);
        foreach (string? entry in cidrs)
        {
            var cidr = IpCidr.Parse(entry);
            if (!cidr.IsSuccess)
            {
                return new PeerSourceRules([]);
            }

            parsed.Add(cidr.Value);
        }

        return new PeerSourceRules(parsed);
    }

    public PeerSourceVerdict Evaluate(IPAddress? remote)
    {
        if (Enforced is not null)
        {
            return remote is not null && Enforced.Any(c => c.Contains(remote))
                ? PeerSourceVerdict.Allowed
                : PeerSourceVerdict.Denied;
        }

        return remote is not null && PeerSourcePolicy.IsPrivateSource(remote)
            ? PeerSourceVerdict.Allowed
            : PeerSourceVerdict.AllowedOutsidePrivateRanges;
    }
}

public static class PeerSourcePolicy
{
    /// <summary>Loopback, RFC 1918, link-local, RFC 6598 shared space (Tailscale, CGNAT), IPv6 loopback, ULA and link-local.</summary>
    public static IReadOnlyList<IpCidr> PrivateRanges { get; } = BuildPrivateRanges();

    public static IPAddress Normalize(IPAddress address) =>
        address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    public static bool IsPrivateSource(IPAddress address) =>
        PrivateRanges.Any(r => r.Contains(address));

    private static IReadOnlyList<IpCidr> BuildPrivateRanges()
    {
        string[] texts =
        [
            "127.0.0.0/8",
            "10.0.0.0/8",
            "172.16.0.0/12",
            "192.168.0.0/16",
            "169.254.0.0/16",
            "100.64.0.0/10",
            "::1/128",
            "fc00::/7",
            "fe80::/10"
        ];
        return [.. texts.Select(text => IpCidr.Parse(text).Value)];
    }
}
