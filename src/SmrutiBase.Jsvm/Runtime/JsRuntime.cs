using SmrutiBase.Jsvm.QuickJs;

namespace SmrutiBase.Jsvm.Runtime;

/// <summary>
/// A script compiled once per VM and run many times, as goja's <c>Program</c> (QuickJS-ng's bytecode belongs to one
/// runtime, so each VM compiles it the first time it runs it).
/// </summary>
internal sealed class JsProgram(string source, string fileName, bool strict)
{
    public string Source { get; } = source;
    public string FileName { get; } = fileName;
    public bool Strict { get; } = strict;
}

/// <summary>
/// One JavaScript VM with what SmrutiBase keeps for it (goja's <c>Runtime</c> with PocketBase's bindings): the
/// prototypes of the bound .NET classes, the compiled programs, and the <c>require</c> state.
/// </summary>
internal sealed class JsRuntime : IDisposable
{
    readonly Dictionary<JsClass, JSValue> _prototypes = [];
    readonly Dictionary<JsProgram, JSValue> _programs = new(ReferenceEqualityComparer.Instance);
    readonly Dictionary<string, object> _items = new(StringComparer.Ordinal);
    bool _disposed;

    static JsRuntime() => JsVm.SameHost = JsClass.SameValue;

    public JsRuntime(JsVmOptions? options = null)
    {
        Vm = new JsVm(options) { Tag = this };
        Vm.HostWrapper = Wrap;
    }

    public JsVm Vm { get; }

    /// <summary>
    /// Makes a function's source text into a call that runs in a free VM of the executors pool with the given arguments,
    /// for functions that run after this VM's call ended (cron jobs); null in a migrations VM, which has no executors.
    /// </summary>
    public Func<JsVm, string, Action<object?[]>>? Background { get; set; }

    /// <summary>Makes a function's source text into a hook handler that runs in a VM of the pool; null in a migrations VM.</summary>
    public Func<JsVm, string, Func<HookEvent, Task>>? Handler { get; set; }

    readonly List<JSValue> _kept = [];

    /// <summary>Whether .NET holds functions of this VM (<see cref="Keep"/>), so it must stay alive.</summary>
    public bool HasKept => _kept.Count > 0;

    /// <summary>Holds a value for .NET code that uses it later (a command's functions), until the VM ends or its call does (<see cref="EndCall"/>).</summary>
    public JSValue Keep(JSValue value)
    {
        var kept = Vm.Dup(value);
        _kept.Add(kept);
        return kept;
    }

    /// <summary>Which call of the pool this VM runs: a value kept in an earlier one is gone.</summary>
    public int Call { get; private set; }

    /// <summary>Whether any thread may call this VM's kept functions, one at a time: the hooks files' own VM, which no request uses.</summary>
    public bool Shared { get; set; }

    /// <summary>
    /// The end of a pooled VM's call: what .NET kept for it is let go, because the VM's next call may run on another
    /// thread, and a handler that sets a query's hook would otherwise leave one function in the VM each time.
    /// </summary>
    public void EndCall()
    {
        if (_kept.Count == 0) return;
        Call++;
        foreach (var k in _kept) Vm.Free(k);
        _kept.Clear();
    }

    /// <summary>The functions to run when the transaction this VM waits for ends; null outside one it started.</summary>
    public Binds.JsTxCalls? TxCalls { get; set; }

    public static JsRuntime Of(JsVm vm) => (JsRuntime)vm.Tag!;

    /// <summary>Per-VM data that modules keep (the require module's cache, for example).</summary>
    public T Item<T>(string key, Func<T> create) where T : class
    {
        if (_items.TryGetValue(key, out var v)) return (T)v;
        var created = create();
        _items[key] = created;
        return created;
    }

    bool Wrap(JsVm vm, object value, out JSValue result)
    {
        if (JsClass.Find(value is IGoPlace place ? place.Value.GetType() : value.GetType()) is not { } c)
        {
            result = default;
            return false;
        }
        if (c.Variant?.Invoke(value) is { } variant) c = variant;
        result = c.Slice is { } slice ? Binds.LiveViews.NewList(vm, value, slice, Prototype(c)) : c.Items is { } items ? NewList(c, value, items(value)) : NewHostObject(c, value, Prototype(c));
        if (c.Decorate is { } decorate) Decorated(result, value, decorate);
        return true;
    }

    JSValue NewHostObject(JsClass? c, object value, JSValue prototype) =>
        c is not null && Binds.GoKeys.Of(c).Length > 0 ? Vm.NewGoObject(value, prototype) : Vm.NewHostObject(value, prototype, c?.GoStruct == true);

    /// <summary><paramref name="value"/> as an object of <paramref name="c"/>, whatever the class of its type is.</summary>
    public JSValue View(object value, JsClass c) => NewHostObject(c, value, Prototype(c));

    void Decorated(JSValue obj, object value, Action<JsRuntime, JSValue, object> decorate)
    {
        try
        {
            decorate(this, obj, value);
        }
        catch
        {
            Vm.Free(obj);
            throw;
        }
    }

    // A list type's object: an array of the items with the class's prototype, standing for the .NET object.
    JSValue NewList(JsClass c, object value, System.Collections.IEnumerable items)
    {
        var arr = Vm.NewArray();
        try
        {
            FillArray(arr, items);
            var proto = Prototype(c);
            Vm.SetPrototype(arr, proto);
            Vm.SetGoValue(arr, value);
            return arr;
        }
        catch
        {
            Vm.Free(arr);
            throw;
        }
    }

    /// <summary>Puts <paramref name="items"/> in the array in place of what it held (after a list type's method changed the list).</summary>
    public void FillArray(JSValue arr, System.Collections.IEnumerable items)
    {
        Vm.Set(arr, "length", JSValue.Int32(0));
        uint i = 0;
        foreach (var item in items) Vm.SetIndex(arr, i++, Vm.ToJs(item));
    }

    JSValue _arrayProto;

    /// <summary>The prototype for <paramref name="c"/> in this VM (borrowed), built the first time.</summary>
    public JSValue Prototype(JsClass c)
    {
        if (_prototypes.TryGetValue(c, out var p)) return p;
        if (c is { GoStruct: true, Members.Count: 0, Parent: null, Items: null, BaseProto: null })
        {
            // a Go struct object with nothing on a prototype of its own: Object.prototype, as goja gives a wrapped Go value
            var objectProto = Vm.Dup(Vm.ObjectPrototype);
            _prototypes[c] = objectProto;
            return objectProto;
        }
        JSValue baseProto = default;
        if (c.Parent is null && c.Items is null && c.BaseProto is { } baseName)
        {
            var ctor = Vm.Get(Vm.Global, baseName);
            try
            {
                baseProto = Vm.Get(ctor, "prototype");
            }
            finally
            {
                Vm.Free(ctor);
            }
        }
        var parent = c.Parent is { } pc ? Prototype(pc) : c.Items is not null ? ArrayPrototype() : baseProto.IsObject ? baseProto : Vm.ObjectPrototype;
        JSValue proto;
        try
        {
            proto = Binds.GoKeys.Of(c) is { Length: > 0 } keys ? Vm.NewGoPrototype(parent, keys) : Vm.NewObject(parent);
        }
        finally
        {
            if (baseProto.IsObject) Vm.Free(baseProto);
        }
        try
        {
            DefineMembers(proto, c);
        }
        catch
        {
            Vm.Free(proto);
            throw;
        }
        _prototypes[c] = proto;
        return proto;
    }

    void DefineMembers(JSValue proto, JsClass c)
    {
        foreach (var m in c.Members)
        {
            // a Go field or method can't be deleted or replaced (tools/quickjs/engine.c tells members by it); what the
            // binding adds for JavaScript's own conversions isn't one
            var member = m.Name is not ("toJSON" or "toString" or "valueOf");
            if (m.Function is { } f) Vm.Define(proto, m.Name, Vm.NewFunction(m.FunctionName ?? m.Name, m.Length, f, method: member), enumerable: false, writable: !member, configurable: !member);
            else Vm.DefineAccessor(proto, m.Name, m.Getter, m.Setter, configurable: !member);
        }
    }

    JSValue ArrayPrototype()
    {
        if (_arrayProto.IsObject) return _arrayProto;
        var ctor = Vm.Get(Vm.Global, "Array");
        try
        {
            _arrayProto = Vm.Get(ctor, "prototype");
        }
        finally
        {
            Vm.Free(ctor);
        }
        return _arrayProto;
    }

    /// <summary>
    /// A new host object for <paramref name="target"/> whose prototype is <paramref name="prototype"/>, for the constructor
    /// of <paramref name="made"/>. A target of a more special class (<c>new Field({ type: "number" })</c>) has that class's
    /// members too.
    /// </summary>
    public JSValue NewInstance(object target, JSValue prototype, JsClass made)
    {
        var c = JsClass.Find(target.GetType());
        if (c?.Variant?.Invoke(target) is not { } variant) variant = null;
        c = variant ?? c;
        JSValue obj;
        if (c?.Slice is { } slice) obj = Binds.LiveViews.NewList(Vm, target, slice, prototype);
        else if (variant is null || variant == made) obj = NewHostObject(c, target, prototype);
        else
        {
            var proto = Vm.NewGoPrototype(prototype, Binds.GoKeys.Of(variant));
            try
            {
                DefineMembers(proto, variant);
                obj = NewHostObject(variant, target, proto);
            }
            finally
            {
                Vm.Free(proto);
            }
        }
        if (c?.Decorate is { } decorate) Decorated(obj, target, decorate);
        return obj;
    }

    /// <summary>Runs a program in the global scope and returns its completion value (owned).</summary>
    public JSValue Run(JsProgram program)
    {
        if (!_programs.TryGetValue(program, out var bytecode))
        {
            bytecode = Vm.Compile(program.Source, program.FileName, program.Strict);
            _programs[program] = bytecode;
        }
        return Vm.RunCompiled(bytecode);
    }

    /// <summary>Sets a global variable, as goja's <c>Runtime.Set</c>; takes <paramref name="value"/>.</summary>
    public void SetGlobal(string name, JSValue value) => Vm.Set(Vm.Global, name, value);

    /// <summary>Sets a global variable to a .NET value converted with <see cref="JsVm.ToJs(object?)"/>.</summary>
    public void SetGlobal(string name, object? value) => Vm.Set(Vm.Global, name, Vm.ToJs(value));

    /// <summary>A global function backed by a host function.</summary>
    public void SetFunction(string name, int length, JsHostFunction function) => Vm.Set(Vm.Global, name, Vm.NewFunction(name, length, function));

    /// <summary>A global variable's value (owned).</summary>
    public JSValue GetGlobal(string name) => Vm.Get(Vm.Global, name);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var k in _kept) Vm.Free(k);
        foreach (var p in _prototypes.Values) Vm.Free(p);
        Vm.Free(_arrayProto);
        foreach (var b in _programs.Values) Vm.Free(b);
        _prototypes.Clear();
        _programs.Clear();
        foreach (var item in _items.Values) (item as IDisposable)?.Dispose();
        Vm.Dispose();
    }
}

/// <summary>
/// PocketBase's <c>vmsPool</c>: VMs made in advance by the factory, each used by one call at a time. When all are
/// busy, a call gets a one-off VM of its own, as in PocketBase (which leaves it to the garbage collector; here it is
/// disposed when the call ends). A VM that was interrupted is replaced (<see cref="JsVm.ShouldDiscard"/>).
/// </summary>
internal sealed class VmPool : IDisposable
{
    sealed class Item(JsRuntime runtime)
    {
        public JsRuntime Runtime = runtime;
        public bool Busy;
    }

    readonly Lock _lock = new();
    readonly Item[] _items;

    public VmPool(int size, Func<JsRuntime> factory)
    {
        Factory = factory;
        _items = new Item[Math.Max(size, 0)];
        for (var i = 0; i < _items.Length; i++) _items[i] = new Item(factory());
    }

    /// <summary>Makes the VMs for calls that find every pooled VM busy (cronBinds wraps it, as PocketBase does).</summary>
    public Func<JsRuntime> Factory { get; set; }

    /// <summary>The pooled VMs, for setting globals on all of them (PocketBase's cronBinds).</summary>
    public IEnumerable<JsRuntime> Pooled => _items.Select(i => i.Runtime);

    public int Size => _items.Length;

    /// <summary>
    /// Runs <paramref name="call"/> in a free VM. A handler's e.next() runs the next handler inside it, and the enrich
    /// hooks run all records of a list inside each other, as in PocketBase: a thousand records with a handler each are a
    /// thousand calls deep. Go's stacks grow; here a thread that has little left hands the rest to a new one.
    /// </summary>
    public T Run<T>(Func<JsRuntime, T> call) => JsVm.StackRoom() < DeepStack.MinimumRoom ? DeepStack.Run(() => RunHere(call)) : RunHere(call);

    T RunHere<T>(Func<JsRuntime, T> call)
    {
        Item? free = null;
        lock (_lock)
        {
            foreach (var item in _items)
            {
                if (item.Busy) continue;
                item.Busy = true;
                free = item;
                break;
            }
        }
        if (free is null)
        {
            var extra = TakeSpare() ?? Factory();
            try
            {
                return call(extra);
            }
            finally
            {
                extra.EndCall();
                if (extra.Vm.ShouldDiscard || !KeepSpare(extra)) extra.Dispose();
            }
        }
        try
        {
            return call(free.Runtime);
        }
        finally
        {
            free.Runtime.EndCall();
            if (free.Runtime.Vm.ShouldDiscard)
            {
                free.Runtime.Dispose();
                free.Runtime = Factory();
            }
            lock (_lock) free.Busy = false;
        }
    }

    // ---- VMs made while every pooled one was busy, kept for a while: making one takes about a millisecond, and a list of
    // 30 records with an enrich hook needs 30 at a time. PocketBase makes and drops them for each call.

    const int MaxSpares = 50;
    static readonly TimeSpan SpareTime = TimeSpan.FromSeconds(20);

    readonly Stack<(JsRuntime Runtime, long Since)> _spares = new();
    Timer? _spareTimer;
    bool _disposed;

    JsRuntime? TakeSpare()
    {
        lock (_lock) return _spares.TryPop(out var spare) ? spare.Runtime : null;
    }

    bool KeepSpare(JsRuntime runtime)
    {
        lock (_lock)
        {
            if (_disposed || _spares.Count >= MaxSpares) return false;
            _spares.Push((runtime, Environment.TickCount64));
            _spareTimer ??= new Timer(static pool => ((VmPool)pool!).DropSpares(), this, SpareTime, SpareTime);
            return true;
        }
    }

    // the spares that nobody needed for a while; the last ones used are on top
    void DropSpares()
    {
        List<JsRuntime> old = [];
        lock (_lock)
        {
            var before = Environment.TickCount64 - (long)SpareTime.TotalMilliseconds;
            var kept = _spares.Where(s => s.Since > before).Reverse().ToList();
            old.AddRange(_spares.Where(s => s.Since <= before).Select(s => s.Runtime));
            _spares.Clear();
            foreach (var s in kept) _spares.Push(s);
            if (_spares.Count == 0)
            {
                _spareTimer?.Dispose();
                _spareTimer = null;
            }
        }
        foreach (var runtime in old) runtime.Dispose();
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            _spareTimer?.Dispose();
            foreach (var item in _items)
                if (!item.Busy) item.Runtime.Dispose();
            while (_spares.TryPop(out var spare)) spare.Runtime.Dispose();
        }
    }
}

/// <summary>More stack for calls that are nested deeper than one thread's stack reaches.</summary>
internal static class DeepStack
{
    /// <summary>With less than this left, a handler goes to a new thread: room for its own recursion and .NET's calls.</summary>
    public const long MinimumRoom = 768 * 1024;
    private const int StackSize = 16 * 1024 * 1024;

    // Each level's stack is memory only as it is used. The limit ends a hook that calls itself for ever.
    private const int MaxThreads = 8;

    [ThreadStatic] private static int t_depth;

    /// <summary>Runs <paramref name="call"/> on a new thread with the caller's context (its transaction, its culture) and waits for it.</summary>
    public static T Run<T>(Func<T> call)
    {
        var depth = t_depth + 1;
        if (depth > MaxThreads) return call(); // the VM refuses it with its error about the stack
        T result = default!;
        System.Runtime.ExceptionServices.ExceptionDispatchInfo? error = null;
        var thread = new Thread(() =>
        {
            t_depth = depth;
            try { result = call(); }
            catch (Exception ex) { error = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex); }
        }, StackSize) { IsBackground = true, Name = "hooks " + depth.ToString(System.Globalization.CultureInfo.InvariantCulture) };
        thread.Start();
        thread.Join();
        error?.Throw();
        return result;
    }
}
