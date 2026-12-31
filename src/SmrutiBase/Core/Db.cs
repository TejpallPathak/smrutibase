using System.Data;
using System.Diagnostics;
using System.Globalization;
using Microsoft.Data.Sqlite;

namespace SmrutiBase;

/// <summary>
/// SQLite in WAL mode with PocketBase's PRAGMAs: a pool of reader connections (<see cref="ReaderPool"/>) and one writer
/// connection behind a lock (SQLite allows one writer at a time; PocketBase does the same). Reads go through SQLite's
/// page caches, not a memory map (PRAGMA mmap_size): that reads faster with less memory, but every write makes each
/// reader map the file again, which made writes up to 1.65x slower (RESULTS section 3.5).
/// </summary>
internal sealed class Db : IDisposable
{
    private const string Pragmas =
        "PRAGMA busy_timeout=10000; PRAGMA journal_mode=WAL; PRAGMA journal_size_limit=200000000; " +
        "PRAGMA synchronous=NORMAL; PRAGMA foreign_keys=ON; PRAGMA temp_store=MEMORY; PRAGMA cache_size=-";

    // One reader for each CPU, at least 4; a 32 MB page cache for each, as in PocketBase, but no more than 512 MB in all.
    private static readonly int MaxReaders = Math.Max(4, Environment.ProcessorCount);
    private static readonly int CacheKb = Math.Min(32_000, 512_000 / MaxReaders);

    private const int SqliteConfigMultiThread = 2, SqliteConfigMemStatus = 9, SqliteDbConfigDefensive = 1010, SqliteDbConfigDqsDml = 1013, SqliteDbConfigDqsDdl = 1014;

    static Db()
    {
        // Must run before the first connection opens. The bundled SQLite defaults to "serialized" mode and
        // keeps global allocation statistics, so every sqlite3_malloc/free takes one process-wide mutex.
        // Under concurrent reads that mutex (a spinning CRITICAL_SECTION on Windows) dominated CPU time.
        // Multi-thread mode is safe here: a connection is never used by two threads at once
        // (readers are leased exclusively, the writer is behind _writeLock).
        SQLitePCL.Batteries_V2.Init();
        SQLitePCL.raw.sqlite3_config(SqliteConfigMultiThread);
        SQLitePCL.raw.sqlite3_config(SqliteConfigMemStatus, 0);
    }

    private readonly string _connectionString;
    private readonly ReaderPool _readers;
    private readonly SqliteConnection _writer;
    private readonly WriteGate _writeLock = new();
    private readonly long _queryTimeoutMs;

    /// <summary>
    /// Dev mode (PocketBase's <c>--dev</c>): every statement run through <see cref="Command"/> is printed to stdout with
    /// its time, as PocketBase's dbx QueryLogFunc and ExecLogFunc print them. Only the main database has them there: a
    /// statement on auxiliary.db, the log's own writes among them, is never printed.
    /// </summary>
    internal readonly bool PrintSql;

    /// <summary>
    /// Opens the database at <paramref name="path"/>. <paramref name="queryTimeout"/> is PocketBase's query timeout
    /// (<c>--queryTimeout</c>): a read on a pooled reader connection is stopped once it has run that long (zero: never).
    /// </summary>
    public Db(string path, TimeSpan queryTimeout = default, bool printSql = false)
    {
        PrintSql = printSql;
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
        }.ToString();
        _queryTimeoutMs = (long)queryTimeout.TotalMilliseconds;
        _readers = new ReaderPool(() => Open(reader: true), MaxReaders);
        _writer = Open(reader: false);
    }

    private SqliteConnection Open(bool reader)
    {
        var c = new SbConnection(_connectionString) { PrintSql = PrintSql };
        c.Open();
        // PocketBase's _defensive=1: no statement may write to the schema table or damage the file in another way.
        SQLitePCL.raw.sqlite3_db_config(c.Handle, SqliteDbConfigDefensive, 1, out _);
        // A name in double quotes that is no column is a text, as in PocketBase's build of SQLite: views and SQL that
        // people bring along have coalesce(title, "").
        SQLitePCL.raw.sqlite3_db_config(c.Handle, SqliteDbConfigDqsDml, 1, out _);
        SQLitePCL.raw.sqlite3_db_config(c.Handle, SqliteDbConfigDqsDdl, 1, out _);
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = Pragmas + CacheKb.ToString(CultureInfo.InvariantCulture);
            cmd.ExecuteNonQuery();
        }
        if (reader && _queryTimeoutMs > 0)
        {
            // SQLite calls this every few thousand steps of a statement; a nonzero answer stops it with SQLITE_INTERRUPT.
            c.Clock = new QueryClock(_queryTimeoutMs);
            SQLitePCL.raw.sqlite3_progress_handler(c.Handle, 10_000, QueryClock.OnProgress, c.Clock);
        }
        return c;
    }

    /// <summary>
    /// The transaction a batch request runs in (<see cref="TransactionAsync"/>), for the async flow that started it.
    /// While it is set, reads and writes on this database join it, so later batch items see earlier items' changes.
    /// A transaction on the auxiliary database inside one on the data database (or the reverse) keeps the outer scope.
    /// </summary>
    private static readonly AsyncLocal<TxScope?> s_ambient = new();

    /// <summary>The innermost open transaction of the current flow, on any database (PocketBase's app.txInfo), or null.</summary>
    internal static TxScope? CurrentTx => s_ambient.Value;

    internal sealed class TxScope(Db owner, SqliteTransaction tx, TxScope? outer)
    {
        public Db Owner { get; } = owner;
        /// <summary>The scope of another database's transaction this one runs in.</summary>
        public TxScope? Outer { get; } = outer;
        public SqliteTransaction Tx { get; } = tx;
        /// <summary>PocketBase's TxAppInfo.afterFuncs: each gets null after the commit, or the error after a rollback.</summary>
        public List<Func<Exception?, Task>> OnComplete { get; init; } = [];
        /// <summary>The transaction's apps, each with the app it was made from (SmrutiApp.InTransaction).</summary>
        public List<(SmrutiApp Source, SmrutiApp View)> Apps { get; init; } = [];
        /// <summary>What <see cref="AfterCommitOnce"/> has queued.</summary>
        public HashSet<string> Once { get; init; } = [];
        /// <summary>The transaction committed or rolled back.</summary>
        public bool Ended { get; set; }
    }

    private TxScope? Ambient
    {
        get
        {
            for (var a = s_ambient.Value; a is not null; a = a.Outer)
                if (a.Owner == this) return a;
            return null;
        }
    }

    // The open transaction on this connection in the current flow.
    private static SqliteTransaction? AmbientTx(SqliteConnection c)
    {
        for (var a = s_ambient.Value; a is not null; a = a.Outer)
            if (a.Tx.Connection == c) return a.Tx;
        return null;
    }

    /// <summary>True inside <see cref="TransactionAsync{T}"/> on this database (no parallel work allowed there).</summary>
    public bool InTransaction => Ambient is not null;

    public ReadLease Read() => Ambient is not null
        ? new(this, _writer, pooled: false)
        : new(this, _readers.Take(), pooled: true);

    internal readonly struct ReadLease(Db owner, SqliteConnection connection, bool pooled) : IDisposable
    {
        public SqliteConnection Connection { get; } = connection;
        public void Dispose()
        {
            if (pooled) owner._readers.Return(Connection);
        }
    }

    /// <summary>
    /// Runs <paramref name="work"/> in one write transaction that every read and write on this database inside it joins
    /// (PocketBase's RunInTransaction). Commits when it returns, rolls back when it throws. Inside another transaction
    /// it simply runs as part of it, as PocketBase's nested RunInTransaction does. The <see cref="OnComplete"/>
    /// callbacks run once it ends, in the order they were added. When they throw after a rollback, the error is a
    /// <see cref="JoinedException"/> with the transaction's own error first: look for an error in it, not only at it.
    /// </summary>
    public async Task<T> TransactionAsync<T>(Func<Task<T>> work)
    {
        if (Ambient is not null) return await work();
        var outer = s_ambient.Value;
        await _writeLock.EnterAsync();
        TxScope scope;
        try { scope = new TxScope(this, _writer.BeginTransaction(deferred: false), outer); }
        catch { _writeLock.Exit(); throw; }

        T result;
        try
        {
            s_ambient.Value = scope;
            result = await work();
            s_ambient.Value = outer;
            scope.Tx.Commit();
            scope.Ended = true;
        }
        catch (Exception txError)
        {
            s_ambient.Value = outer;
            scope.Ended = true;
            try { scope.Tx.Rollback(); } catch (SqliteException) { /* already rolled back by SQLite */ }
            scope.Tx.Dispose();
            _writeLock.Exit();
            // What the callbacks throw is part of the result, after the transaction's own error (PocketBase's errors.Join).
            if (await RunAllAsync(scope.OnComplete, txError) is { } afterError && txError is not GoPanicException) throw new JoinedException(txError, afterError);
            throw;
        }
        scope.Tx.Dispose();
        _writeLock.Exit();
        // Outside the transaction, so these see committed data and may read in parallel (realtime rule checks).
        // Like PocketBase, their errors become the transaction's result although the commit stands.
        if (await RunAllAsync(scope.OnComplete, null) is { } error) throw error;
        return result;
    }

    /// <summary>
    /// Inside <see cref="TransactionAsync"/>: queues <paramref name="callback"/> for when the transaction ends (it gets
    /// null after the commit, the error after a rollback) and returns true. Outside one: does nothing and returns false.
    /// </summary>
    public bool OnComplete(Func<Exception?, Task> callback)
    {
        if (Ambient is not { } a) return false;
        a.OnComplete.Add(callback);
        return true;
    }

    /// <summary>Runs <paramref name="action"/> now, or after the commit when inside <see cref="TransactionAsync"/>.</summary>
    public void AfterCommit(Action action)
    {
        if (!OnComplete(error => { if (error is null) action(); return Task.CompletedTask; })) action();
    }

    /// <summary>Inside <see cref="TransactionAsync"/>: runs <paramref name="action"/> after the commit, once for each <paramref name="key"/>. Outside: does nothing.</summary>
    public void AfterCommitOnce(string key, Action action)
    {
        if (Ambient is { } a && a.Once.Add(key)) AfterCommit(action);
    }

    /// <summary>
    /// Async work that runs now, or after the commit when inside <see cref="TransactionAsync"/>;
    /// either way it finishes before the request answers, as in PocketBase.
    /// </summary>
    public Task AfterCommitAsync(Func<Task> action) =>
        OnComplete(error => error is null ? action() : Task.CompletedTask) ? Task.CompletedTask : action();

    /// <summary>Inside <see cref="TransactionAsync"/>: runs <paramref name="action"/> if the transaction rolls back. Outside: does nothing.</summary>
    public void OnRollback(Func<Task> action) => OnComplete(error => error is null ? Task.CompletedTask : action());

    // PocketBase's runAfterFuncs: every callback runs; their errors are joined.
    private static async Task<Exception?> RunAllAsync(List<Func<Exception?, Task>> callbacks, Exception? txError)
    {
        List<Exception>? errors = null;
        foreach (var callback in callbacks)
        {
            try { await callback(txError); }
            catch (Exception ex) when (ex is not GoPanicException) { (errors ??= []).Add(ex); }
        }
        return errors is null ? null : new AfterTransactionException(errors);
    }

    /// <summary>
    /// Until disposed, reads on this database in the current flow use the committed state, outside the open
    /// transaction (PocketBase checks the rules of a deleted record's realtime event with its non-transactional app).
    /// </summary>
    public DetachedScope Detach()
    {
        if (Ambient is null) return default;
        var saved = s_ambient.Value;
        s_ambient.Value = Without(saved);
        return new DetachedScope(saved);
    }

    // The scopes without this database's.
    private TxScope? Without(TxScope? scope) => scope is null ? null
        : scope.Owner == this ? scope.Outer
        : new TxScope(scope.Owner, scope.Tx, Without(scope.Outer)) { OnComplete = scope.OnComplete, Apps = scope.Apps, Once = scope.Once };

    internal readonly struct DetachedScope(object? saved) : IDisposable
    {
        public void Dispose()
        {
            if (saved is TxScope scope) s_ambient.Value = scope;
        }
    }

    /// <summary>Runs <paramref name="work"/> in one write transaction on the single writer connection.</summary>
    public async Task<T> WriteAsync<T>(Func<SqliteConnection, SqliteTransaction, T> work)
    {
        if (Ambient is { } ambient) return work(_writer, ambient.Tx); // inside a batch: join its transaction
        await _writeLock.EnterAsync();
        try
        {
            using var tx = _writer.BeginTransaction(deferred: false);
            var result = work(_writer, tx);
            tx.Commit();
            return result;
        }
        finally
        {
            _writeLock.Exit();
        }
    }

    /// <summary>
    /// A small write, such as one record's INSERT: as <see cref="WriteAsync"/>, but when several of them wait for the
    /// writer they share a transaction, each one's error undoing only its own changes (<see cref="WriteGate"/>).
    /// </summary>
    public async Task<T> WriteSmallAsync<T>(Func<SqliteConnection, SqliteTransaction, T> work) =>
        Ambient is { } ambient ? work(_writer, ambient.Tx) : await _writeLock.Write(_writer, work);

    /// <summary>Runs <paramref name="work"/> in one write transaction on the writer, synchronously (bootstrap and restore).</summary>
    internal void Write(Action<SqliteConnection, SqliteTransaction> work)
    {
        _writeLock.Enter();
        try
        {
            using var tx = _writer.BeginTransaction(deferred: false);
            work(_writer, tx);
            tx.Commit();
        }
        finally
        {
            _writeLock.Exit();
        }
    }

    /// <summary>
    /// Runs a dbx query (<c>$app.db()</c> in a script) on a connection: inside a transaction the writer (the query joins
    /// it), otherwise a reader for <paramref name="concurrent"/> (PocketBase's concurrent pool) or the writer behind its
    /// lock (the nonconcurrent pool, statements commit on their own). <paramref name="timed"/> gives a reader the query
    /// timeout, as PocketBase's execLockRetry does for its record and model queries; <paramref name="deadline"/> is a
    /// context's (Environment.TickCount64 milliseconds) and takes the timeout's place, on the writer too.
    /// </summary>
    internal T Dbx<T>(bool concurrent, bool timed, Func<SqliteConnection, T> work, long? deadline = null)
    {
        if (Ambient is not null) return WithDeadline(_writer, deadline, work);
        if (concurrent)
        {
            var c = _readers.Take();
            try
            {
                if ((c as SbConnection)?.Clock is not { } clock) return WithDeadline(c, deadline, work);
                clock.Fired = false;
                Volatile.Write(ref clock.Deadline, deadline ?? (timed ? Environment.TickCount64 + clock.TimeoutMs : long.MaxValue));
                return work(c);
            }
            finally
            {
                _readers.Return(c);
            }
        }
        _writeLock.Enter();
        try
        {
            return WithDeadline(_writer, deadline, work);
        }
        finally
        {
            _writeLock.Exit();
        }
    }

    // A connection without a query clock (the writer) gets one for this call only, so other statements don't pay for it.
    private static T WithDeadline<T>(SqliteConnection c, long? deadline, Func<SqliteConnection, T> work)
    {
        if (deadline is not { } end || end == long.MaxValue || c is not SbConnection { Clock: null } connection) return work(c);
        connection.Clock = new QueryClock(0) { Deadline = end };
        SQLitePCL.raw.sqlite3_progress_handler(c.Handle, 10_000, QueryClock.OnProgress, connection.Clock);
        try
        {
            return work(c);
        }
        finally
        {
            SQLitePCL.raw.sqlite3_progress_handler(c.Handle, 0, null, null);
            connection.Clock = null;
        }
    }

    /// <summary>True when the query clock of <paramref name="c"/> stopped its statement (the query timeout ran out).</summary>
    internal static bool DeadlineFired(SqliteConnection c) => (c as SbConnection)?.Clock is { Fired: true };

    public void Exec(string sql)
    {
        _writeLock.Enter();
        try
        {
            using var cmd = Command(_writer, null, sql);
            cmd.ExecuteNonQuery();
        }
        finally
        {
            _writeLock.Exit();
        }
    }

    /// <summary>
    /// A command on <paramref name="c"/>. A read on a pooled reader connection gets the query timeout, as PocketBase's
    /// record and model queries do (<paramref name="timed"/> false: none, as for PocketBase's raw <c>DB()</c> queries).
    /// </summary>
    public static SqliteCommand Command(SqliteConnection c, SqliteTransaction? tx, string sql, bool timed = true) =>
        // Inside a batch, reads run on the writer connection, which requires its open transaction on every command.
        new SbCommand(sql, c, tx ?? AmbientTx(c)) { Timed = timed };

    // A reader connection's deadline for the statement running on it (Environment.TickCount64 milliseconds). It is set
    // when a command starts and holds until the next one, so reading a slow statement's rows is limited too, as Go's
    // database/sql closes the rows when the query's context ends.
    private sealed class QueryClock(long timeoutMs)
    {
        public readonly long TimeoutMs = timeoutMs;
        public long Deadline = long.MaxValue;
        public volatile bool Fired;

        public static int OnProgress(object state)
        {
            var clock = (QueryClock)state;
            if (Environment.TickCount64 < Volatile.Read(ref clock.Deadline)) return 0;
            clock.Fired = true;
            return 1;
        }
    }

    private sealed class SbConnection(string connectionString) : SqliteConnection(connectionString)
    {
        public QueryClock? Clock;
        public bool PrintSql { get; init; }
    }

    // Every statement goes through ExecuteReader (ExecuteNonQuery and ExecuteScalar call it): the query timeout and the
    // dev-mode print happen here.
    private sealed class SbCommand(string sql, SqliteConnection connection, SqliteTransaction? tx) : SqliteCommand(sql, connection, tx)
    {
        public bool Timed;

        public override SqliteDataReader ExecuteReader(CommandBehavior behavior)
        {
            var connection = Connection as SbConnection;
            var clock = connection?.Clock;
            if (clock is not null)
            {
                clock.Fired = false;
                Volatile.Write(ref clock.Deadline, Timed ? Environment.TickCount64 + clock.TimeoutMs : long.MaxValue);
            }
            if (connection is not { PrintSql: true })
            {
                try { return base.ExecuteReader(behavior); }
                catch (SqliteException ex) when (ex.SqliteErrorCode == 9 && clock is { Fired: true }) { throw DeadlineExceeded(); }
            }
            var started = Stopwatch.GetTimestamp();
            try { return base.ExecuteReader(behavior); }
            catch (SqliteException ex) when (ex.SqliteErrorCode == 9 && clock is { Fired: true }) { throw DeadlineExceeded(); }
            finally
            {
                // PocketBase prints float64(t.Milliseconds()) with "%.2f": whole milliseconds.
                var ms = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                Console.Out.Write(GoColor.Paint("90", $"[{ms.ToString(CultureInfo.InvariantCulture)}.00ms] {LogSql()}\n"));
            }
        }

        // PocketBase's execLockRetry wraps a query's error with the query.
        private SqliteException DeadlineExceeded() => new("context deadline exceeded; failed query: " + CommandText, 9);

        // dbx's logSQL: the parameters written into the text (a text quoted, bytes in hex, null as NULL).
        private string LogSql()
        {
            var sql = CommandText;
            if (Parameters.Count == 0) return sql;
            foreach (var p in Parameters.Cast<SqliteParameter>().OrderByDescending(p => p.ParameterName.Length))
            {
                var value = p.Value switch
                {
                    null or DBNull => "NULL",
                    string str => "'" + str.Replace("'", "''", StringComparison.Ordinal) + "'",
                    byte[] bytes => "0x" + Convert.ToHexStringLower(bytes),
                    bool b => b ? "true" : "false",
                    double d => GoFloat.G(d),
                    float f => GoFloat.G(f),
                    IFormattable n => n.ToString(null, CultureInfo.InvariantCulture),
                    var other => other.ToString() ?? "",
                };
                var name = p.ParameterName;
                if (name.Length > 0 && name[0] is not ('$' or '@' or ':')) name = "$" + name;
                sql = sql.Replace(name, value, StringComparison.Ordinal);
            }
            return sql;
        }
    }

    /// <summary>
    /// Online backup of the live database into <paramref name="targetPath"/> (SQLite backup API). It reads through a
    /// connection of its own, so writes go on meanwhile: the copy holds what was committed when it began.
    /// </summary>
    public void BackupTo(string targetPath)
    {
        using var target = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = targetPath, Pooling = false }.ToString());
        target.Open();
        using var source = Open(reader: false);
        source.BackupDatabase(target);
    }

    /// <summary>
    /// Replaces the live database's content with <paramref name="sourcePath"/> (SQLite backup API into the writer
    /// connection). Readers keep working; they see the new content on their next statement.
    /// </summary>
    public void RestoreFrom(string sourcePath)
    {
        using var source = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = sourcePath, Pooling = false }.ToString());
        source.Open();
        _writeLock.Enter();
        try
        {
            // SQLite can't copy into a WAL database of another page size, so the source (a copy) is changed first
            var pageSize = Scalar<long>(_writer, "PRAGMA page_size");
            if (Scalar<long>(source, "PRAGMA page_size") != pageSize)
                Scalar<object>(source, $"PRAGMA journal_mode=DELETE; PRAGMA page_size={pageSize}; VACUUM");
            source.BackupDatabase(_writer);
            using var cmd = _writer.CreateCommand();
            cmd.CommandText = "PRAGMA journal_mode=WAL";
            cmd.ExecuteNonQuery();
        }
        finally { _writeLock.Exit(); }

        static T? Scalar<T>(SqliteConnection c, string sql)
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = sql;
            return (T?)cmd.ExecuteScalar();
        }
    }

    public void Dispose()
    {
        _readers.Dispose();
        _writer.Dispose();
    }
}

/// <summary>Several errors as one, as Go's errors.Join gives them: each one's text on a line of its own.</summary>
internal sealed class JoinedException(params Exception[] errors) : AggregateException(errors)
{
    public override string Message => string.Join("\n", InnerExceptions.Select(GoErrorText.Of));
}

/// <summary>What the handlers that waited for a transaction's end threw: the transaction's result, although its commit stands.</summary>
internal sealed class AfterTransactionException(IEnumerable<Exception> errors) : AggregateException(errors)
{
    public override string Message => "transaction afterFunc errors: " + string.Join("\n", InnerExceptions.Select(GoErrorText.Of));
}
