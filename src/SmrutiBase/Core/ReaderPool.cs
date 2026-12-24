using System.Diagnostics;
using Microsoft.Data.Sqlite;

namespace SmrutiBase;

/// <summary>
/// The reading connections of a <see cref="Db"/>. Each has a page cache of its own, so their number decides how much
/// memory a busy server takes, and how often a cache already holds the page. At most <see cref="Limit"/> quick reads run
/// at the same time (a query is CPU work once its pages are in memory, so more than one for each CPU only slow each other
/// down: RESULTS section 3.5); one that takes longer than <see cref="SlowMs"/> no longer counts, so slow queries don't
/// hold up the others, and no read waits longer than <see cref="LongestWaitMs"/>. The connection used last is used next, no more than <see cref="Limit"/> are kept, and one that
/// nobody has needed for <see cref="IdleMs"/> is closed. PocketBase limits its pool too (120 open, 15 idle, 3 minutes).
/// </summary>
/// <param name="open">Opens a connection.</param>
/// <param name="limit">See <see cref="Limit"/>.</param>
internal sealed class ReaderPool(Func<SqliteConnection> open, int limit) : IDisposable
{
    private const int IdleMs = 60_000, SlowMs = 50, LongestWaitMs = 100;

    // How many connections this thread holds. A read inside another one (a rule checked while rows are read) must not
    // wait: the connections it would wait for may be held by threads that wait the same way.
    [ThreadStatic] private static int t_held;

    private struct Reading
    {
        public SqliteConnection Connection;
        public long Since;
        public bool Slow;
    }

    private readonly object _gate = new();
    private readonly List<(SqliteConnection Connection, long Since)> _idle = [];
    private readonly List<Reading> _reading = [];
    private int _quick; // those in _reading that aren't slow, and the ones being opened
    private Timer? _cleaner;
    private bool _disposed;

    public int Limit { get; } = limit;

    /// <summary>How many connections are open.</summary>
    internal int Count
    {
        get { lock (_gate) return _idle.Count + _reading.Count; }
    }

    public SqliteConnection Take()
    {
        SqliteConnection? connection = null;
        lock (_gate)
        {
            if (_quick >= Limit && t_held <= 0)
            {
                var end = Environment.TickCount64 + LongestWaitMs;
                while (_quick >= Limit && NextSlow() is > 0 and var wait && Environment.TickCount64 < end) Monitor.Wait(_gate, wait);
            }
            _quick++;
            if (_idle.Count > 0)
            {
                connection = _idle[^1].Connection;
                _idle.RemoveAt(_idle.Count - 1);
                _reading.Add(new Reading { Connection = connection, Since = Stopwatch.GetTimestamp() });
            }
        }
        if (connection is null)
        {
            try
            {
                connection = open();
            }
            catch
            {
                lock (_gate)
                {
                    _quick--;
                    Monitor.Pulse(_gate);
                }
                throw;
            }
            lock (_gate) _reading.Add(new Reading { Connection = connection, Since = Stopwatch.GetTimestamp() });
        }
        t_held++;
        return connection;
    }

    // Takes the reads that have become slow out of the count. 0 when there is room now, else how many milliseconds until
    // the next one is slow.
    private int NextSlow()
    {
        var oldest = TimeSpan.Zero;
        foreach (ref var r in System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_reading))
        {
            if (r.Slow) continue;
            var time = Stopwatch.GetElapsedTime(r.Since);
            if (time.TotalMilliseconds >= SlowMs)
            {
                r.Slow = true;
                _quick--;
            }
            else if (time > oldest) oldest = time;
        }
        return _quick < Limit ? 0 : Math.Max(1, (int)Math.Ceiling(SlowMs - oldest.TotalMilliseconds));
    }

    public void Return(SqliteConnection connection)
    {
        t_held--;
        lock (_gate)
        {
            var i = 0;
            while (!ReferenceEquals(_reading[i].Connection, connection)) i++;
            if (!_reading[i].Slow)
            {
                _quick--;
                Monitor.Pulse(_gate);
            }
            _reading.RemoveAt(i);
            if (!_disposed && _idle.Count < Limit)
            {
                _idle.Add((connection, Environment.TickCount64));
                _cleaner ??= new Timer(static pool => ((ReaderPool)pool!).CloseIdle(), this, IdleMs / 2, IdleMs / 2);
                return;
            }
        }
        connection.Dispose();
    }

    // The connections nobody needed for a while, which are the first ones of the list; the timer stops with the last.
    private void CloseIdle()
    {
        List<SqliteConnection> old;
        lock (_gate)
        {
            var before = Environment.TickCount64 - IdleMs;
            var n = 0;
            while (n < _idle.Count && _idle[n].Since <= before) n++;
            old = [.. _idle.Take(n).Select(i => i.Connection)];
            _idle.RemoveRange(0, n);
            if (_idle.Count == 0 && _reading.Count == 0)
            {
                _cleaner?.Dispose();
                _cleaner = null;
            }
        }
        foreach (var connection in old) connection.Dispose();
    }

    public void Dispose()
    {
        List<SqliteConnection> all;
        lock (_gate)
        {
            _disposed = true;
            _cleaner?.Dispose();
            _cleaner = null;
            all = [.. _idle.Select(i => i.Connection)];
            _idle.Clear();
        }
        foreach (var connection in all) connection.Dispose();
    }
}
