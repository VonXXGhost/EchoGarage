using EchoGarage.Core.Abstractions;
using EchoGarage.Core.Services;
using EchoGarage.Infrastructure.Cue;

namespace EchoGarage.Infrastructure.Audio;

/// <summary>
/// Exposes one track of a CUE sheet as a normal seekable reader: time zero is the track's
/// INDEX 01, <see cref="TotalTime"/> is the track duration and reads stop at the next
/// track's boundary.
/// </summary>
public sealed class CueSegmentReader : ISampleAudioReader
{
    private readonly ISampleAudioReader _inner;
    private readonly TimeSpan _start;
    private readonly TimeSpan _end;
    private readonly bool _openEnded;
    private readonly long _totalFrames;
    private long _remainingFrames;
    private bool _disposed;

    public CueSegmentReader(ISampleAudioReader inner, TimeSpan start, TimeSpan duration)
        : this(inner, start, duration, openEnded: false)
    {
    }

    public CueSegmentReader(ISampleAudioReader inner, TimeSpan start, TimeSpan? duration, bool openEnded)
    {
        _inner = inner;
        _start = start < TimeSpan.Zero ? TimeSpan.Zero : start;
        _openEnded = openEnded;
        var resolvedDuration = duration ?? (inner.TotalTime > _start ? inner.TotalTime - _start : TimeSpan.Zero);
        var end = _start + (resolvedDuration < TimeSpan.Zero ? TimeSpan.Zero : resolvedDuration);
        _end = inner.TotalTime > TimeSpan.Zero && end > inner.TotalTime ? inner.TotalTime : end;
        if (_end < _start)
        {
            _end = _start;
        }

        _totalFrames = _openEnded
            ? long.MaxValue
            : ComputeFrames(_end - _start, inner.WaveFormat.SampleRate);
        _remainingFrames = _totalFrames;
        _inner.CurrentTime = _start;
    }

    public string DecoderName => _inner.DecoderName;

    public NAudio.Wave.WaveFormat WaveFormat => _inner.WaveFormat;

    public TimeSpan TotalTime
    {
        get
        {
            if (_openEnded && _inner.TotalTime > _start)
            {
                return _inner.TotalTime - _start;
            }

            return _end - _start;
        }
    }

    public TimeSpan CurrentTime
    {
        get
        {
            var position = _inner.CurrentTime - _start;
            if (position < TimeSpan.Zero)
            {
                return TimeSpan.Zero;
            }

            return !_openEnded && position > TotalTime ? TotalTime : position;
        }
        set
        {
            var target = value < TimeSpan.Zero ? TimeSpan.Zero : value;
            if (!_openEnded && target > TotalTime)
            {
                target = TotalTime;
            }

            _inner.CurrentTime = _start + target;
            if (_openEnded)
            {
                _remainingFrames = long.MaxValue;
            }
            else
            {
                var targetFrames = ComputeFrames(target, WaveFormat.SampleRate);
                _remainingFrames = Math.Max(0L, _totalFrames - targetFrames);
            }
        }
    }

    public int Read(float[] buffer, int offset, int count)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (count <= 0)
        {
            return 0;
        }

        if (_openEnded)
        {
            return _inner.Read(buffer, offset, count);
        }

        if (_remainingFrames <= 0)
        {
            return 0;
        }

        var channels = Math.Max(1, WaveFormat.Channels);
        var remainingSamples = _remainingFrames > long.MaxValue / channels
            ? long.MaxValue
            : _remainingFrames * channels;
        var allowed = (int)Math.Min(count, remainingSamples);
        allowed -= allowed % channels;
        if (allowed <= 0)
        {
            return 0;
        }

        var read = _inner.Read(buffer, offset, allowed);
        if (read > 0)
        {
            _remainingFrames = Math.Max(0L, _remainingFrames - (read / channels));
        }

        return read;
    }

    private static long ComputeFrames(TimeSpan span, int sampleRate)
    {
        if (span <= TimeSpan.Zero || sampleRate <= 0)
        {
            return 0;
        }

        return (long)Math.Round(span.TotalSeconds * sampleRate, MidpointRounding.AwayFromZero);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _inner.Dispose();
    }
}

/// <summary>Creates a reader for a storage path, expanding CUE tracks into segments.</summary>
public static class AudioReaderFactory
{
    public static ISampleAudioReader Create(string storagePath, CueSheetRegistry? cueSheets)
    {
        if (!MediaPath.IsCuePath(storagePath))
        {
            return new SharedAudioFileReader(storagePath);
        }

        if (cueSheets is null || !cueSheets.TryResolve(storagePath, out var resolved) || resolved is null)
        {
            throw new FileNotFoundException(
                $"CUE 条目不存在或对应的音频文件缺失：{storagePath}", storagePath);
        }

        var inner = new SharedAudioFileReader(resolved.AudioPath);
        try
        {
            var isLastTrackInFile = resolved.Track.End is null;
            return new CueSegmentReader(inner, resolved.Track.Start, resolved.Duration, openEnded: isLastTrackInFile);
        }
        catch
        {
            inner.Dispose();
            throw;
        }
    }
}
