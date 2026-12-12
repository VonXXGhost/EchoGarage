using EchoGarage.Infrastructure.Audio;
using NAudio.Wave;
using System.Buffers.Binary;

namespace EchoGarage.Infrastructure.Conversion;

/// <summary>
/// Opens a source audio file as a float sample stream. WAV files use NAudio's native reader;
/// everything else (AAC/M4A/FLAC/MP3/WMA…) goes through Media Foundation.
/// </summary>
internal static class MediaDecoder
{
    public static DecodedAudio Open(string path) => OpenCore(path, start: null, end: null);

    /// <summary>
    /// Opens a time-bounded segment of an audio file (used for CUE single-file album tracks).
    /// <paramref name="end"/> == null reads until physical EOF. Preserves float32 output and
    /// original container bit depth / channel mask.
    /// </summary>
    public static DecodedAudio OpenSegment(string path, TimeSpan start, TimeSpan? end) =>
        OpenCore(path, start < TimeSpan.Zero ? TimeSpan.Zero : start, end);

    private static DecodedAudio OpenCore(string path, TimeSpan? start, TimeSpan? end)
    {
        var extension = Path.GetExtension(path);
        if (string.Equals(extension, ".wav", StringComparison.OrdinalIgnoreCase))
        {
            var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            WaveFileReader? reader = null;
            try
            {
                reader = new WaveFileReader(stream);
                var waveFormat = reader.WaveFormat;
                var bitsPerSample = waveFormat.BitsPerSample;
                var containerChannelMask = TryGetChannelMask(waveFormat);

                // NAudio 2.2.1 的 WaveFileReader 把 WAVE_FORMAT_EXTENSIBLE 读成 WaveFormatExtraData，
                // 直接 ToSampleProvider() 会抛 "Unsupported source encoding"。这里按子格式还原成标准
                // WaveFormat 再交给 NAudio 的转换器（ADR-028 §3.6.1 要求多声道 WAV 也可分析/转换）。
                var normalized = ExtensibleFormatNormalizer.Normalize(reader);
                return WrapWaveStream(normalized, stream, bitsPerSample, containerChannelMask, start, end);
            }
            catch
            {
                DisposeQuietly(reader);
                DisposeQuietly(stream);
                throw;
            }
        }

        if (string.Equals(extension, ".aiff", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(extension, ".aif", StringComparison.OrdinalIgnoreCase))
        {
            var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            AiffFileReader? reader = null;
            try
            {
                reader = new AiffFileReader(stream);
                var bitsPerSample = reader.WaveFormat.BitsPerSample;
                return WrapWaveStream(reader, stream, bitsPerSample, containerChannelMask: null, start, end);
            }
            catch
            {
                DisposeQuietly(reader);
                DisposeQuietly(stream);
                throw;
            }
        }

        var mfStream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        AccurateMediaFoundationReader? mediaFoundationReader = null;
        try
        {
            mediaFoundationReader = new AccurateMediaFoundationReader(mfStream, requestFloatOutput: true);
            return WrapWaveStream(
                mediaFoundationReader,
                mfStream,
                sourceBitsPerSample: 0,
                TryGetChannelMask(mediaFoundationReader.WaveFormat),
                start,
                end);
        }
        catch
        {
            DisposeQuietly(mediaFoundationReader);
            DisposeQuietly(mfStream);
            throw;
        }
    }

    private static DecodedAudio WrapWaveStream(
        WaveStream waveStream,
        FileStream fileStream,
        int sourceBitsPerSample,
        int? containerChannelMask,
        TimeSpan? start,
        TimeSpan? end)
    {
        var totalTime = waveStream.TotalTime;
        var provider = waveStream.ToSampleProvider();

        if (!start.HasValue && !end.HasValue)
        {
            return new DecodedAudio(
                provider,
                new SharedStreamOwner(waveStream, fileStream),
                sourceBitsPerSample,
                totalTime,
                containerChannelMask);
        }

        var clampedStart = start ?? TimeSpan.Zero;
        if (clampedStart < TimeSpan.Zero)
        {
            clampedStart = TimeSpan.Zero;
        }

        if (totalTime > TimeSpan.Zero && clampedStart > totalTime)
        {
            clampedStart = totalTime;
        }

        if (clampedStart > TimeSpan.Zero)
        {
            waveStream.CurrentTime = clampedStart;
        }

        TimeSpan? segmentDuration;
        if (end is { } requestedEnd)
        {
            var clampedEnd = totalTime > TimeSpan.Zero && requestedEnd > totalTime
                ? totalTime
                : requestedEnd;
            var duration = clampedEnd > clampedStart ? clampedEnd - clampedStart : TimeSpan.Zero;
            segmentDuration = duration;
            var frames = (long)Math.Round(
                duration.TotalSeconds * provider.WaveFormat.SampleRate,
                MidpointRounding.AwayFromZero);
            var maxSamples = Math.Max(0L, frames) * Math.Max(1, provider.WaveFormat.Channels);
            provider = new LimitedSampleProvider(provider, maxSamples);
        }
        else
        {
            segmentDuration = totalTime > clampedStart ? totalTime - clampedStart : TimeSpan.Zero;
        }

        return new DecodedAudio(
            provider,
            new SharedStreamOwner(waveStream, fileStream),
            sourceBitsPerSample,
            segmentDuration,
            containerChannelMask);
    }

    /// <summary>
    /// Reads the <c>dwChannelMask</c> of a WAVE_FORMAT_EXTENSIBLE format; returns null when the
    /// format carries no channel mask (plain PCM/float WAV, Media Foundation output).
    /// NAudio 2.2.1 exposes no public <c>ChannelMask</c> property, so the value is read from the
    /// serialized format header (dwChannelMask sits at byte offset 24 of WAVEFORMATEXTENSIBLE)
    /// or from <see cref="WaveFormatExtraData.ExtraData"/> for reader-produced formats.
    /// </summary>
    public static int? TryGetChannelMask(WaveFormat? waveFormat)
    {
        switch (waveFormat)
        {
            case WaveFormatExtensible extensible:
            {
                using var stream = new MemoryStream();
                using (var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true))
                {
                    extensible.Serialize(writer);
                }

                var bytes = stream.ToArray();
                return bytes.Length >= 28 ? BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(24)) : null;
            }

            case WaveFormatExtraData extras when extras.Encoding == WaveFormatEncoding.Extensible:
                var data = extras.ExtraData;
                return data is { Length: >= 6 } ? BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(2)) : null;

            default:
                return null;
        }
    }

    private sealed class LimitedSampleProvider : ISampleProvider
    {
        private readonly ISampleProvider _inner;
        private long _remainingSamples;

        public LimitedSampleProvider(ISampleProvider inner, long maxSamples)
        {
            _inner = inner;
            _remainingSamples = Math.Max(0L, maxSamples);
        }

        public WaveFormat WaveFormat => _inner.WaveFormat;

        public int Read(float[] buffer, int offset, int count)
        {
            if (_remainingSamples <= 0 || count <= 0)
            {
                return 0;
            }

            var channels = Math.Max(1, WaveFormat.Channels);
            var allowed = (int)Math.Min(count, _remainingSamples);
            if (allowed >= channels)
            {
                allowed -= allowed % channels;
            }

            if (allowed <= 0)
            {
                return 0;
            }

            var read = _inner.Read(buffer, offset, allowed);
            if (read > 0)
            {
                _remainingSamples -= read;
            }

            return read;
        }
    }

    private sealed class SharedStreamOwner : IDisposable
    {
        private readonly IDisposable _reader;
        private readonly FileStream _stream;
        private bool _disposed;

        public SharedStreamOwner(IDisposable reader, FileStream stream)
        {
            _reader = reader;
            _stream = stream;
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            DisposeQuietly(_reader);
            DisposeQuietly(_stream);
        }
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

/// <summary>A decoded stream plus the object that owns the underlying file handle.</summary>
/// <param name="Provider">交错的 float32 采样流。</param>
/// <param name="Owner">持有文件句柄、负责释放的解码器。</param>
/// <param name="SourceBitsPerSample">源文件位深；解码器不提供时（Media Foundation 路径）为 0。</param>
/// <param name="Duration">解码器报告的容器时长；无法获知时为 null。</param>
/// <param name="ContainerChannelMask">容器原始声道掩码（如 WAV WAVE_FORMAT_EXTENSIBLE 的 dwChannelMask）。</param>
internal sealed record DecodedAudio(
    ISampleProvider Provider,
    IDisposable Owner,
    int SourceBitsPerSample,
    TimeSpan? Duration,
    int? ContainerChannelMask = null);
