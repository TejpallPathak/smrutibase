
using SmrutiBase.Acme;

namespace SmrutiBase;

internal sealed class AppState
{
    /// <summary>The application whose hooks every save and delete fires.</summary>
    public required SmrutiApp App { get; init; }
    public required string DataDir { get; init; }
    public required Db Data { get; init; }
    public required Db Aux { get; init; }
    public required CollectionStore Collections { get; init; }
    public required RecordStore Records { get; init; }
    public required FileStorage Files { get; init; }
    public required SettingsStore Settings { get; init; }
    public required ActivityLog Logs { get; init; }
    public Realtime Realtime { get; set; } = null!;
    public BackupService Backups { get; set; } = null!;
    public AdminUi Admin { get; } = new();

    /// <summary>Opens the data folder for <paramref name="app"/> (PocketBase's Bootstrap).</summary>
    public static AppState Open(string dataDir, SmrutiApp app)
    {
        Directory.CreateDirectory(dataDir);
        // Dev mode prints every statement on the main database, from the first one on.
        var data = new Db(Path.Combine(dataDir, "data.db"), app.QueryTimeout, printSql: app.IsDev());
        try
        {
            using var r = data.Read();
            PocketBaseData.RefuseOld(r.Connection);
        }
        catch (OldPocketBaseException)
        {
            data.Dispose();
            throw;
        }
        var aux = new Db(Path.Combine(dataDir, "auxiliary.db"), app.QueryTimeout);
        var collections = new CollectionStore(data);
        // PocketBase's init migration creates _params first, then _collections
        SystemTables.EnsureParams(data);
        collections.Initialize();
        var settings = new SettingsStore(data, app.EncryptionEnv);
        var state = new AppState
        {
            App = app, DataDir = dataDir, Data = data, Aux = aux, Collections = collections,
            Records = new RecordStore(data),
            Files = new FileStorage(Path.Combine(dataDir, "storage"), settings),
            Settings = settings,
            Logs = new ActivityLog(aux, settings) { PrintToConsole = app.IsDev() },
        };
        state.Realtime = new Realtime(state);
        state.Backups = new BackupService(state);
        state.Files.Logs = state.Logs;
        app.Attach(state);
        // PocketBase's initLogger adds the logs clean-up job once the logs are open.
        app.AddLogsCleanupJob();
        // PocketBase's bootstrap: the system migrations (the built-in collections, saved through the app's model layer),
        // then the settings (stored on first start, then loaded through OnSettingsReload).
        collections.EnsureSystemCollectionsAsync(app).GetAwaiter().GetResult();
        app.ReloadSettingsAsync().GetAwaiter().GetResult();
        return state;
    }
}

/// <summary>
/// What the serve command starts: <paramref name="Http"/> is the listen address as <c>serve --http</c> takes it (Go's
/// net.Listen forms, such as "127.0.0.1:8090", ":8090" or "localhost:8090"), <paramref name="Origins"/> the CORS origins
/// (<c>--origins</c>; null or empty for every origin). With <paramref name="Https"/> the app is served there, for
/// <paramref name="Domains"/> (<paramref name="FirstDomain"/> as it was typed), and <paramref name="Http"/> only redirects to it.
/// </summary>
internal sealed record ServeOptions(string Http, string DataDir, string PublicDir, bool IndexFallback = true, IReadOnlyList<string>? Origins = null,
    string Https = "", IReadOnlyList<string>? Domains = null, string FirstDomain = "")
{
    /// <summary>The address the app itself listens on (PocketBase's mainAddr).</summary>
    public string Main => Https.Length > 0 ? Https : Http;

    /// <summary>What the start banner and the installer's link begin with.</summary>
    public string BaseUrl => Https.Length > 0 ? "https://" + FirstDomain : SmrutiApp.ServeBaseUrl(Http);
}

internal static class AppHost
{
    /// <summary>
    /// The limits of Go's server with PocketBase's settings, instead of Kestrel's own, which are far lower: a filter with 900
    /// letters of a script such as Devanagari takes more than 8 KB, and a phone that loses its network for some seconds goes on with its upload.
    /// </summary>
    internal static void LikeGo(Microsoft.AspNetCore.Server.Kestrel.Core.KestrelServerOptions k)
    {
        k.AddServerHeader = false;
        const int most = (1 << 20) + 4096; // http.DefaultMaxHeaderBytes and what Go's reader allows on top, for the address and the headers
        k.Limits.MaxRequestBufferSize = most;
        k.Limits.MaxRequestLineSize = most;
        k.Limits.MaxRequestHeadersTotalSize = most;
        k.Limits.MaxRequestHeaderCount = 500; // Go's own limit
        k.Limits.RequestHeadersTimeout = TimeSpan.FromMinutes(1); // PocketBase's ReadHeaderTimeout
        k.Limits.KeepAliveTimeout = TimeSpan.FromMinutes(5); // its ReadTimeout, which Go takes for idle connections too
        // A body has 5 minutes, as PocketBase's ReadTimeout gives it. PocketBase then ends the request; here one that still
        // brings Kestrel's 240 bytes a second goes on.
        k.Limits.MinRequestBodyDataRate = new(240, TimeSpan.FromMinutes(5));
        // Go takes any bytes in a header (a browser sends "é" as one byte, which isn't UTF-8) and the host of a whole address.
        k.RequestHeaderEncodingSelector = static _ => s_anyBytes;
        k.AllowHostHeaderOverride = true;
    }

    private static readonly System.Text.UTF8Encoding s_anyBytes = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);

    /// <summary>
    /// PocketBase's apis.Serve: builds the router with the default middlewares and the API routes, fires
    /// <see cref="SmrutiApp.OnServe"/>, and in its last step maps the routes and starts listening.
    /// </summary>
    public static async Task<(WebApplication App, HttpsFront? Https)> StartAsync(ServeOptions o, AppState s)
    {
        var listen = GoNet.ResolveListen(o.Main);
        // PocketBase adds "www." to each host name and leads it to the name without it, unless it was typed too. An address
        // such as 127.0.0.1 is left out: nobody comes to www.127.0.0.1, and every request would pay for the question.
        var typed = o.Domains ?? [GoNet.SplitHostPort(o.Main).Host];
        var www = typed.Where(d => d.Length > 0 && !d.StartsWith("www.", StringComparison.Ordinal) && !System.Net.IPAddress.TryParse(d, out _))
            .Select(d => "www." + d).Except(typed).ToArray();
        var https = o.Https.Length > 0 ? new HttpsFront(s.App, o.Http, typed, typed.Concat(www)) : null;
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        if (https is not null) builder.WebHost.UseKestrelHttpsConfiguration();
        builder.WebHost.ConfigureKestrel(k =>
        {
            LikeGo(k);
            // Go sends a header's letters as UTF-8, a redirect to /é for example; .NET refuses them. Not for the headers that
            // every answer has: their values never have any, and this way they stay as fast.
            k.ResponseHeaderEncodingSelector = static name => name is "Content-Type" or "Content-Length" or "Date" or "Vary" or "X-Content-Type-Options" or "X-Frame-Options" or "X-XSS-Protection" or "Cross-Origin-Opener-Policy" ? null : System.Text.Encoding.UTF8;
            // The pbBodyLimit middleware sets each request's limit (32 MB by default, more for record files, none for
            // backup uploads), so a route that unbinds it has none, as in PocketBase.
            k.Limits.MaxRequestBodySize = null;
            var use = https is null ? (Action<Microsoft.AspNetCore.Server.Kestrel.Core.ListenOptions>)(_ => { }) : https.Use;
            if (listen.Any) k.ListenAnyIP(listen.Port, use);
            else k.Listen(listen.Ip!, listen.Port, use);
        });
        // The process's signals belong to SmrutiApp (PocketBase's Execute): OnTerminate stops the server, not the host.
        builder.Services.AddSingleton<Microsoft.Extensions.Hosting.IHostLifetime, AppLifetime>();

        var app = builder.Build();
        app.Use(GoRequestPath.Handle);
        app.UseRouting(); // after it: the routes see the path as Go reads it

        var router = NewRouter(s, o.Origins);
        if (www.Length > 0) router.Bind(HttpsFront.WwwRedirect(www));

        // PocketBase's serve command: the public files route, bound as late as possible so a handler can replace it.
        s.App.OnServe().Bind(new HookHandler<ServeEvent>
        {
            Priority = 999,
            Func = e =>
            {
                if (!e.Router.HasRoute("GET", "/{path...}")) e.Router.Get("/{path...}", Apis.Static(o.PublicDir, o.IndexFallback));
                return e.Next();
            },
        });

        // PocketBase's serve command: stop the server first when the app terminates (open realtime connections end at
        // once, as its base context is cancelled, then up to 1 s for the other requests).
        s.App.OnTerminate().Bind(new HookHandler<TerminateEvent>
        {
            Id = "pbGracefulShutdown",
            Priority = -9999,
            Func = async te =>
            {
                // A restart keeps the serve command waiting up to 3 seconds, so execve replaces the process first.
                if (te.IsRestart) s.App.StoppingForRestart = true;
                s.Realtime.DisconnectAll();
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                try { await app.StopAsync(cts.Token); }
                catch (OperationCanceledException) { /* the requests still running were aborted */ }
                if (https is not null) await https.StopAsync(cts.Token);
                await te.Next();
            },
        });

        var listening = false;
        await s.App.ServeHook.Trigger(new ServeEvent { App = s.App, Router = router, Server = app, StartBannerFunc = s.App.PrintStartBanner }, async e =>
        {
            e.Router.Build(app, s.App);
            try { await app.StartAsync(); }
            catch (IOException ex) { throw new SmrutiApp.CommandException(GoNet.BindError(listen, ex) + (https is null ? "" : HttpsFront.PortHint(listen.Port))); }
            listening = true;
            s.App.StartBanner = e.StartBannerFunc;
            // PocketBase's loadInstaller, in the background: the first superuser through the browser when there is none.
            if (e.InstallerFunc is { } installerFunc)
            {
                var installerApp = e.App;
                var baseUrl = o.BaseUrl;
                Routine.FireAndForget(async () =>
                {
                    try { await Apis.LoadInstallerAsync(installerApp, baseUrl, installerFunc); }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        installerApp.Logger().Warn("Failed to initialize installer", "error", ex.Message);
                    }
                });
            }
        });
        if (!listening) throw new InvalidOperationException("The OnServe listener was not initialized. Did you forget to call the ServeEvent.Next() method?");
        return (app, https);
    }

    internal sealed class AppLifetime : Microsoft.Extensions.Hosting.IHostLifetime
    {
        public Task WaitForStartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    /// <summary>PocketBase's apis.NewRouter plus the CORS and admin UI routes its Serve adds.</summary>
    private static Router NewRouter(AppState s, IReadOnlyList<string>? origins)
    {
        var router = new Router();
        Apis.BindDefaults(router);

        var api = router.Group("/api");
        SettingsApi.Map(api, s);
        CollectionsApi.Map(api, s);
        RecordsApi.Map(api, s);
        OAuth2Api.Map(api, s);
        var logs = api.Group("/logs").Bind(Apis.RequireSuperuserAuth(), Apis.SkipSuccessActivityLog());
        logs.Get("", e => s.Logs.WriteListAsync(e.HttpContext));
        logs.Delete("", e => s.Logs.TruncateAsync(e));
        logs.Get("/stats", e => s.Logs.WriteStatsAsync(e.HttpContext));
        logs.Get("/{id}", e => s.Logs.WriteOneAsync(e.HttpContext, e.PathValue("id")));
        BackupsApi.Map(api, s);
        CronsApi.Map(api, s);
        SqlApi.Map(api, s);
        var files = api.Group("/files");
        files.Post("/token", e => BackupsApi.FileToken(e, s)).Bind(Apis.RequireAuth());
        files.Get("/{collection}/{recordId}/{filename}",
            e => s.Files.ServeAsync(e, s, e.PathValue("collection"), e.PathValue("recordId"), e.PathValue("filename")))
            .Bind(Apis.CollectionPathRateLimit("", "file"));
        BatchApi.Map(api, s);
        var realtime = api.Group("/realtime");
        realtime.Get("", e => s.Realtime.ConnectAsync(e)).Bind(Apis.SkipSuccessActivityLog());
        realtime.Post("", e => s.Realtime.SubscribeAsync(e));
        api.Group("/health").Get("", e => Health(e, s));

        router.Bind(Apis.Cors(origins));
        router.Get("/_/{path...}", e =>
        {
            e.Set(Apis.SkipSuccessActivityLogKey, true);
            return s.Admin.ServeAsync(e.HttpContext, e.PathValue("path"), cache: !s.App.IsDev());
        });
        return router;
    }

    private static readonly string[] ProxyHeaders = ["CF-Connecting-IP", "Fly-Client-IP", "X-Forwarded-For"];

    // PocketBase's healthCheck: a superuser also sees whether a backup can start, the client's IP, and the header of a
    // proxy that seems to be in front of the server.
    private static Task Health(RequestEvent e, AppState s) => Respond.Json(e.HttpContext, 200, w =>
    {
        w.WriteStartObject();
        w.WriteString("message", "API is healthy.");
        w.WriteNumber("code", 200);
        w.WriteStartObject("data");
        if (e.HasSuperuserAuth())
        {
            w.WriteBoolean("canBackup", !s.App.Store().Has(BackupService.ActiveBackupKey));
            w.WriteString("possibleProxyHeader", s.Settings.Current.TrustedProxy.Headers.Concat(ProxyHeaders)
                .FirstOrDefault(h => e.Request.Headers.TryGetValue(h, out var v) && !string.IsNullOrEmpty(v.Count > 0 ? v[0] : null)) ?? "");
            w.WriteString("realIP", e.RealIp());
        }
        w.WriteEndObject();
        w.WriteEndObject();
    });
}
