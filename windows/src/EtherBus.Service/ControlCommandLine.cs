using System.IO.Pipes;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.Json;
using EtherBus.Core;

namespace EtherBus.Service;

internal sealed record CliVersionInfo(
    string Product,
    string Version,
    string InformationalVersion,
    string Runtime,
    string RuntimeIdentifier,
    string ProcessArchitecture);

internal static class ControlCommandLine
{
    private static readonly string[] Commands = ["--pair", "--unpair", "--forget-local", "--list-paired", "--hub-cli", "--version", "-V", "version"];

    internal static bool IsRequested(string[] args) => args.Any(a => Commands.Contains(a, StringComparer.Ordinal));

    internal static CliVersionInfo GetVersionInfo()
    {
        var asm = typeof(ControlCommandLine).Assembly;
        string infoVer = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? asm.GetName().Version?.ToString()
            ?? "0.0.0";
        string version = infoVer.Split('+')[0];
        return new CliVersionInfo(
            Product: "EtherBus.Service",
            Version: version,
            InformationalVersion: infoVer,
            Runtime: RuntimeInformation.FrameworkDescription,
            RuntimeIdentifier: RuntimeInformation.RuntimeIdentifier,
            ProcessArchitecture: RuntimeInformation.ProcessArchitecture.ToString());
    }

    internal static string FormatVersionOutput(CliVersionInfo info, bool asJson) =>
        asJson
            ? JsonSerializer.Serialize(info, IpcFraming.JsonOptions)
            : $"{info.Product} {info.InformationalVersion}\nRuntime: {info.Runtime} ({info.RuntimeIdentifier} / {info.ProcessArchitecture})";

    internal static async Task<int> RunAsync(string[] args)
    {
        if (args.Length > 0 && string.Equals(args[0], "--hub-cli", StringComparison.Ordinal))
        {
            return await RunHubCliAsync(args[1..]).ConfigureAwait(false);
        }

        if (args.Any(a => a is "--version" or "-V" or "version") &&
            args.All(a => a is "--version" or "-V" or "version" || string.Equals(a, "--json", StringComparison.OrdinalIgnoreCase)))
        {
            bool asJson = args.Any(a => string.Equals(a, "--json", StringComparison.OrdinalIgnoreCase));
            Console.WriteLine(FormatVersionOutput(GetVersionInfo(), asJson));
            return 0;
        }

        if (args.Length == 1 && args[0] == "--list-paired")
        {
            var result = await SendAsync<PairedHost[]>(IpcCommands.ListPairedHosts, null);
            if (!result.IsSuccess)
            {
                return ReportError(result.ErrorMessage);
            }

            foreach (var host in result.Value!)
            {
                Console.WriteLine($"{string.Join(", ", host.Hosts)}  {host.Fingerprint}  {host.PairedAt:O}");
            }

            return 0;
        }
        if (args.Length != 2 || !Commands.Take(3).Contains(args[0], StringComparer.Ordinal))
        {
            return ReportError("Usage: EtherBus.Service --pair HOST | --unpair HOST | --forget-local HOST | --list-paired");
        }

        var address = DeviceLifecycleEngine.ValidateHostAddress(args[1]);
        if (!address.IsSuccess)
        {
            return ReportError(address.ErrorMessage);
        }

        string hostName = address.Value!;
        if (args[0] != "--pair")
        {
            var forgotten = await SendAsync<JsonElement>(IpcCommands.ForgetHost, new ForgetHostPayload(hostName, args[0] == "--forget-local"));
            if (!forgotten.IsSuccess)
            {
                return ReportError(forgotten.ErrorMessage);
            }

            Console.WriteLine(args[0] == "--forget-local" ? "Local pairing removed. Revoke this PC on the host as well." : "Host unpaired.");
            return 0;
        }

        Console.WriteLine("On the host, open Settings > Pair a PC (Android TV) or run 'sudo etherbus-cli pair' (Linux). Pair only over a trusted connection.");
        var inspected = await SendAsync<ControlIdentity>(IpcCommands.InspectControlIdentity, new QueryHostPayload(hostName));
        if (!inspected.IsSuccess)
        {
            return ReportError(inspected.ErrorMessage);
        }

        Console.WriteLine("TLS certificate fingerprint:");
        Console.WriteLine(string.Join(" ", inspected.Value!.Fingerprint.Chunk(8).Select(chars => new string(chars))));
        Console.Write("Compare the ENTIRE fingerprint with the host. Type MATCH to continue: ");
        if (!string.Equals(Console.ReadLine(), "MATCH", StringComparison.Ordinal))
        {
            return ReportError("Pairing cancelled.");
        }

        Console.Write("Host six-digit code (hidden): ");
        string code = ReadCode();
        var paired = await SendAsync<PairedHost>(IpcCommands.PairHost, new PairHostPayload(hostName, inspected.Value.Fingerprint, code));
        if (!paired.IsSuccess)
        {
            return ReportError(paired.ErrorMessage);
        }

        Console.WriteLine("Host paired.");
        return 0;
    }

    private static string ReadCode()
    {
        if (Console.IsInputRedirected)
        {
            return Console.ReadLine() ?? "";
        }

        var buffer = new List<char>(6);
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter) { Console.WriteLine(); return new string([.. buffer]); }
            if (key.Key == ConsoleKey.Escape) { Console.WriteLine(); return ""; }
            if (key.Key == ConsoleKey.Backspace && buffer.Count > 0)
            {
                buffer.RemoveAt(buffer.Count - 1);
            }
            else if (key.KeyChar is >= '0' and <= '9' && buffer.Count < 6)
            {
                buffer.Add(key.KeyChar);
            }
        }
    }

    private static async Task<Result<T>> SendAsync<T>(string command, object? payload)
    {
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            Stream stream;
            if (OperatingSystem.IsWindows())
            {
                var pipe = new NamedPipeClientStream(".", IpcConstants.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
                try
                {
                    await pipe.ConnectAsync(deadline.Token);
                    if (WindowsPipeServerVerifier.Verify(pipe.SafePipeHandle, null) != PipeServerVerdict.Trusted)
                    {
                        pipe.Dispose();
                        return Result<T>.Fail("PIPE_SERVER_UNTRUSTED", "The EtherBus pipe is served by an unrecognized process. The request was not sent.");
                    }
                }
                catch { pipe.Dispose(); throw; }
                stream = pipe;
            }
            else if (OperatingSystem.IsLinux())
            {
                stream = await UnixIpcEndpoint.ConnectClientAsync(deadline.Token);
            }
            else
            {
                return Result<T>.Fail("PLATFORM", "Unsupported platform.");
            }

            await using (stream)
            {
                var request = new IpcRequest(Guid.NewGuid().ToString("N"), command,
                    payload is null ? null : JsonSerializer.Serialize(payload, IpcFraming.JsonOptions));
                await IpcFraming.WriteFrameAsync(stream, request, deadline.Token);
                var read = await IpcFraming.ReadFrameAsync<IpcResponse>(stream, deadline.Token);
                if (!read.IsSuccess)
                {
                    return Result<T>.Fail(read.ErrorCode, read.ErrorMessage);
                }

                if (!read.Value!.Ok)
                {
                    return Result<T>.Fail(read.Value.ErrorCode!, read.Value.ErrorMessage!);
                }

                var value = JsonSerializer.Deserialize<T>(read.Value.PayloadJson!, IpcFraming.JsonOptions);
                return value is null ? Result<T>.Fail("IPC_RESPONSE", "Service returned an invalid response.") : Result<T>.Ok(value);
            }
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or OperationCanceledException or JsonException or System.Net.Sockets.SocketException)
        {
            return Result<T>.Fail("IPC_UNAVAILABLE", "Cannot contact EtherBus. Start the service and check your local IPC permissions.");
        }
    }

    private static async Task<int> RunHubCliAsync(string[] args)
    {
        bool asJson = args.Any(a => string.Equals(a, "--json", StringComparison.OrdinalIgnoreCase));
        string[] positional = [.. args.Where(a => !string.Equals(a, "--json", StringComparison.OrdinalIgnoreCase))];

        if (positional.Length == 0 || positional[0] is "--help" or "-h" or "help")
        {
            Console.WriteLine("Usage: etherbus-cli [--json] <status | devices | metrics | remote-metrics <host> | pair [--ttl <sec>] | peers list | peers revoke <clientId> | detach <busId> | config validate [--file <path>] | --version>");
            return 0;
        }

        if (positional[0] is "--version" or "-V" or "version")
        {
            if (positional.Length != 1)
            {
                return ReportError("Usage: etherbus-cli [--json] --version");
            }

            Console.WriteLine(FormatVersionOutput(GetVersionInfo(), asJson));
            return 0;
        }

        switch (positional[0].ToLowerInvariant())
        {
            case "remote-metrics":
                {
                    if (positional.Length != 2)
                    {
                        return ReportError("Usage: etherbus-cli [--json] remote-metrics <host>");
                    }

                    var res = await SendAsync<RemoteHostMetricsSummary>(IpcCommands.QueryRemoteMetrics, new QueryHostPayload(positional[1])).ConfigureAwait(false);
                    if (!res.IsSuccess)
                    {
                        return ReportError($"{res.ErrorCode}: {res.ErrorMessage}");
                    }

                    var m = res.Value!;
                    if (asJson)
                    {
                        Console.WriteLine(JsonSerializer.Serialize(m, IpcFraming.JsonOptions));
                        return 0;
                    }

                    Console.WriteLine($"Host: {positional[1]} ({m.Platform}) | Uptime: {m.UptimeSeconds}s | Exported: {m.ExportedDevices} | Active sessions: {m.ActiveSessions}");
                    Console.WriteLine($"Rumble: {m.RumblePacketsHandled} | Auth rejections: {m.AuthRejections}");
                    if (m.GamepadPacketsSent is not null)
                    {
                        Console.WriteLine($"Gamepad packets sent: {m.GamepadPacketsSent}");
                    }
                    if (m.GamepadPacketsReceived is not null)
                    {
                        Console.WriteLine($"Gamepad packets received: {m.GamepadPacketsReceived}");
                    }
                    if (m.UsbUrbErrors is not null)
                    {
                        Console.WriteLine($"USB URB errors: {m.UsbUrbErrors}");
                    }
                    if (m.KernelReclaimErrors is not null)
                    {
                        Console.WriteLine($"Kernel reclaim errors: {m.KernelReclaimErrors}");
                    }

                    return 0;
                }

            case "metrics":
                {
                    var res = await SendAsync<LocalMetricsSnapshot>(IpcCommands.GetMetrics, null).ConfigureAwait(false);
                    if (!res.IsSuccess)
                    {
                        return ReportError($"{res.ErrorCode}: {res.ErrorMessage}");
                    }

                    var snap = res.Value!;
                    if (asJson)
                    {
                        Console.WriteLine(JsonSerializer.Serialize(snap, IpcFraming.JsonOptions));
                        return 0;
                    }

                    Console.WriteLine($"Uptime: {snap.UptimeSeconds}s | OTLP Export: {(snap.OtlpExportActive ? "active" : "inactive")}{(snap.Truncated ? " | [TRUNCATED]" : "")}");
                    if (snap.Gauges.Count > 0)
                    {
                        Console.WriteLine("Gauges:");
                        foreach (var g in snap.Gauges)
                        {
                            Console.WriteLine($"  {FormatMetricSeries(g.Name, g.Tags)} = {g.Value:0.##} {g.Unit}".TrimEnd());
                        }
                    }

                    if (snap.Counters.Count > 0)
                    {
                        Console.WriteLine("Counters:");
                        foreach (var c in snap.Counters)
                        {
                            Console.WriteLine($"  {FormatMetricSeries(c.Name, c.Tags)} = {c.Value} {c.Unit}".TrimEnd());
                        }
                    }

                    if (snap.Histograms.Count > 0)
                    {
                        Console.WriteLine("Histograms:");
                        foreach (var h in snap.Histograms)
                        {
                            double avg = h.Count > 0 ? h.Sum / h.Count : 0.0;
                            Console.WriteLine($"  {FormatMetricSeries(h.Name, h.Tags)} count={h.Count} min={h.Min:0.##}{h.Unit} avg={avg:0.##}{h.Unit} max={h.Max:0.##}{h.Unit}");
                        }
                    }

                    return 0;
                }

            case "status":
                {
                    var res = await SendAsync<JsonElement>(IpcCommands.GetHubStatus, null).ConfigureAwait(false);
                    if (!res.IsSuccess)
                    {
                        return ReportError($"{res.ErrorCode}: {res.ErrorMessage}");
                    }

                    if (asJson) { Console.WriteLine(res.Value.GetRawText()); return 0; }
                    var v = res.Value;
                    Console.WriteLine($"Role: {v.GetProperty("role").GetString()} | HostActive: {v.GetProperty("hostActive").GetBoolean()} | Driver: {v.GetProperty("driverStatus").GetString()}");
                    Console.WriteLine($"Bound: {v.GetProperty("boundDeviceCount").GetInt32()}/{v.GetProperty("maxBoundDevices").GetInt32()} | Active attaches: {v.GetProperty("activeAttachCount").GetInt32()}");
                    string? fp = v.GetProperty("serverFingerprint").GetString();
                    if (!string.IsNullOrEmpty(fp))
                    {
                        Console.WriteLine($"TLS Cert SHA-256: {string.Join(" ", fp.Chunk(8).Select(c => new string(c)))}");
                    }

                    if (v.TryGetProperty("detectedGamepads", out var gpArr) && gpArr.ValueKind == JsonValueKind.Array)
                    {
                        int gpCount = gpArr.GetArrayLength();
                        string leaseSummary = "Idle";
                        if (v.TryGetProperty("gamepadLease", out var leaseEl) && leaseEl.ValueKind == JsonValueKind.Object)
                        {
                            string leaseStatus = leaseEl.TryGetProperty("status", out var stEl) ? stEl.GetString() ?? "Idle" : "Idle";
                            if (string.Equals(leaseStatus, "Synced", StringComparison.OrdinalIgnoreCase))
                            {
                                string dest = leaseEl.TryGetProperty("destinationIp", out var ipEl) ? ipEl.GetString() ?? "?" : "?";
                                int port = leaseEl.TryGetProperty("udpPort", out var pEl) ? pEl.GetInt32() : GamepadUdpCodec.DefaultUdpPort;
                                int slotTotal = leaseEl.TryGetProperty("slots", out var slEl) && slEl.ValueKind == JsonValueKind.Array ? slEl.GetArrayLength() : 0;
                                int streaming = 0;
                                if (leaseEl.TryGetProperty("slots", out var slEl2) && slEl2.ValueKind == JsonValueKind.Array)
                                {
                                    foreach (var s in slEl2.EnumerateArray())
                                    {
                                        if (s.TryGetProperty("state", out var ss) &&
                                            ss.ValueKind == JsonValueKind.String &&
                                            string.Equals(ss.GetString(), "Streaming", StringComparison.OrdinalIgnoreCase))
                                        {
                                            streaming++;
                                        }
                                    }
                                }
                                leaseSummary = $"Synced ({streaming}/{slotTotal} streaming -> {dest}:{port})";
                            }
                            else
                            {
                                leaseSummary = leaseStatus;
                            }
                        }

                        if (gpCount > 0 || !string.Equals(leaseSummary, "Idle", StringComparison.OrdinalIgnoreCase))
                        {
                            Console.WriteLine($"Gamepads: {gpCount} detected | Lease: {leaseSummary}");
                        }
                    }

                    return 0;
                }

            case "devices":
                {
                    var res = await SendAsync<JsonElement>(IpcCommands.ListHubDevices, null).ConfigureAwait(false);
                    if (!res.IsSuccess)
                    {
                        return ReportError($"{res.ErrorCode}: {res.ErrorMessage}");
                    }

                    if (asJson) { Console.WriteLine(res.Value.GetRawText()); return 0; }
                    foreach (var d in res.Value.EnumerateArray())
                    {
                        string? ip = d.TryGetProperty("activeRemoteIp", out var ipEl) && ipEl.ValueKind == JsonValueKind.String ? ipEl.GetString() : "-";
                        string ctrl = d.TryGetProperty("controllerPath", out var cEl) ? cEl.GetString() ?? "" : "";
                        string port = d.TryGetProperty("portChain", out var pEl) ? pEl.GetString() ?? "" : "";
                        string topology = !string.IsNullOrEmpty(ctrl) && !string.IsNullOrEmpty(port) ? $"  [{ctrl} port {port}]" : "";
                        Console.WriteLine($"{d.GetProperty("busId").GetString(),-10} {d.GetProperty("vendorId").GetString()}:{d.GetProperty("productId").GetString()}  {d.GetProperty("policyOutcome").GetString(),-18} {d.GetProperty("kernelStatus").GetString(),-11} {ip,-15} {d.GetProperty("description").GetString()}{topology}");
                    }
                    return 0;
                }

            case "pair":
                {
                    int ttl = HubPairingCode.DefaultTtlSeconds;
                    for (int i = 1; i < positional.Length - 1; i++)
                    {
                        if (string.Equals(positional[i], "--ttl", StringComparison.OrdinalIgnoreCase) &&
                            int.TryParse(positional[i + 1], out int parsedTtl))
                        {
                            ttl = parsedTtl;
                        }
                    }

                    var res = await SendAsync<JsonElement>(IpcCommands.CreateHubPairingCode, new CreateHubPairingCodePayload(ttl)).ConfigureAwait(false);
                    if (!res.IsSuccess)
                    {
                        return ReportError($"{res.ErrorCode}: {res.ErrorMessage}");
                    }

                    if (asJson) { Console.WriteLine(res.Value.GetRawText()); return 0; }
                    string fp = res.Value.GetProperty("serverFingerprint").GetString()!;
                    Console.WriteLine("Hub TLS Certificate SHA-256 Fingerprint (verify out-of-band on client):");
                    Console.WriteLine($"  {string.Join(" ", fp.Chunk(8).Select(c => new string(c)))}");
                    Console.WriteLine($"One-time pairing code (valid {res.Value.GetProperty("ttlSeconds").GetInt32()}s, max 5 attempts): {res.Value.GetProperty("code").GetString()}");
                    return 0;
                }

            case "peers":
                {
                    if (positional.Length >= 2 && string.Equals(positional[1], "list", StringComparison.OrdinalIgnoreCase))
                    {
                        var res = await SendAsync<JsonElement>(IpcCommands.ListHubPeers, null).ConfigureAwait(false);
                        if (!res.IsSuccess)
                        {
                            return ReportError($"{res.ErrorCode}: {res.ErrorMessage}");
                        }

                        if (asJson) { Console.WriteLine(res.Value.GetRawText()); return 0; }
                        foreach (var p in res.Value.EnumerateArray())
                        {
                            Console.WriteLine($"{p.GetProperty("clientId").GetString()}  {p.GetProperty("name").GetString()}  {p.GetProperty("pairedAtUtc").GetString()}");
                        }

                        return 0;
                    }
                    if (positional.Length == 3 && string.Equals(positional[1], "revoke", StringComparison.OrdinalIgnoreCase))
                    {
                        var res = await SendAsync<JsonElement>(IpcCommands.RevokeHubPeer, new RevokeHubPeerPayload(positional[2])).ConfigureAwait(false);
                        if (!res.IsSuccess)
                        {
                            return ReportError($"{res.ErrorCode}: {res.ErrorMessage}");
                        }

                        if (asJson) { Console.WriteLine(res.Value.GetRawText()); return 0; }
                        Console.WriteLine($"Revoked peer {positional[2]}. Note: revokes TCP 3246 control-plane access only; raw TCP 3240 access is controlled by LAN/WireGuard firewall rules.");
                        return 0;
                    }
                    return ReportError("Usage: etherbus-cli peers list | peers revoke <clientId>");
                }

            case "detach":
                {
                    if (positional.Length != 2)
                    {
                        return ReportError("Usage: etherbus-cli detach <busId>");
                    }

                    var res = await SendAsync<JsonElement>(IpcCommands.ForceDetachHubDevice, new ForceDetachHubDevicePayload(positional[1])).ConfigureAwait(false);
                    if (!res.IsSuccess)
                    {
                        return ReportError($"{res.ErrorCode}: {res.ErrorMessage}");
                    }

                    if (asJson) { Console.WriteLine(res.Value.GetRawText()); return 0; }
                    Console.WriteLine($"Requested kernel disconnect for {positional[1]} (entering Reclaiming state).");
                    return 0;
                }

            case "config":
                {
                    if (positional.Length >= 2 && string.Equals(positional[1], "validate", StringComparison.OrdinalIgnoreCase))
                    {
                        string? filePath = null;
                        for (int i = 2; i < positional.Length - 1; i++)
                        {
                            if (string.Equals(positional[i], "--file", StringComparison.OrdinalIgnoreCase))
                            {
                                filePath = positional[i + 1];
                            }
                        }
                        var res = await SendAsync<JsonElement>(IpcCommands.ValidateHubConfig, new ValidateHubConfigPayload(filePath)).ConfigureAwait(false);
                        if (!res.IsSuccess)
                        {
                            if (asJson)
                            {
                                Console.WriteLine(JsonSerializer.Serialize(new { valid = false, errorCode = res.ErrorCode, errorMessage = res.ErrorMessage }));
                            }
                            else
                            {
                                Console.Error.WriteLine($"INVALID ({res.ErrorCode}): {res.ErrorMessage}");
                            }

                            return 1;
                        }
                        if (asJson)
                        {
                            Console.WriteLine(res.Value.GetRawText());
                        }
                        else
                        {
                            Console.WriteLine($"VALID: {res.Value.GetProperty("path").GetString()} (Role={res.Value.GetProperty("role").GetString()}, Rules={res.Value.GetProperty("rules").GetInt32()})");
                        }

                        return 0;
                    }
                    return ReportError("Usage: etherbus-cli config validate [--file <path>]");
                }

            default:
                return ReportError($"Unknown etherbus-cli command '{positional[0]}'. Run 'etherbus-cli --help'.");
        }
    }

    private static string FormatMetricSeries(string name, IReadOnlyDictionary<string, string> tags)
    {
        if (tags.Count == 0)
        {
            return name;
        }

        string rendered = string.Join(",", tags.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => $"{kv.Key}={kv.Value}"));
        return $"{name}{{{rendered}}}";
    }

    private static int ReportError(string message)
    {
        Console.Error.WriteLine(message);
        return 1;
    }
}
