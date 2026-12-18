namespace EchoGarage.Core.Models;

/// <summary>
/// A parsed CUE sheet. Tracks are album entries that share one (or a few) audio files;
/// the audio itself is not copied or rewritten.
/// </summary>
public sealed class CueSheet
{
    public required string Path { get; init; }
    public string? Title { get; init; }
    public string? Performer { get; init; }
    public string? Genre { get; init; }
    public string? Comment { get; init; }
    public int? Year { get; init; }
    public required IReadOnlyList<CueTrack> Tracks { get; init; }
}

/// <summary>One <c>TRACK</c> entry of a <see cref="CueSheet"/>.</summary>
public sealed class CueTrack
{
    public required int Number { get; init; }
    public string? Title { get; init; }
    public string? Performer { get; init; }
    public string? Songwriter { get; init; }
    public string? Isrc { get; init; }
    /// <summary>Absolute path of the audio file this track lives in.</summary>
    public required string FilePath { get; init; }
    /// <summary>INDEX 00 start offset inside <see cref="FilePath"/>, if the sheet declares one.</summary>
    public TimeSpan? PregapStart { get; init; }
    /// <summary>INDEX 01 start; playback and duration calculations start here.</summary>
    public required TimeSpan Start { get; init; }
    /// <summary>
    /// End of the track: the next track's start when it lives in the same file.
    /// <c>null</c> means "until the end of the audio file".
    /// </summary>
    public TimeSpan? End { get; init; }
}
