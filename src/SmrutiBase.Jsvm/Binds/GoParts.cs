using SmrutiBase.Jsvm.QuickJs;
using SmrutiBase.Jsvm.Runtime;

namespace SmrutiBase.Jsvm.Binds;

/// <summary>
/// How a script's value becomes a Go struct or a Go map, as goja's toReflectValue does it. A struct (also one that is a
/// field: <c>collection.mfa = { enabled: true }</c>) gets the fields the value has, the others stay; null and undefined make
/// it Go's zero value; a text, a number or a boolean is no struct.
/// </summary>
internal static class GoParts
{
    /// <summary>Puts a script's value into <paramref name="part"/>, an object of a bound class; false when it can't be converted.</summary>
    public static bool Assign(JsVm vm, object part, JSValue value)
    {
        if (!value.IsNullish && !value.IsObject) return false;
        var target = vm.ToJs(part);
        try
        {
            for (var c = JsClass.Find(part.GetType()); c is not null; c = c.Parent)
                foreach (var member in c.Members)
                {
                    if (member.Setter is null) continue;
                    var given = value.IsNullish ? JSValue.Undefined : vm.Get(value, member.Name);
                    try
                    {
                        if (value.IsNullish || !given.IsUndefined || vm.Has(value, member.Name)) member.Setter(vm, target, [given]);
                    }
                    finally
                    {
                        vm.Free(given);
                    }
                }
            return true;
        }
        finally
        {
            vm.Free(target);
        }
    }

    /// <summary>
    /// The fields of a struct (its JavaScript, Go and type names, in Go's order) from an object, also from its getters and
    /// what it inherits; goja's words for the first one that can't be converted, or null.
    /// </summary>
    public static string? Into(JsVm vm, JSValue value, (string Js, string Go, string Type)[] fields, Action<string, JSValue> put)
    {
        foreach (var (js, go, type) in fields)
        {
            if (!vm.Has(value, js)) continue;
            var given = vm.Get(value, js);
            try
            {
                if (vm.TrySet(() => put(js, given)) is { } error)
                    return "could not convert struct value " + SecurityBinds.GoString(vm, given) + " to " + type + " for field " + go + ": " + error;
            }
            finally
            {
                vm.Free(given);
            }
        }
        return null;
    }

    /// <summary>The same for an object of a bound class, whose setters take the values.</summary>
    public static string? Into(JsVm vm, JSValue value, (string Js, string Go, string Type)[] fields, object part)
    {
        var target = vm.ToJs(part);
        try
        {
            return Into(vm, value, fields, (name, given) => JsClass.Find(part.GetType())!.Members.First(m => m.Name == name).Setter!(vm, target, [given]));
        }
        finally
        {
            vm.Free(target);
        }
    }

    /// <summary>
    /// PocketBase's structConstructor (<c>new Cookie({...})</c>): each value of the object, as Go has it by then (a Set is a
    /// list, a date a time.Time), set on the new struct as a script would set it. A name that is no field, and a value that
    /// can't be converted, are left out without an error, but for the fields named in <paramref name="strict"/>.
    /// </summary>
    public static T Fill<T>(JsVm vm, T made, JSValue value, params ReadOnlySpan<string> strict) where T : class
    {
        if (JsConvert.Export(vm, value) is not Dictionary<string, object?> map) return made;
        var target = vm.ToJs(made);
        try
        {
            foreach (var (name, item) in map)
            {
                if (name == "__proto__") continue;
                // a Go value (another message's list) stays itself
                var given = vm.Get(value, name);
                if (vm.GetHost(given) is null && vm.ProxyGoValue(given) is null)
                {
                    vm.Free(given);
                    given = vm.ToJs(item);
                }
                try
                {
                    vm.Set(target, name, given);
                }
                catch (Exception e) when (e is JsErrorException or ScriptException && !strict.Contains(name))
                {
                }
            }
        }
        finally
        {
            vm.Free(target);
        }
        return made;
    }

    /// <summary>
    /// A map[string]string: null and undefined are Go's nil map, such a map itself stays the same map, any other object is a
    /// new one with its entries (a Map's pairs, a Set's values, its own names). Goja's words when the value is no object.
    /// </summary>
    public static string? TextMap(JsVm vm, JSValue value, Action<Dictionary<string, string>?> set)
    {
        if (value.IsNullish) set(null);
        else if (vm.ProxyGoValue(value) is Dictionary<string, string> same) set(same);
        else if (!value.IsObject) return "could not convert " + SecurityBinds.GoString(vm, value) + " to map[string]string";
        else
        {
            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            set(map);
            vm.ForEachEntry(value, (key, item) => map[SecurityBinds.GoString(vm, key)] = item.IsNullish ? "" : SecurityBinds.GoString(vm, item));
        }
        return null;
    }

    /// <summary>A map[string][]string (or a type made from it): as <see cref="TextMap"/>, up to the first value that is no list.</summary>
    public static string? ListMap(JsVm vm, JSValue value, string goType, Action<Dictionary<string, List<string>>?> set)
    {
        if (value.IsNullish)
        {
            set(null);
            return null;
        }
        if (!value.IsObject) return "could not convert " + SecurityBinds.GoString(vm, value) + " to " + goType;
        var map = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        set(map);
        string? failed = null;
        vm.ForEachEntry(value, (key, item) =>
        {
            if (failed is not null) return;
            var name = SecurityBinds.GoString(vm, key);
            var list = CommandBinds.Strings(vm, item, out var error);
            if (error is null) map[name] = list ?? [];
            else if (vm.IsMap(value)) failed = error; // goja names the key only for an object's own names
            else failed = "could not convert map value " + SecurityBinds.GoString(vm, item) + " to " + goType + " at key " + name + ": " + error;
        });
        return failed;
    }

    /// <summary>A Go slice of structs from a script's list: each element a new struct. Null, with goja's words, when an element isn't one.</summary>
    public static List<T>? ListOf<T>(JsVm vm, JSValue value, string goType, out string? error) where T : class, new()
    {
        var list = new List<T>();
        error = null;
        if (value.IsNullish) return list;
        string? failed = null;
        error = DbxBinds.EachElement(vm, value, "[]" + goType, (item, i) =>
        {
            if (Element<T>(vm, item, goType) is { } made) list.Add(made);
            else failed ??= "could not convert array element " + SecurityBinds.GoString(vm, item) + " to []" + goType + " at " + i + ": could not convert " + SecurityBinds.GoString(vm, item) + " to " + goType;
        }) ?? failed;
        return error is null ? list : null;
    }

    // a slice of pointers ("*core.InternalRequest") keeps the objects themselves, any other a copy of each
    static T? Element<T>(JsVm vm, JSValue value, string goType) where T : class, new()
    {
        if (goType[0] == '*' && vm.GetHost(value) is T same) return same;
        var made = new T();
        return Assign(vm, made, value) ? made : null;
    }

    /// <summary>The element type of such a list, for the elements a script sets one by one.</summary>
    public static SliceKind Elements<T>(string goType) where T : class, new() => new(goType, (vm, v) =>
    {
        return Element<T>(vm, v, goType) ?? throw new JsErrorException(JsErrorKind.TypeError, "Go type conversion error: could not convert " + SecurityBinds.GoString(vm, v) + " to " + goType);
    }, () => new T(), (vm, x) => vm.ToJs(x), l => ((SliceField)l).Items);
}
