using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using SmrutiBase;
using SmrutiBase.Mail;

// The hooks suite's scenario for SmrutiBase: the same hooks as tests/hooks/pb_hooks/main.pb.js, in C#. Keep the two
// files in step; tests/hooks/hooks.mjs compares what the two servers answer.
var app = new SmrutiApp(args);

// ---- cron jobs ----
// Added here, before the bootstrap (as pb_hooks run when PocketBase's plugin registers). Over 20 jobs, so GET /api/crons
// sorts with Go's merge steps too: ids around the "__pb" prefix, upper and lower case, a character between U+E000 and
// U+FFFF and one beyond U+FFFF, a replaced job (it moves to the end) and a removed one. "store_job" notes each run in
// the app store (read back through /x/cron-store).
foreach (var id in new[] { "job10", "job03", "Job07", "job01", "_under", "__pbCustom__", "job15", "zeta", "Ａ", "job02", "\U0001F600",
    "job12", "alpha", "job05", "job20", "job08", "replaced", "job11", "removed", "job04", "Beta", "job06" })
    app.Cron().Add(id, "0 0 1 1 *", () => { });
app.Cron().Add("replaced", "@monthly", () => { });
app.Cron().Remove("removed");
app.Cron().Add("store_job", "@yearly", () => app.Store().Set("hooksCron", (app.Store().Get("hooksCron") as string ?? "") + "ran;"));

app.OnServe().BindFunc(se =>
{
    var r = se.Router;

    // ---- global middlewares ----
    r.BindFunc(e =>
    {
        e.Response.Headers["X-Hooks"] = "on";
        return e.Next();
    });
    r.Bind(new HookHandler<RequestEvent>
    {
        Id = "hooksEarly",
        Priority = -1050,
        Func = e =>
        {
            e.Response.Headers["X-Early"] = e.Auth is null ? "none" : "auth";
            return e.Next();
        },
    });

    // ---- routes ----
    r.Get("/x/hello/{name}", e => e.Json(200, new JsonObject { ["name"] = e.PathValue("name"), ["q"] = e.Request.Query["q"].ToString() }));
    r.Get("/x/auth", e => e.Json(200, new JsonObject { ["collection"] = e.Auth!.Collection.Name })).Bind(Apis.RequireAuth());
    r.Get("/x/users-only", e => e.Json(200, new JsonObject { ["ok"] = true })).Bind(Apis.RequireAuth("users"));
    r.Get("/x/superuser", e => e.Json(200, new JsonObject { ["ok"] = e.HasSuperuserAuth() })).Bind(Apis.RequireSuperuserAuth());
    r.Get("/x/owner/{id}", e => e.Json(200, new JsonObject { ["ok"] = e.PathValue("id").Length })).Bind(Apis.RequireSuperuserOrOwnerAuth());
    r.Get("/x/owner/{id}/{member}", e => e.Json(200, new JsonObject { ["ok"] = e.PathValue("member").Length })).Bind(Apis.RequireSuperuserOrOwnerAuth("member"));
    r.Get("/x/guest", e => e.String(200, "guest")).Bind(Apis.RequireGuestOnly());
    r.Post("/x/echo", async e =>
    {
        var info = await e.RequestInfoAsync();
        var body = new JsonObject();
        foreach (var (key, value) in info.Body ?? new Dictionary<string, JsonElement>()) body[key] = JsonNode.Parse(value.GetRawText());
        await e.Json(200, new JsonObject
        {
            ["body"] = body,
            ["method"] = info.Method,
            ["context"] = info.Context,
            ["q"] = info.Query.GetValueOrDefault("q", ""),
            ["probe"] = info.Headers.GetValueOrDefault("x_probe", ""),
            ["auth"] = info.Auth?.Collection.Name ?? "",
        });
    });
    r.Get("/x/err/bad", _ => throw ApiException.Create(400, "Custom bad request.", new Dictionary<string, FieldError>
    {
        ["title"] = new("custom_code", "Custom message."),
    }));
    r.Get("/x/err/api", _ => throw ApiException.Create(418, "teapot here"));
    r.Get("/x/err/forbidden", e => throw e.ForbiddenError());
    r.Get("/x/text", e => e.String(201, "plain text"));
    r.Get("/x/bootstrap", e => e.Json(200, JsonNode.Parse(app.Store().Get("hooksBootstrap") as string ?? "null")));
    r.Get("/x/crons", e => e.Json(200, new JsonObject
    {
        ["total"] = app.Cron().Total(),
        ["ids"] = new JsonArray([.. app.Cron().Jobs().Select(j => (JsonNode?)j.Id)]),
    }));
    r.Get("/x/cron-store", e => e.Json(200, new JsonObject { ["runs"] = app.Store().Get("hooksCron") as string ?? "" }));
    r.Get("/x/html", e => e.Html(200, "<p>hi</p>"));
    r.Get("/x/fields", e => e.Json(200, JsonNode.Parse("""{"a":1,"b":{"c":2,"d":3},"list":[{"x":1,"y":2}]}""")));
    r.Get("/x/wild/{path...}", e => e.String(200, "path=" + e.PathValue("path")));
    r.Get("/x/exact/{$}", e => e.String(200, "exact"));
    r.Get("/x/sub/", e => e.String(200, "subtree " + e.Request.Path));
    r.Get("/x/order", e => e.Json(200, new JsonObject { ["order"] = e.Get("order") as string }))
        .Bind(
            new HookHandler<RequestEvent> { Priority = 10, Func = e => { e.Set("order", e.Get("order") + "b"); return e.Next(); } },
            new HookHandler<RequestEvent> { Priority = -10, Func = e => { e.Set("order", e.Get("order") + "a"); return e.Next(); } })
        .BindFunc(e => { e.Set("order", e.Get("order") + "c"); return e.Next(); });
    r.Get("/x/nonext", e => e.String(200, "action")).BindFunc(e =>
    {
        e.Response.Headers["X-Stop"] = "1";
        return Task.CompletedTask;
    });
    r.Get("/x/redirect", e => e.Redirect(307, "/x/hello/r"));
    r.Get("/x/redirect-bad", e => e.Redirect(200, "/x"));
    r.Post("/x/audit", async e =>
    {
        var info = await e.RequestInfoAsync();
        var audit = Rec.New(e.App.FindCollectionByNameOrId("audit")!);
        audit.Set("action", "route " + info.Body!["action"].GetString());
        await e.App.SaveAsync(audit);
        await e.Json(200, new JsonObject { ["saved"] = audit.Id.Length });
    }).Bind(Apis.RequireAuth());

    // ---- the app and record API (B9 step 8) ----
    // Each route works on the "rv" collection (every field type) or the "rvu" auth collection and answers a list of
    // [label, value] pairs, as the same routes in pb_hooks/main.pb.js do. The values set are the C# counterparts of
    // what JavaScript passes to Go: a whole number is a long, an array a List<object?>, an object a dictionary.
    r.Get("/x/rv/set", e =>
    {
        var rec = Rec.New(e.App.FindCollectionByNameOrId("rv")!);
        var o = new JsonArray();
        void Put(string label, object? v) => o.Add(new JsonArray(label, Node(v)));
        rec.Set("title", 12L); Put("title=12", rec.Get("title"));
        rec.Set("title", 1.5); Put("title=1.5", rec.Get("title"));
        rec.Set("title", true); Put("title=true", rec.Get("title"));
        rec.Set("title", null); Put("title=null", rec.Get("title"));
        rec.Set("title", new List<object?> { "a", "b" }); Put("title=list", rec.Get("title"));
        rec.Set("code:autogenerate", "x-"); Put("code:autogenerate", new List<object?> { rec.GetString("code")[..2], rec.GetString("code").Length });
        rec.Set("count", "12.5"); Put("count=12.5", rec.Get("count"));
        rec.Set("count+", 2L); Put("count+2", rec.Get("count"));
        rec.Set("count-", "1"); Put("count-1", rec.Get("count"));
        Put("getInt(count)", rec.GetInt("count"));
        Put("getFloat(count)", rec.GetFloat("count"));
        Put("getString(count)", rec.GetString("count"));
        Put("getBool(count)", rec.GetBool("count"));
        rec.Set("count", "abc"); Put("count=abc", rec.Get("count"));
        rec.Set("count", true); Put("count=true", rec.Get("count"));
        rec.Set("count", "-1e3"); Put("count=-1e3", rec.Get("count"));
        rec.Set("flag", "t"); Put("flag=t", rec.Get("flag"));
        rec.Set("flag", "yes"); Put("flag=yes", rec.Get("flag"));
        rec.Set("flag", 2L); Put("flag=2", rec.Get("flag"));
        Put("getString(flag)", rec.GetString("flag"));
        Put("getInt(flag)", rec.GetInt("flag"));
        rec.Set("when", "2024-01-02 03:04:05.678Z"); Put("when", rec.GetString("when"));
        rec.Set("when", "2024-01-02"); Put("when=date only", rec.GetString("when"));
        rec.Set("when", 1700000000L); Put("when=unix", rec.GetString("when"));
        rec.Set("when", "2024-01-02T03:04:05+02:00"); Put("when=offset", rec.GetString("when"));
        rec.Set("when", "2024-01-02T03:04:05.123456789Z"); Put("when=nanos", rec.GetString("when"));
        rec.Set("when", "not a date"); Put("when=bad", rec.GetString("when"));
        Put("getDateTime(empty)", Dt(rec.GetDateTime("when")));
        rec.Set("when", "2024-05-06 07:08:09.123Z"); Put("getDateTime", Dt(rec.GetDateTime("when")));
        Put("getString(title) of a date", Dt(rec.GetDateTime("title")));
        rec.Set("tags", "a"); Put("tags=a", rec.Get("tags"));
        rec.Set("tags+", new List<object?> { "b", "a" }); Put("tags+", rec.Get("tags"));
        rec.Set("+tags", "c"); Put("+tags", rec.Get("tags"));
        rec.Set("tags-", "a"); Put("tags-", rec.Get("tags"));
        rec.Set("tags", "[\"a\",\"x\"]"); Put("tags=json text", rec.Get("tags"));
        rec.Set("tags", ""); Put("tags=empty", rec.Get("tags"));
        rec.Set("tags", new List<object?> { "a", "", "a", 5L }); Put("tags=mixed list", rec.Get("tags"));
        rec.Set("one", new List<object?> { "a", "b" }); Put("one=list", rec.Get("one"));
        rec.Set("one+", "c"); Put("one+", rec.Get("one"));
        rec.Set("one-", "c"); Put("one-", rec.Get("one"));
        Put("getStringSlice(one)", rec.GetStringSlice("one"));
        rec.Set("data", new Dictionary<string, object?> { ["a"] = new List<object?> { 1L, "x", true, null, 2.5 } }); Put("data=object", rec.GetString("data"));
        rec.Set("data", "abc"); Put("data=abc", rec.GetString("data"));
        rec.Set("data", "123"); Put("data=123", rec.GetString("data"));
        rec.Set("data", ""); Put("data=empty", rec.GetString("data"));
        rec.Set("data", null); Put("data=null", rec.GetString("data"));
        rec.Set("data", 1.5); Put("data=1.5", rec.GetString("data"));
        rec.Set("data", 7L); Put("data=7", rec.GetString("data"));
        rec.Set("data", "{\"b\":1}"); Put("data=json text", rec.GetString("data"));
        rec.Set("data", "<a&b>"); Put("data=html text", rec.GetString("data"));
        rec.Set("data", new List<object?> { "<a&b>", "\u0001\t", "é" }); Put("data=list", rec.GetString("data"));
        rec.Set("data", true); Put("data=true", rec.GetString("data"));
        Put("getStringSlice(data)", rec.GetStringSlice("data"));
        rec.Set("data", "[\"p\",\"q\"]"); Put("getStringSlice(data list)", rec.GetStringSlice("data"));
        rec.Set("loc", new Dictionary<string, object?> { ["lon"] = 1.5, ["lat"] = 2L }); Put("loc=object", rec.GetGeoPoint("loc"));
        rec.Set("loc", "{\"lon\":3,\"lat\":\"x\"}"); Put("loc=bad lat", rec.GetGeoPoint("loc"));
        rec.Set("loc", "{\"lat\":4}"); Put("loc=lat only", rec.GetGeoPoint("loc"));
        rec.Set("loc", "nope"); Put("loc=text", rec.GetGeoPoint("loc"));
        rec.Set("loc", null); Put("loc=null", rec.GetGeoPoint("loc"));
        rec.Set("rel", new List<object?> { "r1", "r2", "r3" }); rec.Set("rel-", new List<object?> { "r1", "r3" }); Put("rel", rec.Get("rel"));
        rec.Set("note", 5L); Put("note=5", rec.Get("note"));
        rec.Set("site", 0.25); Put("site=0.25", rec.Get("site"));
        rec.Set("mail", false); Put("mail=false", rec.Get("mail"));
        rec.Set("extra", 5L); Put("extra (custom)", rec.Get("extra"));
        Put("getInt(extra)", rec.GetInt("extra"));
        rec.Set("extra2", "7.9"); Put("getInt(extra2)", rec.GetInt("extra2"));
        Put("getFloat(extra2)", rec.GetFloat("extra2"));
        Put("expand", rec.Get("expand"));
        Put("missing", rec.Get("nope"));
        Put("getString(missing)", rec.GetString("nope"));
        Put("getStringSlice(title)", rec.GetStringSlice("title"));
        rec.Load(new Dictionary<string, object?> { ["title"] = "loaded", ["count"] = 3L }); Put("load", new List<object?> { rec.Get("title"), rec.Get("count") });
        return e.Json(200, o);
    }).Bind(Apis.RequireSuperuserAuth());

    r.Post("/x/rv/save", async e =>
    {
        var rec = Rec.New(e.App.FindCollectionByNameOrId("rv")!);
        rec.Set("title", "saved");
        rec.Set("docs", new List<object?> { FileUpload.FromBytes(Encoding.UTF8.GetBytes("hello one"), "First File.txt") });
        rec.Set("docs+", FileUpload.FromBytes(Encoding.UTF8.GetBytes("hello two"), "second.txt"));
        var o = new JsonArray();
        void Put(string label, object? v) => o.Add(new JsonArray(label, Node(v)));
        Put("unsaved", rec.GetUnsavedFiles("docs").Select(f => new List<object?> { f.Name, f.OriginalName, f.Size }).ToList());
        Put("unsaved (with :unsaved)", rec.GetUnsavedFiles("docs:unsaved").Count);
        Put("get docs before save", ((System.Collections.ICollection)rec.Get("docs")!).Count);
        Put("names before save", rec.GetStringSlice("docs"));
        await e.App.SaveAsync(rec);
        var fresh = e.App.FindRecordById("rv", rec.Id)!;
        Put("names after save", fresh.GetStringSlice("docs"));
        Put("unsaved after save", fresh.GetUnsavedFiles("docs").Count);
        fresh.Set("docs-", fresh.GetStringSlice("docs")[0]);
        await e.App.SaveAsync(fresh);
        Put("after remove", e.App.FindRecordById("rv", rec.Id)!.GetStringSlice("docs"));
        await e.Json(200, o);
    }).Bind(Apis.RequireSuperuserAuth());

    r.Post("/x/rv/auth", async e =>
    {
        var rec = Rec.New(e.App.FindCollectionByNameOrId("rvu")!);
        var o = new JsonArray();
        void Put(string label, object? v) => o.Add(new JsonArray(label, Node(v)));
        rec.SetEmail("rv@example.test");
        rec.SetPassword("secret123");
        Put("email", rec.Email());
        Put("plain", rec.Get("password"));
        Put("hash prefix", rec.GetString("password:hash")[..4]);
        Put("validate right", rec.ValidatePassword("secret123"));
        Put("validate wrong", rec.ValidatePassword("secret124"));
        Put("verified", rec.Verified());
        rec.SetVerified(true);
        Put("verified after set", rec.Verified());
        Put("emailVisibility", rec.EmailVisibility());
        rec.SetEmailVisibility(true);
        Put("emailVisibility after set", rec.EmailVisibility());
        Put("isSuperuser", rec.IsSuperuser());
        Put("tokenKey before save", rec.TokenKey().Length);
        await e.App.SaveAsync(rec);
        var fresh = e.App.FindRecordById("rvu", rec.Id)!;
        Put("tokenKey length", fresh.TokenKey().Length);
        Put("plain after load", fresh.Get("password"));
        Put("validate after load", fresh.ValidatePassword("secret123"));
        var oldKey = fresh.TokenKey();
        fresh.RefreshTokenKey();
        Put("refreshTokenKey changes it", fresh.TokenKey() != oldKey && fresh.TokenKey().Length == 50);
        var pass = fresh.SetRandomPassword();
        Put("random password length", pass.Length);
        Put("plain after random", fresh.Get("password"));
        Put("validate random", fresh.ValidatePassword(pass));
        Put("validate old after random", fresh.ValidatePassword("secret123"));
        await e.App.SaveAsync(fresh);
        Put("validate random after save", e.App.FindRecordById("rvu", rec.Id)!.ValidatePassword(pass));
        fresh.SetPassword("");
        Put("empty password clears the hash", fresh.GetString("password:hash"));
        Put("superuser", e.Auth!.IsSuperuser());
        await e.Json(200, o);
    }).Bind(Apis.RequireSuperuserAuth());

    r.Get("/x/rv/find", e =>
    {
        var app = e.App;
        var o = new JsonArray();
        void Put(string label, object? v) => o.Add(new JsonArray(label, Node(v)));
        static List<string> Titles(IEnumerable<Rec> list) => [.. list.Select(x => x.GetString("title"))];
        Put("filter, sort, params", Titles(app.FindRecordsByFilter("rv", "count > {:min} && title != {:t}", "-count", 10, 0, new DbParams { ["min"] = 1L, ["t"] = "c" })));
        Put("limit and offset", Titles(app.FindRecordsByFilter("rv", "count > 0", "title", 2, 1)));
        Put("no limit", Titles(app.FindRecordsByFilter("rv", "count > 0", "title", 0, 0)));
        Put("quotes in a param", Titles(app.FindRecordsByFilter("rv", "title = {:t}", "", 0, 0, new DbParams { ["t"] = "it's \"q\"" })));
        Put("a list param is JSON", Titles(app.FindRecordsByFilter("rv", "title = {:t}", "", 0, 0, new DbParams { ["t"] = new List<object?> { "a" } })));
        Put("a null param", Titles(app.FindRecordsByFilter("rv", "count > 0 && note = {:n}", "title", 0, 0, new DbParams { ["n"] = null })));
        Put("a bool param", Titles(app.FindRecordsByFilter("rv", "flag = {:f}", "title", 0, 0, new DbParams { ["f"] = true })));
        Put("an unused param", Titles(app.FindRecordsByFilter("rv", "title = 'a'", "", 0, 0, new DbParams { ["other"] = 1L })));
        Put("sort by two", Titles(app.FindRecordsByFilter("rv", "count > 0", "-flag,title", 0, 0)));
        Put("first", app.FindFirstRecordByFilter("rv", "count = {:c}", new DbParams { ["c"] = 3L })!.GetString("title"));
        var a = app.FindFirstRecordByData("rv", "title", "a")!;
        var b = app.FindFirstRecordByData("rv", "title", "b")!;
        Put("by data", new List<object?> { a.GetInt("count"), b.GetInt("count") });
        Put("by ids", Titles(app.FindRecordsByIds("rv", [b.Id, a.Id, "missing"])).Order(StringComparer.Ordinal).ToList());
        Put("by ids, none", app.FindRecordsByIds("rv", []).Count);
        Put("auth collections", app.FindAllCollections("auth").Select(c => c.Name).ToList());
        Put("base and view collections", app.FindAllCollections("base", "view").Select(c => c.Name).ToList());
        Put("all collections", app.FindAllCollections().Count);
        var octo = app.FindFirstRecordByFilter("members", "email = 'octo@members.test'")!;
        Put("external auths", app.FindAllExternalAuthsByRecord(octo).Select(x => new List<object?> { x.GetString("provider"), x.GetString("providerId") }).ToList());
        Put("external auths, none", app.FindAllExternalAuthsByRecord(app.FindAuthRecordByEmail("rvu", "rv@example.test")!).Count);
        return e.Json(200, o);
    }).Bind(Apis.RequireSuperuserAuth());

    // Go's errors reach JavaScript as "GoError: <text>". Where PocketBase returns sql.ErrNoRows, the C# finders return
    // null; the route reports that as PocketBase's error so the two answers line up.
    r.Get("/x/rv/errors", async e =>
    {
        var app = e.App;
        var o = new JsonArray();
        async Task Msg(string label, Func<Task<object?>> fn)
        {
            try
            {
                var v = await fn();
                o.Add(v is null ? new JsonArray(label, "error", "GoError: sql: no rows in result set") : new JsonArray(label, "ok", "value"));
            }
            catch (Exception ex)
            {
                o.Add(new JsonArray(label, "error", "GoError: " + ex.Message));
            }
        }
        await Msg("bad filter", () => Task.FromResult<object?>(app.FindRecordsByFilter("rv", "title ~~ 1", "", 0, 0)));
        await Msg("unknown field in filter", () => Task.FromResult<object?>(app.FindRecordsByFilter("rv", "nope = 1", "", 0, 0)));
        await Msg("bad sort", () => Task.FromResult<object?>(app.FindRecordsByFilter("rv", "", "nope", 0, 0)));
        await Msg("unknown collection", () => Task.FromResult<object?>(app.FindRecordsByFilter("nope", "", "", 0, 0)));
        await Msg("first, no match", () => Task.FromResult<object?>(app.FindFirstRecordByFilter("rv", "title = 'zzz'")));
        await Msg("by data, unknown field", () => Task.FromResult<object?>(app.FindFirstRecordByData("rv", "nope", 1L)));
        await Msg("by data, no match", () => Task.FromResult<object?>(app.FindFirstRecordByData("rv", "title", "zzz")));
        await Msg("by id, no match", () => Task.FromResult<object?>(app.FindRecordById("rv", "zzz")));
        await Msg("db, missing param", async () => await app.DB().NewQuery("SELECT {:x}").ExecuteAsync());
        await Msg("db, bad SQL", async () => await app.DB().NewQuery("SELEC 1").ExecuteAsync());
        await Msg("db, taken id", async () => await app.DB().NewQuery("INSERT INTO {{rv}} ([[id]]) SELECT [[id]] FROM {{rv}} LIMIT 1").ExecuteAsync());
        await Msg("db, unknown table", async () => await app.DB().NewQuery("SELECT * FROM {{nope}}").OneAsync());
        await e.Json(200, o);
    }).Bind(Apis.RequireSuperuserAuth());

    r.Get("/x/rv/db", async e =>
    {
        var db = e.App.DB();
        var o = new JsonArray();
        void Put(string label, object? v) => o.Add(new JsonArray(label, Node(v)));
        var rows = await db.NewQuery("SELECT [[title]], CAST([[rv.count]] AS INTEGER) AS n FROM {{rv}} WHERE [[count]] > {:min} AND [[title]] != {:skip} ORDER BY [[title]]")
            .Bind(new DbParams { ["min"] = 1L }).Bind(new DbParams { ["skip"] = "zzz" }).AllAsync();
        Put("all", rows.Select(x => new List<object?> { x["title"], x["n"] }).ToList());
        var one = await db.NewQuery("SELECT COUNT(*) AS total FROM {{rv}} WHERE [[count]] > 0").OneAsync();
        Put("one", one!["total"]);
        var changed = await db.NewQuery("UPDATE {{rv}} SET [[note]] = {:n} WHERE [[title]] = {:t}").Bind(new DbParams { ["n"] = "via db", ["t"] = "b" }).ExecuteAsync();
        Put("execute", changed);
        Put("read back", e.App.FindFirstRecordByData("rv", "title", "b")!.GetString("note"));
        var bound = await db.NewQuery("SELECT {:a} AS x UNION ALL SELECT {:a}").Bind(new DbParams { ["a"] = "first" }).Bind(new DbParams { ["a"] = "second" }).AllAsync();
        Put("bind again", bound.Select(x => x["x"]).ToList());
        var flags = await db.NewQuery("SELECT {:t} AS n UNION ALL SELECT {:f}").Bind(new DbParams { ["t"] = true, ["f"] = false }).AllAsync();
        Put("bools bind as numbers", flags.Select(x => x["n"]).ToList());
        await e.Json(200, o);
    }).Bind(Apis.RequireSuperuserAuth());

    r.Get("/x/rv/settings", e =>
    {
        var s = e.App.Settings();
        var logger = e.App.Logger();
        logger.Info("hooks-logger info", "a", 1L, "b", "two", "c", true, "d", 1.5, "e", null);
        logger.With("w", "with", "a", "from with").Info("hooks-logger with", "a", 1L);
        logger.WithGroup("g").Info("hooks-logger group", "a", 1L, "b", new Dictionary<string, object?> { ["x"] = "y" });
        logger.WithGroup("g").With("h", 2L).Info("hooks-logger group and with", "a", 1L);
        logger.Error("hooks-logger error", "odd");
        logger.Debug("hooks-logger debug (below logs.minLevel)", "a", 1L);
        return e.Json(200, new JsonObject
        {
            ["appName"] = s.Meta.AppName, ["batch"] = s.Batch.Enabled, ["smtp"] = s.Smtp.Enabled, ["minLevel"] = s.Logs.MinLevel, ["maxDays"] = s.Logs.MaxDays,
        });
    }).Bind(Apis.RequireSuperuserAuth());

    r.Post("/x/rv/mail", async e =>
    {
        var message = new MailMessage
        {
            From = new("sender@example.test", "Sénder Name"),
            To = [new("to1@example.test"), new("to2@example.test", "To Two")],
            Cc = [new("cc@example.test", "Cc, Person")],
            Bcc = [new("bcc@example.test")],
            Subject = "Hooks mail ü",
            Html = "<p>Hello <b>there</b></p>",
            Headers = { ["X-Hooks-Mail"] = "yes ü" },
            Attachments = { ["a b.txt"] = new MemoryStream(Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("attached text ", 10)))) },
            InlineAttachments = { ["pic.gif"] = new MemoryStream(Encoding.UTF8.GetBytes("GIF89a1234")) },
        };
        await e.App.NewMailClient().SendAsync(message);
        await e.Json(200, new JsonObject { ["sent"] = true });
    }).Bind(Apis.RequireSuperuserAuth());

    return se.Next();
});

// ---- record request hooks ("hooked" only) ----
app.OnRecordCreateRequest("hooked").BindFunc(async e =>
{
    var title = e.Record.Get("title") as string ?? "";
    if (title == "block")
        throw ApiException.Create(400, "Blocked by hook.", new Dictionary<string, FieldError> { ["title"] = new("blocked", "Blocked title.") });
    var info = await e.RequestInfoAsync();
    if (info.Body is { } body && body.TryGetValue("tag", out var tag) && tag.ValueKind == JsonValueKind.String && tag.GetString() is { Length: > 0 } t)
        e.Record.Set("note", "tag " + t);
    e.Record.Set("title", title + " (hooked)");
    await e.Next();
});
app.OnRecordsListRequest("hooked").BindFunc(e =>
{
    foreach (var rec in e.Records) rec.Set("note", "listed");
    return e.Next();
});
app.OnRecordViewRequest("hooked").BindFunc(e =>
{
    e.Record.Set("note", "viewed");
    return e.Next();
});
app.OnRecordUpdateRequest("hooked").BindFunc(e =>
{
    e.Record.Set("note", "updated by hook");
    return e.Next();
});
app.OnRecordDeleteRequest("hooked").BindFunc(e =>
{
    if ((e.Record.Get("title") as string ?? "").Contains("keep", StringComparison.Ordinal)) throw ApiException.Create(403, "Kept by hook.");
    return e.Next();
});

// ---- model hooks that change records and save others ----
app.OnRecordCreate("hooked").BindFunc(e =>
{
    if ((e.Record.Get("note") as string ?? "") == "") e.Record.Set("note", "from model hook");
    return e.Next();
});
app.OnRecordAfterCreateSuccess("hooked").BindFunc(async e =>
{
    await Audit(e.App, "created " + e.Record.Get("title"));
    await e.Next();
});
app.OnRecordAfterDeleteSuccess("hooked").BindFunc(async e =>
{
    await Audit(e.App, "deleted " + e.Record.Get("title"));
    await e.Next();
});

// ---- auth request hooks ("members" only) ----
// Each one adds its name to the X-Auth-Hook header, so a step shows which hooks ran and in which order.
app.OnRecordAuthWithPasswordRequest("members").BindFunc(e =>
{
    Mark(e, "password");
    if (e.Identity == "alias") e.Record = e.App.FindAuthRecordByEmail("members", "m1@members.test");
    if (e.Password == "blocked-pass-1") throw ApiException.Create(400, "Blocked by password hook.");
    return e.Next();
});
app.OnRecordAuthRequest("members").BindFunc(async e =>
{
    Mark(e, "auth:" + (e.AuthMethod.Length > 0 ? e.AuthMethod : "-"));
    if (e.Record.Get("name") as string == "deny") throw ApiException.Create(403, "Denied by auth hook.");
    e.Record.Set("note", "auth " + (e.AuthMethod.Length > 0 ? e.AuthMethod : "-"));
    if (e.AuthMethod == "password") e.Meta = new JsonObject { ["hooked"] = true, ["method"] = e.AuthMethod };
    if (e.Request.Query["custom"] == "1") await e.Json(200, new JsonObject { ["custom"] = e.Record.Get("name") as string });
    await e.Next();
});
app.OnRecordAuthRefreshRequest("members").BindFunc(e =>
{
    Mark(e, "refresh");
    return e.Next();
});
app.OnRecordRequestOTPRequest("members").BindFunc(e =>
{
    Mark(e, "request-otp:" + (e.Record is null ? "none" : "found"));
    e.Password = "135790";
    return e.Next();
});
app.OnRecordAuthWithOTPRequest("members").BindFunc(e =>
{
    Mark(e, "otp:" + (e.OTP.Get("recordRef") as string == e.Record.Id ? "own" : "other"));
    return e.Next();
});
app.OnRecordAuthWithOAuth2Request("members").BindFunc(e =>
{
    Mark(e, "oauth2:" + e.ProviderName + ":" + (e.IsNewRecord ? "new" : "existing"));
    if (e.IsNewRecord)
    {
        e.OAuth2User.Name = "Hooked " + e.OAuth2User.Name;
        e.CreateData = new JsonObject { ["note"] = "from oauth2 hook" };
    }
    return e.Next();
});
app.OnRecordRequestVerificationRequest("members").BindFunc(e =>
{
    Mark(e, "request-verification");
    return e.Next();
});
app.OnRecordConfirmVerificationRequest("members").BindFunc(e =>
{
    Mark(e, "confirm-verification");
    if (e.Record.Get("name") as string == "noverify") throw ApiException.Create(400, "Verification refused by hook.");
    return e.Next();
});
app.OnRecordRequestPasswordResetRequest("members").BindFunc(e =>
{
    Mark(e, "request-password-reset");
    return e.Next();
});
app.OnRecordConfirmPasswordResetRequest("members").BindFunc(e =>
{
    Mark(e, "confirm-password-reset");
    return e.Next();
});
app.OnRecordRequestEmailChangeRequest("members").BindFunc(e =>
{
    Mark(e, "request-email-change");
    if (e.NewEmail.StartsWith("blocked", StringComparison.Ordinal)) throw ApiException.Create(400, "Blocked email change.");
    return e.Next();
});
app.OnRecordConfirmEmailChangeRequest("members").BindFunc(e =>
{
    Mark(e, "confirm-email-change:" + e.NewEmail);
    return e.Next();
});

// ---- collection, settings, file, realtime and batch request hooks ----
// Each one adds its name to the X-Req-Hook header. They change things only for the hooks suite's own names ("hooked_*"
// collections, the "hooked_files" collection) or when the request asks with ?hook=1, so the set-up requests stay plain.
app.OnCollectionsListRequest().BindFunc(e =>
{
    ReqMark(e, "collections-list:" + e.Collections.Count);
    if (e.Request.Query["hook"] == "1")
        foreach (var c in e.Collections) c.Name += "-listed";
    return e.Next();
});
app.OnCollectionViewRequest().BindFunc(e =>
{
    ReqMark(e, "collection-view:" + e.Collection.Name);
    return e.Next();
});
app.OnCollectionCreateRequest().BindFunc(e =>
{
    ReqMark(e, "collection-create:" + e.Collection.Name);
    if (e.Collection.Name == "hooked_blocked") throw ApiException.Create(400, "Blocked collection.");
    if (e.Collection.Name.StartsWith("hooked_", StringComparison.Ordinal)) e.Collection.ListRule = "id != ''";
    return e.Next();
});
app.OnCollectionUpdateRequest().BindFunc(e =>
{
    ReqMark(e, "collection-update:" + e.Collection.Name);
    if (e.Collection.Name.StartsWith("hooked_", StringComparison.Ordinal)) e.Collection.ViewRule = "id != 'x'";
    return e.Next();
});
app.OnCollectionDeleteRequest().BindFunc(e =>
{
    ReqMark(e, "collection-delete:" + e.Collection.Name);
    if (e.Collection.Name == "hooked_keep") throw ApiException.Create(403, "Kept collection.");
    return e.Next();
});
app.OnSettingsListRequest().BindFunc(e =>
{
    ReqMark(e, "settings-list");
    if (e.Request.Query["hook"] == "1") e.Settings.Meta.AppName = "Listed " + e.Settings.Meta.AppName;
    return e.Next();
});
app.OnSettingsUpdateRequest().BindFunc(e =>
{
    ReqMark(e, "settings-update:" + e.OldSettings.Meta.AppName);
    if (e.NewSettings.Meta.AppName == "Blocked") throw ApiException.Create(400, "Blocked settings.");
    if (e.Request.Query["hook"] == "1") e.NewSettings.Meta.AppName += " (hooked)";
    return e.Next();
});
app.OnFileTokenRequest("users").BindFunc(e =>
{
    ReqMark(e, "file-token:" + e.Record.Collection.Name);
    if (e.Request.Query["hook"] == "1") e.Token = "hooked-token";
    return e.Next();
});
app.OnFileDownloadRequest("hooked_files").BindFunc(e =>
{
    ReqMark(e, "download:" + e.FileField.Name + ":" + (e.ThumbError?.Message ?? "-"));
    if (e.Request.Query["deny"] == "1") throw ApiException.Create(403, "No download.");
    if (e.Request.Query["rename"] == "1")
    {
        e.ServedName = "renamed.txt";
        e.Response.Headers["X-Frame-Options"] = "DENY";
    }
    return e.Next();
});
app.OnRealtimeConnectRequest().BindFunc(e =>
{
    ReqMark(e, "realtime-connect");
    return e.Next();
});
app.OnRealtimeMessageSend().BindFunc(e =>
{
    if (e.Message.Name == "PB_CONNECT") ReqMark(e, "message:PB_CONNECT");
    if (e.Message.Name == "hooked/*")
    {
        if (Encoding.UTF8.GetString(e.Message.Data).Contains("drop me", StringComparison.Ordinal)) return Task.CompletedTask;
        e.Message.Name = "hooked-renamed";
    }
    return e.Next();
});
app.OnRealtimeSubscribeRequest().BindFunc(e =>
{
    ReqMark(e, "realtime-subscribe:" + e.Subscriptions.Count);
    if (e.Subscriptions.Contains("refuse")) throw ApiException.Create(400, "Refused subscription.");
    e.Subscriptions = [.. e.Subscriptions.Where(x => !x.StartsWith("audit", StringComparison.Ordinal))];
    return e.Next();
});
// ---- app hooks: bootstrap and terminate ----
// OnBootstrap records what it saw before and after the default action (read back through /x/bootstrap). OnTerminate
// and OnBootstrapClear note their order in the app store; once the terminate chain is done, the notes go to the file
// named by HOOKS_TERMINATE_FILE (the hooks suite reads it after stopping the server with SIGTERM).
app.OnBootstrap().BindFunc(async e =>
{
    var before = e.App.IsBootstrapped();
    await e.Next();
    e.App.Store().Set("hooksBootstrap", new JsonObject
    {
        ["before"] = before, ["after"] = e.App.IsBootstrapped(), ["users"] = e.App.FindCollectionByNameOrId("users") is not null,
    }.ToJsonString());
});
app.OnBootstrapClear().BindFunc(async e =>
{
    Note(e.App, "bootstrap-clear(" + Bool(e.App.IsBootstrapped()) + ");");
    await e.Next();
    Note(e.App, "cleared(" + Bool(e.App.IsBootstrapped()) + ");");
});
app.OnTerminate().BindFunc(async e =>
{
    Note(e.App, "terminate(restart=" + Bool(e.IsRestart) + ");");
    await e.Next();
    if (Environment.GetEnvironmentVariable("HOOKS_TERMINATE_FILE") is { Length: > 0 } file)
        File.WriteAllText(file, e.App.Store().Get("hooksEvents") + "done");
});

// ---- record enrich hooks ----
// Custom data with the request's context and viewer, "note" hidden and the hidden "secret" shown; the records titled
// "fail" (an API error) and "crash" (a plain error) are refused unless the request asks with ?safe=1.
app.OnRecordEnrich("enriched").BindFunc(e =>
{
    var title = e.Record.Get("title") as string;
    var safe = e.RequestInfo.Query.TryGetValue("safe", out var sv) && sv == "1";
    if (title == "fail" && !safe) throw ApiException.Create(400, "Enrich refused.");
    if (title == "crash" && !safe) throw new InvalidOperationException("enrich crash");
    e.Record.WithCustomData(true);
    e.Record.Set("ctx", e.RequestInfo.Context);
    e.Record.Set("viewer", e.RequestInfo.Auth is { } a ? a.Collection.Name : "guest");
    e.Record.Hide("note");
    e.Record.Unhide("secret");
    return e.Next();
});
app.OnRecordEnrich("enriched_users").BindFunc(e =>
{
    if (e.Record.Get("name") as string == "fail" && !(e.RequestInfo.Query.TryGetValue("safe", out var sv) && sv == "1"))
        throw ApiException.Create(400, "Auth enrich refused.");
    e.Record.WithCustomData(true);
    e.Record.Set("ctx", e.RequestInfo.Context);
    e.Record.Set("self", e.RequestInfo.Auth is { } a && a.Id == e.Record.Id);
    return e.Next();
});
app.OnBatchRequest().BindFunc(e =>
{
    ReqMark(e, "batch:" + e.Batch.Count);
    foreach (var item in e.Batch)
    {
        if (item.Url.Contains("refuse", StringComparison.Ordinal)) throw ApiException.Create(400, "Batch refused.");
        if (item.Body?["title"]?.GetValue<string>() == "bb") item.Body["title"] = "bb (batch hook)";
    }
    return e.Next();
});

return await app.StartAsync();

// Go's Header.Add: one more value for the header.
static void Mark(RequestEvent e, string name) => e.Response.Headers.Append("X-Auth-Hook", name);

static void ReqMark(RequestEvent e, string name) => e.Response.Headers.Append("X-Req-Hook", name);

static void Note(SmrutiApp app, string text) => app.Store().Set("hooksEvents", (app.Store().Get("hooksEvents") as string ?? "") + text);

static string Bool(bool value) => value ? "true" : "false";

static async Task Audit(SmrutiApp app, string action)
{
    var audit = Rec.New(app.FindCollectionByNameOrId("audit")!);
    audit.Set("action", action);
    await app.SaveAsync(audit);
}

// A value from the record API as JSON, the way Go's encoding/json writes the same value for PocketBase.
static JsonNode? Node(object? v) => v switch
{
    null => null,
    JsonNode n => n,
    string s => JsonValue.Create(s),
    bool b => JsonValue.Create(b),
    double d => JsonValue.Create(d),
    int i => JsonValue.Create(i),
    long l => JsonValue.Create(l),
    GeoPoint p => new JsonObject { ["lon"] = p.Lon, ["lat"] = p.Lat },
    System.Collections.IDictionary d => new JsonObject(d.Keys.Cast<object>().Select(k => KeyValuePair.Create(k.ToString()!, Node(d[k])))),
    System.Collections.IEnumerable list => new JsonArray([.. list.Cast<object?>().Select(Node)]),
    _ => JsonValue.Create(v.ToString()),
};

// types.DateTime's String(): the date in UTC, or "" for the zero time.
static string Dt(DateTime d) => d == DateTime.MinValue ? "" : d.ToString("yyyy-MM-dd HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture);
