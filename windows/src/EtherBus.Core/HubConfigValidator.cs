using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;

namespace EtherBus.Core;

/// <summary>
/// Pure fail-closed validator for `/etc/etherbus/hub.json` enforcing Spec 002 bounds,
/// non-wildcard IPv4 bind addresses, mainline Linux `MAX_BUSID <= 16`, and rule invariants.
/// </summary>
public static partial class HubConfigValidator
{
    public const int MaxAllowedClientCidrs = 64;

    [GeneratedRegex(@"^[a-zA-Z0-9._-]{1,64}$", RegexOptions.Compiled)]
    private static partial Regex RuleIdRegex();

    [GeneratedRegex(@"^[0-9]+(\.[0-9]+)*$", RegexOptions.Compiled)]
    private static partial Regex PortChainRegex();

    [GeneratedRegex(@"^[0-9a-fA-F]{4}:[0-9a-fA-F]{4}$", RegexOptions.Compiled)]
    private static partial Regex HardwareIdRegex();

    [GeneratedRegex(@"^[a-zA-Z0-9._:/-]+$", RegexOptions.Compiled)]
    private static partial Regex ControllerPathRegex();

    public static Result<HubConfiguration> Validate(HubConfiguration? config)
    {
        if (config is null)
        {
            return Result<HubConfiguration>.Fail("HUB_CONFIG_NULL", "Hub configuration cannot be null.");
        }

        if (config.SchemaVersion != HubConfiguration.CurrentSchemaVersion)
        {
            return Result<HubConfiguration>.Fail("HUB_SCHEMA_UNSUPPORTED",
                $"Unsupported hub configuration schemaVersion {config.SchemaVersion}; expected {HubConfiguration.CurrentSchemaVersion}.");
        }

        if (!Enum.IsDefined(config.Role))
        {
            return Result<HubConfiguration>.Fail("HUB_INVALID_ROLE", $"Invalid node role '{config.Role}'.");
        }

        if (config.TcpKeepAliveIdleSeconds is < 5 or > 60)
        {
            return Result<HubConfiguration>.Fail("HUB_INVALID_KEEPALIVE", "tcpKeepAliveIdleSeconds must be between 5 and 60.");
        }

        if (config.TcpKeepAliveIntervalSeconds is < 1 or > 15)
        {
            return Result<HubConfiguration>.Fail("HUB_INVALID_KEEPALIVE", "tcpKeepAliveIntervalSeconds must be between 1 and 15.");
        }

        if (config.TcpKeepAliveRetryCount is < 2 or > 10)
        {
            return Result<HubConfiguration>.Fail("HUB_INVALID_KEEPALIVE", "tcpKeepAliveRetryCount must be between 2 and 10.");
        }

        if (config.ReclaimTimeoutSeconds is < 5 or > 120)
        {
            return Result<HubConfiguration>.Fail("HUB_INVALID_RECLAIM_TIMEOUT", "reclaimTimeoutSeconds must be between 5 and 120.");
        }

        if (config.MaxBoundDevices is < 1 or > HubConfiguration.KernelMaxBusIdLimit)
        {
            return Result<HubConfiguration>.Fail("HUB_INVALID_MAX_BOUND",
                $"maxBoundDevices must be between 1 and {HubConfiguration.KernelMaxBusIdLimit} (mainline Linux usbip-host MAX_BUSID limit).");
        }

        var normalizedBinds = new List<string>();
        var rawBinds = config.BindAddresses ?? [];
        if (config.Role is NodeRole.Host or NodeRole.Both && rawBinds.Count == 0)
        {
            return Result<HubConfiguration>.Fail("HUB_BIND_REQUIRED",
                "Host and Both roles require at least one explicit non-wildcard IPv4 address in bindAddresses.");
        }

        var seenBinds = new HashSet<string>(StringComparer.Ordinal);
        foreach (string? rawBind in rawBinds)
        {
            string trimmed = rawBind?.Trim() ?? string.Empty;
            if (!IPAddress.TryParse(trimmed, out var ip) || ip.AddressFamily != AddressFamily.InterNetwork)
            {
                return Result<HubConfiguration>.Fail("HUB_INVALID_BIND_ADDRESS",
                    $"Bind address '{rawBind}' must be a valid IPv4 address (IPv6 is not yet supported).");
            }

            if (ip.Equals(IPAddress.Any))
            {
                return Result<HubConfiguration>.Fail("HUB_WILDCARD_BIND_FORBIDDEN",
                    "Wildcard bind address 0.0.0.0 is forbidden; specify an explicit trusted LAN or WireGuard IPv4 interface address.");
            }

            string canonical = ip.ToString();
            if (seenBinds.Add(canonical))
            {
                normalizedBinds.Add(canonical);
            }
        }

        var normalizedPeers = new List<StaticPeerEntry>();
        foreach (var peer in config.StaticPeers ?? [])
        {
            if (peer is null)
            {
                return Result<HubConfiguration>.Fail("HUB_INVALID_STATIC_PEER", "Static peer entry cannot be null.");
            }

            string name = peer.Name?.Trim() ?? string.Empty;
            if (string.IsNullOrEmpty(name) || name.Length > 64)
            {
                return Result<HubConfiguration>.Fail("HUB_INVALID_STATIC_PEER", "Static peer name must be 1..64 characters.");
            }

            string host = peer.Host?.Trim() ?? string.Empty;
            if (IPAddress.TryParse(host, out var parsedHostIp) && parsedHostIp.AddressFamily == AddressFamily.InterNetworkV6)
            {
                return Result<HubConfiguration>.Fail("HUB_IPV6_UNSUPPORTED",
                    $"Static peer '{name}' uses IPv6 address '{host}', which is deferred until usbip port IPv6 parsing is added.");
            }

            var hostValidation = DeviceLifecycleEngine.ValidateHostAddress(host);
            if (!hostValidation.IsSuccess)
            {
                return Result<HubConfiguration>.Fail("HUB_INVALID_STATIC_PEER",
                    $"Static peer '{name}' has invalid host '{peer.Host}': {hostValidation.ErrorMessage}");
            }

            normalizedPeers.Add(new StaticPeerEntry(name, hostValidation.Value!));
        }

        var normalizedRules = new List<AllowlistRule>();
        var seenRuleIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var rule in config.AllowlistRules ?? [])
        {
            var validatedRule = ValidateRule(rule, seenRuleIds);
            if (!validatedRule.IsSuccess)
            {
                return Result<HubConfiguration>.Fail(validatedRule.ErrorCode, validatedRule.ErrorMessage);
            }

            normalizedRules.Add(validatedRule.Value!);
        }

        var normalizedClientCidrs = new List<string>();
        var rawClientCidrs = config.AllowedClientCidrs ?? [];
        if (rawClientCidrs.Count > MaxAllowedClientCidrs)
        {
            return Result<HubConfiguration>.Fail("HUB_INVALID_CLIENT_CIDR",
                $"allowedClientCidrs accepts at most {MaxAllowedClientCidrs} entries.");
        }

        foreach (string? rawCidr in rawClientCidrs)
        {
            var cidr = IpCidr.Parse(rawCidr);
            if (!cidr.IsSuccess)
            {
                return Result<HubConfiguration>.Fail("HUB_INVALID_CLIENT_CIDR",
                    $"allowedClientCidrs entry '{rawCidr}' is invalid: {cidr.ErrorMessage}");
            }

            string canonicalCidr = cidr.Value.ToString();
            if (!normalizedClientCidrs.Contains(canonicalCidr, StringComparer.Ordinal))
            {
                normalizedClientCidrs.Add(canonicalCidr);
            }
        }

        return Result<HubConfiguration>.Ok(config with
        {
            BindAddresses = normalizedBinds,
            StaticPeers = normalizedPeers,
            AllowlistRules = normalizedRules,
            AllowedClientCidrs = normalizedClientCidrs
        });
    }

    private static Result<AllowlistRule> ValidateRule(AllowlistRule? rule, HashSet<string> seenRuleIds)
    {
        if (rule is null)
        {
            return Result<AllowlistRule>.Fail("HUB_INVALID_RULE", "Allowlist rule cannot be null.");
        }

        string id = rule.Id?.Trim() ?? string.Empty;
        if (!RuleIdRegex().IsMatch(id))
        {
            return Result<AllowlistRule>.Fail("HUB_INVALID_RULE_ID", $"Allowlist rule ID '{rule.Id}' must match ^[a-zA-Z0-9._-]{{1,64}}$.");
        }

        if (!seenRuleIds.Add(id))
        {
            return Result<AllowlistRule>.Fail("HUB_DUPLICATE_RULE_ID", $"Duplicate allowlist rule ID '{id}'.");
        }

        string? controllerPath = string.IsNullOrWhiteSpace(rule.ControllerPath) ? null : rule.ControllerPath.Trim().Trim('/');
        string? portChain = string.IsNullOrWhiteSpace(rule.PortChain) ? null : rule.PortChain.Trim();
        string? hardwareId = string.IsNullOrWhiteSpace(rule.HardwareId) ? null : rule.HardwareId.Trim().ToLowerInvariant();
        string? serial = string.IsNullOrWhiteSpace(rule.SerialNumber) ? null : rule.SerialNumber.Trim();
        string? label = string.IsNullOrWhiteSpace(rule.Label) ? null : rule.Label.Trim();

        if ((controllerPath is null) != (portChain is null))
        {
            return Result<AllowlistRule>.Fail("HUB_INCOMPLETE_PORT_SELECTOR",
                $"Rule '{id}' must specify both controllerPath and portChain together for reboot-safe port pinning.");
        }

        if (controllerPath is not null)
        {
            if (controllerPath.Contains("..", StringComparison.Ordinal) ||
                controllerPath.Contains("vhci_hcd", StringComparison.OrdinalIgnoreCase) ||
                !ControllerPathRegex().IsMatch(controllerPath))
            {
                return Result<AllowlistRule>.Fail("HUB_INVALID_CONTROLLER_PATH",
                    $"Rule '{id}' has an invalid controllerPath '{rule.ControllerPath}'.");
            }
        }

        if (portChain is not null && !PortChainRegex().IsMatch(portChain))
        {
            return Result<AllowlistRule>.Fail("HUB_INVALID_PORT_CHAIN", $"Rule '{id}' has invalid portChain '{rule.PortChain}'.");
        }

        if (hardwareId is not null && !HardwareIdRegex().IsMatch(hardwareId))
        {
            return Result<AllowlistRule>.Fail("HUB_INVALID_HARDWARE_ID", $"Rule '{id}' has invalid hardwareId '{rule.HardwareId}' (expected VID:PID).");
        }

        if (serial is not null)
        {
            if (hardwareId is null)
            {
                return Result<AllowlistRule>.Fail("HUB_SERIAL_REQUIRES_HARDWARE_ID",
                    $"Rule '{id}' specifies serialNumber without hardwareId.");
            }

            if (serial.Length > 128)
            {
                return Result<AllowlistRule>.Fail("HUB_INVALID_SERIAL", $"Rule '{id}' serialNumber exceeds 128 characters.");
            }
        }

        if (controllerPath is null && hardwareId is null)
        {
            return Result<AllowlistRule>.Fail("HUB_EMPTY_RULE_SELECTOR",
                $"Rule '{id}' must specify either controllerPath+portChain or hardwareId.");
        }

        if (label is not null && (label.Length > 64 || label.Any(char.IsControl)))
        {
            return Result<AllowlistRule>.Fail("HUB_INVALID_LABEL", $"Rule '{id}' label must be <= 64 printable characters.");
        }

        return Result<AllowlistRule>.Ok(new AllowlistRule(
            Id: id,
            ControllerPath: controllerPath,
            PortChain: portChain,
            HardwareId: hardwareId,
            SerialNumber: serial,
            AllowMassStorage: rule.AllowMassStorage,
            Label: label));
    }
}
