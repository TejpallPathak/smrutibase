using System.Text;

namespace SmrutiBase.GoHttp;

/// <summary>
/// Go strings as .NET strings of bytes: each char holds one byte (0–255) of the Go string, so Go's byte-wise code ports
/// as it is. A JavaScript string becomes one as goja makes a Go string of it (UTF-8, a lone surrogate as U+FFFD), and
/// goes back as goja gives a Go string to a script (invalid UTF-8 as one U+FFFD per byte).
/// </summary>
internal static class GoStr
{
    /// <summary>A .NET (UTF-16) string's UTF-8 bytes.</summary>
    public static string FromText(string text) => IsAscii(text) ? text : Encoding.Latin1.GetString(Encoding.UTF8.GetBytes(text));

    /// <summary>Bytes as a byte string.</summary>
    public static string FromBytes(ReadOnlySpan<byte> bytes) => Encoding.Latin1.GetString(bytes);

    /// <summary>A byte string's bytes.</summary>
    public static byte[] Bytes(string s) => Encoding.Latin1.GetBytes(s);

    /// <summary>A byte string as text: UTF-8 decoded as Go decodes it (one U+FFFD per invalid byte).</summary>
    public static string ToText(string s) => IsAscii(s) ? s : GoUtf8.Decode(Bytes(s));

    /// <summary>strconv.Quote (Go's %q) of a byte string.</summary>
    public static string Quote(string s) => FromText(GoJsonV1.QuoteBytes(Bytes(s)));

    public static bool IsAscii(string s)
    {
        foreach (var c in s)
            if (c >= 0x80) return false;
        return true;
    }

    /// <summary>Go's ascii.ToLower: false when the string isn't ASCII.</summary>
    public static bool TryAsciiLower(string s, out string lower)
    {
        lower = s;
        if (!IsAscii(s)) return false;
        lower = s.ToLowerInvariant();
        return true;
    }

    /// <summary>textproto.TrimString: space, tab, CR and LF off both ends.</summary>
    public static string TrimString(string s)
    {
        int start = 0, end = s.Length;
        while (start < end && IsAsciiSpace(s[start])) start++;
        while (end > start && IsAsciiSpace(s[end - 1])) end--;
        return s[start..end];
    }

    static bool IsAsciiSpace(char c) => c is ' ' or '\t' or '\r' or '\n';
}

/// <summary>net/url's encoding modes (url.go's encoding).</summary>
internal enum UrlEncoding
{
    Path,
    PathSegment,
    Host,
    Zone,
    UserPassword,
    QueryComponent,
    Fragment,
}

/// <summary>net/url's Userinfo: an immutable user name and optional password (unescaped).</summary>
internal sealed class NetUserinfo(string username, string password, bool passwordSet)
{
    public string Username { get; } = username;
    public string Password { get; } = password;
    public bool PasswordSet { get; } = passwordSet;

    public override string ToString() =>
        NetUrl.Escape(Username, UrlEncoding.UserPassword) + (PasswordSet ? ":" + NetUrl.Escape(Password, UrlEncoding.UserPassword) : "");
}

/// <summary>
/// A port of Go's net/url URL (Go 1.27): parsing with its checks and error texts, escaping, String, RequestURI,
/// Hostname, Port and reference resolution. Every string is a byte string (<see cref="GoStr"/>).
/// </summary>
internal sealed class NetUrl
{
    public string Scheme = "", Opaque = "", Host = "", Path = "", RawPath = "", RawQuery = "", Fragment = "", RawFragment = "";
    public NetUserinfo? User;
    public bool ForceQuery, OmitHost;

    public NetUrl Clone() => (NetUrl)MemberwiseClone();

    /// <summary>Go's <c>*u = *other</c>.</summary>
    public void Assign(NetUrl other)
    {
        (Scheme, Opaque, Host, Path, RawPath) = (other.Scheme, other.Opaque, other.Host, other.Path, other.RawPath);
        (RawQuery, Fragment, RawFragment, User) = (other.RawQuery, other.Fragment, other.RawFragment, other.User);
        (ForceQuery, OmitHost) = (other.ForceQuery, other.OmitHost);
    }

    // ---- escaping ------------------------------------------------------------------------------------------------------

    static bool IsHex(char c) => c is >= '0' and <= '9' or >= 'a' and <= 'f' or >= 'A' and <= 'F';

    static int Unhex(char c) => c switch
    {
        >= '0' and <= '9' => c - '0',
        >= 'a' and <= 'f' => c - 'a' + 10,
        _ => c - 'A' + 10,
    };

    /// <summary>url.go's shouldEscape (the table gen_encoding_table.go generates from it).</summary>
    internal static bool ShouldEscape(char c, UrlEncoding mode)
    {
        if (c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9') return false;
        if (c >= 0x80) return true;
        if (mode is UrlEncoding.Host or UrlEncoding.Zone)
        {
            switch (c)
            {
                case '!' or '$' or '&' or '\'' or '(' or ')' or '*' or '+' or ',' or ';' or '=' or ':' or '[' or ']' or '<' or '>' or '"':
                    return false;
            }
        }
        switch (c)
        {
            case '-' or '_' or '.' or '~':
                return false;
            case '$' or '&' or '+' or ',' or '/' or ':' or ';' or '=' or '?' or '@':
                switch (mode)
                {
                    case UrlEncoding.Path: return c == '?';
                    case UrlEncoding.PathSegment: return c is '/' or ';' or ',' or '?';
                    case UrlEncoding.UserPassword: return c is '@' or '/' or '?' or ':';
                    case UrlEncoding.QueryComponent: return true;
                    case UrlEncoding.Fragment: return false;
                }
                break;
        }
        if (mode == UrlEncoding.Fragment && c is '!' or '(' or ')' or '*') return false;
        return true;
    }

    /// <summary>url.unescape: Go's EscapeError and InvalidHostError on bad input.</summary>
    internal static string Unescape(string s, UrlEncoding mode)
    {
        var n = 0;
        var hasPlus = false;
        for (var i = 0; i < s.Length;)
        {
            switch (s[i])
            {
                case '%':
                    n++;
                    if (i + 2 >= s.Length || !IsHex(s[i + 1]) || !IsHex(s[i + 2]))
                    {
                        var bad = s[i..];
                        if (bad.Length > 3) bad = bad[..3];
                        throw GoStringError.Escape(bad);
                    }
                    if (mode == UrlEncoding.Host && Unhex(s[i + 1]) < 8 && s.AsSpan(i, 3) is not "%25")
                        throw GoStringError.Escape(s.Substring(i, 3));
                    if (mode == UrlEncoding.Zone)
                    {
                        var v = (char)((Unhex(s[i + 1]) << 4) | Unhex(s[i + 2]));
                        if (s.AsSpan(i, 3) is not "%25" && v != ' ' && ShouldEscape(v, UrlEncoding.Host))
                            throw GoStringError.Escape(s.Substring(i, 3));
                    }
                    i += 3;
                    break;
                case '+':
                    hasPlus = mode == UrlEncoding.QueryComponent;
                    i++;
                    break;
                default:
                    if (mode is UrlEncoding.Host or UrlEncoding.Zone && s[i] < 0x80 && ShouldEscape(s[i], mode))
                        throw GoStringError.InvalidHost(s.Substring(i, 1));
                    i++;
                    break;
            }
        }
        if (n == 0 && !hasPlus) return s;
        var plus = mode == UrlEncoding.QueryComponent ? ' ' : '+';
        var t = new StringBuilder(s.Length - 2 * n);
        for (var i = 0; i < s.Length; i++)
        {
            switch (s[i])
            {
                case '%':
                    t.Append((char)((Unhex(s[i + 1]) << 4) | Unhex(s[i + 2])));
                    i += 2;
                    break;
                case '+':
                    t.Append(plus);
                    break;
                default:
                    t.Append(s[i]);
                    break;
            }
        }
        return t.ToString();
    }

    /// <summary>url.escape.</summary>
    internal static string Escape(string s, UrlEncoding mode)
    {
        int spaceCount = 0, hexCount = 0;
        foreach (var c in s)
        {
            if (!ShouldEscape(c, mode)) continue;
            if (c == ' ' && mode == UrlEncoding.QueryComponent) spaceCount++;
            else hexCount++;
        }
        if (spaceCount == 0 && hexCount == 0) return s;
        const string upperhex = "0123456789ABCDEF";
        var t = new StringBuilder(s.Length + 2 * hexCount);
        foreach (var c in s)
        {
            if (c == ' ' && mode == UrlEncoding.QueryComponent) t.Append('+');
            else if (ShouldEscape(c, mode)) t.Append('%').Append(upperhex[c >> 4]).Append(upperhex[c & 15]);
            else t.Append(c);
        }
        return t.ToString();
    }

    // ---- parsing -------------------------------------------------------------------------------------------------------

    /// <summary>url.Parse: a *url.Error with Op "parse" on failure.</summary>
    public static NetUrl Parse(string rawUrl)
    {
        var hash = rawUrl.IndexOf('#');
        var u = hash < 0 ? rawUrl : rawUrl[..hash];
        var frag = hash < 0 ? "" : rawUrl[(hash + 1)..];
        NetUrl url;
        try
        {
            url = ParseCore(u, viaRequest: false);
        }
        catch (GoNetError e)
        {
            throw new GoUrlError("parse", u, e);
        }
        if (frag.Length == 0) return url;
        try
        {
            url.SetFragment(frag);
        }
        catch (GoNetError e)
        {
            throw new GoUrlError("parse", rawUrl, e);
        }
        return url;
    }

    static NetUrl ParseCore(string rawUrl, bool viaRequest)
    {
        if (ContainsCtl(rawUrl)) throw new GoNetError("net/url: invalid control character in URL");
        if (rawUrl.Length == 0 && viaRequest) throw new GoNetError("empty url");
        var url = new NetUrl();
        if (rawUrl == "*")
        {
            url.Path = "*";
            return url;
        }
        var (scheme, rest) = GetScheme(rawUrl);
        url.Scheme = scheme.ToLowerInvariant();
        if (rest.EndsWith('?') && rest.Count(c => c == '?') == 1)
        {
            url.ForceQuery = true;
            rest = rest[..^1];
        }
        else
        {
            var q = rest.IndexOf('?');
            if (q >= 0)
            {
                url.RawQuery = rest[(q + 1)..];
                rest = rest[..q];
            }
        }
        if (!rest.StartsWith('/'))
        {
            if (url.Scheme.Length > 0)
            {
                url.Opaque = rest;
                return url;
            }
            if (viaRequest) throw new GoNetError("invalid URI for request");
            var slash = rest.IndexOf('/');
            var segment = slash < 0 ? rest : rest[..slash];
            if (segment.Contains(':')) throw new GoNetError("first path segment in URL cannot contain colon");
        }
        if ((url.Scheme.Length > 0 || (!viaRequest && !rest.StartsWith("///", StringComparison.Ordinal))) && rest.StartsWith("//", StringComparison.Ordinal))
        {
            var authority = rest[2..];
            rest = "";
            var i = authority.IndexOf('/');
            if (i >= 0)
            {
                rest = authority[i..];
                authority = authority[..i];
            }
            (url.User, url.Host) = ParseAuthority(url.Scheme, authority);
        }
        else if (url.Scheme.Length > 0 && rest.StartsWith('/')) url.OmitHost = true;
        url.SetPath(rest);
        return url;
    }

    static (string Scheme, string Remainder) GetScheme(string rawUrl)
    {
        for (var i = 0; i < rawUrl.Length; i++)
        {
            var c = rawUrl[i];
            if (c is >= 'a' and <= 'z' or >= 'A' and <= 'Z') continue;
            if (c is >= '0' and <= '9' or '+' or '-' or '.')
            {
                if (i == 0) return ("", rawUrl);
                continue;
            }
            if (c == ':')
            {
                if (i == 0) throw new GoNetError("missing protocol scheme");
                return (rawUrl[..i], rawUrl[(i + 1)..]);
            }
            return ("", rawUrl);
        }
        return ("", rawUrl);
    }

    static (NetUserinfo? User, string Host) ParseAuthority(string scheme, string authority)
    {
        var i = authority.LastIndexOf('@');
        var host = ParseHost(scheme, i < 0 ? authority : authority[(i + 1)..]);
        if (i < 0) return (null, host);
        var userinfo = authority[..i];
        if (!ValidUserinfo(userinfo)) throw new GoNetError("net/url: invalid userinfo");
        var colon = userinfo.IndexOf(':');
        if (colon < 0) return (new NetUserinfo(Unescape(userinfo, UrlEncoding.UserPassword), "", false), host);
        var username = Unescape(userinfo[..colon], UrlEncoding.UserPassword);
        var password = Unescape(userinfo[(colon + 1)..], UrlEncoding.UserPassword);
        return (new NetUserinfo(username, password, true), host);
    }

    static string ParseHost(string scheme, string host)
    {
        var openBracket = host.LastIndexOf('[');
        if (openBracket > 0) throw new GoNetError("invalid IP-literal");
        if (openBracket == 0)
        {
            var closeBracket = host.LastIndexOf(']');
            if (closeBracket < 0) throw new GoNetError("missing ']' in host");
            var colonPort = host[(closeBracket + 1)..];
            if (!ValidOptionalPort(colonPort)) throw new GoNetError("invalid port " + GoStr.Quote(colonPort) + " after host");
            var unescapedColonPort = Unescape(colonPort, UrlEncoding.Host);
            var hostname = host[1..closeBracket];
            string unescapedHostname;
            var zone = hostname.IndexOf("%25", StringComparison.Ordinal);
            if (zone >= 0)
                unescapedHostname = Unescape(hostname[..zone], UrlEncoding.Host) + Unescape(hostname[zone..], UrlEncoding.Zone);
            else unescapedHostname = Unescape(hostname, UrlEncoding.Host);
            NetIp addr;
            try
            {
                addr = NetIp.ParseAddr(unescapedHostname);
            }
            catch (GoNetError e)
            {
                throw new GoNetError("invalid host: " + e.GoText);
            }
            if (addr.Is4) throw new GoNetError("invalid IP-literal");
            return "[" + unescapedHostname + "]" + unescapedColonPort;
        }
        var first = host.IndexOf(':');
        if (first != -1)
        {
            var last = host.LastIndexOf(':');
            // urlstrictcolons (on by default since Go 1.26): for http and https the first colon starts the port
            if (last != first && scheme is not ("http" or "https")) first = last;
            var colonPort = host[first..];
            if (!ValidOptionalPort(colonPort)) throw new GoNetError("invalid port " + GoStr.Quote(colonPort) + " after host");
        }
        return Unescape(host, UrlEncoding.Host);
    }

    void SetPath(string p)
    {
        var path = Unescape(p, UrlEncoding.Path);
        Path = path;
        RawPath = Escape(path, UrlEncoding.Path) == p ? "" : p;
    }

    void SetFragment(string f)
    {
        var frag = Unescape(f, UrlEncoding.Fragment);
        Fragment = frag;
        RawFragment = Escape(frag, UrlEncoding.Fragment) == f ? "" : f;
    }

    static bool ValidEncoded(string s, UrlEncoding mode)
    {
        foreach (var c in s)
        {
            switch (c)
            {
                case '!' or '$' or '&' or '\'' or '(' or ')' or '*' or '+' or ',' or ';' or '=' or ':' or '@' or '[' or ']' or '%':
                    continue;
                default:
                    if (ShouldEscape(c, mode)) return false;
                    break;
            }
        }
        return true;
    }

    static bool ValidOptionalPort(string port)
    {
        if (port.Length == 0) return true;
        if (port[0] != ':') return false;
        for (var i = 1; i < port.Length; i++)
            if (port[i] is < '0' or > '9') return false;
        return true;
    }

    static bool ValidUserinfo(string s)
    {
        // Go ranges over runes: any non-ASCII rune is refused, as is any other character outside this set
        foreach (var c in s)
        {
            if (c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9') continue;
            switch (c)
            {
                case '-' or '.' or '_' or ':' or '~' or '!' or '$' or '&' or '\'' or '(' or ')' or '*' or '+' or ',' or ';' or '=' or '%' or '@':
                    continue;
                default:
                    return false;
            }
        }
        return true;
    }

    internal static bool ContainsCtl(string s)
    {
        foreach (var c in s)
            if (c < ' ' || c == 0x7f) return true;
        return false;
    }

    // ---- output --------------------------------------------------------------------------------------------------------

    public string EscapedPath()
    {
        if (RawPath.Length > 0 && ValidEncoded(RawPath, UrlEncoding.Path))
        {
            try
            {
                if (Unescape(RawPath, UrlEncoding.Path) == Path) return RawPath;
            }
            catch (GoNetError)
            {
            }
        }
        if (Path == "*") return "*";
        return Escape(Path, UrlEncoding.Path);
    }

    public string EscapedFragment()
    {
        if (RawFragment.Length > 0 && ValidEncoded(RawFragment, UrlEncoding.Fragment))
        {
            try
            {
                if (Unescape(RawFragment, UrlEncoding.Fragment) == Fragment) return RawFragment;
            }
            catch (GoNetError)
            {
            }
        }
        return Escape(Fragment, UrlEncoding.Fragment);
    }

    /// <summary>URL.String.</summary>
    public override string ToString()
    {
        var buf = new StringBuilder();
        if (Scheme.Length > 0) buf.Append(Scheme).Append(':');
        if (Opaque.Length > 0) buf.Append(Opaque);
        else
        {
            if (Scheme.Length > 0 || Host.Length > 0 || User is not null)
            {
                if (!(OmitHost && Host.Length == 0 && User is null))
                {
                    if (Host.Length > 0 || Path.Length > 0 || User is not null) buf.Append("//");
                    if (User is not null) buf.Append(User).Append('@');
                    if (Host.Length > 0) buf.Append(Escape(Host, UrlEncoding.Host));
                }
            }
            var path = EscapedPath();
            if (OmitHost && Host.Length == 0 && User is null && path.StartsWith("//", StringComparison.Ordinal))
            {
                buf.Append("%2F");
                path = path[1..];
            }
            if (path.Length > 0 && path[0] != '/' && Host.Length > 0) buf.Append('/');
            if (buf.Length == 0)
            {
                var slash = path.IndexOf('/');
                if ((slash < 0 ? path : path[..slash]).Contains(':')) buf.Append("./");
            }
            buf.Append(path);
        }
        if (ForceQuery || RawQuery.Length > 0) buf.Append('?').Append(RawQuery);
        if (Fragment.Length > 0) buf.Append('#').Append(EscapedFragment());
        return buf.ToString();
    }

    /// <summary>URL.RequestURI: the path and query for a request line.</summary>
    public string RequestUri()
    {
        var result = Opaque;
        if (result.Length == 0)
        {
            result = EscapedPath();
            if (result.Length == 0) result = "/";
        }
        else if (result.StartsWith("//", StringComparison.Ordinal)) result = Scheme + ":" + result;
        if (ForceQuery || RawQuery.Length > 0) result += "?" + RawQuery;
        return result;
    }

    public string Hostname() => SplitHostPort(Host).Host;

    public string Port() => SplitHostPort(Host).Port;

    static (string Host, string Port) SplitHostPort(string hostPort)
    {
        var host = hostPort;
        var port = "";
        var colon = host.LastIndexOf(':');
        if (colon != -1 && ValidOptionalPort(host[colon..]))
        {
            port = host[(colon + 1)..];
            host = host[..colon];
        }
        if (host.StartsWith('[') && host.EndsWith(']')) host = host[1..^1];
        return (host, port);
    }

    /// <summary>url.ParseRequestURI, as the server reads a request line's target.</summary>
    public static NetUrl ParseRequestUri(string rawUrl)
    {
        try
        {
            return ParseCore(rawUrl, viaRequest: true);
        }
        catch (GoNetError e)
        {
            throw new GoUrlError("parse", rawUrl, e);
        }
    }

    /// <summary>URL.JoinPath: the elements joined to the path, "." and ".." resolved, a last "/" kept.</summary>
    public NetUrl JoinPath(IEnumerable<string> elements)
    {
        List<string> elem = [EscapedPath(), .. elements];
        var relative = !elem[0].StartsWith('/');
        if (relative) elem[0] = "/" + elem[0];
        var p = MigrateCli.GoPathClean(string.Join('/', elem.Where(e => e.Length > 0)), '/');
        if (relative) p = p[1..];
        if (elem[^1].EndsWith('/') && !p.EndsWith('/')) p += "/";
        var url = Clone();
        url.SetPathQuietly(p);
        return url;
    }

    /// <summary>URL.Parse(ref): the reference parsed and resolved against this URL.</summary>
    public NetUrl ParseRef(string reference) => ResolveReference(Parse(reference));

    public NetUrl ResolveReference(NetUrl reference)
    {
        var url = reference.Clone();
        if (reference.Scheme.Length == 0) url.Scheme = Scheme;
        if (reference.Scheme.Length > 0 || reference.Host.Length > 0 || reference.User is not null)
        {
            url.SetPathQuietly(ResolvePath(reference.EscapedPath(), ""));
            return url;
        }
        if (reference.Opaque.Length > 0)
        {
            url.User = null;
            url.Host = "";
            url.Path = "";
            return url;
        }
        if (reference.Path.Length == 0 && !reference.ForceQuery && reference.RawQuery.Length == 0)
        {
            url.RawQuery = RawQuery;
            if (reference.Fragment.Length == 0)
            {
                url.Fragment = Fragment;
                url.RawFragment = RawFragment;
            }
        }
        if (reference.Path.Length == 0 && Opaque.Length > 0)
        {
            url.Opaque = Opaque;
            url.User = null;
            url.Host = "";
            url.Path = "";
            return url;
        }
        url.Host = Host;
        url.User = User;
        url.SetPathQuietly(ResolvePath(EscapedPath(), reference.EscapedPath()));
        return url;
    }

    // Go ignores setPath's error here (the path came from an escaped one)
    void SetPathQuietly(string p)
    {
        try
        {
            SetPath(p);
        }
        catch (GoNetError)
        {
        }
    }

    static string ResolvePath(string basePath, string reference)
    {
        string full;
        if (reference.Length == 0) full = basePath;
        else if (reference[0] != '/') full = basePath[..(basePath.LastIndexOf('/') + 1)] + reference;
        else full = reference;
        if (full.Length == 0) return "";
        var dst = new StringBuilder(full.Length + 1).Append('/');
        var elem = "";
        var remaining = full;
        var found = true;
        var first = true;
        while (found)
        {
            var cut = remaining.IndexOf('/');
            found = cut >= 0;
            elem = found ? remaining[..cut] : remaining;
            remaining = found ? remaining[(cut + 1)..] : "";
            switch (elem)
            {
                case ".":
                    first = false;
                    continue;
                case "..":
                {
                    var i = dst.ToString(1, dst.Length - 1).LastIndexOf('/');
                    dst.Length = i >= 0 ? i + 1 : 1;
                    first = dst.Length == 1;
                    break;
                }
                default:
                    if (!first) dst.Append('/');
                    dst.Append(elem);
                    first = false;
                    break;
            }
        }
        if (elem is "." or "..") dst.Append('/');
        if (dst.Length > 1 && dst[1] == '/') return dst.ToString(1, dst.Length - 1);
        return dst.ToString();
    }

    /// <summary>The client's stripPassword: the URL with a set password shown as ***.</summary>
    public string StripPassword()
    {
        if (User is not { PasswordSet: true } user) return ToString();
        var s = ToString();
        var auth = user + "@";
        var i = s.IndexOf(auth, StringComparison.Ordinal);
        return i < 0 ? s : s[..i] + user.Username + ":***@" + s[(i + auth.Length)..];
    }
}

/// <summary>
/// net/netip's Addr as far as the client needs it: the 16 bytes (an IPv4 address mapped into IPv6), whether it is
/// IPv4, the zone, and ParseAddr with Go's error texts.
/// </summary>
internal readonly record struct NetIp(byte[] Bytes, bool Is4, string Zone)
{
    public static bool TryParse(string s, out NetIp ip)
    {
        try
        {
            ip = ParseAddr(s);
            return true;
        }
        catch (GoNetError)
        {
            ip = default;
            return false;
        }
    }

    /// <summary>netip.ParseAddr.</summary>
    public static NetIp ParseAddr(string s)
    {
        foreach (var c in s)
        {
            switch (c)
            {
                case '.': return ParseIPv4(s);
                case ':': return ParseIPv6(s);
                case '%': throw Error(s, "missing IPv6 address");
            }
        }
        throw Error(s, "unable to parse IP");
    }

    static GoNetError Error(string input, string msg, string? at = null) =>
        new("ParseAddr(" + GoStr.Quote(input) + "): " + msg + (string.IsNullOrEmpty(at) ? "" : " (at " + GoStr.Quote(at) + ")"));

    static NetIp ParseIPv4(string s)
    {
        var fields = new byte[4];
        ParseIPv4Fields(s, 0, s.Length, fields, 0);
        var b = new byte[16];
        b[10] = b[11] = 0xff;
        fields.CopyTo(b, 12);
        return new NetIp(b, true, "");
    }

    static void ParseIPv4Fields(string input, int off, int end, byte[] fields, int at)
    {
        int val = 0, pos = 0, digLen = 0;
        var s = input[off..end];
        for (var i = 0; i < s.Length; i++)
        {
            if (s[i] is >= '0' and <= '9')
            {
                if (digLen == 1 && val == 0) throw Error(input, "IPv4 field has octet with leading zero");
                val = val * 10 + s[i] - '0';
                digLen++;
                if (val > 255) throw Error(input, "IPv4 field has value >255");
            }
            else if (s[i] == '.')
            {
                if (i == 0 || i == s.Length - 1 || s[i - 1] == '.') throw Error(input, "IPv4 field must have at least one digit", s[i..]);
                if (pos == 3) throw Error(input, "IPv4 address too long");
                fields[at + pos] = (byte)val;
                pos++;
                val = 0;
                digLen = 0;
            }
            else throw Error(input, "unexpected character", s[i..]);
        }
        if (pos < 3) throw Error(input, "IPv4 address too short");
        fields[at + 3] = (byte)val;
    }

    static NetIp ParseIPv6(string input)
    {
        var s = input;
        var zone = "";
        var pct = s.IndexOf('%');
        if (pct != -1)
        {
            zone = s[(pct + 1)..];
            s = s[..pct];
            if (zone.Length == 0) throw Error(input, "zone must be a non-empty string");
        }
        var ip = new byte[16];
        var ellipsis = -1;
        if (s.Length >= 2 && s[0] == ':' && s[1] == ':')
        {
            ellipsis = 0;
            s = s[2..];
            if (s.Length == 0) return new NetIp(ip, false, zone);
        }
        var i = 0;
        while (i < 16)
        {
            var off = 0;
            uint acc = 0;
            for (; off < s.Length; off++)
            {
                var c = s[off];
                if (c is >= '0' and <= '9') acc = (acc << 4) + (uint)(c - '0');
                else if (c is >= 'a' and <= 'f') acc = (acc << 4) + (uint)(c - 'a' + 10);
                else if (c is >= 'A' and <= 'F') acc = (acc << 4) + (uint)(c - 'A' + 10);
                else break;
                if (off > 3) throw Error(input, "each group must have 4 or less digits", s);
                if (acc > ushort.MaxValue) throw Error(input, "IPv6 field has value >=2^16", s);
            }
            if (off == 0) throw Error(input, "each colon-separated field must have at least one digit", s);
            if (off < s.Length && s[off] == '.')
            {
                if (ellipsis < 0 && i != 12) throw Error(input, "embedded IPv4 address must replace the final 2 fields of the address", s);
                if (i + 4 > 16) throw Error(input, "too many hex fields to fit an embedded IPv4 at the end of the address", s);
                var end = input.Length;
                if (zone.Length > 0) end -= zone.Length + 1;
                ParseIPv4Fields(input, end - s.Length, end, ip, i);
                s = "";
                i += 4;
                break;
            }
            ip[i] = (byte)(acc >> 8);
            ip[i + 1] = (byte)acc;
            i += 2;
            s = s[off..];
            if (s.Length == 0) break;
            if (s[0] != ':') throw Error(input, "unexpected character, want colon", s);
            if (s.Length == 1) throw Error(input, "colon must be followed by more characters", s);
            s = s[1..];
            if (s[0] == ':')
            {
                if (ellipsis >= 0) throw Error(input, "multiple :: in address", s);
                ellipsis = i;
                s = s[1..];
                if (s.Length == 0) break;
            }
        }
        if (s.Length != 0) throw Error(input, "trailing garbage after address", s);
        if (i < 16)
        {
            if (ellipsis < 0) throw Error(input, "address string too short");
            var n = 16 - i;
            for (var j = i - 1; j >= ellipsis; j--) ip[j + n] = ip[j];
            Array.Clear(ip, ellipsis, n);
        }
        else if (ellipsis >= 0) throw Error(input, "the :: must expand to at least one field of zeros");
        return new NetIp(ip, false, zone);
    }

    public bool IsLoopback => Is4 ? Bytes[12] == 127 : Bytes.AsSpan(0, 15).IndexOfAnyExcept((byte)0) < 0 && Bytes[15] == 1;

    /// <summary>The address as .NET's IPAddress (an IPv4 address as IPv4).</summary>
    public System.Net.IPAddress ToIPAddress() =>
        Is4 ? new System.Net.IPAddress(Bytes.AsSpan(12, 4)) : new System.Net.IPAddress(Bytes);
}
