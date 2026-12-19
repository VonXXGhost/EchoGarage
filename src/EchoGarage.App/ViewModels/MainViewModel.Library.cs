using System.Diagnostics;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using EchoGarage.Core.Abstractions;
using EchoGarage.Core.Models;
using EchoGarage.Core.Services;

namespace EchoGarage.App.ViewModels;

public sealed partial class MainViewModel
{
    private readonly DispatcherTimer _watcherTimer;
    private readonly SemaphoreSlim _librarySyncGate = new(1, 1);
    private readonly HashSet<string> _pendingWatchPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _pendingRescanFolders = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _pendingDeletedDirChecks = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTime> _suppressedWatchPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _activeSuppressedWatchPaths = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _scanCts;
    private bool _isProcessingWatchedChanges;
    private bool _libraryScanPending;
    private bool _refreshingTracks;
    private DateTime _lastTrackRefreshUtc = DateTime.MinValue;

    [ObservableProperty]
    private double _scanProgress;

    [ObservableProperty]
    private bool _isScanning;

    [ObservableProperty]
    private string _librarySummary = "媒体库 0 首";

    // =====================================================================
    // Library, scanning and file watching
    // =====================================================================

    [RelayCommand]
    private async Task AddLibraryFolderAsync()
    {
        var folder = _dialogs.PickFolder("选择要加入媒体库的文件夹");
        if (folder is null)
        {
            return;
        }

        try
        {
            var existingFolders = await Task.Run(() => _host.LibraryRepository.GetFoldersAsync());
            var overlapping = existingFolders.FirstOrDefault(f => PathUtil.FoldersOverlap(f.Path, folder));
            if (overlapping is not null &&
                !_dialogs.Confirm($"该文件夹与媒体库中已有的目录重叠：\n{overlapping.Path}\n\n重叠会导致同一批文件被重复扫描，仍要添加吗？"))
            {
                return;
            }

            var added = await Task.Run(() => _host.LibraryRepository.AddFolderAsync(folder));
            await ReloadSourcesAsync();
            var node = Sources.FirstOrDefault(s => s.Kind == SourceKind.Folder && s.Folder?.Id == added.Id);
            if (node is not null)
            {
                await SelectSourceAsync(node);
            }

            var updatedFolders = await Task.Run(() => _host.LibraryRepository.GetFoldersAsync());
            if (_isDisposed)
            {
                return;
            }

            _host.Watcher.Stop();
            _host.Watcher.Start(updatedFolders);
            await ScanFolderAsync(added);
        }
        catch (Exception ex)
        {
            _host.Logger.Error("Adding library folder failed", ex);
            _dialogs.Error($"添加文件夹失败：{ex.Message}");
        }
    }

    [RelayCommand]
    private async Task ScanLibraryAsync()
    {
        await ScanLibraryAsync(silent: false);
    }

    private async Task ScanLibraryAsync(bool silent, bool repair = false)
    {
        if (_isDisposed || IsScanning || _libraryScanPending)
        {
            return;
        }

        _libraryScanPending = true;
        await _librarySyncGate.WaitAsync();
        try
        {
            if (_isDisposed)
            {
                return;
            }

            var folders = await Task.Run(() => _host.LibraryRepository.GetFoldersAsync());
            if (_isDisposed)
            {
                return;
            }

            if (folders.Count == 0)
            {
                if (!silent)
                {
                    SetStatus("媒体库还没有文件夹，请先添加");
                }

                return;
            }

            IsScanning = true;
            IsBusy = true;
            if (repair)
            {
                SetStatus("正在修复媒体库标签…");
            }

            var cts = new CancellationTokenSource();
            var token = cts.Token;
            SafeCancel(Interlocked.Exchange(ref _scanCts, cts));
            try
            {
                var progress = new Progress<ScanProgress>(p =>
                {
                    if (_isDisposed || token.IsCancellationRequested)
                    {
                        return;
                    }

                    ScanProgress = p.Percent;
                    if (!string.IsNullOrEmpty(p.CurrentFile))
                    {
                        SetStatus($"扫描中 {p.Processed}/{p.Total}：{MediaPath.DisplayFileName(p.CurrentFile)}");
                    }
                });

                var changedTracks = 0;
                foreach (var folder in folders)
                {
                    token.ThrowIfCancellationRequested();
                    var result = await Task.Run(() => _host.Scanner.ScanFolderAsync(folder, progress, token), token);
                    changedTracks += result.Added + result.Removed;
                    _host.Logger.Info($"Folder scan {folder.Path}: +{result.Added}/-{result.Removed} in {result.Elapsed.TotalSeconds:F1}s");
                }

                if (_isDisposed)
                {
                    return;
                }

                // 扫描没有实际变化时不要重载列表：重启后的首次扫描通常什么也没变，
                // 重载会把启动时已经定位好的选中行滚出可视区域（还会白白重建一次列表）。
                if (changedTracks > 0)
                {
                    await ReloadSourcesAsync();
                    await RefreshCurrentSourceAsync(preserveSelection: true);
                }
                else
                {
                    _host.Logger.Debug("Library scan found no changes; keeping the current list");
                }

                SetStatus(repair ? "媒体库标签已修复" : "媒体库扫描完成");
                if (repair)
                {
                    _host.Logger.Info("Metadata repair scan completed.");
                }
            }
            catch (OperationCanceledException)
            {
                if (!_isDisposed)
                {
                    SetStatus("扫描已取消");
                }
            }
            catch (Exception ex)
            {
                _host.Logger.Error("Library scan failed", ex);
                if (!_isDisposed)
                {
                    SetStatus($"扫描失败：{ex.Message}");
                }
            }
            finally
            {
                Interlocked.CompareExchange(ref _scanCts, null, cts);
                cts.Dispose();
                IsScanning = false;
                IsBusy = false;
                ScanProgress = 0;
            }
        }
        finally
        {
            _libraryScanPending = false;
            _librarySyncGate.Release();
        }
    }

    private async Task ScanFolderAsync(LibraryFolder folder)
    {
        if (_isDisposed)
        {
            return;
        }

        await _librarySyncGate.WaitAsync();
        try
        {
            if (_isDisposed)
            {
                return;
            }

            IsScanning = true;
            var cts = new CancellationTokenSource();
            var token = cts.Token;
            SafeCancel(Interlocked.Exchange(ref _scanCts, cts));
            var progress = new Progress<ScanProgress>(p =>
            {
                if (_isDisposed || token.IsCancellationRequested)
                {
                    return;
                }

                ScanProgress = p.Percent;
                if (!string.IsNullOrEmpty(p.CurrentFile))
                {
                    SetStatus($"导入中 {p.Processed}/{p.Total}");
                }
            });
            try
            {
                var result = await Task.Run(() => _host.Scanner.ScanFolderAsync(folder, progress, token), token);
                if (_isDisposed)
                {
                    return;
                }

                await ReloadSourcesAsync();
                await RefreshCurrentSourceAsync(preserveSelection: true);
                SetStatus($"已导入 {result.Added} 首歌曲（{result.Elapsed.TotalSeconds:F1} 秒）");
            }
            catch (OperationCanceledException)
            {
                if (!_isDisposed)
                {
                    SetStatus("扫描已取消");
                }
            }
            catch (Exception ex)
            {
                _host.Logger.Error($"Scanning {folder.Path} failed", ex);
                if (!_isDisposed)
                {
                    SetStatus($"扫描失败：{ex.Message}");
                }
            }
            finally
            {
                Interlocked.CompareExchange(ref _scanCts, null, cts);
                cts.Dispose();
                IsScanning = false;
                ScanProgress = 0;
            }
        }
        finally
        {
            _librarySyncGate.Release();
        }
    }

    [RelayCommand]
    private async Task RescanAsync()
    {
        await ScanLibraryAsync();
    }

    private IDisposable BeginSuppressWatchPaths(IEnumerable<string> paths, TimeSpan? trailingDuration = null)
    {
        var list = paths
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        lock (_pendingWatchPaths)
        {
            foreach (var p in list)
            {
                _activeSuppressedWatchPaths[p] = _activeSuppressedWatchPaths.TryGetValue(p, out var count)
                    ? count + 1
                    : 1;
            }
        }

        return new WatchSuppressionScope(this, list, trailingDuration ?? TimeSpan.FromSeconds(3));
    }

    private void EndSuppressWatchPaths(IReadOnlyList<string> paths, TimeSpan trailingDuration)
    {
        var expiry = DateTime.UtcNow + trailingDuration;
        lock (_pendingWatchPaths)
        {
            PruneSuppressedWatchPaths();
            foreach (var p in paths)
            {
                if (_activeSuppressedWatchPaths.TryGetValue(p, out var count))
                {
                    if (count <= 1)
                    {
                        _activeSuppressedWatchPaths.Remove(p);
                    }
                    else
                    {
                        _activeSuppressedWatchPaths[p] = count - 1;
                    }
                }

                _suppressedWatchPaths[p] = expiry;
            }
        }
    }

    private sealed class WatchSuppressionScope(MainViewModel owner, IReadOnlyList<string> paths, TimeSpan trailingDuration) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                owner.EndSuppressWatchPaths(paths, trailingDuration);
            }
        }
    }

    private void SuppressWatchPath(string path, TimeSpan? duration = null)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        var expiry = DateTime.UtcNow + (duration ?? TimeSpan.FromSeconds(3));
        lock (_pendingWatchPaths)
        {
            PruneSuppressedWatchPaths();
            _suppressedWatchPaths[path] = expiry;
        }
    }

    private void PruneSuppressedWatchPaths()
    {
        if (_suppressedWatchPaths.Count == 0)
        {
            return;
        }

        var now = DateTime.UtcNow;
        var expired = _suppressedWatchPaths
            .Where(kv => kv.Value <= now)
            .Select(kv => kv.Key)
            .ToList();
        foreach (var key in expired)
        {
            _suppressedWatchPaths.Remove(key);
        }
    }

    private void OnLibraryFileChanged(object? sender, LibraryTrackChangedEventArgs e)
    {
        if (_isDisposed)
        {
            return;
        }

        lock (_pendingWatchPaths)
        {
            switch (e.Kind)
            {
                case LibraryChangeKind.Overflow:
                    _pendingRescanFolders.Add(e.Path);
                    break;
                case LibraryChangeKind.DirectoryChanged:
                    if (Directory.Exists(e.Path))
                    {
                        _pendingRescanFolders.Add(e.Path);
                    }
                    else
                    {
                        _pendingDeletedDirChecks.Add(e.Path);
                    }

                    break;
                default:
                    PruneSuppressedWatchPaths();
                    if (_activeSuppressedWatchPaths.ContainsKey(e.Path) ||
                        (_suppressedWatchPaths.TryGetValue(e.Path, out var until) && until > DateTime.UtcNow))
                    {
                        return;
                    }

                    _pendingWatchPaths.Add(e.Path);
                    break;
            }
        }

        try
        {
            _dispatcher.BeginInvoke(new Action(() =>
            {
                if (_isDisposed)
                {
                    return;
                }

                _watcherTimer.Stop();
                _watcherTimer.Start();
            }), DispatcherPriority.Background);
        }
        catch (Exception ex)
        {
            _host.Logger.Debug($"Scheduling watcher tick failed: {ex.Message}");
        }
    }

    private void OnWatcherTick(object? sender, EventArgs e)
    {
        if (_isDisposed)
        {
            return;
        }

        _watcherTimer.Stop();
        if (_isProcessingWatchedChanges)
        {
            // Keep newly arrived events coalesced in _pending* sets; the active pass drains them.
            return;
        }

        _ = DrainWatchedChangesAsync();
    }

    private async Task DrainWatchedChangesAsync()
    {
        if (_isProcessingWatchedChanges || _isDisposed)
        {
            return;
        }

        _isProcessingWatchedChanges = true;
        try
        {
            while (!_isDisposed)
            {
                await _librarySyncGate.WaitAsync();
                try
                {
                    if (_isDisposed)
                    {
                        return;
                    }

                    List<string> paths;
                    List<string> rescanFolders;
                    List<string> deletedDirChecks;
                    lock (_pendingWatchPaths)
                    {
                        paths = _pendingWatchPaths.ToList();
                        rescanFolders = _pendingRescanFolders.ToList();
                        deletedDirChecks = _pendingDeletedDirChecks.ToList();
                        _pendingWatchPaths.Clear();
                        _pendingRescanFolders.Clear();
                        _pendingDeletedDirChecks.Clear();
                    }

                    if (paths.Count == 0 && rescanFolders.Count == 0 && deletedDirChecks.Count == 0)
                    {
                        return;
                    }

                    await ProcessWatchedChangesAsync(paths, rescanFolders, deletedDirChecks);
                }
                finally
                {
                    _librarySyncGate.Release();
                }

                lock (_pendingWatchPaths)
                {
                    if (_pendingWatchPaths.Count == 0 &&
                        _pendingRescanFolders.Count == 0 &&
                        _pendingDeletedDirChecks.Count == 0)
                    {
                        return;
                    }
                }
            }
        }
        finally
        {
            _isProcessingWatchedChanges = false;
            if (!_isDisposed)
            {
                var hasPending = false;
                lock (_pendingWatchPaths)
                {
                    hasPending = _pendingWatchPaths.Count > 0 ||
                                 _pendingRescanFolders.Count > 0 ||
                                 _pendingDeletedDirChecks.Count > 0;
                }

                if (hasPending)
                {
                    _watcherTimer.Stop();
                    _watcherTimer.Start();
                }
            }
        }
    }

    private async Task ProcessWatchedChangesAsync(
        IReadOnlyList<string> paths,
        IReadOnlyList<string> rescanPaths,
        IReadOnlyList<string> deletedDirChecks)
    {
        try
        {
            var currentPlayingPath = CurrentRow?.Track.Path;
            var outcome = await Task.Run(async () =>
            {
                var folders = await _host.LibraryRepository.GetFoldersAsync();
                var foldersToScan = new Dictionary<long, LibraryFolder>();
                foreach (var rescanPath in rescanPaths)
                {
                    var folder = folders.FirstOrDefault(f =>
                        PathUtil.IsUnderFolder(rescanPath, f.Path) ||
                        string.Equals(rescanPath, f.Path, StringComparison.OrdinalIgnoreCase));
                    if (folder is not null)
                    {
                        foldersToScan[folder.Id] = folder;
                    }
                }

                foreach (var dirPath in deletedDirChecks)
                {
                    var tracked = await _host.LibraryRepository.GetTracksInDirectoryAsync(dirPath);
                    if (tracked.Count == 0)
                    {
                        continue;
                    }

                    var folder = folders.FirstOrDefault(f =>
                        PathUtil.IsUnderFolder(dirPath, f.Path) ||
                        string.Equals(dirPath, f.Path, StringComparison.OrdinalIgnoreCase));
                    if (folder is not null)
                    {
                        foldersToScan[folder.Id] = folder;
                    }
                }

                var affectedCueSheets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                // CUE 变化会影响整张专辑：一个 .cue 文件对应多行，单文件重新索引不够，
                // 直接重扫所在文件夹（增量扫描会跳过未变化的文件）并让缓存重新解析。
                var cueTrackNumbersToInvalidate = new Dictionary<string, HashSet<int>>(StringComparer.OrdinalIgnoreCase);

                void CollectCueTracksForInvalidation(string cuePath)
                {
                    if (!cueTrackNumbersToInvalidate.TryGetValue(cuePath, out var numbers))
                    {
                        numbers = [];
                        cueTrackNumbersToInvalidate[cuePath] = numbers;
                    }

                    var sheet = _host.CueSheets.TryLoad(cuePath, out _);
                    if (sheet is not null)
                    {
                        foreach (var t in sheet.Tracks)
                        {
                            numbers.Add(t.Number);
                        }
                    }
                }

                foreach (var cuePath in paths.Where(PathUtil.IsCueSheet).Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    affectedCueSheets.Add(cuePath);
                    CollectCueTracksForInvalidation(cuePath);
                    _host.CueSheets.Invalidate(cuePath);

                    var cueFolder = folders.FirstOrDefault(f => PathUtil.IsUnderFolder(cuePath, f.Path));
                    if (cueFolder is not null)
                    {
                        foldersToScan[cueFolder.Id] = cueFolder;
                    }
                }

                // 被 CUE 引用的音频文件变化（重新编码 / 替换 / 删除）同样影响整张专辑。
                // 监听器不能把它当作独立音频索引，否则会出现重复行；改为让对应 CUE 重新解析并重扫文件夹。
                var cueReferencedAudioPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var path in paths.Where(p => !PathUtil.IsCueSheet(p)))
                {
                    var referencedBy = _host.CueSheets.FindCueSheetsForAudio(path);
                    if (referencedBy.Count == 0)
                    {
                        continue;
                    }

                    cueReferencedAudioPaths.Add(path);
                    foreach (var cuePath in referencedBy)
                    {
                        affectedCueSheets.Add(cuePath);
                        CollectCueTracksForInvalidation(cuePath);
                        _host.CueSheets.Invalidate(cuePath);

                        var cueFolder = folders.FirstOrDefault(f => PathUtil.IsUnderFolder(cuePath, f.Path));
                        if (cueFolder is not null)
                        {
                            foldersToScan[cueFolder.Id] = cueFolder;
                        }
                    }
                }

                // 失效受影响 CUE 专辑的封面缓存与实际存在的分轨波形缓存（替代原先每张 CUE 盲扫 1..99）。
                if (affectedCueSheets.Count > 0)
                {
                    var cueCoverKeys = new HashSet<string>(StringComparer.Ordinal);
                    var cueDirectories = affectedCueSheets
                        .Select(System.IO.Path.GetDirectoryName)
                        .Where(d => !string.IsNullOrWhiteSpace(d))
                        .Distinct(StringComparer.OrdinalIgnoreCase);
                    foreach (var dir in cueDirectories)
                    {
                        var dirTracks = await _host.LibraryRepository.GetTracksInDirectoryAsync(dir!);
                        foreach (var track in dirTracks)
                        {
                            if (MediaPath.TryParseCuePath(track.Path, out var trackCuePath, out var trackNumber) &&
                                affectedCueSheets.Contains(trackCuePath))
                            {
                                if (!cueTrackNumbersToInvalidate.TryGetValue(trackCuePath, out var numbers))
                                {
                                    numbers = [];
                                    cueTrackNumbersToInvalidate[trackCuePath] = numbers;
                                }

                                numbers.Add(trackNumber);
                                if (!string.IsNullOrWhiteSpace(track.CoverKey))
                                {
                                    cueCoverKeys.Add(track.CoverKey);
                                }
                            }
                        }
                    }

                    foreach (var (cuePath, numbers) in cueTrackNumbersToInvalidate)
                    {
                        foreach (var trackNumber in numbers)
                        {
                            _host.Waveforms.Invalidate(MediaPath.ComposeCuePath(cuePath, trackNumber));
                        }
                    }

                    foreach (var coverKey in cueCoverKeys)
                    {
                        _host.Covers?.Invalidate(coverKey);
                        _host.CoverImages.Invalidate(coverKey);
                    }
                }

                var changed = false;
                var changeCount = 0;
                var updatedTracks = new List<Track>();
                var missingPaths = new List<string>();
                var invalidatedGlowKeys = new List<string>();

                foreach (var folder in foldersToScan.Values)
                {
                    var result = await _host.Scanner.ScanFolderAsync(folder);
                    // Added already counts added+updated rows in LibraryScanner; adding Updated
                    // would double-count every indexed track.
                    changeCount += result.Added + result.Removed;
                    changed = true;
                }

                foreach (var path in paths)
                {
                    if (PathUtil.IsCueSheet(path))
                    {
                        // 已在上面的文件夹重扫中处理。
                        continue;
                    }

                    if (cueReferencedAudioPaths.Contains(path))
                    {
                        // 属于某张 CUE 专辑的音频：上面已经通过重扫处理，不能按独立文件索引。
                        continue;
                    }

                    if (foldersToScan.Values.Any(f => PathUtil.IsUnderFolder(path, f.Path)))
                    {
                        continue;
                    }

                    var existing = await _host.LibraryRepository.GetTrackByPathAsync(path);
                    if (existing is not null)
                    {
                        invalidatedGlowKeys.Add(BuildGlowCacheKey(existing));
                    }

                    _host.Covers?.Invalidate(existing?.CoverKey);
                    _host.CoverImages.Invalidate(existing?.CoverKey);
                    _host.Waveforms.Invalidate(path);

                    if (_host.Media.Exists(path))
                    {
                        var folder = folders.FirstOrDefault(f => PathUtil.IsUnderFolder(path, f.Path));
                        if (folder is null)
                        {
                            continue;
                        }

                        var updated = await _host.Scanner.IndexFileAsync(path, inLibrary: true, folder.Id);
                        if (updated is not null)
                        {
                            _host.Covers?.Invalidate(updated.CoverKey);
                            _host.CoverImages.Invalidate(updated.CoverKey);
                            updatedTracks.Add(updated);
                        }

                        changed = true;
                        changeCount++;
                    }
                    else
                    {
                        await _host.LibraryRepository.MarkTrackMissingAsync(path);
                        missingPaths.Add(path);
                        changed = true;
                        changeCount++;
                    }
                }

                Track? refreshedCurrentCue = null;
                if (!string.IsNullOrEmpty(currentPlayingPath) &&
                    MediaPath.IsCuePath(currentPlayingPath) &&
                    affectedCueSheets.Contains(MediaPath.GetContainerPath(currentPlayingPath)))
                {
                    refreshedCurrentCue = await _host.LibraryRepository.GetTrackByPathAsync(currentPlayingPath);
                    if (refreshedCurrentCue is not null)
                    {
                        _host.Covers?.Invalidate(refreshedCurrentCue.CoverKey);
                        _host.CoverImages.Invalidate(refreshedCurrentCue.CoverKey);
                    }
                }

                return (changed, changeCount, updatedTracks, missingPaths, invalidatedGlowKeys, refreshedCurrentCue);
            });

            if (_isDisposed)
            {
                return;
            }

            foreach (var glowKey in outcome.invalidatedGlowKeys)
            {
                _host.NowPlayingGlow.Forget(glowKey);
            }

            if (outcome.missingPaths.Count > 0)
            {
                RemovePathsFromQueue(outcome.missingPaths);
            }

            foreach (var updated in outcome.updatedTracks)
            {
                UpdateQueuedTrackMetadata(updated);
                if (CurrentRow is { } current &&
                    string.Equals(current.Track.Path, updated.Path, StringComparison.OrdinalIgnoreCase))
                {
                    _host.NowPlayingGlow.Forget(BuildGlowCacheKey(current.Track));
                    current.UpdateTrack(updated);
                    UpdateNowPlayingMetadata(current);
                    BeginNowPlayingCoverLoad(updated);
                    BeginNowPlayingBpmLoad(updated);
                }
            }

            if (outcome.refreshedCurrentCue is { } refreshedCue &&
                CurrentRow is { } currentCueRow &&
                string.Equals(currentCueRow.Track.Path, refreshedCue.Path, StringComparison.OrdinalIgnoreCase))
            {
                _host.NowPlayingGlow.Forget(BuildGlowCacheKey(currentCueRow.Track));
                currentCueRow.UpdateTrack(refreshedCue);
                UpdateNowPlayingMetadata(currentCueRow);
                BeginNowPlayingCoverLoad(refreshedCue);
                BeginNowPlayingBpmLoad(refreshedCue);
            }

            if (outcome.changed)
            {
                _host.TagSuggestions.Invalidate();
                await ReloadSourcesAsync();
                await RefreshCurrentSourceAsync(preserveSelection: true);
                _host.Logger.Info($"Library synchronized after external change(s): {outcome.changeCount} item(s).");
                SetStatus(outcome.changeCount > 0
                    ? $"媒体库已同步：{outcome.changeCount} 个文件变化"
                    : "媒体库已重新同步");
            }
        }
        catch (Exception ex)
        {
            _host.Logger.Error("Processing watched file changes failed", ex);
        }
    }

    public async Task RefreshCurrentSourceAsync(bool preserveSelection = false)
    {
        if (SelectedSource is null || _isDisposed)
        {
            return;
        }

        await _selectionGate.WaitAsync();
        try
        {
            if (_isDisposed || SelectedSource is null)
            {
                return;
            }

            var source = SelectedSource;
            var loadVersion = Interlocked.Increment(ref _sourceLoadVersion);

            var selectedRowPath = preserveSelection ? SelectedRow?.Track.Path : null;
            var selectedPaths = preserveSelection
                ? Tracks.Where(t => IsRowSelected(t)).Select(t => t.Track.Path).ToHashSet(StringComparer.OrdinalIgnoreCase)
                : null;
            // SelectedRow is normally also flagged in SelectedRows, but startup restoration assigns
            // it directly before the controls have synchronized, so preserve it explicitly.
            if (selectedPaths is not null && selectedRowPath is not null)
            {
                selectedPaths.Add(selectedRowPath);
            }

            var loadStopwatch = Stopwatch.StartNew();
            var tracks = await Task.Run(() => LoadTracksForSourceAsync(source));
            var databaseMilliseconds = loadStopwatch.Elapsed.TotalMilliseconds;

            // The user may have switched to another source while the rows were loading; applying the
            // old rows now would overwrite the newly selected list.
            if (_isDisposed ||
                loadVersion != Volatile.Read(ref _sourceLoadVersion) ||
                !IsSameSource(source, SelectedSource))
            {
                return;
            }

            var applied = await ApplyTracksAsync(
                tracks,
                source,
                databaseMilliseconds: databaseMilliseconds,
                expectedLoadVersion: loadVersion);
            if (!applied || _isDisposed)
            {
                return;
            }

            var restoredAny = false;
            if (selectedPaths is { Count: > 0 })
            {
                foreach (var row in Tracks.Where(r => selectedPaths.Contains(r.Track.Path)))
                {
                    row.IsSelected = true;
                    SelectedRows.Add(row);
                    restoredAny = true;
                }
            }

            if (selectedRowPath is not null)
            {
                SelectedRow = Tracks.FirstOrDefault(r =>
                    string.Equals(r.Track.Path, selectedRowPath, StringComparison.OrdinalIgnoreCase));
                if (SelectedRow is not null && SelectedRows.Add(SelectedRow))
                {
                    SelectedRow.IsSelected = true;
                    restoredAny = true;
                }
            }

            if (preserveSelection && (restoredAny || SelectedRow is not null))
            {
                SelectedRowsRestored?.Invoke(this, EventArgs.Empty);
            }
        }
        finally
        {
            _selectionGate.Release();
        }
    }

    /// <summary>
    /// Re-indexes visible rows whose cached metadata no longer matches the file on disk.
    /// Files outside every library folder (for example files added directly to a playlist) are
    /// never visited by the library scanner or the file watcher, so their tags would otherwise
    /// stay stale forever. Runs in the background and is throttled because it is also triggered
    /// when the window is activated.
    /// </summary>
    public async Task RefreshStaleTracksAsync(bool force = false)
    {
        if (_refreshingTracks || _isDisposed || Tracks.Count == 0)
        {
            return;
        }

        var now = DateTime.UtcNow;
        if (!force && now - _lastTrackRefreshUtc < TimeSpan.FromSeconds(2))
        {
            return;
        }

        var watcherRunning = _host.Watcher.IsRunning;
        var source = SelectedSource;
        // Skip tracks inside library folders when FileSystemWatcher is actively watching them:
        // scanning thousands of watched library rows with FileInfo on every Alt-Tab or playlist
        // switch causes unnecessary disk I/O. Focus on external (non-library) playlist tracks.
        var rows = watcherRunning
            ? Tracks.Where(r => !r.Track.IsInLibrary).ToList()
            : Tracks.ToList();
        if (rows.Count == 0)
        {
            return;
        }

        if (!await _librarySyncGate.WaitAsync(0))
        {
            return;
        }

        _refreshingTracks = true;
        _lastTrackRefreshUtc = now;
        try
        {
            // FileInfo lookups and tag reads must not block the UI thread for large playlists.
            var changed = await Task.Run(async () =>
            {
                var count = 0;
                // Cache FileInfo stamps per CUE sheet and referenced audio path so a 15-track CUE
                // album stats its .cue and audio container only once instead of 15 times.
                var cueFileStampCache = new Dictionary<string, (bool Exists, DateTime LastWriteUtc)>(StringComparer.OrdinalIgnoreCase);
                var audioFileStampCache = new Dictionary<string, (bool Exists, long Length, DateTime LastWriteUtc)>(StringComparer.OrdinalIgnoreCase);

                foreach (var row in rows)
                {
                    if (_isDisposed)
                    {
                        break;
                    }

                    var track = row.Track;
                    long fileSize;
                    DateTime modifiedAtUtc;
                    var cueMetadataChanged = false;
                    if (MediaPath.IsCuePath(track.Path))
                    {
                        // CUE 分轨的缓存戳与扫描器保持一致：音频大小 + .cue / 音频两者较新的修改时间；
                        // 同时比对解析出的分轨元数据/时长，防止旧时间戳的 .cue 覆盖后漏刷。
                        if (!_host.Media.TryGetContainerTrack(track.Path, out var container) || container is null)
                        {
                            continue;
                        }

                        var containerPath = MediaPath.GetContainerPath(track.Path);
                        if (!cueFileStampCache.TryGetValue(containerPath, out var cueStamp))
                        {
                            try
                            {
                                var cueInfo = new FileInfo(containerPath);
                                cueStamp = (cueInfo.Exists, cueInfo.Exists ? cueInfo.LastWriteTimeUtc : DateTime.MinValue);
                            }
                            catch
                            {
                                cueStamp = (false, DateTime.MinValue);
                            }

                            cueFileStampCache[containerPath] = cueStamp;
                        }

                        if (!audioFileStampCache.TryGetValue(container.AudioPath, out var audioStamp))
                        {
                            try
                            {
                                var audioInfo = new FileInfo(container.AudioPath);
                                audioStamp = audioInfo.Exists
                                    ? (true, audioInfo.Length, audioInfo.LastWriteTimeUtc)
                                    : (false, 0, DateTime.MinValue);
                            }
                            catch
                            {
                                audioStamp = (false, 0, DateTime.MinValue);
                            }

                            audioFileStampCache[container.AudioPath] = audioStamp;
                        }

                        if (!audioStamp.Exists || !cueStamp.Exists)
                        {
                            continue;
                        }

                        fileSize = audioStamp.Length;
                        modifiedAtUtc = audioStamp.LastWriteUtc > cueStamp.LastWriteUtc
                            ? audioStamp.LastWriteUtc
                            : cueStamp.LastWriteUtc;
                        cueMetadataChanged = HasCueMetadataChanged(track, container);
                    }
                    else
                    {
                        FileInfo info;
                        try
                        {
                            info = new FileInfo(track.Path);
                        }
                        catch
                        {
                            continue;
                        }

                        if (!info.Exists)
                        {
                            continue;
                        }

                        fileSize = info.Length;
                        modifiedAtUtc = info.LastWriteTimeUtc;
                    }

                    if (!cueMetadataChanged && !TrackRefresh.NeedsRefresh(track, fileSize, modifiedAtUtc))
                    {
                        continue;
                    }

                    try
                    {
                        _host.NowPlayingGlow.Forget(BuildGlowCacheKey(track));
                        _host.Covers?.Invalidate(track.CoverKey);
                        _host.CoverImages.Invalidate(track.CoverKey);
                        _host.Waveforms.Invalidate(track.Path);

                        var updated = await _host.Scanner.IndexFileAsync(track.Path, track.IsInLibrary, track.FolderId);
                        if (updated is not null &&
                            !string.Equals(updated.CoverKey, track.CoverKey, StringComparison.Ordinal))
                        {
                            _host.Covers?.Invalidate(updated.CoverKey);
                            _host.CoverImages.Invalidate(updated.CoverKey);
                        }

                        count++;
                    }
                    catch (Exception ex)
                    {
                        _host.Logger.Warn($"Refreshing track metadata failed: {track.Path} ({ex.Message})");
                    }
                }

                return count;
            });

            if (!_isDisposed && changed > 0 && IsSameSource(source, SelectedSource))
            {
                await RefreshCurrentSourceAsync(preserveSelection: true);
                _host.Logger.Info($"Refreshed metadata for {changed} track(s) from disk.");
                SetStatus($"已刷新 {changed} 个文件的标签信息");
            }
        }
        finally
        {
            _refreshingTracks = false;
            _librarySyncGate.Release();
        }
    }

    private static bool HasCueMetadataChanged(Track track, ContainerTrackInfo container)
    {
        var expectedDurationMs = (long)Math.Clamp(container.Duration.TotalMilliseconds, 1, int.MaxValue);
        var expectedTitle = string.IsNullOrWhiteSpace(container.Title)
            ? $"{System.IO.Path.GetFileNameWithoutExtension(container.ContainerPath)} ({container.TrackNumber:00})"
            : container.Title;
        return track.DurationMs != expectedDurationMs ||
               track.Year != container.Year ||
               !string.Equals(track.Title, expectedTitle, StringComparison.Ordinal) ||
               !string.Equals(track.Artist, container.Performer ?? string.Empty, StringComparison.Ordinal) ||
               !string.Equals(track.Album, container.Album ?? string.Empty, StringComparison.Ordinal) ||
               !string.Equals(track.AlbumArtist, container.AlbumArtist ?? string.Empty, StringComparison.Ordinal) ||
               !string.Equals(track.Genre, container.Genre ?? string.Empty, StringComparison.Ordinal);
    }

    // =====================================================================
    // Files and playlist items
    // =====================================================================

    [RelayCommand]
    private async Task AddFilesAsync()
    {
        var files = _dialogs.PickAudioFiles();
        if (files.Count > 0)
        {
            await AddFilesToCurrentPlaylistAsync(files);
        }
    }

    public async Task AddFilesToCurrentPlaylistAsync(
        IEnumerable<string> paths,
        bool playFirst = false,
        bool skipExisting = false)
    {
        if (SelectedSource?.Kind == SourceKind.Playlist && SelectedSource.IsSmart)
        {
            SetStatus("智能播放列表不允许手动添加歌曲");
            return;
        }

        // 先确定目标播放列表：当前选中普通播放列表则写入该列表，否则按 ADR-004 追加到默认播放列表。
        var isCurrentPlaylist = SelectedSource?.Kind == SourceKind.Playlist && SelectedSource.Playlist is not null;
        var targetPlaylist = isCurrentPlaylist
            ? SelectedSource!.Playlist
            : await Task.Run(() => _host.PlaylistRepository.GetDefaultPlaylistAsync());
        if (targetPlaylist is null)
        {
            SetStatus("找不到默认播放列表");
            return;
        }

        var rawPaths = paths.ToList();
        var (files, skippedExisting) = await Task.Run(async () =>
        {
            var existingPaths = skipExisting
                ? await _host.PlaylistRepository.GetPlaylistItemPathsAsync(targetPlaylist.Id)
                : Array.Empty<string>();

            var batchCueAudio = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var existingCueAudio = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var cueTracksCache = new Dictionary<string, IReadOnlyList<EchoGarage.Infrastructure.Cue.ResolvedCueTrack>>(
                StringComparer.OrdinalIgnoreCase);

            IReadOnlyList<EchoGarage.Infrastructure.Cue.ResolvedCueTrack> LoadCueCached(string cuePath)
            {
                if (!cueTracksCache.TryGetValue(cuePath, out var loaded))
                {
                    loaded = _host.CueSheets.LoadTracks(cuePath);
                    cueTracksCache[cuePath] = loaded;
                }

                return loaded;
            }

            // Collect audio files already covered by CUE tracks in the target playlist so dragging
            // a CUE-covered .flac does not create a duplicate standalone entry.
            if (skipExisting)
            {
                var existingCueSheets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var existingPath in existingPaths)
                {
                    if (MediaPath.TryParseCuePath(existingPath, out var existingCuePath, out _))
                    {
                        existingCueSheets.Add(existingCuePath);
                    }
                }

                foreach (var cuePath in existingCueSheets)
                {
                    foreach (var cueTrack in LoadCueCached(cuePath))
                    {
                        existingCueAudio.Add(cueTrack.AudioPath);
                    }
                }
            }

            // Pre-normalize candidate paths and expand any dropped .cue sheets into <cue>|cue:NN
            // storage paths so re-dragging a .cue deduplicates against existing playlist entries
            // before indexing.
            var normalizedCandidates = new List<string>(rawPaths.Count);
            foreach (var raw in rawPaths)
            {
                if (string.IsNullOrWhiteSpace(raw) || !PathUtil.TryNormalize(raw, out var normalized))
                {
                    continue;
                }

                if (!PathUtil.IsSupportedAudio(normalized))
                {
                    continue;
                }

                normalizedCandidates.Add(normalized);
                if (PathUtil.IsCueSheet(normalized))
                {
                    foreach (var cueTrack in LoadCueCached(normalized))
                    {
                        batchCueAudio.Add(cueTrack.AudioPath);
                    }
                }
            }

            var expandedCandidates = new List<string>(normalizedCandidates.Count);
            var skippedCoveredAudio = 0;
            var seenCoveredAudio = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var candidate in normalizedCandidates)
            {
                if (PathUtil.IsCueSheet(candidate))
                {
                    foreach (var cueTrack in LoadCueCached(candidate))
                    {
                        expandedCandidates.Add(cueTrack.StoragePath);
                    }

                    continue;
                }

                if (!MediaPath.IsCuePath(candidate))
                {
                    if (batchCueAudio.Contains(candidate))
                    {
                        // Covered by a .cue sheet in the same drop batch; skip standalone duplicate.
                        continue;
                    }

                    if (skipExisting && existingCueAudio.Contains(candidate))
                    {
                        if (seenCoveredAudio.Add(candidate))
                        {
                            skippedCoveredAudio++;
                        }

                        continue;
                    }
                }

                expandedCandidates.Add(candidate);
            }

            var filtered = PlaylistImportFilter.FilterNewAudioPaths(expandedCandidates, existingPaths);
            return (filtered.PathsToAdd, filtered.SkippedExistingCount + skippedCoveredAudio);
        });

        if (_isDisposed)
        {
            return;
        }

        if (files.Count == 0)
        {
            if (skippedExisting > 0)
            {
                _host.Logger.Debug($"Skipped {skippedExisting} duplicate file(s) already in playlist {targetPlaylist.Id}.");
                SetStatus($"已忽略 {skippedExisting} 首已存在的歌曲");
            }

            return;
        }

        SetStatus($"正在导入 {files.Count} 个文件…");
        var indexed = await IndexFilesAsync(files);

        var addedCount = await Task.Run(() =>
            _host.PlaylistRepository.AddPlaylistItemsAsync(targetPlaylist.Id, indexed, skipExisting: skipExisting));

        // 若并发导入导致部分曲目在写库事务内再次被去重，也计入忽略数，保持状态提示准确。
        if (skipExisting && indexed.Count > addedCount)
        {
            skippedExisting += indexed.Count - addedCount;
        }

        if (addedCount > 0)
        {
            var viewingTargetPlaylist = SelectedSource?.Kind == SourceKind.Playlist &&
                                        SelectedSource.Playlist?.Id == targetPlaylist.Id;
            if (viewingTargetPlaylist)
            {
                await RefreshCurrentSourceAsync();
            }
            else if (!isCurrentPlaylist)
            {
                await RefreshCurrentSourceAsync(preserveSelection: true);
            }

            await ReloadSourcesAsync();
        }

        if (skippedExisting > 0)
        {
            _host.Logger.Debug($"Skipped {skippedExisting} duplicate file(s) already in playlist {targetPlaylist.Id}.");
        }

        if (addedCount == 0 && skippedExisting > 0)
        {
            SetStatus($"已忽略 {skippedExisting} 首已存在的歌曲");
        }
        else if (skippedExisting > 0)
        {
            SetStatus($"已导入 {addedCount} 首歌曲（已忽略 {skippedExisting} 首重复）");
        }
        else
        {
            SetStatus($"已导入 {addedCount} 首歌曲");
        }

        if (playFirst && addedCount > 0 && indexed.Count > 0)
        {
            var first = Tracks.FirstOrDefault(t =>
                string.Equals(t.Track.Path, indexed[0].Path, StringComparison.OrdinalIgnoreCase));
            if (first is not null)
            {
                await PlayRowAsync(first);
            }
        }
    }

    private async Task<IReadOnlyList<Track>> IndexFilesAsync(IReadOnlyList<string> files)
    {
        return await Task.Run(async () =>
        {
            var folders = await _host.LibraryRepository.GetFoldersAsync();
            var libraryFilesByFolder = new Dictionary<long, List<string>>();
            var externalFiles = new List<string>();
            foreach (var file in files)
            {
                // Prefer the deepest matching library folder when overlapping folders exist.
                LibraryFolder? matchedFolder = null;
                foreach (var folder in folders)
                {
                    if (PathUtil.IsUnderFolder(file, folder.Path) &&
                        (matchedFolder is null || folder.Path.Length > matchedFolder.Path.Length))
                    {
                        matchedFolder = folder;
                    }
                }

                if (matchedFolder is null)
                {
                    externalFiles.Add(file);
                }
                else
                {
                    if (!libraryFilesByFolder.TryGetValue(matchedFolder.Id, out var bucket))
                    {
                        bucket = [];
                        libraryFilesByFolder[matchedFolder.Id] = bucket;
                    }

                    bucket.Add(file);
                }
            }

            var result = new List<Track>();
            foreach (var (folderId, folderFiles) in libraryFilesByFolder)
            {
                result.AddRange(await _host.Scanner.IndexFilesAsync(folderFiles, inLibrary: true, folderId: folderId));
            }

            if (externalFiles.Count > 0)
            {
                result.AddRange(await _host.Scanner.IndexFilesAsync(externalFiles, inLibrary: false, folderId: null));
            }

            return (IReadOnlyList<Track>)result;
        });
    }

    public async Task HandleExternalFilesAsync(IReadOnlyList<string> paths)
    {
        var stopwatch = Stopwatch.StartNew();
        var files = paths.Where(PathUtil.IsSupportedAudio).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (files.Count == 0)
        {
            return;
        }

        try
        {
            var defaultPlaylist = await Task.Run(() => _host.PlaylistRepository.GetDefaultPlaylistAsync());
            if (defaultPlaylist is null)
            {
                SetStatus("找不到默认播放列表");
                return;
            }

            var indexed = await IndexFilesAsync(files);
            var t1 = stopwatch.ElapsedMilliseconds;
            await Task.Run(async () =>
            {
                await _host.PlaylistRepository.ClearPlaylistAsync(defaultPlaylist.Id);
                await _host.PlaylistRepository.AddPlaylistItemsAsync(defaultPlaylist.Id, indexed);
            });
            var t2 = stopwatch.ElapsedMilliseconds;
            await ReloadSourcesAsync();
            var t3 = stopwatch.ElapsedMilliseconds;

            var node = Sources.FirstOrDefault(s => s.Kind == SourceKind.Playlist && s.Playlist?.Id == defaultPlaylist.Id);
            if (node is not null)
            {
                await SelectSourceAsync(node);
                var t4 = stopwatch.ElapsedMilliseconds;
                var first = Tracks.FirstOrDefault();
                if (first is not null)
                {
                    await PlayRowAsync(first);
                }

                _host.Logger.Info($"External open phases: index={t1}, playlist={t2 - t1}, sources={t3 - t2}, " +
                                  $"select={t4 - t3}, play={stopwatch.ElapsedMilliseconds - t4} ms");
            }

            _host.Logger.Info($"External files handled in {stopwatch.ElapsedMilliseconds} ms ({indexed.Count} files).");
            SetStatus($"已用 {indexed.Count} 个文件替换默认播放列表");
        }
        catch (Exception ex)
        {
            _host.Logger.Error("Handling external files failed", ex);
            SetStatus($"打开文件失败：{ex.Message}");
        }
    }

    [RelayCommand]
    private async Task RemoveSelectedAsync()
    {
        if (SelectedSource?.Kind != SourceKind.Playlist || SelectedSource.Playlist is null)
        {
            SetStatus("只能在播放列表中移除歌曲（媒体库请通过移除文件夹或文件管理）");
            return;
        }

        if (SelectedSource.IsSmart)
        {
            SetStatus("智能播放列表不允许手动移除歌曲");
            return;
        }

        var items = Tracks.Where(t => SelectedRows.Contains(t)).ToList();
        if (items.Count == 0 && SelectedRow is not null && Tracks.Contains(SelectedRow))
        {
            items.Add(SelectedRow);
        }

        if (items.Count == 0)
        {
            return;
        }

        var ids = items.Select(i => i.Track.PlaylistItemId).Where(id => id > 0).ToList();
        if (ids.Count > 0)
        {
            await Task.Run(() => _host.PlaylistRepository.RemovePlaylistItemsAsync(ids));
        }

        await RefreshCurrentSourceAsync();
        await ReloadSourcesAsync();
        SetStatus($"已从播放列表移除 {items.Count} 首歌曲");
    }

    [RelayCommand]
    private async Task AddSelectedToPlaylistAsync()
    {
        var currentPlaylistId = SelectedSource?.Playlist?.Id;
        var playlists = await Task.Run(async () =>
            (await _host.PlaylistRepository.GetPlaylistsAsync())
                .Where(p => !p.IsSmart && p.Id != currentPlaylistId)
                .ToList());
        if (playlists.Count == 0)
        {
            _dialogs.Info("没有其他普通播放列表，请先新建一个。");
            return;
        }

        var playlistId = _dialogs.PickPlaylist(playlists, "添加到播放列表");
        if (playlistId is null)
        {
            return;
        }

        var selected = Tracks.Where(IsRowSelected).ToList();
        if (selected.Count == 0 && SelectedRow is not null)
        {
            selected.Add(SelectedRow);
        }

        if (selected.Count == 0)
        {
            return;
        }

        var selectedTracks = selected.Select(t => t.Track).ToList();
        await Task.Run(() => _host.PlaylistRepository.AddPlaylistItemsAsync(playlistId.Value, selectedTracks));
        await ReloadSourcesAsync();
        SetStatus($"已添加 {selected.Count} 首歌曲到播放列表");
    }

    // =====================================================================
    // Tag editing, normalization & web tags
    // =====================================================================

    /// <summary>
    /// CUE 单文件专辑的分轨标签来自 .cue 文本，写入会波及整张专辑，因此标签编辑 / Web 标签 /
    /// 规范化暂不对这类条目开放；返回 true 表示已拒绝并给出提示。
    /// </summary>
    private bool RejectCueTagEditing(IReadOnlyList<TrackRowViewModel> rows, string action)
    {
        if (!rows.Any(row => MediaPath.IsCuePath(row.Track.Path)))
        {
            return false;
        }

        SetStatus($"CUE 单文件专辑的{action}属于整张专辑，暂不支持按分轨修改");
        return true;
    }

    [RelayCommand]
    private async Task EditTagsAsync(TrackRowViewModel? row)
    {
        var rows = Tracks.Where(IsRowSelected).ToList();
        if (rows.Count <= 1)
        {
            row ??= SelectedRow;
            rows = row is null ? [] : [row];
        }

        if (rows.Count == 0)
        {
            return;
        }

        if (RejectCueTagEditing(rows, "标签"))
        {
            return;
        }

        var tracks = rows.Select(r => r.Track).ToList();
        try
        {
            var (readableRows, readableTracks, tags, readFailures) = await Task.Run(() =>
            {
                var okRows = new List<TrackRowViewModel>(rows.Count);
                var okTracks = new List<Track>(rows.Count);
                var okTags = new List<AudioTagData>(rows.Count);
                var failed = new List<string>();
                byte[]? sharedCoverBytes = null;
                for (var i = 0; i < rows.Count; i++)
                {
                    var track = tracks[i];
                    try
                    {
                        var readTag = _host.TagService.Read(track.Path);
                        // 批量编辑同专辑多曲时共享字节完全相同的封面数组引用，避免 50 首 × 3 MB 堆尖峰。
                        if (readTag.CoverBytes is { Length: > 0 } coverBytes)
                        {
                            if (sharedCoverBytes is not null && coverBytes.AsSpan().SequenceEqual(sharedCoverBytes))
                            {
                                readTag = readTag with { CoverBytes = sharedCoverBytes };
                            }
                            else
                            {
                                sharedCoverBytes = coverBytes;
                            }
                        }

                        okTags.Add(readTag);
                        okRows.Add(rows[i]);
                        okTracks.Add(track);
                    }
                    catch (Exception ex)
                    {
                        _host.Logger.Warn($"Tag read failed for {track.Path}: {ex.Message}");
                        failed.Add($"{System.IO.Path.GetFileName(track.Path)}：{ex.Message}");
                    }
                }

                return (okRows, okTracks, okTags, failed);
            });

            if (readableRows.Count == 0)
            {
                _dialogs.Error("无法读取所选文件的标签：\n" + string.Join("\n", readFailures.Take(5)));
                return;
            }

            if (readFailures.Count > 0)
            {
                SetStatus($"已跳过 {readFailures.Count} 个无法读取标签的文件");
            }

            var edit = _dialogs.EditTags(readableTracks, tags);
            if (edit is null)
            {
                return;
            }

            await ApplyTagEditsAsync(
                readableRows,
                tags,
                readableRows.Select(_ => edit).ToList(),
                "标签",
                readFailures);
        }
        catch (Exception ex)
        {
            _host.Logger.Error("Tag edit failed", ex);
            _dialogs.Error($"保存标签失败：{ex.Message}");
        }
    }

    /// <summary>
    /// 「正在播放」页的标签属性入口：只编辑当前播放曲目，避免误用播放列表页残留的多选状态。
    /// </summary>
    public async Task EditCurrentTrackTagsAsync()
    {
        if (CurrentRow is not { } row)
        {
            return;
        }

        var track = row.Track;
        if (MediaPath.IsCuePath(track.Path))
        {
            SetStatus("CUE 单文件专辑的标签属于整张专辑，暂不支持按分轨修改");
            return;
        }

        try
        {
            var tags = await Task.Run(() => new List<AudioTagData> { _host.TagService.Read(track.Path) });
            var edit = _dialogs.EditTags([track], tags);
            if (edit is null)
            {
                return;
            }

            await ApplyTagEditsAsync([row], tags, [edit], "标签");
        }
        catch (Exception ex)
        {
            _host.Logger.Error("Current track tag edit failed", ex);
            _dialogs.Error($"保存标签失败：{ex.Message}");
        }
    }

    /// <summary>Web 搜索标签（ADR-022）：选择字段与匹配后，复用本地标签写入/刷新闭环。</summary>
    [RelayCommand]
    private async Task SearchWebTagsAsync(TrackRowViewModel? row)
    {
        var rows = Tracks.Where(IsRowSelected).ToList();
        if (rows.Count <= 1)
        {
            row ??= SelectedRow;
            rows = row is null ? [] : [row];
        }

        if (rows.Count == 0)
        {
            _dialogs.Info("请先选择要搜索标签的歌曲。");
            return;
        }

        if (RejectCueTagEditing(rows, "标签"))
        {
            return;
        }

        var tracks = rows.Select(r => r.Track).ToList();
        try
        {
            var plan = _dialogs.SearchWebTags(tracks);
            if (plan is null || plan.Edits.Count == 0)
            {
                return;
            }

            // 计划只包含真正有字段变化的文件；按路径找回对应行（窗口使用同一批 Track 对象）。
            var planned = new List<(TrackRowViewModel Row, TagBatchEdit Edit)>();
            foreach (var edit in plan.Edits)
            {
                var target = rows.FirstOrDefault(r =>
                    ReferenceEquals(r.Track, edit.Track) ||
                    string.Equals(r.Track.Path, edit.Track.Path, StringComparison.OrdinalIgnoreCase));
                if (target is not null)
                {
                    planned.Add((target, edit.Edit));
                }
            }

            if (planned.Count == 0)
            {
                SetStatus("没有可写入的 Web 标签字段");
                return;
            }

            var (readableRows, tags, readableEdits, readFailures) = await Task.Run(() =>
            {
                var okRows = new List<TrackRowViewModel>(planned.Count);
                var okTags = new List<AudioTagData>(planned.Count);
                var okEdits = new List<TagBatchEdit>(planned.Count);
                var failed = new List<string>();
                foreach (var item in planned)
                {
                    try
                    {
                        okTags.Add(_host.TagService.Read(item.Row.Track.Path));
                        okRows.Add(item.Row);
                        okEdits.Add(item.Edit);
                    }
                    catch (Exception ex)
                    {
                        _host.Logger.Warn($"Web tag pre-read failed for {item.Row.Track.Path}: {ex.Message}");
                        failed.Add($"{System.IO.Path.GetFileName(item.Row.Track.Path)}：{ex.Message}");
                    }
                }

                return (okRows, okTags, okEdits, failed);
            });

            if (readableRows.Count == 0)
            {
                _dialogs.Error("无法读取待写入文件的当前标签：\n" + string.Join("\n", readFailures.Take(5)));
                return;
            }

            await ApplyTagEditsAsync(
                readableRows,
                tags,
                readableEdits,
                "Web 标签",
                readFailures);
        }
        catch (Exception ex)
        {
            _host.Logger.Error("Web tag apply failed", ex);
            _dialogs.Error($"写入 Web 标签失败：{ex.Message}");
        }
    }

    /// <summary>
    /// 标签规范化（ADR-025）：按设置页配置的正则规则批量改写选中歌曲的标签。
    /// ruleId 为 null 时应用全部启用规则；读取标签与规则匹配在后台完成，
    /// 写入复用 <see cref="ApplyTagEditsAsync"/> 的完整标签闭环（写文件、重新索引、刷新封面与列表）。
    /// </summary>
    public async Task ApplyTagNormalizationAsync(string? ruleId)
    {
        var rows = Tracks.Where(IsRowSelected).ToList();
        if (rows.Count == 0 && SelectedRow is not null)
        {
            rows.Add(SelectedRow);
        }

        if (rows.Count == 0)
        {
            SetStatus("请先选择要规范化的歌曲");
            return;
        }

        if (RejectCueTagEditing(rows, "标签"))
        {
            return;
        }

        var configured = Settings.TagNormalizationRules;
        List<TagNormalizationRule> rules;
        string ruleLabel;
        if (ruleId is null)
        {
            rules = configured.Where(rule => rule.Enabled).Select(rule => rule.Clone()).ToList();
            ruleLabel = "全部启用规则";
        }
        else
        {
            var rule = configured.FirstOrDefault(item => string.Equals(item.Id, ruleId, StringComparison.Ordinal));
            if (rule is null)
            {
                SetStatus("找不到该规范化规则，可能已在设置页删除");
                return;
            }

            if (!rule.Enabled)
            {
                SetStatus($"规则「{rule.Name}」已停用");
                return;
            }

            rules = [rule.Clone()];
            ruleLabel = $"{rule.Id} / {rule.Name}";
        }

        // 非法正则的规则在 Core 里本来也会被跳过；这里提前过滤，
        // 避免整批歌曲都因“无变化”被跳过却没有任何提示。
        rules = rules.Where(rule => TagNormalization.IsValidPattern(rule.Pattern, out _)).ToList();
        if (rules.Count == 0)
        {
            SetStatus(ruleId is null ? "没有可用的规范化规则，请先在设置页检查" : "该规则的正则表达式无效，未应用");
            return;
        }

        SetStatus("正在检查标签…");
        try
        {
            var plan = await Task.Run(() =>
            {
                var targets = new List<TrackRowViewModel>();
                var sourceTags = new List<AudioTagData>();
                var edits = new List<TagBatchEdit>();
                var skipped = 0;
                var changes = 0;
                foreach (var row in rows)
                {
                    AudioTagData tag;
                    try
                    {
                        tag = _host.TagService.Read(row.Track.Path);
                    }
                    catch (Exception ex)
                    {
                        // 单个文件读标签失败不影响其余文件：记录后计入跳过数。
                        _host.Logger.Warn($"Tag normalization skipped (read failed) {row.Track.Path}: {ex.Message}");
                        skipped++;
                        continue;
                    }

                    var result = TagNormalization.ApplyToTag(rules, tag);
                    if (result is null || !result.HasChanges)
                    {
                        skipped++;
                        continue;
                    }

                    var edit = new TagBatchEdit();
                    result.ApplyTo(edit);
                    targets.Add(row);
                    sourceTags.Add(tag);
                    edits.Add(edit);
                    changes += result.Count;
                }

                return (Targets: targets, Tags: sourceTags, Edits: edits, Skipped: skipped, Changes: changes);
            });

            _host.Logger.Info(
                $"Tag normalization planned: rule={ruleLabel}, " +
                $"rules={string.Join(", ", rules.Select(r => $"{r.Id}/{r.Name}"))}, " +
                $"files={plan.Targets.Count}, changes={plan.Changes}, skipped={plan.Skipped}");

            if (plan.Targets.Count == 0)
            {
                SetStatus(plan.Skipped > 0
                    ? $"没有需要规范化的标签（检查了 {plan.Skipped} 首歌曲）"
                    : "没有需要规范化的标签");
                return;
            }

            var saved = await ApplyTagEditsAsync(plan.Targets, plan.Tags, plan.Edits, "标签规范化");
            if (saved == plan.Targets.Count)
            {
                SetStatus($"已规范化 {saved} 首歌曲的标签（{plan.Changes} 处修改）");
            }
        }
        catch (Exception ex)
        {
            _host.Logger.Error("Tag normalization failed", ex);
            _dialogs.Error($"标签规范化失败：{ex.Message}");
        }
    }

    /// <summary>
    /// 标签写入闭环：以每个文件当前标签为底稿合并编辑，写入后重新索引、失效封面缓存并刷新列表。
    /// 标签编辑与 Web 搜索共用，避免复制第二份写文件代码。
    /// </summary>
    private async Task<int> ApplyTagEditsAsync(
        IReadOnlyList<TrackRowViewModel> rows,
        IReadOnlyList<AudioTagData> tags,
        IReadOnlyList<TagBatchEdit> edits,
        string operation,
        IReadOnlyList<string>? initialFailures = null)
    {
        var saved = 0;
        var failures = initialFailures is { Count: > 0 } ? new List<string>(initialFailures) : new List<string>();
        if (RejectCueTagEditing(rows, "标签"))
        {
            return 0;
        }

        var affectedCoverKeys = new HashSet<string>(StringComparer.Ordinal);
        var updatedRows = new List<TrackRowViewModel>(rows.Count);
        var updatedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var sortOrGroupChanged = false;
        var groupedView = IsGroupedViewActive;
        var layout = CurrentLayout;
        var roundId3Bpm = Settings.Bpm.RoundId3BpmToInteger;
        (TrackRowViewModel Row, Track Updated, string OldGlowKey)? updatedCurrent = null;

        for (var i = 0; i < rows.Count; i++)
        {
            var target = rows[i];
            var beforeTrack = target.Track;
            try
            {
                var model = TagBatchEditor.CreateEdit(tags[i], edits[i]);
                model.RoundId3BpmToInteger = roundId3Bpm;
                var oldCover = beforeTrack.CoverKey;
                var path = beforeTrack.Path;
                var isInLibrary = beforeTrack.IsInLibrary;
                var folderId = beforeTrack.FolderId;

                Track? updated;
                using (BeginSuppressWatchPaths([path]))
                {
                    updated = await Task.Run(async () =>
                    {
                        _host.TagService.Write(path, model);

                        if (model.BpmChanged)
                        {
                            await _host.BpmCache.ClearManualAsync(path);
                        }

                        var indexed = await _host.Scanner.IndexFileAsync(path, isInLibrary, folderId);
                        if (!model.BpmChanged && indexed is not null)
                        {
                            // 编辑标题/封面等非 BPM 字段时刷新 BPM 缓存的文件戳，防止用户未写文件的本地 ManualBpm 失效。
                            await _host.BpmCache.UpdateFileStampAsync(
                                indexed.Path, indexed.FileSize, indexed.ModifiedAtUtc, indexed.DurationMs);
                        }

                        return indexed;
                    });
                }

                if (updated is not null)
                {
                    if (!string.IsNullOrWhiteSpace(oldCover))
                    {
                        affectedCoverKeys.Add(oldCover);
                    }

                    if (!string.IsNullOrWhiteSpace(updated.CoverKey))
                    {
                        affectedCoverKeys.Add(updated.CoverKey);
                    }

                    if (HasSortOrGroupFieldChanged(beforeTrack, updated, layout, groupedView))
                    {
                        sortOrGroupChanged = true;
                    }

                    var oldGlowKey = CurrentRow is { } currentBefore &&
                                     string.Equals(currentBefore.Track.Path, updated.Path, StringComparison.OrdinalIgnoreCase)
                        ? BuildGlowCacheKey(currentBefore.Track)
                        : BuildGlowCacheKey(beforeTrack);

                    target.UpdateTrack(updated);
                    SyncUpdatedTrackInVisibleRows(updated, target);
                    UpdateQueuedTrackMetadata(updated);
                    updatedRows.Add(target);
                    updatedPaths.Add(updated.Path);

                    if (CurrentRow is { } current &&
                        string.Equals(current.Track.Path, updated.Path, StringComparison.OrdinalIgnoreCase))
                    {
                        if (!ReferenceEquals(current, target))
                        {
                            current.UpdateTrack(updated);
                        }

                        updatedCurrent = (current, updated, oldGlowKey);
                    }
                }

                saved++;
            }
            catch (Exception ex)
            {
                _host.Logger.Error($"Tag edit failed for {beforeTrack.Path}", ex);
                failures.Add($"{System.IO.Path.GetFileName(beforeTrack.Path)}：{ex.Message}");
            }
        }

        // Deduplicated cover & glow invalidations across the whole batch.
        foreach (var coverKey in affectedCoverKeys)
        {
            _host.Covers?.Invalidate(coverKey);
            _host.CoverImages.Invalidate(coverKey);
        }

        foreach (var candidate in Tracks)
        {
            if ((!string.IsNullOrWhiteSpace(candidate.Track.CoverKey) && affectedCoverKeys.Contains(candidate.Track.CoverKey)) ||
                updatedPaths.Contains(candidate.Track.Path))
            {
                _host.NowPlayingGlow.Forget(BuildGlowCacheKey(candidate.Track));
            }
        }

        if (updatedCurrent is { } playing)
        {
            _host.NowPlayingGlow.Forget(playing.OldGlowKey);
            _host.NowPlayingGlow.Forget(BuildGlowCacheKey(playing.Updated));
            UpdateNowPlayingMetadata(playing.Row);
            BeginNowPlayingCoverLoad(playing.Updated);
            BeginNowPlayingBpmLoad(playing.Updated);
        }

        await ReloadSourcesAsync();

        var needsSourceRefresh = saved > 0 &&
            (SelectedSource?.IsSmart == true || IsFilterActive || sortOrGroupChanged);
        if (needsSourceRefresh)
        {
            await RefreshCurrentSourceAsync(preserveSelection: true);
        }
        else if (saved > 0)
        {
            var rowsToReload = new HashSet<TrackRowViewModel>(updatedRows);
            foreach (var candidate in Tracks)
            {
                if (updatedPaths.Contains(candidate.Track.Path) ||
                    (candidate.CoverImage is not null &&
                     !string.IsNullOrWhiteSpace(candidate.Track.CoverKey) &&
                     affectedCoverKeys.Contains(candidate.Track.CoverKey)))
                {
                    rowsToReload.Add(candidate);
                }
            }

            foreach (var rowToReload in rowsToReload)
            {
                await LoadRowCoverAsync(rowToReload, force: true);
            }

            await ReloadAffectedGroupCoversAsync(affectedCoverKeys, updatedPaths);
            RebuildNowPlayingPlaylist();
        }

        if (failures.Count > 0)
        {
            _dialogs.Error($"{operation}保存完成：成功 {saved} 个，失败 {failures.Count} 个。\n" +
                           string.Join("\n", failures.Take(5)));
            SetStatus($"{operation}保存：成功 {saved} 个，失败 {failures.Count} 个");
        }
        else
        {
            _host.Logger.Info($"{operation} saved: {saved} file(s)");
            SetStatus(saved > 1 ? $"已保存 {saved} 个文件的{operation}" : $"{operation}已保存");
        }

        return saved;
    }

    private void SyncUpdatedTrackInVisibleRows(Track updated, TrackRowViewModel? exclude = null)
    {
        foreach (var row in Tracks)
        {
            if (!ReferenceEquals(row, exclude) &&
                string.Equals(row.Track.Path, updated.Path, StringComparison.OrdinalIgnoreCase))
            {
                row.UpdateTrack(updated);
            }
        }

        foreach (var row in NowPlayingPlaylistRows)
        {
            if (!ReferenceEquals(row, exclude) &&
                string.Equals(row.Track.Path, updated.Path, StringComparison.OrdinalIgnoreCase))
            {
                row.UpdateTrack(updated);
            }
        }
    }

    private static bool HasSortOrGroupFieldChanged(
        Track before,
        Track after,
        PlaylistViewLayout layout,
        bool grouped)
    {
        if (grouped)
        {
            if (!string.Equals(before.Album, after.Album, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(before.AlbumArtist, after.AlbumArtist, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (layout.GroupSortByDiscTrack &&
                (before.DiscNumber != after.DiscNumber || before.TrackNumber != after.TrackNumber))
            {
                return true;
            }
        }

        return layout.SortColumn switch
        {
            nameof(TrackRowViewModel.Title) => !string.Equals(before.Title, after.Title, StringComparison.OrdinalIgnoreCase),
            nameof(TrackRowViewModel.Artist) => !string.Equals(before.Artist, after.Artist, StringComparison.OrdinalIgnoreCase),
            nameof(TrackRowViewModel.Album) => !string.Equals(before.Album, after.Album, StringComparison.OrdinalIgnoreCase),
            nameof(TrackRowViewModel.AlbumArtist) => !string.Equals(before.AlbumArtist, after.AlbumArtist, StringComparison.OrdinalIgnoreCase),
            nameof(TrackRowViewModel.AlbumGroupKey) =>
                !string.Equals(before.Album, after.Album, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(before.AlbumArtist, after.AlbumArtist, StringComparison.OrdinalIgnoreCase),
            nameof(TrackRowViewModel.Genre) => !string.Equals(before.Genre, after.Genre, StringComparison.OrdinalIgnoreCase),
            nameof(TrackRowViewModel.Comment) => !string.Equals(before.Comment, after.Comment, StringComparison.OrdinalIgnoreCase),
            nameof(TrackRowViewModel.YearSort) => before.Year != after.Year,
            nameof(TrackRowViewModel.TrackNumberSort) or nameof(TrackRowViewModel.SortIndex) =>
                before.TrackNumber != after.TrackNumber,
            nameof(TrackRowViewModel.DiscNumberSort) => before.DiscNumber != after.DiscNumber,
            _ => false
        };
    }

    // =====================================================================
    // 文件操作（ADR-021）：复制到 / 移动到 / 删除到回收站
    // =====================================================================

    /// <summary>「文件操作」菜单作用到的行：优先多选，否则回退到当前行。</summary>
    public IReadOnlyList<TrackRowViewModel> GetFileOperationTargets()
    {
        var rows = Tracks.Where(IsRowSelected).ToList();
        if (rows.Count == 0 && SelectedRow is not null)
        {
            rows.Add(SelectedRow);
        }

        return rows;
    }

    /// <summary>记住「复制到 / 移动到」的目标文件夹（去重、限量，见 <see cref="FileDestinations"/>）。</summary>
    public void RememberFileDestination(string directory)
    {
        if (!FileDestinations.Add(Settings.FileDestinations, directory))
        {
            return;
        }

        QueueSettingsSave();
        SetStatus($"已记住目标文件夹：{directory}");
    }

    public Task CopySelectedFilesAsync(string? destinationDirectory = null) =>
        TransferSelectedFilesAsync(move: false, destinationDirectory);

    public Task MoveSelectedFilesAsync(string? destinationDirectory = null) =>
        TransferSelectedFilesAsync(move: true, destinationDirectory);

    /// <summary>把选中的文件移到回收站（可还原），并同步媒体库/播放列表状态。</summary>
    public async Task DeleteSelectedFilesAsync()
    {
        var rows = GetFileOperationTargets();
        if (rows.Count == 0)
        {
            SetStatus("请先在列表中选择歌曲");
            return;
        }

        if (rows.Any(r => MediaPath.IsCuePath(r.Track.Path)))
        {
            _dialogs.Info("CUE 单文件专辑的文件操作针对整张专辑的 .cue 与音频文件，请在资源管理器中处理。", "删除文件");
            return;
        }

        var paths = rows
            .Select(r => r.Track.Path)
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (paths.Count == 0)
        {
            return;
        }

        var message = paths.Count == 1
            ? $"将文件“{System.IO.Path.GetFileName(paths[0])}”移到回收站？\n\n可以随时从回收站还原。"
            : $"将 {paths.Count} 个文件移到回收站？\n\n可以随时从回收站还原。";
        if (!_dialogs.Confirm(message, "删除文件"))
        {
            return;
        }

        SetStatus($"正在把 {paths.Count} 个文件移到回收站…");
        try
        {
            // 若待删文件正是当前播放曲目，先释放播放器句柄，避免回收站因文件被占用而失败。
            StopPlaybackIfAffected(paths);

            FileOperationResult result;
            using (BeginSuppressWatchPaths(paths))
            {
                result = await _host.Files.DeleteToRecycleBinAsync(paths);
            }

            var deleted = result.Items.Where(i => i.Succeeded).Select(i => i.SourcePath).ToList();
            var playlistRemoved = 0;
            if (deleted.Count > 0)
            {
                await _librarySyncGate.WaitAsync();
                try
                {
                    await Task.Run(async () =>
                    {
                        await _host.LibraryRepository.MarkTracksMissingAsync(deleted);
                        try
                        {
                            // ADR-021（A1 修订）：删除到回收站是用户确认过的删除，播放列表里的条目也一并移除，
                            // 避免列表里留下永远无法播放的缺失行。
                            playlistRemoved = await _host.PlaylistRepository.RemovePlaylistItemsByPathAsync(deleted);
                        }
                        catch (Exception ex)
                        {
                            // 播放列表清理失败不阻断“已删除文件”状态：文件已经进回收站、曲目行已标记缺失，
                            // 这里只降级为 WARN，界面刷新与部分失败提示保持原行为。
                            _host.Logger.Warn($"Removing deleted files from playlists failed: {ex.Message}");
                        }

                        foreach (var path in deleted)
                        {
                            _host.Waveforms.Invalidate(path);
                        }

                        try
                        {
                            await _host.BpmCache.DeletePathsAsync(deleted);
                        }
                        catch (Exception ex)
                        {
                            _host.Logger.Warn($"Removing BPM cache for deleted files failed: {ex.Message}");
                        }

                        try
                        {
                            await _host.ChordCache.DeletePathsAsync(deleted);
                        }
                        catch (Exception ex)
                        {
                            _host.Logger.Warn($"Removing chord cache for deleted files failed: {ex.Message}");
                        }
                    });
                }
                finally
                {
                    _librarySyncGate.Release();
                }

                if (playlistRemoved > 0)
                {
                    // INFO 日志独立于“是否整体成功”分支记录移除数，部分失败时也能追溯。
                    _host.Logger.Info($"Playlist items removed for deleted files: {playlistRemoved} item(s)");
                }

                RemovePathsFromQueue(deleted);
                await ReloadSourcesAsync();
                await RefreshCurrentSourceAsync(preserveSelection: true);
            }

            if (result.Failed == 0)
            {
                _host.Logger.Info($"Files moved to recycle bin: {deleted.Count} file(s)");
                SetStatus(playlistRemoved > 0
                    ? $"已把 {deleted.Count} 个文件移到回收站，并从播放列表移除 {playlistRemoved} 项"
                    : $"已把 {deleted.Count} 个文件移到回收站");
            }
            else
            {
                var details = string.Join("\n", result.Items.Where(i => !i.Succeeded)
                    .Take(5)
                    .Select(i => $"{System.IO.Path.GetFileName(i.SourcePath)}：{i.Error}"));
                _host.Logger.Warn($"Recycle bin delete failed: {result.Failed} of {paths.Count} file(s)");
                _dialogs.Error($"删除完成：成功 {deleted.Count} 个，失败 {result.Failed} 个。\n{details}");
                SetStatus($"删除到回收站：成功 {deleted.Count} 个，失败 {result.Failed} 个");
            }
        }
        catch (Exception ex)
        {
            _host.Logger.Error("Delete to recycle bin failed", ex);
            _dialogs.Error($"删除文件失败：{ex.Message}");
            SetStatus("删除文件失败");
        }
    }

    private async Task TransferSelectedFilesAsync(bool move, string? destinationDirectory)
    {
        var rows = GetFileOperationTargets();
        if (rows.Count == 0)
        {
            SetStatus("请先在列表中选择歌曲");
            return;
        }

        if (rows.Any(r => MediaPath.IsCuePath(r.Track.Path)))
        {
            _dialogs.Info("CUE 单文件专辑的文件操作针对整张专辑的 .cue 与音频文件，请在资源管理器中处理。", "文件操作");
            return;
        }

        var paths = rows
            .Select(r => r.Track.Path)
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (paths.Count == 0)
        {
            return;
        }

        var destination = destinationDirectory;
        if (string.IsNullOrWhiteSpace(destination))
        {
            destination = _dialogs.PickFolder(move ? "选择移动到的文件夹" : "选择复制到的文件夹");
            if (string.IsNullOrWhiteSpace(destination))
            {
                return;
            }

            RememberFileDestination(destination);
        }

        var verb = move ? "移动" : "复制";
        if (move)
        {
            var message = paths.Count == 1
                ? $"将文件“{System.IO.Path.GetFileName(paths[0])}”移动到：\n{destination}\n\n原位置的文件会被移除。"
                : $"将 {paths.Count} 个文件移动到：\n{destination}\n\n原位置的文件会被移除。";
            if (!_dialogs.Confirm(message, "移动文件"))
            {
                return;
            }
        }

        SetStatus($"正在{verb} {paths.Count} 个文件…");
        try
        {
            if (move)
            {
                StopPlaybackIfAffected(paths);
            }

            var initialSuppressPaths = new List<string>(paths.Count * 2);
            foreach (var p in paths)
            {
                initialSuppressPaths.Add(p);
                initialSuppressPaths.Add(System.IO.Path.Combine(destination, System.IO.Path.GetFileName(p)));
            }

            FileOperationResult? result = null;
            using (BeginSuppressWatchPaths(initialSuppressPaths))
            {
                result = move
                    ? await _host.Files.MoveAsync(paths, destination)
                    : await _host.Files.CopyAsync(paths, destination);

                foreach (var item in result.Items)
                {
                    SuppressWatchPath(item.SourcePath);
                    if (!string.IsNullOrWhiteSpace(item.TargetPath))
                    {
                        SuppressWatchPath(item.TargetPath);
                    }
                }
            }

            await ApplyFileTransferResultAsync(move, result);

            if (result.Failed == 0)
            {
                SetStatus($"已{verb} {result.Succeeded} 个文件到 {destination}");
            }
            else
            {
                var details = string.Join("\n", result.Items.Where(i => !i.Succeeded)
                    .Take(5)
                    .Select(i => $"{System.IO.Path.GetFileName(i.SourcePath)}：{i.Error}"));
                _host.Logger.Warn($"File transfer failed: {result.Failed} of {paths.Count} file(s)");
                _dialogs.Error($"{verb}完成：成功 {result.Succeeded} 个，失败 {result.Failed} 个。\n{details}");
                SetStatus($"{verb}：成功 {result.Succeeded} 个，失败 {result.Failed} 个");
            }
        }
        catch (Exception ex)
        {
            _host.Logger.Error($"File transfer failed (move={move})", ex);
            _dialogs.Error($"{verb}文件失败：{ex.Message}");
            SetStatus($"{verb}文件失败");
        }
    }

    /// <summary>文件已成功复制/移动后，同步数据库与当前列表（复制入库、移动改路径）。</summary>
    private async Task ApplyFileTransferResultAsync(bool move, FileOperationResult result)
    {
        var succeeded = result.Items
            .Where(i => i.Succeeded && !string.IsNullOrWhiteSpace(i.TargetPath))
            .ToList();
        if (succeeded.Count == 0)
        {
            return;
        }

        List<string> changedPaths;
        await _librarySyncGate.WaitAsync();
        try
        {
            changedPaths = await Task.Run(async () =>
            {
                var folders = await _host.LibraryRepository.GetFoldersAsync();
                var movedSources = new List<string>(succeeded.Count);
                var copyByFolder = new Dictionary<long, List<string>>();
                foreach (var item in succeeded)
                {
                    var target = item.TargetPath!;
                    movedSources.Add(item.SourcePath);
                    var folder = folders.FirstOrDefault(f => PathUtil.IsUnderFolder(target, f.Path));
                    if (move)
                    {
                        await _host.LibraryRepository.UpdateTrackPathAsync(item.SourcePath, target, folder?.Id);
                        _host.Waveforms.Invalidate(item.SourcePath);
                    }
                    else if (folder is not null)
                    {
                        // 复制到媒体库文件夹内的文件聚合后批量索引，减少逐文件写库事务开销。
                        if (!copyByFolder.TryGetValue(folder.Id, out var list))
                        {
                            list = [];
                            copyByFolder[folder.Id] = list;
                        }

                        list.Add(target);
                    }
                }

                foreach (var (folderId, copyTargets) in copyByFolder)
                {
                    await _host.Scanner.IndexFilesAsync(copyTargets, inLibrary: true, folderId);
                }

                return movedSources;
            });
        }
        finally
        {
            _librarySyncGate.Release();
        }

        if (move)
        {
            foreach (var item in succeeded)
            {
                RemapMovedPathInQueue(item.SourcePath, item.TargetPath!);
            }

            StopPlaybackIfAffected(changedPaths);
        }

        await ReloadSourcesAsync();
        await RefreshCurrentSourceAsync(preserveSelection: true);
    }

    /// <summary>正在播放的文件被移动/删除后停止播放（否则当前行与磁盘上的文件会对不上）。</summary>
    private void StopPlaybackIfAffected(IReadOnlyCollection<string> affectedPaths)
    {
        var playing = _host.Player.CurrentTrackPath;
        if (playing is null || !affectedPaths.Contains(playing, StringComparer.OrdinalIgnoreCase))
        {
            return;
        }

        Stop();
        SetStatus("正在播放的文件已被移动或删除，播放已停止");
    }

    [RelayCommand]
    private void RevealInExplorer(TrackRowViewModel? row)
    {
        row ??= SelectedRow;
        if (row is null)
        {
            return;
        }

        try
        {
            // CUE 分轨没有自己的文件，优先定位到它背后的音频文件；音频缺失时回退到 .cue 文件本身。
            var physicalPath = _host.Media.ResolvePlayablePath(row.Track.Path);
            if (MediaPath.IsCuePath(physicalPath) || !File.Exists(physicalPath))
            {
                var containerPath = MediaPath.GetContainerPath(row.Track.Path);
                if (File.Exists(containerPath))
                {
                    physicalPath = containerPath;
                }
            }

            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{physicalPath}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            SetStatus($"无法打开资源管理器：{ex.Message}");
        }
    }

    [RelayCommand]
    private void OpenLogs()
    {
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", _host.Paths.LogsDirectory) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            SetStatus($"无法打开日志目录：{ex.Message}");
        }
    }

    [RelayCommand]
    private void OpenConfigFolder()
    {
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", _host.Paths.ConfigDirectory) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            SetStatus($"无法打开配置目录：{ex.Message}");
        }
    }

    // =====================================================================
    // M3U8 播放列表导入导出与失效条目清理（B4-07）
    // =====================================================================

    [RelayCommand]
    private async Task ExportPlaylistM3u8Async()
    {
        var tracks = GetPlaybackOrder().Select(r => r.Track).ToList();
        if (tracks.Count == 0)
        {
            tracks = Tracks.Select(r => r.Track).ToList();
        }

        if (tracks.Count == 0)
        {
            SetStatus("当前列表为空，无可导出的歌曲");
            return;
        }

        var skippedCue = tracks.Count(track => MediaPath.IsCuePath(track.Path));
        if (skippedCue > 0)
        {
            // CUE 分轨没有独立文件路径，写进 M3U 后其他播放器无法解析。
            tracks = tracks.Where(track => !MediaPath.IsCuePath(track.Path)).ToList();
            if (tracks.Count == 0)
            {
                SetStatus("当前列表只有 CUE 分轨，暂不支持导出 M3U8");
                return;
            }
        }

        var path = _dialogs.PickSaveFile(
            "M3U8 播放列表|*.m3u8|M3U 播放列表|*.m3u",
            $"{SanitizeFileName(PlaylistTitle)}.m3u8");
        if (path is null)
        {
            return;
        }

        try
        {
            await Task.Run(() => M3u8PlaylistSerializer.WriteFile(path, tracks));
            SetStatus(skippedCue > 0
                ? $"已导出 {tracks.Count} 首歌曲到：{path}（跳过 {skippedCue} 个 CUE 分轨）"
                : $"已导出 {tracks.Count} 首歌曲到：{path}");
        }
        catch (Exception ex)
        {
            _host.Logger.Error("Exporting M3U8 playlist failed", ex);
            _dialogs.Error($"导出 M3U8 失败：{ex.Message}");
        }
    }

    [RelayCommand]
    private async Task ImportPlaylistM3u8Async()
    {
        var path = _dialogs.PickOpenFile("M3U8 / M3U 播放列表|*.m3u8;*.m3u|所有文件|*.*");
        if (path is null)
        {
            return;
        }

        try
        {
            var (parsedCount, existing, missingCount, expandedPaths) = await Task.Run(() =>
            {
                var parsedPaths = M3u8PlaylistSerializer.ReadFile(path);
                if (parsedPaths.Count == 0)
                {
                    return (0, new List<string>(), 0, new List<string>());
                }

                var found = parsedPaths.Where(p => _host.Media.Exists(p)).ToList();
                var missing = parsedPaths.Count - found.Count;
                if (found.Count == 0)
                {
                    return (parsedPaths.Count, found, missing, new List<string>());
                }

                var coveredCueAudio = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var cueTracksBySheet = new Dictionary<string, IReadOnlyList<EchoGarage.Infrastructure.Cue.ResolvedCueTrack>>(
                    StringComparer.OrdinalIgnoreCase);
                foreach (var cuePath in found.Where(PathUtil.IsCueSheet))
                {
                    if (cueTracksBySheet.ContainsKey(cuePath))
                    {
                        continue;
                    }

                    var loaded = _host.CueSheets.LoadTracks(cuePath);
                    cueTracksBySheet[cuePath] = loaded;
                    foreach (var cueTrack in loaded)
                    {
                        coveredCueAudio.Add(cueTrack.AudioPath);
                    }
                }

                var expanded = new List<string>(found.Count);
                var seenExpanded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var itemPath in found)
                {
                    if (PathUtil.IsCueSheet(itemPath))
                    {
                        if (cueTracksBySheet.TryGetValue(itemPath, out var loaded))
                        {
                            foreach (var cueTrack in loaded)
                            {
                                if (seenExpanded.Add(cueTrack.StoragePath))
                                {
                                    expanded.Add(cueTrack.StoragePath);
                                }
                            }
                        }
                    }
                    else if (!coveredCueAudio.Contains(itemPath) && seenExpanded.Add(itemPath))
                    {
                        expanded.Add(itemPath);
                    }
                }

                return (parsedPaths.Count, found, missing, expanded);
            });

            if (parsedCount == 0)
            {
                SetStatus("所选 M3U8 文件中没有有效的歌曲路径");
                return;
            }

            if (existing.Count == 0)
            {
                SetStatus($"所选 M3U8 中的 {parsedCount} 个文件均不存在于磁盘");
                return;
            }

            var baseName = Path.GetFileNameWithoutExtension(path)?.Trim();
            if (string.IsNullOrWhiteSpace(baseName))
            {
                baseName = "导入播放列表";
            }

            var name = baseName;
            var suffix = 2;
            while (PlaylistNameExists(name))
            {
                name = $"{baseName} ({suffix++})";
            }

            SetStatus($"正在导入 M3U8“{name}”（{expandedPaths.Count} 首）…");
            var existingByPath = await Task.Run(() => _host.LibraryRepository.GetTracksByPathsAsync(expandedPaths));
            var missingFromDb = expandedPaths.Where(p => !existingByPath.ContainsKey(p)).ToList();
            var indexed = missingFromDb.Count > 0 ? await IndexFilesAsync(missingFromDb) : [];

            var trackMap = new Dictionary<string, Track>(existingByPath, StringComparer.OrdinalIgnoreCase);
            foreach (var track in indexed)
            {
                trackMap[track.Path] = track;
            }

            var tracks = expandedPaths
                .Select(p => trackMap.TryGetValue(p, out var track) ? track : null)
                .Where(t => t is not null)
                .Select(t => t!)
                .ToList();

            if (tracks.Count == 0)
            {
                SetStatus($"未能读取“{name}”中的任何音频文件");
                return;
            }

            var playlist = await Task.Run(async () =>
            {
                var created = await _host.PlaylistRepository.CreatePlaylistAsync(name, PlaylistKind.Normal, null);
                await _host.PlaylistRepository.AddPlaylistItemsAsync(created.Id, tracks, skipExisting: true);
                return created;
            });
            await ReloadSourcesAsync();

            var node = Sources.FirstOrDefault(s => s.Kind == SourceKind.Playlist && s.Playlist?.Id == playlist.Id);
            if (node is not null)
            {
                await SelectSourceAsync(node);
            }

            SetStatus(missingCount > 0
                ? $"已导入 M3U8“{name}”：{tracks.Count} 首（跳过 {missingCount} 个不存在文件）"
                : $"已导入 M3U8“{name}”：{tracks.Count} 首");
        }
        catch (Exception ex)
        {
            _host.Logger.Error("Importing M3U8 playlist failed", ex);
            _dialogs.Error($"导入 M3U8 失败：{ex.Message}");
        }
    }

    [RelayCommand]
    private async Task CleanupMissingEntriesAsync()
    {
        try
        {
            if (SelectedSource is { Kind: SourceKind.Playlist, Playlist: { IsSmart: false } playlist })
            {
                if (!_dialogs.Confirm(
                        $"将从播放列表“{playlist.Name}”中移除所有本地文件已不存在的失效条目。是否继续？",
                        "清理失效条目"))
                {
                    return;
                }

                var removed = await Task.Run(() => _host.PlaylistRepository.RemoveMissingPlaylistItemsAsync(playlist.Id));
                await ReloadSourcesAsync();
                await RefreshCurrentSourceAsync();
                SetStatus(removed == 0 ? "当前播放列表没有失效条目" : $"已清理 {removed} 条失效条目");
                return;
            }

            if (!_dialogs.Confirm(
                    "将从媒体库索引中清理所有已失效（文件不存在）的歌曲记录，并刷新当前列表。是否继续？",
                    "清理失效条目"))
            {
                return;
            }

            var purged = await Task.Run(() => _host.LibraryRepository.PurgeMissingTracksAsync());
            _host.TagSuggestions.Invalidate();
            await ReloadSourcesAsync();
            await RefreshCurrentSourceAsync();
            SetStatus(purged == 0 ? "媒体库没有失效条目" : $"已清理 {purged} 条失效条目");
        }
        catch (Exception ex)
        {
            _host.Logger.Error("Cleaning up missing entries failed", ex);
            _dialogs.Error($"清理失效条目失败：{ex.Message}");
        }
    }

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(name.Select(ch => Array.IndexOf(invalid, ch) >= 0 ? '_' : ch).ToArray()).Trim();
        return string.IsNullOrWhiteSpace(cleaned) ? "playlist" : cleaned;
    }
}
