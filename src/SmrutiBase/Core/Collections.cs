using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace SmrutiBase;

public sealed class Field
{
    public string Id = "";
    public string Name = "";
    public string Type = "text";
    public bool System, Hidden, Required, Presentable, PrimaryKey, Protected, CascadeDelete, OnlyInt;
    /// <summary>editor: PocketBase's convertURLs (kept for its editor; the server doesn't use it).</summary>
    public bool ConvertUrls;
    public bool OnCreate, OnUpdate;
    public int MaxSelect = 1, MinSelect;
    /// <summary>password: the bcrypt cost; 0 means bcrypt's default (10), as in PocketBase.</summary>
    public int Cost;
    /// <summary>file, json, editor: the largest value in bytes; 0 means the type's default.</summary>
    public long MaxSize;
    /// <summary>number: null = no limit; text/password: 0 = no limit (text: 5,000 characters).</summary>
    public double? Min, Max;
    /// <summary>date: the earliest and latest allowed values (PocketBase's DateField Min/Max); Go's zero time = no limit.</summary>
    internal GoInstant DateMin = GoInstant.Zero, DateMax = GoInstant.Zero;
    public string CollectionId = "";
    public string Pattern = "", AutogeneratePattern = "", Help = "";
    public List<string> Values = [];
    public List<string> MimeTypes = [];
    public List<string> Thumbs = [];
    public List<string> OnlyDomains = [], ExceptDomains = [];

    internal bool IsMulti => Type is "select" or "relation" or "file" && MaxSelect > 1;

    /// <summary>A deep copy (view collections clone their source fields under the column's alias).</summary>
    public Field Clone()
    {
        var f = (Field)MemberwiseClone();
        f.Values = [.. Values];
        f.MimeTypes = [.. MimeTypes];
        f.Thumbs = [.. Thumbs];
        f.OnlyDomains = [.. OnlyDomains];
        f.ExceptDomains = [.. ExceptDomains];
        return f;
    }

    /// <summary>The column of a text field marked as the primary key (a record's id).</summary>
    internal const string PrimaryKeyType = "TEXT PRIMARY KEY DEFAULT ('r'||lower(hex(randomblob(7)))) NOT NULL";

    internal string SqlType => Type switch
    {
        "number" => "NUMERIC DEFAULT 0 NOT NULL",
        "bool" => "BOOLEAN DEFAULT FALSE NOT NULL",
        "json" => "JSON DEFAULT NULL",
        "geoPoint" => "JSON DEFAULT '{\"lon\":0,\"lat\":0}' NOT NULL",
        _ when IsMulti => "JSON DEFAULT '[]' NOT NULL",
        _ => "TEXT DEFAULT '' NOT NULL",
    };

    /// <summary>Writes the field with PocketBase's per-type keys, alphabetically.</summary>
    internal void Write(Utf8JsonWriter w)
    {
        var keys = new SortedDictionary<string, Action>(StringComparer.Ordinal)
        {
            ["hidden"] = () => w.WriteBoolean("hidden", Hidden),
            ["id"] = () => w.WriteString("id", Id),
            ["name"] = () => w.WriteString("name", Name),
            ["presentable"] = () => w.WriteBoolean("presentable", Presentable),
            ["system"] = () => w.WriteBoolean("system", System),
            ["type"] = () => w.WriteString("type", Type),
        };
        if (Type != "autodate")
        {
            keys["help"] = () => w.WriteString("help", Help);
            keys["required"] = () => w.WriteBoolean("required", Required);
        }
        switch (Type)
        {
            case "autodate":
                keys["onCreate"] = () => w.WriteBoolean("onCreate", OnCreate);
                keys["onUpdate"] = () => w.WriteBoolean("onUpdate", OnUpdate);
                break;
            case "relation":
                keys["cascadeDelete"] = () => w.WriteBoolean("cascadeDelete", CascadeDelete);
                keys["collectionId"] = () => w.WriteString("collectionId", CollectionId);
                keys["maxSelect"] = () => w.WriteNumber("maxSelect", MaxSelect);
                keys["minSelect"] = () => w.WriteNumber("minSelect", MinSelect);
                break;
            case "select":
                keys["maxSelect"] = () => w.WriteNumber("maxSelect", MaxSelect);
                keys["values"] = () => WriteList(w, "values", Values);
                break;
            case "file":
                keys["maxSelect"] = () => w.WriteNumber("maxSelect", MaxSelect);
                keys["maxSize"] = () => w.WriteNumber("maxSize", MaxSize);
                keys["mimeTypes"] = () => WriteList(w, "mimeTypes", MimeTypes);
                keys["protected"] = () => w.WriteBoolean("protected", Protected);
                keys["thumbs"] = () => WriteList(w, "thumbs", Thumbs);
                break;
            case "number":
                keys["max"] = () => { if (Max is { } v) w.WriteNumber("max", v); else w.WriteNull("max"); };
                keys["min"] = () => { if (Min is { } v) w.WriteNumber("min", v); else w.WriteNull("min"); };
                keys["onlyInt"] = () => w.WriteBoolean("onlyInt", OnlyInt);
                break;
            case "editor":
                keys["convertURLs"] = () => w.WriteBoolean("convertURLs", ConvertUrls);
                keys["maxSize"] = () => w.WriteNumber("maxSize", MaxSize);
                break;
            case "text" or "password":
                keys["max"] = () => w.WriteNumber("max", (long)(Max ?? 0));
                keys["min"] = () => w.WriteNumber("min", (long)(Min ?? 0));
                keys["pattern"] = () => w.WriteString("pattern", Pattern);
                if (Type == "password") keys["cost"] = () => w.WriteNumber("cost", Cost);
                if (Type == "text")
                {
                    keys["autogeneratePattern"] = () => w.WriteString("autogeneratePattern", AutogeneratePattern);
                    keys["primaryKey"] = () => w.WriteBoolean("primaryKey", PrimaryKey);
                }
                break;
            case "email" or "url":
                keys["exceptDomains"] = () => WriteList(w, "exceptDomains", ExceptDomains);
                keys["onlyDomains"] = () => WriteList(w, "onlyDomains", OnlyDomains);
                break;
            case "json":
                keys["maxSize"] = () => w.WriteNumber("maxSize", MaxSize);
                break;
            case "date":
                keys["max"] = () => w.WriteString("max", GoDate.Format(DateMax));
                keys["min"] = () => w.WriteString("min", GoDate.Format(DateMin));
                break;
        }
        w.WriteStartObject();
        foreach (var write in keys.Values) write();
        w.WriteEndObject();
    }

    private static void WriteList(Utf8JsonWriter w, string name, List<string> list)
    {
        w.WriteStartArray(name);
        foreach (var s in list) w.WriteStringValue(s);
        w.WriteEndArray();
    }

    internal static Field Read(JsonElement e)
    {
        var f = new Field
        {
            Name = Str(e, "name"),
            Type = Str(e, "type", "text"),
        };
        // PocketBase's default field id: the type plus the IEEE CRC-32 of the name ("title" -> "text724990059").
        f.Id = Str(e, "id", f.Name.Length > 0 ? f.Type + Crc32(f.Name) : f.Type + Ids.NewSecret(5));
        f.System = Bool(e, "system");
        f.Hidden = Bool(e, "hidden");
        f.Required = Bool(e, "required");
        f.Presentable = Bool(e, "presentable");
        f.PrimaryKey = Bool(e, "primaryKey");
        f.Protected = Bool(e, "protected");
        f.CascadeDelete = Bool(e, "cascadeDelete");
        f.OnCreate = Bool(e, "onCreate");
        f.OnUpdate = Bool(e, "onUpdate");
        f.OnlyInt = Bool(e, "onlyInt");
        f.ConvertUrls = Bool(e, "convertURLs");
        // Go's int as given (0 and negative values are kept: the checks refuse a negative one, and a select, relation
        // or file field treats anything below 2 as a single value)
        f.MaxSelect = e.TryGetProperty("maxSelect", out var ms) && ms.ValueKind == JsonValueKind.Number ? IntOf(ms) : 0;
        f.MinSelect = e.TryGetProperty("minSelect", out var mi) && mi.ValueKind == JsonValueKind.Number ? IntOf(mi) : 0;
        f.Cost = e.TryGetProperty("cost", out var cost) && cost.ValueKind == JsonValueKind.Number && cost.TryGetInt32(out var cv) ? cv : 0;
        f.MaxSize = e.TryGetProperty("maxSize", out var mz) && mz.ValueKind == JsonValueKind.Number ? mz.GetInt64() : 0;
        f.Min = e.TryGetProperty("min", out var mn) && mn.ValueKind == JsonValueKind.Number ? mn.GetDouble() : null;
        f.Max = e.TryGetProperty("max", out var mx) && mx.ValueKind == JsonValueKind.Number ? mx.GetDouble() : null;
        if (f.Type is "date" or "editor")
        {
            // a date's limits are dates (types.DateTime: a value it can't read is no limit); an editor has none
            if (f.Type == "date")
            {
                f.DateMin = e.TryGetProperty("min", out var dmin) && dmin.ValueKind == JsonValueKind.String ? GoDate.ParseDateTime(dmin.GetString()) : GoInstant.Zero;
                f.DateMax = e.TryGetProperty("max", out var dmax) && dmax.ValueKind == JsonValueKind.String ? GoDate.ParseDateTime(dmax.GetString()) : GoInstant.Zero;
            }
            f.Min = f.Max = null;
        }
        else if (f.Type is not "number")
        {
            if (f.Min == 0) f.Min = null;
            if (f.Max == 0) f.Max = null;
        }
        f.CollectionId = Str(e, "collectionId");
        f.Pattern = Str(e, "pattern");
        f.AutogeneratePattern = Str(e, "autogeneratePattern");
        f.Help = Str(e, "help");
        f.Values = StrList(e, "values");
        f.MimeTypes = StrList(e, "mimeTypes");
        f.Thumbs = StrList(e, "thumbs");
        f.OnlyDomains = StrList(e, "onlyDomains");
        f.ExceptDomains = StrList(e, "exceptDomains");
        return f;
    }

    private static int IntOf(JsonElement v) => v.TryGetInt64(out var l) ? (int)Math.Clamp(l, int.MinValue, int.MaxValue) : v.GetDouble() < 0 ? int.MinValue : int.MaxValue;

    private static readonly uint[] CrcTable = Enumerable.Range(0, 256).Select(n =>
    {
        var c = (uint)n;
        for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
        return c;
    }).ToArray();

    /// <summary>Go's crc32.ChecksumIEEE of the UTF-8 bytes, as a decimal string.</summary>
    internal static string Crc32(string s)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in global::System.Text.Encoding.UTF8.GetBytes(s)) crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return (crc ^ 0xFFFFFFFFu).ToString(global::System.Globalization.CultureInfo.InvariantCulture);
    }

    internal static string Str(JsonElement e, string name, string fallback = "") =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : fallback;

    internal static bool Bool(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    internal static List<string> StrList(JsonElement e, string name)
    {
        var list = new List<string>();
        if (e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array)
            foreach (var x in v.EnumerateArray())
                if (x.ValueKind == JsonValueKind.String) list.Add(x.GetString()!);
        return list;
    }
}

public sealed class Collection : IModel
{
    internal const string SuperusersId = "pbc_3142635823";
    public const string SuperusersName = "_superusers";
    internal const string UsersId = "_pb_users_auth_";
    internal const string Table = "_collections";
    private static readonly string[] ModelTags = [Table];
    private bool _stored;

    public string Id = "", Name = "", Type = "base", Created = "", Updated = "";
    public bool System;
    public List<Field> Fields = [];
    public List<string> Indexes = [];
    public string? ListRule, ViewRule, CreateRule, UpdateRule, DeleteRule;
    /// <summary>The SELECT behind a view collection.</summary>
    public string ViewQuery = "";
    /// <summary>An auth collection's options (rules, identity fields, tokens, templates); unused for other types.</summary>
    public AuthOptions Auth = new();

    /// <summary>
    /// The default id given when the collection was made without one (PocketBase's <c>autogeneratedId</c>): while the
    /// id is still this one, a save of the new collection renumbers it if it is taken (<see cref="UpdateGeneratedIdIfExists"/>).
    /// </summary>
    internal string AutogeneratedId = "";

    /// <summary>
    /// PocketBase's IntegrityChecks(false), set by the collections import: a delete doesn't refuse a collection other
    /// collections reference and doesn't check the views again.
    /// </summary>
    internal bool IntegrityChecksDisabled;

    // Derived, rebuilt by Prepare().
    internal FrozenDictionary<string, int> ColumnIndex = FrozenDictionary<string, int>.Empty;
    internal Field[] Columns = [];
    internal string SelectSql = "";
    /// <summary>`table`.`col1`, `table`.`col2`, ... for queries that add joins.</summary>
    internal string SelectColumns = "";
    internal string Quoted = "";
    internal string[] OutputKeys = [];
    /// <summary>The tags its record hooks match, as in PocketBase: the name, then the id.</summary>
    internal string[] HookTags = [];

    public bool IsAuth => Type == "auth";
    public bool IsView => Type == "view";
    public bool IsSuperusers => Id == SuperusersId;

    // ---- IModel: collections are saved and deleted through the model layer (SmrutiApp.SaveAsync) ----

    public string TableName => Table;

    public string PK => Id;

    /// <summary>True until the collection is first stored; collections read from the database are not new.</summary>
    public bool IsNew => !_stored;

    public void MarkAsNew() => _stored = false;

    public void MarkAsNotNew() => _stored = true;

    /// <summary>A model event about a collection is tagged with its table, as in PocketBase.</summary>
    IReadOnlyList<string> IModel.HookTags => ModelTags;

    /// <summary>The tags of a collection event (PocketBase's baseCollectionEventData.Tags): the id, then the name, when set.</summary>
    public IReadOnlyList<string> EventTags() =>
        Id.Length == 0 ? (Name.Length == 0 ? [] : [Name]) : Name.Length == 0 ? [Id] : [Id, Name];

    /// <summary>
    /// Fills the collection from its <c>_collections</c> row (PocketBase's Collection scan and PostScan). Returns true
    /// for auth options stored before B6, which the loader saves again in PocketBase's format.
    /// </summary>
    internal bool ScanRow(string id, string name, string type, bool system, string fields, string indexes, string?[] rules,
        string options, string created, string updated)
    {
        Id = id;
        Name = name;
        Type = type;
        System = system;
        (ListRule, ViewRule, CreateRule, UpdateRule, DeleteRule) = (rules[0], rules[1], rules[2], rules[3], rules[4]);
        Created = created;
        Updated = updated;
        using (var doc = Json.Parse(fields.Length == 0 ? "[]" : fields))
            Fields = [.. doc.RootElement.EnumerateArray().Select(Field.Read)];
        using (var doc = Json.Parse(indexes.Length == 0 ? "[]" : indexes))
            Indexes = [.. doc.RootElement.EnumerateArray().Select(x => x.GetString()!)];
        var legacy = false;
        using (var opt = Json.Parse(options.Length == 0 ? "{}" : options))
        {
            if (IsAuth)
            {
                legacy = opt.RootElement.TryGetProperty("authSecret", out _);
                Auth = AuthOptions.FromStorage(opt.RootElement, IsSuperusers ? 86400 : 432000);
                if (legacy && Id == UsersId) { Auth.MappedName = "name"; Auth.MappedAvatarUrl = "avatar"; }
                if (legacy && IsSuperusers)
                    foreach (var f in Fields)
                        if (f.Name is "created" or "updated" && f.Type == "autodate") f.System = true;
                Auth.UnsetMissingMappedFields(this);
                // Databases from before B6 created these indexes without listing them.
                EnsureAuthIndexes();
            }
            ViewQuery = Field.Str(opt.RootElement, "viewQuery");
        }
        return legacy;
    }

    /// <summary>Fills the collection from a row a script's query read (dbx's scan of the columns it has).</summary>
    internal void ScanRow(IReadOnlyDictionary<string, object?> row)
    {
        string Text(string col) => row.TryGetValue(col, out var v) && v is not null ? DbxScan.AsString(v) : "";
        string? Rule(string col) => row.TryGetValue(col, out var v) && v is not null ? DbxScan.AsString(v) : null;
        var system = row.TryGetValue("system", out var s) && s is long n ? n != 0 : Text("system") is "1" or "true";
        ScanRow(Text("id"), Text("name"), Text("type"), system, Text("fields"), Text("indexes"),
            [Rule("listRule"), Rule("viewRule"), Rule("createRule"), Rule("updateRule"), Rule("deleteRule")],
            Text("options"), Text("created"), Text("updated"));
    }

    internal Collection Prepare()
    {
        Columns = [.. Fields];
        // a list with two fields of one name (only possible until it is checked) keeps the first one's column
        var index = new Dictionary<string, int>(Columns.Length, StringComparer.Ordinal);
        for (var i = 0; i < Columns.Length; i++) index.TryAdd(Columns[i].Name, i);
        ColumnIndex = index.ToFrozenDictionary(StringComparer.Ordinal);
        Quoted = Q(Name);
        // A view is read as PocketBase's RecordQuery reads every collection (`view`.*, columns matched by name): its
        // SQL can lose a column its fields still list (SQLite renames a source column inside the view's query). A
        // table always has its fields' columns, so it names them.
        SelectColumns = IsView ? Quoted + ".*" : string.Join(", ", Columns.Select(f => Quoted + "." + Q(f.Name)));
        SelectSql = "SELECT " + SelectColumns + " FROM " + Quoted;
        HookTags = [Name, Id];
        // PocketBase serialises records with alphabetically sorted keys.
        OutputKeys = [.. new[] { "collectionId", "collectionName" }
            // An auth record never shows its password or tokenKey; other password fields show as "" when visible.
            .Concat(Columns.Where(f => !(IsAuth && f.Name is "password" or "tokenKey")).Select(f => f.Name))
            .Order(StringComparer.Ordinal)];
        return this;
    }

    public static string Q(string identifier) => "`" + identifier.Replace("`", "``") + "`";

    /// <summary>A deep copy of this collection (fields included), not shared with the collections cache.</summary>
    public Collection Clone() => CopyWithFields([.. Fields.Select(f => f.Clone())]);

    /// <summary>A copy of this collection with other fields (used when a view's inferred fields change).</summary>
    internal Collection CopyWithFields(List<Field> fields) => new Collection
    {
        Id = Id, Name = Name, Type = Type, System = System, Created = Created, Updated = Updated,
        Fields = fields, Indexes = [.. Indexes], ListRule = ListRule, ViewRule = ViewRule, CreateRule = CreateRule,
        UpdateRule = UpdateRule, DeleteRule = DeleteRule, ViewQuery = ViewQuery, Auth = Auth.Clone(), _stored = _stored,
        AutogeneratedId = AutogeneratedId, IntegrityChecksDisabled = IntegrityChecksDisabled,
    }.Prepare();

    /// <summary>
    /// PocketBase's updateGeneratedIdIfExists: a new collection whose id is still its default one gets the default id
    /// of its current type and name, with 2, 3, ... appended if that is taken, and its index names follow the new id.
    /// </summary>
    internal void UpdateGeneratedIdIfExists(CollectionStore store)
    {
        if (!IsNew || Id.Length == 0 || Id != AutogeneratedId) return;
        var newId = store.NewId(Type, Name);
        if (newId == Id) return;
        for (var i = 0; i < Indexes.Count; i++)
        {
            var parsed = IndexDef.Parse(Indexes[i]);
            var original = parsed.IndexName;
            parsed.IndexName = parsed.IndexName.Replace(Id, newId, StringComparison.Ordinal);
            if (parsed.IndexName != original) Indexes[i] = parsed.Build();
        }
        Id = newId;
    }

    /// <summary>PocketBase's initDefaultFields: the id field first, then (for auth collections) the auth system fields.</summary>
    internal void EnsureSystemFields()
    {
        if (IsView) return;
        // A field of the name but another type counts as missing, as PocketBase's GetByName(...).(*TextField) does.
        if (Fields.FirstOrDefault(f => f.Name == "id" && f.Type == "text") is { } id)
        {
            (id.System, id.Required, id.PrimaryKey, id.Hidden) = (true, true, true, false);
            if (id.Pattern.Length == 0) id.Pattern = RecordValidation.DefaultIdPattern;
        }
        else Fields.Insert(0, IdField());
        // PocketBase's initDefaultFields adds each auth field it doesn't find by name and type through FieldsList.Add
        // without an id: it replaces a field of that name in place (keeping its id), or goes at the end with the type
        // plus the CRC-32 of its name (made unique). One it finds keeps its settings but the system ones.
        if (!IsAuth) return;
        foreach (var f in AuthSystemFields())
        {
            if (Fields.FirstOrDefault(x => x.Name == f.Name && x.Type == f.Type) is not { } given)
            {
                f.Id = "";
                CollectionJson.AddField(Fields, -1, f);
                continue;
            }
            given.System = true;
            switch (f.Name)
            {
                case "password" or "tokenKey": (given.Hidden, given.Required) = (true, true); break;
                case "email": given.Hidden = false; break;
            }
        }
    }

    /// <summary>
    /// PocketBase's initTokenKeyField/initEmailField index part: an auth collection always has a single-column UNIQUE
    /// index on tokenKey and on email, added to its index list when missing.
    /// </summary>
    internal void EnsureAuthIndexes()
    {
        if (!IsAuth) return;
        if (IndexDef.FindSingleColumnUnique(Indexes, "tokenKey") is null)
            Indexes.Add($"CREATE UNIQUE INDEX `{FieldIndexName("tokenKey")}` ON `{Name}` (`tokenKey`)");
        if (IndexDef.FindSingleColumnUnique(Indexes, "email") is null)
            Indexes.Add($"CREATE UNIQUE INDEX `{FieldIndexName("email")}` ON `{Name}` (`email`) WHERE `email` != ''");
    }

    // PocketBase's fieldIndexName: "idx_<field>_" and the id, else the name, else a random 10 characters; 64 at most.
    private string FieldIndexName(string field)
    {
        var name = "idx_" + field + "_" + (Id.Length > 0 ? Id : Name.Length > 0 ? Name : Ids.NewId(10));
        return name.Length > 64 ? name[..64] : name;
    }

    /// <summary>PocketBase's onCollectionSave index step: an index written for another table name is rebuilt for this one.</summary>
    internal void NormalizeIndexTables()
    {
        for (var i = 0; i < Indexes.Count; i++)
        {
            var parsed = IndexDef.Parse(Indexes[i]);
            if (parsed.TableName == Name) continue;
            parsed.TableName = Name;
            var rebuilt = parsed.Build();
            if (rebuilt.Length > 0) Indexes[i] = rebuilt;
        }
    }

    public Field? GetField(string name) => ColumnIndex.TryGetValue(name, out var i) ? Columns[i] : null;

    /// <summary>The <c>fields</c> column: the fields list's JSON, escaped as Go's json v2 escapes it.</summary>
    internal string FieldsJson() => Json.Write(w =>
    {
        w.WriteStartArray();
        foreach (var f in Fields) f.Write(w);
        w.WriteEndArray();
    });

    /// <summary>The <c>indexes</c> column: the indexes as a JSON array of strings (Go's json v2).</summary>
    internal string IndexesJson() => Json.Write(w =>
    {
        w.WriteStartArray();
        foreach (var i in Indexes) w.WriteStringValue(i);
        w.WriteEndArray();
    });

    /// <summary>What a script put in <c>rawOptions</c> (PocketBase's RawOptions, which saving doesn't read).</summary>
    internal GoJsonRaw? RawOptionsSet;

    /// <summary>PocketBase's RawOptions: the <c>options</c> column of a stored collection, nil for a new one.</summary>
    internal GoJsonRaw RawOptions => RawOptionsSet ?? new GoJsonRaw(IsNew ? null : OptionsJson());

    /// <summary>The <c>options</c> column, as PocketBase stores it: an auth collection's options with their secrets, a view's query.</summary>
    internal string OptionsJson() => Json.Write(w =>
    {
        w.WriteStartObject();
        if (IsAuth) Auth.Write(w, includeSecrets: true);
        if (IsView) w.WriteString("viewQuery", ViewQuery);
        w.WriteEndObject();
    });

    internal string CreateTableSql()
    {
        // PocketBase's SyncRecordTableSchema creates the table with dbx's CreateTable, which sorts the column names
        var cols = new List<(string Name, string Type)> { ("id", Field.PrimaryKeyType) };
        foreach (var f in Fields.Where(f => f.Name != "id")) cols.Add((f.Name, f.SqlType));
        cols.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
        var sb = new StringBuilder("CREATE TABLE ").Append(Quoted).Append(" (");
        for (var i = 0; i < cols.Count; i++)
        {
            if (i > 0) sb.Append(", ");
            sb.Append(Q(cols[i].Name)).Append(' ').Append(cols[i].Type);
        }
        sb.Append(')');
        return sb.ToString();
    }

    /// <summary>The API form, in PocketBase's key order (its Go struct order: base fields, then the type's options).</summary>
    internal void Write(Utf8JsonWriter w, bool includeSecrets = false)
    {
        w.WriteStartObject();
        w.WriteString("id", Id);
        WriteRule(w, "listRule", ListRule);
        WriteRule(w, "viewRule", ViewRule);
        WriteRule(w, "createRule", CreateRule);
        WriteRule(w, "updateRule", UpdateRule);
        WriteRule(w, "deleteRule", DeleteRule);
        w.WriteString("name", Name);
        w.WriteString("type", Type);
        w.WriteStartArray("fields");
        foreach (var f in Fields) f.Write(w);
        w.WriteEndArray();
        w.WriteStartArray("indexes");
        foreach (var i in Indexes) w.WriteStringValue(i);
        w.WriteEndArray();
        w.WriteString("created", Created);
        w.WriteString("updated", Updated);
        w.WriteBoolean("system", System);
        if (IsView) w.WriteString("viewQuery", ViewQuery);
        if (IsAuth) Auth.Write(w, includeSecrets);
        w.WriteEndObject();
    }

    private static void WriteRule(Utf8JsonWriter w, string name, string? rule)
    {
        if (rule is null) w.WriteNull(name);
        else w.WriteString(name, rule);
    }

    internal static Field IdField() => new()
    {
        Id = "text3208210256", Name = "id", Type = "text", System = true, Required = true, PrimaryKey = true,
        Min = 15, Max = 15, Pattern = "^[a-z0-9]+$", AutogeneratePattern = "[a-z0-9]{15}",
    };

    internal static List<Field> AuthSystemFields() =>
    [
        new() { Id = "password901924565", Name = "password", Type = "password", System = true, Hidden = true, Required = true, Min = 8 },
        new() { Id = "text2504183744", Name = "tokenKey", Type = "text", System = true, Hidden = true, Required = true, Min = 30, Max = 60, AutogeneratePattern = "[a-zA-Z0-9]{50}" },
        new() { Id = "email3885137012", Name = "email", Type = "email", System = true, Required = true },
        new() { Id = "bool1547992806", Name = "emailVisibility", Type = "bool", System = true },
        new() { Id = "bool256245529", Name = "verified", Type = "bool", System = true },
    ];
}

/// <summary>In-memory cache of collection definitions, persisted in the `_collections` table.</summary>
internal sealed class CollectionStore(Db db)
{
    /// <summary>
    /// The cached collections in their table's row order, with lookups by id (exact) and by name (ignoring case; the
    /// first in row order when two names differ only in case, which only an old database can hold).
    /// </summary>
    private sealed class Cache
    {
        public readonly List<Collection> Ordered = [];
        public readonly Dictionary<string, int> ById = new(StringComparer.Ordinal);
        public readonly Dictionary<string, int> ByName = new(StringComparer.OrdinalIgnoreCase);

        public Cache(IEnumerable<Collection> rowOrder)
        {
            foreach (var c in rowOrder)
            {
                var i = Ordered.Count;
                Ordered.Add(c);
                ById.TryAdd(c.Id, i);
                ByName.TryAdd(c.Name, i);
            }
        }
    }

    private volatile Cache _cache = new([]);

    /// <summary>Every collection in its table's row order, as a query without ORDER BY gives them.</summary>
    public IReadOnlyList<Collection> InTableOrder => _cache.Ordered;

    public IEnumerable<Collection> All => _cache.Ordered.OrderBy(c => c.Created, StringComparer.Ordinal).ThenBy(c => c.Name, StringComparer.Ordinal);

    /// <summary>
    /// PocketBase's FindCachedCollectionByNameOrId: the first collection, in row order, whose id is
    /// <paramref name="idOrName"/> or whose name is <paramref name="idOrName"/> ignoring case ("POSTS" finds "posts").
    /// </summary>
    public Collection? Find(string idOrName)
    {
        var cache = _cache;
        var byId = cache.ById.TryGetValue(idOrName, out var i) ? i : int.MaxValue;
        var byName = cache.ByName.TryGetValue(idOrName, out var n) ? n : int.MaxValue;
        var first = Math.Min(byId, byName);
        return first == int.MaxValue ? null : cache.Ordered[first];
    }

    public Collection Get(string idOrName) => Find(idOrName) ?? throw ApiException.CollectionNotFound();

    /// <summary>For /api/collections/{c}/records routes, where PocketBase answers "Missing collection context.".</summary>
    public Collection GetForRecords(string idOrName) => Find(idOrName) ?? throw ApiException.CollectionNotFound("Missing collection context.");

    /// <summary>
    /// Creates the `_collections` table when missing and loads the cache. The system collections come next, from
    /// <see cref="EnsureSystemCollectionsAsync"/>, once the app is attached (they are saved through its model layer).
    /// </summary>
    public void Initialize()
    {
        SystemTables.EnsureCollections(db);
        Load();
    }

    /// <summary>
    /// PocketBase's init migration: its auth-support collections (_mfas, _otps, _externalAuths, _authOrigins) first,
    /// then _superusers and users, each created when missing. They are saved through the model layer, so a developer's
    /// collection hooks see them, as in PocketBase. A database from before task B7, or a restored backup of one, gets
    /// the auth-support collections here.
    /// </summary>
    internal async Task EnsureSystemCollectionsAsync(SmrutiApp app)
    {
        var next = Clock();
        foreach (var c in AuthRecords.Definitions(next))
            if (Find(c.Id) is null) await app.SaveNoValidateAsync(c);
        if (Find(Collection.SuperusersId) is not null) return;
        var now = next();
        await app.SaveNoValidateAsync(new Collection
        {
            Id = Collection.SuperusersId, Name = "_superusers", Type = "auth", System = true, Created = now, Updated = now,
            Auth = SuperusersDefaults(),
            Fields = [Collection.IdField(), .. Collection.AuthSystemFields(), .. AutodateFields(system: true)],
        });
        now = next();
        await app.SaveNoValidateAsync(new Collection
        {
            Id = Collection.UsersId, Name = "users", Type = "auth", Created = now, Updated = now,
            ListRule = "id = @request.auth.id", ViewRule = "id = @request.auth.id", CreateRule = "",
            UpdateRule = "id = @request.auth.id", DeleteRule = "id = @request.auth.id",
            Auth = UsersDefaults(),
            Fields =
            [
                Collection.IdField(), .. Collection.AuthSystemFields(),
                new Field { Id = "text1579384326", Name = "name", Type = "text", Max = 255 },
                new Field { Id = "file376926767", Name = "avatar", Type = "file", MaxSelect = 1,
                    MimeTypes = ["image/jpeg", "image/png", "image/svg+xml", "image/gif", "image/webp"] },
                .. AutodateFields(),
            ],
        });
    }

    /// <summary>Timestamps one millisecond apart, so the collections list (sorted by created) keeps PocketBase's creation order.</summary>
    private static Func<string> Clock()
    {
        var clock = DateTime.UtcNow;
        return () =>
        {
            var at = Ids.Format(clock);
            clock = clock.AddMilliseconds(1);
            return at;
        };
    }

    /// <summary>PocketBase's init migration: superuser tokens last one day.</summary>
    private static AuthOptions SuperusersDefaults() => new() { AuthToken = TokenConfig.New(86400) };

    /// <summary>PocketBase's init migration: OAuth2 fills the users' name and avatar.</summary>
    private static AuthOptions UsersDefaults() => new() { MappedName = "name", MappedAvatarUrl = "avatar" };

    /// <summary>The created and updated fields; PocketBase marks them as system fields only in _superusers.</summary>
    public static List<Field> AutodateFields(bool system = false) =>
    [
        new() { Id = "autodate2990389176", Name = "created", Type = "autodate", OnCreate = true, System = system },
        new() { Id = "autodate3332085495", Name = "updated", Type = "autodate", OnCreate = true, OnUpdate = true, System = system },
    ];

    /// <summary>
    /// Re-reads every collection and swaps the cache in one step (PocketBase's ReloadCachedCollections): after every
    /// collection save or delete, and after a restore. Inside a transaction it reads the transaction's own state.
    /// </summary>
    public void Reload() => _cache = new Cache(ReadAll());

    private void Load() => Reload();

    private List<Collection> ReadAll()
    {
        var all = new List<Collection>();
        var converted = new List<Collection>();
        using (var lease = db.Read())
        using (var cmd = Db.Command(lease.Connection, null,
            "SELECT id, name, type, system, fields, indexes, listRule, viewRule, createRule, updateRule, deleteRule, options, created, updated FROM `_collections` ORDER BY rowid"))
        using (var r = cmd.ExecuteReader())
        while (r.Read())
        {
            var c = new Collection();
            if (c.ScanRow(r.GetString(0), r.GetString(1), r.GetString(2), r.GetBoolean(3), r.GetString(4), r.GetString(5),
                [r.IsDBNull(6) ? null : r.GetString(6), r.IsDBNull(7) ? null : r.GetString(7), r.IsDBNull(8) ? null : r.GetString(8),
                 r.IsDBNull(9) ? null : r.GetString(9), r.IsDBNull(10) ? null : r.GetString(10)],
                r.GetString(11), r.GetString(12), r.GetString(13)))
                converted.Add(c);
            c.MarkAsNotNew();
            all.Add(c.Prepare());
        }
        SaveConverted(converted);
        return all;
    }

    /// <summary>
    /// Auth options stored before B6 ({authSecret, authDuration, manageRule}) are converted when read, which gives
    /// the other token types new random secrets. They are saved once in PocketBase's format, so those secrets (and
    /// the auth indexes now listed) stay the same across restarts.
    /// </summary>
    private void SaveConverted(List<Collection> converted)
    {
        if (converted.Count == 0) return;
        db.WriteAsync((conn, tx) =>
        {
            foreach (var c in converted) SaveRow(conn, tx, c);
            return 0;
        }).GetAwaiter().GetResult();
    }

    /// <summary>PocketBase's default collection id: "pbc_" + CRC-32 of type and name, with 2, 3, ... appended if taken.</summary>
    public string NewId(string type, string name)
    {
        var id = "pbc_" + Field.Crc32(type + name);
        for (var i = 2; i < 1000 && Find(id) is { } taken && taken.Id == id; i++) id = "pbc_" + Field.Crc32(type + name) + i.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return id;
    }

    /// <summary>
    /// Checks a view query the way PocketBase's collection validator does, without changing anything: the fields it
    /// would get (possibly partial), why they couldn't be built, and the dry run's verdict (null = usable).
    /// </summary>
    public Task<(List<Field> Fields, string? FieldsError, string? QueryError)> InspectViewAsync(string query) => db.WriteAsync((conn, tx) =>
    {
        var fields = Views.CreateFields(conn, tx, this, query, out var fieldsError);
        var queryError = Views.DryRun(conn, tx, this, query);
        return (fields, fieldsError, queryError);
    });

    /// <summary>A view query's fields as PocketBase's CreateViewFields infers them, or why they can't be.</summary>
    internal Task<(List<Field> Fields, string? Error)> CreateViewFieldsAsync(string query) => db.WriteAsync((conn, tx) =>
    {
        var fields = Views.CreateFields(conn, tx, this, query, out var error);
        return (fields, error);
    });

    // ---- The model layer's final writes (SmrutiApp.Models.cs) and the table work of the collection system handlers
    // (SmrutiApp.CollectionHooks.cs). Inside a transaction each joins it. ----

    internal Task InsertRowAsync(Collection c) => db.WriteAsync((conn, tx) =>
    {
        SaveRow(conn, tx, c, insert: true);
        return 0;
    });

    internal Task UpdateRowAsync(Collection c) => db.WriteAsync((conn, tx) =>
    {
        SaveRow(conn, tx, c, insert: false);
        return 0;
    });

    internal Task DeleteRowAsync(Collection c) => db.WriteAsync((conn, tx) =>
    {
        using var cmd = Db.Command(conn, tx, "DELETE FROM `_collections` WHERE id = $id");
        cmd.Parameters.AddWithValue("$id", c.Id);
        cmd.ExecuteNonQuery();
        return 0;
    });

    /// <summary>
    /// PocketBase's SaveView: (re)creates a view collection's SQL view from its query, with the id normalised; a
    /// renamed view's old one is dropped first.
    /// </summary>
    internal Task SaveViewAsync(Collection c, Collection? old) => db.WriteAsync((conn, tx) =>
    {
        if (old is not null && old.Name != c.Name) Views.Delete(conn, tx, old.Name);
        Views.Save(conn, tx, c.Name, Views.NormalizeId(conn, tx, c.ViewQuery));
        return 0;
    });

    /// <summary>PocketBase's DeleteView or DeleteTable for a deleted collection.</summary>
    internal Task DropAsync(Collection c) => db.WriteAsync((conn, tx) =>
    {
        if (c.IsView) Views.Delete(conn, tx, c.Name);
        else Exec(conn, tx, $"DROP TABLE {c.Quoted}");
        return 0;
    });

    /// <summary>
    /// PocketBase's SyncRecordTableSchema. A new collection (or one whose table is missing) gets its table and indexes.
    /// A changed one: when its name (other than in letter case), fields or indexes changed, the old indexes are dropped
    /// by name; the table is renamed; the columns of removed fields (matched by field id) are dropped; new and renamed
    /// fields get their columns under a temporary name first, so names can be swapped or reused, then their own names;
    /// a select, file or relation field that switches between one and many values has its values converted; and the
    /// indexes are created again. An index that can't be created fails the save as <c>indexes.{i}</c>.
    /// </summary>
    internal Task SyncRecordTableAsync(Collection c, Collection? old) => db.WriteAsync((conn, tx) =>
    {
        if (c.IsView) return 0;
        if (old is null || !HasTable(conn, tx, old.Name))
        {
            Exec(conn, tx, c.CreateTableSql());
            CreateIndexes(conn, tx, c);
            return 0;
        }

        var table = c.Name;
        var needTableRename = !string.Equals(old.Name, table, StringComparison.OrdinalIgnoreCase);
        var needIndexesUpdate = needTableRename
            || FieldsJson(old.Fields) != FieldsJson(c.Fields)
            || !old.Indexes.SequenceEqual(c.Indexes, StringComparer.Ordinal);
        if (needIndexesUpdate) DropIndexes(conn, tx, old);
        if (needTableRename) Exec(conn, tx, $"ALTER TABLE {Collection.Q(old.Name)} RENAME TO {Collection.Q(table)}");

        // deleted columns
        foreach (var oldField in old.Fields)
        {
            if (c.Fields.Any(f => f.Id == oldField.Id)) continue;
            try { Exec(conn, tx, $"ALTER TABLE {Collection.Q(table)} DROP COLUMN {Collection.Q(oldField.Name)}"); }
            catch (SqliteException ex) { throw new TableSyncException($"failed to drop column {oldField.Name} - {Views.SqliteMessage(ex)}", ex); }
        }

        // new or renamed columns, through a temporary name (Go's map order for the final renames is random)
        var toRename = new List<(string Temp, string Name)>();
        foreach (var f in c.Fields)
        {
            var oldField = old.Fields.FirstOrDefault(o => o.Id == f.Id);
            if (oldField is null)
            {
                var temp = f.Name + Ids.NewSecret(5);
                toRename.Add((temp, f.Name));
                try { Exec(conn, tx, $"ALTER TABLE {Collection.Q(table)} ADD COLUMN {Collection.Q(temp)} {f.SqlType}"); }
                catch (SqliteException ex) { throw new TableSyncException($"failed to add column {f.Name} - {Views.SqliteMessage(ex)}", ex); }
            }
            else if (oldField.Name != f.Name)
            {
                var temp = f.Name + Ids.NewSecret(5);
                toRename.Add((temp, f.Name));
                try { Exec(conn, tx, $"ALTER TABLE {Collection.Q(table)} RENAME COLUMN {Collection.Q(oldField.Name)} TO {Collection.Q(temp)}"); }
                catch (SqliteException ex) { throw new TableSyncException($"failed to rename column {oldField.Name} - {Views.SqliteMessage(ex)}", ex); }
            }
        }
        foreach (var (temp, name) in toRename)
            Exec(conn, tx, $"ALTER TABLE {Collection.Q(table)} RENAME COLUMN {Collection.Q(temp)} TO {Collection.Q(name)}");

        NormalizeSingleVsMultiple(conn, tx, c, old);

        if (needIndexesUpdate) CreateIndexes(conn, tx, c);
        return 0;
    });

    // PocketBase's normalizeSingleVsMultipleFieldChanges: a field that switches between one and many values gets a new
    // column of its new type, with the old values converted (one value becomes a one-item array; many keep the last).
    // The views are dropped while the columns change and created again from their SQL.
    private static void NormalizeSingleVsMultiple(SqliteConnection conn, SqliteTransaction tx, Collection c, Collection old)
    {
        foreach (var f in c.Fields)
        {
            var wasMultiple = old.Fields.FirstOrDefault(o => o.Id == f.Id)?.IsMulti ?? false;
            if (wasMultiple == f.IsMulti) continue;

            var views = new List<(string Name, string Sql)>();
            using (var cmd = Db.Command(conn, tx, "SELECT name, sql FROM sqlite_master WHERE sql is not null AND type = 'view'"))
            using (var r = cmd.ExecuteReader())
                while (r.Read()) views.Add((r.GetString(0), r.GetString(1)));
            foreach (var (name, _) in views) Views.Delete(conn, tx, name);

            var table = Collection.Q(c.Name);
            var column = Collection.Q(f.Name);
            var oldTemp = Collection.Q("_" + f.Name + Ids.NewSecret(5));
            Exec(conn, tx, $"ALTER TABLE {table} RENAME COLUMN {column} TO {oldTemp}");
            Exec(conn, tx, $"ALTER TABLE {table} ADD COLUMN {column} {f.SqlType}");
            Exec(conn, tx, !wasMultiple
                ? $"UPDATE {table} set {column} = (CASE WHEN COALESCE({oldTemp}, '') = '' THEN '[]' ELSE (CASE WHEN json_valid({oldTemp}) AND json_type({oldTemp}) == 'array' THEN {oldTemp} ELSE json_array({oldTemp}) END) END)"
                : $"UPDATE {table} set {column} = (CASE WHEN COALESCE({oldTemp}, '[]') = '[]' THEN '' ELSE (CASE WHEN json_valid({oldTemp}) AND json_type({oldTemp}) == 'array' THEN COALESCE(json_extract({oldTemp}, '$[#-1]'), '') ELSE {oldTemp} END) END)");
            Exec(conn, tx, $"ALTER TABLE {table} DROP COLUMN {oldTemp}");
            foreach (var (_, sql) in views) Exec(conn, tx, sql);
        }
    }

    // PocketBase's HasTable: a table or view of that name in any case.
    private static bool HasTable(SqliteConnection conn, SqliteTransaction tx, string name)
    {
        using var cmd = Db.Command(conn, tx, "SELECT (1) FROM sqlite_schema WHERE type IN ('table', 'view') AND LOWER(name)=LOWER($name) LIMIT 1");
        cmd.Parameters.AddWithValue("$name", name);
        return cmd.ExecuteScalar() is long exists && exists > 0;
    }

    // The fields as PocketBase's FieldsList.String() compares them (their JSON, ids included).
    private static string FieldsJson(List<Field> fields) => Json.Write(w =>
    {
        w.WriteStartArray();
        foreach (var f in fields) f.Write(w);
        w.WriteEndArray();
    });

    // PocketBase's dropCollectionIndexes.
    private static void DropIndexes(SqliteConnection conn, SqliteTransaction tx, Collection c)
    {
        foreach (var raw in c.Indexes)
        {
            var name = IndexDef.Parse(raw).IndexName;
            if (name.Length == 0) throw new TableSyncException("failed to dop index - missing index name: " + raw, null);
            Exec(conn, tx, "DROP INDEX IF EXISTS " + Collection.Q(name));
        }
    }

    /// <summary>
    /// Other collections (views included) with a relation field pointing at <paramref name="c"/>: PocketBase's
    /// FindCollectionReferences, which refuses the delete while any exist. A self-relation doesn't count.
    /// </summary>
    public List<Collection> References(Collection c) =>
        All.Where(o => o.Id != c.Id && o.Fields.Any(f => f.Type == "relation" && f.CollectionId == c.Id)).ToList();

    /// <summary>PocketBase's collectionDelete message: it names the referencing collections when there are any.</summary>
    public string DeleteFailedMessage(Collection c)
    {
        var refs = References(c);
        return refs.Count == 0 ? "Failed to delete collection." :
            "Failed to delete collection probably due to existing reference in " + string.Join(", ", refs.Select(r => r.Name)) + ".";
    }

    internal static string FieldsJsonWithoutIds(List<Field> fields) => Json.Write(w =>
    {
        w.WriteStartArray();
        foreach (var f in fields)
        {
            var clone = f.Clone();
            clone.Id = "";
            clone.Write(w);
        }
        w.WriteEndArray();
    });

    /// <summary>
    /// PocketBase's createCollectionIndexes: each index is rebuilt for the collection's table and created; one that isn't
    /// a valid CREATE INDEX statement or can't be created is reported as indexes.{i} (the write transaction then rolls
    /// back).
    /// </summary>
    private static void CreateIndexes(SqliteConnection conn, SqliteTransaction tx, Collection c)
    {
        var errors = new ErrorTree();
        for (var i = 0; i < c.Indexes.Count; i++)
        {
            var key = i.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var parsed = IndexDef.Parse(c.Indexes[i]);
            parsed.TableName = c.Name;
            // one statement only (PocketBase's driver runs the first; Microsoft.Data.Sqlite would run them all)
            var sql = parsed.Build();
            if (!parsed.IsValid || sql.Contains(';'))
            {
                errors.Child("indexes").Add(key, ("validation_invalid_index_expression", "Invalid CREATE INDEX expression."));
                continue;
            }
            try { Exec(conn, tx, sql); }
            catch (SqliteException ex)
            {
                var text = $"Failed to create index {parsed.IndexName} - {Views.SqliteMessage(ex)}.";
                errors.Child("indexes").Add(key, new FieldError("validation_invalid_index_expression", text) { GoText = text });
            }
        }
        if (!errors.IsEmpty) throw new ValidationException(errors);
    }

    private static void Exec(SqliteConnection conn, SqliteTransaction tx, string sql)
    {
        using var cmd = Db.Command(conn, tx, sql);
        cmd.ExecuteNonQuery();
    }

    /// <summary>Writes a collection's row: a plain insert for a new collection (a taken id or name fails it), otherwise an upsert.</summary>
    private static void SaveRow(SqliteConnection conn, SqliteTransaction tx, Collection c, bool insert = false)
    {
        const string Insert = """
            INSERT INTO `_collections` (id, name, type, system, fields, indexes, listRule, viewRule, createRule, updateRule, deleteRule, options, created, updated)
            VALUES ($id, $name, $type, $system, $fields, $indexes, $l, $v, $c, $u, $d, $options, $created, $updated)
            """;
        using var cmd = Db.Command(conn, tx, insert ? Insert : Insert + """

            ON CONFLICT(id) DO UPDATE SET name=excluded.name, fields=excluded.fields, indexes=excluded.indexes,
              listRule=excluded.listRule, viewRule=excluded.viewRule, createRule=excluded.createRule,
              updateRule=excluded.updateRule, deleteRule=excluded.deleteRule, options=excluded.options, updated=excluded.updated
            """);
        cmd.Parameters.AddWithValue("$id", c.Id);
        cmd.Parameters.AddWithValue("$name", c.Name);
        cmd.Parameters.AddWithValue("$type", c.Type);
        cmd.Parameters.AddWithValue("$system", c.System);
        cmd.Parameters.AddWithValue("$fields", c.FieldsJson());
        cmd.Parameters.AddWithValue("$indexes", c.IndexesJson());
        cmd.Parameters.AddWithValue("$l", (object?)c.ListRule ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$v", (object?)c.ViewRule ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$c", (object?)c.CreateRule ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$u", (object?)c.UpdateRule ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$d", (object?)c.DeleteRule ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$options", c.OptionsJson());
        cmd.Parameters.AddWithValue("$created", c.Created);
        cmd.Parameters.AddWithValue("$updated", c.Updated);
        cmd.ExecuteNonQuery();
    }
}

/// <summary>JSON as PocketBase writes it (<see cref="GoJsonEncoder"/>), compact, in the order it is written.</summary>
internal static class Json
{
    /// <summary>
    /// How deep JSON may be nested: Go's limit (jsontext's maxNestingDepth). .NET's own default is 64 levels, which a
    /// JSON field's value may pass, so stored and sent JSON is parsed with <see cref="Parse(string)"/>.
    /// </summary>
    public const int MaxDepth = 10_000;

    public static readonly JsonDocumentOptions DeepOptions = new() { MaxDepth = MaxDepth };

    public static JsonDocument Parse(string json) => JsonDocument.Parse(json, DeepOptions);

    public static JsonDocument Parse(ReadOnlyMemory<byte> json) => JsonDocument.Parse(json, DeepOptions);

    /// <summary>A JSON node's text, as deep as Go allows (<c>ToJsonString</c> stops at 1,000 levels).</summary>
    public static string Write(System.Text.Json.Nodes.JsonNode node) => Write(w => node.WriteTo(w));

    public static string Write(Action<Utf8JsonWriter> write) => Encoding.UTF8.GetString(Buffer(write).WrittenSpan);

    public static byte[] WriteBytes(Action<Utf8JsonWriter> write) => Buffer(write).WrittenSpan.ToArray();

    private static System.Buffers.ArrayBufferWriter<byte> Buffer(Action<Utf8JsonWriter> write)
    {
        var buffer = new System.Buffers.ArrayBufferWriter<byte>(512);
        using (var w = new Utf8JsonWriter(buffer, GoJsonEncoder.Options)) write(w);
        return buffer;
    }
}

/// <summary>A step of the record table sync that failed, with Go's wrapped error text.</summary>
internal sealed class TableSyncException(string message, Exception? inner) : Exception(message, inner);
