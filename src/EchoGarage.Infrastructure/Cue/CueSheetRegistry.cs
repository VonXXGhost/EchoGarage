using System.Collections.Concurrent;
using System.Text;
using EchoGarage.Core.Abstractions;
using EchoGarage.Core.Models;
using EchoGarage.Core.Services;
using EchoGarage.Infrastructure.Audio;

namespace EchoGarage.Infrastructure.Cue;

/// <summary>
/// Loads and caches parsed CUE sheets plus the audio duration needed to close the last
/// track. Both caches are invalidated by file stamp (mtime + size), so editing a sheet or
/// re-encoding the referenced audio is picked up on the next lookup.
/// </summary>
public sealed class CueSheetRegistry
{
    private static readonly Encoding StrictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>
    /// 同目录同名主干扩展名回退顺序（无损优先，覆盖全部受支持音频格式；ADR-036 2026-12-18 修订）。
    /// 用于处理常见抓轨 CUE 仍声明 <c>FILE "album.wav" WAVE</c> 而实际文件已转存为 <c>.flac</c> / <c>.ape</c> 等场景。
    /// </summary>
    private static readonly string[] FallbackAudioExtensions =
    [
        ".flac", ".ape", ".wav", ".m4a", ".aiff", ".aif",
        ".opus", ".ogg", ".mp3", ".aac", ".wma", ".mp4"
    ];

    private readonly IAppLogger _logger;
    private readonly ConcurrentDictionary<string, SheetCacheEntry> _sheets =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, ProbeCacheEntry> _probes =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, MissingWarnStamp> _missingAudioWarned =
        new(StringComparer.OrdinalIgnoreCase);

    static CueSheetRegistry()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    public CueSheetRegistry(IAppLogger logger)
    {
        _logger = logger;
    }

    /// <summary>Returns the parsed sheet, or null with a warning when the file is missing / malformed.</summary>
    public CueSheet? TryLoad(string cueSheetPath, out string? error)
    {
        error = null;
        string normalized;
        try
        {
            normalized = PathUtil.NormalizeFilePath(cueSheetPath);
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return null;
        }

        FileInfo info;
        try
        {
            info = new FileInfo(normalized);
            if (!info.Exists)
            {
                error = "CUE 文件不存在。";
                return null;
            }
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return null;
        }

        var stamp = new FileStamp(info.LastWriteTimeUtc, info.Length);
        if (_sheets.TryGetValue(normalized, out var cached) && cached.Stamp == stamp)
        {
            error = cached.Error;
            return cached.Sheet;
        }

        CueSheet? sheet = null;
        var cacheable = true;
        try
        {
            var text = ReadText(normalized);
            sheet = CueSheetParser.Parse(text, normalized);
        }
        catch (Exception ex) when (ex is FormatException or DecoderFallbackException or ArgumentException or NotSupportedException)
        {
            error = ex.Message;
            _logger.Warn($"无法解析 CUE 文件 {normalized}: {ex.Message}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Transient I/O lock (e.g. file still being copied or written): do not pin the
            // failure under the current stamp so the next lookup retries cleanly.
            cacheable = false;
            error = ex.Message;
            _logger.Warn($"无法读取 CUE 文件 {normalized}: {ex.Message}");
        }

        if (cacheable)
        {
            _sheets[normalized] = new SheetCacheEntry(stamp, sheet, error);
        }

        return sheet;
    }

    /// <summary>All tracks of a sheet with resolved audio path and closed-ended duration.</summary>
    public IReadOnlyList<ResolvedCueTrack> LoadTracks(string cueSheetPath)
    {
        var sheet = TryLoad(cueSheetPath, out _);
        if (sheet is null)
        {
            return Array.Empty<ResolvedCueTrack>();
        }

        var result = new List<ResolvedCueTrack>(sheet.Tracks.Count);
        var audioStates = new Dictionary<string, (bool Exists, string ActualPath, TimeSpan Duration)>(StringComparer.OrdinalIgnoreCase);
        var warnedMissingFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var track in sheet.Tracks)
        {
            if (!audioStates.TryGetValue(track.FilePath, out var audioState))
            {
                var (exists, actualPath, usedFallback) = ResolveAudioPath(track.FilePath);
                if (usedFallback)
                {
                    _logger.Debug($"CUE audio fallback matched: {track.FilePath} -> {actualPath} (cue {sheet.Path})");
                }

                var duration = exists ? GetAudioDuration(actualPath) : TimeSpan.Zero;
                audioState = (exists, actualPath, duration);
                audioStates[track.FilePath] = audioState;
            }

            if (!audioState.Exists)
            {
                if (warnedMissingFiles.Add(track.FilePath))
                {
                    LogMissingAudioOnce(sheet.Path, track.FilePath, track.Number);
                }

                continue;
            }

            if (TryBuildResolvedTrack(sheet, track, audioState.ActualPath, audioState.Duration, out var resolved))
            {
                result.Add(resolved);
            }
        }

        return result;
    }

    /// <summary>Resolves a storage path to its cue segment. Returns false for normal files.</summary>
    public bool TryResolve(string storagePath, out ResolvedCueTrack? resolved)
    {
        resolved = null;
        if (!MediaPath.TryParseCuePath(storagePath, out var cuePath, out var trackNumber))
        {
            return false;
        }

        var sheet = TryLoad(cuePath, out _);
        if (sheet is null)
        {
            return false;
        }

        CueTrack? target = null;
        foreach (var track in sheet.Tracks)
        {
            if (track.Number == trackNumber)
            {
                target = track;
                break;
            }
        }

        if (target is null)
        {
            return false;
        }

        var (exists, actualPath, usedFallback) = ResolveAudioPath(target.FilePath);
        if (!exists)
        {
            LogMissingAudioOnce(sheet.Path, target.FilePath, target.Number);
            return false;
        }

        if (usedFallback)
        {
            _logger.Debug($"CUE audio fallback matched: {target.FilePath} -> {actualPath} (cue {sheet.Path}, track {target.Number:00})");
        }

        var fileDuration = GetAudioDuration(actualPath);
        if (!TryBuildResolvedTrack(sheet, target, actualPath, fileDuration, out var built))
        {
            return false;
        }

        resolved = built;
        return true;
    }

    /// <summary>
    /// 解析 CUE 声明的音频物理路径：优先精确匹配声明路径；缺失时按无损优先顺序回退到
    /// 同目录同名主干的受支持音频文件（ADR-036）。
    /// </summary>
    internal (bool Exists, string ActualPath, bool UsedFallback) ResolveAudioPath(string declaredFilePath)
    {
        if (string.IsNullOrWhiteSpace(declaredFilePath))
        {
            return (false, declaredFilePath, false);
        }

        if (File.Exists(declaredFilePath))
        {
            return (true, declaredFilePath, false);
        }

        try
        {
            var directory = Path.GetDirectoryName(declaredFilePath);
            var stem = Path.GetFileNameWithoutExtension(declaredFilePath);
            if (string.IsNullOrWhiteSpace(directory) ||
                string.IsNullOrWhiteSpace(stem) ||
                !Directory.Exists(directory))
            {
                return (false, declaredFilePath, false);
            }

            var declaredExtension = Path.GetExtension(declaredFilePath);
            foreach (var extension in FallbackAudioExtensions)
            {
                if (string.Equals(extension, declaredExtension, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var candidate = Path.Combine(directory, stem + extension);
                if (File.Exists(candidate))
                {
                    return (true, PathUtil.NormalizeFilePath(candidate), true);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            _logger.Debug($"CUE fallback audio lookup skipped for {declaredFilePath}: {ex.Message}");
        }

        return (false, declaredFilePath, false);
    }

    private static bool TryBuildResolvedTrack(
        CueSheet sheet,
        CueTrack track,
        string actualAudioPath,
        TimeSpan fileDuration,
        out ResolvedCueTrack resolved)
    {
        var end = track.End ?? fileDuration;
        if (fileDuration > TimeSpan.Zero && end > fileDuration)
        {
            end = fileDuration;
        }

        var duration = end - track.Start;
        if (duration <= TimeSpan.Zero)
        {
            resolved = null!;
            return false;
        }

        resolved = new ResolvedCueTrack(sheet, track, actualAudioPath, end, duration);
        return true;
    }

    public bool Exists(string storagePath)
    {
        if (!MediaPath.TryParseCuePath(storagePath, out var cuePath, out var trackNumber))
        {
            return File.Exists(storagePath);
        }

        var sheet = TryLoad(cuePath, out _);
        if (sheet is null)
        {
            return false;
        }

        foreach (var track in sheet.Tracks)
        {
            if (track.Number == trackNumber)
            {
                // 只校验 CUE 条目存在及底层音频物理文件存在，不触发 TagLib/FFmpeg 时长探测，
                // 避免文件被短暂占用（播放/写标签）导致播放列表清理误删有效分轨。
                return ResolveAudioPath(track.FilePath).Exists;
            }
        }

        return false;
    }

    /// <summary>
    /// Returns the sibling CUE sheets that reference <paramref name="audioPath"/> as their FILE.
    /// The watcher uses this to avoid indexing a CUE-referenced audio file as a standalone track
    /// (which would duplicate the album's rows) and to refresh the sheet instead.
    /// </summary>
    public IReadOnlyList<string> FindCueSheetsForAudio(string audioPath)
    {
        if (string.IsNullOrWhiteSpace(audioPath))
        {
            return [];
        }

        string normalized;
        string? directory;
        try
        {
            normalized = PathUtil.NormalizeFilePath(audioPath);
            directory = Path.GetDirectoryName(normalized);
        }
        catch (Exception ex)
        {
            _logger.Debug($"CUE audio lookup skipped for {audioPath}: {ex.Message}");
            return [];
        }

        var candidateCues = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // Check already-loaded sheets first so relative references across subdirectories
        // (e.g. FILE "audio\disc.wav" or FILE "..\disc.wav") are still recognised.
        foreach (var entry in _sheets)
        {
            var sheet = entry.Value.Sheet;
            if (sheet is not null && !sheet.IsSplitTrackSheet && SheetReferencesAudio(sheet, normalized))
            {
                candidateCues.Add(entry.Key);
            }
        }

        // Also scan the audio's own directory and its parent directory on disk so uncached
        // sheets (including sibling and one-level-up layouts) are found even before a scan.
        var searchDirs = new List<string>(2);
        if (Directory.Exists(directory))
        {
            searchDirs.Add(directory);
        }

        var parentDir = Path.GetDirectoryName(directory);
        if (!string.IsNullOrWhiteSpace(parentDir) && Directory.Exists(parentDir))
        {
            searchDirs.Add(parentDir);
        }

        foreach (var dir in searchDirs)
        {
            try
            {
                foreach (var cuePath in Directory.EnumerateFiles(dir, "*.cue", SearchOption.TopDirectoryOnly))
                {
                    candidateCues.Add(PathUtil.NormalizeFilePath(cuePath));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.Debug($"CUE audio lookup failed for {audioPath} in {dir}: {ex.Message}");
            }
        }

        var matches = new List<string>();
        foreach (var cuePath in candidateCues)
        {
            // Parse the sheet itself rather than its resolved tracks: a deleted or moved
            // audio file must still be recognised as CUE-referenced so the rows can be
            // marked missing instead of being re-indexed as a standalone track.
            var sheet = TryLoad(cuePath, out _);
            if (sheet is not null && !sheet.IsSplitTrackSheet && SheetReferencesAudio(sheet, normalized))
            {
                matches.Add(sheet.Path);
            }
        }

        return matches;
    }

    private bool SheetReferencesAudio(CueSheet sheet, string normalizedAudioPath)
    {
        var isPlayableAudio = PathUtil.IsSupportedAudio(normalizedAudioPath) &&
                              !PathUtil.IsCueSheet(normalizedAudioPath) &&
                              !MediaPath.IsCuePath(normalizedAudioPath);
        var audioDir = Path.GetDirectoryName(normalizedAudioPath);
        var audioStem = Path.GetFileNameWithoutExtension(normalizedAudioPath);
        var checkedDeclared = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var track in sheet.Tracks)
        {
            if (string.Equals(track.FilePath, normalizedAudioPath, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (!isPlayableAudio || !checkedDeclared.Add(track.FilePath))
            {
                continue;
            }

            var (exists, actualPath, usedFallback) = ResolveAudioPath(track.FilePath);
            if (usedFallback && exists &&
                string.Equals(actualPath, normalizedAudioPath, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            // 兼容回退音频刚被删除/移走的场景：声明文件不存在且同目录同主干时仍视为被该 CUE 引用，
            // 让文件监听触发 CUE 重扫并把分轨正确标为 missing，避免误按独立音轨处理。
            if (!exists &&
                !string.IsNullOrEmpty(audioDir) &&
                !string.IsNullOrEmpty(audioStem) &&
                string.Equals(Path.GetDirectoryName(track.FilePath), audioDir, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(Path.GetFileNameWithoutExtension(track.FilePath), audioStem, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>True when a sibling CUE file references this audio file.</summary>
    public bool IsAudioReferencedByCue(string audioPath) => FindCueSheetsForAudio(audioPath).Count > 0;

    public void Invalidate(string cueSheetPath)
    {
        try
        {
            var normalized = PathUtil.NormalizeFilePath(cueSheetPath);
            _sheets.TryRemove(normalized, out _);
        }
        catch
        {
            // Ignore invalid path: nothing cached under it.
        }
    }

    public void Clear()
    {
        _sheets.Clear();
        _probes.Clear();
        _missingAudioWarned.Clear();
    }

    /// <summary>
    /// Cheap per-file properties (duration / bitrate / sample rate / channels) used when a
    /// CUE row is built. TagLib only reads headers, and the result is cached by file stamp.
    /// </summary>
    public AudioProbe? GetProbe(string audioPath)
    {
        try
        {
            var normalized = PathUtil.NormalizeFilePath(audioPath);
            var info = new FileInfo(normalized);
            if (!info.Exists)
            {
                return null;
            }

            var stamp = new FileStamp(info.LastWriteTimeUtc, info.Length);
            if (_probes.TryGetValue(normalized, out var cached) && cached.Stamp == stamp)
            {
                return cached.Probe;
            }

            AudioProbe? probe = null;
            var cacheable = true;
            for (var attempt = 0; attempt < 2; attempt++)
            {
                cacheable = true;
                try
                {
                    using var file = TagLib.File.Create(normalized, TagLib.ReadStyle.Average | TagLib.ReadStyle.PictureLazy);
                    var duration = file.Properties.Duration;
                    var bitrate = file.Properties.AudioBitrate;
                    var sampleRate = file.Properties.AudioSampleRate;
                    var channels = file.Properties.AudioChannels;
                    if (duration > TimeSpan.Zero && sampleRate > 0 && channels > 0)
                    {
                        if (bitrate <= 0 && info.Length > 0)
                        {
                            bitrate = Math.Max(1, (int)Math.Round(info.Length * 8.0 / duration.TotalMilliseconds));
                        }

                        probe = new AudioProbe(duration, bitrate, sampleRate, channels);
                    }

                    break;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    cacheable = false;
                    if (attempt == 0)
                    {
                        Thread.Sleep(25);
                        continue;
                    }

                    _logger.Debug($"CUE audio probe I/O failed for {normalized}: {ex.Message}");
                }
                catch (Exception ex)
                {
                    _logger.Debug($"CUE audio probe via TagLib failed for {normalized}: {ex.Message}");
                    break;
                }
            }

            if (probe is null && FfmpegAudioReader.TryProbe(normalized, out var ffProbe))
            {
                var bitrate = ffProbe.Duration > TimeSpan.Zero && info.Length > 0
                    ? Math.Max(1, (int)Math.Round(info.Length * 8.0 / ffProbe.Duration.TotalMilliseconds))
                    : 0;
                probe = new AudioProbe(ffProbe.Duration, bitrate, ffProbe.SampleRate, ffProbe.Channels);
                cacheable = true;
            }

            if (cacheable)
            {
                _probes[normalized] = new ProbeCacheEntry(stamp, probe);
            }

            return probe;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            _logger.Debug($"CUE audio probe failed for {audioPath}: {ex.Message}");
            return null;
        }
    }

    private TimeSpan GetAudioDuration(string audioPath) =>
        GetProbe(audioPath)?.Duration ?? TimeSpan.Zero;

    private static string ReadText(string path)
    {
        var bytes = File.ReadAllBytes(path);
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        }

        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
        {
            return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        }

        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
        {
            return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
        }

        if (TryDecodeUtf16WithoutBom(bytes) is { } utf16Text)
        {
            return utf16Text;
        }

        try
        {
            return StrictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            return DecodeLegacyBytes(bytes);
        }
    }

    /// <summary>
    /// Detects BOM-less UTF-16 LE/BE CUE sheets by inspecting null-byte asymmetry across even/odd
    /// byte positions. Must run before <see cref="StrictUtf8"/> because NUL (0x00) is valid UTF-8.
    /// </summary>
    private static string? TryDecodeUtf16WithoutBom(byte[] bytes)
    {
        if (bytes.Length < 4 || (bytes.Length & 1) != 0)
        {
            return null;
        }

        var sampleLen = Math.Min(bytes.Length, 4096) & ~1;
        var pairs = sampleLen / 2;
        var evenNulls = 0;
        var oddNulls = 0;
        for (var i = 0; i < sampleLen; i += 2)
        {
            if (bytes[i] == 0)
            {
                evenNulls++;
            }

            if (bytes[i + 1] == 0)
            {
                oddNulls++;
            }
        }

        var minAsciiNulls = Math.Max(2, pairs / 5);
        if (oddNulls >= minAsciiNulls && evenNulls * 10 < pairs)
        {
            return Encoding.Unicode.GetString(bytes);
        }

        if (evenNulls >= minAsciiNulls && oddNulls * 10 < pairs)
        {
            return Encoding.BigEndianUnicode.GetString(bytes);
        }

        return null;
    }

    /// <summary>
    /// Decodes non-UTF-8 CUE bytes using strict code-page decoding (Shift-JIS 932, GBK 936,
    /// Big5 950, Windows-1252). When both 932 and 936 decode without error, scores the outputs
    /// so GBK Chinese text is not misread as Shift-JIS half-width katakana mojibake.
    /// </summary>
    internal static string DecodeLegacyBytes(byte[] bytes)
    {
        var sjis = TryDecodeStrict(bytes, 932);
        var gbk = TryDecodeStrict(bytes, 936);

        if (sjis is not null && gbk is not null)
        {
            var sjisScore = ScoreLegacyCandidate(sjis, isShiftJis: true);
            var gbkScore = ScoreLegacyCandidate(gbk, isShiftJis: false);
            return sjisScore > gbkScore ? sjis : gbk;
        }

        if (sjis is not null)
        {
            return sjis;
        }

        if (gbk is not null)
        {
            return gbk;
        }

        foreach (var codePage in new[] { 950, 1252 })
        {
            var candidate = TryDecodeStrict(bytes, codePage);
            if (candidate is not null)
            {
                return candidate;
            }
        }

        return Encoding.UTF8.GetString(bytes);
    }

    private static string? TryDecodeStrict(byte[] bytes, int codePage)
    {
        try
        {
            var encoding = Encoding.GetEncoding(
                codePage,
                EncoderFallback.ExceptionFallback,
                DecoderFallback.ExceptionFallback);
            return encoding.GetString(bytes);
        }
        catch (Exception ex) when (ex is DecoderFallbackException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private static int ScoreLegacyCandidate(string text, bool isShiftJis)
    {
        var score = 0;
        foreach (var c in text)
        {
            if (c < 0x80)
            {
                if (c < 0x20 && c is not '\r' and not '\n' and not '\t')
                {
                    score -= 6;
                }

                continue;
            }

            if (c is >= '\u3040' and <= '\u30FF')
            {
                // Hiragana & full-width Katakana are strong indicators of Japanese Shift-JIS.
                score += isShiftJis ? 6 : 1;
            }
            else if (c is >= '\uFF61' and <= '\uFF9F')
            {
                // Half-width Katakana is rarely used in CUE sheets and is the hallmark of
                // GBK Chinese bytes being misdecoded as Shift-JIS (0xA1..0xDF).
                score -= 8;
            }
            else if (c is >= '\u4E00' and <= '\u9FFF')
            {
                score += 2;
            }
            else if (c is >= '\u3000' and <= '\u303F' or >= '\uFF01' and <= '\uFF5E')
            {
                score += 1;
            }
            else if (c is >= '\uE000' and <= '\uF8FF' or '\uFFFD')
            {
                score -= 6;
            }
        }

        return score;
    }

    private void LogMissingAudioOnce(string cuePath, string declaredFilePath, int trackNumber)
    {
        var key = $"{cuePath}\u0000{declaredFilePath}";
        var cueTicks = _sheets.TryGetValue(cuePath, out var cached)
            ? cached.Stamp.ModifiedAtUtc.Ticks
            : 0L;
        var dirTicks = 0L;
        try
        {
            var dir = Path.GetDirectoryName(declaredFilePath);
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
            {
                dirTicks = Directory.GetLastWriteTimeUtc(dir).Ticks;
            }
        }
        catch
        {
            // Ignore directory stat errors.
        }

        var stamp = new MissingWarnStamp(cueTicks, dirTicks);
        if (_missingAudioWarned.TryGetValue(key, out var previous) && previous == stamp)
        {
            _logger.Debug($"CUE track audio still missing: {declaredFilePath} (cue {cuePath}, track {trackNumber:00})");
            return;
        }

        _missingAudioWarned[key] = stamp;
        _logger.Warn($"CUE track audio missing: {declaredFilePath} (cue {cuePath}, track {trackNumber:00})");
    }

    private readonly record struct FileStamp(DateTime ModifiedAtUtc, long Length);

    private readonly record struct MissingWarnStamp(long CueTicks, long DirTicks);

    private sealed record SheetCacheEntry(FileStamp Stamp, CueSheet? Sheet, string? Error);

    private sealed record ProbeCacheEntry(FileStamp Stamp, AudioProbe? Probe);
}

/// <summary>Header-level audio properties of the file behind a CUE sheet.</summary>
public sealed record AudioProbe(TimeSpan Duration, int Bitrate, int SampleRate, int Channels);

/// <summary>A CUE track with its audio file, closed-ended duration and inherited album metadata.</summary>
public sealed class ResolvedCueTrack
{
    public ResolvedCueTrack(CueSheet sheet, CueTrack track, TimeSpan end, TimeSpan duration)
        : this(sheet, track, track.FilePath, end, duration)
    {
    }

    public ResolvedCueTrack(CueSheet sheet, CueTrack track, string audioPath, TimeSpan end, TimeSpan duration)
    {
        Sheet = sheet;
        Track = track;
        AudioPath = string.IsNullOrWhiteSpace(audioPath) ? track.FilePath : audioPath;
        End = end;
        Duration = duration;
    }

    public CueSheet Sheet { get; }
    public CueTrack Track { get; }
    public TimeSpan End { get; }
    public TimeSpan Duration { get; }
    public string AudioPath { get; }
    public string StoragePath => MediaPath.ComposeCuePath(Sheet.Path, Track.Number);
    public string? Title => Track.Title;
    public string? Performer => Track.Performer ?? Sheet.Performer;
    public string? Album => Sheet.Title ?? System.IO.Path.GetFileNameWithoutExtension(Sheet.Path);
    public string? AlbumArtist => Sheet.Performer ?? Track.Performer;
    public string? Genre => Sheet.Genre;
    public int? Year => Sheet.Year;
    public int DurationMs => (int)Math.Clamp(Duration.TotalMilliseconds, 1, int.MaxValue);
}

