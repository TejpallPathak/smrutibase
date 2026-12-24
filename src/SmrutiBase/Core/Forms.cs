using System.Buffers.Text;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace SmrutiBase;

/// <summary>
/// A form's submit failed with a plain Go error (not a validation error): its text as Go writes it, which a route puts
/// after "Raw error:" and a script sees as a GoError.
/// </summary>
internal sealed class FormSubmitException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// PocketBase's forms.TestEmailSend: sends one of an auth collection's emails (default <c>_superusers</c>) to an
/// address, for a made-up record whose visible fields read "__pb_test_name__". Used by
/// <c>POST /api/settings/test/email</c> and the JS <c>TestEmailSendForm</c>.
/// </summary>
internal sealed class TestEmailSendForm(SmrutiApp? app)
{
    public static readonly string[] Templates = ["verification", "password-reset", "email-change", "otp", "login-alert"];

    public SmrutiApp? App { get; } = app;
    public string Email { get; set; } = "";
    public string Template { get; set; } = "";
    public string Collection { get; set; } = "";

    /// <summary>ozzo's ValidateStruct over the three fields: one error per field, keyed by its json name.</summary>
    public Dictionary<string, FieldError> Errors()
    {
        var errors = new Dictionary<string, FieldError>(StringComparer.Ordinal);
        if (Collection.Length > 0)
        {
            if (Forms.LengthError(Collection, 1, 255) is { } lengthError) errors["collection"] = lengthError;
            else if (Forms.State(App).Collections.Find(Collection) is not { IsAuth: true })
                errors["collection"] = ("validation_invalid_auth_collection", "Must be a valid auth collection id or name.");
        }
        var emailError = Email.Length == 0 ? AuthOptions.Required
            : Forms.LengthError(Email, 1, 255) ?? (Validators.IsEmail(Email) ? null : new FieldError("validation_is_email", "Must be a valid email address."));
        if (emailError is not null) errors["email"] = emailError;
        if (Template.Length == 0) errors["template"] = AuthOptions.Required;
        else if (!Templates.Contains(Template)) errors["template"] = ("validation_in_invalid", "Must be a valid value.");
        return errors;
    }

    public void Validate()
    {
        if (Errors() is { Count: > 0 } errors) throw new ValidationException(errors);
    }

    /// <summary>Validates, then sends the email; a mailer failure is thrown as its own error.</summary>
    public async Task SubmitAsync()
    {
        Validate();
        var s = Forms.State(App);
        var c = s.Collections.Find(Collection.Length > 0 ? Collection : "_superusers")
            ?? throw new FormSubmitException("sql: no rows in result set");
        var record = Mailer.TestRecord(c, Email);
        await (Template switch
        {
            "verification" => Mailer.SendRecordVerificationAsync(s, record),
            "password-reset" => Mailer.SendRecordPasswordResetAsync(s, record),
            "email-change" => Mailer.SendRecordChangeEmailAsync(s, record, Email),
            "otp" => Mailer.SendRecordOtpAsync(s, record, "_PB_TEST_OTP_ID_", "123456"),
            "login-alert" => Mailer.SendRecordAuthAlertAsync(s, record, Ids.Now() + " - TEST_IP TEST_USER_AGENT"),
            _ => throw new FormSubmitException("unknown template " + Template),
        });
    }
}

/// <summary>
/// PocketBase's forms.TestS3Filesystem: uploads a small file to the storage or backups bucket and deletes its prefix
/// again. Used by <c>POST /api/settings/test/s3</c> and the JS <c>TestS3FilesystemForm</c>.
/// </summary>
internal sealed class TestS3FilesystemForm(SmrutiApp? app)
{
    public SmrutiApp? App { get; } = app;
    public string Filesystem { get; set; } = "";

    public Dictionary<string, FieldError> Errors()
    {
        var errors = new Dictionary<string, FieldError>(StringComparer.Ordinal);
        if (Filesystem.Length == 0) errors["filesystem"] = AuthOptions.Required;
        else if (Filesystem is not ("storage" or "backups")) errors["filesystem"] = ("validation_in_invalid", "Must be a valid value.");
        return errors;
    }

    public void Validate()
    {
        if (Errors() is { Count: > 0 } errors) throw new ValidationException(errors);
    }

    /// <summary>Validates, then tests the bucket; a failure is a <see cref="FormSubmitException"/> with Go's text.</summary>
    public async Task SubmitAsync()
    {
        Validate();
        var settings = Forms.State(App).Settings.Current;
        var config = Filesystem == "backups" ? settings.Backups.S3 : settings.S3;
        if (!config.Enabled) throw new FormSubmitException("S3 storage filesystem is not enabled");

        SmrutiBase.Filesystem fsys;
        try
        {
            fsys = SmrutiBase.Filesystem.NewS3(config.Bucket, config.Region, config.Endpoint, config.AccessKey, config.Secret, config.ForcePathStyle);
        }
        catch (GoHttp.GoNetError ex)
        {
            throw new FormSubmitException("failed to initialize the S3 filesystem: " + ex.Message, ex);
        }
        try
        {
            var prefix = "sb_settings_test_" + Crypto.RandomString("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789", 5);
            try
            {
                await fsys.UploadAsync("test"u8.ToArray(), prefix + "/test.txt");
            }
            catch (GoHttp.GoNetError ex)
            {
                throw new FormSubmitException("failed to upload a test file: " + ex.Message, ex);
            }
            var failed = await fsys.DeletePrefixAsync(prefix);
            if (failed.Count > 0) throw new FormSubmitException("failed to delete a test file: " + failed[0].Message, failed[0]);
        }
        finally
        {
            fsys.Close();
        }
    }
}

/// <summary>
/// PocketBase's forms.AppleClientSecretCreate: signs Apple's client secret, an ES256 JWT (kid = keyId, iss = teamId,
/// sub = clientId, aud = Apple) with the given PKCS #8 key, valid for duration seconds. Used by
/// <c>POST /api/settings/apple/generate-client-secret</c> and the JS <c>AppleClientSecretCreateForm</c>.
/// </summary>
internal sealed partial class AppleClientSecretCreateForm(SmrutiApp? app)
{
    public SmrutiApp? App { get; } = app;
    public string ClientId { get; set; } = "";
    public string TeamId { get; set; } = "";
    public string KeyId { get; set; } = "";
    public string PrivateKey { get; set; } = "";
    public long Duration { get; set; }

    [GeneratedRegex(@"-----BEGIN PRIVATE KEY----[\s\S]+-----END PRIVATE KEY-----")]
    private static partial Regex PrivateKeyPattern();

    public Dictionary<string, FieldError> Errors()
    {
        var length10 = new FieldError("validation_length_invalid", "The length must be exactly 10.", [new("max", 10), new("min", 10)]);
        var errors = new Dictionary<string, FieldError>(StringComparer.Ordinal);
        if (ClientId.Length == 0) errors["clientId"] = AuthOptions.Required;
        if (TeamId.Length == 0) errors["teamId"] = AuthOptions.Required;
        else if (Encoding.UTF8.GetByteCount(TeamId) != 10) errors["teamId"] = length10;
        if (KeyId.Length == 0) errors["keyId"] = AuthOptions.Required;
        else if (Encoding.UTF8.GetByteCount(KeyId) != 10) errors["keyId"] = length10;
        if (PrivateKey.Length == 0) errors["privateKey"] = AuthOptions.Required;
        else if (!PrivateKeyPattern().IsMatch(PrivateKey)) errors["privateKey"] = ("validation_match_invalid", "Must be in a valid format.");
        if (Duration == 0) errors["duration"] = AuthOptions.Required;
        else if (Duration < 1) errors["duration"] = FieldError.With("validation_min_greater_equal_than_required", "Must be no less than 1.", "threshold", 1);
        else if (Duration > 15777000) errors["duration"] = FieldError.With("validation_max_less_equal_than_required", "Must be no greater than 15777000.", "threshold", 15777000);
        return errors;
    }

    public void Validate()
    {
        if (Errors() is { Count: > 0 } errors) throw new ValidationException(errors);
    }

    /// <summary>Validates, then signs the secret; a key that can't be read is a <see cref="OAuth2.PemKeyException"/> with golang-jwt's text.</summary>
    public string Submit()
    {
        Validate();
        var key = OAuth2.PemKeys.ParseEcPrivateKeyFromPem(Encoding.UTF8.GetBytes(PrivateKey.Trim()));
        // golang-jwt's ES256 signs, then refuses a key that isn't on P-256
        if (key.Curve != "P-256") throw new OAuth2.PemKeyException("key is invalid");
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var header = "{\"alg\":\"ES256\",\"kid\":" + OAuth2.GoJson.Quote(KeyId) + ",\"typ\":\"JWT\"}";
        var claims = "{\"iss\":" + OAuth2.GoJson.Quote(TeamId) + ",\"sub\":" + OAuth2.GoJson.Quote(ClientId) +
            ",\"aud\":[\"https://appleid.apple.com\"],\"exp\":" + (now + Duration).ToString(CultureInfo.InvariantCulture) +
            ",\"iat\":" + now.ToString(CultureInfo.InvariantCulture) + "}";
        var signing = Base64Url.EncodeToString(Encoding.UTF8.GetBytes(header)) + "." + Base64Url.EncodeToString(Encoding.UTF8.GetBytes(claims));
        byte[] signature;
        try
        {
            signature = OAuth2.Signatures.SignEs256(key.D, Encoding.ASCII.GetBytes(signing));
        }
        catch (ArgumentException ex)
        {
            throw new OAuth2.PemKeyException(ex.Message);
        }
        return signing + "." + Base64Url.EncodeToString(signature);
    }
}

/// <summary>
/// PocketBase's forms.RecordUpsert: loads data into a record (only its fields; hidden ones only with superuser
/// access, an auth record's password fields into the form), checks an auth record's email, verified and password
/// fields, then saves the record through the model layer. The JS <c>RecordUpsertForm</c>; the record routes keep
/// their own copy of these checks (<c>RecordsApi.AuthFormErrors</c>).
/// </summary>
internal sealed class RecordUpsertForm(SmrutiApp? app, Rec? record)
{
    const int AccessDefault = 0, AccessManager = 1, AccessSuperuser = 2;

    int _accessLevel;
    bool _disablePasswordValidations;
    string _password = "", _passwordConfirm = "", _oldPassword = "";

    public SmrutiApp? App { get; set; } = app;
    public Rec? Record { get; set; } = record;

    public void ResetAccess() => _accessLevel = AccessDefault;
    public void GrantManagerAccess() => _accessLevel = AccessManager;
    public void GrantSuperuserAccess() => _accessLevel = AccessSuperuser;
    public bool HasManageAccess() => _accessLevel is AccessManager or AccessSuperuser;

    Rec Rec => Record ?? throw new GoPanicException(Forms.NilPanic);

    /// <summary>
    /// Load: each key that is one of the record's fields (or a field modifier) is set through the field's setter, but
    /// <c>expand</c>; an auth record's <c>password</c>, <c>passwordConfirm</c> and <c>oldPassword</c> go to the form
    /// too. A hidden field gets its original value back unless the form has superuser access (an auth record's
    /// password excepted).
    /// </summary>
    public void Load(IEnumerable<KeyValuePair<string, object?>> data)
    {
        var rec = Rec;
        var isAuth = rec.Collection.IsAuth;
        var items = data.ToList();
        if (isAuth)
            foreach (var (key, value) in items)
                switch (key)
                {
                    case "password": _password = GoCast.ToString(value); break;
                    case "passwordConfirm": _passwordConfirm = GoCast.ToString(value); break;
                    case "oldPassword": _oldPassword = GoCast.ToString(value); break;
                }
        foreach (var (key, value) in items)
        {
            if (key == "expand" || (isAuth && key is "passwordConfirm" or "oldPassword")) continue;
            var field = rec.FieldForKey(key);
            if (field is null) continue;
            rec.SetField(field, key, value);
            if (_accessLevel != AccessSuperuser && field.Hidden && (!isAuth || field.Name != "password"))
                rec.RawSet(field.Name, rec.Original().RawGet(field.Name));
        }
    }

    // syncPasswordFields: a plain password set on the record by the script (not through the form), or a hash on a new
    // record (a random password), turns the form's password checks off.
    void SyncPasswordFields()
    {
        var rec = Rec;
        if (!rec.Collection.IsAuth) return;
        _disablePasswordValidations = false;
        var plain = rec.PlainPasswords?.GetValueOrDefault("password") ?? "";
        var hash = rec.RawGet("password") as string ?? "";
        if ((plain.Length > 0 && plain != _password) || (plain.Length == 0 && hash.Length > 0 && rec.IsNew))
            _disablePasswordValidations = true;
    }

    /// <summary>validateFormFields: an auth record's email, verified and password checks (none for other records).</summary>
    public Dictionary<string, FieldError> Errors()
    {
        var errors = new Dictionary<string, FieldError>(StringComparer.Ordinal);
        var rec = Rec;
        if (!rec.Collection.IsAuth) return errors;
        SyncPasswordFields();
        var isNew = rec.IsNew;
        var original = rec.Original();
        var check = !_disablePasswordValidations;
        if (!isNew && !HasManageAccess() && rec.Email() != original.Email()) errors["email"] = Forms.Mismatch;
        if (!HasManageAccess() && rec.Verified() != original.Verified()) errors["verified"] = Forms.Mismatch;
        if (check && (isNew || _passwordConfirm.Length > 0 || _oldPassword.Length > 0) && _password.Length == 0)
            errors["password"] = AuthOptions.Required;
        if (check && (isNew || _password.Length > 0 || _oldPassword.Length > 0) && _passwordConfirm.Length == 0)
            errors["passwordConfirm"] = AuthOptions.Required;
        else if (check && _passwordConfirm != _password) errors["passwordConfirm"] = Forms.Mismatch;
        if (check && !isNew && !HasManageAccess() && (_password.Length > 0 || _passwordConfirm.Length > 0))
        {
            if (_oldPassword.Length == 0) errors["oldPassword"] = AuthOptions.Required;
            else if (!original.ValidatePassword(_oldPassword))
                errors["oldPassword"] = ("validation_invalid_old_password", "Missing or invalid old password.");
        }
        return errors;
    }

    /// <summary>Submit: the form's checks, then the record saved with its validations.</summary>
    public async Task SubmitAsync()
    {
        if (Errors() is { Count: > 0 } errors) throw new ValidationException(errors);
        var app = App ?? throw new GoPanicException(Forms.NilPanic);
        await app.SaveAsync(Rec);
    }

    /// <summary>
    /// DrySubmit (deprecated in PocketBase): saves a copy without checks or hooks, runs <paramref name="callback"/> with it,
    /// and takes the save back.
    /// </summary>
    public async Task DrySubmitAsync(Func<SmrutiApp, Rec, Task>? callback)
    {
        var isNew = Rec.IsNew;
        var clone = Rec.Clone();
        if (clone.IsNew && clone.Id.Length == 0) clone.RawSet("id", "_temp_" + Ids.NewSecret(15));
        var app = (App ?? throw new GoPanicException(Forms.NilPanic)).UnsafeWithoutHooks();
        if (!app.State.Data.InTransaction)
        {
            try
            {
                await app.RunInTransactionAsync(async () =>
                {
                    var txApp = app.InTransaction();
                    await txApp.SaveNoValidateAsync(clone);
                    if (callback is not null) await callback(txApp, clone);
                    throw new DryRunException();
                });
            }
            catch (DryRunException) { /* the rollback is the point */ }
            return;
        }
        // inside another transaction the save is taken back by hand
        var stored = isNew ? null : app.State.Records.FindById(Rec.Collection, Rec.Id);
        await app.SaveNoValidateAsync(clone);
        try
        {
            if (callback is not null) await callback(app, clone);
        }
        finally
        {
            if (isNew) await app.DeleteAsync(clone);
            else if (stored is not null) await app.SaveNoValidateAsync(stored);
        }
    }

    sealed class DryRunException : Exception;
}

internal static class Forms
{
    public const string NilPanic = "runtime error: invalid memory address or nil pointer dereference";

    public static readonly FieldError Mismatch = ("validation_values_mismatch", "Values don't match.");

    // a form made without an app panics where Go dereferences it
    public static AppState State(SmrutiApp? app) => (app ?? throw new GoPanicException(NilPanic)).State;

    /// <summary>ozzo's Length(min, max) on a non-empty string: it counts bytes (RuneLength counts runes).</summary>
    public static FieldError? LengthError(string value, int min, int max)
    {
        var length = Encoding.UTF8.GetByteCount(value);
        if (length >= min && length <= max) return null;
        if (min == 0) return new FieldError("validation_length_too_long", $"The length must be no more than {max}.", [new("max", max), new("min", min)]);
        return min == max
            ? new FieldError("validation_length_invalid", $"The length must be exactly {min}.", [new("max", max), new("min", min)])
            : new FieldError("validation_length_out_of_range", $"The length must be between {min} and {max}.", [new("max", max), new("min", min)]);
    }
}
