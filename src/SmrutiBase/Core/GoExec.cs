using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using SmrutiBase.GoHttp;
using SmrutiBase.Mail;

namespace SmrutiBase;

/// <summary>
/// Go's <c>os/exec</c> as PocketBase's <c>$os.cmd</c> hands it out (Go 1.27): <see cref="Command"/>, <c>LookPath</c>
/// with its Windows extension search, and <see cref="GoCmd"/>. On Windows a process starts as Go starts it: the
/// resolved path as the application name, Go's command line (<c>makeCmdLine</c>), Go's sorted environment block and only
/// the three standard handles inherited, through .NET's <c>WindowsProcessStartArguments</c> so .NET's own process
/// starts don't share the handles. Elsewhere it is <c>posix_spawn</c> with the arguments as given (argv[0] is the
/// command's first argument, as Go's execve has it), and .NET's own start where <c>posix_spawn</c> can't change folder
/// (glibc before 2.29), where argv[0] is the resolved path.
/// </summary>
internal static class GoExec
{
    static readonly bool s_windows = OperatingSystem.IsWindows();

    /// <summary>exec.ErrNotFound.</summary>
    public static GoNetError ErrNotFound() => new(s_windows ? "executable file not found in %PATH%" : "executable file not found in $PATH");

    /// <summary>exec.ErrDot.</summary>
    public static GoNetError ErrDot() => new("cannot run executable found relative to current directory");

    /// <summary>exec.Command.</summary>
    public static GoCmd Command(string name, IEnumerable<string> args)
    {
        var cmd = new GoCmd { Path = name, Args = [name, .. args] };
        if (GoFilepath.Base(name) == name)
        {
            try
            {
                cmd.Path = LookPath(name);
            }
            catch (GoLookPathException e)
            {
                if (e.Path != "") cmd.Path = e.Path;
                cmd.Err = e.Error;
            }
        }
        else if (s_windows && GoFilepath.IsAbs(name))
        {
            try
            {
                cmd.SetCachedLookExtensions(name, LookExtensions(name, ""));
            }
            catch (GoLookPathException e)
            {
                cmd.Err = e.Error;
            }
        }
        return cmd;
    }

    /// <summary>
    /// osutils.LaunchURL: <c>open</c> on macOS, <c>rundll32 url.dll,FileProtocolHandler</c> on Windows, <c>xdg-open</c>
    /// elsewhere, started with exec.Command(...).Start() and not waited for.
    /// </summary>
    public static void LaunchUrl(string url)
    {
        if (!Validators.IsUrl(url)) throw new GoNetError("must be a valid URL");
        var (name, args) = OperatingSystem.IsMacOS() ? ("open", new[] { url })
            : s_windows ? ("rundll32", new[] { "url.dll,FileProtocolHandler", url })
            : ("xdg-open", new[] { url });
        Command(name, args).Start();
    }

    /// <summary>exec.LookPath; a failure throws <see cref="GoLookPathException"/> (Go returns a path with ErrDot).</summary>
    public static string LookPath(string file)
    {
        if (file is "" or "." or "..") throw new GoLookPathException("", new GoExecError(file, ErrNotFound()));
        return s_windows ? LookPathExts(file, PathExt()) : LookPathUnix(file);
    }

    // ---- Windows ---------------------------------------------------------------------------------------------------

    static bool ChkStat(string file)
    {
        try
        {
            return !GoOs.StatInfo(file).IsDir();
        }
        catch (GoNetError)
        {
            return false;
        }
    }

    static bool HasExt(string file)
    {
        var i = file.LastIndexOf('.');
        return i >= 0 && file.LastIndexOfAny([':', '\\', '/']) < i;
    }

    // findExecutable: the path found, or the error (fs.ErrNotExist when the name has an extension, else ErrNotFound)
    static string? FindExecutable(string file, List<string> exts, out GoNetError? error)
    {
        error = null;
        if (exts.Count == 0)
        {
            try
            {
                if (GoOs.StatInfo(file).IsDir()) error = new GoNetError("permission denied");
            }
            catch (GoNetError e)
            {
                error = e;
            }
            return error is null ? file : null;
        }
        if (HasExt(file) && ChkStat(file)) return file;
        foreach (var e in exts)
            if (ChkStat(file + e)) return file + e;
        error = HasExt(file) ? new GoNotExistError("file does not exist") : ErrNotFound();
        return null;
    }

    static List<string> PathExt()
    {
        var x = Environment.GetEnvironmentVariable("PATHEXT") ?? "";
        if (x == "") return [".com", ".exe", ".bat", ".cmd"];
        var exts = new List<string>();
        foreach (var part in x.ToLowerInvariant().Split(';'))
        {
            if (part == "") continue;
            exts.Add(part[0] != '.' ? "." + part : part);
        }
        return exts;
    }

    static string LookPathExts(string file, List<string> exts)
    {
        if (file.AsSpan().IndexOfAny(":\\/") >= 0)
        {
            var f = FindExecutable(file, exts, out var err);
            if (f is not null) return f;
            throw new GoLookPathException("", new GoExecError(file, err!));
        }
        string? dotf = null;
        GoNetError? dotErr = null;
        if (Environment.GetEnvironmentVariable("NoDefaultCurrentDirectoryInExePath") is null)
        {
            var f = FindExecutable(GoFilepath.Join(".", file), exts, out _);
            if (f is not null)
            {
                dotf = f;
                dotErr = new GoExecError(file, ErrDot());
            }
        }
        var path = Environment.GetEnvironmentVariable("path") ?? "";
        foreach (var dir in GoFilepath.SplitList(path))
        {
            if (dir == "") continue;
            var f = FindExecutable(GoFilepath.Join(dir, file), exts, out _);
            if (f is null) continue;
            if (dotErr is not null && !SameFileWindows(dotf!, f)) throw new GoLookPathException(dotf!, dotErr);
            if (!GoFilepath.IsAbs(f))
            {
                if (dotErr is null)
                {
                    dotf = f;
                    dotErr = new GoExecError(file, ErrDot());
                }
                continue;
            }
            return f;
        }
        if (dotErr is not null) throw new GoLookPathException(dotf!, dotErr);
        throw new GoLookPathException("", new GoExecError(file, ErrNotFound()));
    }

    static unsafe bool SameFileWindows(string a, string b)
    {
        // os.Lstat of both, then os.SameFile: the same volume and file index
        const uint flags = 0x02000000 | 0x00200000; // FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT
        using var ha = GoWin.CreateFile(a, 0, 7, 0, 3, flags, 0);
        using var hb = GoWin.CreateFile(b, 0, 7, 0, 3, flags, 0);
        if (ha.IsInvalid || hb.IsInvalid) return false;
        GoWin.ByHandleFileInformation ia, ib;
        if (!GoWin.GetFileInformationByHandle(ha, &ia) || !GoWin.GetFileInformationByHandle(hb, &ib)) return false;
        return ia.VolumeSerialNumber == ib.VolumeSerialNumber && ia.FileIndexHigh == ib.FileIndexHigh && ia.FileIndexLow == ib.FileIndexLow;
    }

    /// <summary>lookExtensions (Windows): the path with the executable extension LookPath finds, relative to dir.</summary>
    public static string LookExtensions(string path, string dir)
    {
        if (GoFilepath.Base(path) == path) path = "." + GoFilepath.Separator + path;
        var exts = PathExt();
        var ext = GoFilepath.Ext(path);
        if (ext != "")
            foreach (var e in exts)
                if (GoStrings.EqualFold(ext, e)) return path;
        if (dir == "") return LookPath(path);
        if (GoFilepath.VolumeName(path) != "") return LookPath(path);
        if (path.Length > 1 && GoFilepath.IsSeparator(path[0])) return LookPath(path);
        var dirandpath = GoFilepath.Join(dir, path);
        var lp = LookPath(dirandpath);
        var suffix = lp.StartsWith(dirandpath, StringComparison.Ordinal) ? lp[dirandpath.Length..] : lp;
        return path + suffix;
    }

    // ---- Unix ------------------------------------------------------------------------------------------------------

    static string LookPathUnix(string file)
    {
        if (file.Contains('/'))
        {
            var err = FindExecutableUnix(file);
            if (err is null) return file;
            throw new GoLookPathException("", new GoExecError(file, err));
        }
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var d in GoFilepath.SplitList(path))
        {
            var dir = d == "" ? "." : d;
            var p = GoFilepath.Join(dir, file);
            if (FindExecutableUnix(p) is not null) continue;
            if (!GoFilepath.IsAbs(p)) throw new GoLookPathException(p, new GoExecError(file, ErrDot()));
            return p;
        }
        throw new GoLookPathException("", new GoExecError(file, ErrNotFound()));
    }

    static GoNetError? FindExecutableUnix(string file)
    {
        GoFileStat d;
        try
        {
            d = GoOs.StatInfo(file);
        }
        catch (GoNetError e)
        {
            return e;
        }
        var m = d.Mode();
        if (m.IsDir) return GoErrno.Of(21);
        var errno = Posix.Access(file);
        if (errno == 0) return null;
        if (errno != Posix.ENOSYS && errno != Posix.EPERM) return GoErrno.Of(errno);
        if ((m.Value & 0x49) != 0) return null;
        return new GoNetError("permission denied");
    }

    // ---- the command line and environment -------------------------------------------------------------------------

    /// <summary>syscall.makeCmdLine (Windows).</summary>
    public static string MakeCmdLine(IReadOnlyList<string> args)
    {
        var b = new StringBuilder();
        foreach (var v in args)
        {
            if (b.Length > 0) b.Append(' ');
            AppendEscapeArg(b, v);
        }
        return b.ToString();
    }

    /// <summary>syscall.appendEscapeArg: quotes only when there is a space or tab, escapes quotes and the backslashes before them.</summary>
    public static void AppendEscapeArg(StringBuilder b, string s)
    {
        if (s.Length == 0)
        {
            b.Append("\"\"");
            return;
        }
        bool needsBackslash = false, hasSpace = false;
        foreach (var c in s)
        {
            if (c is '"' or '\\') needsBackslash = true;
            else if (c is ' ' or '\t') hasSpace = true;
        }
        if (!needsBackslash && !hasSpace)
        {
            b.Append(s);
            return;
        }
        if (!needsBackslash)
        {
            b.Append('"').Append(s).Append('"');
            return;
        }
        if (hasSpace) b.Append('"');
        var slashes = 0;
        foreach (var c in s)
        {
            switch (c)
            {
                default:
                    slashes = 0;
                    break;
                case '\\':
                    slashes++;
                    break;
                case '"':
                    for (; slashes > 0; slashes--) b.Append('\\');
                    b.Append('\\');
                    break;
            }
            b.Append(c);
        }
        if (hasSpace)
        {
            for (; slashes > 0; slashes--) b.Append('\\');
            b.Append('"');
        }
    }

    /// <summary>dedupEnv: the last value of each key (ignoring case on Windows), entries with a NUL left out with an error.</summary>
    public static List<string> DedupEnv(IReadOnlyList<string> env, out GoNetError? error)
    {
        error = null;
        var outList = new List<string>(env.Count);
        var saw = new HashSet<string>(StringComparer.Ordinal);
        for (var n = env.Count; n > 0; n--)
        {
            var kv = env[n - 1];
            if (kv.Contains('\0'))
            {
                error = new GoNetError("exec: environment variable contains NUL");
                continue;
            }
            var i = kv.IndexOf('=');
            if (i == 0) i = kv.IndexOf('=', 1);
            if (i < 0)
            {
                if (kv != "") outList.Add(kv);
                continue;
            }
            var k = kv[..i];
            if (s_windows) k = GoLower(k);
            if (!saw.Add(k)) continue;
            outList.Add(kv);
        }
        outList.Reverse();
        return outList;
    }

    // strings.ToLower
    static string GoLower(string s)
    {
        var b = new StringBuilder(s.Length);
        foreach (var r in s.EnumerateRunes()) b.Append(Rune.ToLowerInvariant(r).ToString());
        return b.ToString();
    }

    /// <summary>addCriticalEnv (Windows): SYSTEMROOT is always passed on.</summary>
    public static List<string> AddCriticalEnv(List<string> env)
    {
        if (!s_windows) return env;
        foreach (var kv in env)
        {
            var i = kv.IndexOf('=');
            if (i < 0) continue;
            if (GoStrings.EqualFold(kv[..i], "SYSTEMROOT")) return env;
        }
        env.Add("SYSTEMROOT=" + (Environment.GetEnvironmentVariable("SYSTEMROOT") ?? ""));
        return env;
    }

    // syscall.createEnvBlock (Windows): sorted by the upper-cased key's bytes, each entry NUL-terminated, then a NUL
    internal static string CreateEnvBlock(List<string> envv)
    {
        if (envv.Count == 0) return "\0\0";
        static byte[]? Key(string kv)
        {
            var eq = kv.IndexOf('=');
            if (eq < 0) return null;
            var k = Encoding.UTF8.GetBytes(kv[..eq]);
            for (var i = 0; i < k.Length; i++)
                if (k[i] is >= (byte)'a' and <= (byte)'z') k[i] -= 'a' - 'A';
            return k;
        }
        static int Compare(byte[]? a, byte[]? b) => (a ?? []).AsSpan().SequenceCompareTo(b ?? []);
        var keys = envv.ConvertAll(Key);
        var sorted = true;
        for (var i = 1; i < keys.Count && sorted; i++) sorted = Compare(keys[i - 1], keys[i]) <= 0;
        IEnumerable<string> list = envv;
        if (!sorted) list = envv.Select((kv, i) => (kv, k: keys[i])).OrderBy(x => x.k, Comparer<byte[]?>.Create(Compare)).Select(x => x.kv).ToList();
        var b = new StringBuilder();
        foreach (var s in list) b.Append(s).Append('\0');
        return b.Append('\0').ToString();
    }

    /// <summary>os.DevNull.</summary>
    public static string DevNull => s_windows ? "NUL" : "/dev/null";
}

/// <summary>LookPath's failure: Go returns the error with a path (ErrDot) or with none.</summary>
internal sealed class GoLookPathException(string path, GoNetError error) : Exception(error.Message)
{
    public string Path { get; } = path;

    public GoNetError Error { get; } = error;
}

/// <summary>exec.Error: <c>exec: "name": err</c>, shown as <c>{"name","err"}</c>.</summary>
internal sealed class GoExecError(string name, GoNetError err)
    : GoNetError("exec: " + GoStr.FromText(GoMime.Quote(name)) + ": " + err.GoText, err)
{
    public string Name { get; } = name;

    public GoNetError Err { get; } = err;

    public override void WriteShape(StringBuilder sb)
    {
        sb.Append("{\"name\":");
        Quote(sb, GoStr.FromText(Name));
        sb.Append(",\"err\":");
        Err.WriteShape(sb);
        sb.Append('}');
    }
}

/// <summary>exec.ExitError: the ProcessState's text; <c>Stderr</c> is what <c>Output</c> kept of the standard error.</summary>
internal sealed class GoExitError(GoProcessState state) : GoNetError(state.String())
{
    public GoProcessState ProcessState { get; } = state;

    public byte[]? Stderr { get; set; }

    public override void WriteShape(StringBuilder sb)
    {
        sb.Append("{\"processState\":{},\"stderr\":[");
        if (Stderr is not null)
            for (var i = 0; i < Stderr.Length; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append(Stderr[i]);
            }
        sb.Append("]}");
    }
}

/// <summary>os.ProcessState: the exit status and, on Windows, the process times.</summary>
internal sealed class GoProcessState
{
    public int Pid { get; init; }

    /// <summary>Windows: GetExitCodeProcess's code. Elsewhere: the exit code, or -1 after a signal.</summary>
    public uint ExitCodeRaw { get; init; }

    /// <summary>The signal number that ended the process (Unix), or 0.</summary>
    public int Signal { get; init; }

    /// <summary>syscall.Rusage on Windows: the four FILETIMEs (100 ns units).</summary>
    public long CreationTime { get; init; }

    public long ExitTime { get; init; }

    public long KernelTime { get; init; }

    public long UserTime { get; init; }

    public bool Exited() => Signal == 0;

    /// <summary>Windows gives 32 bits without a sign: 4294967295 for a program that ended with -1.</summary>
    public long ExitCode() => OperatingSystem.IsWindows() ? ExitCodeRaw : Signal != 0 ? -1 : (int)ExitCodeRaw;

    public bool Success() => ExitCode() == 0;

    /// <summary>UserTime(): nanoseconds (Unix: 0, the times aren't kept).</summary>
    public long UserTimeNs() => UserTime * 100;

    public long SystemTimeNs() => KernelTime * 100;

    public string String()
    {
        if (Exited())
        {
            var code = ExitCode();
            if (OperatingSystem.IsWindows() && code >= 1 << 16) return "exit status 0x" + code.ToString("x", System.Globalization.CultureInfo.InvariantCulture);
            return "exit status " + code.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        return "signal: " + Posix.SignalName(Signal);
    }
}

/// <summary>os.Process: the pid and the process handle, released after Wait.</summary>
internal sealed class GoProcess
{
    const int StatusOk = 0, StatusDone = 1, StatusReleased = 2;

    readonly Process _process;
    int _status;

    internal GoProcess(Process process)
    {
        _process = process;
        Pid = process.Id;
    }

    /// <summary>The Pid field (-1 after Release outside Windows).</summary>
    public int Pid { get; set; }

    public static GoNetError ErrProcessDone() => new("os: process already finished");

    static GoNetError ErrProcessReleased() => new("os: process already released");

    /// <summary>Process.Wait.</summary>
    public unsafe GoProcessState Wait()
    {
        switch (Volatile.Read(ref _status))
        {
            // elsewhere what the system says of a program that was waited for already
            case StatusDone: throw OperatingSystem.IsWindows() ? ErrProcessDone() : new GoSyscallError("wait", GoOs.ErrnoText(10)); // ECHILD
            case StatusReleased: throw GoOs.EInval();
        }
        if (OperatingSystem.IsWindows())
        {
            var h = _process.SafeHandle.DangerousGetHandle();
            var s = GoExecWin.WaitForSingleObject(h, 0xFFFFFFFF);
            if (s == 0xFFFFFFFF) throw new GoSyscallError("WaitForSingleObject", GoOs.ErrnoText(Marshal.GetLastPInvokeError()));
            if (s != 0) throw new GoNetError("os: unexpected result from WaitForSingleObject");
            uint ec;
            if (!GoExecWin.GetExitCodeProcess(h, &ec)) throw new GoSyscallError("GetExitCodeProcess", GoOs.ErrnoText(Marshal.GetLastPInvokeError()));
            long c, e, k, u;
            if (!GoWin.GetProcessTimes(h, &c, &e, &k, &u)) throw new GoSyscallError("GetProcessTimes", GoOs.ErrnoText(Marshal.GetLastPInvokeError()));
            DoRelease(StatusReleased);
            return new GoProcessState { Pid = Pid, ExitCodeRaw = ec, CreationTime = c, ExitTime = e, KernelTime = k, UserTime = u };
        }
        var status = _process.WaitForExitStatus();
        DoRelease(StatusDone);
        return new GoProcessState { Pid = Pid, ExitCodeRaw = (uint)status.ExitCode, Signal = status.Signal is { } sig ? Posix.SignalNumber(sig) : 0 };
    }

    int DoRelease(int newStatus)
    {
        var old = Interlocked.CompareExchange(ref _status, newStatus, StatusOk);
        if (old == StatusOk) _process.Dispose();
        return old;
    }

    /// <summary>Process.Kill.</summary>
    public void Kill()
    {
        switch (Volatile.Read(ref _status))
        {
            case StatusDone: throw ErrProcessDone();
            case StatusReleased: throw OperatingSystem.IsWindows() ? GoOs.EInval() : ErrProcessReleased();
        }
        if (OperatingSystem.IsWindows())
        {
            if (!GoExecWin.TerminateProcess(_process.SafeHandle.DangerousGetHandle(), 1))
                throw new GoSyscallError("TerminateProcess", GoOs.ErrnoText(Marshal.GetLastPInvokeError()));
            return;
        }
        if (!_process.SafeHandle.Signal(PosixSignal.SIGKILL)) throw ErrProcessDone();
    }

    /// <summary>Process.Signal with a signal other than Kill, which a script can only give as null.</summary>
    public void SignalOther()
    {
        if (!OperatingSystem.IsWindows()) throw new GoNetError("os: unsupported signal type"); // asked before anything else
        switch (Volatile.Read(ref _status))
        {
            case StatusDone: throw ErrProcessDone();
            case StatusReleased: throw GoOs.EInval();
        }
        throw GoErrno.Of(GoOs.WinEWINDOWS);
    }

    /// <summary>Process.Release.</summary>
    public void Release()
    {
        if (!OperatingSystem.IsWindows()) Pid = -1;
        var old = DoRelease(StatusReleased);
        if (OperatingSystem.IsWindows() && old == StatusReleased) throw GoOs.EInval();
    }

    /// <summary>Process.WithHandle: the process handle on Windows; elsewhere Go's pidfd isn't kept.</summary>
    public void WithHandle(Action<nint> f)
    {
        if (!OperatingSystem.IsWindows()) throw new GoNetError("os: process handle unavailable");
        switch (Volatile.Read(ref _status))
        {
            case StatusDone: throw ErrProcessDone();
            case StatusReleased: throw ErrProcessReleased();
        }
        f(_process.SafeHandle.DangerousGetHandle());
    }

    /// <summary>os.StartProcess: the folder checked first ("chdir"), then the start; a failure is "fork/exec name: err".</summary>
    public static GoProcess Start(string name, IReadOnlyList<string> argv, string dir, IReadOnlyList<GoFile> files, List<string> env)
    {
        if (dir != "")
        {
            try
            {
                GoOs.StatInfo(dir);
            }
            catch (GoPathError pe)
            {
                throw new GoPathError("chdir", pe.PathText, pe.Err);
            }
        }
        try
        {
            return new GoProcess(OperatingSystem.IsWindows() ? GoExecWin.Start(name, argv, dir, files, env) : Posix.Start(name, argv, dir, files, env));
        }
        catch (GoNetError e) when (e is not GoPathError { Op: "fork/exec" })
        {
            throw new GoPathError("fork/exec", name, e);
        }
    }
}

/// <summary>exec.Cmd: the command, its streams and its state.</summary>
internal sealed class GoCmd
{
    int _startCalled;
    string? _cachedIn, _cachedOut;
    List<IDisposable> _childIOFiles = [];
    List<GoFile> _parentIOPipes = [];
    List<Func<GoNetError?>>? _goroutines;
    Task<GoNetError?>? _goroutineErr;

    public string Path { get; set; } = "";

    /// <summary>Args, argv[0] first (null is Go's nil slice).</summary>
    public List<string>? Args { get; set; }

    /// <summary>Env (null: the process's own environment).</summary>
    public List<string>? Env { get; set; }

    public string Dir { get; set; } = "";

    /// <summary>Stdin: a <see cref="GoFile"/> goes to the process as it is, any other reader through a pipe.</summary>
    public Stream? Stdin { get; set; }

    /// <summary>Stdout: a <see cref="GoFile"/> goes to the process as it is, any other writer through a pipe.</summary>
    public Stream? Stdout { get; set; }

    public Stream? Stderr { get; set; }

    public List<GoFile?> ExtraFiles { get; set; } = [];

    public GoProcess? Process { get; private set; }

    public GoProcessState? ProcessState { get; private set; }

    public GoNetError? Err { get; set; }

    /// <summary>Cancel: set by a script, refused by Start (Go needs a Context for it).</summary>
    public object? Cancel { get; set; }

    /// <summary>WaitDelay in nanoseconds.</summary>
    public long WaitDelay { get; set; }

    internal void SetCachedLookExtensions(string input, string output)
    {
        _cachedIn = input;
        _cachedOut = output;
    }

    /// <summary>Cmd.String.</summary>
    public string String()
    {
        if (Err is not null) return string.Join(' ', Args ?? []);
        var b = new StringBuilder(Path);
        var argv = Argv();
        for (var i = 1; i < argv.Count; i++) b.Append(' ').Append(argv[i]);
        return b.ToString();
    }

    List<string> Argv() => Args is { Count: > 0 } ? Args : [Path];

    /// <summary>Cmd.Run.</summary>
    public void Run()
    {
        Start();
        Wait();
    }

    GoFile ChildStdin()
    {
        if (Stdin is null)
        {
            var f = GoOs.OpenFile(GoExec.DevNull, GoOs.ORdonly, 0);
            _childIOFiles.Add(f);
            return f;
        }
        if (Stdin is GoFile file) return file;
        var (pr, pw) = Pipe();
        _childIOFiles.Add(pr);
        _parentIOPipes.Add(pw);
        var stdin = Stdin;
        (_goroutines ??= []).Add(() =>
        {
            var err = Copy(pw, stdin);
            if (SkipStdinCopyError(err)) err = null;
            try
            {
                pw.GoClose();
            }
            catch (GoNetError e)
            {
                err ??= e;
            }
            return err;
        });
        return pr;
    }

    static bool SkipStdinCopyError(GoNetError? err) => err is GoPathError { Op: "write", PathText: "|1", Err: GoErrno e }
        && (OperatingSystem.IsWindows() ? e.Code is 109 or 0xe8 : e.Code == 32);

    GoFile WriterDescriptor(Stream? w)
    {
        if (w is null)
        {
            var f = GoOs.OpenFile(GoExec.DevNull, GoOs.OWronly, 0);
            _childIOFiles.Add(f);
            return f;
        }
        if (w is GoFile file) return file;
        var (pr, pw) = Pipe();
        _childIOFiles.Add(pw);
        _parentIOPipes.Add(pr);
        (_goroutines ??= []).Add(() =>
        {
            var err = Copy(w, pr);
            try
            {
                pr.GoClose();
            }
            catch (GoNetError)
            {
            }
            return err;
        });
        return pw;
    }

    // io.Copy: 32 KB at a time; EOF ends it, any other error is returned
    static GoNetError? Copy(Stream dst, Stream src)
    {
        var buf = new byte[32 * 1024];
        try
        {
            while (true)
            {
                var nr = src is GoFile f ? f.ReadSome(buf) : src.Read(buf, 0, buf.Length);
                if (nr <= 0) return null;
                dst.Write(buf, 0, nr);
            }
        }
        catch (GoEofError)
        {
            return null;
        }
        catch (GoNetError e)
        {
            return e;
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or NotSupportedException)
        {
            return new GoNetError(GoStr.FromText(e.Message));
        }
    }

    /// <summary>os.Pipe: a read end "|0" and a write end "|1".</summary>
    internal static (GoFile Read, GoFile Write) Pipe()
    {
        SafeFileHandle.CreateAnonymousPipe(out var r, out var w);
        return (GoFile.FromHandle(r, "|0", write: false), GoFile.FromHandle(w, "|1", write: true));
    }

    /// <summary>Cmd.Start.</summary>
    public void Start()
    {
        if (Interlocked.Exchange(ref _startCalled, 1) != 0) throw new GoNetError("exec: already started");
        var started = false;
        try
        {
            if (Path == "" && Err is null) Err = new GoNetError("exec: no command");
            if (Err is not null) throw Err;
            var lp = Path;
            if (OperatingSystem.IsWindows())
            {
                if (Path == _cachedIn) lp = _cachedOut!;
                else
                {
                    try
                    {
                        lp = GoExec.LookExtensions(Path, Dir);
                    }
                    catch (GoLookPathException e)
                    {
                        throw e.Error;
                    }
                }
            }
            if (Cancel is not null) throw new GoNetError("exec: command with a non-nil Cancel was not created with CommandContext");
            var stdin = ChildStdin();
            var stdout = WriterDescriptor(Stdout);
            var stderr = Stderr is not null && ReferenceEquals(Stderr, Stdout) ? stdout : WriterDescriptor(Stderr);
            var files = new List<GoFile> { stdin, stdout, stderr };
            foreach (var f in ExtraFiles) if (f is not null) files.Add(f);
            // Go hands on a closed file as no file, and the program runs
            for (var i = 0; i < files.Count; i++)
            {
                if (!files[i].IsClosed) continue;
                files[i] = GoOs.OpenFile(GoExec.DevNull, i == 0 ? GoOs.ORdonly : GoOs.OWronly, 0);
                _childIOFiles.Add(files[i]);
            }
            var env = Environ(out var envErr);
            if (envErr is not null) throw envErr;
            Process = GoProcess.Start(lp, Argv(), Dir, files, env);
            started = true;
            if (_goroutines is { Count: > 0 } fns)
            {
                var tasks = fns.ConvertAll(fn => Task.Factory.StartNew(fn, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default));
                _goroutineErr = Task.Run(async () =>
                {
                    GoNetError? first = null;
                    var pending = new List<Task<GoNetError?>>(tasks);
                    while (pending.Count > 0)
                    {
                        var done = await Task.WhenAny(pending).ConfigureAwait(false);
                        pending.Remove(done);
                        first ??= done.Result;
                    }
                    return first;
                });
            }
            _goroutines = null;
        }
        finally
        {
            foreach (var f in _childIOFiles) Close(f);
            _childIOFiles = [];
            if (!started)
            {
                foreach (var f in _parentIOPipes) Close(f);
                _parentIOPipes = [];
                _goroutines = null;
            }
        }
    }

    static void Close(IDisposable f)
    {
        try
        {
            if (f is GoFile g) g.GoClose();
            else f.Dispose();
        }
        catch (GoNetError)
        {
        }
    }

    /// <summary>Cmd.Wait.</summary>
    public void Wait()
    {
        if (Process is null) throw new GoNetError("exec: not started");
        if (ProcessState is not null) throw new GoNetError("exec: Wait was already called");
        GoProcessState? state = null;
        GoNetError? err = null;
        try
        {
            state = Process.Wait();
            if (!state.Success()) err = new GoExitError(state);
        }
        catch (GoNetError e)
        {
            err = e;
        }
        ProcessState = state;
        var goroutineErr = AwaitGoroutines();
        err ??= goroutineErr;
        foreach (var f in _parentIOPipes) Close(f);
        _parentIOPipes = [];
        if (err is not null) throw err;
    }

    GoNetError? AwaitGoroutines()
    {
        var t = _goroutineErr;
        _goroutineErr = null;
        if (t is null) return null;
        if (WaitDelay <= 0 || t.IsCompleted) return t.GetAwaiter().GetResult();
        if (t.Wait(TimeSpan.FromTicks(Math.Max(1, WaitDelay / 100)))) return t.Result;
        foreach (var f in _parentIOPipes) Close(f);
        t.GetAwaiter().GetResult();
        return new GoNetError("exec: WaitDelay expired before I/O complete");
    }

    /// <summary>Cmd.Output: the standard output; an ExitError keeps up to 32 KB at each end of the standard error.</summary>
    public byte[] Output()
    {
        if (Stdout is not null) throw new GoNetError("exec: Stdout already set");
        var stdout = new GoBuffer();
        Stdout = stdout;
        var captureErr = Stderr is null;
        if (captureErr) Stderr = new GoPrefixSuffixSaver(32 << 10);
        try
        {
            Run();
        }
        catch (GoExitError ee) when (captureErr)
        {
            ee.Stderr = ((GoPrefixSuffixSaver)Stderr!).Bytes();
            throw new GoOutputException(stdout.ToArray(), ee);
        }
        catch (GoNetError e)
        {
            throw new GoOutputException(stdout.ToArray(), e);
        }
        return stdout.ToArray();
    }

    /// <summary>Cmd.CombinedOutput.</summary>
    public byte[] CombinedOutput()
    {
        if (Stdout is not null) throw new GoNetError("exec: Stdout already set");
        if (Stderr is not null) throw new GoNetError("exec: Stderr already set");
        var b = new GoBuffer();
        Stdout = b;
        Stderr = b;
        try
        {
            Run();
        }
        catch (GoNetError e)
        {
            throw new GoOutputException(b.ToArray(), e);
        }
        return b.ToArray();
    }

    /// <summary>Cmd.StdinPipe: the write end.</summary>
    public GoFile StdinPipe()
    {
        if (Stdin is not null) throw new GoNetError("exec: Stdin already set");
        if (Process is not null) throw new GoNetError("exec: StdinPipe after process started");
        var (pr, pw) = Pipe();
        Stdin = pr;
        _childIOFiles.Add(pr);
        _parentIOPipes.Add(pw);
        return pw;
    }

    /// <summary>Cmd.StdoutPipe: the read end.</summary>
    public GoFile StdoutPipe()
    {
        if (Stdout is not null) throw new GoNetError("exec: Stdout already set");
        if (Process is not null) throw new GoNetError("exec: StdoutPipe after process started");
        var (pr, pw) = Pipe();
        Stdout = pw;
        _childIOFiles.Add(pw);
        _parentIOPipes.Add(pr);
        return pr;
    }

    /// <summary>Cmd.StderrPipe: the read end.</summary>
    public GoFile StderrPipe()
    {
        if (Stderr is not null) throw new GoNetError("exec: Stderr already set");
        if (Process is not null) throw new GoNetError("exec: StderrPipe after process started");
        var (pr, pw) = Pipe();
        Stderr = pw;
        _childIOFiles.Add(pw);
        _parentIOPipes.Add(pr);
        return pr;
    }

    /// <summary>Cmd.Environ.</summary>
    public List<string> Environ() => Environ(out _);

    List<string> Environ(out GoNetError? error)
    {
        error = null;
        List<string> env;
        if (Env is null)
        {
            env = GoOs.Environ();
            if (Dir != "" && !OperatingSystem.IsWindows()) env.Add("PWD=" + System.IO.Path.GetFullPath(Dir));
        }
        else env = Env;
        var deduped = GoExec.DedupEnv(env, out var dedupErr);
        error ??= dedupErr;
        return GoExec.AddCriticalEnv(deduped);
    }
}

/// <summary>Output or CombinedOutput failed: Go returns what was read with the error.</summary>
internal sealed class GoOutputException(byte[] output, GoNetError error) : Exception(error.Message, error)
{
    public byte[] Output { get; } = output;

    public GoNetError Error { get; } = error;
}

/// <summary>bytes.Buffer as a writer (Output's standard output).</summary>
internal sealed class GoBuffer : Stream
{
    readonly MemoryStream _data = new();

    public byte[] ToArray()
    {
        lock (_data) return _data.ToArray();
    }

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => _data.Length;
    public override long Position { get => _data.Length; set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count)
    {
        lock (_data) _data.Write(buffer, offset, count);
    }
}

/// <summary>exec's prefixSuffixSaver: the first and last N bytes, with how many were left out between them.</summary>
internal sealed class GoPrefixSuffixSaver(int n) : Stream
{
    readonly List<byte> _prefix = [];
    byte[]? _suffix;
    int _suffixLen, _suffixOff;
    long _skipped;

    public override void Write(byte[] buffer, int offset, int count)
    {
        lock (_prefix)
        {
            var p = buffer.AsSpan(offset, count);
            var add = Math.Min(p.Length, n - _prefix.Count);
            if (add > 0)
            {
                _prefix.AddRange(p[..add]);
                p = p[add..];
            }
            var overage = p.Length - n;
            if (overage > 0)
            {
                p = p[overage..];
                _skipped += overage;
            }
            _suffix ??= p.Length > 0 || _suffix is not null ? new byte[n] : null;
            if (_suffix is null) return;
            var fill = Math.Min(p.Length, n - _suffixLen);
            if (fill > 0)
            {
                p[..fill].CopyTo(_suffix.AsSpan(_suffixLen));
                _suffixLen += fill;
                p = p[fill..];
            }
            while (p.Length > 0)
            {
                var c = Math.Min(p.Length, n - _suffixOff);
                p[..c].CopyTo(_suffix.AsSpan(_suffixOff));
                p = p[c..];
                _skipped += c;
                _suffixOff += c;
                if (_suffixOff == n) _suffixOff = 0;
            }
        }
    }

    public byte[] Bytes()
    {
        lock (_prefix)
        {
            if (_suffix is null) return [.. _prefix];
            var suffix = _suffix.AsSpan(0, _suffixLen);
            if (_skipped == 0) return [.. _prefix, .. suffix];
            var b = new List<byte>(_prefix.Count + _suffixLen + 50);
            b.AddRange(_prefix);
            b.AddRange(Encoding.ASCII.GetBytes("\n... omitting " + _skipped.ToString(System.Globalization.CultureInfo.InvariantCulture) + " bytes ...\n"));
            b.AddRange(suffix[_suffixOff..]);
            b.AddRange(suffix[.._suffixOff]);
            return [.. b];
        }
    }

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}

/// <summary>Starting a process on Windows as Go's syscall.StartProcess does.</summary>
internal static unsafe partial class GoExecWin
{
    [StructLayout(LayoutKind.Sequential)]
    struct StartupInfoEx
    {
        public int Cb;
        public nint Reserved, Desktop, Title;
        public int X, Y, XSize, YSize, XCountChars, YCountChars, FillAttribute, Flags;
        public short ShowWindow, CbReserved2;
        public nint Reserved2, StdInput, StdOutput, StdError, AttributeList;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct ProcessInformation
    {
        public nint Process, Thread;
        public int ProcessId, ThreadId;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateProcessW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreateProcess(char* appName, char* cmdLine, nint procAttr, nint threadAttr, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint flags, char* env, char* dir, StartupInfoEx* si, ProcessInformation* pi);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool InitializeProcThreadAttributeList(void* list, int count, int flags, nint* size);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool UpdateProcThreadAttribute(void* list, int flags, nint attribute, void* value, nint size, nint prev, nint returnSize);

    [LibraryImport("kernel32.dll")]
    private static partial void DeleteProcThreadAttributeList(void* list);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint handle);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    internal static partial uint WaitForSingleObject(nint handle, uint ms);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool GetExitCodeProcess(nint handle, uint* code);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool TerminateProcess(nint handle, uint code);

    static bool IsSlash(char c) => c is '\\' or '/';

    static string FullPathOrThrow(string name)
    {
        if (name.Contains('\0')) throw GoOs.EInval();
        return GoWin.FullPath(name, out var error) ?? throw GoErrno.Of(error);
    }

    static string NormalizeDir(string dir)
    {
        var ndir = FullPathOrThrow(dir);
        if (ndir.Length > 2 && IsSlash(ndir[0]) && IsSlash(ndir[1])) throw GoOs.EInval();
        return ndir;
    }

    // syscall.joinExeDirAndFName
    static string JoinExeDirAndFName(string dir, string p)
    {
        if (p.Length == 0) throw GoOs.EInval();
        if (p.Length > 2 && IsSlash(p[0]) && IsSlash(p[1])) return p;
        if (p.Length > 1 && p[1] == ':')
        {
            if (p.Length == 2) throw GoOs.EInval();
            if (IsSlash(p[2])) return p;
            var d = NormalizeDir(dir);
            return char.ToUpperInvariant(p[0]) == char.ToUpperInvariant(d[0]) && p[0] < 0x80 && d[0] < 0x80
                ? FullPathOrThrow(d + "\\" + p[2..])
                : FullPathOrThrow(p);
        }
        var nd = NormalizeDir(dir);
        return IsSlash(p[0]) ? FullPathOrThrow(nd[..2] + p) : FullPathOrThrow(nd + "\\" + p);
    }

    /// <summary>syscall.StartProcess: the process is made inside .NET's start, which holds its lock and readies the handles.</summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public static Process Start(string argv0, IReadOnlyList<string> argv, string dir, IReadOnlyList<GoFile> files, List<string> env)
    {
        if (argv0.Length == 0) throw GoErrno.Of(GoOs.WinEWINDOWS);
        if (files.Count > 3) throw GoErrno.Of(GoOs.WinEWINDOWS);
        if (files.Count < 3) throw GoOs.EInval();
        if (dir.Length != 0) argv0 = JoinExeDirAndFName(dir, argv0);
        if (argv0.Contains('\0')) throw GoOs.EInval();
        var cmdline = GoExec.MakeCmdLine(argv);
        if (cmdline.Contains('\0') || dir.Contains('\0')) throw GoOs.EInval();
        foreach (var kv in env)
            if (kv.Contains('\0')) throw GoOs.EInval();
        var envBlock = GoExec.CreateEnvBlock(env);
        var psi = new ProcessStartInfo(argv0)
        {
            StandardInputHandle = files[0].Handle,
            StandardOutputHandle = files[1].Handle,
            StandardErrorHandle = files[2].Handle,
            InheritedHandles = [],
        };
        int startError = 0;
        try
        {
            return WindowsProcessStartArguments.Start(psi, args =>
            {
                var handles = new List<nint>(3);
                foreach (var h in (ReadOnlySpan<nint>)[args.StandardInput, args.StandardOutput, args.StandardError])
                    if (h != 0 && !handles.Contains(h)) handles.Add(h);
                nint size = 0;
                InitializeProcThreadAttributeList(null, 1, 0, &size);
                var list = NativeMemory.Alloc((nuint)size);
                try
                {
                    if (!InitializeProcThreadAttributeList(list, 1, 0, &size)) throw Fail(ref startError);
                    try
                    {
                        var hs = handles.ToArray();
                        fixed (nint* hp = hs)
                        {
                            if (hs.Length > 0 && !UpdateProcThreadAttribute(list, 0, 0x20002, hp, hs.Length * sizeof(nint), 0, 0)) throw Fail(ref startError);
                            var si = new StartupInfoEx
                            {
                                Cb = sizeof(StartupInfoEx),
                                Flags = 0x100, // STARTF_USESTDHANDLES
                                StdInput = args.StandardInput,
                                StdOutput = args.StandardOutput,
                                StdError = args.StandardError,
                                AttributeList = (nint)list,
                            };
                            ProcessInformation pi;
                            var cmd = (cmdline + "\0").ToCharArray();
                            fixed (char* app = argv0)
                            fixed (char* cl = cmd)
                            fixed (char* eb = envBlock)
                            fixed (char* d = dir)
                            {
                                const uint flags = 0x400 | 0x80000; // CREATE_UNICODE_ENVIRONMENT | EXTENDED_STARTUPINFO_PRESENT
                                if (!CreateProcess(app, cmdline.Length != 0 ? cl : null, 0, 0, hs.Length > 0, flags, eb, dir.Length != 0 ? d : null, &si, &pi))
                                    throw Fail(ref startError);
                            }
                            CloseHandle(pi.Thread);
                            return pi.Process;
                        }
                    }
                    finally
                    {
                        DeleteProcThreadAttributeList(list);
                    }
                }
                finally
                {
                    NativeMemory.Free(list);
                }
            });
        }
        catch (Exception) when (startError != 0)
        {
            throw GoErrno.Of(startError);
        }
    }

    static Exception Fail(ref int startError)
    {
        startError = Marshal.GetLastPInvokeError();
        return new IOException("start failed");
    }
}

/// <summary>Starting a process on Linux and macOS with posix_spawn, and the libc calls LookPath needs.</summary>
internal static unsafe class Posix
{
    internal const int EPERM = 1;
    internal static readonly int ENOSYS = OperatingSystem.IsMacOS() ? 78 : 38;

    static readonly nint s_spawn = Export("posix_spawn");
    static readonly nint s_faInit = Export("posix_spawn_file_actions_init");
    static readonly nint s_faDestroy = Export("posix_spawn_file_actions_destroy");
    static readonly nint s_faDup2 = Export("posix_spawn_file_actions_adddup2");
    static readonly nint s_faChdir = Export("posix_spawn_file_actions_addchdir_np");
    static readonly nint s_attrInit = Export("posix_spawnattr_init");
    static readonly nint s_attrDestroy = Export("posix_spawnattr_destroy");
    static readonly nint s_attrFlags = Export("posix_spawnattr_setflags");
    static readonly nint s_attrMask = Export("posix_spawnattr_setsigmask");
    static readonly nint s_attrDef = Export("posix_spawnattr_setsigdefault");
    static readonly nint s_sigEmpty = Export("sigemptyset");
    static readonly nint s_sigFill = Export("sigfillset");
    static readonly nint s_sigDel = Export("sigdelset");
    static readonly nint s_access = Export("access");

    /// <summary>A function of the C library, 0 when there is none (and on Windows).</summary>
    internal static nint Export(string name)
    {
        if (OperatingSystem.IsWindows()) return 0;
        return NativeLibrary.TryGetExport(NativeLibrary.GetMainProgramHandle(), name, out var p) ? p : 0;
    }

    /// <summary>access(path, X_OK): 0 or the errno.</summary>
    public static int Access(string path)
    {
        if (s_access == 0) return ENOSYS;
        var bytes = Encoding.UTF8.GetBytes(path + "\0");
        fixed (byte* p = bytes)
        {
            var r = ((delegate* unmanaged<byte*, int, int>)s_access)(p, 1);
            return r == 0 ? 0 : Marshal.GetLastSystemError();
        }
    }

    static readonly string[] s_linuxSignals =
    [
        "", "hangup", "interrupt", "quit", "illegal instruction", "trace/breakpoint trap", "aborted", "bus error",
        "floating point exception", "killed", "user defined signal 1", "segmentation fault", "user defined signal 2",
        "broken pipe", "alarm clock", "terminated", "stack fault", "child exited", "continued", "stopped (signal)",
        "stopped", "stopped (tty input)", "stopped (tty output)", "urgent I/O condition", "CPU time limit exceeded",
        "file size limit exceeded", "virtual timer expired", "profiling timer expired", "window changed", "I/O possible",
        "power failure", "bad system call",
    ];

    static readonly string[] s_macSignals =
    [
        "", "hangup", "interrupt", "quit", "illegal instruction", "trace/BPT trap", "abort trap", "EMT trap",
        "floating point exception", "killed", "bus error", "segmentation fault", "bad system call", "broken pipe",
        "alarm clock", "terminated", "urgent I/O condition", "suspended (signal)", "suspended", "continued",
        "child exited", "stopped (tty input)", "stopped (tty output)", "I/O possible", "cputime limit exceeded",
        "filesize limit exceeded", "virtual timer expired", "profiling timer expired", "window size changes",
        "information request", "user defined signal 1", "user defined signal 2",
    ];

    /// <summary>syscall.Signal.String.</summary>
    public static string SignalName(int sig)
    {
        var table = OperatingSystem.IsMacOS() ? s_macSignals : s_linuxSignals;
        return sig > 0 && sig < table.Length ? table[sig] : "signal " + sig.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>The signal number of .NET's PosixSignal (its named values are negative).</summary>
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public static int SignalNumber(PosixSignal sig)
    {
        var mac = OperatingSystem.IsMacOS();
        return sig switch
        {
            PosixSignal.SIGHUP => 1,
            PosixSignal.SIGINT => 2,
            PosixSignal.SIGQUIT => 3,
            PosixSignal.SIGKILL => 9,
            PosixSignal.SIGTERM => 15,
            PosixSignal.SIGCHLD => mac ? 20 : 17,
            PosixSignal.SIGCONT => mac ? 19 : 18,
            PosixSignal.SIGWINCH => 28,
            PosixSignal.SIGTTIN => 21,
            PosixSignal.SIGTTOU => 22,
            PosixSignal.SIGTSTP => mac ? 18 : 20,
            _ => (int)sig > 0 ? (int)sig : 0,
        };
    }

    static byte* Utf8(string s, List<nint> owned)
    {
        var bytes = Encoding.UTF8.GetBytes(s);
        var p = (byte*)NativeMemory.Alloc((nuint)bytes.Length + 1);
        bytes.AsSpan().CopyTo(new Span<byte>(p, bytes.Length));
        p[bytes.Length] = 0;
        owned.Add((nint)p);
        return p;
    }

    static byte** Vector(IReadOnlyList<string> items, List<nint> owned)
    {
        var v = (byte**)NativeMemory.Alloc((nuint)(items.Count + 1), (nuint)sizeof(nint));
        owned.Add((nint)v);
        for (var i = 0; i < items.Count; i++) v[i] = Utf8(items[i], owned);
        v[items.Count] = null;
        return v;
    }

    /// <summary>Go's forkExec as posix_spawn: the descriptors on 0, 1, 2 (and 3+ for extra files), the folder, signals reset.</summary>
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public static Process Start(string argv0, IReadOnlyList<string> argv, string dir, IReadOnlyList<GoFile> files, List<string> env)
    {
        if (argv0.Contains('\0') || dir.Contains('\0')) throw GoErrno.Of(22);
        foreach (var a in argv) if (a.Contains('\0')) throw GoErrno.Of(22);
        var psi = new ProcessStartInfo(argv0)
        {
            StandardInputHandle = files[0].Handle,
            StandardOutputHandle = files[1].Handle,
            StandardErrorHandle = files[2].Handle,
            InheritedHandles = [],
        };
        var spawn = s_spawn != 0 && s_faInit != 0 && s_faDup2 != 0 && s_attrInit != 0 && s_attrFlags != 0 && s_attrMask != 0
            && s_attrDef != 0 && s_sigEmpty != 0 && s_sigFill != 0 && s_sigDel != 0 && (dir == "" || s_faChdir != 0);
        try
        {
            if (!spawn)
            {
                // .NET's own start: argv[0] is the resolved path; a relative path is made relative to dir first
                if (dir != "" && !argv0.StartsWith('/')) psi.FileName = System.IO.Path.Combine(System.IO.Path.GetFullPath(dir), argv0);
                for (var i = 1; i < argv.Count; i++) psi.ArgumentList.Add(argv[i]);
                if (dir != "") psi.WorkingDirectory = dir;
                psi.Environment.Clear();
                foreach (var kv in env)
                {
                    var eq = kv.IndexOf('=');
                    if (eq > 0) psi.Environment[kv[..eq]] = kv[(eq + 1)..];
                }
                return System.Diagnostics.Process.Start(psi)!;
            }
            // .NET looks for this program before it calls us, and from the wrong folder: posix_spawn below finds the right one
            psi.FileName = Environment.ProcessPath ?? argv0;
            var extra = new List<nint>();
            for (var i = 3; i < files.Count; i++) extra.Add(files[i].Handle!.DangerousGetHandle());
            var startError = 0;
            try
            {
                return UnixProcessStartArguments.Start(psi, args =>
                {
                    var owned = new List<nint>();
                    var fa = NativeMemory.AllocZeroed(1024);
                    var attr = NativeMemory.AllocZeroed(1024);
                    var mask = NativeMemory.AllocZeroed(256);
                    var def = NativeMemory.AllocZeroed(256);
                    try
                    {
                        ((delegate* unmanaged<void*, int>)s_faInit)(fa);
                        ((delegate* unmanaged<void*, int>)s_attrInit)(attr);
                        try
                        {
                            var fds = new[] { args.StandardInput, args.StandardOutput, args.StandardError };
                            for (var i = 0; i < 3; i++)
                                Check(((delegate* unmanaged<void*, int, int, int>)s_faDup2)(fa, (int)fds[i], i), ref startError);
                            for (var i = 0; i < extra.Count; i++)
                                Check(((delegate* unmanaged<void*, int, int, int>)s_faDup2)(fa, (int)extra[i], 3 + i), ref startError);
                            if (dir != "") Check(((delegate* unmanaged<void*, byte*, int>)s_faChdir)(fa, Utf8(dir, owned)), ref startError);
                            ((delegate* unmanaged<void*, int>)s_sigEmpty)(mask);
                            ((delegate* unmanaged<void*, int>)s_sigFill)(def);
                            ((delegate* unmanaged<void*, int, int>)s_sigDel)(def, 9);
                            ((delegate* unmanaged<void*, int, int>)s_sigDel)(def, OperatingSystem.IsMacOS() ? 17 : 19);
                            const short flags = 0x04 | 0x08; // POSIX_SPAWN_SETSIGDEF | POSIX_SPAWN_SETSIGMASK
                            Check(((delegate* unmanaged<void*, short, int>)s_attrFlags)(attr, flags), ref startError);
                            Check(((delegate* unmanaged<void*, void*, int>)s_attrMask)(attr, mask), ref startError);
                            Check(((delegate* unmanaged<void*, void*, int>)s_attrDef)(attr, def), ref startError);
                            int pid;
                            // macOS starts a program named relative to that folder, but says that there is no such file
                            var program = dir != "" && OperatingSystem.IsMacOS() && !argv0.StartsWith('/')
                                ? (dir.StartsWith('/') ? dir : GoOs.Getwd() + "/" + dir) + "/" + argv0 : argv0;
                            var path = Utf8(program, owned);
                            var av = Vector(argv, owned);
                            var ev = Vector(env, owned);
                            Check(((delegate* unmanaged<int*, byte*, void*, void*, byte**, byte**, int>)s_spawn)(&pid, path, fa, attr, av, ev), ref startError);
                            return pid;
                        }
                        finally
                        {
                            ((delegate* unmanaged<void*, int>)s_faDestroy)(fa);
                            ((delegate* unmanaged<void*, int>)s_attrDestroy)(attr);
                        }
                    }
                    finally
                    {
                        foreach (var p in owned) NativeMemory.Free((void*)p);
                        NativeMemory.Free(fa);
                        NativeMemory.Free(attr);
                        NativeMemory.Free(mask);
                        NativeMemory.Free(def);
                    }
                });
            }
            catch (Exception) when (startError != 0)
            {
                throw GoErrno.Of(startError);
            }
        }
        catch (System.ComponentModel.Win32Exception e)
        {
            throw GoErrno.Of(e.NativeErrorCode);
        }
    }

    static void Check(int result, ref int startError)
    {
        if (result == 0) return;
        startError = result;
        throw new IOException("posix_spawn failed");
    }
}
