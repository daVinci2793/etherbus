using Microsoft.Extensions.Logging;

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
            logger.LogCritical(ex, "Fatal service worker failure; exiting with code 1 for SCM/systemd recovery.");
            terminate ??= Environment.Exit;
            terminate(1);
        }
    }
}
