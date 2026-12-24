using SmrutiBase.Jsvm.QuickJs;
using SmrutiBase.Jsvm.Runtime;

namespace SmrutiBase.Jsvm.Binds;

/// <summary>
/// Go values as goja shows them (goja's objectGoReflect), shared by the bindings that hand out Go values: a Go struct
/// object's exported fields are own enumerable accessors in the struct's order (shared per VM), then its methods,
/// each a function named "reflect.methodValueCall" bound to the value, sorted by name; it refuses other properties.
/// A Go value of a named number or string type (fs.FileMode, time.Duration, os.dirFS) has its methods the same way,
/// and its prototype comes from Number.prototype or String.prototype, so it converts to its number or string as
/// goja's valueOf does, and JSON writes that value.
/// </summary>
internal static class GoStructs
{
    public const string MethodValue = "reflect.methodValueCall";
    public const string NilPanic = "runtime error: invalid memory address or nil pointer dereference";

    public delegate JSValue GoGet(JsVm vm, object self);
    public delegate void GoSet(JsVm vm, object self, JSValue value);
    public delegate JSValue GoBody(JsVm vm, object self, ReadOnlySpan<JSValue> args);

    public sealed record GoField(string Name, GoGet Get, GoSet Set);

    public sealed record GoMethod(string Name, int Length, GoBody Body, bool Supported = true);

    public sealed record GoType(string Name, GoField[] Fields, GoMethod[] Methods);

    /// <summary>The class of a Go struct (or of a pointer to one) with <paramref name="type"/>'s fields and methods.</summary>
    public static JsClass<T> Struct<T>(GoType type, bool register = true)
    {
        var c = new JsClass<T>(type.Name, null, register)
        {
            GoStruct = true,
        };
        c.Decorate = (rt, obj, value) => Decorate(rt, obj, value, type);
        return c;
    }

    /// <summary>
    /// The class of a Go value of a named number type (fs.FileMode, time.Duration, time.Month): its methods, its number
    /// for valueOf and JSON, and its String() as its string form when it has one.
    /// </summary>
    public static JsClass<T> Number<T>(GoType type, Func<T, double> number, Func<T, string>? stringer)
    {
        var c = Struct<T>(type);
        c.BaseProto = "Number";
        c.Same = (a, b) => number((T)a) == number((T)b);
        c.Method("valueOf", 0, (call, self) => JSValue.Number(number(self)));
        c.Method("toJSON", 1, (call, self) => JSValue.Number(number(self)));
        c.Method("toString", 0, (call, self) => call.Vm.NewString(stringer is null ? GoFloatText(number(self)) : stringer(self)));
        return c;
    }

    /// <summary>The class of a Go value of a named string type (os.dirFS): its methods, and its text for valueOf, toString and JSON.</summary>
    public static JsClass<T> String<T>(GoType type, Func<T, string> text)
    {
        var c = Struct<T>(type);
        c.BaseProto = "String";
        c.Same = (a, b) => text((T)a) == text((T)b);
        c.Method("valueOf", 0, (call, self) => call.Vm.NewString(text(self)));
        c.Method("toJSON", 1, (call, self) => call.Vm.NewString(text(self)));
        c.Method("toString", 0, (call, self) => call.Vm.NewString(text(self)));
        return c;
    }

    // a number's JavaScript string form (a Go integer type without a String method)
    static string GoFloatText(double d) => d == Math.Floor(d) && Math.Abs(d) < 1e21
        ? ((long)d).ToString(System.Globalization.CultureInfo.InvariantCulture)
        : d.ToString("R", System.Globalization.CultureInfo.InvariantCulture);

    // The fields as own enumerable accessors (shared per VM), then the methods bound to the value.
    static void Decorate(JsRuntime rt, JSValue obj, object value, GoType type)
    {
        var vm = rt.Vm;
        var st = State(rt);
        foreach (var f in type.Fields)
        {
            var (get, set) = st.Accessor(type, f);
            vm.DefineAccessor(obj, f.Name, get, set, enumerable: true, configurable: false);
        }
        foreach (var m in type.Methods)
            vm.Define(obj, m.Name, vm.NewFunction(m.Supported ? MethodValue : MethodValue + JsClass.NotSupportedSuffix, m.Length, (v, _, args) => m.Body(v, value, args)));
    }

    /// <summary>A method SmrutiBase doesn't have yet: a function that throws "Type.name is not supported by SmrutiBase yet".</summary>
    public static GoMethod Later(string type, string name, int length) =>
        new(name, length, (_, _, _) => throw new NotSupportedYetException(type + "." + name), Supported: false);

    // ---- per VM ------------------------------------------------------------------------------------------------------

    static VmState State(JsRuntime rt) => rt.Item("gostructs", () => new VmState(rt.Vm));

    // The field accessors shared by every object of a type in the VM.
    sealed class VmState(JsVm vm) : IDisposable
    {
        readonly Dictionary<string, (JSValue Get, JSValue Set)> _accessors = new(StringComparer.Ordinal);

        public (JSValue Get, JSValue Set) Accessor(GoType type, GoField field)
        {
            var key = type.Name + "." + field.Name;
            if (_accessors.TryGetValue(key, out var pair)) return pair;
            var get = vm.NewFunction("get " + field.Name, 0, (v, th, _) => v.GetHost(th) is { } self ? field.Get(v, self) : JSValue.Undefined);
            JSValue set;
            try
            {
                set = vm.NewFunction("set " + field.Name, 1, (v, th, args) =>
                {
                    if (v.GetHost(th) is { } self) field.Set(v, self, JsVm.Arg(args, 0));
                    return JSValue.Undefined;
                });
            }
            catch
            {
                vm.Free(get);
                throw;
            }
            _accessors[key] = (get, set);
            return (get, set);
        }

        public void Dispose()
        {
            foreach (var (get, set) in _accessors.Values)
            {
                vm.Free(get);
                vm.Free(set);
            }
            _accessors.Clear();
        }
    }
}
