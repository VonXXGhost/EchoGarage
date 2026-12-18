using System.Diagnostics;
using System.Text;
using EchoGarage.Core.Abstractions;
using EchoGarage.Core.Models;
using EchoGarage.Core.Services;
using EchoGarage.Infrastructure.Audio;
using NAudio.Wave;

namespace EchoGarage.Tests;

/// <summary>
/// 音频管线、FFmpeg 桥接、DSP、波形、频谱与 BPM 审计修复回归测试。
/// 全部用例仅使用合成静音/测试信号，不依赖物理声卡输出音量（ADR-012）。
/// </summary>
public sealed class AudioAuditRegressionTests : IDisposable
{
    private readonly TempWorkspace _workspace = new();

    public void Dispose() => _workspace.Dispose();

    // =====================================================================
    // 1. SpectrumAnalyzer: 0 < written < FftSize wake/sleep spin & seqlock
    // =====================================================================

    [Fact]
    public async Task SpectrumAnalyzer_SubFftWritten_DoesNotSpinWakeUntilNewSamplesArrive()
    {
        using var analyzer = new SpectrumAnalyzer(new RecordingLogger());
        analyzer.Apply(new VisualizationSettings());
        analyzer.Configure(48000, 1);

        // 写入少于一个 FFT 窗（512 < 4096）的样本，NextFrame 返回静音并记录 _lastWritten。
        analyzer.Write(CreateMonoTone(48000, 1000, 0.4f, 512), 0, 512);
        var frame = analyzer.NextFrame(1.0 / 60.0);
        Assert.True(frame.IsSilent);

        var wakeCount = 0;
        var woken = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        analyzer.ActivityDetected += (_, _) =>
        {
            Interlocked.Increment(ref wakeCount);
            woken.TrySetResult();
        };

        // 没有真正的新样本到达，RequestWakeNotification() 绝不能把同一批 512 样本误判为新数据。
        analyzer.RequestWakeNotification();
        await Task.Delay(60);
        Assert.Equal(0, Volatile.Read(ref wakeCount));

        // 真正写入下一批新样本后应立即唤醒一次。
        analyzer.Write(CreateMonoTone(48000, 1000, 0.4f, 512), 0, 512);
        var completed = await Task.WhenAny(woken.Task, Task.Delay(TimeSpan.FromSeconds(3)));
        Assert.Same(woken.Task, completed);
        Assert.Equal(1, Volatile.Read(ref wakeCount));
    }

    [Fact]
    public async Task SpectrumAnalyzer_ConcurrentWriteResetNextFrame_PreservesSeqlockIntegrity()
    {
        using var analyzer = new SpectrumAnalyzer(new RecordingLogger());
        analyzer.Apply(new VisualizationSettings());
        analyzer.Configure(48000, 2);

        var stereoChunk = CreateStereoTone(48000, 1000, 0.5f, 1024);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));
        Exception? workerError = null;

        var writerTask = Task.Run(() =>
        {
            try
            {
                while (!cts.IsCancellationRequested)
                {
                    analyzer.Write(stereoChunk, 0, stereoChunk.Length);
                }
            }
            catch (Exception ex)
            {
                workerError ??= ex;
            }
        });

        var resetTask = Task.Run(() =>
        {
            try
            {
                while (!cts.IsCancellationRequested)
                {
                    analyzer.Reset();
                    Thread.SpinWait(50);
                }
            }
            catch (Exception ex)
            {
                workerError ??= ex;
            }
        });

        var renderTask = Task.Run(() =>
        {
            try
            {
                while (!cts.IsCancellationRequested)
                {
                    var frame = analyzer.NextFrame(1.0 / 120.0);
                    for (var i = 0; i < frame.Levels.Length; i++)
                    {
                        if (!double.IsFinite(frame.Levels[i]) || frame.Levels[i] < 0.0 || frame.Levels[i] > 1.0)
                        {
                            throw new InvalidOperationException($"Invalid spectrum level: {frame.Levels[i]}");
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                workerError ??= ex;
            }
        });

        await Task.WhenAll(writerTask, resetTask, renderTask);
        Assert.Null(workerError);

        // 停止并发 Reset 后，单写者顺序锁奇偶性保持完好，写入新鲜样本必须正常恢复出图。
        analyzer.Reset();
        Assert.True(analyzer.NextFrame(1.0 / 60.0).IsSilent);

        var fresh = CreateStereoTone(48000, 1000, 0.5f, 4096);
        analyzer.Write(fresh, 0, fresh.Length);
        var resumed = analyzer.NextFrame(1.0 / 60.0);
        Assert.False(resumed.IsSilent);
        Assert.Contains(resumed.Levels, level => level > 0.1);
    }

    [Fact]
    public async Task SpectrumAnalyzer_PostResetWithIdenticalSampleCount_StillWakesAndRenders()
    {
        using var analyzer = new SpectrumAnalyzer(new RecordingLogger());
        analyzer.Apply(new VisualizationSettings());
        analyzer.Configure(48000, 1);

        var tone = CreateMonoTone(48000, 1000, 0.5f, 4096);
        analyzer.Write(tone, 0, tone.Length);
        Assert.False(analyzer.NextFrame(1.0 / 60.0).IsSilent);

        // Reset 后再次写入恰好同样数量（4096）的样本，不能因 written == _lastWritten 被误判为旧数据。
        analyzer.Reset();
        Assert.True(analyzer.NextFrame(1.0 / 60.0).IsSilent);

        analyzer.Write(tone, 0, tone.Length);

        var woken = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        analyzer.ActivityDetected += (_, _) => woken.TrySetResult();
        analyzer.RequestWakeNotification();
        var completed = await Task.WhenAny(woken.Task, Task.Delay(TimeSpan.FromSeconds(3)));
        Assert.Same(woken.Task, completed);

        var afterResetFrame = analyzer.NextFrame(1.0 / 60.0);
        Assert.False(afterResetFrame.IsSilent);
        Assert.Contains(afterResetFrame.Levels, l => l > 0.1);
    }

    // =====================================================================
    // 2. SpectrumProcessor: short-input left zero-padding
    // =====================================================================

    [Fact]
    public void SpectrumProcessor_ShortInput_LeftZeroPadsToMatchDocstring()
    {
        var options = SpectrumOptions.From(new SpectrumSettings
        {
            FftSize = 1024,
            BandCount = 16,
            MinFrequency = 40,
            MaxFrequency = 18000,
            SlopeDbPerOctave = 0
        });
        var processor = new SpectrumProcessor(options, 48000);

        var shortBurst = CreateMonoTone(48000, 1500, 0.5f, 256);
        var explicitLeftPadded = new float[1024];
        Array.Copy(shortBurst, 0, explicitLeftPadded, 1024 - 256, 256);

        var actual = processor.ComputeBandDb(shortBurst).ToArray();
        var expected = processor.ComputeBandDb(explicitLeftPadded).ToArray();

        Assert.Equal(expected.Length, actual.Length);
        for (var i = 0; i < expected.Length; i++)
        {
            Assert.Equal(expected[i], actual[i], 6);
        }
    }

    // =====================================================================
    // 3. WaveformAnalyzer: >204.8 kHz (352.8 / 384 kHz) & unknown duration
    // =====================================================================

    [Theory]
    [InlineData(352800)]
    [InlineData(384000)]
    public async Task WaveformAnalyzer_HighSampleRateAbove204kHz_SucceedsWithoutNegativeCopy(int sampleRate)
    {
        var wav = _workspace.Combine($"demo-highrate-{sampleRate}.wav");
        WaveformTestAudio.WriteSine(wav, seconds: 0.5, frequency: 1000.0, amplitude: 0.5, sampleRate: sampleRate);
        var analyzer = new WaveformAnalyzer();

        var peaks = await analyzer.AnalyzeAsync(wav);

        Assert.True(peaks.IsComplete);
        Assert.Equal(sampleRate, peaks.SampleRate);
        Assert.True(peaks.ColumnCount >= 20, $"Expected >= 20 columns for 0.5 s @ {sampleRate} Hz, got {peaks.ColumnCount}.");
        Assert.Equal(peaks.ColumnCount, peaks.ValidCount);
        Assert.All(peaks.Height.Skip(4), h => Assert.True(h > 0, "1 kHz 正弦稳定段应有非零高度"));
        var avgMid = peaks.Mid.Average(v => v / 255.0);
        Assert.True(avgMid > 0.85, $"1 kHz 正弦 @ {sampleRate} Hz 应以中频为主，实际 {avgMid:F2}");
    }

    [Fact]
    public async Task WaveformAnalyzer_UnknownDurationReader_DynamicallyGrowsAndComputesDuration()
    {
        const int sampleRate = 44100;
        var totalFrames = (int)(sampleRate * 1.2);
        using var reader = new UnknownDurationSineReader(sampleRate, channels: 2, totalFrames: totalFrames, frequencyHz: 1000.0);
        var analyzer = new WaveformAnalyzer();
        var progress = new SyncProgress<WaveformPeaks>();

        var peaks = await analyzer.AnalyzeReaderAsync(reader, progress);

        Assert.True(peaks.IsComplete);
        Assert.True(peaks.ColumnCount >= 55, $"Expected >= 55 columns for 1.2 s stream, got {peaks.ColumnCount}.");
        Assert.Equal(peaks.ColumnCount, peaks.ValidCount);
        Assert.InRange(peaks.Duration.TotalSeconds, 1.19, 1.21);
        Assert.All(peaks.Height.Skip(5), h => Assert.True(h > 0));
        Assert.True(peaks.Mid.Average(v => v / 255.0) > 0.85);
        Assert.Single(progress.Items);
    }

    [Fact]
    public async Task WaveformService_ZeroColumnSnapshot_IsNotPersistedToDiskCache()
    {
        var wav = _workspace.Combine("demo-empty-duration.wav");
        WaveformTestAudio.WriteSine(wav, seconds: 0.02, frequency: 440.0);
        var cache = new TrackingWaveformCache();
        var analyzer = new StaticWaveformAnalyzer(WaveformPeaks.Empty(TimeSpan.Zero, 44100));
        var service = new WaveformService(analyzer, cache, new RecordingLogger());

        var result = await service.GetAsync(wav);

        Assert.NotNull(result);
        Assert.Equal(0, result!.ColumnCount);
        Assert.Equal(0, cache.SaveCalls);
    }

    // =====================================================================
    // 4. BufferedAudioSampleProvider: deferred Start, RequestRenderStop,
    //    fatal decode exception propagation, seek-after-error non-hang
    // =====================================================================

    [Fact]
    public void BufferedAudioSampleProvider_DeferredStart_DoesNotDecodeUntilStartCalled()
    {
        const int sampleRate = 10000;
        const int channels = 2;
        var factoryCalls = 0;
        var source = new SyntheticRampSource(sampleRate, channels, totalFrames: 4000);

        using var buffered = new BufferedAudioSampleProvider(
            sourceFactory: () =>
            {
                Interlocked.Increment(ref factoryCalls);
                return source;
            },
            seekSource: _ => { },
            waveFormat: source.WaveFormat,
            initialPosition: TimeSpan.Zero,
            totalDuration: TimeSpan.FromMilliseconds(400),
            bufferMilliseconds: 200,
            prebufferMilliseconds: 40,
            startImmediately: false);

        Thread.Sleep(30);
        Assert.Equal(0, Volatile.Read(ref factoryCalls));
        Assert.True(buffered.IsDecodeThreadStopped);

        buffered.Start();
        Assert.True(buffered.WaitForInitialPrebuffer(2000));
        Assert.Equal(1, Volatile.Read(ref factoryCalls));

        var buf = new float[128 * channels];
        var read = buffered.Read(buf, 0, buf.Length);
        Assert.Equal(buf.Length, read);
        Assert.Equal(1f, buf[0]);
    }

    [Fact]
    public void BufferedAudioSampleProvider_DisposeBeforeStart_SucceedsImmediately()
    {
        var source = new SyntheticRampSource(10000, 2, totalFrames: 2000);
        var buffered = new BufferedAudioSampleProvider(
            sourceFactory: () => source,
            seekSource: _ => { },
            waveFormat: source.WaveFormat,
            initialPosition: TimeSpan.Zero,
            totalDuration: TimeSpan.FromMilliseconds(200),
            startImmediately: false);

        Assert.True(buffered.DisposeAndWait(TimeSpan.FromMilliseconds(200)));
        Assert.True(buffered.IsDecodeThreadStopped);
    }

    [Fact]
    public void BufferedAudioSampleProvider_RequestRenderStop_CausesReadToReturnZeroCleanly()
    {
        var source = new SyntheticRampSource(10000, 2, totalFrames: 20000);
        using var buffered = new BufferedAudioSampleProvider(
            sourceFactory: () => source,
            seekSource: _ => { },
            waveFormat: source.WaveFormat,
            initialPosition: TimeSpan.Zero,
            totalDuration: TimeSpan.FromSeconds(2),
            bufferMilliseconds: 200,
            prebufferMilliseconds: 40);

        Assert.True(buffered.WaitForInitialPrebuffer(2000));
        var buf = new float[256];
        Assert.Equal(buf.Length, buffered.Read(buf, 0, buf.Length));

        buffered.RequestRenderStop();
        Assert.Equal(0, buffered.Read(buf, 0, buf.Length));
        Assert.True(buffered.WaitForRenderStop(50));
    }

    [Fact]
    public void BufferedAudioSampleProvider_FatalDecodeError_DrainsValidSamplesThenThrowsException()
    {
        const int sampleRate = 10000;
        const int channels = 2;
        const int validFrames = 600;
        var failingSource = new FailingAfterFramesSource(sampleRate, channels, validFrames, "simulated decode failure");

        using var buffered = new BufferedAudioSampleProvider(
            sourceFactory: () => failingSource,
            seekSource: _ => { },
            waveFormat: failingSource.WaveFormat,
            initialPosition: TimeSpan.Zero,
            totalDuration: TimeSpan.FromSeconds(2),
            bufferMilliseconds: 200,
            prebufferMilliseconds: 40);

        Assert.True(buffered.WaitForInitialPrebuffer(2000));
        Assert.True(buffered.WaitForDecodeThreadExit(TimeSpan.FromSeconds(2)));

        var buf = new float[200 * channels];
        var drainedSamples = 0;
        InvalidOperationException? thrown = null;
        for (var i = 0; i < 20; i++)
        {
            try
            {
                var read = buffered.Read(buf, 0, buf.Length);
                if (read == 0)
                {
                    break;
                }

                drainedSamples += read;
            }
            catch (InvalidOperationException ex)
            {
                thrown = ex;
                break;
            }
        }

        Assert.Equal(validFrames * channels, drainedSamples);
        Assert.NotNull(thrown);
        Assert.Contains("simulated decode failure", thrown!.Message);
    }

    [Fact]
    public void BufferedAudioSampleProvider_RequestSeekAfterDecodeThreadExit_DoesNotHangInSilence()
    {
        const int sampleRate = 10000;
        const int channels = 2;
        var failingSource = new FailingAfterFramesSource(sampleRate, channels, validFramesBeforeError: 0, "initial decode crash");

        using var buffered = new BufferedAudioSampleProvider(
            sourceFactory: () => failingSource,
            seekSource: _ => { },
            waveFormat: failingSource.WaveFormat,
            initialPosition: TimeSpan.Zero,
            totalDuration: TimeSpan.FromSeconds(2),
            bufferMilliseconds: 200,
            prebufferMilliseconds: 40);

        Assert.True(buffered.WaitForDecodeThreadExit(TimeSpan.FromSeconds(2)));

        // 解码线程已退出后再次 RequestSeek，绝不能陷入 ModeSeeking 永久吐静音。
        buffered.RequestSeek(TimeSpan.FromSeconds(1), resumeAfterSeek: true);

        var buf = new float[200 * channels];
        var ex = Assert.Throws<InvalidOperationException>(() => buffered.Read(buf, 0, buf.Length));
        Assert.Contains("initial decode crash", ex.Message);
    }

    // =====================================================================
    // 5. SmoothVolumeSampleProvider: TriggerFadeIn clears fade-out first
    // =====================================================================

    [Fact]
    public void SmoothVolumeSampleProvider_TriggerFadeInImmediatelyAfterFadeOut_RampsUpCleanly()
    {
        var source = new ConstantSampleProvider(48000, 2, 1f);
        var provider = new SmoothVolumeSampleProvider(source, 0.75f, rampMilliseconds: 8.0);
        var buf = new float[1024];

        provider.Read(buf, 0, buf.Length);
        Assert.Equal(0.75f, buf[^1], 4);

        provider.BeginFadeOut();
        provider.TriggerFadeIn();

        Assert.False(provider.IsFadeOutComplete);
        provider.Read(buf, 0, buf.Length);
        Assert.False(provider.IsFadeOutComplete);
        Assert.InRange(buf[0], 0.001f, 0.01f);
        Assert.Equal(0.75f, buf[^1], 4);
    }

    // =====================================================================
    // 6. FloatToPcm32WaveProvider: dynamic buffer growth & NaN/Inf safety
    // =====================================================================

    [Fact]
    public void FloatToPcm32WaveProvider_LargeBufferRead_UsesSingleSourceReadWithoutChunking()
    {
        var samples = new float[4096];
        Array.Fill(samples, 0.25f);
        var source = new CountingArraySampleProvider(WaveFormat.CreateIeeeFloatWaveFormat(96000, 2), samples);
        var format = ExtensibleWaveFormatFactory.CreatePcm(96000, 2, 32, 24);
        var provider = new FloatToPcm32WaveProvider(source, format, 24);
        var bytes = new byte[4096 * 4];

        var read = provider.Read(bytes, 0, bytes.Length);

        Assert.Equal(bytes.Length, read);
        Assert.Equal(1, source.ReadCalls);
        Assert.Equal(4096, source.LastRequestedCount);
    }

    [Fact]
    public void FloatToPcm32WaveProvider_NonFiniteSamples_ConvertSafelyToZero()
    {
        var source = new CountingArraySampleProvider(
            WaveFormat.CreateIeeeFloatWaveFormat(48000, 2),
            [float.NaN, float.PositiveInfinity, float.NegativeInfinity, 0.5f, -0.5f, 0f]);
        var format = ExtensibleWaveFormatFactory.CreatePcm(48000, 2, 32, 24);
        var provider = new FloatToPcm32WaveProvider(source, format, 24);
        var bytes = new byte[6 * 4];

        var read = provider.Read(bytes, 0, bytes.Length);

        Assert.Equal(bytes.Length, read);
        Assert.Equal(0, BitConverter.ToInt32(bytes, 0));
        Assert.Equal(0, BitConverter.ToInt32(bytes, 4));
        Assert.Equal(0, BitConverter.ToInt32(bytes, 8));
        Assert.Equal(0x40000000, BitConverter.ToInt32(bytes, 12));
        Assert.Equal(unchecked((int)0xC0000000), BitConverter.ToInt32(bytes, 16));
        Assert.Equal(0, BitConverter.ToInt32(bytes, 20));
    }

    // =====================================================================
    // 7. ChannelConversionSampleProvider: ITU-R BS.775 stereo downmix
    // =====================================================================

    [Fact]
    public void ChannelConversionSampleProvider_FivePointOneToStereo_PreservesCenterAndSurroundWithoutClipping()
    {
        // 5.1 声道顺序：FL, FR, FC, LFE, BL, BR
        float[] frames =
        [
            0f, 0f, 1f, 0f, 0f, 0f, // 仅中置 FC
            0f, 0f, 0f, 1f, 0f, 0f, // 仅 LFE（ITU-R BS.775 忽略）
            0f, 0f, 0f, 0f, 1f, 0f, // 仅左环绕 BL
            0f, 0f, 0f, 0f, 0f, 1f, // 仅右环绕 BR
            1f, 1f, 1f, 1f, 1f, 1f, // 全声道满幅（不得削波）
        ];
        var source = new CountingArraySampleProvider(WaveFormat.CreateIeeeFloatWaveFormat(48000, 6), frames);
        var converter = new WasapiAudioPlayer.ChannelConversionSampleProvider(source, targetChannels: 2);
        var output = new float[5 * 2];

        var read = converter.Read(output, 0, output.Length);
        Assert.Equal(output.Length, read);

        var expectedNorm = 1f / (1f + 2f * 0.70710678f);
        var expectedAttenuated = 0.70710678f * expectedNorm;

        // Frame 0: Center -> L == R > 0
        Assert.InRange(output[0], expectedAttenuated - 1e-5f, expectedAttenuated + 1e-5f);
        Assert.Equal(output[0], output[1], 5);

        // Frame 1: LFE -> 0
        Assert.Equal(0f, output[2], 6);
        Assert.Equal(0f, output[3], 6);

        // Frame 2: BL -> L only
        Assert.InRange(output[4], expectedAttenuated - 1e-5f, expectedAttenuated + 1e-5f);
        Assert.Equal(0f, output[5], 6);

        // Frame 3: BR -> R only
        Assert.Equal(0f, output[6], 6);
        Assert.InRange(output[7], expectedAttenuated - 1e-5f, expectedAttenuated + 1e-5f);

        // Frame 4: Full-scale all channels -> strictly <= 1.0f
        Assert.InRange(output[8], 0.999f, 1.0001f);
        Assert.InRange(output[9], 0.999f, 1.0001f);
    }

    [Fact]
    public void ChannelConversionSampleProvider_SevenPointOneToStereo_PreservesSideSurroundsWithoutClipping()
    {
        // 7.1 声道顺序：FL, FR, FC, LFE, BL, BR, SL, SR
        float[] frames =
        [
            0f, 0f, 0f, 0f, 0f, 0f, 1f, 0f, // 仅 SL
            0f, 0f, 0f, 0f, 0f, 0f, 0f, 1f, // 仅 SR
            1f, 1f, 1f, 1f, 1f, 1f, 1f, 1f, // 全声道满幅
        ];
        var source = new CountingArraySampleProvider(WaveFormat.CreateIeeeFloatWaveFormat(48000, 8), frames);
        var converter = new WasapiAudioPlayer.ChannelConversionSampleProvider(source, targetChannels: 2);
        var output = new float[3 * 2];

        Assert.Equal(output.Length, converter.Read(output, 0, output.Length));
        Assert.True(output[0] > 0.2f);
        Assert.Equal(0f, output[1], 6);
        Assert.Equal(0f, output[2], 6);
        Assert.True(output[3] > 0.2f);
        Assert.InRange(output[4], 0.999f, 1.0001f);
        Assert.InRange(output[5], 0.999f, 1.0001f);
    }

    // =====================================================================
    // 8. CueSegmentReader: exact frame count (no 1-frame Math.Ceiling overshoot)
    // =====================================================================

    [Fact]
    public void CueSegmentReader_ReadsExactFrameCountWithoutOvershoot()
    {
        const int sampleRate = 44100;
        const int channels = 2;
        using var inner = new ExactFrameReader(sampleRate, channels, totalFrames: sampleRate * 5);

        // 1/3 秒 = 14700 帧（精确整数帧）；旧 Math.Ceiling 随余数误差容易多读 1 帧。
        var start = TimeSpan.FromSeconds(1.0);
        var duration = TimeSpan.FromSeconds(1.0 / 3.0);
        const long expectedFrames = 14700;

        using var segment = new CueSegmentReader(inner, start, duration);
        var buf = new float[63 * channels]; // 故意使用不能整除 14700 的块大小
        long totalSamples = 0;
        int read;
        while ((read = segment.Read(buf, 0, buf.Length)) > 0)
        {
            totalSamples += read;
        }

        Assert.Equal(expectedFrames * channels, totalSamples);
        Assert.Equal(0, segment.Read(buf, 0, buf.Length));

        // 跳转到段内 5000 帧处，应精确读出剩余 9700 帧。
        segment.CurrentTime = TimeSpan.FromSeconds(5000.0 / sampleRate);
        long tailSamples = 0;
        while ((read = segment.Read(buf, 0, buf.Length)) > 0)
        {
            tailSamples += read;
        }

        Assert.Equal((expectedFrames - 5000) * channels, tailSamples);
    }

    // =====================================================================
    // 9. SharedAudioFileReader: 64-bit float WAV FFmpeg fallback (BUG-18)
    // =====================================================================

    [Fact]
    public void SharedAudioFileReader_Extensible64BitFloatWav_FallsBackToFfmpegAndReleasesHandle()
    {
        var path = _workspace.Combine("demo-float64-extensible.wav");
        const int sampleRate = 48000;
        const int frames = 4800; // 100 ms
        CreateExtensibleFloat64StereoWav(path, sampleRate, frames, frequencyHz: 440.0);

        using (var reader = new SharedAudioFileReader(path))
        {
            Assert.StartsWith("FFmpeg", reader.DecoderName, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(sampleRate, reader.WaveFormat.SampleRate);
            Assert.Equal(2, reader.WaveFormat.Channels);
            Assert.InRange(reader.TotalTime.TotalSeconds, 0.095, 0.105);

            var buf = new float[2048];
            var totalSamples = 0;
            var peak = 0f;
            int read;
            while ((read = reader.Read(buf, 0, buf.Length)) > 0)
            {
                totalSamples += read;
                for (var i = 0; i < read; i++)
                {
                    Assert.True(float.IsFinite(buf[i]));
                    var abs = Math.Abs(buf[i]);
                    if (abs > peak)
                    {
                        peak = abs;
                    }
                }
            }

            Assert.Equal(frames * 2, totalSamples);
            Assert.InRange(peak, 0.45f, 0.55f);
        }

        // 关闭后句柄必须完全释放（FileShare.None 校验）。
        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
        }
    }

    [Fact]
    public void SharedAudioFileReader_UnknownVendorExtensibleGuid_RethrowsNotSupportedWithoutLeakingHandle()
    {
        var path = _workspace.Combine("demo-unknown-guid.wav");
        ExtensibleWaveFile.Create(
            path,
            channels: 2,
            sampleRate: 48000,
            frames: 100,
            bitsPerSample: 16,
            subFormat: new Guid("deadbeef-1234-5678-9abc-def012345678"));

        var error = Assert.Throws<NotSupportedException>(() => new SharedAudioFileReader(path));
        Assert.Contains("WAVE_FORMAT_EXTENSIBLE", error.Message);

        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
        }
    }

    // =====================================================================
    // 10. OnnxBeatThisSessionHost non-blocking Unload/Dispose & BpmService
    // =====================================================================

    [Fact]
    public async Task OnnxBeatThisSessionHost_UnloadDuringActiveRun_ReturnsImmediatelyAndDefersCleanup()
    {
        using var host = new OnnxBeatThisSessionHost(new RecordingLogger());
        var runEntered = new ManualResetEventSlim(false);
        var allowFinish = new ManualResetEventSlim(false);
        var deferredUnloadCount = 0;

        host.ExecuteOverrideForTesting = (_, _, _) =>
        {
            runEntered.Set();
            allowFinish.Wait(5000);
            return (new float[OnnxBeatThisSessionHost.ChunkFrames], "CPU");
        };
        host.OnDeferredUnloadForTesting = () => Interlocked.Increment(ref deferredUnloadCount);

        var mel = new float[OnnxBeatThisSessionHost.ChunkFrames * MelSpectrogramMath.NumMels];
        var runTask = Task.Run(() => host.RunChunk("demo-model.onnx", preferGpu: false, mel));
        Assert.True(runEntered.Wait(2000));
        Assert.Equal(1, host.ActiveRunCount);

        // Unload 在活动推理期间必须立刻返回，不得被锁阻塞。
        var sw = Stopwatch.StartNew();
        host.Unload();
        sw.Stop();

        Assert.True(sw.Elapsed < TimeSpan.FromMilliseconds(250), $"Unload blocked for {sw.ElapsedMilliseconds} ms.");
        Assert.True(host.IsUnloadPending);
        Assert.Equal(0, Volatile.Read(ref deferredUnloadCount));

        allowFinish.Set();
        var (logits, ep) = await runTask;
        Assert.Equal(OnnxBeatThisSessionHost.ChunkFrames, logits.Length);
        Assert.Equal("CPU", ep);
        Assert.Equal(0, host.ActiveRunCount);
        Assert.False(host.IsUnloadPending);
        Assert.Equal(1, Volatile.Read(ref deferredUnloadCount));
    }

    [Fact]
    public async Task OnnxBeatThisSessionHost_DisposeDuringActiveRun_ReturnsImmediatelyAndRejectsFutureRuns()
    {
        var host = new OnnxBeatThisSessionHost(new RecordingLogger());
        var runEntered = new ManualResetEventSlim(false);
        var allowFinish = new ManualResetEventSlim(false);
        var deferredCleanupFired = new ManualResetEventSlim(false);

        host.ExecuteOverrideForTesting = (_, _, _) =>
        {
            runEntered.Set();
            allowFinish.Wait(5000);
            return (new float[OnnxBeatThisSessionHost.ChunkFrames], "CPU");
        };
        host.OnDeferredUnloadForTesting = () => deferredCleanupFired.Set();

        var mel = new float[OnnxBeatThisSessionHost.ChunkFrames * MelSpectrogramMath.NumMels];
        var runTask = Task.Run(() => host.RunChunk("demo-model.onnx", preferGpu: false, mel));
        Assert.True(runEntered.Wait(2000));

        var sw = Stopwatch.StartNew();
        host.Dispose();
        sw.Stop();

        Assert.True(sw.Elapsed < TimeSpan.FromMilliseconds(250), $"Dispose blocked for {sw.ElapsedMilliseconds} ms.");

        allowFinish.Set();
        await runTask;
        Assert.True(deferredCleanupFired.Wait(2000));
        Assert.Throws<ObjectDisposedException>(() => host.RunChunk("demo-model.onnx", preferGpu: false, mel));
    }

    [Fact]
    public async Task BpmService_DisposeWhileMeasureActive_DoesNotThrowObjectDisposedInFinally()
    {
        var wav = _workspace.Combine("demo-bpm-dispose.wav");
        WaveformTestAudio.WriteSine(wav, seconds: 1.0, frequency: 440.0);
        var analyzeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseAnalyze = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var fakeAnalyzer = new BlockingBpmAnalyzer(analyzeStarted, releaseAnalyze);
        var service = new BpmService(
            fakeAnalyzer,
            new InMemoryBpmCache(),
            new StubTagService(),
            () => new BpmSettings(),
            new RecordingLogger());

        var measureTask = service.MeasureAsync(wav);
        await analyzeStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));

        service.Dispose();
        releaseAnalyze.TrySetResult();

        var (result, _) = await measureTask.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(120.0, result.Bpm);
    }

    // =====================================================================
    // 11. WasapiAudioPlayer: PlaybackSessionId & LoadAsync generation guard
    // =====================================================================

    [Fact]
    public async Task WasapiAudioPlayer_SessionIdAndLoadGeneration_IncrementMonotonically()
    {
        var events = new List<AudioPlaybackStateChangedEventArgs>();
        var gate = new object();
        using var player = new WasapiAudioPlayer(new RecordingLogger())
        {
            Volume = 0, // ADR-012: muted
            ReaderFactoryOverride = _ => new ExactFrameReader(44100, 2, 44100)
        };
        player.StateChanged += (_, args) =>
        {
            lock (gate)
            {
                events.Add(args);
            }
        };

        Assert.Equal(0L, player.PlaybackSessionId);

        await player.LoadAsync("Demo Track 01.wav", playWhenReady: false);
        var session1 = player.PlaybackSessionId;
        Assert.True(session1 > 0);

        await player.LoadAsync("Demo Track 02.wav", playWhenReady: false);
        var session2 = player.PlaybackSessionId;
        Assert.True(session2 > session1);

        player.Stop();
        var session3 = player.PlaybackSessionId;
        Assert.True(session3 > session2);

        lock (gate)
        {
            Assert.NotEmpty(events);
            Assert.All(events, e => Assert.True(e.SessionId > 0));
            Assert.Equal(session3, events[^1].SessionId);
        }
    }

    // =====================================================================
    // Helpers
    // =====================================================================

    private static float[] CreateMonoTone(int sampleRate, double frequencyHz, float amplitude, int frames)
    {
        var samples = new float[frames];
        for (var i = 0; i < frames; i++)
        {
            samples[i] = (float)(amplitude * Math.Sin(2.0 * Math.PI * frequencyHz * i / sampleRate));
        }

        return samples;
    }

    private static float[] CreateStereoTone(int sampleRate, double frequencyHz, float amplitude, int frames)
    {
        var samples = new float[frames * 2];
        for (var i = 0; i < frames; i++)
        {
            var value = (float)(amplitude * Math.Sin(2.0 * Math.PI * frequencyHz * i / sampleRate));
            samples[i * 2] = value;
            samples[i * 2 + 1] = value;
        }

        return samples;
    }

    private static void CreateExtensibleFloat64StereoWav(string path, int sampleRate, int frames, double frequencyHz)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        const int channels = 2;
        const int bitsPerSample = 64;
        const int blockAlign = channels * (bitsPerSample / 8);
        var dataSize = frames * blockAlign;
        var subFormatBytes = ExtensibleWaveFile.SubFormatIeeeFloat.ToByteArray();

        using var stream = File.Create(path);
        using var writer = new BinaryWriter(stream, Encoding.ASCII, leaveOpen: true);
        writer.Write("RIFF"u8);
        writer.Write(0);
        writer.Write("WAVE"u8);
        writer.Write("fmt "u8);
        writer.Write(40);
        writer.Write((ushort)0xFFFE); // WAVE_FORMAT_EXTENSIBLE
        writer.Write((ushort)channels);
        writer.Write(sampleRate);
        writer.Write(sampleRate * blockAlign);
        writer.Write((ushort)blockAlign);
        writer.Write((ushort)bitsPerSample);
        writer.Write((ushort)22);
        writer.Write((ushort)bitsPerSample);
        writer.Write(0x3); // FL | FR
        writer.Write(subFormatBytes);
        writer.Write("fact"u8);
        writer.Write(4);
        writer.Write(frames);
        writer.Write("data"u8);
        writer.Write(dataSize);

        for (var i = 0; i < frames; i++)
        {
            var sample = 0.5 * Math.Sin(2.0 * Math.PI * frequencyHz * i / sampleRate);
            writer.Write(sample);
            writer.Write(sample);
        }

        writer.Flush();
        writer.Seek(4, SeekOrigin.Begin);
        writer.Write((int)(stream.Length - 8));
        writer.Flush();
    }

    private sealed class UnknownDurationSineReader : ISampleAudioReader
    {
        private readonly int _sampleRate;
        private readonly int _channels;
        private readonly int _totalFrames;
        private readonly double _frequencyHz;
        private int _frameCursor;

        public UnknownDurationSineReader(int sampleRate, int channels, int totalFrames, double frequencyHz)
        {
            _sampleRate = sampleRate;
            _channels = channels;
            _totalFrames = totalFrames;
            _frequencyHz = frequencyHz;
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, channels);
        }

        public string DecoderName => "UnknownDurationTestReader";
        public WaveFormat WaveFormat { get; }
        public TimeSpan TotalTime => TimeSpan.Zero;

        public TimeSpan CurrentTime
        {
            get => TimeSpan.FromSeconds((double)_frameCursor / _sampleRate);
            set => _frameCursor = Math.Clamp((int)Math.Round(value.TotalSeconds * _sampleRate), 0, _totalFrames);
        }

        public int Read(float[] buffer, int offset, int count)
        {
            var framesWanted = count / _channels;
            var remaining = _totalFrames - _frameCursor;
            var frames = Math.Min(framesWanted, remaining);
            if (frames <= 0)
            {
                return 0;
            }

            for (var i = 0; i < frames; i++)
            {
                var value = (float)(0.5 * Math.Sin(2.0 * Math.PI * _frequencyHz * (_frameCursor + i) / _sampleRate));
                for (var c = 0; c < _channels; c++)
                {
                    buffer[offset + i * _channels + c] = value;
                }
            }

            _frameCursor += frames;
            return frames * _channels;
        }

        public void Dispose() { }
    }

    private sealed class ExactFrameReader : ISampleAudioReader
    {
        private readonly int _sampleRate;
        private readonly int _channels;
        private readonly long _totalFrames;
        private long _cursor;

        public ExactFrameReader(int sampleRate, int channels, long totalFrames)
        {
            _sampleRate = sampleRate;
            _channels = channels;
            _totalFrames = totalFrames;
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, channels);
            TotalTime = TimeSpan.FromSeconds((double)totalFrames / sampleRate);
        }

        public string DecoderName => "ExactFrameTestReader";
        public WaveFormat WaveFormat { get; }
        public TimeSpan TotalTime { get; }

        public TimeSpan CurrentTime
        {
            get => TimeSpan.FromSeconds((double)_cursor / _sampleRate);
            set => _cursor = Math.Clamp((long)Math.Round(value.TotalSeconds * _sampleRate), 0, _totalFrames);
        }

        public int Read(float[] buffer, int offset, int count)
        {
            var framesWanted = count / _channels;
            var frames = (int)Math.Min(framesWanted, Math.Max(0, _totalFrames - _cursor));
            if (frames <= 0)
            {
                return 0;
            }

            Array.Clear(buffer, offset, frames * _channels);
            _cursor += frames;
            return frames * _channels;
        }

        public void Dispose() { }
    }

    private sealed class SyntheticRampSource : ISampleProvider
    {
        private readonly int _channels;
        private readonly long _totalFrames;
        private long _cursor;

        public SyntheticRampSource(int sampleRate, int channels, long totalFrames)
        {
            _channels = channels;
            _totalFrames = totalFrames;
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, channels);
        }

        public WaveFormat WaveFormat { get; }

        public int Read(float[] buffer, int offset, int count)
        {
            var frames = (int)Math.Min(count / _channels, Math.Max(0, _totalFrames - _cursor));
            for (var f = 0; f < frames; f++)
            {
                var v = _cursor + f + 1;
                for (var c = 0; c < _channels; c++)
                {
                    buffer[offset + f * _channels + c] = v;
                }
            }

            _cursor += frames;
            return frames * _channels;
        }
    }

    private sealed class FailingAfterFramesSource : ISampleProvider
    {
        private readonly int _channels;
        private readonly int _validFrames;
        private readonly string _message;
        private int _framesEmitted;

        public FailingAfterFramesSource(int sampleRate, int channels, int validFramesBeforeError, string message)
        {
            _channels = channels;
            _validFrames = validFramesBeforeError;
            _message = message;
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, channels);
        }

        public WaveFormat WaveFormat { get; }

        public int Read(float[] buffer, int offset, int count)
        {
            var remaining = _validFrames - _framesEmitted;
            if (remaining <= 0)
            {
                throw new InvalidOperationException(_message);
            }

            var frames = Math.Min(count / _channels, remaining);
            for (var f = 0; f < frames; f++)
            {
                for (var c = 0; c < _channels; c++)
                {
                    buffer[offset + f * _channels + c] = 0.25f;
                }
            }

            _framesEmitted += frames;
            return frames * _channels;
        }
    }

    private sealed class ConstantSampleProvider : ISampleProvider
    {
        private readonly float _value;

        public ConstantSampleProvider(int sampleRate, int channels, float value)
        {
            _value = value;
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, channels);
        }

        public WaveFormat WaveFormat { get; }

        public int Read(float[] buffer, int offset, int count)
        {
            Array.Fill(buffer, _value, offset, count);
            return count;
        }
    }

    private sealed class CountingArraySampleProvider(WaveFormat waveFormat, float[] samples) : ISampleProvider
    {
        private int _position;

        public WaveFormat WaveFormat { get; } = waveFormat;
        public int ReadCalls { get; private set; }
        public int LastRequestedCount { get; private set; }

        public int Read(float[] buffer, int offset, int count)
        {
            ReadCalls++;
            LastRequestedCount = count;
            var available = Math.Min(count, samples.Length - _position);
            Array.Copy(samples, _position, buffer, offset, available);
            _position += available;
            return available;
        }
    }

    private sealed class StaticWaveformAnalyzer(WaveformPeaks result) : IWaveformAnalyzer
    {
        public int Version => 2;

        public Task<WaveformPeaks> AnalyzeAsync(
            string filePath,
            IProgress<WaveformPeaks>? progress = null,
            CancellationToken cancellationToken = default) => Task.FromResult(result);
    }

    private sealed class TrackingWaveformCache : IWaveformCache
    {
        private int _saveCalls;
        public int SaveCalls => Volatile.Read(ref _saveCalls);
        public string Directory => "tracking-cache";
        public Task<WaveformPeaks?> TryLoadAsync(string filePath, CancellationToken cancellationToken = default) =>
            Task.FromResult<WaveformPeaks?>(null);
        public Task SaveAsync(string filePath, WaveformPeaks peaks, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _saveCalls);
            return Task.CompletedTask;
        }
        public void Invalidate(string filePath) { }
        public Task ClearAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RelocateAsync(string newRoot, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<int> TrimAsync(CancellationToken cancellationToken = default) => Task.FromResult(0);
    }

    private sealed class BlockingBpmAnalyzer(
        TaskCompletionSource started,
        TaskCompletionSource release) : IBpmAnalyzer
    {
        public string AlgorithmId => "demo-bpm-test";
        public int Version => 1;

        public async Task<BpmAnalysisResult> AnalyzeAsync(
            string filePath,
            IProgress<BpmAnalysisProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            started.TrySetResult();
            await release.Task.ConfigureAwait(false);
            return new BpmAnalysisResult(
                Bpm: 120.0,
                Confidence: 0.95,
                Candidates: [new BpmCandidate(120.0, 1.0)],
                IsVariableTempoSuspected: false,
                AlgorithmId: AlgorithmId,
                AlgorithmVersion: Version,
                ExecutionProvider: "CPU",
                Elapsed: TimeSpan.FromMilliseconds(10),
                IsReliable: true);
        }

        public void UnloadRuntime() { }

        public BpmModelStatus GetModelStatus() => new(
            new BpmModelAvailability(BpmModelKind.Small0, "small0", BpmFormatter.Small0FileName, true, null, "."),
            new BpmModelAvailability(BpmModelKind.Final0, "final0", BpmFormatter.Final0FileName, false, null, "."),
            BpmModelKind.Small0);

        public void Dispose() { }
    }

    private sealed class InMemoryBpmCache : IBpmCache
    {
        private BpmCacheEntry? _entry;

        public Task<BpmCacheEntry?> TryGetAsync(string filePath, CancellationToken cancellationToken = default) =>
            Task.FromResult(_entry);

        public Task SaveMeasuredAsync(BpmCacheEntry entry, CancellationToken cancellationToken = default)
        {
            _entry = entry;
            return Task.CompletedTask;
        }

        public Task SaveManualAsync(string filePath, long fileSize, DateTime modifiedAtUtc, long durationMs, double manualBpm,
            CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task ClearManualAsync(string filePath, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task UpdateFileStampAsync(string filePath, long fileSize, DateTime modifiedAtUtc, long durationMs,
            CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task MovePathAsync(string oldPath, string newPath, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task DeletePathsAsync(IReadOnlyList<string> paths, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<int> ClearMeasuredAsync(CancellationToken cancellationToken = default) => Task.FromResult(0);

        public Task<BpmCacheStats> GetStatsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new BpmCacheStats(0, 0, 0));
    }

    private sealed class StubTagService : ITagService
    {
        public AudioTagData Read(string path, bool includeCover = true) => new(
            Title: "Demo Track 01",
            Artist: "Demo Artist",
            Album: "Demo Album A",
            AlbumArtist: "Demo Artist",
            Composer: string.Empty,
            Genre: string.Empty,
            Comment: string.Empty,
            Year: 2026,
            TrackNumber: 1,
            DiscNumber: 1,
            DurationMs: 1000,
            Bitrate: 1411,
            SampleRate: 44100,
            Channels: 2,
            Codec: "WAV",
            CoverBytes: null,
            CoverMime: null);

        public void Write(string path, TagEditModel edit) { }
    }
}
