using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using EchoGarage.Core.Abstractions;
using EchoGarage.Core.Models;

namespace EchoGarage.App.Views.Controls;

/// <summary>
/// 承载 WPF <see cref="HostVisual"/> / <see cref="VisualTarget"/> 的独立后台 STA 渲染线程：
/// 主 UI 线程切换大列表、重构分组或触发界面布局期间，频谱可视化在自己的 Dispatcher /
/// MediaContext 渲染循环上独立出帧（180 FPS 等），彻底避免界面切换拖慢频谱动画；同时仍属于
/// 原生 WPF 可视树，不会产生 HWND 宿主常见的遮挡/弹窗覆盖问题。
/// </summary>
internal static class VisualizerRenderHost
{
    private static readonly object SyncRoot = new();
    private static Thread? _thread;
    private static Dispatcher? _dispatcher;
    private static TaskCompletionSource<Dispatcher>? _readyTcs;
    private static bool _shuttingDown;

    public static Dispatcher? Dispatcher => Volatile.Read(ref _dispatcher);

    public static Dispatcher EnsureStarted()
    {
        var existing = Volatile.Read(ref _dispatcher);
        if (existing is not null && !existing.HasShutdownStarted && !existing.HasShutdownFinished)
        {
            return existing;
        }

        Task<Dispatcher> waitTask;
        lock (SyncRoot)
        {
            existing = _dispatcher;
            if (existing is not null && !existing.HasShutdownStarted && !existing.HasShutdownFinished)
            {
                return existing;
            }

            if (_readyTcs is { Task.IsCompleted: false } inFlight && _thread is { IsAlive: true })
            {
                waitTask = inFlight.Task;
            }
            else
            {
                _shuttingDown = false;
                var ready = new TaskCompletionSource<Dispatcher>(TaskCreationOptions.RunContinuationsAsynchronously);
                _readyTcs = ready;
                _thread = new Thread(() =>
                {
                    var dispatcher = Dispatcher.CurrentDispatcher;
                    dispatcher.UnhandledException += OnRenderDispatcherUnhandledException;
                    bool shouldRun;
                    lock (SyncRoot)
                    {
                        shouldRun = !_shuttingDown && ReferenceEquals(_readyTcs, ready);
                        if (shouldRun)
                        {
                            Volatile.Write(ref _dispatcher, dispatcher);
                        }
                    }

                    ready.TrySetResult(dispatcher);
                    if (!shouldRun)
                    {
                        dispatcher.UnhandledException -= OnRenderDispatcherUnhandledException;
                        dispatcher.InvokeShutdown();
                        return;
                    }

                    try
                    {
                        Dispatcher.Run();
                    }
                    finally
                    {
                        dispatcher.UnhandledException -= OnRenderDispatcherUnhandledException;
                    }
                })
                {
                    IsBackground = true,
                    Name = "EchoGarage.VisualizerRender"
                };
                _thread.SetApartmentState(ApartmentState.STA);
                _thread.Start();
                waitTask = ready.Task;
            }
        }

        return waitTask.GetAwaiter().GetResult();
    }

    public static void Shutdown()
    {
        Dispatcher? dispatcher;
        Thread? thread;
        lock (SyncRoot)
        {
            _shuttingDown = true;
            dispatcher = _dispatcher;
            thread = _thread;
            _dispatcher = null;
            _thread = null;
            _readyTcs = null;
        }

        if (dispatcher is not null && !dispatcher.HasShutdownStarted && !dispatcher.HasShutdownFinished)
        {
            try
            {
                dispatcher.InvokeShutdown();
            }
            catch
            {
                // Ignore dispatcher shutdown errors during app exit.
            }
        }

        if (thread is not null && thread.IsAlive && !ReferenceEquals(Thread.CurrentThread, thread))
        {
            thread.Join(TimeSpan.FromSeconds(1.5));
        }
    }

    public static bool IsShuttingDown => Volatile.Read(ref _shuttingDown);

    private static void OnRenderDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        // 独立可视化渲染线程上的非致命异常（如 GPU 设备重置 / 窗口句柄销毁瞬时竞态）
        // 不得击穿整个播放器进程；标记已处理并记录诊断信息。
        Debug.WriteLine($"Visualizer render thread unhandled exception: {e.Exception}");
        e.Handled = true;
    }
}

/// <summary>将跨线程 <see cref="VisualTarget"/> 注册为当前 STA 线程的渲染源。</summary>
internal sealed class VisualTargetPresentationSource : PresentationSource, IDisposable
{
    private readonly VisualTarget _visualTarget;
    private Visual? _rootVisual;
    private bool _isDisposed;

    public VisualTargetPresentationSource(HostVisual hostVisual)
    {
        _visualTarget = new VisualTarget(hostVisual);
        AddSource();
    }

    public override Visual? RootVisual
    {
        get => _rootVisual;
        set
        {
            var oldRoot = _rootVisual;
            _rootVisual = value;
            _visualTarget.RootVisual = value;
            RootChanged(oldRoot, value);
        }
    }

    public override bool IsDisposed => _isDisposed;

    protected override CompositionTarget GetCompositionTargetCore() => _visualTarget;

    public void Dispose()
    {
        if (_isDisposed)
        {
            return;
        }

        _isDisposed = true;
        RemoveSource();
        _visualTarget.RootVisual = null;
        _visualTarget.Dispose();
    }
}

/// <summary>单个 <see cref="SpectrumView"/> 在独立渲染线程上的绘制会话。</summary>
internal sealed class SpectrumRenderSession : IDisposable
{
    private const double FrameRateTolerance = 0.95;

    private readonly Dispatcher _dispatcher;
    private readonly HostVisual _hostVisual;
    private readonly object _statsGate = new();
    private readonly SpectrumRenderer _renderer = new();

    private VisualTargetPresentationSource? _presentationSource;
    private SpectrumDrawingVisual? _visual;
    private SpectrumRenderSnapshot _config;
    private ISpectrumSource? _subscribedSource;

    private bool _hooked;
    private bool _sleeping;
    private volatile bool _disposed;
    private TimeSpan _lastRenderingTime;
    private TimeSpan _firstRenderingTime;

    private SpectrumFrame? _latestFrame;
    private long _renderedFrames;
    private long _renderingTicks;
    private double _renderTotalMs;
    private double _renderMaxMs;

    private SpectrumRenderSession(Dispatcher dispatcher, HostVisual hostVisual)
    {
        _dispatcher = dispatcher;
        _hostVisual = hostVisual;
    }

    public static SpectrumRenderSession Attach(
        Dispatcher dispatcher,
        HostVisual hostVisual,
        SpectrumRenderSnapshot initialConfig)
    {
        var session = new SpectrumRenderSession(dispatcher, hostVisual);
        // 与 PostConfig / Dispose 共用 DispatcherPriority.Normal，保证严格 FIFO 顺序，
        // 避免早期配置快照抢在 InitializeOnRenderThread 之前执行而被丢弃。
        dispatcher.BeginInvoke(new Action(() => session.InitializeOnRenderThread(initialConfig)),
            DispatcherPriority.Normal);
        return session;
    }

    internal SpectrumRenderSnapshot CurrentConfig => _config;

    internal bool IsInitialized => _visual is not null;

    public void PostConfig(SpectrumRenderSnapshot config)
    {
        if (_disposed || _dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished)
        {
            return;
        }

        _dispatcher.BeginInvoke(new Action(() => ApplyConfigOnRenderThread(config)),
            DispatcherPriority.Normal);
    }

    public long RenderedFrames => Interlocked.Read(ref _renderedFrames);

    public long RenderingTicks => Interlocked.Read(ref _renderingTicks);

    public double MeasuredSeconds
    {
        get
        {
            lock (_statsGate)
            {
                return _firstRenderingTime == TimeSpan.Zero || _lastRenderingTime <= _firstRenderingTime
                    ? 0
                    : (_lastRenderingTime - _firstRenderingTime).TotalSeconds;
            }
        }
    }

    public double RenderingFramesPerSecond
    {
        get
        {
            var seconds = MeasuredSeconds;
            return seconds > 0 ? Interlocked.Read(ref _renderingTicks) / seconds : 0;
        }
    }

    public double RenderedFramesPerSecond
    {
        get
        {
            var seconds = MeasuredSeconds;
            return seconds > 0 ? Interlocked.Read(ref _renderedFrames) / seconds : 0;
        }
    }

    public double AverageRenderMilliseconds
    {
        get
        {
            lock (_statsGate)
            {
                var count = Interlocked.Read(ref _renderedFrames);
                return count == 0 ? 0 : _renderTotalMs / count;
            }
        }
    }

    public double MaxRenderMilliseconds
    {
        get
        {
            lock (_statsGate)
            {
                return _renderMaxMs;
            }
        }
    }

    public SpectrumFrame? CurrentFrame => Volatile.Read(ref _latestFrame);

    /// <summary>
    /// 复制当前帧快照供主 UI 线程同步截图使用，避免主线程读取时与后台渲染线程复用同一数组发生撕裂。
    /// </summary>
    public SpectrumFrame? CaptureSnapshotFrame()
    {
        lock (_statsGate)
        {
            if (_latestFrame is not { } frame)
            {
                return null;
            }

            return new SpectrumFrame(
                frame.Levels.ToArray(),
                frame.Peaks.ToArray(),
                frame.BandCount,
                frame.IsSilent);
        }
    }

    public void ResetStatistics()
    {
        Interlocked.Exchange(ref _renderedFrames, 0);
        Interlocked.Exchange(ref _renderingTicks, 0);
        lock (_statsGate)
        {
            _renderTotalMs = 0;
            _renderMaxMs = 0;
            _firstRenderingTime = TimeSpan.Zero;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_dispatcher.CheckAccess())
        {
            DisposeOnRenderThread();
        }
        else if (!_dispatcher.HasShutdownStarted && !_dispatcher.HasShutdownFinished)
        {
            _dispatcher.BeginInvoke(new Action(DisposeOnRenderThread), DispatcherPriority.Normal);
        }
    }

    private void InitializeOnRenderThread(SpectrumRenderSnapshot initialConfig)
    {
        if (_disposed || _dispatcher.HasShutdownStarted)
        {
            return;
        }

        _visual = new SpectrumDrawingVisual();
        _presentationSource = new VisualTargetPresentationSource(_hostVisual)
        {
            RootVisual = _visual
        };
        ApplyConfigOnRenderThread(initialConfig);
    }

    private void ApplyConfigOnRenderThread(SpectrumRenderSnapshot config)
    {
        if (_disposed || _visual is null)
        {
            return;
        }

        var previous = _config;
        _config = config;

        if (config.Width > 0 && config.Height > 0 &&
            (Math.Abs(previous.Width - config.Width) >= 0.01 || Math.Abs(previous.Height - config.Height) >= 0.01 || _visual.Clip is null))
        {
            var clip = new RectangleGeometry(new Rect(0, 0, config.Width, config.Height));
            clip.Freeze();
            _visual.Clip = clip;
        }

        var resetTiming = !ReferenceEquals(previous.Source, config.Source)
                          || !ReferenceEquals(previous.Options, config.Options)
                          || previous.FrameRateLimit != config.FrameRateLimit;
        var clearFrame = !ReferenceEquals(previous.Source, config.Source)
                         || !ReferenceEquals(previous.Options, config.Options)
                         || previous.Style != config.Style;

        if (resetTiming)
        {
            ResetFrameTimingLocked();
        }

        if (clearFrame)
        {
            Volatile.Write(ref _latestFrame, null);
        }

        SubscribeSource(config.IsActive ? config.Source : null);

        if (config.IsActive)
        {
            _sleeping = false;
            RenderVisual(Volatile.Read(ref _latestFrame), countStats: false);
        }
        else
        {
            _sleeping = false;
        }

        UpdateHookState();
    }

    private void OnRendering(object? sender, EventArgs e)
    {
        if (_disposed || !_config.IsActive || _config.Source is not { } source)
        {
            Unhook();
            return;
        }

        if (e is not RenderingEventArgs rendering)
        {
            return;
        }

        TimeSpan lastTime;
        lock (_statsGate)
        {
            lastTime = _lastRenderingTime;
            if (rendering.RenderingTime == lastTime)
            {
                return;
            }
        }

        Interlocked.Increment(ref _renderingTicks);
        lock (_statsGate)
        {
            if (_firstRenderingTime == TimeSpan.Zero)
            {
                _firstRenderingTime = rendering.RenderingTime;
            }
        }

        var frameRateLimit = _config.FrameRateLimit;
        if (frameRateLimit > 0 && lastTime != TimeSpan.Zero &&
            (rendering.RenderingTime - lastTime).TotalSeconds < FrameRateTolerance / frameRateLimit)
        {
            return;
        }

        var dt = lastTime == TimeSpan.Zero
            ? 1.0 / 60.0
            : (rendering.RenderingTime - lastTime).TotalSeconds;
        lock (_statsGate)
        {
            _lastRenderingTime = rendering.RenderingTime;
        }

        try
        {
            var frame = source.NextFrame(dt);
            lock (_statsGate)
            {
                Volatile.Write(ref _latestFrame, frame);
            }

            RenderVisual(frame, countStats: true);

            if (IsFrameCompletelySilent(frame))
            {
                _sleeping = true;
                Unhook();
                source.RequestWakeNotification();
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Spectrum render tick failed: {ex.Message}");
            Unhook();
        }
    }

    private void RenderVisual(SpectrumFrame? frame, bool countStats)
    {
        if (_visual is null || _config.Width <= 0 || _config.Height <= 0)
        {
            return;
        }

        var started = countStats ? Stopwatch.GetTimestamp() : 0;
        using (var dc = _visual.RenderOpen())
        {
            _renderer.Render(
                dc,
                _config.Width,
                _config.Height,
                _config.Dpi,
                _config.Options,
                _config.Style,
                frame);
        }

        if (countStats)
        {
            var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            Interlocked.Increment(ref _renderedFrames);
            lock (_statsGate)
            {
                _renderTotalMs += elapsed;
                if (elapsed > _renderMaxMs)
                {
                    _renderMaxMs = elapsed;
                }
            }
        }
    }

    private void ResetFrameTimingLocked()
    {
        lock (_statsGate)
        {
            _lastRenderingTime = TimeSpan.Zero;
            _firstRenderingTime = TimeSpan.Zero;
        }
    }

    private void UpdateHookState()
    {
        var shouldHook = !_disposed
                         && _config.IsActive
                         && _config.Width > 0
                         && _config.Height > 0
                         && !_sleeping;
        if (shouldHook)
        {
            Hook();
        }
        else
        {
            Unhook();
        }
    }

    private void Hook()
    {
        if (_hooked || _disposed)
        {
            return;
        }

        _hooked = true;
        ResetFrameTimingLocked();
        CompositionTarget.Rendering += OnRendering;
    }

    private void Unhook()
    {
        if (!_hooked)
        {
            return;
        }

        _hooked = false;
        CompositionTarget.Rendering -= OnRendering;
    }

    private void SubscribeSource(ISpectrumSource? source)
    {
        if (ReferenceEquals(_subscribedSource, source))
        {
            return;
        }

        UnsubscribeSource();
        if (source is not null)
        {
            source.ActivityDetected += OnSourceActivityDetected;
            _subscribedSource = source;
        }
    }

    private void UnsubscribeSource()
    {
        if (_subscribedSource is not null)
        {
            _subscribedSource.ActivityDetected -= OnSourceActivityDetected;
            _subscribedSource = null;
        }
    }

    private void OnSourceActivityDetected(object? sender, EventArgs e)
    {
        if (_disposed || _dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished)
        {
            return;
        }

        _dispatcher.BeginInvoke(new Action(WakeFromSleepOnRenderThread), DispatcherPriority.Render);
    }

    private void WakeFromSleepOnRenderThread()
    {
        if (_disposed || !_sleeping || !_config.IsActive)
        {
            return;
        }

        _sleeping = false;
        UpdateHookState();
    }

    private void DisposeOnRenderThread()
    {
        Unhook();
        UnsubscribeSource();
        _presentationSource?.Dispose();
        _presentationSource = null;
        _visual = null;
    }

    private static bool IsFrameCompletelySilent(SpectrumFrame? frame) =>
        frame is not null &&
        frame.IsSilent &&
        AreAllZero(frame.Levels) &&
        AreAllZero(frame.Peaks);

    private static bool AreAllZero(double[] values)
    {
        for (var i = 0; i < values.Length; i++)
        {
            var value = values[i];
            if (double.IsFinite(value) && value > 1e-4)
            {
                return false;
            }
        }

        return true;
    }

    private sealed class SpectrumDrawingVisual : DrawingVisual
    {
        public SpectrumDrawingVisual()
        {
            VisualEdgeMode = EdgeMode.Aliased;
        }
    }
}
