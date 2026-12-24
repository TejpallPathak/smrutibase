using System.Text.Json;
using System.Text.Json.Nodes;
using SmrutiBase.OAuth2;

namespace SmrutiBase;

// The auth request events (PocketBase's core.Record*Request events in core/events.go). Each one is fired inside its
// route after the route's own checks; the route's default action (the sign-in answer, the e-mail, the save) runs once
// the handlers call e.Next(). Their tags are the collection's name and id.

/// <summary>
/// Any sign-in answer (PocketBase's <c>core.RecordAuthRequestEvent</c>): password, OTP, OAuth2, auth refresh and
/// impersonate. Fired after the collection's authRule passed; the default action checks MFA and writes the record,
/// the token and <see cref="Meta"/>.
/// </summary>
public sealed class RecordAuthRequestEvent : RequestEvent, IHookTagger
{
    private readonly byte[]? _metaRaw;
    private JsonNode? _meta;
    private bool _metaRead;

    internal RecordAuthRequestEvent(RequestEvent request, Collection collection, Rec record, string token, byte[]? meta, string authMethod) : base(request)
    {
        Collection = collection;
        Record = record;
        Token = token;
        _metaRaw = meta;
        AuthMethod = authMethod;
    }

    public Collection Collection { get; set; }

    public Rec Record { get; set; }

    /// <summary>The token sent back to the client.</summary>
    public string Token { get; set; }

    /// <summary>The "meta" of the answer (the OAuth2 user and isNew for an OAuth2 sign-in; null otherwise).</summary>
    public JsonNode? Meta
    {
        get
        {
            if (!_metaRead) (_meta, _metaRead) = (_metaRaw is null ? null : JsonNode.Parse(_metaRaw, documentOptions: global::SmrutiBase.Json.DeepOptions), true);
            return _meta;
        }
        set => (_meta, _metaRead) = (value, true);
    }

    /// <summary>"password", "otp" or "oauth2" for a sign-in (MFA and the new-device alert use it); empty for auth refresh and impersonate.</summary>
    public string AuthMethod { get; set; }

    public IReadOnlyList<string> Tags => Collection.HookTags;

    // The meta as the default action writes it: the bytes it was built with, unless a handler read or set it.
    internal Action<Utf8JsonWriter>? MetaWriter =>
        _metaRead ? (_meta is not { } node ? null : w => node.WriteTo(w)) : _metaRaw is null ? null : w => w.WriteRawValue(_metaRaw, skipInputValidation: true);
}

/// <summary>
/// A password sign-in (PocketBase's <c>core.RecordAuthWithPasswordRequestEvent</c>), fired after the form's checks
/// and the record lookup. <see cref="Record"/> is null when no record has the identity; the default action then
/// fails with "Failed to authenticate.", as it does for a wrong password.
/// </summary>
public sealed class RecordAuthWithPasswordRequestEvent : RequestEvent, IHookTagger
{
    internal RecordAuthWithPasswordRequestEvent(RequestEvent request, Collection collection, Rec? record, string identity, string identityField, string password)
        : base(request)
    {
        Collection = collection;
        Record = record;
        Identity = identity;
        IdentityField = identityField;
        Password = password;
    }

    public Collection Collection { get; set; }

    public Rec? Record { get; set; }

    public string Identity { get; set; }

    /// <summary>The identity field the client asked for (empty: every identity field was tried).</summary>
    public string IdentityField { get; set; }

    public string Password { get; set; }

    public IReadOnlyList<string> Tags => Collection.HookTags;
}

/// <summary>
/// An OAuth2 sign-in (PocketBase's <c>core.RecordAuthWithOAuth2RequestEvent</c>), fired after the code exchange and
/// the record lookup. <see cref="Record"/> is null (and <see cref="IsNewRecord"/> true) when a new record will be
/// created from <see cref="CreateData"/> and the provider's user.
/// </summary>
public sealed class RecordAuthWithOAuth2RequestEvent : RequestEvent, IHookTagger
{
    private readonly JsonElement _createDataRaw;
    private JsonObject? _createData;
    private bool _createDataRead;

    internal RecordAuthWithOAuth2RequestEvent(RequestEvent request, Collection collection, string providerName, OAuth2User user, Rec? record, JsonElement createData, Provider provider)
        : base(request)
    {
        ProviderClient = provider;
        Collection = collection;
        ProviderName = providerName;
        OAuth2User = user;
        Record = record;
        IsNewRecord = record is null;
        _createDataRaw = createData;
    }

    public Collection Collection { get; set; }

    public string ProviderName { get; set; }

    /// <summary>The provider's client (PocketBase's ProviderClient), for scripts; the sign-in is done with it by now.</summary>
    internal Provider? ProviderClient { get; set; }

    /// <summary>The user the provider returned.</summary>
    public OAuth2User OAuth2User { get; set; }

    public Rec? Record { get; set; }

    /// <summary>The <c>createData</c> of the request: the values of a new record (null when none were sent).</summary>
    public JsonObject? CreateData
    {
        get
        {
            if (!_createDataRead)
                (_createData, _createDataRead) = (_createDataRaw.ValueKind == JsonValueKind.Object ? JsonNode.Parse(_createDataRaw.GetRawText(), documentOptions: global::SmrutiBase.Json.DeepOptions)!.AsObject() : null, true);
            return _createData;
        }
        set => (_createData, _createDataRead) = (value, true);
    }

    public bool IsNewRecord { get; set; }

    public IReadOnlyList<string> Tags => Collection.HookTags;

    // The createData as the default action reads it: the request's own value, unless a handler read or set it.
    internal JsonElement CreateDataElement =>
        !_createDataRead ? _createDataRaw : _createData is null ? default : global::SmrutiBase.Json.Parse(global::SmrutiBase.Json.Write(_createData)).RootElement.Clone();
}

/// <summary>The user an OAuth2 provider returned (PocketBase's <c>auth.AuthUser</c>).</summary>
public sealed class OAuth2User
{
    internal OAuth2User(AuthUser user) => Inner = user;

    internal AuthUser Inner { get; }

    public string Id { get => Inner.Id; set => Inner.Id = value ?? ""; }
    public string Name { get => Inner.Name; set => Inner.Name = value ?? ""; }
    public string Username { get => Inner.Username; set => Inner.Username = value ?? ""; }
    public string Email { get => Inner.Email; set => Inner.Email = value ?? ""; }
    public string AvatarUrl { get => Inner.AvatarUrl; set => Inner.AvatarUrl = value ?? ""; }
    /// <summary>PocketBase's deprecated AvatarUrl field, which only its JSON fills in.</summary>
    internal string LegacyAvatarUrl { get; set; } = "";
    public string AccessToken { get => Inner.AccessToken; set => Inner.AccessToken = value ?? ""; }
    public string RefreshToken { get => Inner.RefreshToken; set => Inner.RefreshToken = value ?? ""; }
    /// <summary>When the access token expires, as PocketBase writes it ("" when the provider gave no expiry).</summary>
    public string Expiry { get => Inner.Expiry; set => Inner.Expiry = value ?? ""; }
    /// <summary>The provider's own user object.</summary>
    public JsonElement RawUser => Inner.RawUser;
}

/// <summary>An auth refresh (PocketBase's <c>core.RecordAuthRefreshRequestEvent</c>); the default action makes a new token when the current one can be refreshed.</summary>
public sealed class RecordAuthRefreshRequestEvent : RequestEvent, IHookTagger
{
    internal RecordAuthRefreshRequestEvent(RequestEvent request, Collection collection, Rec record) : base(request)
    {
        Collection = collection;
        Record = record;
    }

    public Collection Collection { get; set; }

    public Rec Record { get; set; }

    public IReadOnlyList<string> Tags => Collection.HookTags;
}

/// <summary>
/// An OTP request (PocketBase's <c>core.RecordCreateOTPRequestEvent</c>). <see cref="Record"/> is null for an unknown
/// email; the default action then answers with a random otpId. <see cref="Password"/> is the code to send.
/// </summary>
public sealed class RecordCreateOTPRequestEvent : RequestEvent, IHookTagger
{
    internal RecordCreateOTPRequestEvent(RequestEvent request, Collection collection, Rec? record, string password) : base(request)
    {
        Collection = collection;
        Record = record;
        Password = password;
    }

    public Collection Collection { get; set; }

    public Rec? Record { get; set; }

    public string Password { get; set; }

    public IReadOnlyList<string> Tags => Collection.HookTags;
}

/// <summary>An OTP sign-in (PocketBase's <c>core.RecordAuthWithOTPRequestEvent</c>), fired once the OTP and its code were checked.</summary>
public sealed class RecordAuthWithOTPRequestEvent : RequestEvent, IHookTagger
{
    internal RecordAuthWithOTPRequestEvent(RequestEvent request, Collection collection, Rec record, Rec otp) : base(request)
    {
        Collection = collection;
        Record = record;
        OTP = otp;
    }

    public Collection Collection { get; set; }

    public Rec Record { get; set; }

    /// <summary>The used OTP (a record of <c>_otps</c>); the default action deletes it.</summary>
    public Rec OTP { get; set; }

    public IReadOnlyList<string> Tags => Collection.HookTags;
}

/// <summary>The e-mail flow events about one record (request or confirm a password reset, a verification or an email change).</summary>
public abstract class RecordEmailFlowRequestEvent : RequestEvent, IHookTagger
{
    private protected RecordEmailFlowRequestEvent(RequestEvent request, Collection collection, Rec record) : base(request)
    {
        Collection = collection;
        Record = record;
    }

    public Collection Collection { get; set; }

    public Rec Record { get; set; }

    public IReadOnlyList<string> Tags => Collection.HookTags;
}

/// <summary>A password reset request for a known address (PocketBase's <c>core.RecordRequestPasswordResetRequestEvent</c>); the default action sends the e-mail in the background.</summary>
public sealed class RecordRequestPasswordResetRequestEvent : RecordEmailFlowRequestEvent
{
    internal RecordRequestPasswordResetRequestEvent(RequestEvent request, Collection collection, Rec record) : base(request, collection, record) { }
}

/// <summary>A password reset confirmation with a valid token (PocketBase's <c>core.RecordConfirmPasswordResetRequestEvent</c>); the default action saves the new password.</summary>
public sealed class RecordConfirmPasswordResetRequestEvent : RecordEmailFlowRequestEvent
{
    internal RecordConfirmPasswordResetRequestEvent(RequestEvent request, Collection collection, Rec record) : base(request, collection, record) { }
}

/// <summary>A verification request for a known address (PocketBase's <c>core.RecordRequestVerificationRequestEvent</c>); the default action sends the e-mail unless the record is verified.</summary>
public sealed class RecordRequestVerificationRequestEvent : RecordEmailFlowRequestEvent
{
    internal RecordRequestVerificationRequestEvent(RequestEvent request, Collection collection, Rec record) : base(request, collection, record) { }
}

/// <summary>A verification confirmation with a valid token (PocketBase's <c>core.RecordConfirmVerificationRequestEvent</c>); the default action marks the record verified.</summary>
public sealed class RecordConfirmVerificationRequestEvent : RecordEmailFlowRequestEvent
{
    internal RecordConfirmVerificationRequestEvent(RequestEvent request, Collection collection, Rec record) : base(request, collection, record) { }
}

/// <summary>An email change request by the signed-in record (PocketBase's <c>core.RecordRequestEmailChangeRequestEvent</c>); the default action e-mails the new address.</summary>
public sealed class RecordRequestEmailChangeRequestEvent : RecordEmailFlowRequestEvent
{
    internal RecordRequestEmailChangeRequestEvent(RequestEvent request, Collection collection, Rec record, string newEmail) : base(request, collection, record) =>
        NewEmail = newEmail;

    public string NewEmail { get; set; }
}

/// <summary>An email change confirmation with a valid token and password (PocketBase's <c>core.RecordConfirmEmailChangeRequestEvent</c>); the default action saves the new address.</summary>
public sealed class RecordConfirmEmailChangeRequestEvent : RecordEmailFlowRequestEvent
{
    internal RecordConfirmEmailChangeRequestEvent(RequestEvent request, Collection collection, Rec record, string newEmail) : base(request, collection, record) =>
        NewEmail = newEmail;

    public string NewEmail { get; set; }
}
