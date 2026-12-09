namespace EchoGarage.Core.Services;

/// <summary>
/// 标签编辑补全的匹配规则：在内存中对候选值做前缀/包含匹配。
/// 候选项来自仓储查询（已按使用频率降序），这里保持该顺序：
/// 先列前缀命中的值，再列仅包含命中的值，同类之间保持原顺序。
/// 逻辑放在 Core 里以便单元测试，UI 层只负责显示与键盘交互。
/// </summary>
public static class TagSuggestionMatcher
{
    public const int DefaultLimit = 10;

    /// <param name="candidates">
    /// 候选值列表，通常已按出现频率降序排列；可能包含空白/重复项，这里会过滤与去重。
    /// </param>
    /// <param name="input">当前输入框文本；空白输入返回空列表（不主动弹候选框）。</param>
    /// <param name="limit">最多返回条数。</param>
    public static IReadOnlyList<string> Match(
        IReadOnlyList<string> candidates,
        string? input,
        int limit = DefaultLimit) =>
        MatchWithPriority(candidates, [], input, limit);

    /// <summary>
    /// 两级候选匹配：先返回 <paramref name="primary"/> 的前缀命中与包含命中，
    /// 再补充 <paramref name="secondary"/> 中尚未重复的值。流派字段用它在
    /// 流派字典与媒体库历史值之间保持“字典优先”的展示顺序。
    /// </summary>
    public static IReadOnlyList<string> MatchWithPriority(
        IReadOnlyList<string> primary,
        IReadOnlyList<string> secondary,
        string? input,
        int limit = DefaultLimit)
    {
        var query = input?.Trim() ?? string.Empty;
        if (limit <= 0 || query.Length == 0 || (primary.Count == 0 && secondary.Count == 0))
        {
            return [];
        }

        var results = new List<string>(Math.Min(limit, 16));
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 字典优先：primary 的两轮匹配都排在 secondary 之前。
        AddMatches(primary, prefixOnly: true);
        AddMatches(primary, prefixOnly: false);
        AddMatches(secondary, prefixOnly: true);
        AddMatches(secondary, prefixOnly: false);
        return results;

        void AddMatches(IReadOnlyList<string> source, bool prefixOnly)
        {
            foreach (var candidate in source)
            {
                if (results.Count >= limit)
                {
                    return;
                }

                var value = candidate?.Trim() ?? string.Empty;
                if (value.Length == 0)
                {
                    continue;
                }

                var matched = prefixOnly
                    ? value.StartsWith(query, StringComparison.OrdinalIgnoreCase)
                    : value.Contains(query, StringComparison.OrdinalIgnoreCase);
                if (!matched)
                {
                    continue;
                }

                if (seen.Add(value))
                {
                    results.Add(value);
                }
            }
        }
    }
}
