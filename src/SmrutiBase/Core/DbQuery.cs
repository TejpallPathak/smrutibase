using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace SmrutiBase;

/// <summary>
/// Raw SQL on the app's database (PocketBase's <c>app.DB()</c> with dbx). Inside
/// <see cref="SmrutiApp.RunInTransactionAsync"/> every query joins the transaction.
/// </summary>
public sealed class AppDb
{
    private readonly Db _db;

    internal AppDb(Db db) => _db = db;

    /// <summary>
    /// A query (dbx's NewQuery): <c>{:name}</c> is a bound parameter (see <see cref="DbQuery.Bind"/>), <c>{{name}}</c> a
    /// quoted table name and <c>[[name]]</c> a quoted column name (<c>[[t.col]]</c> quotes both parts).
    /// </summary>
    public DbQuery NewQuery(string sql) => new(_db, sql);
}

/// <summary>One SQL statement with its parameters (dbx's Query).</summary>
public sealed partial class DbQuery
{
    private readonly Db _db;
    private readonly string _sql;
    private readonly List<string> _placeholders;
    private DbParams _params = new();

    internal DbQuery(Db db, string sql)
    {
        _db = db;
        (_sql, _placeholders) = Process(sql);
    }

    /// <summary>The SQL as it runs: placeholders numbered, names quoted.</summary>
    public string Sql => _sql;

    /// <summary>Sets parameter values; a name bound before gets the new value (dbx's Bind).</summary>
    public DbQuery Bind(IReadOnlyDictionary<string, object?> parameters)
    {
        foreach (var (k, v) in parameters) _params[k] = v;
        return this;
    }

    /// <summary>
    /// Runs a statement that changes data, on the writer; returns the number of rows changed. A SQLite error is thrown
    /// as <see cref="DbQueryException"/>, worded as PocketBase's driver words it.
    /// </summary>
    public async Task<int> ExecuteAsync()
    {
        var values = Values();
        try
        {
            return await _db.WriteAsync((c, tx) =>
            {
                using var cmd = Command(c, tx, values);
                return cmd.ExecuteNonQuery();
            }).ConfigureAwait(false);
        }
        catch (SqliteException ex)
        {
            throw new DbQueryException(ex);
        }
    }

    /// <summary>Every row, as column name to value (long, double, string, byte[] or null, as SQLite has it).</summary>
    public Task<List<Dictionary<string, object?>>> AllAsync() => Task.FromResult(Rows(int.MaxValue));

    /// <summary>The first row, or null when there is none.</summary>
    public Task<Dictionary<string, object?>?> OneAsync() => Task.FromResult(Rows(1).FirstOrDefault());

    private List<Dictionary<string, object?>> Rows(int max)
    {
        var values = Values();
        try
        {
            using var lease = _db.Read();
            using var cmd = Command(lease.Connection, null, values);
            using var r = cmd.ExecuteReader();
            var rows = new List<Dictionary<string, object?>>();
            while (rows.Count < max && r.Read())
            {
                var row = new Dictionary<string, object?>(r.FieldCount, StringComparer.Ordinal);
                for (var i = 0; i < r.FieldCount; i++) row[r.GetName(i)] = r.IsDBNull(i) ? null : r.GetValue(i);
                rows.Add(row);
            }
            return rows;
        }
        catch (SqliteException ex)
        {
            throw new DbQueryException(ex);
        }
    }

    private SqliteCommand Command(SqliteConnection c, SqliteTransaction? tx, List<object?> values)
    {
        var cmd = Db.Command(c, tx, _sql, timed: false); // PocketBase's DB().NewQuery has no query timeout
        for (var i = 0; i < values.Count; i++)
            cmd.Parameters.AddWithValue("$p" + (i + 1).ToString(CultureInfo.InvariantCulture), values[i] ?? DBNull.Value);
        return cmd;
    }

    // dbx's replacePlaceholders: the values in placeholder order; a name without a value is an error.
    private List<object?> Values()
    {
        var values = new List<object?>(_placeholders.Count);
        foreach (var name in _placeholders)
        {
            if (!_params.TryGetValue(name, out var v)) throw new InvalidOperationException("Named parameter not found: " + name);
            values.Add(GoCast.Plain(v) switch
            {
                bool b => b ? 1L : 0L,
                GoInstant t => GoDate.Format(t),
                GoJsonRaw j => j.Raw,
                GeoPoint p => p.ToString(),
                var x => x,
            });
        }
        return values;
    }

    // dbx's processSQL: {:name} placeholders first, then {{table}} and [[column]] quoting.
    private static (string Sql, List<string> Placeholders) Process(string sql)
    {
        var names = new List<string>();
        sql = PlaceholderRegex().Replace(sql, m =>
        {
            names.Add(m.Value[2..^1]);
            return "$p" + names.Count.ToString(CultureInfo.InvariantCulture);
        });
        sql = QuoteRegex().Replace(sql, m => m.Value[0] == '{' ? QuoteTableName(m.Value[2..^2]) : QuoteColumnName(m.Value[2..^2]));
        return (sql, names);
    }

    // DB.QuoteTableName and QuoteColumnName with the SQLite builder's simple quoting (a part holding a backtick stays as it is).
    private static string QuoteTableName(string s)
    {
        if (s.Contains('(') || s.Contains("{{", StringComparison.Ordinal)) return s;
        if (!s.Contains('.')) return QuoteSimple(s);
        return string.Join(".", s.Split('.').Select(QuoteSimple));
    }

    private static string QuoteColumnName(string s)
    {
        if (s.Contains('(') || s.Contains("{{", StringComparison.Ordinal) || s.Contains("[[", StringComparison.Ordinal)) return s;
        var prefix = "";
        var dot = s.LastIndexOf('.');
        if (dot >= 0)
        {
            prefix = QuoteTableName(s[..dot]) + ".";
            s = s[(dot + 1)..];
        }
        return prefix + (s == "*" ? s : QuoteSimple(s));
    }

    private static string QuoteSimple(string s) => s.Contains('`') ? s : new StringBuilder(s.Length + 2).Append('`').Append(s).Append('`').ToString();

    [GeneratedRegex(@"\{:[0-9A-Za-z_]+\}")]
    private static partial Regex PlaceholderRegex();

    [GeneratedRegex(@"(\{\{[0-9A-Za-z_\-\. ]+\}\})|(\[\[[0-9A-Za-z_\-\. ]+\]\])")]
    private static partial Regex QuoteRegex();
}

/// <summary>
/// A SQLite error from <see cref="DbQuery"/>, or from the write at the end of a save or delete, worded as PocketBase's SQLite driver (modernc.org/sqlite) words it:
/// "SQL logic error: near \"SELEC\": syntax error (1)". <see cref="Code"/> is SQLite's extended result code.
/// </summary>
public sealed class DbQueryException : Exception
{
    internal DbQueryException(SqliteException inner) : base(Views.SqliteMessage(inner), inner) => Code = inner.SqliteExtendedErrorCode;

    /// <summary>SQLite's extended result code (for example 1555 for a primary key that is taken).</summary>
    public int Code { get; }
}
