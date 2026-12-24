using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace SmrutiBase.OAuth2;

/// <summary>A failed step of the OAuth2 flow; the message is what Go would log.</summary>
internal sealed class OAuth2Exception(string message) : Exception(message);

/// <summary>
/// The token from the provider, as golang.org/x/oauth2's Token: the raw response is kept for <see cref="Extra"/>.
/// </summary>
internal sealed class OAuth2Token
{
    public string AccessToken = "", TokenType = "", RefreshToken = "";
    /// <summary>Null is Go's zero time (no expiry).</summary>
    public DateTime? Expiry;
    /// <summary>The response's expires_in, in seconds.</summary>
    public long ExpiresIn;
    /// <summary>The JSON response (an object or null), or the form values of a form-encoded response.</summary>
    public JsonElement RawJson;
    public Dictionary<string, List<string>>? RawForm;

    /// <summary>
    /// Token.Extra: a JSON member as decoded (Undefined when missing), or for a form response the value parsed as
    /// an int64 or float64 when it looks like one, else the string ("" when missing, never nil).
    /// </summary>
    public object? Extra(string key)
    {
        if (RawForm is null) return GoJson.At(RawJson, key) is { ValueKind: not (JsonValueKind.Undefined or JsonValueKind.Null) } v ? v : null;
        var value = RawForm.TryGetValue(key, out var list) && list.Count > 0 ? list[0] : "";
        var s = value.Trim();
        switch (s.Count(c => c == '.'))
        {
            case 0 when long.TryParse(s, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var i) && GoInt(s):
                return i;
            case 1 when GoFloatSyntax(s) && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var f):
                return f;
        }
        return value;
    }

    private static bool GoInt(string s) => s.Length > 0 && (s[0] is '+' or '-' ? s.Length > 1 && s[1..].All(char.IsAsciiDigit) : s.All(char.IsAsciiDigit));
    private static bool GoFloatSyntax(string s) => s.Length > 0 && !s.Contains(' ') && !s.Contains(',');

    /// <summary>Extra as a string only when it is one (Go's <c>token.Extra(key).(string)</c>).</summary>
    public string ExtraString(string key) => Extra(key) switch
    {
        string s => s,
        JsonElement { ValueKind: JsonValueKind.String } e => e.GetString()!,
        _ => "",
    };

    /// <summary>Token.Type: the token type as used in the Authorization header.</summary>
    public string Type() =>
        TokenType.Equals("bearer", StringComparison.OrdinalIgnoreCase) ? "Bearer"
        : TokenType.Equals("mac", StringComparison.OrdinalIgnoreCase) ? "MAC"
        : TokenType.Equals("basic", StringComparison.OrdinalIgnoreCase) ? "Basic"
        : TokenType.Length > 0 ? TokenType : "Bearer";

    /// <summary>Token.Valid's expiry check, with x/oauth2's 10 second margin.</summary>
    public bool Expired => Expiry is { } e && e.AddSeconds(-10) < DateTime.UtcNow;

    /// <summary>PocketBase's types.DateTime of the expiry: "2006-01-02 15:04:05.000Z", or "" for none.</summary>
    public string ExpiryText => Expiry is { } e ? e.ToString("yyyy-MM-dd HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture) : "";
}

/// <summary>
/// The HTTP side of the OAuth2 flow, ported from golang.org/x/oauth2 as PocketBase uses it: the authorization URL,
/// the code exchange (client credentials in a Basic header first, then in the form when that fails, since a new
/// config is made per request and nothing is cached), the token response (form or JSON) and requests made with
/// the token (refreshed first when it expired, as oauth2.Config.Client does).
/// </summary>
internal static class OAuth2Client
{
    private static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        ConnectTimeout = TimeSpan.FromSeconds(30),
        PooledConnectionIdleTimeout = TimeSpan.FromSeconds(90),
        AutomaticDecompression = DecompressionMethods.GZip,
        UseCookies = false,
        MaxAutomaticRedirections = 10,
    })
    { Timeout = Timeout.InfiniteTimeSpan };

    private const int TokenBodyLimit = 1 << 20;
    private const int BodyLimit = 32 << 20;

    /// <summary>oauth2.Config.AuthCodeURL with extra parameters; keys are sorted as url.Values.Encode does.</summary>
    public static string AuthCodeUrl(Provider p, string state, IEnumerable<KeyValuePair<string, string>> extra)
    {
        var v = new Dictionary<string, string>(StringComparer.Ordinal) { ["response_type"] = "code", ["client_id"] = p.ClientId };
        if (p.RedirectUrl.Length > 0) v["redirect_uri"] = p.RedirectUrl;
        if (p.Scopes.Count > 0) v["scope"] = string.Join(" ", p.Scopes);
        if (state.Length > 0) v["state"] = state;
        foreach (var (key, value) in extra) v[key] = value;
        return p.AuthUrl + (p.AuthUrl.Contains('?') ? "&" : "?") + GoJson.EncodeValues(v);
    }

    /// <summary>oauth2.Config.Exchange; with PKCE the code_verifier is sent even when empty.</summary>
    public static Task<OAuth2Token> ExchangeAsync(Provider p, string code, string? codeVerifier, CancellationToken ct)
    {
        var v = new Dictionary<string, string>(StringComparer.Ordinal) { ["grant_type"] = "authorization_code", ["code"] = code };
        if (p.RedirectUrl.Length > 0) v["redirect_uri"] = p.RedirectUrl;
        if (codeVerifier is not null) v["code_verifier"] = codeVerifier;
        return RetrieveTokenAsync(p, v, ct);
    }

    private static async Task<OAuth2Token> RetrieveTokenAsync(Provider p, Dictionary<string, string> v, CancellationToken ct)
    {
        OAuth2Token token;
        try
        {
            token = await RoundTripAsync(p, v, inHeader: true, ct);
        }
        catch (OAuth2Exception)
        {
            token = await RoundTripAsync(p, v, inHeader: false, ct);
        }
        if (token.RefreshToken.Length == 0 && v.TryGetValue("refresh_token", out var rt)) token.RefreshToken = rt;
        return token;
    }

    private static async Task<OAuth2Token> RoundTripAsync(Provider p, Dictionary<string, string> v, bool inHeader, CancellationToken ct)
    {
        var form = new Dictionary<string, string>(v, StringComparer.Ordinal);
        if (!inHeader)
        {
            if (p.ClientId.Length > 0) form["client_id"] = p.ClientId;
            if (p.ClientSecret.Length > 0) form["client_secret"] = p.ClientSecret;
        }
        using var req = new HttpRequestMessage(HttpMethod.Post, p.TokenUrl)
        {
            Content = new ByteArrayContent(Encoding.UTF8.GetBytes(GoJson.EncodeValues(form))),
        };
        req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/x-www-form-urlencoded");
        if (inHeader)
        {
            var basic = GoJson.QueryEscape(p.ClientId) + ":" + GoJson.QueryEscape(p.ClientSecret);
            req.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(basic)));
        }
        var res = await SendAsync(req, TokenBodyLimit, ct);
        var failureStatus = res.Status is < 200 or > 299;
        var retrieveError = $"oauth2: cannot fetch token: {res.Status}{(res.Reason.Length > 0 ? " " + res.Reason : "")}\nResponse: {Encoding.UTF8.GetString(res.Body)}";
        var token = new OAuth2Token();
        string errorCode;
        if (MediaType(res.ContentType) is "application/x-www-form-urlencoded" or "text/plain")
        {
            var values = GoJson.ParseQuery(Encoding.UTF8.GetString(res.Body), out var parseError);
            if (parseError is not null) throw new OAuth2Exception(failureStatus ? retrieveError : "oauth2: cannot parse response: " + parseError);
            string Get(string key) => values.TryGetValue(key, out var list) && list.Count > 0 ? list[0] : "";
            errorCode = ErrorText(Get("error"), Get("error_description"), Get("error_uri"));
            token.AccessToken = Get("access_token");
            token.TokenType = Get("token_type");
            token.RefreshToken = Get("refresh_token");
            token.RawForm = values;
            // strconv.Atoi: anything but a plain integer is 0
            var expires = Get("expires_in");
            if (GoAtoi(expires) is var secs && secs != 0) (token.ExpiresIn, token.Expiry) = (secs, DateTime.UtcNow.AddSeconds(secs));
        }
        else
        {
            try
            {
                var root = GoJson.ParseV1(res.Body);
                ReadTokenJson(root, token, out errorCode);
                token.RawJson = root.ValueKind == JsonValueKind.Object ? root : default;
            }
            catch (GoJsonException ex)
            {
                throw new OAuth2Exception(failureStatus ? retrieveError : "oauth2: cannot parse json: " + ex.Message);
            }
        }
        if (failureStatus || errorCode.Length > 0) throw new OAuth2Exception(errorCode.Length > 0 ? "oauth2: " + errorCode : retrieveError);
        if (token.AccessToken.Length == 0) throw new OAuth2Exception("oauth2: server response missing access_token");
        return token;
    }

    // RetrieveError.Error(): the code, the description and the link, each quoted, those there are
    private static string ErrorText(string code, string description, string uri) => code.Length == 0 ? ""
        : Go.Quote(code) + (description.Length > 0 ? " " + Go.Quote(description) : "") + (uri.Length > 0 ? " " + Go.Quote(uri) : "");

    private static long GoAtoi(string s)
    {
        if (s.Length == 0) return 0;
        var digits = s[0] is '+' or '-' ? s[1..] : s;
        if (digits.Length == 0 || !digits.All(char.IsAsciiDigit)) return 0;
        return long.TryParse(s, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n) ? n : 0;
    }

    /// <summary>
    /// x/oauth2's tokenJSON through encoding/json v1: member names match case-insensitively (an exact match is
    /// preferred, the last one wins), a value of the wrong type fails the whole decode, and expires_in takes a
    /// number or a numeric string that must be an integer (capped at MaxInt32).
    /// </summary>
    private static void ReadTokenJson(JsonElement root, OAuth2Token token, out string errorCode)
    {
        errorCode = "";
        if (root.ValueKind == JsonValueKind.Null) return;
        if (root.ValueKind != JsonValueKind.Object) throw new GoJsonException("json: cannot unmarshal into Go value of type internal.tokenJSON");
        string[] fields = ["access_token", "token_type", "refresh_token", "expires_in", "error", "error_description", "error_uri"];
        var strings = new Dictionary<string, string>(StringComparer.Ordinal);
        long expiresIn = 0;
        string? typeError = null;
        foreach (var p in root.EnumerateObject())
        {
            var field = fields.FirstOrDefault(f => f == p.Name) ?? fields.FirstOrDefault(f => f.Equals(p.Name, StringComparison.OrdinalIgnoreCase));
            if (field is null) continue;
            var value = p.Value;
            if (field == "expires_in")
            {
                if (value.ValueKind == JsonValueKind.Null) continue;
                var text = value.ValueKind switch
                {
                    JsonValueKind.Number => value.GetRawText(),
                    JsonValueKind.String when IsJsonNumber(value.GetString()!) => value.GetString()!,
                    _ => throw new GoJsonException("json: invalid expires_in"),
                };
                if (!long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n) || text.StartsWith('+'))
                    throw new GoJsonException($"strconv.ParseInt: parsing \"{text}\": invalid syntax");
                expiresIn = Math.Min(n, int.MaxValue);
                continue;
            }
            switch (value.ValueKind)
            {
                case JsonValueKind.String: strings[field] = value.GetString()!; break;
                case JsonValueKind.Null: break;
                default: typeError ??= $"json: cannot unmarshal {value.ValueKind} into Go struct field tokenJSON.{field} of type string"; break;
            }
        }
        if (typeError is not null) throw new GoJsonException(typeError);
        string S(string key) => strings.TryGetValue(key, out var s) ? s : "";
        token.AccessToken = S("access_token");
        token.TokenType = S("token_type");
        token.RefreshToken = S("refresh_token");
        if (expiresIn != 0) (token.ExpiresIn, token.Expiry) = (expiresIn, DateTime.UtcNow.AddSeconds(expiresIn));
        errorCode = ErrorText(S("error"), S("error_description"), S("error_uri"));
    }

    private static bool IsJsonNumber(string s) =>
        System.Text.RegularExpressions.Regex.IsMatch(s, @"^-?(0|[1-9][0-9]*)(\.[0-9]+)?([eE][+-]?[0-9]+)?\z");

    private static string MediaType(string? contentType)
    {
        if (string.IsNullOrEmpty(contentType)) return "";
        var semi = contentType.IndexOf(';');
        return (semi < 0 ? contentType : contentType[..semi]).Trim().ToLowerInvariant();
    }

    internal readonly record struct Response(int Status, string Reason, string? ContentType, byte[] Body);

    /// <summary>url.Error's Op: "Get", "Post".</summary>
    internal static string Op(HttpRequestMessage req) => req.Method.Method[..1] + req.Method.Method[1..].ToLowerInvariant();

    /// <summary>A GET or POST made with the token, as oauth2.Config.Client sends it.</summary>
    public static async Task<Response> SendWithTokenAsync(Provider p, OAuth2Token token, HttpRequestMessage req, CancellationToken ct)
    {
        if (token.Expired)
        {
            // the client's transport asks for the token, so its error comes inside the request's
            var prefix = $"{Op(req)} \"{req.RequestUri}\": ";
            if (token.RefreshToken.Length == 0) throw new OAuth2Exception(prefix + "oauth2: token expired and refresh token is not set");
            try { token = await RetrieveTokenAsync(p, new(StringComparer.Ordinal) { ["grant_type"] = "refresh_token", ["refresh_token"] = token.RefreshToken }, ct); }
            catch (OAuth2Exception ex) { throw new OAuth2Exception(prefix + ex.Message); }
        }
        req.Headers.TryAddWithoutValidation("Authorization", token.Type() + " " + token.AccessToken);
        return await SendAsync(req, BodyLimit, ct);
    }

    /// <summary>A plain request (JWKS, avatars use their own client).</summary>
    public static async Task<Response> SendAsync(HttpRequestMessage req, int limit, CancellationToken ct)
    {
        var url = req.RequestUri?.ToString() ?? "";
        if (req.RequestUri is { Scheme: "https" } && S3.S3Client.TlsProblem.Value is { } problem)
            throw new OAuth2Exception($"{Op(req)} \"{url}\": {problem}");
        req.Headers.UserAgent.ParseAdd("SmrutiBase");
        try
        {
            using var res = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            await using var stream = await res.Content.ReadAsStreamAsync(ct);
            using var buffer = new MemoryStream();
            var chunk = new byte[16384];
            int n;
            while ((n = await stream.ReadAsync(chunk, ct)) > 0)
            {
                buffer.Write(chunk, 0, Math.Min(n, limit - (int)buffer.Length));
                if (buffer.Length >= limit) break;
            }
            var contentType = res.Content.Headers.TryGetValues("Content-Type", out var types) ? types.FirstOrDefault() : null;
            return new Response((int)res.StatusCode, res.ReasonPhrase ?? "", contentType, buffer.ToArray());
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException or InvalidOperationException)
        {
            throw new OAuth2Exception($"{Op(req)} \"{url}\": " + (ex is OperationCanceledException ? "context deadline exceeded" : ex.Message));
        }
    }
}
