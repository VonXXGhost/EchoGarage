using System.ComponentModel;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using EchoGarage.App.Services;
using EchoGarage.Core.Abstractions;
using EchoGarage.Core.Models;
using EchoGarage.Core.Services;

namespace EchoGarage.App.ViewModels;

public sealed partial class MainViewModel
{
    private readonly DispatcherTimer _positionTimer;
    private long _playGeneration;
    private CancellationTokenSource? _playCts;
    private bool _isSeeking;
    private int _consecutiveFailures;
    private List<TrackRowViewModel>? _shuffleOrder;
    private TrackRowViewModel? _preQueueAnchorRow;
    private string? _preQueueAnchorPath;
    private int _preQueueAnchorIndex = -1;
    private readonly PlayQueue _playQueue = new();
    private readonly Dictionary<string, (string Title, string? Artist)> _queuedDisplayInfo =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Track> _queuedTracksByPath =
        new(StringComparer.OrdinalIgnoreCase);

    [ObservableProperty]
    private TrackRowViewModel? _currentRow;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PlayGlyph))]
    private bool _isPlaying;

    [ObservableProperty]
    private double _positionSeconds;

    [ObservableProperty]
    private double _durationSeconds;

    [ObservableProperty]
    private string _positionText = "0:00";

    [ObservableProperty]
    private string _durationText = "0:00";

    /// <summary>
    /// Slider maximum. Never zero: a Slider with Minimum == Maximum renders its thumb at
    /// the right edge (looks like a full progress bar) even when nothing is playing.
    /// </summary>
    public double SeekMaximum => DurationSeconds > 0 ? DurationSeconds : 1;

    partial void OnDurationSecondsChanged(double value) =>
        OnPropertyChanged(nameof(SeekMaximum));

    /// <summary>Sequential, random or single-track repeat playback; persisted in settings.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PlayModeLabel))]
    [NotifyPropertyChangedFor(nameof(PlayModeToolTip))]
    [NotifyPropertyChangedFor(nameof(IsShuffleEnabled))]
    [NotifyPropertyChangedFor(nameof(IsRepeatOneEnabled))]
    private PlaybackMode _playMode = PlaybackMode.Sequential;

    public bool IsShuffleEnabled => PlayMode == PlaybackMode.Shuffle;

    public bool IsRepeatOneEnabled => PlayMode == PlaybackMode.RepeatOne;

    public string PlayModeLabel => PlayMode switch
    {
        PlaybackMode.Shuffle => "随机",
        PlaybackMode.RepeatOne => "单曲循环",
        _ => "顺序"
    };

    public string PlayModeToolTip => PlayMode switch
    {
        PlaybackMode.Shuffle => "随机播放（点击切换为单曲循环）",
        PlaybackMode.RepeatOne => "单曲循环（点击切换为顺序播放）",
        _ => "顺序播放（点击切换为随机播放）"
    };

    partial void OnPlayModeChanged(PlaybackMode value)
    {
        // A new mode means the previous shuffled round is meaningless. The next "next" rebuilds it.
        _shuffleOrder = null;
        if (_suppressSettingsWriteBack)
        {
            return;
        }

        Settings.PlaybackMode = value;
        QueueSettingsSave();
        SetStatus(value switch
        {
            PlaybackMode.Shuffle => "已切换为随机播放",
            PlaybackMode.RepeatOne => "已切换为单曲循环",
            _ => "已切换为顺序播放"
        });
    }

    [RelayCommand]
    private void TogglePlayMode() =>
        PlayMode = PlayMode switch
        {
            PlaybackMode.Sequential => PlaybackMode.Shuffle,
            PlaybackMode.Shuffle => PlaybackMode.RepeatOne,
            _ => PlaybackMode.Sequential
        };

    public event EventHandler? CurrentRowChanged;

    public string PlayGlyph => IsPlaying ? "⏸" : "▶";

    public bool HasCurrentTrack => CurrentRow is not null || !string.IsNullOrEmpty(CurrentTitle) && CurrentTitle != "未在播放";

    partial void OnCurrentRowChanged(TrackRowViewModel? value)
    {
        OnPropertyChanged(nameof(HasCurrentTrack));
        OnPropertyChanged(nameof(ShowCoverPlaceholder));
        OnPropertyChanged(nameof(NowPlayingStatusText));
    }

    /// <summary>Used by the developer screenshot switch to show a realistic playing state.</summary>
    public async Task PlayPathForDiagnosticsAsync(string path)
    {
        for (var attempt = 0; attempt < 50 && Tracks.Count == 0; attempt++)
        {
            await Task.Delay(100);
        }

        var normalized = PathUtil.Normalize(path);
        var row = Tracks.FirstOrDefault(t => string.Equals(t.Track.Path, normalized, StringComparison.OrdinalIgnoreCase));
        if (row is not null)
        {
            await PlayRowAsync(row);
        }
        else if (File.Exists(normalized))
        {
            await HandleExternalFilesAsync([normalized]);
        }
    }

    /// <summary>Used by the developer diagnostics to verify seek behavior without UI input.</summary>
    public void SeekForDiagnostics(double seconds) => CommitSeek(seconds);

    // =====================================================================
    // Playback
    // =====================================================================

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task PlayPauseAsync()
    {
        try
        {
            var state = _host.Player.State;
            if (state == AudioPlaybackState.Loading)
            {
                // Still decoding / opening output for the active request; do not restart from 0:00.
                return;
            }

            if (state == AudioPlaybackState.Playing)
            {
                _host.Player.Pause();
                return;
            }

            if (state == AudioPlaybackState.Paused)
            {
                _host.Player.Play();
                return;
            }

            // Stopped (either by the user or by reaching the end): restart the current track.
            if (CurrentRow is not null && CurrentRow.IsPlayable)
            {
                await PlayRowCoreAsync(CurrentRow);
                return;
            }

            var target = SelectedRow ?? GetPlaybackOrder().FirstOrDefault();
            if (target is not null)
            {
                await PlayRowCoreAsync(target);
            }
        }
        catch (Exception ex)
        {
            SetStatus($"播放失败：{ex.Message}");
            _host.Logger.Error("PlayPause failed", ex);
        }
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task PlayRowAsync(TrackRowViewModel? row) => PlayRowCoreAsync(row, preserveQueueAnchor: false);

    private async Task PlayRowCoreAsync(TrackRowViewModel? row, bool preserveQueueAnchor = false)
    {
        if (row is null || _isDisposed)
        {
            return;
        }

        if (!row.IsPlayable)
        {
            SetStatus($"文件不存在或无法访问：{row.Track.Path}");
            return;
        }

        if (!preserveQueueAnchor)
        {
            ClearPreQueueAnchor();
        }

        var generation = Interlocked.Increment(ref _playGeneration);
        var playCts = new CancellationTokenSource();
        var previousCts = Interlocked.Exchange(ref _playCts, playCts);
        // Never dispose previousCts here: the superseded LoadAsync owns and disposes its own CTS
        // in finally once it observes cancellation.
        SafeCancel(previousCts);

        if (CurrentRow is not null && !ReferenceEquals(CurrentRow, row))
        {
            CurrentRow.IsPlaying = false;
        }

        CurrentRow = row;
        row.IsPlaying = true;
        CurrentRowChanged?.Invoke(this, EventArgs.Empty);
        UpdateNowPlayingMetadata(row);
        BeginNowPlayingCoverLoad(row.Track);
        BeginNowPlayingBpmLoad(row.Track);
        RefreshNowPlayingChords();
        DurationSeconds = row.Track.DurationMs / 1000.0;
        DurationText = DisplayFormatter.Duration(row.Track.DurationMs);
        PositionSeconds = 0;
        // 切歌立刻丢弃上一首的波形；新曲目的分析在解码成功后再开始，避免和加载抢 IO。
        CancelWaveformLoad();
        // 波形模式下从切歌那一刻就显示占位动画，覆盖解码 + 分析开始前的空窗，
        // 而不是等 StartWaveformLoad 才亮起来（两者之间通常还有数百毫秒）。
        if (IsWaveformMode && !row.IsMissing)
        {
            IsWaveformLoading = true;
        }

        var token = playCts.Token;
        try
        {
            await _host.Player.LoadAsync(row.Track.Path, playWhenReady: true, token);
            if (generation != Volatile.Read(ref _playGeneration) || _isDisposed)
            {
                return;
            }

            IsPlaying = true;
            _positionTimer.Start();
            OutputDescription = _host.Player.OutputDescription;
            _consecutiveFailures = 0;
            var fallbackNotice = _host.Player.OutputFallbackNotice;
            SetStatus(string.IsNullOrWhiteSpace(fallbackNotice)
                ? $"正在播放：{row.Title}"
                : $"正在播放：{row.Title} · {fallbackNotice}");
            if (!string.Equals(Settings.LastPlayedTrackPath, row.Track.Path, StringComparison.OrdinalIgnoreCase))
            {
                Settings.LastPlayedTrackPath = row.Track.Path;
                QueueSettingsSave();
            }
            _ = Task.Run(async () =>
            {
                try
                {
                    await _host.LibraryRepository.RecordPlaybackAsync(row.Track.Path);
                }
                catch (Exception ex)
                {
                    _host.Logger.Debug($"Playback counter update failed: {ex.Message}");
                }
            });
            _ = LoadRowCoverAsync(row);
            // ADR-015：播放真正开始后才让分析器排队；服务在解码前还会等约 350 ms 给播放让路。
            StartWaveformLoad(row.Track.Path);
        }
        catch (OperationCanceledException) when (generation != Volatile.Read(ref _playGeneration) || token.IsCancellationRequested)
        {
            // 快速连切或停止时被新一轮播放请求取代，静默丢弃过时结果。
        }
        catch (Exception ex)
        {
            if (generation != Volatile.Read(ref _playGeneration) || _isDisposed)
            {
                return;
            }

            IsPlaying = false;
            // 播放失败时波形不会再开始加载，把占位动画收掉，避免进度条一直“转”。
            CancelWaveformLoad();
            _host.Logger.Error($"Cannot play {row.Track.Path}", ex);
            SetStatus($"无法播放 {row.FileName}：{ex.Message}");
            _consecutiveFailures++;
            if (_consecutiveFailures <= 3)
            {
                await PlayNextAsync();
            }
        }
        finally
        {
            Interlocked.CompareExchange(ref _playCts, null, playCts);
            playCts.Dispose();
        }
    }

    // =====================================================================
    // 临时待播队列（下一首播放 / 加入待播队列）
    // =====================================================================

    public int QueuedCount => _playQueue.Count;

    public bool HasQueuedTracks => _playQueue.Count > 0;

    public string QueueBadgeText => $"待播 {_playQueue.Count} 首";

    public string QueueToolTip
    {
        get
        {
            var items = _playQueue.Items;
            if (items.Count == 0)
            {
                return "待播队列为空";
            }

            var limit = Math.Min(items.Count, 8);
            var lines = new List<string>(limit + 2);
            for (var i = 0; i < limit; i++)
            {
                var path = items[i];
                var display = _queuedDisplayInfo.TryGetValue(path, out var info)
                    ? (string.IsNullOrWhiteSpace(info.Artist) ? info.Title : $"{info.Title} — {info.Artist}")
                    : MediaPath.DisplayFileName(path);
                lines.Add($"{i + 1}. {display}");
            }

            if (items.Count > limit)
            {
                lines.Add($"… 还有 {items.Count - limit} 首");
            }

            lines.Add("点击可管理待播队列");
            return string.Join(Environment.NewLine, lines);
        }
    }

    public void EnqueueNext(IReadOnlyList<TrackRowViewModel> rows)
    {
        var added = EnqueueRows(rows, next: true);
        if (added > 0)
        {
            SetStatus($"已加入 {added} 首到下一首播放（待播共 {QueuedCount} 首）");
        }
    }

    public void EnqueueLast(IReadOnlyList<TrackRowViewModel> rows)
    {
        var added = EnqueueRows(rows, next: false);
        if (added > 0)
        {
            SetStatus($"已加入 {added} 首到待播队列（待播共 {QueuedCount} 首）");
        }
    }

    [RelayCommand]
    private void ClearQueue()
    {
        _playQueue.Clear();
        _queuedDisplayInfo.Clear();
        _queuedTracksByPath.Clear();
        NotifyQueueChanged();
        SetStatus("已清空待播队列");
    }

    private int EnqueueRows(IReadOnlyList<TrackRowViewModel> rows, bool next)
    {
        var paths = new List<string>();
        foreach (var row in rows)
        {
            if (row is null || row.IsMissing || string.IsNullOrWhiteSpace(row.Track.Path))
            {
                continue;
            }

            var normalized = PathUtil.TryNormalize(row.Track.Path, out var resolved)
                ? resolved
                : row.Track.Path.Trim();
            paths.Add(normalized);
            _queuedDisplayInfo[normalized] = (row.Title, row.Artist);
            _queuedTracksByPath[normalized] = row.Track;
        }

        if (paths.Count == 0)
        {
            return 0;
        }

        if (next)
        {
            _playQueue.EnqueueNext(paths);
        }
        else
        {
            _playQueue.EnqueueLast(paths);
        }

        NotifyQueueChanged();
        return paths.Count;
    }

    private void NotifyQueueChanged()
    {
        OnPropertyChanged(nameof(QueuedCount));
        OnPropertyChanged(nameof(HasQueuedTracks));
        OnPropertyChanged(nameof(QueueBadgeText));
        OnPropertyChanged(nameof(QueueToolTip));
    }

    private void ClearPreQueueAnchor()
    {
        _preQueueAnchorRow = null;
        _preQueueAnchorPath = null;
        _preQueueAnchorIndex = -1;
    }

    private void RememberPreQueueAnchorIfNeeded()
    {
        if (_preQueueAnchorPath is not null || CurrentRow is null)
        {
            return;
        }

        var order = GetPlaybackOrder();
        var index = FindRowIndex(order, CurrentRow);
        if (index >= 0)
        {
            _preQueueAnchorRow = order[index];
            _preQueueAnchorPath = order[index].Track.Path;
            _preQueueAnchorIndex = index;
        }
    }

    private void RemovePathsFromQueue(IEnumerable<string> removedPaths)
    {
        var normalizedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in removedPaths)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            normalizedSet.Add(PathUtil.TryNormalize(raw, out var normalized) ? normalized : raw.Trim());
        }

        if (normalizedSet.Count == 0)
        {
            return;
        }

        var changed = false;
        for (var i = _playQueue.Count - 1; i >= 0; i--)
        {
            if (normalizedSet.Contains(_playQueue.Items[i]))
            {
                _playQueue.RemoveAt(i);
                changed = true;
            }
        }

        foreach (var key in normalizedSet)
        {
            if (_queuedDisplayInfo.Remove(key))
            {
                changed = true;
            }

            if (_queuedTracksByPath.Remove(key))
            {
                changed = true;
            }
        }

        if (_preQueueAnchorPath is not null && normalizedSet.Contains(_preQueueAnchorPath))
        {
            _preQueueAnchorRow = null;
            _preQueueAnchorPath = null;
        }

        if (changed)
        {
            NotifyQueueChanged();
        }
    }

    private void RemapMovedPathInQueue(string oldPath, string newPath)
    {
        if (string.IsNullOrWhiteSpace(oldPath) || string.IsNullOrWhiteSpace(newPath))
        {
            return;
        }

        var oldKey = PathUtil.TryNormalize(oldPath, out var normalizedOld) ? normalizedOld : oldPath.Trim();
        var newKey = PathUtil.TryNormalize(newPath, out var normalizedNew) ? normalizedNew : newPath.Trim();
        if (string.Equals(oldKey, newKey, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var items = _playQueue.Items.ToList();
        var replaced = false;
        for (var i = 0; i < items.Count; i++)
        {
            if (string.Equals(items[i], oldKey, StringComparison.OrdinalIgnoreCase))
            {
                items[i] = newKey;
                replaced = true;
            }
        }

        if (replaced)
        {
            _playQueue.Clear();
            _playQueue.EnqueueLast(items);
        }

        if (_queuedDisplayInfo.Remove(oldKey, out var displayInfo))
        {
            _queuedDisplayInfo[newKey] = displayInfo;
            replaced = true;
        }

        if (_queuedTracksByPath.Remove(oldKey, out var cachedTrack))
        {
            var remapped = cachedTrack.Clone();
            remapped.Path = newKey;
            _queuedTracksByPath[newKey] = remapped;
            replaced = true;
        }

        if (_preQueueAnchorPath is not null &&
            string.Equals(_preQueueAnchorPath, oldKey, StringComparison.OrdinalIgnoreCase))
        {
            _preQueueAnchorPath = newKey;
            _preQueueAnchorRow = null;
        }

        if (replaced)
        {
            NotifyQueueChanged();
        }
    }

    private void UpdateQueuedTrackMetadata(Track updated)
    {
        if (string.IsNullOrWhiteSpace(updated.Path))
        {
            return;
        }

        var key = PathUtil.TryNormalize(updated.Path, out var normalized) ? normalized : updated.Path.Trim();
        var isInQueue = _queuedTracksByPath.ContainsKey(key) ||
                        _queuedDisplayInfo.ContainsKey(key) ||
                        _playQueue.Items.Contains(key, StringComparer.OrdinalIgnoreCase);
        if (!isInQueue)
        {
            return;
        }

        _queuedTracksByPath[key] = updated;
        _queuedDisplayInfo[key] = (updated.DisplayTitle, updated.Artist);
        NotifyQueueChanged();
    }

    private static int FindRowIndex(
        IReadOnlyList<TrackRowViewModel> rows,
        TrackRowViewModel? target,
        string? fallbackPath = null)
    {
        if (target is not null)
        {
            for (var i = 0; i < rows.Count; i++)
            {
                if (ReferenceEquals(rows[i], target))
                {
                    return i;
                }
            }
        }

        var path = target?.Track.Path ?? fallbackPath;
        if (!string.IsNullOrEmpty(path))
        {
            for (var i = 0; i < rows.Count; i++)
            {
                if (string.Equals(rows[i].Track.Path, path, StringComparison.OrdinalIgnoreCase))
                {
                    return i;
                }
            }
        }

        return -1;
    }

    private static bool IsSameRow(TrackRowViewModel left, TrackRowViewModel? right) =>
        right is not null &&
        (ReferenceEquals(left, right) ||
         string.Equals(left.Track.Path, right.Track.Path, StringComparison.OrdinalIgnoreCase));

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task PlayNextAsync()
    {
        while (_playQueue.TryDequeueNext(out var queuedPath))
        {
            var stillQueued = _playQueue.Items.Contains(queuedPath, StringComparer.OrdinalIgnoreCase);
            _queuedTracksByPath.TryGetValue(queuedPath, out var cachedTrack);
            if (!stillQueued)
            {
                _queuedDisplayInfo.Remove(queuedPath);
                _queuedTracksByPath.Remove(queuedPath);
            }

            NotifyQueueChanged();

            var targetRow = Tracks.FirstOrDefault(r =>
                string.Equals(r.Track.Path, queuedPath, StringComparison.OrdinalIgnoreCase));
            var inCurrentTracks = targetRow is not null;
            if (targetRow is null)
            {
                var resolvedTrack = await Task.Run(async () =>
                {
                    var track = cachedTrack ?? await _host.LibraryRepository.GetTrackByPathAsync(queuedPath);
                    if (track is null && _host.Media.Exists(queuedPath))
                    {
                        var physicalPath = _host.Media.ResolvePlayablePath(queuedPath);
                        track = new Track
                        {
                            Path = queuedPath,
                            Title = MediaPath.DisplayFileName(queuedPath),
                            ModifiedAtUtc = File.GetLastWriteTimeUtc(physicalPath),
                            FileSize = new FileInfo(physicalPath).Length
                        };
                    }

                    if (track is null || !_host.Media.Exists(track.Path))
                    {
                        return null;
                    }

                    return track;
                });

                if (_isDisposed)
                {
                    return;
                }

                if (resolvedTrack is null)
                {
                    continue;
                }

                targetRow = new TrackRowViewModel(resolvedTrack, 0);
            }
            else if (targetRow.IsMissing)
            {
                continue;
            }

            if (!inCurrentTracks)
            {
                RememberPreQueueAnchorIfNeeded();
            }

            await PlayRowCoreAsync(targetRow, preserveQueueAnchor: !inCurrentTracks);
            return;
        }

        if (PlayMode == PlaybackMode.Shuffle)
        {
            await PlayNextShuffleAsync();
            return;
        }

        var order = GetPlaybackOrder();
        if (order.Count == 0)
        {
            return;
        }

        var index = FindRowIndex(order, CurrentRow);
        if (index < 0 && (_preQueueAnchorRow is not null || _preQueueAnchorPath is not null || _preQueueAnchorIndex >= 0))
        {
            index = FindRowIndex(order, _preQueueAnchorRow, _preQueueAnchorPath);
            if (index < 0 && _preQueueAnchorIndex >= 0)
            {
                // The original anchor track was removed; resume from the item that slid into its slot.
                index = Math.Min(_preQueueAnchorIndex, order.Count) - 1;
            }

            ClearPreQueueAnchor();
        }

        if (index < 0 || index + 1 >= order.Count)
        {
            // End of the playable list: there is nothing to continue with, so return to the
            // idle state exactly like pressing Stop instead of leaving a stopped track displayed.
            Stop();
            return;
        }

        await PlayRowCoreAsync(order[index + 1]);
    }

    /// <summary>
    /// Random playback: walks one shuffled round of the current list. When the round ends a
    /// fresh round is shuffled across all N playable tracks (swapping slot 0 away from the track
    /// that just finished so it is never repeated back-to-back while staying in the new round).
    /// </summary>
    private async Task PlayNextShuffleAsync()
    {
        var playable = GetPlaybackOrder();
        if (playable.Count == 0)
        {
            return;
        }

        if (_shuffleOrder is null || _shuffleOrder.Count != playable.Count)
        {
            _shuffleOrder = ShuffleOrder.BuildRound(playable, CurrentRow);
        }

        var index = FindRowIndex(_shuffleOrder, CurrentRow);
        if (index < 0 && (_preQueueAnchorRow is not null || _preQueueAnchorPath is not null))
        {
            index = FindRowIndex(_shuffleOrder, _preQueueAnchorRow, _preQueueAnchorPath);
            ClearPreQueueAnchor();
        }

        if (index < 0)
        {
            // The current track is not part of the round (playback was started elsewhere):
            // rebuild the round around it and continue with the rest.
            _shuffleOrder = ShuffleOrder.BuildRound(playable, CurrentRow);
            index = FindRowIndex(_shuffleOrder, CurrentRow);
        }

        if (index + 1 < _shuffleOrder.Count)
        {
            await PlayRowCoreAsync(_shuffleOrder[index + 1]);
            return;
        }

        if (playable.Count == 1 && IsSameRow(playable[0], CurrentRow))
        {
            // A shuffled round with a single playable track has nothing else to continue with.
            Stop();
            return;
        }

        _shuffleOrder = BuildNextShuffleRound(playable, CurrentRow);
        await PlayRowCoreAsync(_shuffleOrder[0]);
    }

    /// <summary>
    /// Builds the next full shuffled round preserving all <paramref name="playable"/> tracks.
    /// When more than one track is playable and <paramref name="lastPlayed"/> lands at index 0,
    /// swaps index 0 with a random slot in <c>[1, count - 1]</c> to avoid back-to-back repeat
    /// without permanently shrinking subsequent rounds.
    /// </summary>
    internal static List<TrackRowViewModel> BuildNextShuffleRound(
        IReadOnlyList<TrackRowViewModel> playable,
        TrackRowViewModel? lastPlayed,
        Random? random = null)
    {
        var nextRound = ShuffleOrder.BuildRound(playable, current: null, random);
        if (nextRound.Count > 1 && lastPlayed is not null && IsSameRow(nextRound[0], lastPlayed))
        {
            var rng = random ?? Random.Shared;
            var swapIndex = rng.Next(1, nextRound.Count);
            (nextRound[0], nextRound[swapIndex]) = (nextRound[swapIndex], nextRound[0]);
        }

        return nextRound;
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task PlayPreviousAsync()
    {
        if (PlayMode == PlaybackMode.Shuffle && _shuffleOrder is { } shuffled && CurrentRow is { } current)
        {
            var shuffleIndex = FindRowIndex(shuffled, current);
            if (shuffleIndex < 0 && (_preQueueAnchorRow is not null || _preQueueAnchorPath is not null))
            {
                shuffleIndex = FindRowIndex(shuffled, _preQueueAnchorRow, _preQueueAnchorPath);
                ClearPreQueueAnchor();
            }

            if (shuffleIndex > 0)
            {
                await PlayRowCoreAsync(shuffled[shuffleIndex - 1]);
                return;
            }

            if (shuffleIndex == 0)
            {
                // First track of the round: restart it, like sequential mode at the list start.
                await PlayRowCoreAsync(current);
                return;
            }
        }

        var order = GetPlaybackOrder();
        if (order.Count == 0)
        {
            return;
        }

        var index = FindRowIndex(order, CurrentRow);
        if (index < 0 && (_preQueueAnchorRow is not null || _preQueueAnchorPath is not null))
        {
            index = FindRowIndex(order, _preQueueAnchorRow, _preQueueAnchorPath);
            ClearPreQueueAnchor();
        }

        if (index <= 0)
        {
            if (CurrentRow is not null)
            {
                await PlayRowCoreAsync(CurrentRow);
            }

            return;
        }

        await PlayRowCoreAsync(order[index - 1]);
    }

    [RelayCommand]
    private void Stop()
    {
        Interlocked.Increment(ref _playGeneration);
        ClearPreQueueAnchor();
        CancelPlayOps();
        _host.Player.Stop();
        _positionTimer.Stop();
        IsPlaying = false;
        PositionSeconds = 0;
        PositionText = "0:00";
        if (CurrentRow is not null)
        {
            CurrentRow.IsPlaying = false;
        }

        CurrentRow = null;
        CurrentRowChanged?.Invoke(this, EventArgs.Empty);
        CancelWaveformLoad();
        CancelBpmOperations();
        CurrentTitle = "未在播放";
        CurrentSubtitle = string.Empty;
        CurrentInfo = string.Empty;
        // Invalidate any in-flight cover decode and drop the artwork right away.
        _nowPlayingCoverVersion++;
        IsNowPlayingCoverLoading = false;
        CurrentCover = null;
        ClearNowPlayingGlow();
        ResetNowPlayingPageMetadata();
        OnPropertyChanged(nameof(HasCurrentTrack));
    }

    private List<TrackRowViewModel> GetPlaybackOrder()
    {
        var view = IsGroupedViewActive ? (ICollectionView)_groupedTracksView : _tracksView;
        return view.Cast<TrackRowViewModel>().Where(r => r.IsPlayable).ToList();
    }

    private void CancelPlayOps() => CancelCts(ref _playCts);

    private void OnPlayerStateChanged(object? sender, AudioPlaybackStateChangedEventArgs e)
    {
        if (_isDisposed)
        {
            return;
        }

        var generation = Volatile.Read(ref _playGeneration);
        _dispatcher.BeginInvoke(new Action(() =>
        {
            if (_isDisposed)
            {
                return;
            }

            if (e.SessionId != 0 && e.SessionId != _host.Player.PlaybackSessionId)
            {
                return;
            }

            if (generation != Volatile.Read(ref _playGeneration))
            {
                return;
            }

            var currentPath = CurrentRow?.Track.Path;
            if (!string.IsNullOrEmpty(e.TrackPath) &&
                !string.Equals(e.TrackPath, currentPath, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            switch (e.State)
            {
                case AudioPlaybackState.Playing:
                    IsPlaying = true;
                    _positionTimer.Start();
                    if (!string.IsNullOrWhiteSpace(e.Notice))
                    {
                        SetStatus(e.Notice);
                    }
                    break;
                case AudioPlaybackState.Paused:
                    _positionTimer.Stop();
                    IsPlaying = false;
                    break;
                case AudioPlaybackState.Stopped:
                    _positionTimer.Stop();
                    IsPlaying = false;
                    PositionSeconds = 0;
                    PositionText = "0:00";
                    if (!string.IsNullOrWhiteSpace(e.Error))
                    {
                        SetStatus($"播放出错：{e.Error}");
                    }

                    break;
            }

            UpdateNowPlayingOutputInfo();
            OutputDescription = _host.Player.OutputDescription;
            _host.SystemMediaControls.UpdatePlaybackState(
                e.State,
                canPlay: HasCurrentTrack || Tracks.Count > 0,
                canPause: HasCurrentTrack && e.State == AudioPlaybackState.Playing,
                canNext: Tracks.Count > 0 || HasQueuedTracks,
                canPrevious: Tracks.Count > 0);
        }), DispatcherPriority.Background);
    }

    private void OnSystemMediaCommand(object? sender, SystemMediaCommand command)
    {
        if (_isDisposed)
        {
            return;
        }

        _ = _dispatcher.BeginInvoke(new Action(async () =>
        {
            if (_isDisposed)
            {
                return;
            }

            try
            {
                switch (command)
                {
                    case SystemMediaCommand.Play:
                        if (_host.Player.State != AudioPlaybackState.Playing)
                        {
                            await PlayPauseCommand.ExecuteAsync(null);
                        }
                        break;
                    case SystemMediaCommand.Pause:
                        if (_host.Player.State == AudioPlaybackState.Playing)
                        {
                            _host.Player.Pause();
                        }
                        break;
                    case SystemMediaCommand.Stop:
                        StopCommand.Execute(null);
                        break;
                    case SystemMediaCommand.Next:
                        await PlayNextCommand.ExecuteAsync(null);
                        break;
                    case SystemMediaCommand.Previous:
                        await PlayPreviousCommand.ExecuteAsync(null);
                        break;
                }
            }
            catch (Exception ex)
            {
                _host.Logger.Warn($"Handling SMTC command {command} failed: {ex.Message}");
            }
        }));
    }

    private void OnPlaybackEnded(object? sender, EventArgs e)
    {
        if (_isDisposed)
        {
            return;
        }

        var generation = Volatile.Read(ref _playGeneration);
        var sessionId = _host.Player.PlaybackSessionId;
        var endedPath = _host.Player.CurrentTrackPath;
        _dispatcher.BeginInvoke(new Action(async () =>
        {
            if (_isDisposed)
            {
                return;
            }

            if (sessionId != 0 && sessionId != _host.Player.PlaybackSessionId)
            {
                return;
            }

            if (generation != Volatile.Read(ref _playGeneration))
            {
                return;
            }

            var currentRow = CurrentRow;
            if (currentRow is null)
            {
                return;
            }

            if (!string.IsNullOrEmpty(endedPath) &&
                !string.Equals(endedPath, currentRow.Track.Path, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            try
            {
                if (IsRepeatOneEnabled)
                {
                    // Single-track repeat: a natural end restarts the same track.
                    await PlayRowCoreAsync(currentRow, preserveQueueAnchor: _preQueueAnchorPath is not null);
                    return;
                }

                await PlayNextAsync();
            }
            catch (Exception ex)
            {
                _host.Logger.Error("Auto-advance after playback ended failed", ex);
                SetStatus($"自动切歌失败：{ex.Message}");
            }
        }), DispatcherPriority.Background);
    }

    private void OnPositionTick(object? sender, EventArgs e)
    {
        if (_isSeeking || _isDisposed)
        {
            return;
        }

        // 「正在播放」页的输出格式徽标：输出建立 / 重建后异步生效，跟着 200ms tick 对齐即可。
        UpdateNowPlayingOutputInfo();

        // 切歌时后台加载线程会持有播放器的锁（WASAPI 初始化 / 格式协商可能数百毫秒）。
        // 这里只取无阻塞快照：拿不到锁就跳过本帧，绝不让 UI 线程跟着卡住。
        if (!_host.Player.TryReadPlaybackSnapshot(out var state, out var position, out var duration))
        {
            return;
        }

        if (state is AudioPlaybackState.Playing or AudioPlaybackState.Paused)
        {
            if (duration > TimeSpan.Zero)
            {
                DurationSeconds = duration.TotalSeconds;
                DurationText = DisplayFormatter.Duration(duration);
            }

            PositionSeconds = Math.Clamp(position.TotalSeconds, 0, Math.Max(duration.TotalSeconds, 0.1));
            PositionText = DisplayFormatter.Duration(position);
            UpdateNowPlayingChordHeader(PositionSeconds);
        }
    }

    /// <summary>ADR-015 波形拖动中的预览：只移动时间文本，不真正 Seek。</summary>
    public void PreviewSeek(double seconds)
    {
        if (!_isSeeking)
        {
            return;
        }

        var target = Math.Clamp(seconds, 0, Math.Max(DurationSeconds, 0));
        PositionSeconds = target;
        PositionText = DisplayFormatter.Duration(TimeSpan.FromSeconds(target));
    }

    public void BeginSeek()
    {
        _isSeeking = true;
        if (_host.Player.TryReadPlaybackSnapshot(out var state, out var position, out var duration))
        {
            _host.Logger.Debug(
                $"Seek begin: playerPosition={position.TotalSeconds:F3}s playerDuration={duration.TotalSeconds:F3}s " +
                $"uiDuration={DurationSeconds:F3}s state={state}");
        }
        else
        {
            _host.Logger.Debug(
                $"Seek begin: playerPosition=(busy) playerDuration=(busy) " +
                $"uiDuration={DurationSeconds:F3}s state={_host.Player.State}");
        }
    }

    public void CancelSeek()
    {
        _isSeeking = false;
        if (_host.Player.TryReadPlaybackSnapshot(out var state, out var position, out _))
        {
            _host.Logger.Debug($"Seek cancelled: playerPosition={position.TotalSeconds:F3}s state={state}");
        }
        else
        {
            _host.Logger.Debug($"Seek cancelled: playerPosition=(busy) state={_host.Player.State}");
        }

        // Repaint the thumb from the real player position instead of the abandoned target.
        OnPositionTick(null, EventArgs.Empty);
    }

    public void CommitSeek(double seconds)
    {
        _isSeeking = false;
        var duration = DurationSeconds;
        var target = Math.Clamp(seconds, 0, Math.Max(duration, 0));
        if (_host.Player.TryReadPlaybackSnapshot(out var beforeState, out var beforePos, out _))
        {
            _host.Logger.Debug(
                $"Seek commit: requested={seconds:F3}s target={target:F3}s duration={duration:F3}s " +
                $"playerPosition={beforePos.TotalSeconds:F3}s state={beforeState}");
        }
        else
        {
            _host.Logger.Debug(
                $"Seek commit: requested={seconds:F3}s target={target:F3}s duration={duration:F3}s " +
                $"playerPosition=(busy) state={_host.Player.State}");
        }

        _host.Player.Seek(TimeSpan.FromSeconds(target));
        PositionSeconds = target;
        PositionText = DisplayFormatter.Duration(TimeSpan.FromSeconds(target));
        UpdateNowPlayingChordHeader(target);

        if (_host.Player.TryReadPlaybackSnapshot(out var afterState, out var afterPos, out _))
        {
            _host.Logger.Debug($"Seek applied: playerPosition={afterPos.TotalSeconds:F3}s state={afterState}");
        }
        else
        {
            _host.Logger.Debug($"Seek applied: playerPosition=(busy) state={_host.Player.State}");
        }
    }
}
