using System.Globalization;
using SmrutiBase.Jsvm.QuickJs;
using SmrutiBase.Jsvm.Runtime;

namespace SmrutiBase.Jsvm.Binds;

/// <summary>
/// Live views of Go's <c>map[string]any</c> and <c>[]any</c> (goja's objectGoMapSimple and objectGoSlice), for the
/// request info a script can change: reading, setting and deleting go to the .NET container, nested ones too, so a
/// change shows wherever the container is held, in another VM as well. A map is <see cref="MailBinds.NewMapView"/>'s
/// Proxy; a list is a Proxy over an empty array, so Array.isArray holds and the array methods work through the traps.
/// Passed back to .NET, a view is its container.
/// </summary>
internal static class LiveViews
{
    /// <summary>A value of such a container: a nested container as a live view, anything else as <see cref="JsVm.ToJs"/> gives it.</summary>
    public static JSValue ToJs(JsVm vm, object? value) => value switch
    {
        Dictionary<string, object?> map => MailBinds.NewMapView(JsRuntime.Of(vm), map),
        List<object?> list => NewList(vm, list),
        _ => vm.ToJs(value),
    };

    static JSValue NewList(JsVm vm, List<object?> list)
    {
        var handler = JsRuntime.Of(vm).Item("liveviews", () => new ListHandler(vm));
        var target = vm.NewArray();
        try
        {
            vm.SetGoValue(target, list, configurable: true);
            return vm.NewProxy(target, handler.Value);
        }
        finally
        {
            vm.Free(target);
        }
    }

    sealed class ListHandler(JsVm vm) : IDisposable
    {
        public JSValue Value { get; } = MailBinds.NewHandler(vm, Get, Set, Has, Delete, OwnKeys, GetOwnProperty, Define);

        public void Dispose() => vm.Free(Value);
    }

    static List<object?> ListOf(JsVm vm, ReadOnlySpan<JSValue> args) =>
        vm.GetGoValue(JsVm.Arg(args, 0)) as List<object?> ?? throw new JsErrorException(JsErrorKind.TypeError, "not a Go slice");

    static JSValue Get(JsVm vm, ReadOnlySpan<JSValue> args)
    {
        var (index, name) = MailBinds.Key(vm, JsVm.Arg(args, 1));
        if (name == "length") return JSValue.Int32(ListOf(vm, args).Count);
        if (index < 0) return MailBinds.Reflect(vm, "get", args);
        var list = ListOf(vm, args);
        return index < list.Count ? ToJs(vm, list[(int)index]) : JSValue.Undefined;
    }

    // slice.length = n and slice[i] = v grow the slice with nil as goja does; a length past Go's own limit fails
    static void Resize(List<object?> list, long length)
    {
        if (length > int.MaxValue / 8) throw new JsErrorException(JsErrorKind.RangeError, "Invalid array length");
        if (length < list.Count) list.RemoveRange((int)length, list.Count - (int)length);
        while (list.Count < length) list.Add(null);
    }

    static void Put(JsVm vm, List<object?> list, string name, long index, JSValue v)
    {
        if (name == "length")
        {
            var d = vm.ToNumber(v);
            if (!(d >= 0 && d <= uint.MaxValue && d == Math.Floor(d))) throw new JsErrorException(JsErrorKind.RangeError, "Invalid array length");
            Resize(list, (long)d);
            return;
        }
        var value = JsConvert.Export(vm, v);
        if (index >= list.Count) Resize(list, index + 1);
        list[(int)index] = value;
    }

    static JSValue Set(JsVm vm, ReadOnlySpan<JSValue> args)
    {
        var (index, name) = MailBinds.Key(vm, JsVm.Arg(args, 1));
        if (name is null) return MailBinds.Reflect(vm, "set", args);
        if (name == "length" || index >= 0) Put(vm, ListOf(vm, args), name, index, JsVm.Arg(args, 2));
        else if (vm.CallerThrows) throw new JsErrorException(JsErrorKind.TypeError, "Can't set property '" + name + "' on Go slice");
        return JSValue.Bool(true);
    }

    static JSValue Has(JsVm vm, ReadOnlySpan<JSValue> args)
    {
        var (index, name) = MailBinds.Key(vm, JsVm.Arg(args, 1));
        if (name == "length") return JSValue.Bool(true);
        return index >= 0 ? JSValue.Bool(index < ListOf(vm, args).Count) : MailBinds.Reflect(vm, "has", args);
    }

    static JSValue Delete(JsVm vm, ReadOnlySpan<JSValue> args)
    {
        var (index, name) = MailBinds.Key(vm, JsVm.Arg(args, 1));
        if (name == "length") return JSValue.Bool(false);
        if (index < 0) return MailBinds.Reflect(vm, "deleteProperty", args);
        var list = ListOf(vm, args);
        if (index < list.Count) list[(int)index] = null;
        return JSValue.Bool(true);
    }

    static JSValue OwnKeys(JsVm vm, ReadOnlySpan<JSValue> args)
    {
        var count = ListOf(vm, args).Count;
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

    static JSValue GetOwnProperty(JsVm vm, ReadOnlySpan<JSValue> args)
    {
        var (index, name) = MailBinds.Key(vm, JsVm.Arg(args, 1));
        if (name != "length" && index < 0) return MailBinds.Reflect(vm, "getOwnPropertyDescriptor", args);
        var list = ListOf(vm, args);
        // the target array's own length is non-configurable and writable, which allows reporting another value
        if (name == "length") return MailBinds.Descriptor(vm, JSValue.Int32(list.Count), enumerable: false, configurable: false);
        return index < list.Count ? MailBinds.Descriptor(vm, ToJs(vm, list[(int)index]), enumerable: true, configurable: true) : JSValue.Undefined;
    }

    static JSValue Define(JsVm vm, ReadOnlySpan<JSValue> args)
    {
        var (index, name) = MailBinds.Key(vm, JsVm.Arg(args, 1));
        var descriptor = JsVm.Arg(args, 2);
        if (name is null || (name != "length" && index < 0) || !descriptor.IsObject || !vm.Has(descriptor, "value"))
            return MailBinds.Reflect(vm, "defineProperty", args);
        var value = vm.Get(descriptor, "value");
        try
        {
            Put(vm, ListOf(vm, args), name, index, value);
        }
        finally
        {
            vm.Free(value);
        }
        return JSValue.Bool(true);
    }
}
