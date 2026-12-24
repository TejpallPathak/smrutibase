using System.Text;

namespace SmrutiBase;

/// <summary>
/// PocketBase's tools/tokenizer: splits a text at its separators, but not inside quotes or parentheses, and trims each
/// token. Empty tokens are left out. <paramref name="error"/> makes the exception for unbalanced parentheses or quotes, from
/// Go's message.
/// </summary>
internal sealed class Tokenizer(string text, char[] separators, Func<string, Exception> error, bool keepSeparator = false, bool ignoreParenthesis = false)
{
    private static readonly char[] Whitespace = ['\t', '\n', '\v', '\f', '\r', ' ', '\u0085', '\u00a0'];
    private readonly char[] _trimCutset = [.. Whitespace.Where(w => !separators.Contains(w))];
    private int _pos;

    private char Read() => _pos < text.Length ? text[_pos++] : '\0';

    /// <summary>The next token, or null at the end.</summary>
    public string? Scan()
    {
        while (true)
        {
            if (_pos >= text.Length || text[_pos] == '\0') return null;
            var token = ReadToken();
            if (token.Length > 0) return token;
        }
    }

    public List<string> ScanAll()
    {
        var list = new List<string>();
        while (Scan() is { } t) list.Add(t);
        return list;
    }

    private string ReadToken()
    {
        var buf = new StringBuilder();
        var parenthesis = 0;
        var quote = '\0';
        var prev = '\0';
        while (true)
        {
            var ch = Read();
            if (ch == '\0') break;
            if (prev != '\\')
            {
                if (!ignoreParenthesis && ch == '(' && quote == '\0') parenthesis++;
                else if (!ignoreParenthesis && ch == ')' && parenthesis > 0 && quote == '\0') parenthesis--;
                else if (ch is '\'' or '"' or '`')
                {
                    if (quote == ch) quote = '\0';
                    else if (quote == '\0') quote = ch;
                }
            }
            if (separators.Contains(ch) && parenthesis == 0 && quote == '\0')
            {
                if (keepSeparator) buf.Append(ch);
                break;
            }
            prev = ch;
            buf.Append(ch);
        }
        if (parenthesis > 0 || quote != '\0')
            throw error("unbalanced parenthesis or quoted expression: " + Go.Quote(buf.ToString()));
        return buf.ToString().Trim(_trimCutset);
    }
}
