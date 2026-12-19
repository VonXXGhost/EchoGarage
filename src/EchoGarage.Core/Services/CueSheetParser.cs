using System.Globalization;
using EchoGarage.Core.Models;

namespace EchoGarage.Core.Services;

/// <summary>
/// Parses CUE sheet text into <see cref="CueSheet"/>. Pure text processing: the caller
/// resolves the referenced audio files and supplies their duration for the last track.
/// </summary>
public static class CueSheetParser
{
    private const int FramesPerSecond = 75;

    public static CueSheet Parse(string text, string cueSheetPath)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            throw new FormatException("CUE 文件为空。");
        }

        var cueDirectory = System.IO.Path.GetDirectoryName(PathUtil.NormalizeFilePath(cueSheetPath))
                           ?? AppContext.BaseDirectory;
        var tracks = new List<TrackBuilder>();
        string? albumTitle = null;
        string? albumPerformer = null;
        string? albumGenre = null;
        string? albumComment = null;
        string? albumCatalog = null;
        int? albumYear = null;
        int? albumDiscNumber = null;
        var currentFile = string.Empty;
        TrackBuilder? current = null;

        var lineNumber = 0;
        foreach (var rawLine in text.Split('\n'))
        {
            lineNumber++;
            var line = rawLine.Trim().TrimEnd('\r');
            if (line.Length == 0 || line.StartsWith(';'))
            {
                continue;
            }

            var (command, argument) = SplitCommand(line);
            switch (command)
            {
                case "REM":
                {
                    var (key, value) = SplitCommand(argument);
                    switch (key.ToUpperInvariant())
                    {
                        case "GENRE":
                            if (current is null)
                            {
                                albumGenre = Unquote(value);
                            }
                            break;
                        case "DATE":
                            if (current is null)
                            {
                                albumYear = ParseYear(value);
                            }
                            break;
                        case "COMMENT":
                            if (current is null)
                            {
                                albumComment = Unquote(value);
                            }
                            break;
                        case "DISCNUMBER":
                            if (current is null)
                            {
                                albumDiscNumber = ParsePositiveIntPrefix(value);
                            }
                            break;
                    }

                    break;
                }

                case "CATALOG":
                    if (current is null)
                    {
                        albumCatalog = Unquote(argument);
                    }
                    break;

                case "FILE":
                {
                    var name = ParseFileArgument(argument);
                    if (name.Length == 0)
                    {
                        throw new FormatException($"CUE 第 {lineNumber} 行：FILE 缺少文件名。");
                    }

                    if (name.IndexOf('\0') >= 0)
                    {
                        throw new FormatException($"CUE 第 {lineNumber} 行：FILE 路径包含非法字符。");
                    }

                    string resolvedFile;
                    try
                    {
                        resolvedFile = PathUtil.NormalizeFilePath(PathUtil.ResolveAgainstBase(name, cueDirectory));
                    }
                    catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
                    {
                        throw new FormatException($"CUE 第 {lineNumber} 行：FILE 路径无效（{name}）。", ex);
                    }

                    // Only close the active track when its INDEX 01 has already been seen.
                    // EAC multi-file ("With Gaps / Noncompliant") CUE sheets place TRACK N + INDEX 00
                    // under the previous FILE and then emit the new FILE before INDEX 01.
                    if (current is not null && current.Start is not null)
                    {
                        current = null;
                    }

                    currentFile = resolvedFile;
                    break;
                }

                case "TRACK":
                {
                    if (currentFile.Length == 0)
                    {
                        throw new FormatException($"CUE 第 {lineNumber} 行：TRACK 之前没有 FILE。");
                    }

                    var parts = argument.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length == 0 ||
                        !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var number) ||
                        number is < 1 or > 99)
                    {
                        throw new FormatException($"CUE 第 {lineNumber} 行：无效的 TRACK 编号。");
                    }

                    if (tracks.Any(t => t.Number == number))
                    {
                        throw new FormatException($"CUE 第 {lineNumber} 行：TRACK {number:00} 重复。");
                    }

                    var isAudio = parts.Length < 2 ||
                                  parts[1].Equals("AUDIO", StringComparison.OrdinalIgnoreCase);
                    current = new TrackBuilder
                    {
                        Number = number,
                        FilePath = currentFile,
                        IsAudio = isAudio,
                    };
                    tracks.Add(current);
                    break;
                }

                case "TITLE":
                    if (current is null)
                    {
                        albumTitle = Unquote(argument);
                    }
                    else
                    {
                        current.Title = Unquote(argument);
                    }

                    break;

                case "PERFORMER":
                    if (current is null)
                    {
                        albumPerformer = Unquote(argument);
                    }
                    else
                    {
                        current.Performer = Unquote(argument);
                    }

                    break;

                case "SONGWRITER":
                    current?.Songwriter = Unquote(argument);
                    break;

                case "ISRC":
                    current?.Isrc = Unquote(argument);
                    break;

                case "INDEX":
                {
                    if (current is null)
                    {
                        break;
                    }

                    var parts = argument.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length < 2 ||
                        !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var index) ||
                        !TryParseTimestamp(parts[1], out var timestamp))
                    {
                        throw new FormatException($"CUE 第 {lineNumber} 行：无效的 INDEX。");
                    }

                    if (index == 00)
                    {
                        current.Pregap = timestamp;
                        current.PregapFilePath = currentFile;
                    }
                    else if (index == 01)
                    {
                        current.FilePath = currentFile;
                        current.Start = timestamp;
                        if (!string.Equals(current.PregapFilePath, currentFile, StringComparison.OrdinalIgnoreCase))
                        {
                            current.Pregap = null;
                        }
                    }

                    break;
                }

                case "PREGAP":
                    // PREGAP declares a synthetic silence duration to insert before the track,
                    // not an absolute INDEX 00 offset inside the audio file; ignore it so it
                    // does not corrupt PregapStart or missing-INDEX-01 fallback timestamps.
                    break;
            }
        }

        if (!tracks.Any(t => t.IsAudio))
        {
            throw new FormatException("CUE 文件中没有 AUDIO TRACK。");
        }

        // A TRACK without INDEX 01 is malformed but common; fall back to INDEX 00 / previous cursor
        // within the same FILE.
        var cursor = TimeSpan.Zero;
        string? lastFile = null;
        foreach (var track in tracks)
        {
            if (!string.Equals(track.FilePath, lastFile, StringComparison.OrdinalIgnoreCase))
            {
                cursor = TimeSpan.Zero;
                lastFile = track.FilePath;
            }

            if (track.Start is null)
            {
                track.Start = track.Pregap ?? cursor;
            }

            cursor = track.Start.Value;
        }

        var result = new List<CueTrack>(tracks.Count);
        for (var i = 0; i < tracks.Count; i++)
        {
            var track = tracks[i];
            if (!track.IsAudio)
            {
                continue;
            }

            TimeSpan? end = null;
            if (i + 1 < tracks.Count &&
                string.Equals(tracks[i + 1].FilePath, track.FilePath, StringComparison.OrdinalIgnoreCase))
            {
                var nextStart = tracks[i + 1].Start!.Value;
                // Cap at current start when the next track's timestamp is not strictly greater
                // (e.g. missing/duplicate INDEX 01), instead of leaving end=null which would
                // leak playback until the end of the entire album file.
                end = nextStart >= track.Start!.Value ? nextStart : track.Start!.Value;
            }

            result.Add(new CueTrack
            {
                Number = track.Number,
                Title = BlankToNull(track.Title),
                Performer = BlankToNull(track.Performer),
                Songwriter = BlankToNull(track.Songwriter),
                Isrc = BlankToNull(track.Isrc),
                FilePath = PathUtil.NormalizeFilePath(track.FilePath),
                PregapStart = track.Pregap,
                Start = track.Start!.Value,
                End = end,
            });
        }

        return new CueSheet
        {
            Path = PathUtil.NormalizeFilePath(cueSheetPath),
            Title = BlankToNull(albumTitle),
            Performer = BlankToNull(albumPerformer),
            Genre = BlankToNull(albumGenre),
            Comment = BlankToNull(albumComment),
            Year = albumYear,
            DiscNumber = albumDiscNumber,
            Catalog = BlankToNull(albumCatalog),
            Tracks = result,
        };
    }

    /// <summary>Parses <c>mm:ss:ff</c> (75 frames per second) or <c>mm:ss</c>.</summary>
    public static bool TryParseTimestamp(string text, out TimeSpan result)
    {
        result = TimeSpan.Zero;
        var parts = text.Trim().Split(':');
        if (parts.Length is < 2 or > 3)
        {
            return false;
        }

        var minutes = 0;
        var seconds = 0;
        var frames = 0;
        if (!int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out minutes))
        {
            return false;
        }

        if (!int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out seconds) ||
            seconds is < 0 or > 59)
        {
            return false;
        }

        if (parts.Length == 3 &&
            !int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out frames))
        {
            return false;
        }

        if (frames is < 0 or >= FramesPerSecond)
        {
            return false;
        }

        result = TimeSpan.FromMilliseconds(
            minutes * 60_000L + seconds * 1000L + frames * 1000L / FramesPerSecond);
        return true;
    }

    private static (string Command, string Argument) SplitCommand(string line)
    {
        var whitespace = FirstWhitespaceIndex(line);
        return whitespace < 0
            ? (line.Trim().ToUpperInvariant(), string.Empty)
            : (line[..whitespace].Trim().ToUpperInvariant(), line[(whitespace + 1)..].Trim());
    }

    private static string ParseFileArgument(string argument)
    {
        var trimmed = argument.Trim();
        if (trimmed.StartsWith('"'))
        {
            // Quoted filename: Unquote stops at the closing quote so trailing WAVE/MP3 is excluded,
            // and backslashes are kept verbatim so UNC paths (\\server\share\...) remain intact.
            return Unquote(trimmed, unescapeBackslash: false);
        }

        // Unquoted filename: a trailing WAVE / MP3 / BINARY token is the file type, not part of the name.
        var name = trimmed;
        var typeSeparator = LastWhitespaceIndex(name);
        if (typeSeparator > 0 && IsFileType(name[(typeSeparator + 1)..]))
        {
            name = name[..typeSeparator].TrimEnd();
        }

        return name;
    }

    private static int FirstWhitespaceIndex(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            if (char.IsWhiteSpace(text[i]))
            {
                return i;
            }
        }

        return -1;
    }

    private static int LastWhitespaceIndex(string text)
    {
        for (var i = text.Length - 1; i >= 0; i--)
        {
            if (char.IsWhiteSpace(text[i]))
            {
                return i;
            }
        }

        return -1;
    }

    private static string Unquote(string value, bool unescapeBackslash = true)
    {
        var trimmed = value.Trim();
        if (trimmed.Length >= 2 && trimmed[0] == '"')
        {
            var builder = new System.Text.StringBuilder(trimmed.Length);
            for (var i = 1; i < trimmed.Length; i++)
            {
                var c = trimmed[i];
                if (c == '\\' && i + 1 < trimmed.Length &&
                    (trimmed[i + 1] == '"' || (unescapeBackslash && trimmed[i + 1] == '\\')))
                {
                    builder.Append(trimmed[++i]);
                    continue;
                }

                if (c == '"')
                {
                    break;
                }

                builder.Append(c);
            }

            return builder.ToString().Trim();
        }

        return trimmed;
    }

    private static bool IsFileType(string token) =>
        token.Equals("WAVE", StringComparison.OrdinalIgnoreCase) ||
        token.Equals("MP3", StringComparison.OrdinalIgnoreCase) ||
        token.Equals("AIFF", StringComparison.OrdinalIgnoreCase) ||
        token.Equals("BINARY", StringComparison.OrdinalIgnoreCase) ||
        token.Equals("MOTOROLA", StringComparison.OrdinalIgnoreCase);

    private static int? ParseYear(string value)
    {
        var text = Unquote(value);
        return text.Length >= 4 &&
               int.TryParse(text.AsSpan(0, 4), NumberStyles.None, CultureInfo.InvariantCulture, out var year)
            ? year
            : null;
    }

    private static int? ParsePositiveIntPrefix(string value)
    {
        var text = Unquote(value);
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var slash = text.IndexOf('/');
        var segment = slash >= 0 ? text.AsSpan(0, slash).Trim() : text.AsSpan().Trim();
        return int.TryParse(segment, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) &&
               parsed is >= 1 and <= 999
            ? parsed
            : null;
    }

    private static string? BlankToNull(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private sealed class TrackBuilder
    {
        public int Number;
        public string FilePath = string.Empty;
        public bool IsAudio = true;
        public string? Title;
        public string? Performer;
        public string? Songwriter;
        public string? Isrc;
        public TimeSpan? Pregap;
        public string? PregapFilePath;
        public TimeSpan? Start;
    }
}
