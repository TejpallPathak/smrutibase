
namespace SmrutiBase.Tests;

/// <summary>
/// PocketBase's own tests of its tools/cron package (cron_test.go, job_test.go, schedule_test.go; MIT License, Copyright
/// (c) 2022 - present, Gani Georgiev) on the port in Core/Cron.cs. Go's Add returns an error; here it throws. Go runs its
/// start and stop test in fake time; here it waits for the first tick and counts the others, 100 ms or more away from the
/// next one, so nothing else runs beside these tests.
/// </summary>
[Collection(Timing.Alone)]
public class CronTests
{
    private static string ScheduleJson(CronSchedule s)
    {
        static string Set(IReadOnlySet<int> set) =>
            "{" + string.Join(",", set.Select(v => v.ToString(System.Globalization.CultureInfo.InvariantCulture)).Order(StringComparer.Ordinal).Select(k => $"\"{k}\":{{}}")) + "}";
        return $"{{\"minutes\":{Set(s.Minutes)},\"hours\":{Set(s.Hours)},\"days\":{Set(s.Days)},\"months\":{Set(s.Months)},\"daysOfWeek\":{Set(s.DaysOfWeek)}}}";
    }

    private static string? AddError(Action add)
    {
        try { add(); return null; }
        catch (ArgumentException ex) { return ex.Message; }
    }

    [Fact]
    public void New()
    {
        var c = new Cron();
        Assert.True(c.Interval == TimeSpan.FromMinutes(1), $"CronNew: expected interval 1m, got {c.Interval}");
        Assert.True(c.Timezone.Id == TimeZoneInfo.Utc.Id, $"CronNew: expected UTC, got {c.Timezone.Id}");
        Assert.True(c.Total() == 0, "CronNew: expected no jobs");
        Assert.True(!c.HasStarted(), "CronNew: expected the ticker not to run");
    }

    [Fact]
    public void SetInterval_and_SetTimezone()
    {
        var c = new Cron();
        c.SetInterval(TimeSpan.FromMinutes(2));
        Assert.True(c.Interval == TimeSpan.FromMinutes(2), $"CronSetInterval: expected 2m, got {c.Interval}");
        var tokyo = TimeZoneInfo.FindSystemTimeZoneById("Asia/Tokyo");
        c.SetTimezone(tokyo);
        Assert.True(c.Timezone.Id == tokyo.Id, $"CronSetTimezone: expected {tokyo.Id}, got {c.Timezone.Id}");
    }

    [Fact]
    public void Add_and_Remove()
    {
        var c = new Cron();
        var nilError = AddError(() => c.Add("test0", "* * * * *", (Action)null!));
        Assert.True(nilError == "failed to add new cron job: fn must be non-nil function", $"CronAdd: nil function error, got {nilError}");
        var exprError = AddError(() => c.Add("test1", "invalid", () => { }));
        Assert.True(exprError == "failed to add new cron job: invalid cron expression - must be a valid macro or to have exactly 5 space separated segments",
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
        Assert.True(ids == "test3,test2,test5", $"CronAddAndRemove: expected jobs test3,test2,test5, got {ids}");
        const string Test2 = """{"minutes":{"1":{}},"hours":{"2":{}},"days":{"3":{}},"months":{"4":{}},"daysOfWeek":{"5":{}}}""";
        const string Test3 = """{"minutes":{"0":{},"1":{},"10":{},"11":{},"12":{},"13":{},"14":{},"15":{},"16":{},"17":{},"18":{},"19":{},"2":{},"20":{},"21":{},"22":{},"23":{},"24":{},"25":{},"26":{},"27":{},"28":{},"29":{},"3":{},"30":{},"31":{},"32":{},"33":{},"34":{},"35":{},"36":{},"37":{},"38":{},"39":{},"4":{},"40":{},"41":{},"42":{},"43":{},"44":{},"45":{},"46":{},"47":{},"48":{},"49":{},"5":{},"50":{},"51":{},"52":{},"53":{},"54":{},"55":{},"56":{},"57":{},"58":{},"59":{},"6":{},"7":{},"8":{},"9":{}},"hours":{"0":{},"1":{},"10":{},"11":{},"12":{},"13":{},"14":{},"15":{},"16":{},"17":{},"18":{},"19":{},"2":{},"20":{},"21":{},"22":{},"23":{},"3":{},"4":{},"5":{},"6":{},"7":{},"8":{},"9":{}},"days":{"1":{},"10":{},"11":{},"12":{},"13":{},"14":{},"15":{},"16":{},"17":{},"18":{},"19":{},"2":{},"20":{},"21":{},"22":{},"23":{},"24":{},"25":{},"26":{},"27":{},"28":{},"29":{},"3":{},"30":{},"31":{},"4":{},"5":{},"6":{},"7":{},"8":{},"9":{}},"months":{"1":{},"10":{},"11":{},"12":{},"2":{},"3":{},"4":{},"5":{},"6":{},"7":{},"8":{},"9":{}},"daysOfWeek":{"0":{},"1":{},"2":{},"3":{},"4":{},"5":{},"6":{}}}""";
        foreach (var (id, expected) in new[] { ("test2", Test2), ("test3", Test3), ("test5", Test2) })
        {
            var job = jobs.FirstOrDefault(j => j.Id == id);
            Assert.True(job is not null && ScheduleJson(job.Schedule) == expected, $"CronAddAndRemove: schedule of {id}");
        }
    }

    [Fact]
    public void RemoveAll_and_Total()
    {
        var c = new Cron();
        Assert.True(c.Total() == 0, "CronTotal: expected 0");
        c.Add("test1", "* * * * *", () => { });
        c.Add("test2", "* * * * *", () => { });
        c.Add("test1", "* * * * *", () => { }); // overwrite
        Assert.True(c.Total() == 2, $"CronTotal: expected 2, got {c.Total()}");
        c.Add("test3", "* * * * *", () => { });
        Assert.True(c.Total() == 3, $"CronRemoveAll: expected 3, got {c.Total()}");
        c.RemoveAll();
        Assert.True(c.Total() == 0 && c.Jobs().Count == 0, "CronRemoveAll: expected 0");
    }

    [Fact]
    public async Task Jobs()
    {
        var c = new Cron();
        var calls = "";
        c.Add("a", "1 * * * *", () => { calls += "a"; });
        c.Add("b", "2 * * * *", () => { calls += "b"; });
        c.Add("b", "@hourly", async () => { await Task.Yield(); calls += "b"; }); // overwrite, async
        var jobs = c.Jobs();
        Assert.True(jobs.Count == 2, $"CronJobs: expected 2 jobs, got {jobs.Count}");
        foreach (var j in jobs) await j.RunAsync();
        Assert.True(calls == "ab", $"CronJobs: expected calls \"ab\", got \"{calls}\"");
        Assert.True(jobs[0].Id == "a" && jobs[0].Expression == "1 * * * *", "JobId and JobExpr");
        Assert.True(jobs[1].Expression == "0 * * * *", $"JobExpr: a macro lists as its expression, got {jobs[1].Expression}");
        jobs.RemoveAt(0); // Jobs() is a copy
        Assert.True(c.Total() == 2, "CronJobs: Jobs() returns a copy");
    }

    [Fact]
    public async Task Start_and_Stop_in_real_time()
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
        Assert.True(!c.HasStarted(), "CronStartStop: the ticker runs only from the first tick");
        await Runs(1);
        Assert.True(c.HasStarted(), "CronStartStop: the ticker runs after the first tick");
        await Runs(3);
        c.Stop();
        c.Stop(); // a second stop does nothing
        await Task.Delay(50); // the jobs run in the background
        var stopped = Volatile.Read(ref test1);
        Assert.True(stopped >= 3 && Volatile.Read(ref test2) == stopped, $"CronStartStop: both jobs run at each tick, got {test1} and {test2}");
        Assert.True(!c.HasStarted(), "CronStartStop: stopped");
        await Task.Delay(600);
        Assert.True(Volatile.Read(ref test1) == stopped, $"CronStartStop: no runs after Stop, got {test1 - stopped}");

        // resume
        c.Start();
        await Runs(stopped + 5);
        c.Stop();
        await Task.Delay(50);
        Assert.True(Volatile.Read(ref test1) == Volatile.Read(ref test2), $"CronStartStop: both jobs run after the restart, got {test1} and {test2}");

        // Waits until the first job has run this often. A busy machine may take longer, but the ticks never come early: from
        // the first run seen here to the last there are at least the intervals between them.
        async Task Runs(int count)
        {
            var before = Volatile.Read(ref test1);
            var waited = System.Diagnostics.Stopwatch.StartNew();
            while (Volatile.Read(ref test1) < count && waited.ElapsedMilliseconds < 10_000) await Task.Delay(5);
            Assert.True(Volatile.Read(ref test1) >= count, $"CronStartStop: {test1} of {count} runs after {waited.ElapsedMilliseconds} ms");
            var least = (count - before - 1) * 250 - 50;
            Assert.True(waited.ElapsedMilliseconds >= least, $"CronStartStop: {count - before} runs in {waited.ElapsedMilliseconds} ms, at least {least} expected");
        }
    }

    [Fact]
    public async Task A_job_that_throws_stops_nothing()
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
        Assert.True(Volatile.Read(ref ran) >= 3, $"FireAndForget: the other job kept running, ran {ran} times");
    }

    [Fact]
    public void NewMoment()
    {
        var m = CronMoment.From(new DateTime(2023, 5, 9, 15, 20, 0, DateTimeKind.Utc));
        Assert.True(m == new CronMoment(20, 15, 9, 5, 2), $"NewMoment: got {m}");
    }

    [Fact]
    public void NewSchedule() =>
        GoTable.Run("tools/cron/schedule_test.go:TestNewSchedule", row =>
            GoTable.Fails(row.Flag("expectError"), () => ScheduleJson(CronSchedule.Parse(row.Text("cronExpr"))), row.Text("expectSchedule")));

    [Fact]
    public void ScheduleIsDue() =>
        GoTable.Run("tools/cron/schedule_test.go:TestScheduleIsDue", row =>
        {
            var m = row.GetProperty("moment");
            var moment = new CronMoment(m.Number("Minute"), m.Number("Hour"), m.Number("Day"), m.Number("Month"), m.Number("DayOfWeek"));
            return GoTable.Equal(row.Flag("expected"), CronSchedule.Parse(row.Text("cronExpr")).IsDue(moment));
        });
}
