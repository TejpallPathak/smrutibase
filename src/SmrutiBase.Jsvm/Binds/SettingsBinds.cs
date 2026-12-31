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
        .Part("smtp", "core.SMTPConfig", s => s.Smtp)
        .Part("backups", "core.BackupsConfig", s => s.Backups)
        .Part("s3", "core.S3Config", s => s.S3)
        .Part("meta", "core.MetaConfig", s => s.Meta)
        .Part("rateLimits", "core.RateLimitsConfig", s => s.RateLimits)
        .Part("trustedProxy", "core.TrustedProxyConfig", s => s.TrustedProxy)
        .Part("batch", "core.BatchConfig", s => s.Batch)
        .Part("logs", "core.LogsConfig", s => s.Logs)
        .Words("superuserIPs", s => s.SuperuserIPs, (s, v) => s.SuperuserIPs = v)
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
            // (goja would make settings without any value of another object, and empty these)
            var other = c.Host<AppSettings>(0) ?? throw (c[0].IsNullish ? new GoPanicException(GoStructs.NilPanic)
                : SecurityBinds.Param(0, "could not convert " + SecurityBinds.GoString(c.Vm, c[0]) + " to core.Settings"));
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
        .Flag("enabled", x => x.Enabled, (x, v) => x.Enabled = v)
        .Whole("port", x => x.Port, (x, v) => x.Port = v)
        .Text("host", x => x.Host, (x, v) => x.Host = v)
        .Text("username", x => x.Username, (x, v) => x.Username = v)
        .Text("password", x => x.Password, (x, v) => x.Password = v)
        .Text("authMethod", x => x.AuthMethod, (x, v) => x.AuthMethod = v)
        .Flag("tls", x => x.Tls, (x, v) => x.Tls = v)
        .Text("localName", x => x.LocalName, (x, v) => x.LocalName = v)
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
        .Flag("enabled", x => x.Enabled, (x, v) => x.Enabled = v)
        .Text("bucket", x => x.Bucket, (x, v) => x.Bucket = v)
        .Text("region", x => x.Region, (x, v) => x.Region = v)
        .Text("endpoint", x => x.Endpoint, (x, v) => x.Endpoint = v)
        .Text("accessKey", x => x.AccessKey, (x, v) => x.AccessKey = v)
        .Text("secret", x => x.Secret, (x, v) => x.Secret = v)
        .Flag("forcePathStyle", x => x.ForcePathStyle, (x, v) => x.ForcePathStyle = v)
        .JsonFields()
        .Method("validate", 0, (_, x) => Check("s3", s => s.S3 = x));

    internal static readonly JsClass<BackupsSettings> BackupsClass = new JsClass<BackupsSettings>("BackupsConfig")
        .Text("cron", x => x.Cron, (x, v) => x.Cron = v)
        .Whole("cronMaxKeep", x => x.CronMaxKeep, (x, v) => x.CronMaxKeep = v)
        .Part("s3", "core.S3Config", x => x.S3)
        .JsonFields()
        .Method("validate", 0, (_, x) => Check("backups", s => s.Backups = x));

    internal static readonly JsClass<MetaSettings> MetaClass = new JsClass<MetaSettings>("MetaConfig")
        .Text("accentColor", x => x.AccentColor, (x, v) => x.AccentColor = v)
        .Text("appName", x => x.AppName, (x, v) => x.AppName = v)
        .Text("appURL", x => x.AppUrl, (x, v) => x.AppUrl = v)
        .Text("senderName", x => x.SenderName, (x, v) => x.SenderName = v)
        .Text("senderAddress", x => x.SenderAddress, (x, v) => x.SenderAddress = v)
        .Flag("hideControls", x => x.HideControls, (x, v) => x.HideControls = v)
        .JsonFields()
        .Method("validate", 0, (_, x) => Check("meta", s => s.Meta = x));

    internal static readonly JsClass<RateLimitsSettings> RateLimitsClass = new JsClass<RateLimitsSettings>("RateLimitsConfig")
        .Parts("rules", "core.RateLimitRule", x => x.Rules, (x, v) => x.Rules = v)
        .Words("excludedIPs", x => x.ExcludedIPs, (x, v) => x.ExcludedIPs = v)
        .Flag("enabled", x => x.Enabled, (x, v) => x.Enabled = v)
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
        .Text("label", x => x.Label, (x, v) => x.Label = v)
        .Text("audience", x => x.Audience, (x, v) => x.Audience = v)
        .Whole("duration", x => x.Duration, (x, v) => x.Duration = v)
        .Whole("maxRequests", x => x.MaxRequests, (x, v) => x.MaxRequests = v)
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
        .Words("headers", x => x.Headers, (x, v) => x.Headers = v)
        .Flag("useLeftmostIP", x => x.UseLeftmostIP, (x, v) => x.UseLeftmostIP = v)
        .JsonFields()
        .Method("validate", 0, (_, x) => Check("trustedProxy", s => s.TrustedProxy = x));

    internal static readonly JsClass<BatchSettings> BatchClass = new JsClass<BatchSettings>("BatchConfig")
        .Flag("enabled", x => x.Enabled, (x, v) => x.Enabled = v)
        .Whole("maxRequests", x => x.MaxRequests, (x, v) => x.MaxRequests = v)
        .Whole("timeout", x => x.Timeout, (x, v) => x.Timeout = v)
        .Whole("maxBodySize", x => x.MaxBodySize, (x, v) => x.MaxBodySize = v)
        .JsonFields()
        .Method("validate", 0, (_, x) => Check("batch", s => s.Batch = x));

    internal static readonly JsClass<LogsSettings> LogsClass = new JsClass<LogsSettings>("LogsConfig")
        .Whole("maxDataSize", x => x.MaxDataSize, (x, v) => x.MaxDataSize = v)
        .Whole("maxDays", x => x.MaxDays, (x, v) => x.MaxDays = v)
        .Whole("minLevel", x => x.MinLevel, (x, v) => x.MinLevel = v)
        .Flag("logIP", x => x.LogIP, (x, v) => x.LogIP = v)
        .Flag("logAuthId", x => x.LogAuthId, (x, v) => x.LogAuthId = v)
        .JsonFields()
        .Method("validate", 0, (_, x) => Check("logs", s => s.Logs = x));

    /// <summary>Makes sure the classes above are registered.</summary>
    public static void Init() => GC.KeepAlive(SettingsClass);

    /// <summary>The settings JSON without the secrets (the SMTP password and the S3 secrets), as PocketBase's API writes it.</summary>
    static string? Json(AppSettings s) => GoJsonWriter.Text(w => SettingsJson.Write(w, s, secrets: false));

    static string RuleJson(RateLimitRule r) => r.ToString();
}
