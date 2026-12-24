namespace SmrutiBase;

/// <summary>
/// A thread-safe in-memory key-value store, ported from PocketBase's <c>tools/store</c>. The app's
/// <see cref="SmrutiApp.Store"/> is one, shared by every hook handler and route.
/// </summary>
public sealed class Store<TKey, TValue> where TKey : notnull
{
    private readonly Lock _gate = new();
    private Dictionary<TKey, TValue> _data;

    /// <summary>A store with a shallow copy of <paramref name="data"/> (if any).</summary>
    public Store(IReadOnlyDictionary<TKey, TValue>? data = null) => _data = Copy(data);

    /// <summary>Clears the store and replaces its data with a shallow copy of <paramref name="data"/>.</summary>
    public void Reset(IReadOnlyDictionary<TKey, TValue>? data = null)
    {
        lock (_gate) _data = Copy(data);
    }

    /// <summary>The number of entries.</summary>
    public int Length()
    {
        lock (_gate) return _data.Count;
    }

    /// <summary>Removes every entry.</summary>
    public void RemoveAll() => Reset();

    /// <summary>Removes one entry; nothing happens when the key isn't there.</summary>
    public void Remove(TKey key)
    {
        lock (_gate) _data.Remove(key);
    }

    /// <summary>Whether the key is in the store.</summary>
    public bool Has(TKey key)
    {
        lock (_gate) return _data.ContainsKey(key);
    }

    /// <summary>The key's value, or the type's default when the key isn't there.</summary>
    public TValue? Get(TKey key)
    {
        lock (_gate) return _data.TryGetValue(key, out var v) ? v : default;
    }

    /// <summary>The key's value and whether the key is there (Go's <c>GetOk</c>).</summary>
    public bool TryGet(TKey key, out TValue? value)
    {
        lock (_gate)
        {
            var ok = _data.TryGetValue(key, out var v);
            value = v;
            return ok;
        }
    }

    /// <summary>A shallow copy of every entry.</summary>
    public Dictionary<TKey, TValue> GetAll()
    {
        lock (_gate) return new Dictionary<TKey, TValue>(_data, _data.Comparer);
    }

    /// <summary>Every key.</summary>
    public List<TKey> Keys()
    {
        lock (_gate) return [.. _data.Keys];
    }

    /// <summary>Every value.</summary>
    public List<TValue> Values()
    {
        lock (_gate) return [.. _data.Values];
    }

    /// <summary>Sets (or replaces) the key's value.</summary>
    public void Set(TKey key, TValue value)
    {
        lock (_gate) _data[key] = value;
    }

    /// <summary>Sets the key's value to what <paramref name="fn"/> returns for the old one (the default when missing).</summary>
    public void SetFunc(TKey key, Func<TValue?, TValue> fn)
    {
        lock (_gate) _data[key] = fn(_data.TryGetValue(key, out var old) ? old : default);
    }

    /// <summary>The key's value, or the one <paramref name="setFunc"/> returns, stored first, when the key isn't there.</summary>
    public TValue GetOrSet(TKey key, Func<TValue> setFunc)
    {
        lock (_gate)
        {
            if (!_data.TryGetValue(key, out var v)) _data[key] = v = setFunc();
            return v;
        }
    }

    /// <summary>
    /// Sets (or replaces) the key's value, but adds no new key once the store holds <paramref name="maxAllowedElements"/>
    /// entries; returns false then.
    /// </summary>
    public bool SetIfLessThanLimit(TKey key, TValue value, int maxAllowedElements)
    {
        lock (_gate)
        {
            if (!_data.ContainsKey(key) && _data.Count >= maxAllowedElements) return false;
            _data[key] = value;
            return true;
        }
    }

    private static Dictionary<TKey, TValue> Copy(IReadOnlyDictionary<TKey, TValue>? data)
    {
        var copy = new Dictionary<TKey, TValue>(data?.Count ?? 0);
        if (data is not null)
            foreach (var (k, v) in data) copy[k] = v;
        return copy;
    }
}
