using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SmrutiBase;

public sealed class AuthInfo
{
    internal AuthInfo(Collection collection, Rec record) => (Collection, Record) = (collection, record);

    public Collection Collection { get; }
    public Rec Record { get; }
    public string Id => Record.Id;
    public bool IsSuperuser => Collection.IsSuperusers;
}

/// <summary>
/// HS256 tokens with PocketBase's claims. The key is the record's tokenKey + the collection's secret for that token
/// type (authToken, fileToken, ...), so changing one type's secret or the record's tokenKey invalidates its tokens.
/// </summary>
internal static class Jwt
{
    private static readonly string HeaderPart = Base64Url.EncodeToString("""{"alg":"HS256","typ":"JWT"}"""u8);

    /// <summary>A refreshable auth token lasting the collection's authToken.duration (Record.NewAuthToken).</summary>
    public static string CreateAuth(Collection c, Rec r) => Sign(c, r, c.Auth.AuthToken.Duration, "auth", refreshable: true);

    /// <summary>A non-refreshable auth token (impersonate); a duration of 0 means the collection's authToken.duration.</summary>
    public static string CreateStatic(Collection c, Rec r, long durationSeconds) =>
        Sign(c, r, durationSeconds > 0 ? durationSeconds : c.Auth.AuthToken.Duration, "auth", refreshable: false);

    /// <summary>A short-lived token for protected files and backup downloads (claim type "file", never accepted as auth).</summary>
    public static string CreateFile(Collection c, Rec r) => Sign(c, r, c.Auth.FileToken.Duration, "file", refreshable: null);

    /// <summary>Record.NewVerificationToken: claim type "verification" with the record's email.</summary>
    public static string CreateVerification(Collection c, Rec r) =>
        Sign(c, r, c.Auth.VerificationToken.Duration, "verification", refreshable: null, email: r.RawGet("email") as string ?? "");

    /// <summary>Record.NewPasswordResetToken: claim type "passwordReset" with the record's email.</summary>
    public static string CreatePasswordReset(Collection c, Rec r) =>
        Sign(c, r, c.Auth.PasswordResetToken.Duration, "passwordReset", refreshable: null, email: r.RawGet("email") as string ?? "");

    /// <summary>Record.NewEmailChangeToken: claim type "emailChange" with the current and the new email.</summary>
    public static string CreateEmailChange(Collection c, Rec r, string newEmail) =>
        Sign(c, r, c.Auth.EmailChangeToken.Duration, "emailChange", refreshable: null, email: r.RawGet("email") as string ?? "", newEmail: newEmail);

    // The claims are written in Go's map order (sorted keys), as PocketBase's tokens have them.
    private static string Sign(Collection c, Rec r, long durationSeconds, string type, bool? refreshable, string? email = null, string? newEmail = null)
    {
        var exp = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + durationSeconds;
        var payload = Json.WriteBytes(w =>
        {
            w.WriteStartObject();
            w.WriteString("collectionId", c.Id);
            if (email is not null) w.WriteString("email", email);
            w.WriteNumber("exp", exp);
            w.WriteString("id", r.Id);
            if (newEmail is not null) w.WriteString("newEmail", newEmail);
            if (refreshable is { } rf) w.WriteBoolean("refreshable", rf);
            w.WriteString("type", type);
            w.WriteEndObject();
        });
        var unsigned = HeaderPart + "." + Base64Url.EncodeToString(payload);
        Span<byte> sig = stackalloc byte[32];
        Crypto.HmacSha256(Key(c, r, type), Encoding.ASCII.GetBytes(unsigned), sig);
        return unsigned + "." + Base64Url.EncodeToString(sig);
    }

    private static byte[] Key(Collection c, Rec r, string type) => Encoding.UTF8.GetBytes((r.RawGet("tokenKey") as string ?? "") + type switch
    {
        "file" => c.Auth.FileToken.Secret,
        "verification" => c.Auth.VerificationToken.Secret,
        "passwordReset" => c.Auth.PasswordResetToken.Secret,
        "emailChange" => c.Auth.EmailChangeToken.Secret,
        _ => c.Auth.AuthToken.Secret,
    });

    internal readonly record struct Claims(string Id, string CollectionId, string Type, long Exp, bool Refreshable);

    public static Claims? ReadUnverified(string token)
    {
        var parts = token.Split('.');
        if (parts.Length != 3) return null;
        try
        {
            using var doc = Json.Parse(Base64Url.DecodeFromChars(parts[1]));
            var e = doc.RootElement;
            if (e.ValueKind != JsonValueKind.Object) return null;
            return new Claims(
                Field.Str(e, "id"), Field.Str(e, "collectionId"), Field.Str(e, "type"),
                e.TryGetProperty("exp", out var exp) && exp.ValueKind == JsonValueKind.Number ? exp.GetInt64() : 0,
                Field.Bool(e, "refreshable"));
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            return null;
        }
    }

    public static bool Verify(string token, Collection c, Rec r, string type)
    {
        var dot = token.LastIndexOf('.');
        if (dot < 0) return false;
        Span<byte> expected = stackalloc byte[32];
        Crypto.HmacSha256(Key(c, r, type), Encoding.ASCII.GetBytes(token[..dot]), expected);
        Span<byte> actual = stackalloc byte[64];
        int written;
        // TryDecodeFromChars still throws on some bad input (a last character with stray bits): that is a bad signature too
        try { if (!Base64Url.TryDecodeFromChars(token.AsSpan(dot + 1), actual, out written)) return false; }
        catch (FormatException) { return false; }
        return written == 32 && CryptographicOperations.FixedTimeEquals(actual[..written], expected);
    }

    /// <summary>Loads the auth record for a token (one DB read per request, as PocketBase does).</summary>
    public static AuthInfo? Load(AppState app, string header) =>
        LoadTyped(app, header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? header[7..] : header, "auth");

    /// <summary>Loads the record behind a file token (?token=...).</summary>
    public static AuthInfo? LoadFile(AppState app, string token) => LoadTyped(app, token, "file");

    /// <summary>FindAuthRecordByToken for one token type ("verification", "passwordReset", "emailChange"): signature and expiry checked.</summary>
    public static AuthInfo? FindByToken(AppState app, string token, string type) => LoadTyped(app, token, type);

    private static AuthInfo? LoadTyped(AppState app, string token, string type)
    {
        if (ReadUnverified(token) is not { } claims || claims.Type != type) return null;
        if (claims.Exp < DateTimeOffset.UtcNow.ToUnixTimeSeconds()) return null;
        if (app.Collections.Find(claims.CollectionId) is not { IsAuth: true } c) return null;
        var rec = app.Records.FindById(c, claims.Id);
        return rec is not null && Verify(token, c, rec, type) ? new AuthInfo(c, rec) : null;
    }

    /// <summary>
    /// PocketBase's FindAuthRecordByToken with its errors: a <see cref="KeyNotFoundException"/> for a record or collection
    /// that isn't there, a <see cref="GoJwtException"/> for anything wrong with the token. Requests use the quicker <see cref="Load"/>.
    /// </summary>
    internal static Rec FindAuthRecordByToken(SmrutiApp app, string token, string[] validTypes)
    {
        if (token.Length == 0) throw new GoJwtException("missing token");
        var claims = GoJwt.ParseUnverified(token).Claims;
        if (GoJwt.ValidationError(claims, verifyIat: true) is { } invalid) throw new GoJwtException(invalid);
        var id = claims.GetValueOrDefault("id") as string ?? "";
        var collectionId = claims.GetValueOrDefault("collectionId") as string ?? "";
        var type = claims.GetValueOrDefault("type") as string ?? "";
        if (id.Length == 0 || collectionId.Length == 0 || type.Length == 0) throw new GoJwtException("missing or invalid token claims");
        if (validTypes.Length > 0 && !validTypes.Contains(type, StringComparer.Ordinal))
            throw new GoJwtException("invalid token type " + Go.Quote(type) + ", expects " + Go.Quote(string.Join(',', validTypes)));
        app.CheckContext();
        var c = app.State.Collections.Find(collectionId) ?? throw new KeyNotFoundException(DbxError.NoRowsText);
        var record = app.State.Records.FindById(c, id) ?? throw new KeyNotFoundException(DbxError.NoRowsText);
        if (!c.IsAuth) throw new GoJwtException("the token is not associated to an auth collection record");
        var auth = c.Auth;
        var secret = type switch
        {
            "auth" => auth.AuthToken.Secret,
            "file" => auth.FileToken.Secret,
            "verification" => auth.VerificationToken.Secret,
            "passwordReset" => auth.PasswordResetToken.Secret,
            "emailChange" => auth.EmailChangeToken.Secret,
            _ => throw new GoJwtException("unknown token type " + type),
        };
        GoJwt.ParseHs256(token, record.TokenKey() + secret);
        return record;
    }

    /// <summary>What is wrong with a token that <see cref="LoadFile"/> refused, for the request log.</summary>
    internal static string? WhyInvalid(SmrutiApp app, string token, string type)
    {
        try { FindAuthRecordByToken(app, token, [type]); }
        catch (Exception ex) when (ex is GoJwtException or KeyNotFoundException) { return ex.Message; }
        return null;
    }

    // The salt comes from Crypto (no OpenSSL on Linux); BCrypt.Net's own salt generator would use .NET's RNG.
    /// <summary>bcrypt with the password field's cost (0 = bcrypt's default, 10).</summary>
    public static string HashPassword(string password, int cost = 0) =>
        BCrypt.Net.BCrypt.HashPassword(password, Crypto.BcryptSalt(cost is >= 4 and <= 31 ? cost : 10));

    public static bool CheckPassword(string password, string hash)
    {
        if (string.IsNullOrEmpty(hash)) return false;
        try { return BCrypt.Net.BCrypt.Verify(password, hash); }
        catch (BCrypt.Net.SaltParseException) { return false; }
    }
}
