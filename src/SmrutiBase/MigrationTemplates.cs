using System.Text;

namespace SmrutiBase;

/// <summary>
/// What <c>migrate create</c>, <c>migrate collections</c> and <c>--automigrate</c> write into the migrations folder: a
/// port of PocketBase's plugins/migratecmd/templates.go. The JavaScript files are PocketBase's byte for byte, but for
/// the folder in the types reference. A C# program gets a blank migration and the collections snapshot; automatic
/// migrations are JavaScript only.
/// </summary>
internal static class MigrationTemplates
{
    // PocketBase's jsTypesDirective, pointing at SmrutiBase's data folder.
    private const string JsTypesDirective = "/// <reference path=\"../sb_data/types.d.ts\" />\n";

    /// <summary>A collection as a migration sees it: its JSON (without secrets) as Go's map, and its fields' ids in order.</summary>
    internal sealed record State(string Id, string Name, List<string> FieldIds, Dictionary<string, object?> Map)
    {
        /// <summary>
        /// PocketBase's toMap of a collection, without its dates and OAuth2 providers, which never go into a migration
        /// file (the providers hold client secrets).
        /// </summary>
        public static State Of(Collection c)
        {
            using var doc = Json.Parse(Json.Write(w => c.Write(w)));
            var map = (Dictionary<string, object?>)GoCast.Plain(doc.RootElement)!;
            map.Remove("created");
            map.Remove("updated");
            if (map.GetValueOrDefault("oauth2") is Dictionary<string, object?> oauth2) oauth2.Remove("providers");
            return new State(c.Id, c.Name, [.. c.Fields.Select(f => f.Id)], map);
        }

        public List<object?> Fields => (List<object?>)Map["fields"]!;
    }

    public const string JsBlank = JsTypesDirective + """
        migrate((app) => {
          // add up queries...
        }, (app) => {
          // add down queries...
        })

        """;

    /// <summary>jsSnapshotTemplate: a migration that imports these collections.</summary>
    public static string JsSnapshot(IEnumerable<Collection> collections) => JsTypesDirective + $$"""
        migrate((app) => {
          const snapshot = {{Indented(collections.Select(c => (object?)State.Of(c).Map).ToList(), "  ", "  ")}};

          return app.importCollections(snapshot, false);
        }, (app) => {
          return null;
        })

        """;

    private static string JsCreate(State c) => JsTypesDirective + $$"""
        migrate((app) => {
          const collection = new Collection({{Js(c.Map)}});

          return app.save(collection);
        }, (app) => {
          const collection = app.findCollectionByNameOrId({{Go.Quote(c.Id)}});

          return app.delete(collection);
        })

        """;

    private static string JsDelete(State c) => JsTypesDirective + $$"""
        migrate((app) => {
          const collection = app.findCollectionByNameOrId({{Go.Quote(c.Id)}});

          return app.delete(collection);
        }, (app) => {
          const collection = new Collection({{Js(c.Map)}});

          return app.save(collection);
        })

        """;

    /// <summary>
    /// jsDiffTemplate: the migration that turns <paramref name="old"/> into <paramref name="new"/> (null when it was
    /// deleted, or did not exist), and back; null when nothing changed. A new order of the same fields alone is not a
    /// change, as in PocketBase.
    /// </summary>
    public static string? JsDiff(State? @new, State? old)
    {
        if (@new is null) return JsDelete(old ?? throw new MigrationException("the diff template require at least one of the collection to be non-nil"));
        if (old is null) return JsCreate(@new);

        const string Var = "collection";
        List<string> up = [], down = [];

        var upDiff = Diff(old.Map, @new.Map, "fields");
        if (upDiff.Count > 0)
        {
            up.Add("// update collection data");
            up.Add($"unmarshal({Js(upDiff)}, {Var})\n");
            down.Add("// update collection data");
            down.Add($"unmarshal({Js(Diff(@new.Map, old.Map, "fields"))}, {Var})\n");
        }

        // deleted fields
        for (var i = 0; i < old.FieldIds.Count; i++)
        {
            var id = old.FieldIds[i];
            if (@new.FieldIds.Contains(id)) continue;
            up.Add("// remove field");
            up.Add($"{Var}.fields.removeById({Go.Quote(id)})\n");
            down.Add("// add field");
            down.Add($"{Var}.fields.addAt({i}, new Field({Js(old.Fields[i])}))\n");
        }

        // created fields
        for (var i = 0; i < @new.FieldIds.Count; i++)
        {
            var id = @new.FieldIds[i];
            if (old.FieldIds.Contains(id)) continue;
            up.Add("// add field");
            up.Add($"{Var}.fields.addAt({i}, new Field({Js(@new.Fields[i])}))\n");
            down.Add("// remove field");
            down.Add($"{Var}.fields.removeById({Go.Quote(id)})\n");
        }

        // modified fields
        for (var i = 0; i < @new.FieldIds.Count; i++)
        {
            var j = old.FieldIds.IndexOf(@new.FieldIds[i]);
            if (j < 0) continue;
            var (raw, rawOld) = (Js(@new.Fields[i]), Js(old.Fields[j]));
            if (raw == rawOld) continue;
            up.Add("// update field");
            up.Add($"{Var}.fields.addAt({i}, new Field({raw}))\n");
            down.Add("// update field");
            down.Add($"{Var}.fields.addAt({j}, new Field({rawOld}))\n");
        }

        if (up.Count == 0 && down.Count == 0) return null;

        return JsTypesDirective + $$"""
            migrate((app) => {
              const collection = app.findCollectionByNameOrId({{Go.Quote(old.Id)}})

              {{string.Join("\n  ", up).Trim()}}

              return app.save(collection)
            }, (app) => {
              const collection = app.findCollectionByNameOrId({{Go.Quote(@new.Id)}})

              {{string.Join("\n  ", down).Trim()}}

              return app.save(collection)
            })

            """;
    }

    /// <summary>A blank C# migration: registered from a module initializer, as a Go migration registers in its init().</summary>
    public static string CsBlank(string name) => CsFile(name, """
                // add up queries...
                await Task.CompletedTask;
        """, """
                // add down queries...
                await Task.CompletedTask;
        """);

    /// <summary>goSnapshotTemplate in C#: a migration that imports these collections.</summary>
    public static string CsSnapshot(string name, IEnumerable<Collection> collections)
    {
        var json = Indented(collections.Select(c => (object?)State.Of(c).Map).ToList(), "            ", "  ");
        // a raw string literal's quotes are one more than the longest run of quotes in the text
        var quotes = new string('"', Math.Max(3, LongestRun(json, '"') + 1));
        return CsFile(name, $$"""
                    const string snapshot = {{quotes}}
                        {{json}}
                        {{quotes}};

                    await app.ImportCollectionsByMarshaledJsonAsync(snapshot, false);
            """, """
                    await Task.CompletedTask;
            """);
    }

    private static string CsFile(string name, string up, string down) => $$"""
        using System.Runtime.CompilerServices;
        using SmrutiBase;

        internal static class Migration_{{name}}
        {
            [ModuleInitializer]
            internal static void Register() => Migrations.Register(async app =>
            {
        {{up}}
            }, async app =>
            {
        {{down}}
            });
        }

        """;

    private static int LongestRun(string text, char c)
    {
        int longest = 0, run = 0;
        foreach (var x in text)
        {
            run = x == c ? run + 1 : 0;
            longest = Math.Max(longest, run);
        }
        return longest;
    }

    // diffMaps: the keys whose values differ (of two maps, only their changed keys), and null for the keys that are gone.
    private static Dictionary<string, object?> Diff(Dictionary<string, object?> old, Dictionary<string, object?> @new, string? exclude = null)
    {
        var diff = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (key, value) in @new)
        {
            if (key == exclude) continue;
            if (!old.TryGetValue(key, out var before)) diff[key] = value;
            else if (GoJsonWriter.TryMarshal(before) != GoJsonWriter.TryMarshal(value))
            {
                if (before is Dictionary<string, object?> a && value is Dictionary<string, object?> b)
                {
                    var sub = Diff(a, b);
                    if (sub.Count > 0) diff[key] = sub;
                }
                else diff[key] = value;
            }
        }
        foreach (var key in old.Keys)
            if (key != exclude && !@new.ContainsKey(key)) diff[key] = null;
        return diff;
    }

    private static string Js(object? value) => Indented(value, "  ", "  ");

    /// <summary>
    /// json.Marshal with jsontext's WithIndentPrefix and WithIndent, keys sorted (Deterministic): each member and item on
    /// a line of its own that starts with the prefix, a space after a colon, an empty object or array as {} or [].
    /// </summary>
    private static string Indented(object? value, string prefix, string indent)
    {
        var json = GoJsonWriter.TryMarshal(value) ?? throw new MigrationException("failed to serialize collections list");
        var sb = new StringBuilder(json.Length * 2);
        var depth = 0;
        for (var i = 0; i < json.Length; i++)
        {
            var c = json[i];
            switch (c)
            {
                case '"':
                    var start = i;
                    for (i++; json[i] != '"'; i++)
                        if (json[i] == '\\') i++;
                    sb.Append(json, start, i - start + 1);
                    break;
                case '{' or '[' when json[i + 1] is '}' or ']':
                    sb.Append(c).Append(json[++i]);
                    break;
                case '{' or '[':
                    sb.Append(c);
                    depth++;
                    NewLine();
                    break;
                case '}' or ']':
                    depth--;
                    NewLine();
                    sb.Append(c);
                    break;
                case ',':
                    sb.Append(c);
                    NewLine();
                    break;
                case ':':
                    sb.Append(": ");
                    break;
                default:
                    sb.Append(c);
                    break;
            }
        }
        return sb.ToString();

        void NewLine()
        {
            sb.Append('\n').Append(prefix);
            for (var d = 0; d < depth; d++) sb.Append(indent);
        }
    }
}
