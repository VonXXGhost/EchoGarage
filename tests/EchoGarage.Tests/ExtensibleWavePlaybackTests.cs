using EchoGarage.Infrastructure.Audio;
using NAudio.Wave;

namespace EchoGarage.Tests;

/// <summary>
/// WAVE_FORMAT_EXTENSIBLE 的播放回归测试：这类文件在 NAudio 2.2.1 里读成 Extensible 编码，
/// 曾经直接交给 <c>SampleChannel</c> 导致 “Unsupported source encoding”（播放、波形、BPM 全挂）。
/// </summary>
public sealed class ExtensibleWavePlaybackTests
{
    [Fact]
    public void ExtensiblePcm24Stereo_DecodesToExpectedSamples()
    {
        using var workspace = new TempWorkspace();
        var path = workspace.Combine("pcm24-stereo.wav");
        ExtensibleWaveFile.Create(path, channels: 2, sampleRate: 48000, frames: 2400, bitsPerSample: 24);

        using var reader = new SharedAudioFileReader(path);

        // SampleChannel 对外统一暴露 float32 播放格式；解码正确性由下面的采样值断言保证。
        Assert.Equal(48000, reader.WaveFormat.SampleRate);
        Assert.Equal(2, reader.WaveFormat.Channels);
        Assert.Equal(32, reader.WaveFormat.BitsPerSample);
        Assert.Equal(WaveFormatEncoding.IeeeFloat, reader.WaveFormat.Encoding);
        Assert.Equal(0.05, reader.TotalTime.TotalSeconds, 4);

        var buffer = new float[24];
        var read = reader.Read(buffer, 0, buffer.Length);
        Assert.Equal(buffer.Length, read);
        for (var i = 0; i < read; i++)
        {
            AssertSample(ExtensibleWaveFile.SampleValue(i, 24), buffer[i], $"sample {i}");
        }
    }

    [Fact]
    public void ExtensiblePcm24Mono_IsPresentedAsStereo()
    {
        using var workspace = new TempWorkspace();
        var path = workspace.Combine("pcm24-mono.wav");
        ExtensibleWaveFile.Create(path, channels: 1, sampleRate: 44100, frames: 2205, bitsPerSample: 24);

        using var reader = new SharedAudioFileReader(path);

        // SharedAudioFileReader 强制 SampleChannel 输出立体声，单声道文件会被复制成左右声道。
        Assert.Equal(2, reader.WaveFormat.Channels);
        Assert.Equal(0.05, reader.TotalTime.TotalSeconds, 4);

        var buffer = new float[8];
        var read = reader.Read(buffer, 0, buffer.Length);
        Assert.Equal(buffer.Length, read);
        for (var frame = 0; frame < read / 2; frame++)
        {
            var expected = ExtensibleWaveFile.SampleValue(frame, 24);
            AssertSample(expected, buffer[frame * 2], $"frame {frame} L");
            AssertSample(expected, buffer[frame * 2 + 1], $"frame {frame} R");
        }
    }

    [Fact]
    public void ExtensibleFloat32Stereo_DecodesToExpectedSamples()
    {
        using var workspace = new TempWorkspace();
        var path = workspace.Combine("float32-stereo.wav");
        ExtensibleWaveFile.Create(path, channels: 2, sampleRate: 96000, frames: 960, bitsPerSample: 32);

        using var reader = new SharedAudioFileReader(path);

        Assert.Equal(96000, reader.WaveFormat.SampleRate);
        Assert.Equal(WaveFormatEncoding.IeeeFloat, reader.WaveFormat.Encoding);
        Assert.Equal(0.01, reader.TotalTime.TotalSeconds, 4);

        var buffer = new float[16];
        var read = reader.Read(buffer, 0, buffer.Length);
        Assert.Equal(buffer.Length, read);
        for (var i = 0; i < read; i++)
        {
            AssertSample(ExtensibleWaveFile.SampleValue(i, 32), buffer[i], $"sample {i}");
        }
    }

    [Fact]
    public void ExtensiblePcm24_WithTrailingId3AndListChunks_DecodesEveryFrame()
    {
        using var workspace = new TempWorkspace();
        var path = workspace.Combine("pcm24-tagged.wav");
        const int frames = 4800;
        ExtensibleWaveFile.Create(
            path, channels: 2, sampleRate: 48000, frames: frames, bitsPerSample: 24, trailingChunks: true);

        using var reader = new SharedAudioFileReader(path);

        // data 之后的 id3（内嵌封面）/ LIST / ID3v1 块不应计入时长，也不应被当成音频数据。
        Assert.Equal(0.1, reader.TotalTime.TotalSeconds, 4);

        var total = 0;
        var buffer = new float[1024];
        int read;
        while ((read = reader.Read(buffer, 0, buffer.Length)) > 0)
        {
            total += read;
        }

        Assert.Equal(frames * 2, total);
    }

    [Fact]
    public void ExtensiblePcm24_SeekThenRead_ContinuesFromExpectedSample()
    {
        using var workspace = new TempWorkspace();
        var path = workspace.Combine("pcm24-seek.wav");
        ExtensibleWaveFile.Create(path, channels: 2, sampleRate: 48000, frames: 4800, bitsPerSample: 24);

        using var reader = new SharedAudioFileReader(path);
        reader.CurrentTime = TimeSpan.FromSeconds(0.01);
        var startFrame = (int)Math.Round(reader.CurrentTime.TotalSeconds * 48000);

        var buffer = new float[8];
        var read = reader.Read(buffer, 0, buffer.Length);
        Assert.Equal(buffer.Length, read);
        for (var i = 0; i < read; i++)
        {
            AssertSample(ExtensibleWaveFile.SampleValue(startFrame * 2 + i, 24), buffer[i], $"sample {i}");
        }
    }

    [Theory]
    [InlineData(0.01)]
    [InlineData(0.0123456)]
    [InlineData(0.33333)]
    public void ExtensiblePcm24_SeekToUnalignedTime_StaysSampleAccurate(double seconds)
    {
        using var workspace = new TempWorkspace();
        var path = workspace.Combine("pcm24-seek-unaligned.wav");
        ExtensibleWaveFile.Create(path, channels: 2, sampleRate: 48000, frames: 48000, bitsPerSample: 24);

        using var reader = new SharedAudioFileReader(path);
        reader.CurrentTime = TimeSpan.FromSeconds(seconds);

        // 跳转目标按帧对齐（blockAlign = 6），采样不能错位到半个帧。
        var startFrame = (int)Math.Round(reader.CurrentTime.TotalSeconds * 48000);
        var buffer = new float[8];
        var read = reader.Read(buffer, 0, buffer.Length);
        Assert.Equal(buffer.Length, read);
        for (var i = 0; i < read; i++)
        {
            AssertSample(ExtensibleWaveFile.SampleValue(startFrame * 2 + i, 24), buffer[i], $"sample {i}");
        }
    }

    [Fact]
    public void ExtensiblePcm24_PartialFrameRequest_DoesNotThrow()
    {
        using var workspace = new TempWorkspace();
        var path = workspace.Combine("pcm24-odd.wav");
        ExtensibleWaveFile.Create(path, channels: 2, sampleRate: 48000, frames: 2400, bitsPerSample: 24);

        using var reader = new SharedAudioFileReader(path);

        // 3 个采样不是完整的立体声帧（对应 9 字节，blockAlign = 6）：读取必须向下取整而不是抛异常。
        var odd = new float[3];
        var read = reader.Read(odd, 0, odd.Length);
        Assert.InRange(read, 0, 2);

        var rest = new float[8];
        Assert.True(reader.Read(rest, 0, rest.Length) > 0);
    }

    [Fact]
    public void PlainPcm24Stereo_StillDecodesWithoutNormalization()
    {
        using var workspace = new TempWorkspace();
        var path = workspace.Combine("plain-pcm24.wav");
        ExtensibleWaveFile.Create(
            path, channels: 2, sampleRate: 48000, frames: 1200, bitsPerSample: 24, extensible: false);

        using var reader = new SharedAudioFileReader(path);

        Assert.Equal(48000, reader.WaveFormat.SampleRate);
        Assert.Equal(WaveFormatEncoding.IeeeFloat, reader.WaveFormat.Encoding);

        var buffer = new float[8];
        var read = reader.Read(buffer, 0, buffer.Length);
        Assert.Equal(buffer.Length, read);
        for (var i = 0; i < read; i++)
        {
            AssertSample(ExtensibleWaveFile.SampleValue(i, 24), buffer[i], $"sample {i}");
        }
    }

    [Fact]
    public void ExtensibleUnsupportedSubFormat_ThrowsNotSupported()
    {
        using var workspace = new TempWorkspace();
        var path = workspace.Combine("vendor-extensible.wav");
        // 未映射的自定义子格式既不被原生归一化器支持也不被内置 FFmpeg 解码器支持，
        // 必须保留明确的“不支持”错误而不是含混的编码异常。
        ExtensibleWaveFile.Create(
            path, channels: 2, sampleRate: 8000, frames: 100, bitsPerSample: 16,
            subFormat: new Guid("deadbeef-1234-5678-9abc-def012345678"));

        var error = Assert.Throws<NotSupportedException>(() => new SharedAudioFileReader(path));
        Assert.Contains("WAVE_FORMAT_EXTENSIBLE", error.Message);
    }

    private static void AssertSample(float expected, float actual, string because)
    {
        Assert.True(
            Math.Abs(expected - actual) <= 1e-7f,
            $"{because}: expected {expected:R}, actual {actual:R}");
    }
}
