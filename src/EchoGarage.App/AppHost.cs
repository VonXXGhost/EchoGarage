using System.Diagnostics;
using EchoGarage.App.Services;
using EchoGarage.Core.Abstractions;
using EchoGarage.Core.Models;
using EchoGarage.Core.Services;
using EchoGarage.Infrastructure.Audio;
using EchoGarage.Infrastructure.Caching;
using EchoGarage.Infrastructure.Chords;
using EchoGarage.Infrastructure.Configuration;
using EchoGarage.Infrastructure.Conversion;
using EchoGarage.Infrastructure.Cue;
using EchoGarage.Infrastructure.Data;
using EchoGarage.Infrastructure.Files;
using EchoGarage.Infrastructure.Library;
using EchoGarage.Infrastructure.Logging;
using EchoGarage.Infrastructure.Tagging;
using EchoGarage.Infrastructure.WebTags;
using EchoGarage.Infrastructure.Windows;

namespace EchoGarage.App;

/// <summary>
/// Manual composition root. Keeping wiring in one place makes it obvious what the
/// app depends on and keeps UI code free of infrastructure details.
/// </summary>
public sealed class AppHost : IAsyncDisposable
{
    /// <summary>波形缓存目录名（相对 CacheDirectory，ADR-015 §7.1）。</summary>
    public const string WaveformCacheFolderName = "Waveforms";

    private readonly Stopwatch _lifetime = Stopwatch.StartNew();
    private readonly SpectrumAnalyzer _spectrumAnalyzer;
    private readonly CancellationTokenSource _shutdownCts = new();
    private bool _shutdown;
    private FileWaveformCache? _waveformCacheImpl;
    private FileCoverCache? _coverCacheImpl;
    private readonly WebTagHttpClientFactory _webTagHttpFactory;

    public AppHost(AppPaths? paths = null, bool suppressPlaybackStats = false)
    {
        Paths = paths ?? new AppPaths();
        Paths.EnsureCreated();
        Logger = new FileLogger(Paths);
        NowPlayingGlow = new NowPlayingGlowService(Logger);
        Settings = new JsonSettingsService(Paths, Logger);
        Database = new SqliteDatabase(Paths, Logger);
        LibraryRepository = new SqliteLibraryRepository(Database, Logger);
        CueSheets = new CueSheetRegistry(Logger);
        Media = new MediaResolver(CueSheets);
        TagSuggestions = new TagSuggestionService(LibraryRepository, Logger);
        PlaylistRepository = new SqlitePlaylistRepository(Database, Logger, Media);
        TagService = new TagLibTagService(Logger);
        Converter = new AudioConverter(TagService, Logger, Paths, CueSheets);
        Loudness = new LoudnessAnalyzer(Logger);
        // ADR-034：BPM 缓存与 Beat This! ONNX/DirectML 服务；构造时不加载任何 ONNX/DirectML 原生库。
        BpmCache = new SqliteBpmCache(Database, Logger);
        var bpmModelLocator = new BpmModelLocator(Paths);
        var bpmAnalyzer = new OnnxBeatThisBpmAnalyzer(bpmModelLocator, () => Settings.Current.Bpm, Logger);
        Bpm = new BpmService(bpmAnalyzer, BpmCache, TagService, () => Settings.Current.Bpm, Logger, Media);
        Scanner = new LibraryScanner(LibraryRepository, TagService, Logger, CueSheets);
        Watcher = new LibraryFileWatcher(Logger);
        // 独立按日播放时长统计（按真实渲染音频帧计数，与媒体库缓存及配置导出解耦）。
        PlaybackStats = new JsonPlaybackDurationStatsService(Paths, Logger, suppressRecording: suppressPlaybackStats);
        // 播放可视化数据源（ADR-023）：播放器把解码后的样本喂给它，右栏控件按渲染帧拉取。
        _spectrumAnalyzer = new SpectrumAnalyzer(Logger);
        Player = new WasapiAudioPlayer(Logger, _spectrumAnalyzer, CueSheets, PlaybackStats);
        Player.StateChanged += OnPlayerStateChanged;
        Settings.Changed += OnSettingsChanged;
        // 输出设备热插拔监视（WASAPI 端点通知 + 兜底轮询），供界面自动刷新设备列表。
        DeviceMonitor = new WasapiAudioDeviceMonitor(Logger);
        DeviceMonitor.DevicesChanged += OnDeviceMonitorDevicesChanged;
        Files = new FileOperationService(Logger);
        // 文件关联注册结果需要写日志（哪些格式因注册表项只读而只做了 Capabilities 注册）。
        Associations = new FileAssociationService(logger: Logger);
        SystemMediaControls = new WindowsSmtcService(Logger);

        _webTagHttpFactory = new WebTagHttpClientFactory();
        WebTags = new WebTagService(
            [new AppleMusicWebTagSource(_webTagHttpFactory, Settings, Logger)],
            Settings,
            _webTagHttpFactory,
            Logger);

        // ADR-039 Rev.3：外置高精度和弦分析引擎（Tsumugi-Chords + SheetSage2-Refined）与 SQLite v10 缓存；构造时不启子进程、零启动开销。
        ChordCache = new SqliteChordCache(Database, Logger);
        var chordWorkerLocator = new ChordWorkerLocator();
        SheetSage2WorkerHost? chordWorkerHost = null;
        var chordEngine = new SheetSage2EngineManager(
            Paths,
            chordWorkerLocator,
            () => Settings.Current.ChordEngine,
            () => Settings.Current.Network,
            _webTagHttpFactory,
            Logger,
            beforeUninstallAsync: ct => chordWorkerHost is not null ? chordWorkerHost.UnloadAsync(ct) : Task.CompletedTask);
        chordWorkerHost = new SheetSage2WorkerHost(
            () =>
            {
                var status = chordEngine.GetStatus();
                var script = chordWorkerLocator.ResolveWorkerScript();
                return status.IsInstalled &&
                       !string.IsNullOrEmpty(status.PythonExecutablePath) &&
                       !string.IsNullOrEmpty(script) &&
                       !string.IsNullOrEmpty(status.ModelDirectory)
                    ? (status.PythonExecutablePath, script, status.ModelDirectory)
                    : null;
            },
            () => Settings.Current.ChordEngine.IdleUnloadSeconds,
            Logger);
        ChordWorkerHost = chordWorkerHost;
        ChordEngine = chordEngine;
        var chordAnalyzer = new SheetSage2ChordAnalyzer(Paths, chordWorkerHost, Logger, CueSheets);
        Chords = new ChordService(
            chordAnalyzer,
            ChordCache,
            Logger,
            Media,
            maxCachedEntriesProvider: () => Math.Max(0, Settings.Current.ChordCacheLimitCount));
    }

    public AppPaths Paths { get; }
    public IAppLogger Logger { get; }
    public ISettingsService Settings { get; }
    public SqliteDatabase Database { get; }
    public ILibraryRepository LibraryRepository { get; }
    /// <summary>CUE 单文件专辑的解析缓存（以文件戳失效）。</summary>
    public CueSheetRegistry CueSheets { get; }
    /// <summary>存储路径 → 物理音频文件 / CUE 段。</summary>
    public IMediaResolver Media { get; }
    /// <summary>标签编辑候选项（艺术家/专辑艺术家/作曲家/流派）的缓存入口，媒体库变化后需 Invalidate。</summary>
    public ITagSuggestionService TagSuggestions { get; }
    public IPlaylistRepository PlaylistRepository { get; }
    public ITagService TagService { get; }
    public IAudioConverter Converter { get; }
    /// <summary>EBU R128 / BS.1770 响度测量（ADR-028）；计算与调整共用。</summary>
    public ILoudnessAnalyzer Loudness { get; }
    /// <summary>SQLite track_bpm_cache 持久化缓存（ADR-034）。</summary>
    public IBpmCache BpmCache { get; }
    /// <summary>Beat This! ONNX/DirectML BPM 测量与标签写回服务（ADR-034，按需懒加载）。</summary>
    public IBpmService Bpm { get; }
    /// <summary>SQLite track_chord_cache 持久化缓存（ADR-039，schema v9）。</summary>
    public IChordCache ChordCache { get; }
    /// <summary>外置高精度和弦引擎（Tsumugi-Chords + SheetSage2-Refined）一键镜像安装、验证与卸载管理器（ADR-039 Rev.3）。</summary>
    public IChordEngineManager ChordEngine { get; }
    /// <summary>和弦分析常驻推理子进程宿主（供设置页调整空闲释放策略时即时刷新定时器）。</summary>
    internal SheetSage2WorkerHost ChordWorkerHost { get; }
    /// <summary>「正在播放」页和弦查询、按需分析与手动调性校准服务（ADR-039，仅在显示时触发）。</summary>
    public IChordService Chords { get; }
    public ILibraryScanner Scanner { get; }
    public IFileWatcherService Watcher { get; }
    /// <summary>按本地自然日独立记录的软件真实播放时长统计服务。</summary>
    public IPlaybackDurationStatsService PlaybackStats { get; }
    public IAudioPlayer Player { get; }
    /// <summary>输出设备端点变化监视器（ADR-032）；界面订阅 <c>DevicesChanged</c> 自动刷新列表。</summary>
    public IAudioDeviceMonitor DeviceMonitor { get; }
    /// <summary>右栏「播放可视化」的数据源（ADR-023）；由 MainViewModel 在启动与设置变更时 Apply。</summary>
    public ISpectrumSource Spectrum => _spectrumAnalyzer;
    /// <summary>复制 / 移动 / 删除到回收站（ADR-021）。</summary>
    public IFileOperationService Files { get; }
    /// <summary>Web 搜索标签源服务（ADR-022）；构造时不联网。</summary>
    public IWebTagService WebTags { get; }
    public ICoverCache? Covers { get; private set; }
    public CoverImageService CoverImages { get; private set; } = null!;
    /// <summary>「正在播放」页封面柔光取色（按封面缓存键记忆原始主/次色）。</summary>
    public NowPlayingGlowService NowPlayingGlow { get; }
    public IWaveformService Waveforms { get; private set; } = null!;

    /// <summary>
    /// 波形缓存校验戳：普通文件直接取磁盘 size + mtime；CUE 分轨同时纳入音频文件、.cue 文件与
    /// 分轨起止区间，避免离线修改 .cue（未经过 FileSystemWatcher）后继续命中旧区间的波形缓存。
    /// </summary>
    private WaveformSourceStamp? ResolveWaveformSourceStamp(string path)
    {
        if (MediaPath.IsCuePath(path))
        {
            if (!CueSheets.TryResolve(path, out var resolved) || resolved is null)
            {
                return null;
            }

            var audioInfo = new FileInfo(resolved.AudioPath);
            var cueInfo = new FileInfo(resolved.Sheet.Path);
            if (!audioInfo.Exists || !cueInfo.Exists)
            {
                return null;
            }

            // 混入 CUE 缓存版本盐值，升级后自动淘汰旧版解码器偏移错误产生的 CUE 波形缓存，
            // 同时不影响普通单曲的波形缓存命中。
            const long cueStampSalt = 0x43554533L;
            var combinedLength = audioInfo.Length
                ^ (cueInfo.Length * 31L)
                ^ (resolved.Track.Start.Ticks * 397L)
                ^ (resolved.Duration.Ticks * 17L)
                ^ cueStampSalt;
            var combinedTicks = audioInfo.LastWriteTimeUtc.Ticks
                ^ (cueInfo.LastWriteTimeUtc.Ticks * 31L);
            return new WaveformSourceStamp(combinedLength, combinedTicks);
        }

        var info = new FileInfo(path);
        return info.Exists ? new WaveformSourceStamp(info.Length, info.LastWriteTimeUtc.Ticks) : null;
    }
    public IWaveformCache WaveformCache { get; private set; } = null!;
    public FileAssociationService Associations { get; }
    public ISystemMediaControls SystemMediaControls { get; }

    public AppSettings SettingsSnapshot => Settings.Current;

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await Settings.LoadAsync(cancellationToken);
        PlaybackStats.IsEnabled = Settings.Current.RecordPlaybackDurationStats;
        App.Timeline.Mark("settings-loaded");

        await Database.InitializeAsync(cancellationToken);
        await PlaylistRepository.EnsureDefaultsAsync(cancellationToken);
        App.Timeline.Mark("database-ready");

        var coverCache = new FileCoverCache(Settings.Current.CacheDirectory, Logger)
        {
            LimitMb = Math.Max(0, Settings.Current.CoverCacheLimitMb),
        };
        _coverCacheImpl = coverCache;
        Covers = coverCache;
        CoverImages = new CoverImageService(Covers, Logger);

        var waveformCache = new FileWaveformCache(
            Path.Combine(Settings.Current.CacheDirectory, WaveformCacheFolderName),
            Logger,
            sourceStampResolver: ResolveWaveformSourceStamp)
        {
            LimitMb = Math.Max(0, Settings.Current.WaveformCacheLimitMb),
        };
        _waveformCacheImpl = waveformCache;
        WaveformCache = waveformCache;
        // 350 ms 启动延迟（ADR-015 §6.10 建议 300–500 ms）：切歌瞬间播放器正在解码 / 建缓冲。
        Waveforms = new WaveformService(
            new WaveformAnalyzer(cueSheets: CueSheets),
            waveformCache,
            Logger,
            analysisStartDelay: TimeSpan.FromMilliseconds(350));

        Player.ConfigureOutput(Settings.Current.OutputDeviceId, Settings.Current.OutputMode);
        // 音量按“设备 + 模式”记忆，实际增益 = 对数曲线(显示音量) × 模式上限（ADR-033）；
        // 没有记忆时回落到全局 Volume。
        var startupVolume = OutputVolumeResolver.ResolveDisplayVolume(
            Settings.Current, Settings.Current.OutputDeviceId, Settings.Current.OutputMode);
        var startupCeiling = OutputVolumeResolver.GetCeiling(Settings.Current, Settings.Current.OutputMode);
        var startupGain = OutputVolumeResolver.GetEffectiveGain(startupVolume, startupCeiling);
        Player.Volume = startupGain;
        Logger.Info(
            $"Initial output volume: {Math.Round(startupVolume * 100)}% display (log) × " +
            $"{Math.Round(startupCeiling * 100)}% {Settings.Current.OutputMode} ceiling = gain {startupGain:0.###}.");

        Logger.Info($"Host initialized in {_lifetime.ElapsedMilliseconds} ms. " +
                    $"Config={Paths.ConfigDirectory}, Data={Paths.DataDirectory}, Cache={Covers.CoversDirectory}");
    }

    /// <summary>
    /// Warms FFmpeg, WASAPI and the SQLite connection pool on a background
    /// thread so the first user action (play, seek, playlist switch) feels instant.
    /// </summary>
    public void StartWarmup()
    {
        var token = _shutdownCts.Token;
        if (_shutdown || token.IsCancellationRequested)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            var stopwatch = Stopwatch.StartNew();
            if (token.IsCancellationRequested)
            {
                return;
            }

            try
            {
                DeviceMonitor.Start();
            }
            catch (Exception ex)
            {
                Logger.Warn($"Audio device monitor start failed: {ex.Message}");
            }

            if (token.IsCancellationRequested)
            {
                return;
            }

            try
            {
                AudioConverter.CleanupStaleTempFolders(Paths, Logger);
            }
            catch (Exception ex)
            {
                Logger.Warn($"Stale temp folder cleanup failed: {ex.Message}");
            }

            if (token.IsCancellationRequested)
            {
                return;
            }

            if (Logger is FileLogger fileLogger)
            {
                fileLogger.PruneOldLogs();
            }

            if (token.IsCancellationRequested)
            {
                return;
            }

            try
            {
                Player.Warmup();
            }
            catch (Exception ex)
            {
                Logger.Warn($"Audio warmup failed: {ex.Message}");
            }

            if (token.IsCancellationRequested)
            {
                return;
            }

            try
            {
                await using var connection = await Database.OpenConnectionAsync(token).ConfigureAwait(false);
                await using var command = connection.CreateCommand();
                command.CommandText = "SELECT COUNT(*) FROM tracks;";
                await command.ExecuteScalarAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                Logger.Warn($"Database warmup failed: {ex.Message}");
            }

            if (token.IsCancellationRequested)
            {
                return;
            }

            try
            {
                await PlaybackStats.WarmupAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                Logger.Warn($"Playback duration stats warmup failed: {ex.Message}");
            }

            if (token.IsCancellationRequested)
            {
                return;
            }

            TrimWaveformCache();
            TrimCoverCache();
            TrimChordCache();

            Logger.Info($"Warmup finished in {stopwatch.ElapsedMilliseconds} ms.");
        }, token);
    }

    /// <summary>
    /// Applies the configured waveform cache limit and trims the directory in the
    /// background. Called at startup and whenever the limit changes in settings.
    /// </summary>
    public void TrimWaveformCache()
    {
        var token = _shutdownCts.Token;
        if (_shutdown || token.IsCancellationRequested || _waveformCacheImpl is not { } cache)
        {
            return;
        }

        cache.LimitMb = Math.Max(0, Settings.Current.WaveformCacheLimitMb);
        _ = Task.Run(async () =>
        {
            try
            {
                var removed = await cache.TrimAsync(token).ConfigureAwait(false);
                if (removed > 0)
                {
                    Logger.Info($"Waveform cache trimmed: removed {removed} file(s), limit {cache.LimitMb} MB.");
                }
            }
            catch (OperationCanceledException)
            {
                // Shutdown requested.
            }
            catch (Exception ex)
            {
                Logger.Warn($"Waveform cache trim failed: {ex.Message}");
            }
        }, token);
    }

    /// <summary>
    /// 应用封面缓存上限并在后台裁剪。启动预热与设置里改动上限时各调一次。
    /// </summary>
    public void TrimCoverCache()
    {
        var token = _shutdownCts.Token;
        if (_shutdown || token.IsCancellationRequested || _coverCacheImpl is not { } cache)
        {
            return;
        }

        cache.LimitMb = Math.Max(0, Settings.Current.CoverCacheLimitMb);
        _ = Task.Run(async () =>
        {
            try
            {
                var removed = await cache.TrimAsync(token).ConfigureAwait(false);
                if (removed > 0)
                {
                    Logger.Info($"Cover cache trimmed: removed {removed} file(s), limit {cache.LimitMb} MB.");
                }
            }
            catch (OperationCanceledException)
            {
                // Shutdown requested.
            }
            catch (Exception ex)
            {
                Logger.Warn($"Cover cache trim failed: {ex.Message}");
            }
        }, token);
    }

    /// <summary>
    /// 应用和弦分析缓存曲目数上限并在后台裁剪最久未使用的分析记录（始终保留手动调性校准）。
    /// </summary>
    public void TrimChordCache()
    {
        var token = _shutdownCts.Token;
        var limit = Math.Max(0, Settings.Current.ChordCacheLimitCount);
        if (_shutdown || token.IsCancellationRequested || limit <= 0)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Chords.TrimAnalysisCacheAsync(limit, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Shutdown requested.
            }
            catch (Exception ex)
            {
                Logger.Warn($"Chord cache trim failed: {ex.Message}");
            }
        }, token);
    }

    public async Task ApplyCacheDirectoryAsync(string newDirectory, CancellationToken cancellationToken = default)
    {
        var oldDirectory = Covers?.CoversDirectory;
        var oldWaveformDirectory = WaveformCache?.Directory;
        Settings.Current.CacheDirectory = newDirectory;
        await Settings.SaveAsync(cancellationToken);
        if (Covers is not null)
        {
            await Covers.RelocateAsync(newDirectory, cancellationToken);
            Settings.Current.CacheDirectory = Covers.CoversDirectory;
            CoverImages?.ClearMemoryCache();
            await Settings.SaveAsync(cancellationToken);
        }

        if (WaveformCache is not null)
        {
            await WaveformCache.RelocateAsync(
                Path.Combine(newDirectory, WaveformCacheFolderName),
                cancellationToken);
        }

        Logger.Info($"Cover cache moved from {oldDirectory} to {newDirectory}; " +
                    $"waveform cache moved from {oldWaveformDirectory} to {WaveformCache?.Directory}");
    }

    public async ValueTask DisposeAsync()
    {
        Shutdown();
        await Task.CompletedTask;
    }

    /// <summary>
    /// Synchronous shutdown path: settings are written without awaiting continuations,
    /// because the dispatcher is already shutting down when this runs.
    /// </summary>
    public void Shutdown()
    {
        if (_shutdown)
        {
            return;
        }

        _shutdown = true;
        try
        {
            _shutdownCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Ignore.
        }

        try
        {
            // 不要用 Player.Volume 覆盖设置：ADR-033 后 Player.Volume 是“显示音量 × 模式上限”
            // 的实际增益，显示音量已由 MainViewModel 在退出时写回 Settings.Volume。
            if (Settings is JsonSettingsService json)
            {
                json.SaveImmediately();
            }
        }
        catch (Exception ex)
        {
            Logger.Warn($"Saving settings on exit failed: {ex.Message}");
        }

        Player.StateChanged -= OnPlayerStateChanged;
        Settings.Changed -= OnSettingsChanged;
        DeviceMonitor.DevicesChanged -= OnDeviceMonitorDevicesChanged;

        SafeDispose(nameof(SystemMediaControls), SystemMediaControls);
        SafeDispose(nameof(DeviceMonitor), DeviceMonitor);
        SafeDispose(nameof(Watcher), Watcher);
        SafeDispose(nameof(Player), Player);
        SafeDispose(nameof(_webTagHttpFactory), _webTagHttpFactory);
        // 必须在 Player.Dispose() 停掉 WASAPI 渲染线程后再做最后一次同步刷盘，确保不漏最后一段播放。
        try
        {
            PlaybackStats.FlushImmediately();
        }
        catch (Exception ex)
        {
            Logger.Warn($"Flushing playback duration stats on exit failed: {ex.Message}");
        }

        SafeDispose(nameof(PlaybackStats), PlaybackStats);
        SafeDispose(nameof(Bpm), Bpm);
        SafeDispose(nameof(Chords), Chords);
        SafeDispose(nameof(Spectrum), _spectrumAnalyzer);
        SafeDispose(nameof(CoverImages), CoverImages);

        Logger.Info($"Application exiting after {_lifetime.Elapsed.TotalMinutes:F1} minutes.");
        try
        {
            (Logger as IDisposable)?.Dispose();
        }
        catch
        {
            // Never throw during shutdown.
        }
    }

    private void OnPlayerStateChanged(object? sender, AudioPlaybackStateChangedEventArgs e)
    {
        PlaybackStats.NotifyPlaybackStateChanged(e.State);
    }

    private void OnSettingsChanged(object? sender, AppSettings settings)
    {
        PlaybackStats.IsEnabled = settings.RecordPlaybackDurationStats;
    }

    private void OnDeviceMonitorDevicesChanged(object? sender, AudioDevicesChangedEventArgs e)
    {
        if (!e.IsInitialSnapshot)
        {
            Player.InvalidateDeviceCache();
        }

        if (Player is WasapiAudioPlayer wasapiPlayer)
        {
            wasapiPlayer.CacheDeviceNames(e.Devices);
        }
    }

    private void SafeDispose(string serviceName, IDisposable? disposable)
    {
        if (disposable is null)
        {
            return;
        }

        try
        {
            disposable.Dispose();
        }
        catch (Exception ex)
        {
            Logger.Warn($"Disposing {serviceName} failed: {ex.Message}");
        }
    }
}
