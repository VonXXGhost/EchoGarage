using System.Globalization;
using System.Text;
using EchoGarage.Core.Models;

namespace EchoGarage.Core.Services;

/// <summary>
/// M3U8 播放列表序列化与解析（UTF-8 无 BOM，支持相对路径、<c>#EXTINF</c> 与 <c>file:///</c> URI）。
/// </summary>
public static class M3u8PlaylistSerializer
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>
    /// 把曲目列表序列化为 M3U8 文本。指定 <paramref name="baseDirectory"/> 时尽量输出相对路径
    /// （跨盘符时自动保持绝对路径）。
    /// </summary>
    public static string Serialize(IEnumerable<Track> tracks, string? baseDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(tracks);

        string? normalizedBase = null;
        if (!string.IsNullOrWhiteSpace(baseDirectory) && PathUtil.TryNormalize(baseDirectory, out var resolvedBase))
        {
            normalizedBase = resolvedBase;
        }

        var builder = new StringBuilder();
        builder.AppendLine("#EXTM3U");

        foreach (var track in tracks)
        {
            if (track is null || string.IsNullOrWhiteSpace(track.Path))
            {
                continue;
            }

            var seconds = track.DurationMs > 0
                ? (long)Math.Round(track.DurationMs / 1000.0, MidpointRounding.AwayFromZero)
                : -1L;
            var title = SanitizeExtInf(track.DisplayTitle);
            var artist = SanitizeExtInf(track.Artist);
            var label = string.IsNullOrEmpty(artist) ? title : $"{artist} - {title}";

            builder.Append("#EXTINF:")
                .Append(seconds.ToString(CultureInfo.InvariantCulture))
                .Append(',')
                .AppendLine(label);

            var trackPath = PathUtil.TryNormalize(track.Path, out var normalizedPath)
                ? normalizedPath
                : track.Path.Trim();
            var linePath = normalizedBase is not null
                ? Path.GetRelativePath(normalizedBase, trackPath)
                : trackPath;
            builder.AppendLine(linePath);
        }

        return builder.ToString();
    }

    /// <summary>把曲目列表写入 M3U8 文件（UTF-8 无 BOM）。</summary>
    public static void WriteFile(string filePath, IEnumerable<Track> tracks, bool useRelativePaths = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        ArgumentNullException.ThrowIfNull(tracks);

        var fullPath = Path.GetFullPath(filePath);
        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var content = Serialize(tracks, useRelativePaths ? directory : null);
        File.WriteAllText(fullPath, content, Utf8NoBom);
    }

    /// <summary>
    /// 解析 M3U8 / M3U 文本，忽略注释与空行，支持 <c>file:///</c> URI 与相对路径，
    /// 并按大小写不敏感去重后保留原顺序返回规范化路径。
    /// </summary>
    public static IReadOnlyList<string> Parse(string content, string? baseDirectory = null)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return [];
        }

        string? normalizedBase = null;
        if (!string.IsNullOrWhiteSpace(baseDirectory) && PathUtil.TryNormalize(baseDirectory, out var resolvedBase))
        {
            normalizedBase = resolvedBase;
        }

        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        using var reader = new StringReader(content);
        while (reader.ReadLine() is { } rawLine)
        {
            var line = rawLine.Trim().TrimStart('\uFEFF').Trim();
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            if (line.StartsWith("file:", StringComparison.OrdinalIgnoreCase) &&
                Uri.TryCreate(line, UriKind.Absolute, out var uri) &&
                uri.IsFile)
            {
                line = uri.LocalPath;
            }
            else
            {
                line = line.Trim('"');
            }

            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            if (!Path.IsPathRooted(line) && normalizedBase is not null)
            {
                line = Path.Combine(normalizedBase, line);
            }

            var resolved = PathUtil.TryNormalize(line, out var normalized) ? normalized : line;
            if (seen.Add(resolved))
            {
                result.Add(resolved);
            }
        }

        return result;
    }

    /// <summary>从磁盘读取 M3U8 文件并基于文件所在目录解析相对路径。</summary>
    public static IReadOnlyList<string> ReadFile(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        var fullPath = Path.GetFullPath(filePath);
        var content = File.ReadAllText(fullPath, Encoding.UTF8);
        return Parse(content, Path.GetDirectoryName(fullPath));
    }

    private static string SanitizeExtInf(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        return value.Replace("\r", " ", StringComparison.Ordinal)
            .Replace("\n", " ", StringComparison.Ordinal)
            .Trim();
    }
}
