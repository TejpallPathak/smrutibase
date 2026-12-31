using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SmrutiBase;

// A port of PocketBase's tools/search package (filter.go, token_functions.go, identifier_macros.go,
// multi_match_subquery.go, sort.go, simple_field_resolver.go). Expressions are built as SQL strings;
// values always travel as parameters in a shared SqlParams.

/// <summary>Parameters for one SQL command. Values stay as given (null, string, double, long, bool) so the builder can inspect them.</summary>
internal sealed class SqlParams
{
    private readonly List<object?> _values = [];
    private int _aliases;

    public string Add(object? value)
    {
        var name = "$p" + _values.Count.ToString(CultureInfo.InvariantCulture);
        _values.Add(value);
        return name;
    }

    public object? Get(string name) => _values[int.Parse(name.AsSpan(2), CultureInfo.InvariantCulture)];

    public void Set(string name, object? value) => _values[int.Parse(name.AsSpan(2), CultureInfo.InvariantCulture)] = value;

    /// <summary>A unique suffix for generated table aliases.</summary>
    public string NextAlias() => (++_aliases).ToString(CultureInfo.InvariantCulture);

    public void Apply(Microsoft.Data.Sqlite.SqliteCommand cmd)
    {
        for (var i = 0; i < _values.Count; i++)
            cmd.Parameters.AddWithValue("$p" + i.ToString(CultureInfo.InvariantCulture), _values[i] switch
            {
                null => DBNull.Value,
                bool b => b ? 1L : 0L,
                int n => (long)n,
                var v => v,
            });
    }
}

/// <summary>What a rule can reference through @request.*: PocketBase's RequestInfo.</summary>
public sealed record RequestInfo
{
    public AuthInfo? Auth { get; init; }
    public IReadOnlyDictionary<string, JsonElement>? Body { get; init; }
    public string Method { get; init; } = "GET";
    public string Context { get; init; } = "default";
    public IReadOnlyDictionary<string, string> Query { get; init; } = new Dictionary<string, string>();
    /// <summary>Header names lower-cased with '-' replaced by '_', as in @request.headers.x_token.</summary>
    public IReadOnlyDictionary<string, string> Headers { get; init; } = new Dictionary<string, string>();
    public bool Superuser => Auth?.IsSuperuser == true;

    /// <summary>
    /// The values of <see cref="Body"/> that Go doesn't see as their JSON says: once a create or an update has put them into
    /// a record, a JSON field is its text, a geo point the text it is stored as, and a number can be infinite.
    /// </summary>
    internal IReadOnlyDictionary<string, object>? BodyValues { get; init; }

    /// <summary>A copy with another @request.context (expand, realtime, ...).</summary>
    internal RequestInfo WithContext(string context) => this with { Context = context };

    internal static RequestInfo From(HttpContext ctx, IReadOnlyDictionary<string, JsonElement>? body = null, IReadOnlyDictionary<string, object>? bodyValues = null)
    {
        var query = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (k, v) in ctx.Request.Query) query[k] = v.Count > 0 ? v[0] ?? "" : "";
        var headers = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (k, v) in ctx.Request.Headers)
        {
            // Go's server moves Host out of the header map into r.Host, so PocketBase's headers never have it
            // (and Transfer-Encoding into r.TransferEncoding)
            if (string.Equals(k, "Host", StringComparison.OrdinalIgnoreCase) || string.Equals(k, "Transfer-Encoding", StringComparison.OrdinalIgnoreCase)) continue;
            headers[k.ToLowerInvariant().Replace('-', '_')] = v.Count > 0 ? v[0] ?? "" : "";
        }
        return new RequestInfo
        {
            Auth = Req.Auth(ctx), Body = body, BodyValues = bodyValues, Method = ctx.Request.Method, Context = Req.Context(ctx), Query = query, Headers = headers,
        };
    }
}

internal enum NullFallback { Auto, Disabled, Enforced }

/// <summary>A resolved operand: its SQL, the names of its parameters and how it compares with empty values.</summary>
internal sealed class ResolverResult
{
    public string Identifier = "";
    public NullFallback NullFallback;
    public List<string> Params = [];
    public MultiMatchSubquery? MultiMatch;
    public Func<string, string>? AfterBuild;
}

/// <summary>One LEFT JOIN: Table is SQL (a quoted table name or a json_each(...) call), Alias is unquoted.</summary>
internal sealed record SqlJoin(string Table, string Alias, string? On);

/// <summary>The "every related value must match" subquery PocketBase adds for multi-value paths.</summary>
internal sealed class MultiMatchSubquery
{
    public string TargetTableAlias = "", FromTableName = "", FromTableAlias = "", ValueIdentifier = "";
    public List<SqlJoin> Joins = [];

    public string Build()
    {
        if (TargetTableAlias.Length == 0 || FromTableName.Length == 0 || FromTableAlias.Length == 0) return "0=1";
        var joins = new StringBuilder();
        foreach (var j in Joins)
        {
            if (joins.Length > 0) joins.Append(' ');
            joins.Append("LEFT JOIN ").Append(j.Table).Append(' ').Append(Sql.Q(j.Alias));
            if (j.On is not null) joins.Append(" ON ").Append(j.On);
        }
        return $"SELECT {ValueIdentifier} as `multiMatchValue` FROM {FromTableName} {Sql.Q(FromTableAlias)} {joins} WHERE {Sql.Q(FromTableAlias)}.`id` = {Sql.Q(TargetTableAlias)}.`id`";
    }
}

internal interface IFieldResolver
{
    SqlParams Params { get; }

    /// <summary>Resolves a field name; throws <see cref="FilterException"/> with PocketBase's message.</summary>
    ResolverResult Resolve(string field);
}

/// <summary>The parts of a SELECT that filters, rules and sorts add to.</summary>
internal sealed class SqlQuery(SqlParams p)
{
    public SqlQuery() : this(new SqlParams()) { }

    public SqlParams P { get; } = p;
    public List<string> Wheres { get; } = [];
    public List<SqlJoin> Joins { get; } = [];
    public List<string> Orders { get; } = [];
    public bool Distinct { get; set; }

    public string WhereSql => Wheres.Count switch
    {
        0 => "",
        1 => " WHERE " + Wheres[0],
        _ => " WHERE (" + string.Join(") AND (", Wheres) + ")",
    };

    public string JoinSql
    {
        get
        {
            if (Joins.Count == 0) return "";
            var sb = new StringBuilder();
            foreach (var j in Joins)
            {
                sb.Append(" LEFT JOIN ").Append(j.Table).Append(' ').Append(Sql.Q(j.Alias));
                if (j.On is not null) sb.Append(" ON ").Append(j.On);
            }
            return sb.ToString();
        }
    }

    public string OrderSql => Orders.Count == 0 ? "" : " ORDER BY " + string.Join(", ", Orders);
}

internal static class Sql
{
    public static string Q(string identifier) => "`" + identifier.Replace("`", "``") + "`";

    /// <summary>`alias`.`column`</summary>
    public static string Col(string alias, string column) => Q(alias) + "." + Q(column);

    public static string JsonEach(string col) =>
        $"json_each(CASE WHEN iif(json_valid({col}), json_type({col})='array', FALSE) THEN {col} ELSE json_array({col}) END)";

    public static string JsonArrayLength(string col) =>
        $"json_array_length(CASE WHEN iif(json_valid({col}), json_type({col})='array', FALSE) THEN {col} ELSE (CASE WHEN {col} = '' OR {col} IS NULL THEN json_array() ELSE json_array({col}) END) END)";

    public static string JsonExtract(string col, string path)
    {
        if (path.Length > 0 && !path.StartsWith('[')) path = "." + path;
        return $"(CASE WHEN json_valid({col}) THEN JSON_EXTRACT({col}, '${path}') ELSE JSON_EXTRACT(json_object('pb', {col}), '$.pb{path}') END)";
    }
}

internal static class FilterBuilder
{
    public const int DefaultFilterExprLimit = 200;
    public const int DefaultSortExprLimit = 8;
    public const int MaxFilterLength = 3500;
    public const int MaxSortFieldLength = 255;

    private static readonly HashSet<string> SignOps = ["=", "!=", "~", "!~", "<", "<=", ">", ">=", "?=", "?!=", "?~", "?!~", "?<", "?<=", "?>", "?>="];

    public static bool IsSignOperator(string op) => SignOps.Contains(op);

    private static bool IsAnyMatchOp(string op) => op.Length > 1 && op[0] == '?';

    /// <summary>Parses and builds a filter into a SQL boolean expression (PocketBase's FilterData.BuildExpr).</summary>
    public static string BuildExpr(string filter, IFieldResolver r, int maxExpressions = DefaultFilterExprLimit)
    {
        var data = FilterParser.Parse(filter);
        var remaining = maxExpressions;
        return BuildGroups(data, r, ref remaining);
    }

    private static string BuildGroups(List<FilterGroup> data, IFieldResolver r, ref int remaining)
    {
        if (data.Count == 0) throw new FilterException("empty filter expression");
        var parts = new List<string>(data.Count * 2);
        foreach (var g in data)
        {
            string expr;
            if (g.Item is FilterExpr e)
            {
                if (remaining <= 0) throw new FilterException("max filter expressions limit reached");
                remaining--;
                expr = ResolveTokenizedExpr(e, r);
            }
            else expr = BuildGroups((List<FilterGroup>)g.Item, r, ref remaining);
            if (parts.Count > 0) parts.Add(g.IsOr ? "OR" : "AND");
            parts.Add(expr);
        }
        parts.RemoveAll(x => x.Length == 0);
        if (parts.Count == 1)
        {
            var upper = parts[0].ToUpperInvariant();
            if (!upper.Contains(" AND ", StringComparison.Ordinal) && !upper.Contains(" OR ", StringComparison.Ordinal)) return parts[0];
        }
        return "(" + string.Join(" ", parts) + ")";
    }

    private static string ResolveTokenizedExpr(FilterExpr e, IFieldResolver r)
    {
        var left = Operand(e.Left, r, "left");
        var right = Operand(e.Right, r, "right");
        return BuildResolversExpr(left, e.Op, right, r.Params);
    }

    private static ResolverResult Operand(Token t, IFieldResolver r, string side)
    {
        ResolverResult? result;
        try { result = ResolveToken(t, r); }
        catch (FilterException ex) { throw new FilterException($"invalid {side} operand {Go.Quote(t.Literal)} - {ex.Message}"); }
        return result is { Identifier.Length: > 0 } ? result : throw new FilterException($"invalid {side} operand {Go.Quote(t.Literal)} - <nil>");
    }

    public static ResolverResult NewParam(object? value, SqlParams p)
    {
        var name = p.Add(value);
        return new ResolverResult { Identifier = name, Params = [name] };
    }

    public static ResolverResult ResolveToken(Token token, IFieldResolver r)
    {
        var p = r.Params;
        switch (token.Type)
        {
            case TokenType.Identifier:
                if (Macros.TryGetValue(token.Literal, out var macro)) return NewParam(macro(), p);
                FilterException? error = null;
                try
                {
                    var result = r.Resolve(token.Literal);
                    if (result.Identifier.Length > 0) return result;
                }
                catch (FilterException ex) { error = ex; }
                if (token.Literal.Equals("null", StringComparison.OrdinalIgnoreCase)) return new ResolverResult { Identifier = "NULL" };
                if (token.Literal.Equals("true", StringComparison.OrdinalIgnoreCase)) return new ResolverResult { Identifier = "1" };
                if (token.Literal.Equals("false", StringComparison.OrdinalIgnoreCase)) return new ResolverResult { Identifier = "0" };
                throw error ?? new FilterException("<nil>");
            case TokenType.Text:
                return NewParam(token.Literal, p);
            case TokenType.Number:
                return NewParam(double.Parse(token.Literal, NumberStyles.Float, CultureInfo.InvariantCulture), p);
            case TokenType.Function:
                return token.Literal switch
                {
                    "geoDistance" => GeoDistance(token.Args ?? [], r),
                    "strftime" => Strftime(token.Args ?? [], r),
                    _ => throw new FilterException($"unknown function {Go.Quote(token.Literal)}"),
                };
        }
        throw new FilterException($"unsupported token type {Go.Quote(token.Type.ToString().ToLowerInvariant())}");
    }

    public static string BuildResolversExpr(ResolverResult left, string op, ResolverResult right, SqlParams p)
    {
        var expr = op switch
        {
            "=" or "?=" => ResolveEqualExpr(true, left, right, p),
            "!=" or "?!=" => ResolveEqualExpr(false, left, right, p),
            "~" or "?~" => Like(left, "LIKE", right, p),
            "!~" or "?!~" => Like(left, "NOT LIKE", right, p),
            "<" or "?<" => $"{left.Identifier} < {right.Identifier}",
            "<=" or "?<=" => $"{left.Identifier} <= {right.Identifier}",
            ">" or "?>" => $"{left.Identifier} > {right.Identifier}",
            ">=" or "?>=" => $"{left.Identifier} >= {right.Identifier}",
            _ => throw new FilterException($"unknown expression operator {Go.Quote(op)}"),
        };

        if (!IsAnyMatchOp(op))
        {
            if (left.MultiMatch is not null && right.MultiMatch is not null)
                expr = "((" + expr + ") AND (" + ManyVsMany(left, right, op, p) + "))";
            else if (left.MultiMatch is not null)
                expr = "((" + expr + ") AND (" + ManyVsOne(left.NullFallback, left.MultiMatch, op, right, inverse: false, p) + "))";
            else if (right.MultiMatch is not null)
                expr = "((" + expr + ") AND (" + ManyVsOne(right.NullFallback, right.MultiMatch, op, left, inverse: true, p) + "))";
        }

        if (left.AfterBuild is not null) expr = left.AfterBuild(expr);
        if (right.AfterBuild is not null) expr = right.AfterBuild(expr);
        return expr;
    }

    private static string Like(ResolverResult left, string like, ResolverResult right, SqlParams p)
    {
        // A column on the right is wrapped with % in SQL; parameters get % around them unless they already contain one.
        if (right.Params.Count == 0) return $"{left.Identifier} {like} ('%' || {right.Identifier} || '%') ESCAPE '\\'";
        foreach (var name in right.Params)
        {
            var v = ToGoString(p.Get(name));
            if (!ContainsUnescaped(v, '%')) v = "%" + EscapeUnescaped(v, '\\', '%', '_') + "%";
            p.Set(name, v);
        }
        return $"{left.Identifier} {like} {right.Identifier} ESCAPE '\\'";
    }

    private static string Not(string e) => "NOT (" + e + ")";

    private static string ManyVsOne(NullFallback nf, MultiMatchSubquery sub, string op, ResolverResult other, bool inverse, SqlParams p)
    {
        var alias = "__sm" + p.NextAlias();
        var r1 = new ResolverResult { NullFallback = nf, Identifier = Sql.Col(alias, "multiMatchValue"), AfterBuild = Not };
        var r2 = new ResolverResult { Identifier = other.Identifier, Params = other.Params };
        var where = inverse ? BuildResolversExpr(r2, op, r1, p) : BuildResolversExpr(r1, op, r2, p);
        return $"NOT EXISTS (SELECT 1 FROM ({sub.Build()}) {Sql.Q(alias)} WHERE {where})";
    }

    private static string ManyVsMany(ResolverResult left, ResolverResult right, string op, SqlParams p)
    {
        var n = p.NextAlias();
        string l = "__ml" + n, r = "__mr" + n;
        var where = BuildResolversExpr(
            new ResolverResult { NullFallback = left.NullFallback, Identifier = Sql.Col(l, "multiMatchValue") }, op,
            new ResolverResult { NullFallback = right.NullFallback, Identifier = Sql.Col(r, "multiMatchValue"), AfterBuild = Not }, p);
        return $"NOT EXISTS (SELECT 1 FROM ({left.MultiMatch!.Build()}) {Sql.Q(l)} LEFT JOIN ({right.MultiMatch!.Build()}) {Sql.Q(r)} WHERE {where})";
    }

    /// <summary>= and != with PocketBase's null/empty-string normalisation (resolveEqualExpr).</summary>
    private static string ResolveEqualExpr(bool equal, ResolverResult left, ResolverResult right, SqlParams p)
    {
        var equalOp = equal ? "=" : "IS NOT";
        var nullEqualOp = equal ? "IS" : "IS NOT";
        var concatOp = equal ? "OR" : "AND";
        var nullExpr = equal ? "IS NULL" : "IS NOT NULL";

        if (left.NullFallback == NullFallback.Disabled || right.NullFallback == NullFallback.Disabled)
            return $"{left.Identifier} {nullEqualOp} {right.Identifier}";

        var isLeftEmpty = IsEmptyIdentifier(left) || (left.NullFallback == NullFallback.Auto && left.Params.Count == 1 && HasEmptyParamValue(left, p));
        var isRightEmpty = IsEmptyIdentifier(right) || (right.NullFallback == NullFallback.Auto && right.Params.Count == 1 && HasEmptyParamValue(right, p));

        if (isLeftEmpty && isRightEmpty) return $"'' {equalOp} ''";

        if (IsKnownNonEmptyIdentifier(left, p) || IsKnownNonEmptyIdentifier(right, p))
            return $"{(isLeftEmpty ? "''" : left.Identifier)} {equalOp} {(isRightEmpty ? "''" : right.Identifier)}";

        if (isLeftEmpty) return $"('' {equalOp} {right.Identifier} {concatOp} {right.Identifier} {nullExpr})";
        if (isRightEmpty) return $"({left.Identifier} {equalOp} '' {concatOp} {left.Identifier} {nullExpr})";
        return $"COALESCE({left.Identifier}, '') {equalOp} COALESCE({right.Identifier}, '')";
    }

    private static bool HasEmptyParamValue(ResolverResult r, SqlParams p) => r.Params.Any(n => p.Get(n) is null or "");

    private static bool IsKnownNonEmptyIdentifier(ResolverResult r, SqlParams p)
    {
        if (r.NullFallback == NullFallback.Enforced) return false;
        if (r.Identifier.ToLowerInvariant() is "1" or "0" or "false" or "true") return true;
        return r.Params.Count > 0 && !HasEmptyParamValue(r, p) && !IsEmptyIdentifier(r);
    }

    private static bool IsEmptyIdentifier(ResolverResult r) => r.Identifier.ToLowerInvariant() is "" or "null" or "''" or "\"\"" or "``";

    private static bool ContainsUnescaped(string s, char ch)
    {
        var prev = '\0';
        foreach (var c in s)
        {
            if (c == ch && prev != '\\') return true;
            prev = c == '\\' && prev == '\\' ? '\0' : c;
        }
        return false;
    }

    private static string EscapeUnescaped(string s, params char[] escapeChars)
    {
        var rs = s.EnumerateRunes().ToArray();
        var result = new List<Rune>(rs.Length + 4);
        var match = false;
        for (var i = rs.Length - 1; i >= 0; i--)
        {
            if (match)
            {
                if (rs[i].Value != '\\') result.Add(new Rune('\\'));
                match = false;
            }
            else match = Array.IndexOf(escapeChars, (char)rs[i].Value) >= 0 && rs[i].IsBmp;
            result.Add(rs[i]);
            if (i == 0 && match) result.Add(new Rune('\\'));
        }
        result.Reverse();
        return string.Concat(result.Select(x => x.ToString()));
    }

    /// <summary>Go's cast.ToString for parameter values.</summary>
    public static string ToGoString(object? v) => v switch
    {
        null => "",
        string s => s,
        bool b => b ? "true" : "false",
        double d => d.ToString("R", CultureInfo.InvariantCulture),
        long l => l.ToString(CultureInfo.InvariantCulture),
        int i => i.ToString(CultureInfo.InvariantCulture),
        _ => Convert.ToString(v, CultureInfo.InvariantCulture) ?? "",
    };

    // ---- identifier macros (@now, @todayStart, ...) ----

    private static readonly Dictionary<string, Func<object>> Macros = new(StringComparer.Ordinal)
    {
        ["@now"] = () => Ids.Format(DateTime.UtcNow),
        ["@yesterday"] = () => Ids.Format(DateTime.UtcNow.AddDays(-1)),
        ["@tomorrow"] = () => Ids.Format(DateTime.UtcNow.AddDays(1)),
        ["@second"] = () => (long)DateTime.UtcNow.Second,
        ["@minute"] = () => (long)DateTime.UtcNow.Minute,
        ["@hour"] = () => (long)DateTime.UtcNow.Hour,
        ["@day"] = () => (long)DateTime.UtcNow.Day,
        ["@month"] = () => (long)DateTime.UtcNow.Month,
        ["@weekday"] = () => (long)(int)DateTime.UtcNow.DayOfWeek,
        ["@year"] = () => (long)DateTime.UtcNow.Year,
        ["@todayStart"] = () => Ids.Format(DateTime.UtcNow.Date),
        ["@todayEnd"] = () => Ids.Format(DateTime.UtcNow.Date.AddDays(1).AddTicks(-1)),
        ["@monthStart"] = () => Ids.Format(new DateTime(DateTime.UtcNow.Year, DateTime.UtcNow.Month, 1, 0, 0, 0, DateTimeKind.Utc)),
        ["@monthEnd"] = () => Ids.Format(new DateTime(DateTime.UtcNow.Year, DateTime.UtcNow.Month, 1, 0, 0, 0, DateTimeKind.Utc).AddMonths(1).AddTicks(-1)),
        ["@yearStart"] = () => Ids.Format(new DateTime(DateTime.UtcNow.Year, 1, 1, 0, 0, 0, DateTimeKind.Utc)),
        ["@yearEnd"] = () => Ids.Format(new DateTime(DateTime.UtcNow.Year + 1, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddTicks(-1)),
    };

    // ---- functions ----

    /// <summary>geoDistance(lonA, latA, lonB, latB): Haversine distance in kilometres.</summary>
    private static ResolverResult GeoDistance(IReadOnlyList<Token> args, IFieldResolver r)
    {
        if (args.Count != 4) throw new FilterException($"[geoDistance] expected 4 arguments, got {args.Count}");
        var resolved = new ResolverResult[4];
        for (var i = 0; i < 4; i++)
        {
            if (args[i].Type is not (TokenType.Identifier or TokenType.Number)) throw new FilterException($"[geoDistance] argument {i} must be an identifier or number");
            try { resolved[i] = ResolveToken(args[i], r); }
            catch (FilterException ex) { throw new FilterException($"[geoDistance] failed to resolve argument {i}: {ex.Message}"); }
        }
        string lonA = resolved[0].Identifier, latA = resolved[1].Identifier, lonB = resolved[2].Identifier, latB = resolved[3].Identifier;
        return new ResolverResult
        {
            NullFallback = NullFallback.Disabled,
            Identifier = "(6371 * acos(min(1, max(-1, " +
                $"cos(radians({latA})) * cos(radians({latB})) * " +
                $"cos(radians({lonB}) - radians({lonA})) + " +
                $"sin(radians({latA})) * sin(radians({latB}))" +
                "))))",
            Params = [.. resolved.SelectMany(x => x.Params)],
        };
    }

    /// <summary>strftime(format, [timeValue, modifiers...]): SQLite's strftime with PocketBase's argument checks.</summary>
    private static ResolverResult Strftime(IReadOnlyList<Token> args, IFieldResolver r)
    {
        if (args.Count < 1) throw new FilterException($"[strftime] expected at least 1 arguments, got {args.Count}");
        if (args.Count > 10) throw new FilterException($"[strftime] too many arguments (max allowed 10, got {args.Count})");
        if (args[0].Type != TokenType.Text) throw new FilterException("[strftime] expects the first argument to be a format string");
        ResolverResult format;
        try { format = ResolveToken(args[0], r); }
        catch (FilterException ex) { throw new FilterException($"[strftime] failed to resolve format argument: {ex.Message}"); }
        if (args.Count == 1)
        {
            format.NullFallback = NullFallback.Enforced;
            format.Identifier = "strftime(" + format.Identifier + ")";
            return format;
        }

        if (args[1].Type is not (TokenType.Text or TokenType.Identifier or TokenType.Number))
            throw new FilterException("[strftime] expects the second argument to be of a valid time-value type");
        ResolverResult time;
        try { time = ResolveToken(args[1], r); }
        catch (FilterException ex) { throw new FilterException($"[strftime] failed to resolve time-value argument: {ex.Message}"); }

        var modifiers = new List<ResolverResult>();
        for (var i = 2; i < args.Count; i++)
        {
            if (args[i].Type != TokenType.Text) throw new FilterException($"[strftime] invalid modifier argument {i - 2} - can be only string");
            try { modifiers.Add(ResolveToken(args[i], r)); }
            catch (FilterException ex) { throw new FilterException($"[strftime] failed to resolve modifier argument {i - 2}: {ex.Message}"); }
        }

        var identifiers = new List<string> { format.Identifier, time.Identifier };
        identifiers.AddRange(modifiers.Select(m => m.Identifier));
        var result = new ResolverResult
        {
            NullFallback = NullFallback.Enforced,
            Identifier = "strftime(" + string.Join(",", identifiers) + ")",
            Params = [.. format.Params, .. time.Params, .. modifiers.SelectMany(m => m.Params)],
        };
        if (time.MultiMatch is not null)
        {
            identifiers[1] = time.MultiMatch.ValueIdentifier;
            result.MultiMatch = time.MultiMatch;
            result.MultiMatch.ValueIdentifier = "strftime(" + string.Join(",", identifiers) + ")";
        }
        return result;
    }

    // ---- sort (sort.go) ----

    public static List<(string Name, string Direction)> ParseSort(string sort)
    {
        var list = new List<(string, string)>();
        foreach (var raw in sort.Split(','))
        {
            var field = raw.Trim();
            if (field.StartsWith('-')) list.Add((field[1..], "DESC"));
            else list.Add((field.StartsWith('+') ? field[1..] : field, "ASC"));
        }
        return list;
    }

    /// <summary>One ORDER BY term. @rowid comes back unqualified; the caller prefixes its table.</summary>
    public static string SortExpr(string name, string direction, IFieldResolver r)
    {
        if (name == "@random") return "RANDOM()";
        if (name == "@rowid") return "`_rowid_` " + direction;
        ResolverResult? result = null;
        try { result = r.Resolve(name); }
        catch (FilterException) { }
        if (result is null || result.Params.Count > 0 || result.Identifier.Length == 0 || result.Identifier.Equals("null", StringComparison.OrdinalIgnoreCase))
            throw new FilterException($"invalid sort field {Go.Quote(name)}");
        return result.Identifier + " " + direction;
    }

    /// <summary>The search provider's filter and sort steps for a list request: ?filter= and ?sort= with PocketBase's limits.</summary>
    public static void ApplyListQuery(SqlQuery q, IFieldResolver r, string? filter, string? sort, string rowidTable)
    {
        if (!string.IsNullOrEmpty(filter))
        {
            // Go counts bytes: a filter in another script reaches the limit with fewer letters
            if (Encoding.UTF8.GetByteCount(filter) > MaxFilterLength) throw new FilterException("max filter length limit reached");
            q.Wheres.Add(BuildExpr(filter, r));
        }
        if (string.IsNullOrEmpty(sort)) return;
        var fields = ParseSort(sort);
        if (fields.Count > DefaultSortExprLimit) throw new FilterException("max sort expressions limit reached");
        foreach (var (name, dir) in fields)
        {
            if (Encoding.UTF8.GetByteCount(name) > MaxSortFieldLength) throw new FilterException("max sort field length limit reached");
            var expr = SortExpr(name, dir, r);
            if (name == "@rowid") expr = Sql.Q(rowidTable) + "." + expr;
            q.Orders.Add(expr);
        }
    }

    // ---- regex helpers shared with the record resolver ----

    public static bool ExistInSliceWithRegex(string s, IEnumerable<string> list)
    {
        foreach (var field in list)
        {
            if (!(field.StartsWith('^') && field.EndsWith('$')))
            {
                if (s == field) return true;
                continue;
            }
            // regexp.Compile (a pattern that doesn't compile is skipped), cached by GoRegex
            if (GoRegexp.GoRegex.MatchString(field, s)) return true;
        }
        return false;
    }
}

/// <summary>search.SimpleFieldResolver: plain columns plus data.* JSON paths (used by the logs API).</summary>
internal sealed class SimpleFieldResolver(SqlParams p, params string[] allowedFields) : IFieldResolver
{
    public SqlParams Params { get; } = p;

    public ResolverResult Resolve(string field)
    {
        if (!FilterBuilder.ExistInSliceWithRegex(field, allowedFields)) throw new FilterException($"failed to resolve field {Go.Quote(field)}");
        var parts = field.Split('.');
        if (parts.Length == 1) return new ResolverResult { Identifier = Sql.Q(Go.Columnify(parts[0])) };
        var path = new StringBuilder("$");
        foreach (var part in parts[1..])
        {
            if (int.TryParse(part, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _)) path.Append('[').Append(Go.Columnify(part)).Append(']');
            else path.Append('.').Append(Go.Columnify(part));
        }
        return new ResolverResult { NullFallback = NullFallback.Disabled, Identifier = $"JSON_EXTRACT({Sql.Q(Go.Columnify(parts[0]))}, '{path}')" };
    }
}
