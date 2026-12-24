using System.Diagnostics;
using Microsoft.Data.Sqlite;

namespace SmrutiBase.Tests;

/// <summary>The reading connections (Core/ReaderPool.cs). It measures waits, so nothing else runs beside it.</summary>
[Collection(Timing.Alone)]
public class ReaderPoolTests
{
    [Fact]
    public void Quick_reads_share_the_limit_and_slow_ones_hold_nothing_up()
    {
        var opened = 0;
        using var pool = new ReaderPool(() =>
        {
            Interlocked.Increment(ref opened);
            return new SqliteConnection("Data Source=:memory:");
        }, 2);

        var a = pool.Take();
        pool.Return(a);
        var b = pool.Take();
        Assert.True(ReferenceEquals(a, b) && opened == 1, "ReaderPool: the connection used last is used again");
        // a read inside a read on this thread doesn't wait, whatever the limit; no more than the limit are kept
        // (the fastest of three: one that waited would take 50 ms each time, a busy machine only now and then)
        var watch = new Stopwatch();
        var fastest = long.MaxValue;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            watch.Restart();
            SqliteConnection c = pool.Take(), d = pool.Take(), e = pool.Take();
            fastest = Math.Min(fastest, watch.ElapsedMilliseconds);
            Assert.True(pool.Count == 4, $"ReaderPool: nested reads get a connection each ({pool.Count} open)");
            foreach (var x in new[] { e, d, c }) pool.Return(x);
        }
        Assert.True(fastest < 40, $"ReaderPool: nested reads don't wait ({fastest} ms)");
        pool.Return(b);
        Assert.True(pool.Count == 2, $"ReaderPool: two are kept ({pool.Count})");

        // two threads hold both; the next read goes on once they count as slow (50 ms), and the ones after it don't wait
        opened = 0;
        var (release, holders) = HoldBoth(pool);
        watch.Restart();
        var late = pool.Take();
        var first = watch.ElapsedMilliseconds;
        pool.Return(late);
        Assert.True(first < 2_000 && opened == 1, $"ReaderPool: a read doesn't wait for two slow ones to end ({first} ms)");
        watch.Restart();
        for (var i = 0; i < 20; i++) pool.Return(pool.Take());
        Assert.True(watch.ElapsedMilliseconds < 500, $"ReaderPool: slow reads hold up nothing more (20 reads in {watch.ElapsedMilliseconds} ms)");
        release.Set();
        holders.ForEach(t => t.Join());
        Assert.True(pool.Count == 2, $"ReaderPool: two are kept again ({pool.Count})");

        // one that is given back goes to the one that waits (again when a busy machine let the 50 ms pass)
        var taken = false;
        for (var attempt = 0; attempt < 5 && !taken; attempt++)
        {
            (release, holders) = HoldBoth(pool);
            var before = opened;
            var waiting = new Thread(() => pool.Return(pool.Take()));
            waiting.Start();
            Thread.Sleep(5);
            release.Set();
            waiting.Join();
            holders.ForEach(t => t.Join());
            taken = opened == before;
        }
        Assert.True(taken, "ReaderPool: a waiting read takes the next free connection");

        // many threads at once: never more open than the limit while the reads are quick
        opened = 0;
        using var many = new ReaderPool(() => { Interlocked.Increment(ref opened); return new SqliteConnection("Data Source=:memory:"); }, 2);
        var threads = Enumerable.Range(0, 16).Select(_ => new Thread(() => { for (var i = 0; i < 500; i++) many.Return(many.Take()); })).ToList();
        threads.ForEach(t => t.Start());
        threads.ForEach(t => t.Join());
        Assert.True(many.Count <= 2, $"ReaderPool: 16 threads leave at most two open ({many.Count} open, {opened} opened)");
    }

    // Two threads that hold a connection each until the event is set.
    private static (ManualResetEventSlim Release, List<Thread> Holders) HoldBoth(ReaderPool pool)
    {
        var release = new ManualResetEventSlim();
        using var held = new CountdownEvent(2);
        var holders = Enumerable.Range(0, 2).Select(_ => new Thread(() =>
        {
            var mine = pool.Take();
            held.Signal();
            release.Wait();
            pool.Return(mine);
        })).ToList();
        holders.ForEach(t => t.Start());
        held.Wait();
        return (release, holders);
    }
}
