namespace EchoGarage.Core.Models;

/// <summary>
/// 独立持久化在 <c>data/playback-stats.json</c> 中的按日播放时长文档（ADR-038 提案）。
/// 不绑定曲目路径，不混入软件配置导出，也不随媒体库重建或清空缓存丢失。
/// </summary>
public sealed class PlaybackDurationStatsDocument
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;

    /// <summary>本地自然日（<c>yyyy-MM-dd</c>）到当日真实播放时长记录的映射，按日期升序存储。</summary>
    public SortedDictionary<string, DailyPlaybackDurationEntry> Days { get; set; } = new(StringComparer.Ordinal);
}

/// <summary>单个本地自然日的真实播放时长条目（预留对象结构，便于未来扩展报表字段）。</summary>
public sealed class DailyPlaybackDurationEntry
{
    /// <summary>当日累计真实播放时长（毫秒）。</summary>
    public long DurationMs { get; set; }
}

/// <summary>单日统计只读项。</summary>
public sealed record DailyPlaybackDurationRecord(DateOnly Date, long DurationMs);

/// <summary>面向界面的播放时长汇总快照（不可变）。</summary>
public sealed record PlaybackDurationSummary(
    long TotalDurationMs,
    long TodayDurationMs,
    int ActiveDays,
    DateOnly? FirstRecordedDate,
    DateOnly? LastRecordedDate,
    bool IsTrackingEnabled,
    bool IsSuppressed,
    IReadOnlyList<DailyPlaybackDurationRecord> DailyRecords)
{
    public static PlaybackDurationSummary Empty(bool isTrackingEnabled, bool isSuppressed = false) =>
        new(0, 0, 0, null, null, isTrackingEnabled, isSuppressed, []);
}
