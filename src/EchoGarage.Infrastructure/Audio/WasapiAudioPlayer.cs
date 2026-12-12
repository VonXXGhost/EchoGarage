using EchoGarage.Core.Abstractions;
using EchoGarage.Core.Models;
using EchoGarage.Core.Services;
using EchoGarage.Infrastructure.Cue;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;

namespace EchoGarage.Infrastructure.Audio;

/// <summary>
/// WASAPI playback through NAudio. Shared mode feeds the device mix format so the
/// OS mixer does no implicit conversion; exclusive mode negotiates the source format
/// and falls back through a small ladder of widely supported formats.
/// </summary>
public sealed class WasapiAudioPlayer : IAudioPlayer
{
    /// <summary>
    /// 独占模式下 WASAPI 的回调周期等于请求的缓冲区时长。搭配软件预解码环形缓冲与 MMCSS
    /// 实时线程后，从 20 ms 起协商硬件周期，既维持约 50 Hz 频谱流畅度，又避免 10 ms 极窄窗
    /// 口下因 USB DAC 驱动/系统抖动导致的偶发欠载杂音；失败时再逐级放宽。
    /// </summary>
    private static readonly int[] ExclusiveLatencyMilliseconds = [20, 30, 50, 100];

    private static readonly int[] SharedLatencyMilliseconds = [100];

    private readonly object _gate = new();
    private readonly IAppLogger _logger;
    private readonly IAudioSampleSink? _sampleSink;
    private readonly CueSheetRegistry? _cueSheets;

    private WasapiOut? _output;
    private ISampleAudioReader? _reader;
    private BufferedAudioSampleProvider? _bufferedProvider;
    private SmoothVolumeSampleProvider? _volumeProvider;
    private MMDevice? _device;
    private WaveFormat? _deviceMixFormat;
    private string? _deviceId;
    private OutputMode _mode = OutputMode.Shared;
    private volatile AudioPlaybackState _state = AudioPlaybackState.Stopped;
    private volatile string _outputDescription = "未初始化";
    private volatile string? _outputFallbackNotice;
    private volatile AudioOutputFormatInfo? _outputFormat;
    private volatile AudioPipelineInfo? _pipeline;
    private double _volume = 0.75;
    private int _activeLatencyMilliseconds = 20;
    private TimeSpan _lastKnownPosition;
    private bool _userStopRequested;
    private bool _disposed;

    /// <summary>当前输出实际使用的端点 ID（用于判断设备是否在播放中消失）。</summary>
    private string? _activeDeviceId;

    /// <summary>播放因输出设备消失而中断；设备回退 / 恢复后应继续播放。</summary>
    private bool _pendingResumeAfterDeviceLoss;

    /// <summary>有等待在后台重建输出后立即开始播放的请求（避免 Play() 阻塞 UI 线程）。</summary>
    private bool _resumeRequested;

    /// <summary>有等待消费的输出重建请求（由后台 worker 执行，避免阻塞 UI 线程）。</summary>
    private bool _reconfigureRequested;

    private bool _reconfigureWorkerActive;

    /// <summary>停止输出时等待后台解码线程退出的上限；超时后剥离卡死的解码器，避免阻塞切歌或退出。</summary>
    internal TimeSpan DecodeStopTimeout { get; set; } = TimeSpan.FromMilliseconds(1500);

    /// <summary>UI 线程调用 <see cref="Seek"/> 时等待 <c>_gate</c> 的上限，避免切歌/加载期间卡死界面。</summary>
    internal int SeekLockTimeoutMilliseconds { get; set; } = 150;

    /// <summary>仅测试注入：替换默认 <see cref="AudioReaderFactory.Create"/> 以验证卡死解码器恢复。</summary>
    internal Func<string, ISampleAudioReader>? ReaderFactoryOverride { get; set; }

    public WasapiAudioPlayer(
        IAppLogger logger,
        IAudioSampleSink? sampleSink = null,
        CueSheetRegistry? cueSheets = null)
    {
        _logger = logger;
        _sampleSink = sampleSink;
        _cueSheets = cueSheets;
    }

    public event EventHandler<AudioPlaybackStateChangedEventArgs>? StateChanged;
    public event EventHandler? PlaybackEnded;

    public AudioPlaybackState State => _state;

    /// <summary>
    /// UI 线程专用的无阻塞播放快照。加载 / 切换输出时 <c>_gate</c> 会被后台加载线程持有数百
    /// 毫秒（WASAPI 初始化、格式协商），进度计时器如果直接读 <see cref="State"/> /
    /// <see cref="Position"/> 会把 UI 线程一起堵住，表现为切歌时整个界面卡住一下。
    /// 这里用零超时的 <see cref="Monitor.TryEnter(object)"/>：锁被占用就返回 false，调用方跳过本帧。
    /// </summary>
    public bool TryReadPlaybackSnapshot(out AudioPlaybackState state, out TimeSpan position, out TimeSpan duration)
    {
        state = _state;
        position = TimeSpan.Zero;
        duration = TimeSpan.Zero;
        if (!Monitor.TryEnter(_gate))
        {
            return false;
        }

        try
        {
            state = _state;
            try
            {
                position = ReadCurrentPositionLocked();
                duration = _reader?.TotalTime ?? TimeSpan.Zero;
            }
            catch
            {
                position = TimeSpan.Zero;
                duration = TimeSpan.Zero;
            }

            return true;
        }
        finally
        {
            Monitor.Exit(_gate);
        }
    }

    public TimeSpan Position
    {
        get
        {
            lock (_gate)
            {
                try
                {
                    return ReadCurrentPositionLocked();
                }
                catch
                {
                    return TimeSpan.Zero;
                }
            }
        }
    }

    public TimeSpan Duration
    {
        get
        {
            lock (_gate)
            {
                try
                {
                    return _reader?.TotalTime ?? TimeSpan.Zero;
                }
                catch
                {
                    return TimeSpan.Zero;
                }
            }
        }
    }

    public string? CurrentTrackPath { get; private set; }

    public double Volume
    {
        get => _volume;
        set
        {
            _volume = Math.Clamp(value, 0, 1);
            var provider = _volumeProvider;
            if (provider is not null)
            {
                provider.TargetGain = (float)_volume;
            }
        }
    }

    public string OutputDescription => _outputDescription;

    public string? OutputFallbackNotice => _outputFallbackNotice;

    public AudioOutputFormatInfo? OutputFormat => _outputFormat;

    /// <inheritdoc />
    public AudioPipelineInfo? Pipeline => _pipeline;

    public IReadOnlyList<AudioDeviceInfo> GetOutputDevices()
    {
        try
        {
            return WasapiOutputDeviceEnumerator.GetActiveRenderDevices();
        }
        catch (Exception ex)
        {
            _logger.Error("Enumerating audio devices failed", ex);
            return [];
        }
    }

    public void Warmup()
    {
        string? ffmpegVersion = null;
        try
        {
            ffmpegVersion = FfmpegNative.GetVersionInfo();
        }
        catch (Exception ex)
        {
            _logger.Warn($"FFmpeg decoder warmup failed: {ex.Message}");
        }

        try
        {
            using var enumerator = new MMDeviceEnumerator();
            using var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            _ = device.AudioClient.MixFormat;
            _logger.Info(ffmpegVersion is null
                ? $"Audio warmup completed ({device.FriendlyName})."
                : $"Audio warmup completed ({device.FriendlyName}; {ffmpegVersion}).");
        }
        catch (Exception ex)
        {
            _logger.Warn($"Audio warmup failed: {ex.Message}");
        }
    }

    public void ConfigureOutput(string? deviceId, OutputMode mode)
    {
        var normalizedId = string.IsNullOrWhiteSpace(deviceId) ? null : deviceId.Trim();
        var scheduleRebuild = false;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            var deviceChanged = !string.Equals(_deviceId, normalizedId, StringComparison.OrdinalIgnoreCase);
            var modeChanged = _mode != mode;
            _deviceId = normalizedId;
            _mode = mode;

            if (!deviceChanged && !modeChanged && !_pendingResumeAfterDeviceLoss && !_reconfigureRequested)
            {
                return;
            }

            if ((_output is not null || _resumeRequested) && _reader is not null)
            {
                // 正在播放 / 已加载 / 等待恢复：在后台线程重建输出，不能在 UI 线程同步等待 WASAPI 初始化。
                _reconfigureRequested = true;
                if (!_reconfigureWorkerActive)
                {
                    _reconfigureWorkerActive = true;
                    scheduleRebuild = true;
                }
            }
            else
            {
                // 没有活动输出时只需丢弃缓存的设备，下次播放按新配置重新获取。
                DisposeDevice();
                _pendingResumeAfterDeviceLoss = false;
            }
        }

        _logger.Info($"Audio output configured: device={normalizedId ?? "(default)"}, mode={mode}");
        if (scheduleRebuild)
        {
            _ = Task.Run(ReconfigureOutputWorker);
        }
    }

    /// <summary>
    /// 消费输出重建请求的串行 worker。重建期间（WASAPI 初始化 / 格式协商）可能又有新的
    /// 设备变化请求进来，这里循环处理，直到没有待办请求再退出。
    /// </summary>
    private void ReconfigureOutputWorker()
    {
        while (true)
        {
            AudioPlaybackStateChangedEventArgs? stateArgs;
            lock (_gate)
            {
                if (_disposed || !_reconfigureRequested)
                {
                    _reconfigureWorkerActive = false;
                    return;
                }

                _reconfigureRequested = false;
                try
                {
                    stateArgs = RebuildOutputForConfiguration();
                }
                catch (Exception ex)
                {
                    _logger.Error("Rebuilding audio output failed", ex);
                    _resumeRequested = false;
                    stateArgs = TransitionState(AudioPlaybackState.Stopped, CurrentTrackPath, ex.Message);
                }
            }

            RaiseStateChanged(stateArgs);
        }
    }

    /// <summary>
    /// 用当前 <c>_deviceId / _mode</c> 重建输出，并在原来处于播放 / 暂停（或设备丢失中断 / 待恢复）时
    /// 从原位置继续。调用方必须持有 <c>_gate</c>，并负责在锁外发布返回的状态事件。
    /// </summary>
    private AudioPlaybackStateChangedEventArgs? RebuildOutputForConfiguration()
    {
        var reader = _reader;
        if (reader is null)
        {
            DisposeDevice();
            _pendingResumeAfterDeviceLoss = false;
            _resumeRequested = false;
            return null;
        }

        var path = CurrentTrackPath;
        var position = ReadCurrentPositionLocked();

        if (_output is null)
        {
            var shouldStart = (_resumeRequested || _pendingResumeAfterDeviceLoss) && !_userStopRequested;
            _resumeRequested = false;
            _pendingResumeAfterDeviceLoss = false;
            DisposeDevice();
            if (!shouldStart)
            {
                return null;
            }

            try
            {
                StartOutput(reader, position, keepReaderPosition: false);
                _logger.Info($"Audio output started on {_outputDescription} at {position}.");
                return TransitionState(AudioPlaybackState.Playing, path, notice: _outputFallbackNotice);
            }
            catch (Exception ex)
            {
                _logger.Error($"Starting audio output on {_deviceId ?? "(default)"} failed", ex);
                return TransitionState(AudioPlaybackState.Stopped, path, ex.Message);
            }
        }

        var wasPlaying = _state == AudioPlaybackState.Playing;
        var wasPaused = _state == AudioPlaybackState.Paused;
        var resumeAfterDeviceLoss = _pendingResumeAfterDeviceLoss;
        var resumeRequested = _resumeRequested;
        var shouldResume = (wasPlaying || wasPaused || resumeAfterDeviceLoss || resumeRequested) && !_userStopRequested;
        _resumeRequested = false;
        _lastKnownPosition = position;
        var (decodeStopped, stuckProvider) = TeardownOutput();
        if (!decodeStopped)
        {
            DisposeReader(decodeThreadExited: false, stuckProvider);
            return TransitionState(AudioPlaybackState.Stopped, path, "音频解码未响应，已重置当前播放。");
        }

        if (!shouldResume)
        {
            return null;
        }

        if (wasPaused && !wasPlaying && !resumeAfterDeviceLoss && !resumeRequested)
        {
            // 暂停状态不立即重建输出：先把读取器校准到实际已播位置，下次 Play() 按新配置启动。
            try
            {
                reader.CurrentTime = position;
            }
            catch
            {
                // Ignore seek errors while releasing paused output.
            }

            _lastKnownPosition = position;
            _logger.Info("Audio output released while paused; it will be recreated on resume.");
            return null;
        }

        try
        {
            StartOutput(reader, position, keepReaderPosition: false);
            _logger.Info($"Audio output rebuilt on {_outputDescription} at {position}.");
            return TransitionState(AudioPlaybackState.Playing, path, notice: _outputFallbackNotice);
        }
        catch (Exception ex)
        {
            _logger.Error($"Rebuilding audio output on {_deviceId ?? "(default)"} failed", ex);
            return TransitionState(AudioPlaybackState.Stopped, path, ex.Message);
        }
    }

    public Task LoadAsync(string path, bool playWhenReady, CancellationToken cancellationToken = default)
    {
        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();

            AudioPlaybackStateChangedEventArgs loadingArgs;
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                cancellationToken.ThrowIfCancellationRequested();
                loadingArgs = TransitionState(AudioPlaybackState.Loading, path);
            }

            RaiseStateChanged(loadingArgs);

            AudioPlaybackStateChangedEventArgs? completionArgs = null;
            Exception? failure = null;
            var toreDownPrevious = false;
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    _resumeRequested = false;
                    _reconfigureRequested = false;
                    _lastKnownPosition = TimeSpan.Zero;
                    toreDownPrevious = true;
                    var (decodeStopped, stuckProvider) = TeardownOutput();
                    DisposeReader(decodeStopped, stuckProvider);
                    DisposeDevice();
                    CurrentTrackPath = path;

                    var reader = ReaderFactoryOverride is not null
                        ? ReaderFactoryOverride(path)
                        : AudioReaderFactory.Create(path, _cueSheets);
                    _reader = reader;

                    if (playWhenReady)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        StartOutput(reader, TimeSpan.Zero, keepReaderPosition: true);
                        completionArgs = TransitionState(
                            AudioPlaybackState.Playing,
                            path,
                            notice: _outputFallbackNotice);
                    }
                    else
                    {
                        completionArgs = TransitionState(AudioPlaybackState.Stopped, path);
                    }
                }
                catch (OperationCanceledException ex)
                {
                    if (toreDownPrevious)
                    {
                        var (decodeStopped, stuckProvider) = TeardownOutput();
                        DisposeReader(decodeStopped, stuckProvider);
                    }

                    if (_state == AudioPlaybackState.Loading)
                    {
                        completionArgs = TransitionState(AudioPlaybackState.Stopped, CurrentTrackPath);
                    }

                    failure = ex;
                }
                catch (Exception ex)
                {
                    _logger.Error($"Failed to load {path}", ex);
                    var (decodeStopped, stuckProvider) = TeardownOutput();
                    if (!decodeStopped)
                    {
                        DisposeReader(decodeThreadExited: false, stuckProvider);
                    }

                    completionArgs = TransitionState(AudioPlaybackState.Stopped, path, ex.Message);
                    failure = ex;
                }
            }

            RaiseStateChanged(completionArgs);
            if (failure is not null)
            {
                ExceptionDispatchInfo.Capture(failure).Throw();
            }
        }, cancellationToken);
    }

    public void Play()
    {
        AudioPlaybackStateChangedEventArgs? stateArgs = null;
        var scheduleRebuild = false;
        lock (_gate)
        {
            if (_disposed || _reader is null)
            {
                return;
            }

            if (_output is not null)
            {
                _userStopRequested = false;
                _resumeRequested = false;
                _volumeProvider?.TriggerFadeIn();
                _bufferedProvider?.SetPaused(false);
                if (_output.PlaybackState != PlaybackState.Playing)
                {
                    _output.Play();
                }

                stateArgs = TransitionState(
                    AudioPlaybackState.Playing,
                    CurrentTrackPath,
                    notice: _outputFallbackNotice);
            }
            else
            {
                // 输出在暂停 / 设备丢失期间被释放：在后台 worker 重建 WASAPI 输出，
                // 避免在 UI 线程同步阻塞约 1 秒。
                _userStopRequested = false;
                _resumeRequested = true;
                _reconfigureRequested = true;
                if (!_reconfigureWorkerActive)
                {
                    _reconfigureWorkerActive = true;
                    scheduleRebuild = true;
                }

                if (_state != AudioPlaybackState.Loading)
                {
                    stateArgs = TransitionState(AudioPlaybackState.Loading, CurrentTrackPath);
                }
            }
        }

        RaiseStateChanged(stateArgs);
        if (scheduleRebuild)
        {
            _ = Task.Run(ReconfigureOutputWorker);
        }
    }

    public void Pause()
    {
        AudioPlaybackStateChangedEventArgs? stateArgs;
        lock (_gate)
        {
            if (_output is null || _state != AudioPlaybackState.Playing)
            {
                return;
            }

            _resumeRequested = false;
            FadeOutAndWait(_output, _volumeProvider, _activeLatencyMilliseconds);
            if (_bufferedProvider is not null)
            {
                // 独占模式下不断流，由缓冲器输出静音维持硬件时钟，避免漏交 DMA 缓冲区或底噪。
                _bufferedProvider.SetPaused(true);
                _lastKnownPosition = _bufferedProvider.CurrentPosition;
            }
            else
            {
                _output.Pause();
            }

            stateArgs = TransitionState(AudioPlaybackState.Paused, CurrentTrackPath);
        }

        RaiseStateChanged(stateArgs);
    }

    public void Stop()
    {
        AudioPlaybackStateChangedEventArgs stateArgs;
        lock (_gate)
        {
            _userStopRequested = true;
            _resumeRequested = false;
            _reconfigureRequested = false;
            _lastKnownPosition = TimeSpan.Zero;
            var (decodeStopped, stuckProvider) = TeardownOutput();
            if (!decodeStopped)
            {
                DisposeReader(decodeThreadExited: false, stuckProvider);
            }
            else if (_reader is not null)
            {
                try
                {
                    _reader.CurrentTime = TimeSpan.Zero;
                }
                catch
                {
                    // Ignore seek errors on stop.
                }
            }

            stateArgs = TransitionState(AudioPlaybackState.Stopped, CurrentTrackPath);
        }

        RaiseStateChanged(stateArgs);
    }

    public void Seek(TimeSpan position)
    {
        AudioPlaybackStateChangedEventArgs? stateArgs = null;
        var lockEntered = Monitor.TryEnter(_gate, Math.Max(0, SeekLockTimeoutMilliseconds));
        if (!lockEntered)
        {
            _logger.Warn($"Seek to {position:mm\\:ss\\.fff} skipped because audio player is busy (state={_state}).");
            return;
        }

        try
        {
            if (_reader is null)
            {
                return;
            }

            var target = position < TimeSpan.Zero ? TimeSpan.Zero : position;
            if (target > _reader.TotalTime)
            {
                target = _reader.TotalTime;
            }

            var wasPlaying = _state == AudioPlaybackState.Playing;
            var currentPos = ReadCurrentPositionLocked();
            _logger.Debug(
                $"Seek request: target={target:mm\\:ss\\.fff} reader={currentPos:mm\\:ss\\.fff} " +
                $"total={_reader.TotalTime:mm\\:ss\\.fff} wasPlaying={wasPlaying} " +
                $"output={(_output is null ? "none" : _output.PlaybackState.ToString())}");
            try
            {
                if (_output is not null && _bufferedProvider is not null)
                {
                    // 不断流平滑 Seek：先 8ms 淡出到静音，再交给后台解码线程执行寻址与重填，
                    // 期间音频回调线程持续输出静音维持 DAC 时钟，到位后自动微淡入恢复。
                    if (wasPlaying)
                    {
                        FadeOutAndWait(_output, _volumeProvider, _activeLatencyMilliseconds);
                    }

                    _sampleSink?.Reset();
                    _bufferedProvider.RequestSeek(target, resumeAfterSeek: wasPlaying);
                    _lastKnownPosition = target;

                    if (wasPlaying)
                    {
                        stateArgs = TransitionState(
                            AudioPlaybackState.Playing,
                            CurrentTrackPath,
                            notice: _outputFallbackNotice);
                    }
                }
                else
                {
                    if (wasPlaying)
                    {
                        var (decodeStopped, stuckProvider) = TeardownOutput();
                        if (!decodeStopped)
                        {
                            DisposeReader(decodeThreadExited: false, stuckProvider);
                            stateArgs = TransitionState(AudioPlaybackState.Stopped, CurrentTrackPath, "音频解码未响应，无法跳转。");
                        }
                        else
                        {
                            _reader.CurrentTime = target;
                            _lastKnownPosition = target;
                            _sampleSink?.Reset();

                            StartOutput(_reader, target, keepReaderPosition: true);
                            stateArgs = TransitionState(
                                AudioPlaybackState.Playing,
                                CurrentTrackPath,
                                notice: _outputFallbackNotice);
                        }
                    }
                    else
                    {
                        _reader.CurrentTime = target;
                        _lastKnownPosition = target;
                        _sampleSink?.Reset();
                    }
                }

                _logger.Info($"Seeked to {target:mm\\:ss\\.fff} (playing={wasPlaying}).");
            }
            catch (Exception ex)
            {
                _logger.Error($"Seek to {target} failed", ex);
                stateArgs = TransitionState(AudioPlaybackState.Stopped, CurrentTrackPath, ex.Message);
            }
        }
        finally
        {
            Monitor.Exit(_gate);
        }

        RaiseStateChanged(stateArgs);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _resumeRequested = false;
            _reconfigureRequested = false;
            var (decodeStopped, stuckProvider) = TeardownOutput();
            DisposeReader(decodeStopped, stuckProvider);
            DisposeDevice();
        }
    }

    private void StartOutput(ISampleAudioReader reader, TimeSpan position, bool keepReaderPosition = false)
    {
        if (!keepReaderPosition && position > TimeSpan.Zero)
        {
            reader.CurrentTime = position;
        }

        var device = GetOrCreateDevice();
        if (TryStartOutputForMode(reader, device, _mode, position, keepReaderPosition, out var lastError))
        {
            return;
        }

        if (_mode == OutputMode.Exclusive)
        {
            _logger.Warn(
                $"Exclusive WASAPI output failed on {device.FriendlyName} ({lastError?.Message}); temporarily falling back to shared mode.");
            DisposeDevice();
            device = GetOrCreateDevice();
            if (TryStartOutputForMode(reader, device, OutputMode.Shared, position, keepReaderPosition, out lastError))
            {
                return;
            }
        }

        throw new InvalidOperationException(
            $"无法使用当前输出设备播放该文件：{lastError?.Message ?? "未知错误"}", lastError);
    }

    private bool TryStartOutputForMode(
        ISampleAudioReader reader,
        MMDevice device,
        OutputMode mode,
        TimeSpan position,
        bool keepReaderPosition,
        out Exception? lastError)
    {
        var formats = BuildTargetFormats(device, reader.WaveFormat, mode);
        var latencies = mode == OutputMode.Exclusive
            ? ExclusiveLatencyMilliseconds
            : SharedLatencyMilliseconds;
        lastError = null;

        foreach (var (format, description) in formats)
        {
            // 独占模式必须先自己确认精确格式可用：WasapiOut.Init 在格式不被支持时会静默
            // 选用「最接近的格式」并做 DMO 重采样，那样输出位深就不再是我们请求的格式了。
            if (mode == OutputMode.Exclusive)
            {
                try
                {
                    if (!device.AudioClient.IsFormatSupported(AudioClientShareMode.Exclusive, format))
                    {
                        _logger.Debug($"Output format {description} unsupported in exclusive mode; trying next.");
                        continue;
                    }
                }
                catch (Exception ex)
                {
                    lastError = ex;
                    _logger.Debug($"Exclusive format check failed for {description}: {ex.Message}");
                    continue;
                }
            }

            var attempt = 0;
            foreach (var latencyMilliseconds in latencies)
            {
                WasapiOut? output = null;
                BufferedAudioSampleProvider? bufferedProvider = null;
                try
                {
                    // 每次重试（或需要显式定位时）都回到请求位置：前一次尝试可能已经预解码推进过文件位置。
                    if (!keepReaderPosition || attempt > 0)
                    {
                        reader.CurrentTime = position;
                    }

                    attempt++;
                    _sampleSink?.Configure(format.SampleRate, format.Channels);

                    var targetRate = format.SampleRate;
                    var targetChannels = format.Channels;
                    SmoothVolumeSampleProvider? volumeProvider = null;
                    bufferedProvider = new BufferedAudioSampleProvider(
                        sourceFactory: () => Convert(reader, targetRate, targetChannels),
                        seekSource: target => reader.CurrentTime = target,
                        waveFormat: WaveFormat.CreateIeeeFloatWaveFormat(targetRate, targetChannels),
                        initialPosition: position,
                        totalDuration: reader.TotalTime,
                        sampleSink: _sampleSink,
                        onBeforeResumeFromSeek: () => volumeProvider?.TriggerFadeIn(),
                        logger: _logger,
                        bufferMilliseconds: 500,
                        prebufferMilliseconds: 60,
                        enableMmcss: true);

                    volumeProvider = new SmoothVolumeSampleProvider(bufferedProvider, (float)_volume);
                    IWaveProvider waveProvider = CreateWaveProvider(volumeProvider, format);
                    bufferedProvider.WaitForInitialPrebuffer(200);

                    output = new WasapiOut(device, mode == OutputMode.Exclusive
                        ? AudioClientShareMode.Exclusive
                        : AudioClientShareMode.Shared, true, latencyMilliseconds);
                    output.PlaybackStopped += OnPlaybackStopped;
                    output.Init(waveProvider);
                    output.Play();
                    _output = output;
                    _bufferedProvider = bufferedProvider;
                    _volumeProvider = volumeProvider;
                    _activeLatencyMilliseconds = latencyMilliseconds;
                    _lastKnownPosition = position;
                    _userStopRequested = false;
                    _activeDeviceId = device.ID;

                    var isFallback = mode == OutputMode.Shared && _mode == OutputMode.Exclusive;
                    var modeLabel = mode == OutputMode.Exclusive
                        ? "WASAPI 独占"
                        : isFallback ? "共享（独占回退）" : "共享";
                    _outputDescription = $"{device.FriendlyName} · {modeLabel} · {description}";
                    _outputFallbackNotice = isFallback
                        ? $"独占模式在“{device.FriendlyName}”上不可用，已临时回退到共享模式"
                        : null;

                    // WasapiOut 在 Init 之后暴露它真正向 WASAPI 注册的流格式：独占模式可能被
                    // 替换成设备最接近的格式（并由 NAudio 内部 DMO 重采样），共享模式则是
                    // 我们提交的格式（引擎再自动转换为设备混音格式）。
                    var clientFormat = output.OutputWaveFormat;
                    var clientIsFloat = IsFloatFormat(clientFormat);
                    var clientBits = clientIsFloat ? 32 : ExtensibleWaveFormatFactory.GetValidBits(clientFormat);
                    var clientContainerBits = clientIsFloat ? 32 : clientFormat.BitsPerSample;
                    var extend = mode == OutputMode.Shared;
                    var mixDescription = extend
                        ? DescribeClientFormat(device.AudioClient.MixFormat)
                        : null;
                    _outputFormat = new AudioOutputFormatInfo(
                        device.FriendlyName,
                        mode,
                        clientFormat.SampleRate,
                        clientFormat.Channels,
                        clientBits,
                        clientIsFloat,
                        extend,
                        mixDescription,
                        clientContainerBits > clientBits ? clientContainerBits : null);

                    // 端到端管线（「音频信息」窗口）：解码格式 → 采样链转换 → 输出流，
                    // 共享模式再补 Windows 引擎混音格式与设备端点默认格式。
                    var sourceFormat = reader.WaveFormat;
                    var endpointFormat = TryReadEndpointFormat(device);
                    var pipeline = new AudioPipelineInfo(
                        reader.DecoderName,
                        DescribeClientFormat(sourceFormat),
                        BuildConversions(sourceFormat, clientFormat),
                        latencyMilliseconds,
                        _outputFormat,
                        mixDescription,
                        endpointFormat,
                        extend ? "AUTO_CONVERT_PCM · SRC_DEFAULT_QUALITY" : null);
                    _pipeline = pipeline;
                    var sourceExt = ResolveSourceExtension(CurrentTrackPath);
                    _logger.Debug(
                        $"Audio pipeline: decoder={pipeline.DecoderName}, sourceExt={sourceExt}, decoded={pipeline.DecodedFormat}, " +
                        $"latency={latencyMilliseconds}ms, client={DescribeClientFormat(clientFormat)}, " +
                        $"mix={mixDescription ?? "—"}, endpoint={endpointFormat ?? "—"}, " +
                        $"conversions={pipeline.Conversions.Count}");
                    _logger.Info(
                        $"Playback started on {_outputDescription} for {CurrentTrackPath} " +
                        $"(latency={latencyMilliseconds}ms, client={DescribeClientFormat(clientFormat)}" +
                        (mixDescription is null ? ")" : $", deviceMix={mixDescription})"));
                    return true;
                }
                catch (Exception ex)
                {
                    lastError = ex;
                    if (output is not null)
                    {
                        output.PlaybackStopped -= OnPlaybackStopped;
                        try
                        {
                            output.Dispose();
                        }
                        catch
                        {
                            // Ignore cleanup errors.
                        }
                    }

                    var decodeStopped = true;
                    if (bufferedProvider is not null)
                    {
                        try
                        {
                            decodeStopped = bufferedProvider.DisposeAndWait(DecodeStopTimeout);
                        }
                        catch
                        {
                            decodeStopped = bufferedProvider.IsDecodeThreadStopped;
                        }
                    }

                    _bufferedProvider = null;
                    _volumeProvider = null;
                    _logger.Debug(
                        $"Output format {description} @ {latencyMilliseconds}ms rejected: {ex.Message}");
                    if (!decodeStopped)
                    {
                        DisposeReader(decodeThreadExited: false, bufferedProvider);
                        return false;
                    }
                }
            }
        }

        return false;
    }

    private IEnumerable<(WaveFormat Format, string Description)> BuildTargetFormats(
        MMDevice device,
        WaveFormat sourceFormat,
        OutputMode mode)
    {
        var channels = Math.Clamp(sourceFormat.Channels, 1, 2);
        if (mode == OutputMode.Shared)
        {
            var mix = device.AudioClient.MixFormat;
            _deviceMixFormat = mix;
            yield return (mix, $"混音格式 {mix.SampleRate / 1000.0:0.#}kHz/{mix.Channels}ch");
            yield break;
        }

        // Exclusive mode: bypass the Windows mixing engine and negotiate the stream format
        // directly with the device. Order the candidates so that as little conversion as
        // possible is needed: the source rate first, then rates that are simple multiples of
        // it, and only then other common device rates. Within a rate, quality goes float32 →
        // 24-in-32 → 24-bit packed → 16-bit. Plenty of DACs only accept 16-bit or 24-in-32 in
        // exclusive mode; without the 24-in-32 (WAVEFORMATEXTENSIBLE with wValidBitsPerSample=24)
        // candidate they silently degrade to 16-bit, which is an audible loss of resolution.
        var channelsToTry = new List<int> { Math.Clamp(sourceFormat.Channels, 1, 2) };
        if (!channelsToTry.Contains(2))
        {
            // Stereo devices are often pickier about mono formats, so mono sources also try 2ch.
            channelsToTry.Add(2);
        }

        foreach (var channelCount in channelsToTry)
        {
            foreach (var rate in BuildExclusiveRates(sourceFormat.SampleRate))
            {
                var rateText = $"{rate / 1000.0:0.#}kHz";
                yield return (WaveFormat.CreateIeeeFloatWaveFormat(rate, channelCount), $"{rateText} float");
                yield return (new WaveFormatExtensible(rate, 32, channelCount), $"{rateText} float");
                yield return (ExtensibleWaveFormatFactory.CreatePcm(rate, channelCount, 32, 32), $"{rateText} 32bit");
                yield return (ExtensibleWaveFormatFactory.CreatePcm(rate, channelCount, 32, 24), $"{rateText} 24bit-in-32");
                yield return (new WaveFormat(rate, 24, channelCount), $"{rateText} 24bit");
                yield return (new WaveFormatExtensible(rate, 24, channelCount), $"{rateText} 24bit");
                yield return (new WaveFormat(rate, 16, channelCount), $"{rateText} 16bit");
                yield return (new WaveFormatExtensible(rate, 16, channelCount), $"{rateText} 16bit");
            }
        }
    }

    /// <summary>
    /// Exclusive-mode candidate sample rates, best first: the source rate, then half/double it,
    /// then common device rates. Keeps only the usual 32–384 kHz range and de-duplicates.
    /// </summary>
    private static IReadOnlyList<int> BuildExclusiveRates(int sourceRate)
    {
        var rates = new List<int>();
        void Add(int rate)
        {
            if (rate is >= 32000 and <= 384000 && !rates.Contains(rate))
            {
                rates.Add(rate);
            }
        }

        Add(sourceRate);
        Add(sourceRate / 2);
        Add(sourceRate * 2);
        foreach (var rate in new[] { 48000, 96000, 192000, 44100, 88200, 176400, 352800, 32000 })
        {
            Add(rate);
        }

        return rates;
    }

    private static void FadeOutAndWait(WasapiOut output, SmoothVolumeSampleProvider? provider, int latencyMilliseconds)
    {
        if (provider is null || output.PlaybackState != PlaybackState.Playing)
        {
            return;
        }

        provider.BeginFadeOut();
        provider.WaitForFadeOut(Math.Max(40, latencyMilliseconds + 25));
    }

    /// <summary>
    /// Wraps the volume provider in the matching WASAPI wave provider. A 32-bit integer container
    /// (24-in-32) has to be produced from float samples explicitly so the valid high bits line up.
    /// </summary>
    private static IWaveProvider CreateWaveProvider(ISampleProvider volumeProvider, WaveFormat format)
    {
        if (IsFloatFormat(format))
        {
            return new SampleToWaveProvider(volumeProvider);
        }

        var validBits = ExtensibleWaveFormatFactory.GetValidBits(format);
        if (format.BitsPerSample == 32)
        {
            return new FloatToPcm32WaveProvider(volumeProvider, format, validBits);
        }

        return validBits == 24
            ? new SampleToWaveProvider24(volumeProvider)
            : new SampleToWaveProvider16(volumeProvider);
    }

    /// <summary>KSDATAFORMAT_SUBTYPE_IEEE_FLOAT；WaveFormatExtensible 的 SubFormat 用它标识 32-bit float。</summary>
    private static readonly Guid IeeeFloatSubFormat = new("00000003-0000-0010-8000-00aa00389b71");

    /// <summary>
    /// 判断格式是否是 32-bit float。WASAPI 的混音格式常以 WaveFormatExtensible 返回，
    /// 这时 Encoding 可能是 Extensible 而不是 IeeeFloat，需要看 SubFormat GUID。
    /// </summary>
    private static bool IsFloatFormat(WaveFormat format) =>
        format.Encoding == WaveFormatEncoding.IeeeFloat ||
        (format is WaveFormatExtensible extensible && extensible.SubFormat == IeeeFloatSubFormat);

    /// <summary>把 WASAPI 流格式渲染成「48 kHz · 32-bit float · 立体声」这样的短描述。</summary>
    private static string DescribeClientFormat(WaveFormat format)
    {
        var isFloat = IsFloatFormat(format);
        var bits = isFloat ? 32 : ExtensibleWaveFormatFactory.GetValidBits(format);
        var containerBits = isFloat ? bits : format.BitsPerSample;
        var bitsText = isFloat
            ? "32-bit float"
            : containerBits > bits
                ? $"{bits}-bit（{containerBits}-bit 容器）"
                : $"{bits}-bit";
        var channels = format.Channels switch
        {
            1 => "单声道",
            2 => "立体声",
            _ => $"{format.Channels}ch"
        };
        return $"{format.SampleRate / 1000.0:0.#} kHz · {bitsText} · {channels}";
    }

    /// <summary>解码 PCM → WASAPI 客户端流之间实际发生的转换，供「音频信息」窗口展示。</summary>
    private static IReadOnlyList<AudioPipelineDetail> BuildConversions(WaveFormat source, WaveFormat target)
    {
        var conversions = new List<AudioPipelineDetail>();
        if (source.SampleRate != target.SampleRate)
        {
            conversions.Add(new AudioPipelineDetail(
                "重采样",
                $"{DescribeRate(source.SampleRate)} → {DescribeRate(target.SampleRate)}（WDL）"));
        }

        if (source.Channels != target.Channels)
        {
            conversions.Add(new AudioPipelineDetail(
                "声道转换",
                $"{source.Channels} → {target.Channels} 声道"));
        }

        var sourceIsFloat = IsFloatFormat(source);
        var targetIsFloat = IsFloatFormat(target);
        var sourceBits = sourceIsFloat ? 32 : ExtensibleWaveFormatFactory.GetValidBits(source);
        var targetBits = targetIsFloat ? 32 : ExtensibleWaveFormatFactory.GetValidBits(target);
        if (sourceIsFloat != targetIsFloat || (!sourceIsFloat && sourceBits != targetBits))
        {
            var targetContainerBits = targetIsFloat ? targetBits : target.BitsPerSample;
            var targetText = $"{targetBits}-bit{(targetIsFloat ? " float" : string.Empty)}";
            if (!targetIsFloat && targetContainerBits > targetBits)
            {
                targetText += $"（{targetContainerBits}-bit 容器）";
            }

            conversions.Add(new AudioPipelineDetail(
                "位深转换",
                $"{sourceBits}-bit{(sourceIsFloat ? " float" : string.Empty)} → {targetText}"));
        }

        return conversions;
    }

    /// <summary>
    /// 读取 Windows 声音设置里的设备默认格式（PKEY_AudioEngine_DeviceFormat）。
    /// 共享模式下音频引擎最终会把混音格式转换成它，再送给硬件；读不到时返回 null（不影响播放）。
    /// </summary>
    private string? TryReadEndpointFormat(MMDevice device)
    {
        try
        {
            var property = device.Properties[PropertyKeys.PKEY_AudioEngine_DeviceFormat];
            if (property?.Value is not byte[] blob || blob.Length < 18)
            {
                return null;
            }

            var pointer = Marshal.AllocHGlobal(blob.Length);
            try
            {
                Marshal.Copy(blob, 0, pointer, blob.Length);
                return DescribeClientFormat(WaveFormat.MarshalFromPtr(pointer));
            }
            finally
            {
                Marshal.FreeHGlobal(pointer);
            }
        }
        catch (Exception ex)
        {
            _logger.Debug($"Reading endpoint device format failed: {ex.Message}");
            return null;
        }
    }

    private static string DescribeRate(int sampleRate) => $"{sampleRate / 1000.0:0.#} kHz";

    private static ISampleProvider Convert(ISampleProvider input, int sampleRate, int channels)
    {
        var result = input;
        if (result.WaveFormat.SampleRate != sampleRate)
        {
            result = new WdlResamplingSampleProvider(result, sampleRate);
        }

        if (result.WaveFormat.Channels != channels)
        {
            result = new ChannelConversionSampleProvider(result, channels);
        }

        return result;
    }

    private MMDevice GetOrCreateDevice()
    {
        if (_device is not null)
        {
            return _device;
        }

        var enumerator = new MMDeviceEnumerator();
        try
        {
            if (!string.IsNullOrWhiteSpace(_deviceId))
            {
                try
                {
                    _device = enumerator.GetDevice(_deviceId);
                }
                catch (Exception ex)
                {
                    _logger.Warn($"Configured output device not found ({_deviceId}): {ex.Message}. Falling back to default.");
                    _device = null;
                }
            }

            _device ??= enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            return _device;
        }
        finally
        {
            enumerator.Dispose();
        }
    }

    private void OnPlaybackStopped(object? sender, StoppedEventArgs e)
    {
        bool raiseEnded;
        string? error = null;
        lock (_gate)
        {
            // 重建输出时旧 WasapiOut 可能迟到回调；只处理当前输出的通知。
            if (!ReferenceEquals(sender, _output))
            {
                return;
            }

            if (_userStopRequested)
            {
                return;
            }

            if (e.Exception is not null)
            {
                // 输出设备被拔出 / 禁用时 WasapiOut 会以错误结束；标记为待恢复，
                // 等设备监视器回调触发重建后用新的默认设备从原位置继续播放。
                _pendingResumeAfterDeviceLoss = _reader is not null &&
                    !WasapiOutputDeviceEnumerator.IsDeviceActive(_activeDeviceId);
                _logger.Error("Playback stopped with an error", e.Exception);
                error = e.Exception.Message;
            }

            _state = AudioPlaybackState.Stopped;
            raiseEnded = e.Exception is null;
        }

        StateChanged?.Invoke(this, new AudioPlaybackStateChangedEventArgs
        {
            State = AudioPlaybackState.Stopped,
            TrackPath = CurrentTrackPath,
            Error = error
        });

        if (raiseEnded)
        {
            PlaybackEnded?.Invoke(this, EventArgs.Empty);
        }
    }

    private TimeSpan ReadCurrentPositionLocked()
    {
        if (_bufferedProvider is not null)
        {
            return _bufferedProvider.CurrentPosition;
        }

        if (_lastKnownPosition > TimeSpan.Zero)
        {
            return _lastKnownPosition;
        }

        return _reader?.CurrentTime ?? TimeSpan.Zero;
    }

    private (bool DecodeStopped, BufferedAudioSampleProvider? StuckProvider) TeardownOutput()
    {
        _sampleSink?.Reset();
        var output = _output;
        var bufferedProvider = _bufferedProvider;
        _output = null;
        _bufferedProvider = null;
        _volumeProvider = null;
        _activeDeviceId = null;
        _outputFormat = null;
        _pipeline = null;
        _outputFallbackNotice = null;
        _pendingResumeAfterDeviceLoss = false;
        if (output is not null)
        {
            output.PlaybackStopped -= OnPlaybackStopped;
            try
            {
                output.Stop();
            }
            catch
            {
                // Ignore stop errors during teardown.
            }

            try
            {
                output.Dispose();
            }
            catch
            {
                // Ignore dispose errors during teardown.
            }
        }

        // 必须等 WasapiOut.PlayThread 完全退出后，再释放后台解码缓冲器，
        // 确保缓冲与 MMCSS 注销时没有任何回调线程并发访问。
        var decodeStopped = true;
        if (bufferedProvider is not null)
        {
            try
            {
                decodeStopped = bufferedProvider.DisposeAndWait(DecodeStopTimeout);
            }
            catch
            {
                decodeStopped = bufferedProvider.IsDecodeThreadStopped;
            }
        }

        // NAudio's WasapiOut takes ownership of the MMDevice and releases it on Dispose;
        // a cached device would throw E_NOINTERFACE on the next AudioClient access.
        DisposeDevice();
        return (decodeStopped, decodeStopped ? null : bufferedProvider);
    }

    private void DisposeReader(bool decodeThreadExited = true, BufferedAudioSampleProvider? stuckProvider = null)
    {
        var reader = _reader;
        _reader = null;
        if (reader is null)
        {
            return;
        }

        if (!decodeThreadExited)
        {
            // 后台解码线程仍卡在原生 COM / Media Foundation 调用里：此时同步调用 reader.Dispose()
            // 会在 IMFSourceReader::Release 上永久死锁并长期占住 _gate，导致切歌和退出全面卡死。
            // 先立即剥离引用让播放器和 UI 恢复响应，并在后台等解码线程真正退出后再尝试补释放。
            _logger.Warn(
                $"Audio decode thread remained blocked while closing {CurrentTrackPath ?? "(unknown)"}; " +
                "detached hung reader off-lock to prevent playback/shutdown deadlock.");
            if (stuckProvider is not null)
            {
                var detachedReader = reader;
                var detachedProvider = stuckProvider;
                _ = Task.Run(() =>
                {
                    if (!detachedProvider.WaitForDecodeThreadExit(TimeSpan.FromSeconds(30)))
                    {
                        return;
                    }

                    try
                    {
                        detachedProvider.DisposeAndWait(TimeSpan.Zero);
                    }
                    catch
                    {
                        // Ignore deferred wait-handle cleanup errors.
                    }

                    try
                    {
                        detachedReader.Dispose();
                    }
                    catch
                    {
                        // Ignore deferred reader dispose errors.
                    }
                });
            }

            return;
        }

        try
        {
            reader.Dispose();
        }
        catch
        {
            // Ignore dispose errors.
        }
    }

    private string ResolveSourceExtension(string? storagePath)
    {
        if (string.IsNullOrWhiteSpace(storagePath))
        {
            return "—";
        }

        var physicalPath = storagePath;
        if (MediaPath.IsCuePath(storagePath) &&
            _cueSheets is not null &&
            _cueSheets.TryResolve(storagePath, out var resolved) &&
            resolved is not null)
        {
            physicalPath = resolved.AudioPath;
        }

        var ext = Path.GetExtension(physicalPath);
        return string.IsNullOrWhiteSpace(ext) ? "—" : ext.ToLowerInvariant();
    }

    private void DisposeDevice()
    {
        if (_device is not null)
        {
            try
            {
                _device.Dispose();
            }
            catch
            {
                // Ignore.
            }

            _device = null;
        }

        _deviceMixFormat = null;
    }

    private AudioPlaybackStateChangedEventArgs TransitionState(
        AudioPlaybackState state,
        string? path,
        string? error = null,
        string? notice = null)
    {
        _state = state;
        return new AudioPlaybackStateChangedEventArgs
        {
            State = state,
            TrackPath = path,
            Error = error,
            Notice = notice
        };
    }

    private void RaiseStateChanged(AudioPlaybackStateChangedEventArgs? args)
    {
        if (args is not null)
        {
            StateChanged?.Invoke(this, args);
        }
    }

    /// <summary>
    /// Converts any channel count to the requested count (mono upmix, stereo downmix,
    /// or first-channel extraction for multichannel sources).
    /// </summary>
    private sealed class ChannelConversionSampleProvider : ISampleProvider
    {
        private readonly ISampleProvider _source;
        private readonly int _sourceChannels;
        private readonly int _targetChannels;
        private float[] _buffer = [];

        public ChannelConversionSampleProvider(ISampleProvider source, int targetChannels)
        {
            _source = source;
            _sourceChannels = source.WaveFormat.Channels;
            _targetChannels = targetChannels;
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(source.WaveFormat.SampleRate, targetChannels);
        }

        public WaveFormat WaveFormat { get; }

        public int Read(float[] buffer, int offset, int count)
        {
            var framesRequested = count / _targetChannels;
            if (framesRequested == 0)
            {
                return 0;
            }

            var sourceSamples = framesRequested * _sourceChannels;
            if (_buffer.Length < sourceSamples)
            {
                _buffer = new float[sourceSamples];
            }

            var read = _source.Read(_buffer, 0, sourceSamples);
            var framesRead = read / _sourceChannels;
            var written = 0;
            for (var frame = 0; frame < framesRead; frame++)
            {
                var baseIndex = frame * _sourceChannels;
                if (_targetChannels == 1)
                {
                    if (_sourceChannels == 1)
                    {
                        buffer[offset + written++] = _buffer[baseIndex];
                    }
                    else
                    {
                        var sum = 0f;
                        for (var c = 0; c < _sourceChannels; c++)
                        {
                            sum += _buffer[baseIndex + c];
                        }

                        buffer[offset + written++] = sum / _sourceChannels;
                    }
                }
                else if (_targetChannels == 2)
                {
                    if (_sourceChannels == 1)
                    {
                        var value = _buffer[baseIndex];
                        buffer[offset + written++] = value;
                        buffer[offset + written++] = value;
                    }
                    else
                    {
                        buffer[offset + written++] = _buffer[baseIndex];
                        buffer[offset + written++] = _buffer[baseIndex + 1];
                    }
                }
                else
                {
                    for (var c = 0; c < _targetChannels; c++)
                    {
                        buffer[offset + written++] = c < _sourceChannels ? _buffer[baseIndex + c] : 0f;
                    }
                }
            }

            return written;
        }
    }
}
