namespace SmrutiBase;

/// <summary>
/// A value that is read from the database again after each change, by whoever made the change, and then used by
/// everybody: the collections and the settings. Two reads can overlap, and the one that began first may end last. Its
/// value is the older one and must not replace the newer one, which would then be missing until the next change (B92).
/// So a read asks for its number before it begins, and a value goes in only when no later read's is there.
/// </summary>
internal sealed class Newest<T>(T first) where T : class
{
    private readonly Lock _gate = new();
    private long _asked, _used;
    private volatile T _value = first;

    public T Value => _value;

    /// <summary>Call it before reading.</summary>
    public long Ask() => Interlocked.Increment(ref _asked);

    /// <summary>Makes <paramref name="value"/> the one in use, unless a read that was asked for after <paramref name="asked"/> has done so already.</summary>
    public void Use(long asked, T value)
    {
        lock (_gate)
        {
            if (asked < _used) return;
            _used = asked;
            _value = value;
        }
    }
}
