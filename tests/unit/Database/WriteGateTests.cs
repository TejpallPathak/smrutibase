using Microsoft.Data.Sqlite;

namespace SmrutiBase.Tests;

/// <summary>
/// Writes that share a transaction (Core/WriteGate.cs). What it does to requests is in tests/probe/write-group-probe.mjs;
/// here are the cases a request can't bring about.
/// </summary>
public class WriteGateTests
{
    [Fact]
    public async Task Queued_writes_share_a_transaction_and_fail_alone()
    {
        using var dir = new TempDir();
        using var db = new Db(dir.File("groups.db"));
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
        Assert.True(results.Count(t => t.IsCompletedSuccessfully && t.Result == 1) == 49, "WriteGate: 49 of 50 writes succeed");
        Assert.True(results[20].Exception?.InnerException is SqliteException { SqliteErrorCode: 19 }, "WriteGate: the duplicate gets the UNIQUE error");
        Assert.True(Count() == 49 && Count("name = 'n5'") == 1 && Count("name = 'n49'") == 1, "WriteGate: the others are stored");

        // a write that changes something and then throws leaves nothing
        results = await Queued(() => [Insert("a"), db.WriteSmallAsync<int>((c, tx) =>
        {
            using var cmd = Db.Command(c, tx, "INSERT INTO t (name) VALUES ('half')");
            cmd.ExecuteNonQuery();
            throw new InvalidOperationException("after the insert");
        }), Insert("b")]);
        Assert.True(results[1].Exception?.InnerException is InvalidOperationException && Count("name = 'half'") == 0 && Count("name IN ('a', 'b')") == 2, "WriteGate: a write that throws half-way is undone, its neighbours stay");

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
        Assert.True(order is ["transaction sees 1"] && Count("name IN ('before', 'behind')") == 2, "WriteGate: a transaction runs alone and in order: " + string.Join(", ", order));

        // a full disk in the middle of a group: every write either is stored or has an error, and the writer goes on
        long pages;
        using (var lease = db.Read())
        using (var cmd = Db.Command(lease.Connection, null, "PRAGMA page_count")) pages = (long)cmd.ExecuteScalar()!;
        db.Exec($"PRAGMA max_page_count = {pages + 20}");
        results = await Queued(() => Enumerable.Range(0, 40).Select(i => Insert("big" + i, 8_000)));
        var stored = results.Count(t => t.IsCompletedSuccessfully);
        Assert.True(stored < 40 && results.Where(t => !t.IsCompletedSuccessfully).All(t => t.Exception?.InnerException is SqliteException { SqliteErrorCode: 13 }), $"WriteGate: a full disk is an error of the writes it stopped ({stored} stored)");
        Assert.True(Count("name LIKE 'big%'") == stored && Enumerable.Range(0, 40).All(i => results[i].IsCompletedSuccessfully == (Count($"name = 'big{i}'") == 1)), "WriteGate: with a full disk, stored is what was answered");
        db.Exec("PRAGMA max_page_count = 1000000");
        Assert.True(await Insert("after") == 1 && Count("name = 'after'") == 1, "WriteGate: writes go on once there is room");
    }
}
