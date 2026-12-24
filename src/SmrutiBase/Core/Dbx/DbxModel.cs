using System.Text;

namespace SmrutiBase;

/// <summary>
/// A Go struct type as dbx's struct info reads it (reflect): its name (reflect's <c>Name()</c>, "" for an anonymous
/// struct such as a DynamicModel's) and its exported and embedded fields in declaration order. The fields are made on
/// first use, so a nested type costs nothing until dbx dives into it.
/// </summary>
internal sealed class GoStructType(string name, Func<GoStructField[]> fields)
{
    private GoStructField[]? _fields;

    public string Name { get; } = name;
    public GoStructField[] Fields => _fields ??= fields();

    /// <summary>dbx's cached structInfo of the type (its getStructInfo).</summary>
    internal DbxStructInfo? Info { get; set; }
}

/// <summary>
/// One field of a <see cref="GoStructType"/>: Go's field name, its <c>db</c> tag, whether it is embedded, and the struct
/// dbx dives into (the field's type after a pointer) when it is one.
/// </summary>
internal sealed class GoStructField
{
    public required string Name { get; init; }
    public string Tag { get; init; } = "";
    public bool Anonymous { get; init; }
    public GoStructType? Nested { get; init; }

    /// <summary>
    /// The field's value in its struct's value, pointers followed (dbx's getValue): a nested struct's value, the
    /// value a pointer points to, or null for a nil pointer.
    /// </summary>
    public required Func<object, object?> Get { get; init; }

    /// <summary>
    /// dbx's getField and indirect on the way to a nested key: the nested struct's value, a nil pointer given a new
    /// zero struct first. By default the value <see cref="Get"/> gives (a struct embedded by value).
    /// </summary>
    public Func<object, object>? Alloc { get; init; }

    /// <summary>
    /// reflect's SetInt on the field after indirect (the auto-increment key insert sets): a nil pointer gets a new
    /// value, then an int64 is set and any other kind panics with reflect's text.
    /// </summary>
    public Action<object, long>? SetInt { get; init; }

    /// <summary>reflect's kind name of the field's value, for SetInt's panic when <see cref="SetInt"/> isn't given.</summary>
    public string Kind { get; init; } = "string";
}

/// <summary>dbx's fieldInfo: Go's dotted field name, the column name, and the fields from the root struct to it.</summary>
internal sealed record DbxFieldInfo(string Name, string DbName, GoStructField[] Path);

/// <summary>
/// dbx's structInfo: the fields by Go's name and by column name, and the Go names of the primary key fields (the
/// fields tagged <c>pk</c>, or else a field named <c>ID</c> or <c>Id</c>).
/// </summary>
internal sealed class DbxStructInfo
{
    public Dictionary<string, DbxFieldInfo> NameMap { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, DbxFieldInfo> DbNameMap { get; } = new(StringComparer.Ordinal);
    public List<string> PkNames { get; } = [];
}

/// <summary>A Go value of a model's type that has no driver form (a slice of structs), with Go's names for the conversion error.</summary>
internal sealed class GoOpaque(string type, string kind, Func<string> text)
{
    /// <summary>Go's %T, as "[]core.OAuth2ProviderConfig".</summary>
    public string Type { get; } = type;

    /// <summary>database/sql's description of its kind, as "slice of struct".</summary>
    public string Kind { get; } = kind;

    /// <summary>fmt's %v of the value, for dev mode's statement log.</summary>
    public string Text() => text();
}

/// <summary>
/// dbx's struct handling for the models a script passes to <c>model()</c> and <c>select().model()</c> (a DynamicModel,
/// a record, a collection, an expression) and dbx's default TableMapper (GetTableName), ported from its struct.go and
/// model_query.go. PocketBase sets neither FieldMapper nor TableMapper, so dbx's defaults apply: a field without a
/// <c>db</c> tag is DefaultFieldMapFunc of its name, and a table is the type's TableName() or its mapped type name.
/// Walks of nested types are iterative: a script can nest DynamicModels as deep as it likes.
/// </summary>
internal static class DbxModel
{
    public const string MissingPk = "missing primary key declaration";
    public const string CompositePk = "composite primary key is not supported";
    private const string NilPanic = "runtime error: invalid memory address or nil pointer dereference";

    /// <summary>dbx's DefaultFieldMapFunc: an underscore before each upper-case letter that follows another character, then lower case.</summary>
    public static string DefaultFieldMapFunc(string f)
    {
        var runes = f.EnumerateRunes().ToArray();
        var sb = new StringBuilder(f.Length + 4);
        for (var i = 0; i < runes.Length; i++)
        {
            // ([^A-Z_])([A-Z]), matched left to right without overlap
            if (i + 1 < runes.Length && !IsUpper(runes[i]) && runes[i].Value != '_' && IsUpper(runes[i + 1]))
            {
                sb.Append(runes[i].ToString()).Append('_').Append(runes[i + 1].ToString());
                i++;
            }
            else sb.Append(runes[i].ToString());
        }
        return sb.ToString().ToLowerInvariant();

        static bool IsUpper(Rune r) => r.Value is >= 'A' and <= 'Z';
    }

    // ---- struct info ----------------------------------------------------------------------------------------------

    /// <summary>dbx's getStructInfo, built once per type.</summary>
    public static DbxStructInfo InfoOf(GoStructType type) => type.Info ??= Build(type);

    private sealed class Frame(GoStructType type, GoStructField[] path, string namePrefix, string dbNamePrefix)
    {
        public GoStructType Type { get; } = type;
        public GoStructField[] Path { get; } = path;
        public string NamePrefix { get; } = namePrefix;
        public string DbNamePrefix { get; } = dbNamePrefix;
        public int Index { get; set; }
    }

    // dbx's structInfo.build, with an explicit stack in place of its recursion (each nested struct is a frame, and the
    // primary key fallback runs as each frame ends, as it does at the end of each build call).
    private static DbxStructInfo Build(GoStructType root)
    {
        var si = new DbxStructInfo();
        var stack = new Stack<Frame>();
        stack.Push(new Frame(root, [], "", ""));
        while (stack.Count > 0)
        {
            var frame = stack.Peek();
            var fields = frame.Type.Fields;
            if (frame.Index >= fields.Length)
            {
                stack.Pop();
                if (si.PkNames.Count == 0)
                {
                    if (si.NameMap.ContainsKey("ID")) si.PkNames.Add("ID");
                    else if (si.NameMap.ContainsKey("Id")) si.PkNames.Add("Id");
                }
                continue;
            }
            var field = fields[frame.Index++];
            if (field.Tag == "-") continue;
            GoStructField[] path = [.. frame.Path, field];
            var name = field.Name;
            var (dbName, isPk) = ParseTag(field.Tag);
            if (dbName.Length == 0 && !field.Anonymous) dbName = DefaultFieldMapFunc(field.Name);
            if (field.Anonymous) name = "";
            if (field.Nested is { } nested)
            {
                stack.Push(new Frame(nested, path, Concat(frame.NamePrefix, name), Concat(frame.DbNamePrefix, dbName)));
                continue;
            }
            if (dbName.Length == 0) continue;
            var fi = new DbxFieldInfo(Concat(frame.NamePrefix, name), Concat(frame.DbNamePrefix, dbName), path);
            // a field in an embedded struct may be shadowed by one nearer the root
            if (!si.NameMap.TryGetValue(fi.Name, out var existing) || path.Length < existing.Path.Length)
            {
                si.NameMap[fi.Name] = fi;
                si.DbNameMap[fi.DbName] = fi;
                if (isPk) si.PkNames.Add(fi.Name);
            }
        }
        return si;
    }

    private static (string Name, bool IsPk) ParseTag(string tag)
    {
        if (tag == "pk") return ("", true);
        if (tag.StartsWith("pk,", StringComparison.Ordinal)) return (tag[3..], true);
        return (tag, false);
    }

    private static string Concat(string s1, string s2) => s1.Length == 0 ? s2 : s2.Length == 0 ? s1 : s1 + "." + s2;

    // ---- the struct types of a script's models ----------------------------------------------------------------------

    /// <summary>
    /// The struct a model value points to (dbx's newStructValue: a non-nil pointer to a struct), with the value that
    /// holds its fields; null for anything else.
    /// </summary>
    public static (GoStructType Type, object Value)? PointedStruct(object? model) => model switch
    {
        DbxStruct s => (ShapeType(s.Shape), s),
        Rec r => (RecordType, r),
        Collection c => (CollectionType, c),
        DbxHashExp => null,
        DbxLikeExp like => (LikeExpType, like),
        DbxExpr e => (EmptyType(ExprTypeName(e)), e),
        GoPtr { Value: DbxStruct s } => (ShapeType(s.Shape), s),
        _ => null,
    };

    /// <summary>
    /// SelectQuery.Model's check: the model's type, after one pointer, must be a struct ("must be a pointer to a
    /// struct" otherwise; nil panics). A DateTime or a time.Time is a struct without exported fields.
    /// </summary>
    public static GoStructType SelectStructType(object? model) => model switch
    {
        null => throw new GoPanicException(NilPanic),
        GoInstant => EmptyType("DateTime"),
        DateTime or GoTime => EmptyType("Time"),
        GoPtr { Elem.Kind: GoKind.Struct } p => ShapeType(p.Elem.Shape!),
        GoPtr { Elem.Kind: GoKind.Record } => RecordType,
        GoPtr { Elem.Kind: GoKind.Collection } => CollectionType,
        GoPtr { Elem.Kind: GoKind.DateTime } => EmptyType("DateTime"),
        GoPtr { Elem.Kind: GoKind.Time } => EmptyType("Time"),
        _ => PointedStruct(model)?.Type ?? throw new DbxError("Invalid variable type: must be a pointer to a struct"),
    };

    private static string ExprTypeName(DbxExpr e) => e.GetType().Name[3..];

    private static readonly Dictionary<string, GoStructType> s_empty = new(StringComparer.Ordinal);

    // A struct without exported fields (dbx's expressions but LikeExp, time.Time, types.DateTime).
    private static GoStructType EmptyType(string name)
    {
        lock (s_empty)
        {
            if (!s_empty.TryGetValue(name, out var t)) s_empty[name] = t = new GoStructType(name, () => []);
            return t;
        }
    }

    // dbx.LikeExp: its one exported field, Like.
    private static readonly GoStructType LikeExpType = new("LikeExp", () =>
        [new GoStructField { Name = "Like", Get = o => ((DbxLikeExp)o).Like }]);

    // core.BaseModel: Id (db "id"); a record's or a collection's.
    private static readonly GoStructType BaseModelType = new("BaseModel", () =>
    [
        new GoStructField
        {
            Name = "Id", Tag = "id",
            Get = o => o switch { Rec r => r.Id, Collection c => c.Id, _ => "" },
        },
    ]);

    private static GoStructField Embedded(string name, GoStructType type, Func<object, object?>? get = null) =>
        new() { Name = name, Anonymous = true, Nested = type, Get = get ?? (o => o) };

    // core.Record: only the embedded BaseModel is exported (its data lives in unexported stores).
    private static readonly GoStructType RecordType = new("Record", () => [Embedded("BaseModel", BaseModelType)]);

    private static GoStructField Value(string name, Func<object, object?> get, string tag = "", string kind = "string") =>
        new() { Name = name, Tag = tag, Get = get, Kind = kind };

    private static GoStructField Struct(string name, GoStructType type, Func<object, object?> get) =>
        new() { Name = name, Nested = type, Get = get };

    // PocketBase's baseCollection: its columns in _collections. RawOptions is the options column as loaded (nil for a
    // new collection); fields, indexes and the dates are their driver values.
    private static readonly GoStructType BaseCollectionType = new("baseCollection", () =>
    [
        Embedded("BaseModel", BaseModelType),
        Value("ListRule", o => ((Collection)o).ListRule, "listRule"),
        Value("ViewRule", o => ((Collection)o).ViewRule, "viewRule"),
        Value("CreateRule", o => ((Collection)o).CreateRule, "createRule"),
        Value("UpdateRule", o => ((Collection)o).UpdateRule, "updateRule"),
        Value("DeleteRule", o => ((Collection)o).DeleteRule, "deleteRule"),
        Value("RawOptions", o => o is Collection { IsNew: false } c ? new GoJsonRaw(c.OptionsJson()) : new GoJsonRaw(null), "options", "slice"),
        Value("Name", o => ((Collection)o).Name, "name"),
        Value("Type", o => ((Collection)o).Type, "type"),
        Value("Fields", o => ((Collection)o).FieldsJson(), "fields", "slice"),
        Value("Indexes", o => ((Collection)o).IndexesJson(), "indexes", "slice"),
        Value("Created", o => ((Collection)o).Created, "created", "struct"),
        Value("Updated", o => ((Collection)o).Updated, "updated", "struct"),
        Value("System", o => ((Collection)o).System, "system", "bool"),
    ]);

    // A base or view collection's auth options are Go's zero values (PocketBase reads only the type's own options).
    private static readonly AuthOptions ZeroAuth = new()
    {
        AuthRule = null, ManageRule = null, AuthAlertEnabled = false, AuthAlertTemplate = new(), Providers = [],
        OAuth2Enabled = false, PasswordEnabled = false, IdentityFields = [], MfaEnabled = false, MfaDuration = 0, MfaRule = "",
        OtpEnabled = false, OtpDuration = 0, OtpLength = 0, OtpTemplate = new(), AuthToken = new(), PasswordResetToken = new(),
        EmailChangeToken = new(), VerificationToken = new(), FileToken = new(), VerificationTemplate = new(),
        ResetPasswordTemplate = new(), ConfirmEmailChangeTemplate = new(),
    };

    private static AuthOptions A(object o) => (AuthOptions)o;

    private static readonly GoStructType EmailTemplateType = new("EmailTemplate", () =>
    [
        Value("Subject", o => ((EmailTemplate)o).Subject),
        Value("Body", o => ((EmailTemplate)o).Body),
    ]);

    private static readonly GoStructType TokenType = new("TokenConfig", () =>
    [
        Value("Secret", o => ((TokenConfig)o).Secret),
        Value("Duration", o => ((TokenConfig)o).Duration, kind: "int64"),
    ]);

    private static readonly GoStructType AuthAlertType = new("AuthAlertConfig", () =>
    [
        Value("Enabled", o => A(o).AuthAlertEnabled, kind: "bool"),
        Struct("EmailTemplate", EmailTemplateType, o => A(o).AuthAlertTemplate),
    ]);

    private static readonly GoStructType MappedFieldsType = new("OAuth2KnownFields", () =>
    [
        Value("Id", o => A(o).MappedId),
        Value("Name", o => A(o).MappedName),
        Value("Username", o => A(o).MappedUsername),
        Value("AvatarURL", o => A(o).MappedAvatarUrl),
    ]);

    private static readonly GoStructType OAuth2Type = new("OAuth2Config", () =>
    [
        Value("Providers", o => Providers(A(o).Providers), kind: "slice"),
        Struct("MappedFields", MappedFieldsType, o => o),
        Value("Enabled", o => A(o).OAuth2Enabled, kind: "bool"),
    ]);

    private static readonly GoStructType PasswordAuthType = new("PasswordAuthConfig", () =>
    [
        Value("Enabled", o => A(o).PasswordEnabled, kind: "bool"),
        Value("IdentityFields", o => Strings(A(o).IdentityFields), kind: "slice"),
    ]);

    private static readonly GoStructType MfaType = new("MFAConfig", () =>
    [
        Value("Enabled", o => A(o).MfaEnabled, kind: "bool"),
        Value("Duration", o => A(o).MfaDuration, kind: "int64"),
        Value("Rule", o => A(o).MfaRule),
    ]);

    private static readonly GoStructType OtpType = new("OTPConfig", () =>
    [
        Value("Enabled", o => A(o).OtpEnabled, kind: "bool"),
        Value("Duration", o => A(o).OtpDuration, kind: "int64"),
        Value("Length", o => A(o).OtpLength, kind: "int"),
        Struct("EmailTemplate", EmailTemplateType, o => A(o).OtpTemplate),
    ]);

    private static readonly GoStructType ViewOptionsType = new("collectionViewOptions", () =>
        [Value("ViewQuery", o => o is Collection { IsView: true } c ? c.ViewQuery : "")]);

    // PocketBase's collectionAuthOptions: no db tags, so each column is the mapped Go name (auth_rule, oauth2.enabled).
    private static readonly GoStructType AuthOptionsType = new("collectionAuthOptions", () =>
    [
        Value("AuthRule", o => A(o).AuthRule),
        Value("ManageRule", o => A(o).ManageRule),
        Struct("AuthAlert", AuthAlertType, o => o),
        Struct("OAuth2", OAuth2Type, o => o),
        Struct("PasswordAuth", PasswordAuthType, o => o),
        Struct("MFA", MfaType, o => o),
        Struct("OTP", OtpType, o => o),
        Struct("AuthToken", TokenType, o => A(o).AuthToken),
        Struct("PasswordResetToken", TokenType, o => A(o).PasswordResetToken),
        Struct("EmailChangeToken", TokenType, o => A(o).EmailChangeToken),
        Struct("VerificationToken", TokenType, o => A(o).VerificationToken),
        Struct("FileToken", TokenType, o => A(o).FileToken),
        Struct("VerificationTemplate", EmailTemplateType, o => A(o).VerificationTemplate),
        Struct("ResetPasswordTemplate", EmailTemplateType, o => A(o).ResetPasswordTemplate),
        Struct("ConfirmEmailChangeTemplate", EmailTemplateType, o => A(o).ConfirmEmailChangeTemplate),
    ]);

    // core.Collection: baseCollection, collectionAuthOptions and collectionViewOptions embedded.
    private static readonly GoStructType CollectionType = new("Collection", () =>
    [
        Embedded("baseCollection", BaseCollectionType),
        Embedded("collectionAuthOptions", AuthOptionsType, o => o is Collection { IsAuth: true } c ? c.Auth : ZeroAuth),
        Embedded("collectionViewOptions", ViewOptionsType),
    ]);

    // []string, which database/sql can't convert: %v as [a b].
    private static GoOpaque Strings(List<string> items)
    {
        var copy = items.ToArray();
        return new GoOpaque("[]string", "slice of string", () => "[" + string.Join(' ', copy) + "]");
    }

    // []core.OAuth2ProviderConfig: %v of each struct (PKCE is a pointer, shown by address as Go does; Extra a map).
    private static GoOpaque Providers(List<OAuth2Provider> items)
    {
        var copy = items.Select(p => p.Clone()).ToArray();
        return new GoOpaque("[]core.OAuth2ProviderConfig", "slice of struct", () =>
            "[" + string.Join(' ', copy.Select(p =>
                "{" + (p.Pkce is null ? "<nil>" : "0xc000012345") + " " + p.Name + " " + p.ClientId + " " + p.ClientSecret + " "
                + p.AuthUrl + " " + p.TokenUrl + " " + p.UserInfoUrl + " " + p.DisplayName + " "
                + (string.IsNullOrEmpty(p.Extra) || p.Extra == "{}" || p.Extra == "null" ? "map[]" : "map[" + p.Extra + "]") + "}")) + "]");
    }

    // A DynamicModel's struct type: its fields in key order, each tagged with its key. A pointer to a struct (another
    // DynamicModel, a record, a collection) is dived into; any other pointer is a value (nil or the value it points to).
    private static GoStructType ShapeType(DbxShape shape) => shape.StructType ??= new GoStructType("", () =>
    {
        var fields = new GoStructField[shape.Fields.Length];
        for (var i = 0; i < fields.Length; i++)
        {
            var index = i;
            var t = shape.Fields[i].Type;
            var pointer = t.Kind == GoKind.Ptr;
            var vt = pointer ? t.Elem! : t;
            GoStructType? nested = vt.Kind switch
            {
                GoKind.Struct => ShapeType(vt.Shape!),
                GoKind.Record => RecordType,
                GoKind.Collection => CollectionType,
                _ => null,
            };
            fields[i] = new GoStructField
            {
                Name = shape.Fields[i].GoName,
                Tag = shape.Fields[i].Key,
                Nested = nested,
                Kind = vt.KindName,
                Get = o => ((DbxStruct)o).Values[index] is GoPtr p ? p.Value : ((DbxStruct)o).Values[index],
                Alloc = o =>
                {
                    var s = (DbxStruct)o;
                    switch (s.Values[index])
                    {
                        case GoPtr { Value: { } inner }:
                            return inner;
                        case GoPtr p:
                            return p.Value = vt.Zero()!;
                        case { } v:
                            return v;
                        default:
                            var zero = vt.Zero()!;
                            s.Values[index] = zero;
                            return zero;
                    }
                },
                SetInt = (o, id) =>
                {
                    var s = (DbxStruct)o;
                    if (!pointer)
                    {
                        if (vt.Kind != GoKind.Int64) throw SetIntPanic(vt.KindName);
                        s.Values[index] = id;
                        return;
                    }
                    // indirect: a nil pointer is given a new zero value first, then SetInt sets what it points to
                    if (s.Values[index] is not GoPtr p)
                    {
                        if (s.Values[index] is not null) throw SetIntPanic(vt.KindName);
                        p = new GoPtr(vt, vt.Zero());
                        s.Values[index] = p;
                    }
                    if (vt.Kind != GoKind.Int64) throw SetIntPanic(vt.KindName);
                    p.Value = id;
                },
            };
        }
        return fields;
    });

    private static GoPanicException SetIntPanic(string kind) => new("reflect: call of reflect.Value.SetInt on " + kind + " Value");

    // ---- GetTableName -------------------------------------------------------------------------------------------------

    /// <summary>
    /// dbx's GetTableName (PocketBase keeps it as the TableMapper): a TableModel's TableName() (a record's collection,
    /// a collection's table; a record of no collection panics), else the mapped name of the type a pointer points to,
    /// a slice's element type first. A nil value, or a slice of interface values, panics. Other host values give "".
    /// </summary>
    public static string TableName(object? a)
    {
        switch (a)
        {
            case null:
                throw new GoPanicException(NilPanic);
            case Rec r:
                return RecordTable(r);
            case Collection:
                return Collection.Table;
            case DbxStruct:
                return "";
            case DbxHashExp:
                return "hash_exp";
            case DbxExpr e:
                return DefaultFieldMapFunc(ExprTypeName(e));
            case string:
                return "string";
            case long:
                return "int64";
            case double:
                return "float64";
            case bool:
                return "bool";
            case byte[]:
                return "uint8";
            case DateTime or GoTime:
                return "time";
            case GoInstant:
                return "date_time";
            case GoJsonMap:
                return "jsonmap[interface {}]";
            case GoJsonArray or List<object?>:
                throw new GoPanicException(NilPanic); // a slice of interface: its zero element is nil
            case Dictionary<string, object?>:
                return "";
            case GoSlice s:
                return TableNameOfZero(s.Elem);
            case GoPtr p:
                return TableNameOfType(p.Elem);
            default:
                return "";
        }
    }

    private static string RecordTable(Rec r) =>
        r.Collection.Id.Length == 0 && r.Collection.Name.Length == 0 ? throw new GoPanicException(NilPanic) : r.Collection.Name;

    // GetTableName of a type's zero value: a nil pointer to a TableModel is asked on a new value (a new Record has no
    // collection, so it panics); a nil interface panics.
    private static string TableNameOfZero(DbxType t)
    {
        while (true)
        {
            switch (t.Kind)
            {
                case GoKind.Ptr when t.Elem!.Kind == GoKind.Record:
                    throw new GoPanicException(NilPanic);
                case GoKind.Ptr when t.Elem!.Kind == GoKind.Collection:
                    return Collection.Table;
                case GoKind.Ptr:
                    t = t.Elem!;
                    continue;
                case GoKind.Slice:
                    t = t.Elem!;
                    continue;
                default:
                    return TableNameOfType(t);
            }
        }
    }

    // GetTableName once past a pointer: a slice goes on to its element's zero value, anything else is its mapped name.
    private static string TableNameOfType(DbxType t) => t.Kind switch
    {
        GoKind.Slice => TableNameOfZero(t.Elem!),
        GoKind.JsonArray or GoKind.Interface => throw new GoPanicException(NilPanic),
        GoKind.String => "string",
        GoKind.Int64 => "int64",
        GoKind.Float64 => "float64",
        GoKind.Bool => "bool",
        GoKind.Time => "time",
        GoKind.DateTime => "date_time",
        GoKind.JsonMap => "jsonmap[interface {}]",
        GoKind.NullStringMap => "null_string_map",
        GoKind.Record => "record",
        GoKind.Collection => "collection",
        _ => "",
    };
}

/// <summary>dbx's structValue: a model's struct info, the value holding its fields and its table.</summary>
internal sealed class DbxStructValue(DbxStructInfo info, object value, string tableName)
{
    public DbxStructInfo Info { get; } = info;
    public object Value { get; } = value;
    public string TableName { get; } = tableName;

    /// <summary>The primary key values by column name, or null when the struct has no key.</summary>
    public Dictionary<string, object?>? Pk() => Info.PkNames.Count == 0 ? null : Columns([.. Info.PkNames], []);

    /// <summary>dbx's columns: the values by column name, of every field or of the included ones, less the excluded ones.</summary>
    public Dictionary<string, object?> Columns(string[] include, string[] exclude)
    {
        var v = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (include.Length == 0)
            foreach (var fi in Info.NameMap.Values) v[fi.DbName] = GetValue(fi);
        else
            foreach (var attr in include)
                if (Info.NameMap.TryGetValue(attr, out var fi)) v[fi.DbName] = GetValue(fi);
        foreach (var name in exclude)
            if (Info.NameMap.TryGetValue(name, out var fi)) v.Remove(fi.DbName);
        return v;
    }

    private object? GetValue(DbxFieldInfo fi)
    {
        object? a = Value;
        foreach (var field in fi.Path)
        {
            a = field.Get(a!);
            if (a is null) return null;
        }
        return a;
    }

    /// <summary>Sets an auto-increment key (dbx's getField, indirect and SetInt).</summary>
    public void SetInt(string dbName, long id)
    {
        var path = Info.DbNameMap[dbName].Path;
        object a = Value;
        for (var i = 0; i < path.Length - 1; i++) a = path[i].Alloc is { } alloc ? alloc(a) : path[i].Get(a)!;
        var last = path[^1];
        if (last.SetInt is { } set) set(a, id);
        else throw new GoPanicException("reflect: call of reflect.Value.SetInt on " + last.Kind + " Value");
    }
}

/// <summary>
/// dbx's ModelQuery: a struct's row inserted, updated or deleted in the model's table, through the builder's insert,
/// update and delete. A value that isn't a pointer to a struct fails every call with dbx's VarTypeError.
/// </summary>
internal sealed class DbxModelQuery
{
    private readonly DbxDb _builder;
    private readonly DbxStructValue? _model;
    private string[] _exclude = [];

    public DbxModelQuery(DbxDb builder, object? model)
    {
        _builder = builder;
        if (DbxModel.PointedStruct(model) is var (type, value))
            _model = new DbxStructValue(DbxModel.InfoOf(type), value, DbxModel.TableName(model));
    }

    private DbxStructValue Model =>
        _model ?? throw new DbxError("Invalid variable type: must be a pointer to a struct representing the model");

    /// <summary>The context its statements end with (dbx's WithContext); null: the app's own.</summary>
    public GoContext? Context { get; set; }

    /// <summary>The fields (Go names) insert and update leave out; each call replaces the list.</summary>
    public DbxModelQuery Exclude(string[] attrs)
    {
        _exclude = attrs;
        return this;
    }

    /// <summary>
    /// Inserts the model's columns (all, or the Go names given). An auto-increment key (an integer 0 or a nil pointer)
    /// is left out, and the new row's id is set on the model.
    /// </summary>
    public void Insert(string[] attrs)
    {
        var m = Model;
        var cols = m.Columns(attrs, _exclude);
        string? pkName = null;
        if (m.Pk() is { } pk)
            foreach (var name in m.Info.PkNames.Select(n => m.Info.NameMap[n].DbName))
                if (IsAutoInc(pk[name]))
                {
                    cols.Remove(name);
                    pkName = name;
                    break;
                }
        var result = Run(_builder.Insert(m.TableName, cols));
        if (pkName is not null) m.SetInt(pkName, result.LastInsertId);
    }

    /// <summary>Updates the model's columns (all, or the Go names given) but its key, in the row with its key.</summary>
    public void Update(string[] attrs)
    {
        var m = Model;
        var pk = m.Pk();
        if (pk is null || pk.Count == 0) throw new DbxError(DbxModel.MissingPk);
        var cols = m.Columns(attrs, _exclude);
        foreach (var name in pk.Keys) cols.Remove(name);
        Run(_builder.Update(m.TableName, cols, new DbxHashExp(pk)));
    }

    /// <summary>Deletes the row with the model's key.</summary>
    public void Delete()
    {
        var m = Model;
        var pk = m.Pk();
        if (pk is null || pk.Count == 0) throw new DbxError(DbxModel.MissingPk);
        Run(_builder.Delete(m.TableName, new DbxHashExp(pk)));
    }

    private DbxResult Run(DbxQuery query)
    {
        if (Context is not null) query.Context = Context;
        return query.Execute();
    }

    // dbx's isAutoInc: an integer 0, or nil (a nil pointer).
    private static bool IsAutoInc(object? value) => value switch
    {
        null => true,
        long l => l == 0,
        int i => i == 0,
        _ => false,
    };
}
