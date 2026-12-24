using System.Collections;
using System.Text;
using SmrutiBase.Jsvm.QuickJs;

namespace SmrutiBase.Jsvm.Runtime;

/// <summary>
/// The Node.js core modules PocketBase enables in every JavaScript VM, ported from goja_nodejs (the version PocketBase
/// 0.43 pins): <c>util</c> (only <c>format</c>), <c>console</c> (log, info and debug to stdout, warn and error to
/// stderr, each line with Go's log prefix), <c>process</c> (only <c>env</c>) and <c>buffer</c> (<see cref="BufferModule"/>).
/// </summary>
internal static class NodeModules
{
    public static void Register(RequireRegistry registry)
    {
        BufferModule.Register(registry);
        registry.RegisterCoreModule("util", (rt, module) =>
        {
            var exports = rt.Vm.Get(module, "exports");
            try
            {
                rt.Vm.Set(exports, "format", rt.Vm.NewFunction("format", 0, (vm, _, args) => vm.NewString(Format(vm, args))));
            }
            finally
            {
                rt.Vm.Free(exports);
            }
        });
        registry.RegisterCoreModule("console", (rt, module) =>
        {
            var vm = rt.Vm;
            var util = rt.Item("console.util", () => new UtilHolder());
            // goja_nodejs's console keeps the util module object and calls its format each time.
            util.Value = RequireCore(rt, "util");
            var exports = vm.Get(module, "exports");
            try
            {
                vm.Set(exports, "log", Logger(rt, util, toStderr: false));
                vm.Set(exports, "error", Logger(rt, util, toStderr: true));
                vm.Set(exports, "warn", Logger(rt, util, toStderr: true));
                vm.Set(exports, "info", Logger(rt, util, toStderr: false));
                vm.Set(exports, "debug", Logger(rt, util, toStderr: false));
            }
            finally
            {
                vm.Free(exports);
            }
        });
        registry.RegisterCoreModule("process", (rt, module) =>
        {
            var vm = rt.Vm;
            var env = vm.NewObject();
            try
            {
                foreach (DictionaryEntry e in Environment.GetEnvironmentVariables())
                    vm.Set(env, (string)e.Key, vm.NewString((string?)e.Value ?? ""));
            }
            catch
            {
                vm.Free(env);
                throw;
            }
            var exports = vm.Get(module, "exports");
            try
            {
                vm.Set(exports, "env", env);
            }
            finally
            {
                vm.Free(exports);
            }
        });
    }

    /// <summary>goja_nodejs's <c>console.Enable</c> and <c>process.Enable</c>: the globals from the core modules.</summary>
    public static void Enable(JsRuntime rt)
    {
        rt.SetGlobal("console", RequireCore(rt, "console"));
        rt.SetGlobal("process", RequireCore(rt, "process"));
        BufferModule.Enable(rt);
    }

    // require.Require(runtime, name): the global require function called with the name (owned exports).
    internal static JSValue RequireCore(JsRuntime rt, string name)
    {
        var require = rt.GetGlobal("require");
        var arg = rt.Vm.NewString(name);
        try
        {
            if (!rt.Vm.IsFunction(require))
                throw new JsErrorException(JsErrorKind.TypeError, "Please enable require for this runtime using new(require.Registry).Enable(runtime)");
            return rt.Vm.Call(require, JSValue.Undefined, arg);
        }
        finally
        {
            rt.Vm.Free(arg);
            rt.Vm.Free(require);
        }
    }

    sealed class UtilHolder : IDisposable
    {
        public JSValue Value = JSValue.Undefined;
        public JsVm? Vm;
        public void Dispose() => Vm?.Free(Value);
    }

    static JSValue Logger(JsRuntime rt, UtilHolder util, bool toStderr)
    {
        util.Vm = rt.Vm;
        return rt.Vm.NewFunction("", 0, (vm, _, args) =>
        {
            var format = vm.Get(util.Value, "format");
            try
            {
                if (!vm.IsFunction(format)) throw new JsErrorException(JsErrorKind.TypeError, "util.format is not a function");
                var ret = vm.Call(format, util.Value, args);
                string text;
                try
                {
                    text = vm.ToNetString(ret);
                }
                finally
                {
                    vm.Free(ret);
                }
                GoLog.Print(toStderr ? Console.Error : Console.Out, text);
                return JSValue.Undefined;
            }
            finally
            {
                vm.Free(format);
            }
        });
    }

    /// <summary>
    /// goja_nodejs's <c>util.format</c>: %s (String), %d (Number), %j (JSON.stringify) and %% in the first argument's
    /// text; an unknown verb, or a verb with no argument left, is written as it is; the arguments left over follow,
    /// each after a space. A '%' at the very end is dropped, as goja_nodejs drops it.
    /// </summary>
    public static string Format(JsVm vm, ReadOnlySpan<JSValue> call)
    {
        var b = new StringBuilder();
        var f = call.Length > 0 && !call[0].IsUndefined ? vm.ToNetString(call[0]) : "";
        var args = call.Length > 0 ? call[1..] : [];
        var pct = false;
        var argNum = 0;
        foreach (var rune in f.EnumerateRunes())
        {
            if (pct)
            {
                if (argNum < args.Length)
                {
                    if (FormatOne(vm, rune, args[argNum], b)) argNum++;
                }
                else b.Append('%').Append(rune.ToString());
                pct = false;
            }
            else if (rune.Value == '%') pct = true;
            else b.Append(rune.ToString());
        }
        for (var i = argNum; i < args.Length; i++) b.Append(' ').Append(vm.ToNetString(args[i]));
        return b.ToString();
    }

    static bool FormatOne(JsVm vm, Rune f, JSValue val, StringBuilder w)
    {
        switch (f.Value)
        {
            case 's':
                w.Append(vm.ToNetString(val));
                return true;
            case 'd':
                var n = JSValue.Number(vm.ToNumber(val));
                w.Append(vm.ToNetString(n));
                return true;
            case 'j':
                // JSON.stringify(val); undefined (a function, undefined itself) is written as "undefined".
                var json = vm.Get(vm.Global, "JSON");
                try
                {
                    if (!json.IsObject) return true;
                    var stringify = vm.Get(json, "stringify");
                    try
                    {
                        if (!vm.IsFunction(stringify)) return true;
                        var res = vm.Call(stringify, json, val);
                        try
                        {
                            w.Append(vm.ToNetString(res));
                        }
                        finally
                        {
                            vm.Free(res);
                        }
                    }
                    finally
                    {
                        vm.Free(stringify);
                    }
                }
                finally
                {
                    vm.Free(json);
                }
                return true;
            case '%':
                w.Append('%');
                return false;
            default:
                w.Append('%').Append(f.ToString());
                return false;
        }
    }
}

/// <summary>Go's <c>log.Print</c> with the standard flags: the local date and time, a space, the text, a new line if it lacks one.</summary>
internal static class GoLog
{
    public static void Print(TextWriter w, string text) =>
        w.Write(SmrutiApp.GoLogTime() + " " + text + (text.EndsWith('\n') ? "" : "\n"));
}
