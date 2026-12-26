using SmrutiBase.Jsvm.QuickJs;
using SmrutiBase.Jsvm.Runtime;

namespace SmrutiBase.Jsvm.Binds;

/// <summary>
/// Setting a field whose Go type is a struct (<c>collection.mfa = { enabled: true }</c>), as goja's toReflectValue does it:
/// the fields the value has go into the struct that is there, the others stay; null and undefined make it Go's zero
/// value; a text, a number or a boolean is no struct.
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

    /// <summary>A Go slice of structs from a script's list: each element a new struct. Null, with goja's words, when an element isn't one.</summary>
    public static List<T>? ListOf<T>(JsVm vm, JSValue value, string goType, out string? error) where T : class, new()
    {
        var list = new List<T>();
        error = null;
        if (value.IsNullish) return list;
        string? failed = null;
        error = DbxBinds.EachElement(vm, value, "[]" + goType, (item, i) =>
        {
            var made = new T();
            if (Assign(vm, made, item)) list.Add(made);
            else failed ??= "could not convert array element " + SecurityBinds.GoString(vm, item) + " to []" + goType + " at " + i + ": could not convert " + SecurityBinds.GoString(vm, item) + " to " + goType;
        }) ?? failed;
        return error is null ? list : null;
    }

    /// <summary>The element type of such a list, for the elements a script sets one by one.</summary>
    public static SliceKind Elements<T>(string goType) where T : class, new() => new(goType, (vm, v) =>
    {
        var made = new T();
        return Assign(vm, made, v) ? made : throw new JsErrorException(JsErrorKind.TypeError, "Go type conversion error: could not convert " + SecurityBinds.GoString(vm, v) + " to " + goType);
    }, () => new T(), (vm, x) => vm.ToJs(x), l => ((SliceField)l).Items);
}
