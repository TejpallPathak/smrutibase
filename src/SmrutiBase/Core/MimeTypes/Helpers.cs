// Ported from github.com/gabriel-vasile/mimetype v1.4.16 (MIT License, Copyright (c) 2018 Gabriel Vasile),
// the library PocketBase 0.43 uses to detect uploaded files' types. Packages internal/scan, internal/markup,
// internal/charset, internal/csv, internal/json and internal/mp3. Go slices are ReadOnlySpan<byte>.
using System.Buffers.Binary;
using System.Text;

namespace SmrutiBase.MimeTypes;

/// <summary>internal/scan: byte-slice helpers.</summary>
internal static class Scan
{
    public const int CompactWS = 1, IgnoreCase = 2, FullWord = 4;

    public static bool Advance(scoped ref ReadOnlySpan<byte> b, int n)
    {
        if (n < 0 || b.Length < n) return false;
        b = b[n..];
        return true;
    }

    public static void TrimLWS(scoped ref ReadOnlySpan<byte> b)
    {
        var i = 0;
        while (i < b.Length && ByteIsWS(b[i])) i++;
        b = b[i..];
    }

    public static void TrimRWS(scoped ref ReadOnlySpan<byte> b)
    {
        var l = b.Length;
        while (l > 0 && ByteIsWS(b[l - 1])) l--;
        b = b[..l];
    }

    public static byte FirstNonWS(ReadOnlySpan<byte> b)
    {
        foreach (var c in b) if (!ByteIsWS(c)) return c;
        return 0;
    }

    public static byte Peek(ReadOnlySpan<byte> b) => b.Length > 0 ? b[0] : (byte)0;

    public static byte Pop(scoped ref ReadOnlySpan<byte> b)
    {
        if (b.Length == 0) return 0;
        var r = b[0];
        b = b[1..];
        return r;
    }

    /// <summary>PopN: false (Go's nil) when fewer than n bytes are left.</summary>
    public static bool PopN(scoped ref ReadOnlySpan<byte> b, int n, out ReadOnlySpan<byte> popped)
    {
        popped = default;
        if (b.Length < n) return false;
        popped = b[..n];
        b = b[n..];
        return true;
    }

    public static ReadOnlySpan<byte> PopUntil(scoped ref ReadOnlySpan<byte> b, params scoped ReadOnlySpan<byte> stopAt)
    {
        if (b.Length == 0) return default;
        var i = b.IndexOfAny(stopAt);
        if (i == -1) i = b.Length;
        var prefix = b[..i];
        b = b[i..];
        return prefix;
    }

    public static ReadOnlySpan<byte> ReadSlice(scoped ref ReadOnlySpan<byte> b, byte stopAt)
    {
        if (b.Length == 0) return default;
        var i = b.IndexOf(stopAt);
        i = i == -1 ? b.Length : i + 1;
        var prefix = b[..i];
        b = b[i..];
        return prefix;
    }

    public static ReadOnlySpan<byte> Line(scoped ref ReadOnlySpan<byte> b)
    {
        var line = PopUntil(ref b, (byte)'\n');
        if (line.Length > 0 && line[^1] == '\r') line = line[..^1];
        Advance(ref b, 1);
        return line;
    }

    public static bool Uint16(scoped ref ReadOnlySpan<byte> b, out ushort v)
    {
        v = 0;
        if (b.Length < 2) return false;
        v = BinaryPrimitives.ReadUInt16LittleEndian(b);
        b = b[2..];
        return true;
    }

    public static bool Uint32(scoped ref ReadOnlySpan<byte> b, out uint v)
    {
        v = 0;
        if (b.Length < 4) return false;
        v = BinaryPrimitives.ReadUInt32LittleEndian(b);
        b = b[4..];
        return true;
    }

    public static bool Uint32be(scoped ref ReadOnlySpan<byte> b, out uint v)
    {
        v = 0;
        if (b.Length < 4) return false;
        v = BinaryPrimitives.ReadUInt32BigEndian(b);
        b = b[4..];
        return true;
    }

    /// <summary>Index and length of the first match of <paramref name="p"/>, or (-1, 0).</summary>
    public static (int Index, int Length) Search(ReadOnlySpan<byte> b, ReadOnlySpan<byte> p, int flags)
    {
        int lb = b.Length, lp = p.Length;
        if (lp == 0) return (0, 0);
        if (lb == 0) return (-1, 0);
        if (flags == 0)
        {
            var i = b.IndexOf(p);
            return i == -1 ? (-1, 0) : (i, lp);
        }
        for (var i = 0; i < lb; i++)
        {
            if (lb - i < lp) return (-1, 0);
            var l = Match(b[i..], p, flags);
            if (l != -1) return (i, l);
        }
        return (-1, 0);
    }

    /// <summary>The length of the match of <paramref name="p"/> at the start of <paramref name="b"/>, or -1.</summary>
    public static int Match(ReadOnlySpan<byte> b, ReadOnlySpan<byte> p, int flags)
    {
        var l = b.Length;
        if (p.Length == 0) return 0;
        if (l == 0) return -1;
        if (flags is 0 or FullWord)
        {
            if (!b.StartsWith(p)) return -1;
            b = b[p.Length..];
            p = default;
        }
        else
        {
            while (b.Length > 0)
            {
                if (p.Length == 0) break;
                if ((flags & IgnoreCase) != 0 && IsUpper(p[0]))
                {
                    if (Upper(b[0]) != p[0]) return -1;
                    b = b[1..];
                    p = p[1..];
                }
                else if ((flags & CompactWS) != 0 && ByteIsWS(p[0]))
                {
                    p = p[1..];
                    if (!ByteIsWS(b[0])) return -1;
                    b = b[1..];
                    if (p.Length > 0 && !ByteIsWS(p[0])) TrimLWS(ref b);
                }
                else
                {
                    if (b[0] != p[0]) return -1;
                    b = b[1..];
                    p = p[1..];
                }
            }
        }
        if (p.Length > 0) return -1;
        if ((flags & FullWord) != 0 && b.Length > 0 && !ByteIsWS(b[0])) return -1;
        return l - b.Length;
    }

    private static bool IsUpper(byte c) => c is >= (byte)'A' and <= (byte)'Z';
    private static byte Upper(byte c) => c is >= (byte)'a' and <= (byte)'z' ? (byte)(c - ('a' - 'A')) : c;

    public static bool ByteIsWS(byte b) => b is (byte)'\t' or (byte)'\n' or 0x0C or (byte)'\r' or (byte)' ';

    /// <summary>Go's bytes.TrimSpace for ASCII whitespace.</summary>
    public static ReadOnlySpan<byte> TrimSpace(ReadOnlySpan<byte> b)
    {
        static bool Ws(byte c) => c is (byte)'\t' or (byte)'\n' or 0x0B or 0x0C or (byte)'\r' or (byte)' ';
        var s = 0;
        while (s < b.Length && Ws(b[s])) s++;
        var e = b.Length;
        while (e > s && Ws(b[e - 1])) e--;
        return b[s..e];
    }

    public static string Str(ReadOnlySpan<byte> b) => Encoding.UTF8.GetString(b);
}

/// <summary>internal/markup: HTML/XML attribute scanning.</summary>
internal static class Markup
{
    public static bool GetAnAttribute(scoped ref ReadOnlySpan<byte> s, out ReadOnlySpan<byte> name, out ReadOnlySpan<byte> val)
    {
        name = default;
        val = default;
        while (Scan.ByteIsWS(Scan.Peek(s)) || Scan.Peek(s) == '/') Scan.Advance(ref s, 1);
        if (Scan.Peek(s) == '>') return false;
        var orig = s;
        var end = 0;
        while (true)
        {
            var bap = Scan.Pop(ref s);
            if (bap == 0) return false;
            if (bap == '=' && end > 0)
            {
                name = orig[..end];
                return GetAValue(ref s, out val);
            }
            if (Scan.ByteIsWS(bap))
            {
                while (Scan.ByteIsWS(Scan.Peek(s))) Scan.Advance(ref s, 1);
                name = orig[..end];
                if (Scan.Peek(s) != '=') return true;
                Scan.Advance(ref s, 1);
                while (Scan.ByteIsWS(Scan.Peek(s))) Scan.Advance(ref s, 1);
                return GetAValue(ref s, out val);
            }
            if (bap is (byte)'/' or (byte)'>')
            {
                name = orig[..end];
                return false;
            }
            end++;
        }
    }

    private static bool GetAValue(scoped ref ReadOnlySpan<byte> s, out ReadOnlySpan<byte> val)
    {
        val = default;
        while (Scan.ByteIsWS(Scan.Peek(s))) Scan.Advance(ref s, 1);
        var orig = s;
        var end = 0;
        var bap = Scan.Pop(ref s);
        if (bap == 0) return false;
        end++;
        switch (bap)
        {
            case (byte)'"' or (byte)'\'':
                var v = Scan.PopUntil(ref s, bap);
                if (Scan.Pop(ref s) != bap) return false;
                val = v;
                return Scan.Peek(s) != 0 && Scan.Peek(s) != '>';
            case (byte)'>':
                return false;
        }
        while (true)
        {
            bap = Scan.Pop(ref s);
            if (bap == 0) return false;
            if (Scan.ByteIsWS(bap)) { val = orig[..end]; return true; }
            if (bap == '>') { val = orig[..end]; return false; }
            end++;
        }
    }

    public static bool SkipAComment(scoped ref ReadOnlySpan<byte> s)
    {
        if (s.StartsWith("<!--"u8))
        {
            var i = s[2..].IndexOf("-->"u8);
            if (i != -1)
            {
                Scan.Advance(ref s, i + 2 + 3);
                return true;
            }
        }
        return false;
    }
}

/// <summary>internal/charset: the charset of text content.</summary>
internal static class Charset
{
    private const byte F = 0, T = 1, I = 2, X = 3;

    private static readonly byte[] TextChars =
    [
        F, F, F, F, F, F, F, T, T, T, T, T, T, T, F, F,
        F, F, F, F, F, F, F, F, F, F, F, T, F, F, F, F,
        T, T, T, T, T, T, T, T, T, T, T, T, T, T, T, T,
        T, T, T, T, T, T, T, T, T, T, T, T, T, T, T, T,
        T, T, T, T, T, T, T, T, T, T, T, T, T, T, T, T,
        T, T, T, T, T, T, T, T, T, T, T, T, T, T, T, T,
        T, T, T, T, T, T, T, T, T, T, T, T, T, T, T, T,
        T, T, T, T, T, T, T, T, T, T, T, T, T, T, T, F,
        X, X, X, X, X, T, X, X, X, X, X, X, X, X, X, X,
        X, X, X, X, X, X, X, X, X, X, X, X, X, X, X, X,
        I, I, I, I, I, I, I, I, I, I, I, I, I, I, I, I,
        I, I, I, I, I, I, I, I, I, I, I, I, I, I, I, I,
        I, I, I, I, I, I, I, I, I, I, I, I, I, I, I, I,
        I, I, I, I, I, I, I, I, I, I, I, I, I, I, I, I,
        I, I, I, I, I, I, I, I, I, I, I, I, I, I, I, I,
        I, I, I, I, I, I, I, I, I, I, I, I, I, I, I, I,
    ];

    public static string FromBOM(ReadOnlySpan<byte> content)
    {
        if (content.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF])) return "utf-8";
        if (content.StartsWith((ReadOnlySpan<byte>)[0x00, 0x00, 0xFE, 0xFF])) return "utf-32be";
        if (content.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xFE, 0x00, 0x00])) return "utf-32le";
        if (content.StartsWith((ReadOnlySpan<byte>)[0xFE, 0xFF])) return "utf-16be";
        if (content.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xFE])) return "utf-16le";
        return "";
    }

    public static string FromPlain(ReadOnlySpan<byte> content)
    {
        if (content.Length == 0) return "";
        var bom = FromBOM(content);
        if (bom.Length > 0) return bom;
        var orig = content;
        // Drop a multi-byte character cut in half by the read limit.
        for (var i = content.Length - 1; i >= 0 && i > content.Length - 4; i--)
        {
            var b = content[i];
            if (b < 0x80) break;
            if ((b & 0xC0) != 0x80)
            {
                content = content[..i];
                break;
            }
        }
        return System.Text.Unicode.Utf8.IsValid(content) ? "utf-8" : Latin(orig);
    }

    private static string Latin(ReadOnlySpan<byte> content)
    {
        var hasControlBytes = false;
        foreach (var b in content)
        {
            var t = TextChars[b];
            if (t != T && t != I) return "";
            if (b is >= 0x80 and <= 0x9F) hasControlBytes = true;
        }
        return hasControlBytes ? "windows-1252" : "iso-8859-1";
    }

    public static string FromXML(ReadOnlySpan<byte> content)
    {
        var c = FromXmlDecl(content);
        return c.Length > 0 ? c : FromPlain(content);
    }

    private static string FromXmlDecl(ReadOnlySpan<byte> s)
    {
        ReadOnlySpan<byte> xml = "<?xml"u8;
        while (true)
        {
            Scan.TrimLWS(ref s);
            if (s.Length <= xml.Length) return "";
            var (i, k) = Scan.Search(s, xml, 0);
            if (i == -1) return "";
            Scan.Advance(ref s, i + k);
            var hasMore = true;
            while (hasMore)
            {
                hasMore = Markup.GetAnAttribute(ref s, out var aName, out var aVal);
                if (Scan.Match(aName, "encoding"u8, 0) != -1 && aVal.Length != 0) return Scan.Str(aVal);
            }
        }
    }

    public static string FromHTML(ReadOnlySpan<byte> content)
    {
        var c = FromBOM(content);
        if (c.Length > 0) return c;
        c = FromHtmlMeta(content);
        return c.Length > 0 ? c : FromPlain(content);
    }

    private static string FromHtmlMeta(ReadOnlySpan<byte> s)
    {
        const int dontKnow = 0, doNeedPragma = 1, doNotNeedPragma = 2;
        ReadOnlySpan<byte> meta = "<META"u8, body = "<BODY"u8;
        while (true)
        {
            if (Markup.SkipAComment(ref s)) continue;
            if (s.Length <= meta.Length) return "";
            if (Scan.Match(s, body, Scan.IgnoreCase) != -1) return "";
            if (Scan.Match(s, meta, Scan.IgnoreCase) == -1)
            {
                s = s[1..];
                continue;
            }
            s = s[meta.Length..];
            var c = Scan.Pop(ref s);
            if (c == 0 || (!Scan.ByteIsWS(c) && c != '/')) return "";
            var attrList = new HashSet<string>(StringComparer.Ordinal);
            var gotPragma = false;
            var needPragma = dontKnow;
            var charset = "";
            var hasMore = true;
            while (hasMore)
            {
                hasMore = Markup.GetAnAttribute(ref s, out var aNameB, out var aValB);
                var aName = Scan.Str(aNameB).ToLowerInvariant();
                if (attrList.Contains(aName)) continue;
                if (aName.Length == 0 && aValB.Length == 0)
                {
                    if (needPragma == dontKnow) continue;
                    if (needPragma == doNeedPragma && !gotPragma) continue;
                }
                attrList.Add(aName);
                switch (aName)
                {
                    case "http-equiv":
                        if (Scan.Match(aValB, "CONTENT-TYPE"u8, Scan.IgnoreCase) != -1) gotPragma = true;
                        break;
                    case "content":
                        charset = Scan.Str(ExtractCharsetFromMeta(aValB));
                        if (charset.Length != 0) needPragma = doNeedPragma;
                        break;
                    case "charset":
                        charset = Scan.Str(aValB);
                        needPragma = doNotNeedPragma;
                        break;
                }
            }
            if (needPragma == dontKnow || (needPragma == doNeedPragma && !gotPragma)) continue;
            return charset;
        }
    }

    private static ReadOnlySpan<byte> ExtractCharsetFromMeta(ReadOnlySpan<byte> s)
    {
        while (true)
        {
            var i = s.IndexOf("charset"u8);
            if (i == -1) return default;
            Scan.Advance(ref s, i + "charset".Length);
            while (Scan.ByteIsWS(Scan.Peek(s))) Scan.Advance(ref s, 1);
            if (Scan.Pop(ref s) != '=') continue;
            while (Scan.ByteIsWS(Scan.Peek(s))) Scan.Advance(ref s, 1);
            var quote = Scan.Peek(s);
            if (quote == 0) return default;
            if (quote is (byte)'"' or (byte)'\'')
            {
                Scan.Advance(ref s, 1);
                return Scan.TrimSpace(Scan.PopUntil(ref s, quote));
            }
            return Scan.TrimSpace(Scan.PopUntil(ref s, (byte)';', (byte)'\t', (byte)'\n', 0x0C, (byte)'\r', (byte)' '));
        }
    }
}

/// <summary>internal/csv: counts the fields of a CSV record.</summary>
internal ref struct CsvParser(byte comma, byte comment, ReadOnlySpan<byte> s)
{
    public ReadOnlySpan<byte> S = s;

    private ReadOnlySpan<byte> ReadLine(out bool cutShort)
    {
        var line = Scan.ReadSlice(ref S, (byte)'\n');
        var n = line.Length;
        cutShort = false;
        if (n > 0 && line[n - 1] == '\r') return line[..(n - 1)];
        if (n >= 2 && line[n - 2] == '\r' && line[n - 1] == '\n')
        {
            cutShort = true;
            return line[..(n - 2)];
        }
        return line;
    }

    private static int LengthNL(ReadOnlySpan<byte> b) => b.Length > 0 && b[^1] == '\n' ? 1 : 0;

    public int CountFields(List<int>? indexes, out bool hasMore)
    {
        var fields = 0;
        var finished = false;
        ReadOnlySpan<byte> line;
        bool cutShort;
        while (true)
        {
            line = ReadLine(out cutShort);
            if (finished)
            {
                hasMore = false;
                return 0;
            }
            finished = S.Length == 0 && line.Length == 0;
            if (line.Length == LengthNL(line)) continue; // empty line
            if (line.Length > 0 && line[0] == comment) continue;
            break;
        }
        var originalLine = line;
        while (true)
        {
            if (line.Length == 0 || line[0] != '"')
            {
                fields++;
                indexes?.Add(originalLine.Length - line.Length);
                var i = line.IndexOf(comma);
                if (i >= 0)
                {
                    Scan.Advance(ref line, i + 1);
                    continue;
                }
                break;
            }
            indexes?.Add(originalLine.Length - line.Length);
            Scan.Advance(ref line, 1);
            var nextField = false;
            while (true)
            {
                var i = line.IndexOf((byte)'"');
                if (i >= 0)
                {
                    Scan.Advance(ref line, i + 1);
                    var rn = Scan.Peek(line);
                    if (rn == '"') Scan.Advance(ref line, 1);
                    else if (rn == comma)
                    {
                        Scan.Advance(ref line, 1);
                        fields++;
                        nextField = true;
                        break;
                    }
                    else if (LengthNL(line) == line.Length)
                    {
                        fields++;
                        break;
                    }
                }
                else if (line.Length > 0 || cutShort)
                {
                    line = ReadLine(out cutShort);
                    originalLine = line;
                }
                else
                {
                    fields++;
                    break;
                }
            }
            if (!nextField) break;
        }
        hasMore = fields != 0;
        return fields;
    }
}

/// <summary>internal/json: a forgiving JSON scanner that also answers simple path queries.</summary>
internal sealed class JsonScan
{
    public const string QueryNone = "json", QueryGeo = "geo", QueryHAR = "har", QueryGLTF = "gltf", QueryCDX = "cdx";
    public const int TokInvalid = 0, TokNull = 1 << 1, TokTrue = 1 << 2, TokFalse = 1 << 3, TokNumber = 1 << 4,
        TokString = 1 << 5, TokArray = 1 << 6, TokObject = 1 << 7;
    private const int MaxRecursion = 4096;

    private sealed record Query(byte[][] Path, byte[][] Vals);

    private static byte[] B(string s) => Encoding.ASCII.GetBytes(s);

    private static readonly Dictionary<string, Query[]> Queries = new()
    {
        [QueryNone] = [],
        [QueryGeo] = [new([B("type")], [.. new[] { "\"Feature\"", "\"FeatureCollection\"", "\"Point\"", "\"LineString\"", "\"Polygon\"",
            "\"MultiPoint\"", "\"MultiLineString\"", "\"MultiPolygon\"", "\"GeometryCollection\"" }.Select(B)])],
        [QueryHAR] = [new([B("log"), B("version")], []), new([B("log"), B("creator")], []), new([B("log"), B("entries")], [])],
        [QueryGLTF] = [new([B("asset"), B("version")], [B("\"1.0\""), B("\"2.0\"")])],
        [QueryCDX] = [new([B("bomFormat")], [B("\"CycloneDX\"")])],
    };

    private int _ib;
    private readonly List<byte[]> _path = [];
    private int _firstToken = TokInvalid;
    private bool _querySatisfied;

    public static (int Parsed, int Inspected, int FirstToken, bool QuerySatisfied) Parse(string queryType, ReadOnlySpan<byte> raw)
    {
        var p = new JsonScan();
        var qs = Queries[queryType];
        var got = p.ConsumeAny(raw, qs, 0);
        return (got, p._ib, p._firstToken, p._querySatisfied);
    }

    private int ConsumeSpace(ReadOnlySpan<byte> b)
    {
        var n = 0;
        while (b.Length > 0 && IsSpace(b[0]))
        {
            b = b[1..];
            n++;
            _ib++;
        }
        return n;
    }

    private int ConsumeConst(ReadOnlySpan<byte> b, ReadOnlySpan<byte> cnst)
    {
        for (var i = 0; i < cnst.Length; i++)
        {
            if (b.Length > i && b[i] == cnst[i]) _ib++;
            else return 0;
        }
        return cnst.Length;
    }

    private int ConsumeString(ReadOnlySpan<byte> b)
    {
        var n = 0;
        while (b.Length - n > 0)
        {
            var c = b[n];
            n++;
            _ib++;
            switch (c)
            {
                case (byte)'\\':
                    if (b.Length - n == 0) return 0;
                    switch (b[n])
                    {
                        case (byte)'"' or (byte)'\\' or (byte)'/' or (byte)'b' or (byte)'f' or (byte)'n' or (byte)'r' or (byte)'t':
                            n++;
                            _ib++;
                            continue;
                        case (byte)'u':
                            n++;
                            _ib++;
                            for (var j = 0; j < 4 && b.Length - n > 0; j++)
                            {
                                if (!IsXDigit(b[n])) return 0;
                                n++;
                                _ib++;
                            }
                            continue;
                        default:
                            return 0;
                    }
                case (byte)'"':
                    return n;
            }
        }
        return 0;
    }

    private int ConsumeNumber(ReadOnlySpan<byte> b)
    {
        var got = false;
        var i = 0;
        if (b.Length == 0) return 0;
        if (b[0] == '-') { b = b[1..]; i++; _ib++; }
        while (b.Length > 0 && IsDigit(b[0])) { got = true; b = b[1..]; i++; _ib++; }
        if (b.Length == 0) return got ? i : 0;
        if (b[0] == '.') { b = b[1..]; i++; _ib++; }
        while (b.Length > 0 && IsDigit(b[0])) { got = true; b = b[1..]; i++; _ib++; }
        if (b.Length == 0) return got ? i : 0;
        if (got && (b[0] == 'e' || b[0] == 'E'))
        {
            b = b[1..];
            i++;
            _ib++;
            got = false;
            if (b.Length == 0) return 0;
            if (b[0] is (byte)'+' or (byte)'-') { b = b[1..]; i++; _ib++; }
            while (b.Length > 0 && IsDigit(b[0])) { got = true; b = b[1..]; i++; _ib++; }
        }
        return got ? i : 0;
    }

    private static readonly byte[] OpenArray = [(byte)'['];

    private int ConsumeArray(ReadOnlySpan<byte> b, Query[] qs, int lvl)
    {
        AppendPath(OpenArray, qs);
        if (b.Length == 0) return 0;
        var n = 0;
        while (n < b.Length)
        {
            n += ConsumeSpace(b[n..]);
            if (b.Length - n == 0) return 0;
            if (b[n] == ']')
            {
                _ib++;
                PopLastPath(qs);
                return n + 1;
            }
            var inner = ConsumeAny(b[n..], qs, lvl);
            if (inner == 0) return 0;
            n += inner;
            if (b.Length - n == 0) return 0;
            switch (b[n])
            {
                case (byte)',':
                    n++;
                    _ib++;
                    continue;
                case (byte)']':
                    _ib++;
                    return n + 1;
                default:
                    return 0;
            }
        }
        return 0;
    }

    private int QueryPathMatch(Query[] qs)
    {
        for (var i = 0; i < qs.Length; i++)
        {
            var path = qs[i].Path;
            if (path.Length != _path.Count) continue;
            var eq = true;
            for (var k = 0; k < path.Length && eq; k++) eq = path[k].AsSpan().SequenceEqual(_path[k]);
            if (eq) return i;
        }
        return -1;
    }

    private void AppendPath(ReadOnlySpan<byte> p, Query[] qs)
    {
        if (qs.Length != 0) _path.Add(p.ToArray());
    }

    private void PopLastPath(Query[] qs)
    {
        if (qs.Length != 0) _path.RemoveAt(_path.Count - 1);
    }

    private int ConsumeObject(ReadOnlySpan<byte> b, Query[] qs, int lvl)
    {
        var n = 0;
        while (n < b.Length)
        {
            n += ConsumeSpace(b[n..]);
            if (b.Length - n == 0) return 0;
            if (b[n] == '}')
            {
                _ib++;
                return n + 1;
            }
            if (b[n] != '"') return 0;
            n++;
            _ib++;
            var queryMatched = -1;
            var keyLen = ConsumeString(b[n..]);
            if (keyLen == 0) return 0;
            AppendPath(b[n..(n + keyLen - 1)], qs);
            if (!_querySatisfied) queryMatched = QueryPathMatch(qs);
            n += keyLen;
            n += ConsumeSpace(b[n..]);
            if (b.Length - n == 0) return 0;
            if (b[n] != ':') return 0;
            n++;
            _ib++;
            n += ConsumeSpace(b[n..]);
            if (b.Length - n == 0) return 0;
            var valLen = ConsumeAny(b[n..], qs, lvl);
            if (valLen == 0) return 0;
            if (queryMatched != -1)
            {
                var q = qs[queryMatched];
                if (q.Vals.Length == 0) _querySatisfied = true;
                var trimmed = Scan.TrimSpace(b[n..(n + valLen)]);
                foreach (var v in q.Vals)
                    if (trimmed.SequenceEqual(v)) _querySatisfied = true;
            }
            n += valLen;
            if (b.Length - n == 0) return 0;
            switch (b[n])
            {
                case (byte)',':
                    PopLastPath(qs);
                    n++;
                    _ib++;
                    continue;
                case (byte)'}':
                    PopLastPath(qs);
                    _ib++;
                    return n + 1;
                default:
                    return 0;
            }
        }
        return 0;
    }

    private int ConsumeAny(ReadOnlySpan<byte> b, Query[] qs, int lvl)
    {
        if (lvl > MaxRecursion) return 0;
        if (qs.Length == 0) _querySatisfied = true;
        var n = ConsumeSpace(b);
        if (b.Length - n == 0) return 0;
        int t, rv;
        switch (b[n])
        {
            case (byte)'"':
                n++;
                _ib++;
                rv = ConsumeString(b[n..]);
                t = TokString;
                break;
            case (byte)'[':
                n++;
                _ib++;
                rv = ConsumeArray(b[n..], qs, lvl + 1);
                t = TokArray;
                break;
            case (byte)'{':
                n++;
                _ib++;
                rv = ConsumeObject(b[n..], qs, lvl + 1);
                t = TokObject;
                break;
            case (byte)'t':
                rv = ConsumeConst(b[n..], "true"u8);
                t = TokTrue;
                break;
            case (byte)'f':
                rv = ConsumeConst(b[n..], "false"u8);
                t = TokFalse;
                break;
            case (byte)'n':
                rv = ConsumeConst(b[n..], "null"u8);
                t = TokNull;
                break;
            default:
                rv = ConsumeNumber(b[n..]);
                t = TokNumber;
                break;
        }
        if (lvl == 0) _firstToken = t;
        if (rv <= 0) return n;
        n += rv;
        n += ConsumeSpace(b[n..]);
        return n;
    }

    private static bool IsSpace(byte c) => c is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n';
    private static bool IsDigit(byte c) => c is >= (byte)'0' and <= (byte)'9';
    private static bool IsXDigit(byte c) => IsDigit(c) || c is >= (byte)'a' and <= (byte)'f' || c is >= (byte)'A' and <= (byte)'F';
}

/// <summary>internal/mp3: finds an MPEG audio layer III frame.</summary>
internal static class Mp3Frame
{
    private const int HeaderSize = 4, MinTruncatedSyncMatches = 2;

    public static (int Start, int Size) Extract(ReadOnlySpan<byte> b)
    {
        var limit = Math.Min(b.Length, 2048 + HeaderSize);
        for (var i = 0; i < limit - HeaderSize; i++)
        {
            var j = b[i..(limit - HeaderSize)].IndexOf((byte)0xFF);
            if (j < 0) break;
            i += j;
            var hdr = new Header(b[i], b[i + 1], b[i + 2], b[i + 3]);
            if (!hdr.Valid) continue;
            var frameBytes = hdr.FrameBytes;
            var frameAndPad = frameBytes + hdr.Padding;
            var validHere = frameBytes > 0 && i + frameAndPad <= b.Length && MatchFrame(b[i..]);
            var exact = i == 0 && frameAndPad == b.Length;
            if (validHere || exact) return (i, frameAndPad);
        }
        return (0, 0);
    }

    private static bool MatchFrame(ReadOnlySpan<byte> buf)
    {
        const int maxFrameSyncMatches = 10;
        var hdr = new Header(buf[0], buf[1], buf[2], buf[3]);
        var i = hdr.FrameBytes + hdr.Padding;
        for (var nmatch = 0; nmatch < maxFrameSyncMatches; nmatch++)
        {
            if (i + HeaderSize > buf.Length) return nmatch >= MinTruncatedSyncMatches;
            var cmp = new Header(buf[i], buf[i + 1], buf[i + 2], buf[i + 3]);
            if (!hdr.CompatibleWith(cmp)) return false;
            i += cmp.FrameBytes + cmp.Padding;
        }
        return true;
    }

    private readonly record struct Header(byte H0, byte H1, byte H2, byte H3)
    {
        private bool IsFreeFormat => (H2 & 0xF0) == 0;
        private bool IsMpeg1 => (H1 & 0x8) != 0;
        private bool IsMpeg25 => (H1 & 0x10) == 0;
        private int RawLayer => (H1 >> 1) & 3;
        private int RawBitrate => H2 >> 4;
        private int RawSampleRate => (H2 >> 2) & 3;
        private int RawEmphasis => H3 & 0b11;
        private bool IsFrame576 => (H1 & 14) == 2;
        public int Padding => (H2 & 0x2) != 0 ? 1 : 0;

        public bool Valid => H0 == 0xff && ((H1 & 0xF0) == 0xf0 || (H1 & 0xFE) == 0xe2) && RawLayer == 1 &&
                             RawBitrate != 15 && RawSampleRate != 3 && RawEmphasis != 2 && !IsFreeFormat;

        public bool CompatibleWith(Header o) => o.Valid && ((H1 ^ o.H1) & 0xFE) == 0 && ((H2 ^ o.H2) & 0x0C) == 0;

        private static readonly byte[][] HalfRate =
        [
            [0, 4, 8, 12, 16, 20, 24, 28, 32, 40, 48, 56, 64, 72, 80],
            [0, 16, 20, 24, 28, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160],
        ];

        private int BitrateKbps => 2 * HalfRate[IsMpeg1 ? 1 : 0][RawBitrate];

        private int SampleRateHz
        {
            get
            {
                var b = new[] { 44100, 48000, 32000 }[RawSampleRate];
                if (!IsMpeg1) b >>= 1;
                if (IsMpeg25) b >>= 1;
                return b;
            }
        }

        public int FrameBytes
        {
            get
            {
                int br = BitrateKbps, sr = SampleRateHz;
                if (br == 0 || sr == 0) return 0;
                return (IsFrame576 ? 576 : 1152) * br * 125 / sr;
            }
        }
    }
}
