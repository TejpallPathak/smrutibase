using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace SmrutiBase;

/// <summary>
/// dbx's Expression (pocketbase/dbx v1.14.0, which PocketBase's <c>$dbx</c> hands to scripts): a part of a WHERE or
/// HAVING clause that writes its SQL and adds its values to the query's parameters. Parameter values are Go values as
/// goja exports them (long, double, string, bool, null, lists, maps, other expressions, dates, host objects).
/// </summary>
internal abstract class DbxExpr
{
    public abstract string Build(Dictionary<string, object?> p);

    // dbx numbers the parameters an expression adds by how many the query has so far ("p0", "p1", ...).
    protected static string NextName(Dictionary<string, object?> p) => "p" + p.Count.ToString(CultureInfo.InvariantCulture);

    /// <summary>Builds <paramref name="e"/>; a missing expression panics as Go's nil interface call does.</summary>
    protected static string BuildRequired(DbxExpr? e, Dictionary<string, object?> p) =>
        e is null ? throw new GoPanicException("runtime error: invalid memory address or nil pointer dereference") : e.Build(p);
}

/// <summary>dbx.Exp: SQL text with its own named parameters (<c>{:name}</c>), copied into the query's.</summary>
internal sealed class DbxExp(string sql, Dictionary<string, object?>? args) : DbxExpr
{
    public override string Build(Dictionary<string, object?> p)
    {
        if (args is null || args.Count == 0) return sql;
        foreach (var (k, v) in args) p[k] = v;
        return sql;
    }
}

/// <summary>dbx.HashExp: column = value pairs joined with AND, in key order (nil: IS NULL, a list: IN, an expression: itself).</summary>
internal sealed class DbxHashExp(Dictionary<string, object?> map) : DbxExpr
{
    public Dictionary<string, object?> Map { get; } = map;

    public override string Build(Dictionary<string, object?> p)
    {
        if (Map.Count == 0) return "";
        var names = Map.Keys.ToList();
        names.Sort(StringComparer.Ordinal);
        var parts = new List<string>();
        foreach (var name in names)
        {
            var value = Map[name];
            switch (value)
            {
                case null:
                    parts.Add(DbxQuote.ColumnName(name) + " IS NULL");
                    break;
                case DbxExpr e:
                    if (e.Build(p) is { Length: > 0 } sql) parts.Add("(" + sql + ")");
                    break;
                case List<object?> list:
                    if (new DbxInExp(name, [.. list], not: false).Build(p) is { Length: > 0 } inSql) parts.Add(inSql);
                    break;
                default:
                    var pn = NextName(p);
                    parts.Add(DbxQuote.ColumnName(name) + "={:" + pn + "}");
                    p[pn] = value;
                    break;
            }
        }
        return parts.Count == 1 ? parts[0] : string.Join(" AND ", parts);
    }
}

/// <summary>dbx.Not: "NOT (e)", or nothing when e is empty.</summary>
internal sealed class DbxNotExp(DbxExpr? e) : DbxExpr
{
    public override string Build(Dictionary<string, object?> p) => BuildRequired(e, p) is { Length: > 0 } sql ? "NOT (" + sql + ")" : "";
}

/// <summary>dbx.And and dbx.Or: the non-empty parts, each in parentheses when there are several.</summary>
internal sealed class DbxAndOrExp(DbxExpr?[] exps, string op) : DbxExpr
{
    public override string Build(Dictionary<string, object?> p)
    {
        if (exps.Length == 0) return "";
        var parts = new List<string>();
        foreach (var e in exps)
        {
            if (e is null) continue;
            if (e.Build(p) is { Length: > 0 } sql) parts.Add(sql);
        }
        return parts.Count == 1 ? parts[0] : "(" + string.Join(") " + op + " (", parts) + ")";
    }

    public static DbxExpr And(DbxExpr? a, DbxExpr? b) => new DbxAndOrExp([a, b], "AND");
    public static DbxExpr Or(DbxExpr? a, DbxExpr? b) => new DbxAndOrExp([a, b], "OR");
}

/// <summary>dbx.In and dbx.NotIn: "0=1" (or nothing) for no values, "col=v" for one, "col IN (...)" for more.</summary>
internal sealed class DbxInExp(string col, object?[] values, bool not) : DbxExpr
{
    public override string Build(Dictionary<string, object?> p)
    {
        if (values.Length == 0) return not ? "" : "0=1";
        var parts = new List<string>(values.Length);
        foreach (var value in values)
        {
            switch (value)
            {
                case null: parts.Add("NULL"); break;
                case DbxExpr e: parts.Add(e.Build(p)); break;
                default:
                    var name = NextName(p);
                    p[name] = value;
                    parts.Add("{:" + name + "}");
                    break;
            }
        }
        var quoted = DbxQuote.ColumnName(col);
        if (parts.Count == 1) return quoted + (not ? "<>" : "=") + parts[0];
        return quoted + (not ? " NOT IN (" : " IN (") + string.Join(", ", parts) + ")";
    }
}

/// <summary>dbx.Like and its variants: each value escaped, wrapped in % on the chosen sides, joined with AND or OR.</summary>
internal sealed class DbxLikeExp(string col, string[] values, string like, bool or) : DbxExpr
{
    public static readonly string[] DefaultEscape = ["\\", "\\\\", "%", "\\%", "_", "\\_"];

    public string Like { get; } = like;
    public string[] EscapeChars { get; set; } = DefaultEscape;
    public bool Left { get; set; } = true;
    public bool Right { get; set; } = true;

    public override string Build(Dictionary<string, object?> p)
    {
        if (values.Length == 0) return "";
        if (EscapeChars.Length % 2 != 0) throw new GoPanicException("LikeExp.Escape must be a slice of even number of strings");
        var parts = new List<string>(values.Length);
        var quoted = DbxQuote.ColumnName(col);
        foreach (var v in values)
        {
            var value = v;
            var name = NextName(p);
            for (var i = 0; i < EscapeChars.Length; i += 2)
                if (EscapeChars[i].Length > 0) value = value.Replace(EscapeChars[i], EscapeChars[i + 1], StringComparison.Ordinal);
                else value = GoReplaceEmpty(value, EscapeChars[i + 1]);
            if (Left) value = "%" + value;
            if (Right) value += "%";
            p[name] = value;
            parts.Add(quoted + " " + Like + " {:" + name + "}");
        }
        return string.Join(or ? " OR " : " AND ", parts);
    }

    // Go's strings.Replace with an empty old string: the new one before every rune and at the end.
    private static string GoReplaceEmpty(string s, string with)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < s.Length; i++)
        {
            sb.Append(with).Append(s[i]);
            if (char.IsHighSurrogate(s[i]) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1])) sb.Append(s[++i]);
        }
        return sb.Append(with).ToString();
    }
}

/// <summary>dbx.Exists and dbx.NotExists.</summary>
internal sealed class DbxExistsExp(DbxExpr? e, bool not) : DbxExpr
{
    public override string Build(Dictionary<string, object?> p)
    {
        var sql = BuildRequired(e, p);
        if (sql.Length == 0) return not ? "" : "0=1";
        return (not ? "NOT EXISTS (" : "EXISTS (") + sql + ")";
    }
}

/// <summary>dbx.Between and dbx.NotBetween.</summary>
internal sealed class DbxBetweenExp(string col, object? from, object? to, bool not) : DbxExpr
{
    public override string Build(Dictionary<string, object?> p)
    {
        var name1 = NextName(p);
        var name2 = "p" + (p.Count + 1).ToString(CultureInfo.InvariantCulture);
        p[name1] = from;
        p[name2] = to;
        return DbxQuote.ColumnName(col) + (not ? " NOT BETWEEN " : " BETWEEN ") + "{:" + name1 + "} AND {:" + name2 + "}";
    }
}

/// <summary>dbx's quoting with its SQLite builder, and its processing of a query's text.</summary>
internal static partial class DbxQuote
{
    public static string Quote(string s) => "'" + s.Replace("'", "''", StringComparison.Ordinal) + "'";

    public static string SimpleTableName(string s) => s.Contains('`') ? s : "`" + s + "`";

    public static string SimpleColumnName(string s) => s.Contains('`') || s == "*" ? s : "`" + s + "`";

    public static string TableName(string s)
    {
        if (s.Contains('(') || s.Contains("{{", StringComparison.Ordinal)) return s;
        if (!s.Contains('.')) return SimpleTableName(s);
        return string.Join(".", s.Split('.').Select(SimpleTableName));
    }

    public static string ColumnName(string s)
    {
        if (s.Contains('(') || s.Contains("{{", StringComparison.Ordinal) || s.Contains("[[", StringComparison.Ordinal)) return s;
        var prefix = "";
        var pos = s.LastIndexOf('.');
        if (pos != -1)
        {
            prefix = TableName(s[..pos]) + ".";
            s = s[(pos + 1)..];
        }
        return prefix + SimpleColumnName(s);
    }

    /// <summary>dbx's processSQL: each <c>{:name}</c> becomes "?" (the names in order), <c>{{t}}</c> and <c>[[c]]</c> quoted.</summary>
    public static (string Raw, string[] Placeholders) Process(string sql)
    {
        var names = new List<string>();
        var raw = Placeholder().Replace(sql, m =>
        {
            names.Add(m.Value[2..^1]);
            return "?";
        });
        raw = QuoteMark().Replace(raw, m => m.Value[0] == '{' ? TableName(m.Value[2..^2]) : ColumnName(m.Value[2..^2]));
        return (raw, [.. names]);
    }

    // Go's \w and \s are ASCII; Go's (?i) folds s with ſ (U+017F). Patterns end in \z, as Go's $ does without (?m).
    [GeneratedRegex(@"\{:[0-9A-Za-z_]+\}")]
    private static partial Regex Placeholder();

    [GeneratedRegex(@"(\{\{[0-9A-Za-z_\-. ]+\}\}|\[\[[0-9A-Za-z_\-. ]+\]\])")]
    private static partial Regex QuoteMark();

    [GeneratedRegex(@"(?:[\t\n\f\r ]+[aA][sS\u017F][\t\n\f\r ]+|[\t\n\f\r ]+)([0-9A-Za-z_\-.]+)\z")]
    public static partial Regex SelectAlias();

    [GeneratedRegex(@"[\t\n\f\r ]+([aA][sS\u017F][cC]|[dD][eE][sS\u017F][cC])\z")]
    public static partial Regex OrderDirection();

    /// <summary>"name AS alias" or "name alias" as dbx's quoteTableNameAndAlias writes a table.</summary>
    public static string TableNameAndAlias(string table)
    {
        var m = SelectAlias().Match(table);
        if (!m.Success) return TableName(table);
        return TableName(table[..m.Index]) + " " + SimpleTableName(m.Groups[1].Value);
    }
}
