using System.Collections.Concurrent;
using SmrutiBase.Jsvm.QuickJs;
using SmrutiBase.Jsvm.Runtime;

namespace SmrutiBase.Jsvm.Binds;

/// <summary>
/// A script's function that .NET holds and calls in the VM that made it (goja's wrapJSFunc): a command's action, a
/// flag's completion, a query's hook. The hooks files' VM keeps it until it ends, a pooled VM until its call ends: after
/// that, or on another thread, calling it is an error (goja would run it beside whatever its VM does by then).
/// </summary>
internal sealed class ScriptFunction
{
    readonly JsVm _vm;
    readonly JsRuntime _runtime;
    readonly int _call;
    readonly JSValue _function;
    readonly ScriptThread _thread = ScriptThread.Current;

    public ScriptFunction(JsVm vm, JSValue function)
    {
        _vm = vm;
        _runtime = JsRuntime.Of(vm);
        _call = _runtime.Call;
        _function = _runtime.Keep(function);
    }

    /// <summary>The function itself (borrowed), for a script of its own VM that reads the field it was put in.</summary>
    public JSValue Value(JsVm vm) => ReferenceEquals(vm, _vm) && _call == _runtime.Call ? _function : JSValue.Null;

    /// <summary>Calls it and reads its result; a script's exception comes back as it is.</summary>
    public T Call<T>(Func<JsVm, JSValue, T> result, params ReadOnlySpan<object?> args)
    {
        if (!_runtime.Shared)
        {
            if (_call != _runtime.Call) throw Over();
            if (!_vm.RunsHere)
            {
                // the .NET work went on after an await: the script's thread waits for it and makes the call
                var list = args.ToArray();
                return _thread.Run(() => Call(result, list), () => _call == _runtime.Call) is var (value, done) && done ? value! : throw Over();
            }
        }
        // the VM of the hooks files' commands serves every request that runs one
        lock (_vm)
        {
            var values = new JSValue[args.Length];
            var r = JSValue.Undefined;
            try
            {
                for (var i = 0; i < args.Length; i++)
                    values[i] = args[i] is ScriptCallback op ? _vm.NewFunction("", op.Length, op.Function) : _vm.ToJs(args[i]);
                r = _vm.Call(_function, JSValue.Undefined, values);
                return result(_vm, r);
            }
            finally
            {
                foreach (var v in values) _vm.Free(v);
                _vm.Free(r);
            }
        }
    }

    static GoError Over() => new("the function can only be called while the hook, route or job that gave it runs");

    // a host object the script threw (new BadRequestError(...)) is thrown on as that object, not as a GoError
    Exception Same(Exception e) => ReferenceEquals(_vm.ThrownValue, e) ? new JsThrownException(e) : e;

    static bool Wraps(Exception e) => e is not (OperationCanceledException or GoCommandPanicException or GoPanicException or JsInterruptedException);

    /// <summary>
    /// As the Go functions that return only an error: a throw, or a returned error, is the error; any other result but
    /// null and undefined can't be one.
    /// </summary>
    public void CallForError(params ReadOnlySpan<object?> args)
    {
        try
        {
            if (Call(ErrorResult, args) is { } error) throw error;
        }
        catch (Exception e) when (Wraps(e))
        {
            throw new GoCommandException(JsvmPlugin.ErrorText(e), Same(e));
        }
    }

    /// <summary>As <see cref="CallForError"/>, with the script's exception passed on as it is.</summary>
    public void CallPlain(params ReadOnlySpan<object?> args)
    {
        try
        {
            if (Call(ErrorResult, args) is { } error) throw error;
        }
        catch (Exception e) when (Wraps(e) && ReferenceEquals(_vm.ThrownValue, e))
        {
            throw new JsThrownException(e);
        }
    }

    /// <summary>As the Go functions that return nothing: any result is ignored, and the script's exception is passed on as it is.</summary>
    public void CallIgnoring(params ReadOnlySpan<object?> args)
    {
        try
        {
            Call((_, _) => true, args);
        }
        catch (Exception e) when (Wraps(e) && ReferenceEquals(_vm.ThrownValue, e))
        {
            throw new JsThrownException(e);
        }
    }

    /// <summary>As the Go functions that can't fail: goja panics with what the script throws.</summary>
    public T CallOrPanic<T>(Func<JsVm, JSValue, T> result, params ReadOnlySpan<object?> args)
    {
        try
        {
            return Call(result, args);
        }
        catch (Exception e) when (Wraps(e))
        {
            throw new GoCommandPanicException(JsvmPlugin.ErrorText(e), Same(e));
        }
    }

    public void CallOrPanic(params ReadOnlySpan<object?> args) => CallOrPanic((_, _) => true, args);

    /// <summary>A result as a Go error: null, or the error it stands for.</summary>
    public static Exception? ErrorResult(JsVm vm, JSValue v)
    {
        if (v.IsNullish) return null;
        if (vm.GetHost(v) is Exception e) return e;
        if (vm.GetHost(v) is GoErrorValue shown) return shown.Error;
        if (v.IsObject && vm.IsError(v))
        {
            var value = vm.Get(v, "value");
            try
            {
                if (vm.GetHost(value) is Exception inner) return inner;
            }
            finally
            {
                vm.Free(value);
            }
        }
        return new GoError("could not convert " + SecurityBinds.GoString(vm, v) + " to error");
    }

    /// <summary>An error as a script's function gets it: a Go error value, whose text is the error's.</summary>
    public static GoErrorValue ErrorValue(Exception e) => new(new GoHttp.GoNetError(GoHttp.GoStr.FromText(e.Message)));

    /// <summary>What the script threw, where .NET passed it on as an error or a panic of the command line; null for any other exception.</summary>
    public static Exception? Thrown(Exception e) => e is GoCommandException or GoCommandPanicException ? e.InnerException : null;
}

/// <summary>
/// A thread that runs scripts whose functions .NET may call: while it waits for .NET work (<see cref="Wait"/>), it makes
/// the calls that work asks for from other threads, because a VM runs on the thread that entered it.
/// </summary>
internal sealed class ScriptThread
{
    [ThreadStatic] static ScriptThread? t_current;

    readonly ConcurrentQueue<Action> _calls = new();
    readonly SemaphoreSlim _ready = new(0);

    /// <summary>The calling thread's, made on first use.</summary>
    public static ScriptThread Current => t_current ??= new ScriptThread();

    /// <summary>Waits for the end of <paramref name="task"/> and makes the calls asked for until then.</summary>
    public static void Wait(Task task)
    {
        if (task.IsCompleted || t_current is not { } me) return; // no script's function here: the caller waits for the task itself
        task.ContinueWith(static (_, me) => ((ScriptThread)me!)._ready.Release(), me, TaskScheduler.Default);
        while (!task.IsCompleted)
        {
            me._ready.Wait();
            while (me._calls.TryDequeue(out var call)) call();
        }
    }

    /// <summary>
    /// Runs <paramref name="call"/> on this thread, in the caller's ExecutionContext (so it joins the caller's transaction),
    /// and gives its result; Done is false when <paramref name="alive"/> said no before the thread took it.
    /// </summary>
    public (T? Value, bool Done) Run<T>(Func<T> call, Func<bool> alive)
    {
        var context = ExecutionContext.Capture();
        var taken = 0;
        T? value = default;
        System.Runtime.ExceptionServices.ExceptionDispatchInfo? failed = null;
        var done = new ManualResetEventSlim();
        void Work()
        {
            try
            {
                value = call();
            }
            catch (Exception e)
            {
                failed = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e);
            }
        }
        _calls.Enqueue(() =>
        {
            if (Interlocked.Exchange(ref taken, 1) != 0) return;
            if (context is null) Work();
            else ExecutionContext.Run(context, static work => ((Action)work!)(), (Action)Work);
            done.Set();
        });
        _ready.Release();
        while (!done.Wait(500))
            if (!alive() && Interlocked.Exchange(ref taken, 1) == 0) return (default, false);
        failed?.Throw();
        return (value, true);
    }
}

/// <summary>A .NET function given to a script's function as an argument (the <c>op</c> of a query's hook).</summary>
internal sealed record ScriptCallback(int Length, JsHostFunction Function);

/// <summary>
/// Runs .NET work that awaits on the calling thread, for work that may call into this thread's VM: whatever continues
/// after an await comes back here.
/// </summary>
internal sealed class ThreadPump : SynchronizationContext
{
    readonly BlockingCollection<(SendOrPostCallback Run, object? State)> _queue = new();

    public override void Post(SendOrPostCallback d, object? state)
    {
        try
        {
            _queue.Add((d, state));
        }
        catch (InvalidOperationException) // the work is over
        {
            ThreadPool.QueueUserWorkItem(_ => d(state));
        }
    }

    public override void Send(SendOrPostCallback d, object? state) => d(state);

    public override SynchronizationContext CreateCopy() => this;

    public static T Run<T>(Func<Task<T>> work)
    {
        var saved = Current;
        var pump = new ThreadPump();
        SetSynchronizationContext(pump);
        try
        {
            var task = work();
            if (!task.IsCompleted)
            {
                task.ContinueWith(_ => pump._queue.CompleteAdding(), TaskScheduler.Default);
                foreach (var (run, state) in pump._queue.GetConsumingEnumerable()) run(state);
            }
            return task.GetAwaiter().GetResult();
        }
        finally
        {
            SetSynchronizationContext(saved);
        }
    }

    public static void Run(Func<Task> work) => Run(async () =>
    {
        await work();
        return true;
    });
}
