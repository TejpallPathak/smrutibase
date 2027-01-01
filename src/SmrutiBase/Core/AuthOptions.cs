using System.Collections.Frozen;
using System.Globalization;
using System.Text.Json;

namespace SmrutiBase;

/// <summary>An e-mail subject and body with {APP_NAME}-style placeholders (PocketBase's EmailTemplate).</summary>
public sealed class EmailTemplate
{
    public string Subject = "", Body = "";
    public EmailTemplate Clone() => new() { Subject = Subject, Body = Body };
}

/// <summary>A token type's signing secret and lifetime in seconds (PocketBase's TokenConfig).</summary>
public sealed class TokenConfig
{
    public string Secret = "";
    public long Duration;
    public TokenConfig Clone() => new() { Secret = Secret, Duration = Duration };
    internal static TokenConfig New(long duration) => new() { Secret = Ids.NewSecret(), Duration = duration };
}

/// <summary>One configured OAuth2 provider (PocketBase's OAuth2ProviderConfig). The sign-in flow itself is task B7.</summary>
public sealed class OAuth2Provider
{
    public bool? Pkce;
    public string Name = "", ClientId = "", ClientSecret = "", AuthUrl = "", TokenUrl = "", UserInfoUrl = "", DisplayName = "";
    /// <summary>The "extra" object as raw JSON; null when not set (written as {}).</summary>
    public string? Extra
    {
        get => _extraMap is null ? _extra : GoJsonWriter.TryMarshal(_extraMap);
        set => (_extra, _extraMap) = (value, null);
    }

    private string? _extra;
    private Dictionary<string, object?>? _extraMap;

    /// <summary>"extra" as a script reads it, and then the value itself: what a script changes in it counts.</summary>
    internal Dictionary<string, object?>? ExtraMap
    {
        get => _extraMap ??= _extra is null ? null : GoCast.Plain(Json.Parse(_extra).RootElement) as Dictionary<string, object?>;
        set => (_extra, _extraMap) = (null, value);
    }

    public OAuth2Provider Clone()
    {
        var copy = (OAuth2Provider)MemberwiseClone();
        copy.Extra = Extra; // a map of its own
        return copy;
    }
}

/// <summary>The submitted JSON doesn't fit the options' types (Go's unmarshal error).</summary>
internal sealed class OptionsLoadException() : Exception("invalid formatting");

/// <summary>
/// The options of an auth collection, PocketBase's collectionAuthOptions: the same fields, defaults, JSON key order,
/// merging of a submitted body onto the current values (Go's JSON unmarshal), and validation.
/// </summary>
public sealed class AuthOptions
{
    public string? AuthRule = "";
    public string? ManageRule;
    public bool AuthAlertEnabled = true;
    public EmailTemplate AuthAlertTemplate = DefaultTemplates.AuthAlert.Clone();
    public List<OAuth2Provider> Providers = [];
    public string MappedId = "", MappedName = "", MappedUsername = "", MappedAvatarUrl = "";
    public bool OAuth2Enabled;
    public bool PasswordEnabled = true;
    public List<string> IdentityFields = ["email"];
    public bool MfaEnabled;
    public long MfaDuration = 600;
    public string MfaRule = "";
    public bool OtpEnabled;
    public long OtpDuration = 180, OtpLength = 8;
    public EmailTemplate OtpTemplate = DefaultTemplates.Otp.Clone();
    public TokenConfig AuthToken = TokenConfig.New(432000);
    public TokenConfig PasswordResetToken = TokenConfig.New(1800);
    public TokenConfig EmailChangeToken = TokenConfig.New(1800);
    public TokenConfig VerificationToken = TokenConfig.New(86400);
    public TokenConfig FileToken = TokenConfig.New(180);
    public EmailTemplate VerificationTemplate = DefaultTemplates.Verification.Clone();
    public EmailTemplate ResetPasswordTemplate = DefaultTemplates.ResetPassword.Clone();
    public EmailTemplate ConfirmEmailChangeTemplate = DefaultTemplates.ConfirmEmailChange.Clone();

    /// <summary>The options of a base or view collection, Go's zero values: PocketBase reads only the type's own options. Clone it.</summary>
    internal static AuthOptions Zero { get; } = new()
    {
        AuthRule = null, ManageRule = null, AuthAlertEnabled = false, AuthAlertTemplate = new(), Providers = [],
        OAuth2Enabled = false, PasswordEnabled = false, IdentityFields = [], MfaEnabled = false, MfaDuration = 0, MfaRule = "",
        OtpEnabled = false, OtpDuration = 0, OtpLength = 0, OtpTemplate = new(), AuthToken = new(), PasswordResetToken = new(),
        EmailChangeToken = new(), VerificationToken = new(), FileToken = new(), VerificationTemplate = new(),
        ResetPasswordTemplate = new(), ConfirmEmailChangeTemplate = new(),
    };

    public AuthOptions Clone()
    {
        var o = (AuthOptions)MemberwiseClone();
        o.AuthAlertTemplate = AuthAlertTemplate.Clone();
        o.Providers = [.. Providers.Select(p => p.Clone())];
        o.IdentityFields = [.. IdentityFields];
        o.OtpTemplate = OtpTemplate.Clone();
        o.AuthToken = AuthToken.Clone();
        o.PasswordResetToken = PasswordResetToken.Clone();
        o.EmailChangeToken = EmailChangeToken.Clone();
        o.VerificationToken = VerificationToken.Clone();
        o.FileToken = FileToken.Clone();
        o.VerificationTemplate = VerificationTemplate.Clone();
        o.ResetPasswordTemplate = ResetPasswordTemplate.Clone();
        o.ConfirmEmailChangeTemplate = ConfirmEmailChangeTemplate.Clone();
        return o;
    }

    // ---------------------------------------------------------------- JSON out

    /// <summary>
    /// The option keys in PocketBase's order, inside the collection object. The API form leaves out every token secret
    /// and OAuth2 client secret (Collection.MarshalJSON); the stored form keeps them.
    /// </summary>
    internal void Write(Utf8JsonWriter w, bool includeSecrets)
    {
        WriteNullable(w, "authRule", AuthRule);
        WriteNullable(w, "manageRule", ManageRule);
        w.WriteStartObject("authAlert");
        w.WriteBoolean("enabled", AuthAlertEnabled);
        WriteTemplate(w, "emailTemplate", AuthAlertTemplate);
        w.WriteEndObject();
        w.WriteStartObject("oauth2");
        w.WriteStartArray("providers");
        foreach (var p in Providers)
        {
            w.WriteStartObject();
            if (p.Pkce is { } pkce) w.WriteBoolean("pkce", pkce); else w.WriteNull("pkce");
            w.WriteString("name", p.Name);
            w.WriteString("clientId", p.ClientId);
            if (includeSecrets && p.ClientSecret.Length > 0) w.WriteString("clientSecret", p.ClientSecret);
            w.WriteString("authURL", p.AuthUrl);
            w.WriteString("tokenURL", p.TokenUrl);
            w.WriteString("userInfoURL", p.UserInfoUrl);
            w.WriteString("displayName", p.DisplayName);
            w.WritePropertyName("extra");
            if (p.Extra is null) { w.WriteStartObject(); w.WriteEndObject(); }
            else w.WriteRawValue(p.Extra, skipInputValidation: true);
            w.WriteEndObject();
        }
        w.WriteEndArray();
        w.WriteStartObject("mappedFields");
        w.WriteString("id", MappedId);
        w.WriteString("name", MappedName);
        w.WriteString("username", MappedUsername);
        w.WriteString("avatarURL", MappedAvatarUrl);
        w.WriteEndObject();
        w.WriteBoolean("enabled", OAuth2Enabled);
        w.WriteEndObject();
        w.WriteStartObject("passwordAuth");
        w.WriteBoolean("enabled", PasswordEnabled);
        w.WriteStartArray("identityFields");
        foreach (var f in IdentityFields) w.WriteStringValue(f);
        w.WriteEndArray();
        w.WriteEndObject();
        w.WriteStartObject("mfa");
        w.WriteBoolean("enabled", MfaEnabled);
        w.WriteNumber("duration", MfaDuration);
        w.WriteString("rule", MfaRule);
        w.WriteEndObject();
        w.WriteStartObject("otp");
        w.WriteBoolean("enabled", OtpEnabled);
        w.WriteNumber("duration", OtpDuration);
        w.WriteNumber("length", OtpLength);
        WriteTemplate(w, "emailTemplate", OtpTemplate);
        w.WriteEndObject();
        WriteToken(w, "authToken", AuthToken, includeSecrets);
        WriteToken(w, "passwordResetToken", PasswordResetToken, includeSecrets);
        WriteToken(w, "emailChangeToken", EmailChangeToken, includeSecrets);
        WriteToken(w, "verificationToken", VerificationToken, includeSecrets);
        WriteToken(w, "fileToken", FileToken, includeSecrets);
        WriteTemplate(w, "verificationTemplate", VerificationTemplate);
        WriteTemplate(w, "resetPasswordTemplate", ResetPasswordTemplate);
        WriteTemplate(w, "confirmEmailChangeTemplate", ConfirmEmailChangeTemplate);
    }

    private static void WriteNullable(Utf8JsonWriter w, string name, string? value)
    {
        if (value is null) w.WriteNull(name); else w.WriteString(name, value);
    }

    private static void WriteTemplate(Utf8JsonWriter w, string name, EmailTemplate t)
    {
        w.WriteStartObject(name);
        w.WriteString("subject", t.Subject);
        w.WriteString("body", t.Body);
        w.WriteEndObject();
    }

    private static void WriteToken(Utf8JsonWriter w, string name, TokenConfig t, bool includeSecret)
    {
        w.WriteStartObject(name);
        if (includeSecret && t.Secret.Length > 0) w.WriteString("secret", t.Secret); // omitempty
        w.WriteNumber("duration", t.Duration);
        w.WriteEndObject();
    }

    // ---------------------------------------------------------------- JSON in

    /// <summary>The keys this class reads from a collection body.</summary>
    internal static readonly string[] Keys =
    [
        "authRule", "manageRule", "authAlert", "oauth2", "passwordAuth", "mfa", "otp", "authToken", "passwordResetToken",
        "emailChangeToken", "verificationToken", "fileToken", "verificationTemplate", "resetPasswordTemplate", "confirmEmailChangeTemplate",
    ];

    /// <summary>
    /// Go's JSON unmarshal of a body onto these options: objects merge key by key, arrays replace, null resets a value
    /// to its zero value, unknown keys are ignored, and a value of the wrong type throws <see cref="OptionsLoadException"/>.
    /// OAuth2 providers merge by name, so a provider sent without its client secret keeps the stored one.
    /// </summary>
    internal void Merge(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object) return;
        foreach (var p in body.EnumerateObject())
            switch (p.Name)
            {
                case "authRule": AuthRule = NullableString(p.Value); break;
                case "manageRule": ManageRule = NullableString(p.Value); break;
                case "authAlert":
                    Obj(p.Value, () => { AuthAlertEnabled = false; AuthAlertTemplate = new(); }, o =>
                    {
                        if (o.TryGetProperty("enabled", out var e)) AuthAlertEnabled = Bool(e);
                        if (o.TryGetProperty("emailTemplate", out var t)) MergeTemplate(ref AuthAlertTemplate, t);
                    });
                    break;
                case "oauth2": MergeOAuth2(p.Value); break;
                case "passwordAuth":
                    Obj(p.Value, () => { PasswordEnabled = false; IdentityFields = []; }, o =>
                    {
                        if (o.TryGetProperty("enabled", out var e)) PasswordEnabled = Bool(e);
                        if (o.TryGetProperty("identityFields", out var f)) IdentityFields = StrList(f);
                    });
                    break;
                case "mfa":
                    Obj(p.Value, () => { MfaEnabled = false; MfaDuration = 0; MfaRule = ""; }, o =>
                    {
                        if (o.TryGetProperty("enabled", out var v)) MfaEnabled = Bool(v);
                        if (o.TryGetProperty("duration", out v)) MfaDuration = Int(v);
                        if (o.TryGetProperty("rule", out v)) MfaRule = Str(v);
                    });
                    break;
                case "otp":
                    Obj(p.Value, () => { OtpEnabled = false; OtpDuration = OtpLength = 0; OtpTemplate = new(); }, o =>
                    {
                        if (o.TryGetProperty("enabled", out var v)) OtpEnabled = Bool(v);
                        if (o.TryGetProperty("duration", out v)) OtpDuration = Int(v);
                        if (o.TryGetProperty("length", out v)) OtpLength = Int(v);
                        if (o.TryGetProperty("emailTemplate", out v)) MergeTemplate(ref OtpTemplate, v);
                    });
                    break;
                case "authToken": MergeToken(ref AuthToken, p.Value); break;
                case "passwordResetToken": MergeToken(ref PasswordResetToken, p.Value); break;
                case "emailChangeToken": MergeToken(ref EmailChangeToken, p.Value); break;
                case "verificationToken": MergeToken(ref VerificationToken, p.Value); break;
                case "fileToken": MergeToken(ref FileToken, p.Value); break;
                case "verificationTemplate": MergeTemplate(ref VerificationTemplate, p.Value); break;
                case "resetPasswordTemplate": MergeTemplate(ref ResetPasswordTemplate, p.Value); break;
                case "confirmEmailChangeTemplate": MergeTemplate(ref ConfirmEmailChangeTemplate, p.Value); break;
            }
    }

    /// <summary>PocketBase's OAuth2Config.UnmarshalJSON: <paramref name="value"/> decoded onto the OAuth2 options.</summary>
    internal void MergeOAuth2(JsonElement value) =>
        Obj(value, () => { Providers = []; MappedId = MappedName = MappedUsername = MappedAvatarUrl = ""; OAuth2Enabled = false; }, o =>
        {
            if (o.TryGetProperty("providers", out var list)) MergeProviders(list);
            if (o.TryGetProperty("mappedFields", out var m))
                Obj(m, () => MappedId = MappedName = MappedUsername = MappedAvatarUrl = "", mo =>
                {
                    if (mo.TryGetProperty("id", out var v)) MappedId = Str(v);
                    if (mo.TryGetProperty("name", out v)) MappedName = Str(v);
                    if (mo.TryGetProperty("username", out v)) MappedUsername = Str(v);
                    if (mo.TryGetProperty("avatarURL", out v)) MappedAvatarUrl = Str(v);
                });
            if (o.TryGetProperty("enabled", out var e)) OAuth2Enabled = Bool(e);
        });

    /// <summary>
    /// Reads the stored options. Databases from before task B6 kept only "authSecret", "authDuration" and "manageRule";
    /// those become the auth token's secret and duration, and every other option takes its default.
    /// </summary>
    internal static AuthOptions FromStorage(JsonElement stored, long defaultDuration)
    {
        var o = new AuthOptions();
        o.AuthToken.Duration = defaultDuration;
        if (stored.ValueKind != JsonValueKind.Object) return o;
        if (stored.TryGetProperty("authSecret", out var legacy))
        {
            if (legacy.ValueKind == JsonValueKind.String) o.AuthToken.Secret = legacy.GetString()!;
            if (stored.TryGetProperty("authDuration", out var d) && d.ValueKind == JsonValueKind.Number) o.AuthToken.Duration = d.GetInt64();
            o.ManageRule = stored.TryGetProperty("manageRule", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
            return o;
        }
        try { o.Merge(stored); }
        catch (OptionsLoadException) { Console.Error.WriteLine("[warn] unreadable auth collection options; using the defaults"); }
        return o;
    }

    private static void Obj(JsonElement v, Action reset, Action<JsonElement> merge)
    {
        if (v.ValueKind == JsonValueKind.Null) reset();
        else if (v.ValueKind == JsonValueKind.Object) merge(v);
        else throw new OptionsLoadException();
    }

    private static void MergeTemplate(ref EmailTemplate t, JsonElement v)
    {
        var target = t;
        Obj(v, () => { target.Subject = ""; target.Body = ""; }, o =>
        {
            if (o.TryGetProperty("subject", out var s)) target.Subject = Str(s);
            if (o.TryGetProperty("body", out var b)) target.Body = Str(b);
        });
    }

    private static void MergeToken(ref TokenConfig t, JsonElement v)
    {
        var target = t;
        Obj(v, () => { target.Secret = ""; target.Duration = 0; }, o =>
        {
            if (o.TryGetProperty("secret", out var s)) target.Secret = Str(s);
            if (o.TryGetProperty("duration", out var d)) target.Duration = Int(d);
        });
    }

    /// <summary>OAuth2Config.UnmarshalJSON: the list is replaced, but an item whose name matches a current provider is merged onto it.</summary>
    private void MergeProviders(JsonElement v)
    {
        if (v.ValueKind == JsonValueKind.Null) { Providers = []; return; }
        if (v.ValueKind != JsonValueKind.Array) throw new OptionsLoadException();
        var original = Providers;
        var result = new List<OAuth2Provider>();
        foreach (var item in v.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.Null) { result.Add(new OAuth2Provider()); continue; }
            if (item.ValueKind != JsonValueKind.Object) throw new OptionsLoadException();
            var name = item.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
            var p = original.FirstOrDefault(x => x.Name == name)?.Clone() ?? new OAuth2Provider();
            foreach (var f in item.EnumerateObject())
                switch (f.Name)
                {
                    case "pkce": p.Pkce = f.Value.ValueKind == JsonValueKind.Null ? null : Bool(f.Value); break;
                    case "name": p.Name = Str(f.Value); break;
                    case "clientId": p.ClientId = Str(f.Value); break;
                    case "clientSecret": p.ClientSecret = Str(f.Value); break;
                    case "authURL": p.AuthUrl = Str(f.Value); break;
                    case "tokenURL": p.TokenUrl = Str(f.Value); break;
                    case "userInfoURL": p.UserInfoUrl = Str(f.Value); break;
                    case "displayName": p.DisplayName = Str(f.Value); break;
                    case "extra":
                        if (f.Value.ValueKind == JsonValueKind.Null) p.Extra = null;
                        else if (f.Value.ValueKind == JsonValueKind.Object) p.Extra = MergeExtra(p.Extra, f.Value);
                        else throw new OptionsLoadException();
                        break;
                }
            result.Add(p);
        }
        Providers = result;
    }

    /// <summary>
    /// "extra" is a map[string]any that PocketBase 0.43 decodes with Go's json v2 onto the provider it merges into:
    /// keys already set stay, a key sent again is decoded into its current value (objects merge, arrays are
    /// replaced, another JSON kind fails the request), null clears a value, duplicate names fail. Written back as
    /// Go writes a map: sorted keys, float64 numbers.
    /// </summary>
    private static string MergeExtra(string? current, JsonElement v)
    {
        using var doc = current is null ? null : Json.Parse(current);
        try
        {
            OAuth2.GoJson.CheckDuplicates(v);
            return Json.Write(w => OAuth2.GoJson.WriteMerged(w, doc?.RootElement ?? default, v));
        }
        catch (OAuth2.GoJsonException) { throw new OptionsLoadException(); }
    }

    private static string? NullableString(JsonElement v) => v.ValueKind switch
    {
        JsonValueKind.Null => null,
        JsonValueKind.String => v.GetString(),
        _ => throw new OptionsLoadException(),
    };

    private static string Str(JsonElement v) => v.ValueKind switch
    {
        JsonValueKind.Null => "",
        JsonValueKind.String => v.GetString()!,
        _ => throw new OptionsLoadException(),
    };

    private static bool Bool(JsonElement v) => v.ValueKind switch
    {
        JsonValueKind.Null or JsonValueKind.False => false,
        JsonValueKind.True => true,
        _ => throw new OptionsLoadException(),
    };

    private static long Int(JsonElement v) => v.ValueKind switch
    {
        JsonValueKind.Null => 0,
        JsonValueKind.Number when v.TryGetInt64(out var n) => n,
        _ => throw new OptionsLoadException(),
    };

    private static List<string> StrList(JsonElement v)
    {
        if (v.ValueKind == JsonValueKind.Null) return [];
        if (v.ValueKind != JsonValueKind.Array) throw new OptionsLoadException();
        return [.. v.EnumerateArray().Select(Str)];
    }

    // ---------------------------------------------------------------- validation

    /// <summary>The OAuth2 provider names PocketBase knows (its tools/auth registry; checked against v0.43.1).</summary>
    internal static readonly FrozenSet<string> ProviderNames = FrozenSet.ToFrozenSet(
    [
        "apple", "bitbucket", "box", "discord", "facebook", "gitea", "gitee", "github", "gitlab", "google", "instagram2", "kakao",
        "lark", "linear", "livechat", "mailcow", "microsoft", "monday", "notion", "oidc", "oidc2", "oidc3", "patreon",
        "planningcenter", "spotify", "strava", "trakt", "twitch", "twitter", "vk", "wakatime", "yandex",
    ], StringComparer.Ordinal);

    /// <summary>
    /// collectionAuthOptions.validate: every option's own checks (all reported together), then, only if those pass, the
    /// MFA checks, then the identity fields' unique-index check. <paramref name="checkRule"/> returns a rule's error or null;
    /// <paramref name="original"/> is the stored collection (null on create), used to refuse rule changes on system collections.
    /// </summary>
    internal void Validate(Collection c, Collection? original, Func<string?, FieldError?> checkRule, ErrorTree errors)
    {
        var own = new ErrorTree();
        var systemUpdate = original is { System: true };
        FieldError? SystemRule(string? value, string? before) =>
            systemUpdate && value != before ? RuleChange : null;

        if ((checkRule(AuthRule) ?? SystemRule(AuthRule, original?.Auth.AuthRule)) is { } authRuleError) own.Add("authRule", authRuleError);
        if ((ManageRule is "" ? NilOrNotEmpty : checkRule(ManageRule) ?? SystemRule(ManageRule, original?.Auth.ManageRule)) is { } manageError)
            own.Add("manageRule", manageError);
        CheckOptions(own);
        if (!own.IsEmpty) { errors.Merge(own); return; }

        if (MfaEnabled)
        {
            if ((PasswordEnabled ? 1 : 0) + (OAuth2Enabled ? 1 : 0) + (OtpEnabled ? 1 : 0) < 2)
            {
                errors.Child("mfa").Add("enabled", ("validation_mfa_not_enough_auths", "MFA requires at least 2 auth methods to be enabled."));
                return;
            }
            if (MfaRule.Length > 0 && (checkRule(MfaRule) ?? SystemRule(MfaRule, original?.Auth.MfaRule)) is { } mfaRuleError)
            {
                errors.Child("mfa").Add("rule", mfaRuleError);
                return;
            }
        }

        if (PasswordEnabled)
            foreach (var name in IdentityFields)
            {
                FieldError? error = null;
                if (c.Fields.All(f => f.Name != name))
                    error = FieldError.With("validation_missing_field", $"Invalid or missing field {name}.", "fieldName", name);
                else if (IndexDef.FindSingleColumnUnique(c.Indexes, name) is null)
                    error = FieldError.With("validation_missing_unique_constraint", $"The field {name} doesn't have a UNIQUE constraint.", "fieldName", name);
                if (error is null) continue;
                errors.Child("passwordAuth").Add("identityFields", error);
                return;
            }
    }

    /// <summary>Each option's own checks (the Validate methods of PocketBase's option structs), under the option's key.</summary>
    internal void CheckOptions(ErrorTree own)
    {
        ValidateTemplate(AuthAlertTemplate, own.Child("authAlert").Child("emailTemplate"));
        if (PasswordEnabled && IdentityFields.Count == 0) own.Child("passwordAuth").Add("identityFields", Required);
        if (OAuth2Enabled) ValidateProviders(own.Child("oauth2"));
        if (OtpEnabled)
        {
            Range(own.Child("otp"), "duration", OtpDuration, 10, 86400);
            if (OtpLength == 0) own.Child("otp").Add("length", Required);
            else if (OtpLength < 4) own.Child("otp").Add("length", Min(4));
        }
        ValidateTemplate(OtpTemplate, own.Child("otp").Child("emailTemplate"));
        if (MfaEnabled) Range(own.Child("mfa"), "duration", MfaDuration, 10, 86400);
        ValidateToken(AuthToken, own.Child("authToken"));
        ValidateToken(PasswordResetToken, own.Child("passwordResetToken"));
        ValidateToken(EmailChangeToken, own.Child("emailChangeToken"));
        ValidateToken(VerificationToken, own.Child("verificationToken"));
        ValidateToken(FileToken, own.Child("fileToken"));
        ValidateTemplate(VerificationTemplate, own.Child("verificationTemplate"));
        ValidateTemplate(ResetPasswordTemplate, own.Child("resetPasswordTemplate"));
        ValidateTemplate(ConfirmEmailChangeTemplate, own.Child("confirmEmailChangeTemplate"));
    }

    private void ValidateProviders(ErrorTree errors)
    {
        var list = errors.Child("providers");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < Providers.Count; i++)
        {
            var name = Providers[i].Name;
            if (name.Length == 0) continue;
            if (!seen.Add(name))
            {
                list.Child(i.ToString(CultureInfo.InvariantCulture)).Add("name",
                    FieldError.With("validation_duplicated_provider", $"The provider {name} is already registered.", "name", name));
                return; // checkForDuplicatedProviders fails the list before its items are checked
            }
        }
        for (var i = 0; i < Providers.Count; i++) ValidateProvider(Providers[i], list.Child(i.ToString(CultureInfo.InvariantCulture)));
    }

    /// <summary>PocketBase's OAuth2ProviderConfig.Validate.</summary>
    internal static void ValidateProvider(OAuth2Provider p, ErrorTree item)
    {
        if (p.Name.Length == 0) item.Add("name", Required);
        else if (!ProviderNames.Contains(p.Name))
            item.Add("name", FieldError.With("validation_missing_provider", $"Invalid or missing provider with name {p.Name}.", "name", p.Name));
        if (p.ClientId.Length == 0) item.Add("clientId", Required);
        if (p.ClientSecret.Length == 0) item.Add("clientSecret", Required);
        foreach (var (key, url) in new[] { ("authURL", p.AuthUrl), ("tokenURL", p.TokenUrl), ("userInfoURL", p.UserInfoUrl) })
            if (url.Length > 0 && !Validators.IsUrl(url)) item.Add(key, ("validation_is_url", "Must be a valid URL."));
    }

    private static void ValidateTemplate(EmailTemplate t, ErrorTree errors)
    {
        if (t.Subject.Length == 0) errors.Add("subject", Required);
        if (t.Body.Length == 0) errors.Add("body", Required);
    }

    private static void ValidateToken(TokenConfig t, ErrorTree errors)
    {
        var length = t.Secret.EnumerateRunes().Count();
        if (t.Secret.Length == 0) errors.Add("secret", Required);
        else if (length is < 30 or > 255)
            errors.Add("secret", new FieldError("validation_length_out_of_range", "The length must be between 30 and 255.", [new("max", 255), new("min", 30)]));
        Range(errors, "duration", t.Duration, 10, 94670856);
    }

    /// <summary>Required, Min(min) and Max(max) on an integer, in ozzo-validation's order.</summary>
    private static void Range(ErrorTree errors, string key, long value, long min, long max)
    {
        if (value == 0) errors.Add(key, Required);
        else if (value < min) errors.Add(key, Min(min));
        else if (value > max) errors.Add(key, FieldError.With("validation_max_less_equal_than_required", $"Must be no greater than {max}.", "threshold", max));
    }

    private static FieldError Min(long min) => FieldError.With("validation_min_greater_equal_than_required", $"Must be no less than {min}.", "threshold", min);

    internal static readonly FieldError Required = ("validation_required", "Cannot be blank.");
    private static readonly FieldError NilOrNotEmpty = ("validation_nil_or_not_empty_required", "Cannot be blank.");
    internal static readonly FieldError RuleChange = ("validation_collection_system_rule_change", "System collection API rule cannot be changed.");

    // ---------------------------------------------------------------- save-time adjustments

    /// <summary>Collection.unsetMissingOAuth2MappedFields: mapped fields that don't exist are cleared (before validation).</summary>
    internal void UnsetMissingMappedFields(Collection c)
    {
        bool Missing(string name) => name.Length > 0 && c.Fields.All(f => f.Name != name);
        if (Missing(MappedId)) MappedId = "";
        if (Missing(MappedName)) MappedName = "";
        if (Missing(MappedUsername)) MappedUsername = "";
        if (Missing(MappedAvatarUrl)) MappedAvatarUrl = "";
    }

    /// <summary>
    /// What PocketBase forces when it saves the _superusers collection (after validation): no OAuth2, password
    /// sign-in always on, and OTP only together with MFA.
    /// </summary>
    internal void ForceSuperuserRules()
    {
        OAuth2Enabled = false;
        Providers = [];
        PasswordEnabled = true;
        if (OtpEnabled) MfaEnabled = true;
    }
}

/// <summary>PocketBase's default e-mail templates (core/collection_model_auth_templates.go).</summary>
internal static class DefaultTemplates
{
    public static readonly EmailTemplate Verification = new()
    {
        Subject = "Verify your {APP_NAME} email",
        Body = "<p>Hello,</p>\n<p>Thank you for joining us at {APP_NAME}.</p>\n<p>Click on the button below to verify your email address.</p>\n<p>\n  <a class=\"btn\" href=\"{APP_URL}/_/#/auth/confirm-verification/{TOKEN}\" target=\"_blank\" rel=\"noopener\">Verify</a>\n</p>\n<p><i>If you didn't recently register, please ignore this email.</i></p>\n<p>\n  Thanks,<br/>\n  {APP_NAME} team\n</p>",
    };

    public static readonly EmailTemplate ResetPassword = new()
    {
        Subject = "Reset your {APP_NAME} password",
        Body = "<p>Hello,</p>\n<p>Click on the button below to reset your password.</p>\n<p>\n  <a class=\"btn\" href=\"{APP_URL}/_/#/auth/confirm-password-reset/{TOKEN}\" target=\"_blank\" rel=\"noopener\">Reset password</a>\n</p>\n<p><i>If you didn't ask to reset your password, please ignore this email.</i></p>\n<p>\n  Thanks,<br/>\n  {APP_NAME} team\n</p>",
    };

    public static readonly EmailTemplate ConfirmEmailChange = new()
    {
        Subject = "Confirm your {APP_NAME} new email address",
        Body = "<p>Hello,</p>\n<p>Click on the button below to confirm your new email address.</p>\n<p>\n  <a class=\"btn\" href=\"{APP_URL}/_/#/auth/confirm-email-change/{TOKEN}\" target=\"_blank\" rel=\"noopener\">Confirm new email</a>\n</p>\n<p><i>If you didn't ask to change your email address, please ignore this email.</i></p>\n<p>\n  Thanks,<br/>\n  {APP_NAME} team\n</p>",
    };

    public static readonly EmailTemplate Otp = new()
    {
        Subject = "OTP for {APP_NAME}",
        Body = "<p>Hello,</p>\n<p>Your one-time password is: <strong>{OTP}</strong></p>\n<p><i>If you didn't ask for the one-time password, you can ignore this email.</i></p>\n<p>\n  Thanks,<br/>\n  {APP_NAME} team\n</p>",
    };

    public static readonly EmailTemplate AuthAlert = new()
    {
        Subject = "Login from a new location",
        Body = "<p>Hello,</p>\n<p>We noticed a login to your {APP_NAME} account from a new location:</p>\n<p><em>{ALERT_INFO}</em></p>\n<p><strong>If this wasn't you, you should immediately change your {APP_NAME} account password to revoke access from all other locations.</strong></p>\n<p>If this was you, you may disregard this email.</p>\n<p>\n  Thanks,<br/>\n  {APP_NAME} team\n</p>",
    };
}
