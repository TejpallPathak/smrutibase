using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SmrutiBase;

// The application settings, shaped like PocketBase's (GET/PATCH /api/settings). Section classes hold plain values;
// a saved AppSettings is never changed again: an update clones it, merges, validates and swaps the reference.

public sealed class SmtpSettings
{
    public bool Enabled { get; set; }
    public long Port { get; set; }
    public string Host { get; set; } = "";
    public string Username { get; set; } = "";
    public string Password { get; set; } = "";
    public string AuthMethod { get; set; } = "";
    public bool Tls { get; set; }
    public string LocalName { get; set; } = "";
}

public sealed class S3Settings
{
    public bool Enabled { get; set; }
    public string Bucket { get; set; } = "";
    public string Region { get; set; } = "";
    public string Endpoint { get; set; } = "";
    public string AccessKey { get; set; } = "";
    public string Secret { get; set; } = "";
    public bool ForcePathStyle { get; set; }
}

public sealed class BackupsSettings
{
    public string Cron { get; set; } = "";
    public long CronMaxKeep { get; set; }
    public S3Settings S3 { get; set; } = new();
}

public sealed class MetaSettings
{
    public string AccentColor { get; set; } = "";
    public string AppName { get; set; } = "";
    public string AppUrl { get; set; } = "";
    public string SenderName { get; set; } = "";
    public string SenderAddress { get; set; } = "";
    public bool HideControls { get; set; }
}

/// <summary>
/// A rate limit rule (PocketBase's <c>core.RateLimitRule</c>). The label is a tag ("users:auth", "*:create"), a path
/// ("/api/health", "GET /api/health") or a path prefix ending in "/" ("/api/", "POST /api/collections/").
/// </summary>
public sealed class RateLimitRule
{
    /// <summary>The rule applies to guests and signed-in users.</summary>
    public const string AudienceAll = "";
    /// <summary>The rule applies to guests only.</summary>
    public const string AudienceGuest = "@guest";
    /// <summary>The rule applies to signed-in users only.</summary>
    public const string AudienceAuth = "@auth";

    public string Label { get; set; } = "";
    public string Audience { get; set; } = "";
    /// <summary>The window, in seconds.</summary>
    public long Duration { get; set; }
    /// <summary>The most requests per client IP in each window.</summary>
    public long MaxRequests { get; set; }

    /// <summary>The rule as JSON, as PocketBase's <c>RateLimitRule.String()</c> writes it (the 429's log details).</summary>
    public override string ToString() =>
        "{\"label\":" + GoJsonWriter.TryMarshal(Label) + ",\"audience\":" + GoJsonWriter.TryMarshal(Audience) +
        ",\"duration\":" + Duration.ToString(System.Globalization.CultureInfo.InvariantCulture) +
        ",\"maxRequests\":" + MaxRequests.ToString(System.Globalization.CultureInfo.InvariantCulture) + "}";
}

public sealed class RateLimitsSettings
{
    public List<RateLimitRule> Rules { get; set; } = [];
    public List<string> ExcludedIPs { get; set; } = [];
    public bool Enabled { get; set; }

    /// <summary>
    /// The first rule that matches one of <paramref name="searchLabels"/>, in their order (PocketBase's
    /// <c>FindRateLimitRule</c>): for each label a rule with exactly that label, then a prefix rule (a label ending in
    /// "/") that starts the label followed by "/". With <paramref name="onlyAudience"/> given, only rules for one of those
    /// audiences count. Null when none matches.
    /// </summary>
    public RateLimitRule? FindRateLimitRule(IReadOnlyList<string> searchLabels, params string[] onlyAudience)
    {
        List<RateLimitRule>? prefixRules = null;
        for (var i = 0; i < searchLabels.Count; i++)
        {
            var label = searchLabels[i];
            foreach (var rule in Rules)
            {
                if (label == rule.Label && Allowed(rule)) return rule;
                if (i == 0 && rule.Label.EndsWith('/')) (prefixRules ??= []).Add(rule);
            }
            if (prefixRules is null) continue;
            foreach (var rule in prefixRules)
                if (StartsWithPrefix(label, rule.Label) && Allowed(rule)) return rule;
        }
        return null;

        bool Allowed(RateLimitRule rule) => onlyAudience.Length == 0 || Array.IndexOf(onlyAudience, rule.Audience) >= 0;

        // whether label + "/" starts with the prefix, which ends in "/"
        static bool StartsWithPrefix(string label, string prefix) =>
            prefix.Length == label.Length + 1 ? prefix.AsSpan(0, label.Length).SequenceEqual(label) : label.StartsWith(prefix, StringComparison.Ordinal);
    }
}

public sealed class TrustedProxySettings
{
    public List<string> Headers { get; set; } = [];
    public bool UseLeftmostIP { get; set; }
}

public sealed class BatchSettings
{
    public bool Enabled { get; set; }
    public long MaxRequests { get; set; }
    public long Timeout { get; set; }
    public long MaxBodySize { get; set; }
}

public sealed class LogsSettings
{
    public long MaxDataSize { get; set; }
    public long MaxDays { get; set; }
    public long MinLevel { get; set; }
    public bool LogIP { get; set; }
    public bool LogAuthId { get; set; }
}

/// <summary>
/// The app settings (PocketBase's <c>core.Settings</c>), a model stored as JSON in the `_params` row "settings". Save a
/// changed copy with <see cref="SmrutiApp.SaveAsync(AppSettings)"/>; the current ones are <c>SettingsStore.Current</c>.
/// </summary>
public sealed class AppSettings : IModel
{
    internal const string Table = "_params", Key = "settings";
    private static readonly string[] ModelTags = [Table];
    private bool _stored;

    public List<string> SuperuserIPs { get; set; } = [];
    public SmtpSettings Smtp { get; set; } = new();
    public BackupsSettings Backups { get; set; } = new();
    public S3Settings S3 { get; set; } = new();
    public MetaSettings Meta { get; set; } = new();
    public RateLimitsSettings RateLimits { get; set; } = new();
    public TrustedProxySettings TrustedProxy { get; set; } = new();
    public BatchSettings Batch { get; set; } = new();
    public LogsSettings Logs { get; set; } = new();

    /// <summary>PocketBase 0.43's defaults for a new data folder.</summary>
    internal static AppSettings Defaults() => new()
    {
        Smtp = new() { Port = 587, Host = "smtp.example.com" },
        Backups = new() { CronMaxKeep = 3 },
        Meta = new()
        {
            AccentColor = "#1055c9", AppName = "Acme", AppUrl = "http://localhost:8090",
            SenderName = "Support", SenderAddress = "support@example.com",
        },
        RateLimits = new()
        {
            Rules =
            [
                new() { Label = "*:auth", Duration = 3, MaxRequests = 2 },
                new() { Label = "*:create", Duration = 5, MaxRequests = 20 },
                new() { Label = "/api/batch", Duration = 1, MaxRequests = 3 },
                new() { Label = "/api/", Duration = 10, MaxRequests = 300 },
            ],
        },
        Batch = new() { MaxRequests = 50, Timeout = 3 },
        Logs = new() { MaxDays = 5, LogIP = true },
    };

    /// <summary>A deep copy, new or stored like this one.</summary>
    public AppSettings Clone()
    {
        using var doc = Json.Parse(SettingsJson.ToBytes(this, secrets: true));
        var copy = new AppSettings { _stored = _stored };
        SettingsJson.Merge(copy, doc.RootElement);
        return copy;
    }

    // ---- IModel ----

    string IModel.TableName => Table;

    string IModel.PK => Key;

    public bool IsNew => !_stored;

    public void MarkAsNew() => _stored = false;

    public void MarkAsNotNew() => _stored = true;

    IReadOnlyList<string> IModel.HookTags => ModelTags;
}

/// <summary>
/// Reads and writes settings JSON the way PocketBase's Go decoder does: objects merge into the current values,
/// arrays are replaced (their items start empty), null resets a value to empty/zero/false, keys match as json v2's
/// MatchCaseInsensitiveNames matches them (case, '_' and '-' ignored), unknown keys are ignored, and a wrong type or a
/// duplicate key rejects the whole body.
/// </summary>
internal static class SettingsJson
{
    internal sealed class LoadException() : Exception("An error occurred while loading the submitted data.");

    public static void Merge(AppSettings s, JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) throw new LoadException();
        CheckDuplicates(root);
        if (Get(root, "superuserIPs", out var v)) s.SuperuserIPs = Strings(v);
        if (Get(root, "smtp", out v)) s.Smtp = Section(v, s.Smtp, MergeSmtp);
        if (Get(root, "backups", out v)) s.Backups = Section(v, s.Backups, MergeBackups);
        if (Get(root, "s3", out v)) s.S3 = Section(v, s.S3, MergeS3);
        if (Get(root, "meta", out v)) s.Meta = Section(v, s.Meta, MergeMeta);
        if (Get(root, "rateLimits", out v)) s.RateLimits = Section(v, s.RateLimits, MergeRateLimits);
        if (Get(root, "trustedProxy", out v)) s.TrustedProxy = Section(v, s.TrustedProxy, MergeTrustedProxy);
        if (Get(root, "batch", out v)) s.Batch = Section(v, s.Batch, MergeBatch);
        if (Get(root, "logs", out v)) s.Logs = Section(v, s.Logs, MergeLogs);
    }

    private static void MergeSmtp(JsonElement o, SmtpSettings x)
    {
        if (Get(o, "enabled", out var v)) x.Enabled = Bool(v);
        if (Get(o, "port", out v)) x.Port = Int(v);
        if (Get(o, "host", out v)) x.Host = Str(v);
        if (Get(o, "username", out v)) x.Username = Str(v);
        if (Get(o, "password", out v)) x.Password = Str(v);
        if (Get(o, "authMethod", out v)) x.AuthMethod = Str(v);
        if (Get(o, "tls", out v)) x.Tls = Bool(v);
        if (Get(o, "localName", out v)) x.LocalName = Str(v);
    }

    private static void MergeS3(JsonElement o, S3Settings x)
    {
        if (Get(o, "enabled", out var v)) x.Enabled = Bool(v);
        if (Get(o, "bucket", out v)) x.Bucket = Str(v);
        if (Get(o, "region", out v)) x.Region = Str(v);
        if (Get(o, "endpoint", out v)) x.Endpoint = Str(v);
        if (Get(o, "accessKey", out v)) x.AccessKey = Str(v);
        if (Get(o, "secret", out v)) x.Secret = Str(v);
        if (Get(o, "forcePathStyle", out v)) x.ForcePathStyle = Bool(v);
    }

    private static void MergeBackups(JsonElement o, BackupsSettings x)
    {
        if (Get(o, "cron", out var v)) x.Cron = Str(v);
        if (Get(o, "cronMaxKeep", out v)) x.CronMaxKeep = Int(v);
        if (Get(o, "s3", out v)) x.S3 = Section(v, x.S3, MergeS3);
    }

    private static void MergeMeta(JsonElement o, MetaSettings x)
    {
        if (Get(o, "accentColor", out var v)) x.AccentColor = Str(v);
        if (Get(o, "appName", out v)) x.AppName = Str(v);
        if (Get(o, "appURL", out v)) x.AppUrl = Str(v);
        if (Get(o, "senderName", out v)) x.SenderName = Str(v);
        if (Get(o, "senderAddress", out v)) x.SenderAddress = Str(v);
        if (Get(o, "hideControls", out v)) x.HideControls = Bool(v);
    }

    private static void MergeRateLimits(JsonElement o, RateLimitsSettings x)
    {
        if (Get(o, "rules", out var v))
        {
            x.Rules = [];
            if (v.ValueKind == JsonValueKind.Array)
                foreach (var item in v.EnumerateArray()) x.Rules.Add(Section(item, new RateLimitRule(), MergeRule));
            else if (v.ValueKind != JsonValueKind.Null) throw new LoadException();
        }
        if (Get(o, "excludedIPs", out v)) x.ExcludedIPs = Strings(v);
        if (Get(o, "enabled", out v)) x.Enabled = Bool(v);
    }

    private static void MergeRule(JsonElement o, RateLimitRule x)
    {
        if (Get(o, "label", out var v)) x.Label = Str(v);
        if (Get(o, "audience", out v)) x.Audience = Str(v);
        if (Get(o, "duration", out v)) x.Duration = Int(v);
        if (Get(o, "maxRequests", out v)) x.MaxRequests = Int(v);
    }

    private static void MergeTrustedProxy(JsonElement o, TrustedProxySettings x)
    {
        if (Get(o, "headers", out var v)) x.Headers = Strings(v);
        if (Get(o, "useLeftmostIP", out v)) x.UseLeftmostIP = Bool(v);
    }

    private static void MergeBatch(JsonElement o, BatchSettings x)
    {
        if (Get(o, "enabled", out var v)) x.Enabled = Bool(v);
        if (Get(o, "maxRequests", out v)) x.MaxRequests = Int(v);
        if (Get(o, "timeout", out v)) x.Timeout = Int(v);
        if (Get(o, "maxBodySize", out v)) x.MaxBodySize = Int(v);
    }

    private static void MergeLogs(JsonElement o, LogsSettings x)
    {
        if (Get(o, "maxDataSize", out var v)) x.MaxDataSize = Int(v);
        if (Get(o, "maxDays", out v)) x.MaxDays = Int(v);
        if (Get(o, "minLevel", out v)) x.MinLevel = Int(v);
        if (Get(o, "logIP", out v)) x.LogIP = Bool(v);
        if (Get(o, "logAuthId", out v)) x.LogAuthId = Bool(v);
    }

    /// <summary>null gives a fresh empty section; an object merges into the current one; anything else is a type error.</summary>
    private static T Section<T>(JsonElement v, T current, Action<JsonElement, T> merge) where T : new()
    {
        if (v.ValueKind == JsonValueKind.Null) return new T();
        if (v.ValueKind != JsonValueKind.Object) throw new LoadException();
        merge(v, current);
        return current;
    }

    /// <summary>
    /// The member json v2 decodes into the field <paramref name="name"/> (MatchCaseInsensitiveNames): the exact name,
    /// else a name that folds the same (case, '_' and '-' ignored). Two members for one field have been refused before
    /// (the request's GoShape check).
    /// </summary>
    private static bool Get(JsonElement obj, string name, out JsonElement value)
    {
        value = default;
        var found = false;
        string? folded = null;
        foreach (var p in obj.EnumerateObject())
        {
            if (p.NameEquals(name)) { value = p.Value; return true; }
            if (!found && Payload.Fold(p.Name) == (folded ??= Payload.Fold(name))) { value = p.Value; found = true; }
        }
        return found;
    }

    private static void CheckDuplicates(JsonElement e)
    {
        if (e.ValueKind == JsonValueKind.Object)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var p in e.EnumerateObject())
            {
                if (!seen.Add(p.Name)) throw new LoadException();
                CheckDuplicates(p.Value);
            }
        }
        else if (e.ValueKind == JsonValueKind.Array)
            foreach (var item in e.EnumerateArray()) CheckDuplicates(item);
    }

    private static string Str(JsonElement v) => v.ValueKind switch
    {
        JsonValueKind.String => v.GetString()!,
        JsonValueKind.Null => "",
        _ => throw new LoadException(),
    };

    private static long Int(JsonElement v) => v.ValueKind switch
    {
        JsonValueKind.Number when v.TryGetInt64(out var n) => n,
        JsonValueKind.Null => 0,
        _ => throw new LoadException(),
    };

    private static bool Bool(JsonElement v) => v.ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False or JsonValueKind.Null => false,
        _ => throw new LoadException(),
    };

    private static List<string> Strings(JsonElement v)
    {
        if (v.ValueKind == JsonValueKind.Null) return [];
        if (v.ValueKind != JsonValueKind.Array) throw new LoadException();
        var list = new List<string>(v.GetArrayLength());
        foreach (var item in v.EnumerateArray()) list.Add(Str(item));
        return list;
    }

    public static byte[] ToBytes(AppSettings s, bool secrets) => Json.WriteBytes(w => Write(w, s, secrets));

    /// <summary>PocketBase's key order. Without <paramref name="secrets"/> the SMTP password and S3 secrets are left out, as PocketBase does.</summary>
    public static void Write(Utf8JsonWriter w, AppSettings s, bool secrets)
    {
        w.WriteStartObject();
        WriteStrings(w, "superuserIPs", s.SuperuserIPs);
        w.WriteStartObject("smtp");
        w.WriteBoolean("enabled", s.Smtp.Enabled);
        w.WriteNumber("port", s.Smtp.Port);
        w.WriteString("host", s.Smtp.Host);
        w.WriteString("username", s.Smtp.Username);
        if (secrets) w.WriteString("password", s.Smtp.Password);
        w.WriteString("authMethod", s.Smtp.AuthMethod);
        w.WriteBoolean("tls", s.Smtp.Tls);
        w.WriteString("localName", s.Smtp.LocalName);
        w.WriteEndObject();
        w.WriteStartObject("backups");
        w.WriteString("cron", s.Backups.Cron);
        w.WriteNumber("cronMaxKeep", s.Backups.CronMaxKeep);
        WriteS3(w, "s3", s.Backups.S3, secrets);
        w.WriteEndObject();
        WriteS3(w, "s3", s.S3, secrets);
        w.WriteStartObject("meta");
        w.WriteString("accentColor", s.Meta.AccentColor);
        w.WriteString("appName", s.Meta.AppName);
        w.WriteString("appURL", s.Meta.AppUrl);
        w.WriteString("senderName", s.Meta.SenderName);
        w.WriteString("senderAddress", s.Meta.SenderAddress);
        w.WriteBoolean("hideControls", s.Meta.HideControls);
        w.WriteEndObject();
        w.WriteStartObject("rateLimits");
        w.WriteStartArray("rules");
        foreach (var r in s.RateLimits.Rules)
        {
            w.WriteStartObject();
            w.WriteString("label", r.Label);
            w.WriteString("audience", r.Audience);
            w.WriteNumber("duration", r.Duration);
            w.WriteNumber("maxRequests", r.MaxRequests);
            w.WriteEndObject();
        }
        w.WriteEndArray();
        WriteStrings(w, "excludedIPs", s.RateLimits.ExcludedIPs);
        w.WriteBoolean("enabled", s.RateLimits.Enabled);
        w.WriteEndObject();
        w.WriteStartObject("trustedProxy");
        WriteStrings(w, "headers", s.TrustedProxy.Headers);
        w.WriteBoolean("useLeftmostIP", s.TrustedProxy.UseLeftmostIP);
        w.WriteEndObject();
        w.WriteStartObject("batch");
        w.WriteBoolean("enabled", s.Batch.Enabled);
        w.WriteNumber("maxRequests", s.Batch.MaxRequests);
        w.WriteNumber("timeout", s.Batch.Timeout);
        w.WriteNumber("maxBodySize", s.Batch.MaxBodySize);
        w.WriteEndObject();
        w.WriteStartObject("logs");
        w.WriteNumber("maxDataSize", s.Logs.MaxDataSize);
        w.WriteNumber("maxDays", s.Logs.MaxDays);
        w.WriteNumber("minLevel", s.Logs.MinLevel);
        w.WriteBoolean("logIP", s.Logs.LogIP);
        w.WriteBoolean("logAuthId", s.Logs.LogAuthId);
        w.WriteEndObject();
        w.WriteEndObject();
    }

    private static void WriteS3(Utf8JsonWriter w, string name, S3Settings s3, bool secrets)
    {
        w.WriteStartObject(name);
        w.WriteBoolean("enabled", s3.Enabled);
        w.WriteString("bucket", s3.Bucket);
        w.WriteString("region", s3.Region);
        w.WriteString("endpoint", s3.Endpoint);
        w.WriteString("accessKey", s3.AccessKey);
        if (secrets) w.WriteString("secret", s3.Secret);
        w.WriteBoolean("forcePathStyle", s3.ForcePathStyle);
        w.WriteEndObject();
    }

    private static void WriteStrings(Utf8JsonWriter w, string name, List<string> values)
    {
        w.WriteStartArray(name);
        foreach (var v in values) w.WriteStringValue(v);
        w.WriteEndArray();
    }
}

/// <summary>PocketBase's settings validation: same rules, codes, messages and nesting (probed from 0.43).</summary>
internal static partial class SettingsValidator
{
    private static readonly FieldError Required = ("validation_required", "Cannot be blank.");
    private static readonly FieldError NotUrl = ("validation_is_url", "Must be a valid URL.");
    private static readonly FieldError NotEmail = ("validation_is_email", "Must be a valid email address.");
    private static readonly FieldError NotHost = ("validation_is_host", "Must be a valid IP address or DNS name.");
    private static readonly FieldError NotIn = ("validation_in_invalid", "Must be a valid value.");
    private static readonly FieldError BadFormat = ("validation_match_invalid", "Must be in a valid format.");
    private static readonly FieldError BadIp = ("validation_invlaid_ip_or_subnet", "Invalid IP or CIDR subnet."); // sic: PocketBase's code

    private static FieldError Min(long threshold) =>
        FieldError.With("validation_min_greater_equal_than_required", $"Must be no less than {threshold}.", "threshold", threshold);

    private static FieldError Length(int min, int max) => min == max
        ? new("validation_length_invalid", $"The length must be exactly {min}.", [new("max", max), new("min", min)])
        : new("validation_length_out_of_range", $"The length must be between {min} and {max}.", [new("max", max), new("min", min)]);

    // "METHOD /path", "/path", "collection:action", "*:action" or a single word.
    [GeneratedRegex(@"^([0-9A-Za-z_]+ /[0-9A-Za-z_/-]*|/[0-9A-Za-z_/-]*|[0-9A-Za-z_]+:[0-9A-Za-z_]+|\*:[0-9A-Za-z_]+|[0-9A-Za-z_]+)\z")]
    private static partial Regex RuleLabel();

    public static ErrorTree Validate(AppSettings s)
    {
        var errors = new ErrorTree();
        Ips(errors, "superuserIPs", s.SuperuserIPs);
        Smtp(errors.Child("smtp"), s.Smtp);
        Backups(errors.Child("backups"), s.Backups);
        S3(errors.Child("s3"), s.S3);
        Meta(errors.Child("meta"), s.Meta);
        RateLimits(errors.Child("rateLimits"), s.RateLimits);
        Batch(errors.Child("batch"), s.Batch);
        Logs(errors.Child("logs"), s.Logs);
        return errors;
    }

    private static void Smtp(ErrorTree e, SmtpSettings x)
    {
        if (x.Enabled && x.Host.Length == 0) e.Add("host", Required);
        else if (x.Host.Length > 0 && !Validators.IsHost(x.Host)) e.Add("host", NotHost);
        if (x.Enabled && x.Port == 0) e.Add("port", Required);
        else if (x.Port < 0) e.Add("port", Min(0));
        if (x.AuthMethod is not ("" or "PLAIN" or "LOGIN")) e.Add("authMethod", NotIn);
        if (x.LocalName.Length > 0 && !Validators.IsHost(x.LocalName)) e.Add("localName", NotHost);
    }

    private static void S3(ErrorTree e, S3Settings x)
    {
        if (x.Endpoint.Length > 0 && !Validators.IsUrl(x.Endpoint)) e.Add("endpoint", NotUrl);
        if (!x.Enabled) return;
        if (x.Endpoint.Length == 0) e.Add("endpoint", Required);
        if (x.Bucket.Length == 0) e.Add("bucket", Required);
        if (x.Region.Length == 0) e.Add("region", Required);
        if (x.AccessKey.Length == 0) e.Add("accessKey", Required);
        if (x.Secret.Length == 0) e.Add("secret", Required);
    }

    private static void Backups(ErrorTree e, BackupsSettings x)
    {
        S3(e.Child("s3"), x.S3);
        if (x.Cron.Length > 0)
        {
            try { CronSchedule.Parse(x.Cron); }
            catch (FormatException ex) { e.Add("cron", ("validation_invalid_cron", Validators.Sentenize(ex.Message))); }
        }
        if (x.Cron.Length > 0 && x.CronMaxKeep == 0) e.Add("cronMaxKeep", Required);
        else if (x.CronMaxKeep != 0 && x.CronMaxKeep < 1) e.Add("cronMaxKeep", Min(1));
    }

    private static void Meta(ErrorTree e, MetaSettings x)
    {
        if (x.AppName.Length == 0) e.Add("appName", Required);
        else if (Validators.RuneLength(x.AppName) > 255) e.Add("appName", Length(1, 255));
        if (x.AppUrl.Length == 0) e.Add("appURL", Required);
        else if (!Validators.IsUrl(x.AppUrl)) e.Add("appURL", NotUrl);
        if (x.SenderName.Length == 0) e.Add("senderName", Required);
        else if (Validators.RuneLength(x.SenderName) > 255) e.Add("senderName", Length(1, 255));
        if (x.SenderAddress.Length == 0) e.Add("senderAddress", Required);
        else if (!Validators.IsEmail(x.SenderAddress)) e.Add("senderAddress", NotEmail);
        if (x.AccentColor.Length > 0 && Validators.RuneLength(x.AccentColor) != 7) e.Add("accentColor", Length(7, 7));
        else if (x.AccentColor.Length > 0 && !HexColor().IsMatch(x.AccentColor))
            e.Add("accentColor", ("validation_is_hex_color", "Must be a valid hexadecimal color code."));
    }

    // govalidator.IsHexcolor
    [GeneratedRegex("^#?([0-9a-fA-F]{3}|[0-9a-fA-F]{6})\\z")]
    private static partial Regex HexColor();

    private static void RateLimits(ErrorTree e, RateLimitsSettings x)
    {
        Ips(e, "excludedIPs", x.ExcludedIPs);
        if (x.Enabled && x.Rules.Count == 0) { e.Add("rules", Required); return; }
        var rules = e.Child("rules");
        for (var i = 0; i < x.Rules.Count; i++)
        {
            var r = x.Rules[i];
            var re = rules.Child(i.ToString(System.Globalization.CultureInfo.InvariantCulture));
            if (r.Label.Length == 0) re.Add("label", Required);
            else if (!RuleLabel().IsMatch(r.Label)) re.Add("label", BadFormat);
            if (r.MaxRequests == 0) re.Add("maxRequests", Required);
            else if (r.MaxRequests < 1) re.Add("maxRequests", Min(1));
            if (r.Duration == 0) re.Add("duration", Required);
            else if (r.Duration < 1) re.Add("duration", Min(1));
            if (r.Audience is not ("" or "@guest" or "@auth")) re.Add("audience", NotIn);
        }
        if (!rules.IsEmpty) return;
        // Two rules conflict when they share a label and their audiences are equal or one of them is "everyone" ("").
        for (var i = 1; i < x.Rules.Count; i++)
        {
            var r = x.Rules[i];
            for (var j = 0; j < i; j++)
            {
                var other = x.Rules[j];
                if (other.Label != r.Label || (other.Audience != r.Audience && other.Audience.Length > 0 && r.Audience.Length > 0)) continue;
                rules.Child(i.ToString(System.Globalization.CultureInfo.InvariantCulture)).Add("label", new FieldError(
                    "validation_conflicting_rate_limit_rule",
                    $"Rate limit rule configuration with label {r.Label} already exists or conflicts with another rule.",
                    [new("label", r.Label)]));
                return;
            }
        }
    }

    private static void Batch(ErrorTree e, BatchSettings x)
    {
        if (x.Enabled && x.MaxRequests == 0) e.Add("maxRequests", Required);
        else if (x.MaxRequests < 0) e.Add("maxRequests", Min(0));
        if (x.Enabled && x.Timeout == 0) e.Add("timeout", Required);
        else if (x.Timeout < 0) e.Add("timeout", Min(0));
        if (x.MaxBodySize < 0) e.Add("maxBodySize", Min(0));
    }

    private static void Logs(ErrorTree e, LogsSettings x)
    {
        // PocketBase caps these at JavaScript's largest safe integer.
        const long maxSafe = 9007199254740991;
        var tooBig = FieldError.With("validation_max_less_equal_than_required", $"Must be no greater than {maxSafe}.", "threshold", maxSafe);
        if (x.MaxDays < 0) e.Add("maxDays", Min(0));
        else if (x.MaxDays > maxSafe) e.Add("maxDays", tooBig);
        if (x.MaxDataSize < 0) e.Add("maxDataSize", Min(0));
        else if (x.MaxDataSize > maxSafe) e.Add("maxDataSize", tooBig);
        if (x.MinLevel > maxSafe) e.Add("minLevel", tooBig);
    }

    private static void Ips(ErrorTree e, string key, List<string> values)
    {
        for (var i = 0; i < values.Count; i++)
            if (values[i].Length == 0 || !Validators.IsIpOrSubnet(values[i]))
                e.Child(key).Add(i.ToString(System.Globalization.CultureInfo.InvariantCulture), values[i].Length == 0 ? Required : BadIp);
    }
}

/// <summary>
/// Holds the current settings, persisted as JSON in data.db's `_params` table (id "settings"), like PocketBase. Saves go
/// through the model layer (<see cref="SmrutiApp.SaveAsync(AppSettings)"/>), whose settings hooks reload them
/// (<see cref="SmrutiApp.ReloadSettingsAsync"/>).
/// </summary>
internal sealed class SettingsStore
{
    public const string SaveError = "An error occurred while saving the new settings.";

    private readonly Db _db;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private volatile AppSettings _current;

    public AppSettings Current => _current;

    // The name of the environment variable that holds the key (--encryptionEnv), or "".
    private readonly string _encryptionEnv;

    public SettingsStore(Db db, string encryptionEnv)
    {
        _db = db;
        _encryptionEnv = encryptionEnv;
        SystemTables.EnsureParams(db);
        _current = ReadStored() ?? AppSettings.Defaults();
    }

    private const string SelectStored = "SELECT value FROM `_params` WHERE id = 'settings'";

    /// <summary>The stored settings (keys missing from older saves keep their defaults), or null when none are stored.</summary>
    internal AppSettings? ReadStored()
    {
        using var lease = _db.Read();
        using var cmd = Db.Command(lease.Connection, null, SelectStored);
        return cmd.ExecuteScalar() is { } value ? Decode(value) : null;
    }

    /// <summary>
    /// Throws when the settings in another database file (a backup's, before it is restored) can't be read here: they are
    /// damaged, or encrypted with another key.
    /// </summary>
    internal void CheckReadable(string databasePath)
    {
        using var c = new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
        {
            DataSource = databasePath, Mode = Microsoft.Data.Sqlite.SqliteOpenMode.ReadOnly, Pooling = false,
        }.ToString());
        c.Open();
        using var exists = c.CreateCommand();
        exists.CommandText = "SELECT 1 FROM sqlite_schema WHERE type = 'table' AND name = '_params'";
        if (exists.ExecuteScalar() is null) return;
        using var cmd = c.CreateCommand();
        cmd.CommandText = SelectStored;
        if (cmd.ExecuteScalar() is { } value) Decode(value);
    }

    /// <summary>
    /// PocketBase's loadParam: the value as plain JSON (a BLOB, or TEXT as builds before 2026-12-22 stored it), and if it
    /// isn't, decrypted with the key. The errors are Go's.
    /// </summary>
    private AppSettings Decode(object value)
    {
        var stored = value switch
        {
            byte[] bytes => bytes,
            string text => System.Text.Encoding.UTF8.GetBytes(text),
            _ => [],
        };
        var settings = AppSettings.Defaults();
        settings.MarkAsNotNew();
        try
        {
            Load(settings, stored);
            return settings;
        }
        catch (Exception ex) when (ex is JsonException or SettingsJson.LoadException)
        {
            if (EncryptionKey(_encryptionEnv) is not { } key)
                throw new InvalidOperationException($"invalid settings db data or missing encryption key {Go.Quote(_encryptionEnv)}", ex);
            settings = AppSettings.Defaults();
            settings.MarkAsNotNew();
            Load(settings, SettingsCipher.Decrypt(System.Text.Encoding.UTF8.GetString(stored), key));
            return settings;
        }

        static void Load(AppSettings settings, byte[] json)
        {
            using var doc = Json.Parse(json);
            SettingsJson.Merge(settings, doc.RootElement);
        }
    }

    /// <summary>What the row holds: the JSON's bytes with the secrets, or their encrypted text when there is a key.</summary>
    internal static object StoredValue(AppSettings settings, string encryptionEnv)
    {
        var json = SettingsJson.ToBytes(settings, secrets: true);
        return EncryptionKey(encryptionEnv) is { } key ? SettingsCipher.Encrypt(json, key) : json;
    }

    /// <summary>The key in the environment variable <paramref name="name"/>, read each time as PocketBase does; null when there is none.</summary>
    internal static string? EncryptionKey(string name) =>
        name.Length > 0 && Environment.GetEnvironmentVariable(name) is { Length: > 0 } key ? key : null;

    /// <summary>Makes <paramref name="settings"/> the current settings (the end of PocketBase's ReloadSettings).</summary>
    internal void Use(AppSettings settings) => _current = settings;

    /// <summary>
    /// The model layer's final write (PocketBase's DBExport): the JSON with its secrets, encrypted when there is a key,
    /// created only for a new row.
    /// </summary>
    internal Task WriteRowAsync(AppSettings settings, bool insert)
    {
        var stored = StoredValue(settings, _encryptionEnv);
        var now = Ids.Now();
        return _db.WriteAsync((c, tx) =>
        {
            using var cmd = Db.Command(c, tx, insert
                ? "INSERT INTO `_params` (id, value, created, updated) VALUES ('settings', $v, $t, $t)"
                : "UPDATE `_params` SET value = $v, updated = $t WHERE id = 'settings'");
            cmd.Parameters.AddWithValue("$v", stored);
            cmd.Parameters.AddWithValue("$t", now);
            return cmd.ExecuteNonQuery();
        });
    }

    /// <summary>
    /// PocketBase's settingsSet: merges a PATCH body into a copy of the current settings and saves it with
    /// <paramref name="save"/> (the model layer checks it, and its hooks make it current). One save at a time.
    /// </summary>
    public async Task<AppSettings> UpdateAsync(JsonElement? patch, Func<AppSettings, Task> save)
    {
        await _lock.WaitAsync();
        try
        {
            var next = _current.Clone();
            if (patch is { } body) SettingsJson.Merge(next, body);
            try { await save(next); }
            catch (Exception ex) when (ex is not (OperationCanceledException or SettingsJson.LoadException))
            {
                throw ApiException.From(ex, SaveError) ?? new ApiException(400, SaveError);
            }
            return _current;
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>
    /// The client's IP as PocketBase's RealIP(): the last value of the first trusted proxy header that holds a valid IP
    /// (rightmost by default, leftmost with useLeftmostIP), else the connection's address.
    /// </summary>
    public string RealIp(HttpContext ctx, string? remoteIp = null)
    {
        var proxy = _current.TrustedProxy;
        foreach (var header in proxy.Headers)
        {
            var values = ctx.Request.Headers[header];
            if (values.Count == 0 || string.IsNullOrEmpty(values[^1])) continue;
            var ips = values[^1]!.Split(',');
            for (var k = 0; k < ips.Length; k++)
            {
                var candidate = ips[proxy.UseLeftmostIP ? k : ips.Length - 1 - k].Trim();
                if (Validators.TryParseAddr(candidate, out var ip, out var zone)) return Validators.Expanded(ip, zone);
            }
        }
        return remoteIp ?? RemoteIp(ctx);
    }

    public static string RemoteIp(HttpContext ctx) =>
        ctx.Connection.RemoteIpAddress is { } ip ? Validators.Expanded(ip) : "";

    /// <summary>PocketBase's superuserIPs: when the list is set, superuser requests from other addresses get 403.</summary>
    public void EnsureSuperuserIpAllowed(HttpContext ctx)
    {
        if (!SuperuserIpAllowed(ctx)) throw new ApiException(403, "You are not allowed to perform this request.");
    }

    /// <summary>True when settings.superuserIPs is empty or holds the request's real IP (protected files drop a superuser file token otherwise).</summary>
    public bool SuperuserIpAllowed(HttpContext ctx)
    {
        var allowed = _current.SuperuserIPs;
        if (allowed.Count == 0) return true;
        var real = RealIp(ctx);
        var zoneAt = real.IndexOf('%');
        return IPAddress.TryParse(zoneAt >= 0 ? real[..zoneAt] : real, out var ip) && allowed.Any(entry => Validators.IpMatches(ip, entry));
    }
}
