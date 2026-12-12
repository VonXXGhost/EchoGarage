using EchoGarage.Core.Abstractions;
using EchoGarage.Core.Services;

namespace EchoGarage.Infrastructure.Cue;

/// <summary>Bridges the UI's storage paths to physical audio files and CUE segments.</summary>
public sealed class MediaResolver : IMediaResolver
{
    private readonly CueSheetRegistry _registry;

    public MediaResolver(CueSheetRegistry registry)
    {
        _registry = registry;
    }

    public bool Exists(string storagePath) => _registry.Exists(storagePath);

    public bool IsContainerTrack(string storagePath) => MediaPath.IsCuePath(storagePath);

    public string ResolvePlayablePath(string storagePath) =>
        _registry.TryResolve(storagePath, out var resolved) && resolved is not null
            ? resolved.AudioPath
            : storagePath;

    public bool TryGetContainerTrack(string storagePath, out ContainerTrackInfo info)
    {
        if (_registry.TryResolve(storagePath, out var resolved) && resolved is not null)
        {
            info = new ContainerTrackInfo(
                resolved.StoragePath,
                resolved.Sheet.Path,
                resolved.Track.Number,
                resolved.AudioPath,
                resolved.Track.Start,
                resolved.Duration,
                resolved.Title,
                resolved.Performer,
                resolved.Album,
                resolved.AlbumArtist,
                resolved.Genre,
                resolved.Year);
            return true;
        }

        info = null!;
        return false;
    }
}
