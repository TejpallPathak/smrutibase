using System.Text.Json;
using System.Text.Json.Nodes;
using SmrutiBase.Jsvm.QuickJs;
using SmrutiBase.Jsvm.Runtime;

namespace SmrutiBase.Jsvm.Binds;

/// <summary>
/// The hook events as PocketBase's JavaScript handlers see them (B9 phase 2 step 3): each event's fields under goja's
/// names. A route's or middleware's event (core.RequestEvent) has <c>request</c> and <c>response</c>; the events built
/// on it (records, collections, settings, files, realtime, batch, auth) embed a *RequestEvent next to hook.Event, where
/// goja doesn't reach those two (they are undefined there, as in PocketBase), but has every other RequestEvent member.
/// </summary>
internal static class EventBinds
{
    static readonly JsClass<RequestEvent> Base = CoreBinds.RequestEventBase;

    internal static readonly JsClass<RequestEvent> RequestEventClass = new JsClass<RequestEvent>("RequestEvent", Base)
        // goja doesn't reach the router event's own Extra: it reads as null and keeps nothing
        .Value("extra", _ => null, (_, _) => { })
        .Value("request", e => new HttpBinds.HttpRequestView(e))
        .Value("response", e => new HttpBinds.ResponseView(e))
        .Embedded("event", () => RouterEventClass!);

    // the embedded router.Event
    static readonly JsClass<RequestEvent> RouterEventClass = RequestEventClass.View("RouterEvent").Embedded("event", () => CoreBinds.EventClass);

    // ---- request events ---------------------------------------------------------------------------------------------

    internal static readonly JsClass<RecordRequestEvent> RecordRequestClass = new JsClass<RecordRequestEvent>("RecordRequestEvent", Base)
        .Value("collection", e => e.Collection, (e, v) => e.Collection = Arg<Collection>(v))
        .Value("record", e => e.Record, (e, v) => e.Record = Arg<Rec>(v));

    internal static readonly JsClass<RecordsListRequestEvent> RecordsListRequestClass = new JsClass<RecordsListRequestEvent>("RecordsListRequestEvent", Base)
        .Value("collection", e => e.Collection, (e, v) => e.Collection = Arg<Collection>(v))
        .List("records", RecordList, e => e.Records, (e, v) => e.Records = e.Result.Items = Records(v))
        .Value("result", e => e.Result);

    internal static readonly JsClass<RecordsListResult> RecordsListResultClass = new JsClass<RecordsListResult>("Result")
        .Value("page", r => (long)r.Page, (r, v) => r.Page = (int)GoCast.ToInt64(v))
        .Value("perPage", r => (long)r.PerPage, (r, v) => r.PerPage = (int)GoCast.ToInt64(v))
        .Value("totalItems", r => r.TotalItems, (r, v) => r.TotalItems = GoCast.ToInt64(v))
        .Value("totalPages", r => r.TotalPages, (r, v) => r.TotalPages = GoCast.ToInt64(v))
        .List("items", RecordList, r => r.Items, (r, v) => r.Items = Records(v));

    internal static readonly JsClass<RecordAuthRequestEvent> RecordAuthRequestClass = new JsClass<RecordAuthRequestEvent>("RecordAuthRequestEvent", Base)
        .Value("collection", e => e.Collection, (e, v) => e.Collection = Arg<Collection>(v))
        .Value("record", e => e.Record, (e, v) => e.Record = Arg<Rec>(v))
        .Value("token", e => e.Token, (e, v) => e.Token = GoCast.ToString(v))
        .Value("meta", e => Plain(e.Meta), (e, v) => e.Meta = Node(v))
        .Value("authMethod", e => e.AuthMethod, (e, v) => e.AuthMethod = GoCast.ToString(v));

    internal static readonly JsClass<RecordAuthWithPasswordRequestEvent> AuthWithPasswordClass = new JsClass<RecordAuthWithPasswordRequestEvent>("RecordAuthWithPasswordRequestEvent", Base)
        .Value("collection", e => e.Collection, (e, v) => e.Collection = Arg<Collection>(v))
        .Value("record", e => e.Record, (e, v) => e.Record = ArgOrNull<Rec>(v))
        .Value("identity", e => e.Identity, (e, v) => e.Identity = GoCast.ToString(v))
        .Value("identityField", e => e.IdentityField, (e, v) => e.IdentityField = GoCast.ToString(v))
        .Value("password", e => e.Password, (e, v) => e.Password = GoCast.ToString(v));

    internal static readonly JsClass<RecordAuthWithOAuth2RequestEvent> AuthWithOAuth2Class = new JsClass<RecordAuthWithOAuth2RequestEvent>("RecordAuthWithOAuth2RequestEvent", Base)
        .Value("collection", e => e.Collection, (e, v) => e.Collection = Arg<Collection>(v))
        .Value("providerName", e => e.ProviderName, (e, v) => e.ProviderName = GoCast.ToString(v))
        .Value("oAuth2User", e => e.OAuth2User)
        .Value("record", e => e.Record, (e, v) => e.Record = ArgOrNull<Rec>(v))
        .Value("createData", e => Plain(e.CreateData), (e, v) => e.CreateData = Node(v) as JsonObject)
        .Value("isNewRecord", e => e.IsNewRecord, (e, v) => e.IsNewRecord = GoCast.ToBool(v))
        .Value("providerClient", e => e.ProviderClient, (e, v) => e.ProviderClient = v as OAuth2.Provider);

    internal static readonly JsClass<OAuth2User> OAuth2UserClass = new JsClass<OAuth2User>("AuthUser")
        .Value("id", u => u.Id, (u, v) => u.Id = GoCast.ToString(v))
        .Value("name", u => u.Name, (u, v) => u.Name = GoCast.ToString(v))
        .Value("username", u => u.Username, (u, v) => u.Username = GoCast.ToString(v))
        .Value("email", u => u.Email, (u, v) => u.Email = GoCast.ToString(v))
        .Value("avatarURL", u => u.AvatarUrl, (u, v) => u.AvatarUrl = GoCast.ToString(v))
        .Value("accessToken", u => u.AccessToken, (u, v) => u.AccessToken = GoCast.ToString(v))
        .Value("refreshToken", u => u.RefreshToken, (u, v) => u.RefreshToken = GoCast.ToString(v))
        .Value("expiry", u => GoDate.ParseDateTime(u.Expiry), (u, v) => u.Expiry = GoDate.Format(GoDate.ParseDateTime(v)))
        .Value("rawUser", u => u.RawUser.ValueKind == JsonValueKind.Undefined ? null : GoCast.Plain(u.RawUser))
        .Value("avatarUrl", u => u.LegacyAvatarUrl, (u, v) => u.LegacyAvatarUrl = GoCast.ToString(v))
        .MarshalJson(UserJson)
        .Json(UserJson);

    // auth.AuthUser's MarshalJSON: the struct's order, with the old avatarUrl name filled in
    static string? UserJson(OAuth2User u) => GoJsonWriter.Text(w =>
    {
        w.WriteStartObject();
        w.WriteString("expiry", GoDate.Format(GoDate.ParseDateTime(u.Expiry)));
        w.WritePropertyName("rawUser");
        if (u.RawUser.ValueKind == JsonValueKind.Object) w.WriteRawValue(GoJsonWriter.TryMarshal(GoCast.Plain(u.RawUser)) ?? "{}", skipInputValidation: true);
        else w.WriteRawValue("{}");
        foreach (var (name, value) in new[] { ("id", u.Id), ("name", u.Name), ("username", u.Username), ("avatarURL", u.AvatarUrl),
            ("accessToken", u.AccessToken), ("refreshToken", u.RefreshToken), ("email", u.Email), ("avatarUrl", u.AvatarUrl) }) w.WriteString(name, value);
        w.WriteEndObject();
    });

    internal static readonly JsClass<RecordAuthRefreshRequestEvent> AuthRefreshClass = new JsClass<RecordAuthRefreshRequestEvent>("RecordAuthRefreshRequestEvent", Base)
        .Value("collection", e => e.Collection, (e, v) => e.Collection = Arg<Collection>(v))
        .Value("record", e => e.Record, (e, v) => e.Record = Arg<Rec>(v));

    internal static readonly JsClass<RecordCreateOTPRequestEvent> CreateOtpClass = new JsClass<RecordCreateOTPRequestEvent>("RecordCreateOTPRequestEvent", Base)
        .Value("collection", e => e.Collection, (e, v) => e.Collection = Arg<Collection>(v))
        .Value("record", e => e.Record, (e, v) => e.Record = ArgOrNull<Rec>(v))
        .Value("password", e => e.Password, (e, v) => e.Password = GoCast.ToString(v));

    internal static readonly JsClass<RecordAuthWithOTPRequestEvent> AuthWithOtpClass = new JsClass<RecordAuthWithOTPRequestEvent>("RecordAuthWithOTPRequestEvent", Base)
        .Value("collection", e => e.Collection, (e, v) => e.Collection = Arg<Collection>(v))
        .Value("record", e => e.Record, (e, v) => e.Record = Arg<Rec>(v))
        .Value("otp", e => e.OTP is null ? null : new AppBinds.Otp(e.OTP), (e, v) => e.OTP = Arg<Rec>(v));

    internal static readonly JsClass<RecordEmailFlowRequestEvent> EmailFlowClass = new JsClass<RecordEmailFlowRequestEvent>("RecordEmailFlowRequestEvent", Base)
        .Value("collection", e => e.Collection, (e, v) => e.Collection = Arg<Collection>(v))
        .Value("record", e => e.Record, (e, v) => e.Record = Arg<Rec>(v));

    internal static readonly JsClass<RecordRequestEmailChangeRequestEvent> RequestEmailChangeClass = new JsClass<RecordRequestEmailChangeRequestEvent>("RecordRequestEmailChangeRequestEvent", EmailFlowClass)
        .Value("newEmail", e => e.NewEmail, (e, v) => e.NewEmail = GoCast.ToString(v));

    internal static readonly JsClass<RecordConfirmEmailChangeRequestEvent> ConfirmEmailChangeClass = new JsClass<RecordConfirmEmailChangeRequestEvent>("RecordConfirmEmailChangeRequestEvent", EmailFlowClass)
        .Value("newEmail", e => e.NewEmail, (e, v) => e.NewEmail = GoCast.ToString(v));

    internal static readonly JsClass<CollectionsListRequestEvent> CollectionsListClass = new JsClass<CollectionsListRequestEvent>("CollectionsListRequestEvent", Base)
        .List("collections", CollectionList, e => e.Collections, (e, v) => e.Collections = e.Result.Items = Collections(v))
        .Value("result", e => e.Result);

    internal static readonly JsClass<CollectionsListResult> CollectionsListResultClass = new JsClass<CollectionsListResult>("CollectionsResult")
        .Value("page", r => (long)r.Page, (r, v) => r.Page = (int)GoCast.ToInt64(v))
        .Value("perPage", r => (long)r.PerPage, (r, v) => r.PerPage = (int)GoCast.ToInt64(v))
        .Value("totalItems", r => r.TotalItems, (r, v) => r.TotalItems = GoCast.ToInt64(v))
        .Value("totalPages", r => r.TotalPages, (r, v) => r.TotalPages = GoCast.ToInt64(v))
        .List("items", CollectionList, r => r.Items, (r, v) => r.Items = Collections(v));

    internal static readonly JsClass<CollectionRequestEvent> CollectionRequestClass = new JsClass<CollectionRequestEvent>("CollectionRequestEvent", Base)
        .Value("collection", e => e.Collection, (e, v) => e.Collection = Arg<Collection>(v));

    internal static readonly JsClass<CollectionsImportRequestEvent> CollectionsImportClass = new JsClass<CollectionsImportRequestEvent>("CollectionsImportRequestEvent", Base)
        .Value("collectionsData", e => e.CollectionsData, (e, v) => e.CollectionsData = Maps(v))
        .Value("deleteMissing", e => e.DeleteMissing, (e, v) => e.DeleteMissing = GoCast.ToBool(v));

    internal static readonly JsClass<SettingsListRequestEvent> SettingsListClass = new JsClass<SettingsListRequestEvent>("SettingsListRequestEvent", Base)
        .Value("settings", e => e.Settings, (e, v) => e.Settings = Arg<AppSettings>(v));

    internal static readonly JsClass<SettingsUpdateRequestEvent> SettingsUpdateClass = new JsClass<SettingsUpdateRequestEvent>("SettingsUpdateRequestEvent", Base)
        .Value("oldSettings", e => e.OldSettings, (e, v) => e.OldSettings = Arg<AppSettings>(v))
        .Value("newSettings", e => e.NewSettings, (e, v) => e.NewSettings = Arg<AppSettings>(v));

    internal static readonly JsClass<FileTokenRequestEvent> FileTokenClass = new JsClass<FileTokenRequestEvent>("FileTokenRequestEvent", Base)
        .Value("record", e => e.Record, (e, v) => e.Record = Arg<Rec>(v))
        .Value("token", e => e.Token, (e, v) => e.Token = GoCast.ToString(v));

    internal static readonly JsClass<FileDownloadRequestEvent> FileDownloadClass = new JsClass<FileDownloadRequestEvent>("FileDownloadRequestEvent", Base)
        .Value("collection", e => e.Collection, (e, v) => e.Collection = Arg<Collection>(v))
        .Value("record", e => e.Record, (e, v) => e.Record = Arg<Rec>(v))
        .Value("fileField", e => e.FileField, (e, v) => e.FileField = Arg<Field>(v))
        .Value("servedPath", e => e.ServedPath, (e, v) => e.ServedPath = GoCast.ToString(v))
        .Value("servedName", e => e.ServedName, (e, v) => e.ServedName = GoCast.ToString(v))
        .Value("thumbError", e => e.ThumbError);

    internal static readonly JsClass<RealtimeConnectRequestEvent> RealtimeConnectClass = new JsClass<RealtimeConnectRequestEvent>("RealtimeConnectRequestEvent", Base)
        .Value("maxTimeout", e => (double)e.MaxTimeout.Ticks * 100, (e, v) => e.MaxTimeout = TimeSpan.FromTicks(GoCast.ToInt64(v) / 100))
        .Value("idleTimeout", e => (double)e.IdleTimeout.Ticks * 100, (e, v) => e.IdleTimeout = TimeSpan.FromTicks(GoCast.ToInt64(v) / 100))
        .Value("client", e => e.Client, (e, v) => e.Client = Arg<RealtimeClient>(v));

    internal static readonly JsClass<RealtimeMessageEvent> RealtimeMessageClass = new JsClass<RealtimeMessageEvent>("RealtimeMessageEvent", Base)
        .Value("message", e => e.Message, (e, v) => e.Message = Arg<RealtimeMessage>(v))
        .Value("client", e => e.Client, (e, v) => e.Client = Arg<RealtimeClient>(v));

    internal static readonly JsClass<RealtimeMessage> MessageClass = new JsClass<RealtimeMessage>("Message")
        .Value("name", m => m.Name, (m, v) => m.Name = GoCast.ToString(v))
        // Go's []byte: a script gets an array of the bytes, and can set a string or bytes
        .Property("data", (vm, m) => vm.NewByteSlice(m.Data), (vm, m, v) =>
        {
            if (FilesystemBinds.FieldBytes(vm, v) is { } bytes) m.Data = bytes;
        })
        // Message.WriteSSE: the message as an SSE event with this id
        .Action("writeSSE", 2, (c, m) =>
        {
            var w = c.Host<HttpBinds.ResponseView>(0) ?? throw new NotSupportedYetException("Message.writeSSE to anything but e.response");
            CoreBinds.Wait(w.Event.WriteRaw((byte[])[.. System.Text.Encoding.UTF8.GetBytes("id:" + c.String(1) + "\nevent:" + m.Name + "\ndata:"), .. m.Data, (byte)'\n', (byte)'\n']));
        })
        .Json(m => "{\"name\":" + GoJsonWriter.TryMarshal(m.Name) + ",\"data\":[" + string.Join(',', m.Data) + "]}");

    internal static readonly JsClass<RealtimeSubscribeRequestEvent> RealtimeSubscribeClass = new JsClass<RealtimeSubscribeRequestEvent>("RealtimeSubscribeRequestEvent", Base)
        .List("subscriptions", SliceKind.Strings, e => e.Subscriptions, (e, v) => e.Subscriptions = v is System.Collections.IEnumerable items and not string ? items.Cast<object?>().Select(GoCast.ToString).ToList() : [])
        .Value("client", e => e.Client, (e, v) => e.Client = Arg<RealtimeClient>(v));

    internal static readonly JsClass<BatchRequestEvent> BatchRequestClass = new JsClass<BatchRequestEvent>("BatchRequestEvent", Base)
        .Value("batch", e => e.Batch);

    internal static readonly JsClass<InternalRequest> InternalRequestClass = new JsClass<InternalRequest>("InternalRequest")
        .Value("method", r => r.Method, (r, v) => r.Method = GoCast.ToString(v))
        .Value("url", r => r.Url, (r, v) => r.Url = GoCast.ToString(v))
        .Value("headers", r => r.Headers, (r, v) => r.Headers = v is Dictionary<string, object?> map
            ? map.ToDictionary(p => p.Key, p => GoCast.ToString(p.Value), StringComparer.Ordinal) : new(StringComparer.Ordinal))
        .Value("body", r => Plain(r.Body), (r, v) => r.Body = Node(v) as JsonObject)
        .Method("validate", 0, (_, r) =>
        {
            var errors = new ErrorTree();
            BatchApi.CheckItem(errors, r.Method, r.Url);
            return SettingsBinds.Throw(errors);
        });

    // ---- model and app events ---------------------------------------------------------------------------------------

    internal static readonly JsClass<ModelEvent> ModelEventClass = new JsClass<ModelEvent>("ModelEvent", CoreBinds.EventClass)
        .Value("model", e => e.Model)
        .Value("type", e => e.Type, (e, v) => e.Type = GoCast.ToString(v));

    internal static readonly JsClass<ModelErrorEvent> ModelErrorEventClass = new JsClass<ModelErrorEvent>("ModelErrorEvent", ModelEventClass)
        .Embedded("modelEvent", () => ModelEventClass)
        .Value("error", e => e.Error);

    internal static readonly JsClass<RecordEvent> RecordEventClass = new JsClass<RecordEvent>("RecordEvent", CoreBinds.EventClass)
        .Value("record", e => e.Record, (e, v) => e.Record = Arg<Rec>(v))
        .Value("type", e => e.Type, (e, v) => e.Type = GoCast.ToString(v));

    internal static readonly JsClass<RecordErrorEvent> RecordErrorEventClass = new JsClass<RecordErrorEvent>("RecordErrorEvent", RecordEventClass)
        .Embedded("recordEvent", () => RecordEventClass)
        .Value("error", e => e.Error);

    internal static readonly JsClass<CollectionEvent> CollectionEventClass = new JsClass<CollectionEvent>("CollectionEvent", CoreBinds.EventClass)
        .Value("collection", e => e.Collection, (e, v) => e.Collection = Arg<Collection>(v))
        .Value("type", e => e.Type, (e, v) => e.Type = GoCast.ToString(v));

    internal static readonly JsClass<CollectionErrorEvent> CollectionErrorEventClass = new JsClass<CollectionErrorEvent>("CollectionErrorEvent", CollectionEventClass)
        .Embedded("collectionEvent", () => CollectionEventClass)
        .Value("error", e => e.Error);

    // An enrich event's request info: one view per event, so a handler's changes show on the next read.
    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<RecordEnrichEvent, RequestInfoView> s_enrichInfos = [];

    internal static readonly JsClass<RecordEnrichEvent> RecordEnrichClass = new JsClass<RecordEnrichEvent>("RecordEnrichEvent", CoreBinds.EventClass)
        .Value("record", e => e.Record, (e, v) => e.Record = Arg<Rec>(v))
        .Property("requestInfo", (vm, e) => vm.ToJs(s_enrichInfos.GetValue(e, static x => new RequestInfoView(x.RequestInfo))));

    internal static readonly JsClass<BootstrapEvent> BootstrapClass = new("BootstrapEvent", CoreBinds.EventClass);

    internal static readonly JsClass<SettingsReloadEvent> SettingsReloadClass = new("SettingsReloadEvent", CoreBinds.EventClass);

    internal static readonly JsClass<TerminateEvent> TerminateClass = new JsClass<TerminateEvent>("TerminateEvent", CoreBinds.EventClass)
        .Value("isRestart", e => e.IsRestart, (e, v) => e.IsRestart = GoCast.ToBool(v));

    internal static readonly JsClass<BackupEvent> BackupClass = new JsClass<BackupEvent>("BackupEvent", CoreBinds.EventClass)
        .Value("name", e => e.Name, (e, v) => e.Name = GoCast.ToString(v))
        .List("exclude", SliceKind.Strings, e => e.Exclude, (e, v) => e.Exclude = v is System.Collections.IEnumerable items and not string ? items.Cast<object?>().Select(GoCast.ToString).ToList() : []);

    internal static readonly JsClass<MailerEvent> MailerClass = new JsClass<MailerEvent>("MailerEvent", CoreBinds.EventClass)
        .Property("mailer", (vm, e) => vm.ToJs(e.Mailer), MailBinds.SetEventMailer)
        .Property("message", (vm, e) => e.Message is null ? JSValue.Null : vm.ToJs(e.Message), MailBinds.SetEventMessage);

    // mailer.SendEvent, of a client's own onSend()
    internal static readonly JsClass<Mail.MailSendEvent> MailSendClass = new JsClass<Mail.MailSendEvent>("SendEvent", CoreBinds.EventClass)
        .Property("message", (vm, e) => e.Message is null ? JSValue.Null : vm.ToJs(e.Message), (vm, e, v) => MailBinds.SetMessage(vm, e.Message, m => e.Message = m!, v));

    internal static readonly JsClass<MailerRecordEvent> MailerRecordClass = new JsClass<MailerRecordEvent>("MailerRecordEvent", MailerClass)
        .Embedded("mailerEvent", () => MailerClass)
        .Value("record", e => e.Record, (e, v) => e.Record = Arg<Rec>(v))
        .Value("meta", e => e.Meta, (e, v) => e.Meta = v as Dictionary<string, object?> ?? []);

    /// <summary>Makes sure the classes above are registered.</summary>
    public static void Init()
    {
        GC.KeepAlive(RequestEventClass);
        Tags(RecordRequestClass);
        Tags(RecordsListRequestClass);
        Tags(RecordAuthRequestClass);
        Tags(AuthWithPasswordClass);
        Tags(AuthWithOAuth2Class);
        Tags(AuthRefreshClass);
        Tags(CreateOtpClass);
        Tags(AuthWithOtpClass);
        Tags(EmailFlowClass);
        Tags(FileTokenClass);
        Tags(FileDownloadClass);
        Tags(ModelEventClass);
        Tags(RecordEventClass);
        Tags(CollectionEventClass);
        Tags(RecordEnrichClass);
        Tags(MailerRecordClass);
        CollectionRequestClass.Method("tags", 0, (c, e) => c.Return(e.Collection.HookTags.Reverse().Where(t => t.Length > 0).ToList()));
    }

    // Go's Tags(): what a tagged hook's handlers are chosen by
    static void Tags<T>(JsClass<T> cls) where T : IHookTagger => cls.Method("tags", 0, (c, e) =>
        // a request event about a collection has its id before its name (Go's baseCollectionEventData), a record the other way
        c.Return(e is RequestEvent and not FileTokenRequestEvent ? e.Tags.Reverse().ToList() : e.Tags.ToList()));

    // ---- helpers ------------------------------------------------------------------------------------------------------

    static T Arg<T>(object? v) where T : class =>
        (v is IJsProxy p ? p.Target : v) as T ?? throw new JsErrorException(JsErrorKind.TypeError, "expects a " + typeof(T).Name);

    static T? ArgOrNull<T>(object? v) where T : class => v is null ? null : Arg<T>(v);

    static SliceKind RecordList => s_recordList ??= SliceKind.Of("*core.Record", v => (v is IJsProxy p ? p.Target : v) as Rec);
    static SliceKind CollectionList => s_collectionList ??= SliceKind.Of("*core.Collection", v => v as Collection);
    static SliceKind? s_recordList, s_collectionList;

    static List<Rec> Records(object? v) => v is System.Collections.IEnumerable items and not string
        ? items.Cast<object?>().Select(Arg<Rec>).ToList()
        : [];

    static List<Collection> Collections(object? v) => v is System.Collections.IEnumerable items and not string
        ? items.Cast<object?>().Select(Arg<Collection>).ToList()
        : [];

    // A JS array of objects as Go's []map[string]any.
    static List<Dictionary<string, object?>> Maps(object? v) => v is System.Collections.IEnumerable items and not string
        ? items.Cast<object?>().Select(x => x as Dictionary<string, object?> ?? throw new JsErrorException(JsErrorKind.TypeError, "expects an array of objects")).ToList()
        : [];

    static object? Plain(JsonNode? node)
    {
        if (node is null) return null;
        using var doc = Json.Parse(Json.Write(node));
        return GoCast.Plain(doc.RootElement.Clone());
    }

    static JsonNode? Node(object? v) => v is null ? null : GoJsonWriter.TryMarshal(v) is { } json ? JsonNode.Parse(json, documentOptions: Json.DeepOptions) : null;
}
