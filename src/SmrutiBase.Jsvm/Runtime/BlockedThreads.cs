namespace SmrutiBase.Jsvm.Runtime;

/// <summary>
/// Threads of the pool that wait inside a script: for <c>sleep</c>, an answer to <c>$http.send</c>, a program, a transaction.
/// In Go such a wait costs nothing, another goroutine takes the CPU. .NET's pool has as many threads as CPUs and adds more
/// only slowly, so on a server with 2 CPUs a few hooks that wait for a slow service would stop every other request. While
/// scripts wait, the pool may have that many threads more, at once, and gives them up again afterwards.
/// </summary>
internal static class BlockedThreads
{
    // more than this at the same time: the pool's own, slower way
    const int Most = 1000;
    const int Step = 16;

    static readonly Lock s_gate = new();
    static readonly int s_usual = Usual();
    static int s_blocked, s_extra, s_lowered = Environment.TickCount;

    static int Usual()
    {
        ThreadPool.GetMinThreads(out var workers, out _);
        return workers;
    }

    /// <summary>A wait of the calling thread, until the result is disposed.</summary>
    public static Scope Enter()
    {
        if (!Thread.CurrentThread.IsThreadPoolThread) return default;
        var blocked = Interlocked.Increment(ref s_blocked);
        if (blocked > Volatile.Read(ref s_extra) && blocked <= Most) Allow(blocked);
        return new Scope(true);
    }

    public readonly struct Scope(bool counted) : IDisposable
    {
        public void Dispose()
        {
            if (!counted) return;
            var blocked = Interlocked.Decrement(ref s_blocked);
            // not at once after each wait: the next ones are often on their way
            if (blocked < Volatile.Read(ref s_extra) / 4 && Environment.TickCount - Volatile.Read(ref s_lowered) > 1000) Lower();
        }
    }

    static void Allow(int blocked)
    {
        lock (s_gate)
        {
            if (blocked <= s_extra) return;
            Set((blocked + Step - 1) / Step * Step);
        }
    }

    static void Lower()
    {
        lock (s_gate)
        {
            var blocked = Volatile.Read(ref s_blocked);
            if (blocked < s_extra / 4) Set((blocked * 2 + Step - 1) / Step * Step);
        }
    }

    static void Set(int extra)
    {
        ThreadPool.GetMinThreads(out _, out var io);
        ThreadPool.SetMinThreads(s_usual + extra, io);
        Volatile.Write(ref s_extra, extra);
        Volatile.Write(ref s_lowered, Environment.TickCount);
    }
}
