using EchoGarage.Core.Models;

namespace EchoGarage.Core.Services;

/// <summary>当前播放时刻的和弦与调性快照（由 <see cref="ChordTimelineQuery"/> 纯函数算出，零 UI 依赖）。</summary>
public sealed record ChordPlaybackSnapshot(
    int ActiveChordIndex,
    ChordEvent? ActiveChord,
    double ActiveChordProgress,
    ParsedKey? ActiveKey,
    string ClassicText,
    string RomanText,
    string ActiveKeyDisplayText,
    int ModulationCount);

/// <summary>和弦时间轴纯逻辑查询：二分查找当前和弦、当前局部调性、转调计数与可见时间窗切片。</summary>
public static class ChordTimelineQuery
{
    /// <summary>在有序和弦列表中查找覆盖 <paramref name="positionMs"/> 的和弦索引；未命中返回 -1。</summary>
    public static int FindChordIndexAt(IReadOnlyList<ChordEvent>? chords, long positionMs)
    {
        if (chords is null || chords.Count == 0 || positionMs < 0)
        {
            return -1;
        }

        var lo = 0;
        var hi = chords.Count - 1;
        while (lo <= hi)
        {
            var mid = lo + ((hi - lo) >> 1);
            var item = chords[mid];
            if (positionMs < item.StartMs)
            {
                hi = mid - 1;
            }
            else if (positionMs >= item.EndMs)
            {
                lo = mid + 1;
            }
            else
            {
                return mid;
            }
        }

        return -1;
    }

    /// <summary>查找覆盖 <paramref name="positionMs"/> 的局部调性（若存在手动锁定主调则优先返回手动调性）。</summary>
    public static ParsedKey? ResolveKeyAt(
        IReadOnlyList<KeySegment>? keySegments,
        string? manualKeyOverride,
        long positionMs)
    {
        if (!string.IsNullOrWhiteSpace(manualKeyOverride))
        {
            var manual = ChordKeyHelper.TryParse(manualKeyOverride);
            if (manual is not null)
            {
                return manual;
            }
        }

        if (keySegments is null || keySegments.Count == 0)
        {
            return null;
        }

        var lo = 0;
        var hi = keySegments.Count - 1;
        while (lo <= hi)
        {
            var mid = lo + ((hi - lo) >> 1);
            var seg = keySegments[mid];
            if (positionMs < seg.StartMs)
            {
                hi = mid - 1;
            }
            else if (positionMs >= seg.EndMs)
            {
                lo = mid + 1;
            }
            else
            {
                return ChordKeyHelper.TryParse(seg.Key);
            }
        }

        // 曲首空白或曲尾超出最后一帧时，就近回落到首段或末段调性，避免调性闪成“未知”。
        if (positionMs < keySegments[0].StartMs)
        {
            return ChordKeyHelper.TryParse(keySegments[0].Key);
        }

        return ChordKeyHelper.TryParse(keySegments[^1].Key);
    }

    /// <summary>统计有效转调次数（关系大调或主调发生实质变化的相邻段边界数；若用户手动锁定主调则为 0）。</summary>
    public static int CountModulations(IReadOnlyList<KeySegment>? keySegments, string? manualKeyOverride)
    {
        if (!string.IsNullOrWhiteSpace(manualKeyOverride) || keySegments is null || keySegments.Count < 2)
        {
            return 0;
        }

        var count = 0;
        ParsedKey? prev = null;
        for (var i = 0; i < keySegments.Count; i++)
        {
            var current = ChordKeyHelper.TryParse(keySegments[i].Key);
            if (current is null)
            {
                continue;
            }

            if (prev is not null && !string.Equals(prev.CanonicalName, current.CanonicalName, StringComparison.OrdinalIgnoreCase))
            {
                count++;
            }

            prev = current;
        }

        return count;
    }

    /// <summary>生成某个播放时刻的完整展示快照。</summary>
    public static ChordPlaybackSnapshot QueryAt(
        ChordDisplayState state,
        long positionMs,
        ChordDisplaySettings display)
    {
        var activeKey = ResolveKeyAt(state.KeySegments, state.ManualKeyOverride, positionMs);
        var idx = FindChordIndexAt(state.Chords, positionMs);
        ChordEvent? activeChord = idx >= 0 ? state.Chords[idx] : null;
        var progress = 0.0;
        if (activeChord is not null && activeChord.EndMs > activeChord.StartMs)
        {
            progress = Math.Clamp((double)(positionMs - activeChord.StartMs) / (activeChord.EndMs - activeChord.StartMs), 0.0, 1.0);
        }

        string classicText;
        string romanText;
        if (activeChord is null)
        {
            classicText = ChordClassicFormatter.NoChordDisplay;
            romanText = ChordClassicFormatter.NoChordDisplay;
        }
        else
        {
            var parsed = ChordSymbolParser.Parse(activeChord.Symbol);
            classicText = ChordClassicFormatter.Format(parsed, activeKey, display.Simplified);
            romanText = ChordRomanNumeralFormatter.Format(parsed, activeKey, display.RomanStyle, display.Simplified);
        }

        var keyLabel = ChordKeyHelper.FormatDisplayLabel(activeKey);
        var modCount = CountModulations(state.KeySegments, state.ManualKeyOverride);
        return new ChordPlaybackSnapshot(
            idx,
            activeChord,
            progress,
            activeKey,
            classicText,
            romanText,
            keyLabel,
            modCount);
    }

    /// <summary>返回与时间窗 [<paramref name="windowStartMs"/>, <paramref name="windowEndMs"/>] 相交的和弦索引范围。</summary>
    public static (int FirstIndex, int LastIndexExclusive) FindVisibleChordRange(
        IReadOnlyList<ChordEvent>? chords,
        long windowStartMs,
        long windowEndMs)
    {
        if (chords is null || chords.Count == 0 || windowEndMs <= windowStartMs)
        {
            return (0, 0);
        }

        // 找到第一个 EndMs > windowStartMs 的索引
        var lo = 0;
        var hi = chords.Count;
        while (lo < hi)
        {
            var mid = lo + ((hi - lo) >> 1);
            if (chords[mid].EndMs <= windowStartMs)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid;
            }
        }

        var first = lo;
        if (first >= chords.Count)
        {
            return (0, 0);
        }

        // 找到第一个 StartMs >= windowEndMs 的索引
        lo = first;
        hi = chords.Count;
        while (lo < hi)
        {
            var mid = lo + ((hi - lo) >> 1);
            if (chords[mid].StartMs < windowEndMs)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid;
            }
        }

        return (first, lo);
    }
}
