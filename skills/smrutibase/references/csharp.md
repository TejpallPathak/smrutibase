# A server of your own in C#

The `SmrutiBase` NuGet package is the whole server as a library, like PocketBase's Go framework with the same names. Your program has the same API, admin UI, commands and flags as `smrutibase`, plus your code. Take it when the server code is more than a few hooks, or when the team works in .NET.

The guide is https://github.com/TejpallPathak/smrutibase/blob/main/docs/EXTENDING.md: read it before you start. The complete example these snippets come from is https://github.com/TejpallPathak/smrutibase/tree/main/samples/custom-server.

1. Install the latest .NET 11 SDK. Native AOT builds also need the C++ tools of the system.
2. Put `SmrutiBase.<version>.nupkg` from the release into a `packages/` folder of the project, and name that folder in `nuget.config` (section 2 of the guide has the whole file). The package isn't on nuget.org.
3. Write `Program.cs`:

```csharp sample
using System.Text.Json.Nodes;
using SmrutiBase;

var app = new SmrutiApp(args);

app.OnRecordCreateRequest("memos").BindFunc(async e =>
{
    e.Record.Set("title", e.Record.GetString("title").Trim());
    await e.Next();
});

app.OnServe().BindFunc(async se =>
{
    se.Router.Get("/api/memos/stats", e =>
    {
        var memos = app.FindRecordsByFilter("memos", "owner = {:owner}", parameters: new DbParams { ["owner"] = e.Auth!.Id });
        return e.Json(200, new JsonObject { ["memos"] = memos.Count, ["words"] = memos.Sum(m => m.GetInt("words")) });
    }).Bind(Apis.RequireAuth("users"));
    await se.Next();
});

return await app.StartAsync();
```

4. Describe the collections in migrations: a class with a `[ModuleInitializer]` that calls `Migrations.Register(up, down)`, in a file named `<unix time>_<name>.cs`. The sample has one, and `dotnet run -- migrate create <name>` writes an empty one.
5. Run it with `dotnet run -- serve --http=127.0.0.1:8090 --dir=sb_data`, and publish it with `dotnet publish -c Release -r <runtime id>`.

Keep in mind:
- Every handler ends with `await e.Next()`, unless it refuses by throwing (`new BadRequestError("...")`) or answers itself.
- Values go into filters as `{:name}`, never into the text.
- Native AOT: write JSON with `JsonObject` or a source-generated `JsonSerializerContext`, and fix every `IL` warning of the publish.
- The C# API can change in any 0.x version: read the release notes before you change the version.
- JavaScript hooks and migrations (`sb_hooks`, `.js` files) belong to the `smrutibase` program; a C# server has its own.
