using System.Text.Json.Nodes;
using SmrutiBase;

// A server of your own: the whole of SmrutiBase (the API, realtime, auth, files, the admin UI at /_/) plus a small memos
// app. Its collection comes from the migration in migrations/, and this file adds a request hook, two model hooks, a
// route and a cron job.
// Each part is PocketBase's Go API in C# style: app.OnRecordCreateRequest(...) is PocketBase's
// app.OnRecordCreateRequest(...), and every handler calls e.Next() to go on. Run it like smrutibase:
//   custom-server superuser create <email> <password>
//   custom-server serve --http=127.0.0.1:8090
var app = new SmrutiApp(args);

// A request hook: runs inside POST /api/collections/memos/records once the collection's create rule has passed, before
// the record is checked and saved. Here it trims the title (a title of spaces is then refused as blank). As in
// PocketBase, the rules are checked before this hook runs, so a hook can't make a request pass them.
app.OnRecordCreateRequest("memos").BindFunc(async e =>
{
    e.Record.Set("title", e.Record.GetString("title").Trim());
    await e.Next();
});

// Model hooks: run for every save of a memo, from the API, the admin UI, a migration or this program, before the
// record is checked and written. The word count is always worked out here, whatever a client sends.
app.OnRecordCreate("memos").BindFunc(CountWords);
app.OnRecordUpdate("memos").BindFunc(CountWords);

// A route: GET /api/memos/stats for signed-in users (a 401 for guests). Filter values go in as {:name} placeholders,
// never into the filter text itself.
app.OnServe().BindFunc(async se =>
{
    se.Router.Get("/api/memos/stats", e =>
    {
        var memos = app.FindRecordsByFilter("memos", "owner = {:owner}", parameters: new DbParams { ["owner"] = e.Auth!.Id });
        return e.Json(200, new JsonObject { ["memos"] = memos.Count, ["words"] = memos.Sum(m => m.GetInt("words")) });
    }).Bind(Apis.RequireAuth("users"));
    await se.Next();
});

// A cron job: at the start of every hour (UTC), a digest in the logs (the admin UI shows it under Logs). It is listed
// by GET /api/crons and can be run at once from the admin UI's Crons page.
app.Cron().Add("memosDigest", "0 * * * *", () =>
{
    var memos = app.FindRecordsByFilter("memos", "");
    app.Logger().Info("memos digest", "memos", memos.Count, "words", memos.Sum(m => m.GetInt("words")));
});

return await app.StartAsync();

static Task CountWords(RecordEvent e)
{
    e.Record.Set("words", e.Record.GetString("body").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length);
    return e.Next();
}
