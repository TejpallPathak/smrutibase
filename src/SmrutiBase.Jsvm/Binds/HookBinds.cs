using SmrutiBase.Jsvm.QuickJs;
using SmrutiBase.Jsvm.Runtime;

namespace SmrutiBase.Jsvm.Binds;

/// <summary>One of the app's hooks, for the functions of a hooks file and for <c>$app.onX(...)</c>: PocketBase's Hook or TaggedHook.</summary>
internal sealed record HookPoint(string Name, bool Tagged, Func<SmrutiApp, string[], Func<HookEvent, Task>, string, int, string> Bind,
    Action<SmrutiApp, string[]> Unbind, Action<SmrutiApp> UnbindAll, Func<SmrutiApp, int> Length)
{
    public static HookPoint Plain<T>(string name, Func<SmrutiApp, Hook<T>> hook) where T : HookEvent => new(name, false,
        (app, _, h, id, priority) => hook(app).Bind(new HookHandler<T> { Func = e => h(e), Id = id, Priority = priority }),
        (app, ids) => hook(app).Unbind(ids), app => hook(app).UnbindAll(), app => hook(app).Length);

    public static HookPoint WithTags<T>(string name, Func<SmrutiApp, string[], TaggedHook<T>> hook) where T : HookEvent, IHookTagger => new(name, true,
        (app, tags, h, id, priority) => hook(app, tags).Bind(new HookHandler<T> { Func = e => h(e), Id = id, Priority = priority }),
        (app, ids) => hook(app, []).Unbind(ids), app => hook(app, []).UnbindAll(), app => hook(app, []).Length);
}

/// <summary>
/// <c>$app.onRecordCreate("posts")</c> and the other hooks as methods of the app (B9 phase 2 step 4, part 11), with
/// <c>bindFunc</c>, <c>bind</c>, <c>unbind</c>, <c>unbindAll</c>, <c>length</c> and <c>canTriggerOn</c>. A handler runs from
/// its source text in a VM of the pool, as the ones given to the global <c>onRecordCreate</c> do, so it doesn't see its
/// file's variables (goja runs it in the loader VM, at the same time as other requests' handlers).
/// </summary>
internal static class HookBinds
{
    internal sealed record HookRef(HookPoint Point, SmrutiApp App, string[] Tags);

    static readonly JsClass<HookRef> HookClass = new JsClass<HookRef>("Hook")
        .Method("bindFunc", 1, (c, h) => c.Vm.NewString(Bind(c.Vm, h, c[0], "", 0)))
        .Method("bind", 1, (c, h) =>
        {
            var vm = c.Vm;
            if (!c[0].IsObject) throw new GoPanicException(GoStructs.NilPanic);
            var func = vm.Get(c[0], "func");
            var id = vm.Get(c[0], "id");
            var priority = vm.Get(c[0], "priority");
            try
            {
                return vm.NewString(Bind(vm, h, func, JsConvert.String(vm, id), (int)Math.Clamp(JsConvert.Int(vm, priority), int.MinValue, int.MaxValue)));
            }
            finally
            {
                vm.Free(func);
                vm.Free(id);
                vm.Free(priority);
            }
        })
        .Action("unbind", 1, (c, h) => h.Point.Unbind(h.App, c.Strings(0)))
        .Action("unbindAll", 0, (_, h) => h.Point.UnbindAll(h.App))
        .Method("length", 0, (_, h) => JSValue.Int32(h.Point.Length(h.App)))
        .Method("canTriggerOn", 1, (c, h) =>
        {
            var tags = c.Any(0) is List<object?> list ? list.ConvertAll(GoCast.ToString) : [];
            return JSValue.Bool(h.Tags.Length == 0 || tags.Exists(t => Array.IndexOf(h.Tags, t) >= 0));
        })
        .UnsupportedMethods("trigger")
        .Json(_ => "{}");

    static string Bind(JsVm vm, HookRef h, JSValue function, string id, int priority)
    {
        if (!vm.IsFunction(function)) throw new GoPanicException(GoStructs.NilPanic);
        var make = JsRuntime.Of(vm).Handler ?? throw new NotSupportedYetException("$app." + h.Point.Name + "() in a migration");
        return h.Point.Bind(h.App, h.Tags, make(vm, vm.ToNetString(function)), id, priority);
    }

    /// <summary>Adds the hooks to the app's class.</summary>
    public static void AddTo(JsClass<SmrutiApp> cls)
    {
        foreach (var point in JsvmPlugin.HookTable().Append(HookPoint.Plain("onServe", a => a.OnServe())))
            cls.Method(point.Name, point.Tagged ? 1 : 0, (c, app) => c.Return(new HookRef(point, app, point.Tagged ? c.Strings(0) : [])));
    }

    public static void Init()
    {
        GC.KeepAlive(HookClass);
        GC.KeepAlive(ServeClass);
        GC.KeepAlive(RouterClass);
    }

    // core.ServeEvent: routes are added with routerAdd, so its router is there but does nothing yet
    static readonly JsClass<ServeEvent> ServeClass = new JsClass<ServeEvent>("ServeEvent", CoreBinds.EventClass)
        .Value("router", e => e.Router);

    static readonly JsClass<Router> RouterClass = new JsClass<Router>("Router")
        .UnsupportedMethods("get", "post", "put", "patch", "delete", "head", "options", "any", "search", "route", "group", "bind", "bindFunc", "unbind", "buildMux")
        .Json(_ => "{}");
}
