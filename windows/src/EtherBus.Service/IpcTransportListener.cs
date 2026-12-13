using System.IO.Pipes;
using System.Net.Sockets;
using System.Runtime.Versioning;
using EtherBus.Core;
using Microsoft.Extensions.Logging;

namespace EtherBus.Service;

/// <summary>
/// Hosts platform IPC accept loops (Windows Named Pipe and Linux Unix Domain Socket)
/// with bounded client concurrency, continuous pipe ownership, and per-command dispatch deadlines.
/// </summary>
internal sealed class IpcTransportListener
{
    internal const int MaxConcurrentClients = 8;
    private const int MaxNamedPipeServerInstances = MaxConcurrentClients + 1;

    private readonly ILogger _logger;
    private readonly Func<string?, TimeSpan> _commandTimeoutResolver;

    public IpcTransportListener(ILogger logger, Func<string?, TimeSpan>? commandTimeoutResolver = null)
    {
        _logger = logger;
        _commandTimeoutResolver = commandTimeoutResolver ?? GetCommandTimeout;
    }

    internal static TimeSpan GetCommandTimeout(string? command) =>
        string.Equals(command, IpcCommands.ScanLan, StringComparison.Ordinal)
            ? TimeSpan.FromSeconds(30)
            : TimeSpan.FromSeconds(15);

    public Task RunAsync(
        Func<IpcRequest, CancellationToken, Task<IpcResponse>> dispatchAsync,
        CancellationToken stoppingToken) =>
        OperatingSystem.IsWindows()
            ? RunWindowsNamedPipeAsync(dispatchAsync, stoppingToken)
            : OperatingSystem.IsLinux()
                ? RunUnixDomainSocketAsync(dispatchAsync, stoppingToken)
                : throw new PlatformNotSupportedException("EtherBus supports Windows and Linux IPC.");

    [SupportedOSPlatform("windows")]
    private async Task RunWindowsNamedPipeAsync(
        Func<IpcRequest, CancellationToken, Task<IpcResponse>> dispatchAsync,
        CancellationToken stoppingToken)
    {
        using var concurrencyGate = new SemaphoreSlim(MaxConcurrentClients, MaxConcurrentClients);
        var activeClientTasks = new List<Task>();
        NamedPipeServerStream? listener = null;
        var firstInstance = true;

        _logger.LogInformation("Starting Named Pipe IPC server on \\\\.\\pipe\\{PipeName}", IpcConstants.PipeName);

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var permitAcquired = false;
                try
                {
                    if (listener is null)
                    {
                        listener = PipeSecurityFactory.CreateServerStream(
                            IpcConstants.PipeName,
                            MaxNamedPipeServerInstances,
                            firstInstance);
                        firstInstance = false;
                    }

                    // Keep listener open while waiting for a client slot so the kernel pipe never disappears
                    // even if all active client streams disconnect at once.
                    await concurrencyGate.WaitAsync(stoppingToken).ConfigureAwait(false);
                    permitAcquired = true;

                    await listener.WaitForConnectionAsync(stoppingToken).ConfigureAwait(false);
                    var connectedStream = listener;
                    listener = null;

                    // Create the next listening instance before handing off connectedStream so at least one
                    // owned server handle remains open across the handoff.
                    try
                    {
                        listener = PipeSecurityFactory.CreateServerStream(
                            IpcConstants.PipeName,
                            MaxNamedPipeServerInstances,
                            isFirstInstance: false);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Could not pre-create next Named Pipe listener instance; will retry on next accept.");
                    }

                    permitAcquired = false;
                    var clientTask = RunClientWithPermitAsync(
                        connectedStream,
                        () => connectedStream.IsConnected,
                        dispatchAsync,
                        concurrencyGate,
                        stoppingToken);
                    activeClientTasks.Add(clientTask);
                    activeClientTasks.RemoveAll(t => t.IsCompleted);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    if (permitAcquired)
                        concurrencyGate.Release();
                    break;
                }
                catch (Exception ex)
                {
                    if (listener is not null)
                    {
                        NamedPipeServerStream? replacement = null;
                        if (!firstInstance)
                        {
                            try
                            {
                                replacement = PipeSecurityFactory.CreateServerStream(
                                    IpcConstants.PipeName,
                                    MaxNamedPipeServerInstances,
                                    isFirstInstance: false);
                            }
                            catch
                            {
                                replacement = null;
                            }
                        }
                        listener.Dispose();
                        listener = replacement;
                    }

                    if (permitAcquired)
                        concurrencyGate.Release();

                    _logger.LogError(ex, "Named Pipe accept loop error; backing off briefly.");
                    await Task.Delay(TimeSpan.FromMilliseconds(500), stoppingToken).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            listener?.Dispose();
            if (activeClientTasks.Count > 0)
                await Task.WhenAll(activeClientTasks).ConfigureAwait(false);
        }
    }

    [SupportedOSPlatform("linux")]
    private async Task RunUnixDomainSocketAsync(
        Func<IpcRequest, CancellationToken, Task<IpcResponse>> dispatchAsync,
        CancellationToken stoppingToken)
    {
        var endpoint = new UnixIpcEndpoint();
        using var ownership = endpoint.AcquireOwnership();
        await endpoint.RemoveStaleSocketAsync(stoppingToken).ConfigureAwait(false);

        using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(endpoint.SocketPath));
        endpoint.SetSocketPermissions();
        listener.Listen(MaxConcurrentClients);

        _logger.LogInformation("Starting Unix Domain Socket IPC server on {SocketPath}", endpoint.SocketPath);
        if (endpoint.ServiceUid == 0 && endpoint.ControlGroup is null)
            _logger.LogWarning("The etherbus group is absent; IPC access is restricted to root.");

        using var concurrencyGate = new SemaphoreSlim(MaxConcurrentClients, MaxConcurrentClients);
        var activeClientTasks = new List<Task>();

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                await concurrencyGate.WaitAsync(stoppingToken).ConfigureAwait(false);
                var permitHeld = true;
                try
                {
                    var clientSocket = await listener.AcceptAsync(stoppingToken).ConfigureAwait(false);
                    var authorized = endpoint.Authorize(clientSocket);
                    if (!authorized.IsSuccess || !authorized.Value)
                    {
                        clientSocket.Dispose();
                        _logger.LogWarning("Rejected Unix IPC peer: {Reason}",
                            authorized.IsSuccess ? "UID/group is not authorized." : authorized.ErrorMessage);
                        continue;
                    }

                    var stream = new NetworkStream(clientSocket, ownsSocket: true);
                    permitHeld = false;
                    var task = RunClientWithPermitAsync(
                        stream,
                        () => clientSocket.Connected,
                        dispatchAsync,
                        concurrencyGate,
                        stoppingToken);
                    activeClientTasks.Add(task);
                    activeClientTasks.RemoveAll(t => t.IsCompleted);
                }
                finally
                {
                    if (permitHeld)
                        concurrencyGate.Release();
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Clean shutdown
        }
        finally
        {
            if (activeClientTasks.Count > 0)
                await Task.WhenAll(activeClientTasks).ConfigureAwait(false);
            if (File.Exists(endpoint.SocketPath))
                File.Delete(endpoint.SocketPath);
        }
    }

    private async Task RunClientWithPermitAsync(
        Stream stream,
        Func<bool> isConnected,
        Func<IpcRequest, CancellationToken, Task<IpcResponse>> dispatchAsync,
        SemaphoreSlim concurrencyGate,
        CancellationToken ct)
    {
        try
        {
            await HandleStreamClientAsync(stream, isConnected, dispatchAsync, ct).ConfigureAwait(false);
        }
        finally
        {
            concurrencyGate.Release();
        }
    }

    internal async Task HandleStreamClientAsync(
        Stream stream,
        Func<bool> isConnected,
        Func<IpcRequest, CancellationToken, Task<IpcResponse>> dispatchAsync,
        CancellationToken ct)
    {
        await using (stream.ConfigureAwait(false))
        {
            try
            {
                while (isConnected() && !ct.IsCancellationRequested)
                {
                    using var readDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    readDeadline.CancelAfter(TimeSpan.FromSeconds(15));
                    var readRes = await IpcFraming.ReadFrameAsync<IpcRequest>(stream, readDeadline.Token).ConfigureAwait(false);
                    if (!readRes.IsSuccess)
                    {
                        if (readRes.ErrorCode != "EOF" && !readDeadline.IsCancellationRequested)
                            _logger.LogWarning("Closing IPC client due to framing error {Code}: {Msg}", readRes.ErrorCode, readRes.ErrorMessage);
                        break;
                    }

                    var request = readRes.Value!;
                    IpcResponse response;
                    using (var dispatchDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct))
                    {
                        dispatchDeadline.CancelAfter(_commandTimeoutResolver(request.Command));
                        try
                        {
                            response = await dispatchAsync(request, dispatchDeadline.Token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                        {
                            _logger.LogWarning("IPC command {Command} (request {RequestId}) timed out.", request.Command, request.RequestId);
                            response = new IpcResponse(
                                request.RequestId,
                                false,
                                "COMMAND_TIMEOUT",
                                $"Command '{request.Command}' timed out.");
                        }
                    }

                    using var writeDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    writeDeadline.CancelAfter(TimeSpan.FromSeconds(5));
                    await IpcFraming.WriteFrameAsync(stream, response, writeDeadline.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) when (ex is IOException or SocketException)
            {
                _logger.LogDebug(ex, "IPC client disconnected.");
            }
        }
    }
}
