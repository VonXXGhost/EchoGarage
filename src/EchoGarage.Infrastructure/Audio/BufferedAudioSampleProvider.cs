using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using EchoGarage.Core.Abstractions;
using EchoGarage.Core.Services;
using NAudio.Wave;

namespace EchoGarage.Infrastructure.Audio;

/// <summary>
/// 带后台预解码环形缓冲的音频采样提供器：将阻塞式解码 / Media Foundation COM /
/// 磁盘 IO / Seek / WDL 重采样从 WASAPI 实时音频回调线程剥离到独立解码线程，
/// 并在暂停 / 跳转期间由不断流输出静音保持硬件时钟稳定，消除独占模式杂音与卡顿。
/// </summary>
public sealed class BufferedAudioSampleProvider : ISampleProvider, IDisposable
{
    private const int ModePlaying = 0;
    private const int ModePaused = 1;
    private const int ModeSeeking = 2;
    private const double SeekStallWarningSeconds = 3.0;
    private static readonly TimeSpan DefaultDisposeJoinTimeout = TimeSpan.FromMilliseconds(1500);

    private readonly object _bufferGate = new();
    private readonly Func<ISampleProvider> _sourceFactory;
    private readonly Action<TimeSpan> _seekSource;
    private readonly TimeSpan _totalDuration;
    private readonly IAudioSampleSink? _sampleSink;
    private readonly IPlaybackDurationSink? _durationSink;
    private readonly Func<bool>? _shouldCountDuration;
    private readonly Action? _onBeforeResumeFromSeek;
    private readonly IAppLogger? _logger;
    private readonly bool _enableMmcss;

    private readonly int _sampleRate;
    private readonly int _channels;
    private readonly float[] _ring;
    private readonly float[] _decodeChunk;
    private readonly int _prebufferSamples;
    private readonly int _chunkSamples;
    private PlaybackFrameClock _durationClock;
    private volatile bool _durationAccountingEnabled;

    private readonly AutoResetEvent _decodeWakeEvent = new(false);
    private readonly ManualResetEventSlim _initialReadyEvent = new(false);
    private readonly ManualResetEventSlim _renderStoppedEvent = new(false);
    private readonly Thread _decodeThread;

    private int _readPos;
    private int _writePos;
    private int _count;
    private bool _sourceEof;
    private Exception? _decodeException;
    private int _mode = ModePlaying;

    private int _seekGeneration;
    private TimeSpan _pendingSeekTarget;
    private long _seekRequestedTimestamp;
    private int _seekStallLoggedGeneration;
    private bool _resumeAfterSeek = true;
    private TimeSpan _anchorTime;
    private long _playedFrames;

    private long _underrunCount;
    private int _mmcssInitialized;
    private IntPtr _mmcssHandle;
    private int _mmcssThreadId;
    private volatile bool _threadStarted;
    private volatile bool _renderStopRequested;
    private volatile bool _decodeThreadExited;
    private volatile bool _disposed;
    private int _waitHandlesDisposed;

    public BufferedAudioSampleProvider(
        Func<ISampleProvider> sourceFactory,
        Action<TimeSpan> seekSource,
        WaveFormat waveFormat,
        TimeSpan initialPosition,
        TimeSpan totalDuration,
        IAudioSampleSink? sampleSink = null,
        Action? onBeforeResumeFromSeek = null,
        IAppLogger? logger = null,
        int bufferMilliseconds = 500,
        int prebufferMilliseconds = 60,
        bool enableMmcss = false,
        bool startImmediately = true,
        IPlaybackDurationSink? durationSink = null,
        Func<bool>? shouldCountDuration = null,
        bool durationAccountingEnabled = true)
    {
        _sourceFactory = sourceFactory ?? throw new ArgumentNullException(nameof(sourceFactory));
        _seekSource = seekSource ?? throw new ArgumentNullException(nameof(seekSource));
        WaveFormat = waveFormat ?? throw new ArgumentNullException(nameof(waveFormat));
        _sampleRate = Math.Max(8000, waveFormat.SampleRate);
        _channels = Math.Max(1, waveFormat.Channels);
        _anchorTime = ClampPosition(initialPosition, totalDuration);
        _totalDuration = totalDuration > TimeSpan.Zero ? totalDuration : TimeSpan.Zero;
        _sampleSink = sampleSink;
        _durationSink = durationSink;
        _shouldCountDuration = shouldCountDuration;
        _durationClock = new PlaybackFrameClock(_sampleRate);
        _durationAccountingEnabled = durationAccountingEnabled;
        _onBeforeResumeFromSeek = onBeforeResumeFromSeek;
        _logger = logger;
        _enableMmcss = enableMmcss;

        var capacityFrames = Math.Max(1024, (int)Math.Ceiling(_sampleRate * Math.Clamp(bufferMilliseconds, 100, 4000) / 1000.0));
        _ring = new float[capacityFrames * _channels];

        var prebufferFrames = Math.Clamp(
            (int)Math.Ceiling(_sampleRate * Math.Clamp(prebufferMilliseconds, 10, 500) / 1000.0),
            64,
            capacityFrames / 2);
        _prebufferSamples = prebufferFrames * _channels;

        var chunkFrames = Math.Clamp(_sampleRate * 40 / 1000, 256, capacityFrames / 4);
        _chunkSamples = chunkFrames * _channels;
        _decodeChunk = new float[_chunkSamples];

        _decodeThread = new Thread(DecodeLoop)
        {
            IsBackground = true,
            Name = "EchoGarage.AudioDecode",
            Priority = ThreadPriority.AboveNormal
        };

        if (startImmediately)
        {
            Start();
        }
    }

    /// <summary>启用 / 停用真实播放时长累计（用于规避 WASAPI 协商重试阶段预拉缓冲产生虚假计时）。</summary>
    public void SetDurationAccountingEnabled(bool enabled) => _durationAccountingEnabled = enabled;

    /// <summary>启动后台预解码线程（配合 <c>startImmediately: false</c> 在 WASAPI Init 成功后延迟启动）。</summary>
    public void Start()
    {
        lock (_bufferGate)
        {
            if (_disposed || _threadStarted)
            {
                return;
            }

            _threadStarted = true;
            _decodeThread.Start();
        }
    }

    /// <summary>
    /// 通知 WASAPI 渲染线程在下一次 <see cref="Read"/> 回调中主动注销 MMCSS 并返回 0，
    /// 使 <c>WasapiOut.PlayThread</c> 自然退出而不泄漏 MMCSS 槽位。
    /// </summary>
    public void RequestRenderStop()
    {
        _renderStopRequested = true;
    }

    /// <summary>
    /// 等待渲染线程完成 MMCSS 注销；若未注册 MMCSS 或已完成则立即返回 true。
    /// </summary>
    public bool WaitForRenderStop(int timeoutMilliseconds)
    {
        if (!_enableMmcss || Volatile.Read(ref _mmcssHandle) == IntPtr.Zero)
        {
            return true;
        }

        try
        {
            return _renderStoppedEvent.Wait(Math.Max(0, timeoutMilliseconds));
        }
        catch (ObjectDisposedException)
        {
            return true;
        }
    }

    public WaveFormat WaveFormat { get; }

    /// <summary>当前已播放出去的时间戳（按实际渲染帧数累进，不受预解码超前量影响）。</summary>
    public TimeSpan CurrentPosition
    {
        get
        {
            lock (_bufferGate)
            {
                var elapsed = TimeSpan.FromSeconds((double)_playedFrames / _sampleRate);
                return ClampPosition(_anchorTime + elapsed, _totalDuration);
            }
        }
    }

    /// <summary>累计发生的欠载次数（仅测试或诊断观测）。</summary>
    public long UnderrunCount => Interlocked.Read(ref _underrunCount);

    /// <summary>后台解码线程是否已安全退出（含从未启动的情形）。</summary>
    public bool IsDecodeThreadStopped => _decodeThreadExited || !_threadStarted || !_decodeThread.IsAlive;

    /// <summary>等待开播前的首批预缓冲解码就绪，避免刚启动就遇到首帧欠载。</summary>
    public bool WaitForInitialPrebuffer(int timeoutMilliseconds = 200)
    {
        try
        {
            return _initialReadyEvent.Wait(Math.Max(0, timeoutMilliseconds));
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
    }

    /// <summary>等待后台解码线程退出（用于异常卡死后的延迟清理）。</summary>
    public bool WaitForDecodeThreadExit(TimeSpan timeout)
    {
        if (!_threadStarted || IsDecodeThreadStopped)
        {
            return true;
        }

        if (ReferenceEquals(Thread.CurrentThread, _decodeThread))
        {
            return false;
        }

        return _decodeThread.Join(timeout) || IsDecodeThreadStopped;
    }

    public void SetPaused(bool paused)
    {
        lock (_bufferGate)
        {
            if (_disposed)
            {
                return;
            }

            _resumeAfterSeek = !paused;
            if (_mode != ModeSeeking)
            {
                _mode = paused ? ModePaused : ModePlaying;
            }
        }
    }

    public void RequestSeek(TimeSpan target, bool resumeAfterSeek)
    {
        var clamped = ClampPosition(target, _totalDuration);
        lock (_bufferGate)
        {
            if (_disposed)
            {
                return;
            }

            if (_decodeException is not null || (_threadStarted && _decodeThreadExited))
            {
                // 后台解码线程已因致命异常退出，不可再停留在 ModeSeeking 无限输出静音。
                _decodeException ??= new IOException("音频解码线程已意外退出。");
                _sourceEof = true;
                _readPos = 0;
                _writePos = 0;
                _count = 0;
                _anchorTime = clamped;
                _playedFrames = 0;
                _seekRequestedTimestamp = 0;
                _resumeAfterSeek = resumeAfterSeek;
                _mode = resumeAfterSeek ? ModePlaying : ModePaused;
                return;
            }

            _mode = ModeSeeking;
            _seekGeneration++;
            _pendingSeekTarget = clamped;
            _seekRequestedTimestamp = Stopwatch.GetTimestamp();
            _resumeAfterSeek = resumeAfterSeek;
            _readPos = 0;
            _writePos = 0;
            _count = 0;
            _sourceEof = false;
            _anchorTime = clamped;
            _playedFrames = 0;
        }

        TryWakeDecoder();
    }

    public int Read(float[] buffer, int offset, int count)
    {
        if (_disposed || _renderStopRequested)
        {
            RevertMmcssIfOnRenderThread();
            TrySetEvent(_renderStoppedEvent);
            return 0;
        }

        EnsureRenderThreadPriority();

        var requested = count - (count % _channels);
        if (requested <= 0)
        {
            return 0;
        }

        var toCopy = 0;
        var eofAfterCopy = false;
        var hasDecodeException = false;
        var shouldWake = false;
        var isUnderrun = false;
        long underrunLogCount = 0;
        Exception? fatalException = null;
        TimeSpan? stalledSeekTarget = null;
        double stalledSeekSeconds = 0;
        int stalledSeekGen = 0;
        lock (_bufferGate)
        {
            if (_disposed || _renderStopRequested)
            {
                RevertMmcssIfOnRenderThread();
                TrySetEvent(_renderStoppedEvent);
                return 0;
            }

            if (_mode != ModePlaying)
            {
                if (_mode == ModeSeeking && (_decodeException is not null || (_threadStarted && _decodeThreadExited)))
                {
                    fatalException = _decodeException ?? new IOException("音频解码线程已意外退出。");
                }
                else
                {
                    if (_mode == ModeSeeking &&
                        _seekRequestedTimestamp > 0 &&
                        _seekStallLoggedGeneration != _seekGeneration)
                    {
                        var elapsedSeconds = Stopwatch.GetElapsedTime(_seekRequestedTimestamp).TotalSeconds;
                        if (elapsedSeconds >= SeekStallWarningSeconds)
                        {
                            _seekStallLoggedGeneration = _seekGeneration;
                            stalledSeekTarget = _pendingSeekTarget;
                            stalledSeekSeconds = elapsedSeconds;
                            stalledSeekGen = _seekGeneration;
                        }
                    }

                    ClearSamples(buffer, offset, count);
                    if (stalledSeekTarget is not null && _logger is not null)
                    {
                        var targetText = stalledSeekTarget.Value;
                        var seconds = stalledSeekSeconds;
                        var gen = stalledSeekGen;
                        ThreadPool.UnsafeQueueUserWorkItem(_ =>
                            _logger.Warn(
                                $"Audio seek stalled for {seconds:F1}s (target={targetText:mm\\:ss\\.fff}, gen={gen}); " +
                                "decode thread has not returned from decoder Read()."),
                            state: null);
                    }

                    return count;
                }
            }

            if (fatalException is not null)
            {
                toCopy = 0;
                eofAfterCopy = false;
                hasDecodeException = true;
                shouldWake = false;
            }
            else if (_count == 0)
            {
                if (_decodeException is not null)
                {
                    fatalException = _decodeException;
                    toCopy = 0;
                    eofAfterCopy = false;
                    hasDecodeException = true;
                    shouldWake = false;
                }
                else if (_sourceEof)
                {
                    RevertMmcssIfOnRenderThread();
                    TrySetEvent(_renderStoppedEvent);
                    return 0;
                }
                else
                {
                    // 临时欠载：补静音维持 WASAPI 硬件时钟不断流，不返回 0 以防误判曲目结束。
                    isUnderrun = true;
                    var underruns = Interlocked.Increment(ref _underrunCount);
                    if (underruns == 1 || underruns % 50 == 0)
                    {
                        underrunLogCount = underruns;
                    }

                    TryWakeDecoder();
                    ClearSamples(buffer, offset, count);
                }
            }
            else
            {
                toCopy = Math.Min(requested, _count);
                toCopy -= toCopy % _channels;
                ReadFromRingLocked(buffer, offset, toCopy);
                _playedFrames += toCopy / _channels;
                hasDecodeException = _decodeException is not null;
                eofAfterCopy = _sourceEof && _count == 0;
                shouldWake = !hasDecodeException && (_ring.Length - _count) >= _chunkSamples;
            }
        }

        if (isUnderrun)
        {
            if (underrunLogCount > 0 && _logger is not null)
            {
                var countSnapshot = underrunLogCount;
                ThreadPool.UnsafeQueueUserWorkItem(_ =>
                    _logger.Debug($"Audio ring buffer underrun #{countSnapshot}; outputting silence while decode catches up."),
                    state: null);
            }

            return count;
        }

        if (fatalException is not null)
        {
            RevertMmcssIfOnRenderThread();
            TrySetEvent(_renderStoppedEvent);
            ExceptionDispatchInfo.Capture(fatalException).Throw();
        }

        if (shouldWake)
        {
            TryWakeDecoder();
        }

        if (toCopy > 0)
        {
            _sampleSink?.Write(buffer, offset, toCopy);
            if (_durationSink is not null &&
                _durationAccountingEnabled &&
                (_shouldCountDuration is null || _shouldCountDuration()))
            {
                var ticks = _durationClock.AddFrames(toCopy / _channels);
                if (ticks > 0)
                {
                    _durationSink.RecordRenderedTicks(ticks);
                }
            }
        }

        if (toCopy < requested)
        {
            if (eofAfterCopy)
            {
                if (!hasDecodeException)
                {
                    RevertMmcssIfOnRenderThread();
                    TrySetEvent(_renderStoppedEvent);
                }

                return toCopy;
            }

            ClearSamples(buffer, offset + toCopy, requested - toCopy);
            TryWakeDecoder();
            return requested;
        }

        return toCopy;
    }

    public void Dispose() => _ = DisposeAndWait(DefaultDisposeJoinTimeout);

    /// <summary>
    /// 停止后台解码线程并等待其退出。返回 <c>true</c> 表示解码线程已安全退出，调用方可立即
    /// 释放底层解码器；返回 <c>false</c> 表示解码线程卡在原生解码 / COM 调用中未能按时返回，
    /// 此时保留同步句柄以免唤醒后抛异常，并由调用方避免同步释放底层解码器引发死锁。
    /// </summary>
    public bool DisposeAndWait(TimeSpan joinTimeout)
    {
        bool wasStarted;
        lock (_bufferGate)
        {
            _disposed = true;
            _renderStopRequested = true;
            wasStarted = _threadStarted;
        }

        TrySetEvent(_initialReadyEvent);
        TrySetEvent(_renderStoppedEvent);
        try
        {
            _decodeWakeEvent.Set();
        }
        catch (ObjectDisposedException)
        {
            // Ignore if already disposed.
        }

        var timeout = joinTimeout < TimeSpan.Zero ? TimeSpan.Zero : joinTimeout;
        var exited = !wasStarted || WaitForDecodeThreadExit(timeout);
        if (exited)
        {
            if (Interlocked.Exchange(ref _waitHandlesDisposed, 1) == 0)
            {
                _decodeWakeEvent.Dispose();
                _initialReadyEvent.Dispose();
                _renderStoppedEvent.Dispose();
            }
        }
        else
        {
            _logger?.Warn(
                $"Audio decode thread did not exit within {timeout.TotalMilliseconds:F0}ms during dispose; " +
                "deferring reader teardown to avoid deadlock.");
        }

        return exited;
    }

    private void DecodeLoop()
    {
        var handledGeneration = 0;
        float[] stagingBuffer = [];
        try
        {
            var source = _sourceFactory();

            while (!_disposed)
            {
                var currentGeneration = Volatile.Read(ref _seekGeneration);
                if (handledGeneration != currentGeneration)
                {
                    TimeSpan target;
                    int gen;
                    lock (_bufferGate)
                    {
                        if (_disposed)
                        {
                            return;
                        }

                        gen = _seekGeneration;
                        target = _pendingSeekTarget;
                    }

                    var seekStarted = Stopwatch.GetTimestamp();
                    _seekSource(target);
                    source = _sourceFactory();

                    if (stagingBuffer.Length < _prebufferSamples)
                    {
                        stagingBuffer = new float[_prebufferSamples];
                    }

                    var staged = 0;
                    var hitEof = false;
                    while (staged < _prebufferSamples && !_disposed)
                    {
                        if (Volatile.Read(ref _seekGeneration) != gen)
                        {
                            break;
                        }

                        var need = _prebufferSamples - staged;
                        var read = source.Read(stagingBuffer, staged, need);
                        read -= read % _channels;
                        if (read <= 0)
                        {
                            hitEof = true;
                            break;
                        }

                        staged += read;
                    }

                    var committed = false;
                    lock (_bufferGate)
                    {
                        if (_disposed || _seekGeneration != gen)
                        {
                            continue;
                        }

                        _readPos = 0;
                        _writePos = 0;
                        _count = 0;
                        WriteToRingLocked(stagingBuffer, 0, staged);
                        _sourceEof = hitEof;
                        handledGeneration = gen;
                        _seekRequestedTimestamp = 0;
                        committed = true;

                        if (_resumeAfterSeek)
                        {
                            _onBeforeResumeFromSeek?.Invoke();
                            _mode = ModePlaying;
                        }
                        else
                        {
                            _mode = ModePaused;
                        }
                    }

                    if (committed)
                    {
                        var elapsedMs = Stopwatch.GetElapsedTime(seekStarted).TotalMilliseconds;
                        if (elapsedMs >= 500)
                        {
                            _logger?.Warn(
                                $"Audio seek decoded slowly: target={target:mm\\:ss\\.fff}, " +
                                $"staged={staged / _channels} frames, elapsed={elapsedMs:F0}ms.");
                        }
                        else
                        {
                            _logger?.Debug(
                                $"Audio seek ready: target={target:mm\\:ss\\.fff}, " +
                                $"staged={staged / _channels} frames, elapsed={elapsedMs:F1}ms.");
                        }
                    }

                    if (!_disposed)
                    {
                        TrySetEvent(_initialReadyEvent);
                    }

                    continue;
                }

                int toRead;
                bool shouldWait;
                lock (_bufferGate)
                {
                    if (_disposed)
                    {
                        return;
                    }

                    if (_seekGeneration != handledGeneration)
                    {
                        continue;
                    }

                    var free = _ring.Length - _count;
                    if (_sourceEof || free < _channels || (free < _chunkSamples && _count >= _prebufferSamples))
                    {
                        shouldWait = true;
                        toRead = 0;
                    }
                    else
                    {
                        shouldWait = false;
                        toRead = Math.Min(_chunkSamples, free);
                        toRead -= toRead % _channels;
                    }
                }

                if (shouldWait || toRead <= 0)
                {
                    _decodeWakeEvent.WaitOne(50);
                    continue;
                }

                var decoded = source.Read(_decodeChunk, 0, toRead);
                decoded -= decoded % _channels;

                lock (_bufferGate)
                {
                    if (_disposed || _seekGeneration != handledGeneration)
                    {
                        continue;
                    }

                    if (decoded <= 0)
                    {
                        _sourceEof = true;
                        TrySetEvent(_initialReadyEvent);
                    }
                    else
                    {
                        WriteToRingLocked(_decodeChunk, 0, decoded);
                        if (_count >= _prebufferSamples)
                        {
                            TrySetEvent(_initialReadyEvent);
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logger?.Error("Audio decode thread failed", ex);
            lock (_bufferGate)
            {
                _decodeException ??= ex;
                _sourceEof = true;
                _seekRequestedTimestamp = 0;
                if (_mode == ModeSeeking)
                {
                    if (_resumeAfterSeek)
                    {
                        _onBeforeResumeFromSeek?.Invoke();
                        _mode = ModePlaying;
                    }
                    else
                    {
                        _mode = ModePaused;
                    }
                }
            }

            if (!_disposed)
            {
                TrySetEvent(_initialReadyEvent);
            }
        }
        finally
        {
            _decodeThreadExited = true;
        }
    }

    private void WriteToRingLocked(float[] source, int offset, int sampleCount)
    {
        if (sampleCount <= 0)
        {
            return;
        }

        var capacity = _ring.Length;
        var firstPart = Math.Min(sampleCount, capacity - _writePos);
        Array.Copy(source, offset, _ring, _writePos, firstPart);
        var remaining = sampleCount - firstPart;
        if (remaining > 0)
        {
            Array.Copy(source, offset + firstPart, _ring, 0, remaining);
        }

        _writePos = (_writePos + sampleCount) % capacity;
        _count += sampleCount;
    }

    private void ReadFromRingLocked(float[] destination, int offset, int sampleCount)
    {
        if (sampleCount <= 0)
        {
            return;
        }

        // NAudio 的 SampleToWaveProvider* 通过 WaveBuffer 联合体把 byte[] 强转成 float[] 传入；
        // Array.Copy / Array.Clear 会因运行时数组类型仍是 byte[] 而抛 ArrayTypeMismatchException
        // 或只清 1/4 长度，因此对调用方 destination 统一逐元素写入。
        var capacity = _ring.Length;
        var firstPart = Math.Min(sampleCount, capacity - _readPos);
        CopySamples(_ring, _readPos, destination, offset, firstPart);
        var remaining = sampleCount - firstPart;
        if (remaining > 0)
        {
            CopySamples(_ring, 0, destination, offset + firstPart, remaining);
        }

        _readPos = (_readPos + sampleCount) % capacity;
        _count -= sampleCount;
    }

    private static void CopySamples(
        float[] source,
        int sourceOffset,
        float[] destination,
        int destinationOffset,
        int count)
    {
        for (var i = 0; i < count; i++)
        {
            destination[destinationOffset + i] = source[sourceOffset + i];
        }
    }

    private static void ClearSamples(float[] buffer, int offset, int count)
    {
        for (var i = 0; i < count; i++)
        {
            buffer[offset + i] = 0f;
        }
    }

    private void TryWakeDecoder()
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            _decodeWakeEvent.Set();
        }
        catch (ObjectDisposedException)
        {
            // Ignore if already disposed concurrently.
        }
    }

    private static void TrySetEvent(ManualResetEventSlim manualEvent)
    {
        try
        {
            manualEvent.Set();
        }
        catch (ObjectDisposedException)
        {
            // Ignore if already disposed concurrently.
        }
    }

    private void EnsureRenderThreadPriority()
    {
        if (!_enableMmcss || Interlocked.CompareExchange(ref _mmcssInitialized, 1, 0) != 0)
        {
            return;
        }

        try
        {
            uint taskIndex = 0;
            var handle = AvSetMmThreadCharacteristicsW("Pro Audio", ref taskIndex);
            if (handle != IntPtr.Zero)
            {
                Volatile.Write(ref _mmcssThreadId, Environment.CurrentManagedThreadId);
                Volatile.Write(ref _mmcssHandle, handle);
                _logger?.Debug($"Registered WASAPI render thread with MMCSS 'Pro Audio' (taskIndex={taskIndex}).");
                return;
            }
        }
        catch
        {
            // Fall through to thread priority boost when avrt.dll is unavailable.
        }

        try
        {
            Thread.CurrentThread.Priority = ThreadPriority.Highest;
            _logger?.Debug("MMCSS registration unavailable; boosted WASAPI render thread to ThreadPriority.Highest.");
        }
        catch
        {
            // Ignore thread priority adjustment failures.
        }
    }

    private void RevertMmcssIfOnRenderThread()
    {
        var handle = Volatile.Read(ref _mmcssHandle);
        if (handle == IntPtr.Zero || Environment.CurrentManagedThreadId != Volatile.Read(ref _mmcssThreadId))
        {
            return;
        }

        Volatile.Write(ref _mmcssHandle, IntPtr.Zero);
        // 标记为终态（2）：该实例进入停止/EOF/异常后不再在尾声回调中重复注册 MMCSS。
        Volatile.Write(ref _mmcssInitialized, 2);
        try
        {
            AvRevertMmThreadCharacteristics(handle);
        }
        catch
        {
            // Ignore MMCSS revert failures.
        }
    }

    private static TimeSpan ClampPosition(TimeSpan position, TimeSpan totalDuration)
    {
        if (position < TimeSpan.Zero)
        {
            return TimeSpan.Zero;
        }

        if (totalDuration > TimeSpan.Zero && position > totalDuration)
        {
            return totalDuration;
        }

        return position;
    }

    [DllImport("avrt.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr AvSetMmThreadCharacteristicsW(string taskName, ref uint taskIndex);

    [DllImport("avrt.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AvRevertMmThreadCharacteristics(IntPtr avrtHandle);
}
