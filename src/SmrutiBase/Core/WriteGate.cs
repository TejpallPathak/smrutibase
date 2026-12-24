using System.Runtime.ExceptionServices;
using Microsoft.Data.Sqlite;

namespace SmrutiBase;

/// <summary>
/// The lock in front of a <see cref="Db"/>'s one writing connection, first come, first served. Small writes that wait one
/// behind the other can share a transaction (<see cref="Write{T}"/>): when the lock comes to the first of them, it runs
/// the ones behind it too, each in a savepoint of its own, and commits once. Starting and committing a transaction took
/// 70% of the time a create held the lock, so this is what lets more writers through; a write that finds the lock free
/// gets a transaction of its own, as before (RESULTS section 3.6).
/// </summary>
internal sealed class WriteGate
{
    // The most writes in one transaction: the first ones wait for the last.
    private const int MaxGroup = 64;

    /// <summary>Someone in the queue. Turn: true when the lock is theirs now, false when their write is done.</summary>
    private class Waiter
    {
        public readonly TaskCompletionSource<bool> Turn = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>A write that may share its transaction.</summary>
    private abstract class Shared : Waiter
    {
        public ExceptionDispatchInfo? Error;

        public abstract void Run(SqliteConnection connection, SqliteTransaction tx);
    }

    private sealed class Shared<T>(Func<SqliteConnection, SqliteTransaction, T> work) : Shared
    {
        public T Result = default!;

        public override void Run(SqliteConnection connection, SqliteTransaction tx) => Result = work(connection, tx);
    }

    private readonly Lock _gate = new();
    private readonly Queue<Waiter> _queue = new();
    private bool _busy;

    /// <summary>Waits for the lock; <see cref="Exit"/> gives it to the next in the queue.</summary>
    public Task EnterAsync()
    {
        lock (_gate)
        {
            if (!_busy)
            {
                _busy = true;
                return Task.CompletedTask;
            }
            var waiter = new Waiter();
            _queue.Enqueue(waiter);
            return waiter.Turn.Task;
        }
    }

    /// <summary><see cref="EnterAsync"/> for synchronous code.</summary>
    public void Enter() => EnterAsync().GetAwaiter().GetResult();

    public void Exit()
    {
        Waiter next;
        lock (_gate)
        {
            if (!_queue.TryDequeue(out next!))
            {
                _busy = false;
                return;
            }
        }
        next.Turn.SetResult(true);
    }

    /// <summary>
    /// Runs <paramref name="work"/> on the writing connection in a transaction it may share with other such writes. An
    /// error it throws undoes only its own changes. Returns once the transaction is committed.
    /// </summary>
    public async Task<T> Write<T>(SqliteConnection connection, Func<SqliteConnection, SqliteTransaction, T> work)
    {
        var own = new Shared<T>(work);
        Task<bool>? turn = null;
        lock (_gate)
        {
            if (_busy)
            {
                _queue.Enqueue(own);
                turn = own.Turn.Task;
            }
            else _busy = true;
        }
        if (turn is null || await turn)
        {
            var group = Group(own);
            try
            {
                if (group is null) RunAlone(connection, own);
                else RunTogether(connection, group);
            }
            finally
            {
                Exit();
            }
            if (group is not null)
                for (var i = 1; i < group.Count; i++) group[i].Turn.SetResult(false);
        }
        own.Error?.Throw();
        return own.Result;
    }

    // The writes that wait right behind this one, after it; null when there are none.
    private List<Shared>? Group(Shared first)
    {
        List<Shared>? group = null;
        lock (_gate)
        {
            while ((group?.Count ?? 1) < MaxGroup && _queue.TryPeek(out var next) && next is Shared write)
            {
                _queue.Dequeue();
                (group ??= [first]).Add(write);
            }
        }
        return group;
    }

    private static void RunAlone(SqliteConnection connection, Shared write)
    {
        try
        {
            using var tx = connection.BeginTransaction(deferred: false);
            write.Run(connection, tx);
            tx.Commit();
        }
        catch (Exception ex)
        {
            write.Error = ExceptionDispatchInfo.Capture(ex);
        }
    }

    private static void RunTogether(SqliteConnection connection, List<Shared> group)
    {
        try
        {
            using var tx = connection.BeginTransaction(deferred: false);
            foreach (var write in group)
            {
                Execute(connection, "SAVEPOINT write");
                try
                {
                    write.Run(connection, tx);
                }
                catch (Exception ex)
                {
                    write.Error = ExceptionDispatchInfo.Capture(ex);
                    // a full disk or a failed read ends the whole transaction: then no write of the group is kept
                    if (SQLitePCL.raw.sqlite3_get_autocommit(connection.Handle) != 0) throw;
                    Execute(connection, "ROLLBACK TO write");
                }
                Execute(connection, "RELEASE write");
            }
            tx.Commit();
        }
        catch (Exception ex)
        {
            var error = ExceptionDispatchInfo.Capture(ex);
            foreach (var write in group) write.Error ??= error;
        }
    }

    private static void Execute(SqliteConnection connection, string sql)
    {
        var result = SQLitePCL.raw.sqlite3_exec(connection.Handle, sql);
        if (result != SQLitePCL.raw.SQLITE_OK) SqliteException.ThrowExceptionForRC(result, connection.Handle);
    }
}
