using System.Collections.Concurrent;
using System.Globalization;
using System.Text;

namespace SmrutiBase;

// A port of github.com/ganigeorgiev/fexpr v0.6.0, the filter parser PocketBase uses:
// same tokens, same grouping (no operator precedence of its own; SQL's applies), same error texts.

internal enum TokenType { Unexpected, Eof, Whitespace, Join, Sign, Identifier, Function, Number, Text, Group, Comment }

internal sealed record Token(TokenType Type, string Literal, IReadOnlyList<Token>? Args = null);

/// <summary>left op right, e.g. title ~ 'x'.</summary>
internal sealed record FilterExpr(Token Left, string Op, Token Right);

/// <summary>One item joined to the previous one by AND or OR: a <see cref="FilterExpr"/> or a nested group (List&lt;FilterGroup&gt;).</summary>
internal sealed record FilterGroup(bool IsOr, object Item);

/// <summary>A filter or rule that can't be parsed or resolved; the message is PocketBase's.</summary>
public sealed class FilterException : Exception
{
    internal FilterException(string message) : base(message) { }
}

internal static class FilterParser
{
    private static readonly ConcurrentDictionary<string, List<FilterGroup>> Cache = new(StringComparer.Ordinal);

    public static List<FilterGroup> Parse(string text)
    {
        if (Cache.TryGetValue(text, out var cached)) return cached;
        var parsed = ParseUncached(text);
        if (Cache.Count < 500) Cache[text] = parsed;
        return parsed;
    }

    private static List<FilterGroup> ParseUncached(string text)
    {
        var result = new List<FilterGroup>();
        var scanner = new Scanner(text);
        var step = 0; // 0 before sign, 1 sign, 2 after sign, 3 join
        var isOr = false;
        Token? left = null;
        string op = "";
        while (true)
        {
            var t = scanner.Scan();
            if (t.Type == TokenType.Eof) break;
            if (t.Type is TokenType.Whitespace or TokenType.Comment) continue;
            if (t.Type == TokenType.Group)
            {
                var group = ParseUncached(t.Literal); // throws "empty filter expression" for "()", like fexpr
                if (group.Count > 0) result.Add(new FilterGroup(isOr, group));
                step = 3;
                continue;
            }
            switch (step)
            {
                case 0:
                    if (t.Type is not (TokenType.Identifier or TokenType.Text or TokenType.Number or TokenType.Function))
                        throw new FilterException($"expected left operand (identifier, function, text or number), got {Go.Quote(t.Literal)} ({Name(t.Type)})");
                    left = t;
                    step = 1;
                    break;
                case 1:
                    if (t.Type != TokenType.Sign) throw new FilterException($"expected a sign operator, got {Go.Quote(t.Literal)} ({Name(t.Type)})");
                    op = t.Literal;
                    step = 2;
                    break;
                case 2:
                    if (t.Type is not (TokenType.Identifier or TokenType.Text or TokenType.Number or TokenType.Function))
                        throw new FilterException($"expected right operand (identifier, function text or number), got {Go.Quote(t.Literal)} ({Name(t.Type)})");
                    result.Add(new FilterGroup(isOr, new FilterExpr(left!, op, t)));
                    step = 3;
                    break;
                case 3:
                    if (t.Type != TokenType.Join) throw new FilterException($"expected && or ||, got {Go.Quote(t.Literal)} ({Name(t.Type)})");
                    isOr = t.Literal == "||";
                    step = 0;
                    break;
            }
        }
        if (step != 3)
        {
            if (result.Count == 0 && left is null) throw new FilterException("empty filter expression");
            throw new FilterException("invalid or incomplete filter expression");
        }
        return result;
    }

    private static string Name(TokenType t) => t switch
    {
        TokenType.Eof => "eof",
        TokenType.Whitespace => "whitespace",
        TokenType.Join => "join",
        TokenType.Sign => "sign",
        TokenType.Identifier => "identifier",
        TokenType.Function => "function",
        TokenType.Number => "number",
        TokenType.Text => "text",
        TokenType.Group => "group",
        TokenType.Comment => "comment",
        _ => "unexpected",
    };

    /// <summary>fexpr's Scanner. Each scan returns the token and an error text (null when fine), as the Go code does.</summary>
    private sealed class Scanner(string data)
    {
        private const int MaxFuncDepth = 3;
        private const char Eof = '\0'; // as in Go, a NUL character also ends the input
        private int _pos;
        private int _last = -1;

        public Token Scan()
        {
            var (t, err) = Next();
            return err is null ? t : throw new FilterException(err);
        }

        private (Token, string?) Next()
        {
            var ch = Read();
            if (ch == Eof) return (new Token(TokenType.Eof, ""), null);
            if (IsWhitespace(ch)) { Unread(); return ScanWhitespace(); }
            if (ch == '(') { Unread(); return ScanGroup(); }
            if (IsIdentifierStart(ch)) { Unread(); return ScanIdentifier(MaxFuncDepth); }
            if (IsNumberStart(ch)) { Unread(); return ScanNumber(); }
            if (IsTextStart(ch)) { Unread(); return ScanText(false); }
            if (IsSignStart(ch)) { Unread(); return ScanSign(); }
            if (ch is '&' or '|') { Unread(); return ScanJoin(); }
            if (ch == '/') { Unread(); return ScanComment(); }
            return (new Token(TokenType.Unexpected, ch.ToString()), $"unexpected character {Go.QuoteRune(ch)}");
        }

        private char Read()
        {
            if (_pos >= data.Length) { _last = -1; return Eof; }
            _last = 1;
            return data[_pos++];
        }

        private void Unread()
        {
            if (_last < 0 || _pos < _last) return;
            _pos -= _last;
            _last = -1;
        }

        private (Token, string?) ScanWhitespace()
        {
            var sb = new StringBuilder();
            while (true)
            {
                var ch = Read();
                if (ch == Eof) break;
                if (!IsWhitespace(ch)) { Unread(); break; }
                sb.Append(ch);
            }
            return (new Token(TokenType.Whitespace, sb.ToString()), null);
        }

        private (Token, string?) ScanNumber()
        {
            var sb = new StringBuilder();
            var hadDot = false;
            while (true)
            {
                var ch = Read();
                if (ch == Eof) break;
                if (!char.IsAsciiDigit(ch) && (ch != '-' || sb.Length != 0) && (ch != '.' || hadDot)) { Unread(); break; }
                sb.Append(ch);
                if (ch == '.') hadDot = true;
            }
            var literal = sb.ToString();
            var bad = (literal.Length == 1 && literal[0] == '-') || literal[0] == '.' || literal[^1] == '.';
            return (new Token(TokenType.Number, literal), bad ? $"invalid number {Go.Quote(literal)}" : null);
        }

        private (Token, string?) ScanText(bool preserveQuotes)
        {
            var sb = new StringBuilder();
            var first = Read();
            if (preserveQuotes) sb.Append(first);
            var escapeNext = false;
            var closed = false;
            while (true)
            {
                var ch = Read();
                if (ch == Eof) break;
                if (escapeNext)
                {
                    escapeNext = false;
                    if (!preserveQuotes)
                    {
                        switch (ch)
                        {
                            case 'n': sb.Append('\n'); break;
                            case 't': sb.Append('\t'); break;
                            case 'r': sb.Append('\r'); break;
                            case '\\' or '\'' or '"': sb.Append(ch); break;
                            default: sb.Append('\\').Append(ch); break;
                        }
                    }
                    else sb.Append(ch);
                }
                else if (ch == '\\')
                {
                    escapeNext = true;
                    if (preserveQuotes) sb.Append(ch);
                }
                else if (ch == first)
                {
                    closed = true;
                    if (preserveQuotes) sb.Append(ch);
                    break;
                }
                else sb.Append(ch);
            }
            var literal = sb.ToString();
            if (closed) return (new Token(TokenType.Text, literal), null);
            if (!preserveQuotes) literal = first + literal;
            return (new Token(TokenType.Text, literal), $"invalid quoted text {Go.Quote(literal)}");
        }

        private (Token, string?) ScanComment()
        {
            if (Read() != '/' || Read() != '/') return (new Token(TokenType.Comment, ""), "invalid comment");
            var sb = new StringBuilder();
            while (true)
            {
                var ch = Read();
                if (ch == Eof || ch == '\n') break;
                sb.Append(ch);
            }
            return (new Token(TokenType.Comment, sb.ToString().Trim()), null);
        }

        private (Token, string?) ScanIdentifier(int funcDepth)
        {
            var sb = new StringBuilder();
            sb.Append(Read());
            while (true)
            {
                var ch = Read();
                if (ch == Eof) break;
                if (ch == '(')
                {
                    var name = sb.ToString();
                    if (funcDepth <= 0) return (new Token(TokenType.Function, name), $"max nested function arguments reached (max: {MaxFuncDepth})");
                    if (!IsValidIdentifier(name)) return (new Token(TokenType.Function, name), $"invalid function name {Go.Quote(name)}");
                    Unread();
                    return ScanFunctionArgs(name, funcDepth);
                }
                if (!char.IsAsciiLetter(ch) && !char.IsAsciiDigit(ch) && ch is not ('.' or ':' or '_')) { Unread(); break; }
                sb.Append(ch);
            }
            var literal = sb.ToString();
            return (new Token(TokenType.Identifier, literal), IsValidIdentifier(literal) ? null : $"invalid identifier {Go.Quote(literal)}");
        }

        private (Token, string?) ScanSign()
        {
            var sb = new StringBuilder();
            while (true)
            {
                var ch = Read();
                if (ch == Eof) break;
                if (!IsSignStart(ch)) { Unread(); break; }
                sb.Append(ch);
            }
            var literal = sb.ToString();
            return (new Token(TokenType.Sign, literal), FilterBuilder.IsSignOperator(literal) ? null : $"invalid sign operator {Go.Quote(literal)}");
        }

        private (Token, string?) ScanJoin()
        {
            var sb = new StringBuilder();
            while (true)
            {
                var ch = Read();
                if (ch == Eof) break;
                if (ch is not ('&' or '|')) { Unread(); break; }
                sb.Append(ch);
            }
            var literal = sb.ToString();
            return (new Token(TokenType.Join, literal), literal is "&&" or "||" ? null : $"invalid join operator {Go.Quote(literal)}");
        }

        private (Token, string?) ScanGroup()
        {
            var sb = new StringBuilder();
            Read(); // the opening bracket
            var open = 1;
            while (true)
            {
                var ch = Read();
                if (ch == Eof) break;
                if (ch == '(') { open++; sb.Append(ch); }
                else if (IsTextStart(ch))
                {
                    Unread();
                    var (t, err) = ScanText(true);
                    sb.Append(t.Literal);
                    if (err is not null) return (new Token(TokenType.Group, sb.ToString()), err);
                }
                else if (ch == ')')
                {
                    open--;
                    if (open <= 0) break;
                    sb.Append(ch);
                }
                else sb.Append(ch);
            }
            return (new Token(TokenType.Group, sb.ToString()), open > 0 ? $"invalid formatted group - missing {open} closing bracket(s)" : null);
        }

        private (Token, string?) ScanFunctionArgs(string name, int funcDepth)
        {
            var args = new List<Token>();
            bool expectComma = false, closed = false;
            Token Fn() => new(TokenType.Function, name, args);
            if (Read() != '(') return (Fn(), $"invalid or incomplete function call {Go.Quote(name)}");
            while (true)
            {
                var ch = Read();
                if (ch == Eof) break;
                if (ch == ')') { closed = true; break; }
                if (IsWhitespace(ch)) { ScanWhitespace(); continue; }
                if (ch == '/')
                {
                    Unread();
                    var (_, cerr) = ScanComment();
                    if (cerr is not null) return (Fn(), $"failed to scan comment in function {Go.Quote(name)}: {cerr}");
                    continue;
                }
                var isComma = ch == ',';
                if (expectComma && !isComma) return (Fn(), $"expected comma after the last argument in function {Go.Quote(name)}");
                if (!expectComma && isComma) return (Fn(), $"unexpected comma in function {Go.Quote(name)}");
                expectComma = false;
                if (isComma) continue;
                string kind;
                (Token, string?) scanned;
                if (IsIdentifierStart(ch)) { Unread(); kind = "identifier"; scanned = ScanIdentifier(funcDepth - 1); }
                else if (IsNumberStart(ch)) { Unread(); kind = "number"; scanned = ScanNumber(); }
                else if (IsTextStart(ch)) { Unread(); kind = "text"; scanned = ScanText(false); }
                else return (Fn(), $"unsupported argument character {Go.QuoteRune(ch)} in function {Go.Quote(name)}");
                var (arg, err) = scanned;
                if (err is not null) return (Fn(), $"invalid {kind} argument {Go.Quote(arg.Literal)} in function {Go.Quote(name)}: {err}");
                args.Add(arg);
                expectComma = true;
            }
            return (Fn(), closed ? null : $"invalid or incomplete function {Go.Quote(name)} (expected ')')");
        }

        private static bool IsWhitespace(char ch) => ch is ' ' or '\t' or '\n';
        private static bool IsTextStart(char ch) => ch is '\'' or '"';
        private static bool IsNumberStart(char ch) => ch == '-' || char.IsAsciiDigit(ch);
        private static bool IsSignStart(char ch) => ch is '=' or '?' or '!' or '>' or '<' or '~';
        private static bool IsIdentifierStart(char ch) => char.IsAsciiLetter(ch) || ch is '@' or '_' or '#';

        private static bool IsValidIdentifier(string literal) =>
            literal.Length > 0 && literal[^1] is not ('.' or ':') && (literal.Length != 1 || literal[0] is not ('@' or '_' or '#'));
    }
}

/// <summary>Go's %q formatting, for error messages that match PocketBase's.</summary>
internal static partial class Go
{
    public static string Quote(string s)
    {
        var sb = new StringBuilder("\"");
        foreach (var r in s.EnumerateRunes())
        {
            switch (r.Value)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\t': sb.Append("\\t"); break;
                case '\r': sb.Append("\\r"); break;
                default:
                    if (r.Value < 0x20 || r.Value == 0x7f) sb.Append("\\x").Append(r.Value.ToString("x2", CultureInfo.InvariantCulture));
                    else sb.Append(r.ToString());
                    break;
            }
        }
        return sb.Append('"').ToString();
    }

    public static string QuoteRune(char ch) => ch switch
    {
        '\'' => "'\\''",
        '\\' => "'\\\\'",
        '\n' => "'\\n'",
        '\t' => "'\\t'",
        '\r' => "'\\r'",
        _ when ch < 0x20 => $"'\\x{(int)ch:x2}'",
        _ => $"'{ch}'",
    };

    /// <summary>PocketBase's inflector.Sentenize: capitalised, ending with a period unless it already ends with punctuation.</summary>
    public static string Sentenize(string s)
    {
        s = s.Trim();
        if (s.Length == 0) return s;
        s = char.ToUpperInvariant(s[0]) + s[1..];
        return s[^1] is '.' or '!' or '?' ? s : s + ".";
    }

    /// <summary>inflector.Columnify: drops every character that isn't a word character or one of . * - _ @ #.</summary>
    public static string Columnify(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var ch in s)
            if (char.IsAsciiLetterOrDigit(ch) || ch is '_' or '.' or '*' or '-' or '@' or '#') sb.Append(ch);
        return sb.ToString();
    }
}
