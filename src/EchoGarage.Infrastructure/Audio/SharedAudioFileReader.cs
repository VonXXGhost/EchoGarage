using System.Runtime.ExceptionServices;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace EchoGarage.Infrastructure.Audio;

/// <summary>
/// 以共享方式打开音频文件的采样读取器。与 NAudio <see cref="AudioFileReader"/> 不同，它允许其他进程/代码
/// 同时读取并删除文件（<see cref="FileShare.ReadWrite"/> 与 <see cref="FileShare.Delete"/>），
/// 这样播放期间标签写入器可以把新内容写到临时文件后原子替换原文件，而不必中断播放（ADR-020）。
/// WAV / AIFF 使用 NAudio 原生读取器；其余全部格式（FLAC / MP3 / AAC / ALAC / M4A / Opus /
/// Ogg Vorbis / APE / WMA 等）统一走内置 Audio-Only LGPL FFmpeg 解码器，不再依赖 Windows Media Foundation。
/// </summary>
public sealed class SharedAudioFileReader : ISampleAudioReader
{
    private readonly FileStream? _stream;
    private readonly WaveStream? _waveReader;
    private readonly ISampleProvider _provider;
    private readonly FfmpegAudioReader? _ffmpegReader;
    private bool _disposed;

    public SharedAudioFileReader(string path)
    {
        var extension = Path.GetExtension(path).ToLowerInvariant();
        Exception? nativeFallbackError = null;
        if (extension is ".wav" or ".aiff" or ".aif")
        {
            FileStream? stream = null;
            WaveStream? reader = null;
            try
            {
                stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                reader = extension == ".wav"
                    ? new WaveFileReader(stream)
                    : new AiffFileReader(stream);

                // WAVE_FORMAT_EXTENSIBLE（母带 / DAW 导出的 24-bit WAV 常见）在 NAudio 里是 Extensible 编码，
                // SampleChannel 会以 “Unsupported source encoding” 拒绝；先归一化成标准 PCM / float。
                reader = ExtensibleFormatNormalizer.Normalize(reader);
                _provider = reader.WaveFormat.Channels <= 2
                    ? new SampleChannel(reader, forceStereo: true)
                    : reader.ToSampleProvider();
                _stream = stream;
                _waveReader = reader;
                DecoderName = extension == ".wav"
                    ? "WAV 原生解码（WaveFileReader）"
                    : "AIFF 原生解码（AiffFileReader）";
                return;
            }
            catch (Exception ex) when (
                ex is NotSupportedException or InvalidDataException or FormatException ||
                (reader is not null && ex is ArgumentException or InvalidOperationException))
            {
                // 与 MediaDecoder.OpenCore 对齐：原生读取器不支持的特殊 WAV/AIFF 子格式（如 64-bit float、
                // RF64、AIFF-C、ADPCM/A-Law 等）释放句柄后回退到内置 FFmpeg 解码器。
                DisposeQuietly(reader);
                DisposeQuietly(stream);
                nativeFallbackError = ex;
            }
            catch
            {
                DisposeQuietly(reader);
                DisposeQuietly(stream);
                throw;
            }
        }

        try
        {
            _ffmpegReader = new FfmpegAudioReader(path);
        }
        catch when (nativeFallbackError is NotSupportedException)
        {
            ExceptionDispatchInfo.Capture(nativeFallbackError).Throw();
        }

        _provider = _ffmpegReader;
        DecoderName = _ffmpegReader.DecoderName;
    }

    /// <summary>解码器名字（用于「音频信息」窗口展示）。</summary>
    public string DecoderName { get; }

    public WaveFormat WaveFormat => _provider.WaveFormat;

    public TimeSpan TotalTime => _ffmpegReader?.TotalTime ?? _waveReader!.TotalTime;

    public TimeSpan CurrentTime
    {
        get => _ffmpegReader?.CurrentTime ?? _waveReader!.CurrentTime;
        set
        {
            if (_ffmpegReader is not null)
            {
                _ffmpegReader.CurrentTime = value;
            }
            else
            {
                _waveReader!.CurrentTime = value;
            }
        }
    }

    public int Read(float[] buffer, int offset, int count)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _provider.Read(buffer, offset, count);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_ffmpegReader is not null)
        {
            try
            {
                _ffmpegReader.Dispose();
            }
            catch
            {
                // Ignore dispose errors.
            }

            return;
        }

        DisposeQuietly(_waveReader);
        DisposeQuietly(_stream);
    }

    private static void DisposeQuietly(IDisposable? disposable)
    {
        if (disposable is null)
        {
            return;
        }

        try
        {
            disposable.Dispose();
        }
        catch
        {
            // Ignore dispose errors.
        }
    }
}
