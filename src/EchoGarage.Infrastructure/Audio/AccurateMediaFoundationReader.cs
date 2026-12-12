using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using NAudio.CoreAudioApi.Interfaces;
using NAudio.MediaFoundation;
using NAudio.Wave;

namespace EchoGarage.Infrastructure.Audio;

/// <summary>
/// Seek-accurate Media Foundation reader backed by a caller-owned <see cref="Stream"/>.
/// Fixes two NAudio <see cref="StreamMediaFoundationReader"/> issues that break CUE albums
/// backed by FLAC / MP3 / M4A:
/// <list type="number">
/// <item>Windows MF FLAC source ignores <c>SetCurrentPosition</c> if called before the first
/// <c>ReadSample</c>, causing every CUE track to start playing / analyzing from 00:00 (track 1)
/// until a subsequent seek.</item>
/// <item>Windows MF FLAC seeks to the nearest preceding SEEKTABLE keyframe (up to ~10 s early)
/// while NAudio discards the returned sample timestamp; this reader inspects the actual sample
/// presentation timestamp and trims preroll frames so playback, waveform analysis and CUE
/// conversion start at the exact requested sample.</item>
/// </list>
/// </summary>
internal sealed class AccurateMediaFoundationReader : WaveStream
{
    private const int MfSourceReaderFirstAudioStream = unchecked((int)0xFFFFFFFD);
    private const int MfSourceReaderAllStreams = unchecked((int)0xFFFFFFFE);
    private const int MfSourceReaderMediaSource = unchecked((int)0xFFFFFFFF);
    private const int MaxStagnantPrerollReads = 16;
    private const int MaxConsecutiveNonAudioReads = 64;

    private readonly Stream _stream;
    private readonly bool _requestFloatOutput;
    private readonly WaveFormat _waveFormat;
    private readonly long _length;
    private readonly object _seekGate = new();
    private readonly object _streamIoGate = new();

    private ManagedReadOnlyIStream? _comStream;
    private IMFByteStream? _byteStream;
    private IMFSourceReader? _reader;
    private bool _hasReadAnySample;
    private byte[] _decoderBuffer = [];
    private int _decoderOffset;
    private int _decoderCount;
    private long _position;
    private long _pendingSeekPosition = -1;
    private volatile bool _disposed;

    public AccurateMediaFoundationReader(Stream stream, bool requestFloatOutput = true)
    {
        _stream = stream ?? throw new ArgumentNullException(nameof(stream));
        _requestFloatOutput = requestFloatOutput;
        MediaFoundationApi.Startup();

        // Probe format and duration with a temporary reader, then reset stream position so the
        // decode reader is created on whichever thread performs Read() (COM apartment safe).
        var (comStream, byteStream, reader) = CreateReader();
        try
        {
            _waveFormat = ReadCurrentWaveFormat(reader);
            var durationTicks = TryReadDurationTicks(reader);
            _length = durationTicks > 0
                ? AlignToBlock((long)Math.Round(durationTicks / 10_000_000.0 * _waveFormat.AverageBytesPerSecond))
                : 0;
        }
        finally
        {
            ReleaseReaderResources(comStream, byteStream, reader);
            ResetUnderlyingStreamPosition();
        }
    }

    public override WaveFormat WaveFormat => _waveFormat;

    public override long Length => _length;

    public override long Position
    {
        get
        {
            lock (_seekGate)
            {
                return _pendingSeekPosition >= 0 ? _pendingSeekPosition : _position;
            }
        }
        set
        {
            var clamped = Math.Max(0, value);
            if (_length > 0 && clamped > _length)
            {
                clamped = _length;
            }

            clamped = AlignToBlock(clamped);
            lock (_seekGate)
            {
                _pendingSeekPosition = clamped;
            }
        }
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (count <= 0)
        {
            return 0;
        }

        EnsureReader();

        while (!_disposed)
        {
            long seekTarget;
            lock (_seekGate)
            {
                seekTarget = _pendingSeekPosition;
                _pendingSeekPosition = -1;
            }

            if (seekTarget >= 0)
            {
                RepositionAccurately(seekTarget);
                if (_disposed)
                {
                    return 0;
                }

                if (HasPendingSeek())
                {
                    continue;
                }
            }

            var bytesWritten = 0;
            if (_decoderCount > 0)
            {
                bytesWritten += ReadFromDecoderBuffer(buffer, offset, count);
            }

            while (bytesWritten < count && !_disposed && !HasPendingSeek())
            {
                if (!ReadNextPacket(out var packetLength, out _))
                {
                    break;
                }

                if (packetLength <= 0)
                {
                    continue;
                }

                bytesWritten += ReadFromDecoderBuffer(buffer, offset + bytesWritten, count - bytesWritten);
            }

            if (bytesWritten == 0 && !_disposed && HasPendingSeek())
            {
                continue;
            }

            lock (_seekGate)
            {
                _position += bytesWritten;
            }

            return bytesWritten;
        }

        return 0;
    }

    protected override void Dispose(bool disposing)
    {
        if (!_disposed)
        {
            _disposed = true;
            var reader = _reader;
            var byteStream = _byteStream;
            var comStream = _comStream;
            _reader = null;
            _byteStream = null;
            _comStream = null;
            ReleaseReaderResources(comStream, byteStream, reader);
        }

        base.Dispose(disposing);
    }

    private bool HasPendingSeek()
    {
        lock (_seekGate)
        {
            return _pendingSeekPosition >= 0;
        }
    }

    private void EnsureReader()
    {
        if (_reader is not null)
        {
            return;
        }

        ResetUnderlyingStreamPosition();
        (_comStream, _byteStream, _reader) = CreateReader();
        _hasReadAnySample = false;
    }

    private void RecreateReader()
    {
        var reader = _reader;
        var byteStream = _byteStream;
        var comStream = _comStream;
        _reader = null;
        _byteStream = null;
        _comStream = null;
        ReleaseReaderResources(comStream, byteStream, reader);

        ResetUnderlyingStreamPosition();
        (_comStream, _byteStream, _reader) = CreateReader();
        _hasReadAnySample = false;
    }

    private void ResetUnderlyingStreamPosition()
    {
        lock (_streamIoGate)
        {
            if (_stream.CanSeek)
            {
                _stream.Position = 0;
            }
        }
    }

    private (ManagedReadOnlyIStream ComStream, IMFByteStream ByteStream, IMFSourceReader Reader) CreateReader()
    {
        var comStream = new ManagedReadOnlyIStream(_stream, _streamIoGate);
        MediaFoundationInterop.MFCreateMFByteStreamOnStream(comStream, out var byteStream);
        IMFSourceReader? reader = null;
        try
        {
            MediaFoundationInterop.MFCreateSourceReaderFromByteStream(byteStream, null, out reader);
            reader.SetStreamSelection(MfSourceReaderAllStreams, false);
            reader.SetStreamSelection(MfSourceReaderFirstAudioStream, true);

            var partial = new MediaType
            {
                MajorType = MediaTypes.MFMediaType_Audio,
                SubType = _requestFloatOutput
                    ? AudioSubtypes.MFAudioFormat_Float
                    : AudioSubtypes.MFAudioFormat_PCM,
            };
            reader.SetCurrentMediaType(MfSourceReaderFirstAudioStream, IntPtr.Zero, partial.MediaFoundationObject);
            ReleaseComObject(partial.MediaFoundationObject);
            return (comStream, byteStream, reader);
        }
        catch
        {
            ReleaseReaderResources(comStream, byteStream, reader);
            throw;
        }
    }

    private void RepositionAccurately(long targetBytes)
    {
        _decoderOffset = 0;
        _decoderCount = 0;

        // Windows 10 Media Foundation's FLAC source (mfflac.dll) can deadlock inside
        // SetCurrentPosition / ReadSample when seeking repeatedly on an already-active
        // IMFSourceReader backed by MFCreateMFByteStreamOnStream. Recreating the reader on
        // subsequent seeks guarantees every IMFSourceReader instance performs at most one
        // SetCurrentPosition (and zero for seeks back to 00:00) while keeping the open
        // FileStream handle intact (ADR-020).
        if (_hasReadAnySample)
        {
            RecreateReader();
        }

        var reader = _reader!;
        var targetTicks = _waveFormat.AverageBytesPerSecond > 0
            ? (long)Math.Round((double)targetBytes / _waveFormat.AverageBytesPerSecond * 10_000_000.0)
            : 0L;

        if (targetTicks > 0)
        {
            // Windows MF FLAC source ignores SetCurrentPosition if ReadSample has never been called
            // yet on this IMFSourceReader instance. Prime with one discarded ReadSample first.
            if (!_hasReadAnySample)
            {
                reader.ReadSample(
                    MfSourceReaderFirstAudioStream,
                    0,
                    out _,
                    out _,
                    out _,
                    out var primeSample);
                ReleaseComObject(primeSample);
                _hasReadAnySample = true;
            }

            TryFlush(reader, MfSourceReaderFirstAudioStream);
            SetSourceReaderPosition(reader, targetTicks);

            // Trim any preroll frames decoded before targetTicks (e.g. FLAC SEEKTABLE keyframe snap).
            var lastTimestamp = long.MinValue;
            var stagnantReads = 0;
            while (!_disposed && !HasPendingSeek() &&
                   ReadNextPacket(out var packetLength, out var packetTimestampTicks))
            {
                if (packetLength <= 0)
                {
                    continue;
                }

                var packetDurationTicks = _waveFormat.AverageBytesPerSecond > 0
                    ? (long)Math.Round((double)packetLength / _waveFormat.AverageBytesPerSecond * 10_000_000.0)
                    : 0L;
                var packetEndTicks = packetTimestampTicks + packetDurationTicks;

                if (packetEndTicks <= targetTicks)
                {
                    if (packetTimestampTicks <= lastTimestamp)
                    {
                        stagnantReads++;
                        if (stagnantReads >= MaxStagnantPrerollReads)
                        {
                            break;
                        }
                    }
                    else
                    {
                        lastTimestamp = packetTimestampTicks;
                        stagnantReads = 0;
                    }

                    _decoderOffset = 0;
                    _decoderCount = 0;
                    continue;
                }

                if (packetTimestampTicks < targetTicks)
                {
                    var deltaSeconds = (targetTicks - packetTimestampTicks) / 10_000_000.0;
                    var skipFrames = (long)Math.Round(deltaSeconds * _waveFormat.SampleRate, MidpointRounding.AwayFromZero);
                    var skipBytes = (int)Math.Clamp(skipFrames * _waveFormat.BlockAlign, 0, packetLength);
                    skipBytes -= skipBytes % _waveFormat.BlockAlign;
                    _decoderOffset = skipBytes;
                    _decoderCount = packetLength - skipBytes;
                }

                break;
            }
        }

        lock (_seekGate)
        {
            _position = targetBytes;
        }
    }

    private bool ReadNextPacket(out int length, out long timestampTicks)
    {
        length = 0;
        timestampTicks = 0;
        var reader = _reader;
        if (reader is null || _disposed)
        {
            return false;
        }

        for (var nonAudioReads = 0; nonAudioReads < MaxConsecutiveNonAudioReads && !_disposed; nonAudioReads++)
        {
            reader.ReadSample(
                MfSourceReaderFirstAudioStream,
                0,
                out _,
                out var flags,
                out var rawTimestamp,
                out var sample);
            _hasReadAnySample = true;

            if ((flags & (MF_SOURCE_READER_FLAG.MF_SOURCE_READERF_ERROR |
                          MF_SOURCE_READER_FLAG.MF_SOURCE_READERF_ENDOFSTREAM)) != 0)
            {
                ReleaseComObject(sample);
                return false;
            }

            if ((flags & (MF_SOURCE_READER_FLAG.MF_SOURCE_READERF_CURRENTMEDIATYPECHANGED |
                          MF_SOURCE_READER_FLAG.MF_SOURCE_READERF_NATIVEMEDIATYPECHANGED |
                          MF_SOURCE_READER_FLAG.MF_SOURCE_READERF_STREAMTICK)) != 0)
            {
                // Format renegotiated or stream tick gap; keep reading if no sample attached.
                if (sample is null)
                {
                    continue;
                }
            }

            if (sample is null)
            {
                return false;
            }

            IMFMediaBuffer? mediaBuffer = null;
            var locked = false;
            try
            {
                sample.ConvertToContiguousBuffer(out mediaBuffer);
                mediaBuffer.Lock(out var dataPtr, out _, out var currentLength);
                locked = true;
                if (currentLength > 0)
                {
                    if (_decoderBuffer.Length < currentLength)
                    {
                        _decoderBuffer = new byte[currentLength];
                    }

                    Marshal.Copy(dataPtr, _decoderBuffer, 0, currentLength);
                    _decoderOffset = 0;
                    _decoderCount = currentLength;
                    length = currentLength;
                    timestampTicks = unchecked((long)rawTimestamp);
                    return true;
                }
            }
            finally
            {
                if (locked && mediaBuffer is not null)
                {
                    mediaBuffer.Unlock();
                }

                ReleaseComObject(mediaBuffer);
                ReleaseComObject(sample);
            }
        }

        return false;
    }

    private int ReadFromDecoderBuffer(byte[] buffer, int offset, int count)
    {
        var toCopy = Math.Min(count, _decoderCount);
        if (toCopy <= 0)
        {
            return 0;
        }

        Buffer.BlockCopy(_decoderBuffer, _decoderOffset, buffer, offset, toCopy);
        _decoderOffset += toCopy;
        _decoderCount -= toCopy;
        if (_decoderCount == 0)
        {
            _decoderOffset = 0;
        }

        return toCopy;
    }

    private long AlignToBlock(long bytes)
    {
        var align = Math.Max(1, _waveFormat.BlockAlign);
        return bytes - (bytes % align);
    }

    private static WaveFormat ReadCurrentWaveFormat(IMFSourceReader reader)
    {
        reader.GetCurrentMediaType(MfSourceReaderFirstAudioStream, out var mfType);
        try
        {
            var mediaType = new MediaType(mfType);
            var sampleRate = mediaType.SampleRate;
            var channels = mediaType.ChannelCount;
            var bitsPerSample = mediaType.BitsPerSample;
            if (mediaType.SubType == AudioSubtypes.MFAudioFormat_Float)
            {
                return WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, channels);
            }

            return new WaveFormat(sampleRate, bitsPerSample, channels);
        }
        finally
        {
            ReleaseComObject(mfType);
        }
    }

    private static long TryReadDurationTicks(IMFSourceReader reader)
    {
        var variantPtr = Marshal.AllocHGlobal(Marshal.SizeOf<PropVariant>());
        try
        {
            var hr = reader.GetPresentationAttribute(
                MfSourceReaderMediaSource,
                MediaFoundationAttributes.MF_PD_DURATION,
                variantPtr);
            if (hr != 0)
            {
                return 0;
            }

            var variant = Marshal.PtrToStructure<PropVariant>(variantPtr);
            return variant.Value switch
            {
                long signed => signed,
                ulong unsigned => unchecked((long)unsigned),
                _ => 0,
            };
        }
        catch
        {
            return 0;
        }
        finally
        {
            Marshal.FreeHGlobal(variantPtr);
        }
    }

    private static void SetSourceReaderPosition(IMFSourceReader reader, long targetTicks)
    {
        var variant = PropVariant.FromLong(targetTicks);
        var variantPtr = Marshal.AllocHGlobal(Marshal.SizeOf<PropVariant>());
        try
        {
            Marshal.StructureToPtr(variant, variantPtr, fDeleteOld: false);
            reader.SetCurrentPosition(Guid.Empty, variantPtr);
        }
        finally
        {
            Marshal.FreeHGlobal(variantPtr);
        }
    }

    private static void TryFlush(IMFSourceReader? reader, int streamIndex)
    {
        if (reader is null)
        {
            return;
        }

        try
        {
            reader.Flush(streamIndex);
        }
        catch
        {
            // Ignore flush errors on streams that do not support explicit flushing.
        }
    }

    private static void ReleaseReaderResources(
        ManagedReadOnlyIStream? comStream,
        IMFByteStream? byteStream,
        IMFSourceReader? reader)
    {
        TryFlush(reader, MfSourceReaderAllStreams);
        ReleaseComObject(reader);
        ReleaseComObject(byteStream);
        comStream?.Detach();
    }

    private static void ReleaseComObject(object? comObject)
    {
        if (comObject is not null && Marshal.IsComObject(comObject))
        {
            try
            {
                Marshal.ReleaseComObject(comObject);
            }
            catch
            {
                // Ignore COM release failures on shutdown.
            }
        }
    }

    /// <summary>
    /// Thread-safe read-only COM <see cref="IStream"/> wrapper over a .NET <see cref="Stream"/>.
    /// Media Foundation invokes <see cref="Read"/> / <see cref="Seek"/> / <see cref="Stat"/> from
    /// multiple internal work-queue threads, so all access to the underlying <see cref="Stream"/>
    /// must be serialized and detached cleanly once the owning <see cref="IMFByteStream"/> is released.
    /// </summary>
    private sealed class ManagedReadOnlyIStream : IStream
    {
        private readonly Stream _source;
        private readonly object _ioGate;
        private bool _detached;

        public ManagedReadOnlyIStream(Stream source, object ioGate)
        {
            _source = source;
            _ioGate = ioGate;
        }

        public void Detach()
        {
            lock (_ioGate)
            {
                _detached = true;
            }
        }

        public void Read(byte[] pv, int cb, IntPtr pcbRead)
        {
            var totalRead = 0;
            lock (_ioGate)
            {
                if (!_detached && cb > 0 && pv is not null)
                {
                    var limit = Math.Min(cb, pv.Length);
                    while (totalRead < limit)
                    {
                        var read = _source.Read(pv, totalRead, limit - totalRead);
                        if (read <= 0)
                        {
                            break;
                        }

                        totalRead += read;
                    }
                }
            }

            if (pcbRead != IntPtr.Zero)
            {
                Marshal.WriteInt32(pcbRead, totalRead);
            }
        }

        public void Seek(long dlibMove, int dwOrigin, IntPtr plibNewPosition)
        {
            long pos = 0;
            lock (_ioGate)
            {
                if (!_detached)
                {
                    var origin = dwOrigin switch
                    {
                        0 => SeekOrigin.Begin,
                        1 => SeekOrigin.Current,
                        2 => SeekOrigin.End,
                        _ => throw new ArgumentOutOfRangeException(nameof(dwOrigin)),
                    };
                    pos = _source.Seek(dlibMove, origin);
                }
            }

            if (plibNewPosition != IntPtr.Zero)
            {
                Marshal.WriteInt64(plibNewPosition, pos);
            }
        }

        public void Stat(out STATSTG pstatstg, int grfStatFlag)
        {
            long length = 0;
            lock (_ioGate)
            {
                if (!_detached)
                {
                    length = _source.Length;
                }
            }

            pstatstg = new STATSTG
            {
                type = 2, // STGTY_STREAM
                cbSize = length,
                grfMode = 0, // STGM_READ
            };
        }

        public void Write(byte[] pv, int cb, IntPtr pcbWritten) => throw new NotSupportedException();
        public void SetSize(long libNewSize) => throw new NotSupportedException();
        public void CopyTo(IStream pstm, long cb, IntPtr pcbRead, IntPtr pcbWritten) => throw new NotSupportedException();
        public void Commit(int grfCommitFlags) { }
        public void Revert() { }
        public void LockRegion(long libOffset, long cb, int dwLockType) => throw new NotSupportedException();
        public void UnlockRegion(long libOffset, long cb, int dwLockType) => throw new NotSupportedException();
        public void Clone(out IStream ppstm) => throw new NotSupportedException();
    }
}
