using System.Text;

namespace EchoGarage.Tests;

/// <summary>
/// 生成 WAVE_FORMAT_EXTENSIBLE 测试文件（母带 / DAW 导出的 24-bit WAV 常用格式）。
/// 采样值为确定的整数斜坡，便于断言解码结果；可附加 data 之后的 id3 / LIST 块模拟真实文件的标签结构。
/// </summary>
internal static class ExtensibleWaveFile
{
    public static readonly Guid SubFormatPcm = new("00000001-0000-0010-8000-00aa00389b71");

    public static readonly Guid SubFormatIeeeFloat = new("00000003-0000-0010-8000-00aa00389b71");

    /// <summary>第 <paramref name="sampleIndex"/> 个采样（按声道交错计数）的合法整数值。</summary>
    public static int IntegerSample(int sampleIndex) => ((sampleIndex * 37) % 4001) - 2000;

    /// <summary>解码后应得到的 float 采样值。</summary>
    public static float SampleValue(int sampleIndex, int bitsPerSample) => bitsPerSample switch
    {
        16 => IntegerSample(sampleIndex) / 32768f,
        24 => IntegerSample(sampleIndex) / 8388608f,
        32 => IntegerSample(sampleIndex) / 2000f,
        _ => throw new ArgumentOutOfRangeException(nameof(bitsPerSample)),
    };

    public static string Create(
        string path,
        int channels = 2,
        int sampleRate = 48000,
        int frames = 2400,
        int bitsPerSample = 24,
        bool extensible = true,
        Guid? subFormat = null,
        bool trailingChunks = false)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(frames, 1);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var bytesPerSample = bitsPerSample / 8;
        var blockAlign = channels * bytesPerSample;
        var dataSize = blockAlign * frames;
        var fmtSize = extensible ? 40 : 16;
        var subFormatBytes = (subFormat ?? (bitsPerSample == 32 ? SubFormatIeeeFloat : SubFormatPcm)).ToByteArray();

        using var stream = File.Create(path);
        using var writer = new BinaryWriter(stream, Encoding.ASCII, leaveOpen: true);

        writer.Write("RIFF"u8);
        writer.Write(0); // 稍后回填 RIFF 大小
        writer.Write("WAVE"u8);
        writer.Write("fmt "u8);
        writer.Write(fmtSize);
        writer.Write((ushort)(extensible ? 0xFFFE : 1));
        writer.Write((ushort)channels);
        writer.Write(sampleRate);
        writer.Write(sampleRate * blockAlign);
        writer.Write((ushort)blockAlign);
        writer.Write((ushort)bitsPerSample);
        if (extensible)
        {
            writer.Write((ushort)22); // cbSize
            writer.Write((ushort)bitsPerSample); // wValidBitsPerSample
            writer.Write(channels switch { 1 => 4, 2 => 3, _ => 0x3F }); // dwChannelMask
            writer.Write(subFormatBytes);

            writer.Write("fact"u8);
            writer.Write(4);
            writer.Write(frames);
        }

        writer.Write("data"u8);
        writer.Write(dataSize);
        for (var i = 0; i < frames * channels; i++)
        {
            WriteSample(writer, i, bitsPerSample);
        }

        if (trailingChunks)
        {
            WriteChunk(writer, "id3 "u8, 30000);
            WriteChunk(writer, "LIST"u8, 1024);
            writer.Write("TAG"u8);
            writer.Write(new byte[125]);
        }

        writer.Flush();
        writer.Seek(4, SeekOrigin.Begin);
        writer.Write((int)(stream.Length - 8));
        writer.Flush();
        return path;
    }

    private static void WriteChunk(BinaryWriter writer, ReadOnlySpan<byte> id, int payloadSize)
    {
        writer.Write(id);
        writer.Write(payloadSize);
        writer.Write(new byte[payloadSize]);
        if (payloadSize % 2 != 0)
        {
            writer.Write((byte)0);
        }
    }

    private static void WriteSample(BinaryWriter writer, int sampleIndex, int bitsPerSample)
    {
        switch (bitsPerSample)
        {
            case 16:
                writer.Write((short)IntegerSample(sampleIndex));
                break;
            case 24:
                var value = IntegerSample(sampleIndex);
                writer.Write((byte)value);
                writer.Write((byte)(value >> 8));
                writer.Write((byte)(value >> 16));
                break;
            case 32:
                writer.Write(IntegerSample(sampleIndex) / 2000f);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(bitsPerSample));
        }
    }
}
