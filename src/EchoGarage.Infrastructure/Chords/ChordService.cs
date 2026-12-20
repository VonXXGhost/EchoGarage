using EchoGarage.Core.Abstractions;
using EchoGarage.Core.Models;
using EchoGarage.Core.Services;

namespace EchoGarage.Infrastructure.Chords;

/// <summary>
/// 「正在播放」页和弦分析、SQLite 缓存查询与手动调性校准统一服务（ADR-039）：
/// 缓存优先 + 防误失效（仅改封面/标签、时长变化 ≤ 1000 ms 保留缓存）+ 绝不修改音频文件标签。
/// </summary>
public sealed class ChordService : IChordService
{
    private const long DurationToleranceMs = 1000;

    private readonly IChordAnalyzer _analyzer;
    private readonly IChordCache _cache;
    private readonly IMediaResolver? _mediaResolver;
    private readonly Func<int>? _maxCachedEntriesProvider;
    private readonly IAppLogger _logger;

    public ChordService(
        IChordAnalyzer analyzer,
        IChordCache cache,
        IAppLogger logger,
        IMediaResolver? mediaResolver = null,
        Func<int>? maxCachedEntriesProvider = null)
    {
        _analyzer = analyzer ?? throw new ArgumentNullException(nameof(analyzer));
        _cache = cache ?? throw new ArgumentNullException(nameof(cache));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _mediaResolver = mediaResolver;
        _maxCachedEntriesProvider = maxCachedEntriesProvider;
    }

    public async Task<ChordDisplayState> GetCachedStateAsync(
        string filePath,
        long knownFileSize = 0,
        DateTime? knownModifiedAtUtc = null,
        long knownDurationMs = 0,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return ChordDisplayState.Empty;
        }

        var entry = await _cache.TryGetAsync(filePath, cancellationToken).ConfigureAwait(false);
        if (entry is null)
        {
            return ChordDisplayState.Empty;
        }

        var (fileSize, modifiedAtUtc, durationMs) = ResolveFileStamp(filePath, knownFileSize, knownModifiedAtUtc, knownDurationMs);
        var hasValidAnalysis = IsCachedAnalysisValid(entry, fileSize, modifiedAtUtc, durationMs, out var needsStampRefresh);

        if (hasValidAnalysis && needsStampRefresh && fileSize > 0)
        {
            try
            {
                await _cache.UpdateFileStampAsync(filePath, fileSize, modifiedAtUtc, durationMs, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.Debug($"Refreshing chord cache stamp skipped for {filePath}: {ex.Message}");
            }
        }
        else if (hasValidAnalysis && (DateTime.UtcNow - entry.UpdatedAtUtc).TotalHours >= 1.0)
        {
            try
            {
                await _cache.TouchAsync(filePath, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.Debug($"Touching chord cache timestamp skipped for {filePath}: {ex.Message}");
            }
        }

        if (!hasValidAnalysis)
        {
            return new ChordDisplayState(
                HasAnalysis: false,
                IsFromCache: false,
                Chords: [],
                KeySegments: [],
                Downbeats: [],
                ManualKeyOverride: entry.ManualKeyOverride,
                EngineId: null);
        }

        return new ChordDisplayState(
            HasAnalysis: true,
            IsFromCache: true,
            Chords: entry.Chords,
            KeySegments: entry.KeySegments,
            Downbeats: entry.Downbeats,
            ManualKeyOverride: entry.ManualKeyOverride,
            EngineId: entry.EngineId,
            Sections: entry.Sections);
    }

    public async Task<ChordDisplayState> AnalyzeAsync(
        string filePath,
        long knownFileSize = 0,
        DateTime? knownModifiedAtUtc = null,
        long knownDurationMs = 0,
        bool forceReanalyze = false,
        IProgress<ChordAnalysisProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        if (!forceReanalyze)
        {
            var cached = await GetCachedStateAsync(
                filePath, knownFileSize, knownModifiedAtUtc, knownDurationMs, cancellationToken).ConfigureAwait(false);
            if (cached.HasAnalysis)
            {
                return cached;
            }
        }

        var existing = await _cache.TryGetAsync(filePath, cancellationToken).ConfigureAwait(false);
        var result = await _analyzer.AnalyzeAsync(filePath, progress, cancellationToken).ConfigureAwait(false);

        var (fileSize, modifiedAtUtc, durationMs) = ResolveFileStamp(filePath, knownFileSize, knownModifiedAtUtc, knownDurationMs);
        if (durationMs <= 0 && result.Chords.Count > 0)
        {
            durationMs = result.Chords[^1].EndMs;
        }

        var sections = result.Sections ?? [];
        var entry = new ChordCacheEntry
        {
            Path = PathUtil.Normalize(filePath),
            FileSize = fileSize,
            ModifiedAtUtc = modifiedAtUtc,
            DurationMs = durationMs,
            EngineId = result.EngineId,
            EngineVersion = result.EngineVersion,
            Chords = result.Chords,
            KeySegments = result.KeySegments,
            Downbeats = result.Downbeats,
            Sections = sections,
            ManualKeyOverride = existing?.ManualKeyOverride,
            UpdatedAtUtc = DateTime.UtcNow
        };

        await _cache.SaveAnalysisAsync(entry, cancellationToken).ConfigureAwait(false);
        var maxEntries = _maxCachedEntriesProvider?.Invoke() ?? 0;
        if (maxEntries > 0)
        {
            try
            {
                await _cache.TrimAnalysisAsync(maxEntries, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.Debug($"Chord cache trim after save skipped: {ex.Message}");
            }
        }

        _logger.Info(
            $"Chord analysis cached: path={filePath}, chords={result.Chords.Count}, keys={result.KeySegments.Count}, " +
            $"downbeats={result.Downbeats.Count}, sections={sections.Count}, device={result.DeviceDescription}, elapsed={result.Elapsed.TotalSeconds:0.0}s");

        return new ChordDisplayState(
            HasAnalysis: true,
            IsFromCache: false,
            Chords: result.Chords,
            KeySegments: result.KeySegments,
            Downbeats: result.Downbeats,
            ManualKeyOverride: entry.ManualKeyOverride,
            EngineId: result.EngineId,
            DeviceDescription: result.DeviceDescription,
            Elapsed: result.Elapsed,
            Sections: sections,
            BeatsMs: result.BeatsMs);
    }

    public async Task<ChordDisplayState> SaveManualKeyAsync(
        string filePath,
        string? manualKeyOverride,
        long knownFileSize = 0,
        DateTime? knownModifiedAtUtc = null,
        long knownDurationMs = 0,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        string? canonical = null;
        if (!string.IsNullOrWhiteSpace(manualKeyOverride))
        {
            var parsed = ChordKeyHelper.TryParse(manualKeyOverride)
                ?? throw new ChordAnalysisException(filePath, $"无法识别的调性格式：{manualKeyOverride}");
            canonical = parsed.CanonicalName;
        }

        var (fileSize, modifiedAtUtc, durationMs) = ResolveFileStamp(filePath, knownFileSize, knownModifiedAtUtc, knownDurationMs);
        await _cache.SaveManualKeyAsync(filePath, fileSize, modifiedAtUtc, durationMs, canonical, cancellationToken)
            .ConfigureAwait(false);

        return await GetCachedStateAsync(filePath, fileSize, modifiedAtUtc, durationMs, cancellationToken)
            .ConfigureAwait(false);
    }

    public Task<int> ClearAnalysisCacheAsync(CancellationToken cancellationToken = default) =>
        _cache.ClearAnalysisAsync(cancellationToken);

    public Task<int> TrimAnalysisCacheAsync(int maxAnalyzedEntries, CancellationToken cancellationToken = default) =>
        _cache.TrimAnalysisAsync(maxAnalyzedEntries, cancellationToken);

    public Task<ChordCacheStats> GetCacheStatsAsync(CancellationToken cancellationToken = default) =>
        _cache.GetStatsAsync(cancellationToken);

    public Task UnloadRuntimeAsync(CancellationToken cancellationToken = default) =>
        _analyzer.UnloadRuntimeAsync(cancellationToken);

    public void Dispose() => _analyzer.Dispose();

    private bool IsCachedAnalysisValid(
        ChordCacheEntry entry,
        long currentSize,
        DateTime currentModifiedAtUtc,
        long currentDurationMs,
        out bool needsStampRefresh)
    {
        needsStampRefresh = false;
        if (string.IsNullOrEmpty(entry.EngineId) ||
            !string.Equals(entry.EngineId, _analyzer.EngineId, StringComparison.OrdinalIgnoreCase) ||
            entry.EngineVersion != _analyzer.EngineVersion)
        {
            return false;
        }

        if (entry.Chords.Count == 0 && entry.KeySegments.Count == 0)
        {
            return false;
        }

        // 文件戳完全匹配 -> 直接命中
        if (currentSize > 0 &&
            entry.FileSize == currentSize &&
            Math.Abs((entry.ModifiedAtUtc - currentModifiedAtUtc).TotalSeconds) < 2.0)
        {
            return true;
        }

        // 防误失效：改封面/标签导致文件大小或修改时间变化，但音频时长变化 <= 1000 ms 时保留缓存
        if (currentDurationMs > 0 && entry.DurationMs > 0)
        {
            if (Math.Abs(currentDurationMs - entry.DurationMs) <= DurationToleranceMs)
            {
                needsStampRefresh = true;
                return true;
            }

            return false;
        }

        // 无外部时长信息时（如未扫描的外部文件仅传路径），文件戳未知则信任已缓存记录
        return currentSize <= 0;
    }

    private (long FileSize, DateTime ModifiedAtUtc, long DurationMs) ResolveFileStamp(
        string filePath,
        long knownFileSize,
        DateTime? knownModifiedAtUtc,
        long knownDurationMs)
    {
        var size = knownFileSize;
        var mtime = knownModifiedAtUtc ?? DateTime.MinValue;
        var durationMs = knownDurationMs;

        var physicalPath = _mediaResolver is not null && MediaPath.IsCuePath(filePath)
            ? _mediaResolver.ResolvePlayablePath(filePath)
            : filePath;

        if ((size <= 0 || mtime == DateTime.MinValue) && File.Exists(physicalPath))
        {
            try
            {
                var info = new FileInfo(physicalPath);
                if (size <= 0)
                {
                    size = info.Length;
                }

                if (mtime == DateTime.MinValue)
                {
                    mtime = info.LastWriteTimeUtc;
                }
            }
            catch
            {
                // Best effort.
            }
        }

        if (mtime == DateTime.MinValue)
        {
            mtime = DateTime.UtcNow;
        }

        return (size, mtime, durationMs);
    }
}
