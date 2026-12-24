// Verifies SmrutiBase's Hook<T>, TaggedHook<T> and HookEvent, the C# port of PocketBase's tools/hook package, and Cron,
// CronJob and CronSchedule, the port of its tools/cron package, with PocketBase's own test cases (tools/hook/hook_test.go,
// tagged_test.go, event_test.go, tools/cron/cron_test.go, job_test.go, schedule_test.go; MIT License, Copyright (c) 2022 -
// present, Gani Georgiev). Go handlers return an error; here they throw, so "returns an error" becomes "throws".
// Then the database layer's own checks (DbChecks.cs).
using SmrutiBase;

var failures = 0;
var count = 0;
void Check(bool ok, string what)
{
    count++;
    if (!ok) { failures++; Console.WriteLine("FAIL " + what); }
}

// TestHookAddHandlerAndAdd
{
    var calls = "";
    var h = new Hook<HookEvent>();
    h.BindFunc(e => { calls += "1"; return e.Next(); });
    h.BindFunc(e => { calls += "2"; return e.Next(); });
    var h3Id = h.BindFunc(e => { calls += "3"; return e.Next(); });
    h.Bind(new HookHandler<HookEvent> { Id = h3Id, Func = e => { calls += "3'"; return e.Next(); } }); // replaces 3
    h.Bind(new HookHandler<HookEvent> { Func = e => { calls += "4"; return e.Next(); }, Priority = -2 });
    h.Bind(new HookHandler<HookEvent> { Func = e => { calls += "5"; return e.Next(); }, Priority = -1 });
    h.Bind(new HookHandler<HookEvent> { Func = e => { calls += "6"; return e.Next(); } });
    // An error after Next() doesn't stop the chain that already ran.
    h.Bind(new HookHandler<HookEvent> { Func = async e => { calls += "7"; await e.Next(); throw new InvalidOperationException("test"); } });
    try
    {
        await h.Trigger(new HookEvent(),
            e => { calls += "8"; return e.Next(); },
            e => { calls += "9"; return Task.CompletedTask; }, // skips next
            e => { calls += "10"; return e.Next(); });
    }
    catch (InvalidOperationException) { }
    Check(h.Length == 7, $"AddHandlerAndAdd: expected 7 handlers, found {h.Length}");
    Check(calls == "45123'6789", $"AddHandlerAndAdd: expected calls \"45123'6789\", got \"{calls}\"");
}

// TestHookLength
{
    var h = new Hook<HookEvent>();
    Check(h.Length == 0, "Length: expected 0");
    h.BindFunc(e => e.Next());
    h.BindFunc(e => e.Next());
    Check(h.Length == 2, $"Length: expected 2, got {h.Length}");
}

// TestHookUnbind
{
    var calls = "";
    var h = new Hook<HookEvent>();
    var id0 = h.BindFunc(e => { calls += "0"; return e.Next(); });
    var id1 = h.BindFunc(e => { calls += "1"; return e.Next(); });
    h.BindFunc(e => { calls += "2"; return e.Next(); });
    h.Bind(new HookHandler<HookEvent> { Func = e => { calls += "3"; return e.Next(); } });
    h.Unbind("missing"); // does nothing, doesn't throw
    Check(h.Length == 4, $"Unbind: expected 4 handlers, got {h.Length}");
    h.Unbind(id1, id0);
    Check(h.Length == 2, $"Unbind: expected 2 handlers, got {h.Length}");
    await h.Trigger(new HookEvent(), e => { calls += "4"; return e.Next(); });
    Check(calls == "234", $"Unbind: expected calls \"234\", got \"{calls}\"");
}

// TestHookUnbindAll
{
    var h = new Hook<HookEvent>();
    h.UnbindAll(); // does nothing, doesn't throw
    h.BindFunc(_ => Task.CompletedTask);
    h.BindFunc(_ => Task.CompletedTask);
    Check(h.Length == 2, $"UnbindAll: expected 2 handlers before, found {h.Length}");
    h.UnbindAll();
    Check(h.Length == 0, $"UnbindAll: expected none after, found {h.Length}");
}

// TestHookTriggerErrorPropagation
{
    var err = new InvalidOperationException("test");
    var scenarios = new (string Name, Func<HookEvent, Task>[] Handlers, Exception? Expected)[]
    {
        ("without error", [e => e.Next(), e => e.Next()], null),
        ("with error", [e => e.Next(), async e => { await e.Next(); throw err; }, e => e.Next()], err),
    };
    foreach (var (name, handlers, expected) in scenarios)
    {
        var h = new Hook<HookEvent>();
        foreach (var handler in handlers) h.BindFunc(handler);
        Exception? result = null;
        try { await h.Trigger(new HookEvent()); }
        catch (Exception ex) { result = ex; }
        Check(ReferenceEquals(result, expected), $"ErrorPropagation {name}: expected {expected?.Message ?? "none"}, got {result?.Message ?? "none"}");
    }
}

// TestTaggedHook
{
    var calls = "";
    var b = new Hook<TagsEvent>();
    b.BindFunc(e => { calls += "f0"; return e.Next(); });

    var hA = new TaggedHook<TagsEvent>(b);
    hA.BindFunc(e => { calls += "a1"; return e.Next(); });
    hA.Bind(new HookHandler<TagsEvent> { Func = e => { calls += "a2"; return e.Next(); }, Priority = -1 });

    var hB = new TaggedHook<TagsEvent>(b, "b1", "b2");
    hB.BindFunc(e => { calls += "b1"; return e.Next(); });
    hB.Bind(new HookHandler<TagsEvent> { Func = e => { calls += "b2"; return e.Next(); }, Priority = -2 });

    var hC = new TaggedHook<TagsEvent>(b, "c1", "c2");
    hC.BindFunc(e => { calls += "c1"; return e.Next(); });
    hC.Bind(new HookHandler<TagsEvent> { Func = e => { calls += "c2"; return e.Next(); }, Priority = -3 });

    var scenarios = new (string[] Tags, string Expected)[]
    {
        ([], "a2f0a1"),
        (["missing"], "a2f0a1"),
        (["b2"], "b2a2f0a1b1"),
        (["c1"], "c2a2f0a1c1"),
        (["b1", "c2"], "c2b2a2f0a1b1c1"),
    };
    foreach (var (tags, expected) in scenarios)
    {
        calls = "";
        await b.Trigger(new TagsEvent(tags));
        Check(calls == expected, $"TaggedHook [{string.Join(",", tags)}]: expected \"{expected}\", got \"{calls}\"");
    }
}

// TestEventNext
{
    var calls = 0;
    var e = new HookEvent();
    Check(e.NextFunc is null, "EventNext: expected no next function");
    e.NextFunc = () => { calls++; return Task.CompletedTask; };
    Check(e.NextFunc is not null, "EventNext: expected a next function");
    await e.Next();
    await e.Next();
    Check(calls == 2, $"EventNext: expected 2 calls, got {calls}");
}

// Beyond PocketBase's tests: a reused event starts a fresh chain, and generated ids are 20 characters and unique.
{
    var calls = "";
    var h = new Hook<HookEvent>();
    h.BindFunc(e => { calls += "a"; return e.Next(); });
    var ev = new HookEvent();
    await h.Trigger(ev, e => { calls += "z"; return e.Next(); });
    await h.Trigger(ev, e => { calls += "y"; return e.Next(); });
    Check(calls == "azay", $"reused event: expected \"azay\", got \"{calls}\"");
    var ids = Enumerable.Range(0, 200).Select(_ => h.BindFunc(e => e.Next())).ToList();
    Check(ids.All(id => id.Length == 20) && ids.Distinct().Count() == 200 && h.Length == 201, "generated ids");
}

// ---- tools/cron (cron_test.go, job_test.go, schedule_test.go): Cron, CronJob and CronSchedule ----
// Go's Add returns an error; here it throws ArgumentException. TestCronStartStop runs in Go's fake time (synctest);
// here it runs in real time, so it waits for the first tick and counts the ticks in windows that keep 100 ms or more
// from the next one.

// The JSON of a schedule as Go writes it with json.Deterministic: each set as an object, keys sorted as strings.
static string ScheduleJson(CronSchedule s)
{
    static string Set(IReadOnlySet<int> set) =>
        "{" + string.Join(",", set.Select(v => v.ToString(System.Globalization.CultureInfo.InvariantCulture)).Order(StringComparer.Ordinal).Select(k => $"\"{k}\":{{}}")) + "}";
    return $"{{\"minutes\":{Set(s.Minutes)},\"hours\":{Set(s.Hours)},\"days\":{Set(s.Days)},\"months\":{Set(s.Months)},\"daysOfWeek\":{Set(s.DaysOfWeek)}}}";
}

static string? AddError(Action add)
{
    try { add(); return null; }
    catch (ArgumentException ex) { return ex.Message; }
}

// TestCronNew
{
    var c = new Cron();
    Check(c.Interval == TimeSpan.FromMinutes(1), $"CronNew: expected interval 1m, got {c.Interval}");
    Check(c.Timezone.Id == TimeZoneInfo.Utc.Id, $"CronNew: expected UTC, got {c.Timezone.Id}");
    Check(c.Total() == 0, "CronNew: expected no jobs");
    Check(!c.HasStarted(), "CronNew: expected the ticker not to run");
}

// TestCronSetInterval, TestCronSetTimezone
{
    var c = new Cron();
    c.SetInterval(TimeSpan.FromMinutes(2));
    Check(c.Interval == TimeSpan.FromMinutes(2), $"CronSetInterval: expected 2m, got {c.Interval}");
    var tokyo = TimeZoneInfo.FindSystemTimeZoneById("Asia/Tokyo");
    c.SetTimezone(tokyo);
    Check(c.Timezone.Id == tokyo.Id, $"CronSetTimezone: expected {tokyo.Id}, got {c.Timezone.Id}");
}

// TestCronAddAndRemove
{
    var c = new Cron();
    var nilError = AddError(() => c.Add("test0", "* * * * *", (Action)null!));
    Check(nilError == "failed to add new cron job: fn must be non-nil function", $"CronAdd: nil function error, got {nilError}");
    var exprError = AddError(() => c.Add("test1", "invalid", () => { }));
    Check(exprError == "failed to add new cron job: invalid cron expression - must be a valid macro or to have exactly 5 space separated segments",
        $"CronAdd: invalid expression error, got {exprError}");
    c.Add("test2", "* * * * *", () => { });
    c.Add("test3", "* * * * *", () => { });
    c.Add("test4", "* * * * *", () => { });
    c.Add("test2", "1 2 3 4 5", () => { }); // overwrite test2
    c.Add("test5", "1 2 3 4 5", () => { });
    c.Remove("test4");
    c.Remove("missing"); // no-op
    var jobs = c.Jobs();
    var ids = string.Join(",", jobs.Select(j => j.Id));
    Check(ids == "test3,test2,test5", $"CronAddAndRemove: expected jobs test3,test2,test5, got {ids}");
    const string Test2 = """{"minutes":{"1":{}},"hours":{"2":{}},"days":{"3":{}},"months":{"4":{}},"daysOfWeek":{"5":{}}}""";
    const string Test3 = """{"minutes":{"0":{},"1":{},"10":{},"11":{},"12":{},"13":{},"14":{},"15":{},"16":{},"17":{},"18":{},"19":{},"2":{},"20":{},"21":{},"22":{},"23":{},"24":{},"25":{},"26":{},"27":{},"28":{},"29":{},"3":{},"30":{},"31":{},"32":{},"33":{},"34":{},"35":{},"36":{},"37":{},"38":{},"39":{},"4":{},"40":{},"41":{},"42":{},"43":{},"44":{},"45":{},"46":{},"47":{},"48":{},"49":{},"5":{},"50":{},"51":{},"52":{},"53":{},"54":{},"55":{},"56":{},"57":{},"58":{},"59":{},"6":{},"7":{},"8":{},"9":{}},"hours":{"0":{},"1":{},"10":{},"11":{},"12":{},"13":{},"14":{},"15":{},"16":{},"17":{},"18":{},"19":{},"2":{},"20":{},"21":{},"22":{},"23":{},"3":{},"4":{},"5":{},"6":{},"7":{},"8":{},"9":{}},"days":{"1":{},"10":{},"11":{},"12":{},"13":{},"14":{},"15":{},"16":{},"17":{},"18":{},"19":{},"2":{},"20":{},"21":{},"22":{},"23":{},"24":{},"25":{},"26":{},"27":{},"28":{},"29":{},"3":{},"30":{},"31":{},"4":{},"5":{},"6":{},"7":{},"8":{},"9":{}},"months":{"1":{},"10":{},"11":{},"12":{},"2":{},"3":{},"4":{},"5":{},"6":{},"7":{},"8":{},"9":{}},"daysOfWeek":{"0":{},"1":{},"2":{},"3":{},"4":{},"5":{},"6":{}}}""";
    foreach (var (id, expected) in new[] { ("test2", Test2), ("test3", Test3), ("test5", Test2) })
    {
        var job = jobs.FirstOrDefault(j => j.Id == id);
        Check(job is not null && ScheduleJson(job.Schedule) == expected, $"CronAddAndRemove: schedule of {id}");
    }
}

// TestCronRemoveAll, TestCronTotal
{
    var c = new Cron();
    Check(c.Total() == 0, "CronTotal: expected 0");
    c.Add("test1", "* * * * *", () => { });
    c.Add("test2", "* * * * *", () => { });
    c.Add("test1", "* * * * *", () => { }); // overwrite
    Check(c.Total() == 2, $"CronTotal: expected 2, got {c.Total()}");
    c.Add("test3", "* * * * *", () => { });
    Check(c.Total() == 3, $"CronRemoveAll: expected 3, got {c.Total()}");
    c.RemoveAll();
    Check(c.Total() == 0 && c.Jobs().Count == 0, "CronRemoveAll: expected 0");
}

// TestCronJobs, TestJobId, TestJobExpr, TestJobRun
{
    var c = new Cron();
    var calls = "";
    c.Add("a", "1 * * * *", () => { calls += "a"; });
    c.Add("b", "2 * * * *", () => { calls += "b"; });
    c.Add("b", "@hourly", async () => { await Task.Yield(); calls += "b"; }); // overwrite, async
    var jobs = c.Jobs();
    Check(jobs.Count == 2, $"CronJobs: expected 2 jobs, got {jobs.Count}");
    foreach (var j in jobs) await j.RunAsync();
    Check(calls == "ab", $"CronJobs: expected calls \"ab\", got \"{calls}\"");
    Check(jobs[0].Id == "a" && jobs[0].Expression == "1 * * * *", "JobId and JobExpr");
    Check(jobs[1].Expression == "0 * * * *", $"JobExpr: a macro lists as its expression, got {jobs[1].Expression}");
    jobs.RemoveAt(0); // Jobs() is a copy
    Check(c.Total() == 2, "CronJobs: Jobs() returns a copy");
}

// TestCronStartStop (in real time)
{
    var c = new Cron();
    c.SetInterval(TimeSpan.FromMilliseconds(250));
    var test1 = 0;
    var test2 = 0;
    c.Add("test1", "* * * * *", () => Interlocked.Increment(ref test1));
    c.Add("test2", "* * * * *", () => Interlocked.Increment(ref test2));
    // Start twice: the second restarts the first's ticker.
    c.Start();
    c.Start();
    Check(!c.HasStarted(), "CronStartStop: the ticker runs only from the first tick");
    var waited = System.Diagnostics.Stopwatch.StartNew();
    while (Volatile.Read(ref test1) == 0 && waited.ElapsedMilliseconds < 2000) await Task.Delay(5);
    Check(c.HasStarted(), "CronStartStop: the ticker runs after the first tick");
    await Task.Delay(600); // ticks at +250 and +500 after the first
    c.Stop();
    c.Stop(); // a second stop does nothing
    await Task.Delay(50); // the jobs run in the background
    Check(Volatile.Read(ref test1) == 3 && Volatile.Read(ref test2) == 3, $"CronStartStop: expected 3 runs each, got {test1} and {test2}");
    Check(!c.HasStarted(), "CronStartStop: stopped");
    await Task.Delay(400);
    Check(Volatile.Read(ref test1) == 3, $"CronStartStop: no runs after Stop, got {test1}");

    // resume: the first tick, then 4 more in 1.1 s
    c.Start();
    waited.Restart();
    while (Volatile.Read(ref test1) == 3 && waited.ElapsedMilliseconds < 2000) await Task.Delay(5);
    await Task.Delay(1100);
    c.Stop();
    await Task.Delay(50);
    Check(Volatile.Read(ref test1) == 8 && Volatile.Read(ref test2) == 8, $"CronStartStop: expected 8 runs each after the restart, got {test1} and {test2}");
}

// A job that throws doesn't stop the others or the scheduler (Go's FireAndForget recovers the panic).
{
    var c = new Cron();
    c.SetInterval(TimeSpan.FromMilliseconds(100));
    var ran = 0;
    c.Add("fails", "* * * * *", () => throw new InvalidOperationException("expected test failure"));
    c.Add("runs", "* * * * *", () => Interlocked.Increment(ref ran));
    var stderr = Console.Error;
    Console.SetError(TextWriter.Null);
    try
    {
        c.Start();
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (Volatile.Read(ref ran) < 3 && waited.ElapsedMilliseconds < 3000) await Task.Delay(5);
        c.Stop();
    }
    finally { Console.SetError(stderr); }
    Check(Volatile.Read(ref ran) >= 3, $"FireAndForget: the other job kept running, ran {ran} times");
}

// TestNewMoment
{
    var m = CronMoment.From(new DateTime(2023, 5, 9, 15, 20, 0, DateTimeKind.Utc));
    Check(m == new CronMoment(20, 15, 9, 5, 2), $"NewMoment: got {m}");
}

// TestNewSchedule: PocketBase's 38 expressions (cron-schedules.json)
{
    var path = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "cron-schedules.json");
    if (!File.Exists(path)) path = "cron-schedules.json";
    using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
    foreach (var v in doc.RootElement.EnumerateArray())
    {
        var expr = v.GetProperty("expr").GetString()!;
        CronSchedule? schedule = null;
        string? error = null;
        try { schedule = CronSchedule.Parse(expr); }
        catch (FormatException ex) { error = ex.Message; }
        if (v.GetProperty("error").GetBoolean()) Check(error is not null, $"NewSchedule {expr}: expected an error");
        else Check(schedule is not null && ScheduleJson(schedule) == v.GetProperty("schedule").GetString(), $"NewSchedule {expr}: {error ?? "schedule differs"}");
    }
}

// TestScheduleIsDue
{
    (string Expr, CronMoment Moment, bool Due)[] scenarios =
    [
        ("* * * * *", new(0, 0, 0, 0, 0), false),
        ("* * * * *", new(1, 1, 1, 1, 1), true),
        ("5 * * * *", new(1, 1, 1, 1, 1), false),
        ("5 * * * *", new(5, 1, 1, 1, 1), true),
        ("* 2-6 * * 2,3", new(1, 2, 1, 1, 1), false),
        ("* 2-6 * * 2,3", new(1, 2, 1, 1, 3), true),
        ("* * 1,2,5,15-18 * *", new(1, 1, 6, 1, 1), false),
        ("* * 1,2,5,15-18/2 * *", new(1, 1, 2, 1, 1), true),
        ("* * 1,2,5,15-18/2 * *", new(1, 1, 18, 1, 1), false),
        ("* * 1,2,5,15-18/2 * *", new(1, 1, 17, 1, 1), true),
    ];
    for (var i = 0; i < scenarios.Length; i++)
    {
        var (expr, moment, due) = scenarios[i];
        Check(CronSchedule.Parse(expr).IsDue(moment) == due, $"ScheduleIsDue {i}-{expr}: expected {due}");
    }
}

await DbChecks.Run(Check);

Console.WriteLine(failures == 0 ? $"all checks passed ({count} checks)" : $"{failures} of {count} checks failed");
return failures == 0 ? 0 : 1;

sealed class TagsEvent(string[] tags) : HookEvent, IHookTagger
{
    public IReadOnlyList<string> Tags => tags;
}
