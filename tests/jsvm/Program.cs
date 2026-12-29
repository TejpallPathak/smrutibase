// Checks SmrutiBase's QuickJS-ng binding layer (src/SmrutiBase.Jsvm/QuickJs) in a Native AOT program, on whatever OS
// and CPU it runs on. Usage (through tests/jsvm/jsvm.mjs): jsvm-check [--expect-version=0.18.0]
// Prints one line per failure, a table of the stack limits it measured, and "jsvm: all checks passed (N checks)".
using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using SmrutiBase;
using SmrutiBase.Jsvm.Binds;
using SmrutiBase.Jsvm.QuickJs;
using SmrutiBase.Jsvm.Runtime;

Console.OutputEncoding = System.Text.Encoding.UTF8;
var expectVersion = args.FirstOrDefault(a => a.StartsWith("--expect-version=", StringComparison.Ordinal))?.Split('=', 2)[1];
var checks = 0;
var failures = 0;
var stackRows = new List<string>();
var timings = new List<string>();

void Check(string name, bool ok, string? detail = null)
{
    Interlocked.Increment(ref checks);
    if (ok) return;
    Interlocked.Increment(ref failures);
    Console.WriteLine($"FAIL {name}{(detail is null ? "" : ": " + detail)}");
}

string Show(object? v) => v switch
{
    null => "null",
    bool b => b ? "true" : "false",
    string s => "\"" + s + "\"",
    byte[] b => "bytes[" + string.Join(",", b) + "]",
    System.Collections.IDictionary d => "{" + string.Join(",", d.Keys.Cast<object>().Select(k => k + ":" + Show(d[k]))) + "}",
    System.Collections.IEnumerable e => "[" + string.Join(",", e.Cast<object?>().Select(Show)) + "]",
    double x => x.ToString("R", CultureInfo.InvariantCulture) + "d",
    long l => l + "L",
    _ => v.ToString() + " (" + v.GetType().Name + ")",
};

void Equal(string name, object? expected, object? actual) => Check(name, Show(expected) == Show(actual), $"expected {Show(expected)}, got {Show(actual)}");

T? Throws<T>(string name, Action action) where T : Exception
{
    try
    {
        action();
        Check(name, false, $"expected {typeof(T).Name}, nothing was thrown");
    }
    catch (T e)
    {
        Check(name, true);
        return e;
    }
    catch (Exception e)
    {
        Check(name, false, $"expected {typeof(T).Name}, got {e.GetType().Name}: {e.Message}");
    }
    return null;
}

object? Run(JsVm vm, string code)
{
    var v = vm.Eval(code, "check.js");
    try
    {
        return vm.ToNet(v);
    }
    finally
    {
        vm.Free(v);
    }
}

void Exec(JsVm vm, string code) => vm.Free(vm.Eval(code, "check.js"));

static double Median(List<double> xs)
{
    xs.Sort();
    return xs[xs.Count / 2];
}

// Host functions shared by several sections.
var boom = new InvalidOperationException("boom");
void AddHostFunctions(JsVm vm, JSValue counterProto)
{
    vm.Set(vm.Global, "add", vm.NewFunction("add", 2, (v, _, a) => JSValue.Number(v.ToNumber(JsVm.Arg(a, 0)) + v.ToNumber(JsVm.Arg(a, 1)))));
    vm.Set(vm.Global, "argType", vm.NewFunction("argType", 2, (v, _, a) => v.NewString(JsVm.Arg(a, 1).IsUndefined ? "undefined" : "set")));
    vm.Set(vm.Global, "self", vm.NewFunction("self", 0, (v, t, _) => v.Dup(t)));
    vm.Set(vm.Global, "fail", vm.NewFunction("fail", 0, (_, _, _) => throw boom));
    vm.Set(vm.Global, "callIt", vm.NewFunction("callIt", 1, (v, _, a) => v.Call(a[0], JSValue.Undefined)));
    vm.Set(vm.Global, "makeMap", vm.NewFunction("makeMap", 0, (v, _, _) => v.ToJs(new Dictionary<string, object?>
    {
        ["name"] = "स्मृति", ["n"] = 42, ["big"] = 1L << 40, ["ok"] = true, ["none"] = null, ["list"] = new object?[] { 1, "two", 3.5 },
    })));
    vm.Set(vm.Global, "makeCounter", vm.NewFunction("makeCounter", 0, (v, _, _) => v.NewHostObject(new Counter(), counterProto)));
}

JSValue NewCounterProto(JsVm vm)
{
    var proto = vm.NewObject();
    vm.Set(proto, "inc", vm.NewFunction("inc", 0, (v, t, _) => JSValue.Int32(++((Counter)v.GetHost(t)!).N)));
    vm.DefineAccessor(proto, "n",
        (v, t, _) => JSValue.Int32(((Counter)v.GetHost(t)!).N),
        (v, t, a) =>
        {
            ((Counter)v.GetHost(t)!).N = (int)v.ToNumber(JsVm.Arg(a, 0));
            return JSValue.Undefined;
        });
    return proto;
}

Console.WriteLine($"QuickJS-ng {JsVm.EngineVersion} on {RuntimeInformation.RuntimeIdentifier} ({RuntimeInformation.OSDescription.Trim()})");
if (expectVersion is not null) Equal("engine version", expectVersion, JsVm.EngineVersion);

// ---- Values from JavaScript ---------------------------------------------------------------------------------------
using (var vm = new JsVm())
{
    Equal("int", 3L, Run(vm, "1 + 2"));
    Equal("double", 0.30000000000000004, Run(vm, "0.1 + 0.2"));
    // goja's floatToValue: a whole number up to 2^53 is an int64, also where QuickJS keeps a double
    Equal("2**53", 9007199254740992L, Run(vm, "2 ** 53"));
    Equal("2**53 + 2", 9007199254740994d, Run(vm, "2**53 + 2"));
    Equal("-(2**53)", -9007199254740992L, Run(vm, "-(2**53)"));
    Equal("Date.UTC", 1706745600000L, Run(vm, "Date.UTC(2024, 1, 1)"));
    Check("-0", Run(vm, "-0") is double nz && nz == 0 && double.IsNegative(nz), Show(Run(vm, "-0")));
    Check("NaN", Run(vm, "0 / 0") is double nan && double.IsNaN(nan));
    Equal("string", "abc", Run(vm, "'a' + 'bc'"));
    Equal("bool", true, Run(vm, "1 < 2"));
    Equal("null", null, Run(vm, "null"));
    Equal("undefined", null, Run(vm, "undefined"));
    // goja's *big.Int, whatever its size
    Equal("bigint", BigInteger.Parse("12345678901234"), Run(vm, "12345678901234n"));
    Equal("bigint past 64 bits", BigInteger.Pow(2, 70), Run(vm, "2n ** 70n"));
    Equal("date", new DateTime(2026, 12, 10, 1, 2, 3, 4, DateTimeKind.Utc), Run(vm, "new Date(Date.UTC(2026, 11, 10, 1, 2, 3, 4))"));
    Equal("invalid date", null, Run(vm, "new Date(NaN)"));
    Equal("object order", "{2:\"two\",b:1L,a:[1L,\"x\",null,{c:true}]}", Show(Run(vm, "({b: 1, a: [1, 'x', null, {c: true}], '2': 'two'})")));
    Equal("Uint8Array", new byte[] { 1, 2, 255 }, Run(vm, "new Uint8Array([1, 2, 255])"));
    Equal("Uint8Array view", new byte[] { 2, 3 }, Run(vm, "new Uint8Array([1, 2, 3, 4]).subarray(1, 3)"));
    Equal("ArrayBuffer", new byte[] { 7, 8 }, Run(vm, "new Uint8Array([7, 8]).buffer"));
    Equal("function", null, Run(vm, "(function f() {})"));
    Equal("symbol", "s", Run(vm, "Symbol('s')"));
    Equal("symbol without a name", "", Run(vm, "Symbol()"));
    // what goja's Export makes of the objects that aren't plain ones
    Equal("set", "[1L,\"b\",null,[2L]]", Show(Run(vm, "new Set([1, 'b', undefined, [2]])")));
    Equal("set with a changed iterator", "[1L]", Show(Run(vm, "const s1 = new Set([1]); s1[Symbol.iterator] = () => { throw new Error('asked') }; s1")));
    Equal("set with a deleted value", "[1L,3L]", Show(Run(vm, "const s3 = new Set([1, 2, 3]); s3.delete(2); s3")));
    Equal("map", "[[\"a\",1L],[{x:1L},null]]", Show(Run(vm, "new Map([['a', 1], [{ x: 1 }, null]])")));
    Equal("class on Set", "[\"q\"]", Show(Run(vm, "new (class Tags extends Set {})(['q'])")));
    var selfSet = Run(vm, "const s2 = new Set([1]); s2.add(s2); s2") as List<object?>;
    Check("a set in itself", selfSet is { Count: 2 } && ReferenceEquals(selfSet[1], selfSet));
    var selfMap = Run(vm, "const m2 = new Map(); m2.set('m', m2); m2") as List<object?>;
    Check("a map in itself", selfMap is [List<object?> { Count: 2 } pair] && ReferenceEquals(pair[1], selfMap));
    Equal("arguments", "[1L,\"b\"]", Show(Run(vm, "(function () { return arguments })(1, 'b')")));
    Equal("boxed number", 1.5, Run(vm, "new Number(1.5)"));
    Equal("boxed boolean", false, Run(vm, "new Boolean(false)"));
    Equal("boxed string", "{more:1L}", Show(Run(vm, "Object.assign(new String('abc'), { more: 1 })")));
    Equal("Int8Array", "[104L,-5L]", Show(Run(vm, "new Int8Array([104, -5])")));
    Equal("Uint16Array view", "[2L,65535L]", Show(Run(vm, "new Uint16Array([1, 2, 65535]).subarray(1)")));
    Equal("Uint8ClampedArray", new byte[] { 255, 0 }, Run(vm, "new Uint8ClampedArray([300, -1])"));
    Equal("Float32Array", "0.1", (Run(vm, "new Float32Array([0.1])") as List<object?>)?[0] is float f32 ? f32.ToString("R", CultureInfo.InvariantCulture) : null);
    Equal("BigUint64Array", "18446744073709551615", (Run(vm, "new BigUint64Array([18446744073709551615n])") as List<object?>)?[0]?.ToString());
    // bytes Go wrote come back into the memory the script gave, and never past it
    string Written(string make, string look)
    {
        var target = vm.Eval("globalThis.target = " + make);
        try
        {
            vm.WriteBytes(target, [1, 2, 3, 4, 5, 6]);
            return (string)Run(vm, look)!;
        }
        finally
        {
            vm.Free(target);
        }
    }
    Equal("written into a view", "0,1,2,3,0", Written("new Uint8Array(5).subarray(1, 4)", "'' + new Uint8Array(target.buffer)"));
    Equal("written into a DataView", "0,0,1,2,3", Written("new DataView(new ArrayBuffer(5), 2)", "'' + new Uint8Array(target.buffer)"));
    Equal("written into a DataView that lies about its size", "0,0,0,1,2", Written("Object.defineProperties(new DataView(new ArrayBuffer(5), 2), { byteLength: { value: 1e9 }, byteOffset: { value: 3 } })", "'' + new Uint8Array(target.buffer)"));
    Equal("an ordinary array stays", "9,9", Written("[9, 9]", "'' + target"));
    Throws<JsException>("a detached buffer", () => Written("(() => { const b = new ArrayBuffer(4); b.transfer(); return b })()", "''"));
    Equal("getter runs", "{g:5L}", Show(Run(vm, "({get g() { return 5 }})")));
    Equal("sparse array", "[1L,null,3L]", Show(Run(vm, "[1, , 3]")));
    // As goja's Export: an object reached twice is one .NET object, so a cycle stays a cycle (and converts at once).
    var cycle = Run(vm, "const cyc = { a: [1] }; cyc.self = cyc; cyc.again = cyc.a; cyc") as Dictionary<string, object?>;
    Check("cycle", cycle is not null && ReferenceEquals(cycle["self"], cycle) && ReferenceEquals(cycle["again"], cycle["a"]), Show(cycle?.Keys.ToList()));
    // a value nested 10,000 deep converts without recursion, both ways
    var deepValue = Run(vm, "let d = 1; for (let i = 0; i < 10000; i++) d = { a: d }; d");
    var depth = 0;
    while (deepValue is Dictionary<string, object?> m) { depth++; deepValue = m["a"]; }
    Equal("10,000 levels to .NET", 10000L, (long)depth);
    object? nested = 1L;
    for (var i = 0; i < 10000; i++) nested = new Dictionary<string, object?> { ["a"] = nested };
    vm.Set(vm.Global, "nested", vm.ToJs(nested));
    Equal("10,000 levels to JS", 10000L, Run(vm, "let n = 0, v = nested; while (typeof v === 'object') { n++; v = v.a } n"));
}

// ---- the order of letters (tools/quickjs/collate.c) ----------------------------------------------------------------------

{
    using var vm = new JsVm();
    Equal("localeCompare: letters, then accents, then capitals", "- 1 10 2 anna Anna Émile Zoe zürich", Run(vm, "['10', 'Zoe', '2', 'Émile', '-', 'Anna', '1', 'zürich', 'anna'].sort((a, b) => a.localeCompare(b)).join(' ')"));
    Equal("localeCompare: how it looks doesn't matter", "0 0 -1 1", Run(vm, "['\u00e9'.localeCompare('e\u0301'), ''.localeCompare(''), 'a'.localeCompare('B'), 'B'.localeCompare('a')].join(' ')"));
}

// ---- the time zone of a date (tools/quickjs/glue.c): Windows' rules for some places, asked in 2026 -----------------------

{
    // bias, standard bias, daylight bias, then the changes to standard and to daylight time: month, weekday, week, h, m, s
    int[] pacific = [480, 0, -60, 11, 0, 1, 2, 0, 0, 3, 0, 2, 2, 0, 0];
    int[] berlin = [-60, 0, -60, 10, 0, 5, 3, 0, 0, 3, 0, 5, 2, 0, 0];
    int[] sydney = [-600, 0, -60, 4, 0, 1, 3, 0, 0, 10, 0, 1, 2, 0, 0];
    int[] kolkata = [-330, 0, -60, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0];
    string Offsets(int[] zone, params string[] times) => string.Join(" ", times.Select(t =>
        Native.sb_js_zone_offset(DateTimeOffset.Parse(t, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal).ToUnixTimeMilliseconds(), 2026, zone)));
    Equal("zone: summer and winter", "480 420 480 420", Offsets(pacific, "2026-01-15", "2026-07-15", "2026-12-15", "2001-05-01T07:00:00Z"));
    Equal("zone: the hours of the change", "480 420 420 480", Offsets(pacific, "2026-03-08T09:59:59.999Z", "2026-03-08T10:00:00Z", "2026-11-01T08:59:59.999Z", "2026-11-01T09:00:00Z"));
    Equal("zone: the last week of a month", "-60 -120 -120 -60", Offsets(berlin, "2026-03-29T00:59:59Z", "2026-03-29T01:00:00Z", "2026-10-25T00:59:59Z", "2026-10-25T01:00:00Z"));
    Equal("zone: south of the equator", "-660 -660 -600 -600 -660 -660", Offsets(sydney, "2026-01-01", "2026-04-04T15:59:59Z", "2026-04-04T16:00:00Z", "2026-10-03T15:59:59Z", "2026-10-03T16:00:00Z", "2026-12-31T23:59:59Z"));
    Equal("zone: 100 years on each side", "480 420 420 480 480", Offsets(pacific, "1925-07-01", "1926-07-01", "2125-07-01", "2126-07-01", "0001-01-01"));
    Equal("zone: before 1970", "480 420 480 480", Offsets(pacific, "1969-12-31T23:59:59.999Z", "1969-07-01", "1969-01-01", "1960-02-29"));
    Equal("zone: no summer time", "-330 -330 -330", Offsets(kolkata, "2026-01-15", "2026-07-15", "1900-01-01"));
}

// ---- Strings both ways --------------------------------------------------------------------------------------------

using (var vm = new JsVm())
{
    // this computer's own zone, whatever it is: every month of this year
    var year = DateTime.Now.Year;
    var expected = string.Join(",", Enumerable.Range(1, 12).Select(m => -(int)TimeZoneInfo.Local.GetUtcOffset(new DateTime(year, m, 15, 12, 0, 0, DateTimeKind.Local)).TotalMinutes));
    Equal("zone: this computer's", expected, Run(vm, $"Array.from({{ length: 12 }}, (_, m) => new Date({year}, m, 15, 12).getTimezoneOffset()).join()"));
}

using (var vm = new JsVm())
{
    string[] samples = ["", "plain ascii", "é café", "स्मृति", "emoji 😀 pair", "a\0b", new string('x', 100_000), "ÿĀ", "\uD800 lone high", "lone low \uDC00", "end \uD83D"];
    foreach (var s in samples)
    {
        var label = s.Length > 20 ? s[..20] + "…" : s;
        vm.Set(vm.Global, "s", vm.NewString(s));
        Equal($"string length in JS ({label})", (long)s.Length, Run(vm, "s.length"));
        var expected = new string(s.Select((c, i) => char.IsSurrogate(c) && !(char.IsHighSurrogate(c) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]))
            && !(char.IsLowSurrogate(c) && i > 0 && char.IsHighSurrogate(s[i - 1])) ? '�' : c).ToArray());
        Equal($"string back ({label})", expected, Run(vm, "s"));
        Equal($"string code units ({label})", string.Join(",", s.Select(c => (int)c)), Run(vm, "Array.from({length: s.length}, (_, i) => s.charCodeAt(i)).join(',')"));
    }
    Equal("pair made in JS", "😀", Run(vm, "String.fromCharCode(0xD83D, 0xDE00)"));
    Equal("lone made in JS", "a�b", Run(vm, "'a' + String.fromCharCode(0xD800) + 'b'"));
    Equal("latin-1 made in JS", "café", Run(vm, "'caf\\u00e9'"));
    Equal("ToNetString number", "0.30000000000000004", vm.ToNetString(JSValue.Float64(0.1 + 0.2)));
    Equal("ToNetString int", "-7", vm.ToNetString(JSValue.Int32(-7)));
    Equal("unicode source", "स्मृति 😀", Run(vm, "'स्मृति' + ' ' + '😀'"));
    Equal("unicode key", "{स्मृति:1L}", Show(Run(vm, "({'स्मृति': 1})")));
}

// ---- Values from .NET, JSON -----------------------------------------------------------------------------------------
using (var vm = new JsVm())
{
    var proto = NewCounterProto(vm);
    AddHostFunctions(vm, proto);
    Equal("map to JS", "{\"name\":\"स्मृति\",\"n\":42,\"big\":1099511627776,\"ok\":true,\"none\":null,\"list\":[1,\"two\",3.5]}", Run(vm, "JSON.stringify(makeMap())"));
    var map = vm.ToJs(new Dictionary<string, object?> { ["b"] = 1, ["a"] = new List<object?> { "x", new byte[] { 1, 2 } }, ["d"] = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc) });
    vm.Set(vm.Global, "m", map);
    Equal("ToJs round trip", "{b:1L,a:[\"x\",bytes[1,2]],d:" + Show(new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc)) + "}", Show(Run(vm, "m")));
    Equal("ToJs date in JS", "2026-01-02T03:04:05.000Z", Run(vm, "m.d.toISOString()"));
    Equal("ToJs bytes in JS", "Array 2", Run(vm, "m.a[1].constructor.name + ' ' + m.a[1].length")); // goja's wrapped []byte is an array
    vm.Set(vm.Global, "big", vm.ToJs(BigInteger.Pow(2, 70)));
    Equal("ToJs bigint in JS", "bigint 1180591620717411303424", Run(vm, "typeof big + ' ' + big"));
    Equal("ToJs long beyond int32", 1099511627776L * 1024, Run(vm, "makeMap().big * 1024"));
    var parsed = vm.ParseJson("{\"a\":[1,2,{\"b\":\"स्मृति\"}],\"c\":null,\"d\":1.5e300}");
    Equal("JSON round trip", "{\"a\":[1,2,{\"b\":\"स्मृति\"}],\"c\":null,\"d\":1.5e+300}", vm.Stringify(parsed));
    vm.Free(parsed);
    Equal("stringify undefined", null, vm.Stringify(JSValue.Undefined));
    Throws<JsException>("bad JSON", () => vm.Free(vm.ParseJson("{\"a\":")));
    vm.Free(proto);
}

// ---- Host functions and objects -----------------------------------------------------------------------------------
using (var vm = new JsVm())
{
    var proto = NewCounterProto(vm);
    AddHostFunctions(vm, proto);
    Equal("host call", 5L, Run(vm, "add(2, 3)"));
    Equal("host name and length", "add 2", Run(vm, "add.name + ' ' + add.length"));
    Equal("missing argument", "undefined", Run(vm, "argType(1)"));
    Equal("this", true, Run(vm, "const o = {self}; o.self() === o"));
    var sw = Stopwatch.StartNew();
    Equal("100k host calls", 100_000L, Run(vm, "let total = 0; for (let i = 0; i < 100000; i++) total = add(total, 1); total"));
    timings.Add($"| host call from JS | {sw.Elapsed.TotalMilliseconds * 1000 / 100_000:0.000} µs |");

    var counter = new Counter();
    vm.Set(vm.Global, "counter", vm.NewHostObject(counter, proto));
    Equal("host object methods and accessor", 13L, Run(vm, "counter.inc(); counter.inc(); counter.n = counter.n + 10; counter.inc()"));
    Equal("host object state in .NET", 13, counter.N);
    Check("host object comes back as itself", ReferenceEquals(Run(vm, "counter"), counter));
    Equal("host object own keys", "[]", Run(vm, "JSON.stringify(Object.keys(counter))"));
    Equal("host object takes properties", "x", Run(vm, "counter.extra = 'x'; counter.extra"));
    var plain = vm.ToJs(new Counter { N = 4 });
    Check("unknown .NET type becomes a host object", vm.GetHost(plain) is Counter { N: 4 });
    vm.Free(plain);

    var before = JsVm.LiveHandles;
    Exec(vm, "for (let i = 0; i < 10000; i++) makeCounter().inc()");
    Equal("host objects freed", before, JsVm.LiveHandles);
    Exec(vm, "for (let i = 0; i < 1000; i++) { const a = makeCounter(); const b = {a}; a.b = b }");
    vm.RunGC();
    Equal("host objects in cycles freed by the GC", before, JsVm.LiveHandles);
    vm.Free(proto);
}

// ---- Exceptions both ways -----------------------------------------------------------------------------------------
using (var vm = new JsVm())
{
    var proto = NewCounterProto(vm);
    AddHostFunctions(vm, proto);
    var te = Throws<JsException>("JS TypeError", () => Exec(vm, "\n\nthrow new TypeError('bad thing')"));
    Equal("JS error message", "TypeError: bad thing", te?.Message);
    Equal("JS error name", "TypeError", te?.JsName);
    Check("JS error stack", te?.JsStack?.Contains("check.js:3", StringComparison.Ordinal) == true, te?.JsStack);
    var se = Throws<JsException>("syntax error", () => Exec(vm, "let x = ;"));
    Equal("syntax error name", "SyntaxError", se?.JsName);
    var re = Throws<JsException>("reference error", () => Exec(vm, "nope()"));
    Equal("reference error", "ReferenceError: nope is not defined", re?.Message);
    Equal("thrown string", "just text", Throws<JsException>("throw string", () => Exec(vm, "throw 'just text'"))?.Message);
    Equal("thrown string has no name", null, Throws<JsException>("throw string 2", () => Exec(vm, "throw 'x'"))?.JsName);
    Equal("thrown object", "[object Object]", Throws<JsException>("throw object", () => Exec(vm, "throw {a: 1}"))?.Message);
    Equal("unprintable", "[unprintable value]", Throws<JsException>("throw unprintable", () => Exec(vm, "throw {toString() { throw 1 }}"))?.Message);
    Equal("usable after errors", 2L, Run(vm, "1 + 1"));

    // goja's NewGoError sets "value" as a plain property, so JSON.stringify shows it.
    Equal(".NET exception caught in JS", "true boom true true", Run(vm, "try { fail(); 'no' } catch (e) { [e instanceof Error, e.message, Object.keys(e).includes('value'), e.value !== undefined].join(' ') }"));
    Equal(".NET exception as JSON", "{\"value\":{}}", Run(vm, "(() => { try { fail() } catch (e) { return JSON.stringify(e) } })()"));
    var back = Throws<InvalidOperationException>(".NET exception back in .NET", () => Exec(vm, "fail()"));
    Check(".NET exception is the same object", ReferenceEquals(back, boom));
    Check(".NET exception keeps its stack", back?.StackTrace?.Length > 0, back?.StackTrace);
    Check(".NET exception through a callback", ReferenceEquals(Throws<InvalidOperationException>("nested .NET exception", () => Exec(vm, "callIt(fail)")), boom));
    Equal("JS error passes through .NET unchanged", "true", Run(vm, "const err = new RangeError('inner'); let same; try { callIt(() => { throw err }) } catch (e) { same = e === err } String(same)"));
    Equal("thrown primitive passes through .NET", "42", Run(vm, "let got; try { callIt(() => { throw 42 }) } catch (e) { got = e } String(got)"));
    var outer = Throws<JsException>("JS error through .NET uncaught", () => Exec(vm, "callIt(() => { throw new SyntaxError('deep') })"));
    Equal("JS error through .NET message", "SyntaxError: deep", outer?.Message);
    // The JsException a host function saw is the one the outer call throws, so what .NET knew about it is kept.
    JsException? seen = null;
    vm.Set(vm.Global, "watchIt", vm.NewFunction("watchIt", 1, (v, _, a) =>
    {
        try
        {
            return v.Call(a[0], JSValue.Undefined);
        }
        catch (JsException ex)
        {
            seen = ex;
            throw;
        }
    }));
    var through = Throws<JsException>("JS error through .NET, same object", () => Exec(vm, "watchIt(() => { throw new TypeError('kept') })"));
    Check("JS error through .NET comes back as the same exception", seen is not null && ReferenceEquals(seen, through), through?.Message);
    Equal("ThrowError kinds", "TypeError RangeError Error", KindsCheck(vm));
    vm.Free(proto);
}

// ---- Exceptions from another VM (a hook handler runs in a VM of its own) --------------------------------------------
using (var vmA = new JsVm())
using (var vmB = new JsVm())
{
    vmA.Set(vmA.Global, "other", vmA.NewFunction("other", 1, (v, _, a) =>
    {
        vmB.Free(vmB.Eval(v.ToNetString(a[0]), "other.js"));
        return JSValue.Undefined;
    }));
    Equal("another VM's TypeError", "TypeError|TypeError: bad|bad|true", Run(vmA, "(() => { try { other(\"throw new TypeError('bad')\") } catch (e) { return [e.name, String(e), e.message, e instanceof TypeError].join('|') } })()"));
    Equal("another VM's error keeps its own properties", "{\"code\":5,\"name\":\"Custom\"}|Custom: x", Run(vmA, "(() => { try { other(\"const e = new Error('x'); e.code = 5; e.name = 'Custom'; throw e\") } catch (e) { return JSON.stringify(e) + '|' + String(e) } })()"));
    Equal("another VM's error named by its prototype", "MyError: y|{}", Run(vmA, "(() => { try { other(\"class MyError extends Error {}; MyError.prototype.name = 'MyError'; throw new MyError('y')\") } catch (e) { return String(e) + '|' + JSON.stringify(e) } })()"));
    Equal("another VM's thrown object", "{\"a\":[1,2]}", Run(vmA, "(() => { try { other('throw {a: [1, 2]}') } catch (e) { return JSON.stringify(e) } })()"));
    Equal("another VM's thrown string", "string x", Run(vmA, "(() => { try { other(\"throw 'x'\") } catch (e) { return typeof e + ' ' + e } })()"));
    var far = Throws<JsException>("another VM's error, not caught", () => Exec(vmA, "other(\"\\n\\nthrow new RangeError('far')\")"));
    Check("another VM's error comes back as the original exception", far?.JsStack?.Contains("other.js:3", StringComparison.Ordinal) == true && far.Message == "RangeError: far", far?.JsStack);
    Equal("usable after another VM's errors", 2L, Run(vmA, "1 + 1"));
}

// ---- Go struct objects (goja's objectGoReflect: a fixed set of properties) and who the caller is --------------------
using (var vm = new JsVm())
{
    var proto = vm.NewObject();
    var box = new Counter { N = 1 };
    var obj = vm.NewHostObject(box, proto, goStruct: true);
    // A setter that refuses a negative value as goja's conversions do: a TypeError only where the assignment would
    // throw (strict code, or a builtin such as Object.assign), silently in sloppy code.
    vm.DefineAccessor(obj, "n",
        (v, t, _) => JSValue.Int32(((Counter)v.GetHost(t)!).N),
        (v, t, a) =>
        {
            var x = v.ToNumber(JsVm.Arg(a, 0));
            if (x < 0) return v.CallerThrows ? v.ThrowError(JsErrorKind.TypeError, "negative") : JSValue.Undefined;
            ((Counter)v.GetHost(t)!).N = (int)x;
            return JSValue.Undefined;
        });
    vm.Set(vm.Global, "box", obj);
    Equal("go struct: a known property", 5L, Run(vm, "box.n = 5; box.n"));
    Equal("go struct: an unknown property, sloppy code", "undefined", Run(vm, "box.nope = 1; typeof box.nope"));
    Equal("go struct: an unknown property, strict code", "TypeError: Cannot assign to property nope of a host object", Run(vm, "(() => { 'use strict'; try { box.nope = 1 } catch (e) { return String(e) } })()"));
    Equal("go struct: an unknown property, Object.assign", "TypeError: Cannot assign to property nope of a host object", Run(vm, "(() => { try { Object.assign(box, { nope: 1 }) } catch (e) { return String(e) } })()"));
    Equal("go struct: Reflect.set gives false", false, Run(vm, "Reflect.set(box, 'nope', 1)"));
    Equal("go struct: no own key added", "[\"n\"]", Run(vm, "JSON.stringify(Object.keys(box))"));
    Equal("caller throws: sloppy code", "5", Run(vm, "box.n = -1; String(box.n)"));
    Equal("caller throws: strict code", "TypeError: negative", Run(vm, "(() => { 'use strict'; try { box.n = -1 } catch (e) { return String(e) } })()"));
    Equal("caller throws: a builtin", "TypeError: negative", Run(vm, "(() => { try { Object.assign(box, { n: -1 }) } catch (e) { return String(e) } })()"));
    Equal("caller throws: sloppy code inside strict code", "5", Run(vm, "(() => { 'use strict'; return (0, eval)('box.n = -1; String(box.n)') })()"));
    Check("go struct: comes back as itself", ReferenceEquals(Run(vm, "box"), box));
    vm.Free(proto);
}

// ---- Go objects: the members of a shared prototype as the object's own, in the order of its key list -----------------
using (var vm = new JsVm())
{
    int bound = 0, reads = 0;
    var parent = vm.NewGoPrototype(vm.ObjectPrototype, []);
    vm.Define(parent, "name", vm.NewFunction("name", 0, (v, t, _) =>
    {
        if (v.GetHost(t) is not Counter c) return v.ThrowError(JsErrorKind.TypeError, "not a Counter");
        return v.NewString("counter " + c.N);
    }), enumerable: false, writable: false, configurable: false);
    var proto = vm.NewGoPrototype(parent, ["n", "add", "name"]);
    vm.DefineAccessor(proto, "n", (v, t, _) =>
    {
        reads++;
        return JSValue.Int32(((Counter)v.GetHost(t)!).N);
    }, (v, t, a) =>
    {
        ((Counter)v.GetHost(t)!).N = (int)v.ToNumber(JsVm.Arg(a, 0));
        return JSValue.Undefined;
    }, configurable: false);
    vm.Define(proto, "add", vm.NewFunction("add", 1, (v, t, a) =>
    {
        bound++;
        return JSValue.Int32(((Counter)v.GetHost(t)!).N += (int)v.ToNumber(JsVm.Arg(a, 0)));
    }), enumerable: false, writable: false, configurable: false);
    vm.Define(proto, "toJSON", vm.NewFunction("toJSON", 0, (v, t, _) => v.NewString("json")), enumerable: false);
    var counter = new Counter { N = 1 };
    vm.Set(vm.Global, "o", vm.NewGoObject(counter, proto));
    vm.Set(vm.Global, "other", vm.NewGoObject(new Counter { N = 100 }, proto));
    string Strict(string code) => Run(vm, "(() => { 'use strict'; try { return String((() => { " + code + " })()) } catch (e) { return String(e) } })()") as string ?? "";
    Equal("go object: its keys, in order, without running a getter", "n,add,name 0", Run(vm, "Object.keys(o).join()") + " " + reads);
    Equal("go object: for...in gives the same", "n,add,name", Run(vm, "(() => { const k = []; for (const x in o) k.push(x); return k.join() })()"));
    Equal("go object: own properties, inherited members and none", "true,true,false,false,false", Strict("return [o.hasOwnProperty('n'), 'name' in o, 'nope' in o, o.hasOwnProperty('toJSON'), o.hasOwnProperty('toString')]"));
    Equal("go object: a method call", 3L, Run(vm, "o.add(2)"));
    Equal("go object: a method call by a computed name", 4L, Run(vm, "o['a' + 'dd'](1)"));
    Equal("go object: an optional call", "5,5,undefined", Strict("return [o.add?.(1), o?.add(0), String(o.nope?.(1))]"));
    Equal("go object: a detached method keeps its object", 6L, Run(vm, "(() => { const f = o.add; return f(1) })()"));
    Equal("go object: a destructured method", "7,7,counter 7", Strict("const { add, n, name } = o; return [add(1), o.n, name()]"));
    Equal("go object: destructured with a default, a new name, a computed key and into an object",
        "8,9,10,11", Strict("const { add = null } = o, { add: b } = o, { ['add']: c } = o, t = {}; ({ add: t.d } = o); return [add(1), b(1), c(1), t.d(1)]"));
    Equal("go object: a destructured parameter and the rest", "12,add,name", Strict("return (({ n, ...rest }) => [rest.add(1), Object.keys(rest)])(o)"));
    Equal("go object: a spread's methods work on the object", "13,13", Strict("const s = { ...o }; return [s.add(1), o.n]"));
    Equal("go object: a bound method ignores another this", "14,100", Strict("return [o.add.call(other, 1), other.n]"));
    Equal("go object: an argument that destructures", "15,14", Strict("return [o.add((({ add }) => typeof add === 'function' ? 1 : 0)(o)), o.n - 1]"));
    Equal("go object: an object that inherits from it", "16,true,own,,own", Strict("const h = Object.create(o); const r = [h.add(1), 'n' in h]; h.x = 'own'; return [...r, h.x, String(o.x === undefined ? '' : o.x), Object.keys(h).map((k) => h[k])]"));
    Equal("go object: an unknown property, strict code", "TypeError: Cannot assign to property nope of a host object", Strict("o.nope = 1"));
    Equal("go object: a method can't be replaced", "TypeError: Cannot assign to property add of a host object", Strict("o.add = 1"));
    Equal("go object: a member can't be deleted", "TypeError: Cannot delete property n from a Go type", Strict("delete o.n"));
    Equal("go object: sloppy code ignores all three", "undefined,function,false,true", Run(vm, "o.nope = 1; o.add = 1; [typeof o.nope, typeof o.add, delete o.n, delete o.nope].join()"));
    Equal("go object: defineProperty", "TypeError: Cannot define property 'nope' on a host object", Strict("Object.defineProperty(o, 'nope', { value: 1 })"));
    Equal("go object: defineProperty with a getter", "TypeError: Host objects do not support accessor properties", Strict("Object.defineProperty(o, 'n', { get: () => 1 })"));
    Equal("go object: defineProperty gives a field a value", "16", Strict("Object.defineProperty(o, 'n', { value: 16, writable: true, enumerable: true }); return o.n"));
    Equal("go object: Object.freeze", "TypeError: Host object field n cannot be made read-only", Strict("Object.freeze(o)"));
    Equal("go object: a field's description", "{\"value\":16,\"writable\":true,\"enumerable\":true,\"configurable\":false}", Strict("return JSON.stringify(Object.getOwnPropertyDescriptor(o, 'n'))"));
    Equal("go object: a method's description", "function,false,true,false", Strict("const d = Object.getOwnPropertyDescriptor(o, 'add'); return [typeof d.value, d.writable, d.enumerable, d.configurable]"));
    Equal("go object: a symbol is an ordinary property", "1,1", Strict("const s = Symbol('s'); other[s] = 1; return [other[s], Object.getOwnPropertySymbols(other).length]"));
    Equal("go object: the binding's toJSON", "\"json\"", Strict("return JSON.stringify(o)"));
    Equal("go object: a method called in a loop is the shared function", true, Run(vm, "(() => { for (let i = 0; i < 1000; i++) o.add(0); return true })()"));
    Check("go object: comes back as itself", ReferenceEquals(Run(vm, "o"), counter));
    Check("go object: every call reached the method", bound > 1000, bound.ToString());
    vm.Free(parent);
    vm.Free(proto);
}

// ---- Two objects for one Go value are equal, as goja compares what they hold ------------------------------------------
using (var vm = new JsVm())
{
    Counter one = new() { N = 1 }, two = new() { N = 1 };
    List<object?> list = [1, 2];
    var goProto = vm.NewGoPrototype(vm.ObjectPrototype, []);
    vm.Set(vm.Global, "make", vm.NewFunction("make", 1, (v, _, a) => v.ToNetString(JsVm.Arg(a, 0)) switch
    {
        "one" => v.NewHostObject(one),
        "struct" => v.NewHostObject(one, v.ObjectPrototype, goStruct: true),
        "go" => v.NewGoObject(one, goProto),
        "two" => v.NewHostObject(two),
        "list" => Marked(v, list),
        "other list" => Marked(v, new List<object?> { 1, 2 }),
        "bytes" => v.NewByteSlice([1, 2]),
        _ => v.NewObject(),
    }));
    static JSValue Marked(JsVm v, List<object?> list)
    {
        var array = v.NewArray();
        v.SetGoValue(array, list, configurable: true);
        return array;
    }
    string Same(string x, string y) => Run(vm, $"(() => {{ const a = {x}, b = {y}; let s = false; switch (a) {{ case b: s = true }}"
        + " return [a === b, a == b, !(a !== b), !(a != b), Object.is(a, b), s, [a].includes(b), [0, a].indexOf(b) === 1, [a, 0].lastIndexOf(b) === 0].join() })()") as string ?? "";
    string All(bool same) => string.Join(',', Enumerable.Repeat(same ? "true" : "false", 9));
    Equal("equal: two objects for one value, every way to compare", All(true), Same("make('one')", "make('one')"));
    Equal("equal: the three kinds of host object", All(true) + " " + All(true), Same("make('one')", "make('struct')") + " " + Same("make('go')", "make('go')"));
    Equal("equal: another value", All(false), Same("make('one')", "make('two')"));
    Equal("equal: a host object and an ordinary one", All(false) + " " + All(false), Same("make('one')", "{}") + " " + Same("[]", "make('one')"));
    Equal("equal: ordinary objects", All(false) + " " + All(false), Same("{}", "{}") + " " + Same("[]", "[]"));
    Equal("equal: a list and a Proxy over it", All(true) + " " + All(true) + " " + All(false),
        Same("make('list')", "make('list')") + " " + Same("make('list')", "new Proxy(make('list'), {})") + " " + Same("make('list')", "make('other list')"));
    Equal("equal: two byte slices", All(false), Same("make('bytes')", "make('bytes')"));
    Equal("equal: a revoked Proxy", All(false), Same("make('list')", "(() => { const r = Proxy.revocable(make('list'), {}); r.revoke(); return r.proxy })()"));
    Equal("equal: a Map and a Set find the object itself", "undefined,1,false,3,false", Run(vm,
        "(() => { const k = make('one'), m = new Map([[k, 1]]), s = new Set([make('one'), make('one'), make('one')]); return [String(m.get(make('one'))), m.get(k), m.has(make('one')), s.size, s.has(make('one'))].join() })()"));
    Equal("equal: 200 keys for one value", 200L, Run(vm, "(() => { const s = new Set(); for (let i = 0; i < 200; i++) s.add(make('one')); return s.size })()"));
    Equal("equal: numbers and strings as before", "false,true,true,false,true,true", Run(vm, "[NaN === NaN, Object.is(NaN, NaN), [NaN].includes(NaN), Object.is(0, -0), [0].includes(-0), 'a' + 'b' === 'ab'].join()"));
    // what a comparison costs: the median of 15 runs of 100,000, less an empty loop's
    double Loop(string setup, string body)
    {
        var runs = new List<double>();
        for (var i = 0; i < 15; i++)
        {
            var sw = Stopwatch.StartNew();
            Run(vm, $"(() => {{ {setup}; let n = 0; for (let i = 0; i < 100000; i++) {body}; return n }})()");
            runs.Add(sw.Elapsed.TotalNanoseconds / 100_000);
        }
        return Median(runs);
    }
    var empty = Loop("", "n = i");
    foreach (var (name, x, y) in new[] { ("two numbers", "1", "2"), ("two strings", "'abcd'", "'abce'"), ("two ordinary objects", "{}", "{}"),
        ("two objects for one Go value", "make('one')", "make('one')"), ("two objects for different Go values", "make('one')", "make('two')") })
        timings.Add($"| === of {name} | {Loop($"const a = {x}, b = {y}", "if (a === b) n++") - empty:0.0} ns |");
    var saved = JsVm.SameHost;
    JsVm.SameHost = (x, y) => throw new InvalidOperationException("never crosses into C");
    Equal("equal: a comparison that fails is false", false, Run(vm, "make('one') === make('two')"));
    JsVm.SameHost = saved;
    vm.Free(goProto);
}

// ---- Deep recursion on every kind of thread ------------------------------------------------------------------------
const string deep = "(() => { let d = 0; function g() { d++; g() } try { g() } catch (e) { return (e instanceof RangeError) + ' ' + d } return 'no error' })()";
void Recursion(string where, JsVmOptions? options = null)
{
    try
    {
        using var vm = options is null ? new JsVm() : new JsVm(options);
        var result = Run(vm, deep) as string ?? "";
        Check($"recursion stops with a RangeError ({where})", result.StartsWith("true ", StringComparison.Ordinal), result);
        stackRows.Add($"| {where} | {vm.LastStackSize / 1024} KB | {result.Split(' ').Last()} |");
    }
    catch (InsufficientExecutionStackException e)
    {
        stackRows.Add($"| {where} | refused | {e.Message} |");
        Check($"recursion ({where})", where.Contains("256 KB", StringComparison.Ordinal), e.Message);
    }
}
Recursion("main thread");
Task.Run(() => Recursion("thread pool")).Wait();
// The JS hooks plugin's own setting (JsvmPlugin: MaxStackSize 1 GB, so the whole thread's stack but the reserve): these
// rows show the stack a hook really gets, which on Linux and macOS comes from the System.Threading.DefaultStackSize
// knob (build/SmrutiBase.Jsvm.targets) and on Windows from the executable's /STACK.
var serverVm = new JsVmOptions { MaxStackSize = 1 << 30 };
Recursion("main thread, the server's setting (whole stack)", serverVm);
Task.Run(() => Recursion("thread pool, the server's setting (whole stack)", serverVm)).Wait();
foreach (var kb in new[] { 16384, 1536, 1024, 512, 256 })
{
    var t = new Thread(() => Recursion($"new thread, {kb} KB stack"), kb * 1024);
    t.Start();
    t.Join();
}

using (var a = new JsVm())
using (var b = new JsVm())
{
    // A host function of VM a runs VM b, which recurses: b throws a RangeError, and a sees the same RangeError (made
    // again in a, as goja throws the other runtime's exception on as it is).
    a.Set(a.Global, "inB", a.NewFunction("inB", 0, (v, _, _) =>
    {
        var r = b.Eval("(function g() { return g() })()");
        b.Free(r);
        return JSValue.Undefined;
    }));
    Equal("recursion in a nested VM", "RangeError Maximum call stack size exceeded", Run(a, "try { inB() } catch (e) { e.name + ' ' + e.message }"));

    // JavaScript that recurses through a host function on the same VM.
    a.Set(a.Global, "hop", a.NewFunction("hop", 1, (v, _, args) => v.Call(args[0], JSValue.Undefined)));
    var hops = Run(a, "let h = 0; function viaHost() { h++; hop(viaHost) } try { viaHost() } catch (e) { (e instanceof RangeError) + ' ' + h }") as string ?? "";
    Check("recursion through host functions", hops.StartsWith("true ", StringComparison.Ordinal), hops);
    stackRows.Add($"| main thread, recursion through a host function | {a.LastStackSize / 1024} KB | {hops.Split(' ').Last()} |");

    // Two VMs calling each other without end.
    a.Set(a.Global, "toB", a.NewFunction("toB", 0, (v, _, _) =>
    {
        var r = b.Eval("pong()");
        b.Free(r);
        return JSValue.Undefined;
    }));
    b.Set(b.Global, "toA", b.NewFunction("toA", 0, (v, _, _) =>
    {
        var r = a.Eval("ping()");
        a.Free(r);
        return JSValue.Undefined;
    }));
    Exec(b, "function pong() { toA() }");
    var pingPong = Throws<Exception>("two VMs calling each other", () => Exec(a, "function ping() { toB() } ping()"));
    Check("two VMs calling each other end with a stack error", pingPong is JsException { Message: var m } && m.Contains("stack", StringComparison.OrdinalIgnoreCase)
        || pingPong is InsufficientExecutionStackException, pingPong?.GetType().Name + ": " + pingPong?.Message);
    Equal("VMs usable after deep recursion", "2 2", $"{Run(a, "1 + 1")} {Run(b, "1 + 1")}");
}

// ---- Time limit and interrupt ---------------------------------------------------------------------------------------
using (var vm = new JsVm(new JsVmOptions { Timeout = TimeSpan.FromMilliseconds(200) }))
{
    var proto = NewCounterProto(vm);
    AddHostFunctions(vm, proto);
    var sw = Stopwatch.StartNew();
    var ie = Throws<JsInterruptedException>("endless loop times out", () => Exec(vm, "for (;;) {}"));
    Check("timed out flag", ie?.TimedOut == true);
    Check("timed out near the limit", sw.ElapsedMilliseconds is >= 150 and < 5000, $"{sw.ElapsedMilliseconds} ms");
    Throws<JsInterruptedException>("time limit can't be caught in JS", () => Exec(vm, "for (;;) { try { for (;;) {} } catch (e) {} }"));
    Throws<JsInterruptedException>("time limit inside a host callback", () => Exec(vm, "try { callIt(() => { for (;;) {} }) } catch (e) { 'caught' }"));
    Equal("usable after a time out", 2L, Run(vm, "1 + 1"));
    Check("an interrupted VM is marked for replacing", vm.ShouldDiscard);
    vm.Free(proto);
}
using (var vm = new JsVm(new JsVmOptions { Timeout = TimeSpan.FromMilliseconds(200) }))
{
    Check("a new VM isn't marked for replacing", !vm.ShouldDiscard);
    Throws<JsInterruptedException>("endless promise jobs time out", () => Exec(vm, "function again() { Promise.resolve().then(again) } again()"));
    Check("a VM left with promise jobs is marked for replacing", vm.ShouldDiscard);
}
using (var vm = new JsVm())
{
    using var running = new ManualResetEventSlim();
    vm.Set(vm.Global, "started", vm.NewFunction("started", 0, (_, _, _) =>
    {
        running.Set();
        return JSValue.Undefined;
    }));
    var task = Task.Run(() => Throws<JsInterruptedException>("interrupt from another thread", () => Exec(vm, "started(); while (true) {}")));
    Check("loop started", running.Wait(10_000));
    Thread.Sleep(50);
    vm.Interrupt();
    Check("interrupt stops the call", task.Wait(5000));
    Check("interrupt is not a time out", task.IsCompleted && task.Result?.TimedOut == false);
    Equal("usable after an interrupt", 2L, Run(vm, "1 + 1"));
}

// ---- Memory limit ---------------------------------------------------------------------------------------------------
using (var vm = new JsVm(new JsVmOptions { MemoryLimit = 32 << 20 }))
{
    string outcome;
    try
    {
        outcome = "returned: " + Run(vm, "(() => { try { const a = []; for (;;) a.push('x'.repeat(1024) + a.length) } catch (e) { return String(e) } })()");
    }
    catch (JsException e)
    {
        outcome = "threw: " + e.Message;
    }
    // QuickJS-ng throws InternalError "out of memory", or null when even that error object can't be allocated
    // (JS_ThrowError2: "out of memory: throw JS_NULL to avoid recursing"). Which one depends on how much room the
    // allocator leaves at the limit: Windows' gives the error, glibc's and macOS's gave null (first CI run, 2026-12-12).
    Check("memory limit gives out of memory", outcome.Contains("out of memory", StringComparison.Ordinal) || outcome == "returned: null", outcome);
    vm.RunGC();
    Equal("usable after out of memory", 2L, Run(vm, "1 + 1"));
    Check("heap back under the limit", vm.Memory().MallocSize < 8 << 20, vm.Memory().MallocSize.ToString(CultureInfo.InvariantCulture));
}

// ---- Promise jobs ---------------------------------------------------------------------------------------------------
using (var vm = new JsVm())
{
    Exec(vm, "var r = 0; Promise.resolve(5).then(v => { r = v })");
    Equal("promise job ran", 5L, Run(vm, "r"));
    Exec(vm, "var r2; (async () => { await null; await null; r2 = 'done' })()");
    Equal("async function finished", "done", Run(vm, "r2"));
    Exec(vm, "Promise.reject(new Error('nobody listens'))");
    Equal("unhandled rejection doesn't throw", 2L, Run(vm, "1 + 1"));
}

// ---- Threads --------------------------------------------------------------------------------------------------------
using (var vm = new JsVm())
{
    for (var i = 0; i < 20; i++) Task.Run(() => Exec(vm, "globalThis.hits = (globalThis.hits ?? 0) + 1")).Wait();
    Equal("one VM, many threads in turn", 20L, Run(vm, "hits"));
    vm.Set(vm.Global, "fromOtherThread", vm.NewFunction("fromOtherThread", 0, (v, _, _) =>
    {
        Exception? seen = null;
        var t = new Thread(() =>
        {
            try { Exec(v, "1"); }
            catch (Exception e) { seen = e; }
        });
        t.Start();
        t.Join();
        return v.NewString(seen?.GetType().Name ?? "none");
    }));
    Equal("use from a second thread while running is refused", "InvalidOperationException", Run(vm, "fromOtherThread()"));
}
var parallelErrors = 0;
Parallel.For(0, 8, i =>
{
    using var vm = new JsVm();
    for (var j = 0; j < 2000; j++)
    {
        if (Run(vm, $"JSON.stringify({{i: {i}, j: {j}, s: 'स्मृति'.repeat({j % 5})}})") as string != $"{{\"i\":{i},\"j\":{j},\"s\":\"{string.Concat(Enumerable.Repeat("स्मृति", j % 5))}\"}}")
            Interlocked.Increment(ref parallelErrors);
    }
});
Equal("8 VMs on 8 threads at once", 0, parallelErrors);

// ---- Leaks ----------------------------------------------------------------------------------------------------------
using (var vm = new JsVm())
{
    var proto = NewCounterProto(vm);
    AddHostFunctions(vm, proto);
    const string work = """
        (() => {
          const m = makeMap();
          const c = makeCounter(); c.inc(); c.n = c.n + 1;
          let caught = 0;
          try { fail() } catch (e) { caught++ }
          try { callIt(() => { throw new TypeError('t') }) } catch (e) { caught++ }
          const s = JSON.stringify({m, list: [1, 2, 3].map(x => x * 2), text: 'स्मृति 😀'.repeat(3)});
          Promise.resolve(1).then(x => x + 1);
          return {caught, len: s.length, sum: add(c.n, m.n), keys: Object.keys(m)};
        })()
        """;
    void Round()
    {
        Run(vm, work);
        try { Exec(vm, "callIt(fail)"); } catch (InvalidOperationException) { }
        try { Exec(vm, "throw new Error('out')"); } catch (JsException) { }
        Run(vm, "[new Set([1, 'b', [2]]), new Map([['a', { b: 1 }]]), new Number(1), new String('s'), Object(2n ** 70n), Symbol('s'), new Int16Array(3), new DataView(new ArrayBuffer(4)), (function () { return arguments })(1)]");
        var j = vm.ToJs(new Dictionary<string, object?> { ["a"] = new[] { 1, 2, 3 }, ["b"] = "स्मृति", ["c"] = BigInteger.Pow(2, 70), ["d"] = new byte[] { 1 } });
        vm.Free(j);
        var target = vm.Eval("new Uint8Array(8).subarray(2)");
        vm.WriteBytes(target, [1, 2, 3]);
        vm.Free(target);
    }
    for (var i = 0; i < 50; i++) Round();
    vm.RunGC();
    var m1 = vm.Memory();
    var h1 = JsVm.LiveHandles;
    for (var i = 0; i < 3000; i++) Round();
    vm.RunGC();
    var m2 = vm.Memory();
    Equal("no leaked objects after 3,000 rounds", m1.ObjectCount, m2.ObjectCount);
    Equal("no leaked strings after 3,000 rounds", m1.StringCount, m2.StringCount);
    Equal("no leaked atoms after 3,000 rounds", m1.AtomCount, m2.AtomCount);
    Equal("no leaked allocations after 3,000 rounds", m1.MemoryUsedCount, m2.MemoryUsedCount);
    Equal("no leaked handles after 3,000 rounds", h1, JsVm.LiveHandles);
    vm.Free(proto);
}

// ---- A hooks VM ends with everything the JavaScript API put in it --------------------------------------------------
// The server makes one for each call that finds every pooled VM busy: one handle left keeps the whole VM's memory.
{
    CoreBinds.Init();
    var templates = new TemplateRegistry();
    var modules = new RequireRegistry();
    NodeModules.Register(modules);
    var app = new SmrutiApp([]);
    long Left(string code)
    {
        var before = JsVm.LiveHandles;
        using (var rt = new JsRuntime())
        {
            modules.Enable(rt);
            NodeModules.Enable(rt);
            CoreBinds.Bind(rt, app, "hooks", templates);
            if (code.Length > 0) Exec(rt.Vm, code);
        }
        return JsVm.LiveHandles - before;
    }
    Equal("a new hooks VM leaves no handles", 0L, Left(""));
    foreach (var (name, code) in new[]
    {
        ("modules and Buffer", "require('util').format('%s', 1); require('node:process'); Buffer.from('ab').toString('hex')"),
        ("lists changed in place", "const c = new Collection({ name: 'a', type: 'base', fields: [{ name: 't', type: 'text' }] }); c.indexes.push('x'); c.fields.push(new SelectField({ name: 's', values: ['a'] })); for (const f of c.fields) f.name; c.fields[1].values.push('b')"),
        ("store objects", "$app.store().set('o', { a: [1, { b: 2 }] }); $app.store().get('o').a[1].b = 3; $app.store().remove('o')"),
        ("values", "new DateTime('2026-01-02 03:04:05Z').time().addDate(1, 1, 1).string(); new DynamicModel({ a: 0, b: [], c: {} }).c"),
        ("messages and headers", "const m = new MailerMessage({ to: [{ address: 'a@example.test' }], headers: { a: 'b' } }); m.to.push({ address: 'b@example.test' }); m.headers.c = 'd'; JSON.stringify(m)"),
        ("commands and flags", "const c = new Command({ use: 'x', run: () => {} }); c.flags().string('name', 'a', 'usage'); c.validArgs = ['a', 'b']; c.validArgs.push('c'); c.flags().lookup('name').value.string()"),
        ("hooks", "const h = $app.onModelValidate('none'); h.length()"),
        ("errors", "try { throw new BadRequestError('x', { a: new ValidationError('c', 'm') }) } catch (e) { String(e) } try { $app.findRecordById() } catch (e) { e.value }"),
        ("a handler left in a cycle", "const o = { app: $app, f: () => o }; o.self = o; globalThis.cycle = o"),
    }) Equal("a hooks VM leaves no handles: " + name, 0L, Left(code));
}

// ---- Functions that a template may call in another VM ---------------------------------------------------------------
{
    var app = new SmrutiApp([]);
    var templates = new TemplateRegistry();
    using JsRuntime first = new(), second = new();
    foreach (var rt in new[] { first, second }) CoreBinds.Bind(rt, app, "hooks", templates);
    object? Function(string code)
    {
        var v = first.Vm.Eval(code);
        try { return first.Vm.ExportWithFunctions(v); }
        finally { first.Vm.Free(v); }
    }
    Check("a Go function is itself", Function("$security.md5") is HostFunction { Self: null, Length: 1 } f && GoFuncs.TypeOf(f).Name == "func(string) string");
    Check("a method that was read stays bound to its object", Function("$app.isTransactional") is HostFunction { Signature: HostFunction.Method, Length: 0 } m && ReferenceEquals(m.Self, app));
    Check("in an object too", Function("({ a: [$filepath.join] })") is Dictionary<string, object?> { Count: 1 } d && d["a"] is List<object?> { Count: 1 } l && l[0] is HostFunction);
    foreach (var (name, code) in new[]
    {
        ("a script's function", "(x) => x"), ("one of the engine", "Math.max"), ("one of this VM only", "$apis.requireAuth"), ("a constructor", "Record"),
        ("one bound with an argument", "$security.md5.bind(null, 'a')"), ("a method of the class, without an object", "Object.getPrototypeOf($app).isTransactional"),
    }) Check("not " + name, Function(code) is JsFunctionMarker or null, name);
    Exec(first.Vm, "$template.addFuncs({ md5: $security.md5, table: $app.isTransactional })");
    Equal("the other VM calls them", "900150983cd24fb0d6963f7d28e17f72 false", Run(second.Vm, "$template.loadString('{{md5 .}} {{table}}').render('abc')"));
}

// ---- VM start and size ----------------------------------------------------------------------------------------------
{
    var handles = JsVm.LiveHandles;
    var starts = new List<double>();
    long heap = 0;
    for (var i = 0; i < 200; i++)
    {
        var sw = Stopwatch.StartNew();
        var vm = new JsVm();
        starts.Add(sw.Elapsed.TotalMicroseconds);
        heap = vm.Memory().MallocSize;
        vm.Set(vm.Global, "f", vm.NewFunction("f", 0, (_, _, _) => JSValue.Undefined));
        vm.Free(vm.NewHostObject(new Counter()));
        vm.Dispose();
    }
    Equal("handles freed with the VMs", handles, JsVm.LiveHandles);
    timings.Add($"| new VM (runtime and context) | {Median(starts):0} µs |");
    timings.Add($"| heap of a new VM | {heap / 1024.0:0} KB |");
    var vmEval = new JsVm();
    var evals = new List<double>();
    for (var i = 0; i < 2000; i++)
    {
        var sw = Stopwatch.StartNew();
        vmEval.Free(vmEval.Eval("var o = {a: 1, b: [1, 2, 3]}; JSON.stringify(o)"));
        evals.Add(sw.Elapsed.TotalMicroseconds);
    }
    vmEval.Dispose();
    timings.Add($"| eval of a one-line script | {Median(evals):0.0} µs |");
}

Console.WriteLine();
Console.WriteLine("| Thread | JavaScript stack allowed | Recursion depth reached |");
Console.WriteLine("|---|---|---|");
foreach (var row in stackRows) Console.WriteLine(row);
Console.WriteLine();
Console.WriteLine("| Measure (indicative, one machine) | Median |");
Console.WriteLine("|---|---|");
foreach (var row in timings) Console.WriteLine(row);
Console.WriteLine();
if (failures == 0)
{
    Console.WriteLine($"jsvm: all checks passed ({checks} checks)");
    return 0;
}
Console.WriteLine($"jsvm: {failures} of {checks} checks failed");
return 1;

// The ThrowError kinds, as a host function throws them into JavaScript.
string KindsCheck(JsVm vm)
{
    vm.Set(vm.Global, "throwKind", vm.NewFunction("throwKind", 1, (v, _, a) => v.ThrowError((JsErrorKind)(int)v.ToNumber(a[0]), "k")));
    return Run(vm, "[1, 2, 0].map(k => { try { throwKind(k) } catch (e) { return e.name } }).join(' ')") as string ?? "";
}

sealed class Counter
{
    public int N;
}
