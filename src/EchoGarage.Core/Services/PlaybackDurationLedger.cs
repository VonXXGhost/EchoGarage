using System.Globalization;
using EchoGarage.Core.Models;

namespace EchoGarage.Core.Services;

/// <summary>
/// 按日播放时长账本的纯逻辑辅助：文档规范化、安全累加、汇总计算与人类可读中文时长格式化。
/// </summary>
public static class PlaybackDurationLedger
{
    public const string DateKeyFormat = "yyyy-MM-dd";

    /// <summary>
    /// 从反序列化后的文档解析出合法的本地自然日映射；非法日期键、负数或零时长条目会被忽略。
    /// </summary>
    public static Dictionary<DateOnly, long> ParseDocument(PlaybackDurationStatsDocument? document)
    {
        var result = new Dictionary<DateOnly, long>();
        if (document?.Days is null || document.Days.Count == 0)
        {
            return result;
        }

        foreach (var (rawKey, entry) in document.Days)
        {
            if (entry is null || entry.DurationMs <= 0 || string.IsNullOrWhiteSpace(rawKey))
            {
                continue;
            }

            if (!DateOnly.TryParseExact(
                    rawKey.Trim(),
                    DateKeyFormat,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.None,
                    out var date))
            {
                continue;
            }

            result[date] = result.TryGetValue(date, out var existing)
                ? AddSaturating(existing, entry.DurationMs)
                : entry.DurationMs;
        }

        return result;
    }

    /// <summary>把内存中的自然日映射转为按日期升序排列、可直接序列化的文档快照。</summary>
    public static PlaybackDurationStatsDocument CreateDocument(IReadOnlyDictionary<DateOnly, long> dailyDurationsMs)
    {
        var doc = new PlaybackDurationStatsDocument
        {
            SchemaVersion = PlaybackDurationStatsDocument.CurrentSchemaVersion
        };

        if (dailyDurationsMs is null || dailyDurationsMs.Count == 0)
        {
            return doc;
        }

        foreach (var (date, durationMs) in dailyDurationsMs)
        {
            if (durationMs <= 0)
            {
                continue;
            }

            var key = date.ToString(DateKeyFormat, CultureInfo.InvariantCulture);
            doc.Days[key] = new DailyPlaybackDurationEntry { DurationMs = durationMs };
        }

        return doc;
    }

    /// <summary>把两个按日映射合并（通常用于将尚未落盘的增量合并到刚从磁盘加载的历史账本上）。</summary>
    public static Dictionary<DateOnly, long> Merge(
        IReadOnlyDictionary<DateOnly, long> primary,
        IReadOnlyDictionary<DateOnly, long> delta)
    {
        var combined = new Dictionary<DateOnly, long>(primary.Count + delta.Count);
        foreach (var (date, durationMs) in primary)
        {
            if (durationMs > 0)
            {
                combined[date] = durationMs;
            }
        }

        foreach (var (date, durationMs) in delta)
        {
            if (durationMs <= 0)
            {
                continue;
            }

            combined[date] = combined.TryGetValue(date, out var existing)
                ? AddSaturating(existing, durationMs)
                : durationMs;
        }

        return combined;
    }

    /// <summary>生成面向界面展示的汇总快照。</summary>
    public static PlaybackDurationSummary BuildSummary(
        IReadOnlyDictionary<DateOnly, long> dailyDurationsMs,
        DateOnly today,
        bool isTrackingEnabled,
        bool isSuppressed = false)
    {
        if (dailyDurationsMs.Count == 0)
        {
            return PlaybackDurationSummary.Empty(isTrackingEnabled, isSuppressed);
        }

        var records = dailyDurationsMs
            .Where(kv => kv.Value > 0)
            .OrderBy(kv => kv.Key)
            .Select(kv => new DailyPlaybackDurationRecord(kv.Key, kv.Value))
            .ToList();

        if (records.Count == 0)
        {
            return PlaybackDurationSummary.Empty(isTrackingEnabled, isSuppressed);
        }

        long totalMs = 0;
        long todayMs = 0;
        foreach (var record in records)
        {
            totalMs = AddSaturating(totalMs, record.DurationMs);
            if (record.Date == today)
            {
                todayMs = record.DurationMs;
            }
        }

        return new PlaybackDurationSummary(
            TotalDurationMs: totalMs,
            TodayDurationMs: todayMs,
            ActiveDays: records.Count,
            FirstRecordedDate: records[0].Date,
            LastRecordedDate: records[^1].Date,
            IsTrackingEnabled: isTrackingEnabled,
            IsSuppressed: isSuppressed,
            DailyRecords: records);
    }

    public static long AddSaturating(long left, long right)
    {
        if (left <= 0)
        {
            return Math.Max(0, right);
        }

        if (right <= 0)
        {
            return left;
        }

        return long.MaxValue - left < right ? long.MaxValue : left + right;
    }

    /// <summary>
    /// 将累计毫秒数格式化为中文人类可读时长，例如：<c>0 秒</c>、<c>20 秒</c>、<c>12 分 35 秒</c>、
    /// <c>128 小时 45 分 12 秒</c>。
    /// </summary>
    public static string FormatTotalDuration(long milliseconds)
    {
        if (milliseconds <= 0)
        {
            return "0 秒";
        }

        var totalSeconds = milliseconds / 1000;
        if (totalSeconds <= 0)
        {
            return "不足 1 秒";
        }

        var hours = totalSeconds / 3600;
        var minutes = (totalSeconds % 3600) / 60;
        var seconds = totalSeconds % 60;

        if (hours > 0)
        {
            if (minutes == 0 && seconds == 0)
            {
                return $"{hours} 小时";
            }

            if (seconds == 0)
            {
                return $"{hours} 小时 {minutes} 分钟";
            }

            return $"{hours} 小时 {minutes} 分 {seconds} 秒";
        }

        if (minutes > 0)
        {
            return seconds == 0 ? $"{minutes} 分钟" : $"{minutes} 分 {seconds} 秒";
        }

        return $"{seconds} 秒";
    }
}

/// <summary>
/// 将音频帧数按采样率精确换算为 <see cref="TimeSpan"/> ticks，并保留整除余数进位。
/// 保证 44.1 / 88.2 / 176.4 / 352.8 kHz 等除不尽的采样率在长时间播放下零累积舍入误差。
/// 非线程安全，预期只在单个音频渲染线程内按顺序调用。
/// </summary>
public struct PlaybackFrameClock
{
    private readonly int _sampleRate;
    private long _remainder;

    public PlaybackFrameClock(int sampleRate)
    {
        _sampleRate = Math.Max(1, sampleRate);
        _remainder = 0;
    }

    public long AddFrames(long frames)
    {
        if (frames <= 0)
        {
            return 0;
        }

        var numerator = (Int128)frames * TimeSpan.TicksPerSecond + _remainder;
        var ticks = (long)(numerator / _sampleRate);
        _remainder = (long)(numerator % _sampleRate);
        return ticks;
    }
}
