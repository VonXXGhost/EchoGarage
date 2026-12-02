using System.Diagnostics;

namespace EchoGarage.Infrastructure.Conversion;

internal sealed record ExternalToolResult(int ExitCode, string StandardOutput, string StandardError)
{
    public bool Succeeded => ExitCode == 0;
}

/// <summary>Runs a command-line encoder/decoder without showing a console window.</summary>
internal sealed class ExternalEncoderRunner
{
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

        var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);

        try
        {
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            var outputs = await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false);
            return new ExternalToolResult(process.ExitCode, outputs[0], outputs[1]);
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
                // Process already exited.
            }

            await ObserveStreamTasksAsync(stdoutTask, stderrTask).ConfigureAwait(false);
            throw;
        }
        catch
        {
            await ObserveStreamTasksAsync(stdoutTask, stderrTask).ConfigureAwait(false);
            throw;
        }
    }

    private static async Task ObserveStreamTasksAsync(Task<string> stdoutTask, Task<string> stderrTask)
    {
        try
        {
            await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false);
        }
        catch
        {
            // Streams cancel or fault when the process is killed; observing prevents unobserved task exceptions.
        }
    }
}
