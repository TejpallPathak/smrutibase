using System.Collections;
using System.Globalization;
using SmrutiBase.Jsvm.QuickJs;
using SmrutiBase.Jsvm.Runtime;

namespace SmrutiBase.Jsvm.Binds;

/// <summary>
/// Live views of Go's maps and slices (goja's objectGoMapSimple, objectGoSlice and objectGoSliceReflect), for the values
/// a script can change in place (<c>collection.indexes.push(...)</c>, <c>info.body.x = 1</c>): reading, setting and
/// deleting go to the .NET container, so a change shows wherever the container is held, in another VM as well. A map is
/// <see cref="MailBinds.NewMapView"/>'s Proxy; a list is a Proxy over an empty array, so Array.isArray holds and the
/// array methods work through the traps. Passed back to .NET, a view is its container.
/// </summary>
internal static class LiveViews
{
    /// <summary>A value of such a container: a nested container as a live view, anything else as <see cref="JsVm.ToJs"/> gives it.</summary>
    public static JSValue ToJs(JsVm vm, object? value) => value switch
    {
        Dictionary<string, object?> map => MailBinds.NewMapView(JsRuntime.Of(vm), map),
        List<object?> list => NewList(vm, new SliceValue(list), SliceKind.Any),
        _ => vm.ToJs(value),
    };

    /// <summary>
    /// The view of a list (owned): <paramref name="value"/> is the .NET object it stands for, whose items
    /// <see cref="SliceKind.List"/> finds; <paramref name="proto"/> is its class's prototype (borrowed), Array's when none.
    /// </summary>
    public static JSValue NewList(JsVm vm, object value, SliceKind kind, JSValue proto = default)
    {
        var handler = JsRuntime.Of(vm).Item("liveviews:" + kind.GoType, () => new ListHandler(vm, kind));
        var target = vm.NewArray();
        try
        {
            if (proto.IsObject) vm.SetPrototype(target, proto);
            vm.SetGoValue(target, value, configurable: true);
            return vm.NewProxy(target, handler.Value);
        }
        finally
        {
            vm.Free(target);
        }
    }

    // The traps for one element type
    sealed class ListHandler(JsVm vm, SliceKind kind) : IDisposable
    {
        public JSValue Value { get; } = MailBinds.NewHandler(vm, (v, a) => Get(kind, v, a), (v, a) => Set(kind, v, a), (v, a) => Has(kind, v, a),
            (v, a) => Delete(kind, v, a), (v, a) => OwnKeys(kind, v, a), (v, a) => GetOwnProperty(kind, v, a), (v, a) => Define(kind, v, a));

        public void Dispose() => vm.Free(Value);
    }

    static object Owner(JsVm vm, ReadOnlySpan<JSValue> args) =>
        vm.GetGoValue(JsVm.Arg(args, 0)) ?? throw new JsErrorException(JsErrorKind.TypeError, "not a Go slice");

    static IList ListOf(SliceKind kind, JsVm vm, ReadOnlySpan<JSValue> args) => kind.List(Owner(vm, args));

    static JSValue Get(SliceKind kind, JsVm vm, ReadOnlySpan<JSValue> args)
    {
        var (index, name) = MailBinds.Key(vm, JsVm.Arg(args, 1));
        if (name == "length") return JSValue.Int32(ListOf(kind, vm, args).Count);
        if (index < 0) return MailBinds.Reflect(vm, "get", args);
        var list = ListOf(kind, vm, args);
        return index < list.Count ? kind.ToJs(vm, list[(int)index]) : JSValue.Undefined;
    }

    // slice.length = n and slice[i] = v grow the slice with zero values as goja does; a length past Go's own limit fails
    static void Resize(SliceKind kind, object owner, IList list, long length)
    {
        if (length > int.MaxValue / 8 || (length > list.Count && !kind.HasZero)) throw new JsErrorException(JsErrorKind.RangeError, "Invalid array length");
        while (list.Count > length) list.RemoveAt(list.Count - 1);
        while (list.Count < length) list.Add(kind.ZeroOf(owner));
    }

    static void Put(SliceKind kind, JsVm vm, object owner, string name, long index, JSValue v)
    {
        var list = kind.List(owner);
        if (name == "length")
        {
            var d = vm.ToNumber(v);
            if (!(d >= 0 && d <= uint.MaxValue && d == Math.Floor(d))) throw new JsErrorException(JsErrorKind.RangeError, "Invalid array length");
            Resize(kind, owner, list, (long)d);
            return;
        }
        var value = kind.Convert is { } convert ? convert(vm, owner, v, index < list.Count ? list[(int)index] : null) : kind.FromJs(vm, v);
        if (index < list.Count)
        {
            list[(int)index] = value;
            return;
        }
        if (index > list.Count) Resize(kind, owner, list, index);
        list.Add(value);
    }

    static JSValue Set(SliceKind kind, JsVm vm, ReadOnlySpan<JSValue> args)
    {
        var (index, name) = MailBinds.Key(vm, JsVm.Arg(args, 1));
        if (name is null) return MailBinds.Reflect(vm, "set", args);
        if (name == "length" || index >= 0)
        {
            var throws = vm.CallerThrows;
            try
            {
                Put(kind, vm, Owner(vm, args), name, index, JsVm.Arg(args, 2));
            }
            catch (JsErrorException e) when (!throws && e.Kind == JsErrorKind.TypeError)
            {
                // sloppy code: a value that can't be converted leaves the list as it is
            }
        }
        else if (vm.CallerThrows) throw new JsErrorException(JsErrorKind.TypeError, "Can't set property '" + name + "' on Go slice");
        return JSValue.Bool(true);
    }

    static JSValue Has(SliceKind kind, JsVm vm, ReadOnlySpan<JSValue> args)
    {
        var (index, name) = MailBinds.Key(vm, JsVm.Arg(args, 1));
        if (name == "length") return JSValue.Bool(true);
        return index >= 0 ? JSValue.Bool(index < ListOf(kind, vm, args).Count) : MailBinds.Reflect(vm, "has", args);
    }

    static JSValue Delete(SliceKind kind, JsVm vm, ReadOnlySpan<JSValue> args)
    {
        var (index, name) = MailBinds.Key(vm, JsVm.Arg(args, 1));
        if (name == "length") return JSValue.Bool(false);
        if (index < 0) return MailBinds.Reflect(vm, "deleteProperty", args);
        var owner = Owner(vm, args);
        var list = kind.List(owner);
        if (index < list.Count && kind.HasZero) list[(int)index] = kind.ZeroOf(owner);
        return JSValue.Bool(true);
    }

    static JSValue OwnKeys(SliceKind kind, JsVm vm, ReadOnlySpan<JSValue> args)
    {
        var count = ListOf(kind, vm, args).Count;
        var keys = vm.NewArray();
        try
        {
            for (var i = 0; i < count; i++) vm.SetIndex(keys, (uint)i, vm.NewString(i.ToString(CultureInfo.InvariantCulture)));
            vm.SetIndex(keys, (uint)count, vm.NewString("length"));
            return keys;
        }
        catch
        {
            vm.Free(keys);
            throw;
        }
    }

    static JSValue GetOwnProperty(SliceKind kind, JsVm vm, ReadOnlySpan<JSValue> args)
    {
        var (index, name) = MailBinds.Key(vm, JsVm.Arg(args, 1));
        if (name != "length" && index < 0) return MailBinds.Reflect(vm, "getOwnPropertyDescriptor", args);
        var list = ListOf(kind, vm, args);
        // the target array's own length is non-configurable and writable, which allows reporting another value
        if (name == "length") return MailBinds.Descriptor(vm, JSValue.Int32(list.Count), enumerable: false, configurable: false);
        return index < list.Count ? MailBinds.Descriptor(vm, kind.ToJs(vm, list[(int)index]), enumerable: true, configurable: true) : JSValue.Undefined;
    }

    static JSValue Define(SliceKind kind, JsVm vm, ReadOnlySpan<JSValue> args)
    {
        var (index, name) = MailBinds.Key(vm, JsVm.Arg(args, 1));
        var descriptor = JsVm.Arg(args, 2);
        if (index >= 0 && MailBinds.OnlyAttributes(vm, descriptor) && index < ListOf(kind, vm, args).Count) return JSValue.Bool(true); // the value stays
        if (name is null || (name != "length" && index < 0) || !descriptor.IsObject || !vm.Has(descriptor, "value"))
            return MailBinds.Reflect(vm, "defineProperty", args);
        var value = vm.Get(descriptor, "value");
        try
        {
            Put(kind, vm, Owner(vm, args), name, index, value);
        }
        finally
        {
            vm.Free(value);
        }
        return JSValue.Bool(true);
    }
}

/// <summary>A list a script changes in place; exported, it is a copy of its items, as a JavaScript array is.</summary>
internal sealed class SliceField(IList items) : IGoValueView, IGoPart
{
    public IList Items { get; } = items;
    public object GoValue => Items.Cast<object?>().ToList();
    object IGoPart.Whole => Items;
}

/// <summary>
/// A []any held as a value (in a map, in the store), as goja's objectGoSlice wraps one: setting an element writes to the
/// slice every holder shares, but a change of its length makes a slice of the wrapper's own, as Go's append does.
/// </summary>
internal sealed class SliceValue(List<object?> items) : IList, IGoValueView
{
    List<object?> _items = items;
    bool _own;

    public object GoValue => _items;

    List<object?> Own()
    {
        if (!_own) (_items, _own) = ([.. _items], true);
        return _items;
    }

    public object? this[int index] { get => _items[index]; set => _items[index] = value; }
    public int Count => _items.Count;
    public int Add(object? value) => ((IList)Own()).Add(value);
    public void RemoveAt(int index) => Own().RemoveAt(index);
    public void Insert(int index, object? value) => Own().Insert(index, value);
    public void Remove(object? value) => Own().Remove(value);
    public void Clear() => Own().Clear();
    public bool Contains(object? value) => _items.Contains(value);
    public int IndexOf(object? value) => _items.IndexOf(value);
    public void CopyTo(Array array, int index) => ((IList)_items).CopyTo(array, index);
    public IEnumerator GetEnumerator() => _items.GetEnumerator();
    public bool IsFixedSize => false;
    public bool IsReadOnly => false;
    public bool IsSynchronized => false;
    public object SyncRoot => _items;
}

/// <summary>
/// The element type of a list a script can change in place: its Go name, how a script's value becomes an element (goja's
/// conversion, with its TypeError), the zero value (null when a list can't hold one), how an element is shown, and where the
/// items of the object the list stands for are.
/// </summary>
internal sealed record SliceKind(string GoType, Func<JsVm, JSValue, object?> FromJs, Func<object?>? Zero, Func<JsVm, object?, JSValue> ToJs, Func<object, IList> List)
{
    /// <summary>[]any.</summary>
    public static readonly SliceKind Any = new("interface {}", JsConvert.Export, () => null, LiveViews.ToJs, l => (SliceValue)l);

    /// <summary>
    /// For a type whose slices know their element type themselves, in place of <c>FromJs</c>: the VM, the object that the list
    /// stands for, the value, and the element that is there now (null for a new one).
    /// </summary>
    public Func<JsVm, object, JSValue, object?, object?>? Convert { get; init; }

    /// <summary>The same in place of <c>Zero</c>.</summary>
    public Func<object, object?>? ZeroFor { get; init; }

    internal bool HasZero => Zero is not null || ZeroFor is not null;
    internal object? ZeroOf(object owner) => ZeroFor is { } of ? of(owner) : Zero!();

    /// <summary>A pointer to a []any: every change goes to the slice it points to.</summary>
    public static readonly SliceKind AnyPointer = Any with { GoType = "*[]interface {}", List = l => (IList)l };

    /// <summary>[]string: null and undefined are "", anything else its string.</summary>
    public static readonly SliceKind Strings = new("string", (vm, v) => JsConvert.String(vm, v), () => "", (vm, x) => vm.ToJs(x), l => ((SliceField)l).Items);

    /// <summary>A slice of <paramref name="goType"/>; <paramref name="convert"/> gives null for a value goja can't convert.</summary>
    public static SliceKind Of<T>(string goType, Func<object?, T?> convert, Func<object?>? zero = null) where T : class => new(goType,
        (vm, v) => convert(JsConvert.Export(vm, v)) ?? throw new JsErrorException(JsErrorKind.TypeError,
            "Go type conversion error: could not convert " + SecurityBinds.GoString(vm, v) + " to " + goType),
        zero, (vm, x) => vm.ToJs(x), l => ((SliceField)l).Items);
}
