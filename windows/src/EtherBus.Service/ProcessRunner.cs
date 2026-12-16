using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using EtherBus.Core;

namespace EtherBus.Service;

internal static class ProcessRunner
{
    internal sealed record Output(int ExitCode, string StandardOutput, string StandardError);

    internal static async Task<Result<string>> RunAsync(Process process, TimeSpan timeout, CancellationToken ct)
    {
        var result = await RunCapturedAsync(process, timeout, ct).ConfigureAwait(false);
        if (!result.IsSuccess)
        {
            return Result<string>.Fail(result.ErrorCode, result.ErrorMessage);
        }

        var output = result.Value!;
        return output.ExitCode == 0
            ? Result<string>.Ok(output.StandardOutput)
            : Result<string>.Fail("USBIP_ERROR",
                string.IsNullOrWhiteSpace(output.StandardError) ? output.StandardOutput : output.StandardError);
    }

    internal static async Task<Result<Output>> RunCapturedAsync(Process process, TimeSpan timeout, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lifetime.CancelAfter(timeout);
        try
        {
            if (!process.Start())
            {
                return Result<Output>.Fail("PROC_START_FAILED", "The process did not start.");
            }
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
        {
            return Result<Output>.Fail("PROC_START_FAILED", ex.Message);
        }

        var stdoutTask = ReadBoundedAsync(process.StandardOutput, lifetime);
        var stderrTask = ReadBoundedAsync(process.StandardError, lifetime);
        try
        {
            await Task.WhenAll(process.WaitForExitAsync(lifetime.Token), stdoutTask, stderrTask).ConfigureAwait(false);
            return Result<Output>.Ok(new Output(process.ExitCode, stdoutTask.Result.Trim(), stderrTask.Result.Trim()));
        }
        catch (Exception failure) when (failure is OperationCanceledException or IOException)
        {
            lifetime.Cancel();
            string? cleanupError = null;
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }

                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await process.WaitForExitAsync(cleanup.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or OperationCanceledException)
            {
                cleanupError = ex.Message;
            }
            finally
            {
                try { await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false); }
                catch (Exception ex) when (ex is OperationCanceledException or IOException) { }
            }

            ct.ThrowIfCancellationRequested();
            if (cleanupError is not null)
            {
                return Result<Output>.Fail("PROC_TERMINATION_FAILED", $"Process termination failed: {cleanupError}");
            }

            if (failure is IOException)
            {
                return Result<Output>.Fail("PROC_OUTPUT_ERROR", failure.Message);
            }

            return Result<Output>.Fail("USBIP_TIMEOUT", $"Process did not finish within {timeout.TotalSeconds:g} seconds.");
        }
    }

    private static async Task<string> ReadBoundedAsync(StreamReader reader, CancellationTokenSource lifetime)
    {
        const int maxCharacters = 256 * 1024;
        var output = new StringBuilder();
        char[] buffer = new char[4096];
        try
        {
            while (await reader.ReadAsync(buffer.AsMemory(), lifetime.Token).ConfigureAwait(false) is var count && count > 0)
            {
                if (output.Length + count > maxCharacters)
                {
                    throw new IOException($"Process output exceeded {maxCharacters} characters.");
                }

                output.Append(buffer, 0, count);
            }
            return output.ToString();
        }
        catch (IOException)
        {
            lifetime.Cancel();
            throw;
        }
    }
}
