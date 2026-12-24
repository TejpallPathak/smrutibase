using SmrutiBase.Jsvm.QuickJs;
using SmrutiBase.Jsvm.Runtime;

namespace SmrutiBase.Jsvm.Binds;

/// <summary>
/// PocketBase's <c>core.Settings</c> and its sections as JavaScript sees them (B9 phase 2 step 3): <c>$app.settings()</c>
/// gives a copy whose sections and lists (rate limit rules, trusted proxy headers) are changed in place and saved with
/// <c>$app.save(settings)</c>.
/// </summary>
internal static class SettingsBinds
{
    internal static readonly JsClass<AppSettings> SettingsClass = new JsClass<AppSettings>("Settings")
        .Value("smtp", s => s.Smtp)
        .Value("backups", s => s.Backups)
        .Value("s3", s => s.S3)
        .Value("meta", s => s.Meta)
        .Value("rateLimits", s => s.RateLimits)
        .Value("trustedProxy", s => s.TrustedProxy)
        .Value("batch", s => s.Batch)
        .Value("logs", s => s.Logs)
        .List("superuserIPs", SliceKind.Strings, s => s.SuperuserIPs, (s, v) => s.SuperuserIPs = Strings(v))
        .Method("isNew", 0, (c, s) => JSValue.Bool(s.IsNew))
        .Action("markAsNew", 0, (c, s) => s.MarkAsNew())
        .Action("markAsNotNew", 0, (c, s) => s.MarkAsNotNew())
        .Method("tableName", 0, (c, s) => c.Vm.NewString(AppSettings.Table))
        .Method("pk", 0, (c, s) => c.Vm.NewString(AppSettings.Key))
        .Method("lastSavedPK", 0, (c, s) => c.Vm.NewString(s.IsNew ? "" : AppSettings.Key))
        .Action("postScan", 0, (_, s) => s.MarkAsNotNew())
        .Action("postValidate", 1, (c, s) => CoreBinds.Wait((c.Host<SmrutiApp>(0) ?? throw new GoPanicException(GoStructs.NilPanic)).ValidateAsync(s)))
        .Method("dbExport", 1, (c, s) =>
        {
            var now = GoInstant.From(DateTime.UtcNow);
            var row = new Dictionary<string, object?> { ["id"] = AppSettings.Key, ["updated"] = now, ["value"] = SettingsStore.StoredValue(s, c.Host<SmrutiApp>(0)?.EncryptionEnv ?? "") };
            if (s.IsNew) row["created"] = now;
            return c.Return(row);
        })
        .Method("clone", 0, (c, s) => c.Return(s.Clone()))
        .Action("merge", 1, (c, s) =>
        {
            var other = c.Host<AppSettings>(0) ?? throw new GoPanicException(GoStructs.NilPanic);
            using var doc = global::SmrutiBase.Json.Parse(SettingsJson.ToBytes(other, secrets: true));
            SettingsJson.Merge(s, doc.RootElement);
        })
        .Method("string", 0, (c, s) => c.Vm.NewString(Json(s) ?? "{}"))
        .MarshalJson(Json)
        .Json(Json)
        .Stringer(s => Json(s) ?? "{}");

    // A section's own Validate: the settings' checks with only this section filled in.
    static JSValue Check(string section, Action<AppSettings> fill)
    {
        var settings = AppSettings.Defaults();
        fill(settings);
        return Throw(SettingsValidator.Validate(settings).Child(section));
    }

    internal static JSValue Throw(ErrorTree errors) => errors.IsEmpty ? JSValue.Undefined : throw new ValidationException(errors);

    internal static readonly JsClass<SmtpSettings> SmtpClass = new JsClass<SmtpSettings>("SMTPConfig")
        .Value("enabled", x => x.Enabled, (x, v) => x.Enabled = GoCast.ToBool(v))
        .Value("port", x => x.Port, (x, v) => x.Port = GoCast.ToInt64(v))
        .Value("host", x => x.Host, (x, v) => x.Host = GoCast.ToString(v))
        .Value("username", x => x.Username, (x, v) => x.Username = GoCast.ToString(v))
        .Value("password", x => x.Password, (x, v) => x.Password = GoCast.ToString(v))
        .Value("authMethod", x => x.AuthMethod, (x, v) => x.AuthMethod = GoCast.ToString(v))
        .Value("tls", x => x.Tls, (x, v) => x.Tls = GoCast.ToBool(v))
        .Value("localName", x => x.LocalName, (x, v) => x.LocalName = GoCast.ToString(v))
        .JsonFields()
        .MarshalJson(x => GoJsonWriter.Text(w =>
        {
            w.WriteStartObject();
            w.WriteBoolean("enabled", x.Enabled);
            w.WriteNumber("port", x.Port);
            w.WriteString("host", x.Host);
            w.WriteString("username", x.Username);
            w.WriteString("password", x.Password);
            w.WriteString("authMethod", x.AuthMethod);
            w.WriteBoolean("tls", x.Tls);
            w.WriteString("localName", x.LocalName);
            w.WriteEndObject();
        }))
        .Method("validate", 0, (_, x) => Check("smtp", s => s.Smtp = x));

    internal static readonly JsClass<S3Settings> S3Class = new JsClass<S3Settings>("S3Config")
        .Value("enabled", x => x.Enabled, (x, v) => x.Enabled = GoCast.ToBool(v))
        .Value("bucket", x => x.Bucket, (x, v) => x.Bucket = GoCast.ToString(v))
        .Value("region", x => x.Region, (x, v) => x.Region = GoCast.ToString(v))
        .Value("endpoint", x => x.Endpoint, (x, v) => x.Endpoint = GoCast.ToString(v))
        .Value("accessKey", x => x.AccessKey, (x, v) => x.AccessKey = GoCast.ToString(v))
        .Value("secret", x => x.Secret, (x, v) => x.Secret = GoCast.ToString(v))
        .Value("forcePathStyle", x => x.ForcePathStyle, (x, v) => x.ForcePathStyle = GoCast.ToBool(v))
        .JsonFields()
        .Method("validate", 0, (_, x) => Check("s3", s => s.S3 = x));

    internal static readonly JsClass<BackupsSettings> BackupsClass = new JsClass<BackupsSettings>("BackupsConfig")
        .Value("cron", x => x.Cron, (x, v) => x.Cron = GoCast.ToString(v))
        .Value("cronMaxKeep", x => x.CronMaxKeep, (x, v) => x.CronMaxKeep = GoCast.ToInt64(v))
        .Value("s3", x => x.S3)
        .JsonFields()
        .Method("validate", 0, (_, x) => Check("backups", s => s.Backups = x));

    internal static readonly JsClass<MetaSettings> MetaClass = new JsClass<MetaSettings>("MetaConfig")
        .Value("accentColor", x => x.AccentColor, (x, v) => x.AccentColor = GoCast.ToString(v))
        .Value("appName", x => x.AppName, (x, v) => x.AppName = GoCast.ToString(v))
        .Value("appURL", x => x.AppUrl, (x, v) => x.AppUrl = GoCast.ToString(v))
        .Value("senderName", x => x.SenderName, (x, v) => x.SenderName = GoCast.ToString(v))
        .Value("senderAddress", x => x.SenderAddress, (x, v) => x.SenderAddress = GoCast.ToString(v))
        .Value("hideControls", x => x.HideControls, (x, v) => x.HideControls = GoCast.ToBool(v))
        .JsonFields()
        .Method("validate", 0, (_, x) => Check("meta", s => s.Meta = x));

    internal static readonly JsClass<RateLimitsSettings> RateLimitsClass = new JsClass<RateLimitsSettings>("RateLimitsConfig")
        .List("rules", SliceKind.Of("core.RateLimitRule", v => v is null ? new RateLimitRule() : RuleOf(v), () => new RateLimitRule()), x => x.Rules, (x, v) => x.Rules = Rules(v))
        .List("excludedIPs", SliceKind.Strings, x => x.ExcludedIPs, (x, v) => x.ExcludedIPs = Strings(v))
        .Value("enabled", x => x.Enabled, (x, v) => x.Enabled = GoCast.ToBool(v))
        .JsonFields()
        .Method("findRateLimitRule", 2, (c, x) =>
        {
            var labels = c.Any(0) is System.Collections.IEnumerable items and not string ? items.Cast<object?>().Select(GoCast.ToString).ToList() : [];
            var found = x.FindRateLimitRule(labels, c.Strings(1));
            return c.Return(new List<object?> { found ?? new RateLimitRule(), found is not null });
        })
        .Method("validate", 0, (_, x) => Check("rateLimits", s => s.RateLimits = x));

    /// <summary>A rate limit rule; its string form is its JSON, as PocketBase's RateLimitRule.String().</summary>
    internal static readonly JsClass<RateLimitRule> RateLimitRuleClass = new JsClass<RateLimitRule>("RateLimitRule")
        .Value("label", x => x.Label, (x, v) => x.Label = GoCast.ToString(v))
        .Value("audience", x => x.Audience, (x, v) => x.Audience = GoCast.ToString(v))
        .Value("duration", x => x.Duration, (x, v) => x.Duration = GoCast.ToInt64(v))
        .Value("maxRequests", x => x.MaxRequests, (x, v) => x.MaxRequests = GoCast.ToInt64(v))
        .Method("durationTime", 0, (c, x) => c.Return(new GoDurationValue(x.Duration * 1_000_000_000)))
        .Method("string", 0, (c, x) => c.Vm.NewString(RuleJson(x)))
        .Method("validate", 0, (_, x) =>
        {
            var settings = AppSettings.Defaults();
            settings.RateLimits = new RateLimitsSettings { Rules = [x] };
            return Throw(SettingsValidator.Validate(settings).Child("rateLimits").Child("rules").Child("0"));
        })
        .Json(RuleJson)
        .Stringer(RuleJson);

    internal static readonly JsClass<TrustedProxySettings> TrustedProxyClass = new JsClass<TrustedProxySettings>("TrustedProxyConfig")
        .List("headers", SliceKind.Strings, x => x.Headers, (x, v) => x.Headers = Strings(v))
        .Value("useLeftmostIP", x => x.UseLeftmostIP, (x, v) => x.UseLeftmostIP = GoCast.ToBool(v))
        .JsonFields()
        .Method("validate", 0, (_, x) => Check("trustedProxy", s => s.TrustedProxy = x));

    internal static readonly JsClass<BatchSettings> BatchClass = new JsClass<BatchSettings>("BatchConfig")
        .Value("enabled", x => x.Enabled, (x, v) => x.Enabled = GoCast.ToBool(v))
        .Value("maxRequests", x => x.MaxRequests, (x, v) => x.MaxRequests = GoCast.ToInt64(v))
        .Value("timeout", x => x.Timeout, (x, v) => x.Timeout = GoCast.ToInt64(v))
        .Value("maxBodySize", x => x.MaxBodySize, (x, v) => x.MaxBodySize = GoCast.ToInt64(v))
        .JsonFields()
        .Method("validate", 0, (_, x) => Check("batch", s => s.Batch = x));

    internal static readonly JsClass<LogsSettings> LogsClass = new JsClass<LogsSettings>("LogsConfig")
        .Value("maxDataSize", x => x.MaxDataSize, (x, v) => x.MaxDataSize = GoCast.ToInt64(v))
        .Value("maxDays", x => x.MaxDays, (x, v) => x.MaxDays = GoCast.ToInt64(v))
        .Value("minLevel", x => x.MinLevel, (x, v) => x.MinLevel = GoCast.ToInt64(v))
        .Value("logIP", x => x.LogIP, (x, v) => x.LogIP = GoCast.ToBool(v))
        .Value("logAuthId", x => x.LogAuthId, (x, v) => x.LogAuthId = GoCast.ToBool(v))
        .JsonFields()
        .Method("validate", 0, (_, x) => Check("logs", s => s.Logs = x));

    /// <summary>Makes sure the classes above are registered.</summary>
    public static void Init() => GC.KeepAlive(SettingsClass);

    /// <summary>The settings JSON without the secrets (the SMTP password and the S3 secrets), as PocketBase's API writes it.</summary>
    static string? Json(AppSettings s) => GoJsonWriter.Text(w => SettingsJson.Write(w, s, secrets: false));

    static string RuleJson(RateLimitRule r) => r.ToString();

    static List<string> Strings(object? v) => v is System.Collections.IEnumerable items and not string
        ? items.Cast<object?>().Select(GoCast.ToString).ToList()
        : [];

    static List<RateLimitRule> Rules(object? v)
    {
        var result = new List<RateLimitRule>();
        if (v is not System.Collections.IEnumerable items || v is string) return result;
        foreach (var item in items) result.Add(RuleOf(item) ?? throw new JsErrorException(JsErrorKind.TypeError, "expects rate limit rules"));
        return result;
    }

    // A copy of a rule, or one made from a plain object's fields; null for anything else
    static RateLimitRule? RuleOf(object? item) => item switch
    {
        RateLimitRule r => new RateLimitRule { Label = r.Label, Audience = r.Audience, Duration = r.Duration, MaxRequests = r.MaxRequests },
        Dictionary<string, object?> map => new RateLimitRule
        {
            Label = map.TryGetValue("label", out var l) ? GoCast.ToString(l) : "",
            Audience = map.TryGetValue("audience", out var a) ? GoCast.ToString(a) : "",
            Duration = map.TryGetValue("duration", out var d) ? GoCast.ToInt64(d) : 0,
            MaxRequests = map.TryGetValue("maxRequests", out var m) ? GoCast.ToInt64(m) : 0,
        },
        _ => null,
    };
}
