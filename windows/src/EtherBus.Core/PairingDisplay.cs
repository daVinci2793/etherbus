namespace EtherBus.Core;

/// <summary>
/// Pure formatting and validation helpers for host pairing fingerprints and six-digit codes.
/// </summary>
public static class PairingDisplay
{
    private const int FingerprintGroupSize = 8;
    private const int GroupsPerRow = 4;
    private const int StandardSha256HexLength = 64;

    public static IReadOnlyList<string> FormatFingerprintRows(string fingerprint)
    {
        string normalized = NormalizeFingerprint(fingerprint);
        if (normalized.Length == 0)
        {
            return [];
        }

        string[] groups = [.. normalized.Chunk(FingerprintGroupSize).Select(static chars => new string(chars))];
        if (normalized.Length == StandardSha256HexLength)
        {
            return
            [
                string.Join(' ', groups, 0, GroupsPerRow),
                string.Join(' ', groups, GroupsPerRow, GroupsPerRow)
            ];
        }

        return [.. groups.Chunk(GroupsPerRow).Select(static row => string.Join(' ', row))];
    }

    public static string ShortFingerprint(string fingerprint)
    {
        string normalized = NormalizeFingerprint(fingerprint);
        if (normalized.Length <= FingerprintGroupSize)
        {
            return normalized;
        }

        return string.Concat(normalized.AsSpan(0, FingerprintGroupSize), "...");
    }

    public static Result<string> NormalizePairingCode(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return Result<string>.Fail("INVALID_PAIRING_CODE", "Enter the six-digit code shown on the host.");
        }

        string compact = string.Concat(raw.Where(static c => !char.IsWhiteSpace(c) && c != '-'));
        if (compact.Length != 6 || !compact.All(char.IsAsciiDigit))
        {
            return Result<string>.Fail("INVALID_PAIRING_CODE", "Enter the six-digit code shown on the host.");
        }

        return Result<string>.Ok(compact);
    }

    public static string FormatPairingCodeDisplay(string digits)
    {
        if (string.IsNullOrWhiteSpace(digits))
        {
            return string.Empty;
        }

        string compact = string.Concat(digits.Where(static c => !char.IsWhiteSpace(c) && c != '-'));
        return compact.Length == 6
            ? string.Concat(compact.AsSpan(0, 3), " ", compact.AsSpan(3, 3))
            : compact;
    }

    public static string FormatPartialPairingCode(string? raw)
    {
        if (string.IsNullOrEmpty(raw))
        {
            return string.Empty;
        }

        string digits = string.Concat(raw.Where(char.IsAsciiDigit).Take(6));
        return digits.Length <= 3
            ? digits
            : string.Concat(digits.AsSpan(0, 3), " ", digits.AsSpan(3));
    }

    private static string NormalizeFingerprint(string? fingerprint)
    {
        if (string.IsNullOrWhiteSpace(fingerprint))
        {
            return string.Empty;
        }

        return string.Concat(fingerprint.Where(static c => !char.IsWhiteSpace(c) && c != ':' && c != '-'))
            .ToUpperInvariant();
    }
}
