using SmrutiBase.Jsvm.Binds;
using SmrutiBase.Jsvm.QuickJs;
using SmrutiBase.Jsvm.Runtime;

namespace SmrutiBase.Jsvm;

// The loader's functions: PocketBase's hooksBinds, cronBinds and routerBinds.
public sealed partial class JsvmPlugin
{
    // PocketBase's App interface has 84 On* hooks; hooksBinds binds every one but OnServe, under FieldMapper's name.
    // Hooks without tags in PocketBase are called through reflection with the given tags, so tags make it panic.
    internal static IEnumerable<HookPoint> HookTable()
    {
        return
        [
            HookPoint.Plain("onBootstrap", a => a.OnBootstrap()),
            HookPoint.Plain("onBootstrapClear", a => a.OnBootstrapClear()),
            HookPoint.Plain("onTerminate", a => a.OnTerminate()),
            HookPoint.Plain("onBackupCreate", a => a.OnBackupCreate()),
            HookPoint.Plain("onBackupRestore", a => a.OnBackupRestore()),
            HookPoint.WithTags("onModelValidate", (a, t) => a.OnModelValidate(t)),
            HookPoint.WithTags("onModelCreate", (a, t) => a.OnModelCreate(t)),
            HookPoint.WithTags("onModelCreateExecute", (a, t) => a.OnModelCreateExecute(t)),
            HookPoint.WithTags("onModelAfterCreateSuccess", (a, t) => a.OnModelAfterCreateSuccess(t)),
            HookPoint.WithTags("onModelAfterCreateError", (a, t) => a.OnModelAfterCreateError(t)),
            HookPoint.WithTags("onModelUpdate", (a, t) => a.OnModelUpdate(t)),
            HookPoint.WithTags("onModelUpdateExecute", (a, t) => a.OnModelUpdateExecute(t)),
            HookPoint.WithTags("onModelAfterUpdateSuccess", (a, t) => a.OnModelAfterUpdateSuccess(t)),
            HookPoint.WithTags("onModelAfterUpdateError", (a, t) => a.OnModelAfterUpdateError(t)),
            HookPoint.WithTags("onModelDelete", (a, t) => a.OnModelDelete(t)),
            HookPoint.WithTags("onModelDeleteExecute", (a, t) => a.OnModelDeleteExecute(t)),
            HookPoint.WithTags("onModelAfterDeleteSuccess", (a, t) => a.OnModelAfterDeleteSuccess(t)),
            HookPoint.WithTags("onModelAfterDeleteError", (a, t) => a.OnModelAfterDeleteError(t)),
            HookPoint.WithTags("onRecordEnrich", (a, t) => a.OnRecordEnrich(t)),
            HookPoint.WithTags("onRecordValidate", (a, t) => a.OnRecordValidate(t)),
            HookPoint.WithTags("onRecordCreate", (a, t) => a.OnRecordCreate(t)),
            HookPoint.WithTags("onRecordCreateExecute", (a, t) => a.OnRecordCreateExecute(t)),
            HookPoint.WithTags("onRecordAfterCreateSuccess", (a, t) => a.OnRecordAfterCreateSuccess(t)),
            HookPoint.WithTags("onRecordAfterCreateError", (a, t) => a.OnRecordAfterCreateError(t)),
            HookPoint.WithTags("onRecordUpdate", (a, t) => a.OnRecordUpdate(t)),
            HookPoint.WithTags("onRecordUpdateExecute", (a, t) => a.OnRecordUpdateExecute(t)),
            HookPoint.WithTags("onRecordAfterUpdateSuccess", (a, t) => a.OnRecordAfterUpdateSuccess(t)),
            HookPoint.WithTags("onRecordAfterUpdateError", (a, t) => a.OnRecordAfterUpdateError(t)),
            HookPoint.WithTags("onRecordDelete", (a, t) => a.OnRecordDelete(t)),
            HookPoint.WithTags("onRecordDeleteExecute", (a, t) => a.OnRecordDeleteExecute(t)),
            HookPoint.WithTags("onRecordAfterDeleteSuccess", (a, t) => a.OnRecordAfterDeleteSuccess(t)),
            HookPoint.WithTags("onRecordAfterDeleteError", (a, t) => a.OnRecordAfterDeleteError(t)),
            HookPoint.WithTags("onCollectionValidate", (a, t) => a.OnCollectionValidate(t)),
            HookPoint.WithTags("onCollectionCreate", (a, t) => a.OnCollectionCreate(t)),
            HookPoint.WithTags("onCollectionCreateExecute", (a, t) => a.OnCollectionCreateExecute(t)),
            HookPoint.WithTags("onCollectionAfterCreateSuccess", (a, t) => a.OnCollectionAfterCreateSuccess(t)),
            HookPoint.WithTags("onCollectionAfterCreateError", (a, t) => a.OnCollectionAfterCreateError(t)),
            HookPoint.WithTags("onCollectionUpdate", (a, t) => a.OnCollectionUpdate(t)),
            HookPoint.WithTags("onCollectionUpdateExecute", (a, t) => a.OnCollectionUpdateExecute(t)),
            HookPoint.WithTags("onCollectionAfterUpdateSuccess", (a, t) => a.OnCollectionAfterUpdateSuccess(t)),
            HookPoint.WithTags("onCollectionAfterUpdateError", (a, t) => a.OnCollectionAfterUpdateError(t)),
            HookPoint.WithTags("onCollectionDelete", (a, t) => a.OnCollectionDelete(t)),
            HookPoint.WithTags("onCollectionDeleteExecute", (a, t) => a.OnCollectionDeleteExecute(t)),
            HookPoint.WithTags("onCollectionAfterDeleteSuccess", (a, t) => a.OnCollectionAfterDeleteSuccess(t)),
            HookPoint.WithTags("onCollectionAfterDeleteError", (a, t) => a.OnCollectionAfterDeleteError(t)),
            HookPoint.Plain("onMailerSend", a => a.OnMailerSend()),
            HookPoint.WithTags("onMailerRecordAuthAlertSend", (a, t) => a.OnMailerRecordAuthAlertSend(t)),
            HookPoint.WithTags("onMailerRecordPasswordResetSend", (a, t) => a.OnMailerRecordPasswordResetSend(t)),
            HookPoint.WithTags("onMailerRecordVerificationSend", (a, t) => a.OnMailerRecordVerificationSend(t)),
            HookPoint.WithTags("onMailerRecordEmailChangeSend", (a, t) => a.OnMailerRecordEmailChangeSend(t)),
            HookPoint.WithTags("onMailerRecordOTPSend", (a, t) => a.OnMailerRecordOTPSend(t)),
            HookPoint.Plain("onRealtimeConnectRequest", a => a.OnRealtimeConnectRequest()),
            HookPoint.Plain("onRealtimeMessageSend", a => a.OnRealtimeMessageSend()),
            HookPoint.Plain("onRealtimeSubscribeRequest", a => a.OnRealtimeSubscribeRequest()),
            HookPoint.Plain("onSettingsListRequest", a => a.OnSettingsListRequest()),
            HookPoint.Plain("onSettingsUpdateRequest", a => a.OnSettingsUpdateRequest()),
            HookPoint.Plain("onSettingsReload", a => a.OnSettingsReload()),
            HookPoint.WithTags("onFileDownloadRequest", (a, t) => a.OnFileDownloadRequest(t)),
            HookPoint.WithTags("onFileTokenRequest", (a, t) => a.OnFileTokenRequest(t)),
            HookPoint.WithTags("onRecordAuthRequest", (a, t) => a.OnRecordAuthRequest(t)),
            HookPoint.WithTags("onRecordAuthWithPasswordRequest", (a, t) => a.OnRecordAuthWithPasswordRequest(t)),
            HookPoint.WithTags("onRecordAuthWithOAuth2Request", (a, t) => a.OnRecordAuthWithOAuth2Request(t)),
            HookPoint.WithTags("onRecordAuthRefreshRequest", (a, t) => a.OnRecordAuthRefreshRequest(t)),
            HookPoint.WithTags("onRecordRequestPasswordResetRequest", (a, t) => a.OnRecordRequestPasswordResetRequest(t)),
            HookPoint.WithTags("onRecordConfirmPasswordResetRequest", (a, t) => a.OnRecordConfirmPasswordResetRequest(t)),
            HookPoint.WithTags("onRecordRequestVerificationRequest", (a, t) => a.OnRecordRequestVerificationRequest(t)),
            HookPoint.WithTags("onRecordConfirmVerificationRequest", (a, t) => a.OnRecordConfirmVerificationRequest(t)),
            HookPoint.WithTags("onRecordRequestEmailChangeRequest", (a, t) => a.OnRecordRequestEmailChangeRequest(t)),
            HookPoint.WithTags("onRecordConfirmEmailChangeRequest", (a, t) => a.OnRecordConfirmEmailChangeRequest(t)),
            HookPoint.WithTags("onRecordRequestOTPRequest", (a, t) => a.OnRecordRequestOTPRequest(t)),
            HookPoint.WithTags("onRecordAuthWithOTPRequest", (a, t) => a.OnRecordAuthWithOTPRequest(t)),
            HookPoint.WithTags("onRecordsListRequest", (a, t) => a.OnRecordsListRequest(t)),
            HookPoint.WithTags("onRecordViewRequest", (a, t) => a.OnRecordViewRequest(t)),
            HookPoint.WithTags("onRecordCreateRequest", (a, t) => a.OnRecordCreateRequest(t)),
            HookPoint.WithTags("onRecordUpdateRequest", (a, t) => a.OnRecordUpdateRequest(t)),
            HookPoint.WithTags("onRecordDeleteRequest", (a, t) => a.OnRecordDeleteRequest(t)),
            HookPoint.Plain("onCollectionsListRequest", a => a.OnCollectionsListRequest()),
            HookPoint.Plain("onCollectionViewRequest", a => a.OnCollectionViewRequest()),
            HookPoint.Plain("onCollectionCreateRequest", a => a.OnCollectionCreateRequest()),
            HookPoint.Plain("onCollectionUpdateRequest", a => a.OnCollectionUpdateRequest()),
            HookPoint.Plain("onCollectionDeleteRequest", a => a.OnCollectionDeleteRequest()),
            HookPoint.Plain("onCollectionsImportRequest", a => a.OnCollectionsImportRequest()),
            HookPoint.Plain("onBatchRequest", a => a.OnBatchRequest()),
        ];
    }

    /// <summary>The number of hook functions the loader gets (PocketBase's 84 hooks less OnServe).</summary>
    internal static int HookFunctionCount => HookTable().Count();

    void HooksBinds(JsRuntime loader, VmPool executors)
    {
        // A handler's program: it overwrites the global $app with the hook's own app for the run.
        Func<HookEvent, Task> Handler(JsVm vm, string function)
        {
            var callback = "function(e) { $app = e.app; return (" + function + ").call(undefined, e) }";
            var program = Compile(JsRuntime.Of(vm), "{(" + callback + ").apply(undefined, __args)}");
            return e =>
            {
                RunHandler(executors, program, e, null, _app);
                return Task.CompletedTask;
            };
        }

        foreach (var point in HookTable())
        {
            loader.SetFunction(point.Name, 1, (vm, _, args) => Loader(vm, args, (vm, args) =>
            {
                var call = new JsCall(vm, default, args);
                var handler = Handler(vm, call.String(0));
                var tags = call.Strings(1);
                if (tags.Length > 0 && !point.Tagged) throw new JsPanic("reflect: Call with too many input arguments");
                point.Bind(_app, tags, handler, "", 0);
                return JSValue.Undefined;
            }));
        }

        // $app.onX(...).bindFunc(fn), also from a handler
        loader.Handler = Handler;
        var oldFactory = executors.Factory;
        executors.Factory = () =>
        {
            var rt = oldFactory();
            rt.Handler = Handler;
            return rt;
        };
        foreach (var rt in executors.Pooled) rt.Handler = Handler;
    }

    void CronBinds(JsRuntime loader, VmPool executors)
    {
        JSValue CronAdd(JsVm vm, JSValue _, ReadOnlySpan<JSValue> args)
        {
            var call = new JsCall(vm, default, args);
            var jobId = call.String(0);
            var cronExpr = call.String(1);
            var handler = call.String(2);
            return Loader(vm, () =>
            {
                var program = Compile(JsRuntime.Of(vm), "{(" + handler + ").apply(undefined)}");
                try
                {
                    _app.Cron().Add(jobId, cronExpr, () =>
                    {
                        try
                        {
                            executors.Run(rt =>
                            {
                                rt.Vm.Free(rt.Run(program));
                                return 0;
                            });
                        }
                        catch (Exception ex)
                        {
                            _app.Logger().Error("[cronAdd] failed to execute cron job", "jobId", jobId, "error", ErrorText(ex));
                        }
                    });
                }
                catch (ArgumentException ex)
                {
                    throw new JsPanic("[cronAdd] failed to register cron job " + jobId + ": " + ex.Message);
                }
                return JSValue.Undefined;
            });
        }

        JSValue CronRemove(JsVm vm, JSValue _, ReadOnlySpan<JSValue> args)
        {
            _app.Cron().Remove(JsConvert.String(vm, JsVm.Arg(args, 0)));
            return JSValue.Undefined;
        }

        // A function that runs once the call that gave it ended ($app.cron().add, txInfo().onComplete in a handler):
        // from its source text, in a free VM.
        Action<object?[]> Background(JsVm vm, string function)
        {
            var program = Compile(JsRuntime.Of(vm), "{(" + function + ").apply(undefined, __args)}");
            return args =>
            {
                try
                {
                    executors.Run(rt =>
                    {
                        rt.SetGlobal("__args", rt.Vm.ToJs(args.ToList()));
                        try
                        {
                            rt.Vm.Free(rt.Run(program));
                        }
                        finally
                        {
                            rt.SetGlobal("__args", JSValue.Undefined);
                        }
                        return 0;
                    });
                }
                catch (Exception ex)
                {
                    _app.Logger().Error("failed to execute a background function", "error", ErrorText(ex));
                }
            };
        }

        loader.SetFunction("cronAdd", 3, CronAdd);
        loader.SetFunction("cronRemove", 1, CronRemove);
        loader.Background = Background;

        // Also in the executors, so handlers can add and remove jobs.
        var oldFactory = executors.Factory;
        executors.Factory = () =>
        {
            var rt = oldFactory();
            rt.SetFunction("cronAdd", 3, CronAdd);
            rt.SetFunction("cronRemove", 1, CronRemove);
            rt.Background = Background;
            return rt;
        };
        foreach (var rt in executors.Pooled)
        {
            rt.SetFunction("cronAdd", 3, CronAdd);
            rt.SetFunction("cronRemove", 1, CronRemove);
            rt.Background = Background;
        }
    }

    void RouterBinds(JsRuntime loader, VmPool executors)
    {
        loader.SetFunction("routerAdd", 3, (vm, _, args) => Loader(vm, args, (vm, args) =>
        {
            var call = new JsCall(vm, default, args);
            var method = call.String(0);
            var path = call.String(1);
            List<HookHandler<RequestEvent>> middlewares;
            try
            {
                middlewares = WrapMiddlewares(loader, executors, args.Length > 3 ? args[3..] : []);
            }
            catch (JsvmBindException ex)
            {
                throw new JsPanic("[routerAdd] failed to wrap middlewares: " + ex.Message);
            }
            Func<RequestEvent, Task> handler;
            try
            {
                handler = WrapHandlerFunc(loader, executors, args.Length > 2 ? args[2] : null);
            }
            catch (JsvmBindException ex)
            {
                throw new JsPanic("[routerAdd] failed to wrap handler: " + ex.Message);
            }
            _app.OnServe().BindFunc(e =>
            {
                e.Router.Route(method.ToUpperInvariant(), path, handler).Bind([.. middlewares]);
                return e.Next();
            });
            return JSValue.Undefined;
        }));

        loader.SetFunction("routerUse", 0, (vm, _, args) => Loader(vm, args, (vm, args) =>
        {
            List<HookHandler<RequestEvent>> middlewares;
            try
            {
                middlewares = WrapMiddlewares(loader, executors, args);
            }
            catch (JsvmBindException ex)
            {
                throw new JsPanic("[routerUse] failed to wrap middlewares: " + ex.Message);
            }
            _app.OnServe().BindFunc(e =>
            {
                e.Router.Bind([.. middlewares]);
                return e.Next();
            });
            return JSValue.Undefined;
        }));
    }

    sealed class JsvmBindException(string message) : Exception(message);

    // PocketBase's wrapHandlerFunc: a native function as it is; a JavaScript function or its source text as a program
    // that runs in the executors with $app set to the event's app.
    Func<RequestEvent, Task> WrapHandlerFunc(JsRuntime loader, VmPool executors, JSValue? handler)
    {
        if (handler is not { } h) throw new JsvmBindException("handler must be non-nil");
        var vm = loader.Vm;
        if (vm.GetHost(h) is NativeHandler native) return native.Func;
        if (!vm.IsFunction(h) && !h.IsString) throw new JsvmBindException("unsupported goja handler type");
        var program = Compile(loader, "{(" + vm.ToNetString(h) + ").apply(undefined, __args)}");
        return e =>
        {
            RunHandler(executors, program, e, e.App, e.App);
            return Task.CompletedTask;
        };
    }

    // PocketBase's wrapMiddlewares: native handlers and functions as they are; a Middleware(fn, priority, id), a
    // JavaScript function or its source text as a program run in the executors.
    List<HookHandler<RequestEvent>> WrapMiddlewares(JsRuntime loader, VmPool executors, ReadOnlySpan<JSValue> raw)
    {
        var vm = loader.Vm;
        var result = new List<HookHandler<RequestEvent>>(raw.Length);
        foreach (var m in raw)
        {
            switch (vm.GetHost(m))
            {
                case HookHandler<RequestEvent> handler:
                    result.Add(handler);
                    continue;
                case NativeHandler native:
                    result.Add(new HookHandler<RequestEvent> { Func = native.Func });
                    continue;
                case JsMiddleware js:
                    if (js.SerializedFunc.Length == 0) throw new JsvmBindException("missing or invalid Middleware function");
                    result.Add(new HookHandler<RequestEvent>
                    {
                        Id = js.Id,
                        Priority = js.Priority,
                        Func = Middleware(Compile(loader, "{(" + js.SerializedFunc + ").apply(undefined, __args)}")),
                    });
                    continue;
            }
            if (!vm.IsFunction(m) && !m.IsString) throw new JsvmBindException("unsupported goja middleware type");
            result.Add(new HookHandler<RequestEvent> { Func = Middleware(Compile(loader, "{(" + vm.ToNetString(m) + ").apply(undefined, __args)}")) });
        }
        return result;

        Func<RequestEvent, Task> Middleware(JsProgram program) => e =>
        {
            RunHandler(executors, program, e, e.App, e.App);
            return Task.CompletedTask;
        };
    }
}
