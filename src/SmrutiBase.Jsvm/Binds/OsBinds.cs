using System.Text;
using SmrutiBase.GoHttp;
using SmrutiBase.Jsvm.QuickJs;
using SmrutiBase.Jsvm.Runtime;

namespace SmrutiBase.Jsvm.Binds;

using static GoStructs;

/// <summary>A uintptr as goja shows one (a file's handle or descriptor): an object with no members.</summary>
internal sealed class GoUintptr(nuint value)
{
    public nuint Value { get; } = value;
}

/// <summary>os.rawConn: a file's SyscallConn.</summary>
internal sealed class GoRawConn(GoFile file)
{
    public GoFile File { get; } = file;
}

/// <summary>
/// PocketBase's BindOS and BindFilepath for JavaScript (B9 phase 2 step 4, part 6): <c>$os</c> and <c>$filepath</c>
/// on the ports of Go's os and path/filepath packages (<see cref="GoOs"/>, <see cref="GoFile"/>, <see cref="GoRoot"/>,
/// <see cref="GoFilepath"/>), with the values they hand out as goja shows them: an os.FileInfo (on Windows the
/// fileStat's exported fields, its embedded mutex and their methods), fs.DirEntry, fs.FileMode, *os.File, *os.Root and
/// its fs.FS, os.DirFS, and the errors (*fs.PathError, *os.LinkError, syscall.Errno). <c>$os.cmd</c> is in
/// <see cref="ExecBinds"/>.
/// </summary>
internal static class OsBinds
{
    static readonly bool s_windows = OperatingSystem.IsWindows();

    // ---- the types -------------------------------------------------------------------------------------------------

    static GoFileStat Fs(object s) => (GoFileStat)s;

    // a uint32 field of a Go struct: goja's toUint32 of the value
    static uint U32(JsVm vm, JSValue v) => unchecked((uint)SecurityBinds.GoInt64(vm, v));

    // syscall.Filetime
    static readonly GoType FiletimeType = new("syscall.Filetime",
    [
        new("lowDateTime", (vm, s) => JSValue.Number(((GoFiletime)s).LowDateTime), (vm, s, v) => ((GoFiletime)s).LowDateTime = U32(vm, v)),
        new("highDateTime", (vm, s) => JSValue.Number(((GoFiletime)s).HighDateTime), (vm, s, v) => ((GoFiletime)s).HighDateTime = U32(vm, v)),
    ],
    [
        new("nanoseconds", 0, (vm, s, _) => vm.ToJs(((GoFiletime)s).Nanoseconds())),
    ]);

    // sync.Mutex
    static readonly GoType MutexType = new("sync.Mutex", [], MutexMethods(s => (GoMutex)s));

    static GoMethod[] MutexMethods(Func<object, GoMutex> of) =>
    [
        new("lock", 0, (_, s, _) =>
        {
            of(s).Lock();
            return JSValue.Undefined;
        }),
        new("tryLock", 0, (_, s, _) => JSValue.Bool(of(s).TryLock())),
        new("unlock", 0, (_, s, _) =>
        {
            of(s).Unlock();
            return JSValue.Undefined;
        }),
    ];

    // a Filetime field: the struct in place (a script's copy of it sees the change, as goja's field reference does)
    static GoField FiletimeField(string name, Func<object, GoFiletime> of) => new(name, (vm, s) => vm.ToJs(of(s)), (vm, s, v) =>
    {
        if (FiletimeOf(vm, v) is { } ft)
        {
            of(s).LowDateTime = ft.Low;
            of(s).HighDateTime = ft.High;
        }
        else FilesystemBinds.Fail(vm, "could not convert " + SecurityBinds.GoString(vm, v) + " to syscall.Filetime");
    });

    // a syscall.Filetime value: a Filetime, nullish (the zero value) or a plain object's fields
    static (uint Low, uint High)? FiletimeOf(JsVm vm, JSValue v)
    {
        if (v.IsNullish) return (0, 0);
        if (vm.GetHost(v) is GoFiletime ft) return (ft.LowDateTime, ft.HighDateTime);
        if (!v.IsObject || vm.GetHost(v) is not null || vm.IsFunction(v)) return null;
        if (JsConvert.Export(vm, v) is not Dictionary<string, object?> map) return null;
        return (unchecked((uint)GoCast.ToInt64(map.GetValueOrDefault("lowDateTime"))), unchecked((uint)GoCast.ToInt64(map.GetValueOrDefault("highDateTime"))));
    }

    // *os.fileStat on Windows: its exported fields, the embedded sync.Mutex, then the methods (the mutex's promoted)
    static readonly GoType WindowsStatType = new("os.fileStat",
    [
        new("fileAttributes", (vm, s) => JSValue.Number(Fs(s).FileAttributes), (vm, s, v) => Fs(s).FileAttributes = U32(vm, v)),
        FiletimeField("creationTime", s => Fs(s).CreationTime),
        FiletimeField("lastAccessTime", s => Fs(s).LastAccessTime),
        FiletimeField("lastWriteTime", s => Fs(s).LastWriteTime),
        new("fileSizeHigh", (vm, s) => JSValue.Number(Fs(s).FileSizeHigh), (vm, s, v) => Fs(s).FileSizeHigh = U32(vm, v)),
        new("fileSizeLow", (vm, s) => JSValue.Number(Fs(s).FileSizeLow), (vm, s, v) => Fs(s).FileSizeLow = U32(vm, v)),
        new("reparseTag", (vm, s) => JSValue.Number(Fs(s).ReparseTag), (vm, s, v) => Fs(s).ReparseTag = U32(vm, v)),
        new("mutex", (vm, s) => vm.ToJs(Fs(s).Mutex), (vm, s, v) =>
        {
            if (vm.GetHost(v) is GoMutex m) Fs(s).Mutex = m;
            else if (v.IsNullish) Fs(s).Mutex = new GoMutex();
            else FilesystemBinds.Fail(vm, "could not convert " + SecurityBinds.GoString(vm, v) + " to sync.Mutex");
        }),
    ],
    [
        new("isDir", 0, (_, s, _) => JSValue.Bool(Fs(s).IsDir())),
        MutexMethods(s => Fs(s).Mutex)[0],
        new("modTime", 0, (vm, s, _) => vm.ToJs(Fs(s).ModTime())),
        new("mode", 0, (vm, s, _) => vm.ToJs(Fs(s).Mode())),
        new("name", 0, (vm, s, _) => vm.NewString(Fs(s).Name)),
        new("size", 0, (vm, s, _) => vm.ToJs(Fs(s).Size())),
        new("sys", 0, (vm, s, _) => vm.ToJs(Fs(s).Sys())),
        MutexMethods(s => Fs(s).Mutex)[1],
        MutexMethods(s => Fs(s).Mutex)[2],
    ]);

    // *os.fileStat elsewhere: no exported fields. Sys() is the *syscall.Stat_t, which SmrutiBase doesn't read: null.
    static readonly GoType UnixStatType = new("os.fileStat", [],
    [
        new("isDir", 0, (_, s, _) => JSValue.Bool(Fs(s).IsDir())),
        new("modTime", 0, (vm, s, _) => vm.ToJs(Fs(s).ModTime())),
        new("mode", 0, (vm, s, _) => vm.ToJs(Fs(s).Mode())),
        new("name", 0, (vm, s, _) => vm.NewString(Fs(s).Name)),
        new("size", 0, (vm, s, _) => vm.ToJs(Fs(s).Size())),
        new("sys", 0, (_, _, _) => JSValue.Null),
    ]);

    static GoWin32FileAttributeData Wd(object s) => (GoWin32FileAttributeData)s;

    // *syscall.Win32FileAttributeData (a Windows FileInfo's Sys())
    static readonly GoType AttributeDataType = new("syscall.Win32FileAttributeData",
    [
        new("fileAttributes", (vm, s) => JSValue.Number(Wd(s).FileAttributes), (vm, s, v) => Wd(s).FileAttributes = U32(vm, v)),
        FiletimeField("creationTime", s => Wd(s).CreationTime),
        FiletimeField("lastAccessTime", s => Wd(s).LastAccessTime),
        FiletimeField("lastWriteTime", s => Wd(s).LastWriteTime),
        new("fileSizeHigh", (vm, s) => JSValue.Number(Wd(s).FileSizeHigh), (vm, s, v) => Wd(s).FileSizeHigh = U32(vm, v)),
        new("fileSizeLow", (vm, s) => JSValue.Number(Wd(s).FileSizeLow), (vm, s, v) => Wd(s).FileSizeLow = U32(vm, v)),
    ], []);

    // fs.FileMode
    static readonly GoType FileModeType = new("fs.FileMode", [],
    [
        new("isDir", 0, (_, s, _) => JSValue.Bool(((GoFileMode)s).IsDir)),
        new("isRegular", 0, (_, s, _) => JSValue.Bool(((GoFileMode)s).IsRegular)),
        new("perm", 0, (vm, s, _) => vm.ToJs(((GoFileMode)s).Perm)),
        new("string", 0, (vm, s, _) => vm.NewString(((GoFileMode)s).ToString())),
        new("type", 0, (vm, s, _) => vm.ToJs(((GoFileMode)s).Type)),
    ]);

    // fs.DirEntry (fs.dirInfo, or os.unixDirent): no exported fields
    static readonly GoType DirEntryType = new("fs.DirEntry", [],
    [
        new("info", 0, (vm, s, _) => vm.ToJs(((GoDirEntry)s).Stat)),
        new("isDir", 0, (_, s, _) => JSValue.Bool(((GoDirEntry)s).IsDir)),
        new("name", 0, (vm, s, _) => vm.NewString(((GoDirEntry)s).Name)),
        new("string", 0, (vm, s, _) => vm.NewString(((GoDirEntry)s).ToString())),
        new("type", 0, (vm, s, _) => vm.ToJs(((GoDirEntry)s).Type)),
    ]);

    static GoFile F(object s) => (GoFile)s;

    // *os.File
    static readonly GoType FileType = new("os.File", [],
    [
        new("chdir", 0, (_, s, _) =>
        {
            Chdir(F(s));
            return JSValue.Undefined;
        }),
        new("chmod", 1, (vm, s, a) =>
        {
            F(s).GoChmod(U32(vm, JsVm.Arg(a, 0)));
            return JSValue.Undefined;
        }),
        new("chown", 2, (vm, s, a) =>
        {
            Chown(F(s), (int)SecurityBinds.GoInt64(vm, JsVm.Arg(a, 0)), (int)SecurityBinds.GoInt64(vm, JsVm.Arg(a, 1)));
            return JSValue.Undefined;
        }),
        new("close", 0, (_, s, _) =>
        {
            F(s).GoClose();
            return JSValue.Undefined;
        }),
        new("fd", 0, (vm, s, _) => vm.ToJs(Fd(F(s)))),
        new("name", 0, (vm, s, _) => vm.NewString(F(s).Name)),
        new("read", 1, (vm, s, a) => JSValue.Number(F(s).GoRead(SecurityBinds.Bytes(vm, a, 0)))),
        new("readAt", 2, (vm, s, a) => JSValue.Number(F(s).GoReadAt(SecurityBinds.Bytes(vm, a, 0), SecurityBinds.GoInt64(vm, JsVm.Arg(a, 1))))),
        new("readDir", 1, (vm, s, a) => vm.ToJs(F(s).ReadDirEntries((int)SecurityBinds.GoInt64(vm, JsVm.Arg(a, 0))))),
        new("readFrom", 1, (vm, s, a) => vm.ToJs(ReadFrom(F(s), FilesystemBinds.Reader(vm, a, 0)))),
        new("readdir", 1, (vm, s, a) => vm.ToJs(F(s).ReadDirInfos((int)SecurityBinds.GoInt64(vm, JsVm.Arg(a, 0))))),
        new("readdirnames", 1, (vm, s, a) => vm.ToJs(F(s).ReadDirNames((int)SecurityBinds.GoInt64(vm, JsVm.Arg(a, 0))))),
        new("seek", 2, (vm, s, a) => vm.ToJs(F(s).GoSeek(SecurityBinds.GoInt64(vm, JsVm.Arg(a, 0)), SecurityBinds.GoInt64(vm, JsVm.Arg(a, 1))))),
        new("setDeadline", 1, (vm, s, a) => SetDeadline(vm, F(s), a)),
        new("setReadDeadline", 1, (vm, s, a) => SetDeadline(vm, F(s), a)),
        new("setWriteDeadline", 1, (vm, s, a) => SetDeadline(vm, F(s), a)),
        new("stat", 0, (vm, s, _) => vm.ToJs(F(s).GoStat())),
        new("sync", 0, (_, s, _) =>
        {
            F(s).GoSync();
            return JSValue.Undefined;
        }),
        new("syscallConn", 0, (vm, s, _) => vm.ToJs(new GoRawConn(F(s)))),
        new("truncate", 1, (vm, s, a) =>
        {
            F(s).GoTruncate(SecurityBinds.GoInt64(vm, JsVm.Arg(a, 0)));
            return JSValue.Undefined;
        }),
        new("write", 1, (vm, s, a) => JSValue.Number(F(s).GoWrite(SecurityBinds.Bytes(vm, a, 0)))),
        new("writeAt", 2, (vm, s, a) => JSValue.Number(F(s).GoWriteAt(SecurityBinds.Bytes(vm, a, 0), SecurityBinds.GoInt64(vm, JsVm.Arg(a, 1))))),
        new("writeString", 1, (vm, s, a) => JSValue.Number(F(s).GoWrite(Encoding.UTF8.GetBytes(JsConvert.String(vm, JsVm.Arg(a, 0)))))),
        new("writeTo", 1, (vm, s, a) => vm.ToJs(FilesystemBinds.CopyTo(F(s), FilesystemBinds.Writer(vm, a, 0)))),
    ]);

    // os.rawConn
    static readonly GoType RawConnType = new("os.rawConn", [],
    [
        new("control", 1, (vm, s, a) =>
        {
            var f = ((GoRawConn)s).File;
            if (f.IsClosed) throw new GoNetError("use of closed file");
            CallFd(vm, JsVm.Arg(a, 0), f, "func(uintptr)");
            return JSValue.Undefined;
        }),
        new("read", 1, (vm, s, a) =>
        {
            var f = ((GoRawConn)s).File;
            if (f.IsClosed) throw new GoNetError("use of closed file");
            if (CallFd(vm, JsVm.Arg(a, 0), f, "func(uintptr) bool")) return JSValue.Undefined;
            // a zero-byte WSARecv on a file (Windows); a file the poller doesn't support (elsewhere)
            throw s_windows ? GoErrno.Of(10038) : new GoNetError("waiting for unsupported file type");
        }),
        new("write", 1, (vm, s, a) =>
        {
            var f = ((GoRawConn)s).File;
            if (f.IsClosed) throw new GoNetError("use of closed file");
            if (CallFd(vm, JsVm.Arg(a, 0), f, "func(uintptr) bool")) return JSValue.Undefined;
            throw s_windows ? GoErrno.Of(GoOs.WinEWINDOWS) : new GoNetError("waiting for unsupported file type");
        }),
    ]);

    static readonly GoType UintptrType = new("uintptr", [], []);

    static GoRoot R(object s) => (GoRoot)s;

    // *os.Root
    static readonly GoType RootType = new("os.Root", [],
    [
        new("chmod", 2, (vm, s, a) =>
        {
            R(s).Chmod(Str(vm, a, 0), U32(vm, JsVm.Arg(a, 1)));
            return JSValue.Undefined;
        }),
        new("chown", 3, (vm, s, a) =>
        {
            R(s).Chown(Str(vm, a, 0), (int)SecurityBinds.GoInt64(vm, JsVm.Arg(a, 1)), (int)SecurityBinds.GoInt64(vm, JsVm.Arg(a, 2)), lchown: false);
            return JSValue.Undefined;
        }),
        new("chtimes", 3, (vm, s, a) =>
        {
            R(s).Chtimes(Str(vm, a, 0), TimeBinds.TimeArg(vm, a, 1), TimeBinds.TimeArg(vm, a, 2));
            return JSValue.Undefined;
        }),
        new("close", 0, (_, s, _) =>
        {
            R(s).Close();
            return JSValue.Undefined;
        }),
        new("create", 1, (vm, s, a) => vm.ToJs(R(s).Create(Str(vm, a, 0)))),
        new("fs", 0, (vm, s, _) => vm.ToJs(R(s).FS())),
        new("lchown", 3, (vm, s, a) =>
        {
            R(s).Chown(Str(vm, a, 0), (int)SecurityBinds.GoInt64(vm, JsVm.Arg(a, 1)), (int)SecurityBinds.GoInt64(vm, JsVm.Arg(a, 2)), lchown: true);
            return JSValue.Undefined;
        }),
        new("link", 2, (vm, s, a) =>
        {
            R(s).Link(Str(vm, a, 0), Str(vm, a, 1));
            return JSValue.Undefined;
        }),
        new("lstat", 1, (vm, s, a) => vm.ToJs(R(s).Lstat(Str(vm, a, 0)))),
        new("mkdir", 2, (vm, s, a) =>
        {
            R(s).Mkdir(Str(vm, a, 0), U32(vm, JsVm.Arg(a, 1)));
            return JSValue.Undefined;
        }),
        new("mkdirAll", 2, (vm, s, a) =>
        {
            R(s).MkdirAll(Str(vm, a, 0), U32(vm, JsVm.Arg(a, 1)));
            return JSValue.Undefined;
        }),
        new("name", 0, (vm, s, _) => vm.NewString(R(s).Name)),
        new("open", 1, (vm, s, a) => vm.ToJs(R(s).Open(Str(vm, a, 0)))),
        new("openFile", 3, (vm, s, a) => vm.ToJs(R(s).OpenFile(Str(vm, a, 0), (int)SecurityBinds.GoInt64(vm, JsVm.Arg(a, 1)), U32(vm, JsVm.Arg(a, 2))))),
        new("openRoot", 1, (vm, s, a) => vm.ToJs(R(s).OpenRoot(Str(vm, a, 0)))),
        new("readFile", 1, (vm, s, a) => vm.NewByteSlice(R(s).ReadFile(Str(vm, a, 0)))),
        new("readlink", 1, (vm, s, a) => vm.NewString(R(s).Readlink(Str(vm, a, 0)))),
        new("remove", 1, (vm, s, a) =>
        {
            R(s).Remove(Str(vm, a, 0));
            return JSValue.Undefined;
        }),
        new("removeAll", 1, (vm, s, a) =>
        {
            R(s).RemoveAll(Str(vm, a, 0));
            return JSValue.Undefined;
        }),
        new("rename", 2, (vm, s, a) =>
        {
            R(s).Rename(Str(vm, a, 0), Str(vm, a, 1));
            return JSValue.Undefined;
        }),
        new("stat", 1, (vm, s, a) => vm.ToJs(R(s).Stat(Str(vm, a, 0)))),
        new("symlink", 2, (vm, s, a) =>
        {
            R(s).Symlink(Str(vm, a, 0), Str(vm, a, 1));
            return JSValue.Undefined;
        }),
        new("writeFile", 3, (vm, s, a) =>
        {
            R(s).WriteFile(Str(vm, a, 0), SecurityBinds.Bytes(vm, a, 1), U32(vm, JsVm.Arg(a, 2)));
            return JSValue.Undefined;
        }),
    ]);

    // an fs.FS (*os.rootFS, os.DirFS): Open, ReadDir, ReadFile, ReadLink, Stat and Lstat, by Go name
    static GoMethod[] FsMethods(Func<object, IGoFS> of) =>
    [
        new("lstat", 1, (vm, s, a) => vm.ToJs(of(s).Lstat(Str(vm, a, 0)))),
        new("open", 1, (vm, s, a) => vm.ToJs(of(s).Open(Str(vm, a, 0)))),
        new("readDir", 1, (vm, s, a) => vm.ToJs(of(s).ReadDir(Str(vm, a, 0)))),
        new("readFile", 1, (vm, s, a) => vm.NewByteSlice(of(s).ReadFile(Str(vm, a, 0)))),
        new("readLink", 1, (vm, s, a) => vm.NewString(of(s).ReadLink(Str(vm, a, 0)))),
        new("stat", 1, (vm, s, a) => vm.ToJs(of(s).Stat(Str(vm, a, 0)))),
    ];

    static readonly GoType RootFsType = new("os.rootFS", [], FsMethods(s => (GoRootFS)s));

    static readonly GoType DirFsType = new("os.dirFS", [], FsMethods(s => (GoDirFS)s));

    // ---- the errors ------------------------------------------------------------------------------------------------

    static string Text(object e) => ((GoNetError)e).Message;

    // Errno.Timeout and Temporary: EAGAIN, EWOULDBLOCK and ETIMEDOUT (and EINTR, EMFILE, ENFILE)
    static bool ErrnoTimeout(GoErrno e)
    {
        if (s_windows) return e.Code >= GoOs.ApplicationError && Text(e) is "resource temporarily unavailable" or "connection timed out";
        return OperatingSystem.IsMacOS() ? e.Code is 35 or 60 : e.Code is 11 or 110;
    }

    static bool ErrnoTemporary(GoErrno e)
    {
        if (ErrnoTimeout(e)) return true;
        if (s_windows) return e.Code >= GoOs.ApplicationError && Text(e) is "interrupted system call" or "too many open files";
        return e.Code is 4 or 23 or 24;
    }

    // Timeout() of an error that has one (PathError's and SyscallError's look at what they wrap)
    static bool Timeout(GoNetError e) => e switch
    {
        GoErrno errno => ErrnoTimeout(errno),
        GoPathError p => Timeout(p.Err),
        _ => false,
    };

    // syscall.Errno: a number type whose methods are Error, Is, Temporary and Timeout; goja shows it as an object
    static readonly GoType ErrnoType = new("syscall.Errno", [],
    [
        new("error", 0, (vm, s, _) => vm.NewString(Text(s))),
        new("is", 1, (vm, _, a) =>
        {
            var v = JsVm.Arg(a, 0);
            if (!v.IsNullish && vm.GetHost(v) is not Exception)
                throw SecurityBinds.Param(0, "could not convert " + SecurityBinds.GoString(vm, v) + " to error");
            // the targets Errno.Is knows (fs.ErrNotExist and the others) aren't bound to scripts
            return JSValue.Bool(false);
        }),
        new("temporary", 0, (_, s, _) => JSValue.Bool(ErrnoTemporary((GoErrno)s))),
        new("timeout", 0, (_, s, _) => JSValue.Bool(ErrnoTimeout((GoErrno)s))),
    ]);

    // *fs.PathError
    static readonly GoType PathErrorType = new("fs.PathError",
    [
        new("op", (vm, s) => vm.NewString(((GoPathError)s).Op), ReadOnly),
        new("path", (vm, s) => vm.NewString(((GoPathError)s).PathText), ReadOnly),
        new("err", (vm, s) => vm.ToJs(((GoPathError)s).Err), ReadOnly),
    ],
    [
        new("error", 0, (vm, s, _) => vm.NewString(Text(s))),
        new("timeout", 0, (_, s, _) => JSValue.Bool(Timeout(((GoPathError)s).Err))),
        new("unwrap", 0, (_, s, _) => throw ((GoPathError)s).Err),
    ]);

    // *os.LinkError
    static readonly GoType LinkErrorType = new("os.LinkError",
    [
        new("op", (vm, s) => vm.NewString(((GoLinkError)s).Op), ReadOnly),
        new("old", (vm, s) => vm.NewString(((GoLinkError)s).Old), ReadOnly),
        new("new", (vm, s) => vm.NewString(((GoLinkError)s).New), ReadOnly),
        new("err", (vm, s) => vm.ToJs(((GoLinkError)s).Err), ReadOnly),
    ],
    [
        new("error", 0, (vm, s, _) => vm.NewString(Text(s))),
        new("unwrap", 0, (_, s, _) => throw ((GoLinkError)s).Err),
    ]);

    // An error's fields stay as Go made them (SmrutiBase's error values are read-only).
    static void ReadOnly(JsVm vm, object s, JSValue v) =>
        FilesystemBinds.Fail(vm, "cannot change a field of " + s.GetType().Name);

    // ---- the classes -----------------------------------------------------------------------------------------------

    static readonly JsClass<GoFileStat> UnixStatClass = Struct<GoFileStat>(UnixStatType, register: false);
    static readonly JsClass<GoFileStat> StatClass = WithVariant(Struct<GoFileStat>(WindowsStatType));
    static readonly JsClass<GoFiletime> FiletimeClass = Struct<GoFiletime>(FiletimeType);
    static readonly JsClass<GoMutex> MutexClass = Struct<GoMutex>(MutexType);
    static readonly JsClass<GoWin32FileAttributeData> AttributeDataClass = Struct<GoWin32FileAttributeData>(AttributeDataType);
    static readonly JsClass<GoFileMode> FileModeClass = Number<GoFileMode>(FileModeType, m => m.Value, m => m.ToString());
    static readonly JsClass<GoDirEntry> DirEntryClass = Struct<GoDirEntry>(DirEntryType).Stringer(d => d.ToString());
    internal static readonly JsClass<GoFile> FileClass = Struct<GoFile>(FileType);
    static readonly JsClass<GoRawConn> RawConnClass = Struct<GoRawConn>(RawConnType);
    static readonly JsClass<GoUintptr> UintptrClass = Struct<GoUintptr>(UintptrType);
    static readonly JsClass<GoRoot> RootClass = Struct<GoRoot>(RootType);
    static readonly JsClass<GoRootFS> RootFsClass = Struct<GoRootFS>(RootFsType);
    static readonly JsClass<GoDirFS> DirFsClass = String<GoDirFS>(DirFsType, d => d.Dir);
    static readonly JsClass<GoErrno> ErrnoClass = Struct<GoErrno>(ErrnoType).Stringer(e => e.Message);
    static readonly JsClass<GoPathError> PathErrorClass = Struct<GoPathError>(PathErrorType).Stringer(e => e.Message);
    static readonly JsClass<GoLinkError> LinkErrorClass = Struct<GoLinkError>(LinkErrorType).Stringer(e => e.Message);

    // a FileInfo outside Windows has the Unix fileStat's shape
    static JsClass<GoFileStat> WithVariant(JsClass<GoFileStat> c)
    {
        c.Variant = o => ((GoFileStat)o).Unix ? UnixStatClass : null;
        return c;
    }

    /// <summary>Makes sure the classes above are registered.</summary>
    public static void Init()
    {
        GC.KeepAlive(UnixStatClass);
        GC.KeepAlive(StatClass);
        GC.KeepAlive(FiletimeClass);
        GC.KeepAlive(MutexClass);
        GC.KeepAlive(AttributeDataClass);
        GC.KeepAlive(FileModeClass);
        GC.KeepAlive(DirEntryClass);
        GC.KeepAlive(FileClass);
        GC.KeepAlive(RawConnClass);
        GC.KeepAlive(UintptrClass);
        GC.KeepAlive(RootClass);
        GC.KeepAlive(RootFsClass);
        GC.KeepAlive(DirFsClass);
        GC.KeepAlive(ErrnoClass);
        GC.KeepAlive(PathErrorClass);
        GC.KeepAlive(LinkErrorClass);
    }

    // ---- the globals -------------------------------------------------------------------------------------------------

    /// <summary>PocketBase's BindOS (<c>$os</c>) and BindFilepath (<c>$filepath</c>), in their order.</summary>
    public static void Bind(JsRuntime rt)
    {
        var vm = rt.Vm;
        var os = vm.NewObject();
        try
        {
            vm.Set(os, "args", vm.ToJs(Environment.GetCommandLineArgs().ToList()));
            vm.Set(os, "exec", ExecBinds.CommandFunction(vm));
            vm.Set(os, "cmd", ExecBinds.CommandFunction(vm));
            vm.Set(os, "exit", vm.NewFunction("os.Exit", 1, (v, _, a) =>
            {
                Console.Out.Flush();
                Console.Error.Flush();
                Environment.Exit((int)SecurityBinds.GoInt64(v, JsVm.Arg(a, 0)));
                return JSValue.Undefined;
            }));
            vm.Set(os, "getenv", vm.NewFunction("os.Getenv", 1, (v, _, a) =>
                v.NewString(Environment.GetEnvironmentVariable(Str(v, a, 0)) ?? "")));
            vm.Set(os, "dirFS", vm.NewFunction("os.DirFS", 1, (v, _, a) => v.ToJs(new GoDirFS(Str(v, a, 0)))));
            vm.Set(os, "stat", vm.NewFunction("os.Stat", 1, (v, _, a) => v.ToJs(GoOs.StatInfo(Str(v, a, 0)))));
            vm.Set(os, "readFile", vm.NewFunction("os.ReadFile", 1, (v, _, a) => v.NewByteSlice(GoOs.ReadFile(Str(v, a, 0)))));
            vm.Set(os, "writeFile", vm.NewFunction("os.WriteFile", 3, (v, _, a) =>
            {
                var name = Str(v, a, 0);
                GoOs.WriteFile(name, SecurityBinds.Bytes(v, a, 1), U32(v, JsVm.Arg(a, 2)));
                return JSValue.Undefined;
            }));
            vm.Set(os, "readDir", vm.NewFunction("os.ReadDir", 1, (v, _, a) => v.ToJs(GoOs.ReadDir(Str(v, a, 0)))));
            vm.Set(os, "tempDir", vm.NewFunction("os.TempDir", 0, (v, _, _) => v.NewString(TempDir())));
            vm.Set(os, "truncate", vm.NewFunction("os.Truncate", 2, (v, _, a) =>
            {
                GoOs.Truncate(Str(v, a, 0), SecurityBinds.GoInt64(v, JsVm.Arg(a, 1)));
                return JSValue.Undefined;
            }));
            vm.Set(os, "getwd", vm.NewFunction("os.Getwd", 0, (v, _, _) => v.NewString(GoOs.Getwd())));
            vm.Set(os, "mkdir", vm.NewFunction("os.Mkdir", 2, (v, _, a) =>
            {
                GoOs.Mkdir(Str(v, a, 0), U32(v, JsVm.Arg(a, 1)));
                return JSValue.Undefined;
            }));
            vm.Set(os, "mkdirAll", vm.NewFunction("os.MkdirAll", 2, (v, _, a) =>
            {
                GoOs.MkdirAll(Str(v, a, 0), U32(v, JsVm.Arg(a, 1)));
                return JSValue.Undefined;
            }));
            vm.Set(os, "rename", vm.NewFunction("os.Rename", 2, (v, _, a) =>
            {
                GoOs.RenamePath(Str(v, a, 0), Str(v, a, 1));
                return JSValue.Undefined;
            }));
            vm.Set(os, "remove", vm.NewFunction("os.Remove", 1, (v, _, a) =>
            {
                GoOs.RemovePath(Str(v, a, 0));
                return JSValue.Undefined;
            }));
            vm.Set(os, "removeAll", vm.NewFunction("os.RemoveAll", 1, (v, _, a) =>
            {
                GoOs.RemoveAll(Str(v, a, 0));
                return JSValue.Undefined;
            }));
            vm.Set(os, "openRoot", vm.NewFunction("os.OpenRoot", 1, (v, _, a) => v.ToJs(GoRoot.OpenPath(Str(v, a, 0)))));
            vm.Set(os, "openInRoot", vm.NewFunction("os.OpenInRoot", 2, (v, _, a) => v.ToJs(GoRoot.OpenInRoot(Str(v, a, 0), Str(v, a, 1)))));
        }
        catch
        {
            vm.Free(os);
            throw;
        }
        rt.SetGlobal("$os", os);

        const string Fp = "path/filepath.";
        var fp = vm.NewObject();
        try
        {
            vm.Set(fp, "base", vm.NewFunction(Fp + "Base", 1, (v, _, a) => v.NewString(GoFilepath.Base(Str(v, a, 0)))));
            vm.Set(fp, "clean", vm.NewFunction(Fp + "Clean", 1, (v, _, a) => v.NewString(GoFilepath.Clean(Str(v, a, 0)))));
            vm.Set(fp, "dir", vm.NewFunction(Fp + "Dir", 1, (v, _, a) => v.NewString(GoFilepath.Dir(Str(v, a, 0)))));
            vm.Set(fp, "ext", vm.NewFunction(Fp + "Ext", 1, (v, _, a) => v.NewString(GoFilepath.Ext(Str(v, a, 0)))));
            vm.Set(fp, "fromSlash", vm.NewFunction(Fp + "FromSlash", 1, (v, _, a) => v.NewString(GoFilepath.FromSlash(Str(v, a, 0)))));
            vm.Set(fp, "glob", vm.NewFunction(Fp + "Glob", 1, (v, _, a) => GoFilepath.Glob(Str(v, a, 0)) is { } matches ? v.ToJs(matches) : JSValue.Null));
            vm.Set(fp, "isAbs", vm.NewFunction(Fp + "IsAbs", 1, (v, _, a) => JSValue.Bool(GoFilepath.IsAbs(Str(v, a, 0)))));
            vm.Set(fp, "join", vm.NewFunction(Fp + "Join", 1, (v, _, a) =>
            {
                var elements = new string[a.Length];
                for (var i = 0; i < a.Length; i++) elements[i] = Str(v, a, i);
                return v.NewString(GoFilepath.Join(elements));
            }));
            vm.Set(fp, "match", vm.NewFunction(Fp + "Match", 2, (v, _, a) => JSValue.Bool(GoFilepath.Match(Str(v, a, 0), Str(v, a, 1)))));
            vm.Set(fp, "rel", vm.NewFunction(Fp + "Rel", 2, (v, _, a) => v.NewString(GoFilepath.Rel(Str(v, a, 0), Str(v, a, 1)))));
            vm.Set(fp, "split", vm.NewFunction(Fp + "Split", 1, (v, _, a) =>
            {
                var (dir, file) = GoFilepath.Split(Str(v, a, 0));
                return v.ToJs(new List<object?> { dir, file });
            }));
            vm.Set(fp, "splitList", vm.NewFunction(Fp + "SplitList", 1, (v, _, a) => v.ToJs(GoFilepath.SplitList(Str(v, a, 0)))));
            vm.Set(fp, "toSlash", vm.NewFunction(Fp + "ToSlash", 1, (v, _, a) => v.NewString(GoFilepath.ToSlash(Str(v, a, 0)))));
            vm.Set(fp, "walk", vm.NewFunction(Fp + "Walk", 2, (v, _, a) =>
            {
                var root = Str(v, a, 0);
                var fn = Callback(v, a, 1, "filepath.WalkFunc");
                var err = GoFilepath.Walk(root, (path, info, e) => CallWalk(v, fn, path, info, e));
                return err is null ? JSValue.Undefined : throw err;
            }));
            vm.Set(fp, "walkDir", vm.NewFunction(Fp + "WalkDir", 2, (v, _, a) =>
            {
                var root = Str(v, a, 0);
                var fn = Callback(v, a, 1, "fs.WalkDirFunc");
                var err = GoFilepath.WalkDir(root, (path, d, e) => CallWalk(v, fn, path, d, e));
                return err is null ? JSValue.Undefined : throw err;
            }));
        }
        catch
        {
            vm.Free(fp);
            throw;
        }
        rt.SetGlobal("$filepath", fp);
    }

    // ---- helpers -----------------------------------------------------------------------------------------------------

    // a string parameter as goja converts one: nullish is "", anything else String(v)
    internal static string Str(JsVm vm, ReadOnlySpan<JSValue> a, int index)
    {
        var v = JsVm.Arg(a, index);
        return v.IsNullish ? "" : SecurityBinds.GoString(vm, v);
    }

    // Go's os.TempDir: $TMPDIR (or /tmp) on Unix; GetTempPath without its trailing separator on Windows.
    static string TempDir()
    {
        if (s_windows) return Path.TrimEndingDirectorySeparator(Path.GetTempPath());
        var dir = Environment.GetEnvironmentVariable("TMPDIR");
        return string.IsNullOrEmpty(dir) ? "/tmp" : dir;
    }

    // A Go func parameter: a function, or nullish (a nil func, which panics when called); anything else is a TypeError.
    internal static JSValue Callback(JsVm vm, ReadOnlySpan<JSValue> a, int index, string goType)
    {
        var v = JsVm.Arg(a, index);
        if (v.IsNullish || vm.IsFunction(v)) return v;
        throw SecurityBinds.Param(index, "could not convert " + SecurityBinds.GoString(vm, v) + " to " + goType);
    }

    // WalkFunc and WalkDirFunc: the script's function called with the global object as this; what it returns must be
    // nullish or a Go error, as goja converts the result to Go's error
    static Exception? CallWalk(JsVm vm, JSValue fn, string path, object? info, Exception? err)
    {
        if (fn.IsNullish) throw new GoPanicException(NilPanic);
        var p = vm.NewString(path);
        var i = info is null ? JSValue.Null : vm.ToJs(info);
        var e = err is null ? JSValue.Null : vm.ToJs(err);
        JSValue r;
        try
        {
            r = vm.Call(fn, vm.Global, p, i, e);
        }
        finally
        {
            vm.Free(p);
            vm.Free(i);
            vm.Free(e);
        }
        try
        {
            return ErrorResult(vm, r);
        }
        finally
        {
            vm.Free(r);
        }
    }

    /// <summary>A function's result as a Go error: nullish is nil, a Go error is itself, anything else can't be converted.</summary>
    internal static Exception? ErrorResult(JsVm vm, JSValue r)
    {
        if (r.IsNullish) return null;
        if (vm.GetHost(r) is Exception ex) return ex;
        throw new GoNetError(GoStr.FromText("could not convert " + SecurityBinds.GoString(vm, r) + " to error"));
    }

    // A func(uintptr) or func(uintptr) bool parameter called with the file's handle: what it returns, as a bool.
    static bool CallFd(JsVm vm, JSValue fn, GoFile f, string goType)
    {
        var v = Callback(vm, [fn], 0, goType);
        if (v.IsNullish) throw new GoPanicException(NilPanic);
        var fd = vm.ToJs(Fd(f));
        try
        {
            var r = vm.Call(v, JSValue.Undefined, fd);
            try
            {
                return vm.ToBoolean(r);
            }
            finally
            {
                vm.Free(r);
            }
        }
        finally
        {
            vm.Free(fd);
        }
    }

    /// <summary>File.Fd: the handle (Windows) or descriptor; an invalid one once closed.</summary>
    internal static GoUintptr Fd(GoFile f)
    {
        if (f.IsClosed || f.Handle is not { IsInvalid: false } h) return new GoUintptr(unchecked((nuint)(-1)));
        return new GoUintptr((nuint)h.DangerousGetHandle());
    }

    // File.Chdir: the process's working folder becomes the file's (a folder); Go's error otherwise
    static void Chdir(GoFile f)
    {
        if (f.IsClosed) throw new GoPathError("chdir", f.Name, GoOs.ErrClosed());
        var path = Path.GetFullPath(f.Name);
        if (!Directory.Exists(path)) throw new GoPathError("chdir", f.Name, GoErrno.Of(s_windows ? 267 : 20));
        Directory.SetCurrentDirectory(path);
    }

    // File.Chown: not supported by Windows; elsewhere refused unless both ids are -1 (no change)
    static void Chown(GoFile f, int uid, int gid)
    {
        if (f.IsClosed) throw new GoPathError("chown", f.Name, GoOs.ErrClosed());
        if (s_windows) throw new GoPathError("chown", f.Name, GoErrno.Of(GoOs.WinEWINDOWS));
        if (uid != -1 || gid != -1) throw new GoPathError("chown", f.Name, GoErrno.Of(1));
    }

    // File.ReadFrom: io.Copy from the reader into the file
    static long ReadFrom(GoFile f, Stream r)
    {
        var buf = new byte[32 * 1024];
        long total = 0;
        while (true)
        {
            var n = r.Read(buf, 0, buf.Length);
            if (n == 0) return total;
            total += f.GoWrite(buf.AsSpan(0, n));
        }
    }

    // SetDeadline and the read and write ones: a regular file (and on Windows a pipe) has no deadlines
    static JSValue SetDeadline(JsVm vm, GoFile f, ReadOnlySpan<JSValue> a)
    {
        TimeBinds.TimeArg(vm, a, 0);
        if (f.IsClosed) throw new GoNetError("use of closed file");
        if (!s_windows && f.Name is "|0" or "|1") return JSValue.Undefined;
        throw new GoNetError("file type does not support deadline");
    }
}
