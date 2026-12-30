using System.Collections.Concurrent;
using System.Text.Json;

namespace SmrutiBase;

/// <summary>
/// The e-mail flows of auth collections, ported from PocketBase's apis/record_auth_verification_*,
/// record_auth_password_reset_* and record_auth_email_change_*: request a link by e-mail, then confirm with its token.
/// A request for an unknown address still answers 204, and a second request within 2 minutes sends nothing.
/// </summary>
internal static partial class RecordsApi
{
    private static void MapEmailRoutes(RouterGroup g, AppState s)
    {
        g.Post("/request-password-reset", e => RequestPasswordReset(e, s, e.PathValue("collection"))).Bind(Apis.CollectionPathRateLimit("", "requestPasswordReset"));
        g.Post("/confirm-password-reset", e => ConfirmPasswordReset(e, s, e.PathValue("collection"))).Bind(Apis.CollectionPathRateLimit("", "confirmPasswordReset"));
        g.Post("/request-verification", e => RequestVerification(e, s, e.PathValue("collection"))).Bind(Apis.CollectionPathRateLimit("", "requestVerification"));
        g.Post("/confirm-verification", e => ConfirmVerification(e, s, e.PathValue("collection"))).Bind(Apis.CollectionPathRateLimit("", "confirmVerification"));
        g.Post("/request-email-change", e => RequestEmailChange(e, s, e.PathValue("collection")))
            .Bind(Apis.CollectionPathRateLimit("", "requestEmailChange"), Apis.RequireSameCollectionContextAuth());
        g.Post("/confirm-email-change", e => ConfirmEmailChange(e, s, e.PathValue("collection"))).Bind(Apis.CollectionPathRateLimit("", "confirmEmailChange"));
    }

    /// <summary>PocketBase's app.Store() keys that stop a second e-mail for 2 minutes (cleared at restart, kept in memory).</summary>
    private static readonly ConcurrentDictionary<string, long> ResendKeys = new(StringComparer.Ordinal);

    private static bool HasResendKey(string key)
    {
        if (!ResendKeys.TryGetValue(key, out var until)) return false;
        if (until > Environment.TickCount64) return true;
        ResendKeys.TryRemove(key, out _);
        return false;
    }

    private static void SetResendKey(string key)
    {
        var now = Environment.TickCount64;
        ResendKeys[key] = now + 120_000;
        if (ResendKeys.Count > 10_000)
            foreach (var (k, until) in ResendKeys)
                if (until <= now) ResendKeys.TryRemove(k, out _);
    }

    /// <summary>Forgets the resend guards, as PocketBase's restart after a restore does.</summary>
    internal static void ClearResendKeys() => ResendKeys.Clear();

    private static string VerificationResendKey(Rec r) => "@limitVerificationEmail_" + r.Collection.Id + r.Id;
    private static string PasswordResetResendKey(Rec r) => "@limitPasswordResetEmail_" + r.Collection.Id + r.Id;

    private static Task NoContent(HttpContext ctx)
    {
        RequestEvent.WriteStatus(ctx, 204);
        return Task.CompletedTask;
    }

    // PocketBase's "eagerly write 204 response as a very basic measure against emails enumeration": the client gets
    // 204, and the request log gets the error.
    private static AnsweredException NoContentThen(HttpContext ctx, string error)
    {
        RequestEvent.WriteStatus(ctx, 204);
        return new AnsweredException(error);
    }

    // FindAuthRecordByEmail's error for an unknown address, wrapped as PocketBase's request handlers wrap it.
    private static string NoRecordError(Collection c, string email) => $"failed to fetch {c.Name} record with email {email}: sql: no rows in result set";

    // PocketBase's forms for these routes (string fields only), as BindBody decodes a body into them.
    private static readonly GoShape RequestVerificationForm = GoShape.Struct("apis.recordRequestVerificationForm", ("email", GoShape.String));
    private static readonly GoShape ConfirmVerificationForm = GoShape.Struct("apis.recordConfirmVerificationForm", ("token", GoShape.String));
    private static readonly GoShape RequestPasswordResetForm = GoShape.Struct("apis.recordRequestPasswordResetForm", ("email", GoShape.String));
    private static readonly GoShape ConfirmPasswordResetForm = GoShape.Struct("apis.recordConfirmPasswordResetForm",
        ("token", GoShape.String), ("password", GoShape.String), ("passwordConfirm", GoShape.String));
    private static readonly GoShape RequestEmailChangeForm = GoShape.Struct("apis.emailChangeRequestForm", ("newEmail", GoShape.String));
    private static readonly GoShape ConfirmEmailChangeForm = GoShape.Struct("apis.EmailChangeConfirmForm", ("token", GoShape.String), ("password", GoShape.String));

    /// <summary>Binds the body into a form of string fields as Go's BindBody does, and returns them in the form's order.</summary>
    private static async Task<string[]> BindStringsAsync(HttpContext ctx, GoShape form)
    {
        // only PocketBase's recordConfirmPasswordReset answers every load error with the route's own message
        using var payload = await BindFormAsync(ctx, form, wrapApiErrors: form == ConfirmPasswordResetForm);
        return [.. form.FieldNames.Select(n => payload.String(n))];
    }

    /// <summary>validation.Required, Length(1, 255) and is.EmailFormat, stopping at the first failure.</summary>
    private static FieldError? EmailFieldError(string email) =>
        RequiredLength(email) ?? (Validators.IsEmail(email) ? null : ("validation_is_email", "Must be a valid email address."));

    /// <summary>A token claim as Go reads it from the unverified payload (spf13/cast's ToString, or only a string).</summary>
    private static string Claim(string token, string name, bool castToString = true)
    {
        var parts = token.Split('.');
        if (parts.Length != 3) return "";
        try
        {
            using var doc = Json.Parse(System.Buffers.Text.Base64Url.DecodeFromChars(parts[1]));
            if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty(name, out var v)) return "";
            return v.ValueKind switch
            {
                JsonValueKind.String => v.GetString()!,
                JsonValueKind.Number when castToString => GoFloat.F(v.GetDouble()),
                JsonValueKind.True when castToString => "true",
                JsonValueKind.False when castToString => "false",
                _ => "",
            };
        }
        catch (Exception ex) when (ex is FormatException or JsonException) { return ""; }
    }

    // ---- verification ----

    /// <summary>POST /request-verification {email}: sends a verification link to an unverified record, in the background.</summary>
    private static async Task RequestVerification(RequestEvent e, AppState s, string name)
    {
        var ctx = e.HttpContext;
        var c = AuthCollection(s, name);
        if (c.IsSuperusers) throw ApiException.BadRequest("All superusers are verified by default.");
        var email = (await BindStringsAsync(ctx, RequestVerificationForm))[0];
        if (EmailFieldError(email) is { } error) throw new ApiException(400, FormError, new Dictionary<string, FieldError> { ["email"] = error });

        var rec = FindByEmail(s, c, email);
        // An unknown address, a recent request or a verified record all answer 204 without an e-mail.
        if (rec is null) throw NoContentThen(ctx, NoRecordError(c, email));
        var resendKey = VerificationResendKey(rec);
        if (rec.RawGet("verified") is not (1L or true) && HasResendKey(resendKey))
            throw NoContentThen(ctx, "try again later - you've already requested a verification email");

        await s.App.RecordRequestVerificationRequestHook.Trigger(new RecordRequestVerificationRequestEvent(e, c, rec), async ve =>
        {
            var target = ve.Record;
            if (target.RawGet("verified") is 1L or true)
            {
                await NoContent(ctx);
                return;
            }
            _ = Task.Run(async () =>
            {
                try { await Mailer.SendRecordVerificationAsync(s, target); }
                catch (Exception ex) { s.Logs.AddApp(8, "Failed to send verification email", ("error", ex.Message)); }
                SetResendKey(resendKey);
            });
            await WriteAfterSuccessTx(true, s, () => NoContent(ctx));
        });
    }

    /// <summary>POST /confirm-verification {token}: marks the token's record verified (a used token still answers 204).</summary>
    private static async Task ConfirmVerification(RequestEvent e, AppState s, string name)
    {
        var ctx = e.HttpContext;
        var c = AuthCollection(s, name);
        if (c.IsSuperusers) throw ApiException.BadRequest("All superusers are verified by default.");
        var token = (await BindStringsAsync(ctx, ConfirmVerificationForm))[0];
        FieldError? tokenError = null;
        if (token.Length == 0) tokenError = AuthOptions.Required;
        else
        {
            var email = Claim(token, "email");
            var found = Jwt.FindByToken(s, token, "verification");
            if (email.Length == 0) tokenError = ("validation_invalid_token_claims", "Missing email token claim.");
            else if (found is null) tokenError = ("validation_invalid_token", "Invalid or expired token.");
            else if (found.Collection.Id != c.Id) tokenError = ("validation_token_collection_mismatch", "The provided token is for different auth collection.");
            else if ((found.Record.RawGet("email") as string ?? "") != email)
                tokenError = ("validation_token_email_mismatch", "The record email doesn't match with the requested token claims.");
        }
        if (tokenError is not null) throw new ApiException(400, FormError, new Dictionary<string, FieldError> { ["token"] = tokenError });

        var rec = Jwt.FindByToken(s, token, "verification")?.Record ?? throw ApiException.BadRequest("Invalid or expired verification token.");
        var wasVerified = rec.RawGet("verified") is 1L or true;
        await s.App.RecordConfirmVerificationRequestHook.Trigger(new RecordConfirmVerificationRequestEvent(e, c, rec), async ve =>
        {
            if (!wasVerified)
            {
                var updated = ve.Record.Clone();
                updated.RawSet("verified", 1L);
                if (!updated.Collection.Auth.PasswordEnabled)
                {
                    // SetRandomPassword: a random password and a new tokenKey.
                    updated.SetPassword("password", Ids.NewSecret(30));
                    updated.RawSet("tokenKey", Ids.NewSecret());
                }
                await SaveAuthRecordAsync(s, updated, "An error occurred while saving the verified state.");
                ve.Record = updated;
            }
            ResendKeys.TryRemove(VerificationResendKey(ve.Record), out _);
            await WriteAfterSuccessTx(true, s, () => NoContent(ctx));
        });
    }

    /// <summary>Saves a changed auth record; a failure is the route's 400 (PocketBase's firstApiError).</summary>
    private static async Task SaveAuthRecordAsync(AppState s, Rec updated, string errorMessage)
    {
        try { await s.App.SaveAsync(updated); }
        catch (Exception ex) { throw RecordsApi.SaveError(errorMessage, ex); }
    }

    // ---- password reset ----

    /// <summary>POST /request-password-reset {email}: sends a reset link in the background (only a sent e-mail starts the 2-minute guard).</summary>
    private static async Task RequestPasswordReset(RequestEvent e, AppState s, string name)
    {
        var ctx = e.HttpContext;
        var c = AuthCollection(s, name);
        if (!c.Auth.PasswordEnabled) throw ApiException.BadRequest("The collection is not configured to allow password authentication.");
        var email = (await BindStringsAsync(ctx, RequestPasswordResetForm))[0];
        if (EmailFieldError(email) is { } error) throw new ApiException(400, FormError, new Dictionary<string, FieldError> { ["email"] = error });

        var rec = FindByEmail(s, c, email) ?? throw NoContentThen(ctx, NoRecordError(c, email));
        var resendKey = PasswordResetResendKey(rec);
        if (HasResendKey(resendKey)) throw NoContentThen(ctx, "try again later - you've already requested a password reset email");

        await s.App.RecordRequestPasswordResetRequestHook.Trigger(new RecordRequestPasswordResetRequestEvent(e, c, rec), pe =>
        {
            var target = pe.Record;
            _ = Task.Run(async () =>
            {
                try { await Mailer.SendRecordPasswordResetAsync(s, target); }
                catch (Exception ex)
                {
                    s.Logs.AddApp(8, "Failed to send password reset email", ("error", ex.Message));
                    return;
                }
                SetResendKey(resendKey);
            });
            return WriteAfterSuccessTx(true, s, () => NoContent(ctx));
        });
    }

    /// <summary>POST /confirm-password-reset {token, password, passwordConfirm}: sets the new password (and verifies the address the link went to).</summary>
    private static async Task ConfirmPasswordReset(RequestEvent e, AppState s, string name)
    {
        var ctx = e.HttpContext;
        var c = AuthCollection(s, name);
        var values = await BindStringsAsync(ctx, ConfirmPasswordResetForm);
        var (token, password, confirm) = (values[0], values[1], values[2]);

        var min = c.GetField("password")?.Min is { } fieldMin && fieldMin > 0 ? (int)fieldMin : 1;
        var errors = new Dictionary<string, FieldError>();
        var passwordLength = password.EnumerateRunes().Count();
        if (password.Length == 0) errors["password"] = AuthOptions.Required;
        else if (passwordLength < min || passwordLength > 255)
            errors["password"] = new FieldError("validation_length_out_of_range", $"The length must be between {min} and 255.", [new("max", 255), new("min", min)]);
        if (confirm.Length == 0) errors["passwordConfirm"] = AuthOptions.Required;
        else if (confirm != password) errors["passwordConfirm"] = Mismatch;
        if (token.Length == 0) errors["token"] = AuthOptions.Required;
        else if (Jwt.FindByToken(s, token, "passwordReset") is not { } found) errors["token"] = ("validation_invalid_token", "Invalid or expired token.");
        else if (found.Collection.Id != c.Id) errors["token"] = ("validation_token_collection_mismatch", "The provided token is for different auth collection.");
        if (errors.Count > 0) throw new ApiException(400, FormError, errors);

        var rec = Jwt.FindByToken(s, token, "passwordReset")?.Record ?? throw ApiException.BadRequest("Invalid or expired password reset token.");
        await s.App.RecordConfirmPasswordResetRequestHook.Trigger(new RecordConfirmPasswordResetRequestEvent(e, c, rec), async pe =>
        {
            // PocketBase changes the record the token belongs to, even when a handler set another one.
            // The save checks the password field's own limits (at most 71 characters) and hashes it.
            var updated = rec.Clone();
            updated.SetPassword("password", password);
            if (rec.RawGet("verified") is not (1L or true) && (rec.RawGet("email") as string ?? "") == Claim(token, "email")) updated.RawSet("verified", 1L);
            await SaveAuthRecordAsync(s, updated, "Failed to set new password.");
            if (ReferenceEquals(pe.Record, rec)) pe.Record = updated;
            ResendKeys.TryRemove(PasswordResetResendKey(rec), out _);
            await WriteAfterSuccessTx(true, s, () => NoContent(ctx));
        });
    }

    // ---- email change ----

    /// <summary>POST /request-email-change {newEmail}: the signed-in record gets a confirmation link at its new address (sent before the answer).</summary>
    private static async Task RequestEmailChange(RequestEvent e, AppState s, string name)
    {
        var ctx = e.HttpContext;
        // RequireSameCollectionContextAuth: the token must belong to the collection in the path (its 403 names the token's collection).
        var auth = Req.Auth(ctx) ?? throw ApiException.Unauthorized();
        if (auth.Collection.Id != name && auth.Collection.Name != name)
            throw ApiException.Forbidden($"The request requires auth record from {auth.Collection.Name} collection.");
        var c = AuthCollection(s, name);
        if (c.IsSuperusers) throw ApiException.BadRequest("All superusers can change their emails directly.");
        var record = auth.Record;
        var newEmail = (await BindStringsAsync(ctx, RequestEmailChangeForm))[0];

        var error = EmailFieldError(newEmail);
        if (error is null && newEmail == (record.RawGet("email") as string ?? "")) error = ("validation_not_in_invalid", "Must not be in list.");
        if (error is null && FindByEmail(s, record.Collection, newEmail) is { } other && other.Id != record.Id)
            error = ("validation_invalid_new_email", "Invalid new email address.");
        if (error is not null) throw new ApiException(400, FormError, new Dictionary<string, FieldError> { ["newEmail"] = error });

        await s.App.RecordRequestEmailChangeRequestHook.Trigger(new RecordRequestEmailChangeRequestEvent(e, c, record, newEmail), async ce =>
        {
            try { await Mailer.SendRecordChangeEmailAsync(s, ce.Record, ce.NewEmail); }
            catch (Exception ex) when (ex is not OperationCanceledException) { throw ApiException.From(ex, "Failed to request email change.") ?? new ApiException(400, "Failed to request email change.") { Details = GoErrorText.Of(ex) }; }
            await WriteAfterSuccessTx(true, s, () => NoContent(ctx));
        });
    }

    /// <summary>POST /confirm-email-change {token, password}: moves the record to the new address (verified; older tokens stop working).</summary>
    private static async Task ConfirmEmailChange(RequestEvent e, AppState s, string name)
    {
        var ctx = e.HttpContext;
        var c = AuthCollection(s, name);
        if (c.IsSuperusers) throw ApiException.BadRequest("All superusers can change their emails directly.");
        var values = await BindStringsAsync(ctx, ConfirmEmailChangeForm);
        var (token, password) = (values[0], values[1]);

        var (rec, newEmail, tokenError) = ParseEmailChangeToken(s, c, token);
        var errors = new Dictionary<string, FieldError>();
        if (password.Length == 0) errors["password"] = AuthOptions.Required;
        else if (RequiredLength(password, 100) is { } lengthError) errors["password"] = lengthError;
        else if (rec is null || !Jwt.CheckPassword(password, rec.RawGet("password") as string ?? ""))
            errors["password"] = ("validation_invalid_password", "Missing or invalid auth record password.");
        if (token.Length == 0) errors["token"] = AuthOptions.Required;
        else if (tokenError is not null) errors["token"] = tokenError;
        if (errors.Count > 0) throw new ApiException(400, FormError, errors);

        await s.App.RecordConfirmEmailChangeRequestHook.Trigger(new RecordConfirmEmailChangeRequestEvent(e, c, rec!, newEmail), async ce =>
        {
            var updated = ce.Record.Clone();
            updated.RawSet("email", ce.NewEmail);
            updated.RawSet("verified", 1L);
            await SaveAuthRecordAsync(s, updated, "Failed to confirm email change.");
            ce.Record = updated;
            await WriteAfterSuccessTx(true, s, () => NoContent(ctx));
        });
    }

    /// <summary>EmailChangeConfirmForm.parseToken: the record, the new address, or the reason the token can't be used.</summary>
    private static (Rec? Record, string NewEmail, FieldError? Error) ParseEmailChangeToken(AppState s, Collection c, string token)
    {
        var newEmail = Claim(token, "newEmail", castToString: false);
        if (newEmail.Length == 0) return (null, "", ("validation_invalid_token_payload", "Invalid token payload - newEmail must be set."));
        if (Jwt.FindByToken(s, token, "emailChange") is not { } found) return (null, "", ("validation_invalid_token", "Invalid or expired token."));
        if (found.Collection.Id != c.Id) return (null, "", ("validation_token_collection_mismatch", "The provided token is for different auth collection."));
        if (FindByEmail(s, c, newEmail) is not null) return (null, "", ("validation_invalid_token_email", "The new email address is invalid."));
        return (found.Record, newEmail, null);
    }
}
