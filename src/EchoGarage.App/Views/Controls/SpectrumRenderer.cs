using System.Globalization;
using System.Windows;
using System.Windows.Media;
using EchoGarage.Core.Models;
using EchoGarage.Core.Services;

namespace EchoGarage.App.Views.Controls;

/// <summary>
/// 纯值类型的频谱颜色样式：从主 UI 线程的主题 <see cref="Brush"/> 提取，
/// 避免把带线程亲和性的 <see cref="Brush"/> 实例直接传到独立可视化渲染线程。
/// </summary>
internal readonly record struct SpectrumRenderStyle(
    Color? BarBottom,
    Color? BarTop,
    Color? Peak,
    Color? Graticule,
    Color? Label)
{
    public static SpectrumRenderStyle FromBrushes(
        Brush? barBottom,
        Brush? barTop,
        Brush? peak,
        Brush? graticule,
        Brush? label) => new(
            ExtractColor(barBottom),
            ExtractColor(barTop),
            ExtractColor(peak),
            ExtractColor(graticule),
            ExtractColor(label));

    private static Color? ExtractColor(Brush? brush) => brush switch
    {
        SolidColorBrush solid => solid.Color,
        null => null,
        _ => Colors.Transparent
    };
}

/// <summary>主 UI 线程推送到可视化渲染线程的不可变配置快照。</summary>
internal readonly record struct SpectrumRenderSnapshot(
    double Width,
    double Height,
    double Dpi,
    bool IsActive,
    Core.Abstractions.ISpectrumSource? Source,
    SpectrumOptions? Options,
    int FrameRateLimit,
    SpectrumRenderStyle Style);

/// <summary>
/// 无线程亲和性的分段频谱绘制器：缓存静态刻度层与渐变刷，负责把单帧数据绘制到任意
/// <see cref="DrawingContext"/>（既供独立 STA 渲染线程的 <c>DrawingVisual</c> 使用，
/// 也供 <c>Diagnostics</c> 截屏时的主线程同步快照使用）。
/// </summary>
internal sealed class SpectrumRenderer
{
    private static readonly Typeface LabelTypeface = new(
        SystemFonts.MessageFontFamily,
        FontStyles.Normal,
        FontWeights.Normal,
        FontStretches.Normal);

    private const double MinimumWidthForDbLabels = 200;
    private const double MinimumWidthForFrequencyLabels = 220;
    private const double DbLabelColumnWidth = 26;
    private const double FrequencyLabelHeight = 14;
    private const double LabelGap = 5;
    private const double PlotTopInset = 3;

    private double _dpi = 1;
    private double _staticWidth;
    private double _staticHeight;
    private double _staticDpi;
    private SpectrumOptions? _staticOptions;
    private SpectrumRenderStyle _staticStyle;
    private bool _staticValid;

    private Rect _plot;
    private Geometry? _gridGeometry;
    private Pen? _gridPen;
    private LinearGradientBrush? _barFill;
    private Brush? _peakBrush;
    private List<(FormattedText Text, Point Origin)> _labels = [];

    public void Invalidate() => _staticValid = false;

    public void Render(
        DrawingContext dc,
        double width,
        double height,
        double dpi,
        SpectrumOptions? options,
        SpectrumRenderStyle style,
        SpectrumFrame? frame)
    {
        if (width <= 0 || height <= 0)
        {
            return;
        }

        EnsureStaticLayer(width, height, dpi, options, style);

        if (_gridPen is { } gridPen && _gridGeometry is not null)
        {
            dc.DrawGeometry(null, gridPen, _gridGeometry);
        }

        foreach (var (text, origin) in _labels)
        {
            dc.DrawText(text, origin);
        }

        if (frame is null || frame.BandCount == 0 || _plot.Width <= 0 || _plot.Height <= 0)
        {
            return;
        }

        DrawBars(dc, frame);
        DrawPeaks(dc, options, frame);
    }

    private void DrawBars(DrawingContext dc, SpectrumFrame frame)
    {
        if (_barFill is null)
        {
            return;
        }

        var levels = frame.Levels;
        var bandCount = levels.Length;
        var bandWidth = _plot.Width / bandCount;
        if (bandWidth <= 0)
        {
            return;
        }

        // 检查是否有至少一根大于 0.75px 的可绘制柱体；全静音时跳过 StreamGeometry 与 PushClip 分配。
        var hasDrawableBar = false;
        for (var i = 0; i < bandCount; i++)
        {
            var level = levels[i];
            if (double.IsFinite(level) && level > 0 && Math.Min(1.0, level) * _plot.Height >= 0.75)
            {
                hasDrawableBar = true;
                break;
            }
        }

        if (!hasDrawableBar)
        {
            return;
        }

        var gap = ComputeBandGap(bandWidth);

        var geometry = new StreamGeometry();
        using (var context = geometry.Open())
        {
            for (var i = 0; i < bandCount; i++)
            {
                var level = levels[i];
                if (!double.IsFinite(level) || level <= 0)
                {
                    continue;
                }

                var barHeight = Math.Min(1.0, level) * _plot.Height;
                if (barHeight < 0.75)
                {
                    continue;
                }

                var left = Snap(_plot.Left + i * bandWidth + gap / 2);
                var right = Snap(_plot.Left + (i + 1) * bandWidth - gap / 2);
                if (right - left < 1 / _dpi)
                {
                    right = left + 1 / _dpi;
                }

                var top = Snap(_plot.Bottom - barHeight);
                var bottom = Snap(_plot.Bottom);

                context.BeginFigure(new Point(left, top), isFilled: true, isClosed: true);
                context.LineTo(new Point(right, top), isStroked: false, isSmoothJoin: false);
                context.LineTo(new Point(right, bottom), isStroked: false, isSmoothJoin: false);
                context.LineTo(new Point(left, bottom), isStroked: false, isSmoothJoin: false);
            }
        }

        geometry.Freeze();

        // 竖直渐变按「整个绘图区」映射，短柱只露下端深色，高柱爬到顶端亮色。
        dc.PushClip(geometry);
        dc.DrawRectangle(_barFill, null, _plot);
        dc.Pop();
    }

    private void DrawPeaks(DrawingContext dc, SpectrumOptions? options, SpectrumFrame frame)
    {
        if (_peakBrush is null)
        {
            return;
        }

        var resolvedOptions = options ?? SpectrumOptions.Default;
        if (!resolvedOptions.ShowPeaks)
        {
            return;
        }

        var levels = frame.Levels;
        var peaks = frame.Peaks;
        var bandCount = levels.Length;
        var hasDrawablePeak = false;
        for (var i = 0; i < bandCount && i < peaks.Length; i++)
        {
            var peak = peaks[i];
            if (double.IsFinite(peak) && peak > 0)
            {
                hasDrawablePeak = true;
                break;
            }
        }

        if (!hasDrawablePeak)
        {
            return;
        }

        var bandWidth = _plot.Width / bandCount;
        var gap = ComputeBandGap(bandWidth);
        var height = 1 / _dpi;

        var geometry = new StreamGeometry();
        using (var context = geometry.Open())
        {
            for (var i = 0; i < bandCount && i < peaks.Length; i++)
            {
                var peak = peaks[i];
                if (!double.IsFinite(peak) || peak <= 0)
                {
                    continue;
                }

                var left = Snap(_plot.Left + i * bandWidth + gap / 2);
                var right = Snap(_plot.Left + (i + 1) * bandWidth - gap / 2);
                if (right - left < 1 / _dpi)
                {
                    right = left + 1 / _dpi;
                }

                var top = Snap(_plot.Bottom - Math.Min(1.0, peak) * _plot.Height);
                context.BeginFigure(new Point(left, top), isFilled: true, isClosed: true);
                context.LineTo(new Point(right, top), isStroked: false, isSmoothJoin: false);
                context.LineTo(new Point(right, top + height), isStroked: false, isSmoothJoin: false);
                context.LineTo(new Point(left, top + height), isStroked: false, isSmoothJoin: false);
            }
        }

        geometry.Freeze();
        dc.DrawGeometry(_peakBrush, null, geometry);
    }

    private void EnsureStaticLayer(
        double width,
        double height,
        double dpi,
        SpectrumOptions? rawOptions,
        SpectrumRenderStyle style)
    {
        var resolvedDpi = dpi <= 0 ? 1 : dpi;
        var options = rawOptions ?? SpectrumOptions.Default;
        if (_staticValid
            && Math.Abs(_staticWidth - width) < 0.01
            && Math.Abs(_staticHeight - height) < 0.01
            && Math.Abs(_staticDpi - resolvedDpi) < 0.001
            && ReferenceEquals(_staticOptions, options)
            && _staticStyle == style)
        {
            return;
        }

        _dpi = resolvedDpi;
        _staticWidth = width;
        _staticHeight = height;
        _staticDpi = resolvedDpi;
        _staticOptions = options;
        _staticStyle = style;
        _staticValid = true;

        if (style.Graticule is { } gridColor)
        {
            var gridBrush = new SolidColorBrush(gridColor);
            gridBrush.Freeze();
            var pen = new Pen(gridBrush, 1 / Math.Max(_dpi, 0.01));
            pen.Freeze();
            _gridPen = pen;
        }
        else
        {
            _gridPen = null;
        }

        if (style.Peak is { } peakColor)
        {
            var peakBrush = new SolidColorBrush(peakColor);
            peakBrush.Freeze();
            _peakBrush = peakBrush;
        }
        else
        {
            _peakBrush = null;
        }

        if (style.BarBottom is { } bottomColor && style.BarTop is { } topColor)
        {
            var fill = new LinearGradientBrush
            {
                MappingMode = BrushMappingMode.RelativeToBoundingBox,
                StartPoint = new Point(0, 1),
                EndPoint = new Point(0, 0),
            };
            fill.GradientStops.Add(new GradientStop(bottomColor, 0));
            fill.GradientStops.Add(new GradientStop(topColor, 1));
            fill.Freeze();
            _barFill = fill;
        }
        else
        {
            _barFill = null;
        }

        var showDbLabels = options.ShowGraticule && width >= MinimumWidthForDbLabels;
        var showFrequencyLabels = options.ShowFrequencyLabels && width >= MinimumWidthForFrequencyLabels;
        var dbColumn = showDbLabels ? DbLabelColumnWidth : 0;
        var labelRow = showFrequencyLabels ? FrequencyLabelHeight : 0;
        _plot = new Rect(0, PlotTopInset, Math.Max(0, width - dbColumn),
            Math.Max(1, height - labelRow - PlotTopInset));

        var labels = new List<(FormattedText, Point)>();
        Brush? labelBrush = null;
        if (style.Label is { } labelColor)
        {
            labelBrush = new SolidColorBrush(labelColor);
            labelBrush.Freeze();
        }

        var lines = new StreamGeometry();
        using (var context = lines.Open())
        {
            if (options.ShowGraticule && _plot.Height > 8 && style.Graticule is not null)
            {
                var floorDb = options.FloorDb;
                var ceilingDb = options.CeilingDb;
                for (var db = ceilingDb; db >= floorDb - 0.5; db -= 10)
                {
                    var y = Snap(_plot.Bottom - SpectrumMath.Normalize(db, floorDb, ceilingDb) * _plot.Height);
                    context.BeginFigure(new Point(_plot.Left, y), isFilled: false, isClosed: false);
                    context.LineTo(new Point(_plot.Right, y), isStroked: true, isSmoothJoin: false);
                }

                if (showDbLabels && labelBrush is not null)
                {
                    for (var db = ceilingDb; db >= floorDb - 0.5; db -= 10)
                    {
                        var y = Snap(_plot.Bottom - SpectrumMath.Normalize(db, floorDb, ceilingDb) * _plot.Height);
                        var formatted = CreateLabel(FormatDbLabel(db), labelBrush);
                        var labelY = Math.Clamp(y - formatted.Height / 2, 0,
                            Math.Max(0, _plot.Bottom - formatted.Height));
                        labels.Add((formatted, new Point(_plot.Right + 3, labelY)));
                    }
                }
            }
        }

        _gridGeometry = lines;
        _gridGeometry.Freeze();

        if (showFrequencyLabels && labelBrush is not null && options.BandEdges.Count > 1)
        {
            var bandWidth = _plot.Width / options.BandCount;
            var baselineY = height - labelRow + 1;
            var lastRight = double.NegativeInfinity;
            for (var i = 0; i < options.BandCount && i < options.BandEdges.Count; i++)
            {
                var formatted = CreateLabel(SpectrumMath.FormatFrequencyLabel(options.BandEdges[i]), labelBrush);
                var x = _plot.Left + i * bandWidth;
                if (x + formatted.Width > width)
                {
                    x = Math.Max(0, width - formatted.Width);
                }

                if (x < lastRight + LabelGap)
                {
                    continue;
                }

                labels.Add((formatted, new Point(x, baselineY)));
                lastRight = x + formatted.Width;
            }
        }

        _labels = labels;
    }

    private double ComputeBandGap(double bandWidth)
    {
        if (bandWidth < 6)
        {
            return 0;
        }

        var gap = Math.Min(2.0, bandWidth * 0.18);
        return Math.Round(gap * _dpi) / _dpi;
    }

    private FormattedText CreateLabel(string text, Brush brush) => new(
        text,
        CultureInfo.InvariantCulture,
        FlowDirection.LeftToRight,
        LabelTypeface,
        9,
        brush,
        _dpi);

    private static string FormatDbLabel(double db)
    {
        var value = (int)Math.Round(db);
        return value == 0 ? "0 dB" : value.ToString(CultureInfo.InvariantCulture);
    }

    private double Snap(double value) => Math.Round(value * _dpi) / _dpi;
}
