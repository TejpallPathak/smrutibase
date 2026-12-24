using System.Diagnostics;
using System.Globalization;

namespace SmrutiBase;

/// <summary>
/// A crontab-like scheduler, ported from PocketBase's tools/cron: jobs with an id and a cron expression, checked on
/// every tick (each minute by default, at :00 of the minute, in UTC by default). A due job runs in the background, as
/// Go's <c>routine.FireAndForget</c> runs it: an exception it throws is printed to stderr and doesn't stop the scheduler.
/// The app's scheduler is <see cref="SmrutiApp.Cron"/>; it runs only while the app serves.
/// </summary>
public sealed class Cron
{
    // .NET's timers can fire up to one system clock tick (about 16 ms on Windows) before their due time, where Go's
    // fire after it. Each tick waits this much past its boundary, so the time it reads is in the minute it is meant for.
    private static readonly TimeSpan Guard = TimeSpan.FromMilliseconds(50);

    private readonly Lock _mux = new();
    private TimeZoneInfo _timezone = TimeZoneInfo.Utc;
    private GoLocation? _location; // set by a script: Go's zone, read instead of _timezone
    private TimeSpan _interval = TimeSpan.FromMinutes(1);
    private List<CronJob> _jobs = [];
    private Timer? _startTimer;
    private Timer? _ticker;
    private long _run;          // bumped by Stop: a timer callback from an earlier start does nothing
    private long _origin;       // Stopwatch timestamp of the first tick's boundary (plus the guard)
    private TimeSpan _tickEvery; // the interval the ticker was started with
    private long _nextTick;     // the index of the ticker's next boundary after _origin

    /// <summary>The tick interval (Go's default: one minute).</summary>
    public TimeSpan Interval
    {
        get { lock (_mux) return _interval; }
    }

    /// <summary>The time zone the jobs' schedules are read in (UTC by default).</summary>
    public TimeZoneInfo Timezone
    {
        get { lock (_mux) return _timezone; }
    }

    /// <summary>Changes the tick interval (it usually should be one minute or more) and restarts a started ticker.</summary>
    public void SetInterval(TimeSpan d)
    {
        // Go's time.NewTicker panics on a non-positive interval.
        if (d <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(d), "non-positive interval for NewTicker");
        bool wasStarted;
        lock (_mux)
        {
            wasStarted = _ticker is not null;
            _interval = d;
        }
        if (wasStarted) Start();
    }

    /// <summary>Changes the time zone the schedules are read in.</summary>
    public void SetTimezone(TimeZoneInfo timezone)
    {
        ArgumentNullException.ThrowIfNull(timezone);
        lock (_mux) (_timezone, _location) = (timezone, null);
    }

    /// <summary>The same with one of Go's zones (a script's <c>new Timezone(name)</c>), whose names .NET may not know.</summary>
    internal void SetTimezone(GoLocation location)
    {
        lock (_mux) _location = location;
    }

    /// <summary>
    /// Registers a job. A job with the same id is replaced (and moves to the end of <see cref="Jobs"/>). The expression
    /// is a cron expression ("0 */3 * * *") or a macro (<see cref="CronSchedule"/>). Throws <see cref="ArgumentException"/>
    /// with PocketBase's message ("failed to add new cron job: ...") when the function is null or the expression invalid.
    /// </summary>
    public void Add(string jobId, string cronExpr, Action fn)
    {
        if (fn is null) throw new ArgumentException("failed to add new cron job: fn must be non-nil function");
        Add(jobId, cronExpr, () => { fn(); return Task.CompletedTask; });
    }

    /// <inheritdoc cref="Add(string, string, Action)"/>
    public void Add(string jobId, string cronExpr, Func<Task> fn)
    {
        if (fn is null) throw new ArgumentException("failed to add new cron job: fn must be non-nil function");
        CronSchedule schedule;
        try { schedule = CronSchedule.Parse(cronExpr); }
        catch (FormatException ex) { throw new ArgumentException("failed to add new cron job: " + ex.Message); }
        lock (_mux)
        {
            _jobs.RemoveAll(j => j.Id == jobId);
            _jobs.Add(new CronJob(jobId, schedule, fn));
        }
    }

    /// <summary>Removes the job with this id (nothing happens when there is none).</summary>
    public void Remove(string jobId)
    {
        lock (_mux) _jobs.RemoveAll(j => j.Id == jobId);
    }

    /// <summary>Removes every job.</summary>
    public void RemoveAll()
    {
        lock (_mux) _jobs = [];
    }

    /// <summary>The number of registered jobs.</summary>
    public int Total()
    {
        lock (_mux) return _jobs.Count;
    }

    /// <summary>A copy of the registered jobs, in the order they were added.</summary>
    public List<CronJob> Jobs()
    {
        lock (_mux) return [.. _jobs];
    }

    /// <summary>Stops the ticker (if started). <see cref="Start"/> resumes it.</summary>
    public void Stop()
    {
        lock (_mux)
        {
            _run++;
            _startTimer?.Dispose();
            _startTimer = null;
            _ticker?.Dispose();
            _ticker = null;
        }
    }

    /// <summary>
    /// Starts the ticker, restarting it when it already runs: the first tick comes at the next multiple of the interval
    /// (:00 of the next minute by default) and runs the due jobs at once, then one tick follows each interval.
    /// </summary>
    public void Start()
    {
        Stop();
        lock (_mux)
        {
            // Go's now.Add(interval).Truncate(interval): a multiple of the interval since the zero time (DateTime counts
            // its ticks from the same year 1).
            var now = DateTime.UtcNow;
            var next = now + _interval;
            next = new DateTime(next.Ticks - next.Ticks % _interval.Ticks, DateTimeKind.Utc);
            var delay = next - now + Guard;
            var run = _run;
            _origin = Stopwatch.GetTimestamp() + (long)(delay.TotalSeconds * Stopwatch.Frequency);
            _tickEvery = _interval;
            _startTimer = new Timer(_ => Begin(run), null, delay, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>Whether the ticker runs: false after <see cref="Start"/> until its first tick, as in PocketBase.</summary>
    public bool HasStarted()
    {
        lock (_mux) return _ticker is not null;
    }

    private void Begin(long run)
    {
        lock (_mux)
        {
            if (run != _run) return;
            _ticker = new Timer(_ => Tick(run), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            _nextTick = 1;
            Arm();
        }
        RunDue(DateTime.UtcNow); // the first tick runs at once
    }

    private void Tick(long run)
    {
        lock (_mux)
        {
            if (run != _run) return;
            Arm();
        }
        RunDue(DateTime.UtcNow);
    }

    // Arms the ticker for its next boundary, _origin + _nextTick * interval. As Go's ticker, it keeps to that schedule
    // (no drift) and skips the boundaries already past.
    private void Arm()
    {
        var elapsed = Stopwatch.GetElapsedTime(_origin);
        if (elapsed >= TimeSpan.Zero) _nextTick = Math.Max(_nextTick, elapsed.Ticks / _tickEvery.Ticks + 1);
        var due = TimeSpan.FromTicks(_nextTick * _tickEvery.Ticks) - elapsed;
        _nextTick++;
        _ticker!.Change(due < TimeSpan.Zero ? TimeSpan.Zero : due, Timeout.InfiniteTimeSpan);
    }

    /// <summary>Runs, each in the background, the jobs whose schedule matches <paramref name="utc"/> in the time zone.</summary>
    private void RunDue(DateTime utc)
    {
        List<CronJob> due = [];
        lock (_mux)
        {
            var moment = _location is { } location
                ? utc.AddSeconds(location.Lookup(GoInstant.From(utc)).Offset)
                : TimeZoneInfo.ConvertTimeFromUtc(utc, _timezone);
            foreach (var j in _jobs)
                if (j.Schedule.IsDue(moment)) due.Add(j);
        }
        foreach (var j in due) Routine.FireAndForget(j.RunAsync);
    }
}

/// <summary>A registered cron job (PocketBase's <c>cron.Job</c>). Its JSON is <c>{"id": ..., "expression": ...}</c>.</summary>
public sealed class CronJob : IGoJsonMarshaler
{
    private readonly Func<Task> _fn;

    internal CronJob(string id, CronSchedule schedule, Func<Task> fn) => (Id, Schedule, _fn) = (id, schedule, fn);

    string? IGoJsonMarshaler.MarshalGoJson() => "{\"id\":" + GoJsonWriter.TryMarshal(Id) + ",\"expression\":" + GoJsonWriter.TryMarshal(Expression) + "}";

    /// <summary>The job's id.</summary>
    public string Id { get; }

    /// <summary>The schedule's expression, macros expanded ("@daily" is "0 0 * * *").</summary>
    public string Expression => Schedule.Expression;

    /// <summary>The parsed schedule.</summary>
    internal CronSchedule Schedule { get; }

    /// <summary>Runs the job's function (and waits for it, unlike the scheduler and <c>POST /api/crons/{id}</c>).</summary>
    public async Task RunAsync() => await _fn();
}

/// <summary>Go's tools/routine: runs a function in the background and reports, rather than throws, what it throws.</summary>
internal static class Routine
{
    /// <summary>
    /// Go's <c>routine.FireAndForget</c>: runs <paramref name="f"/> on the thread pool. An exception is printed to stderr
    /// as Go prints a recovered panic ("[FireAndForget] RECOVERED FROM PANIC: ..." and the stack, each with Go's log time).
    /// </summary>
    public static void FireAndForget(Func<Task> f) => _ = Task.Run(async () =>
    {
        try { await f(); }
        catch (Exception ex)
        {
            var time = DateTime.Now.ToString("yyyy/MM/dd HH:mm:ss", CultureInfo.InvariantCulture); // Go's log.LstdFlags
            Console.Error.Write($"{time} [FireAndForget] RECOVERED FROM PANIC: {ex.Message}\n{time} {ex.StackTrace}\n");
        }
    });
}

/// <summary>A single time moment as a cron schedule reads it (PocketBase's <c>cron.Moment</c>; Sunday is day 0).</summary>
internal readonly record struct CronMoment(int Minute, int Hour, int Day, int Month, int DayOfWeek)
{
    /// <summary>PocketBase's NewMoment.</summary>
    public static CronMoment From(DateTime time) => new(time.Minute, time.Hour, time.Day, time.Month, (int)time.DayOfWeek);
}

/// <summary>
/// A 5-field cron schedule (minute hour day month weekday) parsed like PocketBase's tools/cron, with the same
/// macros and error messages. Unlike classic cron, a time is due only when every field matches.
/// </summary>
internal sealed class CronSchedule
{
    private static readonly Dictionary<string, string> Macros = new(StringComparer.Ordinal)
    {
        ["@yearly"] = "0 0 1 1 *", ["@annually"] = "0 0 1 1 *", ["@monthly"] = "0 0 1 * *", ["@weekly"] = "0 0 * * 0",
        ["@daily"] = "0 0 * * *", ["@midnight"] = "0 0 * * *", ["@hourly"] = "0 * * * *",
    };

    private CronSchedule(string expression, HashSet<int> minutes, HashSet<int> hours, HashSet<int> days, HashSet<int> months, HashSet<int> daysOfWeek) =>
        (Expression, Minutes, Hours, Days, Months, DaysOfWeek) = (expression, minutes, hours, days, months, daysOfWeek);

    /// <summary>The expression, macros expanded.</summary>
    public string Expression { get; }

    public IReadOnlySet<int> Minutes { get; }
    public IReadOnlySet<int> Hours { get; }
    public IReadOnlySet<int> Days { get; }
    public IReadOnlySet<int> Months { get; }
    public IReadOnlySet<int> DaysOfWeek { get; }

    /// <summary>
    /// PocketBase's NewSchedule: a macro (@yearly, @annually, @monthly, @weekly, @daily, @midnight, @hourly) or 5 segments
    /// separated by single spaces, each a wildcard (*), a value, a range (1-30), a step (*/n or 1-30/n) or a list of those
    /// (1,2,10-20/n). Throws <see cref="FormatException"/> with PocketBase's raw message.
    /// </summary>
    public static CronSchedule Parse(string expression)
    {
        if (Macros.TryGetValue(expression, out var expanded)) expression = expanded;
        var segments = expression.Split(' ');
        if (segments.Length != 5)
            throw new FormatException("invalid cron expression - must be a valid macro or to have exactly 5 space separated segments");
        return new CronSchedule(expression, Segment(segments[0], 0, 59), Segment(segments[1], 0, 23), Segment(segments[2], 1, 31),
            Segment(segments[3], 1, 12), Segment(segments[4], 0, 6));
    }

    /// <summary>Whether every field of the moment matches.</summary>
    public bool IsDue(CronMoment m) =>
        Minutes.Contains(m.Minute) && Hours.Contains(m.Hour) && Days.Contains(m.Day) &&
        DaysOfWeek.Contains(m.DayOfWeek) && Months.Contains(m.Month);

    /// <summary>Whether every field of the time matches (the time as the scheduler reads it, in its zone).</summary>
    public bool IsDue(DateTime time) => IsDue(CronMoment.From(time));

    private static HashSet<int> Segment(string segment, int min, int max)
    {
        var slots = new HashSet<int>();
        foreach (var part in segment.Split(','))
        {
            var stepParts = part.Split('/');
            int step;
            switch (stepParts.Length)
            {
                case 1: step = 1; break;
                case 2:
                    step = Atoi(stepParts[1]);
                    if (step < 1 || step > max) throw new FormatException($"invalid segment step boundary - the step must be between 1 and the {max}");
                    break;
                default: throw new FormatException("invalid segment step format - must be in the format */n or 1-30/n");
            }

            int from, to;
            if (stepParts[0] == "*") (from, to) = (min, max);
            else
            {
                var range = stepParts[0].Split('-');
                switch (range.Length)
                {
                    case 1:
                        if (step != 1) throw new FormatException("invalid segment step - step > 1 could be used only with the wildcard or range format");
                        from = Atoi(range[0]);
                        if (from < min || from > max) throw new FormatException("invalid segment value - must be between the min and max of the segment");
                        to = from;
                        break;
                    case 2:
                        from = Atoi(range[0]);
                        if (from < min || from > max) throw new FormatException($"invalid segment range minimum - must be between {min} and {max}");
                        to = Atoi(range[1]);
                        if (to < from || to > max) throw new FormatException($"invalid segment range maximum - must be between {from} and {max}");
                        break;
                    default: throw new FormatException("invalid segment range format - the range must have 1 or 2 parts");
                }
            }
            for (var i = from; i <= to; i += step) slots.Add(i);
        }
        return slots;
    }

    /// <summary>Go's strconv.Atoi, including its error text.</summary>
    private static int Atoi(string s)
    {
        var digits = s.Length > 0 && s[0] is '+' or '-' ? s[1..] : s;
        if (digits.Length == 0 || !digits.All(char.IsAsciiDigit))
            throw new FormatException($"strconv.Atoi: parsing {GoQuote(s)}: invalid syntax");
        if (!long.TryParse(s, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var v))
            throw new FormatException($"strconv.Atoi: parsing {GoQuote(s)}: value out of range");
        // Values beyond int but within Go's 64-bit int parse fine there and then fail the range checks; clamp to keep that.
        return (int)Math.Clamp(v, int.MinValue, int.MaxValue);
    }

    private static string GoQuote(string s) => "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
}
