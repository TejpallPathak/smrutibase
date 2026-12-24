using System.Globalization;
using System.Text;
using SmrutiBase.GoHttp;

namespace SmrutiBase;

/// <summary>A token of <see cref="GoXmlReader"/>: a start tag, an end tag, text, or anything else (a comment, an instruction, a directive).</summary>
internal readonly record struct GoXmlToken(GoXmlToken.Kinds Kind, string Text)
{
    public enum Kinds { Start, End, Text, Other }
}

/// <summary>
/// Go's encoding/xml Decoder in its strict mode, as far as reading an element's children needs it: the tokens of a text
/// with their names (without prefixes), every tag closed by its own, and Go's syntax errors with the line they are on.
/// </summary>
internal sealed class GoXmlReader(byte[] text)
{
    private readonly Stack<(string Space, string Local)> _open = new();
    private readonly List<byte> _buf = [];
    private int _at, _line = 1;
    private bool _closeNow;

    private GoNetError Syntax(string message) => new(GoStr.FromText("XML syntax error on line " + _line.ToString(CultureInfo.InvariantCulture) + ": " + message));

    private int Get()
    {
        if (_at >= text.Length) return -1;
        var b = text[_at++];
        if (b == '\n') _line++;
        return b;
    }

    private byte MustGet() => Get() is >= 0 and var b ? (byte)b : throw Syntax("unexpected EOF");

    private void Unget()
    {
        if (text[--_at] == '\n') _line--;
    }

    /// <summary>Decoder.Token; io.EOF after the text, when every element is closed.</summary>
    public GoXmlToken Next()
    {
        if (_closeNow)
        {
            _closeNow = false;
            return Close(_open.Peek());
        }
        var b = Get();
        if (b < 0) throw _open.Count > 0 ? Syntax("unexpected EOF") : new GoEofError();
        if (b != '<')
        {
            Unget();
            return new(GoXmlToken.Kinds.Text, Data(-1, cdata: false));
        }
        b = MustGet();
        switch (b)
        {
            case '/':
                var closed = QualifiedName() ?? throw Syntax("expected element name after </");
                Space();
                if (MustGet() != '>') throw Syntax("invalid characters between </" + closed.Local + " and >");
                return Close(closed);
            case '?':
                Instruction();
                return new(GoXmlToken.Kinds.Other, "");
            case '!':
                return Markup();
        }
        Unget();
        var name = QualifiedName() ?? throw Syntax("expected element name after <");
        while (true)
        {
            Space();
            b = MustGet();
            if (b == '/')
            {
                if (MustGet() != '>') throw Syntax("expected /> in element");
                _closeNow = true;
                break;
            }
            if (b == '>') break;
            Unget();
            if (QualifiedName() is null) throw Syntax("expected attribute name in element");
            Space();
            if (MustGet() != '=') throw Syntax("attribute name without = in element");
            Space();
            b = MustGet();
            if (b is not ('"' or '\'')) throw Syntax("unquoted or missing attribute value in element");
            Data(b, cdata: false);
        }
        _open.Push(name);
        return new(GoXmlToken.Kinds.Start, name.Local);
    }

    private GoXmlToken Close((string Space, string Local) name)
    {
        if (!_open.TryPop(out var open)) throw Syntax("unexpected end element </" + name.Local + ">");
        if (open.Local != name.Local) throw Syntax("element <" + open.Local + "> closed by </" + name.Local + ">");
        if (open.Space != name.Space) throw Syntax("element <" + open.Local + "> in space " + open.Space + " closed by </" + name.Local + "> in space " + name.Space);
        return new(GoXmlToken.Kinds.End, name.Local);
    }

    // <?target ... ?>: an xml declaration must be version 1.0 in UTF-8
    private void Instruction()
    {
        var target = Name() ?? throw Syntax("expected target name after <?");
        Space();
        var data = new List<byte>();
        for (byte before = 0; ;)
        {
            var b = MustGet();
            data.Add(b);
            if (before == '?' && b == '>') break;
            before = b;
        }
        if (target != "xml") return;
        var content = GoStr.FromBytes(data.ToArray().AsSpan(0, data.Count - 2));
        if (Parameter("version", content) is { Length: > 0 } version && version != "1.0")
            throw new GoNetError("xml: unsupported version " + GoStr.Quote(version) + "; only version 1.0 is supported");
        if (Parameter("encoding", content) is { Length: > 0 } encoding && !encoding.Equals("utf-8", StringComparison.OrdinalIgnoreCase))
            throw new GoNetError("xml: encoding " + GoStr.Quote(encoding) + " declared but Decoder.CharsetReader is nil");
    }

    // procInst: param="..." or param='...'
    private static string Parameter(string name, string s)
    {
        name += "=";
        for (var i = s.IndexOf(name, StringComparison.Ordinal); i >= 0; i = s.IndexOf(name, i + 1, StringComparison.Ordinal))
        {
            // it must be a word of its own
            if (i > 0 && s[i - 1] != ' ') continue;
            var v = s[(i + name.Length)..];
            if (v.Length == 0 || v[0] is not ('\'' or '"')) return "";
            var end = v.IndexOf(v[0], 1);
            return end < 0 ? "" : v[1..end];
        }
        return "";
    }

    // <!-- a comment -->, <![CDATA[text]]> or a directive (<!DOCTYPE ...>)
    private GoXmlToken Markup()
    {
        var b = MustGet();
        if (b == '-')
        {
            if (MustGet() != '-') throw Syntax("invalid sequence <!- not part of <!--");
            byte b0 = 0, b1 = 0;
            while (true)
            {
                b = MustGet();
                if (b0 == '-' && b1 == '-')
                {
                    if (b != '>') throw Syntax("invalid sequence \"--\" not allowed in comments");
                    return new(GoXmlToken.Kinds.Other, "");
                }
                (b0, b1) = (b1, b);
            }
        }
        if (b == '[')
        {
            foreach (var c in "CDATA["u8)
                if (MustGet() != c) throw Syntax("invalid <![ sequence");
            return new(GoXmlToken.Kinds.Text, Data(-1, cdata: true));
        }
        byte quote = 0;
        var depth = 0;
        while (true)
        {
            b = MustGet();
            if (quote == 0 && b == '>' && depth == 0) return new(GoXmlToken.Kinds.Other, "");
            if (b == quote) quote = 0;
            else if (quote != 0) continue;
            else if (b is (byte)'\'' or (byte)'"') quote = b;
            else if (b == '>') depth--;
            else if (b == '<')
            {
                // a comment inside the directive, or a nested <...>
                if (!text.AsSpan(_at).StartsWith("!--"u8))
                {
                    depth++;
                    continue;
                }
                for (var i = 0; i < 3; i++) MustGet();
                byte b0 = 0, b1 = 0;
                while (!((b = MustGet()) == '>' && b0 == '-' && b1 == '-')) (b0, b1) = (b1, b);
            }
        }
    }

    private void Space()
    {
        while (Get() is var b and >= 0)
        {
            if (b is ' ' or '\r' or '\n' or '\t') continue;
            Unget();
            return;
        }
    }

    // Decoder.nsname: a name with at most one prefix
    private (string Space, string Local)? QualifiedName()
    {
        if (Name() is not { } s) return null;
        var colon = s.IndexOf(':');
        if (colon < 0) return ("", s);
        if (s.IndexOf(':', colon + 1) >= 0) return null;
        return colon == 0 || colon == s.Length - 1 ? ("", s) : (s[..colon], s[(colon + 1)..]);
    }

    private string? Name()
    {
        _buf.Clear();
        if (!ReadName()) return null;
        var name = Encoding.UTF8.GetString([.. _buf]);
        return IsName(name) ? name : throw Syntax("invalid XML name: " + name);
    }

    private bool ReadName()
    {
        var b = MustGet();
        if (b < 0x80 && !IsNameByte(b))
        {
            Unget();
            return false;
        }
        do
        {
            _buf.Add(b);
            b = MustGet();
        }
        while (b >= 0x80 || IsNameByte(b));
        Unget();
        return true;
    }

    private static bool IsNameByte(byte c) => char.IsAsciiLetterOrDigit((char)c) || c is (byte)'_' or (byte)':' or (byte)'.' or (byte)'-';

    // XML's name characters: Go's tables for them hold the letters, digits and marks of Unicode 2
    private static bool IsName(string s)
    {
        var first = true;
        foreach (var r in s.EnumerateRunes())
        {
            if (r.Value == 0xFFFD) return false;
            var ok = r.Value is '_' or ':' || Rune.IsLetter(r) || (!first && (r.Value is '-' or '.' or 0xB7 || Rune.IsDigit(r)
                || Rune.GetUnicodeCategory(r) is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark));
            if (!ok) return false;
            first = false;
        }
        return !first;
    }

    // Decoder.text: text up to a tag, an attribute's value (quote) or a CDATA section, with entities and line ends replaced
    private string Data(int quote, bool cdata)
    {
        int b0 = 0, b1 = 0;
        _buf.Clear();
        while (true)
        {
            var b = Get();
            if (b < 0)
            {
                if (cdata) throw Syntax("unexpected EOF in CDATA section");
                break;
            }
            if (quote < 0 && b0 == ']' && b1 == ']' && b == '>')
            {
                if (!cdata) throw Syntax("unescaped ]]> not in CDATA section");
                _buf.RemoveRange(_buf.Count - 2, 2);
                break;
            }
            if (b == '<' && !cdata)
            {
                if (quote >= 0) throw Syntax("unescaped < inside quoted string");
                Unget();
                break;
            }
            if (quote >= 0 && b == quote) break;
            if (b == '&' && !cdata)
            {
                Entity();
                b0 = b1 = 0;
                continue;
            }
            // "\r" and "\r\n" become "\n"
            if (b == '\r') _buf.Add((byte)'\n');
            else if (b1 != '\r' || b != '\n') _buf.Add((byte)b);
            (b0, b1) = (b1, b);
        }
        var data = _buf.ToArray();
        for (var rest = data.AsSpan(); rest.Length > 0;)
        {
            if (Rune.DecodeFromUtf8(rest, out var r, out var size) != System.Buffers.OperationStatus.Done) throw Syntax("invalid UTF-8");
            rest = rest[size..];
            if (r.Value is not (0x09 or 0x0A or 0x0D or >= 0x20 and <= 0xD7FF or >= 0xE000 and <= 0xFFFD or >= 0x10000))
                throw Syntax("illegal character code U+" + r.Value.ToString("X4", CultureInfo.InvariantCulture));
        }
        return Encoding.UTF8.GetString(data);
    }

    // &name; or &#number; after its '&'
    private void Entity()
    {
        var start = _buf.Count;
        _buf.Add((byte)'&');
        string? replacement = null;
        var b = MustGet();
        if (b == '#')
        {
            _buf.Add(b);
            b = MustGet();
            var hex = b == 'x';
            if (hex)
            {
                _buf.Add(b);
                b = MustGet();
            }
            long n = 0;
            var digits = 0;
            for (; hex ? char.IsAsciiHexDigit((char)b) : char.IsAsciiDigit((char)b); b = MustGet(), digits++)
            {
                _buf.Add(b);
                n = Math.Min(n * (hex ? 16 : 10) + Convert.ToInt32(((char)b).ToString(), 16), 0x110000);
            }
            if (b != ';') Unget();
            else
            {
                _buf.Add(b);
                // Go's string(rune(n)) of a surrogate is U+FFFD
                if (digits > 0 && n <= 0x10FFFF) replacement = Rune.IsValid((int)n) ? new Rune((int)n).ToString() : "\uFFFD";
            }
        }
        else
        {
            Unget();
            ReadName();
            b = MustGet();
            if (b != ';') Unget();
            else
            {
                replacement = Encoding.UTF8.GetString([.. _buf[(start + 1)..]]) switch
                {
                    "lt" => "<", "gt" => ">", "amp" => "&", "apos" => "'", "quot" => "\"", _ => null,
                };
                _buf.Add(b);
            }
        }
        if (replacement is null)
        {
            var entity = Encoding.UTF8.GetString([.. _buf[start..]]);
            throw Syntax("invalid character entity " + entity + (entity.EndsWith(';') ? "" : " (no semicolon)"));
        }
        _buf.RemoveRange(start, _buf.Count - start);
        _buf.AddRange(Encoding.UTF8.GetBytes(replacement));
    }
}
