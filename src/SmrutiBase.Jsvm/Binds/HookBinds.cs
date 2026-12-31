using SmrutiBase.Jsvm.QuickJs;
using SmrutiBase.Jsvm.Runtime;

namespace SmrutiBase.Jsvm.Binds;

/// <summary>One of the app's hooks, for the functions of a hooks file and for <c>$app.onX(...)</c>: PocketBase's Hook or TaggedHook.</summary>
internal sealed record HookPoint(string Name, bool Tagged, Func<SmrutiApp, string[], Func<HookEvent, Task>, string, int, string> Bind,
    Action<SmrutiApp, string[]> Unbind, Action<SmrutiApp> UnbindAll, Func<SmrutiApp, int> Length)
{
    /// <summary>The event's type (core.RecordEvent and so on, by its .NET type).</summary>
    public Type EventType { get; private init; } = typeof(HookEvent);

    /// <summary>Runs the hook's handlers for an event of <see cref="EventType"/>, then the one-off ones.</summary>
    public Func<SmrutiApp, HookEvent, Func<HookEvent, Task>[], Task> Trigger { get; private init; } = (_, _, _) => Task.CompletedTask;

    static Func<T, Task>[] OneOffs<T>(Func<HookEvent, Task>[] functions) where T : HookEvent =>
        Array.ConvertAll<Func<HookEvent, Task>, Func<T, Task>>(functions, f => f);

    public static HookPoint Plain<T>(string name, Func<SmrutiApp, Hook<T>> hook) where T : HookEvent => new(name, false,
        (app, _, h, id, priority) => hook(app).Bind(new HookHandler<T> { Func = e => h(e), Id = id, Priority = priority }),
        (app, ids) => hook(app).Unbind(ids), app => hook(app).UnbindAll(), app => hook(app).Length)
    {
        EventType = typeof(T),
        Trigger = (app, e, functions) => hook(app).Trigger((T)e, OneOffs<T>(functions)),
    };

    public static HookPoint WithTags<T>(string name, Func<SmrutiApp, string[], TaggedHook<T>> hook) where T : HookEvent, IHookTagger => new(name, true,
        (app, tags, h, id, priority) => hook(app, tags).Bind(new HookHandler<T> { Func = e => h(e), Id = id, Priority = priority }),
        (app, ids) => hook(app, []).Unbind(ids), app => hook(app, []).UnbindAll(), app => hook(app, []).Length)
    {
        EventType = typeof(T),
        Trigger = (app, e, functions) => hook(app, []).Trigger((T)e, OneOffs<T>(functions)),
    };
}

/// <summary>
/// <c>$app.onRecordCreate("posts")</c> and the other hooks as methods of the app (B9 phase 2 step 4, part 11), with
/// <c>bindFunc</c>, <c>bind</c>, <c>unbind</c>, <c>unbindAll</c>, <c>length</c>, <c>canTriggerOn</c> and <c>trigger</c>. A
/// handler runs from its source text in a VM of the pool, as the ones given to the global <c>onRecordCreate</c> do, so it
/// doesn't see its file's variables (goja runs it in the loader VM, at the same time as other requests' handlers); the
/// one-off functions of <c>trigger</c> run in the calling VM. The serve event's router, groups and routes are here too.
/// </summary>
internal static class HookBinds
{
    /// <param name="Point">The hook.</param>
    /// <param name="App">The app it belongs to.</param>
    /// <param name="Tags">The tags its handlers are bound with.</param>
    /// <param name="Own">
    /// The hook of an object the script made (a file system, a mail client): its handlers are the script's functions as
    /// they are, called by the object's calls in the same VM.
    /// </param>
    internal sealed record HookRef(HookPoint Point, SmrutiApp App, string[] Tags, bool Own = false)
    {
        public static HookRef Of<T>(string name, Hook<T> hook) where T : HookEvent => new(HookPoint.Plain(name, _ => hook), null!, [], Own: true);
    }

    static readonly JsClass<HookRef> HookClass = new JsClass<HookRef>("Hook")
        .Method("bindFunc", 1, (c, h) => c.Vm.NewString(Bind(c.Vm, h, c[0], "", 0)))
        .Method("bind", 1, (c, h) =>
        {
            var vm = c.Vm;
            if (c[0].IsNullish) throw new GoPanicException(GoStructs.NilPanic);
            if (!c[0].IsObject || vm.IsFunction(c[0])) throw SecurityBinds.Param(0, "could not convert " + SecurityBinds.GoString(vm, c[0]) + " to hook.Handler");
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
        .Action("trigger", 2, Trigger)
        .Json(_ => "{}");

    // hook.TaggedHook, which embeds the hook
    static readonly JsClass<HookRef> TaggedHookClass = new JsClass<HookRef>("TaggedHook", HookClass, register: false)
        .Embedded("hook", () => HookClass)
        .Json(_ => "{\"hook\":{}}");

    static void Trigger(JsCall c, HookRef h)
    {
        if (c[0].IsNullish) throw new GoPanicException(GoStructs.NilPanic);
        var e = TriggerEvent(c, h.Point);
        var oneOffs = new List<Func<HookEvent, Task>>();
        for (var i = 1; i < c.Count; i++)
        {
            var function = CommandBinds.FunctionArg(c, i, "func(*core." + h.Point.EventType.Name + ") error") ?? throw new GoPanicException(GoStructs.NilPanic);
            oneOffs.Add(e =>
            {
                function.CallPlain(e);
                return Task.CompletedTask;
            });
        }
        CoreBinds.Wait(h.Point.Trigger(h.App, e, [.. oneOffs]));
    }

    // The event argument: one a handler got, or a new one with the fields of a plain object, as goja makes the struct.
    static HookEvent TriggerEvent(JsCall c, HookPoint point)
    {
        var vm = c.Vm;
        var v = c[0];
        var goType = "core." + point.EventType.Name;
        if (vm.GetHost(v) is { } host)
            return host.GetType() == point.EventType ? (HookEvent)host : throw Conversion(vm, v, goType);
        if (!v.IsObject) throw Conversion(vm, v, goType);
        var app = vm.Get(v, "app");
        HookEvent e;
        try
        {
            e = NewEvent(point.EventType, vm.GetHost(app) as SmrutiApp) ?? throw new NotSupportedYetException("trigger() of a request event made by a script");
        }
        finally
        {
            vm.Free(app);
        }
        for (var cls = JsClass.Find(point.EventType); cls is not null; cls = cls.Parent)
            foreach (var m in cls.Members)
            {
                if (m.Setter is not { } set) continue;
                var field = vm.Get(v, m.Name);
                var self = vm.ToJs(e);
                try
                {
                    if (field.Tag != JSValue.Undefined.Tag) vm.Free(set(vm, self, [field]));
                }
                finally
                {
                    vm.Free(field);
                    vm.Free(self);
                }
            }
        return e;
    }

    static JsErrorException Conversion(JsVm vm, JSValue v, string goType) => SecurityBinds.Param(0, "could not convert " + SecurityBinds.GoString(vm, v) + " to " + goType);

    // A Go struct with every other field at its zero value; the events of requests need a request, so a script can't make them.
    static HookEvent? NewEvent(Type type, SmrutiApp? app) =>
        type == typeof(BootstrapEvent) ? new BootstrapEvent { App = app! }
        : type == typeof(TerminateEvent) ? new TerminateEvent { App = app! }
        : type == typeof(SettingsReloadEvent) ? new SettingsReloadEvent { App = app! }
        : type == typeof(BackupEvent) ? new BackupEvent { App = app!, Name = "", Exclude = [] }
        : type == typeof(ModelEvent) ? new ModelEvent { App = app!, Model = null!, Type = "" }
        : type == typeof(ModelErrorEvent) ? new ModelErrorEvent { App = app!, Model = null!, Type = "", Error = null! }
        : type == typeof(RecordEvent) ? new RecordEvent { App = app!, Record = null!, Type = "" }
        : type == typeof(RecordErrorEvent) ? new RecordErrorEvent { App = app!, Record = null!, Type = "", Error = null! }
        : type == typeof(CollectionEvent) ? new CollectionEvent { App = app!, Collection = null!, Type = "" }
        : type == typeof(CollectionErrorEvent) ? new CollectionErrorEvent { App = app!, Collection = null!, Type = "", Error = null! }
        : type == typeof(RecordEnrichEvent) ? new RecordEnrichEvent { App = app!, Record = null!, RequestInfo = null! }
        : type == typeof(MailerEvent) ? new MailerEvent { App = app!, Mailer = null!, Message = null! }
        : type == typeof(MailerRecordEvent) ? new MailerRecordEvent { App = app!, Mailer = null!, Message = null!, Record = null!, Meta = [] }
        : type == typeof(Mail.MailSendEvent) ? new Mail.MailSendEvent { Message = null! }
        : null;

    static string Bind(JsVm vm, HookRef h, JSValue function, string id, int priority)
    {
        // Go takes a nil function and panics when the hook calls it
        if (function.IsNullish) return h.Point.Bind(h.App, h.Tags, _ => throw new GoPanicException(GoStructs.NilPanic), id, priority);
        if (!vm.IsFunction(function)) throw SecurityBinds.Param(0, "could not convert " + SecurityBinds.GoString(vm, function) + " to func(hook.Resolver) error");
        if (h.Own)
        {
            var own = new ScriptFunction(vm, function);
            return h.Point.Bind(h.App, h.Tags, e =>
            {
                own.CallPlain(e);
                return Task.CompletedTask;
            }, id, priority);
        }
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
        HookClass.Variant = h => ((HookRef)h).Point.Tagged ? TaggedHookClass : null;
        GC.KeepAlive(ServeClass);
        GC.KeepAlive(RouterClass);
    }

    // ---- the serve event and its router -----------------------------------------------------------------------------

    // core.ServeEvent. The functions a script puts in it run later, so from their source text in a VM of the pool.
    static readonly JsClass<ServeEvent> ServeClass = new JsClass<ServeEvent>("ServeEvent", CoreBinds.EventClass)
        .Value("router", e => e.Router)
        .Property("installerFunc", (vm, e) => e.InstallerFunc is not { } installer ? JSValue.Null : vm.NewFunction("", 3, (v, th, args) =>
        {
            var call = new JsCall(v, th, args);
            CoreBinds.Wait(installer(call.Host<SmrutiApp>(0)!, call.Host<Rec>(1)!, call.String(2)));
            return JSValue.Undefined;
        }), (vm, e, v) =>
        {
            var run = Later(vm, v, "func(core.App, *core.Record, string) error");
            e.InstallerFunc = run is null ? null : (app, superuser, baseUrl) =>
            {
                run([app, superuser, baseUrl]);
                return Task.CompletedTask;
            };
        })
        .Property("startBannerFunc", (vm, e) => e.StartBannerFunc is not { } banner ? JSValue.Null : vm.NewFunction("", 1, (v, _, args) =>
        {
            banner(JsConvert.String(v, JsVm.Arg(args, 0)));
            return JSValue.Undefined;
        }), (vm, e, v) =>
        {
            var run = Later(vm, v, "func(string)");
            e.StartBannerFunc = run is null ? null : baseUrl => run([baseUrl]);
        });

    static Action<object?[]>? Later(JsVm vm, JSValue v, string goType)
    {
        if (v.IsNullish) return null;
        if (!vm.IsFunction(v)) throw new JsErrorException(JsErrorKind.TypeError, "could not convert " + SecurityBinds.GoString(vm, v) + " to " + goType);
        return AppBinds.Background(vm, vm.ToNetString(v));
    }

    // router.RouterGroup; a function that adds to it gives the group back, one that adds a route the route
    static readonly JsClass<RouterGroup> GroupClass = Routes(new JsClass<RouterGroup>("RouterGroup"))
        .Text("prefix", g => g.Prefix, (g, v) => g.Prefix = v)
        .Value("middlewares", g => g.Middlewares.ConvertAll(m => (object?)m))
        .Method("group", 1, (c, g) => c.Return(g.Group(c.String(0))))
        .Method("route", 3, (c, g) => c.Return(g.Route(c.String(0), c.String(1), Handler(c, 2))))
        .Method("hasRoute", 2, (c, g) => JSValue.Bool(g.HasRoute(c.String(0), c.String(1))))
        .Method("bind", 0, (c, g) =>
        {
            g.Bind(Middlewares(c));
            return c.Vm.Dup(c.This);
        })
        .Method("bindFunc", 0, (c, g) =>
        {
            g.BindFunc(Functions(c));
            return c.Vm.Dup(c.This);
        })
        .Method("unbind", 0, (c, g) =>
        {
            g.Unbind(c.Strings(0));
            return c.Vm.Dup(c.This);
        })
        .Json(_ => "{}");

    static JsClass<RouterGroup> Routes(JsClass<RouterGroup> cls)
    {
        foreach (var (name, method) in new[] { ("any", ""), ("get", "GET"), ("post", "POST"), ("patch", "PATCH"), ("put", "PUT"), ("delete", "DELETE"),
            ("head", "HEAD"), ("options", "OPTIONS"), ("search", "SEARCH") })
            cls.Method(name, 2, (c, g) => c.Return(g.Route(method, c.String(0), Handler(c, 1))));
        return cls;
    }

    // router.Router: the root group; BuildMux makes Go's handler of it, which the server does itself here
    static readonly JsClass<Router> RouterClass = new JsClass<Router>("Router", GroupClass)
        .Embedded("routerGroup", () => GroupClass)
        .UnsupportedMethods("buildMux")
        .Json(_ => "{}");

    static readonly JsClass<Route> RouteClass = new JsClass<Route>("Route")
        .Text("method", r => r.Method, (r, v) => r.Method = v)
        .Text("path", r => r.Path, (r, v) => r.Path = v)
        .Property("action", (vm, r) => vm.ToJs(new NativeHandler(r.Action)), (vm, r, v) => r.Action = Handler(new JsCall(vm, default, [v]), 0))
        .Value("middlewares", r => r.Middlewares.ConvertAll(m => (object?)m))
        .Method("bind", 0, (c, r) =>
        {
            r.Bind(Middlewares(c));
            return c.Vm.Dup(c.This);
        })
        .Method("bindFunc", 0, (c, r) =>
        {
            r.BindFunc(Functions(c));
            return c.Vm.Dup(c.This);
        })
        .Method("unbind", 0, (c, r) =>
        {
            r.Unbind(c.Strings(0));
            return c.Vm.Dup(c.This);
        })
        .Json(_ => "{}");

    const string HandlerType = "func(*core.RequestEvent) error";

    // A handler function: a native one ($apis.static) as it is, a script's from its source text.
    static Func<RequestEvent, Task> Handler(JsCall c, int index)
    {
        if (c.Host<NativeHandler>(index) is { } native) return native.Func;
        // Go takes a nil action and panics when a request reaches it
        if (c[index].IsNullish) return _ => throw new GoPanicException(GoStructs.NilPanic);
        if (!c.Vm.IsFunction(c[index])) throw SecurityBinds.Param(index, "could not convert " + SecurityBinds.GoString(c.Vm, c[index]) + " to " + HandlerType);
        return HandlerOf(c.Vm, c[index]);
    }

    static Func<RequestEvent, Task> HandlerOf(JsVm vm, JSValue function)
    {
        var make = JsRuntime.Of(vm).Handler ?? throw new NotSupportedYetException("a route in a migration");
        return make(vm, vm.ToNetString(function));
    }

    static Func<RequestEvent, Task>[] Functions(JsCall c)
    {
        var functions = new Func<RequestEvent, Task>[c.Count];
        for (var i = 0; i < functions.Length; i++) functions[i] = Handler(c, i);
        return functions;
    }

    // *hook.Handler arguments: $apis.requireAuth() and the rest, new Middleware(fn), or an object with id, priority and func
    static HookHandler<RequestEvent>[] Middlewares(JsCall c)
    {
        var list = new HookHandler<RequestEvent>[c.Count];
        for (var i = 0; i < list.Length; i++)
        {
            var v = c[i];
            list[i] = c.Vm.GetHost(v) switch
            {
                HookHandler<RequestEvent> h => h,
                JsMiddleware js => new HookHandler<RequestEvent>
                {
                    Id = js.Id, Priority = js.Priority,
                    Func = (JsRuntime.Of(c.Vm).Handler ?? throw new NotSupportedYetException("a middleware in a migration"))(c.Vm, js.SerializedFunc),
                },
                null when v.IsNullish => throw new GoPanicException(GoStructs.NilPanic),
                null when v.IsObject && !c.Vm.IsFunction(v) => FromObject(c.Vm, v),
                _ => throw SecurityBinds.Param(i, "could not convert " + SecurityBinds.GoString(c.Vm, v) + " to hook.Handler[*core.RequestEvent]"),
            };
        }
        return list;
    }

    static HookHandler<RequestEvent> FromObject(JsVm vm, JSValue v)
    {
        var func = vm.Get(v, "func");
        var id = vm.Get(v, "id");
        var priority = vm.Get(v, "priority");
        try
        {
            return new HookHandler<RequestEvent>
            {
                Id = JsConvert.String(vm, id), Priority = (int)Math.Clamp(JsConvert.Int(vm, priority), int.MinValue, int.MaxValue),
                Func = Handler(new JsCall(vm, default, [func]), 0),
            };
        }
        finally
        {
            vm.Free(func);
            vm.Free(id);
            vm.Free(priority);
        }
    }
}
