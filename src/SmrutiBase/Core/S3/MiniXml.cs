using System.Globalization;
using System.Text;

namespace SmrutiBase.S3;

/// <summary>An element of a parsed XML document: its local name (prefix dropped), child elements and text.</summary>
internal sealed class XmlElement(string name)
{
    public string Name { get; } = name;
    public List<XmlElement> Children { get; } = [];
    public StringBuilder Text { get; } = new();

    public XmlElement? Child(string name) => Children.Find(c => c.Name == name);
    public IEnumerable<XmlElement> All(string name) => Children.Where(c => c.Name == name);

    /// <summary>The text of the first child named <paramref name="name"/>, or "" (Go's xml.Unmarshal into a string field).</summary>
    public string Value(string name) => Child(name)?.Text.ToString() ?? "";
}

/// <summary>
/// A small XML reader for S3's flat responses (errors, ListBucketResult, InitiateMultipartUploadResult), so the binary
/// doesn't need System.Xml. Handles declarations, comments, DOCTYPE, CDATA, attributes and character references.
/// </summary>
internal static class MiniXml
{
    /// <summary>The root element. Throws <see cref="FormatException"/> with a Go-like message on malformed input.</summary>
    public static XmlElement Parse(string s)
    {
        var stack = new Stack<XmlElement>();
        XmlElement? root = null;
        var i = 0;
        while (i < s.Length)
        {
            if (s[i] != '<')
            {
                var end = s.IndexOf('<', i);
                if (end < 0) end = s.Length;
                if (stack.Count > 0) stack.Peek().Text.Append(Decode(s, i, end));
                i = end;
                continue;
            }
            if (Starts(s, i, "<?")) { i = Skip(s, i, "?>"); continue; }
            if (Starts(s, i, "<!--")) { i = Skip(s, i, "-->"); continue; }
            if (Starts(s, i, "<![CDATA["))
            {
                var end = s.IndexOf("]]>", i + 9, StringComparison.Ordinal);
                if (end < 0) throw Eof();
                if (stack.Count > 0) stack.Peek().Text.Append(s, i + 9, end - i - 9);
                i = end + 3;
                continue;
            }
            if (Starts(s, i, "<!")) { i = Skip(s, i, ">"); continue; }
            if (Starts(s, i, "</"))
            {
                var end = s.IndexOf('>', i);
                if (end < 0) throw Eof();
                var name = LocalName(s[(i + 2)..end].Trim());
                if (stack.Count == 0 || stack.Peek().Name != name)
                    throw new FormatException($"XML syntax error: unexpected end element </{name}>");
                stack.Pop();
                i = end + 1;
                if (stack.Count == 0) return root!;
                continue;
            }

            // A start tag: the name, then attributes (quoted values may hold '>'), then '>' or "/>".
            var j = i + 1;
            while (j < s.Length && !char.IsWhiteSpace(s[j]) && s[j] != '>' && s[j] != '/') j++;
            var element = new XmlElement(LocalName(s[(i + 1)..j]));
            char quote = '\0';
            for (; j < s.Length; j++)
            {
                var c = s[j];
                if (quote != '\0') { if (c == quote) quote = '\0'; }
                else if (c is '"' or '\'') quote = c;
                else if (c == '>') break;
            }
            if (j >= s.Length) throw Eof();
            var selfClosing = s[j - 1] == '/';
            if (stack.Count > 0) stack.Peek().Children.Add(element);
            else if (root is null) root = element;
            else throw new FormatException("XML syntax error: more than one root element");
            i = j + 1;
            if (!selfClosing) stack.Push(element);
            else if (stack.Count == 0) return element;
        }
        throw Eof();
    }

    private static FormatException Eof() => new("XML syntax error: unexpected EOF");

    private static bool Starts(string s, int i, string token) => string.CompareOrdinal(s, i, token, 0, token.Length) == 0;

    private static int Skip(string s, int i, string end)
    {
        var at = s.IndexOf(end, i, StringComparison.Ordinal);
        if (at < 0) throw Eof();
        return at + end.Length;
    }

    private static string LocalName(string qualified)
    {
        var colon = qualified.IndexOf(':');
        return colon < 0 ? qualified : qualified[(colon + 1)..];
    }

    private static string Decode(string s, int start, int end)
    {
        var amp = s.IndexOf('&', start, end - start);
        if (amp < 0) return s[start..end];
        var sb = new StringBuilder(end - start);
        for (var i = start; i < end; i++)
        {
            if (s[i] != '&') { sb.Append(s[i]); continue; }
            var semi = s.IndexOf(';', i, end - i);
            if (semi < 0) throw new FormatException("XML syntax error: invalid character entity");
            var entity = s[(i + 1)..semi];
            switch (entity)
            {
                case "amp": sb.Append('&'); break;
                case "lt": sb.Append('<'); break;
                case "gt": sb.Append('>'); break;
                case "quot": sb.Append('"'); break;
                case "apos": sb.Append('\''); break;
                default:
                    var hex = entity.StartsWith("#x", StringComparison.Ordinal);
                    if (!entity.StartsWith('#') || !int.TryParse(hex ? entity[2..] : entity[1..],
                            hex ? NumberStyles.AllowHexSpecifier : NumberStyles.None, CultureInfo.InvariantCulture, out var code)
                        || code > 0x10FFFF)
                        throw new FormatException($"XML syntax error: invalid character entity &{entity};");
                    sb.Append(char.ConvertFromUtf32(code));
                    break;
            }
            i = semi;
        }
        return sb.ToString();
    }

    /// <summary>Go's xml.EscapeText: the five specials plus tab, newline and carriage return as character references.</summary>
    public static string Escape(string s)
    {
        var sb = new StringBuilder(s.Length + 8);
        foreach (var c in s)
        {
            sb.Append(c switch
            {
                '"' => "&#34;",
                '\'' => "&#39;",
                '&' => "&amp;",
                '<' => "&lt;",
                '>' => "&gt;",
                '\t' => "&#x9;",
                '\n' => "&#xA;",
                '\r' => "&#xD;",
                _ => c.ToString(),
            });
        }
        return sb.ToString();
    }
}
