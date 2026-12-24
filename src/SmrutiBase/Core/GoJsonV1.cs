using System.Collections;
using System.Globalization;
using System.Text;

namespace SmrutiBase;

/// <summary>An error from <see cref="GoJsonV1"/>, worded as Go's encoding/json writes it.</summary>
internal sealed class GoJsonV1Exception(string message) : Exception(message);

/// <summary>
/// Go's encoding/json (v1), as libraries PocketBase uses call it (golang-jwt), in Go 1.27, where the v1 API runs on
/// json v2: <see cref="Unmarshal"/> decodes into a <c>map[string]any</c>-kind value with the syntax errors v1 reports
/// from v2's ("invalid character 'x' after object key", "invalid escape sequence `\x` in string", "unexpected end of
/// JSON input", ...) and its type errors ("json: cannot unmarshal array into Go value of type T", "json: cannot
/// unmarshal number 1e400 into Go struct field MapClaims.a of type float64"), numbers as float64, invalid UTF-8 and
/// lone surrogate escapes as U+FFFD, and the last of repeated names;
/// <see cref="Marshal"/> writes map keys sorted, HTML characters escaped, and refuses NaN, infinities and functions
/// with Go's texts.
/// </summary>
internal static class GoJsonV1
{
    private const int MaxNestingDepth = 10000;

    /// <summary>
    /// json.Unmarshal into a map type named <paramref name="typeName"/> (for example "jwt.MapClaims"): the map, or null
    /// for a JSON null (which leaves Go's map as it was).
    /// </summary>
    public static Dictionary<string, object?>? Unmarshal(ReadOnlySpan<byte> data, string typeName)
    {
        if (CheckValid(data) is { } syntax) throw new GoJsonV1Exception(syntax);
        // the root type's name for errors inside it, as reflect's Name gives it (empty for map[string]interface {})
        var rootName = typeName.StartsWith("map[", StringComparison.Ordinal) ? "" : typeName[(typeName.LastIndexOf('.') + 1)..];
        var d = new Decoder(data, rootName);
        d.SkipSpace();
        Dictionary<string, object?>? result;
        switch (data[d.Pos])
        {
            case (byte)'{':
                result = (Dictionary<string, object?>)d.Value()!;
                break;
            case (byte)'n':
                d.Value();
                result = null;
                break;
            default:
                var kind = data[d.Pos] switch
                {
                    (byte)'[' => "array",
                    (byte)'"' => "string",
                    (byte)'t' or (byte)'f' => "bool",
                    _ => "number",
                };
                d.Save("json: cannot unmarshal " + kind + " into Go value of type " + typeName);
                d.Value();
                result = [];
                break;
        }
        if (d.Error is { } error) throw new GoJsonV1Exception(error);
        return result;
    }

    // ---- the syntax check (checkValid) -------------------------------------------------------------------------------

    private const string UnexpectedEnd = "unexpected end of JSON input";

    /// <summary>
    /// The check json.Unmarshal runs on the whole input before decoding: Go's text for the first problem, or null.
    /// Since Go 1.25 the v1 API runs on json v2 (PocketBase is built with Go 1.27), so this is a port of jsontext's
    /// consumeValue (PeekKind, consumeObject, consumeArray and jsonwire's ConsumeString, ConsumeNumber and
    /// ConsumeLiteral, with AllowInvalidUTF8 and AllowDuplicateNames as v1 sets them) and of v1's
    /// transformSyntacticError, which drops a " (expecting ...)" suffix outside literals and renames v2's wording ("at
    /// start of value" becomes "looking for beginning of value", "in number" becomes "in numeric literal", ...).
    /// Iterative, so 10,000 levels of nesting don't need 10,000 stack frames.
    /// </summary>
    public static string? CheckValid(ReadOnlySpan<byte> b)
    {
        var objects = new List<bool>(); // the open containers, true for an object
        var pos = SkipWhitespace(b, 0);
        if (pos == b.Length) return UnexpectedEnd;
        while (true)
        {
            // consumeValue: pos is at a byte
            var opened = false;
            switch (b[pos])
            {
                case (byte)'n':
                    if (ConsumeLiteral(b, ref pos, "null") is { } nullError) return nullError;
                    break;
                case (byte)'f':
                    if (ConsumeLiteral(b, ref pos, "false") is { } falseError) return falseError;
                    break;
                case (byte)'t':
                    if (ConsumeLiteral(b, ref pos, "true") is { } trueError) return trueError;
                    break;
                case (byte)'"':
                    if (ConsumeString(b, ref pos) is { } stringError) return stringError;
                    break;
                case (byte)'-' or >= (byte)'0' and <= (byte)'9':
                    if (ConsumeNumber(b, ref pos) is { } numberError) return numberError;
                    break;
                case (byte)'{' or (byte)'[':
                    // consumeObject and consumeArray refuse a container at depth maxNestingDepth+1
                    if (objects.Count == MaxNestingDepth) return "exceeded max depth";
                    var isObject = b[pos] == '{';
                    pos = SkipWhitespace(b, pos + 1);
                    if (pos == b.Length) return UnexpectedEnd;
                    if (b[pos] == (isObject ? '}' : ']'))
                    {
                        pos++;
                        break;
                    }
                    objects.Add(isObject);
                    opened = true;
                    break;
                default:
                    return InvalidCharacter(b[pos..], "looking for beginning of value");
            }

            // after a value: close the containers it completes, then find where the next value starts
            var next = false;
            while (!next)
            {
                if (opened)
                {
                    // the first member or element of a container just opened
                    opened = false;
                    if (!objects[^1]) break;
                }
                else
                {
                    if (objects.Count == 0)
                    {
                        // checkEOF
                        pos = SkipWhitespace(b, pos);
                        return pos == b.Length ? null : InvalidCharacter(b[pos..], "after top-level value");
                    }
                    pos = SkipWhitespace(b, pos);
                    if (pos == b.Length) return UnexpectedEnd;
                    var isObject = objects[^1];
                    if (b[pos] == (isObject ? '}' : ']'))
                    {
                        pos++;
                        objects.RemoveAt(objects.Count - 1);
                        continue;
                    }
                    if (b[pos] != ',') return InvalidCharacter(b[pos..], isObject ? "after object key:value pair" : "after array element");
                    pos++;
                    if (!isObject)
                    {
                        pos = SkipWhitespace(b, pos);
                        if (pos == b.Length) return UnexpectedEnd;
                        break;
                    }
                }
                // an object member: the name, then ':'
                pos = SkipWhitespace(b, pos);
                if (pos == b.Length) return UnexpectedEnd;
                if (b[pos] != '"') return InvalidCharacter(b[pos..], "looking for beginning of object key string");
                if (ConsumeString(b, ref pos) is { } nameError) return nameError;
                pos = SkipWhitespace(b, pos);
                if (pos == b.Length) return UnexpectedEnd;
                if (b[pos] != ':') return InvalidCharacter(b[pos..], "after object key");
                pos = SkipWhitespace(b, pos + 1);
                if (pos == b.Length) return UnexpectedEnd;
                next = true;
            }
        }
    }

    private static int SkipWhitespace(ReadOnlySpan<byte> b, int pos)
    {
        while (pos < b.Length && b[pos] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n') pos++;
        return pos;
    }

    // jsonwire.ConsumeLiteral: a wrong byte is an error that keeps its "(expecting 'x')".
    private static string? ConsumeLiteral(ReadOnlySpan<byte> b, ref int pos, string literal)
    {
        for (var i = 0; pos + i < b.Length && i < literal.Length; i++)
            if (b[pos + i] != literal[i]) return InvalidCharacter(b[(pos + i)..], "in literal " + literal + " (expecting '" + literal[i] + "')");
        if (b.Length - pos < literal.Length) return UnexpectedEnd;
        pos += literal.Length;
        return null;
    }

    // jsonwire.ConsumeNumber: digits are required after '-', '.', 'e' and its sign.
    private static string? ConsumeNumber(ReadOnlySpan<byte> b, ref int pos)
    {
        var n = pos;
        if (b[n] == '-') n++;
        if (n == b.Length) return UnexpectedEnd;
        if (b[n] == '0') n++;
        else if (char.IsAsciiDigit((char)b[n])) n = SkipDigits(b, n + 1);
        else return InvalidCharacter(b[n..], "in numeric literal");
        if (n < b.Length && b[n] == '.')
        {
            if (++n == b.Length) return UnexpectedEnd;
            if (!char.IsAsciiDigit((char)b[n])) return InvalidCharacter(b[n..], "in numeric literal");
            n = SkipDigits(b, n + 1);
        }
        if (n < b.Length && b[n] is (byte)'e' or (byte)'E')
        {
            n++;
            if (n < b.Length && b[n] is (byte)'-' or (byte)'+') n++;
            if (n == b.Length) return UnexpectedEnd;
            if (!char.IsAsciiDigit((char)b[n])) return InvalidCharacter(b[n..], "in numeric literal");
            n = SkipDigits(b, n + 1);
        }
        pos = n;
        return null;
    }

    private static int SkipDigits(ReadOnlySpan<byte> b, int n)
    {
        while (n < b.Length && char.IsAsciiDigit((char)b[n])) n++;
        return n;
    }

    // jsonwire.ConsumeString without UTF-8 validation (AllowInvalidUTF8): control characters and bad escapes are
    // errors; invalid UTF-8 and lone surrogate escapes pass (decoding turns them into U+FFFD).
    private static string? ConsumeString(ReadOnlySpan<byte> b, ref int pos)
    {
        var n = pos + 1;
        while (true)
        {
            if (n == b.Length) return UnexpectedEnd;
            var c = b[n];
            if (c == '"')
            {
                pos = n + 1;
                return null;
            }
            if (c == '\\')
            {
                if (b.Length < n + 2) return UnexpectedEnd;
                switch (b[n + 1])
                {
                    case (byte)'/' or (byte)'"' or (byte)'\\' or (byte)'b' or (byte)'f' or (byte)'n' or (byte)'r' or (byte)'t':
                        n += 2;
                        continue;
                    case (byte)'u':
                        if (b.Length < n + 6) return HasEscapedUtf16Prefix(b[n..]) ? UnexpectedEnd : InvalidEscape(b[n..]);
                        for (var i = n + 2; i < n + 6; i++)
                            if (!char.IsAsciiHexDigit((char)b[i])) return InvalidEscape(b.Slice(n, 6));
                        n += 6;
                        continue;
                    default:
                        return InvalidEscape(b.Slice(n, 2));
                }
            }
            if (c < 0x20) return InvalidCharacter(b[n..], "in string");
            // an ASCII byte, a whole UTF-8 sequence, or one invalid byte (a sequence cut by the end of the input
            // ends without its closing quote, so it reaches the end-of-input error either way)
            n += c < 0x80 ? 1 : Math.Max(1, GoUtf8.DecodeRune(b[n..]).Size);
        }
    }

    // hasEscapedUTF16Prefix: whether b could be the start of a \uXXXX escape cut by the end of the input.
    private static bool HasEscapedUtf16Prefix(ReadOnlySpan<byte> b)
    {
        for (var i = 0; i < b.Length; i++)
        {
            if (i == 0 && b[i] != '\\' || i == 1 && b[i] != 'u') return false;
            if (i is >= 2 and < 6 && !char.IsAsciiHexDigit((char)b[i])) return false;
        }
        return true;
    }

    // jsonwire.NewInvalidCharacterError: the first rune (or invalid byte) of the rest of the input.
    private static string InvalidCharacter(ReadOnlySpan<byte> rest, string where) => "invalid character " + QuoteRune(rest) + " " + where;

    // jsonwire.NewInvalidEscapeSequenceError and InvalidTextError.Error: one rune quoted as a rune, text with a
    // backtick, invalid UTF-8, a space or an unprintable rune quoted as a Go string, anything else in backticks.
    private static string InvalidEscape(ReadOnlySpan<byte> what)
    {
        var label = what.Length > 6 ? "surrogate pair" : "escape sequence";
        int runes = 0, i = 0;
        var needEscape = false;
        while (i < what.Length)
        {
            var (r, size) = what[i] < 0x80 ? ((int)what[i], 1) : GoUtf8.DecodeRune(what[i..]);
            needEscape |= r == '`' || r == 0xFFFD || GoRegexp.GoUnicode.IsSpace(r) || !GoRegexp.GoUnicode.IsPrint(r);
            runes++;
            i += size;
        }
        var text = runes == 1 ? QuoteRune(what) : needEscape ? QuoteBytes(what) : "`" + Encoding.UTF8.GetString(what) + "`";
        return "invalid " + label + " " + text + " in string";
    }

    // jsonwire.QuoteRune: an invalid byte as '\xNN', otherwise strconv.QuoteRune of the rune.
    private static string QuoteRune(ReadOnlySpan<byte> b)
    {
        var (r, size) = GoUtf8.DecodeRune(b);
        if (r == 0xFFFD && size == 1) return "'\\x" + b[0].ToString("x", CultureInfo.InvariantCulture) + "'";
        var sb = new StringBuilder("'");
        AppendEscapedRune(sb, r, '\'');
        return sb.Append('\'').ToString();
    }

    // strconv.Quote of bytes: invalid UTF-8 bytes as \xNN, each rune escaped as appendEscapedRune does.
    internal static string QuoteBytes(ReadOnlySpan<byte> s)
    {
        var sb = new StringBuilder("\"");
        var i = 0;
        while (i < s.Length)
        {
            var (r, size) = s[i] < 0x80 ? ((int)s[i], 1) : GoUtf8.DecodeRune(s[i..]);
            if (size == 1 && r == 0xFFFD) sb.Append("\\x").Append(s[i].ToString("x2", CultureInfo.InvariantCulture));
            else AppendEscapedRune(sb, r, '"');
            i += size;
        }
        return sb.Append('"').ToString();
    }

    // strconv's appendEscapedRune (not ASCII-only): the quote and backslash escaped, printable runes as they are,
    // then \a \b \f \n \r \t \v, \xNN below the space and for DEL, \uNNNN and \UNNNNNNNN.
    private static void AppendEscapedRune(StringBuilder sb, int r, char quote)
    {
        if (r == quote || r == '\\')
        {
            sb.Append('\\').Append((char)r);
            return;
        }
        if (GoRegexp.GoUnicode.IsPrint(r))
        {
            sb.Append(char.ConvertFromUtf32(r));
            return;
        }
        switch (r)
        {
            case '\a': sb.Append("\\a"); break;
            case '\b': sb.Append("\\b"); break;
            case '\f': sb.Append("\\f"); break;
            case '\n': sb.Append("\\n"); break;
            case '\r': sb.Append("\\r"); break;
            case '\t': sb.Append("\\t"); break;
            case '\v': sb.Append("\\v"); break;
            default:
                if (r < ' ' || r == 0x7F) sb.Append("\\x").Append(r.ToString("x2", CultureInfo.InvariantCulture));
                else if (r < 0x10000) sb.Append("\\u").Append(r.ToString("x4", CultureInfo.InvariantCulture));
                else sb.Append("\\U").Append(r.ToString("x8", CultureInfo.InvariantCulture));
                break;
        }
    }

    // ---- decoding valid JSON into Go's any -------------------------------------------------------------------------

    private ref struct Decoder(ReadOnlySpan<byte> data, string rootName)
    {
        private readonly ReadOnlySpan<byte> _data = data;
        private readonly string _rootName = rootName;
        private readonly List<string> _path = []; // the JSON pointer of the value being read: names and indexes
        public int Pos;
        public string? Error;

        public void Save(string error) => Error ??= error;

        public void SkipSpace()
        {
            while (Pos < _data.Length && _data[Pos] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n') Pos++;
        }

        /// <summary>
        /// The next value, as Go's any holds it (map, list, string, float64, bool, null). Iterative: the containers
        /// being filled are kept on a list, with the name of the member being read.
        /// </summary>
        public object? Value()
        {
            var open = new List<(object Container, string? Name)>();
            while (true)
            {
                SkipSpace();
                object? v;
                switch (_data[Pos])
                {
                    case (byte)'{':
                        Pos++;
                        SkipSpace();
                        var map = new Dictionary<string, object?>(StringComparer.Ordinal);
                        if (_data[Pos] == '}')
                        {
                            Pos++;
                            v = map;
                            break;
                        }
                        var name = Name();
                        open.Add((map, name));
                        _path.Add(name);
                        continue;
                    case (byte)'[':
                        Pos++;
                        SkipSpace();
                        var list = new List<object?>();
                        if (_data[Pos] == ']')
                        {
                            Pos++;
                            v = list;
                            break;
                        }
                        open.Add((list, null));
                        _path.Add("0");
                        continue;
                    case (byte)'"': v = String(); break;
                    case (byte)'t': Pos += 4; v = true; break;
                    case (byte)'f': Pos += 5; v = false; break;
                    case (byte)'n': Pos += 4; v = null; break;
                    default:
                        var start = Pos;
                        while (Pos < _data.Length && _data[Pos] is (byte)'-' or (byte)'+' or (byte)'.' or (byte)'e' or (byte)'E' or >= (byte)'0' and <= (byte)'9') Pos++;
                        var text = Encoding.ASCII.GetString(_data[start..Pos]);
                        // strconv.ParseFloat: out of range is an error (an underflow is 0)
                        var d = double.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture);
                        v = d;
                        if (double.IsInfinity(d))
                        {
                            Save(TypeError("number " + text, "float64"));
                            v = null;
                        }
                        break;
                }

                // v is complete: store it, then close each container it completes
                while (true)
                {
                    if (open.Count == 0) return v;
                    var (container, member) = open[^1];
                    if (container is Dictionary<string, object?> m) m[member!] = v; // a repeated name: the last wins
                    else ((List<object?>)container).Add(v);
                    _path.RemoveAt(_path.Count - 1);
                    SkipSpace();
                    if (_data[Pos++] == ',')
                    {
                        if (container is List<object?> l) _path.Add(l.Count.ToString(CultureInfo.InvariantCulture));
                        else
                        {
                            var next = Name();
                            open[^1] = (container, next);
                            _path.Add(next);
                        }
                        break;
                    }
                    open.RemoveAt(open.Count - 1); // '}' or ']'
                    v = container;
                }
            }
        }

        // an object member's name and its ':'
        private string Name()
        {
            SkipSpace();
            var name = String();
            SkipSpace();
            Pos++;
            return name;
        }

        // v1's UnmarshalTypeError.Error as Go 1.27 builds it from json v2's SemanticError (transformUnmarshalError):
        // the JSON pointer of the value, '/' turned into '.', after the root type's name ("Go struct field
        // MapClaims.a.b"; an unnamed root such as map[string]interface {} leaves ".b"), without "Go struct field "
        // when the last part is an array index.
        private readonly string TypeError(string value, string goType)
        {
            var field = string.Join('.', _path.Select(p => p.Replace("~", "~0").Replace("/", "~1")));
            if (field.Length == 0) return "json: cannot unmarshal " + value + " into Go value of type " + goType;
            var last = field[(field.LastIndexOf('.') + 1)..];
            var into = last.Length > 0 && last.All(char.IsAsciiDigit) ? "" : "Go struct field ";
            return "json: cannot unmarshal " + value + " into " + into + _rootName + "." + field + " of type " + goType;
        }

        // unquoteBytes: escapes, a surrogate pair from two \u escapes, U+FFFD for a lone surrogate or invalid UTF-8.
        private string String()
        {
            Pos++; // the opening quote
            var sb = new StringBuilder();
            while (true)
            {
                var c = _data[Pos];
                if (c == '"') { Pos++; return sb.ToString(); }
                if (c == '\\')
                {
                    var e = _data[Pos + 1];
                    Pos += 2;
                    switch (e)
                    {
                        case (byte)'b': sb.Append('\b'); break;
                        case (byte)'f': sb.Append('\f'); break;
                        case (byte)'n': sb.Append('\n'); break;
                        case (byte)'r': sb.Append('\r'); break;
                        case (byte)'t': sb.Append('\t'); break;
                        case (byte)'u':
                            var r = Hex4(Pos);
                            Pos += 4;
                            if (r is >= 0xD800 and <= 0xDFFF)
                            {
                                if (r <= 0xDBFF && Pos + 6 <= _data.Length && _data[Pos] == '\\' && _data[Pos + 1] == 'u'
                                    && Hex4(Pos + 2) is var r2 and >= 0xDC00 and <= 0xDFFF)
                                {
                                    sb.Append((char)r).Append((char)r2);
                                    Pos += 6;
                                    break;
                                }
                                r = 0xFFFD;
                            }
                            sb.Append((char)r);
                            break;
                        default: sb.Append((char)e); break; // '"', '\\', '/'
                    }
                    continue;
                }
                if (c < 0x80)
                {
                    sb.Append((char)c);
                    Pos++;
                    continue;
                }
                var (rune, size) = GoUtf8.DecodeRune(_data[Pos..]);
                sb.Append(char.ConvertFromUtf32(rune));
                Pos += size;
            }
        }

        private readonly int Hex4(int at)
        {
            if (at + 4 > _data.Length) return -1;
            var v = 0;
            for (var i = 0; i < 4; i++)
            {
                var c = _data[at + i];
                var n = c switch
                {
                    >= (byte)'0' and <= (byte)'9' => c - '0',
                    >= (byte)'a' and <= (byte)'f' => c - 'a' + 10,
                    >= (byte)'A' and <= (byte)'F' => c - 'A' + 10,
                    _ => -1,
                };
                if (n < 0) return -1;
                v = v << 4 | n;
            }
            return v;
        }
    }

    // ---- encoding --------------------------------------------------------------------------------------------------

    /// <summary>
    /// json.Marshal of a value exported from JavaScript or built by a program: maps with sorted keys, Go's float text,
    /// HTML characters and U+2028/U+2029 escaped (<see cref="GoJsonWriter.MarshalV1"/>). <paramref name="typeName"/> names
    /// a value's Go type when Go can't write it ("json: unsupported type: T"); a value it doesn't name and the writer
    /// doesn't know is refused too. A map or list met again on its own path below 1,000 levels is a cycle, and one past
    /// 10,000 levels is "exceeded max depth", a syntax error that v1 reports with no prefix.
    /// </summary>
    public static string Marshal(object? value, Func<object, string?>? typeName = null) =>
        GoJsonWriter.MarshalV1(value, typeName, out var error) ?? throw new GoJsonV1Exception(error!);

    // encodeState.string with HTML escaping: '"', '\\', \b \f \n \r \t, other control characters as \u00XX, <, > and &
    // as \u003c, \u003e and \u0026, U+2028 and U+2029 escaped; a lone surrogate (no UTF-8 form) as U+FFFD.
    internal static void AppendString(StringBuilder sb, string s)
    {
        sb.Append('"');
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\b': sb.Append("\\b"); break;
                case '\f': sb.Append("\\f"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                case '<': sb.Append("\\u003c"); break;
                case '>': sb.Append("\\u003e"); break;
                case '&': sb.Append("\\u0026"); break;
                case '\u2028': sb.Append("\\u2028"); break;
                case '\u2029': sb.Append("\\u2029"); break;
                default:
                    if (c < 0x20) sb.Append("\\u00").Append(((int)c).ToString("x2", CultureInfo.InvariantCulture));
                    else if (char.IsHighSurrogate(c) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1])) sb.Append(c).Append(s[++i]);
                    else if (char.IsSurrogate(c)) sb.Append('\uFFFD');
                    else sb.Append(c);
                    break;
            }
        }
        sb.Append('"');
    }
}
