using SmrutiBase.GoHttp;
using SmrutiBase.Jsvm.QuickJs;
using SmrutiBase.Jsvm.Runtime;

namespace SmrutiBase.Jsvm.Binds;

using static GoStructs;

/// <summary>An io.Writer a script gave a command (a blob.Writer, the response): writes go to it; <see cref="Original"/> is what the script set.</summary>
internal sealed class GoWriterStream(object original, Func<ReadOnlyMemory<byte>, int> write) : Stream
{
    public object Original { get; } = original;

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count)
    {
        var n = write(buffer.AsMemory(offset, count));
        if (n != count) throw new GoNetError("short write");
    }
}

/// <summary>syscall.WaitStatus on Windows: the exit code.</summary>
internal sealed class GoWaitStatusWindows(uint exitCode)
{
    public uint ExitCode { get; set; } = exitCode;
}

/// <summary>syscall.WaitStatus elsewhere: wait(2)'s status (the exit code in the second byte, a signal in the low 7 bits).</summary>
internal sealed class GoWaitStatusUnix(uint raw) : IGoNamedNumber
{
    public uint Raw { get; } = raw;
    long IGoNamedNumber.Number => Raw;
    string? IGoNamedNumber.Text => null;
    string IGoNamedNumber.GoType => "syscall.WaitStatus";
}

/// <summary>syscall.Signal.</summary>
internal sealed class GoSignalValue(int number) : IGoNamedNumber
{
    public int Number { get; } = number;
    long IGoNamedNumber.Number => Number;
    string IGoNamedNumber.Text => ExecBinds.SignalText(Number);
    string IGoNamedNumber.GoType => "syscall.Signal";
}

/// <summary>*syscall.Rusage on Windows: the process's times.</summary>
internal sealed class GoRusageWindows
{
    public GoFiletime CreationTime = new(), ExitTime = new(), KernelTime = new(), UserTime = new();
}

/// <summary>*syscall.Rusage elsewhere: the user and system times (the other counts are 0: .NET doesn't read them).</summary>
internal sealed class GoRusageUnix
{
    public GoTimeval Utime = new(), Stime = new();
}

/// <summary>syscall.Timeval.</summary>
internal sealed class GoTimeval
{
    public long Sec, Usec;
}

/// <summary>
/// <c>$os.cmd</c> and <c>$os.exec</c> (os/exec.Command) for JavaScript (B9 phase 2 step 4, part 6), on the port of
/// Go's os/exec (<see cref="GoCmd"/>): *exec.Cmd with its exported fields and methods, *os.Process, *os.ProcessState,
/// and the errors *exec.Error and *exec.ExitError, as goja shows them.
/// </summary>
internal static class ExecBinds
{
    static readonly bool s_windows = OperatingSystem.IsWindows();

    /// <summary>exec.Command(name, ...args): each call gives a function of its own, as goja wraps a Go func each time it's set.</summary>
    public static JSValue CommandFunction(JsVm vm) => vm.NewFunction("os/exec.Command", 2, (v, _, a) =>
    {
        var name = OsBinds.Str(v, a, 0);
        var args = new List<string>(Math.Max(0, a.Length - 1));
        for (var i = 1; i < a.Length; i++) args.Add(OsBinds.Str(v, a, i));
        return v.ToJs(GoExec.Command(name, args));
    });

    // ---- the types -------------------------------------------------------------------------------------------------

    static GoCmd C(object s) => (GoCmd)s;

    // *exec.Cmd
    static readonly GoType CmdType = new("exec.Cmd",
    [
        new("path", (vm, s) => vm.NewString(C(s).Path), (vm, s, v) => C(s).Path = FilesystemBinds.Str(vm, v)),
        new("args", (vm, s) => C(s).Args is { } list ? vm.ToJs(list) : JSValue.Null, (vm, s, v) => SetStrings(vm, v, l => C(s).Args = l)),
        new("env", (vm, s) => vm.ToJs(C(s).Env ?? []), (vm, s, v) => SetStrings(vm, v, l => C(s).Env = l)),
        new("dir", (vm, s) => vm.NewString(C(s).Dir), (vm, s, v) => C(s).Dir = FilesystemBinds.Str(vm, v)),
        new("stdin", (vm, s) => vm.ToJs(C(s).Stdin), (vm, s, v) =>
        {
            if (v.IsNullish) C(s).Stdin = null;
            else if (vm.GetHost(v) is Stream r && (r is GoFile || r.CanRead)) C(s).Stdin = r;
            else FilesystemBinds.Fail(vm, "could not convert " + SecurityBinds.GoString(vm, v) + " to io.Reader");
        }),
        new("stdout", (vm, s) => WriterValue(vm, C(s).Stdout), (vm, s, v) => SetWriter(vm, v, w => C(s).Stdout = w)),
        new("stderr", (vm, s) => WriterValue(vm, C(s).Stderr), (vm, s, v) => SetWriter(vm, v, w => C(s).Stderr = w)),
        new("extraFiles", (vm, s) => vm.ToJs(C(s).ExtraFiles), (vm, s, v) =>
        {
            if (v.IsNullish)
            {
                C(s).ExtraFiles = [];
                return;
            }
            if (!vm.IsArray(v))
            {
                FilesystemBinds.Fail(vm, "could not convert " + SecurityBinds.GoString(vm, v) + " to []*os.File");
                return;
            }
            var files = new List<GoFile?>();
            var n = vm.Length(v);
            for (uint i = 0; i < n; i++)
            {
                var item = vm.GetIndex(v, i);
                try
                {
                    if (item.IsNullish) files.Add(null);
                    else if (vm.GetHost(item) is GoFile f) files.Add(f);
                    else
                    {
                        FilesystemBinds.Fail(vm, "could not convert " + SecurityBinds.GoString(vm, item) + " to *os.File");
                        return;
                    }
                }
                finally
                {
                    vm.Free(item);
                }
            }
            C(s).ExtraFiles = files;
        }),
        new("sysProcAttr", (_, _) => JSValue.Null, (_, _, v) =>
        {
            if (!v.IsNullish) throw new NotSupportedYetException("exec.Cmd.sysProcAttr");
        }),
        new("process", (vm, s) => vm.ToJs(C(s).Process), (vm, _, v) =>
            FilesystemBinds.Fail(vm, "could not convert " + SecurityBinds.GoString(vm, v) + " to *os.Process")),
        new("processState", (vm, s) => vm.ToJs(C(s).ProcessState), (vm, _, v) =>
            FilesystemBinds.Fail(vm, "could not convert " + SecurityBinds.GoString(vm, v) + " to *os.ProcessState")),
        new("err", (vm, s) => vm.ToJs(C(s).Err), (vm, s, v) =>
        {
            if (v.IsNullish) C(s).Err = null;
            else if (vm.GetHost(v) is GoNetError e) C(s).Err = e;
            else FilesystemBinds.Fail(vm, "could not convert " + SecurityBinds.GoString(vm, v) + " to error");
        }),
        new("cancel", (vm, s) => C(s).Cancel is null ? JSValue.Null : vm.NewFunction("cancel", 0, (_, _, _) => throw new NotSupportedYetException("exec.Cmd.cancel")),
            (vm, s, v) =>
            {
                if (v.IsNullish) C(s).Cancel = null;
                else if (vm.IsFunction(v)) C(s).Cancel = JsFunctionMarker.Instance;
                else FilesystemBinds.Fail(vm, "could not convert " + SecurityBinds.GoString(vm, v) + " to func() error");
            }),
        new("waitDelay", (vm, s) => vm.ToJs(new GoDurationValue(C(s).WaitDelay)), (vm, s, v) => C(s).WaitDelay = SecurityBinds.GoInt64(vm, v)),
    ],
    [
        new("combinedOutput", 0, (vm, s, _) => vm.NewByteSlice(Output(() => Blocked(C(s).CombinedOutput)))),
        new("environ", 0, (vm, s, _) => vm.ToJs(C(s).Environ())),
        new("output", 0, (vm, s, _) => vm.NewByteSlice(Output(() => Blocked(C(s).Output)))),
        new("run", 0, (_, s, _) =>
        {
            using (BlockedThreads.Enter()) C(s).Run();
            return JSValue.Undefined;
        }),
        new("start", 0, (_, s, _) =>
        {
            C(s).Start();
            return JSValue.Undefined;
        }),
        new("stderrPipe", 0, (vm, s, _) => vm.ToJs(C(s).StderrPipe())),
        new("stdinPipe", 0, (vm, s, _) => vm.ToJs(C(s).StdinPipe())),
        new("stdoutPipe", 0, (vm, s, _) => vm.ToJs(C(s).StdoutPipe())),
        new("string", 0, (vm, s, _) => vm.NewString(C(s).String())),
        new("wait", 0, (_, s, _) =>
        {
            using (BlockedThreads.Enter()) C(s).Wait();
            return JSValue.Undefined;
        }),
    ]);

    static GoProcess P(object s) => (GoProcess)s;

    static T Blocked<T>(Func<T> wait)
    {
        using (BlockedThreads.Enter()) return wait();
    }

    // *os.Process
    static readonly GoType ProcessType = new("os.Process",
    [
        new("pid", (_, s) => JSValue.Number(P(s).Pid), (vm, s, v) => P(s).Pid = (int)SecurityBinds.GoInt64(vm, v)),
    ],
    [
        new("kill", 0, (_, s, _) =>
        {
            P(s).Kill();
            return JSValue.Undefined;
        }),
        new("release", 0, (_, s, _) =>
        {
            P(s).Release();
            return JSValue.Undefined;
        }),
        new("signal", 1, (vm, s, a) =>
        {
            var v = JsVm.Arg(a, 0);
            if (!v.IsNullish && vm.GetHost(v) is not GoSignalValue)
                throw SecurityBinds.Param(0, "could not convert " + SecurityBinds.GoString(vm, v) + " to os.Signal");
            if (vm.GetHost(v) is GoSignalValue { Number: 9 }) P(s).Kill();
            else P(s).SignalOther();
            return JSValue.Undefined;
        }),
        new("wait", 0, (vm, s, _) =>
        {
            using (BlockedThreads.Enter()) return vm.ToJs(P(s).Wait());
        }),
        new("withHandle", 1, (vm, s, a) =>
        {
            var fn = OsBinds.Callback(vm, a, 0, "func(uintptr)");
            P(s).WithHandle(h =>
            {
                if (fn.IsNullish) throw new GoPanicException(NilPanic);
                var arg = vm.ToJs(new GoUintptr((nuint)h));
                try
                {
                    vm.Free(vm.CallBack(fn, JSValue.Undefined, arg));
                }
                finally
                {
                    vm.Free(arg);
                }
            });
            return JSValue.Undefined;
        }),
    ]);

    // *os.ProcessState's methods (also promoted to *exec.ExitError)
    static GoMethod[] StateMethods(Func<object, GoProcessState> of) =>
    [
        new("exitCode", 0, (_, s, _) => JSValue.Number(of(s).ExitCode())),
        new("exited", 0, (_, s, _) => JSValue.Bool(of(s).Exited())),
        new("pid", 0, (_, s, _) => JSValue.Int32(of(s).Pid)),
        new("string", 0, (vm, s, _) => vm.NewString(of(s).String())),
        new("success", 0, (_, s, _) => JSValue.Bool(of(s).Success())),
        new("sys", 0, (vm, s, _) => vm.ToJs(WaitStatusOf(of(s)))),
        new("sysUsage", 0, (vm, s, _) => vm.ToJs(RusageOf(of(s)))),
        new("systemTime", 0, (vm, s, _) => vm.ToJs(new GoDurationValue(of(s).SystemTimeNs()))),
        new("userTime", 0, (vm, s, _) => vm.ToJs(new GoDurationValue(of(s).UserTimeNs()))),
    ];

    static readonly GoType ProcessStateType = new("os.ProcessState", [], StateMethods(s => (GoProcessState)s));

    // *exec.ExitError: the embedded *os.ProcessState and Stderr, then Error and the promoted methods
    static readonly GoType ExitErrorType = new("exec.ExitError",
    [
        new("processState", (vm, s) => vm.ToJs(((GoExitError)s).ProcessState), (vm, _, v) =>
            FilesystemBinds.Fail(vm, "could not convert " + SecurityBinds.GoString(vm, v) + " to *os.ProcessState")),
        new("stderr", (vm, s) => vm.NewByteSlice(((GoExitError)s).Stderr ?? []), (vm, s, v) =>
        {
            if (v.IsNullish) ((GoExitError)s).Stderr = null;
            else if (FilesystemBinds.FieldBytes(vm, v) is { } b) ((GoExitError)s).Stderr = b;
        }),
    ],
    [
        new("error", 0, (vm, s, _) => vm.NewString(((GoExitError)s).Message)),
        .. StateMethods(s => ((GoExitError)s).ProcessState),
    ]);

    // *exec.Error
    static readonly GoType ExecErrorType = new("exec.Error",
    [
        new("name", (vm, s) => vm.NewString(((GoExecError)s).Name), (vm, _, v) => FilesystemBinds.Fail(vm, "cannot change a field of exec.Error")),
        new("err", (vm, s) => vm.ToJs(((GoExecError)s).Err), (vm, _, v) => FilesystemBinds.Fail(vm, "cannot change a field of exec.Error")),
    ],
    [
        new("error", 0, (vm, s, _) => vm.NewString(((GoExecError)s).Message)),
        new("unwrap", 0, (_, s, _) => throw ((GoExecError)s).Err),
    ]);

    // syscall.WaitStatus's methods, by Go name
    static readonly GoType WaitStatusWindowsType = new("syscall.WaitStatus",
    [
        new("exitCode", (_, s) => JSValue.Number(((GoWaitStatusWindows)s).ExitCode), (vm, s, v) =>
            ((GoWaitStatusWindows)s).ExitCode = unchecked((uint)SecurityBinds.GoInt64(vm, v))),
    ],
    [
        new("continued", 0, (_, _, _) => JSValue.Bool(false)),
        new("coreDump", 0, (_, _, _) => JSValue.Bool(false)),
        new("exitStatus", 0, (_, s, _) => JSValue.Number(((GoWaitStatusWindows)s).ExitCode)),
        new("exited", 0, (_, _, _) => JSValue.Bool(true)),
        new("signal", 0, (vm, _, _) => vm.ToJs(new GoSignalValue(-1))),
        new("signaled", 0, (_, _, _) => JSValue.Bool(false)),
        new("stopSignal", 0, (vm, _, _) => vm.ToJs(new GoSignalValue(-1))),
        new("stopped", 0, (_, _, _) => JSValue.Bool(false)),
        new("trapCause", 0, (_, _, _) => JSValue.Int32(-1)),
    ]);

    static uint W(object s) => ((GoWaitStatusUnix)s).Raw;

    // Linux's and macOS's WaitStatus (syscall_linux.go, syscall_bsd.go)
    static bool UExited(uint w) => (w & 0x7F) == 0;
    static bool USignaled(uint w) => (w & 0x7F) != 0x7F && (w & 0x7F) != 0;
    static bool UStopped(uint w) => (w & 0xFF) == 0x7F && (OperatingSystem.IsMacOS() ? ((w >> 8) & 0xFF) != 0x13 : true);

    static readonly GoType WaitStatusUnixType = new("syscall.WaitStatus", [],
    [
        new("continued", 0, (_, s, _) => JSValue.Bool(OperatingSystem.IsMacOS() ? (W(s) & 0x7F) == 0x7F && ((W(s) >> 8) & 0xFF) == 0x13 : W(s) == 0xFFFF)),
        new("coreDump", 0, (_, s, _) => JSValue.Bool(USignaled(W(s)) && (W(s) & 0x80) != 0)),
        new("exitStatus", 0, (_, s, _) => JSValue.Int32(UExited(W(s)) ? (int)((W(s) >> 8) & 0xFF) : -1)),
        new("exited", 0, (_, s, _) => JSValue.Bool(UExited(W(s)))),
        new("signal", 0, (vm, s, _) => vm.ToJs(new GoSignalValue(USignaled(W(s)) ? (int)(W(s) & 0x7F) : -1))),
        new("signaled", 0, (_, s, _) => JSValue.Bool(USignaled(W(s)))),
        new("stopSignal", 0, (vm, s, _) => vm.ToJs(new GoSignalValue(UStopped(W(s)) ? (int)((W(s) >> 8) & 0xFF) : -1))),
        new("stopped", 0, (_, s, _) => JSValue.Bool(UStopped(W(s)))),
        new("trapCause", 0, (_, s, _) => JSValue.Int32(UStopped(W(s)) && ((W(s) >> 8) & 0xFF) == 5 ? (int)(W(s) >> 16) : -1)),
    ]);

    static readonly string[] WindowsSignalNames =
        ["", "hangup", "interrupt", "quit", "illegal instruction", "trace/breakpoint trap", "aborted", "bus error",
         "floating point exception", "killed", "user defined signal 1", "segmentation fault", "user defined signal 2",
         "broken pipe", "alarm clock", "terminated"];

    internal static string SignalText(int sig)
    {
        if (!s_windows) return Posix.SignalName(sig);
        return sig > 0 && sig < WindowsSignalNames.Length ? WindowsSignalNames[sig] : "signal " + sig.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    static readonly GoType SignalType = new("syscall.Signal", [],
    [
        new("signal", 0, (_, _, _) => JSValue.Undefined),
        new("string", 0, (vm, s, _) => vm.NewString(SignalText(((GoSignalValue)s).Number))),
    ]);

    static GoField FiletimeField(string name, Func<object, GoFiletime> of) =>
        new(name, (vm, s) => vm.ToJs(of(s)), (vm, _, v) => FilesystemBinds.Fail(vm, "could not convert " + SecurityBinds.GoString(vm, v) + " to syscall.Filetime"));

    static readonly GoType RusageWindowsType = new("syscall.Rusage",
    [
        FiletimeField("creationTime", s => ((GoRusageWindows)s).CreationTime),
        FiletimeField("exitTime", s => ((GoRusageWindows)s).ExitTime),
        FiletimeField("kernelTime", s => ((GoRusageWindows)s).KernelTime),
        FiletimeField("userTime", s => ((GoRusageWindows)s).UserTime),
    ], []);

    static GoField Zero(string name) => new(name, (_, _) => JSValue.Int32(0), (_, _, _) => { });

    static readonly GoType RusageUnixType = new("syscall.Rusage",
    [
        new("utime", (vm, s) => vm.ToJs(((GoRusageUnix)s).Utime), (_, _, _) => { }),
        new("stime", (vm, s) => vm.ToJs(((GoRusageUnix)s).Stime), (_, _, _) => { }),
        Zero("maxrss"), Zero("ixrss"), Zero("idrss"), Zero("isrss"), Zero("minflt"), Zero("majflt"), Zero("nswap"),
        Zero("inblock"), Zero("oublock"), Zero("msgsnd"), Zero("msgrcv"), Zero("nsignals"), Zero("nvcsw"), Zero("nivcsw"),
    ], []);

    static readonly GoType TimevalType = new("syscall.Timeval",
    [
        new("sec", (vm, s) => vm.ToJs(((GoTimeval)s).Sec), (vm, s, v) => ((GoTimeval)s).Sec = SecurityBinds.GoInt64(vm, v)),
        new("usec", (vm, s) => vm.ToJs(((GoTimeval)s).Usec), (vm, s, v) => ((GoTimeval)s).Usec = SecurityBinds.GoInt64(vm, v)),
    ],
    [
        new("nano", 0, (vm, s, _) => vm.ToJs(((GoTimeval)s).Sec * 1_000_000_000 + ((GoTimeval)s).Usec * 1000)),
        new("unix", 0, (vm, s, _) => vm.ToJs(new List<object?> { ((GoTimeval)s).Sec, ((GoTimeval)s).Usec * 1000 })),
    ]);

    static readonly JsClass<GoCmd> CmdClass = Struct<GoCmd>(CmdType).Stringer(c => c.String());
    static readonly JsClass<GoProcess> ProcessClass = Struct<GoProcess>(ProcessType);
    static readonly JsClass<GoProcessState> ProcessStateClass = Struct<GoProcessState>(ProcessStateType).Stringer(p => p.String());
    static readonly JsClass<GoExitError> ExitErrorClass = Struct<GoExitError>(ExitErrorType).Stringer(e => e.Message);
    static readonly JsClass<GoExecError> ExecErrorClass = Struct<GoExecError>(ExecErrorType).Stringer(e => e.Message);
    static readonly JsClass<GoWaitStatusWindows> WaitStatusWindowsClass = Struct<GoWaitStatusWindows>(WaitStatusWindowsType);
    static readonly JsClass<GoWaitStatusUnix> WaitStatusUnixClass = Number<GoWaitStatusUnix>(WaitStatusUnixType, w => w.Raw, null);
    static readonly JsClass<GoSignalValue> SignalClass = Number<GoSignalValue>(SignalType, x => x.Number, x => SignalText(x.Number));
    static readonly JsClass<GoRusageWindows> RusageWindowsClass = Struct<GoRusageWindows>(RusageWindowsType);
    static readonly JsClass<GoRusageUnix> RusageUnixClass = Struct<GoRusageUnix>(RusageUnixType);
    static readonly JsClass<GoTimeval> TimevalClass = Struct<GoTimeval>(TimevalType);

    /// <summary>Makes sure the classes above are registered.</summary>
    public static void Init()
    {
        GC.KeepAlive(CmdClass);
        GC.KeepAlive(ProcessClass);
        GC.KeepAlive(ProcessStateClass);
        GC.KeepAlive(ExitErrorClass);
        GC.KeepAlive(ExecErrorClass);
        GC.KeepAlive(WaitStatusWindowsClass);
        GC.KeepAlive(WaitStatusUnixClass);
        GC.KeepAlive(SignalClass);
        GC.KeepAlive(RusageWindowsClass);
        GC.KeepAlive(RusageUnixClass);
        GC.KeepAlive(TimevalClass);
    }

    // ---- helpers -----------------------------------------------------------------------------------------------------

    // Output and CombinedOutput: the output, or the error (goja drops the partial output with it)
    static byte[] Output(Func<byte[]> run)
    {
        try
        {
            return run();
        }
        catch (GoOutputException e)
        {
            throw e.Error;
        }
    }

    // a []string field: an array's items as strings (nullish items are ""); nullish is a nil slice
    static void SetStrings(JsVm vm, JSValue v, Action<List<string>?> set)
    {
        var list = CommandBinds.Strings(vm, v, out var error);
        if (error is null) set(list);
        else FilesystemBinds.Fail(vm, error);
    }

    static JSValue WriterValue(JsVm vm, Stream? s) => s is GoWriterStream w ? vm.ToJs(w.Original) : vm.ToJs(s);

    // an io.Writer field: an *os.File as it is, a blob.Writer or the response through a writer stream; anything else
    // can't be converted (a bytes.Reader isn't an io.Writer)
    static void SetWriter(JsVm vm, JSValue v, Action<Stream?> set)
    {
        if (v.IsNullish)
        {
            set(null);
            return;
        }
        var host = vm.GetHost(v);
        switch (host)
        {
            case GoFile f:
                set(f);
                return;
            case Blob.BlobWriter or HttpBinds.ResponseView:
                set(new GoWriterStream(host, FilesystemBinds.Writer(vm, [v], 0)));
                return;
        }
        FilesystemBinds.Fail(vm, "could not convert " + SecurityBinds.GoString(vm, v) + " to io.Writer");
    }

    // ProcessState.Sys(): syscall.WaitStatus
    static object WaitStatusOf(GoProcessState p) => s_windows
        ? new GoWaitStatusWindows(p.ExitCodeRaw)
        : new GoWaitStatusUnix(p.Signal != 0 ? (uint)p.Signal : (p.ExitCodeRaw & 0xFF) << 8);

    // ProcessState.SysUsage(): *syscall.Rusage
    static object RusageOf(GoProcessState p)
    {
        if (s_windows)
            return new GoRusageWindows
            {
                CreationTime = GoFiletime.From(p.CreationTime),
                ExitTime = GoFiletime.From(p.ExitTime),
                KernelTime = GoFiletime.From(p.KernelTime),
                UserTime = GoFiletime.From(p.UserTime),
            };
        var user = p.UserTimeNs();
        var sys = p.SystemTimeNs();
        return new GoRusageUnix
        {
            Utime = new GoTimeval { Sec = user / 1_000_000_000, Usec = user % 1_000_000_000 / 1000 },
            Stime = new GoTimeval { Sec = sys / 1_000_000_000, Usec = sys % 1_000_000_000 / 1000 },
        };
    }
}
