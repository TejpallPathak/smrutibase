using System.Text;
using System.Text.Json;
using SmrutiBase.Jsvm.QuickJs;
using SmrutiBase.Jsvm.Runtime;
using SmrutiBase.OAuth2;

namespace SmrutiBase.Jsvm.Binds;

using static GoStructs;

/// <summary>
/// <c>e.providerClient</c> of an OAuth2 sign-in (B9): PocketBase's auth.Provider as goja shows it (a struct with the
/// embedded <c>baseProvider</c>), and golang.org/x/oauth2's Token. <c>client(token)</c>, Go's http.Client, is not
/// supported yet: <c>$http.send</c> with the token's Authorization header does the same.
/// </summary>
internal static class OAuth2Binds
{
    /// <summary>A provider's embedded BaseProvider: the same settings, without what the provider itself adds.</summary>
    sealed class BaseProvider(Provider provider)
    {
        public Provider Provider { get; } = provider;
    }

    /// <summary>oauth2.Token with what a script can change on it.</summary>
    internal sealed class Token
    {
        public string AccessToken = "", TokenType = "", RefreshToken = "";
        public GoTime Expiry = GoTime.Utc(GoInstant.Zero);
        public long ExpiresIn;
        /// <summary>The provider's answer, which <c>extra(key)</c> reads.</summary>
        public OAuth2Token? Raw;
        /// <summary>What <c>withExtra</c> put in its place.</summary>
        public object? Extra;

        public static Token Of(OAuth2Token t) => new()
        {
            AccessToken = t.AccessToken, TokenType = t.TokenType, RefreshToken = t.RefreshToken, ExpiresIn = t.ExpiresIn, Raw = t,
            Expiry = t.Expiry is { } at ? GoTime.From(at.ToLocalTime()) : GoTime.Utc(GoInstant.Zero),
        };

        public OAuth2Token ToCore() => new()
        {
            AccessToken = AccessToken, TokenType = TokenType, RefreshToken = RefreshToken, ExpiresIn = ExpiresIn,
            Expiry = Expiry.Instant.IsZero ? null : Expiry.Instant.ToDateTime(),
            RawJson = Extra is null && Raw is not null ? Raw.RawJson : Extra is null ? default : Element(Extra),
            RawForm = Extra is null ? Raw?.RawForm : null,
        };

        public Token WithExtra(object? extra) => new()
        {
            AccessToken = AccessToken, TokenType = TokenType, RefreshToken = RefreshToken, Expiry = Expiry, ExpiresIn = ExpiresIn, Extra = extra ?? "",
        };
    }

    static JsonElement Element(object? value) => GoJsonWriter.TryMarshal(value) is { } json ? global::SmrutiBase.Json.Parse(json).RootElement : default;

    // ---- oauth2.Token -------------------------------------------------------------------------------------------------

    static readonly GoType TokenType = new("oauth2.Token",
    [
        new("accessToken", (vm, s) => vm.NewString(((Token)s).AccessToken), (vm, s, v) => ((Token)s).AccessToken = JsConvert.String(vm, v)),
        new("tokenType", (vm, s) => vm.NewString(((Token)s).TokenType), (vm, s, v) => ((Token)s).TokenType = JsConvert.String(vm, v)),
        new("refreshToken", (vm, s) => vm.NewString(((Token)s).RefreshToken), (vm, s, v) => ((Token)s).RefreshToken = JsConvert.String(vm, v)),
        new("expiry", (vm, s) => vm.ToJs(((Token)s).Expiry), (vm, s, v) => TimeBinds.SetTime(vm, v, ((Token)s).Expiry, t => ((Token)s).Expiry = t)),
        new("expiresIn", (vm, s) => vm.ToJs(((Token)s).ExpiresIn), (vm, s, v) => ((Token)s).ExpiresIn = JsConvert.Int(vm, v)),
    ],
    [
        new("extra", 1, (vm, s, a) =>
        {
            var t = (Token)s;
            var key = SecurityBinds.GoString(vm, JsVm.Arg(a, 0));
            if (t.Extra is IDictionary<string, object?> map) return map.TryGetValue(key, out var value) ? vm.ToJs(value) : JSValue.Null;
            return t.Extra is null ? vm.ToJs(t.Raw?.Extra(key) switch { JsonElement e => GoCast.Plain(e), var other => other }) : JSValue.Null;
        }),
        new("setAuthHeader", 1, (vm, s, a) =>
        {
            var t = (Token)s;
            var request = vm.GetHost(JsVm.Arg(a, 0)) as HttpBinds.HttpRequestView ?? throw new GoPanicException(NilPanic);
            request.Request.Headers.Authorization = t.ToCore().Type() + " " + t.AccessToken;
            return JSValue.Undefined;
        }),
        new("type", 0, (vm, s, _) => vm.NewString(((Token)s).ToCore().Type())),
        new("valid", 0, (_, s, _) => JSValue.Bool(((Token)s).ToCore() is { AccessToken.Length: > 0, Expired: false })),
        new("withExtra", 1, (vm, s, a) => vm.ToJs(((Token)s).WithExtra(JsConvert.Export(vm, JsVm.Arg(a, 0))))),
    ]);

    static readonly JsClass<Token> TokenClass = Struct<Token>(TokenType);

    // a *oauth2.Token parameter: a token, or an object with its fields, as goja makes a struct from one; nil is no token
    static OAuth2Token TokenArg(JsVm vm, ReadOnlySpan<JSValue> args, int index)
    {
        var v = JsVm.Arg(args, index);
        if (v.IsNullish) return new OAuth2Token { Expiry = DateTime.UnixEpoch };
        if (vm.GetHost(v) is Token token) return token.ToCore();
        if (JsConvert.Export(vm, v) is not IDictionary<string, object?> map)
            throw SecurityBinds.Param(index, "could not convert " + SecurityBinds.GoString(vm, v) + " to *oauth2.Token");
        string Text(string name) => map.TryGetValue(name, out var x) ? GoCast.ToString(x) : "";
        return new OAuth2Token
        {
            AccessToken = Text("accessToken"), TokenType = Text("tokenType"), RefreshToken = Text("refreshToken"),
            Expiry = map.TryGetValue("expiry", out var at) ? at switch
            {
                GoTime t when !t.Instant.IsZero => t.Instant.ToDateTime(),
                DateTime d => d.ToUniversalTime(),
                _ => null,
            } : null,
        };
    }

    // ---- auth.Provider --------------------------------------------------------------------------------------------------

    static Provider P(object self) => self as Provider ?? ((BaseProvider)self).Provider;

    static GoMethod Text(string name, Func<Provider, string> get) => new(name, 0, (vm, s, _) => vm.NewString(get(P(s))));

    static GoMethod SetText(string name, Action<Provider, string> set) => new(name, 1, (vm, s, a) =>
    {
        set(P(s), JsConvert.String(vm, JsVm.Arg(a, 0)));
        return JSValue.Undefined;
    });

    // opts ...oauth2.AuthCodeOption: Go functions of the oauth2 package, which a script has no way to make
    static void NoOptions(JsVm vm, ReadOnlySpan<JSValue> args)
    {
        if (args.Length < 2) return;
        if (args[1].IsNullish) throw new GoPanicException(NilPanic);
        throw SecurityBinds.Param(1, "could not convert " + SecurityBinds.GoString(vm, args[1]) + " to oauth2.AuthCodeOption");
    }

    // Runs a request of the provider's until its context ends.
    static T Send<T>(Provider p, Func<CancellationToken, Task<T>> send)
    {
        if (p.Context.Err() is { } over) throw new GoError(over);
        using var cts = new CancellationTokenSource();
        if (p.Context.DeadlineMs is var at and < long.MaxValue) cts.CancelAfter((int)Math.Clamp(at - Environment.TickCount64, 1, int.MaxValue));
        try
        {
            return CoreBinds.WaitFor(send(cts.Token));
        }
        catch (Exception ex) when (ex is OAuth2Exception or GoJsonException)
        {
            throw new GoError(ex.Message);
        }
    }

    static GoMethod[] BaseMethods(bool own) =>
    [
        Text("authURL", p => p.AuthUrl),
        new("buildAuthURL", 2, (vm, s, a) =>
        {
            NoOptions(vm, a);
            return vm.NewString(OAuth2Client.AuthCodeUrl(P(s), JsConvert.String(vm, JsVm.Arg(a, 0)), []));
        }),
        Later("Provider", "client", 1),
        Text("clientId", p => p.ClientId),
        Text("clientSecret", p => p.ClientSecret),
        new("context", 0, (vm, s, _) => vm.ToJs(P(s).Context)),
        Text("displayName", p => p.DisplayName),
        new("extra", 0, (vm, s, _) => vm.ToJs(P(s).Extra.ValueKind == JsonValueKind.Object ? GoCast.Plain(P(s).Extra) : new Dictionary<string, object?>())),
        .. own ? new GoMethod[] { new("fetchAuthUser", 1, (vm, s, a) =>
        {
            var token = TokenArg(vm, a, 0);
            return vm.ToJs(new OAuth2User(Send(P(s), ct => P(s).FetchAuthUserAsync(token, ct))));
        }) } : [],
        new("fetchRawUserInfo", 1, (vm, s, a) =>
        {
            var token = TokenArg(vm, a, 0);
            return vm.NewByteSlice(Send(P(s), ct => own ? P(s).FetchRawAsync(token, ct) : P(s).FetchRawUserInfoAsync(token, ct)));
        }),
        new("fetchToken", 2, (vm, s, a) =>
        {
            var code = JsConvert.String(vm, JsVm.Arg(a, 0));
            NoOptions(vm, a);
            return vm.ToJs(Token.Of(Send(P(s), ct => OAuth2Client.ExchangeAsync(P(s), code, null, ct))));
        }),
        Text("logo", p => ProviderLogos.Logo(p.Name)),
        new("order", 0, (_, s, _) => JSValue.Int32(Array.IndexOf(ProviderLogos.Names, P(s).Name) + 1)),
        new("pkce", 0, (_, s, _) => JSValue.Bool(P(s).Pkce)),
        Text("redirectURL", p => p.RedirectUrl),
        new("scopes", 0, (vm, s, _) => vm.ToJs(P(s).Scopes.Select(x => (object?)x).ToList())),
        SetText("setAuthURL", (p, v) => p.AuthUrl = v),
        SetText("setClientId", (p, v) => p.ClientId = v),
        SetText("setClientSecret", (p, v) => p.ClientSecret = v),
        new("setContext", 1, (vm, s, a) =>
        {
            P(s).Context = AppBinds.ContextOf(JsConvert.Export(vm, JsVm.Arg(a, 0))) ?? GoContext.Background;
            return JSValue.Undefined;
        }),
        SetText("setDisplayName", (p, v) => p.DisplayName = v),
        new("setExtra", 1, (vm, s, a) =>
        {
            P(s).SetExtra(Element(JsConvert.Export(vm, JsVm.Arg(a, 0))));
            return JSValue.Undefined;
        }),
        new("setPKCE", 1, (vm, s, a) =>
        {
            P(s).Pkce = vm.ToBoolean(JsVm.Arg(a, 0));
            return JSValue.Undefined;
        }),
        SetText("setRedirectURL", (p, v) => p.RedirectUrl = v),
        new("setScopes", 1, (vm, s, a) =>
        {
            P(s).Scopes = GoCast.ToStringSlice(JsConvert.Export(vm, JsVm.Arg(a, 0))) ?? [];
            return JSValue.Undefined;
        }),
        SetText("setTokenURL", (p, v) => p.TokenUrl = v),
        SetText("setUserInfoURL", (p, v) => p.UserInfoUrl = v),
        Text("tokenURL", p => p.TokenUrl),
        Text("userInfoURL", p => p.UserInfoUrl),
    ];

    static readonly JsClass<BaseProvider> BaseClass = Struct<BaseProvider>(new("auth.BaseProvider", [], BaseMethods(own: false)));

    static readonly JsClass<Provider> ProviderClass = Struct<Provider>(new("auth.Provider",
    [
        new("baseProvider", (vm, s) => vm.ToJs(new BaseProvider((Provider)s)), (vm, _, _) =>
        {
            if (vm.CallerThrows) throw new JsErrorException(JsErrorKind.TypeError, "'baseProvider' is read-only");
        }),
    ], BaseMethods(own: true)));

    /// <summary>Makes sure the classes above are registered.</summary>
    public static void Init()
    {
        GC.KeepAlive(TokenClass);
        GC.KeepAlive(BaseClass);
        GC.KeepAlive(ProviderClass);
    }
}
