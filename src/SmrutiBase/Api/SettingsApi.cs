using System.Buffers.Text;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using SmrutiBase.OAuth2;

namespace SmrutiBase;

/// <summary>GET/PATCH /api/settings (superusers only), with PocketBase's shape, merge rules and errors.</summary>
internal static partial class SettingsApi
{
    private const string LoadError = "An error occurred while loading the submitted data.";

    internal static void Map(RouterGroup api, AppState s)
    {
        var g = api.Group("/settings").Bind(Apis.RequireSuperuserAuth());
        g.Get("", e => Get(e, s));
        g.Patch("", e => Patch(e, s));
        g.Post("/test/s3", e => TestS3(e.HttpContext, s));
        g.Post("/test/email", e => TestEmail(e.HttpContext, s));
        g.Post("/apple/generate-client-secret", e => AppleClientSecret(e.HttpContext));
    }

    // ---- POST /api/settings/apple/generate-client-secret (PocketBase's AppleClientSecretCreate form) ----

    /// <summary>
    /// Signs Apple's client secret: an ES256 JWT (kid = keyId, iss = teamId, sub = clientId, aud = Apple) with the
    /// given PKCS #8 key, valid for duration seconds (at most 15777000, about 6 months). {"secret": "..."}.
    /// </summary>
    private static async Task AppleClientSecret(HttpContext ctx)
    {
        Req.RequireSuperuser(ctx);
        var form = await BindAppleSecretFormAsync(ctx);
        if (form.Errors() is { Count: > 0 } errors) throw ApiException.BadRequest("Invalid client secret data.", errors);
        string secret;
        try
        {
            secret = form.Submit();
        }
        catch (PemKeyException ex)
        {
            throw ApiException.BadRequest(Inflector.Sentenize("Failed to generate client secret. Raw error: \n" + ex.Message));
        }
        await Respond.Json(ctx, 200, w =>
        {
            w.WriteStartObject();
            w.WriteString("secret", secret);
            w.WriteEndObject();
        });
    }

    /// <summary>
    /// PocketBase's BindBody for this form: nothing to bind in an empty body; JSON (the first value only, names matched
    /// without case, a field given twice or a value of the wrong type fails, "duration" an integer literal); urlencoded
    /// or multipart forms; any other content type fails.
    /// </summary>
    // PocketBase's forms.AppleClientSecretCreate, as BindBody decodes a body into it.
    private static readonly GoShape AppleSecretShape = GoShape.Struct("forms.AppleClientSecretCreate",
        ("clientId", GoShape.String), ("teamId", GoShape.String), ("keyId", GoShape.String),
        ("privateKey", GoShape.String), ("duration", GoShape.Int));

    private static async Task<AppleClientSecretCreateForm> BindAppleSecretFormAsync(HttpContext ctx)
    {
        // Any body it can't bind, an unsupported type included, is the load error.
        using var payload = await RecordsApi.BindFormAsync(ctx, AppleSecretShape, LoadError, wrapApiErrors: true);
        return new AppleClientSecretCreateForm(null)
        {
            ClientId = payload.String("clientId"),
            TeamId = payload.String("teamId"),
            KeyId = payload.String("keyId"),
            PrivateKey = payload.String("privateKey"),
            Duration = payload.Int("duration"),
        };
    }

    /// <summary>
    /// POST /api/settings/test/s3 {"filesystem":"storage"|"backups"}: uploads a small test file to the configured bucket
    /// and deletes its prefix again (PocketBase's TestS3Filesystem form). 204, or a 400 with the raw S3 error.
    /// </summary>
    private static async Task TestS3(HttpContext ctx, AppState s)
    {
        Req.RequireSuperuser(ctx);
        var form = new TestS3FilesystemForm(s.App) { Filesystem = await ReadFilesystemAsync(ctx) };
        if (form.Errors().TryGetValue("filesystem", out var invalid)) throw ApiException.Validation("Failed to test the S3 filesystem.", "filesystem", invalid);
        try
        {
            await form.SubmitAsync();
        }
        catch (FormSubmitException ex)
        {
            throw ApiException.BadRequest(Inflector.Sentenize("Failed to test the S3 filesystem. Raw error: \n" + ex.Message));
        }
        RequestEvent.WriteStatus(ctx, 204);
    }

    private static readonly GoShape TestS3Form = GoShape.Struct("forms.TestS3Filesystem", ("filesystem", GoShape.String));

    /// <summary>The "filesystem" value of the body (PocketBase's BindBody into its form); a body that can't be bound is a 400.</summary>
    private static async Task<string> ReadFilesystemAsync(HttpContext ctx)
    {
        using var payload = await RecordsApi.BindFormAsync(ctx, TestS3Form, wrapApiErrors: true);
        return payload.String("filesystem");
    }

    // PocketBase's settings types (core/settings_model.go), as BindBody decodes a PATCH body into them.
    private static readonly GoShape S3Config = GoShape.Struct("core.S3Config",
        ("enabled", GoShape.Bool), ("bucket", GoShape.String), ("region", GoShape.String), ("endpoint", GoShape.String),
        ("accessKey", GoShape.String), ("secret", GoShape.String), ("forcePathStyle", GoShape.Bool));

    internal static readonly GoShape SettingsForm = GoShape.Struct("core.Settings",
        ("superuserIPs", GoShape.Slice(GoShape.String)),
        ("smtp", GoShape.Struct("core.SMTPConfig",
            ("enabled", GoShape.Bool), ("port", GoShape.Int), ("host", GoShape.String), ("username", GoShape.String),
            ("password", GoShape.String), ("authMethod", GoShape.String), ("tls", GoShape.Bool), ("localName", GoShape.String))),
        ("backups", GoShape.Struct("core.BackupsConfig", ("cron", GoShape.String), ("cronMaxKeep", GoShape.Int), ("s3", S3Config))),
        ("s3", S3Config),
        ("meta", GoShape.Struct("core.MetaConfig",
            ("accentColor", GoShape.String), ("appName", GoShape.String), ("appURL", GoShape.String),
            ("senderName", GoShape.String), ("senderAddress", GoShape.String), ("hideControls", GoShape.Bool))),
        ("rateLimits", GoShape.Struct("core.RateLimitsConfig",
            ("rules", GoShape.Slice(GoShape.Struct("core.RateLimitRule",
                ("label", GoShape.String), ("audience", GoShape.String), ("duration", GoShape.Int64), ("maxRequests", GoShape.Int)))),
            ("excludedIPs", GoShape.Slice(GoShape.String)), ("enabled", GoShape.Bool))),
        ("trustedProxy", GoShape.Struct("core.TrustedProxyConfig", ("headers", GoShape.Slice(GoShape.String)), ("useLeftmostIP", GoShape.Bool))),
        ("batch", GoShape.Struct("core.BatchConfig",
            ("enabled", GoShape.Bool), ("maxRequests", GoShape.Int), ("timeout", GoShape.Int64), ("maxBodySize", GoShape.Int64))),
        ("logs", GoShape.Struct("core.LogsConfig",
            ("maxDataSize", GoShape.Int64), ("maxDays", GoShape.Int), ("minLevel", GoShape.Int), ("logIP", GoShape.Bool), ("logAuthId", GoShape.Bool))));

    /// <summary>PocketBase's settingsList: a copy of the settings goes through OnSettingsListRequest, then is written.</summary>
    private static Task Get(RequestEvent e, AppState s)
    {
        Req.RequireSuperuser(e.HttpContext);
        var ctx = e.HttpContext;
        return s.App.SettingsListRequestHook.Trigger(new SettingsListRequestEvent(e, s.Settings.Current.Clone()), le =>
            RecordsApi.WriteAfterSuccessTx(true, s, () => Respond.Json(ctx, 200, w => SettingsJson.Write(w, le.Settings, secrets: false))));
    }

    /// <summary>
    /// PocketBase's settingsSet: the body is bound into a copy of the settings (NewSettings, next to a copy of the
    /// current ones, OldSettings), then OnSettingsUpdateRequest's default action saves it through the model layer and
    /// writes the settings that are current afterwards.
    /// </summary>
    private static async Task Patch(RequestEvent e, AppState s)
    {
        Req.RequireSuperuser(e.HttpContext);
        var ctx = e.HttpContext;
        var oldSettings = s.Settings.Current.Clone();
        var newSettings = s.Settings.Current.Clone();
        // PocketBase's BindBody into core.Settings: any body it can't read or decode (also an unsupported type) is the
        // load error; an empty or null body changes nothing. A form names its values "smtp.host", "logs.maxDays", ...
        using (var payload = await RecordsApi.BindFormAsync(ctx, SettingsForm, LoadError, wrapApiErrors: true))
        {
            try
            {
                foreach (var body in payload.Objects(SettingsForm)) SettingsJson.Merge(newSettings, body);
            }
            catch (BodyLoadException ex) { throw RecordsApi.LoadFailed(LoadError, ex); }
            catch (SettingsJson.LoadException) { throw ApiException.BadRequest(LoadError); }
        }
        await s.App.SettingsUpdateRequestHook.Trigger(new SettingsUpdateRequestEvent(e, oldSettings, newSettings), async se =>
        {
            try { await s.App.SaveAsync(se.NewSettings); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw CollectionsApi.FindValidation(ex) is { } invalid ? ApiException.From(invalid, SettingsStore.SaveError)! : new ApiException(400, SettingsStore.SaveError) { Details = GoErrorText.Of(ex) };
            }
            await RecordsApi.WriteAfterSuccessTx(true, s, () =>
            {
                var current = s.Settings.Current;
                return Respond.Json(ctx, 200, w => SettingsJson.Write(w, current, secrets: false));
            });
        });
    }
}
