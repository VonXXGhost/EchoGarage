using EchoGarage.Infrastructure.Conversion;

namespace EchoGarage.Tests;

public sealed class ExternalEncoderRunnerTests
{
    [Fact]
    public async Task RunAsync_CapturesMultilineStdoutAndStderrWithoutTruncation()
    {
        var runner = new ExternalEncoderRunner();
        const int lineCount = 50;

        var result = await runner.RunAsync(
            "cmd.exe",
            ["/c", $"(for /L %i in (1,1,{lineCount}) do @echo out-%i) & (for /L %i in (1,1,{lineCount}) do @((echo err-%i)) 1>&2)"],
            CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Equal(0, result.ExitCode);

        var stdoutLines = SplitLines(result.StandardOutput);
        var stderrLines = SplitLines(result.StandardError);
        var expectedStdout = Enumerable.Range(1, lineCount).Select(i => $"out-{i}").ToArray();
        var expectedStderr = Enumerable.Range(1, lineCount).Select(i => $"err-{i}").ToArray();

        Assert.Equal(expectedStdout, stdoutLines);
        Assert.Equal(expectedStderr, stderrLines);
    }

    [Fact]
    public async Task RunAsync_NonZeroExitCode_PreservesExitCodeAndOutputs()
    {
        var runner = new ExternalEncoderRunner();

        var result = await runner.RunAsync(
            "cmd.exe",
            ["/c", "echo partial-out& 1>&2 echo failure-reason& exit /b 7"],
            CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal(7, result.ExitCode);
        Assert.Equal(["partial-out"], SplitLines(result.StandardOutput));
        Assert.Equal(["failure-reason"], SplitLines(result.StandardError));
    }

    [Fact]
    public async Task RunAsync_Canceled_KillsProcessAndThrowsOperationCanceled()
    {
        var runner = new ExternalEncoderRunner();
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            runner.RunAsync("cmd.exe", ["/c", "ping -n 10 127.0.0.1 >nul"], cts.Token));
    }

    private static string[] SplitLines(string text) =>
        text.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries);
}
