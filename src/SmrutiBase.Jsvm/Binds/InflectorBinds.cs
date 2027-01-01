using System.Text;
using SmrutiBase.Jsvm.QuickJs;
using SmrutiBase.Jsvm.Runtime;

namespace SmrutiBase.Jsvm.Binds;

/// <summary><c>$inflector</c> (PocketBase's BindInflector): names and sentences made from a text.</summary>
internal static class InflectorBinds
{
    public const string Inflector = "ganigeorgiev.com/pocketbase/pocketbase/tools/inflector.";

    public static void Bind(JsRuntime rt)
    {
        var vm = rt.Vm;
        var obj = vm.NewObject();
        try
        {
            Add("ucFirst", "UcFirst", SmrutiBase.Inflector.UcFirst);
            Add("sentenize", "Sentenize", SmrutiBase.Inflector.Sentenize);
            Add("snakecase", "Snakecase", SmrutiBase.Inflector.Snakecase);
            Add("camelize", "Camelize", SmrutiBase.Inflector.Camelize);
            SecurityBinds.Set(vm, obj, "slugify", Inflector + "Slugify", 2, (v, a) => v.NewString(SmrutiBase.Inflector.Slugify(Text(v, a, 0), Text(v, a, 1))));
            Add("singularize", "Singularize", SmrutiBase.Inflector.Singularize);
        }
        catch
        {
            vm.Free(obj);
            throw;
        }
        rt.SetGlobal("$inflector", obj);

        void Add(string name, string goName, Func<string, string> change) =>
            SecurityBinds.Set(vm, obj, name, Inflector + goName, 1, (v, a) => v.NewString(change(Text(v, a, 0))));
    }

    // An argument as Go gets it: half of a surrogate pair is U+FFFD there.
    static string Text(JsVm vm, ReadOnlySpan<JSValue> args, int index)
    {
        var text = SecurityBinds.Str(vm, args, index);
        return Ascii.IsValid(text) ? text : Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(text));
    }
}
