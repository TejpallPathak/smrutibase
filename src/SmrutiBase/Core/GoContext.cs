namespace SmrutiBase;

/// <summary>
/// Go's context.Context as PocketBase hands it to scripts (<c>$app.context()</c>, <c>new Context(...)</c>, <c>new
/// TimeoutContext(...)</c>): values looked up through its parents, a deadline, and a cancel function. A query run by an app
/// with one (<c>$app.withContext(ctx)</c>) fails once it is over.
/// </summary>
internal sealed class GoContext
{
    public const string CanceledText = "context canceled", DeadlineText = "context deadline exceeded";

    /// <summary>Go's context.Background(): never over, no values.</summary>
    public static readonly GoContext Background = new(null);

    private readonly GoContext? _parent;
    private readonly object? _key, _value;
    // The deadline on the monotonic clock (Environment.TickCount64) and as a time; long.MaxValue: none of its own.
    private readonly long _deadlineMs = long.MaxValue;
    private readonly GoTime? _deadline;
    private volatile bool _canceled;

    private GoContext(GoContext? parent) => _parent = parent;

    private GoContext(GoContext parent, object key, object? value) : this(parent) => (_key, _value) = (key, value);

    private GoContext(GoContext parent, long timeoutMs) : this(parent)
    {
        _deadlineMs = Environment.TickCount64 + timeoutMs;
        _deadline = GoTime.From(DateTime.Now.AddMilliseconds(timeoutMs));
    }

    /// <summary>Go's context.WithValue.</summary>
    public GoContext WithValue(object key, object? value) => new(this, key, value);

    /// <summary>Go's context.WithTimeout; <see cref="Cancel"/> is its cancel function.</summary>
    public GoContext WithTimeout(long seconds) => new(this, Math.Clamp(seconds, -1, int.MaxValue) * 1000);

    /// <summary>The context this one was made from.</summary>
    public GoContext? Parent => _parent;

    /// <summary>Whether <see cref="WithValue"/> made it.</summary>
    public bool HasValue => _key is not null;

    /// <summary>Go's String of a context made by context.Background and WithValue.</summary>
    public override string ToString() => _parent is null ? "context.Background"
        : _key is null ? _parent + ".WithDeadline(" + _deadline + ")"
        : _parent + ".WithValue(" + Text(_key) + ", " + Text(_value) + ")";

    // context's stringify: a string as it is, nil, or the name of the type
    private static string Text(object? value) => value switch
    {
        null => "<nil>",
        string s => s,
        GoContext c => c.ToString(),
        long => "int64",
        double => "float64",
        bool => "bool",
        System.Collections.IDictionary => "map[string]interface {}",
        System.Collections.IList => "[]interface {}",
        _ => "*" + value.GetType().Name,
    };

    public object? Value(object? key)
    {
        for (var c = this; c is not null; c = c._parent)
            if (c._key is not null && c._key.Equals(key)) return c._value;
        return null;
    }

    /// <summary>Ends the context (and those made from it) with "context canceled", unless it is over already.</summary>
    public void Cancel()
    {
        if (Err() is null) _canceled = true;
    }

    /// <summary>Why the context is over ("context canceled", "context deadline exceeded"), or null while it isn't.</summary>
    public string? Err()
    {
        for (var c = this; c is not null; c = c._parent)
        {
            if (c._canceled) return CanceledText;
            if (c._deadlineMs != long.MaxValue && Environment.TickCount64 >= c._deadlineMs) return DeadlineText;
        }
        return null;
    }

    /// <summary>The earliest deadline of the context and its parents on the monotonic clock; long.MaxValue without one.</summary>
    public long DeadlineMs
    {
        get
        {
            var ms = long.MaxValue;
            for (var c = this; c is not null; c = c._parent) ms = Math.Min(ms, c._deadlineMs);
            return ms;
        }
    }

    /// <summary>Go's Deadline(): the time the context ends by itself, or null without a deadline.</summary>
    public GoTime? Deadline()
    {
        GoContext? first = null;
        for (var c = this; c is not null; c = c._parent)
            if (c._deadline is not null && (first is null || c._deadlineMs < first._deadlineMs)) first = c;
        return first?._deadline;
    }
}
