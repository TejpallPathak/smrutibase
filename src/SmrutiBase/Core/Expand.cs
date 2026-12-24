using System.Globalization;
using System.Text;
using System.Text.Json;

namespace SmrutiBase;

/// <summary>
/// ?fields=id,title:excerpt(200,true),expand.owner.name,* — which keys of a record (and its expand) to return.
/// </summary>
internal sealed class Picker
{
    internal sealed record Excerpt(int Max, bool Ellipsis)
    {
        /// <summary>Strips HTML tags, collapses whitespace and truncates, like PocketBase's :excerpt modifier.</summary>
        public string Apply(string text)
        {
            var sb = new StringBuilder(Math.Min(text.Length, Max + 8));
            var inTag = false;
            var lastSpace = true;
            foreach (var ch in text)
            {
                if (ch == '<') { inTag = true; continue; }
                if (ch == '>' && inTag) { inTag = false; continue; }
                if (inTag) continue;
                if (char.IsWhiteSpace(ch))
                {
                    if (!lastSpace) sb.Append(' ');
                    lastSpace = true;
                    continue;
                }
                sb.Append(ch);
                lastSpace = false;
            }
            var plain = sb.ToString().Trim();
            if (plain.Length <= Max) return plain;
            var cut = plain[..Max].TrimEnd();
            return Ellipsis ? cut + "..." : cut;
        }
    }

    private bool _all;
    private readonly Dictionary<string, Excerpt?> _names = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Picker> _children = new(StringComparer.Ordinal);

    public bool Includes(string key) => _all || _names.ContainsKey(key) || _children.ContainsKey(key);

    /// <summary>The picker for a nested object, or null when the whole object is wanted.</summary>
    public Picker? Child(string key) => _children.TryGetValue(key, out var c) ? c : null;

    public Excerpt? ExcerptFor(string key) => _names.TryGetValue(key, out var e) ? e : null;

    /// <summary>
    /// Writes any JSON value keeping only the picked keys, as PocketBase's picker does on a whole response: nested
    /// objects follow their dotted paths, every item of an array is picked with the same rules, and :excerpt applies
    /// to strings.
    /// </summary>
    public void Write(Utf8JsonWriter w, JsonElement e)
    {
        if (e.ValueKind == JsonValueKind.Array)
        {
            w.WriteStartArray();
            foreach (var item in e.EnumerateArray()) Write(w, item);
            w.WriteEndArray();
            return;
        }
        if (e.ValueKind != JsonValueKind.Object)
        {
            e.WriteTo(w);
            return;
        }
        w.WriteStartObject();
        foreach (var p in e.EnumerateObject())
        {
            if (!Includes(p.Name)) continue;
            w.WritePropertyName(p.Name);
            if (Child(p.Name) is { } child) child.Write(w, p.Value);
            else if (ExcerptFor(p.Name) is { } excerpt && p.Value.ValueKind == JsonValueKind.String) w.WriteStringValue(excerpt.Apply(p.Value.GetString()!));
            else p.Value.WriteTo(w);
        }
        w.WriteEndObject();
    }

    /// <summary>The picker of a request's ?fields= (its first value, as Go's Query().Get reads it).</summary>
    public static Picker? FromQuery(IQueryCollection query) => Parse(query["fields"] is { Count: > 0 } v ? v[0] : null);

    public static Picker? Parse(string? fields)
    {
        if (string.IsNullOrWhiteSpace(fields)) return null;
        var root = new Picker();
        foreach (var raw in SplitTopLevel(fields))
        {
            var item = raw.Trim();
            if (item.Length == 0) continue;
            Excerpt? excerpt = null;
            var colon = item.IndexOf(':');
            if (colon >= 0)
            {
                excerpt = ParseExcerpt(item[(colon + 1)..]);
                item = item[..colon];
            }
            var parts = item.Split('.');
            var node = root;
            for (var i = 0; i < parts.Length - 1; i++)
            {
                if (!node._children.TryGetValue(parts[i], out var child)) node._children[parts[i]] = child = new Picker();
                node = child;
            }
            if (parts[^1] == "*") node._all = true;
            else node._names[parts[^1]] = excerpt;
        }
        return root;
    }

    private static Excerpt? ParseExcerpt(string modifier)
    {
        if (!modifier.StartsWith("excerpt(", StringComparison.Ordinal) || !modifier.EndsWith(')')) return null;
        var args = modifier["excerpt(".Length..^1].Split(',', StringSplitOptions.TrimEntries);
        if (!int.TryParse(args[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var max) || max <= 0) return null;
        return new Excerpt(max, args.Length > 1 && args[1] is "true" or "1");
    }

    private static IEnumerable<string> SplitTopLevel(string s)
    {
        var depth = 0;
        var start = 0;
        for (var i = 0; i < s.Length; i++)
        {
            if (s[i] == '(') depth++;
            else if (s[i] == ')') depth--;
            else if (s[i] == ',' && depth == 0)
            {
                yield return s[start..i];
                start = i + 1;
            }
        }
        yield return s[start..];
    }
}

/// <summary>
/// ?expand=owner,owner.team: a port of PocketBase's ExpandRecords (core/record_query_expand.go) with the API's
/// expandFetch (apis/record_helpers.go), as of PocketBase 0.43.1. Each normalized path is expanded on its own, up to
/// 6 levels: the related records are fetched with the related collection's viewRule for the caller (superusers skip
/// it; only they can expand a hidden relation field, or a back-relation whose field is hidden), go through the enrich
/// hooks (context "expand"), and are merged into what earlier paths expanded. A path that fails (an unknown field, a
/// hidden relation, a collection only superusers can view, a rule that doesn't build, a hook error) leaves every
/// relation on it out and is returned with its error, which the caller logs as PocketBase does.
/// </summary>
internal static partial class Expander
{
    private const int MaxNestedRels = 6;

    // PocketBase's deprecated "collection(field)" back-relation syntax (Go's \w is ASCII only)
    [System.Text.RegularExpressions.GeneratedRegex(@"^([0-9A-Za-z_]+)\(([0-9A-Za-z_]+)\)\z")]
    private static partial System.Text.RegularExpressions.Regex ViaOld();

    /// <summary>The expand paths of a query value (the first <c>expand</c> value, split at commas, as PocketBase does).</summary>
    public static string? Param(HttpContext ctx) => ctx.Request.Query["expand"] is { Count: > 0 } v ? v[0] : null;

    /// <summary>
    /// Expands <paramref name="recs"/> (all of one collection) along each path of <paramref name="expand"/>. Returns
    /// the failed paths with Go's error texts, or null when none failed.
    /// </summary>
    public static async Task<List<(string Path, string Error)>?> ApplyAsync(AppState s, RequestInfo info, IReadOnlyList<Rec> recs, string? expand, Action<IReadOnlyList<Rec>>? resolved = null)
    {
        if (string.IsNullOrEmpty(expand) || recs.Count == 0) return null;
        var paths = Normalize(expand.Split(','));
        if (paths.Count == 0) return null;
        info = info.WithContext("expand");
        List<(string, string)>? failed = null;
        foreach (var path in paths)
        {
            try { await ExpandAsync(s, (field, ids) => FetchAsync(s, info, field.CollectionId ?? "", field.Name, field.Hidden, ids, resolved), recs, path, 1); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                (failed ??= []).Add((path, ex.Message));
            }
        }
        return failed;
    }

    /// <summary>
    /// Reads the records a relation points to: <paramref name="field"/> is the relation field (for a back-relation, one
    /// made for it, named as the expand key), <paramref name="ids"/> their ids.
    /// </summary>
    internal delegate Task<List<Rec>> Fetch(Field field, List<string> ids);

    /// <summary>
    /// PocketBase's app.ExpandRecords, for a program: no access checks and no enrich hooks, the related records come from
    /// <paramref name="fetch"/>. Returns the failed paths with their errors.
    /// </summary>
    public static async Task<List<(string Path, Exception Error)>> ExpandRecordsAsync(AppState s, IReadOnlyList<Rec> recs, IEnumerable<string> expands, Fetch fetch)
    {
        var failed = new List<(string, Exception)>();
        foreach (var path in Normalize(expands))
        {
            try { await ExpandAsync(s, fetch, recs, path, 1); }
            catch (Exception ex) when (ex is not (OperationCanceledException or GoPanicException))
            {
                failed.Add((path, ex));
            }
        }
        return failed;
    }

    /// <summary>defaultEnrichRecords' error for the failed paths: "failed to expand records: failed to expand "a": ...".</summary>
    public static string ErrorText(List<(string Path, string Error)> failed) =>
        "failed to expand records: " + string.Join('\n', failed.Select(f => "failed to expand " + Go.Quote(f.Path) + ": " + f.Error));

    /// <summary>
    /// PocketBase's normalizeExpands: spaces removed, dots trimmed at both ends, empty paths dropped, a path dropped
    /// when a longer one starts with it and a dot, then duplicates removed.
    /// </summary>
    internal static List<string> Normalize(IEnumerable<string> raw)
    {
        var normalized = raw.Select(p => p.Replace(" ", "", StringComparison.Ordinal).Trim('.')).Where(p => p.Length > 0).ToList();
        var result = new List<string>(normalized.Count);
        for (var i = 0; i < normalized.Count; i++)
        {
            var skip = false;
            for (var j = 0; j < normalized.Count && !skip; j++)
                skip = i != j && normalized[j].StartsWith(normalized[i] + ".", StringComparison.Ordinal);
            if (!skip && !result.Contains(normalized[i], StringComparer.Ordinal)) result.Add(normalized[i]);
        }
        return result;
    }

    private sealed class ExpandException(string message) : Exception(message);

    private static async Task ExpandAsync(AppState s, Fetch fetch, IReadOnlyList<Rec> recs, string path, int level)
    {
        if (path.Length == 0 || level > MaxNestedRels || recs.Count == 0) return;
        var main = recs[0].Collection;
        var dot = path.IndexOf('.');
        var part = dot < 0 ? path : path[..dot];

        System.Text.RegularExpressions.Match m;
        if (part.Contains('('))
        {
            m = ViaOld().Match(part);
            if (m.Success)
                s.App.Logger().Warn("Deprecated expand format", "current", m.Value, "recommended", m.Groups[1].Value + "_via_" + m.Groups[2].Value);
        }
        else m = RecordResolver.ViaRegex().Match(part);

        // the relation field PocketBase's fetch gets; for a back-relation one named as the expand key, hidden when the
        // back-relation's field is
        Field relField;
        if (m.Success)
        {
            var back = s.Collections.Find(m.Groups[1].Value) ?? throw new ExpandException($"couldn't find back-related collection {Go.Quote(m.Groups[1].Value)}");
            var backField = back.GetField(m.Groups[2].Value);
            if (backField is not { Type: "relation" } || backField.CollectionId != main.Id)
                throw new ExpandException($"couldn't find back-relation field {Go.Quote(m.Groups[2].Value)} in collection {Go.Quote(back.Name)}");
            // the back-related ids become a dynamic value of each record, as in PocketBase
            var backIds = BackRelationIds(s, back, backField, recs);
            for (var i = 0; i < recs.Count; i++)
                if (backIds[i].Count > 0) recs[i].RawSet(part, backIds[i]);
            relField = new Field
            {
                Name = part, Type = "relation", CollectionId = back.Id, Hidden = backField.Hidden,
                MaxSelect = RecordResolver.HasSingleColumnUniqueIndex(back.Indexes, backField.Name) ? 1 : int.MaxValue,
            };
        }
        else
        {
            var field = main.GetField(part);
            if (field is not { Type: "relation" })
                throw new ExpandException($"couldn't find relation field {Go.Quote(part)} in collection {Go.Quote(main.Name)}");
            relField = field;
        }

        var relIds = new List<string>[recs.Count];
        var unique = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < recs.Count; i++)
        {
            relIds[i] = StringSlice(recs[i].RawGet(part));
            foreach (var id in relIds[i])
                if (seen.Add(id)) unique.Add(id);
        }

        var rels = await fetch(relField, unique);
        if (dot >= 0) await ExpandAsync(s, fetch, rels, path[(dot + 1)..], level + 1);

        var indexed = new Dictionary<string, Rec>(rels.Count, StringComparer.Ordinal);
        foreach (var rel in rels) indexed[rel.Id] = rel;
        for (var i = 0; i < recs.Count; i++)
        {
            var model = recs[i];
            // the "expand" key is returned, even empty, by every record a path reached
            model.Expand ??= new(StringComparer.Ordinal);
            var valid = new List<Rec>(relIds[i].Count);
            foreach (var id in relIds[i])
                if (indexed.TryGetValue(id, out var rel)) valid.Add(rel);
            if (valid.Count == 0) continue;
            if (model.Expand.TryGetValue(part, out var old))
            {
                IEnumerable<Rec> olds = old switch { Rec r => [r], List<Rec> l => l, _ => [] };
                foreach (var oldRel in olds)
                    foreach (var rel in valid)
                        if (rel.Id == oldRel.Id) rel.MergeExpand(oldRel.Expand);
            }
            model.Expand[part] = relField.IsMulti ? valid : valid[0];
        }
    }

    /// <summary>
    /// expandFetch: the related collection from the cache (Go's sql.ErrNoRows when it is gone), the related records by
    /// id, limited for a caller who isn't a superuser (a hidden relation field is refused, then the collection's
    /// viewRule applies), then the enrich hooks, whose default action resolves their flags.
    /// </summary>
    private static async Task<List<Rec>> FetchAsync(AppState s, RequestInfo info, string collectionId, string fieldName, bool hidden, List<string> ids, Action<IReadOnlyList<Rec>>? resolved)
    {
        var target = s.Collections.Find(collectionId) ?? throw new ExpandException("sql: no rows in result set");
        var q = new SqlQuery();
        if (!info.Superuser)
        {
            if (hidden) throw new ExpandException($"only superusers can expand hidden field {Go.Quote(fieldName)}");
            if (target.ViewRule is null) throw new ExpandException($"only superusers can view collection {Go.Quote(target.Name)} records");
            if (target.ViewRule.Length > 0)
            {
                var resolver = new RecordResolver(s.Collections, target, info, allowHidden: true, q.P);
                q.Wheres.Add(FilterBuilder.BuildExpr(target.ViewRule, resolver));
                resolver.UpdateQuery(q);
            }
        }
        if (ids.Count == 0) return [];
        q.Wheres.Insert(0, Sql.Col(target.Name, "id") + " IN (" + string.Join(", ", ids.Select(q.P.Add)) + ")");
        var related = s.Records.Query(target, q, ids.Count, 0);
        if (related.Count == 0) return related;
        if (s.App.RecordEnrichHook.Length == 0)
        {
            AuthAccess.ResolveEmailVisibility(s, info, related);
            resolved?.Invoke(related);
        }
        else
            await s.App.TriggerRecordEnrichAsync(info, related, () =>
            {
                s.App.ResolveRecordFlags(info, related);
                resolved?.Invoke(related);
                return Task.CompletedTask;
            });
        return related;
    }

    /// <summary>Go's GetStringSlice on a record value: a list, a JSON array or one string; empty values and duplicates dropped.</summary>
    private static List<string> StringSlice(object? v)
    {
        IEnumerable<string> items = v switch
        {
            null => [],
            string str when str.Length == 0 => [],
            string str when str.Contains('[') => TryJsonArray(str) ?? [str],
            string str => [str],
            IEnumerable<string> e => e,
            _ => [],
        };
        var result = new List<string>();
        foreach (var x in items)
            if (x.Length > 0 && !result.Contains(x, StringComparer.Ordinal)) result.Add(x);
        return result;
    }

    private static List<string>? TryJsonArray(string str)
    {
        try
        {
            using var doc = Json.Parse(str);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return null;
            var list = new List<string>();
            foreach (var x in doc.RootElement.EnumerateArray())
            {
                if (x.ValueKind != JsonValueKind.String) return null;
                list.Add(x.GetString()!);
            }
            return list;
        }
        catch (JsonException) { return null; }
    }

    /// <summary>
    /// PocketBase's indirect expand: for each record, the ids (at most 1000, in table order) of the back-related
    /// records whose relation field points at it.
    /// </summary>
    private static List<string>[] BackRelationIds(AppState s, Collection back, Field backField, IReadOnlyList<Rec> recs)
    {
        var col = Sql.Q(backField.Name);
        var where = backField.IsMulti ? $"EXISTS (SELECT 1 FROM {Sql.JsonEach(col)} je WHERE je.value = $id)" : $"{col} = $id";
        var result = new List<string>[recs.Count];
        using var lease = s.Data.Read();
        using var cmd = Db.Command(lease.Connection, null, $"SELECT id FROM {back.Quoted} WHERE {where} LIMIT 1000");
        var p = cmd.Parameters.Add("$id", Microsoft.Data.Sqlite.SqliteType.Text);
        for (var i = 0; i < recs.Count; i++)
        {
            p.Value = recs[i].Id;
            result[i] = [];
            using var r = cmd.ExecuteReader();
            while (r.Read()) result[i].Add(Convert.ToString(r.GetValue(0), System.Globalization.CultureInfo.InvariantCulture) ?? "");
        }
        return result;
    }
}
