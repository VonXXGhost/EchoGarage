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
}
