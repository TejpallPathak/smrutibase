using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Data.Sqlite;
using SmrutiBase.MimeTypes;

namespace SmrutiBase;

/// <summary>One row of a collection; values are in <see cref="Collection.Columns"/> order.</summary>
public sealed partial class Rec : IModel
{
    internal Rec(Collection collection, object?[] values) => (Collection, Values) = (collection, values);

    public Collection Collection { get; }
    internal object?[] Values { get; }

    // The values as loaded (PocketBase's originalData), copied on the first change; null while Values still holds them.
    private object?[]? _original;
    // The values as last written by the model layer; null until then (the original values are the stored ones).
    private object?[]? _saved;

    public string Id => Collection.ColumnIndex.TryGetValue("id", out var i) ? (string)Values[i]! : "";

    /// <summary>True until the record is first written (PocketBase's <c>IsNew()</c>): <see cref="New"/> makes one.</summary>
    public bool IsNew { get; private set; }

    public void MarkAsNew() => IsNew = true;

    public void MarkAsNotNew() => IsNew = false;

    string IModel.TableName => Collection.Name;

    string IModel.PK => Id;

    /// <summary>The collection's name and id: the tags a record hook can be bound to.</summary>
    public IReadOnlyList<string> HookTags => Collection.HookTags;

    /// <summary>Related records loaded by ?expand= (a Rec or a List&lt;Rec&gt; per relation field); null when not requested.</summary>
    public Dictionary<string, object>? Expand { get; set; }

    /// <summary>Show the email whatever emailVisibility says (PocketBase's IgnoreEmailVisibility, set for records the caller manages).</summary>
    internal bool ShowEmail { get; set; }

    // PocketBase's customVisibility, ignoreEmailVisibility (as set by a hook handler), exportCustomData and the record's
    // unknown keys. All unset by default, so writing a record checks only that they are null.
    internal Dictionary<string, bool>? Visibility;
    internal bool? EmailVisibilityOverride;
    internal bool ExportCustomData;
    internal Dictionary<string, object?>? Custom;

    /// <summary>A field's stored value (numbers as double or long, bools as 0 or 1, lists and JSON as JSON text), or the
    /// value of a key that isn't a field (custom data). The public <see cref="Get"/> gives PocketBase's typed values.</summary>
    internal object? RawGet(string name) =>
        Collection.ColumnIndex.TryGetValue(name, out var i) ? Values[i] : Custom is not null && Custom.TryGetValue(name, out var v) ? v : null;

    /// <summary>Sets a field's stored value as is (see <see cref="RawGet"/>); any other key is kept as custom data. The public
    /// <see cref="Set"/> runs PocketBase's field setters.</summary>
    internal void RawSet(string name, object? value)
    {
        if (!Collection.ColumnIndex.TryGetValue(name, out var i))
        {
            (Custom ??= new(StringComparer.Ordinal))[name] = value;
            return;
        }
        _original ??= (object?[])Values.Clone();
        _raw?.Remove(name);
        Values[i] = value;
        MarkSet(i);
    }

    /// <summary>
    /// PocketBase's MergeExpand: merges expand data into this record's, recursively. A key in both whose values are
    /// records is merged record by record (by id), and becomes a list if either side was one; otherwise the new value
    /// is taken.
    /// </summary>
    public void MergeExpand(Dictionary<string, object>? expand)
    {
        if (expand is null || expand.Count == 0) return;
        if (Expand is null)
        {
            Expand = new(expand, StringComparer.Ordinal);
            return;
        }
        foreach (var (key, value) in expand)
        {
            if (!Expand.TryGetValue(key, out var old))
            {
                Expand[key] = value;
                continue;
            }
            List<Rec> olds;
            bool wasOldList;
            switch (old)
            {
                case Rec r: olds = [r]; wasOldList = false; break;
                case List<Rec> l: olds = [.. l]; wasOldList = true; break;
                default: Expand[key] = value; continue;
            }
            List<Rec> news;
            bool wasNewList;
            switch (value)
            {
                case Rec r: news = [r]; wasNewList = false; break;
                case List<Rec> l: news = l; wasNewList = true; break;
                default: continue;
            }
            var oldById = new Dictionary<string, Rec>(StringComparer.Ordinal);
            foreach (var o in olds) oldById[o.Id] = o;
            foreach (var n in news)
            {
                if (oldById.TryGetValue(n.Id, out var o)) o.MergeExpand(n.Expand);
                else olds.Add(n);
            }
            Expand[key] = wasOldList || wasNewList || olds.Count == 0 ? olds : olds[0];
        }
    }

    /// <summary>Hides fields (or custom keys, "collectionId", "collectionName", "expand") from this record's JSON (PocketBase's <c>Hide</c>).</summary>
    public Rec Hide(params string[] names)
    {
        foreach (var name in names) (Visibility ??= new(StringComparer.Ordinal))[name] = false;
        return this;
    }

    /// <summary>Shows fields in this record's JSON, even fields the collection marks as hidden (PocketBase's <c>Unhide</c>).</summary>
    public Rec Unhide(params string[] names)
    {
        foreach (var name in names) (Visibility ??= new(StringComparer.Ordinal))[name] = true;
        return this;
    }

    /// <summary>Whether the JSON includes the custom data: the keys set with <see cref="Set"/> that aren't fields (PocketBase's <c>WithCustomData</c>).</summary>
    public Rec WithCustomData(bool state)
    {
        ExportCustomData = state;
        return this;
    }

    /// <summary>Shows an auth record's email whatever its emailVisibility says, or (false) only when emailVisibility allows it (PocketBase's <c>IgnoreEmailVisibility</c>).</summary>
    public Rec IgnoreEmailVisibility(bool state)
    {
        EmailVisibilityOverride = state;
        return this;
    }

    /// <summary>A copy of the keys that aren't fields (PocketBase's <c>CustomData</c>; keys starting with "@pbInternal" are left out).</summary>
    public Dictionary<string, object?> CustomData()
    {
        var result = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (Custom is not null)
            foreach (var (key, value) in Custom)
                if (!key.StartsWith("@pbInternal", StringComparison.Ordinal)) result[key] = value;
        return result;
    }

    /// <summary>A copy, with the same original values, flags and custom data (PocketBase's <c>Clone()</c>).</summary>
    public Rec Clone()
    {
        _original ??= (object?[])Values.Clone(); // shared from now on: neither copy changes it
        return new Rec(Collection, (object?[])Values.Clone())
        {
            IsNew = IsNew, _original = _original, _saved = _saved, _onlyChanged = _onlyChanged, ExportCustomData = ExportCustomData, EmailVisibilityOverride = EmailVisibilityOverride,
            Visibility = Visibility is null ? null : new(Visibility, StringComparer.Ordinal),
            Custom = Custom is null ? null : new(Custom, StringComparer.Ordinal),
        }.WithChangesOf(this);
    }

    /// <summary>A copy with only the fields' current values: no custom data, flags or expand (PocketBase's <c>Fresh()</c>).</summary>
    public Rec Fresh()
    {
        var fresh = Original();
        fresh._original = (object?[])fresh.Values.Clone();
        Array.Copy(Values, fresh.Values, Values.Length);
        return fresh.WithChangesOf(this);
    }

    /// <summary>
    /// The record as it was loaded, or as it was made for a new one (PocketBase's <c>Original()</c>; like there, a save
    /// doesn't change it). Its <see cref="IsNew"/> is true when the original had no id.
    /// </summary>
    public Rec Original()
    {
        var values = (object?[])(_original ?? Values).Clone();
        var original = new Rec(Collection, values);
        original.IsNew = original.Id is not { Length: > 0 };
        return original;
    }

    /// <summary>
    /// Makes a save write only the fields that differ from <see cref="Original"/> (PocketBase's
    /// <c>IgnoreUnchangedFields</c>), so a change someone else saved to another field meanwhile stays. A record that was
    /// read from its table doesn't need it: a save writes only the fields that were set.
    /// </summary>
    public Rec IgnoreUnchangedFields(bool state)
    {
        _onlyChanged = state;
        return this;
    }

    private bool _onlyChanged;

    // The columns a save writes. For a record read from its table those that were set since (RecordChanges.cs); for any
    // other every one, as PocketBase does. With IgnoreUnchangedFields only those of them that differ from the original.
    // The id, which can't change, is written with every column (as in PocketBase's DBExport) or when there is nothing else.
    internal List<int> ColumnsToSave()
    {
        var before = _onlyChanged && !IsNew ? _original ?? Values : null;
        var id = Collection.ColumnIndex["id"];
        var columns = new List<int>(Values.Length);
        for (var i = 0; i < Values.Length; i++)
            if (i == id ? !_tracked : IsSet(i) && (before is null || !Equals(before[i], Values[i]))) columns.Add(i);
        if (columns.Count == 0) columns.Add(id);
        return columns;
    }

    /// <summary>A field's original value (see <see cref="Original"/>).</summary>
    internal object? OriginalValue(string name) =>
        Collection.ColumnIndex.TryGetValue(name, out var i) ? (_original ?? Values)[i] : null;

    internal const string TokenKeyChangedKey = "tokenKeyChanged";

    /// <summary>
    /// Whether an auth record got a new tokenKey since it was read, as with a new password or email. Its JSON says so with
    /// "tokenKeyChanged": true, and the SDK then forgets the sign-in, whose token no longer works.
    /// </summary>
    internal bool TokenKeyChanged =>
        _original is { } before && !IsNew && Collection.IsAuth && Collection.ColumnIndex.TryGetValue("tokenKey", out var i)
        && before[i] is string { Length: > 0 } old && !old.Equals(Values[i]);

    /// <summary>A field's value as last stored: after a save, what was written; before, the loaded value. PocketBase
    /// reads these back from the database where it needs them (old file names, the tokenKey check).</summary>
    internal object? StoredValue(string name) =>
        Collection.ColumnIndex.TryGetValue(name, out var i) ? (_saved ?? _original ?? Values)[i] : null;

    /// <summary>PocketBase's LastSavedPK(): the id the record was last read or saved with, empty for a new one.</summary>
    internal string LastSavedPK => IsNew ? "" : StoredValue("id") is string { Length: > 0 } id ? id : Id;

    /// <summary>Called by the model layer after a successful write.</summary>
    internal void MarkSaved()
    {
        _saved = (object?[])Values.Clone();
        FileChanges = null; // the value now holds the stored names
        ValueErrors = null;
        TrackChanges(); // the values are the row's now
    }

    // ---- Unsaved state, kept until the next successful save (PocketBase keeps it in the record's raw values) ----

    /// <summary>Plain passwords set for password fields: checked by validation, hashed just before the write
    /// (PocketBase's PasswordFieldValue.Plain).</summary>
    internal Dictionary<string, string>? PlainPasswords { get; set; }

    /// <summary>New values of file fields that hold uploads: each item is a kept file name or a <see cref="PendingFile"/>.</summary>
    internal Dictionary<string, List<object>>? FileChanges { get; set; }

    /// <summary>Values that couldn't be set (for example an object for a bool field), reported by validation.</summary>
    internal Dictionary<string, FieldError>? ValueErrors { get; set; }

    /// <summary>Files uploaded by the last write, removed again if its transaction rolls back.</summary>
    internal List<string>? UploadedFiles { get; set; }

    /// <summary>Replaced files, deleted once the write is committed.</summary>
    internal List<string>? FilesToDelete { get; set; }

    /// <summary>The realtime delete event, worked out while the row still exists and sent after the delete.</summary>
    internal Action? PendingDeleteEvent { get; set; }

    /// <summary>Sets a password field from plain text (PocketBase's PasswordField setter): validation checks the text,
    /// and the hash is made just before the write. An empty text leaves the field as it is (Set empties it).</summary>
    internal void SetPassword(string field, string plain)
    {
        if (Collection.GetField(field) is not { Type: "password" }) return;
        (PlainPasswords ??= new(StringComparer.Ordinal))[field] = plain;
    }

    internal static Rec Read(Collection c, SqliteDataReader r)
    {
        var values = new object?[c.Columns.Length];
        if (!c.IsView)
        {
            for (var i = 0; i < values.Length; i++) values[i] = r.IsDBNull(i) ? null : StoredValues.Of(c.Columns[i], r.GetValue(i));
            var rec = new Rec(c, values);
            rec.TrackChanges();
            return rec;
        }
        // `view`.*: each field from the column of its name (a field without one keeps its zero value)
        var inOrder = r.FieldCount == values.Length;
        for (var i = 0; inOrder && i < values.Length; i++) inOrder = r.GetName(i) == c.Columns[i].Name;
        for (var i = 0; i < values.Length; i++)
        {
            var at = inOrder ? i : Ordinal(r, c.Columns[i].Name);
            values[i] = ViewValue(c.Columns[i], at < 0 || r.IsDBNull(at) ? null : r.GetValue(at));
        }
        return new Rec(c, values);
    }

    /// <summary>
    /// A record from the columns a script's query read (PocketBase's <c>newRecordFromNullStringMap</c>): each field from
    /// the column of its name, read as a nullable string and loaded by the field; a field without a column is empty.
    /// </summary>
    internal static Rec FromNullStrings(Collection c, IReadOnlyDictionary<string, string?> data)
    {
        var values = new object?[c.Columns.Length];
        for (var i = 0; i < values.Length; i++)
            values[i] = ViewValue(c.Columns[i], data.TryGetValue(c.Columns[i].Name, out var s) ? s : null);
        return new Rec(c, values);
    }

    private static int Ordinal(SqliteDataReader r, string name)
    {
        for (var i = 0; i < r.FieldCount; i++)
            if (r.GetName(i) == name) return i;
        return -1;
    }

    // A view's column, or one of a script's query: as a stored one, but the value has to be there, for a view has no defaults.
    private static object? ViewValue(Field f, object? raw) => StoredValues.Of(f, raw) ?? EmptyValue(f);

    /// <summary>
    /// PocketBase's JSONField.PrepareValue for a string: null/true/false, numbers, quoted strings, arrays and objects
    /// that are valid JSON stay as they are; any other text (the empty string too) is quoted with Go's strconv.Quote. That writes a
    /// control character as \x07, which no JSON has: the check of the field then refuses the text, as PocketBase's does.
    /// </summary>
    internal static string? JsonFieldValue(string? s)
    {
        if (s is null) return null;
        if (s.Length == 0) return "\"\"";
        if (s is "null" or "true" or "false") return s;
        if ((char.IsAsciiDigit(s[0]) || s[0] is '-' or '"' or '[' or '{') && IsValidJson(s)) return s;
        return GoJsonV1.QuoteBytes(System.Text.Encoding.UTF8.GetBytes(s));
    }

    internal static bool IsValidJson(string s)
    {
        try
        {
            var reader = new Utf8JsonReader(System.Text.Encoding.UTF8.GetBytes(s), new JsonReaderOptions { MaxDepth = Json.MaxDepth });
            while (reader.Read()) { }
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public static Rec New(Collection c)
    {
        var values = new object?[c.Columns.Length];
        for (var i = 0; i < values.Length; i++) values[i] = EmptyValue(c.Columns[i]);
        return new Rec(c, values) { IsNew = true };
    }

    private static object? EmptyValue(Field f) => f.Type switch
    {
        "number" => 0d,
        "bool" => 0L,
        "json" => null,
        "geoPoint" => GeoPoint.ZeroText,
        _ when f.IsMulti => "[]",
        _ => "",
    };

    internal IEnumerable<string> FileNames()
    {
        foreach (var f in Collection.Columns.Where(f => f.Type == "file"))
            foreach (var n in ListValue(RawGet(f.Name), f.IsMulti)) yield return n;
    }

    internal static List<string> ListValue(object? v, bool multi)
    {
        if (v is not string s || s.Length == 0) return [];
        if (!multi) return [s];
        using var doc = Json.Parse(s);
        return [.. doc.RootElement.EnumerateArray().Select(x => x.GetString() ?? "")];
    }
}

/// <summary>An upload waiting in a file field's new value: the file (with the stored name it gets) and its detected type.</summary>
internal sealed record PendingFile(FileUpload File, MimeType? Type)
{
    public string Name => File.Name;
}

internal sealed class RecordStore(Db db)
{
    public Rec? FindById(Collection c, string id)
    {
        using var lease = db.Read();
        return Selecting(lease.Connection, null, c, columns =>
        {
            using var cmd = Db.Command(lease.Connection, null, $"SELECT {columns} FROM {c.Quoted} WHERE {c.Quoted}.`id` = $id LIMIT 1");
            cmd.Parameters.AddWithValue("$id", id);
            using var r = cmd.ExecuteReader();
            return r.Read() ? Rec.Read(c, r) : null;
        });
    }

    /// <summary>
    /// Runs a SELECT of the collection's columns. A field can be removed or renamed after the request took the collection
    /// from the cache: then its column is gone, and the field is read as empty, as in PocketBase, which selects
    /// <c>table.*</c>. An unknown column anywhere else in the statement stays an error.
    /// </summary>
    private static T Selecting<T>(SqliteConnection conn, SqliteTransaction? tx, Collection c, Func<string, T> run)
    {
        try { return run(c.SelectColumns); }
        catch (SqliteException ex) when (ex.SqliteErrorCode == 1 && !c.IsView && ex.Message.Contains("no such column", StringComparison.Ordinal))
        {
            var there = new HashSet<string>(StringComparer.Ordinal);
            using (var cmd = Db.Command(conn, tx, "SELECT name FROM pragma_table_info($table)"))
            {
                cmd.Parameters.AddWithValue("$table", c.Name);
                using var r = cmd.ExecuteReader();
                while (r.Read()) there.Add(r.GetString(0));
            }
            if (there.Count == 0 || c.Columns.All(f => there.Contains(f.Name))) throw;
            return run(string.Join(", ", c.Columns.Select(f => there.Contains(f.Name) ? c.Quoted + "." + Collection.Q(f.Name) : "NULL AS " + Collection.Q(f.Name))));
        }
    }

    /// <summary>The first record whose <paramref name="field"/> equals <paramref name="value"/> (case-insensitively with <paramref name="nocase"/>).</summary>
    public Rec? FindByField(Collection c, string field, object value, bool nocase = false)
    {
        using var lease = db.Read();
        return Selecting(lease.Connection, null, c, columns =>
        {
            using var cmd = Db.Command(lease.Connection, null,
                $"SELECT {columns} FROM {c.Quoted} WHERE {c.Quoted}.{Collection.Q(field)} = $v{(nocase ? " COLLATE NOCASE" : "")} LIMIT 1");
            cmd.Parameters.AddWithValue("$v", value);
            using var r = cmd.ExecuteReader();
            return r.Read() ? Rec.Read(c, r) : null;
        });
    }

    /// <summary>SELECT [DISTINCT] columns FROM table LEFT JOIN ... WHERE ... ORDER BY ... (joins come from relation paths in filters and rules).</summary>
    public List<Rec> Query(Collection c, SqlQuery q, int limit, long offset)
    {
        using var lease = db.Read();
        return Selecting(lease.Connection, null, c, columns =>
        {
            using var cmd = Db.Command(lease.Connection, null,
                "SELECT " + (q.Distinct ? "DISTINCT " : "") + columns + " FROM " + c.Quoted + q.JoinSql + q.WhereSql + q.OrderSql +
                " LIMIT $limit OFFSET $offset");
            q.P.Apply(cmd);
            cmd.Parameters.AddWithValue("$limit", limit);
            cmd.Parameters.AddWithValue("$offset", offset);
            using var r = cmd.ExecuteReader();
            var list = new List<Rec>(limit > 0 ? Math.Min(limit, 64) : 16);
            while (r.Read()) list.Add(Rec.Read(c, r));
            return list;
        });
    }

    /// <summary>The ids of the rows matching <paramref name="q"/> (its joins and conditions).</summary>
    public HashSet<string> QueryIds(Collection c, SqlQuery q)
    {
        using var lease = db.Read();
        using var cmd = Db.Command(lease.Connection, null, "SELECT " + Sql.Col(c.Name, "id") + " FROM " + c.Quoted + q.JoinSql + q.WhereSql);
        q.P.Apply(cmd);
        using var r = cmd.ExecuteReader();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        while (r.Read()) ids.Add(r.GetString(0));
        return ids;
    }

    /// <summary>Counts distinct rows (by rowid, or id for views) as PocketBase does; a plain COUNT(*) when nothing is joined.</summary>
    public long Count(Collection c, SqlQuery q)
    {
        using var lease = db.Read();
        // a view's ids can come more than once: PocketBase looks only at its first ten records when it is saved
        var count = c.IsView ? $"COUNT(DISTINCT {c.Quoted}.`id`)" : q.Joins.Count == 0 ? "COUNT(*)" : $"COUNT(DISTINCT {c.Quoted}.`_rowid_`)";
        using var cmd = Db.Command(lease.Connection, null, "SELECT " + count + " FROM " + c.Quoted + q.JoinSql + q.WhereSql);
        q.P.Apply(cmd);
        return (long)cmd.ExecuteScalar()!;
    }

    public bool Exists(string sql, SqlParams p)
    {
        using var lease = db.Read();
        using var cmd = Db.Command(lease.Connection, null, sql);
        p.Apply(cmd);
        return cmd.ExecuteScalar() is not null;
    }

    /// <summary>
    /// Checks a rule against an in-memory record (as PocketBase does for create rules):
    /// WITH `notes__sb_new` AS (SELECT $p0 AS `id`, ...) SELECT 1 FROM `notes__sb_new` LEFT JOIN ... WHERE (rule).
    /// Throws <see cref="FilterException"/> when the rule can't be built.
    /// </summary>
    public bool MatchesRule(Rec rec, string rule, RequestInfo info, CollectionStore store)
    {
        var c = rec.Collection;
        var q = new SqlQuery();
        var dummy = Go.Columnify(c.Name) + "__sb_new";
        // Like PocketBase, "verified" is unset so a manage or create rule can't rely on a value the caller chose.
        var cols = string.Join(", ", c.Columns.Select((f, i) =>
            q.P.Add(c.IsAuth && f.Name == "verified" ? false : f.Type == "password" && rule.Contains(f.Name, StringComparison.Ordinal) ? rec.PasswordHash(f) : rec.Values[i]) + " AS " + Collection.Q(f.Name)));
        var resolver = new RecordResolver(store, c, info, allowHidden: true, q.P, dummyTable: dummy);
        q.Wheres.Add(FilterBuilder.BuildExpr(rule, resolver));
        resolver.UpdateQuery(q);
        return Exists($"WITH {Sql.Q(dummy)} AS (SELECT {cols}) SELECT 1 FROM {Sql.Q(dummy)}{q.JoinSql}{q.WhereSql} LIMIT 1", q.P);
    }

    /// <summary>
    /// PocketBase's CanAccessRecord: does the stored row with this id pass the rule (or a client's filter, with
    /// allowHidden false)? Throws <see cref="FilterException"/> when the expression can't be built.
    /// </summary>
    public bool CanAccess(Rec rec, string expr, RequestInfo info, CollectionStore store, bool allowHidden = true)
    {
        var c = rec.Collection;
        var q = new SqlQuery();
        q.Wheres.Add(Sql.Col(c.Name, "id") + " = " + q.P.Add(rec.Id));
        if (expr.Length > 0)
        {
            var resolver = new RecordResolver(store, c, info, allowHidden, q.P);
            q.Wheres.Add(FilterBuilder.BuildExpr(expr, resolver));
            resolver.UpdateQuery(q);
        }
        return Exists($"SELECT 1 FROM {c.Quoted}{q.JoinSql}{q.WhereSql} LIMIT 1", q.P);
    }

    /// <summary>The record of <paramref name="c"/> whose file field <paramref name="f"/> holds <paramref name="filename"/> (files served through a view).</summary>
    public Rec? FindByFile(Collection c, Field f, string filename)
    {
        using var lease = db.Read();
        var col = c.Quoted + "." + Collection.Q(f.Name);
        return Selecting(lease.Connection, null, c, columns =>
        {
            var sql = f.IsMulti
                ? $"SELECT {columns} FROM {c.Quoted} INNER JOIN json_each(CASE WHEN json_valid({col}) THEN {col} ELSE json_array({col}) END) `_je_file` WHERE `_je_file`.`value` = $f LIMIT 1"
                : $"SELECT {columns} FROM {c.Quoted} WHERE {col} = $f LIMIT 1";
            using var cmd = Db.Command(lease.Connection, null, sql);
            cmd.Parameters.AddWithValue("$f", filename);
            using var r = cmd.ExecuteReader();
            return r.Read() ? Rec.Read(c, r) : null;
        });
    }

    /// <summary>Whether a record of <paramref name="c"/> has the id <paramref name="id"/> in any letter case (TextField's primary key check).</summary>
    internal bool IdExistsIgnoringCase(Collection c, string id)
    {
        using var lease = db.Read();
        using var cmd = Db.Command(lease.Connection, null, $"SELECT (1) FROM {c.Quoted} WHERE `id` = $id COLLATE NOCASE LIMIT 1");
        cmd.Parameters.AddWithValue("$id", id);
        return cmd.ExecuteScalar() is not null;
    }

    public long CountIds(Collection target, IReadOnlyList<string> ids)
    {
        if (ids.Count == 0) return 0;
        var p = new SqlParams();
        var list = string.Join(", ", ids.Select(id => p.Add(id)));
        using var lease = db.Read();
        using var cmd = Db.Command(lease.Connection, null, $"SELECT COUNT(*) FROM {target.Quoted} WHERE `id` IN ({list})");
        p.Apply(cmd);
        return (long)cmd.ExecuteScalar()!;
    }

    /// <summary>The INSERT at the end of a create (the model layer's execute step).</summary>
    internal async Task InsertAsync(Rec rec)
    {
        // only a program that changes the id after the checks gets here without one
        if (rec.Id.Length == 0) throw new InvalidOperationException("empty primary key is not allowed when using the DBExporter interface");
        // the text is made before the writer is held
        var c = rec.Collection;
        var p = new SqlParams();
        var names = string.Join(", ", c.Columns.Select(f => Collection.Q(f.Name)));
        var values = string.Join(", ", rec.Values.Select(v => p.Add(v)));
        var sql = $"INSERT INTO {c.Quoted} ({names}) VALUES ({values})";
        await db.WriteSmallAsync((conn, tx) =>
        {
            using var cmd = Db.Command(conn, tx, sql);
            p.Apply(cmd);
            return cmd.ExecuteNonQuery();
        });
        rec.MarkSaved();
        ForgetOnRollback(rec);
    }

    /// <summary>
    /// The UPDATE at the end of an update, by the id it was stored with (PocketBase doesn't allow changing it). Of a
    /// record read from its table it writes the fields that were set, if the row still holds what the record started
    /// from. If it doesn't (another update ran meanwhile), the record takes the row's values for the other fields,
    /// modifiers ("count+") are applied again to the row's value, which is checked again with
    /// <paramref name="validate"/>, and then it is written, all while the writer is held.
    /// With <paramref name="recheck"/> (the program has checks of its own, which can't run while the writer is held)
    /// nothing is written then and false comes back: check the record and call this again.
    /// </summary>
    internal async Task<bool> UpdateAsync(Rec rec, bool validate, bool recheck)
    {
        var c = rec.Collection;
        var storedId = rec.StoredValue("id") as string ?? "";
        if (rec.Id != storedId) throw new InvalidOperationException("primary key change is not allowed");
        var (sql, p) = UpdateSql(rec, storedId, rec.StartedFrom(recheck));
        var written = await db.WriteSmallAsync((conn, tx) =>
        {
            using (var cmd = Db.Command(conn, tx, sql))
            {
                p.Apply(cmd);
                if (cmd.ExecuteNonQuery() > 0) return true;
            }
            if (!rec.IsTracked || Current(conn, tx, c, storedId) is not { } row) return true; // deleted meanwhile: no error, as in PocketBase
            // The same row: it holds something that SQLite doesn't find equal to what was read (a text that isn't UTF-8).
            var moved = rec.IsOtherRow(row);
            rec.Rebase(row);
            if (recheck && moved) return false;
            if (validate && RecordValidation.ValidateAgain(rec) is { Count: > 0 } errors) throw new ValidationException(errors);
            var (again, values) = UpdateSql(rec, storedId, []);
            using var second = Db.Command(conn, tx, again);
            values.Apply(second);
            second.ExecuteNonQuery();
            return true;
        });
        if (!written) return false;
        rec.KeepReplacedFiles();
        rec.MarkSaved();
        ForgetOnRollback(rec);
        return true;
    }

    private static (string Sql, SqlParams P) UpdateSql(Rec rec, string id, List<(int Column, object? Value)> startedFrom)
    {
        var c = rec.Collection;
        var p = new SqlParams();
        var sql = new StringBuilder("UPDATE ").Append(c.Quoted);
        var separator = " SET ";
        foreach (var i in rec.ColumnsToSave())
        {
            sql.Append(separator).Append(Collection.Q(c.Columns[i].Name)).Append(" = ").Append(p.Add(rec.Values[i]));
            separator = ", ";
        }
        sql.Append(" WHERE `id` = ").Append(p.Add(id));
        foreach (var (i, value) in startedFrom) sql.Append(" AND ").Append(Collection.Q(c.Columns[i].Name)).Append(" IS ").Append(p.Add(value));
        return (sql.ToString(), p);
    }

    // The row's values now, read on the writer.
    private static object?[]? Current(SqliteConnection conn, SqliteTransaction tx, Collection c, string id)
    {
        return Selecting(conn, tx, c, columns =>
        {
            using var cmd = Db.Command(conn, tx, $"SELECT {columns} FROM {c.Quoted} WHERE {c.Quoted}.`id` = $id LIMIT 1");
            cmd.Parameters.AddWithValue("$id", id);
            using var r = cmd.ExecuteReader();
            return r.Read() ? Rec.Read(c, r).Values : null;
        });
    }

    // In a transaction that is rolled back the row never got these values: the next save writes every field, as
    // PocketBase's does.
    private void ForgetOnRollback(Rec rec)
    {
        if (db.InTransaction) db.OnRollback(() => { rec.StopTracking(); return Task.CompletedTask; });
    }

    /// <summary>The DELETE at the end of a delete.</summary>
    internal Task DeleteAsync(Rec rec) => db.WriteSmallAsync((conn, tx) =>
    {
        using var cmd = Db.Command(conn, tx, $"DELETE FROM {rec.Collection.Quoted} WHERE `id` = $id");
        cmd.Parameters.AddWithValue("$id", rec.StoredValue("id") ?? rec.Id);
        return cmd.ExecuteNonQuery();
    });

    /// <summary>
    /// PocketBase's validators.NormalizeUniqueIndexError: a failed UNIQUE index gives every one of its columns that is a
    /// field "Value must be unique."; SQLite names them in its message: "UNIQUE constraint failed: table.a, table.b".
    /// Returns null for any other error.
    /// </summary>
    internal static ValidationException? UniqueError(Collection c, DbQueryException ex)
    {
        if (ex.InnerException is not SqliteException { SqliteErrorCode: 19 } error || !error.Message.Contains("UNIQUE constraint failed", StringComparison.Ordinal)) return null;
        var at = error.Message.IndexOf("failed: ", StringComparison.Ordinal);
        var columns = at < 0 ? new List<string>() : error.Message[(at + 8)..].TrimEnd('\'', '.').Split(", ")
            .Select(x => x[(x.LastIndexOf('.') + 1)..].Trim())
            .Where(name => c.GetField(name) is not null).ToList();
        if (columns.Count == 0) return null;
        return new ValidationException(columns.ToDictionary(name => name, _ => (FieldError)("validation_not_unique", "Value must be unique.")));
    }
}

/// <summary>Writes records exactly as PocketBase does: alphabetical keys, hidden fields removed, optional expand and ?fields= picking.</summary>
internal static class RecordJson
{
    // How deep the records being written on this thread are inside each other (in "expand" or custom data): each takes
    // stack, and a record that a hook put into itself, directly or through others, has no end.
    [ThreadStatic] private static int t_inside;

    private static void Enter()
    {
        if (t_inside >= 200) throw new NotSupportedException("json: cannot marshal from Go core.Record: exceeded max depth");
        t_inside++;
    }

    public static void Write(Utf8JsonWriter w, Rec rec, AuthInfo? viewer, Picker? picker = null)
    {
        if (rec.Visibility is not null || rec.EmailVisibilityOverride is not null || rec.ExportCustomData || rec.TokenKeyChanged)
        {
            Enter();
            try { WriteCustomized(w, rec, viewer, picker); }
            finally { t_inside--; }
            return;
        }
        var c = rec.Collection;
        rec.RefuseBrokenJson();
        var superuser = viewer?.IsSuperuser == true;
        var expand = rec.Expand is null ? default : picker?.For("expand") ?? Picker.Pick.Whole;
        var expandPending = expand.Keep;
        w.WriteStartObject();
        foreach (var key in c.OutputKeys)
        {
            if (expandPending && string.CompareOrdinal(key, "expand") > 0) { WriteExpand(w, rec, viewer, expand.Fields); expandPending = false; }
            var pick = picker?.For(key) ?? Picker.Pick.Whole;
            if (!pick.Keep) continue;
            if (key == "collectionId") { WriteString(w, key, c.Id, pick); continue; }
            if (key == "collectionName") { WriteString(w, key, c.Name, pick); continue; }
            var i = c.ColumnIndex[key];
            var f = c.Columns[i];
            if (f.Hidden && !superuser) continue;
            if (c.IsAuth && key == "email" && !superuser && !rec.ShowEmail && !IsSame(viewer, rec) &&
                !Equals(rec.RawGet("emailVisibility"), 1L))
                continue;
            WriteValue(w, key, f, rec.Values[i], pick, picker is not null);
        }
        if (expandPending) WriteExpand(w, rec, viewer, expand.Fields);
        w.WriteEndObject();
    }

    private static void WriteString(Utf8JsonWriter w, string key, string value, Picker.Pick pick) =>
        w.WriteString(key, pick.Modifier is { } excerpt ? excerpt.Apply(value) : value);

    /// <summary>
    /// A field's value with what ?fields= says about it. A modifier or a path under the field works on the value as the
    /// answer shows it, never on the stored one: a password field reads as "" whatever is asked.
    /// </summary>
    // With ?fields=, PocketBase reads the whole answer again before it picks, so the numbers in a json field are float64 there.
    private static void WriteValue(Utf8JsonWriter w, string key, Field f, object? v, Picker.Pick pick, bool picked)
    {
        if (picked && pick.IsWhole && f.Type == "json" && v is string { Length: > 1 }) WritePicked(w, key, pick, x => WriteValue(x, key, f, v));
        else if (pick.IsWhole) WriteValue(w, key, f, v);
        else if (f.Type is "text" or "editor" && v is string text) WriteString(w, key, text, pick);
        else WritePicked(w, key, pick, x => WriteValue(x, key, f, v));
    }

    // The value as JSON, then picked from.
    private static void WritePicked(Utf8JsonWriter w, string key, Picker.Pick pick, Action<Utf8JsonWriter> write)
    {
        var json = Json.WriteBytes(x =>
        {
            x.WriteStartObject();
            write(x);
            x.WriteEndObject();
        });
        var reader = new Utf8JsonReader(json); // {"key":value}
        for (var i = 0; i < 3; i++) reader.Read();
        w.WritePropertyName(key);
        Picker.WriteValue(w, json.AsSpan()[(int)reader.TokenStartIndex..^1], pick);
    }

    /// <summary>
    /// PocketBase's PublicExport for a record a hook changed: <see cref="Rec.Hide"/>/<see cref="Rec.Unhide"/> decide over
    /// the collection's hidden flags, custom data is included with <see cref="Rec.WithCustomData"/>, and
    /// <see cref="Rec.IgnoreEmailVisibility"/> over the email rules. Keys in sorted order, as Go writes the map.
    /// </summary>
    private static void WriteCustomized(Utf8JsonWriter w, Rec rec, AuthInfo? viewer, Picker? picker)
    {
        var c = rec.Collection;
        var superuser = viewer?.IsSuperuser == true;
        var vis = rec.Visibility;
        var keys = new List<string>(c.OutputKeys);
        if (rec.Expand is not null) keys.Add("expand");
        var newTokenKey = rec.TokenKeyChanged;
        if (newTokenKey && !keys.Contains(Rec.TokenKeyChangedKey)) keys.Add(Rec.TokenKeyChangedKey);
        if (rec.ExportCustomData)
            foreach (var key in rec.CustomData().Keys)
                if (!c.ColumnIndex.ContainsKey(key) && key is not ("collectionId" or "collectionName" or "expand") && !(newTokenKey && key == Rec.TokenKeyChangedKey)) keys.Add(key);
        keys.Sort(StringComparer.Ordinal);

        rec.RefuseBrokenJson();
        w.WriteStartObject();
        foreach (var key in keys)
        {
            var pick = picker?.For(key) ?? Picker.Pick.Whole;
            if (!pick.Keep) continue;
            bool? custom = vis is not null && vis.TryGetValue(key, out var v) ? v : null;
            switch (key)
            {
                case "collectionId":
                    if (custom != false) WriteString(w, key, c.Id, pick);
                    continue;
                case "collectionName":
                    if (custom != false) WriteString(w, key, c.Name, pick);
                    continue;
                case Rec.TokenKeyChangedKey when newTokenKey && custom != false:
                    if (pick.IsWhole) w.WriteBoolean(key, true);
                    else WritePicked(w, key, pick, x => x.WriteBoolean(key, true));
                    continue;
                case "expand" when !c.ColumnIndex.ContainsKey(key):
                    if (custom != false) WriteExpand(w, rec, viewer, pick.Fields);
                    continue;
            }
            if (!c.ColumnIndex.TryGetValue(key, out var i))
            {
                // a custom key: auth records never show a password or tokenKey, whatever their source
                if (custom == false || (c.IsAuth && key is "password" or "tokenKey")) continue;
                var value = rec.Custom![key];
                if (pick.IsWhole)
                {
                    w.WritePropertyName(key);
                    WriteOwn(w, value, viewer, key);
                }
                else WritePicked(w, key, pick, x => { x.WritePropertyName(key); WriteOwn(x, value, viewer, key); });
                continue;
            }
            var f = c.Columns[i];
            if (!(custom ?? (!f.Hidden || superuser))) continue;
            if (c.IsAuth && key == "email" &&
                !(rec.EmailVisibilityOverride ?? (superuser || rec.ShowEmail || IsSame(viewer, rec))) &&
                !Equals(rec.RawGet("emailVisibility"), 1L))
                continue;
            WriteValue(w, key, f, rec.Values[i], pick, picker is not null);
        }
        w.WriteEndObject();
    }

    // A value that a program put into a record itself (its custom data, SetExpand), as Go's json writes it: with an error for
    // what JSON doesn't have and for an object that contains itself. `path` is where it is, for that error.
    private static void WriteOwn(Utf8JsonWriter w, object? value, AuthInfo? viewer, params ReadOnlySpan<string> path)
    {
        switch (value)
        {
            case null: w.WriteNullValue(); return;
            case string str: w.WriteStringValue(str); return;
            case bool b: w.WriteBooleanValue(b); return;
            case long or int: w.WriteNumberValue(Convert.ToInt64(value, CultureInfo.InvariantCulture)); return;
            case double d when double.IsFinite(d): w.WriteRawValue(GoFloat.Json(d), skipInputValidation: true); return;
            case Rec rec: Write(w, rec, viewer); return;
        }
        var (whole, start) = (value, 0);
        for (var i = path.Length - 1; i >= 0; i--)
        {
            whole = new Dictionary<string, object?>(StringComparer.Ordinal) { [path[i]] = whole };
            start += OAuth2.GoJson.QuoteV2(path[i]).Length + 2; // {"key":
        }
        var json = GoJsonWriter.TryMarshal(whole, null, v => v switch
        {
            Rec rec => new GoJsonRaw(GoJsonWriter.Text(x => Write(x, rec, viewer))),
            System.Text.Json.Nodes.JsonNode node => new GoJsonRaw(GoJsonWriter.Text(x => node.WriteTo(x))),
            JsonElement el => new GoJsonRaw(GoJsonWriter.Text(x => el.WriteTo(x))),
            decimal m => (double)m,
            _ => v,
        }, out var error) ?? throw new NotSupportedException(error);
        w.WriteRawValue(json.AsSpan(start, json.Length - start - path.Length), skipInputValidation: true);
    }

    // The signed-in record itself. By id: a realtime client keeps the collection that was cached when it signed in.
    private static bool IsSame(AuthInfo? viewer, Rec rec) => viewer is not null && viewer.Id == rec.Id && viewer.Collection.Id == rec.Collection.Id;

    // `picker` holds the fields wanted under "expand", null for all of it.
    private static void WriteExpand(Utf8JsonWriter w, Rec rec, AuthInfo? viewer, Picker? picker)
    {
        Enter();
        try { WriteExpanded(w, rec, viewer, picker); }
        finally { t_inside--; }
    }

    private static void WriteExpanded(Utf8JsonWriter w, Rec rec, AuthInfo? viewer, Picker? picker)
    {
        w.WriteStartObject("expand");
        foreach (var (name, value) in rec.Expand!.OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            var pick = picker?.For(name) ?? Picker.Pick.Whole;
            if (!pick.Keep) continue;
            if (value is Rec one)
            {
                w.WritePropertyName(name);
                Write(w, one, viewer, pick.Fields);
            }
            else if (value is List<Rec> many)
            {
                w.WriteStartArray(name);
                foreach (var r in many) Write(w, r, viewer, pick.Fields);
                w.WriteEndArray();
            }
            else
            {
                // what a program put there itself (SetExpand)
                WritePicked(w, name, pick, x => { x.WritePropertyName(name); WriteOwn(x, value, viewer, "expand", name); });
            }
        }
        w.WriteEndObject();
    }

    private static void WriteValue(Utf8JsonWriter w, string key, Field f, object? v)
    {
        switch (f.Type)
        {
            case "number":
                if (v is long l) w.WriteNumber(key, l);
                else GoFloat.Write(w, key, Convert.ToDouble(v ?? 0, CultureInfo.InvariantCulture));
                return;
            case "bool":
                w.WriteBoolean(key, v is long b ? b != 0 : v is true);
                return;
            case "password": // the hash never leaves the server; a visible password field reads as ""
                w.WriteString(key, "");
                return;
            case "json":
                if (v is string js && js.Length > 0) { w.WritePropertyName(key); Json.WriteStored(w, js); }
                else w.WriteNull(key);
                return;
            case "geoPoint":
                w.WritePropertyName(key);
                w.WriteRawValue(v is string gp && gp.Length > 0 ? gp : GeoPoint.ZeroText, skipInputValidation: true);
                return;
        }
        if (f.IsMulti)
        {
            w.WritePropertyName(key);
            w.WriteRawValue(v is string arr && arr.Length > 0 ? arr : "[]", skipInputValidation: true);
            return;
        }
        w.WriteString(key, v as string ?? Convert.ToString(v, CultureInfo.InvariantCulture) ?? "");
    }
}

/// <summary>
/// A request body that Go's BindBody can't read, as PocketBase 0.43 decodes JSON (json v2): a syntax error, an empty
/// body, a byte order mark, invalid UTF-8, a repeated member name at any depth, a value other than an object or null,
/// or (in a map) a number outside float64's range. Routes that bind into a form answer with their own load error;
/// the others pass the error on, which is a plain 400 (PocketBase's ToApiError).
/// </summary>
public sealed class BodyLoadException : Exception
{
    private readonly GoJsonText.Broken? _broken;
    private readonly bool _exactNames;

    internal BodyLoadException(string message) : base(message) { }

    /// <summary>A JSON text that can't be read; the message is the one of a map (<see cref="MessageFor"/> knows the others).</summary>
    internal BodyLoadException(GoJsonText.Broken broken, bool exactNames) : base(GoShape.MapAny.FirstError(broken, exactNames)) =>
        (_broken, _exactNames) = (broken, exactNames);

    internal GoJsonText.Broken? Broken => _broken;

    /// <summary>The message when the body is bound into this type: a value of the wrong type before the mistake comes first.</summary>
    internal string MessageFor(GoShape form, bool exactNames = false) => _broken is null ? Message : form.FirstError(_broken, exactNames || _exactNames);
}

/// <summary>
/// The body limit met while a body was read, in the words of the Go reader that met it. Go wraps the 413, so
/// PocketBase's firstApiError and ToApiError still answer with it (<see cref="ApiException.From"/>).
/// </summary>
internal sealed class BodyReadException(string? contentType, ApiException inner)
    : Exception((contentType?.StartsWith("application/json", StringComparison.Ordinal) == true ? "jsontext: read error: " : "") + inner.Message, inner);

/// <summary>A request body: JSON, or multipart with @jsonPayload and files (as the JS SDK sends it).</summary>
internal sealed class Payload : IDisposable
{
    private readonly List<JsonDocument> _docs = [];
    // Each JSON value the body sent (the JSON body, or each @jsonPayload), checked when it is bound.
    private readonly List<(JsonElement Value, int Offset)> _roots = [];
    private GoShape? _form;
    // A form body: its JSON values come from @jsonPayload, which PocketBase decodes with json v2's default options, so
    // their members match a struct's fields only by their exact names.
    private bool _exactNames;
    private byte[]? _rented;
    // The keys whose values are plain form strings, and the body as a map with their types inferred (BindMap).
    private HashSet<string>? _formKeys;
    private Dictionary<string, JsonElement>? _map;

    /// <summary>
    /// The values as Go's binding into a struct reads them: JSON values as sent, form values as plain strings (an array
    /// when a key repeats). Rules and <c>RequestInfo</c> see <see cref="BindMap"/> instead.
    /// </summary>
    public Dictionary<string, JsonElement> Fields { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, List<IFormFile>> Files { get; } = new(StringComparer.Ordinal);

    /// <summary>A JSON body's object, for handlers that bind the whole of it (settings, collections); null otherwise.</summary>
    public JsonElement? JsonBody { get; private set; }

    /// <summary>
    /// Reads the body within the limit the pbBodyLimit middleware set for the request (none when it was unbound or set
    /// to 0). Request handlers read it through <see cref="RequestEvent"/>, which keeps it for the whole request.
    /// </summary>
    internal static async Task<Payload> ReadAsync(HttpContext ctx)
    {
        var state = ctx.Items.TryGetValue(RequestEvent.StateKey, out var s) ? s as RequestState : null;
        if (state?.Payload is { } cached) return cached;
        var payload = await ReadUncachedAsync(ctx);
        if (state is not null)
        {
            // Kept for the request (hooks may read it after the handler); released when the response ends.
            payload._shared = true;
            state.Payload = payload;
            ctx.Response.RegisterForDispose(new Releaser(payload));
        }
        return payload;
    }

    private bool _shared;

    private sealed class Releaser(Payload payload) : IDisposable
    {
        public void Dispose() => payload.Release();
    }

    private static async Task<Payload> ReadUncachedAsync(HttpContext ctx)
    {
        var p = new Payload();
        try
        {
            await p.ReadCoreAsync(ctx);
            return p;
        }
        catch (Exception ex)
        {
            p.Release();
            if (ex is ApiException { Status: 413 } tooLarge) throw new BodyReadException(ctx.Request.ContentType, tooLarge);
            throw;
        }
    }

    // The JSON body as sent (null for any other body), for a script's e.request.body after RequestInfo rewound it.
    private int _rawLength = -1;

    internal byte[]? RawJson() => _rented is { } buffer && _rawLength >= 0 ? buffer.AsSpan(0, _rawLength).ToArray() : null;

    // Go's BindBody: an empty body binds nothing, whatever its type; otherwise the Content-Type (compared as sent)
    // picks JSON, multipart or URL-encoded form, and anything else is refused.
    private async Task ReadCoreAsync(HttpContext ctx)
    {
        if (ctx.Request.ContentLength == 0 || ctx.Features.Get<IHttpRequestBodyDetectionFeature>()?.CanHaveBody == false) return;
        var type = ctx.Request.ContentType ?? "";
        if (type.StartsWith("application/json", StringComparison.Ordinal))
        {
            var (buffer, length) = await ReadAllAsync(ctx.Request.Body, ctx.RequestAborted);
            _rented = buffer;
            var doc = ParseFirstValue(buffer.AsMemory(0, length));
            AddObject(doc, Offset(buffer.AsSpan(0, length)));
            if (doc.RootElement.ValueKind == JsonValueKind.Object) JsonBody = doc.RootElement;
            _rawLength = length;
            // BindBody rewinds a body it decoded, for whatever reads it next
            if (ctx.Request.Body is GoRequestBody body) body.Reread();
            return;
        }
        // Go decodes XML into the route's struct by its Go field names, and fails for the routes that take a map. No client
        // of this API sends any, so it is a body that can't be read here, with the same answer.
        if (type.StartsWith("text/xml", StringComparison.Ordinal) || type.StartsWith("application/xml", StringComparison.Ordinal))
        {
            var (buffer, length) = await ReadAllAsync(ctx.Request.Body, ctx.RequestAborted);
            _rented = buffer;
            throw new BodyLoadException(buffer.AsSpan(0, length).Contains((byte)'<') ? "XML syntax error: the API takes JSON or form bodies" : "EOF");
        }
        if (!type.StartsWith("multipart/form-data", StringComparison.Ordinal) && !type.StartsWith("application/x-www-form-urlencoded", StringComparison.Ordinal))
            throw ApiException.Create(400, "Unsupported Content-Type");

        // Go's r.Form: the query string's values join the body's, after a URL-encoded body's values (which Go reads
        // only for POST, PUT and PATCH) and before a multipart body's.
        var forms = GoRequestForm.Of(ctx);
        var error = type.StartsWith("multipart/form-data", StringComparison.Ordinal) ? await forms.ParseMultipartFormAsync() : await forms.ParseFormAsync();
        if (error is not null) throw error is ApiException ? error : new BodyLoadException(error.Message);
        var all = forms.Form!.Values;

        foreach (var (key, values) in all)
        {
            if (key == "@jsonPayload") continue;
            // Repeated keys (FormData.append twice) become an array, as in PocketBase.
            var doc = Json.Parse(Json.Write(w =>
            {
                if (values.Count <= 1) { w.WriteStringValue(values.Count == 0 ? "" : values[0]); return; }
                w.WriteStartArray();
                foreach (var v in values) w.WriteStringValue(v);
                w.WriteEndArray();
            }));
            _docs.Add(doc);
            Fields[key] = doc.RootElement;
            (_formKeys ??= new(StringComparer.Ordinal)).Add(key);
        }
        // @jsonPayload is decoded over the plain values, so its members win (json.Unmarshal: nothing may follow the value).
        _exactNames = true;
        if (all.TryGetValue("@jsonPayload", out var payloads))
            foreach (var v in payloads)
            {
                var bytes = System.Text.Encoding.UTF8.GetBytes(v ?? "");
                AddObject(ParseFirstValue(bytes, whole: true), Offset(bytes));
            }
        foreach (var file in forms.Multipart?.Files ?? [])
        {
            if (!Files.TryGetValue(file.Name, out var list)) Files[file.Name] = list = [];
            list.Add(file);
        }
    }

    // The whole body in a pooled buffer (the body limit is enforced by the server while reading).
    private static async Task<(byte[] Buffer, int Length)> ReadAllAsync(Stream body, CancellationToken ct)
    {
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(4096);
        var length = 0;
        try
        {
            while (true)
            {
                if (length == buffer.Length)
                {
                    var bigger = System.Buffers.ArrayPool<byte>.Shared.Rent(buffer.Length * 2);
                    buffer.AsSpan(0, length).CopyTo(bigger);
                    System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
                    buffer = bigger;
                }
                var read = await body.ReadAsync(buffer.AsMemory(length), ct);
                if (read == 0) return (buffer, length);
                length += read;
            }
        }
        catch
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
            throw;
        }
    }

    private static readonly JsonDocumentOptions FirstValueOptions = new() { AllowDuplicateProperties = false, MaxDepth = Json.MaxDepth };

    /// <summary>Where a JSON text's value starts: Go's errors about the whole value name it when it isn't the start.</summary>
    internal static int Offset(ReadOnlySpan<byte> json) => Math.Max(json.IndexOfAnyExcept(" \t\r\n"u8), 0);

    /// <summary>
    /// The first JSON value of <paramref name="json"/>, as PocketBase's BindBody decodes a body (Go's json v2 decoder):
    /// whatever follows the value is ignored; an empty input, a byte order mark, a syntax error, invalid UTF-8 and a
    /// repeated member name are errors. With <paramref name="whole"/> (json.Unmarshal, as for @jsonPayload) only white
    /// space may follow the value. The document reads <paramref name="json"/>, which must outlive it. .NET's parser reads
    /// it; when that refuses it, <see cref="GoJsonText"/> finds the error Go gives.
    /// </summary>
    internal static JsonDocument ParseFirstValue(ReadOnlyMemory<byte> json, bool whole = false)
    {
        var span = json.Span;
        // jsontext's decoder at the end of its input, before any value (a body already read, for example)
        if (!whole && span.IndexOfAnyExcept(" \t\r\n"u8) < 0) throw new BodyLoadException("EOF");
        string? message = null;
        try
        {
            var reader = new Utf8JsonReader(span, new JsonReaderOptions { AllowMultipleValues = true, MaxDepth = Json.MaxDepth });
            if (reader.Read())
            {
                reader.Skip();
                var value = span[..(int)reader.BytesConsumed];
                // .NET doesn't look at the text's UTF-8, nor for half of a surrogate pair (\ud800), which Go refuses
                if ((!whole || span[value.Length..].IndexOfAnyExcept(" \t\r\n"u8) < 0) && System.Text.Unicode.Utf8.IsValid(value)
                    && (value.IndexOf("\\ud"u8) < 0 && value.IndexOf("\\uD"u8) < 0 || GoJsonText.FirstError(value.ToArray(), whole) is null))
                    return Json.Parse(json[..value.Length], FirstValueOptions);
            }
        }
        catch (JsonException ex) { message = ex.Message; }
        throw GoJsonText.FirstError(span.ToArray(), whole) is { } broken ? new BodyLoadException(broken, exactNames: whole) : new BodyLoadException("jsontext: " + message);
    }

    /// <summary>A batch item: its already parsed body (owned by the caller) and the files sent for it as requests.N.field.</summary>
    public static Payload From(JsonElement body, Dictionary<string, List<IFormFile>>? files)
    {
        var p = new Payload();
        if (body.ValueKind == JsonValueKind.Object)
            foreach (var prop in body.EnumerateObject()) p.Fields[prop.Name] = prop.Value;
        if (files is not null)
            foreach (var (name, list) in files) p.Files[name] = list;
        return p;
    }

    // A JSON body (or @jsonPayload) binds into a map or a struct only when it is an object or null; anything else is
    // refused when it is bound (BindMap, BindForm), with the Go type it was bound into.
    private void AddObject(JsonDocument doc, int offset)
    {
        _docs.Add(doc);
        var root = doc.RootElement;
        _roots.Add((root, offset));
        if (root.ValueKind != JsonValueKind.Object) return;
        foreach (var prop in root.EnumerateObject())
        {
            // @jsonPayload is decoded into the map the form values filled, and json v2 decodes into each existing
            // value's Go type (string, float64, bool or []any): another kind is an error there (a struct field takes it).
            if (_formKeys?.Remove(prop.Name) == true && MergeConflict(Fields[prop.Name], prop.Value.ValueKind) is { } goType)
                _mapError ??= $"json: cannot unmarshal JSON {GoShape.KindName(prop.Value.ValueKind)} into Go {goType} within {GoQuote("/" + GoShape.Escape(prop.Name))}";
            Fields[prop.Name] = prop.Value;
        }
    }

    private string? _mapError;

    // The Go type of a form value as inferValue makes it, when a JSON value of this kind can't be decoded into it.
    private static string? MergeConflict(JsonElement formValue, JsonValueKind json)
    {
        if (json == JsonValueKind.Null) return null;
        if (formValue.ValueKind == JsonValueKind.Array) return json == JsonValueKind.Array ? null : "[]interface {}";
        var raw = formValue.GetString()!;
        if (raw is "true" or "false") return json is JsonValueKind.True or JsonValueKind.False ? null : "bool";
        if (InferNumber(raw) is not null) return json == JsonValueKind.Number ? null : "float64";
        return json == JsonValueKind.String ? null : "string";
    }

    /// <summary>
    /// The body bound into a map, as PocketBase's <c>RequestInfo.Body</c> and rules' <c>@request.body</c> see it. A form's
    /// plain values get their types inferred (router.inferValue): "true" and "false" become booleans, and a number
    /// whose shortest form is the text itself becomes a number, so "1" is 1 while "1.50" and "007" stay strings. A
    /// JSON body that isn't an object, or a number outside float64's range, is a <see cref="BodyLoadException"/> with
    /// Go's text, as Go's decoding into <c>map[string]any</c> fails.
    /// </summary>
    public IReadOnlyDictionary<string, JsonElement> BindMap()
    {
        if (_map is not null) return _map;
        foreach (var (root, offset) in _roots)
            if (GoShape.MapAny.Check(root, offset: offset) is { } error) throw new BodyLoadException(error);
        if (_mapError is not null) throw new BodyLoadException(_mapError);
        if (_formKeys is not { Count: > 0 }) return _map = Fields;

        var doc = Json.Parse(Json.Write(w =>
        {
            w.WriteStartObject();
            foreach (var key in _formKeys)
            {
                w.WritePropertyName(key);
                var value = Fields[key];
                if (value.ValueKind != JsonValueKind.Array) { WriteInferred(w, value.GetString()!); continue; }
                w.WriteStartArray();
                foreach (var item in value.EnumerateArray()) WriteInferred(w, item.GetString()!);
                w.WriteEndArray();
            }
            w.WriteEndObject();
        }));
        _docs.Add(doc);
        var map = new Dictionary<string, JsonElement>(Fields, StringComparer.Ordinal);
        foreach (var prop in doc.RootElement.EnumerateObject()) map[prop.Name] = prop.Value;
        return _map = map;
    }

    /// <summary>
    /// PocketBase's BindBody into a form struct of the given Go type: an int field's form value must parse as Go's
    /// strconv.ParseInt reads it, and each JSON value sent (the body, or each @jsonPayload) must decode into the type.
    /// Throws <see cref="BodyLoadException"/> with Go's text; the route answers with its own load error. Afterwards
    /// <see cref="Struct(string, IReadOnlyCollection{string}?)"/> matches names against the form's fields. Members match fields ignoring case, '_' and '-',
    /// except in @jsonPayload or with <paramref name="exactNames"/> (a Go type with its own UnmarshalJSON, such as a
    /// collection), where only exact names match.
    /// </summary>
    public void BindForm(GoShape form, bool exactNames = false)
    {
        _form = form;
        if (_formKeys is not null)
            foreach (var (name, type) in form.Fields)
                if (type.IsInt && _formKeys.Contains(name) && GoShape.ParseFormInt(FirstFormValue(Fields[name]), out _) is { } error)
                    throw new BodyLoadException(error);
        foreach (var (root, offset) in _roots)
            if (form.Check(root, exactNames || _exactNames, offset) is { } error) throw new BodyLoadException(error);
    }

    /// <summary>
    /// The body as the JSON objects to merge into a value of the form's Go type, one after another: a JSON body, or a
    /// form's plain values (<see cref="GoShape.WriteForm"/>, but for <paramref name="notFromForm"/>) and then each
    /// @jsonPayload. For routes that bind the whole body into settings or a collection; call <see cref="BindForm"/> first.
    /// </summary>
    internal List<JsonElement> Objects(GoShape form, string? notFromForm = null)
    {
        if (JsonBody is { } json) return [json];
        var result = new List<JsonElement>();
        if (_formKeys is { Count: > 0 })
        {
            var doc = Json.Parse(Json.WriteBytes(w => form.WriteForm(w, name =>
                name == notFromForm || !_formKeys.Contains(name) || !Fields.TryGetValue(name, out var v) ? null
                : v.ValueKind == JsonValueKind.Array ? [.. v.EnumerateArray().Select(x => x.GetString()!)] : [v.GetString()!])));
            _docs.Add(doc);
            result.Add(doc.RootElement);
        }
        foreach (var (root, _) in _roots)
        {
            if (root.ValueKind != JsonValueKind.Object) continue;
            var doc = Json.Parse(Json.WriteBytes(w => form.WriteExact(w, root)));
            _docs.Add(doc);
            result.Add(doc.RootElement);
        }
        return result;
    }

    // A form value as Go's form binding reads it into a single field: the first of a repeated key.
    private static string FirstFormValue(JsonElement v) =>
        (v.ValueKind == JsonValueKind.Array ? v.EnumerateArray().FirstOrDefault() : v).GetString() ?? "";

    // router.inferValue, written as Go's encoding/json would write the inferred value.
    private static void WriteInferred(Utf8JsonWriter w, string raw)
    {
        switch (raw)
        {
            case "": w.WriteStringValue(raw); return;
            case "true": w.WriteBooleanValue(true); return;
            case "false": w.WriteBooleanValue(false); return;
        }
        if (InferNumber(raw) is { } d) w.WriteRawValue(GoFloat.Json(d), skipInputValidation: true);
        else w.WriteStringValue(raw);
    }

    /// <summary>router.inferValue: "" stays a string, "true" and "false" are booleans, a number written in its shortest form a float64.</summary>
    internal static object? InferValue(string raw) => raw switch
    {
        "" => raw,
        "true" => true,
        "false" => false,
        _ => InferNumber(raw) is { } d ? d : raw,
    };

    // A number whose shortest form is the text itself ("1", "-0", "2.5"; not "1.50", "007" or "1e3").
    private static double? InferNumber(string raw) =>
        raw.Length > 0 && (raw[0] == '-' || char.IsAsciiDigit(raw[0]))
        && double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && double.IsFinite(d) && GoFloat.F(d) == raw
            ? d : null;

    /// <summary>The value sent under exactly this name when it is a string (a record field, as the map binding reads it).</summary>
    public string? GetString(string name) =>
        Fields.TryGetValue(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// <summary>
    /// The value Go's binding into a struct field named <paramref name="name"/> reads, or null when none was sent. A
    /// form value matches by its exact name. A JSON member matches by its name compared as PocketBase decodes JSON
    /// (json v2 with MatchCaseInsensitiveNames: case-insensitive, ignoring '_' and '-'), and wins over a form value;
    /// two members for one field are a <see cref="BodyLoadException"/>. <paramref name="fields"/> are the struct's other
    /// field names: a member named exactly like one of them belongs to it, not to a case-insensitive match.
    /// </summary>
    public JsonElement? Struct(string name, IReadOnlyCollection<string>? fields = null) => Struct(name, fields, out _);

    /// <inheritdoc cref="Struct(string, IReadOnlyCollection{string}?)"/>
    /// <param name="name">The form field's name.</param>
    /// <param name="fields">The struct's other field names.</param>
    /// <param name="fromForm">True when the value is a plain form value (a repeated key gives an array of them).</param>
    public JsonElement? Struct(string name, IReadOnlyCollection<string>? fields, out bool fromForm)
    {
        // A JSON value other than an object can't fill a struct (BindForm names the form's Go type).
        foreach (var (root, _) in _roots)
            if (root.ValueKind is not (JsonValueKind.Object or JsonValueKind.Null))
                throw new BodyLoadException($"json: cannot unmarshal JSON {GoShape.KindName(root.ValueKind)} into Go {_form?.Name ?? "struct"}");
        fields ??= _form?.FieldNames;
        JsonElement? formValue = null, jsonValue = null;
        string? folded = null;
        foreach (var (key, value) in Fields)
        {
            if (_formKeys?.Contains(key) == true)
            {
                if (key == name) formValue = value;
                continue;
            }
            if (key != name && (_exactNames || fields?.Contains(key) == true || Fold(key) != (folded ??= Fold(name)))) continue;
            if (jsonValue is not null) throw new BodyLoadException($"jsontext: duplicate object member name {GoQuote(key)}");
            jsonValue = value;
        }
        fromForm = jsonValue is null && formValue is not null;
        return jsonValue ?? formValue;
    }

    /// <summary>
    /// A string field as Go's binding reads it: missing or null is "", a repeated form key gives its first value, and
    /// any other JSON kind is a <see cref="BodyLoadException"/> (normally <see cref="BindForm"/> has refused it already).
    /// </summary>
    public string String(string name, IReadOnlyCollection<string>? fields = null)
    {
        if (Struct(name, fields, out var fromForm) is not { } v) return "";
        return v.ValueKind switch
        {
            JsonValueKind.String => v.GetString()!,
            JsonValueKind.Null => "",
            _ when fromForm => FirstFormValue(v),
            _ => throw new BodyLoadException($"json: cannot unmarshal JSON {GoShape.KindName(v.ValueKind)} into Go string within {GoQuote("/" + GoShape.Escape(name))}"),
        };
    }

    /// <summary>
    /// An int field as Go's binding reads it: missing or null is 0, a form value is read by strconv.ParseInt (the first
    /// of a repeated key), a JSON value must be an integer literal (normally <see cref="BindForm"/> has refused others).
    /// </summary>
    public long Int(string name, IReadOnlyCollection<string>? fields = null)
    {
        if (Struct(name, fields, out var fromForm) is not { } v || v.ValueKind == JsonValueKind.Null) return 0;
        if (fromForm)
            return GoShape.ParseFormInt(FirstFormValue(v), out var parsed) is { } error ? throw new BodyLoadException(error) : parsed;
        return v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n
            : throw new BodyLoadException(GoShape.Int64.Check(v) ?? "json: cannot unmarshal JSON number into Go int64");
    }

    /// <summary>Go's strconv.Quote, as Go's JSON errors quote names and pointers.</summary>
    internal static string GoQuote(string s) => Mail.GoMime.Quote(s);

    /// <summary>Whether <paramref name="name"/> was sent as a plain form value (not JSON).</summary>
    public bool IsFormValue(string name) => _formKeys?.Contains(name) == true;

    // Go json v2's foldName: names compared case-insensitively, with '_' and '-' left out.
    internal static string Fold(string name)
    {
        var sb = new System.Text.StringBuilder(name.Length);
        foreach (var r in name.EnumerateRunes())
            if (r.Value is not ('_' or '-')) sb.Append(System.Text.Rune.ToUpperInvariant(r).ToString());
        return sb.ToString();
    }

    /// <summary>Frees the parsed JSON, unless the request keeps the body (then it is freed when the response ends).</summary>
    public void Dispose()
    {
        if (!_shared) Release();
    }

    private void Release()
    {
        foreach (var d in _docs) d.Dispose();
        _docs.Clear();
        if (_rented is { } buffer)
        {
            _rented = null;
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
