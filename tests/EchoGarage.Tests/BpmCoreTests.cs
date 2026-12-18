using EchoGarage.Core.Models;
using EchoGarage.Core.Services;

namespace EchoGarage.Tests;

public sealed class BpmCoreTests
{
    // =====================================================================
    // BpmFormatter & BpmSettings
    // =====================================================================

    [Theory]
    [InlineData("128", 128.0)]
    [InlineData("128.5", 128.5)]
    [InlineData("  92.45 BPM ", 92.45)]
    [InlineData("20", 20.0)]
    [InlineData("300.0", 300.0)]
    public void BpmFormatter_TryParse_AcceptsValidNumbers(string input, double expected)
    {
        Assert.True(BpmFormatter.TryParse(input, out var parsed));
        Assert.Equal(expected, parsed, precision: 2);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("abc")]
    [InlineData("0")]
    [InlineData("19.9")]
    [InlineData("300.1")]
    [InlineData("-120")]
    public void BpmFormatter_TryParse_RejectsOutOfRangeOrInvalid(string? input)
    {
        Assert.False(BpmFormatter.TryParse(input, out _));
    }

    [Fact]
    public void BpmFormatter_FormatDisplay_RespectsDecimalPlaces()
    {
        Assert.Equal("128.0", BpmFormatter.FormatDisplay(128.0, decimalPlaces: 1));
        Assert.Equal("127.5", BpmFormatter.FormatDisplay(127.54, decimalPlaces: 1));
        Assert.Equal("128", BpmFormatter.FormatDisplay(127.54, decimalPlaces: 0));
        Assert.Equal("—", BpmFormatter.FormatDisplay(null, decimalPlaces: 1));
    }

    [Fact]
    public void BpmFormatter_FormatTagText_WritesCleanIntegerOrOneDecimal()
    {
        Assert.Equal("128", BpmFormatter.FormatTagText(128.0));
        Assert.Equal("128.5", BpmFormatter.FormatTagText(128.5));
        Assert.Equal("129", BpmFormatter.FormatTagText(128.5, roundToInteger: true));
    }

    [Fact]
    public void BpmFormatter_HalveAndDouble_StayWithinBounds()
    {
        Assert.True(BpmFormatter.TryHalve(140.0, out var halved));
        Assert.Equal(70.0, halved, precision: 1);

        Assert.False(BpmFormatter.TryHalve(30.0, out _)); // 15 < 20

        Assert.True(BpmFormatter.TryDouble(92.5, out var doubled));
        Assert.Equal(185.0, doubled, precision: 1);

        Assert.False(BpmFormatter.TryDouble(160.0, out _)); // 320 > 300
    }

    [Theory]
    [InlineData(128.0, 128.0)]
    [InlineData(128.1, 128.0)]
    [InlineData(128.2, 128.0)]
    [InlineData(128.3, 128.0)]
    [InlineData(128.4, 128.0)]
    [InlineData(128.41, 128.41)]
    [InlineData(128.44, 128.44)]
    [InlineData(128.49, 128.49)]
    [InlineData(128.5, 128.5)]
    [InlineData(128.51, 128.51)]
    [InlineData(128.59, 128.59)]
    [InlineData(128.6, 129.0)]
    [InlineData(128.7, 129.0)]
    [InlineData(128.8, 129.0)]
    [InlineData(128.9, 129.0)]
    [InlineData(128.99, 129.0)]
    [InlineData(20.0, 20.0)]
    [InlineData(20.4, 20.0)]
    [InlineData(20.41, 20.41)]
    [InlineData(20.5, 20.5)]
    [InlineData(20.59, 20.59)]
    [InlineData(20.6, 21.0)]
    [InlineData(299.4, 299.0)]
    [InlineData(299.41, 299.41)]
    [InlineData(299.5, 299.5)]
    [InlineData(299.59, 299.59)]
    [InlineData(299.6, 300.0)]
    [InlineData(300.0, 300.0)]
    public void BpmFormatter_TryRoundMainBpm_AppliesCustomRule(double input, double expected)
    {
        Assert.True(BpmFormatter.TryRoundMainBpm(input, out var rounded));
        Assert.Equal(expected, rounded, precision: 2);
    }

    [Theory]
    [InlineData(19.9)]
    [InlineData(300.1)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void BpmFormatter_TryRoundMainBpm_RejectsInvalidValues(double input)
    {
        Assert.False(BpmFormatter.TryRoundMainBpm(input, out var rounded));
        if (double.IsNaN(input))
        {
            Assert.True(double.IsNaN(rounded));
        }
        else
        {
            Assert.Equal(input, rounded);
        }
    }

    [Theory]
    [InlineData("track.m4a", true)]
    [InlineData("track.MP4", true)]
    [InlineData("track.m4b", true)]
    [InlineData("track.flac", false)]
    [InlineData("track.mp3", false)]
    [InlineData("track.wav", false)]
    public void BpmFormatter_RequiresIntegerTag_MatchesAppleContainers(string path, bool expected)
    {
        Assert.Equal(expected, BpmFormatter.RequiresIntegerTag(path));
    }

    [Fact]
    public void BpmSettings_Normalize_ClampsInvalidValues()
    {
        var settings = BpmSettings.Normalize(new BpmSettings
        {
            PreferredModel = (BpmModelKind)99,
            DecimalPlaces = 5,
            IdleUnloadSeconds = 999
        });

        Assert.Equal(BpmModelKind.Small0, settings.PreferredModel);
        Assert.Equal(1, settings.DecimalPlaces);
        Assert.Equal(300, settings.IdleUnloadSeconds);

        var immediate = BpmSettings.Normalize(new BpmSettings
        {
            DecimalPlaces = -2,
            IdleUnloadSeconds = -5
        });
        Assert.Equal(0, immediate.DecimalPlaces);
        Assert.Equal(0, immediate.IdleUnloadSeconds);
    }

    // =====================================================================
    // MelSpectrogramMath
    // =====================================================================

    [Fact]
    public void MelSpectrogramMath_SlaneyConversion_RoundTripsAcrossRange()
    {
        double[] freqs = [30.0, 200.0, 999.0, 1000.0, 2500.0, 6400.0, 11000.0];
        foreach (var hz in freqs)
        {
            var mel = MelSpectrogramMath.HzToMelSlaney(hz);
            var back = MelSpectrogramMath.MelToHzSlaney(mel);
            Assert.InRange(Math.Abs(back - hz), 0.0, 1e-6);
        }
    }

    [Fact]
    public void MelSpectrogramMath_ReflectIndex_MatchesPyTorchReflectSemantics()
    {
        // length = 5 -> indices [0, 1, 2, 3, 4]
        // left reflect: -1 -> 1, -2 -> 2, -4 -> 4
        // right reflect: 5 -> 3, 6 -> 2, 8 -> 0
        Assert.Equal(1, MelSpectrogramMath.ReflectIndex(-1, 5));
        Assert.Equal(2, MelSpectrogramMath.ReflectIndex(-2, 5));
        Assert.Equal(4, MelSpectrogramMath.ReflectIndex(-4, 5));
        Assert.Equal(3, MelSpectrogramMath.ReflectIndex(5, 5));
        Assert.Equal(2, MelSpectrogramMath.ReflectIndex(6, 5));
        Assert.Equal(0, MelSpectrogramMath.ReflectIndex(8, 5));
    }

    [Fact]
    public void MelSpectrogramMath_Compute_ProducesExpectedShapeAndEnergyPeak()
    {
        // 2 seconds of 1000 Hz sine at 22,050 Hz
        const int sampleCount = MelSpectrogramMath.SampleRate * 2;
        var samples = new float[sampleCount];
        for (var i = 0; i < sampleCount; i++)
        {
            samples[i] = MathF.Sin(2f * MathF.PI * 1000f * i / MelSpectrogramMath.SampleRate);
        }

        var (mel, frames) = MelSpectrogramMath.Compute(samples);
        Assert.Equal(1 + sampleCount / MelSpectrogramMath.HopLength, frames);
        Assert.Equal(frames * MelSpectrogramMath.NumMels, mel.Length);

        // Middle frame should have finite, non-negative values and a strong energy peak around 1000 Hz.
        var midFrame = frames / 2;
        var maxVal = 0f;
        var maxBin = -1;
        for (var m = 0; m < MelSpectrogramMath.NumMels; m++)
        {
            var v = mel[midFrame * MelSpectrogramMath.NumMels + m];
            Assert.True(float.IsFinite(v) && v >= 0f);
            if (v > maxVal)
            {
                maxVal = v;
                maxBin = m;
            }
        }

        Assert.True(maxVal > 4.0f);
        // 1000 Hz is around mel bin ~38 in 128-bin Slaney 30–11000 Hz.
        Assert.InRange(maxBin, 30, 50);
    }

    // =====================================================================
    // BeatThisPostProcessor
    // =====================================================================

    [Theory]
    [InlineData(72.0)]
    [InlineData(92.5)]
    [InlineData(110.3)]
    [InlineData(120.0)]
    [InlineData(128.0)]
    [InlineData(134.7)]
    [InlineData(174.0)]
    public void BeatThisPostProcessor_RecoversSubFrameBpmAccurately(double trueBpm)
    {
        var logits = SynthesizeBeatLogits(durationSeconds: 30.0, trueBpm);
        var estimation = BeatThisPostProcessor.EstimateGlobalBpm(logits);

        Assert.True(estimation.IsReliable);
        Assert.False(estimation.IsVariableTempoSuspected);
        Assert.InRange(Math.Abs(estimation.Bpm - trueBpm), 0.0, 0.25);
        Assert.True(estimation.Confidence >= 0.85);
        Assert.NotEmpty(estimation.Candidates);
    }

    [Fact]
    public void BeatThisPostProcessor_FlagsVariableTempo()
    {
        // First 15 seconds at 100 BPM, next 15 seconds at 130 BPM
        var totalFrames = (int)(30.0 * BeatThisPostProcessor.FramesPerSecond);
        var logits = new float[totalFrames];
        Array.Fill(logits, -6.0f);

        AddBeatImpulses(logits, startSec: 0.5, endSec: 14.5, bpm: 100.0);
        AddBeatImpulses(logits, startSec: 15.0, endSec: 29.5, bpm: 130.0);

        var estimation = BeatThisPostProcessor.EstimateGlobalBpm(logits);

        Assert.True(estimation.IsReliable);
        Assert.True(estimation.IsVariableTempoSuspected);
        Assert.False(estimation.TooManyTempoChanges);
        Assert.Equal(2, estimation.Segments.Count);
        Assert.InRange(Math.Abs(estimation.Segments[0].Bpm - 100.0), 0.0, 0.5);
        Assert.InRange(Math.Abs(estimation.Segments[1].Bpm - 130.0), 0.0, 0.5);
        Assert.NotNull(estimation.Note);
    }

    [Fact]
    public void TempoSegmentAnalyzer_IgnoresSilentBreakdownAndSingleBeatDropout()
    {
        // 128 BPM steady track with a 6-second drumless breakdown in the middle -> must stay 1 steady segment
        var totalFrames = (int)(44.0 * BeatThisPostProcessor.FramesPerSecond);
        var logits = new float[totalFrames];
        Array.Fill(logits, -6.0f);

        AddBeatImpulses(logits, startSec: 0.4, endSec: 18.0, bpm: 128.0);
        // 6-second silent breakdown (18.0 .. 24.0)
        AddBeatImpulses(logits, startSec: 24.0, endSec: 43.2, bpm: 128.0);

        var estimation = BeatThisPostProcessor.EstimateGlobalBpm(logits);
        Assert.True(estimation.IsReliable);
        Assert.False(estimation.IsVariableTempoSuspected);
        Assert.False(estimation.TooManyTempoChanges);
        Assert.Equal(1, estimation.DetectedSegmentCount);
        Assert.Empty(estimation.Segments);
        Assert.InRange(Math.Abs(estimation.Bpm - 128.0), 0.0, 0.3);
    }

    [Fact]
    public void TempoSegmentAnalyzer_DetectsThreeAndFiveSegmentsAccurately()
    {
        // 3-segment song: 92 BPM (18s) -> 132 BPM (30s, primary) -> 110 BPM (18s)
        var logits3 = SynthesizeMultiTempoLogits([
            (0.4, 18.0, 92.0),
            (18.2, 48.0, 132.0),
            (48.2, 66.0, 110.0)
        ], totalSeconds: 66.5);

        var est3 = BeatThisPostProcessor.EstimateGlobalBpm(logits3);
        Assert.True(est3.IsReliable);
        Assert.True(est3.IsVariableTempoSuspected);
        Assert.False(est3.TooManyTempoChanges);
        Assert.Equal(3, est3.Segments.Count);
        Assert.InRange(Math.Abs(est3.Segments[0].Bpm - 92.0), 0.0, 0.6);
        Assert.InRange(Math.Abs(est3.Segments[1].Bpm - 132.0), 0.0, 0.6);
        Assert.InRange(Math.Abs(est3.Segments[2].Bpm - 110.0), 0.0, 0.6);
        Assert.True(est3.Segments[1].IsPrimary);
        Assert.Equal(0.0, est3.Segments[0].StartSeconds, precision: 1);

        // 5 段变速曲目（仍在上限 10 段内，应完整展示）
        var logits5 = SynthesizeMultiTempoLogits([
            (0.4, 15.0, 88.0),
            (15.2, 30.0, 116.0),
            (30.2, 45.0, 142.0),
            (45.2, 60.0, 102.0),
            (60.2, 75.0, 128.0)
        ], totalSeconds: 75.5);

        var est5 = BeatThisPostProcessor.EstimateGlobalBpm(logits5);
        Assert.True(est5.IsReliable);
        Assert.True(est5.IsVariableTempoSuspected);
        Assert.False(est5.TooManyTempoChanges);
        Assert.Equal(5, est5.Segments.Count);
        Assert.Equal(5, est5.DetectedSegmentCount);
    }

    [Fact]
    public void TempoSegmentAnalyzer_HidesSegmentsWhenExceedingTenSegments()
    {
        // 11 distinct segments (> MaxDisplaySegments = 10) -> TooManyTempoChanges = true, Segments = empty
        var logits11 = SynthesizeMultiTempoLogits([
            (0.4, 14.0, 84.0),
            (14.2, 28.0, 112.0),
            (28.2, 42.0, 140.0),
            (42.2, 56.0, 96.0),
            (56.2, 70.0, 128.0),
            (70.2, 84.0, 156.0),
            (84.2, 98.0, 88.0),
            (98.2, 112.0, 116.0),
            (112.2, 126.0, 144.0),
            (126.2, 140.0, 100.0),
            (140.2, 154.0, 132.0)
        ], totalSeconds: 154.5);

        var est11 = BeatThisPostProcessor.EstimateGlobalBpm(logits11);
        Assert.True(est11.IsReliable);
        Assert.True(est11.IsVariableTempoSuspected);
        Assert.True(est11.TooManyTempoChanges);
        Assert.True(est11.DetectedSegmentCount > BpmFormatter.MaxDisplaySegments);
        Assert.Empty(est11.Segments);
        Assert.Contains("10", est11.Note);
    }

    [Fact]
    public void TempoSegmentAnalyzer_TenSegmentsAreStillDisplayed()
    {
        // 10 distinct segments = exactly MaxDisplaySegments -> still fully displayed
        var logits10 = SynthesizeMultiTempoLogits([
            (0.4, 15.0, 84.0),
            (15.2, 30.0, 112.0),
            (30.2, 45.0, 140.0),
            (45.2, 60.0, 96.0),
            (60.2, 75.0, 128.0),
            (75.2, 90.0, 156.0),
            (90.2, 105.0, 88.0),
            (105.2, 120.0, 116.0),
            (120.2, 135.0, 144.0),
            (135.2, 150.0, 100.0)
        ], totalSeconds: 150.5);

        var est10 = BeatThisPostProcessor.EstimateGlobalBpm(logits10);
        Assert.True(est10.IsReliable);
        Assert.True(est10.IsVariableTempoSuspected);
        Assert.False(est10.TooManyTempoChanges);
        Assert.Equal(10, est10.DetectedSegmentCount);
        Assert.Equal(10, est10.Segments.Count);
    }

    [Fact]
    public void TempoSegmentAnalyzer_AggregatesGradualRampIntoOneTempoChange()
    {
        // 20s 恒速 96 -> 60s 连续渐快 96→144 -> 20s 恒速 144；
        // 动态规划会把斜坡切成多段，渐变聚合必须把整段斜坡合成一段（整段只计一次变速）。
        var totalFrames = (int)(120.5 * BeatThisPostProcessor.FramesPerSecond);
        var logits = new float[totalFrames];
        Array.Fill(logits, -6.0f);
        AddBeatImpulses(logits, startSec: 0.4, endSec: 19.6, bpm: 96.0);
        AddRampBeatImpulses(logits, startSec: 20.0, endSec: 80.0, startBpm: 96.0, endBpm: 144.0);
        AddBeatImpulses(logits, startSec: 80.4, endSec: 119.6, bpm: 144.0);

        var ramp = BeatThisPostProcessor.EstimateGlobalBpm(logits);
        Assert.True(ramp.IsReliable);
        Assert.True(ramp.IsVariableTempoSuspected);
        Assert.False(ramp.TooManyTempoChanges);

        // 未聚合时斜坡会被动态规划切成 6 段；聚合后整曲只剩「恒速 + 渐变 + 恒速」3 段左右
        Assert.InRange(ramp.DetectedSegmentCount, 2, 3);
        var gradualSegments = ramp.Segments.Where(s => s.IsGradual).ToList();
        Assert.Single(gradualSegments);
        var glide = gradualSegments[0];
        // 渐变段的起止速度是斜坡上被可靠拟合的区段（动态规划在过渡处可能多吸收几秒），
        // 允许少量偏差，但必须清楚呈现“渐快”且覆盖斜坡主体。
        Assert.InRange(glide.StartBpm!.Value, 94.0, 104.0);
        Assert.InRange(glide.EndBpm!.Value, 136.0, 146.0);
        Assert.InRange(glide.StartSeconds, 18.0, 27.0);
        Assert.InRange(glide.EndSeconds, 70.0, 82.0);
        Assert.True(glide.EndBpm > glide.StartBpm);
    }

    [Fact]
    public void TempoSegmentAnalyzer_KeepsAbruptStaircaseAsSeparateSegments()
    {
        // 6 个 +10 BPM 的瞬时跳变（阶梯式加速）不是渐变：边界不连续，必须保持 6 段且都不标记渐变
        var logits = SynthesizeMultiTempoLogits([
            (0.4, 14.0, 100.0),
            (14.2, 28.0, 110.0),
            (28.2, 42.0, 120.0),
            (42.2, 56.0, 130.0),
            (56.2, 70.0, 140.0),
            (70.2, 84.0, 150.0)
        ], totalSeconds: 84.5);

        var est = BeatThisPostProcessor.EstimateGlobalBpm(logits);
        Assert.True(est.IsReliable);
        Assert.False(est.TooManyTempoChanges);
        Assert.Equal(6, est.DetectedSegmentCount);
        Assert.Equal(6, est.Segments.Count);
        Assert.DoesNotContain(est.Segments, s => s.IsGradual);
    }

    [Fact]
    public void TempoSegmentAnalyzer_RegularHalfTimeCountsAsPartOfMainBpm_NotVariableTempo()
    {
        // 140 BPM -> 70 BPM (规则半速) -> 140 BPM：
        // 整体不视作变速（DetectedSegmentCount = 1），但明细保留 3 段并标记中间为半速段落
        var logits = SynthesizeMultiTempoLogits([
            (0.4, 40.0, 140.0),
            (40.4, 70.0, 70.0),
            (70.4, 115.0, 140.0)
        ], totalSeconds: 115.5);

        var est = BeatThisPostProcessor.EstimateGlobalBpm(logits);
        Assert.True(est.IsReliable);
        Assert.False(est.IsVariableTempoSuspected);
        Assert.False(est.TooManyTempoChanges);
        Assert.Equal(1, est.DetectedSegmentCount);
        Assert.InRange(Math.Abs(est.Bpm - 140.0), 0.0, 0.5);
        Assert.True(est.Confidence >= 0.85);
        Assert.Equal(3, est.Segments.Count);
        Assert.False(est.Segments[0].IsHalfTime);
        Assert.True(est.Segments[1].IsHalfTime);
        Assert.False(est.Segments[2].IsHalfTime);
        Assert.True(est.Segments[2].IsPrimary);
        Assert.InRange(Math.Abs(est.Segments[1].Bpm - 70.0), 0.0, 0.6);
        Assert.Contains("半速", est.Note);
    }

    [Fact]
    public void TempoSegmentAnalyzer_HalfTimeMixedWithRealTempoChange_ExcludesHalfTimeFromCount()
    {
        // 140 -> 70(半速) -> 140 -> 165：
        // 前三段同属主 BPM 140 家族，合计仅计为 1 段；加上 165 实际变速，共 2 段变速（非 4 段）
        var logits = SynthesizeMultiTempoLogits([
            (0.4, 35.0, 140.0),
            (35.4, 65.0, 70.0),
            (65.4, 100.0, 140.0),
            (100.4, 135.0, 165.0)
        ], totalSeconds: 135.5);

        var est = BeatThisPostProcessor.EstimateGlobalBpm(logits);
        Assert.True(est.IsReliable);
        Assert.True(est.IsVariableTempoSuspected);
        Assert.False(est.TooManyTempoChanges);
        Assert.Equal(2, est.DetectedSegmentCount);
        Assert.Equal(4, est.Segments.Count);
        Assert.Equal(1, est.Segments.Count(s => s.IsHalfTime));
        Assert.True(est.Segments[1].IsHalfTime);
        Assert.InRange(Math.Abs(est.Segments[3].Bpm - 165.0), 0.0, 0.6);
    }

    [Fact]
    public void TempoSegmentAnalyzer_HalfTimeReturnAfterRealTempoChange_MergesAdjacentMainAndHalfTime()
    {
        // 140 -> 165 -> 70(半速) -> 140：
        // 70 与紧随的 140 同属主 BPM 家族，合为返回主速的 1 段 → 总有效变速段数为 3（非 4）
        var logits = SynthesizeMultiTempoLogits([
            (0.4, 35.0, 140.0),
            (35.4, 65.0, 165.0),
            (65.4, 95.0, 70.0),
            (95.4, 130.0, 140.0)
        ], totalSeconds: 130.5);

        var est = BeatThisPostProcessor.EstimateGlobalBpm(logits);
        Assert.True(est.IsReliable);
        Assert.True(est.IsVariableTempoSuspected);
        Assert.False(est.TooManyTempoChanges);
        Assert.Equal(3, est.DetectedSegmentCount);
        Assert.Equal(4, est.Segments.Count);
        Assert.True(est.Segments[2].IsHalfTime);
        Assert.False(est.Segments[1].IsHalfTime);
    }

    [Fact]
    public void TempoSegmentAnalyzer_FrequentHalfTimeAlternations_DoNotTriggerTooManyTempoChanges()
    {
        // 12 段物理切换（140 ↔ 70 交替），超过 MaxDisplaySegments=10，但全部属于 140 主速及其规则半速
        var sections = new List<(double, double, double)>();
        for (var i = 0; i < 12; i++)
        {
            var bpm = i % 2 == 0 ? 140.0 : 70.0;
            sections.Add((i * 12.0 + 0.3, (i + 1) * 12.0 - 0.1, bpm));
        }

        var logits = SynthesizeMultiTempoLogits(sections, totalSeconds: 144.5);
        var est = BeatThisPostProcessor.EstimateGlobalBpm(logits);
        Assert.True(est.IsReliable);
        Assert.False(est.IsVariableTempoSuspected);
        Assert.False(est.TooManyTempoChanges);
        Assert.Equal(1, est.DetectedSegmentCount);
        Assert.Equal(12, est.Segments.Count);
        Assert.Equal(6, est.Segments.Count(s => s.IsHalfTime));
    }

    [Fact]
    public void TempoSegmentAnalyzer_HalfTimeVersesAndFullTimeChoruses_RecognizesFullTimeAsMain()
    {
        // 流行曲常见结构：70 BPM 半速主歌（45s×2 = 90s，105 拍）与 140 BPM 副歌（35s×2 = 70s，163 拍）交替
        var logits = SynthesizeMultiTempoLogits([
            (0.4, 45.0, 70.0),
            (45.4, 80.0, 140.0),
            (80.4, 125.0, 70.0),
            (125.4, 160.0, 140.0)
        ], totalSeconds: 160.5);

        var est = BeatThisPostProcessor.EstimateGlobalBpm(logits);
        Assert.True(est.IsReliable);
        Assert.InRange(Math.Abs(est.Bpm - 140.0), 0.0, 0.5);
        Assert.False(est.IsVariableTempoSuspected);
        Assert.Equal(1, est.DetectedSegmentCount);
        Assert.Equal(4, est.Segments.Count);
        Assert.True(est.Segments[0].IsHalfTime);
        Assert.False(est.Segments[1].IsHalfTime);
        Assert.True(est.Segments[2].IsHalfTime);
        Assert.False(est.Segments[3].IsHalfTime);
    }

    [Fact]
    public void TempoSegmentAnalyzer_DoubleTimeInSlowBallad_CountsAsPartOfMainBpmWhenDominantExceedsDoubleDuration()
    {
        // 慢速 70 BPM（120s）中间出现短促 140 BPM 倍速段（18s）：
        // 120s 超过 18s 一倍以上（> 2×），主 BPM 仍取 70，140 标为规则倍速，不计入变速
        var logits = SynthesizeMultiTempoLogits([
            (0.4, 70.0, 70.0),
            (70.4, 88.0, 140.0),
            (88.4, 138.0, 70.0)
        ], totalSeconds: 138.5);

        var est = BeatThisPostProcessor.EstimateGlobalBpm(logits);
        Assert.True(est.IsReliable);
        Assert.InRange(Math.Abs(est.Bpm - 70.0), 0.0, 0.5);
        Assert.False(est.IsVariableTempoSuspected);
        Assert.Equal(1, est.DetectedSegmentCount);
        Assert.Equal(3, est.Segments.Count);
        Assert.True(est.Segments[1].IsDoubleTime);
        Assert.False(est.Segments[1].IsHalfTime);
    }

    [Fact]
    public void TempoSegmentAnalyzer_OctavePairWithinDoubleDuration_Prefers100To200RangeForMainBpm()
    {
        // 日系流行常见场景：93 BPM 总时长 90s（27+40+23）与 186 BPM 总时长 50s（25+25）交替；
        // 90s 未超过 50s 一倍以上（90 <= 2×50），且 186 落在 100–200 BPM 区间 → 主 BPM 应选 186，93 标为半速
        var logits = SynthesizeMultiTempoLogits([
            (0.4, 27.0, 93.0),
            (27.4, 52.0, 186.0),
            (52.4, 92.0, 93.0),
            (92.4, 117.0, 186.0),
            (117.4, 140.0, 93.0)
        ], totalSeconds: 140.5);

        var est = BeatThisPostProcessor.EstimateGlobalBpm(logits);
        Assert.True(est.IsReliable);
        Assert.InRange(Math.Abs(est.Bpm - 186.0), 0.0, 0.8);
        Assert.False(est.IsVariableTempoSuspected);
        Assert.False(est.TooManyTempoChanges);
        Assert.Equal(1, est.DetectedSegmentCount);
        Assert.Equal(5, est.Segments.Count);
        Assert.Equal(3, est.Segments.Count(s => s.IsHalfTime));
        Assert.Equal(0, est.Segments.Count(s => s.IsDoubleTime));
    }

    [Fact]
    public void TempoSegmentAnalyzer_HighTempoOver200WithHalfIn100To200_Prefers100To200WithinDoubleDuration()
    {
        // 220 BPM（70s）与 110 BPM（50s）：70 <= 2×50 且 110 ∈ [100, 200] → 主 BPM 优先取 110，220 标为倍速
        var logits = SynthesizeMultiTempoLogits([
            (0.4, 35.0, 220.0),
            (35.4, 85.0, 110.0),
            (85.4, 120.0, 220.0)
        ], totalSeconds: 120.5);

        var est = BeatThisPostProcessor.EstimateGlobalBpm(logits);
        Assert.True(est.IsReliable);
        Assert.InRange(Math.Abs(est.Bpm - 110.0), 0.0, 0.6);
        Assert.False(est.IsVariableTempoSuspected);
        Assert.Equal(1, est.DetectedSegmentCount);
        Assert.Equal(3, est.Segments.Count);
        Assert.True(est.Segments[1].IsPrimary);
        Assert.True(est.Segments[0].IsDoubleTime);
        Assert.True(est.Segments[2].IsDoubleTime);
    }

    [Fact]
    public void TempoSegmentAnalyzer_DoubleTimeMixedWithRealTempoChange_ExcludesDoubleTimeFromCount()
    {
        // 70 (60s) -> 140 (20s, 倍速) -> 70 (50s) -> 105 (35s, 真实变速)：
        // 前三段归属 70 主 BPM 家族（110s > 2×20s），计为 1 段；加 105 共 2 段变速
        var logits = SynthesizeMultiTempoLogits([
            (0.4, 60.0, 70.0),
            (60.4, 80.0, 140.0),
            (80.4, 130.0, 70.0),
            (130.4, 165.0, 105.0)
        ], totalSeconds: 165.5);

        var est = BeatThisPostProcessor.EstimateGlobalBpm(logits);
        Assert.True(est.IsReliable);
        Assert.InRange(Math.Abs(est.Bpm - 70.0), 0.0, 0.5);
        Assert.True(est.IsVariableTempoSuspected);
        Assert.Equal(2, est.DetectedSegmentCount);
        Assert.Equal(4, est.Segments.Count);
        Assert.True(est.Segments[1].IsDoubleTime);
        Assert.False(est.Segments[3].IsDoubleTime);
    }

    [Fact]
    public void TempoSegmentAnalyzer_IrregularSlowSegmentOutsideHalfTimeTolerance_RemainsVariableTempo()
    {
        // 140 -> 62 (翻倍 124，与 140 相差 > 11%) -> 140：非规则半速，必须仍判定为 3 段变速
        var logits = SynthesizeMultiTempoLogits([
            (0.4, 35.0, 140.0),
            (35.4, 65.0, 62.0),
            (65.4, 100.0, 140.0)
        ], totalSeconds: 100.5);

        var est = BeatThisPostProcessor.EstimateGlobalBpm(logits);
        Assert.True(est.IsReliable);
        Assert.True(est.IsVariableTempoSuspected);
        Assert.Equal(3, est.DetectedSegmentCount);
        Assert.Equal(3, est.Segments.Count);
        Assert.DoesNotContain(est.Segments, s => s.IsHalfTime);
    }

    [Fact]
    public void TempoSegmentAnalyzer_HalfTimeIncludedInMainFamily_AlignsGlobalBpmWithDominantFamily()
    {
        // 140 BPM (35s, 82 拍) + 70 BPM 规则半速 (35s, 41 拍) 合计 70s，超过 115 BPM (45s, 86 拍)；
        // 规则半速归入 140 主速家族后，主 BPM 应对齐为 140，且总有效变速段数为 2（[140+70] -> 115）
        var logits = SynthesizeMultiTempoLogits([
            (0.4, 35.0, 140.0),
            (35.4, 70.0, 70.0),
            (70.4, 115.0, 115.0)
        ], totalSeconds: 115.5);

        var est = BeatThisPostProcessor.EstimateGlobalBpm(logits);
        Assert.True(est.IsReliable);
        Assert.InRange(Math.Abs(est.Bpm - 140.0), 0.0, 0.5);
        Assert.True(est.IsVariableTempoSuspected);
        Assert.Equal(2, est.DetectedSegmentCount);
        Assert.Equal(3, est.Segments.Count);
        Assert.True(est.Segments[0].IsPrimary);
        Assert.True(est.Segments[1].IsHalfTime);
        Assert.False(est.Segments[2].IsHalfTime);
    }

    [Fact]
    public void BpmFormatter_TimeRangeAndRelativeRelation_FormatCleanly()
    {
        Assert.Equal("00:00 – 00:48", BpmFormatter.FormatTimeRange(0, 48));
        Assert.Equal("01:05 – 02:30", BpmFormatter.FormatTimeRange(65, 150));
        Assert.Equal("1:01:05", BpmFormatter.FormatTimestamp(3665));

        Assert.Equal("倍速", BpmFormatter.FormatRelativeTempoRelation(140.0, 70.0));
        Assert.Equal("半速", BpmFormatter.FormatRelativeTempoRelation(64.0, 128.0));
        Assert.Equal(string.Empty, BpmFormatter.FormatRelativeTempoRelation(110.0, 128.0));
        Assert.True(BpmFormatter.IsRegularHalfTime(70.0, 140.0));
        Assert.True(BpmFormatter.IsRegularHalfTime(68.5, 140.0));
        Assert.False(BpmFormatter.IsRegularHalfTime(64.0, 140.0));
        Assert.False(BpmFormatter.IsRegularHalfTime(75.0, 140.0));
        Assert.False(BpmFormatter.IsRegularHalfTime(140.0, 70.0));
        Assert.True(BpmFormatter.IsRegularDoubleTime(140.0, 70.0));
        Assert.True(BpmFormatter.IsRegularDoubleTime(186.6, 93.1));
        Assert.False(BpmFormatter.IsRegularDoubleTime(128.0, 70.0));
        Assert.True(BpmFormatter.IsInPreferredMainBpmRange(100.0));
        Assert.True(BpmFormatter.IsInPreferredMainBpmRange(186.0));
        Assert.True(BpmFormatter.IsInPreferredMainBpmRange(200.0));
        Assert.False(BpmFormatter.IsInPreferredMainBpmRange(93.1));
        Assert.False(BpmFormatter.IsInPreferredMainBpmRange(210.0));

        // 渐变段落展示起止范围，恒速段落展示单值
        Assert.Equal("120.0 → 140.0", BpmFormatter.FormatSegmentBpm(
            new BpmSegment(0, 30, 130.0, 0.9) { StartBpm = 120.0, EndBpm = 140.0 }));
        Assert.Equal("128.0", BpmFormatter.FormatSegmentBpm(new BpmSegment(0, 30, 128.0, 0.9)));
    }

    [Fact]
    public void BeatThisPostProcessor_SilentOrShortLogits_ReturnUnreliable()
    {
        var silent = new float[500];
        Array.Fill(silent, -5.0f);
        Assert.False(BeatThisPostProcessor.EstimateGlobalBpm(silent).IsReliable);

        var tooShort = new float[5];
        Assert.False(BeatThisPostProcessor.EstimateGlobalBpm(tooShort).IsReliable);
    }

    // =====================================================================
    // TapTempoCalculator
    // =====================================================================

    [Fact]
    public void TapTempoCalculator_RecoversExactAndJitteredBpmViaOls()
    {
        var calc = new TapTempoCalculator();
        var period = 60.0 / 128.5; // ~0.46693 s
        double[] jitter = [0.0, +0.012, -0.008, +0.005, -0.010, +0.004, -0.003, +0.006];

        TapTempoSnapshot last = default;
        for (var i = 0; i < jitter.Length; i++)
        {
            last = calc.Tap(10.0 + i * period + jitter[i]);
        }

        Assert.True(last.IsStable);
        Assert.Equal(jitter.Length, last.TapCount);
        Assert.NotNull(last.Bpm);
        Assert.InRange(Math.Abs(last.Bpm!.Value - 128.5), 0.0, 0.5);
    }

    [Fact]
    public void TapTempoCalculator_DebouncesDoubleTapAndResetsOnTimeoutOrOutlier()
    {
        var calc = new TapTempoCalculator();
        var t = 1.0;

        Assert.Null(calc.Tap(t).Bpm);
        // 100 ms < 180 ms debounce -> ignored
        var debounced = calc.Tap(t + 0.10);
        Assert.Equal(1, debounced.TapCount);
        Assert.Null(debounced.Bpm);

        // Regular 120 BPM taps (0.5 s)
        for (var i = 1; i <= 5; i++)
        {
            calc.Tap(t + i * 0.5);
        }

        Assert.Equal(6, calc.TapCount);

        // Missed beat (+1.0 s = 2x interval, > 35% outlier) -> resets window to 1 tap (matching timeout reset)
        var outlier = calc.Tap(t + 5 * 0.5 + 1.0);
        Assert.True(outlier.WasReset);
        Assert.Equal(1, outlier.TapCount);
        Assert.Null(outlier.Bpm);
        Assert.False(outlier.IsStable);

        // Long pause (> 2.5 s) -> resets to 1 tap
        var timedOut = calc.Tap(t + 20.0);
        Assert.True(timedOut.WasReset);
        Assert.Equal(1, timedOut.TapCount);
        Assert.Null(timedOut.Bpm);
    }

    [Fact]
    public void TapTempoCalculator_CapsWindowAtMaxWindowSize()
    {
        var calc = new TapTempoCalculator();
        TapTempoSnapshot snap = default;
        for (var i = 0; i < 25; i++)
        {
            snap = calc.Tap(i * 0.5);
        }

        Assert.Equal(TapTempoCalculator.MaxWindowSize, snap.TapCount);
        Assert.Equal(120.0, snap.Bpm);
    }

    // =====================================================================
    // BpmResolver
    // =====================================================================

    [Fact]
    public void BpmResolver_PriorityAndSmartInvalidation()
    {
        var t0 = new DateTime(2026, 11, 25, 0, 0, 0, DateTimeKind.Utc);
        var t1 = t0.AddMinutes(5);

        // 1. CachedMeasured only
        var cache = new BpmCacheEntry
        {
            Path = "demo.flac",
            FileSize = 1000,
            ModifiedAtUtc = t0,
            DurationMs = 180_000,
            MeasuredBpm = 128.0,
            Confidence = 0.92,
            AnalyzerId = "beat_this_small0"
        };
        var r1 = BpmResolver.Resolve(fileTagBpm: null, cache, 1000, t0, 180_000);
        Assert.Equal(BpmSource.CachedMeasured, r1.DisplayState.Source);
        Assert.Equal(128.0, r1.DisplayState.EffectiveBpm);
        Assert.False(r1.ShouldRefreshStamp);

        // 2. Cover/title edit changes FileSize & MTime, but |ΔDuration| <= 1000 ms -> preserves cache!
        var r2 = BpmResolver.Resolve(fileTagBpm: null, cache, 50_000, t1, 180_200);
        Assert.Equal(BpmSource.CachedMeasured, r2.DisplayState.Source);
        Assert.Equal(128.0, r2.DisplayState.EffectiveBpm);
        Assert.True(r2.ShouldRefreshStamp);

        // 3. File replaced with different audio (|ΔDuration| > 1000 ms) -> invalidates measured
        var r3 = BpmResolver.Resolve(fileTagBpm: null, cache, 20_000, t1, 210_000);
        Assert.Equal(BpmSource.None, r3.DisplayState.Source);
        Assert.Null(r3.DisplayState.EffectiveBpm);

        // 4. ManualBpm wins over FileTag & Measured when file wasn't externally modified
        cache.ManualBpm = 126.5;
        var r4 = BpmResolver.Resolve(fileTagBpm: 128.0, cache, 1000, t0, 180_000);
        Assert.Equal(BpmSource.CachedManual, r4.DisplayState.Source);
        Assert.Equal(126.5, r4.DisplayState.EffectiveBpm);

        // 5. External tool edits file and writes a different BPM -> FileTag wins & sets hint
        var r5 = BpmResolver.Resolve(fileTagBpm: 130.0, cache, 1024, t1, 180_000);
        Assert.Equal(BpmSource.FileTag, r5.DisplayState.Source);
        Assert.Equal(130.0, r5.DisplayState.EffectiveBpm);
        Assert.True(r5.DisplayState.ExternalFileTagChangedHint);

        // 6. Audio duration changed while ManualBpm exists -> ManualBpm kept with warning
        var r6 = BpmResolver.Resolve(fileTagBpm: null, cache, 20_000, t1, 240_000);
        Assert.Equal(BpmSource.CachedManual, r6.DisplayState.Source);
        Assert.Equal(126.5, r6.DisplayState.EffectiveBpm);
        Assert.True(r6.DisplayState.DurationChangedWarning);
        Assert.Null(r6.DisplayState.MeasuredBpm);

        // 7. Constant tempo with regular half-time detail rows (DetectedSegmentCount = 1, IsVariableTempo = false)
        //    must keep detail segments for popup display without marking variable tempo
        var halfTimeCache = new BpmCacheEntry
        {
            Path = "demo-halftime.flac",
            FileSize = 2000,
            ModifiedAtUtc = t0,
            DurationMs = 150_000,
            MeasuredBpm = 140.0,
            Confidence = 0.94,
            IsVariableTempo = false,
            DetectedSegmentCount = 1,
            Segments =
            [
                new(0, 45, 140.0, 0.96, IsPrimary: false),
                new(45, 80, 70.0, 0.93, IsPrimary: false) { IsHalfTime = true },
                new(80, 150, 140.0, 0.97, IsPrimary: true)
            ]
        };
        var r7 = BpmResolver.Resolve(fileTagBpm: null, halfTimeCache, 2000, t0, 150_000);
        Assert.False(r7.DisplayState.IsVariableTempoSuspected);
        Assert.False(r7.DisplayState.TooManyTempoChanges);
        Assert.Equal(1, r7.DisplayState.DetectedSegmentCount);
        Assert.Equal(3, r7.DisplayState.Segments.Count);
        Assert.True(r7.DisplayState.Segments[1].IsHalfTime);
    }

    // =====================================================================
    // TagBatchEditor BPM support
    // =====================================================================

    [Fact]
    public void TagBatchEditor_HandlesBpmFieldAndPreservesWhenUnchanged()
    {
        var source = new AudioTagData(
            "Demo Track 01", "Demo Artist", "Demo Album A", "Demo Artist", "", "", "",
            2026, 1, 1, 180_000, 320, 44100, 2, "FLAC", null, null)
        {
            Bpm = 124.5
        };

        var values = TagBatchEditor.GetFieldValues(source);
        Assert.Equal("124.5", values[TagFieldKeys.Bpm]);

        // Unchanged BPM -> BpmChanged = false
        var noBpmEdit = new TagBatchEdit();
        noBpmEdit.Fields[TagFieldKeys.Title] = "Demo Track 02";
        var model1 = TagBatchEditor.CreateEdit(source, noBpmEdit);
        Assert.False(model1.BpmChanged);
        Assert.Equal(124.5, model1.Bpm);

        // Changed BPM -> BpmChanged = true
        var bpmEdit = new TagBatchEdit();
        bpmEdit.Fields[TagFieldKeys.Bpm] = "132.0";
        var model2 = TagBatchEditor.CreateEdit(source, bpmEdit);
        Assert.True(model2.BpmChanged);
        Assert.Equal(132.0, model2.Bpm);

        // Cleared BPM -> BpmChanged = true, Bpm = null
        var clearEdit = new TagBatchEdit();
        clearEdit.Fields[TagFieldKeys.Bpm] = "";
        var model3 = TagBatchEditor.CreateEdit(source, clearEdit);
        Assert.True(model3.BpmChanged);
        Assert.Null(model3.Bpm);
    }

    // =====================================================================
    // Helpers
    // =====================================================================

    private static float[] SynthesizeBeatLogits(double durationSeconds, double bpm)
    {
        var totalFrames = (int)(durationSeconds * BeatThisPostProcessor.FramesPerSecond);
        var logits = new float[totalFrames];
        Array.Fill(logits, -6.0f);
        AddBeatImpulses(logits, startSec: 0.35, endSec: durationSeconds - 0.35, bpm);
        return logits;
    }

    private static float[] SynthesizeMultiTempoLogits(
        IReadOnlyList<(double StartSec, double EndSec, double Bpm)> sections,
        double totalSeconds)
    {
        var totalFrames = (int)(totalSeconds * BeatThisPostProcessor.FramesPerSecond);
        var logits = new float[totalFrames];
        Array.Fill(logits, -6.0f);
        foreach (var (start, end, bpm) in sections)
        {
            AddBeatImpulses(logits, start, end, bpm);
        }

        return logits;
    }

    private static void AddBeatImpulses(float[] logits, double startSec, double endSec, double bpm)
    {
        var period = 60.0 / bpm;
        for (var t = startSec; t <= endSec; t += period)
        {
            AddBeatImpulse(logits, t);
        }
    }

    /// <summary>按“拍周期随时间线性变化”的连续渐快 / 渐慢合成拍点（用于渐变段落聚合测试）。</summary>
    private static void AddRampBeatImpulses(
        float[] logits,
        double startSec,
        double endSec,
        double startBpm,
        double endBpm)
    {
        var span = Math.Max(1e-6, endSec - startSec);
        for (var t = startSec; t <= endSec;)
        {
            AddBeatImpulse(logits, t);
            var fraction = Math.Clamp((t - startSec) / span, 0.0, 1.0);
            var bpm = startBpm + (endBpm - startBpm) * fraction;
            t += 60.0 / bpm;
        }
    }

    private static void AddBeatImpulse(float[] logits, double t)
    {
        var exactFrame = t * BeatThisPostProcessor.FramesPerSecond;
        var center = (int)Math.Round(exactFrame);
        for (var df = -3; df <= 3; df++)
        {
            var idx = center + df;
            if (idx < 0 || idx >= logits.Length)
            {
                continue;
            }

            var dist = idx - exactFrame;
            var val = (float)(10.5 * Math.Exp(-0.5 * dist * dist / 0.6) - 6.0);
            if (val > logits[idx])
            {
                logits[idx] = val;
            }
        }
    }
}
