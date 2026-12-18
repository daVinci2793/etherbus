using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace EtherBus.Core;

public sealed record GamepadLeaseApplyResult(
    GamepadLeaseApplyAction Action,
    GamepadLeaseSnapshot NextSnapshot,
    byte[]? ActiveKey);

public sealed record GamepadLeaseExpiryResult(
    bool Expired,
    GamepadLeaseSnapshot NextSnapshot);

public sealed record GamepadControllerMatchResult(
    IReadOnlyDictionary<int, PhysicalGamepadDescriptor> MatchedBySlot,
    IReadOnlySet<int> AmbiguousSlots);

public sealed record ParsedGamepadSlotsRequest(
    int UdpPort,
    byte[]? SharedKey,
    string ConfigHash,
    long LeaseTtlMs,
    IReadOnlyList<GamepadSlotBindingSpec> Bindings);

/// <summary>
/// Pure functional state machine for authoritative PC-to-Linux gamepad slot leases,
/// multi-PC contention safety, revocation, monotonic expiry, and serial-aware controller matching.
/// </summary>
public static partial class GamepadLeaseEngine
{
    public const long MinLeaseTtlMs = 10_000;
    public const long MaxLeaseTtlMs = 120_000;
    public const long DefaultLeaseTtlMs = 35_000;
    public const int MaxSlots = 4;

    [GeneratedRegex(@"^[0-9a-fA-F]{4}:[0-9a-fA-F]{4}$", RegexOptions.Compiled)]
    private static partial Regex HardwareIdRegex();

    public static Result<ParsedGamepadSlotsRequest> ParseSetGamepadSlotsPayload(string jsonPayload)
    {
        if (string.IsNullOrWhiteSpace(jsonPayload))
        {
            return Result<ParsedGamepadSlotsRequest>.Fail("INVALID_REQUEST", "SET_GAMEPAD_SLOTS JSON payload is required.");
        }

        try
        {
            using var doc = JsonDocument.Parse(jsonPayload);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return Result<ParsedGamepadSlotsRequest>.Fail("INVALID_REQUEST", "SET_GAMEPAD_SLOTS payload must be a JSON object.");
            }

            var root = doc.RootElement;
            int udpPort = GamepadUdpCodec.DefaultUdpPort;
            if (root.TryGetProperty("udpPort", out var portProp) && portProp.ValueKind == JsonValueKind.Number)
            {
                if (!portProp.TryGetInt32(out udpPort) || udpPort is < 1 or > 65535)
                {
                    return Result<ParsedGamepadSlotsRequest>.Fail("INVALID_REQUEST", "udpPort must be between 1 and 65535.");
                }
            }

            long leaseTtlMs = DefaultLeaseTtlMs;
            if (root.TryGetProperty("leaseTtlMs", out var ttlProp) && ttlProp.ValueKind == JsonValueKind.Number)
            {
                if (!ttlProp.TryGetInt64(out leaseTtlMs))
                {
                    return Result<ParsedGamepadSlotsRequest>.Fail("INVALID_REQUEST", "leaseTtlMs must be an integer.");
                }
            }

            string configHash = root.TryGetProperty("configHash", out var hashProp) && hashProp.ValueKind == JsonValueKind.String
                ? hashProp.GetString()?.Trim() ?? string.Empty
                : string.Empty;

            var bindings = new List<GamepadSlotBindingSpec>();
            var seenSlots = new HashSet<int>();
            if (root.TryGetProperty("bindings", out var arrProp))
            {
                if (arrProp.ValueKind != JsonValueKind.Array)
                {
                    return Result<ParsedGamepadSlotsRequest>.Fail("INVALID_REQUEST", "bindings must be a JSON array.");
                }

                foreach (var item in arrProp.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object)
                    {
                        return Result<ParsedGamepadSlotsRequest>.Fail("INVALID_REQUEST", "Each binding entry must be a JSON object.");
                    }

                    if (!item.TryGetProperty("slotIndex", out var slotProp) || !slotProp.TryGetInt32(out int slotIndex) || slotIndex is < 1 or > MaxSlots)
                    {
                        return Result<ParsedGamepadSlotsRequest>.Fail("INVALID_REQUEST", "Each binding slotIndex must be between 1 and 4.");
                    }

                    if (!seenSlots.Add(slotIndex))
                    {
                        return Result<ParsedGamepadSlotsRequest>.Fail("INVALID_REQUEST", $"Duplicate binding for slotIndex {slotIndex}.");
                    }

                    string rawHw = item.TryGetProperty("hardwareId", out var hwProp) && hwProp.ValueKind == JsonValueKind.String
                        ? hwProp.GetString()?.Trim() ?? string.Empty
                        : string.Empty;
                    if (!HardwareIdRegex().IsMatch(rawHw))
                    {
                        return Result<ParsedGamepadSlotsRequest>.Fail("INVALID_REQUEST", $"Invalid binding hardwareId '{rawHw}' (expected vid:pid).");
                    }

                    string? serial = item.TryGetProperty("serial", out var serProp) && serProp.ValueKind == JsonValueKind.String
                        ? serProp.GetString()?.Trim()
                        : null;
                    if (string.IsNullOrWhiteSpace(serial))
                    {
                        serial = null;
                    }

                    string label = item.TryGetProperty("label", out var lblProp) && lblProp.ValueKind == JsonValueKind.String
                        ? lblProp.GetString()?.Trim() ?? string.Empty
                        : string.Empty;
                    if (string.IsNullOrWhiteSpace(label))
                    {
                        label = $"Virtual Pad {slotIndex}";
                    }
                    else if (label.Length > 40)
                    {
                        label = label[..40].TrimEnd();
                    }

                    string profile = item.TryGetProperty("profile", out var profProp) && profProp.ValueKind == JsonValueKind.String
                        ? profProp.GetString()?.Trim() ?? "Xbox360"
                        : "Xbox360";
                    if (string.IsNullOrWhiteSpace(profile))
                    {
                        profile = "Xbox360";
                    }

                    bindings.Add(new GamepadSlotBindingSpec(slotIndex, rawHw.ToLowerInvariant(), label, profile, serial));
                }
            }

            byte[]? keyBytes = null;
            if (root.TryGetProperty("keyBase64", out var keyProp) && keyProp.ValueKind == JsonValueKind.String)
            {
                string keyB64 = keyProp.GetString()?.Trim() ?? string.Empty;
                if (!string.IsNullOrEmpty(keyB64))
                {
                    try
                    {
                        keyBytes = Convert.FromBase64String(keyB64);
                    }
                    catch (FormatException)
                    {
                        return Result<ParsedGamepadSlotsRequest>.Fail("INVALID_REQUEST", "keyBase64 is not valid base64.");
                    }

                    if (keyBytes.Length != 32)
                    {
                        return Result<ParsedGamepadSlotsRequest>.Fail("INVALID_REQUEST", "keyBase64 must decode to exactly 32 bytes.");
                    }
                }
            }

            if (bindings.Count > 0 && keyBytes is null)
            {
                return Result<ParsedGamepadSlotsRequest>.Fail("INVALID_REQUEST", "A 32-byte keyBase64 is required when bindings are non-empty.");
            }

            bindings.Sort(static (a, b) => a.SlotIndex.CompareTo(b.SlotIndex));
            return Result<ParsedGamepadSlotsRequest>.Ok(new ParsedGamepadSlotsRequest(udpPort, keyBytes, configHash, leaseTtlMs, bindings));
        }
        catch (JsonException ex)
        {
            return Result<ParsedGamepadSlotsRequest>.Fail("INVALID_REQUEST", $"Malformed SET_GAMEPAD_SLOTS JSON: {ex.Message}");
        }
    }

    public static Result<GamepadLeaseApplyResult> ApplyLease(
        GamepadLeaseSnapshot current,
        byte[]? currentKey,
        string ownerClientId,
        string destinationIp,
        ParsedGamepadSlotsRequest request,
        long nowMs)
    {
        if (string.IsNullOrWhiteSpace(ownerClientId))
        {
            return Result<GamepadLeaseApplyResult>.Fail("INVALID_REQUEST", "ownerClientId is required.");
        }

        string cleanClientId = ownerClientId.Trim();
        string cleanIp = destinationIp?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(cleanIp))
        {
            return Result<GamepadLeaseApplyResult>.Fail("INVALID_REQUEST", "Authenticated peer IP address is required.");
        }

        bool hasActiveOtherOwner =
            current.Status == GamepadLeaseStatus.Synced &&
            current.LeaseExpiresAtMs > 0 &&
            nowMs < current.LeaseExpiresAtMs &&
            !string.Equals(current.OwnerClientId, cleanClientId, StringComparison.OrdinalIgnoreCase);

        if (hasActiveOtherOwner)
        {
            return Result<GamepadLeaseApplyResult>.Fail(
                "LEASE_BUSY",
                "Another paired host holds an active gamepad lease.");
        }

        if (request.Bindings.Count == 0)
        {
            var cleared = new GamepadLeaseSnapshot(
                GamepadLeaseStatus.Idle,
                OwnerClientId: null,
                DestinationIp: null,
                UdpPort: GamepadUdpCodec.DefaultUdpPort,
                ConfigHash: string.Empty,
                LeaseExpiresAtMs: 0,
                LastSyncedAtMs: nowMs,
                Bindings: []);
            return Result<GamepadLeaseApplyResult>.Ok(new GamepadLeaseApplyResult(GamepadLeaseApplyAction.Clear, cleared, null));
        }

        if (request.SharedKey is null || request.SharedKey.Length != 32)
        {
            return Result<GamepadLeaseApplyResult>.Fail("INVALID_REQUEST", "A 32-byte shared key is required.");
        }

        long clampedTtl = Math.Clamp(request.LeaseTtlMs, MinLeaseTtlMs, MaxLeaseTtlMs);
        long expiresAt = nowMs + clampedTtl;

        bool sameKey = currentKey is not null &&
            currentKey.Length == 32 &&
            CryptographicOperations.FixedTimeEquals(currentKey, request.SharedKey);

        bool isSameConfig =
            current.Status == GamepadLeaseStatus.Synced &&
            string.Equals(current.OwnerClientId, cleanClientId, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(current.DestinationIp, cleanIp, StringComparison.Ordinal) &&
            current.UdpPort == request.UdpPort &&
            !string.IsNullOrEmpty(request.ConfigHash) &&
            string.Equals(current.ConfigHash, request.ConfigHash, StringComparison.Ordinal) &&
            sameKey &&
            BindingsEqual(current.Bindings, request.Bindings);

        if (isSameConfig)
        {
            var renewed = current with
            {
                LeaseExpiresAtMs = expiresAt,
                LastSyncedAtMs = nowMs
            };
            return Result<GamepadLeaseApplyResult>.Ok(new GamepadLeaseApplyResult(GamepadLeaseApplyAction.NoopRenew, renewed, currentKey));
        }

        byte[] keyCopy = (byte[])request.SharedKey.Clone();
        var next = new GamepadLeaseSnapshot(
            GamepadLeaseStatus.Synced,
            OwnerClientId: cleanClientId,
            DestinationIp: cleanIp,
            UdpPort: request.UdpPort,
            ConfigHash: request.ConfigHash,
            LeaseExpiresAtMs: expiresAt,
            LastSyncedAtMs: nowMs,
            Bindings: request.Bindings);
        return Result<GamepadLeaseApplyResult>.Ok(new GamepadLeaseApplyResult(GamepadLeaseApplyAction.Reconfigure, next, keyCopy));
    }

    public static GamepadLeaseExpiryResult TickExpiry(GamepadLeaseSnapshot current, long nowMs)
    {
        if (current.Status == GamepadLeaseStatus.Synced &&
            current.LeaseExpiresAtMs > 0 &&
            nowMs >= current.LeaseExpiresAtMs)
        {
            var expired = new GamepadLeaseSnapshot(
                GamepadLeaseStatus.Expired,
                OwnerClientId: null,
                DestinationIp: null,
                UdpPort: current.UdpPort,
                ConfigHash: string.Empty,
                LeaseExpiresAtMs: 0,
                LastSyncedAtMs: current.LastSyncedAtMs,
                Bindings: []);
            return new GamepadLeaseExpiryResult(true, expired);
        }

        return new GamepadLeaseExpiryResult(false, current);
    }

    public static (bool Revoked, GamepadLeaseSnapshot NextSnapshot) RevokeOwner(GamepadLeaseSnapshot current, string clientId)
    {
        if (current.Status == GamepadLeaseStatus.Synced &&
            !string.IsNullOrWhiteSpace(clientId) &&
            string.Equals(current.OwnerClientId, clientId.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return (true, GamepadLeaseSnapshot.Empty);
        }

        return (false, current);
    }

    public static bool IsDeviceClaimedByLease(GamepadLeaseSnapshot snapshot, string hardwareId, string? serialNumber, long nowMs)
    {
        if (snapshot.Status != GamepadLeaseStatus.Synced ||
            snapshot.LeaseExpiresAtMs <= 0 ||
            nowMs >= snapshot.LeaseExpiresAtMs ||
            string.IsNullOrWhiteSpace(hardwareId))
        {
            return false;
        }

        string normHw = hardwareId.Trim().ToLowerInvariant();
        string? normSer = string.IsNullOrWhiteSpace(serialNumber) ? null : serialNumber.Trim();

        foreach (var binding in snapshot.Bindings)
        {
            if (!string.Equals(binding.HardwareId, normHw, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(binding.Serial))
            {
                return true;
            }

            if (normSer is not null && string.Equals(binding.Serial, normSer, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public static GamepadControllerMatchResult MatchControllers(
        IReadOnlyList<GamepadSlotBindingSpec> bindings,
        IReadOnlyList<PhysicalGamepadDescriptor> attached)
    {
        var matched = new Dictionary<int, PhysicalGamepadDescriptor>();
        var ambiguous = new HashSet<int>();
        var claimedKeys = new HashSet<string>(StringComparer.Ordinal);

        // Pass 1: exact (HardwareId + Serial) matches sorted by slot index.
        foreach (var spec in bindings.Where(static b => !string.IsNullOrWhiteSpace(b.Serial)).OrderBy(static b => b.SlotIndex))
        {
            string hw = spec.HardwareId.Trim();
            string ser = spec.Serial!.Trim();
            var hit = attached.FirstOrDefault(d =>
                !claimedKeys.Contains(d.DeviceKey) &&
                string.Equals(d.HardwareId, hw, StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(d.SerialNumber) &&
                string.Equals(d.SerialNumber.Trim(), ser, StringComparison.OrdinalIgnoreCase));
            if (hit is not null)
            {
                matched[spec.SlotIndex] = hit;
                claimedKeys.Add(hit.DeviceKey);
            }
        }

        // Pass 2: serial-less bindings match only when exactly 1 unclaimed device matches HardwareId.
        foreach (var spec in bindings.Where(static b => string.IsNullOrWhiteSpace(b.Serial)).OrderBy(static b => b.SlotIndex))
        {
            string hw = spec.HardwareId.Trim();
            var candidates = attached
                .Where(d => !claimedKeys.Contains(d.DeviceKey) &&
                            string.Equals(d.HardwareId, hw, StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (candidates.Count == 1)
            {
                matched[spec.SlotIndex] = candidates[0];
                claimedKeys.Add(candidates[0].DeviceKey);
            }
            else if (candidates.Count > 1)
            {
                ambiguous.Add(spec.SlotIndex);
            }
        }

        return new GamepadControllerMatchResult(matched, ambiguous);
    }

    private static bool BindingsEqual(
        IReadOnlyList<GamepadSlotBindingSpec> a,
        IReadOnlyList<GamepadSlotBindingSpec> b)
    {
        if (a.Count != b.Count)
        {
            return false;
        }

        for (int i = 0; i < a.Count; i++)
        {
            if (a[i] != b[i])
            {
                return false;
            }
        }

        return true;
    }
}
