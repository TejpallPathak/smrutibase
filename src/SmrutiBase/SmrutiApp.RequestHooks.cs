namespace SmrutiBase;

// The serve hook and the request hooks (PocketBase's OnServe and On*Request hooks in core/app.go). A request hook
// runs inside its route, after the route's middlewares and its access checks; the default action (the save, say)
// runs once the handlers call e.Next():
//
//     app.OnRecordCreateRequest("orders").BindFunc(async e => { e.Record.Set("status", "new"); await e.Next(); });
//     app.OnServe().BindFunc(se => { se.Router.Get("/hello", e => e.String(200, "hi")); return se.Next(); });
public sealed partial class SmrutiApp
{
    private readonly Hook<ServeEvent> _onServe = new();
    private readonly Hook<RecordsListRequestEvent> _onRecordsListRequest = new();
    private readonly Hook<RecordRequestEvent> _onRecordViewRequest = new();
    private readonly Hook<RecordRequestEvent> _onRecordCreateRequest = new();
    private readonly Hook<RecordRequestEvent> _onRecordUpdateRequest = new();
    private readonly Hook<RecordRequestEvent> _onRecordDeleteRequest = new();

    /// <summary>Runs when <c>serve</c> starts: add routes and middlewares to <c>e.Router</c>. The server listens once <c>e.Next()</c> runs.</summary>
    public Hook<ServeEvent> OnServe() => _onServe;

    /// <summary>Runs for a records list request, after the rules and the query; the answer is written once <c>e.Next()</c> runs. Tags: the collection's name or id.</summary>
    public TaggedHook<RecordsListRequestEvent> OnRecordsListRequest(params string[] tags) => new(_onRecordsListRequest, tags);

    /// <summary>Runs for a record view request, after the view rule; the answer is written once <c>e.Next()</c> runs. Tags: the collection's name or id.</summary>
    public TaggedHook<RecordRequestEvent> OnRecordViewRequest(params string[] tags) => new(_onRecordViewRequest, tags);

    /// <summary>Runs for a record create request, after the body is loaded and the create rule passed; the record is saved once <c>e.Next()</c> runs. Tags: the collection's name or id.</summary>
    public TaggedHook<RecordRequestEvent> OnRecordCreateRequest(params string[] tags) => new(_onRecordCreateRequest, tags);

    /// <summary>Runs for a record update request, after the body is loaded and the update rule passed; the record is saved once <c>e.Next()</c> runs. Tags: the collection's name or id.</summary>
    public TaggedHook<RecordRequestEvent> OnRecordUpdateRequest(params string[] tags) => new(_onRecordUpdateRequest, tags);

    /// <summary>Runs for a record delete request, after the delete rule; the record is deleted once <c>e.Next()</c> runs. Tags: the collection's name or id.</summary>
    public TaggedHook<RecordRequestEvent> OnRecordDeleteRequest(params string[] tags) => new(_onRecordDeleteRequest, tags);

    internal Hook<ServeEvent> ServeHook => _onServe;
    internal Hook<RecordsListRequestEvent> RecordsListRequestHook => _onRecordsListRequest;
    internal Hook<RecordRequestEvent> RecordViewRequestHook => _onRecordViewRequest;
    internal Hook<RecordRequestEvent> RecordCreateRequestHook => _onRecordCreateRequest;
    internal Hook<RecordRequestEvent> RecordUpdateRequestHook => _onRecordUpdateRequest;
    internal Hook<RecordRequestEvent> RecordDeleteRequestHook => _onRecordDeleteRequest;

    // ---- auth requests ----

    internal readonly Hook<RecordAuthRequestEvent> RecordAuthRequestHook = new();
    internal readonly Hook<RecordAuthWithPasswordRequestEvent> RecordAuthWithPasswordRequestHook = new();
    internal readonly Hook<RecordAuthWithOAuth2RequestEvent> RecordAuthWithOAuth2RequestHook = new();
    internal readonly Hook<RecordAuthRefreshRequestEvent> RecordAuthRefreshRequestHook = new();
    internal readonly Hook<RecordRequestPasswordResetRequestEvent> RecordRequestPasswordResetRequestHook = new();
    internal readonly Hook<RecordConfirmPasswordResetRequestEvent> RecordConfirmPasswordResetRequestHook = new();
    internal readonly Hook<RecordRequestVerificationRequestEvent> RecordRequestVerificationRequestHook = new();
    internal readonly Hook<RecordConfirmVerificationRequestEvent> RecordConfirmVerificationRequestHook = new();
    internal readonly Hook<RecordRequestEmailChangeRequestEvent> RecordRequestEmailChangeRequestHook = new();
    internal readonly Hook<RecordConfirmEmailChangeRequestEvent> RecordConfirmEmailChangeRequestHook = new();
    internal readonly Hook<RecordCreateOTPRequestEvent> RecordRequestOTPRequestHook = new();
    internal readonly Hook<RecordAuthWithOTPRequestEvent> RecordAuthWithOTPRequestHook = new();

    /// <summary>Runs for every sign-in answer (password, OTP, OAuth2, auth refresh, impersonate), after the collection's authRule; MFA and the answer follow once <c>e.Next()</c> runs. Tags: the collection's name or id.</summary>
    public TaggedHook<RecordAuthRequestEvent> OnRecordAuthRequest(params string[] tags) => new(RecordAuthRequestHook, tags);

    /// <summary>Runs for a password sign-in, after the record lookup (<c>e.Record</c> is null for an unknown identity); the password is checked once <c>e.Next()</c> runs.</summary>
    public TaggedHook<RecordAuthWithPasswordRequestEvent> OnRecordAuthWithPasswordRequest(params string[] tags) => new(RecordAuthWithPasswordRequestHook, tags);

    /// <summary>Runs for an OAuth2 sign-in, after the code exchange and the record lookup; the record is linked or created once <c>e.Next()</c> runs.</summary>
    public TaggedHook<RecordAuthWithOAuth2RequestEvent> OnRecordAuthWithOAuth2Request(params string[] tags) => new(RecordAuthWithOAuth2RequestHook, tags);

    /// <summary>Runs for an auth refresh; the new token is made once <c>e.Next()</c> runs.</summary>
    public TaggedHook<RecordAuthRefreshRequestEvent> OnRecordAuthRefreshRequest(params string[] tags) => new(RecordAuthRefreshRequestHook, tags);

    /// <summary>Runs for a password reset request for a known address; the e-mail goes out once <c>e.Next()</c> runs.</summary>
    public TaggedHook<RecordRequestPasswordResetRequestEvent> OnRecordRequestPasswordResetRequest(params string[] tags) => new(RecordRequestPasswordResetRequestHook, tags);

    /// <summary>Runs for a password reset confirmation with a valid token; the password is saved once <c>e.Next()</c> runs.</summary>
    public TaggedHook<RecordConfirmPasswordResetRequestEvent> OnRecordConfirmPasswordResetRequest(params string[] tags) => new(RecordConfirmPasswordResetRequestHook, tags);

    /// <summary>Runs for a verification request for a known address; the e-mail goes out once <c>e.Next()</c> runs.</summary>
    public TaggedHook<RecordRequestVerificationRequestEvent> OnRecordRequestVerificationRequest(params string[] tags) => new(RecordRequestVerificationRequestHook, tags);

    /// <summary>Runs for a verification confirmation with a valid token; the record is marked verified once <c>e.Next()</c> runs.</summary>
    public TaggedHook<RecordConfirmVerificationRequestEvent> OnRecordConfirmVerificationRequest(params string[] tags) => new(RecordConfirmVerificationRequestHook, tags);

    /// <summary>Runs for an email change request; the e-mail to the new address goes out once <c>e.Next()</c> runs.</summary>
    public TaggedHook<RecordRequestEmailChangeRequestEvent> OnRecordRequestEmailChangeRequest(params string[] tags) => new(RecordRequestEmailChangeRequestHook, tags);

    /// <summary>Runs for an email change confirmation; the new address is saved once <c>e.Next()</c> runs.</summary>
    public TaggedHook<RecordConfirmEmailChangeRequestEvent> OnRecordConfirmEmailChangeRequest(params string[] tags) => new(RecordConfirmEmailChangeRequestHook, tags);

    /// <summary>Runs for an OTP request (<c>e.Record</c> is null for an unknown address); the OTP is saved and e-mailed once <c>e.Next()</c> runs.</summary>
    public TaggedHook<RecordCreateOTPRequestEvent> OnRecordRequestOTPRequest(params string[] tags) => new(RecordRequestOTPRequestHook, tags);

    /// <summary>Runs for an OTP sign-in once the code was checked; the OTP is used up and the answer written once <c>e.Next()</c> runs.</summary>
    public TaggedHook<RecordAuthWithOTPRequestEvent> OnRecordAuthWithOTPRequest(params string[] tags) => new(RecordAuthWithOTPRequestHook, tags);

    // ---- collections, settings, files, realtime and batch requests ----

    internal readonly Hook<CollectionsListRequestEvent> CollectionsListRequestHook = new();
    internal readonly Hook<CollectionRequestEvent> CollectionViewRequestHook = new();
    internal readonly Hook<CollectionRequestEvent> CollectionCreateRequestHook = new();
    internal readonly Hook<CollectionRequestEvent> CollectionUpdateRequestHook = new();
    internal readonly Hook<CollectionRequestEvent> CollectionDeleteRequestHook = new();
    internal readonly Hook<CollectionsImportRequestEvent> CollectionsImportRequestHook = new();
    internal readonly Hook<SettingsListRequestEvent> SettingsListRequestHook = new();
    internal readonly Hook<SettingsUpdateRequestEvent> SettingsUpdateRequestHook = new();
    internal readonly Hook<FileTokenRequestEvent> FileTokenRequestHook = new();
    internal readonly Hook<FileDownloadRequestEvent> FileDownloadRequestHook = new();
    internal readonly Hook<RealtimeConnectRequestEvent> RealtimeConnectRequestHook = new();
    internal readonly Hook<RealtimeMessageEvent> RealtimeMessageSendHook = new();
    internal readonly Hook<RealtimeSubscribeRequestEvent> RealtimeSubscribeRequestHook = new();
    internal readonly Hook<BatchRequestEvent> BatchRequestHook = new();

    /// <summary>Runs for a collections list request, after the query; the answer is written once <c>e.Next()</c> runs.</summary>
    public Hook<CollectionsListRequestEvent> OnCollectionsListRequest() => CollectionsListRequestHook;

    /// <summary>Runs for a collection view request; the answer is written once <c>e.Next()</c> runs.</summary>
    public Hook<CollectionRequestEvent> OnCollectionViewRequest() => CollectionViewRequestHook;

    /// <summary>Runs for a collection create request, after the body is loaded into <c>e.Collection</c>; it is saved once <c>e.Next()</c> runs.</summary>
    public Hook<CollectionRequestEvent> OnCollectionCreateRequest() => CollectionCreateRequestHook;

    /// <summary>Runs for a collection update request, after the body is loaded into <c>e.Collection</c>; it is saved once <c>e.Next()</c> runs.</summary>
    public Hook<CollectionRequestEvent> OnCollectionUpdateRequest() => CollectionUpdateRequestHook;

    /// <summary>Runs for a collection delete request; it is deleted once <c>e.Next()</c> runs.</summary>
    public Hook<CollectionRequestEvent> OnCollectionDeleteRequest() => CollectionDeleteRequestHook;

    /// <summary>Runs for a collections import, after the form checks; the collections are imported once <c>e.Next()</c> runs.</summary>
    public Hook<CollectionsImportRequestEvent> OnCollectionsImportRequest() => CollectionsImportRequestHook;

    /// <summary>Runs for a settings request; the answer (without secrets) is written once <c>e.Next()</c> runs.</summary>
    public Hook<SettingsListRequestEvent> OnSettingsListRequest() => SettingsListRequestHook;

    /// <summary>Runs for a settings update, with the request applied to <c>e.NewSettings</c>; they are saved once <c>e.Next()</c> runs.</summary>
    public Hook<SettingsUpdateRequestEvent> OnSettingsUpdateRequest() => SettingsUpdateRequestHook;

    /// <summary>Runs for a file token request; the token is written once <c>e.Next()</c> runs. Tags: the signed-in record's collection name or id.</summary>
    public TaggedHook<FileTokenRequestEvent> OnFileTokenRequest(params string[] tags) => new(FileTokenRequestHook, tags);

    /// <summary>Runs for a file download, after the access checks and the thumb; the file is served once <c>e.Next()</c> runs. Tags: the collection's name or id.</summary>
    public TaggedHook<FileDownloadRequestEvent> OnFileDownloadRequest(params string[] tags) => new(FileDownloadRequestHook, tags);

    /// <summary>Runs when a realtime (SSE) connection starts; the client is registered and served once <c>e.Next()</c> runs, until the connection ends.</summary>
    public Hook<RealtimeConnectRequestEvent> OnRealtimeConnectRequest() => RealtimeConnectRequestHook;

    /// <summary>Runs for every message to a realtime client, PB_CONNECT included; the message is written once <c>e.Next()</c> runs.</summary>
    public Hook<RealtimeMessageEvent> OnRealtimeMessageSend() => RealtimeMessageSendHook;

    /// <summary>Runs for a realtime subscriptions update; the client's subscriptions are replaced once <c>e.Next()</c> runs.</summary>
    public Hook<RealtimeSubscribeRequestEvent> OnRealtimeSubscribeRequest() => RealtimeSubscribeRequestHook;

    /// <summary>Runs for a batch request once its items passed the checks; they run in one transaction once <c>e.Next()</c> runs.</summary>
    public Hook<BatchRequestEvent> OnBatchRequest() => BatchRequestHook;
}
