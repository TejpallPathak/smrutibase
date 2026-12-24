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
