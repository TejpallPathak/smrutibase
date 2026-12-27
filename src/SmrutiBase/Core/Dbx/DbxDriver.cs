using System.Globalization;
using System.Text;
using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace SmrutiBase;

/// <summary>An error the JavaScript plugin made in place of a Go error, with Go's text (goja's GoError).</summary>
internal interface IGoError;

/// <summary>A Go error from dbx, database/sql or the SQLite driver, with Go's text. <see cref="NoRows"/> is sql.ErrNoRows.</summary>
internal sealed class DbxError(string message, bool noRows = false) : Exception(message)
{
    public const string NoRowsText = "sql: no rows in result set";

    public bool NoRows { get; } = noRows;

    public static DbxError NoRowsError() => new(NoRowsText, noRows: true);
}

/// <summary>A JavaScript function as a query argument (goja exports it as a Go func).</summary>
internal sealed class GoFuncValue
{
    public static readonly GoFuncValue Instance = new();
}

/// <summary>database/sql's Result: the rows a statement changed and the last inserted rowid, as the driver read them.</summary>
internal sealed class DbxResult(long rowsAffected, long lastInsertId)
{
    public long RowsAffected { get; } = rowsAffected;
    public long LastInsertId { get; } = lastInsertId;
}

/// <summary>
/// The rows a query gave, read whole (the connection goes back to its pool at once): the columns with their declared
/// types, the values as modernc.org/sqlite gives them to database/sql (long, double, string, byte[], null, and a
/// <see cref="GoTime"/> for a DATE, DATETIME or TIMESTAMP column), and the error that ended the reading, if any.
/// </summary>
internal sealed class DbxRows
{
    public required string[] Columns { get; init; }
    /// <summary>Each column's declared type in upper case, empty for an expression (sql.ColumnType.DatabaseTypeName).</summary>
    public string[] DeclTypes { get; init; } = [];
    public List<object?[]> Data { get; } = [];
    public string? IterError { get; set; }
    public int Position { get; set; } = -1;
    public bool Closed { get; set; }

    /// <summary>database/sql's Rows.Next: false at the end or once closed.</summary>
    public bool Next()
    {
        if (Closed) return false;
        if (Position + 1 >= Data.Count)
        {
            Position = Data.Count;
            Closed = true;
            return false;
        }
        Position++;
        return true;
    }

    public object?[] Current => Data[Position];
}

/// <summary>
/// PocketBase's SQLite driver (modernc.org/sqlite) as dbx reaches it through Go's database/sql: a script run statement
/// by statement with its <c>?</c> parameters bound in order, the values it reads, and its error texts
/// ("SQL logic error: no such table: x (1)").
/// </summary>
internal static class DbxDriver
{
    private const int SqliteRow = 100, SqliteDone = 101, SqliteInterrupt = 9;

    /// <summary>database/sql's driverArgs: each argument as a driver value, or Go's "sql: converting argument $N type" error.</summary>
    public static object?[] Args(object?[] args)
    {
        var r = new object?[args.Length];
        for (var i = 0; i < args.Length; i++)
        {
            try
            {
                r[i] = DriverValue(args[i]);
            }
            catch (DbxError ex)
            {
                throw new DbxError("sql: converting argument $" + (i + 1).ToString(CultureInfo.InvariantCulture) + " type: " + ex.Message);
            }
        }
        return r;
    }

    // driver.DefaultParameterConverter, with the Valuer types PocketBase's values have.
    private static object? DriverValue(object? v) => v switch
    {
        null or long or double or string or bool or byte[] or GoTime => v,
        int i => (long)i,
        float f => (double)f,
        IGoNamedNumber n => n.Number,
        DateTime dt => GoTime.From(dt),
        GoInstant t => GoDate.Format(t),
        GoJsonRaw j => string.IsNullOrEmpty(j.Raw) ? null : j.Raw,
        GeoPoint p => p.ToString(),
        GoJsonMap m => m.Json(),
        GoJsonArray a => a.Json(),
        GoPtr p => p.Value is null ? null : DriverValue(p.Value),
        GoSlice s => throw new DbxError("unsupported type " + DbxType.SliceOf(s.Elem).Name + ", a slice of " + s.Elem.KindName),
        GoOpaque o => throw new DbxError("unsupported type " + o.Type + ", a " + o.Kind),
        GoNamedSlice s => throw new DbxError("unsupported type " + s.GoType + ", a slice of " + s.ElementKind),
        List<object?> => throw new DbxError("unsupported type []interface {}, a slice of interface"),
        System.Numerics.BigInteger => throw new DbxError("unsupported type big.Int, a struct"),
        Dictionary<string, object?> => throw new DbxError("unsupported type map[string]interface {}, a map"),
        GoFuncValue => throw new DbxError("unsupported type func(goja.FunctionCall) goja.Value, a func"),
        _ => throw new DbxError("unsupported type " + GoTypes.NameOf(v, deref: true) + ", a " + GoTypes.KindOf(v, deref: true)),
    };

    /// <summary>
    /// modernc's exec: every statement of <paramref name="sql"/> prepared, bound and stepped to its end; the result is
    /// sqlite3_changes and sqlite3_last_insert_rowid after the last one.
    /// </summary>
    public static DbxResult Exec(SqliteConnection c, string sql, object?[] args)
    {
        var db = c.Handle!;
        ReadOnlySpan<byte> rest = Encoding.UTF8.GetBytes(sql);
        DbxResult? result = null;
        while (rest.Length > 0)
        {
            var rc = raw.sqlite3_prepare_v2(db, rest, out var stmt, out var tail);
            if (rc != 0)
            {
                stmt?.Dispose();
                throw Error(c, rc);
            }
            if (tail.Length >= rest.Length) rest = [];
            else rest = tail;
            if (stmt is null || stmt.IsInvalid) continue;
            using (stmt)
            {
                Bind(stmt, args);
                rc = raw.sqlite3_step(stmt);
                while (rc == SqliteRow) rc = raw.sqlite3_step(stmt);
                if (rc != SqliteDone) throw Error(c, rc);
                result = new DbxResult(raw.sqlite3_changes(db), raw.sqlite3_last_insert_rowid(db));
            }
        }
        return result ?? new DbxResult(0, 0);
    }

    /// <summary>
    /// modernc's query: the statements run in order; the rows are those of the last statement, or of the last one that
    /// gave a row when more text follows it (of the first when none did), read up to <paramref name="maxRows"/>. An error on the first step is the
    /// query's error; one while reading later rows ends the rows (<see cref="DbxRows.IterError"/>).
    /// </summary>
    public static DbxRows Query(SqliteConnection c, string sql, object?[] args, int maxRows = int.MaxValue)
    {
        var db = c.Handle!;
        ReadOnlySpan<byte> rest = Encoding.UTF8.GetBytes(sql);
        DbxRows? rows = null;
        while (rest.Length > 0)
        {
            var rc = raw.sqlite3_prepare_v2(db, rest, out var stmt, out var tail);
            if (rc != 0)
            {
                stmt?.Dispose();
                throw Error(c, rc);
            }
            if (tail.Length >= rest.Length) rest = [];
            else rest = tail;
            if (stmt is null || stmt.IsInvalid) continue;
            using (stmt)
            {
                Bind(stmt, args);
                rc = raw.sqlite3_step(stmt);
                if (rc == SqliteRow)
                {
                    rows = Read(c, stmt, maxRows);
                }
                else if (rc == SqliteDone)
                {
                    // the last statement's empty result takes the place of earlier rows (not with anything after its ';')
                    if (rows is null || rest.Length == 0) rows = new DbxRows { Columns = Names(stmt), DeclTypes = DeclTypes(stmt) };
                }
                else throw Error(c, rc);
            }
        }
        return rows ?? new DbxRows { Columns = [] };
    }

    // Reads the rows of a statement whose first step gave a row.
    private static DbxRows Read(SqliteConnection c, sqlite3_stmt stmt, int maxRows)
    {
        var names = Names(stmt);
        var decl = DeclTypes(stmt);
        var rows = new DbxRows { Columns = names, DeclTypes = decl };
        while (true)
        {
            var row = new object?[names.Length];
            for (var i = 0; i < names.Length; i++) row[i] = Value(stmt, i, decl[i]);
            rows.Data.Add(row);
            if (rows.Data.Count >= maxRows) break;
            var rc = raw.sqlite3_step(stmt);
            if (rc == SqliteRow) continue;
            if (rc != SqliteDone) rows.IterError = Error(c, rc).Message;
            break;
        }
        return rows;
    }

    /// <summary>Rolls back the transaction that <paramref name="c"/> has open, if any.</summary>
    public static void EndTransaction(SqliteConnection c)
    {
        if (raw.sqlite3_get_autocommit(c.Handle!) == 0) raw.sqlite3_exec(c.Handle!, "ROLLBACK");
    }

    private static string[] DeclTypes(sqlite3_stmt stmt)
    {
        var types = new string[raw.sqlite3_column_count(stmt)];
        for (var i = 0; i < types.Length; i++) types[i] = (raw.sqlite3_column_decltype(stmt, i).utf8_to_string() ?? "").ToUpperInvariant();
        return types;
    }

    private static string[] Names(sqlite3_stmt stmt)
    {
        var n = raw.sqlite3_column_count(stmt);
        var names = new string[n];
        for (var i = 0; i < n; i++) names[i] = raw.sqlite3_column_name(stmt, i).utf8_to_string() ?? "";
        return names;
    }

    // modernc's rows.Next: a column's value by its storage class, a DATE, DATETIME or TIMESTAMP column's text as a time.
    private static object? Value(sqlite3_stmt stmt, int i, string decltype)
    {
        var isTime = decltype is "DATE" or "DATETIME" or "TIMESTAMP";
        switch (raw.sqlite3_column_type(stmt, i))
        {
            case raw.SQLITE_INTEGER:
                return raw.sqlite3_column_int64(stmt, i); // in a DATETIME column too (PocketBase doesn't set _inttotime)
            case raw.SQLITE_FLOAT:
                return raw.sqlite3_column_double(stmt, i);
            case raw.SQLITE_TEXT:
                var text = GoUtf8.Decode(raw.sqlite3_column_blob(stmt, i)); // the text's bytes as they are stored
                return isTime ? ParseTime(text) : text;
            case raw.SQLITE_BLOB:
                return raw.sqlite3_column_blob(stmt, i).ToArray();
            default:
                return null;
        }
    }

    private static readonly string[] s_timeFormats =
    [
        "2006-01-02 15:04:05.999999999-07:00",
        "2006-01-02T15:04:05.999999999-07:00",
        "2006-01-02 15:04:05.999999999",
        "2006-01-02T15:04:05.999999999",
        "2006-01-02 15:04",
        "2006-01-02T15:04",
        "2006-01-02",
    ];

    /// <summary>modernc's parseTime: Go's Time.String() form, then its formats (a trailing Z dropped); otherwise the text.</summary>
    internal static object ParseTime(string s)
    {
        var x = s.IndexOf("m=", StringComparison.Ordinal);
        var t = x > 0 ? s[..x] : s;
        if (GoTime.TryParse("2006-01-02 15:04:05.999999999 -0700 MST", GoTrimSpace(t), out var parsed)) return parsed;
        var ts = s.EndsWith('Z') ? s[..^1] : s;
        foreach (var f in s_timeFormats)
            if (GoTime.TryParse(f, ts, out parsed)) return parsed;
        return s;
    }

    // Go's strings.TrimSpace: the Unicode white space characters (unicode.IsSpace).
    private static string GoTrimSpace(string s) => s.Trim('\t', '\n', '\v', '\f', '\r', ' ', '\u0085', '\u00A0', '\u1680',
        '\u2000', '\u2001', '\u2002', '\u2003', '\u2004', '\u2005', '\u2006', '\u2007', '\u2008', '\u2009', '\u200A',
        '\u2028', '\u2029', '\u202F', '\u205F', '\u3000');

    // modernc's bind: ?, ?NNN and $NNN by position; named parameters are missing (dbx passes none).
    private static void Bind(sqlite3_stmt stmt, object?[] args)
    {
        var n = raw.sqlite3_bind_parameter_count(stmt);
        for (var i = 1; i <= n; i++)
        {
            var name = raw.sqlite3_bind_parameter_name(stmt, i).utf8_to_string() ?? "";
            var ord = i;
            if (name.Length > 0)
            {
                ord = 0;
                if (name[0] is '?' or '$' && name.Length > 1 && name[1] is >= '1' and <= '9'
                    && int.TryParse(name.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out var k)) ord = k;
            }
            if (ord < 1 || ord > args.Length)
                throw new DbxError(name.Length > 0 ? "missing named argument " + Mail.GoMime.Quote(name[1..]) : "missing argument with index " + i.ToString(CultureInfo.InvariantCulture));
            var rc = args[ord - 1] switch
            {
                null => raw.sqlite3_bind_null(stmt, i),
                long l => raw.sqlite3_bind_int64(stmt, i, l),
                double d => raw.sqlite3_bind_double(stmt, i, d),
                bool b => raw.sqlite3_bind_int(stmt, i, b ? 1 : 0),
                byte[] bytes => bytes.Length == 0 ? raw.sqlite3_bind_zeroblob(stmt, i, 0) : raw.sqlite3_bind_blob(stmt, i, bytes),
                string s => raw.sqlite3_bind_text(stmt, i, s),
                GoTime t => raw.sqlite3_bind_text(stmt, i, t.ToString()),
                var other => throw new DbxError("sql: unsupported argument type " + other.GetType().Name),
            };
            if (rc != 0) throw new DbxError(raw.sqlite3_errstr(rc).utf8_to_string() + " (" + rc.ToString(CultureInfo.InvariantCulture) + ")");
        }
    }

    // modernc's errstr: "errstr: errmsg (code)", or "errstr (code)" when the message is the code's own text. A stopped
    // statement on a reader whose query clock ran out is Go's context error.
    private static DbxError Error(SqliteConnection c, int rc)
    {
        var db = c.Handle!;
        if ((rc & 0xff) == SqliteInterrupt && Db.DeadlineFired(c)) return new DbxError("context deadline exceeded");
        var ext = raw.sqlite3_extended_errcode(db);
        if ((ext & 0xff) == (rc & 0xff)) rc = ext;
        var str = raw.sqlite3_errstr(rc).utf8_to_string() ?? "";
        var busy = (rc & 0xff) == 5 ? " (SQLITE_BUSY)" : "";
        var msg = raw.sqlite3_errmsg(db).utf8_to_string() ?? "";
        var code = rc.ToString(CultureInfo.InvariantCulture);
        return new DbxError(msg == str ? str + " (" + code + ")" + busy : str + ": " + msg + " (" + code + ")" + busy);
    }
}
