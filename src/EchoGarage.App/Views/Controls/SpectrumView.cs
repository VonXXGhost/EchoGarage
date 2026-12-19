using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using EchoGarage.Core.Abstractions;
using EchoGarage.Core.Models;
using EchoGarage.Core.Services;

namespace EchoGarage.App.Views.Controls;

/// <summary>
/// 右栏「播放可视化」的分段频谱图（ADR-023 §5–§9）。
///
/// 通过 WPF 原生 <see cref="HostVisual"/> + 独立 STA 线程 <see cref="VisualizerRenderHost"/>
/// 驱动绘制：即使主 UI 线程在切换大列表、分组重建或做界面布局，频谱的
/// <c>CompositionTarget.Rendering</c>、FFT 与弹道推进仍在独立渲染线程上按高刷新率连续运行；
/// 同时控件仍处于原生 WPF 可视树内，可被裁剪与弹窗正常覆盖，无 Win32 HWND 空域遮挡。
/// 窗口被遮挡 / 最小化 / 静音归零时自动挂起渲染循环，静止期零唤醒。
/// </summary>
public sealed class SpectrumView : FrameworkElement
{
    /// <summary>柱体颜色渐变的下端（面板底部）。</summary>
    public static readonly DependencyProperty BarBottomBrushProperty = DependencyProperty.Register(
        nameof(BarBottomBrush),
        typeof(Brush),
        typeof(SpectrumView),
        new FrameworkPropertyMetadata(null, OnVisualConfigChanged));

    /// <summary>柱体颜色渐变的上端（最高柱的顶端）。</summary>
    public static readonly DependencyProperty BarTopBrushProperty = DependencyProperty.Register(
        nameof(BarTopBrush),
        typeof(Brush),
        typeof(SpectrumView),
        new FrameworkPropertyMetadata(null, OnVisualConfigChanged));

    /// <summary>峰值保持线的颜色。</summary>
    public static readonly DependencyProperty PeakBrushProperty = DependencyProperty.Register(
        nameof(PeakBrush),
        typeof(Brush),
        typeof(SpectrumView),
        new FrameworkPropertyMetadata(null, OnVisualConfigChanged));

    /// <summary>dB 刻度线的颜色。</summary>
    public static readonly DependencyProperty GraticuleBrushProperty = DependencyProperty.Register(
        nameof(GraticuleBrush),
        typeof(Brush),
        typeof(SpectrumView),
        new FrameworkPropertyMetadata(null, OnVisualConfigChanged));

    /// <summary>刻度文字的颜色。</summary>
    public static readonly DependencyProperty LabelBrushProperty = DependencyProperty.Register(
        nameof(LabelBrush),
        typeof(Brush),
        typeof(SpectrumView),
        new FrameworkPropertyMetadata(null, OnVisualConfigChanged));

    /// <summary>采样数据源；为空时只画刻度。</summary>
    public static readonly DependencyProperty SourceProperty = DependencyProperty.Register(
        nameof(Source),
        typeof(ISpectrumSource),
        typeof(SpectrumView),
        new FrameworkPropertyMetadata(null, OnVisualConfigChanged));

    /// <summary>渲染参数快照（由视图模型在设置变更时整体替换）。</summary>
    public static readonly DependencyProperty OptionsProperty = DependencyProperty.Register(
        nameof(Options),
        typeof(SpectrumOptions),
        typeof(SpectrumView),
        new FrameworkPropertyMetadata(null, OnVisualConfigChanged));

    /// <summary>渲染帧率上限（FPS，0 = 不限制；ADR-023（A1 修订））。只节流分析 / 重绘频率，不改分析窗口与弹道。</summary>
    public static readonly DependencyProperty FrameRateLimitProperty = DependencyProperty.Register(
        nameof(FrameRateLimit),
        typeof(int),
        typeof(SpectrumView),
        new FrameworkPropertyMetadata(0, OnVisualConfigChanged));

    private HostVisual? _hostVisual;
    private SpectrumRenderSession? _session;
    private SpectrumRenderer? _inlineSnapshotRenderer;
    private Window? _hostWindow;
    private double _dpi = 1;
    private bool _inlineSnapshotActive;
    private bool _snapshotPending;

    public SpectrumView()
    {
        Focusable = false;
        IsHitTestVisible = false;
        ClipToBounds = true;
        SnapsToDevicePixels = true;
        UseLayoutRounding = true;
        RenderOptions.SetEdgeMode(this, EdgeMode.Aliased);
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        IsVisibleChanged += OnIsVisibleChanged;
    }

    public Brush? BarBottomBrush
    {
        get => (Brush?)GetValue(BarBottomBrushProperty);
        set => SetValue(BarBottomBrushProperty, value);
    }

    public Brush? BarTopBrush
    {
        get => (Brush?)GetValue(BarTopBrushProperty);
        set => SetValue(BarTopBrushProperty, value);
    }

    public Brush? PeakBrush
    {
        get => (Brush?)GetValue(PeakBrushProperty);
        set => SetValue(PeakBrushProperty, value);
    }

    public Brush? GraticuleBrush
    {
        get => (Brush?)GetValue(GraticuleBrushProperty);
        set => SetValue(GraticuleBrushProperty, value);
    }

    public Brush? LabelBrush
    {
        get => (Brush?)GetValue(LabelBrushProperty);
        set => SetValue(LabelBrushProperty, value);
    }

    public ISpectrumSource? Source
    {
        get => (ISpectrumSource?)GetValue(SourceProperty);
        set => SetValue(SourceProperty, value);
    }

    public SpectrumOptions? Options
    {
        get => (SpectrumOptions?)GetValue(OptionsProperty);
        set => SetValue(OptionsProperty, value);
    }

    /// <summary>渲染帧率上限（FPS，0 = 不限制）。见 ADR-023（A1 修订）。</summary>
    public int FrameRateLimit
    {
        get => (int)GetValue(FrameRateLimitProperty);
        set => SetValue(FrameRateLimitProperty, value);
    }

    /// <summary>已绘制的帧数（诊断用：配合经过时间算实际 FPS）。</summary>
    public long RenderedFrames => _session?.RenderedFrames ?? 0;

    /// <summary>收到的渲染帧数（诊断用，含尚未绘制的帧）。</summary>
    public long RenderingTicks => _session?.RenderingTicks ?? 0;

    /// <summary>统计窗口内的秒数（首帧到最近一帧之差，诊断用）。</summary>
    public double MeasuredSeconds => _session?.MeasuredSeconds ?? 0;

    /// <summary>渲染 tick 的帧率（诊断用）。</summary>
    public double RenderingFramesPerSecond => _session?.RenderingFramesPerSecond ?? 0;

    /// <summary>实际完成绘制的帧率（诊断用）。</summary>
    public double RenderedFramesPerSecond => _session?.RenderedFramesPerSecond ?? 0;

    /// <summary>每帧绘制的平均耗时（毫秒，诊断用）。</summary>
    public double AverageRenderMilliseconds => _session?.AverageRenderMilliseconds ?? 0;

    /// <summary>单帧绘制的最大耗时（毫秒，诊断用）。</summary>
    public double MaxRenderMilliseconds => _session?.MaxRenderMilliseconds ?? 0;

    /// <summary>当前帧（诊断用）。</summary>
    public SpectrumFrame? CurrentFrame => _session?.CurrentFrame;

    /// <summary>清零渲染统计，便于从某一时刻开始测量帧率与每帧耗时。</summary>
    public void ResetRenderStatistics() => _session?.ResetStatistics();

    protected override int VisualChildrenCount => _hostVisual is null ? 0 : 1;

    protected override Visual GetVisualChild(int index)
    {
        if (_hostVisual is not null && index == 0)
        {
            return _hostVisual;
        }

        throw new ArgumentOutOfRangeException(nameof(index));
    }

    /// <summary>
    /// 供 <c>Diagnostics</c> 截屏使用：<c>RenderTargetBitmap</c> 不会光栅化跨线程
    /// <see cref="HostVisual"/>，因此在截屏前临时在主线程同步绘制当前快照，结束后恢复为空层。
    /// </summary>
    internal void BeginInlineSnapshotRender()
    {
        _inlineSnapshotActive = true;
        InvalidateVisual();
        UpdateLayout();
    }

    internal void EndInlineSnapshotRender()
    {
        _inlineSnapshotActive = false;
        InvalidateVisual();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var height = double.IsInfinity(availableSize.Height) ? 120 : availableSize.Height;
        var width = double.IsInfinity(availableSize.Width) ? 0 : availableSize.Width;
        return new Size(width, height);
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        PushSnapshot();
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        _dpi = newDpi.DpiScaleX <= 0 ? 1 : newDpi.DpiScaleX;
        PushSnapshot();
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (!_inlineSnapshotActive)
        {
            return;
        }

        var renderer = _inlineSnapshotRenderer ??= new SpectrumRenderer();
        renderer.Render(
            dc,
            ActualWidth,
            ActualHeight,
            ReadCurrentDpi(),
            Options,
            SpectrumRenderStyle.FromBrushes(BarBottomBrush, BarTopBrush, PeakBrush, GraticuleBrush, LabelBrush),
            _session?.CaptureSnapshotFrame());
    }

    private static void OnVisualConfigChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is SpectrumView view)
        {
            view.PushSnapshot();
            if (view._inlineSnapshotActive)
            {
                view.InvalidateVisual();
            }
        }
    }

    private void PushSnapshot()
    {
        if (_session is null || _snapshotPending)
        {
            return;
        }

        // 主题切换等场景会同步连续触发 5 个画刷依赖属性变更；合并到同一帧一次推送，
        // 避免向渲染线程重复投递 5 次快照与静态层重建。首次 Attach 仍保持立即推送。
        _snapshotPending = true;
        Dispatcher.BeginInvoke(DispatcherPriority.DataBind, new Action(FlushSnapshot));
    }

    private void FlushSnapshot()
    {
        _snapshotPending = false;
        _session?.PostConfig(BuildSnapshot());
    }

    private SpectrumRenderSnapshot BuildSnapshot()
    {
        var isActive = IsLoaded
                       && IsVisible
                       && _hostWindow?.WindowState != WindowState.Minimized
                       && Source is not null;
        return new SpectrumRenderSnapshot(
            ActualWidth,
            ActualHeight,
            ReadCurrentDpi(),
            isActive,
            Source,
            Options,
            FrameRateLimit,
            SpectrumRenderStyle.FromBrushes(BarBottomBrush, BarTopBrush, PeakBrush, GraticuleBrush, LabelBrush));
    }

    private double ReadCurrentDpi()
    {
        if (IsLoaded)
        {
            var dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
            if (dpi > 0)
            {
                _dpi = dpi;
            }
        }

        return _dpi <= 0 ? 1 : _dpi;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _hostWindow = Window.GetWindow(this);
        if (_hostWindow is not null)
        {
            _hostWindow.StateChanged -= OnHostWindowStateChanged;
            _hostWindow.StateChanged += OnHostWindowStateChanged;
        }

        DetachSession();
        if (!VisualizerRenderHost.IsShuttingDown)
        {
            var hostVisual = new HostVisual();
            _hostVisual = hostVisual;
            AddVisualChild(hostVisual);

            var dispatcher = VisualizerRenderHost.EnsureStarted();
            _session = SpectrumRenderSession.Attach(dispatcher, hostVisual, BuildSnapshot());
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (_hostWindow is not null)
        {
            _hostWindow.StateChanged -= OnHostWindowStateChanged;
            _hostWindow = null;
        }

        DetachSession();
    }

    private void DetachSession()
    {
        var session = _session;
        _session = null;
        session?.Dispose();

        if (_hostVisual is not null)
        {
            RemoveVisualChild(_hostVisual);
            _hostVisual = null;
        }
    }

    private void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e) => PushSnapshot();

    private void OnHostWindowStateChanged(object? sender, EventArgs e) => PushSnapshot();
}
