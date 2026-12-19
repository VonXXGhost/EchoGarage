using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using NAudio.Wave;

namespace EchoGarage.Infrastructure.Audio;

/// <summary>
/// FFmpeg 音频流轻量探测结果（用于 TagLib 未提供位深/时长时的回退探测）。
/// </summary>
internal readonly record struct FfmpegAudioProbe(
    int SampleRate,
    int Channels,
    int BitsPerSample,
    bool IsLossless,
    TimeSpan Duration,
    int? ChannelMask,
    string CodecName);

/// <summary>
/// 基于内置 Audio-Only LGPL FFmpeg（<c>echogarage_ffmpeg.dll</c>）的共享句柄音频解码读取器。
/// <list type="bullet">
/// <item>文件以 <see cref="FileShare.ReadWrite"/> | <see cref="FileShare.Delete"/> 打开，经自定义
/// <c>AVIOContext</c> 回调喂给 FFmpeg，播放期间标签写入器仍可原子替换文件（ADR-020）。</item>
/// <item>保留源文件采样率与原始声道数，由 <c>libswresample</c> 统一转换为交错 32-bit float 输出。</item>
/// <item>支持 FLAC / MP3 / AAC / ALAC / M4A / Opus / Ogg Vorbis / APE / WMA / WAV / AIFF 等格式，
/// 并提供跨格式一致的样本级精确寻址。</item>
/// </list>
/// </summary>
internal sealed unsafe class FfmpegAudioReader : ISampleAudioReader
{
    private const int ErrorBufferSize = 512;

    private readonly object _gate = new();
    private readonly FileStream _stream;
    private GCHandle _streamHandle;
    private IntPtr _nativeHandle;
    private long _currentFrame;
    private long _totalFrames;
    private bool _disposed;

    public FfmpegAudioReader(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        FfmpegNative.EnsureLoaded();

        _stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        try
        {
            _streamHandle = GCHandle.Alloc(_stream, GCHandleType.Normal);

            // 仅把文件名（含扩展名）传给 FFmpeg 作格式探测提示；AVFMT_FLAG_CUSTOM_IO 不会从磁盘打开它。
            var hint = Path.GetFileName(path);
            var hintBytes = Encoding.UTF8.GetBytes((string.IsNullOrEmpty(hint) ? "audio" : hint) + "\0");
            var errBuf = stackalloc byte[ErrorBufferSize];
            FfmpegNative.EgAudioInfo info = default;
            IntPtr handle = IntPtr.Zero;

            int ret;
            fixed (byte* hintPtr = hintBytes)
            {
                ret = FfmpegNative.eg_decoder_open(
                    &OnAvioRead,
                    &OnAvioSeek,
                    GCHandle.ToIntPtr(_streamHandle),
                    hintPtr,
                    &info,
                    &handle,
                    errBuf,
                    ErrorBufferSize);
            }

            if (ret < 0 || handle == IntPtr.Zero)
            {
                var detail = FfmpegNative.ReadUtf8Z(errBuf, ErrorBufferSize);
                throw new InvalidDataException(
                    string.IsNullOrWhiteSpace(detail)
                        ? $"FFmpeg 无法解码音频文件（错误码 {ret}）：{Path.GetFileName(path)}"
                        : $"FFmpeg 无法解码音频文件“{Path.GetFileName(path)}”：{detail}");
            }

            _nativeHandle = handle;
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(info.SampleRate, info.Channels);
            SourceBitsPerSample = info.BitsPerSample;
            IsLossless = info.IsLossless != 0;
            ContainerChannelMask = info.ChannelMask is > 0 and <= int.MaxValue ? (int)info.ChannelMask : null;
            _totalFrames = info.TotalFrames;
            _initialDuration = info.DurationUs > 0
                ? TimeSpan.FromMicroseconds(info.DurationUs)
                : TimeSpan.Zero;
            CodecName = info.GetCodecName();
            CodecLongName = info.GetCodecLongName();
            DecoderName = FormatDecoderName(CodecName);
        }
        catch
        {
            CleanupNative(disposeManagedStream: true);
            GC.SuppressFinalize(this);
            throw;
        }
    }

    ~FfmpegAudioReader()
    {
        CleanupNative(disposeManagedStream: false);
    }

    private readonly TimeSpan _initialDuration;

    public string DecoderName { get; }

    public string CodecName { get; }

    public string CodecLongName { get; }

    public int SourceBitsPerSample { get; }

    public bool IsLossless { get; }

    public int? ContainerChannelMask { get; }

    public long TotalFrames => Volatile.Read(ref _totalFrames);

    public WaveFormat WaveFormat { get; }

    public TimeSpan TotalTime
    {
        get
        {
            var frames = Volatile.Read(ref _totalFrames);
            if (frames > 0 && WaveFormat.SampleRate > 0)
            {
                var fromFrames = TimeSpan.FromSeconds((double)frames / WaveFormat.SampleRate);
                return fromFrames > _initialDuration ? fromFrames : _initialDuration;
            }

            return _initialDuration;
        }
    }

    public TimeSpan CurrentTime
    {
        get
        {
            var frame = Volatile.Read(ref _currentFrame);
            return WaveFormat.SampleRate > 0
                ? TimeSpan.FromSeconds((double)frame / WaveFormat.SampleRate)
                : TimeSpan.Zero;
        }
        set
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                var clamped = value < TimeSpan.Zero ? TimeSpan.Zero : value;
                if (IsLossless && TotalTime > TimeSpan.Zero && clamped > TotalTime)
                {
                    clamped = TotalTime;
                }

                var targetFrame = (long)Math.Round(
                    clamped.TotalSeconds * WaveFormat.SampleRate,
                    MidpointRounding.AwayFromZero);
                var knownTotalFrames = Volatile.Read(ref _totalFrames);
                if (IsLossless && knownTotalFrames > 0 && targetFrame > knownTotalFrames)
                {
                    targetFrame = knownTotalFrames;
                }

                var errBuf = stackalloc byte[ErrorBufferSize];
                var ret = FfmpegNative.eg_decoder_seek_frame(_nativeHandle, targetFrame, errBuf, ErrorBufferSize);
                if (ret < 0)
                {
                    var detail = FfmpegNative.ReadUtf8Z(errBuf, ErrorBufferSize);
                    throw new IOException(
                        string.IsNullOrWhiteSpace(detail)
                            ? $"FFmpeg 寻址失败（错误码 {ret}）。"
                            : $"FFmpeg 寻址失败：{detail}");
                }

                var current = FfmpegNative.eg_decoder_tell_frame(_nativeHandle);
                Volatile.Write(ref _currentFrame, current);
                if (current > Volatile.Read(ref _totalFrames))
                {
                    Volatile.Write(ref _totalFrames, current);
                }
            }
        }
    }

    public int Read(float[] buffer, int offset, int count)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        if (offset < 0 || count < 0 || offset + count > buffer.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(count));
        }

        if (count == 0)
        {
            return 0;
        }

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var errBuf = stackalloc byte[ErrorBufferSize];
            int read;
            fixed (float* ptr = buffer)
            {
                read = FfmpegNative.eg_decoder_read_float(
                    _nativeHandle,
                    ptr + offset,
                    count,
                    errBuf,
                    ErrorBufferSize);
            }

            if (read < 0)
            {
                var detail = FfmpegNative.ReadUtf8Z(errBuf, ErrorBufferSize);
                throw new IOException(
                    string.IsNullOrWhiteSpace(detail)
                        ? $"FFmpeg 解码失败（错误码 {read}）。"
                        : $"FFmpeg 解码失败：{detail}");
            }

            var current = FfmpegNative.eg_decoder_tell_frame(_nativeHandle);
            Volatile.Write(ref _currentFrame, current);
            if (current > Volatile.Read(ref _totalFrames))
            {
                Volatile.Write(ref _totalFrames, current);
            }

            return read;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            CleanupNative(disposeManagedStream: true);
        }

        GC.SuppressFinalize(this);
    }

    /// <summary>快速探测音频流的格式与时长信息；失败时返回 false。</summary>
    public static bool TryProbe(string path, out FfmpegAudioProbe probe)
    {
        probe = default;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return false;
        }

        try
        {
            using var reader = new FfmpegAudioReader(path);
            probe = new FfmpegAudioProbe(
                reader.WaveFormat.SampleRate,
                reader.WaveFormat.Channels,
                reader.SourceBitsPerSample,
                reader.IsLossless,
                reader.TotalTime,
                reader.ContainerChannelMask,
                reader.CodecName);
            return reader.WaveFormat.SampleRate > 0 && reader.WaveFormat.Channels > 0;
        }
        catch
        {
            return false;
        }
    }

    private void CleanupNative(bool disposeManagedStream)
    {
        var handle = Interlocked.Exchange(ref _nativeHandle, IntPtr.Zero);
        if (handle != IntPtr.Zero)
        {
            try
            {
                FfmpegNative.eg_decoder_close(handle);
            }
            catch
            {
                // Ignore native close failures during teardown.
            }
        }

        if (_streamHandle.IsAllocated)
        {
            _streamHandle.Free();
        }

        if (disposeManagedStream)
        {
            try
            {
                _stream.Dispose();
            }
            catch
            {
                // Ignore managed stream dispose failures.
            }
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int OnAvioRead(IntPtr opaque, byte* buf, int bufSize)
    {
        if (opaque == IntPtr.Zero || buf is null || bufSize <= 0)
        {
            return -1;
        }

        try
        {
            var handle = GCHandle.FromIntPtr(opaque);
            if (handle.Target is not Stream stream)
            {
                return -1;
            }

            return stream.Read(new Span<byte>(buf, bufSize));
        }
        catch
        {
            return -1;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static long OnAvioSeek(IntPtr opaque, long offset, int whence)
    {
        if (opaque == IntPtr.Zero)
        {
            return -1;
        }

        try
        {
            var handle = GCHandle.FromIntPtr(opaque);
            if (handle.Target is not Stream stream || !stream.CanSeek)
            {
                return -1;
            }

            if (whence == FfmpegNative.SeekSize)
            {
                return stream.Length;
            }

            var origin = whence switch
            {
                FfmpegNative.SeekSet => SeekOrigin.Begin,
                FfmpegNative.SeekCur => SeekOrigin.Current,
                FfmpegNative.SeekEnd => SeekOrigin.End,
                _ => (SeekOrigin)(-1)
            };

            if (origin == (SeekOrigin)(-1))
            {
                return -1;
            }

            return stream.Seek(offset, origin);
        }
        catch
        {
            return -1;
        }
    }

    internal static string FormatDecoderName(string codecName) =>
        (codecName ?? string.Empty).ToLowerInvariant() switch
        {
            "flac" => "FFmpeg 解码器（FLAC）",
            "alac" => "FFmpeg 解码器（ALAC）",
            "mp3" or "mp3float" or "mp3adu" or "mp3adufloat" => "FFmpeg 解码器（MP3）",
            "aac" or "aac_fixed" or "aac_latm" => "FFmpeg 解码器（AAC）",
            "opus" => "FFmpeg 解码器（Opus）",
            "vorbis" => "FFmpeg 解码器（Ogg Vorbis）",
            "ape" => "FFmpeg 解码器（APE）",
            "wmav1" or "wmav2" or "wmapro" or "wmalossless" or "wmavoice" => "FFmpeg 解码器（WMA）",
            "wavpack" => "FFmpeg 解码器（WavPack）",
            var pcm when pcm.StartsWith("pcm_", StringComparison.Ordinal) => "FFmpeg 解码器（PCM）",
            var other when other.Length > 0 => $"FFmpeg 解码器（{other.ToUpperInvariant()}）",
            _ => "FFmpeg 解码器"
        };
}
