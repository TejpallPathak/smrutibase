using System.Globalization;
using System.Text;

namespace SmrutiBase;

/// <summary>
/// Go's encoding/json/v2 Unmarshal into PocketBase's types.JSONMap[any] and types.JSONArray[any] (their Scan methods),
/// read token by token as jsontext's decoder reads them, with its syntax errors ("jsontext: invalid character 'o' in
/// literal null (expecting 'u') after offset 1", "jsontext: unexpected EOF after offset 3") and json's kind errors
/// ("json: cannot unmarshal JSON array into Go types.JSONMap[interface {}]"). Go picks "cannot" or "unable to" at
/// random once per process; this always writes "cannot". Numbers become double, as Go's any holds them.
/// </summary>
internal static class GoJsonText
{
    private const int MaxDepth = 10000;

    /// <summary>
    /// Unmarshals <paramref name="data"/> into the map (<paramref name="map"/> true; an existing map gets the members
    /// added, JSON's null makes it nil) or the list (replaced; null makes it nil). Returns Go's error text, or null.
    /// </summary>
    public static string? Unmarshal(byte[] data, bool map, string goType, ref object? target)
    {
        var r = new Reader(data);
        var start = r.SkipSpace();
        if (start == data.Length) return r.SyntaxError("unexpected EOF", start, []);
        var kind = Kind(data[start]);
        if (kind is not ('{' or '['))
        {
            // a scalar token is read whole (its syntax errors come first)
            if (r.ReadScalar(start, out _, []) is { } error) return error;
            if (kind != 'n') return KindError(kind, goType, start);
            target = null;
            return r.CheckEof();
        }
        if ((kind == '{') != map) return KindError(kind, goType, start);
        if (r.ReadValue(start, out var value) is { } err) return err;
        if (r.CheckEof() is { } trailing) return trailing;
        if (map && target is Dictionary<string, object?> existing)
            foreach (var (k, v) in (Dictionary<string, object?>)value!) existing[k] = v;
        else target = value;
        return null;
    }

    /// <summary>
    /// A JSON text that jsontext's decoder refuses. <see cref="Error"/> is its text. <see cref="Prefix"/> is what it read
    /// before, closed so that it can be parsed (null when it read no value), with <see cref="Open"/> of its containers,
    /// from the root down each last value, not finished: json v2 decodes token by token, so a value of the wrong type
    /// before the mistake is the error Go gives (<see cref="GoShape.FirstError"/>).
    /// </summary>
    internal sealed record Broken(string Error, byte[]? Prefix, int Open, byte[] Data)
    {
        /// <summary>
        /// The error when what lies <paramref name="depth"/> containers deep is read whole, as a type with an UnmarshalJSON
        /// of its own gets it (consumeValue): the checks are the same, but some have another text there.
        /// </summary>
        public string ErrorFrom(int depth)
        {
            var r = new Reader(Data, build: false, depth);
            var start = r.SkipSpace();
            return start < Data.Length && Kind(Data[start]) is '{' or '[' && r.ReadValue(start, out _) is { } error ? error : Error;
        }
    }

    /// <summary>
    /// jsontext's error for the first value of <paramref name="data"/>, or null when it is valid; with
    /// <paramref name="whole"/> (json.Unmarshal) only white space may follow it.
    /// </summary>
    internal static Broken? FirstError(byte[] data, bool whole)
    {
        var r = new Reader(data, build: false);
        var start = r.SkipSpace();
        if (start == data.Length) return new Broken(r.SyntaxError("unexpected EOF", start, []), null, 0, data);
        var stack = new List<Frame>();
        var error = Kind(data[start]) is '{' or '[' ? r.ReadValue(start, out _, stack) : r.ReadScalar(start, out _, []);
        if (error is null) return whole && r.CheckEof(out var end) is { } trailing ? new Broken(trailing, data[..end], 0, data) : null;
        if (stack.Count == 0) return new Broken(error, null, 0, data);
        var prefix = new MemoryStream();
        prefix.Write(data, 0, stack[^1].End);
        for (var i = stack.Count - 1; i >= 0; i--)
        {
            // a name without its value
            if (stack[i].IsObject && stack[i].Count % 2 == 1 && i == stack.Count - 1) prefix.Write(":null"u8);
            prefix.WriteByte(stack[i].IsObject ? (byte)'}' : (byte)']');
        }
        return new Broken(error, prefix.ToArray(), stack.Count, data);
    }

    /// <summary>The type's name in an error: Go names only the kind of a type whose name has more than 100 characters.</summary>
    internal static string TypeName(string goType) => goType.Length <= 100 ? goType
        : goType[0] == '[' ? "slice"
        : goType[0] == '*' ? "ptr"
        : goType.StartsWith("map[", StringComparison.Ordinal) ? "map"
        : goType.StartsWith("struct {", StringComparison.Ordinal) ? "struct"
        : goType;

    /// <summary>" within "/a/b"", with a long pointer shortened in the middle; nothing for the root.</summary>
    internal static string Within(string pointer) =>
        pointer.Length == 0 ? "" : " within " + GoJsonV1.QuoteBytes(GoJsonWriter.TruncatePointer(Encoding.UTF8.GetBytes(pointer), 100));

    private static string KindError(char kind, string goType, int offset) =>
        "json: cannot unmarshal JSON " + KindName(kind) + " into Go " + TypeName(goType) + (offset > 0 ? " after offset " + offset.ToString(CultureInfo.InvariantCulture) : "");

    private static string KindName(char kind) => kind switch
    {
        'n' => "null",
        't' or 'f' => "boolean",
        '"' => "string",
        '0' => "number",
        '{' => "object",
        _ => "array",
    };

    // jsontext's Kind.normalize: a number by its first byte
    private static char Kind(byte b) => b switch
    {
        (byte)'-' or (>= (byte)'0' and <= (byte)'9') => '0',
        _ => (char)b,
    };

    private sealed class Frame
    {
        public bool IsObject;
        public int Count; // tokens read in it (an object counts names and values)
        public int End; // where the last of them ends
        public string? Name;
        public List<object?>? List;
        public Dictionary<string, object?>? Map;
        public HashSet<string>? Names;
    }

    // build: make the values; without it only check the text (then a number may be of any size)
    // wholeFrom: how many containers deep a value is read whole (Broken.ErrorFrom)
    private sealed class Reader(byte[] buf, bool build = true, int wholeFrom = int.MaxValue)
    {
        private int _pos;

        public int SkipSpace()
        {
            while (_pos < buf.Length && buf[_pos] is (byte)' ' or (byte)'\t' or (byte)'\n' or (byte)'\r') _pos++;
            return _pos;
        }

        // unmarshalFull's CheckEOF: only whitespace may follow the value.
        public string? CheckEof() => CheckEof(out _);

        public string? CheckEof(out int end)
        {
            end = _pos;
            var p = SkipSpace();
            return p == buf.Length ? null : SyntaxError(InvalidCharacter(p, "after top-level value"), p, []);
        }

        // An object or array from its first byte, token by token (ReadToken's checks), into Go's any values.
        public string? ReadValue(int start, out object? value) => ReadValue(start, out value, []);

        // After an error, the stack holds the containers that were open.
        public string? ReadValue(int start, out object? value, List<Frame> stack)
        {
            value = null;
            object? root = null;
            _pos = start;
            while (true)
            {
                var top = stack.Count > 0 ? stack[^1] : null;
                var p = SkipSpace();
                if (p == buf.Length) return SyntaxError("unexpected EOF", p, Pointer(stack, 0));
                // the delimiter the state needs before the next token
                // checkDelim reports where the previous token ended (past its whitespace): the delimiter, or the token
                var afterPrevious = p;
                var next = Kind(buf[p]);
                byte delim = 0;
                if (stack.Count > wholeFrom)
                {
                    if (WholeDelim(ref p, stack) is { } wrong) return wrong;
                    next = Kind(buf[p]);
                    delim = NeedDelim(top, next); // just checked
                }
                else if (buf[p] is (byte)':' or (byte)',')
                {
                    delim = buf[p];
                    _pos = p + 1;
                    p = SkipSpace();
                    if (p == buf.Length)
                    {
                        // checkDelimBeforeIOError: a string would be valid next, so the delimiter is checked against it
                        if (NeedDelim(top, '"') != delim) return DelimError(top, '"', afterPrevious, stack);
                        return SyntaxError("unexpected EOF", p, Pointer(stack, 0));
                    }
                    next = Kind(buf[p]);
                }
                if (NeedDelim(top, next) != delim) return DelimError(top, next, afterPrevious, stack);
                object? item;
                switch (next)
                {
                    case '{' or '[':
                        if (top is not null && top.IsObject && top.Count % 2 == 0) return SyntaxError("object member name must be a string", p, Pointer(stack, 1));
                        if (stack.Count == MaxDepth) return SyntaxError("exceeded max depth", p, Pointer(stack, 1));
                        var frame = new Frame { IsObject = next == '{', End = p + 1 };
                        if (frame.IsObject) frame.Names = new(StringComparer.Ordinal);
                        if (build && frame.IsObject) frame.Map = new(StringComparer.Ordinal);
                        else if (build) frame.List = [];
                        object? container = frame.IsObject ? frame.Map : frame.List;
                        if (top is null) root = container;
                        else Add(top, container);
                        stack.Add(frame);
                        _pos = p + 1;
                        continue;
                    case '}' or ']':
                        if (top is null || top.IsObject != (next == '}'))
                        {
                            // errMismatchDelim, worded by where the decoder was
                            if (top is null || top.Count == 0) return SyntaxError(InvalidCharacter(p, "at start of value"), p, Pointer(stack, 1));
                            var where = top.IsObject ? "after object value (expecting ',' or '}')" : "after array element (expecting ',' or ']')";
                            return SyntaxError(InvalidCharacter(p, where), p, Parent(stack));
                        }
                        if (top.IsObject && top.Count % 2 == 1) return SyntaxError(InvalidCharacter(p, "at start of value"), p, Pointer(stack, 1));
                        stack.RemoveAt(stack.Count - 1);
                        _pos = p + 1;
                        if (stack.Count == 0)
                        {
                            value = root;
                            return null;
                        }
                        stack[^1].End = _pos;
                        continue;
                }
                if (ReadScalar(p, out item, stack) is { } error) return error;
                if (top!.IsObject && top.Count % 2 == 0)
                {
                    if (next != '"') return SyntaxError("object member name must be a string", p, Pointer(stack, 1));
                    var name = (string)item!;
                    if (!top.Names!.Add(name))
                        return "jsontext: duplicate object member name " + Mail.GoMime.Quote(name) + Within(Pointer(stack, -1));
                    top.Name = name;
                    top.Count++;
                    top.End = _pos;
                    continue;
                }
                Add(top, item);
                top.End = _pos;
            }
        }

        private static void Add(Frame top, object? item)
        {
            if (top.Map is not null) top.Map[top.Name!] = item;
            else top.List?.Add(item);
            top.Count++;
        }

        // The parent of the pointer to the token about to be read: Go says that a wrong closing bracket is a problem there.
        private static List<string> Parent(List<Frame> stack)
        {
            var pointer = Pointer(stack, 1);
            if (pointer.Count > 0) pointer.RemoveAt(pointer.Count - 1);
            return pointer;
        }

        // consumeObject and consumeArray up to the next name, value or closing bracket, at p.
        private string? WholeDelim(ref int p, List<Frame> stack)
        {
            var top = stack[^1];
            var end = top.IsObject ? (byte)'}' : (byte)']';
            if (top.IsObject && top.Count % 2 == 1)
            {
                if (buf[p] != ':') return SyntaxError(InvalidCharacter(p, "after object name (expecting ':')"), p, Pointer(stack, 0));
            }
            else if (buf[p] == end) return null;
            else if (top.Count > 0 && buf[p] != ',')
                return SyntaxError(InvalidCharacter(p, top.IsObject ? "after object value (expecting ',' or '}')" : "after array element (expecting ',' or ']')"), p, Pointer(stack, -1));
            if (top.Count > 0)
            {
                _pos = p + 1;
                p = SkipSpace();
                if (p == buf.Length) return SyntaxError("unexpected EOF", p, Pointer(stack, 0));
            }
            if (top.IsObject && top.Count % 2 == 0)
                return buf[p] == '"' ? null : SyntaxError(InvalidCharacter(p, "at start of string (expecting '\"')"), p, Pointer(stack, -1));
            if (buf[p] is not ((byte)',' or (byte)':' or (byte)'}' or (byte)']')) return null;
            return SyntaxError(InvalidCharacter(p, "at start of value"), p, Pointer(stack, 1));
        }

        // needDelim: ':' after an object name, ',' after a member or element (not before an end), else none.
        private static byte NeedDelim(Frame? top, char next)
        {
            if (top is null) return 0;
            if (top.IsObject && top.Count % 2 == 1) return (byte)':';
            if (top.Count > 0 && next is not ('}' or ']')) return (byte)',';
            return 0;
        }

        private string DelimError(Frame? top, char next, int at, List<Frame> stack)
        {
            var where = "at start of value";
            switch (NeedDelim(top, next))
            {
                case (byte)':': where = "after object name (expecting ':')"; break;
                case (byte)',': where = top!.IsObject ? "after object value (expecting ',' or '}')" : "after array element (expecting ',' or ']')"; break;
            }
            return SyntaxError(InvalidCharacter(at, where), at, Pointer(stack, 0));
        }

        // A literal, string or number token from p: its value, or jsontext's error.
        public string? ReadScalar(int p, out object? value, List<Frame> stack)
        {
            value = null;
            switch (Kind(buf[p]))
            {
                case 'n': return Literal(p, "null", null, out value, stack);
                case 't': return Literal(p, "true", true, out value, stack);
                case 'f': return Literal(p, "false", false, out value, stack);
                case '"': return String(p, out value, stack);
                case '0': return Number(p, out value, stack);
                default: return SyntaxError(InvalidCharacter(p, "at start of value"), p, Pointer(stack, 1));
            }
        }

        private string? Literal(int p, string lit, object? result, out object? value, List<Frame> stack)
        {
            value = result;
            for (var i = 0; i < lit.Length; i++)
            {
                if (p + i == buf.Length) return SyntaxError("unexpected EOF", buf.Length, Pointer(stack, 1));
                if (buf[p + i] != lit[i])
                    return SyntaxError(InvalidCharacter(p + i, "in literal " + lit + " (expecting " + QuoteRune(lit[i]) + ")"), p + i, Pointer(stack, 1));
            }
            _pos = p + lit.Length;
            return null;
        }

        private string? String(int p, out object? value, List<Frame> stack)
        {
            value = null;
            var sb = new StringBuilder();
            var n = p + 1;
            var plainStart = n;
            while (true)
            {
                if (n >= buf.Length) return SyntaxError("unexpected EOF", buf.Length, Pointer(stack, 1));
                var c = buf[n];
                if (c == '"')
                {
                    sb.Append(Encoding.UTF8.GetString(buf, plainStart, n - plainStart));
                    _pos = n + 1;
                    value = sb.ToString();
                    return null;
                }
                if (c < 0x20) return SyntaxError(InvalidCharacter(n, "in string (expecting non-control character)"), n, Pointer(stack, 1));
                if (c == '\\')
                {
                    sb.Append(Encoding.UTF8.GetString(buf, plainStart, n - plainStart));
                    if (n + 1 >= buf.Length) return SyntaxError("unexpected EOF", n, Pointer(stack, 1));
                    var e = buf[n + 1];
                    switch (e)
                    {
                        case (byte)'"': sb.Append('"'); n += 2; break;
                        case (byte)'\\': sb.Append('\\'); n += 2; break;
                        case (byte)'/': sb.Append('/'); n += 2; break;
                        case (byte)'b': sb.Append('\b'); n += 2; break;
                        case (byte)'f': sb.Append('\f'); n += 2; break;
                        case (byte)'n': sb.Append('\n'); n += 2; break;
                        case (byte)'r': sb.Append('\r'); n += 2; break;
                        case (byte)'t': sb.Append('\t'); n += 2; break;
                        case (byte)'u':
                            if (n + 6 > buf.Length)
                                return SyntaxError(IsEscapeStart(n, lowSurrogate: false) ? "unexpected EOF" : InvalidEscape(n, 6), n, Pointer(stack, 1));
                            if (!TryHex(n + 2, out var v1)) return SyntaxError(InvalidEscape(n, 6), n, Pointer(stack, 1));
                            sb.Append((char)v1);
                            n += 6;
                            if (!char.IsSurrogate((char)v1)) break;
                            // half of a pair needs the other half
                            if (n + 6 > buf.Length)
                                return SyntaxError(IsEscapeStart(n, lowSurrogate: true) ? "unexpected EOF" : InvalidEscape(n - 6, 12), n - 6, Pointer(stack, 1));
                            if (buf[n] != '\\' || buf[n + 1] != 'u' || !TryHex(n + 2, out var v2) || !char.IsSurrogatePair((char)v1, (char)v2))
                                return SyntaxError(InvalidEscape(n - 6, 12), n - 6, Pointer(stack, 1));
                            sb.Append((char)v2);
                            n += 6;
                            break;
                        default:
                            return SyntaxError(InvalidEscape(n, 2), n, Pointer(stack, 1));
                    }
                    plainStart = n;
                    continue;
                }
                if (c >= 0x80)
                {
                    var status = System.Text.Rune.DecodeFromUtf8(buf.AsSpan(n), out _, out var len);
                    if (status != System.Buffers.OperationStatus.Done)
                        return SyntaxError(status == System.Buffers.OperationStatus.NeedMoreData ? "unexpected EOF" : "invalid UTF-8", n, Pointer(stack, 1));
                    n += len;
                    continue;
                }
                n++;
            }
        }

        // jsonwire's hasEscapedUTF16Prefix: whether what is left of the text can be the start of a \uXXXX (of a low surrogate).
        private bool IsEscapeStart(int n, bool lowSurrogate)
        {
            var left = buf.AsSpan(n);
            for (var i = 0; i < left.Length; i++)
            {
                var c = left[i];
                if (i == 0 ? c != '\\' : i == 1 ? c != 'u' : !char.IsAsciiHexDigit((char)c)) return false;
                if (lowSurrogate && (i == 2 && (c | 0x20) != 'd' || i == 3 && (c | 0x20) is < 'c' or > 'f')) return false;
            }
            return true;
        }

        private bool TryHex(int at, out int value) =>
            int.TryParse(Encoding.ASCII.GetString(buf, at, 4), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out value)
            && buf.AsSpan(at, 4).IndexOfAnyExcept("0123456789abcdefABCDEF"u8) < 0;

        private string InvalidEscape(int at, int length)
        {
            var what = buf.AsSpan(at, Math.Min(length, buf.Length - at));
            return (what.Length > 6 ? "invalid surrogate pair " : "invalid escape sequence ") + WhatText(what) + " in string";
        }

        private string? Number(int p, out object? value, List<Frame> stack)
        {
            value = null;
            var n = p; // a number that is cut off is reported where it starts, as Go can't tell yet that it isn't complete
            if (buf[n] == '-') n++;
            if (n >= buf.Length) return SyntaxError("unexpected EOF", p, Pointer(stack, 1));
            if (buf[n] == '0') n++;
            else if (buf[n] is >= (byte)'1' and <= (byte)'9')
                while (n < buf.Length && buf[n] is >= (byte)'0' and <= (byte)'9') n++;
            else return SyntaxError(InvalidCharacter(n, "in number (expecting digit)"), n, Pointer(stack, 1));
            if (n < buf.Length && buf[n] == '.')
            {
                n++;
                if (n >= buf.Length) return SyntaxError("unexpected EOF", p, Pointer(stack, 1));
                if (buf[n] is < (byte)'0' or > (byte)'9') return SyntaxError(InvalidCharacter(n, "in number (expecting digit)"), n, Pointer(stack, 1));
                while (n < buf.Length && buf[n] is >= (byte)'0' and <= (byte)'9') n++;
            }
            if (n < buf.Length && buf[n] is (byte)'e' or (byte)'E')
            {
                n++;
                if (n < buf.Length && buf[n] is (byte)'+' or (byte)'-') n++;
                if (n >= buf.Length) return SyntaxError("unexpected EOF", p, Pointer(stack, 1));
                if (buf[n] is < (byte)'0' or > (byte)'9') return SyntaxError(InvalidCharacter(n, "in number (expecting digit)"), n, Pointer(stack, 1));
                while (n < buf.Length && buf[n] is >= (byte)'0' and <= (byte)'9') n++;
            }
            _pos = n;
            if (!build) return null;
            var text = Encoding.ASCII.GetString(buf, p, n - p);
            var d = double.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture);
            if (double.IsInfinity(d))
                return "json: cannot unmarshal JSON number " + (text.Length < 100 ? text + " " : "") + "into Go float64" + Within(Pointer(stack, 1)) + ": value out of range";
            value = d;
            return null;
        }

        private string InvalidCharacter(int at, string where)
        {
            var rest = buf.AsSpan(at);
            string what;
            if (System.Text.Rune.DecodeFromUtf8(rest, out var rune, out var consumed) != System.Buffers.OperationStatus.Done)
                what = "'\\x" + rest[0].ToString("x", CultureInfo.InvariantCulture) + "'";
            else what = QuoteRune(rune);
            _ = consumed;
            return ("invalid character " + what + " " + where).TrimEnd(' ');
        }

        // jsonwire's InvalidTextError: one character quoted as a rune; else quoted when it holds odd characters; else in backquotes
        private static string WhatText(ReadOnlySpan<byte> bytes)
        {
            var what = Encoding.UTF8.GetString(bytes);
            var needEscape = what.Any(c => c == '`' || c == '\uFFFD' || char.IsWhiteSpace(c) || char.IsControl(c));
            return needEscape ? GoJsonV1.QuoteBytes(bytes) : "`" + what + "`";
        }

        public string SyntaxError(string err, int offset, List<string> pointer) =>
            "jsontext: " + err + Within(pointer) + (offset > 0 ? " after offset " + offset.ToString(CultureInfo.InvariantCulture) : "");

        // The JSON pointer to where the decoder is: each open array's element index and each object's member name;
        // where +1 points at the token about to be read, 0 at the member whose value is about to be read (else at the open
        // container), -1 at the open container.
        private static List<string> Pointer(List<Frame> stack, int where)
        {
            var tokens = new List<string>(stack.Count);
            for (var i = 0; i < stack.Count; i++)
            {
                var f = stack[i];
                var last = i == stack.Count - 1;
                if (last && (where < 0 || where == 0 && !(f.IsObject && f.Count % 2 == 1))) break;
                if (f.IsObject)
                {
                    if (f.Count == 0 || (last && where > 0 && f.Count % 2 == 0)) break;
                    tokens.Add(f.Name!);
                }
                else
                {
                    var index = last && where > 0 ? f.Count : f.Count - 1;
                    if (index < 0) break;
                    tokens.Add(index.ToString(CultureInfo.InvariantCulture));
                }
            }
            return tokens;
        }

        private static string Within(List<string> pointer)
        {
            var sb = new StringBuilder();
            foreach (var t in pointer) sb.Append('/').Append(GoShape.Escape(t));
            return GoJsonText.Within(sb.ToString());
        }
    }

    /// <summary>Go's strconv.QuoteRune: the rune in single quotes, escaped as Go escapes it.</summary>
    internal static string QuoteRune(System.Text.Rune r)
    {
        if (r.Value == '\'') return "'\\''";
        var q = Mail.GoMime.Quote(r.ToString());
        var inner = q[1..^1].Replace("\\\"", "\"");
        return "'" + inner + "'";
    }

    private static string QuoteRune(char c) => QuoteRune(new System.Text.Rune(c));
}
