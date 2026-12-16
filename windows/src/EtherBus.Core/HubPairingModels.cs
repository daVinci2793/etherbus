using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace EtherBus.Core;

public enum PairingVerificationOutcome
{
    Valid = 0,
    Expired = 1,
    LockedOut = 2,
    InvalidCode = 3
}

public sealed record HubPairingCode(
    string CodeHash,
    long ExpiresAtMonotonicMs,
    int FailedAttempts = 0)
{
    public const int MaxFailedAttempts = 5;
    public const int DefaultTtlSeconds = 120;
    public const int MaxTtlSeconds = 300;
}

public sealed record PairingVerificationResult(
    PairingVerificationOutcome Outcome,
    HubPairingCode? UpdatedCode);

/// <summary>
/// Pure single-use, monotonic-TTL, 5-attempt-locked 6-digit pairing code verifier
/// matching Android's v2 pairing lockout policy.
/// </summary>
public static partial class HubPairingCodeEngine
{
    [GeneratedRegex(@"^[0-9]{6}$", RegexOptions.Compiled)]
    private static partial Regex SixDigitCodeRegex();

    public static Result<HubPairingCode> CreateFromCode(
        string sixDigitCode,
        long nowMonotonicMs,
        int ttlSeconds = HubPairingCode.DefaultTtlSeconds)
    {
        if (string.IsNullOrWhiteSpace(sixDigitCode) || !SixDigitCodeRegex().IsMatch(sixDigitCode))
        {
            return Result<HubPairingCode>.Fail("INVALID_PAIRING_CODE", "Pairing code must be exactly 6 ASCII digits.");
        }

        if (ttlSeconds is < 15 or > HubPairingCode.MaxTtlSeconds)
        {
            return Result<HubPairingCode>.Fail("INVALID_PAIRING_TTL",
                $"Pairing TTL must be between 15 and {HubPairingCode.MaxTtlSeconds} seconds.");
        }

        return Result<HubPairingCode>.Ok(new HubPairingCode(
            CodeHash: HashCode(sixDigitCode),
            ExpiresAtMonotonicMs: nowMonotonicMs + (ttlSeconds * 1000L),
            FailedAttempts: 0));
    }

    public static PairingVerificationResult VerifyAttempt(
        HubPairingCode? activeCode,
        string? candidateCode,
        long nowMonotonicMs)
    {
        if (activeCode is null)
        {
            return new PairingVerificationResult(PairingVerificationOutcome.Expired, null);
        }

        if (nowMonotonicMs >= activeCode.ExpiresAtMonotonicMs)
        {
            return new PairingVerificationResult(PairingVerificationOutcome.Expired, null);
        }

        if (activeCode.FailedAttempts >= HubPairingCode.MaxFailedAttempts)
        {
            return new PairingVerificationResult(PairingVerificationOutcome.LockedOut, null);
        }

        string candidate = candidateCode?.Trim() ?? string.Empty;
        if (SixDigitCodeRegex().IsMatch(candidate))
        {
            byte[] expectedBytes = Encoding.ASCII.GetBytes(activeCode.CodeHash);
            byte[] actualBytes = Encoding.ASCII.GetBytes(HashCode(candidate));
            if (CryptographicOperations.FixedTimeEquals(expectedBytes, actualBytes))
            {
                // Single-use: consume active code immediately on match.
                return new PairingVerificationResult(PairingVerificationOutcome.Valid, null);
            }
        }

        int nextFailures = activeCode.FailedAttempts + 1;
        if (nextFailures >= HubPairingCode.MaxFailedAttempts)
        {
            return new PairingVerificationResult(PairingVerificationOutcome.LockedOut, null);
        }

        return new PairingVerificationResult(
            PairingVerificationOutcome.InvalidCode,
            activeCode with { FailedAttempts = nextFailures });
    }

    private static string HashCode(string sixDigitCode) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sixDigitCode)));
}
