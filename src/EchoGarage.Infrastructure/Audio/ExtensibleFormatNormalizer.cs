using NAudio.Wave;

namespace EchoGarage.Infrastructure.Audio;

/// <summary>
/// WAVE_FORMAT_EXTENSIBLE 归一化：NAudio 2.2.1 把 extensible 的 WAV / AIFF 读成
/// <see cref="WaveFormatExtraData"/>（编码为 <see cref="WaveFormatEncoding.Extensible"/>），而
/// <c>SampleChannel</c> / <c>ToSampleProvider()</c> 只接受标准编码，遇到它直接抛
/// “Unsupported source encoding”。播放、波形分析与 BPM 分析都经由 <see cref="SharedAudioFileReader"/>，
/// 所以必须先把容器格式还原成标准 PCM / float 才能取采样（这正是母带 / DAW 导出的 24-bit WAV 常见格式）。
/// </summary>
internal static class ExtensibleFormatNormalizer
{
    /// <summary>KSDATAFORMAT_SUBTYPE_PCM（WAVE_FORMAT_EXTENSIBLE 的整数 PCM 子格式）。</summary>
    private static readonly Guid SubFormatPcm = new("00000001-0000-0010-8000-00aa00389b71");

    /// <summary>KSDATAFORMAT_SUBTYPE_IEEE_FLOAT（WAVE_FORMAT_EXTENSIBLE 的 float32 子格式）。</summary>
    private static readonly Guid SubFormatIeeeFloat = new("00000003-0000-0010-8000-00aa00389b71");

    /// <summary>
    /// 返回可以交给 NAudio 采样转换器的流：标准编码原样返回；WAVE_FORMAT_EXTENSIBLE 用
    /// <see cref="NormalizedWaveStream"/> 包装成标准格式；子格式不支持时抛 <see cref="NotSupportedException"/>。
    /// 采样数据布局不变，只改格式声明，因此原流的 Position / Length 语义保持一一对应。
    /// </summary>
    public static WaveStream Normalize(WaveStream reader)
    {
        ArgumentNullException.ThrowIfNull(reader);
        var format = reader.WaveFormat;
        if (format.Encoding != WaveFormatEncoding.Extensible)
        {
            return reader;
        }

        var standard = TryCreateStandardWaveFormat(format);
        if (standard is null)
        {
            var subFormat = TryGetSubFormat(format);
            throw new NotSupportedException(
                $"不支持该音频文件的 WAVE_FORMAT_EXTENSIBLE 子格式：{(subFormat is null ? "(缺失)" : subFormat.ToString())}" +
                $"（{format.BitsPerSample}-bit / {format.Channels} 声道 / {format.SampleRate} Hz）");
        }

        return new NormalizedWaveStream(reader, standard);
    }

    /// <summary>
    /// 按子格式把 WAVE_FORMAT_EXTENSIBLE 还原成标准 PCM / float 格式；不支持时返回 null。
    /// 只接受块对齐与容器一致的组合——归一化不改采样数据布局，块对齐不同说明容器与子格式不自洽。
    /// </summary>
    private static WaveFormat? TryCreateStandardWaveFormat(WaveFormat waveFormat)
    {
        var subFormat = TryGetSubFormat(waveFormat);
        var bits = waveFormat.BitsPerSample;
        WaveFormat? standard = null;
        if (subFormat == SubFormatIeeeFloat && bits == 32)
        {
            standard = WaveFormat.CreateIeeeFloatWaveFormat(waveFormat.SampleRate, waveFormat.Channels);
        }
        else if (subFormat == SubFormatPcm && bits is 8 or 16 or 24 or 32)
        {
            standard = new WaveFormat(waveFormat.SampleRate, bits, waveFormat.Channels);
        }

        return standard is not null && standard.BlockAlign == waveFormat.BlockAlign ? standard : null;
    }

    /// <summary>
    /// 取 WAVE_FORMAT_EXTENSIBLE 的子格式 GUID。NAudio 的 WaveFileReader 给出的是
    /// <see cref="WaveFormatExtraData"/>（ExtraData = cbSize 之后的 22 字节），手工构造的格式则是
    /// <see cref="WaveFormatExtensible"/>。
    /// </summary>
    private static Guid? TryGetSubFormat(WaveFormat waveFormat)
    {
        if (waveFormat is WaveFormatExtensible extensible)
        {
            return extensible.SubFormat;
        }

        if (waveFormat is WaveFormatExtraData extras && extras.ExtraData is { Length: >= 22 } data)
        {
            return new Guid(data.AsSpan(6, 16));
        }

        return null;
    }
}
