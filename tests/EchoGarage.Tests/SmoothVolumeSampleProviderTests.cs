using EchoGarage.Infrastructure.Audio;
using NAudio.Wave;

namespace EchoGarage.Tests;

public sealed class SmoothVolumeSampleProviderTests
{
    private sealed class ConstantSampleProvider : ISampleProvider
    {
        private readonly float _value;

        public ConstantSampleProvider(int sampleRate, int channels, float value = 1f)
        {
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, channels);
            _value = value;
        }

        public WaveFormat WaveFormat { get; }

        public int Read(float[] buffer, int offset, int count)
        {
            Array.Fill(buffer, _value, offset, count);
            return count;
        }
    }

    [Fact]
    public void Constructor_NullSource_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => new SmoothVolumeSampleProvider(null!, 1f));
    }

    [Fact]
    public void InitialRead_RampsSmoothlyFromZeroAndKeepsStereoBalanced()
    {
        // 48000 Hz * 8 ms = 384 frames (768 stereo samples)
        var source = new ConstantSampleProvider(48000, 2, 1f);
        var provider = new SmoothVolumeSampleProvider(source, 0.8f, rampMilliseconds: 8.0);
        var buffer = new float[1024]; // 512 frames

        var read = provider.Read(buffer, 0, buffer.Length);

        Assert.Equal(buffer.Length, read);
        // First frame starts near 0 + step (not jumping straight to 0.8)
        Assert.InRange(buffer[0], 0.001f, 0.01f);
        Assert.Equal(buffer[0], buffer[1]);

        // Strictly non-decreasing across frames and stereo L/R identical on every frame
        for (var frame = 0; frame < 512; frame++)
        {
            var left = buffer[frame * 2];
            var right = buffer[frame * 2 + 1];
            Assert.Equal(left, right);
            if (frame > 0)
            {
                Assert.True(left >= buffer[(frame - 1) * 2] - 1e-6f);
            }
        }

        // Reaches target gain 0.8 after 384 frames
        Assert.Equal(0.8f, buffer[400 * 2], 4);
    }

    [Fact]
    public void TargetGainChange_RampsGraduallyAndClampsToUnitRange()
    {
        var source = new ConstantSampleProvider(48000, 1, 1f);
        var provider = new SmoothVolumeSampleProvider(source, 1f, rampMilliseconds: 8.0);
        var warmup = new float[512];
        provider.Read(warmup, 0, warmup.Length);
        Assert.Equal(1f, warmup[^1], 4);

        provider.TargetGain = 0.25f;
        var buffer = new float[512];
        provider.Read(buffer, 0, buffer.Length);

        Assert.True(buffer[0] < 1f && buffer[0] > 0.9f);
        Assert.Equal(0.25f, buffer[^1], 4);

        provider.TargetGain = 2.5f;
        Assert.Equal(1f, provider.TargetGain);
        provider.TargetGain = -1f;
        Assert.Equal(0f, provider.TargetGain);
    }

    [Fact]
    public void BeginFadeOut_RampsToZeroAndMarksComplete()
    {
        var source = new ConstantSampleProvider(48000, 2, 1f);
        var provider = new SmoothVolumeSampleProvider(source, 1f, rampMilliseconds: 8.0);
        var warmup = new float[1024];
        provider.Read(warmup, 0, warmup.Length);
        Assert.False(provider.IsFadeOutComplete);

        provider.BeginFadeOut();
        var fadeBuffer = new float[1024]; // 512 frames > 384 ramp frames
        provider.Read(fadeBuffer, 0, fadeBuffer.Length);

        Assert.True(provider.IsFadeOutComplete);
        Assert.True(fadeBuffer[0] < 1f);
        Assert.Equal(0f, fadeBuffer[^1], 5);

        // Subsequent reads stay silenced until fade-in or TargetGain update
        var silence = new float[128];
        provider.Read(silence, 0, silence.Length);
        Assert.All(silence, s => Assert.Equal(0f, s));
    }

    [Fact]
    public void TriggerFadeIn_AfterFadeOut_ResetsGainAndRampsBackUp()
    {
        var source = new ConstantSampleProvider(48000, 1, 1f);
        var provider = new SmoothVolumeSampleProvider(source, 0.6f, rampMilliseconds: 8.0);
        var buffer = new float[512];
        provider.Read(buffer, 0, buffer.Length);

        provider.BeginFadeOut();
        provider.Read(buffer, 0, buffer.Length);
        Assert.True(provider.IsFadeOutComplete);

        provider.TriggerFadeIn();
        Assert.False(provider.IsFadeOutComplete);
        provider.Read(buffer, 0, buffer.Length);

        Assert.InRange(buffer[0], 0.001f, 0.01f);
        Assert.Equal(0.6f, buffer[^1], 4);
    }

    [Fact]
    public void ZeroGain_ClearsOutputBuffer()
    {
        var source = new ConstantSampleProvider(48000, 2, 1f);
        var provider = new SmoothVolumeSampleProvider(source, 0f, rampMilliseconds: 8.0);
        var buffer = new float[256];

        provider.Read(buffer, 0, buffer.Length);

        Assert.All(buffer, sample => Assert.Equal(0f, sample));
    }

    [Fact]
    public async Task WaitForFadeOut_SignalsSynchronouslyWhenFadeOutCompletes()
    {
        var source = new ConstantSampleProvider(48000, 2, 1f);
        var provider = new SmoothVolumeSampleProvider(source, 1f, rampMilliseconds: 8.0);
        var warmup = new float[1024];
        provider.Read(warmup, 0, warmup.Length);

        provider.BeginFadeOut();
        Assert.False(provider.WaitForFadeOut(0));

        var drainTask = Task.Run(() =>
        {
            Thread.Sleep(15);
            var fadeBuffer = new float[1024];
            provider.Read(fadeBuffer, 0, fadeBuffer.Length);
        });

        Assert.True(provider.WaitForFadeOut(1000));
        Assert.True(provider.IsFadeOutComplete);
        await drainTask;
    }

    [Fact]
    public void TargetGainChange_DuringFadeOut_DoesNotCancelFadeOut()
    {
        var source = new ConstantSampleProvider(48000, 2, 1f);
        var provider = new SmoothVolumeSampleProvider(source, 1f, rampMilliseconds: 8.0);
        var warmup = new float[1024];
        provider.Read(warmup, 0, warmup.Length);

        provider.BeginFadeOut();
        provider.TargetGain = 0.5f;

        var fadeBuffer = new float[1024];
        provider.Read(fadeBuffer, 0, fadeBuffer.Length);

        Assert.True(provider.IsFadeOutComplete);
        Assert.Equal(0f, fadeBuffer[^1], 5);

        provider.TriggerFadeIn();
        provider.Read(fadeBuffer, 0, fadeBuffer.Length);
        Assert.Equal(0.5f, fadeBuffer[^1], 4);
    }
}
