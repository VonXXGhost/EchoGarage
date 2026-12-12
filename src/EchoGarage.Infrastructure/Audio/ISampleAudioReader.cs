using NAudio.Wave;

namespace EchoGarage.Infrastructure.Audio;

/// <summary>
/// Minimal seekable sample source used by the player and the waveform analyzer.
/// Implemented by whole files and by CUE segments, so both expose segment-relative
/// <see cref="TotalTime"/> / <see cref="CurrentTime"/>.
/// </summary>
public interface ISampleAudioReader : ISampleProvider, IDisposable
{
    string DecoderName { get; }
    TimeSpan TotalTime { get; }
    TimeSpan CurrentTime { get; set; }
}
