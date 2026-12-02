namespace EchoGarage.Core.Services;

/// <summary>
/// 临时插队播放队列（纯内存 FIFO + 插队，用于「下一首播放」与「添加到播放队列」）。
/// 队列只保存规范化后的非空路径，不持久化到数据库。
/// </summary>
public sealed class PlayQueue
{
    private readonly List<string> _items = [];

    /// <summary>队列中等待播放的曲目数量。</summary>
    public int Count => _items.Count;

    /// <summary>当前队列条目的只读视图（按出队先后顺序）。</summary>
    public IReadOnlyList<string> Items => _items.AsReadOnly();

    /// <summary>
    /// 把一组曲目插队到队列最前方（保持传入顺序，紧接着当前曲目之后依次播放）。
    /// 空白路径会被忽略。
    /// </summary>
    public void EnqueueNext(IEnumerable<string> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        var normalized = NormalizeItems(paths);
        if (normalized.Count == 0)
        {
            return;
        }

        _items.InsertRange(0, normalized);
    }

    /// <summary>把一组曲目追加到队列末尾（保持传入顺序）。空白路径会被忽略。</summary>
    public void EnqueueLast(IEnumerable<string> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        var normalized = NormalizeItems(paths);
        if (normalized.Count == 0)
        {
            return;
        }

        _items.AddRange(normalized);
    }

    /// <summary>取出队首曲目路径；队列为空时返回 false。</summary>
    public bool TryDequeueNext(out string path)
    {
        if (_items.Count == 0)
        {
            path = string.Empty;
            return false;
        }

        path = _items[0];
        _items.RemoveAt(0);
        return true;
    }

    /// <summary>按索引移除队列中的某一项；越界返回 false。</summary>
    public bool RemoveAt(int index)
    {
        if ((uint)index >= (uint)_items.Count)
        {
            return false;
        }

        _items.RemoveAt(index);
        return true;
    }

    /// <summary>清空全部待播插队曲目。</summary>
    public void Clear() => _items.Clear();

    private static List<string> NormalizeItems(IEnumerable<string> paths)
    {
        var result = new List<string>();
        foreach (var raw in paths)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            result.Add(PathUtil.TryNormalize(raw, out var normalized) ? normalized : raw.Trim());
        }

        return result;
    }
}
