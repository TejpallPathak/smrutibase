using System.Globalization;
using System.Text;

namespace SmrutiBase.GoHttp;

/// <summary>
/// Go's http.Header (a map of canonical keys to value lists) with its key and value checks. Keys keep the order they
/// were added in (Go's map order is random). Keys and values are byte strings.
/// </summary>
internal sealed class GoHeader
{
    readonly OrderedDictionary<string, List<string>> _map = new(StringComparer.Ordinal);

    public int Count => _map.Count;

    public IEnumerable<KeyValuePair<string, List<string>>> Entries => _map;

    public IEnumerable<string> Keys => _map.Keys;

    /// <summary>Header.Add: the key canonicalized.</summary>
    public void Add(string key, string value) => AddRaw(CanonicalKey(key), value);

    /// <summary>MIMEHeader's add with a key that is already as it should be stored.</summary>
    public void AddRaw(string key, string value)
    {
        if (_map.TryGetValue(key, out var list)) list.Add(value);
        else _map[key] = [value];
    }

    public void Set(string key, string value) => _map[CanonicalKey(key)] = [value];

    /// <summary>Header.Get: the first value, or "".</summary>
    public string Get(string key) => _map.TryGetValue(CanonicalKey(key), out var list) && list.Count > 0 ? list[0] : "";

    /// <summary>Header's own `has`: the key exactly as given.</summary>
    public bool Has(string key) => _map.ContainsKey(key);

    public List<string>? Values(string key) => _map.TryGetValue(key, out var list) ? list : null;

    public void Del(string key) => _map.Remove(CanonicalKey(key));

    public void SetValues(string key, List<string> values) => _map[key] = values;

    public GoHeader Clone()
    {
        var h = new GoHeader();
        foreach (var (k, v) in _map) h._map[k] = [.. v];
        return h;
    }

    // ---- the checks ----------------------------------------------------------------------------------------------------

    /// <summary>httpguts' token characters (RFC 7230 tchar).</summary>
    public static bool IsTokenChar(char c)
    {
        if (c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9') return true;
        return c is '!' or '#' or '$' or '%' or '&' or '\'' or '*' or '+' or '-' or '.' or '^' or '_' or '`' or '|' or '~';
    }

    /// <summary>httpguts.ValidHeaderFieldName.</summary>
    public static bool ValidFieldName(string v)
    {
        if (v.Length == 0) return false;
        foreach (var c in v)
            if (!IsTokenChar(c)) return false;
        return true;
    }

    /// <summary>httpguts.ValidHeaderFieldValue: no control character but space and tab.</summary>
    public static bool ValidFieldValue(string v)
    {
        foreach (var c in v)
            if ((c < ' ' && c != '\t') || c == 0x7f) return false;
        return true;
    }

    /// <summary>textproto's validHeaderValueByte.</summary>
    static bool ValidValueByte(char c) => !((c < ' ' && c != '\t') || c == 0x7f);

    /// <summary>textproto.CanonicalMIMEHeaderKey: unchanged when any byte isn't a token character.</summary>
    public static string CanonicalKey(string s)
    {
        var upper = true;
        foreach (var c in s)
        {
            if (!IsTokenChar(c)) return s;
            if (upper && c is >= 'a' and <= 'z') return Canonicalize(s);
            if (!upper && c is >= 'A' and <= 'Z') return Canonicalize(s);
            upper = c == '-';
        }
        return s;
    }

    // textproto's canonicalMIMEHeaderKey: a key with any byte that isn't a token character (a space included) is
    // returned as it is, so the quick check above can't be trusted with the rest of the key.
    static string Canonicalize(string s)
    {
        foreach (var c in s)
            if (!IsTokenChar(c)) return s;
        var chars = s.ToCharArray();
        var upper = true;
        for (var i = 0; i < chars.Length; i++)
        {
            var c = chars[i];
            if (upper && c is >= 'a' and <= 'z') c = (char)(c - 32);
            else if (!upper && c is >= 'A' and <= 'Z') c = (char)(c + 32);
            chars[i] = c;
            upper = c == '-';
        }
        return new string(chars);
    }

    /// <summary>textproto's canonicalMIMEHeaderKey for a received key: a key with a space is kept as it is.</summary>
    static bool TryReceivedKey(string k, out string key)
    {
        key = k;
        if (k.Length == 0) return false;
        var noCanon = false;
        foreach (var c in k)
        {
            if (IsTokenChar(c)) continue;
            if (c == ' ')
            {
                noCanon = true;
                continue;
            }
            return false;
        }
        if (!noCanon) key = Canonicalize(k);
        return true;
    }

    /// <summary>httpguts.HeaderValuesContainsToken.</summary>
    public static bool ValuesContainToken(List<string>? values, string token)
    {
        if (values is null) return false;
        foreach (var v in values)
            foreach (var part in v.Split(','))
                if (string.Equals(part.Trim(' ', '\t'), token, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    /// <summary>textproto's readMIMEHeader (the header of a response or the trailer after a chunked body).</summary>
    /// <param name="r">The reader.</param>
    /// <param name="ct">Ends the read.</param>
    /// <param name="maxMemory">readMIMEHeader's limits, which mime/multipart sets: "message too large" past them.</param>
    /// <param name="maxHeaders">How many header lines there may be.</param>
    public static async ValueTask<GoHeader> ReadMimeHeaderAsync(GoBufReader r, CancellationToken ct, long maxMemory = long.MaxValue, long maxHeaders = long.MaxValue)
    {
        const int mapEntryOverhead = 200;
        if (maxMemory < 0) throw new GoNetError("message too large");
        var m = new GoHeader();
        var first = await r.PeekByteAsync(ct);
        if (first is ' ' or '\t')
        {
            var line = await r.ReadLineAsync(80, ct) ?? throw GoNetError.Eof();
            throw new GoNetError("malformed MIME header initial line: " + GoStr.Quote(line));
        }
        while (true)
        {
            var kv = await ReadContinuedLineAsync(r, ct, maxMemory);
            if (kv.Length == 0) return m;
            var colon = kv.IndexOf(':');
            if (colon < 0 || !TryReceivedKey(kv[..colon], out var key))
                throw new GoNetError("malformed MIME header line: " + GoStr.Quote(kv));
            var v = kv[(colon + 1)..];
            foreach (var c in v)
                if (!ValidValueByte(c)) throw new GoNetError("malformed MIME header line: " + GoStr.Quote(kv));
            if (--maxHeaders < 0) throw new GoNetError("message too large");
            v = v.TrimStart(' ', '\t');
            if (!m.Has(key)) maxMemory -= key.Length + mapEntryOverhead;
            maxMemory -= v.Length;
            if (maxMemory < 0) throw new GoNetError("message too large");
            m.AddRaw(key, v);
        }
    }

    /// <summary>textproto's readContinuedLineSlice with mustHaveFieldNameColon.</summary>
    static async ValueTask<string> ReadContinuedLineAsync(GoBufReader r, CancellationToken ct, long limit = long.MaxValue)
    {
        var line = await r.ReadLineAsync(limit, ct) ?? throw GoNetError.Eof();
        if (line.Length == 0) return line;
        if (!line.Contains(':')) throw new GoNetError("malformed MIME header: missing colon: " + GoStr.Quote(line));
        var sb = new StringBuilder(Trim(line));
        limit -= sb.Length;
        while (await SkipSpaceAsync(r, ct) > 0)
        {
            sb.Append(' ');
            if (sb.Length >= limit) throw new GoNetError("message too large");
            var next = await r.ReadLineAsync(limit - sb.Length, ct);
            if (next is null) break;
            sb.Append(Trim(next));
        }
        return sb.ToString();
    }

    static async ValueTask<int> SkipSpaceAsync(GoBufReader r, CancellationToken ct)
    {
        var n = 0;
        while (true)
        {
            var c = await r.PeekByteQuietlyAsync(ct);
            if (c is not (' ' or '\t')) return n;
            await r.ReadByteAsync(ct);
            n++;
        }
    }

    static string Trim(string s) => s.Trim(' ', '\t');
}

/// <summary>http.Cookie with Go's Set-Cookie parsing, String and Valid. Strings are byte strings.</summary>
internal sealed class GoCookie
{
    public string Name = "", Value = "", Path = "", Domain = "", RawExpires = "", Raw = "";
    public bool Quoted, Secure, HttpOnly, Partitioned;
    public GoTime Expires = GoTime.Utc(GoInstant.Zero);
    public long MaxAge, SameSite;
    public List<string> Unparsed = [];

    /// <summary>The Set-Cookie headers of a response as Response.Cookies reads them (invalid lines are left out).</summary>
    public static List<GoCookie> ReadSetCookies(GoHeader h)
    {
        var cookies = new List<GoCookie>();
        foreach (var line in h.Values("Set-Cookie") ?? [])
            if (ParseSetCookie(line) is { } c) cookies.Add(c);
        return cookies;
    }

    /// <summary>http.ParseSetCookie, or null where it returns an error.</summary>
    public static GoCookie? ParseSetCookie(string line)
    {
        var parts = GoStr.TrimString(line).Split(';');
        if (parts.Length == 1 && parts[0].Length == 0) return null;
        parts[0] = GoStr.TrimString(parts[0]);
        var eq = parts[0].IndexOf('=');
        if (eq < 0) return null;
        var name = GoStr.TrimString(parts[0][..eq]);
        if (!IsNameValid(name)) return null;
        if (!ParseValue(parts[0][(eq + 1)..], true, out var value, out var quoted)) return null;
        var c = new GoCookie { Name = name, Value = value, Quoted = quoted, Raw = line };
        for (var i = 1; i < parts.Length; i++)
        {
            parts[i] = GoStr.TrimString(parts[i]);
            if (parts[i].Length == 0) continue;
            var cut = parts[i].IndexOf('=');
            var attr = cut < 0 ? parts[i] : parts[i][..cut];
            var val = cut < 0 ? "" : parts[i][(cut + 1)..];
            if (!GoStr.TryAsciiLower(attr, out var lowerAttr)) continue;
            if (!ParseValue(val, false, out val, out _))
            {
                c.Unparsed.Add(parts[i]);
                continue;
            }
            switch (lowerAttr)
            {
                case "samesite":
                    c.SameSite = !GoStr.TryAsciiLower(val, out var lowerVal) ? 1 : lowerVal switch
                    {
                        "lax" => 2,
                        "strict" => 3,
                        "none" => 4,
                        _ => 1,
                    };
                    continue;
                case "secure":
                    c.Secure = true;
                    continue;
                case "httponly":
                    c.HttpOnly = true;
                    continue;
                case "domain":
                    c.Domain = val;
                    continue;
                case "max-age":
                    if (!GoHttpText.Atoi(val, out var secs) || (secs != 0 && val[0] == '0')) break;
                    c.MaxAge = secs <= 0 ? -1 : secs;
                    continue;
                case "expires":
                    c.RawExpires = val;
                    if (!GoTime.TryParse("Mon, 02 Jan 2006 15:04:05 MST", val, out var t) &&
                        !GoTime.TryParse("Mon, 02-Jan-2006 15:04:05 MST", val, out t))
                    {
                        c.Expires = GoTime.Utc(GoInstant.Zero);
                        break;
                    }
                    c.Expires = GoTime.Utc(t.Instant);
                    continue;
                case "path":
                    c.Path = val;
                    continue;
                case "partitioned":
                    c.Partitioned = true;
                    continue;
            }
            c.Unparsed.Add(parts[i]);
        }
        return c;
    }

    /// <summary>
    /// Go's readCookies: the cookies of a request's Cookie header lines (all of them, or those named
    /// <paramref name="filter"/>); pairs with an invalid name or value are left out, and more than 3,000 pairs give none.
    /// </summary>
    public static List<GoCookie> ReadCookies(IReadOnlyList<string> lines, string filter)
    {
        var cookies = new List<GoCookie>();
        if (lines.Count == 0) return cookies;
        var count = 0;
        foreach (var line in lines) count += line.Count(ch => ch == ';') + 1;
        if (count > 3000) return cookies;
        foreach (var raw in lines)
        {
            var line = GoStr.TrimString(raw);
            while (line.Length > 0)
            {
                var semi = line.IndexOf(';');
                var part = semi < 0 ? line : line[..semi];
                line = semi < 0 ? "" : line[(semi + 1)..];
                part = GoStr.TrimString(part);
                if (part.Length == 0) continue;
                var eq = part.IndexOf('=');
                var name = GoStr.TrimString(eq < 0 ? part : part[..eq]);
                if (!IsNameValid(name)) continue;
                if (filter.Length > 0 && filter != name) continue;
                if (!ParseValue(eq < 0 ? "" : part[(eq + 1)..], true, out var value, out var quoted)) continue;
                cookies.Add(new GoCookie { Name = name, Value = value, Quoted = quoted });
            }
        }
        return cookies;
    }

    /// <summary>What Request.AddCookie adds to the Cookie header: the name and value sanitized, as name=value.</summary>
    public string RequestPair() => Name.Replace('\n', '-').Replace('\r', '-') + "=" + SanitizeValue(Value, Quoted);

    static bool IsNameValid(string raw)
    {
        if (raw.Length == 0) return false;
        foreach (var c in raw)
            if (!GoHeader.IsTokenChar(c)) return false;
        return true;
    }

    static bool ValidValueByte(char b) => b is >= (char)0x20 and < (char)0x7f && b is not ('"' or ';' or '\\');

    static bool ValidPathByte(char b) => b is >= (char)0x20 and < (char)0x7f && b != ';';

    static bool ParseValue(string raw, bool allowDoubleQuote, out string value, out bool quoted)
    {
        quoted = false;
        if (allowDoubleQuote && raw.Length > 1 && raw[0] == '"' && raw[^1] == '"')
        {
            raw = raw[1..^1];
            quoted = true;
        }
        value = "";
        foreach (var c in raw)
            if (!ValidValueByte(c)) return false;
        value = raw;
        return true;
    }

    // Unix seconds of 1601-01-01, the first year a cookie's Expires may be in
    const long Year1601 = -11644473600;

    static bool ValidExpires(GoTime t) => t.Instant.Sec >= Year1601;

    /// <summary>Cookie.String: the Set-Cookie value (invalid bytes dropped, as Go drops them with a log line).</summary>
    public override string ToString()
    {
        if (!IsNameValid(Name)) return "";
        var b = new StringBuilder();
        b.Append(Name).Append('=').Append(SanitizeValue(Value, Quoted));
        if (Path.Length > 0) b.Append("; Path=").Append(Sanitize(Path, ValidPathByte));
        if (Domain.Length > 0 && ValidDomain(Domain)) b.Append("; Domain=").Append(Domain[0] == '.' ? Domain[1..] : Domain);
        if (ValidExpires(Expires) && Expires.Instant.Sec < 253402300800)
            b.Append("; Expires=").Append(Expires.Instant.ToDateTime().ToString("ddd, dd MMM yyyy HH:mm:ss 'GMT'", CultureInfo.InvariantCulture));
        if (MaxAge > 0) b.Append("; Max-Age=").Append(MaxAge.ToString(CultureInfo.InvariantCulture));
        else if (MaxAge < 0) b.Append("; Max-Age=0");
        if (HttpOnly) b.Append("; HttpOnly");
        if (Secure) b.Append("; Secure");
        switch (SameSite)
        {
            case 4: b.Append("; SameSite=None"); break;
            case 2: b.Append("; SameSite=Lax"); break;
            case 3: b.Append("; SameSite=Strict"); break;
        }
        if (Partitioned) b.Append("; Partitioned");
        return b.ToString();
    }

    static string Sanitize(string v, Func<char, bool> valid)
    {
        foreach (var c in v)
            if (!valid(c)) return string.Concat(v.Where(valid));
        return v;
    }

    static string SanitizeValue(string v, bool quoted)
    {
        v = Sanitize(v, ValidValueByte);
        return v.Contains(' ') || v.Contains(',') || quoted ? "\"" + v + "\"" : v;
    }

    /// <summary>Cookie.Valid: null, or Go's error.</summary>
    public GoNetError? Valid()
    {
        if (!IsNameValid(Name)) return new GoNetError("http: invalid Cookie.Name");
        if (!Expires.Instant.IsZero && !ValidExpires(Expires)) return new GoNetError("http: invalid Cookie.Expires");
        foreach (var c in Value)
            if (!ValidValueByte(c)) return new GoNetError("http: invalid byte " + QuoteByte(c) + " in Cookie.Value");
        foreach (var c in Path)
            if (!ValidPathByte(c)) return new GoNetError("http: invalid byte " + QuoteByte(c) + " in Cookie.Path");
        if (Domain.Length > 0 && !ValidDomain(Domain)) return new GoNetError("http: invalid Cookie.Domain");
        if (Partitioned && !Secure) return new GoNetError("http: partitioned cookies must be set with Secure");
        return null;
    }

    /// <summary>Go's %q of a byte: a quoted rune literal (strconv.QuoteRune), as UTF-8 bytes.</summary>
    static string QuoteByte(char b)
    {
        string body = b switch
        {
            '\a' => "\\a",
            '\b' => "\\b",
            '\f' => "\\f",
            '\n' => "\\n",
            '\r' => "\\r",
            '\t' => "\\t",
            '\v' => "\\v",
            '\\' => "\\\\",
            '\'' => "\\'",
            < ' ' or (char)0x7f => "\\x" + ((int)b).ToString("x2", CultureInfo.InvariantCulture),
            >= (char)0x80 and <= (char)0xa0 or (char)0xad => "\\u" + ((int)b).ToString("x4", CultureInfo.InvariantCulture),
            _ => GoStr.FromText(b.ToString()),
        };
        return "'" + body + "'";
    }

    static bool ValidDomain(string v)
    {
        if (IsDomainName(v)) return true;
        return !v.Contains(':') && NetIp.TryParse(v, out _);
    }

    static bool IsDomainName(string s)
    {
        if (s.Length is 0 or > 255) return false;
        if (s[0] == '.') s = s[1..];
        var last = '.';
        var ok = false;
        var partlen = 0;
        foreach (var c in s)
        {
            if (c is >= 'a' and <= 'z' or >= 'A' and <= 'Z')
            {
                ok = true;
                partlen++;
            }
            else if (c is >= '0' and <= '9') partlen++;
            else if (c == '-')
            {
                if (last == '.') return false;
                partlen++;
            }
            else if (c == '.')
            {
                if (last is '.' or '-') return false;
                if (partlen is > 63 or 0) return false;
                partlen = 0;
            }
            else return false;
            last = c;
        }
        if (last == '-' || partlen > 63) return false;
        return ok;
    }
}
