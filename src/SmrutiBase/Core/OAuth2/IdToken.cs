using System.Buffers.Text;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SmrutiBase.OAuth2;

/// <summary>
/// OpenID id_tokens as PocketBase reads them with golang-jwt v5: <see cref="ParseUnverified"/> (three segments,
/// JSON header and claims, a known "alg"), <see cref="Validate"/> (exp, nbf, optional iat, aud and iss, with a
/// leeway) and <see cref="ValidateSignatureAsync"/> (PocketBase's jwk.ValidateTokenSignature: the key with the
/// token's kid from a JWKS URL, then the signature and the default claim checks without leeway).
/// </summary>
internal static class IdToken
{
    /// <summary>PocketBase's idTokenLeeway: 5 minutes, or PB_ID_TOKEN_LEEWAY seconds.</summary>
    public static readonly TimeSpan Leeway = int.TryParse(Environment.GetEnvironmentVariable("PB_ID_TOKEN_LEEWAY"), out var s)
        ? TimeSpan.FromSeconds(s) : TimeSpan.FromMinutes(5);

    private static readonly HashSet<string> KnownMethods = new(StringComparer.Ordinal)
    {
        "HS256", "HS384", "HS512", "RS256", "RS384", "RS512", "PS256", "PS384", "PS512", "ES256", "ES384", "ES512", "EdDSA", "none",
    };

    internal sealed record Parsed(JsonElement Header, JsonElement Claims, string[] Parts, string Alg);

    private static byte[] DecodeSegment(string segment, string what)
    {
        try
        {
            if (segment.Contains('=')) throw new FormatException();
            return Base64Url.DecodeFromChars(segment.Replace("\r", "").Replace("\n", ""));
        }
        catch (FormatException)
        {
            throw new OAuth2Exception("token is malformed: could not base64 decode " + what);
        }
    }

    public static Parsed ParseUnverified(string token)
    {
        var parts = token.Split('.');
        if (parts.Length != 3) throw new OAuth2Exception("token is malformed: token contains an invalid number of segments");
        JsonElement header, claims;
        try { header = GoJson.ParseV1(DecodeSegment(parts[0], "header")); }
        catch (GoJsonException) { throw new OAuth2Exception("token is malformed: could not JSON decode header"); }
        if (header.ValueKind is not (JsonValueKind.Object or JsonValueKind.Null)) throw new OAuth2Exception("token is malformed: could not JSON decode header");
        try { claims = GoJson.ParseV1(DecodeSegment(parts[1], "claim")); }
        catch (GoJsonException) { throw new OAuth2Exception("token is malformed: could not JSON decode claim"); }
        if (claims.ValueKind is not (JsonValueKind.Object or JsonValueKind.Null)) throw new OAuth2Exception("token is malformed: could not JSON decode claim");
        if (GoJson.At(header, "alg") is not { ValueKind: JsonValueKind.String } alg) throw new OAuth2Exception("token is unverifiable: signing method (alg) is unspecified");
        if (!KnownMethods.Contains(alg.GetString()!)) throw new OAuth2Exception("token is unverifiable: signing method (alg) is unavailable");
        return new Parsed(header, claims, parts, alg.GetString()!);
    }

    /// <summary>MapClaims.parseNumericDate: a number in seconds (0 is "not set"), anything else is invalid.</summary>
    private static DateTimeOffset? NumericDate(JsonElement claims, string key)
    {
        var v = GoJson.At(claims, key);
        if (v.ValueKind == JsonValueKind.Undefined) return null;
        if (v.ValueKind != JsonValueKind.Number || !v.TryGetDouble(out var seconds)) throw new OAuth2Exception($"token has invalid claims: {key} is invalid");
        if (seconds == 0) return null;
        return DateTimeOffset.FromUnixTimeSeconds((long)Math.Truncate(Math.Clamp(seconds, -62135596800, 253402300799)));
    }

    /// <summary>MapClaims.GetIssuer: "" when missing; an error when it isn't a string.</summary>
    public static string Issuer(JsonElement claims, out bool invalid)
    {
        var v = GoJson.At(claims, "iss");
        invalid = v.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.String);
        return v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
    }

    /// <summary>jwt.Validator.Validate with the given options; throws with every failed check.</summary>
    public static void Validate(JsonElement claims, TimeSpan leeway, bool verifyIat = false, bool requireExp = false, string? audience = null, string? issuer = null)
    {
        var now = DateTimeOffset.UtcNow;
        var errors = new List<string>();
        void Try(Func<string?> check)
        {
            try { if (check() is { } e) errors.Add(e); }
            catch (OAuth2Exception ex) { errors.Add(ex.Message); }
        }
        Try(() => NumericDate(claims, "exp") is { } exp
            ? (now < exp + leeway ? null : "token is expired")
            : requireExp ? "token is missing required claim: exp claim is required" : null);
        Try(() => NumericDate(claims, "nbf") is { } nbf && now < nbf - leeway ? "token is not valid yet" : null);
        if (verifyIat) Try(() => NumericDate(claims, "iat") is { } iat && now < iat - leeway ? "token used before issued" : null);
        if (audience is not null) Try(() => CheckAudience(claims, audience));
        if (issuer is not null)
            Try(() =>
            {
                var iss = Issuer(claims, out var invalid);
                if (invalid) return "token has invalid claims: iss is invalid";
                return iss.Length == 0 ? "token is missing required claim: iss claim is required" : iss == issuer ? null : "token has invalid issuer";
            });
        if (errors.Count > 0) throw new OAuth2Exception("token has invalid claims: " + string.Join(", ", errors));
    }

    private static string? CheckAudience(JsonElement claims, string expected)
    {
        var v = GoJson.At(claims, "aud");
        var aud = new List<string>();
        switch (v.ValueKind)
        {
            case JsonValueKind.String: aud.Add(v.GetString()!); break;
            case JsonValueKind.Array:
                foreach (var item in v.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.String) return "aud is invalid";
                    aud.Add(item.GetString()!);
                }
                break;
        }
        if (aud.Count == 0 || string.Concat(aud).Length == 0) return "token is missing required claim: aud claim is required";
        var match = false;
        foreach (var a in aud)
            if (CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(expected))) match = true;
        return match ? null : "token has invalid audience";
    }

    /// <summary>
    /// jwk.ValidateTokenSignature: the kid header picks the first key in the JWKS with that kid and a non-empty alg;
    /// only that alg is accepted; then the signature, then exp and nbf without leeway.
    /// </summary>
    public static async Task ValidateSignatureAsync(string token, string jwksUrl, CancellationToken ct)
    {
        var parsed = ParseUnverified(token);
        var kid = GoJson.At(parsed.Header, "kid") is { ValueKind: JsonValueKind.String } k ? k.GetString()! : "";
        if (kid.Length == 0) throw new OAuth2Exception("missing kid header value");
        var key = await FetchKeyAsync(jwksUrl, kid, ct);
        if (parsed.Alg != GoJson.Str(key, "alg")) throw new OAuth2Exception($"token signature is invalid: signing method {parsed.Alg} is invalid");
        var signature = DecodeSegment(parsed.Parts[2], "signature");
        var signed = Encoding.UTF8.GetBytes(parsed.Parts[0] + "." + parsed.Parts[1]);
        var error = parsed.Alg switch
        {
            "RS256" or "RS384" or "RS512" => RsaKey(key) is { } rsa ? Signatures.VerifyPkcs1(rsa, "SHA" + parsed.Alg[2..], signed, signature) : "key is of invalid type",
            "PS256" or "PS384" or "PS512" => RsaKey(key) is { } rsa ? Signatures.VerifyPss(rsa, "SHA" + parsed.Alg[2..], signed, signature) : "key is of invalid type",
            "EdDSA" => EdKey(key) is { } ed ? Signatures.VerifyEd25519(ed, signed, signature) : "key is of invalid type",
            _ => "key is of invalid type",
        };
        if (error is not null) throw new OAuth2Exception("token signature is invalid: " + error);
        Validate(parsed.Claims, TimeSpan.Zero);
    }

    private static readonly GoType JwksType = GoType.Struct(("keys", GoType.Slice(GoType.Struct(
        ("kty", GoType.Str), ("kid", GoType.Str), ("use", GoType.Str), ("alg", GoType.Str),
        ("e", GoType.Str), ("n", GoType.Str), ("crv", GoType.Str), ("x", GoType.Str)))));

    private static async Task<JsonElement> FetchKeyAsync(string jwksUrl, string kid, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, jwksUrl);
        var res = await OAuth2Client.SendAsync(req, 32 << 20, ct);
        if (res.Status >= 400)
            throw new OAuth2Exception($"failed to fetch JSON Web Key Set from {jwksUrl} ({res.Status}):\n{Encoding.UTF8.GetString(res.Body)}");
        JsonElement root;
        try
        {
            root = GoJson.ParseV2(res.Body);
            GoJson.Check(root, JwksType);
        }
        catch (GoJsonException ex) { throw new OAuth2Exception(ex.Message); }
        foreach (var key in GoJson.Items(root, "keys"))
            if (GoJson.Str(key, "kid") == kid && GoJson.Str(key, "alg").Length > 0) return key;
        throw new OAuth2Exception($"missing JWK with kid \"{kid}\" and non-empty alg");
    }

    // JWK.PublicKey: RSA from n and e, or an Ed25519 OKP key from x; any other kty or curve is an error.
    private static byte[] DecodeKeyPart(string s)
    {
        try { return Base64Url.DecodeFromChars(s.TrimEnd('=').Replace("\r", "").Replace("\n", "")); }
        catch (FormatException) { throw new OAuth2Exception("token is unverifiable: error while executing keyfunc: illegal base64 data"); }
    }

    private static Signatures.RsaKey? RsaKey(JsonElement key)
    {
        if (GoJson.Str(key, "kty") != "RSA") return KeyTypeError(key);
        var e = DecodeKeyPart(GoJson.Str(key, "e"));
        var n = DecodeKeyPart(GoJson.Str(key, "n"));
        // Go: int(new(big.Int).SetBytes(e).Uint64()), so only the low 64 bits count
        var low = e.Length > 8 ? e[^8..] : e;
        var exponent = (long)(ulong)new BigInteger(low, isUnsigned: true, isBigEndian: true);
        return new Signatures.RsaKey(new BigInteger(n, isUnsigned: true, isBigEndian: true), exponent);
    }

    private static byte[]? EdKey(JsonElement key)
    {
        if (GoJson.Str(key, "kty") != "OKP") { KeyTypeError(key); return null; }
        if (GoJson.Str(key, "crv") != "Ed25519") throw new OAuth2Exception($"token is unverifiable: error while executing keyfunc: unsupported OKP curve (must be Ed25519): \"{GoJson.Str(key, "crv")}\"");
        var x = DecodeKeyPart(GoJson.Str(key, "x"));
        if (x.Length != 32) throw new OAuth2Exception($"token is unverifiable: error while executing keyfunc: invalid Ed25519 key length: {x.Length}");
        return x;
    }

    // An RSA token with an OKP key (or the other way round) is "key is of invalid type"; an unknown kty fails earlier.
    private static Signatures.RsaKey? KeyTypeError(JsonElement key) =>
        GoJson.Str(key, "kty") is "RSA" or "OKP" ? null
            : throw new OAuth2Exception($"token is unverifiable: error while executing keyfunc: unsupported kty (must be RSA or OKP): \"{GoJson.Str(key, "kty")}\"");
}
