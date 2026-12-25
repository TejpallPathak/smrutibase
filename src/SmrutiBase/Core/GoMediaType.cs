using System.Text;
using SmrutiBase.GoHttp;

namespace SmrutiBase;

/// <summary>
/// Go's <c>mime.ParseMediaType</c> and <c>mime.FormatMediaType</c> (Go 1.27, with internal/mediatype): what
/// PocketBase's blob writer normalizes a given content type with. Error texts are Go's. A request's own headers
/// (its Content-Type and a form part's Content-Disposition) are read with <see cref="Parse"/> and
/// <see cref="ParseParams"/> instead, as net/http and mime/multipart read them: only the parameters asked for, and
/// without joining RFC 2231's numbered pieces.
/// </summary>
internal static class GoMediaType
{
    /// <summary>mime.ParseMediaType: the lower-cased media type and its parameters, or Go's error text.</summary>
    public static bool TryParse(string v, out string mediaType, out Dictionary<string, string> parameters, out string? error)
    {
        parameters = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!Parse(v, out mediaType, out var rest, out error)) return false;

        Dictionary<string, Dictionary<string, string>>? continuation = null;
        while (rest.Length > 0)
        {
            if (!NextParam(rest, out var key, out var value, out var after))
            {
                error = InvalidParameter;
                parameters = [];
                return false;
            }
            if (key.Length == 0) break;
            var pmap = parameters;
            var star = key.IndexOf('*');
            if (star >= 0)
            {
                var baseName = key[..star];
                continuation ??= new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
                if (!continuation.TryGetValue(baseName, out pmap!)) continuation[baseName] = pmap = new Dictionary<string, string>(StringComparer.Ordinal);
            }
            if (pmap.TryGetValue(key, out var existing) && existing != value)
            {
                mediaType = "";
                parameters = [];
                error = "mime: duplicate parameter name";
                return false;
            }
            pmap[key] = value;
            rest = after;
        }

        if (continuation is not null)
        {
            foreach (var (key, pieces) in continuation)
            {
                if (pieces.TryGetValue(key + "*", out var single))
                {
                    if (DecodeExtValue(single) is { } dec) parameters[key] = dec;
                    continue;
                }
                var buf = new StringBuilder();
                var valid = false;
                for (var n = 0; ; n++)
                {
                    var simple = key + "*" + n.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    if (pieces.TryGetValue(simple, out var piece))
                    {
                        valid = true;
                        buf.Append(piece);
                        continue;
                    }
                    if (!pieces.TryGetValue(simple + "*", out piece)) break;
                    valid = true;
                    if (n == 0)
                    {
                        if (DecodeExtValue(piece) is { } dec) buf.Append(dec);
                    }
                    else buf.Append(PercentHexUnescape(piece) ?? "");
                }
                if (valid) parameters[key] = buf.ToString();
            }
        }
        return true;
    }

    /// <summary>internal/mediatype's Parse: the lower-cased type before the first ";" and the unread parameters after it.</summary>
    public static bool Parse(string v, out string mediaType, out string parameters, out string? error)
    {
        var semi = v.IndexOf(';');
        mediaType = (semi < 0 ? v : v[..semi]).ToLowerInvariant().Trim();
        parameters = semi < 0 ? "" : v[semi..];
        error = CheckMediaTypeDisposition(mediaType);
        if (error is null) return true;
        mediaType = parameters = "";
        return false;
    }

    /// <summary>A parameter to read with <see cref="ParseParams"/> (internal/mediatype's Param).</summary>
    public sealed class Param(string name, bool allowExt = false)
    {
        public string Name => name;
        /// <summary>Whether <c>name*=charset'language'value</c> is read too; it then wins over the plain one.</summary>
        public bool AllowExt => allowExt;
        public bool IsSet;
        public string Value = "";
        internal bool ExtIsSet;
        internal string ExtValue = "";
    }

    /// <summary>internal/mediatype's ParseParams: fills the wanted parameters, checks the others' syntax; Go's error or null.</summary>
    public static string? ParseParams(string v, params ReadOnlySpan<Param> wanted)
    {
        while (v.Length > 0)
        {
            if (!NextParam(v, out var name, out var value, out var rest)) return InvalidParameter;
            if (name.Length == 0) break;
            v = rest;
            var ext = name.EndsWith('*');
            if (ext) name = name[..^1];
            foreach (var p in wanted)
            {
                if (p.Name != name) continue;
                if (ext)
                {
                    if (!p.AllowExt) break;
                    if (p.ExtIsSet && p.ExtValue != value) return InvalidParameter;
                    (p.ExtValue, p.ExtIsSet) = (value, true);
                    break;
                }
                if (p.IsSet && p.Value != value) return InvalidParameter;
                (p.Value, p.IsSet) = (value, true);
                break;
            }
        }
        foreach (var p in wanted)
            if (p.ExtIsSet && DecodeExtValue(p.ExtValue) is { } decoded) (p.Value, p.IsSet) = (decoded, true);
        return null;
    }

    private const string InvalidParameter = "mime: invalid media parameter";

    /// <summary>mime.FormatMediaType: "" when the type or a parameter name isn't a token.</summary>
    public static string Format(string t, IReadOnlyDictionary<string, string> param)
    {
        var b = new StringBuilder();
        var slash = t.IndexOf('/');
        if (slash < 0)
        {
            if (!IsToken(t)) return "";
            b.Append(t.ToLowerInvariant());
        }
        else
        {
            string major = t[..slash], sub = t[(slash + 1)..];
            if (!IsToken(major) || !IsToken(sub)) return "";
            b.Append(major.ToLowerInvariant()).Append('/').Append(sub.ToLowerInvariant());
        }
        foreach (var attribute in param.Keys.Order(GoOs.StringOrder))
        {
            var value = param[attribute];
            b.Append("; ");
            if (!IsToken(attribute)) return "";
            b.Append(attribute.ToLowerInvariant());
            var needEnc = NeedsEncoding(value);
            if (needEnc) b.Append('*');
            b.Append('=');
            if (needEnc)
            {
                b.Append("utf-8''");
                foreach (var ch in Encoding.UTF8.GetBytes(value))
                {
                    if (ch <= ' ' || ch >= 0x7F || ch is (byte)'*' or (byte)'\'' or (byte)'%' || IsTSpecial((char)ch))
                        b.Append('%').Append("0123456789ABCDEF"[ch >> 4]).Append("0123456789ABCDEF"[ch & 0x0F]);
                    else b.Append((char)ch);
                }
                continue;
            }
            if (IsToken(value))
            {
                b.Append(value);
                continue;
            }
            b.Append('"');
            foreach (var c in value)
            {
                if (c is '"' or '\\') b.Append('\\');
                b.Append(c);
            }
            b.Append('"');
        }
        return b.ToString();
    }

    private static bool NeedsEncoding(string s)
    {
        foreach (var r in s.EnumerateRunes())
            if ((r.Value < ' ' || r.Value > '~') && r.Value != '\t') return true;
        return false;
    }

    private static string? CheckMediaTypeDisposition(string s)
    {
        var (typ, rest) = ConsumeToken(s);
        if (typ.Length == 0) return "mime: no media type";
        if (rest.Length == 0) return null;
        if (!rest.StartsWith('/')) return "mime: expected slash after first token";
        var (subtype, after) = ConsumeToken(rest[1..]);
        if (subtype.Length == 0) return "mime: expected token after slash";
        return after.Length > 0 ? "mime: unexpected content after media subtype" : null;
    }

    private static bool NextParam(string parameters, out string key, out string value, out string rest)
    {
        key = value = rest = "";
        var v = parameters.TrimStart();
        if (v.Length == 0) return true;
        (key, value, rest) = ConsumeMediaParam(v);
        if (key.Length == 0)
        {
            if (rest.Trim() == ";") return true;
            return false;
        }
        return true;
    }

    private static (string Param, string Value, string Remain) ConsumeMediaParam(string v)
    {
        var rest = v.TrimStart();
        if (!rest.StartsWith(';')) return ("", "", v);
        rest = rest[1..].TrimStart();
        var (param, after) = ConsumeToken(rest);
        param = param.ToLowerInvariant();
        if (param.Length == 0) return ("", "", v);
        rest = after.TrimStart();
        if (!rest.StartsWith('=')) return ("", "", v);
        rest = rest[1..].TrimStart();
        var (value, rest2) = ConsumeValue(rest);
        if (value.Length == 0 && rest2 == rest) return ("", "", v);
        return (param, value, rest2);
    }

    private static (string Token, string Remain) ConsumeToken(string v)
    {
        for (var i = 0; i < v.Length; i++)
            if (!IsTokenChar(v[i])) return (v[..i], v[i..]);
        return (v, "");
    }

    private static (string Value, string Remain) ConsumeValue(string v)
    {
        if (v.Length == 0) return ("", "");
        if (v[0] != '"') return ConsumeToken(v);
        var buffer = new StringBuilder();
        var hasEscape = false;
        for (var i = 1; i < v.Length; i++)
        {
            var r = v[i];
            if (r == '"') return (hasEscape ? buffer.ToString() : v[1..i], v[(i + 1)..]);
            if (r == '\\' && i + 1 < v.Length && IsTSpecial(v[i + 1]))
            {
                if (!hasEscape)
                {
                    buffer.Append(v, 1, i - 1);
                    hasEscape = true;
                }
                buffer.Append(v[i + 1]);
                i++;
                continue;
            }
            if (r is '\r' or '\n') return ("", v);
            if (hasEscape) buffer.Append(r);
        }
        return ("", v);
    }

    private static string? DecodeExtValue(string v)
    {
        var q = v.IndexOf('\'');
        if (q < 0) return null;
        var charset = v[..q].ToLowerInvariant();
        var rest = v[(q + 1)..];
        var q2 = rest.IndexOf('\'');
        if (q2 < 0) return null;
        if (charset is not ("us-ascii" or "utf-8")) return null;
        return PercentHexUnescape(rest[(q2 + 1)..]);
    }

    // Percent escapes decoded to bytes; the result is the text a Go string of those bytes shows.
    private static string? PercentHexUnescape(string s)
    {
        if (!s.Contains('%')) return s;
        var bytes = new List<byte>(s.Length);
        for (var i = 0; i < s.Length;)
        {
            if (s[i] != '%')
            {
                bytes.AddRange(Encoding.UTF8.GetBytes(s[i].ToString()));
                i++;
                continue;
            }
            if (i + 2 >= s.Length || !char.IsAsciiHexDigit(s[i + 1]) || !char.IsAsciiHexDigit(s[i + 2])) return null;
            bytes.Add(Convert.ToByte(s.Substring(i + 1, 2), 16));
            i += 3;
        }
        return GoStr.ToText(GoStr.FromBytes([.. bytes]));
    }

    private static bool IsTSpecial(char c) => c is '(' or ')' or '<' or '>' or '@' or ',' or ';' or ':' or '\\' or '"' or '/' or '[' or ']' or '?' or '=';

    private static bool IsTokenChar(char c) => c < 0x80 && (char.IsAsciiLetterOrDigit(c) ||
        c is '!' or '#' or '$' or '%' or '&' or '\'' or '*' or '+' or '-' or '.' or '^' or '_' or '`' or '{' or '|' or '}' or '~');

    private static bool IsToken(string s)
    {
        if (s.Length == 0) return false;
        foreach (var c in s)
            if (!IsTokenChar(c)) return false;
        return true;
    }
}
