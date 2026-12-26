using System.Globalization;
using System.Text;

namespace SmrutiBase;

/// <summary>Why a flag's value was refused (the error a pflag Value's Set returns), without the flag's name.</summary>
internal sealed class GoFlagCauseException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// The Go variable a flag writes to (pflag's <c>*string</c>, <c>*int</c>, <c>*[]string</c>, ...): what <c>flags.string(...)</c>
/// returns, so its holder sees the value change when the command line is parsed. Integers are long or ulong, floats double,
/// a duration a long of nanoseconds, a list a <c>List&lt;object?&gt;</c> and a map a <c>Dictionary&lt;string, object?&gt;</c>.
/// </summary>
/// <param name="kind">The flag type.</param>
/// <param name="shared">Another variable of the same Go type whose value this one reads and writes (a count flag on an int's variable).</param>
internal sealed class GoFlagVar(GoFlagKind kind, GoFlagVar? shared = null)
{
    private object? _value = shared is null ? kind.Zero() : null;

    public GoFlagKind Kind { get; } = kind;

    public object? Value
    {
        get => shared is null ? _value : shared.Value;
        set
        {
            if (shared is not null)
            {
                shared.Value = value;
                return;
            }
            _value = value;
            if (_watched is not null) Fill(_watched, value);
        }
    }

    private List<object?>? _watched;

    /// <summary>The bytes of a bytes flag as a list that follows the variable: what a script holds as the pointer.</summary>
    public List<object?> WatchBytes()
    {
        if (shared is not null) return shared.WatchBytes();
        if (_watched is null) Fill(_watched = [], _value);
        return _watched;
    }

    private static void Fill(List<object?> list, object? value)
    {
        list.Clear();
        foreach (var b in (byte[])value!) list.Add((long)b);
    }

    /// <summary>Gives the variable a new value (Go's <c>*p = value</c>); a list, map or time that is held elsewhere changes in place.</summary>
    public void Assign(object? value)
    {
        switch (Value, value)
        {
            case (List<object?> list, List<object?> items):
                if (ReferenceEquals(list, items)) return;
                list.Clear();
                list.AddRange(items);
                break;
            case (Dictionary<string, object?> map, Dictionary<string, object?> pairs):
                if (ReferenceEquals(map, pairs)) return;
                map.Clear();
                foreach (var (k, v) in pairs) map[k] = v;
                break;
            case (GoTime, GoTime t):
                System.Runtime.CompilerServices.Unsafe.Unbox<GoTime>(Value!) = t;
                break;
            default:
                Value = value;
                break;
        }
    }
}

/// <summary>
/// A pflag value type (spf13/pflag v1.1.0's bool.go, int.go, string_slice.go and the rest): its name, how it reads a
/// command-line text, how it prints, and whether a default shows in the help text.
/// </summary>
internal sealed class GoFlagKind
{
    public required string Name { get; init; }
    /// <summary>A new variable's value.</summary>
    public required Func<object?> Zero { get; init; }
    /// <summary>Reads one item (the whole value of a scalar, one entry of a list or map); throws <see cref="GoFlagCauseException"/>.</summary>
    public required Func<string, object?> Parse { get; init; }
    public required Func<object?, string> Print { get; init; }
    /// <summary>A list's item as getSlice gives it and append reads it.</summary>
    public GoFlagKind? Item { get; init; }
    /// <summary>Splits the text of a list flag into its items.</summary>
    public Func<string, List<string>>? Split { get; init; }
    public bool IsMap { get; init; }
    /// <summary>The defaults the help text leaves out.</summary>
    public string[] ZeroTexts { get; init; } = ["false", "<nil>", "", "0"];

    static string Inv(long v) => v.ToString(CultureInfo.InvariantCulture);

    static GoFlagCauseException Syntax(string function, string text, string reason = "invalid syntax") =>
        new("strconv." + function + ": parsing " + Go.Quote(text) + ": " + reason);

    // strconv.ParseInt(s, 0, bits), with its own error text
    static long ParseInt(string s, int bits)
    {
        if (!GoShape.ParseInteger(s, out var n)) throw Syntax("ParseInt", s);
        var limit = System.Numerics.BigInteger.One << (bits - 1);
        return n < limit && n >= -limit ? (long)n : throw Syntax("ParseInt", s, "value out of range");
    }

    // strconv.ParseUint(s, 0, bits): no sign allowed
    static ulong ParseUint(string s, int bits)
    {
        if (s.Length == 0 || s[0] is '+' or '-' || !GoShape.ParseInteger(s, out var n)) throw Syntax("ParseUint", s);
        return n < System.Numerics.BigInteger.One << bits ? (ulong)n : throw Syntax("ParseUint", s, "value out of range");
    }

    // strconv.Atoi and strconv.ParseInt(s, 10, 64): decimal digits only
    static long ParseDecimal(string s, string function)
    {
        var digits = s.Length > 0 && s[0] is '+' or '-' ? s[1..] : s;
        if (digits.Length == 0 || !digits.All(char.IsAsciiDigit)) throw Syntax(function, s);
        return long.TryParse(s, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n) ? n : throw Syntax(function, s, "value out of range");
    }

    static double ParseFloat(string s, int bits)
    {
        var d = GoCast.ParseFloat(s, out var outOfRange) ?? throw Syntax("ParseFloat", s, outOfRange ? "value out of range" : "invalid syntax");
        if (bits == 64) return d;
        var f = (float)d;
        return float.IsInfinity(f) && !double.IsInfinity(d) ? throw Syntax("ParseFloat", s, "value out of range") : f;
    }

    static bool ParseBool(string s) => GoCast.ParseBool(s) ?? throw Syntax("ParseBool", s);

    static long ParseDuration(string s) => GoDuration.TryParse(s, out var ns, out var error) ? ns : throw new GoFlagCauseException(error!);

    // A scalar's Set hides the reason ("must be an integer")
    static Func<string, object?> Must(Func<string, object?> parse, string text) => s =>
    {
        try { return parse(s); }
        catch (GoFlagCauseException) { throw new GoFlagCauseException(text); }
    };

    static GoFlagKind Scalar(string name, object zero, Func<string, object?> parse, Func<object?, string> print, params string[] zeroTexts) =>
        new() { Name = name, Zero = () => zero, Parse = parse, Print = print, ZeroTexts = zeroTexts };

    static GoFlagKind Integer(string name, int bits) =>
        Scalar(name, 0L, Must(s => ParseInt(s, bits), "must be an integer"), v => Inv((long)v!), "0");

    static GoFlagKind Unsigned(string name, int bits) =>
        Scalar(name, 0UL, Must(s => ParseUint(s, bits), "must be a non-negative integer"), v => ((ulong)v!).ToString(CultureInfo.InvariantCulture), "0");

    public static readonly GoFlagKind
        Bool = Scalar("bool", false, Must(s => ParseBool(s), "must be true or false"), v => (bool)v! ? "true" : "false", "false", ""),
        String = Scalar("string", "", s => s, v => (string)v!, ""),
        Int = Integer("int", 64), Int8 = Integer("int8", 8), Int16 = Integer("int16", 16), Int32 = Integer("int32", 32), Int64 = Integer("int64", 64),
        Uint = Unsigned("uint", 64), Uint8 = Unsigned("uint8", 8), Uint16 = Unsigned("uint16", 16), Uint32 = Unsigned("uint32", 32), Uint64 = Unsigned("uint64", 64),
        Float32 = Scalar("float32", 0d, Must(s => ParseFloat(s, 32), "must be a number"), v => FormatG((double)v!, 32), "0"),
        Float64 = Scalar("float64", 0d, Must(s => ParseFloat(s, 64), "must be a number"), v => FormatG((double)v!, 64), "0"),
        Duration = Scalar("duration", 0L, Must(s => ParseDuration(s), "must be a duration like \"30s\" or \"5m\""), v => GoDuration.String((long)v!), "0", "0s"),
        // "+1" (what -v without a value gives) is handled by GoFlagValue.Set
        Count = Scalar("count", 0L, s => ParseInt(s, 64), v => Inv((long)v!), "0"),
        BytesHex = new()
        {
            Name = "bytesHex", Zero = () => Array.Empty<byte>(), Print = v => Convert.ToHexString((byte[])v!),
            Parse = s => HexBytes(s.Trim()),
        },
        BytesBase64 = new()
        {
            Name = "bytesBase64", Zero = () => Array.Empty<byte>(), Print = v => Convert.ToBase64String((byte[])v!),
            Parse = s =>
            {
                try { return GoBase64.Std.Decode(s.Trim()); }
                catch (Exception e) when (e is not GoFlagCauseException) { throw new GoFlagCauseException(e.Message); }
            },
        };

    // hex.DecodeString: the first byte that isn't a hex digit, then an odd length
    static byte[] HexBytes(string s)
    {
        foreach (var b in Encoding.UTF8.GetBytes(s))
            if (!char.IsAsciiHexDigit((char)b))
                throw new GoFlagCauseException("encoding/hex: invalid byte: U+" + b.ToString("X4", CultureInfo.InvariantCulture)
                    + (b is >= 0x20 and < 0x7F or > 0xA0 and not 0xAD ? " '" + (char)b + "'" : ""));
        return s.Length % 2 == 0 ? Convert.FromHexString(s) : throw new GoFlagCauseException("encoding/hex: odd length hex string");
    }

    // ---- lists ----

    static List<string> Csv(string text)
    {
        var fields = new List<string>();
        return GoFlagSet.ReadCsvRecord(text, fields) is { } error ? throw new GoFlagCauseException(error) : fields;
    }

    static List<string> Commas(string text) => [.. text.Split(',')];

    static GoFlagKind List(string name, GoFlagKind item, Func<string, List<string>> split, Func<List<object?>, string>? join, params string[] zeroTexts) => new()
    {
        Name = name, Zero = () => new List<object?>(), Item = item, Split = split,
        Parse = s => split(s).ConvertAll<object?>(x => item.Parse(x)),
        Print = v => "[" + (join is null ? string.Join(',', ((List<object?>)v!).Select(item.Print)) : join((List<object?>)v!)) + "]",
        ZeroTexts = zeroTexts.Length > 0 ? zeroTexts : ["false", "<nil>", "", "0"],
    };

    // The items of a list read their text with strconv's own errors.
    static GoFlagKind ItemOf(Func<string, object?> parse, Func<object?, string> print) => new() { Name = "", Zero = () => null, Parse = parse, Print = print };

    static GoFlagKind FloatItem(int bits) => ItemOf(s => ParseFloat(s, bits), v => Fixed((double)v!));

    static string JoinCsv(List<object?> items, GoFlagKind item) => WriteCsv(items.Select(item.Print));

    static readonly GoFlagKind s_boolItem = ItemOf(s => ParseBool(s.Trim()), v => (bool)v! ? "true" : "false");

    public static readonly GoFlagKind
        StringSlice = List("stringSlice", String, Csv, l => JoinCsv(l, String), "[]"),
        StringArray = List("stringArray", String, s => [s], l => JoinCsv(l, String), "[]"),
        IntSlice = List("intSlice", ItemOf(s => ParseDecimal(s, "Atoi"), v => Inv((long)v!)), Commas, null, "[]"),
        Int32Slice = List("int32Slice", ItemOf(s => ParseInt(s, 32), v => Inv((long)v!)), Commas, null),
        Int64Slice = List("int64Slice", ItemOf(s => ParseInt(s, 64), v => Inv((long)v!)), Commas, null),
        UintSlice = List("uintSlice", ItemOf(s => ParseUint(s, 64), v => ((ulong)v!).ToString(CultureInfo.InvariantCulture)), Commas, null),
        Float32Slice = List("float32Slice", FloatItem(32), Commas, null),
        Float64Slice = List("float64Slice", FloatItem(64), Commas, null),
        BoolSlice = List("boolSlice", s_boolItem, s => Csv(s.Replace("\"", "").Replace("'", "").Replace("`", "")), l => JoinCsv(l, s_boolItem)),
        DurationSlice = List("durationSlice", ItemOf(s => ParseDuration(s), v => GoDuration.String((long)v!)), Commas, null);

    // ---- maps ----

    static GoFlagKind Map(string name, GoFlagKind item, Func<string, List<string>> split, bool csv) => new()
    {
        Name = name, Zero = () => new Dictionary<string, object?>(StringComparer.Ordinal), Item = item, IsMap = true, Split = split,
        Parse = s =>
        {
            var map = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var pair in split(s))
            {
                var at = pair.IndexOf('=');
                if (at < 0) throw new GoFlagCauseException(pair + " must be formatted as key=value");
                map[pair[..at]] = item.Parse(pair[(at + 1)..]);
            }
            return map;
        },
        // Go prints an int map in its random map order; sorted here
        Print = v =>
        {
            var pairs = ((Dictionary<string, object?>)v!).OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => p.Key + "=" + item.Print(p.Value));
            return "[" + (csv ? WriteCsv(pairs) : string.Join(',', pairs)) + "]";
        },
    };

    // stringToString: one pair as it is without its quotes, more of them as one CSV record
    static List<string> StringPairs(string val)
    {
        switch (val.Count(c => c == '='))
        {
            case 0: throw new GoFlagCauseException(val + " must be formatted as key=value");
            case 1: return [val.Trim('"')];
        }
        var fields = new List<string>();
        if (GoFlagSet.ReadCsvRecord(val, fields, out var rest) is { } error) throw new GoFlagCauseException(error);
        return rest ? throw new GoFlagCauseException("must be a single CSV record; quote fields containing newlines") : fields;
    }

    public static readonly GoFlagKind
        StringToString = Map("stringToString", String, StringPairs, csv: true),
        StringToInt = Map("stringToInt", ItemOf(s => ParseDecimal(s, "Atoi"), v => Inv((long)v!)), Commas, csv: false),
        StringToInt64 = Map("stringToInt64", ItemOf(s => ParseDecimal(s, "ParseInt"), v => Inv((long)v!)), Commas, csv: false);

    // time, func and boolfunc carry data of their own: see GoFlagValue
    public static readonly GoFlagKind
        Time = new() { Name = "time", Zero = () => new GoTime(GoInstant.Zero, 0, "UTC", null), Parse = s => s, Print = v => v is GoTime { IsZero: false } t ? t.Format("2006-01-02T15:04:05.999999999Z07:00") : "" },
        Func = new() { Name = "func", Zero = () => null, Parse = s => s, Print = _ => "" },
        BoolFunc = new() { Name = "boolfunc", Zero = () => null, Parse = s => s, Print = _ => "", ZeroTexts = ["false", ""] };

    /// <summary>Every kind whose flags are defined as (name, value, usage), by pflag's method name.</summary>
    public static readonly (string Method, GoFlagKind Kind)[] All =
    [
        ("bool", Bool), ("string", String), ("int", Int), ("int8", Int8), ("int16", Int16), ("int32", Int32), ("int64", Int64),
        ("uint", Uint), ("uint8", Uint8), ("uint16", Uint16), ("uint32", Uint32), ("uint64", Uint64), ("float32", Float32), ("float64", Float64),
        ("duration", Duration), ("bytesHex", BytesHex), ("bytesBase64", BytesBase64), ("stringSlice", StringSlice), ("stringArray", StringArray),
        ("intSlice", IntSlice), ("int32Slice", Int32Slice), ("int64Slice", Int64Slice), ("uintSlice", UintSlice), ("float32Slice", Float32Slice),
        ("float64Slice", Float64Slice), ("boolSlice", BoolSlice), ("durationSlice", DurationSlice), ("stringToString", StringToString),
        ("stringToInt", StringToInt), ("stringToInt64", StringToInt64),
    ];

    /// <summary>
    /// What pflag's getters return: the value read again from its text (so a float list has the six decimals it prints);
    /// a string map is the flag's own.
    /// </summary>
    public object? Read(object? value)
    {
        if ((this == StringSlice || this == StringArray) && value is List<object?> { Count: 1 } one && one[0] is "") return new List<object?>(); // "[]" either way
        if (this == Float32Slice || this == Float64Slice) return ((List<object?>)value!).ConvertAll(x => Item!.Parse(Item.Print(x)));
        return value switch
        {
            List<object?> list => list.ToList(),
            Dictionary<string, object?> map when this != StringToString => new Dictionary<string, object?>(map, StringComparer.Ordinal),
            _ => value,
        };
    }

    // ---- text ----

    /// <summary>strconv.FormatFloat(v, 'g', -1, bits).</summary>
    internal static string FormatG(double v, int bits)
    {
        if (double.IsNaN(v)) return "NaN";
        if (double.IsInfinity(v)) return v > 0 ? "+Inf" : "-Inf";
        if (v == 0) return double.IsNegative(v) ? "-0" : "0";
        // the shortest digits that read back as the same number, and the decimal point's place
        var text = bits == 32 ? ((float)Math.Abs(v)).ToString("R", CultureInfo.InvariantCulture) : Math.Abs(v).ToString("R", CultureInfo.InvariantCulture);
        var e = text.IndexOf('E');
        var exp = e < 0 ? 0 : int.Parse(text.AsSpan(e + 1), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
        var mantissa = e < 0 ? text : text[..e];
        var dot = mantissa.IndexOf('.');
        var digits = mantissa.Replace(".", "");
        var point = (dot < 0 ? mantissa.Length : dot) + exp;
        var leading = digits.Length - digits.TrimStart('0').Length;
        digits = digits[leading..].TrimEnd('0');
        point -= leading;
        var sign = v < 0 ? "-" : "";
        var x = point - 1;
        // the shortest form takes an exponent below 1e-4 and from 1e6 on
        if (x is < -4 or >= 6)
            return sign + digits[..1] + (digits.Length > 1 ? "." + digits[1..] : "") + "e" + (x < 0 ? "-" : "+") + Math.Abs(x).ToString("00", CultureInfo.InvariantCulture);
        if (point <= 0) return sign + "0." + new string('0', -point) + digits;
        return point >= digits.Length ? sign + digits + new string('0', point - digits.Length) : sign + digits[..point] + "." + digits[point..];
    }

    // fmt's %f
    static string Fixed(double v) => double.IsFinite(v) ? v.ToString("F6", CultureInfo.InvariantCulture) : double.IsNaN(v) ? "NaN" : v > 0 ? "+Inf" : "-Inf";

    /// <summary>encoding/csv's Writer for one record, without its line end.</summary>
    internal static string WriteCsv(IEnumerable<string> fields)
    {
        var sb = new StringBuilder();
        var first = true;
        foreach (var field in fields)
        {
            if (!first) sb.Append(',');
            first = false;
            var quote = field.Length > 0 && (field == "\\." || field.AsSpan().IndexOfAny("\n\r\",") >= 0 || char.IsWhiteSpace(field[0]));
            if (quote) sb.Append('"').Append(field.Replace("\"", "\"\"")).Append('"');
            else sb.Append(field);
        }
        return sb.ToString();
    }
}

/// <summary>A flag's value (pflag's Value interface): a variable of some kind and how the command line changes it.</summary>
internal sealed class GoFlagValue(GoFlagVar variable)
{
    // a list or map flag's first use replaces the default, later ones add to it
    private bool _changed;

    public GoFlagVar Var { get; } = variable;
    public GoFlagKind Kind => Var.Kind;
    public string Type => Kind.Name;

    /// <summary>The layouts a time flag reads.</summary>
    public string[] Formats { get; init; } = [];
    /// <summary>The list or map is Go's nil: a string list's getSlice and a string map's getter say so (null).</summary>
    public bool IsNil { get => field && (Kind == GoFlagKind.StringSlice || Kind == GoFlagKind.StringToString); set; }
    /// <summary>What a func flag calls with the text.</summary>
    public Action<string>? Call { get; init; }

    /// <summary>pflag's isNoOptBoolValue: the flag needs no value.</summary>
    public bool IsBool => Kind == GoFlagKind.Bool || Kind == GoFlagKind.BoolFunc;

    /// <summary>pflag's SliceValue: the value has append, replace and getSlice.</summary>
    public bool IsList => Var.Value is List<object?>;

    public override string ToString() => Kind.Print(Var.Value);

    /// <summary>Value.Set: a text from the command line. Throws <see cref="GoFlagCauseException"/>.</summary>
    public void Set(string s)
    {
        if (Kind == GoFlagKind.Func || Kind == GoFlagKind.BoolFunc)
        {
            Call!(s);
            return;
        }
        if (Kind == GoFlagKind.Time)
        {
            SetTime(s.Trim());
            return;
        }
        if (Kind == GoFlagKind.Count && s == "+1")
        {
            Var.Value = unchecked((long)Var.Value! + 1);
            return;
        }
        var value = Kind.Parse(s);
        IsNil = false;
        switch (value)
        {
            // the containers keep their identity: a script may hold them
            case List<object?> items:
                var list = (List<object?>)Var.Value!;
                if (!_changed) list.Clear();
                list.AddRange(items);
                break;
            case Dictionary<string, object?> pairs:
                var map = (Dictionary<string, object?>)Var.Value!;
                if (!_changed) map.Clear();
                foreach (var (k, v) in pairs) map[k] = v;
                break;
            default:
                Var.Value = value;
                break;
        }
        _changed = true;
    }

    private void SetTime(string s)
    {
        foreach (var format in Formats)
            if (GoTime.TryParse(format, s, out var t))
            {
                Var.Assign(t);
                return;
            }
        throw new GoFlagCauseException($"invalid time format `{s}` must be one of: {string.Join(", ", Formats.Select(f => "`" + f + "`"))}");
    }

    public void Append(string s)
    {
        ((List<object?>)Var.Value!).Add(Kind.Item!.Parse(s));
        IsNil = false;
    }

    /// <summary>SliceValue.Replace; null is Go's nil slice.</summary>
    public void Replace(IEnumerable<string>? items)
    {
        var parsed = (items ?? []).Select(Kind.Item!.Parse).ToList();
        IsNil = items is null;
        var list = (List<object?>)Var.Value!;
        list.Clear();
        list.AddRange(parsed);
    }

    public List<string> GetSlice() => ((List<object?>)Var.Value!).ConvertAll(x => Kind.Item!.Print(x));
}
