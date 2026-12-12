using System.IO.Pipes;
using System.Security.Principal;
using System.Text.Json;
using EtherBus.Core;

namespace EtherBus.Service;

internal static class ControlCommandLine
{
    private static readonly string[] Commands = ["--pair", "--unpair", "--forget-local", "--list-paired"];

    internal static bool IsRequested(string[] args) => args.Any(a => Commands.Contains(a, StringComparer.Ordinal));

    internal static async Task<int> RunAsync(string[] args)
    {
        if (args.Length == 1 && args[0] == "--list-paired")
        {
            var result = await SendAsync<PairedHost[]>(IpcCommands.ListPairedHosts, null);
            if (!result.IsSuccess) return ReportError(result.ErrorMessage);
            foreach (var host in result.Value!)
                Console.WriteLine($"{string.Join(", ", host.Hosts)}  {host.Fingerprint}  {host.PairedAt:O}");
            return 0;
        }
        if (args.Length != 2 || !Commands.Take(3).Contains(args[0], StringComparer.Ordinal))
            return ReportError("Usage: EtherBus.Service --pair HOST | --unpair HOST | --forget-local HOST | --list-paired");
        var address = DeviceLifecycleEngine.ValidateHostAddress(args[1]);
        if (!address.IsSuccess) return ReportError(address.ErrorMessage);
        var hostName = address.Value!;
        if (args[0] != "--pair")
        {
            var forgotten = await SendAsync<JsonElement>(IpcCommands.ForgetHost, new ForgetHostPayload(hostName, args[0] == "--forget-local"));
            if (!forgotten.IsSuccess) return ReportError(forgotten.ErrorMessage);
            Console.WriteLine(args[0] == "--forget-local" ? "Local pairing removed. Revoke this PC in Android Settings as well." : "Host unpaired.");
            return 0;
        }

        Console.WriteLine("On Android, open Settings > Pair a PC. Pair only over a trusted connection.");
        var inspected = await SendAsync<ControlIdentity>(IpcCommands.InspectControlIdentity, new QueryHostPayload(hostName));
        if (!inspected.IsSuccess) return ReportError(inspected.ErrorMessage);
        Console.WriteLine("TLS certificate fingerprint:");
        Console.WriteLine(string.Join(" ", inspected.Value!.Fingerprint.Chunk(8).Select(chars => new string(chars))));
        Console.Write("Compare the ENTIRE fingerprint with Android. Type MATCH to continue: ");
        if (!string.Equals(Console.ReadLine(), "MATCH", StringComparison.Ordinal)) return ReportError("Pairing cancelled.");
        Console.Write("Android six-digit code (hidden): ");
        var code = ReadCode();
        var paired = await SendAsync<PairedHost>(IpcCommands.PairHost, new PairHostPayload(hostName, inspected.Value.Fingerprint, code));
        if (!paired.IsSuccess) return ReportError(paired.ErrorMessage);
        Console.WriteLine("Host paired.");
        return 0;
    }

    private static string ReadCode()
    {
        if (Console.IsInputRedirected) return Console.ReadLine() ?? "";
        var buffer = new List<char>(6);
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter) { Console.WriteLine(); return new string(buffer.ToArray()); }
            if (key.Key == ConsoleKey.Escape) { Console.WriteLine(); return ""; }
            if (key.Key == ConsoleKey.Backspace && buffer.Count > 0) buffer.RemoveAt(buffer.Count - 1);
            else if (key.KeyChar is >= '0' and <= '9' && buffer.Count < 6) buffer.Add(key.KeyChar);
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
                try { await pipe.ConnectAsync(deadline.Token); }
                catch { pipe.Dispose(); throw; }
                stream = pipe;
            }
            else if (OperatingSystem.IsLinux()) stream = await UnixIpcEndpoint.ConnectClientAsync(deadline.Token);
            else return Result<T>.Fail("PLATFORM", "Unsupported platform.");
            await using (stream)
            {
                var request = new IpcRequest(Guid.NewGuid().ToString("N"), command,
                    payload is null ? null : JsonSerializer.Serialize(payload, IpcFraming.JsonOptions));
                await IpcFraming.WriteFrameAsync(stream, request, deadline.Token);
                var read = await IpcFraming.ReadFrameAsync<IpcResponse>(stream, deadline.Token);
                if (!read.IsSuccess) return Result<T>.Fail(read.ErrorCode, read.ErrorMessage);
                if (!read.Value!.Ok) return Result<T>.Fail(read.Value.ErrorCode!, read.Value.ErrorMessage!);
                var value = JsonSerializer.Deserialize<T>(read.Value.PayloadJson!, IpcFraming.JsonOptions);
                return value is null ? Result<T>.Fail("IPC_RESPONSE", "Service returned an invalid response.") : Result<T>.Ok(value);
            }
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or OperationCanceledException or JsonException or System.Net.Sockets.SocketException)
        {
            return Result<T>.Fail("IPC_UNAVAILABLE", "Cannot contact EtherBus. Start the service and check your local IPC permissions.");
        }
    }

    private static int ReportError(string message)
    {
        Console.Error.WriteLine(message);
        return 1;
    }
}
