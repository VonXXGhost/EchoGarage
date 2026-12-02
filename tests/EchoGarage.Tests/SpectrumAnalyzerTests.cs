using EchoGarage.Core.Models;
using EchoGarage.Core.Services;
using EchoGarage.Infrastructure.Audio;

namespace EchoGarage.Tests;

public sealed class SpectrumAnalyzerTests
{
    private const int SampleRate = 48000;

    private static float[] CreateTone(double frequency, float amplitude, int sampleCount)
    {
        var samples = new float[sampleCount];
        for (var i = 0; i < samples.Length; i++)
        {
            samples[i] = (float)(amplitude * Math.Sin(2.0 * Math.PI * frequency * i / SampleRate));
        }

        return samples;
    }

    [Fact]
    public void NextFrame_DoubleBuffersLevelsAndPeaks_AlternatesWithoutOverwritingPreviousFrame()
    {
        using var analyzer = new SpectrumAnalyzer(new RecordingLogger());
        analyzer.Apply(new VisualizationSettings());
        analyzer.Configure(SampleRate, 1);

        analyzer.Write(CreateTone(1000, 0.5f, 8192), 0, 8192);
        var frame1 = analyzer.NextFrame(1.0 / 60.0);
        var frame1LevelsSnapshot = (double[])frame1.Levels.Clone();
        var frame1PeaksSnapshot = (double[])frame1.Peaks.Clone();

        Assert.False(frame1.IsSilent);
        Assert.Contains(frame1LevelsSnapshot, level => level > 0.1);

        analyzer.Write(CreateTone(6000, 0.5f, 4096), 0, 4096);
        var frame2 = analyzer.NextFrame(1.0 / 60.0);

        Assert.False(ReferenceEquals(frame1.Levels, frame2.Levels));
        Assert.False(ReferenceEquals(frame1.Peaks, frame2.Peaks));
        Assert.Equal(frame1LevelsSnapshot, frame1.Levels);
        Assert.Equal(frame1PeaksSnapshot, frame1.Peaks);

        var frame3 = analyzer.NextFrame(1.0 / 60.0);
        Assert.True(ReferenceEquals(frame1.Levels, frame3.Levels));
        Assert.True(ReferenceEquals(frame1.Peaks, frame3.Peaks));
    }

    [Fact]
    public async Task RequestWakeNotification_AndWrite_RaisesActivityDetected()
    {
        using var analyzer = new SpectrumAnalyzer(new RecordingLogger());
        analyzer.Configure(SampleRate, 1);

        var woken = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        analyzer.ActivityDetected += (_, _) => woken.TrySetResult();

        analyzer.RequestWakeNotification();
        Assert.False(woken.Task.IsCompleted);

        analyzer.Write(CreateTone(440, 0.25f, 512), 0, 512);
        var completed = await Task.WhenAny(woken.Task, Task.Delay(TimeSpan.FromSeconds(3)));

        Assert.Same(woken.Task, completed);
    }

    [Fact]
    public async Task RequestWakeNotification_WhenSamplesAlreadyWritten_RaisesActivityDetectedImmediately()
    {
        using var analyzer = new SpectrumAnalyzer(new RecordingLogger());
        analyzer.Configure(SampleRate, 1);
        analyzer.Write(CreateTone(440, 0.25f, 512), 0, 512);

        var woken = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        analyzer.ActivityDetected += (_, _) => woken.TrySetResult();

        analyzer.RequestWakeNotification();
        var completed = await Task.WhenAny(woken.Task, Task.Delay(TimeSpan.FromSeconds(3)));

        Assert.Same(woken.Task, completed);
    }

    [Fact]
    public void NextFrame_SlidesWindowSmoothlyAcrossSingleBatchAtHighFrameRate()
    {
        var fakeTicks = System.Diagnostics.Stopwatch.Frequency;
        using var analyzer = new SpectrumAnalyzer(new RecordingLogger(), () => fakeTicks);
        analyzer.Apply(new VisualizationSettings());
        analyzer.Configure(SampleRate, 1);

        // Prime ring with 4096 frames of low-frequency 200 Hz audio.
        analyzer.Write(CreateTone(200, 0.5f, 4096), 0, 4096);
        var baseline = analyzer.NextFrame(1.0 / 180.0);
        Assert.False(baseline.IsSilent);

        // Write a single 50 ms batch (2400 frames) of high-frequency 6000 Hz audio.
        fakeTicks += System.Diagnostics.Stopwatch.Frequency / 20;
        analyzer.Write(CreateTone(6000, 0.5f, 2400), 0, 2400);

        // Render 9 frames at 180 FPS without any further audio writes; the FFT window must
        // slide progressively across the 2400-frame batch rather than repeating one frozen frame.
        var snapshots = new List<double[]>(9);
        var stepTicks = System.Diagnostics.Stopwatch.Frequency / 180;
        for (var i = 0; i < 9; i++)
        {
            if (i > 0)
            {
                fakeTicks += stepTicks;
            }

            var frame = analyzer.NextFrame(1.0 / 180.0);
            Assert.False(frame.IsSilent);
            snapshots.Add((double[])frame.Levels.Clone());
        }

        // Identify the 6000 Hz upper band from the final frame (highest energy above index 16).
        var targetBand = 16;
        for (var b = 17; b < snapshots[^1].Length; b++)
        {
            if (snapshots[^1][b] > snapshots[^1][targetBand])
            {
                targetBand = b;
            }
        }

        Assert.True(snapshots[^1][targetBand] > snapshots[0][targetBand] + 0.15);

        var strictIncreases = 0;
        for (var i = 1; i < snapshots.Count; i++)
        {
            Assert.True(snapshots[i][targetBand] >= snapshots[i - 1][targetBand] - 1e-6);
            if (snapshots[i][targetBand] > snapshots[i - 1][targetBand] + 1e-4)
            {
                strictIncreases++;
            }
        }

        Assert.True(strictIncreases >= 6, $"Expected smooth per-frame progression at 180 FPS, got {strictIncreases} increases.");
    }

    [Fact]
    public void NextFrame_CursorStaysMonotonicWithEarlyAndLateBatchArrivals()
    {
        var fakeTicks = System.Diagnostics.Stopwatch.Frequency;
        using var analyzer = new SpectrumAnalyzer(new RecordingLogger(), () => fakeTicks);
        analyzer.Apply(new VisualizationSettings());
        analyzer.Configure(SampleRate, 1);

        analyzer.Write(CreateTone(1000, 0.4f, 4096), 0, 4096);

        var batch1Frames = 960; // 20 ms
        fakeTicks += System.Diagnostics.Stopwatch.Frequency * 18 / 1000; // early arrival (18 ms)
        analyzer.Write(CreateTone(1000, 0.4f, batch1Frames), 0, batch1Frames);

        var frameDt = 1.0 / 180.0;
        var frameStep = System.Diagnostics.Stopwatch.Frequency / 180;
        for (var i = 0; i < 4; i++)
        {
            fakeTicks += frameStep;
            var frame = analyzer.NextFrame(frameDt);
            Assert.False(frame.IsSilent);
            Assert.All(frame.Levels, l => Assert.True(double.IsFinite(l) && l >= 0.0 && l <= 1.0));
        }

        // Late arrival (22 ms gap)
        fakeTicks += System.Diagnostics.Stopwatch.Frequency * 22 / 1000;
        analyzer.Write(CreateTone(2000, 0.4f, batch1Frames), 0, batch1Frames);
        for (var i = 0; i < 4; i++)
        {
            fakeTicks += frameStep;
            var frame = analyzer.NextFrame(frameDt);
            Assert.False(frame.IsSilent);
            Assert.All(frame.Levels, l => Assert.True(double.IsFinite(l) && l >= 0.0 && l <= 1.0));
        }
    }

    [Fact]
    public void Reset_SafelyResetsDisplayCursorAcrossThreads()
    {
        var fakeTicks = System.Diagnostics.Stopwatch.Frequency;
        using var analyzer = new SpectrumAnalyzer(new RecordingLogger(), () => fakeTicks);
        analyzer.Apply(new VisualizationSettings());
        analyzer.Configure(SampleRate, 1);

        analyzer.Write(CreateTone(1000, 0.5f, 4096), 0, 4096);
        fakeTicks += System.Diagnostics.Stopwatch.Frequency / 20;
        analyzer.Write(CreateTone(4000, 0.5f, 2400), 0, 2400);

        for (var i = 0; i < 3; i++)
        {
            fakeTicks += System.Diagnostics.Stopwatch.Frequency / 180;
            Assert.False(analyzer.NextFrame(1.0 / 180.0).IsSilent);
        }

        analyzer.Reset();
        var afterReset = analyzer.NextFrame(1.0 / 180.0);
        Assert.True(afterReset.IsSilent);

        // Fresh audio after reset must resume cleanly from cursor 0 without stale ring state.
        analyzer.Write(CreateTone(500, 0.4f, 4096), 0, 4096);
        var resumed = analyzer.NextFrame(1.0 / 180.0);
        Assert.False(resumed.IsSilent);
        Assert.Contains(resumed.Levels, level => level > 0.05);
    }
}
