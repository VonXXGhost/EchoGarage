using System.Collections.Concurrent;
using System.Text;
using System.Threading.Channels;
using EchoGarage.Core.Abstractions;
using EchoGarage.Infrastructure.Configuration;

namespace EchoGarage.Infrastructure.Logging;

public sealed class FileLogger : IAppLogger, IDisposable
{
    private const int QueueCapacity = 8192;
    private static readonly TimeSpan IdleCloseDelay = TimeSpan.FromMilliseconds(1500);
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    private readonly string _logDirectory;
    private readonly Channel<LogEntry> _channel;
    private readonly ConcurrentQueue<TaskCompletionSource> _pendingFlushes = new();
    private readonly Task _writerTask;
    private long _droppedCount;
    private int _disposed;

    public FileLogger(AppPaths paths)
    {
        _logDirectory = paths.LogsDirectory;
        Directory.CreateDirectory(_logDirectory);
        _channel = Channel.CreateBounded<LogEntry>(
            new BoundedChannelOptions(QueueCapacity)
            {
                SingleReader = true,
                FullMode = BoundedChannelFullMode.DropOldest
            },
            OnEntryDropped);
        _writerTask = Task.Run(ProcessQueueAsync);
        Info($"EchoGarage {typeof(FileLogger).Assembly.GetName().Version} logger started. OS={Environment.OSVersion.VersionString}, Runtime={Environment.Version}");
    }

    public string LogDirectory => _logDirectory;

    public void Info(string message) => Write("INFO", message, null);
    public void Warn(string message) => Write("WARN", message, null);
    public void Debug(string message) => Write("DEBUG", message, null);
    public void Error(string message, Exception? exception = null) => Write("ERROR", message, exception);

    /// <summary>
    /// 阻塞等待当前已入队的日志落盘（最多等待 <paramref name="timeout"/>），用于致命异常退出前确保崩溃栈写入磁盘。
    /// </summary>
    public void Flush(TimeSpan timeout)
    {
        if (timeout < TimeSpan.Zero && timeout != Timeout.InfiniteTimeSpan)
        {
            timeout = TimeSpan.Zero;
        }

        if (Volatile.Read(ref _disposed) != 0)
        {
            try
            {
                _writerTask.Wait(timeout);
            }
            catch
            {
                // Best effort flush.
            }

            return;
        }

        var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_channel.Writer.TryWrite(new LogEntry(DateTime.Now, null, signal)))
        {
            // 通道已关闭（与 Dispose 并发），等待后台写入任务结束即可。
            try
            {
                _writerTask.Wait(timeout);
            }
            catch
            {
                // Best effort flush.
            }

            return;
        }

        try
        {
            signal.Task.Wait(timeout);
        }
        catch
        {
            // Best effort flush.
        }
    }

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
                try
                {
                    if (File.GetLastWriteTimeUtc(file) < cutoff)
                    {
                        File.Delete(file);
                    }
                }
                catch
                {
                    // Skip individual locked/inaccessible files and continue pruning the rest.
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

    private void OnEntryDropped(LogEntry entry)
    {
        if (entry.FlushSignal is { } flushSignal)
        {
            // 极端日志风暴下不丢失 Flush 屏障：转入旁路队列在当前批次落盘后释放等待者。
            _pendingFlushes.Enqueue(flushSignal);
            return;
        }

        Interlocked.Increment(ref _droppedCount);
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

        void FlushWriter()
        {
            if (writer is null)
            {
                return;
            }

            try
            {
                writer.Flush();
            }
            catch
            {
                CloseWriter();
            }
        }

        void ReleasePendingFlushes()
        {
            while (_pendingFlushes.TryDequeue(out var waiter))
            {
                waiter.TrySetResult();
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
                    if (entry.Line is not null)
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

                            var dropped = Interlocked.Exchange(ref _droppedCount, 0);
                            if (dropped > 0)
                            {
                                writer.Write($"{entry.Timestamp:yyyy-MM-dd HH:mm:ss.fff} [WARN] [Logger] Dropped {dropped} log entries due to queue backpressure.{Environment.NewLine}");
                            }

                            writer.Write(entry.Line);
                        }
                        catch
                        {
                            CloseWriter();
                        }
                    }

                    if (entry.FlushSignal is { } signal)
                    {
                        FlushWriter();
                        signal.TrySetResult();
                    }
                }

                FlushWriter();
                ReleasePendingFlushes();
            }
        }
        catch
        {
            // Logging must never crash the process.
        }
        finally
        {
            CloseWriter();
            while (_channel.Reader.TryRead(out var leftover))
            {
                leftover.FlushSignal?.TrySetResult();
            }

            ReleasePendingFlushes();
        }
    }

    private readonly record struct LogEntry(DateTime Timestamp, string? Line, TaskCompletionSource? FlushSignal = null);
}
