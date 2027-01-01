using System.Text.Json;

namespace SmrutiBase;

/// <summary>Superuser-only schema management, same routes and JSON as PocketBase's collections API.</summary>
internal static class CollectionsApi
{
    internal static void Map(RouterGroup api, AppState s)
    {
        var g = api.Group("/collections").Bind(Apis.RequireSuperuserAuth());
        g.Get("", e => List(e, s));
        g.Post("", e => Create(e, s));
        g.Get("/{collection}", e => View(e, s, e.PathValue("collection")));
        g.Patch("/{collection}", e => Update(e, s, e.PathValue("collection")));
        g.Delete("/{collection}", e => Delete(e, s, e.PathValue("collection")));
        g.Delete("/{collection}/truncate", e => Truncate(e, s, e.PathValue("collection")));
        g.Put("/import", e => Import(e, s));
        g.Get("/meta/scaffolds", e => Scaffolds(e, s));
        g.Get("/meta/oauth2-providers", OAuth2Providers);
        g.Post("/meta/dry-run-view", e => DryRunView(e, s));
    }

    /// <summary>PocketBase's collectionListOAuth2Providers: every provider in its display order, with its name and logo.</summary>
    private static Task OAuth2Providers(RequestEvent e)
    {
        Req.RequireSuperuser(e.HttpContext);
        return Respond.Json(e.HttpContext, 200, w =>
        {
            w.WriteStartArray();
            foreach (var name in OAuth2.ProviderLogos.Names)
            {
                w.WriteStartObject();
                w.WriteString("name", name);
                w.WriteString("displayName", OAuth2.ProviderLogos.DisplayName(name));
                w.WriteString("logo", OAuth2.ProviderLogos.Logo(name));
                w.WriteEndObject();
            }
            w.WriteEndArray();
        });
    }

    private static readonly GoShape DryRunViewForm = GoShape.Struct("apis.dryRunViewForm", ("query", GoShape.String));

    /// <summary>
    /// PocketBase's collectionDryRunView: the fields a view with this query would have and up to 10 of its records; a
    /// query a view can't have answers 400 with the reason. Nothing is kept.
    /// </summary>
    private static async Task DryRunView(RequestEvent e, AppState s)
    {
        Req.RequireSuperuser(e.HttpContext);
        var query = await SqlApi.ReadQueryAsync(e, DryRunViewForm);
        List<Field> fields;
        List<Rec> sample;
        try { (fields, sample) = await s.Data.WriteAsync((conn, tx) => Views.DryRunSample(conn, tx, s.Collections, query, 10)); }
        catch (ViewException ex) { throw ApiException.Create(400, "Invalid view query. Raw error: \n" + ex.Message); }
        await Respond.Json(e.HttpContext, 200, w =>
        {
            w.WriteStartObject();
            w.WriteStartArray("fields");
            foreach (var f in fields) f.Write(w);
            w.WriteEndArray();
            w.WriteStartArray("sample");
            foreach (var r in sample) RecordJson.Write(w, r, viewer: null);
            w.WriteEndArray();
            w.WriteEndObject();
        });
    }

    /// <summary>
    /// PocketBase's collectionTruncate: every record deleted through the model layer in one transaction
    /// (<see cref="SmrutiApp.TruncateCollectionAsync"/>); a failed delete answers 400 with its error in the request log.
    /// </summary>
    private static async Task Truncate(RequestEvent e, AppState s, string name)
    {
        Req.RequireSuperuser(e.HttpContext);
        var c = s.Collections.Get(name);
        if (c.IsView) throw ApiException.BadRequest("View collections cannot be truncated since they don't store their own records.");
        try { await s.App.TruncateCollectionAsync(c); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new ApiException(400, "Failed to truncate collection (most likely due to required cascade delete record references).") { Details = ex.Message };
        }
        await e.NoContent(204);
    }

    /// <summary>
    /// PocketBase's collectionScaffolds: a new collection of each type (no name, no id), as the admin UI starts one; the
    /// auth collection's default index names share one random 10-character id.
    /// </summary>
    private static Task Scaffolds(RequestEvent e, AppState s)
    {
        var ctx = e.HttpContext;
        Req.RequireSuperuser(ctx);
        var randomId = Ids.NewId(10);
        var scaffolds = new[] { "base", "auth", "view" }.Select(type =>
        {
            var c = CollectionJson.NewCollection(type, "", randomId);
            c.Id = "";
            return (type, c);
        }).ToList();
        return Respond.Json(ctx, 200, w =>
        {
            w.WriteStartObject();
            foreach (var (type, c) in scaffolds)
            {
                w.WritePropertyName(type);
                c.Write(w);
            }
            w.WriteEndObject();
        });
    }

    /// <summary>The fields a collections filter or sort may use (PocketBase's collectionsList resolver).</summary>
    private static readonly string[] ListFilterFields = ["id", "created", "updated", "name", "system", "type"];

    /// <summary>PocketBase's collectionsList: filter, sort, page, perPage and skipTotal over the `_collections` table.</summary>
    private static Task List(RequestEvent e, AppState s)
    {
        var ctx = e.HttpContext;
        Req.RequireSuperuser(ctx);
        var q = ctx.Request.Query;
        Paging paging;
        var query = new SqlQuery();
        var ids = new List<string>();
        long total = -1;
        try
        {
            paging = Paging.Of(q);
            FilterBuilder.ApplyListQuery(query, new SimpleFieldResolver(query.P, ListFilterFields), Req.First(q["filter"]), Req.First(q["sort"]), "_collections");
            using var lease = s.Data.Read();
            using (var cmd = Db.Command(lease.Connection, null,
                       // rowid order as PocketBase's table scan gives it (a bare SELECT id would read the id index instead)
                       "SELECT id FROM `_collections`" + query.WhereSql + (query.Orders.Count > 0 ? query.OrderSql + ", `_collections`.rowid" : " ORDER BY rowid") + " LIMIT $l OFFSET $o"))
            {
                query.P.Apply(cmd);
                cmd.Parameters.AddWithValue("$l", paging.PerPage);
                cmd.Parameters.AddWithValue("$o", paging.Offset);
                using var r = cmd.ExecuteReader();
                while (r.Read()) ids.Add(r.GetString(0));
            }
            if (!paging.SkipTotal)
            {
                using var count = Db.Command(lease.Connection, null, "SELECT COUNT(*) FROM `_collections`" + query.WhereSql);
                query.P.Apply(count);
                total = (long)count.ExecuteScalar()!;
            }
        }
        catch (Exception ex) when (ex is FilterException or StoredValueException or Microsoft.Data.Sqlite.SqliteException)
        {
            throw ApiException.BadRequest();
        }
        var items = ids.Select(s.Collections.Find).OfType<Collection>().ToList();
        // PocketBase lists collections read from the database, so a handler may change them; here they come from the
        // cache, so handlers get copies.
        if (s.App.CollectionsListRequestHook.Length > 0) items = [.. items.Select(c => c.Clone())];
        var result = new CollectionsListResult
        {
            Page = paging.ShortPage, PerPage = paging.PerPage, TotalItems = total, TotalPages = paging.Pages(total), Items = items,
        };
        return s.App.CollectionsListRequestHook.Trigger(new CollectionsListRequestEvent(e, items, result), le =>
        {
            var answer = le.Result;
            return RecordsApi.WriteAfterSuccessTx(true, s, () => Respond.SearchResult(ctx, w =>
            {
                w.WriteStartObject();
                w.WriteStartArray("items");
                foreach (var c in answer.Items) c.Write(w);
                w.WriteEndArray();
                w.WriteNumber("page", paging.Answer(answer.Page));
                w.WriteNumber("perPage", answer.PerPage);
                w.WriteNumber("totalItems", answer.TotalItems);
                w.WriteNumber("totalPages", answer.TotalPages);
                w.WriteEndObject();
            }));
        });
    }

    private static Task View(RequestEvent e, AppState s, string name)
    {
        var ctx = e.HttpContext;
        Req.RequireSuperuser(ctx);
        var c = s.Collections.Get(name);
        // a handler gets a copy: what it changes is for this answer only
        return s.App.CollectionViewRequestHook.Trigger(new CollectionRequestEvent(e, s.App.CollectionViewRequestHook.Length > 0 ? c.Clone() : c), ve =>
        {
            var answer = ve.Collection;
            return RecordsApi.WriteAfterSuccessTx(true, s, () => Respond.Json(ctx, 200, w => answer.Write(w)));
        });
    }

    // The default action of the create and update hooks: save, then write the collection once the transaction ends.
    private static async Task SaveAndAnswer(CollectionRequestEvent e, AppState s, string message)
    {
        var c = e.Collection;
        await SaveAsync(s, c, message);
        await RecordsApi.WriteAfterSuccessTx(true, s, () => Respond.Json(e.HttpContext, 200, w => c.Write(w)));
    }

    private static readonly JsonElement EmptyObject = Json.Parse("{}").RootElement;

    private const string TypeLoadError = "Failed to load the collection type data due to invalid formatting.";
    private const string DataLoadError = "Failed to load the submitted data due to invalid formatting.";

    // PocketBase's collectionCreate first binds the body into this anonymous struct, to pick the collection type.
    private static readonly GoShape CreateTypeForm = GoShape.Struct(
        "struct { Type string \"form:\\\"type\\\" json:\\\"type\\\"\"; Name string \"form:\\\"name\\\" json:\\\"name\\\"\" }",
        ("type", GoShape.String), ("name", GoShape.String));

    private static readonly GoShape CollectionForm = CollectionJson.CollectionForm;

    // PocketBase's BindBody into the collection: any body it can't read, also an unsupported type, is a 400 with
    // the route's message, Go's error text going to the request log. An empty or null body binds nothing.
    private static async Task<Payload> ReadBodyAsync(HttpContext ctx, string error, GoShape form)
    {
        try { return await Payload.ReadAsync(ctx); }
        catch (BodyLoadException ex) { throw new ApiException(400, error) { Details = ex.MessageFor(form) }; }
        catch (Exception ex) when (ex is ApiException or BodyReadException) { throw RecordsApi.LoadFailed(error, ex); }
    }

    private static void Bind(Payload payload, GoShape form, string error, bool exactNames = false)
    {
        try { payload.BindForm(form, exactNames); }
        catch (BodyLoadException ex) { throw RecordsApi.LoadFailed(error, ex); }
    }

    /// <summary>
    /// PocketBase's collectionCreate: the body's type and name pick core.NewCollection (its default id and system
    /// fields), then the body is decoded onto it as core.Collection's UnmarshalJSON does (the fields list as sent), and
    /// the model layer checks and saves it (SmrutiApp.CollectionHooks.cs).
    /// </summary>
    private static async Task Create(RequestEvent e, AppState s)
    {
        var ctx = e.HttpContext;
        Req.RequireSuperuser(ctx);
        using var payload = await ReadBodyAsync(ctx, TypeLoadError, CreateTypeForm);
        // The first decode picks the type and name, matching names as BindBody does; the collection's own decode then
        // sets what the body sends under the exact names.
        Bind(payload, CreateTypeForm, TypeLoadError);
        var c = CollectionJson.NewCollection(payload.String("type"), payload.String("name"), "");
        Decode(payload, c);
        await s.App.CollectionCreateRequestHook.Trigger(new CollectionRequestEvent(e, c), ce => SaveAndAnswer(ce, s, "Failed to create collection."));
    }

    /// <summary>
    /// PocketBase's collectionUpdate: the body is decoded onto a copy of the stored collection (the fields list, when
    /// sent, replaces the whole list: a field left out is removed, a field sent with its id under another name is
    /// renamed), which the model layer checks and saves; the record table follows (SyncRecordTableAsync).
    /// </summary>
    private static async Task Update(RequestEvent e, AppState s, string name)
    {
        var ctx = e.HttpContext;
        Req.RequireSuperuser(ctx);
        var c = s.Collections.Get(name).Clone();
        using var payload = await ReadBodyAsync(ctx, DataLoadError, WholeCollection);
        Decode(payload, c);
        await s.App.CollectionUpdateRequestHook.Trigger(new CollectionRequestEvent(e, c), ce => SaveAndAnswer(ce, s, "Failed to update collection."));
    }

    // core.Collection has an UnmarshalJSON, which gets the whole value: its syntax errors come before any other.
    private static readonly GoShape WholeCollection = GoShape.Custom("core.Collection", _ => null);

    // BindBody into the collection: a member of the wrong type fails the request with Go's text in the request log. From a
    // form, PocketBase also turns every rule that is null (superusers only) into "" (everyone), sent or not: its form
    // decoder makes a value for each pointer it passes. That would open a locked collection when only its name was sent,
    // so here a rule that isn't sent stays as it is.
    private static void Decode(Payload payload, Collection c)
    {
        Bind(payload, CollectionForm, DataLoadError, exactNames: true);
        try
        {
            var bodies = payload.Objects(CollectionForm, notFromForm: "system"); // PocketBase ignores it too
            if (bodies.Count == 0) bodies.Add(EmptyObject);
            foreach (var body in bodies) CollectionJson.Unmarshal(c, body);
        }
        catch (BodyLoadException ex) { throw RecordsApi.LoadFailed(DataLoadError, ex); }
        catch (CollectionJsonException ex) { throw RecordsApi.LoadFailed(DataLoadError, new BodyLoadException(ex.Message)); }
    }

    /// <summary>
    /// Saves through the model layer. As in PocketBase, failed checks answer 400 with <paramref name="message"/> and the
    /// errors as data, and any other failure 400 with the raw error.
    /// </summary>
    private static async Task SaveAsync(AppState s, Collection c, string message)
    {
        try { await s.App.SaveAsync(c); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // an API error that a hook threw is a reason like any other here, not the answer
            throw FindValidation(ex) is { } invalid ? ApiException.From(invalid, message)! : ApiException.BadRequest(Inflector.Sentenize(message + " Raw error: \n" + SmrutiApp.ImportErrorText(ex)));
        }
    }

    private const string ImportLoadError = "An error occurred while loading the submitted data.";

    // PocketBase's collectionsImportForm.
    private static readonly GoShape ImportForm = GoShape.Struct("apis.collectionsImportForm",
        ("collections", GoShape.Slice(GoShape.MapAny)), ("deleteMissing", GoShape.Bool));

    /// <summary>
    /// PocketBase's collectionsImport: the form (a non-empty <c>collections</c> list and <c>deleteMissing</c>), then
    /// <c>OnCollectionsImportRequest</c>, whose default action imports the collections in one transaction
    /// (<see cref="SmrutiApp.ImportCollectionsAsync(IReadOnlyList{IReadOnlyDictionary{string, object}}, bool)"/>) and
    /// answers 204. Failed checks answer 400 with their errors; any other failure 400 with the raw error under
    /// <c>collections</c>.
    /// </summary>
    private static async Task Import(RequestEvent e, AppState s)
    {
        var ctx = e.HttpContext;
        Req.RequireSuperuser(ctx);
        List<Dictionary<string, object?>> collections = [];
        bool deleteMissing;
        using (var payload = await RecordsApi.BindFormAsync(ctx, ImportForm, ImportLoadError))
        {
            try
            {
                if (payload.Struct("collections") is { ValueKind: JsonValueKind.Array } list)
                    foreach (var item in list.EnumerateArray())
                        collections.Add(item.ValueKind == JsonValueKind.Object ? (Dictionary<string, object?>)GoCast.Plain(item)! : new(StringComparer.Ordinal));
                deleteMissing = payload.Struct("deleteMissing", null, out var fromForm) switch
                {
                    { ValueKind: JsonValueKind.True } => true,
                    { } v when fromForm => GoCast.ParseBool((v.ValueKind == JsonValueKind.Array ? v.EnumerateArray().FirstOrDefault() : v).GetString() ?? "")
                        ?? throw new BodyLoadException($"strconv.ParseBool: parsing {Go.Quote((v.ValueKind == JsonValueKind.Array ? v.EnumerateArray().FirstOrDefault() : v).GetString() ?? "")}: invalid syntax"),
                    _ => false,
                };
            }
            catch (BodyLoadException ex) { throw RecordsApi.LoadFailed(ImportLoadError, ex); }
        }
        if (collections.Count == 0)
            throw new ApiException(400, "An error occurred while validating the submitted data.",
                new Dictionary<string, FieldError> { ["collections"] = ("validation_required", "Cannot be blank.") });

        await s.App.CollectionsImportRequestHook.Trigger(new CollectionsImportRequestEvent(e, collections, deleteMissing), async ie =>
        {
            try { await s.App.ImportCollectionsAsync(ie.CollectionsData, deleteMissing); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Go's errors.As: a validation error anywhere in the chain answers with its own errors
                if (FindValidation(ex) is { } invalid) throw ApiException.From(invalid, ImportFailed)!;
                var text = "Failed to import the collections configuration. Raw error:\n" + SmrutiApp.ImportErrorText(ex);
                var tree = new ErrorTree();
                tree.Add("collections", new FieldError("validation_collections_import_failure", Inflector.Sentenize(text)) { GoText = text });
                throw new ApiException(400, ImportFailed, tree: tree);
            }
            await RecordsApi.WriteAfterSuccessTx(true, s, () => ie.NoContent(204));
        });
    }

    private const string ImportFailed = "Failed to import collections.";

    internal static ValidationException? FindValidation(Exception? ex) => ex switch
    {
        null => null,
        ValidationException v => v,
        AggregateException all => all.InnerExceptions.Select(FindValidation).FirstOrDefault(x => x is not null),
        _ => FindValidation(ex.InnerException),
    };

    /// <summary>PocketBase's collectionDelete: any failure answers 400, naming the collections that still reference it.</summary>
    private static async Task Delete(RequestEvent e, AppState s, string name)
    {
        var ctx = e.HttpContext;
        Req.RequireSuperuser(ctx);
        var c = s.Collections.Get(name);
        await s.App.CollectionDeleteRequestHook.Trigger(new CollectionRequestEvent(e, c), async de =>
        {
            try { await s.App.DeleteAsync(de.Collection); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var failed = s.Collections.DeleteFailedMessage(de.Collection);
                throw FindValidation(ex) is { } invalid ? ApiException.From(invalid, failed)! : ApiException.BadRequest(failed);
            }
            await RecordsApi.WriteAfterSuccessTx(true, s, () =>
            {
                RequestEvent.WriteStatus(ctx, 204);
                return Task.CompletedTask;
            });
        });
    }
}
