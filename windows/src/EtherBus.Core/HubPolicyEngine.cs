namespace EtherBus.Core;

public enum HubPolicyOutcome
{
    ExcludedInvariant = 0,
    DeniedDefault = 1,
    DeniedMassStorage = 2,
    DeniedAmbiguous = 3,
    Allowed = 4
}

public sealed record HubPolicyEvaluation(
    PhysicalUsbDevice Device,
    HubPolicyOutcome Outcome,
    AllowlistRule? MatchedRule,
    string Reason)
{
    public bool IsAllowed => Outcome == HubPolicyOutcome.Allowed;
}

/// <summary>
/// Pure default-deny device allowlist engine enforcing unconditional anti-recursion (`/vhci_hcd.` and hubs),
/// Mass Storage explicit opt-in, and deterministic stable controller+port or VID:PID[:Serial] matching.
/// </summary>
public static class HubPolicyEngine
{
    public static HubPolicyEvaluation Evaluate(PhysicalUsbDevice device, IReadOnlyList<AllowlistRule> rules)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(rules);

        if (device.IsImportedVirtualDevice)
        {
            return new HubPolicyEvaluation(device, HubPolicyOutcome.ExcludedInvariant, null,
                "Excluded unconditionally: device originates from local vhci_hcd virtual import.");
        }

        if (device.IsRootHub || device.DeviceClass == PhysicalUsbDevice.UsbClassHub)
        {
            return new HubPolicyEvaluation(device, HubPolicyOutcome.ExcludedInvariant, null,
                "Excluded unconditionally: USB root hubs and hubs cannot be exported.");
        }

        var matches = new List<AllowlistRule>();
        foreach (var rule in rules)
        {
            if (RuleMatches(device, rule))
            {
                matches.Add(rule);
            }
        }

        if (matches.Count == 0)
        {
            return new HubPolicyEvaluation(device, HubPolicyOutcome.DeniedDefault, null,
                "Unshared by default: device does not match any explicit allowlist rule.");
        }

        if (matches.Count > 1)
        {
            return new HubPolicyEvaluation(device, HubPolicyOutcome.DeniedAmbiguous, null,
                $"Ambiguous policy: device matched {matches.Count} allowlist rules ({string.Join(", ", matches.Select(m => m.Id))}); failing closed.");
        }

        var matched = matches[0];
        if (device.HasMassStorageClass && !matched.AllowMassStorage)
        {
            return new HubPolicyEvaluation(device, HubPolicyOutcome.DeniedMassStorage, matched,
                $"Blocked: rule '{matched.Id}' matched a USB Mass Storage (0x08) device without explicit allowMassStorage=true.");
        }

        return new HubPolicyEvaluation(device, HubPolicyOutcome.Allowed, matched,
            $"Allowed by rule '{matched.Id}'.");
    }

    /// <summary>
    /// Evaluates an entire host snapshot and fails closed if multiple distinct physical devices
    /// collide on the same physical port-pinned rule (controller topology ambiguity).
    /// </summary>
    public static IReadOnlyList<HubPolicyEvaluation> EvaluateBatch(
        IReadOnlyList<PhysicalUsbDevice> devices,
        IReadOnlyList<AllowlistRule> rules)
    {
        ArgumentNullException.ThrowIfNull(devices);
        ArgumentNullException.ThrowIfNull(rules);

        var initial = devices.Select(d => Evaluate(d, rules)).ToList();

        var portRuleCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var eval in initial)
        {
            if (eval.IsAllowed && eval.MatchedRule is { ControllerPath: not null, PortChain: not null } rule)
            {
                portRuleCounts[rule.Id] = portRuleCounts.GetValueOrDefault(rule.Id) + 1;
            }
        }

        for (int i = 0; i < initial.Count; i++)
        {
            var eval = initial[i];
            if (eval.IsAllowed &&
                eval.MatchedRule is { ControllerPath: not null, PortChain: not null } rule &&
                portRuleCounts.GetValueOrDefault(rule.Id) > 1)
            {
                initial[i] = new HubPolicyEvaluation(
                    eval.Device,
                    HubPolicyOutcome.DeniedAmbiguous,
                    null,
                    $"Ambiguous controller topology: port-pinned rule '{rule.Id}' matched {portRuleCounts[rule.Id]} devices; failing closed.");
            }
        }

        return initial;
    }

    private static bool RuleMatches(PhysicalUsbDevice device, AllowlistRule rule)
    {
        if (rule.ControllerPath is not null)
        {
            if (!string.Equals(device.ControllerPath, rule.ControllerPath, StringComparison.Ordinal) ||
                !string.Equals(device.PortChain, rule.PortChain, StringComparison.Ordinal))
            {
                return false;
            }
        }

        if (rule.HardwareId is not null)
        {
            if (!string.Equals(device.HardwareId, rule.HardwareId, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (rule.SerialNumber is not null &&
                !string.Equals(device.SerialNumber?.Trim(), rule.SerialNumber, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }
}
