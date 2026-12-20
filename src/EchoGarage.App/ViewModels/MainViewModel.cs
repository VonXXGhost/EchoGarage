using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Windows.Data;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using EchoGarage.App.Services;
using EchoGarage.Core.Models;
using EchoGarage.Core.Services;

namespace EchoGarage.App.ViewModels;

public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    private readonly AppHost _host;
    private readonly IDialogService _dialogs;
    private readonly Dispatcher _dispatcher;
    private readonly ListCollectionView _tracksView;
    private readonly ListCollectionView _groupedTracksView;
    private readonly ICollectionView _sourcesView;
    private readonly DispatcherTimer _statusTimer;
    private readonly DispatcherTimer _settingsTimer;
    private readonly DispatcherTimer _loadingOverlayTimer;
    private readonly SemaphoreSlim _selectionGate = new(1, 1);

    private bool _suppressSourceSelection;
    private bool _suppressSettingsWriteBack;
    private bool _isDisposed;
    private long _sourceLoadVersion;
    private readonly bool _restoreSessionOnStartup;

    /// <summary>
    /// The source whose tracks and layout are currently shown. This is deliberately separate
    /// from <see cref="SelectedSource"/>: the source ListBox uses a TwoWay SelectedItem binding,
    /// so SelectedSource already points at the *requested* source before the switch has happened.
    /// Layouts must be saved to the source that is still displayed, not to the new one.
    /// </summary>
    private SourceNodeViewModel? _activeSource;

    /// <summary>
    /// Number of source switches currently loading. Reference-counted so a queued switch (the
    /// selection gate serializes them) keeps the overlay up while the previous one finishes.
    /// </summary>
    private int _loadingRequestCount;

    /// <summary>Subtitle for the current source without any search filter applied.</summary>
    private string _basePlaylistSubtitle = string.Empty;

    public MainViewModel(AppHost host, IDialogService dialogs, bool waveformModeDiagnostics = false,
        bool restoreSessionOnStartup = true)
    {
        _host = host;
        _dialogs = dialogs;
        _dispatcher = Dispatcher.CurrentDispatcher;
        _restoreSessionOnStartup = restoreSessionOnStartup;
        _playMode = Settings.PlaybackMode;
        // 直接赋字段：初始化时不应触发切换回调（否则会写设置并尝试加载空路径）。
        // 诊断开关（--waveform）只覆盖本次进程，因此不改写 Settings.SeekBarMode。
        _isWaveformMode = waveformModeDiagnostics || Settings.SeekBarMode == SeekBarMode.Waveform;

        Sources = [];
        _sourcesView = CollectionViewSource.GetDefaultView(Sources);
        _sourcesView.GroupDescriptions.Add(new PropertyGroupDescription(nameof(SourceNodeViewModel.Section)));

        Tracks = new BulkObservableCollection<TrackRowViewModel>();
        _tracksView = new ListCollectionView(Tracks);
        TracksView = _tracksView;

        _groupedTracksView = new ListCollectionView(Tracks);
        _groupedTracksView.GroupDescriptions.Add(CreateAlbumGroupDescription());
        GroupedTracksView = _groupedTracksView;

        Devices = [];
        Presets = new ObservableCollection<ColumnPreset>(Settings.ColumnPresets);

        _positionTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(200), DispatcherPriority.Background,
            OnPositionTick, _dispatcher);
        _positionTimer.Stop();
        _statusTimer = new DispatcherTimer(TimeSpan.FromSeconds(4), DispatcherPriority.Background, OnStatusTimerTick, _dispatcher);
        _statusTimer.Stop();
        _watcherTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(900), DispatcherPriority.Background,
            OnWatcherTick, _dispatcher);
        _watcherTimer.Stop();
        _settingsTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(800), DispatcherPriority.Background,
            OnSettingsTimerTick, _dispatcher);
        _settingsTimer.Stop();
        // 仅在切换耗时超过 70 ms 时才显示加载遮罩，避免小列表瞬时切换闪烁与无谓帧延迟。
        _loadingOverlayTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(70), DispatcherPriority.Render,
            OnLoadingOverlayTimerTick, _dispatcher);
        _loadingOverlayTimer.Stop();
        // Typing must not re-run the whole filter for every keystroke on large libraries.
        _filterTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(180), DispatcherPriority.Background,
            OnFilterTimerTick, _dispatcher);
        _filterTimer.Stop();

        _host.Player.StateChanged += OnPlayerStateChanged;
        _host.Player.PlaybackEnded += OnPlaybackEnded;
        _host.Watcher.Changed += OnLibraryFileChanged;
        _host.DeviceMonitor.DevicesChanged += OnAudioDevicesChanged;
        _host.SystemMediaControls.CommandReceived += OnSystemMediaCommand;

        ShowAlbumPanel = Settings.ShowAlbumPanel;
        // 音量上限按模式计算：先把模式下拉同步到设置，再做音量初始化，
        // 否则启动瞬间 CurrentOutputMode 还是默认的共享模式，会按共享上限算一次错误增益。
        _suppressOutputApply = true;
        try
        {
            OutputModeIndex = Settings.OutputMode == OutputMode.Exclusive ? 1 : 0;
        }
        finally
        {
            _suppressOutputApply = false;
        }

        InitializeVolumeState();
        _suppressThemeApply = true;
        ThemeIndex = (int)Settings.Theme;
        _suppressThemeApply = false;
        OutputDescription = _host.Player.OutputDescription;
        StatusMessage = "就绪";
    }

    public AppSettings Settings => _host.Settings.Current;
    public ObservableCollection<SourceNodeViewModel> Sources { get; }
    public ICollectionView SourcesView => _sourcesView;
    public BulkObservableCollection<TrackRowViewModel> Tracks { get; }
    public ICollectionView TracksView { get; }
    public ICollectionView GroupedTracksView { get; }
    public HashSet<TrackRowViewModel> SelectedRows { get; } = [];

    [ObservableProperty]
    private SourceNodeViewModel? _selectedSource;

    [ObservableProperty]
    private TrackRowViewModel? _selectedRow;

    [ObservableProperty]
    private string _playlistTitle = "媒体库";

    [ObservableProperty]
    private string _playlistSubtitle = string.Empty;

    [ObservableProperty]
    private bool _isBusy;

    /// <summary>
    /// True while a source switch is loading (source query, row build, view rebuild). Drives the
    /// loading overlay; it is reference-counted so queued switches keep the overlay up instead of
    /// hiding and re-showing it (which would flash on fast consecutive selections).
    /// </summary>
    [ObservableProperty]
    private bool _isLoading;

    [ObservableProperty]
    private bool _showAlbumPanel = true;

    partial void OnShowAlbumPanelChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowPlaylistAlbumPanel));
        if (_suppressSettingsWriteBack)
        {
            return;
        }

        Settings.ShowAlbumPanel = value;
        QueueSettingsSave();
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStatusHint))]
    private string _statusMessage = "就绪";

    /// <summary>
    /// True while a transient status message (scan progress, import result, error …) should
    /// be shown in the status bar. "就绪" is the resting state and stays hidden: the left
    /// side already shows either the current track or "就绪" itself.
    /// </summary>
    public bool HasStatusHint =>
        !string.IsNullOrWhiteSpace(StatusMessage) &&
        !string.Equals(StatusMessage, "就绪", StringComparison.Ordinal);

    public event EventHandler? SettingsRequested;

    /// <summary>
    /// Raised once at startup when the last played track was selected without playback,
    /// so the window can scroll that row into view after the layout is applied.
    /// </summary>
    public event EventHandler<TrackRowViewModel>? SelectionRestored;

    /// <summary>
    /// Raised when <see cref="RefreshCurrentSourceAsync"/> restores <see cref="SelectedRows"/>,
    /// so the window can synchronize the active list control's selection.
    /// </summary>
    public event EventHandler? SelectedRowsRestored;

    [RelayCommand]
    private void ToggleAlbumPanel() => ShowAlbumPanel = !ShowAlbumPanel;

    [RelayCommand]
    private void OpenSettings() => SettingsRequested?.Invoke(this, EventArgs.Empty);

    // =====================================================================
    // Startup
    // =====================================================================

    public async Task InitializeAsync(bool loadInitialSource = true)
    {
        RefreshVisualizer();
        if (IsNowPlayingChordsVisible)
        {
            ProbeChordEngineStatusInBackground();
        }

        var stopwatch = Stopwatch.StartNew();
        await ReloadSourcesAsync();
        if (_isDisposed)
        {
            return;
        }

        _host.Logger.Info($"Sources loaded in {stopwatch.ElapsedMilliseconds} ms.");

        var watchedFolders = await Task.Run(() => _host.LibraryRepository.GetFoldersAsync());
        if (_isDisposed)
        {
            return;
        }

        _host.Watcher.Start(watchedFolders);

        if (loadInitialSource)
        {
            var startupSource = ResolveStartupSource();
            // Remember the playlist id before SelectSourceAsync writes the newly selected
            // playlist back into settings; only that exact playlist may restore a selection.
            var restorePlaylistId = Settings.RestoreLastPlaylist ? Settings.LastPlaylistId : null;
            await SelectSourceAsync(startupSource);
            if (_isDisposed)
            {
                return;
            }

            if (restorePlaylistId is { } playlistId)
            {
                RestoreLastPlayedSelection(playlistId);
            }

            _host.Logger.Info($"Initial playlist loaded in {stopwatch.ElapsedMilliseconds} ms total.");
        }

        // Older scans could cache rows whose tag read failed (no duration, no album/artist).
        // Those rows are marked stale by the scanner, so a single background scan repairs
        // them even when the user has disabled automatic startup scanning.
        var incomplete = 0;
        try
        {
            incomplete = await Task.Run(() => _host.LibraryRepository.GetIncompleteTrackCountAsync());
        }
        catch (Exception ex)
        {
            _host.Logger.Warn($"Checking cached metadata quality failed: {ex.Message}");
        }

        if (_isDisposed)
        {
            return;
        }

        if (incomplete > 0)
        {
            _host.Logger.Info($"Metadata repair required for {incomplete} tracks; starting background scan.");
        }

        if (incomplete > 0 || Settings.AutoScanOnStartup)
        {
            _ = ScanLibraryAsync(silent: true, repair: incomplete > 0);
        }
    }

    private SourceNodeViewModel? ResolveStartupSource()
    {
        if (Settings.RestoreLastPlaylist && Settings.LastPlaylistId is { } lastId)
        {
            var last = Sources.FirstOrDefault(s => s.Kind == SourceKind.Playlist && s.Playlist?.Id == lastId);
            if (last is not null)
            {
                return last;
            }
        }

        return Sources.FirstOrDefault();
    }

    /// <summary>
    /// Selects the last played track in the playlist restored at startup without starting
    /// playback. The window scrolls the row into view after applying its layout.
    /// </summary>
    private void RestoreLastPlayedSelection(long playlistId)
    {
        if (!_restoreSessionOnStartup || _isDisposed || !Settings.RestoreLastPlaylist)
        {
            return;
        }

        var path = Settings.LastPlayedTrackPath;
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        // Only the playlist that was actually restored may select a row; if it has been
        // deleted or replaced, leave the new source unselected.
        if (SelectedSource is not { Kind: SourceKind.Playlist } source || source.Playlist?.Id != playlistId)
        {
            return;
        }

        var row = Tracks.FirstOrDefault(r =>
            string.Equals(r.Track.Path, path, StringComparison.OrdinalIgnoreCase));
        if (row is null)
        {
            _host.Logger.Info($"Last played track is not in the restored playlist: {path}");
            return;
        }

        SelectedRow = row;
        _host.Logger.Info($"Restored last played row: {path}");
        SelectionRestored?.Invoke(this, row);
    }

    public async Task ReloadSourcesPublicAsync() => await ReloadSourcesAsync();

    private async Task ReloadSourcesAsync()
    {
        if (_isDisposed)
        {
            return;
        }

        var previous = SelectedSource;
        var (folders, playlists, folderCounts, playlistCounts, libraryCount) = await Task.Run(async () =>
        {
            var f = await _host.LibraryRepository.GetFoldersAsync();
            var p = await _host.PlaylistRepository.GetPlaylistsAsync();
            var fc = await _host.LibraryRepository.GetFolderTrackCountsAsync();
            var pc = await _host.PlaylistRepository.GetPlaylistCountsAsync(p);
            var lc = await _host.LibraryRepository.GetLibraryTrackCountAsync();
            return (f, p, fc, pc, lc);
        });

        if (_isDisposed)
        {
            return;
        }

        _suppressSourceSelection = true;
        try
        {
            Sources.Clear();
            Sources.Add(new SourceNodeViewModel(SourceKind.Library, "全部音乐") { Count = libraryCount });
            foreach (var folder in folders)
            {
                folderCounts.TryGetValue(folder.Id, out var count);
                Sources.Add(new SourceNodeViewModel(SourceKind.Folder, folder.DisplayName)
                {
                    Folder = folder,
                    Count = count
                });
            }

            foreach (var playlist in playlists)
            {
                playlistCounts.TryGetValue(playlist.Id, out var count);
                Sources.Add(new SourceNodeViewModel(SourceKind.Playlist, playlist.Name)
                {
                    Playlist = playlist,
                    Count = count
                });
            }
        }
        finally
        {
            _suppressSourceSelection = false;
        }

        LibrarySummary = $"媒体库 {libraryCount:N0} 首 · {folders.Count} 个文件夹 · {playlists.Count} 个播放列表";

        if (previous is not null)
        {
            SetSelectedSourceSilently(Sources.FirstOrDefault(s => s.Matches(previous)));
        }

        SetSelectedSourceSilently(SelectedSource ?? Sources.FirstOrDefault());
        if (_activeSource is not null)
        {
            // The source nodes are replaced on every reload; keep tracking the displayed one so
            // layout persistence still reaches the right destination (and its playlist object).
            // If the active source was deleted and is no longer in Sources, clear _activeSource
            // instead of falling back to SelectedSource so the subsequent switch does not overwrite
            // Settings.LibraryLayout with the deleted playlist's layout.
            _activeSource = Sources.FirstOrDefault(s => s.Matches(_activeSource));
        }

        _sourcesView.Refresh();

        // 媒体库数据可能刚发生变化（扫描、标签写入完成后都会走到这里），
        // 让标签补全候选缓存下次重新查询；晚一拍刷新不影响编辑功能。
        _host.TagSuggestions.Invalidate();
    }

    private void SetSelectedSourceSilently(SourceNodeViewModel? node)
    {
        _suppressSourceSelection = true;
        try
        {
            SelectedSource = node;
        }
        finally
        {
            _suppressSourceSelection = false;
        }
    }

    private async Task UpdateCountsAsync()
    {
        if (_isDisposed)
        {
            return;
        }

        var playlists = Sources.Where(s => s.Kind == SourceKind.Playlist && s.Playlist is not null)
            .Select(s => s.Playlist!)
            .ToList();
        var (libraryCount, folderCounts, playlistCounts) = await Task.Run(async () =>
        {
            var lc = await _host.LibraryRepository.GetLibraryTrackCountAsync();
            var fc = await _host.LibraryRepository.GetFolderTrackCountsAsync();
            var pc = await _host.PlaylistRepository.GetPlaylistCountsAsync(playlists);
            return (lc, fc, pc);
        });

        if (_isDisposed)
        {
            return;
        }

        var libraryNode = Sources.FirstOrDefault(s => s.Kind == SourceKind.Library);
        if (libraryNode is not null)
        {
            libraryNode.Count = libraryCount;
        }

        foreach (var node in Sources)
        {
            if (node.Kind == SourceKind.Folder && node.Folder is not null &&
                folderCounts.TryGetValue(node.Folder.Id, out var count))
            {
                node.Count = count;
            }
            else if (node.Kind == SourceKind.Playlist && node.Playlist is not null &&
                     playlistCounts.TryGetValue(node.Playlist.Id, out var playlistCount))
            {
                node.Count = playlistCount;
            }
        }

        LibrarySummary = $"媒体库 {libraryCount:N0} 首 · {Sources.Count(s => s.Kind == SourceKind.Folder)} 个文件夹 · " +
                         $"{Sources.Count(s => s.Kind == SourceKind.Playlist)} 个播放列表";
    }

    // =====================================================================
    // Source selection, track loading & playlist CRUD
    // =====================================================================

    partial void OnSelectedSourceChanged(SourceNodeViewModel? value)
    {
        if (_suppressSourceSelection || value is null)
        {
            return;
        }

        _ = SelectSourceAsync(value);
    }

    private void BeginLoading()
    {
        _loadingRequestCount++;
        if (_loadingRequestCount == 1 && !IsLoading)
        {
            _loadingOverlayTimer.Stop();
            _loadingOverlayTimer.Start();
        }
    }

    private void OnLoadingOverlayTimerTick(object? sender, EventArgs e)
    {
        _loadingOverlayTimer.Stop();
        if (!_isDisposed && _loadingRequestCount > 0)
        {
            IsLoading = true;
        }
    }

    private void EndLoading()
    {
        if (_loadingRequestCount > 0)
        {
            _loadingRequestCount--;
        }

        if (_loadingRequestCount == 0)
        {
            _loadingOverlayTimer.Stop();
            IsLoading = false;
        }
    }

    public async Task SelectSourceAsync(SourceNodeViewModel? source)
    {
        if (source is null || _isDisposed)
        {
            return;
        }

        var loadVersion = Interlocked.Increment(ref _sourceLoadVersion);
        var applied = false;
        BeginLoading();
        var switchStopwatch = Stopwatch.StartNew();
        double gateMilliseconds = 0;
        double databaseMilliseconds = 0;
        try
        {
            await _selectionGate.WaitAsync();
            try
            {
                if (_isDisposed || loadVersion != Volatile.Read(ref _sourceLoadVersion))
                {
                    return;
                }

                gateMilliseconds = switchStopwatch.Elapsed.TotalMilliseconds;

                // Always persist to the source that is still on screen without mutating CurrentLayout
                // (destination != null skips redundant OnCurrentLayoutChanged / RebuildGroupedView).
                if (_activeSource is not null)
                {
                    PersistCurrentLayout(null, destination: _activeSource);
                }

                var sourceChanged = !IsSameSource(_activeSource, source);
                SetSelectedSourceSilently(source);

                var loadStopwatch = Stopwatch.StartNew();
                // Microsoft.Data.Sqlite's async API actually completes synchronously, so awaiting
                // the query on the dispatcher would freeze the overlay animation for the whole
                // read. Run it on the pool instead; SQLite connections are not thread-affine.
                var tracks = await Task.Run(() => LoadTracksForSourceAsync(source));
                databaseMilliseconds = loadStopwatch.Elapsed.TotalMilliseconds;

                if (_isDisposed ||
                    loadVersion != Volatile.Read(ref _sourceLoadVersion) ||
                    !IsSameSource(source, SelectedSource))
                {
                    return;
                }

                // 仅在曲目量较大或加载遮罩已显示时让出一帧绘制遮罩动画；小列表直接切入下一阶段。
                if (tracks.Count > 250 || IsLoading)
                {
                    await Dispatcher.Yield(DispatcherPriority.Render);
                }

                if (_isDisposed ||
                    loadVersion != Volatile.Read(ref _sourceLoadVersion) ||
                    !IsSameSource(source, SelectedSource))
                {
                    return;
                }

                var newLayout = source.Kind == SourceKind.Playlist && source.Playlist is not null
                    ? ViewLayoutFactory.Deserialize(source.Playlist.ViewLayoutJson)
                    : ViewLayoutFactory.Normalize(Settings.LibraryLayout.Clone());

                applied = await ApplyTracksAsync(tracks, source, newLayout, databaseMilliseconds, loadVersion);
                if (!applied || _isDisposed)
                {
                    return;
                }

                if (sourceChanged)
                {
                    ClearPreQueueAnchor();
                }

                _activeSource = source;
                if (source.Kind == SourceKind.Playlist && source.Playlist is not null)
                {
                    Settings.LastPlaylistId = source.Playlist.Id;
                }

                QueueSettingsSave();
            }
            finally
            {
                _selectionGate.Release();
            }

            if (applied && !_isDisposed)
            {
                _ = RefreshStaleTracksAsync(force: true);
            }
        }
        catch (Exception ex)
        {
            _host.Logger.Error("Selecting source failed", ex);
            if (!_isDisposed)
            {
                if (!applied && _activeSource is not null && loadVersion == Volatile.Read(ref _sourceLoadVersion))
                {
                    var activeNode = Sources.FirstOrDefault(s => s.Matches(_activeSource)) ?? _activeSource;
                    SetSelectedSourceSilently(activeNode);
                }

                SetStatus($"加载失败：{ex.Message}");
            }
        }
        finally
        {
            EndLoading();
            _host.Logger.Info(
                $"List switch overlay: '{source.Name}' visible={switchStopwatch.Elapsed.TotalMilliseconds:F1}ms, " +
                $"gateWait={gateMilliseconds:F1}ms, dbLoad={databaseMilliseconds:F1}ms");
        }
    }

    private async Task<IReadOnlyList<Track>> LoadTracksForSourceAsync(SourceNodeViewModel source)
    {
        return source.Kind switch
        {
            SourceKind.Folder when source.Folder is not null =>
                await _host.LibraryRepository.GetLibraryTracksAsync(source.Folder.Id),
            SourceKind.Playlist when source.Playlist is not null =>
                await _host.PlaylistRepository.GetPlaylistTracksAsync(source.Playlist),
            _ => await _host.LibraryRepository.GetLibraryTracksAsync()
        };
    }

    /// <summary>
    /// Builds the row view models off the UI thread. <see cref="TrackRowViewModel"/> is plain
    /// managed state (no DependencyObject / dispatcher affinity), so constructing thousands of
    /// rows does not need the UI thread; the caller applies the playing-row state afterwards.
    /// </summary>
    private static List<TrackRowViewModel> BuildTrackRows(IReadOnlyList<Track> tracks)
    {
        var rows = new List<TrackRowViewModel>(tracks.Count);
        for (var i = 0; i < tracks.Count; i++)
        {
            rows.Add(new TrackRowViewModel(tracks[i], i + 1));
        }

        return rows;
    }

    /// <summary>
    /// Replaces the visible tracks and rebuilds both collection views for a source switch. The work
    /// is staged (row build → collection swap → layout → sort/filter refresh → window column
    /// rebuild) and the dispatcher is allowed to render the loading overlay between the stages, so
    /// a slow switch never looks frozen.
    /// </summary>
    private async Task<bool> ApplyTracksAsync(
        IReadOnlyList<Track> tracks,
        SourceNodeViewModel source,
        PlaylistViewLayout? newLayout = null,
        double databaseMilliseconds = 0,
        long? expectedLoadVersion = null)
    {
        var switchStopwatch = Stopwatch.StartNew();
        _shuffleOrder = null;

        // Resolve the requested order before going to the background: the sorted row list is
        // handed to the collection views as-is (see ApplyViewGrouping), so the views never have to
        // sort on the dispatcher. That sort used to be the dominant cost of a switch and blocked
        // the loading overlay for hundreds of milliseconds.
        var sortLayout = newLayout ?? CurrentLayout;
        var groupedView = GroupByAlbum && PlaylistSortPolicy.SupportsAlbumGrouping(sortLayout.SortColumn);
        var primarySort = BuildPrimarySort(sortLayout);
        var sortDescriptions = groupedView ? BuildGroupedSort(primarySort, sortLayout) : primarySort;

        List<TrackRowViewModel> rows;
        double buildRowsMilliseconds;
        double sortRowsMilliseconds;
        if (tracks.Count <= 64)
        {
            var buildStopwatch = Stopwatch.StartNew();
            var built = BuildTrackRows(tracks);
            buildRowsMilliseconds = buildStopwatch.Elapsed.TotalMilliseconds;

            var sortStopwatch = Stopwatch.StartNew();
            rows = TrackRowSorter.Sort(built, sortDescriptions);
            sortRowsMilliseconds = sortStopwatch.Elapsed.TotalMilliseconds;
        }
        else
        {
            (rows, buildRowsMilliseconds, sortRowsMilliseconds) = await Task.Run(() =>
            {
                var buildStopwatch = Stopwatch.StartNew();
                var built = BuildTrackRows(tracks);
                var buildMilliseconds = buildStopwatch.Elapsed.TotalMilliseconds;

                var sortStopwatch = Stopwatch.StartNew();
                var sorted = TrackRowSorter.Sort(built, sortDescriptions);
                var sortMilliseconds = sortStopwatch.Elapsed.TotalMilliseconds;

                return (sorted, buildMilliseconds, sortMilliseconds);
            });
        }
        var backgroundMilliseconds = switchStopwatch.Elapsed.TotalMilliseconds;

        if (_isDisposed ||
            (expectedLoadVersion is { } expected && expected != Volatile.Read(ref _sourceLoadVersion)) ||
            !IsSameSource(source, SelectedSource))
        {
            return false;
        }

        // 仅在加载遮罩可见或大列表场景下让出渲染帧；小列表免去多余 16 ms 等待。
        if (rows.Count > 250 || IsLoading)
        {
            await Dispatcher.Yield(DispatcherPriority.Render);
        }

        if (_isDisposed ||
            (expectedLoadVersion is { } expectedAfterYield && expectedAfterYield != Volatile.Read(ref _sourceLoadVersion)) ||
            !IsSameSource(source, SelectedSource))
        {
            return false;
        }

        // Re-read CurrentRow AFTER Task.Run and Yield so stopping or switching tracks while rows
        // were building never resurrects the old track.
        var previousPlaying = CurrentRow;
        var playingPath = previousPlaying?.Track.Path;
        if (!string.IsNullOrEmpty(playingPath))
        {
            var playingIndex = rows.FindIndex(row =>
                string.Equals(row.Track.Path, playingPath, StringComparison.OrdinalIgnoreCase));
            if (playingIndex >= 0)
            {
                var row = rows[playingIndex];
                if (!ReferenceEquals(previousPlaying, row))
                {
                    previousPlaying!.IsPlaying = false;
                }

                row.IsPlaying = true;
                CurrentRow = row;
                // The row was rebuilt (for example after a metadata repair scan), so refresh
                // the now-playing panel from the new track data instead of the stale row.
                UpdateNowPlayingMetadata(row);
                var coverChanged = HasNowPlayingCoverChanged(previousPlaying!.Track, row.Track);
                if (coverChanged)
                {
                    BeginNowPlayingCoverLoad(row.Track);
                }

                if (coverChanged || previousPlaying.Track.DurationMs != row.Track.DurationMs)
                {
                    BeginNowPlayingBpmLoad(row.Track);
                }
            }
        }

        double replaceAllMilliseconds;
        double layoutMilliseconds;
        double sortMilliseconds;
        double filterMilliseconds;
        double groupedRefreshMilliseconds;
        double tracksRefreshMilliseconds;
        double viewRefreshMilliseconds;

        // Drop stale selection references from the previous list BEFORE entering DeferRefresh():
        // SelectedRow is TwoWay-bound to TrackGrid.SelectedItem and GroupedList.SelectedItem whose
        // ItemsSource are ListCollectionViews. Clearing SelectedRow while a view is inside
        // DeferRefresh() makes WPF's Selector.SetCurrentToSelected() call MoveCurrentToPosition(),
        // which throws InvalidOperationException.
        SelectedRow = null;
        foreach (var selected in SelectedRows)
        {
            selected.IsSelected = false;
        }

        SelectedRows.Clear();

        // Both views stay deferred across the swap and the descriptor/filter updates: the Reset
        // produced by ReplaceAll and every SortDescriptions/GroupDescriptions/Filter change would
        // otherwise each trigger a full re-sort/re-group of the list (the dominant cost). The two
        // scopes are disposed explicitly so the log can attribute the refresh cost to each view.
        var groupedViewDefer = _groupedTracksView.DeferRefresh();
        var tracksViewDefer = _tracksView.DeferRefresh();
        try
        {
            // One Reset instead of Clear() + N×Add(): every intermediate notification made both
            // collection views (and the DataGrid) re-run their sorting/filtering/regeneration work.
            Tracks.ReplaceAll(rows);
            ResetVisibleGroupCovers();
            _tracksVersion++;
            replaceAllMilliseconds = switchStopwatch.Elapsed.TotalMilliseconds;

            // Apply the new layout only after the swap: OnCurrentLayoutChanged rebuilds the grouped
            // row cells, and doing that on the old rows would waste the rebuild on rows that are
            // about to be replaced.
            if (newLayout is not null)
            {
                CurrentLayout = newLayout;
            }

            PlaylistTitle = source.Kind switch
            {
                SourceKind.Library => "媒体库",
                SourceKind.Folder => source.Folder?.DisplayName ?? source.Name,
                _ => source.Name
            };
            _basePlaylistSubtitle = BuildSubtitle(source, tracks.Count);
            layoutMilliseconds = switchStopwatch.Elapsed.TotalMilliseconds;

            // The rows are already ordered: switch the views to "collection order" mode and only
            // (re)apply the grouping. Letting ApplySortAndGrouping run here would re-sort the whole
            // list on the dispatcher and make the optimization pointless.
            _viewUsesCollectionOrder = true;
            ApplyViewGrouping();

            // The swapped rows are brand-new view models with an empty cell layout. When the
            // layout object itself did not change (for example the scan-triggered refresh that
            // reuses the current layout), nothing else rebuilds the grouped cells, leaving the
            // album list's rows blank until the next layout change. Rebuild them here: the
            // signature includes _tracksVersion, so this always runs after a swap.
            RebuildGroupedView();
            sortMilliseconds = switchStopwatch.Elapsed.TotalMilliseconds;
            ApplyFilterDescriptors();
            filterMilliseconds = switchStopwatch.Elapsed.TotalMilliseconds;
        }
        finally
        {
            // Refresh the album list first (it is the visible view when grouping is active), then
            // the hidden flat DataGrid.
            groupedViewDefer.Dispose();
            groupedRefreshMilliseconds = switchStopwatch.Elapsed.TotalMilliseconds;
            tracksViewDefer.Dispose();
            tracksRefreshMilliseconds = switchStopwatch.Elapsed.TotalMilliseconds;
        }

        // Disposing the defer scopes above refreshes each view exactly once with the final state;
        // read the filtered visible count from the refreshed view instead of scanning Tracks again.
        UpdateFilterSummary(rebuildNowPlaying: false);

        // 必须在 DeferRefresh 释放之后再枚举视图刷新「正在播放」页右侧列表；
        // 不在「正在播放」页时会清空快照，避免持有上一批 TrackRowViewModel 导致内存滞留。
        RebuildNowPlayingPlaylist();
        viewRefreshMilliseconds = switchStopwatch.Elapsed.TotalMilliseconds;

        LayoutChanged?.Invoke(this, EventArgs.Empty);
        var layoutChangedMilliseconds = switchStopwatch.Elapsed.TotalMilliseconds;

        // 仅在遮罩可见时等一帧渲染完成后再淡出；无遮罩的快速切换直接完成。
        if (IsLoading)
        {
            await Dispatcher.Yield(DispatcherPriority.Render);
        }

        _host.Logger.Info(
            $"List switch: {source.Kind} '{source.Name}' rows={rows.Count}, " +
            $"dbLoad={databaseMilliseconds:F1}ms, " +
            $"buildRows={buildRowsMilliseconds:F1}ms, " +
            $"sortRows={sortRowsMilliseconds:F1}ms, " +
            $"replaceAll={replaceAllMilliseconds - backgroundMilliseconds:F1}ms, " +
            $"layout={layoutMilliseconds - replaceAllMilliseconds:F1}ms, " +
            $"sortGroup={sortMilliseconds - layoutMilliseconds:F1}ms, " +
            $"filter={filterMilliseconds - sortMilliseconds:F1}ms, " +
            $"groupedRefresh={groupedRefreshMilliseconds - filterMilliseconds:F1}ms, " +
            $"tracksRefresh={tracksRefreshMilliseconds - groupedRefreshMilliseconds:F1}ms, " +
            $"viewRefresh={viewRefreshMilliseconds - filterMilliseconds:F1}ms, " +
            $"columns={layoutChangedMilliseconds - viewRefreshMilliseconds:F1}ms, " +
            $"total={switchStopwatch.Elapsed.TotalMilliseconds:F1}ms");

        LogCoverMemory("list switch");
        return true;
    }

    private static bool HasNowPlayingCoverChanged(Track previous, Track next) =>
        !string.Equals(previous.Path, next.Path, StringComparison.OrdinalIgnoreCase) ||
        !string.Equals(previous.CoverKey, next.CoverKey, StringComparison.Ordinal) ||
        previous.FileSize != next.FileSize ||
        previous.ModifiedAtUtc != next.ModifiedAtUtc;

    private static string BuildSubtitle(SourceNodeViewModel source, int count)
    {
        return source.Kind switch
        {
            SourceKind.Library => $"{count:N0} 首歌曲",
            SourceKind.Folder => $"{count:N0} 首歌曲 · {source.Folder?.Path}",
            SourceKind.Playlist when source.Playlist?.IsSmart == true => $"智能播放列表 · {count:N0} 首",
            SourceKind.Playlist => $"{count:N0} 首歌曲",
            _ => $"{count:N0} 首歌曲"
        };
    }

    private static bool IsSameSource(SourceNodeViewModel? left, SourceNodeViewModel? right)
        => left is not null
           && right is not null
           && left.Kind == right.Kind
           && left.Playlist?.Id == right.Playlist?.Id
           && left.Folder?.Id == right.Folder?.Id;

    private bool IsRowSelected(TrackRowViewModel row) => SelectedRows.Contains(row);

    [RelayCommand]
    private async Task NewPlaylistAsync()
    {
        var name = _dialogs.AskText("新建播放列表", "播放列表名称", "新播放列表");
        if (string.IsNullOrWhiteSpace(name))
        {
            return;
        }

        if (PlaylistNameExists(name))
        {
            _dialogs.Info($"已经存在名为“{name}”的播放列表，请换一个名称。");
            return;
        }

        await Task.Run(() => _host.PlaylistRepository.CreatePlaylistAsync(name, PlaylistKind.Normal, null));
        await ReloadSourcesAsync();
        var node = Sources.LastOrDefault(s => s.Kind == SourceKind.Playlist && s.Playlist?.Name == name);
        if (node is not null)
        {
            await SelectSourceAsync(node);
        }

        SetStatus($"已创建播放列表：{name}");
    }

    private bool PlaylistNameExists(string name, long? exceptPlaylistId = null) =>
        Sources.Any(s => s.Kind == SourceKind.Playlist &&
                         s.Playlist is not null &&
                         s.Playlist.Id != exceptPlaylistId &&
                         string.Equals(s.Playlist.Name, name.Trim(), StringComparison.OrdinalIgnoreCase));

    [RelayCommand]
    private async Task NewSmartPlaylistAsync()
    {
        var definition = _dialogs.EditSmartPlaylist("新建智能播放列表", new SmartPlaylistDefinition
        {
            Rules = [new SmartRule { Field = "artist", Operator = "contains", Value = string.Empty }]
        });
        if (definition is null)
        {
            return;
        }

        var name = _dialogs.AskText("智能播放列表名称", "名称", "智能播放列表");
        if (string.IsNullOrWhiteSpace(name))
        {
            return;
        }

        if (PlaylistNameExists(name))
        {
            _dialogs.Info($"已经存在名为“{name}”的播放列表，请换一个名称。");
            return;
        }

        await Task.Run(() => _host.PlaylistRepository.CreatePlaylistAsync(name, PlaylistKind.Smart, definition));
        await ReloadSourcesAsync();
        var node = Sources.LastOrDefault(s => s.Kind == SourceKind.Playlist && s.Playlist?.Name == name);
        if (node is not null)
        {
            await SelectSourceAsync(node);
        }

        SetStatus($"已创建智能播放列表：{name}");
    }

    [RelayCommand]
    private Task EditSmartRulesAsync() => EditSmartRulesCoreAsync(SelectedSource);

    /// <summary>
    /// 左侧来源列表右键菜单：明确作用于右键命中的播放列表。
    /// 右键不再切换 <see cref="SelectedSource"/>（切换会同步重建数千行，阻塞菜单弹出）。
    /// </summary>
    public Task EditSmartRulesFromMenuAsync(SourceNodeViewModel? node) => EditSmartRulesCoreAsync(node);

    private async Task EditSmartRulesCoreAsync(SourceNodeViewModel? source)
    {
        if (source?.Playlist is not { IsSmart: true } playlist)
        {
            return;
        }

        var wasActive = IsSameSource(source, SelectedSource) || IsSameSource(source, _activeSource);
        var definition = _dialogs.EditSmartPlaylist(playlist.Name, playlist.GetSmartDefinition());
        if (definition is null)
        {
            return;
        }

        await Task.Run(() => _host.PlaylistRepository.UpdatePlaylistRulesAsync(playlist.Id, definition));
        await ReloadSourcesAsync();

        // 只有正在浏览这个智能播放列表时才需要刷新右侧歌曲列表；
        // 编辑其它来源的规则不应让当前列表重载。
        if (wasActive)
        {
            await RefreshCurrentSourceAsync(preserveSelection: true);
        }

        SetStatus("智能播放列表条件已更新");
    }

    [RelayCommand]
    private Task RenamePlaylistAsync() => RenamePlaylistCoreAsync(SelectedSource);

    /// <summary>左侧来源列表右键菜单：作用于右键命中的播放列表，不要求它当前被选中。</summary>
    public Task RenamePlaylistFromMenuAsync(SourceNodeViewModel? node) => RenamePlaylistCoreAsync(node);

    private async Task RenamePlaylistCoreAsync(SourceNodeViewModel? source)
    {
        if (source?.IsRemovablePlaylist != true || source.Playlist is null)
        {
            SetStatus("默认播放列表或媒体库不能重命名");
            return;
        }

        var name = _dialogs.AskText("重命名播放列表", "名称", source.Playlist.Name);
        if (string.IsNullOrWhiteSpace(name) || name == source.Playlist.Name)
        {
            return;
        }

        if (PlaylistNameExists(name, source.Playlist.Id))
        {
            _dialogs.Info($"已经存在名为“{name}”的播放列表，请换一个名称。");
            return;
        }

        var trimmedName = name.Trim();
        var wasActive = IsSameSource(source, SelectedSource) || IsSameSource(source, _activeSource);
        await Task.Run(() => _host.PlaylistRepository.RenamePlaylistAsync(source.Playlist.Id, trimmedName));
        await ReloadSourcesAsync();
        if (wasActive)
        {
            PlaylistTitle = trimmedName;
        }

        SetStatus("播放列表已重命名");
    }

    [RelayCommand]
    private Task DeletePlaylistAsync() => DeletePlaylistCoreAsync(SelectedSource);

    /// <summary>左侧来源列表右键菜单：作用于右键命中的播放列表，不要求它当前被选中。</summary>
    public Task DeletePlaylistFromMenuAsync(SourceNodeViewModel? node) => DeletePlaylistCoreAsync(node);

    private async Task DeletePlaylistCoreAsync(SourceNodeViewModel? source)
    {
        if (source?.IsRemovablePlaylist != true || source.Playlist is null)
        {
            SetStatus("默认播放列表不能删除");
            return;
        }

        var wasActive = IsSameSource(source, SelectedSource) || IsSameSource(source, _activeSource);
        if (!_dialogs.Confirm($"确定删除播放列表“{source.Playlist.Name}”吗？文件不会被删除。"))
        {
            return;
        }

        await Task.Run(() => _host.PlaylistRepository.DeletePlaylistAsync(source.Playlist.Id));
        await ReloadSourcesAsync();

        // 删除的是当前正在浏览的播放列表时才回退到媒体库；删除其它播放列表不应打断当前列表。
        if (wasActive)
        {
            await SelectSourceAsync(Sources.FirstOrDefault());
        }

        SetStatus("播放列表已删除");
    }

    /// <summary>
    /// 按给定顺序重排左侧来源列表中的播放列表节点（默认播放列表除外）并持久化。
    /// 只移动 <see cref="Sources"/> 尾部连续的播放列表节点，不重建集合，因此当前选中来源保持不变；
    /// 写库失败时重新加载来源列表，回退到数据库里的原顺序。
    /// </summary>
    public async Task ReorderPlaylistsAsync(IReadOnlyList<Playlist> orderedPlaylists)
    {
        if (orderedPlaylists.Count == 0 || _isDisposed)
        {
            return;
        }

        var playlistNodes = Sources.Where(s => s.Kind == SourceKind.Playlist && s.Playlist is not null).ToList();
        if (playlistNodes.Count != orderedPlaylists.Count)
        {
            _host.Logger.Warn($"Playlist reorder ignored: {orderedPlaylists.Count} ordered vs {playlistNodes.Count} in sources.");
            return;
        }

        var orderedNodes = orderedPlaylists
            .Select(playlist => playlistNodes.FirstOrDefault(node => node.Playlist!.Id == playlist.Id))
            .ToList();
        if (orderedNodes.Any(node => node is null))
        {
            _host.Logger.Warn("Playlist reorder ignored: ordered playlist is not present in sources.");
            return;
        }

        // ReloadSourcesAsync 会把所有播放列表放在文件夹节点之后，这里再确认一次连续性，
        // 避免在异常布局下用 Move 打乱“媒体库 / 播放列表”分组。
        var firstIndex = Sources.IndexOf(playlistNodes[0]);
        for (var i = 0; i < playlistNodes.Count; i++)
        {
            if (firstIndex < 0 || firstIndex + i >= Sources.Count || !ReferenceEquals(Sources[firstIndex + i], playlistNodes[i]))
            {
                _host.Logger.Warn("Playlist reorder ignored: playlist nodes are not contiguous in sources.");
                return;
            }
        }

        var selected = SelectedSource;
        _suppressSourceSelection = true;
        try
        {
            for (var i = 0; i < orderedNodes.Count; i++)
            {
                var node = orderedNodes[i]!;
                var currentIndex = Sources.IndexOf(node);
                if (currentIndex != firstIndex + i)
                {
                    Sources.Move(currentIndex, firstIndex + i);
                }
            }

            _sourcesView.Refresh();

            // 分组刷新可能让 ListBox 暂时清空 SelectedItem，这里把来源选择恢复回来。
            if (!ReferenceEquals(SelectedSource, selected))
            {
                SetSelectedSourceSilently(selected);
            }
        }
        finally
        {
            _suppressSourceSelection = false;
        }

        try
        {
            var orderedIds = orderedNodes.Select(node => node!.Playlist!.Id).ToList();
            await Task.Run(() => _host.PlaylistRepository.UpdatePlaylistOrderAsync(orderedIds));
            var sortOrder = 1;
            foreach (var node in orderedNodes)
            {
                var playlist = node!.Playlist!;
                playlist.SortOrder = playlist.IsDefault ? 0 : sortOrder++;
            }

            SetStatus("播放列表顺序已保存");
        }
        catch (Exception ex)
        {
            _host.Logger.Error("Updating playlist order failed", ex);
            SetStatus($"保存播放列表顺序失败：{ex.Message}");
            await ReloadSourcesAsync();
        }
    }

    // =====================================================================
    // Status helpers & lifecycle
    // =====================================================================

    public void SetStatus(string message)
    {
        if (_isDisposed)
        {
            return;
        }

        StatusMessage = message;
        _statusTimer.Stop();
        _statusTimer.Start();
    }

    private void OnStatusTimerTick(object? sender, EventArgs e)
    {
        if (_isDisposed)
        {
            return;
        }

        _statusTimer.Stop();
        StatusMessage = IsScanning ? StatusMessage : "就绪";
    }

    private void QueueSettingsSave()
    {
        if (_isDisposed)
        {
            return;
        }

        _settingsTimer.Stop();
        _settingsTimer.Start();
    }

    private void OnSettingsTimerTick(object? sender, EventArgs e)
    {
        if (_isDisposed)
        {
            return;
        }

        _settingsTimer.Stop();
        _ = _host.Settings.SaveAsync();
    }

    private static void CancelCts(ref CancellationTokenSource? slot)
    {
        var cts = Interlocked.Exchange(ref slot, null);
        SafeCancel(cts);
    }

    private static void SafeCancel(CancellationTokenSource? cts)
    {
        if (cts is null)
        {
            return;
        }

        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Owner task already finished and disposed the CTS.
        }
    }

    public async Task ShutdownAsync(PlaylistViewLayout? capturedLayout = null)
    {
        _positionTimer.Stop();
        _statusTimer.Stop();
        _watcherTimer.Stop();
        _settingsTimer.Stop();
        _loadingOverlayTimer.Stop();
        _filterTimer.Stop();
        _groupCoverTrimTimer?.Stop();
        await PersistCurrentLayoutAsync(capturedLayout, captureFromView: capturedLayout is null, updateCurrentLayout: false);
        // 音量在调节时已按“设备 + 模式”即时记忆（ADR-033）；这里只同步全局回落音量。
        Settings.Volume = Math.Clamp(Volume / 100.0, 0, 1);
        Settings.OutputMode = OutputModeIndex == 1 ? OutputMode.Exclusive : OutputMode.Shared;
        // 不在这里写 Settings.OutputDeviceId：下拉框可能展示的是回退后的默认设备，
        // 写回会覆盖用户记住的偏好设备。
        Settings.ShowAlbumPanel = ShowAlbumPanel;
        await _host.Settings.SaveAsync();

        // 可视化性能验收数据：平均 / 最大每帧分析耗时写进日志（ADR-023 §10）。
        var stats = _host.Spectrum.Stats;
        if (stats.Frames > 0)
        {
            _host.Logger.Info(
                $"Spectrum stats: frames={stats.Frames}, avg={stats.AverageMilliseconds:F3} ms, " +
                $"max={stats.MaxMilliseconds:F3} ms, rate={stats.SampleRate}Hz, bands={stats.BandCount}");
        }
    }

    public void Dispose()
    {
        if (_isDisposed)
        {
            return;
        }

        _isDisposed = true;
        _host.Player.StateChanged -= OnPlayerStateChanged;
        _host.Player.PlaybackEnded -= OnPlaybackEnded;
        _host.Watcher.Changed -= OnLibraryFileChanged;
        _host.DeviceMonitor.DevicesChanged -= OnAudioDevicesChanged;
        _host.SystemMediaControls.CommandReceived -= OnSystemMediaCommand;
        _positionTimer.Stop();
        _statusTimer.Stop();
        _watcherTimer.Stop();
        _settingsTimer.Stop();
        _loadingOverlayTimer.Stop();
        _filterTimer.Stop();
        _groupCoverTrimTimer?.Stop();
        CancelCts(ref _scanCts);
        CancelPlayOps();
        CancelWaveformLoad();
        CancelBpmOperations();
        // Do not dispose _selectionGate or _librarySyncGate: in-flight async operations may still
        // unwind through finally { gate.Release(); } during shutdown.
    }
}
