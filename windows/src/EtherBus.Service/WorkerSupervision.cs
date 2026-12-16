using EtherBus.Service.Observability;

namespace EtherBus.Service;

internal static class WorkerSupervision
{
    internal static async Task RunAsync(
        Func<CancellationToken, Task> run,
        ILogger logger,
        CancellationToken stoppingToken,
        Action<int>? terminate = null)
    {
        try
        {
            await run(stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            EtherBusLog.FatalWorkerFailure(logger, ex);
            terminate ??= Environment.Exit;
            terminate(1);
        }
    }
}
