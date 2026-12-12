using System.Collections.Concurrent;
using System.Diagnostics;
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

        var existing = (await _repository.GetTrackStatesAsync(folder.Id, cancellationToken))
            .ToDictionary(s => s.Path, StringComparer.OrdinalIgnoreCase);

        var files = EnumerateMediaFiles(folder.Path);
        if (files is null)
        {
            stopwatch.Stop();
            return new ScanResult(folder.Path, 0, 0, 0, 0, 0, stopwatch.Elapsed);
        }

        var items = ExpandScanItems(files);
        progress?.Report(new ScanProgress(folder.Path, 0, items.Count, null, "比对文件"));

        var expected = new HashSet<string>(items.Select(item => item.StoragePath), StringComparer.OrdinalIgnoreCase);

        var changed = new List<ScanItem>(Math.Max(16, items.Count / 10));
        var unchangedCueCandidates = new List<ScanItem>();
        var skipped = 0;
        foreach (var item in items)
        {
            cancellationToken.ThrowIfCancellationRequested();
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
                    CueMetadataMatches(candidate.CueTrack!, cachedRow))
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
            .Select(kv => kv.Key)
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

        if (!indexed.IsEmpty)
        {
            await _repository.UpsertTracksAsync(indexed.ToList(), cancellationToken);
        }

        if (removed.Count > 0)
        {
            await _repository.MarkTracksMissingAsync(removed, cancellationToken);
        }

        await _repository.UpdateFolderScanTimeAsync(folder.Id, DateTime.UtcNow, cancellationToken);
        stopwatch.Stop();
        var result = new ScanResult(folder.Path, indexed.Count, changed.Count, removed.Count, skipped, failed, stopwatch.Elapsed);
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

    public async Task<IReadOnlyList<Track>> IndexFilesAsync(IEnumerable<string> paths, bool inLibrary,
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
        foreach (var normalized in normalizedPaths)
        {
            if (!PathUtil.IsCueSheet(normalized))
            {
                continue;
            }

            var cueTracks = _cueSheets.LoadTracks(normalized);
            foreach (var cueTrack in cueTracks)
            {
                coveredAudio.Add(cueTrack.AudioPath);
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
                if (_cueSheets.TryResolve(storagePath, out var resolved) && resolved is not null)
                {
                    var cueInfo = new FileInfo(resolved.Sheet.Path);
                    track = cueInfo.Exists
                        ? BuildCueTrack(resolved, cueInfo, inLibrary, null, existing)
                        : null;
                }
                else if (!MediaPath.IsCuePath(storagePath) && File.Exists(storagePath))
                {
                    track = BuildTrack(new ScanItem(storagePath, null, null), inLibrary, null, existing);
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

    private Track? BuildTrack(ScanItem item, bool inLibrary, long? folderId, Track? existingTrack)
    {
        if (item.CueTrack is not null && item.CueInfo is not null)
        {
            return BuildCueTrack(item.CueTrack, item.CueInfo, inLibrary, folderId, existingTrack);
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
            FolderId = folderId ?? (inLibrary ? existingTrack?.FolderId : null),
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
            FolderId = folderId ?? (inLibrary ? existingTrack?.FolderId : null),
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
            DiscNumber = 0,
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
    /// </summary>
    private List<ScanItem> ExpandScanItems(List<string> files)
    {
        var cueFiles = files.Where(PathUtil.IsCueSheet).ToList();
        var audioFiles = files.Where(f => !PathUtil.IsCueSheet(f)).ToList();

        var items = new List<ScanItem>(audioFiles.Count + cueFiles.Count);
        var coveredAudio = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var cueFile in cueFiles)
        {
            var sheet = _cueSheets.TryLoad(cueFile, out var error);
            if (sheet is null)
            {
                _logger.Warn($"CUE 文件无法解析，将按普通音频索引目录中的文件：{cueFile}（{error}）");
                continue;
            }

            var tracks = _cueSheets.LoadTracks(cueFile);
            if (tracks.Count == 0)
            {
                _logger.Warn($"CUE 文件没有可用的音频条目：{cueFile}");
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

            foreach (var track in tracks)
            {
                coveredAudio.Add(track.AudioPath);
                items.Add(new ScanItem(track.StoragePath, track, info));
            }
        }

        foreach (var audio in audioFiles)
        {
            if (coveredAudio.Contains(audio))
            {
                continue;
            }

            items.Add(new ScanItem(audio, null, null));
        }

        return items
            .OrderBy(item => item.StoragePath, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private List<string>? EnumerateMediaFiles(string folderPath)
    {
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            ReturnSpecialDirectories = false,
            AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System
        };

        try
        {
            var entries = _enumerateFiles is not null
                ? _enumerateFiles(folderPath)
                : Directory.EnumerateFiles(folderPath, "*", options);
            return entries
                .Where(PathUtil.IsSupportedAudio)
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (Exception ex)
        {
            _logger.Warn($"Failed to enumerate library folder {folderPath}: {ex.Message}");
            return null;
        }
    }

    private static bool CueMetadataMatches(ResolvedCueTrack resolved, Track existing)
    {
        var expectedTitle = string.IsNullOrWhiteSpace(resolved.Title)
            ? $"{System.IO.Path.GetFileNameWithoutExtension(resolved.Sheet.Path)} ({resolved.Track.Number:00})"
            : resolved.Title;
        return existing.DurationMs == resolved.DurationMs &&
               existing.TrackNumber == resolved.Track.Number &&
               existing.Year == resolved.Year &&
               string.Equals(existing.Title, expectedTitle, StringComparison.Ordinal) &&
               string.Equals(existing.Artist, resolved.Performer ?? string.Empty, StringComparison.Ordinal) &&
               string.Equals(existing.Album, resolved.Album ?? string.Empty, StringComparison.Ordinal) &&
               string.Equals(existing.AlbumArtist, resolved.AlbumArtist ?? string.Empty, StringComparison.Ordinal) &&
               string.Equals(existing.Composer, resolved.Track.Songwriter ?? string.Empty, StringComparison.Ordinal) &&
               string.Equals(existing.Genre, resolved.Genre ?? string.Empty, StringComparison.Ordinal) &&
               string.Equals(existing.Comment, resolved.Sheet.Comment ?? string.Empty, StringComparison.Ordinal);
    }

    private sealed record ScanItem(string StoragePath, ResolvedCueTrack? CueTrack, FileInfo? CueInfo);
}
