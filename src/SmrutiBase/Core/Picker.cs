using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using SmrutiBase.Mail;

namespace SmrutiBase;

/// <summary>A <c>?fields=</c> that can't be read (an unknown modifier, unbalanced parentheses), with PocketBase's message.</summary>
internal sealed class PickerException(string message) : Exception(message);

/// <summary>A modifier that failed on a value (PocketBase's ErrInvalidModifierData): the answer is then sent whole.</summary>
internal sealed class PickerDataException(string message) : Exception(message);

/// <summary>
/// <c>?fields=id,title:excerpt(200,true),expand.owner.name,*</c>: a port of PocketBase's tools/picker. It holds the fields
/// wanted at one level of an answer; <see cref="For"/> says what becomes of a key. A field picks a whole value, and a
/// longer path beside it ("data,data.a") changes nothing.
/// </summary>
internal sealed partial class Picker
{
    /// <summary>What to do with a key: leave it out, or keep its value, whole, changed by a modifier, or with only some of its fields.</summary>
    internal readonly record struct Pick(bool Keep, Excerpt? Modifier = null, Picker? Fields = null)
    {
        public static readonly Pick Whole = new(true);
        public bool IsWhole => Keep && Modifier is null && Fields is null;
    }

    private readonly Dictionary<string, Excerpt?> _fields;
    private readonly Dictionary<string, Pick> _known = new(StringComparer.Ordinal);

    private Picker(Dictionary<string, Excerpt?> fields) => _fields = fields;

    /// <summary>pickMapFields: the fields that are this key or a path under it; "*" stands for every key without one.</summary>
    public Pick For(string key)
    {
        if (_known.TryGetValue(key, out var pick)) return pick;
        return _known[key] = Find(key);
    }

    private Pick Find(string key)
    {
        var path = key + ".";
        Dictionary<string, Excerpt?>? below = null;
        foreach (var (field, modifier) in _fields)
        {
            var full = field + ".";
            if (!full.StartsWith(path, StringComparison.Ordinal)) continue;
            var remains = full[path.Length..];
            if (remains.EndsWith('.')) remains = remains[..^1];
            if (remains.Length == 0) return new(true, modifier);
            (below ??= new(StringComparer.Ordinal))[remains] = modifier;
        }
        if (below is not null) return new(true, null, new Picker(below));
        return _fields.TryGetValue("*", out var all) ? new(true, all) : default;
    }

    /// <summary>
    /// pickParsedFields: an object keeps the picked keys, and so does each object of a list; any other value stays whole.
    /// With <paramref name="searchResult"/> it applies to the "items" of a page, whose other members stay (PocketBase's
    /// search.Result). The JSON is read token by token, so neither its depth nor its size costs more than its length.
    /// </summary>
    public void Write(Utf8JsonWriter w, ReadOnlySpan<byte> json, bool searchResult = false) => Write(w, json, new Pick(true, null, this), searchResult);

    /// <summary>The value of a kept key.</summary>
    public static void WriteValue(Utf8JsonWriter w, ReadOnlySpan<byte> json, Pick pick) => Write(w, json, pick, searchResult: false);

    private static void Write(Utf8JsonWriter w, ReadOnlySpan<byte> json, Pick pick, bool searchResult)
    {
        var reader = new Utf8JsonReader(json, new JsonReaderOptions { MaxDepth = Json.MaxDepth });
        var open = new Stack<(Picker Fields, bool IsPage)>(); // the objects and lists that are being picked from
        reader.Read();
        while (true)
        {
            // the reader is at the first token of a value, and `pick` says what becomes of it
            if (pick.Fields is { } fields && reader.TokenType == JsonTokenType.StartObject)
            {
                w.WriteStartObject();
                open.Push((fields, searchResult && open.Count == 0));
            }
            else if (pick.Fields is { } itemFields && StartsWithObject(reader))
            {
                w.WriteStartArray();
                open.Push((itemFields, false));
            }
            else if (pick.Modifier is { } excerpt && reader.TokenType == JsonTokenType.String) w.WriteStringValue(excerpt.Apply(reader.GetString()!));
            else Copy(ref reader, w);

            // on to the next value to write
            while (true)
            {
                if (open.Count == 0) return;
                reader.Read();
                if (reader.TokenType is JsonTokenType.EndObject or JsonTokenType.EndArray)
                {
                    if (reader.TokenType == JsonTokenType.EndObject) w.WriteEndObject();
                    else w.WriteEndArray();
                    open.Pop();
                    continue;
                }
                var level = open.Peek();
                if (reader.TokenType != JsonTokenType.PropertyName)
                {
                    // an item of a list whose first one is an object: PocketBase panics at any other kind
                    pick = reader.TokenType == JsonTokenType.StartObject ? new(true, null, level.Fields) : Pick.Whole;
                    break;
                }
                var name = reader.GetString()!;
                pick = !level.IsPage ? level.Fields.For(name) : name == "items" ? new(true, null, level.Fields) : Pick.Whole;
                reader.Read();
                if (pick.Keep)
                {
                    w.WritePropertyName(name);
                    break;
                }
                reader.Skip();
            }
        }
    }

    // `ahead` is a copy: the caller's reader stays where it is.
    private static bool StartsWithObject(Utf8JsonReader ahead) =>
        ahead.TokenType == JsonTokenType.StartArray && ahead.Read() && ahead.TokenType == JsonTokenType.StartObject;

    // The value the reader is at, up to its last token.
    private static void Copy(ref Utf8JsonReader reader, Utf8JsonWriter w)
    {
        for (var depth = reader.CurrentDepth; ; reader.Read())
        {
            switch (reader.TokenType)
            {
                case JsonTokenType.StartObject: w.WriteStartObject(); continue;
                case JsonTokenType.StartArray: w.WriteStartArray(); continue;
                case JsonTokenType.PropertyName: w.WritePropertyName(reader.GetString()!); continue;
                case JsonTokenType.EndObject: w.WriteEndObject(); break;
                case JsonTokenType.EndArray: w.WriteEndArray(); break;
                case JsonTokenType.String when !reader.ValueIsEscaped: w.WriteStringValue(reader.ValueSpan); break;
                case JsonTokenType.String: w.WriteStringValue(reader.GetString()); break;
                case JsonTokenType.Number: w.WriteRawValue(reader.ValueSpan, skipInputValidation: true); break;
                case JsonTokenType.True or JsonTokenType.False: w.WriteBooleanValue(reader.TokenType == JsonTokenType.True); break;
                default: w.WriteNullValue(); break;
            }
            if (reader.CurrentDepth == depth) return;
        }
    }

    /// <summary>The picker of a request's ?fields= (its first value, as Go's Query().Get reads it).</summary>
    public static Picker? FromQuery(IQueryCollection query) => Parse(query["fields"] is { Count: > 0 } v ? v[0] : null);

    /// <summary>parseFields; null when no field is named, which keeps everything.</summary>
    public static Picker? Parse(string? fields)
    {
        if (string.IsNullOrEmpty(fields)) return null;
        var result = new Dictionary<string, Excerpt?>(StringComparer.Ordinal);
        foreach (var field in Tokens(fields, [','], ignoreParenthesis: false))
        {
            var colon = field.IndexOf(':');
            if (colon < 0) result[field] = null;
            else result[field[..colon]] = Modifier(field[(colon + 1)..]);
        }
        return result.Count == 0 ? null : new Picker(result);
    }

    // initModifer
    private static Excerpt Modifier(string raw)
    {
        var parts = Tokens(raw, ['(', ')', ',', ' '], ignoreParenthesis: true);
        if (parts.Count == 0) throw new PickerException("invalid or empty modifier expression " + Go.Quote(raw));
        if (parts[0] != "excerpt") throw new PickerException("missing or invalid modifier " + Go.Quote(parts[0]));
        return Excerpt.New(parts[1..]);
    }

    private static List<string> Tokens(string text, char[] separators, bool ignoreParenthesis) =>
        new Tokenizer(text, separators, message => new PickerException(message), ignoreParenthesis: ignoreParenthesis).ScanAll();

    /// <summary>The :excerpt(max, withEllipsis?) modifier: the start of the plain text of an HTML value.</summary>
    internal sealed partial record Excerpt(long Max, bool Ellipsis)
    {
        private static readonly HashSet<string> ExcludeTags = new(StringComparer.Ordinal)
        {
            "head", "style", "script", "iframe", "embed", "applet", "object", "svg", "img", "picture", "dialog", "template",
            "button", "form", "textarea", "input", "select", "option",
        };

        private static readonly HashSet<string> InlineTags = new(StringComparer.Ordinal)
        {
            "a", "abbr", "acronym", "b", "bdo", "big", "br", "button", "cite", "code", "em", "i", "label", "q", "small",
            "span", "strong", "strike", "sub", "sup", "time",
        };

        /// <summary>newExcerptModifier</summary>
        public static Excerpt New(IReadOnlyList<string> args)
        {
            if (args.Count == 0) throw new PickerException("max argument is required - expected (max, withEllipsis?)");
            if (args.Count > 2) throw new PickerException("too many arguments - expected (max, withEllipsis?)");
            var max = GoCast.ToInt64(args[0]);
            if (max <= 0) throw new PickerException("max argument must be > 0");
            return new Excerpt(max, args.Count > 1 && GoCast.ToBool(args[1]));
        }

        // Go's \s
        [GeneratedRegex("[\\t\\n\\f\\r ]+")]
        private static partial Regex Spaces();

        /// <summary>excerptModifier.Modify</summary>
        public string Apply(string html)
        {
            HtmlNode doc;
            try { doc = HtmlParser.Parse(Encoding.UTF8.GetBytes(html)); }
            catch (HtmlParseException ex) { throw new PickerDataException(ex.Message); }

            var text = new StringBuilder();
            long bytes = 0;
            var space = false;
            Strip(doc);
            var result = text.ToString().Trim();
            if (Encoding.UTF8.GetByteCount(result) <= Max) return result;
            var cut = 0;
            for (long runes = 0; cut < result.Length; runes++)
            {
                if (runes == Max)
                {
                    result = result[..cut].Trim();
                    return Ellipsis ? result + "..." : result;
                }
                cut += char.IsSurrogatePair(result, cut) ? 2 : 1;
            }
            return result;

            void Add(string s)
            {
                text.Append(s);
                bytes += Encoding.UTF8.GetByteCount(s);
            }

            void Strip(HtmlNode n)
            {
                if (n.Type == HtmlNodeType.Text)
                {
                    var t = Spaces().Replace(n.Data, " ");
                    if (space) t = t.TrimStart(' ');
                    if (t.Length > 0)
                    {
                        space = t.EndsWith(' ');
                        Add(t);
                    }
                }
                // enough text (2 more for the spaces around it, which go at the end)
                if (bytes > Max + 2) return;
                for (var c = n.FirstChild; c is not null; c = c.NextSibling)
                {
                    var element = c.Type == HtmlNodeType.Element;
                    if (element && ExcludeTags.Contains(c.Data)) continue;
                    var block = element && !InlineTags.Contains(c.Data);
                    if (block && !space) { Add(" "); space = true; }
                    Strip(c);
                    if (block && !space) { Add(" "); space = true; }
                }
            }
        }
    }
}
