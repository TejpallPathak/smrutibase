using System.Globalization;
using System.Numerics;
using System.Text;

namespace SmrutiBase.Jsvm.Template;

/// <summary>strconv's quoting and unquoting (quote.go), as the template parser and fmt's %q use them.</summary>
internal static class GoQuote
{
    const string LowerHex = "0123456789abcdef";

    /// <summary>strconv.Quote.</summary>
    public static string Quote(string s) => GoJsonV1.QuoteBytes(Encoding.UTF8.GetBytes(s));

    /// <summary>strconv.QuoteToASCII.</summary>
    public static string QuoteToAscii(string s)
    {
        var sb = new StringBuilder(s.Length + 2).Append('"');
        foreach (var r in s.EnumerateRunes()) AppendEscapedRune(sb, r.Value, '"', asciiOnly: true);
        return sb.Append('"').ToString();
    }

    /// <summary>strconv.QuoteRune, or QuoteRuneToASCII.</summary>
    public static string QuoteRune(int r, bool asciiOnly)
    {
        if (r is < 0 or > 0x10FFFF || r is >= 0xD800 and <= 0xDFFF) r = 0xFFFD;
        var sb = new StringBuilder("'");
        AppendEscapedRune(sb, r, '\'', asciiOnly);
        return sb.Append('\'').ToString();
    }

    static void AppendEscapedRune(StringBuilder sb, int r, char quote, bool asciiOnly)
    {
        if (r == quote || r == '\\')
        {
            sb.Append('\\').Append((char)r);
            return;
        }
        if (asciiOnly)
        {
            if (r < 0x80 && IsPrint(r))
            {
                sb.Append((char)r);
                return;
            }
        }
        else if (IsPrint(r))
        {
            sb.Append(char.ConvertFromUtf32(r));
            return;
        }
        switch (r)
        {
            case '\a': sb.Append("\\a"); return;
            case '\b': sb.Append("\\b"); return;
            case '\f': sb.Append("\\f"); return;
            case '\n': sb.Append("\\n"); return;
            case '\r': sb.Append("\\r"); return;
            case '\t': sb.Append("\\t"); return;
            case '\v': sb.Append("\\v"); return;
        }
        if (r < ' ' || r == 0x7F)
        {
            sb.Append("\\x").Append(LowerHex[(r >> 4) & 0xF]).Append(LowerHex[r & 0xF]);
            return;
        }
        if (r is > 0x10FFFF or (>= 0xD800 and <= 0xDFFF)) r = 0xFFFD;
        if (r < 0x10000)
        {
            sb.Append("\\u");
            for (var s = 12; s >= 0; s -= 4) sb.Append(LowerHex[(r >> s) & 0xF]);
        }
        else
        {
            sb.Append("\\U");
            for (var s = 28; s >= 0; s -= 4) sb.Append(LowerHex[(r >> s) & 0xF]);
        }
    }

    /// <summary>strconv.CanBackquote.</summary>
    public static bool CanBackquote(string s)
    {
        foreach (var r in s.EnumerateRunes())
        {
            if (r.Value >= 0x80)
            {
                if (r.Value == 0xFEFF) return false;
                continue;
            }
            if (r.Value < ' ' && r.Value != '\t' || r.Value == '`' || r.Value == 0x7F) return false;
        }
        return true;
    }

    /// <summary>The first n runes of s (fmt's precision on a string).</summary>
    public static string TruncateRunes(string s, int n)
    {
        var i = 0;
        foreach (var r in s.EnumerateRunes())
        {
            if (n-- == 0) return s[..i];
            i += r.Utf16SequenceLength;
        }
        return s;
    }

    /// <summary>strconv.IsPrint (unicode.IsPrint).</summary>
    public static bool IsPrint(int r) => GoRegexp.GoUnicode.IsPrint(r);

    /// <summary>unicode.IsSpace.</summary>
    public static bool IsGoSpace(int r) => GoRegexp.GoUnicode.IsSpace(r);

    /// <summary>fmt's %#U: U+0041 'A' (the character only when printable).</summary>
    public static string SharpU(int r)
    {
        var s = "U+" + ((uint)r).ToString("X4", CultureInfo.InvariantCulture);
        if (r is >= 0 and <= 0x10FFFF && IsPrint(r)) s += " '" + char.ConvertFromUtf32(r) + "'";
        return s;
    }

    /// <summary>strconv.Unquote, or null for Go's ErrSyntax.</summary>
    public static string? Unquote(string s)
    {
        if (s.Length < 2) return null;
        var quote = s[0];
        var end = s.IndexOf(quote, 1);
        if (end < 0) return null;
        switch (quote)
        {
            case '`':
                if (end != s.Length - 1) return null;
                return s[1..end].Replace("\r", "", StringComparison.Ordinal);
            case '"' or '\'':
                break;
            default:
                return null;
        }
        var bytes = new List<byte>(s.Length);
        var rest = s.AsSpan(1);
        Span<byte> enc = stackalloc byte[4];
        while (rest.Length > 0 && rest[0] != quote)
        {
            if (rest[0] == '\n' || !UnquoteChar(rest, quote, out var r, out var multibyte, out var tail)) return null;
            rest = tail.AsSpan();
            if (r < 0x80 || !multibyte) bytes.Add((byte)r);
            else
            {
                var n = new Rune(r).EncodeToUtf8(enc);
                for (var j = 0; j < n; j++) bytes.Add(enc[j]);
            }
            if (quote == '\'') break;
        }
        if (rest.Length == 0 || rest[0] != quote || rest.Length != 1) return null;
        return GoUtf8.Decode(bytes.ToArray());
    }

    /// <summary>strconv.UnquoteChar: false for Go's ErrSyntax.</summary>
    public static bool UnquoteChar(ReadOnlySpan<char> s, char quote, out int value, out bool multibyte, out string tail)
    {
        value = 0;
        multibyte = false;
        tail = "";
        if (s.Length == 0) return false;
        var c = s[0];
        if (c == quote && quote is '\'' or '"') return false;
        if (c >= 0x80)
        {
            value = RuneAt(s, 0, out var w);
            multibyte = true;
            tail = s[w..].ToString();
            return true;
        }
        if (c != '\\')
        {
            value = c;
            tail = s[1..].ToString();
            return true;
        }
        if (s.Length <= 1) return false;
        c = s[1];
        s = s[2..];
        switch (c)
        {
            case 'a': value = '\a'; break;
            case 'b': value = '\b'; break;
            case 'f': value = '\f'; break;
            case 'n': value = '\n'; break;
            case 'r': value = '\r'; break;
            case 't': value = '\t'; break;
            case 'v': value = '\v'; break;
            case 'x' or 'u' or 'U':
            {
                var n = c == 'x' ? 2 : c == 'u' ? 4 : 8;
                if (s.Length < n) return false;
                var v = 0L;
                for (var j = 0; j < n; j++)
                {
                    var x = HexValue(s[j]);
                    if (x < 0) return false;
                    v = v << 4 | (long)x;
                }
                s = s[n..];
                if (c == 'x')
                {
                    value = (int)v;
                    break;
                }
                if (v > 0x10FFFF || v is >= 0xD800 and <= 0xDFFF) return false;
                value = (int)v;
                multibyte = true;
                break;
            }
            case >= '0' and <= '7':
            {
                var v = c - '0';
                if (s.Length < 2) return false;
                for (var j = 0; j < 2; j++)
                {
                    var x = s[j] - '0';
                    if (x is < 0 or > 7) return false;
                    v = v << 3 | x;
                }
                s = s[2..];
                if (v > 255) return false;
                value = v;
                break;
            }
            case '\\': value = '\\'; break;
            case '\'' or '"':
                if (c != quote) return false;
                value = c;
                break;
            default:
                return false;
        }
        tail = s.ToString();
        return true;
    }

    static int HexValue(char c) => c switch
    {
        >= '0' and <= '9' => c - '0',
        >= 'a' and <= 'f' => c - 'a' + 10,
        >= 'A' and <= 'F' => c - 'A' + 10,
        _ => -1,
    };

    /// <summary>The rune at <paramref name="i"/> and its width in UTF-16 units (a lone surrogate is U+FFFD, one unit).</summary>
    public static int RuneAt(ReadOnlySpan<char> s, int i, out int width)
    {
        if (char.IsHighSurrogate(s[i]) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]))
        {
            width = 2;
            return char.ConvertToUtf32(s[i], s[i + 1]);
        }
        width = 1;
        return char.IsSurrogate(s[i]) ? 0xFFFD : s[i];
    }
}

/// <summary>strconv's number parsing as the template parser uses it (base 0, Go's underscores and prefixes).</summary>
internal static class GoNumbers
{
    /// <summary>strconv.ParseUint(s, 0, 64) without an error.</summary>
    public static bool TryParseUint(string s, out ulong value)
    {
        value = 0;
        if (s.Length == 0) return false;
        var (digits, b, ok) = Prefix(s);
        if (!ok || digits.Length == 0) return false;
        var underscores = digits.Contains('_');
        if (underscores && (!b.Base0 || !UnderscoreOk(s))) return false;
        BigInteger n = 0;
        var any = false;
        foreach (var c in digits)
        {
            if (c == '_') continue;
            var d = c switch { >= '0' and <= '9' => c - '0', >= 'a' and <= 'z' => c - 'a' + 10, >= 'A' and <= 'Z' => c - 'A' + 10, _ => 99 };
            if (d >= b.Base) return false;
            n = n * b.Base + d;
            any = true;
            if (n > ulong.MaxValue) return false;
        }
        if (!any) return false;
        value = (ulong)n;
        return true;
    }

    /// <summary>strconv.ParseInt(s, 0, 64) without an error.</summary>
    public static bool TryParseInt(string s, out long value)
    {
        value = 0;
        if (s.Length == 0) return false;
        var neg = false;
        var body = s;
        if (s[0] is '+' or '-')
        {
            neg = s[0] == '-';
            body = s[1..];
        }
        if (!TryParseUint(body, out var u)) return false;
        if (!neg && u > long.MaxValue || neg && u > (ulong)long.MaxValue + 1) return false;
        value = neg ? (long)(0 - u) : (long)u;
        return true;
    }

    static (string Digits, (int Base, bool Base0) Base, bool Ok) Prefix(string s)
    {
        if (s.Length > 0 && s[0] is '+' or '-') return ("", (10, true), false);
        if (s[0] == '0' && s.Length >= 3)
        {
            switch (char.ToLowerInvariant(s[1]))
            {
                case 'b': return (s[2..], (2, true), true);
                case 'o': return (s[2..], (8, true), true);
                case 'x': return (s[2..], (16, true), true);
            }
        }
        if (s[0] == '0' && s.Length > 1) return (s[1..], (8, true), true);
        return (s, (10, true), true);
    }

    // strconv's underscoreOK: underscores only between digits or after a base prefix.
    static bool UnderscoreOk(string s)
    {
        var saw = '^';
        var i = 0;
        if (s.Length >= 1 && s[0] is '-' or '+') s = s[1..];
        var hex = false;
        if (s.Length >= 2 && s[0] == '0' && char.ToLowerInvariant(s[1]) is 'b' or 'o' or 'x')
        {
            i = 2;
            saw = '0';
            hex = char.ToLowerInvariant(s[1]) == 'x';
        }
        for (; i < s.Length; i++)
        {
            var c = s[i];
            if (c is >= '0' and <= '9' || hex && char.ToLowerInvariant(c) is >= 'a' and <= 'f')
            {
                saw = '0';
                continue;
            }
            if (c == '_')
            {
                if (saw != '0') return false;
                saw = '_';
                continue;
            }
            if (saw == '_') return false;
            saw = '!';
        }
        return saw != '_';
    }

    /// <summary>strconv.ParseFloat(s, 64) without an error (a range error is an error).</summary>
    public static bool TryParseFloat(string s, out double value)
    {
        value = 0;
        if (s.Length == 0) return false;
        var body = s;
        var neg = false;
        if (body[0] is '+' or '-')
        {
            neg = body[0] == '-';
            body = body[1..];
        }
        if (body.Length == 0) return false;
        var lower = body.ToLowerInvariant();
        if (lower is "inf" or "infinity")
        {
            value = neg ? double.NegativeInfinity : double.PositiveInfinity;
            return true;
        }
        if (lower == "nan")
        {
            value = double.NaN;
            return true;
        }
        if (body.Contains('_') && !UnderscoreOk(s)) return false;
        body = body.Replace("_", "", StringComparison.Ordinal);
        if (body.Length >= 2 && body[0] == '0' && body[1] is 'x' or 'X') return TryParseHexFloat(body[2..], neg, out value);
        // decimal: digits, an optional point, an optional exponent
        var i = 0;
        var sawDigits = false;
        while (i < body.Length && char.IsAsciiDigit(body[i]))
        {
            i++;
            sawDigits = true;
        }
        if (i < body.Length && body[i] == '.')
        {
            i++;
            while (i < body.Length && char.IsAsciiDigit(body[i]))
            {
                i++;
                sawDigits = true;
            }
        }
        if (!sawDigits) return false;
        if (i < body.Length && body[i] is 'e' or 'E')
        {
            i++;
            if (i < body.Length && body[i] is '+' or '-') i++;
            var e0 = i;
            while (i < body.Length && char.IsAsciiDigit(body[i])) i++;
            if (i == e0) return false;
        }
        if (i != body.Length) return false;
        if (!double.TryParse(body, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) return false;
        if (double.IsInfinity(d)) return false;
        value = neg ? -d : d;
        return true;
    }

    static bool TryParseHexFloat(string s, bool neg, out double value)
    {
        value = 0;
        BigInteger mant = 0;
        var exp = 0;
        var i = 0;
        var sawDigits = false;
        var sawPoint = false;
        for (; i < s.Length; i++)
        {
            var c = s[i];
            if (c == '.' && !sawPoint)
            {
                sawPoint = true;
                continue;
            }
            var d = c switch { >= '0' and <= '9' => c - '0', >= 'a' and <= 'f' => c - 'a' + 10, >= 'A' and <= 'F' => c - 'A' + 10, _ => -1 };
            if (d < 0) break;
            sawDigits = true;
            mant = mant * 16 + d;
            if (sawPoint) exp -= 4;
        }
        if (!sawDigits) return false;
        if (i >= s.Length || s[i] is not ('p' or 'P')) return false; // Go requires the p exponent in a hex float
        i++;
        var eneg = false;
        if (i < s.Length && s[i] is '+' or '-')
        {
            eneg = s[i] == '-';
            i++;
        }
        var e0 = i;
        var e = 0;
        while (i < s.Length && char.IsAsciiDigit(s[i]))
        {
            if (e < 100000) e = e * 10 + (s[i] - '0');
            i++;
        }
        if (i == e0 || i != s.Length) return false;
        exp += eneg ? -e : e;
        var d2 = (double)mant * Math.Pow(2, exp);
        if (double.IsInfinity(d2)) return false;
        value = neg ? -d2 : d2;
        return true;
    }

    /// <summary>fmt.Sscan into a complex128 for a lexed complex constant such as 1+2i.</summary>
    public static bool TryParseComplex(string s, out Complex value)
    {
        value = default;
        if (s.Length < 2 || s[^1] != 'i') return false;
        for (var i = s.Length - 2; i > 0; i--)
        {
            if (s[i] is '+' or '-' && s[i - 1] is not ('e' or 'E' or 'p' or 'P'))
            {
                if (!TryParseFloat(s[..i], out var re) || !TryParseFloat(s[i..^1], out var im)) return false;
                value = new Complex(re, im);
                return true;
            }
        }
        return false;
    }

    /// <summary>float64(int64(f)) == f, as Go's amd64 conversion gives it.</summary>
    public static bool FloatIsInt64(double f, out long value)
    {
        value = 0;
        if (double.IsNaN(f) || f < -9.223372036854775808e18 || f >= 9.223372036854775808e18) return false;
        value = (long)f;
        return value == f;
    }

    /// <summary>float64(uint64(f)) == f.</summary>
    public static bool FloatIsUint64(double f, out ulong value)
    {
        value = 0;
        if (double.IsNaN(f) || f < 0 || f >= 1.8446744073709552e19) return false;
        value = (ulong)f;
        return value == f;
    }
}
