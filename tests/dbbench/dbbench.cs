#:property TargetFramework=net11.0
#:property PublishAot=false
#:property Nullable=enable
#:property ServerGarbageCollection=true
#:package Microsoft.Data.Sqlite@11.0.1
#:package Turso.Data.Sqlite.Provider@0.8.3
#:package FirebirdSql.Data.FirebirdClient@10.3.4
#:package LiteDB@5.0.21
#:package DuckDB.NET.Data.Full@1.5.6.1

// Embedded-database comparison for a PocketBase-style backend: the same OLTP workload
// (one transaction per request, like a record create/update) against every engine that can ship inside one app.
// The parent process runs each engine in its own child process (clean memory, no shared native state),
// in interleaved rounds, and prints medians.
//   dotnet run tests/dbbench/dbbench.cs -- [--rounds=3] [--seconds=3] [--firebird=<dir with fbclient>] [--only=a,b] [--out=x.json]
using System.Collections.Concurrent;
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Threading.Channels;

var opts = args.Where(a => a.StartsWith("--")).Select(a => a[2..].Split('=', 2)).ToDictionary(p => p[0], p => p.Length > 1 ? p[1] : "true");
var seconds = double.Parse(opts.GetValueOrDefault("seconds", "3"), CultureInfo.InvariantCulture);
const int SeedRows = 20_000, Owners = 100;

if (opts.TryGetValue("child", out var childEngine))
{
    // ---- Child: one engine, one round. Prints one JSON line. ----
    var dir = Directory.CreateTempSubdirectory("dbbench-").FullName;
    try
    {
        var result = new Dictionary<string, double>();
        using (var eng = Engines.Create(childEngine, dir, opts))
        {
            var sw = Stopwatch.StartNew();
            eng.Seed(SeedRows, Owners);
            result["seed 20k rows (one txn) ms"] = sw.Elapsed.TotalMilliseconds;
            eng.Flush();
            result["disk after seed MB"] = DirSize(dir) / 1048576.0;
            var workloads = new (string Name, int Threads, Op Kind)[]
            {
                ("insert, 1 writer", 1, Op.Insert), ("insert, 8 writers", 8, Op.Insert),
                ("insert, 32 writers", 32, Op.Insert), ("insert, 64 writers", 64, Op.Insert),
                ("update random row, 32 writers", 32, Op.Update),
                ("read by id, 32 readers", 32, Op.ReadById),
                ("list 20 by owner, 32 readers", 32, Op.List),
                ("mixed 90% list / 10% insert, 32 threads", 32, Op.Mixed),
            };
            long inserted = 0;
            foreach (var (name, threads, kind) in workloads)
            {
                var r = Runner.Run(eng, threads, kind, seconds, Owners);
                result[$"{name}: ops/s"] = r.OpsPerSec;
                result[$"{name}: p50 ms"] = r.P50;
                result[$"{name}: p99 ms"] = r.P99;
                if (r.Retries > 0 || kind is Op.Update) result[$"{name}: conflict retries"] = r.Retries;
                if (r.Errors > 0) result[$"{name}: errors"] = r.Errors;
                inserted += r.Inserted;
            }
            var count = eng.Count();
            result["rows lost (expected - counted)"] = SeedRows + inserted - count;
            eng.Flush();
            result["disk after run MB"] = DirSize(dir) / 1048576.0;
        }
        result["peak working set MB"] = Process.GetCurrentProcess().PeakWorkingSet64 / 1048576.0;
        Console.WriteLine("RESULT " + JsonSerializer.Serialize(result));
    }
    finally
    {
        GC.Collect(); GC.WaitForPendingFinalizers();
        try { Directory.Delete(dir, true); } catch { /* a native lib may still hold a handle; temp dir is cleaned by the OS */ }
    }
    return;
}

// ---- Parent: interleave engines across rounds, medians. ----
var rounds = int.Parse(opts.GetValueOrDefault("rounds", "3"));
var engines = Engines.All.Where(e => !opts.ContainsKey("only") || opts["only"].Split(',').Contains(e)).ToList();
if (!opts.ContainsKey("firebird")) engines.RemoveAll(e => e.StartsWith("firebird"));
Console.WriteLine($"Machine: {Environment.ProcessorCount} logical CPUs, {System.Runtime.InteropServices.RuntimeInformation.OSDescription}, {System.Runtime.InteropServices.RuntimeInformation.OSArchitecture}");
Console.WriteLine($"Engines: {string.Join(", ", engines)}; {rounds} rounds x {seconds}s per workload; fresh database per engine per round");
var runs = engines.ToDictionary(e => e, _ => new List<Dictionary<string, double>>());
var self = Environment.ProcessPath!;
for (var round = 0; round < rounds; round++)
{
    // Rotate the order each round so no engine always runs first (cold disk cache) or last.
    var order = engines.Skip(round % engines.Count).Concat(engines.Take(round % engines.Count)).ToList();
    foreach (var e in order)
    {
        Console.Write($"round {round + 1}: {e,-34}");
        var psi = new ProcessStartInfo(self) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        psi.ArgumentList.Add($"--child={e}");
        psi.ArgumentList.Add($"--seconds={seconds.ToString(CultureInfo.InvariantCulture)}");
        if (opts.TryGetValue("firebird", out var fb)) psi.ArgumentList.Add($"--firebird={Path.GetFullPath(fb)}");
        using var p = Process.Start(psi)!;
        var stderr = p.StandardError.ReadToEndAsync();
        var stdout = await p.StandardOutput.ReadToEndAsync();
        await p.WaitForExitAsync();
        var line = stdout.Split('\n').FirstOrDefault(l => l.StartsWith("RESULT "));
        if (line is null)
        {
            Console.WriteLine($" FAILED (exit {p.ExitCode})\n{stdout}\n{await stderr}");
            continue;
        }
        var res = JsonSerializer.Deserialize<Dictionary<string, double>>(line[7..])!;
        runs[e].Add(res);
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $" insert x32 {res["insert, 32 writers: ops/s"],9:N0}/s  mixed {res["mixed 90% list / 10% insert, 32 threads: ops/s"],9:N0}/s  lost {res["rows lost (expected - counted)"]}"));
    }
}

var metrics = runs.Values.SelectMany(l => l).SelectMany(d => d.Keys).Distinct().ToList();
var ok = engines.Where(e => runs[e].Count > 0).ToList();
Console.WriteLine($"\n| Metric (median of {rounds}) | " + string.Join(" | ", ok) + " |");
Console.WriteLine("|---|" + string.Concat(ok.Select(_ => "---|")));
foreach (var m in metrics)
{
    var cells = ok.Select(e =>
    {
        var vals = runs[e].Where(d => d.ContainsKey(m)).Select(d => d[m]).Order().ToList();
        if (vals.Count == 0) return "-";
        var med = vals[vals.Count / 2];
        return m.Contains("ops/s") || m.Contains("retries") || m.Contains("lost") || m.Contains("errors") ? med.ToString("N0", CultureInfo.InvariantCulture) : med.ToString("0.00", CultureInfo.InvariantCulture);
    });
    Console.WriteLine($"| {m} | " + string.Join(" | ", cells) + " |");
}
if (opts.TryGetValue("out", out var outPath))
    File.WriteAllText(outPath, JsonSerializer.Serialize(new { machine = Environment.ProcessorCount, rounds, seconds, runs }, new JsonSerializerOptions { WriteIndented = true }));

static long DirSize(string d) => new DirectoryInfo(d).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => { try { return f.Length; } catch { return 0; } });

enum Op { Insert, Update, ReadById, List, Mixed }

/// <summary>Per-thread handle: owns a connection (or shares one) and does single operations.</summary>
interface IWorker : IDisposable
{
    /// <returns>Number of conflict retries the operation needed.</returns>
    int Insert(string id, string owner, string title, string created);
    int Update(string id, string title);
    bool ReadById(string id);
    int List(string owner);
}

interface IEngine : IDisposable
{
    void Seed(int rows, int owners);
    IWorker NewWorker();
    long Count();
    /// <summary>Checkpoint logs into the main file so disk size compares like for like.</summary>
    void Flush() { }
}

record RunResult(double OpsPerSec, double P50, double P99, long Retries, long Errors, long Inserted);

static class Runner
{
    public static RunResult Run(IEngine eng, int threads, Op kind, double seconds, int owners)
    {
        var workers = Enumerable.Range(0, threads).Select(_ => eng.NewWorker()).ToList();
        var lat = new List<double>[threads];
        long ops = 0, retries = 0, errors = 0, inserted = 0;
        var stop = false;
        using var start = new Barrier(threads + 1);
        var ts = new Thread[threads];
        for (var t = 0; t < threads; t++)
        {
            var ti = t;
            ts[t] = new Thread(() =>
            {
                var w = workers[ti];
                var rnd = new Random(ti * 7919 + (int)kind);
                var mine = lat[ti] = new List<double>(100_000);
                long myOps = 0, myRetries = 0, myErrors = 0, myInserted = 0;
                start.SignalAndWait();
                while (!Volatile.Read(ref stop))
                {
                    var t0 = Stopwatch.GetTimestamp();
                    try
                    {
                        var op = kind == Op.Mixed ? (rnd.Next(10) == 0 ? Op.Insert : Op.List) : kind;
                        switch (op)
                        {
                            case Op.Insert:
                                myRetries += w.Insert(Ids.New(), Ids.Owner(rnd.Next(owners)), "note " + myOps, DateTime.UtcNow.ToString("O"));
                                myInserted++;
                                break;
                            case Op.Update: myRetries += w.Update(Ids.Seeded(rnd.Next(20_000)), "updated " + myOps); break;
                            case Op.ReadById: if (!w.ReadById(Ids.Seeded(rnd.Next(20_000)))) myErrors++; break;
                            case Op.List: w.List(Ids.Owner(rnd.Next(owners))); break;
                        }
                        myOps++;
                        mine.Add(Stopwatch.GetElapsedTime(t0).TotalMilliseconds);
                    }
                    catch (Exception ex)
                    {
                        if (myErrors++ == 0) Console.Error.WriteLine($"[{kind} x{threads}] {ex.GetType().Name}: {ex.Message}");
                    }
                }
                Interlocked.Add(ref ops, myOps); Interlocked.Add(ref retries, myRetries);
                Interlocked.Add(ref errors, myErrors); Interlocked.Add(ref inserted, myInserted);
            }) { IsBackground = true };
            ts[t].Start();
        }
        start.SignalAndWait();
        var sw = Stopwatch.StartNew();
        Thread.Sleep(TimeSpan.FromSeconds(seconds));
        Volatile.Write(ref stop, true);
        foreach (var t in ts) t.Join();
        var elapsed = sw.Elapsed.TotalSeconds;
        foreach (var w in workers) w.Dispose();
        var all = lat.SelectMany(l => l).Order().ToArray();
        double Pct(double q) => all.Length == 0 ? double.NaN : all[Math.Min(all.Length - 1, (int)(q * all.Length))];
        return new RunResult(ops / elapsed, Pct(0.50), Pct(0.99), retries, errors, inserted);
    }
}

static class Ids
{
    private static long _n;
    public static string New() => "n" + Interlocked.Increment(ref _n).ToString("x14");
    public static string Seeded(int i) => "s" + i.ToString("x14");
    public static string Owner(int i) => "u" + i.ToString("x14");
}

static class Engines
{
    public static readonly string[] All =
    [
        "sqlite-wal-normal-1writer",      // SmrutiBase/PocketBase design: one writer connection behind a lock
        "sqlite-wal-full-1writer",        // same, fsync on every commit
        "sqlite-wal-normal-groupcommit",  // writer thread batches waiting writes into one transaction
        "sqlite-wal-normal-naive",        // every thread its own connection + busy_timeout (common mistake)
        "turso-wal-1writer",
        "turso-mvcc-concurrent",          // BEGIN CONCURRENT, row-level conflict detection
        "turso-mvcc-concurrent-cap8",     // same, at most 8 writers inside the engine at once
        "firebird-embedded",              // multi-writer MVCC, forced writes on (fsync per commit, default)
        "litedb",
        "duckdb",
    ];

    public static IEngine Create(string name, string dir, Dictionary<string, string> opts) => name switch
    {
        "sqlite-wal-normal-1writer" => new SqliteEngine(dir, "NORMAL", SqliteEngine.Mode.OneWriter),
        "sqlite-wal-full-1writer" => new SqliteEngine(dir, "FULL", SqliteEngine.Mode.OneWriter),
        "sqlite-wal-normal-groupcommit" => new SqliteEngine(dir, "NORMAL", SqliteEngine.Mode.GroupCommit),
        "sqlite-wal-normal-naive" => new SqliteEngine(dir, "NORMAL", SqliteEngine.Mode.Naive),
        "turso-wal-1writer" => new TursoEngine(dir, mvcc: false),
        "turso-mvcc-concurrent" => new TursoEngine(dir, mvcc: true),
        "turso-mvcc-concurrent-cap8" => new TursoEngine(dir, mvcc: true, cap: 8),
        "firebird-embedded" => new FirebirdEngine(dir, opts["firebird"]),
        "litedb" => new LiteDbEngine(dir),
        "duckdb" => new DuckDbEngine(dir),
        _ => throw new ArgumentException("unknown engine " + name),
    };
}

/// <summary>Prepared commands on one ADO.NET connection.</summary>
sealed class AdoCommands : IDisposable
{
    public readonly DbConnection Conn;
    private readonly DbCommand _insert, _update, _byId, _list;

    /// <param name="p">Parameter marker in SQL ($ or @).</param>
    /// <param name="markerInName">Whether the provider wants the marker in ParameterName (DuckDB.NET does not).</param>
    public AdoCommands(DbConnection conn, string p, string listSql, bool markerInName = true)
    {
        Conn = conn;
        _insert = Make($"INSERT INTO notes (id, owner, title, body, created) VALUES ({p}id, {p}owner, {p}title, {p}body, {p}created)", "id", "owner", "title", "body", "created");
        _update = Make($"UPDATE notes SET title = {p}title WHERE id = {p}id", "title", "id");
        _byId = Make($"SELECT id, owner, title, body, created FROM notes WHERE id = {p}id", "id");
        _list = Make(listSql.Replace("@", p), "owner");

        DbCommand Make(string sql, params string[] names)
        {
            var c = conn.CreateCommand();
            c.CommandText = sql;
            foreach (var n in names)
            {
                var prm = c.CreateParameter();
                prm.ParameterName = markerInName ? p + n : n;
                prm.Value = "";
                c.Parameters.Add(prm);
            }
            return c;
        }
    }

    public DbTransaction? Tx { set { _insert.Transaction = value; _update.Transaction = value; } }
    public DbTransaction? ReadTx { set { _byId.Transaction = value; _list.Transaction = value; } }

    public void Insert(string id, string owner, string title, string created)
    {
        _insert.Parameters[0].Value = id; _insert.Parameters[1].Value = owner; _insert.Parameters[2].Value = title;
        _insert.Parameters[3].Value = Body.Text; _insert.Parameters[4].Value = created;
        _insert.ExecuteNonQuery();
    }

    public int Update(string id, string title)
    {
        _update.Parameters[0].Value = title; _update.Parameters[1].Value = id;
        return _update.ExecuteNonQuery();
    }

    public bool ReadById(string id)
    {
        _byId.Parameters[0].Value = id;
        using var r = _byId.ExecuteReader();
        if (!r.Read()) return false;
        _ = r.GetString(2); _ = r.GetString(3);
        return true;
    }

    public int List(string owner)
    {
        _list.Parameters[0].Value = owner;
        using var r = _list.ExecuteReader();
        var n = 0;
        while (r.Read()) { _ = r.GetString(1); n++; }
        return n;
    }

    public void Dispose()
    {
        _insert.Dispose(); _update.Dispose(); _byId.Dispose(); _list.Dispose();
        Conn.Dispose();
    }
}

static class Body
{
    // A realistic note body (~300 bytes).
    public const string Text = "Lorem ipsum dolor sit amet, consectetur adipiscing elit. Sed do eiusmod tempor incididunt ut labore et dolore magna aliqua. Ut enim ad minim veniam, quis nostrud exercitation ullamco laboris nisi ut aliquip ex ea commodo consequat. Duis aute irure dolor in reprehenderit in voluptate velit esse cillum dolore eu fugiat.";
    public const string SqlTable = "CREATE TABLE notes (id TEXT PRIMARY KEY NOT NULL, owner TEXT NOT NULL, title TEXT NOT NULL, body TEXT, created TEXT NOT NULL)";
    public const string SqlIndex = "CREATE INDEX idx_notes_owner ON notes (owner, created)";
    public const string SqlList = "SELECT id, title, created FROM notes WHERE owner = @owner ORDER BY created DESC LIMIT 20";

    public static void SeedAdo(AdoCommands c, Func<DbTransaction> begin, int rows, int owners)
    {
        using var tx = begin();
        c.Tx = tx;
        var t0 = DateTime.UtcNow.AddDays(-30);
        for (var i = 0; i < rows; i++)
            c.Insert(Ids.Seeded(i), Ids.Owner(i % owners), "seed " + i, t0.AddSeconds(i).ToString("O"));
        tx.Commit();
        c.Tx = null;
    }
}

// ---------------------------------------------------------------- SQLite (Microsoft.Data.Sqlite, bundled e_sqlite3)
sealed class SqliteEngine : IEngine
{
    public enum Mode { OneWriter, GroupCommit, Naive }
    private readonly string _cs, _sync;
    private readonly Mode _mode;
    private readonly AdoCommands? _writer;
    private readonly Lock _writeLock = new();
    private readonly Channel<(Action<AdoCommands> Op, TaskCompletionSource Done)>? _queue;
    private readonly Thread? _committer;

    static SqliteEngine()
    {
        // Same as the prototype: multi-thread mode and no global memory statistics (the default
        // serialized mode + MEMSTATUS puts a process-wide mutex on every allocation).
        SQLitePCL.Batteries_V2.Init();
        SQLitePCL.raw.sqlite3_config(2 /* SQLITE_CONFIG_MULTITHREAD */);
        SQLitePCL.raw.sqlite3_config(9 /* SQLITE_CONFIG_MEMSTATUS */, 0);
    }

    public SqliteEngine(string dir, string sync, Mode mode)
    {
        _cs = $"Data Source={Path.Combine(dir, "data.db")};Pooling=False";
        _sync = sync;
        _mode = mode;
        using (var c = Open()) { Exec(c, Body.SqlTable); Exec(c, Body.SqlIndex); }
        if (mode != Mode.Naive) _writer = Commands(Open());
        if (mode == Mode.GroupCommit)
        {
            _queue = Channel.CreateUnbounded<(Action<AdoCommands>, TaskCompletionSource)>(new() { SingleReader = true });
            _committer = new Thread(CommitLoop) { IsBackground = true };
            _committer.Start();
        }
    }

    private Microsoft.Data.Sqlite.SqliteConnection Open()
    {
        var c = new Microsoft.Data.Sqlite.SqliteConnection(_cs);
        c.Open();
        Exec(c, $"PRAGMA busy_timeout=10000; PRAGMA journal_mode=WAL; PRAGMA synchronous={_sync}; PRAGMA temp_store=MEMORY; PRAGMA cache_size=-16000;");
        return c;
    }

    private static AdoCommands Commands(DbConnection c) => new(c, "@", Body.SqlList);
    private static void Exec(DbConnection c, string sql) { using var cmd = c.CreateCommand(); cmd.CommandText = sql; cmd.ExecuteNonQuery(); }

    public void Seed(int rows, int owners)
    {
        using var c = Commands(Open());
        Body.SeedAdo(c, () => c.Conn.BeginTransaction(), rows, owners);
    }

    public long Count() { using var c = Open(); using var cmd = c.CreateCommand(); cmd.CommandText = "SELECT count(*) FROM notes"; return (long)cmd.ExecuteScalar()!; }

    private void CommitLoop()
    {
        var reader = _queue!.Reader;
        var batch = new List<(Action<AdoCommands> Op, TaskCompletionSource Done)>(512);
        while (reader.WaitToReadAsync().AsTask().GetAwaiter().GetResult())
        {
            batch.Clear();
            while (batch.Count < 512 && reader.TryRead(out var item)) batch.Add(item);
            using var tx = _writer!.Conn.BeginTransaction();
            _writer.Tx = tx;
            var failed = new Exception?[batch.Count];
            for (var i = 0; i < batch.Count; i++)
            {
                // A savepoint per request: one failing request does not roll back the others in the batch.
                Exec(_writer.Conn, "SAVEPOINT r");
                try { batch[i].Op(_writer); Exec(_writer.Conn, "RELEASE r"); }
                catch (Exception ex) { failed[i] = ex; Exec(_writer.Conn, "ROLLBACK TO r"); Exec(_writer.Conn, "RELEASE r"); }
            }
            tx.Commit();
            _writer.Tx = null;
            for (var i = 0; i < batch.Count; i++)
                if (failed[i] is { } ex) batch[i].Done.SetException(ex); else batch[i].Done.SetResult();
        }
    }

    public IWorker NewWorker() => new Worker(this, Commands(Open()));

    public void Flush() { using var c = Open(); Exec(c, "PRAGMA wal_checkpoint(TRUNCATE)"); }

    private sealed class Worker(SqliteEngine e, AdoCommands own) : IWorker
    {
        private int Write(Action<AdoCommands> op)
        {
            switch (e._mode)
            {
                case Mode.Naive: op(own); break;
                case Mode.OneWriter: lock (e._writeLock) op(e._writer!); break;
                default:
                    var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    e._queue!.Writer.TryWrite((op, done));
                    done.Task.GetAwaiter().GetResult();
                    break;
            }
            return 0;
        }

        public int Insert(string id, string owner, string title, string created) => Write(c => c.Insert(id, owner, title, created));
        public int Update(string id, string title) => Write(c => c.Update(id, title));
        public bool ReadById(string id) => own.ReadById(id);
        public int List(string owner) => own.List(owner);
        public void Dispose() => own.Dispose();
    }

    public void Dispose()
    {
        _queue?.Writer.Complete();
        _committer?.Join();
        _writer?.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
    }
}

// ---------------------------------------------------------------- Turso (Rust rewrite of SQLite)
sealed class TursoEngine : IEngine
{
    private readonly string _cs;
    private readonly bool _mvcc;
    private readonly AdoCommands? _writer;
    private readonly Lock _writeLock = new();
    private readonly Turso.TursoConnection _keepAlive;
    private readonly SemaphoreSlim? _cap;

    public TursoEngine(string dir, bool mvcc, int cap = 0)
    {
        if (cap > 0) _cap = new SemaphoreSlim(cap);
        _cs = $"Data Source={Path.Combine(dir, "data.db")}";
        _mvcc = mvcc;
        _keepAlive = new Turso.TursoConnection(_cs);
        _keepAlive.Open();
        if (mvcc)
        {
            using var cmd = _keepAlive.CreateCommand();
            cmd.CommandText = "PRAGMA journal_mode = mvcc";
            var mode = cmd.ExecuteScalar()?.ToString();
            if (!string.Equals(mode, "mvcc", StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException($"journal_mode=mvcc returned '{mode}'");
        }
        Exec(_keepAlive, Body.SqlTable);
        Exec(_keepAlive, Body.SqlIndex);
        if (!mvcc) _writer = Commands(Open());
    }

    private Turso.TursoConnection Open()
    {
        var c = new Turso.TursoConnection(_cs);
        c.Open();
        // Every Turso connection starts at synchronous=FULL (2); match SQLite's NORMAL for a fair comparison.
        Exec(c, "PRAGMA synchronous=NORMAL");
        return c;
    }

    private static AdoCommands Commands(DbConnection c) => new(c, "$", Body.SqlList);
    private static void Exec(DbConnection c, string sql) { using var cmd = c.CreateCommand(); cmd.CommandText = sql; cmd.ExecuteNonQuery(); }

    public void Seed(int rows, int owners)
    {
        using var c = Commands(Open());
        Body.SeedAdo(c, () => c.Conn.BeginTransaction(), rows, owners);
    }

    public long Count() { using var c = Open(); using var cmd = c.CreateCommand(); cmd.CommandText = "SELECT count(*) FROM notes"; return Convert.ToInt64(cmd.ExecuteScalar()); }

    public IWorker NewWorker() => new Worker(this, Commands(Open()));

    public void Flush() { using var c = Open(); Exec(c, "PRAGMA wal_checkpoint(TRUNCATE)"); }

    private sealed class Worker(TursoEngine e, AdoCommands own) : IWorker
    {
        private int Write(Action<AdoCommands> op)
        {
            if (!e._mvcc) { lock (e._writeLock) op(e._writer!); return 0; }
            // MVCC: optimistic; a write-write conflict or a busy commit surfaces as TursoException: retry.
            e._cap?.Wait();
            try
            {
                for (var attempt = 0; ; attempt++)
                {
                    try
                    {
                        Exec(own.Conn, "BEGIN CONCURRENT");
                        op(own);
                        Exec(own.Conn, "COMMIT");
                        return attempt;
                    }
                    catch (Exception ex) when (attempt < 10_000 && ex.GetType().Name == "TursoException")
                    {
                        try { Exec(own.Conn, "ROLLBACK"); } catch { /* already rolled back */ }
                    }
                }
            }
            finally { e._cap?.Release(); }
        }

        public int Insert(string id, string owner, string title, string created) => Write(c => c.Insert(id, owner, title, created));
        public int Update(string id, string title) => Write(c => c.Update(id, title));
        public bool ReadById(string id) => own.ReadById(id);
        public int List(string owner) => own.List(owner);
        public void Dispose() => own.Dispose();
    }

    public void Dispose() { _writer?.Dispose(); _keepAlive.Dispose(); }
}

// ---------------------------------------------------------------- Firebird 5 embedded (multi-writer MVCC)
sealed class FirebirdEngine : IEngine
{
    private readonly string _cs;

    public FirebirdEngine(string dir, string fbDir)
    {
        var lib = Path.Combine(fbDir, OperatingSystem.IsWindows() ? "fbclient.dll" : OperatingSystem.IsMacOS() ? "lib/libfbclient.dylib" : "lib/libfbclient.so");
        _cs = new FirebirdSql.Data.FirebirdClient.FbConnectionStringBuilder
        {
            ServerType = FirebirdSql.Data.FirebirdClient.FbServerType.Embedded,
            ClientLibrary = lib,
            Database = Path.Combine(dir, "data.fdb"),
            UserID = "SYSDBA",
            Charset = "UTF8",
            Pooling = false,
        }.ToString();
        FirebirdSql.Data.FirebirdClient.FbConnection.CreateDatabase(_cs, pageSize: 16384, forcedWrites: true, overwrite: true);
        using var c = Open();
        Exec(c, "CREATE TABLE notes (id VARCHAR(15) NOT NULL PRIMARY KEY, owner VARCHAR(15) NOT NULL, title VARCHAR(200) NOT NULL, body VARCHAR(2000), created VARCHAR(40) NOT NULL)");
        // Firebird indexes are one-directional: "newest first" needs a DESCENDING index.
        Exec(c, "CREATE DESCENDING INDEX idx_notes_owner ON notes (owner, created)");
    }

    private FirebirdSql.Data.FirebirdClient.FbConnection Open() { var c = new FirebirdSql.Data.FirebirdClient.FbConnection(_cs); c.Open(); return c; }
    private static void Exec(DbConnection c, string sql) { using var cmd = c.CreateCommand(); cmd.CommandText = sql; cmd.ExecuteNonQuery(); }
    private static AdoCommands Commands(DbConnection c) => new(c, "@", "SELECT id, title, created FROM notes WHERE owner = @owner ORDER BY created DESC FETCH FIRST 20 ROWS ONLY");

    public void Seed(int rows, int owners)
    {
        using var c = Commands(Open());
        Body.SeedAdo(c, () => c.Conn.BeginTransaction(), rows, owners);
    }

    public long Count() { using var c = Open(); using var cmd = c.CreateCommand(); cmd.CommandText = "SELECT count(*) FROM notes"; return Convert.ToInt64(cmd.ExecuteScalar()); }

    // The .NET provider allows one transaction per connection, so each worker has a writer and a reader connection.
    public IWorker NewWorker() => new Worker(Commands(Open()), Commands(Open()));

    private sealed class Worker : IWorker
    {
        private readonly AdoCommands own, reader;
        private readonly DbTransaction _readTx;

        public Worker(AdoCommands c, AdoCommands r)
        {
            own = c;
            reader = r;
            // The usual Firebird pattern for readers: one long-lived read-only READ COMMITTED transaction
            // (pre-committed, so it does not hold back garbage collection) instead of one transaction per read.
            _readTx = ((FirebirdSql.Data.FirebirdClient.FbConnection)r.Conn).BeginTransaction(new FirebirdSql.Data.FirebirdClient.FbTransactionOptions
            {
                TransactionBehavior = FirebirdSql.Data.FirebirdClient.FbTransactionBehavior.Read | FirebirdSql.Data.FirebirdClient.FbTransactionBehavior.ReadCommitted | FirebirdSql.Data.FirebirdClient.FbTransactionBehavior.RecVersion,
            });
            reader.ReadTx = _readTx;
        }

        private int Write(Action<AdoCommands> op)
        {
            for (var attempt = 0; ; attempt++)
            {
                using var tx = own.Conn.BeginTransaction(System.Data.IsolationLevel.ReadCommitted);
                own.Tx = tx;
                try { op(own); tx.Commit(); return attempt; }
                catch (FirebirdSql.Data.FirebirdClient.FbException ex) when (attempt < 1000 && (ex.Message.Contains("conflict", StringComparison.OrdinalIgnoreCase) || ex.Message.Contains("deadlock", StringComparison.OrdinalIgnoreCase)))
                {
                    tx.Rollback();
                }
                finally { own.Tx = null; }
            }
        }

        public int Insert(string id, string owner, string title, string created) => Write(c => c.Insert(id, owner, title, created));
        public int Update(string id, string title) => Write(c => c.Update(id, title));
        public bool ReadById(string id) => reader.ReadById(id);
        public int List(string owner) => reader.List(owner);
        public void Dispose() { _readTx.Commit(); reader.Dispose(); own.Dispose(); }
    }

    public void Dispose() => FirebirdSql.Data.FirebirdClient.FbConnection.ClearAllPools();
}

// ---------------------------------------------------------------- LiteDB 5 (managed document database)
sealed class LiteDbEngine : IEngine
{
    private readonly LiteDB.LiteDatabase _db;
    private readonly LiteDB.ILiteCollection<LiteDB.BsonDocument> _notes;

    public LiteDbEngine(string dir)
    {
        _db = new LiteDB.LiteDatabase(new LiteDB.ConnectionString { Filename = Path.Combine(dir, "data.litedb"), Connection = LiteDB.ConnectionType.Direct });
        _notes = _db.GetCollection("notes");
        _notes.EnsureIndex("owner");
    }

    private static LiteDB.BsonDocument Doc(string id, string owner, string title, string created) =>
        new() { ["_id"] = id, ["owner"] = owner, ["title"] = title, ["body"] = Body.Text, ["created"] = created };

    public void Seed(int rows, int owners)
    {
        var t0 = DateTime.UtcNow.AddDays(-30);
        _notes.InsertBulk(Enumerable.Range(0, rows).Select(i => Doc(Ids.Seeded(i), Ids.Owner(i % owners), "seed " + i, t0.AddSeconds(i).ToString("O"))));
    }

    public long Count() => _notes.LongCount();
    public IWorker NewWorker() => new Worker(this);

    private sealed class Worker(LiteDbEngine e) : IWorker
    {
        public int Insert(string id, string owner, string title, string created) { e._notes.Insert(Doc(id, owner, title, created)); return 0; }
        public int Update(string id, string title)
        {
            var d = e._notes.FindById(id);
            d["title"] = title;
            e._notes.Update(d);
            return 0;
        }
        public bool ReadById(string id) => e._notes.FindById(id) is not null;
        public int List(string owner) => e._notes.Query().Where("owner = @0", owner).OrderByDescending("created").Limit(20).ToList().Count;
        public void Dispose() { }
    }

    public void Dispose() => _db.Dispose();
}

// ---------------------------------------------------------------- DuckDB (in-process analytics database)
sealed class DuckDbEngine : IEngine
{
    private readonly DuckDB.NET.Data.DuckDBConnection _root;

    public DuckDbEngine(string dir)
    {
        _root = new DuckDB.NET.Data.DuckDBConnection($"Data Source={Path.Combine(dir, "data.duckdb")}");
        _root.Open();
        Exec(_root, "CREATE TABLE notes (id VARCHAR PRIMARY KEY, owner VARCHAR NOT NULL, title VARCHAR NOT NULL, body VARCHAR, created VARCHAR NOT NULL)");
        Exec(_root, Body.SqlIndex);
    }

    private static void Exec(DbConnection c, string sql) { using var cmd = c.CreateCommand(); cmd.CommandText = sql; cmd.ExecuteNonQuery(); }
    private AdoCommands Commands() { var c = new DuckDB.NET.Data.DuckDBConnection(_root.ConnectionString); c.Open(); return new(c, "$", Body.SqlList, markerInName: false); }

    public void Seed(int rows, int owners)
    {
        using var c = Commands();
        Body.SeedAdo(c, () => c.Conn.BeginTransaction(), rows, owners);
    }

    public long Count() { using var cmd = _root.CreateCommand(); cmd.CommandText = "SELECT count(*) FROM notes"; return Convert.ToInt64(cmd.ExecuteScalar()); }

    public IWorker NewWorker() => new Worker(Commands());

    public void Flush() => Exec(_root, "CHECKPOINT");

    private sealed class Worker(AdoCommands own) : IWorker
    {
        private static int Retry(Action f)
        {
            for (var attempt = 0; ; attempt++)
            {
                try { f(); return attempt; }
                catch (Exception ex) when (attempt < 1000 && ex.Message.Contains("conflict", StringComparison.OrdinalIgnoreCase)) { }
            }
        }

        public int Insert(string id, string owner, string title, string created) => Retry(() => own.Insert(id, owner, title, created));
        public int Update(string id, string title) => Retry(() => own.Update(id, title));
        public bool ReadById(string id) => own.ReadById(id);
        public int List(string owner) => own.List(owner);
        public void Dispose() => own.Dispose();
    }

    public void Dispose() => _root.Dispose();
}
