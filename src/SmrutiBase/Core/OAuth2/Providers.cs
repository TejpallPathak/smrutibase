using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using static SmrutiBase.OAuth2.GoType;

namespace SmrutiBase.OAuth2;

/// <summary>The user a provider returned, PocketBase's auth.AuthUser (the "meta" of the sign-in response).</summary>
internal sealed class AuthUser
{
    public string Id = "", Name = "", Username = "", Email = "", AvatarUrl = "", AccessToken = "", RefreshToken = "", Expiry = "";
    /// <summary>The provider's response (an object; null or Undefined is written as {}).</summary>
    public JsonElement RawUser;
    /// <summary>Members added to the raw user (Instagram's token permissions): a JsonElement, long, double or string.</summary>
    public List<(string Name, object Value)> RawAdded = [];

    /// <summary>The meta object of the response: the user's fields (keys sorted) plus isNew.</summary>
    public void WriteMeta(Utf8JsonWriter w, bool isNew)
    {
        w.WriteStartObject();
        w.WriteString("accessToken", AccessToken);
        w.WriteString("avatarURL", AvatarUrl);
        w.WriteString("avatarUrl", AvatarUrl);
        w.WriteString("email", Email);
        w.WriteString("expiry", Expiry);
        w.WriteString("id", Id);
        w.WriteBoolean("isNew", isNew);
        w.WriteString("name", Name);
        w.WritePropertyName("rawUser");
        if (RawAdded.Count == 0 && RawUser.ValueKind == JsonValueKind.Object) GoJson.WriteValue(w, RawUser);
        else
        {
            // merge the added members in, sorted with the rest
            var members = new SortedDictionary<string, object>(StringComparer.Ordinal);
            if (RawUser.ValueKind == JsonValueKind.Object)
                foreach (var p in RawUser.EnumerateObject()) members[p.Name] = p.Value;
            foreach (var (name, value) in RawAdded) members[name] = value;
            w.WriteStartObject();
            foreach (var (name, value) in members)
            {
                w.WritePropertyName(name);
                switch (value)
                {
                    case JsonElement e: GoJson.WriteValue(w, e); break;
                    case long l: w.WriteNumberValue(l); break;
                    case double d: w.WriteRawValue(GoFloat.Json(d), skipInputValidation: true); break;
                    default: w.WriteStringValue(value.ToString()); break;
                }
            }
            w.WriteEndObject();
        }
        w.WriteString("refreshToken", RefreshToken);
        w.WriteString("username", Username);
        w.WriteEndObject();
    }
}

/// <summary>A provider's defaults and how it reads the user, one entry per PocketBase provider.</summary>
internal sealed record ProviderDef(
    bool Pkce, string[] Scopes, string AuthUrl, string TokenUrl, string UserInfoUrl,
    Func<Provider, OAuth2Token, CancellationToken, Task<AuthUser>> Fetch,
    Func<Provider, OAuth2Token, CancellationToken, Task<byte[]>>? Raw = null);

/// <summary>
/// A configured provider, ready to use (PocketBase's OAuth2ProviderConfig.InitProvider): the defaults of its type,
/// overridden by the collection's non-empty settings.
/// </summary>
internal sealed class Provider
{
    public string Name = "", ClientId = "", ClientSecret = "", AuthUrl = "", TokenUrl = "", UserInfoUrl = "", DisplayName = "", RedirectUrl = "";
    public bool Pkce;
    public List<string> Scopes = [];
    /// <summary>The "extra" settings object (Undefined when not set).</summary>
    public JsonElement Extra;
    public ProviderDef Def = null!;
    /// <summary>The context a script gave the client (setContext), or the sign-in's own.</summary>
    public GoContext Context = GoContext.Background;

    public static Provider? Init(OAuth2Provider config)
    {
        if (!Providers.Defs.TryGetValue(config.Name, out var def)) return null;
        var p = new Provider
        {
            Name = config.Name, Def = def, Pkce = def.Pkce, Scopes = [.. def.Scopes],
            AuthUrl = def.AuthUrl, TokenUrl = def.TokenUrl, UserInfoUrl = def.UserInfoUrl,
            DisplayName = ProviderLogos.DisplayName(config.Name),
        };
        if (config.ClientId.Length > 0) p.ClientId = config.ClientId;
        if (config.ClientSecret.Length > 0) p.ClientSecret = config.ClientSecret;
        if (config.AuthUrl.Length > 0) p.AuthUrl = config.AuthUrl;
        if (config.UserInfoUrl.Length > 0) p.UserInfoUrl = config.UserInfoUrl;
        if (config.TokenUrl.Length > 0) p.TokenUrl = config.TokenUrl;
        if (config.DisplayName.Length > 0) p.DisplayName = config.DisplayName;
        if (config.Pkce is { } pkce) p.Pkce = pkce;
        if (config.Extra is { } extra)
        {
            try { p.SetExtra(GoJson.ParseV1(Encoding.UTF8.GetBytes(extra))); }
            catch (GoJsonException) { p.Extra = default; }
        }
        return p;
    }

    /// <summary>The provider's SetExtra. Microsoft's adds the "openid" scope, which an id_token email claim needs.</summary>
    public void SetExtra(JsonElement extra)
    {
        Extra = extra;
        if (Def == Providers.Microsoft && Providers.CastString(GoJson.At(extra, "idTokenEmailClaim")).Length > 0 && !Scopes.Contains("openid")) Scopes = [.. Scopes, "openid"];
    }

    public Task<AuthUser> FetchAuthUserAsync(OAuth2Token token, CancellationToken ct) => Def.Fetch(this, token, ct);

    /// <summary>The provider's FetchRawUserInfo: its own request, or BaseProvider's.</summary>
    public Task<byte[]> FetchRawAsync(OAuth2Token token, CancellationToken ct) => Def.Raw is { } raw ? raw(this, token, ct) : FetchRawUserInfoAsync(token, ct);

    /// <summary>BaseProvider.FetchRawUserInfo: a GET of the userinfo URL with the token; a status of 400 or more fails.</summary>
    public Task<byte[]> FetchRawUserInfoAsync(OAuth2Token token, CancellationToken ct, Action<HttpRequestMessage>? setup = null, HttpMethod? method = null)
    {
        var req = new HttpRequestMessage(method ?? HttpMethod.Get, UserInfoUrl);
        setup?.Invoke(req);
        return SendRawUserInfoAsync(req, token, ct);
    }

    private async Task<byte[]> SendRawUserInfoAsync(HttpRequestMessage req, OAuth2Token token, CancellationToken ct)
    {
        using var owned = req;
        if (!Uri.TryCreate(UserInfoUrl, UriKind.Absolute, out _)) throw new OAuth2Exception($"{OAuth2Client.Op(req)} \"{UserInfoUrl}\": unsupported protocol scheme \"\"");
        var res = await OAuth2Client.SendWithTokenAsync(this, token, req, ct);
        if (res.Status >= 400)
            throw new OAuth2Exception($"failed to fetch OAuth2 user profile via {UserInfoUrl} ({res.Status}):\n{Encoding.UTF8.GetString(res.Body)}");
        return res.Body;
    }

    /// <summary>A GET with the token to any URL (the e-mail lists of GitHub, Gitea, Gitee and Bitbucket).</summary>
    public async Task<OAuth2Client.Response> GetWithTokenAsync(string url, OAuth2Token token, CancellationToken ct)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out _)) throw new OAuth2Exception($"Get \"{url}\": unsupported protocol scheme \"\"");
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        return await OAuth2Client.SendWithTokenAsync(this, token, req, ct);
    }
}

/// <summary>
/// PocketBase's providers (tools/auth): defaults and the user mapping of each, ported from its Go code. Responses
/// are decoded as Go's json v2 decodes them into the provider's struct (see <see cref="GoType"/>), so a value of
/// the wrong type anywhere in the struct fails the sign-in as it does in PocketBase.
/// </summary>
internal static class Providers
{
    // Decodes the response into rawUser (map[string]any) and the provider's struct, in that order.
    private static JsonElement Decode(byte[] data, GoType shape)
    {
        try
        {
            var root = GoJson.ParseV2(data);
            GoJson.CheckMap(root);
            GoJson.Check(root, shape);
            return root;
        }
        catch (GoJsonException ex) { throw new OAuth2Exception(ex.Message); }
    }

    // A provider that has no user names: one is made from the name that people see (PocketBase's toUsername).
    private static void Named(AuthUser u, string name) => (u.Name, u.Username) = (name, Inflector.Slugify(name, ""));

    private static AuthUser NewUser(JsonElement raw, OAuth2Token t) => new()
    {
        RawUser = raw, AccessToken = t.AccessToken, RefreshToken = t.RefreshToken, Expiry = t.ExpiryText,
    };

    private static string Int(JsonElement e, params string[] path) => GoJson.Int(e, path).ToString(CultureInfo.InvariantCulture);

    /// <summary>spf13/cast.ToString of a decoded JSON value ("" for objects, arrays and null).</summary>
    public static string CastString(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.String => e.GetString()!,
        JsonValueKind.Number => e.TryGetDouble(out var d) ? GoFloat.F(d) : "",
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        _ => "",
    };

    /// <summary>spf13/cast.ToStringSlice of a decoded JSON value: an array of scalars, or a string split on spaces.</summary>
    private static List<string> CastStringSlice(JsonElement e)
    {
        switch (e.ValueKind)
        {
            case JsonValueKind.Array:
                var list = new List<string>();
                foreach (var item in e.EnumerateArray())
                {
                    if (item.ValueKind is JsonValueKind.Object or JsonValueKind.Array) return [];
                    list.Add(CastString(item));
                }
                return list;
            case JsonValueKind.String:
                return [.. e.GetString()!.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)];
            default:
                return [];
        }
    }

    // ---- shared e-mail lookups ----

    private static readonly GoType EmailList = Slice(Struct(("email", Str), ("verified", Bool), ("primary", Bool)));

    /// <summary>GitHub's and Gitea's fetchVerifiedPrimaryEmail: 401/403/404 mean no email.</summary>
    private static async Task<string> VerifiedPrimaryEmail(Provider p, OAuth2Token t, CancellationToken ct)
    {
        var res = await p.GetWithTokenAsync(p.UserInfoUrl + "/emails", t, ct);
        if (res.Status is 401 or 403 or 404) return "";
        JsonElement root;
        try
        {
            root = GoJson.ParseV2(res.Body);
            GoJson.Check(root, EmailList);
        }
        catch (GoJsonException ex) { throw new OAuth2Exception(ex.Message); }
        if (root.ValueKind != JsonValueKind.Array) return "";
        foreach (var item in root.EnumerateArray())
            if (GoJson.Bool(item, "verified") && GoJson.Bool(item, "primary")) return GoJson.Str(item, "email");
        return "";
    }

    // ---- the providers ----

    private static async Task<AuthUser> Github(Provider p, OAuth2Token t, CancellationToken ct)
    {
        var d = Decode(await p.FetchRawUserInfoAsync(t, ct), Struct(("name", Str), ("login", Str), ("avatar_url", Str), ("id", GoType.Int)));
        var u = NewUser(d, t);
        u.Id = Int(d, "id"); u.Name = GoJson.Str(d, "name"); u.Username = GoJson.Str(d, "login"); u.AvatarUrl = GoJson.Str(d, "avatar_url");
        u.Email = await VerifiedPrimaryEmail(p, t, ct);
        return u;
    }

    private static async Task<AuthUser> Gitea(Provider p, OAuth2Token t, CancellationToken ct)
    {
        var d = Decode(await p.FetchRawUserInfoAsync(t, ct), Struct(("full_name", Str), ("login", Str), ("avatar_url", Str), ("id", GoType.Int), ("active", Bool)));
        if (!GoJson.Bool(d, "active")) throw new OAuth2Exception("user account is not active");
        var u = NewUser(d, t);
        u.Id = Int(d, "id"); u.Name = GoJson.Str(d, "full_name"); u.Username = GoJson.Str(d, "login"); u.AvatarUrl = GoJson.Str(d, "avatar_url");
        try { u.Email = await VerifiedPrimaryEmail(p, t, ct); }
        catch (OAuth2Exception ex) { throw new OAuth2Exception("failed to fetch primary email: " + ex.Message); }
        return u;
    }

    private static async Task<AuthUser> Gitee(Provider p, OAuth2Token t, CancellationToken ct)
    {
        var d = Decode(await p.FetchRawUserInfoAsync(t, ct), Struct(("login", Str), ("name", Str), ("email", Str), ("avatar_url", Str), ("id", GoType.Int)));
        var u = NewUser(d, t);
        u.Id = Int(d, "id"); u.Name = GoJson.Str(d, "name"); u.Username = GoJson.Str(d, "login"); u.AvatarUrl = GoJson.Str(d, "avatar_url");
        var email = GoJson.Str(d, "email");
        if (email.Length > 0 && Validators.IsEmail(email)) { u.Email = email; return u; }
        // fetchPrimaryEmail: a fixed URL; a response that doesn't decode means no email
        var res = await p.GetWithTokenAsync("https://gitee.com/api/v5/emails", t, ct);
        if (res.Status is 401 or 403 or 404) return u;
        try
        {
            var list = GoJson.ParseV2(res.Body);
            GoJson.Check(list, Slice(Struct(("email", Str), ("state", Str), ("scope", Slice(Str)))));
            if (list.ValueKind == JsonValueKind.Array)
                foreach (var item in list.EnumerateArray())
                    foreach (var scope in GoJson.Items(item, "scope"))
                        if (GoJson.Str(item, "state") == "confirmed" && scope.ValueKind == JsonValueKind.String && scope.GetString() == "primary" && Validators.IsEmail(GoJson.Str(item, "email")))
                        {
                            u.Email = GoJson.Str(item, "email");
                            return u;
                        }
        }
        catch (GoJsonException) { }
        return u;
    }

    private static async Task<AuthUser> Bitbucket(Provider p, OAuth2Token t, CancellationToken ct)
    {
        var d = Decode(await p.FetchRawUserInfoAsync(t, ct), Struct(("uuid", Str), ("username", Str), ("display_name", Str), ("account_status", Str),
            ("links", Struct(("avatar", Struct(("href", Str)))))));
        if (GoJson.Str(d, "account_status") != "active") throw new OAuth2Exception("the Bitbucket user is not active");
        var email = "";
        var res = await p.GetWithTokenAsync(p.UserInfoUrl + "/emails", t, ct);
        if (res.Status < 400)
        {
            JsonElement list;
            try
            {
                list = GoJson.ParseV2(res.Body);
                GoJson.Check(list, Struct(("values", Slice(Struct(("email", Str), ("is_primary", Bool), ("is_confirmed", Bool))))));
            }
            catch (GoJsonException ex) { throw new OAuth2Exception(ex.Message); }
            foreach (var v in GoJson.Items(list, "values"))
                if (GoJson.Bool(v, "is_primary") && GoJson.Bool(v, "is_confirmed")) { email = GoJson.Str(v, "email"); break; }
        }
        var u = NewUser(d, t);
        u.Id = GoJson.Str(d, "uuid"); u.Name = GoJson.Str(d, "display_name"); u.Username = GoJson.Str(d, "username");
        u.Email = email; u.AvatarUrl = GoJson.Str(d, "links", "avatar", "href");
        return u;
    }

    private static async Task<AuthUser> Box(Provider p, OAuth2Token t, CancellationToken ct)
    {
        var d = Decode(await p.FetchRawUserInfoAsync(t, ct), Struct(("id", Str), ("name", Str), ("login", Str), ("avatar_url", Str), ("status", Str)));
        if (GoJson.Str(d, "status") != "active") throw new OAuth2Exception($"Box user account is not active (status: \"{GoJson.Str(d, "status")}\")");
        var u = NewUser(d, t);
        u.Id = GoJson.Str(d, "id"); Named(u, GoJson.Str(d, "name")); u.AvatarUrl = GoJson.Str(d, "avatar_url"); u.Email = GoJson.Str(d, "login");
        return u;
    }

    private static async Task<AuthUser> Discord(Provider p, OAuth2Token t, CancellationToken ct)
    {
        var d = Decode(await p.FetchRawUserInfoAsync(t, ct), Struct(("id", Str), ("global_name", Str), ("username", Str), ("discriminator", Str),
            ("avatar", Str), ("email", Str), ("verified", Bool)));
        var u = NewUser(d, t);
        u.Id = GoJson.Str(d, "id");
        var avatar = GoJson.Str(d, "avatar");
        if (avatar.Length > 0) u.AvatarUrl = $"https://cdn.discordapp.com/avatars/{u.Id}/{avatar}.png";
        var name = GoJson.Str(d, "global_name");
        if (name.Length == 0)
        {
            name = GoJson.Str(d, "username");
            var disc = GoJson.Str(d, "discriminator");
            if (disc.Length > 0 && disc != "0") name += "#" + disc;
        }
        u.Name = name; u.Username = GoJson.Str(d, "username");
        if (GoJson.Bool(d, "verified")) u.Email = GoJson.Str(d, "email");
        return u;
    }

    private static async Task<AuthUser> Facebook(Provider p, OAuth2Token t, CancellationToken ct)
    {
        var d = Decode(await p.FetchRawUserInfoAsync(t, ct), Struct(("id", Str), ("name", Str), ("email", Str),
            ("picture", Struct(("data", Struct(("url", Str)))))));
        var u = NewUser(d, t);
        u.Id = GoJson.Str(d, "id"); Named(u, GoJson.Str(d, "name")); u.Email = GoJson.Str(d, "email"); u.AvatarUrl = GoJson.Str(d, "picture", "data", "url");
        return u;
    }

    private static async Task<AuthUser> Gitlab(Provider p, OAuth2Token t, CancellationToken ct)
    {
        var d = Decode(await p.FetchRawUserInfoAsync(t, ct), Struct(("name", Str), ("username", Str), ("email", Str), ("avatar_url", Str),
            ("confirmed_at", Str), ("id", GoType.Int)));
        var u = NewUser(d, t);
        u.Id = Int(d, "id"); u.Name = GoJson.Str(d, "name"); u.Username = GoJson.Str(d, "username"); u.AvatarUrl = GoJson.Str(d, "avatar_url");
        if (GoTime.ParseRfc3339(GoJson.Str(d, "confirmed_at")) is { } confirmed && confirmed != GoTime.Zero) u.Email = GoJson.Str(d, "email");
        return u;
    }

    private static async Task<AuthUser> Google(Provider p, OAuth2Token t, CancellationToken ct)
    {
        var d = Decode(await p.FetchRawUserInfoAsync(t, ct), Struct(("sub", Str), ("name", Str), ("picture", Str), ("email", Str), ("email_verified", Bool)));
        var u = NewUser(d, t);
        u.Id = GoJson.Str(d, "sub"); Named(u, GoJson.Str(d, "name")); u.AvatarUrl = GoJson.Str(d, "picture");
        if (GoJson.Bool(d, "email_verified")) u.Email = GoJson.Str(d, "email");
        return u;
    }

    private static async Task<AuthUser> Instagram(Provider p, OAuth2Token t, CancellationToken ct)
    {
        var data = await p.FetchRawUserInfoAsync(t, ct);
        JsonElement raw;
        try { raw = GoJson.ParseV2(data); GoJson.CheckMap(raw); }
        catch (GoJsonException ex) { throw new OAuth2Exception(ex.Message); }
        var added = new List<(string, object)>();
        if (GoJson.At(raw, "permissions").ValueKind == JsonValueKind.Undefined && t.Extra("permissions") is { } permissions)
            added.Add(("permissions", permissions));
        var d = Decode(data, Struct(("user_id", Str), ("name", Str), ("username", Str), ("profile_picture_url", Str)));
        var u = NewUser(d, t);
        u.RawAdded = added;
        u.Id = GoJson.Str(d, "user_id"); u.Username = GoJson.Str(d, "username"); u.Name = GoJson.Str(d, "name"); u.AvatarUrl = GoJson.Str(d, "profile_picture_url");
        return u;
    }

    private static async Task<AuthUser> Kakao(Provider p, OAuth2Token t, CancellationToken ct)
    {
        var d = Decode(await p.FetchRawUserInfoAsync(t, ct), Struct(
            ("properties", Struct(("nickname", Str), ("profile_image", Str))),
            ("kakao_account", Struct(("email", Str), ("is_email_verified", Bool), ("is_email_valid", Bool))),
            ("id", GoType.Int)));
        var u = NewUser(d, t);
        u.Id = Int(d, "id"); u.Username = GoJson.Str(d, "properties", "nickname"); u.AvatarUrl = GoJson.Str(d, "properties", "profile_image");
        if (GoJson.Bool(d, "kakao_account", "is_email_valid") && GoJson.Bool(d, "kakao_account", "is_email_verified")) u.Email = GoJson.Str(d, "kakao_account", "email");
        return u;
    }

    private static async Task<AuthUser> Lark(Provider p, OAuth2Token t, CancellationToken ct)
    {
        var d = Decode(await p.FetchRawUserInfoAsync(t, ct), Struct(("data", Struct(("union_id", Str), ("name", Str), ("avatar_url", Str)))));
        var u = NewUser(d, t);
        u.Id = GoJson.Str(d, "data", "union_id"); Named(u, GoJson.Str(d, "data", "name")); u.AvatarUrl = GoJson.Str(d, "data", "avatar_url");
        return u;
    }

    private static Action<HttpRequestMessage> GraphQl(string query) => req =>
    {
        req.Content = new ByteArrayContent(Encoding.UTF8.GetBytes(query));
        req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
    };

    private static Task<byte[]> LinearRaw(Provider p, OAuth2Token t, CancellationToken ct) =>
        p.FetchRawUserInfoAsync(t, ct, GraphQl("""{"query": "query Me { viewer { id displayName name email avatarUrl active } }"}"""), HttpMethod.Post);

    private static async Task<AuthUser> Linear(Provider p, OAuth2Token t, CancellationToken ct)
    {
        var data = await LinearRaw(p, t, ct);
        var d = Decode(data, Struct(("data", Struct(("viewer", Struct(("id", Str), ("displayName", Str), ("name", Str), ("email", Str),
            ("avatarUrl", Str), ("active", Bool)))))));
        if (!GoJson.Bool(d, "data", "viewer", "active")) throw new OAuth2Exception("the Linear user account is not active");
        var u = NewUser(d, t);
        string V(string k) => GoJson.Str(d, "data", "viewer", k);
        u.Id = V("id"); u.Name = V("name"); u.Username = V("displayName"); u.Email = V("email"); u.AvatarUrl = V("avatarUrl");
        return u;
    }

    private static async Task<AuthUser> Livechat(Provider p, OAuth2Token t, CancellationToken ct)
    {
        var d = Decode(await p.FetchRawUserInfoAsync(t, ct), Struct(("account_id", Str), ("name", Str), ("email", Str), ("email_verified", Bool), ("avatar_url", Str)));
        var u = NewUser(d, t);
        u.Id = GoJson.Str(d, "account_id"); Named(u, GoJson.Str(d, "name")); u.AvatarUrl = GoJson.Str(d, "avatar_url");
        if (GoJson.Bool(d, "email_verified")) u.Email = GoJson.Str(d, "email");
        return u;
    }

    private static async Task<AuthUser> Mailcow(Provider p, OAuth2Token t, CancellationToken ct)
    {
        var d = Decode(await p.FetchRawUserInfoAsync(t, ct), Struct(("id", Str), ("username", Str), ("email", Str), ("full_name", Str), ("active", GoType.Int)));
        if (GoJson.Int(d, "active") != 1) throw new OAuth2Exception("the mailcow user is not active");
        var u = NewUser(d, t);
        u.Id = GoJson.Str(d, "id"); u.Name = GoJson.Str(d, "full_name"); u.Username = GoJson.Str(d, "username"); u.Email = GoJson.Str(d, "email");
        if (u.Username.Contains('@')) u.Username = u.Username.Split('@')[0];
        return u;
    }

    private static async Task<AuthUser> MicrosoftFetch(Provider p, OAuth2Token t, CancellationToken ct)
    {
        var d = Decode(await p.FetchRawUserInfoAsync(t, ct), Struct(("id", Str), ("displayName", Str), ("mail", Str)));
        var u = NewUser(d, t);
        u.Id = GoJson.Str(d, "id"); Named(u, GoJson.Str(d, "displayName"));
        var claim = GoJson.At(p.Extra, "idTokenEmailClaim") is { ValueKind: JsonValueKind.String } c ? c.GetString() : null;
        u.Email = claim switch
        {
            "any_verified" => IdTokenString(t, "verified_primary_email") is { Length: > 0 } primary ? primary : XmsEdovEmail(t),
            "verified_primary_email" => IdTokenString(t, "verified_primary_email"),
            "email_and_xms_edov" => XmsEdovEmail(t),
            "email" => IdTokenString(t, "email"),
            _ => GoJson.Str(d, "mail"),
        };
        return u;
    }

    /// <summary>Microsoft's extractIdTokenClaims: the id_token's claims checked for iat and expiry (with leeway), or none.</summary>
    private static JsonElement? MicrosoftClaims(OAuth2Token t)
    {
        var idToken = t.ExtraString("id_token");
        if (idToken.Length == 0) return null;
        try
        {
            var parsed = IdToken.ParseUnverified(idToken);
            IdToken.Validate(parsed.Claims, IdToken.Leeway, verifyIat: true);
            return parsed.Claims;
        }
        catch (OAuth2Exception) { return null; }
    }

    private static string IdTokenString(OAuth2Token t, string claim) =>
        MicrosoftClaims(t) is { } claims && GoJson.At(claims, claim) is { ValueKind: JsonValueKind.String } v ? v.GetString()! : "";

    private static string XmsEdovEmail(OAuth2Token t) =>
        MicrosoftClaims(t) is { } claims && GoJson.CastBool(GoJson.At(claims, "xms_edov")) && GoJson.At(claims, "email") is { ValueKind: JsonValueKind.String } v ? v.GetString()! : "";

    private static Task<byte[]> MondayRaw(Provider p, OAuth2Token t, CancellationToken ct) =>
        p.FetchRawUserInfoAsync(t, ct, GraphQl("""{"query": "query { me { id enabled name email is_verified photo_small }}"}"""), HttpMethod.Post);

    private static async Task<AuthUser> Monday(Provider p, OAuth2Token t, CancellationToken ct)
    {
        var data = await MondayRaw(p, t, ct);
        var d = Decode(data, Struct(("data", Struct(("me", Struct(("id", Str), ("enabled", Bool), ("name", Str), ("email", Str),
            ("is_verified", Bool), ("photo_small", Str)))))));
        if (!GoJson.Bool(d, "data", "me", "enabled")) throw new OAuth2Exception("the monday.com user account is not enabled");
        var u = NewUser(d, t);
        string V(string k) => GoJson.Str(d, "data", "me", k);
        u.Id = V("id"); Named(u, V("name")); u.AvatarUrl = V("photo_small");
        if (GoJson.Bool(d, "data", "me", "is_verified")) u.Email = V("email");
        return u;
    }

    private static Task<byte[]> NotionRaw(Provider p, OAuth2Token t, CancellationToken ct) =>
        p.FetchRawUserInfoAsync(t, ct, req => req.Headers.TryAddWithoutValidation("Notion-Version", "2022-06-28"));

    private static async Task<AuthUser> Notion(Provider p, OAuth2Token t, CancellationToken ct)
    {
        var data = await NotionRaw(p, t, ct);
        var d = Decode(data, Struct(
            ("avatar_url", Str),
            ("bot", Struct(
                ("owner", Struct(("type", Str), ("user", Struct(("avatar_url", Str), ("id", Str), ("name", Str), ("person", Struct(("email", Str))))))),
                ("workspace_name", Str))),
            ("id", Str), ("name", Str), ("object", Str), ("request_id", Str), ("type", Str)));
        var u = NewUser(d, t);
        string V(params string[] k) => GoJson.Str(d, ["bot", "owner", "user", .. k]);
        u.Id = V("id"); Named(u, V("name")); u.Email = V("person", "email"); u.AvatarUrl = V("avatar_url");
        return u;
    }

    private static readonly GoType OidcShape = Struct(("sub", Str), ("name", Str), ("preferred_username", Str), ("picture", Str), ("email", Str), ("email_verified", Any));

    private static async Task<byte[]> OidcRaw(Provider p, OAuth2Token t, CancellationToken ct) =>
        p.UserInfoUrl.Length > 0 ? await p.FetchRawUserInfoAsync(t, ct) : ClaimsJson(await OidcClaims(p, t, ct));

    private static async Task<AuthUser> Oidc(Provider p, OAuth2Token t, CancellationToken ct)
    {
        var d = Decode(await OidcRaw(p, t, ct), OidcShape);
        var u = NewUser(d, t);
        u.Id = GoJson.Str(d, "sub"); u.Name = GoJson.Str(d, "name"); u.Username = GoJson.Str(d, "preferred_username"); u.AvatarUrl = GoJson.Str(d, "picture");
        if (GoJson.CastBool(GoJson.At(d, "email_verified"))) u.Email = GoJson.Str(d, "email");
        return u;
    }

    // json.Marshal(claims): the claims as Go writes a map back (one member per name, float64 numbers)
    private static byte[] ClaimsJson(JsonElement claims)
    {
        using var buffer = new MemoryStream();
        using (var w = new Utf8JsonWriter(buffer, GoJsonEncoder.Options))
        {
            if (claims.ValueKind == JsonValueKind.Object) GoJson.WriteValue(w, claims);
            else w.WriteRawValue("{}");
        }
        return buffer.ToArray();
    }

    /// <summary>OIDC.parseIdToken: the claims of the token's id_token, checked (iat, expiry, aud = client id, the extra issuers, the extra jwksURL).</summary>
    private static async Task<JsonElement> OidcClaims(Provider p, OAuth2Token t, CancellationToken ct)
    {
        var idToken = t.ExtraString("id_token");
        if (idToken.Length == 0) throw new OAuth2Exception("empty or invalid id_token");
        var parsed = IdToken.ParseUnverified(idToken);
        IdToken.Validate(parsed.Claims, IdToken.Leeway, verifyIat: true, audience: p.ClientId);
        var issuers = CastStringSlice(GoJson.At(p.Extra, "issuers"));
        if (issuers.Count > 0)
        {
            var claimIssuer = IdToken.Issuer(parsed.Claims, out _);
            var valid = false;
            foreach (var issuer in issuers)
                if (System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(claimIssuer), Encoding.UTF8.GetBytes(issuer))) { valid = true; break; }
            if (!valid) throw new OAuth2Exception($"iss must be one of [{string.Join(" ", issuers)}], got {GoJson.Sprint(GoJson.At(parsed.Claims, "iss"))}");
        }
        var jwksUrl = CastString(GoJson.At(p.Extra, "jwksURL"));
        if (jwksUrl.Length > 0)
        {
            try { await IdToken.ValidateSignatureAsync(idToken, jwksUrl, ct); }
            catch (OAuth2Exception ex) { throw new OAuth2Exception("id_token validation failed: " + ex.Message); }
        }
        return parsed.Claims;
    }

    private static async Task<byte[]> AppleRaw(Provider p, OAuth2Token t, CancellationToken ct)
    {
        var idToken = t.ExtraString("id_token");
        if (idToken.Length == 0) throw new OAuth2Exception("empty id_token");
        var parsed = IdToken.ParseUnverified(idToken);
        IdToken.Validate(parsed.Claims, IdToken.Leeway, verifyIat: true, requireExp: true, audience: p.ClientId, issuer: "https://appleid.apple.com");
        try { await IdToken.ValidateSignatureAsync(idToken, "https://appleid.apple.com/auth/keys", ct); }
        catch (OAuth2Exception ex) { throw new OAuth2Exception("id_token validation failed: " + ex.Message); }
        return ClaimsJson(parsed.Claims);
    }

    private static async Task<AuthUser> Apple(Provider p, OAuth2Token t, CancellationToken ct)
    {
        var d = Decode(await AppleRaw(p, t, ct), Struct(("email_verified", Any), ("email", Str), ("sub", Str), ("name", Str)));
        var u = NewUser(d, t);
        u.Id = GoJson.Str(d, "sub"); Named(u, GoJson.Str(d, "name"));
        if (GoJson.CastBool(GoJson.At(d, "email_verified"))) u.Email = GoJson.Str(d, "email");
        return u;
    }

    private static async Task<AuthUser> Patreon(Provider p, OAuth2Token t, CancellationToken ct)
    {
        var d = Decode(await p.FetchRawUserInfoAsync(t, ct), Struct(("data", Struct(("id", Str), ("attributes", Struct(
            ("email", Str), ("full_name", Str), ("vanity", Str), ("image_url", Str), ("is_email_verified", Bool)))))));
        var u = NewUser(d, t);
        string A(string k) => GoJson.Str(d, "data", "attributes", k);
        u.Id = GoJson.Str(d, "data", "id"); u.Username = A("vanity"); u.Name = A("full_name"); u.AvatarUrl = A("image_url");
        if (GoJson.Bool(d, "data", "attributes", "is_email_verified")) u.Email = A("email");
        return u;
    }

    private static async Task<AuthUser> Planningcenter(Provider p, OAuth2Token t, CancellationToken ct)
    {
        // The Go struct's Attributes field has no json tag, so only a member named exactly "Attributes" matches.
        var d = Decode(await p.FetchRawUserInfoAsync(t, ct), Struct(("data", Struct(("id", Str), ("Attributes", Struct(
            ("status", Str), ("name", Str), ("avatar", Str)))))));
        if (GoJson.Str(d, "data", "Attributes", "status") != "active") throw new OAuth2Exception("the user is not active");
        var u = NewUser(d, t);
        u.Id = GoJson.Str(d, "data", "id"); Named(u, GoJson.Str(d, "data", "Attributes", "name")); u.AvatarUrl = GoJson.Str(d, "data", "Attributes", "avatar");
        return u;
    }

    private static async Task<AuthUser> Spotify(Provider p, OAuth2Token t, CancellationToken ct)
    {
        var d = Decode(await p.FetchRawUserInfoAsync(t, ct), Struct(("id", Str), ("display_name", Str), ("images", Slice(Struct(("url", Str))))));
        var u = NewUser(d, t);
        u.Id = GoJson.Str(d, "id"); Named(u, GoJson.Str(d, "display_name"));
        if (GoJson.Items(d, "images") is [var first, ..]) u.AvatarUrl = GoJson.Str(first, "url");
        return u;
    }

    private static async Task<AuthUser> Strava(Provider p, OAuth2Token t, CancellationToken ct)
    {
        var d = Decode(await p.FetchRawUserInfoAsync(t, ct), Struct(("id", GoType.Int), ("firstname", Str), ("lastname", Str), ("username", Str), ("profile", Str)));
        var u = NewUser(d, t);
        u.Name = GoJson.Str(d, "firstname") + " " + GoJson.Str(d, "lastname"); u.Username = GoJson.Str(d, "username"); u.AvatarUrl = GoJson.Str(d, "profile");
        if (GoJson.Int(d, "id") != 0) u.Id = Int(d, "id");
        return u;
    }

    private static Task<byte[]> TraktRaw(Provider p, OAuth2Token t, CancellationToken ct) => p.FetchRawUserInfoAsync(t, ct, req =>
    {
        req.Content = new ByteArrayContent([]);
        req.Content.Headers.TryAddWithoutValidation("Content-Type", "application/json");
        req.Headers.TryAddWithoutValidation("trakt-api-key", p.ClientId);
        req.Headers.TryAddWithoutValidation("trakt-api-version", "2");
    });

    private static async Task<AuthUser> Trakt(Provider p, OAuth2Token t, CancellationToken ct)
    {
        var data = await TraktRaw(p, t, ct);
        var d = Decode(data, Struct(("user", Struct(("username", Str), ("name", Str), ("ids", Struct(("slug", Str), ("uuid", Str))),
            ("images", Struct(("avatar", Struct(("full", Str)))))))));
        var u = NewUser(d, t);
        u.Id = GoJson.Str(d, "user", "ids", "uuid"); u.Username = GoJson.Str(d, "user", "username"); u.Name = GoJson.Str(d, "user", "name");
        u.AvatarUrl = GoJson.Str(d, "user", "images", "avatar", "full");
        return u;
    }

    private static Task<byte[]> TwitchRaw(Provider p, OAuth2Token t, CancellationToken ct) =>
        p.FetchRawUserInfoAsync(t, ct, req => req.Headers.TryAddWithoutValidation("Client-Id", p.ClientId));

    private static async Task<AuthUser> Twitch(Provider p, OAuth2Token t, CancellationToken ct)
    {
        var data = await TwitchRaw(p, t, ct);
        var d = Decode(data, Struct(("data", Slice(Struct(("id", Str), ("login", Str), ("display_name", Str), ("email", Str), ("profile_image_url", Str))))));
        if (GoJson.Items(d, "data") is not [var first, ..]) throw new OAuth2Exception("failed to fetch AuthUser data");
        var u = NewUser(d, t);
        u.Id = GoJson.Str(first, "id"); u.Name = GoJson.Str(first, "display_name"); u.Username = GoJson.Str(first, "login");
        u.Email = GoJson.Str(first, "email"); u.AvatarUrl = GoJson.Str(first, "profile_image_url");
        return u;
    }

    private static async Task<AuthUser> Twitter(Provider p, OAuth2Token t, CancellationToken ct)
    {
        var d = Decode(await p.FetchRawUserInfoAsync(t, ct), Struct(("data", Struct(("id", Str), ("name", Str), ("username", Str),
            ("confirmed_email", Str), ("profile_image_url", Str)))));
        var u = NewUser(d, t);
        string V(string k) => GoJson.Str(d, "data", k);
        u.Id = V("id"); u.Name = V("name"); u.Username = V("username"); u.Email = V("confirmed_email"); u.AvatarUrl = V("profile_image_url");
        return u;
    }

    private static async Task<AuthUser> Vk(Provider p, OAuth2Token t, CancellationToken ct)
    {
        var d = Decode(await p.FetchRawUserInfoAsync(t, ct), Struct(("response", Slice(Struct(("id", GoType.Int), ("first_name", Str), ("last_name", Str),
            ("screen_name", Str), ("photo_max", Str))))));
        if (GoJson.Items(d, "response") is not [var first, ..]) throw new OAuth2Exception("missing response entry");
        var u = NewUser(d, t);
        u.Id = Int(first, "id");
        u.Name = (GoJson.Str(first, "first_name") + " " + GoJson.Str(first, "last_name")).Trim(GoSpace);
        u.Username = GoJson.Str(first, "screen_name"); u.AvatarUrl = GoJson.Str(first, "photo_max");
        // fmt.Sprint of the token's "email"
        u.Email = t.Extra("email") switch
        {
            null => "",
            JsonElement e => GoJson.Sprint(e),
            long l => l.ToString(CultureInfo.InvariantCulture),
            double f => GoFloat.G(f),
            var other => other.ToString() ?? "",
        };
        return u;
    }

    // strings.TrimSpace's white space (ASCII plus Unicode spaces)
    private static readonly char[] GoSpace = [' ', '\t', '\n', '\v', '\f', '\r', '\u0085', '\u00A0', '\u1680', '\u2000', '\u2001', '\u2002', '\u2003', '\u2004',
        '\u2005', '\u2006', '\u2007', '\u2008', '\u2009', '\u200A', '\u2028', '\u2029', '\u202F', '\u205F', '\u3000'];

    private static async Task<AuthUser> Wakatime(Provider p, OAuth2Token t, CancellationToken ct)
    {
        var d = Decode(await p.FetchRawUserInfoAsync(t, ct), Struct(("data", Struct(("id", Str), ("display_name", Str), ("username", Str), ("email", Str),
            ("photo", Str), ("photo_public", Bool), ("is_email_confirmed", Bool)))));
        var u = NewUser(d, t);
        string V(string k) => GoJson.Str(d, "data", k);
        u.Id = V("id"); u.Name = V("display_name"); u.Username = V("username");
        if (GoJson.Bool(d, "data", "is_email_confirmed")) u.Email = V("email");
        if (GoJson.Bool(d, "data", "photo_public")) u.AvatarUrl = V("photo");
        return u;
    }

    private static async Task<AuthUser> Yandex(Provider p, OAuth2Token t, CancellationToken ct)
    {
        var d = Decode(await p.FetchRawUserInfoAsync(t, ct), Struct(("id", Str), ("real_name", Str), ("login", Str), ("default_email", Str),
            ("is_avatar_empty", Bool), ("default_avatar_id", Str)));
        var u = NewUser(d, t);
        u.Id = GoJson.Str(d, "id"); u.Name = GoJson.Str(d, "real_name"); u.Username = GoJson.Str(d, "login"); u.Email = GoJson.Str(d, "default_email");
        if (!GoJson.Bool(d, "is_avatar_empty")) u.AvatarUrl = "https://avatars.yandex.net/get-yapic/" + GoJson.Str(d, "default_avatar_id") + "/islands-200";
        return u;
    }

    public static readonly ProviderDef Microsoft = new(true, ["User.Read"],
        "https://login.microsoftonline.com/common/oauth2/v2.0/authorize", "https://login.microsoftonline.com/common/oauth2/v2.0/token",
        "https://graph.microsoft.com/v1.0/me", MicrosoftFetch);

    private static readonly ProviderDef OidcDef = new(true, ["openid", "email", "profile"], "", "", "", Oidc, OidcRaw);

    /// <summary>Every provider PocketBase knows, by name, with its defaults (x/oauth2's endpoints where PocketBase uses them).</summary>
    public static readonly Dictionary<string, ProviderDef> Defs = new(StringComparer.Ordinal)
    {
        ["apple"] = new(true, ["name", "email"], "https://appleid.apple.com/auth/authorize", "https://appleid.apple.com/auth/token", "", Apple, AppleRaw),
        ["google"] = new(true, ["https://www.googleapis.com/auth/userinfo.profile", "https://www.googleapis.com/auth/userinfo.email"],
            "https://accounts.google.com/o/oauth2/v2/auth", "https://oauth2.googleapis.com/token", "https://www.googleapis.com/oauth2/v3/userinfo", Google),
        ["microsoft"] = Microsoft,
        ["yandex"] = new(true, ["login:email", "login:avatar", "login:info"], "https://oauth.yandex.com/authorize", "https://oauth.yandex.com/token", "https://login.yandex.ru/info", Yandex),
        ["facebook"] = new(true, ["email"], "https://www.facebook.com/v3.2/dialog/oauth", "https://graph.facebook.com/v3.2/oauth/access_token",
            "https://graph.facebook.com/me?fields=name,email,picture.type(large)", Facebook),
        ["instagram2"] = new(true, ["instagram_business_basic"], "https://www.instagram.com/oauth/authorize", "https://api.instagram.com/oauth/access_token",
            "https://graph.instagram.com/me?fields=id,username,account_type,user_id,name,profile_picture_url,followers_count,follows_count,media_count", Instagram),
        ["github"] = new(true, ["read:user", "user:email"], "https://github.com/login/oauth/authorize", "https://github.com/login/oauth/access_token", "https://api.github.com/user", Github),
        ["gitlab"] = new(true, ["read_user"], "https://gitlab.com/oauth/authorize", "https://gitlab.com/oauth/token", "https://gitlab.com/api/v4/user", Gitlab),
        ["bitbucket"] = new(false, ["account"], "https://bitbucket.org/site/oauth2/authorize", "https://bitbucket.org/site/oauth2/access_token", "https://api.bitbucket.org/2.0/user", Bitbucket),
        ["gitee"] = new(true, ["user_info", "emails"], "https://gitee.com/oauth/authorize", "https://gitee.com/oauth/token", "https://gitee.com/api/v5/user", Gitee),
        ["gitea"] = new(true, ["read:user", "user:email"], "https://gitea.com/login/oauth/authorize", "https://gitea.com/login/oauth/access_token", "https://gitea.com/api/v1/user", Gitea),
        ["discord"] = new(true, ["identify", "email"], "https://discord.com/api/oauth2/authorize", "https://discord.com/api/oauth2/token", "https://discord.com/api/users/@me", Discord),
        ["twitter"] = new(true, ["users.read", "users.email", "tweet.read"], "https://x.com/i/oauth2/authorize", "https://api.x.com/2/oauth2/token",
            "https://api.x.com/2/users/me?user.fields=id,name,username,profile_image_url,confirmed_email", Twitter),
        ["kakao"] = new(true, ["account_email", "profile_nickname", "profile_image"], "https://kauth.kakao.com/oauth/authorize", "https://kauth.kakao.com/oauth/token", "https://kapi.kakao.com/v2/user/me", Kakao),
        ["vk"] = new(false, ["email"], "https://oauth.vk.com/authorize", "https://oauth.vk.com/access_token", "https://api.vk.com/method/users.get?fields=photo_max,screen_name&v=5.131", Vk),
        ["linear"] = new(false, ["read"], "https://linear.app/oauth/authorize", "https://api.linear.app/oauth/token", "https://api.linear.app/graphql", Linear, LinearRaw),
        ["notion"] = new(true, [], "https://api.notion.com/v1/oauth/authorize", "https://api.notion.com/v1/oauth/token", "https://api.notion.com/v1/users/me", Notion, NotionRaw),
        ["monday"] = new(true, ["me:read"], "https://auth.monday.com/oauth2/authorize", "https://auth.monday.com/oauth2/token", "https://api.monday.com/v2", Monday, MondayRaw),
        ["lark"] = new(true, [], "https://accounts.feishu.cn/open-apis/authen/v1/authorize", "https://open.feishu.cn/open-apis/authen/v2/oauth/token",
            "https://open.feishu.cn/open-apis/authen/v1/user_info", Lark),
        ["box"] = new(true, ["root_readonly"], "https://account.box.com/api/oauth2/authorize", "https://api.box.com/oauth2/token", "https://api.box.com/2.0/users/me", Box),
        ["spotify"] = new(true, ["user-read-private"], "https://accounts.spotify.com/authorize", "https://accounts.spotify.com/api/token", "https://api.spotify.com/v1/me", Spotify),
        ["trakt"] = new(true, [], "https://trakt.tv/oauth/authorize", "https://api.trakt.tv/oauth/token", "https://api.trakt.tv/users/settings", Trakt, TraktRaw),
        ["twitch"] = new(true, ["user:read:email"], "https://id.twitch.tv/oauth2/authorize", "https://id.twitch.tv/oauth2/token", "https://api.twitch.tv/helix/users", Twitch, TwitchRaw),
        ["patreon"] = new(true, ["identity", "identity[email]"], "https://www.patreon.com/oauth2/authorize", "https://www.patreon.com/api/oauth2/token",
            "https://www.patreon.com/api/oauth2/v2/identity?fields%5Buser%5D=full_name,email,vanity,image_url,is_email_verified", Patreon),
        ["strava"] = new(true, ["profile:read_all"], "https://www.strava.com/oauth/authorize", "https://www.strava.com/api/v3/oauth/token", "https://www.strava.com/api/v3/athlete", Strava),
        ["wakatime"] = new(true, ["email"], "https://wakatime.com/oauth/authorize", "https://wakatime.com/oauth/token", "https://wakatime.com/api/v1/users/current", Wakatime),
        ["livechat"] = new(true, [], "https://accounts.livechat.com/", "https://accounts.livechat.com/token", "https://accounts.livechat.com/v2/accounts/me", Livechat),
        ["mailcow"] = new(true, ["profile"], "", "", "", Mailcow),
        ["planningcenter"] = new(true, ["people"], "https://api.planningcenteronline.com/oauth/authorize", "https://api.planningcenteronline.com/oauth/token",
            "https://api.planningcenteronline.com/people/v2/me", Planningcenter),
        ["oidc"] = OidcDef,
        ["oidc2"] = OidcDef,
        ["oidc3"] = OidcDef,
    };
}

/// <summary>Go's time.Parse(time.RFC3339, s) for the cases providers send.</summary>
internal static partial class GoTime
{
    public static readonly DateTimeOffset Zero = new(1, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [System.Text.RegularExpressions.GeneratedRegex(@"^([0-9]{4})-([0-9]{2})-([0-9]{2})T([0-9]{2}):([0-9]{2}):([0-9]{2})(\.[0-9]+)?(Z|[+-][0-9]{2}:[0-9]{2})\z")]
    private static partial System.Text.RegularExpressions.Regex Rfc3339();

    public static DateTimeOffset? ParseRfc3339(string s)
    {
        var m = Rfc3339().Match(s);
        if (!m.Success) return null;
        int P(int g) => int.Parse(m.Groups[g].Value, CultureInfo.InvariantCulture);
        var (year, month, day, hour, minute, second) = (P(1), P(2), P(3), P(4), P(5), P(6));
        if (month is < 1 or > 12 || day < 1 || day > DateTime.DaysInMonth(Math.Max(year, 1), month) || hour > 23 || minute > 59 || second > 59) return null;
        var offset = TimeSpan.Zero;
        if (m.Groups[8].Value != "Z")
        {
            var z = m.Groups[8].Value;
            var oh = int.Parse(z[1..3], CultureInfo.InvariantCulture);
            var om = int.Parse(z[4..6], CultureInfo.InvariantCulture);
            if (oh > 23 || om > 59) return null;
            offset = new TimeSpan(oh, om, 0) * (z[0] == '-' ? -1 : 1);
        }
        if (year == 0) return null;
        var ticks = 0L;
        if (m.Groups[7].Success)
        {
            var frac = m.Groups[7].Value[1..];
            ticks = long.Parse((frac + "0000000")[..7], CultureInfo.InvariantCulture);
        }
        try { return new DateTimeOffset(year, month, day, hour, minute, second, offset).AddTicks(ticks); }
        catch (ArgumentOutOfRangeException) { return null; }
    }
}
