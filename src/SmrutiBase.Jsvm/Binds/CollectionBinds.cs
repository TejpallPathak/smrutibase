using System.Text;
using System.Text.Json;
using SmrutiBase.Jsvm.QuickJs;
using SmrutiBase.Jsvm.Runtime;

namespace SmrutiBase.Jsvm.Binds;

/// <summary>
/// PocketBase's <c>core.Collection</c>, <c>core.FieldsList</c>, the field types and the auth collection options as its
/// JavaScript hooks and migrations see them (B9 phase 2 step 3), with goja's names (Go's field names with a lower-case
/// start) and PocketBase's JSON for each.
/// </summary>
internal static class CollectionBinds
{
    // ---- core.Collection --------------------------------------------------------------------------------------------

    internal static readonly JsClass<Collection> CollectionClass = new JsClass<Collection>("Collection")
        .Embedded("baseModel", () => CollectionModelClass!)
        .Value("id", c => c.Id, (c, v) => c.Id = GoCast.ToString(v))
        .Value("name", c => c.Name, (c, v) => c.Name = GoCast.ToString(v))
        .Value("type", c => c.Type, (c, v) => c.Type = GoCast.ToString(v))
        .Value("system", c => c.System, (c, v) => c.System = GoCast.ToBool(v))
        .Value("created", c => GoDate.ParseDateTime(c.Created), (c, v) => c.Created = GoDate.Format(GoDate.ParseDateTime(v)))
        .Value("updated", c => GoDate.ParseDateTime(c.Updated), (c, v) => c.Updated = GoDate.Format(GoDate.ParseDateTime(v)))
        .Value("listRule", c => c.ListRule, (c, v) => c.ListRule = Rule(v))
        .Value("viewRule", c => c.ViewRule, (c, v) => c.ViewRule = Rule(v))
        .Value("createRule", c => c.CreateRule, (c, v) => c.CreateRule = Rule(v))
        .Value("updateRule", c => c.UpdateRule, (c, v) => c.UpdateRule = Rule(v))
        .Value("deleteRule", c => c.DeleteRule, (c, v) => c.DeleteRule = Rule(v))
        .Value("viewQuery", c => c.ViewQuery, (c, v) => c.ViewQuery = GoCast.ToString(v))
        .Value("fields", c => c.Fields, (c, v) => c.Fields = FieldList(v))
        .Value("indexes", c => new JsonStringArray(c.Indexes), (c, v) => c.Indexes = Strings(v))
        .Value("rawOptions", c => c.RawOptions, (c, v) => c.RawOptionsSet = v switch
        {
            null => new GoJsonRaw(null),
            GoJsonRaw r => r,
            byte[] b => new GoJsonRaw(Encoding.UTF8.GetString(b)),
            var other => new GoJsonRaw(GoCast.ToString(other)),
        })
        // the auth options (Go's embedded collectionAuthOptions)
        .Value("authRule", c => c.Auth.AuthRule, (c, v) => c.Auth.AuthRule = Rule(v))
        .Value("manageRule", c => c.Auth.ManageRule, (c, v) => c.Auth.ManageRule = Rule(v))
        .Value("authAlert", c => new AuthAlertView(c.Auth))
        .Value("oauth2", c => new OAuth2View(c.Auth))
        .Value("passwordAuth", c => new PasswordAuthView(c.Auth))
        .Value("mfa", c => new MfaView(c.Auth))
        .Value("otp", c => new OtpView(c.Auth))
        .Value("authToken", c => c.Auth.AuthToken, (c, v) => c.Auth.AuthToken = Token(v, c.Auth.AuthToken))
        .Value("passwordResetToken", c => c.Auth.PasswordResetToken, (c, v) => c.Auth.PasswordResetToken = Token(v, c.Auth.PasswordResetToken))
        .Value("emailChangeToken", c => c.Auth.EmailChangeToken, (c, v) => c.Auth.EmailChangeToken = Token(v, c.Auth.EmailChangeToken))
        .Value("verificationToken", c => c.Auth.VerificationToken, (c, v) => c.Auth.VerificationToken = Token(v, c.Auth.VerificationToken))
        .Value("fileToken", c => c.Auth.FileToken, (c, v) => c.Auth.FileToken = Token(v, c.Auth.FileToken))
        .Value("verificationTemplate", c => c.Auth.VerificationTemplate, (c, v) => c.Auth.VerificationTemplate = Template(v, c.Auth.VerificationTemplate))
        .Value("resetPasswordTemplate", c => c.Auth.ResetPasswordTemplate, (c, v) => c.Auth.ResetPasswordTemplate = Template(v, c.Auth.ResetPasswordTemplate))
        .Value("confirmEmailChangeTemplate", c => c.Auth.ConfirmEmailChangeTemplate, (c, v) => c.Auth.ConfirmEmailChangeTemplate = Template(v, c.Auth.ConfirmEmailChangeTemplate))
        .Method("isNew", 0, (c, col) => JSValue.Bool(col.IsNew))
        .Action("markAsNew", 0, (c, col) => col.MarkAsNew())
        .Action("markAsNotNew", 0, (c, col) => col.MarkAsNotNew())
        .Method("isBase", 0, (c, col) => JSValue.Bool(col.Type == "base"))
        .Method("isAuth", 0, (c, col) => JSValue.Bool(col.IsAuth))
        .Method("isView", 0, (c, col) => JSValue.Bool(col.IsView))
        .Method("tableName", 0, (c, col) => c.Vm.NewString(Collection.Table))
        .Method("baseFilesPath", 0, (c, col) => c.Vm.NewString(col.Id))
        .Method("getIndex", 1, (c, col) => c.Vm.NewString(GetIndex(col, c.String(0)) ?? ""))
        .Action("addIndex", 4, (c, col) => AddIndex(col, c.String(0), c.Bool(1), c.String(2), c.String(3)))
        .Action("removeIndex", 1, (c, col) => RemoveIndex(col, c.String(0)))
        .Method("pk", 0, (c, col) => c.Vm.NewString(col.Id))
        .Method("lastSavedPK", 0, (c, col) => c.Vm.NewString(col.IsNew ? "" : col.Id))
        .Action("integrityChecks", 1, (c, col) => col.IntegrityChecksDisabled = !c.Bool(0))
        .Action("postScan", 0, (_, col) => col.MarkAsNotNew())
        .Method("dbExport", 1, (c, col) => c.Return(new Dictionary<string, object?>
        {
            ["id"] = col.Id, ["type"] = col.Type, ["listRule"] = col.ListRule, ["viewRule"] = col.ViewRule, ["createRule"] = col.CreateRule,
            ["updateRule"] = col.UpdateRule, ["deleteRule"] = col.DeleteRule, ["name"] = col.Name, ["fields"] = col.Fields,
            ["indexes"] = new JsonStringArray(col.Indexes), ["system"] = col.System, ["created"] = GoDate.ParseDateTime(col.Created),
            ["updated"] = GoDate.ParseDateTime(col.Updated), ["options"] = new GoJsonRaw(col.OptionsJson()),
        }))
        .Method("string", 0, (c, col) => c.Vm.NewString(Marshal(col) ?? ""))
        .Action("unmarshalJSON", 1, (c, col) => Unmarshal(col, JsonOf(CoreBinds.JsonMap(c))!.Value))
        .MarshalJson(Marshal)
        .Json(Marshal)
        .Stringer(c => Marshal(c) ?? "");

    static readonly JsClass<Collection> CollectionModelClass = CollectionClass.View("BaseModel");

    /// <summary>A Go []string with JSON methods (types.JSONArray[string]): its string form is its JSON.</summary>
    internal sealed class JsonStringArray(List<string> items) : IGoPart
    {
        public List<string> Items { get; } = items;
        object IGoPart.Whole => Items;
    }

    internal static readonly JsClass<JsonStringArray> JsonArrayClass = new JsClass<JsonStringArray>("JSONArray")
        .SliceOf(a => a.Items, SliceKind.Strings with { GoType = "JSONArray", List = a => ((JsonStringArray)a).Items })
        .Stringer(a => GoJsonWriter.TryMarshal(a.Items) ?? "[]");

    // ---- core.FieldsList --------------------------------------------------------------------------------------------

    internal static readonly JsClass<List<Field>> FieldsListClass = new JsClass<List<Field>>("FieldsList")
        .SliceOf(l => l, SliceKind.Of("core.Field", v => v as Field) with { List = l => (List<Field>)l })
        .Action("add", 0, (c, l) =>
        {
            for (var i = 0; i < c.Count; i++) Add(l, -1, FieldArg(c.Any(i)));
        })
        .Action("addAt", 1, (c, l) =>
        {
            var pos = (int)Math.Clamp(c.Int(0), 0, int.MaxValue);
            for (var i = 1; i < c.Count; i++) Add(l, pos + i - 1, FieldArg(c.Any(i)));
        })
        .Action("addMarshaledJSON", 1, (c, l) =>
        {
            foreach (var f in FieldsFromJson(Bytes(c.Any(0)))) Add(l, -1, f);
        })
        .Action("addMarshaledJSONAt", 2, (c, l) =>
        {
            var pos = (int)Math.Clamp(c.Int(0), 0, int.MaxValue);
            var i = 0;
            foreach (var f in FieldsFromJson(Bytes(c.Any(1)))) Add(l, pos + i++, f);
        })
        .Method("getById", 1, (c, l) =>
        {
            var id = c.String(0);
            return c.Return(l.FirstOrDefault(f => f.Id == id));
        })
        .Method("getByName", 1, (c, l) =>
        {
            var name = c.String(0);
            return c.Return(l.FirstOrDefault(f => f.Name == name));
        })
        .Action("removeById", 1, (c, l) =>
        {
            var id = c.String(0);
            l.RemoveAll(f => f.Id == id);
        })
        .Action("removeByName", 1, (c, l) =>
        {
            var name = c.String(0);
            l.RemoveAll(f => f.Name == name);
        })
        .Method("fieldNames", 0, (c, l) => c.Return(l.Select(f => f.Name).ToList()))
        .Method("asMap", 0, (c, l) => c.Return(l.GroupBy(f => f.Name).ToDictionary(g => g.Key, g => (object?)g.Last())))
        .Method("clone", 0, (c, l) => c.Return(l.Select(f => f.Clone()).ToList()))
        .Method("string", 0, (c, l) => c.Vm.NewString(MarshalFields(l)))
        .Method("value", 0, (c, l) => c.Vm.NewString(MarshalFields(l)))
        .Action("scan", 1, (c, l) => Read(c, l))
        .Action("unmarshalJSON", 1, (c, l) => Read(c, l))
        .MarshalJson(MarshalFields)
        .Json(MarshalFields)
        .Stringer(l => MarshalFields(l));

    // FieldsList.UnmarshalJSON: the list replaced by the JSON's fields
    static void Read(JsCall c, List<Field> l)
    {
        var fields = FieldsFromJson(SecurityBinds.Bytes(c.Vm, [c[0]], 0)).ToList();
        l.Clear();
        foreach (var f in fields) Add(l, -1, f);
    }

    // ---- fields -----------------------------------------------------------------------------------------------------

    // The properties of each field type after the common ones (name, id, system, hidden, presentable), in the order Go
    // declares them: goja's JSON of a field is its struct's JSON, which has no "type".
    static readonly Dictionary<string, string[]> TypeProperties = new(StringComparer.Ordinal)
    {
        ["text"] = ["help", "min", "max", "pattern", "autogeneratePattern", "required", "primaryKey"],
        ["number"] = ["help", "min", "max", "onlyInt", "required"],
        ["bool"] = ["help", "required"],
        ["email"] = ["help", "exceptDomains", "onlyDomains", "required"],
        ["url"] = ["help", "exceptDomains", "onlyDomains", "required"],
        ["editor"] = ["help", "maxSize", "convertURLs", "required"],
        ["date"] = ["help", "min", "max", "required"],
        ["autodate"] = ["onCreate", "onUpdate"],
        ["select"] = ["help", "values", "maxSelect", "required"],
        ["json"] = ["help", "maxSize", "required"],
        ["file"] = ["help", "maxSize", "maxSelect", "mimeTypes", "thumbs", "protected", "required"],
        ["relation"] = ["help", "collectionId", "cascadeDelete", "minSelect", "maxSelect", "required"],
        ["password"] = ["help", "pattern", "min", "max", "cost", "required"],
        ["geoPoint"] = ["help", "required"],
    };

    static readonly string[] CommonProperties = ["name", "id", "system", "hidden", "presentable"];

    static readonly Dictionary<string, string> GoTypeNames = new(StringComparer.Ordinal)
    {
        ["text"] = "TextField", ["number"] = "NumberField", ["bool"] = "BoolField", ["email"] = "EmailField",
        ["url"] = "URLField", ["editor"] = "EditorField", ["date"] = "DateField", ["autodate"] = "AutodateField",
        ["select"] = "SelectField", ["json"] = "JSONField", ["file"] = "FileField", ["relation"] = "RelationField",
        ["password"] = "PasswordField", ["geoPoint"] = "GeoPointField",
    };

    /// <summary>The members every field type has (core.Field's methods and the common struct fields).</summary>
    internal static readonly JsClass<Field> FieldClass = CommonMembers(new JsClass<Field>("Field"));

    static readonly JsClass<Field> FieldBase = CommonMembers(new JsClass<Field>("Field", register: false));

    static readonly Dictionary<string, JsClass<Field>> FieldClasses = GoTypeNames.ToDictionary(p => p.Key, p =>
    {
        var cls = new JsClass<Field>(p.Value, FieldBase, register: false);
        foreach (var name in TypeProperties[p.Key])
            if (name is "values" or "mimeTypes" or "thumbs" or "onlyDomains" or "exceptDomains")
                cls.List(name, SliceKind.Strings, f => GetProperty(f, name)!, (f, v) => SetProperty(f, name, v));
            else cls.Value(name, f => GetProperty(f, name), (f, v) => SetProperty(f, name, v));
        TypeMethods(cls, p.Key);
        return cls.Json(FieldJson);
    }, StringComparer.Ordinal);

    static JsClass<Field> CommonMembers(JsClass<Field> cls) => cls
        .Value("name", f => f.Name, (f, v) => f.Name = GoCast.ToString(v))
        .Value("id", f => f.Id, (f, v) => f.Id = GoCast.ToString(v))
        .Value("system", f => f.System, (f, v) => f.System = GoCast.ToBool(v))
        .Value("hidden", f => f.Hidden, (f, v) => f.Hidden = GoCast.ToBool(v))
        .Value("presentable", f => f.Presentable, (f, v) => f.Presentable = GoCast.ToBool(v))
        .Method("type", 0, (c, f) => c.Vm.NewString(f.Type))
        .Method("getId", 0, (c, f) => c.Vm.NewString(f.Id))
        .Action("setId", 1, (c, f) => f.Id = c.String(0))
        .Method("getName", 0, (c, f) => c.Vm.NewString(f.Name))
        .Action("setName", 1, (c, f) => f.Name = c.String(0))
        .Method("getSystem", 0, (c, f) => JSValue.Bool(f.System))
        .Action("setSystem", 1, (c, f) => f.System = c.Bool(0))
        .Method("getHidden", 0, (c, f) => JSValue.Bool(f.Hidden))
        .Action("setHidden", 1, (c, f) => f.Hidden = c.Bool(0))
        .Method("columnType", 1, (c, f) => c.Vm.NewString(f is { Type: "text", PrimaryKey: true } ? Field.PrimaryKeyType : f.SqlType))
        .Method("prepareValue", 2, (c, f) =>
        {
            var raw = c.Any(1);
            switch (f.Type)
            {
                case "autodate": return c.Return(GoDate.ParseDateTime(raw));
                case "password": return c.Return(new Dictionary<string, object?> { ["lastError"] = null, ["hash"] = GoCast.ToString(raw), ["plain"] = "" });
            }
            var record = RecordWith(f);
            record.SetField(f, f.Name, raw);
            return c.Return(record.GoGet(f.Name));
        })
        .Action("validateValue", 2, (c, f) =>
        {
            var app = AppArg(c);
            if (RecordValidation.FieldValueError(app.State, AppBinds.RecordArg(c, 1), f) is { } error) throw new GoError(GoErrorText.Raw(error));
        })
        .Action("validateSettings", 2, (c, f) =>
        {
            var app = AppArg(c);
            var errors = FieldValidation.Validate(app.State, f, c.Any(1) as Collection ?? throw new GoPanicException(GoStructs.NilPanic), null);
            if (!errors.IsEmpty) throw new ValidationException(errors);
        });

    static SmrutiApp AppArg(JsCall c) => c.Host<SmrutiApp>(0) ?? (c[0].IsNullish ? throw new GoPanicException(GoStructs.NilPanic)
        : throw SecurityBinds.Param(0, "could not convert " + SecurityBinds.GoString(c.Vm, c[0]) + " to core.App"));

    // A new record whose collection has just this field (and the id), for what a field does without a record of its own.
    static Rec RecordWith(Field f)
    {
        var collection = new Collection();
        collection.EnsureSystemFields();
        collection.Fields.RemoveAll(x => x.Name == f.Name);
        collection.Fields.Add(f);
        return Rec.New(collection.Prepare());
    }

    // What only some field types have (Go's optional field interfaces)
    static void TypeMethods(JsClass<Field> cls, string type)
    {
        if (type is "select" or "file" or "relation") cls.Method("isMultiple", 0, (_, f) => JSValue.Bool(f.IsMulti));
        if (type is "json" or "file" or "editor") cls.Method("calculateMaxBodySize", 0, (_, f) => JSValue.Number(Apis.MaxBodySize(f)));
        if (type is "select" or "file" or "relation" or "password")
            cls.Method("driverValue", 1, (c, f) =>
            {
                var record = AppBinds.RecordArg(c, 0);
                if (f.Type == "password") return c.Return(record.GoGet(f.Name + ":hash"));
                return f.IsMulti ? c.Return(new JsonStringArray(record.GetStringSlice(f.Name))) : c.Vm.NewString(record.GetString(f.Name));
            });
        if (type is "text" or "number" or "autodate" or "password" or "select" or "relation" or "file")
            cls.Method("findSetter", 1, (c, f) =>
            {
                var key = c.String(0);
                if (!ReferenceEquals(RecordWith(f).FieldForKey(key), f)) return JSValue.Null;
                return c.Vm.NewFunction("", 2, (vm, th, args) =>
                {
                    var call = new JsCall(vm, th, args);
                    AppBinds.RecordArg(call, 0).SetField(f, key, call.Any(1));
                    return JSValue.Undefined;
                });
            });
        if (type is "file" or "password")
            cls.Method("findGetter", 1, (c, f) =>
            {
                var key = c.String(0);
                string[] suffixes = f.Type == "file" ? ["", ":unsaved", ":uploaded"] : ["", ":hash"];
                if (!suffixes.Any(x => key == f.Name + x)) return JSValue.Null;
                return c.Vm.NewFunction("", 1, (vm, th, args) => vm.ToJs(AppBinds.RecordArg(new JsCall(vm, th, args), 0).GoGet(key)));
            });
        if (type == "text")
            cls.Action("validatePlainValue", 1, (c, f) =>
            {
                if (RecordValidation.PlainTextError(f, c.String(0)) is { } error) throw new GoError(GoErrorText.Raw(error));
            });
        // the field's part in a step of a save, around the given function
        if (type is "text" or "autodate" or "password" or "file")
            cls.Action("intercept", 4, (c, f) =>
            {
                var app = AppArg(c);
                var record = AppBinds.RecordArg(c, 1);
                var next = CommandBinds.FunctionArg(c, 3, "func() error") ?? throw new GoPanicException(GoStructs.NilPanic);
                CoreBinds.Wait(app.InterceptAsync(f, record, c.String(2), () =>
                {
                    next.CallPlain();
                    return Task.CompletedTask;
                }));
            });
    }

    static object? GetProperty(Field f, string name) => name switch
    {
        "help" => f.Help,
        "min" => f.Type switch
        {
            "number" => f.Min,
            "date" => f.DateMin,
            _ => (long)(f.Min ?? 0),
        },
        "max" => f.Type switch
        {
            "number" => f.Max,
            "date" => f.DateMax,
            _ => (long)(f.Max ?? 0),
        },
        "pattern" => f.Pattern,
        "autogeneratePattern" => f.AutogeneratePattern,
        "required" => f.Required,
        "primaryKey" => f.PrimaryKey,
        "onlyInt" => f.OnlyInt,
        "exceptDomains" => f.ExceptDomains,
        "onlyDomains" => f.OnlyDomains,
        "maxSize" => f.MaxSize,
        "convertURLs" => f.ConvertUrls,
        "onCreate" => f.OnCreate,
        "onUpdate" => f.OnUpdate,
        "values" => f.Values,
        "maxSelect" => (long)f.MaxSelect,
        "minSelect" => (long)f.MinSelect,
        "mimeTypes" => f.MimeTypes,
        "thumbs" => f.Thumbs,
        "protected" => f.Protected,
        "collectionId" => f.CollectionId,
        "cascadeDelete" => f.CascadeDelete,
        "cost" => (long)f.Cost,
        _ => null,
    };

    static void SetProperty(Field f, string name, object? v)
    {
        switch (name)
        {
            case "help": f.Help = GoCast.ToString(v); break;
            case "min" when f.Type == "number": f.Min = v is null ? null : GoCast.ToFloat64(v); break;
            case "max" when f.Type == "number": f.Max = v is null ? null : GoCast.ToFloat64(v); break;
            case "min" when f.Type == "date": f.DateMin = GoDate.ParseDateTime(v); break;
            case "max" when f.Type == "date": f.DateMax = GoDate.ParseDateTime(v); break;
            case "min": f.Min = GoCast.ToInt64(v) is var min && min != 0 ? min : null; break;
            case "max": f.Max = GoCast.ToInt64(v) is var max && max != 0 ? max : null; break;
            case "pattern": f.Pattern = GoCast.ToString(v); break;
            case "autogeneratePattern": f.AutogeneratePattern = GoCast.ToString(v); break;
            case "required": f.Required = GoCast.ToBool(v); break;
            case "primaryKey": f.PrimaryKey = GoCast.ToBool(v); break;
            case "onlyInt": f.OnlyInt = GoCast.ToBool(v); break;
            case "exceptDomains": f.ExceptDomains = Strings(v); break;
            case "onlyDomains": f.OnlyDomains = Strings(v); break;
            case "maxSize": f.MaxSize = GoCast.ToInt64(v); break;
            case "convertURLs": f.ConvertUrls = GoCast.ToBool(v); break;
            case "onCreate": f.OnCreate = GoCast.ToBool(v); break;
            case "onUpdate": f.OnUpdate = GoCast.ToBool(v); break;
            case "values": f.Values = Strings(v); break;
            case "maxSelect": f.MaxSelect = (int)Math.Clamp(GoCast.ToInt64(v), int.MinValue, int.MaxValue); break;
            case "minSelect": f.MinSelect = (int)Math.Clamp(GoCast.ToInt64(v), int.MinValue, int.MaxValue); break;
            case "mimeTypes": f.MimeTypes = Strings(v); break;
            case "thumbs": f.Thumbs = Strings(v); break;
            case "protected": f.Protected = GoCast.ToBool(v); break;
            case "collectionId": f.CollectionId = GoCast.ToString(v); break;
            case "cascadeDelete": f.CascadeDelete = GoCast.ToBool(v); break;
            case "cost": f.Cost = (int)Math.Clamp(GoCast.ToInt64(v), int.MinValue, int.MaxValue); break;
        }
    }

    // goja's JSON of a field: Go's json.Marshal of its struct, in declaration order and without "type".
    internal static string FieldJson(Field f) => GoJsonWriter.Text(w =>
    {
        w.WriteStartObject();
        foreach (var name in CommonProperties.Concat(TypeProperties.GetValueOrDefault(f.Type) ?? []))
        {
            w.WritePropertyName(name);
            var value = name switch
            {
                "name" => f.Name,
                "id" => f.Id,
                "system" => f.System,
                "hidden" => f.Hidden,
                "presentable" => f.Presentable,
                _ => GetProperty(f, name),
            };
            w.WriteRawValue(GoJsonWriter.TryMarshal(value is GoInstant t ? GoDate.Format(t) : value) ?? "null", skipInputValidation: true);
        }
        w.WriteEndObject();
    });

    // ---- the auth collection options --------------------------------------------------------------------------------

    internal sealed class AuthAlertView(AuthOptions a) : IGoPart
    {
        public AuthOptions A { get; } = a;
        object IGoPart.Whole => A;
    }

    internal sealed class OAuth2View(AuthOptions a) : IGoPart
    {
        public AuthOptions A { get; } = a;
        object IGoPart.Whole => A;
    }

    internal sealed class MappedFieldsView(AuthOptions a) : IGoPart
    {
        public AuthOptions A { get; } = a;
        object IGoPart.Whole => A;
    }

    internal sealed class PasswordAuthView(AuthOptions a) : IGoPart
    {
        public AuthOptions A { get; } = a;
        object IGoPart.Whole => A;
    }

    internal sealed class MfaView(AuthOptions a) : IGoPart
    {
        public AuthOptions A { get; } = a;
        object IGoPart.Whole => A;
    }

    internal sealed class OtpView(AuthOptions a) : IGoPart
    {
        public AuthOptions A { get; } = a;
        object IGoPart.Whole => A;
    }

    // An option's own Validate (the checks PocketBase makes on the whole collection aside).
    static JSValue Check(AuthOptions options, string option)
    {
        var errors = new ErrorTree();
        options.CheckOptions(errors);
        return SettingsBinds.Throw(errors.Child(option));
    }

    static AuthOptions NewOptions(Action<AuthOptions> fill)
    {
        var options = CollectionJson.NewCollection("auth", "x", "").Auth;
        fill(options);
        return options;
    }

    static JSValue Seconds(JsCall c, long seconds) => c.Return(new GoDurationValue(seconds * 1_000_000_000));

    internal static readonly JsClass<AuthAlertView> AuthAlertClass = new JsClass<AuthAlertView>("AuthAlertConfig")
        .Value("enabled", v => v.A.AuthAlertEnabled, (v, x) => v.A.AuthAlertEnabled = GoCast.ToBool(x))
        .Value("emailTemplate", v => v.A.AuthAlertTemplate, (v, x) => v.A.AuthAlertTemplate = Template(x, v.A.AuthAlertTemplate))
        .JsonFields()
        .Method("validate", 0, (_, v) => Check(v.A, "authAlert"));

    internal static readonly JsClass<OAuth2View> OAuth2Class = new JsClass<OAuth2View>("OAuth2Config")
        .List("providers", SliceKind.Of("core.OAuth2ProviderConfig", v => v is null ? new OAuth2Provider() : ProviderOf(v)?.Clone(), () => new OAuth2Provider()),
            v => v.A.Providers, (v, x) => v.A.Providers = Providers(x))
        .Value("mappedFields", v => new MappedFieldsView(v.A))
        .Value("enabled", v => v.A.OAuth2Enabled, (v, x) => v.A.OAuth2Enabled = GoCast.ToBool(x))
        .JsonFields()
        .Method("validate", 0, (_, v) => Check(v.A, "oauth2"))
        .Action("unmarshalJSON", 1, (c, v) =>
        {
            using var doc = ModelBinds.DecodeJson(SecurityBinds.Bytes(c.Vm, c.Args, 0), CollectionJson.OAuth2Form);
            v.A.MergeOAuth2(doc.RootElement);
        })
        .Method("getProviderConfig", 1, (c, v) =>
        {
            var name = c.String(0);
            var found = v.A.Providers.FirstOrDefault(p => p.Name == name);
            return c.Return(new List<object?> { found ?? new OAuth2Provider(), found is not null });
        });

    internal static readonly JsClass<MappedFieldsView> MappedFieldsClass = new JsClass<MappedFieldsView>("OAuth2KnownFields")
        .Value("id", v => v.A.MappedId, (v, x) => v.A.MappedId = GoCast.ToString(x))
        .Value("name", v => v.A.MappedName, (v, x) => v.A.MappedName = GoCast.ToString(x))
        .Value("username", v => v.A.MappedUsername, (v, x) => v.A.MappedUsername = GoCast.ToString(x))
        .Value("avatarURL", v => v.A.MappedAvatarUrl, (v, x) => v.A.MappedAvatarUrl = GoCast.ToString(x))
        .JsonFields();

    internal static readonly JsClass<PasswordAuthView> PasswordAuthClass = new JsClass<PasswordAuthView>("PasswordAuthConfig")
        .Value("enabled", v => v.A.PasswordEnabled, (v, x) => v.A.PasswordEnabled = GoCast.ToBool(x))
        .List("identityFields", SliceKind.Strings, v => v.A.IdentityFields, (v, x) => v.A.IdentityFields = Strings(x))
        .JsonFields()
        .Method("validate", 0, (_, v) => Check(v.A, "passwordAuth"));

    internal static readonly JsClass<MfaView> MfaClass = new JsClass<MfaView>("MFAConfig")
        .Value("enabled", v => v.A.MfaEnabled, (v, x) => v.A.MfaEnabled = GoCast.ToBool(x))
        .Value("duration", v => v.A.MfaDuration, (v, x) => v.A.MfaDuration = GoCast.ToInt64(x))
        .Value("rule", v => v.A.MfaRule, (v, x) => v.A.MfaRule = GoCast.ToString(x))
        .JsonFields()
        .Method("durationTime", 0, (c, v) => Seconds(c, v.A.MfaDuration))
        .Method("validate", 0, (_, v) => Check(v.A, "mfa"));

    internal static readonly JsClass<OtpView> OtpClass = new JsClass<OtpView>("OTPConfig")
        .Value("enabled", v => v.A.OtpEnabled, (v, x) => v.A.OtpEnabled = GoCast.ToBool(x))
        .Value("duration", v => v.A.OtpDuration, (v, x) => v.A.OtpDuration = GoCast.ToInt64(x))
        .Value("length", v => v.A.OtpLength, (v, x) => v.A.OtpLength = GoCast.ToInt64(x))
        .Value("emailTemplate", v => v.A.OtpTemplate, (v, x) => v.A.OtpTemplate = Template(x, v.A.OtpTemplate))
        .JsonFields()
        .Method("durationTime", 0, (c, v) => Seconds(c, v.A.OtpDuration))
        .Method("validate", 0, (_, v) => Check(v.A, "otp"));

    internal static readonly JsClass<TokenConfig> TokenConfigClass = new JsClass<TokenConfig>("TokenConfig")
        .Value("secret", t => t.Secret, (t, v) => t.Secret = GoCast.ToString(v))
        .Value("duration", t => t.Duration, (t, v) => t.Duration = GoCast.ToInt64(v))
        .JsonFields()
        .Method("durationTime", 0, (c, t) => Seconds(c, t.Duration))
        .Method("validate", 0, (_, t) => Check(NewOptions(o => o.AuthToken = t), "authToken"));

    internal static readonly JsClass<EmailTemplate> EmailTemplateClass = new JsClass<EmailTemplate>("EmailTemplate")
        .Value("subject", t => t.Subject, (t, v) => t.Subject = GoCast.ToString(v))
        .Value("body", t => t.Body, (t, v) => t.Body = GoCast.ToString(v))
        .JsonFields()
        .Method("validate", 0, (_, t) => Check(NewOptions(o => o.VerificationTemplate = t), "verificationTemplate"))
        // EmailTemplate.Resolve: each placeholder replaced in the subject and the body
        .Method("resolve", 1, (c, t) =>
        {
            var (subject, body) = (t.Subject, t.Body);
            if (c.Any(0) is Dictionary<string, object?> placeholders)
                foreach (var (key, value) in placeholders)
                {
                    if (key.Length == 0) continue;
                    var text = GoCast.ToString(value);
                    subject = subject.Replace(key, text, StringComparison.Ordinal);
                    body = body.Replace(key, text, StringComparison.Ordinal);
                }
            return c.Return(new List<object?> { subject, body });
        });

    internal static readonly JsClass<OAuth2Provider> ProviderClass = new JsClass<OAuth2Provider>("OAuth2ProviderConfig")
        .Value("pkce", p => p.Pkce, (p, v) => p.Pkce = v is null ? null : GoCast.ToBool(v))
        .Value("name", p => p.Name, (p, v) => p.Name = GoCast.ToString(v))
        .Value("clientId", p => p.ClientId, (p, v) => p.ClientId = GoCast.ToString(v))
        .Value("clientSecret", p => p.ClientSecret, (p, v) => p.ClientSecret = GoCast.ToString(v))
        .Value("authURL", p => p.AuthUrl, (p, v) => p.AuthUrl = GoCast.ToString(v))
        .Value("tokenURL", p => p.TokenUrl, (p, v) => p.TokenUrl = GoCast.ToString(v))
        .Value("userInfoURL", p => p.UserInfoUrl, (p, v) => p.UserInfoUrl = GoCast.ToString(v))
        .Value("displayName", p => p.DisplayName, (p, v) => p.DisplayName = GoCast.ToString(v))
        .Value("extra", p => p.Extra is null ? null : GoCast.Plain(Json.Parse(p.Extra).RootElement),
            (p, v) => p.Extra = v is null ? null : GoJsonWriter.TryMarshal(v))
        .JsonFields()
        .Method("validate", 0, (_, p) =>
        {
            var errors = new ErrorTree();
            AuthOptions.ValidateProvider(p, errors);
            return SettingsBinds.Throw(errors);
        })
        .Method("initProvider", 0, (c, p) => c.Return(OAuth2.Provider.Init(p) ?? throw new GoError("missing provider " + p.Name)));

    /// <summary>Makes sure the classes above are registered.</summary>
    public static void Init()
    {
        GC.KeepAlive(CollectionClass);
        FieldClass.Variant = f => FieldClasses.GetValueOrDefault(((Field)f).Type);
    }

    // ---- constructors and unmarshal ---------------------------------------------------------------------------------

    public static void Bind(JsRuntime rt)
    {
        // new Collection(data): PocketBase's structConstructorUnmarshal into a blank collection, whose UnmarshalJSON
        // starts from NewCollection(type, name, id) (the default id and system fields), then decodes the data on top.
        CoreBinds.Constructor(rt, "Collection", 1, CollectionClass, (vm, args) =>
        {
            var json = JsonOf(JsConvert.Export(vm, JsVm.Arg(args, 0)));
            var c = json is { ValueKind: JsonValueKind.Object } body
                ? NewCollection(Field.Str(body, "type"), Field.Str(body, "name"), Field.Str(body, "id"))
                : new Collection { Type = "" };
            try
            {
                if (json is { ValueKind: JsonValueKind.Object } data) Unmarshal(c, data);
            }
            catch (GoError)
            {
                // structConstructorUnmarshal ignores the error: the keys decoded before it stay
            }
            return c;
        });
        CoreBinds.Constructor(rt, "FieldsList", 1, FieldsListClass, (vm, args) =>
        {
            var list = new List<Field>();
            if (JsonOf(JsConvert.Export(vm, JsVm.Arg(args, 0))) is { ValueKind: JsonValueKind.Array } items)
                foreach (var f in FieldsFromJson(items)) Add(list, -1, f);
            return list;
        });
        // new Field(data): a field of data's type, given its default id as FieldsList's add gives it (PocketBase
        // unmarshals [data] into a FieldsList); null for an unknown type.
        CoreBinds.Constructor(rt, "Field", 1, FieldClass, (vm, args) =>
        {
            if (JsonOf(JsConvert.Export(vm, JsVm.Arg(args, 0))) is not { ValueKind: JsonValueKind.Object } data) return null!;
            var list = new List<Field>();
            try
            {
                foreach (var f in FieldsFromJson(data)) Add(list, -1, f);
            }
            catch (GoError)
            {
                // an unknown type: the FieldsList stays empty
            }
            return list.Count > 0 ? list[0] : null!; // the constructor gives null for no instance
        });
        // new TextField(data) and the rest: the struct decoded from data, with no default id.
        foreach (var (type, goName) in GoTypeNames)
            CoreBinds.Constructor(rt, goName, 1, FieldClasses[type], (vm, args) =>
                ReadField(JsonOf(JsConvert.Export(vm, JsVm.Arg(args, 0))), type, defaultId: false));
    }

    /// <summary>PocketBase's NewCollection: the default id ("pbc_" + CRC-32 of type and name) and system fields.</summary>
    static Collection NewCollection(string type, string name, string id) => CollectionJson.NewCollection(type, name, id);

    /// <summary>
    /// Go's json.Unmarshal of <paramref name="data"/> onto a collection: the keys sent replace their values ("fields"
    /// the whole list, as FieldsList's UnmarshalJSON resets it), null clears a rule, and an auth collection's options
    /// merge as the collections API merges them.
    /// </summary>
    internal static void Unmarshal(Collection c, JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Object) throw new GoError("json: cannot unmarshal into Go value of type core.Collection");
        try
        {
            CollectionJson.Unmarshal(c, data);
        }
        catch (CollectionJsonException ex)
        {
            throw new GoError(ex.Message);
        }
    }

    // ---- helpers ------------------------------------------------------------------------------------------------------

    static string? Marshal(Collection c) => GoJsonWriter.TryMarshal(c);

    internal static string MarshalFields(List<Field> fields) => GoJsonWriter.Text(w =>
    {
        w.WriteStartArray();
        foreach (var f in fields) f.Write(w);
        w.WriteEndArray();
    });

    static string? Rule(object? v) => v is null ? null : GoCast.ToString(v);

    static List<string> Strings(object? v) => v switch
    {
        JsonStringArray a => [.. a.Items],
        List<string> l => [.. l],
        System.Collections.IEnumerable e and not string => e.Cast<object?>().Select(GoCast.ToString).ToList(),
        _ => [],
    };

    static JsonElement? JsonOf(object? value) => value is null ? null : UtilBinds.GoValueJson(value, out _);

    static byte[] Bytes(object? value) => value switch
    {
        byte[] b => b,
        string s => System.Text.Encoding.UTF8.GetBytes(s),
        List<object?> l => l.Select(x => unchecked((byte)GoCast.ToInt64(x))).ToArray(),
        _ => [],
    };

    static TokenConfig Token(object? v, TokenConfig current) => v switch
    {
        TokenConfig t => t,
        Dictionary<string, object?> map => new TokenConfig
        {
            Secret = map.TryGetValue("secret", out var s) ? GoCast.ToString(s) : current.Secret,
            Duration = map.TryGetValue("duration", out var d) ? GoCast.ToInt64(d) : current.Duration,
        },
        _ => current,
    };

    static EmailTemplate Template(object? v, EmailTemplate current) => v switch
    {
        EmailTemplate t => t,
        Dictionary<string, object?> map => new EmailTemplate
        {
            Subject = map.TryGetValue("subject", out var s) ? GoCast.ToString(s) : current.Subject,
            Body = map.TryGetValue("body", out var b) ? GoCast.ToString(b) : current.Body,
        },
        _ => current,
    };

    static List<OAuth2Provider> Providers(object? v)
    {
        var result = new List<OAuth2Provider>();
        if (v is not System.Collections.IEnumerable items || v is string) return result;
        foreach (var item in items)
            if (ProviderOf(item) is { } p) result.Add(p);
        return result;
    }

    // A provider, or one made from a plain object's fields; null for anything else
    static OAuth2Provider? ProviderOf(object? item)
    {
        if (item is OAuth2Provider p) return p;
        if (item is not Dictionary<string, object?> map) return null;
        var provider = new OAuth2Provider();
        foreach (var (key, value) in map)
            switch (key)
            {
                case "pkce": provider.Pkce = value is null ? null : GoCast.ToBool(value); break;
                case "name": provider.Name = GoCast.ToString(value); break;
                case "clientId": provider.ClientId = GoCast.ToString(value); break;
                case "clientSecret": provider.ClientSecret = GoCast.ToString(value); break;
                case "authURL": provider.AuthUrl = GoCast.ToString(value); break;
                case "tokenURL": provider.TokenUrl = GoCast.ToString(value); break;
                case "userInfoURL": provider.UserInfoUrl = GoCast.ToString(value); break;
                case "displayName": provider.DisplayName = GoCast.ToString(value); break;
                case "extra": provider.Extra = value is null ? null : GoJsonWriter.TryMarshal(value); break;
            }
        return provider;
    }

    static List<Field> FieldList(object? v)
    {
        var result = new List<Field>();
        if (v is not System.Collections.IEnumerable items || v is string) return result;
        foreach (var item in items) Add(result, -1, FieldArg(item));
        return result;
    }

    static Field FieldArg(object? v) => v switch
    {
        Field f => f,
        Dictionary<string, object?> map when JsonOf(map) is { } json => FieldsFromJson(json).FirstOrDefault()
            ?? throw new GoError("missing or unknown field type in " + json.GetRawText()),
        _ => throw new JsErrorException(JsErrorKind.TypeError, "expects a field"),
    };

    internal static IEnumerable<Field> FieldsFromJson(byte[] json)
    {
        JsonElement root;
        try
        {
            root = Json.Parse(json).RootElement;
        }
        catch (JsonException ex)
        {
            throw new GoError("failed to unmarshal the provided JSON - expects array of objects or just single object: " + ex.Message);
        }
        return FieldsFromJson(root);
    }

    // PocketBase's fieldWithType decode: the type picks the field, unknown types fail.
    internal static List<Field> FieldsFromJson(JsonElement json)
    {
        try
        {
            return CollectionJson.FieldsFromJson(json);
        }
        catch (CollectionJsonException ex)
        {
            throw new GoError(ex.Message);
        }
    }

    static Field ReadField(JsonElement? data, string type, bool defaultId) => CollectionJson.ReadField(data, type, defaultId);

    /// <summary>FieldsList's add (<see cref="CollectionJson.AddField"/>).</summary>
    internal static void Add(List<Field> list, int pos, Field field) => CollectionJson.AddField(list, pos, field);

    static string? GetIndex(Collection c, string name) =>
        c.Indexes.FirstOrDefault(i => string.Equals(IndexDef.Parse(i).IndexName, name, StringComparison.OrdinalIgnoreCase));

    static void RemoveIndex(Collection c, string name)
    {
        var at = c.Indexes.FindIndex(i => string.Equals(IndexDef.Parse(i).IndexName, name, StringComparison.OrdinalIgnoreCase));
        if (at >= 0) c.Indexes.RemoveAt(at);
    }

    static void AddIndex(Collection c, string name, bool unique, string columns, string where)
    {
        RemoveIndex(c, name);
        c.Indexes.Add("CREATE " + (unique ? "UNIQUE " : "") + "INDEX `" + name + "` ON `" + c.Name + "` (" + columns + ")" + (where.Length > 0 ? " WHERE " + where : ""));
    }
}
