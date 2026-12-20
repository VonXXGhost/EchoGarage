using EchoGarage.Core.Models;

namespace EchoGarage.Core.Abstractions;

/// <summary>外置高精度和弦分析引擎抽象（ADR-039）：一期由 SheetSage2 本地隔离 Worker 实现。</summary>
public interface IChordAnalyzer : IDisposable
{
    string EngineId { get; }
    int EngineVersion { get; }

    Task<ChordAnalysisResult> AnalyzeAsync(
        string filePath,
        IProgress<ChordAnalysisProgress>? progress = null,
        CancellationToken cancellationToken = default);

    /// <summary>优雅退出底层推理子进程，立即由 OS 释放全部显存与原生内存。</summary>
    Task UnloadRuntimeAsync(CancellationToken cancellationToken = default);
}

/// <summary>外置高精度和弦引擎的硬件检测、一键镜像安装、验证与卸载管理器（ADR-039 §2）。</summary>
public interface IChordEngineManager
{
    ChordEngineStatus GetStatus();
    ChordGpuInfo ProbeHardware();

    Task<ChordEngineStatus> InstallAsync(
        IProgress<ChordEngineInstallProgress>? progress = null,
        CancellationToken cancellationToken = default);

    Task<(bool Success, string Message)> VerifyAsync(CancellationToken cancellationToken = default);

    Task UninstallAsync(CancellationToken cancellationToken = default);
}

/// <summary>SQLite <c>track_chord_cache</c> 表仓储抽象（ADR-039 §7，schema v9）。</summary>
public interface IChordCache
{
    Task<ChordCacheEntry?> TryGetAsync(string filePath, CancellationToken cancellationToken = default);
    Task SaveAnalysisAsync(ChordCacheEntry entry, CancellationToken cancellationToken = default);
    Task SaveManualKeyAsync(
        string filePath,
        long fileSize,
        DateTime modifiedAtUtc,
        long durationMs,
        string? manualKeyOverride,
        CancellationToken cancellationToken = default);
    Task UpdateFileStampAsync(
        string filePath,
        long fileSize,
        DateTime modifiedAtUtc,
        long durationMs,
        CancellationToken cancellationToken = default);
    Task MovePathAsync(string oldPath, string newPath, CancellationToken cancellationToken = default);
    Task DeletePathsAsync(IReadOnlyList<string> paths, CancellationToken cancellationToken = default);

    /// <summary>清空自动和弦分析缓存，同时保留所有含 <c>ManualKeyOverride</c> 的手动调性校准记录。</summary>
    Task<int> ClearAnalysisAsync(CancellationToken cancellationToken = default);

    /// <summary>刷新命中条目的最近使用时间戳（供 LRU 裁剪排序）。</summary>
    Task TouchAsync(string filePath, CancellationToken cancellationToken = default);

    /// <summary>按上限裁剪最久未使用的自动和弦分析缓存（0 或负数表示不限制）；含 <c>ManualKeyOverride</c> 的记录仅清空分析列。</summary>
    Task<int> TrimAnalysisAsync(int maxAnalyzedEntries, CancellationToken cancellationToken = default);

    Task<ChordCacheStats> GetStatsAsync(CancellationToken cancellationToken = default);
}

/// <summary>「正在播放」页和弦查询、按需分析、手动调性校准与缓存清理的统一服务入口。</summary>
public interface IChordService : IDisposable
{
    Task<ChordDisplayState> GetCachedStateAsync(
        string filePath,
        long knownFileSize = 0,
        DateTime? knownModifiedAtUtc = null,
        long knownDurationMs = 0,
        CancellationToken cancellationToken = default);

    Task<ChordDisplayState> AnalyzeAsync(
        string filePath,
        long knownFileSize = 0,
        DateTime? knownModifiedAtUtc = null,
        long knownDurationMs = 0,
        bool forceReanalyze = false,
        IProgress<ChordAnalysisProgress>? progress = null,
        CancellationToken cancellationToken = default);

    Task<ChordDisplayState> SaveManualKeyAsync(
        string filePath,
        string? manualKeyOverride,
        long knownFileSize = 0,
        DateTime? knownModifiedAtUtc = null,
        long knownDurationMs = 0,
        CancellationToken cancellationToken = default);

    Task<int> ClearAnalysisCacheAsync(CancellationToken cancellationToken = default);
    Task<int> TrimAnalysisCacheAsync(int maxAnalyzedEntries, CancellationToken cancellationToken = default);
    Task<ChordCacheStats> GetCacheStatsAsync(CancellationToken cancellationToken = default);
    Task UnloadRuntimeAsync(CancellationToken cancellationToken = default);
}

/// <summary>和弦分析或引擎安装过程中的面向用户可恢复异常。</summary>
public sealed class ChordAnalysisException : Exception
{
    public ChordAnalysisException(string? filePath, string friendlyMessage, Exception? innerException = null)
        : base(friendlyMessage, innerException)
    {
        FilePath = filePath;
        FriendlyMessage = friendlyMessage;
    }

    public string? FilePath { get; }
    public string FriendlyMessage { get; }
}
