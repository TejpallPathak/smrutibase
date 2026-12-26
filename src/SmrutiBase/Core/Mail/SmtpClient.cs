using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;

namespace SmrutiBase.Mail;

/// <summary>
/// A port of Go's net/smtp client (with net/textproto underneath) as mailyak drives it for PocketBase:
/// the 220 greeting, EHLO falling back to HELO, STARTTLS when offered, AUTH PLAIN or LOGIN (only over TLS or to
/// localhost), MAIL with BODY=8BITMIME and SMTPUTF8 when offered, RCPT, DATA with dot-stuffing, QUIT. Errors carry
/// Go's texts: a refused reply reads like textproto.Error ("535 \"5.7.8 ...\"").
/// </summary>
internal sealed class SmtpConnection : IAsyncDisposable
{
    private Stream _stream;
    private LineReader _reader;
    private readonly string _serverName;
    private readonly string _route;
    private bool _tls;
    private Dictionary<string, string>? _ext;
    private string[] _auth = [];
    private string _localName = "localhost";
    private bool _didHello;
    private MailException? _helloError;
    private bool _closed;

    private SmtpConnection(SmtpSocket socket, string serverName, bool tls)
    {
        _stream = socket.Stream;
        _route = socket.Route;
        _reader = new LineReader(_stream);
        _serverName = serverName;
        _tls = tls;
    }

    /// <summary>smtp.NewClient: reads the server's 220 greeting.</summary>
    public static async Task<SmtpConnection> OpenAsync(SmtpSocket socket, string serverName, bool tls)
    {
        var c = new SmtpConnection(socket, serverName, tls);
        try { await c.ReadResponseAsync(220); }
        catch
        {
            await c.CloseAsync();
            throw;
        }
        return c;
    }

    public async ValueTask DisposeAsync() => await CloseAsync();

    private async Task CloseAsync()
    {
        if (_closed) return;
        _closed = true;
        await _stream.DisposeAsync();
    }

    private async Task HelloAsync()
    {
        if (_didHello) { if (_helloError is not null) throw _helloError; return; }
        _didHello = true;
        try { await EhloAsync(); }
        catch (MailException)
        {
            try { await HeloAsync(); }
            catch (MailException ex) { _helloError = ex; throw; }
        }
    }

    /// <summary>Client.Hello: the name sent with EHLO/HELO.</summary>
    public Task HelloAsync(string localName)
    {
        ValidateLine(localName);
        if (_didHello) throw new MailException("smtp: Hello called after other methods");
        _localName = localName;
        return HelloAsync();
    }

    private async Task<(int Code, string Message)> CmdAsync(int expectCode, string line)
    {
        await WriteLineAsync(line);
        return await ReadResponseAsync(expectCode);
    }

    private async Task HeloAsync()
    {
        _ext = null;
        await CmdAsync(250, "HELO " + _localName);
    }

    private async Task EhloAsync()
    {
        var (_, msg) = await CmdAsync(250, "EHLO " + _localName);
        var ext = new Dictionary<string, string>();
        var list = msg.Split('\n');
        if (list.Length > 1)
        {
            foreach (var line in list.AsSpan(1))
            {
                // in any letter case (RFC 5321, 2.4). Go knows only capitals, and then sends without STARTTLS.
                var space = line.IndexOf(' ');
                var k = space < 0 ? line : line[..space];
                ext[k.ToUpperInvariant()] = space < 0 ? "" : line[(space + 1)..];
            }
        }
        if (ext.TryGetValue("AUTH", out var mechs)) _auth = mechs.Split(' ');
        _ext = ext;
    }

    /// <summary>Client.Extension: whether the server offers an extension (false when the hello failed).</summary>
    public async Task<bool> ExtensionAsync(string name)
    {
        try { await HelloAsync(); }
        catch (MailException) { return false; }
        return _ext is not null && _ext.ContainsKey(name.ToUpperInvariant());
    }

    /// <summary>Client.StartTLS: STARTTLS, the handshake, then EHLO again.</summary>
    public async Task StartTlsAsync()
    {
        await HelloAsync();
        await CmdAsync(220, "STARTTLS");
        var ssl = await SmtpTransport.HandshakeAsync(new(_stream, _route), _serverName);
        _stream = ssl.Stream;
        _reader = new LineReader(_stream);
        _tls = true;
        await EhloAsync();
    }

    /// <summary>Client.Auth: AUTH with the mechanism's first response, then its answers to each 334 challenge.</summary>
    public async Task AuthAsync(SmtpAuth a)
    {
        await HelloAsync();
        string mech;
        byte[]? resp;
        try { (mech, resp) = a.Start(_serverName, _tls); }
        catch (MailException)
        {
            await QuitAsync();
            throw;
        }
        var (code, msg64) = await CmdAsync(0, $"AUTH {mech} {Convert.ToBase64String(resp ?? [])}".Trim());
        while (true)
        {
            MailException? err = null;
            byte[] msg = [];
            switch (code)
            {
                case 334:
                    try { msg = GoBase64.Std.Decode(msg64); }
                    catch (GoBase64Exception ex) { err = new MailException(ex.Message); }
                    break;
                case 235:
                    msg = Encoding.UTF8.GetBytes(msg64);
                    break;
                default:
                    err = new MailException(ProtocolText(code, msg64));
                    break;
            }
            if (err is null)
            {
                try { resp = a.Next(msg, code == 334); }
                catch (MailException ex) { err = ex; }
            }
            if (err is not null)
            {
                try { await CmdAsync(501, "*"); } catch (MailException) { }
                try { await QuitAsync(); } catch (MailException) { }
                throw err;
            }
            if (resp is null) return;
            (code, msg64) = await CmdAsync(0, Convert.ToBase64String(resp));
        }
    }

    /// <summary>Client.Mail: MAIL FROM, with BODY=8BITMIME and SMTPUTF8 when the server offers them.</summary>
    public async Task MailAsync(string from)
    {
        ValidateLine(from);
        await HelloAsync();
        var cmd = $"MAIL FROM:<{from}>";
        if (_ext is not null)
        {
            if (_ext.ContainsKey("8BITMIME")) cmd += " BODY=8BITMIME";
            if (_ext.ContainsKey("SMTPUTF8")) cmd += " SMTPUTF8";
        }
        await CmdAsync(250, cmd);
    }

    /// <summary>Client.Rcpt: any 25x reply accepts the recipient.</summary>
    public async Task RcptAsync(string to)
    {
        ValidateLine(to);
        await CmdAsync(25, $"RCPT TO:<{to}>");
    }

    /// <summary>Client.Data, writing the whole message through textproto's DotWriter and reading the final 250.</summary>
    public async Task DataAsync(byte[] message)
    {
        await CmdAsync(354, "DATA");
        await WriteAsync(DotEncode(message));
        await ReadResponseAsync(250);
    }

    /// <summary>Client.Quit: QUIT (expects 221), then the connection is closed. Does nothing once closed.</summary>
    public async Task QuitAsync()
    {
        if (_closed) return;
        try { await HelloAsync(); } catch (MailException) { } // ignored; we're quitting anyhow
        await CmdAsync(221, "QUIT");
        await CloseAsync();
    }

    /// <summary>textproto's dotWriter: bare LF becomes CRLF, a leading "." is doubled, and ".\r\n" ends the data.</summary>
    internal static byte[] DotEncode(ReadOnlySpan<byte> data)
    {
        var o = new MemoryStream(data.Length + data.Length / 32 + 8);
        const int begin = 0, beginLine = 1, cr = 2, body = 3;
        var state = begin;
        foreach (var c in data)
        {
            switch (state)
            {
                case begin or beginLine or body:
                    if (state != body)
                    {
                        state = body;
                        if (c == '.') o.WriteByte((byte)'.');
                    }
                    if (c == '\r') state = cr;
                    if (c == '\n')
                    {
                        o.WriteByte((byte)'\r');
                        state = beginLine;
                    }
                    break;
                case cr:
                    state = body;
                    if (c == '\n') state = beginLine;
                    break;
            }
            o.WriteByte(c);
        }
        switch (state)
        {
            case beginLine: break;
            case cr: o.WriteByte((byte)'\n'); break;
            default: o.Write("\r\n"u8); break;
        }
        o.Write(".\r\n"u8);
        return o.ToArray();
    }

    private static void ValidateLine(string line)
    {
        if (line.AsSpan().IndexOfAny('\n', '\r') >= 0) throw new MailException("smtp: A line must not contain CR or LF");
    }

    private async Task WriteLineAsync(string line)
    {
        if (_closed) throw new MailException("use of closed network connection");
        await WriteAsync(Encoding.UTF8.GetBytes(line + "\r\n"));
    }

    private async Task WriteAsync(byte[] data)
    {
        try
        {
            await _stream.WriteAsync(data);
            await _stream.FlushAsync();
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or AuthenticationException)
        {
            throw new MailException(SmtpTransport.GoIoError(ex, "write", _route, _tls));
        }
    }

    /// <summary>textproto.Reader.ReadResponse: one reply, joining multi-line replies with "\n", checked against the expected code.</summary>
    private async Task<(int Code, string Message)> ReadResponseAsync(int expectCode)
    {
        var first = await ReadLineAsync();
        var (code, continued, message, error) = ParseCodeLine(first, expectCode);
        var multi = continued;
        var b = new StringBuilder(message);
        while (continued)
        {
            var line = await ReadLineAsync();
            var (code2, more, moreMessage, err2) = ParseCodeLine(line, 0);
            continued = more;
            b.Append('\n');
            if (err2 is not null || code2 != code)
            {
                b.Append(line.TrimEnd('\r', '\n'));
                continued = true;
                continue;
            }
            b.Append(moreMessage);
        }
        message = b.ToString();
        if (error is not null && multi && message.Length > 0) error = ProtocolText(code, message);
        if (error is not null) throw new MailException(error);
        return (code, message);
    }

    private static (int Code, bool Continued, string Message, string? Error) ParseCodeLine(string line, int expectCode)
    {
        if (line.Length < 4 || line[3] != ' ' && line[3] != '-') return (0, false, "", "short response: " + GoMime.Quote(line));
        var continued = line[3] == '-';
        if (!int.TryParse(line.AsSpan(0, 3), System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out var code) || code < 100)
            return (code, continued, "", "invalid response code: " + GoMime.Quote(line));
        var message = line[4..];
        string? error = null;
        if (expectCode is >= 1 and < 10 && code / 100 != expectCode
            || expectCode is >= 10 and < 100 && code / 10 != expectCode
            || expectCode is >= 100 and < 1000 && code != expectCode)
            error = ProtocolText(code, message);
        return (code, continued, message, error);
    }

    /// <summary>textproto.Error.Error(): fmt.Sprintf("%03d %q", code, msg).</summary>
    private static string ProtocolText(int code, string msg) => $"{code:000} {GoMime.Quote(msg)}";

    private async Task<string> ReadLineAsync()
    {
        try { return await _reader.ReadLineAsync(); }
        catch (EndOfStreamException) { throw new MailException("EOF"); }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or AuthenticationException)
        {
            throw new MailException(SmtpTransport.GoIoError(ex, "read", _route, _tls));
        }
    }

    /// <summary>bufio.Reader.ReadLine over the connection: a line without its "\n" or "\r\n".</summary>
    private sealed class LineReader(Stream stream)
    {
        private readonly byte[] _buffer = new byte[4096];
        private int _start, _end;

        public async Task<string> ReadLineAsync()
        {
            var line = new MemoryStream();
            while (true)
            {
                var nl = Array.IndexOf(_buffer, (byte)'\n', _start, _end - _start);
                if (nl >= 0)
                {
                    line.Write(_buffer, _start, nl - _start);
                    _start = nl + 1;
                    var bytes = line.ToArray();
                    var length = bytes.Length > 0 && bytes[^1] == '\r' ? bytes.Length - 1 : bytes.Length;
                    return Encoding.UTF8.GetString(bytes, 0, length);
                }
                line.Write(_buffer, _start, _end - _start);
                _start = _end = 0;
                var n = await stream.ReadAsync(_buffer);
                if (n == 0)
                {
                    if (line.Length > 0) return Encoding.UTF8.GetString(line.ToArray());
                    throw new EndOfStreamException();
                }
                _end = n;
            }
        }
    }
}

/// <summary>An smtp.Auth mechanism: PocketBase uses Go's PlainAuth or its own LOGIN.</summary>
internal abstract class SmtpAuth
{
    public abstract (string Mech, byte[]? Resp) Start(string serverName, bool tls);
    public abstract byte[]? Next(byte[] fromServer, bool more);

    protected static bool IsLocalhost(string name) => name is "localhost" or "127.0.0.1" or "::1";
}

/// <summary>smtp.PlainAuth("", username, password, host).</summary>
internal sealed class PlainAuth(string username, string password, string host) : SmtpAuth
{
    public override (string, byte[]?) Start(string serverName, bool tls)
    {
        if (!tls && !IsLocalhost(serverName)) throw new MailException("unencrypted connection");
        if (serverName != host) throw new MailException("wrong host name");
        return ("PLAIN", Encoding.UTF8.GetBytes("\0" + username + "\0" + password));
    }

    public override byte[]? Next(byte[] fromServer, bool more) =>
        more ? throw new MailException("unexpected server challenge") : null;
}

/// <summary>PocketBase's smtpLoginAuth: AUTH LOGIN, answering the "Username:" and "Password:" challenges.</summary>
internal sealed class LoginAuth(string username, string password) : SmtpAuth
{
    public override (string, byte[]?) Start(string serverName, bool tls)
    {
        if (!tls && !IsLocalhost(serverName)) throw new MailException("unencrypted connection");
        return ("LOGIN", null);
    }

    public override byte[]? Next(byte[] fromServer, bool more)
    {
        if (!more) return null;
        return Encoding.UTF8.GetString(fromServer).ToLowerInvariant() switch
        {
            "username:" => Encoding.UTF8.GetBytes(username),
            "password:" => Encoding.UTF8.GetBytes(password),
            _ => null,
        };
    }
}

/// <summary>A connection to a mail server and its two addresses, which Go names in an error ("127.0.0.1:1->127.0.0.1:2").</summary>
internal sealed record SmtpSocket(Stream Stream, string Route);

/// <summary>Opening the connection (net.Dial or tls.Dial) and the TLS handshake, with Go's error texts for the common failures.</summary>
internal static class SmtpTransport
{
    /// <summary>net.JoinHostPort: an IPv6 host gets brackets.</summary>
    public static string JoinHostPort(string host, long port) => (host.Contains(':') ? "[" + host + "]" : host) + ":" + port;

    /// <summary>net.Dial("tcp", host:port): the first address that answers; Go's text for the first failure.</summary>
    public static async Task<SmtpSocket> DialAsync(string host, long port)
    {
        var hostPort = JoinHostPort(host, port);
        if (port is < 0 or > 65535) throw new MailException($"dial tcp: address {port}: invalid port");
        IPAddress[] addresses;
        if (IPAddress.TryParse(host, out var ip)) addresses = [ip];
        else
        {
            try { addresses = await Dns.GetHostAddressesAsync(host.Length == 0 ? "localhost" : host); }
            catch (SocketException) { addresses = []; }
            if (addresses.Length == 0) throw new MailException("dial tcp: " + GoHttp.GoDnsError.NotFound(host).Message);
        }
        MailException? first = null;
        foreach (var address in addresses)
        {
            var target = GoHttp.GoTcpAddr.DialTarget(new IPEndPoint(address, (int)port));
            var socket = new Socket(target.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(target);
                return new(new NetworkStream(socket, ownsSocket: true), $"{Address(socket.LocalEndPoint)}->{Address(socket.RemoteEndPoint)}");
            }
            catch (SocketException ex)
            {
                socket.Dispose();
                first ??= new MailException($"dial tcp {new IPEndPoint(address, (int)port)}: {ConnectError(ex)}");
            }
        }
        throw first ?? new MailException($"dial tcp {hostPort}: connection failed");
    }

    private static string Address(EndPoint? point) => GoHttp.GoTcpAddr.From((IPEndPoint)point!).ToString();

    private static string ConnectError(SocketException ex) => ex.SocketErrorCode switch
    {
        SocketError.ConnectionRefused => OperatingSystem.IsWindows()
            ? "connectex: No connection could be made because the target machine actively refused it."
            : "connect: connection refused",
        SocketError.TimedOut => OperatingSystem.IsWindows()
            ? "connectex: A connection attempt failed because the connected party did not properly respond after a period of time, or established connection failed because connected host has failed to respond."
            : "connect: connection timed out",
        SocketError.NetworkUnreachable => OperatingSystem.IsWindows()
            ? "connectex: A socket operation was attempted to an unreachable network."
            : "connect: network is unreachable",
        SocketError.HostUnreachable => OperatingSystem.IsWindows()
            ? "connectex: A socket operation was attempted to an unreachable host."
            : "connect: no route to host",
        _ => (OperatingSystem.IsWindows() ? "connectex: " : "connect: ") + ex.Message,
    };

    /// <summary>
    /// The client side of a TLS handshake for <paramref name="serverName"/>, checking the certificate as Go's
    /// crypto/tls does by default. On Linux this needs OpenSSL 3; without it the send fails with a clear error (D9).
    /// </summary>
    public static async Task<SmtpSocket> HandshakeAsync(SmtpSocket socket, string serverName)
    {
        if (S3.S3Client.TlsProblem.Value is { } problem) throw new MailException(problem);
        string? refused = null;
        var head = new RecordHeaderStream(socket.Stream);
        var ssl = new SslStream(head, leaveInnerStreamOpen: false, (_, certificate, chain, e) =>
        {
            if (e != SslPolicyErrors.None) refused = GoHttp.GoTls.CertificateError(certificate, chain, e, serverName);
            return e == SslPolicyErrors.None;
        });
        try
        {
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = serverName });
            return socket with { Stream = ssl };
        }
        catch (Exception ex) when (ex is AuthenticationException or IOException)
        {
            await ssl.DisposeAsync();
            if (head.GoHeaderError() is { } headerError) throw new MailException("tls: " + headerError);
            if (refused is not null) throw new MailException("tls: failed to verify certificate: " + refused);
            if (head.AlertError() is { } alert) throw new MailException("remote error: " + alert);
            for (var e = (Exception?)ex; e is not null; e = e.InnerException)
                if (e is SocketException) throw new MailException(GoIoError(e, "read", socket.Route, tls: true));
            // the server went away before its first record was whole
            if (head.Kept < 5) throw new MailException(head.Kept == 0 ? "EOF" : "unexpected EOF");
            throw new MailException("tls: " + ex.Message);
        }
    }

    /// <summary>
    /// Passes everything through and keeps the first bytes read (a TLS record's header, and an alert's two bytes), so a
    /// server that doesn't answer with TLS, or refuses it, gets crypto/tls's words instead of .NET's.
    /// </summary>
    internal sealed class RecordHeaderStream(Stream inner) : Stream
    {
        private const int Header = 5;
        private readonly byte[] _head = new byte[Header + 2];
        private int _length;

        /// <summary>How many bytes of the header there are.</summary>
        public int Kept => Math.Min(_length, Header);

        /// <summary>"tls: handshake failure" and the like, when the server refuses the handshake.</summary>
        public string? AlertError() => GoHttp.GoTls.AlertError(_head.AsSpan(0, _length));

        /// <summary>The first five bytes are "HTTP/" (net/http's check for a plain HTTP server behind an https URL).</summary>
        public bool StartsWithHttp() => _head.AsSpan().StartsWith("HTTP/"u8);

        /// <summary>Go's checks on the first record header (conn.go readRecordOrCCS), or null when it passes or is incomplete.</summary>
        public string? GoHeaderError()
        {
            if (_length < Header) return null;
            if (_head[0] == 0x80) return "unsupported SSLv2 handshake received";
            var version = (_head[1] << 8) | _head[2];
            return (_head[0] != 21 && _head[0] != 22) || version >= 0x1000 ? "first record does not look like a TLS handshake" : null;
        }

        private int Keep(ReadOnlySpan<byte> read)
        {
            var n = Math.Min(read.Length, _head.Length - _length);
            if (n > 0) { read[..n].CopyTo(_head.AsSpan(_length)); _length += n; }
            return read.Length;
        }

        public override int Read(byte[] buffer, int offset, int count) => Keep(buffer.AsSpan(offset, inner.Read(buffer, offset, count)));
        public override int Read(Span<byte> buffer) => Keep(buffer[..inner.Read(buffer)]);
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var n = await inner.ReadAsync(buffer, cancellationToken);
            return Keep(buffer.Span[..n]);
        }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
        public override void Write(ReadOnlySpan<byte> buffer) => inner.Write(buffer);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => inner.WriteAsync(buffer, cancellationToken);
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => inner.WriteAsync(buffer, offset, count, cancellationToken);
        public override void Flush() => inner.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }
    }

    /// <summary>tls.Dial: the connection, then the handshake.</summary>
    public static async Task<SmtpSocket> DialTlsAsync(string host, long port) => await HandshakeAsync(await DialAsync(host, port), host);

    /// <summary>A failed read or write as Go's net.OpError ("read tcp a->b: wsarecv: ...").</summary>
    public static string GoIoError(Exception ex, string op, string route, bool tls)
    {
        for (var e = ex; e is not null; e = e.InnerException)
        {
            if (e is SocketException se)
            {
                var call = OperatingSystem.IsWindows() ? (op == "read" ? "wsarecv" : "wsasend") : op;
                return $"{op} tcp {route}: {call}: {GoHttp.GoConn.ErrnoText(se)}";
            }
            if (e is ObjectDisposedException) return $"{op} tcp {route}: use of closed network connection";
        }
        return tls && ex is IOException ? "EOF" : ex.Message;
    }
}
