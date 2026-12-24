using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;

namespace SmrutiBase;

/// <summary>Which connections a builder uses: PocketBase's dualDBBuilder, or only the concurrent or nonconcurrent pool.</summary>
internal enum DbxRoute { Dual, Concurrent, Nonconcurrent }

/// <summary>
/// A dbx builder as PocketBase hands it to scripts: <c>$app.db()</c> and <c>auxDB()</c> (dualDBBuilder: SELECT and WITH
/// queries on the concurrent readers, everything else on the writer), and the concurrent and nonconcurrent builders.
/// Inside a transaction every query joins it, as PocketBase's transaction builder does.
/// </summary>
internal sealed class DbxDb(Db db, DbxRoute route, bool data, GoContext? context = null)
{
    /// <summary>The context of an app made by withContext, which its queries end with; null: the app's own.</summary>
    public GoContext? Context { get; } = context;
    public Db Db { get; } = db;
    public DbxRoute Route { get; } = route;
    /// <summary>The data database (dev mode prints its statements, as PocketBase does for it only).</summary>
    public bool IsData { get; } = data;

    /// <summary>dbx's NewQuery, routed by the text's first word on the dual builder.</summary>
    public DbxQuery NewQuery(string sql) => new(this, Route switch
    {
        DbxRoute.Concurrent => true,
        DbxRoute.Nonconcurrent => false,
        _ => IsSelect(sql),
    }, sql);

    // A statement: the writer on the dual builder.
    private DbxQuery Statement(string sql) => new(this, Route == DbxRoute.Concurrent, sql);

    public DbxSelect Select(string[] cols) => new DbxSelect(this).Select(cols);

    // PocketBase's dualDBBuilder.NewQuery: SELECT or WITH first (after spaces, any case) goes to the readers.
    private static bool IsSelect(string sql)
    {
        var i = 0;
        while (i < sql.Length)
        {
            var c = sql[i];
            if (c is '\t' or '\n' or '\v' or '\f' or '\r' or ' ' || (c >= 0x80 && char.IsWhiteSpace(c))) i++;
            else break;
        }
        var rest = sql.AsSpan(i);
        return rest.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase) || rest.StartsWith("WITH", StringComparison.OrdinalIgnoreCase);
    }

    // ---- dbx's Builder ---------------------------------------------------------------------------------------------

    public DbxQuery Insert(string table, Dictionary<string, object?> cols)
    {
        var names = cols.Keys.ToList();
        names.Sort(StringComparer.Ordinal);
        var p = new Dictionary<string, object?>(StringComparer.Ordinal);
        var columns = new List<string>(names.Count);
        var values = new List<string>(names.Count);
        foreach (var name in names)
        {
            columns.Add(DbxQuote.ColumnName(name));
            var value = cols[name];
            if (value is DbxExpr e) values.Add(e.Build(p));
            else
            {
                var pn = "p" + p.Count.ToString(CultureInfo.InvariantCulture);
                values.Add("{:" + pn + "}");
                p[pn] = value;
            }
        }
        var sql = names.Count == 0
            ? "INSERT INTO " + DbxQuote.TableName(table) + " DEFAULT VALUES"
            : "INSERT INTO " + DbxQuote.TableName(table) + " (" + string.Join(", ", columns) + ") VALUES (" + string.Join(", ", values) + ")";
        return Statement(sql).Bind(p);
    }

    public DbxQuery Update(string table, Dictionary<string, object?> cols, DbxExpr? where)
    {
        var names = cols.Keys.ToList();
        names.Sort(StringComparer.Ordinal);
        var p = new Dictionary<string, object?>(StringComparer.Ordinal);
        var lines = new List<string>(names.Count);
        foreach (var name in names)
        {
            var value = cols[name];
            var quoted = DbxQuote.ColumnName(name);
            if (value is DbxExpr e) lines.Add(quoted + "=" + e.Build(p));
            else
            {
                var pn = "p" + p.Count.ToString(CultureInfo.InvariantCulture);
                lines.Add(quoted + "={:" + pn + "}");
                p[pn] = value;
            }
        }
        var sql = "UPDATE " + DbxQuote.TableName(table) + " SET " + string.Join(", ", lines);
        if (where?.Build(p) is { Length: > 0 } w) sql += " WHERE " + w;
        return Statement(sql).Bind(p);
    }

    public DbxQuery Delete(string table, DbxExpr? where)
    {
        var sql = "DELETE FROM " + DbxQuote.TableName(table);
        var p = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (where?.Build(p) is { Length: > 0 } w) sql += " WHERE " + w;
        return Statement(sql).Bind(p);
    }

    public DbxQuery Upsert() => Failed("Upsert is not supported");

    public DbxQuery CreateTable(string table, Dictionary<string, string> cols, string[] options)
    {
        var names = cols.Keys.ToList();
        names.Sort(StringComparer.Ordinal);
        var sql = "CREATE TABLE " + DbxQuote.TableName(table) + " (" + string.Join(", ", names.Select(n => DbxQuote.ColumnName(n) + " " + cols[n])) + ")";
        foreach (var opt in options) sql += " " + opt;
        return Statement(sql);
    }

    public DbxQuery RenameTable(string oldName, string newName) =>
        Statement("ALTER TABLE " + DbxQuote.TableName(oldName) + " RENAME TO " + DbxQuote.TableName(newName));

    public DbxQuery DropTable(string table) => Statement("DROP TABLE " + DbxQuote.TableName(table));

    public DbxQuery TruncateTable(string table) => Statement("DELETE FROM " + DbxQuote.TableName(table));

    public DbxQuery AddColumn(string table, string col, string typ) =>
        Statement("ALTER TABLE " + DbxQuote.TableName(table) + " ADD " + DbxQuote.ColumnName(col) + " " + typ);

    public DbxQuery DropColumn(string table, string col) =>
        Statement("ALTER TABLE " + DbxQuote.TableName(table) + " DROP COLUMN " + DbxQuote.ColumnName(col));

    public DbxQuery RenameColumn(string table, string oldName, string newName) =>
        Statement("ALTER TABLE " + DbxQuote.TableName(table) + " RENAME COLUMN " + DbxQuote.ColumnName(oldName) + " TO " + DbxQuote.ColumnName(newName));

    public DbxQuery AlterColumn() => Failed("SQLite does not support altering column");
    public DbxQuery AddPrimaryKey() => Failed("SQLite does not support adding primary key");
    public DbxQuery DropPrimaryKey() => Failed("SQLite does not support dropping primary key");
    public DbxQuery AddForeignKey() => Failed("SQLite does not support adding foreign keys");
    public DbxQuery DropForeignKey() => Failed("SQLite does not support dropping foreign keys");

    public DbxQuery CreateIndex(string table, string name, string[] cols, bool unique) =>
        Statement((unique ? "CREATE UNIQUE INDEX " : "CREATE INDEX ") + DbxQuote.ColumnName(name) + " ON " + DbxQuote.TableName(table)
            + " (" + string.Join(", ", cols.Select(DbxQuote.ColumnName)) + ")");

    public DbxQuery DropIndex(string name) => Statement("DROP INDEX " + DbxQuote.ColumnName(name));

    private DbxQuery Failed(string error)
    {
        var q = Statement("");
        q.LastError = error;
        return q;
    }
}

/// <summary>
/// dbx's Query: its text with <c>{:name}</c> parameters, the values bound to them, and the calls that run it (Execute,
/// One, All, Row, Column, Rows). PocketBase's record and model queries add its execLockRetry hook (retries while the
/// database is locked, the query timeout, "; failed query: ..." after an error) and, for records, the hooks that read
/// rows into records.
/// </summary>
internal sealed partial class DbxQuery
{
    private readonly string _raw;
    private readonly string[] _placeholders;

    public DbxQuery(DbxDb owner, bool concurrent, string sql)
    {
        Owner = owner;
        Context = owner.Context;
        Concurrent = concurrent;
        Sql = sql;
        (_raw, _placeholders) = DbxQuote.Process(sql);
    }

    public DbxDb Owner { get; }

    /// <summary>The context the query ends with (dbx's WithContext); null: the app's own.</summary>
    public GoContext? Context { get; set; }

    public bool Concurrent { get; }
    public string Sql { get; }
    public Dictionary<string, object?> Params { get; private set; } = new(StringComparer.Ordinal);
    public string? LastError { get; set; }

    /// <summary>The query's context was canceled (PocketBase's recordQuery of an unknown collection).</summary>
    public bool Canceled { get; set; }

    /// <summary>PocketBase's execLockRetry exec hook.</summary>
    public bool LockRetry { get; set; }

    /// <summary>recordQuery's one and all hooks: rows read into records of this collection.</summary>
    public Collection? RecordsOf { get; set; }

    /// <summary>dbx's WithExecHook: given the query and its work, which it may run, skip or repeat.</summary>
    public Action<DbxQuery, Action>? ExecHook { get; private set; }

    /// <summary>dbx's WithOneHook and WithAllHook: given the query, the target and the scan of the rows into a target.</summary>
    public Action<DbxQuery, object?, Action<object?>>? OneHook { get; set; }

    /// <inheritdoc cref="OneHook"/>
    public Action<DbxQuery, object?, Action<object?>>? AllHook { get; set; }

    /// <summary>dbx's LogFunc, PerfFunc, QueryLogFunc and ExecLogFunc, set by a program.</summary>
    public DbxLogFuncs? Logs { get; set; }

    /// <summary>A query has one exec hook, so this one takes the place of PocketBase's lock retry.</summary>
    public DbxQuery WithExecHook(Action<DbxQuery, Action>? hook)
    {
        ExecHook = hook;
        LockRetry = false;
        return this;
    }

    public DbxQuery Bind(Dictionary<string, object?> p)
    {
        if (Params.Count == 0) Params = p;
        else
            foreach (var (k, v) in p) Params[k] = v;
        return this;
    }

    /// <summary>dbx's Query.Execute; null when an exec hook didn't run it.</summary>
    public DbxResult? Execute() => ExecWrap(() => Run("Execute", (c, args) => DbxDriver.Exec(c, _raw, args)));

    /// <summary>
    /// A transaction the text leaves open on a pooled connection is rolled back (the SQL console). PocketBase keeps it, so
    /// that connection goes on reading the old data.
    /// </summary>
    public bool EndsTransactions { get; set; }

    /// <summary>dbx's Query.Rows (no exec hook); no more than <paramref name="maxRows"/> are read.</summary>
    public DbxRows Rows(int maxRows = int.MaxValue) => RowsCore(maxRows);

    /// <summary>
    /// dbx's Query.One; returns the record recordQuery's hook read into a Record target, which takes the target's
    /// place (Go's <c>*v = *record</c>), or null.
    /// </summary>
    public object? One(object? target)
    {
        object? replacement = null;
        ExecWrap(() =>
        {
            var rows = RowsCore(1);
            if (OneHook is { } hook) hook(this, target, to => DbxScan.One(rows, to));
            else if (RecordsOf is { } collection && target is Rec)
            {
                var data = new DbxNullStringMap();
                DbxScan.One(rows, data);
                replacement = DbxScan.RecordFrom(collection, data);
            }
            else DbxScan.One(rows, target);
            return 0;
        });
        return replacement;
    }

    public void All(object? target) => ExecWrap(() =>
    {
        var rows = RowsCore(int.MaxValue);
        if (AllHook is { } hook) hook(this, target, to => DbxScan.All(rows, to));
        else if (RecordsOf is { } collection && target is GoSlice { Elem: { Kind: GoKind.Ptr, Elem.Kind: GoKind.Record } } slice)
        {
            var maps = new GoSlice(DbxType.NullStringMap);
            DbxScan.All(rows, maps);
            slice.Items = [.. maps.Items.Select(m => (object?)DbxScan.RecordFrom(collection, (DbxNullStringMap)m!))];
        }
        else DbxScan.All(rows, target);
        return 0;
    });

    public void Row(object?[] targets) => ExecWrap(() =>
    {
        DbxScan.Row(RowsCore(1), targets);
        return 0;
    });

    public void Column(object? target) => ExecWrap(() =>
    {
        DbxScan.Column(RowsCore(int.MaxValue), target);
        return 0;
    });

    private DbxRows RowsCore(int maxRows) => Run("Query", (c, args) => DbxDriver.Query(c, _raw, args, maxRows));

    // The last error first (and cleared), then the parameters, then the driver on a connection of the right pool.
    private T Run<T>(string kind, Func<Microsoft.Data.Sqlite.SqliteConnection, object?[], T> work)
    {
        var error = LastError;
        LastError = null;
        if (error is not null) throw new DbxError(error);
        var values = new object?[_placeholders.Length];
        for (var i = 0; i < _placeholders.Length; i++)
            values[i] = Params.TryGetValue(_placeholders[i], out var v) ? v : throw new DbxError("Named parameter not found: " + _placeholders[i]);
        var started = Stopwatch.GetTimestamp();
        object? done = null;
        DbxError? failed = null;
        try
        {
            if (Canceled) throw new DbxError(GoContext.CanceledText);
            if (Context?.Err() is { } over) throw new DbxError(over);
            var args = DbxDriver.Args(values);
            var result = Owner.Db.Dbx(Concurrent, LockRetry, c =>
            {
                try { return work(c, args); }
                finally { if (EndsTransactions) DbxDriver.EndTransaction(c); }
            }, Context?.DeadlineMs);
            done = result;
            return result;
        }
        catch (DbxError e) when (Logs is not null)
        {
            failed = e;
            throw;
        }
        finally
        {
            Logs?.Write(this, kind, Stopwatch.GetElapsedTime(started), LogSql(), done, failed);
            if (Owner.IsData && Db.PrintSql)
            {
                // PocketBase's QueryLogFunc and ExecLogFunc in dev mode: float64(t.Milliseconds()) with "%.2f".
                var ms = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                Console.Out.Write(GoColor.Paint("90", "[" + ms.ToString(CultureInfo.InvariantCulture) + ".00ms] " + NormalizeSqlLog(LogSql()) + "\n"));
            }
        }
    }

    private static readonly int[] s_retryIntervals = [50, 100, 150, 200, 300, 400, 500, 700, 1000];
    private const int MaxLockRetries = 12;

    // dbx's execWrap with PocketBase's execLockRetry hook when set.
    private T? ExecWrap<T>(Func<T> op)
    {
        if (ExecHook is { } hook)
        {
            var result = default(T);
            hook(this, () => result = op());
            return result;
        }
        if (!LockRetry) return op();
        var attempt = 1;
        while (true)
        {
            try
            {
                return op();
            }
            catch (DbxError ex) when (attempt <= MaxLockRetries
                && (ex.Message.Contains("database is locked", StringComparison.Ordinal) || ex.Message.Contains("table is locked", StringComparison.Ordinal)))
            {
                Thread.Sleep(s_retryIntervals[Math.Min(attempt, s_retryIntervals.Length - 1)]);
                attempt++;
            }
            catch (DbxError ex) when (!ex.NoRows)
            {
                throw new DbxError(ex.Message + "; failed query: " + Sql);
            }
        }
    }

    // dbx's logSQL: each parameter written into the text (texts quoted, bytes in hex, others as Go's %v).
    private string LogSql()
    {
        var s = Sql;
        foreach (var (k, v0) in Params)
        {
            var v = v0 switch
            {
                GoInstant t => GoDate.Format(t),
                GoJsonRaw j => string.IsNullOrEmpty(j.Raw) ? null : j.Raw,
                GoJsonMap m => m.Json(),
                GoJsonArray a => a.Json(),
                var other => other,
            };
            var sv = v switch
            {
                string str => "'" + str.Replace("'", "''", StringComparison.Ordinal) + "'",
                byte[] bytes => "0x" + Convert.ToHexStringLower(bytes),
                _ => GoV(v),
            };
            s = s.Replace("{:" + k + "}", sv, StringComparison.Ordinal);
        }
        return s;
    }

    private const int MaxLogDepth = 1000;
    private const int MaxLogLength = 1 << 20;

    // fmt's %v of a parameter: lists as [a b], maps as map[k:v] with sorted keys, nil as <nil>, a time as Go's
    // Time.String. Written without recursion; past 1,000 levels or 1 MB (a script's cyclic value) it ends with "...".
    private static string GoV(object? value)
    {
        var sb = new System.Text.StringBuilder();
        var pending = new Stack<(object? Value, string? Text, int Depth)>();
        pending.Push((value, null, 0));
        while (pending.Count > 0)
        {
            if (sb.Length > MaxLogLength)
            {
                sb.Append("...");
                break;
            }
            var (v, text, depth) = pending.Pop();
            if (text is not null)
            {
                sb.Append(text);
                continue;
            }
            switch (v)
            {
                case List<object?> or Dictionary<string, object?> when depth >= MaxLogDepth:
                    sb.Append("...");
                    break;
                case List<object?> list:
                    sb.Append('[');
                    pending.Push((null, "]", depth));
                    for (var i = list.Count - 1; i >= 0; i--)
                    {
                        pending.Push((list[i], null, depth + 1));
                        if (i > 0) pending.Push((null, " ", depth));
                    }
                    break;
                case Dictionary<string, object?> map:
                    sb.Append("map[");
                    pending.Push((null, "]", depth));
                    var keys = map.Keys.ToList();
                    keys.Sort(StringComparer.Ordinal);
                    for (var i = keys.Count - 1; i >= 0; i--)
                    {
                        pending.Push((map[keys[i]], null, depth + 1));
                        pending.Push((null, (i > 0 ? " " : "") + keys[i] + ":", depth));
                    }
                    break;
                case DateTime dt:
                    sb.Append(GoTime.From(dt).ToString());
                    break;
                case GoInstant t:
                    sb.Append(GoDate.Format(t));
                    break;
                case byte[] bytes:
                    sb.Append('[').AppendJoin(' ', bytes).Append(']');
                    break;
                case GoOpaque o:
                    sb.Append(o.Text());
                    break;
                default:
                    sb.Append(DbxScan.AsString(v));
                    break;
            }
        }
        return sb.ToString();
    }

    // PocketBase's normalizeSQLLog: the {{ }} and [[ ]] marks shown as backticks, <nil> as NULL.
    private static string NormalizeSqlLog(string sql)
    {
        sql = LogColumnPair().Replace(sql, "`$1`.`$2`");
        sql = LogTablePair().Replace(sql, "`$1`.`$2`");
        sql = LogTableOpen().Replace(sql, "$1`");
        sql = LogTableClose().Replace(sql, "`$1");
        sql = LogColumnOpen().Replace(sql, "$1`");
        sql = LogColumnClose().Replace(sql, "`$1");
        return sql.Replace("<nil>", "NULL", StringComparison.Ordinal);
    }

    [GeneratedRegex(@"\[\[([^\[\]\{\}\.]+)\.([^\[\]\{\}\.]+)\]\]")]
    private static partial Regex LogColumnPair();

    [GeneratedRegex(@"\{\{([^\[\]\{\}\.]+)\.([^\[\]\{\}\.]+)\}\}")]
    private static partial Regex LogTablePair();

    [GeneratedRegex(@"([^'""])?\{\{")]
    private static partial Regex LogTableOpen();

    [GeneratedRegex(@"\}\}([^'""])?")]
    private static partial Regex LogTableClose();

    [GeneratedRegex(@"([^'""])?\[\[")]
    private static partial Regex LogColumnOpen();

    [GeneratedRegex(@"\]\]([^'""])?")]
    private static partial Regex LogColumnClose();
}

/// <summary>What a program's dbx log functions get after each statement: its kind, time, text, result and error.</summary>
internal abstract class DbxLogFuncs
{
    /// <param name="query">The query.</param>
    /// <param name="kind">"Execute" or "Query".</param>
    /// <param name="took">How long the driver took.</param>
    /// <param name="sql">The text with its values written in.</param>
    /// <param name="result">The <see cref="DbxResult"/> or the <see cref="DbxRows"/>; null after an error.</param>
    /// <param name="error">The error, if any.</param>
    public abstract void Write(DbxQuery query, string kind, TimeSpan took, string sql, object? result, DbxError? error);
}

/// <summary>dbx's SelectQuery, built by its SQLite query builder (<see cref="DbxQueryBuilder"/>).</summary>
internal sealed class DbxSelect(DbxDb owner)
{
    private string _pre = "", _post = "", _option = "";
    private string[] _selects = [], _from = [], _orderBy = [], _groupBy = [];
    private bool _distinct;
    private DbxExpr? _where, _having;
    private readonly List<DbxJoin> _joins = [];
    private readonly List<DbxUnion> _unions = [];
    private long _limit = -1, _offset;
    private Dictionary<string, object?> _params = new(StringComparer.Ordinal);

    public DbxDb Owner { get; } = owner;

    /// <summary>The context the built queries end with (dbx's WithContext); null: the app's own.</summary>
    public GoContext? Context { get; set; } = owner.Context;

    /// <summary>dbx's SelectQuery.Info: the query's parts under the names goja gives Go's fields.</summary>
    public Dictionary<string, object?> Info() => new(StringComparer.Ordinal)
    {
        ["preFragment"] = _pre, ["postFragment"] = _post, ["builder"] = Owner, ["selects"] = _selects.ToList(), ["distinct"] = _distinct,
        ["selectOption"] = _option, ["from"] = _from.ToList(), ["where"] = _where,
        ["join"] = _joins.ConvertAll(j => (object?)new Dictionary<string, object?> { ["join"] = j.Join, ["table"] = j.Table, ["on"] = j.On }),
        ["orderBy"] = _orderBy.ToList(), ["groupBy"] = _groupBy.ToList(), ["having"] = _having,
        ["union"] = _unions.ConvertAll(u => (object?)new Dictionary<string, object?> { ["all"] = u.All, ["query"] = u.Query }),
        ["limit"] = _limit, ["offset"] = _offset, ["params"] = _params, ["context"] = Context ?? GoContext.Background,
    };

    /// <summary>The query's context was canceled before it ran (PocketBase's recordQuery of an unknown collection).</summary>
    public bool Canceled { get; set; }

    /// <summary>PocketBase's build hook: what each built query gets (the lock retry, the record hooks).</summary>
    public Action<DbxQuery>? BuildHook { get; set; }

    public DbxSelect Select(string[] cols) { _selects = cols; return this; }
    public DbxSelect AndSelect(string[] cols) { _selects = [.. _selects, .. cols]; return this; }
    public DbxSelect Distinct(bool v) { _distinct = v; return this; }
    public DbxSelect SelectOption(string option) { _option = option; return this; }
    public DbxSelect From(string[] tables) { _from = tables; return this; }
    public DbxSelect Where(DbxExpr? e) { _where = e; return this; }
    public DbxSelect AndWhere(DbxExpr? e) { _where = DbxAndOrExp.And(_where, e); return this; }
    public DbxSelect OrWhere(DbxExpr? e) { _where = DbxAndOrExp.Or(_where, e); return this; }
    public DbxSelect AddJoin(string kind, string table, DbxExpr? on) { _joins.Add(new(kind, table, on)); return this; }
    public DbxSelect OrderBy(string[] cols) { _orderBy = cols; return this; }
    public DbxSelect AndOrderBy(string[] cols) { _orderBy = [.. _orderBy, .. cols]; return this; }
    public DbxSelect GroupBy(string[] cols) { _groupBy = cols; return this; }
    public DbxSelect AndGroupBy(string[] cols) { _groupBy = [.. _groupBy, .. cols]; return this; }
    public DbxSelect Having(DbxExpr? e) { _having = e; return this; }
    public DbxSelect AndHaving(DbxExpr? e) { _having = DbxAndOrExp.And(_having, e); return this; }
    public DbxSelect OrHaving(DbxExpr? e) { _having = DbxAndOrExp.Or(_having, e); return this; }
    public DbxSelect AddUnion(DbxQuery? q, bool all) { _unions.Add(new(all, q)); return this; }
    public DbxSelect Limit(long limit) { _limit = limit; return this; }
    public DbxSelect Offset(long offset) { _offset = offset; return this; }
    public DbxSelect Bind(Dictionary<string, object?> p) { _params = p; return this; }
    public DbxSelect PreFragment(string s) { _pre = s; return this; }
    public DbxSelect PostFragment(string s) { _post = s; return this; }

    public DbxSelect AndBind(Dictionary<string, object?> p)
    {
        if (_params.Count == 0) _params = p;
        else
            foreach (var (k, v) in p) _params[k] = v;
        return this;
    }

    /// <summary>dbx's SelectQuery.Build: the clauses, then ORDER BY and LIMIT, the post fragment and the unions.</summary>
    public DbxQuery Build()
    {
        var p = new Dictionary<string, object?>(_params, StringComparer.Ordinal);
        var clauses = new[]
        {
            _pre,
            DbxQueryBuilder.BuildSelect(_selects, _distinct, _option),
            DbxQueryBuilder.BuildFrom(_from),
            DbxQueryBuilder.BuildJoin(_joins, p),
            DbxQueryBuilder.BuildWhere(_where, p),
            DbxQueryBuilder.BuildGroupBy(_groupBy),
            DbxQueryBuilder.BuildHaving(_having, p),
        };
        var sql = string.Join(" ", clauses.Where(c => c.Length > 0));
        sql = DbxQueryBuilder.BuildOrderByAndLimit(sql, _orderBy, _limit, _offset);
        if (_post.Length > 0) sql += " " + _post;
        sql = DbxQueryBuilder.CombineUnion(sql, DbxQueryBuilder.BuildUnion(_unions, p));
        var q = new DbxQuery(Owner, Owner.Route != DbxRoute.Nonconcurrent, sql).Bind(p);
        q.Canceled = Canceled;
        q.Context = Context;
        BuildHook?.Invoke(q);
        return q;
    }

    // dbx's TableMapper (GetTableName) when the query has no FROM: the target's table, if it names one.
    private void MapTable(object? target)
    {
        if (_from.Length > 0) return;
        if (DbxModel.TableName(target) is { Length: > 0 } table) _from = [table];
    }

    public object? One(object? target)
    {
        MapTable(target);
        return Build().One(target);
    }

    public void All(object? target)
    {
        MapTable(target);
        Build().All(target);
    }

    public DbxRows Rows() => Build().Rows();
    public void Row(object?[] targets) => Build().Row(targets);
    public void Column(object? target) => Build().Column(target);

    /// <summary>
    /// dbx's SelectQuery.Model: the row whose primary key is <paramref name="pk"/> into the model, a pointer to a struct
    /// (its one primary key column from dbx's struct info).
    /// </summary>
    public object? Model(object? pk, object? model)
    {
        var info = DbxModel.InfoOf(DbxModel.SelectStructType(model));
        if (info.PkNames.Count == 0) throw new DbxError(DbxModel.MissingPk);
        if (info.PkNames.Count > 1) throw new DbxError(DbxModel.CompositePk);
        var column = info.NameMap[info.PkNames[0]].DbName;
        return AndWhere(new DbxHashExp(new Dictionary<string, object?>(StringComparer.Ordinal) { [column] = pk })).One(model);
    }
}
