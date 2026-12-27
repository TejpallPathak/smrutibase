using System.Globalization;
using System.Numerics;
using System.Text;

namespace SmrutiBase.Jsvm.Template;

/// <summary>reflect.Kind.</summary>
internal enum GoKind
{
    Invalid, Bool, Int, Int8, Int16, Int32, Int64, Uint, Uint8, Uint16, Uint32, Uint64, Uintptr, Float32, Float64,
    Complex64, Complex128, Array, Chan, Func, Interface, Map, Pointer, Slice, String, Struct, UnsafePointer,
}

/// <summary>
/// The part of a Go type (reflect.Type) that text/template, html/template and fmt look at: its name as
/// <c>Type.String()</c> writes it, its kind, the element, key and function types, and whether it implements error or
/// fmt.Stringer. A script's values reach a template as goja exports them, so only these types occur.
/// </summary>
internal sealed class GoTType
{
    public string Name { get; }
    public GoKind Kind { get; }
    public GoTType? Elem { get; init; }
    public GoTType? Key { get; init; }
    public GoTType[] In { get; init; } = [];
    public GoTType[] Out { get; init; } = [];
    public bool Variadic { get; init; }
    public bool IsError { get; init; }
    public bool IsStringer { get; init; }
    /// <summary>The String() of a named number type (time.Month, time.Duration, ...), which fmt prints.</summary>
    public Func<GoValue, string>? StringOf { get; init; }
    /// <summary>Whether the type has a MarshalJSON method (PocketBase's JSON types), which a script context uses instead of String().</summary>
    public bool IsJson { get; init; }
    /// <summary>An interface type's method count: 0 is the empty interface.</summary>
    public int NumMethod { get; init; }

    public GoTType(string name, GoKind kind)
    {
        Name = name;
        Kind = kind;
    }

    public override string ToString() => Name;

    public static readonly GoTType Bool = new("bool", GoKind.Bool);
    public static readonly GoTType Int = new("int", GoKind.Int);
    public static readonly GoTType Int64 = new("int64", GoKind.Int64);
    public static readonly GoTType Uint8 = new("uint8", GoKind.Uint8);
    public static readonly GoTType Int32 = new("int32", GoKind.Int32);
    public static readonly GoTType Float64 = new("float64", GoKind.Float64);
    public static readonly GoTType Complex128 = new("complex128", GoKind.Complex128);
    public static readonly GoTType String = new("string", GoKind.String);
    public static readonly GoTType EmptyInterface = new("interface {}", GoKind.Interface);
    public static readonly GoTType Error = new("error", GoKind.Interface) { NumMethod = 1, IsError = true };
    public static readonly GoTType MapStringAny = new("map[string]interface {}", GoKind.Map) { Key = String, Elem = EmptyInterface };
    public static readonly GoTType SliceAny = new("[]interface {}", GoKind.Slice) { Elem = EmptyInterface };
    public static readonly GoTType Bytes = new("[]uint8", GoKind.Slice) { Elem = Uint8 };
    /// <summary>reflect.Value, which the builtins take to get their arguments unconverted.</summary>
    public static readonly GoTType ReflectValue = new("reflect.Value", GoKind.Struct);
    public static readonly GoTType Time = new("time.Time", GoKind.Struct) { IsStringer = true };
    public static readonly GoTType GojaFunctionCall = new("goja.FunctionCall", GoKind.Struct);
    public static readonly GoTType GojaValue = new("goja.Value", GoKind.Interface) { NumMethod = 12 };
    /// <summary>goja's export of a JavaScript function: a Go func no template can call with a value it has.</summary>
    public static readonly GoTType JsFunc = new("func(goja.FunctionCall) goja.Value", GoKind.Func) { In = [GojaFunctionCall], Out = [GojaValue] };

    // PocketBase's JSON types: a json field, and the JSON columns of a query's row. Each prints as its JSON.
    public static readonly GoTType JsonRaw = new("types.JSONRaw", GoKind.Slice) { Elem = Uint8, IsStringer = true, IsJson = true, StringOf = v => Encoding.UTF8.GetString((byte[])v.Data!) };
    public static readonly GoTType JsonMap = new("types.JSONMap[interface {}]", GoKind.Map)
        { Key = String, Elem = EmptyInterface, IsStringer = true, IsJson = true, StringOf = v => v.Data is ExportedMap m ? GoJsonWriter.TryMarshal(m.Raw) ?? "{}" : "{}" };
    public static readonly GoTType JsonArray = new("types.JSONArray[interface {}]", GoKind.Slice)
        { Elem = EmptyInterface, IsStringer = true, IsJson = true, StringOf = v => v.Data is ExportedSlice l ? GoJsonWriter.TryMarshal(l.Raw) ?? "[]" : "[]" };

    // html/template's content types (content.go)
    public static readonly GoTType Css = new("template.CSS", GoKind.String);
    public static readonly GoTType Html = new("template.HTML", GoKind.String);
    public static readonly GoTType HtmlAttr = new("template.HTMLAttr", GoKind.String);
    public static readonly GoTType JS = new("template.JS", GoKind.String);
    public static readonly GoTType JSStr = new("template.JSStr", GoKind.String);
    public static readonly GoTType Url = new("template.URL", GoKind.String);
    public static readonly GoTType Srcset = new("template.Srcset", GoKind.String);

    /// <summary>A func type, as reflect.FuncOf names it.</summary>
    public static GoTType Func(GoTType[] @in, GoTType[] @out, bool variadic)
    {
        var sb = new StringBuilder("func(");
        for (var i = 0; i < @in.Length; i++)
        {
            if (i > 0) sb.Append(", ");
            if (variadic && i == @in.Length - 1) sb.Append("...").Append(@in[i].Elem!.Name);
            else sb.Append(@in[i].Name);
        }
        sb.Append(')');
        if (@out.Length == 1) sb.Append(' ').Append(@out[0].Name);
        else if (@out.Length > 1) sb.Append(" (").AppendJoin(", ", @out.Select(t => t.Name)).Append(')');
        return new GoTType(sb.ToString(), GoKind.Func) { In = @in, Out = @out, Variadic = variadic };
    }

    public static GoTType SliceOf(GoTType elem) => elem == EmptyInterface ? SliceAny : elem == Uint8 ? Bytes : new("[]" + elem.Name, GoKind.Slice) { Elem = elem };

    /// <summary>Type.AssignableTo for the types that occur here: the same type, or an interface the value implements.</summary>
    public bool AssignableTo(GoTType t)
    {
        if (ReferenceEquals(this, t)) return true;
        if (t.Kind != GoKind.Interface) return false;
        if (t.NumMethod == 0) return true;
        if (t == Error) return IsError;
        return false;
    }

    /// <summary>Type.Comparable.</summary>
    public bool Comparable => Kind is not (GoKind.Map or GoKind.Slice or GoKind.Func);

    public bool IsInt => Kind is GoKind.Int or GoKind.Int8 or GoKind.Int16 or GoKind.Int32 or GoKind.Int64;
    public bool IsUint => Kind is GoKind.Uint or GoKind.Uint8 or GoKind.Uint16 or GoKind.Uint32 or GoKind.Uint64 or GoKind.Uintptr;
}

/// <summary>
/// A callable Go func value: builtins, html/template's escapers, PocketBase's <c>raw</c>, a host object's method.
/// The implementation gets the arguments already checked against <see cref="Type"/> and throws
/// <see cref="GoCallError"/> for a func's error result.
/// </summary>
internal sealed class GoFunc(GoTType type, Func<GoValue[], GoValue>? call)
{
    public GoTType Type { get; } = type;
    /// <summary>Null for a func that can't be called with anything a template has (a script's function).</summary>
    public Func<GoValue[], GoValue>? Call { get; } = call;
}

/// <summary>The error a called func returned (its second result).</summary>
internal sealed class GoCallError(string message) : Exception(message);

/// <summary>
/// A host value (a record, a collection, a Go struct object) as a template sees it: its Go type and, by Go name, its
/// methods and fields. <see cref="GoHost"/> supplies them from the binding that made the template's data.
/// </summary>
internal interface IGoHostResolver
{
    /// <summary>The value's Go type, approximated where the binding doesn't know it.</summary>
    GoTType TypeOf(object host);
    /// <summary>The object whose methods a value has that isn't one itself (a time.Month, a json field's value), or null.</summary>
    object? HostOf(GoValue value);
    /// <summary>A method by its Go name (upper case first), or null.</summary>
    GoFunc? Method(object host, string goName);
    /// <summary>A field by its Go name, or false.</summary>
    bool Field(object host, string goName, out GoValue value);
    /// <summary>fmt's text of the value: its String() or Error() when it has one, else null.</summary>
    string? Text(object host);
    /// <summary>A host value that is a Go number type (time.Month, time.Duration, ...) as that value, or false.</summary>
    bool TryValue(object host, out GoValue value);
}

/// <summary>
/// reflect.Value over a script's data as goja exports it: maps and slices are the exported Dictionary and List, read
/// element by element, so a cyclic value needs no copy. An element of a map or slice of interface{} is a value of kind
/// Interface holding the element (or nil), as reflect's MapIndex and Index give it.
/// </summary>
internal sealed class GoValue
{
    public GoTType? Type { get; }
    public object? Data { get; }

    GoValue(GoTType? type, object? data)
    {
        Type = type;
        Data = data;
    }

    public static readonly GoValue Invalid = new(null, null);
    public static readonly GoValue True = new(GoTType.Bool, true);
    public static readonly GoValue False = new(GoTType.Bool, false);

    public static GoValue Of(GoTType type, object? data) => new(type, data);
    public static GoValue FromBool(bool b) => b ? True : False;
    public static GoValue FromInt(long i) => new(GoTType.Int, i);
    public static GoValue FromString(string s) => new(GoTType.String, s);
    /// <summary>A value of kind Interface holding <paramref name="inner"/> (nil when it is invalid).</summary>
    public static GoValue Iface(GoTType iface, GoValue inner) => new(iface, inner.IsValid ? inner : null);

    public bool IsValid => Type is not null;
    public GoKind Kind => Type?.Kind ?? GoKind.Invalid;

    static readonly GoTType s_strings = GoTType.SliceOf(GoTType.String);
    static readonly GoTType s_uint64 = new("uint64", GoKind.Uint64);
    static readonly GoTType s_bigInt = new("*big.Int", GoKind.Pointer) { IsStringer = true, StringOf = v => ((System.Numerics.BigInteger)v.Data!).ToString(CultureInfo.InvariantCulture) };

    /// <summary>A pointer to <paramref name="inner"/> (invalid: a nil pointer), as a query's nullable column is one.</summary>
    public static GoValue PointerTo(string elem, GoValue inner) => new(new("*" + elem, GoKind.Pointer), inner.IsValid ? inner : null);

    /// <summary>reflect.ValueOf of what goja's Export gives.</summary>
    public static GoValue FromExport(object? o, IGoHostResolver? hosts) => o switch
    {
        null => Invalid,
        bool b => FromBool(b),
        long l => new(GoTType.Int64, l),
        int i => new(GoTType.Int64, (long)i),
        double d => new(GoTType.Float64, d),
        string s => new(GoTType.String, s),
        float f => new(GoTType.Float64, double.Parse(f.ToString("R", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture)), // printed as a float32
        ulong u => new(s_uint64, u),
        System.Numerics.BigInteger big => new(s_bigInt, big),
        GoNamedSlice named => new(new GoTType(named.GoType, GoKind.Slice) { Elem = GoTType.EmptyInterface }, new ExportedSlice(named, hosts)),
        List<object?> list => new(GoTType.SliceAny, new ExportedSlice(list, hosts)),
        List<string> texts => new(s_strings, new ExportedSlice([.. texts], hosts)), // a select, file or relation field
        Dictionary<string, object?> map => new(GoTType.MapStringAny, new ExportedMap(map, hosts)),
        byte[] bytes => new(GoTType.Bytes, bytes),
        DateTime dt => new(GoTType.Time, GoTime.From(dt)),
        GoTime t => new(GoTType.Time, t),
        QuickJs.JsFunctionMarker => new(GoTType.JsFunc, new GoFunc(GoTType.JsFunc, null)),
        QuickJs.HostFunction f => Binds.GoFuncs.ValueOf(f),
        GoValue v => v,
        _ when hosts is not null && hosts.TryValue(o, out var hv) => hv,
        _ => hosts is null ? new(new GoTType("*" + o.GetType().Name, GoKind.Pointer), o) : new(hosts.TypeOf(o), o),
    };

    public bool Bool => (bool)Data!;
    public long Int => Data switch { long l => l, int i => i, _ => 0 };
    public ulong Uint => Data switch { ulong u => u, byte b => b, long l => (ulong)l, _ => 0 };
    public double Float => (double)Data!;
    public Complex Complex => (Complex)Data!;
    public string Str => Data as string ?? "";

    /// <summary>IsNil for the kinds that can be nil.</summary>
    public bool IsNil => Kind switch
    {
        GoKind.Interface => Data is null,
        GoKind.Map or GoKind.Slice or GoKind.Pointer or GoKind.Func or GoKind.Chan or GoKind.UnsafePointer => Data is null,
        _ => throw new InvalidOperationException("reflect: call of reflect.Value.IsNil on " + Type + " Value"),
    };

    /// <summary>
    /// Whether <see cref="Elem"/> leads on to another value: an interface, or a pointer to a value (<see cref="PointerTo"/>)
    /// or to nothing. A pointer to a host object stands for the object itself.
    /// </summary>
    public bool HasElem => Kind == GoKind.Interface || Kind == GoKind.Pointer && Data is null or GoValue;

    /// <summary>Elem of an interface or pointer value: the value held (invalid for nil).</summary>
    public GoValue Elem() => HasElem ? Data as GoValue ?? Invalid : this;

    /// <summary>Interface(): the dynamic value an <c>any</c> argument gets (an interface's content).</summary>
    public GoValue Concrete() => Kind == GoKind.Interface ? Data as GoValue ?? Invalid : this;

    /// <summary>Len of a string (UTF-8 bytes), slice, array or map.</summary>
    public int Len => Data switch
    {
        string s => Encoding.UTF8.GetByteCount(s),
        ExportedSlice l => l.Count,
        ExportedMap m => m.Count,
        byte[] b => b.Length,
        GoValue[] a => a.Length,
        _ => 0,
    };

    /// <summary>Index of a slice or array (an element of []interface{} is an interface value), or a string's byte.</summary>
    public GoValue Index(int i) => Data switch
    {
        string s => new(GoTType.Uint8, (ulong)Encoding.UTF8.GetBytes(s)[i]),
        ExportedSlice l => Type!.Elem!.Kind == GoKind.Interface ? Iface(Type.Elem, l[i]) : l[i],
        byte[] b => new(GoTType.Uint8, (ulong)b[i]),
        GoValue[] a => a[i],
        _ => throw new InvalidOperationException("reflect: call of reflect.Value.Index on " + Type + " Value"),
    };

    /// <summary>MapIndex by a string key: an interface value, or invalid when the key is missing.</summary>
    public GoValue MapIndex(string key) => Data is ExportedMap m && m.TryGet(key, out var v) ? Iface(Type!.Elem!, v) : Invalid;

    /// <summary>The map's keys as Go string values, sorted as fmtsort sorts them.</summary>
    public IEnumerable<string> SortedKeys() => Data is ExportedMap m ? m.SortedKeys() : [];

    public override string ToString() => IsValid ? "<" + Type + " Value>" : "<invalid reflect.Value>";

    /// <summary>The ordering fmtsort and Go's string comparison use: UTF-8 bytes, which is code point order.</summary>
    public static int CompareStrings(string a, string b)
    {
        var n = Math.Min(a.Length, b.Length);
        for (var i = 0; i < n; i++)
        {
            var x = a[i];
            var y = b[i];
            if (x == y) continue;
            // a surrogate (a code point above U+FFFF) sorts after U+E000..U+FFFF in UTF-8
            var xs = char.IsSurrogate(x);
            var ys = char.IsSurrogate(y);
            if (xs != ys) return xs ? 1 : -1;
            return x < y ? -1 : 1;
        }
        return a.Length.CompareTo(b.Length);
    }
}

/// <summary>An exported JavaScript array read as []interface{}.</summary>
internal sealed class ExportedSlice(List<object?> list, IGoHostResolver? hosts)
{
    public int Count => list.Count;
    public GoValue this[int i] => GoValue.FromExport(list[i], hosts);
    public List<object?> Raw => list;
}

/// <summary>An exported JavaScript object read as map[string]interface{}.</summary>
internal sealed class ExportedMap(Dictionary<string, object?> map, IGoHostResolver? hosts)
{
    public int Count => map.Count;

    public bool TryGet(string key, out GoValue value)
    {
        if (map.TryGetValue(key, out var o))
        {
            value = GoValue.FromExport(o, hosts);
            return true;
        }
        value = GoValue.Invalid;
        return false;
    }

    public IEnumerable<string> SortedKeys()
    {
        var keys = map.Keys.ToList();
        keys.Sort(GoValue.CompareStrings);
        return keys;
    }

    public Dictionary<string, object?> Raw => map;
}
