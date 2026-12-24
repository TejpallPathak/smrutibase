using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace SmrutiBase;

/// <summary>A view query that can't be used, with PocketBase's message (shown as "Invalid query - {message}").</summary>
internal sealed class ViewException(string message) : Exception(message);

/// <summary>
/// PocketBase's view collections (core/view.go): the query is checked and turned into a SQL view, and the collection's
/// fields are inferred from the query - cloned from the source collection where a column maps to a field, a number for
/// COUNT()/TOTAL() and casts, a relation for another collection's id, and JSON otherwise.
/// </summary>
internal static partial class Views
{
    // ---- tools/tokenizer ----

    private sealed class Tokenizer(string text, char[] separators, bool keepSeparator = false)
    {
        private static readonly char[] Whitespace = ['\t', '\n', '\v', '\f', '\r', ' ', '\u0085', ' '];
        private readonly char[] _trimCutset = [.. Whitespace.Where(w => !separators.Contains(w))];
        private int _pos;

        private char Read() => _pos < text.Length ? text[_pos++] : '\0';

        /// <summary>The next token, or null at the end. Throws <see cref="ViewException"/> on unbalanced parentheses or quotes.</summary>
        public string? Scan()
        {
            while (true)
            {
                if (_pos >= text.Length || text[_pos] == '\0') return null;
                var token = ReadToken();
                if (token.Length > 0) return token;
            }
        }

        public List<string> ScanAll()
        {
            var list = new List<string>();
            while (Scan() is { } t) list.Add(t);
            return list;
        }

        private string ReadToken()
        {
            var buf = new StringBuilder();
            var parenthesis = 0;
            var quote = '\0';
            var prev = '\0';
            while (true)
            {
                var ch = Read();
                if (ch == '\0') break;
                if (prev != '\\')
                {
                    if (ch == '(' && quote == '\0') parenthesis++;
                    else if (ch == ')' && parenthesis > 0 && quote == '\0') parenthesis--;
                    else if (ch is '\'' or '"' or '`')
                    {
                        if (quote == ch) quote = '\0';
                        else if (quote == '\0') quote = ch;
                    }
                }
                if (separators.Contains(ch) && parenthesis == 0 && quote == '\0')
                {
                    if (keepSeparator) buf.Append(ch);
                    break;
                }
                prev = ch;
                buf.Append(ch);
            }
            if (parenthesis > 0 || quote != '\0')
                throw new ViewException("unbalanced parenthesis or quoted expression: " + Go.Quote(buf.ToString()));
            return buf.ToString().Trim(_trimCutset);
        }
    }

    // ---- the identifiers parser ----

    internal readonly record struct Ident(string Original, string Alias);

    // Go's \s is [\t\n\f\r ] and \w is [0-9A-Za-z_]; the patterns spell them out.
    [GeneratedRegex(@"(/\*[\s\S]*?\*/)|(--.+$)", RegexOptions.Multiline)]
    private static partial Regex CommentsRegex();

    [GeneratedRegex(@"[\t\n\f\r ]+(full[\t\n\f\r ]+outer[\t\n\f\r ]+join|left[\t\n\f\r ]+outer[\t\n\f\r ]+join|right[\t\n\f\r ]+outer[\t\n\f\r ]+join|full[\t\n\f\r ]+join|cross[\t\n\f\r ]+join|inner[\t\n\f\r ]+join|outer[\t\n\f\r ]+join|left[\t\n\f\r ]+join|right[\t\n\f\r ]+join|join)[\t\n\f\r ]+?",
        RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex JoinRegex();

    [GeneratedRegex(@"[\t\n\f\r ]+(where|group[\t\n\f\r ]+by|having|order|limit|with)[\t\n\f\r ]+?",
        RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex DiscardRegex();

    [GeneratedRegex(@"^cast[\t\n\f\r ]*\(.*[\t\n\f\r ]+as[\t\n\f\r ]+([0-9A-Za-z_]+)[\t\n\f\r ]*\)\z",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex CastRegex();

    [GeneratedRegex(@"^[0-9A-Za-z_]+\z")]
    private static partial Regex FieldNameRegex();

    /// <summary>The select columns and the FROM/JOIN tables of a query, as PocketBase's identifiersParser reads them.</summary>
    public static (List<Ident> Columns, List<Ident> Tables) ParseIdentifiers(string selectQuery)
    {
        var str = selectQuery.Trim().Trim(';');
        str = CommentsRegex().Replace(str, " ");
        str = JoinRegex().Replace(str, " __pb_join__ ");
        str = DiscardRegex().Replace(str, " __pb_discard__ ");

        var tk = new Tokenizer(str, [',', ' ', '\n', '\t'], keepSeparator: true);
        var skip = false;
        var partType = "";
        StringBuilder? active = null;
        StringBuilder selectParts = new(), fromParts = new(), joinParts = new();
        while (tk.Scan() is { } token)
        {
            var trimmed = token.Trim().ToLowerInvariant();
            switch (trimmed)
            {
                case "select":
                    skip = false;
                    partType = "select";
                    active = selectParts;
                    break;
                case "distinct":
                    continue;
                case "from":
                    skip = false;
                    partType = "from";
                    active = fromParts;
                    break;
                case "__pb_join__":
                    skip = false;
                    if (partType == "join") joinParts.Append(',');
                    partType = "join";
                    active = joinParts;
                    break;
                case "__pb_discard__":
                    skip = true;
                    break;
                default:
                    if (partType == "join" && trimmed == "on") skip = true;
                    if (!skip && active is not null) active.Append(' ').Append(token);
                    break;
            }
        }
        var columns = ExtractIdentifiers(selectParts.ToString()); // selects first: their error wins, as in PocketBase
        var tables = ExtractIdentifiers(fromParts.ToString());
        tables.AddRange(ExtractIdentifiers(joinParts.ToString()));
        return (columns, tables);
    }

    private static List<Ident> ExtractIdentifiers(string raw)
    {
        var result = new List<Ident>();
        foreach (var rawIdentifier in new Tokenizer(raw, [',']).ScanAll())
        {
            var parts = new Tokenizer(rawIdentifier, [' ', '\n', '\t']).ScanAll();
            string original, alias;
            switch (parts.Count)
            {
                case 3:
                    if (!parts[1].Equals("as", StringComparison.OrdinalIgnoreCase))
                        throw new ViewException("invalid identifier part - expected \"as\", got " + parts[1]);
                    (original, alias) = (parts[0], parts[2]);
                    break;
                case 2:
                    (original, alias) = (parts[0], parts[1]);
                    break;
                case 1:
                    original = parts[0];
                    alias = parts[0].Split('.')[^1];
                    break;
                default:
                    throw new ViewException("invalid identifier parts [" + string.Join(' ', parts) + "]");
            }
            result.Add(new Ident(TrimRaw(original, "`\"[];"), TrimRaw(alias, "`\"[];'")));
        }
        return result;
    }

    private static string TrimRaw(string s, string chars) => string.Join('.', s.Split('.').Select(p => p.Trim(chars.ToCharArray())));

    // ---- field inference ----

    internal sealed record QueryField(Field Field, Collection? Collection = null, Field? Original = null);

    public static Field DefaultIdField() => new()
    {
        Name = "id", Type = "text", System = true, Required = true, PrimaryKey = true, Pattern = "^[a-z0-9]+$",
    };

    private static Field DefaultField(string name) => name == "id" ? DefaultIdField() : new Field { Name = name, Type = "json", MaxSize = 1 };

    /// <summary>PocketBase's parseQueryToFields: a suggested field per select column alias.</summary>
    public static Dictionary<string, QueryField> ParseQueryToFields(CollectionStore store, string query)
    {
        var (columns, tables) = ParseIdentifiers(query);
        // Tables are matched to collections by exact name; expressions like "(SELECT ...)" are skipped.
        var collections = new Dictionary<string, Collection>(StringComparer.Ordinal);
        foreach (var t in tables)
        {
            if (t.Alias.Contains('(')) continue;
            if (store.Find(t.Original) is { } c && c.Name == t.Original) collections[t.Alias] = c;
        }
        var mainAlias = tables.Count > 0 ? tables[0].Alias : "";
        var result = new Dictionary<string, QueryField>(StringComparer.Ordinal);
        foreach (var col in columns)
        {
            if (col.Alias == "*")
                throw new ViewException("wildcard columns (*) are not supported - manually type the collection field names you want the view query to have");
            var lower = col.Original.ToLowerInvariant();
            if (col.Alias == "id") { result[col.Alias] = new QueryField(DefaultIdField()); continue; }
            if (lower.StartsWith("count(", StringComparison.Ordinal))
            {
                result[col.Alias] = new QueryField(new Field { Name = col.Alias, Type = "number", OnlyInt = true });
                continue;
            }
            if (lower.StartsWith("total(", StringComparison.Ordinal))
            {
                result[col.Alias] = new QueryField(new Field { Name = col.Alias, Type = "number" });
                continue;
            }
            var cast = CastRegex().Match(lower);
            if (cast.Success)
            {
                Field? casted = cast.Groups[1].Value switch
                {
                    "real" or "decimal" or "numeric" => new Field { Name = col.Alias, Type = "number" },
                    "int" or "integer" => new Field { Name = col.Alias, Type = "number", OnlyInt = true },
                    "text" => new Field { Name = col.Alias, Type = "text" },
                    "boolean" or "bool" => new Field { Name = col.Alias, Type = "bool" },
                    _ => null,
                };
                if (casted is not null) { result[col.Alias] = new QueryField(casted); continue; }
            }

            var parts = col.Original.Split('.');
            string fieldName;
            Collection? collection;
            if (parts.Length == 2)
            {
                fieldName = parts[1];
                collections.TryGetValue(parts[0], out collection);
            }
            else
            {
                fieldName = parts[0];
                collections.TryGetValue(mainAlias, out collection);
            }
            if (collection is null) { result[col.Alias] = new QueryField(DefaultField(col.Alias)); continue; }
            var field = collection.Fields.FirstOrDefault(f => f.Name.Equals(fieldName, StringComparison.OrdinalIgnoreCase));
            if (field is null) { result[col.Alias] = new QueryField(DefaultField(col.Alias), collection); continue; }
            if (fieldName.Equals("id", StringComparison.OrdinalIgnoreCase))
            {
                result[col.Alias] = new QueryField(new Field { Name = col.Alias, Type = "relation", MaxSelect = 1, CollectionId = collection.Id }, collection);
                continue;
            }
            var clone = field.Clone();
            clone.Id = "_clone_" + Ids.NewSecret(4);
            clone.Name = col.Alias;
            result[col.Alias] = new QueryField(clone, collection, field);
        }
        return result;
    }

    /// <summary>Trims spaces and semicolons; rejects more than one statement.</summary>
    public static string NormalizeSelect(string query)
    {
        query = query.Trim().Trim(';');
        // PocketBase ignores the tokenizer's error here (an unbalanced query fails later, in the identifiers parser).
        List<string> parts;
        try { parts = new Tokenizer(query, [';']).ScanAll(); }
        catch (ViewException) { parts = []; }
        if (parts.Count > 1) throw new ViewException("multiple statements are not supported");
        return query;
    }

    /// <summary>
    /// PocketBase's CreateViewFields: the fields in the view's column order. The list may be partial when it fails
    /// (for example without an id column), as PocketBase then still validates what it got.
    /// </summary>
    public static List<Field> CreateFields(SqliteConnection conn, SqliteTransaction tx, CollectionStore store, string query, out string? error)
    {
        var result = new List<Field>();
        error = null;
        try
        {
            var suggested = ParseQueryToFields(store, query);
            var hasId = false;
            foreach (var (name, _) in QueryTableInfo(conn, tx, query))
            {
                if (name == "id") hasId = true;
                result.Add(suggested.TryGetValue(name, out var f) ? f.Field : DefaultField(name));
            }
            foreach (var f in result.Where(f => f.Id.Length == 0)) f.Id = f.Type + Field.Crc32(f.Name);
            if (!hasId) throw new ViewException("missing required id column (you can use `(ROW_NUMBER() OVER()) as id` if you don't have one)");
        }
        catch (Exception ex) when (ex is ViewException or SqliteException)
        {
            error = Message(ex);
        }
        return result;
    }

    /// <summary>PocketBase's DryRunView: null when the query is usable, otherwise the reason.</summary>
    public static string? DryRun(SqliteConnection conn, SqliteTransaction tx, CollectionStore store, string query)
    {
        try
        {
            query = NormalizeSelect(query);
            var fields = CreateFields(conn, tx, store, query, out var error);
            if (error is not null) return error;
            for (var i = 0; i < fields.Count; i++)
                if (FieldNameError(fields[i].Name) is { } e)
                    return $"invalid field {Go.Quote(fields[i].Name)} ({i}): name: {e.Raw}."; // ozzo's Errors text
            query = NormalizeId(conn, tx, query);
            var ids = new HashSet<string>(StringComparer.Ordinal);
            using var cmd = Db.Command(conn, tx, "SELECT `id` FROM (SELECT * FROM (" + query + ")) LIMIT 10");
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var id = r.IsDBNull(0) ? "" : Convert.ToString(r.GetValue(0), CultureInfo.InvariantCulture) ?? "";
                if (id.Length == 0) return "the query could return records with empty or invalid ids";
                if (!ids.Add(id)) return "the query could return records with non-unique ids";
            }
            return null;
        }
        catch (Exception ex) when (ex is ViewException or SqliteException)
        {
            return Message(ex);
        }
    }

    /// <summary>
    /// PocketBase's DryRunView for a program: the view's fields and up to <paramref name="sampleSize"/> of its records (of
    /// a temporary view collection). Throws <see cref="ViewException"/> with the reason when the query isn't usable.
    /// </summary>
    internal static (List<Field> Fields, List<Rec> Sample) DryRunSample(SqliteConnection conn, SqliteTransaction tx, CollectionStore store, string query, long sampleSize)
    {
        try
        {
            query = NormalizeSelect(query);
            var fields = CreateFields(conn, tx, store, query, out var error);
            if (error is not null) throw new ViewException(error);
            for (var i = 0; i < fields.Count; i++)
                if (FieldNameError(fields[i].Name) is { } e)
                    throw new ViewException($"invalid field {Go.Quote(fields[i].Name)} ({i}): name: {e.Raw}.");
            try { query = NormalizeId(conn, tx, query); }
            catch (Exception ex) when (ex is ViewException or SqliteException) { throw new ViewException("failed to normalize view query id: " + Message(ex)); }

            var name = "temp_view_" + Ids.NewSecret(5);
            var view = new Collection { Id = "pbc_" + Field.Crc32("view" + name), Name = name, Type = "view", ViewQuery = query, Fields = fields };
            view.Prepare();
            var records = new List<Rec>();
            var ids = new HashSet<string>(StringComparer.Ordinal);
            try
            {
                // a negative limit is no limit, as in dbx
                using var cmd = Db.Command(conn, tx, $"SELECT {view.SelectColumns} FROM (SELECT * FROM ({query})) as {view.Quoted}"
                    + (sampleSize >= 0 ? " LIMIT " + sampleSize.ToString(CultureInfo.InvariantCulture) : ""));
                using var r = cmd.ExecuteReader();
                while (r.Read()) records.Add(Rec.Read(view, r));
            }
            catch (SqliteException ex) { throw new ViewException("failed to retrieve query records: " + SqliteMessage(ex)); }
            foreach (var record in records)
            {
                if (record.Id.Length == 0) throw new ViewException("the query could return records with empty or invalid ids");
                if (!ids.Add(record.Id)) throw new ViewException("the query could return records with non-unique ids");
            }
            return (fields, records);
        }
        catch (SqliteException ex)
        {
            throw new ViewException(SqliteMessage(ex));
        }
    }

    /// <summary>
    /// A field name PocketBase would reject (DefaultFieldNameValidationRule): the API error and ozzo's raw message
    /// (lower-case, without the final period) as it appears inside other error texts.
    /// </summary>
    public static (FieldError Error, string Raw)? FieldNameError(string name)
    {
        if (name.Length == 0) return (("validation_required", "Cannot be blank."), "cannot be blank");
        if (name.Length > 100)
            return (FieldError.With("validation_length_out_of_range", "The length must be between 1 and 100.", "max", 100), "the length must be between 1 and 100");
        if (!FieldNameRegex().IsMatch(name)) return (("validation_match_invalid", "Must be in a valid format."), "must be in a valid format");
        if (name is "null" or "true" or "false" or "_rowid_" or "collectionId" or "collectionName" or "expand")
            return (("validation_not_in_invalid", "Must not be in list."), "must not be in list");
        if (name.Contains("_via_", StringComparison.OrdinalIgnoreCase))
            return (("validation_found_via", "The value cannot contain \"_via_\"."), "The value cannot contain \"_via_\".");
        return null;
    }

    /// <summary>Wraps the query so the id column is TEXT when it isn't already (PocketBase supports string ids only).</summary>
    public static string NormalizeId(SqliteConnection conn, SqliteTransaction tx, string query)
    {
        query = query.Trim().Trim(';');
        if (QueryTableInfo(conn, tx, query).Any(c => c.Name.Equals("id", StringComparison.OrdinalIgnoreCase) && c.Type.Equals("TEXT", StringComparison.OrdinalIgnoreCase)))
            return query;
        var (columns, _) = ParseIdentifiers(query);
        var select = columns.Select(c => c.Alias == "id" ? "CAST(`id` as TEXT) `id`" : Sql.Q(c.Alias));
        return "SELECT " + string.Join(",", select) + " FROM (" + query + ")";
    }

    /// <summary>(Re)creates the SQL view: DROP VIEW IF EXISTS, then CREATE VIEW name AS SELECT * FROM (query).</summary>
    public static void Save(SqliteConnection conn, SqliteTransaction tx, string name, string query)
    {
        Delete(conn, tx, name);
        query = NormalizeSelect(query);
        Exec(conn, tx, "CREATE VIEW " + Sql.Q(name) + " AS SELECT * FROM (" + query + ")");
        TableInfo(conn, tx, name);
    }

    public static void Delete(SqliteConnection conn, SqliteTransaction tx, string name) => Exec(conn, tx, "DROP VIEW IF EXISTS " + Sql.Q(name));

    /// <summary>The columns a query returns, read through a temporary view that is dropped again.</summary>
    private static List<(string Name, string Type)> QueryTableInfo(SqliteConnection conn, SqliteTransaction tx, string query)
    {
        var temp = "_temp_" + Ids.NewSecret(6);
        try
        {
            Save(conn, tx, temp, query);
            return TableInfo(conn, tx, temp);
        }
        finally
        {
            Delete(conn, tx, temp);
        }
    }

    private static List<(string Name, string Type)> TableInfo(SqliteConnection conn, SqliteTransaction tx, string name)
    {
        var list = new List<(string, string)>();
        using (var cmd = Db.Command(conn, tx, "SELECT name, type FROM PRAGMA_TABLE_INFO($t)"))
        {
            cmd.Parameters.AddWithValue("$t", name);
            using var r = cmd.ExecuteReader();
            while (r.Read()) list.Add((r.GetString(0), r.IsDBNull(1) ? "" : r.GetString(1)));
        }
        if (list.Count == 0) throw new ViewException("empty table info probably due to invalid or missing table " + name);
        return list;
    }

    private static void Exec(SqliteConnection conn, SqliteTransaction tx, string sql)
    {
        using var cmd = Db.Command(conn, tx, sql);
        cmd.ExecuteNonQuery();
    }

    private static string Message(Exception ex) => ex is SqliteException se ? SqliteMessage(se) : ex.Message;

    /// <summary>
    /// A SQLite error as PocketBase's driver (modernc.org/sqlite, which turns on extended result codes) words it:
    /// "SQL logic error: no such table: main.x (1)", "constraint failed: UNIQUE constraint failed: t.id (1555)".
    /// </summary>
    public static string SqliteMessage(SqliteException ex)
    {
        var code = ex.SqliteExtendedErrorCode;
        var text = SQLitePCL.raw.sqlite3_errstr(code).utf8_to_string();
        // Microsoft.Data.Sqlite: "SQLite Error 1: 'no such table: main.x'."
        var msg = ex.Message;
        var start = msg.IndexOf(": '", StringComparison.Ordinal);
        if (start >= 0 && msg.EndsWith("'.", StringComparison.Ordinal)) msg = msg[(start + 3)..^2];
        return msg == text ? $"{text} ({code})" : $"{text}: {msg} ({code})";
    }

    // ---- files served through a view ----

    /// <summary>
    /// PocketBase's FindRecordByViewFile: the source collection and field behind a view's file field (following views
    /// of views up to 5 levels), so /api/files/{view}/{id}/{name} can find the stored file.
    /// </summary>
    public static (Collection Collection, Field Field)? FileSource(CollectionStore store, Collection view, string fieldName)
    {
        try { return FindFileSource(store, view, fieldName); }
        catch (ViewException) { return null; }
    }

    /// <summary><see cref="FileSource"/> with PocketBase's errors (<see cref="ViewException"/>).</summary>
    internal static (Collection Collection, Field Field) FindFileSource(CollectionStore store, Collection view, string fieldName)
    {
        if (!view.IsView) throw new ViewException("not a view collection");
        for (var level = 1; level <= 5; level++)
        {
            var item = ParseQueryToFields(store, view.ViewQuery).Values
                .FirstOrDefault(x => x.Collection is not null && x.Original is not null && x.Field.Name == fieldName)
                ?? throw new ViewException("no query file field found");
            if (!item.Collection!.IsView) return (item.Collection, item.Original!);
            view = item.Collection;
            fieldName = item.Original!.Name;
        }
        throw new ViewException("reached the max recursion level of view collection file field queries");
    }
}
