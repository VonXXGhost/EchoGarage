using System.Text;
using System.Threading.Channels;
using EchoGarage.Core.Abstractions;
using EchoGarage.Infrastructure.Configuration;

namespace EchoGarage.Infrastructure.Logging;

public sealed class FileLogger : IAppLogger, IDisposable
{
    private static readonly TimeSpan IdleCloseDelay = TimeSpan.FromMilliseconds(1500);
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    private readonly string _logDirectory;
    private readonly Channel<LogEntry> _channel;
    private readonly Task _writerTask;
    private int _disposed;

    public FileLogger(AppPaths paths)
    {
        _logDirectory = paths.LogsDirectory;
        Directory.CreateDirectory(_logDirectory);
        _channel = Channel.CreateUnbounded<LogEntry>(new UnboundedChannelOptions { SingleReader = true });
        _writerTask = Task.Run(ProcessQueueAsync);
        Info($"EchoGarage {typeof(FileLogger).Assembly.GetName().Version} logger started. OS={Environment.OSVersion.VersionString}, Runtime={Environment.Version}");
    }

    public string LogDirectory => _logDirectory;

    public void Info(string message) => Write("INFO", message, null);
    public void Warn(string message) => Write("WARN", message, null);
    public void Debug(string message) => Write("DEBUG", message, null);
    public void Error(string message, Exception? exception = null) => Write("ERROR", message, exception);

    /// <summary>删除超过 30 天的历史日志文件（由应用预热阶段异步调用）。</summary>
    public void PruneOldLogs()
    {
        try
        {
            if (!Directory.Exists(_logDirectory))
            {
                return;
            }

            var cutoff = DateTime.UtcNow.AddDays(-30);
            foreach (var file in Directory.EnumerateFiles(_logDirectory, "echogarage-*.log"))
            {
                if (File.GetLastWriteTimeUtc(file) < cutoff)
                {
                    File.Delete(file);
                }
            }
        }
        catch
        {
            // Best effort.
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _channel.Writer.TryComplete();
        try
        {
            _writerTask.Wait(TimeSpan.FromSeconds(2));
        }
        catch
        {
            // Best effort flush on shutdown.
        }
    }

    private void Write(string level, string message, Exception? exception)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        try
        {
            var now = DateTime.Now;
            var builder = new StringBuilder(256);
            builder.Append(now.ToString("yyyy-MM-dd HH:mm:ss.fff"))
                .Append(" [").Append(level).Append("] [T")
                .Append(Environment.CurrentManagedThreadId).Append("] ")
                .Append(message);
            if (exception is not null)
            {
                builder.AppendLine().Append(exception);
            }

            builder.AppendLine();
            _channel.Writer.TryWrite(new LogEntry(now, builder.ToString()));
        }
        catch
        {
            // Logging must never become the reason the player fails.
        }
    }

    private async Task ProcessQueueAsync()
    {
        StreamWriter? writer = null;
        string? currentFile = null;

        void CloseWriter()
        {
            if (writer is null)
            {
                return;
            }

            try
            {
                writer.Flush();
                writer.Dispose();
            }
            catch
            {
                // Best effort.
            }
            finally
            {
                writer = null;
                currentFile = null;
            }
        }

        try
        {
            while (true)
            {
                bool hasData;
                if (writer is not null)
                {
                    using var idleCts = new CancellationTokenSource(IdleCloseDelay);
                    try
                    {
                        hasData = await _channel.Reader.WaitToReadAsync(idleCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        CloseWriter();
                        continue;
                    }
                }
                else
                {
                    hasData = await _channel.Reader.WaitToReadAsync().ConfigureAwait(false);
                }

                if (!hasData)
                {
                    break;
                }

                while (_channel.Reader.TryRead(out var entry))
                {
                    try
                    {
                        var targetFile = System.IO.Path.Combine(_logDirectory, $"echogarage-{entry.Timestamp:yyyyMMdd}.log");
                        if (writer is null || !string.Equals(targetFile, currentFile, StringComparison.OrdinalIgnoreCase))
                        {
                            CloseWriter();
                            Directory.CreateDirectory(_logDirectory);
                            var stream = new FileStream(
                                targetFile,
                                FileMode.Append,
                                FileAccess.Write,
                                FileShare.ReadWrite | FileShare.Delete);
                            writer = new StreamWriter(stream, Utf8NoBom);
                            currentFile = targetFile;
                        }

                        writer.Write(entry.Line);
                    }
                    catch
                    {
                        CloseWriter();
                    }
                }

                try
                {
                    writer?.Flush();
                }
                catch
                {
                    CloseWriter();
                }
            }
        }
        catch
        {
            // Logging must never crash the process.
        }
        finally
        {
            CloseWriter();
        }
    }

    private readonly record struct LogEntry(DateTime Timestamp, string Line);
}
