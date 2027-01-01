using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Primitives;
using SmrutiBase.OAuth2;

namespace SmrutiBase;

/// <summary>
/// POST /api/collections/{collection}/auth-with-oauth2, ported from PocketBase's recordAuthWithOAuth2 and
/// oauth2Submit: the form's checks, the code exchange and the provider's user, then (in one transaction) the linked
/// record, a record found by the logged-in user or by e-mail, or a new record created through an internal create
/// request (so createRule applies, with @request.context = "oauth2"), and finally the link in _externalAuths.
/// </summary>
internal static partial class RecordsApi
{
    // PocketBase's auth-with-oauth2 form (recordOAuth2LoginForm), as BindBody decodes a body into it.
    private static readonly GoShape OAuth2LoginForm = GoShape.Struct("apis.recordOAuth2LoginForm",
        ("createData", GoShape.MapAny), ("provider", GoShape.String), ("code", GoShape.String), ("codeVerifier", GoShape.String),
        ("redirectURL", GoShape.String), ("redirectUrl", GoShape.String));

    private static async Task AuthWithOAuth2(RequestEvent e, AppState s, string name)
    {
        var ctx = e.HttpContext;
        var c = AuthCollection(s, name);
        if (!c.Auth.OAuth2Enabled) throw ApiException.Forbidden("The collection is not configured to allow OAuth2 authentication.");
        var auth = Req.Auth(ctx);
        var fallback = auth is not null && auth.Collection.Id == c.Id ? auth.Record : null;
        ctx.Items[Req.ContextKey] = "oauth2";

        using var payload = await BindFormAsync(ctx, OAuth2LoginForm, wrapApiErrors: true);
        JsonElement createData = default;
        if (payload.Struct("createData", null, out var createDataFromForm) is { } cd)
        {
            // Go's form binding can't fill a map field from a plain form value.
            if (createDataFromForm) throw LoadFailed(LoadError, new BodyLoadException("unknown value type map"));
            createData = cd;
        }
        var providerName = payload.String("provider");
        var code = payload.String("code");
        var codeVerifier = payload.String("codeVerifier");
        var redirectUrl = payload.String("redirectURL");
        var legacyRedirectUrl = payload.String("redirectUrl");
        if (legacyRedirectUrl.Length > 0 && redirectUrl.Length == 0)
        {
            s.Logs.AddApp(4, "[recordAuthWithOAuth2] redirectUrl body param is deprecated and will be removed in the future. Please replace it with redirectURL.");
            redirectUrl = legacyRedirectUrl;
        }

        var config = c.Auth.Providers.FirstOrDefault(p => p.Name == providerName);
        var errors = new Dictionary<string, FieldError>();
        if (code.Length == 0) errors["code"] = AuthOptions.Required;
        if (providerName.Length == 0) errors["provider"] = AuthOptions.Required;
        else if (providerName.EnumerateRunes().Count() > 100)
            errors["provider"] = new FieldError("validation_length_too_long", "The length must be no more than 100.", [new("max", 100), new("min", 0)]);
        else if (config is null)
            errors["provider"] = new FieldError("validation_invalid_provider", $"Provider with name {providerName} is missing or is not enabled.", [new("name", providerName)]);
        if (errors.Count > 0) throw new ApiException(400, LoadError, errors);

        var provider = Provider.Init(config!) ?? throw new ApiException(500, "Failed to init provider " + providerName);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);
        cts.CancelAfter(TimeSpan.FromSeconds(30));
        provider.RedirectUrl = redirectUrl;
        provider.Context = GoContext.Background.WithTimeout(30);

        OAuth2Token token;
        try { token = await OAuth2Client.ExchangeAsync(provider, code, provider.Pkce ? codeVerifier : null, cts.Token); }
        catch (OAuth2Exception ex) { throw Logged(s, ApiException.BadRequest("Failed to fetch OAuth2 token."), ex); }
        AuthUser user;
        try { user = await provider.FetchAuthUserAsync(token, cts.Token); }
        catch (Exception ex) when (ex is OAuth2Exception or GoJsonException) { throw Logged(s, ApiException.BadRequest("Failed to fetch OAuth2 user."), ex); }

        if (providerName == "apple" && user.Name.Length == 0 && OAuth2Api.TakeAppleName(code) is { } appleName) user.Name = appleName;

        var linkCollection = s.Collections.Get(AuthRecords.ExternalAuthsId);
        var q = new SqlQuery();
        q.Wheres.Add(Sql.Col(linkCollection.Name, "collectionRef") + " = " + q.P.Add(c.Id));
        q.Wheres.Add(Sql.Col(linkCollection.Name, "provider") + " = " + q.P.Add(providerName));
        q.Wheres.Add(Sql.Col(linkCollection.Name, "providerId") + " = " + q.P.Add(user.Id));
        var link = s.Records.Query(linkCollection, q, 1, 0).FirstOrDefault();

        Rec? rec = null;
        if (link is not null) rec = s.Records.FindById(c, link.RawGet("recordRef") as string ?? "") ?? throw ApiException.NotFound();
        else if (fallback is not null) rec = fallback;
        else if (user.Email.Length > 0) rec = FindByEmail(s, c, user.Email);

        var oauth2Event = new RecordAuthWithOAuth2RequestEvent(e, c, providerName, new OAuth2User(user), rec, createData, provider);
        await s.App.RecordAuthWithOAuth2RequestHook.Trigger(oauth2Event, async oe =>
        {
            var oauth2User = oe.OAuth2User.Inner;
            try
            {
                oe.Record = await s.Data.TransactionAsync(() =>
                    OAuth2Submit(ctx, s, oe.Collection, oe.Record, link, oe.ProviderName, oauth2User, oe.CreateDataJson.Element));
            }
            catch (OAuth2Exception ex) { throw Logged(s, ApiException.BadRequest("Failed to authenticate."), ex); }
            // hooks that ran when the transaction ended threw errors of their own
            catch (AggregateException ex) { throw ApiException.From(ex, "Failed to authenticate.") ?? Logged(s, ApiException.BadRequest("Failed to authenticate."), ex); }

            var r = oe.Record;
            var meta = global::SmrutiBase.Json.WriteBytes(w => oauth2User.WriteMeta(w, oe.IsNewRecord));
            await AuthResponse(e, s, r, Jwt.CreateAuth(r.Collection, r), "oauth2", meta);
        });
    }

    /// <summary>The error behind a 400 goes to the log, as PocketBase's error details do.</summary>
    private static ApiException Logged(AppState s, ApiException api, Exception cause)
    {
        if (Environment.GetEnvironmentVariable("SB_DEBUG_OAUTH2") == "1") Console.Error.WriteLine($"[oauth2] {api.Message} {cause.Message}");
        return api;
    }

    private static async Task<Rec> OAuth2Submit(HttpContext ctx, AppState s, Collection c, Rec? rec, Rec? link, string providerName, AuthUser user, JsonElement createData)
    {
        const string Failed = "Failed to authenticate.";
        var auth = Req.Auth(ctx);
        var o = c.Auth;
        if (rec is null)
        {
            if (c.IsSuperusers) throw new OAuth2Exception("superusers are not allowed to sign-up with OAuth2");
            var body = new Dictionary<string, object?>(StringComparer.Ordinal);
            if (createData.ValueKind == JsonValueKind.Object)
                foreach (var p in createData.EnumerateObject()) body[p.Name] = p.Value;
            if (!(body.TryGetValue("email", out var givenEmail) && givenEmail is JsonElement { ValueKind: JsonValueKind.String } ge && ge.GetString()!.Length > 0))
                body["email"] = user.Email;
            if (o.MappedId.Length > 0 && !body.ContainsKey(o.MappedId)) body[o.MappedId] = user.Id;
            if (o.MappedName.Length > 0 && !body.ContainsKey(o.MappedName)) body[o.MappedName] = user.Name;
            if (o.MappedUsername.Length > 0 && !body.ContainsKey(o.MappedUsername) && CanAssignUsername(s, c, user.Username))
                body[o.MappedUsername] = user.Username;
            Dictionary<string, List<IFormFile>>? files = null;
            if (o.MappedAvatarUrl.Length > 0 && !body.ContainsKey(o.MappedAvatarUrl) && user.AvatarUrl.Length > 0)
            {
                if (c.GetField(o.MappedAvatarUrl) is { Type: "file" })
                {
                    try { files = new() { [o.MappedAvatarUrl] = [await OAuth2Api.SafeDownloadAsync(user.AvatarUrl)] }; }
                    catch (Exception ex) when (ex is not OutOfMemoryException) // whatever a provider gives as an avatar, the sign-in goes on without it
                    {
                        s.Logs.AddApp(4, "Failed to retrieve OAuth2 avatar", ("error", ex.Message));
                    }
                }
                else body[o.MappedAvatarUrl] = user.AvatarUrl;
            }
            rec = await CreateForOAuth2(ctx, s, c, body, files);
            if (rec.RawGet("email") as string == user.Email && rec.RawGet("verified") is not (1L or true))
            {
                var updated = rec.Clone();
                updated.RawSet("verified", 1L);
                rec = await SaveForOAuth2(s, updated, Failed);
            }
        }
        else
        {
            var updated = rec.Clone();
            var needUpdate = false;
            var verified = rec.RawGet("verified") is 1L or true;
            var isLoggedAuthRecord = auth is not null && auth.Id == rec.Id && auth.Collection.Id == c.Id;
            if (!isLoggedAuthRecord && !verified)
            {
                // SetRandomPassword: makes pre-hijacking an unverified account useless
                needUpdate = true;
                updated.SetPassword("password", Ids.NewSecret(30));
                updated.RawSet("tokenKey", Ids.NewSecret());
            }
            if (!verified)
            {
                foreach (var existing in ExternalAuthsOf(s, rec))
                {
                    try { await s.App.DeleteAsync(existing); }
                    catch (Exception ex) { throw RecordsApi.SaveError(Failed, ex); }
                }
                link = null;
            }
            var email = updated.RawGet("email") as string ?? "";
            if (email.Length == 0 && user.Email.Length > 0)
            {
                needUpdate = true;
                updated.RawSet("email", user.Email);
                email = user.Email;
            }
            if (!verified && (email.Length == 0 || email == user.Email))
            {
                needUpdate = true;
                updated.RawSet("verified", 1L);
            }
            if (needUpdate) rec = await SaveForOAuth2(s, updated, Failed);
        }

        if (link is null)
        {
            var linkCollection = s.Collections.Get(AuthRecords.ExternalAuthsId);
            var newLink = Rec.New(linkCollection);
            newLink.RawSet("id", Ids.NewId());
            newLink.RawSet("collectionRef", c.Id);
            newLink.RawSet("recordRef", rec.Id);
            newLink.RawSet("provider", providerName);
            newLink.RawSet("providerId", user.Id);
            await SaveForOAuth2(s, newLink, Failed);
        }
        return rec;
    }

    private static List<Rec> ExternalAuthsOf(AppState s, Rec owner)
    {
        var c = s.Collections.Get(AuthRecords.ExternalAuthsId);
        var q = new SqlQuery();
        q.Wheres.Add(Sql.Col(c.Name, "collectionRef") + " = " + q.P.Add(owner.Collection.Id));
        q.Wheres.Add(Sql.Col(c.Name, "recordRef") + " = " + q.P.Add(owner.Id));
        return s.Records.Query(c, q, 10000, 0);
    }

    /// <summary>txApp.Save inside the OAuth2 transaction; a failure is the flow's 400 (PocketBase's firstApiError).</summary>
    private static async Task<Rec> SaveForOAuth2(AppState s, Rec rec, string errorMessage)
    {
        try { await s.App.SaveAsync(rec); }
        catch (Exception ex) { throw RecordsApi.SaveError(errorMessage, ex); }
        return rec;
    }

    /// <summary>
    /// PocketBase's oldCanAssignUsername: the mapped field must exist, a text field must accept the value (length and
    /// pattern), and no record may hold it already under the field's UNIQUE index (case-insensitive with NOCASE).
    /// </summary>
    private static bool CanAssignUsername(AppState s, Collection c, string username)
    {
        if (c.GetField(c.Auth.MappedUsername) is not { } field) return false;
        if (field.Type == "text")
        {
            if (field.Required && username.Length == 0) return false;
            if (username.Length > 0)
            {
                var length = username.EnumerateRunes().Count();
                if (field.Min is double min && min > 0 && length < min) return false;
                var max = field.Max is double m && m > 0 ? m : 5000;
                if (length > max) return false;
                if (field.Pattern.Length > 0 && !GoRegexp.GoRegex.MatchString(field.Pattern, username)) return false;
            }
        }
        if (IndexDef.FindSingleColumnUnique(c.Indexes, field.Name) is { } index)
        {
            var nocase = index.Columns[0].Collate.Equals("nocase", StringComparison.OrdinalIgnoreCase);
            if (s.Records.FindByField(c, field.Name, username, nocase) is not null) return false;
        }
        return true;
    }

    /// <summary>
    /// sendOAuth2RecordCreateRequest: an internal POST /api/collections/{name}/records with the same auth, headers
    /// and address, and @request.context = "oauth2"; its errors are returned as they are.
    /// </summary>
    private static async Task<Rec> CreateForOAuth2(HttpContext ctx, AppState s, Collection c, Dictionary<string, object?> body, Dictionary<string, List<IFormFile>>? files)
    {
        // recordCreate: an OAuth2 sign-up without a password gets a random one (seen by the rules as @request.body.password).
        if (!body.ContainsKey("password"))
        {
            var password = Ids.NewSecret(30);
            body["password"] = password;
            body["passwordConfirm"] = password;
        }
        var json = Json.WriteBytes(w =>
        {
            w.WriteStartObject();
            foreach (var (key, value) in body)
            {
                w.WritePropertyName(key);
                if (value is JsonElement e) e.WriteTo(w);
                else w.WriteStringValue(value as string ?? "");
            }
            w.WriteEndObject();
        });
        using var doc = Json.Parse(json);
        using var payload = Payload.From(doc.RootElement, files);
        var sub = new DefaultHttpContext();
        var r = sub.Request;
        r.Method = "POST";
        r.Scheme = ctx.Request.Scheme;
        r.Host = ctx.Request.Host;
        r.Path = PathString.FromUriComponent("/api/collections/" + Uri.EscapeDataString(c.Name) + "/records");
        foreach (var (key, value) in ctx.Request.Headers) r.Headers[key] = value;
        sub.Connection.RemoteIpAddress = ctx.Connection.RemoteIpAddress;
        sub.Connection.RemotePort = ctx.Connection.RemotePort;
        sub.Items[Req.AuthKey] = Req.Auth(ctx);
        sub.Items[Req.ContextKey] = "oauth2";
        sub.RequestAborted = ctx.RequestAborted;
        sub.Response.Body = new MemoryStream();
        // Through the records API, so OnRecordCreateRequest fires; inside the sign-in's transaction, the answer is
        // written at once (PocketBase's recordCreate(false, ...)).
        await Create(new RequestEvent(s.App, sub), s, c.Name, payload, writeAfterTx: false);
        var responseBody = ((MemoryStream)sub.Response.Body).ToArray();
        string id = "";
        try
        {
            using var created = Json.Parse(responseBody);
            id = created.RootElement.TryGetProperty("id", out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
        }
        catch (JsonException) { }
        if (sub.Response.StatusCode != 200 || id.Length == 0 || s.Records.FindById(c, id) is not { } rec)
            throw new OAuth2Exception("failed to create OAuth2 auth record");
        return rec;
    }
}

/// <summary>
/// The OAuth2 redirect, as PocketBase does it: the provider sends the browser to /api/oauth2-redirect, which
/// passes the code to the SDK's realtime client (topic "@oauth2", the state is the client id) and answers with a
/// small HTML page. When the browser's IP differs from the IP that opened the realtime connection, or that connection
/// came from a page of another site, the page asks for a confirmation first (POST /api/oauth2-redirect/confirm with a one-time key). Also: the providers listed by
/// GET /auth-methods, the Apple name hand-over and the avatar download.
/// </summary>
internal static class OAuth2Api
{
    internal const string Topic = "@oauth2";

    /// <summary>The realtime client's store key that says a sign-in has to be confirmed (see Realtime's subscribe).</summary>
    internal const string ConfirmKey = "@oauth2RequireConfirmation";

    private sealed record RedirectData(string State, string Code, string Error, string AppleUser);

    internal static void Map(RouterGroup api, AppState s)
    {
        // The success log is skipped: the URL can hold sensitive data.
        api.Get("/oauth2-redirect", e => Redirect(e.HttpContext, s)).Bind(Apis.SkipSuccessActivityLog());
        api.Post("/oauth2-redirect", e => Redirect(e.HttpContext, s)).Bind(Apis.SkipSuccessActivityLog());
        api.Post("/oauth2-redirect/confirm", e => Confirm(e, s));
    }

    // ---- GET /auth-methods ----

    internal sealed record ProviderInfo(string Name, string DisplayName, string Logo, string State, string AuthUrl, string CodeVerifier, string CodeChallenge, string CodeChallengeMethod);

    /// <summary>recordAuthMethods' provider list: each provider with a fresh state, PKCE values and its sign-in URL.</summary>
    internal static List<ProviderInfo> ProviderInfos(AuthOptions o)
    {
        var list = new List<ProviderInfo>();
        if (!o.OAuth2Enabled) return list;
        foreach (var config in o.Providers)
        {
            if (Provider.Init(config) is not { } p) continue;
            var state = Ids.NewSecret(30);
            var opts = new List<KeyValuePair<string, string>>();
            if (config.Name == "apple") opts.Add(new("response_mode", "form_post"));
            string verifier = "", challenge = "", method = "";
            if (p.Pkce)
            {
                verifier = Ids.NewSecret(43);
                var hash = new byte[32];
                var sha = new Sha256();
                sha.Append(Encoding.ASCII.GetBytes(verifier));
                sha.Finish(hash);
                challenge = System.Buffers.Text.Base64Url.EncodeToString(hash);
                method = "S256";
                opts.Add(new("code_challenge", challenge));
                opts.Add(new("code_challenge_method", method));
            }
            var url = OAuth2Client.AuthCodeUrl(p, state, opts) + "&redirect_uri=";
            list.Add(new ProviderInfo(config.Name, p.DisplayName.Length > 0 ? p.DisplayName : config.Name, ProviderLogos.Logo(config.Name), state, url, verifier, challenge, method));
        }
        return list;
    }

    internal static void WriteProviderInfo(Utf8JsonWriter w, ProviderInfo p, bool withLogo)
    {
        w.WriteStartObject();
        w.WriteString("name", p.Name);
        w.WriteString("displayName", p.DisplayName);
        w.WriteString("logo", withLogo ? p.Logo : "");
        w.WriteString("state", p.State);
        w.WriteString("authURL", p.AuthUrl);
        w.WriteString("authUrl", p.AuthUrl);
        w.WriteString("codeVerifier", p.CodeVerifier);
        w.WriteString("codeChallenge", p.CodeChallenge);
        w.WriteString("codeChallengeMethod", p.CodeChallengeMethod);
        w.WriteEndObject();
    }

    // ---- the Apple name hand-over ----

    // Apple posts the user's name to the redirect only on the first sign-in; auth-with-oauth2 picks it up by code.
    private static readonly ConcurrentDictionary<string, (string Name, long Expires)> AppleNames = new(StringComparer.Ordinal);

    /// <summary>parseAndStoreAppleRedirectName: "first last" (cut to 150 bytes, trimmed), kept for one minute.</summary>
    private static void StoreAppleName(string code, string serialized)
    {
        var key = "@redirect_name_" + code;
        if (serialized.Length == 0 || key.Length > 1000) return;
        JsonElement root;
        try
        {
            root = GoJson.ParseV2(Encoding.UTF8.GetBytes(serialized));
            GoJson.Check(root, GoType.Struct(("name", GoType.Struct(("firstName", GoType.Str), ("lastName", GoType.Str)))));
        }
        catch (GoJsonException) { return; }
        var full = Encoding.UTF8.GetBytes(GoJson.Str(root, "name", "firstName") + " " + GoJson.Str(root, "name", "lastName"));
        var name = Encoding.UTF8.GetString(full, 0, Math.Min(full.Length, 150)).Trim();
        if (name.Length == 0) return;
        var now = Environment.TickCount64;
        foreach (var (k, v) in AppleNames) if (v.Expires < now) AppleNames.TryRemove(k, out _);
        if (AppleNames.Count < 10000) AppleNames[code] = (name, now + 60_000);
    }

    internal static string? TakeAppleName(string code) =>
        AppleNames.TryRemove(code, out var v) && v.Expires >= Environment.TickCount64 ? v.Name : null;

    // ---- the redirect ----

    /// <summary>Reads state, code, error (and Apple's "user" from a form) from a POST body; null when it can't be bound.</summary>
    private static async Task<Dictionary<string, string>?> BindAsync(HttpContext ctx, params string[] keys)
    {
        Payload payload;
        try { payload = await Payload.ReadAsync(ctx); }
        catch (Exception ex) when (ex is ApiException or BodyLoadException or BodyReadException or InvalidDataException or IOException or BadHttpRequestException) { return null; }
        using var _ = payload;
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var key in keys)
        {
            // "user" has no JSON name in PocketBase's struct (json:"-"), so only a form sets it.
            if (key == "user" && !ctx.Request.HasFormContentType) { values[key] = ""; continue; }
            JsonElement? sent;
            try { sent = payload.Struct(key, keys); }
            catch (BodyLoadException) { return null; }
            if (sent is not { } v || v.ValueKind == JsonValueKind.Null) values[key] = "";
            else if (v.ValueKind == JsonValueKind.String) values[key] = v.GetString()!;
            else if (v.ValueKind == JsonValueKind.Array && ctx.Request.HasFormContentType)
                values[key] = v.EnumerateArray().FirstOrDefault() is { ValueKind: JsonValueKind.String } first ? first.GetString()! : "";
            else return null;
        }
        return values;
    }

    private static async Task Redirect(HttpContext ctx, AppState s)
    {
        RedirectData data;
        if (HttpMethods.IsPost(ctx.Request.Method))
        {
            if (await BindAsync(ctx, "state", "code", "error", "user") is not { } v) { await Page(ctx, s, Failure()); return; }
            data = new RedirectData(v["state"], v["code"], v["error"], v["user"]);
        }
        else
        {
            var q = ctx.Request.Query;
            static string First(StringValues values) => values.Count > 0 ? values[0] ?? "" : "";
            data = new RedirectData(First(q["state"]), First(q["code"]), First(q["error"]), "");
        }

        if (data.State.Length == 0 || s.Realtime.FindClient(data.State) is not { } client || !client.HasSubscription(Topic))
        {
            await Page(ctx, s, Failure());
            return;
        }
        if (data.Error.Length > 0 || data.Code.Length == 0)
        {
            client.Send(Topic, Message(data.State, data.Code, data.Error));
            client.Unsubscribe(Topic);
            await Page(ctx, s, Failure());
            return;
        }
        var redirectIp = s.Settings.RealIp(ctx);
        if (client.Get(ConfirmKey) is true || client.Ip.Length > 0 && client.Ip != redirectIp)
        {
            var key = Ids.NewSecret(50);
            lock (client.PendingOAuth2)
            {
                if (client.PendingOAuth2.Count >= 100) client.PendingOAuth2.Clear();
                client.PendingOAuth2[key] = data;
            }
            await Page(ctx, s, ConfirmPage(client.Ip, redirectIp, data.State, key));
            return;
        }
        Complete(client, data);
        await Page(ctx, s, Success());
    }

    private static void Complete(RealtimeClient client, RedirectData data)
    {
        if (data.AppleUser.Length > 0) StoreAppleName(data.Code, data.AppleUser);
        client.Send(Topic, Message(data.State, data.Code, data.Error));
        client.Unsubscribe(Topic);
    }

    private static async Task Confirm(RequestEvent e, AppState s)
    {
        var ctx = e.HttpContext;
        if (await BindAsync(ctx, "state", "key") is not { } v || v["state"].Length == 0
            || s.Realtime.FindClient(v["state"]) is not { } client || !client.HasSubscription(Topic))
        {
            await Page(ctx, s, Failure());
            return;
        }
        var (state, key) = (v["state"], v["key"]);
        if (!RateLimits.Allowed(e, "@pb_oauth2_confirm_" + state, RateLimits.OAuth2ConfirmRule))
        {
            client.Send(Topic, Message(state, "", "Too many attempts, please try again later."));
            client.Unsubscribe(Topic);
            await Page(ctx, s, Failure());
            return;
        }
        RedirectData? data = null;
        if (key.Length > 0)
            lock (client.PendingOAuth2)
                if (client.PendingOAuth2.Remove(key, out var found)) data = (RedirectData)found;
        if (data is null)
        {
            client.Send(Topic, Message(state, "", key.Length == 0 ? "Cancelled authentication." : "Missing or invalid OAuth2 client data."));
            client.Unsubscribe(Topic);
            await Page(ctx, s, Failure());
            return;
        }
        Complete(client, data);
        await Page(ctx, s, Success());
    }

    private static byte[] Message(string state, string code, string error) => Json.WriteBytes(w =>
    {
        w.WriteStartObject();
        w.WriteString("state", state);
        w.WriteString("code", code);
        if (error.Length > 0) w.WriteString("error", error);
        w.WriteEndObject();
    });

    // ---- the pages (PocketBase's html/template output, byte for byte apart from the stylesheet) ----

    private sealed record HtmlPage(int Status, string Title, string Body);

    private static HtmlPage Success() => new(200, "Authentication completed", """

<div class="wrapper p-base txt-center">
    <h3>Authentication completed</h3>
    <main class="m-t-base txt-lg">
        <p>You can close this window and go back to the app.</p>
    </main>
    <script>window.close()</script>
</div>

""");

    private static HtmlPage Failure() => new(400, "Authentication failed", """

<div class="wrapper p-base txt-center">
    <h3>Authentication failed</h3>
    <main class="m-t-base txt-lg">
        <p>You can close this window and go back to the app to try again.</p>
    </main>
    <script>window.close()</script>
</div>

""");

    // PocketBase's template closes the form with </nav>; kept as it is.
    private static HtmlPage ConfirmPage(string connectionIp, string redirectIp, string state, string key)
    {
        var why = connectionIp.Length == 0 || connectionIp == redirectIp ? """
            <p>The host that initiated the authentication differs from the redirect.</p>
            <p><strong>If you don't trust the origin of the request, please cancel the authentication.</strong></p>
""" : $"""
            <p>We need an extra confirmation to ensure that it was you who initiated the request.</p>
            <p>The client IP (<strong>{Escape(connectionIp)}</strong>) that started the authentication is different from the one that was just authorized (<strong>{Escape(redirectIp)}</strong>).</p>
            <p><strong>If you don't recognize the above IP addresses, please cancel the authentication.</strong></p>
""";
        return new(200, "Confirm authentication", $"""

<div class="wrapper p-base txt-center">
    <h3>Confirm authentication</h3>

    <main class="m-t-base txt-lg">
        
{why}
        
    </main>

    <form action="/api/oauth2-redirect/confirm" method="POST" class="wrapper sm m-t-base">
        <input type="hidden" name="state" value="{Escape(state)}">
        <div class="grid">
            <div class="col-sm-6">
                <button type="submit" class="btn lg block outline danger">Cancel authentication</button>
            </div>
            <div class="col-sm-6">
                <button type="submit" name="key" value="{Escape(key)}" class="btn lg block">Confirm authentication</button>
            </div>
        </div>
    </nav>
</div>

""");
    }

    /// <summary>Go html/template's escaping of text and quoted attribute values.</summary>
    private static string Escape(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var ch in s)
            sb.Append(ch switch
            {
                '&' => "&amp;",
                '\'' => "&#39;",
                '<' => "&lt;",
                '>' => "&gt;",
                '"' => "&#34;",
                '+' => "&#43;",
                '\0' => "\uFFFD",
                _ => ch.ToString(),
            });
        return sb.ToString();
    }

    private static Task Page(HttpContext ctx, AppState s, HtmlPage page)
    {
        var css = s.Admin.StylesheetPath;
        var html = new StringBuilder()
            .Append("<!DOCTYPE html>\n<html>\n<head>\n    <meta charset=\"utf-8\">\n    <meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">\n")
            .Append("    <title>").Append(Escape(page.Title)).Append("</title>\n\n    \n    ")
            .Append(css is null ? "\n</head>\n" : "\n    <link rel=\"stylesheet\" type=\"text/css\" href=\"" + Escape(css) + "\">\n    \n</head>\n")
            .Append("<body>\n    ").Append(page.Body).Append("\n</body>\n</html>\n")
            .ToString();
        RequestEvent.WriteStatus(ctx, page.Status);
        ctx.Response.ContentType = "text/html; charset=utf-8";
        if (HttpMethods.IsHead(ctx.Request.Method)) return Task.CompletedTask;
        var bytes = Encoding.UTF8.GetBytes(html);
        ctx.Response.ContentLength = bytes.Length;
        return HeldAnswer.WriteAsync(ctx.Response, bytes);
    }

    // ---- the avatar ----

    private static readonly HttpClient SafeHttp = new(new SocketsHttpHandler
    {
        ConnectTimeout = TimeSpan.FromSeconds(30),
        UseCookies = false,
        AllowAutoRedirect = true,
        ConnectCallback = async (context, ct) =>
        {
            // safeHTTPClient: never connect to loopback, private, link-local, multicast or unspecified addresses
            var addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, ct);
            Exception? last = null;
            foreach (var address in addresses)
            {
                if (!Allowed(address))
                {
                    // Go's net.OpError around the dialer's Control error, which gets the resolved address
                    var hostPort = (address.AddressFamily == AddressFamily.InterNetworkV6 ? "[" + address + "]" : address.ToString()) + ":" + context.DnsEndPoint.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    last = new OAuth2Exception($"dial tcp {hostPort}: address {Go.Quote(hostPort)} is invalid or resolve to disallowed IP");
                    continue;
                }
                var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    await socket.ConnectAsync(new IPEndPoint(address, context.DnsEndPoint.Port), ct);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch (Exception ex) when (ex is SocketException or OperationCanceledException)
                {
                    socket.Dispose();
                    last = ex;
                }
            }
            throw last ?? new OAuth2Exception("no addresses");
        },
    })
    { Timeout = TimeSpan.FromSeconds(180) };

    private static bool Allowed(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any)) return false;
        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = ip.GetAddressBytes();
            return !(b[0] == 10 || (b[0] == 172 && (b[1] & 0xf0) == 16) || (b[0] == 192 && b[1] == 168)
                || (b[0] == 169 && b[1] == 254) || b[0] >= 224);
        }
        var v6 = ip.GetAddressBytes();
        return !(ip.IsIPv6LinkLocal || ip.IsIPv6Multicast || (v6[0] & 0xfe) == 0xfc);
    }

    /// <summary>safeFileFromURL: a 2xx/3xx download (10 s, at most 32 MB), named after the URL's last path segment.</summary>
    internal static async Task<IFormFile> SafeDownloadAsync(string url)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        GoHttp.NetUrl address;
        try { address = GoHttp.NetUrl.Parse(url); }
        catch (GoHttp.GoNetError ex) { throw new OAuth2Exception(ex.Message); }
        if (address.Scheme is not ("http" or "https")) throw new OAuth2Exception($"Get {Go.Quote(url)}: unsupported protocol scheme {Go.Quote(address.Scheme)}");
        if (address.Host.Length == 0) throw new OAuth2Exception($"Get {Go.Quote(address.ToString())}: http: no Host in request URL");
        if (url.StartsWith("https:", StringComparison.OrdinalIgnoreCase) && SmrutiBase.S3.S3Client.TlsProblem.Value is { } problem)
            throw new OAuth2Exception($"Get \"{url}\": {problem}");
        HttpResponseMessage res;
        try { res = await SafeHttp.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cts.Token); }
        catch (HttpRequestException ex) when (ex.InnerException is OAuth2Exception refused)
        {
            // Go's url.Error: the method, the quoted URL, then the dial error
            throw new OAuth2Exception($"Get {Go.Quote(url)}: {refused.Message}");
        }
        using var _ = res;
        var status = (int)res.StatusCode;
        if (status is < 200 or > 399) throw new OAuth2Exception($"failed to download url {url} ({status})");
        await using var stream = await res.Content.ReadAsStreamAsync(cts.Token);
        var buffer = new MemoryStream();
        var chunk = new byte[16384];
        int n;
        while ((n = await stream.ReadAsync(chunk, cts.Token)) > 0 && buffer.Length < 32 << 20)
            buffer.Write(chunk, 0, (int)Math.Min(n, (32 << 20) - buffer.Length));
        buffer.Position = 0;
        var name = url.TrimEnd('/');
        name = name[(name.LastIndexOf('/') + 1)..];
        if (name.Length == 0) name = "/";
        return new FormFile(buffer, 0, buffer.Length, "avatar", name)
        {
            Headers = new HeaderDictionary(),
            ContentType = "application/octet-stream",
        };
    }
}
