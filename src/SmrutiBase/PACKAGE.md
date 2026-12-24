# SmrutiBase

SmrutiBase is an open-source alternative to PocketBase, built with .NET: the REST API, realtime, auth, file storage, logs, backups, an embedded SQLite database and the admin UI at `/_/`, in one executable. Frontends call it with the official PocketBase JS SDK.

**Not production ready yet:** this is a young 0.x version that no real app has run in production so far. Use it for development, prototypes and trying things out, test it with your own app, and keep backups.

This package is SmrutiBase as a library. Build your own server with it, adding PocketBase-style hooks, routes, migrations and cron jobs in C#:

```csharp
using SmrutiBase;

var app = new SmrutiApp(args);

app.OnRecordCreateRequest("memos").BindFunc(async e =>
{
    e.Record.Set("title", e.Record.GetString("title").Trim());
    await e.Next();
});

app.OnServe().BindFunc(async se =>
{
    se.Router.Get("/api/hello", e => e.Json(200, new System.Text.Json.Nodes.JsonObject { ["message"] = "hello" }))
        .Bind(Apis.RequireAuth());
    await se.Next();
});

return await app.StartAsync();
```

Publish it with Native AOT: `dotnet publish -c Release -r <runtime id>`. The developer guide (`EXTENDING.md`, in each release) covers installing the package, hooks, routes, migrations, cron jobs, builds for each OS and a ready GitHub Actions workflow.

Working with an AI coding agent? Give it the skill in [`skills/smrutibase`](https://github.com/TejpallPathak/smrutibase/tree/main/skills/smrutibase).

The API follows PocketBase's Go API (`core.App`, `core.Record`, the hooks and the router) in C# style. It is `0.x`: it can still change between releases.

License: MIT. Third-party components and their licenses are listed in `THIRD-PARTY-NOTICES.md` in this package.
