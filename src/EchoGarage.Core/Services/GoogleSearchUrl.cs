using System.Globalization;
using System.Text;

namespace EchoGarage.Core.Services;

/// <summary>
/// Web 标签搜索无结果时的 Google 兜底链接。
/// Google 会把连字符当成排除语法（例如 <c>artist -album</c> 会排除 album），
/// 因此先把关键词中的连字符换成空格，再交给浏览器搜索。
/// </summary>
public static class GoogleSearchUrl
{
    /// <summary>Google 搜索地址模板，参数为已转义的关键词。</summary>
    public const string SearchUrlFormat = "https://www.google.com/search?q={0}";

    /// <summary>
    /// 把关键词整理成可交给 Google 的形式：去掉连字符（换成空格以保留分词边界），
    /// 折叠连续空白并去掉首尾空白；没有有效内容时返回空串。
    /// </summary>
    public static string NormalizeKeyword(string? keyword)
    {
        if (string.IsNullOrWhiteSpace(keyword))
        {
            return string.Empty;
        }

        var builder = new StringBuilder(keyword.Length);
        var pendingSpace = false;
        foreach (var character in keyword)
        {
            // 半角连字符 + 视觉等价的全角 / Unicode 连字符；破折号（— –）不是排除语法，保留。
            if (character is '-' or '\u2010' or '\u2011' or '\uFF0D' || char.IsWhiteSpace(character))
            {
                pendingSpace = builder.Length > 0;
                continue;
            }

            if (pendingSpace)
            {
                builder.Append(' ');
                pendingSpace = false;
            }

            builder.Append(character);
        }

        return builder.ToString();
    }

    /// <summary>生成 Google 搜索地址；关键词没有有效内容时返回空串。</summary>
    public static string Build(string? keyword)
    {
        var term = NormalizeKeyword(keyword);
        return term.Length == 0
            ? string.Empty
            : string.Format(CultureInfo.InvariantCulture, SearchUrlFormat, Uri.EscapeDataString(term));
    }
}
