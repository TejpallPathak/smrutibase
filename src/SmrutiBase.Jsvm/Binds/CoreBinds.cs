using System.Globalization;
using SmrutiBase.Jsvm.QuickJs;
using SmrutiBase.Jsvm.Runtime;

namespace SmrutiBase.Jsvm.Binds;

/// <summary>
/// The JavaScript API every hooks VM gets (PocketBase's <c>sharedBinds</c>): the bound classes, <c>$app</c>,
/// <c>__hooks</c>, the error classes, <c>$apis</c>, <c>Middleware</c>, <c>ValidationError</c> and <c>sleep</c>.
/// What PocketBase binds and SmrutiBase doesn't have yet throws "... is not supported by SmrutiBase yet" when used,
/// never silently doing nothing (B9 phase 2, steps 3 and 4 fill them in).
/// </summary>
internal static class CoreBinds
{
    // ---- bound classes --------------------------------------------------------------------------------------------

    internal static readonly JsClass<HookEvent> EventClass = new JsClass<HookEvent>("Event")
        .Action("next", 0, (_, e) => Wait(e.Next()))
        // the events of the app itself carry its *core.BaseApp, a request's the program's app
        .Property("app", (vm, e) => AppOf(e) is not { } app ? JSValue.Null : e is RequestEvent or ServeEvent ? vm.ToJs(app) : JsRuntime.Of(vm).View(app, ModelBinds.BaseAppClass))
        .Value("extra", e => e.Extra, (e, v) => e.Extra = v as Dictionary<string, object?>)
        .Embedded("event", () => EventClass!);

    /// <summary>
    /// What every request event has (core.RequestEvent's members goja reaches through an embedded *RequestEvent): the
    /// answers, the store, the auth record and the request info. A route's own event adds <c>request</c> and
    /// <c>response</c> (<see cref="EventBinds.RequestEventClass"/>).
    /// </summary>
    internal static readonly JsClass<RequestEvent> RequestEventBase = new JsClass<RequestEvent>("RequestEvent", EventClass, register: false)
        .Property("auth", (vm, e) => vm.ToJs(e.Auth), (vm, e, v) => e.Auth = JsConvert.Export(vm, v) switch
        {
            Rec r => r,
            IJsProxy { Target: Rec r } => r,
            null => null,
            _ => throw new JsErrorException(JsErrorKind.TypeError, "e.auth: expects a record or null"),
        })
        .Embedded("requestEvent", () => EventBinds.RequestEventClass)
        .Method("requestInfo", 0, (c, e) => c.Return(RequestInfoView.Of(e)))
        .Action("json", 2, (c, e) => Json(e, (int)c.Int(0), c.AnyMarkingFunctions(1)))
        .Action("string", 2, (c, e) => Wait(e.String((int)c.Int(0), c.String(1))))
        .Action("html", 2, (c, e) => Wait(e.Html((int)c.Int(0), c.String(1))))
        .Action("blob", 3, (c, e) => Wait(e.Blob((int)c.Int(0), c.String(1), Bytes(c.Any(2)))))
        .Action("noContent", 1, (c, e) => Wait(e.NoContent((int)c.Int(0))))
        .Action("redirect", 2, (c, e) => Wait(e.Redirect((int)c.Int(0), c.String(1))))
        .Method("get", 1, (c, e) => c.Return(e.Get(c.String(0))))
        .Action("set", 2, (c, e) => e.Set(c.String(0), c.Any(1)))
        .Method("getAll", 0, (c, e) => c.Return(e.GetAll()))
        .Action("setAll", 1, (c, e) =>
        {
            if (c.Any(0) is Dictionary<string, object?> values) e.SetAll(values);
        })
        .Method("hasSuperuserAuth", 0, (c, e) => JSValue.Bool(e.HasSuperuserAuth()))
        .Method("realIP", 0, (c, e) => c.Vm.NewString(e.RealIp()))
        .Method("remoteIP", 0, (c, e) => c.Vm.NewString(e.RemoteIp()))
        .Method("isTLS", 0, (c, e) => JSValue.Bool(e.IsTls()))
        .Method("written", 0, (c, e) => JSValue.Bool(e.Written))
        .Method("status", 0, (c, e) => JSValue.Int32(e.Status))
        .Method("error", 3, (c, e) => c.Return(NewApiError((int)c.Int(0), c.String(1), c.Any(2))))
        .Method("badRequestError", 2, (c, e) => c.Return(NewApiError(400, Default(c.String(0), ApiException.Generic), c.Any(1))))
        .Method("notFoundError", 2, (c, e) => c.Return(NewApiError(404, Default(c.String(0), "The requested resource wasn't found."), c.Any(1))))
        .Method("forbiddenError", 2, (c, e) => c.Return(NewApiError(403, Default(c.String(0), "You are not allowed to perform this request."), c.Any(1))))
        .Method("unauthorizedError", 2, (c, e) => c.Return(NewApiError(401, Default(c.String(0), "Missing or invalid authentication."), c.Any(1))))
        .Method("tooManyRequestsError", 2, (c, e) => c.Return(NewApiError(429, Default(c.String(0), "Too Many Requests."), c.Any(1))))
        .Method("internalServerError", 2, (c, e) => c.Return(NewApiError(500, Default(c.String(0), ApiException.Generic), c.Any(1))))
        .Method("findUploadedFiles", 1, (c, e) => c.Return(WaitFor(e.FindUploadedFilesAsync(c.String(0)))))
        .Action("bindBody", 1, (c, e) => RequestBinds.BindBody(c, e))
        .Action("setCookie", 1, (c, e) => RequestBinds.SetCookie(c, e))
        .Action("flush", 0, (c, e) => Wait(e.Flush()))
        .Action("stream", 3, (c, e) => RequestBinds.Stream(c, e))
        .Action("xml", 2, (c, e) => RequestBinds.Xml(c, e))
        .Action("fileFS", 2, (c, e) => RequestBinds.FileFS(c, e));

    /// <summary>PocketBase's router.ApiError: <c>status</c>, <c>message</c>, <c>data</c> (the answer's data), <c>rawData()</c>, and its JSON.</summary>
    internal static readonly JsClass<ApiException> ApiErrorClass = new JsClass<ApiException>("ApiError")
        .Method("error", 0, (c, e) => c.Vm.NewString(e.Message))
        .Value("status", e => e.Status)
        .Value("message", e => e.Message)
        .Property("data", (vm, e) => vm.ParseJson(ErrorData(e)))
        .Stringer(e => e.Message)
        .Method("is", 1, (c, e) => JSValue.Bool(ReferenceEquals(c.Vm.GetHost(c[0]), e)))
        .Method("rawData", 0, (c, e) => c.Return(e.Data.Contains(RawDataKey) ? e.Data[RawDataKey] : null))
        // goja stringifies the Go struct by its exported fields (ApiError has no MarshalJSON): data, message, status.
        .Method("toJSON", 1, (c, e) =>
        {
            var vm = c.Vm;
            var o = vm.NewObject();
            vm.Set(o, "data", vm.ParseJson(ErrorData(e)));
            vm.Set(o, "message", vm.NewString(e.Message));
            vm.Set(o, "status", JSValue.Int32(e.Status));
            return o;
        });

    /// <summary>ozzo-validation's ErrorObject (<c>new ValidationError(code, message)</c>).</summary>
    internal static readonly JsClass<FieldError> ValidationErrorClass = new JsClass<FieldError>("ValidationError")
        .Method("code", 0, (c, e) => c.Vm.NewString(e.Code))
        .Method("message", 0, (c, e) => c.Vm.NewString(e.Message))
        .Method("error", 0, (c, e) => c.Vm.NewString(GoErrorText.Raw(e)))
        .Method("setMessage", 1, (c, e) => c.Return(e with { Message = c.String(0), GoText = null }))
        // ozzo writes the params into the message's {{.name}} places when it gives the error's text; here they go in at once
        .Method("setParams", 1, (c, e) => c.Return(c.Any(0) is Dictionary<string, object?> map
            ? e with
            {
                Params = [.. map.Select(p => new KeyValuePair<string, object>(p.Key, p.Value!))], GoText = null,
                Message = map.Aggregate(e.Message, (text, p) => text.Replace("{{." + p.Key + "}}", GoCast.ToString(p.Value), StringComparison.Ordinal)),
            }
            : e with { Params = null }))
        .Method("addParam", 2, (c, e) =>
        {
            var name = c.String(0);
            var value = c.Any(1);
            return c.Return(e with
            {
                Params = [.. e.Params?.Where(p => p.Key != name) ?? [], new(name, value!)], GoText = null,
                Message = e.Message.Replace("{{." + name + "}}", GoCast.ToString(value), StringComparison.Ordinal),
            });
        })
        .Method("setCode", 1, (c, e) => c.Return(e with { Code = c.String(0) }))
        .Method("params", 0, (c, e) => c.Return(e.Params?.ToDictionary(p => p.Key, p => (object?)p.Value) ?? []))
        .Stringer(GoErrorText.Raw);

    /// <summary>A middleware made in JavaScript (<c>new Middleware(fn, priority, id)</c>; PocketBase's gojaHookHandler).</summary>
    internal static readonly JsClass<JsMiddleware> MiddlewareClass = new("Middleware");

    /// <summary>PocketBase's hook.Handler: a native middleware (<c>$apis.requireAuth()</c> and the rest).</summary>
    internal static readonly JsClass<HookHandler<RequestEvent>> HandlerClass = new JsClass<HookHandler<RequestEvent>>("Handler")
        .Value("id", h => h.Id)
        .Value("priority", h => h.Priority)
        .Property("func", (vm, h) => vm.NewFunction("func", 1, (v, th, args) =>
        {
            Wait(h.Func(EventArg(new JsCall(v, th, args))));
            return JSValue.Undefined;
        }));

    internal static readonly JsClass<Store<string, object?>> StoreClass = new JsClass<Store<string, object?>>("Store")
        .Method("get", 1, (c, s) => LiveViews.ToJs(c.Vm, s.Get(c.String(0))))
        .Action("set", 2, (c, s) => s.Set(c.String(0), c.Any(1)))
        .Method("has", 1, (c, s) => JSValue.Bool(s.Has(c.String(0))))
        .Action("remove", 1, (c, s) => s.Remove(c.String(0)))
        .Action("removeAll", 0, (c, s) => s.RemoveAll())
        .Method("length", 0, (c, s) => JSValue.Int32(s.Length()))
        .Method("getAll", 0, (c, s) => LiveViews.ToJs(c.Vm, s.GetAll()))
        .Method("values", 0, (c, s) => LiveViews.ToJs(c.Vm, s.Values()))
        .Method("keys", 0, (c, s) => c.Return(s.Keys()))
        .Method("getOk", 1, (c, s) => LiveViews.ToJs(c.Vm, new List<object?> { s.TryGet(c.String(0), out var v) ? v : null, s.Has(c.String(0)) }))
        .Method("getOrSet", 2, (c, s) =>
        {
            var (vm, fn) = (c.Vm, c[1]);
            return LiveViews.ToJs(vm, s.GetOrSet(c.String(0), () => Result(vm, fn)));
        })
        .Action("setFunc", 2, (c, s) =>
        {
            var (vm, fn) = (c.Vm, c[1]);
            s.SetFunc(c.String(0), old => Result(vm, fn, old));
        })
        .Method("setIfLessThanLimit", 3, (c, s) => JSValue.Bool(s.SetIfLessThanLimit(c.String(0), c.Any(1), (int)Math.Clamp(c.Int(2), int.MinValue, int.MaxValue))))
        .Action("reset", 1, (c, s) => s.Reset(c.Any(0) as Dictionary<string, object?>))
        .MarshalJson(s => GoJsonWriter.TryMarshal(s.GetAll()))
        .Action("unmarshalJSON", 1, (c, s) =>
        {
            foreach (var (key, value) in JsonMap(c)) s.Set(key, value);
        });

    // What a script's callback returns, called on this thread with these arguments.
    static object? Result(JsVm vm, JSValue function, params object?[] args)
    {
        if (!vm.IsFunction(function)) throw new GoPanicException(GoStructs.NilPanic);
        var values = args.Select(vm.ToJs).ToArray();
        try
        {
            var result = vm.Call(function, JSValue.Undefined, values);
            try
            {
                return JsConvert.Export(vm, result);
            }
            finally
            {
                vm.Free(result);
            }
        }
        finally
        {
            foreach (var v in values) vm.Free(v);
        }
    }

    /// <summary>The first argument's bytes as a JSON object (json.Unmarshal into a map[string]any, with its errors).</summary>
    internal static Dictionary<string, object?> JsonMap(JsCall c)
    {
        object? map = null;
        if (GoJsonText.Unmarshal(SecurityBinds.Bytes(c.Vm, [c[0]], 0), true, "map[string]interface {}", ref map) is { } error) throw new GoError(error);
        return map as Dictionary<string, object?> ?? [];
    }

    /// <summary>Makes sure the static class definitions above are registered before any VM is made.</summary>
    public static void Init()
    {
        GC.KeepAlive(EventClass);
        EventBinds.Init();
        HttpBinds.Init();
        RequestBinds.Init();
        ModelBinds.Init();
        CollectionBinds.Init();
        SettingsBinds.Init();
        DbxBinds.Init();
        MailBinds.Init();
        HttpClientBinds.Init();
        OAuth2Binds.Init();
        FilesystemBinds.Init();
        TimeBinds.Init();
        OsBinds.Init();
        ExecBinds.Init();
        AppBinds.Init();
        CommandBinds.Init();
        HookBinds.Init();
    }

    // ---- the globals ---------------------------------------------------------------------------------------------

    /// <summary>PocketBase's sharedBinds for the hooks VMs: BindCore and the other namespaces, BindApis, <c>$app</c> and <c>__hooks</c>.</summary>
    public static void Bind(JsRuntime rt, SmrutiApp app, string absHooksDir, TemplateRegistry templates)
    {
        BindCore(rt, templates);
        BindApis(rt);
        rt.SetGlobal("$app", app);
        rt.SetGlobal("__hooks", absHooksDir);
    }

    /// <summary>
    /// What every VM has, hooks and migrations alike: PocketBase's BindCore (<c>sleep</c>, <c>Middleware</c>,
    /// <c>ValidationError</c>, the model constructors, <c>unmarshal</c>), <c>$security</c>, <c>$os</c> and <c>$filepath</c>, <c>$mails</c> and <c>MailerMessage</c>, <c>$http</c> and <c>FormData</c>, <c>$filesystem</c>, <c>toString</c>, <c>toBytes</c> and <c>readerToString</c>, <c>$template</c> (the registry
    /// the VMs of one hooks load, or of the migrations, share).
    /// </summary>
    internal static void BindCore(JsRuntime rt, TemplateRegistry templates)
    {
        var vm = rt.Vm;
        rt.SetFunction("sleep", 1, (v, _, args) =>
        {
            var ms = JsConvert.Int(v, JsVm.Arg(args, 0));
            if (ms <= 0) return JSValue.Undefined;
            using (BlockedThreads.Enter()) Thread.Sleep(TimeSpan.FromMilliseconds(ms));
            return JSValue.Undefined;
        });

        TimeBinds.BindDate(rt);
        Constructor(rt, "Middleware", 3, MiddlewareClass, (v, args) => new JsMiddleware(
            JsConvert.String(v, JsVm.Arg(args, 0)),
            (int)GoCast.ToInt64(JsConvert.Export(v, JsVm.Arg(args, 1))),
            GoCast.ToString(JsConvert.Export(v, JsVm.Arg(args, 2)))));
        Constructor(rt, "ValidationError", 2, ValidationErrorClass, (v, args) => new FieldError(
            JsConvert.Export(v, JsVm.Arg(args, 0)) as string ?? "",
            JsConvert.Export(v, JsVm.Arg(args, 1)) as string ?? ""));
        BindModels(rt);
        DbxBinds.Bind(rt);
        SecurityBinds.Bind(rt);
        OsBinds.Bind(rt);
        MailBinds.Bind(rt);
        HttpClientBinds.Bind(rt);
        FilesystemBinds.Bind(rt);
        FormsBinds.Bind(rt);
        RequestBinds.BindCookie(rt);
        TemplateBinds.Bind(rt, templates);
    }

    /// <summary>PocketBase's BindApis: the API error classes and <c>$apis</c> (hooks only; migrations don't have them).</summary>
    static void BindApis(JsRuntime rt)
    {
        var vm = rt.Vm;

        // PocketBase's router.New*Error factories as constructors; a missing message gets the status's default.
        Constructor(rt, "ApiError", 3, ApiErrorClass, (v, args) =>
            NewApiError((int)JsConvert.Int(v, JsVm.Arg(args, 0)), JsConvert.String(v, JsVm.Arg(args, 1)), JsConvert.Export(v, JsVm.Arg(args, 2))));
        ErrorConstructor(rt, "NotFoundError", 404, "The requested resource wasn't found.");
        ErrorConstructor(rt, "BadRequestError", 400, ApiException.Generic);
        ErrorConstructor(rt, "ForbiddenError", 403, "You are not allowed to perform this request.");
        ErrorConstructor(rt, "UnauthorizedError", 401, "Missing or invalid authentication.");
        ErrorConstructor(rt, "TooManyRequestsError", 429, "Too Many Requests.");
        ErrorConstructor(rt, "InternalServerError", 500, ApiException.Generic);

        var apis = vm.NewObject();
        try
        {
            vm.Set(apis, "static", vm.NewFunction("static", 2, (v, _, args) =>
            {
                if (v.GetHost(JsVm.Arg(args, 0)) is IGoFS fsys) return v.ToJs(new NativeHandler(RequestBinds.Static(fsys, v.ToBoolean(JsVm.Arg(args, 1)))));
                var dir = JsConvert.Export(v, JsVm.Arg(args, 0)) as string
                    ?? throw new JsErrorException(JsErrorKind.Error, "$apis.static expects the first argument to be either a plain string path or fs.FS value");
                return v.ToJs(new NativeHandler(Apis.Static(dir, v.ToBoolean(JsVm.Arg(args, 1)))));
            }));
            vm.Set(apis, "requireGuestOnly", vm.NewFunction("requireGuestOnly", 0, (v, _, _) => v.ToJs(Apis.RequireGuestOnly())));
            vm.Set(apis, "requireAuth", vm.NewFunction("requireAuth", 0, (v, _, args) => v.ToJs(Apis.RequireAuth(new JsCall(v, default, args).Strings(0)))));
            vm.Set(apis, "requireSuperuserAuth", vm.NewFunction("requireSuperuserAuth", 0, (v, _, _) => v.ToJs(Apis.RequireSuperuserAuth())));
            vm.Set(apis, "requireSuperuserOrOwnerAuth", vm.NewFunction("requireSuperuserOrOwnerAuth", 1, (v, _, args) =>
                v.ToJs(Apis.RequireSuperuserOrOwnerAuth(JsConvert.String(v, JsVm.Arg(args, 0))))));
            vm.Set(apis, "skipSuccessActivityLog", vm.NewFunction("skipSuccessActivityLog", 0, (v, _, _) => v.ToJs(Apis.SkipSuccessActivityLog())));
            vm.Set(apis, "bodyLimit", vm.NewFunction("bodyLimit", 1, (v, _, args) => v.ToJs(Apis.BodyLimit(JsConvert.Int(v, JsVm.Arg(args, 0))))));
            vm.Set(apis, "gzip", vm.NewFunction("gzip", 0, (v, _, _) => v.ToJs(Apis.Gzip())));
            // record helpers
            vm.Set(apis, "recordAuthResponse", vm.NewFunction("recordAuthResponse", 4, (v, th, args) =>
            {
                var c = new JsCall(v, th, args);
                var e = EventArg(c);
                var record = AppBinds.RecordArg(c, 1);
                if (!record.Collection.IsAuth)
                    throw new ApiException(500, "Failed to create auth token.") { Details = "not an auth collection record" };
                byte[]? meta = null;
                if (c.AnyMarkingFunctions(3) is { } value)
                    meta = System.Text.Encoding.UTF8.GetBytes(GoJsonWriter.TryMarshal(value, GoFuncType, null, out var error) ?? throw new GoError(error!));
                Wait(RecordsApi.AuthResponse(e, e.App.State, record, Jwt.CreateAuth(record.Collection, record), c.String(2), meta));
                return JSValue.Undefined;
            }));
            vm.Set(apis, "enrichRecord", vm.NewFunction("enrichRecord", 3, (v, th, args) => Enrich(new JsCall(v, th, args), many: false)));
            vm.Set(apis, "enrichRecords", vm.NewFunction("enrichRecords", 3, (v, th, args) => Enrich(new JsCall(v, th, args), many: true)));
        }
        catch
        {
            vm.Free(apis);
            throw;
        }
        rt.SetGlobal("$apis", apis);
    }

    /// <summary>
    /// The model API every VM has, hooks and migrations alike (PocketBase's baseBinds): the Record, Collection, field
    /// and DateTime constructors and <c>unmarshal</c>.
    /// </summary>
    internal static void BindModels(JsRuntime rt)
    {
        ModelBinds.Bind(rt);
        CollectionBinds.Bind(rt);
        UtilBinds.Bind(rt);
        AppBinds.Bind(rt);
        CommandBinds.Bind(rt);
    }

    static RequestEvent EventArg(JsCall c) => c.Host<RequestEvent>(0)
        ?? throw SecurityBinds.Param(0, "could not convert " + SecurityBinds.GoString(c.Vm, c[0]) + " to core.RequestEvent");

    // $apis.enrichRecord(e, record, ...expands) and enrichRecords(e, records, ...expands)
    static JSValue Enrich(JsCall c, bool many)
    {
        var e = EventArg(c);
        Wait(RecordsApi.EnrichRecordsAsync(e, many ? AppBinds.RecordsOf(c.Any(1)) : [AppBinds.RecordArg(c, 1)], c.Strings(2)));
        return JSValue.Undefined;
    }

    // A constructor whose instances are host objects for the .NET object the factory makes, with the constructor's
    // prototype (new.target's), whose own prototype is the class's (goja's registerFactoryAsConstructor and SetPrototype).
    internal static void Constructor<T>(JsRuntime rt, string name, int length, JsClass<T> cls, Func<JsVm, ReadOnlySpan<JSValue>, T> factory,
        string? functionName = null)
    {
        var vm = rt.Vm;
        var proto = vm.NewObject(rt.Prototype(cls));
        try
        {
            var ctor = vm.NewConstructor(functionName ?? name, length, (v, newTarget, args) =>
            {
                var instance = factory(v, args);
                if (!newTarget.IsObject) return v.ToJs(instance);
                var p = v.Get(newTarget, "prototype");
                try
                {
                    // a Go constructor that gives nothing leaves JavaScript's new, empty object
                    return instance is null ? v.NewObject(p.IsObject ? p : proto) : JsRuntime.Of(v).NewInstance(instance, p.IsObject ? p : proto, cls);
                }
                finally
                {
                    v.Free(p);
                }
            }, proto);
            rt.SetGlobal(name, ctor);
        }
        finally
        {
            vm.Free(proto);
        }
    }

    static void ErrorConstructor(JsRuntime rt, string name, int status, string defaultMessage) =>
        Constructor(rt, name, 2, ApiErrorClass, (v, args) =>
            NewApiError(status, Default(JsConvert.String(v, JsVm.Arg(args, 0)), defaultMessage), JsConvert.Export(v, JsVm.Arg(args, 1))));

    // ---- helpers ---------------------------------------------------------------------------------------------------

    /// <summary>Waits for a .NET task on the calling thread, as goja's Go calls block the goroutine.</summary>
    public static void Wait(Task task)
    {
        if (!task.IsCompleted)
            using (BlockedThreads.Enter())
            {
                ScriptThread.Wait(task);
                task.GetAwaiter().GetResult();
            }
        else task.GetAwaiter().GetResult();
    }

    /// <summary>Waits for a .NET task's result on the calling thread.</summary>
    public static T WaitFor<T>(Task<T> task)
    {
        Wait(task);
        return task.Result;
    }

    static string Default(string message, string fallback) => message.Length == 0 ? fallback : message;

    static SmrutiApp? AppOf(HookEvent e) => e switch
    {
        RequestEvent r => r.App,
        ModelEvent m => m.App,
        RecordEvent r => r.App,
        CollectionEvent c => c.App,
        BootstrapEvent b => b.App,
        TerminateEvent t => t.App,
        SettingsReloadEvent s => s.App,
        BackupEvent b => b.App,
        MailerEvent m => m.App,
        RecordEnrichEvent r => r.App,
        ServeEvent s => s.App,
        _ => null,
    };

    const string RawDataKey = "smrutibase.rawData";

    /// <summary>
    /// PocketBase's router.NewApiError: an empty message becomes the status text, the message is made a sentence, and
    /// <c>data</c> keeps only validation errors (ValidationError values, and nested objects of them); any other value
    /// in it becomes "validation_invalid_value", and a <c>data</c> that isn't an object gives no errors.
    /// </summary>
    internal static ApiException NewApiError(int status, string message, object? data)
    {
        if (message.Length == 0) message = Microsoft.AspNetCore.WebUtilities.ReasonPhrases.GetReasonPhrase(status);
        message = Go.Sentenize(message).Trim();
        ApiException error;
        switch (data)
        {
            case Dictionary<string, object?> map when map.Values.Any(v => v is Dictionary<string, object?>):
                error = new ApiException(status, message, tree: ErrorTreeOf(map));
                break;
            case Dictionary<string, object?> map:
                error = new ApiException(status, message, map.ToDictionary(p => p.Key, p => p.Value as FieldError ?? InvalidValue));
                break;
            case ValidationException v:
                error = v.Tree is { } t ? new ApiException(status, message, tree: t) : new ApiException(status, message, v.Errors);
                break;
            default:
                error = new ApiException(status, message);
                break;
        }
        error.Data[RawDataKey] = data;
        // The request log keeps the data as it was given (router.ApiError's RawData), validation errors as their text.
        if (data is not null and not ValidationException) error.DetailsJson = RawDataJson(data);
        return error;
    }

    static string RawDataJson(object? data)
    {
        var sb = new System.Text.StringBuilder();
        Write(data, 0);
        return sb.ToString();

        void Write(object? v, int depth)
        {
            switch (v)
            {
                case FieldError fe:
                    sb.Append(GoJsonWriter.TryMarshal(GoErrorText.Raw(fe)));
                    break;
                case Dictionary<string, object?> map when depth < 100:
                    sb.Append('{');
                    var first = true;
                    foreach (var key in map.Keys.Order(StringComparer.Ordinal))
                    {
                        if (!first) sb.Append(',');
                        first = false;
                        sb.Append(GoJsonWriter.TryMarshal(key)).Append(':');
                        Write(map[key], depth + 1);
                    }
                    sb.Append('}');
                    break;
                case List<object?> list when depth < 100:
                    sb.Append('[');
                    for (var i = 0; i < list.Count; i++)
                    {
                        if (i > 0) sb.Append(',');
                        Write(list[i], depth + 1);
                    }
                    sb.Append(']');
                    break;
                default:
                    sb.Append(GoJsonWriter.TryMarshal(v) ?? "null");
                    break;
            }
        }
    }

    static readonly FieldError InvalidValue = new("validation_invalid_value", "Invalid value.");

    // resolveSafeErrorsData: nested objects of validation errors. Objects past 512 levels count as other values
    // ("validation_invalid_value"), so a cyclic object ends; PocketBase's recursion never does, and Go's runtime then
    // ends the process.
    static ErrorTree ErrorTreeOf(Dictionary<string, object?> map)
    {
        var tree = new ErrorTree();
        Fill(tree, map, 0);
        return tree;

        static void Fill(ErrorTree tree, Dictionary<string, object?> map, int depth)
        {
            foreach (var (key, value) in map)
            {
                if (value is Dictionary<string, object?> nested && depth < MaxErrorDepth) Fill(tree.Child(key), nested, depth + 1);
                else tree.Add(key, value as FieldError ?? InvalidValue);
            }
        }
    }

    const int MaxErrorDepth = 512;

    static string ErrorData(ApiException e)
    {
        var buffer = new System.Buffers.ArrayBufferWriter<byte>(128);
        using (var w = new System.Text.Json.Utf8JsonWriter(buffer, GoJsonEncoder.Options))
        {
            w.WriteStartObject();
            if (e.Tree is { } tree) tree.WriteContent(w);
            else if (e.Fields is { } fields)
                foreach (var (name, error) in fields.OrderBy(f => f.Key, StringComparer.Ordinal))
                    ErrorWriter.WriteField(w, name, error);
            w.WriteEndObject();
        }
        return System.Text.Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    /// <summary>
    /// PocketBase's <c>e.json</c> for a JavaScript value: goja's Export, then Go's json v2 encoder (Go's number and date
    /// formats, its cycle and depth checks). Go writes the status first, so a value it can't encode (NaN, an infinity, a
    /// function, a cycle, more than 10,000 levels) fails after the status went out, with json v2's error text and the
    /// value's JSON pointer, and the error answer is never written.
    /// </summary>
    static void Json(RequestEvent e, int status, object? data)
    {
        var json = GoJsonWriter.TryMarshal(data, GoFuncType, null, out var error);
        if (json is not null)
        {
            Wait(e.Json(status, w => w.WriteRawValue(json, skipInputValidation: true)));
            return;
        }
        if (!e.Response.HasStarted && string.IsNullOrEmpty(e.Response.ContentType)) e.Response.ContentType = "application/json";
        RequestEvent.WriteStatus(e.HttpContext, status);
        throw new InvalidOperationException(error);
    }

    // goja exports a function as a Go func, which json v2 refuses with no reason after the pointer.
    internal static string? GoFuncType(object v) => v is JsFunctionMarker ? "func(goja.FunctionCall) goja.Value" : null;

    // goja's ExportTo []byte: a byte slice (an ArrayBuffer or Uint8Array) as it is, an array element by element.
    static ReadOnlyMemory<byte> Bytes(object? data) => data switch
    {
        byte[] bytes => bytes,
        List<object?> list => list.Select(x => unchecked((byte)GoCast.ToInt64(x))).ToArray(),
        string s => System.Text.Encoding.UTF8.GetBytes(s),
        _ => Array.Empty<byte>(),
    };

    internal static string Format(double d) => d.ToString("R", CultureInfo.InvariantCulture);
}

/// <summary>A JavaScript middleware: the function's source, its priority and id (PocketBase's gojaHookHandler).</summary>
internal sealed record JsMiddleware(string SerializedFunc, int Priority, string Id);

/// <summary>A native route action or middleware function (a Go <c>func(*core.RequestEvent) error</c>), from <c>$apis.static</c>.</summary>
internal sealed record NativeHandler(Func<RequestEvent, Task> Func);

/// <summary>Something PocketBase's JavaScript API has that SmrutiBase doesn't support yet.</summary>
internal sealed class NotSupportedYetException(string name) : Exception(name + " is not supported by SmrutiBase yet");
