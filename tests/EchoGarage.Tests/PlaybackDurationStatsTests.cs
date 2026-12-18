using System.Text.Json;
using EchoGarage.Core.Abstractions;
using EchoGarage.Core.Models;
using EchoGarage.Core.Services;
using EchoGarage.Infrastructure.Audio;
using EchoGarage.Infrastructure.Configuration;
using EchoGarage.Infrastructure.Data;
using NAudio.Wave;

namespace EchoGarage.Tests;

public sealed class PlaybackDurationStatsTests
{
    private sealed class NullLogger : IAppLogger
    {
        public string LogDirectory => string.Empty;
        public void Info(string message) { }
        public void Warn(string message) { }
        public void Error(string message, Exception? exception = null) { }
        public void Debug(string message) { }
    }

    private sealed class RecordingDurationSink : IPlaybackDurationSink
    {
        private long _totalTicks;
        private int _calls;

        public long TotalTicks => Interlocked.Read(ref _totalTicks);
        public int Calls => Volatile.Read(ref _calls);

        public void RecordRenderedTicks(long ticks)
        {
            Interlocked.Increment(ref _calls);
            Interlocked.Add(ref _totalTicks, ticks);
        }
    }

    private sealed class ConstantFrameSource : ISampleProvider
    {
        private readonly long _totalFrames;
        private readonly int _channels;
        private readonly ManualResetEventSlim? _readGate;
        private long _cursor;

        public ConstantFrameSource(int sampleRate, int channels, long totalFrames, ManualResetEventSlim? readGate = null)
        {
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, channels);
            _channels = channels;
            _totalFrames = totalFrames;
            _readGate = readGate;
        }

        public WaveFormat WaveFormat { get; }

        public long Cursor
        {
            get => Volatile.Read(ref _cursor);
            set => Volatile.Write(ref _cursor, value);
        }

        public int Read(float[] buffer, int offset, int count)
        {
            _readGate?.Wait();

            var framesRequested = count / _channels;
            var current = Volatile.Read(ref _cursor);
            var available = Math.Max(0, _totalFrames - current);
            var toRead = (int)Math.Min(framesRequested, available);
            if (toRead <= 0)
            {
                return 0;
            }

            var samples = toRead * _channels;
            Array.Fill(buffer, 0.25f, offset, samples);
            Volatile.Write(ref _cursor, current + toRead);
            return samples;
        }
    }

    private static AppPaths CreateTempPaths(out string root)
    {
        root = Path.Combine(Path.GetTempPath(), $"eg-playback-stats-{Guid.NewGuid():N}");
        var paths = new AppPaths(root);
        paths.EnsureCreated();
        return paths;
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
            // Best effort cleanup.
        }
    }

    [Theory]
    [InlineData(44100, 517)]
    [InlineData(48000, 960)]
    [InlineData(88200, 773)]
    [InlineData(96000, 1920)]
    [InlineData(192000, 3840)]
    [InlineData(352800, 1471)]
    [InlineData(384000, 7680)]
    public void PlaybackFrameClock_ZeroCumulativeDriftAcrossArbitrarySampleRates(int sampleRate, int chunkFrames)
    {
        const long totalSeconds = 3600; // 1 hour
        var totalFrames = sampleRate * totalSeconds;
        var clock = new PlaybackFrameClock(sampleRate);

        long accumulatedTicks = 0;
        long remaining = totalFrames;
        while (remaining > 0)
        {
            var step = Math.Min(chunkFrames, remaining);
            accumulatedTicks += clock.AddFrames(step);
            remaining -= step;
        }

        Assert.Equal(totalSeconds * TimeSpan.TicksPerSecond, accumulatedTicks);
    }

    [Fact]
    public void PlaybackDurationLedger_ParseCreateMergeAndSummary_HandleEdgeCases()
    {
        var doc = new PlaybackDurationStatsDocument
        {
            SchemaVersion = 1,
            Days = new SortedDictionary<string, DailyPlaybackDurationEntry>(StringComparer.Ordinal)
            {
                ["2026-12-18"] = new() { DurationMs = 5_000 },
                ["2026-12-17"] = new() { DurationMs = 10_000 },
                ["invalid-date"] = new() { DurationMs = 99_999 },
                ["2026-12-16"] = new() { DurationMs = 0 },
                ["2026-12-15"] = new() { DurationMs = -500 }
            }
        };

        var parsed = PlaybackDurationLedger.ParseDocument(doc);
        Assert.Equal(2, parsed.Count);
        Assert.Equal(10_000, parsed[new DateOnly(2026, 12, 17)]);
        Assert.Equal(5_000, parsed[new DateOnly(2026, 12, 18)]);

        var merged = PlaybackDurationLedger.Merge(
            parsed,
            new Dictionary<DateOnly, long>
            {
                [new DateOnly(2026, 12, 18)] = 20_000,
                [new DateOnly(2026, 12, 19)] = 3_000
            });

        var summary = PlaybackDurationLedger.BuildSummary(merged, new DateOnly(2026, 12, 18), isTrackingEnabled: true);
        Assert.Equal(38_000, summary.TotalDurationMs);
        Assert.Equal(25_000, summary.TodayDurationMs);
        Assert.Equal(3, summary.ActiveDays);
        Assert.Equal(new DateOnly(2026, 12, 17), summary.FirstRecordedDate);
        Assert.Equal(new DateOnly(2026, 12, 19), summary.LastRecordedDate);

        var serializedDoc = PlaybackDurationLedger.CreateDocument(merged);
        Assert.Equal(["2026-12-17", "2026-12-18", "2026-12-19"], serializedDoc.Days.Keys.ToArray());
        Assert.Equal(25_000, serializedDoc.Days["2026-12-18"].DurationMs);
    }

    [Theory]
    [InlineData(0, "0 秒")]
    [InlineData(-100, "0 秒")]
    [InlineData(500, "不足 1 秒")]
    [InlineData(20_000, "20 秒")]
    [InlineData(60_000, "1 分钟")]
    [InlineData(80_000, "1 分 20 秒")]
    [InlineData(3_600_000, "1 小时")]
    [InlineData(3_660_000, "1 小时 1 分钟")]
    [InlineData(3_665_000, "1 小时 1 分 5 秒")]
    [InlineData(3_605_000, "1 小时 0 分 5 秒")]
    public void PlaybackDurationLedger_FormatTotalDuration_ProducesExpectedChineseText(long ms, string expected)
    {
        Assert.Equal(expected, PlaybackDurationLedger.FormatTotalDuration(ms));
    }

    [Fact]
    public async Task StatsService_DoesNotCreateFileWhenNoPlaybackOccurs()
    {
        var paths = CreateTempPaths(out var root);
        try
        {
            using var service = new JsonPlaybackDurationStatsService(paths, new NullLogger());
            await service.WarmupAsync();
            var summary = await service.GetSummaryAsync();
            await service.FlushAsync();
            service.FlushImmediately();

            Assert.Equal(0, summary.TotalDurationMs);
            Assert.Equal(0, summary.ActiveDays);
            Assert.False(File.Exists(paths.PlaybackStatsFile));
        }
        finally
        {
            TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task StatsService_TwentySecondPlayThenStop_FlushesAccuratelyAfterDebounce()
    {
        var paths = CreateTempPaths(out var root);
        try
        {
            var today = new DateOnly(2026, 12, 18);
            using var service = new JsonPlaybackDurationStatsService(
                paths,
                new NullLogger(),
                localDateProvider: () => today,
                pauseFlushDebounce: TimeSpan.FromMilliseconds(40));

            service.NotifyPlaybackStateChanged(AudioPlaybackState.Playing);
            service.RecordRenderedTicks(20 * TimeSpan.TicksPerSecond);
            service.NotifyPlaybackStateChanged(AudioPlaybackState.Stopped);

            var deadline = DateTime.UtcNow.AddSeconds(3);
            while (!File.Exists(paths.PlaybackStatsFile) && DateTime.UtcNow < deadline)
            {
                await Task.Delay(25);
            }

            Assert.True(File.Exists(paths.PlaybackStatsFile));

            using var reloaded = new JsonPlaybackDurationStatsService(
                paths,
                new NullLogger(),
                localDateProvider: () => today);
            var summary = await reloaded.GetSummaryAsync();
            Assert.Equal(20_000, summary.TotalDurationMs);
            Assert.Equal(20_000, summary.TodayDurationMs);
            Assert.Equal(1, summary.ActiveDays);
        }
        finally
        {
            TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task StatsService_TrackSwitchDuringPlayback_AccumulatesAcrossTracksWithoutFlushingMidSwitch()
    {
        var paths = CreateTempPaths(out var root);
        try
        {
            var today = new DateOnly(2026, 12, 18);
            var utcNow = new DateTime(2026, 12, 18, 14, 0, 0, DateTimeKind.Utc);
            using var service = new JsonPlaybackDurationStatsService(
                paths,
                new NullLogger(),
                localDateProvider: () => today,
                utcNowProvider: () => utcNow,
                settleInterval: TimeSpan.FromMinutes(5),
                periodicFlushInterval: TimeSpan.FromSeconds(60),
                pauseFlushDebounce: TimeSpan.FromMilliseconds(40));

            service.NotifyPlaybackStateChanged(AudioPlaybackState.Playing);
            service.RecordRenderedTicks(20 * TimeSpan.TicksPerSecond);

            // Track switch enters Loading -> Playing without flushing mid-switch.
            service.NotifyPlaybackStateChanged(AudioPlaybackState.Loading);
            await Task.Delay(100);
            Assert.False(File.Exists(paths.PlaybackStatsFile));

            service.NotifyPlaybackStateChanged(AudioPlaybackState.Playing);
            service.RecordRenderedTicks(15 * TimeSpan.TicksPerSecond);
            service.NotifyPlaybackStateChanged(AudioPlaybackState.Paused);

            var deadline = DateTime.UtcNow.AddSeconds(3);
            while (!File.Exists(paths.PlaybackStatsFile) && DateTime.UtcNow < deadline)
            {
                await Task.Delay(25);
            }

            Assert.True(File.Exists(paths.PlaybackStatsFile));
            var summary = await service.GetSummaryAsync();
            Assert.Equal(35_000, summary.TotalDurationMs);
        }
        finally
        {
            TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task StatsService_MidnightRolloverAndSubMillisecondRemainder_SplitsDaysCleanly()
    {
        var paths = CreateTempPaths(out var root);
        try
        {
            var currentDate = new DateOnly(2026, 12, 18);
            using var service = new JsonPlaybackDurationStatsService(
                paths,
                new NullLogger(),
                localDateProvider: () => currentDate,
                settleInterval: TimeSpan.FromMilliseconds(30),
                periodicFlushInterval: TimeSpan.FromMinutes(10));

            service.NotifyPlaybackStateChanged(AudioPlaybackState.Playing);
            // Sub-millisecond chunks: 4000 + 4000 + 4000 = 12000 ticks -> 1 ms + 2000 ticks remainder.
            service.RecordRenderedTicks(4_000);
            _ = await service.GetSummaryAsync();
            service.RecordRenderedTicks(4_000);
            _ = await service.GetSummaryAsync();
            service.RecordRenderedTicks(4_000);
            service.RecordRenderedTicks(9_999 * TimeSpan.TicksPerMillisecond); // + 9999 ms => 10000 ms total on day 1
            var day1Summary = await service.GetSummaryAsync();
            Assert.Equal(10_000, day1Summary.TotalDurationMs);

            // Cross midnight while playing -> settle timer detects rollover and flushes day 1.
            currentDate = new DateOnly(2026, 12, 19);
            service.RecordRenderedTicks(5 * TimeSpan.TicksPerSecond + 8_000); // 8000 + 2000 remainder = +1 ms => 5001 ms

            var deadline = DateTime.UtcNow.AddSeconds(3);
            while (!File.Exists(paths.PlaybackStatsFile) && DateTime.UtcNow < deadline)
            {
                await Task.Delay(25);
            }

            await service.FlushAsync();

            using var reloaded = new JsonPlaybackDurationStatsService(
                paths,
                new NullLogger(),
                localDateProvider: () => currentDate);
            var summary = await reloaded.GetSummaryAsync();
            Assert.Equal(15_001, summary.TotalDurationMs);
            Assert.Equal(5_001, summary.TodayDurationMs);
            Assert.Equal(2, summary.ActiveDays);
            Assert.Equal(new DateOnly(2026, 12, 18), summary.FirstRecordedDate);
            Assert.Equal(new DateOnly(2026, 12, 19), summary.LastRecordedDate);
        }
        finally
        {
            TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task StatsService_PeriodicFlushWhilePlaying_PersistsAfterInterval()
    {
        var paths = CreateTempPaths(out var root);
        try
        {
            var today = new DateOnly(2026, 12, 18);
            var utcNow = new DateTime(2026, 12, 18, 14, 0, 0, DateTimeKind.Utc);
            using var service = new JsonPlaybackDurationStatsService(
                paths,
                new NullLogger(),
                localDateProvider: () => today,
                utcNowProvider: () => utcNow,
                settleInterval: TimeSpan.FromMilliseconds(25),
                periodicFlushInterval: TimeSpan.FromSeconds(60));

            service.NotifyPlaybackStateChanged(AudioPlaybackState.Playing);
            service.RecordRenderedTicks(30 * TimeSpan.TicksPerSecond);
            await Task.Delay(80);
            Assert.False(File.Exists(paths.PlaybackStatsFile));

            // Advance virtual clock by 61 seconds while still playing.
            utcNow = utcNow.AddSeconds(61);
            service.RecordRenderedTicks(30 * TimeSpan.TicksPerSecond);

            var deadline = DateTime.UtcNow.AddSeconds(3);
            while (!File.Exists(paths.PlaybackStatsFile) && DateTime.UtcNow < deadline)
            {
                await Task.Delay(25);
            }

            Assert.True(File.Exists(paths.PlaybackStatsFile));
            var json = await File.ReadAllTextAsync(paths.PlaybackStatsFile);
            var doc = JsonSerializer.Deserialize<PlaybackDurationStatsDocument>(json, JsonDefaults.Options);
            Assert.NotNull(doc);
            Assert.Equal(60_000, doc!.Days["2026-12-18"].DurationMs);
        }
        finally
        {
            TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task StatsService_DisableAndDiagnosticSuppression_RespectHistoryAndSkipRecording()
    {
        var paths = CreateTempPaths(out var root);
        try
        {
            var today = new DateOnly(2026, 12, 18);
            using (var service = new JsonPlaybackDurationStatsService(paths, new NullLogger(), localDateProvider: () => today))
            {
                service.RecordRenderedTicks(12 * TimeSpan.TicksPerSecond);
                service.IsEnabled = false;
                service.RecordRenderedTicks(99 * TimeSpan.TicksPerSecond);
                service.FlushImmediately();
            }

            // Reopen in diagnostic suppressed mode: readable, never writable.
            using (var suppressed = new JsonPlaybackDurationStatsService(
                       paths,
                       new NullLogger(),
                       suppressRecording: true,
                       localDateProvider: () => today))
            {
                suppressed.NotifyPlaybackStateChanged(AudioPlaybackState.Playing);
                suppressed.RecordRenderedTicks(50 * TimeSpan.TicksPerSecond);
                await suppressed.FlushAsync();
                suppressed.FlushImmediately();

                var summary = await suppressed.GetSummaryAsync();
                Assert.True(summary.IsSuppressed);
                Assert.Equal(12_000, summary.TotalDurationMs);
            }
        }
        finally
        {
            TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task StatsService_TransientReadLock_DoesNotOverwriteExistingFileAndMergesLater()
    {
        var paths = CreateTempPaths(out var root);
        try
        {
            var today = new DateOnly(2026, 12, 18);
            var initialDoc = PlaybackDurationLedger.CreateDocument(new Dictionary<DateOnly, long>
            {
                [new DateOnly(2026, 12, 17)] = 100_000
            });
            await File.WriteAllTextAsync(
                paths.PlaybackStatsFile,
                JsonSerializer.Serialize(initialDoc, JsonDefaults.Options));

            using var service = new JsonPlaybackDurationStatsService(paths, new NullLogger(), localDateProvider: () => today);

            // Hold an exclusive lock on the stats file while first flush attempts to load.
            using (new FileStream(paths.PlaybackStatsFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                service.RecordRenderedTicks(25 * TimeSpan.TicksPerSecond);
                await service.FlushAsync();
            }

            // After lock is released, existing history must still be intact and next flush merges cleanly.
            await service.FlushAsync();

            using var reloaded = new JsonPlaybackDurationStatsService(paths, new NullLogger(), localDateProvider: () => today);
            var summary = await reloaded.GetSummaryAsync();
            Assert.Equal(125_000, summary.TotalDurationMs);
            Assert.Equal(2, summary.ActiveDays);
            Assert.Equal(25_000, summary.TodayDurationMs);
        }
        finally
        {
            TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task StatsService_CorruptFile_IsBackedUpAndRecoveredCleanly()
    {
        var paths = CreateTempPaths(out var root);
        try
        {
            var today = new DateOnly(2026, 12, 18);
            await File.WriteAllTextAsync(paths.PlaybackStatsFile, "{ invalid json");

            using var service = new JsonPlaybackDurationStatsService(paths, new NullLogger(), localDateProvider: () => today);
            service.RecordRenderedTicks(8 * TimeSpan.TicksPerSecond);
            await service.FlushAsync();

            var backups = Directory.GetFiles(paths.DataDirectory, "playback-stats.json.corrupt-*");
            Assert.Single(backups);

            var summary = await service.GetSummaryAsync();
            Assert.Equal(8_000, summary.TotalDurationMs);
        }
        finally
        {
            TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task SettingsExportImport_RemainsDecoupledFromPlaybackStatsLedger()
    {
        var paths = CreateTempPaths(out var root);
        try
        {
            var today = new DateOnly(2026, 12, 18);
            using var stats = new JsonPlaybackDurationStatsService(paths, new NullLogger(), localDateProvider: () => today);
            stats.RecordRenderedTicks(42 * TimeSpan.TicksPerSecond);
            await stats.FlushAsync();

            var settings = new JsonSettingsService(paths, new NullLogger());
            await settings.LoadAsync();
            Assert.True(settings.Current.RecordPlaybackDurationStats);

            var exportFile = Path.Combine(root, "exported-settings.json");
            await settings.ExportAsync(exportFile);
            var exportedJson = await File.ReadAllTextAsync(exportFile);
            Assert.DoesNotContain("2026-12-18", exportedJson, StringComparison.Ordinal);
            Assert.DoesNotContain("42000", exportedJson, StringComparison.Ordinal);

            settings.Current.RecordPlaybackDurationStats = false;
            await settings.SaveAsync();
            await settings.ImportAsync(exportFile);
            Assert.True(settings.Current.RecordPlaybackDurationStats);

            using var reloadedStats = new JsonPlaybackDurationStatsService(paths, new NullLogger(), localDateProvider: () => today);
            var summary = await reloadedStats.GetSummaryAsync();
            Assert.Equal(42_000, summary.TotalDurationMs);
        }
        finally
        {
            TryDeleteDirectory(root);
        }
    }

    [Fact]
    public void BufferedAudioSampleProvider_CountsOnlyActiveAudibleRenderedFrames()
    {
        const int sampleRate = 44100;
        const int channels = 2;
        const long totalFrames = sampleRate * 10; // 10 seconds
        var duration = TimeSpan.FromSeconds(10);
        using var decodeGate = new ManualResetEventSlim(initialState: true);
        var audible = true;
        var source = new ConstantFrameSource(sampleRate, channels, totalFrames, decodeGate);
        var sink = new RecordingDurationSink();

        using var buffered = new BufferedAudioSampleProvider(
            sourceFactory: () => source,
            seekSource: pos => source.Cursor = (long)Math.Round(pos.TotalSeconds * sampleRate),
            waveFormat: source.WaveFormat,
            initialPosition: TimeSpan.Zero,
            totalDuration: duration,
            bufferMilliseconds: 200,
            prebufferMilliseconds: 60,
            durationSink: sink,
            shouldCountDuration: () => Volatile.Read(ref audible),
            durationAccountingEnabled: false);

        try
        {
            Assert.True(buffered.WaitForInitialPrebuffer(2000));

            var chunk = new float[441 * channels]; // 10 ms per read

            // 1. Accounting disabled (simulating WASAPI Init prefill retries): 0 ticks recorded.
            Assert.Equal(chunk.Length, buffered.Read(chunk, 0, chunk.Length));
            Assert.Equal(0, sink.TotalTicks);

            // 2. Enable accounting (simulating output.Play()): 5 reads = 50 ms counted accurately.
            buffered.SetDurationAccountingEnabled(true);
            for (var i = 0; i < 5; i++)
            {
                Assert.Equal(chunk.Length, buffered.Read(chunk, 0, chunk.Length));
            }

            Assert.Equal(50 * TimeSpan.TicksPerMillisecond, sink.TotalTicks);

            // 3. Exclusive-mode continuous-stream pause silence: Read returns silence, 0 ticks added.
            buffered.SetPaused(true);
            for (var i = 0; i < 10; i++)
            {
                Assert.Equal(chunk.Length, buffered.Read(chunk, 0, chunk.Length));
            }

            Assert.Equal(50 * TimeSpan.TicksPerMillisecond, sink.TotalTicks);

            // 4. Resume while software muted (volume = 0%): 0 ticks added.
            Volatile.Write(ref audible, false);
            buffered.SetPaused(false);
            for (var i = 0; i < 5; i++)
            {
                Assert.Equal(chunk.Length, buffered.Read(chunk, 0, chunk.Length));
            }

            Assert.Equal(50 * TimeSpan.TicksPerMillisecond, sink.TotalTicks);

            // 5. Unmute and read 50 ms more: total becomes 100 ms.
            Volatile.Write(ref audible, true);
            for (var i = 0; i < 5; i++)
            {
                Assert.Equal(chunk.Length, buffered.Read(chunk, 0, chunk.Length));
            }

            Assert.Equal(100 * TimeSpan.TicksPerMillisecond, sink.TotalTicks);

            // 6. Seeking silence while decoder is stalled: 0 ticks added.
            decodeGate.Reset();
            var ticksBeforeSeek = sink.TotalTicks;
            buffered.RequestSeek(TimeSpan.FromSeconds(1), resumeAfterSeek: true);
            for (var i = 0; i < 5; i++)
            {
                Assert.Equal(chunk.Length, buffered.Read(chunk, 0, chunk.Length));
            }

            Assert.Equal(ticksBeforeSeek, sink.TotalTicks);

            // Resume decoder so seek finishes and refills buffer, then stall decoder again to test underrun.
            decodeGate.Set();
            var seekResumeDeadline = DateTime.UtcNow.AddSeconds(2);
            while (sink.TotalTicks == ticksBeforeSeek && DateTime.UtcNow < seekResumeDeadline)
            {
                buffered.Read(chunk, 0, chunk.Length);
                Thread.Sleep(5);
            }

            Assert.True(sink.TotalTicks > ticksBeforeSeek);

            // 7. Underrun silence (decoder stalls mid-stream): 0 ticks added when buffer empties.
            decodeGate.Reset();
            var observedUnderrun = false;
            for (var i = 0; i < 200; i++)
            {
                var prevUnderrun = buffered.UnderrunCount;
                var prevTicks = sink.TotalTicks;
                var read = buffered.Read(chunk, 0, chunk.Length);
                Assert.True(read > 0);

                if (buffered.UnderrunCount > prevUnderrun)
                {
                    observedUnderrun = true;
                    Assert.Equal(prevTicks, sink.TotalTicks);
                    break;
                }
            }

            Assert.True(observedUnderrun);
        }
        finally
        {
            decodeGate.Set();
        }
    }
}
