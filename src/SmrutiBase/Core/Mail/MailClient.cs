using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace SmrutiBase.Mail;

/// <summary>An e-mail address with an optional display name (Go's net/mail.Address).</summary>
public readonly record struct MailAddress(string Address, string Name = "")
{
    /// <summary>The RFC 5322 form, as Go's Address.String() writes it: <c>"Name" &lt;local@domain&gt;</c> or <c>&lt;local@domain&gt;</c>.</summary>
    public override string ToString() => MailSender.AddressString(Name, Address);
}

/// <summary>
/// An e-mail as PocketBase's mailer.Message has it. Attachments are read when the message is sent, from each stream's
/// current position; their type is detected from the content. Custom headers are Q-encoded; a Message-ID is added
/// when there is none.
/// </summary>
public sealed class MailMessage
{
    public MailAddress From { get; set; }
    public List<MailAddress> To { get; set; } = [];
    public List<MailAddress> Bcc { get; set; } = [];
    public List<MailAddress> Cc { get; set; } = [];
    public string Subject { get; set; } = "";
    public string Html { get; set; } = "";
    /// <summary>The plain-text part; made from <see cref="Html"/> when empty.</summary>
    public string Text { get; set; } = "";
    public Dictionary<string, string> Headers { get; set; } = new(StringComparer.Ordinal);
    /// <summary>File name to content.</summary>
    public Dictionary<string, Stream> Attachments { get; set; } = new(StringComparer.Ordinal);
    /// <summary>File name to content, shown inside the HTML (refer to one as <c>cid:name</c>).</summary>
    public Dictionary<string, Stream> InlineAttachments { get; set; } = new(StringComparer.Ordinal);
}

/// <summary>
/// The mail types as Go's json v2 writes them, for a script that hands one to <c>e.json</c>: mailer.Message with its
/// json tags, net/mail.Address with Go's field names (it has no tags), nil lists and maps as [] and {}, and an
/// attachment's reader as {} (or null when there is none); mailer.SMTPClient with Go's field names, mailer.Sendmail as {}.
/// </summary>
internal static class MailJson
{
    public static string Address(MailAddress a) =>
        "{\"Name\":" + Str(a.Name) + ",\"Address\":" + Str(a.Address) + "}";

    public static string List(List<MailAddress>? list) =>
        "[" + string.Join(',', (list ?? []).Select(Address)) + "]";

    public static string Message(MailMessage m)
    {
        var sb = new StringBuilder();
        sb.Append("{\"from\":").Append(Address(m.From));
        sb.Append(",\"to\":").Append(List(m.To)).Append(",\"bcc\":").Append(List(m.Bcc)).Append(",\"cc\":").Append(List(m.Cc));
        sb.Append(",\"subject\":").Append(Str(m.Subject)).Append(",\"html\":").Append(Str(m.Html)).Append(",\"text\":").Append(Str(m.Text));
        sb.Append(",\"headers\":").Append(Map(m.Headers, Str));
        sb.Append(",\"attachments\":").Append(Map(m.Attachments, Reader));
        sb.Append(",\"inlineAttachments\":").Append(Map(m.InlineAttachments, Reader));
        return sb.Append('}').ToString();
    }

    public static string Client(MailClient c) => c.Smtp is not { } s ? "{}" :
        "{\"TLS\":" + (s.Tls ? "true" : "false") + ",\"Port\":" + s.Port.ToString(CultureInfo.InvariantCulture) +
        ",\"Host\":" + Str(s.Host) + ",\"Username\":" + Str(s.Username) + ",\"Password\":" + Str(s.Password) +
        ",\"AuthMethod\":" + Str(s.AuthMethod) + ",\"LocalName\":" + Str(s.LocalName) + "}";

    private static string Str(string? s) => GoJsonWriter.TryMarshal(s ?? "") ?? "\"\"";

    private static string Reader(Stream? s) => s is null ? "null" : "{}";

    // Go's map order is random; sorted is one of its orders.
    private static string Map<T>(Dictionary<string, T>? map, Func<T, string> value) =>
        "{" + string.Join(',', (map ?? []).OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => Str(p.Key) + ":" + value(p.Value))) + "}";
}

/// <summary>mailer.SendEvent: a client is about to send a message.</summary>
internal sealed class MailSendEvent : HookEvent
{
    public required MailMessage Message { get; set; }
}

/// <summary>
/// A mail client (PocketBase's mailer.Mailer from <c>app.NewMailClient()</c>): SMTP with the settings of the moment it
/// was made when smtp.enabled, otherwise the system's sendmail. <see cref="SendAsync"/> fires
/// <see cref="SmrutiApp.OnMailerSend"/> first.
/// </summary>
public sealed class MailClient
{
    private readonly SmrutiApp _app;
    private readonly SmtpSettings? _smtp;

    internal MailClient(SmrutiApp app, SmtpSettings? smtp)
    {
        _app = app;
        _smtp = smtp;
    }

    /// <summary>
    /// Sends <paramref name="message"/> through the OnMailerSend hook; a handler may change it or not call e.Next().
    /// Throws <see cref="MailException"/> when the message can't be sent.
    /// </summary>
    public Task SendAsync(MailMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        return SendMessageOrNilAsync(message);
    }

    /// <summary>
    /// The settings an SMTP client sends with (its own copy, which a script may change, as PocketBase's SMTPClient
    /// fields), or null for a sendmail client.
    /// </summary>
    internal SmtpSettings? Smtp => _smtp;

    /// <summary>
    /// <see cref="SendAsync"/> as a script calls it, which may pass no message (Go's nil pointer): the OnMailerSend
    /// handlers run with none, and sending none panics, as Go's nil pointer dereference does.
    /// </summary>
    internal Task SendMessageOrNilAsync(MailMessage? message)
    {
        var e = new MailSendEvent { Message = message! };
        return _onSend is null ? AnnounceAsync(e, DeliverAsync) : _onSend.Trigger(e, DeliverAsync);
    }

    private Hook<MailSendEvent>? _onSend;

    /// <summary>mailer.SendInterceptor: this client's own hook, whose first handler fires the app's OnMailerSend.</summary>
    internal Hook<MailSendEvent> OnSend()
    {
        if (_onSend is not null) return _onSend;
        var hook = new Hook<MailSendEvent>();
        hook.Bind(new HookHandler<MailSendEvent> { Id = "__pbMailerOnSend__", Func = e => AnnounceAsync(e, x => x.Next()) });
        return _onSend = hook;
    }

    private Task AnnounceAsync(MailSendEvent e, Func<MailSendEvent, Task> next) =>
        _app.MailerSendHook.Trigger(new MailerEvent { App = _app, Mailer = this, Message = e.Message }, ae =>
        {
            e.Message = ae.Message;
            // In dev mode PocketBase prints every mail it sends (its __pbMailerOnSend__ handler).
            if (_app.IsDev()) PrintDevMail(ae.Message ?? throw NoMessage());
            return next(e);
        });

    private Task DeliverAsync(MailSendEvent e) => e.Message is null ? throw NoMessage()
        : _smtp is null ? MailSender.SendmailAsync(e.Message) : MailSender.SendSmtpAsync(_smtp, e.Message);

    private static GoPanicException NoMessage() => new("runtime error: invalid memory address or nil pointer dereference");

    // The print: Go's %v of the addresses ({Name Address}), the subject, the attachment names, then the text part, or the
    // HTML when there is none yet, each line indented by 8 spaces.
    private static void PrintDevMail(MailMessage m)
    {
        static string Address(MailAddress a) => "{" + a.Name + " " + a.Address + "}";
        static string Addresses(List<MailAddress> list) => "[" + string.Join(' ', list.Select(Address)) + "]";
        const string Indentation = "        ";
        var sb = new System.Text.StringBuilder();
        sb.Append(SmrutiApp.GoLogTime()).Append(" Mail sent\n");
        sb.Append("├─ From: ").Append(Address(m.From)).Append('\n');
        sb.Append("├─ To: ").Append(Addresses(m.To)).Append('\n');
        sb.Append("├─ Cc: ").Append(Addresses(m.Cc)).Append('\n');
        sb.Append("├─ Bcc: ").Append(Addresses(m.Bcc)).Append('\n');
        sb.Append("├─ Subject: ").Append(m.Subject).Append('\n');
        if (m.Attachments.Count > 0) sb.Append("├─ Attachments: [").Append(string.Join(' ', m.Attachments.Keys)).Append("]\n");
        if (m.InlineAttachments.Count > 0) sb.Append("├─ InlineAttachments: [").Append(string.Join(' ', m.InlineAttachments.Keys)).Append("]\n");
        var (label, body) = m.Text.Length > 0 ? ("Text", m.Text) : ("HTML", m.Html);
        sb.Append("└─ ").Append(label).Append(":\n").Append(Indentation).Append(string.Join("\n" + Indentation, body.Trim().Split('\n')));
        Console.Out.Write(GoColor.Paint("90", sb.Append('\n').ToString()));
    }
}

/// <summary>
/// PocketBase's mail clients (tools/mailer): SMTP through mailyak, or the system's sendmail. The message is built as
/// mailyak v3.6.2 builds it: multipart/mixed around multipart/alternative and the attachments, the text parts
/// quoted-printable, the attachments in base64 lines of 60 characters, the headers Q-encoded, a plain-text part made
/// from the HTML, and a Message-ID.
/// </summary>
internal static class MailSender
{
    /// <summary>SMTPClient.send and mailyak's smtpExchange.</summary>
    public static async Task SendSmtpAsync(SmtpSettings smtp, MailMessage m)
    {
        SmtpAuth? auth = null;
        if (smtp.Username.Length > 0 || smtp.Password.Length > 0)
            auth = smtp.AuthMethod == "LOGIN" ? new LoginAuth(smtp.Username, smtp.Password) : new PlainAuth(smtp.Username, smtp.Password, smtp.Host);

        var mime = await BuildMimeAsync(m);
        var localName = Trim(smtp.LocalName);
        var socket = smtp.Tls ? await SmtpTransport.DialTlsAsync(smtp.Host, smtp.Port) : await SmtpTransport.DialAsync(smtp.Host, smtp.Port);
        await using var c = await SmtpConnection.OpenAsync(socket, smtp.Host, smtp.Tls);
        try
        {
            if (localName.Length > 0) await c.HelloAsync(localName);
            if (!smtp.Tls && await c.ExtensionAsync("STARTTLS")) await c.StartTlsAsync();
            if (auth is not null) await c.AuthAsync(auth);
            await c.MailAsync(mime.From);
            foreach (var addr in mime.Recipients) await c.RcptAsync(addr);
            await c.DataAsync(mime.Data);
        }
        finally
        {
            try { await c.QuitAsync(); } catch (MailException) { }
        }
    }

    private static string Trim(string s) => s.Replace("\r\n", "").Replace("\n", "");

    // addressesToStrings: the RFC 5322 form when the address has a name, else the address alone.
    private static List<string> AddressStrings(List<MailAddress> list, bool withName) =>
        [.. list.Select(a => withName && a.Name.Length > 0 ? a.ToString() : a.Address)];

    // mailyak's To/Cc/Bcc setters: line breaks removed, empty entries dropped.
    private static List<string> Clean(List<string> list) => [.. list.Select(Trim).Where(a => a.Length > 0)];

    // mailyak's stripNames (net/mail.ParseAddress): the address part of "Name <address>"; anything it can't read as it is.
    private static string StripName(string entry, MailAddress source)
    {
        if (source.Name.Length == 0 || entry == source.Address) return entry;
        var at = source.Address.LastIndexOf('@');
        return at > 0 && at < source.Address.Length - 1 ? source.Address : entry;
    }

    internal sealed record Mime(byte[] Data, string From, List<string> Recipients);

    /// <summary>
    /// mailyak's buildMime with the setters PocketBase calls (FromName, From, Subject, HTML, Plain, To, Cc, Bcc, the
    /// attachments, the headers, and a Message-ID header when the message has none), plus the envelope sender and
    /// recipients (To, Cc, then Bcc). Go walks the headers and attachments in map order; here headers are sorted by
    /// name and attachments keep their order.
    /// </summary>
    internal static async Task<Mime> BuildMimeAsync(MailMessage m)
    {
        var fromName = m.From.Name.Length > 0 ? GoMime.QEncode("UTF-8", Trim(m.From.Name)) : "";
        var from = Trim(m.From.Address);
        var subject = GoMime.QEncode("UTF-8", Trim(m.Subject));
        var to = Clean(AddressStrings(m.To, true));
        var cc = Clean(AddressStrings(m.Cc, true));
        var recipients = new List<string>();
        foreach (var list in new[] { m.To, m.Cc, m.Bcc })
            foreach (var a in list)
                if (Trim(AddressStrings([a], true)[0]) is { Length: > 0 } entry) recipients.Add(StripName(entry, a));
        var plain = m.Text.Length > 0 ? m.Text : HtmlToText.Convert(m.Html);

        var headers = new SortedDictionary<string, List<string>>(StringComparer.Ordinal);
        var hasMessageId = false;
        foreach (var (k, v) in m.Headers)
        {
            if (!hasMessageId && k.Equals("Message-ID", StringComparison.OrdinalIgnoreCase)) hasMessageId = true;
            var key = Trim(k);
            if (!headers.TryGetValue(key, out var values)) headers[key] = values = [];
            values.Add(GoMime.QEncode("UTF-8", Trim(v)));
        }
        var fromParts = m.From.Address.Split('@');
        if (!hasMessageId && fromParts.Length == 2)
        {
            if (!headers.TryGetValue("Message-ID", out var ids)) headers["Message-ID"] = ids = [];
            ids.Add(GoMime.QEncode("UTF-8", $"<{Ids.NewSecret(15)}@{fromParts[1]}>"));
        }

        var attachments = new List<(string Name, byte[] Data, string Type, bool Inline)>();
        foreach (var (inline, source) in new[] { (false, m.Attachments), (true, m.InlineAttachments) })
            foreach (var (name, stream) in source)
            {
                using var buffer = new MemoryStream();
                await stream.CopyToAsync(buffer);
                var data = buffer.ToArray();
                attachments.Add((name, data, MimeTypes.MimeDetector.Detect(data).Mime, inline));
            }

        var o = new MemoryStream();
        void W(string s) => o.Write(Encoding.UTF8.GetBytes(s));

        W(fromName.Length == 0 ? $"From: {from}\r\n" : $"From: {fromName} <{from}>\r\n");
        W("MIME-Version: 1.0\r\n");
        W($"Date: {Rfc1123Z(DateTimeOffset.Now)}\r\n");
        W($"Subject: {subject}\r\n");
        if (to.Count > 0) W($"To: {string.Join(",", to)}\r\n");
        if (cc.Count > 0) W($"CC: {string.Join(",", cc)}\r\n");
        foreach (var (k, values) in headers)
            foreach (var v in values) W($"{k}: {v}\r\n");

        var html = Encoding.UTF8.GetBytes(m.Html);
        var text = Encoding.UTF8.GetBytes(plain);
        var hasBody = html.Length != 0 || text.Length != 0;
        if (!hasBody && attachments.Count == 0)
        {
            W("\r\n");
            return new(o.ToArray(), from, recipients);
        }
        var mb = Boundary();
        var ab = Boundary();
        var firstPart = true;
        W($"Content-Type: multipart/mixed;\r\n\tboundary=\"{mb}\"; charset=UTF-8\r\n\r\n");
        if (hasBody)
        {
            W($"--{mb}\r\nContent-Type: multipart/alternative;\r\n\tboundary=\"{ab}\"\r\n\r\n");
            firstPart = false;
            var first = true;
            foreach (var (type, data) in new[] { ("text/plain", text), ("text/html", html) })
            {
                if (data.Length == 0) continue;
                W(first ? $"--{ab}\r\n" : $"\r\n--{ab}\r\n");
                first = false;
                W($"Content-Transfer-Encoding: quoted-printable\r\nContent-Type: {type}; charset=UTF-8\r\n\r\n");
                o.Write(GoMime.QuotedPrintable(data));
            }
            W($"\r\n--{ab}--\r\n");
        }
        foreach (var a in attachments)
        {
            // multipart.Writer.CreatePart writes the headers sorted by name.
            var quoted = GoMime.Quote(a.Name);
            W(firstPart ? $"--{mb}\r\n" : $"\r\n--{mb}\r\n");
            firstPart = false;
            W($"Content-Disposition: {(a.Inline ? "inline" : "attachment")};\n\tfilename={quoted}; name={quoted}\r\n");
            W($"Content-ID: <{a.Name}>\r\n");
            W("Content-Transfer-Encoding: base64\r\n");
            W($"Content-Type: {a.Type};\n\tfilename={quoted}; name={quoted}\r\n\r\n");
            // mailyak's lineSplitter: a line break after every 60 characters of base64
            var b64 = Convert.ToBase64String(a.Data);
            for (var i = 0; i < b64.Length; i += 60)
            {
                var end = Math.Min(i + 60, b64.Length);
                W(b64[i..end]);
                if (end - i == 60) W("\r\n");
            }
        }
        W($"\r\n--{mb}--\r\n");
        return new(o.ToArray(), from, recipients);
    }

    /// <summary>mailyak's randomBoundary: 30 random bytes in hex.</summary>
    private static string Boundary()
    {
        Span<byte> b = stackalloc byte[30];
        Crypto.Fill(b);
        return Convert.ToHexStringLower(b);
    }

    /// <summary>Go's time.RFC1123Z layout, "Mon, 02 Jan 2006 15:04:05 -0700", in the server's local time.</summary>
    internal static string Rfc1123Z(DateTimeOffset t)
    {
        var offset = t.Offset;
        var sign = offset < TimeSpan.Zero ? '-' : '+';
        offset = offset.Duration();
        return t.ToString("ddd, dd MMM yyyy HH:mm:ss ", CultureInfo.InvariantCulture) + sign + offset.Hours.ToString("00", CultureInfo.InvariantCulture) + offset.Minutes.ToString("00", CultureInfo.InvariantCulture);
    }

    /// <summary>PocketBase's Sendmail client: headers in http.Header order, the HTML as the body, "sendmail -i -t".</summary>
    public static async Task SendmailAsync(MailMessage m)
    {
        var headers = new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            ["Subject"] = GoMime.QEncode("utf-8", m.Subject),
            ["From"] = m.From.ToString(),
            ["Content-Type"] = "text/html; charset=UTF-8",
            ["To"] = string.Join(",", AddressStrings(m.To, false)),
        };
        if (m.Cc.Count > 0) headers["Cc"] = string.Join(",", AddressStrings(m.Cc, false));
        if (m.Bcc.Count > 0) headers["Bcc"] = string.Join(",", AddressStrings(m.Bcc, false));
        var path = FindSendmail() ?? throw new MailException("failed to locate a sendmail executable path");
        var buffer = new MemoryStream();
        foreach (var (k, v) in headers)
            buffer.Write(Encoding.UTF8.GetBytes($"{k}: {v.Replace('\n', ' ').Replace('\r', ' ').Trim(' ', '\t', '\n', '\r')}\r\n"));
        buffer.Write("\r\n"u8);
        buffer.Write(Encoding.UTF8.GetBytes(m.Html.Length > 0 ? m.Html : m.Text));

        var psi = new ProcessStartInfo(path) { RedirectStandardInput = true, UseShellExecute = false };
        psi.ArgumentList.Add("-i");
        psi.ArgumentList.Add("-t");
        Process process;
        try { process = Process.Start(psi) ?? throw new MailException($"fork/exec {path}: failed to start"); }
        catch (System.ComponentModel.Win32Exception ex) { throw new MailException($"fork/exec {path}: {ex.Message}"); }
        using (process)
        {
            try
            {
                await process.StandardInput.BaseStream.WriteAsync(buffer.ToArray());
                process.StandardInput.Close();
            }
            catch (IOException) { } // the exit status says what went wrong
            await process.WaitForExitAsync();
            if (process.ExitCode != 0) throw new MailException($"exit status {process.ExitCode}");
        }
    }

    /// <summary>exec.LookPath for /usr/sbin/sendmail, /usr/bin/sendmail, then sendmail on the PATH.</summary>
    private static string? FindSendmail()
    {
        foreach (var option in new[] { "/usr/sbin/sendmail", "/usr/bin/sendmail" })
            if (IsExecutable(option)) return option;
        var exts = OperatingSystem.IsWindows()
            ? (Environment.GetEnvironmentVariable("PATHEXT") ?? ".com;.exe;.bat;.cmd").Split(';', StringSplitOptions.RemoveEmptyEntries)
            : [""];
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            if (!Path.IsPathRooted(dir)) continue; // Go refuses results relative to the current directory
            foreach (var ext in exts)
            {
                var candidate = Path.Combine(dir, "sendmail" + ext.ToLowerInvariant());
                if (IsExecutable(candidate)) return candidate;
            }
        }
        return null;
    }

    private static bool IsExecutable(string path)
    {
        if (!File.Exists(path)) return false;
        if (OperatingSystem.IsWindows()) return true;
        return (File.GetUnixFileMode(path) & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0;
    }

    /// <summary>net/mail's Address.String: "name" &lt;local@domain&gt;, encoded words for a name that isn't printable ASCII.</summary>
    internal static string AddressString(string name, string address)
    {
        var at = address.LastIndexOf('@');
        var (local, domain) = at < 0 ? (address, "") : (address[..at], address[(at + 1)..]);
        var quoteLocal = false;
        for (var i = 0; i < local.Length; i++)
        {
            var r = local[i];
            if (IsAtext(r)) continue;
            if (r == '.' && i > 0 && local[i - 1] != '.' && i < local.Length - 1) continue;
            quoteLocal = true;
            break;
        }
        if (quoteLocal) local = QuoteString(local);
        var s = "<" + local + "@" + domain + ">";
        if (name.Length == 0) return s;
        var allPrintable = name.All(r => (r is >= '!' and <= '~' || r is ' ' or '\t'));
        if (allPrintable) return QuoteString(name) + " " + s;
        if (name.AsSpan().IndexOfAny("\"#$%&'(),.:;<>@[]^`{|}~") >= 0) return BEncode(name) + " " + s;
        return GoMime.QEncode("utf-8", name) + " " + s;

        static bool IsVchar(char r) => r is >= '!' and <= '~' || r >= 0x80;
        static bool IsAtext(char r) => r is not ('.' or '(' or ')' or '<' or '>' or '[' or ']' or ':' or ';' or '@' or '\\' or ',' or '"') && IsVchar(r);
        static string QuoteString(string s)
        {
            var b = new StringBuilder("\"");
            foreach (var r in s)
            {
                if (IsVchar(r) && r is not ('\\' or '"') || r is ' ' or '\t') b.Append(r);
                else if (IsVchar(r)) b.Append('\\').Append(r);
            }
            return b.Append('"').ToString();
        }
    }

    /// <summary>mime.BEncoding.Encode("utf-8", s): base64 encoded words, split between characters past 63 encoded bytes.</summary>
    private static string BEncode(string s)
    {
        var bytes = Encoding.UTF8.GetBytes(s);
        var b = new StringBuilder("=?utf-8?b?");
        if ((bytes.Length + 2) / 3 * 4 <= 63) return b.Append(Convert.ToBase64String(bytes)).Append("?=").ToString();
        int currentLen = 0, last = 0, runeLen;
        for (var i = 0; i < bytes.Length; i += runeLen)
        {
            runeLen = System.Text.Rune.DecodeFromUtf8(bytes.AsSpan(i), out _, out var n) == System.Buffers.OperationStatus.Done ? n : 1;
            if (currentLen + runeLen <= 45) currentLen += runeLen;
            else
            {
                b.Append(Convert.ToBase64String(bytes, last, i - last)).Append("?= =?utf-8?b?");
                last = i;
                currentLen = runeLen;
            }
        }
        return b.Append(Convert.ToBase64String(bytes, last, bytes.Length - last)).Append("?=").ToString();
    }
}
