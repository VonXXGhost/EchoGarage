using EchoGarage.Core.Models;

namespace EchoGarage.Core.Services;

/// <summary>小节内的单个和弦槽位（已预格式化经典与罗马数字，避免渲染期重复解析）。</summary>
public sealed record ChordMeasureSlot(
    int ChordIndex,
    long StartMs,
    long EndMs,
    long SeekMs,
    double StartFraction,
    double EndFraction,
    string ClassicText,
    string RomanText,
    bool IsNoChord,
    bool IsContinuation);

/// <summary>单个音乐小节（含小节号、拍号、时间跨度、当前小节调性与所有和弦槽位）。</summary>
public sealed record ChordMeasure(
    int MeasureIndex,
    int BarNumber,
    bool IsAnacrusis,
    long StartMs,
    long EndMs,
    int BeatsPerBar,
    int BeatUnit,
    bool ShowTimeSignature,
    ParsedKey? Key,
    IReadOnlyList<ChordMeasureSlot> Slots);

/// <summary>曲式段落分组：每一段首小节在新行左对齐，可选附带调性或转调徽章。</summary>
public sealed record ChordMeasureSection(
    int SectionIndex,
    string RawLabel,
    string DisplayLabel,
    ParsedKey? Key,
    string? KeyBadgeText,
    bool IsModulation,
    IReadOnlyList<ChordMeasure> Measures);

/// <summary>多行小节网格构建结果（供 UI 零解析高速渲染与 O(log N) 播放定位）。</summary>
public sealed record ChordMeasureGrid(
    IReadOnlyList<ChordMeasureSection> Sections,
    IReadOnlyList<ChordMeasure> AllMeasures,
    bool HasStructureSections)
{
    public static ChordMeasureGrid Empty { get; } = new([], [], false);
}

/// <summary>
/// 多行小节网格与段落对齐构建器（纯 Core 逻辑，零 UI 依赖）：
/// <list type="bullet">
/// <item>依据 SheetSage2 强拍与拍号切出真实音乐小节（支持曲首「弱起」小节与中途变拍号）；</item>
/// <item>将 SheetSage2 识别的 <c>structure</c> 曲式段落边界对齐到最近强拍，保证每个段落与转调的首小节都在新行第 1 列左对齐；</item>
/// <item>过滤跨小节边缘抖动（≤ 80 ms），并将跨小节延续和弦标记为 <c>IsContinuation</c>（括号弱化显示，参照 ChordTube）；</item>
/// <item>无强拍或无曲式标注时平滑降级为均匀小节与按转调分段，保证任何歌曲都能稳定渲染。</item>
/// </list>
/// </summary>
public static class ChordMeasureGridBuilder
{
    private const long DefaultSyntheticBarMs = 2000;
    private const long MinDownbeatGapMs = 250;
    private const long MinAnacrusisMs = 280;

    public static ChordMeasureGrid Build(ChordDisplayState? state, ChordDisplaySettings? displaySettings)
    {
        if (state is null || !state.HasAnalysis || state.Chords.Count == 0)
        {
            return ChordMeasureGrid.Empty;
        }

        var display = ChordDisplaySettings.Normalize(displaySettings);
        var chords = state.Chords;
        var keys = state.KeySegments;
        var manualKey = state.ManualKeyOverride;
        var rawSections = state.Sections ?? [];

        var trackEndMs = ComputeTrackEndMs(chords, state.Downbeats, keys, rawSections);
        if (trackEndMs <= 0)
        {
            return ChordMeasureGrid.Empty;
        }

        var barSpans = BuildBarSpans(state.Downbeats, chords, trackEndMs);
        if (barSpans.Count == 0)
        {
            return ChordMeasureGrid.Empty;
        }

        // 1) 为每个小节分配调性与和弦槽位（单次线性双指针扫描，O(bars + chords)）。
        var measures = new List<ChordMeasure>(barSpans.Count);
        var chordCursor = 0;
        var prevNumerator = -1;
        var prevDenominator = -1;

        for (var i = 0; i < barSpans.Count; i++)
        {
            var span = barSpans[i];
            var barStart = span.StartMs;
            var barEnd = Math.Max(barStart + 100, span.EndMs);
            var barDur = (double)(barEnd - barStart);
            var bleedMs = (long)Math.Min(90.0, barDur * 0.08);
            var midMs = barStart + (barEnd - barStart) / 2;
            var barKey = ChordTimelineQuery.ResolveKeyAt(keys, manualKey, midMs);

            while (chordCursor < chords.Count && chords[chordCursor].EndMs <= barStart + bleedMs)
            {
                chordCursor++;
            }

            var slots = new List<ChordMeasureSlot>(4);
            var scan = chordCursor;
            while (scan < chords.Count)
            {
                var ev = chords[scan];
                if (ev.StartMs >= barEnd - bleedMs)
                {
                    break;
                }

                var overlapStart = Math.Max(barStart, ev.StartMs);
                var overlapEnd = Math.Min(barEnd, ev.EndMs);
                if (overlapEnd - overlapStart >= Math.Max(40, bleedMs))
                {
                    var startFrac = Math.Clamp((overlapStart - barStart) / barDur, 0.0, 1.0);
                    var endFrac = Math.Clamp((overlapEnd - barStart) / barDur, startFrac, 1.0);
                    var isContinuation = ev.StartMs < barStart - bleedMs;
                    var slotMidMs = overlapStart + (overlapEnd - overlapStart) / 2;
                    var slotKey = ChordTimelineQuery.ResolveKeyAt(keys, manualKey, slotMidMs) ?? barKey;
                    var parsed = ChordSymbolParser.Parse(ev.Symbol);
                    var classic = ChordClassicFormatter.Format(parsed, slotKey, display.Simplified);
                    var roman = ChordRomanNumeralFormatter.Format(parsed, slotKey, display.RomanStyle, display.Simplified);

                    // 合并同一小节中连续相同的和弦文本（精简模式下例如 Cmaj9 → Cmaj7 可能相邻相同），
                    // 但保留原起止时间避免进度条跳变。
                    if (slots.Count > 0 &&
                        !parsed.IsNoChord &&
                        string.Equals(slots[^1].ClassicText, classic, StringComparison.Ordinal) &&
                        string.Equals(slots[^1].RomanText, roman, StringComparison.Ordinal) &&
                        Math.Abs(slots[^1].EndFraction - startFrac) < 0.04)
                    {
                        var prev = slots[^1];
                        slots[^1] = prev with { EndMs = ev.EndMs, EndFraction = endFrac };
                    }
                    else
                    {
                        slots.Add(new ChordMeasureSlot(
                            ChordIndex: scan,
                            StartMs: ev.StartMs,
                            EndMs: ev.EndMs,
                            SeekMs: Math.Max(barStart, ev.StartMs),
                            StartFraction: startFrac,
                            EndFraction: endFrac,
                            ClassicText: classic,
                            RomanText: roman,
                            IsNoChord: parsed.IsNoChord,
                            IsContinuation: isContinuation));
                    }
                }

                if (ev.EndMs >= barEnd - bleedMs)
                {
                    break;
                }

                scan++;
            }

            if (slots.Count == 0)
            {
                slots.Add(new ChordMeasureSlot(
                    ChordIndex: -1,
                    StartMs: barStart,
                    EndMs: barEnd,
                    SeekMs: barStart,
                    StartFraction: 0.0,
                    EndFraction: 1.0,
                    ClassicText: ChordClassicFormatter.NoChordDisplay,
                    RomanText: ChordClassicFormatter.NoChordDisplay,
                    IsNoChord: true,
                    IsContinuation: false));
            }
            else if (slots.Count > 1 && slots.Any(s => !s.IsNoChord))
            {
                // 若小节内既有真实和弦又混入极短 N.C. 碎片（< 18% 小节），去掉碎片避免挤占排版。
                slots.RemoveAll(s => s.IsNoChord && (s.EndFraction - s.StartFraction) < 0.18);
            }

            var showMeter = !span.IsAnacrusis &&
                            (prevNumerator != span.BeatsPerBar || prevDenominator != span.BeatUnit);
            if (!span.IsAnacrusis)
            {
                prevNumerator = span.BeatsPerBar;
                prevDenominator = span.BeatUnit;
            }

            measures.Add(new ChordMeasure(
                MeasureIndex: i,
                BarNumber: span.BarNumber,
                IsAnacrusis: span.IsAnacrusis,
                StartMs: barStart,
                EndMs: barEnd,
                BeatsPerBar: span.BeatsPerBar,
                BeatUnit: span.BeatUnit,
                ShowTimeSignature: showMeter,
                Key: barKey,
                Slots: slots));
        }

        // 2) 将曲式段落边界对齐到最近强拍，同时在转调边界处起新段以保证首小节左对齐。
        var (sections, hasStructure) = GroupMeasuresIntoSections(measures, rawSections, !string.IsNullOrWhiteSpace(manualKey));
        return new ChordMeasureGrid(sections, measures, hasStructure);
    }

    /// <summary>二分查找覆盖 <paramref name="positionMs"/> 的小节索引；超出范围时钳制到最近有效小节。</summary>
    public static int FindMeasureIndexAt(IReadOnlyList<ChordMeasure>? measures, long positionMs)
    {
        if (measures is null || measures.Count == 0)
        {
            return -1;
        }

        if (positionMs < measures[0].StartMs)
        {
            return 0;
        }

        var lo = 0;
        var hi = measures.Count - 1;
        while (lo <= hi)
        {
            var mid = lo + ((hi - lo) >> 1);
            var m = measures[mid];
            if (positionMs < m.StartMs)
            {
                hi = mid - 1;
            }
            else if (positionMs >= m.EndMs)
            {
                lo = mid + 1;
            }
            else
            {
                return mid;
            }
        }

        return Math.Clamp(lo, 0, measures.Count - 1);
    }

    /// <summary>将 SheetSage2 的英文曲式标签映射为清晰易读的中英双语段落标题。</summary>
    public static string FormatSectionLabel(string? rawLabel)
    {
        if (string.IsNullOrWhiteSpace(rawLabel))
        {
            return string.Empty;
        }

        var normalized = rawLabel.Trim().ToLowerInvariant();
        return normalized switch
        {
            "intro" => "前奏 · Intro",
            "verse" => "主歌 · Verse",
            "pre-chorus" => "导歌 · Pre-Chorus",
            "chorus" => "副歌 · Chorus",
            "post-chorus" => "后副歌 · Post-Chorus",
            "bridge" => "桥段 · Bridge",
            "interlude" => "间奏 · Interlude",
            "instrumental" or "inst" => "器乐 · Inst",
            "solo" => "独奏 · Solo",
            "outro" => "尾奏 · Outro",
            "pre-outro" => "尾声前 · Pre-Outro",
            "fade-out" => "渐弱 · Fade-Out",
            "rap" => "说唱 · Rap",
            "loop" => "循环 · Loop",
            "theme" => "主题 · Theme",
            "development" => "展开 · Dev",
            "variation" => "变奏 · Var",
            "intro and verse" => "前奏 / 主歌",
            "verse and pre-chorus" => "主歌 / 导歌",
            "pre-chorus and chorus" => "导歌 / 副歌",
            "preshot" => "前导 · Preshot",
            "irregular" => "过渡 · Transition",
            "silence" => "留白 · Silence",
            _ => char.ToUpperInvariant(normalized[0]) + normalized[1..]
        };
    }

    private static long ComputeTrackEndMs(
        IReadOnlyList<ChordEvent> chords,
        IReadOnlyList<DownbeatMarker> downbeats,
        IReadOnlyList<KeySegment> keys,
        IReadOnlyList<StructureSegment> sections)
    {
        long endMs = 0;
        if (chords.Count > 0)
        {
            endMs = Math.Max(endMs, chords[^1].EndMs);
        }

        if (keys.Count > 0)
        {
            endMs = Math.Max(endMs, keys[^1].EndMs);
        }

        if (sections.Count > 0)
        {
            endMs = Math.Max(endMs, sections[^1].EndMs);
        }

        if (downbeats.Count > 0)
        {
            endMs = Math.Max(endMs, downbeats[^1].TimeMs + DefaultSyntheticBarMs);
        }

        return endMs;
    }

    private static List<BarSpan> BuildBarSpans(
        IReadOnlyList<DownbeatMarker> rawDownbeats,
        IReadOnlyList<ChordEvent> chords,
        long trackEndMs)
    {
        // 去重并确保严格单调递增
        var downbeats = new List<DownbeatMarker>(rawDownbeats.Count);
        foreach (var db in rawDownbeats.OrderBy(d => d.TimeMs))
        {
            if (db.TimeMs < 0)
            {
                continue;
            }

            if (downbeats.Count > 0 && db.TimeMs - downbeats[^1].TimeMs < MinDownbeatGapMs)
            {
                continue;
            }

            var num = Math.Clamp(db.Numerator > 0 ? db.Numerator : 4, 1, 12);
            var den = db.Denominator is 2 or 4 or 8 or 16 ? db.Denominator : 4;
            downbeats.Add(new DownbeatMarker(db.TimeMs, num, den));
        }

        var spans = new List<BarSpan>();
        if (downbeats.Count < 2)
        {
            // 无足够强拍标记时，生成 2 秒 4/4 均匀小节兜底
            var barNum = 1;
            for (long t = 0; t < trackEndMs; t += DefaultSyntheticBarMs)
            {
                var end = Math.Min(trackEndMs, t + DefaultSyntheticBarMs);
                if (end - t < 200 && spans.Count > 0)
                {
                    spans[^1] = spans[^1] with { EndMs = end };
                    break;
                }

                spans.Add(new BarSpan(barNum++, false, t, end, 4, 4));
            }

            return spans;
        }

        var barLengths = new List<long>(downbeats.Count - 1);
        for (var i = 0; i < downbeats.Count - 1; i++)
        {
            var len = downbeats[i + 1].TimeMs - downbeats[i].TimeMs;
            if (len is >= 400 and <= 8000)
            {
                barLengths.Add(len);
            }
        }

        barLengths.Sort();
        var medianBarMs = barLengths.Count > 0 ? barLengths[barLengths.Count / 2] : DefaultSyntheticBarMs;

        // 曲首弱起判断：首个强拍前存在明显时间且有实质内容（或 ≥ 450 ms）。
        var firstDb = downbeats[0];
        if (firstDb.TimeMs >= MinAnacrusisMs)
        {
            var hasPreChord = chords.Any(c => c.StartMs < firstDb.TimeMs - 80 && !ChordSymbolParser.Parse(c.Symbol).IsNoChord);
            if (hasPreChord || firstDb.TimeMs >= 500)
            {
                spans.Add(new BarSpan(0, true, 0, firstDb.TimeMs, firstDb.Numerator, firstDb.Denominator));
            }
        }

        var nextBarNumber = 1;
        for (var i = 0; i < downbeats.Count; i++)
        {
            var curr = downbeats[i];
            if (i + 1 < downbeats.Count)
            {
                var nextStart = downbeats[i + 1].TimeMs;
                spans.Add(new BarSpan(nextBarNumber++, false, curr.TimeMs, nextStart, curr.Numerator, curr.Denominator));
            }
            else
            {
                // 最后一个强拍之后可能还有尾奏/渐弱，按中位小节长度自然切分，防止尾段全部挤在最后一格。
                var tailEnd = Math.Max(curr.TimeMs + medianBarMs, trackEndMs);
                var cursor = curr.TimeMs;
                while (cursor < tailEnd)
                {
                    var remaining = tailEnd - cursor;
                    if (remaining <= (long)(medianBarMs * 1.65))
                    {
                        spans.Add(new BarSpan(nextBarNumber++, false, cursor, tailEnd, curr.Numerator, curr.Denominator));
                        break;
                    }

                    var segEnd = cursor + medianBarMs;
                    spans.Add(new BarSpan(nextBarNumber++, false, cursor, segEnd, curr.Numerator, curr.Denominator));
                    cursor = segEnd;
                }
            }
        }

        return spans;
    }

    private static (List<ChordMeasureSection> Sections, bool HasStructure) GroupMeasuresIntoSections(
        IReadOnlyList<ChordMeasure> measures,
        IReadOnlyList<StructureSegment> rawSections,
        bool isManualKey)
    {
        // 1) 清洗曲式段并对齐到最近小节起始索引
        var cleaned = rawSections
            .Where(s => s.EndMs > s.StartMs && !string.IsNullOrWhiteSpace(s.Label))
            .OrderBy(s => s.StartMs)
            .ToList();

        // 过滤仅覆盖空白/无和弦且极短的 silence 噪音段
        var barSectionLabels = new string[measures.Count];
        var barSectionStartFlags = new bool[measures.Count];
        var hasStructure = false;

        if (cleaned.Count > 0)
        {
            var snappedEvents = new List<(int BarIndex, string RawLabel)>();
            foreach (var seg in cleaned)
            {
                var normLabel = seg.Label.Trim().ToLowerInvariant();
                if (normLabel == "silence")
                {
                    // 若该 silence 段覆盖的小节全都是 N.C. 则跳过标头，避免在曲首/曲尾多出无意义“留白”段。
                    var firstIdx = SnapTimeToBarIndex(measures, seg.StartMs);
                    var lastIdx = SnapTimeToBarIndex(measures, Math.Max(seg.StartMs, seg.EndMs - 50));
                    var allNoChord = true;
                    for (var idx = firstIdx; idx <= lastIdx && idx < measures.Count; idx++)
                    {
                        if (measures[idx].Slots.Any(s => !s.IsNoChord))
                        {
                            allNoChord = false;
                            break;
                        }
                    }

                    if (allNoChord)
                    {
                        continue;
                    }
                }

                var barIdx = SnapTimeToBarIndex(measures, seg.StartMs);
                // 避免首小节是弱起(Bar 0)而前奏实际在 Bar 1 开始时把弱起单独拆成一段：
                // 若第一段落在 Bar 0 或 Bar 1，让弱起自然归属到第一段里。
                if (snappedEvents.Count == 0 && barIdx == 1 && measures[0].IsAnacrusis)
                {
                    barIdx = 0;
                }

                if (snappedEvents.Count > 0 && snappedEvents[^1].BarIndex == barIdx)
                {
                    // 两个极短段落落到同一小节时保留靠后者（更长/正式段）
                    snappedEvents[^1] = (barIdx, normLabel);
                }
                else if (snappedEvents.Count == 0 || !string.Equals(snappedEvents[^1].RawLabel, normLabel, StringComparison.Ordinal))
                {
                    snappedEvents.Add((barIdx, normLabel));
                }
            }

            if (snappedEvents.Count > 0)
            {
                hasStructure = true;
                for (var e = 0; e < snappedEvents.Count; e++)
                {
                    var startBar = snappedEvents[e].BarIndex;
                    var endBar = e + 1 < snappedEvents.Count ? snappedEvents[e + 1].BarIndex : measures.Count;
                    var lbl = snappedEvents[e].RawLabel;
                    if (startBar < measures.Count)
                    {
                        barSectionStartFlags[startBar] = true;
                        for (var b = startBar; b < endBar && b < measures.Count; b++)
                        {
                            barSectionLabels[b] = lbl;
                        }
                    }
                }

                // 若第 0 小节之前没有段落覆盖，沿用首段标签
                if (string.IsNullOrEmpty(barSectionLabels[0]))
                {
                    var firstLabel = snappedEvents[0].RawLabel;
                    for (var b = 0; b < measures.Count && string.IsNullOrEmpty(barSectionLabels[b]); b++)
                    {
                        barSectionLabels[b] = firstLabel;
                    }
                }
            }
        }

        // 2) 切分为最终段落列表：段落变更或自动调性转调时开启新段，保证首小节严格左对齐。
        var rawGroups = new List<(string RawLabel, ParsedKey? Key, bool IsModulation, ParsedKey? PrevKey, List<ChordMeasure> Measures)>();
        ParsedKey? lastKey = null;

        for (var i = 0; i < measures.Count; i++)
        {
            var m = measures[i];
            var secLabel = barSectionLabels[i] ?? string.Empty;
            var keyChanged = !isManualKey &&
                             m.Key is not null &&
                             lastKey is not null &&
                             !string.Equals(lastKey.CanonicalName, m.Key.CanonicalName, StringComparison.OrdinalIgnoreCase);

            var startNewGroup = rawGroups.Count == 0 || barSectionStartFlags[i] || keyChanged;
            if (startNewGroup)
            {
                rawGroups.Add((secLabel, m.Key, keyChanged, lastKey, [m]));
            }
            else
            {
                rawGroups[^1].Measures.Add(m);
            }

            if (m.Key is not null)
            {
                lastKey = m.Key;
            }
        }

        // 3) 统计各段落标签出现次数，重复段落自动编号（如“主歌 · Verse 1 / 2”、“副歌 · Chorus 1 / 2”）。
        var labelTotals = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var g in rawGroups)
        {
            if (string.IsNullOrEmpty(g.RawLabel))
            {
                continue;
            }

            labelTotals[g.RawLabel] = labelTotals.TryGetValue(g.RawLabel, out var c) ? c + 1 : 1;
        }

        var labelSeen = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var sections = new List<ChordMeasureSection>(rawGroups.Count);
        for (var i = 0; i < rawGroups.Count; i++)
        {
            var g = rawGroups[i];
            string displayLabel;
            if (!string.IsNullOrEmpty(g.RawLabel))
            {
                var baseLabel = FormatSectionLabel(g.RawLabel);
                var count = labelSeen.TryGetValue(g.RawLabel, out var seen) ? seen + 1 : 1;
                labelSeen[g.RawLabel] = count;
                displayLabel = labelTotals.GetValueOrDefault(g.RawLabel) > 1
                    ? $"{baseLabel} {count}"
                    : baseLabel;
            }
            else if (i == 0)
            {
                displayLabel = "全曲进行";
            }
            else if (g.IsModulation)
            {
                displayLabel = "转调段落";
            }
            else
            {
                displayLabel = $"段落 {i + 1}";
            }

            string? keyBadge = null;
            if (g.IsModulation && g.PrevKey is not null && g.Key is not null)
            {
                keyBadge = "↗ " + ChordKeyHelper.FormatModulationBadge(g.PrevKey, g.Key);
            }
            else if (i == 0 && g.Key is not null)
            {
                keyBadge = "Key " + ChordKeyHelper.FormatDisplayLabel(g.Key);
            }

            sections.Add(new ChordMeasureSection(
                SectionIndex: i,
                RawLabel: g.RawLabel,
                DisplayLabel: displayLabel,
                Key: g.Key,
                KeyBadgeText: keyBadge,
                IsModulation: g.IsModulation,
                Measures: g.Measures));
        }

        return (sections, hasStructure);
    }

    private static int SnapTimeToBarIndex(IReadOnlyList<ChordMeasure> measures, long timeMs)
    {
        if (measures.Count <= 1 || timeMs <= measures[0].StartMs)
        {
            return 0;
        }

        var bestIdx = 0;
        var bestDist = long.MaxValue;
        for (var i = 0; i < measures.Count; i++)
        {
            var dist = Math.Abs(measures[i].StartMs - timeMs);
            if (dist < bestDist)
            {
                bestDist = dist;
                bestIdx = i;
            }
            else if (measures[i].StartMs > timeMs)
            {
                break;
            }
        }

        return bestIdx;
    }

    private sealed record BarSpan(
        int BarNumber,
        bool IsAnacrusis,
        long StartMs,
        long EndMs,
        int BeatsPerBar,
        int BeatUnit);
}
