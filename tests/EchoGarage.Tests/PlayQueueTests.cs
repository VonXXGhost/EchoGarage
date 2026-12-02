using EchoGarage.Core.Services;

namespace EchoGarage.Tests;

public sealed class PlayQueueTests
{
    [Fact]
    public void EnqueueLast_AppendsNormalizedPathsInOrder()
    {
        var queue = new PlayQueue();
        var a = Path.Combine(Path.GetTempPath(), "Demo Album", "01.wav");
        var b = Path.Combine(Path.GetTempPath(), "Demo Album", "02.wav");

        queue.EnqueueLast([$"  \"{a}\"  ", "   ", string.Empty, b.Replace('\\', '/')]);

        Assert.Equal(2, queue.Count);
        Assert.Equal([PathUtil.Normalize(a), PathUtil.Normalize(b)], queue.Items);
    }

    [Fact]
    public void EnqueueNext_PrependsBatchInInputOrder()
    {
        var queue = new PlayQueue();
        var existing = Path.Combine(Path.GetTempPath(), "Demo Album", "03.wav");
        var first = Path.Combine(Path.GetTempPath(), "Demo Album", "01.wav");
        var second = Path.Combine(Path.GetTempPath(), "Demo Album", "02.wav");

        queue.EnqueueLast([existing]);
        queue.EnqueueNext([first, " ", second]);

        Assert.Equal(3, queue.Count);
        Assert.Equal(
            [PathUtil.Normalize(first), PathUtil.Normalize(second), PathUtil.Normalize(existing)],
            queue.Items);
    }

    [Fact]
    public void TryDequeueNext_PopsInFifoOrderUntilEmpty()
    {
        var queue = new PlayQueue();
        var first = Path.Combine(Path.GetTempPath(), "Demo Album", "01.wav");
        var second = Path.Combine(Path.GetTempPath(), "Demo Album", "02.wav");
        queue.EnqueueLast([first, second]);

        Assert.True(queue.TryDequeueNext(out var p1));
        Assert.Equal(PathUtil.Normalize(first), p1);
        Assert.True(queue.TryDequeueNext(out var p2));
        Assert.Equal(PathUtil.Normalize(second), p2);
        Assert.False(queue.TryDequeueNext(out var p3));
        Assert.Equal(string.Empty, p3);
        Assert.Equal(0, queue.Count);
    }

    [Fact]
    public void RemoveAtAndClear_HandleValidAndOutOfRangeIndexes()
    {
        var queue = new PlayQueue();
        var a = Path.Combine(Path.GetTempPath(), "Demo Album", "01.wav");
        var b = Path.Combine(Path.GetTempPath(), "Demo Album", "02.wav");
        var c = Path.Combine(Path.GetTempPath(), "Demo Album", "03.wav");
        queue.EnqueueLast([a, b, c]);

        Assert.False(queue.RemoveAt(-1));
        Assert.False(queue.RemoveAt(3));
        Assert.True(queue.RemoveAt(1));
        Assert.Equal([PathUtil.Normalize(a), PathUtil.Normalize(c)], queue.Items);

        queue.Clear();
        Assert.Equal(0, queue.Count);
        Assert.Empty(queue.Items);
    }
}
