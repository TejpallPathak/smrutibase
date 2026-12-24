// QuickJS-ng linked statically into a Native AOT program, called through LibraryImport (no reflection).
// Modes: features | bench | pool | loop <n> <expression>. Each prints one JSON line.
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

var prelude = Shared.Js("prelude.js");
var hooks = Shared.Js("hooks.js");
var mode = args.Length > 0 ? args[0] : "features";

switch (mode)
{
    case "features":
    {
        using var vm = new Vm();
        vm.Eval(prelude);
        Shared.Line(("engine", "quickjs"), ("mode", mode), ("result", vm.EvalString(Shared.Js("features.js"))));
        break;
    }

    case "bench":
    {
        // Engine start with the prelude, and loading hooks.js from source into a fresh engine: medians of 200.
        var starts = new List<double>();
        var loads = new List<double>();
        for (var i = 0; i < 200; i++)
        {
            var sw = Stopwatch.StartNew();
            var vm = new Vm();
            vm.Eval(prelude);
            starts.Add(sw.Elapsed.TotalMicroseconds);
            sw.Restart();
            vm.Eval(hooks);
            loads.Add(sw.Elapsed.TotalMicroseconds);
            vm.Dispose();
        }
        // One hook call: a record and an event object made per call, the handler runs and calls e.next().
        using var engine = new Vm();
        engine.Eval(prelude);
        engine.Eval(hooks);
        var calls = new List<double>();
        for (var round = 0; round < 7; round++)
        {
            const int n = 20_000;
            var sw = Stopwatch.StartNew();
            for (var i = 0; i < n; i++) engine.CallHook(new Dictionary<string, string> { ["order_ref"] = " ab-cd-" + i + " " }, out _);
            calls.Add(sw.Elapsed.TotalMicroseconds / n);
        }
        engine.CallHook(new Dictionary<string, string> { ["order_ref"] = "   " }, out var thrown);
        Shared.Line(("engine", "quickjs"), ("mode", mode), ("startUs", Shared.Median(starts)), ("loadUs", Shared.Median(loads)),
            ("callUs", Shared.Median(calls)), ("nextCalls", engine.NextCalls), ("thrown", thrown));
        break;
    }

    case "pool":
    {
        // 15 engines with the hooks loaded (PocketBase's default pool size): QuickJS's own heap.
        var pool = new List<Vm>();
        long bytes = 0;
        for (var i = 0; i < 15; i++) { var vm = new Vm(); vm.Eval(prelude); vm.Eval(hooks); pool.Add(vm); bytes += vm.MallocSize(); }
        foreach (var vm in pool) vm.Dispose();
        Shared.Line(("engine", "quickjs"), ("mode", mode), ("engines", 15), ("bytes", bytes), ("what", "QuickJS heap (malloc_size)"));
        break;
    }

    case "loop":
    {
        var n = int.Parse(args[1]);
        var code = Shared.Loop(n, args[2]);
        using var vm = new Vm();
        var times = new List<double>();
        var last = "";
        for (var round = 0; round < 5; round++)
        {
            var sw = Stopwatch.StartNew();
            last = vm.EvalString(code);
            times.Add(sw.Elapsed.TotalMicroseconds / n);
        }
        Shared.Line(("engine", "quickjs"), ("mode", mode), ("expr", args[2]), ("us", Shared.Median(times)), ("last", last));
        break;
    }
}

/// <summary>QuickJS-ng's JSValue on 64-bit targets (no NaN boxing): a union and a tag.</summary>
[StructLayout(LayoutKind.Sequential)]
struct JSValue
{
    public ulong U;
    public long Tag;
    public static JSValue Undefined => new() { Tag = 3 };
    public readonly bool IsException => (int)Tag == 6;
}

[StructLayout(LayoutKind.Sequential)]
unsafe struct JSClassDef
{
    public byte* ClassName;
    public void* Finalizer, GcMark, Call, Exotic;
}

static unsafe partial class Q
{
    const string Lib = "quickjs";
    [LibraryImport(Lib)] public static partial nint JS_NewRuntime();
    [LibraryImport(Lib)] public static partial void JS_FreeRuntime(nint rt);
    [LibraryImport(Lib)] public static partial nint JS_NewContext(nint rt);
    [LibraryImport(Lib)] public static partial void JS_FreeContext(nint ctx);
    [LibraryImport(Lib)] public static partial JSValue JS_Eval(nint ctx, byte* input, nuint len, byte* filename, int flags);
    [LibraryImport(Lib)] public static partial JSValue JS_Call(nint ctx, JSValue func, JSValue thisVal, int argc, JSValue* argv);
    [LibraryImport(Lib)] public static partial void JS_FreeValue(nint ctx, JSValue v);
    [LibraryImport(Lib)] public static partial JSValue JS_DupValue(nint ctx, JSValue v);
    [LibraryImport(Lib)] public static partial JSValue JS_NewStringLen(nint ctx, byte* str, nuint len);
    [LibraryImport(Lib)] public static partial byte* JS_ToCStringLen2(nint ctx, nuint* plen, JSValue v, [MarshalAs(UnmanagedType.U1)] bool cesu8);
    [LibraryImport(Lib)] public static partial void JS_FreeCString(nint ctx, byte* p);
    [LibraryImport(Lib)] public static partial JSValue JS_NewObject(nint ctx);
    [LibraryImport(Lib)] public static partial JSValue JS_NewObjectProtoClass(nint ctx, JSValue proto, uint classId);
    [LibraryImport(Lib)] public static partial uint JS_NewClassID(nint rt, uint* pid);
    [LibraryImport(Lib)] public static partial int JS_NewClass(nint rt, uint id, JSClassDef* def);
    [LibraryImport(Lib)] public static partial int JS_SetOpaque(JSValue obj, void* opaque);
    [LibraryImport(Lib)] public static partial int JS_SetPropertyStr(nint ctx, JSValue obj, byte* prop, JSValue val);
    [LibraryImport(Lib)] public static partial JSValue JS_GetPropertyStr(nint ctx, JSValue obj, byte* prop);
    [LibraryImport(Lib)] public static partial JSValue JS_NewCFunction2(nint ctx, void* func, byte* name, int length, int cproto, int magic);
    [LibraryImport(Lib)] public static partial JSValue JS_GetException(nint ctx);
    [LibraryImport(Lib)] public static partial JSValue JS_GetGlobalObject(nint ctx);
    [LibraryImport(Lib)] public static partial int JS_ToInt32(nint ctx, int* res, JSValue v);
    [LibraryImport(Lib)] public static partial void JS_ComputeMemoryUsage(nint rt, long* usage);
}

/// <summary>One runtime and context, with onRecordCreateRequest, a Record class and next() as C callbacks.</summary>
sealed unsafe class Vm : IDisposable
{
    static uint _recordClass;
    static readonly Dictionary<nint, Vm> ByContext = [];
    readonly nint _rt, _ctx;
    readonly JSValue _proto, _next;
    JSValue _handler;
    bool _hasHandler;
    Dictionary<string, string>? _current;
    public int NextCalls;

    public Vm()
    {
        _rt = Q.JS_NewRuntime();
        _ctx = Q.JS_NewContext(_rt);
        ByContext[_ctx] = this;
        fixed (uint* p = &_recordClass) Q.JS_NewClassID(_rt, p);
        fixed (byte* name = "Record"u8)
        {
            var def = new JSClassDef { ClassName = name };
            Q.JS_NewClass(_rt, _recordClass, &def);
        }
        _proto = Q.JS_NewObject(_ctx);
        SetFn(_proto, "getString"u8, &GetString, 1);
        SetFn(_proto, "set"u8, &Set, 2);
        _next = NewFn("next"u8, &Next, 0);
        var global = Q.JS_GetGlobalObject(_ctx);
        SetFn(global, "onRecordCreateRequest"u8, &Register, 2);
        Q.JS_FreeValue(_ctx, global);
    }

    JSValue NewFn(ReadOnlySpan<byte> name, delegate* unmanaged<nint, JSValue, int, JSValue*, JSValue> f, int length)
    {
        fixed (byte* n = name) return Q.JS_NewCFunction2(_ctx, f, n, length, 0, 0);
    }

    void SetFn(JSValue obj, ReadOnlySpan<byte> name, delegate* unmanaged<nint, JSValue, int, JSValue*, JSValue> f, int length)
    {
        var fn = NewFn(name, f, length);
        fixed (byte* n = name) Q.JS_SetPropertyStr(_ctx, obj, n, fn);
    }

    public void Eval(string code)
    {
        var r = EvalRaw(code);
        if (r.IsException) throw new InvalidOperationException(ErrorText());
        Q.JS_FreeValue(_ctx, r);
    }

    public string EvalString(string code)
    {
        var r = EvalRaw(code);
        if (r.IsException) return "ERR " + ErrorText();
        var s = ToStr(_ctx, r);
        Q.JS_FreeValue(_ctx, r);
        return s;
    }

    JSValue EvalRaw(string code)
    {
        var bytes = Encoding.UTF8.GetBytes(code + "\0");
        fixed (byte* p = bytes)
        fixed (byte* f = "hooks.js"u8)
            return Q.JS_Eval(_ctx, p, (nuint)(bytes.Length - 1), f, 0);
    }

    public void CallHook(Dictionary<string, string> data, out string thrown)
    {
        _current = data;
        var rec = Q.JS_NewObjectProtoClass(_ctx, _proto, _recordClass);
        Q.JS_SetOpaque(rec, (void*)1);
        var ev = Q.JS_NewObject(_ctx);
        fixed (byte* r = "record"u8) Q.JS_SetPropertyStr(_ctx, ev, r, rec);
        fixed (byte* n = "next"u8) Q.JS_SetPropertyStr(_ctx, ev, n, Q.JS_DupValue(_ctx, _next));
        var result = Q.JS_Call(_ctx, _handler, JSValue.Undefined, 1, &ev);
        thrown = "nothing thrown";
        if (result.IsException) thrown = ErrorText();
        else Q.JS_FreeValue(_ctx, result);
        Q.JS_FreeValue(_ctx, ev);
        _current = null;
    }

    string ErrorText()
    {
        var err = Q.JS_GetException(_ctx);
        JSValue status, message;
        fixed (byte* s = "status"u8) status = Q.JS_GetPropertyStr(_ctx, err, s);
        fixed (byte* m = "message"u8) message = Q.JS_GetPropertyStr(_ctx, err, m);
        int code;
        Q.JS_ToInt32(_ctx, &code, status);
        var text = $"{code} {ToStr(_ctx, message)}";
        Q.JS_FreeValue(_ctx, status);
        Q.JS_FreeValue(_ctx, message);
        Q.JS_FreeValue(_ctx, err);
        return text;
    }

    public long MallocSize()
    {
        var usage = stackalloc long[64];
        Q.JS_ComputeMemoryUsage(_rt, usage);
        return usage[0];
    }

    static string ToStr(nint ctx, JSValue v)
    {
        nuint len;
        var p = Q.JS_ToCStringLen2(ctx, &len, v, false);
        if (p == null) return "";
        var s = Encoding.UTF8.GetString(p, (int)len);
        Q.JS_FreeCString(ctx, p);
        return s;
    }

    static JSValue NewStr(nint ctx, string s)
    {
        var bytes = Encoding.UTF8.GetBytes(s);
        fixed (byte* p = bytes) return Q.JS_NewStringLen(ctx, p, (nuint)bytes.Length);
    }

    [UnmanagedCallersOnly]
    static JSValue Register(nint ctx, JSValue thisVal, int argc, JSValue* argv)
    {
        var vm = ByContext[ctx];
        vm._handler = Q.JS_DupValue(ctx, argv[0]);
        vm._hasHandler = true;
        return JSValue.Undefined;
    }

    [UnmanagedCallersOnly]
    static JSValue GetString(nint ctx, JSValue thisVal, int argc, JSValue* argv)
    {
        var vm = ByContext[ctx];
        return NewStr(ctx, vm._current!.TryGetValue(ToStr(ctx, argv[0]), out var v) ? v : "");
    }

    [UnmanagedCallersOnly]
    static JSValue Set(nint ctx, JSValue thisVal, int argc, JSValue* argv)
    {
        ByContext[ctx]._current![ToStr(ctx, argv[0])] = ToStr(ctx, argv[1]);
        return JSValue.Undefined;
    }

    [UnmanagedCallersOnly]
    static JSValue Next(nint ctx, JSValue thisVal, int argc, JSValue* argv)
    {
        ByContext[ctx].NextCalls++;
        return JSValue.Undefined;
    }

    public void Dispose()
    {
        if (_hasHandler) Q.JS_FreeValue(_ctx, _handler);
        Q.JS_FreeValue(_ctx, _next);
        Q.JS_FreeValue(_ctx, _proto);
        ByContext.Remove(_ctx);
        Q.JS_FreeContext(_ctx);
        Q.JS_FreeRuntime(_rt);
    }
}
