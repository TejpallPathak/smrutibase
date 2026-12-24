using System.Globalization;
using System.Text;

namespace SmrutiBase;

/// <summary>dbx's JoinInfo: the join's kind ("INNER JOIN"), its table (with an optional alias) and its ON expression.</summary>
internal sealed record DbxJoin(string Join, string Table, DbxExpr? On);

/// <summary>dbx's UnionInfo: UNION or UNION ALL of a query; a nil query panics when the union is built.</summary>
internal sealed record DbxUnion(bool All, DbxQuery? Query);

/// <summary>
/// dbx's SqliteQueryBuilder (its BaseQueryBuilder, with SQLite's UNION without parentheses): the clauses a SELECT is
/// built from, which <see cref="DbxSelect"/> uses and scripts reach through a builder's <c>queryBuilder()</c>. The
/// expressions write their values into the params map they are given as they are built.
/// </summary>
internal static class DbxQueryBuilder
{
    private const string NilPanic = "runtime error: invalid memory address or nil pointer dereference";

    public static string BuildSelect(string[] cols, bool distinct, string option)
    {
        var s = new StringBuilder("SELECT ");
        if (distinct) s.Append("DISTINCT ");
        if (option.Length > 0) s.Append(option).Append(' ');
        if (cols.Length == 0) return s.Append('*').ToString();
        for (var i = 0; i < cols.Length; i++)
        {
            if (i > 0) s.Append(", ");
            var col = cols[i];
            var m = DbxQuote.SelectAlias().Match(col);
            if (!m.Success) s.Append(DbxQuote.ColumnName(col));
            else s.Append(DbxQuote.ColumnName(col[..m.Index])).Append(" AS ").Append(DbxQuote.SimpleColumnName(m.Groups[1].Value));
        }
        return s.ToString();
    }

    public static string BuildFrom(string[] tables) =>
        tables.Length == 0 ? "" : "FROM " + string.Join(", ", tables.Select(DbxQuote.TableNameAndAlias));

    public static string BuildJoin(IReadOnlyList<DbxJoin> joins, Dictionary<string, object?> p)
    {
        if (joins.Count == 0) return "";
        var parts = new List<string>(joins.Count);
        foreach (var j in joins)
        {
            var sql = j.Join + " " + DbxQuote.TableNameAndAlias(j.Table);
            if (j.On?.Build(p) is { Length: > 0 } on) sql += " ON " + on;
            parts.Add(sql);
        }
        return string.Join(" ", parts);
    }

    public static string BuildWhere(DbxExpr? e, Dictionary<string, object?> p) =>
        e?.Build(p) is { Length: > 0 } c ? "WHERE " + c : "";

    public static string BuildHaving(DbxExpr? e, Dictionary<string, object?> p) =>
        e?.Build(p) is { Length: > 0 } c ? "HAVING " + c : "";

    public static string BuildGroupBy(string[] cols) =>
        cols.Length == 0 ? "" : "GROUP BY " + string.Join(", ", cols.Select(DbxQuote.ColumnName));

    public static string BuildOrderByAndLimit(string sql, string[] cols, long limit, long offset)
    {
        if (BuildOrderBy(cols) is { Length: > 0 } orderBy) sql += " " + orderBy;
        if (BuildLimit(limit, offset) is { Length: > 0 } l) return sql + " " + l;
        return sql;
    }

    /// <summary>SQLite's BuildUnion: each query's values copied into <paramref name="p"/>, its text after UNION or UNION ALL.</summary>
    public static string BuildUnion(IReadOnlyList<DbxUnion> unions, Dictionary<string, object?> p)
    {
        if (unions.Count == 0) return "";
        var sql = new StringBuilder();
        for (var i = 0; i < unions.Count; i++)
        {
            if (i > 0) sql.Append(' ');
            var q = unions[i].Query ?? throw new GoPanicException(NilPanic);
            foreach (var (k, v) in q.Params) p[k] = v;
            sql.Append(unions[i].All ? "UNION ALL " : "UNION ").Append(q.Sql);
        }
        return sql.ToString();
    }

    /// <summary>SQLite's CombineUnion: the union clause after the query, without parentheses.</summary>
    public static string CombineUnion(string sql, string unionClause) => unionClause.Length == 0 ? sql : sql + " " + unionClause;

    public static string BuildOrderBy(string[] cols)
    {
        if (cols.Length == 0) return "";
        return "ORDER BY " + string.Join(", ", cols.Select(col =>
        {
            var m = DbxQuote.OrderDirection().Match(col);
            return m.Success ? DbxQuote.ColumnName(col[..m.Index]) + " " + m.Groups[1].Value : DbxQuote.ColumnName(col);
        }));
    }

    public static string BuildLimit(long limit, long offset)
    {
        if (limit < 0 && offset > 0) limit = long.MaxValue;
        var sql = limit >= 0 ? "LIMIT " + limit.ToString(CultureInfo.InvariantCulture) : "";
        if (offset <= 0) return sql;
        return (sql.Length > 0 ? sql + " " : "") + "OFFSET " + offset.ToString(CultureInfo.InvariantCulture);
    }
}
