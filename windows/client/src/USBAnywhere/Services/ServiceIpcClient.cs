using System.IO.Pipes;
using System.Security.Principal;
using System.Text.Json;
using EtherBus.Core;

namespace USBAnywhere.Services;

/// <summary>
/// Non-elevated Named Pipe IPC client used by the thin WPF Fluent UI to communicate
/// with the Session 0 EtherBus.Service daemon over \\.\pipe\EtherBus.Control.v1.
/// </summary>
public sealed class ServiceIpcClient
{
    private readonly string _pipeName;

    public ServiceIpcClient(string pipeName = IpcConstants.PipeName)
    {
        _pipeName = pipeName;
    }

    public Task<Result<ServiceHealth>> GetHealthAsync(CancellationToken ct = default) =>
        SendAsync<ServiceHealth>(IpcCommands.GetHealth, null, ct);

    public Task<Result<ServiceSnapshot>> GetSnapshotAsync(CancellationToken ct = default) =>
        SendAsync<ServiceSnapshot>(IpcCommands.GetSnapshot, null, ct);

    public Task<Result<DiscoveredHost>> QueryHostAsync(string serverIp, CancellationToken ct = default) =>
        SendAsync<DiscoveredHost>(IpcCommands.QueryHost, new QueryHostPayload(serverIp), ct);

    public Task<Result<JsonElement>> AttachDeviceAsync(string serverIp, string busId, string? description = null, CancellationToken ct = default) =>
        SendAsync<JsonElement>(IpcCommands.AttachDevice, new AttachDevicePayload(serverIp, busId, description), ct);

    public Task<Result<JsonElement>> DetachPortAsync(int port, CancellationToken ct = default) =>
        SendAsync<JsonElement>(IpcCommands.DetachPort, new DetachPortPayload(port), ct);

    private async Task<Result<T>> SendAsync<T>(string command, object? payload, CancellationToken ct)
    {
        try
        {
            using var pipe = new NamedPipeClientStream(
                serverName: ".",
                pipeName: _pipeName,
                direction: PipeDirection.InOut,
                options: PipeOptions.Asynchronous,
                impersonationLevel: TokenImpersonationLevel.Identification);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(3));
            await pipe.ConnectAsync(timeoutCts.Token).ConfigureAwait(false);

            var requestId = Guid.NewGuid().ToString("N");
            var payloadJson = payload is null ? null : JsonSerializer.Serialize(payload, IpcFraming.JsonOptions);
            await IpcFraming.WriteFrameAsync(pipe, new IpcRequest(requestId, command, payloadJson), timeoutCts.Token).ConfigureAwait(false);

            var responseRes = await IpcFraming.ReadFrameAsync<IpcResponse>(pipe, timeoutCts.Token).ConfigureAwait(false);
            if (!responseRes.IsSuccess)
                return Result<T>.Fail(responseRes.ErrorCode, responseRes.ErrorMessage);

            var resp = responseRes.Value!;
            if (!resp.Ok)
                return Result<T>.Fail(resp.ErrorCode ?? "SERVICE_ERROR", resp.ErrorMessage ?? "Service command failed.");

            if (string.IsNullOrWhiteSpace(resp.PayloadJson))
                return Result<T>.Fail("EMPTY_PAYLOAD", "Service returned an empty payload.");

            var value = JsonSerializer.Deserialize<T>(resp.PayloadJson, IpcFraming.JsonOptions);
            return value is null
                ? Result<T>.Fail("DESERIALIZE_NULL", "Could not deserialize service response.")
                : Result<T>.Ok(value);
        }
        catch (TimeoutException)
        {
            return Result<T>.Fail("SERVICE_UNAVAILABLE", "USBAnywhere Service is not running.");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return Result<T>.Fail("SERVICE_UNAVAILABLE", "Timed out connecting to USBAnywhere Service.");
        }
        catch (Exception ex)
        {
            return Result<T>.Fail("IPC_ERROR", ex.Message);
        }
    }
}
