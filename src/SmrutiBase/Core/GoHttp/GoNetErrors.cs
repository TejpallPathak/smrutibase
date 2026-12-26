using System.Globalization;
using System.Text;

namespace SmrutiBase.GoHttp;

/// <summary>
/// A Go error from the HTTP client and the parts under it (net/url, net, net/http), with Go's text
/// (<see cref="GoText"/>, a byte string) and the JSON a script sees for the error value (<see cref="ShapeJson"/>: goja
/// shows a Go error's exported fields, so an error with none, such as errors.New's, is <c>{}</c>).
/// </summary>
internal class GoNetError(string text, Exception? inner = null) : Exception(GoStr.ToText(text), inner)
{
    /// <summary>Go's Error() text, as a byte string.</summary>
    public string GoText { get; } = text;

    /// <summary>The JSON goja gives for the error value.</summary>
    public string ShapeJson
    {
        get
        {
            var sb = new StringBuilder();
            WriteShape(sb);
            return sb.ToString();
        }
    }

    public virtual void WriteShape(StringBuilder sb) => sb.Append("{}");

    /// <summary>A JSON string of a byte string, decoded as goja decodes a Go string.</summary>
    internal static void Quote(StringBuilder sb, string goString)
    {
        sb.Append('"');
        foreach (var c in GoStr.ToText(goString))
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                default:
                    if (c < ' ') sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    else sb.Append(c);
                    break;
            }
        }
        sb.Append('"');
    }

    internal static void Shape(StringBuilder sb, Exception? e)
    {
        if (e is GoNetError g) g.WriteShape(sb);
        else sb.Append("{}");
    }

    /// <summary>io.EOF.</summary>
    public static GoNetError Eof() => new GoEofError();

    public static GoNetError UnexpectedEof() => new("unexpected EOF");

    public static GoNetError DeadlineExceeded() => new("context deadline exceeded");
}

/// <summary>io.EOF, a type of its own so the readers can tell it apart.</summary>
internal sealed class GoEofError() : GoNetError("EOF");

/// <summary>net/http's ProtocolError (ErrNotMultipart, ErrMissingBoundary): goja shows its ErrorString field.</summary>
internal sealed class GoProtocolError(string text) : GoNetError(text)
{
    public override void WriteShape(StringBuilder sb)
    {
        sb.Append("{\"errorString\":");
        Quote(sb, GoText);
        sb.Append('}');
    }
}

/// <summary>A Go error of a string type (url.EscapeError, url.InvalidHostError): goja shows it as its text.</summary>
internal sealed class GoStringError(string text) : GoNetError(text)
{
    public static GoStringError Escape(string s) => new("invalid URL escape " + GoStr.Quote(s));

    public static GoStringError InvalidHost(string s) => new("invalid character " + GoStr.Quote(s) + " in host name");

    public override void WriteShape(StringBuilder sb) => Quote(sb, GoText);
}

/// <summary>url.Error: the operation, the URL and the error under them.</summary>
internal sealed class GoUrlError(string op, string url, GoNetError inner)
    : GoNetError(op + " " + GoStr.Quote(url) + ": " + inner.GoText, inner)
{
    public string Op { get; } = op;
    public string Url { get; } = url;
    public GoNetError Err { get; } = inner;

    public override void WriteShape(StringBuilder sb)
    {
        sb.Append("{\"op\":");
        Quote(sb, Op);
        sb.Append(",\"url\":");
        Quote(sb, Url);
        sb.Append(",\"err\":");
        Err.WriteShape(sb);
        sb.Append('}');
    }
}

/// <summary>net.TCPAddr.</summary>
internal sealed record GoTcpAddr(NetIp Ip, int Port)
{
    public static GoTcpAddr From(System.Net.IPEndPoint ep)
    {
        var a = ep.Address;
        if (a.IsIPv4MappedToIPv6) a = a.MapToIPv4();
        byte[] bytes;
        var is4 = a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork;
        if (is4)
        {
            bytes = new byte[16];
            bytes[10] = bytes[11] = 0xff;
            a.GetAddressBytes().CopyTo(bytes, 12);
        }
        else bytes = a.GetAddressBytes();
        var zone = !is4 && a.ScopeId != 0 ? a.ScopeId.ToString(CultureInfo.InvariantCulture) : "";
        return new GoTcpAddr(new NetIp(bytes, is4, zone), ep.Port);
    }

    /// <summary>
    /// Where a connection to <paramref name="ep"/> goes: Windows can't connect to 0.0.0.0 or [::], and Go takes 127.0.0.1
    /// for them there (net.internetSocket). Elsewhere the system does the like.
    /// </summary>
    public static System.Net.IPEndPoint DialTarget(System.Net.IPEndPoint ep) =>
        OperatingSystem.IsWindows() && (ep.Address.Equals(System.Net.IPAddress.Any) || ep.Address.Equals(System.Net.IPAddress.IPv6Any))
            ? new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, ep.Port) : ep;

    /// <summary>The IP bytes goja shows: Go keeps a resolved IPv4 address as 4 bytes, a parsed literal as 16.</summary>
    public bool FourBytes { get; init; }

    public override string ToString()
    {
        string host;
        if (Ip.Is4) host = string.Join('.', Ip.Bytes[12..].Select(b => b.ToString(CultureInfo.InvariantCulture)));
        else
        {
            var a = new System.Net.IPAddress(Ip.Bytes);
            host = a.ToString();
            var pct = host.IndexOf('%');
            if (pct >= 0) host = host[..pct];
            if (Ip.Zone.Length > 0) host += "%" + Ip.Zone;
        }
        return GoHttpText.JoinHostPort(host, Port.ToString(CultureInfo.InvariantCulture));
    }

    public void WriteShape(StringBuilder sb)
    {
        sb.Append("{\"ip\":[");
        var bytes = FourBytes && Ip.Is4 ? Ip.Bytes[12..] : Ip.Bytes;
        for (var i = 0; i < bytes.Length; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append(bytes[i].ToString(CultureInfo.InvariantCulture));
        }
        sb.Append("],\"port\":").Append(Port.ToString(CultureInfo.InvariantCulture)).Append(",\"zone\":");
        Quote(sb, Ip.Zone);
        sb.Append('}');
    }

    static void Quote(StringBuilder sb, string s) => GoNetError.Quote(sb, s);
}

/// <summary>net.OpError: "dial tcp 127.0.0.1:1: connectex: ...".</summary>
internal sealed class GoOpError(string op, string net, GoTcpAddr? source, GoTcpAddr? addr, GoNetError inner)
    : GoNetError(Text(op, net, source, addr, inner), inner)
{
    public GoNetError Err { get; } = inner;

    static string Text(string op, string net, GoTcpAddr? source, GoTcpAddr? addr, GoNetError inner)
    {
        var s = op;
        if (net.Length > 0) s += " " + net;
        if (source is not null) s += " " + source;
        if (addr is not null) s += (source is not null ? "->" : " ") + addr;
        return s + ": " + inner.GoText;
    }

    public override void WriteShape(StringBuilder sb)
    {
        sb.Append("{\"op\":");
        Quote(sb, op);
        sb.Append(",\"net\":");
        Quote(sb, net);
        sb.Append(",\"source\":");
        if (source is null) sb.Append("null");
        else source.WriteShape(sb);
        sb.Append(",\"addr\":");
        if (addr is null) sb.Append("null");
        else addr.WriteShape(sb);
        sb.Append(",\"err\":");
        Err.WriteShape(sb);
        sb.Append('}');
    }
}

/// <summary>os.SyscallError: "connectex: No connection could be made ..." (the errno shows as {}).</summary>
internal sealed class GoSyscallError(string syscall, string errnoText) : GoNetError(syscall + ": " + errnoText)
{
    public override void WriteShape(StringBuilder sb)
    {
        sb.Append("{\"syscall\":");
        Quote(sb, syscall);
        sb.Append(",\"err\":{}}");
    }
}

/// <summary>net.DNSError. <paramref name="server"/> is the name server asked, which only Go's own resolver (Linux) knows.</summary>
internal sealed class GoDnsError(string err, string name, string server, bool isTimeout, bool isTemporary, bool isNotFound)
    : GoNetError("lookup " + name + (server.Length > 0 ? " on " + server : "") + ": " + err)
{
    /// <summary>errNoSuchHost for <paramref name="name"/>. A name that can't be one isn't asked anywhere, so it has no server.</summary>
    public static GoDnsError NotFound(string name) => new("no such host", name, GoResolver.IsDomainName(name) ? GoResolver.Server() : "", false, false, true);

    /// <summary>A server that couldn't answer: Go's resolver says "server misbehaving", the system's gives <paramref name="text"/>.</summary>
    public static GoDnsError Temporary(string text, string name) =>
        GoResolver.Server() is { Length: > 0 } server ? new("server misbehaving", name, server, false, true, false) : new(text, name, "", false, true, false);

    public override void WriteShape(StringBuilder sb)
    {
        sb.Append("{\"unwrapErr\":null,\"err\":");
        Quote(sb, err);
        sb.Append(",\"name\":");
        Quote(sb, name);
        sb.Append(",\"server\":");
        Quote(sb, server);
        sb.Append(",\"isTimeout\":").Append(isTimeout ? "true" : "false")
            .Append(",\"isTemporary\":").Append(isTemporary ? "true" : "false")
            .Append(",\"isNotFound\":").Append(isNotFound ? "true" : "false").Append('}');
    }
}

/// <summary>
/// What Go's own resolver tells about itself in an error. PocketBase's Linux program has it built in and reads
/// /etc/resolv.conf; on Windows and macOS Go asks the system, as .NET does everywhere.
/// </summary>
internal static class GoResolver
{
    /// <summary>The name server Go asks first ("127.0.0.53:53"), or "" where the system looks names up.</summary>
    public static string Server()
    {
        if (!OperatingSystem.IsLinux()) return "";
        try
        {
            return FirstServer(File.ReadAllText("/etc/resolv.conf"));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return DefaultServer;
        }
    }

    const string DefaultServer = "127.0.0.1:53";

    /// <summary>dnsReadConfig's first server: the first nameserver line whose address is an IP address.</summary>
    internal static string FirstServer(string resolvConf)
    {
        foreach (var line in resolvConf.Split('\n'))
        {
            if (line.StartsWith(';') || line.StartsWith('#')) continue;
            var fields = line.Split([' ', '\r', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (fields is ["nameserver", var address, ..] && NetIp.TryParse(address, out _)) return GoHttpText.JoinHostPort(address, "53");
        }
        return DefaultServer;
    }

    /// <summary>isDomainName (dnsclient.go): labels of letters, digits, "-" and "_", not only digits.</summary>
    internal static bool IsDomainName(string s)
    {
        if (s == ".") return true;
        if (s.Length is 0 or > 254 || (s.Length == 254 && s[^1] != '.')) return false;
        var last = '.';
        var nonNumeric = false;
        var part = 0;
        foreach (var c in s)
        {
            if (char.IsAsciiLetter(c) || c == '_')
            {
                nonNumeric = true;
                part++;
            }
            else if (char.IsAsciiDigit(c)) part++;
            else if (c == '-')
            {
                if (last == '.') return false;
                nonNumeric = true;
                part++;
            }
            else if (c == '.')
            {
                if (last is '.' or '-' || part is 0 or > 63) return false;
                part = 0;
            }
            else return false;
            last = c;
        }
        return last != '-' && part <= 63 && nonNumeric;
    }
}

/// <summary>net.AddrError: "address 99999: invalid port".</summary>
internal sealed class GoAddrError(string err, string addr) : GoNetError(addr.Length > 0 ? "address " + addr + ": " + err : err)
{
    public override void WriteShape(StringBuilder sb)
    {
        sb.Append("{\"err\":");
        Quote(sb, err);
        sb.Append(",\"addr\":");
        Quote(sb, addr);
        sb.Append('}');
    }
}

/// <summary>Small text helpers shared by the client.</summary>
internal static class GoHttpText
{
    /// <summary>net.JoinHostPort.</summary>
    public static string JoinHostPort(string host, string port) => host.Contains(':') ? "[" + host + "]:" + port : host + ":" + port;

    /// <summary>strconv.Atoi (64-bit): an optional sign and decimal digits.</summary>
    public static bool Atoi(string s, out long n)
    {
        n = 0;
        var i = 0;
        var neg = false;
        if (s.Length > 0 && s[0] is '+' or '-')
        {
            neg = s[0] == '-';
            i = 1;
        }
        if (i == s.Length) return false;
        ulong v = 0;
        for (; i < s.Length; i++)
        {
            if (s[i] is < '0' or > '9') return false;
            if (v > (ulong.MaxValue - 9) / 10) return false;
            v = v * 10 + (ulong)(s[i] - '0');
        }
        if (!neg && v > long.MaxValue) return false;
        if (neg && v > (ulong)long.MaxValue + 1) return false;
        n = neg ? (long)(0 - v) : (long)v;
        return true;
    }
}
