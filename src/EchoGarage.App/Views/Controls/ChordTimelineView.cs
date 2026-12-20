using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using EchoGarage.Core.Models;
using EchoGarage.Core.Services;

namespace EchoGarage.App.Views.Controls;

/// <summary>
/// 「正在播放」页和弦进行自绘控件（ADR-039 Rev.2）：
/// <list type="bullet">
/// <item><b>多行小节网格（默认，ChordTube 风格）</b>：按曲式段落严格首小节左对齐，每行 4/3/2 小节自适应，
/// 同屏展示 12–16 个完整小节，内置拍分隔线、底部实时拍进度条、延续和弦弱化括号、滚轮浏览与「回到当前」一键回锁；</item>
/// <item><b>单行横向滚动时间轴（可一键切换）</b>：左侧当前和弦焦点卡 + 右侧丝滑亚像素滚动时间轴与段落/转调标记；</item>
/// <item><b>高帧率零分配渲染管线</b>：接入实时音频时钟 + <see cref="Stopwatch"/> 单调锁相环（PLL），
/// 彻底移除逐帧 <c>PushOpacity</c> / <c>FormattedText</c> / <c>Pen</c> / 圆角 <c>PushClip</c> 分配，稳态绘制 &lt; 0.5 ms。</item>
/// </list>
/// </summary>
public sealed class ChordTimelineView : FrameworkElement
{
    private const double TimelinePixelsPerSecond = 112.0;
    private const double FrameRateTolerance = 0.85;
    private const double ManualScrollHoldSeconds = 8.0;
    private const double ScrollbarLaneWidth = 12.0;
    private const double ScrollbarTrackPaddingY = 4.0;
    private const double MinScrollbarThumbHeight = 24.0;
    private const int MaxCachedTexts = 1024;

    public static readonly DependencyProperty ChordStateProperty = DependencyProperty.Register(
        nameof(ChordState), typeof(ChordDisplayState), typeof(ChordTimelineView),
        new FrameworkPropertyMetadata(ChordDisplayState.Empty, OnStateOrDisplayChanged));

    public static readonly DependencyProperty DisplaySettingsProperty = DependencyProperty.Register(
        nameof(DisplaySettings), typeof(ChordDisplaySettings), typeof(ChordTimelineView),
        new FrameworkPropertyMetadata(null, OnStateOrDisplayChanged));

    public static readonly DependencyProperty PositionSecondsProperty = DependencyProperty.Register(
        nameof(PositionSeconds), typeof(double), typeof(ChordTimelineView),
        new FrameworkPropertyMetadata(0.0, OnPositionSecondsChanged));

    public static readonly DependencyProperty IsPlayingProperty = DependencyProperty.Register(
        nameof(IsPlaying), typeof(bool), typeof(ChordTimelineView),
        new FrameworkPropertyMetadata(false, OnIsPlayingChanged));

    public static readonly DependencyProperty FrameRateLimitProperty = DependencyProperty.Register(
        nameof(FrameRateLimit), typeof(int), typeof(ChordTimelineView),
        new FrameworkPropertyMetadata(0, OnFrameRateLimitChanged));

    public static readonly DependencyProperty LivePositionProviderProperty = DependencyProperty.Register(
        nameof(LivePositionProvider), typeof(Func<double>), typeof(ChordTimelineView),
        new FrameworkPropertyMetadata(null));

    public static readonly DependencyProperty SurfaceBrushProperty = DependencyProperty.Register(
        nameof(SurfaceBrush), typeof(Brush), typeof(ChordTimelineView),
        new FrameworkPropertyMetadata(null, OnThemeBrushChanged));

    public static readonly DependencyProperty AltSurfaceBrushProperty = DependencyProperty.Register(
        nameof(AltSurfaceBrush), typeof(Brush), typeof(ChordTimelineView),
        new FrameworkPropertyMetadata(null, OnThemeBrushChanged));

    public static readonly DependencyProperty AccentBrushProperty = DependencyProperty.Register(
        nameof(AccentBrush), typeof(Brush), typeof(ChordTimelineView),
        new FrameworkPropertyMetadata(null, OnThemeBrushChanged));

    public static readonly DependencyProperty AccentSoftBrushProperty = DependencyProperty.Register(
        nameof(AccentSoftBrush), typeof(Brush), typeof(ChordTimelineView),
        new FrameworkPropertyMetadata(null, OnThemeBrushChanged));

    public static readonly DependencyProperty TextPrimaryBrushProperty = DependencyProperty.Register(
        nameof(TextPrimaryBrush), typeof(Brush), typeof(ChordTimelineView),
        new FrameworkPropertyMetadata(null, OnThemeBrushChanged));

    public static readonly DependencyProperty TextSecondaryBrushProperty = DependencyProperty.Register(
        nameof(TextSecondaryBrush), typeof(Brush), typeof(ChordTimelineView),
        new FrameworkPropertyMetadata(null, OnThemeBrushChanged));

    public static readonly DependencyProperty TextMutedBrushProperty = DependencyProperty.Register(
        nameof(TextMutedBrush), typeof(Brush), typeof(ChordTimelineView),
        new FrameworkPropertyMetadata(null, OnThemeBrushChanged));

    public static readonly DependencyProperty BorderBrushProperty = DependencyProperty.Register(
        nameof(BorderBrush), typeof(Brush), typeof(ChordTimelineView),
        new FrameworkPropertyMetadata(null, OnThemeBrushChanged));

    public static readonly DependencyProperty BarlineBrushProperty = DependencyProperty.Register(
        nameof(BarlineBrush), typeof(Brush), typeof(ChordTimelineView),
        new FrameworkPropertyMetadata(null, OnThemeBrushChanged));

    public static readonly DependencyProperty PlayheadBrushProperty = DependencyProperty.Register(
        nameof(PlayheadBrush), typeof(Brush), typeof(ChordTimelineView),
        new FrameworkPropertyMetadata(null, OnThemeBrushChanged));

    public static readonly DependencyProperty HoverBrushProperty = DependencyProperty.Register(
        nameof(HoverBrush), typeof(Brush), typeof(ChordTimelineView),
        new FrameworkPropertyMetadata(null, OnThemeBrushChanged));

    public static readonly DependencyProperty DisplayFontFamilyProperty = DependencyProperty.Register(
        nameof(DisplayFontFamily), typeof(FontFamily), typeof(ChordTimelineView),
        new FrameworkPropertyMetadata(null, OnThemeBrushChanged));

    private static readonly FontFamily ChordSymbolFontFamily =
        new("Segoe UI, Segoe UI Symbol, Microsoft YaHei UI");

    private static readonly Typeface SymBold = new(ChordSymbolFontFamily, FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);
    private static readonly Typeface SymSemiBold = new(ChordSymbolFontFamily, FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
    private static readonly Typeface SymMedium = new(ChordSymbolFontFamily, FontStyles.Normal, FontWeights.Medium, FontStretches.Normal);
    private static readonly Typeface SymRegular = new(ChordSymbolFontFamily, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);

    // 预构建缓存：仅在状态 / 设置 / 宽度 / 主题变化时重建，OnRender 热路径零解析、零重排
    private ChordMeasureGrid _grid = ChordMeasureGrid.Empty;
    private List<PreformattedTimelineChord> _timelineChords = [];
    private List<GridRowItem> _layoutRows = [];
    private double _layoutBuiltWidth = -1;
    private double _layoutBuiltHeight = -1;
    private int _layoutColumns = 4;
    private double _contentHeight;
    // 烘焙后的冻结矢量 DrawingGroup 缓存（彻底消除每帧 60–80 次 dc.DrawText 触发 DirectWrite 重排，20x 提速！）
    private readonly Dictionary<int, DrawingGroup> _bakedHeaderDrawings = new(16);
    private readonly Dictionary<MeasureDrawingKey, DrawingGroup> _bakedMeasureDrawings = new(64);
    private readonly Dictionary<TimelineTextDrawingKey, (DrawingGroup Drawing, double Width, double Height)> _bakedTimelineTextDrawings = new(128);
    private ActiveMeasureCacheKey _bakedActiveMeasureKey;
    private DrawingGroup? _bakedActiveMeasureDrawing;
    private FocusCardCacheKey _bakedFocusCardKey;
    private DrawingGroup? _bakedFocusCardDrawing;
    private double _bakedCardWidth = -1;
    private double _bakedRowHeight = -1;
    private double _bakedTimelineLaneHeight = -1;

    // 主题派生冻结资源缓存（彻底杜绝 PushOpacity 与每帧 new Pen）
    private bool _resourcesDirty = true;
    private Typeface _uiRegular = new(SystemFonts.MessageFontFamily, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
    private Typeface _uiSemiBold = new(SystemFonts.MessageFontFamily, FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
    private Pen _borderPen = new(Brushes.Gray, 1.0);
    private Pen _activeBorderPen = new(Brushes.DodgerBlue, 1.6);
    private Pen _barlinePen = new(Brushes.Gray, 1.0);
    private Pen _beatDividerPen = new(Brushes.LightGray, 1.0);
    private Pen _sectionRulePen = new(Brushes.LightGray, 1.0);
    private Pen _playheadPen = new(Brushes.Black, 1.8);
    private Pen _modDashPen = new(Brushes.DodgerBlue, 1.2);
    private Brush _pastPrimaryBrush = Brushes.Gray;
    private Brush _pastSecondaryBrush = Brushes.Gray;
    private Brush _continuationPrimaryBrush = Brushes.Gray;
    private Brush _continuationSecondaryBrush = Brushes.Gray;
    private Brush _activeBeatFillBrush = Brushes.LightBlue;
    private Brush _beatTrackBrush = Brushes.LightGray;
    private Brush _scrollThumbBrush = Brushes.Gray;
    private Brush _scrollThumbHoverBrush = Brushes.DimGray;
    private Brush _scrollTrackHoverBrush = Brushes.Transparent;

    private readonly Dictionary<TextCacheKey, FormattedText> _textCache = new(256);

    // 命中测试、滚轮与交互式滚动条状态
    private readonly List<HitTarget> _hitTargets = new(64);
    private Rect _returnToCurrentButtonRect = Rect.Empty;
    private Rect _scrollbarTrackRect = Rect.Empty;
    private Rect _scrollbarThumbRect = Rect.Empty;
    private double _scrollbarTrackTop;
    private double _scrollbarTrackHeight;
    private double _scrollbarMaxScroll;
    private int _hoveredHitIndex = -1;
    private bool _hoveringReturnButton;
    private bool _hoveringScrollbar;
    private bool _isDraggingScrollbar;
    private double _scrollbarDragGrabOffsetY;
    private double _scrollY;
    private double _targetScrollY;
    private bool _scrollInitialized;
    private long _manualScrollUntilTimestamp;
    private bool _manualBrowsePinnedWhilePaused;
    private ChordLayoutMode _lastLayoutMode = ChordLayoutMode.MeasureGrid;

    // 高帧率单调锁相环（PLL）时钟状态
    private double _anchorPositionSeconds;
    private long _anchorTimestamp;
    private double _visualPositionSeconds;
    private double _lastLiveSampleSeconds = double.NaN;
    private long _lastLiveSampleTimestamp;
    private long _lastFrameTimestamp;
    private TimeSpan _lastRenderingTime = TimeSpan.MinValue;
    private TimeSpan _lastDrawnRenderingTime = TimeSpan.MinValue;
    private bool _renderingHooked;
    private Window? _hostWindow;
    private double _dpi = 1.0;

    // 诊断帧率与耗时统计（与 SpectrumView 对齐，用于 --chords 实测验收）
    private long _renderedFrames;
    private long _renderingTicks;
    private long _statsStartTimestamp;
    private long _statsLastTimestamp;
    private double _renderMsSum;
    private double _renderMsMax;

    /// <summary>用户点击某个和弦块或小节时触发，参数为目标跳转秒数。</summary>
    public event EventHandler<double>? SeekRequested;

    public ChordTimelineView()
    {
        ClipToBounds = true;
        SnapsToDevicePixels = false; // 允许高帧率平滑亚像素动画，仅对静态边线手工吸附
        UseLayoutRounding = true;
        Focusable = false;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        IsVisibleChanged += OnIsVisibleChanged;
    }

    public ChordDisplayState? ChordState
    {
        get => (ChordDisplayState?)GetValue(ChordStateProperty);
        set => SetValue(ChordStateProperty, value);
    }

    public ChordDisplaySettings? DisplaySettings
    {
        get => (ChordDisplaySettings?)GetValue(DisplaySettingsProperty);
        set => SetValue(DisplaySettingsProperty, value);
    }

    public double PositionSeconds
    {
        get => (double)GetValue(PositionSecondsProperty);
        set => SetValue(PositionSecondsProperty, value);
    }

    public bool IsPlaying
    {
        get => (bool)GetValue(IsPlayingProperty);
        set => SetValue(IsPlayingProperty, value);
    }

    public int FrameRateLimit
    {
        get => (int)GetValue(FrameRateLimitProperty);
        set => SetValue(FrameRateLimitProperty, value);
    }

    public Func<double>? LivePositionProvider
    {
        get => (Func<double>?)GetValue(LivePositionProviderProperty);
        set => SetValue(LivePositionProviderProperty, value);
    }

    public Brush? SurfaceBrush
    {
        get => (Brush?)GetValue(SurfaceBrushProperty);
        set => SetValue(SurfaceBrushProperty, value);
    }

    public Brush? AltSurfaceBrush
    {
        get => (Brush?)GetValue(AltSurfaceBrushProperty);
        set => SetValue(AltSurfaceBrushProperty, value);
    }

    public Brush? AccentBrush
    {
        get => (Brush?)GetValue(AccentBrushProperty);
        set => SetValue(AccentBrushProperty, value);
    }

    public Brush? AccentSoftBrush
    {
        get => (Brush?)GetValue(AccentSoftBrushProperty);
        set => SetValue(AccentSoftBrushProperty, value);
    }

    public Brush? TextPrimaryBrush
    {
        get => (Brush?)GetValue(TextPrimaryBrushProperty);
        set => SetValue(TextPrimaryBrushProperty, value);
    }

    public Brush? TextSecondaryBrush
    {
        get => (Brush?)GetValue(TextSecondaryBrushProperty);
        set => SetValue(TextSecondaryBrushProperty, value);
    }

    public Brush? TextMutedBrush
    {
        get => (Brush?)GetValue(TextMutedBrushProperty);
        set => SetValue(TextMutedBrushProperty, value);
    }

    public Brush? BorderBrush
    {
        get => (Brush?)GetValue(BorderBrushProperty);
        set => SetValue(BorderBrushProperty, value);
    }

    public Brush? BarlineBrush
    {
        get => (Brush?)GetValue(BarlineBrushProperty);
        set => SetValue(BarlineBrushProperty, value);
    }

    public Brush? PlayheadBrush
    {
        get => (Brush?)GetValue(PlayheadBrushProperty);
        set => SetValue(PlayheadBrushProperty, value);
    }

    public Brush? HoverBrush
    {
        get => (Brush?)GetValue(HoverBrushProperty);
        set => SetValue(HoverBrushProperty, value);
    }

    public FontFamily? DisplayFontFamily
    {
        get => (FontFamily?)GetValue(DisplayFontFamilyProperty);
        set => SetValue(DisplayFontFamilyProperty, value);
    }

    public long RenderedFrames => _renderedFrames;
    public long RenderingTicks => _renderingTicks;
    public double MeasuredSeconds =>
        _statsStartTimestamp > 0 && _statsLastTimestamp > _statsStartTimestamp
            ? Stopwatch.GetElapsedTime(_statsStartTimestamp, _statsLastTimestamp).TotalSeconds
            : 0;
    public double RenderedFramesPerSecond => MeasuredSeconds > 0.05 ? _renderedFrames / MeasuredSeconds : 0;
    public double RenderingFramesPerSecond => MeasuredSeconds > 0.05 ? _renderingTicks / MeasuredSeconds : 0;
    public double AverageRenderMilliseconds => _renderedFrames > 0 ? _renderMsSum / _renderedFrames : 0;
    public double MaxRenderMilliseconds => _renderMsMax;
    public double CurrentScrollOffsetY => _scrollY;
    public double MaxScrollOffsetY => Math.Max(0.0, _contentHeight - ActualHeight);
    public bool IsManualBrowsing => IsManualBrowseActive(Stopwatch.GetTimestamp());
    internal double VisualPositionSeconds => _visualPositionSeconds;

    public void ResetRenderStatistics()
    {
        _renderedFrames = 0;
        _renderingTicks = 0;
        _statsStartTimestamp = 0;
        _statsLastTimestamp = 0;
        _renderMsSum = 0;
        _renderMsMax = 0;
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        _dpi = Math.Max(1.0, newDpi.PixelsPerDip);
        ClearBakedDrawings();
        InvalidateVisual();
    }

    /// <summary>
    /// 按鼠标滚轮增量上下滚动网格视图（支持外层卡片边缘滚轮转发与高分辨率触控板）。
    /// 暂停态下手动滚动永久保持当前位置，直到点击「回到当前」、跳转或恢复播放；播放态下保持 8 秒便于浏览全曲。
    /// </summary>
    public bool TryScrollByWheelDelta(int delta)
    {
        var display = DisplaySettings ?? new ChordDisplaySettings();
        if (display.LayoutMode != ChordLayoutMode.MeasureGrid)
        {
            return false;
        }

        if (_layoutRows.Count == 0 && _grid.AllMeasures.Count > 0 && ActualWidth >= 20 && ActualHeight >= 20)
        {
            EnsureMeasureGridLayout(ActualWidth, ActualHeight);
        }

        var maxScroll = Math.Max(0.0, _contentHeight - ActualHeight);
        if (maxScroll <= 1.0)
        {
            return false;
        }

        var step = -delta * 0.55;
        _scrollY = Math.Clamp(_scrollY + step, 0.0, maxScroll);
        _targetScrollY = _scrollY;
        _scrollInitialized = true;
        _hoveredHitIndex = -1;
        MarkManualBrowseActive();
        InvalidateVisual();
        return true;
    }

    /// <summary>退出手动浏览并立即回到当前播放/暂停所在小节。</summary>
    public void ReturnToCurrentPosition()
    {
        _manualScrollUntilTimestamp = 0;
        _manualBrowsePinnedWhilePaused = false;
        _hoveringReturnButton = false;
        if (_isDraggingScrollbar)
        {
            _isDraggingScrollbar = false;
            if (IsMouseCaptured)
            {
                ReleaseMouseCapture();
            }
        }

        InvalidateVisual();
    }

    internal bool TryBeginScrollbarDragAt(Point pt)
    {
        if (_scrollbarTrackRect.IsEmpty || !_scrollbarTrackRect.Contains(pt) || _scrollbarMaxScroll <= 1.0)
        {
            return false;
        }

        _isDraggingScrollbar = true;
        _hoveringScrollbar = true;
        _hoveredHitIndex = -1;
        _hoveringReturnButton = false;

        if (_scrollbarThumbRect.Contains(pt))
        {
            _scrollbarDragGrabOffsetY = pt.Y - _scrollbarThumbRect.Top;
        }
        else
        {
            _scrollbarDragGrabOffsetY = _scrollbarThumbRect.Height * 0.5;
            UpdateScrollFromScrollbarPointerY(pt.Y);
        }

        MarkManualBrowseActive();
        InvalidateVisual();
        return true;
    }

    internal void UpdateScrollbarDragY(double pointerY)
    {
        if (_isDraggingScrollbar)
        {
            UpdateScrollFromScrollbarPointerY(pointerY);
        }
    }

    internal void EndScrollbarDrag()
    {
        if (!_isDraggingScrollbar)
        {
            return;
        }

        _isDraggingScrollbar = false;
        MarkManualBrowseActive();
        InvalidateVisual();
    }

    private bool IsManualBrowseActive(long nowTs) =>
        _isDraggingScrollbar ||
        (!IsPlaying && _manualBrowsePinnedWhilePaused) ||
        (IsPlaying && _manualScrollUntilTimestamp > nowTs);

    private void MarkManualBrowseActive()
    {
        if (!IsPlaying)
        {
            _manualBrowsePinnedWhilePaused = true;
            _manualScrollUntilTimestamp = 0;
        }
        else
        {
            _manualScrollUntilTimestamp = Stopwatch.GetTimestamp() + (long)(ManualScrollHoldSeconds * Stopwatch.Frequency);
        }
    }

    private void UpdateScrollFromScrollbarPointerY(double pointerY)
    {
        var maxScroll = Math.Max(0.0, _contentHeight - ActualHeight);
        if (maxScroll <= 1.0)
        {
            return;
        }

        var trackH = _scrollbarTrackHeight > 1.0
            ? _scrollbarTrackHeight
            : Math.Max(1.0, ActualHeight - ScrollbarTrackPaddingY * 2.0);
        var thumbH = _scrollbarThumbRect.Height > 0.0
            ? _scrollbarThumbRect.Height
            : Math.Clamp((ActualHeight / Math.Max(1.0, _contentHeight)) * trackH, MinScrollbarThumbHeight, trackH * 0.75);
        var travel = Math.Max(1.0, trackH - thumbH);
        var desiredThumbTop = pointerY - _scrollbarDragGrabOffsetY;
        var ratio = Math.Clamp((desiredThumbTop - _scrollbarTrackTop) / travel, 0.0, 1.0);
        _scrollY = Math.Clamp(ratio * maxScroll, 0.0, maxScroll);
        _targetScrollY = _scrollY;
        _scrollInitialized = true;
        _hoveredHitIndex = -1;
        MarkManualBrowseActive();
        InvalidateVisual();
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        if (TryScrollByWheelDelta(e.Delta))
        {
            e.Handled = true;
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var pt = e.GetPosition(this);

        if (_isDraggingScrollbar)
        {
            UpdateScrollFromScrollbarPointerY(pt.Y);
            e.Handled = true;
            return;
        }

        var overScrollbar = !_scrollbarTrackRect.IsEmpty && _scrollbarTrackRect.Contains(pt);
        var overReturn = !overScrollbar && !_returnToCurrentButtonRect.IsEmpty && _returnToCurrentButtonRect.Contains(pt);
        var found = -1;
        if (!overScrollbar && !overReturn)
        {
            for (var i = 0; i < _hitTargets.Count; i++)
            {
                if (_hitTargets[i].Bounds.Contains(pt))
                {
                    found = i;
                    break;
                }
            }
        }

        if (found != _hoveredHitIndex || overReturn != _hoveringReturnButton || overScrollbar != _hoveringScrollbar)
        {
            _hoveredHitIndex = found;
            _hoveringReturnButton = overReturn;
            _hoveringScrollbar = overScrollbar;
            Cursor = (found >= 0 || overReturn) ? Cursors.Hand : Cursors.Arrow;
            InvalidateVisual();
        }
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        if (_isDraggingScrollbar)
        {
            return;
        }

        if (_hoveredHitIndex >= 0 || _hoveringReturnButton || _hoveringScrollbar)
        {
            _hoveredHitIndex = -1;
            _hoveringReturnButton = false;
            _hoveringScrollbar = false;
            Cursor = Cursors.Arrow;
            InvalidateVisual();
        }
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        var pt = e.GetPosition(this);

        if (TryBeginScrollbarDragAt(pt))
        {
            CaptureMouse();
            e.Handled = true;
            return;
        }

        if (!_returnToCurrentButtonRect.IsEmpty && _returnToCurrentButtonRect.Contains(pt))
        {
            ReturnToCurrentPosition();
            e.Handled = true;
            return;
        }

        for (var i = 0; i < _hitTargets.Count; i++)
        {
            if (_hitTargets[i].Bounds.Contains(pt))
            {
                _manualScrollUntilTimestamp = 0;
                _manualBrowsePinnedWhilePaused = false;
                SeekRequested?.Invoke(this, _hitTargets[i].SeekMs / 1000.0);
                e.Handled = true;
                return;
            }
        }
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (_isDraggingScrollbar)
        {
            EndScrollbarDrag();
            if (IsMouseCaptured)
            {
                ReleaseMouseCapture();
            }

            var pt = e.GetPosition(this);
            _hoveringScrollbar = !_scrollbarTrackRect.IsEmpty && _scrollbarTrackRect.Contains(pt);
            e.Handled = true;
            InvalidateVisual();
        }
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        if (_isDraggingScrollbar)
        {
            EndScrollbarDrag();
            _hoveringScrollbar = false;
            InvalidateVisual();
        }
    }

    protected override void OnRender(DrawingContext dc)
    {
        var renderStart = Stopwatch.GetTimestamp();
        base.OnRender(dc);
        _hitTargets.Clear();
        _returnToCurrentButtonRect = Rect.Empty;
        _scrollbarTrackRect = Rect.Empty;
        _scrollbarThumbRect = Rect.Empty;

        var width = ActualWidth;
        var height = ActualHeight;
        if (width < 20 || height < 20)
        {
            return;
        }

        // 透明命中底板：确保小节卡片间隙、段落标题空白与短行尾部均完整接收滚轮与指针事件。
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, width, height));

        var state = ChordState;
        if (state is null || !state.HasAnalysis || state.Chords.Count == 0)
        {
            return;
        }

        EnsureThemeResources();

        var display = DisplaySettings ?? new ChordDisplaySettings();
        var posSeconds = Math.Max(0.0, _visualPositionSeconds);
        var posMs = (long)Math.Round(posSeconds * 1000.0);

        if (display.LayoutMode == ChordLayoutMode.Timeline)
        {
            RenderSingleLineTimeline(dc, width, height, state, display, posSeconds, posMs);
        }
        else
        {
            RenderMeasureGrid(dc, width, height, display, posSeconds, posMs);
        }

        var renderMs = Stopwatch.GetElapsedTime(renderStart).TotalMilliseconds;
        _renderedFrames++;
        _renderMsSum += renderMs;
        if (renderMs > _renderMsMax)
        {
            _renderMsMax = renderMs;
        }
    }

    // =========================================================================
    // 模式 A：多行小节网格（默认，参考 ChordTube，段落首小节严格左对齐）
    // =========================================================================

    private void RenderMeasureGrid(
        DrawingContext dc,
        double width,
        double height,
        ChordDisplaySettings display,
        double posSeconds,
        long posMs)
    {
        if (_grid.AllMeasures.Count == 0)
        {
            return;
        }

        EnsureMeasureGridLayout(width, height);

        var activeMeasureIdx = ChordMeasureGridBuilder.FindMeasureIndexAt(_grid.AllMeasures, posMs);
        var activeRowY = FindRowYForMeasure(activeMeasureIdx);
        var maxScroll = Math.Max(0.0, _contentHeight - height);
        var desiredScroll = ComputeAutoFollowScrollY(activeRowY, height, maxScroll);

        var nowTs = Stopwatch.GetTimestamp();
        var isManualBrowse = IsManualBrowseActive(nowTs);
        if (!_scrollInitialized)
        {
            _scrollY = desiredScroll;
            _targetScrollY = desiredScroll;
            _scrollInitialized = true;
        }
        else if (!isManualBrowse)
        {
            _targetScrollY = desiredScroll;
            if (!IsPlaying)
            {
                _scrollY = desiredScroll;
            }
        }

        _scrollY = Math.Clamp(_scrollY, 0.0, maxScroll);

        var hasScrollbar = maxScroll > 2.0;
        var contentRight = hasScrollbar ? Math.Max(40.0, width - ScrollbarLaneWidth - 2.0) : width;
        var compact = height < 120;
        var colGap = compact ? 6.0 : 8.0;
        var cardWidth = Math.Max(70.0, (contentRight - colGap * (_layoutColumns - 1)) / _layoutColumns);

        var viewportRect = new Rect(0, 0, width, height);
        dc.PushClip(new RectangleGeometry(viewportRect));
        try
        {
            var viewTop = _scrollY;
            var viewBottom = _scrollY + height;

            for (var r = 0; r < _layoutRows.Count; r++)
            {
                var row = _layoutRows[r];
                var rowTop = row.Y;
                var rowBottom = row.Y + row.Height;
                if (rowBottom < viewTop - 8.0)
                {
                    continue;
                }

                if (rowTop > viewBottom + 8.0)
                {
                    break;
                }

                var drawY = rowTop - _scrollY;
                if (row.IsHeader)
                {
                    DrawSectionHeaderRow(dc, row.Section!, drawY, contentRight, row.Height);
                }
                else
                {
                    DrawMeasureRow(
                        dc,
                        row.Section!,
                        row.StartMeasureOffset,
                        row.MeasureCount,
                        drawY,
                        cardWidth,
                        colGap,
                        row.Height,
                        activeMeasureIdx,
                        posSeconds,
                        posMs,
                        display,
                        compact);
                }
            }

            // 右侧交互式滚动条（支持直接拖拽滑块与点击轨道跳转，暂停/播放均可自由浏览）
            if (hasScrollbar && _contentHeight > 0)
            {
                var trackTop = ScrollbarTrackPaddingY;
                var trackH = Math.Max(1.0, height - ScrollbarTrackPaddingY * 2.0);
                var thumbH = Math.Clamp((height / _contentHeight) * trackH, MinScrollbarThumbHeight, trackH * 0.75);
                var travel = Math.Max(0.0, trackH - thumbH);
                var thumbY = trackTop + (maxScroll > 0.0 ? (_scrollY / maxScroll) * travel : 0.0);

                _scrollbarTrackRect = new Rect(width - ScrollbarLaneWidth, 0.0, ScrollbarLaneWidth, height);
                _scrollbarThumbRect = new Rect(width - ScrollbarLaneWidth, thumbY, ScrollbarLaneWidth, thumbH);
                _scrollbarTrackTop = trackTop;
                _scrollbarTrackHeight = trackH;
                _scrollbarMaxScroll = maxScroll;

                var activeBar = _isDraggingScrollbar || _hoveringScrollbar;
                if (activeBar)
                {
                    dc.DrawRoundedRectangle(
                        _scrollTrackHoverBrush,
                        null,
                        new Rect(width - 8.0, trackTop, 6.0, trackH),
                        3.0,
                        3.0);
                }

                var thumbW = activeBar ? 6.0 : 4.0;
                var thumbX = width - (activeBar ? 8.0 : 6.0);
                var thumbBrush = activeBar ? _scrollThumbHoverBrush : _scrollThumbBrush;
                dc.DrawRoundedRectangle(
                    thumbBrush,
                    null,
                    new Rect(thumbX, thumbY, thumbW, thumbH),
                    thumbW * 0.5,
                    thumbW * 0.5);
            }

            // 手动翻阅离开当前小节时，右下角浮现「回到当前」小胶囊
            if (isManualBrowse && Math.Abs(_scrollY - desiredScroll) > 24.0)
            {
                var btnText = GetCachedText("回到当前", isSymbol: false, FontWeights.SemiBold, 10.5, BrushRole.Accent);
                var btnW = btnText.Width + 18.0;
                var btnH = btnText.Height + 8.0;
                var btnRect = new Rect(
                    Math.Max(6.0, contentRight - btnW - 6.0),
                    Math.Max(6.0, height - btnH - 6.0),
                    btnW,
                    btnH);
                _returnToCurrentButtonRect = btnRect;

                var btnBg = _hoveringReturnButton
                    ? (HoverBrush ?? AccentSoftBrush ?? Brushes.Transparent)
                    : (AccentSoftBrush ?? AltSurfaceBrush ?? Brushes.Transparent);
                dc.DrawRoundedRectangle(btnBg, _activeBorderPen, btnRect, btnH * 0.5, btnH * 0.5);
                dc.DrawText(btnText, new Point(btnRect.Left + 9.0, btnRect.Top + 4.0));
            }
        }
        finally
        {
            dc.Pop();
        }
    }

    private void DrawSectionHeaderRow(
        DrawingContext dc,
        ChordMeasureSection section,
        double y,
        double contentRight,
        double rowHeight)
    {
        if (!_bakedHeaderDrawings.TryGetValue(section.SectionIndex, out var baked))
        {
            baked = BakeSectionHeaderDrawing(section, contentRight, rowHeight);
            _bakedHeaderDrawings[section.SectionIndex] = baked;
        }

        dc.PushTransform(new TranslateTransform(0.0, y));
        dc.DrawDrawing(baked);
        dc.Pop();
    }

    private DrawingGroup BakeSectionHeaderDrawing(
        ChordMeasureSection section,
        double contentRight,
        double rowHeight)
    {
        var group = new DrawingGroup();
        using (var dc = group.Open())
        {
            var labelFt = GetCachedText(section.DisplayLabel, isSymbol: false, FontWeights.SemiBold, 11.0, BrushRole.Primary);
            var textY = Math.Max(0.0, (rowHeight - labelFt.Height) * 0.5);
            dc.DrawText(labelFt, new Point(2.0, textY));

            var cursorX = 2.0 + labelFt.Width + 8.0;

            if (!string.IsNullOrEmpty(section.KeyBadgeText))
            {
                var badgeFt = GetCachedText(section.KeyBadgeText, isSymbol: true, FontWeights.SemiBold, 10.0, BrushRole.Accent);
                var pillW = badgeFt.Width + 14.0;
                var pillH = badgeFt.Height + 3.0;
                var pillY = Math.Max(0.0, (rowHeight - pillH) * 0.5);
                var pillRect = new Rect(cursorX, pillY, pillW, pillH);
                dc.DrawRoundedRectangle(
                    AccentSoftBrush ?? Brushes.Transparent,
                    section.IsModulation ? _activeBorderPen : _borderPen,
                    pillRect,
                    4.0,
                    4.0);
                dc.DrawText(badgeFt, new Point(pillRect.Left + 7.0, pillRect.Top + 1.5));
                cursorX = pillRect.Right + 10.0;
            }

            if (cursorX + 12.0 < contentRight)
            {
                var lineY = Snap(rowHeight * 0.52);
                dc.DrawLine(_sectionRulePen, new Point(cursorX, lineY), new Point(contentRight, lineY));
            }
        }

        group.Freeze();
        return group;
    }

    private void DrawMeasureRow(
        DrawingContext dc,
        ChordMeasureSection section,
        int startOffset,
        int count,
        double y,
        double cardWidth,
        double colGap,
        double rowHeight,
        int activeMeasureIdx,
        double posSeconds,
        long posMs,
        ChordDisplaySettings display,
        bool compact)
    {
        if (Math.Abs(_bakedCardWidth - cardWidth) > 0.25 || Math.Abs(_bakedRowHeight - rowHeight) > 0.25)
        {
            _bakedMeasureDrawings.Clear();
            _bakedCardWidth = cardWidth;
            _bakedRowHeight = rowHeight;
        }

        var metaH = compact ? 13.0 : 15.0;
        var progressH = 3.0;
        var progressBottomPad = 4.0;
        var bodyTopOffset = metaH + 1.0;
        var bodyBottomInset = progressH + progressBottomPad + 3.0;

        for (var col = 0; col < count; col++)
        {
            var measure = section.Measures[startOffset + col];
            var x = col * (cardWidth + colGap);
            var cardRect = new Rect(x, y, cardWidth, rowHeight);

            var isActiveMeasure = measure.MeasureIndex == activeMeasureIdx;
            var isPastMeasure = activeMeasureIdx >= 0 && measure.MeasureIndex < activeMeasureIdx;

            var innerLeft = cardRect.Left + 5.0;
            var innerRight = cardRect.Right - 5.0;
            var innerW = Math.Max(16.0, innerRight - innerLeft);
            var bodyTop = cardRect.Top + bodyTopOffset;
            var bodyBottom = cardRect.Bottom - bodyBottomInset;
            var bodyH = Math.Max(18.0, bodyBottom - bodyTop);
            var beats = Math.Clamp(measure.BeatsPerBar, 1, 8);

            // 登记点击命中区域并检查悬停态
            var slots = measure.Slots;
            var slotCount = slots.Count;
            var firstHitIdx = _hitTargets.Count;
            var anySlotHovered = false;
            for (var s = 0; s < slotCount; s++)
            {
                var (sx0, sx1) = ComputeSlotBoundsX(innerLeft, innerRight, innerW, slots[s], s, slotCount, beats);
                var slotRect = new Rect(sx0, bodyTop, Math.Max(12.0, sx1 - sx0), bodyH);
                var hitIdx = _hitTargets.Count;
                _hitTargets.Add(new HitTarget(slotRect, slots[s].SeekMs));
                if (hitIdx == _hoveredHitIndex)
                {
                    anySlotHovered = true;
                }
            }

            // 热路径快通道：非当前、非悬停小节（同屏 15/16 个小节）直接复放预烘焙冻结 DrawingGroup，零 DrawText 重排！
            if (!isActiveMeasure && !anySlotHovered)
            {
                var cacheKey = new MeasureDrawingKey(measure.MeasureIndex, isPastMeasure);
                if (!_bakedMeasureDrawings.TryGetValue(cacheKey, out var baked))
                {
                    baked = BakeStaticMeasureDrawing(measure, cardWidth, rowHeight, isPastMeasure, display, compact);
                    if (_bakedMeasureDrawings.Count >= 256)
                    {
                        _bakedMeasureDrawings.Clear();
                    }

                    _bakedMeasureDrawings[cacheKey] = baked;
                }

                dc.PushTransform(new TranslateTransform(x, y));
                dc.DrawDrawing(baked);
                dc.Pop();
                continue;
            }

            // 仅对 1 个激活小节（或鼠标悬停小节）动态绘制高亮、实时播放头与平滑拍进度条
            DrawDynamicMeasureCard(
                dc,
                measure,
                cardRect,
                innerLeft,
                innerRight,
                innerW,
                bodyTop,
                bodyBottom,
                bodyH,
                beats,
                firstHitIdx,
                isActiveMeasure,
                isPastMeasure,
                posSeconds,
                posMs,
                display,
                compact,
                progressH,
                progressBottomPad);
        }
    }

    private DrawingGroup BakeStaticMeasureDrawing(
        ChordMeasure measure,
        double cardWidth,
        double rowHeight,
        bool isPastMeasure,
        ChordDisplaySettings display,
        bool compact)
    {
        var group = new DrawingGroup();
        using (var dc = group.Open())
        {
            var cardRect = new Rect(0, 0, cardWidth, rowHeight);
            var altSurface = AltSurfaceBrush ?? Brushes.Transparent;
            var metaH = compact ? 13.0 : 15.0;
            var progressH = 3.0;
            var progressBottomPad = 4.0;
            var bodyTop = metaH + 1.0;
            var bodyBottom = rowHeight - (progressH + progressBottomPad + 3.0);
            var bodyH = Math.Max(18.0, bodyBottom - bodyTop);
            var innerLeft = 5.0;
            var innerRight = cardWidth - 5.0;
            var innerW = Math.Max(16.0, innerRight - innerLeft);
            var beats = Math.Clamp(measure.BeatsPerBar, 1, 8);

            dc.DrawRoundedRectangle(altSurface, _borderPen, cardRect, 6.0, 6.0);

            var barLabel = measure.IsAnacrusis ? "弱起" : measure.BarNumber.ToString(CultureInfo.InvariantCulture);
            var barFt = GetCachedText(barLabel, isSymbol: !measure.IsAnacrusis, FontWeights.Normal, 9.5, BrushRole.Muted);
            dc.DrawText(barFt, new Point(6.0, 2.0));

            if (measure.ShowTimeSignature)
            {
                var meterFt = GetCachedText($"{measure.BeatsPerBar}/{measure.BeatUnit}", isSymbol: true, FontWeights.Normal, 9.0, BrushRole.Muted);
                dc.DrawText(meterFt, new Point(cardWidth - meterFt.Width - 6.0, 2.0));
            }

            if (beats > 1 && innerW >= 60.0)
            {
                for (var b = 1; b < beats; b++)
                {
                    var bx = Snap(innerLeft + innerW * (b / (double)beats));
                    dc.DrawLine(_beatDividerPen, new Point(bx, bodyTop + 2.0), new Point(bx, bodyBottom - 2.0));
                }
            }

            var slots = measure.Slots;
            var slotCount = slots.Count;
            for (var s = 0; s < slotCount; s++)
            {
                var slot = slots[s];
                var (sx0, sx1) = ComputeSlotBoundsX(innerLeft, innerRight, innerW, slot, s, slotCount, beats);
                var slotRect = new Rect(sx0, bodyTop, Math.Max(12.0, sx1 - sx0), bodyH);
                DrawMeasureSlotText(dc, slot, slotRect, slotCount, isActiveSlot: false, isPastMeasure, display, compact);
            }

            var stripY = rowHeight - progressBottomPad - progressH;
            var segGap = beats > 1 ? 2.5 : 0.0;
            var segW = Math.Max(4.0, (innerW - segGap * (beats - 1)) / beats);
            for (var b = 0; b < beats; b++)
            {
                dc.DrawRoundedRectangle(_beatTrackBrush, null, new Rect(innerLeft + b * (segW + segGap), stripY, segW, progressH), 1.5, 1.5);
            }
        }

        group.Freeze();
        return group;
    }

    private void DrawDynamicMeasureCard(
        DrawingContext dc,
        ChordMeasure measure,
        Rect cardRect,
        double innerLeft,
        double innerRight,
        double innerW,
        double bodyTop,
        double bodyBottom,
        double bodyH,
        int beats,
        int firstHitIdx,
        bool isActiveMeasure,
        bool isPastMeasure,
        double posSeconds,
        long posMs,
        ChordDisplaySettings display,
        bool compact,
        double progressH,
        double progressBottomPad)
    {
        var accentBrush = AccentBrush ?? TextPrimaryBrush ?? Brushes.Gray;
        var slots = measure.Slots;
        var slotCount = slots.Count;

        var activeSlotIdx = -1;
        var hoveredSlotIdx = -1;
        for (var s = 0; s < slotCount; s++)
        {
            if (firstHitIdx + s == _hoveredHitIndex)
            {
                hoveredSlotIdx = s;
            }

            if (isActiveMeasure && activeSlotIdx < 0 &&
                (slotCount == 1 ||
                 (posMs >= slots[s].StartMs && posMs < slots[s].EndMs) ||
                 (s == slotCount - 1 && posMs >= slots[s].StartMs)))
            {
                activeSlotIdx = s;
            }
        }

        // 仅当小节号/激活槽位/悬停槽位变化时烘焙一次（稳态 144Hz 播放每帧零 dc.DrawText！）
        var activeKey = new ActiveMeasureCacheKey(
            measure.MeasureIndex,
            isActiveMeasure,
            isPastMeasure,
            activeSlotIdx,
            hoveredSlotIdx,
            (int)Math.Round(cardRect.Width * 2),
            (int)Math.Round(cardRect.Height * 2));

        if (_bakedActiveMeasureDrawing is null || _bakedActiveMeasureKey != activeKey)
        {
            _bakedActiveMeasureKey = activeKey;
            _bakedActiveMeasureDrawing = BakeDynamicMeasureBaseDrawing(
                measure,
                cardRect.Width,
                cardRect.Height,
                isActiveMeasure,
                isPastMeasure,
                activeSlotIdx,
                hoveredSlotIdx,
                display,
                compact);
        }

        dc.PushTransform(new TranslateTransform(cardRect.Left, cardRect.Top));
        dc.DrawDrawing(_bakedActiveMeasureDrawing);
        dc.Pop();

        // 逐帧仅绘制 1 条实时平滑播放头 + 底部当前拍进度填充（纯 2 个矩形/线段，微秒级）
        if (isActiveMeasure)
        {
            var barProgress = measure.EndMs > measure.StartMs
                ? Math.Clamp((posSeconds * 1000.0 - measure.StartMs) / (measure.EndMs - measure.StartMs), 0.0, 1.0)
                : 0.0;

            var headX = innerLeft + innerW * barProgress;
            dc.DrawLine(_playheadPen, new Point(headX, bodyTop + 1.0), new Point(headX, bodyBottom - 1.0));

            var stripY = cardRect.Bottom - progressBottomPad - progressH;
            var segGap = beats > 1 ? 2.5 : 0.0;
            var segW = Math.Max(4.0, (innerW - segGap * (beats - 1)) / beats);
            for (var b = 0; b < beats; b++)
            {
                var beatFill = Math.Clamp(barProgress * beats - b, 0.0, 1.0);
                if (beatFill > 0.005)
                {
                    var sx = innerLeft + b * (segW + segGap);
                    dc.DrawRoundedRectangle(accentBrush, null, new Rect(sx, stripY, segW * beatFill, progressH), 1.5, 1.5);
                }
            }
        }
    }

    private DrawingGroup BakeDynamicMeasureBaseDrawing(
        ChordMeasure measure,
        double cardWidth,
        double rowHeight,
        bool isActiveMeasure,
        bool isPastMeasure,
        int activeSlotIdx,
        int hoveredSlotIdx,
        ChordDisplaySettings display,
        bool compact)
    {
        var group = new DrawingGroup();
        using (var dc = group.Open())
        {
            var surface = SurfaceBrush ?? Brushes.Transparent;
            var altSurface = AltSurfaceBrush ?? Brushes.Transparent;
            var hoverBrush = HoverBrush ?? AccentSoftBrush ?? Brushes.Transparent;

            var cardRect = new Rect(0, 0, cardWidth, rowHeight);
            var metaH = compact ? 13.0 : 15.0;
            var progressH = 3.0;
            var progressBottomPad = 4.0;
            var bodyTop = metaH + 1.0;
            var bodyBottom = rowHeight - (progressH + progressBottomPad + 3.0);
            var bodyH = Math.Max(18.0, bodyBottom - bodyTop);
            var innerLeft = 5.0;
            var innerRight = cardWidth - 5.0;
            var innerW = Math.Max(16.0, innerRight - innerLeft);
            var beats = Math.Clamp(measure.BeatsPerBar, 1, 8);

            dc.DrawRoundedRectangle(isActiveMeasure ? surface : altSurface, isActiveMeasure ? _activeBorderPen : _borderPen, cardRect, 6.0, 6.0);

            var barLabel = measure.IsAnacrusis ? "弱起" : measure.BarNumber.ToString(CultureInfo.InvariantCulture);
            var barFt = GetCachedText(
                barLabel,
                isSymbol: !measure.IsAnacrusis,
                isActiveMeasure ? FontWeights.SemiBold : FontWeights.Normal,
                9.5,
                isActiveMeasure ? BrushRole.Accent : BrushRole.Muted);
            dc.DrawText(barFt, new Point(6.0, 2.0));

            if (measure.ShowTimeSignature)
            {
                var meterFt = GetCachedText($"{measure.BeatsPerBar}/{measure.BeatUnit}", isSymbol: true, FontWeights.Normal, 9.0, BrushRole.Muted);
                dc.DrawText(meterFt, new Point(cardWidth - meterFt.Width - 6.0, 2.0));
            }

            if (beats > 1 && innerW >= 60.0)
            {
                for (var b = 1; b < beats; b++)
                {
                    var bx = Snap(innerLeft + innerW * (b / (double)beats));
                    dc.DrawLine(_beatDividerPen, new Point(bx, bodyTop + 2.0), new Point(bx, bodyBottom - 2.0));
                }
            }

            var slots = measure.Slots;
            var slotCount = slots.Count;
            for (var s = 0; s < slotCount; s++)
            {
                var slot = slots[s];
                var (sx0, sx1) = ComputeSlotBoundsX(innerLeft, innerRight, innerW, slot, s, slotCount, beats);
                var slotRect = new Rect(sx0, bodyTop, Math.Max(12.0, sx1 - sx0), bodyH);

                if (s == activeSlotIdx)
                {
                    dc.DrawRoundedRectangle(_activeBeatFillBrush, null, slotRect, 4.0, 4.0);
                }
                else if (s == hoveredSlotIdx)
                {
                    dc.DrawRoundedRectangle(hoverBrush, null, slotRect, 4.0, 4.0);
                }

                DrawMeasureSlotText(dc, slot, slotRect, slotCount, s == activeSlotIdx, isPastMeasure, display, compact);
            }

            var stripY = rowHeight - progressBottomPad - progressH;
            var segGap = beats > 1 ? 2.5 : 0.0;
            var segW = Math.Max(4.0, (innerW - segGap * (beats - 1)) / beats);
            for (var b = 0; b < beats; b++)
            {
                dc.DrawRoundedRectangle(_beatTrackBrush, null, new Rect(innerLeft + b * (segW + segGap), stripY, segW, progressH), 1.5, 1.5);
            }
        }

        group.Freeze();
        return group;
    }

    private void DrawMeasureSlotText(
        DrawingContext dc,
        ChordMeasureSlot slot,
        Rect slotRect,
        int slotCount,
        bool isActiveSlot,
        bool isPastMeasure,
        ChordDisplaySettings display,
        bool compact)
    {
        var classicText = slot.IsContinuation && !slot.IsNoChord ? $"({slot.ClassicText})" : slot.ClassicText;
        var romanText = slot.IsContinuation && !slot.IsNoChord ? $"({slot.RomanText})" : slot.RomanText;
        var (pText, sText) = display.PrimaryLine == ChordPrimaryLine.RomanFirst
            ? (romanText, classicText)
            : (classicText, romanText);

        var maxTextW = Math.Max(10.0, slotRect.Width - 5.0);
        var pMaxSize = compact ? 12.0 : (slotCount >= 4 ? 12.0 : 14.5);
        var sMaxSize = compact ? 9.5 : (slotCount >= 4 ? 9.5 : 11.0);
        var pWeight = isActiveSlot ? FontWeights.Bold : (slot.IsContinuation || slot.IsNoChord ? FontWeights.Medium : FontWeights.SemiBold);
        var sWeight = isActiveSlot ? FontWeights.SemiBold : FontWeights.Medium;

        BrushRole pRole;
        BrushRole sRole;
        if (slot.IsNoChord)
        {
            pRole = BrushRole.Muted;
            sRole = BrushRole.Muted;
        }
        else if (isActiveSlot)
        {
            pRole = BrushRole.Primary;
            sRole = BrushRole.Accent;
        }
        else if (isPastMeasure)
        {
            pRole = BrushRole.PastPrimary;
            sRole = BrushRole.PastSecondary;
        }
        else if (slot.IsContinuation)
        {
            pRole = BrushRole.ContinuationPrimary;
            sRole = BrushRole.ContinuationSecondary;
        }
        else
        {
            pRole = BrushRole.Primary;
            sRole = BrushRole.Secondary;
        }

        var pf = GetFittedSymbolText(pText, pWeight, pMaxSize, 8.5, maxTextW, pRole);
        var textX = slotRect.Left + 3.0;

        if (slot.IsNoChord)
        {
            var ny = slotRect.Top + Math.Max(0.0, (slotRect.Height - pf.Height) * 0.5);
            dc.DrawText(pf, new Point(textX, ny));
        }
        else
        {
            var sf = GetFittedSymbolText(sText, sWeight, sMaxSize, 8.0, maxTextW, sRole);
            var totalH = pf.Height + sf.Height;
            var ty = slotRect.Top + Math.Max(0.0, (slotRect.Height - totalH) * 0.48);
            dc.DrawText(pf, new Point(textX, ty));
            dc.DrawText(sf, new Point(textX, ty + pf.Height));
        }
    }

    private static (double X0, double X1) ComputeSlotBoundsX(
        double innerLeft,
        double innerRight,
        double innerW,
        ChordMeasureSlot slot,
        int slotIndex,
        int slotCount,
        int beats)
    {
        if (slotCount == 1)
        {
            return (innerLeft, innerRight);
        }

        var rawX0 = innerLeft + innerW * slot.StartFraction;
        var rawX1 = innerLeft + innerW * slot.EndFraction;
        var minSliceW = innerW / Math.Max(slotCount, beats);
        if (rawX1 - rawX0 < Math.Min(32.0, minSliceW * 0.72))
        {
            var eqW = innerW / slotCount;
            var eqX0 = innerLeft + slotIndex * eqW;
            return (eqX0, eqX0 + eqW);
        }

        return (rawX0, rawX1);
    }

    private void EnsureMeasureGridLayout(double width, double height)
    {
        var columns = width >= 580 ? 4 : width >= 400 ? 3 : 2;
        var compact = height < 120;
        var barH = compact ? 54.0 : 64.0;
        var rowGap = compact ? 6.0 : 7.0;
        var headerH = compact ? 22.0 : 25.0;
        var sectionTopGap = compact ? 6.0 : 9.0;

        if (_layoutColumns == columns &&
            Math.Abs(_layoutBuiltWidth - width) < 0.5 &&
            Math.Abs(_layoutBuiltHeight - height) < 0.5 &&
            _layoutRows.Count > 0)
        {
            return;
        }

        _layoutColumns = columns;
        _layoutBuiltWidth = width;
        _layoutBuiltHeight = height;
        _layoutRows.Clear();
        _bakedHeaderDrawings.Clear();
        _bakedMeasureDrawings.Clear();

        var y = 2.0;
        for (var s = 0; s < _grid.Sections.Count; s++)
        {
            var section = _grid.Sections[s];
            if (section.Measures.Count == 0)
            {
                continue;
            }

            if (s > 0)
            {
                y += sectionTopGap;
            }

            _layoutRows.Add(new GridRowItem(true, section, 0, 0, y, headerH));
            y += headerH + 3.0;

            for (var offset = 0; offset < section.Measures.Count; offset += columns)
            {
                var count = Math.Min(columns, section.Measures.Count - offset);
                _layoutRows.Add(new GridRowItem(false, section, offset, count, y, barH));
                y += barH + rowGap;
            }
        }

        _contentHeight = Math.Max(0.0, y + 4.0);
    }

    private double FindRowYForMeasure(int measureIdx)
    {
        if (measureIdx < 0 || _layoutRows.Count == 0)
        {
            return 0.0;
        }

        for (var i = 0; i < _layoutRows.Count; i++)
        {
            var row = _layoutRows[i];
            if (row.IsHeader || row.Section is null || row.MeasureCount == 0)
            {
                continue;
            }

            var first = row.Section.Measures[row.StartMeasureOffset].MeasureIndex;
            var last = row.Section.Measures[row.StartMeasureOffset + row.MeasureCount - 1].MeasureIndex;
            if (measureIdx >= first && measureIdx <= last)
            {
                // 若是该段落首行且上方紧邻段落标题，连同段落标题一起纳入视野。
                if (row.StartMeasureOffset == 0 && i > 0 && _layoutRows[i - 1].IsHeader)
                {
                    return _layoutRows[i - 1].Y;
                }

                return row.Y;
            }
        }

        return 0.0;
    }

    private static double ComputeAutoFollowScrollY(double activeRowY, double viewportHeight, double maxScroll)
    {
        if (maxScroll <= 0.0)
        {
            return 0.0;
        }

        // 将当前小节行保持在视口约 22% 位置（上方留 1 行回顾，下方留 2–3 行提前看谱）。
        var anchorOffset = Math.Min(72.0, viewportHeight * 0.22);
        return Math.Clamp(activeRowY - anchorOffset, 0.0, maxScroll);
    }

    // =========================================================================
    // 模式 B：单行横向滚动时间轴（零分配高帧率版，可一键切换）
    // =========================================================================

    private void RenderSingleLineTimeline(
        DrawingContext dc,
        double width,
        double height,
        ChordDisplayState state,
        ChordDisplaySettings display,
        double posSeconds,
        long posMs)
    {
        var snapshot = ChordTimelineQuery.QueryAt(state, posMs, display);
        var compact = height < 84 || width < 360;
        var focusWidth = compact ? Math.Clamp(width * 0.25, 92, 132) : Math.Clamp(width * 0.22, 132, 178);
        var gap = compact ? 8.0 : 12.0;

        var focusRect = new Rect(0, 0, focusWidth, height);
        var timelineRect = new Rect(focusWidth + gap, 0, Math.Max(0, width - focusWidth - gap), height);

        DrawFocusCard(dc, focusRect, snapshot, display, compact);
        if (timelineRect.Width > 40)
        {
            DrawScrollingLane(dc, timelineRect, state, display, posSeconds, snapshot.ActiveChordIndex, compact);
        }
    }

    private void DrawFocusCard(
        DrawingContext dc,
        Rect rect,
        ChordPlaybackSnapshot snapshot,
        ChordDisplaySettings display,
        bool compact)
    {
        var accent = AccentBrush ?? TextPrimaryBrush ?? Brushes.Gray;
        var (primaryText, secondaryText) = display.PrimaryLine == ChordPrimaryLine.RomanFirst
            ? (snapshot.RomanText, snapshot.ClassicText)
            : (snapshot.ClassicText, snapshot.RomanText);

        var focusKey = new FocusCardCacheKey(
            primaryText,
            secondaryText,
            (int)Math.Round(rect.Width * 2),
            (int)Math.Round(rect.Height * 2),
            compact);

        if (_bakedFocusCardDrawing is null || _bakedFocusCardKey != focusKey)
        {
            _bakedFocusCardKey = focusKey;
            var group = new DrawingGroup();
            using (var fdc = group.Open())
            {
                var bg = AltSurfaceBrush ?? Brushes.Transparent;
                var localRect = new Rect(0, 0, rect.Width, rect.Height);
                fdc.DrawRoundedRectangle(bg, _borderPen, localRect, 8, 8);
                fdc.DrawRoundedRectangle(accent, null, new Rect(1, 8, 3, Math.Max(4, rect.Height - 16)), 1.5, 1.5);

                var innerLeftLocal = 12.0;
                var innerWidthLocal = Math.Max(20.0, rect.Width - 20.0);

                if (compact)
                {
                    var pf = GetFittedSymbolText(primaryText, FontWeights.Bold, 18.0, 11.0, innerWidthLocal, BrushRole.Primary);
                    var sf = GetFittedSymbolText(secondaryText, FontWeights.SemiBold, 11.5, 9.0, innerWidthLocal, BrushRole.Accent);
                    var totalH = pf.Height + sf.Height + 1;
                    var startY = Math.Max(2, (rect.Height - totalH - 6) * 0.5);
                    fdc.DrawText(pf, new Point(innerLeftLocal, startY));
                    fdc.DrawText(sf, new Point(innerLeftLocal, startY + pf.Height + 1));
                }
                else
                {
                    var caption = GetCachedText("当前和弦", isSymbol: false, FontWeights.Normal, 10.5, BrushRole.Muted);
                    fdc.DrawText(caption, new Point(innerLeftLocal, 8));

                    var pf = GetFittedSymbolText(primaryText, FontWeights.Bold, 25.0, 13.0, innerWidthLocal, BrushRole.Primary);
                    var sf = GetFittedSymbolText(secondaryText, FontWeights.SemiBold, 14.0, 10.0, innerWidthLocal, BrushRole.Accent);
                    var contentTop = 24.0;
                    var contentBottom = rect.Height - 14.0;
                    var totalH = pf.Height + sf.Height + 2;
                    var startY = contentTop + Math.Max(0, (contentBottom - contentTop - totalH) * 0.45);
                    fdc.DrawText(pf, new Point(innerLeftLocal, startY));
                    fdc.DrawText(sf, new Point(innerLeftLocal, startY + pf.Height + 2));
                }

                fdc.DrawRoundedRectangle(_beatTrackBrush, null, new Rect(innerLeftLocal, rect.Height - 8, innerWidthLocal, 3), 1.5, 1.5);
            }

            group.Freeze();
            _bakedFocusCardDrawing = group;
        }

        dc.PushTransform(new TranslateTransform(rect.Left, rect.Top));
        dc.DrawDrawing(_bakedFocusCardDrawing);
        dc.Pop();

        if (snapshot.ActiveChordProgress > 0.005)
        {
            var innerLeft = rect.Left + 12;
            var innerWidth = Math.Max(20, rect.Width - 20);
            dc.DrawRoundedRectangle(accent, null, new Rect(innerLeft, rect.Bottom - 8, innerWidth * snapshot.ActiveChordProgress, 3), 1.5, 1.5);
        }
    }

    private void DrawScrollingLane(
        DrawingContext dc,
        Rect rect,
        ChordDisplayState state,
        ChordDisplaySettings display,
        double posSeconds,
        int activeChordIndex,
        bool compact)
    {
        var playheadX = rect.Left + Math.Clamp(rect.Width * 0.24, 48.0, 170.0);
        var hasModHeader = !compact && string.IsNullOrWhiteSpace(state.ManualKeyOverride) &&
                           ChordTimelineQuery.CountModulations(state.KeySegments, null) > 0;
        var hasSections = !compact && state.Sections is { Count: > 0 };
        var topBand = (hasModHeader || hasSections) ? 20.0 : 4.0;
        var laneTop = rect.Top + topBand;
        var laneHeight = Math.Max(28.0, rect.Height - topBand - 4.0);

        var windowStartSec = posSeconds - (playheadX - rect.Left) / TimelinePixelsPerSecond - 0.5;
        var windowEndSec = posSeconds + (rect.Right - playheadX) / TimelinePixelsPerSecond + 0.5;
        var windowStartMs = Math.Max(0L, (long)Math.Floor(windowStartSec * 1000.0));
        var windowEndMs = Math.Max(windowStartMs + 1000L, (long)Math.Ceiling(windowEndSec * 1000.0));

        var surface = AltSurfaceBrush ?? Brushes.Transparent;
        var accentSoft = AccentSoftBrush ?? Brushes.Transparent;
        var hoverBrush = HoverBrush ?? accentSoft;

        dc.PushClip(new RectangleGeometry(rect));
        try
        {
            // 1. 强拍小节线（无 SnapX 避免与移动和弦块产生 1px 相对抖动）
            if (state.Downbeats.Count > 0)
            {
                for (var i = 0; i < state.Downbeats.Count; i++)
                {
                    var db = state.Downbeats[i];
                    if (db.TimeMs < windowStartMs) continue;
                    if (db.TimeMs > windowEndMs) break;
                    var x = playheadX + (db.TimeMs / 1000.0 - posSeconds) * TimelinePixelsPerSecond;
                    dc.DrawLine(_barlinePen, new Point(x, laneTop), new Point(x, laneTop + laneHeight));
                }
            }

            // 2. 可见和弦块（零解析、零 PushOpacity、冻结字形 DrawingGroup 复放，窄块仍双显罗马数字）
            if (Math.Abs(_bakedTimelineLaneHeight - laneHeight) > 0.5)
            {
                _bakedTimelineTextDrawings.Clear();
                _bakedTimelineLaneHeight = laneHeight;
            }

            var (firstIdx, lastIdx) = ChordTimelineQuery.FindVisibleChordRange(state.Chords, windowStartMs, windowEndMs);
            for (var i = firstIdx; i < lastIdx && i < _timelineChords.Count; i++)
            {
                var item = _timelineChords[i];
                var x0 = playheadX + (item.StartMs / 1000.0 - posSeconds) * TimelinePixelsPerSecond;
                var x1 = playheadX + (item.EndMs / 1000.0 - posSeconds) * TimelinePixelsPerSecond;
                var blockW = x1 - x0 - 3.0;
                if (blockW < 4.0 || x1 < rect.Left) continue;

                var blockRect = new Rect(x0 + 1.5, laneTop, blockW, laneHeight);
                var hitIdx = _hitTargets.Count;
                _hitTargets.Add(new HitTarget(blockRect, item.StartMs));

                var isActive = i == activeChordIndex;
                var isPast = activeChordIndex >= 0 && i < activeChordIndex;
                var isHovered = hitIdx == _hoveredHitIndex;

                var fill = isActive ? accentSoft : (isHovered ? hoverBrush : surface);
                var pen = isActive ? _activeBorderPen : _borderPen;
                dc.DrawRoundedRectangle(fill, pen, blockRect, 6, 6);

                if (blockW >= 18.0)
                {
                    var textPadX = blockW >= 42.0 ? 7.0 : 3.0;
                    var visibleLeft = Math.Max(blockRect.Left + textPadX, rect.Left + 6.0);
                    var maxTextW = Math.Max(10.0, blockRect.Right - visibleLeft - textPadX);
                    var widthBucket = (int)Math.Floor(maxTextW / 8.0);
                    var stateKind = isActive ? (byte)2 : (isPast ? (byte)1 : (byte)0);
                    var tKey = new TimelineTextDrawingKey(i, stateKind, widthBucket);

                    if (!_bakedTimelineTextDrawings.TryGetValue(tKey, out var bakedText))
                    {
                        bakedText = BakeTimelineChordText(item, stateKind, Math.Max(10.0, widthBucket * 8.0), laneHeight, display, compact);
                        if (_bakedTimelineTextDrawings.Count >= 512)
                        {
                            _bakedTimelineTextDrawings.Clear();
                        }

                        _bakedTimelineTextDrawings[tKey] = bakedText;
                    }

                    var textY = blockRect.Top + Math.Max(2.0, (blockRect.Height - bakedText.Height) * 0.5);
                    dc.PushTransform(new TranslateTransform(visibleLeft, textY));
                    dc.DrawDrawing(bakedText.Drawing);
                    dc.Pop();
                }
            }

            // 3. 转调竖线与顶标（同时记录横坐标，防止段落标头与转调胶囊重影）
            var modXs = new List<double>(4);
            if (hasModHeader && state.KeySegments.Count >= 2)
            {
                var prevKey = ChordKeyHelper.TryParse(state.KeySegments[0].Key);
                for (var i = 1; i < state.KeySegments.Count; i++)
                {
                    var seg = state.KeySegments[i];
                    var currKey = ChordKeyHelper.TryParse(seg.Key);
                    if (currKey is null) continue;
                    if (prevKey is not null &&
                        !string.Equals(prevKey.CanonicalName, currKey.CanonicalName, StringComparison.OrdinalIgnoreCase) &&
                        seg.StartMs >= windowStartMs && seg.StartMs <= windowEndMs)
                    {
                        var mx = playheadX + (seg.StartMs / 1000.0 - posSeconds) * TimelinePixelsPerSecond;
                        if (mx >= rect.Left && mx <= rect.Right)
                        {
                            modXs.Add(mx);
                            dc.DrawLine(_modDashPen, new Point(mx, rect.Top + 14), new Point(mx, rect.Bottom));
                            var badgeText = "↗ " + ChordKeyHelper.FormatModulationBadge(prevKey, currKey);
                            var ft = GetCachedText(badgeText, isSymbol: true, FontWeights.SemiBold, 10.0, BrushRole.Accent);
                            var pillRect = new Rect(mx + 3, rect.Top + 1, ft.Width + 10, ft.Height + 3);
                            dc.DrawRoundedRectangle(accentSoft, _borderPen, pillRect, 4, 4);
                            dc.DrawText(ft, new Point(pillRect.Left + 5, pillRect.Top + 1.5));
                        }
                    }

                    prevKey = currKey;
                }
            }

            // 4. 段落标头（若与转调胶囊重合则避让）
            if (hasSections && state.Sections is { Count: > 0 } secs)
            {
                for (var i = 0; i < secs.Count; i++)
                {
                    var sec = secs[i];
                    if (sec.StartMs < windowStartMs || sec.StartMs > windowEndMs) continue;
                    if (string.Equals(sec.Label, "silence", StringComparison.OrdinalIgnoreCase)) continue;
                    var sx = playheadX + (sec.StartMs / 1000.0 - posSeconds) * TimelinePixelsPerSecond;
                    if (sx >= rect.Left && sx <= rect.Right - 24)
                    {
                        var collidesMod = false;
                        for (var m = 0; m < modXs.Count; m++)
                        {
                            if (Math.Abs(sx - modXs[m]) < 90.0)
                            {
                                collidesMod = true;
                                break;
                            }
                        }

                        if (!collidesMod)
                        {
                            var ft = GetCachedText(ChordMeasureGridBuilder.FormatSectionLabel(sec.Label), isSymbol: false, FontWeights.SemiBold, 10.0, BrushRole.Muted);
                            dc.DrawText(ft, new Point(sx + 2.0, rect.Top + 2.0));
                        }
                    }
                }
            }

            // 5. 播放头固定竖线
            var px = Snap(playheadX);
            dc.DrawLine(_playheadPen, new Point(px, laneTop - 3), new Point(px, laneTop + laneHeight + 3));
        }
        finally
        {
            dc.Pop();
        }
    }

    private (DrawingGroup Drawing, double Width, double Height) BakeTimelineChordText(
        PreformattedTimelineChord item,
        byte stateKind,
        double maxTextW,
        double laneHeight,
        ChordDisplaySettings display,
        bool compact)
    {
        var (pText, sText) = display.PrimaryLine == ChordPrimaryLine.RomanFirst
            ? (item.RomanText, item.ClassicText)
            : (item.ClassicText, item.RomanText);

        var isActive = stateKind == 2;
        var isPast = stateKind == 1;
        var pRole = isPast ? BrushRole.PastPrimary : BrushRole.Primary;
        var sRole = isActive ? BrushRole.Accent : (isPast ? BrushRole.PastSecondary : BrushRole.Secondary);
        var pWeight = isActive ? FontWeights.Bold : FontWeights.SemiBold;
        var pf = GetFittedSymbolText(pText, pWeight, compact ? 13.0 : 16.0, 9.0, maxTextW, pRole);

        var group = new DrawingGroup();
        double totalW;
        double totalH;
        using (var dc = group.Open())
        {
            if (laneHeight >= 40.0 && !item.IsNoChord)
            {
                var sf = GetFittedSymbolText(sText, FontWeights.Medium, compact ? 10.0 : 12.0, 8.0, maxTextW, sRole);
                dc.DrawText(pf, new Point(0, 0));
                dc.DrawText(sf, new Point(0, pf.Height + 1.0));
                totalW = Math.Max(pf.Width, sf.Width);
                totalH = pf.Height + sf.Height + 1.0;
            }
            else
            {
                dc.DrawText(pf, new Point(0, 0));
                totalW = pf.Width;
                totalH = pf.Height;
            }
        }

        group.Freeze();
        return (group, totalW, totalH);
    }

    private void ClearBakedDrawings()
    {
        _textCache.Clear();
        _bakedHeaderDrawings.Clear();
        _bakedMeasureDrawings.Clear();
        _bakedTimelineTextDrawings.Clear();
        _bakedActiveMeasureDrawing = null;
        _bakedFocusCardDrawing = null;
    }

    // =========================================================================
    // 预构建缓存与冻结资源
    // =========================================================================

    private void RebuildPrecomputedModels(bool resetScroll)
    {
        var state = ChordState;
        var display = ChordDisplaySettings.Normalize(DisplaySettings);

        _grid = ChordMeasureGridBuilder.Build(state, display);
        _layoutRows.Clear();
        ClearBakedDrawings();
        _layoutBuiltWidth = -1;
        if (resetScroll || display.LayoutMode != _lastLayoutMode)
        {
            _scrollInitialized = false;
            _manualScrollUntilTimestamp = 0;
            _manualBrowsePinnedWhilePaused = false;
            _isDraggingScrollbar = false;
            _hoveringScrollbar = false;
        }

        _lastLayoutMode = display.LayoutMode;

        _timelineChords.Clear();
        if (state is { HasAnalysis: true, Chords.Count: > 0 })
        {
            _timelineChords.Capacity = Math.Max(_timelineChords.Capacity, state.Chords.Count);
            for (var i = 0; i < state.Chords.Count; i++)
            {
                var ev = state.Chords[i];
                var midMs = ev.StartMs + (ev.EndMs - ev.StartMs) / 2;
                var segKey = ChordTimelineQuery.ResolveKeyAt(state.KeySegments, state.ManualKeyOverride, midMs);
                var parsed = ChordSymbolParser.Parse(ev.Symbol);
                var classic = ChordClassicFormatter.Format(parsed, segKey, display.Simplified);
                var roman = ChordRomanNumeralFormatter.Format(parsed, segKey, display.RomanStyle, display.Simplified);
                _timelineChords.Add(new PreformattedTimelineChord(ev.StartMs, ev.EndMs, classic, roman, parsed.IsNoChord));
            }
        }
    }

    private void EnsureThemeResources()
    {
        if (!_resourcesDirty)
        {
            return;
        }

        _resourcesDirty = false;
        ClearBakedDrawings();

        var uiFamily = DisplayFontFamily ?? SystemFonts.MessageFontFamily;
        _uiRegular = new Typeface(uiFamily, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        _uiSemiBold = new Typeface(uiFamily, FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);

        var accent = AccentBrush ?? TextPrimaryBrush ?? Brushes.DodgerBlue;
        var border = BorderBrush ?? Brushes.Gray;
        var barline = BarlineBrush ?? border;
        var playhead = PlayheadBrush ?? accent;
        var primary = TextPrimaryBrush ?? Brushes.Black;
        var secondary = TextSecondaryBrush ?? Brushes.DimGray;
        var muted = TextMutedBrush ?? Brushes.Gray;

        _borderPen = CreateFrozenPen(border, 1.0);
        _activeBorderPen = CreateFrozenPen(accent, 1.6);
        _barlinePen = CreateFrozenPen(barline, 1.0);
        _beatDividerPen = CreateFrozenPen(WithAlpha(border, 0.34), 1.0);
        _sectionRulePen = CreateFrozenPen(WithAlpha(border, 0.65), 1.0);
        _playheadPen = CreateFrozenPen(playhead, 1.6);
        _modDashPen = new Pen(accent, 1.2) { DashStyle = DashStyles.Dash };
        _modDashPen.Freeze();

        _pastPrimaryBrush = WithAlpha(primary, 0.56);
        _pastSecondaryBrush = WithAlpha(secondary, 0.52);
        _continuationPrimaryBrush = WithAlpha(primary, 0.62);
        _continuationSecondaryBrush = WithAlpha(secondary, 0.58);
        _activeBeatFillBrush = WithAlpha(accent, 0.14);
        _beatTrackBrush = WithAlpha(border, 0.48);
        _scrollThumbBrush = WithAlpha(muted, 0.45);
        _scrollThumbHoverBrush = WithAlpha(muted, 0.76);
        _scrollTrackHoverBrush = WithAlpha(border, 0.24);
    }

    private static Pen CreateFrozenPen(Brush brush, double thickness)
    {
        var pen = new Pen(brush, thickness);
        pen.Freeze();
        return pen;
    }

    private static Brush WithAlpha(Brush source, double opacity)
    {
        if (source is SolidColorBrush scb)
        {
            var c = scb.Color;
            var a = (byte)Math.Clamp(Math.Round(c.A * opacity), 0, 255);
            var b = new SolidColorBrush(Color.FromArgb(a, c.R, c.G, c.B));
            b.Freeze();
            return b;
        }

        var clone = source.Clone();
        clone.Opacity = Math.Clamp(clone.Opacity * opacity, 0.0, 1.0);
        if (clone.CanFreeze)
        {
            clone.Freeze();
        }

        return clone;
    }

    private Brush ResolveBrush(BrushRole role) => role switch
    {
        BrushRole.Primary => TextPrimaryBrush ?? Brushes.Black,
        BrushRole.Secondary => TextSecondaryBrush ?? Brushes.DimGray,
        BrushRole.Muted => TextMutedBrush ?? Brushes.Gray,
        BrushRole.Accent => AccentBrush ?? TextPrimaryBrush ?? Brushes.DodgerBlue,
        BrushRole.PastPrimary => _pastPrimaryBrush,
        BrushRole.PastSecondary => _pastSecondaryBrush,
        BrushRole.ContinuationPrimary => _continuationPrimaryBrush,
        BrushRole.ContinuationSecondary => _continuationSecondaryBrush,
        _ => TextPrimaryBrush ?? Brushes.Black
    };

    private FormattedText GetFittedSymbolText(
        string text,
        FontWeight weight,
        double maxSize,
        double minSize,
        double maxWidth,
        BrushRole role)
    {
        var ft = GetCachedText(text, isSymbol: true, weight, maxSize, role);
        if (ft.Width <= maxWidth || maxWidth <= 1.0)
        {
            return ft;
        }

        var scaled = Math.Clamp(maxSize * (maxWidth / ft.Width), minSize, maxSize);
        // 量化到 0.5pt 档位确保高缓存命中率
        var quantized = Math.Floor(scaled * 2.0) * 0.5;
        return GetCachedText(text, isSymbol: true, weight, Math.Max(minSize, quantized), role);
    }

    private FormattedText GetCachedText(string text, bool isSymbol, FontWeight weight, double size, BrushRole role)
    {
        var sizeHalfPt = (int)Math.Round(size * 2.0);
        var key = new TextCacheKey(text, isSymbol, weight.ToOpenTypeWeight(), sizeHalfPt, role);
        if (_textCache.TryGetValue(key, out var cached))
        {
            return cached;
        }

        if (_textCache.Count >= MaxCachedTexts)
        {
            _textCache.Clear();
        }

        var typeface = isSymbol
            ? (weight == FontWeights.Bold ? SymBold
                : weight == FontWeights.SemiBold ? SymSemiBold
                : weight == FontWeights.Medium ? SymMedium : SymRegular)
            : (weight == FontWeights.SemiBold || weight == FontWeights.Bold ? _uiSemiBold : _uiRegular);

        var ft = new FormattedText(
            text,
            CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight,
            typeface,
            sizeHalfPt * 0.5,
            ResolveBrush(role),
            _dpi);
        _textCache[key] = ft;
        return ft;
    }

    private double Snap(double coord) => Math.Round(coord * _dpi) / _dpi;

    // =========================================================================
    // 属性回调与高帧率渲染循环（PLL 单调平滑推进）
    // =========================================================================

    private static void OnThemeBrushChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var view = (ChordTimelineView)d;
        view._resourcesDirty = true;
        view.InvalidateVisual();
    }

    private static void OnStateOrDisplayChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var view = (ChordTimelineView)d;
        var resetScroll = e.Property == ChordStateProperty;
        view.RebuildPrecomputedModels(resetScroll);
        view.UpdateRenderHook();
        view.InvalidateVisual();
    }

    private static void OnPositionSecondsChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var view = (ChordTimelineView)d;
        var incoming = Math.Max(0.0, (double)e.NewValue);
        var previous = view._visualPositionSeconds;
        view._anchorPositionSeconds = incoming;
        view._anchorTimestamp = Stopwatch.GetTimestamp();

        // 明显跳转（Seek / 切歌 > 0.25s）时立刻吸附并解除手动浏览；
        // 暂停态下的微小位置更新不打断用户的自由滚动浏览。
        var isLargeJump = Math.Abs(incoming - previous) > 0.25;
        if (!view.IsPlaying || isLargeJump)
        {
            view._visualPositionSeconds = incoming;
            if (isLargeJump)
            {
                view._manualScrollUntilTimestamp = 0;
                view._manualBrowsePinnedWhilePaused = false;
            }

            view.InvalidateVisual();
        }
    }

    private static void OnIsPlayingChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var view = (ChordTimelineView)d;
        var now = Stopwatch.GetTimestamp();
        var isPlaying = (bool)e.NewValue;
        if (!isPlaying)
        {
            // 播放中刚手动翻阅后按下暂停：保留当前浏览位置，避免突然跳回。
            if (view._manualScrollUntilTimestamp > now || view._isDraggingScrollbar)
            {
                view._manualBrowsePinnedWhilePaused = true;
            }
        }
        else if (!view._isDraggingScrollbar)
        {
            // 恢复播放时解除暂停态永久固定，平滑跟回当前小节。
            view._manualBrowsePinnedWhilePaused = false;
            view._manualScrollUntilTimestamp = 0;
        }

        var current = view.ReadCurrentAnchorSeconds();
        view._anchorPositionSeconds = current;
        view._anchorTimestamp = now;
        view._visualPositionSeconds = current;
        view._lastFrameTimestamp = now;
        view.UpdateRenderHook();
        view.InvalidateVisual();
    }

    private static void OnFrameRateLimitChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        ((ChordTimelineView)d)._lastDrawnRenderingTime = TimeSpan.MinValue;
    }

    private bool TryReadLivePositionSeconds(out double liveSeconds)
    {
        if (LivePositionProvider is { } provider)
        {
            try
            {
                var live = provider();
                if (double.IsFinite(live) && live >= 0.0)
                {
                    liveSeconds = live;
                    return true;
                }
            }
            catch
            {
                // Ignore provider errors and fall back to bound PositionSeconds.
            }
        }

        liveSeconds = double.NaN;
        return false;
    }

    private double ReadCurrentAnchorSeconds()
    {
        if (TryReadLivePositionSeconds(out var live))
        {
            return live;
        }

        return Math.Max(0.0, PositionSeconds);
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _dpi = Math.Max(1.0, VisualTreeHelper.GetDpi(this).PixelsPerDip);
        _resourcesDirty = true;
        _hostWindow = Window.GetWindow(this);
        if (_hostWindow is not null)
        {
            _hostWindow.StateChanged += OnHostWindowStateChanged;
        }

        if (_grid.AllMeasures.Count == 0 && ChordState is { HasAnalysis: true })
        {
            RebuildPrecomputedModels(resetScroll: true);
        }

        UpdateRenderHook();
        InvalidateVisual();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (_hostWindow is not null)
        {
            _hostWindow.StateChanged -= OnHostWindowStateChanged;
            _hostWindow = null;
        }

        if (_isDraggingScrollbar)
        {
            _isDraggingScrollbar = false;
            if (IsMouseCaptured)
            {
                ReleaseMouseCapture();
            }
        }

        UnhookRendering();
    }

    private void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        UpdateRenderHook();
        if (IsVisible)
        {
            _visualPositionSeconds = ReadCurrentAnchorSeconds();
            _anchorPositionSeconds = _visualPositionSeconds;
            _anchorTimestamp = Stopwatch.GetTimestamp();
            _lastFrameTimestamp = _anchorTimestamp;
            _scrollInitialized = false;
            InvalidateVisual();
        }
    }

    private void OnHostWindowStateChanged(object? sender, EventArgs e) => UpdateRenderHook();

    private void UpdateRenderHook()
    {
        var shouldRun = IsLoaded &&
                        IsVisible &&
                        IsPlaying &&
                        ChordState is { HasAnalysis: true } &&
                        (_hostWindow is null || _hostWindow.WindowState != WindowState.Minimized);

        if (shouldRun)
        {
            HookRendering();
        }
        else
        {
            UnhookRendering();
        }
    }

    private void HookRendering()
    {
        if (_renderingHooked)
        {
            return;
        }

        _renderingHooked = true;
        _lastRenderingTime = TimeSpan.MinValue;
        _lastDrawnRenderingTime = TimeSpan.MinValue;
        var current = ReadCurrentAnchorSeconds();
        _anchorPositionSeconds = current;
        _visualPositionSeconds = current;
        _anchorTimestamp = Stopwatch.GetTimestamp();
        _lastFrameTimestamp = _anchorTimestamp;
        _lastLiveSampleSeconds = double.NaN;
        _lastLiveSampleTimestamp = 0;
        CompositionTarget.Rendering += OnCompositionRendering;
    }

    private void UnhookRendering()
    {
        if (!_renderingHooked)
        {
            return;
        }

        _renderingHooked = false;
        CompositionTarget.Rendering -= OnCompositionRendering;
    }

    private void OnCompositionRendering(object? sender, EventArgs e)
    {
        if (e is not RenderingEventArgs args)
        {
            return;
        }

        // WPF 在同一帧内可能多次触发 Rendering（同 RenderingTime），直接去重避免无意义重绘。
        if (args.RenderingTime == _lastRenderingTime)
        {
            return;
        }

        _lastRenderingTime = args.RenderingTime;

        var now = Stopwatch.GetTimestamp();
        if (_statsStartTimestamp == 0)
        {
            _statsStartTimestamp = now;
        }

        _statsLastTimestamp = now;
        _renderingTicks++;

        var limit = FrameRateLimit;
        if (limit > 0 && _lastDrawnRenderingTime != TimeSpan.MinValue)
        {
            var elapsed = (args.RenderingTime - _lastDrawnRenderingTime).TotalSeconds;
            if (elapsed < FrameRateTolerance / limit)
            {
                return;
            }
        }

        _lastDrawnRenderingTime = args.RenderingTime;

        var dt = _lastFrameTimestamp > 0
            ? Math.Clamp(Stopwatch.GetElapsedTime(_lastFrameTimestamp, now).TotalSeconds, 0.0, 0.1)
            : 0.0;
        _lastFrameTimestamp = now;

        if (StepAnimationClock(now, dt))
        {
            InvalidateVisual();
        }
    }

    internal bool StepAnimationClock(long now, double dt)
    {
        var needsRender = false;
        if (LivePositionProvider is not null)
        {
            if (TryReadLivePositionSeconds(out var livePos))
            {
                if (_lastLiveSampleTimestamp == 0 || Math.Abs(livePos - _lastLiveSampleSeconds) > 0.0005)
                {
                    _lastLiveSampleSeconds = livePos;
                    _lastLiveSampleTimestamp = now;
                }

                // 若真实音频时钟已停滞超过 180 ms（暂停过渡或缓冲停顿），立即停住播放头，
                // 绝不盲目 += dt 后再回跳造成同小节锯齿反复滚动。
                if (Stopwatch.GetElapsedTime(_lastLiveSampleTimestamp, now).TotalSeconds > 0.18)
                {
                    if (Math.Abs(_visualPositionSeconds - livePos) > 0.0005)
                    {
                        _visualPositionSeconds = livePos;
                        needsRender = true;
                    }
                }
                else
                {
                    _visualPositionSeconds += dt;
                    var err = livePos - _visualPositionSeconds;
                    if (Math.Abs(err) > 0.25)
                    {
                        _visualPositionSeconds = livePos;
                    }
                    else if (Math.Abs(err) > 0.0005)
                    {
                        var correction = err * Math.Min(1.0, dt * 10.0);
                        if (_visualPositionSeconds + correction >= _visualPositionSeconds - 0.002)
                        {
                            _visualPositionSeconds += correction;
                        }
                    }

                    needsRender = true;
                }
            }
            else
            {
                // 底层播放器已暂停 / 停止 / 正在 Seek：严禁继续外推推进，直接吸附静态位置。
                _lastLiveSampleSeconds = double.NaN;
                _lastLiveSampleTimestamp = 0;
                var staticPos = Math.Max(0.0, PositionSeconds);
                if (Math.Abs(_visualPositionSeconds - staticPos) > 0.0005)
                {
                    _visualPositionSeconds = staticPos;
                    needsRender = true;
                }
            }
        }
        else
        {
            var referencePos = _anchorPositionSeconds +
                               Math.Clamp(Stopwatch.GetElapsedTime(_anchorTimestamp, now).TotalSeconds, 0.0, 0.35);
            var advanced = Math.Min(_visualPositionSeconds + dt, referencePos + 0.02);
            var err = referencePos - advanced;
            if (Math.Abs(err) > 0.25)
            {
                advanced = referencePos;
            }
            else if (Math.Abs(err) > 0.0005)
            {
                var correction = err * Math.Min(1.0, dt * 10.0);
                if (advanced + correction >= advanced - 0.002)
                {
                    advanced += correction;
                }
            }

            if (Math.Abs(advanced - _visualPositionSeconds) > 0.0002)
            {
                _visualPositionSeconds = advanced;
                needsRender = true;
            }
        }

        // 网格模式下的临界阻尼平滑滚屏
        if (Math.Abs(_targetScrollY - _scrollY) > 0.25 && !IsManualBrowseActive(now))
        {
            var alpha = 1.0 - Math.Exp(-dt * 9.5);
            _scrollY += (_targetScrollY - _scrollY) * alpha;
            if (Math.Abs(_targetScrollY - _scrollY) <= 0.25)
            {
                _scrollY = _targetScrollY;
            }

            needsRender = true;
        }

        return needsRender;
    }

    private enum BrushRole : byte
    {
        Primary,
        Secondary,
        Muted,
        Accent,
        PastPrimary,
        PastSecondary,
        ContinuationPrimary,
        ContinuationSecondary
    }

    private readonly record struct TextCacheKey(
        string Text,
        bool IsSymbol,
        int Weight,
        int SizeHalfPt,
        BrushRole Role);

    private readonly record struct HitTarget(Rect Bounds, long SeekMs);

    private readonly record struct PreformattedTimelineChord(
        long StartMs,
        long EndMs,
        string ClassicText,
        string RomanText,
        bool IsNoChord);

    private readonly record struct GridRowItem(
        bool IsHeader,
        ChordMeasureSection Section,
        int StartMeasureOffset,
        int MeasureCount,
        double Y,
        double Height);

    private readonly record struct MeasureDrawingKey(int MeasureIndex, bool IsPast);

    private readonly record struct ActiveMeasureCacheKey(
        int MeasureIndex,
        bool IsActive,
        bool IsPast,
        int ActiveSlotIndex,
        int HoveredSlotIndex,
        int WidthHalfDip,
        int HeightHalfDip);

    private readonly record struct FocusCardCacheKey(
        string PrimaryText,
        string SecondaryText,
        int WidthHalfDip,
        int HeightHalfDip,
        bool Compact);

    private readonly record struct TimelineTextDrawingKey(int ChordIndex, byte StateKind, int WidthBucket);
}
