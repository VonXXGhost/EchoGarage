namespace EchoGarage.Core.Abstractions;

/// <summary>
/// Resolves storage paths to real files. A normal track is its own file; a CUE track is a
/// segment of a referenced audio file and needs the sheet to be found on disk.
/// </summary>
public interface IMediaResolver
{
    /// <summary>True when the track can be played right now (container: sheet + audio exist).</summary>
    bool Exists(string storagePath);

    /// <summary>True for a track that lives inside a container (CUE sheet).</summary>
    bool IsContainerTrack(string storagePath);

    /// <summary>Physical audio file for playback / tag / cover access; unchanged for normal files.</summary>
    string ResolvePlayablePath(string storagePath);

    /// <summary>Segment details for a container track.</summary>
    bool TryGetContainerTrack(string storagePath, out ContainerTrackInfo info);
}

/// <summary>Location and metadata of a track inside a CUE sheet.</summary>
public sealed record ContainerTrackInfo(
    string StoragePath,
    string ContainerPath,
    int TrackNumber,
    string AudioPath,
    TimeSpan Start,
    TimeSpan Duration,
    string? Title,
    string? Performer,
    string? Album,
    string? AlbumArtist,
    string? Genre,
    int? Year);
