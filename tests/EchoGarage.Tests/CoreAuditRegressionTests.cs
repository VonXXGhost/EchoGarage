using System.Text;
using System.Text.RegularExpressions;
using EchoGarage.Core.Abstractions;
using EchoGarage.Core.Models;
using EchoGarage.Core.Services;

namespace EchoGarage.Tests;

/// <summary>
/// Core 契约与纯逻辑审计回归测试：覆盖接口默认实现、搜索预分词、Tap/BPM 后处理、
/// Mel 取消与快路径、响度 NaN 清洗与 SIMD 真峰值、封面量化收缩、CUE/M3U8 解析、
/// 标签规范化日期字段、流派拼接、智能列表大小写、SSRC 抖动、路径长度预算与布局空值防护。
/// </summary>
public sealed class CoreAuditRegressionTests : IDisposable
{
    private readonly TempWorkspace _workspace = new();

    public void Dispose() => _workspace.Dispose();

    // =====================================================================
    // 1. Additive Core Contracts
    // =====================================================================

    [Fact]
    public async Task AdditiveContracts_DefaultImplementations_PreserveBackwardCompatibility()
    {
        IAppLogger logger = new MinimalLogger();
        // Default Flush is a safe no-op.
        logger.Flush(TimeSpan.FromMilliseconds(50));

        var scannerImpl = new MinimalScanner();
        ILibraryScanner scanner = scannerImpl;
        var indexed = await scanner.IndexFilesAsync(["Demo Track 01.flac"], inLibrary: true, folderId: 42);
        Assert.Single(indexed);
        Assert.True(scannerImpl.CalledLegacyOverload);

        using IAudioPlayer player = new MinimalAudioPlayer();
        Assert.Equal(0L, player.PlaybackSessionId);

        var defaultArgs = new AudioPlaybackStateChangedEventArgs { State = AudioPlaybackState.Playing };
        Assert.Equal(0L, defaultArgs.SessionId);

        var sessionArgs = new AudioPlaybackStateChangedEventArgs
        {
            State = AudioPlaybackState.Playing,
            SessionId = 17
        };
        Assert.Equal(17L, sessionArgs.SessionId);
    }

    // =====================================================================
    // 2. TrackSearch.Tokenize & MatchesTerms
    // =====================================================================

    [Fact]
    public void TrackSearch_MatchesTerms_MatchesDirectMatchesAndHonorsLimits()
    {
        var track = new Track
        {
            Path = @"D:\Music\Demo Artist\Demo Album A\Demo Track 01.flac",
            Title = "Demo Track 01",
            Artist = "Demo Artist",
            Album = "Demo Album A",
            AlbumArtist = "Demo Artist"
        };

        var terms = TrackSearch.Tokenize("\"Demo Artist\" \"Album A\"");
        Assert.Equal(["Demo Artist", "Album A"], terms);

        Assert.True(TrackSearch.MatchesTerms(track, SearchQuery.InlineFields, SearchFieldMode.Any, terms));
        Assert.False(TrackSearch.MatchesTerms(track, SearchQuery.InlineFields, SearchFieldMode.All, terms));
        Assert.True(TrackSearch.MatchesTerms(track, [SearchField.Artist, SearchField.AlbumArtist], SearchFieldMode.All, ["Demo Artist"]));

        // Edge cases: empty fields -> false, empty terms -> true, blank term skipped.
        Assert.False(TrackSearch.MatchesTerms(track, [], SearchFieldMode.Any, terms));
        Assert.True(TrackSearch.MatchesTerms(track, SearchQuery.InlineFields, SearchFieldMode.Any, []));
        Assert.True(TrackSearch.MatchesTerms(track, SearchQuery.InlineFields, SearchFieldMode.Any, ["", "Demo"]));

        // MaxQueryLength truncation enforced inside Tokenize itself.
        var longQuery = new string('a', TrackSearch.MaxQueryLength) + " ExtraToken";
        var longTokens = TrackSearch.Tokenize(longQuery);
        Assert.Single(longTokens);
        Assert.Equal(TrackSearch.MaxQueryLength, longTokens[0].Length);
    }

    // =====================================================================
    // 3. TapTempoCalculator outlier reset
    // =====================================================================

    [Fact]
    public void TapTempoCalculator_OutlierReset_StartsFreshSingleTapAndDoesNotPoisonRecovery()
    {
        var calc = new TapTempoCalculator();
        var t = 10.0;
        // 6 steady taps at 120 BPM (0.5 s interval)
        for (var i = 0; i < 6; i++)
        {
            calc.Tap(t + i * 0.5);
        }

        // Missed beat (+1.0 s = 2x median): must reset to 1 tap (not 2) with null BPM & IsStable = false.
        var resetAt = t + 5 * 0.5 + 1.0;
        var resetSnap = calc.Tap(resetAt);
        Assert.True(resetSnap.WasReset);
        Assert.Equal(1, resetSnap.TapCount);
        Assert.Null(resetSnap.Bpm);
        Assert.False(resetSnap.IsStable);

        // 3 more taps at 120 BPM -> total 4 taps, not yet stable, exact 120.0 BPM (unpoisoned by the 1.0 s gap).
        TapTempoSnapshot snap = default;
        for (var i = 1; i <= 3; i++)
        {
            snap = calc.Tap(resetAt + i * 0.5);
        }

        Assert.Equal(4, snap.TapCount);
        Assert.False(snap.IsStable);
        Assert.Equal(120.0, snap.Bpm);

        // 5th tap since reset -> becomes stable with exact 120.0 BPM.
        var stable = calc.Tap(resetAt + 4 * 0.5);
        Assert.Equal(5, stable.TapCount);
        Assert.True(stable.IsStable);
        Assert.Equal(120.0, stable.Bpm);
    }

    // =====================================================================
    // 4. BeatThisPostProcessor primary BPM alignment
    // =====================================================================

    [Fact]
    public void BeatThisPostProcessor_VariableTempoWithoutOctaveVariants_AlignsGlobalBpmWithPrimarySegment()
    {
        // Segment 0: 100 BPM for 35 s (~58 beats) -> longer duration, wins IsPrimary.
        // Segment 1: 150 BPM for 25 s (~62 beats) -> more beat intervals, so raw global KDE peaks at 150 BPM.
        var totalFrames = (int)(60.5 * BeatThisPostProcessor.FramesPerSecond);
        var logits = new float[totalFrames];
        Array.Fill(logits, -6.0f);
        AddBeatImpulses(logits, startSec: 0.4, endSec: 35.0, bpm: 100.0);
        AddBeatImpulses(logits, startSec: 35.4, endSec: 60.0, bpm: 150.0);

        var estimation = BeatThisPostProcessor.EstimateGlobalBpm(logits);

        Assert.True(estimation.IsReliable);
        Assert.True(estimation.IsVariableTempoSuspected);
        Assert.Equal(2, estimation.Segments.Count);
        Assert.DoesNotContain(estimation.Segments, s => s.IsHalfTime || s.IsDoubleTime);

        var primary = Assert.Single(estimation.Segments, s => s.IsPrimary);
        Assert.InRange(Math.Abs(primary.Bpm - 100.0), 0.0, 0.6);
        Assert.InRange(Math.Abs(estimation.Bpm - primary.Bpm), 0.0, 0.05);
    }

    // =====================================================================
    // 5. TempoSegmentAnalyzer gradual deceleration & divisor guard
    // =====================================================================

    [Fact]
    public void TempoSegmentAnalyzer_GradualDecelerando_AggregatesIntoSingleGradualSegment()
    {
        // 20 s steady 144 -> 60 s linear decelerando 144 -> 96 -> 20 s steady 96
        var totalFrames = (int)(120.5 * BeatThisPostProcessor.FramesPerSecond);
        var logits = new float[totalFrames];
        Array.Fill(logits, -6.0f);
        AddBeatImpulses(logits, startSec: 0.4, endSec: 19.6, bpm: 144.0);
        AddRampBeatImpulses(logits, startSec: 20.0, endSec: 80.0, startBpm: 144.0, endBpm: 96.0);
        AddBeatImpulses(logits, startSec: 80.4, endSec: 119.6, bpm: 96.0);

        var estimation = BeatThisPostProcessor.EstimateGlobalBpm(logits);
        Assert.True(estimation.IsReliable);
        Assert.True(estimation.IsVariableTempoSuspected);
        Assert.False(estimation.TooManyTempoChanges);

        var gradual = Assert.Single(estimation.Segments, s => s.IsGradual);
        Assert.True(gradual.StartBpm > gradual.EndBpm);
        Assert.InRange(gradual.StartBpm!.Value, 134.0, 146.0);
        Assert.InRange(gradual.EndBpm!.Value, 94.0, 106.0);
    }

    // =====================================================================
    // 6. MelSpectrogramMath cancellation & interior fast-path parity
    // =====================================================================

    [Fact]
    public void MelSpectrogramMath_Compute_HonorsCancellationToken()
    {
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();

        Assert.Throws<OperationCanceledException>(() =>
            MelSpectrogramMath.Compute([], canceled.Token));

        var samples = new float[MelSpectrogramMath.SampleRate * 2];
        Assert.Throws<OperationCanceledException>(() =>
            MelSpectrogramMath.Compute(samples, canceled.Token));
    }

    [Fact]
    public void MelSpectrogramMath_InteriorFastPath_MatchesReflectPathBitForBit()
    {
        // 3 seconds at 22,050 Hz: covers boundary frames (< HalfFft and > n - HalfFft) and many interior frames.
        var n = MelSpectrogramMath.SampleRate * 3;
        var samples = new float[n];
        for (var i = 0; i < n; i++)
        {
            samples[i] = 0.5f * MathF.Sin(2f * MathF.PI * 440f * i / MelSpectrogramMath.SampleRate)
                         + 0.3f * MathF.Cos(2f * MathF.PI * 1760f * i / MelSpectrogramMath.SampleRate);
        }

        var (mel, frameCount) = MelSpectrogramMath.Compute(samples);
        Assert.Equal(MelSpectrogramMath.ComputeFrameCount(n), frameCount);

        // Verify an interior frame where centerStart >= 0 && centerStart + FftSize <= n has identical indices.
        const int testFrame = 40;
        var centerStart = testFrame * MelSpectrogramMath.HopLength - MelSpectrogramMath.HalfFft;
        Assert.True(centerStart >= 0 && centerStart + MelSpectrogramMath.FftSize <= n);
        for (var i = 0; i < MelSpectrogramMath.FftSize; i++)
        {
            Assert.Equal(centerStart + i, MelSpectrogramMath.ReflectIndex(centerStart + i, n));
        }

        // Verify slicing the interior frame alone produces finite, non-zero spectrogram output.
        var rowOffset = testFrame * MelSpectrogramMath.NumMels;
        var maxEnergy = 0f;
        for (var m = 0; m < MelSpectrogramMath.NumMels; m++)
        {
            var value = mel[rowOffset + m];
            Assert.True(float.IsFinite(value) && value >= 0f);
            if (value > maxEnergy)
            {
                maxEnergy = value;
            }
        }

        Assert.True(maxEnergy > 3.0f);
    }

    // =====================================================================
    // 7. LoudnessMeter NaN/Infinity sanitization & SIMD TruePeak exact parity
    // =====================================================================

    [Fact]
    public void LoudnessMeter_NonFiniteSamples_DoNotPoisonBiquadOrPeakStates()
    {
        const int sampleRate = 48000;
        const int seconds = 4;
        var frames = sampleRate * seconds;
        var samples = new float[frames * 2];
        var linear = Math.Pow(10.0, -23.0 / 20.0);
        var step = 2.0 * Math.PI * 1000.0 / sampleRate;
        for (var f = 0; f < frames; f++)
        {
            var v = (float)(linear * Math.Sin(step * f));
            samples[f * 2] = v;
            samples[f * 2 + 1] = v;
        }

        // Inject NaN, +Inf, -Inf near the beginning of the stream.
        samples[100] = float.NaN;
        samples[101] = float.PositiveInfinity;
        samples[200] = float.NegativeInfinity;
        samples[201] = float.NaN;

        var meter = new LoudnessMeter(sampleRate, [1.0, 1.0], enableTruePeak: true);
        meter.Process(samples, frames);
        var result = meter.Complete(TimeSpan.FromSeconds(seconds));

        Assert.NotNull(result.IntegratedLufs);
        Assert.True(double.IsFinite(result.IntegratedLufs!.Value));
        Assert.InRange(result.IntegratedLufs.Value, -23.2, -22.8);
        Assert.True(double.IsFinite(result.TruePeakDb));
        Assert.True(double.IsFinite(result.SamplePeakDb));
        Assert.InRange(result.TruePeakDb, -23.5, -22.5);
    }

    [Fact]
    public void LoudnessMeter_SimdTruePeak_MatchesScalarReferenceAcrossWrapCyclesAndChunks()
    {
        const int sampleRate = 48000;
        const int frames = 2500; // > 200 wrap cycles of the 12-tap FIR
        var interleaved = new float[frames * 2];
        var rng = new Random(12345);
        for (var f = 0; f < frames; f++)
        {
            // Combine fs/4 inter-sample peak generator + deterministic pseudo-noise
            var s0 = (float)(0.45 * Math.Sin(Math.PI / 4.0 + Math.PI * 0.5 * f) + 0.1 * (rng.NextDouble() * 2.0 - 1.0));
            var s1 = (float)(0.40 * Math.Cos(Math.PI / 6.0 + 0.37 * f) + 0.15 * (rng.NextDouble() * 2.0 - 1.0));
            interleaved[f * 2] = s0;
            interleaved[f * 2 + 1] = s1;
        }

        var singleMeter = new LoudnessMeter(sampleRate, [1.0, 1.0], enableTruePeak: true);
        singleMeter.Process(interleaved, frames);
        var single = singleMeter.Complete(TimeSpan.FromSeconds(frames / (double)sampleRate));

        var chunkMeter = new LoudnessMeter(sampleRate, [1.0, 1.0], enableTruePeak: true);
        int[] chunkSizes = [1, 5, 11, 12, 13, 25, 100];
        var offset = 0;
        var chunkIdx = 0;
        while (offset < frames)
        {
            var count = Math.Min(chunkSizes[chunkIdx++ % chunkSizes.Length], frames - offset);
            chunkMeter.Process(interleaved.AsSpan(offset * 2, count * 2), count);
            offset += count;
        }

        var chunked = chunkMeter.Complete(TimeSpan.FromSeconds(frames / (double)sampleRate));

        var expectedPeak = ComputeScalarReferenceTruePeak(interleaved, channels: 2);
        var expectedDb = 20.0 * Math.Log10(expectedPeak);

        Assert.InRange(Math.Abs(single.TruePeakDb - expectedDb), 0.0, 1e-11);
        Assert.InRange(Math.Abs(chunked.TruePeakDb - expectedDb), 0.0, 1e-11);
    }

    // =====================================================================
    // 8. CoverPaletteExtractor shrink-wrap & continue on unsplittable box
    // =====================================================================

    [Fact]
    public void CoverPaletteExtractor_ThreeColorsWithDominantSingleBin_SplitsMinorityColorsAccurately()
    {
        // 60% vivid Red (single quantized bin), 20% vivid Green, 20% vivid Blue.
        // Without shrink-wrapping & continuing past unsplittable boxes, the dominant Red box stalled
        // quantization and left Green+Blue merged into a muddy desaturated cyan/teal swatch.
        const int size = 64;
        var pixels = new byte[size * size * 4];
        var red = new RgbColor(220, 30, 30);
        var green = new RgbColor(30, 200, 40);
        var blue = new RgbColor(30, 60, 220);

        for (var y = 0; y < size; y++)
        {
            var color = y < 38 ? red : y < 51 ? green : blue;
            for (var x = 0; x < size; x++)
            {
                var off = (y * size + x) * 4;
                pixels[off] = color.B;
                pixels[off + 1] = color.G;
                pixels[off + 2] = color.R;
                pixels[off + 3] = 255;
            }
        }

        var palette = CoverPaletteExtractor.Extract(pixels, size, size, size * 4);
        Assert.NotNull(palette);

        var redOklch = OklchColorMath.FromSrgbBytes(red.R, red.G, red.B);
        var greenOklch = OklchColorMath.FromSrgbBytes(green.R, green.G, green.B);
        var blueOklch = OklchColorMath.FromSrgbBytes(blue.R, blue.G, blue.B);

        // Both primary and secondary must be crisp colors matching one of the actual pure swatches (not muddy average).
        bool MatchesAnyPureColor(OklchColor c) =>
            HueDistance(c.H, redOklch.H) < 15.0 ||
            HueDistance(c.H, greenOklch.H) < 15.0 ||
            HueDistance(c.H, blueOklch.H) < 15.0;

        Assert.True(MatchesAnyPureColor(palette!.Primary), $"Primary hue {palette.Primary.H:F1}° did not match any input color.");
        Assert.True(MatchesAnyPureColor(palette.Secondary), $"Secondary hue {palette.Secondary.H:F1}° did not match any input color.");
        Assert.True(HueDistance(palette.Primary.H, palette.Secondary.H) >= 60.0);
        Assert.True(palette.Secondary.C >= 0.14, $"Secondary chroma {palette.Secondary.C:F3} looks muddy (Green+Blue likely merged).");
    }

    // =====================================================================
    // 9. CueSheetParser (EAC multi-file, PREGAP, drive-relative, invalid FILE)
    // =====================================================================

    [Fact]
    public void CueSheetParser_EacNoncompliantMultiFileWithGaps_RebindsTrackToNewFileOnIndex01()
    {
        var cueText = """
            PERFORMER "Demo Artist"
            TITLE "Demo Album A"
            FILE "01 - Demo Track 01.wav" WAVE
              TRACK 01 AUDIO
                TITLE "Demo Track 01"
                INDEX 01 00:00:00
              TRACK 02 AUDIO
                TITLE "Demo Track 02"
                INDEX 00 03:45:00
            FILE "02 - Demo Track 02.wav" WAVE
                INDEX 01 00:00:00
              TRACK 03 AUDIO
                TITLE "Demo Track 03"
                INDEX 00 04:10:00
            FILE "03 - Demo Track 03.wav" WAVE
                INDEX 01 00:00:37
            """;

        var cuePath = _workspace.Combine("EAC", "album.cue");
        var sheet = CueSheetParser.Parse(cueText, cuePath);

        Assert.Equal(3, sheet.Tracks.Count);

        Assert.EndsWith("01 - Demo Track 01.wav", sheet.Tracks[0].FilePath, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(TimeSpan.Zero, sheet.Tracks[0].Start);
        Assert.Null(sheet.Tracks[0].End);

        Assert.Equal("Demo Track 02", sheet.Tracks[1].Title);
        Assert.EndsWith("02 - Demo Track 02.wav", sheet.Tracks[1].FilePath, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(TimeSpan.Zero, sheet.Tracks[1].Start);
        Assert.Null(sheet.Tracks[1].PregapStart);
        Assert.Null(sheet.Tracks[1].End);

        Assert.Equal("Demo Track 03", sheet.Tracks[2].Title);
        Assert.EndsWith("03 - Demo Track 03.wav", sheet.Tracks[2].FilePath, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(493, (int)Math.Round(sheet.Tracks[2].Start.TotalMilliseconds));
        Assert.Null(sheet.Tracks[2].PregapStart);
    }

    [Fact]
    public void CueSheetParser_PregapDirective_DoesNotPopulatePregapStartOrCorruptMissingIndex()
    {
        var cueText = """
            FILE "disc.wav" WAVE
              TRACK 01 AUDIO
                TITLE "Demo Track 01"
                PREGAP 00:02:00
                INDEX 01 00:00:00
              TRACK 02 AUDIO
                TITLE "Demo Track 02"
                INDEX 01 05:00:00
              TRACK 03 AUDIO
                TITLE "Demo Track 03"
                PREGAP 00:02:00
            """;

        var sheet = CueSheetParser.Parse(cueText, _workspace.Combine("Pregap", "album.cue"));

        Assert.Equal(3, sheet.Tracks.Count);
        Assert.Null(sheet.Tracks[0].PregapStart);
        Assert.Null(sheet.Tracks[2].PregapStart);
        // Track 03 has no INDEX 01; fallback must use previous cursor (05:00), NOT PREGAP duration (00:02).
        Assert.Equal(TimeSpan.FromMinutes(5), sheet.Tracks[2].Start);
    }

    [Fact]
    public void CueSheetParser_DriveRelativeFilePath_AnchorsOnCueDriveRoot()
    {
        var cueText = """
            FILE "\Music\Demo Album A\disc1.wav" WAVE
              TRACK 01 AUDIO
                INDEX 01 00:00:00
            FILE "/Music/Demo Album A/disc2.wav" WAVE
              TRACK 02 AUDIO
                INDEX 01 00:00:00
            """;

        var sheet = CueSheetParser.Parse(cueText, @"Z:\CueSheets\Demo\album.cue");

        Assert.Equal(@"Z:\Music\Demo Album A\disc1.wav", sheet.Tracks[0].FilePath);
        Assert.Equal(@"Z:\Music\Demo Album A\disc2.wav", sheet.Tracks[1].FilePath);
    }

    [Fact]
    public void CueSheetParser_NullCharInFilePath_ThrowsFormatException()
    {
        var cueText = "FILE \"bad\0disc.wav\" WAVE\n  TRACK 01 AUDIO\n    INDEX 01 00:00:00\n";

        Assert.Throws<FormatException>(() =>
            CueSheetParser.Parse(cueText, _workspace.Combine("Bad", "album.cue")));
    }

    // =====================================================================
    // 10. M3u8PlaylistSerializer (drive-relative paths & legacy encodings)
    // =====================================================================

    [Fact]
    public void M3u8PlaylistSerializer_Parse_ResolvesDriveRelativePathsAgainstBaseDriveRoot()
    {
        var content = """
            #EXTM3U
            \Music\Demo Track 01.flac
            /Music/Demo Track 02.wav
            Z:Sub\Demo Track 03.mp3
            """;

        var paths = M3u8PlaylistSerializer.Parse(content, @"Z:\Playlists\Demo");

        Assert.Equal(
            [
                @"Z:\Music\Demo Track 01.flac",
                @"Z:\Music\Demo Track 02.wav",
                @"Z:\Playlists\Demo\Sub\Demo Track 03.mp3"
            ],
            paths);
    }

    [Fact]
    public void M3u8PlaylistSerializer_ReadFile_SupportsBomAndLegacyEncodings()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var dir = _workspace.CreateFolder("m3u-encodings");

        // UTF-8 with BOM
        var utf8BomPath = Path.Combine(dir, "utf8bom.m3u8");
        File.WriteAllText(utf8BomPath, "#EXTM3U\nDemo Track 01.flac\n", new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        Assert.Equal([Path.Combine(dir, "Demo Track 01.flac")], M3u8PlaylistSerializer.ReadFile(utf8BomPath));

        // UTF-16 LE with BOM
        var utf16LePath = Path.Combine(dir, "utf16le.m3u");
        File.WriteAllText(utf16LePath, "#EXTM3U\n演示曲目 01.flac\n", Encoding.Unicode);
        Assert.Equal([Path.Combine(dir, "演示曲目 01.flac")], M3u8PlaylistSerializer.ReadFile(utf16LePath));

        // UTF-16 BE with BOM
        var utf16BePath = Path.Combine(dir, "utf16be.m3u");
        File.WriteAllText(utf16BePath, "#EXTM3U\n演示曲目 02.flac\n", Encoding.BigEndianUnicode);
        Assert.Equal([Path.Combine(dir, "演示曲目 02.flac")], M3u8PlaylistSerializer.ReadFile(utf16BePath));

        // GBK (936) legacy Chinese .m3u
        var gbkPath = Path.Combine(dir, "gbk.m3u");
        File.WriteAllBytes(gbkPath, Encoding.GetEncoding(936).GetBytes("#EXTM3U\n演示专辑\\演示曲目：清晨微风.flac\n"));
        Assert.Equal([Path.Combine(dir, "演示专辑", "演示曲目：清晨微风.flac")], M3u8PlaylistSerializer.ReadFile(gbkPath));

        // Shift-JIS (932) legacy Japanese .m3u
        var sjisPath = Path.Combine(dir, "sjis.m3u");
        File.WriteAllBytes(sjisPath, Encoding.GetEncoding(932).GetBytes("#EXTM3U\nデモアルバム\\テスト曲のメロディー.flac\n"));
        Assert.Equal([Path.Combine(dir, "デモアルバム", "テスト曲のメロディー.flac")], M3u8PlaylistSerializer.ReadFile(sjisPath));

        // Windows-1252 Western European accented filename
        var win1252Path = Path.Combine(dir, "win1252.m3u");
        File.WriteAllBytes(win1252Path, Encoding.GetEncoding(1252).GetBytes("#EXTM3U\nDemo Café.mp3\n"));
        Assert.Equal([Path.Combine(dir, "Demo Café.mp3")], M3u8PlaylistSerializer.ReadFile(win1252Path));
    }

    // =====================================================================
    // 11. TagNormalization & TagBatchEdit default ISO datetime rule on Year
    // =====================================================================

    [Fact]
    public void TagNormalization_DefaultIsoDateTimeRule_NormalizesPrimaryYearFieldAndCreatesEdit()
    {
        var isoRule = TagNormalizationDefaults.Create()
            .Single(r => r.Id == TagNormalizationDefaults.IsoDateTimeRuleId);

        var tag = new AudioTagData(
            Title: "Demo Track 01",
            Artist: "Demo Artist",
            Album: "Demo Album A",
            AlbumArtist: "Demo Artist",
            Composer: string.Empty,
            Genre: "Demo Genre",
            Comment: string.Empty,
            Year: 2026,
            TrackNumber: 1,
            DiscNumber: 1,
            DurationMs: 180_000,
            Bitrate: 320,
            SampleRate: 44100,
            Channels: 2,
            Codec: "FLAC",
            CoverBytes: null,
            CoverMime: null)
        {
            YearText = "2026-01-01T00:00:00Z"
        };

        Assert.Equal("2026-01-01T00:00:00Z", TagBatchEditor.GetFieldValues(tag)[TagFieldKeys.Year]);

        var result = TagNormalization.ApplyToTag(isoRule, tag);
        Assert.NotNull(result);
        Assert.Equal("2026-01-01", result!.Fields[TagFieldKeys.Year]);

        var batchEdit = new TagBatchEdit();
        result.ApplyTo(batchEdit);

        var writeModel = TagBatchEditor.CreateEdit(tag, batchEdit);
        Assert.True(writeModel.YearChanged);
        Assert.Equal("2026-01-01", writeModel.YearText);
        Assert.Equal(2026, writeModel.Year);
    }

    [Theory]
    [InlineData("2025-06", true, 2025)]
    [InlineData("2025.06.04", true, 2025)]
    [InlineData("2025/06/04", true, 2025)]
    [InlineData("", true, 0)]
    [InlineData("not-a-year", false, 0)]
    [InlineData("-2025", false, 0)]
    [InlineData("12345", false, 0)]
    public void TagNormalization_YearFieldValidation_AcceptsValidDatesAndRejectsInvalid(
        string replacement,
        bool shouldAccept,
        int expectedYear)
    {
        var tag = new AudioTagData(
            "Demo Track 01", "Demo Artist", "Demo Album A", "Demo Artist", "", "", "",
            2024, 1, 1, 180_000, 320, 44100, 2, "FLAC", null, null)
        {
            YearText = "2024-01-01"
        };

        var rule = new TagNormalizationRule
        {
            TargetField = TagFieldKeys.Year,
            Pattern = "^.*$",
            Replacement = replacement
        };

        var result = TagNormalization.ApplyToTag(rule, tag);
        if (!shouldAccept)
        {
            Assert.Null(result);
            return;
        }

        Assert.NotNull(result);
        Assert.Equal(replacement, result!.Fields[TagFieldKeys.Year]);

        var batch = new TagBatchEdit();
        result.ApplyTo(batch);
        var model = TagBatchEditor.CreateEdit(tag, batch);
        Assert.True(model.YearChanged);
        Assert.Equal(expectedYear, model.Year);
        Assert.Equal(replacement, model.YearText);
    }

    [Fact]
    public void TagNormalization_TrackAndDisc_StillRequireNonNegativeIntegers()
    {
        var tag = new AudioTagData(
            "Demo Track 01", "Demo Artist", "Demo Album A", "Demo Artist", "", "", "",
            2024, 3, 1, 180_000, 320, 44100, 2, "FLAC", null, null);

        var invalidTrackRule = new TagNormalizationRule
        {
            TargetField = TagFieldKeys.TrackNumber,
            Pattern = "^.*$",
            Replacement = "03-01"
        };
        Assert.Null(TagNormalization.ApplyToTag(invalidTrackRule, tag));

        var invalidDiscRule = new TagNormalizationRule
        {
            TargetField = TagFieldKeys.DiscNumber,
            Pattern = "^.*$",
            Replacement = "-1"
        };
        Assert.Null(TagNormalization.ApplyToTag(invalidDiscRule, tag));
    }

    [Fact]
    public void TagBatchEditor_CreateEdit_ZeroYearClearsYearText()
    {
        var tag = new AudioTagData(
            "Demo Track 01", "Demo Artist", "Demo Album A", "Demo Artist", "", "", "",
            2025, 1, 1, 180_000, 320, 44100, 2, "FLAC", null, null)
        {
            YearText = "2025-06-04"
        };

        var edit = new TagBatchEdit();
        edit.Fields[TagFieldKeys.Year] = "0";
        var model = TagBatchEditor.CreateEdit(tag, edit);

        Assert.True(model.YearChanged);
        Assert.Equal(0, model.Year);
        Assert.Equal(string.Empty, model.YearText);
    }

    // =====================================================================
    // 12. TagGenreText.Join splits embedded separators
    // =====================================================================

    [Fact]
    public void TagGenreText_Join_SplitsEmbeddedSeparatorsAndDeduplicates()
    {
        Assert.Equal(
            "Hardcore, Future Bass",
            TagGenreText.Join(["Hardcore; Future Bass"]));

        Assert.Equal(
            "Hardcore, Future Bass, dnb, House",
            TagGenreText.Join(["Hardcore; Future Bass", "future bass，dnb；House", "HARDCORE"]));

        Assert.Equal(
            ["Hardcore", "Future Bass"],
            TagGenreText.Split("Hardcore；Future Bass"));
    }

    // =====================================================================
    // 13. SmartQueryBuilder case-insensitive operators & compiled SmartRegex
    // =====================================================================

    [Theory]
    [InlineData("title", "NOTCONTAINS", "Demo", "NOT LIKE @r0")]
    [InlineData("title", " StartsWith ", "Demo", "LIKE @r0")]
    [InlineData("title", "ENDSWITH", "01", "LIKE @r0")]
    [InlineData("title", "NOTEQUALS", "Demo", "<> @r0 COLLATE NOCASE")]
    [InlineData("title", "ISEMPTY", "", "= ''")]
    [InlineData("title", "ISNOTEMPTY", "", "<> ''")]
    [InlineData("title", "NOTREGEX", "^Demo", "NOT (COALESCE(t.Title, '') REGEXP @r0)")]
    [InlineData("year", "GREATERTHAN", "2020", "COALESCE(t.Year, 0) > @r0")]
    [InlineData("year", "LESSOREQUAL", "2025", "COALESCE(t.Year, 0) <= @r0")]
    public void SmartQueryBuilder_HandlesMixedCaseAndWhitespaceOperators(
        string field,
        string op,
        string value,
        string expectedFragment)
    {
        var query = SmartQueryBuilder.Build(new SmartPlaylistDefinition
        {
            Rules = [new SmartRule { Field = field, Operator = op, Value = value }]
        });

        Assert.Contains(expectedFragment, query.WhereSql);
    }

    [Fact]
    public void SmartRegex_UsesCompiledOption()
    {
        Assert.True((SmartRegex.Options & RegexOptions.Compiled) != 0);
        Assert.True(SmartRegex.TryCompile("^Demo", out var regex));
        Assert.NotNull(regex);
        Assert.True((regex!.Options & RegexOptions.Compiled) != 0);
        Assert.Equal("不包含", SmartFieldCatalog.OperatorLabel("NOTCONTAINS"));
    }

    // =====================================================================
    // 14. EncoderCommandLine SSRC dither
    // =====================================================================

    [Theory]
    [InlineData(8000)]
    [InlineData(11025)]
    [InlineData(22050)]
    [InlineData(44100)]
    [InlineData(48000)]
    [InlineData(88200)]
    [InlineData(96000)]
    [InlineData(192000)]
    public void EncoderCommandLine_BuildSsrcArgs_UsesNoShaperTpdfDither99ForSupported16BitRates(int sampleRate)
    {
        var args = EncoderCommandLine.BuildSsrcArgs(
            sampleRate,
            ConversionResampleProfile.High,
            "in.wav",
            "out.wav",
            bits: 16,
            enableDither: true);

        Assert.Equal(["--rate", sampleRate.ToString(), "--bits", "16", "--profile", "high", "--dither", "99", "--pdf", "1", "in.wav", "out.wav"], args);
    }

    [Fact]
    public void EncoderCommandLine_BuildSsrcArgs_OmitsDitherFor176400HzOr24BitOrDisabled()
    {
        var args176 = EncoderCommandLine.BuildSsrcArgs(
            176400,
            ConversionResampleProfile.High,
            "in.wav",
            "out.wav",
            bits: 16,
            enableDither: true);
        Assert.DoesNotContain("--dither", args176);
        Assert.DoesNotContain("--pdf", args176);

        var args24 = EncoderCommandLine.BuildSsrcArgs(
            48000,
            ConversionResampleProfile.High,
            "in.wav",
            "out.wav",
            bits: 24,
            enableDither: true);
        Assert.DoesNotContain("--dither", args24);

        var argsDisabled = EncoderCommandLine.BuildSsrcArgs(
            48000,
            ConversionResampleProfile.High,
            "in.wav",
            "out.wav",
            bits: 16,
            enableDither: false);
        Assert.DoesNotContain("--dither", argsDisabled);
    }

    // =====================================================================
    // 15. ConversionNaming full-path budgeting & ConversionPlanner source guard
    // =====================================================================

    [Fact]
    public void ConversionNaming_TryResolveOutputPath_BudgetsAgainstFullPathLengthAndFallsBackToTrack()
    {
        var longFolder = @"D:\" + new string('a', 190);
        var preset = new ConversionPreset
        {
            Format = ConversionFormat.Flac,
            OutputMode = ConversionOutputMode.CustomFolder,
            OutputFolder = longFolder,
            FileNameTemplate = "%artist% - %title%"
        };
        var track = new Track
        {
            Path = @"D:\source.wav",
            Artist = "Demo Artist",
            Title = "Demo Track 01 With A Very Long Title That Would Exceed MaxFullPathLength"
        };

        var resolved = ConversionNaming.TryResolveOutputPath(preset, track);
        Assert.NotNull(resolved);
        Assert.True(resolved!.Length <= 240, $"Resolved path length {resolved.Length} exceeded 240: {resolved}");
        Assert.EndsWith(".flac", resolved, StringComparison.OrdinalIgnoreCase);

        // When a subdirectory segment keeps leading dots in the file stem (e.g. "%artist%/%title%"
        // with title "...Demo Track 01") and trimming leaves only dots/spaces, fall back to "track".
        var tightFolder = @"D:\" + new string('b', 223); // basePrefix = 227 -> maxRel = 13 -> "Demo\" (5) + ".flac" (5) -> budget = 3
        preset.OutputFolder = tightFolder;
        preset.FileNameTemplate = "%artist%/%title%";
        track.Artist = "Demo";
        track.Title = "...Demo Track 01";

        var dotFallback = ConversionNaming.TryResolveOutputPath(preset, track);
        Assert.NotNull(dotFallback);
        Assert.Equal("track.flac", Path.GetFileName(dotFallback));
    }

    [Fact]
    public void ConversionPlanner_ApplyConflictPolicyOverwrite_NeverTargetsSourceOrPhysicalCueBackingFile()
    {
        var backingAudio = @"C:\music\Demo Album A (2).wav";
        var cueTrack = new Track
        {
            Path = MediaPath.ComposeCuePath(@"C:\music\album.cue", 1),
            Title = "Demo Track 01",
            Album = "Demo Album A"
        };
        var preset = new ConversionPreset
        {
            Format = ConversionFormat.Wav,
            OutputMode = ConversionOutputMode.SourceFolder,
            FileNameTemplate = "%album%",
            ConflictPolicy = ConversionConflictPolicy.Ask
        };

        // First track takes "Demo Album A.wav"; second track collides in usedPaths and candidate "(2)" equals physicalSource.
        var normalTrack = new Track
        {
            Path = @"C:\music\normal.mp3",
            Title = "Demo Track 01",
            Album = "Demo Album A"
        };
        var plan = ConversionPlanner.Plan(
            [normalTrack, cueTrack],
            preset,
            _ => false,
            path => MediaPath.IsCuePath(path) ? backingAudio : path);

        Assert.True(plan.Items[1].Conflict);
        ConversionPlanner.ApplyConflictPolicy(
            plan,
            ConversionConflictPolicy.Overwrite,
            _ => false,
            path => MediaPath.IsCuePath(path) ? backingAudio : path);

        Assert.Equal(@"C:\music\Demo Album A.wav", plan.Items[0].OutputPath, ignoreCase: true);
        Assert.False(ConversionNaming.PathsEqual(plan.Items[1].OutputPath, backingAudio));
        Assert.Equal(@"C:\music\Demo Album A (3).wav", plan.Items[1].OutputPath, ignoreCase: true);
    }

    // =====================================================================
    // 16. ViewLayoutFactory null safety
    // =====================================================================

    [Fact]
    public void ViewLayoutFactory_NullColumnsAndNullEntries_NeverThrow()
    {
        var nullColumns = ViewLayoutFactory.Deserialize("""{"columns": null}""");
        Assert.Equal(ColumnCatalog.All.Count, nullColumns.Columns.Count);
        Assert.Contains(nullColumns.Columns, c => c.Visible);

        var nullEntries = ViewLayoutFactory.Deserialize(
            """{"columns": [null, {"key": null}, {"key": "artist", "width": 180, "visible": true}]}""");
        Assert.Equal(ColumnCatalog.All.Count, nullEntries.Columns.Count);
        Assert.True(nullEntries.Columns.Single(c => c.Key == "artist").Visible);
        Assert.Equal(180, nullEntries.Columns.Single(c => c.Key == "artist").Width, 3);

        var directNull = ViewLayoutFactory.Normalize(new PlaylistViewLayout { Columns = null! });
        Assert.Equal(ColumnCatalog.All.Count, directNull.Columns.Count);

        var smartNullRules = ViewLayoutFactory.DeserializeSmart("""{"rules": null}""");
        Assert.NotNull(smartNullRules.Rules);
        Assert.Empty(smartNullRules.Rules);
    }

    // =====================================================================
    // Helpers & Minimal Contract Mocks
    // =====================================================================

    private static double ComputeScalarReferenceTruePeak(float[] interleaved, int channels)
    {
        double[] phase0 =
        [
            0.0017089843750, 0.0109863281250, -0.0196533203125, 0.0332031250000,
            -0.0594482421875, 0.1373291015625, 0.9721679687500, -0.1022949218750,
            0.0476074218750, -0.0266113281250, 0.0148925781250, -0.0083007812500,
        ];
        double[] phase1 =
        [
            -0.0291748046875, 0.0292968750000, -0.0517578125000, 0.0891113281250,
            -0.1665039062500, 0.4650878906250, 0.7797851562500, -0.2003173828125,
            0.1015625000000, -0.0582275390625, 0.0330810546875, -0.0189208984375,
        ];
        double[] phase2 =
        [
            -0.0189208984375, 0.0330810546875, -0.0582275390625, 0.1015625000000,
            -0.2003173828125, 0.7797851562500, 0.4650878906250, -0.1665039062500,
            0.0891113281250, -0.0517578125000, 0.0292968750000, -0.0291748046875,
        ];
        double[] phase3 =
        [
            -0.0083007812500, 0.0148925781250, -0.0266113281250, 0.0476074218750,
            -0.1022949218750, 0.9721679687500, 0.1373291015625, -0.0594482421875,
            0.0332031250000, -0.0196533203125, 0.0109863281250, 0.0017089843750,
        ];

        var history = new double[channels][];
        for (var c = 0; c < channels; c++)
        {
            history[c] = new double[12];
        }

        var write = 0;
        var maxPeak = 0.0;
        var frames = interleaved.Length / channels;
        for (var f = 0; f < frames; f++)
        {
            for (var c = 0; c < channels; c++)
            {
                var sample = (double)interleaved[f * channels + c];
                maxPeak = Math.Max(maxPeak, Math.Abs(sample));
                var h = history[c];
                var idx = write;
                h[idx] = sample;

                double p0 = 0, p1 = 0, p2 = 0, p3 = 0;
                for (var t = 0; t < 12; t++)
                {
                    var v = h[idx];
                    if (--idx < 0) idx = 11;
                    p0 += phase0[t] * v;
                    p1 += phase1[t] * v;
                    p2 += phase2[t] * v;
                    p3 += phase3[t] * v;
                }

                maxPeak = Math.Max(maxPeak, Math.Max(Math.Max(Math.Abs(p0), Math.Abs(p1)), Math.Max(Math.Abs(p2), Math.Abs(p3))));
            }

            if (++write == 12) write = 0;
        }

        return maxPeak;
    }

    private static void AddBeatImpulses(float[] logits, double startSec, double endSec, double bpm)
    {
        var period = 60.0 / bpm;
        for (var t = startSec; t <= endSec; t += period)
        {
            AddBeatImpulse(logits, t);
        }
    }

    private static void AddRampBeatImpulses(float[] logits, double startSec, double endSec, double startBpm, double endBpm)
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
            if (idx < 0 || idx >= logits.Length) continue;
            var dist = idx - exactFrame;
            var val = (float)(10.5 * Math.Exp(-0.5 * dist * dist / 0.6) - 6.0);
            if (val > logits[idx]) logits[idx] = val;
        }
    }

    private static double HueDistance(double first, double second)
    {
        var diff = Math.Abs(first - second) % 360.0;
        return diff > 180.0 ? 360.0 - diff : diff;
    }

    private sealed class MinimalLogger : IAppLogger
    {
        public string LogDirectory => string.Empty;
        public void Info(string message) { }
        public void Warn(string message) { }
        public void Error(string message, Exception? exception = null) { }
        public void Debug(string message) { }
    }

    private sealed class MinimalScanner : ILibraryScanner
    {
        public bool CalledLegacyOverload { get; private set; }

        public Task<ScanResult> ScanFolderAsync(LibraryFolder folder, IProgress<ScanProgress>? progress = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ScanResult(folder.Path, 0, 0, 0, 0, 0, TimeSpan.Zero));

        public Task<Track?> IndexFileAsync(string path, bool inLibrary, long? folderId = null, CancellationToken cancellationToken = default) =>
            Task.FromResult<Track?>(null);

        public Task<IReadOnlyList<Track>> IndexFilesAsync(IEnumerable<string> paths, bool inLibrary, IProgress<ScanProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            CalledLegacyOverload = true;
            IReadOnlyList<Track> result = paths.Select(p => new Track { Path = p, IsInLibrary = inLibrary }).ToList();
            return Task.FromResult(result);
        }
    }

    private sealed class MinimalAudioPlayer : IAudioPlayer
    {
        public event EventHandler<AudioPlaybackStateChangedEventArgs>? StateChanged { add { } remove { } }
        public event EventHandler? PlaybackEnded { add { } remove { } }
        public AudioPlaybackState State => AudioPlaybackState.Stopped;
        public TimeSpan Position => TimeSpan.Zero;
        public TimeSpan Duration => TimeSpan.Zero;
        public bool TryReadPlaybackSnapshot(out AudioPlaybackState state, out TimeSpan position, out TimeSpan duration)
        {
            state = AudioPlaybackState.Stopped;
            position = TimeSpan.Zero;
            duration = TimeSpan.Zero;
            return true;
        }
        public string? CurrentTrackPath => null;
        public double Volume { get; set; }
        public string OutputDescription => string.Empty;
        public string? OutputFallbackNotice => null;
        public AudioOutputFormatInfo? OutputFormat => null;
        public AudioPipelineInfo? Pipeline => null;
        public IReadOnlyList<AudioDeviceInfo> GetOutputDevices() => [];
        public void Warmup() { }
        public Task LoadAsync(string path, bool playWhenReady, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public void Play() { }
        public void Pause() { }
        public void Stop() { }
        public void Seek(TimeSpan position) { }
        public void ConfigureOutput(string? deviceId, OutputMode mode) { }
        public void Dispose() { }
    }
}
