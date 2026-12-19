using System.Diagnostics;
using EchoGarage.Core.Abstractions;
using EchoGarage.Core.Models;
using EchoGarage.Core.Services;

namespace EchoGarage.Infrastructure.Audio;

/// <summary>
/// 播放可视化的数据源（ADR-023 §6）：音频线程把交错样本下混成单声道塞进环形缓冲，
/// UI 渲染线程每帧调用 <see cref="NextFrame"/> 取最新一段做 FFT，再交给 <see cref="SpectrumBallistics"/>
/// 推进弹道。整条路径没有后台线程、没有消息队列：窗口被遮挡 / 最小化时 WPF 不再出渲染帧，
/// 分析也随之停摆，不会白烧 CPU。
/// </summary>
public sealed class SpectrumAnalyzer : IAudioSampleSink, ISpectrumSource, IDisposable
{
    /// <summary>环形缓冲容量（单声道样本，2 的幂）：支持最长 8192 点 FFT 与亚缓冲时间窗滑动。</summary>
    private const int RingCapacity = 1 << 16;

    private const int RingMask = RingCapacity - 1;

    /// <summary>超过这个时间没有新样本（暂停 / 输出被释放）就按静音处理，让柱体自然落下去。</summary>
    private const double StaleSeconds = 0.15;

    private readonly object _gate = new();
    private readonly IAppLogger _logger;
    private readonly Func<long> _timestampProvider;
    private readonly float[] _ring = new float[RingCapacity];
    private readonly SpectrumBallistics _ballistics = new();

    private double[] _levelsA = [];
    private double[] _levelsB = [];
    private double[] _peaksA = [];
    private double[] _peaksB = [];
    private bool _useBufferB;
    private double[] _silentBands = [];
    private SpectrumProcessor? _processor;
    private SpectrumOptions _options = SpectrumOptions.Default;

    /// <summary>无锁顺序锁与写入快照（仅由音频线程 Write() 写入，UI 线程只读）。</summary>
    private long _writeSeq;
    private long _written;
    private int _lastBatchFrames;
    private long _lastWriteTimestamp;
    private int _appliedResetVersion;

    private int _wakeRequested;
    private int _resetVersion;
    private int _seenResetVersion;
    private int _lastSeenAppliedReset;
    private long _frames;
    private double _totalMs;
    private double _maxMs;
    private long _frameId;
    private long _lastWritten;
    private long _displayCursor;
    private double _staleSeconds;
    private int _sampleRate;
    private int _channels = 2;
    private volatile bool _disposed;

    public event EventHandler? ActivityDetected;

    public SpectrumAnalyzer(IAppLogger logger)
        : this(logger, Stopwatch.GetTimestamp)
    {
    }

    internal SpectrumAnalyzer(IAppLogger logger, Func<long> timestampProvider)
    {
        _logger = logger;
        _timestampProvider = timestampProvider ?? throw new ArgumentNullException(nameof(timestampProvider));
        EnsureBuffersLocked(_options.BandCount);
        _ballistics.Configure(_options);
    }

    /// <summary>运行统计（帧数 / 平均与最大分析耗时）。</summary>
    public SpectrumStats Stats
    {
        get
        {
            lock (_gate)
            {
                return new SpectrumStats(
                    Interlocked.Read(ref _frames),
                    _totalMs,
                    _maxMs,
                    _sampleRate,
                    _levelsA.Length);
            }
        }
    }

    /// <summary>输出链建立时由播放器调用（不在音频回调线程上）。</summary>
    public void Configure(int sampleRate, int channels)
    {
        var rate = sampleRate > 0 ? sampleRate : 48000;
        lock (_gate)
        {
            if (_sampleRate != rate || _processor is null)
            {
                Volatile.Write(ref _sampleRate, rate);
                // 在播放器后台线程预建处理器，避免切换采样率后首帧在 180Hz 渲染线程上触发冷分配尖峰。
                _processor = new SpectrumProcessor(_options, rate);
                EnsureBuffersLocked(_options.BandCount);
            }

            Volatile.Write(ref _channels, Math.Max(1, channels));
        }

        Reset();
    }

    /// <summary>音频线程回调：下混 + 写环形缓冲。作为顺序锁唯一写入方，不分配也不加锁。</summary>
    public void Write(float[] samples, int offset, int count)
    {
        if (_disposed || count <= 0)
        {
            return;
        }

        var channels = Volatile.Read(ref _channels);
        if (channels <= 0)
        {
            return;
        }

        var frames = count / channels;
        if (frames <= 0)
        {
            return;
        }

        var resetVersion = Volatile.Read(ref _resetVersion);
        var position = _appliedResetVersion != resetVersion ? 0L : _written;

        var ring = _ring;
        var index = (int)(position & RingMask);
        if (channels == 1)
        {
            for (var frame = 0; frame < frames; frame++)
            {
                ring[index] = samples[offset + frame];
                index = (index + 1) & RingMask;
            }
        }
        else
        {
            var inverse = 1f / channels;
            for (var frame = 0; frame < frames; frame++)
            {
                var sampleOffset = offset + frame * channels;
                var sum = 0f;
                for (var channel = 0; channel < channels; channel++)
                {
                    sum += samples[sampleOffset + channel];
                }

                ring[index] = sum * inverse;
                index = (index + 1) & RingMask;
            }
        }

        var seq = _writeSeq;
        Volatile.Write(ref _writeSeq, seq + 1);
        Volatile.Write(ref _written, position + frames);
        Volatile.Write(ref _lastBatchFrames, frames);
        Volatile.Write(ref _lastWriteTimestamp, _timestampProvider());
        Volatile.Write(ref _appliedResetVersion, resetVersion);
        Volatile.Write(ref _writeSeq, seq + 2);
        if (Volatile.Read(ref _wakeRequested) != 0 &&
            Interlocked.Exchange(ref _wakeRequested, 0) == 1)
        {
            ThreadPool.UnsafeQueueUserWorkItem(static state => ((SpectrumAnalyzer)state!).RaiseActivityDetected(), this);
        }
    }

    /// <summary>丢弃已缓冲的旧样本并复位弹道（跳转 / 停止 / 换曲）。可在 UI 或工作线程调用。</summary>
    public void Reset()
    {
        // 不触碰 _writeSeq / _written（保证单写者顺序锁奇偶性不被破坏）；
        // 通过递增 _resetVersion 让 Write() 与 NextFrame() 各自完成无锁复位。
        Interlocked.Increment(ref _resetVersion);
        lock (_gate)
        {
            _ballistics.Reset();
        }
    }

    /// <summary>请求在有新样本写入时触发一次 <see cref="ActivityDetected"/> 唤醒通知。</summary>
    public void RequestWakeNotification()
    {
        if (_disposed)
        {
            return;
        }

        Volatile.Write(ref _wakeRequested, 1);
        var resetVersion = Volatile.Read(ref _resetVersion);
        ReadWriteSnapshot(out var written, out _, out _, out var appliedResetVersion);
        var hasUnseenPostResetSamples =
            appliedResetVersion == resetVersion &&
            written > 0 &&
            (appliedResetVersion != Volatile.Read(ref _lastSeenAppliedReset) ||
             written != Volatile.Read(ref _lastWritten));
        if (hasUnseenPostResetSamples &&
            Interlocked.Exchange(ref _wakeRequested, 0) == 1)
        {
            ThreadPool.UnsafeQueueUserWorkItem(static state => ((SpectrumAnalyzer)state!).RaiseActivityDetected(), this);
        }
    }

    /// <summary>整体替换分析参数（设置页 / 启动时调用），下一帧生效。</summary>
    public void Apply(VisualizationSettings settings)
    {
        var options = SpectrumOptions.From(settings.Spectrum);
        lock (_gate)
        {
            _options = options;
            var rate = _sampleRate > 0 ? _sampleRate : 48000;
            _processor = new SpectrumProcessor(options, rate);
            EnsureBuffersLocked(options.BandCount);
            _ballistics.Configure(options);
        }

        _logger.Debug(
            $"Spectrum options: bands={options.BandCount}, fft={options.FftSize}, " +
            $"range={options.MinFrequency:0.#}-{options.MaxFrequency:0.#}Hz, floor={options.FloorDb:0.#}dB, " +
            $"slope={options.SlopeDbPerOctave:0.#}dB/oct, summation={options.Summation}, peaks={options.ShowPeaks}.");
    }

    /// <summary>
    /// 计算一帧（在 UI 渲染线程调用）：取最新 FFT 长度样本 → 频段 dB → 弹道 → 归一化柱高。
    /// 没有新样本（暂停 / 未播放）时按静音推进，柱体会在释放速度内落回底部。
    /// </summary>
    public SpectrumFrame NextFrame(double dtSeconds)
    {
        var dt = double.IsFinite(dtSeconds) ? Math.Clamp(dtSeconds, 0.001, 0.5) : 1.0 / 60.0;
        var processor = EnsureProcessor();
        var started = Stopwatch.GetTimestamp();

        var resetVersion = Volatile.Read(ref _resetVersion);
        if (resetVersion != _seenResetVersion)
        {
            _seenResetVersion = resetVersion;
            _displayCursor = 0;
            _staleSeconds = 0;
        }

        ReadWriteSnapshot(out var written, out var batchFrames, out var writeTimestamp, out var appliedResetVersion);
        var channels = Volatile.Read(ref _channels);
        double[] measured;

        var resetPending = appliedResetVersion != resetVersion;
        if (resetPending || written < processor.FftSize || channels <= 0)
        {
            // 始终更新 _lastWritten / _lastSeenAppliedReset，防止 0 < written < FftSize 时
            // RequestWakeNotification() 反复误判有新样本导致唤醒/休眠空转。
            Volatile.Write(ref _lastWritten, written);
            Volatile.Write(ref _lastSeenAppliedReset, appliedResetVersion);
            if (resetPending)
            {
                _displayCursor = 0;
            }

            measured = _silentBands;
            _staleSeconds += dt;
        }
        else
        {
            if (written == Volatile.Read(ref _lastWritten) &&
                appliedResetVersion == Volatile.Read(ref _lastSeenAppliedReset))
            {
                _staleSeconds += dt;
            }
            else
            {
                _staleSeconds = 0;
            }

            Volatile.Write(ref _lastWritten, written);
            Volatile.Write(ref _lastSeenAppliedReset, appliedResetVersion);
            if (_staleSeconds > StaleSeconds)
            {
                measured = _silentBands;
            }
            else
            {
                // 亚缓冲时间窗滑动：音频回调一次写入一整块（例如 20–100 ms）样本，高刷显示
                // 期间按真实经过时间推进读取游标，让 180 Hz 等高刷新率渲染每帧拿到新鲜片段。
                var maxLagFrames = Math.Min(
                    Math.Max(0, batchFrames),
                    Math.Min(
                        (int)Math.Min(int.MaxValue, written - processor.FftSize),
                        (int)Math.Round(processor.SampleRate * 0.15)));
                var baseEnd = written - maxLagFrames;
                var elapsedSeconds = writeTimestamp > 0
                    ? Math.Clamp((_timestampProvider() - writeTimestamp) / (double)Stopwatch.Frequency, 0.0, 0.25)
                    : 0.0;
                var idealEnd = baseEnd + (long)Math.Round(elapsedSeconds * processor.SampleRate);
                var minValidEnd = Math.Max((long)processor.FftSize, written - (RingCapacity - processor.FftSize));
                var clampedIdeal = Math.Clamp(idealEnd, minValidEnd, written);

                if (_displayCursor < minValidEnd || _displayCursor > written)
                {
                    _displayCursor = clampedIdeal;
                }
                else if (clampedIdeal > _displayCursor)
                {
                    _displayCursor = clampedIdeal;
                }

                var start = _displayCursor - processor.FftSize;
                var input = processor.InputScratch;
                for (var i = 0; i < input.Length; i++)
                {
                    input[i] = _ring[(int)((start + i) & RingMask)];
                }

                var bandDb = processor.ComputeBandDb(input);
                measured = bandDb;
            }
        }

        double[] levels;
        double[] peaks;
        var isSilent = false;
        var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        lock (_gate)
        {
            var useB = _useBufferB;
            _useBufferB = !useB;
            levels = useB ? _levelsB : _levelsA;
            peaks = useB ? _peaksB : _peaksA;
            // 若 UI 线程在帧计算中途通过 Apply() 改了分段数/参数，丢弃过期尺寸的 measured，避免残留半截假峰值。
            var effectiveMeasured = ReferenceEquals(measured, _silentBands) ||
                                    !ReferenceEquals(processor.Options, _options) ||
                                    measured.Length != levels.Length
                ? _silentBands
                : measured;
            isSilent = ReferenceEquals(effectiveMeasured, _silentBands);
            _ballistics.Update(effectiveMeasured, dt, levels, peaks);
            _totalMs += elapsed;
            if (elapsed > _maxMs)
            {
                _maxMs = elapsed;
            }
        }

        var frame = new SpectrumFrame(levels, peaks, ++_frameId, isSilent);
        Interlocked.Increment(ref _frames);
        return frame;
    }

    public void Dispose()
    {
        _disposed = true;
        Volatile.Write(ref _wakeRequested, 0);
        Interlocked.Increment(ref _resetVersion);
    }

    private void ReadWriteSnapshot(
        out long written,
        out int batchFrames,
        out long writeTimestamp,
        out int appliedResetVersion)
    {
        for (var attempt = 0; attempt < 8; attempt++)
        {
            var s1 = Volatile.Read(ref _writeSeq);
            if ((s1 & 1) != 0)
            {
                Thread.SpinWait(1);
                continue;
            }

            written = Volatile.Read(ref _written);
            batchFrames = Volatile.Read(ref _lastBatchFrames);
            writeTimestamp = Volatile.Read(ref _lastWriteTimestamp);
            appliedResetVersion = Volatile.Read(ref _appliedResetVersion);
            var s2 = Volatile.Read(ref _writeSeq);
            if (s1 == s2)
            {
                return;
            }
        }

        written = Volatile.Read(ref _written);
        batchFrames = Volatile.Read(ref _lastBatchFrames);
        writeTimestamp = Volatile.Read(ref _lastWriteTimestamp);
        appliedResetVersion = Volatile.Read(ref _appliedResetVersion);
    }

    private void RaiseActivityDetected()
    {
        if (!_disposed)
        {
            ActivityDetected?.Invoke(this, EventArgs.Empty);
        }
    }

    private SpectrumProcessor EnsureProcessor()
    {
        var rate = _sampleRate > 0 ? _sampleRate : 48000;
        var options = _options;
        var processor = _processor;
        if (processor is not null && processor.SampleRate == rate && ReferenceEquals(processor.Options, options))
        {
            return processor;
        }

        lock (_gate)
        {
            processor = _processor;
            if (processor is not null && processor.SampleRate == rate && ReferenceEquals(processor.Options, options))
            {
                return processor;
            }

            processor = new SpectrumProcessor(options, rate);
            _processor = processor;
            EnsureBuffersLocked(options.BandCount);
            _ballistics.Configure(options);
            return processor;
        }
    }

    private void EnsureBuffersLocked(int bandCount)
    {
        if (_levelsA.Length != bandCount)
        {
            _levelsA = new double[bandCount];
            _levelsB = new double[bandCount];
            _peaksA = new double[bandCount];
            _peaksB = new double[bandCount];
            _silentBands = new double[bandCount];
        }

        // “静音测量值”取显示下限本身：弹道会从当前高度按释放速度平滑落下去，而不是突然清零。
        Array.Fill(_silentBands, _options.FloorDb);
    }
}
