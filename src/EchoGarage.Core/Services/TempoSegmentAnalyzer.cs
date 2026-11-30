using EchoGarage.Core.Models;

namespace EchoGarage.Core.Services;

/// <summary>
/// 基于 Beat This! 亚帧拍点时间戳的纯 C# 分段 BPM 识别器：
/// <list type="number">
/// <item>按静音/无鼓空洞切分连续拍流，并在 <c>ln(BPM)</c> 空间执行 5 拍滑动中值滤波消除单拍漏拍与加花毛刺；</item>
/// <item>利用带自适应惩罚项的前缀和精确动态规划（分段常数拟合）检出真正速度跃变点（耗时 &lt; 1 ms）；</item>
/// <item>对每段原始拍间隔复用 KDE + 10% 截尾均值精算精确 BPM，合并过短过渡段与相近速度段（消除间奏伪变速）；</item>
/// <item>把同一方向、边界连续的长渐快 / 渐慢（渐变段落）聚合为一段，整段只计一次变速；</item>
/// <item>当检出段落数 &gt; <see cref="BpmFormatter.MaxDisplaySegments"/>（10）时，返回空明细并标记 <c>TooManyTempoChanges</c>。</item>
/// </list>
/// </summary>
public static class TempoSegmentAnalyzer
{
    private const double MinIoiSeconds = 0.20;         // 300 BPM
    private const double MaxIoiSeconds = 2.00;         // 30 BPM；大于此值视为无鼓空洞/休止
    private const int MinRunIntervals = 4;             // 连续拍流最少 4 间隔，过滤静音间奏中的孤立杂拍
    private const int MinSegmentBeats = 6;             // 动态规划单段最少间隔数
    private const double MinSegmentDurationSec = 6.0;  // 最终展示段落最短时长（秒）
    private const double MinSegmentConfidence = 0.40;  // 段内主速拍点一致率低于 40% 视为非稳定节拍过渡
    private const double MergeMinDeltaBpm = 3.0;       // 相邻段 BPM 绝对差小于 3.0 且相对差 < 3% 时合并
    private const double MergeMinRelDelta = 0.03;
    private const double EdgeSnapThresholdSec = 8.0;   // 首尾段落距离起止 <= 8s 时贴齐曲目边界
    private const double GapBridgeThresholdSec = 6.0;  // 相邻段间隙 <= 6s 时在中点无缝衔接
    private const int MaxDpBins = 600;                 // 超长曲目/DJ Mix 自动微装箱保持 O(B²) < 1 ms
    private const double BaseChangePenalty = 0.030;    // ln(BPM) 空间分段基础惩罚（显著压制 ±1.5% 正常抖动）

    // 渐变聚合：相邻 DP 段同向、边界连续且逐步变化适中时视为同一渐变段落，整段只计一次变速
    private const double GlideMaxStepRatio = 0.12;        // 相邻段代表速度的逐步变化上限，> 12% 视为跳变
    private const double GlideMaxBoundaryGapRatio = 0.025; // 相邻段边界拟合速度最大不连续度，> 2.5% 视为跳变
    private const double GlideMinSegmentDriftRatio = 0.015; // 参与聚合的单段内部同向漂移下限，恒速段不参与
    private const double GlideMinTotalRatio = 0.05;       // 聚合后整段起止变化下限，低于此值不视为渐变
    private const double GlideMinTrendR2 = 0.25;          // 单段线性趋势最低拟合度，排除随机抖动
    private const double MarkGradualMinRatio = 0.05;      // 未聚合单段内部漂移 >= 5% 时直接标记为渐变段落
    private const double MarkGradualMinR2 = 0.50;         // 直接标记渐变段落的最低线性拟合度

    public sealed record SegmentationResult(
        IReadOnlyList<BpmSegment> Segments,
        int DetectedSegmentCount,
        bool TooManyTempoChanges,
        bool IsVariableTempo);

    private readonly record struct BeatInterval(
        double StartSec,
        double EndSec,
        double Ioi,
        double LogBpm,
        int RunId);

    private sealed class MutableSegment
    {
        public double StartSec { get; set; }
        public double EndSec { get; set; }
        public List<double> Iois { get; } = [];
        public double Bpm { get; set; }
        public double Confidence { get; set; }
        public double DurationSec => Math.Max(0, EndSec - StartSec);

        /// <summary>渐变段落的段首实测 BPM（仅渐变聚合得到的段落有值）。</summary>
        public double? GlideStartBpm { get; set; }

        /// <summary>渐变段落的段尾实测 BPM（仅渐变聚合得到的段落有值）。</summary>
        public double? GlideEndBpm { get; set; }
    }

    public static SegmentationResult Analyze(
        IReadOnlyList<double> peakFrames,
        double totalDurationSeconds,
        double globalIqr,
        double globalInlierRatio)
    {
        if (peakFrames.Count < MinSegmentBeats * 2 + 1)
        {
            var fallbackVariable = globalIqr > 4.5 && globalInlierRatio < 0.55;
            return new SegmentationResult(
                Segments: [],
                DetectedSegmentCount: fallbackVariable ? BpmFormatter.MaxDisplaySegments + 1 : 1,
                TooManyTempoChanges: fallbackVariable,
                IsVariableTempo: fallbackVariable);
        }

        // 1. 提取连续拍间隔，并标记无鼓空洞（> 2 s）
        var rawRuns = BuildContiguousRuns(peakFrames);
        var observations = new List<BeatInterval>();
        var runId = 0;
        foreach (var run in rawRuns)
        {
            if (run.Count < MinRunIntervals)
            {
                continue;
            }

            foreach (var item in run)
            {
                observations.Add(item with { RunId = runId });
            }

            runId++;
        }

        if (observations.Count < MinSegmentBeats * 2)
        {
            var fallbackVariable = globalIqr > 4.5 && globalInlierRatio < 0.55;
            return new SegmentationResult(
                Segments: [],
                DetectedSegmentCount: fallbackVariable ? BpmFormatter.MaxDisplaySegments + 1 : 1,
                TooManyTempoChanges: fallbackVariable,
                IsVariableTempo: fallbackVariable);
        }

        // 2. 在各连续拍流内部做 5 拍滑动中值平滑，消除单拍漏拍/切分音尖峰
        var smoothLog = ApplyContiguousMedianFilter(observations, halfWindow: 2);

        // 3. 估算局域基线抖动方差，计算自适应惩罚项并执行前缀和精确动态规划分段
        var penalty = ComputeAdaptivePenalty(smoothLog, observations);
        var rawSplitBounds = RunPenalizedSegmentationDp(smoothLog, observations.Count, penalty);

        // 4. 将分段映射回原始 IOI 列表并用 KDE + 截尾均值精算每段 BPM
        var segments = new List<MutableSegment>(rawSplitBounds.Count - 1);
        for (var s = 0; s < rawSplitBounds.Count - 1; s++)
        {
            var lo = rawSplitBounds[s];
            var hi = rawSplitBounds[s + 1];
            if (hi <= lo)
            {
                continue;
            }

            var seg = new MutableSegment
            {
                StartSec = observations[lo].StartSec,
                EndSec = observations[hi - 1].EndSec
            };
            for (var i = lo; i < hi; i++)
            {
                seg.Iois.Add(observations[i].Ioi);
            }

            RecomputeSegmentStats(seg);
            if (BpmFormatter.IsValid(seg.Bpm))
            {
                segments.Add(seg);
            }
        }

        // 5. 合并过短过渡段（< 6 s 或 < 6 拍），消除无鼓间奏造成的伪切段
        MergeShortSegments(segments);

        // 5.1 渐变聚合：先于「相近速度段合并」执行，避免斜坡首尾的短段被相邻恒速段吞并而截短渐变范围；
        //     聚合出的渐变段在后续相近合并中保持独立（见 MergeSimilarAdjacentSegments）。
        segments = AggregateGradualRuns(segments);

        // 5.2 合并相邻速度接近的段落（同样的恒速段重复出现时只保留一段）
        MergeSimilarAdjacentSegments(segments);

        // 5.5 过滤非稳定节拍的噪声过渡段（段内一致率 < 40%，如无鼓独奏或切分过门）；
        // 若绝大多数段落都不稳定且总段数多，说明整曲属于自由拍/频繁变速。
        var unstableCount = segments.Count(s => s.Confidence < MinSegmentConfidence);
        if (unstableCount > 0 && segments.Count > 1)
        {
            var stable = segments.Where(s => s.Confidence >= MinSegmentConfidence).ToList();
            if (stable.Count >= 2)
            {
                segments = stable;
                MergeSimilarAdjacentSegments(segments);
            }
            else if (unstableCount >= 2)
            {
                return new SegmentationResult(
                    Segments: [],
                    DetectedSegmentCount: Math.Max(segments.Count, BpmFormatter.MaxDisplaySegments + 1),
                    TooManyTempoChanges: true,
                    IsVariableTempo: true);
            }
        }

        // 若单段但整体高度发散（极端连续自由拍/非阶梯混沌变速），标记为变速过多；
        // 整曲为一段连续渐变时同样标记为变速（但不属于变速过多）。
        if (segments.Count <= 1)
        {
            var chaoticRubato = globalIqr > 4.5 && globalInlierRatio < 0.55;
            var singleGradual = !chaoticRubato && segments.Count == 1 && IsGradualSegment(segments[0]);
            return new SegmentationResult(
                Segments: [],
                DetectedSegmentCount: chaoticRubato ? BpmFormatter.MaxDisplaySegments + 1 : 1,
                TooManyTempoChanges: chaoticRubato,
                IsVariableTempo: chaoticRubato || singleGradual);
        }

        // 6. 超过展示上限（> 10 段）时按要求隐藏段落明细并给出变速过多提示
        if (segments.Count > BpmFormatter.MaxDisplaySegments)
        {
            return new SegmentationResult(
                Segments: [],
                DetectedSegmentCount: segments.Count,
                TooManyTempoChanges: true,
                IsVariableTempo: true);
        }

        // 7. 规整边界时间戳与标记主段落
        var effectiveTotalDuration = Math.Max(totalDurationSeconds, segments[^1].EndSec);
        SnapSegmentBoundaries(segments, effectiveTotalDuration);

        var primaryIndex = 0;
        var bestScore = -1.0;
        for (var i = 0; i < segments.Count; i++)
        {
            // 按时长与拍数综合选取主段落
            var score = segments[i].DurationSec * (0.5 + 0.5 * segments[i].Confidence);
            if (score > bestScore)
            {
                bestScore = score;
                primaryIndex = i;
            }
        }

        var finalSegments = new List<BpmSegment>(segments.Count);
        for (var i = 0; i < segments.Count; i++)
        {
            var seg = segments[i];

            // 渐变聚合得到的段落直接沿用段首/段尾拟合速度；未被聚合的单段若内部存在
            // >= 5% 的单调漂移（如整曲连续渐变或跨越很长的过渡段），同样标记为渐变。
            var startBpm = seg.GlideStartBpm;
            var endBpm = seg.GlideEndBpm;
            if (startBpm is null || endBpm is null)
            {
                var trend = ComputeTrend(seg);
                if (trend.R2 >= MarkGradualMinR2 && Math.Abs(trend.Ratio) >= MarkGradualMinRatio)
                {
                    startBpm = trend.StartBpm;
                    endBpm = trend.EndBpm;
                }
                else
                {
                    startBpm = null;
                    endBpm = null;
                }
            }

            if (startBpm is { } sb && endBpm is { } eb &&
                BpmFormatter.IsValid(sb) && BpmFormatter.IsValid(eb) &&
                Math.Abs(eb - sb) >= 0.5)
            {
                startBpm = BpmFormatter.RoundForStorage(sb);
                endBpm = BpmFormatter.RoundForStorage(eb);
            }
            else
            {
                startBpm = null;
                endBpm = null;
            }

            finalSegments.Add(new BpmSegment(
                StartSeconds: Math.Round(Math.Max(0, seg.StartSec), 2),
                EndSeconds: Math.Round(Math.Min(effectiveTotalDuration, Math.Max(seg.StartSec, seg.EndSec)), 2),
                Bpm: BpmFormatter.RoundForStorage(seg.Bpm),
                Confidence: Math.Round(Math.Clamp(seg.Confidence, 0.0, 1.0), 3),
                IsPrimary: i == primaryIndex)
            {
                StartBpm = startBpm,
                EndBpm = endBpm
            });
        }

        return new SegmentationResult(
            Segments: finalSegments,
            DetectedSegmentCount: finalSegments.Count,
            TooManyTempoChanges: false,
            IsVariableTempo: true);
    }

    private static List<List<BeatInterval>> BuildContiguousRuns(IReadOnlyList<double> peakFrames)
    {
        var runs = new List<List<BeatInterval>>();
        var current = new List<BeatInterval>();

        for (var i = 1; i < peakFrames.Count; i++)
        {
            var t0 = peakFrames[i - 1] / BeatThisPostProcessor.FramesPerSecond;
            var t1 = peakFrames[i] / BeatThisPostProcessor.FramesPerSecond;
            var ioi = t1 - t0;

            if (ioi > MaxIoiSeconds)
            {
                if (current.Count > 0)
                {
                    runs.Add(current);
                    current = [];
                }

                continue;
            }

            if (ioi < MinIoiSeconds)
            {
                continue;
            }

            var bpm = 60.0 / ioi;
            current.Add(new BeatInterval(t0, t1, ioi, Math.Log(bpm), 0));
        }

        if (current.Count > 0)
        {
            runs.Add(current);
        }

        return runs;
    }

    private static double[] ApplyContiguousMedianFilter(List<BeatInterval> observations, int halfWindow)
    {
        var n = observations.Count;
        var result = new double[n];
        var scratch = new double[halfWindow * 2 + 1];

        for (var i = 0; i < n; i++)
        {
            var run = observations[i].RunId;
            var count = 0;
            var lo = Math.Max(0, i - halfWindow);
            var hi = Math.Min(n - 1, i + halfWindow);
            for (var j = lo; j <= hi; j++)
            {
                if (observations[j].RunId == run)
                {
                    scratch[count++] = observations[j].LogBpm;
                }
            }

            Array.Sort(scratch, 0, count);
            var mid = count / 2;
            result[i] = count % 2 == 1
                ? scratch[mid]
                : (scratch[mid - 1] + scratch[mid]) * 0.5;
        }

        return result;
    }

    /// <summary>
    /// 使用相邻一阶差分的 MAD 估算正常演奏微抖动方差，避免把轻微真人波动误切为多段，
    /// 同时限定上限防止真正的大幅度变速被淹没。
    /// </summary>
    private static double ComputeAdaptivePenalty(double[] smoothLog, List<BeatInterval> observations)
    {
        var diffs = new List<double>(smoothLog.Length);
        for (var i = 1; i < smoothLog.Length; i++)
        {
            if (observations[i].RunId == observations[i - 1].RunId)
            {
                diffs.Add(Math.Abs(smoothLog[i] - smoothLog[i - 1]));
            }
        }

        if (diffs.Count < 4)
        {
            return BaseChangePenalty;
        }

        diffs.Sort();
        var mad = diffs[diffs.Count / 2];
        // 对高斯噪声，一阶差分的 MAD / 0.6745 / sqrt(2) ≈ σ
        var sigma = Math.Clamp(mad / (0.6745 * Math.Sqrt(2.0)), 0.004, 0.025);
        var variance = sigma * sigma;
        var adaptive = 14.0 * variance * Math.Log(Math.Max(16, smoothLog.Length));
        return Math.Max(BaseChangePenalty, adaptive);
    }

    /// <summary>
    /// 基于前缀和的精确分段常数动态规划（超过 600 拍时微装箱保证 O(B²) 恒定亚毫秒）。
    /// 返回在原始 <c>observations</c> 坐标系中的分段边界列表 <c>[0, b1, ..., n]</c>。
    /// </summary>
    private static List<int> RunPenalizedSegmentationDp(double[] smoothLog, int n, double penalty)
    {
        var binSize = n > MaxDpBins ? (int)Math.Ceiling(n / (double)MaxDpBins) : 1;
        var binCount = (int)Math.Ceiling(n / (double)binSize);
        var minBins = Math.Max(1, (int)Math.Ceiling(MinSegmentBeats / (double)binSize));

        // 构造每箱均值与权重，并用加权前缀和在 O(1) 计算任意区间 SSE
        var prefixW = new double[binCount + 1];
        var prefixSum = new double[binCount + 1];
        var prefixSq = new double[binCount + 1];

        for (var b = 0; b < binCount; b++)
        {
            var lo = b * binSize;
            var hi = Math.Min(n, lo + binSize);
            double w = hi - lo;
            double s = 0;
            double sq = 0;
            for (var i = lo; i < hi; i++)
            {
                var v = smoothLog[i];
                s += v;
                sq += v * v;
            }

            prefixW[b + 1] = prefixW[b] + w;
            prefixSum[b + 1] = prefixSum[b] + s;
            prefixSq[b + 1] = prefixSq[b] + sq;
        }

        double SegmentSse(int bStart, int bEnd)
        {
            var w = prefixW[bEnd] - prefixW[bStart];
            if (w <= 0)
            {
                return 0;
            }

            var s = prefixSum[bEnd] - prefixSum[bStart];
            var sq = prefixSq[bEnd] - prefixSq[bStart];
            return Math.Max(0.0, sq - (s * s) / w);
        }

        var dp = new double[binCount + 1];
        var prev = new int[binCount + 1];
        Array.Fill(dp, double.PositiveInfinity);
        dp[0] = -penalty; // 第一段不计切分惩罚

        for (var r = minBins; r <= binCount; r++)
        {
            // 候选 1：从 0 直接作为一个整体段
            var bestCost = SegmentSse(0, r);
            var bestSplit = 0;

            // 候选 2：从任意合法左边界 l >= minBins 切分
            var maxL = r - minBins;
            for (var l = minBins; l <= maxL; l++)
            {
                var candidate = dp[l] + SegmentSse(l, r) + penalty;
                if (candidate < bestCost)
                {
                    bestCost = candidate;
                    bestSplit = l;
                }
            }

            dp[r] = bestCost;
            prev[r] = bestSplit;
        }

        var binBounds = new List<int> { binCount };
        var cursor = binCount;
        while (cursor > 0)
        {
            cursor = prev[cursor];
            binBounds.Add(cursor);
        }

        binBounds.Reverse();

        var obsBounds = new List<int>(binBounds.Count);
        foreach (var b in binBounds)
        {
            obsBounds.Add(Math.Min(n, b * binSize));
        }

        return obsBounds;
    }

    private static void RecomputeSegmentStats(MutableSegment segment)
    {
        if (segment.Iois.Count == 0)
        {
            segment.Bpm = 0;
            segment.Confidence = 0;
            return;
        }

        var (bpm, inlierRatio, _, _) = BeatThisPostProcessor.EstimateFromIois(segment.Iois);
        segment.Bpm = bpm;
        segment.Confidence = Math.Clamp(inlierRatio, 0.0, 1.0);
    }

    private static void MergeShortSegments(List<MutableSegment> segments)
    {
        var changed = true;
        while (changed && segments.Count > 1)
        {
            changed = false;
            for (var i = 0; i < segments.Count; i++)
            {
                if (segments[i].DurationSec >= MinSegmentDurationSec &&
                    segments[i].Iois.Count >= MinSegmentBeats)
                {
                    continue;
                }

                // 选择相邻段中 BPM 更接近的一侧并入
                int targetIndex;
                if (i == 0)
                {
                    targetIndex = 1;
                }
                else if (i == segments.Count - 1)
                {
                    targetIndex = i - 1;
                }
                else
                {
                    var leftDiff = Math.Abs(segments[i].Bpm - segments[i - 1].Bpm);
                    var rightDiff = Math.Abs(segments[i].Bpm - segments[i + 1].Bpm);
                    targetIndex = leftDiff <= rightDiff ? i - 1 : i + 1;
                }

                MergePair(segments, Math.Min(i, targetIndex), Math.Max(i, targetIndex));
                changed = true;
                break;
            }
        }
    }

    private static void MergeSimilarAdjacentSegments(List<MutableSegment> segments)
    {
        var changed = true;
        while (changed && segments.Count > 1)
        {
            changed = false;
            for (var i = 0; i < segments.Count - 1; i++)
            {
                // 渐变段与其相邻段不做速度合并：整段斜坡的起止范围不能被相邻恒速段改写
                if (segments[i].GlideStartBpm is not null || segments[i + 1].GlideStartBpm is not null)
                {
                    continue;
                }

                var a = segments[i].Bpm;
                var b = segments[i + 1].Bpm;
                var minBpm = Math.Min(a, b);
                var absDiff = Math.Abs(a - b);
                var relDiff = minBpm > 0 ? absDiff / minBpm : 0;

                if (absDiff < MergeMinDeltaBpm || relDiff < MergeMinRelDelta)
                {
                    MergePair(segments, i, i + 1);
                    changed = true;
                    break;
                }
            }
        }
    }

    /// <summary>段内对数速度相对拍序号的线性趋势，用于识别渐变段落与判断相邻段边界是否连续。</summary>
    private readonly record struct SegmentTrend(double StartBpm, double EndBpm, double R2)
    {
        /// <summary>段首到段尾的相对变化（0.12 表示 +12%）。</summary>
        public double Ratio => StartBpm > 1e-6 ? EndBpm / StartBpm - 1.0 : 0.0;
    }

    /// <summary>
    /// 在 <c>ln(BPM)</c> 空间对段内拍间隔做最小二乘线性拟合：
    /// 拟合的起止值用于判断段间速度是否连续，R² 用于区分真实渐进与随机抖动。
    /// </summary>
    private static SegmentTrend ComputeTrend(MutableSegment segment)
    {
        var iois = segment.Iois;
        var n = iois.Count;
        if (n < 4)
        {
            return new SegmentTrend(segment.Bpm, segment.Bpm, 0);
        }

        double sumX = 0, sumY = 0, sumXX = 0, sumXY = 0;
        var logs = new double[n];
        for (var i = 0; i < n; i++)
        {
            var y = Math.Log(60.0 / iois[i]);
            logs[i] = y;
            sumX += i;
            sumY += y;
            sumXX += (double)i * i;
            sumXY += i * y;
        }

        var denominator = n * sumXX - sumX * sumX;
        if (Math.Abs(denominator) < 1e-9)
        {
            return new SegmentTrend(segment.Bpm, segment.Bpm, 0);
        }

        var slope = (n * sumXY - sumX * sumY) / denominator;
        var intercept = (sumY - slope * sumX) / n;
        var mean = sumY / n;
        var totalVariance = 0.0;
        var residualVariance = 0.0;
        for (var i = 0; i < n; i++)
        {
            var predicted = intercept + slope * i;
            var residual = logs[i] - predicted;
            var deviation = logs[i] - mean;
            residualVariance += residual * residual;
            totalVariance += deviation * deviation;
        }

        var r2 = totalVariance > 1e-12 ? Math.Clamp(1.0 - residualVariance / totalVariance, 0.0, 1.0) : 0.0;
        return new SegmentTrend(Math.Exp(intercept), Math.Exp(intercept + slope * (n - 1)), r2);
    }

    /// <summary>段内是否存在足够显著的单调漂移（用于把未参与聚合的单段标记为渐变段落）。</summary>
    private static bool IsGradualSegment(MutableSegment segment)
    {
        var trend = ComputeTrend(segment);
        return trend.R2 >= MarkGradualMinR2 && Math.Abs(trend.Ratio) >= MarkGradualMinRatio;
    }

    private static bool CanGlideTogether(
        MutableSegment left,
        SegmentTrend leftTrend,
        MutableSegment right,
        SegmentTrend rightTrend)
    {
        // 1) 相邻两段都必须在同一方向上持续漂移；恒速段不参与聚合，
        //    避免把「恒速段 + 渐变段」整段吞成一个渐变段。
        var leftDrift = leftTrend.EndBpm - leftTrend.StartBpm;
        var rightDrift = rightTrend.EndBpm - rightTrend.StartBpm;
        var direction = Math.Sign(leftDrift);
        if (direction == 0 || Math.Sign(rightDrift) != direction)
        {
            return false;
        }

        var minDrift = Math.Min(leftTrend.StartBpm, rightTrend.StartBpm) * GlideMinSegmentDriftRatio;
        if (Math.Abs(leftDrift) < minDrift || Math.Abs(rightDrift) < minDrift)
        {
            return false;
        }

        if (leftTrend.R2 < GlideMinTrendR2 || rightTrend.R2 < GlideMinTrendR2)
        {
            return false;
        }

        // 2) 边界连续：左段拟合终点与右段拟合起点几乎相同。真实跳变在这里会出现
        //    与步进幅度同量级的不连续，因此能可靠区分「跳变」与「渐变」。
        var boundaryBase = Math.Max(1.0, Math.Min(leftTrend.EndBpm, rightTrend.StartBpm));
        if (Math.Abs(rightTrend.StartBpm - leftTrend.EndBpm) / boundaryBase > GlideMaxBoundaryGapRatio)
        {
            return false;
        }

        // 3) 段间代表速度的同向变化不能过大，否则应视为两次独立跳变而非一段渐变。
        var stepBase = Math.Max(1.0, Math.Min(left.Bpm, right.Bpm));
        var stepRatio = (right.Bpm - left.Bpm) / stepBase;
        return Math.Sign(stepRatio) == direction && Math.Abs(stepRatio) <= GlideMaxStepRatio;
    }

    /// <summary>
    /// 渐变聚合：扫描相邻段落，把「同向漂移 + 边界连续 + 逐步变化适中」的连续段合并成一个渐变段落。
    /// 合并后的段落整段只计一次变速，起止速度取首段拟合起点与末段拟合终点。
    /// </summary>
    private static List<MutableSegment> AggregateGradualRuns(List<MutableSegment> segments)
    {
        if (segments.Count < 2)
        {
            return segments;
        }

        var trends = new SegmentTrend[segments.Count];
        for (var i = 0; i < segments.Count; i++)
        {
            trends[i] = ComputeTrend(segments[i]);
        }

        var result = new List<MutableSegment>(segments.Count);
        var index = 0;
        while (index < segments.Count)
        {
            var runEnd = index;
            while (runEnd + 1 < segments.Count &&
                   CanGlideTogether(segments[runEnd], trends[runEnd], segments[runEnd + 1], trends[runEnd + 1]))
            {
                runEnd++;
            }

            if (runEnd > index)
            {
                var totalRatio = segments[runEnd].Bpm > 1e-6
                    ? segments[runEnd].Bpm / segments[index].Bpm - 1.0
                    : 0.0;
                if (Math.Abs(totalRatio) >= GlideMinTotalRatio)
                {
                    result.Add(MergeGlideRun(segments, index, runEnd, trends[index].StartBpm, trends[runEnd].EndBpm));
                    index = runEnd + 1;
                    continue;
                }
            }

            result.Add(segments[index]);
            index++;
        }

        return result;
    }

    private static MutableSegment MergeGlideRun(
        IReadOnlyList<MutableSegment> segments,
        int startIndex,
        int endIndex,
        double startBpm,
        double endBpm)
    {
        var merged = new MutableSegment
        {
            StartSec = segments[startIndex].StartSec,
            EndSec = segments[endIndex].EndSec,
            GlideStartBpm = startBpm,
            GlideEndBpm = endBpm
        };

        double weightSum = 0;
        double bpmSum = 0;
        double confidenceSum = 0;
        for (var i = startIndex; i <= endIndex; i++)
        {
            var seg = segments[i];
            var weight = Math.Max(1, seg.Iois.Count);
            weightSum += weight;
            bpmSum += seg.Bpm * weight;
            confidenceSum += seg.Confidence * weight;
            merged.Iois.AddRange(seg.Iois);
        }

        // 渐变段落的代表速度取各子段按拍数加权平均：斜坡上的 KDE 主峰没有物理意义，也压不出稳定 BPM。
        merged.Bpm = weightSum > 0 ? bpmSum / weightSum : 0;
        merged.Confidence = weightSum > 0 ? confidenceSum / weightSum : 0;
        return merged;
    }

    private static void MergePair(List<MutableSegment> segments, int leftIndex, int rightIndex)
    {
        var left = segments[leftIndex];
        var right = segments[rightIndex];
        left.StartSec = Math.Min(left.StartSec, right.StartSec);
        left.EndSec = Math.Max(left.EndSec, right.EndSec);
        left.Iois.AddRange(right.Iois);
        RecomputeSegmentStats(left);
        // 合并改变了段落语义，原渐变起止范围不再成立
        left.GlideStartBpm = null;
        left.GlideEndBpm = null;
        segments.RemoveAt(rightIndex);
    }

    private static void SnapSegmentBoundaries(List<MutableSegment> segments, double totalDurationSeconds)
    {
        if (segments.Count == 0)
        {
            return;
        }

        // 首尾贴齐：仅在离曲目起止 <= 8s 时贴齐，超过 8s 的真实长静音前奏/尾奏保留空段
        if (segments[0].StartSec <= EdgeSnapThresholdSec)
        {
            segments[0].StartSec = 0;
        }

        if (totalDurationSeconds - segments[^1].EndSec <= EdgeSnapThresholdSec)
        {
            segments[^1].EndSec = totalDurationSeconds;
        }

        // 连续相邻段在中点无缝衔接；超过 6s 的长无鼓间奏保留在进度条中作为中性空档
        for (var i = 0; i < segments.Count - 1; i++)
        {
            var gap = segments[i + 1].StartSec - segments[i].EndSec;
            if (gap is >= -0.5 and <= GapBridgeThresholdSec)
            {
                var mid = (segments[i].EndSec + segments[i + 1].StartSec) * 0.5;
                segments[i].EndSec = mid;
                segments[i + 1].StartSec = mid;
            }
        }
    }
}
