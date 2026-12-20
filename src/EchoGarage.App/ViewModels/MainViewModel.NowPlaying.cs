using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using EchoGarage.App.Services;
using EchoGarage.Core.Abstractions;
using EchoGarage.Core.Models;
using EchoGarage.Core.Services;

namespace EchoGarage.App.ViewModels;

public sealed partial class MainViewModel
{
    // Monotonic token so a slow cover decode cannot overwrite a newer track's artwork.
    private int _nowPlayingCoverVersion;

    // Monotonic token & CTS for Now Playing BPM state loading and manual measurement (ADR-034).
    private int _nowPlayingBpmVersion;
    private string? _nowPlayingBpmLoadedPath;
    private CancellationTokenSource? _bpmLoadCts;
    private CancellationTokenSource? _bpmMeasureCts;
    private string? _bpmMeasuringPath;

    private CancellationTokenSource? _waveformCts;
    private int _waveformVersion;

    // Memoization snapshot for UpdateNowPlayingOutputInfo so 5Hz position ticks avoid allocating
    // strings/lists when output format, endpoint format, and track rate/channels are unchanged.
    private AudioOutputFormatInfo? _lastOutputFormat;
    private string? _lastOutputEndpointFormat;
    private bool _lastOutputHasRow;
    private int _lastOutputTrackSampleRate;
    private int _lastOutputTrackChannels;
    private bool _hasOutputInfoSnapshot;

    /// <summary>列表行封面模板里的显示边长（DIP），与 MainWindow.xaml 的 Cell.Cover 保持一致。</summary>
    private const double RowCoverDisplaySize = 24;

    /// <summary>
    /// 同时挂在界面上的相册组封面数量上限。每组封面约 (96 DIP × DPI)² × 4 字节，
    /// 视口附近一般 10–30 组；超出部分立即摘掉，让内存只跟“能看到的内容”有关，
    /// 而不是跟“滚过多少组”有关（2026-11-21：1604 组各留一张 512px 图 = 1.6 GB）。
    /// </summary>
    private const int VisibleGroupCoverLimit = 512;

    /// <summary>回收时一次裁到的目标数量，避免“每滚动一格就重建一次布局”。</summary>
    private const int VisibleGroupCoverTrimTarget = 384;

    private readonly LinkedList<TrackRowViewModel> _visibleGroupCovers = new();
    private readonly Dictionary<TrackRowViewModel, LinkedListNode<TrackRowViewModel>> _visibleGroupCoverNodes = new();
    private readonly object _visibleGroupCoverGate = new();
    private System.Windows.Threading.DispatcherTimer? _groupCoverTrimTimer;

    private double _dpiScale = 1.0;

    /// <summary>
    /// 列表所在窗口的 DPI 比例，由主窗口在 Loaded / DpiChanged 时写入。封面按“显示尺寸 × DPI”
    /// 解码，避免 4K/150% 下把 96 DIP 的相册封面解码成 512 px（约 12 倍的像素浪费）。
    /// </summary>
    public double DpiScale
    {
        get => _dpiScale;
        set
        {
            var clamped = Math.Clamp(value, 0.5, 4.0);
            if (Math.Abs(clamped - _dpiScale) < 0.001)
            {
                return;
            }

            _dpiScale = clamped;
        }
    }

    /// <summary>列表行封面的解码宽度（像素）。行封面模板只有 24 DIP 见方。</summary>
    public int RowCoverDecodeWidth =>
        Math.Clamp((int)Math.Ceiling(RowCoverDisplaySize * DpiScale), 32, 256);

    /// <summary>相册组封面的解码宽度（像素），跟随 <see cref="GroupCoverSize"/> 与 DPI。</summary>
    public int GroupCoverDecodeWidth =>
        Math.Clamp((int)Math.Ceiling(GroupCoverSize * DpiScale), 64, 640);

    [ObservableProperty]
    private string _currentTitle = "未在播放";

    [ObservableProperty]
    private string _currentSubtitle = string.Empty;

    [ObservableProperty]
    private string _currentInfo = string.Empty;

    [ObservableProperty]
    private System.Windows.Media.Imaging.BitmapSource? _currentCover;

    /// <summary>True while the large now-playing cover is being loaded for the panel.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowCoverPlaceholder))]
    [NotifyPropertyChangedFor(nameof(ShowCoverLoadingSpinner))]
    private bool _isNowPlayingCoverLoading;

    /// <summary>Shows the note placeholder when a track is playing but no artwork exists.</summary>
    public bool ShowCoverPlaceholder =>
        HasCurrentTrack && !IsNowPlayingCoverLoading && CurrentCover is null;

    /// <summary>
    /// 只在“加载中且没有旧封面可显示”时转圈。切歌时旧封面会保留到新图解码完成并交叉淡入，
    /// 若在旧封面上叠一个转圈反而更跳，因此有旧图时不显示。
    /// </summary>
    public bool ShowCoverLoadingSpinner => IsNowPlayingCoverLoading && CurrentCover is null;

    partial void OnCurrentCoverChanged(System.Windows.Media.Imaging.BitmapSource? value)
    {
        OnPropertyChanged(nameof(ShowCoverPlaceholder));
        OnPropertyChanged(nameof(ShowCoverLoadingSpinner));
    }

    /// <summary>
    /// Single-line "♪ title — artist — album" summary for the status bar. Missing tags are
    /// skipped and the resting state falls back to "就绪".
    /// </summary>
    public string NowPlayingStatusText
    {
        get
        {
            if (!HasCurrentTrack)
            {
                return "就绪";
            }

            var parts = new List<string>();
            if (!string.IsNullOrWhiteSpace(CurrentTitle) && CurrentTitle != "未在播放")
            {
                parts.Add(CurrentTitle.Trim());
            }

            if (CurrentRow is { } row)
            {
                if (!string.IsNullOrWhiteSpace(row.Track.Artist))
                {
                    parts.Add(row.Track.Artist.Trim());
                }

                if (!string.IsNullOrWhiteSpace(row.Track.Album))
                {
                    parts.Add(row.Track.Album.Trim());
                }
            }

            return parts.Count == 0 ? "就绪" : "♪ " + string.Join(" — ", parts);
        }
    }

    public string NowPlayingSubtitleLine => JoinNonEmpty("  ·  ", CurrentSubtitle, CurrentInfo);

    public static string JoinNonEmpty(string separator, params string?[] parts)
    {
        if (parts is null || parts.Length == 0)
        {
            return string.Empty;
        }

        var nonEmpty = new List<string>(parts.Length);
        foreach (var part in parts)
        {
            if (!string.IsNullOrWhiteSpace(part))
            {
                nonEmpty.Add(part.Trim());
            }
        }

        return nonEmpty.Count == 0 ? string.Empty : string.Join(separator, nonEmpty);
    }

    partial void OnCurrentTitleChanged(string value) =>
        OnPropertyChanged(nameof(NowPlayingStatusText));

    partial void OnCurrentSubtitleChanged(string value)
    {
        OnPropertyChanged(nameof(NowPlayingStatusText));
        OnPropertyChanged(nameof(NowPlayingSubtitleLine));
    }

    partial void OnCurrentInfoChanged(string value)
    {
        OnPropertyChanged(nameof(NowPlayingStatusText));
        OnPropertyChanged(nameof(NowPlayingSubtitleLine));
    }

    // =====================================================================
    // 正在播放页：封面柔光 + 标签卡片
    // =====================================================================

    private const string EmptyTagText = "—";

    /// <summary>「正在播放」页背景柔光的主色（自当前封面实时取色）。</summary>
    [ObservableProperty]
    private Color _nowPlayingGlowPrimary = Colors.Transparent;

    /// <summary>「正在播放」页背景柔光的次色（自当前封面实时取色）。</summary>
    [ObservableProperty]
    private Color _nowPlayingGlowSecondary = Colors.Transparent;

    [ObservableProperty]
    private string _nowPlayingAlbumArtist = EmptyTagText;

    [ObservableProperty]
    private string _nowPlayingComposer = EmptyTagText;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNowPlayingGenre))]
    private string _nowPlayingGenre = EmptyTagText;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNowPlayingYear))]
    private string _nowPlayingYear = EmptyTagText;

    public bool HasNowPlayingGenre =>
        !string.IsNullOrWhiteSpace(NowPlayingGenre) && NowPlayingGenre != EmptyTagText;

    public bool HasNowPlayingYear =>
        !string.IsNullOrWhiteSpace(NowPlayingYear) && NowPlayingYear != EmptyTagText;

    [ObservableProperty]
    private string _nowPlayingTrackNumber = EmptyTagText;

    [ObservableProperty]
    private string _nowPlayingDiscNumber = EmptyTagText;

    [ObservableProperty]
    private string _nowPlayingDuration = EmptyTagText;

    [ObservableProperty]
    private string _nowPlayingFileSize = EmptyTagText;

    [ObservableProperty]
    private string _nowPlayingCodec = EmptyTagText;

    [ObservableProperty]
    private string _nowPlayingComment = EmptyTagText;

    [ObservableProperty]
    private string _nowPlayingPath = string.Empty;

    /// <summary>「正在播放」页当前曲目的 BPM 合并状态（文件标签 / 本地缓存 / 手动修正，ADR-034）。</summary>
    [ObservableProperty]
    private BpmDisplayState _nowPlayingBpmState = BpmDisplayState.Empty;

    [ObservableProperty]
    private string _nowPlayingBpmText = EmptyTagText;

    [ObservableProperty]
    private string _nowPlayingBpmBadgeText = string.Empty;

    [ObservableProperty]
    private bool _hasNowPlayingBpmBadge;

    [ObservableProperty]
    private bool _isNowPlayingBpmManual;

    [ObservableProperty]
    private string _nowPlayingBpmTempoBadgeText = string.Empty;

    [ObservableProperty]
    private bool _hasNowPlayingBpmTempoBadge;

    [ObservableProperty]
    private bool _hasNowPlayingBpmSegments;

    [ObservableProperty]
    private string _nowPlayingBpmTooltip = "点击手动修正 BPM 或使用轻点测速（Tap）";

    [ObservableProperty]
    private bool _isMeasuringBpm;

    [ObservableProperty]
    private string _bpmMeasureButtonText = "BPM 测量";

    [ObservableProperty]
    private string _bpmMeasureTooltip = "使用 Beat This! 分析当前曲目的 BPM（结果保存在本地缓存，不自动修改音频文件）";

    /// <summary>封面下方的格式徽标：编码器 · 码率 / 采样率。</summary>
    [ObservableProperty]
    private string _nowPlayingFormatText = EmptyTagText;

    /// <summary>
    /// 「正在播放」页徽标里的当前输出格式（共享/独占 · 输出采样率 · 位深 · 声道）。
    /// 来自播放器写入 WASAPI 的实际格式，而不是歌曲文件本身的格式。
    /// </summary>
    [ObservableProperty]
    private string _nowPlayingOutputText = "未建立输出";

    /// <summary>输出格式徽标的悬停提示：设备名，以及是否发生重采样 / 声道转换。</summary>
    [ObservableProperty]
    private string _nowPlayingOutputTooltip = string.Empty;

    /// <summary>ADR-015：进度条形态（滑块 / 整曲波形），全局记忆，切换后立即写设置。</summary>
    [ObservableProperty]
    private bool _isWaveformMode;

    /// <summary>当前曲目的波形快照；渐进分析时会被新的前缀快照整体替换。</summary>
    [ObservableProperty]
    private WaveformPeaks? _currentWaveform;

    /// <summary>
    /// True 表示波形还在读取缓存 / 分析中，且还没有任何可画的快照；波形进度条据此
    /// 显示占位加载动画（ADR-015）。第一个渐进快照到达后立即置 false。
    /// </summary>
    [ObservableProperty]
    private bool _isWaveformLoading;

    partial void OnIsWaveformModeChanged(bool value)
    {
        if (!_suppressSettingsWriteBack)
        {
            Settings.SeekBarMode = value ? SeekBarMode.Waveform : SeekBarMode.Slider;
            QueueSettingsSave();
        }

        if (value)
        {
            StartWaveformLoad(CurrentRow?.Track.Path);
        }
        else
        {
            // 切回滑块后不再分析：释放后台线程与解码器，也把波形快照丢掉。
            CancelWaveformLoad();
        }
    }

    // =====================================================================
    // 顶部 TAB：播放列表页 / 正在播放页
    // =====================================================================

    /// <summary>true 时显示「正在播放」页；false 显示原来的播放列表页。本次运行内记忆，不写设置。</summary>
    [ObservableProperty]
    private bool _isNowPlayingPageActive;

    public bool IsPlaylistPageActive => !IsNowPlayingPageActive;

    /// <summary>播放列表页右侧的专辑面板；「正在播放」页有自己整页的右侧列表，专辑面板要收起。</summary>
    public bool ShowPlaylistAlbumPanel => ShowAlbumPanel && !IsNowPlayingPageActive;

    partial void OnIsNowPlayingPageActiveChanged(bool value)
    {
        OnPropertyChanged(nameof(IsPlaylistPageActive));
        OnPropertyChanged(nameof(ShowPlaylistAlbumPanel));
        if (value)
        {
            RebuildNowPlayingPlaylist();
            RefreshNowPlayingChords();
        }
        else
        {
            // Release row references held only for the Now Playing page list when leaving the page.
            NowPlayingPlaylistRows = [];
            CancelChordOperations();
        }
    }

    /// <summary>
    /// 「正在播放」页右侧列表的数据快照：与播放列表页当前可见顺序（含搜索过滤、不含专辑分组）一致。
    /// 行对象与播放列表页共享，因此播放指示、封面会随现有绑定自动更新。
    /// </summary>
    public IReadOnlyList<TrackRowViewModel> NowPlayingPlaylistRows
    {
        get => _nowPlayingPlaylistRows;
        private set
        {
            if (ReferenceEquals(_nowPlayingPlaylistRows, value))
            {
                return;
            }

            _nowPlayingPlaylistRows = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(NowPlayingPlaylistCountText));
        }
    }

    private IReadOnlyList<TrackRowViewModel> _nowPlayingPlaylistRows = [];

    /// <summary>「正在播放」页右侧列表头部的数量标签。</summary>
    public string NowPlayingPlaylistCountText => $"{NowPlayingPlaylistRows.Count:N0} 首";

    /// <summary>
    /// 按播放列表页当前可见顺序重建「正在播放」页的右侧列表。分组视图开启时使用分组视图的
    /// 枚举顺序（分组不改变行顺序，只改变呈现），关闭时使用扁平视图顺序。
    /// </summary>
    public void RebuildNowPlayingPlaylist()
    {
        if (!IsNowPlayingPageActive)
        {
            if (_nowPlayingPlaylistRows.Count > 0)
            {
                NowPlayingPlaylistRows = [];
            }

            return;
        }

        var view = IsGroupedViewActive ? (ICollectionView)_groupedTracksView : _tracksView;
        NowPlayingPlaylistRows = view.Cast<TrackRowViewModel>().ToList();
    }

    [RelayCommand]
    private void ShowPlaylistPage() => IsNowPlayingPageActive = false;

    [RelayCommand]
    private void ShowNowPlayingPage() => IsNowPlayingPageActive = true;

    private void UpdateNowPlayingMetadata(TrackRowViewModel row)
    {
        CurrentTitle = row.Title;
        CurrentSubtitle = string.IsNullOrWhiteSpace(row.Artist) ? "未知艺术家" : row.Artist;
        var track = row.Track;
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(track.Album))
        {
            parts.Add(track.Album);
        }

        CurrentInfo = string.Join(" · ", parts);
        DurationSeconds = track.DurationMs / 1000.0;
        DurationText = DisplayFormatter.Duration(track.DurationMs);

        // 「正在播放」页的标签卡片与格式徽标。
        NowPlayingAlbumArtist = TagOrDash(track.AlbumArtist);
        NowPlayingComposer = TagOrDash(track.Composer);
        NowPlayingGenre = TagOrDash(track.Genre);
        NowPlayingYear = track.Year is > 0
            ? track.Year.Value.ToString(CultureInfo.InvariantCulture)
            : EmptyTagText;
        NowPlayingTrackNumber = track.TrackNumber > 0
            ? track.TrackNumber.ToString(CultureInfo.InvariantCulture)
            : EmptyTagText;
        NowPlayingDiscNumber = track.DiscNumber > 0
            ? track.DiscNumber.ToString(CultureInfo.InvariantCulture)
            : EmptyTagText;
        NowPlayingDuration = track.DurationMs > 0
            ? DisplayFormatter.Duration(track.DurationMs)
            : EmptyTagText;
        NowPlayingFileSize = track.FileSize > 0
            ? DisplayFormatter.FileSize(track.FileSize)
            : EmptyTagText;
        NowPlayingCodec = TagOrDash(track.FormatDisplay);
        NowPlayingComment = TagOrDash(track.Comment);
        NowPlayingPath = track.Path;
        NowPlayingFormatText = BuildFormatBadgeText(track);

        var coverKey = !string.IsNullOrWhiteSpace(track.CoverKey)
            ? track.CoverKey
            : CoverKeyFactory.ForTrack(track.Path, track.Album, track.AlbumArtist);
        var coverPath = _host.Covers?.Resolve(coverKey);
        _host.SystemMediaControls.UpdateMetadata(track.Title, track.DisplayArtist, track.Album, coverPath);
    }

    private static string TagOrDash(string? value) =>
        string.IsNullOrWhiteSpace(value) ? EmptyTagText : value.Trim();

    private static string BuildFormatBadgeText(Track track)
    {
        var parts = new List<string> { track.FormatDisplay };
        var bitrate = DisplayFormatter.Bitrate(track.Bitrate);
        var sampleRate = DisplayFormatter.SampleRate(track.SampleRate);
        if (!string.IsNullOrEmpty(bitrate))
        {
            parts.Add(string.IsNullOrEmpty(sampleRate) ? bitrate : $"{bitrate} / {sampleRate}");
        }
        else if (!string.IsNullOrEmpty(sampleRate))
        {
            parts.Add(sampleRate);
        }

        return string.Join(" · ", parts);
    }

    private void ResetNowPlayingPageMetadata()
    {
        NowPlayingAlbumArtist = EmptyTagText;
        NowPlayingComposer = EmptyTagText;
        NowPlayingGenre = EmptyTagText;
        NowPlayingYear = EmptyTagText;
        NowPlayingTrackNumber = EmptyTagText;
        NowPlayingDiscNumber = EmptyTagText;
        NowPlayingDuration = EmptyTagText;
        NowPlayingFileSize = EmptyTagText;
        NowPlayingCodec = EmptyTagText;
        NowPlayingComment = EmptyTagText;
        NowPlayingPath = string.Empty;
        _nowPlayingBpmLoadedPath = null;
        ApplyNowPlayingBpmState(BpmDisplayState.Empty);
        _nowPlayingChordTrackPath = null;
        CancelChordOperations();
        NowPlayingChordState = ChordDisplayState.Empty;
        ChordErrorMessage = string.Empty;
        UpdateNowPlayingChordHeader(0, force: true);
        NowPlayingFormatText = EmptyTagText;
        _hasOutputInfoSnapshot = false;
        _lastOutputFormat = null;
        _lastOutputEndpointFormat = null;
        NowPlayingOutputText = "未建立输出";
        NowPlayingOutputTooltip = string.Empty;
        _host.SystemMediaControls.ClearMetadata();
        _host.SystemMediaControls.UpdatePlaybackState(
            AudioPlaybackState.Stopped,
            canPlay: Tracks.Count > 0,
            canPause: false,
            canNext: Tracks.Count > 0 || HasQueuedTracks,
            canPrevious: Tracks.Count > 0);
    }

    // =====================================================================
    // 「正在播放」页 BPM 测量、缓存加载与手动修正（ADR-034）
    // =====================================================================

    /// <summary>切歌或标签变更后异步加载当前曲目的 BPM 状态（文件标签 + track_bpm_cache）。</summary>
    public void BeginNowPlayingBpmLoad(Track track)
    {
        if (track is null || string.IsNullOrWhiteSpace(track.Path))
        {
            ApplyNowPlayingBpmState(BpmDisplayState.Empty);
            return;
        }

        // 若正在测量另一首歌，切歌时立即取消旧测量，避免结果串写到新曲目。
        if (_bpmMeasuringPath is not null &&
            !string.Equals(_bpmMeasuringPath, track.Path, StringComparison.OrdinalIgnoreCase))
        {
            CancelBpmMeasurement();
        }

        var cts = new CancellationTokenSource();
        var previousCts = Interlocked.Exchange(ref _bpmLoadCts, cts);
        SafeCancel(previousCts);
        var version = Interlocked.Increment(ref _nowPlayingBpmVersion);
        var path = track.Path;
        var fileSize = track.FileSize;
        var modifiedAtUtc = track.ModifiedAtUtc;
        var durationMs = track.DurationMs;

        // 切换到另一首歌时立刻清空旧值，避免短暂显示上一首的 BPM；
        // 同一首歌写标签或文件监听刷新时保留当前值，等后台重读完平滑更新，避免闪烁成 "—"。
        if (!string.Equals(_nowPlayingBpmLoadedPath, path, StringComparison.OrdinalIgnoreCase))
        {
            _nowPlayingBpmLoadedPath = path;
            ApplyNowPlayingBpmState(BpmDisplayState.Empty);
        }

        _ = LoadNowPlayingBpmAsync(path, fileSize, modifiedAtUtc, durationMs, version, cts);
    }

    private async Task LoadNowPlayingBpmAsync(
        string path,
        long fileSize,
        DateTime modifiedAtUtc,
        long durationMs,
        int version,
        CancellationTokenSource cts)
    {
        var cancellationToken = cts.Token;
        try
        {
            var state = await _host.Bpm.GetDisplayStateAsync(
                path, fileSize, modifiedAtUtc, durationMs, cancellationToken);
            if (_isDisposed || cancellationToken.IsCancellationRequested || version != Volatile.Read(ref _nowPlayingBpmVersion))
            {
                return;
            }

            if (!string.Equals(CurrentRow?.Track.Path, path, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            _nowPlayingBpmLoadedPath = path;
            ApplyNowPlayingBpmState(state);
        }
        catch (OperationCanceledException)
        {
            // Superseded by a newer track or stop.
        }
        catch (Exception ex)
        {
            _host.Logger.Debug($"Loading BPM display state failed for {path}: {ex.Message}");
        }
        finally
        {
            Interlocked.CompareExchange(ref _bpmLoadCts, null, cts);
            cts.Dispose();
        }
    }

    /// <summary>和弦分析附带的节拍追踪器推导出缺失 BPM 并落盘缓存后，实时刷新「正在播放」页 BPM 显示。</summary>
    internal void ApplyChordDerivedBpmState(string path, BpmDisplayState state)
    {
        if (_isDisposed ||
            !state.EffectiveBpm.HasValue ||
            !string.Equals(CurrentRow?.Track.Path, path, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        // 若此刻曲目已有有效 BPM（例如用户刚刚手动修正或执行过 BPM 测量），保持现有值不被覆盖。
        if (string.Equals(_nowPlayingBpmLoadedPath, path, StringComparison.OrdinalIgnoreCase) &&
            NowPlayingBpmState.EffectiveBpm.HasValue)
        {
            return;
        }

        Interlocked.Increment(ref _nowPlayingBpmVersion);
        _nowPlayingBpmLoadedPath = path;
        ApplyNowPlayingBpmState(state);
    }

    /// <summary>设置页修改显示小数位数或清空 BPM 缓存后刷新当前展示。</summary>
    public void RefreshNowPlayingBpmDisplay(bool reloadFromStore = false)
    {
        if (reloadFromStore && CurrentRow is { } row)
        {
            BeginNowPlayingBpmLoad(row.Track);
            return;
        }

        ApplyNowPlayingBpmState(NowPlayingBpmState);
    }

    /// <summary>「正在播放」页「♩ BPM 测量」按钮：空闲时启动分析，进行中再次点击取消。</summary>
    public async Task ToggleMeasureCurrentTrackBpmAsync()
    {
        if (IsMeasuringBpm)
        {
            CancelBpmMeasurement();
            SetStatus("已取消 BPM 测量");
            return;
        }

        if (CurrentRow is not { } row)
        {
            return;
        }

        var path = row.Track.Path;
        if (string.IsNullOrWhiteSpace(path) || !_host.Media.Exists(path))
        {
            SetStatus("当前歌曲文件不存在，无法测量 BPM");
            return;
        }

        if (MediaPath.IsCuePath(path))
        {
            SetStatus("CUE 单文件专辑的分轨暂不支持 BPM 测量");
            return;
        }

        CancelBpmMeasurement();
        var cts = new CancellationTokenSource();
        var token = cts.Token;
        _bpmMeasureCts = cts;
        _bpmMeasuringPath = path;
        IsMeasuringBpm = true;
        BpmMeasureButtonText = "取消测量…";
        BpmMeasureTooltip = "正在分析当前曲目的 BPM，再次点击可取消";
        SetStatus($"正在测量 BPM：{row.Title}…");

        var progress = new Progress<BpmAnalysisProgress>(p =>
        {
            if (_isDisposed || !ReferenceEquals(_bpmMeasureCts, cts) || token.IsCancellationRequested)
            {
                return;
            }

            if (p.Fraction is >= 0 and <= 1.0)
            {
                var pct = (int)Math.Round(p.Fraction * 100);
                BpmMeasureButtonText = pct > 0 && pct < 100 ? $"取消 ({pct}%)" : "取消测量…";
                BpmMeasureTooltip = $"正在{p.Stage}（{pct}%），点击可取消";
            }
            else
            {
                BpmMeasureButtonText = "取消测量…";
                BpmMeasureTooltip = $"正在{p.Stage}，点击可取消";
            }
        });

        try
        {
            var (result, state) = await _host.Bpm.MeasureAsync(path, progress, token);
            if (_isDisposed || token.IsCancellationRequested ||
                !string.Equals(CurrentRow?.Track.Path, path, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            _nowPlayingBpmLoadedPath = path;
            ApplyNowPlayingBpmState(state);
            var dp = Settings.Bpm.DecimalPlaces;
            if (!result.IsReliable)
            {
                SetStatus(result.Note ?? "未检测到明显节拍，可点击 BPM 手动输入或轻点测速");
            }
            else if (state.FileTagBpm.HasValue && Math.Abs(state.FileTagBpm.Value - result.Bpm) >= 0.5)
            {
                SetStatus(
                    $"BPM 实测 {BpmFormatter.FormatDisplay(result.Bpm, dp)}（{result.ExecutionProvider} · {result.Elapsed.TotalSeconds:0.0}s），" +
                    $"文件原标签为 {BpmFormatter.FormatDisplay(state.FileTagBpm, dp)}，可点击 BPM 栏选择采用或覆盖");
            }
            else
            {
                var conf = BpmFormatter.FormatConfidenceLabel(result.Confidence);
                var halfTimeCount = result.Segments.Count(s => s.IsHalfTime);
                var doubleTimeCount = result.Segments.Count(s => s.IsDoubleTime);
                var octaveLabel = BpmFormatter.FormatOctaveVariantSummary(halfTimeCount, doubleTimeCount);
                if (result.TooManyTempoChanges)
                {
                    SetStatus(
                        $"BPM 测量完成：{BpmFormatter.FormatDisplay(result.Bpm, dp)}（{result.ExecutionProvider} · " +
                        $"{result.Elapsed.TotalSeconds:0.0}s，变速过多超过 {BpmFormatter.MaxDisplaySegments} 段，已隐藏分段明细）");
                }
                else if (result.IsVariableTempoSuspected && result.Segments.Count >= 2 && result.DetectedSegmentCount >= 2)
                {
                    var gradualCount = result.Segments.Count(s => s.IsGradual);
                    var extras = new List<string>(2);
                    if (gradualCount > 0)
                    {
                        extras.Add($"其中 {gradualCount} 段为渐变");
                    }

                    if (octaveLabel.Length > 0)
                    {
                        extras.Add($"另含 {octaveLabel}不计入变速");
                    }

                    var extraText = extras.Count > 0 ? $"，{string.Join("，", extras)}" : string.Empty;
                    SetStatus(
                        $"BPM 测量完成：主段落 {BpmFormatter.FormatDisplay(result.Bpm, dp)}（共检出 {result.DetectedSegmentCount} 个速度段落{extraText} · " +
                        $"{result.ExecutionProvider} · {result.Elapsed.TotalSeconds:0.0}s，点击 BPM 栏查看分布）");
                }
                else if (!result.IsVariableTempoSuspected && octaveLabel.Length > 0 && result.Segments.Count >= 2)
                {
                    SetStatus(
                        $"BPM 测量完成：{BpmFormatter.FormatDisplay(result.Bpm, dp)}（{result.ExecutionProvider} · " +
                        $"{result.Elapsed.TotalSeconds:0.0}s，置信度 {conf}，含 {octaveLabel} · 已缓存，点击 BPM 栏查看分布）");
                }
                else
                {
                    var variableSuffix = result.IsVariableTempoSuspected ? " · 疑似变速" : string.Empty;
                    SetStatus(
                        $"BPM 测量完成：{BpmFormatter.FormatDisplay(result.Bpm, dp)}（{result.ExecutionProvider} · " +
                        $"{result.Elapsed.TotalSeconds:0.0}s，置信度 {conf}，已缓存{variableSuffix}）");
                }
            }
        }
        catch (OperationCanceledException)
        {
            _host.Logger.Debug($"BPM measurement cancelled for {path}.");
        }
        catch (BpmAnalysisException ex)
        {
            if (token.IsCancellationRequested || _isDisposed)
            {
                return;
            }

            _host.Logger.Warn($"BPM analysis failed for {path}: {ex.Message}");
            SetStatus($"BPM 测量失败：{ex.FriendlyMessage}");
            _dialogs.Error(ex.FriendlyMessage, "BPM 测量");
        }
        catch (Exception ex)
        {
            if (token.IsCancellationRequested || _isDisposed)
            {
                return;
            }

            _host.Logger.Error($"Unexpected BPM analysis error for {path}", ex);
            SetStatus($"BPM 测量失败：{ex.Message}");
            _dialogs.Error($"BPM 测量失败：{ex.Message}", "BPM 测量");
        }
        finally
        {
            if (ReferenceEquals(Interlocked.CompareExchange(ref _bpmMeasureCts, null, cts), cts))
            {
                _bpmMeasuringPath = null;
                IsMeasuringBpm = false;
                BpmMeasureButtonText = "BPM 测量";
                BpmMeasureTooltip = "使用 Beat This! 分析当前曲目的 BPM（结果保存在本地缓存，不自动修改音频文件）";
            }

            cts.Dispose();
        }
    }

    /// <summary>保存来自标签栏内联修正浮层的手动 / Tap BPM（可选同时写入音频文件级标签）。</summary>
    public async Task<bool> SaveCurrentTrackBpmAsync(double? bpm, bool writeToFile)
    {
        if (CurrentRow is not { } row)
        {
            return false;
        }

        var path = row.Track.Path;
        if (MediaPath.IsCuePath(path))
        {
            // CUE 分轨不写入整轨音频标签，只保存到本地缓存。
            writeToFile = false;
        }

        try
        {
            var isInLibrary = row.Track.IsInLibrary;
            var folderId = row.Track.FolderId;
            if (writeToFile)
            {
                SuppressWatchPath(path);
            }

            var (state, updated) = await Task.Run(async () =>
            {
                try
                {
                    var savedState = await _host.Bpm.SaveManualAsync(path, bpm, writeToFile);
                    Track? reindexed = null;
                    if (writeToFile)
                    {
                        reindexed = await _host.Scanner.IndexFileAsync(path, isInLibrary, folderId);
                    }

                    return (savedState, reindexed);
                }
                finally
                {
                    if (writeToFile)
                    {
                        // Refresh suppression window AFTER the write completes so trailing
                        // FileSystemWatcher events on slow storage are still suppressed.
                        SuppressWatchPath(path);
                    }
                }
            });

            if (_isDisposed)
            {
                return true;
            }

            if (updated is not null)
            {
                row.UpdateTrack(updated);
                SyncUpdatedTrackInVisibleRows(updated, row);
            }

            if (string.Equals(CurrentRow?.Track.Path, path, StringComparison.OrdinalIgnoreCase))
            {
                _nowPlayingBpmLoadedPath = path;
                ApplyNowPlayingBpmState(state);
            }

            var dp = Settings.Bpm.DecimalPlaces;
            if (bpm is { } val)
            {
                if (writeToFile)
                {
                    var writtenText = BpmFormatter.FormatDisplay(state.EffectiveBpm ?? val, dp);
                    SetStatus(BpmFormatter.RequiresIntegerTag(path)
                        ? $"BPM 已写入文件标签（M4A tmpo 按规范取整为 {BpmFormatter.ToIntegerTag(val)}）"
                        : $"BPM {writtenText} 已写入音频文件标签");
                }
                else
                {
                    SetStatus($"BPM {BpmFormatter.FormatDisplay(val, dp)} 已保存到本地缓存（未修改原文件）");
                }
            }
            else
            {
                SetStatus(writeToFile ? "已清除音频文件中的 BPM 标签" : "已清除本地手动修正的 BPM");
            }

            return true;
        }
        catch (Exception ex)
        {
            _host.Logger.Error($"Saving BPM failed for {path} (writeToFile={writeToFile})", ex);
            _dialogs.Error($"保存 BPM 失败：{ex.Message}", "保存 BPM");
            SetStatus($"保存 BPM 失败：{ex.Message}");
            return false;
        }
    }

    /// <summary>从 BPM 段落可视化条或明细列表跳转到对应段落起始位置试听核对。</summary>
    public void SeekToBpmSegment(double startSeconds)
    {
        if (CurrentRow is null || DurationSeconds <= 0)
        {
            return;
        }

        var target = Math.Clamp(startSeconds, 0.0, Math.Max(0.0, DurationSeconds - 0.5));
        CommitSeek(target);
        SetStatus($"已跳转到段落起点 {BpmFormatter.FormatTimestamp(target)}");
    }

    private void ApplyNowPlayingBpmState(BpmDisplayState state)
    {
        NowPlayingBpmState = state;
        var dp = Settings.Bpm.DecimalPlaces;
        NowPlayingBpmText = BpmFormatter.FormatDisplay(state.EffectiveBpm, dp, EmptyTagText);
        var badge = BpmFormatter.FormatSourceBadge(state.Source);
        NowPlayingBpmBadgeText = badge;
        HasNowPlayingBpmBadge = badge.Length > 0;
        IsNowPlayingBpmManual = state.Source == BpmSource.CachedManual;

        var effectiveCount = state.DetectedSegmentCount > 0
            ? state.DetectedSegmentCount
            : state.Segments.Count;
        var hasVariableSegments = state.IsVariableTempoSuspected &&
                                  !state.TooManyTempoChanges &&
                                  state.Segments.Count >= 2 &&
                                  effectiveCount is >= 2 and <= BpmFormatter.MaxDisplaySegments;
        HasNowPlayingBpmSegments = hasVariableSegments;
        NowPlayingBpmTempoBadgeText = hasVariableSegments
            ? $"{effectiveCount}段变速"
            : state.TooManyTempoChanges
                ? "变速过多"
                : state.IsVariableTempoSuspected
                    ? "变速"
                    : string.Empty;
        HasNowPlayingBpmTempoBadge = NowPlayingBpmTempoBadgeText.Length > 0;
        NowPlayingBpmTooltip = BuildBpmTooltip(state, dp);
    }

    private static string BuildBpmTooltip(BpmDisplayState state, int decimalPlaces)
    {
        var lines = new List<string>();
        switch (state.Source)
        {
            case BpmSource.FileTag:
                lines.Add($"BPM：{BpmFormatter.FormatDisplay(state.EffectiveBpm, decimalPlaces)}（来自音频文件标签）");
                break;
            case BpmSource.CachedMeasured:
                var conf = BpmFormatter.FormatConfidenceLabel(state.Confidence);
                var confText = conf.Length > 0 ? $" · 置信度 {conf}" : string.Empty;
                lines.Add($"BPM：{BpmFormatter.FormatDisplay(state.EffectiveBpm, decimalPlaces)}（本地缓存 · 算法测量{confText} · 未写入文件）");
                break;
            case BpmSource.CachedManual:
                lines.Add($"BPM：{BpmFormatter.FormatDisplay(state.EffectiveBpm, decimalPlaces)}（本地缓存 · 手动修正 · 未写入文件）");
                break;
            default:
                lines.Add("尚未测量 BPM");
                break;
        }

        if (state.MeasuredBpm.HasValue && state.Source != BpmSource.CachedMeasured)
        {
            lines.Add($"算法测量记录：{BpmFormatter.FormatDisplay(state.MeasuredBpm, decimalPlaces)}");
        }

        if (state.FileTagBpm.HasValue && state.Source != BpmSource.FileTag)
        {
            lines.Add($"文件原标签：{BpmFormatter.FormatDisplay(state.FileTagBpm, decimalPlaces)}");
        }

        if (state.TooManyTempoChanges)
        {
            lines.Add($"提示：检测到曲目变速过于频繁（超过 {BpmFormatter.MaxDisplaySegments} 个段落），已隐藏分段明细，仅显示主段落速度。");
        }
        else if (state.Segments.Count >= 2)
        {
            var halfTimeCount = state.Segments.Count(s => s.IsHalfTime);
            var doubleTimeCount = state.Segments.Count(s => s.IsDoubleTime);
            var octaveLabel = BpmFormatter.FormatOctaveVariantSummary(halfTimeCount, doubleTimeCount);
            var effectiveCount = state.DetectedSegmentCount > 0
                ? state.DetectedSegmentCount
                : state.Segments.Count;
            if (!state.IsVariableTempoSuspected && octaveLabel.Length > 0)
            {
                lines.Add($"段落速度分布（恒速 · 含 {octaveLabel}，计入主 BPM）：");
            }
            else if (octaveLabel.Length > 0)
            {
                lines.Add($"段落速度分布（共 {effectiveCount} 段变速 · 另含 {octaveLabel}）：");
            }
            else
            {
                lines.Add($"段落速度分布（共 {effectiveCount} 段）：");
            }

            foreach (var seg in state.Segments)
            {
                var range = BpmFormatter.FormatTimeRange(seg.StartSeconds, seg.EndSeconds);
                var gradualMark = seg.IsGradual ? "（渐变）" : string.Empty;
                var octaveMark = seg.IsHalfTime
                    ? "（半速，计入主BPM）"
                    : seg.IsDoubleTime
                        ? "（倍速，计入主BPM）"
                        : string.Empty;
                var primaryMark = seg.IsPrimary ? "（主段落）" : string.Empty;
                lines.Add($"  {range}  {BpmFormatter.FormatSegmentBpm(seg, decimalPlaces)} BPM{gradualMark}{octaveMark}{primaryMark}");
            }
        }
        else if (state.IsVariableTempoSuspected)
        {
            lines.Add("提示：检测到曲目存在速度变化（重新点击「BPM 测量」可生成各段落明细）。");
        }

        if (state.DurationChangedWarning)
        {
            lines.Add("提示：音频时长与缓存记录差异较大，建议重新测量。");
        }

        if (state.ExternalFileTagChangedHint)
        {
            lines.Add("提示：音频文件标签已由外部修改，当前优先显示文件标签值。");
        }

        if (!string.IsNullOrWhiteSpace(state.AnalyzerId))
        {
            var ep = string.IsNullOrWhiteSpace(state.ExecutionProvider) ? string.Empty : $" · {state.ExecutionProvider}";
            lines.Add($"分析模型：{state.AnalyzerId}{ep}");
        }

        lines.Add("点击可手动修正、使用 ÷2 / ×2 / 轻点测速（Tap），或写入歌曲文件标签。");
        return string.Join("\n", lines);
    }

    private void CancelBpmOperations()
    {
        CancelCts(ref _bpmLoadCts);
        CancelBpmMeasurement();
        CancelChordOperations();
    }

    private void CancelBpmMeasurement()
    {
        CancelCts(ref _bpmMeasureCts);
        _bpmMeasuringPath = null;
        IsMeasuringBpm = false;
        BpmMeasureButtonText = "BPM 测量";
        BpmMeasureTooltip = "使用 Beat This! 分析当前曲目的 BPM（结果保存在本地缓存，不自动修改音频文件）";
    }

    /// <summary>
    /// 刷新「正在播放」页的输出格式徽标。徽标取“最终送到硬件”的格式：独占模式显示与设备
    /// 协商出的客户端流（绕过引擎，直达端点），共享模式显示 Windows 引擎转换后的设备端点格式。
    /// 输出会在后台线程重建（切歌 / 换设备 / 切共享-独占），这里只读播放器的无锁快照，
    /// 并缓存上次输入以避免每 200ms 重复分配字符串。
    /// </summary>
    private void UpdateNowPlayingOutputInfo()
    {
        var format = _host.Player.OutputFormat;
        var endpointFormat = _host.Player.Pipeline?.EndpointFormat;
        var currentRow = CurrentRow;
        var hasRow = currentRow is not null;
        var trackSampleRate = currentRow?.Track.SampleRate ?? 0;
        var trackChannels = currentRow?.Track.Channels ?? 0;

        if (_hasOutputInfoSnapshot &&
            Equals(_lastOutputFormat, format) &&
            string.Equals(_lastOutputEndpointFormat, endpointFormat, StringComparison.Ordinal) &&
            _lastOutputHasRow == hasRow &&
            _lastOutputTrackSampleRate == trackSampleRate &&
            _lastOutputTrackChannels == trackChannels)
        {
            return;
        }

        _hasOutputInfoSnapshot = true;
        _lastOutputFormat = format;
        _lastOutputEndpointFormat = endpointFormat;
        _lastOutputHasRow = hasRow;
        _lastOutputTrackSampleRate = trackSampleRate;
        _lastOutputTrackChannels = trackChannels;

        if (format is null)
        {
            SetNowPlayingOutputInfo("未建立输出", string.Empty);
            return;
        }

        var modeText = format.Mode == OutputMode.Exclusive ? "独占" : "共享";
        var bitDepthText = format.IsFloat
            ? "32-bit float"
            : format.ContainerBitsPerSample is int container && container > format.BitsPerSample
                ? $"{format.BitsPerSample}-bit（{container}-bit 容器）"
                : $"{format.BitsPerSample}-bit";
        var channelsText = format.Channels switch
        {
            1 => "单声道",
            2 => "立体声",
            _ => $"{format.Channels}ch"
        };
        var clientText = $"{modeText} · {format.SampleRate / 1000.0:0.#} kHz · {bitDepthText} · {channelsText}";

        // 最终送到硬件的格式：独占模式协商出的客户端流直达设备端点；共享模式由 Windows
        // 音频引擎把应用流转换成设备端点格式后再送硬件（读不到端点时退回应用流格式）。
        var isExclusive = format.Mode == OutputMode.Exclusive;
        var badgeText = isExclusive || string.IsNullOrWhiteSpace(endpointFormat)
            ? clientText
            : $"{modeText} · {endpointFormat}";

        var details = new List<string> { $"设备：{format.DeviceName}" };
        if (isExclusive)
        {
            details.Add($"实际输出流（最终送往设备）：{clientText}");
        }
        else
        {
            details.Add($"应用输出流：{clientText}");
            if (!string.IsNullOrWhiteSpace(endpointFormat))
            {
                details.Add($"设备端点（最终输出）：{endpointFormat}");
            }
        }

        if (!string.IsNullOrEmpty(format.DeviceMixFormatDescription))
        {
            details.Add($"设备混音格式：{format.DeviceMixFormatDescription}");
        }

        if (currentRow is not null)
        {
            var conversions = new List<string>();
            if (trackSampleRate > 0 && trackSampleRate != format.SampleRate)
            {
                conversions.Add(
                    $"重采样 {trackSampleRate / 1000.0:0.#} kHz → {format.SampleRate / 1000.0:0.#} kHz");
            }

            if (trackChannels > 0 && trackChannels != format.Channels)
            {
                conversions.Add($"声道 {trackChannels} → {format.Channels}");
            }

            if (!format.IsFloat)
            {
                var outputBits = format.ContainerBitsPerSample is int containerBits &&
                                 containerBits > format.BitsPerSample
                    ? $"{format.BitsPerSample}-bit（{containerBits}-bit 容器）"
                    : $"{format.BitsPerSample}-bit";
                conversions.Add($"位深转换 32-bit float → {outputBits}");
            }

            details.Add(conversions.Count == 0
                ? "输出采样率 / 声道 / 位深与歌曲一致，未做额外转换"
                : string.Join("；", conversions));
        }

        SetNowPlayingOutputInfo(
            badgeText,
            string.Join(Environment.NewLine, details) + Environment.NewLine + "点击查看完整音频处理管线");
    }

    private void SetNowPlayingOutputInfo(string text, string tooltip)
    {
        if (!string.Equals(NowPlayingOutputText, text, StringComparison.Ordinal))
        {
            NowPlayingOutputText = text;
        }

        if (!string.Equals(NowPlayingOutputTooltip, tooltip, StringComparison.Ordinal))
        {
            NowPlayingOutputTooltip = tooltip;
        }
    }

    /// <summary>
    /// 开始加载「正在播放」面板的大封面。这里刻意不立即清空 CurrentCover：旧封面会留在画面上，
    /// 直到新封面解码完成由视图交叉淡入（CrossFadeImage），切歌因此不会闪白或硬切。
    /// 新曲目没有封面时，加载完成会把 CurrentCover 置空，视图再淡出旧图露出占位符。
    /// </summary>
    private void BeginNowPlayingCoverLoad(Track track) => _ = ReloadNowPlayingCoverAsync(track);

    /// <summary>可等待版本：手动刷新封面缓存时先等新图加载完，再收尾（避免 SMTC 缩略图先被清空）。</summary>
    private async Task ReloadNowPlayingCoverAsync(Track track)
    {
        var version = ++_nowPlayingCoverVersion;
        // 有旧封面时转圈会被 ShowCoverLoadingSpinner 隐藏，这里照常置位以覆盖首图尚无封面的情况。
        IsNowPlayingCoverLoading = true;
        await LoadNowPlayingCoverAsync(track, version);
    }

    private async Task LoadNowPlayingCoverAsync(Track track, int version)
    {
        try
        {
            _host.Logger.Debug($"Now playing cover load start: {track.Path}");
            var playablePath = MediaPath.IsCuePath(track.Path)
                ? await Task.Run(() => _host.Media.ResolvePlayablePath(track.Path))
                : track.Path;
            var image = await _host.CoverImages.GetAsync(new CoverRequest(
                playablePath, track.CoverKey ?? string.Empty,
                track.ModifiedAtUtc, track.FileSize), 420);
            if (_isDisposed ||
                version != _nowPlayingCoverVersion ||
                !string.Equals(CurrentRow?.Track.Path, track.Path, StringComparison.OrdinalIgnoreCase))
            {
                _host.Logger.Debug($"Now playing cover discarded (stale): {track.Path}");
                return;
            }

            CurrentCover = image;
            _host.Logger.Debug($"Now playing cover loaded: {track.Path} ({(image is null ? "none" : "ok")})");
            if (image is null)
            {
                // 无封面时用主题强调色派生柔光，页面不至于变成纯白 / 纯黑。
                ApplyGlowPalette(_host.NowPlayingGlow.CreateFallback());
            }
            else
            {
                _ = LoadNowPlayingGlowAsync(image, BuildGlowCacheKey(track), version);
                var coverKey = !string.IsNullOrWhiteSpace(track.CoverKey)
                    ? track.CoverKey
                    : CoverKeyFactory.ForTrack(track.Path, track.Album, track.AlbumArtist);
                var resolvedCoverPath = _host.Covers is { } covers
                    ? await Task.Run(() => covers.Resolve(coverKey))
                    : null;
                if (!_isDisposed &&
                    version == _nowPlayingCoverVersion &&
                    !string.IsNullOrWhiteSpace(resolvedCoverPath))
                {
                    _host.SystemMediaControls.UpdateMetadata(
                        track.Title, track.DisplayArtist, track.Album, resolvedCoverPath);
                }
            }
        }
        catch (Exception ex)
        {
            _host.Logger.Debug($"Now playing cover failed: {ex.Message}");
            if (!_isDisposed &&
                version == _nowPlayingCoverVersion &&
                string.Equals(CurrentRow?.Track.Path, track.Path, StringComparison.OrdinalIgnoreCase))
            {
                CurrentCover = null;
                ApplyGlowPalette(_host.NowPlayingGlow.CreateFallback());
            }
        }
        finally
        {
            // Only the most recent request may clear the loading state.
            if (!_isDisposed && version == _nowPlayingCoverVersion)
            {
                IsNowPlayingCoverLoading = false;
            }
        }
    }

    private static string BuildGlowCacheKey(Track track) =>
        $"{track.Path}\u0000{track.CoverKey}\u0000{track.ModifiedAtUtc.Ticks}\u0000{track.FileSize}";

    private async Task LoadNowPlayingGlowAsync(System.Windows.Media.Imaging.BitmapSource cover, string cacheKey, int version)
    {
        try
        {
            var palette = await _host.NowPlayingGlow.CreateAsync(cover, cacheKey);
            if (version != _nowPlayingCoverVersion)
            {
                return;
            }

            ApplyGlowPalette(palette);
            _host.Logger.Debug("Now playing glow ready");
        }
        catch (Exception ex)
        {
            _host.Logger.Debug($"Now playing glow failed: {ex.Message}");
        }
    }

    private void ApplyGlowPalette(CoverPalette palette)
    {
        NowPlayingGlowPrimary = Color.FromRgb(palette.Primary.R, palette.Primary.G, palette.Primary.B);
        NowPlayingGlowSecondary = Color.FromRgb(palette.Secondary.R, palette.Secondary.G, palette.Secondary.B);
        _host.Logger.Debug(
            $"Now playing glow palette: primary=#{palette.Primary.R:X2}{palette.Primary.G:X2}{palette.Primary.B:X2}, " +
            $"secondary=#{palette.Secondary.R:X2}{palette.Secondary.G:X2}{palette.Secondary.B:X2}, fallback={palette.UsedFallback}");
    }

    private void ClearNowPlayingGlow()
    {
        NowPlayingGlowPrimary = Colors.Transparent;
        NowPlayingGlowSecondary = Colors.Transparent;
    }

    /// <summary>
    /// 主题切换后调用。原始取色按封面缓存，命中时只重做主题归一化（亮度/彩度区间），
    /// 否则按当前封面重新取一次。
    /// </summary>
    public void RefreshNowPlayingGlow()
    {
        if (CurrentRow?.Track is not { } track)
        {
            ClearNowPlayingGlow();
            return;
        }

        if (IsNowPlayingCoverLoading)
        {
            // While the new track's cover is loading, CurrentCover still displays the previous
            // track's art for CrossFadeImage; sampling it now would poison the new track's glow
            // cache entry. The in-flight load will compute the glow as soon as the new cover arrives.
            return;
        }

        if (CurrentCover is null)
        {
            ApplyGlowPalette(_host.NowPlayingGlow.CreateFallback());
            return;
        }

        var cacheKey = BuildGlowCacheKey(track);
        if (_host.NowPlayingGlow.Remap(cacheKey) is { } remapped)
        {
            ApplyGlowPalette(remapped);
            return;
        }

        _ = LoadNowPlayingGlowAsync(CurrentCover, cacheKey, _nowPlayingCoverVersion);
    }

    /// <summary>
    /// 把封面内存账本写进日志：缓存条目 / 估算占用 / 当前挂在界面上的相册组封面数。
    /// 排查“滚动越久内存越高”时看这一行就能分清是缓存没上限，还是界面上的引用没释放。
    /// </summary>
    private void LogCoverMemory(string stage)
    {
        var stats = _host.CoverImages.MemoryCacheStats;
        int visibleGroups;
        lock (_visibleGroupCoverGate)
        {
            visibleGroups = _visibleGroupCoverNodes.Count;
        }

        _host.Logger.Debug(
            $"Cover memory ({stage}): cache={stats.Entries} entries / {stats.Bytes / 1024.0 / 1024.0:F1} MB " +
            $"(limit {CoverImageService.MemoryCacheByteLimit / 1024 / 1024} MB), " +
            $"groupCovers={visibleGroups}/{VisibleGroupCoverLimit}");
    }

    /// <summary>
    /// Loads the larger cover used by album group headers. 512px keeps the art sharp at
    /// the maximum grouped cover size (320 DIP) even on 150% DPI, and the cache is bounded.
    /// </summary>
    public async Task LoadGroupCoverAsync(TrackRowViewModel row, bool force = false)
    {
        if (_isDisposed || (!force && row.GroupCoverImage is not null))
        {
            return;
        }

        var track = row.Track;
        if (string.IsNullOrWhiteSpace(track.CoverKey))
        {
            if (force)
            {
                row.GroupCoverImage = null;
                UntrackVisibleGroupCover(row);
            }

            return;
        }

        var tracksVersion = _tracksVersion;
        var decodeWidth = GroupCoverDecodeWidth;
        try
        {
            var playablePath = MediaPath.IsCuePath(track.Path)
                ? await Task.Run(() => _host.Media.ResolvePlayablePath(track.Path))
                : track.Path;
            var image = await _host.CoverImages.GetAsync(new CoverRequest(
                playablePath, track.CoverKey,
                track.ModifiedAtUtc, track.FileSize), decodeWidth);
            if (_isDisposed || tracksVersion != _tracksVersion)
            {
                return;
            }

            // force 时即使新结果是 null 也要写回，手动刷新后图片被删掉 / 变成缺失必须能清掉旧图。
            if (image is not null || force)
            {
                row.GroupCoverImage = image;
                if (image is not null)
                {
                    TrackVisibleGroupCover(row);
                }
                else
                {
                    UntrackVisibleGroupCover(row);
                }
            }
        }
        catch (Exception ex)
        {
            _host.Logger.Debug($"Group cover failed for {track.Path}: {ex.Message}");
        }
    }

    /// <summary>
    /// 视图释放或回收相册组容器封面时调用，同步从最近显示账本中移除该行，
    /// 避免已清空封面的行留在链表里占用引用或错误触发裁剪。
    /// </summary>
    public void UntrackVisibleGroupCover(TrackRowViewModel row)
    {
        if (row is null)
        {
            return;
        }

        lock (_visibleGroupCoverGate)
        {
            if (_visibleGroupCoverNodes.Remove(row, out var node))
            {
                _visibleGroupCovers.Remove(node);
            }
        }
    }

    internal int VisibleGroupCoverCount
    {
        get
        {
            lock (_visibleGroupCoverGate)
            {
                return _visibleGroupCoverNodes.Count;
            }
        }
    }

    /// <summary>
    /// 只保留最近显示过的 <see cref="VisibleGroupCoverLimit"/> 组封面：WPF 的组容器在
    /// “滚动离开视口”时既不会触发 IsVisibleChanged(false) 也不会 Unloaded（组虚拟化只作用于
    /// 组内条目），所以释放必须由这里按“最近使用”主动做。
    /// </summary>
    internal void TrackVisibleGroupCover(TrackRowViewModel row)
    {
        bool needTrim;
        lock (_visibleGroupCoverGate)
        {
            if (_visibleGroupCoverNodes.TryGetValue(row, out var existing))
            {
                _visibleGroupCovers.Remove(existing);
                _visibleGroupCoverNodes.Remove(row);
            }

            _visibleGroupCoverNodes[row] = _visibleGroupCovers.AddLast(row);
            needTrim = _visibleGroupCovers.Count > VisibleGroupCoverLimit;
        }

        if (needTrim)
        {
            ScheduleGroupCoverTrim();
        }
    }

    /// <summary>
    /// 回收按“滚动停下之后再批量做”：列表会把上千个相册组一起实例化，逐条摘图会不断
    /// 触发整表重新测量（实测每次滚动 2 s 以上），批量 + 去抖只付出一次布局代价。
    /// </summary>
    private void ScheduleGroupCoverTrim()
    {
        if (_isDisposed)
        {
            return;
        }

        _groupCoverTrimTimer ??= new System.Windows.Threading.DispatcherTimer(
            TimeSpan.FromMilliseconds(400),
            System.Windows.Threading.DispatcherPriority.Background,
            (_, _) => TrimVisibleGroupCovers(),
            _dispatcher);
        _groupCoverTrimTimer.Stop();
        _groupCoverTrimTimer.Start();
    }

    private void TrimVisibleGroupCovers()
    {
        if (_isDisposed)
        {
            return;
        }

        _groupCoverTrimTimer?.Stop();

        List<TrackRowViewModel>? stale = null;
        lock (_visibleGroupCoverGate)
        {
            while (_visibleGroupCovers.Count > VisibleGroupCoverTrimTarget && _visibleGroupCovers.First is { } oldest)
            {
                _visibleGroupCovers.RemoveFirst();
                _visibleGroupCoverNodes.Remove(oldest.Value);
                (stale ??= new List<TrackRowViewModel>()).Add(oldest.Value);
            }
        }

        if (stale is null)
        {
            return;
        }

        foreach (var row in stale)
        {
            row.GroupCoverImage = null;
        }

        // 回收之后打一行账本：滚动结束时的真实占用比“列表切换那一刻”更有参考价值。
        LogCoverMemory("group cover trim");
    }

    /// <summary>列表内容整体更换时调用：旧行已经不再显示，清掉“最近显示”的记录即可。</summary>
    private void ResetVisibleGroupCovers()
    {
        _groupCoverTrimTimer?.Stop();
        lock (_visibleGroupCoverGate)
        {
            _visibleGroupCovers.Clear();
            _visibleGroupCoverNodes.Clear();
        }
    }

    public async Task LoadRowCoverAsync(TrackRowViewModel row, bool force = false, CancellationToken cancellationToken = default)
    {
        if (_isDisposed || cancellationToken.IsCancellationRequested || (!force && row.CoverImage is not null))
        {
            return;
        }

        var track = row.Track;
        if (string.IsNullOrWhiteSpace(track.CoverKey))
        {
            if (force)
            {
                row.CoverImage = null;
            }

            return;
        }

        var tracksVersion = _tracksVersion;
        var decodeWidth = RowCoverDecodeWidth;
        try
        {
            var playablePath = MediaPath.IsCuePath(track.Path)
                ? await Task.Run(() => _host.Media.ResolvePlayablePath(track.Path), cancellationToken)
                : track.Path;
            var image = await _host.CoverImages.GetAsync(new CoverRequest(
                playablePath, track.CoverKey,
                track.ModifiedAtUtc, track.FileSize), decodeWidth, cancellationToken);
            if (_isDisposed || cancellationToken.IsCancellationRequested || tracksVersion != _tracksVersion)
            {
                return;
            }

            // force 时即使新结果是 null 也要写回：标签里删掉封面、或外部封面文件被删除后，
            // 刷新必须让旧图消失，而不是继续显示已经不存在的封面。
            if (image is not null || force)
            {
                row.CoverImage = image;
            }
        }
        catch (OperationCanceledException)
        {
            // Row scrolled out of view or source switched before decode finished.
        }
        catch (Exception ex)
        {
            _host.Logger.Debug($"Row cover failed for {track.Path}: {ex.Message}");
        }
    }

    /// <summary>
    /// ADR-015：取消并（在波形形态下）重新开始当前曲目的波形加载；切歌 / 停止 / 切回滑块都会调用。
    /// </summary>
    public void StartWaveformLoad(string? path)
    {
        CancelWaveformLoad();
        if (_isDisposed || !IsWaveformMode || string.IsNullOrEmpty(path))
        {
            return;
        }

        var cts = new CancellationTokenSource();
        var version = Volatile.Read(ref _waveformVersion);
        _waveformCts = cts;
        IsWaveformLoading = true;
        _ = LoadWaveformAsync(path, version, cts);
    }

    public void CancelWaveformLoad()
    {
        Interlocked.Increment(ref _waveformVersion);
        CancelCts(ref _waveformCts);
        CurrentWaveform = null;
        IsWaveformLoading = false;
    }

    private async Task LoadWaveformAsync(string path, int version, CancellationTokenSource cts)
    {
        // Capture value-type CancellationToken instead of cts so queued Progress<T> callbacks
        // can never throw ObjectDisposedException after LoadWaveformAsync disposes cts in finally.
        var token = cts.Token;

        // Progress<T> 在 UI 线程构造，回调会自动回到 UI 线程；渐进快照只替换属性，
        // 控件自己负责追加几何。分析器每 250 列上报一次（约每秒数十次），这里按
        // ~80ms 合并一次 UI 更新：分析期间波形条仍然逐步变长，但避免频繁触发整层几何重建。
        var progressWatch = Stopwatch.StartNew();
        var progress = new Progress<WaveformPeaks>(peaks =>
        {
            if (_isDisposed || version != Volatile.Read(ref _waveformVersion) || token.IsCancellationRequested)
            {
                return;
            }

            if (!string.Equals(CurrentRow?.Track.Path, path, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (progressWatch.ElapsedMilliseconds < 80)
            {
                return;
            }

            progressWatch.Restart();
            CurrentWaveform = peaks;
            IsWaveformLoading = false;
        });

        try
        {
            var exists = await Task.Run(() => _host.Media.Exists(path), token);
            if (!exists || _isDisposed || version != Volatile.Read(ref _waveformVersion) || token.IsCancellationRequested)
            {
                if (!_isDisposed && version == Volatile.Read(ref _waveformVersion))
                {
                    IsWaveformLoading = false;
                }

                return;
            }

            var watch = Stopwatch.StartNew();
            var peaks = await _host.Waveforms.GetAsync(path, progress, token);
            watch.Stop();
            if (_isDisposed || peaks is null || version != Volatile.Read(ref _waveformVersion) || token.IsCancellationRequested)
            {
                if (!_isDisposed && version == Volatile.Read(ref _waveformVersion))
                {
                    IsWaveformLoading = false;
                }

                return;
            }

            if (!string.Equals(CurrentRow?.Track.Path, path, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            CurrentWaveform = peaks;
            IsWaveformLoading = false;
            _host.Logger.Debug(
                $"Waveform ready: columns={peaks.ColumnCount} valid={peaks.ValidCount} elapsed={watch.ElapsedMilliseconds}ms");
        }
        catch (OperationCanceledException)
        {
            // 切歌 / 停止是预期路径，不记日志。
            if (!_isDisposed && version == Volatile.Read(ref _waveformVersion))
            {
                IsWaveformLoading = false;
            }
        }
        catch (Exception ex)
        {
            if (!_isDisposed && version == Volatile.Read(ref _waveformVersion))
            {
                IsWaveformLoading = false;
            }

            _host.Logger.Warn($"Waveform load failed for {path}: {ex.Message}");
        }
        finally
        {
            Interlocked.CompareExchange(ref _waveformCts, null, cts);
            cts.Dispose();
        }
    }
}
