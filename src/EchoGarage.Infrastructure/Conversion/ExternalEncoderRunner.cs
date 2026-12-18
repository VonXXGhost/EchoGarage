using System.ComponentModel;
using System.Diagnostics;

namespace EchoGarage.Infrastructure.Conversion;

internal sealed record ExternalToolResult(int ExitCode, string StandardOutput, string StandardError)
{
    public bool Succeeded => ExitCode == 0;
}

/// <summary>Runs a command-line encoder/decoder without showing a console window.</summary>
internal sealed class ExternalEncoderRunner
{
    private static readonly TimeSpan KillExitWaitTimeout = TimeSpan.FromSeconds(3);

    public async Task<ExternalToolResult> RunAsync(
        string executablePath,
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var startInfo = new ProcessStartInfo
        {
            FileName = executablePath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = new Process { StartInfo = startInfo };
        process.Start();

        // Pass CancellationToken.None so stdout/stderr readers finish naturally when the child
        // process exits (or is terminated) rather than abandoning open pipe handles on cancel.
        var stdoutTask = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var stderrTask = process.StandardError.ReadToEndAsync(CancellationToken.None);

        try
        {
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            var outputs = await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false);
            return new ExternalToolResult(process.ExitCode, outputs[0], outputs[1]);
        }
        catch (OperationCanceledException)
        {
            await TerminateAndWaitAsync(process, stdoutTask, stderrTask).ConfigureAwait(false);
            throw;
        }
        catch
        {
            await TerminateAndWaitAsync(process, stdoutTask, stderrTask).ConfigureAwait(false);
            throw;
        }
    }

    private static async Task TerminateAndWaitAsync(
        Process process,
        Task<string> stdoutTask,
        Task<string> stderrTask)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (InvalidOperationException)
        {
            // Process already exited.
        }
        catch (Win32Exception)
        {
            // Access denied or process is already terminating.
        }

        try
        {
            using var exitTimeoutCts = new CancellationTokenSource(KillExitWaitTimeout);
            await process.WaitForExitAsync(exitTimeoutCts.Token).ConfigureAwait(false);
        }
        catch
        {
            // Bounded wait so file handles are released before temp cleanup without hanging forever.
        }

        await ObserveStreamTasksAsync(stdoutTask, stderrTask).ConfigureAwait(false);
    }

    private static async Task ObserveStreamTasksAsync(Task<string> stdoutTask, Task<string> stderrTask)
    {
        try
        {
            using var drainTimeoutCts = new CancellationTokenSource(KillExitWaitTimeout);
            await Task.WhenAll(stdoutTask, stderrTask).WaitAsync(drainTimeoutCts.Token).ConfigureAwait(false);
        }
        catch
        {
            // Ensure any late fault on a still-draining pipe task cannot become unobserved.
            _ = stdoutTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            _ = stderrTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
        }
    }
}
