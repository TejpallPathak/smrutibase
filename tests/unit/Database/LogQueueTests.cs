using System.Text;

namespace SmrutiBase.Tests;

/// <summary>The request log's queue (Core/LogQueue.cs).</summary>
public class LogQueueTests
{
    [Fact]
    public void Every_entry_comes_back_in_order()
    {
        using var queue = new LogQueue();
        var big = new string('x', 3 << 20); // larger than a block
        for (var i = 0; i < 10_000; i++) queue.Add(i % 9 - 4, Encoding.UTF8.GetBytes("message " + i + " é"), i == 5_000 ? Encoding.UTF8.GetBytes(big) : Encoding.UTF8.GetBytes($"{{\"n\":{i}}}"));
        Assert.True(queue.Count == 10_000 && queue.Bytes > 3 << 20, "LogQueue: counts what waits");
        int n = 0, wrong = 0;
        long last = 0;
        while (queue.Take() is { } block)
        {
            for (var at = 0; LogQueue.Next(block, ref at, out var e); n++)
            {
                if (e.Level != n % 9 - 4 || Encoding.UTF8.GetString(e.Message) != "message " + n + " é" || Encoding.UTF8.GetString(e.Data) != (n == 5_000 ? big : $"{{\"n\":{n}}}") || e.Created < last) wrong++;
                last = e.Created;
            }
            queue.Free(block);
        }
        Assert.True(n == 10_000 && wrong == 0, $"LogQueue: every entry comes back in order ({n}, {wrong} wrong)");
        Assert.True(queue is { Count: 0, Bytes: 0 }, "LogQueue: empty again");
    }
}
