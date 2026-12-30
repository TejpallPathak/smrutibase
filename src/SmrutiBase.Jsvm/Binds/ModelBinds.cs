using System.Text;
using System.Text.Json;
using SmrutiBase.Jsvm.QuickJs;
using SmrutiBase.Jsvm.Runtime;

namespace SmrutiBase.Jsvm.Binds;

/// <summary>
/// The record and app API of PocketBase's JavaScript hooks (B9 phase 2 step 3): <c>core.Record</c>, <c>core.ExternalAuth</c>,
/// <c>types.DateTime</c>, <c>types.JSONRaw</c>, <c>types.GeoPoint</c>, the app's finders, saves and settings, and its
/// logger, with the names, values and errors goja gives a PocketBase hook.
/// </summary>
internal static class ModelBinds
{
    /// <summary>The error PocketBase's finders give for nothing found (Go's sql.ErrNoRows).</summary>
    internal const string NoRows = "sql: no rows in result set";

    // ---- types.DateTime -------------------------------------------------------------------------------------------

    internal static readonly JsClass<GoInstant> DateTimeClass = new JsClass<GoInstant>("DateTime")
        .Method("string", 0, (c, t) => c.Vm.NewString(GoDate.Format(t)))
        .Method("unix", 0, (c, t) => JSValue.Number(t.Sec))
        .Method("isZero", 0, (c, t) => JSValue.Bool(t.IsZero))
        .Method("add", 1, (c, t) => c.Return(AddNanos(t, c.Int(0))))
        .Method("sub", 1, (c, t) => c.Return(new GoDurationValue(Sub(t, Instant(c.Any(0))))))
        .Method("addDate", 3, (c, t) => c.Return(AddDate(t, c.Int(0), c.Int(1), c.Int(2))))
        .Method("after", 1, (c, t) => JSValue.Bool(Compare(t, Instant(c.Any(0))) > 0))
        .Method("before", 1, (c, t) => JSValue.Bool(Compare(t, Instant(c.Any(0))) < 0))
        .Method("compare", 1, (c, t) => JSValue.Int32(Compare(t, Instant(c.Any(0)))))
        .Method("equal", 1, (c, t) => JSValue.Bool(Compare(t, Instant(c.Any(0))) == 0))
        .Method("time", 0, (c, t) => c.Return(t.Time))
        .Method("value", 0, (c, t) => c.Vm.NewString(GoDate.Format(t)))
        .Action("scan", 1, (c, _) => c.Vm.SetHost(c.This, GoDate.ParseWithPlace(c.Any(0))))
        .Action("unmarshalJSON", 1, (c, _) =>
        {
            using var doc = DecodeJson(SecurityBinds.Bytes(c.Vm, c.Args, 0), GoShape.String);
            c.Vm.SetHost(c.This, GoDate.ParseWithPlace(doc.RootElement.ValueKind == JsonValueKind.String ? doc.RootElement.GetString() : ""));
        })
        .MarshalJson(t => GoJsonWriter.TryMarshal(GoDate.Format(t)))
        .Json(t => GoJsonWriter.TryMarshal(GoDate.Format(t)))
        .Stringer(GoDate.Format);

    /// <summary>PocketBase's types.JSONRaw: a byte slice to JavaScript (an array of the bytes) whose string form is the JSON.</summary>
    internal static readonly JsClass<GoJsonRaw> JsonRawClass = new JsClass<GoJsonRaw>("JSONRaw")
        .ArrayOf(j => Encoding.UTF8.GetBytes(j.Raw ?? "").Select(b => (object)(long)b))
        .Method("string", 0, (c, j) => c.Vm.NewString(j.ToString()))
        .Method("value", 0, (c, j) => c.Vm.NewString(j.ToString()))
        .Action("scan", 1, (c, _) => SetRaw(c, c.Any(0) switch
        {
            null => "",
            string s => s,
            byte[] b => GoUtf8.Decode(b),
            GoJsonRaw r => r.Raw ?? "",
            var v => GoJsonWriter.TryMarshal(v, null, null, out var error) ?? throw new GoError(error ?? "json: unsupported value"),
        }))
        .Action("unmarshalJSON", 1, (c, _) => SetRaw(c, GoUtf8.Decode(SecurityBinds.Bytes(c.Vm, c.Args, 0))))
        .MarshalJson(j => j.ToString())
        .Stringer(j => j.ToString());

    internal static readonly JsClass<GeoPoint> GeoPointClass = new JsClass<GeoPoint>("GeoPoint")
        .Replaced("lon", p => JSValue.Number(p.Lon), (vm, p, v) => p with { Lon = v.IsNullish ? 0 : vm.ToNumber(v) })
        .Replaced("lat", p => JSValue.Number(p.Lat), (vm, p, v) => p with { Lat = v.IsNullish ? 0 : vm.ToNumber(v) })
        .Action("scan", 1, (c, p) => c.Vm.SetHost(c.This, ScanPoint(c, p)))
        .Method("asMap", 0, (c, p) => c.Return(new Dictionary<string, object?> { ["lon"] = p.Lon, ["lat"] = p.Lat }))
        .Method("string", 0, (c, p) => c.Vm.NewString(p.ToString()))
        .Method("value", 0, (c, p) => c.Vm.NewString(p.ToString()))
        .Json(p => p.ToString())
        .Stringer(p => p.ToString());

    /// <summary>Go's json.Unmarshal (v2) of <paramref name="data"/> into <paramref name="shape"/>: the document, or Go's error.</summary>
    internal static JsonDocument DecodeJson(byte[] data, GoShape shape)
    {
        if (GoJsonText.FirstError(data, whole: true) is { } broken) throw new GoError(shape.FirstError(broken, exactNames: true));
        var doc = global::SmrutiBase.Json.Parse(data);
        if (shape.Check(doc.RootElement, exactNames: true) is not { } error) return doc;
        doc.Dispose();
        throw new GoError(error);
    }

    // JSONRaw's bytes replaced: the array shows the new ones
    static void SetRaw(JsCall c, string raw)
    {
        c.Vm.ReplaceGoValue(c.This, new GoJsonRaw(raw));
        JsRuntime.Of(c.Vm).FillArray(c.This, Encoding.UTF8.GetBytes(raw).Select(b => (object)(long)b));
    }

    static readonly GoShape PointShape = GoShape.Struct("types.GeoPoint", ("lon", GoShape.Float64), ("lat", GoShape.Float64));

    // GeoPoint.Scan: null and "" leave the point as it is, JSON sets the members it has
    static GeoPoint ScanPoint(JsCall c, GeoPoint point)
    {
        byte[] data;
        switch (c.Any(0))
        {
            case null: return point;
            case GeoPoint other: return other;
            case string s: data = Encoding.UTF8.GetBytes(s); break;
            case byte[] b: data = b; break;
            case GoJsonRaw r: data = Encoding.UTF8.GetBytes(r.Raw ?? ""); break;
            case var v:
                data = Encoding.UTF8.GetBytes(GoJsonWriter.TryMarshal(v, null, null, out var error)
                    ?? throw ScanError(c, "unable to marshalize value for scanning: " + error));
                break;
        }
        if (data.Length == 0) return point;
        try
        {
            using var doc = DecodeJson(data, PointShape);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return default; // null
            double Read(string name, double old) => doc.RootElement.TryGetProperty(name, out var v) ? v.ValueKind == JsonValueKind.Number ? v.GetDouble() : 0 : old;
            return new GeoPoint(Read("lon", point.Lon), Read("lat", point.Lat));
        }
        catch (GoError error)
        {
            throw ScanError(c, error.Message);
        }
    }

    static GoError ScanError(JsCall c, string error) =>
        new("[GeoPoint] unable to scan value " + CommandBinds.Sprintf("%v", c, 0) + ": " + error);

    // ---- core.Record ----------------------------------------------------------------------------------------------

    internal static readonly JsClass<Rec> RecordClass = new JsClass<Rec>("Record")
        .Embedded("baseModel", () => RecordModelClass!)
        .Property("id", (vm, r) => vm.NewString(r.Id), (vm, r, v) => r.Set("id", JsConvert.String(vm, v)))
        .Method("collection", 0, (c, r) => c.Return(r.Collection))
        .Method("tableName", 0, (c, r) => c.Vm.NewString(r.Collection.Name))
        .Method("baseFilesPath", 0, (c, r) => c.Vm.NewString(r.Collection.Id + "/" + r.Id))
        .Method("isNew", 0, (c, r) => JSValue.Bool(r.IsNew))
        .Action("markAsNew", 0, (c, r) => r.MarkAsNew())
        .Action("markAsNotNew", 0, (c, r) => r.MarkAsNotNew())
        .Method("original", 0, (c, r) => c.Return(r.Original()))
        .Method("fresh", 0, (c, r) => c.Return(r.Fresh()))
        .Method("clone", 0, (c, r) => c.Return(r.Clone()))
        .Method("get", 1, (c, r) => c.Return(r.GoGet(c.String(0))))
        .Action("set", 2, (c, r) => r.Set(c.String(0), Arg(c, 1)))
        .Method("setIfFieldExists", 2, (c, r) =>
        {
            var key = c.String(0);
            var field = r.FieldForKey(key);
            if (field is not null) r.SetField(field, key, Arg(c, 1));
            return c.Return(field);
        })
        .Action("load", 1, (c, r) =>
        {
            if (!c[0].IsNullish) r.Load(CollectionBinds.AnyMapParam(c, 0));
        })
        .Method("getString", 1, (c, r) => c.Vm.NewString(r.GetString(c.String(0))))
        .Method("getInt", 1, (c, r) => JSValue.Number(r.GetInt64(c.String(0)))) // Go's int has 64 bits
        .Method("getInt64", 1, (c, r) => JSValue.Number(r.GetInt64(c.String(0))))
        .Method("getFloat", 1, (c, r) => JSValue.Number(r.GetFloat(c.String(0))))
        .Method("getBool", 1, (c, r) => JSValue.Bool(r.GetBool(c.String(0))))
        .Method("getStringSlice", 1, (c, r) => c.Return(r.GetStringSlice(c.String(0))))
        .Method("getDateTime", 1, (c, r) => c.Return(GoDate.ParseWithPlace(r.GoGet(c.String(0)))))
        .Method("getGeoPoint", 1, (c, r) => c.Return(r.GetGeoPoint(c.String(0))))
        .Method("getUnsavedFiles", 1, (c, r) => c.Return(r.GetUnsavedFiles(c.String(0))))
        .Method("getUploadedFiles", 1, (c, r) =>
        {
            Console.Error.Write(SmrutiApp.GoLogTime() + " Please replace GetUploadedFiles with GetUnsavedFiles\n");
            return c.Return(r.GetUnsavedFiles(c.String(0)));
        })
        .Method("ignoreUnchangedFields", 1, (c, r) =>
        {
            r.IgnoreUnchangedFields(c.Bool(0));
            return c.Vm.Dup(c.This);
        })
        .Action("unmarshalJSON", 1, (c, r) => r.Load(CoreBinds.JsonMap(c)))
        .MarshalJson(r => GoJsonWriter.TryMarshal(r))
        .Method("email", 0, (c, r) => c.Vm.NewString(r.Email()))
        .Action("setEmail", 1, (c, r) => r.SetEmail(c.String(0)))
        .Method("emailVisibility", 0, (c, r) => JSValue.Bool(r.EmailVisibility()))
        .Action("setEmailVisibility", 1, (c, r) => r.SetEmailVisibility(c.Bool(0)))
        .Method("verified", 0, (c, r) => JSValue.Bool(r.Verified()))
        .Action("setVerified", 1, (c, r) => r.SetVerified(c.Bool(0)))
        .Method("tokenKey", 0, (c, r) => c.Vm.NewString(r.TokenKey()))
        .Action("setTokenKey", 1, (c, r) => r.SetTokenKey(c.String(0)))
        .Action("refreshTokenKey", 0, (c, r) => r.RefreshTokenKey())
        .Action("setPassword", 1, (c, r) => r.SetPassword(c.String(0)))
        .Method("setRandomPassword", 0, (c, r) => c.Vm.NewString(r.SetRandomPassword()))
        .Method("validatePassword", 1, (c, r) => JSValue.Bool(r.ValidatePassword(c.String(0))))
        .Method("isSuperuser", 0, (c, r) => JSValue.Bool(r.IsSuperuser()))
        .Method("hide", 1, (c, r) => c.Return(r.Hide(c.Strings(0))))
        .Method("unhide", 1, (c, r) => c.Return(r.Unhide(c.Strings(0))))
        .Method("withCustomData", 1, (c, r) => c.Return(r.WithCustomData(c.Bool(0))))
        .Method("ignoreEmailVisibility", 1, (c, r) => c.Return(r.IgnoreEmailVisibility(c.Bool(0))))
        .Method("customData", 0, (c, r) => LiveViews.ToJs(c.Vm, r.CustomData()))
        .Method("publicExport", 0, (c, r) => LiveViews.ToJs(c.Vm, PublicExport(r)))
        .Method("expand", 0, (c, r) => c.Return(r.GoGet("expand")))
        .Action("setExpand", 1, (c, r) => r.Set("expand", Arg(c, 0)))
        .Action("mergeExpand", 1, (c, r) =>
        {
            if (Arg(c, 0) is Dictionary<string, object?> map)
                r.MergeExpand(map.ToDictionary(p => p.Key, p => p.Value!, StringComparer.Ordinal));
        })
        .Method("expandedOne", 1, (c, r) => c.Return(r.Expand?.GetValueOrDefault(c.String(0)) switch
        {
            Rec one => one,
            List<Rec> { Count: > 0 } many => many[0],
            _ => null,
        }))
        .Method("expandedAll", 1, (c, r) => c.Return(r.Expand?.GetValueOrDefault(c.String(0)) switch
        {
            Rec one => new List<Rec> { one },
            List<Rec> many => many,
            _ => null, // Go's nil slice
        }))
        .Method("hookTags", 0, (c, r) => c.Return(r.HookTags.ToList()))
        .Method("newAuthToken", 0, (c, r) => c.Vm.NewString(Jwt.CreateAuth(AuthCollection(r), r)))
        .Method("newStaticAuthToken", 1, (c, r) => c.Vm.NewString(Jwt.CreateStatic(AuthCollection(r), r, c.Int(0) / 1_000_000_000)))
        .Method("newVerificationToken", 0, (c, r) => c.Vm.NewString(Jwt.CreateVerification(AuthCollection(r), r)))
        .Method("newPasswordResetToken", 0, (c, r) => c.Vm.NewString(Jwt.CreatePasswordReset(AuthCollection(r), r)))
        .Method("newEmailChangeToken", 1, (c, r) => c.Vm.NewString(Jwt.CreateEmailChange(AuthCollection(r), r, c.String(0))))
        .Method("newFileToken", 0, (c, r) => c.Vm.NewString(Jwt.CreateFile(AuthCollection(r), r)))
        .Method("getRaw", 1, (c, r) => c.Return(r.GetRaw(c.String(0))))
        .Action("setRaw", 2, (c, r) => r.SetRaw(c.String(0), Arg(c, 1)))
        .Method("fieldsData", 0, (c, r) => LiveViews.ToJs(c.Vm, r.Collection.Fields.ToDictionary(f => f.Name, f => r.GoGet(f.Name), StringComparer.Ordinal)))
        // json.Unmarshal of the field's text into the value (a DynamicModel or a model; a plain object is only Go's copy)
        .Method("unmarshalJSONField", 2, (c, r) =>
        {
            var (vm, text) = (c.Vm, r.GetString(c.String(0)));
            return DbxBinds.Fill(c, 1, dst => UtilBinds.UnmarshalText(vm, text, dst));
        })
        .Method("replaceModifiers", 1, (c, r) => Arg(c, 0) is Dictionary<string, object?> data ? c.Return(r.ReplaceModifiers(data)) : JSValue.Null)
        .Method("findFileFieldByFile", 1, (c, r) =>
        {
            var name = c.String(0);
            return c.Return(r.Collection.Fields.FirstOrDefault(f => f.Type == "file" && r.GetStringSlice(f.Name).Contains(name, StringComparer.Ordinal)));
        })
        .Method("dbExport", 1, (c, r) => LiveViews.ToJs(c.Vm, r.Collection.Fields.ToDictionary(f => f.Name,
            f => f.Type == "password" ? r.GoGet(f.Name + ":hash") : r.GetRaw(f.Name), StringComparer.Ordinal)))
        .Action("postScan", 0, (_, r) => r.PostScan())
        .Method("pk", 0, (c, r) => c.Vm.NewString(r.Id))
        .Method("lastSavedPK", 0, (c, r) => c.Vm.NewString(r.LastSavedPK))
        .Json(r => GoJsonWriter.TryMarshal(r));

    static readonly JsClass<Rec> RecordModelClass = RecordClass.View("BaseModel");

    /// <summary>PocketBase's core.ExternalAuth: a record of <c>_externalAuths</c> with its own getters.</summary>
    internal sealed class ExternalAuth(Rec record) : AppBinds.RecordProxy(record);

    internal static readonly JsClass<ExternalAuth> ExternalAuthClass = AppBinds.RefClass<ExternalAuth>("ExternalAuth", "_externalAuths")
        .Method("provider", 0, (c, a) => c.Vm.NewString(a.Record.GetString("provider")))
        .Action("setProvider", 1, (c, a) => a.Record.Set("provider", c.String(0)))
        .Method("providerId", 0, (c, a) => c.Vm.NewString(a.Record.GetString("providerId")))
        .Action("setProviderId", 1, (c, a) => a.Record.Set("providerId", c.String(0)));

    /// <summary>ozzo-validation's Errors (a failed save's error value): JSON of each field's own text, nested as objects.</summary>
    internal static readonly JsClass<ValidationException> ValidationErrorsClass = new JsClass<ValidationException>("Errors")
        .Method("error", 0, (c, e) => c.Vm.NewString(e.Message))
        .Stringer(e => e.Message)
        // Go returns the errors that aren't nil as the method's error, which goja throws
        .Action("filter", 0, (_, e) => throw e)
        .MarshalJson(ErrorsJson)
        .Json(ErrorsJson);

    static string? ErrorsJson(ValidationException e) => GoJsonWriter.Text(w =>
    {
        w.WriteStartObject();
        if (e.Tree is { } tree) tree.WriteMessages(w);
        else
            foreach (var (key, error) in e.Errors.OrderBy(p => p.Key, StringComparer.Ordinal))
                w.WriteString(key, GoErrorText.Raw(error));
        w.WriteEndObject();
    });

    /// <summary>
    /// Any other Go error (a GoError's <c>value</c>, the <c>e.error</c> of a hook): its text. An error that a script threw has
    /// the text and the place that PocketBase logs for it.
    /// </summary>
    static readonly JsClass<Exception> GoErrorClass = new JsClass<Exception>("error")
        .Method("error", 0, (c, e) => c.Vm.NewString(TextOf(e)))
        .Stringer(TextOf);

    static string TextOf(Exception e) => e is ScriptException script ? script.GoText : e.Message;

    // Record.PublicExport: the values of what the record's JSON shows
    static Dictionary<string, object?> PublicExport(Rec r)
    {
        var export = new Dictionary<string, object?>(StringComparer.Ordinal);
        // which fields show, and in which order: their values aren't read from the JSON, and some have none (NaN, a broken text)
        var shown = r;
        Rec Copy() => shown = ReferenceEquals(shown, r) ? r.Clone() : shown;
        foreach (var f in r.Collection.Fields)
            if (f.Type == "number" && r.RawGet(f.Name) is double.NaN or double.PositiveInfinity or double.NegativeInfinity) Copy().RawSet(f.Name, 0L);
        foreach (var i in r.BrokenJson()) Copy().RawSet(r.Collection.Columns[i].Name, null);
        using var json = global::SmrutiBase.Json.Parse(GoJsonWriter.TryMarshal(shown) ?? "{}");
        var custom = r.CustomData();
        foreach (var p in json.RootElement.EnumerateObject())
            export[p.Name] = p.Name is "collectionId" ? r.Collection.Id
                : p.Name is "collectionName" ? r.Collection.Name
                : p.Name is not "expand" && !r.Collection.Fields.Exists(f => f.Name == p.Name) && custom.TryGetValue(p.Name, out var value) ? value
                : r.GoGet(p.Name);
        return export;
    }

    // ---- the app ----------------------------------------------------------------------------------------------------

    // *core.BaseApp: the app a transaction gives, and the embedded field of the program's own (pocketbase.PocketBase)
    internal static readonly JsClass<SmrutiApp> BaseAppClass;

    static ModelBinds()
    {
        BaseAppClass = new JsClass<SmrutiApp>("BaseApp", AppClass, register: false);
        AppClass.Variant = app => ((SmrutiApp)app).IsTransactional ? BaseAppClass : null;
    }

    internal static readonly JsClass<SmrutiApp> AppClass = AppBinds.AddTo(new JsClass<SmrutiApp>("App")
        .Embedded("app", () => BaseAppClass!)
        .Method("store", 0, (c, app) => c.Return(app.Store()))
        .Method("dataDir", 0, (c, app) => c.Vm.NewString(app.DataDir))
        .Method("isBootstrapped", 0, (c, app) => JSValue.Bool(app.IsBootstrapped()))
        .Method("isDev", 0, (c, app) => JSValue.Bool(app.IsDev()))
        .Method("logger", 0, (c, app) => c.Return(app.Logger()))
        // The app's live settings, as PocketBase hands out its *Settings: a change shows at once, and a second call in
        // the same transaction (two migrations in a row) sees what the first changed. A save reloads them after commit.
        .Method("settings", 0, (c, app) => c.Return(app.Settings()))
        .Method("findRecordsByFilter", 6, (c, app) =>
        {
            var collection = CollectionArg(app, c.Any(0));
            var filter = c.String(1);
            var sort = c.String(2);
            var limit = (int)Math.Clamp(c.Int(3), int.MinValue, int.MaxValue);
            var offset = (int)Math.Clamp(c.Int(4), int.MinValue, int.MaxValue);
            var parameters = Params(c, 5);
            return c.Return(Find(app, () => app.FindRecordsByFilter(collection, filter, sort, limit, offset, parameters)));
        })
        .Method("findFirstRecordByFilter", 3, (c, app) =>
        {
            var collection = CollectionArg(app, c.Any(0));
            var filter = c.String(1);
            var parameters = Params(c, 2);
            return c.Return(Find(app, () => app.FindFirstRecordByFilter(collection, filter, parameters)) ?? throw new GoError(NoRows));
        })
        .Method("findFirstRecordByData", 3, AppBinds.FindFirstRecordByData)
        .Method("findAuthRecordByEmail", 2, (c, app) =>
        {
            Collection collection;
            try { collection = CollectionArg(app, c.Any(0)); }
            catch (GoError ex) { throw new GoError("failed to fetch auth collection: " + ex.Message); }
            if (!collection.IsAuth) throw new GoError("\"" + collection.Name + "\" is not an auth collection");
            return c.Return(app.FindAuthRecordByEmail(collection.Id, c.String(1)) ?? throw new GoError(NoRows));
        })
        // A copy: changing it changes nothing until it is saved (PocketBase's FindCollectionByNameOrId reads it again).
        .Method("findCollectionByNameOrId", 1, (c, app) => c.Return(CollectionArg(app, c.String(0)).Clone()))
        .Method("findCachedCollectionByNameOrId", 1, (c, app) => c.Return(CollectionArg(app, c.String(0)).Clone()))
        .Method("findAllCollections", 1, (c, app) => c.Return(app.FindAllCollections(c.Strings(0))))
        .Action("save", 1, (c, app) => CoreBinds.Wait(app.SaveModelAsync(ModelArg(app, c), withValidations: true)))
        .Action("saveNoValidate", 1, (c, app) => CoreBinds.Wait(app.SaveModelAsync(ModelArg(app, c), withValidations: false)))
        .Action("validate", 1, (c, app) => CoreBinds.Wait(app.ValidateModelAsync(ModelArg(app, c))))
        .Action("delete", 1, (c, app) => CoreBinds.Wait(app.DeleteModelAsync(ModelArg(app, c))))
        .Action("runInTransaction", 1, (c, app) => RunInTransaction(c, app, "runInTransaction", app.RunInTransactionAsync))
        // dbx's builders (DbxBinds): the dual one (SELECT and WITH on the readers, the rest on the writer), the
        // concurrent and nonconcurrent ones, on the data or the auxiliary database; inside a transaction they join it.
        .Method("db", 0, (c, app) => c.Return(DbxBinds.Builder(app, DbxRoute.Dual, aux: false)))
        .Method("concurrentDB", 0, (c, app) => c.Return(DbxBinds.Builder(app, DbxRoute.Concurrent, aux: false)))
        .Method("nonconcurrentDB", 0, (c, app) => c.Return(DbxBinds.Builder(app, DbxRoute.Nonconcurrent, aux: false)))
        .Method("auxDB", 0, (c, app) => c.Return(DbxBinds.Builder(app, DbxRoute.Dual, aux: true)))
        .Method("auxConcurrentDB", 0, (c, app) => c.Return(DbxBinds.Builder(app, DbxRoute.Concurrent, aux: true)))
        .Method("auxNonconcurrentDB", 0, (c, app) => c.Return(DbxBinds.Builder(app, DbxRoute.Nonconcurrent, aux: true)))
        .Method("recordQuery", 1, (c, app) => c.Return(DbxBinds.RecordQuery(app, c.Any(0))))
        .Method("collectionQuery", 0, (c, app) => c.Return(DbxBinds.ModelQuery(app, "_collections", aux: false)))
        .Method("logQuery", 0, (c, app) => c.Return(DbxBinds.ModelQuery(app, "_logs", aux: true)))
        .Method("modelQuery", 1, (c, app) => c.Return(DbxBinds.ModelQuery(app, DbxBinds.TableOf(c.Any(0)), aux: false)))
        .Method("auxModelQuery", 1, (c, app) => c.Return(DbxBinds.ModelQuery(app, DbxBinds.TableOf(c.Any(0)), aux: true)))
        .Action("truncateCollection", 1, (c, app) => CoreBinds.Wait(Model(c.Any(0)) switch
        {
            Collection col => app.TruncateCollectionAsync(col),
            var other => throw NotAModel(other),
        }))
        .Method("newMailClient", 0, (c, app) => c.Return(app.NewMailClient()))
        .Method("newFilesystem", 0, (c, app) => c.Return(app.State.Files.NewFilesystem()))
        .Method("newBackupsFilesystem", 0, (c, app) => c.Return(app.State.Backups.NewBackupsFilesystem())));

    /// <summary>Go's slog.Logger as PocketBase's <c>$app.logger()</c> gives it.</summary>
    internal static readonly JsClass<AppLogger> LoggerClass = new JsClass<AppLogger>("Logger")
        .Action("debug", 2, (c, l) => l.Debug(c.String(0), Rest(c, 1)))
        .Action("info", 2, (c, l) => l.Info(c.String(0), Rest(c, 1)))
        .Action("warn", 2, (c, l) => l.Warn(c.String(0), Rest(c, 1)))
        .Action("error", 2, (c, l) => l.Error(c.String(0), Rest(c, 1)))
        .Method("with", 1, (c, l) => c.Return(l.With(Rest(c, 0))))
        .Method("withGroup", 1, (c, l) => c.Return(l.WithGroup(c.String(0))))
        // slog's methods with a context, which PocketBase's handler doesn't use
        .Action("debugContext", 3, (c, l) => l.Debug(c.String(1), Rest(c, 2)))
        .Action("infoContext", 3, (c, l) => l.Info(c.String(1), Rest(c, 2)))
        .Action("warnContext", 3, (c, l) => l.Warn(c.String(1), Rest(c, 2)))
        .Action("errorContext", 3, (c, l) => l.Error(c.String(1), Rest(c, 2)))
        .Action("log", 4, (c, l) => l.Log(Level(c), c.String(2), Rest(c, 3)))
        .Action("logAttrs", 4, (c, l) => l.Log(Level(c), c.String(2), [.. Rest(c, 3).Select(a => a is Dictionary<string, object?> attr
            ? new LogAttr(GoCast.ToString(attr.GetValueOrDefault("key")), attr.GetValueOrDefault("value")) : a)]))
        .Method("enabled", 2, (c, l) => JSValue.Bool(l.Enabled(Level(c))))
        .Method("handler", 0, (c, l) => c.Return(new LogHandlerView(l)));

    static int Level(JsCall c) => (int)Math.Clamp(c.Int(1), int.MinValue, int.MaxValue);

    /// <summary>The logger's slog.Handler (PocketBase's logger.BatchHandler).</summary>
    internal sealed class LogHandlerView(AppLogger logger) : IGoPart
    {
        public AppLogger Logger { get; } = logger;
        object IGoPart.Whole => Logger;
    }

    static readonly JsClass<LogHandlerView> LogHandlerClass = new JsClass<LogHandlerView>("BatchHandler")
        .Method("enabled", 2, (c, h) => JSValue.Bool(h.Logger.Enabled(Level(c))))
        // a slog.Record made from an object: message, level and time (its attributes aren't exported fields)
        .Action("handle", 2, (c, h) =>
        {
            var record = c.Any(1) switch
            {
                Dictionary<string, object?> map => map,
                null => [],
                _ => throw SecurityBinds.Param(1, "could not convert " + SecurityBinds.GoString(c.Vm, c[1]) + " to slog.Record"),
            };
            h.Logger.HandleRecord((int)Math.Clamp(GoCast.ToInt64(record.GetValueOrDefault("level")), int.MinValue, int.MaxValue),
                GoCast.ToString(record.GetValueOrDefault("message")), [], record.GetValueOrDefault("time") is GoTime t ? t.Instant.ToDateTime() : null);
        })
        .Method("withAttrs", 1, (c, h) =>
        {
            if (c.Any(0) is not List<object?> { Count: > 0 } list) return c.Vm.Dup(c.This);
            // slog.Attr's Value has no exported fields, so goja can't make one from anything a script has
            var (key, value) = list[0] is Dictionary<string, object?> attr ? ("struct", attr.GetValueOrDefault("value")) : ("", list[0]);
            throw SecurityBinds.Param(0, "could not convert array element " + (key.Length > 0 ? "[object Object]" : GoCast.ToString(list[0])) + " to []slog.Attr at 0: could not convert " +
                (key.Length > 0 ? "struct value " + GoCast.ToString(value) + " to slog.Value for field Value: could not convert " + GoCast.ToString(value) + " to slog.Value" : GoCast.ToString(value) + " to slog.Attr"));
        })
        .Method("withGroup", 1, (c, h) => c.String(0) is { Length: > 0 } name ? c.Return(new LogHandlerView(h.Logger.WithGroup(name))) : c.Vm.Dup(c.This))
        .Action("setLevel", 1, (c, h) => h.Logger.Queue.MinLevel = c.Int(0))
        .Action("writeAll", 1, (_, h) => h.Logger.Queue.WriteSoon())
        .Json(_ => "{}");

    /// <summary>Makes sure the classes above are registered.</summary>
    public static void Init()
    {
        GC.KeepAlive(RecordClass);
        GC.KeepAlive(LogHandlerClass);
    }

    // ---- constructors -----------------------------------------------------------------------------------------------

    public static void Bind(JsRuntime rt)
    {
        // new Record(collection, data): a new record of the collection with the data loaded (PocketBase's core.NewRecord).
        CoreBinds.Constructor(rt, "Record", 2, RecordClass, (vm, args) =>
        {
            var collection = JsConvert.Export(vm, JsVm.Arg(args, 0)) as Collection;
            var record = Rec.New(Prepared(collection ?? BlankCollection()));
            if (collection is not null && JsConvert.Export(vm, JsVm.Arg(args, 1)) is Dictionary<string, object?> data) record.Load(data);
            return record;
        });

        // new DateTime(text): the date parsed as PocketBase parses dates (zero when it can't be read), or now.
        CoreBinds.Constructor(rt, "DateTime", 2, DateTimeClass, (vm, args) =>
        {
            var raw = JsVm.Arg(args, 0).IsString ? vm.ToNetString(JsVm.Arg(args, 0)) : "";
            var location = JsVm.Arg(args, 1).IsString ? vm.ToNetString(JsVm.Arg(args, 1)) : "";
            if (raw.Length == 0) return GoInstant.From(DateTime.UtcNow) with { Location = GoLocation.Local };
            // a time without a zone of its own is read in the given one (an unknown zone is UTC)
            return location.Length > 0
                ? GoDate.CastToTime(raw, GoLocation.Load(location) ?? GoLocation.Utc)
                : GoDate.ParseWithPlace(raw);
        });
    }

    // ---- helpers ------------------------------------------------------------------------------------------------------

    /// <summary>A JavaScript argument as goja exports it, with an ExternalAuth, MFA, OTP or AuthOrigin standing for its record.</summary>
    static object? Arg(JsCall c, int index) => c.Any(index) switch
    {
        IJsProxy { Target: Rec r } => r,
        var v => v,
    };

    /// <summary>A core.Model argument: a record, collection, settings or log entry.</summary>
    internal static IModel ModelArg(object? value) => Model(value) as IModel ?? throw NotAModel(value);

    static IModel ModelArg(SmrutiApp app, JsCall c)
    {
        app.CheckContext();
        return ModelArg(c.Any(0));
    }

    static object? Model(object? value) => value is IJsProxy p ? p.Target : value;

    static JsErrorException NotAModel(object? value) =>
        new(JsErrorKind.TypeError, "could not convert " + (value?.GetType().Name ?? "null") + " to core.Model");

    static object?[] Rest(JsCall c, int start)
    {
        if (start >= c.Count) return [];
        var r = new object?[c.Count - start];
        for (var i = start; i < c.Count; i++) r[i - start] = c.Any(i);
        return r;
    }

    static IReadOnlyDictionary<string, object?>? Params(JsCall c, int index) =>
        c.Any(index) as Dictionary<string, object?>;

    /// <summary>A collection argument: a Collection, or a collection's name or id; a missing one is Go's ErrNoRows.</summary>
    internal static Collection CollectionArg(SmrutiApp app, object? value) => value switch
    {
        Collection c => c,
        string name => app.FindCollectionByNameOrId(name) ?? throw new GoError(NoRows),
        _ => throw new GoError("unknown collection identifier - must be collection model, id or name"),
    };

    // The finders' errors as PocketBase gives them: an unknown collection is ErrNoRows, a bad filter its message.
    internal static T Find<T>(SmrutiApp app, Func<T> find)
    {
        app.CheckContext();
        try
        {
            return find();
        }
        catch (KeyNotFoundException)
        {
            throw new GoError(NoRows);
        }
        catch (FilterException ex)
        {
            throw new GoError(ex.Message);
        }
        catch (ArgumentException ex)
        {
            throw new GoError(ex.Message);
        }
        catch (Microsoft.Data.Sqlite.SqliteException ex)
        {
            throw new GoError(Views.SqliteMessage(ex));
        }
    }

    static Collection AuthCollection(Rec r) => r.Collection.IsAuth ? r.Collection : throw new GoError("not an auth collection record");

    /// <summary>The collection with its columns matching its fields (a collection changed in JavaScript, before a new record is made of it).</summary>
    internal static Collection Prepared(Collection c)
    {
        var same = c.Columns.Length == c.Fields.Count;
        for (var i = 0; same && i < c.Fields.Count; i++) same = ReferenceEquals(c.Columns[i], c.Fields[i]) && c.ColumnIndex.TryGetValue(c.Fields[i].Name, out var at) && at == i;
        return same ? c : c.Prepare();
    }

    static Collection BlankCollection()
    {
        var c = new Collection();
        c.EnsureSystemFields();
        return c.Prepare();
    }

    // $app.runInTransaction(fn): fn(txApp) runs in one transaction, with the transaction's app; its error rolls it back
    // and is thrown on.
    internal static void RunInTransaction(JsCall c, SmrutiApp app, string name, Func<Func<Task>, Task> transaction)
    {
        var vm = c.Vm;
        if (!vm.IsFunction(c[0])) throw new JsErrorException(JsErrorKind.TypeError, name + ": expects a function");
        app.CheckContext();
        var function = vm.Dup(c[0]);
        var rt = JsRuntime.Of(vm);
        // This VM waits for a transaction it starts, so the functions given to txInfo().onComplete run in it.
        var owner = rt.TxCalls is null && Db.CurrentTx is null;
        if (owner) rt.TxCalls = new JsTxCalls(vm);
        var pump = new JsCallbackPump();
        rt.TxCalls?.Enter(pump);
        try
        {
            pump.Wait(transaction(() => pump.Invoke(() =>
            {
                var txApp = vm.ToJs(app.InTransaction());
                try
                {
                    AppBinds.CallForError(vm, function, txApp);
                }
                finally
                {
                    vm.Free(txApp);
                }
            })));
        }
        finally
        {
            rt.TxCalls?.Leave();
            if (owner)
            {
                rt.TxCalls!.Dispose();
                rt.TxCalls = null;
            }
            vm.Free(function);
        }
    }

    // ---- DateTime arithmetic (Go's time.Time in UTC) --------------------------------------------------------------

    // The other date of a comparison. PocketBase takes only a DateTime: a JavaScript Date is year 1 there, without a word,
    // and a text an error. Here both are the date they say.
    static GoInstant Instant(object? value) => value switch
    {
        GoInstant t => t,
        GoTime t => t.Instant,
        _ => GoDate.ParseDateTime(value),
    };

    static int Compare(GoInstant a, GoInstant b) => a.Sec != b.Sec ? a.Sec.CompareTo(b.Sec) : a.Nsec.CompareTo(b.Nsec);

    static GoInstant AddNanos(GoInstant t, long nanos)
    {
        var sec = t.Sec + nanos / 1_000_000_000;
        var nsec = t.Nsec + nanos % 1_000_000_000;
        if (nsec >= 1_000_000_000) { sec++; nsec -= 1_000_000_000; }
        else if (nsec < 0) { sec--; nsec += 1_000_000_000; }
        return t with { Sec = sec, Nsec = (int)nsec };
    }

    // Go's Time.Sub: the duration in nanoseconds, saturated at the int64 range.
    static long Sub(GoInstant a, GoInstant b)
    {
        var d = (Int128)(a.Sec - b.Sec) * 1_000_000_000 + (a.Nsec - b.Nsec);
        return d > long.MaxValue ? long.MaxValue : d < long.MinValue ? long.MinValue : (long)d;
    }

    // Go's Time.AddDate: years, months and days added to the civil date, then normalised (Oct 31 + 1 month = Dec 1).
    static GoInstant AddDate(GoInstant t, long years, long months, long days)
    {
        if (t.Location is not null) return GoInstant.Of(t.Time.AddDate(years, months, days)); // a day there may have 23 hours
        var dayNumber = Math.DivRem(t.Sec, 86400L, out var secOfDay);
        if (secOfDay < 0) { secOfDay += 86400; dayNumber--; }
        var (y, m, d) = CivilFromDays(dayNumber);
        var month = m - 1 + months;
        var year = y + years + Math.DivRem(month, 12L, out var mo);
        if (mo < 0) { mo += 12; year--; }
        var newDays = DaysFromCivil(year, (int)mo + 1, 1) + d - 1 + days;
        return new GoInstant(newDays * 86400 + secOfDay, t.Nsec);
    }

    // Howard Hinnant's days_from_civil and civil_from_days (proleptic Gregorian, day 0 = 1970-01-01).
    static long DaysFromCivil(long y, int m, long d)
    {
        y -= m <= 2 ? 1 : 0;
        var era = (y >= 0 ? y : y - 399) / 400;
        var yoe = y - era * 400;
        var doy = (153 * (m + (m > 2 ? -3 : 9)) + 2) / 5 + d - 1;
        var doe = yoe * 365 + yoe / 4 - yoe / 100 + doy;
        return era * 146097 + doe - 719468;
    }

    static (long Y, int M, long D) CivilFromDays(long z)
    {
        z += 719468;
        var era = (z >= 0 ? z : z - 146096) / 146097;
        var doe = z - era * 146097;
        var yoe = (doe - doe / 1460 + doe / 36524 - doe / 146096) / 365;
        var y = yoe + era * 400;
        var doy = doe - (365 * yoe + yoe / 4 - yoe / 100);
        var mp = (5 * doy + 2) / 153;
        var d = doy - (153 * mp + 2) / 5 + 1;
        var m = (int)(mp < 10 ? mp + 3 : mp - 9);
        return (m <= 2 ? y + 1 : y, m, d);
    }
}

/// <summary>A Go error from a bound function: JavaScript sees "GoError: " and the message.</summary>
internal sealed class GoError(string message) : Exception(message), IGoError;

/// <summary>
/// Waits on the VM's thread for .NET work that calls back into the same VM (<c>runInTransaction</c>'s function): a
/// callback from another thread (the work went on after an await) runs on the waiting thread, in the caller's
/// ExecutionContext (so it joins the transaction), as the VM may only run on the thread that entered it.
/// </summary>
internal sealed class JsCallbackPump
{
    readonly int _thread = Environment.CurrentManagedThreadId;
    readonly System.Collections.Concurrent.BlockingCollection<(Action Run, TaskCompletionSource Done)> _queue = new();

    public Task Invoke(Action action)
    {
        if (Environment.CurrentManagedThreadId == _thread)
        {
            action();
            return Task.CompletedTask;
        }
        var context = ExecutionContext.Capture();
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _queue.Add((() =>
        {
            if (context is null) action();
            else ExecutionContext.Run(context, static a => ((Action)a!)(), action);
        }, done));
        return done.Task;
    }

    public void Wait(Task task)
    {
        task.ContinueWith(_ => _queue.CompleteAdding(), TaskScheduler.Default);
        using var blocked = Runtime.BlockedThreads.Enter();
        foreach (var (run, done) in _queue.GetConsumingEnumerable())
        {
            try
            {
                run();
                done.SetResult();
            }
            catch (Exception ex)
            {
                done.SetException(ex);
            }
        }
        task.GetAwaiter().GetResult();
    }
}
