using System.IO.Pipes;
using System.Net.Sockets;
using System.Runtime.Versioning;
using EtherBus.Core;
using EtherBus.Service.Observability;

namespace EtherBus.Service;

/// <summary>
/// Hosts platform IPC accept loops (Windows Named Pipe and Linux Unix Domain Socket)
/// with bounded client concurrency, continuous pipe ownership, and per-command dispatch deadlines.
/// </summary>
internal sealed class IpcTransportListener(ILogger logger, Func<string?, TimeSpan>? commandTimeoutResolver = null)
{
    internal const int MaxConcurrentClients = 8;
    private const int MaxNamedPipeServerInstances = MaxConcurrentClients + 1;

    private readonly ILogger _logger = logger;
    private readonly Func<string?, TimeSpan> _commandTimeoutResolver = commandTimeoutResolver ?? GetCommandTimeout;

    internal static TimeSpan GetCommandTimeout(string? command) =>
        string.Equals(command, IpcCommands.ScanLan, StringComparison.Ordinal)
            ? TimeSpan.FromSeconds(30)
            : TimeSpan.FromSeconds(15);

    public Task RunAsync(
        Func<IpcRequest, IpcPeerIdentity?, CancellationToken, Task<IpcResponse>> dispatchAsync,
        CancellationToken stoppingToken) =>
        OperatingSystem.IsWindows()
            ? RunWindowsNamedPipeAsync(dispatchAsync, stoppingToken)
            : OperatingSystem.IsLinux()
                ? RunUnixDomainSocketAsync(dispatchAsync, stoppingToken)
                : throw new PlatformNotSupportedException("EtherBus supports Windows and Linux IPC.");

    [SupportedOSPlatform("windows")]
    private async Task RunWindowsNamedPipeAsync(
        Func<IpcRequest, IpcPeerIdentity?, CancellationToken, Task<IpcResponse>> dispatchAsync,
        CancellationToken stoppingToken)
    {
        using var concurrencyGate = new SemaphoreSlim(MaxConcurrentClients, MaxConcurrentClients);
        var activeClientTasks = new List<Task>();
        NamedPipeServerStream? listener = null;
        bool firstInstance = true;

        EtherBusLog.IpcNamedPipeStarting(_logger, $@"\\.\pipe\{IpcConstants.PipeName}");

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                bool permitAcquired = false;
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
                        EtherBusLog.IpcNamedPipePreCreateFailed(_logger, ex);
                    }

                    permitAcquired = false;
                    var clientTask = RunClientWithPermitAsync(
                        connectedStream,
                        () => connectedStream.IsConnected,
                        () => ResolveWindowsPipePeerIdentity(connectedStream),
                        dispatchAsync,
                        concurrencyGate,
                        stoppingToken);
                    activeClientTasks.Add(clientTask);
                    activeClientTasks.RemoveAll(t => t.IsCompleted);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    if (permitAcquired)
                    {
                        concurrencyGate.Release();
                    }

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
                    {
                        concurrencyGate.Release();
                    }

                    EtherBusLog.IpcNamedPipeAcceptError(_logger, ex);
                    await Task.Delay(TimeSpan.FromMilliseconds(500), stoppingToken).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            listener?.Dispose();
            if (activeClientTasks.Count > 0)
            {
                await Task.WhenAll(activeClientTasks).ConfigureAwait(false);
            }
        }
    }

    [SupportedOSPlatform("windows")]
    private static IpcPeerIdentity? ResolveWindowsPipePeerIdentity(NamedPipeServerStream stream)
    {
        try
        {
            bool isAdmin = false;
            stream.RunAsClient(() =>
            {
                using var id = System.Security.Principal.WindowsIdentity.GetCurrent();
                var principal = new System.Security.Principal.WindowsPrincipal(id);
                isAdmin = principal.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
            });
            return new IpcPeerIdentity(IsAdmin: isAdmin, Uid: null, Gid: null);
        }
        catch
        {
            return null;
        }
    }

    [SupportedOSPlatform("linux")]
    private async Task RunUnixDomainSocketAsync(
        Func<IpcRequest, IpcPeerIdentity?, CancellationToken, Task<IpcResponse>> dispatchAsync,
        CancellationToken stoppingToken)
    {
        var endpoint = new UnixIpcEndpoint();
        using var ownership = endpoint.AcquireOwnership();
        await endpoint.RemoveStaleSocketAsync(stoppingToken).ConfigureAwait(false);

        using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(endpoint.SocketPath));
        endpoint.SetSocketPermissions();
        listener.Listen(MaxConcurrentClients);

        EtherBusLog.IpcUnixSocketStarting(_logger, endpoint.SocketPath);
        if (endpoint.ServiceUid == 0 && endpoint.ControlGroup is null)
        {
            EtherBusLog.IpcGroupAbsent(_logger);
        }

        using var concurrencyGate = new SemaphoreSlim(MaxConcurrentClients, MaxConcurrentClients);
        var activeClientTasks = new List<Task>();

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                await concurrencyGate.WaitAsync(stoppingToken).ConfigureAwait(false);
                bool permitHeld = true;
                try
                {
                    var clientSocket = await listener.AcceptAsync(stoppingToken).ConfigureAwait(false);
                    var authorized = endpoint.AuthorizeWithIdentity(clientSocket);
                    if (!authorized.IsSuccess)
                    {
                        clientSocket.Dispose();
                        EtherBusLog.IpcUnixPeerRejected(_logger, authorized.ErrorMessage);
                        continue;
                    }

                    var stream = new NetworkStream(clientSocket, ownsSocket: true);
                    permitHeld = false;
                    var unixPeer = authorized.Value;
                    var task = RunClientWithPermitAsync(
                        stream,
                        () => clientSocket.Connected,
                        () => unixPeer,
                        dispatchAsync,
                        concurrencyGate,
                        stoppingToken);
                    activeClientTasks.Add(task);
                    activeClientTasks.RemoveAll(t => t.IsCompleted);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    EtherBusLog.IpcUnixAcceptError(_logger, ex);
                    await Task.Delay(TimeSpan.FromMilliseconds(500), stoppingToken).ConfigureAwait(false);
                }
                finally
                {
                    if (permitHeld)
                    {
                        concurrencyGate.Release();
                    }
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
            {
                await Task.WhenAll(activeClientTasks).ConfigureAwait(false);
            }

            if (File.Exists(endpoint.SocketPath))
            {
                File.Delete(endpoint.SocketPath);
            }
        }
    }

    private async Task RunClientWithPermitAsync(
        Stream stream,
        Func<bool> isConnected,
        Func<IpcPeerIdentity?> resolvePeerIdentity,
        Func<IpcRequest, IpcPeerIdentity?, CancellationToken, Task<IpcResponse>> dispatchAsync,
        SemaphoreSlim concurrencyGate,
        CancellationToken ct)
    {
        try
        {
            IpcPeerIdentity? cachedPeer = null;
            bool peerResolved = false;
            await HandleStreamClientAsync(stream, isConnected, (req, token) =>
            {
                // Resolve after first frame read (required by Windows NamedPipeServerStream.RunAsClient).
                if (!peerResolved)
                {
                    cachedPeer = resolvePeerIdentity();
                    peerResolved = true;
                }
                return dispatchAsync(req, cachedPeer, token);
            }, ct).ConfigureAwait(false);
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
                        {
                            EtherBusLog.IpcFramingError(_logger, readRes.ErrorCode, readRes.ErrorMessage);
                        }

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
                            string safeCmd = CorrelationIdPolicy.NormalizeIpcCommandTag(request.Command);
                            string safeId = CorrelationIdPolicy.Resolve(request.RequestId);
                            EtherBusLog.IpcCommandTimedOut(_logger, safeCmd, safeId);
                            response = new IpcResponse(
                                request.RequestId,
                                false,
                                "COMMAND_TIMEOUT",
                                $"Command '{safeCmd}' timed out.");
                        }
                    }

                    using var writeDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    writeDeadline.CancelAfter(TimeSpan.FromSeconds(5));
                    await IpcFraming.WriteEncodedFrameAsync(
                        stream,
                        IpcFraming.EncodeResponseFrameBounded(response),
                        writeDeadline.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) when (ex is IOException or SocketException)
            {
                EtherBusLog.IpcClientDisconnected(_logger, ex);
            }
        }
    }
}
