using System.Buffers;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text;

namespace SmrutiBase.Jsvm.QuickJs;

/// <summary>
/// A .NET function callable from JavaScript. <paramref name="args"/> and <paramref name="thisValue"/> are borrowed
/// for the call; the returned value is handed to JavaScript (return <see cref="JSValue.Undefined"/> for nothing).
/// A .NET exception thrown here is thrown into JavaScript as an Error (see <see cref="JsVm.ThrowHost"/>).
/// </summary>
internal delegate JSValue JsHostFunction(JsVm vm, JSValue thisValue, ReadOnlySpan<JSValue> args);

/// <summary>Wraps a .NET object for JavaScript; returns false to leave it to the default conversion.</summary>
internal delegate bool JsHostWrapper(JsVm vm, object value, out JSValue result);

/// <summary>
/// A JavaScript value kept as a .NET object (a borrowed value, valid while its VM call lasts): <see cref="JsVm.ToJs(object?)"/>
/// hands it back as the same JavaScript value, for objects that pass a JavaScript argument through .NET unchanged.
/// </summary>
internal sealed class JsValueBox(JSValue value)
{
    public JSValue Value { get; } = value;
}

/// <summary>The JavaScript error constructors <see cref="JsVm.ThrowError"/> can throw.</summary>
internal enum JsErrorKind { Error, TypeError, RangeError, SyntaxError, ReferenceError, InternalError }

internal sealed class JsVmOptions
{
    /// <summary>The most memory the VM's heap may take, in bytes; 0 for no limit. Past it, JavaScript gets an
    /// "out of memory" InternalError instead of the process running out.</summary>
    public long MemoryLimit { get; init; }

    /// <summary>The most native stack one call into the VM may use, in bytes (QuickJS-ng's default is 1 MB).</summary>
    public int MaxStackSize { get; init; } = 1 << 20;

    /// <summary>Stack kept free at the bottom of every thread's stack for .NET code, in bytes. JavaScript never goes
    /// below it, however the calls nest; a deeper recursion throws a RangeError.</summary>
    public int StackReserve { get; init; } = 256 << 10;

    /// <summary>Stops a call into the VM that runs longer than this (<see cref="JsInterruptedException"/>); null for none.</summary>
    public TimeSpan? Timeout { get; init; }
}

/// <summary>Counts from QuickJS-ng's <c>JS_ComputeMemoryUsage</c>, for leak checks and sizing.</summary>
internal readonly record struct JsMemory(long MallocSize, long MallocCount, long MemoryUsedCount, long ObjectCount,
    long StringCount, long AtomCount, long ShapeCount, long FunctionCount);

/// <summary>
/// One QuickJS-ng runtime with one context: the binding layer under SmrutiBase's JavaScript hooks (B9 phase 2).
/// <para>
/// <b>Threads.</b> A VM is used by one thread at a time (a pool hands VMs out); any thread may use it next. The
/// outermost call into the VM sets QuickJS-ng's stack limit from the bounds of the thread it runs on
/// (<c>sb_js_stack_low</c> in tools/quickjs/glue.c), so deep recursion throws a RangeError instead of overflowing a
/// .NET thread's stack, also when calls nest through host functions and other VMs.
/// </para>
/// <para>
/// <b>Values.</b> A <see cref="JSValue"/> returned by a method here is owned by the caller and must be passed to
/// <see cref="Free"/> once, or handed to a method documented as taking it. Arguments are borrowed.
/// </para>
/// <para>
/// <b>Errors.</b> A JavaScript exception becomes a <see cref="JsException"/>; a .NET exception thrown by a host
/// function becomes a JavaScript Error whose <c>message</c> is the exception's message and whose <c>value</c>
/// property holds the exception, as goja's GoError does, and comes back to .NET as the same exception object.
/// </para>
/// </summary>
internal sealed unsafe class JsVm : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    struct State
    {
        public long Deadline;
        public int Interrupt;
        public int TimedOut;
    }

    // Less room than this between the stack pointer and the reserve, and JavaScript isn't started at all.
    const int MinimumStack = 64 << 10;

    // The limit where the thread's stack can't be read: QuickJS-ng's own default.
    const nuint UnknownStackLimit = 1 << 20;
    // Less room than this when JavaScript calls a host function, and the call throws a RangeError instead of running
    // .NET code that could overflow the stack (.NET's own TryEnsureSufficientExecutionStack keeps 128 KB on 64-bit).
    const int MinimumHostStack = 128 << 10;
    // How deep ToJs follows nested dictionaries and sequences: far beyond any data (Go's JSON stops at 10,000
    // levels), so reaching it means a cycle in .NET data.
    const int MaxToJsDepth = 100_000;
    // The stack ToNet keeps free for each level of a deep result (past 64 levels), on top of MinimumHostStack: code that
    // walks the data afterwards may recurse (goja's Go code has a growing stack and never runs out).
    const int StackPerLevel = 512;

    static long s_liveHandles;
    [ThreadStatic] static nuint t_stackLow;
    [ThreadStatic] static bool t_stackKnown;

    readonly JsVmOptions _options;
    readonly nint _rt, _ctx;
    readonly State* _state;
    readonly uint _hostClass, _goStructClass, _goObjectClass, _goPrototypeClass;
    readonly JSValue _global, _objectProto;
    JSValue _goErrorProto = JSValue.Undefined; // made on first use
    readonly List<JsException> _held = [];

    // Errors made again from another VM's exceptions (ThrowForeign), with the exception each stands for, until the
    // outermost call into this VM ends.
    readonly List<(JSValue Value, JsException Original)> _rethrown = [];
    GCHandle _self;
    int _depth, _owner;
    bool _disposed;

    /// <summary>Host objects and host functions not yet finalized by any VM: the leak checks watch it.</summary>
    internal static long LiveHandles => Interlocked.Read(ref s_liveHandles);

    /// <summary>QuickJS-ng's version ("0.18.0").</summary>
    public static string EngineVersion => Marshal.PtrToStringUTF8((nint)Native.JS_GetVersion()) ?? "";

    public JsVm(JsVmOptions? options = null)
    {
        _options = options ?? new JsVmOptions();
        _rt = Native.JS_NewRuntime();
        if (_rt == 0) throw new OutOfMemoryException("QuickJS-ng couldn't create a runtime.");
        _ctx = Native.JS_NewContext(_rt);
        if (_ctx == 0)
        {
            Native.JS_FreeRuntime(_rt);
            throw new OutOfMemoryException("QuickJS-ng couldn't create a context.");
        }
        _state = (State*)NativeMemory.AllocZeroed((nuint)sizeof(State));
        _self = GCHandle.Alloc(this);
        Native.JS_SetContextOpaque(_ctx, GCHandle.ToIntPtr(_self));
        Native.JS_SetInterruptHandler(_rt, &OnInterrupt, (nint)_state);
        Native.sb_js_set_host_equal(&FinalizeHostObject, &HostEqual);
        if (_options.MemoryLimit > 0) Native.JS_SetMemoryLimit(_rt, (nuint)_options.MemoryLimit);

        uint id = 0;
        Native.JS_NewClassID(_rt, &id);
        fixed (byte* name = "HostObject\0"u8)
        {
            var def = new JSClassDef { ClassName = name, Finalizer = &FinalizeHostObject };
            if (Native.JS_NewClass(_rt, id, &def) != 0) throw new InvalidOperationException("QuickJS-ng couldn't register the host object class.");
        }
        _hostClass = id;

        // Go struct objects (goja's wrapped structs): host objects that refuse properties they don't have, quietly in
        // sloppy-mode code and with goja's TypeError in strict-mode code (tools/quickjs/engine.c).
        id = 0;
        Native.JS_NewClassID(_rt, &id);
        fixed (byte* name = "GoStruct\0"u8)
        {
            var def = new JSClassDef { ClassName = name, Finalizer = &FinalizeHostObject, Exotic = Native.sb_js_go_struct_exotic() };
            if (Native.JS_NewClass(_rt, id, &def) != 0) throw new InvalidOperationException("QuickJS-ng couldn't register the Go struct object class.");
        }
        _goStructClass = id;

        // The objects of the bound classes, which show the members on their prototype as their own (engine.c), and
        // those prototypes, which hold the list of them. The engine finds a prototype by its class: the one after.
        id = 0;
        Native.JS_NewClassID(_rt, &id);
        fixed (byte* name = "GoObject\0"u8)
        {
            var def = new JSClassDef { ClassName = name, Finalizer = &FinalizeHostObject, Exotic = Native.sb_js_go_object_exotic() };
            if (Native.JS_NewClass(_rt, id, &def) != 0) throw new InvalidOperationException("QuickJS-ng couldn't register the Go object class.");
        }
        _goObjectClass = id;
        id = 0;
        Native.JS_NewClassID(_rt, &id);
        fixed (byte* name = "GoPrototype\0"u8)
        {
            var def = new JSClassDef { ClassName = name, Finalizer = (delegate* unmanaged[Cdecl]<nint, JSValue, void>)Native.sb_js_go_prototype_finalizer() };
            if (Native.JS_NewClass(_rt, id, &def) != 0 || id != _goObjectClass + 1) throw new InvalidOperationException("QuickJS-ng couldn't register the Go prototype class.");
        }
        _goPrototypeClass = id;

        _global = Native.JS_GetGlobalObject(_ctx);
        var objectCtor = Get(_global, "Object");
        _objectProto = Get(objectCtor, "prototype");
        Native.JS_FreeValue(_ctx, objectCtor);
        Native.JS_SetClassProto(_ctx, _hostClass, Native.JS_DupValue(_ctx, _objectProto));
        Native.JS_SetClassProto(_ctx, _goStructClass, Native.JS_DupValue(_ctx, _objectProto));
        Native.JS_SetClassProto(_ctx, _goObjectClass, Native.JS_DupValue(_ctx, _objectProto));
    }

    /// <summary>The global object (borrowed: don't free it).</summary>
    public JSValue Global => _global;

    /// <summary>Object.prototype (borrowed: don't free it).</summary>
    public JSValue ObjectPrototype => _objectProto;

    /// <summary>The stack size the last outermost call allowed JavaScript, in bytes (for the checks).</summary>
    internal nuint LastStackSize { get; private set; }

    // ---- Entering and leaving -----------------------------------------------------------------------------------

    /// <summary>Whether the calling thread is inside a call of this VM.</summary>
    public bool RunsHere => _depth > 0 && _owner == Environment.CurrentManagedThreadId;

    void Enter()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var thread = Environment.CurrentManagedThreadId;
        if (_depth > 0)
        {
            if (_owner != thread) throw new InvalidOperationException("This JavaScript VM is already running on another thread.");
            _depth++;
            return;
        }
        SetStackLimit();
        _state->Interrupt = 0;
        _state->TimedOut = 0;
        _state->Deadline = _options.Timeout is { } t ? Stopwatch.GetTimestamp() + (long)(t.TotalSeconds * Stopwatch.Frequency) : 0;
        _owner = thread;
        _depth = 1;
    }

    void Exit()
    {
        if (--_depth > 0) return;
        _state->Deadline = 0;
        _owner = 0;
        foreach (var (value, _) in _rethrown) Native.JS_FreeValue(_ctx, value);
        _rethrown.Clear();
        if (_thrownObject.IsObject)
        {
            Native.JS_FreeValue(_ctx, _thrownObject);
            _thrownObject = JSValue.Undefined;
        }
        if (_held.Count == 0) return;
        foreach (var e in _held)
        {
            Native.JS_FreeValue(_ctx, e.Value);
            e.Vm = null;
            e.Value = default;
        }
        _held.Clear();
    }

    // The lowest address of this thread's stack (tools/quickjs/glue.c), read once per thread; 0 when unknown.
    static nuint StackLow()
    {
        if (!t_stackKnown)
        {
            t_stackLow = Native.sb_js_stack_low();
            t_stackKnown = true;
        }
        return t_stackLow;
    }

    // Whether a host function may run here. Not .NET's TryEnsureSufficientExecutionStack: on musl it reads the main
    // thread's stack with pthread_getattr_np, which reports only the part mapped so far (the stack pointer is always near
    // its end), so every host call on Alpine's main thread failed, the hooks' routerAdd at load included (found by the
    // distros matrix job, 2026-12-13). The glue reads RLIMIT_STACK there, as glibc does.
    static bool HostStackRoom()
    {
        var low = StackLow();
        if (low == 0) return RuntimeHelpers.TryEnsureSufficientExecutionStack();
        byte probe = 0;
        var sp = (nuint)(&probe);
        return sp > low && sp - low >= MinimumHostStack;
    }

    /// <summary>How many bytes this thread's stack has left; plenty when the system doesn't say.</summary>
    internal static long StackRoom()
    {
        var low = StackLow();
        if (low == 0) return long.MaxValue;
        byte probe = 0;
        var sp = (nuint)(&probe);
        return sp > low ? (long)(sp - low) : 0;
    }

    /// <summary>
    /// Whether this thread's stack still has the room a host function needs (128 KB): .NET code that recurses over
    /// something a script made (a template's nesting) checks it at each level and stops with an error instead of
    /// overflowing the stack.
    /// </summary>
    internal static bool HasHostStackRoom() => HostStackRoom();

    void SetStackLimit()
    {
        StackLow();
        byte probe = 0;
        var sp = (nuint)(&probe);
        var size = (nuint)_options.MaxStackSize;
        var low = t_stackLow;
        if (low == 0 || sp <= low) size = Math.Min(size, UnknownStackLimit);
        else
        {
            var room = sp - low;
            var reserve = (nuint)_options.StackReserve;
            if (room < reserve + MinimumStack)
                throw new InsufficientExecutionStackException($"Not enough stack left on this thread to run JavaScript ({room / 1024} KB).");
            size = Math.Min(size, room - reserve);
        }
        Native.JS_UpdateStackTop(_rt);
        Native.JS_SetMaxStackSize(_rt, size);
        LastStackSize = size;
    }

    /// <summary>Stops the JavaScript running in this VM (from any thread); the call throws <see cref="JsInterruptedException"/>.</summary>
    public void Interrupt() => Volatile.Write(ref _state->Interrupt, 1);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static int OnInterrupt(nint ctx, nint opaque)
    {
        var s = (State*)opaque;
        if (Volatile.Read(ref s->Interrupt) != 0) return 1;
        if (s->Deadline != 0 && Stopwatch.GetTimestamp() > s->Deadline)
        {
            s->TimedOut = 1;
            return 1;
        }
        return 0;
    }

    // ---- Running code -------------------------------------------------------------------------------------------

    /// <summary>Runs a script in the global scope and returns its completion value (owned). Pending promise jobs run
    /// before it returns, when this is the outermost call.</summary>
    public JSValue Eval(string code, string fileName = "<eval>", bool strict = false)
    {
        Enter();
        try
        {
            JSValue r;
            using (var src = new Utf8Z(code, default))
            using (var file = new Utf8Z(fileName, stackalloc byte[256]))
            {
                fixed (byte* s = src.Bytes)
                fixed (byte* f = file.Bytes)
                    r = Native.JS_Eval(_ctx, s, (nuint)src.Length, f, Native.EvalTypeGlobal | (strict ? Native.EvalFlagStrict : 0));
            }
            return Finish(r);
        }
        finally
        {
            Exit();
        }
    }

    /// <summary>
    /// Compiles a global script without running it (owned bytecode, for <see cref="RunCompiled"/>), as goja's
    /// <c>Compile</c>. A syntax error throws a <see cref="JsException"/> (a SyntaxError).
    /// </summary>
    public JSValue Compile(string code, string fileName, bool strict)
    {
        Enter();
        try
        {
            JSValue r;
            using (var src = new Utf8Z(code, default))
            using (var file = new Utf8Z(fileName, stackalloc byte[256]))
            {
                fixed (byte* s = src.Bytes)
                fixed (byte* f = file.Bytes)
                    r = Native.JS_Eval(_ctx, s, (nuint)src.Length, f,
                        Native.EvalTypeGlobal | Native.EvalFlagCompileOnly | (strict ? Native.EvalFlagStrict : 0));
            }
            if (r.IsException)
            {
                var ex = TakeException();
                if (ex is JsException je) je.CompileError = true;
                ExceptionDispatchInfo.Throw(ex);
            }
            return r;
        }
        finally
        {
            Exit();
        }
    }

    /// <summary>Runs bytecode from <see cref="Compile"/> (borrowed; it can run again) and returns the script's completion
    /// value (owned). Each run evaluates the script afresh, as goja's <c>RunProgram</c>.</summary>
    public JSValue RunCompiled(JSValue bytecode)
    {
        Enter();
        try
        {
            return Finish(Native.JS_EvalFunction(_ctx, Native.JS_DupValue(_ctx, bytecode)));
        }
        finally
        {
            Exit();
        }
    }

    /// <summary>
    /// The file name of the script whose function is <paramref name="level"/> frames up the JavaScript stack (0 is the
    /// innermost frame, which is the host function itself when a host function asks), or null when that frame has no
    /// script (a host function, or no frame at all).
    /// </summary>
    public string? ScriptName(int level)
    {
        var atom = Native.JS_GetScriptOrModuleName(_ctx, level);
        if (atom == 0) return null;
        try
        {
            return AtomToString(atom);
        }
        finally
        {
            Native.JS_FreeAtom(_ctx, atom);
        }
    }

    /// <summary>
    /// <see cref="Call"/> for a function that a script gave to a host function, which runs it now: a host object the
    /// function throws (<c>throw new BadRequestError(...)</c>) goes out through the host function as the same object.
    /// </summary>
    public JSValue CallBack(JSValue function, JSValue thisValue, params ReadOnlySpan<JSValue> args)
    {
        try
        {
            return Call(function, thisValue, args);
        }
        catch (Exception e) when (ReferenceEquals(ThrownValue, e))
        {
            throw new JsThrownException(e);
        }
    }

    /// <summary>Calls a function (owned result). Pending promise jobs run before it returns, when this is the outermost call.</summary>
    public JSValue Call(JSValue function, JSValue thisValue, params ReadOnlySpan<JSValue> args)
    {
        Enter();
        try
        {
            JSValue r;
            fixed (JSValue* a = args) r = Native.JS_Call(_ctx, function, thisValue, args.Length, a);
            return Finish(r);
        }
        finally
        {
            Exit();
        }
    }

    /// <summary>Calls a constructor with <c>new</c> (owned result).</summary>
    public JSValue Construct(JSValue constructor, params ReadOnlySpan<JSValue> args)
    {
        Enter();
        try
        {
            JSValue r;
            fixed (JSValue* a = args) r = Native.JS_CallConstructor(_ctx, constructor, args.Length, a);
            return Finish(r);
        }
        finally
        {
            Exit();
        }
    }

    JSValue Finish(JSValue r)
    {
        if (r.IsException) ThrowPending();
        if (_depth == 1)
        {
            try
            {
                RunPendingJobs();
                // An interrupted call never returns normally, even when JavaScript caught what a host function
                // threw on the way out (ThrowHost can only throw a catchable error).
                if (_state->TimedOut != 0 || Volatile.Read(ref _state->Interrupt) != 0) throw Interrupted();
            }
            catch
            {
                Native.JS_FreeValue(_ctx, r);
                throw;
            }
        }
        return r;
    }

    JsInterruptedException Interrupted()
    {
        ShouldDiscard = true;
        return _state->TimedOut != 0
            ? new JsInterruptedException($"JavaScript timed out after {_options.Timeout!.Value.TotalMilliseconds:0} ms.", true)
            : new JsInterruptedException("JavaScript was interrupted.", false);
    }

    /// <summary>
    /// True once a call was interrupted or timed out. QuickJS-ng can't drop queued promise jobs, so jobs the call left
    /// behind would run in the next call, and globals may be half-changed: a pool replaces such a VM.
    /// </summary>
    public bool ShouldDiscard { get; private set; }

    /// <summary>Runs the queued promise jobs (microtasks) until none are left.</summary>
    public void RunPendingJobs()
    {
        Enter();
        try
        {
            while (true)
            {
                nint jobCtx;
                var r = Native.JS_ExecutePendingJob(_rt, &jobCtx);
                if (r == 0) return;
                if (r < 0) ThrowPending();
            }
        }
        finally
        {
            Exit();
        }
    }

    /// <summary>Runs QuickJS-ng's cycle collector.</summary>
    public void RunGC()
    {
        Enter();
        try
        {
            Native.JS_RunGC(_rt);
        }
        finally
        {
            Exit();
        }
    }

    public JsMemory Memory()
    {
        JSMemoryUsage u;
        Native.JS_ComputeMemoryUsage(_rt, &u);
        return new(u.MallocSize, u.MallocCount, u.MemoryUsedCount, u.ObjCount, u.StrCount, u.AtomCount, u.ShapeCount, u.JsFuncCount + u.CFuncCount);
    }

    // ---- Exceptions ---------------------------------------------------------------------------------------------

    /// <summary>Takes the pending JavaScript exception and throws it in .NET.</summary>
    [DoesNotReturn]
    void ThrowPending() => ExceptionDispatchInfo.Throw(TakeException());

    /// <summary>The exception object the script itself threw last (<c>throw new BadRequestError(...)</c>), not one inside a GoError.</summary>
    internal Exception? ThrownValue { get; private set; }

    // The object it was in, so that a host function throws the same one on; let go when the outermost call ends.
    JSValue _thrownObject;

    void HoldThrown(Exception? thrown, JSValue obj)
    {
        Native.JS_FreeValue(_ctx, _thrownObject);
        (ThrownValue, _thrownObject) = (thrown, thrown is null ? JSValue.Undefined : Native.JS_DupValue(_ctx, obj));
    }

    Exception TakeException()
    {
        var ex = Native.JS_GetException(_ctx);
        try
        {
            if (Native.JS_IsUncatchableError(ex) != 0 && (_state->Interrupt != 0 || _state->TimedOut != 0)) return Interrupted();
            // A thrown host object that carries an exception (`throw new BadRequestError(...)`) is that exception, as
            // goja's exported value of the thrown object is.
            if (GetHost(ex) is Exception thrown)
            {
                HoldThrown(thrown, ex);
                return thrown;
            }
            HoldThrown(null, JSValue.Undefined);
            // A JavaScript exception that passed through a host function (ThrowHost threw its value on) comes back as
            // the same exception object, so what it knew (a compile error) is kept.
            if (ex.IsObject)
            {
                foreach (var held in _held)
                    if (held.Value.Tag == ex.Tag && held.Value.U == ex.U) return held;
                foreach (var (value, original) in _rethrown)
                    if (value.Tag == ex.Tag && value.U == ex.U) return original;
            }
            string? name = null, stack = null;
            if (ex.IsObject && Native.JS_IsError(ex) != 0)
            {
                JSValue value;
                fixed (byte* n = "value\0"u8) value = Native.JS_GetPropertyStr(_ctx, ex, n);
                if (value.IsException) DropPending();
                else
                {
                    var host = GetHost(value);
                    Native.JS_FreeValue(_ctx, value);
                    if (host is Exception hostException) return hostException;
                }
                name = StringProperty(ex, "name\0"u8);
                stack = StringProperty(ex, "stack\0"u8);
            }
            var je = new JsException(SafeString(ex), name, stack) { Vm = this, Value = Native.JS_DupValue(_ctx, ex) };
            if (name is not null) je.JsMessage = StringProperty(ex, "message\0"u8);
            try { je.Thrown = Export(ex, markFunctions: false); }
            catch (Exception) { je.Thrown = name is null ? je.Message : null; }
            _held.Add(je);
            return je;
        }
        finally
        {
            Native.JS_FreeValue(_ctx, ex);
        }
    }

    // Clears an exception raised while reading an exception's details.
    void DropPending() => Native.JS_FreeValue(_ctx, Native.JS_GetException(_ctx));

    string? StringProperty(JSValue obj, ReadOnlySpan<byte> nameZ)
    {
        JSValue v;
        fixed (byte* n = nameZ) v = Native.JS_GetPropertyStr(_ctx, obj, n);
        if (v.IsException)
        {
            DropPending();
            return null;
        }
        try
        {
            return v.IsString ? SafeString(v) : null;
        }
        finally
        {
            Native.JS_FreeValue(_ctx, v);
        }
    }

    // String(value), or a placeholder when that throws (an object whose toString throws).
    string SafeString(JSValue value)
    {
        nuint len;
        var p = Native.JS_ToCStringLen2(_ctx, &len, value, 0);
        if (p == null)
        {
            DropPending();
            return "[unprintable value]";
        }
        try
        {
            return DecodeWtf8(p, checked((int)len));
        }
        finally
        {
            Native.JS_FreeCString(_ctx, p);
        }
    }

    /// <summary>
    /// Throws a .NET exception into JavaScript, for host functions (returns <see cref="JSValue.Exception"/>, which the
    /// host function returns). A <see cref="JsException"/> from this VM is thrown on as the original JavaScript value,
    /// one from another VM as a copy of it (<see cref="ThrowForeign"/>). Anything else becomes an Error with the
    /// exception's message and a <c>value</c> property holding the exception, as goja's GoError (NewGoError sets it as
    /// a plain property, so JSON.stringify shows it); if JavaScript doesn't catch it, the call into the VM throws the same
    /// exception object in .NET.
    /// </summary>
    public JSValue ThrowHost(Exception exception)
    {
        try
        {
            if (exception is JsException { Vm: { } owner } je && owner == this)
                return Native.JS_Throw(_ctx, Native.JS_DupValue(_ctx, je.Value));
            // The interrupt handler stops the JavaScript above at its next check, and the call throws in the end.
            if (exception is JsInterruptedException) return ThrowError(JsErrorKind.InternalError, "interrupted");
            if (exception is JsException foreign) return ThrowForeign(foreign);
            if (exception is Runtime.JsErrorException plain) return ThrowError(plain.Kind, plain.Message);
            // a host object the script threw passes through a host function as it is
            if (exception is JsThrownException { InnerException: { } same })
                return Native.JS_Throw(_ctx, ReferenceEquals(same, ThrownValue) && _thrownObject.IsObject ? Native.JS_DupValue(_ctx, _thrownObject) : ToJs(same));
            var err = Native.JS_NewError(_ctx);
            if (err.IsException) return err;
            if (Native.JS_SetPrototype(_ctx, err, GoErrorPrototype()) < 0)
            {
                Native.JS_FreeValue(_ctx, err);
                return JSValue.Exception;
            }
            Define(err, "message", NewString(exception.Message), enumerable: false);
            Define(err, "value", ToJs(exception));
            return Native.JS_Throw(_ctx, err);
        }
        catch
        {
            return ThrowError(JsErrorKind.InternalError, "failed to throw a host error");
        }
    }

    // A JavaScript exception from another VM (a hook handler runs in one of its own): goja throws the other runtime's
    // value on as it is, so the script catches what the handler threw. A QuickJS-ng value can't leave its VM, so an
    // Error is made again here with the same name and message, and any other value from its exported copy.
    // If the script doesn't catch it, the call into this VM throws the original exception again (TakeException), so
    // the error keeps the handler's position, as goja's does.
    JSValue ThrowForeign(JsException je)
    {
        JSValue value;
        if (je.JsName is not { } name) value = ToJs(je.Thrown);
        else
        {
            var kind = name switch
            {
                "TypeError" => JsErrorKind.TypeError,
                "RangeError" => JsErrorKind.RangeError,
                "SyntaxError" => JsErrorKind.SyntaxError,
                "ReferenceError" => JsErrorKind.ReferenceError,
                "InternalError" => JsErrorKind.InternalError,
                _ => JsErrorKind.Error,
            };
            ThrowError(kind, je.JsMessage ?? "");
            value = Native.JS_GetException(_ctx);
            // The error's own enumerable properties (`err.code = 5`, an assigned name) come with it.
            var own = je.Thrown as Dictionary<string, object?>;
            if (kind == JsErrorKind.Error && name != "Error" && own?.ContainsKey("name") != true) Define(value, "name", NewString(name), enumerable: false);
            if (own is not null)
                foreach (var (key, item) in own) Set(value, key, ToJs(item));
        }
        if (value.IsObject) _rethrown.Add((Native.JS_DupValue(_ctx, value), je));
        return Native.JS_Throw(_ctx, value);
    }

    // goja's GoError.prototype: an Error prototype named "GoError", so String(err) is "GoError: message" and
    // err instanceof Error holds.
    JSValue GoErrorPrototype()
    {
        if (_goErrorProto.IsObject) return _goErrorProto;
        var sample = Native.JS_NewError(_ctx);
        if (sample.IsException) ThrowPending();
        var errorProto = GetPrototype(sample);
        Native.JS_FreeValue(_ctx, sample);
        try
        {
            var proto = NewObject(errorProto);
            Define(proto, "name", NewString("GoError"), enumerable: false);
            _goErrorProto = proto;
            return proto;
        }
        finally
        {
            Native.JS_FreeValue(_ctx, errorProto);
        }
    }

    /// <summary>
    /// Throws <paramref name="exception"/> as <see cref="ThrowHost"/> does, but uncatchable: no JavaScript catch block
    /// sees it, and the call into the VM throws it in .NET, as a Go panic inside a goja native function ends the script.
    /// </summary>
    public JSValue ThrowPanic(Exception exception)
    {
        var r = ThrowHost(exception);
        var ex = Native.JS_GetException(_ctx);
        Native.JS_SetUncatchableError(_ctx, ex);
        Native.JS_Throw(_ctx, ex);
        return r;
    }

    /// <summary>A settled promise's state: 0 pending, 1 fulfilled, 2 rejected (QuickJS-ng's JSPromiseStateEnum).</summary>
    public int PromiseState(JSValue promise) => Native.JS_PromiseState(_ctx, promise);

    /// <summary>A settled promise's value or rejection reason (owned).</summary>
    public JSValue PromiseResult(JSValue promise) => Native.JS_PromiseResult(_ctx, promise);

    /// <summary>Throws a new JavaScript error (returns <see cref="JSValue.Exception"/> for a host function to return).</summary>
    public JSValue ThrowError(JsErrorKind kind, string message)
    {
        using var z = new Utf8Z(message, stackalloc byte[256]);
        fixed (byte* m = z.Bytes) return Native.sb_js_throw(_ctx, (int)kind, m);
    }

    // ---- Host functions and objects -----------------------------------------------------------------------------

    /// <summary>The argument at <paramref name="index"/>, or undefined when the call passed fewer.</summary>
    public static JSValue Arg(ReadOnlySpan<JSValue> args, int index) => index < args.Length ? args[index] : JSValue.Undefined;

    /// <summary>
    /// A JavaScript function that calls <paramref name="function"/> (owned). <paramref name="method"/>: a method of a bound
    /// class, whose body is the same in every VM.
    /// </summary>
    public JSValue NewFunction(string name, int length, JsHostFunction function, bool method = false)
    {
        var handle = GCHandle.Alloc(function);
        Interlocked.Increment(ref s_liveHandles);
        using var z = new Utf8Z(name, stackalloc byte[128]);
        JSValue f;
        fixed (byte* n = z.Bytes)
            f = Native.JS_NewCClosure(_ctx, &CallHost, n, &FreeClosure, length, method ? HostFunction.Method : Binds.GoFuncs.NumberOf(name), GCHandle.ToIntPtr(handle));
        // On failure the handle is left alone: QuickJS-ng may already have called FreeClosure for it.
        if (f.IsException) ThrowPending();
        return f;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static JSValue CallHost(nint ctx, JSValue thisValue, int argc, JSValue* argv, int magic, nint opaque)
    {
        JsVm? vm = null;
        try
        {
            vm = (JsVm)GCHandle.FromIntPtr(Native.JS_GetContextOpaque(ctx)).Target!;
            if (!HostStackRoom())
                return vm.ThrowError(JsErrorKind.RangeError, "Maximum call stack size exceeded");
            var function = (JsHostFunction)GCHandle.FromIntPtr(opaque).Target!;
            return function(vm, thisValue, new ReadOnlySpan<JSValue>(argv, argc));
        }
        catch (GoPanicException panic) when (vm is not null)
        {
            // A Go panic in a bound function ends the script: goja doesn't turn panics into JavaScript exceptions.
            return vm.ThrowPanic(panic);
        }
        catch (Exception e)
        {
            return vm is null ? JSValue.Exception : vm.ThrowHost(e);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static void FreeClosure(nint opaque)
    {
        if (opaque == 0) return;
        GCHandle.FromIntPtr(opaque).Free();
        Interlocked.Decrement(ref s_liveHandles);
    }

    /// <summary>
    /// A constructor (owned): <c>new name(...)</c> and plain calls both run <paramref name="function"/>, whose
    /// <c>thisValue</c> is <c>new.target</c> for <c>new</c> (undefined otherwise). <paramref name="prototype"/> becomes
    /// its <c>prototype</c>, with a <c>constructor</c> property pointing back.
    /// </summary>
    public JSValue NewConstructor(string name, int length, JsHostFunction function, JSValue prototype)
    {
        var f = NewFunction(name, length, function);
        Native.JS_SetConstructorBit(_ctx, f, 1);
        if (Native.JS_SetConstructor(_ctx, f, prototype) < 0)
        {
            Native.JS_FreeValue(_ctx, f);
            ThrowPending();
        }
        return f;
    }

    /// <summary>A plain object with the given prototype (owned).</summary>
    public JSValue NewObject(JSValue prototype)
    {
        var o = Native.JS_NewObjectProto(_ctx, prototype);
        if (o.IsException) ThrowPending();
        return o;
    }

    /// <summary>Sets the object's prototype.</summary>
    public void SetPrototype(JSValue obj, JSValue prototype)
    {
        if (Native.JS_SetPrototype(_ctx, obj, prototype) < 0) ThrowPending();
    }

    /// <summary>The object's prototype (owned).</summary>
    public JSValue GetPrototype(JSValue obj)
    {
        var p = Native.JS_GetPrototype(_ctx, obj);
        if (p.IsException) ThrowPending();
        return p;
    }

    /// <summary>
    /// The entries of an object that goja makes a Go map of (exportToMap): a Map's pairs, a Set's values with undefined for
    /// a value, any other object's own enumerable names. What is in a Map or a Set comes from the engine, not from the
    /// script's iterators.
    /// </summary>
    public void ForEachEntry(JSValue value, Action<JSValue, JSValue> each)
    {
        int kind;
        var inside = Native.sb_js_export(_ctx, value, &kind);
        if (inside.IsException) ThrowPending();
        try
        {
            if (kind == 2)
            {
                var isMap = Native.JS_IsMap(value) != 0;
                var n = Length(inside);
                for (uint i = 0; i < n; i++)
                {
                    var item = GetIndex(inside, i);
                    var (key, entry) = isMap ? (GetIndex(item, 0), GetIndex(item, 1)) : (Dup(item), JSValue.Undefined);
                    try
                    {
                        each(key, entry);
                    }
                    finally
                    {
                        Free(entry);
                        Free(key);
                        Free(item);
                    }
                }
                return;
            }
        }
        finally
        {
            Free(inside);
        }
        foreach (var name in Keys(value))
        {
            var key = NewString(name);
            var entry = Get(value, name);
            try
            {
                each(key, entry);
            }
            finally
            {
                Free(entry);
                Free(key);
            }
        }
    }

    public bool IsPromise(JSValue value) => value.IsObject && Native.JS_IsPromise(value) != 0;

    /// <summary>A JavaScript object that carries <paramref name="target"/> (owned), with Object.prototype as its prototype.</summary>
    public JSValue NewHostObject(object target) => NewHostObject(target, _objectProto);

    /// <summary>A JavaScript object that carries <paramref name="target"/> (owned), with the given prototype, where the
    /// methods for that kind of object live.</summary>
    public JSValue NewHostObject(object target, JSValue prototype) => NewHostObject(target, prototype, _hostClass);

    /// <summary>
    /// As <see cref="NewHostObject(object, JSValue)"/>; with <paramref name="goStruct"/>, the object can't get
    /// properties it doesn't have: as goja's wrapped Go structs, an assignment to one is ignored in sloppy-mode code
    /// and throws "Cannot assign to property x of a host object" in strict-mode code. Its fields are then own
    /// properties (defined, not assigned).
    /// </summary>
    public JSValue NewHostObject(object target, JSValue prototype, bool goStruct) => NewHostObject(target, prototype, goStruct ? _goStructClass : _hostClass);

    /// <summary>
    /// A host object that shows its prototype's members as its own, as goja shows a Go value: they are its enumerable
    /// keys, a method read from it stays bound to it, and it refuses properties it doesn't have.
    /// </summary>
    /// <param name="target">The .NET object.</param>
    /// <param name="prototype">A prototype from <see cref="NewGoPrototype"/>, or one that inherits from it.</param>
    public JSValue NewGoObject(object target, JSValue prototype) => NewHostObject(target, prototype, _goObjectClass);

    /// <summary>
    /// A prototype (owned) for <see cref="NewGoObject"/>: its non-configurable properties, and those of the prototypes it
    /// inherits from, are the objects' members; <paramref name="keys"/> are their keys, in order.
    /// </summary>
    public JSValue NewGoPrototype(JSValue parent, IReadOnlyList<string> keys)
    {
        var proto = Native.JS_NewObjectProtoClass(_ctx, parent, _goPrototypeClass);
        if (proto.IsException) ThrowPending();
        int r;
        fixed (byte* names = System.Text.Encoding.UTF8.GetBytes(string.Concat(keys.Select(k => k + "\0")) + "\0"))
            r = Native.sb_js_set_go_keys(_ctx, proto, names, (uint)keys.Count);
        if (r < 0)
        {
            Native.JS_FreeValue(_ctx, proto);
            ThrowPending();
        }
        return proto;
    }

    JSValue NewHostObject(object target, JSValue prototype, uint classId)
    {
        var obj = Native.JS_NewObjectProtoClass(_ctx, prototype, classId);
        if (obj.IsException) ThrowPending();
        var handle = GCHandle.Alloc(target);
        Interlocked.Increment(ref s_liveHandles);
        Native.JS_SetOpaque(obj, GCHandle.ToIntPtr(handle));
        return obj;
    }

    /// <summary>The .NET object a host object carries, or null for any other value.</summary>
    public object? GetHost(JSValue value)
    {
        var p = HostPointer(value);
        return p == 0 ? null : ValueAt(p);
    }

    // What a host object's handle holds: the value itself, or the place in a Go struct that it is in.
    static object? ValueAt(nint handle) => GCHandle.FromIntPtr(handle).Target is var x && x is IGoPlace place ? place.Value : x;

    // The GCHandle a host object (of any of the three classes) carries, or 0.
    nint HostPointer(JSValue value)
    {
        if (!value.IsObject) return 0;
        var id = Native.JS_GetClassID(value);
        return id == _goObjectClass || id == _hostClass || id == _goStructClass ? Native.JS_GetOpaque(value, id) : 0;
    }

    /// <summary>
    /// Whether a failed assignment in the running host function (a setter or a Proxy trap) must throw, as goja's
    /// conversion errors do: the code that called it is strict-mode code, or a built-in function such as
    /// Array.prototype.push or Object.assign (which always ask goja to throw). Sloppy-mode code gets no error.
    /// </summary>
    public bool CallerThrows => _converting || Native.sb_js_caller_throws(_ctx) != 0;

    bool _converting;

    /// <summary>Runs a setter of a Go field from .NET: why the value can't be converted, or null once it is set.</summary>
    public string? TrySet(Action set)
    {
        const string Prefix = "Go struct conversion error: ";
        var before = _converting;
        _converting = true;
        try
        {
            set();
            return null;
        }
        catch (Runtime.JsErrorException e)
        {
            return e.Message.StartsWith(Prefix, StringComparison.Ordinal) ? e.Message[Prefix.Length..] : e.Message;
        }
        finally
        {
            _converting = before;
        }
    }

    /// <summary>A new Proxy (owned) over <paramref name="target"/> with the traps of <paramref name="handler"/> (both borrowed).</summary>
    public JSValue NewProxy(JSValue target, JSValue handler)
    {
        var r = Native.JS_NewProxy(_ctx, target, handler);
        if (r.IsException) ThrowPending();
        return r;
    }

    public bool IsProxy(JSValue value) => value.IsObject && Native.JS_IsProxy(value) != 0;

    /// <summary>A Proxy's target (owned), or undefined for any other value.</summary>
    public JSValue ProxyTarget(JSValue value)
    {
        if (!value.IsObject || Native.JS_IsProxy(value) == 0) return JSValue.Undefined;
        var r = Native.JS_GetProxyTarget(_ctx, value);
        if (r.IsException) ThrowPending();
        return r;
    }

    /// <summary>Whether the object or its prototypes have the property (JavaScript's <c>in</c>; a Proxy's has trap runs).</summary>
    public bool Has(JSValue obj, string name)
    {
        Enter();
        try
        {
            var atom = NewAtom(name);
            try
            {
                var r = Native.JS_HasProperty(_ctx, obj, atom);
                if (r < 0) ThrowPending();
                return r != 0;
            }
            finally
            {
                Native.JS_FreeAtom(_ctx, atom);
            }
        }
        finally
        {
            Exit();
        }
    }

    /// <summary>Deletes an own property as <c>delete</c> does in sloppy-mode code; false when it can't be deleted.</summary>
    public bool Delete(JSValue obj, string name)
    {
        Enter();
        try
        {
            var atom = NewAtom(name);
            try
            {
                var r = Native.JS_DeleteProperty(_ctx, obj, atom, 0);
                if (r < 0) ThrowPending();
                return r != 0;
            }
            finally
            {
                Native.JS_FreeAtom(_ctx, atom);
            }
        }
        finally
        {
            Exit();
        }
    }

    public bool IsDate(JSValue value) => value.IsObject && Native.JS_IsDate(value) != 0;

    // A private symbol's atom: an object (an array) that stands for a .NET value keeps it there.
    uint _goValueAtom;

    /// <summary>
    /// Marks <paramref name="obj"/> (an array, say) as standing for <paramref name="value"/>: <see cref="ToNet(JSValue)"/>
    /// and <see cref="GetGoValue"/> give the .NET value back, as goja exports a wrapped Go slice as the slice itself.
    /// With <paramref name="configurable"/>, the mark is a configurable property, as a Proxy's target needs (a Proxy
    /// must list every non-configurable property of its target among its own keys); a Proxy over the object then
    /// stands for the value too (<see cref="ProxyGoValue"/>).
    /// </summary>
    public void SetGoValue(JSValue obj, object value, bool configurable = false)
    {
        Enter();
        try
        {
            if (_goValueAtom == 0)
            {
                var symbol = Eval("Symbol(\"go value\")", "<smrutibase>");
                try
                {
                    _goValueAtom = Native.JS_ValueToAtom(_ctx, symbol);
                }
                finally
                {
                    Free(symbol);
                }
                if (_goValueAtom == 0) ThrowPending();
                Native.JS_SetRuntimeOpaque(_rt, (nint)_goValueAtom); // engine.c finds the mark by it
            }
            // Takes the host object.
            if (Native.JS_DefinePropertyValue(_ctx, obj, _goValueAtom, NewHostObject(value), configurable ? Native.PropConfigurable : 0) < 0) ThrowPending();
        }
        finally
        {
            Exit();
        }
    }

    /// <summary>The .NET value <paramref name="obj"/> stands for (<see cref="SetGoValue"/>), or null.</summary>
    public object? GetGoValue(JSValue obj)
    {
        if (_goValueAtom == 0 || !obj.IsObject) return null;
        var v = Native.JS_GetProperty(_ctx, obj, _goValueAtom);
        if (v.IsException) ThrowPending();
        try
        {
            return GetHost(v);
        }
        finally
        {
            Free(v);
        }
    }

    /// <summary>Makes an object marked with <see cref="SetGoValue"/> stand for another value from now on.</summary>
    public void ReplaceGoValue(JSValue obj, object value)
    {
        var mark = Native.JS_GetProperty(_ctx, obj, _goValueAtom);
        if (mark.IsException) ThrowPending();
        try
        {
            SetHost(mark, value);
        }
        finally
        {
            Free(mark);
        }
    }

    /// <summary>
    /// The .NET value a Proxy's target stands for (<see cref="SetGoValue"/>), read from the target without running the
    /// Proxy's traps; null for any other value (and for a revoked Proxy).
    /// </summary>
    public object? ProxyGoValue(JSValue value)
    {
        if (!value.IsObject || Native.JS_IsProxy(value) == 0) return null;
        var target = Native.JS_GetProxyTarget(_ctx, value);
        if (target.IsException)
        {
            Free(Native.JS_GetException(_ctx));
            return null;
        }
        try
        {
            return target.IsObject && Native.JS_IsProxy(target) == 0 ? GetGoValue(target) : null;
        }
        finally
        {
            Free(target);
        }
    }

    /// <summary>
    /// Whether two objects that carry (or stand for, <see cref="SetGoValue"/>) these two .NET objects are equal, for
    /// <c>===</c>, <c>==</c>, Object.is, switch and the array searches: goja compares the Go values (tools/quickjs/engine.c).
    /// The same .NET object, unless a program sets another rule. It must not call into a VM.
    /// </summary>
    public static Func<object, object, bool> SameHost { get; set; } = ReferenceEquals;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static int HostEqual(nint a, nint b)
    {
        try
        {
            // every byte slice's array carries the same mark, whatever its bytes
            return ValueAt(a) is { } x and not GoByteSliceMark && ValueAt(b) is { } y && SameHost(x, y) ? 1 : 0;
        }
        catch (Exception)
        {
            return 0; // no exception may cross into C
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static void FinalizeHostObject(nint rt, JSValue value)
    {
        var p = Native.JS_GetOpaque(value, Native.JS_GetClassID(value));
        if (p == 0) return;
        GCHandle.FromIntPtr(p).Free();
        Interlocked.Decrement(ref s_liveHandles);
    }

    /// <summary>Defines a getter and/or setter property backed by host functions.</summary>
    public void DefineAccessor(JSValue obj, string name, JsHostFunction? getter, JsHostFunction? setter, bool enumerable = true, bool configurable = true)
    {
        Enter();
        try
        {
            var g = getter is null ? JSValue.Undefined : NewFunction("get " + name, 0, getter);
            var s = setter is null ? JSValue.Undefined : NewFunction("set " + name, 1, setter);
            var atom = NewAtom(name);
            try
            {
                // Takes g and s.
                if (Native.JS_DefinePropertyGetSet(_ctx, obj, atom, g, s, (configurable ? Native.PropConfigurable : 0) | (enumerable ? Native.PropEnumerable : 0)) < 0) ThrowPending();
            }
            finally
            {
                Native.JS_FreeAtom(_ctx, atom);
            }
        }
        finally
        {
            Exit();
        }
    }

    /// <summary>
    /// Defines a getter and/or setter property from functions made before (borrowed; each is duplicated), so many
    /// objects can share one pair of functions (DynamicModel's fields). A Go struct object's fields are not
    /// <paramref name="configurable"/>: goja can't delete them, so <c>delete</c> leaves them (and throws in strict code).
    /// </summary>
    public void DefineAccessor(JSValue obj, string name, JSValue getter, JSValue setter, bool enumerable, bool configurable = true)
    {
        Enter();
        try
        {
            var atom = NewAtom(name);
            try
            {
                // Takes the duplicated getter and setter.
                if (Native.JS_DefinePropertyGetSet(_ctx, obj, atom, Dup(getter), Dup(setter), (configurable ? Native.PropConfigurable : 0) | (enumerable ? Native.PropEnumerable : 0)) < 0) ThrowPending();
            }
            finally
            {
                Native.JS_FreeAtom(_ctx, atom);
            }
        }
        finally
        {
            Exit();
        }
    }

    /// <summary>Object.preventExtensions: assigning a new property is then ignored (a TypeError in strict code).</summary>
    public void PreventExtensions(JSValue obj)
    {
        if (Native.JS_PreventExtensions(_ctx, obj) < 0) ThrowPending();
    }

    /// <summary>
    /// Makes a host object carry another .NET object from now on (Go's <c>*v = *other</c> on a struct a script holds:
    /// recordQuery's one() puts the found record into the Record passed in).
    /// </summary>
    public void SetHost(JSValue value, object target)
    {
        var p = HostPointer(value);
        if (p == 0) throw new ArgumentException("not a host object", nameof(value));
        var handle = GCHandle.FromIntPtr(p);
        if (handle.Target is IGoPlace place) place.Value = target;
        else handle.Target = target;
    }

    uint NewAtom(string name)
    {
        using var z = new Utf8Z(name, stackalloc byte[256]);
        uint atom;
        fixed (byte* n = z.Bytes) atom = Native.JS_NewAtomLen(_ctx, n, (nuint)z.Length);
        if (atom == 0) ThrowPending();
        return atom;
    }

    // ---- Values -------------------------------------------------------------------------------------------------

    public void Free(JSValue value)
    {
        if (value.HasRefCount) Native.JS_FreeValue(_ctx, value);
    }

    public JSValue Dup(JSValue value) => value.HasRefCount ? Native.JS_DupValue(_ctx, value) : value;

    public JSValue NewObject()
    {
        var o = Native.JS_NewObject(_ctx);
        if (o.IsException) ThrowPending();
        return o;
    }

    public JSValue NewArray()
    {
        var a = Native.JS_NewArray(_ctx);
        if (a.IsException) ThrowPending();
        return a;
    }

    /// <summary>
    /// A Go []byte as goja shows it (owned): an array of numbers, so Array.isArray holds and the array methods work, that
    /// goes back to .NET as a byte[] of its elements at that moment, each converted as Go's uint8 conversion (truncated,
    /// wrapping), as goja exports a wrapped Go slice as the slice itself (Go's JSON writes it as base64, cast as text).
    /// </summary>
    public JSValue NewByteSlice(ReadOnlySpan<byte> bytes)
    {
        var a = NewArray();
        try
        {
            for (var i = 0; i < bytes.Length; i++) SetIndex(a, (uint)i, JSValue.Int32(bytes[i]));
            SetGoValue(a, GoByteSliceMark.Instance);
            return a;
        }
        catch
        {
            Free(a);
            throw;
        }
    }

    /// <summary>Whether a value is such an array, or the memory of a typed array.</summary>
    public bool IsBytes(JSValue value) => BytesOf(value) is not null || IsArray(value) && GetGoValue(value) is GoByteSliceMark;

    public bool IsMap(JSValue value) => value.IsObject && Native.JS_IsMap(value) != 0;

    // A byte slice's array as a byte[]: its elements now, each as uint8(int64(x)).
    byte[] ByteSliceOf(JSValue v)
    {
        long n;
        if (Native.JS_GetLength(_ctx, v, &n) < 0) ThrowPending();
        var r = new byte[n];
        for (var i = 0; i < n; i++)
        {
            var e = Native.JS_GetPropertyUint32(_ctx, v, (uint)i);
            if (e.IsException) ThrowPending();
            try
            {
                double d;
                if (Native.JS_ToFloat64(_ctx, &d, e) < 0) ThrowPending();
                r[i] = double.IsFinite(d) ? unchecked((byte)GoCast.Truncate(d)) : (byte)0;
            }
            finally
            {
                Free(e);
            }
        }
        return r;
    }

    /// <summary>A JavaScript string (owned). ASCII text is stored with one byte per character, as QuickJS-ng stores
    /// its own; other text as UTF-16, unpaired surrogates included.</summary>
    public JSValue NewString(string value)
    {
        JSValue r;
        if (Ascii.IsValid(value))
        {
            var buffer = value.Length <= 512 ? stackalloc byte[value.Length] : new byte[value.Length];
            Encoding.ASCII.GetBytes(value, buffer);
            fixed (byte* p = buffer) r = Native.JS_NewStringLen(_ctx, p, (nuint)value.Length);
        }
        else
        {
            fixed (char* p = value) r = Native.JS_NewStringUTF16(_ctx, p, (nuint)value.Length);
        }
        if (r.IsException) ThrowPending();
        return r;
    }

    public JSValue NewDate(DateTime utc)
    {
        var r = Native.JS_NewDate(_ctx, (utc.ToUniversalTime() - DateTime.UnixEpoch).TotalMilliseconds);
        if (r.IsException) ThrowPending();
        return r;
    }

    public JSValue NewBytes(ReadOnlySpan<byte> bytes)
    {
        JSValue r;
        fixed (byte* p = bytes) r = Native.JS_NewUint8ArrayCopy(_ctx, p, (nuint)bytes.Length);
        if (r.IsException) ThrowPending();
        return r;
    }

    /// <summary>A property's value (owned). Getters run.</summary>
    public JSValue Get(JSValue obj, string name)
    {
        Enter();
        try
        {
            using var z = new Utf8Z(name, stackalloc byte[256]);
            JSValue r;
            fixed (byte* n = z.Bytes) r = Native.JS_GetPropertyStr(_ctx, obj, n);
            if (r.IsException) ThrowPending();
            return r;
        }
        finally
        {
            Exit();
        }
    }

    /// <summary>Sets a property as an assignment does (setters run); takes <paramref name="value"/>.</summary>
    public void Set(JSValue obj, string name, JSValue value)
    {
        Enter();
        try
        {
            using var z = new Utf8Z(name, stackalloc byte[256]);
            int r;
            fixed (byte* n = z.Bytes) r = Native.JS_SetPropertyStr(_ctx, obj, n, value);
            if (r < 0) ThrowPending();
        }
        finally
        {
            Exit();
        }
    }

    /// <summary>Defines an own data property (no setters run); takes <paramref name="value"/>.</summary>
    public void Define(JSValue obj, string name, JSValue value, bool enumerable = true, bool writable = true, bool configurable = true)
    {
        var flags = (enumerable ? Native.PropEnumerable : 0) | (writable ? Native.PropWritable : 0) | (configurable ? Native.PropConfigurable : 0);
        using var z = new Utf8Z(name, stackalloc byte[256]);
        int r;
        fixed (byte* n = z.Bytes) r = Native.JS_DefinePropertyValueStr(_ctx, obj, n, value, flags);
        if (r < 0) ThrowPending();
    }

    public JSValue GetIndex(JSValue obj, uint index)
    {
        Enter();
        try
        {
            var r = Native.JS_GetPropertyUint32(_ctx, obj, index);
            if (r.IsException) ThrowPending();
            return r;
        }
        finally
        {
            Exit();
        }
    }

    /// <summary>Sets an element; takes <paramref name="value"/>.</summary>
    public void SetIndex(JSValue obj, uint index, JSValue value)
    {
        Enter();
        try
        {
            if (Native.JS_SetPropertyUint32(_ctx, obj, index, value) < 0) ThrowPending();
        }
        finally
        {
            Exit();
        }
    }

    public long Length(JSValue obj)
    {
        Enter();
        try
        {
            long n;
            if (Native.JS_GetLength(_ctx, obj, &n) < 0) ThrowPending();
            return n;
        }
        finally
        {
            Exit();
        }
    }

    /// <summary>The object's own enumerable string keys, in JavaScript's order.</summary>
    public List<string> Keys(JSValue obj)
    {
        Enter();
        try
        {
            JSPropertyEnum* tab;
            uint len;
            if (Native.JS_GetOwnPropertyNames(_ctx, &tab, &len, obj, Native.GpnStringMask | Native.GpnEnumOnly) < 0) ThrowPending();
            try
            {
                var keys = new List<string>((int)len);
                for (var i = 0; i < len; i++) keys.Add(AtomToString(tab[i].Atom));
                return keys;
            }
            finally
            {
                Native.JS_FreePropertyEnum(_ctx, tab, len);
            }
        }
        finally
        {
            Exit();
        }
    }

    string AtomToString(uint atom)
    {
        nuint len;
        var p = Native.JS_AtomToCStringLen(_ctx, &len, atom);
        if (p == null) ThrowPending();
        try
        {
            return DecodeWtf8(p, checked((int)len));
        }
        finally
        {
            Native.JS_FreeCString(_ctx, p);
        }
    }

    public bool IsFunction(JSValue value) => value.IsObject && Native.JS_IsFunction(_ctx, value) != 0;
    public bool IsArray(JSValue value) => value.IsObject && Native.JS_IsArray(value) != 0;

    /// <summary>Whether the value is an ArrayBuffer (goja exports one as its own type, not as bytes).</summary>
    public bool IsArrayBuffer(JSValue value) => value.IsObject && Native.JS_IsArrayBuffer(value) != 0;
    public bool IsError(JSValue value) => value.IsObject && Native.JS_IsError(value) != 0;

    /// <summary>The string itself, or null when the value isn't a string.</summary>
    public string? AsString(JSValue value) => value.IsString ? ToNetString(value) : null;

    /// <summary>JavaScript's <c>String(value)</c>. Unpaired surrogates become U+FFFD, as goja's values do when they
    /// turn into Go strings.</summary>
    public string ToNetString(JSValue value)
    {
        if (value.Kind == JSValue.TagInt) return value.AsInt32.ToString(CultureInfo.InvariantCulture);
        Enter();
        try
        {
            nuint len;
            var p = Native.JS_ToCStringLen2(_ctx, &len, value, 0);
            if (p == null) ThrowPending();
            try
            {
                return DecodeWtf8(p, checked((int)len));
            }
            finally
            {
                Native.JS_FreeCString(_ctx, p);
            }
        }
        finally
        {
            Exit();
        }
    }

    /// <summary>JavaScript's <c>Number(value)</c>.</summary>
    public double ToNumber(JSValue value)
    {
        if (value.Kind == JSValue.TagInt) return value.AsInt32;
        if (value.Kind == JSValue.TagFloat64) return value.AsFloat64;
        // goja's words
        if (value.IsSymbol) throw new Runtime.JsErrorException(JsErrorKind.TypeError, "Cannot convert a Symbol value to a number");
        if (value.IsBigInt) throw new Runtime.JsErrorException(JsErrorKind.TypeError, "Cannot convert a BigInt value to a number");
        Enter();
        try
        {
            double d;
            if (Native.JS_ToFloat64(_ctx, &d, value) < 0) ThrowPending();
            return d;
        }
        finally
        {
            Exit();
        }
    }

    /// <summary>JavaScript's <c>Boolean(value)</c>.</summary>
    public bool ToBoolean(JSValue value)
    {
        if (value.Kind == JSValue.TagBool) return value.AsBool;
        var r = Native.JS_ToBool(_ctx, value);
        if (r < 0) ThrowPending();
        return r != 0;
    }

    /// <summary>JSON.parse (owned result).</summary>
    public JSValue ParseJson(string json)
    {
        Enter();
        try
        {
            JSValue r;
            using (var src = new Utf8Z(json, default))
            {
                fixed (byte* s = src.Bytes)
                fixed (byte* f = "<json>\0"u8)
                    r = Native.JS_ParseJSON(_ctx, s, (nuint)src.Length, f);
            }
            if (r.IsException) ThrowPending();
            return r;
        }
        finally
        {
            Exit();
        }
    }

    /// <summary>JSON.stringify, or null where it gives undefined (a function, undefined itself).</summary>
    public string? Stringify(JSValue value)
    {
        Enter();
        try
        {
            var r = Native.JS_JSONStringify(_ctx, value, JSValue.Undefined, JSValue.Undefined);
            if (r.IsException) ThrowPending();
            if (r.IsUndefined) return null;
            try
            {
                return ToNetString(r);
            }
            finally
            {
                Native.JS_FreeValue(_ctx, r);
            }
        }
        finally
        {
            Exit();
        }
    }

    /// <summary>
    /// A .NET value as a JavaScript value (owned): null, strings, booleans, numbers, byte arrays (Uint8Array),
    /// DateTime (Date), then whatever <see cref="HostWrapper"/> wraps, then dictionaries (objects, in their order) and
    /// other sequences (arrays); anything else becomes a host object carrying it.
    /// </summary>
    public JSValue ToJs(object? value)
    {
        if (TryToJsLeaf(value, out var leaf)) return leaf;
        // dictionaries and sequences: filled from a list of open containers rather than by recursion, so a value
        // nested as deep as Go's JSON allows (10,000 levels) converts without using the stack; each open container
        // keeps a reference of its own until it is complete
        var root = NewContainer(value!);
        var open = new List<(JSValue Target, System.Collections.IEnumerator Items, bool IsMap, uint Index)>();
        try
        {
            open.Add((Dup(root), Items(value!), value is System.Collections.IDictionary, 0));
            while (open.Count > 0)
            {
                var (target, items, isMap, index) = open[^1];
                if (!items.MoveNext())
                {
                    (items as IDisposable)?.Dispose();
                    Free(target);
                    open.RemoveAt(open.Count - 1);
                    continue;
                }
                object? item;
                var key = "";
                if (isMap)
                {
                    var e = (System.Collections.DictionaryEntry)items.Current!;
                    key = Convert.ToString(e.Key, CultureInfo.InvariantCulture) ?? "";
                    item = e.Value;
                }
                else item = items.Current;
                open[^1] = (target, items, isMap, index + 1);
                if (!TryToJsLeaf(item, out var v))
                {
                    if (open.Count >= MaxToJsDepth) throw new InvalidOperationException("The value is nested too deeply to pass to JavaScript.");
                    v = NewContainer(item!);
                    open.Add((Dup(v), Items(item!), item is System.Collections.IDictionary, 0));
                }
                if (isMap) Set(target, key, v);
                else SetIndex(target, index, v);
            }
            return root;
        }
        catch
        {
            foreach (var f in open) Free(f.Target);
            Free(root);
            throw;
        }
    }

    JSValue NewContainer(object value) => value is System.Collections.IDictionary ? NewObject() : NewArray();

    static System.Collections.IEnumerator Items(object value) =>
        value is System.Collections.IDictionary map ? map.GetEnumerator() : ((System.Collections.IEnumerable)value).GetEnumerator();

    // A value that isn't a dictionary or a sequence, converted (owned); false for a dictionary or a sequence.
    bool TryToJsLeaf(object? value, out JSValue result)
    {
        switch (value)
        {
            case null: result = JSValue.Null; return true;
            case string s: result = NewString(s); return true;
            case bool b: result = JSValue.Bool(b); return true;
            case int i: result = JSValue.Int32(i); return true;
            case long l: result = JSValue.Number(l); return true;
            case double d: result = JSValue.Number(d); return true;
            case float f: result = JSValue.Number((double)f); return true;
            case decimal m: result = JSValue.Number((double)m); return true;
            case short or byte or sbyte or ushort or uint: result = JSValue.Number(Convert.ToInt64(value, CultureInfo.InvariantCulture)); return true;
            case ulong u: result = u <= long.MaxValue ? JSValue.Number((long)u) : JSValue.Float64(u); return true;
            case byte[] bytes: result = NewByteSlice(bytes); return true;
            case BigInteger big: result = NewBigInt(big); return true;
            // a script's own date that Go kept (in the store, in a record): a time.Time by now
            case DateTime { Kind: DateTimeKind.Local } local when HostWrapper is { } times && times(this, GoTime.From(local), out result): return true;
            case DateTime dt: result = NewDate(dt); return true;
            case DateTimeOffset dto: result = NewDate(dto.UtcDateTime); return true;
            case JsValueBox box: result = Dup(box.Value); return true;
        }
        if (HostWrapper is { } wrap && wrap(this, value, out result)) return true;
        if (value is System.Collections.IEnumerable)
        {
            result = default;
            return false;
        }
        result = NewHostObject(value);
        return true;
    }

    /// <summary>
    /// Wraps the .NET objects it knows (returns true with an owned value), before <see cref="ToJs(object?)"/> copies
    /// dictionaries and sequences: the bindings layer gives each bound type its own prototype here.
    /// </summary>
    public JsHostWrapper? HostWrapper { get; set; }

    /// <summary>Data a bindings layer keeps with the VM (its prototypes, caches, the require registry).</summary>
    public object? Tag { get; set; }

    /// <summary>
    /// A JavaScript value as a .NET value: undefined and null as null, booleans, whole numbers up to 2^53 as long
    /// and other numbers as double, strings, BigInt as BigInteger, Date as DateTime (UTC), Uint8Array and ArrayBuffer as
    /// byte[], arrays, sets, maps (lists of pairs), other typed arrays and a function's arguments as List, a boxed value
    /// as what is inside, a symbol as its description, host objects as the object they carry, functions as null, and
    /// other objects as a Dictionary of their own enumerable properties in JavaScript's order. Getters run. As goja's
    /// Export, an array or object reached twice gives the same List or Dictionary, so a cyclic value gives cyclic
    /// .NET data; code that walks the result must stop at a depth or detect cycles.
    /// </summary>
    public object? ToNet(JSValue value) => ToNet(value, markFunctions: false, localDates: false);

    /// <summary>
    /// goja's Export as the bindings use it: as <see cref="ToNet(JSValue)"/>, but a Date is a local time (Go's time.Time
    /// in the local zone), and with <paramref name="markFunctions"/> a function is
    /// <see cref="JsFunctionMarker.Instance"/> instead of null.
    /// </summary>
    public object? Export(JSValue value, bool markFunctions) => ToNet(value, markFunctions, localDates: true);

    /// <summary>As <see cref="Export"/> marking functions, but one of the bindings is a <see cref="HostFunction"/>, for a template that may call it.</summary>
    public object? ExportWithFunctions(JSValue value) => ToNet(value, markFunctions: true, localDates: true, hostFunctions: true);

    HostFunction? HostFunctionOf(JSValue f)
    {
        JSValue self;
        int signature, length;
        var handle = Native.sb_js_host_function(_ctx, f, &self, &signature, &length);
        if (handle == 0) return null;
        try
        {
            var target = GetHost(self);
            if (signature == HostFunction.Method && target is null) return null; // read from the class, not from an object
            return new HostFunction((JsHostFunction)GCHandle.FromIntPtr(handle).Target!, signature, length, target);
        }
        finally
        {
            Free(self);
        }
    }

    object? ToNet(JSValue value, bool markFunctions, bool localDates, bool hostFunctions = false)
    {
        Enter();
        try
        {
            return ToNetCore(value, (markFunctions ? 1 : 0) | (localDates ? 2 : 0) | (hostFunctions ? 4 : 0));
        }
        finally
        {
            Exit();
        }
    }

    /// <summary>
    /// The bytes (a copy) of an ArrayBuffer, a DataView or a typed array of any kind, as goja hands them to Go for a
    /// []byte: the memory itself, so a Uint16Array gives two bytes for each number. Null for any other value.
    /// </summary>
    public byte[]? BytesOf(JSValue value)
    {
        if (!value.IsObject) return null;
        Enter();
        try
        {
            return TryGetMemory(value, out var memory) ? memory.ToArray() : null;
        }
        finally
        {
            Exit();
        }
    }

    /// <summary>
    /// What Go wrote into a []byte that a script gave it: goja shares the memory of an ArrayBuffer, a view of one and a
    /// Go byte slice with Go, so the script sees it there (<c>file.read(new Uint8Array(1024))</c>). An ordinary array is
    /// copied on its way to Go and stays as it is.
    /// </summary>
    public void WriteBytes(JSValue value, ReadOnlySpan<byte> bytes)
    {
        if (!value.IsObject || bytes.IsEmpty) return;
        Enter();
        try
        {
            if (TryGetMemory(value, out var memory)) bytes[..Math.Min(bytes.Length, memory.Length)].CopyTo(memory);
            else if (IsArray(value) && GetGoValue(value) is GoByteSliceMark)
                for (var i = 0; i < bytes.Length; i++) SetIndex(value, (uint)i, JSValue.Int32(bytes[i]));
        }
        finally
        {
            Exit();
        }
    }

    // The memory behind an ArrayBuffer or a view of one, valid until the script runs again. A DataView's part of its
    // buffer is read from its properties, which a script can cover with others: never past the buffer.
    bool TryGetMemory(JSValue value, out Span<byte> memory)
    {
        memory = default;
        nuint offset = 0, length = nuint.MaxValue, perElement, size;
        JSValue buffer;
        if (Native.JS_IsArrayBuffer(value) != 0) buffer = Dup(value);
        else if (Native.JS_GetTypedArrayType(value) >= 0) buffer = Native.JS_GetTypedArrayBuffer(_ctx, value, &offset, &length, &perElement);
        else if (Native.JS_IsDataView(value) != 0)
        {
            offset = Part("byteOffset");
            length = Part("byteLength");
            buffer = Get(value, "buffer");
        }
        else return false;
        if (buffer.IsException) ThrowPending();
        try
        {
            var p = Native.JS_GetArrayBuffer(_ctx, &size, buffer);
            if (p == null) ThrowPending(); // a detached buffer
            offset = Math.Min(offset, size);
            memory = new Span<byte>(p + offset, checked((int)Math.Min(length, size - offset)));
            return true;
        }
        finally
        {
            Free(buffer); // the value itself keeps it alive
        }

        nuint Part(string name)
        {
            var v = Get(value, name);
            try
            {
                return (nuint)Math.Clamp(ToNumber(v), 0, int.MaxValue);
            }
            finally
            {
                Free(v);
            }
        }
    }

    /// <summary>
    /// As <see cref="ToNet(JSValue)"/>, but a function becomes <see cref="JsFunctionMarker.Instance"/> instead of null,
    /// for code that must tell them apart (goja exports a function as a Go func, which Go's JSON encoder refuses).
    /// </summary>
    public object? ToNetMarkingFunctions(JSValue value) => ToNet(value, markFunctions: true, localDates: false);

    // An array or object ToNet is filling: the JavaScript value (borrowed from the kept references), what is read from
    // it, and the next index.
    sealed class OpenValue
    {
        public JSValue Source;
        public List<object?>? List;
        public Dictionary<string, object?>? Map;
        public JSPropertyEnum* Names;
        public uint Count, Index;
    }

    // goja's Export: arrays and plain objects are copied from a list of open values rather than by recursion, so a
    // value nested 10,000 deep (Go's JSON limit) converts without using the stack, and each array or object is copied
    // once (objectExportCtx): a value reached twice is the same .NET object, and a cycle stays a cycle, which Go's
    // JSON encoder then reports ("encountered a cycle via map[string]interface {}"). Every array and object copied is
    // kept referenced until the end, so a getter's temporary object can't be freed and its address reused by another.
    object? ToNetCore(JSValue value, int flags)
    {
        var open = new List<OpenValue>();
        var kept = new List<JSValue>();
        var seen = new Dictionary<ulong, object>();
        var deepest = 0;
        try
        {
            var root = ToNetOne(value, open, seen, kept, flags);
            while (open.Count > 0)
            {
                if (open.Count > deepest) deepest = open.Count;
                var top = open[^1];
                if (top.Index == top.Count)
                {
                    Close(top);
                    open.RemoveAt(open.Count - 1);
                    continue;
                }
                var i = top.Index++;
                var e = top.List is not null ? Native.JS_GetPropertyUint32(_ctx, top.Source, i) : Native.JS_GetProperty(_ctx, top.Source, top.Names[i].Atom);
                if (e.IsException) ThrowPending();
                try
                {
                    var item = ToNetOne(e, open, seen, kept, flags);
                    if (top.List is not null) top.List.Add(item);
                    else top.Map![AtomToString(top.Names[i].Atom)] = item;
                }
                finally
                {
                    Free(e);
                }
            }
            CheckStackFor(deepest);
            return root;
        }
        finally
        {
            foreach (var o in open) Close(o);
            foreach (var k in kept) Free(k);
        }
    }

    void Close(OpenValue o)
    {
        o.Source = JSValue.Undefined;
        if (o.Names != null) Native.JS_FreePropertyEnum(_ctx, o.Names, o.Count);
        o.Names = null;
    }

    // A result nested more than 64 levels deep and too little stack left for code to walk it by recursion (JavaScript
    // itself deep in recursion): JavaScript's RangeError rather than a stack overflow, which would end the process.
    static void CheckStackFor(int depth)
    {
        if (depth <= 64) return;
        var low = StackLow();
        if (low == 0) return; // unknown: the host call's own check is all there is
        byte probe = 0;
        var sp = (nuint)(&probe);
        if (sp <= low || sp - low < MinimumHostStack + (nuint)depth * StackPerLevel)
            throw new Runtime.JsErrorException(JsErrorKind.RangeError, "Maximum call stack size exceeded");
    }

    /// <summary>
    /// A number as goja exports it (its floatToValue): a whole number up to 2^53 is an int64, though QuickJS keeps those
    /// past int32 as doubles (Date.now()); any other number, and -0, is a float64.
    /// </summary>
    internal static object GojaNumber(double d)
    {
        const double MaxInt = 1L << 53;
        if (d == Math.Truncate(d) && Math.Abs(d) <= MaxInt && !(d == 0 && double.IsNegative(d))) return (long)d;
        return d; // not "cond ? (long)d : d", which makes both a double
    }

    // One value: scalars and the objects that aren't copied member by member are converted at once; an array or a
    // plain object becomes an empty List or Dictionary that is added to the open values (or the one copied before).
    // flags: 1 marks functions, 2 gives Dates as local times, 4 gives the bindings' own functions.
    object? ToNetOne(JSValue v, List<OpenValue> open, Dictionary<ulong, object> seen, List<JSValue> kept, int flags)
    {
        switch (v.Kind)
        {
            case JSValue.TagInt: return (long)v.AsInt32;
            case JSValue.TagFloat64: return GojaNumber(v.AsFloat64);
            case JSValue.TagBool: return v.AsBool;
            case JSValue.TagString:
            case JSValue.TagStringRope: return ToNetString(v);
            case JSValue.TagBigInt:
            case JSValue.TagShortBigInt: return BigInteger.Parse(ToNetString(v), CultureInfo.InvariantCulture); // *big.Int
            case JSValue.TagSymbol: return SymbolText(v);
            case JSValue.TagObject: break;
            default: return null;
        }
        if (GetHost(v) is { } host) return host;
        if (Native.JS_IsFunction(_ctx, v) != 0) return (flags & 4) != 0 && HostFunctionOf(v) is { } f ? f : (flags & 1) != 0 ? JsFunctionMarker.Instance : null;
        if (Native.JS_IsDate(v) != 0)
        {
            double ms;
            if (Native.JS_ToFloat64(_ctx, &ms, v) < 0) ThrowPending();
            if (double.IsNaN(ms)) return null;
            var utc = DateTime.UnixEpoch.AddMilliseconds(ms);
            return (flags & 2) != 0 ? utc.ToLocalTime() : utc;
        }
        if (Native.JS_GetTypedArrayType(v) is >= 0 and var elements) return TypedArrayToNet(v, elements);
        if (Native.JS_IsArrayBuffer(v) != 0) return BytesOf(v);
        // a Proxy that stands for a .NET value (a Go slice or map the bindings show through one)
        if (Native.JS_IsProxy(v) != 0 && ProxyGoValue(v) is { } viewed) return viewed is Runtime.IGoValueView view ? view.GoValue : viewed;
        var isArray = Native.JS_IsArray(v) != 0;
        if (isArray && GetGoValue(v) is { } go) return go is GoByteSliceMark ? ByteSliceOf(v) : go;
        if (seen.TryGetValue(v.U, out var copied)) return copied;
        if (isArray)
        {
            long n;
            if (Native.JS_GetLength(_ctx, v, &n) < 0) ThrowPending();
            var list = new List<object?>((int)Math.Min(n, 1 << 16));
            seen[v.U] = list;
            kept.Add(Dup(v));
            open.Add(new OpenValue { Source = v, List = list, Count = (uint)n });
            return list;
        }
        int kind;
        var inside = Native.sb_js_export(_ctx, v, &kind);
        if (inside.IsException) ThrowPending();
        switch (kind)
        {
            case 1: // a boxed number, boolean, symbol or BigInt
                try
                {
                    return ToNetOne(inside, open, seen, kept, flags);
                }
                finally
                {
                    Free(inside);
                }
            case 2: // a Set's values, a Map's pairs
            {
                kept.Add(inside);
                var isMap = Native.JS_IsMap(v) != 0;
                return OpenList(isMap ? new GoNamedSlice("[][2]interface {}", "array") : [], inside);
            }
            case 4: return OpenList([], v); // the arguments of a function
        }
        JSPropertyEnum* tab;
        uint len;
        if (Native.JS_GetOwnPropertyNames(_ctx, &tab, &len, v, Native.GpnStringMask | Native.GpnEnumOnly) < 0) ThrowPending();
        var map = new Dictionary<string, object?>((int)len);
        seen[v.U] = map;
        kept.Add(Dup(v));
        // a boxed string gives only what else is on it: its letters come first among its names
        open.Add(new OpenValue { Source = v, Map = map, Names = tab, Count = len, Index = kind == 3 ? Math.Min(len, (uint)Length(v)) : 0 });
        return map;

        List<object?> OpenList(List<object?> list, JSValue source)
        {
            long n;
            if (Native.JS_GetLength(_ctx, source, &n) < 0) ThrowPending();
            seen[v.U] = list;
            kept.Add(Dup(v));
            open.Add(new OpenValue { Source = source, List = list, Count = (uint)n });
            return list;
        }
    }

    // A typed array as goja exports it: a Go slice of its element type, which is a []byte for the two kinds of uint8.
    object TypedArrayToNet(JSValue v, int elements)
    {
        TryGetMemory(v, out var memory);
        switch (elements)
        {
            case 0 or 2: return memory.ToArray();
            case 1: return Slice(memory, "int8", (sbyte x) => (long)x);
            case 3: return Slice(memory, "int16", (short x) => (long)x);
            case 4: return Slice(memory, "uint16", (ushort x) => (long)x);
            case 5: return Slice(memory, "int32", (int x) => (long)x);
            case 6: return Slice(memory, "uint32", (uint x) => (long)x);
            case 7: return Slice(memory, "int64", (long x) => x);
            case 8: return Slice(memory, "uint64", (ulong x) => x);
            case 9: return Slice(memory, "float32", (Half x) => (float)x); // goja has no Float16Array
            case 10: return Slice(memory, "float32", (float x) => x);
            default: return Slice(memory, "float64", (double x) => x);
        }

        static GoNamedSlice Slice<T>(ReadOnlySpan<byte> memory, string type, Func<T, object> element) where T : unmanaged
        {
            var items = MemoryMarshal.Cast<byte, T>(memory);
            var list = new GoNamedSlice("[]" + type, type) { Capacity = items.Length };
            foreach (var x in items) list.Add(element(x));
            return list;
        }
    }

    // goja exports a symbol as its description
    string SymbolText(JSValue symbol)
    {
        var text = Get(symbol, "description");
        try
        {
            return text.IsString ? ToNetString(text) : "";
        }
        finally
        {
            Free(text);
        }
    }

    /// <summary>A BigInt (owned).</summary>
    public JSValue NewBigInt(BigInteger value)
    {
        if (value >= long.MinValue && value <= long.MaxValue) return Native.JS_NewBigInt64(_ctx, (long)value);
        var make = Get(_global, "BigInt");
        var text = NewString(value.ToString(CultureInfo.InvariantCulture));
        try
        {
            return Call(make, JSValue.Undefined, text);
        }
        finally
        {
            Free(text);
            Free(make);
        }
    }

    // QuickJS-ng writes unpaired surrogates as their 3-byte encodings (ED A0..BF xx); each becomes one U+FFFD.
    static string DecodeWtf8(byte* p, int len)
    {
        var bytes = new ReadOnlySpan<byte>(p, len);
        var at = IndexOfSurrogate(bytes);
        if (at < 0) return Encoding.UTF8.GetString(bytes);
        var sb = new StringBuilder(len);
        while (at >= 0)
        {
            sb.Append(Encoding.UTF8.GetString(bytes[..at])).Append('�');
            bytes = bytes[Math.Min(at + 3, bytes.Length)..];
            at = IndexOfSurrogate(bytes);
        }
        return sb.Append(Encoding.UTF8.GetString(bytes)).ToString();
    }

    static int IndexOfSurrogate(ReadOnlySpan<byte> s)
    {
        var offset = 0;
        while (true)
        {
            var k = s[offset..].IndexOf((byte)0xED);
            if (k < 0) return -1;
            k += offset;
            if (k + 1 < s.Length && s[k + 1] >= 0xA0) return k;
            offset = k + 1;
        }
    }

    // ---- Lifetime -----------------------------------------------------------------------------------------------

    public void Dispose()
    {
        if (_disposed) return;
        if (_depth > 0) throw new InvalidOperationException("A JavaScript VM can't be disposed while it runs.");
        _disposed = true;
        Native.JS_FreeValue(_ctx, _goErrorProto);
        if (_goValueAtom != 0) Native.JS_FreeAtom(_ctx, _goValueAtom);
        Native.JS_FreeValue(_ctx, _objectProto);
        Native.JS_FreeValue(_ctx, _global);
        Native.JS_FreeContext(_ctx);
        Native.JS_FreeRuntime(_rt);
        NativeMemory.Free(_state);
        _self.Free();
    }

    /// <summary>A string as NUL-terminated UTF-8 for QuickJS-ng, in the scratch buffer when it fits.</summary>
    ref struct Utf8Z
    {
        byte[]? _rented;
        public Span<byte> Bytes; // including the NUL
        public int Length;       // without the NUL

        public Utf8Z(string s, Span<byte> scratch)
        {
            var max = Encoding.UTF8.GetMaxByteCount(s.Length) + 1;
            var buffer = scratch;
            if (max > scratch.Length)
            {
                _rented = ArrayPool<byte>.Shared.Rent(max);
                buffer = _rented;
            }
            Length = Encoding.UTF8.GetBytes(s, buffer);
            buffer[Length] = 0;
            Bytes = buffer[..(Length + 1)];
        }

        public void Dispose()
        {
            if (_rented is null) return;
            ArrayPool<byte>.Shared.Return(_rented);
            _rented = null;
        }
    }
}
