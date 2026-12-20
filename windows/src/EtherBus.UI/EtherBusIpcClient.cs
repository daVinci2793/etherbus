using System.IO.Pipes;
using System.Security.Principal;
using System.Text.Json;
using EtherBus.Core;
using Microsoft.Win32.SafeHandles;

namespace EtherBus.UI;

public sealed class EtherBusIpcClient(
    string pipeName = IpcConstants.PipeName,
    Func<SafePipeHandle, PipeServerVerdict>? serverVerifier = null)
{
    private readonly string _pipeName = pipeName;
    private readonly Func<SafePipeHandle, PipeServerVerdict>? _serverVerifier = serverVerifier;

    /// <summary>Process id of the ephemeral service this UI launched, when one is running.</summary>
    public Func<uint?>? OwnedSidecarPid { get; set; }

    private PipeServerVerdict VerifyServer(SafePipeHandle pipe) =>
        _serverVerifier is { } custom ? custom(pipe) : WindowsPipeServerVerifier.Verify(pipe, OwnedSidecarPid?.Invoke());

    public Task<Result<ServiceHealth>> GetHealthAsync(CancellationToken ct = default) =>
        SendAsync<ServiceHealth>(IpcCommands.GetHealth, null, ct);

    public Task<Result<ServiceSnapshot>> GetSnapshotAsync(CancellationToken ct = default) =>
        SendAsync<ServiceSnapshot>(IpcCommands.GetSnapshot, null, ct);

    public Task<Result<DiscoveredHost>> QueryHostAsync(string serverIp, CancellationToken ct = default) =>
        SendAsync<DiscoveredHost>(IpcCommands.QueryHost, new QueryHostPayload(serverIp), ct);

    public Task<Result<JsonElement>> RemoveHostAsync(string serverIp, CancellationToken ct = default) =>
        SendAsync<JsonElement>(IpcCommands.RemoveHost, new QueryHostPayload(serverIp), ct);

    public Task<Result<JsonElement>> AttachDeviceAsync(string serverIp, string busId, string? description = null, CancellationToken ct = default) =>
        SendAsync<JsonElement>(IpcCommands.AttachDevice, new AttachDevicePayload(serverIp, busId, description), ct);

    public Task<Result<JsonElement>> DetachPortAsync(int port, CancellationToken ct = default) =>
        SendAsync<JsonElement>(IpcCommands.DetachPort, new DetachPortPayload(port), ct);

    public Task<Result<FavoriteSaveResponse>> SaveFavoriteAsync(SavedFavorite favorite, CancellationToken ct = default) =>
        SendAsync<FavoriteSaveResponse>(IpcCommands.SaveFavorite, favorite, ct);

    public Task<Result<ControlIdentity>> InspectControlIdentityAsync(string host, CancellationToken ct = default) =>
        SendAsync<ControlIdentity>(IpcCommands.InspectControlIdentity, new QueryHostPayload(host), ct);

    public Task<Result<PairedHost>> PairHostAsync(PairHostPayload payload, CancellationToken ct = default) =>
        SendAsync<PairedHost>(IpcCommands.PairHost, payload, ct);

    public Task<Result<IReadOnlyList<PairedHost>>> ListPairedHostsAsync(CancellationToken ct = default) =>
        SendAsync<IReadOnlyList<PairedHost>>(IpcCommands.ListPairedHosts, null, ct);

    public Task<Result<IReadOnlyList<PairedHost>>> VerifyPairedHostsAsync(CancellationToken ct = default) =>
        SendAsync<IReadOnlyList<PairedHost>>(IpcCommands.VerifyPairedHosts, null, ct);

    public Task<Result<JsonElement>> ForgetHostAsync(ForgetHostPayload payload, CancellationToken ct = default) =>
        SendAsync<JsonElement>(IpcCommands.ForgetHost, payload, ct);

    public Task<Result<ServiceConfig>> SetHostNicknameAsync(string fingerprint, string? nickname, CancellationToken ct = default) =>
        SendAsync<ServiceConfig>(IpcCommands.SetHostNickname, new SetHostNicknamePayload(fingerprint, nickname), ct);

    public Task<Result<MigrateHostAddressResult>> MigrateHostAddressAsync(
        string fingerprint,
        string oldHost,
        string newHost,
        bool keepOldAlias = false,
        CancellationToken ct = default) =>
        SendAsync<MigrateHostAddressResult>(
            IpcCommands.MigrateHostAddress,
            new MigrateHostAddressPayload(fingerprint, oldHost, newHost, keepOldAlias),
            ct,
            commandTimeout: TimeSpan.FromSeconds(25));

    public Task<Result<LocalMetricsSnapshot>> GetMetricsAsync(CancellationToken ct = default) =>
        SendAsync<LocalMetricsSnapshot>(IpcCommands.GetMetrics, null, ct);

    public Task<Result<RemoteHostMetricsSummary>> QueryRemoteMetricsAsync(string serverIp, CancellationToken ct = default) =>
        SendAsync<RemoteHostMetricsSummary>(IpcCommands.QueryRemoteMetrics, new QueryHostPayload(serverIp), ct);

    public Task<Result<JsonElement>> RemoveFavoriteAsync(string serverIp, string busId, string? hardwareId = null, CancellationToken ct = default) =>
        SendAsync<JsonElement>(IpcCommands.RemoveFavorite, new RemoveFavoritePayload(serverIp, busId, hardwareId), ct);

    public Task<Result<ServiceConfig>> GetConfigAsync(CancellationToken ct = default) =>
        SendAsync<ServiceConfig>(IpcCommands.GetConfig, null, ct);

    public Task<Result<ServiceConfig>> UpdateConfigAsync(ServiceConfig config, CancellationToken ct = default) =>
        SendAsync<ServiceConfig>(IpcCommands.UpdateConfig, config, ct);

    public Task<Result<ScanLanResult>> ScanLanAsync(CancellationToken ct = default) =>
        SendAsync<ScanLanResult>(IpcCommands.ScanLan, null, ct);

    public Task<Result<DriverStatus>> GetDriverStatusAsync(CancellationToken ct = default) =>
        SendAsync<DriverStatus>(IpcCommands.GetDriverStatus, null, ct);

    public Task<Result<GamepadSlotsResponse>> GetGamepadSlotsAsync(CancellationToken ct = default) =>
        SendAsync<GamepadSlotsResponse>(IpcCommands.GetGamepadSlots, null, ct);

    public Task<Result<GamepadSlotsResponse>> ConfigureGamepadSlotsAsync(IReadOnlyList<GamepadSlotConfig> slots, CancellationToken ct = default) =>
        SendAsync<GamepadSlotsResponse>(IpcCommands.ConfigureGamepadSlots, new ConfigureGamepadSlotsPayload(slots), ct);

    public Task<Result<JsonElement>> NeutralizeSlotAsync(int slotIndex, CancellationToken ct = default) =>
        SendAsync<JsonElement>(IpcCommands.NeutralizeSlot, new NeutralizeSlotPayload(slotIndex), ct);

    public Task<Result<GamepadLiveStatesResponse>> GetGamepadLiveStatesAsync(CancellationToken ct = default) =>
        SendAsync<GamepadLiveStatesResponse>(IpcCommands.GetGamepadLiveStates, null, ct);

    public Task<Result<JsonElement>> TestGamepadRumbleAsync(int slotIndex, byte largeMotor, byte smallMotor, int durationMs = 400, CancellationToken ct = default) =>
        SendAsync<JsonElement>(IpcCommands.TestGamepadRumble, new TestGamepadRumblePayload(slotIndex, largeMotor, smallMotor, durationMs), ct);

    private async Task<Result<T>> SendAsync<T>(string command, object? payload, CancellationToken ct, TimeSpan? commandTimeout = null)
    {
        try
        {
            using var pipe = new NamedPipeClientStream(
                serverName: ".",
                pipeName: _pipeName,
                direction: PipeDirection.InOut,
                options: PipeOptions.Asynchronous,
                impersonationLevel: TokenImpersonationLevel.Identification);

            using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                connectCts.CancelAfter(TimeSpan.FromMilliseconds(1500));
                try
                {
                    await pipe.ConnectAsync(connectCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    return Result<T>.Fail("SERVICE_UNAVAILABLE", "EtherBus background service is not running.");
                }
            }

            if (VerifyServer(pipe.SafePipeHandle) != PipeServerVerdict.Trusted)
            {
                return Result<T>.Fail("PIPE_SERVER_UNTRUSTED", "The EtherBus pipe is served by an unrecognized process. The request was not sent.");
            }

            using var cmdCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cmdCts.CancelAfter(commandTimeout ?? TimeSpan.FromSeconds(10));

            string requestId = Guid.NewGuid().ToString("N");
            string? payloadJson = payload is null ? null : JsonSerializer.Serialize(payload, IpcFraming.JsonOptions);
            await IpcFraming.WriteFrameAsync(pipe, new IpcRequest(requestId, command, payloadJson), cmdCts.Token).ConfigureAwait(false);

            var responseRes = await IpcFraming.ReadFrameAsync<IpcResponse>(pipe, cmdCts.Token).ConfigureAwait(false);
            if (!responseRes.IsSuccess)
            {
                return Result<T>.Fail(responseRes.ErrorCode, responseRes.ErrorMessage);
            }

            var resp = responseRes.Value!;
            if (!resp.Ok)
            {
                return Result<T>.Fail(resp.ErrorCode ?? "SERVICE_ERROR", resp.ErrorMessage ?? "Service error.");
            }

            if (string.IsNullOrWhiteSpace(resp.PayloadJson))
            {
                return Result<T>.Fail("EMPTY_PAYLOAD", "Service returned an empty payload.");
            }

            var value = JsonSerializer.Deserialize<T>(resp.PayloadJson, IpcFraming.JsonOptions);
            return value is null
                ? Result<T>.Fail("DESERIALIZE_NULL", "Could not deserialize response.")
                : Result<T>.Ok(value);
        }
        catch (TimeoutException)
        {
            return Result<T>.Fail("SERVICE_UNAVAILABLE", "EtherBus background service is not running.");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return Result<T>.Fail("COMMAND_TIMEOUT", $"Command '{command}' timed out waiting for a response.");
        }
        catch (Exception ex)
        {
            return Result<T>.Fail("IPC_ERROR", ex.Message);
        }
    }
}
