using System.Diagnostics;
using System.Text;
using Microsoft.Data.Sqlite;
using SmrutiBase;

/// <summary>
/// The database layer's own parts, which PocketBase has no tests for: writes that share a transaction (Core/WriteGate.cs),
/// the reading connections (Core/ReaderPool.cs) and the request log's queue (Core/LogQueue.cs). What they do to requests
/// is in tests/probe/write-group-probe.mjs and log-queue-probe.mjs; here are the cases a request can't bring about.
/// </summary>
static class DbChecks
{
    public static async Task Run(Action<bool, string> check)
    {
        var dir = Directory.CreateTempSubdirectory("dbchecks-").FullName;
        try
        {
            await WriteGroups(check, Path.Combine(dir, "groups.db"));
            Readers(check);
            LogEntries(check);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private static async Task WriteGroups(Action<bool, string> check, string path)
    {
        using var db = new Db(path);
        db.Exec("CREATE TABLE t (id INTEGER PRIMARY KEY, name TEXT UNIQUE, blob BLOB)");
        long Count(string where = "1")
        {
            using var lease = db.Read();
            using var cmd = Db.Command(lease.Connection, null, "SELECT COUNT(*) FROM t WHERE " + where);
            return (long)cmd.ExecuteScalar()!;
        }
        Task<int> Insert(string name, int size = 0) => db.WriteSmallAsync((c, tx) =>
        {
            using var cmd = Db.Command(c, tx, "INSERT INTO t (name, blob) VALUES ($n, zeroblob($s))");
            cmd.Parameters.AddWithValue("$n", name);
            cmd.Parameters.AddWithValue("$s", size);
            return cmd.ExecuteNonQuery();
        });
        // While a transaction holds the writer, the writes that come wait in one queue and form a group.
        async Task<List<Task<int>>> Queued(Func<IEnumerable<Task<int>>> writes)
        {
            var hold = new TaskCompletionSource();
            var holding = new TaskCompletionSource();
            var holder = db.TransactionAsync(async () => { holding.SetResult(); await hold.Task; return 0; });
            await holding.Task;
            var queued = writes().ToList();
            hold.SetResult();
            await holder;
            await Task.WhenAll(queued.Select(t => t.ContinueWith(_ => { }, TaskScheduler.Default)));
            return queued;
        }

        // one of a group fails: only its own changes are undone
        var results = await Queued(() => Enumerable.Range(0, 50).Select(i => Insert(i == 20 ? "n5" : "n" + i)));
        check(results.Count(t => t.IsCompletedSuccessfully && t.Result == 1) == 49, "WriteGate: 49 of 50 writes succeed");
        check(results[20].Exception?.InnerException is SqliteException { SqliteErrorCode: 19 }, "WriteGate: the duplicate gets the UNIQUE error");
        check(Count() == 49 && Count("name = 'n5'") == 1 && Count("name = 'n49'") == 1, "WriteGate: the others are stored");

        // a write that changes something and then throws leaves nothing
        results = await Queued(() => [Insert("a"), db.WriteSmallAsync<int>((c, tx) =>
        {
            using var cmd = Db.Command(c, tx, "INSERT INTO t (name) VALUES ('half')");
            cmd.ExecuteNonQuery();
            throw new InvalidOperationException("after the insert");
        }), Insert("b")]);
        check(results[1].Exception?.InnerException is InvalidOperationException && Count("name = 'half'") == 0 && Count("name IN ('a', 'b')") == 2, "WriteGate: a write that throws half-way is undone, its neighbours stay");

        // a transaction waits its turn between two groups, and sees the first
        var order = new List<string>();
        results = await Queued(() =>
        {
            var first = Insert("before");
            var whole = db.TransactionAsync(() =>
            {
                using var lease = db.Read();
                using var cmd = Db.Command(lease.Connection, null, "SELECT COUNT(*) FROM t WHERE name IN ('before', 'behind')");
                order.Add("transaction sees " + cmd.ExecuteScalar());
                return Task.FromResult(0);
            });
            return [first, whole, Insert("behind")];
        });
        check(order is ["transaction sees 1"] && Count("name IN ('before', 'behind')") == 2, "WriteGate: a transaction runs alone and in order: " + string.Join(", ", order));

        // a full disk in the middle of a group: every write either is stored or has an error, and the writer goes on
        long pages;
        using (var lease = db.Read())
        using (var cmd = Db.Command(lease.Connection, null, "PRAGMA page_count")) pages = (long)cmd.ExecuteScalar()!;
        db.Exec($"PRAGMA max_page_count = {pages + 20}");
        results = await Queued(() => Enumerable.Range(0, 40).Select(i => Insert("big" + i, 8_000)));
        var stored = results.Count(t => t.IsCompletedSuccessfully);
        check(stored < 40 && results.Where(t => !t.IsCompletedSuccessfully).All(t => t.Exception?.InnerException is SqliteException { SqliteErrorCode: 13 }), $"WriteGate: a full disk is an error of the writes it stopped ({stored} stored)");
        check(Count("name LIKE 'big%'") == stored && Enumerable.Range(0, 40).All(i => results[i].IsCompletedSuccessfully == (Count($"name = 'big{i}'") == 1)), "WriteGate: with a full disk, stored is what was answered");
        db.Exec("PRAGMA max_page_count = 1000000");
        check(await Insert("after") == 1 && Count("name = 'after'") == 1, "WriteGate: writes go on once there is room");
    }

    private static void Readers(Action<bool, string> check)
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
        check(ReferenceEquals(a, b) && opened == 1, "ReaderPool: the connection used last is used again");
        // a read inside a read on this thread doesn't wait, whatever the limit; no more than the limit are kept
        // (the fastest of three: one that waited would take 50 ms each time, a busy machine only now and then)
        var watch = new Stopwatch();
        var fastest = long.MaxValue;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            watch.Restart();
            SqliteConnection c = pool.Take(), d = pool.Take(), e = pool.Take();
            fastest = Math.Min(fastest, watch.ElapsedMilliseconds);
            check(pool.Count == 4, $"ReaderPool: nested reads get a connection each ({pool.Count} open)");
            foreach (var x in new[] { e, d, c }) pool.Return(x);
        }
        check(fastest < 40, $"ReaderPool: nested reads don't wait ({fastest} ms)");
        pool.Return(b);
        check(pool.Count == 2, $"ReaderPool: two are kept ({pool.Count})");

        // two threads hold both; the next read goes on once they count as slow (50 ms), and the ones after it don't wait
        opened = 0;
        var (release, holders) = HoldBoth(pool);
        watch.Restart();
        var late = pool.Take();
        var first = watch.ElapsedMilliseconds;
        pool.Return(late);
        check(first < 2_000 && opened == 1, $"ReaderPool: a read doesn't wait for two slow ones to end ({first} ms)");
        watch.Restart();
        for (var i = 0; i < 20; i++) pool.Return(pool.Take());
        check(watch.ElapsedMilliseconds < 500, $"ReaderPool: slow reads hold up nothing more (20 reads in {watch.ElapsedMilliseconds} ms)");
        release.Set();
        holders.ForEach(t => t.Join());
        check(pool.Count == 2, $"ReaderPool: two are kept again ({pool.Count})");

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
        check(taken, "ReaderPool: a waiting read takes the next free connection");

        // many threads at once: never more open than the limit while the reads are quick
        opened = 0;
        using var many = new ReaderPool(() => { Interlocked.Increment(ref opened); return new SqliteConnection("Data Source=:memory:"); }, 2);
        var threads = Enumerable.Range(0, 16).Select(_ => new Thread(() => { for (var i = 0; i < 500; i++) many.Return(many.Take()); })).ToList();
        threads.ForEach(t => t.Start());
        threads.ForEach(t => t.Join());
        check(many.Count <= 2, $"ReaderPool: 16 threads leave at most two open ({many.Count} open, {opened} opened)");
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

    private static void LogEntries(Action<bool, string> check)
    {
        using var queue = new LogQueue();
        var big = new string('x', 3 << 20); // larger than a block
        for (var i = 0; i < 10_000; i++) queue.Add(i % 9 - 4, Encoding.UTF8.GetBytes("message " + i + " é"), i == 5_000 ? Encoding.UTF8.GetBytes(big) : Encoding.UTF8.GetBytes($"{{\"n\":{i}}}"));
        check(queue.Count == 10_000 && queue.Bytes > 3 << 20, "LogQueue: counts what waits");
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
        check(n == 10_000 && wrong == 0, $"LogQueue: every entry comes back in order ({n}, {wrong} wrong)");
        check(queue is { Count: 0, Bytes: 0 }, "LogQueue: empty again");
    }
}
