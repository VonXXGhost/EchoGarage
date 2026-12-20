using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using EchoGarage.App.Views.Controls;
using EchoGarage.Core.Models;

namespace EchoGarage.Tests;

/// <summary>
/// <see cref="ChordTimelineView"/> 离屏矢量渲染回归与 144 Hz 帧率预算基准测试：
/// 通过 WPF <see cref="VisualTreeHelper.GetDrawing"/> 直接校验控件 <c>OnRender</c> 输出的完整
/// <see cref="DrawingGroup"/>（几何与字形，不依赖 DWM/GPU 会话，在无头 CI / 断开远程桌面下 100% 稳定），
/// 覆盖五套主题、多行小节网格、单行滚动时间轴与 240 帧稳态绘制耗时。
/// </summary>
public sealed class ChordTimelineViewTests
{
    [Fact]
    public void MeasureGridAndTimeline_RenderCleanlyAcrossAllFiveThemes_AndMeetHighFpsBudget()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                RunOffscreenRenderSuite();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (failure is not null)
        {
            throw new Exception("ChordTimelineView STA render test failed.", failure);
        }
    }

    [Fact]
    public void MeasureGrid_AllowsFreeVerticalScrollingWhenPaused_AndSupportsScrollbarDrag()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                RunPausedScrollAndScrollbarSuite();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (failure is not null)
        {
            throw new Exception("ChordTimelineView paused scroll test failed.", failure);
        }
    }

    private static void RunPausedScrollAndScrollbarSuite()
    {
        var theme = LoadThemeDictionary("PureStudioTheme.xaml");
        var state = CreateRichDemoState();
        var settings = new ChordDisplaySettings
        {
            LayoutMode = ChordLayoutMode.MeasureGrid,
            PrimaryLine = ChordPrimaryLine.ClassicFirst,
            RomanStyle = ChordRomanStyle.JapaneseUppercase,
            Simplified = false
        };

        // 选一个高度受限的视口（200 DIP），保证存在显著可滚动距离（MaxScrollOffsetY > 150）
        const double width = 1100.0;
        const double height = 200.0;
        var view = RenderAndInspect(theme, state, settings, positionSeconds: 18.0, width, height, out var initialDrawing);
        Assert.NotNull(initialDrawing);
        Assert.False(view.IsPlaying);
        Assert.True(view.MaxScrollOffsetY > 150.0, $"Expected scrollable content, got maxScroll={view.MaxScrollOffsetY:F1}");

        // 1. 验证全区域透明命中底板存在（无小节卡片间隙或空白区域命中盲区）
        Assert.NotNull(VisualTreeHelper.HitTest(view, new Point(width * 0.5, 4.0)));
        Assert.NotNull(VisualTreeHelper.HitTest(view, new Point(width - 3.0, height * 0.5)));

        // 初始暂停在副歌段（18.0s），应自动滚到中后部
        var initialScroll = view.CurrentScrollOffsetY;
        Assert.True(initialScroll > 60.0, $"Expected initial scroll > 60, got {initialScroll:F1}");

        // 2. 暂停态向上滚轮浏览至曲首，且重绘后保持不弹回
        for (var i = 0; i < 6; i++)
        {
            Assert.True(view.TryScrollByWheelDelta(+120));
        }

        view.UpdateLayout();
        Assert.True(view.IsManualBrowsing);
        Assert.True(view.CurrentScrollOffsetY < initialScroll - 60.0,
            $"Expected scrolled up from {initialScroll:F1}, got {view.CurrentScrollOffsetY:F1}");
        var browsedTop = view.CurrentScrollOffsetY;

        // 模拟暂停态微小位置抖动（<=0.25s）与显示偏好切换（精简/完整）：不得打断用户的自由浏览
        view.PositionSeconds = 18.05;
        view.UpdateLayout();
        Assert.Equal(browsedTop, view.CurrentScrollOffsetY, precision: 2);
        Assert.True(view.IsManualBrowsing);

        view.DisplaySettings = new ChordDisplaySettings
        {
            LayoutMode = ChordLayoutMode.MeasureGrid,
            PrimaryLine = ChordPrimaryLine.RomanFirst,
            Simplified = true
        };
        view.UpdateLayout();
        Assert.Equal(browsedTop, view.CurrentScrollOffsetY, precision: 2);

        // 3. 暂停态应渲染「回到当前」胶囊，点击 / 调用 ReturnToCurrentPosition 后回到暂停小节
        var browsedDrawing = VisualTreeHelper.GetDrawing(view);
        Assert.NotNull(browsedDrawing);
        var browsedStats = CollectDrawingStats(browsedDrawing!);
        Assert.Contains(browsedStats.Texts, t => t == "回到当前");

        view.ReturnToCurrentPosition();
        view.UpdateLayout();
        Assert.False(view.IsManualBrowsing);
        Assert.InRange(view.CurrentScrollOffsetY, initialScroll - 2.0, initialScroll + 2.0);

        // 4. 交互式右侧滚动条拖拽：在暂停态可直达顶部与底部
        Assert.True(view.TryBeginScrollbarDragAt(new Point(width - 5.0, height - 10.0)));
        view.UpdateScrollbarDragY(height - 4.0);
        view.EndScrollbarDrag();
        view.UpdateLayout();
        Assert.True(view.IsManualBrowsing);
        Assert.InRange(view.CurrentScrollOffsetY, view.MaxScrollOffsetY - 8.0, view.MaxScrollOffsetY + 0.1);

        Assert.True(view.TryBeginScrollbarDragAt(new Point(width - 5.0, 8.0)));
        view.UpdateScrollbarDragY(4.0);
        view.EndScrollbarDrag();
        view.UpdateLayout();
        Assert.True(view.IsManualBrowsing);
        Assert.InRange(view.CurrentScrollOffsetY, 0.0, 8.0);

        // 5. 暂停态发生明确 Seek 跳转（> 0.25s）：解除手动浏览并跟随新小节
        view.PositionSeconds = 22.0;
        view.UpdateLayout();
        Assert.False(view.IsManualBrowsing);
        Assert.True(view.CurrentScrollOffsetY > 60.0);

        // 6. 播放中手动滚动后按下暂停：保留浏览位置，不弹回；再恢复播放后解除暂停态固定
        view.IsPlaying = true;
        Assert.True(view.TryScrollByWheelDelta(+240));
        view.UpdateLayout();
        var playingBrowsed = view.CurrentScrollOffsetY;
        Assert.True(view.IsManualBrowsing);

        view.IsPlaying = false;
        view.UpdateLayout();
        Assert.True(view.IsManualBrowsing);
        Assert.Equal(playingBrowsed, view.CurrentScrollOffsetY, precision: 2);

        view.IsPlaying = true;
        view.UpdateLayout();
        Assert.False(view.IsManualBrowsing);

        // 7. 底层播放器已暂停（LivePositionProvider 返回 NaN）但 IsPlaying 尚未翻回时：
        // 播放头必须稳停在 PositionSeconds，不得 += dt 后再回跳造成同小节锯齿往复滚动。
        view.PositionSeconds = 12.5;
        view.LivePositionProvider = () => double.NaN;
        view.IsPlaying = true;
        view.UpdateLayout();
        var baseTs = Stopwatch.GetTimestamp();
        for (var f = 1; f <= 40; f++)
        {
            var ts = baseTs + (long)(f * 0.016 * Stopwatch.Frequency);
            view.StepAnimationClock(ts, 0.016);
            Assert.Equal(12.5, view.VisualPositionSeconds, precision: 3);
        }

        // 若真实时钟停滞超过 180ms（如缓冲/暂停过渡），播放头也不得继续往前漂移后再回弹。
        view.LivePositionProvider = () => 12.5;
        var stallStart = baseTs + (long)(1.0 * Stopwatch.Frequency);
        for (var f = 0; f < 30; f++)
        {
            var ts = stallStart + (long)(f * 0.016 * Stopwatch.Frequency);
            view.StepAnimationClock(ts, 0.016);
        }

        Assert.Equal(12.5, view.VisualPositionSeconds, precision: 3);
    }

    private static void RunOffscreenRenderSuite()
    {
        var dumpDir = Environment.GetEnvironmentVariable("ECHOGARAGE_DUMP_CHORD_PREVIEWS");
        if (!string.IsNullOrWhiteSpace(dumpDir))
        {
            Directory.CreateDirectory(dumpDir);
        }

        var state = CreateRichDemoState();
        var themes = new[]
        {
            ("PureStudio", "PureStudioTheme.xaml"),
            ("WarmPaper", "WarmPaperTheme.xaml"),
            ("NordicIce", "NordicIceTheme.xaml"),
            ("MidnightVinyl", "MidnightVinylTheme.xaml"),
            ("SlateStudio", "SlateStudioTheme.xaml")
        };

        foreach (var (themeName, themeFile) in themes)
        {
            var dict = LoadThemeDictionary(themeFile);
            var settings = new ChordDisplaySettings
            {
                LayoutMode = ChordLayoutMode.MeasureGrid,
                PrimaryLine = themeName == "SlateStudio" ? ChordPrimaryLine.RomanFirst : ChordPrimaryLine.ClassicFirst,
                RomanStyle = themeName == "SlateStudio" ? ChordRomanStyle.WesternCase : ChordRomanStyle.JapaneseUppercase,
                Simplified = false
            };

            var width = themeName == "WarmPaper" ? 620.0 : 1180.0;
            var height = themeName == "WarmPaper" ? 130.0 : 280.0;
            var posSec = themeName switch
            {
                "PureStudio" => 2.6,     // 前奏第 2 小节，同时展示前奏 + 主歌 + 副歌转调
                "MidnightVinyl" => 17.4, // 副歌升半音转调段，验证自动跟随滚动
                _ => 9.4                 // 主歌段（含延续和弦与 1 拍快换）
            };

            var view = RenderAndInspect(dict, state, settings, posSec, width, height, out var drawing);
            Assert.NotNull(drawing);
            var stats = CollectDrawingStats(drawing!);
            Assert.True(stats.GeometryCount >= 20, $"Theme {themeName} expected >=20 geometries, got {stats.GeometryCount}.");
            Assert.True(stats.GlyphRunCount >= 12, $"Theme {themeName} expected >=12 glyph runs, got {stats.GlyphRunCount}.");
            Assert.True(view.RenderedFrames >= 1);

            // 确认网格中包含关键段落标题与和弦符号
            if (themeName == "PureStudio")
            {
                Assert.Contains(stats.Texts, t => t.Contains("前奏", StringComparison.Ordinal));
                Assert.Contains(stats.Texts, t => t.Contains("主歌", StringComparison.Ordinal));
                Assert.Contains(stats.Texts, t => t.Contains("Am7", StringComparison.Ordinal));
                Assert.Contains(stats.Texts, t => t.Contains("E7/G#", StringComparison.Ordinal));
                Assert.Contains(stats.Texts, t => t.Contains("III7/#V", StringComparison.Ordinal));
            }
            else if (themeName == "MidnightVinyl")
            {
                Assert.Contains(stats.Texts, t => t.Contains("副歌", StringComparison.Ordinal));
                Assert.Contains(stats.Texts, t => t.Contains("+1", StringComparison.Ordinal));
                Assert.Contains(stats.Texts, t => t.Contains("IVmaj7", StringComparison.Ordinal));
            }

            if (!string.IsNullOrWhiteSpace(dumpDir))
            {
                DumpDrawingJson(
                    drawing!,
                    dict["PanelBackgroundBrush"] as Brush ?? Brushes.White,
                    width,
                    height,
                    Path.Combine(dumpDir, $"grid-{themeName.ToLowerInvariant()}.json"));
            }
        }

        // 同时验证单行横向滚动时间轴（含短和弦双显罗马数字）
        var pureDict = LoadThemeDictionary("PureStudioTheme.xaml");
        var timelineSettings = new ChordDisplaySettings
        {
            LayoutMode = ChordLayoutMode.Timeline,
            PrimaryLine = ChordPrimaryLine.ClassicFirst,
            RomanStyle = ChordRomanStyle.JapaneseUppercase,
            Simplified = false
        };
        var timelineView = RenderAndInspect(pureDict, state, timelineSettings, 12.0, 1180.0, 210.0, out var timelineDrawing);
        Assert.NotNull(timelineDrawing);
        var tStats = CollectDrawingStats(timelineDrawing!);
        Assert.True(tStats.GeometryCount >= 12);
        Assert.True(tStats.GlyphRunCount >= 12);
        Assert.Contains(tStats.Texts, t => t.Contains("当前和弦", StringComparison.Ordinal));
        // 1 拍短和弦（Am7 / Dm7 / G / C）必须同时输出罗马数字
        Assert.Contains(tStats.Texts, t => t == "VIm7" || t == "IIm7");
        Assert.True(timelineView.RenderedFrames >= 1);

        if (!string.IsNullOrWhiteSpace(dumpDir))
        {
            DumpDrawingJson(
                timelineDrawing!,
                pureDict["PanelBackgroundBrush"] as Brush ?? Brushes.White,
                1180.0,
                210.0,
                Path.Combine(dumpDir, "timeline-purestudio.json"));
        }

        // 144 Hz 稳态绘制性能基准（240 帧连续位置推进，稳态平均每帧 OnRender 须 < 3.0 ms，零分配热路径通常 < 0.4 ms）
        foreach (var mode in new[] { ChordLayoutMode.MeasureGrid, ChordLayoutMode.Timeline })
        {
            var benchSettings = new ChordDisplaySettings { LayoutMode = mode };
            var (avgMs, maxMs, frames) = BenchmarkSteadyRender(pureDict, state, benchSettings, 1180.0, 260.0, frameCount: 240);
            Assert.True(frames >= 200, $"Expected >=200 benchmarked frames for {mode}, got {frames}.");
            Assert.True(avgMs < 3.0, $"Mode {mode} average OnRender {avgMs:F3} ms exceeded 3.0 ms 144Hz budget (max={maxMs:F3} ms).");
            if (!string.IsNullOrWhiteSpace(dumpDir))
            {
                File.AppendAllText(
                    Path.Combine(dumpDir, "bench.txt"),
                    $"mode={mode} frames={frames} avg={avgMs:F3}ms max={maxMs:F3}ms{Environment.NewLine}");
            }
        }
    }

    private static ChordTimelineView RenderAndInspect(
        ResourceDictionary theme,
        ChordDisplayState state,
        ChordDisplaySettings settings,
        double positionSeconds,
        double width,
        double height,
        out DrawingGroup? drawing)
    {
        var view = CreateStyledView(theme, state, settings, positionSeconds);
        view.Measure(new Size(width, height));
        view.Arrange(new Rect(0, 0, width, height));
        view.UpdateLayout();
        drawing = VisualTreeHelper.GetDrawing(view);
        return view;
    }

    private static (double AvgMs, double MaxMs, long Frames) BenchmarkSteadyRender(
        ResourceDictionary theme,
        ChordDisplayState state,
        ChordDisplaySettings settings,
        double width,
        double height,
        int frameCount)
    {
        var view = CreateStyledView(theme, state, settings, 0.0);
        view.Measure(new Size(width, height));
        view.Arrange(new Rect(0, 0, width, height));
        view.UpdateLayout();

        // 预热 6 帧填充字体与画刷缓存
        for (var w = 0; w < 6; w++)
        {
            view.PositionSeconds = 1.0 + w * 0.02;
            view.UpdateLayout();
        }

        view.ResetRenderStatistics();
        for (var i = 0; i < frameCount; i++)
        {
            view.PositionSeconds = 2.0 + i * (1.0 / 144.0);
            view.UpdateLayout();
        }

        return (view.AverageRenderMilliseconds, view.MaxRenderMilliseconds, view.RenderedFrames);
    }

    private static ChordTimelineView CreateStyledView(
        ResourceDictionary theme,
        ChordDisplayState state,
        ChordDisplaySettings settings,
        double positionSeconds)
    {
        return new ChordTimelineView
        {
            SurfaceBrush = theme["PanelBackgroundBrush"] as Brush,
            AltSurfaceBrush = theme["PanelAltBackgroundBrush"] as Brush,
            AccentBrush = theme["AccentBrush"] as Brush,
            AccentSoftBrush = theme["AccentSoftBrush"] as Brush,
            TextPrimaryBrush = theme["TextPrimaryBrush"] as Brush,
            TextSecondaryBrush = theme["TextSecondaryBrush"] as Brush,
            TextMutedBrush = theme["TextMutedBrush"] as Brush,
            BorderBrush = theme["BorderBrush"] as Brush,
            BarlineBrush = theme["BorderStrongBrush"] as Brush,
            PlayheadBrush = theme["AccentBrush"] as Brush,
            HoverBrush = theme["HoverBrush"] as Brush,
            ChordState = state,
            DisplaySettings = settings,
            PositionSeconds = positionSeconds,
            IsPlaying = false
        };
    }

    private static DrawingStats CollectDrawingStats(Drawing root)
    {
        var geom = 0;
        var glyphs = 0;
        var texts = new List<string>();
        Visit(root, ref geom, ref glyphs, texts);
        return new DrawingStats(geom, glyphs, texts);

        static void Visit(Drawing node, ref int g, ref int gl, List<string> t)
        {
            switch (node)
            {
                case DrawingGroup group:
                    foreach (var child in group.Children)
                    {
                        Visit(child, ref g, ref gl, t);
                    }

                    break;
                case GeometryDrawing:
                    g++;
                    break;
                case GlyphRunDrawing gr when gr.GlyphRun is not null:
                    gl++;
                    if (gr.GlyphRun.Characters is { Count: > 0 } chars)
                    {
                        t.Add(new string(chars.ToArray()));
                    }

                    break;
            }
        }
    }

    private static void DumpDrawingJson(Drawing root, Brush bg, double width, double height, string path)
    {
        var items = new List<object>();
        Visit(root, 0.0, 0.0, items);
        var payload = new
        {
            width,
            height,
            background = FormatBrush(bg),
            items
        };
        File.WriteAllText(path, JsonSerializer.Serialize(payload), Encoding.UTF8);

        static void Visit(Drawing node, double ox, double oy, List<object> acc)
        {
            switch (node)
            {
                case DrawingGroup group:
                    var dx = ox;
                    var dy = oy;
                    if (group.Transform is TranslateTransform tt)
                    {
                        dx += tt.X;
                        dy += tt.Y;
                    }

                    foreach (var child in group.Children)
                    {
                        Visit(child, dx, dy, acc);
                    }

                    break;
                case GeometryDrawing gd:
                    if (gd.Geometry is RectangleGeometry rg)
                    {
                        acc.Add(new
                        {
                            kind = "rect",
                            x = rg.Rect.X + ox,
                            y = rg.Rect.Y + oy,
                            w = rg.Rect.Width,
                            h = rg.Rect.Height,
                            rx = rg.RadiusX,
                            fill = FormatBrush(gd.Brush),
                            stroke = FormatBrush(gd.Pen?.Brush),
                            sw = gd.Pen?.Thickness ?? 0
                        });
                    }
                    else if (gd.Geometry is LineGeometry lg)
                    {
                        acc.Add(new
                        {
                            kind = "line",
                            x1 = lg.StartPoint.X + ox,
                            y1 = lg.StartPoint.Y + oy,
                            x2 = lg.EndPoint.X + ox,
                            y2 = lg.EndPoint.Y + oy,
                            stroke = FormatBrush(gd.Pen?.Brush),
                            sw = gd.Pen?.Thickness ?? 1
                        });
                    }

                    break;
                case GlyphRunDrawing gr when gr.GlyphRun is { Characters.Count: > 0 } run:
                    var box = run.ComputeAlignmentBox();
                    acc.Add(new
                    {
                        kind = "text",
                        text = new string(run.Characters.ToArray()),
                        x = run.BaselineOrigin.X + ox,
                        y = run.BaselineOrigin.Y + oy,
                        top = run.BaselineOrigin.Y + oy + box.Top,
                        w = box.Width,
                        h = box.Height,
                        size = run.FontRenderingEmSize,
                        bold = run.GlyphTypeface.Weight.ToOpenTypeWeight() >= 600,
                        fill = FormatBrush(gr.ForegroundBrush)
                    });
                    break;
            }
        }
    }

    private static string? FormatBrush(Brush? brush)
    {
        if (brush is SolidColorBrush scb)
        {
            var c = scb.Color;
            var a = (byte)Math.Clamp(Math.Round(c.A * scb.Opacity), 0, 255);
            return $"#{a:X2}{c.R:X2}{c.G:X2}{c.B:X2}";
        }

        return null;
    }

    private static ResourceDictionary LoadThemeDictionary(string themeFileName)
    {
        var repoRoot = FindRepoRoot();
        var themePath = Path.Combine(repoRoot, "src", "EchoGarage.App", "Resources", "Themes", themeFileName);
        using var fs = File.OpenRead(themePath);
        return (ResourceDictionary)XamlReader.Load(fs);
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "EchoGarage.sln")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new InvalidOperationException("Cannot locate EchoGarage.sln from test directory.");
    }

    private static ChordDisplayState CreateRichDemoState()
    {
        const long pickup = 600;
        const long bar = 1600;
        static long T(int barIdx, double beatOffset = 0) => pickup + barIdx * bar + (long)Math.Round(beatOffset * (bar / 4.0));

        var chords = new List<ChordEvent>
        {
            new(0, pickup, "N"),
            // 前奏 · Intro（4 小节）
            new(T(0, 0), T(0, 2), "F:maj7"),
            new(T(0, 2), T(1, 0), "G:maj"),
            new(T(1, 0), T(1, 2), "E:min7"),
            new(T(1, 2), T(2, 0), "A:min7"),
            new(T(2, 0), T(2, 2), "D:min7"),
            new(T(2, 2), T(3, 0), "F:maj/2"),
            new(T(3, 0), T(3, 2), "C:maj7"),
            new(T(3, 2), T(4, 0), "E:7/3"),
            // 主歌 · Verse（6 小节，含延续和弦与 1 拍快换）
            new(T(4, 0), T(5, 1), "A:min7"),
            new(T(5, 1), T(5, 2), "G:maj/5"),
            new(T(5, 2), T(6, 0), "E:7/3"),
            new(T(6, 0), T(6, 2), "F:maj6"),
            new(T(6, 2), T(7, 0), "C:maj(9)/3"),
            new(T(7, 0), T(7, 1), "A:min7"),
            new(T(7, 1), T(7, 2), "D:min7"),
            new(T(7, 2), T(7, 3), "G:maj"),
            new(T(7, 3), T(8, 0), "C:maj"),
            new(T(8, 0), T(8, 2), "F#:hdim7"),
            new(T(8, 2), T(9, 0), "E:7/3"),
            new(T(9, 0), T(9, 2), "A:min/b7"),
            new(T(9, 2), T(10, 0), "G#:dim7"),
            // 副歌 · Chorus（8 小节，升半音转调至 D♭ Major）
            new(T(10, 0), T(10, 2), "Gb:maj7"),
            new(T(10, 2), T(11, 0), "Ab:maj/3"),
            new(T(11, 0), T(11, 2), "F:min7"),
            new(T(11, 2), T(12, 0), "Bb:min7"),
            new(T(12, 0), T(12, 2), "Eb:min7"),
            new(T(12, 2), T(13, 0), "Gb:maj/2"),
            new(T(13, 0), T(14, 0), "Db:maj7"),
            new(T(14, 0), T(14, 2), "Gb:maj7"),
            new(T(14, 2), T(15, 0), "Ab:maj"),
            new(T(15, 0), T(15, 2), "F:7/3"),
            new(T(15, 2), T(16, 0), "Bb:min7"),
            new(T(16, 0), T(16, 2), "Eb:min7"),
            new(T(16, 2), T(17, 0), "Ab:7"),
            new(T(17, 0), T(18, 0), "Db:maj7")
        };

        var keys = new List<KeySegment>
        {
            new(0, T(10, 0), "A:minor"),
            new(T(10, 0), T(18, 0), "Db:major")
        };

        var sections = new List<StructureSegment>
        {
            new(0, T(4, 0), "intro"),
            new(T(4, 0), T(10, 0), "verse"),
            new(T(10, 0), T(18, 0), "chorus")
        };

        var downbeats = new List<DownbeatMarker>();
        for (var i = 0; i < 18; i++)
        {
            downbeats.Add(new DownbeatMarker(T(i, 0), 4, 4));
        }

        return new ChordDisplayState(
            HasAnalysis: true,
            IsFromCache: true,
            Chords: chords,
            KeySegments: keys,
            Downbeats: downbeats,
            ManualKeyOverride: null,
            EngineId: "sheetsage2-bf16",
            DeviceDescription: "Demo",
            Sections: sections);
    }

    private sealed record DrawingStats(int GeometryCount, int GlyphRunCount, List<string> Texts);
}
