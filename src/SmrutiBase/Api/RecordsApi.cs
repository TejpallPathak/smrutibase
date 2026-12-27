using System.Buffers;
using System.Globalization;
using System.Net.Mail;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SmrutiBase;

internal static class Req
{
    public const string AuthKey = "sb.auth";
    /// <summary>The value of @request.context in rules: "default", or "batch" for requests inside /api/batch.</summary>
    public const string ContextKey = "sb.context";
    public static AuthInfo? Auth(HttpContext ctx) => ctx.Items.TryGetValue(AuthKey, out var a) ? a as AuthInfo : null;
    public static string Context(HttpContext ctx) => ctx.Items.TryGetValue(ContextKey, out var c) && c is string s ? s : "default";

    /// <summary>No auth: 401; signed in but not a superuser: 403 (PocketBase's messages).</summary>
    public static AuthInfo RequireSuperuser(HttpContext ctx)
    {
        var a = Auth(ctx) ?? throw ApiException.Unauthorized();
        return a.IsSuperuser ? a : throw ApiException.Forbidden("The authorized record is not allowed to perform this action.");
    }

    /// <summary>A query value as Go's Query().Get reads it: the first one of a repeated key, or "".</summary>
    public static string First(Microsoft.Extensions.Primitives.StringValues values) => values.Count > 0 ? values[0] ?? "" : "";

    public static int Int(string? value, int fallback) =>
        int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : fallback;
}

internal static class Respond
{
    /// <summary>
    /// A JSON answer as PocketBase's <c>e.JSON</c> writes it: for a 2xx answer, <c>?fields=</c> keeps only the picked
    /// fields of the whole value (every item of an array).
    /// </summary>
    public static Task Json(HttpContext ctx, int status, Action<Utf8JsonWriter> write) => Picked(ctx, status, write, searchResult: false);

    /// <summary>A page of a list (PocketBase's <c>search.Result</c>): <c>?fields=</c> picks within each of its "items".</summary>
    public static Task SearchResult(HttpContext ctx, Action<Utf8JsonWriter> write) => Picked(ctx, 200, write, searchResult: true);

    /// <summary>Writes the JSON as it is: for answers that applied <c>?fields=</c> themselves (records, with their excerpts).</summary>
    internal static Task Unpicked(HttpContext ctx, int status, Action<Utf8JsonWriter> write)
    {
        var buffer = new ArrayBufferWriter<byte>(1024);
        using (var w = new Utf8JsonWriter(buffer, GoJsonEncoder.Options)) write(w);
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = "application/json";
        ctx.Response.ContentLength = buffer.WrittenCount;
        return ctx.Response.Body.WriteAsync(buffer.WrittenMemory).AsTask();
    }

    /// <summary>An answer that picks its own fields; when a modifier fails on a value, it is written again whole, as PocketBase sends it.</summary>
    internal static Task WithPicker(HttpContext ctx, int status, Picker? picker, Action<Utf8JsonWriter, Picker?> write)
    {
        if (picker is not null)
        {
            try { return Unpicked(ctx, status, w => write(w, picker)); }
            catch (PickerDataException) { }
        }
        return Unpicked(ctx, status, w => write(w, null));
    }

    private static Task Picked(HttpContext ctx, int status, Action<Utf8JsonWriter> write, bool searchResult)
    {
        var picker = status is >= 200 and <= 299 ? Picker.FromQuery(ctx.Request.Query) : null;
        if (picker is null) return Unpicked(ctx, status, write);
        var full = global::SmrutiBase.Json.WriteBytes(write);
        return WithPicker(ctx, status, picker, (w, picker) =>
        {
            if (picker is null)
            {
                w.WriteRawValue(full, skipInputValidation: true);
                return;
            }
            picker.Write(w, full, searchResult);
        });
    }

    public static Task Record(HttpContext ctx, Rec rec) =>
        WithPicker(ctx, 200, Picker.FromQuery(ctx.Request.Query), (w, picker) => RecordJson.Write(w, rec, Req.Auth(ctx), picker));

    /// <summary>
    /// recordAuthResponse's body: the record and its token, plus "meta" for OAuth2 (keys in Go's map order).
    /// ?fields= picks from the whole object ("token", "record.email", "meta.isNew"), as PocketBase applies it.
    /// </summary>
    public static Task AuthResponse(HttpContext ctx, Rec rec, string token, Action<Utf8JsonWriter>? meta = null) =>
        Json(ctx, 200, w =>
        {
            w.WriteStartObject();
            if (meta is not null)
            {
                w.WritePropertyName("meta");
                meta(w);
            }
            w.WritePropertyName("record");
            RecordJson.Write(w, rec, new AuthInfo(rec.Collection, rec));
            w.WriteString("token", token);
            w.WriteEndObject();
        });
}

internal static partial class RecordsApi
{
    /// <summary>PocketBase's bindRecordCrudApi and bindRecordAuthApi, on the "/api" group.</summary>
    internal static void Map(RouterGroup api, AppState s)
    {
        var records = api.Group("/collections/{collection}/records").Unbind(Apis.DefaultRateLimitMiddlewareId);
        records.Get("", e => List(e, s, e.PathValue("collection")));
        records.Get("/{id}", e => View(e, s, e.PathValue("collection"), e.PathValue("id")));
        records.Post("", e => Create(e, s, e.PathValue("collection"), null)).Bind(Apis.DynamicCollectionBodyLimit());
        records.Patch("/{id}", e => Update(e, s, e.PathValue("collection"), e.PathValue("id"), null)).Bind(Apis.DynamicCollectionBodyLimit());
        records.Delete("/{id}", e => Delete(e, s, e.PathValue("collection"), e.PathValue("id")));

        var g = api.Group("/collections/{collection}");
        g.Get("/auth-methods", e => AuthMethods(e.HttpContext, s, e.PathValue("collection"))).Bind(Apis.CollectionPathRateLimit("", "listAuthMethods"));
        g.Post("/auth-refresh", e => AuthRefresh(e, s)).Bind(Apis.CollectionPathRateLimit("", "authRefresh"), Apis.RequireSameCollectionContextAuth());
        g.Post("/auth-with-password", e => AuthWithPassword(e, s, e.PathValue("collection"))).Bind(Apis.CollectionPathRateLimit("", "authWithPassword", "auth"));
        g.Post("/auth-with-oauth2", e => AuthWithOAuth2(e, s, e.PathValue("collection"))).Bind(Apis.CollectionPathRateLimit("", "authWithOAuth2", "auth"));
        g.Post("/request-otp", e => RequestOtp(e, s, e.PathValue("collection"))).Bind(Apis.CollectionPathRateLimit("", "requestOTP"));
        g.Post("/auth-with-otp", e => AuthWithOtp(e, s, e.PathValue("collection"))).Bind(Apis.CollectionPathRateLimit("", "authWithOTP", "auth"));
        MapEmailRoutes(g, s);
        g.Post("/impersonate/{id}", e => Impersonate(e, s, e.PathValue("collection"), e.PathValue("id"))).Bind(Apis.RequireSuperuserAuth());
    }

    /// <summary>
    /// PocketBase's execAfterSuccessTx: when a hook runs the request inside a transaction, the answer is written once
    /// it commits (and not at all after a rollback); otherwise, and for batch items, at once.
    /// </summary>
    internal static Task WriteAfterSuccessTx(bool checkTx, AppState s, Func<Task> write) =>
        checkTx && s.Data.OnComplete(error => error is null ? write() : Task.CompletedTask) ? Task.CompletedTask : write();

    private static async Task List(RequestEvent e, AppState s, string name)
    {
        var ctx = e.HttpContext;
        var c = s.Collections.GetForRecords(name);
        RateLimits.CheckCollection(e, c, "list");
        var auth = Req.Auth(ctx);
        var superuser = auth?.IsSuperuser == true;
        if (c.ListRule is null && !superuser) throw ApiException.Forbidden();
        var q = ctx.Request.Query;
        CheckSuperuserOnlyFields(ctx, superuser);

        var page = Math.Max(1, Req.Int(Req.First(q["page"]), 1));
        var perPage = Math.Clamp(Req.Int(Req.First(q["perPage"]), 30), 1, 1000);
        var skipTotal = Req.First(q["skipTotal"]) is "1" or "true";
        var info = RequestInfo.From(ctx);
        var query = new SqlQuery();
        List<Rec> items;
        long total;
        try
        {
            // The list rule may use hidden fields; the client's filter and sort may not (unless superuser).
            var resolver = new RecordResolver(s.Collections, c, info, allowHidden: true, query.P);
            if (!superuser && c.ListRule!.Length > 0) query.Wheres.Add(FilterBuilder.BuildExpr(c.ListRule, resolver));
            resolver.AllowHidden = superuser;
            FilterBuilder.ApplyListQuery(query, resolver, Req.First(q["filter"]), Req.First(q["sort"]), c.Name);
            resolver.UpdateQuery(query);
            items = s.Records.Query(c, query, perPage, (page - 1) * perPage);
            total = skipTotal ? -1 : s.Records.Count(c, query);
        }
        catch (Exception ex) when (ex is FilterException or StoredValueException or Microsoft.Data.Sqlite.SqliteException)
        {
            // PocketBase hides filter, sort and query errors behind a generic message; the request log keeps the error.
            throw new ApiException(400, ApiException.Generic) { Details = ex.Message };
        }
        var result = new RecordsListResult
        {
            Page = page, PerPage = perPage, TotalItems = total, TotalPages = skipTotal ? -1 : (total + perPage - 1) / perPage, Items = items,
        };
        await s.App.RecordsListRequestHook.Trigger(new RecordsListRequestEvent(e, c, items, result), async le =>
        {
            // EnrichRecords, then the answer: the hook's handlers may have changed the records or the result.
            await EnrichAsync(le, s, info, le.Records, list: true);
            // PocketBase's extra precaution against timing attacks on the list rule (which filters together with the
            // client's filter): a random delay of up to 500 ms after too many searches that found nothing.
            if (!le.HasSuperuserAuth() && c.ListRule is { Length: > 0 } && Req.First(q["filter"]).Length > 0 && le.Records.Count == 0 &&
                !RateLimits.Allowed(le, "@pb_list_timing_check_" + c.Id, RateLimits.ListTimingRule))
            {
                s.App.Logger().Debug("Randomized throttle because of too many failed searches", "collectionId", c.Id);
                await RandomizedThrottle(500);
            }
            var res = le.Result;
            var viewer = Req.Auth(le.HttpContext);
            await WriteAfterSuccessTx(true, s, () => Respond.WithPicker(ctx, 200, Picker.FromQuery(q), (w, picker) =>
            {
                w.WriteStartObject();
                w.WriteStartArray("items");
                foreach (var rec in res.Items) RecordJson.Write(w, rec, viewer, picker);
                w.WriteEndArray();
                w.WriteNumber("page", res.Page);
                w.WriteNumber("perPage", res.PerPage);
                w.WriteNumber("totalItems", res.TotalItems);
                w.WriteNumber("totalPages", res.TotalPages);
                w.WriteEndObject();
            }));
        });
    }

    // PocketBase's randomizedThrottle: sleeps a random number of milliseconds below softMax.
    private static Task RandomizedThrottle(int softMax)
    {
        Span<byte> b = stackalloc byte[4];
        Crypto.Fill(b);
        return Task.Delay((int)(BitConverter.ToUInt32(b) % (uint)softMax));
    }

    /// <summary>Guests and users can't use @collection.* or @request.* in ?filter or ?sort (PocketBase's checkForSuperuserOnlyRuleFields).</summary>
    internal static void CheckSuperuserOnlyFields(HttpContext ctx, bool superuser)
    {
        if (superuser) return;
        foreach (var param in (string[])["filter", "sort"])
        {
            var v = Req.First(ctx.Request.Query[param]);
            if (v.Length == 0) continue;
            foreach (var field in (string[])["@collection.", "@request."])
                if (v.Contains(field, StringComparison.Ordinal)) throw ApiException.Forbidden("Only superusers can filter by " + field);
        }
    }

    private static Task View(RequestEvent e, AppState s, string name, string id)
    {
        var ctx = e.HttpContext;
        var c = s.Collections.GetForRecords(name);
        RateLimits.CheckCollection(e, c, "view");
        var rec = FindWithRule(ctx, s, c, id, c.ViewRule, null);
        return s.App.RecordViewRequestHook.Trigger(new RecordRequestEvent(e, c, rec), async ve =>
        {
            await EnrichAsync(ve, s, RequestInfo.From(ve.HttpContext), [ve.Record]);
            await WriteAfterSuccessTx(true, s, () => Respond.Record(ctx, ve.Record));
        });
    }

    /// <summary>
    /// PocketBase replaces requestInfo.Body with recordDataFromRequest's result before the create and update request
    /// hooks: the request hook's handlers see the resolved values (modifiers applied, hidden fields dropped for
    /// non-superusers). Done only when a handler is bound, since nothing else reads it afterwards.
    /// </summary>
    private static void ExposeResolvedBody(RequestEvent e, Rec rec, Payload payload, bool superuser)
    {
        var keepAlive = new List<JsonDocument>();
        var body = RuleBody(rec, payload, superuser, keepAlive);
        foreach (var d in keepAlive) e.Response.RegisterForDispose(d);
        e.State.Payload ??= payload;
        e.State.Info = RequestInfo.From(e.HttpContext, body);
    }

    /// <summary>
    /// PocketBase's EnrichRecords: the records go through OnRecordEnrich (with the request's data), whose default
    /// action resolves their flags (the emails the viewer may see, hidden fields for superusers) and applies ?expand.
    /// With no handler bound, only the default action runs, on <paramref name="info"/>.
    /// </summary>
    internal static async Task EnrichAsync(RequestEvent e, AppState s, RequestInfo info, IReadOnlyList<Rec> recs, bool list = false)
    {
        if (recs.Count == 0) return;
        var expand = Expander.Param(e.HttpContext);
        if (s.App.RecordEnrichHook.Length == 0)
        {
            AuthAccess.ResolveEmailVisibility(s, info, recs);
            LogExpandErrors(s, await Expander.ApplyAsync(s, info, recs, expand));
            return;
        }
        var full = await e.RequestInfoAsync();
        try
        {
            await s.App.TriggerRecordEnrichAsync(full, recs, async () =>
            {
                s.App.ResolveRecordFlags(full, recs);
                LogExpandErrors(s, await Expander.ApplyAsync(s, full, recs, expand));
            });
        }
        catch (Exception ex) when (ex is not (ApiException or AnsweredException or OperationCanceledException))
        {
            // firstApiError: an API error from a handler is the answer; anything else is this 500
            throw new ApiException(500, list ? "Failed to enrich records." : "Failed to enrich record.") { Details = ex.Message };
        }
    }

    /// <summary>
    /// PocketBase's apis.EnrichRecords for a script's own route: the enrich hooks, the emails and hidden fields the
    /// signed-in record may see (kept on the records, as the script writes them itself), and the relations of
    /// <paramref name="defaultExpands"/> and ?expand. A hook's error is thrown on.
    /// </summary>
    internal static async Task EnrichRecordsAsync(RequestEvent e, IReadOnlyList<Rec> recs, IEnumerable<string> defaultExpands)
    {
        if (recs.Count == 0) return;
        var s = e.App.State;
        var info = await e.RequestInfoAsync();
        await s.App.TriggerRecordEnrichAsync(info, recs, async () =>
        {
            AuthAccess.ResolveEmailVisibility(s, info, recs);
            KeepFlags(recs);
            var expands = defaultExpands.ToList();
            if (info.Query.TryGetValue("expand", out var param) && param.Length > 0) expands.Add(param);
            LogExpandErrors(s, await Expander.ApplyAsync(s, info, recs, string.Join(',', expands), KeepFlags));
        });

        // PocketBase's autoResolveRecordsFlags sets them on the records, the expanded ones too
        void KeepFlags(IReadOnlyList<Rec> records)
        {
            foreach (var r in records)
            {
                if (info.Superuser) r.Unhide([.. r.Collection.Columns.Select(f => f.Name)]);
                if (info.Superuser || r.ShowEmail || (r.Collection.IsAuth && info.Auth?.Id == r.Id)) r.IgnoreEmailVisibility(true);
            }
        }
    }

    // defaultEnrichRecords' failed expands are only logged ("not critical")
    private static void LogExpandErrors(AppState s, List<(string Path, string Error)>? failed)
    {
        if (failed is not null) s.Logs.AddApp(4, "failed to apply default enriching", ("error", Expander.ErrorText(failed)));
    }

    // recordAuthResponse logs the failed expands as they are (a map of path to error)
    private static void LogAuthExpandErrors(AppState s, List<(string Path, string Error)>? failed)
    {
        if (failed is not null) s.Logs.AddAppMap(4, "[recordAuthResponse] Failed to expand relations", "error", failed);
    }

    /// <summary>Loads a record only if the rule allows it: null rule = superusers only (403), failed rule = 404.</summary>
    private static Rec FindWithRule(HttpContext ctx, AppState s, Collection c, string id, string? rule, IReadOnlyDictionary<string, JsonElement>? body)
    {
        var superuser = Req.Auth(ctx)?.IsSuperuser == true;
        if (rule is null && !superuser) throw ApiException.Forbidden();
        var q = new SqlQuery();
        q.Wheres.Add(Sql.Col(c.Name, "id") + " = " + q.P.Add(id));
        List<Rec> found;
        try
        {
            if (!superuser && rule!.Length > 0)
            {
                var resolver = new RecordResolver(s.Collections, c, RequestInfo.From(ctx, body), allowHidden: true, q.P);
                q.Wheres.Add(FilterBuilder.BuildExpr(rule, resolver));
                resolver.UpdateQuery(q);
            }
            found = s.Records.Query(c, q, 1, 0);
        }
        catch (Exception ex) when (ex is FilterException or StoredValueException or Microsoft.Data.Sqlite.SqliteException)
        {
            throw ApiException.NotFound();
        }
        return found.Count == 1 ? found[0] : throw ApiException.NotFound();
    }

    /// <summary>
    /// The body a create or update rule sees as @request.body: like PocketBase's recordDataFromRequest, every field key
    /// (including field+, +field and field- modifiers) is replaced by the field's resulting value under its plain name,
    /// and hidden fields are dropped for non-superusers (except an auth collection's password).
    /// </summary>
    private static Dictionary<string, JsonElement> RuleBody(Rec result, Payload payload, bool superuser, List<JsonDocument> keepAlive)
    {
        var c = result.Collection;
        var body = new Dictionary<string, JsonElement>(payload.BindMap(), StringComparer.Ordinal);
        var fieldKeys = payload.Fields.Keys.Concat(payload.Files.Keys).Distinct().ToList();
        foreach (var key in fieldKeys)
        {
            var f = c.GetField(key) ?? c.GetField(key.TrimEnd('+', '-')) ?? c.GetField(key.TrimStart('+'));
            if (f is null) continue;
            body.Remove(key);
            if (f.Type == "password") { if (payload.BindMap().TryGetValue(f.Name, out var plain)) body[f.Name] = plain; continue; }
            var doc = global::SmrutiBase.Json.Parse(Json.Write(w => WriteRuleValue(w, f, result.RawGet(f.Name))));
            keepAlive.Add(doc);
            body[f.Name] = doc.RootElement;
        }
        if (!superuser)
            foreach (var f in c.Columns.Where(f => f.Hidden && !(c.IsAuth && f.Name == "password"))) body.Remove(f.Name);
        return body;
    }

    private static void WriteRuleValue(Utf8JsonWriter w, Field f, object? v)
    {
        switch (f.Type)
        {
            case "number": w.WriteNumberValue(ToDouble(v)); return;
            case "bool": w.WriteBooleanValue(v is long b ? b != 0 : v is true); return;
            case "json":
                if (v is string js && js.Length > 0) w.WriteRawValue(js, skipInputValidation: true);
                else w.WriteNullValue();
                return;
            case "geoPoint":
                w.WriteRawValue(v is string gp && gp.Length > 0 ? gp : GeoPoint.ZeroText, skipInputValidation: true);
                return;
        }
        if (f.IsMulti)
        {
            w.WriteStartArray();
            foreach (var item in Rec.ListValue(v, true)) w.WriteStringValue(item);
            w.WriteEndArray();
            return;
        }
        w.WriteStringValue(v as string ?? Convert.ToString(v, CultureInfo.InvariantCulture) ?? "");
    }

    /// <summary>
    /// POST /records. <paramref name="given"/> is the body when the batch API calls it (which also writes the answer
    /// at once: <paramref name="writeAfterTx"/> false); otherwise it is read from the request.
    /// </summary>
    internal static async Task Create(RequestEvent e, AppState s, string name, Payload? given, bool writeAfterTx = true)
    {
        var ctx = e.HttpContext;
        var c = Writable(s, name);
        RateLimits.CheckCollection(e, c, "create");
        // PocketBase reads the request info (the body) before the rule checks: a body it can't read is a plain 400.
        var payload = await ReadRecordBodyAsync(e, given);
        var auth = Req.Auth(ctx);
        var superuser = auth?.IsSuperuser == true;
        if (c.CreateRule is null && !superuser) throw ApiException.Forbidden();

        var rec = Rec.New(c);
        // The id is checked when the record is saved, with the id field's own options (TextField's primary key checks).
        // Without one, it gets its random value now, so the rules see an id, as they do in PocketBase. A pattern that
        // can't generate leaves it empty, and the save reports it (TextField.Intercept).
        var requestedId = payload.Fields.TryGetValue("id", out var idValue) ? GoCast.ToString(GoCast.Plain(idValue)) : "";
        var idField = c.Columns[c.ColumnIndex["id"]];
        rec.RawSet("id", requestedId.Length > 0 ? requestedId
            : idField.AutogeneratePattern.Length > 0 ? GoRegexp.GoRandom.TryStringByRegex(idField.AutogeneratePattern) : "");

        if (given is null) await CheckUploadsAsync(e, c);
        Apply(rec, payload, superuser);

        // PocketBase checks the create rule against the unvalidated record first, then the manage rule, then the
        // auth form's checks, and only then saves (which validates the fields).
        var manage = superuser;
        if (!superuser && (c.CreateRule!.Length > 0 || c.IsAuth))
        {
            var keepAlive = new List<JsonDocument>();
            try
            {
                var info = RequestInfo.From(ctx, RuleBody(rec, payload, superuser, keepAlive));
                if (c.CreateRule.Length > 0)
                {
                    bool ok;
                    try { ok = s.Records.MatchesRule(rec, c.CreateRule, info, s.Collections); }
                    catch (Exception ex) when (ex is FilterException or StoredValueException or Microsoft.Data.Sqlite.SqliteException) { ok = false; }
                    if (!ok) throw ApiException.BadRequest("Failed to create record.");
                }
                manage = AuthAccess.HasManageAccessNew(s, rec, info);
            }
            finally { foreach (var d in keepAlive) d.Dispose(); }
        }
        // The form has loaded the password (the save hashes it); its checks run in the hook's last step, with the save.
        if (c.IsAuth && payload.GetString("password") is { Length: > 0 } password) rec.SetPassword("password", password);
        if (s.App.RecordCreateRequestHook.Length > 0) ExposeResolvedBody(e, rec, payload, superuser);

        await s.App.RecordCreateRequestHook.Trigger(new RecordRequestEvent(e, c, rec), async ce =>
        {
            var record = ce.Record;
            if (record.Collection.IsAuth && AuthFormErrors(null, record, payload, manage) is { Count: > 0 } formErrors)
                throw new ApiException(400, "Failed to create record.", formErrors);
            try { await s.App.SaveAsync(record); }
            catch (Exception ex) { throw SaveError("Failed to create record.", ex); }
            await EnrichAsync(ce, s, RequestInfo.From(ce.HttpContext), [record]);
            await WriteAfterSuccessTx(writeAfterTx, s, () => Respond.Record(ctx, record));
        });
    }

    // The record's data as PocketBase's RequestInfo binds it into a map; a body that can't be bound is
    // firstApiError(err, BadRequestError("", err)): the generic 400, with the error's text in the request log.
    private static async Task<Payload> ReadRecordBodyAsync(RequestEvent e, Payload? given)
    {
        try
        {
            var payload = given ?? await e.ReadPayloadAsync();
            payload.BindMap();
            return payload;
        }
        catch (BodyLoadException ex) { throw new ApiException(400, ApiException.Generic) { Details = ex.Message }; }
    }

    // An empty body binds nothing, whatever its type, but PocketBase's extractUploadedFiles still reads a multipart one
    // when the collection has a file field, and fails.
    private static async Task CheckUploadsAsync(RequestEvent e, Collection c)
    {
        var ctx = e.HttpContext;
        if (ctx.Request.ContentType?.StartsWith("multipart/form-data", StringComparison.Ordinal) != true || GoRequestForm.Of(ctx).Multipart is not null) return;
        if (!c.Fields.Any(f => f.Type == "file")) return;
        if (await GoRequestForm.Of(ctx).ParseMultipartFormAsync() is { } error)
            throw new ApiException(400, "Failed to read the submitted data.") { Details = error.Message };
    }

    /// <summary>PATCH /records/{id}. <paramref name="given"/> is the body when the batch API calls it.</summary>
    internal static async Task Update(RequestEvent e, AppState s, string name, string id, Payload? given, bool writeAfterTx = true)
    {
        var ctx = e.HttpContext;
        var c = Writable(s, name);
        RateLimits.CheckCollection(e, c, "update");
        var payload = await ReadRecordBodyAsync(e, given);
        var superuser = Req.Auth(ctx)?.IsSuperuser == true;
        if (c.UpdateRule is null && !superuser) throw ApiException.Forbidden();

        // Like PocketBase: fetch without the rule, resolve the body's modifiers against it, then re-fetch with the rule.
        var plain = new SqlQuery();
        plain.Wheres.Add(Sql.Col(c.Name, "id") + " = " + plain.P.Add(id));
        var existing = s.Records.Query(c, plain, 1, 0).FirstOrDefault() ?? throw ApiException.NotFound();
        var rec = existing.Clone();

        if (given is null) await CheckUploadsAsync(e, c);
        Apply(rec, payload, superuser);
        var manage = superuser;
        if (!superuser && (c.UpdateRule!.Length > 0 || c.IsAuth))
        {
            var keepAlive = new List<JsonDocument>();
            try
            {
                var body = RuleBody(rec, payload, superuser, keepAlive);
                if (c.UpdateRule.Length > 0) FindWithRule(ctx, s, c, id, c.UpdateRule, body);
                manage = AuthAccess.HasManageAccess(s, existing, RequestInfo.From(ctx, body));
            }
            finally { foreach (var d in keepAlive) d.Dispose(); }
        }
        if (c.IsAuth && payload.GetString("password") is { Length: > 0 } password) rec.SetPassword("password", password);
        if (s.App.RecordUpdateRequestHook.Length > 0) ExposeResolvedBody(e, rec, payload, superuser);

        await s.App.RecordUpdateRequestHook.Trigger(new RecordRequestEvent(e, c, rec), async ue =>
        {
            var record = ue.Record;
            if (record.Collection.IsAuth && AuthFormErrors(existing, record, payload, manage) is { Count: > 0 } formErrors)
                throw new ApiException(400, "Failed to update record.", formErrors);
            try { await s.App.SaveAsync(record); }
            catch (Exception ex) { throw SaveError("Failed to update record.", ex); }
            await EnrichAsync(ue, s, RequestInfo.From(ue.HttpContext), [record]);
            await WriteAfterSuccessTx(writeAfterTx, s, () => Respond.Record(ctx, record));
        });
    }

    internal static async Task Delete(RequestEvent e, AppState s, string name, string id, bool writeAfterTx = true)
    {
        var ctx = e.HttpContext;
        var c = Writable(s, name);
        RateLimits.CheckCollection(e, c, "delete");
        var rec = FindWithRule(ctx, s, c, id, c.DeleteRule, null);
        await s.App.RecordDeleteRequestHook.Trigger(new RecordRequestEvent(e, c, rec), async de =>
        {
            try { await s.App.DeleteAsync(de.Record); }
            catch (Exception ex) { throw SaveError("Failed to delete record. Make sure that the record is not part of a required relation reference.", ex); }
            await WriteAfterSuccessTx(writeAfterTx, s, () => de.NoContent(204));
        });
    }

    /// <summary>
    /// PocketBase's firstApiError(err, BadRequestError(message, err)) for a failed save or delete: an API error raised
    /// on the way (by a hook, say) is the answer as it is; checks that failed are a 400 with <paramref name="message"/>
    /// and one error per field; anything else is a 400 with only the message.
    /// </summary>
    internal static ApiException SaveError(string message, Exception ex)
    {
        if (ApiException.From(ex, message) is { } api) return api;
        if (!ScriptException.CameFromScript(ex)) Console.Error.WriteLine($"[error] {message} {ex.Message}");
        return ApiException.BadRequest(message);
    }

    /// <summary>
    /// Sets the submitted values on the record, as PocketBase's recordDataFromRequest does: file uploads and their
    /// modifiers first (kept on the record until the save stores them), then ReplaceModifiers: every other body key that
    /// is a field or one of its modifiers goes through the field's setter (<see cref="Rec.Set"/>), shortest key first
    /// ("tags" before "+tags", "tags+" and "tags-"; keys of one length keep the body's order, where Go's map has none), so
    /// a value the setter can't read becomes the field's zero value, as in PocketBase. A non-superuser's values for hidden fields are dropped, except an auth collection's password, which
    /// is the auth form's; plain passwords are checked and hashed by the save.
    /// </summary>
    private static void Apply(Rec rec, Payload payload, bool superuser)
    {
        var c = rec.Collection;
        foreach (var f in c.Columns)
            if (f.Type == "file" && !(f.Hidden && !superuser)) ApplyFiles(rec, f, payload);

        if (payload.Fields.Count == 0) return;
        // a stable sort by length, as ReplaceModifiers' sort.SliceStable does (an insertion sort: bodies have few keys)
        var keys = new string[payload.Fields.Count];
        payload.Fields.Keys.CopyTo(keys, 0);
        for (var i = 1; i < keys.Length; i++)
        {
            var k = keys[i];
            var j = i - 1;
            for (; j >= 0 && keys[j].Length > k.Length; j--) keys[j + 1] = keys[j];
            keys[j + 1] = k;
        }
        foreach (var key in keys)
        {
            if (rec.FieldForKey(key) is not { } f) continue;
            // a new record's id is set by Create; an update may send it, and the save refuses a change (validation_pk_change)
            if ((f.Name == "id" && rec.IsNew) || f.Name == "tokenKey" || f.Type is "autodate" or "file") continue;
            if (f.Hidden && !superuser && !(c.IsAuth && f.Name == "password")) continue;
            var v = payload.Fields[key];
            if (f.Type == "password")
            {
                if (c.IsAuth && f.Name == "password") continue;
                var plainText = v.ValueKind switch
                {
                    JsonValueKind.String => v.GetString()!,
                    JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => v.GetRawText(),
                    _ => "",
                };
                if (plainText.Length > 0) rec.SetPassword(f.Name, plainText);
                continue;
            }
            rec.SetField(f, key, GoCast.Plain(v));
        }
    }

    public static double ToDouble(object? v) => v switch
    {
        double d => d,
        long l => l,
        null => 0,
        _ => Convert.ToDouble(v, CultureInfo.InvariantCulture),
    };

    private static IEnumerable<string> Strings(JsonElement v) => v.ValueKind switch
    {
        JsonValueKind.Array => v.EnumerateArray().Select(x => x.ValueKind == JsonValueKind.String ? x.GetString()! : x.GetRawText()).Where(x => x.Length > 0),
        JsonValueKind.String when v.GetString() is { Length: > 0 } str => [str],
        _ => [],
    };

    private static string JsonArray(IEnumerable<string> items) => Json.Write(w =>
    {
        w.WriteStartArray();
        foreach (var i in items) w.WriteStringValue(i);
        w.WriteEndArray();
    });

    /// <summary>
    /// A file field's new value, as PocketBase's FileField setters make it. The plain key goes first: the body's names
    /// plus that key's uploads replace the current files. Then the "+name" and "name+" uploads (or names) and the
    /// "name-" names to remove. A single-file field keeps only its last file after each step. Uploads get their stored
    /// names now; the save checks the value (RecordValidation) and stores the uploads.
    /// </summary>
    private static void ApplyFiles(Rec rec, Field f, Payload payload)
    {
        var current = Rec.ListValue(rec.RawGet(f.Name), f.IsMulti);
        var value = new List<object>(current);
        var hasNames = payload.Fields.TryGetValue(f.Name, out var names);
        var uploads = payload.Files.GetValueOrDefault(f.Name);
        var touched = false;
        var modifiers = new List<(string Key, object? Value)>(); // to apply again if the record's files change meanwhile
        if (hasNames || uploads is not null)
        {
            value = [];
            if (hasNames) value.AddRange(UniqueStrings(names));
            if (uploads is not null) value.AddRange(uploads.Select(Pending));
            value = LastIfSingle(f, value);
            touched = true;
        }
        if (Modifier("+" + f.Name) is { } prepend) { value = LastIfSingle(f, [.. prepend, .. value]); touched = true; modifiers.Add(("+" + f.Name, prepend)); }
        if (Modifier(f.Name + "+") is { } append) { value = LastIfSingle(f, [.. value, .. append]); touched = true; modifiers.Add((f.Name + "+", append)); }
        if (payload.Fields.TryGetValue(f.Name + "-", out var del))
        {
            var drop = UniqueStrings(del).ToHashSet(StringComparer.Ordinal);
            value = LastIfSingle(f, [.. value.Where(v => v is not string n || !drop.Contains(n))]);
            touched = true;
            modifiers.Add((f.Name + "-", drop.ToList()));
        }
        if (!touched) return;

        var final = value.Select(v => v as string ?? ((PendingFile)v).Name).ToList();
        rec.SetFileValue(f, f.IsMulti ? JsonArray(final) : final.FirstOrDefault() ?? "", value, hasNames || uploads is not null ? null : modifiers);

        PendingFile Pending(IFormFile file)
        {
            var (name, type) = FileStorage.NormalizeName(file, f.MimeTypes.Count > 0);
            return new PendingFile(FileUpload.FromForm(file, name, type), type);
        }

        // "+name" / "name+": that key's uploads, or names sent in the body under it.
        List<object>? Modifier(string key) =>
            payload.Files.TryGetValue(key, out var files) ? [.. files.Select(Pending)]
            : payload.Fields.TryGetValue(key, out var v) ? [.. UniqueStrings(v)]
            : null;
    }

    private static List<object> LastIfSingle(Field f, List<object> files) => f.IsMulti || files.Count <= 1 ? files : [files[^1]];

    /// <summary>PocketBase's list.ToUniqueStringSlice: a string (a JSON array inside one is parsed), or an array; empties and repeats dropped.</summary>
    private static IEnumerable<string> UniqueStrings(JsonElement v)
    {
        if (v.ValueKind == JsonValueKind.String && v.GetString() is { } str && str.Contains('['))
        {
            try
            {
                using var doc = global::SmrutiBase.Json.Parse(str);
                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                    return [.. doc.RootElement.EnumerateArray().Select(x => x.ValueKind == JsonValueKind.String ? x.GetString()! : x.GetRawText()).Where(x => x.Length > 0).Distinct()];
            }
            catch (JsonException) { }
        }
        return Strings(v).Distinct();
    }

    private static readonly FieldError Mismatch = ("validation_values_mismatch", "Values don't match.");

    /// <summary>
    /// PocketBase's RecordUpsert form checks for auth records, run before the fields are validated (any error here is
    /// the whole answer). Without manage access (superuser or the manageRule) the email can't change on update and
    /// verified can't change at all; a password change on update needs the old password. <paramref name="original"/>
    /// is null on create.
    /// </summary>
    private static Dictionary<string, FieldError> AuthFormErrors(Rec? original, Rec rec, Payload payload, bool manage)
    {
        var errors = new Dictionary<string, FieldError>();
        var isNew = original is null;
        var password = payload.GetString("password") ?? "";
        var confirm = payload.GetString("passwordConfirm") ?? "";
        var old = payload.GetString("oldPassword") ?? "";
        if (!isNew && !manage && (rec.RawGet("email") as string ?? "") != (original!.RawGet("email") as string ?? "")) errors["email"] = Mismatch;
        if (!manage && IsTrue(rec.RawGet("verified")) != (!isNew && IsTrue(original!.RawGet("verified")))) errors["verified"] = Mismatch;
        if ((isNew || confirm.Length > 0 || old.Length > 0) && password.Length == 0) errors["password"] = AuthOptions.Required;
        if ((isNew || password.Length > 0 || old.Length > 0) && confirm.Length == 0) errors["passwordConfirm"] = AuthOptions.Required;
        else if (confirm != password) errors["passwordConfirm"] = Mismatch;
        if (!isNew && !manage && (password.Length > 0 || confirm.Length > 0))
        {
            if (old.Length == 0) errors["oldPassword"] = AuthOptions.Required;
            else if (!Jwt.CheckPassword(old, original!.RawGet("password") as string ?? ""))
                errors["oldPassword"] = ("validation_invalid_old_password", "Missing or invalid old password.");
        }
        return errors;

        static bool IsTrue(object? v) => v is 1L or true;
    }

    /// <summary>
    /// PocketBase's findAuthCollection, after its collection-context middleware: an unknown collection and a
    /// collection that isn't an auth collection get different 404 messages.
    /// </summary>
    private static Collection AuthCollection(AppState s, string name) => s.Collections.Find(name) switch
    {
        null => throw ApiException.CollectionNotFound("Missing or invalid collection context."),
        { IsAuth: false } => throw ApiException.NotFound("Missing or invalid auth collection context."),
        var c => c,
    };

    /// <summary>A collection whose records can be written: views can't (PocketBase's "Unsupported collection type.").</summary>
    private static Collection Writable(AppState s, string name)
    {
        var c = s.Collections.GetForRecords(name);
        return c.IsView ? throw ApiException.BadRequest("Unsupported collection type.") : c;
    }

    /// <summary>GET /auth-methods: which sign-in methods the collection offers (PocketBase's recordAuthMethods, plus its legacy fields).</summary>
    private static Task AuthMethods(HttpContext ctx, AppState s, string name)
    {
        var o = AuthCollection(s, name).Auth;
        var providers = OAuth2Api.ProviderInfos(o);
        // The SDK's listAuthMethods() asks for ?fields=mfa,otp,password,oauth2.
        return Respond.Json(ctx, 200, Write);

        void Write(Utf8JsonWriter w)
        {
            w.WriteStartObject();
            w.WriteStartObject("password");
            w.WriteStartArray("identityFields");
            if (o.PasswordEnabled) foreach (var f in o.IdentityFields) w.WriteStringValue(f);
            w.WriteEndArray();
            w.WriteBoolean("enabled", o.PasswordEnabled);
            w.WriteEndObject();
            w.WriteStartObject("oauth2");
            w.WriteStartArray("providers");
            foreach (var p in providers) OAuth2Api.WriteProviderInfo(w, p, withLogo: true);
            w.WriteEndArray();
            w.WriteBoolean("enabled", o.OAuth2Enabled);
            w.WriteEndObject();
            w.WriteStartObject("mfa");
            w.WriteBoolean("enabled", o.MfaEnabled);
            w.WriteNumber("duration", o.MfaEnabled ? o.MfaDuration : 0);
            w.WriteEndObject();
            w.WriteStartObject("otp");
            w.WriteBoolean("enabled", o.OtpEnabled);
            w.WriteNumber("duration", o.OtpEnabled ? o.OtpDuration : 0);
            w.WriteEndObject();
            w.WriteStartArray("authProviders");
            foreach (var p in providers) OAuth2Api.WriteProviderInfo(w, p, withLogo: false);
            w.WriteEndArray();
            w.WriteBoolean("usernamePassword", o.PasswordEnabled && o.IdentityFields.Contains("username"));
            w.WriteBoolean("emailPassword", o.PasswordEnabled && o.IdentityFields.Contains("email"));
            w.WriteEndObject();
        }
    }

    /// <summary>
    /// POST /auth-with-password, ported from PocketBase's recordAuthWithPassword: the form's checks, then the record is
    /// looked up by the requested identity field or by each identity field in turn (email first, skipped when the
    /// identity isn't an e-mail address), through the field's UNIQUE index (case-insensitive when it is COLLATE NOCASE).
    /// </summary>
    private static async Task AuthWithPassword(RequestEvent e, AppState s, string name)
    {
        var ctx = e.HttpContext;
        var c = AuthCollection(s, name);
        if (!c.Auth.PasswordEnabled) throw ApiException.Forbidden("The collection is not configured to allow password authentication.");
        using var payload = await BindFormAsync(ctx, AuthWithPasswordForm);
        var identity = payload.String("identity");
        var password = payload.String("password");
        var identityField = payload.String("identityField");

        var errors = new Dictionary<string, FieldError>();
        if (RequiredLength(identity) is { } identityError) errors["identity"] = identityError;
        if (RequiredLength(password) is { } passwordError) errors["password"] = passwordError;
        if (identityField.Length > 0)
        {
            if (RequiredLength(identityField) is { } fieldError) errors["identityField"] = fieldError;
            else if (!c.Auth.IdentityFields.Contains(identityField)) errors["identityField"] = ("validation_in_invalid", "Must be a valid value.");
        }
        if (errors.Count > 0) throw new ApiException(400, "An error occurred while validating the submitted data.", errors);

        ctx.Items[Req.ContextKey] = "password";
        Rec? rec = null;
        if (identityField.Length > 0) rec = FindByIdentity(s, c, identityField, identity);
        else
        {
            // Email first, as PocketBase does for compatibility with its earlier versions (a stable sort).
            IEnumerable<string> fields = c.Auth.IdentityFields;
            if (c.Auth.IdentityFields.Count > 1 && c.Auth.IdentityFields[0] != "email") fields = fields.OrderBy(f => f == "email" ? 0 : 1);
            foreach (var field in fields)
            {
                if (field == "email" && !Validators.IsEmail(identity)) continue;
                if ((rec = FindByIdentity(s, c, field, identity)) is not null) break;
            }
        }

        // Fired for an unknown identity too: a handler may find the record itself.
        await s.App.RecordAuthWithPasswordRequestHook.Trigger(new RecordAuthWithPasswordRequestEvent(e, c, rec, identity, identityField, password), async pe =>
        {
            if (pe.Record is not { } found || !Jwt.CheckPassword(pe.Password, found.RawGet("password") as string ?? ""))
            {
                if (pe.Record is null) DummyPasswordCheck(s, pe.Collection);
                throw new ApiException(400, "Failed to authenticate.") { Details = "invalid login credentials" };
            }
            await AuthResponse(e, s, found, Jwt.CreateAuth(found.Collection, found), "password");
        });
    }

    internal const string LoadError = "An error occurred while loading the submitted data.";
    private const string FormError = "An error occurred while validating the submitted data.";

    // PocketBase's forms for these routes, as BindBody decodes a body into them (Go's type names appear in its errors).
    private static readonly GoShape AuthWithPasswordForm = GoShape.Struct("apis.authWithPasswordForm",
        ("identity", GoShape.String), ("password", GoShape.String), ("identityField", GoShape.String));
    private static readonly GoShape CreateOtpForm = GoShape.Struct("apis.createOTPForm", ("email", GoShape.String));
    private static readonly GoShape AuthWithOtpForm = GoShape.Struct("apis.authWithOTPForm", ("otpId", GoShape.String), ("password", GoShape.String));
    private static readonly GoShape ImpersonateForm = GoShape.Struct("apis.impersonateForm", ("duration", GoShape.Int64));

    /// <summary>
    /// Reads the body and binds it into the route's form (PocketBase's <c>e.BindBody(&amp;form)</c> answered with
    /// <c>BadRequestError(loadError, err)</c>): a body that can't be read or bound is a 400 with
    /// <paramref name="loadError"/>, and the request log gets Go's error text as its details. An unsupported
    /// Content-Type (400) and a body over the limit (413) keep their own answer (firstApiError) unless
    /// <paramref name="wrapApiErrors"/> (routes that wrap every error).
    /// </summary>
    internal static async Task<Payload> BindFormAsync(HttpContext ctx, GoShape form, string loadError = LoadError, bool wrapApiErrors = false)
    {
        Payload payload;
        try { payload = await Payload.ReadAsync(ctx); }
        catch (BodyLoadException ex) { throw new ApiException(400, loadError) { Details = ex.MessageFor(form) }; }
        catch (Exception ex) when (wrapApiErrors && ex is ApiException or BodyReadException) { throw LoadFailed(loadError, ex); }
        try { payload.BindForm(form); }
        catch (BodyLoadException ex)
        {
            payload.Dispose();
            throw LoadFailed(loadError, ex);
        }
        return payload;
    }

    /// <summary>A route's load error, with the underlying error's text kept for the request log (PocketBase's raw data).</summary>
    internal static ApiException LoadFailed(string message, Exception ex) => new(400, message) { Details = ex.Message };
    private const string NoRows = "sql: no rows in result set";

    private static ApiException OtpError(string details) => new(400, "Invalid or expired OTP.") { Details = details };

    /// <summary>
    /// POST /request-otp, ported from PocketBase's recordRequestOTP. An unknown email still gets a random otpId (basic
    /// protection against probing for accounts). More than 9 unexpired OTPs reuse the newest one. The email is sent in
    /// the background; if it fails, the OTP is deleted and the failure logged.
    /// </summary>
    private static async Task RequestOtp(RequestEvent e, AppState s, string name)
    {
        var ctx = e.HttpContext;
        var c = AuthCollection(s, name);
        if (!c.Auth.OtpEnabled) throw ApiException.Forbidden("The collection is not configured to allow OTP authentication.");
        using var payload = await BindFormAsync(ctx, CreateOtpForm);
        var email = payload.String("email");
        if ((RequiredLength(email) ?? (Validators.IsEmail(email) ? null : ("validation_is_email", "Must be a valid email address."))) is { } emailError)
            throw new ApiException(400, FormError, new Dictionary<string, FieldError> { ["email"] = emailError });

        var rec = FindByEmail(s, c, email);
        var otpEvent = new RecordCreateOTPRequestEvent(e, c, rec, Crypto.RandomString("1234567890", (int)c.Auth.OtpLength));
        await s.App.RecordRequestOTPRequestHook.Trigger(otpEvent, async oe =>
        {
            if (oe.Record is not { } owner)
            {
                // A dummy answer against email enumeration; the request log gets the error.
                await Respond.Json(ctx, 200, w => { w.WriteStartObject(); w.WriteString("otpId", Ids.NewId()); w.WriteEndObject(); });
                throw new AnsweredException($"missing or invalid {c.Name} OTP auth record with email {email}");
            }

            Rec? otp = null;
            // The limit of new OTPs for one record (not in dev mode, as in PocketBase).
            var otps = s.App.IsDev() ? [] : AuthRecords.OtpsOf(s, owner);
            var recent = 0;
            foreach (var existing in otps)
            {
                if (!AuthRecords.HasExpired(existing, c.Auth.OtpDuration)) recent++;
                if (recent > 9)
                {
                    otp = otps[0]; // newest first
                    s.Logs.AddApp(4, "Too many OTP requests - reusing the last issued", ("email", email), ("otpId", existing.Id), ("recordId", owner.Id));
                    break;
                }
            }
            if (otp is null)
            {
                var password = oe.Password;
                var created = otp = await AuthRecords.CreateOtpAsync(s, owner, password);
                // In the background, as PocketBase does (a basic protection against timing attacks and probing for accounts).
                _ = Task.Run(async () =>
                {
                    try { await Mailer.SendRecordOtpAsync(s, owner, created.Id, password); }
                    catch (Exception ex)
                    {
                        var error = ex.Message;
                        try { await s.App.DeleteAsync(created); }
                        catch (Exception deleteEx) { error += "\n" + deleteEx.Message; }
                        s.Logs.AddApp(8, "Failed to send OTP email", ("error", error));
                    }
                });
            }
            var otpId = otp.Id;
            await WriteAfterSuccessTx(true, s, () => Respond.Json(ctx, 200, w => { w.WriteStartObject(); w.WriteString("otpId", otpId); w.WriteEndObject(); }));
        });
    }

    /// <summary>
    /// POST /auth-with-otp, ported from PocketBase's recordAuthWithOTP. Every failure is the same 400, except the extra
    /// limit of 5 checks per record in 180 s (429). A used OTP is deleted. An OTP sent to the record's own email
    /// verifies it, and when MFA is off the record also gets a random password and a new tokenKey.
    /// </summary>
    private static async Task AuthWithOtp(RequestEvent e, AppState s, string name)
    {
        var ctx = e.HttpContext;
        var c = AuthCollection(s, name);
        if (!c.Auth.OtpEnabled) throw ApiException.Forbidden("The collection is not configured to allow OTP authentication.");
        using var payload = await BindFormAsync(ctx, AuthWithOtpForm);
        var otpId = payload.String("otpId");
        var password = payload.String("password");
        var errors = new Dictionary<string, FieldError>();
        if (RequiredLength(otpId) is { } idError) errors["otpId"] = idError;
        if (RequiredLength(password, 71) is { } passwordError) errors["password"] = passwordError;
        if (errors.Count > 0) throw new ApiException(400, FormError, errors);

        ctx.Items[Req.ContextKey] = "otp";
        // The details are PocketBase's errors, for the request log.
        var otp = s.Records.FindById(s.Collections.Get(AuthRecords.OtpsId), otpId) ?? throw OtpError(NoRows);
        if (otp.RawGet("collectionRef") as string != c.Id) throw OtpError("the OTP is for a different collection");
        if (AuthRecords.HasExpired(otp, c.Auth.OtpDuration)) throw OtpError("the OTP is expired");
        var rec = s.Records.FindById(c, otp.RawGet("recordRef") as string ?? "") ?? throw OtpError("missing auth record: " + NoRows);
        // OTPs are short digit codes: PocketBase's extra limit against guessing (5 checks in 180 s per record and client IP).
        if (!RateLimits.Allowed(e, "@pb_otp_" + rec.Id, RateLimits.OtpRule)) throw new ApiException(429, "Too many attempts, please try again later with a new OTP.");
        if (!Jwt.CheckPassword(password, otp.RawGet("password") as string ?? "")) throw OtpError("incorrect password");

        await s.App.RecordAuthWithOTPRequestHook.Trigger(new RecordAuthWithOTPRequestEvent(e, c, rec, otp), async oe =>
        {
            var used = oe.OTP;
            var usedId = used.Id;
            var sentTo = used.RawGet("sentTo") as string ?? "";
            try { await s.App.DeleteAsync(used); }
            catch (Exception ex) { s.Logs.AddApp(8, "Failed to delete used OTP", ("error", ex.Message), ("otpId", usedId)); }

            // Before the response (which can still ask for MFA): the OTP was valid, so its address is proven.
            var r = oe.Record;
            if (r.RawGet("verified") is not (1L or true) && sentTo.Length > 0 && r.RawGet("email") as string == sentTo)
            {
                var updated = r.Clone();
                updated.RawSet("verified", 1L);
                if (!r.Collection.Auth.MfaEnabled)
                {
                    // Makes pre-hijacking harder when the OTP is used on its own (SetRandomPassword).
                    updated.SetPassword("password", Ids.NewSecret(30));
                    updated.RawSet("tokenKey", Ids.NewSecret());
                }
                try
                {
                    await s.App.SaveAsync(updated);
                    oe.Record = r = updated;
                }
                catch (Exception ex)
                {
                    s.Logs.AddApp(8, "Failed to update record verified state after successful OTP validation",
                        ("error", ex.Message), ("otpId", usedId), ("recordId", r.Id));
                }
            }
            await AuthResponse(e, s, r, Jwt.CreateAuth(r.Collection, r), "otp");
        });
    }

    /// <summary>FindAuthRecordByEmail: case-insensitive when the email field's UNIQUE index is COLLATE NOCASE.</summary>
    internal static Rec? FindByEmail(AppState s, Collection c, string email)
    {
        var nocase = IndexDef.FindSingleColumnUnique(c.Indexes, "email") is { } index
            && index.Columns[0].Collate.Equals("nocase", StringComparison.OrdinalIgnoreCase);
        return s.Records.FindByField(c, "email", email, nocase);
    }

    /// <summary>validation.Required plus validation.Length(1, max), counted in characters as Go counts runes.</summary>
    internal static FieldError? RequiredLength(string value, int max = 255) =>
        value.Length == 0 ? AuthOptions.Required
        // ozzo's Length counts bytes (RuneLength counts runes)
        : System.Text.Encoding.UTF8.GetByteCount(value) > max
            ? new FieldError("validation_length_out_of_range", $"The length must be between 1 and {max}.", [new("max", max), new("min", 1)])
            : null;

    /// <summary>findRecordByIdentityField: only a listed identity field with a single-column UNIQUE index can be used.</summary>
    private static Rec? FindByIdentity(AppState s, Collection c, string field, string value)
    {
        if (!c.Auth.IdentityFields.Contains(field) || c.GetField(field) is null) return null;
        if (IndexDef.FindSingleColumnUnique(c.Indexes, field) is not { } index) return null;
        var nocase = index.Columns[0].Collate.Equals("nocase", StringComparison.OrdinalIgnoreCase);
        return s.Records.FindByField(c, field, value, nocase);
    }

    /// <summary>PocketBase's dummyPasswordCheck: a bcrypt check against any stored hash, so an unknown identity takes as long as a wrong password.</summary>
    private static void DummyPasswordCheck(AppState s, Collection c)
    {
        if (s.Records.Query(c, new SqlQuery(), 1, 0).FirstOrDefault() is { } any) Jwt.CheckPassword("", any.RawGet("password") as string ?? "");
    }

    /// <summary>
    /// PocketBase's recordAuthResponse: the superuser IP allow-list, then the collection's authRule for this request
    /// (a superuser's request always passes, a null rule lets nobody else sign in), then MFA: a 401 with the id of a
    /// new MFA session when the record must sign in once more with another method. Then the record and its token, and
    /// for a sign-in (<paramref name="method"/> "password", "otp" or "oauth2"; empty for impersonate and refresh) the
    /// sign-in origin is recorded when authAlert is on; a failed alert is logged and doesn't stop the sign-in.
    /// The answer is the default action of OnRecordAuthRequest, fired once the authRule passed: a handler can change
    /// the record, the token or the meta, or write its own answer. <paramref name="meta"/> is the JSON of "meta".
    /// </summary>
    internal static async Task AuthResponse(RequestEvent e, AppState s, Rec rec, string token, string method, byte[]? meta = null)
    {
        var ctx = e.HttpContext;
        var c = rec.Collection;
        if (c.IsSuperusers) s.Settings.EnsureSuperuserIpAllowed(ctx);
        var info = await e.RequestInfoAsync();
        if (!AuthAccess.CanAccessRecord(s, rec, info, c.Auth.AuthRule))
            throw ApiException.Forbidden("The request doesn't satisfy the collection requirements to authenticate.");

        await s.App.RecordAuthRequestHook.Trigger(new RecordAuthRequestEvent(e, c, rec, token, meta, method), async ae =>
        {
            if (ae.Written) return;
            var r = ae.Record;
            if (await AuthRecords.CheckMfaAsync(ctx, s, r, ae.AuthMethod, await e.ReadPayloadAsync(), info) is { } mfaId)
            {
                // Written first, then failed, so that middlewares know the sign-in needs one more step (PocketBase's ErrMFA).
                await Respond.Json(ctx, 401, w => { w.WriteStartObject(); w.WriteString("mfaId", mfaId); w.WriteEndObject(); });
                throw new AnsweredException("mfa required");
            }
            // PocketBase's enrich step of recordAuthResponse, with the signed-in record as the request's auth
            var authInfo = info with { Auth = new AuthInfo(r.Collection, r) };
            var expand = Expander.Param(ctx);
            if (s.App.RecordEnrichHook.Length == 0) LogAuthExpandErrors(s, await Expander.ApplyAsync(s, authInfo, [r], expand));
            else
                await s.App.TriggerRecordEnrichAsync(authInfo, [r], async () =>
                {
                    if (r.Collection.IsSuperusers && r.Visibility is { } vis)
                        foreach (var f in r.Collection.Columns) vis.Remove(f.Name);
                    // the signed-in record always shows its email
                    if (r.EmailVisibilityOverride is not null) r.EmailVisibilityOverride = true;
                    LogAuthExpandErrors(s, await Expander.ApplyAsync(s, authInfo, [r], expand));
                });
            if (ae.AuthMethod.Length > 0 && c.Auth.AuthAlertEnabled)
            {
                try { await AuthRecords.AuthAlertAsync(ctx, s, r); }
                // whatever failed (the email, a hook, another sign-in that stored the same device first), the user is signed in
                catch (Exception ex) when (ex is not (GoPanicException or OperationCanceledException))
                {
                    s.App.Logger().Warn("[recordAuthResponse] Failed to send login alert", "error", ex);
                }
            }
            var answerToken = ae.Token;
            var answerMeta = ae.MetaWriter;
            await WriteAfterSuccessTx(true, s, () => Respond.AuthResponse(ctx, r, answerToken, answerMeta));
        });
    }

    /// <summary>POST /auth-refresh: a new token if the current one is refreshable (an impersonate token is returned as it is).</summary>
    private static async Task AuthRefresh(RequestEvent e, AppState s)
    {
        // The route's RequireSameCollectionContextAuth already checked the token's collection.
        var record = e.Auth ?? throw ApiException.NotFound("Missing auth record context.");
        await s.App.RecordAuthRefreshRequestHook.Trigger(new RecordAuthRefreshRequestEvent(e, record.Collection, record), re =>
        {
            var token = e.Request.Headers.Authorization.ToString();
            if (token.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) token = token[7..];
            if (Jwt.ReadUnverified(token) is { Refreshable: true }) token = Jwt.CreateAuth(re.Record.Collection, re.Record);
            return AuthResponse(e, s, re.Record, token, "");
        });
    }

    /// <summary>POST /impersonate/{id}: a non-refreshable token for any record; duration 0 means the collection's authToken.duration.</summary>
    private static async Task Impersonate(RequestEvent e, AppState s, string name, string id)
    {
        var ctx = e.HttpContext;
        Req.RequireSuperuser(ctx);
        var c = s.Collections.Find(name) switch
        {
            null => throw ApiException.CollectionNotFound("Missing or invalid auth collection context."),
            { IsAuth: false } => throw ApiException.NotFound("Missing or invalid auth collection context."),
            var found => found,
        };
        var rec = s.Records.FindById(c, id) ?? throw new ApiException(404, "The requested resource wasn't found.") { Details = NoRows };
        using var payload = await BindFormAsync(ctx, ImpersonateForm, wrapApiErrors: true);
        var duration = payload.Int("duration");
        if (duration < 0)
            throw new ApiException(400, "An error occurred while validating the submitted data.", new Dictionary<string, FieldError>
            {
                ["duration"] = FieldError.With("validation_min_greater_equal_than_required", "Must be no less than 0.", "threshold", 0),
            });
        await AuthResponse(e, s, rec, Jwt.CreateStatic(c, rec, duration), "");
    }
}
