using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using EchoGarage.App.Services;
using EchoGarage.App.ViewModels;
using EchoGarage.App.Views;
using EchoGarage.Core.Abstractions;
using EchoGarage.Core.Models;
using EchoGarage.Core.Services;

namespace EchoGarage.App;

/// <summary>
/// Developer-only visual diagnostics used by the hidden command line switches
/// (--screenshot / --screenshot-all). Keeps UI verification possible on high-DPI
/// machines where external screen capture is unreliable.
/// </summary>
internal static class Diagnostics
{
    public static async Task CaptureAllAsync(AppHost host, MainWindow main, string directory)
    {
        Directory.CreateDirectory(directory);
        var vm = main.ViewModel;
        LogTrackMenuItems(host, main);

        // 捕获「正在播放」页（含 BPM 测量按钮与标签卡片 BPM 栏）及 BPM 浮层
        var prevNowPlaying = vm.IsNowPlayingPageActive;
        vm.IsNowPlayingPageActive = true;
        await main.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        await Task.Delay(500);
        SaveWindowVisual(main, Path.Combine(directory, "page-now-playing.png"));

        // 捕获「正在播放」页和弦进行可视化（ADR-039：演示数据，含斜杠低音与转调，不修改用户设置）
        var prevVizKind = vm.Settings.Visualization.NowPlayingKind;
        vm.Settings.Visualization.NowPlayingKind = NowPlayingVisualizerKind.Chords;
        vm.RefreshVisualizer();
        if (vm.HasCurrentTrack && !vm.IsChordEngineInstalled)
        {
            await main.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            await Task.Delay(250);
            SaveWindowVisual(main, Path.Combine(directory, "page-now-playing-chords-notinstalled.png"));
        }

        vm.ApplyDiagnosticChordState(CreateDemoChordDisplayState());
        await main.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        await Task.Delay(350);
        SaveWindowVisual(main, Path.Combine(directory, "page-now-playing-chords.png"));
        vm.Settings.Visualization.NowPlayingKind = prevVizKind;
        vm.RefreshVisualizer();

        if (vm.HasCurrentTrack)
        {
            main.OpenBpmPopupForDiagnostics();
            await main.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            await Task.Delay(350);
            if (main.NowPlayingBpmPopup.Child is FrameworkElement popupContent &&
                popupContent.ActualWidth > 0 && popupContent.ActualHeight > 0)
            {
                SaveElementVisual(popupContent, Path.Combine(directory, "popup-bpm.png"));
            }

            main.NowPlayingBpmPopup.IsOpen = false;
        }

        if (!prevNowPlaying)
        {
            vm.IsNowPlayingPageActive = false;
            await main.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        }

        await CaptureWindowAsync(new TextInputWindow("新建播放列表", "播放列表名称", "新播放列表"), directory, "dialog-input.png", main, host.Logger);

        var firstTrack = vm.Tracks.FirstOrDefault()?.Track;
        if (firstTrack is not null)
        {
            AudioTagData tags;
            try
            {
                tags = host.TagService.Read(host.Media.ResolvePlayablePath(firstTrack.Path));
            }
            catch
            {
                tags = new AudioTagData("样例", "艺术家", "专辑", "艺术家", "作曲家", "流派", string.Empty, 2024, 1, 1,
                    180000, 320, 44100, 2, "FLAC", null, null);
            }

            await CaptureWindowAsync(
                new TagPropertiesWindow([firstTrack], [tags], host.Settings.Current.TagNormalizationRules, host.TagSuggestions),
                directory,
                "dialog-tags.png",
                main,
                host.Logger);

            var multiTracks = vm.Tracks.Take(3).Select(r => r.Track).ToList();
            if (multiTracks.Count > 1)
            {
                var multiTags = new List<AudioTagData>();
                foreach (var track in multiTracks)
                {
                    try
                    {
                        multiTags.Add(host.TagService.Read(host.Media.ResolvePlayablePath(track.Path)));
                    }
                    catch
                    {
                        multiTags.Add(tags);
                    }
                }

                await CaptureWindowAsync(
                    new TagPropertiesWindow(multiTracks, multiTags, host.Settings.Current.TagNormalizationRules, host.TagSuggestions),
                    directory,
                    "dialog-tags-multi.png",
                    main,
                    host.Logger);
            }
        }

        await CaptureWindowAsync(new SmartPlaylistWindow("智能播放列表", new SmartPlaylistDefinition
        {
            MatchMode = SmartMatchMode.Any,
            Rules =
            [
                new SmartRule { Field = "artist", Operator = "contains", Value = "测试" },
                new SmartRule { Field = "durationSeconds", Operator = "greaterThan", Value = "10" }
            ]
        }), directory, "dialog-smart.png", main, host.Logger);

        await CaptureWindowAsync(new ColumnsWindow(vm.CurrentLayout, vm.Presets.ToList()), directory, "dialog-columns.png", main, host.Logger);
        await CaptureWindowAsync(
            new SearchWindow(new SearchQuery("Demo Artist", [SearchField.Composer, SearchField.Artist])),
            directory,
            "dialog-search.png",
            main,
            host.Logger);
        await CaptureWindowAsync(new FieldGuideWindow(), directory, "dialog-field-guide.png", main, host.Logger);
        await CaptureWindowAsync(new SettingsWindow(host, vm), directory, "dialog-settings.png", main, host.Logger);
        var settingsPlaybackWindow = new SettingsWindow(host, vm);
        settingsPlaybackWindow.SelectPage("Playback");
        await CaptureWindowAsync(settingsPlaybackWindow, directory, "dialog-settings-playback.png", main, host.Logger);
        var settingsPlaybackChordsWindow = new SettingsWindow(host, vm);
        settingsPlaybackChordsWindow.OpenChordSettingsSection();
        await CaptureWindowAsync(settingsPlaybackChordsWindow, directory, "dialog-settings-playback-chords.png", main, host.Logger);
        var settingsFilesWindow = new SettingsWindow(host, vm);
        settingsFilesWindow.SelectPage("Files");
        await CaptureWindowAsync(settingsFilesWindow, directory, "dialog-settings-files.png", main, host.Logger);
        var settingsAboutWindow = new SettingsWindow(host, vm);
        settingsAboutWindow.SelectPage("About");
        await CaptureWindowAsync(settingsAboutWindow, directory, "dialog-settings-about.png", main, host.Logger);
        var dialogs = new DialogService(main, host);

        // 响度计算 / 调整（ADR-028）：实例化窗口即可验证 XAML 解析与布局，
        // 调整窗口会自动开始分析，截图后会关闭（取消分析）。
        var scanRows = vm.Tracks
            .Where(row => !MediaPath.IsCuePath(row.Track.Path))
            .Take(3)
            .Select(row => new LoudnessScanRowViewModel(row.Track))
            .ToList();
        if (scanRows.Count > 0)
        {
            await CaptureWindowAsync(new LoudnessScanWindow(scanRows), directory, "dialog-loudness-scan.png", main, host.Logger);
        }

        var adjustmentTrack = vm.Tracks
            .Select(row => row.Track)
            .FirstOrDefault(track => !MediaPath.IsCuePath(track.Path) && host.Media.Exists(track.Path));
        if (adjustmentTrack is not null)
        {
            var adjustWindow = new LoudnessAdjustWindow(host, dialogs, adjustmentTrack);
            await CaptureWindowAsync(
                adjustWindow,
                directory,
                "dialog-loudness-adjust.png",
                main,
                host.Logger,
                delayMs: 7000);
        }

        await CaptureWindowAsync(
            new ConversionSettingsWindow(host.Settings.Current.ConversionPresets, dialogs),
            directory,
            "dialog-conversion-settings.png",
            main,
            host.Logger);
        await CaptureWindowAsync(new ConversionConflictWindow(3), directory, "dialog-conversion-conflict.png", main, host.Logger);
        await CaptureWindowAsync(new FileAssociationWindow(host), directory, "dialog-associations.png", main, host.Logger);
        await CaptureWindowAsync(new PlaylistPickerWindow(
            [new Playlist { Id = 2, Name = "测试播放列表" }, new Playlist { Id = 3, Name = "另一个列表" }],
            "添加到播放列表"), directory, "dialog-picker.png", main, host.Logger);

        host.Logger.Info($"Diagnostic screenshots written to {directory}.");
    }

    /// <summary>确认歌曲右键菜单包含 ADR-028 新增的响度计算 / 调整项（菜单打开逻辑见 MainWindow）。</summary>
    private static void LogTrackMenuItems(AppHost host, MainWindow main)
    {
        if (main.TryFindResource("TrackMenu") is not ContextMenu menu)
        {
            host.Logger.Warn("Diagnostics: TrackMenu resource not found.");
            return;
        }

        var headers = menu.Items.OfType<MenuItem>()
            .Select(item => item.Header as string)
            .Where(header => !string.IsNullOrWhiteSpace(header))
            .ToList();
        host.Logger.Info("Diagnostics: track menu items = " + string.Join(" | ", headers));

        foreach (var required in new[] { "响度计算…", "响度调整…" })
        {
            if (!headers.Contains(required))
            {
                host.Logger.Warn($"Diagnostics: track menu item missing = {required}");
            }
        }
    }

    private static async Task CaptureWindowAsync(
        Window window,
        string directory,
        string fileName,
        Window owner,
        IAppLogger logger,
        int delayMs = 450)
    {
        try
        {
            window.Owner = owner;
            window.WindowStartupLocation = WindowStartupLocation.CenterOwner;
            window.ShowInTaskbar = false;
            window.Show();
            await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            await Task.Delay(delayMs);
            SaveWindowVisual(window, Path.Combine(directory, fileName));
        }
        catch (Exception ex)
        {
            logger.Error($"Diagnostics capture failed for {fileName}", ex);
        }
        finally
        {
            window.Close();
        }
    }

    internal static (int PixelWidth, int PixelHeight) SaveWindowVisual(Window window, string path)
    {
        var root = VisualTreeHelper.GetChildrenCount(window) > 0
            ? VisualTreeHelper.GetChild(window, 0) as FrameworkElement
            : null;
        var target = root ?? (window.Content as FrameworkElement) ?? window;
        return SaveElementVisual(target, path, window.Background);
    }

    internal static (int PixelWidth, int PixelHeight) SaveElementVisual(
        FrameworkElement element,
        string path,
        Brush? fallbackBackground = null)
    {
        var dipW = element.ActualWidth > 0 ? element.ActualWidth : element.RenderSize.Width;
        var dipH = element.ActualHeight > 0 ? element.ActualHeight : element.RenderSize.Height;
        var dpi = VisualTreeHelper.GetDpi(element);
        var dpiX = dpi.DpiScaleX > 0 ? dpi.PixelsPerInchX : 96.0;
        var dpiY = dpi.DpiScaleY > 0 ? dpi.PixelsPerInchY : 96.0;
        var scaleX = dpiX / 96.0;
        var scaleY = dpiY / 96.0;
        var pixelW = Math.Max(1, (int)Math.Ceiling(dipW * scaleX));
        var pixelH = Math.Max(1, (int)Math.Ceiling(dipH * scaleY));

        var spectrumViews = CollectSpectrumViews(element);
        foreach (var view in spectrumViews)
        {
            view.BeginInlineSnapshotRender();
        }

        RenderTargetBitmap bitmap;
        try
        {
            var dv = new DrawingVisual();
            using (var dc = dv.RenderOpen())
            {
                var rect = new Rect(0, 0, Math.Max(1, dipW), Math.Max(1, dipH));
                if (fallbackBackground is not null)
                {
                    dc.DrawRectangle(fallbackBackground, null, rect);
                }

                var brush = new VisualBrush(element)
                {
                    Stretch = Stretch.None,
                    AlignmentX = AlignmentX.Left,
                    AlignmentY = AlignmentY.Top,
                };
                dc.DrawRectangle(brush, null, rect);
            }

            bitmap = new RenderTargetBitmap(pixelW, pixelH, dpiX, dpiY, PixelFormats.Pbgra32);
            bitmap.Render(dv);
        }
        finally
        {
            foreach (var view in spectrumViews)
            {
                view.EndInlineSnapshotRender();
            }
        }

        var parent = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(parent))
        {
            Directory.CreateDirectory(parent);
        }

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(path);
        encoder.Save(stream);
        return (pixelW, pixelH);
    }

    private static List<Views.Controls.SpectrumView> CollectSpectrumViews(DependencyObject root)
    {
        var list = new List<Views.Controls.SpectrumView>();
        Visit(root, list);
        return list;

        static void Visit(DependencyObject node, List<Views.Controls.SpectrumView> results)
        {
            if (node is Views.Controls.SpectrumView view && view.IsVisible)
            {
                results.Add(view);
                return;
            }

            var count = VisualTreeHelper.GetChildrenCount(node);
            for (var i = 0; i < count; i++)
            {
                Visit(VisualTreeHelper.GetChild(node, i), results);
            }
        }
    }

    /// <summary>生成一组包含弱起、段落对齐（前奏/主歌/副歌）、快拍经过和弦、跨小节延续、斜杠低音转位与升半音转调的演示和弦状态（供 --chords 与 --screenshot-all 验证）。</summary>
    internal static ChordDisplayState CreateDemoChordDisplayState()
    {
        // 每小节 1600 ms（150 BPM，4/4 拍），曲首 600 ms 弱起
        const long pickup = 600;
        const long bar = 1600;
        static long T(int barIdx, double beatOffset = 0) => pickup + barIdx * bar + (long)Math.Round(beatOffset * (bar / 4.0));

        var chords = new List<ChordEvent>
        {
            // 弱起
            new(0, pickup, "N"),
            // 前奏 · Intro（4 小节：Bars 1-4，A Minor / C 基准）
            new(T(0, 0), T(0, 2), "F:maj7"),
            new(T(0, 2), T(1, 0), "G:maj"),
            new(T(1, 0), T(1, 2), "E:min7"),
            new(T(1, 2), T(2, 0), "A:min7"),
            new(T(2, 0), T(2, 2), "D:min7"),
            new(T(2, 2), T(3, 0), "F:maj/2"),
            new(T(3, 0), T(3, 2), "C:maj7"),
            new(T(3, 2), T(4, 0), "E:7/3"),
            // 主歌 · Verse（6 小节：Bars 5-10，含延续和弦与快拍经过和弦）
            new(T(4, 0), T(5, 1), "A:min7"), // 跨至 Bar 6 第 1 拍（展示 (Am7) 延续括号）
            new(T(5, 1), T(5, 2), "G:maj/5"),
            new(T(5, 2), T(6, 0), "E:7/3"),
            new(T(6, 0), T(6, 2), "F:maj6"),
            new(T(6, 2), T(7, 0), "C:maj(9)/3"),
            new(T(7, 0), T(7, 2), "D:min7"),
            new(T(7, 2), T(8, 0), "G:sus4(b7)"),
            new(T(8, 0), T(8, 2), "F#:hdim7"),
            new(T(8, 2), T(9, 0), "E:7/3"),
            new(T(9, 0), T(9, 2), "A:min/b7"),
            new(T(9, 2), T(10, 0), "G#:dim7"),
            // 副歌 · Chorus（8 小节：Bars 11-18，升半音转调至 D♭ Major (+1)）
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
}
