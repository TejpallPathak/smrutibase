using System.Collections;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SmrutiBase;

/// <summary>PocketBase's types.JSONRaw: raw JSON text, or nothing (which reads and prints as "null").</summary>
internal readonly record struct GoJsonRaw(string? Raw)
{
    /// <summary>JSONRaw.String() and MarshalJSON(): the text, or "null" when empty.</summary>
    public override string ToString() => string.IsNullOrEmpty(Raw) ? "null" : Raw;
}

/// <summary>
/// spf13/cast v1.10.0 (the version PocketBase uses) and PocketBase's list.ToUniqueStringSlice, over the .NET values a
/// program passes in. The Go types they stand for: string; bool; the integer types; double (float64) and float (float32;
/// decimal is read as float64); byte[]; DateTime and DateTimeOffset (time.Time); <see cref="GoInstant"/> (PocketBase's
/// types.DateTime); <see cref="GoJsonRaw"/> (types.JSONRaw); <see cref="GeoPoint"/>; lists (a slice) and string-keyed
/// dictionaries (a map). JSON values (<see cref="JsonElement"/>, <see cref="JsonNode"/>) are read as Go decodes JSON into
/// <c>any</c>: numbers as float64, arrays as slices, objects as maps. Errors give the zero value, as the non-E functions do.
/// </summary>
internal static class GoCast
{
    /// <summary>A JSON value as Go's <c>any</c> holds it; other values unchanged.</summary>
    public static object? Plain(object? v) => v switch
    {
        JsonElement e => PlainJson(e),
        JsonValue jv => JsonValuePlain(jv),
        JsonArray ja => ja.Select(Plain).ToList(),
        JsonObject jo => jo.Aggregate(new Dictionary<string, object?>(StringComparer.Ordinal), (d, p) => { d[p.Key] = Plain(p.Value); return d; }),
        Enum en => Convert.ToInt64(en, CultureInfo.InvariantCulture),
        char c => c.ToString(),
        decimal m => (double)m,
        _ => v,
    };

    // An array or object PlainJson is filling, with its enumerator.
    private sealed class OpenJson
    {
        public JsonElement.ArrayEnumerator Items;
        public JsonElement.ObjectEnumerator Members;
        public List<object?>? List;
        public Dictionary<string, object?>? Map;
    }

    // A parsed JSON value as Go's any, copied from a list of open arrays and objects rather than by recursion, as Go's
    // decoder reads up to 10,000 levels. A repeated member name keeps its last value.
    private static object? PlainJson(JsonElement root)
    {
        var result = One(root, out var first);
        if (first is null) return result;
        var open = new List<OpenJson> { first };
        while (open.Count > 0)
        {
            var top = open[^1];
            OpenJson? next;
            if (top.List is { } list)
            {
                if (!top.Items.MoveNext())
                {
                    open.RemoveAt(open.Count - 1);
                    continue;
                }
                list.Add(One(top.Items.Current, out next));
            }
            else
            {
                if (!top.Members.MoveNext())
                {
                    open.RemoveAt(open.Count - 1);
                    continue;
                }
                var p = top.Members.Current;
                top.Map![p.Name] = One(p.Value, out next);
            }
            if (next is not null) open.Add(next);
        }
        return result;

        static object? One(JsonElement e, out OpenJson? open)
        {
            open = null;
            switch (e.ValueKind)
            {
                case JsonValueKind.String: return e.GetString();
                case JsonValueKind.Number: return e.GetDouble();
                case JsonValueKind.True: return true;
                case JsonValueKind.False: return false;
                case JsonValueKind.Array:
                    var list = new List<object?>(e.GetArrayLength());
                    open = new OpenJson { Items = e.EnumerateArray(), List = list };
                    return list;
                case JsonValueKind.Object:
                    var map = new Dictionary<string, object?>(StringComparer.Ordinal);
                    open = new OpenJson { Members = e.EnumerateObject(), Map = map };
                    return map;
                default: return null;
            }
        }
    }

    // A JSON leaf, whether it was parsed (it holds a JsonElement) or made from a .NET value (JsonValue.Create).
    private static object? JsonValuePlain(JsonValue jv)
    {
        if (jv.TryGetValue<JsonElement>(out var el)) return Plain(el);
        switch (jv.GetValueKind())
        {
            case JsonValueKind.String: return jv.GetValue<string>();
            case JsonValueKind.True: return true;
            case JsonValueKind.False: return false;
            case JsonValueKind.Number:
                if (jv.TryGetValue<double>(out var d)) return d;
                if (jv.TryGetValue<long>(out var l)) return (double)l;
                if (jv.TryGetValue<int>(out var i)) return (double)i;
                if (jv.TryGetValue<decimal>(out var m)) return (double)m;
                if (jv.TryGetValue<float>(out var f)) return (double)f;
                return null;
            default: return null;
        }
    }

    /// <summary>cast.ToString.</summary>
    public static string ToString(object? v)
    {
        v = Plain(v);
        return v switch
        {
            null => "",
            string s => s,
            bool b => b ? "true" : "false",
            double d => GoFloat.F(d),
            float f => GoFloat.F32(f),
            long or int or short or sbyte => Convert.ToInt64(v, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture),
            ulong or uint or ushort or byte => Convert.ToUInt64(v, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture),
            byte[] bytes => GoUtf8.Decode(bytes),
            GoInstant t => GoDate.Format(t), // types.DateTime's String()
            GoJsonRaw j => j.ToString(),
            GeoPoint p => p.ToString(),
            DateTime dt => GoTime.From(dt).ToString(), // time.Time's String(): a script's date is in the server's time zone
            GoTime time => time.ToString(),
            DateTimeOffset dto => GoDate.GoString(GoInstant.From(dto)),
            System.Numerics.BigInteger big => big.ToString(CultureInfo.InvariantCulture), // *big.Int's String()
            IGoNamedNumber n => n.Text ?? n.Number.ToString(CultureInfo.InvariantCulture),
            Exception ex => ex.Message,
            _ => "",
        };
    }

    /// <summary>cast.ToBool.</summary>
    public static bool ToBool(object? v)
    {
        v = Plain(v);
        return v switch
        {
            bool b => b,
            null => false,
            long or int or short or sbyte => Convert.ToInt64(v, CultureInfo.InvariantCulture) != 0,
            ulong or uint or ushort or byte => Convert.ToUInt64(v, CultureInfo.InvariantCulture) != 0,
            double d => d != 0,
            float f => f != 0,
            IGoNamedNumber n => n.Number != 0,
            string s => ParseBool(s) ?? false,
            _ => false,
        };
    }

    /// <summary>cast.ToFloat64.</summary>
    public static double ToFloat64(object? v)
    {
        v = Plain(v);
        return v switch
        {
            double d => d,
            float f => f,
            long or int or short or sbyte => Convert.ToInt64(v, CultureInfo.InvariantCulture),
            ulong or uint or ushort or byte => Convert.ToUInt64(v, CultureInfo.InvariantCulture),
            bool b => b ? 1 : 0,
            IGoNamedNumber n => n.Number,
            null => 0,
            string s => s.Length == 0 ? 0 : ParseFloat(s) ?? 0,
            _ => 0,
        };
    }

    /// <summary>cast.ToInt64 (and ToInt, which is 64 bits wide in Go on 64-bit systems).</summary>
    public static long ToInt64(object? v)
    {
        v = Plain(v);
        return v switch
        {
            long or int or short or sbyte => Convert.ToInt64(v, CultureInfo.InvariantCulture),
            ulong u => unchecked((long)u),
            uint or ushort or byte => Convert.ToInt64(v, CultureInfo.InvariantCulture),
            double d => Truncate(d),
            float f => Truncate(f),
            bool b => b ? 1 : 0,
            IGoNamedNumber n => n.Number,
            null => 0,
            string s => s.Length == 0 ? 0 : ParseInt(TrimDecimal(s)) ?? 0,
            _ => 0,
        };
    }

    /// <summary>
    /// Go's int64(f), towards zero. For a number that doesn't fit Go leaves the answer to the CPU: the smallest number
    /// on x64 (CVTTSD2SQ, also for NaN), the nearest one on ARM64 (FCVTZS; 0 for NaN), which is what .NET does everywhere.
    /// </summary>
    internal static long Truncate(double d, bool? nearest = null) =>
        (nearest ?? s_nearest) || d is >= -9223372036854775808.0 and < 9223372036854775808.0 ? (long)d : long.MinValue;

    /// <summary>
    /// goja's floatToUint32, JavaScript's ToUint32: the lowest 32 bits of the whole number, however large it is, and so the
    /// same on every CPU. A smaller Go number (int8, uint8, int16, ...) takes its bits from these.
    /// </summary>
    internal static uint UInt32(double d) => double.IsFinite(d) ? unchecked((uint)(long)(Math.Truncate(d) % 4294967296d)) : 0;

    /// <summary>
    /// Go's uint8(f) of a float64, which goes by way of an int32: as <see cref="Truncate"/>, a number that doesn't fit one is
    /// the smallest on x64 (so the byte is 0) and the nearest on ARM64 (255).
    /// </summary>
    internal static byte ToByte(double d, bool? nearest = null) =>
        unchecked((byte)((nearest ?? s_nearest) || d is > -2147483649.0 and < 2147483648.0 ? (int)d : int.MinValue));

    private static readonly bool s_nearest = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture == System.Runtime.InteropServices.Architecture.Arm64;

    /// <summary>cast.ToStringSlice (nil on error).</summary>
    public static List<string>? ToStringSlice(object? v)
    {
        v = Plain(v);
        switch (v)
        {
            case null: return null;
            case IEnumerable<string> strings: return [.. strings];
            case string s: return [.. s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)]; // strings.Fields
            case byte[] bytes: return [.. bytes.Select(b => b.ToString(CultureInfo.InvariantCulture))]; // a slice of uint8
            case IDictionary: break;
            case IEnumerable items:
                var result = new List<string>();
                foreach (var item in items)
                {
                    if (!TryToString(item, out var str)) return null;
                    result.Add(str);
                }
                return result;
        }
        return TryToString(v, out var one) ? [one] : null;
    }

    // cast.ToStringE: whether the value converts without an error.
    internal static bool TryToString(object? v, out string s)
    {
        v = Plain(v);
        s = ToString(v);
        return v is null or string or bool or double or float or long or int or short or sbyte or ulong or uint or ushort or byte
            or byte[] or GoInstant or GoJsonRaw or GeoPoint or DateTime or DateTimeOffset or GoTime or System.Numerics.BigInteger or IGoNamedNumber or Exception;
    }

    /// <summary>
    /// PocketBase's list.ToUniqueStringSlice: a string is read as a JSON array of strings when it contains "[" (and taken
    /// whole when that fails); a JSON value (types.JSONRaw, types.DateTime) is decoded as one; anything else goes through
    /// cast.ToStringSlice. Empty strings and repeats are dropped.
    /// </summary>
    public static List<string> ToUniqueStringSlice(object? v)
    {
        v = Plain(v);
        List<string>? result;
        switch (v)
        {
            case null: result = null; break;
            case List<string> list: result = list; break;
            case string[] array: result = [.. array]; break;
            case string s:
                if (s.Length == 0) { result = null; break; }
                result = [];
                if (!s.Contains('[') || !JsonStrings(s, result)) result.Add(s);
                break;
            case GoJsonRaw j: JsonStrings(j.ToString(), result = []); break;
            // the types with a MarshalJSON of their own: its text isn't a list of strings
            case GoInstant or GoTime or DateTime or DateTimeOffset or System.Numerics.BigInteger: result = null; break;
            default: result = ToStringSlice(v); break;
        }
        return NonzeroUniques(result);
    }

    private static List<string> NonzeroUniques(List<string>? list)
    {
        var result = new List<string>(list?.Count ?? 0);
        if (list is null) return result;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var s in list)
            if (s.Length > 0 && seen.Add(s)) result.Add(s);
        return result;
    }

    // json.Unmarshal into a []string: null items are "", anything else that isn't a string is an error, which keeps the
    // items before it.
    private static bool JsonStrings(string text, List<string> result)
    {
        try
        {
            var r = new Utf8JsonReader(System.Text.Encoding.UTF8.GetBytes(text), new JsonReaderOptions { MaxDepth = Json.MaxDepth });
            r.Read();
            if (r.TokenType == JsonTokenType.Null) return !r.Read();
            if (r.TokenType != JsonTokenType.StartArray) return false;
            while (r.Read() && r.TokenType != JsonTokenType.EndArray)
                if (r.TokenType == JsonTokenType.String) result.Add(r.GetString()!);
                else if (r.TokenType == JsonTokenType.Null) result.Add("");
                else return false;
            return !r.Read();
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) // the latter: half of a surrogate pair
        {
            return false;
        }
    }

    /// <summary>Go's strconv.ParseBool; null for anything else.</summary>
    public static bool? ParseBool(string s) => s switch
    {
        "1" or "t" or "T" or "TRUE" or "true" or "True" => true,
        "0" or "f" or "F" or "FALSE" or "false" or "False" => false,
        _ => null,
    };

    /// <summary>
    /// Go's strconv.ParseFloat(s, 64): decimal and hexadecimal (0x…p…) numbers with an optional sign, "inf", "infinity"
    /// and "nan" in any case, underscores between digits; null for a syntax error or a value out of range.
    /// </summary>
    public static double? ParseFloat(string s) => ParseFloat(s, out _);

    /// <summary>Go's strconv.ParseFloat(s, 64), telling a value out of range (ErrRange) from a syntax error.</summary>
    internal static double? ParseFloat(string s, out bool outOfRange)
    {
        outOfRange = false;
        if (s.Length == 0) return null;
        var i = 0;
        var neg = false;
        if (s[0] is '+' or '-') { neg = s[0] == '-'; i = 1; }
        var rest = s[i..];
        if (rest.Equals("inf", StringComparison.OrdinalIgnoreCase) || rest.Equals("infinity", StringComparison.OrdinalIgnoreCase))
            return neg ? double.NegativeInfinity : double.PositiveInfinity;
        if (rest.Equals("nan", StringComparison.OrdinalIgnoreCase)) return i == 0 ? double.NaN : null;
        if (s.Contains('_'))
        {
            if (!UnderscoreOk(s)) return null;
            s = s.Replace("_", "");
            rest = rest.Replace("_", "");
        }
        if (rest.Length > 2 && rest[0] == '0' && rest[1] is 'x' or 'X') return ParseHexFloat(rest[2..], neg, out outOfRange);
        // Go's grammar: digits with at most one '.', then an optional exponent with at least one digit.
        var j = 0;
        var digits = 0;
        while (j < rest.Length && char.IsAsciiDigit(rest[j])) { j++; digits++; }
        if (j < rest.Length && rest[j] == '.') { j++; while (j < rest.Length && char.IsAsciiDigit(rest[j])) { j++; digits++; } }
        if (digits == 0) return null;
        if (j < rest.Length && rest[j] is 'e' or 'E')
        {
            j++;
            if (j < rest.Length && rest[j] is '+' or '-') j++;
            var expDigits = 0;
            while (j < rest.Length && char.IsAsciiDigit(rest[j])) { j++; expDigits++; }
            if (expDigits == 0) return null;
        }
        if (j != rest.Length) return null;
        var d = double.Parse(rest, NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent, CultureInfo.InvariantCulture);
        if (double.IsInfinity(d)) { outOfRange = true; return null; } // ErrRange
        return neg ? -d : d;
    }

    private static double? ParseHexFloat(string s, bool neg, out bool outOfRange)
    {
        outOfRange = false;
        // mantissa hex digits with an optional '.', then a required 'p' exponent (decimal).
        BigInteger mant = 0;
        var exp = 0;
        var j = 0;
        var any = false;
        var afterDot = false;
        for (; j < s.Length; j++)
        {
            var c = s[j];
            if (c == '.' && !afterDot) { afterDot = true; continue; }
            if (!char.IsAsciiHexDigit(c)) break;
            mant = mant * 16 + Convert.ToInt32(c.ToString(), 16);
            if (afterDot) exp -= 4;
            any = true;
        }
        if (!any || j >= s.Length || s[j] is not ('p' or 'P')) return null;
        j++;
        var expNeg = false;
        if (j < s.Length && s[j] is '+' or '-') { expNeg = s[j] == '-'; j++; }
        var start = j;
        long e = 0;
        while (j < s.Length && char.IsAsciiDigit(s[j])) { e = Math.Min(e * 10 + (s[j] - '0'), 100000); j++; }
        if (j == start || j != s.Length) return null;
        exp += (int)(expNeg ? -e : e);
        if (mant.IsZero) return neg ? -0.0 : 0.0;
        // Exact rounding: scale the mantissa to 64 significant bits and let the conversion round once.
        var bits = (int)mant.GetBitLength();
        double d;
        if (bits > 63)
        {
            var shift = bits - 63;
            var sticky = (mant & ((BigInteger.One << shift) - 1)) != 0;
            var top = (ulong)(mant >> shift) | (sticky ? 1UL : 0UL);
            d = Math.ScaleB(top, exp + shift);
        }
        else d = Math.ScaleB((double)(ulong)mant, exp);
        if (double.IsInfinity(d)) { outOfRange = true; return null; }
        return neg ? -d : d;
    }

    /// <summary>Go's strconv.ParseInt(s, 0, 64): an optional sign, a 0x/0o/0b or leading 0 (octal) prefix, underscores only with a prefix; null on error.</summary>
    public static long? ParseInt(string s)
    {
        var neg = s.StartsWith('-');
        if (Magnitude(s, neg || s.StartsWith('+') ? s[1..] : s) is not { } n) return null;
        if (!neg && n > long.MaxValue) return null;
        if (neg && n > 9223372036854775808UL) return null;
        return neg ? unchecked(-(long)n) : (long)n;
    }

    /// <summary>Go's strconv.ParseUint(s, 0, 64): as <see cref="ParseInt"/> without a sign; null on error.</summary>
    public static ulong? ParseUint(string s) => Magnitude(s, s);

    // the digits of `s` after its sign
    private static ulong? Magnitude(string s, string body)
    {
        if (body.Length == 0) return null;
        var radix = 10;
        if (body[0] == '0' && body.Length > 1)
        {
            switch (body[1])
            {
                case 'x' or 'X': radix = 16; body = body[2..]; break;
                case 'o' or 'O': radix = 8; body = body[2..]; break;
                case 'b' or 'B': radix = 2; body = body[2..]; break;
                default: radix = 8; body = body[1..]; break;
            }
        }
        if (body.Contains('_'))
        {
            if (!UnderscoreOk(s)) return null;
            body = body.Replace("_", "");
        }
        if (body.Length == 0) return null; // "0x", "0o", "0b"
        ulong n = 0;
        foreach (var c in body)
        {
            int dgt = c switch { >= '0' and <= '9' => c - '0', >= 'a' and <= 'z' => c - 'a' + 10, >= 'A' and <= 'Z' => c - 'A' + 10, _ => 99 };
            if (dgt >= radix) return null;
            if (n > (ulong.MaxValue - (ulong)dgt) / (ulong)radix) return null;
            n = n * (ulong)radix + (ulong)dgt;
        }
        return n;
    }

    // strconv's underscoreOK: underscores only between digits, or between a base prefix and a digit.
    private static bool UnderscoreOk(string s)
    {
        var saw = '^';
        var i = 0;
        if (s.Length >= 1 && s[0] is '-' or '+') s = s[1..];
        var hex = false;
        if (s.Length >= 2 && s[0] == '0' && char.ToLowerInvariant(s[1]) is 'b' or 'o' or 'x')
        {
            i = 2;
            saw = '0';
            hex = char.ToLowerInvariant(s[1]) == 'x';
        }
        for (; i < s.Length; i++)
        {
            if (char.IsAsciiDigit(s[i]) || (hex && char.ToLowerInvariant(s[i]) is >= 'a' and <= 'f'))
            {
                saw = '0';
                continue;
            }
            if (s[i] == '_')
            {
                if (saw != '0') return false;
                saw = '_';
                continue;
            }
            if (saw == '_') return false;
            saw = '!';
        }
        return saw != '_';
    }

    // cast's trimDecimal: "12.5" reads as "12", "-.5" as "-0"; other text is left for ParseInt to refuse.
    private static string TrimDecimal(string s)
    {
        if (!s.Contains('.')) return s;
        var i = 0;
        if (s.Length > 0 && s[0] is '+' or '-') i = 1;
        var intEnd = i;
        while (intEnd < s.Length && char.IsAsciiDigit(s[intEnd])) intEnd++;
        if (intEnd >= s.Length || s[intEnd] != '.') return s;
        for (var k = intEnd + 1; k < s.Length; k++)
            if (!char.IsAsciiDigit(s[k])) return s;
        var head = s[..intEnd];
        return head switch { "-" or "+" => head + "0", "" => "0", _ => head };
    }
}

/// <summary>
/// A Go slice whose element type isn't <c>interface {}</c>, as goja exports a typed array ([]int8, []float32) and a Map
/// ([][2]interface {}): a list like any other but for its type's name and kind of element, which error texts show.
/// </summary>
internal sealed class GoNamedSlice(string goType, string elementKind) : List<object?>
{
    public string GoType { get; } = goType;
    public string ElementKind { get; } = elementKind;
}

/// <summary>
/// A Go value of a named number type (time.Duration, time.Month, fs.FileMode): to a cast, JSON, SQL and a template it is its
/// number, and where a text is wanted its String().
/// </summary>
internal interface IGoNamedNumber
{
    long Number { get; }

    /// <summary>The value's String(), or null for a type without that method.</summary>
    string? Text { get; }

    /// <summary>The type's name in Go's error texts.</summary>
    string GoType { get; }
}

/// <summary>A value with its own JSON form (a Go type's MarshalJSON); null when it has none.</summary>
internal interface IGoJsonMarshaler
{
    string? MarshalGoJson();
}

/// <summary>
/// Go's encoding/json/v2 Marshal with its default options, as PocketBase's types.JSONRaw uses it for a value that isn't
/// text: map keys in order (Go leaves them unordered; sorted is one of its orders), no HTML escaping, control characters
/// as \u00xx, Go's float text, byte arrays in base64, time.Time in RFC 3339 with nanoseconds. A value Go can't write
/// (NaN, infinity, a type with no JSON form, a map or list met again on its own path below 1,000 levels, a non-empty map
/// or list past 10,000 levels) gives null, or Go's error text. Nested values are written from a list of open maps and
/// lists rather than by recursion, so depth costs no stack.
/// </summary>
internal static class GoJsonWriter
{
    public static string? TryMarshal(object? value) => new Encoder(v1: false, null, null).Run(value);

    /// <summary>
    /// As <see cref="TryMarshal(object?)"/>, with json v2's error when Go can't write the value: "json: cannot marshal
    /// from Go float64 within \"/a/0\": unsupported value: NaN", "jsontext: exceeded max depth within \"/a/…/a\" after
    /// offset 50000", "json: cannot marshal from Go map[string]interface {} within \"/x/…/x\": encountered a cycle".
    /// <paramref name="funcType"/> names the Go func type of a value Go refuses with no reason (goja exports a JavaScript
    /// function as one); <paramref name="export"/> turns a value into what Go would hold before it is written.
    /// </summary>
    public static string? TryMarshal(object? value, Func<object, string?>? funcType, Func<object?, object?>? export, out string? error)
    {
        var encoder = new Encoder(v1: false, funcType, export);
        var json = encoder.Run(value);
        error = encoder.Error;
        return json;
    }

    /// <summary>
    /// json.Marshal (v1, which runs on v2 since Go 1.25): as v2, but HTML characters and U+2028/U+2029 escaped, and v1's
    /// errors ("json: unsupported value: NaN", "json: unsupported value: encountered a cycle via map[string]interface {}",
    /// "exceeded max depth", "json: unsupported type: T" with the name <paramref name="typeName"/> gives).
    /// </summary>
    internal static string? MarshalV1(object? value, Func<object, string?>? typeName, out string? error)
    {
        var encoder = new Encoder(v1: true, typeName, null);
        var json = encoder.Run(value);
        error = encoder.Error;
        return json;
    }

    /// <summary>What a JSON writer writes, as text.</summary>
    public static string Text(Action<System.Text.Json.Utf8JsonWriter> write)
    {
        var buffer = new System.Buffers.ArrayBufferWriter<byte>(256);
        using (var w = new System.Text.Json.Utf8JsonWriter(buffer, GoJsonEncoder.Options)) write(w);
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    // jsontext's maxNestingDepth: pushing a map or list when this many are open fails (an empty one is written as {} or
    // [] without a push, so it never does).
    private const int MaxNestingDepth = 10000;
    // json v2 looks for cycles only in maps and lists below this many levels (startDetectingCyclesAfter), among the ones
    // on the current path (visitPointer, leavePointer).
    private const int StartDetectingCyclesAfter = 1000;

    // A map or list being written: its entries in order, or its items, and how many were started.
    private sealed class Frame
    {
        public required object Container;
        public List<(string Key, object? Value)>? Entries;
        public IEnumerator? Items;
        public bool HasNext, Tracked;
        public int Index;
    }

    private sealed class Encoder(bool v1, Func<object, string?>? funcType, Func<object?, object?>? export)
    {
        private readonly StringBuilder _sb = new();
        private readonly List<Frame> _open = [];
        private HashSet<object>? _path;

        public string? Error { get; private set; }

        public string? Run(object? value)
        {
            try
            {
                if (!Begin(value)) return null;
                while (_open.Count > 0)
                {
                    var top = _open[^1];
                    object? next;
                    if (top.Entries is { } entries)
                    {
                        if (top.Index == entries.Count)
                        {
                            _sb.Append('}');
                            Close();
                            continue;
                        }
                        if (top.Index > 0) _sb.Append(',');
                        var (key, item) = entries[top.Index++];
                        AppendString(key);
                        _sb.Append(':');
                        next = item;
                    }
                    else
                    {
                        if (!top.HasNext)
                        {
                            _sb.Append(']');
                            Close();
                            continue;
                        }
                        if (top.Index > 0) _sb.Append(',');
                        top.Index++;
                        next = top.Items!.Current;
                        top.HasNext = top.Items.MoveNext();
                    }
                    if (!Begin(next)) return null;
                }
                return _sb.ToString();
            }
            finally
            {
                foreach (var f in _open) (f.Items as IDisposable)?.Dispose();
            }
        }

        private void Close()
        {
            var f = _open[^1];
            _open.RemoveAt(_open.Count - 1);
            if (f.Tracked) _path!.Remove(f.Container);
            (f.Items as IDisposable)?.Dispose();
        }

        // One value: written at once, or opened as a map or list; false (with Error) when Go can't write it.
        private bool Begin(object? v)
        {
            if (export is not null) v = export(v);
            v = GoCast.Plain(v);
            switch (v)
            {
                case null: _sb.Append("null"); return true;
                case string s: AppendString(s); return true;
                case bool b: _sb.Append(b ? "true" : "false"); return true;
                case double d:
                    if (!double.IsFinite(d)) return Fail(Unsupported("float64", double.IsNaN(d) ? "NaN" : d > 0 ? "+Inf" : "-Inf"));
                    _sb.Append(GoFloat.Json(d));
                    return true;
                case float f:
                    if (!float.IsFinite(f)) return Fail(Unsupported("float32", float.IsNaN(f) ? "NaN" : f > 0 ? "+Inf" : "-Inf"));
                    _sb.Append(GoFloat.Json32(f));
                    return true;
                case long or int or short or sbyte:
                    _sb.Append(Convert.ToInt64(v, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture));
                    return true;
                case ulong or uint or ushort or byte:
                    _sb.Append(Convert.ToUInt64(v, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture));
                    return true;
                case System.Numerics.BigInteger big: _sb.Append(big.ToString(CultureInfo.InvariantCulture)); return true;
                // json v2 asks for a format of a time.Duration, which nobody can give here
                case IGoNamedNumber { GoType: "time.Duration" } d when !v1: return Fail("json: cannot marshal from Go " + d.GoType + Within() + ": no default representation");
                case IGoNamedNumber n: _sb.Append(n.Number.ToString(CultureInfo.InvariantCulture)); return true;
                case byte[] bytes: _sb.Append('"').Append(Convert.ToBase64String(bytes)).Append('"'); return true;
                case GoInstant t: AppendString(GoDate.Format(t)); return true; // types.DateTime.MarshalJSON
                case DateTime dt: AppendString(Rfc3339Nano(dt, dt.Kind == DateTimeKind.Local ? TimeZoneInfo.Local.GetUtcOffset(dt) : null)); return true;
                case DateTimeOffset dto: AppendString(Rfc3339Nano(dto.DateTime, dto.Offset)); return true;
                case GoTime time: // what $os.stat(...).modTime() and a date from the store are
                    try
                    {
                        AppendString(time.StrictRfc3339());
                        return true;
                    }
                    catch (GoHttp.GoNetError e)
                    {
                        return Fail((v1 ? "json: error calling MarshalJSON for type time.Time: Time.MarshalJSON: " : "json: cannot marshal from Go time.Time" + Within() + ": ") + e.GoText);
                    }
            }
            if (funcType?.Invoke(v) is { } name) return Fail(v1 ? "json: unsupported type: " + name : "json: cannot marshal from Go " + name + Within());
            // the types with their own MarshalJSON: a record's public export, a collection and the settings without
            // their secrets, JSONRaw, a geo point
            var text = v switch
            {
                GoJsonRaw j => j.ToString(),
                GeoPoint p => p.ToString(),
                Rec r => Text(w => RecordJson.Write(w, r, null)),
                Collection c => Text(w => c.Write(w)),
                AppSettings st => Text(w => SettingsJson.Write(w, st, secrets: false)),
                IGoJsonMarshaler m => m.MarshalGoJson() ?? "",
                Mail.MailMessage mm => Mail.MailJson.Message(mm),
                Mail.MailClient mc => Mail.MailJson.Client(mc),
                IDictionary dict => OpenMap(dict) ? null : "",
                IEnumerable items => OpenList(items) ? null : "",
                _ => "",
            };
            if (text is null) return true; // a map or list was opened
            if (Error is not null) return false;
            if (text.Length == 0) return Fail(v1 ? "json: unsupported type: " + v.GetType().Name : "json: cannot marshal from Go " + v.GetType().Name + Within() + ": unsupported type");
            // v1 compacts a MarshalJSON's output with HTML escaping
            _sb.Append(v1 ? text.Replace("<", "\\u003c").Replace(">", "\\u003e").Replace("&", "\\u0026").Replace("\u2028", "\\u2028").Replace("\u2029", "\\u2029") : text);
            return true;
        }

        private bool OpenMap(IDictionary dict)
        {
            var entries = new List<(string Key, object? Value)>(dict.Count);
            foreach (DictionaryEntry e in dict)
            {
                // Go map keys: strings, or integers written as their decimal text.
                var key = GoCast.Plain(e.Key) switch
                {
                    string s => s,
                    long or int or short or sbyte or ulong or uint or ushort or byte => Convert.ToString(e.Key, CultureInfo.InvariantCulture),
                    _ => null,
                };
                if (key is null) return Fail(v1 ? "json: unsupported type: " + dict.GetType().Name : "json: cannot marshal from Go " + dict.GetType().Name + Within() + ": unsupported type");
                entries.Add((key, e.Value));
            }
            if (!Enter(dict, "map[string]interface {}", entries.Count == 0, out var tracked)) return false;
            if (entries.Count == 0)
            {
                _sb.Append("{}");
                return true;
            }
            entries.Sort((a, b) => Go.CompareStrings(a.Key, b.Key));
            _sb.Append('{');
            _open.Add(new Frame { Container = dict, Entries = entries, Tracked = tracked });
            return true;
        }

        private bool OpenList(IEnumerable list)
        {
            var items = list.GetEnumerator();
            var any = items.MoveNext();
            if (!Enter(list, "[]interface {}", !any, out var tracked))
            {
                (items as IDisposable)?.Dispose();
                return false;
            }
            if (!any)
            {
                (items as IDisposable)?.Dispose();
                _sb.Append("[]");
                return true;
            }
            _sb.Append('[');
            _open.Add(new Frame { Container = list, Items = items, HasNext = true, Tracked = tracked });
            return true;
        }

        // marshalObjectAny and marshalArrayAny: the cycle check, then the depth check of WriteToken for a non-empty one.
        private bool Enter(object container, string goType, bool empty, out bool tracked)
        {
            tracked = false;
            if (_open.Count + 1 > StartDetectingCyclesAfter)
            {
                _path ??= new HashSet<object>(ReferenceEqualityComparer.Instance);
                if (_path.Contains(container))
                    return Fail(v1 ? "json: unsupported value: encountered a cycle via " + goType : "json: cannot marshal from Go " + goType + Within() + ": encountered a cycle");
                if (!empty) tracked = _path.Add(container);
            }
            if (!empty && _open.Count == MaxNestingDepth)
            {
                if (tracked) _path!.Remove(container);
                tracked = false;
                // a syntax error of jsontext's encoder: its pointer and the offset of the refused '{' or '['
                return Fail(v1 ? "exceeded max depth" : "jsontext: exceeded max depth" + Within() + " after offset " + Encoding.UTF8.GetByteCount(_sb.ToString()).ToString(CultureInfo.InvariantCulture));
            }
            return true;
        }

        private string Unsupported(string goType, string value) =>
            v1 ? "json: unsupported value: " + value : "json: cannot marshal from Go " + goType + Within() + ": unsupported value: " + value;

        private bool Fail(string error)
        {
            Error = error;
            return false;
        }

        // " within \"/a/0\"": the JSON pointer of the value being written (the entry or item each open map or list is at),
        // cut to about 100 bytes as jsonwire.TruncatePointer does, quoted with strconv.Quote; nothing for the top value.
        private string Within()
        {
            if (_open.Count == 0) return "";
            var sb = new StringBuilder();
            foreach (var f in _open)
            {
                sb.Append('/');
                if (f.Entries is { } entries) sb.Append(entries[f.Index - 1].Key.Replace("~", "~0").Replace("/", "~1"));
                else sb.Append((f.Index - 1).ToString(CultureInfo.InvariantCulture));
            }
            return " within " + GoJsonV1.QuoteBytes(TruncatePointer(Encoding.UTF8.GetBytes(sb.ToString()), 100));
        }

        private void AppendString(string s)
        {
            if (v1) GoJsonV1.AppendString(_sb, s);
            else GoJsonWriter.AppendString(_sb, s);
        }
    }

    // jsonwire.TruncatePointer: the first and last n/2 bytes, cut at a '/', with "…", "…/…" or "…/…/…" between them.
    // The pointer is valid UTF-8, so a cut inside a character is a cut before a continuation byte.
    internal static byte[] TruncatePointer(byte[] s, int n)
    {
        if (s.Length <= n) return s;
        var i = n / 2;
        var j = s.Length - n / 2;
        var k = s.AsSpan(0, i).LastIndexOf((byte)'/');
        if (k > 0) i = k;
        k = s.AsSpan(j).IndexOf((byte)'/');
        if (k >= 0) j += k + 1;
        while (i > 0 && (s[i] & 0xC0) == 0x80) i--;
        while (j < s.Length && (s[j] & 0xC0) == 0x80) j++;
        var mid = s.AsSpan(i, j - i);
        var middle = mid.Count((byte)'/') switch
        {
            0 => "…",
            1 => "…/…",
            _ => "…/…/…",
        };
        if (mid.Length > 0 && mid[0] == '/' && middle != "…") middle = middle[1..];
        if (mid.Length > 0 && mid[^1] == '/' && middle != "…") middle = middle[..^1];
        return [.. s.AsSpan(0, i), .. Encoding.UTF8.GetBytes(middle), .. s.AsSpan(j)];
    }

    // jsontext's string escaping with default options: '"', '\\' and control characters only; \b \t \n \f \r short forms.
    internal static void AppendString(StringBuilder sb, string s)
    {
        sb.Append('"');
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\b': sb.Append("\\b"); break;
                case '\t': sb.Append("\\t"); break;
                case '\n': sb.Append("\\n"); break;
                case '\f': sb.Append("\\f"); break;
                case '\r': sb.Append("\\r"); break;
                default:
                    if (c < 0x20) sb.Append("\\u00").Append(((int)c).ToString("x2", CultureInfo.InvariantCulture));
                    else if (char.IsHighSurrogate(c) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1])) sb.Append(c).Append(s[++i]);
                    else if (char.IsSurrogate(c)) sb.Append('�'); // a lone half has no UTF-8 form
                    else sb.Append(c);
                    break;
            }
        }
        sb.Append('"');
    }

    // time.Time's RFC3339Nano: trailing zeros of the fraction dropped, "Z" for UTC, else the offset.
    private static string Rfc3339Nano(DateTime dt, TimeSpan? offset)
    {
        var sb = new StringBuilder(35);
        sb.Append(dt.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture));
        var ticks = dt.Ticks % TimeSpan.TicksPerSecond;
        if (ticks != 0) sb.Append('.').Append((ticks * 100).ToString("D9", CultureInfo.InvariantCulture).TrimEnd('0'));
        if (offset is not { } o || o == TimeSpan.Zero) return sb.Append('Z').ToString();
        sb.Append(o < TimeSpan.Zero ? '-' : '+');
        var abs = o.Duration();
        return sb.Append(abs.Hours.ToString("D2", CultureInfo.InvariantCulture)).Append(':').Append(abs.Minutes.ToString("D2", CultureInfo.InvariantCulture)).ToString();
    }
}
