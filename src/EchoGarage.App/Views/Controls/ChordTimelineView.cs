using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using EchoGarage.Core.Models;
using EchoGarage.Core.Services;

namespace EchoGarage.App.Views.Controls;

/// <summary>
/// 「正在播放」页和弦进行可视化控件（ADR-039）：
/// 左侧当前和弦焦点区（经典音名 + 关系大调罗马数字双行 + 剩余时长进度条），
/// 右侧横向同步滚动和弦时间轴（真实小节线、转调竖标、过去/当前/未来预览、点击任意块跳转试听）。
/// 所有颜色均通过 <c>Controls.xaml</c> 绑定主题令牌，零硬编码字面颜色；
/// 暂停、隐藏或窗口最小化时自动挂起渲染循环，静止期零唤醒。
/// </summary>
public sealed class ChordTimelineView : FrameworkElement
{
    private const double FrameRateTolerance = 0.95;
    private const double PixelsPerSecond = 76.0;
    private const double PlayheadAnchorRatio = 0.24;

    public static readonly DependencyProperty ChordStateProperty = DependencyProperty.Register(
        nameof(ChordState), typeof(ChordDisplayState), typeof(ChordTimelineView),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, OnStateOrDisplayChanged));

    public static readonly DependencyProperty DisplaySettingsProperty = DependencyProperty.Register(
        nameof(DisplaySettings), typeof(ChordDisplaySettings), typeof(ChordTimelineView),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, OnStateOrDisplayChanged));

    public static readonly DependencyProperty PositionSecondsProperty = DependencyProperty.Register(
        nameof(PositionSeconds), typeof(double), typeof(ChordTimelineView),
        new FrameworkPropertyMetadata(0.0, OnPositionSecondsChanged));

    public static readonly DependencyProperty IsPlayingProperty = DependencyProperty.Register(
        nameof(IsPlaying), typeof(bool), typeof(ChordTimelineView),
        new FrameworkPropertyMetadata(false, OnIsPlayingChanged));

    public static readonly DependencyProperty FrameRateLimitProperty = DependencyProperty.Register(
        nameof(FrameRateLimit), typeof(int), typeof(ChordTimelineView),
        new FrameworkPropertyMetadata(0, OnFrameRateLimitChanged));

    public static readonly DependencyProperty SurfaceBrushProperty = DependencyProperty.Register(
        nameof(SurfaceBrush), typeof(Brush), typeof(ChordTimelineView),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty AltSurfaceBrushProperty = DependencyProperty.Register(
        nameof(AltSurfaceBrush), typeof(Brush), typeof(ChordTimelineView),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty AccentBrushProperty = DependencyProperty.Register(
        nameof(AccentBrush), typeof(Brush), typeof(ChordTimelineView),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty AccentSoftBrushProperty = DependencyProperty.Register(
        nameof(AccentSoftBrush), typeof(Brush), typeof(ChordTimelineView),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty TextPrimaryBrushProperty = DependencyProperty.Register(
        nameof(TextPrimaryBrush), typeof(Brush), typeof(ChordTimelineView),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty TextSecondaryBrushProperty = DependencyProperty.Register(
        nameof(TextSecondaryBrush), typeof(Brush), typeof(ChordTimelineView),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty TextMutedBrushProperty = DependencyProperty.Register(
        nameof(TextMutedBrush), typeof(Brush), typeof(ChordTimelineView),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty BorderBrushProperty = DependencyProperty.Register(
        nameof(BorderBrush), typeof(Brush), typeof(ChordTimelineView),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty BarlineBrushProperty = DependencyProperty.Register(
        nameof(BarlineBrush), typeof(Brush), typeof(ChordTimelineView),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty PlayheadBrushProperty = DependencyProperty.Register(
        nameof(PlayheadBrush), typeof(Brush), typeof(ChordTimelineView),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty HoverBrushProperty = DependencyProperty.Register(
        nameof(HoverBrush), typeof(Brush), typeof(ChordTimelineView),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty DisplayFontFamilyProperty = DependencyProperty.Register(
        nameof(DisplayFontFamily), typeof(FontFamily), typeof(ChordTimelineView),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    private static readonly FontFamily ChordSymbolFontFamily =
        new("Segoe UI, Segoe UI Symbol, Microsoft YaHei UI");

    private readonly List<(Rect Bounds, long StartMs)> _hitTargets = [];
    private double _anchorPositionSeconds;
    private long _anchorTimestamp;
    private double _visualPositionSeconds;
    private TimeSpan _lastRenderTick = TimeSpan.MinValue;
    private bool _renderingHooked;
    private Window? _hostWindow;
    private int _hoveredHitIndex = -1;
    private double _dpi = 1.0;

    /// <summary>用户点击时间轴上的某个和弦块时触发，参数为目标跳转秒数。</summary>
    public event EventHandler<double>? SeekRequested;

    public ChordTimelineView()
    {
        ClipToBounds = true;
        SnapsToDevicePixels = true;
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

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        _dpi = Math.Max(1.0, newDpi.PixelsPerDip);
        InvalidateVisual();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var pt = e.GetPosition(this);
        var found = -1;
        for (var i = 0; i < _hitTargets.Count; i++)
        {
            if (_hitTargets[i].Bounds.Contains(pt))
            {
                found = i;
                break;
            }
        }

        if (found != _hoveredHitIndex)
        {
            _hoveredHitIndex = found;
            Cursor = found >= 0 ? Cursors.Hand : Cursors.Arrow;
            InvalidateVisual();
        }
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        if (_hoveredHitIndex >= 0)
        {
            _hoveredHitIndex = -1;
            Cursor = Cursors.Arrow;
            InvalidateVisual();
        }
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        var pt = e.GetPosition(this);
        for (var i = 0; i < _hitTargets.Count; i++)
        {
            if (_hitTargets[i].Bounds.Contains(pt))
            {
                SeekRequested?.Invoke(this, _hitTargets[i].StartMs / 1000.0);
                e.Handled = true;
                return;
            }
        }
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        _hitTargets.Clear();

        var width = ActualWidth;
        var height = ActualHeight;
        if (width < 20 || height < 20)
        {
            return;
        }

        var state = ChordState;
        if (state is null || !state.HasAnalysis || state.Chords.Count == 0)
        {
            return;
        }

        var display = DisplaySettings ?? new ChordDisplaySettings();
        var uiFontFamily = DisplayFontFamily ?? SystemFonts.MessageFontFamily;
        var symbolFontFamily = ChordSymbolFontFamily;
        var posSeconds = Math.Max(0.0, _visualPositionSeconds);
        var posMs = (long)Math.Round(posSeconds * 1000.0);

        var snapshot = ChordTimelineQuery.QueryAt(state, posMs, display);
        var compact = height < 84 || width < 360;
        var focusWidth = compact ? Math.Clamp(width * 0.25, 92, 132) : Math.Clamp(width * 0.22, 132, 182);
        var gap = compact ? 8.0 : 12.0;

        var focusRect = new Rect(0, 0, focusWidth, height);
        var timelineRect = new Rect(focusWidth + gap, 0, Math.Max(0, width - focusWidth - gap), height);

        DrawFocusCard(dc, focusRect, snapshot, display, uiFontFamily, symbolFontFamily, compact);
        if (timelineRect.Width > 40)
        {
            DrawTimeline(dc, timelineRect, state, display, symbolFontFamily, posSeconds, posMs, snapshot.ActiveChordIndex, compact);
        }
    }

    private void DrawFocusCard(
        DrawingContext dc,
        Rect rect,
        ChordPlaybackSnapshot snapshot,
        ChordDisplaySettings display,
        FontFamily uiFontFamily,
        FontFamily fontFamily,
        bool compact)
    {
        var bg = AltSurfaceBrush ?? Brushes.Transparent;
        var border = BorderBrush ?? Brushes.Transparent;
        var accent = AccentBrush ?? TextPrimaryBrush ?? Brushes.Gray;
        var primaryBrush = TextPrimaryBrush ?? Brushes.Black;
        var mutedBrush = TextMutedBrush ?? Brushes.Gray;

        var borderPen = new Pen(border, 1.0);
        borderPen.Freeze();
        dc.DrawRoundedRectangle(bg, borderPen, rect, 8, 8);

        // 左侧细强调竖条
        var accentBar = new Rect(rect.Left + 1, rect.Top + 8, 3, Math.Max(4, rect.Height - 16));
        dc.DrawRoundedRectangle(accent, null, accentBar, 1.5, 1.5);

        var (primaryText, secondaryText) = display.PrimaryLine == ChordPrimaryLine.RomanFirst
            ? (snapshot.RomanText, snapshot.ClassicText)
            : (snapshot.ClassicText, snapshot.RomanText);

        var innerLeft = rect.Left + 12;
        var innerWidth = Math.Max(20, rect.Width - 20);

        if (compact)
        {
            var pSize = FitFontSize(primaryText, fontFamily, FontWeights.Bold, 18, 12, innerWidth);
            var sSize = FitFontSize(secondaryText, fontFamily, FontWeights.SemiBold, 11.5, 9.5, innerWidth);
            var pf = CreateText(primaryText, fontFamily, FontWeights.Bold, pSize, primaryBrush);
            var sf = CreateText(secondaryText, fontFamily, FontWeights.SemiBold, sSize, accent);
            var totalH = pf.Height + sf.Height + 1;
            var startY = rect.Top + Math.Max(2, (rect.Height - totalH - 6) * 0.5);
            dc.DrawText(pf, new Point(innerLeft, startY));
            dc.DrawText(sf, new Point(innerLeft, startY + pf.Height + 1));
        }
        else
        {
            var caption = CreateText("当前和弦", uiFontFamily, FontWeights.Normal, 10.5, mutedBrush);
            dc.DrawText(caption, new Point(innerLeft, rect.Top + 8));

            var pSize = FitFontSize(primaryText, fontFamily, FontWeights.Bold, 26, 14, innerWidth);
            var sSize = FitFontSize(secondaryText, fontFamily, FontWeights.SemiBold, 14.5, 10.5, innerWidth);
            var pf = CreateText(primaryText, fontFamily, FontWeights.Bold, pSize, primaryBrush);
            var sf = CreateText(secondaryText, fontFamily, FontWeights.SemiBold, sSize, accent);

            var contentTop = rect.Top + 24;
            var contentBottom = rect.Bottom - 14;
            var totalH = pf.Height + sf.Height + 2;
            var startY = contentTop + Math.Max(0, (contentBottom - contentTop - totalH) * 0.45);
            dc.DrawText(pf, new Point(innerLeft, startY));
            dc.DrawText(sf, new Point(innerLeft, startY + pf.Height + 2));
        }

        // 底部当前和弦剩余进度条
        var trackRect = new Rect(innerLeft, rect.Bottom - 8, innerWidth, 3);
        dc.DrawRoundedRectangle(border, null, trackRect, 1.5, 1.5);
        if (snapshot.ActiveChordProgress > 0.005)
        {
            var fillRect = new Rect(trackRect.Left, trackRect.Top, trackRect.Width * snapshot.ActiveChordProgress, trackRect.Height);
            dc.DrawRoundedRectangle(accent, null, fillRect, 1.5, 1.5);
        }
    }

    private void DrawTimeline(
        DrawingContext dc,
        Rect rect,
        ChordDisplayState state,
        ChordDisplaySettings display,
        FontFamily fontFamily,
        double posSeconds,
        long posMs,
        int activeChordIndex,
        bool compact)
    {
        dc.PushClip(new RectangleGeometry(rect, 8, 8));
        try
        {
            var borderBrush = BorderBrush ?? Brushes.Transparent;
            var accentBrush = AccentBrush ?? TextPrimaryBrush ?? Brushes.Gray;
            var accentSoftBrush = AccentSoftBrush ?? AltSurfaceBrush ?? Brushes.Transparent;
            var altSurfaceBrush = AltSurfaceBrush ?? Brushes.Transparent;
            var primaryBrush = TextPrimaryBrush ?? Brushes.Black;
            var secondaryBrush = TextSecondaryBrush ?? Brushes.Gray;
            var mutedBrush = TextMutedBrush ?? Brushes.Gray;
            var barlineBrush = BarlineBrush ?? borderBrush;
            var playheadBrush = PlayheadBrush ?? accentBrush;
            var hoverBrush = HoverBrush ?? accentSoftBrush;

            var playheadX = rect.Left + rect.Width * PlayheadAnchorRatio;
            var windowStartSec = posSeconds - (playheadX - rect.Left) / PixelsPerSecond;
            var windowEndSec = posSeconds + (rect.Right - playheadX) / PixelsPerSecond;
            var windowStartMs = (long)Math.Floor(windowStartSec * 1000.0) - 500;
            var windowEndMs = (long)Math.Ceiling(windowEndSec * 1000.0) + 500;

            var hasModHeader = !compact && string.IsNullOrWhiteSpace(state.ManualKeyOverride) &&
                               ChordTimelineQuery.CountModulations(state.KeySegments, state.ManualKeyOverride) > 0;
            var laneTop = rect.Top + (hasModHeader ? 20 : compact ? 2 : 6);
            var laneHeight = Math.Max(26, rect.Bottom - laneTop - (compact ? 2 : 6));

            // 1. 真实小节线（Downbeats）
            if (state.Downbeats.Count > 0)
            {
                var barPen = new Pen(barlineBrush, 1.0);
                barPen.Freeze();
                foreach (var db in state.Downbeats)
                {
                    if (db.TimeMs < windowStartMs) continue;
                    if (db.TimeMs > windowEndMs) break;
                    var x = SnapX(playheadX + (db.TimeMs / 1000.0 - posSeconds) * PixelsPerSecond);
                    if (x >= rect.Left && x <= rect.Right)
                    {
                        dc.DrawLine(barPen, new Point(x, laneTop - 2), new Point(x, laneTop + laneHeight + 2));
                    }
                }
            }

            // 2. 可见时间窗内的和弦块（带过去/当前/未来层次与点击跳转区域）
            var (firstIdx, lastIdxExcl) = ChordTimelineQuery.FindVisibleChordRange(state.Chords, windowStartMs, windowEndMs);
            var normalPen = new Pen(borderBrush, 1.0);
            normalPen.Freeze();
            var activePen = new Pen(accentBrush, 1.5);
            activePen.Freeze();

            for (var i = firstIdx; i < lastIdxExcl; i++)
            {
                var ev = state.Chords[i];
                var rawLeft = playheadX + (ev.StartMs / 1000.0 - posSeconds) * PixelsPerSecond;
                var rawRight = playheadX + (ev.EndMs / 1000.0 - posSeconds) * PixelsPerSecond;
                var blockLeft = rawLeft + 2;
                var blockRight = rawRight - 2;
                var blockW = blockRight - blockLeft;
                if (blockW < 4 || blockRight < rect.Left || blockLeft > rect.Right)
                {
                    continue;
                }

                var blockRect = new Rect(blockLeft, laneTop, blockW, laneHeight);
                var hitIndex = _hitTargets.Count;
                _hitTargets.Add((Rect.Intersect(blockRect, rect), ev.StartMs));

                var isActive = i == activeChordIndex;
                var isPast = ev.EndMs <= posMs;
                var isHovered = hitIndex == _hoveredHitIndex;

                var fill = isActive
                    ? accentSoftBrush
                    : isHovered
                        ? hoverBrush
                        : altSurfaceBrush;
                var pen = isActive ? activePen : normalPen;

                dc.PushOpacity(isPast && !isHovered ? 0.56 : 1.0);
                dc.DrawRoundedRectangle(fill, pen, blockRect, 6, 6);

                if (blockW >= 22)
                {
                    var midMs = ev.StartMs + (ev.EndMs - ev.StartMs) / 2;
                    var segKey = ChordTimelineQuery.ResolveKeyAt(state.KeySegments, state.ManualKeyOverride, midMs);
                    var parsed = ChordSymbolParser.Parse(ev.Symbol);
                    var classic = ChordClassicFormatter.Format(parsed, segKey, display.Simplified);
                    var roman = ChordRomanNumeralFormatter.Format(parsed, segKey, display.RomanStyle, display.Simplified);
                    var (pText, sText) = display.PrimaryLine == ChordPrimaryLine.RomanFirst
                        ? (roman, classic)
                        : (classic, roman);

                    var textPadX = blockW >= 46 ? 8.0 : 4.0;
                    // 若长和弦块左边界已滑出可视区，让文字顺滑钉在可视左边缘内侧（保持当前长和弦始终可读）。
                    var visibleLeft = Math.Max(blockRect.Left + textPadX, rect.Left + 8);
                    var maxTextW = Math.Max(10, blockRect.Right - visibleLeft - textPadX);

                    dc.PushClip(new RectangleGeometry(blockRect, 6, 6));
                    var pBrush = isPast ? mutedBrush : primaryBrush;
                    var sBrush = isActive ? accentBrush : (isPast ? mutedBrush : secondaryBrush);

                    var pMaxFont = compact ? 13.0 : 16.0;
                    var sMaxFont = compact ? 10.0 : 12.0;
                    var pFontSize = FitFontSize(pText, fontFamily, isActive ? FontWeights.Bold : FontWeights.SemiBold, pMaxFont, 10.0, maxTextW);
                    var pf = CreateText(pText, fontFamily, isActive ? FontWeights.Bold : FontWeights.SemiBold, pFontSize, pBrush);

                    if (laneHeight >= 44 && blockW >= 32)
                    {
                        var sFontSize = FitFontSize(sText, fontFamily, FontWeights.Medium, sMaxFont, 9.0, maxTextW);
                        var sf = CreateText(sText, fontFamily, FontWeights.Medium, sFontSize, sBrush);
                        var totalH = pf.Height + sf.Height + 1;
                        var textY = blockRect.Top + Math.Max(2, (blockRect.Height - totalH) * 0.5);
                        dc.DrawText(pf, new Point(visibleLeft, textY));
                        dc.DrawText(sf, new Point(visibleLeft, textY + pf.Height + 1));
                    }
                    else
                    {
                        var textY = blockRect.Top + Math.Max(1, (blockRect.Height - pf.Height) * 0.5);
                        dc.DrawText(pf, new Point(visibleLeft, textY));
                    }

                    dc.Pop();
                }

                dc.Pop();
            }

            // 3. 转调竖线与顶标（仅自动调性且存在转调时展示）
            if (hasModHeader && state.KeySegments.Count >= 2)
            {
                var modPen = new Pen(accentBrush, 1.2) { DashStyle = DashStyles.Dash };
                modPen.Freeze();
                ParsedKey? prevKey = ChordKeyHelper.TryParse(state.KeySegments[0].Key);
                for (var i = 1; i < state.KeySegments.Count; i++)
                {
                    var seg = state.KeySegments[i];
                    var currKey = ChordKeyHelper.TryParse(seg.Key);
                    if (currKey is null) continue;
                    if (prevKey is not null &&
                        !string.Equals(prevKey.CanonicalName, currKey.CanonicalName, StringComparison.OrdinalIgnoreCase) &&
                        seg.StartMs >= windowStartMs && seg.StartMs <= windowEndMs)
                    {
                        var mx = SnapX(playheadX + (seg.StartMs / 1000.0 - posSeconds) * PixelsPerSecond);
                        if (mx >= rect.Left && mx <= rect.Right)
                        {
                            dc.DrawLine(modPen, new Point(mx, rect.Top + 14), new Point(mx, rect.Bottom));
                            var badgeText = "↗ " + ChordKeyHelper.FormatModulationBadge(prevKey, currKey);
                            var ft = CreateText(badgeText, fontFamily, FontWeights.SemiBold, 10.0, accentBrush);
                            var pillRect = new Rect(mx + 3, rect.Top + 1, ft.Width + 10, ft.Height + 3);
                            dc.DrawRoundedRectangle(accentSoftBrush, normalPen, pillRect, 4, 4);
                            dc.DrawText(ft, new Point(pillRect.Left + 5, pillRect.Top + 1.5));
                        }
                    }

                    prevKey = currKey;
                }
            }

            // 4. 播放头竖线（固定于左侧 24% 锚点）
            var px = SnapX(playheadX);
            var headPen = new Pen(playheadBrush, 2.0);
            headPen.Freeze();
            dc.DrawLine(headPen, new Point(px, laneTop - 3), new Point(px, laneTop + laneHeight + 3));
        }
        finally
        {
            dc.Pop();
        }
    }

    private FormattedText CreateText(string text, FontFamily family, FontWeight weight, double size, Brush brush) =>
        new(
            text,
            CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight,
            new Typeface(family, FontStyles.Normal, weight, FontStretches.Normal),
            size,
            brush,
            _dpi);

    private double FitFontSize(string text, FontFamily family, FontWeight weight, double maxSize, double minSize, double maxWidth)
    {
        if (string.IsNullOrEmpty(text) || maxWidth <= 0)
        {
            return minSize;
        }

        var ft = CreateText(text, family, weight, maxSize, Brushes.Black);
        if (ft.Width <= maxWidth)
        {
            return maxSize;
        }

        var scaled = maxSize * (maxWidth / Math.Max(1.0, ft.Width));
        return Math.Clamp(scaled, minSize, maxSize);
    }

    private double SnapX(double x) => Math.Round(x * _dpi) / _dpi;

    private static void OnStateOrDisplayChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var view = (ChordTimelineView)d;
        view.UpdateRenderHook();
        view.InvalidateVisual();
    }

    private static void OnPositionSecondsChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var view = (ChordTimelineView)d;
        var incoming = Math.Max(0.0, (double)e.NewValue);
        view._anchorPositionSeconds = incoming;
        view._anchorTimestamp = Stopwatch.GetTimestamp();

        // 暂停时或发生明显跳转（> 0.35s）时立刻吸附到真实位置，避免回弹。
        if (!view.IsPlaying || Math.Abs(incoming - view._visualPositionSeconds) > 0.35)
        {
            view._visualPositionSeconds = incoming;
            view.InvalidateVisual();
        }
    }

    private static void OnIsPlayingChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var view = (ChordTimelineView)d;
        view._anchorPositionSeconds = view.PositionSeconds;
        view._anchorTimestamp = Stopwatch.GetTimestamp();
        view._visualPositionSeconds = view.PositionSeconds;
        view.UpdateRenderHook();
        view.InvalidateVisual();
    }

    private static void OnFrameRateLimitChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        ((ChordTimelineView)d)._lastRenderTick = TimeSpan.MinValue;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _dpi = Math.Max(1.0, VisualTreeHelper.GetDpi(this).PixelsPerDip);
        _hostWindow = Window.GetWindow(this);
        if (_hostWindow is not null)
        {
            _hostWindow.StateChanged += OnHostWindowStateChanged;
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

        UnhookRendering();
    }

    private void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        UpdateRenderHook();
        if (IsVisible)
        {
            _visualPositionSeconds = PositionSeconds;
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
        _lastRenderTick = TimeSpan.MinValue;
        _anchorPositionSeconds = PositionSeconds;
        _anchorTimestamp = Stopwatch.GetTimestamp();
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

        var limit = FrameRateLimit;
        if (limit > 0 && _lastRenderTick != TimeSpan.MinValue)
        {
            var elapsed = (args.RenderingTime - _lastRenderTick).TotalSeconds;
            if (elapsed < FrameRateTolerance / limit)
            {
                return;
            }
        }

        _lastRenderTick = args.RenderingTime;

        var sinceAnchor = Stopwatch.GetElapsedTime(_anchorTimestamp).TotalSeconds;
        // 外推上限 0.35 秒，防止暂停/缓冲欠载瞬间时间轴继续向前跑飞。
        var extrapolated = _anchorPositionSeconds + Math.Clamp(sinceAnchor, 0.0, 0.35);
        if (Math.Abs(extrapolated - _visualPositionSeconds) >= 0.004)
        {
            _visualPositionSeconds = extrapolated;
            InvalidateVisual();
        }
    }
}
