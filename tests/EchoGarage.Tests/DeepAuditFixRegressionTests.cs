using System.Text;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Threading;
using EchoGarage.App;
using EchoGarage.App.Services;
using EchoGarage.App.ViewModels;
using EchoGarage.Core.Abstractions;
using EchoGarage.Core.Models;
using EchoGarage.Core.Services;
using EchoGarage.Infrastructure.Audio;
using EchoGarage.Infrastructure.Caching;
using EchoGarage.Infrastructure.Configuration;
using EchoGarage.Infrastructure.Conversion;
using EchoGarage.Infrastructure.Cue;
using EchoGarage.Infrastructure.Data;
using EchoGarage.Infrastructure.Library;
using EchoGarage.Infrastructure.Logging;
using EchoGarage.Infrastructure.Tagging;
using EchoGarage.Infrastructure.WebTags;
using EchoGarage.Infrastructure.Windows;
using Microsoft.Data.Sqlite;
using NAudio.Wave;

namespace EchoGarage.Tests;

/// <summary>
/// 针对深度全面检查（Audio / Native / Data / Cache / Config / WebTags / WPF UI）所修补的回归测试集合。
/// 所有示例曲目、专辑、艺术家与路径均使用 dummy 演示值。
/// </summary>
public sealed class DeepAuditFixRegressionTests
{
    private static readonly byte[] OneByOnePngBytes = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==");

    // =====================================================================
    // 1. Audio / Loudness / Mel / Waveform / CUE / Stats / Conversion
    // =====================================================================

    [Theory]
    [InlineData(8000)]
    [InlineData(16000)]
    [InlineData(48000)]
    public void LoudnessMeter_RlbFilterAtLowAndStandardRates_Matches1kHzReference(int sampleRate)
    {
        // 先直接校验 RLB 高通在 1 kHz 通带的幅度增益（修复前 8 kHz 处偏高约 +2 dB，修复后应稳定在 ~0 dB）。
        var rlb = LoudnessMeter.DesignKWeighting(sampleRate).RlbFilter;
        var w = 2.0 * Math.PI * 1000.0 / sampleRate;
        var z1 = new System.Numerics.Complex(Math.Cos(-w), Math.Sin(-w));
        var z2 = z1 * z1;
        var num = rlb.B0 + rlb.B1 * z1 + rlb.B2 * z2;
        var den = 1.0 + rlb.A1 * z1 + rlb.A2 * z2;
        var rlbGainDb = 20.0 * Math.Log10((num / den).Magnitude);
        Assert.InRange(rlbGainDb, -0.10, 0.05);

        // ITU-R BS.1770-5：997 Hz 正弦波峰值 1.0（-3.0103 dBFS RMS）在单声道 48 kHz 下应约为 -3.01 LUFS；
        // 修复前 RLB 高通未按 d48/d 归一化，8 kHz/16 kHz 会出现 ~0.8–2.1 dB 系统偏差。
        var meter = new LoudnessMeter(sampleRate, [1.0], enableTruePeak: false);
        var totalSamples = sampleRate * 2;
        var buffer = new float[totalSamples];
        const double freq = 997.0;
        for (var i = 0; i < totalSamples; i++)
        {
            buffer[i] = (float)Math.Sin(2.0 * Math.PI * freq * i / sampleRate);
        }

        meter.Process(buffer, totalSamples);
        var result = meter.Complete(TimeSpan.FromSeconds(2));

        Assert.NotNull(result.IntegratedLufs);
        Assert.InRange(result.IntegratedLufs!.Value, -3.30, -2.85);
    }

    [Fact]
    public void MelSpectrogramMath_ComputeWindowSlice_MatchesFullBufferCompute()
    {
        // 验证 30 秒滑窗流式 Mel 提取与全量数组版本在起点、中间段与末尾（reflect padding）完全等价。
        const int sampleCount = 22050 * 4 + 317; // 约 4.01 秒，故意不对齐 hop
        var samples = new float[sampleCount];
        for (var i = 0; i < sampleCount; i++)
        {
            var t = (double)i / MelSpectrogramMath.SampleRate;
            samples[i] = (float)(0.5 * Math.Sin(2.0 * Math.PI * 220.0 * t)
                + 0.3 * Math.Sin(2.0 * Math.PI * 1760.0 * t)
                + 0.2 * Math.Cos(2.0 * Math.PI * 5200.0 * t));
        }

        var (expected, totalFrames) = MelSpectrogramMath.Compute(samples);
        var actual = new float[totalFrames * MelSpectrogramMath.NumMels];
        var re = new double[MelSpectrogramMath.FftSize];
        var im = new double[MelSpectrogramMath.FftSize];
        var mag = new double[MelSpectrogramMath.NumFreqBins];

        const int chunkFrames = 37;
        for (var startFrame = 0; startFrame < totalFrames; startFrame += chunkFrames)
        {
            var count = Math.Min(chunkFrames, totalFrames - startFrame);
            var minSample = Math.Max(0, startFrame * MelSpectrogramMath.HopLength - MelSpectrogramMath.HalfFft);
            var maxSampleExclusive = Math.Min(
                sampleCount,
                (startFrame + count - 1) * MelSpectrogramMath.HopLength + MelSpectrogramMath.HalfFft + MelSpectrogramMath.FftSize);
            var windowSlice = samples.AsSpan(minSample, maxSampleExclusive - minSample);
            var isEnd = maxSampleExclusive == sampleCount;

            MelSpectrogramMath.ComputeWindowSlice(
                windowSlice,
                windowGlobalStart: minSample,
                totalStreamSamples: sampleCount,
                isEndOfStream: isEnd,
                startFrame: startFrame,
                frameCount: count,
                output: actual.AsSpan(startFrame * MelSpectrogramMath.NumMels, count * MelSpectrogramMath.NumMels),
                re: re,
                im: im,
                mag: mag);
        }

        var maxDiff = 0f;
        for (var i = 0; i < expected.Length; i++)
        {
            var diff = MathF.Abs(expected[i] - actual[i]);
            if (diff > maxDiff)
            {
                maxDiff = diff;
            }
        }

        Assert.True(maxDiff < 1e-5f, $"Streaming Mel spectrogram diverged: maxDiff={maxDiff:E3}");
    }

    [Fact]
    public async Task WaveformAnalyzer_HighSampleRate96kHz_DecimatesAndProducesExpectedColumns()
    {
        using var workspace = new TempWorkspace();
        var wavPath = TestAudio.CreateWav(workspace.Combine("hi-res-96k.wav"), seconds: 2, sampleRate: 96000, frequency: 440);
        var analyzer = new WaveformAnalyzer();

        var peaks = await analyzer.AnalyzeAsync(wavPath);

        Assert.True(peaks.IsComplete);
        Assert.Equal(2000, (int)Math.Round(peaks.Duration.TotalMilliseconds));
        Assert.InRange(peaks.ColumnCount, 95, 105); // 2 s * 50 cols/s
        Assert.Contains(peaks.Height, h => h > 0);
    }

    [Fact]
    public async Task WaveformService_TransientFailure_AllowsRetryWhenSourceFileChanges()
    {
        using var workspace = new TempWorkspace();
        var audioPath = TestAudio.CreateWav(workspace.Combine("transient.wav"), seconds: 1, sampleRate: 44100);
        var logger = new AuditTestLogger();
        var analyzer = new FlakyWaveformAnalyzer();
        var service = new WaveformService(analyzer, new NullWaveformCache(), logger);

        // 首次失败：进入短期负缓存。
        var first = await service.GetAsync(audioPath);
        Assert.Null(first);
        Assert.Equal(1, analyzer.Calls);

        // 同一修改戳冷却期内直接命中负缓存，不重复触发分析器。
        var second = await service.GetAsync(audioPath);
        Assert.Null(second);
        Assert.Equal(1, analyzer.Calls);

        // 修改文件时间戳后，负缓存立即失效并允许重试成功。
        File.SetLastWriteTimeUtc(audioPath, File.GetLastWriteTimeUtc(audioPath).AddSeconds(5));
        analyzer.ShouldFail = false;

        var third = await service.GetAsync(audioPath);
        Assert.NotNull(third);
        Assert.True(third.IsComplete);
        Assert.Equal(2, analyzer.Calls);
    }

    [Fact]
    public void CueSegmentReader_OpenEndedFinalTrack_ReadsPastInitialDurationToPhysicalEof()
    {
        // 模拟有损音频初始估算时长短于实际物理样本总数的场景：末轨（openEnded: true）不得在估算终点被截断。
        var inner = new UnderestimatedAudioReader(sampleRate: 44100, channels: 2, reportedSeconds: 2.0, actualSeconds: 2.5);
        using var reader = new CueSegmentReader(inner, start: TimeSpan.FromSeconds(1.0), duration: null, openEnded: true);

        var totalSamples = 0;
        var buffer = new float[4096];
        int read;
        while ((read = reader.Read(buffer, 0, buffer.Length)) > 0)
        {
            totalSamples += read;
        }

        // 从 1.0 s 读到真实 2.5 s 物理 EOF = 1.5 s * 44100 * 2
        Assert.Equal((int)(1.5 * 44100 * 2), totalSamples);
    }

    [Fact]
    public async Task PlaybackDurationStats_MidnightRollover_SplitsContinuouslyAndZeroesPausedDay()
    {
        using var workspace = new TempWorkspace();
        var paths = new AppPaths(workspace.Combine("state"));
        paths.EnsureCreated();
        var logger = new AuditTestLogger();

        var localNow = new DateTime(2026, 12, 18, 23, 59, 50, DateTimeKind.Local);
        var utcNow = new DateTime(2026, 12, 18, 15, 59, 50, DateTimeKind.Utc);

        using var service = new JsonPlaybackDurationStatsService(
            paths,
            logger,
            localNowProvider: () => localNow,
            utcNowProvider: () => utcNow,
            settleInterval: TimeSpan.FromHours(1),
            periodicFlushInterval: TimeSpan.FromHours(1),
            pauseFlushDebounce: TimeSpan.FromHours(1));

        // 1) 在 23:59:50 播放 5 秒并暂停；次日 00:05:00 才结算 -> 全部归入 day1，day2 应为 0。
        service.NotifyPlaybackStateChanged(AudioPlaybackState.Playing);
        service.RecordRenderedTicks(TimeSpan.FromSeconds(5).Ticks);
        service.NotifyPlaybackStateChanged(AudioPlaybackState.Paused);

        localNow = new DateTime(2026, 12, 19, 0, 5, 0, DateTimeKind.Local);
        utcNow = utcNow.AddMinutes(5).AddSeconds(10);
        service.FlushImmediately();

        var afterPause = await service.GetSummaryAsync();
        Assert.Equal(5000, afterPause.TotalDurationMs);
        Assert.Equal(0, afterPause.TodayDurationMs);
        Assert.Equal(1, afterPause.ActiveDays);

        // 2) 从 23:59:58 跨零点连续播放 5 秒到次日 00:00:03 -> 2 秒归 day2，3 秒归 day3。
        localNow = new DateTime(2026, 12, 19, 23, 59, 58, DateTimeKind.Local);
        utcNow = utcNow.AddHours(23).AddMinutes(54).AddSeconds(58);
        service.NotifyPlaybackStateChanged(AudioPlaybackState.Playing);

        localNow = new DateTime(2026, 12, 20, 0, 0, 3, DateTimeKind.Local);
        utcNow = utcNow.AddSeconds(5);
        service.RecordRenderedTicks(TimeSpan.FromSeconds(5).Ticks);
        service.FlushImmediately();

        var afterCross = await service.GetSummaryAsync();
        Assert.Equal(10_000, afterCross.TotalDurationMs);
        Assert.Equal(3000, afterCross.TodayDurationMs);
        Assert.Equal(3, afterCross.ActiveDays);
    }

    [Fact]
    public void AudioConverter_CreateTagCopy_ForwardsAdditionalTagsAndStripsLoudnessOnGain()
    {
        var tags = new AudioTagData(
            Title: "Demo Track 01",
            Artist: "Demo Artist",
            Album: "Demo Album A",
            AlbumArtist: "Demo Artist",
            Composer: "Demo Composer",
            Genre: "Electronic",
            Comment: "Demo Comment",
            Year: 2025,
            TrackNumber: 1,
            DiscNumber: 1,
            DurationMs: 2000,
            Bitrate: 1000,
            SampleRate: 44100,
            Channels: 2,
            Codec: "FLAC",
            CoverBytes: null,
            CoverMime: null)
        {
            YearText = "2025-01-15",
            AdditionalTags =
            [
                new AudioTagEntry("ISRC", "JPXX02500001") { Kind = AdditionalTagKinds.Xiph, Key = "ISRC" },
                new AudioTagEntry("REPLAYGAIN_TRACK_GAIN", "-6.50 dB") { Kind = AdditionalTagKinds.Xiph, Key = "REPLAYGAIN_TRACK_GAIN" },
                new AudioTagEntry("iTunNORM", "00000100") { Kind = AdditionalTagKinds.AppleFreeform, Key = "com.apple.iTunes:iTunNORM" },
                new AudioTagEntry("R128_TRACK_GAIN", "-512") { Kind = AdditionalTagKinds.Xiph, Key = "R128_TRACK_GAIN" },
                new AudioTagEntry("CATALOGNUMBER", "DEMO-001") { Kind = AdditionalTagKinds.Xiph, Key = "CATALOGNUMBER" }
            ]
        };

        var plainCopy = AudioConverter.CreateTagCopy(tags, copyCover: false, stripLoudnessTags: false);
        Assert.Equal(5, plainCopy.AdditionalTagChanges.Count);

        var gainCopy = AudioConverter.CreateTagCopy(tags, copyCover: false, stripLoudnessTags: true);
        Assert.Equal(2, gainCopy.AdditionalTagChanges.Count);
        Assert.Contains(gainCopy.AdditionalTagChanges, c => c.Key == "ISRC" && c.Value == "JPXX02500001");
        Assert.Contains(gainCopy.AdditionalTagChanges, c => c.Key == "CATALOGNUMBER" && c.Value == "DEMO-001");
        Assert.DoesNotContain(gainCopy.AdditionalTagChanges, c => c.Key.Contains("REPLAYGAIN", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(gainCopy.AdditionalTagChanges, c => c.Key.Contains("iTunNORM", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(gainCopy.AdditionalTagChanges, c => c.Key.Contains("R128_", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void CueSheetParser_ParsesRemDiscNumberAndCatalog()
    {
        const string cueText = """
            CATALOG 0012345678901
            REM GENRE "Electronic"
            REM DATE 2025
            REM DISCNUMBER 2
            PERFORMER "Demo Artist"
            TITLE "Demo Album A"
            FILE "demo-disc.wav" WAVE
              TRACK 01 AUDIO
                TITLE "Demo Track 01"
                INDEX 01 00:00:00
            """;

        var sheet = CueSheetParser.Parse(cueText, @"D:\DemoMusic\Demo Album A\disc2.cue");

        Assert.Equal(2, sheet.DiscNumber);
        Assert.Equal("0012345678901", sheet.Catalog);
        Assert.False(sheet.IsSplitTrackSheet);
    }

    // =====================================================================
    // 2. Data / CUE / SQLite / Tagging / Cache / Config / WebTags / Files
    // =====================================================================

    [Fact]
    public async Task LibraryScanner_SplitTrackMultiFileCue_IndexesStandaloneAudioInsteadOfHijacking()
    {
        using var workspace = new TempWorkspace();
        var albumDir = workspace.Combine("Demo Album Split");
        var track1 = TestAudio.CreateWav(Path.Combine(albumDir, "01.wav"), seconds: 1);
        var track2 = TestAudio.CreateWav(Path.Combine(albumDir, "02.wav"), seconds: 1);
        var cuePath = Path.Combine(albumDir, "Demo Album A.cue");
        File.WriteAllText(cuePath, """
            PERFORMER "Demo Artist"
            TITLE "Demo Album A"
            FILE "01.wav" WAVE
              TRACK 01 AUDIO
                TITLE "Demo Track 01"
                INDEX 01 00:00:00
            FILE "02.wav" WAVE
              TRACK 02 AUDIO
                TITLE "Demo Track 02"
                INDEX 01 00:00:00
            """, Encoding.UTF8);

        var sheet = CueSheetParser.Parse(File.ReadAllText(cuePath), cuePath);
        Assert.True(sheet.IsSplitTrackSheet);

        var paths = new AppPaths(workspace.Combine("state"));
        paths.EnsureCreated();
        var logger = new AuditTestLogger();
        var db = new SqliteDatabase(paths, logger);
        await db.InitializeAsync();
        var repo = new SqliteLibraryRepository(db, logger);
        var tags = new TagLibTagService(logger);
        var cueRegistry = new CueSheetRegistry(logger);
        var scanner = new LibraryScanner(repo, tags, logger, cueRegistry);

        // 监听器辅助查找不得把分轨独立文件误判为被 CUE 独占。
        Assert.Empty(cueRegistry.FindCueSheetsForAudio(track1));

        var folder = await repo.AddFolderAsync(albumDir);
        await scanner.ScanFolderAsync(folder);
        var indexed = await repo.GetLibraryTracksAsync(folder.Id);

        Assert.Equal(2, indexed.Count);
        Assert.DoesNotContain(indexed, t => MediaPath.IsCuePath(t.Path));
        Assert.Contains(indexed, t => string.Equals(t.Path, PathUtil.Normalize(track1), StringComparison.OrdinalIgnoreCase));
        Assert.Contains(indexed, t => string.Equals(t.Path, PathUtil.Normalize(track2), StringComparison.OrdinalIgnoreCase));

        SqliteConnection.ClearAllPools();
    }

    [Fact]
    public void CueSheetRegistry_ExistsDoesNotProbeLockedAudio_AndThrottlesMissingWarnings()
    {
        using var workspace = new TempWorkspace();
        var logger = new AuditTestLogger();
        var registry = new CueSheetRegistry(logger);

        // 1) 音频文件被独占锁定时，Exists() 仅做物理存在检查而不触发 TagLib/FFmpeg 探测。
        var lockedDir = workspace.Combine("LockedAlbum");
        var lockedWav = TestAudio.CreateWav(Path.Combine(lockedDir, "disc.wav"), seconds: 1);
        var lockedCue = Path.Combine(lockedDir, "disc.cue");
        File.WriteAllText(lockedCue, """
            TITLE "Demo Album A"
            FILE "disc.wav" WAVE
              TRACK 01 AUDIO
                TITLE "Demo Track 01"
                INDEX 01 00:00:00
            """, Encoding.UTF8);

        using (var exclusiveLock = new FileStream(lockedWav, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var virtualPath = MediaPath.ComposeCuePath(lockedCue, 1);
            Assert.True(registry.Exists(virtualPath));
        }

        // 2) 缺失音频的 CUE 重复加载只输出一次 Warn，不刷爆日志。
        var missingDir = workspace.Combine("MissingAlbum");
        Directory.CreateDirectory(missingDir);
        var missingCue = Path.Combine(missingDir, "missing.cue");
        File.WriteAllText(missingCue, """
            TITLE "Demo Album B"
            FILE "nonexistent.wav" WAVE
              TRACK 01 AUDIO
                TITLE "Demo Track 01"
                INDEX 01 00:00:00
            """, Encoding.UTF8);

        logger.Warnings.Clear();
        _ = registry.LoadTracks(missingCue);
        _ = registry.LoadTracks(missingCue);
        _ = registry.LoadTracks(missingCue);

        Assert.Single(logger.Warnings, w => w.Contains("nonexistent.wav", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void SmartQueryBuilder_RejectsNonFiniteNumbers_AndUnicodeLikeMatchesCaseAndNulls()
    {
        // 非有限数（NaN / Infinity）会被忽略跳过，不得作为参数写入 SQLite。
        var nanQuery = SmartQueryBuilder.Build(new SmartPlaylistDefinition
        {
            Rules = [new SmartRule { Field = "durationSeconds", Operator = "greaterThan", Value = "NaN" }]
        });
        Assert.Empty(nanQuery.Parameters);
        Assert.Equal("t.IsInLibrary = 1 AND t.IsMissing = 0", nanQuery.WhereSql);

        var infQuery = SmartQueryBuilder.Build(new SmartPlaylistDefinition
        {
            Rules = [new SmartRule { Field = "durationSeconds", Operator = "lessThan", Value = "Infinity" }]
        });
        Assert.Empty(infQuery.Parameters);
        Assert.Equal("t.IsInLibrary = 1 AND t.IsMissing = 0", infQuery.WhereSql);

        var validQuery = SmartQueryBuilder.Build(new SmartPlaylistDefinition
        {
            Rules = [new SmartRule { Field = "durationSeconds", Operator = "greaterThan", Value = "120" }]
        });
        Assert.Single(validQuery.Parameters);
        Assert.Equal(120.0, validQuery.Parameters["@r0"]);

        // Unicode LIKE 折叠（带音调字符）与 SQL NULL 三值语义。
        Assert.Equal(true, SqliteDatabase.MatchUnicodeLike("%CAFÉ%", "Demo Café Track", escape: null));
        Assert.Equal(true, SqliteDatabase.MatchUnicodeLike("demo!_%", "Demo_Track", escape: "!"));
        Assert.Equal(false, SqliteDatabase.MatchUnicodeLike("demo!_%", "DemoXTrack", escape: "!"));
        Assert.Null(SqliteDatabase.MatchUnicodeLike(null, "Demo", escape: null));
        Assert.Null(SqliteDatabase.MatchUnicodeLike("%Demo%", null, escape: null));
    }

    [Fact]
    public async Task SqliteLibraryRepository_UpdateTrackPath_HandlesCaseRenameCollisionGuardAndBlankAlbumCoverKey()
    {
        using var workspace = new TempWorkspace();
        var paths = new AppPaths(workspace.Combine("state"));
        paths.EnsureCreated();
        var logger = new AuditTestLogger();
        var db = new SqliteDatabase(paths, logger);
        await db.InitializeAsync();
        var repo = new SqliteLibraryRepository(db, logger);
        var playlists = new SqlitePlaylistRepository(db, logger);

        var folder = await repo.AddFolderAsync(workspace.Combine("Music"));
        var blankAlbumOld = PathUtil.Normalize(workspace.Combine("Music", "demo_01.wav"));
        var blankAlbumNew = PathUtil.Normalize(workspace.Combine("Music", "demo_01_renamed.wav"));
        var existingTarget = PathUtil.Normalize(workspace.Combine("Music", "existing.wav"));
        var ghostSource = PathUtil.Normalize(workspace.Combine("Music", "never_in_db.wav"));

        var t1 = new Track
        {
            Path = blankAlbumOld,
            FolderId = folder.Id,
            IsInLibrary = true,
            Title = "Demo Track 01",
            Artist = "Demo Artist",
            Album = string.Empty,
            AlbumArtist = string.Empty,
            DurationMs = 10_000,
            CoverKey = CoverKeyFactory.ForTrack(blankAlbumOld, string.Empty, string.Empty)
        };
        var t2 = new Track
        {
            Path = existingTarget,
            FolderId = folder.Id,
            IsInLibrary = true,
            Title = "Demo Track 02",
            Artist = "Demo Artist",
            Album = "Demo Album A",
            AlbumArtist = "Demo Artist",
            DurationMs = 12_000,
            CoverKey = CoverKeyFactory.ForTrack(existingTarget, "Demo Album A", "Demo Artist")
        };
        await repo.UpsertTracksAsync([t1, t2]);

        var pl = await playlists.CreatePlaylistAsync("Demo Playlist", PlaylistKind.Normal, null);
        await playlists.AddPlaylistItemsAsync(pl.Id, [t1]);

        // 1) 未入库源路径尝试迁移到已入库目标路径：不得误删目标行。
        await repo.UpdateTrackPathAsync(ghostSource, existingTarget, folder.Id);
        Assert.NotNull(await repo.GetTrackByPathAsync(existingTarget));

        // 2) 仅大小写改名：应更新存储路径大小写而不误删自身。
        var casedTarget = PathUtil.Normalize(workspace.Combine("Music", "EXISTING.WAV"));
        await repo.UpdateTrackPathAsync(existingTarget, casedTarget, folder.Id);
        var loadedCased = await repo.GetTrackByPathAsync(casedTarget);
        Assert.NotNull(loadedCased);
        Assert.Equal(casedTarget, loadedCased.Path);

        // 3) 空专辑曲目改名：必须重算 tracks.CoverKey 与 playlist_items.CoverKeySnapshot。
        await repo.UpdateTrackPathAsync(blankAlbumOld, blankAlbumNew, folder.Id);
        var expectedNewKey = CoverKeyFactory.ForTrack(blankAlbumNew, string.Empty, string.Empty);
        var loadedRenamed = await repo.GetTrackByPathAsync(blankAlbumNew);
        Assert.NotNull(loadedRenamed);
        Assert.Equal(expectedNewKey, loadedRenamed.CoverKey);

        var plTracks = await playlists.GetPlaylistTracksAsync(pl);
        Assert.Single(plTracks);
        Assert.Equal(blankAlbumNew, plTracks[0].Path);
        Assert.Equal(expectedNewKey, plTracks[0].CoverKey);

        SqliteConnection.ClearAllPools();
    }

    [Fact]
    public void TagLibTagService_WriteBpmAndWrite_PreserveUntouchedSemicolonPerformers()
    {
        using var workspace = new TempWorkspace();
        var paths = new AppPaths(workspace.Combine("state"));
        paths.EnsureCreated();
        var tagService = new TagLibTagService(new FileLogger(paths));
        var wavPath = TestAudio.CreateWav(workspace.Combine("media", "semi.wav"), seconds: 1);

        // 直接写入含分号的单个艺术家与作曲家值。
        using (var file = TagLib.File.Create(wavPath))
        {
            file.Tag.Title = "Demo Track 01";
            file.Tag.Performers = ["Demo;Artist"];
            file.Tag.Composers = ["Demo;Composer"];
            file.Save();
        }

        // 1) 仅写 BPM：不得重拆原有 Performers/Composers。
        tagService.WriteBpm(wavPath, 128.0, roundId3ToInteger: true);
        using (var verifyAfterBpm = TagLib.File.Create(wavPath))
        {
            Assert.Equal(128u, verifyAfterBpm.Tag.BeatsPerMinute);
            Assert.Equal(["Demo;Artist"], verifyAfterBpm.Tag.Performers);
            Assert.Equal(["Demo;Composer"], verifyAfterBpm.Tag.Composers);
        }

        // 2) 普通标签写入仅改 Title（未改动 Artist/Composer）：必须保留原数组不按分号误拆。
        var current = tagService.Read(wavPath);
        tagService.Write(wavPath, new TagEditModel
        {
            Title = "Demo Track 01 Updated",
            Artist = current.Artist,
            Album = current.Album,
            AlbumArtist = current.AlbumArtist,
            Composer = current.Composer,
            Genre = current.Genre,
            Comment = current.Comment,
            Year = current.Year ?? 0,
            YearChanged = false,
            TrackNumber = current.TrackNumber,
            DiscNumber = current.DiscNumber
        });

        using (var verifyAfterWrite = TagLib.File.Create(wavPath))
        {
            Assert.Equal("Demo Track 01 Updated", verifyAfterWrite.Tag.Title);
            Assert.Equal(["Demo;Artist"], verifyAfterWrite.Tag.Performers);
            Assert.Equal(["Demo;Composer"], verifyAfterWrite.Tag.Composers);
        }
    }

    [Fact]
    public async Task FileCoverCache_MagicBytesPriority_SkipsZeroByteFrontCover_AndFallsBackToFolderCover()
    {
        using var workspace = new TempWorkspace();
        var paths = new AppPaths(workspace.Combine("state"));
        paths.EnsureCreated();
        var logger = new AuditTestLogger();
        var cache = new FileCoverCache(workspace.Combine("covers"), logger);

        // 1) 0 字节 FrontCover + 非零 PNG 标错成 image/jpeg -> 应跳过 0 字节图，并按 PNG 魔数落盘为 .png。
        var wav1 = TestAudio.CreateWav(workspace.Combine("album1", "01.wav"), seconds: 1);
        using (var file = TagLib.File.Create(wav1))
        {
            file.Tag.Pictures =
            [
                new TagLib.Picture(new TagLib.ByteVector()) { Type = TagLib.PictureType.FrontCover, MimeType = "image/jpeg" },
                new TagLib.Picture(new TagLib.ByteVector(OneByOnePngBytes)) { Type = TagLib.PictureType.Other, MimeType = "image/jpeg" }
            ];
            file.Save();
        }

        var key1 = CoverKeyFactory.ForTrack(wav1, "Demo Album A", "Demo Artist");
        var fi1 = new FileInfo(wav1);
        var cached1 = await cache.EnsureAsync(new CoverRequest(wav1, key1, fi1.LastWriteTimeUtc, fi1.Length));
        Assert.NotNull(cached1);
        Assert.EndsWith(".png", cached1, StringComparison.OrdinalIgnoreCase);

        // 2) 内嵌不受支持格式（例如纯 RIFF 非 WEBP）+ 目录存在 cover.png -> 应自动回退使用目录封面。
        var album2Dir = workspace.Combine("album2");
        var wav2 = TestAudio.CreateWav(Path.Combine(album2Dir, "01.wav"), seconds: 1);
        var folderCover = Path.Combine(album2Dir, "cover.png");
        await File.WriteAllBytesAsync(folderCover, OneByOnePngBytes);
        using (var file = TagLib.File.Create(wav2))
        {
            var fakeRiff = Encoding.ASCII.GetBytes("RIFF\x20\x00\x00\x00WAVEfmt ");
            file.Tag.Pictures =
            [
                new TagLib.Picture(new TagLib.ByteVector(fakeRiff)) { Type = TagLib.PictureType.FrontCover, MimeType = "application/octet-stream" }
            ];
            file.Save();
        }

        var key2 = CoverKeyFactory.ForTrack(wav2, "Demo Album B", "Demo Artist");
        var fi2 = new FileInfo(wav2);
        var cached2 = await cache.EnsureAsync(new CoverRequest(wav2, key2, fi2.LastWriteTimeUtc, fi2.Length));
        Assert.NotNull(cached2);
        Assert.EndsWith(".png", cached2, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void M3u8PlaylistSerializer_SkipsCuePaths_RejectsNul_AndDecodesBomlessUtf16()
    {
        using var workspace = new TempWorkspace();
        var normalTrack = new Track { Path = @"D:\DemoMusic\01.flac", Title = "Demo Track 01", Artist = "Demo Artist", DurationMs = 10_000 };
        var cueTrack = new Track { Path = @"D:\DemoMusic\album.cue|cue:01", Title = "Demo Track 02", Artist = "Demo Artist", DurationMs = 10_000 };

        var m3u = M3u8PlaylistSerializer.Serialize([normalTrack, cueTrack]);
        Assert.Contains("01.flac", m3u, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("|cue:", m3u, StringComparison.OrdinalIgnoreCase);

        // 含 NUL 字节的损坏行被跳过。
        var parsedNul = M3u8PlaylistSerializer.Parse("#EXTM3U\n01.flac\n02\0bad.flac\n", @"D:\DemoMusic");
        Assert.Single(parsedNul);
        Assert.EndsWith("01.flac", parsedNul[0], StringComparison.OrdinalIgnoreCase);

        // 无 BOM 的 UTF-16 LE 文件可正确解码。
        var utf16File = workspace.Combine("bomless-utf16le.m3u8");
        var utf16Text = "#EXTM3U\r\nDemo Track 01.flac\r\n";
        File.WriteAllBytes(utf16File, Encoding.Unicode.GetBytes(utf16Text));
        var parsedUtf16 = M3u8PlaylistSerializer.ReadFile(utf16File);
        Assert.Single(parsedUtf16);
        Assert.EndsWith("Demo Track 01.flac", parsedUtf16[0], StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void AppleMusicHtmlParser_ArtworkPlaceholdersAndMultiArtistJoin()
    {
        // 1) 独立占位符替换 + 未知占位符拒绝。
        Assert.Equal(
            "https://is1-ssl.mzstatic.com/image/thumb/demo/1200x1200bb.jpg",
            AppleMusicHtmlParser.NormalizeArtworkUrl("https://is1-ssl.mzstatic.com/image/thumb/demo/{w}x{h}bb.{f}"));
        Assert.Equal(
            "https://is1-ssl.mzstatic.com/image/thumb/demo/1200x1200.jpg",
            AppleMusicHtmlParser.NormalizeArtworkUrl("https://is1-ssl.mzstatic.com/image/thumb/demo/{w}x{h}.{f}"));
        Assert.Null(
            AppleMusicHtmlParser.NormalizeArtworkUrl("https://is1-ssl.mzstatic.com/image/thumb/demo/{w}x{h}{c}.{f}"));

        // 2) 多位艺术家的 subtitleLinks 应以 "; " 拼接，避免多艺人被吞掉后续成员。
        const string html = """
            <html><head><script id="serialized-server-data" type="application/json">
            {
              "data": [{
                "data": {
                  "sections": [{
                    "itemKind": "containerDetailHeaderLockup",
                    "items": [{
                      "title": "Demo Album A",
                      "subtitleLinks": [
                        { "title": "Demo Artist A" },
                        { "title": "Demo Artist B" }
                      ],
                      "artwork": { "dictionary": { "url": "https://is1-ssl.mzstatic.com/image/thumb/demo/{w}x{h}bb.{f}" } }
                    }]
                  }, {
                    "itemKind": "trackLockup",
                    "items": [{
                      "title": "Demo Track 01",
                      "trackNumber": 1,
                      "discNumber": 1,
                      "subtitleLinks": [
                        { "title": "Demo Artist A" },
                        { "title": "Demo Artist B" }
                      ]
                    }]
                  }]
                }
              }]
            }
            </script></head></html>
            """;

        var parser = new AppleMusicHtmlParser(new AuditTestLogger());
        var parsed = parser.ParseReleasePage(html, releaseId: "1234567890", sourceId: WebTagSourceIds.AppleMusicJp);

        Assert.Equal("Demo Artist A; Demo Artist B", parsed.Release.Artist);
        Assert.Single(parsed.Release.Tracks);
        Assert.Equal("Demo Artist A; Demo Artist B", parsed.Release.Tracks[0].DisplayArtist);
    }

    [Fact]
    public void FileAssociationService_IsRegistered_ChecksExpectedExecutablePath()
    {
        using var workspace = new TempWorkspace();
        var exeA = workspace.Combine("EchoGarage.exe");
        var exeB = workspace.Combine("OtherDir", "EchoGarage.exe");
        File.WriteAllText(exeA, "stub");
        Directory.CreateDirectory(Path.GetDirectoryName(exeB)!);
        File.WriteAllText(exeB, "stub");

        var store = new FakeRegistryStore();
        var service = new FileAssociationService("EchoGarage.AuditTest", "EchoGarage.AuditTest.exe", "EchoGarage Audit", store, new AuditTestLogger());
        var result = service.Register(exeA, [".flac"]);

        Assert.True(result.IsSuccess);
        Assert.True(service.IsRegistered());
        Assert.True(service.IsRegistered(exeA));
        Assert.False(service.IsRegistered(exeB));
    }

    // =====================================================================
    // 3. WPF Services & MainViewModel
    // =====================================================================

    [Fact]
    public async Task CoverImageService_CancelingAllCallers_CancelsUnderlyingCacheLoad()
    {
        using var workspace = new TempWorkspace();
        var coverFile = workspace.Combine("cover.png");
        await File.WriteAllBytesAsync(coverFile, OneByOnePngBytes);
        var cache = new CancellableCoverCache(workspace.Root, coverFile);
        using var service = new CoverImageService(cache, new AuditTestLogger());

        var request = new CoverRequest(workspace.Combine("track.flac"), "demo-cancel-all", DateTime.UtcNow, 512);
        using var cts1 = new CancellationTokenSource();
        using var cts2 = new CancellationTokenSource();

        var call1 = service.GetAsync(request, 64, cts1.Token);
        var call2 = service.GetAsync(request, 64, cts2.Token);
        await cache.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // 仅取消第一个调用方：底层任务必须继续存活。
        cts1.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call1);
        Assert.False(cache.UnderlyingCanceled.Task.IsCompleted);

        // 取消最后一个调用方：底层任务必须立刻收到取消信号以释放槽位。
        cts2.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call2);
        await cache.UnderlyingCanceled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, cache.EnsureCalls);
    }

    [Fact]
    public Task MainViewModel_SortAndPersistLayout_UsesCollectionOrderAndSkipsRedundantRebuild() =>
        RunOnStaDispatcherAsync(async () =>
        {
            var rootDir = Path.Combine(Path.GetTempPath(), "EchoGarage.Tests", "audit-vm-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(rootDir);
            var host = new AppHost(new AppPaths(rootDir));
            MainViewModel? vm = null;
            try
            {
                await host.InitializeAsync();
                vm = new MainViewModel(host, new NoOpDialogService(), waveformModeDiagnostics: false, restoreSessionOnStartup: false);

                var tracks = new[]
                {
                    new Track { Path = @"D:\DemoMusic\b.flac", Title = "Beta", Artist = "Demo Artist", Album = "Demo Album B", AlbumArtist = "Demo Artist", TrackNumber = 1, DiscNumber = 1, DurationMs = 1000, IsInLibrary = true },
                    new Track { Path = @"D:\DemoMusic\a.flac", Title = "Alpha", Artist = "Demo Artist", Album = "Demo Album A", AlbumArtist = "Demo Artist", TrackNumber = 1, DiscNumber = 1, DurationMs = 1000, IsInLibrary = true }
                };
                await host.LibraryRepository.UpsertTracksAsync(tracks);
                await vm.ReloadSourcesPublicAsync();
                await vm.SelectSourceAsync(vm.Sources.First(s => s.Kind == SourceKind.Library));

                // 模拟 WPF 列表绑定当前选中行：重排前应安全清理选择并采用集合预排顺序（不启用 WPF SortDescriptions 反射排序）。
                var selector = new ListBox { ItemsSource = vm.TracksView };
                selector.SelectedItem = vm.Tracks[0];
                vm.SortBy("Title", descending: false);

                Assert.Empty(vm.TracksView.SortDescriptions);
                Assert.Equal("Alpha", vm.Tracks[0].Title);
                Assert.Equal("Beta", vm.Tracks[1].Title);

                // PersistCurrentLayoutAsync(..., updateCurrentLayout: false) 不得触发 CurrentLayout 变更通知。
                var currentLayoutChanges = 0;
                vm.PropertyChanged += (_, args) =>
                {
                    if (args.PropertyName == nameof(MainViewModel.CurrentLayout))
                    {
                        currentLayoutChanges++;
                    }
                };
                vm.LayoutProvider = () => vm.CurrentLayout.Clone();
                await vm.PersistCurrentLayoutAsync(captureFromView: true, destination: vm.SelectedSource, updateCurrentLayout: false);
                Assert.Equal(0, currentLayoutChanges);
            }
            finally
            {
                vm?.Dispose();
                host.Shutdown();
                SqliteConnection.ClearAllPools();
                if (Directory.Exists(rootDir))
                {
                    Directory.Delete(rootDir, recursive: true);
                }
            }
        });

    // =====================================================================
    // Local test doubles
    // =====================================================================

    private sealed class AuditTestLogger : IAppLogger
    {
        public string LogDirectory => string.Empty;
        public List<string> Warnings { get; } = [];
        public void Info(string message) { }
        public void Warn(string message) => Warnings.Add(message);
        public void Error(string message, Exception? exception = null) { }
        public void Debug(string message) { }
    }

    private sealed class NullWaveformCache : IWaveformCache
    {
        public string Directory => string.Empty;
        public Task<WaveformPeaks?> TryLoadAsync(string audioPath, CancellationToken cancellationToken = default) =>
            Task.FromResult<WaveformPeaks?>(null);
        public Task SaveAsync(string audioPath, WaveformPeaks peaks, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
        public void Invalidate(string audioPath) { }
        public Task ClearAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RelocateAsync(string newCacheRoot, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<int> TrimAsync(CancellationToken cancellationToken = default) => Task.FromResult(0);
    }

    private sealed class FlakyWaveformAnalyzer : IWaveformAnalyzer
    {
        public int Version => 1;
        public bool ShouldFail { get; set; } = true;
        public int Calls { get; private set; }

        public Task<WaveformPeaks> AnalyzeAsync(
            string audioPath,
            IProgress<WaveformPeaks>? progress = null,
            CancellationToken cancellationToken = default)
        {
            Calls++;
            if (ShouldFail)
            {
                throw new IOException("Simulated transient SMB read error");
            }

            return Task.FromResult(new WaveformPeaks
            {
                ColumnsPerSecond = 50,
                ColumnCount = 2,
                ValidCount = 2,
                Duration = TimeSpan.FromSeconds(1),
                SampleRate = 44100,
                FloorDb = -60,
                CeilingDb = 0,
                Height = [120, 120],
                Low = [85, 85],
                Mid = [85, 85],
                High = [85, 85]
            });
        }
    }

    private sealed class UnderestimatedAudioReader : ISampleAudioReader
    {
        private readonly long _actualFrames;
        private long _positionFrame;

        public UnderestimatedAudioReader(int sampleRate, int channels, double reportedSeconds, double actualSeconds)
        {
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, channels);
            TotalTime = TimeSpan.FromSeconds(reportedSeconds);
            _actualFrames = (long)Math.Round(actualSeconds * sampleRate);
        }

        public string DecoderName => "TestUnderestimatedDecoder";
        public WaveFormat WaveFormat { get; }
        public TimeSpan TotalTime { get; }

        public TimeSpan CurrentTime
        {
            get => TimeSpan.FromSeconds((double)_positionFrame / WaveFormat.SampleRate);
            set => _positionFrame = Math.Clamp((long)Math.Round(value.TotalSeconds * WaveFormat.SampleRate), 0, _actualFrames);
        }

        public int Read(float[] buffer, int offset, int count)
        {
            var channels = WaveFormat.Channels;
            var framesRequested = count / channels;
            var remaining = _actualFrames - _positionFrame;
            if (framesRequested <= 0 || remaining <= 0)
            {
                return 0;
            }

            var framesToRead = (int)Math.Min(framesRequested, remaining);
            var samples = framesToRead * channels;
            Array.Fill(buffer, 0.25f, offset, samples);
            _positionFrame += framesToRead;
            return samples;
        }

        public void Dispose() { }
    }

    private sealed class CancellableCoverCache(string directory, string coverFile) : ICoverCache
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource UnderlyingCanceled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int EnsureCalls;

        public string CoversDirectory { get; } = directory;
        public string? Resolve(string? coverKey) => coverFile;

        public async Task<string?> EnsureAsync(CoverRequest request, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref EnsureCalls);
            Started.TrySetResult();
            using var reg = cancellationToken.Register(() => UnderlyingCanceled.TrySetResult());
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            return coverFile;
        }

        public void Invalidate(string? coverKey) { }
        public Task ClearAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RelocateAsync(string newRoot, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class NoOpDialogService : IDialogService
    {
        public ColumnsEditResult? EditColumns(PlaylistViewLayout layout, IReadOnlyList<ColumnPreset> presets) => null;
        public ConversionSettingsResult? EditConversionSettings(IReadOnlyList<ConversionPreset> presets) => null;
        public SmartPlaylistDefinition? EditSmartPlaylist(string playlistName, SmartPlaylistDefinition definition) => null;
        public TagBatchEdit? EditTags(IReadOnlyList<Track> tracks, IReadOnlyList<AudioTagData> currentTags) => null;
        public WebTagApplyPlan? SearchWebTags(IReadOnlyList<Track> tracks) => null;
        public SearchQuery? ShowAdvancedSearch(SearchQuery? current) => null;
        public string? AskText(string title, string prompt, string initialValue) => null;
        public long? PickPlaylist(IReadOnlyList<Playlist> candidates, string title) => null;
        public string? PickFolder(string title, string? initialDirectory = null) => null;
        public IReadOnlyList<string> PickAudioFiles() => [];
        public string? PickImageFile() => null;
        public string? PickSaveFile(string filter, string defaultFileName) => null;
        public string? PickOpenFile(string filter) => null;
        public void ShowFileAssociations(AppHost host) { }
        public bool Confirm(string message, string title = "确认") => false;
        public void Info(string message, string title = "提示") { }
        public void Error(string message, string title = "错误") { }
        public ConversionConflictChoice ShowConversionConflict(int conflictCount) => ConversionConflictChoice.Cancel;
        public ConversionResampleChoice ShowConversionResamplePrompt(ConversionResamplePrompt prompt) => ConversionResampleChoice.Cancel;
        public ConversionResampleScopeChoice ShowConversionResampleScopePrompt(ConversionResampleScopePrompt prompt) => ConversionResampleScopeChoice.Cancel;
    }

    private static Task RunOnStaDispatcherAsync(Func<Task> action)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            Exception? failure = null;

            async void Run()
            {
                try
                {
                    await action();
                }
                catch (Exception ex)
                {
                    failure = ex;
                }
                finally
                {
                    dispatcher.BeginInvokeShutdown(DispatcherPriority.Background);
                }
            }

            dispatcher.BeginInvoke(Run);
            Dispatcher.Run();

            if (failure is not null)
            {
                tcs.SetException(failure);
            }
            else
            {
                tcs.SetResult();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        return tcs.Task;
    }
}
