using System.Security.Cryptography;
using System.Text;

namespace SmrutiBase;

/// <summary>An error from <see cref="GoJwt"/>, worded as golang-jwt v5 words it (with its wrapped causes).</summary>
internal sealed class GoJwtException(string message) : Exception(message);

/// <summary>
/// The parts of golang-jwt v5 that PocketBase's security package uses (security.ParseUnverifiedJWT, ParseJWT and
/// NewJWT): splitting and decoding a token (raw URL base64, encoding/json v1 into map[string]any), the signing
/// method lookup, HS256 signatures, and the claim checks of its Validator (exp, nbf and, when asked, iat, without
/// leeway). Every error carries golang-jwt's text and its causes ("token is malformed: could not base64 decode header:
/// illegal base64 data at input byte 0").
/// </summary>
internal static class GoJwt
{
    // the signing methods golang-jwt registers
    private static readonly HashSet<string> KnownMethods = new(StringComparer.Ordinal)
    {
        "HS256", "HS384", "HS512", "RS256", "RS384", "RS512", "PS256", "PS384", "PS512", "ES256", "ES384", "ES512", "EdDSA", "none",
    };

    internal sealed record Token(Dictionary<string, object?> Claims, string Alg, string[] Parts, byte[] Signature);

    /// <summary>
    /// Parser.ParseUnverified with jwt.MapClaims (golang-jwt v5.3.1, the version in the pinned PocketBase): the claims
    /// (empty for a JSON null), the signing method and the decoded signature, checked in that order.
    /// </summary>
    public static Token ParseUnverified(string token)
    {
        if (Split(token) is not { } parts) throw new GoJwtException("token is malformed: token contains an invalid number of segments");
        Dictionary<string, object?>? header;
        try
        {
            header = GoJsonV1.Unmarshal(DecodeSegment(parts[0], "header"), "map[string]interface {}");
        }
        catch (GoJsonV1Exception ex)
        {
            throw new GoJwtException("token is malformed: could not JSON decode header: " + ex.Message);
        }
        Dictionary<string, object?> claims;
        try
        {
            claims = GoJsonV1.Unmarshal(DecodeSegment(parts[1], "claim"), "jwt.MapClaims") ?? [];
        }
        catch (GoJsonV1Exception ex)
        {
            throw new GoJwtException("token is malformed: could not JSON decode claim: " + ex.Message);
        }
        if (header?.GetValueOrDefault("alg") is not string alg) throw new GoJwtException("token is unverifiable: signing method (alg) is unspecified");
        if (!KnownMethods.Contains(alg)) throw new GoJwtException("token is unverifiable: signing method (alg) is unavailable");
        return new Token(claims, alg, parts, DecodeSegment(parts[2], "signature"));
    }

    /// <summary>The claims that ParseUnverifiedJWT returns when the caller ignores its error: none when the head or they can't be read.</summary>
    public static Dictionary<string, object?> UnverifiedClaims(string token)
    {
        if (Split(token) is not { } parts) return [];
        try
        {
            GoJsonV1.Unmarshal(DecodeSegment(parts[0], "header"), "map[string]interface {}");
            return GoJsonV1.Unmarshal(DecodeSegment(parts[1], "claim"), "jwt.MapClaims") ?? [];
        }
        catch (Exception ex) when (ex is GoJwtException or GoJsonV1Exception) { return []; }
    }

    /// <summary>
    /// PocketBase's security.ParseJWT: a parser that accepts only HS256, the signature checked with the key, then the
    /// default claim checks (exp and nbf).
    /// </summary>
    public static Dictionary<string, object?> ParseHs256(string token, string key)
    {
        var t = ParseUnverified(token);
        if (t.Alg != "HS256") throw new GoJwtException("token signature is invalid: signing method " + t.Alg + " is invalid");
        Span<byte> expected = stackalloc byte[32];
        Crypto.HmacSha256(Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes(t.Parts[0] + "." + t.Parts[1]), expected);
        if (!CryptographicOperations.FixedTimeEquals(expected, t.Signature)) throw new GoJwtException("token signature is invalid: signature is invalid");
        if (ValidationError(t.Claims, verifyIat: false) is { } invalid) throw new GoJwtException("token has invalid claims: " + invalid);
        return t.Claims;
    }

    /// <summary>
    /// jwt.Validator.Validate without leeway: exp, nbf and (with <paramref name="verifyIat"/>) iat, each optional; the
    /// failures joined with ", ", or null when the claims pass.
    /// </summary>
    public static string? ValidationError(Dictionary<string, object?> claims, bool verifyIat)
    {
        // a NumericDate is truncated to whole seconds, so comparing with the current second is exact
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var errors = new List<string>();
        if (Check(claims, "exp", out var exp) is { } e1) errors.Add(e1);
        else if (exp is { } x && now >= x) errors.Add("token is expired");
        if (Check(claims, "nbf", out var nbf) is { } e2) errors.Add(e2);
        else if (nbf is { } n && now < n) errors.Add("token is not valid yet");
        if (verifyIat)
        {
            if (Check(claims, "iat", out var iat) is { } e3) errors.Add(e3);
            else if (iat is { } i && now < i) errors.Add("token used before issued");
        }
        return errors.Count == 0 ? null : string.Join(", ", errors);
    }

    // MapClaims.parseNumericDate: missing or 0 is "not set", a number is seconds, anything else (null included) is
    // "invalid type for claim: KEY is invalid".
    private static string? Check(Dictionary<string, object?> claims, string key, out long? seconds)
    {
        seconds = null;
        if (!claims.TryGetValue(key, out var v)) return null;
        if (v is not double d) return "invalid type for claim: " + key + " is invalid";
        if (d == 0) return null;
        // newNumericDateFromSeconds then Truncate(time.Second): rounded down
        seconds = GoCast.Truncate(Math.Floor(d));
        return null;
    }

    /// <summary>
    /// PocketBase's security.NewJWT: {"exp": now + duration (Unix seconds)} with the payload's entries over it, as an
    /// HS256 token signed with the key. Values Go's JSON can't write fail with its text (see <see cref="GoJsonV1.Marshal"/>).
    /// </summary>
    public static string NewHs256(IEnumerable<KeyValuePair<string, object?>>? payload, string key, long durationSeconds, Func<object, string?>? typeName = null)
    {
        // time.Now().Add(time.Duration(secDuration) * time.Second).Unix(), with Go's wrapping int64 multiplication
        var nowNs = (DateTime.UtcNow - DateTime.UnixEpoch).Ticks * 100;
        var durationNs = unchecked(durationSeconds * 1_000_000_000L);
        var expNs = (Int128)nowNs + durationNs;
        var exp = (long)(expNs >= 0 ? expNs / 1_000_000_000 : (expNs - 999_999_999) / 1_000_000_000);
        var claims = new Dictionary<string, object?>(StringComparer.Ordinal) { ["exp"] = exp };
        if (payload is not null) foreach (var (k, v) in payload) claims[k] = v;

        string header, body;
        try
        {
            header = GoJsonV1.Marshal(new Dictionary<string, object?> { ["alg"] = "HS256", ["typ"] = "JWT" });
            body = GoJsonV1.Marshal(claims, typeName);
        }
        catch (GoJsonV1Exception ex)
        {
            throw new GoJwtException(ex.Message);
        }
        var signingString = GoBase64.RawUrl.Encode(Encoding.UTF8.GetBytes(header)) + "." + GoBase64.RawUrl.Encode(Encoding.UTF8.GetBytes(body));
        Span<byte> signature = stackalloc byte[32];
        Crypto.HmacSha256(Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes(signingString), signature);
        return signingString + "." + GoBase64.RawUrl.Encode(signature);
    }

    // splitToken: exactly three parts.
    private static string[]? Split(string token)
    {
        var first = token.IndexOf('.');
        if (first < 0) return null;
        var second = token.IndexOf('.', first + 1);
        if (second < 0) return null;
        if (token.IndexOf('.', second + 1) >= 0) return null;
        return [token[..first], token[(first + 1)..second], token[(second + 1)..]];
    }

    // Parser.DecodeSegment: raw URL base64 (no padding, not strict).
    private static byte[] DecodeSegment(string segment, string what)
    {
        try
        {
            return GoBase64.RawUrl.Decode(segment);
        }
        catch (GoBase64Exception ex)
        {
            throw new GoJwtException("token is malformed: could not base64 decode " + what + ": " + ex.Message);
        }
    }
}
