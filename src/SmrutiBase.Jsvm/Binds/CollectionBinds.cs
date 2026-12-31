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
        .Text("id", c => c.Id, (c, v) => c.Id = v)
        .Text("name", c => c.Name, (c, v) => c.Name = v)
        .Text("type", c => c.Type, (c, v) => c.Type = v)
        .Flag("system", c => c.System, (c, v) => c.System = v)
        .When("created", c => GoDate.ParseDateTime(c.Created), (c, v) => c.Created = GoDate.Format(v))
        .When("updated", c => GoDate.ParseDateTime(c.Updated), (c, v) => c.Updated = GoDate.Format(v))
        .Rule("listRule", c => c.ListRule, (c, v) => c.ListRule = v)
        .Rule("viewRule", c => c.ViewRule, (c, v) => c.ViewRule = v)
        .Rule("createRule", c => c.CreateRule, (c, v) => c.CreateRule = v)
        .Rule("updateRule", c => c.UpdateRule, (c, v) => c.UpdateRule = v)
        .Rule("deleteRule", c => c.DeleteRule, (c, v) => c.DeleteRule = v)
        .Text("viewQuery", c => c.ViewQuery, (c, v) => c.ViewQuery = v)
        .Value("fields", c => c.Fields, (c, v) => c.Fields = FieldList(v))
        .Property("indexes", (vm, c) => vm.ToJs(new JsonStringArray(c.Indexes)), JsClass<Collection>.SetWords((c, v) => c.Indexes = v, "types.JSONArray[string]"))
        .Value("rawOptions", c => c.RawOptions, (c, v) => c.RawOptionsSet = v switch
        {
            null => new GoJsonRaw(null),
            GoJsonRaw r => r,
            byte[] b => new GoJsonRaw(GoUtf8.Decode(b)),
            var other => new GoJsonRaw(GoCast.ToString(other)),
        })
        // the auth options (Go's embedded collectionAuthOptions)
        .Rule("authRule", c => c.Auth.AuthRule, (c, v) => c.Auth.AuthRule = v)
        .Rule("manageRule", c => c.Auth.ManageRule, (c, v) => c.Auth.ManageRule = v)
        .Part("authAlert", "core.AuthAlertConfig", c => new AuthAlertView(c.Auth))
        .Part("oauth2", "core.OAuth2Config", c => new OAuth2View(c.Auth))
        .Part("passwordAuth", "core.PasswordAuthConfig", c => new PasswordAuthView(c.Auth))
        .Part("mfa", "core.MFAConfig", c => new MfaView(c.Auth))
        .Part("otp", "core.OTPConfig", c => new OtpView(c.Auth))
        .Part("authToken", "core.TokenConfig", c => c.Auth.AuthToken)
        .Part("passwordResetToken", "core.TokenConfig", c => c.Auth.PasswordResetToken)
        .Part("emailChangeToken", "core.TokenConfig", c => c.Auth.EmailChangeToken)
        .Part("verificationToken", "core.TokenConfig", c => c.Auth.VerificationToken)
        .Part("fileToken", "core.TokenConfig", c => c.Auth.FileToken)
        .Part("verificationTemplate", "core.EmailTemplate", c => c.Auth.VerificationTemplate)
        .Part("resetPasswordTemplate", "core.EmailTemplate", c => c.Auth.ResetPasswordTemplate)
        .Part("confirmEmailChangeTemplate", "core.EmailTemplate", c => c.Auth.ConfirmEmailChangeTemplate)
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
        .Action("add", 0, (c, l) => AddAt(l, -1, FieldArgs(c, 0)))
        .Action("addAt", 1, (c, l) => AddAt(l, c.Int(0), FieldArgs(c, 1)))
        .Action("addMarshaledJSON", 1, (c, l) => AddAt(l, -1, MarshaledFields(SecurityBinds.Bytes(c.Vm, c.Args, 0))))
        .Action("addMarshaledJSONAt", 2, (c, l) =>
        {
            var pos = c.Int(0);
            AddAt(l, pos, MarshaledFields(SecurityBinds.Bytes(c.Vm, c.Args, 1)));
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
        .Action("scan", 1, (c, l) =>
        {
            var data = c.Any(0) switch
            {
                null => [],
                byte[] b => b,
                string s => System.Text.Encoding.UTF8.GetBytes(s),
                _ => throw new GoError(CommandBinds.Sprintf("failed to unmarshal FieldsList value %q", c, 0)),
            };
            Decode(l, data.Length == 0 ? "[]"u8.ToArray() : data);
        })
        .Action("unmarshalJSON", 1, (c, l) => Decode(l, SecurityBinds.Bytes(c.Vm, c.Args, 0)))
        .MarshalJson(MarshalFields)
        .Json(l => "[" + string.Join(',', l.Select(FieldJson)) + "]") // goja writes the list's structs, not its MarshalJSON
        .Stringer(l => MarshalFields(l));

    // FieldsList.UnmarshalJSON
    static void Decode(List<Field> l, byte[] json)
    {
        using var doc = ModelBinds.DecodeJson(json, CollectionJson.FieldsForm);
        SetFields(l, doc.RootElement);
    }

    // marshaledJSONtoFieldsList: a list of fields, or just one
    static List<Field> MarshaledFields(byte[] json)
    {
        var fields = new List<Field>();
        if (json.Length == 0) return fields;
        try
        {
            Decode(fields, json);
        }
        catch (GoError)
        {
            try
            {
                Decode(fields, [(byte)'[', .. json, (byte)']']);
            }
            catch (GoError error)
            {
                throw new GoError("failed to unmarshal the provided JSON - expects array of objects or just single object: " + error.Message);
            }
        }
        return fields;
    }

    static void AddAt(List<Field> l, long pos, List<Field> fields)
    {
        var at = (int)Math.Min(pos, l.Count);
        for (var i = 0; i < fields.Count; i++) Add(l, pos < 0 ? -1 : at + i, fields[i]);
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
                cls.Words(name, f => GetProperty(f, name)!, (f, v) => SetWords(f, name, v));
            else if (p.Key == "date" && name is "min" or "max")
                cls.When(name, f => GetProperty(f, name), (f, v) => { if (name == "min") f.DateMin = v; else f.DateMax = v; });
            else cls.Property(name, (vm, f) => vm.ToJs(GetProperty(f, name)), (vm, f, v) => SetProperty(vm, f, name, v));
        TypeMethods(cls, p.Key);
        return cls.Json(FieldJson);
    }, StringComparer.Ordinal);

    static JsClass<Field> CommonMembers(JsClass<Field> cls) => cls
        .Text("name", f => f.Name, (f, v) => f.Name = v)
        .Text("id", f => f.Id, (f, v) => f.Id = v)
        .Flag("system", f => f.System, (f, v) => f.System = v)
        .Flag("hidden", f => f.Hidden, (f, v) => f.Hidden = v)
        .Flag("presentable", f => f.Presentable, (f, v) => f.Presentable = v)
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
                case "geoPoint": return c.Return(ModelBinds.ScanPoint(c, 1, default));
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

    static void SetWords(Field f, string name, List<string> v)
    {
        switch (name)
        {
            case "exceptDomains": f.ExceptDomains = v; break;
            case "onlyDomains": f.OnlyDomains = v; break;
            case "values": f.Values = v; break;
            case "mimeTypes": f.MimeTypes = v; break;
            case "thumbs": f.Thumbs = v; break;
        }
    }

    static void SetProperty(JsVm vm, Field f, string name, JSValue v)
    {
        string Text() => v.IsNullish ? "" : SecurityBinds.GoString(vm, v);
        int Whole() => (int)Math.Clamp(JsConvert.Int(vm, v), int.MinValue, int.MaxValue);
        switch (name)
        {
            case "help": f.Help = Text(); break;
            case "min" when f.Type == "number": f.Min = v.IsNullish ? null : vm.ToNumber(v); break;
            case "max" when f.Type == "number": f.Max = v.IsNullish ? null : vm.ToNumber(v); break;
            case "min": f.Min = JsConvert.Int(vm, v) is var min && min != 0 ? min : null; break;
            case "max": f.Max = JsConvert.Int(vm, v) is var max && max != 0 ? max : null; break;
            case "pattern": f.Pattern = Text(); break;
            case "autogeneratePattern": f.AutogeneratePattern = Text(); break;
            case "required": f.Required = vm.ToBoolean(v); break;
            case "primaryKey": f.PrimaryKey = vm.ToBoolean(v); break;
            case "onlyInt": f.OnlyInt = vm.ToBoolean(v); break;
            case "maxSize": f.MaxSize = JsConvert.Int(vm, v); break;
            case "convertURLs": f.ConvertUrls = vm.ToBoolean(v); break;
            case "onCreate": f.OnCreate = vm.ToBoolean(v); break;
            case "onUpdate": f.OnUpdate = vm.ToBoolean(v); break;
            case "maxSelect": f.MaxSelect = Whole(); break;
            case "minSelect": f.MinSelect = Whole(); break;
            case "protected": f.Protected = vm.ToBoolean(v); break;
            case "collectionId": f.CollectionId = Text(); break;
            case "cascadeDelete": f.CascadeDelete = vm.ToBoolean(v); break;
            case "cost": f.Cost = Whole(); break;
        }
    }

    /// <summary>A map[string]any parameter that isn't null.</summary>
    internal static Dictionary<string, object?> AnyMapParam(JsCall c, int index) => !c[index].IsObject
        ? throw SecurityBinds.Param(index, "could not convert " + SecurityBinds.GoString(c.Vm, c[index]) + " to map[string]interface {}")
        : c.Any(index) as Dictionary<string, object?> ?? AnyMap(c.Vm, c[index]);

    /// <summary>A map[string]any from an object: a Map's pairs, or its own names, each value as Go's any; nothing from a Go value.</summary>
    static Dictionary<string, object?> AnyMap(JsVm vm, JSValue v)
    {
        var map = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (vm.GetHost(v) is not null) return map;
        vm.ForEachEntry(v, (key, value) => map[SecurityBinds.GoString(vm, key)] = JsConvert.Export(vm, value));
        return map;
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
        .Flag("enabled", v => v.A.AuthAlertEnabled, (v, x) => v.A.AuthAlertEnabled = x)
        .Part("emailTemplate", "core.EmailTemplate", v => v.A.AuthAlertTemplate)
        .JsonFields()
        .Method("validate", 0, (_, v) => Check(v.A, "authAlert"));

    internal static readonly JsClass<OAuth2View> OAuth2Class = new JsClass<OAuth2View>("OAuth2Config")
        .Parts("providers", "core.OAuth2ProviderConfig", v => v.A.Providers, (v, x) => v.A.Providers = x)
        .Part("mappedFields", "core.OAuth2KnownFields", v => new MappedFieldsView(v.A))
        .Flag("enabled", v => v.A.OAuth2Enabled, (v, x) => v.A.OAuth2Enabled = x)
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
        .Text("id", v => v.A.MappedId, (v, x) => v.A.MappedId = x)
        .Text("name", v => v.A.MappedName, (v, x) => v.A.MappedName = x)
        .Text("username", v => v.A.MappedUsername, (v, x) => v.A.MappedUsername = x)
        .Text("avatarURL", v => v.A.MappedAvatarUrl, (v, x) => v.A.MappedAvatarUrl = x)
        .JsonFields();

    internal static readonly JsClass<PasswordAuthView> PasswordAuthClass = new JsClass<PasswordAuthView>("PasswordAuthConfig")
        .Flag("enabled", v => v.A.PasswordEnabled, (v, x) => v.A.PasswordEnabled = x)
        .Words("identityFields", v => v.A.IdentityFields, (v, x) => v.A.IdentityFields = x)
        .JsonFields()
        .Method("validate", 0, (_, v) => Check(v.A, "passwordAuth"));

    internal static readonly JsClass<MfaView> MfaClass = new JsClass<MfaView>("MFAConfig")
        .Flag("enabled", v => v.A.MfaEnabled, (v, x) => v.A.MfaEnabled = x)
        .Whole("duration", v => v.A.MfaDuration, (v, x) => v.A.MfaDuration = x)
        .Text("rule", v => v.A.MfaRule, (v, x) => v.A.MfaRule = x)
        .JsonFields()
        .Method("durationTime", 0, (c, v) => Seconds(c, v.A.MfaDuration))
        .Method("validate", 0, (_, v) => Check(v.A, "mfa"));

    internal static readonly JsClass<OtpView> OtpClass = new JsClass<OtpView>("OTPConfig")
        .Flag("enabled", v => v.A.OtpEnabled, (v, x) => v.A.OtpEnabled = x)
        .Whole("duration", v => v.A.OtpDuration, (v, x) => v.A.OtpDuration = x)
        .Whole("length", v => v.A.OtpLength, (v, x) => v.A.OtpLength = x)
        .Part("emailTemplate", "core.EmailTemplate", v => v.A.OtpTemplate)
        .JsonFields()
        .Method("durationTime", 0, (c, v) => Seconds(c, v.A.OtpDuration))
        .Method("validate", 0, (_, v) => Check(v.A, "otp"));

    internal static readonly JsClass<TokenConfig> TokenConfigClass = new JsClass<TokenConfig>("TokenConfig")
        .Text("secret", t => t.Secret, (t, v) => t.Secret = v)
        .Whole("duration", t => t.Duration, (t, v) => t.Duration = v)
        .JsonFields()
        .Method("durationTime", 0, (c, t) => Seconds(c, t.Duration))
        .Method("validate", 0, (_, t) => Check(NewOptions(o => o.AuthToken = t), "authToken"));

    internal static readonly JsClass<EmailTemplate> EmailTemplateClass = new JsClass<EmailTemplate>("EmailTemplate")
        .Text("subject", t => t.Subject, (t, v) => t.Subject = v)
        .Text("body", t => t.Body, (t, v) => t.Body = v)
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
        .Property("pkce", (vm, p) => vm.ToJs(p.Pkce), (vm, p, v) => p.Pkce = v.IsNullish ? null : vm.ToBoolean(v))
        .Text("name", p => p.Name, (p, v) => p.Name = v)
        .Text("clientId", p => p.ClientId, (p, v) => p.ClientId = v)
        .Text("clientSecret", p => p.ClientSecret, (p, v) => p.ClientSecret = v)
        .Text("authURL", p => p.AuthUrl, (p, v) => p.AuthUrl = v)
        .Text("tokenURL", p => p.TokenUrl, (p, v) => p.TokenUrl = v)
        .Text("userInfoURL", p => p.UserInfoUrl, (p, v) => p.UserInfoUrl = v)
        .Text("displayName", p => p.DisplayName, (p, v) => p.DisplayName = v)
        .Property("extra", (vm, p) => vm.ToJs(p.Extra is null ? null : GoCast.Plain(Json.Parse(p.Extra).RootElement)), (vm, p, v) =>
        {
            // a map[string]any
            if (v.IsNullish) p.Extra = null;
            else if (v.IsObject) p.Extra = GoJsonWriter.TryMarshal(AnyMap(vm, v));
            else FilesystemBinds.Fail(vm, "could not convert " + SecurityBinds.GoString(vm, v) + " to map[string]interface {}");
        })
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
            var c = new Collection { Type = "" };
            try
            {
                if (DataOf(vm, args) is { ValueKind: not JsonValueKind.Null } data) Unmarshal(c, data);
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
            try
            {
                if (DataOf(vm, args) is { ValueKind: not JsonValueKind.Null } items) SetFields(list, items);
            }
            catch (GoError)
            {
                // ignored too: the list stays empty
            }
            return list;
        });
        // new Field(data): a field of data's type, given its default id as FieldsList's add gives it (PocketBase
        // unmarshals [data] into a FieldsList); an empty object for an unknown type.
        CoreBinds.Constructor(rt, "Field", 1, FieldClass, (vm, args) =>
        {
            if (DataOf(vm, args) is not { ValueKind: JsonValueKind.Object } data) return null!;
            var list = new List<Field>();
            try
            {
                if (CollectionJson.FieldForm(FieldType(data)).Check(data, exactNames: true) is null)
                    foreach (var f in FieldsFromJson(data)) Add(list, -1, f);
            }
            catch (GoError)
            {
                // an unknown type: the FieldsList stays empty
            }
            return list.Count > 0 ? list[0] : null!;
        });
        // new TextField(data) and the rest: the struct decoded from data, with no default id.
        foreach (var (type, goName) in GoTypeNames)
            CoreBinds.Constructor(rt, goName, 1, FieldClasses[type], (vm, args) =>
                ReadField(DataOf(vm, args), type, defaultId: false));
    }

    // The data of a constructor as Go's JSON; null for none, and for what Go can't write (a function).
    static JsonElement? DataOf(JsVm vm, ReadOnlySpan<JSValue> args) => JsonOf(JsConvert.ExportMarkingFunctions(vm, JsVm.Arg(args, 0)));

    static string FieldType(JsonElement data) =>
        Field.Str(data, "type") is var type && CollectionJson.FieldTypes.Contains(type) ? type : throw new GoError("missing or unknown field type in " + data.GetRawText());

    /// <summary>FieldsList's UnmarshalJSON: the list replaced by the JSON's fields, or left as it is with Go's error.</summary>
    internal static void SetFields(List<Field> list, JsonElement json)
    {
        if (CollectionJson.FieldsForm.Check(json, exactNames: true) is { } error) throw new GoError(error);
        var fields = json.ValueKind == JsonValueKind.Null ? [] : FieldsFromJson(json);
        list.Clear();
        foreach (var f in fields) Add(list, -1, f);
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

    static List<string> Strings(object? v) => v switch
    {
        JsonStringArray a => [.. a.Items],
        List<string> l => [.. l],
        System.Collections.IEnumerable e and not string => e.Cast<object?>().Select(GoCast.ToString).ToList(),
        _ => [],
    };

    static JsonElement? JsonOf(object? value) => value is null ? null : UtilBinds.GoValueJson(value, out _);

    static List<Field> FieldList(object? v)
    {
        var result = new List<Field>();
        if (v is not System.Collections.IEnumerable items || v is string) return result;
        foreach (var item in items) Add(result, -1, FieldArg(item));
        return result;
    }

    static List<Field> FieldArgs(JsCall c, int start)
    {
        var fields = new List<Field>();
        for (var i = start; i < c.Count; i++) fields.Add(FieldArg(c, i));
        return fields;
    }

    static Field FieldArg(JsCall c, int i) => c.Any(i) is { } v and (Field or Dictionary<string, object?>) ? FieldArg(v)
        : throw SecurityBinds.Param(i, "could not convert " + SecurityBinds.GoString(c.Vm, c[i]) + " to core.Field");

    static Field FieldArg(object? v) => v switch
    {
        Field f => f,
        Dictionary<string, object?> map when JsonOf(map) is { } json => FieldsFromJson(json).FirstOrDefault()
            ?? throw new GoError("missing or unknown field type in " + json.GetRawText()),
        _ => throw new JsErrorException(JsErrorKind.TypeError, "could not convert " + GoCast.ToString(v) + " to core.Field"),
    };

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
