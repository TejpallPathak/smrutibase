using System.Text;

namespace SmrutiBase.Mail;

internal enum HtmlTokenType { Error, Text, StartTag, EndTag, SelfClosingTag, Comment, Doctype }

internal record struct HtmlAttr(string Namespace, string Key, string Val);

/// <summary>A token as golang.org/x/net/html's Token has it. Data is the lowercased tag name for tags.</summary>
internal sealed class HtmlToken
{
    public HtmlTokenType Type;
    public string Data = "";
    public List<HtmlAttr> Attr = [];

    /// <summary>Go's DataAtom, as a name: for a token it is always the (lowercased) tag name.</summary>
    public string Atom() => Data;
}

/// <summary>
/// A port of golang.org/x/net/html's Tokenizer (token.go, v0.61.0) over a complete document in memory: the same
/// state machine on bytes, including raw text and RCDATA elements, the script data escape states, comments with
/// their abrupt ends, doctypes, CDATA in foreign content, attributes (lowercased, later duplicates dropped),
/// newline normalisation, NUL handling and entity decoding.
/// </summary>
internal sealed class HtmlTokenizer(byte[] buf)
{
    private readonly byte[] _buf = buf;
    private HtmlTokenType _tt;
    private bool _eof;
    private int _rawStart, _rawEnd;
    private int _dataStart, _dataEnd;
    private (int Start, int End) _pendingKey, _pendingVal;
    private readonly List<((int Start, int End) Key, (int Start, int End) Val)> _attr = [];
    private readonly HashSet<string> _attrNames = [];
    private string _rawTag = "";
    private bool _textIsRaw;
    private bool _convertNul;
    private bool _allowCData;

    public bool Eof => _eof;
    public void AllowCData(bool allow) => _allowCData = allow;
    public void NextIsNotRawText() => _rawTag = "";

    private byte ReadByte()
    {
        if (_rawEnd >= _buf.Length)
        {
            _eof = true;
            return 0;
        }
        return _buf[_rawEnd++];
    }

    private void SkipWhiteSpace()
    {
        if (_eof) return;
        while (true)
        {
            var c = ReadByte();
            if (_eof) return;
            if (c is not ((byte)' ' or (byte)'\n' or (byte)'\r' or (byte)'\t' or (byte)'\f'))
            {
                _rawEnd--;
                return;
            }
        }
    }

    private void ReadRawOrRcdata()
    {
        if (_rawTag == "script")
        {
            ReadScript();
            _textIsRaw = true;
            _rawTag = "";
            return;
        }
        while (true)
        {
            var c = ReadByte();
            if (_eof) break;
            if (c != '<') continue;
            c = ReadByte();
            if (_eof) break;
            if (c != '/')
            {
                _rawEnd--;
                continue;
            }
            if (ReadRawEndTag() || _eof) break;
        }
        _dataEnd = _rawEnd;
        // A textarea or title can contain character references; the other raw elements can't.
        _textIsRaw = _rawTag != "textarea" && _rawTag != "title";
        _rawTag = "";
    }

    private bool ReadRawEndTag()
    {
        for (var i = 0; i < _rawTag.Length; i++)
        {
            var c = ReadByte();
            if (_eof) return false;
            if (c != _rawTag[i] && c != _rawTag[i] - ('a' - 'A'))
            {
                _rawEnd--;
                return false;
            }
        }
        var d = ReadByte();
        if (_eof) return false;
        if (d is (byte)' ' or (byte)'\n' or (byte)'\r' or (byte)'\t' or (byte)'\f' or (byte)'/' or (byte)'>')
        {
            // The 3 is 2 for the leading "</" plus 1 for the trailing character c.
            _rawEnd -= 3 + _rawTag.Length;
            return true;
        }
        _rawEnd--;
        return false;
    }

    private enum S
    {
        Data, LessThanSign, EndTagOpen, EscapeStart, EscapeStartDash, Escaped, EscapedDash, EscapedDashDash,
        EscapedLessThanSign, EscapedEndTagOpen, DoubleEscapeStart, DoubleEscaped, DoubleEscapedDash,
        DoubleEscapedDashDash, DoubleEscapedLessThanSign, DoubleEscapeEnd,
    }

    /// <summary>readScript: the script data states of the HTML5 tokenizer.</summary>
    private void ReadScript()
    {
        var state = S.Data;
        byte c;
        while (true)
        {
            switch (state)
            {
                case S.Data:
                    c = ReadByte();
                    if (_eof) { _dataEnd = _rawEnd; return; }
                    if (c == '<') state = S.LessThanSign;
                    break;
                case S.LessThanSign:
                    c = ReadByte();
                    if (_eof) { _dataEnd = _rawEnd; return; }
                    if (c == '/') state = S.EndTagOpen;
                    else if (c == '!') state = S.EscapeStart;
                    else { _rawEnd--; state = S.Data; }
                    break;
                case S.EndTagOpen:
                    if (ReadRawEndTag() || _eof) { _dataEnd = _rawEnd; return; }
                    state = S.Data;
                    break;
                case S.EscapeStart:
                    c = ReadByte();
                    if (_eof) { _dataEnd = _rawEnd; return; }
                    if (c == '-') state = S.EscapeStartDash;
                    else { _rawEnd--; state = S.Data; }
                    break;
                case S.EscapeStartDash:
                    c = ReadByte();
                    if (_eof) { _dataEnd = _rawEnd; return; }
                    if (c == '-') state = S.EscapedDashDash;
                    else { _rawEnd--; state = S.Data; }
                    break;
                case S.Escaped:
                    c = ReadByte();
                    if (_eof) { _dataEnd = _rawEnd; return; }
                    state = c switch { (byte)'-' => S.EscapedDash, (byte)'<' => S.EscapedLessThanSign, _ => S.Escaped };
                    break;
                case S.EscapedDash:
                    c = ReadByte();
                    if (_eof) { _dataEnd = _rawEnd; return; }
                    state = c switch { (byte)'-' => S.EscapedDashDash, (byte)'<' => S.EscapedLessThanSign, _ => S.Escaped };
                    break;
                case S.EscapedDashDash:
                    c = ReadByte();
                    if (_eof) { _dataEnd = _rawEnd; return; }
                    state = c switch { (byte)'-' => S.EscapedDashDash, (byte)'<' => S.EscapedLessThanSign, (byte)'>' => S.Data, _ => S.Escaped };
                    break;
                case S.EscapedLessThanSign:
                    c = ReadByte();
                    if (_eof) { _dataEnd = _rawEnd; return; }
                    if (c == '/') state = S.EscapedEndTagOpen;
                    else if (c is >= (byte)'a' and <= (byte)'z' or >= (byte)'A' and <= (byte)'Z') state = S.DoubleEscapeStart;
                    else { _rawEnd--; state = S.Data; }
                    break;
                case S.EscapedEndTagOpen:
                    if (ReadRawEndTag() || _eof) { _dataEnd = _rawEnd; return; }
                    state = S.Escaped;
                    break;
                case S.DoubleEscapeStart:
                {
                    _rawEnd--;
                    var matched = true;
                    for (var i = 0; i < "script".Length; i++)
                    {
                        c = ReadByte();
                        if (_eof) { _dataEnd = _rawEnd; return; }
                        if (c != "script"[i] && c != "SCRIPT"[i])
                        {
                            _rawEnd--;
                            matched = false;
                            break;
                        }
                    }
                    if (!matched) { state = S.Escaped; break; }
                    c = ReadByte();
                    if (_eof) { _dataEnd = _rawEnd; return; }
                    if (c is (byte)' ' or (byte)'\n' or (byte)'\r' or (byte)'\t' or (byte)'\f' or (byte)'/' or (byte)'>') state = S.DoubleEscaped;
                    else { _rawEnd--; state = S.Escaped; }
                    break;
                }
                case S.DoubleEscaped:
                    c = ReadByte();
                    if (_eof) { _dataEnd = _rawEnd; return; }
                    state = c switch { (byte)'-' => S.DoubleEscapedDash, (byte)'<' => S.DoubleEscapedLessThanSign, _ => S.DoubleEscaped };
                    break;
                case S.DoubleEscapedDash:
                    c = ReadByte();
                    if (_eof) { _dataEnd = _rawEnd; return; }
                    state = c switch { (byte)'-' => S.DoubleEscapedDashDash, (byte)'<' => S.DoubleEscapedLessThanSign, _ => S.DoubleEscaped };
                    break;
                case S.DoubleEscapedDashDash:
                    c = ReadByte();
                    if (_eof) { _dataEnd = _rawEnd; return; }
                    state = c switch { (byte)'-' => S.DoubleEscapedDashDash, (byte)'<' => S.DoubleEscapedLessThanSign, (byte)'>' => S.Data, _ => S.DoubleEscaped };
                    break;
                case S.DoubleEscapedLessThanSign:
                    c = ReadByte();
                    if (_eof) { _dataEnd = _rawEnd; return; }
                    if (c == '/') state = S.DoubleEscapeEnd;
                    else { _rawEnd--; state = S.DoubleEscaped; }
                    break;
                case S.DoubleEscapeEnd:
                    if (ReadRawEndTag())
                    {
                        _rawEnd += "</script>".Length;
                        state = S.Escaped;
                        break;
                    }
                    if (_eof) { _dataEnd = _rawEnd; return; }
                    state = S.DoubleEscaped;
                    break;
            }
        }
    }

    private void ReadComment()
    {
        _dataStart = _rawEnd;
        var dashCount = 0;
        var beginning = true;
        while (true)
        {
            var c = ReadByte();
            if (_eof)
            {
                _dataEnd = AbruptCommentDataEnd();
                break;
            }
            if (c == '-')
            {
                dashCount++;
                continue;
            }
            if (c == '>')
            {
                if (dashCount >= 2 || beginning)
                {
                    _dataEnd = _rawEnd - "-->".Length;
                    break;
                }
            }
            else if (c == '!' && dashCount >= 2)
            {
                c = ReadByte();
                if (_eof)
                {
                    _dataEnd = AbruptCommentDataEnd();
                    break;
                }
                if (c == '>')
                {
                    _dataEnd = _rawEnd - "--!>".Length;
                    break;
                }
                if (c == '-')
                {
                    dashCount = 1;
                    beginning = false;
                    continue;
                }
            }
            dashCount = 0;
            beginning = false;
        }
        if (_dataEnd < _dataStart) _dataEnd = _dataStart;
    }

    private int AbruptCommentDataEnd()
    {
        var raw = _buf.AsSpan(_rawStart, _rawEnd - _rawStart);
        if (raw.Length >= 4)
        {
            raw = raw[4..];
            if (raw.EndsWith("--!"u8)) return _rawEnd - 3;
            if (raw.EndsWith("--"u8)) return _rawEnd - 2;
            if (raw.EndsWith("-"u8)) return _rawEnd - 1;
        }
        return _rawEnd;
    }

    private void ReadUntilCloseAngle()
    {
        _dataStart = _rawEnd;
        while (true)
        {
            var c = ReadByte();
            if (_eof)
            {
                _dataEnd = _rawEnd;
                return;
            }
            if (c == '>')
            {
                _dataEnd = _rawEnd - 1;
                return;
            }
        }
    }

    private HtmlTokenType ReadMarkupDeclaration()
    {
        _dataStart = _rawEnd;
        Span<byte> c = stackalloc byte[2];
        for (var i = 0; i < 2; i++)
        {
            c[i] = ReadByte();
            if (_eof)
            {
                _dataEnd = _rawEnd;
                if (i == 1 && c[0] == '>') _dataEnd--;
                return HtmlTokenType.Comment;
            }
        }
        if (c[0] == '-' && c[1] == '-')
        {
            ReadComment();
            return HtmlTokenType.Comment;
        }
        _rawEnd -= 2;
        if (ReadDoctype()) return HtmlTokenType.Doctype;
        if (_allowCData && ReadCData())
        {
            _convertNul = true;
            return HtmlTokenType.Text;
        }
        // It's a bogus comment.
        ReadUntilCloseAngle();
        return HtmlTokenType.Comment;
    }

    private bool ReadDoctype()
    {
        const string s = "DOCTYPE";
        for (var i = 0; i < s.Length; i++)
        {
            var c = ReadByte();
            if (_eof)
            {
                // Go resets the EOF here: the bytes are read again as a bogus comment.
                _rawEnd = _dataStart;
                _eof = false;
                return false;
            }
            if (c != s[i] && c != s[i] + ('a' - 'A'))
            {
                _rawEnd = _dataStart;
                return false;
            }
        }
        SkipWhiteSpace();
        if (_eof)
        {
            _dataStart = _rawEnd;
            _dataEnd = _rawEnd;
            return true;
        }
        ReadUntilCloseAngle();
        return true;
    }

    private bool ReadCData()
    {
        const string s = "[CDATA[";
        for (var i = 0; i < s.Length; i++)
        {
            var c = ReadByte();
            if (_eof)
            {
                _rawEnd = _dataStart;
                _eof = false;
                return false;
            }
            if (c != s[i])
            {
                _rawEnd = _dataStart;
                return false;
            }
        }
        _dataStart = _rawEnd;
        var brackets = 0;
        while (true)
        {
            var c = ReadByte();
            if (_eof)
            {
                _dataEnd = _rawEnd;
                return true;
            }
            switch (c)
            {
                case (byte)']':
                    brackets++;
                    break;
                case (byte)'>':
                    if (brackets >= 2)
                    {
                        _dataEnd = _rawEnd - "]]>".Length;
                        return true;
                    }
                    brackets = 0;
                    break;
                default:
                    brackets = 0;
                    break;
            }
        }
    }

    private bool StartTagIn(params string[] ss)
    {
        foreach (var s in ss)
        {
            if (_dataEnd - _dataStart != s.Length) continue;
            var match = true;
            for (var i = 0; i < s.Length; i++)
            {
                var c = _buf[_dataStart + i];
                if (c is >= (byte)'A' and <= (byte)'Z') c += 'a' - 'A';
                if (c != s[i]) { match = false; break; }
            }
            if (match) return true;
        }
        return false;
    }

    private HtmlTokenType ReadStartTag()
    {
        ReadTag(true);
        if (_eof) return HtmlTokenType.Error;
        // Several tags flag the tokenizer's next token as raw.
        var c = _buf[_dataStart];
        if (c is >= (byte)'A' and <= (byte)'Z') c += 'a' - 'A';
        var raw = c switch
        {
            (byte)'i' => StartTagIn("iframe"),
            (byte)'n' => StartTagIn("noembed", "noframes", "noscript"),
            (byte)'p' => StartTagIn("plaintext"),
            (byte)'s' => StartTagIn("script", "style"),
            (byte)'t' => StartTagIn("textarea", "title"),
            (byte)'x' => StartTagIn("xmp"),
            _ => false,
        };
        if (raw) _rawTag = Encoding.UTF8.GetString(_buf, _dataStart, _dataEnd - _dataStart).ToLowerInvariant();
        // Look for a self-closing token (e.g. <br/>), but not when the '/' ends an unquoted attribute value.
        var nAttrs = _attr.Count;
        if (_buf[_rawEnd - 2] == '/' && (nAttrs == 0 || _rawEnd - 2 != _attr[nAttrs - 1].Val.End - 1)) return HtmlTokenType.SelfClosingTag;
        return HtmlTokenType.StartTag;
    }

    private void ReadTag(bool saveAttr)
    {
        _attr.Clear();
        _attrNames.Clear();
        ReadTagName();
        SkipWhiteSpace();
        if (_eof) return;
        while (true)
        {
            var c = ReadByte();
            if (_eof || c == '>') break;
            _rawEnd--;
            ReadTagAttrKey();
            ReadTagAttrVal();
            // Save pendingAttr if saveAttr and that attribute has a non-empty key and isn't a duplicate.
            var key = Lower(_buf.AsSpan(_pendingKey.Start, _pendingKey.End - _pendingKey.Start));
            if (saveAttr && _pendingKey.Start != _pendingKey.End && _attrNames.Add(key)) _attr.Add((_pendingKey, _pendingVal));
            SkipWhiteSpace();
            if (_eof) break;
        }
    }

    private void ReadTagName()
    {
        _dataStart = _rawEnd - 1;
        while (true)
        {
            var c = ReadByte();
            if (_eof)
            {
                _dataEnd = _rawEnd;
                return;
            }
            switch (c)
            {
                case (byte)' ' or (byte)'\n' or (byte)'\r' or (byte)'\t' or (byte)'\f':
                    _dataEnd = _rawEnd - 1;
                    return;
                case (byte)'/' or (byte)'>':
                    _rawEnd--;
                    _dataEnd = _rawEnd;
                    return;
            }
        }
    }

    private void ReadTagAttrKey()
    {
        _pendingKey.Start = _rawEnd;
        while (true)
        {
            var c = ReadByte();
            if (_eof)
            {
                _pendingKey.End = _rawEnd;
                return;
            }
            if (c == '=' && _pendingKey.Start + 1 == _rawEnd) continue; // a leading '=' is part of the name
            if (c is (byte)'=' or (byte)' ' or (byte)'\n' or (byte)'\r' or (byte)'\t' or (byte)'\f' or (byte)'/' or (byte)'>')
            {
                _rawEnd--;
                _pendingKey.End = _rawEnd;
                return;
            }
        }
    }

    private void ReadTagAttrVal()
    {
        _pendingVal = (_rawEnd, _rawEnd);
        SkipWhiteSpace();
        if (_eof) return;
        var c = ReadByte();
        if (_eof) return;
        if (c == '/') return; // a trailing '/' is ignored
        if (c != '=')
        {
            _rawEnd--;
            return;
        }
        SkipWhiteSpace();
        if (_eof) return;
        var quote = ReadByte();
        if (_eof) return;
        switch (quote)
        {
            case (byte)'>':
                _rawEnd--;
                return;
            case (byte)'\'' or (byte)'"':
                _pendingVal.Start = _rawEnd;
                while (true)
                {
                    c = ReadByte();
                    if (_eof)
                    {
                        _pendingVal.End = _rawEnd;
                        return;
                    }
                    if (c == quote)
                    {
                        _pendingVal.End = _rawEnd - 1;
                        return;
                    }
                }
            default:
                _pendingVal.Start = _rawEnd - 1;
                while (true)
                {
                    c = ReadByte();
                    if (_eof)
                    {
                        _pendingVal.End = _rawEnd;
                        return;
                    }
                    switch (c)
                    {
                        case (byte)' ' or (byte)'\n' or (byte)'\r' or (byte)'\t' or (byte)'\f':
                            _pendingVal.End = _rawEnd - 1;
                            return;
                        case (byte)'>':
                            _rawEnd--;
                            _pendingVal.End = _rawEnd;
                            return;
                    }
                }
        }
    }

    /// <summary>Tokenizer.Next: scans the next token and returns its type.</summary>
    public HtmlTokenType Next()
    {
        _rawStart = _rawEnd;
        _dataStart = _rawEnd;
        _dataEnd = _rawEnd;
        if (_eof) return _tt = HtmlTokenType.Error;
        if (_rawTag.Length > 0)
        {
            if (_rawTag == "plaintext")
            {
                // Read everything up to EOF.
                while (!_eof) ReadByte();
                _dataEnd = _rawEnd;
                _textIsRaw = true;
            }
            else ReadRawOrRcdata();
            if (_dataEnd > _dataStart)
            {
                _convertNul = true;
                return _tt = HtmlTokenType.Text;
            }
        }
        _textIsRaw = false;
        _convertNul = false;

        while (true)
        {
            var c = ReadByte();
            if (_eof) break;
            if (c != '<') continue;
            // Check if the '<' we have just read is part of a tag, end tag, comment or doctype.
            c = ReadByte();
            if (_eof) break;
            HtmlTokenType tokenType;
            if (c is >= (byte)'a' and <= (byte)'z' or >= (byte)'A' and <= (byte)'Z') tokenType = HtmlTokenType.StartTag;
            else if (c == '/') tokenType = HtmlTokenType.EndTag;
            else if (c is (byte)'!' or (byte)'?') tokenType = HtmlTokenType.Comment; // "<!" a markup declaration, "<?" a bogus comment
            else
            {
                _rawEnd--;
                continue;
            }
            // We have a non-text token, but we might have accumulated some text before that.
            var x = _rawEnd - 2;
            if (_rawStart < x)
            {
                _rawEnd = x;
                _dataEnd = x;
                return _tt = HtmlTokenType.Text;
            }
            switch (tokenType)
            {
                case HtmlTokenType.StartTag:
                    return _tt = ReadStartTag();
                case HtmlTokenType.EndTag:
                    c = ReadByte();
                    if (_eof) goto done;
                    if (c == '>')
                    {
                        // "</>" does not generate a token at all, but it is reported as an empty comment.
                        return _tt = HtmlTokenType.Comment;
                    }
                    if (c is >= (byte)'a' and <= (byte)'z' or >= (byte)'A' and <= (byte)'Z')
                    {
                        ReadTag(false);
                        return _tt = _eof ? HtmlTokenType.Error : HtmlTokenType.EndTag;
                    }
                    _rawEnd--;
                    ReadUntilCloseAngle();
                    return _tt = HtmlTokenType.Comment;
                default:
                    if (c == '!') return _tt = ReadMarkupDeclaration();
                    _rawEnd--;
                    ReadUntilCloseAngle();
                    return _tt = HtmlTokenType.Comment;
            }
        }
        done:
        if (_rawStart < _rawEnd)
        {
            _dataEnd = _rawEnd;
            return _tt = HtmlTokenType.Text;
        }
        return _tt = HtmlTokenType.Error;
    }

    /// <summary>Tokenizer.Token: the current token with its text decoded.</summary>
    public HtmlToken Token()
    {
        var t = new HtmlToken { Type = _tt };
        switch (_tt)
        {
            case HtmlTokenType.Text or HtmlTokenType.Comment or HtmlTokenType.Doctype:
            {
                var s = ConvertNewlines(_buf.AsSpan(_dataStart, Math.Max(0, _dataEnd - _dataStart)).ToArray());
                if (_convertNul || _tt == HtmlTokenType.Comment) s = ReplaceNul(s);
                t.Data = _textIsRaw ? Encoding.UTF8.GetString(s) : Unescape(s, false);
                break;
            }
            case HtmlTokenType.StartTag or HtmlTokenType.SelfClosingTag or HtmlTokenType.EndTag:
            {
                t.Data = _dataStart < _dataEnd ? Lower(ReplaceNul(_buf.AsSpan(_dataStart, _dataEnd - _dataStart).ToArray())) : "";
                if (_tt != HtmlTokenType.EndTag)
                    foreach (var (key, val) in _attr)
                        t.Attr.Add(new("", Lower(ReplaceNul(_buf.AsSpan(key.Start, key.End - key.Start).ToArray())),
                            Unescape(ConvertNewlines(ReplaceNul(_buf.AsSpan(val.Start, val.End - val.Start).ToArray())), true)));
                break;
            }
        }
        return t;
    }

    private static byte[] ReplaceNul(byte[] s)
    {
        if (Array.IndexOf(s, (byte)0) < 0) return s;
        var o = new List<byte>(s.Length + 8);
        foreach (var b in s)
        {
            if (b == 0) o.AddRange("�"u8);
            else o.Add(b);
        }
        return [.. o];
    }

    /// <summary>ASCII-only lowercasing, as Go's lower.</summary>
    private static string Lower(ReadOnlySpan<byte> b)
    {
        var copy = b.ToArray();
        for (var i = 0; i < copy.Length; i++)
            if (copy[i] is >= (byte)'A' and <= (byte)'Z') copy[i] += 'a' - 'A';
        return Encoding.UTF8.GetString(copy);
    }

    private static string Lower(byte[] b) => Lower(b.AsSpan());

    /// <summary>convertNewlines: "\r\n" and a lone "\r" become "\n".</summary>
    internal static byte[] ConvertNewlines(byte[] s)
    {
        if (Array.IndexOf(s, (byte)'\r') < 0) return s;
        var o = new List<byte>(s.Length);
        for (var i = 0; i < s.Length; i++)
        {
            if (s[i] == '\r')
            {
                if (i + 1 < s.Length && s[i + 1] == '\n') i++;
                o.Add((byte)'\n');
            }
            else o.Add(s[i]);
        }
        return [.. o];
    }

    /// <summary>unescape: character references decoded as HTML5 says (legacy names without ';', attribute rules).</summary>
    internal static string Unescape(byte[] b, bool attribute)
    {
        var firstAmp = Array.IndexOf(b, (byte)'&');
        if (firstAmp < 0) return Encoding.UTF8.GetString(b);
        var o = new List<byte>(b.Length);
        for (var i = 0; i < firstAmp; i++) o.Add(b[i]);
        var src = firstAmp;
        Span<byte> tmp = stackalloc byte[4];
        while (src < b.Length)
        {
            if (b[src] != '&')
            {
                o.Add(b[src++]);
                continue;
            }
            var (r1, r2, n) = UnescapeEntity(b.AsSpan(src), attribute);
            if (n == 1 && r1 == '&')
            {
                o.Add((byte)'&');
                src++;
                continue;
            }
            foreach (var r in r2 != 0 ? new[] { r1, r2 } : [r1])
            {
                var len = new System.Text.Rune(r).EncodeToUtf8(tmp);
                for (var k = 0; k < len; k++) o.Add(tmp[k]);
            }
            src += n;
        }
        return Encoding.UTF8.GetString([.. o]);
    }

    private static readonly int[] ReplacementTable =
    [
        0x20AC, 0x0081, 0x201A, 0x0192, 0x201E, 0x2026, 0x2020, 0x2021, 0x02C6, 0x2030, 0x0160, 0x2039, 0x0152, 0x008D, 0x017D, 0x008F,
        0x0090, 0x2018, 0x2019, 0x201C, 0x201D, 0x2022, 0x2013, 0x2014, 0x02DC, 0x2122, 0x0161, 0x203A, 0x0153, 0x009D, 0x017E, 0x0178,
    ];

    /// <summary>unescapeEntity: the code points of the reference at the start of s ("&amp;..."), and its length in bytes.</summary>
    private static (int, int, int) UnescapeEntity(ReadOnlySpan<byte> s, bool attribute)
    {
        var i = 1;
        if (s.Length <= 1) return ('&', 0, 1);
        if (s[i] == '#')
        {
            if (s.Length <= 2) return ('&', 0, 1);
            i++;
            var c = s[i];
            var hex = false;
            if (c is (byte)'x' or (byte)'X')
            {
                hex = true;
                i++;
            }
            var i0 = i;
            var x = 0;
            while (i < s.Length)
            {
                c = s[i];
                int d, mult;
                if (hex)
                {
                    mult = 16;
                    if (c is >= (byte)'0' and <= (byte)'9') d = c - '0';
                    else if (c is >= (byte)'a' and <= (byte)'f') d = c - 'a' + 10;
                    else if (c is >= (byte)'A' and <= (byte)'F') d = c - 'A' + 10;
                    else break;
                }
                else
                {
                    mult = 10;
                    if (c is >= (byte)'0' and <= (byte)'9') d = c - '0';
                    else break;
                }
                if (x <= 0x10FFFF) x = mult * x + d;
                i++;
            }
            if (i == i0) return ('&', 0, 1); // no characters matched
            if (i < s.Length && s[i] == ';') i++;
            if (x is >= 0x80 and <= 0x9F) x = ReplacementTable[x - 0x80];
            else if (x == 0 || x is >= 0xD800 and <= 0xDFFF || x > 0x10FFFF) x = 0xFFFD;
            return (x, 0, i);
        }

        // Consume the maximum number of characters possible, with the consumed characters matching one of the named references.
        while (i < s.Length)
        {
            var c = s[i++];
            if (c is >= (byte)'a' and <= (byte)'z' or >= (byte)'A' and <= (byte)'Z' or >= (byte)'0' and <= (byte)'9') continue;
            if (c != ';') i--;
            break;
        }
        var entityName = Encoding.ASCII.GetString(s[1..i]);
        if (entityName.Length == 0) { }
        else if (attribute && entityName[^1] != ';' && s.Length > i && s[i] == '=') { }
        else if (HtmlEntities.Lookup(entityName) is { } x) return (x.First, x.Second, i);
        else if (!attribute)
        {
            var maxLen = Math.Min(entityName.Length - 1, HtmlEntities.LongestEntityWithoutSemicolon);
            for (var j = maxLen; j > 1; j--)
                if (HtmlEntities.Lookup(entityName[..j]) is { Second: 0 } y) return (y.First, 0, j + 1);
        }
        return ('&', 0, 1);
    }
}

internal static partial class HtmlEntities
{
    private static Dictionary<string, (int First, int Second)>? _map;

    /// <summary>The code points of a named reference (Second is 0 for single code points), or null.</summary>
    public static (int First, int Second)? Lookup(string name)
    {
        var map = _map ??= Build();
        return map.TryGetValue(name, out var v) ? v : null;
    }

    private static Dictionary<string, (int, int)> Build()
    {
        var map = new Dictionary<string, (int, int)>(2300, StringComparer.Ordinal);
        var p = Single.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < p.Length; i += 2) map[p[i]] = (Convert.ToInt32(p[i + 1], 16), 0);
        p = Double.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < p.Length; i += 3) map[p[i]] = (Convert.ToInt32(p[i + 1], 16), Convert.ToInt32(p[i + 2], 16));
        return map;
    }
}
