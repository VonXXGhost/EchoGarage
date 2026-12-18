using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Xml.Linq;
using EchoGarage.App.Controls;
using EchoGarage.App.Views;
using EchoGarage.App.Views.Controls;
using EchoGarage.Core.Models;

namespace EchoGarage.Tests;

/// <summary>
/// 视图、自定义控件与资源样式审计回归测试：覆盖 CoverGlow Alpha、WaveformSeekBar 测量与几何简化、
/// VisualizerRenderHost FIFO 配置顺序、CrossFadeImage 淡出打断、HotkeyCaptureButton IME 归一化、
/// CoverViewerWindow 原始分辨率解码以及 Controls.xaml 行样式拆分。
/// </summary>
public sealed class ViewsControlsAuditRegressionTests
{
    [Fact]
    public void CoverGlow_SemiTransparentColor_MultipliesAlphaOnlyOnce()
    {
        RunOnStaThread(() =>
        {
            var glow = new CoverGlow
            {
                PrimaryColor = Color.FromArgb(128, 220, 80, 40),
                PrimaryOpacity = 0.5,
                SecondaryColor = Color.FromArgb(100, 40, 120, 220),
                SecondaryOpacity = 0.4,
            };

            glow.ApplyGlow(animate: false);

            var primary = Assert.IsType<RadialGradientBrush>(glow.ActivePrimaryBrush);
            var secondary = Assert.IsType<RadialGradientBrush>(glow.ActiveSecondaryBrush);

            // 128 * 0.5 = 64（旧实现把 color.A / 255 乘了两次，会错误算出 32）。
            var expectedPrimaryCenterAlpha = (byte)Math.Round(0.5 * (128 / 255.0) * 255.0);
            var expectedSecondaryCenterAlpha = (byte)Math.Round(0.4 * (100 / 255.0) * 255.0);

            Assert.Equal(expectedPrimaryCenterAlpha, primary.GradientStops[0].Color.A);
            Assert.Equal(expectedSecondaryCenterAlpha, secondary.GradientStops[0].Color.A);

            // 末尾 stop 保持 RGB 一致且全透明，防止 sRGB 灰黑晕边。
            var primaryOuter = primary.GradientStops[^1].Color;
            Assert.Equal((byte)0, primaryOuter.A);
            Assert.Equal((byte)220, primaryOuter.R);
            Assert.Equal((byte)80, primaryOuter.G);
            Assert.Equal((byte)40, primaryOuter.B);
        });
    }

    [Fact]
    public void WaveformSeekBar_MeasureOverride_InfiniteWidth_ReturnsFiniteSize()
    {
        RunOnStaThread(() =>
        {
            var bar = new WaveformSeekBar();

            bar.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            Assert.True(double.IsFinite(bar.DesiredSize.Width));
            Assert.True(double.IsFinite(bar.DesiredSize.Height));
            Assert.Equal(0, bar.DesiredSize.Width);
            Assert.Equal(28, bar.DesiredSize.Height);

            bar.Measure(new Size(420, 40));
            Assert.Equal(420, bar.DesiredSize.Width);
            Assert.Equal(28, bar.DesiredSize.Height);
        });
    }

    [Fact]
    public void WaveformSeekBar_BuildBand_SimplifiesFlatBottomAndAdjacentDuplicateVertices()
    {
        RunOnStaThread(() =>
        {
            var geometry = new StreamGeometry();
            double[] bottomPx = [20, 20, 20, 20];
            double[] topPx = [10, 10, 5, 5];

            WaveformSeekBar.BuildBand(geometry, columns: 4, bottomPx, topPx, dpiScale: 1.0, flatBottom: true);
            geometry.Freeze();

            Assert.Equal(new Rect(0, 5, 4, 15), geometry.Bounds);

            var path = geometry.GetFlattenedPathGeometry();
            var figure = Assert.Single(path.Figures);
            Assert.True(figure.IsFilled);
            Assert.True(figure.IsClosed);

            // 收集所有顶点（起点 + 各线段顶点），确认无相邻重复顶点且顶点数已大幅精简。
            var points = new List<Point> { figure.StartPoint };
            foreach (var segment in figure.Segments)
            {
                if (segment is PolyLineSegment poly)
                {
                    points.AddRange(poly.Points);
                }
                else if (segment is LineSegment line)
                {
                    points.Add(line.Point);
                }
            }

            // GetFlattenedPathGeometry 对闭合图形会补回起点 (0,20)，因此展开后共 7 点（6 个唯一顶点 + 闭合点）。
            Assert.Equal(figure.StartPoint, points[^1]);
            Assert.Equal(7, points.Count);
            for (var i = 1; i < points.Count; i++)
            {
                Assert.NotEqual(points[i - 1], points[i]);
            }
        });
    }

    [Fact]
    public void VisualizerRenderHost_AttachAndImmediatePostConfig_PreservesFifoOrdering()
    {
        RunOnStaThread(() =>
        {
            try
            {
                var dispatcher = VisualizerRenderHost.EnsureStarted();
                var hostVisual = new HostVisual();
                var initial = new SpectrumRenderSnapshot(
                    Width: 100,
                    Height: 60,
                    Dpi: 1.0,
                    IsActive: false,
                    Source: null,
                    Options: SpectrumOptions.Default,
                    FrameRateLimit: 60,
                    Style: new SpectrumRenderStyle(Colors.Blue, Colors.Cyan, Colors.White, Colors.Gray, Colors.Gray));
                var updated = initial with { Width = 320, Height = 140, FrameRateLimit = 120 };

                var session = SpectrumRenderSession.Attach(dispatcher, hostVisual, initial);
                // 紧接 Attach 立即 PostConfig（旧实现 Attach 用 Render 优先级低于 Normal，会导致此快照被丢弃）。
                session.PostConfig(updated);

                var (initialized, applied) = dispatcher.Invoke(
                    () => (session.IsInitialized, session.CurrentConfig),
                    DispatcherPriority.Normal);

                Assert.True(initialized);
                Assert.Equal(320, applied.Width);
                Assert.Equal(140, applied.Height);
                Assert.Equal(120, applied.FrameRateLimit);

                session.Dispose();
                var stillInitialized = dispatcher.Invoke(() => session.IsInitialized, DispatcherPriority.Normal);
                Assert.False(stillInitialized);

                // 验证 Shutdown + 重新 EnsureStarted 不会出现句柄释放竞态。
                VisualizerRenderHost.Shutdown();
                var restarted = VisualizerRenderHost.EnsureStarted();
                Assert.NotNull(restarted);
                Assert.False(restarted.HasShutdownStarted);
            }
            finally
            {
                VisualizerRenderHost.Shutdown();
            }
        });
    }

    [Fact]
    public void CrossFadeImage_InterruptedFadeOut_ClearsSourceBeforeResettingOpacity()
    {
        RunOnStaThread(() =>
        {
            var imageA = CreateSolidBitmap(4, 4, Colors.Red);
            var imageB = CreateSolidBitmap(4, 4, Colors.Blue);
            var control = new CrossFadeImage();

            // 1. 立即显示封面 A
            control.ApplySourceCore(imageA, animate: false, TimeSpan.Zero);
            Assert.Same(imageA, control.CurrentLayerSource);
            Assert.False(control.IsTransitioning);

            // 2. 开始 200ms 淡出到 null，并在中途打断（FinishTransition）
            control.ApplySourceCore(null, animate: true, TimeSpan.FromMilliseconds(200));
            Assert.True(control.IsTransitioning);

            control.FinishTransition();
            Assert.Null(control.CurrentLayerSource);
            Assert.Null(control.PreviousLayerSource);
            Assert.False(control.IsTransitioning);

            // 3. 再次显示 A → 开始淡出到 null → 中途切到 B，验证 A 不会残留在下层 previous 图层
            control.ApplySourceCore(imageA, animate: false, TimeSpan.Zero);
            control.ApplySourceCore(null, animate: true, TimeSpan.FromMilliseconds(200));
            control.ApplySourceCore(imageB, animate: true, TimeSpan.FromMilliseconds(200));

            Assert.Null(control.PreviousLayerSource);
            Assert.Same(imageB, control.CurrentLayerSource);

            control.FinishTransition();
        });
    }

    [Fact]
    public void HotkeyCaptureButton_DisablesImeAndNormalizesImeAndDeadCharKeys()
    {
        Assert.Equal(Key.Enter, HotkeyCaptureButton.NormalizeKey(Key.System, Key.Enter, Key.None, Key.None));
        Assert.Equal(Key.Space, HotkeyCaptureButton.NormalizeKey(Key.ImeProcessed, Key.None, Key.Space, Key.None));
        Assert.Equal(Key.A, HotkeyCaptureButton.NormalizeKey(Key.DeadCharProcessed, Key.None, Key.None, Key.A));
        Assert.Equal(Key.F5, HotkeyCaptureButton.NormalizeKey(Key.F5, Key.None, Key.None, Key.None));

        RunOnStaThread(() =>
        {
            var button = new HotkeyCaptureButton();
            Assert.False(InputMethod.GetIsInputMethodEnabled(button));
        });
    }

    [Fact]
    public void CoverViewerWindow_DecodeLargeCoverFromStream_NeverUpscalesSmallCoverAndCapsLargeCover()
    {
        RunOnStaThread(() =>
        {
            using var smallPng = CreatePngStream(200, 150);
            var smallDecoded = CoverViewerWindow.DecodeLargeCoverFromStream(smallPng, maxEdge: 1200);
            Assert.Equal(200, smallDecoded.PixelWidth);
            Assert.Equal(150, smallDecoded.PixelHeight);

            using var widePng = CreatePngStream(1600, 800);
            var wideDecoded = CoverViewerWindow.DecodeLargeCoverFromStream(widePng, maxEdge: 1200);
            Assert.Equal(1200, wideDecoded.PixelWidth);
            Assert.Equal(600, wideDecoded.PixelHeight);

            using var tallPng = CreatePngStream(800, 1600);
            var tallDecoded = CoverViewerWindow.DecodeLargeCoverFromStream(tallPng, maxEdge: 1200);
            Assert.Equal(600, tallDecoded.PixelWidth);
            Assert.Equal(1200, tallDecoded.PixelHeight);
        });
    }

    [Fact]
    public void ControlsXaml_TrackGridRowStyleExists_AndImplicitDataGridRowHasNoTrackRowBindings()
    {
        var appDir = FindAppProjectDirectory();
        var controlsDoc = XDocument.Load(Path.Combine(appDir, "Resources", "Controls.xaml"));
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        XNamespace presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";

        var rowStyles = controlsDoc.Root!
            .Elements(presentation + "Style")
            .Where(e => string.Equals(e.Attribute("TargetType")?.Value, "DataGridRow", StringComparison.Ordinal))
            .ToList();

        var implicitRowStyle = Assert.Single(rowStyles, e => e.Attribute(x + "Key") is null);
        var trackRowStyle = Assert.Single(rowStyles, e =>
            string.Equals(e.Attribute(x + "Key")?.Value, "TrackGridRowStyle", StringComparison.Ordinal));

        var implicitXml = implicitRowStyle.ToString();
        Assert.DoesNotContain("RowToolTip", implicitXml, StringComparison.Ordinal);
        Assert.DoesNotContain("IsPlaying", implicitXml, StringComparison.Ordinal);
        Assert.DoesNotContain("IsMissing", implicitXml, StringComparison.Ordinal);

        var trackXml = trackRowStyle.ToString();
        Assert.Contains("RowToolTip", trackXml, StringComparison.Ordinal);
        Assert.Contains("IsPlaying", trackXml, StringComparison.Ordinal);
        Assert.Contains("IsMissing", trackXml, StringComparison.Ordinal);

        var mainWindowDoc = XDocument.Load(Path.Combine(appDir, "Views", "MainWindow.xaml"));
        var trackGrid = mainWindowDoc.Descendants(presentation + "DataGrid")
            .Single(e => string.Equals(e.Attribute(x + "Name")?.Value, "TrackGrid", StringComparison.Ordinal));
        Assert.Equal("{StaticResource TrackGridRowStyle}", trackGrid.Attribute("RowStyle")?.Value);
    }

    private static WriteableBitmap CreateSolidBitmap(int width, int height, Color color)
    {
        var bitmap = new WriteableBitmap(width, height, 96, 96, PixelFormats.Bgra32, null);
        var stride = width * 4;
        var pixels = new byte[stride * height];
        for (var i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = color.B;
            pixels[i + 1] = color.G;
            pixels[i + 2] = color.R;
            pixels[i + 3] = color.A;
        }

        bitmap.WritePixels(new Int32Rect(0, 0, width, height), pixels, stride, 0);
        bitmap.Freeze();
        return bitmap;
    }

    private static MemoryStream CreatePngStream(int width, int height)
    {
        var bitmap = CreateSolidBitmap(width, height, Colors.SteelBlue);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        var stream = new MemoryStream();
        encoder.Save(stream);
        stream.Position = 0;
        return stream;
    }

    private static string FindAppProjectDirectory()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "src", "EchoGarage.App");
            if (Directory.Exists(candidate))
            {
                return candidate;
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("未能从测试目录向上定位 src/EchoGarage.App。");
    }

    private static void RunOnStaThread(Action action)
    {
        ExceptionDispatchInfo? captured = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                captured = ExceptionDispatchInfo.Capture(ex);
            }
            finally
            {
                Dispatcher.CurrentDispatcher.InvokeShutdown();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        captured?.Throw();
    }
}
