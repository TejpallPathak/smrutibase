// Jint under Native AOT, with host objects built from ClrFunction delegates (no CLR reflection).
// Modes: features | bench | pool | loop <n> <expression>. Each prints one JSON line.
using System.Diagnostics;
using Jint;
using Jint.Native;
using Jint.Native.Object;
using Jint.Runtime;
using Jint.Runtime.Descriptors;
using Jint.Runtime.Interop;

var prelude = Shared.Js("prelude.js");
var hooks = Shared.Js("hooks.js");
var mode = args.Length > 0 ? args[0] : "features";

Engine NewEngine(List<JsValue> handlers)
{
    var engine = new Engine(o => o.LimitRecursion(512));
    engine.SetValue("onRecordCreateRequest", new ClrFunction(engine, "onRecordCreateRequest", (_, a) => { handlers.Add(a[0]); return JsValue.Undefined; }));
    engine.Execute(prelude);
    return engine;
}

switch (mode)
{
    case "features":
        Shared.Line(("engine", "jint"), ("mode", mode), ("result", NewEngine([]).Evaluate(Shared.Js("features.js")).AsString()));
        break;

    case "bench":
    {
        // Engine start with the prelude, and loading hooks.js from source into a fresh engine: medians of 200.
        var starts = new List<double>();
        var loads = new List<double>();
        for (var i = 0; i < 200; i++)
        {
            var sw = Stopwatch.StartNew();
            var eng = NewEngine([]);
            starts.Add(sw.Elapsed.TotalMicroseconds);
            sw.Restart();
            eng.Execute(hooks);
            loads.Add(sw.Elapsed.TotalMicroseconds);
        }
        // One hook call: a record and an event object made per call, the handler runs and calls e.next().
        var handlers = new List<JsValue>();
        var engine = NewEngine(handlers);
        engine.Execute(hooks);
        var proto = new JsObject(engine);
        void Method(string name, Func<RecordObj, JsValue[], JsValue> f) =>
            proto.FastSetProperty(name, new PropertyDescriptor(new ClrFunction(engine, name, (t, a) => f((RecordObj)t, a)), true, false, true));
        Method("getString", (r, a) => new JsString(r.Data.TryGetValue(a[0].AsString(), out var v) ? v : ""));
        Method("set", (r, a) => { r.Data[a[0].AsString()] = a[1].ToString(); return JsValue.Undefined; });
        var nextCalls = 0;
        var next = new ClrFunction(engine, "next", (_, _) => { nextCalls++; return JsValue.Undefined; });
        JsValue Event(string orderRef)
        {
            var rec = new RecordObj(engine, proto);
            rec.Data["order_ref"] = orderRef;
            var ev = new JsObject(engine);
            ev.FastSetProperty("record", new PropertyDescriptor(rec, true, true, true));
            ev.FastSetProperty("next", new PropertyDescriptor(next, true, false, true));
            return ev;
        }
        var calls = new List<double>();
        for (var round = 0; round < 7; round++)
        {
            const int n = 20_000;
            var sw = Stopwatch.StartNew();
            for (var i = 0; i < n; i++) engine.Invoke(handlers[0], Event(" ab-cd-" + i + " "));
            calls.Add(sw.Elapsed.TotalMicroseconds / n);
        }
        // A thrown API error reaches C# with its status and message.
        string thrown;
        try { engine.Invoke(handlers[0], Event("   ")); thrown = "nothing thrown"; }
        catch (JavaScriptException ex) { var err = ex.Error.AsObject(); thrown = $"{err.Get("status")} {err.Get("message")}"; }
        Shared.Line(("engine", "jint"), ("mode", mode), ("startUs", Shared.Median(starts)), ("loadUs", Shared.Median(loads)),
            ("callUs", Shared.Median(calls)), ("nextCalls", nextCalls), ("thrown", thrown));
        break;
    }

    case "pool":
    {
        // 15 engines with the hooks loaded (PocketBase's default pool size): growth of the managed heap.
        var before = GC.GetTotalMemory(true);
        var pool = new List<Engine>();
        for (var i = 0; i < 15; i++) { var eng = NewEngine([]); eng.Execute(hooks); pool.Add(eng); }
        var after = GC.GetTotalMemory(true);
        GC.KeepAlive(pool);
        Shared.Line(("engine", "jint"), ("mode", mode), ("engines", 15), ("bytes", after - before), ("what", "managed heap growth"));
        break;
    }

    case "loop":
    {
        var n = int.Parse(args[1]);
        var code = Shared.Loop(n, args[2]);
        var engine = new Engine();
        var times = new List<double>();
        var last = "";
        for (var round = 0; round < 5; round++)
        {
            var sw = Stopwatch.StartNew();
            last = engine.Evaluate(code).AsString();
            times.Add(sw.Elapsed.TotalMicroseconds / n);
        }
        Shared.Line(("engine", "jint"), ("mode", mode), ("expr", args[2]), ("us", Shared.Median(times)), ("last", last));
        break;
    }
}

/// <summary>A record: data in C#, methods on one shared prototype.</summary>
sealed class RecordObj(Engine engine, ObjectInstance proto) : ObjectInstance(engine)
{
    public Dictionary<string, string> Data { get; } = [];
    protected override ObjectInstance? GetPrototypeOf() => proto;
}
