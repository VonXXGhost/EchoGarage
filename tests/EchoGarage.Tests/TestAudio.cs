using System.Text;

namespace EchoGarage.Tests;

internal static class TestAudio
{
    // 1x1 transparent PNG.
    private static readonly byte[] PngBytes = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==");

    public static string CreateWav(string path, int seconds = 2, int sampleRate = 44100, short frequency = 440)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var stream = File.Create(path);
        using var writer = new BinaryWriter(stream, Encoding.ASCII, leaveOpen: false);

        var sampleCount = sampleRate * seconds;
        var dataSize = sampleCount * 2;
        writer.Write("RIFF"u8);
        writer.Write(36 + dataSize);
        writer.Write("WAVE"u8);
        writer.Write("fmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)1);
        writer.Write(sampleRate);
        writer.Write(sampleRate * 2);
        writer.Write((short)2);
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(dataSize);

        for (var i = 0; i < sampleCount; i++)
        {
            var sample = (short)(Math.Sin(2 * Math.PI * frequency * i / sampleRate) * 8000);
            writer.Write(sample);
        }

        writer.Flush();
        return path;
    }

    /// <summary>
    /// 生成合法的纯合成 Monkey's Audio v3.99 (.ape) 音频文件（无需外部编码器）。
    /// 使用 APE 规范的静音帧编码，可同时被 FFmpeg ape 解码器与 TagLib# APEv2 标签读写完整解析。
    /// </summary>
    public static string CreateApe(
        string path,
        uint totalFrames = 3,
        uint blocksPerFrame = 73728,
        uint sampleRate = 44100,
        ushort channels = 2,
        ushort bitsPerSample = 16)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var stream = File.Create(path);
        using var writer = new BinaryWriter(stream, Encoding.ASCII, leaveOpen: false);

        const uint descriptorBytes = 52;
        const uint headerBytes = 24;
        const uint wavHeaderBytes = 44;
        const uint frameBytes = 12;
        var seekTableBytes = totalFrames * 4;
        var audioDataBytes = totalFrames * frameBytes;
        var finalFrameBlocks = blocksPerFrame;

        // APE_DESCRIPTOR (52 bytes)
        writer.Write("MAC "u8);
        writer.Write((ushort)3990);
        writer.Write((ushort)0);
        writer.Write(descriptorBytes);
        writer.Write(headerBytes);
        writer.Write(seekTableBytes);
        writer.Write(wavHeaderBytes);
        writer.Write(audioDataBytes);
        writer.Write(0u);
        writer.Write(0u);
        writer.Write(new byte[16]);

        // APE_HEADER (24 bytes)
        writer.Write((ushort)2000); // Normal compression
        writer.Write((ushort)0);
        writer.Write(blocksPerFrame);
        writer.Write(finalFrameBlocks);
        writer.Write(totalFrames);
        writer.Write(bitsPerSample);
        writer.Write(channels);
        writer.Write(sampleRate);

        // Seek table: byte offsets of each frame from start of file
        var firstFrameOffset = descriptorBytes + headerBytes + seekTableBytes + wavHeaderBytes;
        for (uint i = 0; i < totalFrames; i++)
        {
            writer.Write(firstFrameOffset + i * frameBytes);
        }

        // Embedded WAV header (44 bytes)
        var totalSamples = (totalFrames - 1) * blocksPerFrame + finalFrameBlocks;
        var blockAlign = (ushort)(channels * (bitsPerSample / 8));
        var pcmDataBytes = totalSamples * blockAlign;
        writer.Write("RIFF"u8);
        writer.Write(36u + pcmDataBytes);
        writer.Write("WAVEfmt "u8);
        writer.Write(16u);
        writer.Write((ushort)1);
        writer.Write(channels);
        writer.Write(sampleRate);
        writer.Write(sampleRate * blockAlign);
        writer.Write(blockAlign);
        writer.Write(bitsPerSample);
        writer.Write("data"u8);
        writer.Write(pcmDataBytes);

        // Valid silent APE frames (bit31 = flags present; 0x03 = stereo silence; mono = 0x01)
        var silenceFlags = channels == 1 ? 0x00000001u : 0x00000003u;
        for (uint i = 0; i < totalFrames; i++)
        {
            writer.Write(0x80000000u);
            writer.Write(silenceFlags);
            writer.Write(0u);
        }

        writer.Flush();
        return path;
    }

    public static byte[] CoverBytes() => PngBytes;

    public static void Touch(string path)
    {
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(2));
    }
}

internal sealed class TempWorkspace : IDisposable
{
    public TempWorkspace()
    {
        Root = Path.Combine(AppContext.BaseDirectory, "testwork", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Root);
    }

    public string Root { get; }

    public string Combine(params string[] parts) => System.IO.Path.Combine([Root, .. parts]);

    public string CreateFolder(string name)
    {
        var path = Combine(name);
        Directory.CreateDirectory(path);
        return path;
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(Root, recursive: true);
        }
        catch
        {
            // Best effort cleanup.
        }
    }
}
