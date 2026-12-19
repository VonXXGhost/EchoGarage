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
    private static readonly Encoding StrictUtf8 = new UTF8Encoding(
        encoderShouldEmitUTF8Identifier: false,
        throwOnInvalidBytes: true);
    private static int _codePagesRegistered;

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
            if (track is null || string.IsNullOrWhiteSpace(track.Path) || MediaPath.IsCuePath(track.Path))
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
            if (line.Length == 0 || line.StartsWith('#') || line.IndexOf('\0') >= 0)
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

            if (normalizedBase is not null && !Path.IsPathFullyQualified(line))
            {
                line = PathUtil.ResolveAgainstBase(line, normalizedBase);
            }

            var resolved = PathUtil.TryNormalize(line, out var normalized) ? normalized : line;
            if (seen.Add(resolved))
            {
                result.Add(resolved);
            }
        }

        return result;
    }

    /// <summary>从磁盘读取 M3U8 / M3U 文件（兼容 UTF-8/UTF-16 BOM 与常见 ANSI/CJK 编码）并基于文件所在目录解析相对路径。</summary>
    public static IReadOnlyList<string> ReadFile(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        var fullPath = Path.GetFullPath(filePath);
        var bytes = File.ReadAllBytes(fullPath);
        var content = DecodeFileBytes(bytes);
        return Parse(content, Path.GetDirectoryName(fullPath));
    }

    internal static string DecodeFileBytes(byte[] bytes)
    {
        if (bytes.Length == 0)
        {
            return string.Empty;
        }

        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        }

        if (bytes.Length >= 4 && bytes[0] == 0xFF && bytes[1] == 0xFE && bytes[2] == 0x00 && bytes[3] == 0x00)
        {
            return Encoding.UTF32.GetString(bytes, 4, bytes.Length - 4);
        }

        if (bytes.Length >= 4 && bytes[0] == 0x00 && bytes[1] == 0x00 && bytes[2] == 0xFE && bytes[3] == 0xFF)
        {
            return new UTF32Encoding(bigEndian: true, byteOrderMark: false).GetString(bytes, 4, bytes.Length - 4);
        }

        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
        {
            return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        }

        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
        {
            return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
        }

        if (TryDecodeUtf16WithoutBom(bytes) is { } utf16Text)
        {
            return utf16Text;
        }

        try
        {
            return StrictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            return DecodeLegacyBytes(bytes);
        }
    }

    private static string? TryDecodeUtf16WithoutBom(byte[] bytes)
    {
        if (bytes.Length < 4 || (bytes.Length & 1) != 0)
        {
            return null;
        }

        var sampleLen = Math.Min(bytes.Length, 4096) & ~1;
        var pairs = sampleLen / 2;
        var evenNulls = 0;
        var oddNulls = 0;
        for (var i = 0; i < sampleLen; i += 2)
        {
            if (bytes[i] == 0)
            {
                evenNulls++;
            }

            if (bytes[i + 1] == 0)
            {
                oddNulls++;
            }
        }

        var minAsciiNulls = Math.Max(2, pairs / 5);
        if (oddNulls >= minAsciiNulls && evenNulls * 10 < pairs)
        {
            return Encoding.Unicode.GetString(bytes);
        }

        if (evenNulls >= minAsciiNulls && oddNulls * 10 < pairs)
        {
            return Encoding.BigEndianUnicode.GetString(bytes);
        }

        return null;
    }

    private static string DecodeLegacyBytes(byte[] bytes)
    {
        TryEnsureCodePagesRegistered();

        var sjis = TryDecodeStrict(bytes, 932);
        var gbk = TryDecodeStrict(bytes, 936);

        if (sjis is not null && gbk is not null)
        {
            var sjisScore = ScoreLegacyCandidate(sjis, isShiftJis: true);
            var gbkScore = ScoreLegacyCandidate(gbk, isShiftJis: false);
            return sjisScore > gbkScore ? sjis : gbk;
        }

        if (sjis is not null)
        {
            return sjis;
        }

        if (gbk is not null)
        {
            return gbk;
        }

        foreach (var codePage in new[] { 950, 1252 })
        {
            var candidate = TryDecodeStrict(bytes, codePage);
            if (candidate is not null)
            {
                return candidate;
            }
        }

        return Encoding.Latin1.GetString(bytes);
    }

    private static void TryEnsureCodePagesRegistered()
    {
        if (Interlocked.Exchange(ref _codePagesRegistered, 1) != 0)
        {
            return;
        }

        try
        {
            var providerType = Type.GetType(
                "System.Text.CodePagesEncodingProvider, System.Text.Encoding.CodePages",
                throwOnError: false);
            if (providerType?.GetProperty("Instance")?.GetValue(null) is EncodingProvider provider)
            {
                Encoding.RegisterProvider(provider);
            }
        }
        catch
        {
            // 若运行环境未加载 CodePages 提供程序，退化到内置 Latin1 兜底。
        }
    }

    private static string? TryDecodeStrict(byte[] bytes, int codePage)
    {
        try
        {
            var encoding = Encoding.GetEncoding(
                codePage,
                EncoderFallback.ExceptionFallback,
                DecoderFallback.ExceptionFallback);
            return encoding.GetString(bytes);
        }
        catch (Exception ex) when (ex is DecoderFallbackException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private static int ScoreLegacyCandidate(string text, bool isShiftJis)
    {
        var score = 0;
        foreach (var c in text)
        {
            if (c < 0x80)
            {
                if (c < 0x20 && c is not '\r' and not '\n' and not '\t')
                {
                    score -= 6;
                }

                continue;
            }

            if (c is >= '\u3040' and <= '\u30FF')
            {
                score += isShiftJis ? 6 : 1;
            }
            else if (c is >= '\uFF61' and <= '\uFF9F')
            {
                score -= 8;
            }
            else if (c is >= '\u4E00' and <= '\u9FFF')
            {
                score += 2;
            }
            else if (c is >= '\u3000' and <= '\u303F' or >= '\uFF01' and <= '\uFF5E')
            {
                score += 1;
            }
            else if (c is >= '\uE000' and <= '\uF8FF' or '\uFFFD')
            {
                score -= 6;
            }
        }

        return score;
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
