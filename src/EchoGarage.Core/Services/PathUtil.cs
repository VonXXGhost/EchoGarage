namespace EchoGarage.Core.Services;

public static class PathUtil
{
    public static readonly IReadOnlySet<string> SupportedExtensions =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".wav", ".flac", ".mp3", ".m4a", ".aac", ".mp4", ".wma", ".aiff", ".aif",
            ".ogg", ".opus", ".ape"
        };

    /// <summary>CUE sheets are containers: the scanned media is the sheet, the audio is referenced by it.</summary>
    public const string CueSheetExtension = ".cue";

    public static bool IsCueSheet(string? path) =>
        string.Equals(System.IO.Path.GetExtension(path ?? string.Empty), CueSheetExtension,
            StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// True for a playable audio file or a CUE sheet. Container tracks
    /// (<c>sheet.cue|cue:3</c>) are supported too so drag-drop / command-line opening works.
    /// </summary>
    public static bool IsSupportedAudio(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        if (MediaPath.IsCuePath(path))
        {
            return true;
        }

        return SupportedExtensions.Contains(System.IO.Path.GetExtension(path)) || IsCueSheet(path);
    }

    public static string Normalize(string path)
    {
        var trimmed = (path ?? string.Empty).Trim().Trim('"');
        if (MediaPath.TryParseCuePath(trimmed, out var cueSheetPath, out var trackNumber))
        {
            return NormalizeFilePath(cueSheetPath) + MediaPath.CueMarker +
                   trackNumber.ToString("D2", System.Globalization.CultureInfo.InvariantCulture);
        }

        return NormalizeFilePath(trimmed);
    }

    /// <summary>Normalizes a real file-system path (no container suffix).</summary>
    public static string NormalizeFilePath(string path)
    {
        var full = System.IO.Path.GetFullPath(path.Trim().Trim('"'));
        var root = System.IO.Path.GetPathRoot(full) ?? string.Empty;
        return full.Length > root.Length
            ? full.TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar)
            : full;
    }

    public static bool TryNormalize(string path, out string normalized)
    {
        try
        {
            normalized = Normalize(path);
            return true;
        }
        catch
        {
            normalized = string.Empty;
            return false;
        }
    }

    public static bool IsUnderFolder(string filePath, string folderPath)
    {
        try
        {
            var file = Normalize(MediaPath.GetContainerPath(filePath));
            var folder = Normalize(folderPath)
                .TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar);
            return file.StartsWith(folder + System.IO.Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(file, folder, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// True when two library folders are the same directory or one contains the other.
    /// Overlapping folders would index the same files twice, so the UI warns before adding.
    /// </summary>
    public static bool FoldersOverlap(string folderA, string folderB) =>
        IsUnderFolder(folderA, folderB) || IsUnderFolder(folderB, folderA);

    public static string ExtensionDisplay(string path)
    {
        if (MediaPath.IsCuePath(path) || IsCueSheet(path))
        {
            return "CUE";
        }

        return System.IO.Path.GetExtension(path).TrimStart('.').ToUpperInvariant();
    }

    public static string EscapeLike(string value) =>
        value.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
}
