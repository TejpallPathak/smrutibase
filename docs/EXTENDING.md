# Building your own server on SmrutiBase

> **SmrutiBase is not production ready yet.** It is a young 0.x version that no real app has run in production so far. Use it for development and prototypes, test it with your own app, and keep backups. Until 1.0, the C# API can change in any release.

SmrutiBase is an open-source alternative to PocketBase, built with .NET. It comes two ways:
- **The `smrutibase` program**: download it and run it. No code.
- **The `SmrutiBase` .NET library**: a NuGet package in each release. Use it when your app needs code on the server: hooks that check or change data, your own routes, migrations that define your collections, and scheduled jobs.

A server built on the library is the whole of SmrutiBase plus your code: the same API, realtime, auth, files, admin UI at `/_/`, and the same commands (`serve`, `superuser`, `migrate`). You publish it as one native executable with Native AOT, like `smrutibase` itself.

It works the way PocketBase's Go framework does, and the names follow PocketBase's Go API: `app.OnRecordCreateRequest(...)`, `e.Next()`, `app.FindRecordsByFilter(...)`, `app.Save(...)` (here `SaveAsync`). PocketBase's Go guides at https://pocketbase.io/docs/go-overview/ mostly apply. Section 12 lists the differences.

A complete, tested example lives in [`samples/custom-server`](../samples/custom-server). It has:
- a migration that creates a collection with owner-only rules
- a request hook and two model hooks
- a route for signed-in users
- a cron job

Contents:
1. What you need
2. Set up a project
3. Run it while you develop
4. Hooks
5. Routes and middlewares
6. Records, queries and the rest of the app
7. Migrations
8. Cron jobs
9. Rules for Native AOT
10. Build for each OS
11. Linux builds for older distros
12. Differences from PocketBase's Go framework
13. Versions

## 1. What you need

| What | Notes |
|---|---|
| .NET SDK 11 | The latest 11.0 release from https://dotnet.microsoft.com/download |
| The SmrutiBase package | `SmrutiBase.<version>.nupkg` from a SmrutiBase release |
| Native tools for the OS you build on | Only for Native AOT builds; see section 10. A JIT build needs none |

## 2. Set up a project

```
my-server/
  my-server.csproj
  nuget.config
  packages/SmrutiBase.0.3.0.nupkg
  Program.cs
  migrations/
```

**`my-server.csproj`**

```xml
<Project Sdk="Microsoft.NET.Sdk.Web">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net11.0</TargetFramework>
    <Nullable>enable</Nullable>
    <ImplicitUsings>enable</ImplicitUsings>
    <InvariantGlobalization>true</InvariantGlobalization>
    <PublishAot>true</PublishAot>
    <AssemblyName>my-server</AssemblyName>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="SmrutiBase" Version="0.3.0" />
    <!-- The Web SDK copies *.config files beside the binary; nuget.config is only for restoring. -->
    <Content Remove="nuget.config" />
  </ItemGroup>
</Project>
```

**`nuget.config`** makes the `packages/` folder the only source of the SmrutiBase package. Everything else comes from nuget.org.

```xml
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
    <add key="smrutibase" value="packages" />
  </packageSources>
  <packageSourceMapping>
    <packageSource key="nuget.org"><package pattern="*" /></packageSource>
    <packageSource key="smrutibase"><package pattern="SmrutiBase" /></packageSource>
  </packageSourceMapping>
</configuration>
```

**`Program.cs`**

```csharp
using SmrutiBase;

var app = new SmrutiApp(args);

// Your hooks, routes and cron jobs go here (sections 4, 5 and 8).

return await app.StartAsync();
```

Commit the `.nupkg` with your code, so every machine and CI run builds with the same package.

**To upgrade:**
1. Put the new `.nupkg` in `packages/` and delete the old one.
2. Change `Version` in the `.csproj`.
3. Read the release notes (section 13).

NuGet caches a package version once per machine (`~/.nuget/packages/smrutibase/<version>`), so never replace a package file with a different build that has the same version number.

## 3. Run it while you develop

```sh
dotnet run -- superuser create admin@example.com <a password>
dotnet run -- serve --http=127.0.0.1:8090
```

- Open http://127.0.0.1:8090/_/ for the admin UI. Your program has every command and flag of `smrutibase`; `dotnet run -- --help` lists them.
- Without `--dir`, the data goes to `sb_data` beside the executable. Under `dotnet run`, that is inside `bin/`, so you may prefer `--dir=sb_data` to keep it in the project folder.
- Add `sb_data/` to `.gitignore`: it holds the database and uploaded files.

## 4. Hooks

A hook is a list of handlers for one kind of event. Bind a handler, and it runs each time the event fires:

```csharp
app.OnRecordCreateRequest("memos").BindFunc(async e =>
{
    e.Record.Set("title", e.Record.GetString("title").Trim());
    await e.Next();   // go on: the next handler, then the default action (here: check and save the record, then answer)
});
```

**The rules for every handler:**
- **Call `await e.Next()` to go on.** A handler that returns without calling it stops the chain: later handlers and the default action don't run. A request hook that stops must then answer itself (`e.Json(...)`; section 5), or the client gets an empty answer.
- **Throw to fail.** A request hook can throw an API error (section 5), which becomes the answer. A model hook's exception fails the save, and the request that caused it answers with an error.
- **Tags** pick collections: `OnRecordCreate("memos", "notes")` fires only for those collections (names or ids). With no tags, it fires for every collection.

**Ids and priorities.** `BindFunc` gives the handler a generated id and priority 0. To choose them, bind a `HookHandler`:

```csharp
var id = app.OnRecordUpdate("memos").Bind(new HookHandler<RecordEvent>
{
    Id = "stampEdits",
    Priority = -10,   // lower runs earlier; equal priorities run in the order they were bound
    Func = e =>
    {
        e.Record.Set("edits+", 1);   // adds 1 to the memo's "edits" number field
        return e.Next();
    },
});
app.OnRecordUpdate("memos").Unbind(id);
```

Binding a handler with an id that is already bound replaces that handler. SmrutiBase's own handlers use PocketBase's ids (they start with `__pb`) and priorities, so your handlers run before or after them exactly as they would in PocketBase.

### Request hooks and model hooks

There are two kinds of record hooks. Choose by where the change must apply.

| | Request hooks | Model hooks |
|---|---|---|
| Examples | `OnRecordCreateRequest`, `OnRecordsListRequest`, `OnRecordAuthWithPasswordRequest` | `OnRecordCreate`, `OnRecordUpdate`, `OnRecordDelete`, `OnRecordValidate` |
| Fire for | One API route, for every client | **Every** save: the API, the admin UI, batch requests, migrations, cascade deletes, your own `SaveAsync` |
| Event | The request: `e.Auth`, `e.RequestInfoAsync()`, `e.Record`, `e.Collection`, answer helpers | The record and the app: `e.Record`, `e.App` |
| Use for | Changing what one route does, or answering differently | Values that must always hold, whoever saves |

**Rules are checked first.** A request hook runs after the route's own checks, including the collection's API rule, as in PocketBase. So a hook can't make a request pass a rule: a create rule that needs `owner = @request.auth.id` needs the client to send `owner`. The rule decides who may act; the hook changes what happens next.

**The order of one save** through `SaveAsync` (create shown; update and delete are the same):

1. `OnRecordCreate`: before the checks; change values here.
2. `OnRecordValidate`: the field checks. A failure is a 400 with one error per field.
3. `OnRecordCreateExecute`: the write itself, inside a transaction.
4. `OnRecordAfterCreateSuccess` or `OnRecordAfterCreateError`: after the transaction ends. Inside `RunInTransactionAsync`, they wait for the outer transaction.

Each `OnRecord*` hook has an `OnModel*` twin, which also fires for collections and settings. Collections have their own `OnCollection*` set.

### Other hooks

| Group | Hooks |
|---|---|
| The app | `OnBootstrap`, `OnServe` (add routes; section 5), `OnTerminate`, `OnSettingsReload` |
| Auth requests | `OnRecordAuthRequest` (every sign-in answer), `OnRecordAuthWithPasswordRequest`, `OnRecordAuthWithOAuth2Request`, `OnRecordAuthWithOTPRequest`, `OnRecordAuthRefreshRequest`, `OnRecordRequestOTPRequest`, and the email flows (`OnRecordRequestVerificationRequest`, `OnRecordConfirmPasswordResetRequest`, ...) |
| Record answers | `OnRecordEnrich`: every record in every answer (lists, views, sign-ins, `expand`, realtime). Hide fields or add data per client |
| Email | `OnMailerSend` (every email), `OnMailerRecordVerificationSend`, `OnMailerRecordPasswordResetSend`, `OnMailerRecordEmailChangeSend`, `OnMailerRecordOTPSend`, `OnMailerRecordAuthAlertSend` |
| Realtime | `OnRealtimeConnectRequest`, `OnRealtimeSubscribeRequest`, `OnRealtimeMessageSend` |
| Other requests | Collections, settings, files (`OnFileDownloadRequest`, `OnFileTokenRequest`), `OnBatchRequest`, backups (`OnBackupCreate`, `OnBackupRestore`) |

An example of `OnRecordEnrich`: only a memo's owner sees its body.

```csharp
app.OnRecordEnrich("memos").BindFunc(e =>
{
    if (e.RequestInfo.Auth?.Id != e.Record.GetString("owner")) e.Record.Hide("body");
    return e.Next();
});
```

## 5. Routes and middlewares

Add routes in `OnServe`, before `se.Next()`:

```csharp
app.OnServe().BindFunc(async se =>
{
    se.Router.Get("/api/hello/{name}", e =>
        e.Json(200, new JsonObject { ["message"] = "Hello, " + e.PathValue("name") }));

    var tools = se.Router.Group("/api/tools").Bind(Apis.RequireSuperuserAuth());
    tools.Post("/recount", async e =>
    {
        foreach (var memo in app.FindRecordsByFilter("memos", ""))
            await app.SaveAsync(memo);   // the model hooks count the words again
        await e.NoContent(204);
    });

    await se.Next();
});
```

(`JsonObject` is in `System.Text.Json.Nodes`.)

**The installer.** When `serve` starts and there is no superuser yet, the server opens the admin UI's installer page in the browser (with a 30-minute token) and prints its address, as PocketBase does. To turn that off, or to do something else, set `se.InstallerFunc` in `OnServe` before `se.Next()`: `null` turns it off, and a function of your own gets the app, the installer superuser and the server's address (`Apis.DefaultInstallerFunc` is the default).

**Paths** follow Go's `ServeMux`, as PocketBase's do:
- `{name}` matches one path segment, read with `e.PathValue("name")`.
- `{path...}` matches the rest of the path.
- `{$}` matches only the exact path.
- Literal parts are case-sensitive, and a trailing `/` matters.

`se.Router.Route("PATCH", path, action)` takes any method.

**Middlewares** run around a route, a group or every route (`se.Router.Bind(...)`):

| Middleware | What it does |
|---|---|
| `Apis.RequireAuth()` | Any signed-in record; `RequireAuth("users")` limits it to those auth collections. Others get a 401 |
| `Apis.RequireSuperuserAuth()` | Superusers only |
| `Apis.RequireSuperuserOrOwnerAuth("id")` | A superuser, or the record whose id is in the `{id}` path part |
| `Apis.RequireGuestOnly()` | Only clients that are not signed in |
| `Apis.BodyLimit(bytes)` | Caps the request body (the default is 32 MB) |
| `Apis.Gzip()` | Compresses the answer for clients that accept gzip. Leave it out where your reverse proxy compresses already |
| `Apis.SkipSuccessActivityLog()` | Leaves successful requests out of the logs |

Your own middleware is a handler that calls `e.Next()`:

```csharp
se.Router.BindFunc(e =>
{
    e.Response.Headers["X-Served-By"] = "my-server";
    return e.Next();
});
```

**Reading the request:**

| Call | Gives |
|---|---|
| `e.Auth` | The signed-in record, or `null` |
| `e.HasSuperuserAuth()` | Whether the client is a superuser |
| `await e.RequestInfoAsync()` | `Body` (JSON or form values), `Query`, `Headers`, `Auth`, `Method`, as PocketBase's `e.RequestInfo()` |
| `e.PathValue("name")` | A path part |
| `e.RealIp()` | The client's IP, honouring the trusted proxy settings |
| `e.Request`, `e.Response`, `e.HttpContext` | ASP.NET Core's objects, for anything else |

**Answering:**
- `e.Json(status, jsonNode)`
- `e.Json(status, value, MyJson.Default.MyType)` with a source-generated type (section 9)
- `e.Json(status, writer => ...)` with a `Utf8JsonWriter`
- `e.String`, `e.Html`, `e.Blob`, `e.Stream`, `e.Redirect`, `e.NoContent`

`?fields=` applies to JSON answers, as in PocketBase.

**Errors.** Throw an API error, and the client gets PocketBase's error shape:

```csharp
throw e.BadRequestError("Check the title.", new Dictionary<string, FieldError>
{
    ["title"] = new FieldError("validation_bad_word", "Mind your language."),
});
// also: e.NotFoundError(), e.ForbiddenError(), e.UnauthorizedError(), e.TooManyRequestsError(),
// e.InternalServerError(), or new ApiException(status, message)
```

Any other exception is answered as PocketBase answers an unknown error: a 400 with "Something went wrong while processing your request.", and the exception's message goes to the request log.

## 6. Records, queries and the rest of the app

**Find records.** Put values in `{:name}` placeholders, never into the filter text:

```csharp
var mine = app.FindRecordsByFilter("memos", "owner = {:owner} && title ~ {:q}",
    sort: "-created", limit: 50, parameters: new DbParams { ["owner"] = userId, ["q"] = text });
var one = app.FindFirstRecordByFilter("memos", "id = {:id}", new DbParams { ["id"] = memoId });
var byId = app.FindRecordById("memos", memoId);          // null when missing
var user = app.FindAuthRecordByEmail("users", email);
```

`FindRecordsByIds`, `FindFirstRecordByData`, `FindCollectionByNameOrId` and `FindAllCollections` work the same way. Filters are PocketBase's filter syntax. They don't apply API rules, because your code is trusted.

**Read and change values.** `Get` and `Set` run PocketBase's field getters and setters, so values look as they do in PocketBase:
- A number field gives a `double`.
- A multiple select or relation gives a list.
- `Set("tags+", "new")` appends to a list, and `Set("count-", 1)` subtracts.

The typed getters convert the way PocketBase's do: `GetString`, `GetInt`, `GetFloat`, `GetBool`, `GetDateTime`, `GetStringSlice`, `GetGeoPoint`. `GetInt` gives a C# `int`, which cuts a larger number to 32 bits: use `GetInt64` for a time in milliseconds, for example.

Auth records also have `Email()`, `SetEmail`, `SetPassword`, `ValidatePassword`, `Verified()`, `SetVerified`.

**Create, save and delete:**

```csharp
var memos = app.FindCollectionByNameOrId("memos")!;
var memo = Rec.New(memos);
memo.Set("title", "Hello");
memo.Set("owner", userId);
await app.SaveAsync(memo);   // checks the fields, fires the model hooks, writes; a ValidationException lists the bad fields
await app.DeleteAsync(memo);
```

- `SaveNoValidateAsync` skips the field checks.
- `ValidateAsync` only checks.
- Files: `memo.Set("attachment", FileUpload.FromBytes(bytes, "report.pdf"))` or `FileUpload.FromPath(path)`.

**Updates at the same time.** A save writes only the fields you set, so two handlers that change different fields of one record don't undo each other. For a counter, a stock or a list use a modifier; it is applied to the value that is stored when the save runs:

```csharp
var post = app.FindRecordById("posts", postId)!;
post.Set("likes+", 1);          // every like counts, however many arrive at once
await app.SaveAsync(post);
```

`post.Set("likes", post.GetInt("likes") + 1)` still loses likes, because the sum is made from the value you read. If a limit must hold ("the stock never goes below 0"), set it on the field (`min`) or check it in `OnRecordValidate`: both run on the stored value. `OnRecordUpdate` handlers and API rules see the record as it was read.

**Transactions.** Every read and write inside the callback joins one transaction. An exception rolls all of it back:

```csharp
await app.RunInTransactionAsync(async () =>
{
    await app.SaveAsync(order);
    await app.SaveAsync(invoice);
});
```

Don't start parallel database work (`Task.WhenAll` over saves) inside a transaction.

**Plain SQL** through dbx's syntax: `{:name}` values, `{{table}}` and `[[column]]` quoting.

```csharp
var row = await app.DB()
    .NewQuery("SELECT COUNT(*) AS n FROM {{memos}} WHERE [[owner]] = {:owner}")
    .Bind(new DbParams { ["owner"] = userId })
    .OneAsync();
```

Writes made this way skip hooks, checks and realtime events. Use records for anything clients see.

**The rest of the app:**

| Call | What it is |
|---|---|
| `app.Logger().Info("message", "key", value, ...)` | A log entry in the logs table (the admin UI's Logs page). `Debug`, `Warn`, `Error` too |
| `app.NewMailClient().SendAsync(new MailMessage { ... })` | An email through the app's mail settings (SMTP or sendmail), with Cc, Bcc, headers and attachments |
| `app.Settings()` | The live settings; change them, then `await app.SaveAsync(app.Settings())` |
| `app.Store()` | A key-value store shared by all handlers, kept in memory |
| `app.Cron()` | Scheduled jobs (section 8) |
| `app.DataDir` | The data folder |

## 7. Migrations

Define your collections, rules and seed data in migrations, not by clicking in the admin UI. That way every server (yours, a test server, production) gets the same schema.

A migration is a C# file in `migrations/`, named `<unix seconds>_<name>.cs`. It registers itself when the program loads:

```csharp
using System.Runtime.CompilerServices;
using SmrutiBase;

internal static class Migration_1765300000_create_memos
{
    [ModuleInitializer]
    internal static void Register() => Migrations.Register(async app =>
    {
        var users = app.FindCollectionByNameOrId("users")!;
        await app.SaveAsync(new Collection
        {
            Type = "base",
            Name = "memos",
            ListRule = "owner = @request.auth.id",
            ViewRule = "owner = @request.auth.id",
            CreateRule = "@request.auth.id != '' && owner = @request.auth.id",
            UpdateRule = "owner = @request.auth.id && @request.body.owner:isset = false",
            DeleteRule = "owner = @request.auth.id",
            Fields =
            [
                new Field { Name = "title", Type = "text", Required = true, Max = 200 },
                new Field { Name = "owner", Type = "relation", CollectionId = users.Id, MaxSelect = 1, Required = true },
                new Field { Name = "created", Type = "autodate", OnCreate = true },
            ],
        });
    }, async app =>
    {
        if (app.FindCollectionByNameOrId("memos") is { } memos) await app.DeleteAsync(memos);
    });
}
```

- The file name sets the order. `_migrations` in the database records each one that has run, by file name.
- `dotnet run -- migrate create add_tags --migrationsDir=migrations` writes a blank one with the current time.
- `dotnet run -- migrate collections --migrationsDir=migrations` writes one that holds every collection as it is now: a good start when you built them in the admin UI.
- `serve` applies the pending migrations before it starts listening, **all in one transaction**: if one fails, none is applied and `serve` stops with the error.
- `migrate up` applies them without serving. `migrate down [n]` reverts the last `n` (default 1, after a prompt). `migrate history-sync` forgets records of migrations that no longer exist.
- Never change a migration once it has run anywhere: add a new one.
- Inside a namespace that ends in `.Migrations`, write `SmrutiBase.Migrations.Register(...)`.

## 8. Cron jobs

```csharp
app.Cron().Add("dailyCleanup", "0 3 * * *", async () =>
{
    foreach (var old in app.FindRecordsByFilter("memos", "created < {:cutoff}",
                 parameters: new DbParams { ["cutoff"] = DateTime.UtcNow.AddDays(-30).ToString("yyyy-MM-dd HH:mm:ss.fff'Z'") }))
        await app.DeleteAsync(old);
});
```

- **Schedules** take five fields: minute, hour, day of month, month, day of week. Each field takes `*`, numbers, ranges (`1-5`), lists (`1,15`) and steps (`*/10`). The macros `@yearly`, `@annually`, `@monthly`, `@weekly`, `@daily`, `@midnight` and `@hourly` work too.
- Times are UTC unless you call `app.Cron().SetTimezone(...)`.
- Jobs run in the background from `serve` start to shutdown. A job that throws is reported on the standard error output; the scheduler keeps running.
- Adding a job with an id that exists replaces it. `Remove(id)` drops it.
- Your jobs appear beside PocketBase's own (`__pbDBOptimize__`, `__pbLogsCleanup__`, ...) in `GET /api/crons` and on the admin UI's Crons page, where a superuser can run one at once.

## 9. Rules for Native AOT

Native AOT compiles your server ahead of time, so it starts at once and uses little memory. That needs code the compiler can see:
- **Publishing must show no `IL` or `AOT` warnings.** A warning marks code that may fail at run time. Treat each one as a bug in your code or in a library.
- **No reflection-based JSON.** Use `JsonNode`/`JsonObject`, or System.Text.Json source generation:

  ```csharp
  [JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
  [JsonSerializable(typeof(Stats))]
  internal partial class MyJson : JsonSerializerContext;   // answers {"memos":3,"words":120}
  internal sealed record Stats(int Memos, int Words);

  // in a route:
  return e.Json(200, new Stats(3, 120), MyJson.Default.Stats);
  ```

- **Libraries** must support trimming and Native AOT: look for "AOT compatible" in their docs, then check the publish output.
- **HTTPS of your own server.** `yourserver serve example.com` works as in the `smrutibase` program: a certificate from Let's Encrypt, on ports 80 and 443. On Linux it needs the system's OpenSSL 3; without a domain nothing of it is loaded.
- **HTTPS calls on Linux.** SmrutiBase itself needs no OpenSSL otherwise. If your code calls HTTPS servers with `HttpClient`, .NET loads the system's OpenSSL (`libssl`) on Linux at that moment, so the server needs it installed.

## 10. Build for each OS

```sh
dotnet publish -c Release -r <runtime id> -o out/<runtime id>
```

| Runtime id | Runs on | Build it on | Native tools to install |
|---|---|---|---|
| `linux-x64`, `linux-arm64` | Linux with glibc | Linux of that CPU, ideally in AlmaLinux 8 (section 11) | `clang` and zlib's dev package (`apt-get install clang zlib1g-dev`, or `dnf install clang zlib-devel`) |
| `linux-musl-x64`, `linux-musl-arm64` | Alpine and other musl distros | Alpine, or the `mcr.microsoft.com/dotnet/sdk:11.0-alpine-aot` image | Included in that image |
| `win-x64`, `win-arm64` | Windows | Windows | Visual Studio or its Build Tools, with "Desktop development with C++" |
| `osx-arm64`, `osx-x64` | macOS | macOS | Xcode's command-line tools (`xcode-select --install`) |

- Native AOT builds for the OS it runs on: build each OS on that OS, or in CI (below).
- The package adds what an OS needs, such as a linker flag for `osx-x64`.
- x64 builds need a CPU from 2008 (Intel) or 2011 (AMD) or later (x86-64-v2), as `smrutibase` does.

**What comes out:**
- The executable, which contains the admin UI.
- SQLite, beside it or linked in:
  - **Windows:** one file when the package carries a static SQLite for that runtime id (`buildTransitive/native/<runtime id>/e_sqlite3.lib`, SQLite 3.53, which is faster on Windows than 3.54 and later). Otherwise `e_sqlite3.dll` sits beside the `.exe`: ship both. The sample's `custom-server.exe` is 21.2 MB with the DLL beside it.
  - **macOS:** `libe_sqlite3.dylib` beside the binary. Ship both.
  - **Linux:** one file when the package carries a static SQLite for that runtime id. A `.nupkg` is a zip, so look for `buildTransitive/native/<runtime id>/libe_sqlite3.a` inside it. Otherwise `libe_sqlite3.so` sits beside the binary, and that file needs glibc 2.33 or newer. `-p:SmrutiBaseStaticSqlite=false` keeps the separate library even when the package has the static one.

**A JIT build** needs no native tools and builds for any OS from any OS:

```sh
dotnet publish -c Release -r linux-x64 -p:PublishAot=false --self-contained -o out/linux-x64
```

- It is a folder, not one file: about 340 files and 116 MB for the sample on win-x64.
- It starts more slowly and uses more memory. SmrutiBase's speed and memory figures are for Native AOT builds; JIT builds are not measured.
- On Linux it uses the separate SQLite library, so it needs glibc 2.33 or newer.

**GitHub Actions.** [`samples/custom-server/.github/workflows/build.yml`](../samples/custom-server/.github/workflows/build.yml) builds `linux-x64`, `linux-arm64` (in AlmaLinux 8), `win-x64` and `osx-arm64` on GitHub's runners, and keeps each build as a run artifact for 3 days. To use it:
1. Copy the `.github` folder to the root of your repository.
2. Keep your project at the root, and the package committed in `packages/`.

It runs on version tags (`v1.2.3`) and by hand, because macOS minutes are costly on private repositories:
- GitHub counts Linux minutes 1x, Windows 2x and macOS 10x.
- One run counts about 34 minutes: an estimate from SmrutiBase's own runner times.
- Public repositories run free.

## 11. Linux builds for older distros

A Linux binary needs the glibc version it was built with, or newer. Build inside AlmaLinux 8 (glibc 2.28), and it runs on Ubuntu 20.04, Debian 11, RHEL 8 and everything newer. SmrutiBase's own Linux releases are built this way:

```sh
docker run --rm -v "$PWD:/src" -w /src almalinux:8 bash -euo pipefail -c '
  dnf -y -q install clang lld binutils zlib-devel libicu tar gzip findutils which
  curl -sSL https://dot.net/v1/dotnet-install.sh -o /tmp/dotnet-install.sh
  bash /tmp/dotnet-install.sh --channel 11.0 --install-dir /opt/dotnet
  /opt/dotnet/dotnet publish -c Release -r linux-x64 -p:LinkerFlavor=lld -o out/linux-x64
'
```

- On an ARM64 machine, use `-r linux-arm64`.
- To be one file that runs on glibc 2.28, the build also needs the package's static SQLite for that runtime id (section 10). Without it, the separate `libe_sqlite3.so` still needs glibc 2.33.
- SmrutiBase's own CI builds the sample this way. It then runs it on Ubuntu 20.04, Debian 11 and AlmaLinux 8.

For musl (Alpine), build in the Alpine SDK image:

```sh
docker run --rm -v "$PWD:/src" -w /src mcr.microsoft.com/dotnet/sdk:11.0-alpine-aot \
  dotnet publish -c Release -r linux-musl-x64 -o out/linux-musl-x64
```

## 12. Differences from PocketBase's Go framework

| PocketBase (Go) | SmrutiBase (C#) |
|---|---|
| `core.Record`, `core.Collection` | `Rec`, `Collection` |
| `e.Next()` returns an error | `e.Next()` returns a `Task`: `await` it; fail by throwing |
| `return e.BadRequestError(...)` | `throw e.BadRequestError(...)` |
| `app.Save(record)` | `await app.SaveAsync(record)` |
| `app.RunInTransaction(func(txApp) ...)` | `await app.RunInTransactionAsync(async () => ...)`: the transaction follows the async flow, so keep using `app` |
| `dbx.Params{...}` | `new DbParams { ... }` |
| Go migrations registered in `init()` | C# migrations registered from a `[ModuleInitializer]` |
| `migrate collections` | The same: a C# migration with a snapshot of every collection |
| `Automigrate: true` | JavaScript migrations only: the prebuilt `smrutibase` program writes one for every collection change (`--automigrate`, on by default) |
| `e.Extra`, `record.IgnoreUnchangedFields(true)` | The same |
| `app.Save(record)` writes every column, so updates at the same time overwrite each other | A save writes the fields that were set, and applies modifiers (`likes+`) to the stored value (section 6) |
| JavaScript hooks (`pb_hooks`) and JS migrations | In the prebuilt `smrutibase` program, not in a program on this package: `pb_hooks` folders (`--hooksDir`) and `pb_migrations`-style files (`--migrationsDir`) with PocketBase's JS API: `$app` (with its cron scheduler and realtime clients), records, collections, settings, the request and its answers, `$security`, `$app.db()` and `$dbx`, `$mails`, `$http`, `$filesystem`, `$os` (with `$os.cmd`), `$filepath`, `$template`, the forms, `Buffer` and console commands (`$app.rootCmd.addCommand(new Command({...}))`). A few rare methods throw "... is not supported by SmrutiBase yet" ([RESULTS §8](RESULTS.md#8-what-pocketbase-has-that-smrutibase-doesnt-yet) lists them) |
| Built-in HTTPS (`serve yourdomain.com`) | The same (section 9); nginx or Caddy in front works too |

## 13. Versions

The library is at version 0.x. Until 1.0, a minor version may change the public API, and the release notes list every change. Only public types and members are supported. The package's own files, everything `internal`, may change in any release.

Questions, or something PocketBase's Go API has that you miss here? [Open an issue](https://github.com/TejpallPathak/smrutibase/issues).
