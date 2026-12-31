using System.Globalization;
using System.Text;
using SmrutiBase.Mail;

namespace SmrutiBase;

/// <summary>Sending an e-mail failed; the message says why (in Go's words, as PocketBase reports it).</summary>
public sealed class MailException : Exception
{
    internal MailException(string message) : base(message) { }
}

/// <summary>
/// The e-mails PocketBase sends from its auth flows (mails/record.go): each template's placeholders are filled in,
/// the body goes into PocketBase's HTML layout, and the message goes out from the sender in the meta settings to the
/// record's address. Each first runs its OnMailerRecord*Send hook, then OnMailerSend, then SMTP or sendmail
/// (<see cref="SmrutiApp.NewMailClient"/>).
/// </summary>
internal static class Mailer
{
    /// <summary>mails.SendRecordVerification: a link with a verification token.</summary>
    public static Task SendRecordVerificationAsync(AppState s, Rec record)
    {
        var token = Jwt.CreateVerification(record.Collection, record);
        return SendAsync(s, s.App.MailerRecordVerificationSendHook, record, Template(record, a => a.VerificationTemplate), Email(record),
            new() { ["{TOKEN}"] = token }, new() { ["token"] = token });
    }

    /// <summary>mails.SendRecordPasswordReset: a link with a password reset token.</summary>
    public static Task SendRecordPasswordResetAsync(AppState s, Rec record)
    {
        var token = Jwt.CreatePasswordReset(record.Collection, record);
        return SendAsync(s, s.App.MailerRecordPasswordResetSendHook, record, Template(record, a => a.ResetPasswordTemplate), Email(record),
            new() { ["{TOKEN}"] = token }, new() { ["token"] = token });
    }

    /// <summary>mails.SendRecordChangeEmail: a link with an email change token, sent to the new address.</summary>
    public static Task SendRecordChangeEmailAsync(AppState s, Rec record, string newEmail)
    {
        var token = Jwt.CreateEmailChange(record.Collection, record, newEmail);
        return SendAsync(s, s.App.MailerRecordEmailChangeSendHook, record, Template(record, a => a.ConfirmEmailChangeTemplate), newEmail,
            new() { ["{TOKEN}"] = token }, new() { ["token"] = token, ["newEmail"] = newEmail });
    }

    /// <summary>
    /// mails.SendRecordOTP: the one-time password for <paramref name="record"/>. Once sent, the OTP remembers the
    /// address it went to (its sentTo, the message's first recipient), unless it was already sent somewhere else; a
    /// failure to save that is only logged.
    /// </summary>
    public static Task SendRecordOtpAsync(AppState s, Rec record, string otpId, string password) =>
        SendAsync(s, s.App.MailerRecordOtpSendHook, record, Template(record, a => a.OtpTemplate), Email(record),
            new() { ["{OTP_ID}"] = otpId, ["{OTP}"] = password }, new() { ["otpId"] = otpId, ["password"] = password },
            async e =>
            {
                var to = e.Message.To.Count > 0 ? e.Message.To[0].Address : "";
                if (to.Length == 0) return;
                var state = e.App.State;
                var otp = state.Records.FindById(state.Collections.Get(AuthRecords.OtpsId), otpId);
                if (otp is null)
                {
                    state.Logs.AddApp(4, "Unable to find OTP to update its sentTo field (either it was already deleted or the id is nonexisting)",
                        ("error", "sql: no rows in result set"), ("otpId", otpId));
                    return;
                }
                if (otp.RawGet("sentTo") is string { Length: > 0 }) return; // was already sent to another target
                var updated = otp.Clone();
                updated.RawSet("sentTo", to);
                try { await e.App.SaveAsync(updated); }
                catch (Exception ex)
                {
                    state.Logs.AddApp(8, "Failed to update OTP sentTo field", ("error", ex.Message), ("otpId", otpId), ("to", to));
                }
            });

    /// <summary>mails.SendRecordAuthAlert: a sign-in from a new device (the info is HTML-escaped first).</summary>
    public static Task SendRecordAuthAlertAsync(AppState s, Rec record, string info)
    {
        info = HtmlEscape(info);
        return SendAsync(s, s.App.MailerRecordAuthAlertSendHook, record, Template(record, a => a.AuthAlertTemplate), Email(record),
            new() { ["{ALERT_INFO}"] = info }, new() { ["info"] = info });
    }

    /// <summary>
    /// PocketBase's mail client Send: the message goes through <see cref="SmrutiApp.OnMailerSend"/>, then out through
    /// SMTP (when smtp.enabled) or sendmail, with the settings of that moment.
    /// </summary>
    internal static Task SendMessageAsync(SmrutiApp app, MailMessage message) => app.NewMailClient().SendAsync(message);

    private static string Email(Rec record) => record.RawGet("email") as string ?? "";

    // The collection's template; a collection that isn't an auth collection has empty ones (a JS hook can send the OTP
    // and alert emails for any record, and PocketBase then sends an empty email).
    private static EmailTemplate Template(Rec record, Func<AuthOptions, EmailTemplate> pick) =>
        record.Collection.IsAuth ? pick(record.Collection.Auth) : new EmailTemplate();

    private static Task SendAsync(AppState s, Hook<MailerRecordEvent> hook, Rec record, EmailTemplate template, string to,
        Dictionary<string, string> placeholders, Dictionary<string, object?> meta, Func<MailerRecordEvent, Task>? afterSend = null)
    {
        var client = s.App.NewMailClient();
        var (subject, body) = Resolve(s, record, template, placeholders);
        var settings = s.Settings.Current;
        var message = new MailMessage
        {
            From = new(settings.Meta.SenderAddress, settings.Meta.SenderName),
            To = [new(to)],
            Subject = subject,
            Html = body,
        };
        return hook.Trigger(new MailerRecordEvent { App = s.App, Mailer = client, Message = message, Record = record, Meta = meta }, async e =>
        {
            await e.Mailer.SendAsync(e.Message);
            if (afterSend is not null) await afterSend(e);
        });
    }

    /// <summary>
    /// resolveEmailTemplate: {APP_NAME}, {APP_URL} and a {RECORD:field} for each visible field (HTML-escaped unless
    /// the field is a date, autodate, bool or number) join the given placeholders; then the body goes into the layout.
    /// </summary>
    internal static (string Subject, string Body) Resolve(AppState s, Rec record, EmailTemplate template, Dictionary<string, string> placeholders)
    {
        var meta = s.Settings.Current.Meta;
        placeholders.TryAdd("{APP_NAME}", meta.AppName);
        placeholders.TryAdd("{APP_URL}", meta.AppUrl);
        foreach (var field in record.Collection.Fields)
        {
            if (field.Hidden) continue;
            var val = GetString(field, record.RawGet(field.Name));
            if (field.Type is not ("autodate" or "date" or "bool" or "number")) val = HtmlEscape(val);
            placeholders.TryAdd("{RECORD:" + field.Name + "}", val);
        }
        return (Fill(template.Subject, placeholders), MailLayout.Html.Replace("{CONTENT}", Fill(template.Body, placeholders), StringComparison.Ordinal));
    }

    /// <summary>
    /// EmailTemplate.Resolve, in one pass: a value that looks like a placeholder itself, such as a user's name
    /// "{RECORD:email}", stays as it is (B94). PocketBase replaces one placeholder after the other in the random order of
    /// a Go map, so there it depends on chance.
    /// </summary>
    internal static string Fill(string text, IReadOnlyDictionary<string, string> placeholders)
    {
        var filled = new StringBuilder(text.Length);
        var from = 0;
        for (var at = text.IndexOf('{'); at >= 0; at = text.IndexOf('{', at))
        {
            var end = text.IndexOf('}', at);
            if (end < 0) break;
            if (!placeholders.TryGetValue(text[at..(end + 1)], out var value)) { at++; continue; }
            filled.Append(text, from, at - from).Append(value);
            from = at = end + 1;
        }
        return filled.Append(text, from, text.Length - from).ToString();
    }

    /// <summary>Record.GetString: spf13/cast's ToString of the field's value (a list of values gives "").</summary>
    private static string GetString(Field f, object? v)
    {
        switch (f.Type)
        {
            case "number":
                return v switch
                {
                    long l => l.ToString(CultureInfo.InvariantCulture),
                    double d => GoFloat.F(d),
                    null => "0",
                    _ => GoFloat.F(Convert.ToDouble(v, CultureInfo.InvariantCulture)),
                };
            case "bool":
                return v is long b && b != 0 || v is true ? "true" : "false";
            case "password":
                return "";
            case "geoPoint":
                return v is string gp && gp.Length > 0 ? gp : GeoPoint.ZeroText;
            case "json":
                return v is string { Length: > 0 } js ? js : "null";
        }
        if (f.IsMulti) return "";
        return v as string ?? Convert.ToString(v, CultureInfo.InvariantCulture) ?? "";
    }

    /// <summary>
    /// PocketBase's sendSystemAlertToAllSuperusers (used by the backup cron job): the alert to every superuser, one
    /// e-mail each, through <see cref="SmrutiApp.OnMailerSend"/>. The errors of the failed ones are joined, one per line.
    /// </summary>
    internal static async Task SendSystemAlertToAllSuperusersAsync(AppState s, string subject, string details)
    {
        var superusers = s.Collections.Get(Collection.SuperusersId);
        List<string> errors = [];
        foreach (var superuser in s.Records.Query(superusers, new SqlQuery(), int.MaxValue, 0))
        {
            try { await SendSystemAlertAsync(s, superuser, subject, details); }
            catch (Exception ex) when (ex is not OperationCanceledException) { errors.Add(ex.Message); }
        }
        if (errors.Count > 0) throw new InvalidOperationException(string.Join("\n", errors));
    }

    /// <summary>PocketBase's sendSystemAlert: its HTML template with the app name and the details, the subject HTML-escaped.</summary>
    private static Task SendSystemAlertAsync(AppState s, Rec superuser, string subject, string details)
    {
        if (!superuser.Collection.IsSuperusers) throw new InvalidOperationException("system alerts can be sent only to superusers");
        if (subject.Length == 0 || details.Length == 0) throw new InvalidOperationException("system alerts subject and details are required");
        var meta = s.Settings.Current.Meta;
        // The template's two actions, filled in order (a value can't be mistaken for an action).
        const string Html = SystemAlertLayout.Html;
        var app = Html.IndexOf("{{.AppName}}", StringComparison.Ordinal);
        var detailsAt = Html.IndexOf("{{.AlertDetails}}", StringComparison.Ordinal);
        var html = Html[..app] + HtmlTemplateEscape(meta.AppName) + Html[(app + "{{.AppName}}".Length)..detailsAt] +
            HtmlTemplateEscape(details) + Html[(detailsAt + "{{.AlertDetails}}".Length)..];
        return SendMessageAsync(s.App, new MailMessage
        {
            From = new(meta.SenderAddress, meta.SenderName),
            To = [new(Email(superuser))],
            Subject = "[" + meta.AppName + " system alert] " + HtmlEscape(subject),
            Html = html,
        });
    }

    /// <summary>
    /// Go's html/template escaping of a string in HTML text (its htmlEscaper): NUL becomes U+FFFD, and " &amp; ' + &lt; &gt;
    /// become &amp;#34; &amp;amp; &amp;#39; &amp;#43; &amp;lt; &amp;gt;.
    /// </summary>
    internal static string HtmlTemplateEscape(string s)
    {
        if (s.AsSpan().IndexOfAny("\0\"&'+<>") < 0) return s;
        var b = new StringBuilder(s.Length + 16);
        foreach (var c in s)
        {
            b.Append(c switch
            {
                '\0' => "�",
                '"' => "&#34;",
                '&' => "&amp;",
                '\'' => "&#39;",
                '+' => "&#43;",
                '<' => "&lt;",
                '>' => "&gt;",
                _ => null,
            } ?? c.ToString());
        }
        return b.ToString();
    }

    /// <summary>Go's html.EscapeString: &lt; &gt; &amp; ' and ".</summary>
    internal static string HtmlEscape(string s)
    {
        if (s.AsSpan().IndexOfAny("<>&'\"") < 0) return s;
        var b = new StringBuilder(s.Length + 16);
        foreach (var c in s)
        {
            b.Append(c switch
            {
                '<' => "&lt;",
                '>' => "&gt;",
                '&' => "&amp;",
                '\'' => "&#39;",
                '"' => "&#34;",
                _ => null,
            } ?? c.ToString());
        }
        return b.ToString();
    }

    /// <summary>
    /// The record PocketBase's test email uses (forms.TestEmailSend): each visible field set to "__pb_test_name__"
    /// and normalised as the field would store it, a new tokenKey, and the given address.
    /// </summary>
    internal static Rec TestRecord(Collection c, string email)
    {
        var rec = new Rec(c, new object?[c.Columns.Length]);
        foreach (var f in c.Fields)
        {
            if (f.Hidden) continue;
            var raw = "__pb_test_" + f.Name + "__";
            rec.RawSet(f.Name, f.Type switch
            {
                "number" => 0L,
                "bool" => 0L,
                "date" or "autodate" => "",
                "json" => "\"" + raw + "\"",
                "geoPoint" => GeoPoint.ZeroText,
                _ when f.IsMulti => "[\"" + raw + "\"]",
                _ => raw,
            });
        }
        rec.RawSet("tokenKey", Ids.NewSecret());
        rec.RawSet("email", email);
        return rec;
    }
}
