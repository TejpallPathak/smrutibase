using System.Collections.Concurrent;
using System.Globalization;
using SmrutiBase.Jsvm.QuickJs;

namespace SmrutiBase.Jsvm.Runtime;

/// <summary>
/// A call into a bound .NET member: the VM, JavaScript's <c>this</c> and the arguments (all borrowed). The argument
/// readers convert as goja converts a JavaScript value for a Go parameter of that type: a missing argument, undefined
/// and null give the type's zero value.
/// </summary>
internal readonly ref struct JsCall(JsVm vm, JSValue thisValue, ReadOnlySpan<JSValue> args)
{
    public JsVm Vm { get; } = vm;
    public JSValue This { get; } = thisValue;
    public ReadOnlySpan<JSValue> Args { get; } = args;
    public int Count => Args.Length;
    public JSValue this[int index] => index < Args.Length ? Args[index] : JSValue.Undefined;

    /// <summary>A Go <c>string</c> parameter: JavaScript's String(value); "" for undefined and null.</summary>
    public string String(int index) => JsConvert.String(Vm, this[index]);

    /// <summary>A Go <c>int</c> parameter: the number truncated; 0 for undefined, null and NaN.</summary>
    public long Int(int index) => JsConvert.Int(Vm, this[index]);

    /// <summary>A Go <c>bool</c> parameter: JavaScript's Boolean(value).</summary>
    public bool Bool(int index) => Vm.ToBoolean(this[index]);

    /// <summary>A Go <c>any</c> parameter: goja's Export of the value.</summary>
    public object? Any(int index) => JsConvert.Export(Vm, this[index]);

    /// <summary>As <see cref="Any"/>, with functions as <see cref="JsFunctionMarker.Instance"/> (for Go's JSON encoder, which refuses them).</summary>
    public object? AnyMarkingFunctions(int index) => JsConvert.ExportMarkingFunctions(Vm, this[index]);

    /// <summary>The .NET object a host-object argument carries, or null.</summary>
    public T? Host<T>(int index) where T : class => Vm.GetHost(this[index]) as T;

    /// <summary>The rest of the arguments from <paramref name="start"/> as strings (a Go <c>...string</c> parameter).</summary>
    public string[] Strings(int start)
    {
        if (start >= Args.Length) return [];
        var r = new string[Args.Length - start];
        for (var i = start; i < Args.Length; i++) r[i - start] = JsConvert.String(Vm, Args[i]);
        return r;
    }

    public JSValue Return(object? value) => Vm.ToJs(value);
}

/// <summary>A bound .NET member's JavaScript function.</summary>
internal delegate JSValue JsMember<in T>(JsCall call, T self);

/// <summary>
/// A .NET type as JavaScript sees it: its methods and properties under PocketBase's JavaScript names (Go's names with
/// a lower-case start, as PocketBase's FieldMapper maps them), and the class whose members it also has (Go's embedded
/// structs). Each VM builds one prototype per class, the first time an object of the type crosses into it; objects are
/// host objects with that prototype.
/// </summary>
internal abstract class JsClass(string name, Type type, JsClass? parent)
{
    public string Name { get; } = name;
    public Type Type { get; } = type;
    public JsClass? Parent { get; } = parent;

    internal readonly record struct Member(string Name, int Length, JsHostFunction? Function, JsHostFunction? Getter, JsHostFunction? Setter)
    {
        /// <summary>The function's own <c>name</c>, where it isn't the member's.</summary>
        public string? FunctionName { get; init; }

        /// <summary>A field that throws "not supported by SmrutiBase yet" when read: it isn't among the keys, so that a spread works.</summary>
        public bool Unsupported { get; init; }
    }

    /// <summary>What the <c>name</c> of a function that isn't supported yet ends with (tests/probe/types-probe.mjs finds them by it).</summary>
    internal const string NotSupportedSuffix = " (not supported yet)";

    internal List<Member> Members { get; } = [];

    /// <summary>The own keys of the class's objects, once <see cref="Binds.GoKeys.Of"/> has looked them up.</summary>
    internal string[]? Keys { get; set; }

    /// <summary>
    /// For a list type (a Go slice with methods, such as FieldsList or JSONRaw): its items. Its objects are then real
    /// JavaScript arrays of the items (Array.isArray is true and the array methods work, as for goja's wrapped Go
    /// slices) whose prototype holds the class's members, and which stand for the .NET object when passed back.
    /// </summary>
    public Func<object, System.Collections.IEnumerable>? Items { get; protected set; }

    /// <summary>For a list type whose objects show the .NET list itself (<see cref="Binds.LiveViews"/>): its element type.</summary>
    public Binds.SliceKind? Slice { get; protected set; }

    /// <summary>
    /// Picks another class for an object of this type (a subclass of this one), as Go has a type per field kind where
    /// .NET has one <c>Field</c> class; null keeps this class.
    /// </summary>
    public Func<object, JsClass?>? Variant { get; set; }

    /// <summary>
    /// Finishes each new object of this class (own properties, as goja's struct objects have their fields): run after
    /// the object is made, by <see cref="JsRuntime"/>'s wrapping and by constructors.
    /// </summary>
    public Action<JsRuntime, JSValue, object>? Decorate { get; set; }

    /// <summary>
    /// Whether the class's objects are Go struct objects (<see cref="JsVm.NewHostObject(object, JSValue, bool)"/>):
    /// they refuse properties they don't have, as goja's wrapped structs do. Their fields are then own properties,
    /// added by <see cref="Decorate"/>.
    /// </summary>
    public bool GoStruct { get; set; }

    /// <summary>
    /// Whether two of the class's values are one Go value, where that isn't "the same .NET object": a named number or
    /// string type compares its values, and a struct that Go passes by value is never equal to another copy of it.
    /// </summary>
    public Func<object, object, bool>? Same { get; set; }

    /// <summary>
    /// How goja compares the Go values behind two objects (objectGoReflect.equal): pointers by address, which is the .NET
    /// object here, and a map by its contents' address; <see cref="Same"/> says otherwise. A []any is never equal to another object for it.
    /// </summary>
    public static bool SameValue(object a, object b)
    {
        if (a.GetType() != b.GetType()) return false;
        if (a is IGoPart part) return ReferenceEquals(part.Whole, ((IGoPart)b).Whole);
        return Find(a.GetType())?.Same is { } same ? same(a, b) : ReferenceEquals(a, b);
    }

    /// <summary>
    /// The global constructor whose prototype the class's prototype inherits from ("Number" or "String"), for Go values
    /// of a named number or string type, which goja gives Number.prototype or String.prototype; null for Object.prototype.
    /// </summary>
    public string? BaseProto { get; set; }

    // ---- the registry -------------------------------------------------------------------------------------------

    static readonly ConcurrentDictionary<Type, JsClass> s_byType = new();
    static readonly ConcurrentDictionary<Type, JsClass?> s_resolved = new();

    protected static void Register(JsClass c)
    {
        s_byType[c.Type] = c;
        s_resolved.Clear();
    }

    /// <summary>The class bound for <paramref name="type"/> or its nearest bound base type, or null.</summary>
    public static JsClass? Find(Type type) => s_resolved.GetOrAdd(type, static t =>
    {
        for (var x = t; x is not null; x = x.BaseType)
            if (s_byType.TryGetValue(x, out var c)) return c;
        return null;
    });
}

internal sealed class JsClass<T> : JsClass
{
    /// <summary>A class for <typeparamref name="T"/>; with <paramref name="register"/> false, only a parent for other classes.</summary>
    public JsClass(string name, JsClass? parent = null, bool register = true) : base(name, typeof(T), parent)
    {
        if (register) Register(this);
    }

    static T Self(JsVm vm, JSValue thisValue, string member) => (vm.GetHost(thisValue) ?? vm.GetGoValue(thisValue) ?? vm.ProxyGoValue(thisValue)) switch
    {
        T self => self,
        IJsProxy { Target: T target } => target,
        _ => throw new JsErrorException(JsErrorKind.TypeError, $"{member}: the receiver is not a {typeof(T).Name}"),
    };

    /// <summary>Makes the class a list type whose objects are arrays of these items (see <see cref="JsClass.Items"/>).</summary>
    public JsClass<T> ArrayOf(Func<T, System.Collections.IEnumerable> items)
    {
        Items = o => items((T)o);
        return this;
    }

    /// <summary>As <see cref="ArrayOf"/>, but the object shows the .NET list itself, so a script can change it in place.</summary>
    public JsClass<T> SliceOf(Func<T, System.Collections.IEnumerable> items, Binds.SliceKind kind)
    {
        Slice = kind;
        return ArrayOf(items);
    }

    /// <summary>A property holding a list that a script can change in place, or replace as with <see cref="Value(string, Func{T, object}, Action{T, object})"/>.</summary>
    public JsClass<T> List(string name, Binds.SliceKind kind, Func<T, object> get, Action<T, object?> set) =>
        Property(name, (vm, self) => Binds.LiveViews.NewList(vm, new Binds.SliceField((System.Collections.IList)get(self)), kind), (vm, self, v) => set(self, JsConvert.Export(vm, v)));

    /// <summary>
    /// JSON.stringify as goja writes a Go struct without a MarshalJSON method: an object of the properties defined so far, in
    /// their order (the struct's).
    /// </summary>
    public JsClass<T> JsonFields()
    {
        string[] names = [.. Members.Where(m => m.Getter is not null).Select(m => m.Name)];
        return Method("toJSON", 1, (c, _) =>
        {
            var copy = c.Vm.NewObject();
            try
            {
                foreach (var name in names) c.Vm.Set(copy, name, c.Vm.Get(c.This, name));
                return copy;
            }
            catch
            {
                c.Vm.Free(copy);
                throw;
            }
        });
    }

    /// <summary>A method. Throwing a .NET exception throws it into JavaScript, as goja throws a Go method's error.</summary>
    public JsClass<T> Method(string name, int length, JsMember<T> function)
    {
        Members.Add(new(name, length, (vm, th, args) => function(new JsCall(vm, th, args), Self(vm, th, name)), null, null));
        return this;
    }

    /// <summary>A method that returns nothing (a Go method returning only an error, or nothing).</summary>
    public JsClass<T> Action(string name, int length, Action<JsCall, T> action) =>
        Method(name, length, (c, self) =>
        {
            action(c, self);
            return JSValue.Undefined;
        });

    /// <summary>A property (a Go struct field). Without a setter, assigning to it throws a TypeError in strict code.</summary>
    public JsClass<T> Property(string name, Func<JsVm, T, JSValue> get, Action<JsVm, T, JSValue>? set = null)
    {
        Members.Add(new(name, 0, null,
            (vm, th, _) => get(vm, Self(vm, th, name)),
            set is null ? null : (vm, th, args) =>
            {
                set(vm, Self(vm, th, name), JsVm.Arg(args, 0));
                return JSValue.Undefined;
            }));
        return this;
    }

    /// <summary>
    /// Members PocketBase has that SmrutiBase doesn't bind yet: reading one throws "Class.name is not supported by
    /// SmrutiBase yet", so a hook never silently gets undefined.
    /// </summary>
    public JsClass<T> Unsupported(params string[] names)
    {
        foreach (var name in names)
        {
            var full = Name + "." + name;
            Members.Add(new(name, 0, null, (_, _, _) => throw new Binds.NotSupportedYetException(full), null) { Unsupported = true });
        }
        return this;
    }

    /// <summary>Go methods SmrutiBase doesn't have yet: functions (as goja shows a Go method) that throw when called.</summary>
    public JsClass<T> UnsupportedMethods(params string[] names)
    {
        foreach (var name in names) UnsupportedMethod(name, 0);
        return this;
    }

    /// <summary>One such method, with the number of its arguments.</summary>
    public JsClass<T> UnsupportedMethod(string name, int length)
    {
        var full = Name + "." + name;
        Members.Add(new(name, length, (_, _, _) => throw new Binds.NotSupportedYetException(full), null, null) { FunctionName = name + NotSupportedSuffix });
        return this;
    }

    /// <summary>
    /// The field of an embedded Go struct (<c>record.baseModel</c>, <c>e.requestEvent</c>): the same .NET object, shown as an
    /// object of <paramref name="view"/>, a class of the struct's own or one from <see cref="View"/>.
    /// </summary>
    public JsClass<T> Embedded(string name, Func<JsClass> view) => Property(name, (vm, self) => JsRuntime.Of(vm).View(self!, view()));

    /// <summary>A class for <see cref="Embedded"/>: this one's members under another name, which gives it its keys, and their plain JSON.</summary>
    public JsClass<T> View(string name)
    {
        var c = new JsClass<T>(name, this, register: false);
        c.Members.Add(new("toJSON", 0, null, (_, _, _) => JSValue.Undefined, null));
        return c;
    }

    /// <summary>A property whose value <see cref="JsVm.ToJs(object?)"/> converts.</summary>
    public JsClass<T> Value(string name, Func<T, object?> get) => Property(name, (vm, self) => vm.ToJs(get(self)));

    /// <summary>A property whose value <see cref="JsVm.ToJs(object?)"/> converts, set with goja's Export of the new value.</summary>
    public JsClass<T> Value(string name, Func<T, object?> get, Action<T, object?> set) =>
        Property(name, (vm, self) => vm.ToJs(get(self)), (vm, self, v) => set(self, JsConvert.Export(vm, v)));

    // The fields of a Go struct by their Go type: goja converts what a script puts there by JavaScript's own rules
    // (Boolean(value), String(value)), which spf13/cast's differ from ("false" is a true bool).

    /// <summary>A string field: String(value), "" for null and undefined.</summary>
    public JsClass<T> Text(string name, Func<T, object?> get, Action<T, string> set) =>
        Property(name, (vm, self) => vm.ToJs(get(self)), (vm, self, v) => set(self, Text(vm, v)));

    /// <summary>A bool field: Boolean(value).</summary>
    public JsClass<T> Flag(string name, Func<T, object?> get, Action<T, bool> set) =>
        Property(name, (vm, self) => vm.ToJs(get(self)), (vm, self, v) => set(self, vm.ToBoolean(v)));

    /// <summary>An int field: Number(value) without its fraction.</summary>
    public JsClass<T> Whole(string name, Func<T, object?> get, Action<T, long> set) =>
        Property(name, (vm, self) => vm.ToJs(get(self)), (vm, self, v) => set(self, JsConvert.Int(vm, v)));

    /// <summary>A *string field, as the rules are: null for null and undefined.</summary>
    public JsClass<T> Rule(string name, Func<T, object?> get, Action<T, string?> set) =>
        Property(name, (vm, self) => vm.ToJs(get(self)), (vm, self, v) => set(self, v.IsNullish ? null : Text(vm, v)));

    /// <summary>A []string field that a script can also change in place; <paramref name="goType"/> is its Go name.</summary>
    public JsClass<T> Words(string name, Func<T, object> get, Action<T, List<string>> set, string goType = "[]string") =>
        Property(name, (vm, self) => Binds.LiveViews.NewList(vm, new Binds.SliceField((System.Collections.IList)get(self)), Binds.SliceKind.Strings), SetWords(set, goType));

    /// <summary>The setter of such a field: what is no list is refused in strict code and changes nothing in any.</summary>
    public static Action<JsVm, T, JSValue> SetWords(Action<T, List<string>> set, string goType) => (vm, self, v) =>
    {
        var words = Binds.CommandBinds.Strings(vm, v, out var error, goType);
        if (error is null) set(self, words ?? []);
        else Binds.FilesystemBinds.Fail(vm, error);
    };

    /// <summary>A types.DateTime field: only a DateTime goes in, any other object changes nothing.</summary>
    public JsClass<T> When(string name, Func<T, object?> get, Action<T, GoInstant> set) => Property(name, (vm, self) => vm.ToJs(get(self)), (vm, self, v) =>
    {
        if (v.IsNullish) set(self, GoInstant.Zero);
        else if (vm.GetHost(v) is GoInstant t) set(self, t);
        else if (!v.IsObject) Binds.FilesystemBinds.Fail(vm, "could not convert " + Binds.SecurityBinds.GoString(vm, v) + " to types.DateTime");
    });

    /// <summary>A field that is a struct itself (see <see cref="Binds.GoParts"/>).</summary>
    public JsClass<T> Part(string name, string goType, Func<T, object> get) => Property(name, (vm, self) => vm.ToJs(get(self)), (vm, self, v) =>
    {
        if (!Binds.GoParts.Assign(vm, get(self), v)) Binds.FilesystemBinds.Fail(vm, "could not convert " + Binds.SecurityBinds.GoString(vm, v) + " to " + goType);
    });

    /// <summary>A field that is a list of structs.</summary>
    public JsClass<T> Parts<TItem>(string name, string goType, Func<T, List<TItem>> get, Action<T, List<TItem>> set) where TItem : class, new() =>
        Property(name, (vm, self) => Binds.LiveViews.NewList(vm, new Binds.SliceField(get(self)), Binds.GoParts.Elements<TItem>(goType)), (vm, self, v) =>
        {
            if (Binds.GoParts.ListOf<TItem>(vm, v, goType, out var error) is { } list) set(self, list);
            else Binds.FilesystemBinds.Fail(vm, error!);
        });

    static string Text(JsVm vm, JSValue v) => v.IsNullish ? "" : Binds.SecurityBinds.GoString(vm, v);

    /// <summary>
    /// A field of an immutable .NET value: setting it gives the object a new value, which <paramref name="with"/> makes from
    /// the old one.
    /// </summary>
    public JsClass<T> Replaced(string name, Func<T, JSValue> get, Func<JsVm, T, JSValue, T> with)
    {
        Members.Add(new(name, 0, null, (vm, th, _) => get(Self(vm, th, name)), (vm, th, args) =>
        {
            vm.SetHost(th, with(vm, Self(vm, th, name), JsVm.Arg(args, 0))!);
            return JSValue.Undefined;
        }));
        return this;
    }

    /// <summary>
    /// The object's JSON for JSON.stringify, as goja writes a Go value with a MarshalJSON method: <paramref name="json"/>
    /// gives the JSON text (null for JSON's null).
    /// </summary>
    public JsClass<T> Json(Func<T, string?> json) =>
        Method("toJSON", 1, (c, self) => json(self) is { } text ? c.Vm.ParseJson(text) : JSValue.Null);

    /// <summary>Go's MarshalJSON method as a script calls it: the JSON text's bytes (goja's array of a []byte).</summary>
    public JsClass<T> MarshalJson(Func<T, string?> json) =>
        Method("marshalJSON", 0, (c, self) => c.Vm.NewByteSlice(System.Text.Encoding.UTF8.GetBytes(json(self) ?? "null")));

    /// <summary>The object's string form, as goja converts a Go value with a String method (fmt.Stringer).</summary>
    public JsClass<T> Stringer(Func<T, string> text) => Method("toString", 0, (c, self) => c.Vm.NewString(text(self)));
}

/// <summary>
/// A .NET object that stands for another one in JavaScript (Go's embedded struct pointer: an ExternalAuth is a Record), so
/// the other object's class members work on it.
/// </summary>
internal interface IJsProxy
{
    object Target { get; }
}

/// <summary>An exception thrown into JavaScript as a plain JavaScript error of the given kind (not a host error).</summary>
internal sealed class JsErrorException(JsErrorKind kind, string message) : Exception(message)
{
    public JsErrorKind Kind { get; } = kind;
}

/// <summary>
/// An object made each time a script reads it, for a part of a Go value (a struct inside another one, a slice field): two of
/// the same kind for one <see cref="Whole"/> are the same Go value (<see cref="JsClass.SameValue"/>).
/// </summary>
internal interface IGoPart
{
    object Whole { get; }
}

/// <summary>What a Proxy stands for when that isn't the .NET value itself: the value to export.</summary>
internal interface IGoValueView
{
    object GoValue { get; }
}

/// <summary>goja's conversions between JavaScript values and Go's types.</summary>
internal static class JsConvert
{
    public static string String(JsVm vm, JSValue v) => v.IsNullish ? "" : vm.ToNetString(v);

    public static long Int(JsVm vm, JSValue v)
    {
        if (v.IsNullish) return 0;
        if (v.Kind == JSValue.TagInt) return v.AsInt32;
        var d = vm.ToNumber(v);
        return double.IsFinite(d) ? GoCast.Truncate(d) : 0;
    }

    /// <summary>
    /// A Go number of 32 bits or fewer: JavaScript's ToUint32 (<see cref="GoCast.UInt32"/>), of which an int8, a uint8 or an
    /// int16 is the end.
    /// </summary>
    public static uint UInt32(JsVm vm, JSValue v)
    {
        if (v.IsNullish) return 0;
        if (v.Kind == JSValue.TagInt) return unchecked((uint)v.AsInt32);
        return GoCast.UInt32(vm.ToNumber(v));
    }

    /// <summary>A Go uint8 from an exported value, as an element of a []byte.</summary>
    public static byte Byte(object? exported) => unchecked((byte)(exported is double d ? GoCast.UInt32(d) : GoCast.ToInt64(exported)));

    /// <summary>
    /// goja's <c>Export</c>: undefined and null as null, numbers (long for whole int32 values, else double), strings,
    /// booleans, Date as a local DateTime (Go's time.Time in the local zone), arrays as lists, host objects as the
    /// object they carry, functions as null, and plain objects as dictionaries in their order.
    /// </summary>
    public static object? Export(JsVm vm, JSValue v) => vm.Export(v, markFunctions: false);

    public static object? ExportMarkingFunctions(JsVm vm, JSValue v) => vm.Export(v, markFunctions: true);

    public static string Format(double d) => d.ToString("R", CultureInfo.InvariantCulture);
}
