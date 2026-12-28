using System.Buffers;
using System.Numerics;
using System.Text;
using System.Text.Json;

namespace SmrutiBase;

/// <summary>JSON as PocketBase writes it (<see cref="GoJsonEncoder"/>), compact, in the order it is written.</summary>
internal static class Json
{
    /// <summary>
    /// How deep JSON may be nested: Go's limit (jsontext's maxNestingDepth). .NET's own default is 64 levels, which a
    /// JSON field's value may pass, so stored and sent JSON is parsed with <see cref="Parse(string)"/>.
    /// </summary>
    public const int MaxDepth = 10_000;

    public static readonly JsonDocumentOptions DeepOptions = new() { MaxDepth = MaxDepth };

    /// <summary>
    /// What parsing one text may cost. When an object or array ends, JsonDocument looks for its start through every token
    /// since: tokens times depth in all, where Go's decoder reads each token once. The limit leaves room for a value of
    /// <see cref="MaxDepth"/> levels (150 million steps), and is never reached by JSON of up to 64 levels.
    /// </summary>
    internal const long MaxCost = 200_000_000;
    private const int FreeDepth = 64, FreeLength = 8_192;

    public static JsonDocument Parse(string json)
    {
        if (json.Length > FreeLength && Depth<char>(json) > FreeDepth) CheckCost(Encoding.UTF8.GetBytes(json));
        return JsonDocument.Parse(json, DeepOptions);
    }

    public static JsonDocument Parse(ReadOnlyMemory<byte> json) => Parse(json, DeepOptions);

    public static JsonDocument Parse(ReadOnlyMemory<byte> json, JsonDocumentOptions options)
    {
        if (json.Length > FreeLength && Depth(json.Span) > FreeDepth) CheckCost(json.Span);
        return JsonDocument.Parse(json, options);
    }

    /// <summary>The deepest nesting in a JSON text.</summary>
    internal static int Depth<T>(ReadOnlySpan<T> json) where T : unmanaged, INumber<T>
    {
        T quote = T.CreateTruncating('"'), escape = T.CreateTruncating('\\');
        ReadOnlySpan<T> marks = [quote, T.CreateTruncating('['), T.CreateTruncating('{'), T.CreateTruncating(']'), T.CreateTruncating('}')];
        int depth = 0, deepest = 0;
        for (int at; (at = json.IndexOfAny(marks)) >= 0;)
        {
            var mark = json[at];
            json = json[(at + 1)..];
            if (mark == quote)
            {
                while ((at = json.IndexOfAny(quote, escape)) >= 0 && json[at] == escape) json = json[Math.Min(at + 2, json.Length)..];
                if (at < 0) return deepest;
                json = json[(at + 1)..];
            }
            else if (mark == marks[1] || mark == marks[2]) deepest = Math.Max(deepest, ++depth);
            else depth--;
        }
        return deepest;
    }

    /// <summary>The steps JsonDocument takes to find where each object and array starts.</summary>
    internal static long Cost(ReadOnlySpan<byte> json)
    {
        var reader = new Utf8JsonReader(json, new JsonReaderOptions { MaxDepth = MaxDepth, AllowMultipleValues = true });
        var starts = new Stack<long>();
        long tokens = 0, cost = 0;
        while (reader.Read())
        {
            tokens++;
            if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray) starts.Push(tokens);
            else if (reader.TokenType is JsonTokenType.EndObject or JsonTokenType.EndArray) cost += tokens - starts.Pop();
        }
        return cost;
    }

    private static void CheckCost(ReadOnlySpan<byte> json)
    {
        if (Cost(json) > MaxCost) throw new JsonException("exceeded max depth");
    }

    private static readonly SearchValues<char> Outside = SearchValues.Create(" \t\r\n\""), Inside = SearchValues.Create("\"\\");

    /// <summary>
    /// A stored JSON text as a value of an answer: as PocketBase writes one, without white space between the tokens and with
    /// only the escapes that are needed. A line break would also end the line of a realtime event. Numbers stay as they are.
    /// </summary>
    public static void WriteStored(Utf8JsonWriter w, string json)
    {
        if (!IsCompact(json))
        {
            try
            {
                w.WriteRawValue(WriteBytes(x =>
                {
                    var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(json), new JsonReaderOptions { MaxDepth = MaxDepth });
                    reader.Read();
                    Copy(ref reader, x);
                }), skipInputValidation: true);
                return;
            }
            catch (JsonException)
            {
                // another program stored it
            }
        }
        w.WriteRawValue(json, skipInputValidation: true);
    }

    /// <summary>Whether a JSON text is already as <see cref="WriteStored"/> writes it.</summary>
    internal static bool IsCompact(ReadOnlySpan<char> json)
    {
        while (true)
        {
            var at = json.IndexOfAny(Outside);
            if (at < 0) return true;
            if (json[at] != '"') return false;
            json = json[(at + 1)..];
            while (true)
            {
                at = json.IndexOfAny(Inside);
                if (at < 0) return true;
                var escape = json[at] == '\\';
                json = json[(at + 1)..];
                if (!escape) break;
                if (json.Length > 0 && json[0] is '"' or '\\' or 'b' or 'f' or 'n' or 'r' or 't') json = json[1..];
                // a control character without a name of its own
                else if (json.Length > 4 && json.StartsWith("u00") && json[3] is '0' or '1' && json[4] is (>= '0' and <= '9') or (>= 'a' and <= 'f')
                    && !(json[3] == '0' && json[4] is '8' or '9' or 'a' or 'c' or 'd')) json = json[5..];
                else return false;
            }
        }
    }

    /// <summary>
    /// A string or a name. .NET refuses one with half of a surrogate pair (<c>"\ud83d"</c>); Go reads it as U+FFFD, which is what
    /// <see cref="GoJsonEncoder"/> writes for a half that stands alone in a text.
    /// </summary>
    private static string Text(ref Utf8JsonReader reader)
    {
        if (!reader.ValueIsEscaped || reader.ValueSpan.IndexOf("\\ud"u8) < 0 && reader.ValueSpan.IndexOf("\\uD"u8) < 0) return reader.GetString()!;
        var text = Encoding.UTF8.GetString(reader.ValueSpan);
        var sb = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] != '\\') { sb.Append(text[i]); continue; }
            switch (text[++i])
            {
                case 'u': sb.Append((char)ushort.Parse(text.AsSpan(i + 1, 4), System.Globalization.NumberStyles.AllowHexSpecifier, System.Globalization.CultureInfo.InvariantCulture)); i += 4; break;
                case 'b': sb.Append('\b'); break;
                case 'f': sb.Append('\f'); break;
                case 'n': sb.Append('\n'); break;
                case 'r': sb.Append('\r'); break;
                case 't': sb.Append('\t'); break;
                case var c: sb.Append(c); break; // a quote, a slash, a backslash
            }
        }
        return sb.ToString();
    }

    private static readonly JsonDocumentOptions Strict = new() { MaxDepth = MaxDepth, AllowDuplicateProperties = false };

    /// <summary>Whether a text is JSON for a json field: a name that comes twice in one object is a mistake.</summary>
    public static bool IsValid(string json)
    {
        try
        {
            using var _ = Parse(Encoding.UTF8.GetBytes(json), Strict);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return Rec.IsValidJson(json); // a name with half of a surrogate pair can't be compared with the others
        }
    }

    /// <summary>
    /// The value the reader is at, up to its last token. <paramref name="decoded"/>: with the numbers as Go writes them after it
    /// read them into an <c>any</c>, where all of them are float64.
    /// </summary>
    internal static void Copy(ref Utf8JsonReader reader, Utf8JsonWriter w, bool decoded = false)
    {
        for (var depth = reader.CurrentDepth; ; reader.Read())
        {
            switch (reader.TokenType)
            {
                case JsonTokenType.StartObject: w.WriteStartObject(); continue;
                case JsonTokenType.StartArray: w.WriteStartArray(); continue;
                case JsonTokenType.PropertyName: w.WritePropertyName(Text(ref reader)); continue;
                case JsonTokenType.EndObject: w.WriteEndObject(); break;
                case JsonTokenType.EndArray: w.WriteEndArray(); break;
                case JsonTokenType.String when !reader.ValueIsEscaped: w.WriteStringValue(reader.ValueSpan); break;
                case JsonTokenType.String: w.WriteStringValue(Text(ref reader)); break;
                // up to 15 digits are the same either way
                case JsonTokenType.Number when decoded && (reader.ValueSpan.Length > 15 || reader.ValueSpan.IndexOfAnyExceptInRange((byte)'0', (byte)'9') >= 0) && reader.TryGetDouble(out var d) && double.IsFinite(d):
                    w.WriteRawValue(GoFloat.Json(d), skipInputValidation: true);
                    break;
                case JsonTokenType.Number: w.WriteRawValue(reader.ValueSpan, skipInputValidation: true); break;
                case JsonTokenType.True or JsonTokenType.False: w.WriteBooleanValue(reader.TokenType == JsonTokenType.True); break;
                default: w.WriteNullValue(); break;
            }
            if (reader.CurrentDepth == depth) return;
        }
    }

    /// <summary>A JSON node's text, as deep as Go allows (<c>ToJsonString</c> stops at 1,000 levels).</summary>
    public static string Write(System.Text.Json.Nodes.JsonNode node) => Write(w => node.WriteTo(w));

    public static string Write(Action<Utf8JsonWriter> write) => Encoding.UTF8.GetString(Buffer(write).WrittenSpan);

    public static byte[] WriteBytes(Action<Utf8JsonWriter> write) => Buffer(write).WrittenSpan.ToArray();

    private static ArrayBufferWriter<byte> Buffer(Action<Utf8JsonWriter> write)
    {
        var buffer = new ArrayBufferWriter<byte>(512);
        using (var w = new Utf8JsonWriter(buffer, GoJsonEncoder.Options)) write(w);
        return buffer;
    }
}
