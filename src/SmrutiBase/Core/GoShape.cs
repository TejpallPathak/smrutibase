using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SmrutiBase;

/// <summary>
/// A Go type that PocketBase decodes a request body into (BindBody: Go's encoding/json v2 with case-insensitive
/// names), so a value of the wrong type is refused where PocketBase refuses it, with Go's error text and JSON pointer:
/// <c>json: cannot unmarshal JSON number into Go string within "/name"</c>. <see cref="Name"/> is the type as Go prints
/// it in that text (<c>string</c>, <c>[]string</c>, <c>core.MetaConfig</c>, <c>apis.authWithPasswordForm</c>).
/// </summary>
internal sealed partial class GoShape
{
    private enum Kinds { String, Bool, Int, Float, Any, Map, Slice, Struct, Custom }

    private readonly Kinds _kind;
    private readonly GoShape? _element;
    private readonly (string Name, GoShape Type)[] _fields = [];
    private readonly Func<JsonElement, string?>? _custom;

    private GoShape(Kinds kind, string name, GoShape? element = null, (string, GoShape)[]? fields = null, Func<JsonElement, string?>? custom = null)
    {
        _kind = kind;
        Name = name;
        _element = element;
        if (fields is not null) _fields = fields;
        _custom = custom;
    }

    /// <summary>A struct's member.</summary>
    public GoShape this[string field] => Array.Find(_fields, f => f.Name == field).Type ?? throw new ArgumentException(Name + " has no " + field, nameof(field));

    /// <summary>A list's element.</summary>
    public GoShape? Element => _element;

    /// <summary>The type's name in Go's error texts.</summary>
    public string Name { get; }

    public static readonly GoShape String = new(Kinds.String, "string");
    public static readonly GoShape Bool = new(Kinds.Bool, "bool");
    public static readonly GoShape Int = new(Kinds.Int, "int");
    public static readonly GoShape Int64 = new(Kinds.Int, "int64");
    public static readonly GoShape Float64 = new(Kinds.Float, "float64");
    /// <summary>any: numbers decode to float64 (one outside its range is an error), objects and arrays as such.</summary>
    public static readonly GoShape Any = new(Kinds.Any, "interface {}");
    /// <summary>map[string]any, as PocketBase binds a body into a map.</summary>
    public static readonly GoShape MapAny = Map(Any);

    public static GoShape Struct(string name, params (string Name, GoShape Type)[] fields) => new(Kinds.Struct, name, fields: fields);
    public static GoShape Slice(GoShape element, string? name = null) => new(Kinds.Slice, name ?? "[]" + element.Name, element);
    public static GoShape Map(GoShape element, string? name = null) => new(Kinds.Map, name ?? "map[string]" + element.Name, element);

    /// <summary>
    /// A type with its own UnmarshalJSON: <paramref name="unmarshal"/> returns its error for a value, which Go wraps as
    /// <c>json: cannot unmarshal JSON object into Go {name} within "/fields/0": {error}</c>. An empty text is a value of
    /// the wrong kind, which has no error of its own.
    /// </summary>
    public static GoShape Custom(string name, Func<JsonElement, string?> unmarshal) => new(Kinds.Custom, name, custom: unmarshal);

    /// <summary>
    /// The first value in <paramref name="json"/>, in document order, that Go can't decode into this type: Go's error
    /// text, or null. Struct members match their fields as BindBody matches a JSON body (case, '_' and '-' ignored), or
    /// only exactly with <paramref name="exactNames"/> (json v2's default, as for @jsonPayload and in a type's own
    /// UnmarshalJSON); a member that matches no field is ignored. <paramref name="offset"/> is where the value starts in
    /// its text, which an error at the root names.
    /// </summary>
    public string? Check(JsonElement json, bool exactNames = false, int offset = 0)
    {
        var error = Check(json, "", exactNames, 0);
        return error is not null && offset > 0 && error == Mismatch(json, "") ? error + " after offset " + offset.ToString(CultureInfo.InvariantCulture) : error;
    }

    /// <summary>
    /// Go's error for a text its JSON decoder refuses: a value before the mistake that can't be decoded into this type
    /// comes first, as Go decodes while it reads; otherwise the mistake.
    /// </summary>
    internal string FirstError(GoJsonText.Broken broken, bool exactNames)
    {
        if (broken.Prefix is null) return broken.Error;
        using var doc = Json.Parse(broken.Prefix);
        return Check(doc.RootElement, "", exactNames, broken.Open)
            ?? (WholeDepth(doc.RootElement, broken.Open, exactNames) is { } depth ? broken.ErrorFrom(depth) : broken.Error);
    }

    // How deep the value lies that the mistake is in and that its type's own UnmarshalJSON gets whole; null when none does.
    private int? WholeDepth(JsonElement value, int open, bool exact)
    {
        var shape = this;
        for (var depth = 0; depth < open; depth++)
        {
            switch (shape._kind)
            {
                case Kinds.Custom:
                    return depth;
                case Kinds.Slice when value.ValueKind == JsonValueKind.Array && value.GetArrayLength() is var n and > 0:
                    (shape, value) = (shape._element!, value[n - 1]);
                    break;
                case Kinds.Map or Kinds.Struct when value.ValueKind == JsonValueKind.Object && value.GetPropertyCount() > 0:
                    var last = value.EnumerateObject().Last();
                    if (shape._kind == Kinds.Map) shape = shape._element!;
                    else if (shape.FieldIndex(last.Name, exact) is var f and >= 0) shape = shape._fields[f].Type;
                    else return null;
                    value = last.Value;
                    break;
                default:
                    return null;
            }
        }
        return null;
    }

    /// <summary>As <see cref="Check(JsonElement, bool, int)"/> for a value found at <paramref name="pointer"/> (its errors name that place).</summary>
    /// <param name="json">The value.</param>
    /// <param name="pointer">Its place.</param>
    /// <param name="exactNames">Whether names match only exactly.</param>
    /// <param name="open">How many containers, from it down each last value, end before the text does.</param>
    internal string? CheckAt(JsonElement json, string pointer, bool exactNames, int open = 0) => Check(json, pointer, exactNames, open);

    private string? Check(JsonElement e, string pointer, bool exact, int open)
    {
        if (e.ValueKind == JsonValueKind.Null && _kind != Kinds.Custom) return null; // the zero value; an UnmarshalJSON gets the null itself
        // Go reads a value whole before it looks at its kind, but for the types it decodes token by token
        if (open > 0 && _kind is not (Kinds.Any or Kinds.Map or Kinds.Slice or Kinds.Struct)) return null;
        switch (_kind)
        {
            case Kinds.String:
                return e.ValueKind == JsonValueKind.String ? null : Mismatch(e, pointer);
            case Kinds.Bool:
                return e.ValueKind is JsonValueKind.True or JsonValueKind.False ? null : Mismatch(e, pointer);
            case Kinds.Int:
                if (e.ValueKind != JsonValueKind.Number) return Mismatch(e, pointer);
                var raw = e.GetRawText();
                if (!IntegerLiteral().IsMatch(raw)) return Mismatch(e, pointer, raw, "invalid syntax");
                return long.TryParse(raw, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _) ? null : Mismatch(e, pointer, raw, "value out of range");
            case Kinds.Float:
                if (e.ValueKind != JsonValueKind.Number) return Mismatch(e, pointer);
                return e.TryGetDouble(out var d) && double.IsFinite(d) ? null : Mismatch(e, pointer, e.GetRawText(), "value out of range");
            case Kinds.Any:
                return NumberError(e, pointer);
            case Kinds.Map:
            {
                if (e.ValueKind != JsonValueKind.Object) return Mismatch(e, pointer);
                if (_element!._kind == Kinds.Any) return NumberError(e, pointer);
                var left = open > 1 ? e.GetPropertyCount() : 0;
                foreach (var p in e.EnumerateObject())
                    if (_element.Check(p.Value, pointer + "/" + Escape(p.Name), exact, --left == 0 ? open - 1 : 0) is { } error) return error;
                return null;
            }
            case Kinds.Slice:
            {
                if (e.ValueKind != JsonValueKind.Array) return Mismatch(e, pointer);
                if (_element!._kind == Kinds.Any) return NumberError(e, pointer);
                int i = 0, left = open > 1 ? e.GetArrayLength() : 0;
                foreach (var item in e.EnumerateArray())
                    if (_element.Check(item, pointer + "/" + (i++).ToString(CultureInfo.InvariantCulture), exact, --left == 0 ? open - 1 : 0) is { } error) return error;
                return null;
            }
            case Kinds.Custom:
                return _custom!(e) is { } inner ? Mismatch(e, pointer) + (inner.Length > 0 ? ": " + inner : "") : null;
            default:
                if (e.ValueKind != JsonValueKind.Object) return Mismatch(e, pointer);
                var taken = new bool[_fields.Length];
                var members = open > 1 ? e.GetPropertyCount() : 0;
                foreach (var p in e.EnumerateObject())
                {
                    members--;
                    var f = FieldIndex(p.Name, exact);
                    if (f < 0) continue; // unknown names are ignored
                    if (taken[f]) return $"jsontext: duplicate object member name {Payload.GoQuote(p.Name)}{GoJsonText.Within(pointer)}";
                    taken[f] = true;
                    if (_fields[f].Type.Check(p.Value, pointer + "/" + Escape(p.Name), exact, members == 0 ? open - 1 : 0) is { } error) return error;
                }
                return null;
        }
    }

    // Go's any: only a number outside float64's range is an error. Read token by token, so any depth is fine, and the
    // pointer is worked out only for an error.
    private static string? NumberError(JsonElement e, string pointer)
    {
        if (e.ValueKind is not (JsonValueKind.Number or JsonValueKind.Object or JsonValueKind.Array)) return null;
        var raw = JsonMarshal.GetRawUtf8Value(e);
        var r = new Utf8JsonReader(raw, new JsonReaderOptions { MaxDepth = Json.MaxDepth });
        while (r.Read())
        {
            // without an exponent it takes 309 digits to pass the range
            if (r.TokenType != JsonTokenType.Number || (r.ValueSpan.Length < 309 && r.ValueSpan.IndexOfAny((byte)'e', (byte)'E') < 0)) continue;
            if (r.TryGetDouble(out var d) && double.IsFinite(d)) continue;
            return $"json: cannot unmarshal JSON number {(r.ValueSpan.Length < 100 ? Encoding.ASCII.GetString(r.ValueSpan) + " " : "")}into Go float64"
                + GoJsonText.Within(pointer + PointerTo(raw, r.TokenStartIndex)) + ": value out of range";
        }
        return null;
    }

    // The JSON pointer of the value that starts at an index of a valid text.
    private static string PointerTo(ReadOnlySpan<byte> json, long start)
    {
        var path = new List<(string? Name, int Index)>();
        var r = new Utf8JsonReader(json, new JsonReaderOptions { MaxDepth = Json.MaxDepth });
        while (r.Read())
        {
            if (r.TokenType is JsonTokenType.EndArray or JsonTokenType.EndObject)
            {
                path.RemoveAt(path.Count - 1);
                continue;
            }
            if (r.TokenType == JsonTokenType.PropertyName)
            {
                path[^1] = (r.GetString(), 0);
                continue;
            }
            if (path.Count > 0 && path[^1].Name is null) path[^1] = (null, path[^1].Index + 1); // an array's next element
            if (r.TokenStartIndex == start) break;
            if (r.TokenType == JsonTokenType.StartArray) path.Add((null, -1));
            else if (r.TokenType == JsonTokenType.StartObject) path.Add(("", 0));
        }
        return string.Concat(path.Select(p => "/" + (p.Name is null ? p.Index.ToString(CultureInfo.InvariantCulture) : Escape(p.Name))));
    }

    // Go json v2 with MatchCaseInsensitiveNames: an exact name first, then a name that folds the same (case and '_'
    // and '-' ignored). Without it (exact), only the exact name.
    private int FieldIndex(string name, bool exact)
    {
        for (var i = 0; i < _fields.Length; i++)
            if (_fields[i].Name == name) return i;
        if (exact) return -1;
        var folded = Payload.Fold(name);
        for (var i = 0; i < _fields.Length; i++)
            if (Payload.Fold(_fields[i].Name) == folded) return i;
        return -1;
    }

    /// <summary>
    /// The plain values of a form body for this struct (router.UnmarshalRequestData), written as the JSON object that
    /// sets the same members. <paramref name="values"/> gives what was sent under a name. A nested struct's members are
    /// named after its own field only ("s3.bucket", also within "backups"), as in PocketBase. A list takes every value
    /// sent under its name; a list of structs can't be sent this way. A value that isn't of its member's type throws
    /// <see cref="BodyLoadException"/> with Go's text.
    /// </summary>
    internal void WriteForm(Utf8JsonWriter w, Func<string, IReadOnlyList<string>?> values, string prefix = "")
    {
        w.WriteStartObject();
        foreach (var (field, type) in _fields)
        {
            if (type._kind == Kinds.Struct)
            {
                if (!type._fields.Any(f => f.Type._kind == Kinds.Struct || values(field + "." + f.Name) is not null)) continue;
                w.WritePropertyName(field);
                type.WriteForm(w, values, field);
                continue;
            }
            var scalar = type._kind == Kinds.Slice ? type._element! : type;
            if (scalar._kind is not (Kinds.String or Kinds.Bool or Kinds.Int or Kinds.Float)) continue;
            if (values(prefix.Length > 0 ? prefix + "." + field : field) is not { Count: > 0 } sent) continue;
            w.WritePropertyName(field);
            if (type._kind != Kinds.Slice)
            {
                scalar.WriteFormValue(w, sent[0]);
                continue;
            }
            w.WriteStartArray();
            foreach (var value in sent) scalar.WriteFormValue(w, value);
            w.WriteEndArray();
        }
        w.WriteEndObject();
    }

    /// <summary>
    /// The value with only the members whose names are exactly the struct's, for code that matches names loosely
    /// (json v2's default options, as for @jsonPayload).
    /// </summary>
    internal void WriteExact(Utf8JsonWriter w, JsonElement e)
    {
        switch (_kind)
        {
            case Kinds.Struct when e.ValueKind == JsonValueKind.Object:
                w.WriteStartObject();
                foreach (var p in e.EnumerateObject())
                {
                    var f = FieldIndex(p.Name, exact: true);
                    if (f < 0) continue;
                    w.WritePropertyName(p.Name);
                    _fields[f].Type.WriteExact(w, p.Value);
                }
                w.WriteEndObject();
                return;
            case Kinds.Slice when e.ValueKind == JsonValueKind.Array && _element!._kind == Kinds.Struct:
                w.WriteStartArray();
                foreach (var item in e.EnumerateArray()) _element.WriteExact(w, item);
                w.WriteEndArray();
                return;
            default:
                e.WriteTo(w);
                return;
        }
    }

    // router.setRegularReflectedValue: an empty value is the zero value.
    private void WriteFormValue(Utf8JsonWriter w, string value)
    {
        switch (_kind)
        {
            case Kinds.String:
                w.WriteStringValue(value);
                return;
            case Kinds.Bool:
                w.WriteBooleanValue(value.Length > 0 && (GoCast.ParseBool(value) ?? throw new BodyLoadException($"strconv.ParseBool: parsing {Payload.GoQuote(value)}: invalid syntax")));
                return;
            case Kinds.Int:
                if (ParseFormInt(value, out var n) is { } error) throw new BodyLoadException(error);
                w.WriteNumberValue(n);
                return;
            default:
                if (value.Length == 0) w.WriteNumberValue(0);
                else if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && double.IsFinite(d)) w.WriteNumberValue(d);
                else throw new BodyLoadException($"strconv.ParseFloat: parsing {Payload.GoQuote(value)}: invalid syntax");
                return;
        }
    }

    /// <summary>The struct's field names, for <see cref="Payload.Struct(string, IReadOnlyCollection{string}?)"/>.</summary>
    public IReadOnlyCollection<string> FieldNames => _fieldNames ??= [.. _fields.Select(f => f.Name)];
    private string[]? _fieldNames;

    /// <summary>The struct's fields.</summary>
    public IReadOnlyList<(string Name, GoShape Type)> Fields => _fields;

    /// <summary>An int or int64 (a form value for it is read with strconv.ParseInt).</summary>
    public bool IsInt => _kind == Kinds.Int;

    private string Mismatch(JsonElement e, string pointer, string? literal = null, string? reason = null) =>
        $"json: cannot unmarshal JSON {KindName(e.ValueKind)}{(literal is not { Length: < 100 } ? "" : " " + literal)} into Go {GoJsonText.TypeName(Name)}{GoJsonText.Within(pointer)}{(reason is null ? "" : ": " + reason)}";

    // RFC 6901: '~' and '/' in a member name.
    internal static string Escape(string name) => name.Replace("~", "~0").Replace("/", "~1");

    internal static string KindName(JsonValueKind kind) => kind switch
    {
        JsonValueKind.True or JsonValueKind.False => "boolean",
        _ => kind.ToString().ToLowerInvariant(),
    };

    [GeneratedRegex(@"^-?(0|[1-9][0-9]*)\z")]
    private static partial Regex IntegerLiteral();

    /// <summary>
    /// Go's strconv.ParseInt(value, 0, 64), as PocketBase binds a form value into an int field: an empty value is 0,
    /// a 0x/0o/0b or leading-0 prefix picks the base, '_' may separate digits. Returns Go's error text, or null.
    /// </summary>
    public static string? ParseFormInt(string value, out long result)
    {
        result = 0;
        if (value.Length == 0) return null; // setRegularReflectedValue reads "" as "0"
        if (!ParseInteger(value, out var n)) return $"strconv.ParseInt: parsing {Payload.GoQuote(value)}: invalid syntax";
        if (n > long.MaxValue || n < long.MinValue) return $"strconv.ParseInt: parsing {Payload.GoQuote(value)}: value out of range";
        result = (long)n;
        return null;
    }

    /// <summary>The number strconv.ParseInt(value, 0, ...) reads, before its range check; false for a syntax error.</summary>
    internal static bool ParseInteger(string value, out System.Numerics.BigInteger n)
    {
        n = 0;
        var s = value;
        var negative = false;
        if (s.Length > 0 && s[0] is '+' or '-') { negative = s[0] == '-'; s = s[1..]; }
        if (s.Length == 0) return false;
        // ParseUint with base 0: the prefix picks the base; underscores are read here and checked by underscoreOK.
        var bas = 10;
        if (s[0] == '0')
        {
            if (s.Length >= 3 && char.ToLowerInvariant(s[1]) is 'b' or 'o' or 'x')
            {
                bas = char.ToLowerInvariant(s[1]) switch { 'b' => 2, 'o' => 8, _ => 16 };
                s = s[2..];
            }
            else { bas = 8; s = s[1..]; }
        }
        var underscores = false;
        foreach (var ch in s)
        {
            if (ch == '_') { underscores = true; continue; }
            var digit = ch switch
            {
                >= '0' and <= '9' => ch - '0',
                >= 'a' and <= 'z' => ch - 'a' + 10,
                >= 'A' and <= 'Z' => ch - 'A' + 10,
                _ => 99,
            };
            if (digit >= bas) return false;
            n = n * bas + digit;
        }
        if (underscores && !UnderscoreOk(value)) return false;
        if (negative) n = -n;
        return true;
    }

    // Go's strconv.underscoreOK: underscores only between digits, or between a base prefix and a digit.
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
            var c = s[i];
            if (c is >= '0' and <= '9' || hex && char.ToLowerInvariant(c) is >= 'a' and <= 'f') { saw = '0'; continue; }
            if (c == '_')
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
}
