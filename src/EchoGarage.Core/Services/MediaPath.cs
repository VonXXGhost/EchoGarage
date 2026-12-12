using System.Globalization;

namespace EchoGarage.Core.Services;

/// <summary>
/// Storage-path syntax for tracks that live inside a container file instead of being a
/// file of their own. A CUE sheet track is stored as
/// <c>&lt;cue sheet path&gt;|cue:&lt;track number&gt;</c>.
/// </summary>
/// <remarks>
/// The marker contains <c>|</c>, which cannot appear in a Windows file name, so a normal
/// path can never be mistaken for a container reference. Keeping the cue sheet path (and
/// not the referenced audio file) as the identity means editing CUE offsets keeps the row,
/// its play count and its playlist entries intact.
/// </remarks>
public static class MediaPath
{
    public const string CueMarker = "|cue:";

    public static bool IsCuePath(string? path) =>
        !string.IsNullOrEmpty(path) &&
        path.IndexOf(CueMarker, StringComparison.OrdinalIgnoreCase) > 0;

    public static string ComposeCuePath(string cueSheetPath, int trackNumber)
    {
        var normalized = PathUtil.NormalizeFilePath(cueSheetPath);
        var number = Math.Clamp(trackNumber, 1, 99);
        return normalized + CueMarker + number.ToString("D2", CultureInfo.InvariantCulture);
    }

    public static bool TryParseCuePath(string? path, out string cueSheetPath, out int trackNumber)
    {
        cueSheetPath = string.Empty;
        trackNumber = 0;
        if (string.IsNullOrEmpty(path))
        {
            return false;
        }

        var index = path.LastIndexOf(CueMarker, StringComparison.OrdinalIgnoreCase);
        if (index <= 0)
        {
            return false;
        }

        var numberText = path[(index + CueMarker.Length)..];
        if (!int.TryParse(numberText, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ||
            number is < 1 or > 99)
        {
            return false;
        }

        cueSheetPath = path[..index];
        trackNumber = number;
        return true;
    }

    /// <summary>Container path for a storage path: the cue sheet itself, or the path unchanged.</summary>
    public static string GetContainerPath(string path) =>
        TryParseCuePath(path, out var cueSheetPath, out _) ? cueSheetPath : path;

    /// <summary>Normalizes a storage path, preserving a container suffix.</summary>
    public static string Normalize(string path) => PathUtil.Normalize(path);

    /// <summary>File name shown in the UI; container tracks get a <c>file.cue • 03</c> style name.</summary>
    public static string DisplayFileName(string path) =>
        TryParseCuePath(path, out var cueSheetPath, out var number)
            ? $"{System.IO.Path.GetFileName(cueSheetPath)} • {number:00}"
            : System.IO.Path.GetFileName(path);

    /// <summary>Extension used for icons / codec fallback; container tracks report the audio extension.</summary>
    public static string GetExtension(string path, string? physicalPath = null)
    {
        if (IsCuePath(path))
        {
            return string.IsNullOrEmpty(physicalPath)
                ? ".cue"
                : System.IO.Path.GetExtension(physicalPath);
        }

        return System.IO.Path.GetExtension(path);
    }
}
