using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Enumeration;
using EchoGarage.Core.Abstractions;
using EchoGarage.Core.Models;
using EchoGarage.Core.Services;
using EchoGarage.Infrastructure.Cue;

namespace EchoGarage.Infrastructure.Library;

public sealed class LibraryScanner : ILibraryScanner
{
    private readonly ILibraryRepository _repository;
    private readonly ITagService _tagService;
    private readonly IAppLogger _logger;
    private readonly CueSheetRegistry _cueSheets;
    private readonly Func<string, IEnumerable<string>>? _enumerateFiles;

    public LibraryScanner(
        ILibraryRepository repository,
        ITagService tagService,
        IAppLogger logger,
        CueSheetRegistry? cueSheets = null)
        : this(repository, tagService, logger, cueSheets ?? new CueSheetRegistry(logger), null)
    {
    }

    internal LibraryScanner(
        ILibraryRepository repository,
        ITagService tagService,
        IAppLogger logger,
        Func<string, IEnumerable<string>>? enumerateFiles)
        : this(repository, tagService, logger, null, enumerateFiles)
    {
    }

    internal LibraryScanner(
        ILibraryRepository repository,
        ITagService tagService,
        IAppLogger logger,
        CueSheetRegistry? cueSheets,
        Func<string, IEnumerable<string>>? enumerateFiles)
    {
        _repository = repository;
        _tagService = tagService;
        _logger = logger;
        _cueSheets = cueSheets ?? new CueSheetRegistry(logger);
        _enumerateFiles = enumerateFiles;
    }

    public async Task<ScanResult> ScanFolderAsync(LibraryFolder folder, IProgress<ScanProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var stopwatch = Stopwatch.StartNew();

        if (!Directory.Exists(folder.Path))
        {
            // A temporarily unavailable drive or a deleted folder must not mark the whole
            // library as missing; keep the cached metadata and let the next scan decide.
            _logger.Warn($"Library folder is not available, skipping scan: {folder.Path}");
            stopwatch.Stop();
            return new ScanResult(folder.Path, 0, 0, 0, 0, 0, stopwatch.Elapsed);
        }

        var files = EnumerateMediaFiles(folder.Path);
        if (files is null)
        {
            stopwatch.Stop();
            return new ScanResult(folder.Path, 0, 0, 0, 0, 0, stopwatch.Elapsed);
        }

        var diskFileLookup = BuildDiskFileLookup(files);
        var existingStates = await _repository.GetTrackStatesAsync(folder.Id, cancellationToken);
        var existing = BuildExistingStateMap(existingStates, diskFileLookup, out var duplicateStalePaths);

        var items = ExpandScanItems(files, diskFileLookup, existing);
        progress?.Report(new ScanProgress(folder.Path, 0, items.Count, null, "比对文件"));

        var expected = new HashSet<string>(items.Select(item => item.StoragePath), StringComparer.OrdinalIgnoreCase);

        var changed = new List<ScanItem>(Math.Max(16, items.Count / 10));
        var unchangedCueCandidates = new List<ScanItem>();
        var skipped = 0;
        foreach (var item in items)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (item.UnprobedCueTrack is not null)
            {
                unchangedCueCandidates.Add(item);
                continue;
            }

            if (existing.TryGetValue(item.StoragePath, out var state) &&
                !state.IsMissing &&
                IsUnchanged(item, state))
            {
                if (item.CueTrack is not null)
                {
                    unchangedCueCandidates.Add(item);
                }
                else
                {
                    skipped++;
                }

                continue;
            }

            changed.Add(item);
        }

        // CUE 分轨以 max(cue.mtime, audio.mtime) 为文件戳：若音频时间戳晚于 .cue，
        // 替换为旧时间戳的修正版 .cue 时文件戳可能不变。由于 .cue 已在 ExpandScanItems 中解析，
        // 这里一次批量比对缓存字段即可准确检出元数据变化，避免漏扫。
        if (unchangedCueCandidates.Count > 0)
        {
            var existingCueRows = await _repository.GetTracksByPathsAsync(
                unchangedCueCandidates.Select(c => c.StoragePath).ToList(),
                cancellationToken);
            foreach (var candidate in unchangedCueCandidates)
            {
                if (existingCueRows.TryGetValue(candidate.StoragePath, out var cachedRow) &&
                    CueMetadataMatches(candidate, cachedRow))
                {
                    skipped++;
                }
                else
                {
                    changed.Add(candidate);
                }
            }
        }

        var removed = existing
            .Where(kv => !kv.Value.IsMissing && !expected.Contains(kv.Key))
            .Select(kv => kv.Value.Path)
            .ToList();

        var indexed = new ConcurrentBag<Track>();
        var failed = 0;
        var processed = 0;
        var parallelism = Math.Clamp(Environment.ProcessorCount, 2, 8);

        await Parallel.ForEachAsync(changed, new ParallelOptions
        {
            MaxDegreeOfParallelism = parallelism,
            CancellationToken = cancellationToken
        }, async (item, token) =>
        {
            try
            {
                var track = BuildTrack(item, inLibrary: true, folderId: folder.Id, existingTrack: null);
                if (track is not null)
                {
                    indexed.Add(track);
                }
                else
                {
                    Interlocked.Increment(ref failed);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Interlocked.Increment(ref failed);
                _logger.Warn($"Failed to index {item.StoragePath}: {ex.Message}");
            }

            var current = Interlocked.Increment(ref processed);
            if (current % 25 == 0 || current == changed.Count)
            {
                progress?.Report(new ScanProgress(folder.Path, current, changed.Count, item.StoragePath, "读取标签"));
            }

            await Task.CompletedTask;
        }).ConfigureAwait(false);

        var indexedList = indexed.ToList();
        if (indexedList.Count > 0)
        {
            await _repository.UpsertTracksAsync(indexedList, cancellationToken);
        }

        CollectStaleCaseDuplicatePaths(existing, expected, indexedList, duplicateStalePaths, removed);

        if (removed.Count > 0)
        {
            await _repository.MarkTracksMissingAsync(removed, cancellationToken);
        }

        var nowUtc = DateTime.UtcNow;
        var shouldUpdateScanTime = indexedList.Count > 0 ||
                                   removed.Count > 0 ||
                                   folder.LastScanAtUtc is null ||
                                   (nowUtc - folder.LastScanAtUtc.Value) >= TimeSpan.FromMinutes(10);
        if (shouldUpdateScanTime)
        {
            await _repository.UpdateFolderScanTimeAsync(folder.Id, nowUtc, cancellationToken);
        }

        stopwatch.Stop();
        // Added 按历史契约记录本次写入（新增 + 更新）的总数；Updated 置 0 避免调用方把 Added + Updated 重复累加。
        var result = new ScanResult(folder.Path, indexedList.Count, 0, removed.Count, skipped, failed, stopwatch.Elapsed);
        _logger.Info($"Scan finished for {folder.Path}: added/updated={result.Added}, removed={result.Removed}, unchanged={result.Skipped}, failed={result.Failed}, elapsed={result.Elapsed.TotalSeconds:F1}s");
        return result;
    }

    public async Task<Track?> IndexFileAsync(string path, bool inLibrary, long? folderId = null,
        CancellationToken cancellationToken = default)
    {
        var normalized = PathUtil.Normalize(path);
        if (MediaPath.TryParseCuePath(normalized, out _, out _))
        {
            if (!_cueSheets.TryResolve(normalized, out var resolved) || resolved is null)
            {
                return null;
            }

            var cueInfo = new FileInfo(resolved.Sheet.Path);
            if (!cueInfo.Exists)
            {
                return null;
            }

            var existingCueTrack = await _repository.GetTrackByPathAsync(normalized, cancellationToken);
            var cueTrack = BuildCueTrack(resolved, cueInfo, inLibrary, folderId, existingCueTrack);
            if (cueTrack is not null)
            {
                await _repository.UpsertTrackAsync(cueTrack, cancellationToken);
            }

            return cueTrack;
        }

        if (PathUtil.IsCueSheet(normalized))
        {
            // A sheet expands into several tracks; callers importing a sheet must use
            // IndexFilesAsync (which expands it) instead of asking for a single track.
            return null;
        }

        if (!File.Exists(normalized))
        {
            return null;
        }

        var existing = await _repository.GetTrackByPathAsync(normalized, cancellationToken);
        var track = BuildTrack(new ScanItem(normalized, null, null), inLibrary, folderId, existing);
        if (track is null)
        {
            return null;
        }

        await _repository.UpsertTrackAsync(track, cancellationToken);
        return track;
    }

    public Task<IReadOnlyList<Track>> IndexFilesAsync(IEnumerable<string> paths, bool inLibrary,
        IProgress<ScanProgress>? progress = null, CancellationToken cancellationToken = default) =>
        IndexFilesAsync(paths, inLibrary, folderId: null, progress, cancellationToken);

    public async Task<IReadOnlyList<Track>> IndexFilesAsync(IEnumerable<string> paths, bool inLibrary, long? folderId,
        IProgress<ScanProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        var normalizedPaths = new List<string>();
        foreach (var path in paths.Where(PathUtil.IsSupportedAudio))
        {
            if (PathUtil.TryNormalize(path, out var normalized))
            {
                normalizedPaths.Add(normalized);
            }
        }

        // 先展开 .cue 并记录其覆盖的音频文件，避免拖入/打开整个 CUE 专辑目录时把整轨音频也当成独立曲目重复导入。
        var storages = new List<string>(normalizedPaths.Count);
        var coveredAudio = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var resolvedCueTracks = new Dictionary<string, ResolvedCueTrack>(StringComparer.OrdinalIgnoreCase);
        foreach (var normalized in normalizedPaths)
        {
            if (!PathUtil.IsCueSheet(normalized))
            {
                continue;
            }

            var sheet = _cueSheets.TryLoad(normalized, out _);
            if (sheet is not null && sheet.IsSplitTrackSheet)
            {
                // 分轨式多 FILE CUE（如 EAC 多 WAV 备份 CUE）：直接导入其指向的独立物理音频文件，
                // 不把已经拆分的独立音轨劫持为只读虚拟分轨。
                foreach (var track in sheet.Tracks)
                {
                    var (exists, actualPath, _) = _cueSheets.ResolveAudioPath(track.FilePath);
                    if (exists)
                    {
                        storages.Add(actualPath);
                    }
                }

                continue;
            }

            var cueTracks = _cueSheets.LoadTracks(normalized);
            foreach (var cueTrack in cueTracks)
            {
                coveredAudio.Add(cueTrack.AudioPath);
                resolvedCueTracks[cueTrack.StoragePath] = cueTrack;
                storages.Add(cueTrack.StoragePath);
            }
        }

        foreach (var normalized in normalizedPaths)
        {
            if (PathUtil.IsCueSheet(normalized))
            {
                continue;
            }

            if (MediaPath.TryParseCuePath(normalized, out _, out _))
            {
                storages.Add(normalized);
                continue;
            }

            if (coveredAudio.Contains(normalized))
            {
                continue;
            }

            // 媒体库内的音频若被同级有效 .cue 引用，不能按独立单轨入库，否则会与 CUE 分轨行重复；
            // 仅当关联 CUE 真正解析出可用分轨时才改走分轨（损坏 CUE 或外部文件仍按普通文件处理）。
            if (inLibrary)
            {
                var siblingCueTracks = FindValidCueTracksForAudio(normalized);
                if (siblingCueTracks.Count > 0)
                {
                    coveredAudio.Add(normalized);
                    foreach (var cueTrack in siblingCueTracks)
                    {
                        resolvedCueTracks[cueTrack.StoragePath] = cueTrack;
                        storages.Add(cueTrack.StoragePath);
                    }

                    continue;
                }
            }

            storages.Add(normalized);
        }

        storages = storages.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (storages.Count == 0)
        {
            return [];
        }

        var existingMap = await _repository.GetTracksByPathsAsync(storages, cancellationToken).ConfigureAwait(false);
        var results = new ConcurrentBag<Track>();
        var processed = 0;
        await Parallel.ForEachAsync(storages, new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 2, 8),
            CancellationToken = cancellationToken
        }, (storagePath, _) =>
        {
            try
            {
                existingMap.TryGetValue(storagePath, out var existing);
                Track? track;
                if ((resolvedCueTracks.TryGetValue(storagePath, out var resolved) ||
                     _cueSheets.TryResolve(storagePath, out resolved)) &&
                    resolved is not null)
                {
                    var cueInfo = new FileInfo(resolved.Sheet.Path);
                    track = cueInfo.Exists
                        ? BuildCueTrack(resolved, cueInfo, inLibrary, folderId, existing)
                        : null;
                }
                else if (!MediaPath.IsCuePath(storagePath) && File.Exists(storagePath))
                {
                    track = BuildTrack(new ScanItem(storagePath, null, null), inLibrary, folderId, existing);
                }
                else
                {
                    track = null;
                }

                if (track is not null)
                {
                    results.Add(track);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.Warn($"Failed to index {storagePath}: {ex.Message}");
            }

            var current = Interlocked.Increment(ref processed);
            if (current % 25 == 0 || current == storages.Count)
            {
                progress?.Report(new ScanProgress(string.Empty, current, storages.Count, storagePath, "读取标签"));
            }

            return ValueTask.CompletedTask;
        }).ConfigureAwait(false);

        if (!results.IsEmpty)
        {
            await _repository.UpsertTracksAsync(results.ToList(), cancellationToken);
        }

        return results.OrderBy(t => t.Path, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private List<ResolvedCueTrack> FindValidCueTracksForAudio(string audioPath)
    {
        var cuePaths = _cueSheets.FindCueSheetsForAudio(audioPath);
        if (cuePaths.Count == 0)
        {
            return [];
        }

        var matched = new List<ResolvedCueTrack>();
        foreach (var cuePath in cuePaths)
        {
            var cueTracks = _cueSheets.LoadTracks(cuePath);
            foreach (var cueTrack in cueTracks)
            {
                if (string.Equals(cueTrack.AudioPath, audioPath, StringComparison.OrdinalIgnoreCase))
                {
                    matched.Add(cueTrack);
                }
            }
        }

        return matched;
    }

    private Track? BuildTrack(ScanItem item, bool inLibrary, long? folderId, Track? existingTrack)
    {
        if (item.CueTrack is not null && item.CueInfo is not null)
        {
            return BuildCueTrack(item.CueTrack, item.CueInfo, inLibrary, folderId, existingTrack);
        }

        if (item.UnprobedCueTrack is not null && item.CueInfo is not null)
        {
            if (!_cueSheets.TryResolve(item.StoragePath, out var resolved) || resolved is null)
            {
                return null;
            }

            return BuildCueTrack(resolved, item.CueInfo, inLibrary, folderId, existingTrack);
        }

        FileInfo info;
        try
        {
            info = new FileInfo(item.StoragePath);
            if (!info.Exists)
            {
                return null;
            }
        }
        catch (Exception ex)
        {
            _logger.Warn($"Cannot stat {item.StoragePath}: {ex.Message}");
            return null;
        }

        AudioTagData? tags = null;
        try
        {
            tags = _tagService.ReadForIndex(item.StoragePath);
        }
        catch (Exception ex)
        {
            _logger.Warn($"Unable to read tags from {item.StoragePath} ({ex.GetType().Name}: {ex.Message}); indexing file name only.");
        }

        var title = string.IsNullOrWhiteSpace(tags?.Title)
            ? System.IO.Path.GetFileNameWithoutExtension(item.StoragePath)
            : tags!.Title;
        var album = tags?.Album ?? string.Empty;
        var albumArtist = string.IsNullOrWhiteSpace(tags?.AlbumArtist) ? tags?.Artist ?? string.Empty : tags!.AlbumArtist;

        var track = new Track
        {
            Path = item.StoragePath,
            FolderId = folderId ?? ((inLibrary || existingTrack?.IsInLibrary == true) ? existingTrack?.FolderId : null),
            IsInLibrary = inLibrary || existingTrack?.IsInLibrary == true,
            IsMissing = false,
            Title = title,
            Artist = tags?.Artist ?? string.Empty,
            Album = album,
            AlbumArtist = albumArtist,
            Composer = tags?.Composer ?? string.Empty,
            Genre = tags?.Genre ?? string.Empty,
            Comment = tags?.Comment ?? string.Empty,
            Year = tags?.Year,
            TrackNumber = tags?.TrackNumber ?? 0,
            DiscNumber = tags?.DiscNumber ?? 0,
            DurationMs = tags?.DurationMs ?? 0,
            Bitrate = tags?.Bitrate ?? 0,
            SampleRate = tags?.SampleRate ?? 0,
            Channels = tags?.Channels ?? 0,
            Codec = tags?.Codec ?? PathUtil.ExtensionDisplay(item.StoragePath),
            FileSize = info.Length,
            ModifiedAtUtc = info.LastWriteTimeUtc,
            AddedAtUtc = existingTrack?.AddedAtUtc ?? DateTime.UtcNow,
            LastPlayedAtUtc = existingTrack?.LastPlayedAtUtc,
            PlayCount = existingTrack?.PlayCount ?? 0,
            Rating = existingTrack?.Rating ?? 0,
            CoverKey = CoverKeyFactory.ForTrack(item.StoragePath, album, albumArtist)
        };

        return track;
    }

    private Track? BuildCueTrack(ResolvedCueTrack resolved, FileInfo cueInfo, bool inLibrary, long? folderId,
        Track? existingTrack)
    {
        var sheet = resolved.Sheet;
        var title = resolved.Title;
        if (string.IsNullOrWhiteSpace(title))
        {
            title = $"{System.IO.Path.GetFileNameWithoutExtension(sheet.Path)} ({resolved.Track.Number:00})";
        }

        var album = resolved.Album ?? string.Empty;
        var albumArtist = resolved.AlbumArtist ?? string.Empty;
        var probe = _cueSheets.GetProbe(resolved.AudioPath);

        // CUE 分轨的文件戳同时覆盖 .cue 与音频文件：任一变化（例如重新抓轨替换整段音频）
        // 都会让缓存行失效，无需额外 schema 字段。FileSize 取音频文件大小，因为分轨内容来自音频。
        var audioLength = 0L;
        var modifiedAtUtc = cueInfo.LastWriteTimeUtc;
        try
        {
            var audioInfo = new FileInfo(resolved.AudioPath);
            if (audioInfo.Exists)
            {
                audioLength = audioInfo.Length;
                if (audioInfo.LastWriteTimeUtc > modifiedAtUtc)
                {
                    modifiedAtUtc = audioInfo.LastWriteTimeUtc;
                }
            }
        }
        catch (Exception ex)
        {
            _logger.Debug($"Cannot stat CUE audio {resolved.AudioPath}: {ex.Message}");
        }

        var track = new Track
        {
            Path = resolved.StoragePath,
            FolderId = folderId ?? ((inLibrary || existingTrack?.IsInLibrary == true) ? existingTrack?.FolderId : null),
            IsInLibrary = inLibrary || existingTrack?.IsInLibrary == true,
            IsMissing = false,
            Title = title,
            Artist = resolved.Performer ?? string.Empty,
            Album = album,
            AlbumArtist = albumArtist,
            Composer = resolved.Track.Songwriter ?? string.Empty,
            Genre = resolved.Genre ?? string.Empty,
            Comment = sheet.Comment ?? string.Empty,
            Year = resolved.Year,
            TrackNumber = resolved.Track.Number,
            DiscNumber = sheet.DiscNumber ?? 0,
            DurationMs = resolved.DurationMs,
            Bitrate = probe?.Bitrate ?? 0,
            SampleRate = probe?.SampleRate ?? 0,
            Channels = probe?.Channels ?? 0,
            Codec = PathUtil.ExtensionDisplay(resolved.AudioPath),
            FileSize = audioLength > 0 ? audioLength : cueInfo.Length,
            ModifiedAtUtc = modifiedAtUtc,
            AddedAtUtc = existingTrack?.AddedAtUtc ?? DateTime.UtcNow,
            LastPlayedAtUtc = existingTrack?.LastPlayedAtUtc,
            PlayCount = existingTrack?.PlayCount ?? 0,
            Rating = existingTrack?.Rating ?? 0,
            CoverKey = CoverKeyFactory.ForTrack(sheet.Path, album, albumArtist)
        };

        if (probe is { SampleRate: > 0 } && track.DurationMs <= 0)
        {
            track.DurationMs = (int)Math.Clamp(probe.Duration.TotalMilliseconds, 1, int.MaxValue);
        }

        return track;
    }

    private static bool IsUnchanged(ScanItem item, TrackState state)
    {
        if (item.CueTrack is not null)
        {
            if (state.DurationMs != item.CueTrack.DurationMs)
            {
                return false;
            }
        }
        else if (item.HasFileMetadata)
        {
            // 单遍目录枚举已从 WIN32_FIND_DATA 带出文件大小与修改时间，未变化曲目零额外磁盘 stat。
            return state.DurationMs > 0 &&
                   item.FileLength == state.FileSize &&
                   item.FileModifiedAtUtc == state.ModifiedAtUtc;
        }

        try
        {
            var info = new FileInfo(item.CueInfo?.FullName ?? item.StoragePath);
            if (!info.Exists)
            {
                return false;
            }

            var expectedLength = info.Length;
            var expectedModifiedAtUtc = info.LastWriteTimeUtc;
            if (item.CueTrack is not null)
            {
                // 分轨缓存的有效性同时取决于音频文件：重新抓轨替换音频后必须重建时长与波形。
                var audioInfo = new FileInfo(item.CueTrack.AudioPath);
                if (!audioInfo.Exists)
                {
                    return false;
                }

                expectedLength = audioInfo.Length;
                if (audioInfo.LastWriteTimeUtc > expectedModifiedAtUtc)
                {
                    expectedModifiedAtUtc = audioInfo.LastWriteTimeUtc;
                }
            }

            // A cached row without a duration means its tag read failed at some point
            // (for example because of a broken reader in an older build). Treat it as
            // stale so the next scan repairs the title/artist/album from the file.
            return state.DurationMs > 0 &&
                   expectedLength == state.FileSize &&
                   expectedModifiedAtUtc == state.ModifiedAtUtc;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Expands the files found on disk into scan items. A valid CUE sheet becomes one item
    /// per track, and the audio files it references are not indexed as standalone rows.
    /// Split-track multi-FILE CUE sheets (1 FILE per track) are skipped so the standalone
    /// audio files keep full native tagging, BPM, ReplayGain and file-operation support.
    /// </summary>
    private List<ScanItem> ExpandScanItems(
        List<EnumeratedMediaFile> files,
        IReadOnlyDictionary<string, EnumeratedMediaFile> diskFileLookup,
        IReadOnlyDictionary<string, TrackState> existing)
    {
        var cueFiles = new List<EnumeratedMediaFile>();
        var audioFiles = new List<EnumeratedMediaFile>(files.Count);
        foreach (var file in files)
        {
            if (PathUtil.IsCueSheet(file.Path))
            {
                cueFiles.Add(file);
            }
            else
            {
                audioFiles.Add(file);
            }
        }

        var items = new List<ScanItem>(audioFiles.Count + cueFiles.Count);
        var coveredAudio = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var cueFile in cueFiles)
        {
            var sheet = _cueSheets.TryLoad(cueFile.Path, out var error);
            if (sheet is null)
            {
                _logger.Warn($"CUE 文件无法解析，将按普通音频索引目录中的文件：{cueFile.Path}（{error}）");
                continue;
            }

            if (sheet.IsSplitTrackSheet)
            {
                _logger.Debug($"Skipping split-track multi-FILE CUE sheet (indexing standalone audio files directly): {sheet.Path}");
                continue;
            }

            FileInfo info;
            try
            {
                info = new FileInfo(sheet.Path);
                if (!info.Exists)
                {
                    continue;
                }
            }
            catch (Exception ex)
            {
                _logger.Warn($"Cannot stat CUE file {sheet.Path}: {ex.Message}");
                continue;
            }

            if (TryBuildUnprobedCueItems(sheet, info, diskFileLookup, existing, out var unprobedItems))
            {
                foreach (var item in unprobedItems)
                {
                    coveredAudio.Add(item.UnprobedAudioPath ?? item.UnprobedCueTrack!.FilePath);
                    items.Add(item);
                }

                continue;
            }

            var tracks = _cueSheets.LoadTracks(cueFile.Path);
            if (tracks.Count == 0)
            {
                _logger.Debug($"CUE 文件没有可用的音频条目：{cueFile.Path}");
                continue;
            }

            foreach (var track in tracks)
            {
                coveredAudio.Add(track.AudioPath);
                items.Add(new ScanItem(track.StoragePath, track, info));
            }
        }

        foreach (var audio in audioFiles)
        {
            if (coveredAudio.Contains(audio.Path))
            {
                continue;
            }

            items.Add(new ScanItem(
                audio.Path,
                null,
                null,
                FileLength: audio.Length,
                FileModifiedAtUtc: audio.ModifiedAtUtc,
                HasFileMetadata: audio.HasMetadata));
        }

        items.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.StoragePath, b.StoragePath));
        return items;
    }

    private bool TryBuildUnprobedCueItems(
        CueSheet sheet,
        FileInfo cueInfo,
        IReadOnlyDictionary<string, EnumeratedMediaFile> diskFileLookup,
        IReadOnlyDictionary<string, TrackState> existing,
        out List<ScanItem> items)
    {
        items = [];
        if (sheet.Tracks.Count == 0 || existing.Count == 0)
        {
            return false;
        }

        var audioInfos = new Dictionary<string, (string ActualPath, long Length, DateTime ModifiedAtUtc)>(StringComparer.OrdinalIgnoreCase);
        var candidateItems = new List<ScanItem>(sheet.Tracks.Count);

        foreach (var track in sheet.Tracks)
        {
            if (!audioInfos.TryGetValue(track.FilePath, out var audioMeta))
            {
                try
                {
                    var (exists, actualPath, _) = _cueSheets.ResolveAudioPath(track.FilePath);
                    if (!exists)
                    {
                        return false;
                    }

                    if (diskFileLookup.TryGetValue(actualPath, out var diskMeta) &&
                        diskMeta.HasMetadata &&
                        diskMeta.Length > 0)
                    {
                        audioMeta = (actualPath, diskMeta.Length, diskMeta.ModifiedAtUtc);
                    }
                    else
                    {
                        var audioInfo = new FileInfo(actualPath);
                        if (!audioInfo.Exists || audioInfo.Length <= 0)
                        {
                            return false;
                        }

                        audioMeta = (actualPath, audioInfo.Length, audioInfo.LastWriteTimeUtc);
                    }

                    audioInfos[track.FilePath] = audioMeta;
                }
                catch
                {
                    return false;
                }
            }

            var storagePath = MediaPath.ComposeCuePath(sheet.Path, track.Number);
            if (!existing.TryGetValue(storagePath, out var state) ||
                state.IsMissing ||
                state.DurationMs <= 0)
            {
                return false;
            }

            var expectedModifiedAtUtc = audioMeta.ModifiedAtUtc > cueInfo.LastWriteTimeUtc
                ? audioMeta.ModifiedAtUtc
                : cueInfo.LastWriteTimeUtc;
            if (state.FileSize != audioMeta.Length || state.ModifiedAtUtc != expectedModifiedAtUtc)
            {
                return false;
            }

            if (track.End is { } trackEnd)
            {
                var duration = trackEnd - track.Start;
                if (duration <= TimeSpan.Zero)
                {
                    return false;
                }

                var expectedDurationMs = (int)Math.Clamp(duration.TotalMilliseconds, 1, int.MaxValue);
                if (state.DurationMs != expectedDurationMs)
                {
                    return false;
                }
            }

            candidateItems.Add(new ScanItem(storagePath, null, cueInfo, sheet, track, audioMeta.ActualPath));
        }

        items = candidateItems;
        return true;
    }

    private List<EnumeratedMediaFile>? EnumerateMediaFiles(string folderPath)
    {
        try
        {
            if (_enumerateFiles is not null)
            {
                return _enumerateFiles(folderPath)
                    .Where(PathUtil.IsSupportedAudio)
                    .Select(path => new EnumeratedMediaFile(path, 0, default, HasMetadata: false))
                    .ToList();
            }

            var options = new EnumerationOptions
            {
                RecurseSubdirectories = false,
                IgnoreInaccessible = true,
                ReturnSpecialDirectories = false,
                AttributesToSkip = FileAttributes.System
            };

            var results = new List<EnumeratedMediaFile>(1024);
            var pending = new Stack<string>();
            pending.Push(folderPath);
            var isRoot = true;

            while (pending.Count > 0)
            {
                var current = pending.Pop();
                var checkingRoot = isRoot;
                isRoot = false;

                try
                {
                    // 单遍 WIN32_FIND_DATA 枚举同时收集子目录与音频文件元数据（大小 + UTC 修改时间），
                    // 避免对每个目录跑两遍句柄，并省去对未变化曲目的逐文件 FileInfo stat。
                    // 仅对子目录跳过 ReparsePoint（避免符号链接/联接点递归死循环），保留带 ReparsePoint
                    // 的普通文件（如 OneDrive Files On-Demand 占位文件）。
                    var enumerable = new FileSystemEnumerable<EnumeratedEntry>(
                        current,
                        static (ref FileSystemEntry entry) => entry.IsDirectory
                            ? new EnumeratedEntry(entry.ToFullPath(), true, 0, default)
                            : new EnumeratedEntry(
                                entry.ToFullPath(),
                                false,
                                entry.Length,
                                entry.LastWriteTimeUtc.UtcDateTime),
                        options)
                    {
                        ShouldIncludePredicate = static (ref FileSystemEntry entry) =>
                            entry.IsDirectory
                                ? (entry.Attributes & FileAttributes.ReparsePoint) == 0
                                : PathUtil.IsSupportedAudioFileName(entry.FileName)
                    };

                    foreach (var entry in enumerable)
                    {
                        if (entry.IsDirectory)
                        {
                            pending.Push(entry.FullPath);
                        }
                        else
                        {
                            results.Add(new EnumeratedMediaFile(
                                entry.FullPath,
                                entry.Length,
                                entry.ModifiedAtUtc,
                                HasMetadata: true));
                        }
                    }
                }
                catch (Exception ex) when (!checkingRoot && ex is IOException or UnauthorizedAccessException)
                {
                    _logger.Debug($"Skipping inaccessible subdirectory {current}: {ex.Message}");
                }
            }

            return results;
        }
        catch (Exception ex)
        {
            _logger.Warn($"Failed to enumerate library folder {folderPath}: {ex.Message}");
            return null;
        }
    }

    private static Dictionary<string, EnumeratedMediaFile> BuildDiskFileLookup(List<EnumeratedMediaFile> files)
    {
        var lookup = new Dictionary<string, EnumeratedMediaFile>(files.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var file in files)
        {
            lookup.TryAdd(file.Path, file);
        }

        return lookup;
    }

    private static Dictionary<string, TrackState> BuildExistingStateMap(
        IReadOnlyList<TrackState> existingStates,
        IReadOnlyDictionary<string, EnumeratedMediaFile> diskFileLookup,
        out List<string> duplicateStalePaths)
    {
        var map = new Dictionary<string, TrackState>(existingStates.Count, StringComparer.OrdinalIgnoreCase);
        duplicateStalePaths = [];
        foreach (var state in existingStates)
        {
            if (!map.TryGetValue(state.Path, out var current))
            {
                map[state.Path] = state;
                continue;
            }

            // SQLite 的 COLLATE NOCASE 只折叠 ASCII 大小写，非 ASCII 字符大小写改名（如 café/CAFÉ）
            // 会在库里留下两条 OrdinalIgnoreCase 相等的行；保留匹配磁盘路径或活跃/更新的那条，
            // 把多余旧路径收集起来标记缺失，避免扫描因字典键冲突崩溃。
            var expectedDiskPath = ResolveExpectedDiskPath(state.Path, diskFileLookup);
            if (ShouldPreferTrackState(state, current, expectedDiskPath))
            {
                if (!current.IsMissing)
                {
                    duplicateStalePaths.Add(current.Path);
                }

                map[state.Path] = state;
            }
            else if (!state.IsMissing)
            {
                duplicateStalePaths.Add(state.Path);
            }
        }

        return map;
    }

    private static string? ResolveExpectedDiskPath(
        string storagePath,
        IReadOnlyDictionary<string, EnumeratedMediaFile> diskFileLookup)
    {
        if (MediaPath.TryParseCuePath(storagePath, out var cuePath, out var trackNumber))
        {
            return diskFileLookup.TryGetValue(cuePath, out var diskCueFile)
                ? MediaPath.ComposeCuePath(diskCueFile.Path, trackNumber)
                : null;
        }

        return diskFileLookup.TryGetValue(storagePath, out var diskFile) ? diskFile.Path : null;
    }

    private static bool ShouldPreferTrackState(TrackState candidate, TrackState current, string? expectedDiskPath)
    {
        if (expectedDiskPath is not null)
        {
            var candidateMatchesDisk = SqliteNoCaseEquals(candidate.Path, expectedDiskPath);
            var currentMatchesDisk = SqliteNoCaseEquals(current.Path, expectedDiskPath);
            if (candidateMatchesDisk != currentMatchesDisk)
            {
                return candidateMatchesDisk;
            }
        }

        if (candidate.IsMissing != current.IsMissing)
        {
            return !candidate.IsMissing;
        }

        if ((candidate.DurationMs > 0) != (current.DurationMs > 0))
        {
            return candidate.DurationMs > 0;
        }

        return candidate.ModifiedAtUtc > current.ModifiedAtUtc;
    }

    private static void CollectStaleCaseDuplicatePaths(
        IReadOnlyDictionary<string, TrackState> existing,
        IReadOnlySet<string> expected,
        IReadOnlyList<Track> indexed,
        IReadOnlyList<string> duplicateStalePaths,
        List<string> removed)
    {
        // 非 ASCII 字符大小写改名并重新索引后，旧大小写路径与新路径在 SQLite COLLATE NOCASE 下视为不同行，
        // 需要把旧行标记缺失以免出现两条重复记录。
        foreach (var track in indexed)
        {
            if (existing.TryGetValue(track.Path, out var previous) &&
                !previous.IsMissing &&
                !SqliteNoCaseEquals(previous.Path, track.Path))
            {
                removed.Add(previous.Path);
            }
        }

        if (duplicateStalePaths.Count == 0)
        {
            return;
        }

        foreach (var stalePath in duplicateStalePaths)
        {
            var matchesIndexed = indexed.Any(t => SqliteNoCaseEquals(t.Path, stalePath));
            if (matchesIndexed)
            {
                continue;
            }

            if (expected.Contains(stalePath) &&
                existing.TryGetValue(stalePath, out var kept) &&
                !kept.IsMissing &&
                SqliteNoCaseEquals(kept.Path, stalePath))
            {
                continue;
            }

            removed.Add(stalePath);
        }
    }

    /// <summary>Matches SQLite's built-in ASCII-only <c>COLLATE NOCASE</c> equality.</summary>
    private static bool SqliteNoCaseEquals(string a, string b)
    {
        if (a.Length != b.Length)
        {
            return false;
        }

        for (var i = 0; i < a.Length; i++)
        {
            var ca = a[i];
            var cb = b[i];
            if (ca == cb)
            {
                continue;
            }

            if (ca is >= 'A' and <= 'Z')
            {
                ca = (char)(ca + 32);
            }

            if (cb is >= 'A' and <= 'Z')
            {
                cb = (char)(cb + 32);
            }

            if (ca != cb)
            {
                return false;
            }
        }

        return true;
    }

    private static bool CueMetadataMatches(ScanItem candidate, Track existing)
    {
        if (candidate.CueTrack is { } resolved)
        {
            return CueMetadataMatches(resolved, existing);
        }

        if (candidate.UnprobedCueSheet is { } sheet && candidate.UnprobedCueTrack is { } track)
        {
            var expectedTitle = string.IsNullOrWhiteSpace(track.Title)
                ? $"{System.IO.Path.GetFileNameWithoutExtension(sheet.Path)} ({track.Number:00})"
                : track.Title;
            var expectedPerformer = track.Performer ?? sheet.Performer ?? string.Empty;
            var expectedAlbum = sheet.Title ?? System.IO.Path.GetFileNameWithoutExtension(sheet.Path);
            var expectedAlbumArtist = sheet.Performer ?? track.Performer ?? string.Empty;

            var expectedCodec = PathUtil.ExtensionDisplay(candidate.UnprobedAudioPath ?? track.FilePath);
            return existing.TrackNumber == track.Number &&
                   existing.DiscNumber == (sheet.DiscNumber ?? 0) &&
                   existing.Year == sheet.Year &&
                   string.Equals(existing.Codec, expectedCodec, StringComparison.OrdinalIgnoreCase) &&
                   string.Equals(existing.Title, expectedTitle, StringComparison.Ordinal) &&
                   string.Equals(existing.Artist, expectedPerformer, StringComparison.Ordinal) &&
                   string.Equals(existing.Album, expectedAlbum, StringComparison.Ordinal) &&
                   string.Equals(existing.AlbumArtist, expectedAlbumArtist, StringComparison.Ordinal) &&
                   string.Equals(existing.Composer, track.Songwriter ?? string.Empty, StringComparison.Ordinal) &&
                   string.Equals(existing.Genre, sheet.Genre ?? string.Empty, StringComparison.Ordinal) &&
                   string.Equals(existing.Comment, sheet.Comment ?? string.Empty, StringComparison.Ordinal);
        }

        return false;
    }

    private static bool CueMetadataMatches(ResolvedCueTrack resolved, Track existing)
    {
        var expectedTitle = string.IsNullOrWhiteSpace(resolved.Title)
            ? $"{System.IO.Path.GetFileNameWithoutExtension(resolved.Sheet.Path)} ({resolved.Track.Number:00})"
            : resolved.Title;
        var expectedCodec = PathUtil.ExtensionDisplay(resolved.AudioPath);
        return existing.DurationMs == resolved.DurationMs &&
               existing.TrackNumber == resolved.Track.Number &&
               existing.DiscNumber == (resolved.Sheet.DiscNumber ?? 0) &&
               existing.Year == resolved.Year &&
               string.Equals(existing.Codec, expectedCodec, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(existing.Title, expectedTitle, StringComparison.Ordinal) &&
               string.Equals(existing.Artist, resolved.Performer ?? string.Empty, StringComparison.Ordinal) &&
               string.Equals(existing.Album, resolved.Album ?? string.Empty, StringComparison.Ordinal) &&
               string.Equals(existing.AlbumArtist, resolved.AlbumArtist ?? string.Empty, StringComparison.Ordinal) &&
               string.Equals(existing.Composer, resolved.Track.Songwriter ?? string.Empty, StringComparison.Ordinal) &&
               string.Equals(existing.Genre, resolved.Genre ?? string.Empty, StringComparison.Ordinal) &&
               string.Equals(existing.Comment, resolved.Sheet.Comment ?? string.Empty, StringComparison.Ordinal);
    }

    private readonly record struct EnumeratedEntry(string FullPath, bool IsDirectory, long Length, DateTime ModifiedAtUtc);

    private readonly record struct EnumeratedMediaFile(string Path, long Length, DateTime ModifiedAtUtc, bool HasMetadata);

    private sealed record ScanItem(
        string StoragePath,
        ResolvedCueTrack? CueTrack,
        FileInfo? CueInfo,
        CueSheet? UnprobedCueSheet = null,
        CueTrack? UnprobedCueTrack = null,
        string? UnprobedAudioPath = null,
        long FileLength = 0,
        DateTime FileModifiedAtUtc = default,
        bool HasFileMetadata = false);
}
