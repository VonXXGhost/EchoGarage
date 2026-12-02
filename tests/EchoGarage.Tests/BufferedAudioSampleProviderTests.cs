using EchoGarage.Core.Abstractions;
using EchoGarage.Infrastructure.Audio;
using NAudio.Wave;

namespace EchoGarage.Tests;

public sealed class BufferedAudioSampleProviderTests
{
    private sealed class FrameIndexedSource : ISampleProvider
    {
        private readonly long _totalFrames;
        private readonly int _channels;
        private readonly Func<long, int, bool>? _onBeforeRead;
        private long _frameCursor;

        public FrameIndexedSource(
            int sampleRate,
            int channels,
            long totalFrames,
            long initialFrame = 0,
            Func<long, int, bool>? onBeforeRead = null)
        {
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, channels);
            _channels = channels;
            _totalFrames = totalFrames;
            _frameCursor = initialFrame;
            _onBeforeRead = onBeforeRead;
        }

        public WaveFormat WaveFormat { get; }

        public long FrameCursor
        {
            get => Volatile.Read(ref _frameCursor);
            set => Volatile.Write(ref _frameCursor, value);
        }

        public int Read(float[] buffer, int offset, int count)
        {
            var framesRequested = count / _channels;
            if (framesRequested <= 0)
            {
                return 0;
            }

            if (_onBeforeRead is not null && !_onBeforeRead(Volatile.Read(ref _frameCursor), framesRequested))
            {
                return 0;
            }

            var startFrame = Volatile.Read(ref _frameCursor);
            var available = Math.Max(0, _totalFrames - startFrame);
            var framesToRead = (int)Math.Min(framesRequested, available);
            for (var f = 0; f < framesToRead; f++)
            {
                // Keep exact integer precision within IEEE-754 float (<= 2^24) while never emitting 0.
                var value = (startFrame + f + 1);
                for (var c = 0; c < _channels; c++)
                {
                    buffer[offset + f * _channels + c] = value;
                }
            }

            Volatile.Write(ref _frameCursor, startFrame + framesToRead);
            return framesToRead * _channels;
        }
    }

    private sealed class RecordingSampleSink : IAudioSampleSink
    {
        private int _writeCount;
        private long _samplesWritten;
        private int _resetCount;

        public int WriteCount => Volatile.Read(ref _writeCount);
        public long SamplesWritten => Volatile.Read(ref _samplesWritten);
        public int ResetCount => Volatile.Read(ref _resetCount);

        public void Configure(int sampleRate, int channels) { }

        public void Write(float[] samples, int offset, int count)
        {
            Interlocked.Increment(ref _writeCount);
            Interlocked.Add(ref _samplesWritten, count);
        }

        public void Reset() => Interlocked.Increment(ref _resetCount);
    }

    [Fact]
    public void Read_PreservesSamplesTracksPositionAndReturnsZeroAtEof()
    {
        const int sampleRate = 10000;
        const int channels = 2;
        const long totalFrames = 4000; // 400 ms
        var duration = TimeSpan.FromSeconds((double)totalFrames / sampleRate);
        var source = new FrameIndexedSource(sampleRate, channels, totalFrames);
        var sink = new RecordingSampleSink();

        using var buffered = new BufferedAudioSampleProvider(
            sourceFactory: () => source,
            seekSource: pos => source.FrameCursor = (long)Math.Round(pos.TotalSeconds * sampleRate),
            waveFormat: source.WaveFormat,
            initialPosition: TimeSpan.Zero,
            totalDuration: duration,
            sampleSink: sink,
            bufferMilliseconds: 200,
            prebufferMilliseconds: 40);

        Assert.True(buffered.WaitForInitialPrebuffer(2000));

        var readBuffer = new float[256 * channels];
        long expectedFrame = 0;
        var eofSeen = false;
        for (var iter = 0; iter < 100; iter++)
        {
            var read = buffered.Read(readBuffer, 0, readBuffer.Length);
            if (read == 0)
            {
                eofSeen = true;
                break;
            }

            Assert.Equal(0, read % channels);
            var frames = read / channels;
            for (var f = 0; f < frames; f++)
            {
                var expectedValue = (float)(expectedFrame + 1);
                Assert.Equal(expectedValue, readBuffer[f * channels]);
                Assert.Equal(expectedValue, readBuffer[f * channels + 1]);
                expectedFrame++;
            }
        }

        Assert.True(eofSeen);
        Assert.Equal(totalFrames, expectedFrame);
        Assert.Equal(duration, buffered.CurrentPosition);
        Assert.Equal(totalFrames * channels, sink.SamplesWritten);
        Assert.Equal(0, buffered.Read(readBuffer, 0, readBuffer.Length));
    }

    [Fact]
    public void SetPaused_OutputsSilenceWithoutAdvancingPositionOrSinkAndResumesExactly()
    {
        const int sampleRate = 10000;
        const int channels = 2;
        const long totalFrames = 20000;
        var source = new FrameIndexedSource(sampleRate, channels, totalFrames);
        var sink = new RecordingSampleSink();

        using var buffered = new BufferedAudioSampleProvider(
            sourceFactory: () => source,
            seekSource: pos => source.FrameCursor = (long)Math.Round(pos.TotalSeconds * sampleRate),
            waveFormat: source.WaveFormat,
            initialPosition: TimeSpan.Zero,
            totalDuration: TimeSpan.FromSeconds(2),
            sampleSink: sink,
            bufferMilliseconds: 200,
            prebufferMilliseconds: 40);

        Assert.True(buffered.WaitForInitialPrebuffer(2000));

        var buf = new float[256 * channels];
        Assert.Equal(buf.Length, buffered.Read(buf, 0, buf.Length));
        Assert.Equal(256f, buf[(256 - 1) * channels]);
        var posBeforePause = buffered.CurrentPosition;
        var writesBeforePause = sink.WriteCount;

        buffered.SetPaused(true);
        for (var i = 0; i < 4; i++)
        {
            Array.Fill(buf, 99f);
            var read = buffered.Read(buf, 0, buf.Length);
            Assert.Equal(buf.Length, read);
            Assert.All(buf, s => Assert.Equal(0f, s));
        }

        Assert.Equal(posBeforePause, buffered.CurrentPosition);
        Assert.Equal(writesBeforePause, sink.WriteCount);

        buffered.SetPaused(false);
        Assert.Equal(buf.Length, buffered.Read(buf, 0, buf.Length));
        // Resumes cleanly at frame index 256 (sample value 257)
        Assert.Equal(257f, buf[0]);
        Assert.Equal(writesBeforePause + 1, sink.WriteCount);
    }

    [Fact]
    public void RequestSeek_WhilePlaying_OutputsSilenceDuringSeekInvokesResumeCallbackAndPlaysTarget()
    {
        const int sampleRate = 10000;
        const int channels = 2;
        const long totalFrames = 50000;
        var sink = new RecordingSampleSink();
        var seekEntered = new ManualResetEventSlim(false);
        var allowSeekFinish = new ManualResetEventSlim(false);
        var resumeCallbackCount = 0;
        var source = new FrameIndexedSource(sampleRate, channels, totalFrames);

        using var buffered = new BufferedAudioSampleProvider(
            sourceFactory: () => source,
            seekSource: pos =>
            {
                seekEntered.Set();
                allowSeekFinish.Wait(5000);
                source.FrameCursor = (long)Math.Round(pos.TotalSeconds * sampleRate);
            },
            waveFormat: source.WaveFormat,
            initialPosition: TimeSpan.Zero,
            totalDuration: TimeSpan.FromSeconds(5),
            sampleSink: sink,
            onBeforeResumeFromSeek: () => Interlocked.Increment(ref resumeCallbackCount),
            bufferMilliseconds: 200,
            prebufferMilliseconds: 40);

        Assert.True(buffered.WaitForInitialPrebuffer(2000));

        var buf = new float[200 * channels];
        Assert.Equal(buf.Length, buffered.Read(buf, 0, buf.Length));
        var writesBeforeSeek = sink.WriteCount;

        // Trigger backward/forward seek to 2.0s (frame 20000 -> sample value 20001)
        buffered.RequestSeek(TimeSpan.FromSeconds(2), resumeAfterSeek: true);
        Assert.True(seekEntered.Wait(2000));

        // While decode thread is seeking, render thread gets continuous silence and callback has not fired yet
        Array.Fill(buf, 42f);
        Assert.Equal(buf.Length, buffered.Read(buf, 0, buf.Length));
        Assert.All(buf, s => Assert.Equal(0f, s));
        Assert.Equal(0, Volatile.Read(ref resumeCallbackCount));
        Assert.Equal(writesBeforeSeek, sink.WriteCount);

        allowSeekFinish.Set();

        float firstNonZero = 0;
        for (var attempt = 0; attempt < 200; attempt++)
        {
            Assert.Equal(buf.Length, buffered.Read(buf, 0, buf.Length));
            if (buf[0] > 0f)
            {
                firstNonZero = buf[0];
                break;
            }

            Thread.Sleep(5);
        }

        Assert.Equal(1, Volatile.Read(ref resumeCallbackCount));
        Assert.Equal(20001f, firstNonZero);
        Assert.True(buffered.CurrentPosition >= TimeSpan.FromSeconds(2));
    }

    [Fact]
    public void RequestSeek_WhilePaused_PrefillsTargetAndRemainsSilentUntilResumed()
    {
        const int sampleRate = 10000;
        const int channels = 2;
        const long totalFrames = 50000;
        var source = new FrameIndexedSource(sampleRate, channels, totalFrames);
        var seekDone = new ManualResetEventSlim(false);
        var resumeCallbackCount = 0;

        using var buffered = new BufferedAudioSampleProvider(
            sourceFactory: () => source,
            seekSource: pos =>
            {
                source.FrameCursor = (long)Math.Round(pos.TotalSeconds * sampleRate);
                seekDone.Set();
            },
            waveFormat: source.WaveFormat,
            initialPosition: TimeSpan.Zero,
            totalDuration: TimeSpan.FromSeconds(5),
            onBeforeResumeFromSeek: () => Interlocked.Increment(ref resumeCallbackCount),
            bufferMilliseconds: 200,
            prebufferMilliseconds: 40);

        Assert.True(buffered.WaitForInitialPrebuffer(2000));

        buffered.SetPaused(true);
        buffered.RequestSeek(TimeSpan.FromSeconds(3), resumeAfterSeek: false);
        Assert.True(seekDone.Wait(2000));
        Thread.Sleep(40); // Let decode loop finish committing prebuffer

        var buf = new float[200 * channels];
        for (var i = 0; i < 4; i++)
        {
            Assert.Equal(buf.Length, buffered.Read(buf, 0, buf.Length));
            Assert.All(buf, s => Assert.Equal(0f, s));
        }

        Assert.Equal(0, Volatile.Read(ref resumeCallbackCount));
        Assert.Equal(TimeSpan.FromSeconds(3), buffered.CurrentPosition);

        buffered.SetPaused(false);
        Assert.Equal(buf.Length, buffered.Read(buf, 0, buf.Length));
        Assert.Equal(30001f, buf[0]);
    }

    [Fact]
    public void RequestSeek_RapidSequentialSeeks_CoalesceToLatestTargetWithoutStaleAudio()
    {
        const int sampleRate = 10000;
        const int channels = 2;
        const long totalFrames = 60000;
        var source = new FrameIndexedSource(sampleRate, channels, totalFrames);
        var firstSeekStarted = new ManualResetEventSlim(false);
        var releaseFirstSeek = new ManualResetEventSlim(false);
        var seekCalls = 0;

        using var buffered = new BufferedAudioSampleProvider(
            sourceFactory: () => source,
            seekSource: pos =>
            {
                if (Interlocked.Increment(ref seekCalls) == 1)
                {
                    firstSeekStarted.Set();
                    releaseFirstSeek.Wait(5000);
                }

                source.FrameCursor = (long)Math.Round(pos.TotalSeconds * sampleRate);
            },
            waveFormat: source.WaveFormat,
            initialPosition: TimeSpan.Zero,
            totalDuration: TimeSpan.FromSeconds(6),
            bufferMilliseconds: 200,
            prebufferMilliseconds: 40);

        Assert.True(buffered.WaitForInitialPrebuffer(2000));

        buffered.RequestSeek(TimeSpan.FromSeconds(1), resumeAfterSeek: true);
        Assert.True(firstSeekStarted.Wait(2000));

        // Queue superseded seek #2 and latest seek #3 while #1 is in flight
        buffered.RequestSeek(TimeSpan.FromSeconds(2), resumeAfterSeek: true);
        buffered.RequestSeek(TimeSpan.FromSeconds(4), resumeAfterSeek: true);
        releaseFirstSeek.Set();

        var buf = new float[200 * channels];
        float firstSample = 0;
        for (var attempt = 0; attempt < 200; attempt++)
        {
            Assert.Equal(buf.Length, buffered.Read(buf, 0, buf.Length));
            if (buf[0] > 0f)
            {
                firstSample = buf[0];
                break;
            }

            Thread.Sleep(5);
        }

        // Only audio from target 4.0s (frame 40000 -> sample 40001) should ever be emitted
        Assert.Equal(40001f, firstSample);
    }

    [Fact]
    public void Read_WhenDecodeTemporarilyStalls_OutputsSilenceInsteadOfZero()
    {
        const int sampleRate = 10000;
        const int channels = 2;
        const long totalFrames = 20000;
        var allowMoreDecode = new ManualResetEventSlim(false);
        FrameIndexedSource? source = null;
        source = new FrameIndexedSource(
            sampleRate,
            channels,
            totalFrames,
            onBeforeRead: (cursor, _) =>
            {
                if (cursor >= 800)
                {
                    allowMoreDecode.Wait(5000);
                }

                return true;
            });

        using var buffered = new BufferedAudioSampleProvider(
            sourceFactory: () => source!,
            seekSource: pos => source!.FrameCursor = (long)Math.Round(pos.TotalSeconds * sampleRate),
            waveFormat: source.WaveFormat,
            initialPosition: TimeSpan.Zero,
            totalDuration: TimeSpan.FromSeconds(2),
            bufferMilliseconds: 200,
            prebufferMilliseconds: 40);

        Assert.True(buffered.WaitForInitialPrebuffer(2000));

        // Drain initial decoded frames completely
        var buf = new float[400 * channels];
        var sawSilenceUnderrun = false;
        for (var i = 0; i < 15; i++)
        {
            var read = buffered.Read(buf, 0, buf.Length);
            Assert.Equal(buf.Length, read); // Never returns 0 on transient stall
            if (buf[0] == 0f)
            {
                sawSilenceUnderrun = true;
                break;
            }
        }

        Assert.True(sawSilenceUnderrun);
        Assert.True(buffered.UnderrunCount >= 1);

        // Once decode resumes, audio continues seamlessly
        allowMoreDecode.Set();
        float resumedSample = 0;
        for (var attempt = 0; attempt < 200; attempt++)
        {
            var read = buffered.Read(buf, 0, buf.Length);
            Assert.Equal(buf.Length, read);
            if (buf[0] > 0f)
            {
                resumedSample = buf[0];
                break;
            }

            Thread.Sleep(5);
        }

        Assert.True(resumedSample > 0f);
    }

    [Fact]
    public void Read_ThroughSampleToWaveProvider_DoesNotThrowArrayTypeMismatchAndClearsWhenPaused()
    {
        const int sampleRate = 10000;
        const int channels = 2;
        const long totalFrames = 20000;
        var source = new FrameIndexedSource(sampleRate, channels, totalFrames);

        using var buffered = new BufferedAudioSampleProvider(
            sourceFactory: () => source,
            seekSource: pos => source.FrameCursor = (long)Math.Round(pos.TotalSeconds * sampleRate),
            waveFormat: source.WaveFormat,
            initialPosition: TimeSpan.Zero,
            totalDuration: TimeSpan.FromSeconds(2),
            bufferMilliseconds: 200,
            prebufferMilliseconds: 40);

        Assert.True(buffered.WaitForInitialPrebuffer(2000));

        var smooth = new SmoothVolumeSampleProvider(buffered, 1f);
        var waveProvider = new NAudio.Wave.SampleProviders.SampleToWaveProvider(smooth);
        var bytes = new byte[256 * channels * sizeof(float)];
        Array.Fill(bytes, (byte)0x7F);

        var read = waveProvider.Read(bytes, 0, bytes.Length);
        Assert.Equal(bytes.Length, read);

        // When paused or muted through SampleToWaveProvider (WaveBuffer union byte[]->float[]),
        // every byte in the buffer must be cleared cleanly to zero.
        buffered.SetPaused(true);
        Array.Fill(bytes, (byte)0x7F);
        read = waveProvider.Read(bytes, 0, bytes.Length);
        Assert.Equal(bytes.Length, read);
        Assert.All(bytes, b => Assert.Equal((byte)0, b));

        buffered.SetPaused(false);
        smooth.TargetGain = 0f;
        smooth.Read(new float[512], 0, 512);
        Array.Fill(bytes, (byte)0x7F);
        read = waveProvider.Read(bytes, 0, bytes.Length);
        Assert.Equal(bytes.Length, read);
        Assert.All(bytes, b => Assert.Equal((byte)0, b));
    }
}
