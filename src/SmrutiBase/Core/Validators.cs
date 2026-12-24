using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace SmrutiBase;

/// <summary>
/// String checks that behave like the Go validators PocketBase uses (govalidator's IsURL and IsHost, its e-mail
/// format, netip's address and prefix parsing). Checked against PocketBase 0.43 with tests/probe/settings-edge-probe.mjs.
/// The regexes run in .NET's non-backtracking mode: like Go's RE2 they take linear time on any input.
/// </summary>
internal static class Validators
{
    // Go's \s and \S are ASCII-only; spell them out so .NET's Unicode classes don't widen the match.
    private const string NotSpace = @"[^\t\n\f\r ]";
    private const string Ipv6Pattern =
        "(([0-9a-fA-F]{1,4}:){7,7}[0-9a-fA-F]{1,4}|([0-9a-fA-F]{1,4}:){1,7}:|([0-9a-fA-F]{1,4}:){1,6}:[0-9a-fA-F]{1,4}|" +
        "([0-9a-fA-F]{1,4}:){1,5}(:[0-9a-fA-F]{1,4}){1,2}|([0-9a-fA-F]{1,4}:){1,4}(:[0-9a-fA-F]{1,4}){1,3}|" +
        "([0-9a-fA-F]{1,4}:){1,3}(:[0-9a-fA-F]{1,4}){1,4}|([0-9a-fA-F]{1,4}:){1,2}(:[0-9a-fA-F]{1,4}){1,5}|" +
        "[0-9a-fA-F]{1,4}:((:[0-9a-fA-F]{1,4}){1,6})|:((:[0-9a-fA-F]{1,4}){1,7}|:)|fe80:(:[0-9a-fA-F]{0,4}){0,4}%[0-9a-zA-Z]{1,}|" +
        "::(ffff(:0{1,4}){0,1}:){0,1}((25[0-5]|(2[0-4]|1{0,1}[0-9]){0,1}[0-9])\\.){3,3}(25[0-5]|(2[0-4]|1{0,1}[0-9]){0,1}[0-9])|" +
        "([0-9a-fA-F]{1,4}:){1,4}:((25[0-5]|(2[0-4]|1{0,1}[0-9]){0,1}[0-9])\\.){3,3}(25[0-5]|(2[0-4]|1{0,1}[0-9]){0,1}[0-9]))";
    private const string UrlIp = @"([1-9][0-9]?|1[0-9][0-9]|2[01][0-9]|22[0-3]|24[0-9]|25[0-5])(\.([0-9]{1,2}|1[0-9][0-9]|2[0-4][0-9]|25[0-5])){2}(?:\.([0-9][0-9]?|1[0-9][0-9]|2[0-4][0-9]|25[0-4]))";
    private const string UrlSubdomain = @"((www\.)|([a-zA-Z0-9]+([-_\.]?[a-zA-Z0-9])*[a-zA-Z0-9]\.[a-zA-Z0-9]+))";
    private const string Uni = @"¡-￿";

    private static readonly Regex UrlRegex = new(
        "^((ftp|tcp|udp|wss?|https?)://)?" +
        "(" + NotSpace + "+(:" + NotSpace + "*)?@)?" +
        "((" + UrlIp + @"|(\[" + Ipv6Pattern + @"\])|(([a-zA-Z0-9]([a-zA-Z0-9-_]+)?[a-zA-Z0-9]([-\.][a-zA-Z0-9]+)*)|(" + UrlSubdomain + "?))?" +
        "(([a-zA-Z" + Uni + "0-9]+-?-?)*[a-zA-Z" + Uni + "0-9]+)(?:\\.([a-zA-Z" + Uni + "]{1,}))?))\\.?" +
        "(:([0-9]{1,5}))?" +
        "((/|\\?|#)" + "[^\\t\\n\\f\\r ]" + "*)?$",
        RegexOptions.NonBacktracking | RegexOptions.CultureInvariant);

    // govalidator's Email pattern (v0.0.0-20230301143203-a9d515a09cc2, the version PocketBase builds with), with Go's
    // \x{...} written as \u..., \d as [0-9] (Go's is ASCII) and $ as \z (Go's $ doesn't match before a final newline).
    // Its grouping lets a quoted local part hold no space inside (only at its ends) and join quoted words with dots:
    // "a"@x.com and "a"."b"@x.com are accepted, "a b"@x.com and "a.b"@x.com are not (tests/probe/field-checks-probe.mjs).
    private static readonly Regex EmailRegex = new(
        @"^(((([a-zA-Z]|[0-9]|[!#\$%&'\*\+\-\/=\?\^_`{\|}~]|[\u00A0-\uD7FF\uF900-\uFDCF\uFDF0-\uFFEF])+(\.([a-zA-Z]|[0-9]|[!#\$%&'\*\+\-\/=\?\^_`{\|}~]|[\u00A0-\uD7FF\uF900-\uFDCF\uFDF0-\uFFEF])+)*)|((\x22)((((\x20|\x09)*(\x0d\x0a))?(\x20|\x09)+)?(([\x01-\x08\x0b\x0c\x0e-\x1f\x7f]|\x21|[\x23-\x5b]|[\x5d-\x7e]|[\u00A0-\uD7FF\uF900-\uFDCF\uFDF0-\uFFEF])|(\([\x01-\x09\x0b\x0c\x0d-\x7f]|[\u00A0-\uD7FF\uF900-\uFDCF\uFDF0-\uFFEF]))))*(((\x20|\x09)*(\x0d\x0a))?(\x20|\x09)+)?(\x22)))@((([a-zA-Z]|[0-9]|[\u00A0-\uD7FF\uF900-\uFDCF\uFDF0-\uFFEF])|(([a-zA-Z]|[0-9]|[\u00A0-\uD7FF\uF900-\uFDCF\uFDF0-\uFFEF])([a-zA-Z]|[0-9]|-|\.|_|~|[\u00A0-\uD7FF\uF900-\uFDCF\uFDF0-\uFFEF])*([a-zA-Z]|[0-9]|[\u00A0-\uD7FF\uF900-\uFDCF\uFDF0-\uFFEF])))\.)+(([a-zA-Z]|[\u00A0-\uD7FF\uF900-\uFDCF\uFDF0-\uFFEF])|(([a-zA-Z]|[\u00A0-\uD7FF\uF900-\uFDCF\uFDF0-\uFFEF])([a-zA-Z]|[0-9]|-|_|~|[\u00A0-\uD7FF\uF900-\uFDCF\uFDF0-\uFFEF])*([a-zA-Z]|[\u00A0-\uD7FF\uF900-\uFDCF\uFDF0-\uFFEF])))\.?\z",
        RegexOptions.NonBacktracking | RegexOptions.CultureInvariant);

    private static readonly Regex DnsNameRegex = new(
        @"^([a-zA-Z0-9_]{1}[a-zA-Z0-9_-]{0,62}){1}(\.[a-zA-Z0-9_]{1}[a-zA-Z0-9_-]{0,62})*[\._]?$",
        RegexOptions.NonBacktracking | RegexOptions.CultureInvariant);

    /// <summary>govalidator.IsURL: what PocketBase's is.URL rule accepts.</summary>
    public static bool IsUrl(string s)
    {
        if (s.Length == 0 || Encoding.UTF8.GetByteCount(s) <= 3 || s.EnumerateRunes().Count() >= 2083 || s.StartsWith('.')) return false;
        var parseable = s.Contains(':') && !s.Contains("://") ? "http://" + s : s;
        if (!GoUrlHost(parseable, out var host, out var path)) return false;
        if (host.StartsWith('.')) return false;
        if (host.Length == 0 && path.Length > 0 && !path.Contains('.')) return false;
        return UrlRegex.IsMatch(s);
    }

    /// <summary>
    /// The Host of Go's url.Parse for a value <see cref="IsUrl"/> accepted: the fragment and query cut off, a scheme
    /// (a letter, then letters, digits, "+", "-" or "."), and with "//" after it the authority up to the next "/",
    /// without its user info; "" when there is no authority. Go keeps the host's letter case and its port.
    /// </summary>
    public static string GoUrlParseHost(string s)
    {
        var rest = s;
        var hash = rest.IndexOf('#');
        if (hash >= 0) rest = rest[..hash];
        var i = 0;
        if (rest.Length > 0 && char.IsAsciiLetter(rest[0]))
        {
            while (i < rest.Length && (char.IsAsciiLetterOrDigit(rest[i]) || rest[i] is '+' or '-' or '.')) i++;
            i = i < rest.Length && rest[i] == ':' ? i + 1 : 0;
        }
        var hasScheme = i > 0;
        rest = rest[i..];
        var query = rest.IndexOf('?');
        if (query >= 0) rest = rest[..query];
        // url.Parse reads an authority after a scheme, or without one when the value starts with "//" (not "///")
        if (!rest.StartsWith("//", StringComparison.Ordinal) || (!hasScheme && rest.StartsWith("///", StringComparison.Ordinal))) return "";
        var authority = rest[2..];
        var slash = authority.IndexOf('/');
        if (slash >= 0) authority = authority[..slash];
        var at = authority.LastIndexOf('@');
        return Uri.UnescapeDataString(at >= 0 ? authority[(at + 1)..] : authority);
    }

    /// <summary>Enough of Go's url.Parse to get the host and path, failing where it fails on input the regex would accept.</summary>
    private static bool GoUrlHost(string s, out string host, out string path)
    {
        host = ""; path = "";
        foreach (var c in s) if (c < 0x20 || c == 0x7f) return false;
        for (var i = s.IndexOf('%'); i >= 0; i = s.IndexOf('%', i + 1))
            if (i + 2 >= s.Length || !Uri.IsHexDigit(s[i + 1]) || !Uri.IsHexDigit(s[i + 2])) return false;
        var rest = s;
        var hash = rest.IndexOf('#');
        if (hash >= 0) rest = rest[..hash];
        var query = rest.IndexOf('?');
        if (query >= 0) rest = rest[..query];
        var schemeEnd = rest.IndexOf("://", StringComparison.Ordinal);
        if (schemeEnd >= 0)
        {
            var authority = rest[(schemeEnd + 3)..];
            var slash = authority.IndexOf('/');
            path = slash >= 0 ? authority[slash..] : "";
            authority = slash >= 0 ? authority[..slash] : authority;
            var at = authority.LastIndexOf('@');
            host = at >= 0 ? authority[(at + 1)..] : authority;
            if (host.Contains(' ')) return false;
            var colon = host.StartsWith('[') ? host.IndexOf("]:", StringComparison.Ordinal) + 1 : host.LastIndexOf(':');
            if (colon > 0 && !host[(colon + 1)..].All(char.IsAsciiDigit)) return false;
        }
        else path = rest; // no "://" means no ':' either: IsUrl adds "http://" to anything with a colon
        return true;
    }

    /// <summary>The e-mail format PocketBase accepts for settings and auth forms (govalidator.IsEmail, at most 1,024 characters).</summary>
    public static bool IsEmail(string s) => s.Length <= 1024 && EmailRegex.IsMatch(s);

    /// <summary>govalidator.IsEmail, which ozzo-validation's is.EmailFormat runs: what an email field accepts.</summary>
    public static bool IsEmailFormat(string s) => EmailRegex.IsMatch(s);

    /// <summary>govalidator.IsHost: an IP address or a DNS name.</summary>
    public static bool IsHost(string s) => GoParseIp(s) || (s.Length > 0 && s.Replace(".", "").Length <= 255 && DnsNameRegex.IsMatch(s));

    /// <summary>Go's net.ParseIP: strict dotted IPv4 or IPv6 without a zone.</summary>
    private static bool GoParseIp(string s) => TryParseAddr(s, out _, out var zone) && zone.Length == 0;

    /// <summary>netip.ParseAddr, or netip.ParsePrefix when the value has a "/": PocketBase's check for superuserIPs and excludedIPs.</summary>
    public static bool IsIpOrSubnet(string s) => s.Contains('/') ? TryParsePrefix(s, out _, out _) : TryParseAddr(s, out _, out _);

    /// <summary>netip.ParseAddr: IPv4 as four decimal parts without leading zeros, or IPv6 with an optional zone.</summary>
    public static bool TryParseAddr(string s, out IPAddress address, out string zone)
    {
        address = IPAddress.None; zone = "";
        if (s.Length == 0) return false;
        if (!s.Contains(':')) return TryParseIpv4(s, out address);
        var pct = s.IndexOf('%');
        var main = pct >= 0 ? s[..pct] : s;
        if (pct >= 0) { zone = s[(pct + 1)..]; if (zone.Length == 0) return false; }
        foreach (var c in main)
            if (!(char.IsAsciiHexDigit(c) || c is ':' or '.')) return false;
        if (!IPAddress.TryParse(main, out var parsed) || parsed.AddressFamily != AddressFamily.InterNetworkV6) return false;
        address = parsed;
        return true;
    }

    private static bool TryParseIpv4(string s, out IPAddress address)
    {
        address = IPAddress.None;
        var parts = s.Split('.');
        if (parts.Length != 4) return false;
        var bytes = new byte[4];
        for (var i = 0; i < 4; i++)
        {
            var p = parts[i];
            if (p.Length is 0 or > 3 || !p.All(char.IsAsciiDigit) || (p.Length > 1 && p[0] == '0')) return false;
            var v = int.Parse(p, CultureInfo.InvariantCulture);
            if (v > 255) return false;
            bytes[i] = (byte)v;
        }
        address = new IPAddress(bytes);
        return true;
    }

    /// <summary>netip.ParsePrefix: an address without a zone, "/", then decimal bits without leading zeros.</summary>
    public static bool TryParsePrefix(string s, out IPAddress network, out int bits)
    {
        network = IPAddress.None; bits = 0;
        var slash = s.LastIndexOf('/');
        if (slash < 0) return false;
        var bitsText = s[(slash + 1)..];
        if (bitsText.Length is 0 or > 3 || !bitsText.All(char.IsAsciiDigit) || (bitsText.Length > 1 && bitsText[0] == '0')) return false;
        if (!TryParseAddr(s[..slash], out network, out var zone) || zone.Length > 0) return false;
        bits = int.Parse(bitsText, CultureInfo.InvariantCulture);
        return bits <= (network.AddressFamily == AddressFamily.InterNetwork ? 32 : 128);
    }

    /// <summary>True when the address equals the entry or lies inside it (entries are addresses or CIDR prefixes).</summary>
    public static bool IpMatches(IPAddress ip, string entry)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        IPAddress net;
        int bits;
        if (entry.Contains('/')) { if (!TryParsePrefix(entry, out net, out bits)) return false; }
        else
        {
            if (!TryParseAddr(entry, out net, out _)) return false;
            bits = net.AddressFamily == AddressFamily.InterNetwork ? 32 : 128;
        }
        if (net.IsIPv4MappedToIPv6) net = net.MapToIPv4();
        if (net.AddressFamily != ip.AddressFamily) return false;
        Span<byte> a = stackalloc byte[16], b = stackalloc byte[16];
        ip.TryWriteBytes(a, out var len);
        net.TryWriteBytes(b, out _);
        for (var i = 0; i < len && bits > 0; i++, bits -= 8)
        {
            var mask = bits >= 8 ? 0xFF : (byte)(0xFF << (8 - bits));
            if ((a[i] & mask) != (b[i] & mask)) return false;
        }
        return true;
    }

    /// <summary>netip.Addr.StringExpanded: IPv4 dotted, IPv6 as eight 4-digit groups (PocketBase logs userIP this way).</summary>
    public static string Expanded(IPAddress ip, string zone = "")
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (ip.AddressFamily == AddressFamily.InterNetwork) return ip.ToString();
        Span<byte> b = stackalloc byte[16];
        ip.TryWriteBytes(b, out _);
        var sb = new StringBuilder(39 + zone.Length + 1);
        for (var i = 0; i < 16; i += 2)
        {
            if (i > 0) sb.Append(':');
            sb.Append(b[i].ToString("x2", CultureInfo.InvariantCulture)).Append(b[i + 1].ToString("x2", CultureInfo.InvariantCulture));
        }
        if (zone.Length > 0) sb.Append('%').Append(zone);
        return sb.ToString();
    }

    /// <summary>PocketBase's inflector.Sentenize: capitalise the first letter and end with a full stop.</summary>
    public static string Sentenize(string s)
    {
        s = s.Trim();
        if (s.Length == 0) return s;
        s = char.ToUpperInvariant(s[0]) + s[1..];
        return s[^1] is '.' or '?' or '!' ? s : s + ".";
    }

    /// <summary>Length in Unicode code points, as Go's utf8.RuneCountInString (ozzo's Length rule).</summary>
    public static int RuneLength(string s) => s.EnumerateRunes().Count();
}
