using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using EchoGarage.App.Services;
using EchoGarage.Core.Abstractions;
using EchoGarage.Core.Models;
using EchoGarage.Core.Services;

namespace EchoGarage.App.ViewModels;

public sealed partial class MainViewModel
{
    private int _nowPlayingChordVersion;
    private string? _nowPlayingChordTrackPath;
    private CancellationTokenSource? _chordWorkCts;
    private string? _lastChordKeyHeaderKey;
    private bool _lastChordKeyHeaderManual;
    private Func<double>? _livePlaybackPositionProvider;

    /// <summary>非阻塞实时 WASAPI 播放位置回调（仅在正常播放且未拖动进度条时返回真实音频时钟，供 <c>ChordTimelineView</c> 锁相环平滑推进）。</summary>
    public Func<double> LivePlaybackPositionProvider => _livePlaybackPositionProvider ??= () =>
        !_isSeeking &&
        _host.Player.TryReadPlaybackSnapshot(out var state, out var pos, out _) &&
        state == AudioPlaybackState.Playing
            ? pos.TotalSeconds
            : double.NaN;

    // =====================================================================
    // 「正在播放」页独立可视化形态与和弦分析状态（ADR-039）
    // =====================================================================

    /// <summary>「正在播放」页实际生效的可视化形态（与播放列表右侧窄栏独立解耦）。</summary>
    public NowPlayingVisualizerKind EffectiveNowPlayingVisualizerKind =>
        Settings.Visualization.ResolveNowPlayingKind();

    /// <summary>「正在播放」页底部可视化卡片是否显示。</summary>
    public bool ShowNowPlayingVizCard =>
        EffectiveNowPlayingVisualizerKind != NowPlayingVisualizerKind.None;

    /// <summary>「正在播放」页是否展示分段频谱图。</summary>
    public bool IsNowPlayingSpectrumVisible =>
        EffectiveNowPlayingVisualizerKind == NowPlayingVisualizerKind.Spectrum;

    /// <summary>「正在播放」页是否展示和弦进行可视化。</summary>
    public bool IsNowPlayingChordsVisible =>
        EffectiveNowPlayingVisualizerKind == NowPlayingVisualizerKind.Chords;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowChordNotInstalledState))]
    [NotifyPropertyChangedFor(nameof(ShowChordLoadingState))]
    [NotifyPropertyChangedFor(nameof(ShowChordErrorState))]
    [NotifyPropertyChangedFor(nameof(ShowChordTimelineState))]
    [NotifyPropertyChangedFor(nameof(ShowChordIdleEmptyState))]
    private ChordDisplayState _nowPlayingChordState = ChordDisplayState.Empty;

    [ObservableProperty]
    private ChordDisplaySettings _chordDisplaySettingsSnapshot = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowChordNotInstalledState))]
    [NotifyPropertyChangedFor(nameof(ShowChordLoadingState))]
    [NotifyPropertyChangedFor(nameof(ShowChordErrorState))]
    [NotifyPropertyChangedFor(nameof(ShowChordTimelineState))]
    [NotifyPropertyChangedFor(nameof(ShowChordIdleEmptyState))]
    private bool _isChordEngineInstalled;

    /// <summary>是否已至少完成一次真实磁盘引擎状态探测；探测完成前绝不误报“尚未安装”。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowChordNotInstalledState))]
    [NotifyPropertyChangedFor(nameof(ShowChordIdleEmptyState))]
    private bool _isChordEngineStatusChecked;

    /// <summary>正在异步核查引擎状态或读取 SQLite 和弦缓存期间为 true，防止切歌/初始化瞬间闪现“未安装”。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowChordNotInstalledState))]
    [NotifyPropertyChangedFor(nameof(ShowChordIdleEmptyState))]
    private bool _isCheckingChordCache;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowChordNotInstalledState))]
    [NotifyPropertyChangedFor(nameof(ShowChordLoadingState))]
    [NotifyPropertyChangedFor(nameof(ShowChordErrorState))]
    [NotifyPropertyChangedFor(nameof(ShowChordTimelineState))]
    [NotifyPropertyChangedFor(nameof(ShowChordIdleEmptyState))]
    private bool _isAnalyzingChords;

    [ObservableProperty]
    private double _chordAnalysisProgress;

    [ObservableProperty]
    private string _chordAnalysisStageText = "准备分析和弦…";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasChordError))]
    [NotifyPropertyChangedFor(nameof(ShowChordNotInstalledState))]
    [NotifyPropertyChangedFor(nameof(ShowChordLoadingState))]
    [NotifyPropertyChangedFor(nameof(ShowChordErrorState))]
    [NotifyPropertyChangedFor(nameof(ShowChordTimelineState))]
    [NotifyPropertyChangedFor(nameof(ShowChordIdleEmptyState))]
    private string _chordErrorMessage = string.Empty;

    public bool HasChordError => !string.IsNullOrWhiteSpace(ChordErrorMessage);

    [ObservableProperty]
    private string _nowPlayingChordKeyText = "未知调性";

    [ObservableProperty]
    private bool _isNowPlayingChordKeyManual;

    [ObservableProperty]
    private string _nowPlayingChordModulationBadge = string.Empty;

    [ObservableProperty]
    private bool _hasNowPlayingChordModulation;

    [ObservableProperty]
    private string _nowPlayingChordModulationTooltip = string.Empty;

    public bool ShowChordTimelineState => HasCurrentTrack && NowPlayingChordState.HasAnalysis;

    public bool ShowChordLoadingState => HasCurrentTrack && !NowPlayingChordState.HasAnalysis && IsAnalyzingChords;

    public bool ShowChordErrorState =>
        HasCurrentTrack && !NowPlayingChordState.HasAnalysis && !IsAnalyzingChords && HasChordError;

    public bool ShowChordNotInstalledState =>
        HasCurrentTrack &&
        !NowPlayingChordState.HasAnalysis &&
        !IsAnalyzingChords &&
        !IsCheckingChordCache &&
        !HasChordError &&
        IsChordEngineStatusChecked &&
        !IsChordEngineInstalled;

    public bool ShowChordIdleEmptyState => !HasCurrentTrack;

    public string ChordLayoutToggleText =>
        Settings.Visualization.Chords.LayoutMode == ChordLayoutMode.Timeline ? "时间轴" : "网格";

    public string ChordSimplifiedToggleText => Settings.Visualization.Chords.Simplified ? "精简" : "完整";

    public string ChordPrimaryToggleText =>
        Settings.Visualization.Chords.PrimaryLine == ChordPrimaryLine.RomanFirst ? "罗马优先" : "经典优先";

    public string ChordKeyBadgeTooltip => IsNowPlayingChordKeyManual
        ? "当前已手动锁定主调（清空缓存时保留）。点击可重新选择或恢复自动识别。"
        : "由和弦引擎识别的当前局部调性（数字模式按关系大调记级）。点击可手动校准主调。";

    /// <summary>在「正在播放」页切换频谱 / 和弦模式并持久化到设置（仅影响正在播放页，不改列表页右栏）。</summary>
    public void SwitchNowPlayingVisualizer(NowPlayingVisualizerKind kind)
    {
        if (Settings.Visualization.NowPlayingKind == kind)
        {
            return;
        }

        Settings.Visualization.NowPlayingKind = kind;
        QueueSettingsSave();
        RefreshVisualizer();
    }

    [RelayCommand]
    private void SwitchNowPlayingToSpectrum() => SwitchNowPlayingVisualizer(NowPlayingVisualizerKind.Spectrum);

    [RelayCommand]
    private void SwitchNowPlayingToChords() => SwitchNowPlayingVisualizer(NowPlayingVisualizerKind.Chords);

    [RelayCommand]
    private void ToggleChordLayoutMode()
    {
        Settings.Visualization.Chords.LayoutMode =
            Settings.Visualization.Chords.LayoutMode == ChordLayoutMode.MeasureGrid
                ? ChordLayoutMode.Timeline
                : ChordLayoutMode.MeasureGrid;
        QueueSettingsSave();
        RefreshChordDisplayPreferences();
    }

    [RelayCommand]
    private void ToggleChordSimplified()
    {
        Settings.Visualization.Chords.Simplified = !Settings.Visualization.Chords.Simplified;
        QueueSettingsSave();
        RefreshChordDisplayPreferences();
    }

    [RelayCommand]
    private void ToggleChordPrimaryLine()
    {
        Settings.Visualization.Chords.PrimaryLine =
            Settings.Visualization.Chords.PrimaryLine == ChordPrimaryLine.ClassicFirst
                ? ChordPrimaryLine.RomanFirst
                : ChordPrimaryLine.ClassicFirst;
        QueueSettingsSave();
        RefreshChordDisplayPreferences();
    }

    [RelayCommand]
    private void CancelCurrentChordAnalysis()
    {
        CancelChordOperations();
        ChordErrorMessage = "已取消本次和弦分析，可点击重试重新开始。";
    }

    [RelayCommand]
    private void RetryCurrentChordAnalysis()
    {
        if (CurrentRow is { } row)
        {
            RefreshNowPlayingChords(forceReanalyze: true);
        }
    }

    /// <summary>通知设置变更后刷新和弦显示参数快照（精简/完整、主副行、罗马数字大小写），零重算。</summary>
    public void RefreshChordDisplayPreferences()
    {
        ChordDisplaySettingsSnapshot = Settings.Visualization.Chords.Clone();
        OnPropertyChanged(nameof(ChordLayoutToggleText));
        OnPropertyChanged(nameof(ChordSimplifiedToggleText));
        OnPropertyChanged(nameof(ChordPrimaryToggleText));
        UpdateNowPlayingChordHeader(PositionSeconds, force: true);
    }

    /// <summary>启动后在后台探测一次引擎安装态（不阻塞主窗口显示），避免首次切到和弦视图时短暂误判未安装。</summary>
    internal void ProbeChordEngineStatusInBackground()
    {
        if (_isDisposed || IsChordEngineStatusChecked)
        {
            return;
        }

        _ = Task.Run(() =>
        {
            try
            {
                var installed = _host.ChordEngine.GetStatus().IsInstalled;
                if (_isDisposed)
                {
                    return;
                }

                _dispatcher.BeginInvoke(new Action(() =>
                {
                    if (_isDisposed)
                    {
                        return;
                    }

                    IsChordEngineInstalled = installed;
                    IsChordEngineStatusChecked = true;
                }), System.Windows.Threading.DispatcherPriority.Normal);
            }
            catch (Exception ex)
            {
                _host.Logger.Debug($"Background chord engine status probe failed: {ex.Message}");
            }
        });
    }

    /// <summary>设置页完成安装/卸载或清空和弦缓存后刷新状态；若正在播放页且处于和弦模式则按需立即拉起。</summary>
    public void RefreshChordEngineState(bool reloadCurrentTrack = true)
    {
        IsChordEngineInstalled = _host.ChordEngine.GetStatus().IsInstalled;
        IsChordEngineStatusChecked = true;
        if (reloadCurrentTrack)
        {
            _nowPlayingChordTrackPath = null;
            RefreshNowPlayingChords(forceReanalyze: false);
        }
    }

    /// <summary>
    /// 严格按需触发入口（ADR-039 §0 / §4）：
    /// 仅当「正在播放」页激活 + 可视化设为和弦 + 有当前曲目时才查缓存并在未命中时后台分析；
    /// 其它任何情况均取消进行中的任务、不加载引擎、零计算开销。
    /// </summary>
    public void RefreshNowPlayingChords(bool forceReanalyze = false)
    {
        OnPropertyChanged(nameof(ShowChordNotInstalledState));
        OnPropertyChanged(nameof(ShowChordLoadingState));
        OnPropertyChanged(nameof(ShowChordErrorState));
        OnPropertyChanged(nameof(ShowChordTimelineState));
        OnPropertyChanged(nameof(ShowChordIdleEmptyState));

        if (!IsNowPlayingPageActive || !IsNowPlayingChordsVisible)
        {
            CancelChordOperations();
            if (!IsNowPlayingChordsVisible &&
                Settings.ChordEngine.IdleUnloadSeconds != ChordEngineSettings.KeepUntilExit)
            {
                // 非“程序关闭前都保留”模式下，用户切离和弦可视化时立即释放后台推理子进程与显存。
                _ = Task.Run(() => _host.Chords.UnloadRuntimeAsync());
            }

            return;
        }

        if (!HasCurrentTrack || CurrentRow is not { } row || string.IsNullOrWhiteSpace(row.Track.Path))
        {
            CancelChordOperations();
            _nowPlayingChordTrackPath = null;
            NowPlayingChordState = ChordDisplayState.Empty;
            ChordErrorMessage = string.Empty;
            UpdateNowPlayingChordHeader(0, force: true);
            return;
        }

        var path = row.Track.Path;
        if (!forceReanalyze &&
            string.Equals(_nowPlayingChordTrackPath, path, StringComparison.OrdinalIgnoreCase) &&
            (NowPlayingChordState.HasAnalysis || IsAnalyzingChords || IsCheckingChordCache))
        {
            UpdateNowPlayingChordHeader(PositionSeconds, force: true);
            return;
        }

        CancelChordOperations();
        _nowPlayingChordTrackPath = path;
        NowPlayingChordState = ChordDisplayState.Empty;
        ChordErrorMessage = string.Empty;
        IsCheckingChordCache = true;
        UpdateNowPlayingChordHeader(0, force: true);

        var cts = new CancellationTokenSource();
        var prevCts = Interlocked.Exchange(ref _chordWorkCts, cts);
        SafeCancel(prevCts);
        var version = Interlocked.Increment(ref _nowPlayingChordVersion);

        _ = LoadOrAnalyzeNowPlayingChordsAsync(
            path,
            row.Track.FileSize,
            row.Track.ModifiedAtUtc,
            row.Track.DurationMs,
            forceReanalyze,
            version,
            cts);
    }

    /// <summary>供诊断开关 --chords 注入缓存/演示和弦快照以验证五主题视觉渲染。</summary>
    internal void ApplyDiagnosticChordState(ChordDisplayState state)
    {
        CancelChordOperations();
        IsChordEngineInstalled = true;
        IsChordEngineStatusChecked = true;
        IsCheckingChordCache = false;
        _nowPlayingChordTrackPath = CurrentRow?.Track.Path;
        ChordErrorMessage = string.Empty;
        NowPlayingChordState = state;
        RefreshChordDisplayPreferences();
        UpdateNowPlayingChordHeader(PositionSeconds, force: true);
    }

    public async Task SaveNowPlayingManualKeyAsync(string? manualKeyOverride)
    {
        if (CurrentRow is not { } row || string.IsNullOrWhiteSpace(row.Track.Path))
        {
            return;
        }

        var path = row.Track.Path;
        try
        {
            var updated = await _host.Chords.SaveManualKeyAsync(
                path,
                manualKeyOverride,
                row.Track.FileSize,
                row.Track.ModifiedAtUtc,
                row.Track.DurationMs);

            if (_isDisposed || !string.Equals(CurrentRow?.Track.Path, path, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            NowPlayingChordState = updated;
            UpdateNowPlayingChordHeader(PositionSeconds, force: true);
            SetStatus(string.IsNullOrWhiteSpace(updated.ManualKeyOverride)
                ? "已恢复自动识别调性"
                : $"已手动锁定主调：{ChordKeyHelper.FormatDisplayLabel(ChordKeyHelper.TryParse(updated.ManualKeyOverride))}");
        }
        catch (Exception ex)
        {
            _host.Logger.Warn($"Saving manual chord key failed for {path}: {ex.Message}");
            SetStatus($"保存调性校准失败：{ex.Message}");
        }
    }

    public void UpdateNowPlayingChordHeader(double positionSeconds, bool force = false)
    {
        if (!IsNowPlayingChordsVisible || !NowPlayingChordState.HasAnalysis)
        {
            if (force)
            {
                _lastChordKeyHeaderKey = null;
                _lastChordKeyHeaderManual = false;
                NowPlayingChordKeyText = "—";
                IsNowPlayingChordKeyManual = false;
                NowPlayingChordModulationBadge = string.Empty;
                HasNowPlayingChordModulation = false;
                NowPlayingChordModulationTooltip = string.Empty;
                OnPropertyChanged(nameof(ChordKeyBadgeTooltip));
            }

            return;
        }

        var posMs = Math.Max(0L, (long)Math.Round(positionSeconds * 1000.0));
        var activeKey = ChordTimelineQuery.ResolveKeyAt(
            NowPlayingChordState.KeySegments,
            NowPlayingChordState.ManualKeyOverride,
            posMs);
        var keyCanon = activeKey?.CanonicalName ?? string.Empty;
        var isManual = !string.IsNullOrWhiteSpace(NowPlayingChordState.ManualKeyOverride);

        if (!force &&
            string.Equals(_lastChordKeyHeaderKey, keyCanon, StringComparison.Ordinal) &&
            _lastChordKeyHeaderManual == isManual)
        {
            return;
        }

        _lastChordKeyHeaderKey = keyCanon;
        _lastChordKeyHeaderManual = isManual;

        var label = ChordKeyHelper.FormatDisplayLabel(activeKey);
        NowPlayingChordKeyText = isManual ? $"{label} · 手动" : label;
        IsNowPlayingChordKeyManual = isManual;
        OnPropertyChanged(nameof(ChordKeyBadgeTooltip));

        var modCount = ChordTimelineQuery.CountModulations(
            NowPlayingChordState.KeySegments,
            NowPlayingChordState.ManualKeyOverride);
        HasNowPlayingChordModulation = modCount > 0;
        NowPlayingChordModulationBadge = modCount > 0 ? $"转调 ×{modCount}" : string.Empty;
        NowPlayingChordModulationTooltip = modCount > 0
            ? BuildModulationTooltip(NowPlayingChordState.KeySegments)
            : string.Empty;
    }

    private async Task LoadOrAnalyzeNowPlayingChordsAsync(
        string path,
        long fileSize,
        DateTime modifiedAtUtc,
        long durationMs,
        bool forceReanalyze,
        int version,
        CancellationTokenSource cts)
    {
        var token = cts.Token;
        try
        {
            var engineStatus = await Task.Run(() => _host.ChordEngine.GetStatus(), token);
            if (!IsChordVersionCurrent(path, version, token))
            {
                return;
            }

            IsChordEngineInstalled = engineStatus.IsInstalled;
            IsChordEngineStatusChecked = true;

            if (!forceReanalyze)
            {
                var cached = await _host.Chords.GetCachedStateAsync(path, fileSize, modifiedAtUtc, durationMs, token);
                if (!IsChordVersionCurrent(path, version, token))
                {
                    return;
                }

                if (cached.HasAnalysis)
                {
                    NowPlayingChordState = cached;
                    ChordErrorMessage = string.Empty;
                    IsCheckingChordCache = false;
                    UpdateNowPlayingChordHeader(PositionSeconds, force: true);
                    _ = TryAutoFillMissingBpmFromChordsAsync(path, fileSize, modifiedAtUtc, durationMs, cached);
                    return;
                }
            }

            if (!engineStatus.IsInstalled)
            {
                NowPlayingChordState = ChordDisplayState.Empty;
                ChordErrorMessage = string.Empty;
                IsCheckingChordCache = false;
                return;
            }

            if (!_host.Media.Exists(path))
            {
                ChordErrorMessage = "当前歌曲文件不存在，无法分析和弦。";
                IsCheckingChordCache = false;
                return;
            }

            IsAnalyzingChords = true;
            IsCheckingChordCache = false;
            ChordAnalysisProgress = 0.02;
            ChordAnalysisStageText = "正在准备音频…";

            var progress = new Progress<ChordAnalysisProgress>(p =>
            {
                if (!IsChordVersionCurrent(path, version, token))
                {
                    return;
                }

                if (p.Fraction is >= 0 and <= 1)
                {
                    ChordAnalysisProgress = p.Fraction;
                }

                if (!string.IsNullOrWhiteSpace(p.Stage))
                {
                    ChordAnalysisStageText = p.Stage;
                }
            });

            var analyzed = await _host.Chords.AnalyzeAsync(
                path, fileSize, modifiedAtUtc, durationMs, forceReanalyze, progress, token);
            if (!IsChordVersionCurrent(path, version, token))
            {
                return;
            }

            NowPlayingChordState = analyzed;
            ChordErrorMessage = string.Empty;
            UpdateNowPlayingChordHeader(PositionSeconds, force: true);
            if (analyzed.Elapsed is { } elapsed)
            {
                SetStatus($"和弦分析完成：{analyzed.Chords.Count} 段（{analyzed.DeviceDescription} · {elapsed.TotalSeconds:0.0}s，已缓存）");
            }

            _ = TryAutoFillMissingBpmFromChordsAsync(path, fileSize, modifiedAtUtc, durationMs, analyzed);
        }
        catch (OperationCanceledException)
        {
            // Superseded by track switch, page switch, or user cancel.
        }
        catch (ChordAnalysisException ex)
        {
            if (!IsChordVersionCurrent(path, version, token))
            {
                return;
            }

            _host.Logger.Warn($"Chord analysis failed for {path}: {ex.Message}");
            ChordErrorMessage = ex.FriendlyMessage;
        }
        catch (Exception ex)
        {
            if (!IsChordVersionCurrent(path, version, token))
            {
                return;
            }

            _host.Logger.Error($"Unexpected chord analysis error for {path}", ex);
            ChordErrorMessage = $"和弦分析失败：{ex.Message}";
        }
        finally
        {
            if (ReferenceEquals(Interlocked.CompareExchange(ref _chordWorkCts, null, cts), cts))
            {
                IsAnalyzingChords = false;
                IsCheckingChordCache = false;
            }

            cts.Dispose();
        }
    }

    private async Task TryAutoFillMissingBpmFromChordsAsync(
        string path,
        long fileSize,
        DateTime modifiedAtUtc,
        long durationMs,
        ChordDisplayState chordState)
    {
        if (_isDisposed || !chordState.HasAnalysis)
        {
            return;
        }

        var hasBeats = chordState.BeatsMs is { Count: >= 5 };
        var hasDownbeats = chordState.Downbeats.Count >= 2;
        if (!hasBeats && !hasDownbeats)
        {
            return;
        }

        // 若该曲目当前已在 UI 加载出有效 BPM，直接短路，避免多余磁盘读取。
        if (string.Equals(_nowPlayingBpmLoadedPath, path, StringComparison.OrdinalIgnoreCase) &&
            NowPlayingBpmState.EffectiveBpm.HasValue)
        {
            return;
        }

        try
        {
            var updated = await Task.Run(async () =>
            {
                var totalDurationSec = durationMs > 0
                    ? durationMs / 1000.0
                    : chordState.Chords.Count > 0 ? chordState.Chords[^1].EndMs / 1000.0 : 0.0;

                var estimation = hasBeats
                    ? BeatThisPostProcessor.EstimateGlobalBpmFromBeatTimes(
                        chordState.BeatsMs!.Select(ms => ms / 1000.0).ToArray(),
                        totalDurationSec)
                    : BeatThisPostProcessor.EstimateGlobalBpmFromDownbeats(
                        chordState.Downbeats,
                        totalDurationSec);

                if (!estimation.IsReliable || !BpmFormatter.IsValid(estimation.Bpm))
                {
                    return null;
                }

                var derived = new BpmAnalysisResult(
                    Bpm: estimation.Bpm,
                    Confidence: estimation.Confidence,
                    Candidates: estimation.Candidates,
                    IsVariableTempoSuspected: estimation.IsVariableTempoSuspected,
                    AlgorithmId: "SheetSage2-Refined (beat-v7u)",
                    AlgorithmVersion: 1,
                    ExecutionProvider: string.IsNullOrWhiteSpace(chordState.DeviceDescription)
                        ? "和弦引擎"
                        : chordState.DeviceDescription,
                    Elapsed: chordState.Elapsed ?? TimeSpan.Zero,
                    IsReliable: true,
                    Note: estimation.Note)
                {
                    Segments = estimation.Segments,
                    DetectedSegmentCount = estimation.DetectedSegmentCount,
                    TooManyTempoChanges = estimation.TooManyTempoChanges
                };

                return await _host.Bpm.SaveDerivedMeasuredIfAbsentAsync(
                    path,
                    derived,
                    fileSize,
                    modifiedAtUtc,
                    durationMs).ConfigureAwait(false);
            });

            if (updated is not null && !_isDisposed)
            {
                ApplyChordDerivedBpmState(path, updated);
            }
        }
        catch (Exception ex)
        {
            _host.Logger.Debug($"Auto-filling BPM from chord beats skipped for {path}: {ex.Message}");
        }
    }

    private bool IsChordVersionCurrent(string path, int version, CancellationToken token) =>
        !_isDisposed &&
        !token.IsCancellationRequested &&
        IsNowPlayingPageActive &&
        IsNowPlayingChordsVisible &&
        version == Volatile.Read(ref _nowPlayingChordVersion) &&
        string.Equals(CurrentRow?.Track.Path, path, StringComparison.OrdinalIgnoreCase);

    private void CancelChordOperations()
    {
        Interlocked.Increment(ref _nowPlayingChordVersion);
        CancelCts(ref _chordWorkCts);
        IsAnalyzingChords = false;
        IsCheckingChordCache = false;
    }

    private static string BuildModulationTooltip(IReadOnlyList<KeySegment> segments)
    {
        var lines = new List<string> { "检出的局部调性分段：" };
        ParsedKey? prev = null;
        foreach (var seg in segments)
        {
            var parsed = ChordKeyHelper.TryParse(seg.Key);
            if (parsed is null)
            {
                continue;
            }

            var timeText = DisplayFormatter.Duration(seg.StartMs);
            var deltaSuffix = string.Empty;
            if (prev is not null)
            {
                var delta = ChordKeyHelper.ComputeSignedSemitoneDelta(prev.RelativeMajorPitchClass, parsed.RelativeMajorPitchClass);
                if (delta != 0)
                {
                    deltaSuffix = $"（{(delta > 0 ? "+" : string.Empty)}{delta} 半音）";
                }
            }

            lines.Add($"· {timeText}  {ChordKeyHelper.FormatDisplayLabel(parsed)}{deltaSuffix}");
            prev = parsed;
        }

        return string.Join("\n", lines);
    }
}
