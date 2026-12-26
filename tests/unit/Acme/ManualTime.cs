namespace SmrutiBase.Tests.Acme;

/// <summary>A clock that a test moves by hand: a wait of 60 days ends when the test says that they are over.</summary>
sealed class ManualTime(DateTimeOffset start) : TimeProvider
{
    private readonly Lock _lock = new();
    private readonly List<Timer> _timers = [];
    private DateTimeOffset _now = start;
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public override DateTimeOffset GetUtcNow() { lock (_lock) return _now; }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new Timer(this, () => callback(state));
        timer.Change(dueTime, period);
        return timer;
    }

    /// <summary>Moves the clock forward to the next moment somebody waits for, and tells how far that was.</summary>
    public async Task<TimeSpan> NextAsync()
    {
        while (true)
        {
            Task changed;
            lock (_lock)
            {
                if (_timers.Where(t => t.Due is not null).MinBy(t => t.Due) is { } next)
                {
                    var step = next.Due!.Value - _now;
                    if (step > TimeSpan.Zero) _now += step; else step = TimeSpan.Zero;
                    next.Due = null;
                    ThreadPool.QueueUserWorkItem(_ => next.Fire());
                    return step;
                }
                changed = _changed.Task;
            }
            // the waits are set by other threads
            await changed.WaitAsync(TimeSpan.FromSeconds(30));
        }
    }

    private sealed class Timer(ManualTime time, Action fire) : ITimer
    {
        public DateTimeOffset? Due;
        public void Fire() => fire();

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (time._lock)
            {
                if (!time._timers.Contains(this)) time._timers.Add(this);
                Due = dueTime == Timeout.InfiniteTimeSpan ? null : time._now + dueTime;
                time._changed.TrySetResult();
                time._changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
            }
            return true;
        }

        public void Dispose() { lock (time._lock) time._timers.Remove(this); }
        public ValueTask DisposeAsync() { Dispose(); return default; }
    }
}
