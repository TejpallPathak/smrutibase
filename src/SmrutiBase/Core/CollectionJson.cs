using System.Globalization;
using System.Text.Json;

namespace SmrutiBase;

/// <summary>
/// A collection decoded from JSON as PocketBase decodes one (core.Collection's UnmarshalJSON, FieldsList's
/// UnmarshalJSON and add): used by the collections import and by the JavaScript plugin's <c>unmarshal</c>,
/// <c>new Collection(data)</c> and <c>FieldsList</c>. Values of the wrong type fail with Go's json v2 error text.
/// </summary>
internal static class CollectionJson
{
    /// <summary>PocketBase's field types (core.Fields).</summary>
    public static readonly HashSet<string> FieldTypes = new(StringComparer.Ordinal)
        { "autodate", "bool", "date", "editor", "email", "file", "geoPoint", "json", "number", "password", "relation", "select", "text", "url" };

    private static readonly GoShape EmailTemplate = GoShape.Struct("core.EmailTemplate", ("subject", GoShape.String), ("body", GoShape.String));
    private static readonly GoShape TokenConfig = GoShape.Struct("core.TokenConfig", ("secret", GoShape.String), ("duration", GoShape.Int64));

    // A field of the list: fieldWithType's UnmarshalJSON reads its type, refuses a type that isn't one of PocketBase's
    // (core.Fields), then reads the field itself, each with json v2's default options, so only exact names match. The
    // common members are checked here; each type's own options are read by Field.Read.
    private static readonly GoShape OnlyFieldType = GoShape.Struct("core.onlyFieldType", ("type", GoShape.String));
    private static readonly GoShape FieldCommon = GoShape.Struct("core.Field",
        ("id", GoShape.String), ("name", GoShape.String), ("system", GoShape.Bool), ("hidden", GoShape.Bool), ("presentable", GoShape.Bool));
    private static readonly GoShape FieldWithType = GoShape.Custom("core.fieldWithType", e =>
        OnlyFieldType.Check(e, exactNames: true) is { } typeError ? "failed to unmarshal field type: " + typeError
        : e.ValueKind != JsonValueKind.Object || !e.TryGetProperty("type", out var t) || t.ValueKind != JsonValueKind.String || !FieldTypes.Contains(t.GetString()!)
            ? "missing or unknown field type in " + e.GetRawText()
        : FieldShapes![t.GetString()!].Check(e, exactNames: true) is { } fieldError ? "failed to unmarshal field: " + fieldError
        : null);

    // types.DateTime's UnmarshalJSON reads a string (null is the zero time) and ignores what it can't parse.
    private static readonly GoShape DateTimeShape = GoShape.String;

    // Each field type's struct (core/field_*.go), with the common members first: a member of the wrong type fails.
    private static readonly Dictionary<string, GoShape> FieldShapes = new Dictionary<string, (string Go, (string, GoShape)[] Own)>(StringComparer.Ordinal)
    {
        ["text"] = ("core.TextField", [("help", GoShape.String), ("min", GoShape.Int), ("max", GoShape.Int), ("pattern", GoShape.String),
            ("autogeneratePattern", GoShape.String), ("required", GoShape.Bool), ("primaryKey", GoShape.Bool)]),
        ["number"] = ("core.NumberField", [("help", GoShape.String), ("min", GoShape.Float64), ("max", GoShape.Float64), ("onlyInt", GoShape.Bool), ("required", GoShape.Bool)]),
        ["bool"] = ("core.BoolField", [("help", GoShape.String), ("required", GoShape.Bool)]),
        ["email"] = ("core.EmailField", [("help", GoShape.String), ("exceptDomains", GoShape.Slice(GoShape.String)), ("onlyDomains", GoShape.Slice(GoShape.String)), ("required", GoShape.Bool)]),
        ["url"] = ("core.URLField", [("help", GoShape.String), ("exceptDomains", GoShape.Slice(GoShape.String)), ("onlyDomains", GoShape.Slice(GoShape.String)), ("required", GoShape.Bool)]),
        ["editor"] = ("core.EditorField", [("help", GoShape.String), ("maxSize", GoShape.Int64), ("convertURLs", GoShape.Bool), ("required", GoShape.Bool)]),
        ["date"] = ("core.DateField", [("help", GoShape.String), ("min", DateTimeShape), ("max", DateTimeShape), ("required", GoShape.Bool)]),
        ["autodate"] = ("core.AutodateField", [("onCreate", GoShape.Bool), ("onUpdate", GoShape.Bool)]),
        ["select"] = ("core.SelectField", [("help", GoShape.String), ("values", GoShape.Slice(GoShape.String)), ("maxSelect", GoShape.Int), ("required", GoShape.Bool)]),
        ["json"] = ("core.JSONField", [("help", GoShape.String), ("maxSize", GoShape.Int64), ("required", GoShape.Bool)]),
        ["file"] = ("core.FileField", [("help", GoShape.String), ("maxSize", GoShape.Int64), ("maxSelect", GoShape.Int), ("mimeTypes", GoShape.Slice(GoShape.String)),
            ("thumbs", GoShape.Slice(GoShape.String)), ("protected", GoShape.Bool), ("required", GoShape.Bool)]),
        ["relation"] = ("core.RelationField", [("help", GoShape.String), ("collectionId", GoShape.String), ("cascadeDelete", GoShape.Bool), ("minSelect", GoShape.Int),
            ("maxSelect", GoShape.Int), ("required", GoShape.Bool)]),
        ["password"] = ("core.PasswordField", [("help", GoShape.String), ("pattern", GoShape.String), ("min", GoShape.Int), ("max", GoShape.Int), ("cost", GoShape.Int), ("required", GoShape.Bool)]),
        ["geoPoint"] = ("core.GeoPointField", [("help", GoShape.String), ("required", GoShape.Bool)]),
    }.ToDictionary(p => p.Key, p => GoShape.Struct(p.Value.Go, [.. FieldCommon.Fields, .. p.Value.Own]), StringComparer.Ordinal);

    /// <summary>core.FieldsList as its UnmarshalJSON decodes it.</summary>
    public static readonly GoShape FieldsForm = GoShape.Slice(FieldWithType);

    /// <summary>The struct of a field type (core.TextField, ...).</summary>
    public static GoShape FieldForm(string type) => FieldShapes[type];

    /// <summary>core.OAuth2Config as its UnmarshalJSON decodes it.</summary>
    public static readonly GoShape OAuth2Form = GoShape.Struct("core.alias",
        ("providers", GoShape.Slice(GoShape.Struct("core.OAuth2ProviderConfig",
            ("pkce", GoShape.Bool), ("name", GoShape.String), ("clientId", GoShape.String), ("clientSecret", GoShape.String),
            ("authURL", GoShape.String), ("tokenURL", GoShape.String), ("userInfoURL", GoShape.String),
            ("displayName", GoShape.String), ("extra", GoShape.MapAny)))),
        ("mappedFields", GoShape.Struct("core.OAuth2KnownFields",
            ("id", GoShape.String), ("name", GoShape.String), ("username", GoShape.String), ("avatarURL", GoShape.String))),
        ("enabled", GoShape.Bool));

    /// <summary>
    /// The collection as PocketBase decodes JSON onto it: core.Collection's UnmarshalJSON decodes into its alias type
    /// with json v2's default options, so only exact member names match (an `APP_NAME`-style name is ignored).
    /// </summary>
    public static readonly GoShape CollectionForm = GoShape.Struct("core.alias",
        ("id", GoShape.String),
        ("listRule", GoShape.String), ("viewRule", GoShape.String), ("createRule", GoShape.String),
        ("updateRule", GoShape.String), ("deleteRule", GoShape.String),
        ("name", GoShape.String), ("type", GoShape.String),
        ("fields", FieldsForm), ("indexes", GoShape.Slice(GoShape.String, "types.JSONArray[string]")),
        ("created", GoShape.String), ("updated", GoShape.String), ("system", GoShape.Bool),
        ("authRule", GoShape.String), ("manageRule", GoShape.String),
        ("authAlert", GoShape.Struct("core.AuthAlertConfig", ("enabled", GoShape.Bool), ("emailTemplate", EmailTemplate))),
        ("oauth2", OAuth2Form),
        ("passwordAuth", GoShape.Struct("core.PasswordAuthConfig", ("enabled", GoShape.Bool), ("identityFields", GoShape.Slice(GoShape.String)))),
        ("mfa", GoShape.Struct("core.MFAConfig", ("enabled", GoShape.Bool), ("duration", GoShape.Int64), ("rule", GoShape.String))),
        ("otp", GoShape.Struct("core.OTPConfig",
            ("enabled", GoShape.Bool), ("duration", GoShape.Int64), ("length", GoShape.Int), ("emailTemplate", EmailTemplate))),
        ("authToken", TokenConfig), ("passwordResetToken", TokenConfig), ("emailChangeToken", TokenConfig),
        ("verificationToken", TokenConfig), ("fileToken", TokenConfig),
        ("verificationTemplate", EmailTemplate), ("resetPasswordTemplate", EmailTemplate), ("confirmEmailChangeTemplate", EmailTemplate),
        ("viewQuery", GoShape.String));

    // The first decode of a blank collection's UnmarshalJSON: its type, name and id pick NewCollection's defaults.
    private static readonly GoShape MinimalForm = GoShape.Struct(
        "struct { Type string \"json:\\\"type\\\"\"; Name string \"json:\\\"name\\\"\"; Id string \"json:\\\"id\\\"\" }",
        ("type", GoShape.String), ("name", GoShape.String), ("id", GoShape.String));

    /// <summary>
    /// PocketBase's NewCollection: a base, auth or view collection (any other type gives a base one) with the default
    /// id ("pbc_" + CRC-32 of type and name) when none is given, and the type's system fields.
    /// </summary>
    public static Collection NewCollection(string type, string name, string id)
    {
        if (type is not ("auth" or "view")) type = "base";
        var c = new Collection { Type = type, Name = name, Id = id.Length > 0 ? id : "pbc_" + Field.Crc32(type + name) };
        if (type != "auth") c.Auth = AuthOptions.Zero.Clone();
        if (id.Length == 0) c.AutogeneratedId = c.Id; // PocketBase's initDefaultId
        // PocketBase's initDefaultFields: the system fields, and for an auth collection its tokenKey and email indexes
        c.EnsureSystemFields();
        c.EnsureAuthIndexes();
        return c;
    }

    /// <summary>
    /// Go's json.Unmarshal of <paramref name="data"/> onto a collection (core.Collection's UnmarshalJSON): a blank new
    /// collection first becomes NewCollection of the data's type, name and id; then the members sent replace their
    /// values ("fields" the whole list, as FieldsList's UnmarshalJSON resets it; null clears a rule), and the auth
    /// options merge. A value of the wrong type throws <see cref="CollectionJsonException"/> with Go's text; the values
    /// before it in the document may already be set, as in Go.
    /// </summary>
    public static void Unmarshal(Collection c, JsonElement data)
    {
        if (c.IsNew && c.Type.Length == 0)
        {
            if (MinimalForm.Check(data, exactNames: true) is { } minimalError) throw new CollectionJsonException(minimalError);
            var blank = NewCollection(Field.Str(data, "type"), Field.Str(data, "name"), Field.Str(data, "id"));
            c.Type = blank.Type;
            c.Name = blank.Name;
            c.Id = blank.Id;
            c.AutogeneratedId = blank.AutogeneratedId;
            c.Fields = blank.Fields;
            c.Indexes = blank.Indexes;
            c.Auth = blank.Auth;
        }
        if (CollectionForm.Check(data, exactNames: true) is { } error) throw new CollectionJsonException(error);
        if (data.ValueKind != JsonValueKind.Object) return; // null decodes nothing
        foreach (var p in data.EnumerateObject())
        {
            var v = p.Value;
            switch (p.Name)
            {
                case "id": c.Id = Str(v); break;
                case "name": c.Name = Str(v); break;
                case "type": c.Type = Str(v); break;
                case "system": c.System = v.ValueKind == JsonValueKind.True; break;
                case "created": c.Created = DateText(v); break;
                case "updated": c.Updated = DateText(v); break;
                case "listRule": c.ListRule = NullableStr(v); break;
                case "viewRule": c.ViewRule = NullableStr(v); break;
                case "createRule": c.CreateRule = NullableStr(v); break;
                case "updateRule": c.UpdateRule = NullableStr(v); break;
                case "deleteRule": c.DeleteRule = NullableStr(v); break;
                case "viewQuery": c.ViewQuery = Str(v); break;
                case "indexes": c.Indexes = v.ValueKind == JsonValueKind.Array ? v.EnumerateArray().Select(Str).ToList() : []; break;
                case "fields":
                    var fields = new List<Field>();
                    if (v.ValueKind == JsonValueKind.Array)
                        foreach (var f in FieldsFromJson(v)) AddField(fields, -1, f);
                    c.Fields = fields;
                    break;
            }
        }
        try
        {
            c.Auth.Merge(data);
        }
        catch (OptionsLoadException)
        {
            throw new CollectionJsonException("json: cannot unmarshal the auth options of core.Collection");
        }
        c.Prepare();
    }

    /// <summary>
    /// Fields read from JSON (an array of field objects, or one object), PocketBase's fieldWithType decode: the type
    /// picks the field, an unknown type fails ("missing or unknown field type in ..."). A field without an id has none
    /// (<see cref="AddField"/> gives it its default one).
    /// </summary>
    public static List<Field> FieldsFromJson(JsonElement json)
    {
        var items = json.ValueKind == JsonValueKind.Array ? json.EnumerateArray().ToList() : [json];
        var result = new List<Field>();
        foreach (var item in items)
        {
            var type = item.ValueKind == JsonValueKind.Object ? Field.Str(item, "type") : "";
            if (!FieldTypes.Contains(type)) throw new CollectionJsonException("missing or unknown field type in " + item.GetRawText());
            result.Add(ReadField(item, type, defaultId: false));
        }
        return result;
    }

    private static readonly JsonElement s_empty = Json.Parse("{}").RootElement;

    /// <summary>A field of <paramref name="type"/> read from <paramref name="data"/> (Field.Read); without an id unless <paramref name="defaultId"/>.</summary>
    public static Field ReadField(JsonElement? data, string type, bool defaultId)
    {
        var f = Field.Read(data is { ValueKind: JsonValueKind.Object } d ? d : s_empty);
        f.Type = type;
        if (!defaultId && !(data is { ValueKind: JsonValueKind.Object } x && Field.Str(x, "id").Length > 0)) f.Id = "";
        return f;
    }

    /// <summary>
    /// FieldsList's add: a field without an id gets the type plus the CRC-32 of its name (made unique) and replaces a
    /// field of the same name (keeping its id); a field with an id replaces the field with that id. A position puts it
    /// there instead of in place (a negative one: in place, or at the end).
    /// </summary>
    public static void AddField(List<Field> list, int pos, Field field)
    {
        var replaceInPlace = pos < 0;
        if (pos < 0 || pos > list.Count) pos = list.Count;
        var replaceByName = false;
        if (field.Id.Length == 0)
        {
            replaceByName = true;
            var baseId = field.Type + Field.Crc32(field.Name);
            var id = baseId;
            for (var i = 2; i < 1000 && list.Any(f => f.Id == id); i++) id = baseId + i.ToString(CultureInfo.InvariantCulture);
            field.Id = id;
        }
        for (var i = 0; i < list.Count; i++)
        {
            var existing = list[i];
            var match = replaceByName ? field.Name.Length > 0 && existing.Name == field.Name : existing.Id == field.Id;
            if (!match) continue;
            if (replaceByName) field.Id = existing.Id;
            if (replaceInPlace)
            {
                list[i] = field;
                return;
            }
            list.RemoveAt(i);
            if (pos > list.Count) pos = list.Count;
            break;
        }
        list.Insert(pos, field);
    }

    private static string Str(JsonElement v) => v.ValueKind == JsonValueKind.String ? v.GetString()! : "";

    private static string? NullableStr(JsonElement v) => v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    // types.DateTime's UnmarshalJSON: a date in any of the forms it reads, or the zero time ("") for anything else.
    private static string DateText(JsonElement v) => GoDate.Format(GoDate.ParseDateTime(Str(v)));
}

/// <summary>A collection's JSON that Go can't decode: the message is Go's error text.</summary>
internal sealed class CollectionJsonException(string message) : Exception(message);
