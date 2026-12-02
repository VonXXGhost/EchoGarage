using EchoGarage.Infrastructure.Configuration;
using EchoGarage.Infrastructure.Logging;

namespace EchoGarage.Tests;

public sealed class FileLoggerTests : IDisposable
{
    private readonly TempWorkspace _workspace = new();

    public void Dispose() => _workspace.Dispose();

    [Fact]
    public void WriteAndDispose_FlushesAllEntriesAndReleasesFileHandle()
    {
        var paths = new AppPaths(_workspace.Combine("state"));
        paths.EnsureCreated();

        using (var logger = new FileLogger(paths))
        {
            logger.Info("info-entry");
            logger.Warn("warn-entry");
            logger.Debug("debug-entry");
            logger.Error("error-entry", new InvalidOperationException("inner-boom"));
        }

        var logFiles = Directory.GetFiles(paths.LogsDirectory, "echogarage-*.log");
        var logFile = Assert.Single(logFiles);
        var content = File.ReadAllText(logFile);

        Assert.Contains("[INFO]", content);
        Assert.Contains("info-entry", content);
        Assert.Contains("[WARN]", content);
        Assert.Contains("warn-entry", content);
        Assert.Contains("[DEBUG]", content);
        Assert.Contains("debug-entry", content);
        Assert.Contains("[ERROR]", content);
        Assert.Contains("error-entry", content);
        Assert.Contains("inner-boom", content);

        File.Delete(logFile);
        Assert.False(File.Exists(logFile));
    }

    [Fact]
    public void PruneOldLogs_DeletesFilesOlderThan30Days_AndKeepsRecentOnes()
    {
        var paths = new AppPaths(_workspace.Combine("prune"));
        paths.EnsureCreated();

        var oldLog = Path.Combine(paths.LogsDirectory, "echogarage-20200101.log");
        var recentLog = Path.Combine(paths.LogsDirectory, "echogarage-20261201.log");
        File.WriteAllText(oldLog, "old");
        File.WriteAllText(recentLog, "recent");
        File.SetLastWriteTimeUtc(oldLog, DateTime.UtcNow.AddDays(-31));
        File.SetLastWriteTimeUtc(recentLog, DateTime.UtcNow.AddDays(-5));

        using var logger = new FileLogger(paths);
        logger.PruneOldLogs();

        Assert.False(File.Exists(oldLog));
        Assert.True(File.Exists(recentLog));
    }
}
