using System.Globalization;
using System.Text;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SmrutiBase.OAuth2;

internal sealed class GoJsonException(string message) : Exception(message);

/// <summary>
/// The shape of a Go struct that PocketBase's providers decode a response into, so a type mismatch anywhere in it
/// fails as it does in Go (json v2: case-sensitive names, string fields need strings, int fields need integer
/// literals, bool fields need booleans, null leaves the zero value, unknown names are ignored).
/// </summary>
internal abstract record GoType
{
    public static readonly GoType Str = new Leaf("string"), Bool = new Leaf("bool"), Int = new Leaf("int64"), Any = new Leaf("any");
    public static GoType Struct(params (string Name, GoType Type)[] fields) => new StructType(fields);
    public static GoType Slice(GoType element) => new SliceType(element);

    internal sealed record Leaf(string Name) : GoType;
    internal sealed record StructType((string Name, GoType Type)[] Fields) : GoType;
    internal sealed record SliceType(GoType Element) : GoType;
}

/// <summary>
/// Reading JSON the way PocketBase's Go code does. <see cref="ParseV2"/> follows encoding/json/v2 (used by the
/// providers: duplicate names are an error), <see cref="ParseV1"/> encoding/json v1 (x/oauth2 and golang-jwt:
/// duplicates allowed, the last one wins). Values read from a checked document use Go's zero values for missing
/// and null fields. <see cref="WriteValue"/> writes a decoded map[string]any back as Go does (numbers are float64).
/// </summary>
internal static partial class GoJson
{
    public static JsonElement ParseV2(byte[] data) => Parse(data, allowDuplicates: false);
    public static JsonElement ParseV1(byte[] data) => Parse(data, allowDuplicates: true);

    /// <summary>
    /// The first JSON value only, as Go's json.Decoder.Decode reads a request body in PocketBase's BindBody: whatever
    /// follows it is ignored; an empty or whitespace-only input is an error. Duplicate names are errors (v2).
    /// </summary>
    public static JsonElement ParseFirstV2(byte[] data)
    {
        try
        {
            var reader = new Utf8JsonReader(data, new JsonReaderOptions { MaxDepth = 1000, AllowMultipleValues = true });
            using var doc = JsonDocument.ParseValue(ref reader);
            CheckDuplicates(doc.RootElement);
            return doc.RootElement.Clone();
        }
        catch (JsonException ex)
        {
            throw new GoJsonException("jsontext: " + ex.Message);
        }
    }

    private static JsonElement Parse(byte[] data, bool allowDuplicates)
    {
        try
        {
            using var doc = JsonDocument.Parse(data, new JsonDocumentOptions { MaxDepth = 1000 });
            if (!allowDuplicates) CheckDuplicates(doc.RootElement);
            return doc.RootElement.Clone();
        }
        catch (JsonException ex)
        {
            throw new GoJsonException("jsontext: " + ex.Message);
        }
    }

    /// <summary>json v2's duplicate names, at any depth. Read token by token, so the depth costs no stack.</summary>
    public static void CheckDuplicates(JsonElement e)
    {
        if (e.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array)) return;
        var reader = new Utf8JsonReader(JsonMarshal.GetRawUtf8Value(e), new JsonReaderOptions { MaxDepth = Json.MaxDepth });
        var open = new Stack<HashSet<string>>(); // the names of each open object that has any
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.StartObject) open.Push([]);
            else if (reader.TokenType == JsonTokenType.EndObject) open.Pop();
            else if (reader.TokenType == JsonTokenType.PropertyName && !open.Peek().Add(reader.GetString()!))
                throw new GoJsonException($"jsontext: duplicate object member name \"{reader.GetString()}\"");
        }
    }

    /// <summary>Decoding into map[string]any: the root must be an object or null.</summary>
    public static void CheckMap(JsonElement root)
    {
        if (root.ValueKind is not (JsonValueKind.Object or JsonValueKind.Null))
            throw new GoJsonException($"json: cannot unmarshal JSON {Kind(root)} into Go map[string]any");
        CheckNumbers(root);
    }

    // float64 can't hold every JSON number (1e400): Go fails the decode.
    private static void CheckNumbers(JsonElement e)
    {
        var reader = new Utf8JsonReader(JsonMarshal.GetRawUtf8Value(e), new JsonReaderOptions { MaxDepth = Json.MaxDepth });
        while (reader.Read())
            if (reader.TokenType == JsonTokenType.Number && !(reader.TryGetDouble(out var d) && double.IsFinite(d)))
                throw new GoJsonException("json: cannot unmarshal JSON number into Go float64: value out of range");
    }

    /// <summary>Decoding into a Go value of the given type (json v2 rules); throws on the first mismatch.</summary>
    public static void Check(JsonElement e, GoType type)
    {
        if (e.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return; // the zero value
        switch (type)
        {
            case GoType.Leaf { Name: "any" }:
                return;
            case GoType.Leaf { Name: "string" }:
                if (e.ValueKind != JsonValueKind.String) throw Mismatch(e, "string");
                return;
            case GoType.Leaf { Name: "bool" }:
                if (e.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw Mismatch(e, "bool");
                return;
            case GoType.Leaf { Name: "int64" }:
                if (e.ValueKind != JsonValueKind.Number || !IntLiteral().IsMatch(e.GetRawText()) || !e.TryGetInt64(out _)) throw Mismatch(e, "int64");
                return;
            case GoType.SliceType slice:
                if (e.ValueKind != JsonValueKind.Array) throw Mismatch(e, "slice");
                foreach (var item in e.EnumerateArray()) Check(item, slice.Element);
                return;
            case GoType.StructType st:
                if (e.ValueKind != JsonValueKind.Object) throw Mismatch(e, "struct");
                foreach (var p in e.EnumerateObject())
                    foreach (var (name, fieldType) in st.Fields)
                        if (name == p.Name) Check(p.Value, fieldType);
                return;
        }
    }

    [GeneratedRegex(@"^-?(0|[1-9][0-9]*)\z")]
    private static partial Regex IntLiteral();

    private static GoJsonException Mismatch(JsonElement e, string go) => new($"json: cannot unmarshal JSON {Kind(e)} into Go {go}");

    private static string Kind(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.Object => "object",
        JsonValueKind.Array => "array",
        JsonValueKind.String => "string",
        JsonValueKind.Number => "number",
        JsonValueKind.True or JsonValueKind.False => "boolean",
        _ => "null",
    };

    /// <summary>A member by its exact name, following a path of nested objects; Undefined when any step is missing.</summary>
    public static JsonElement At(JsonElement e, params string[] path)
    {
        foreach (var name in path)
        {
            if (e.ValueKind != JsonValueKind.Object) return default;
            var found = default(JsonElement);
            foreach (var p in e.EnumerateObject())
                if (p.Name == name) found = p.Value; // with v1 duplicates, the last one wins
            e = found;
        }
        return e;
    }

    public static string Str(JsonElement e, params string[] path) => At(e, path) is { ValueKind: JsonValueKind.String } v ? v.GetString()! : "";
    public static bool Bool(JsonElement e, params string[] path) => At(e, path).ValueKind == JsonValueKind.True;
    public static long Int(JsonElement e, params string[] path) => At(e, path) is { ValueKind: JsonValueKind.Number } v && v.TryGetInt64(out var n) ? n : 0;

    /// <summary>The items of an array member (none when missing or null).</summary>
    public static List<JsonElement> Items(JsonElement e, params string[] path) =>
        At(e, path) is { ValueKind: JsonValueKind.Array } v ? [.. v.EnumerateArray()] : [];

    /// <summary>
    /// A decoded Go value (map[string]any and friends) written back as JSON: numbers as float64, object members
    /// sorted by name (Go maps have no order; sorted keeps the output stable).
    /// </summary>
    public static void WriteValue(Utf8JsonWriter w, JsonElement e) => WriteMerged(w, default, e);

    /// <summary>
    /// <paramref name="value"/> as Go's json v2 decodes it into the map[string]any that already holds
    /// <paramref name="current"/>, written as <see cref="WriteValue"/> writes it: objects merge, null clears, arrays are
    /// replaced, and another JSON kind than the current value's is an error. A loop, so the depth costs no stack.
    /// </summary>
    public static void WriteMerged(Utf8JsonWriter w, JsonElement current, JsonElement value)
    {
        var open = new Stack<Level>();
        var (old, e) = (current, value);
        while (true)
        {
            if (e.ValueKind == JsonValueKind.Undefined) (old, e) = (default, old); // only the current map has it
            var merge = old.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null) && e.ValueKind != JsonValueKind.Null;
            if (merge && Sort(old) != Sort(e)) throw new GoJsonException($"json: cannot unmarshal JSON {Kind(e)} into Go {Kind(old)}");
            switch (e.ValueKind)
            {
                case JsonValueKind.Object:
                    w.WriteStartObject();
                    open.Push(new Level(merge ? old : default, e));
                    break;
                case JsonValueKind.Array:
                    w.WriteStartArray();
                    open.Push(new Level(e));
                    break;
                case JsonValueKind.Number:
                    w.WriteRawValue(GoFloat.Json(e.GetDouble()), skipInputValidation: true);
                    break;
                case JsonValueKind.String:
                    w.WriteStringValue(e.GetString());
                    break;
                case JsonValueKind.True or JsonValueKind.False:
                    w.WriteBooleanValue(e.ValueKind == JsonValueKind.True);
                    break;
                default:
                    w.WriteNullValue();
                    break;
            }
            while (open.TryPeek(out var level) && !level.Next(w, out old, out e)) open.Pop();
            if (open.Count == 0) return;
        }
        static JsonValueKind Sort(JsonElement x) => x.ValueKind == JsonValueKind.False ? JsonValueKind.True : x.ValueKind;
    }

    // An open object (its members, sorted) or array that WriteMerged is in.
    private sealed class Level
    {
        private readonly List<(string Name, JsonElement Old, JsonElement New)>? _members;
        private JsonElement.ArrayEnumerator _items;
        private int _next;

        public Level(JsonElement old, JsonElement value)
        {
            var members = new Dictionary<string, (JsonElement Old, JsonElement New)>(StringComparer.Ordinal);
            if (old.ValueKind == JsonValueKind.Object)
                foreach (var m in old.EnumerateObject()) members[m.Name] = (m.Value, default);
            foreach (var m in value.EnumerateObject()) members[m.Name] = (members.TryGetValue(m.Name, out var o) ? o.Old : default, m.Value);
            _members = new(members.Count);
            foreach (var (name, (o, n)) in members) _members.Add((name, o, n));
            _members.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
        }

        public Level(JsonElement array) => _items = array.EnumerateArray();

        /// <summary>The next value, its name written; false when the object or array is written to its end.</summary>
        public bool Next(Utf8JsonWriter w, out JsonElement old, out JsonElement value)
        {
            (old, value) = (default, default);
            if (_members is null)
            {
                if (_items.MoveNext()) value = _items.Current;
                else w.WriteEndArray();
                return value.ValueKind != JsonValueKind.Undefined;
            }
            if (_next == _members.Count)
            {
                w.WriteEndObject();
                return false;
            }
            (var name, old, value) = _members[_next++];
            w.WritePropertyName(name);
            return true;
        }
    }

    /// <summary>
    /// A JSON string as Go's encoding/json writes it (Go 1.22+, HTML escaping on): \b \f \n \r \t, other control
    /// characters and &lt; &gt; &amp; as \u00XX, U+2028 and U+2029 escaped, a lone surrogate as \ufffd, the rest as is.
    /// </summary>
    public static string Quote(string s)
    {
        var sb = new StringBuilder(s.Length + 2).Append('"');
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
                case '<' or '>' or '&' or < ' ': sb.Append("\\u00").Append(((int)c).ToString("x2", CultureInfo.InvariantCulture)); break;
                case '\u2028' or '\u2029': sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture)); break;
                default:
                    if (char.IsHighSurrogate(c) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1])) sb.Append(c).Append(s[++i]);
                    else if (char.IsSurrogate(c)) sb.Append("\\ufffd");
                    else sb.Append(c);
                    break;
            }
        }
        return sb.Append('"').ToString();
    }

    /// <summary>
    /// A JSON string as Go's json v2 (jsontext) writes it by default: \b \f \n \r \t, other control characters as
    /// \u00XX, a lone surrogate as \ufffd; no HTML escaping and U+2028 and U+2029 kept.
    /// </summary>
    public static string QuoteV2(string s)
    {
        var sb = new StringBuilder(s.Length + 2).Append('"');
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
                case < ' ': sb.Append("\\u00").Append(((int)c).ToString("x2", CultureInfo.InvariantCulture)); break;
                default:
                    if (char.IsHighSurrogate(c) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1])) sb.Append(c).Append(s[++i]);
                    else if (char.IsSurrogate(c)) sb.Append("\\ufffd");
                    else sb.Append(c);
                    break;
            }
        }
        return sb.Append('"').ToString();
    }

    /// <summary>A value as Go's spf13/cast.ToBool sees it.</summary>
    public static bool CastBool(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.String => e.GetString() is "1" or "t" or "T" or "TRUE" or "true" or "True",
        JsonValueKind.Number => e.GetDouble() != 0,
        _ => false,
    };

    /// <summary>A value as Go's fmt.Sprint prints a decoded JSON value (float64 numbers with %v).</summary>
    public static string Sprint(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.String => e.GetString()!,
        JsonValueKind.Number => GoFloat.G(e.GetDouble()),
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        JsonValueKind.Null or JsonValueKind.Undefined => "<nil>",
        _ => SprintComposite(e),
    };

    private static string SprintComposite(JsonElement e)
    {
        if (e.ValueKind == JsonValueKind.Array) return "[" + string.Join(" ", e.EnumerateArray().Select(Sprint)) + "]";
        var members = new SortedDictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var p in e.EnumerateObject()) members[p.Name] = p.Value;
        return "map[" + string.Join(" ", members.Select(m => m.Key + ":" + Sprint(m.Value))) + "]";
    }

    /// <summary>Go's url.QueryEscape: spaces become "+", everything but letters, digits and -_.~ is %XX-escaped.</summary>
    public static string QueryEscape(string s)
    {
        var sb = new System.Text.StringBuilder(s.Length);
        foreach (var b in System.Text.Encoding.UTF8.GetBytes(s))
        {
            if (b is >= (byte)'a' and <= (byte)'z' or >= (byte)'A' and <= (byte)'Z' or >= (byte)'0' and <= (byte)'9' or (byte)'-' or (byte)'_' or (byte)'.' or (byte)'~')
                sb.Append((char)b);
            else if (b == ' ') sb.Append('+');
            else sb.Append('%').Append(b.ToString("X2", CultureInfo.InvariantCulture));
        }
        return sb.ToString();
    }

    /// <summary>Go's url.Values.Encode: keys sorted, each value as key=value with QueryEscape, joined by "&amp;".</summary>
    public static string EncodeValues(IEnumerable<KeyValuePair<string, string>> values) =>
        string.Join("&", values.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => QueryEscape(kv.Key) + "=" + QueryEscape(kv.Value)));

    /// <summary>
    /// Go's url.ParseQuery: pairs split on "&amp;" (a ";" is an error), "+" is a space, bad escapes are an error
    /// (the first error is returned after parsing the rest).
    /// </summary>
    public static Dictionary<string, List<string>> ParseQuery(string query, out string? error)
    {
        var values = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        error = null;
        foreach (var part in query.Split('&'))
        {
            if (part.Length == 0) continue;
            if (part.Contains(';')) { error ??= "invalid semicolon separator in query"; continue; }
            var eq = part.IndexOf('=');
            var (rawKey, rawValue) = eq < 0 ? (part, "") : (part[..eq], part[(eq + 1)..]);
            if (Unescape(rawKey) is not { } key) { error ??= $"invalid URL escape \"{BadEscape(rawKey)}\""; continue; }
            if (Unescape(rawValue) is not { } value) { error ??= $"invalid URL escape \"{BadEscape(rawValue)}\""; continue; }
            if (!values.TryGetValue(key, out var list)) values[key] = list = [];
            list.Add(value);
        }
        return values;
    }

    private static string? Unescape(string s)
    {
        if (!s.Contains('%') && !s.Contains('+')) return s;
        var bytes = new List<byte>(s.Length);
        var raw = System.Text.Encoding.UTF8.GetBytes(s);
        for (var i = 0; i < raw.Length; i++)
        {
            if (raw[i] == '+') bytes.Add((byte)' ');
            else if (raw[i] == '%')
            {
                if (i + 2 >= raw.Length || !Uri.IsHexDigit((char)raw[i + 1]) || !Uri.IsHexDigit((char)raw[i + 2])) return null;
                bytes.Add((byte)Convert.ToInt32(((char)raw[i + 1]).ToString() + (char)raw[i + 2], 16));
                i += 2;
            }
            else bytes.Add(raw[i]);
        }
        return System.Text.Encoding.UTF8.GetString([.. bytes]);
    }

    private static string BadEscape(string s)
    {
        var i = s.IndexOf('%');
        var end = Math.Min(s.Length, i + 3);
        return s[i..end];
    }
}
