namespace EchoGarage.Core.Models;

/// <summary>
/// 多流派文本的解析 / 拼接规则。界面与标签文件统一使用半角逗号 + 空格分隔
/// （例如 <c>Hardcore, Future Bass, dnb</c>），解析同时兼容旧的 ';' 与中文逗号，
/// 避免历史媒体库里已有的多流派值被显示成一个长流派。
/// </summary>
public static class TagGenreText
{
    /// <summary>规范化分隔符：半角逗号 + 一个空格。</summary>
    public const string Separator = ", ";

    /// <summary>单条流派的最大长度（字符）；超长内容多半是误粘贴，保存时截断。</summary>
    public const int MaxEntryLength = 80;

    /// <summary>流派字典的最大条目数，防止配置文件被异常数据撑大。</summary>
    public const int MaxEntries = 500;

    private static readonly char[] Separators = [',', ';', '，', '；'];

    /// <summary>把一段文本按逗号 / 分号拆成流派列表；去除空白项与首尾空格。</summary>
    public static IReadOnlyList<string> Split(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return [];
        }

        var parts = text.Split(
            Separators,
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return parts.Length == 0 ? [] : parts;
    }

    /// <summary>展开多个字段值（比如媒体库候选里的每条 Genre）为单个流派列表。</summary>
    public static IReadOnlyList<string> SplitMany(IEnumerable<string?>? values)
    {
        if (values is null)
        {
            return [];
        }

        var result = new List<string>();
        foreach (var value in values)
        {
            result.AddRange(Split(value));
        }

        return result;
    }

    /// <summary>用统一分隔符拼接流派，先按分隔符拆分单项，再按忽略大小写去重并保持首次出现的顺序。</summary>
    public static string Join(IEnumerable<string?>? values)
    {
        if (values is null)
        {
            return string.Empty;
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var parts = new List<string>();
        foreach (var value in values)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                continue;
            }

            foreach (var rawPart in Split(value))
            {
                var token = NormalizeEntry(rawPart);
                if (token.Length > 0 && seen.Add(token))
                {
                    parts.Add(token);
                }
            }
        }

        return string.Join(Separator, parts);
    }

    /// <summary>
    /// 单条流派的默认大小写：英文单词首字母大写（Hardcore、Future Bass），
    /// 其余字符保持原样。只在“快速加入字典”时使用，已保存的字典条目不会被强制改写，
    /// 因此用户可以把特定流派保留为小写（例如 dnb）。
    /// </summary>
    public static string DefaultCase(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var chars = value.Trim().ToCharArray();
        var atWordStart = true;
        for (var i = 0; i < chars.Length; i++)
        {
            var c = chars[i];
            if (char.IsWhiteSpace(c))
            {
                atWordStart = true;
                continue;
            }

            if (atWordStart && c is >= 'a' and <= 'z')
            {
                chars[i] = (char)(c - 'a' + 'A');
            }

            atWordStart = false;
        }

        return new string(chars);
    }

    /// <summary>
    /// 清洗单条流派：去掉首尾空白、把内部连续空白折叠为一个空格、限制最大长度。
    /// 不做大小写转换，保留用户已经习惯的写法。
    /// </summary>
    public static string NormalizeEntry(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var trimmed = value.Trim();
        var builder = new System.Text.StringBuilder(trimmed.Length);
        var previousWasSpace = false;
        foreach (var c in trimmed)
        {
            if (char.IsWhiteSpace(c))
            {
                if (!previousWasSpace)
                {
                    builder.Append(' ');
                }

                previousWasSpace = true;
            }
            else
            {
                builder.Append(c);
                previousWasSpace = false;
            }
        }

        var normalized = builder.ToString();
        return normalized.Length > MaxEntryLength
            ? normalized[..MaxEntryLength].TrimEnd()
            : normalized;
    }

    /// <summary>清洗整个流派列表：逐条清洗、忽略大小写去重、限制条目上限。</summary>
    public static List<string> NormalizeEntries(IEnumerable<string?>? values)
    {
        var result = new List<string>();
        if (values is null)
        {
            return result;
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var value in values)
        {
            var normalized = NormalizeEntry(value);
            if (normalized.Length == 0 || !seen.Add(normalized))
            {
                continue;
            }

            result.Add(normalized);
            if (result.Count >= MaxEntries)
            {
                break;
            }
        }

        return result;
    }

    /// <summary>光标所在的逗号分段（已去掉该段首尾空白）。 Length 为 0 表示该段还没有内容。</summary>
    public readonly record struct GenreToken(int Start, int Length, string Value);

    /// <summary>
    /// 取光标所在的流派分段。文本形如 <c>Hardcore, Future Bass</c> 时，
    /// 光标在 “Future” 里返回 “Future Bass”，这样补全只针对正在输入的那一个流派。
    /// </summary>
    public static bool TryGetTokenAt(string? text, int caret, out GenreToken token)
    {
        var source = text ?? string.Empty;
        var position = Math.Clamp(caret, 0, source.Length);
        var (start, end) = FindSegment(source, position);
        var (trimmedStart, trimmedLength) = TrimRange(source, start, end);
        token = new GenreToken(trimmedStart, trimmedLength, source.Substring(trimmedStart, trimmedLength));
        return true;
    }

    /// <summary>
    /// 只替换光标所在的流派分段，保留同一输入框里其它流派与统一分隔符。
    /// 返回替换后的完整文本，并通过 <paramref name="newCaret"/> 给出行尾光标位置。
    /// </summary>
    public static string ReplaceToken(string? text, int caret, string? value, out int newCaret)
    {
        var replacement = NormalizeEntry(value);
        var source = text ?? string.Empty;
        if (source.Length == 0)
        {
            newCaret = replacement.Length;
            return replacement;
        }

        var position = Math.Clamp(caret, 0, source.Length);
        var (targetStart, targetEnd) = FindSegment(source, position);

        var segments = new List<(int Start, int End)>();
        var segmentStart = 0;
        for (var i = 0; i <= source.Length; i++)
        {
            if (i == source.Length || IsSeparator(source[i]))
            {
                segments.Add((segmentStart, i));
                segmentStart = i + 1;
            }
        }

        // 目标分段可能因为光标停在逗号上而没有被精确匹配；退化为按位置取最近的一段。
        var targetIndex = segments.FindIndex(segment => segment.Start == targetStart && segment.End == targetEnd);
        if (targetIndex < 0)
        {
            targetIndex = segments.Count - 1;
        }

        var kept = new List<(string Token, bool IsTarget)>();
        var seen = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        int? caretAfterKeptIndex = null;
        for (var i = 0; i < segments.Count; i++)
        {
            var raw = source[segments[i].Start..segments[i].End];
            var token = i == targetIndex ? replacement : NormalizeEntry(raw);
            if (token.Length == 0)
            {
                continue;
            }

            if (seen.TryGetValue(token, out var existingIndex))
            {
                if (i == targetIndex)
                {
                    caretAfterKeptIndex = existingIndex;
                }

                continue;
            }

            seen[token] = kept.Count;
            kept.Add((token, i == targetIndex));
        }

        var builder = new System.Text.StringBuilder();
        var caretPosition = -1;
        for (var i = 0; i < kept.Count; i++)
        {
            if (i > 0)
            {
                builder.Append(Separator);
            }

            builder.Append(kept[i].Token);
            if (kept[i].IsTarget || caretAfterKeptIndex == i)
            {
                caretPosition = builder.Length;
            }
        }

        newCaret = caretPosition >= 0 ? caretPosition : builder.Length;
        return builder.ToString();
    }

    private static bool IsSeparator(char c) => c is ',' or ';' or '，' or '；';

    private static (int Start, int End) FindSegment(string source, int position)
    {
        var segmentStart = 0;
        for (var i = 0; i <= source.Length; i++)
        {
            if (i == source.Length || IsSeparator(source[i]))
            {
                // 光标正好停在逗号上时算前一段；停在逗号后（空格）时算下一段。
                if (position >= segmentStart && position <= i)
                {
                    return (segmentStart, i);
                }

                segmentStart = i + 1;
            }
        }

        return (source.Length, source.Length);
    }

    private static (int Start, int Length) TrimRange(string source, int start, int end)
    {
        var trimmedStart = start;
        while (trimmedStart < end && char.IsWhiteSpace(source[trimmedStart]))
        {
            trimmedStart++;
        }

        var trimmedEnd = end;
        while (trimmedEnd > trimmedStart && char.IsWhiteSpace(source[trimmedEnd - 1]))
        {
            trimmedEnd--;
        }

        return (trimmedStart, trimmedEnd - trimmedStart);
    }
}
