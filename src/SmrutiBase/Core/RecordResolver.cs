using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SmrutiBase;

/// <summary>
/// A port of PocketBase's core.RecordFieldResolver and its runner: resolves record fields, relation paths
/// (LEFT JOINs plus "every related value must match" subqueries), _via_ back-relations, @collection joins,
/// @request.* values and modifiers. Joins collect here and go into the query with <see cref="UpdateQuery"/>.
/// When hidden fields aren't allowed (a non-superuser's client filter), every joined collection's own list rule
/// is added too, as PocketBase does.
/// </summary>
internal sealed partial class RecordResolver : IFieldResolver
{
    private const int MaxNestedRels = 6;

    private static readonly Regex[] AllowedFields =
    [
        new(@"^\w+[\w.:]*$", RegexOptions.ECMAScript),
        new(@"^@request\.context$", RegexOptions.ECMAScript),
        new(@"^@request\.method$", RegexOptions.ECMAScript),
        new(@"^@request\.auth\.[\w.:]*\w+$", RegexOptions.ECMAScript),
        new(@"^@request\.body\.[\w.:]*\w+$", RegexOptions.ECMAScript),
        new(@"^@request\.query\.[\w.:]*\w+$", RegexOptions.ECMAScript),
        new(@"^@request\.headers\.[\w.:]*\w+$", RegexOptions.ECMAScript),
        new(@"^@collection\.\w+(:\w+)?\.[\w.:]*\w+$", RegexOptions.ECMAScript),
    ];

    private static readonly HashSet<string> PlainAuthFields =
        ["@request.auth.id", "@request.auth.collectionId", "@request.auth.collectionName", "@request.auth.email", "@request.auth.emailVisibility", "@request.auth.verified"];

    private static readonly HashSet<string> Modifiers = ["isset", "each", "length", "lower", "changed"];

    [GeneratedRegex("^([A-Za-z0-9_]+)_via_([A-Za-z0-9_]+)\\z")]
    internal static partial Regex ViaRegex();

    private readonly CollectionStore _store;
    private readonly RequestInfo? _info;
    private Collection _base;
    private string _baseAlias;
    private string _baseTable;
    private bool _baseIsDummy;
    private List<SqlJoin> _joins = [];
    private readonly List<(Collection Collection, string Alias)> _ruleJoins = [];
    private string _suffix = "";

    public SqlParams Params { get; }

    /// <summary>Whether hidden fields can be filtered (rules: yes; a non-superuser's ?filter: no).</summary>
    public bool AllowHidden { get; set; }

    /// <param name="store">The collections, for relation and @collection joins.</param>
    /// <param name="collection">The collection whose records are filtered.</param>
    /// <param name="info">What @request.* refers to; null for a filter without request data.</param>
    /// <param name="allowHidden">Whether hidden fields can be filtered (rules: yes; a non-superuser's ?filter: no).</param>
    /// <param name="p">The query's parameters, which the resolved names add to.</param>
    /// <param name="dummyTable">For create rules and realtime checks: the CTE holding the not-yet-stored record, used instead of the collection's table.</param>
    public RecordResolver(CollectionStore store, Collection collection, RequestInfo? info, bool allowHidden, SqlParams p, string? dummyTable = null)
    {
        _store = store;
        _info = info;
        _base = collection;
        _baseAlias = dummyTable ?? Go.Columnify(collection.Name);
        _baseTable = dummyTable ?? Go.Columnify(collection.Name);
        _baseIsDummy = dummyTable is not null;
        AllowHidden = allowHidden;
        Params = p;
    }

    /// <summary>Adds the collected joins (DISTINCT when there are any) and the joined collections' list rules to the query.</summary>
    public void UpdateQuery(SqlQuery q)
    {
        if (_joins.Count > 0)
        {
            q.Distinct = true;
            q.Joins.AddRange(_joins);
        }
        foreach (var (c, alias) in _ruleJoins) ApplyCollectionListRule(c, alias, q);
    }

    private void ApplyCollectionListRule(Collection c, string alias, SqlQuery q)
    {
        if (AllowHidden || c.ListRule is not { Length: > 0 } rule) return;
        var clone = new RecordResolver(_store, c, _info, allowHidden: true, Params)
        {
            _baseAlias = alias, _baseTable = Go.Columnify(c.Name), _suffix = "_lr" + Params.NextAlias(),
        };
        string expr;
        // "id=''" keeps rows whose relation is empty (the joined columns are NULL), as PocketBase does.
        try { expr = FilterBuilder.BuildExpr("id='' || (\n" + rule + "\n)", clone); }
        catch (FilterException ex) { throw new FilterException($"failed to build {Go.Quote(c.Name)} ListRule join subquery filter expression: {ex.Message}"); }
        q.Wheres.Add(expr);
        if (clone._joins.Count > 0)
        {
            q.Distinct = true;
            q.Joins.AddRange(clone._joins);
        }
    }

    public ResolverResult Resolve(string field) => new Runner(this, field).Run();

    private Collection? LoadCollection(string nameOrId)
    {
        if (!_baseIsDummy && (nameOrId == _base.Name || nameOrId == _base.Id)) return _base;
        return _store.Find(nameOrId);
    }

    /// <param name="collection">The joined collection, or null for json_each(...) joins.</param>
    /// <param name="tableSql">The joined table, as SQL (a quoted table name or a json_each(...) call).</param>
    /// <param name="alias">The join's alias, unquoted.</param>
    /// <param name="on">The join condition, or null for none.</param>
    private void RegisterJoin(Collection? collection, string tableSql, string alias, string? on)
    {
        if (!AllowHidden && collection is not null)
        {
            if (collection.ListRule is null)
                throw new FilterException($"{Go.Quote(collection.Name)} fields can be accessed only when allowHiddenFields is enabled or by superusers");
            var existing = _ruleJoins.FindIndex(j => j.Alias == alias);
            if (existing >= 0) _ruleJoins[existing] = (collection, alias);
            else _ruleJoins.Add((collection, alias));
        }
        var join = new SqlJoin(tableSql, alias, on);
        var index = _joins.FindIndex(j => j.Alias == alias);
        if (index >= 0) _joins[index] = join;
        else _joins.Add(join);
    }

    private static (string Name, string Modifier) SplitModifier(string combined)
    {
        var parts = combined.Split(':');
        if (parts.Length != 2) return (combined, "");
        return Modifiers.Contains(parts[1]) ? (parts[0], parts[1]) : throw new FilterException($"unknown modifier in {Go.Quote(combined)}");
    }

    private static bool IsMultiValuer(Field f) => f.Type is "select" or "relation" or "file";

    private static ResolverResult Null() => new() { Identifier = "NULL" };

    // ---- @request.* static values ----

    /// <summary>Looks up context/method/query/headers/body/auth values like PocketBase's extractNestedVal.</summary>
    private (bool Found, object? Value) Extract(string[] path)
    {
        object? current = path[0] switch
        {
            "context" => _info!.Context,
            "method" => _info!.Method,
            "query" => _info!.Query,
            "headers" => _info!.Headers,
            "body" => _info!.Body is { } b ? b : new Dictionary<string, JsonElement>(),
            "auth" => AuthExport(),
            _ => Missing.Value,
        };
        if (current is Missing) return (false, null);
        for (var i = 1; i < path.Length; i++)
        {
            var key = path[i];
            switch (current)
            {
                case IReadOnlyDictionary<string, string> m:
                    if (!m.TryGetValue(key, out var s)) return (false, null);
                    current = s;
                    break;
                case IReadOnlyDictionary<string, JsonElement> m:
                    if (!m.TryGetValue(key, out var e)) return (false, null);
                    current = e;
                    break;
                case IReadOnlyDictionary<string, object?> m:
                    if (!m.TryGetValue(key, out var o)) return (false, null);
                    current = o;
                    break;
                case JsonElement { ValueKind: JsonValueKind.Object } obj:
                    JsonElement? found = null;
                    foreach (var prop in obj.EnumerateObject())
                        if (prop.Name == key) found = prop.Value;
                    if (found is null) return (false, null);
                    current = found.Value;
                    break;
                case JsonElement { ValueKind: JsonValueKind.Array } arr:
                    if (!int.TryParse(key, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var idx) || idx < 0 || idx >= arr.GetArrayLength())
                        return (false, null);
                    current = arr[idx];
                    break;
                default:
                    return (false, null);
            }
        }
        return (true, current is JsonElement je ? FromJson(je) : current);
    }

    private sealed class Missing { public static readonly Missing Value = new(); }

    /// <summary>The signed-in record's plain values (email always included, as PocketBase unhides it for rules).</summary>
    private IReadOnlyDictionary<string, object?>? AuthExport()
    {
        var a = _info!.Auth;
        if (a is null) return null;
        var rec = a.Record;
        return new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["id"] = a.Id,
            ["collectionId"] = a.Collection.Id,
            ["collectionName"] = a.Collection.Name,
            ["email"] = rec.RawGet("email") as string ?? "",
            ["emailVisibility"] = IsTrue(rec.RawGet("emailVisibility")),
            ["verified"] = IsTrue(rec.RawGet("verified")),
        };
    }

    private static bool IsTrue(object? v) => v is long l ? l != 0 : v is true;

    /// <summary>A JSON body value as Go sees it: string, double, bool, null; objects and arrays stay JSON.</summary>
    private static object? FromJson(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.String => e.GetString(),
        JsonValueKind.Number => e.GetDouble(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        _ => e,
    };

    private ResolverResult ResolveStatic(string[] path)
    {
        var (last, modifier) = SplitModifier(path[^1]);
        path = [.. path[..^1], last];
        var (found, value) = Extract(path);
        if (modifier == "isset") return new ResolverResult { Identifier = found ? "TRUE" : "FALSE" };

        switch (value)
        {
            case null:
            case bool or double or long:
                break;
            case string s:
                if (_base.GetField(last) is { Type: "number" } && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) value = d;
                break;
            case JsonElement je:
                value = GoJson(je);
                break;
            default:
                value = FilterBuilder.ToGoString(value);
                break;
        }

        if (modifier.Length > 0 && modifier != "lower") throw new FilterException($"invalid modifier sequence {last}:{modifier}");
        if (value is null) return Null();
        var name = Params.Add(value);
        return new ResolverResult { Identifier = modifier == "lower" ? "LOWER(" + name + ")" : name, Params = [name] };
    }

    private JsonElement? BodyValue(string name) =>
        _info?.Body is { } b && b.TryGetValue(name, out var v) ? v : null;

    /// <summary>toSlice: null is empty, an array is its items, anything else is one item.</summary>
    private static List<JsonElement> ToSlice(JsonElement? v)
    {
        if (v is not { } e || e.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return [];
        return e.ValueKind == JsonValueKind.Array ? [.. e.EnumerateArray()] : [e];
    }

    /// <summary>Go's cast.ToString for a JSON value (arrays and objects can't be cast and give "").</summary>
    private static string CastString(JsonElement? v) => v switch
    {
        null => "",
        { ValueKind: JsonValueKind.String } e => e.GetString()!,
        { ValueKind: JsonValueKind.Number } e => FilterBuilder.ToGoString(e.GetDouble()),
        { ValueKind: JsonValueKind.True } => "true",
        { ValueKind: JsonValueKind.False } => "false",
        _ => "",
    };

    /// <summary>list.ToUniqueStringSlice: the unique non-empty ids sent for a relation field.</summary>
    private static List<string> UniqueStrings(JsonElement? v)
    {
        var items = new List<string>();
        foreach (var e in ToSlice(v))
        {
            if (e.ValueKind == JsonValueKind.String && e.GetString() is { } s && s.StartsWith('['))
            {
                try
                {
                    using var doc = Json.Parse(s);
                    if (doc.RootElement.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var x in doc.RootElement.EnumerateArray()) items.Add(CastString(x));
                        continue;
                    }
                }
                catch (JsonException) { }
            }
            items.Add(CastString(e));
        }
        return [.. items.Where(x => x.Length > 0).Distinct(StringComparer.Ordinal)];
    }

    /// <summary>Compact JSON with sorted keys, like Go's deterministic json.Marshal.</summary>
    private static string GoJson(JsonElement e) => Json.Write(w => WriteSorted(w, e));

    private static string GoJson(List<JsonElement> items) => Json.Write(w =>
    {
        w.WriteStartArray();
        foreach (var x in items) WriteSorted(w, x);
        w.WriteEndArray();
    });

    private static void WriteSorted(Utf8JsonWriter w, JsonElement e)
    {
        switch (e.ValueKind)
        {
            case JsonValueKind.Object:
                w.WriteStartObject();
                var last = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                foreach (var p in e.EnumerateObject()) last[p.Name] = p.Value;
                foreach (var (k, v) in last.OrderBy(x => x.Key, StringComparer.Ordinal))
                {
                    w.WritePropertyName(k);
                    WriteSorted(w, v);
                }
                w.WriteEndObject();
                break;
            case JsonValueKind.Array:
                w.WriteStartArray();
                foreach (var x in e.EnumerateArray()) WriteSorted(w, x);
                w.WriteEndArray();
                break;
            case JsonValueKind.Number:
                w.WriteNumberValue(e.GetDouble());
                break;
            default:
                e.WriteTo(w);
                break;
        }
    }

    /// <summary>dbutils.FindSingleColumnUniqueIndex: a UNIQUE index on exactly this one column.</summary>
    internal static bool HasSingleColumnUniqueIndex(IEnumerable<string> indexes, string column) =>
        IndexDef.FindSingleColumnUnique(indexes, column) is not null;

    /// <summary>One Resolve call: walks the dotted path, adding joins to the resolver and to the multi-match subquery.</summary>
    private sealed class Runner(RecordResolver r, string fieldName)
    {
        private string[] _props = [];
        private Collection _active = null!;
        private bool _activeIsDummy;
        private string _alias = "";
        private bool _nullifyMissing;
        private bool _withMultiMatch;
        private string _mmAlias = "";
        private MultiMatchSubquery _mm = null!;

        public ResolverResult Run()
        {
            if (!AllowedFields.Any(x => x.IsMatch(fieldName))) throw new FilterException($"failed to resolve field {Go.Quote(fieldName)}");

            _props = fieldName.Split('.');
            _active = r._base;
            _activeIsDummy = r._baseIsDummy;
            _alias = r._baseAlias;
            _nullifyMissing = _props[0] == "@request";
            _mm = new MultiMatchSubquery { TargetTableAlias = _alias, FromTableName = Sql.Q(r._baseTable), FromTableAlias = "__mm_" + _alias };
            _mmAlias = _mm.FromTableAlias;

            if (_props[0] == "@collection") return CollectionField();
            if (_props[0] == "@request")
            {
                if (r._info is null) return Null();
                if (fieldName.StartsWith("@request.auth.", StringComparison.Ordinal)) return AuthField();
                if (fieldName.StartsWith("@request.body.", StringComparison.Ordinal) && _props.Length > 2)
                {
                    var (name, modifier) = SplitModifier(_props[2]);
                    var bodyField = r._base.GetField(name);
                    if (bodyField is null) return r.ResolveStatic(_props[1..]);
                    if (bodyField.Type == "relation" && _props.Length > 3) return BodyRelationField(bodyField);
                    if (_props.Length == 3)
                    {
                        switch (modifier)
                        {
                            case "each": return BodyEach(bodyField);
                            case "length": return BodyLength(bodyField);
                            case "lower": return BodyLower(bodyField);
                            case "changed": return BodyChanged(bodyField);
                        }
                    }
                }
                return r.ResolveStatic(_props[1..]);
            }
            return ActiveProps();
        }

        private void SetActive(Collection c, string alias)
        {
            _active = c;
            _activeIsDummy = false;
            _alias = alias;
        }

        private ResolverResult CollectionField()
        {
            if (_props.Length < 3) throw new FilterException($"invalid @collection field path in {Go.Quote(fieldName)}");
            var parts = _props[1].Split(':', 2);
            var c = r.LoadCollection(parts[0]) ?? throw new FilterException($"failed to load collection {Go.Quote(_props[1])} from field path {Go.Quote(fieldName)}");
            var alias = (parts.Length == 2 && parts[1].Length > 0
                ? Go.Columnify("__collection_alias_" + parts[1])
                : Go.Columnify("__collection_" + c.Name)) + r._suffix;
            SetActive(c, alias);
            _withMultiMatch = true;
            r.RegisterJoin(c, Sql.Q(Go.Columnify(c.Name)), alias, null);
            _mmAlias = "__mm_" + alias;
            _mm.Joins.Add(new SqlJoin(Sql.Q(Go.Columnify(c.Name)), _mmAlias, null));
            _props = _props[2..];
            return ActiveProps();
        }

        private ResolverResult AuthField()
        {
            var auth = r._info?.Auth;
            if (auth is null) return Null();
            if (PlainAuthFields.Contains(fieldName)) return r.ResolveStatic(_props[1..]);

            var c = auth.Collection;
            var alias = "__auth_" + Go.Columnify(c.Name) + r._suffix;
            SetActive(c, alias);
            r.RegisterJoin(c, Sql.Q(Go.Columnify(c.Name)), alias, Sql.Col(alias, "id") + "=" + r.Params.Add(auth.Id));
            _mmAlias = "__mm_" + alias;
            _mm.Joins.Add(new SqlJoin(Sql.Q(Go.Columnify(c.Name)), _mmAlias, Sql.Col(_mmAlias, "id") + "=" + r.Params.Add(auth.Id)));
            _props = _props[2..];
            return ActiveProps();
        }

        private ResolverResult BodyChanged(Field f)
        {
            var aliasExpr = FilterBuilder.BuildExpr($"@request.body.{f.Name}:isset = true && @request.body.{f.Name} != {f.Name}", r);
            var placeholder = "@changed@" + f.Name + "@" + r.Params.NextAlias() + "@";
            return new ResolverResult
            {
                Identifier = placeholder,
                NullFallback = NullFallback.Disabled,
                AfterBuild = expr => expr.Replace(placeholder, aliasExpr, StringComparison.Ordinal),
            };
        }

        private ResolverResult BodyLower(Field f)
        {
            var name = r.Params.Add(CastString(r.BodyValue(f.Name)));
            return new ResolverResult { Identifier = "LOWER(" + name + ")", Params = [name] };
        }

        private ResolverResult BodyLength(Field f)
        {
            if (!IsMultiValuer(f)) throw new FilterException($"field {Go.Quote(f.Name)} doesn't support multivalue operations");
            return new ResolverResult { Identifier = ToSlice(r.BodyValue(f.Name)).Count.ToString(CultureInfo.InvariantCulture) };
        }

        private ResolverResult BodyEach(Field f)
        {
            if (!IsMultiValuer(f)) throw new FilterException($"field {Go.Quote(f.Name)} doesn't support multivalue operations");
            var raw = GoJson(ToSlice(r.BodyValue(f.Name)));
            var ph = r.Params.Add(raw);
            var jeAlias = "__dataEach_je_" + Go.Columnify(f.Name) + r._suffix;
            r.RegisterJoin(null, "json_each(" + ph + ")", jeAlias, null);
            var result = new ResolverResult { Identifier = Sql.Col(jeAlias, "value"), Params = [ph] };
            if (f.IsMulti) _withMultiMatch = true;
            if (_withMultiMatch)
            {
                var ph2 = r.Params.Add(raw);
                var jeAlias2 = "__mm_" + jeAlias;
                _mm.Joins.Add(new SqlJoin("json_each(" + ph2 + ")", jeAlias2, null));
                _mm.ValueIdentifier = Sql.Col(jeAlias2, "value");
                result.MultiMatch = _mm;
            }
            return result;
        }

        private ResolverResult BodyRelationField(Field f)
        {
            var target = r.LoadCollection(f.CollectionId)
                ?? throw new FilterException($"failed to load collection {Go.Quote(f.CollectionId)} from data field {Go.Quote(f.Name)}");
            var ids = UniqueStrings(r.BodyValue(f.Name));
            if (ids.Count == 0) return Null();

            var alias = Go.Columnify("__data_" + target.Name + "_" + f.Name) + r._suffix;
            SetActive(target, alias);
            r.RegisterJoin(target, Sql.Q(target.Name), alias, In(Sql.Col(alias, "id"), ids));
            if (f.IsMulti) _withMultiMatch = true;
            _mmAlias = "__mm_" + alias;
            _mm.Joins.Add(new SqlJoin(Sql.Q(target.Name), _mmAlias, In(Sql.Col(_mmAlias, "id"), ids)));
            _props = _props[3..];
            return ActiveProps();
        }

        /// <summary>dbx.In: one value is a plain =.</summary>
        private string In(string col, List<string> values) => values.Count == 1
            ? col + "=" + r.Params.Add(values[0])
            : col + " IN (" + string.Join(", ", values.Select(v => r.Params.Add(v))) + ")";

        private ResolverResult ActiveProps()
        {
            var total = _props.Length;
            for (var i = 0; i < total; i++)
            {
                var prop = _props[i];
                var collection = _active;
                if (i == total - 1) return Finalize(collection, prop);

                var field = collection.GetField(prop);
                if (field is not null && field.Hidden && !r.AllowHidden) throw new FilterException($"non-filterable field {Go.Quote(prop)}");

                // json or geoPoint: the rest of the path is a JSON path
                if (field is { Type: "json" or "geoPoint" })
                {
                    var path = new StringBuilder();
                    var rest = _props[(i + 1)..];
                    for (var j = 0; j < rest.Length; j++)
                    {
                        if (int.TryParse(rest[j], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _))
                            path.Append('[').Append(Go.Columnify(rest[j])).Append(']');
                        else
                        {
                            if (j > 0) path.Append('.');
                            path.Append(Go.Columnify(rest[j]));
                        }
                    }
                    var result = new ResolverResult
                    {
                        NullFallback = NullFallback.Disabled,
                        Identifier = Sql.JsonExtract(Sql.Col(_alias, Go.Columnify(prop)), path.ToString()),
                    };
                    if (_withMultiMatch)
                    {
                        _mm.ValueIdentifier = Sql.JsonExtract(Sql.Col(_mmAlias, Go.Columnify(prop)), path.ToString());
                        result.MultiMatch = _mm;
                    }
                    return result;
                }

                if (i >= MaxNestedRels) throw new FilterException($"max nested relations reached for field {Go.Quote(prop)}");

                if (field is null)
                {
                    if (BackRelation(collection, prop) is { } nullResult) return nullResult;
                    continue;
                }

                if (field.Type != "relation") throw new FilterException($"field {Go.Quote(prop)} is not a valid relation");
                var relCollection = r.LoadCollection(field.CollectionId) ?? throw new FilterException($"failed to load field {Go.Quote(prop)} collection");

                // "owner.id" is the same as "owner" for single relations: no join
                if (!field.IsMulti && i == total - 2 && _props[i + 1] == "id") return Finalize(collection, field.Name);

                var clean = Go.Columnify(field.Name);
                var prefixed = Sql.Col(_alias, clean);
                var newAlias = _alias + "_" + clean + r._suffix;
                var table = Sql.Q(Go.Columnify(relCollection.Name));
                if (!field.IsMulti)
                    r.RegisterJoin(relCollection, table, newAlias, $"{Sql.Col(newAlias, "id")} = {prefixed}");
                else
                {
                    var je = "__je_" + newAlias;
                    r.RegisterJoin(null, Sql.JsonEach(prefixed), je, null);
                    r.RegisterJoin(relCollection, table, newAlias, $"{Sql.Col(newAlias, "id")} = {Sql.Col(je, "value")}");
                }
                SetActive(relCollection, newAlias);

                if (field.IsMulti) _withMultiMatch = true;
                var newAlias2 = _mmAlias + "_" + clean;
                var prefixed2 = Sql.Col(_mmAlias, clean);
                if (!field.IsMulti)
                    _mm.Joins.Add(new SqlJoin(table, newAlias2, $"{Sql.Col(newAlias2, "id")} = {prefixed2}"));
                else
                {
                    var je2 = _mmAlias + "_" + clean + "_je";
                    _mm.Joins.Add(new SqlJoin(Sql.JsonEach(prefixed2), je2, null));
                    _mm.Joins.Add(new SqlJoin(table, newAlias2, $"{Sql.Col(newAlias2, "id")} = {Sql.Col(je2, "value")}"));
                }
                _mmAlias = newAlias2;
            }
            throw new FilterException($"failed to resolve field {Go.Quote(fieldName)}");
        }

        /// <summary>yourCollection_via_yourRelField: joins the records whose relation points back here. Returns a NULL result when @request paths miss.</summary>
        private ResolverResult? BackRelation(Collection collection, string prop)
        {
            var m = ViaRegex().Match(prop);
            if (!m.Success) return _nullifyMissing ? Null() : throw new FilterException($"failed to resolve field {Go.Quote(prop)}");
            var back = r.LoadCollection(m.Groups[1].Value);
            if (back is null) return _nullifyMissing ? Null() : throw new FilterException($"failed to load back relation field {Go.Quote(prop)} collection");
            var backField = back.GetField(m.Groups[2].Value);
            if (backField is null) return _nullifyMissing ? Null() : throw new FilterException($"missing back relation field {Go.Quote(m.Groups[2].Value)}");
            if (backField.Type != "relation") return _nullifyMissing ? Null() : throw new FilterException($"invalid back relation field {Go.Quote(m.Groups[2].Value)}");
            if (backField.Hidden && !r.AllowHidden) throw new FilterException($"non-filterable back relation field {Go.Quote(backField.Name)}");
            var activeId = _activeIsDummy ? collection.Id + "__sb_new" : collection.Id;
            if (backField.CollectionId != activeId)
                return _nullifyMissing ? Null() : throw new FilterException($"invalid collection reference of a back relation field {Go.Quote(backField.Name)}");

            var cleanProp = Go.Columnify(prop);
            var cleanBack = Go.Columnify(backField.Name);
            var newAlias = _alias + "_" + cleanProp + r._suffix;
            var table = Sql.Q(Go.Columnify(back.Name));
            var multiple = backField.IsMulti;
            if (!multiple)
                r.RegisterJoin(back, table, newAlias, $"{Sql.Col(newAlias, cleanBack)} = {Sql.Col(_alias, "id")}");
            else
            {
                var je = "__je_" + newAlias;
                r.RegisterJoin(back, table, newAlias,
                    $"{Sql.Col(_alias, "id")} IN (SELECT {Sql.Col(je, "value")} FROM {Sql.JsonEach(Sql.Col(newAlias, cleanBack))} {Sql.Q(je)})");
            }
            SetActive(back, newAlias);

            if (multiple) _withMultiMatch = true;
            else if (!_withMultiMatch) _withMultiMatch = !HasSingleColumnUniqueIndex(back.Indexes, backField.Name);

            var newAlias2 = _mmAlias + "_" + cleanProp + r._suffix;
            if (!multiple)
                _mm.Joins.Add(new SqlJoin(table, newAlias2, $"{Sql.Col(newAlias2, cleanBack)} = {Sql.Col(_mmAlias, "id")}"));
            else
            {
                var je2 = "__je_" + newAlias2;
                _mm.Joins.Add(new SqlJoin(table, newAlias2,
                    $"{Sql.Col(_mmAlias, "id")} IN (SELECT {Sql.Col(je2, "value")} FROM {Sql.JsonEach(Sql.Col(newAlias2, cleanBack))} {Sql.Q(je2)})"));
            }
            _mmAlias = newAlias2;
            return null;
        }

        private ResolverResult Finalize(Collection collection, string prop)
        {
            var (name, modifier) = SplitModifier(prop);
            var field = collection.GetField(name);
            if (field is null) return _nullifyMissing ? Null() : throw new FilterException($"unknown field {Go.Quote(name)}");
            if (field.Hidden && !r.AllowHidden) throw new FilterException($"non-filterable field {Go.Quote(name)}");

            var clean = Go.Columnify(field.Name);
            var col = Sql.Col(_alias, clean);
            var mmCol = Sql.Col(_mmAlias, clean);

            if (modifier == "length" && IsMultiValuer(field))
            {
                var result = new ResolverResult { Identifier = Sql.JsonArrayLength(col) };
                if (_withMultiMatch)
                {
                    _mm.ValueIdentifier = Sql.JsonArrayLength(mmCol);
                    result.MultiMatch = _mm;
                }
                return result;
            }

            if (modifier == "each" && IsMultiValuer(field))
            {
                var jeAlias = "__je_" + _alias + "_" + clean + r._suffix;
                r.RegisterJoin(null, Sql.JsonEach(col), jeAlias, null);
                var result = new ResolverResult { Identifier = Sql.Col(jeAlias, "value") };
                if (field.IsMulti) _withMultiMatch = true;
                if (_withMultiMatch)
                {
                    var jeAlias2 = "__je_" + _mmAlias + "_" + clean + r._suffix;
                    _mm.Joins.Add(new SqlJoin(Sql.JsonEach(mmCol), jeAlias2, null));
                    _mm.ValueIdentifier = Sql.Col(jeAlias2, "value");
                    result.MultiMatch = _mm;
                }
                return result;
            }

            var res = new ResolverResult { Identifier = col };
            if (_withMultiMatch)
            {
                _mm.ValueIdentifier = mmCol;
                res.MultiMatch = _mm;
            }

            // only auth records with a public email can be matched by email
            if (field.Name == "email" && !r.AllowHidden && collection.IsAuth)
            {
                var visibility = Sql.Col(_alias, "emailVisibility");
                res.AfterBuild = expr => "((" + expr + ") AND (" + visibility + " = TRUE))";
            }

            // json values compare as their SQL equivalents
            if (field.Type == "json")
            {
                res.NullFallback = NullFallback.Disabled;
                res.Identifier = Sql.JsonExtract(col, "");
                if (_withMultiMatch) _mm.ValueIdentifier = Sql.JsonExtract(mmCol, "");
            }

            if (modifier == "lower")
            {
                res.Identifier = "LOWER(" + res.Identifier + ")";
                if (_withMultiMatch) _mm.ValueIdentifier = "LOWER(" + _mm.ValueIdentifier + ")";
            }
            return res;
        }
    }
}
