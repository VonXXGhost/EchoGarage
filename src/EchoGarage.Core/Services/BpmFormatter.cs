using System.Globalization;
using EchoGarage.Core.Models;

namespace EchoGarage.Core.Services;

/// <summary>BPM 数值校验、格式化、倍频换算与模型下载指引常量（ADR-034）。</summary>
public static class BpmFormatter
{
    public const double MinBpm = 20.0;
    public const double MaxBpm = 300.0;

    /// <summary>变速曲目分段展示的最大有效变速段落数（10 段）；超过此数量时隐藏分段明细并提示变速过多。</summary>
    public const int MaxDisplaySegments = 10;

    /// <summary>段落明细列表（含不计入变速的规则半速提示段）允许持久化与渲染的最大物理条目数。</summary>
    public const int MaxDisplayDetailSegments = 30;

    public const string Small0FileName = "beat_this_small0.onnx";
    public const string Final0FileName = "beat_this_final0.onnx";

    /// <summary>社区 MIT ONNX 导出仓库（nilsbc/beat-this-onnx，含 small0 与 final0 及 SHA256SUMS）。</summary>
    public const string ModelRepoUrl = "https://huggingface.co/nilsbc/beat-this-onnx";
    public const string Final0DownloadUrl = "https://huggingface.co/nilsbc/beat-this-onnx/resolve/main/beat_this_final0.onnx";
    public const string UpstreamRepoUrl = "https://github.com/CPJKU/beat_this";
    public const string Final0ExpectedSha256 = "a7e2c68b27f9db6a73416017f784ea8551a01373f4955a98db018827760c4a14";

    public static bool IsValid(double value) =>
        double.IsFinite(value) && value >= MinBpm && value <= MaxBpm;

    /// <summary>解析用户或文件标签中的 BPM 文本；支持整数与小数，允许尾部带 "BPM" 后缀。</summary>
    public static bool TryParse(string? text, out double bpm)
    {
        bpm = 0;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var trimmed = text.Trim();
        if (trimmed.EndsWith("BPM", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[..^3].Trim();
        }

        if (!double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) &&
            !double.TryParse(trimmed, NumberStyles.Float, CultureInfo.CurrentCulture, out parsed))
        {
            return false;
        }

        if (!IsValid(parsed))
        {
            return false;
        }

        bpm = RoundForStorage(parsed);
        return true;
    }

    public static double RoundForStorage(double bpm) =>
        Math.Round(bpm, 2, MidpointRounding.AwayFromZero);

    public static double RoundForDisplay(double bpm, int decimalPlaces = 1) =>
        decimalPlaces <= 0
            ? Math.Round(bpm, 0, MidpointRounding.AwayFromZero)
            : Math.Round(bpm, 1, MidpointRounding.AwayFromZero);

    /// <summary>「正在播放」页显示文本：默认 1 位小数（如 "128.0" / "127.5"），缺失返回 "—"。</summary>
    public static string FormatDisplay(double? bpm, int decimalPlaces = 1, string emptyText = "—")
    {
        if (bpm is not { } value || !IsValid(value))
        {
            return emptyText;
        }

        var rounded = RoundForDisplay(value, decimalPlaces);
        return decimalPlaces <= 0
            ? rounded.ToString("0", CultureInfo.InvariantCulture)
            : rounded.ToString("0.0", CultureInfo.InvariantCulture);
    }

    /// <summary>输入框回填文本：1 位小数但整数省略多余尾零（如 128.0 → "128.0" 或 "128"）。</summary>
    public static string FormatInput(double? bpm, int decimalPlaces = 1)
    {
        if (bpm is not { } value || !IsValid(value))
        {
            return string.Empty;
        }

        return FormatDisplay(value, decimalPlaces, string.Empty);
    }

    /// <summary>
    /// 写入文本类文件标签（Xiph BPM / ID3v2 TBPM / ASF）的格式化规则：
    /// 整拍写整数（如 "128"）兼顾最大兼容性，非整拍保留 1 位小数（如 "128.5"）；
    /// <paramref name="roundToInteger"/> 为 true 时统一四舍五入取整。
    /// </summary>
    public static string FormatTagText(double bpm, bool roundToInteger = false)
    {
        if (!IsValid(bpm))
        {
            return string.Empty;
        }

        if (roundToInteger)
        {
            return Math.Round(bpm, 0, MidpointRounding.AwayFromZero).ToString("0", CultureInfo.InvariantCulture);
        }

        var rounded = Math.Round(bpm, 1, MidpointRounding.AwayFromZero);
        return Math.Abs(rounded - Math.Round(rounded)) < 0.001
            ? Math.Round(rounded).ToString("0", CultureInfo.InvariantCulture)
            : rounded.ToString("0.0", CultureInfo.InvariantCulture);
    }

    /// <summary>M4A / MP4 / M4B 的 Apple <c>tmpo</c> atom 按规范仅支持 16-bit 无符号整数。</summary>
    public static bool RequiresIntegerTag(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        var ext = Path.GetExtension(path);
        return ext.Equals(".m4a", StringComparison.OrdinalIgnoreCase)
               || ext.Equals(".mp4", StringComparison.OrdinalIgnoreCase)
               || ext.Equals(".m4b", StringComparison.OrdinalIgnoreCase);
    }

    public static uint ToIntegerTag(double bpm) =>
        (uint)Math.Clamp(Math.Round(bpm, 0, MidpointRounding.AwayFromZero), 1, ushort.MaxValue);

    public static bool TryHalve(double bpm, out double halved)
    {
        var candidate = RoundForDisplay(bpm / 2.0, 1);
        if (IsValid(candidate))
        {
            halved = candidate;
            return true;
        }

        halved = bpm;
        return false;
    }

    public static bool TryDouble(double bpm, out double doubled)
    {
        var candidate = RoundForDisplay(bpm * 2.0, 1);
        if (IsValid(candidate))
        {
            doubled = candidate;
            return true;
        }

        doubled = bpm;
        return false;
    }

    public static bool TryRoundMainBpm(double bpm, out double rounded)
    {
        if (!IsValid(bpm))
        {
            rounded = bpm;
            return false;
        }

        var normalized = RoundForStorage(bpm);
        var scaledHundredths = (int)Math.Round(normalized * 100.0, MidpointRounding.AwayFromZero);
        var whole = scaledHundredths / 100;
        var fracHundredths = scaledHundredths % 100;
        double candidate = fracHundredths switch
        {
            <= 40 => whole,
            >= 60 => whole + 1,
            _ => normalized
        };

        if (IsValid(candidate))
        {
            rounded = candidate;
            return true;
        }

        rounded = bpm;
        return false;
    }

    public static string FormatSourceBadge(BpmSource source) => source switch
    {
        BpmSource.CachedMeasured => "缓存",
        BpmSource.CachedManual => "已修正",
        _ => string.Empty
    };

    public static string FormatConfidenceLabel(double? confidence) => confidence switch
    {
        null => string.Empty,
        >= 0.80 => "高",
        >= 0.55 => "中",
        _ => "低"
    };

    /// <summary>
    /// 段落 BPM 展示文本：渐变段落显示起止范围（如 <c>120.0 → 140.0</c>），恒速段落显示单值。
    /// </summary>
    public static string FormatSegmentBpm(BpmSegment segment, int decimalPlaces = 1)
    {
        if (segment.StartBpm is { } start && segment.EndBpm is { } end &&
            IsValid(start) && IsValid(end) && Math.Abs(end - start) >= 0.5)
        {
            return $"{FormatDisplay(start, decimalPlaces)} → {FormatDisplay(end, decimalPlaces)}";
        }

        return FormatDisplay(segment.Bpm, decimalPlaces);
    }

    /// <summary>格式化段落时间点（MM:SS，超过 1 小时自动切换 H:MM:SS）。</summary>
    public static string FormatTimestamp(double seconds)
    {
        if (!double.IsFinite(seconds) || seconds < 0)
        {
            seconds = 0;
        }

        var totalSeconds = (int)Math.Round(seconds, MidpointRounding.AwayFromZero);
        var ts = TimeSpan.FromSeconds(totalSeconds);
        return ts.TotalHours >= 1.0
            ? $"{(int)ts.TotalHours}:{ts.Minutes:D2}:{ts.Seconds:D2}"
            : $"{ts.Minutes:D2}:{ts.Seconds:D2}";
    }

    /// <summary>格式化段落时间范围，例如 <c>00:00 – 00:48</c>。</summary>
    public static string FormatTimeRange(double startSeconds, double endSeconds) =>
        $"{FormatTimestamp(startSeconds)} – {FormatTimestamp(Math.Max(startSeconds, endSeconds))}";

    /// <summary>判断两个速度是否可视作同一恒定速度（绝对差 &lt; 3.0 BPM 或相对差 &lt; 3%）。</summary>
    public static bool AreTemposSimilar(double bpmA, double bpmB)
    {
        if (!IsValid(bpmA) || !IsValid(bpmB))
        {
            return false;
        }

        var absDiff = Math.Abs(bpmA - bpmB);
        var minBpm = Math.Min(bpmA, bpmB);
        return absDiff < 3.0 || (minBpm > 0 && absDiff / minBpm < 0.03);
    }

    /// <summary>流行音乐常见主 BPM 优先区间下限（100 BPM）。</summary>
    public const double PreferredMainBpmMin = 100.0;

    /// <summary>流行音乐常见主 BPM 优先区间上限（200 BPM）。</summary>
    public const double PreferredMainBpmMax = 200.0;

    /// <summary>判断某 BPM 是否落在常见流行主速优选区间（100–200 BPM，含边界）。</summary>
    public static bool IsInPreferredMainBpmRange(double bpm) =>
        IsValid(bpm) && bpm >= PreferredMainBpmMin && bpm <= PreferredMainBpmMax;

    /// <summary>
    /// 判断某段落 BPM 是否为参考主 BPM 的规则半速（翻倍后与主 BPM 相差 &lt; 3.0 BPM 或 &lt; 3%，
    /// 与同速合并容差保持一致）。
    /// </summary>
    public static bool IsRegularHalfTime(double segmentBpm, double primaryBpm)
    {
        if (!IsValid(segmentBpm) || !IsValid(primaryBpm))
        {
            return false;
        }

        var doubled = segmentBpm * 2.0;
        var absDiff = Math.Abs(doubled - primaryBpm);
        var minBpm = Math.Min(doubled, primaryBpm);
        return absDiff < 3.0 || (minBpm > 0 && absDiff / minBpm < 0.03);
    }

    /// <summary>
    /// 判断某段落 BPM 是否为参考主 BPM 的规则倍速（折半后与主 BPM 在同速容差内，与 <see cref="IsRegularHalfTime"/> 严格对称）。
    /// </summary>
    public static bool IsRegularDoubleTime(double segmentBpm, double primaryBpm) =>
        IsRegularHalfTime(primaryBpm, segmentBpm);

    /// <summary>判断该段落与主段落是否存在明显的半速 / 倍速关系。</summary>
    public static string FormatRelativeTempoRelation(double segmentBpm, double primaryBpm)
    {
        if (!IsValid(segmentBpm) || !IsValid(primaryBpm))
        {
            return string.Empty;
        }

        if (IsRegularHalfTime(segmentBpm, primaryBpm))
        {
            return "半速";
        }

        if (IsRegularDoubleTime(segmentBpm, primaryBpm))
        {
            return "倍速";
        }

        return string.Empty;
    }

    /// <summary>汇总规则半速 / 倍速段数文案（如 <c>"1 段半速"</c>、<c>"2 段倍速"</c> 或 <c>"1 段半速、1 段倍速"</c>）。</summary>
    public static string FormatOctaveVariantSummary(int halfTimeCount, int doubleTimeCount) =>
        (halfTimeCount, doubleTimeCount) switch
        {
            (> 0, > 0) => $"{halfTimeCount} 段半速、{doubleTimeCount} 段倍速",
            (> 0, 0) => $"{halfTimeCount} 段半速",
            (0, > 0) => $"{doubleTimeCount} 段倍速",
            _ => string.Empty
        };
}
