using System.Text;
using System.Text.Json;
using EchoGarage.Core.Abstractions;
using EchoGarage.Core.Models;
using EchoGarage.Core.Services;
using EchoGarage.Infrastructure.Configuration;

namespace EchoGarage.Infrastructure.Data;

/// <summary>
/// 独立按日播放时长统计服务（持久化到 <c>EchoGarageData/data/playback-stats.json</c>）。
/// <para>
/// 设计要点：
/// <list type="bullet">
/// <item>音频线程零锁累加：仅执行 <see cref="Interlocked.Add(ref long, long)"/>，不碰磁盘、不拿锁、不分配。</item>
/// <item>播放中低频结算：每 2 s 结算内存并监测本地跨零点，每 60 s 兜底异步原子落盘；暂停 / 停止经 1.5 s 防抖后一次性落盘并完全停掉后台计时器（空闲零唤醒）。</item>
/// <item>瞬时 IO 保护：启动加载遇到瞬时文件锁时不覆写磁盘既有历史，待后续加载成功时自动将内存增量合并回磁盘账本。</item>
/// <item>退出同步刷盘：在播放器停止后由 <see cref="FlushImmediately"/> 同步原子落盘，不丢最后一段播放时长。</item>
/// </list>
/// </para>
/// </summary>
public sealed class JsonPlaybackDurationStatsService : IPlaybackDurationStatsService
{
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
    private const int MaxReadRetries = 3;
    private const int ReadRetryBaseDelayMs = 50;

    private static readonly TimeSpan DefaultSettleInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan DefaultPeriodicFlushInterval = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan DefaultPauseFlushDebounce = TimeSpan.FromMilliseconds(1500);

    private readonly AppPaths _paths;
    private readonly IAppLogger _logger;
    private readonly Func<DateOnly> _localDateProvider;
    private readonly Func<DateTime> _localNowProvider;
    private readonly bool _hasCustomLocalDateProvider;
    private readonly Func<DateTime> _utcNowProvider;
    private readonly TimeSpan _settleInterval;
    private readonly TimeSpan _periodicFlushInterval;
    private readonly TimeSpan _pauseFlushDebounce;

    private readonly object _stateGate = new();
    private readonly SemaphoreSlim _ioGate = new(1, 1);
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly Timer _settleTimer;
    private readonly Timer _pauseFlushTimer;

    private Dictionary<DateOnly, long> _persistedDays = new();
    private readonly Dictionary<DateOnly, long> _pendingDeltaDays = new();
    private long _pendingTicks;
    private long _subMillisecondTicks;
    private long _revision;
    private long _flushedRevision;
    private DateOnly? _lastSettledDate;
    private DateTime? _firstUnflushedUtc;
    private bool _loaded;
    private bool _isPlaying;
    private volatile bool _isEnabled = true;
    private readonly bool _isSuppressed;
    private volatile bool _disposed;
    private int _backgroundFlushRunning;
    private int _backgroundFlushRequested;

    public JsonPlaybackDurationStatsService(
        AppPaths paths,
        IAppLogger logger,
        bool suppressRecording = false,
        Func<DateOnly>? localDateProvider = null,
        Func<DateTime>? utcNowProvider = null,
        TimeSpan? settleInterval = null,
        TimeSpan? periodicFlushInterval = null,
        TimeSpan? pauseFlushDebounce = null,
        Func<DateTime>? localNowProvider = null)
    {
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _isSuppressed = suppressRecording;
        _hasCustomLocalDateProvider = localDateProvider is not null && localNowProvider is null;
        _localNowProvider = localNowProvider ?? (() => DateTime.Now);
        _localDateProvider = localDateProvider ?? (() => DateOnly.FromDateTime(_localNowProvider()));
        _utcNowProvider = utcNowProvider ?? (() => DateTime.UtcNow);
        _settleInterval = settleInterval is { } s && s > TimeSpan.Zero ? s : DefaultSettleInterval;
        _periodicFlushInterval = periodicFlushInterval is { } p && p > TimeSpan.Zero ? p : DefaultPeriodicFlushInterval;
        _pauseFlushDebounce = pauseFlushDebounce is { } d && d >= TimeSpan.Zero ? d : DefaultPauseFlushDebounce;

        _settleTimer = new Timer(OnSettleTimerTick, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _pauseFlushTimer = new Timer(OnPauseFlushTimerTick, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    public string StatsFilePath => _paths.PlaybackStatsFile;

    public bool IsSuppressed => _isSuppressed;

    public bool IsEnabled
    {
        get => _isEnabled;
        set
        {
            var previous = _isEnabled;
            if (previous == value)
            {
                return;
            }

            if (!value)
            {
                // 关闭前先把关闭之前已经播出的有效帧结算进账本，再关闭累加并顺手异步落盘。
                bool shouldFlush;
                lock (_stateGate)
                {
                    if (_disposed)
                    {
                        _isEnabled = false;
                        return;
                    }

                    DrainPendingTicksLocked();
                    _isEnabled = false;
                    StopTimersLocked();
                    shouldFlush = HasUnflushedChangesLocked();
                }

                if (shouldFlush)
                {
                    ScheduleBackgroundFlush();
                }
            }
            else
            {
                lock (_stateGate)
                {
                    _isEnabled = true;
                    if (!_disposed && _isPlaying && !_isSuppressed)
                    {
                        StartSettleTimerLocked();
                    }
                }
            }
        }
    }

    public void RecordRenderedTicks(long ticks)
    {
        if (ticks <= 0 || !_isEnabled || _isSuppressed || _disposed)
        {
            return;
        }

        Interlocked.Add(ref _pendingTicks, ticks);
    }

    public async Task WarmupAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed)
        {
            return;
        }

        await EnsureLoadedAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<PlaybackDurationSummary> GetSummaryAsync(CancellationToken cancellationToken = default)
    {
        if (!_disposed)
        {
            await EnsureLoadedAsync(cancellationToken).ConfigureAwait(false);
        }

        lock (_stateGate)
        {
            DrainPendingTicksLocked();
            var combined = _pendingDeltaDays.Count == 0
                ? _persistedDays
                : PlaybackDurationLedger.Merge(_persistedDays, _pendingDeltaDays);
            return PlaybackDurationLedger.BuildSummary(
                combined,
                _localDateProvider(),
                _isEnabled,
                _isSuppressed);
        }
    }

    public void NotifyPlaybackStateChanged(AudioPlaybackState state)
    {
        if (_disposed || _isSuppressed)
        {
            return;
        }

        bool schedulePauseFlush = false;
        bool scheduleImmediateFlush = false;

        lock (_stateGate)
        {
            if (_disposed)
            {
                return;
            }

            var dateRolledOver = DrainPendingTicksLocked();

            switch (state)
            {
                case AudioPlaybackState.Playing:
                    _isPlaying = true;
                    StopPauseFlushTimerLocked();
                    if (_isEnabled)
                    {
                        StartSettleTimerLocked();
                    }

                    if (dateRolledOver && HasUnflushedChangesLocked())
                    {
                        scheduleImmediateFlush = true;
                    }
                    break;

                case AudioPlaybackState.Paused:
                case AudioPlaybackState.Stopped:
                    _isPlaying = false;
                    StopSettleTimerLocked();
                    if (HasUnflushedChangesLocked() || Volatile.Read(ref _pendingTicks) > 0)
                    {
                        schedulePauseFlush = true;
                    }
                    break;

                case AudioPlaybackState.Loading:
                    // 切歌加载中保持静默，不抢磁盘 IO；待进入 Playing 或 Stopped 后按对应策略处理。
                    break;
            }
        }

        if (scheduleImmediateFlush)
        {
            ScheduleBackgroundFlush();
        }
        else if (schedulePauseFlush)
        {
            if (_pauseFlushDebounce == TimeSpan.Zero)
            {
                ScheduleBackgroundFlush();
            }
            else
            {
                lock (_stateGate)
                {
                    if (!_disposed && !_isPlaying)
                    {
                        StartPauseFlushTimerLocked();
                    }
                }
            }
        }
    }

    public async Task FlushAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed || _isSuppressed)
        {
            return;
        }

        bool hasWork;
        lock (_stateGate)
        {
            DrainPendingTicksLocked();
            hasWork = HasUnflushedChangesLocked();
        }

        if (!hasWork)
        {
            return;
        }

        await _ioGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!await EnsureLoadedUnderIoGateAsync(cancellationToken).ConfigureAwait(false))
            {
                return;
            }

            if (!TryPrepareFlushSnapshot(out var json, out var targetRevision))
            {
                return;
            }

            await WriteFileAtomicAsync(json, cancellationToken).ConfigureAwait(false);
            MarkFlushed(targetRevision);
        }
        finally
        {
            _ioGate.Release();
        }
    }

    public void FlushImmediately()
    {
        if (_isSuppressed)
        {
            return;
        }

        bool hasWork;
        lock (_stateGate)
        {
            DrainPendingTicksLocked();
            hasWork = HasUnflushedChangesLocked();
        }

        if (!hasWork)
        {
            return;
        }

        _ioGate.Wait();
        try
        {
            if (!EnsureLoadedUnderIoGateSync())
            {
                return;
            }

            if (!TryPrepareFlushSnapshot(out var json, out var targetRevision))
            {
                return;
            }

            WriteFileAtomicSync(json);
            MarkFlushed(targetRevision);
        }
        finally
        {
            _ioGate.Release();
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try
        {
            _disposeCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Ignore.
        }

        lock (_stateGate)
        {
            StopTimersLocked();
        }

        try
        {
            _settleTimer.Dispose();
        }
        catch
        {
            // Best effort.
        }

        try
        {
            _pauseFlushTimer.Dispose();
        }
        catch
        {
            // Best effort.
        }

        try
        {
            _disposeCts.Dispose();
        }
        catch
        {
            // Best effort.
        }
    }

    private void OnSettleTimerTick(object? state)
    {
        if (_disposed || _isSuppressed)
        {
            return;
        }

        var shouldFlush = false;
        lock (_stateGate)
        {
            if (_disposed)
            {
                return;
            }

            var dateRolledOver = DrainPendingTicksLocked();
            if (!_isPlaying)
            {
                StopSettleTimerLocked();
            }

            if (HasUnflushedChangesLocked())
            {
                var elapsedSinceFirstDirty = _firstUnflushedUtc is { } since
                    ? _utcNowProvider() - since
                    : TimeSpan.Zero;
                if (dateRolledOver || elapsedSinceFirstDirty >= _periodicFlushInterval)
                {
                    shouldFlush = true;
                }
            }
        }

        if (shouldFlush)
        {
            ScheduleBackgroundFlush();
        }
    }

    private void OnPauseFlushTimerTick(object? state)
    {
        if (_disposed || _isSuppressed)
        {
            return;
        }

        bool shouldFlush;
        lock (_stateGate)
        {
            if (_disposed || _isPlaying)
            {
                return;
            }

            DrainPendingTicksLocked();
            shouldFlush = HasUnflushedChangesLocked();
        }

        if (shouldFlush)
        {
            ScheduleBackgroundFlush();
        }
    }

    private void ScheduleBackgroundFlush()
    {
        if (_disposed || _isSuppressed)
        {
            return;
        }

        Volatile.Write(ref _backgroundFlushRequested, 1);
        if (Interlocked.CompareExchange(ref _backgroundFlushRunning, 1, 0) != 0)
        {
            return;
        }

        CancellationToken token;
        try
        {
            token = _disposeCts.Token;
        }
        catch (ObjectDisposedException)
        {
            Interlocked.Exchange(ref _backgroundFlushRunning, 0);
            return;
        }

        _ = Task.Run(async () =>
        {
            var completedNormally = false;
            try
            {
                while (!_disposed && Interlocked.Exchange(ref _backgroundFlushRequested, 0) != 0)
                {
                    await FlushAsync(token).ConfigureAwait(false);
                }

                completedNormally = true;
            }
            catch (OperationCanceledException)
            {
                // Shutdown requested.
            }
            catch (Exception ex)
            {
                _logger.Warn($"Flushing playback duration stats failed: {ex.Message}");
            }
            finally
            {
                Interlocked.Exchange(ref _backgroundFlushRunning, 0);
                // 仅在上一轮正常完成且期间又收到新落盘请求时再续跑，避免磁盘持续故障引发忙等重试。
                if (completedNormally && !_disposed && Volatile.Read(ref _backgroundFlushRequested) != 0)
                {
                    ScheduleBackgroundFlush();
                }
            }
        });
    }

    private async Task EnsureLoadedAsync(CancellationToken cancellationToken)
    {
        lock (_stateGate)
        {
            if (_loaded)
            {
                return;
            }
        }

        await _ioGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await EnsureLoadedUnderIoGateAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _ioGate.Release();
        }
    }

    private async Task<bool> EnsureLoadedUnderIoGateAsync(CancellationToken cancellationToken)
    {
        lock (_stateGate)
        {
            if (_loaded)
            {
                return true;
            }
        }

        if (!File.Exists(_paths.PlaybackStatsFile))
        {
            ApplyLoadedDays([]);
            return true;
        }

        string text;
        try
        {
            text = await ReadStatsTextWithRetryAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.Error(
                $"Failed to read playback stats file {_paths.PlaybackStatsFile} after retries; keeping existing file untouched.",
                ex);
            return false;
        }

        var parsed = ParseOrBackupCorruptStats(text);
        ApplyLoadedDays(parsed);
        return true;
    }

    private bool EnsureLoadedUnderIoGateSync()
    {
        lock (_stateGate)
        {
            if (_loaded)
            {
                return true;
            }
        }

        if (!File.Exists(_paths.PlaybackStatsFile))
        {
            ApplyLoadedDays([]);
            return true;
        }

        string text;
        try
        {
            text = ReadStatsTextWithRetrySync();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.Error(
                $"Failed to read playback stats file {_paths.PlaybackStatsFile} during shutdown; keeping existing file untouched.",
                ex);
            return false;
        }

        var parsed = ParseOrBackupCorruptStats(text);
        ApplyLoadedDays(parsed);
        return true;
    }

    private Dictionary<DateOnly, long> ParseOrBackupCorruptStats(string text)
    {
        try
        {
            var document = JsonSerializer.Deserialize<PlaybackDurationStatsDocument>(text, JsonDefaults.Options)
                ?? throw new JsonException("Playback stats file deserialized to null.");
            return PlaybackDurationLedger.ParseDocument(document);
        }
        catch (Exception ex)
        {
            _logger.Error(
                $"Playback stats file {_paths.PlaybackStatsFile} is corrupt or invalid; backing up and starting fresh ledger.",
                ex);
            TryBackupCorruptStatsFile();
            return [];
        }
    }

    private void ApplyLoadedDays(Dictionary<DateOnly, long> loadedDays)
    {
        lock (_stateGate)
        {
            if (_loaded)
            {
                return;
            }

            _persistedDays = loadedDays;
            if (_pendingDeltaDays.Count > 0)
            {
                foreach (var (date, deltaMs) in _pendingDeltaDays)
                {
                    if (deltaMs <= 0)
                    {
                        continue;
                    }

                    _persistedDays[date] = _persistedDays.TryGetValue(date, out var existing)
                        ? PlaybackDurationLedger.AddSaturating(existing, deltaMs)
                        : deltaMs;
                }

                _pendingDeltaDays.Clear();
                _revision++;
                _firstUnflushedUtc ??= _utcNowProvider();
            }

            _loaded = true;
        }
    }

    /// <summary>
    /// 在持有 <see cref="_stateGate"/> 的前提下，将无锁原子计数器里的待结算 ticks 结算进当前本地自然日。
    /// 返回是否检测到本地日期跨零点翻篇。
    /// </summary>
    private bool DrainPendingTicksLocked()
    {
        var today = _localDateProvider();
        var previousDate = _lastSettledDate;
        var dateRolledOver = previousDate is { } prev && prev != today;
        _lastSettledDate = today;

        var ticks = Interlocked.Exchange(ref _pendingTicks, 0);
        if (ticks <= 0)
        {
            return dateRolledOver;
        }

        var totalTicks = _subMillisecondTicks + ticks;
        var wholeMs = totalTicks / TimeSpan.TicksPerMillisecond;
        _subMillisecondTicks = totalTicks % TimeSpan.TicksPerMillisecond;
        if (wholeMs <= 0)
        {
            return dateRolledOver;
        }

        var targetMap = _loaded ? _persistedDays : _pendingDeltaDays;
        if (dateRolledOver && !_hasCustomLocalDateProvider && previousDate is { } previousDay)
        {
            // 跨本地零点时精确切分昨/今日时长：若已暂停（如 23:59:59 暂停后 1.5 s 防抖才结算淡出尾帧），
            // 全额归昨日，不虚增次日活跃天数；若连续播放跨零点，今日最多只记自 00:00:00 以来实际经过的毫秒数。
            long maxTodayMs = 0;
            if (_isPlaying)
            {
                var nowLocal = _localNowProvider();
                if (DateOnly.FromDateTime(nowLocal) == today)
                {
                    maxTodayMs = Math.Max(0L, (long)(nowLocal - nowLocal.Date).TotalMilliseconds);
                }
            }

            var todayMs = Math.Min(wholeMs, maxTodayMs);
            var previousDayMs = wholeMs - todayMs;
            if (previousDayMs > 0)
            {
                targetMap[previousDay] = targetMap.TryGetValue(previousDay, out var prevExisting)
                    ? PlaybackDurationLedger.AddSaturating(prevExisting, previousDayMs)
                    : previousDayMs;
            }

            if (todayMs > 0)
            {
                targetMap[today] = targetMap.TryGetValue(today, out var existingToday)
                    ? PlaybackDurationLedger.AddSaturating(existingToday, todayMs)
                    : todayMs;
            }
        }
        else
        {
            targetMap[today] = targetMap.TryGetValue(today, out var existing)
                ? PlaybackDurationLedger.AddSaturating(existing, wholeMs)
                : wholeMs;
        }
        _revision++;
        _firstUnflushedUtc ??= _utcNowProvider();
        return dateRolledOver;
    }

    private bool HasUnflushedChangesLocked() =>
        _revision > _flushedRevision || _pendingDeltaDays.Count > 0;

    private bool TryPrepareFlushSnapshot(out string json, out long targetRevision)
    {
        lock (_stateGate)
        {
            DrainPendingTicksLocked();
            if (!_loaded || !HasUnflushedChangesLocked())
            {
                json = string.Empty;
                targetRevision = _flushedRevision;
                return false;
            }

            var document = PlaybackDurationLedger.CreateDocument(_persistedDays);
            json = JsonSerializer.Serialize(document, JsonDefaults.Options);
            targetRevision = _revision;
            return true;
        }
    }

    private void MarkFlushed(long flushedRevision)
    {
        lock (_stateGate)
        {
            if (flushedRevision > _flushedRevision)
            {
                _flushedRevision = flushedRevision;
            }

            if (_revision <= _flushedRevision && _pendingDeltaDays.Count == 0)
            {
                _firstUnflushedUtc = null;
            }
            else
            {
                // 写入期间又有新增量到达：重设脏计时基准，下一个 60 s 周期或停止时再刷盘。
                _firstUnflushedUtc = _utcNowProvider();
            }
        }
    }

    private void StartSettleTimerLocked()
    {
        try
        {
            _settleTimer.Change(_settleInterval, _settleInterval);
        }
        catch (ObjectDisposedException)
        {
            // Ignore during shutdown.
        }
    }

    private void StopSettleTimerLocked()
    {
        try
        {
            _settleTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
        catch (ObjectDisposedException)
        {
            // Ignore during shutdown.
        }
    }

    private void StartPauseFlushTimerLocked()
    {
        try
        {
            _pauseFlushTimer.Change(_pauseFlushDebounce, Timeout.InfiniteTimeSpan);
        }
        catch (ObjectDisposedException)
        {
            // Ignore during shutdown.
        }
    }

    private void StopPauseFlushTimerLocked()
    {
        try
        {
            _pauseFlushTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
        catch (ObjectDisposedException)
        {
            // Ignore during shutdown.
        }
    }

    private void StopTimersLocked()
    {
        StopSettleTimerLocked();
        StopPauseFlushTimerLocked();
    }

    private async Task<string> ReadStatsTextWithRetryAsync(CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await using var stream = new FileStream(
                    _paths.PlaybackStatsFile,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete,
                    bufferSize: 4096,
                    FileOptions.Asynchronous);
                using var reader = new StreamReader(stream, Utf8NoBom, detectEncodingFromByteOrderMarks: true);
                return await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < MaxReadRetries)
            {
                var delayMs = ReadRetryBaseDelayMs * (attempt + 1);
                _logger.Warn(
                    $"Transient failure reading {_paths.PlaybackStatsFile} (attempt {attempt + 1}/{MaxReadRetries}): {ex.Message}; retrying in {delayMs} ms.");
                await Task.Delay(delayMs, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private string ReadStatsTextWithRetrySync()
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                using var stream = new FileStream(
                    _paths.PlaybackStatsFile,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete,
                    bufferSize: 4096,
                    FileOptions.None);
                using var reader = new StreamReader(stream, Utf8NoBom, detectEncodingFromByteOrderMarks: true);
                return reader.ReadToEnd();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < MaxReadRetries)
            {
                var delayMs = ReadRetryBaseDelayMs * (attempt + 1);
                Thread.Sleep(delayMs);
            }
        }
    }

    private async Task WriteFileAtomicAsync(string json, CancellationToken cancellationToken)
    {
        string? temp = null;
        try
        {
            Directory.CreateDirectory(_paths.DataDirectory);
            temp = $"{_paths.PlaybackStatsFile}.tmp.{Guid.NewGuid():N}";
            var bytes = Utf8NoBom.GetBytes(json);
            await using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.Asynchronous))
            {
                await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temp, _paths.PlaybackStatsFile, overwrite: true);
        }
        finally
        {
            CleanupTempFile(temp);
        }
    }

    private void WriteFileAtomicSync(string json)
    {
        string? temp = null;
        try
        {
            Directory.CreateDirectory(_paths.DataDirectory);
            temp = $"{_paths.PlaybackStatsFile}.tmp.{Guid.NewGuid():N}";
            var bytes = Utf8NoBom.GetBytes(json);
            using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.None))
            {
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temp, _paths.PlaybackStatsFile, overwrite: true);
        }
        finally
        {
            CleanupTempFile(temp);
        }
    }

    private static void CleanupTempFile(string? temp)
    {
        if (temp is null)
        {
            return;
        }

        try
        {
            if (File.Exists(temp))
            {
                File.Delete(temp);
            }
        }
        catch
        {
            // Best effort.
        }
    }

    private void TryBackupCorruptStatsFile()
    {
        try
        {
            var backup = _paths.PlaybackStatsFile + $".corrupt-{DateTime.Now:yyyyMMdd-HHmmss}";
            File.Copy(_paths.PlaybackStatsFile, backup, overwrite: true);
        }
        catch
        {
            // Best effort.
        }
    }
}
