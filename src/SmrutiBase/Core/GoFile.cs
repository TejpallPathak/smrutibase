using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using SmrutiBase.GoHttp;

namespace SmrutiBase;

/// <summary>
/// Go's <c>*os.File</c>: read, write, seek, ReadAt and WriteAt, Stat, Truncate, Sync, Chmod and the directory readers,
/// each failing with Go's <c>*fs.PathError</c> ("read &lt;name&gt;: ...", "file already closed" after Close). On Windows
/// it works on the handle with the calls Go makes; elsewhere on a .NET stream (a folder has no stream there: .NET
/// won't open one, so its reads fail as Go's do and its entries are listed by name). It is also a <see cref="Stream"/>,
/// so it can be read like any other reader.
/// </summary>
internal sealed class GoFile : Stream
{
    static readonly bool s_windows = OperatingSystem.IsWindows();

    readonly SafeFileHandle? _handle;
    readonly FileStream? _stream;
    readonly string? _dirPath;
    bool _closed;

    // directory reading (Windows: GetFileInformationByHandleEx's buffer; elsewhere the names read at the first call)
    byte[]? _dirBuf;
    int _dirBufp;
    int _dirClass = GoWin.FileFullDirectoryRestartInfoClass;
    List<string>? _unixNames;
    int _unixNext;

    GoFile(string name, SafeFileHandle? handle, FileStream? stream, string? dirPath, bool appendMode)
    {
        Name = name;
        _handle = handle;
        _stream = stream;
        _dirPath = dirPath;
        AppendMode = appendMode;
    }

    /// <summary>The name the file was opened with (Go's File.Name).</summary>
    public string Name { get; }

    /// <summary>Opened with O_APPEND (WriteAt is refused).</summary>
    public bool AppendMode { get; }

    public bool IsClosed => _closed;

    /// <summary>The handle, for a child process's standard files.</summary>
    public SafeFileHandle? Handle => _handle ?? _stream?.SafeFileHandle;

    /// <summary>A file for a handle this process made (a pipe's end): Go's os.NewFile.</summary>
    public static GoFile FromHandle(SafeFileHandle handle, string name, bool write) => s_windows
        ? new GoFile(name, handle, null, null, false)
        : new GoFile(name, handle, new FileStream(handle, write ? FileAccess.Write : FileAccess.Read, 0), null, false);

    /// <summary>A file for a handle an os.Root opened on Windows (Go's newFile with kindOpenFile).</summary>
    internal static GoFile FromWindowsHandle(SafeFileHandle handle, string name, bool appendMode) => new(name, handle, null, null, appendMode);

    /// <summary>A file or folder an os.Root opened elsewhere, which owns <paramref name="handle"/> from now on.</summary>
    internal static GoFile FromUnixHandle(string name, SafeFileHandle handle, int flag)
    {
        try
        {
            if (GoUnixAt.Fstat(handle, name).IsDir()) return new GoFile(name, handle, null, GoUnixAt.PathOf(handle) ?? name, false);
            var access = (flag & 3) switch { 1 => FileAccess.Write, 2 => FileAccess.ReadWrite, _ => FileAccess.Read };
            return new GoFile(name, null, new FileStream(handle, access, 0), null, (flag & GoOs.OAppend) != 0);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    /// <summary>A folder on Linux and macOS that somebody else holds open, to read its names.</summary>
    internal static GoFile UnixFolder(string name, string path) => new(name, null, null, path, false);

    // Where an open folder is now: it may have another name than when it was opened.
    string FolderPath => (_handle is not null ? GoUnixAt.PathOf(_handle) : null) ?? _dirPath!;

    // ---- opening -----------------------------------------------------------------------------------------------------

    /// <summary>syscall.Open on Windows (Go 1.27.5), with os.OpenFile's error.</summary>
    internal static GoFile OpenWindows(string name, int flag, uint perm) =>
        new(name, OpenWindowsHandle(name, flag, perm), null, null, (flag & GoOs.OAppend) != 0);

    /// <summary>syscall.Open on Windows: the handle, or os.OpenFile's PathError.</summary>
    internal static unsafe SafeFileHandle OpenWindowsHandle(string name, int flag, uint perm)
    {
        if (GoWin.HasNul(name)) throw new GoPathError("open", name, GoOs.EInval());
        var accessFlags = flag & 3;
        uint access = accessFlags switch
        {
            0 => GoWin.GenericRead,
            1 => GoWin.GenericWrite,
            2 => GoWin.GenericRead | GoWin.GenericWrite,
            _ => 0,
        };
        if ((flag & GoOs.OCreate) != 0) access |= GoWin.GenericWrite;
        if ((flag & GoOs.OAppend) != 0)
        {
            if ((flag & GoOs.OTrunc) == 0) access &= ~GoWin.GenericWrite;
            access |= GoWin.FileAppendData | GoWin.FileWriteAttributes | GoWin.FileWriteEa | GoWin.StandardRightsWrite | GoWin.Synchronize;
        }
        const uint share = GoWin.FileShareRead | GoWin.FileShareWrite;
        var attrs = (perm & 0x80) == 0 ? GoWin.FileAttributeReadonly : GoWin.FileAttributeNormal;
        if (accessFlags is not (1 or 2)) attrs |= GoWin.FileFlagBackupSemantics;
        if ((flag & GoOs.OSync) != 0) attrs |= GoWin.FileFlagWriteThrough;
        uint createmode;
        if ((flag & (GoOs.OCreate | GoOs.OExcl)) == (GoOs.OCreate | GoOs.OExcl))
        {
            createmode = GoWin.CreateNew;
            attrs |= GoWin.FileFlagOpenReparsePoint;
        }
        else if ((flag & GoOs.OCreate) != 0) createmode = GoWin.OpenAlways;
        else createmode = GoWin.OpenExisting;
        var h = GoWin.CreateFile(name, access, share, 0, createmode, attrs, 0);
        var err = GoWin.LastError;
        if (h.IsInvalid)
        {
            h.Dispose();
            if (err == GoWin.ErrorAccessDenied && (attrs & GoWin.FileFlagBackupSemantics) == 0)
            {
                var fa = GoWin.GetFileAttributes(name);
                if (fa != GoWin.InvalidFileAttributes && (fa & GoWin.FileAttributeDirectory) != 0) err = GoOs.WinEISDIR;
            }
            throw new GoPathError("open", name, GoErrno.Of(err));
        }
        try
        {
            if ((flag & GoOs.ODirectory) != 0)
            {
                GoWin.ByHandleFileInformation fi;
                if (!GoWin.GetFileInformationByHandle(h, &fi)) throw new GoPathError("open", name, GoErrno.Of(GoWin.LastError));
                if ((fi.FileAttributes & GoWin.FileAttributeDirectory) == 0) throw new GoPathError("open", name, GoOs.ENotDir());
            }
            if ((flag & GoOs.OTrunc) != 0 && (createmode == GoWin.OpenExisting || (createmode == GoWin.OpenAlways && err == GoWin.ErrorAlreadyExists)))
            {
                long zero = 0;
                if (!GoWin.SetFileInformationByHandle(h, GoWin.FileEndOfFileInfoClass, &zero, 8))
                {
                    var e = GoWin.LastError;
                    var t = GoWin.GetFileType(h);
                    if (!(e == GoWin.ErrorInvalidParameter && t is 2 or 3)) throw new GoPathError("open", name, GoErrno.Of(e));
                }
            }
        }
        catch
        {
            h.Dispose();
            throw;
        }
        return h;
    }

    /// <summary>os.OpenFile elsewhere: .NET's open with Go's flags; a folder opens without a stream.</summary>
    internal static GoFile OpenUnix(string name, int flag, uint perm)
    {
        if (name.Length == 0) throw new GoPathError("open", name, GoErrno.Of(2));
        if (name.Contains('\0')) throw new GoPathError("open", name, GoErrno.Of(22));
        var accessFlags = flag & 3;
        var create = (flag & GoOs.OCreate) != 0;
        var excl = (flag & GoOs.OExcl) != 0;
        var trunc = (flag & GoOs.OTrunc) != 0;
        if (Directory.Exists(name))
        {
            if (create && excl) throw new GoPathError("open", name, GoErrno.Of(17));
            if (accessFlags != 0) throw new GoPathError("open", name, GoErrno.Of(21));
            return new GoFile(name, null, null, name, false);
        }
        if ((flag & GoOs.ODirectory) != 0)
            throw new GoPathError("open", name, GoErrno.Of(File.Exists(name) ? 20 : GoOs.MissingErrno(name)));
        var mode = create switch
        {
            true when excl => FileMode.CreateNew,
            true when trunc => FileMode.Create,
            true => FileMode.OpenOrCreate,
            false when trunc => FileMode.Truncate,
            _ => FileMode.Open,
        };
        var access = accessFlags switch { 1 => FileAccess.Write, 2 => FileAccess.ReadWrite, _ => FileAccess.Read };
        if (mode == FileMode.Truncate && access == FileAccess.Read) mode = FileMode.Open; // Go truncates only when writing
        try
        {
            var options = new FileStreamOptions
            {
                Mode = mode,
                Access = access,
                Share = FileShare.ReadWrite | FileShare.Delete,
                BufferSize = 0,
            };
            if (!OperatingSystem.IsWindows() && mode is FileMode.CreateNew or FileMode.Create or FileMode.OpenOrCreate)
                options.UnixCreateMode = (UnixFileMode)(perm & 0x1FF);
            var stream = new FileStream(name, options);
            var appendMode = (flag & GoOs.OAppend) != 0;
            return new GoFile(name, null, stream, null, appendMode);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new GoPathError("open", name, GoOs.UnixErrno(e, name));
        }
    }

    // ---- reading and writing -----------------------------------------------------------------------------------------

    GoPathError Error(string op, GoNetError err) => new(op, Name, err);

    GoPathError ClosedError(string op) => new(op, Name, GoOs.ErrClosed());

    void CheckOpen(string op)
    {
        if (_closed) throw ClosedError(op);
    }

    /// <summary>File.Read without the EOF: the bytes read, 0 at the end.</summary>
    public unsafe int ReadSome(Span<byte> b)
    {
        CheckOpen("read");
        if (b.Length == 0 && !s_windows) return 0; // on Windows Go asks the system all the same
        if (_dirPath is not null) throw Error("read", GoErrno.Of(21));
        if (s_windows)
        {
            uint n;
            fixed (byte* p = b)
            {
                if (!GoWin.ReadFile(_handle!, p, (uint)Math.Min(b.Length, int.MaxValue), &n, 0))
                {
                    var e = GoWin.LastError;
                    if (e is GoWin.ErrorBrokenPipe or GoWin.ErrorHandleEof) return 0;
                    throw Error("read", GoErrno.Of(e));
                }
            }
            return (int)n;
        }
        try
        {
            return _stream!.Read(b);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            throw Error("read", e is NotSupportedException ? GoErrno.Of(9) : GoOs.UnixErrno(e, Name));
        }
    }

    /// <summary>File.Read: io.EOF at the end.</summary>
    public int GoRead(Span<byte> b)
    {
        var n = ReadSome(b);
        if (n == 0 && b.Length > 0) throw new GoEofError();
        return n;
    }

    /// <summary>File.ReadAt: the whole buffer from <paramref name="off"/>, io.EOF if the file ends first; the position stays.</summary>
    public int GoReadAt(Span<byte> b, long off)
    {
        if (off < 0) throw Error("readat", new GoNetError("negative offset"));
        if (b.Length == 0) return 0; // before anything is asked, as Go's loop does
        CheckOpen("read");
        var saved = Position0();
        var n = 0;
        try
        {
            SeekRaw(off, 0, "read");
            while (n < b.Length)
            {
                var m = ReadSome(b[n..]);
                if (m == 0) throw new GoEofError();
                n += m;
            }
        }
        finally
        {
            SeekRaw(saved, 0, "read");
        }
        return n;
    }

    /// <summary>File.Write: every byte or Go's error.</summary>
    public unsafe int GoWrite(ReadOnlySpan<byte> b)
    {
        CheckOpen("write");
        if (_dirPath is not null) throw Error("write", GoErrno.Of(9));
        if (s_windows)
        {
            // nothing to write is a call too: it fails on a file opened to read
            var done = 0;
            do
            {
                uint n;
                fixed (byte* p = b[done..])
                {
                    if (!GoWin.WriteFile(_handle!, p, (uint)(b.Length - done), &n, 0)) throw Error("write", GoErrno.Of(GoWin.LastError));
                }
                done += (int)n;
                if (n == 0) break;
            }
            while (done < b.Length);
            return done;
        }
        try
        {
            if (AppendMode && b.Length > 0 && _stream!.CanSeek) _stream.Seek(0, SeekOrigin.End); // writing nothing doesn't move
            _stream!.Write(b);
            return b.Length;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            throw Error("write", e is NotSupportedException ? GoErrno.Of(9) : GoOs.UnixErrno(e, Name));
        }
    }

    /// <summary>File.WriteAt: refused in append mode, the position stays.</summary>
    public int GoWriteAt(ReadOnlySpan<byte> b, long off)
    {
        if (AppendMode) throw new GoNetError("os: invalid use of WriteAt on file opened with O_APPEND");
        if (off < 0) throw Error("writeat", new GoNetError("negative offset"));
        if (b.Length == 0) return 0; // Go's loop, which Write doesn't have
        CheckOpen("write");
        var saved = Position0();
        try
        {
            SeekRaw(off, 0, "write");
            return GoWrite(b);
        }
        finally
        {
            SeekRaw(saved, 0, "write");
        }
    }

    long Position0() => SeekRaw(0, 1, "seek");

    unsafe long SeekRaw(long offset, long whence, string op)
    {
        if (_dirPath is not null) return 0;
        if (s_windows)
        {
            long pos;
            if (!GoWin.SetFilePointerEx(_handle!, offset, &pos, (uint)whence)) throw Error(op, GoErrno.Of(GoWin.LastError));
            return pos;
        }
        try
        {
            return _stream!.Seek(offset, (SeekOrigin)whence);
        }
        catch (Exception e) when (e is IOException or NotSupportedException)
        {
            throw Error(op, GoErrno.Of(e is NotSupportedException ? 29 : 22));
        }
    }

    /// <summary>File.Seek.</summary>
    public long GoSeek(long offset, long whence)
    {
        CheckOpen("seek");
        // on Windows Go counts from the beginning for any other number; elsewhere the system decides (SEEK_DATA, SEEK_HOLE)
        if (whence is < 0 or > 2)
        {
            if (s_windows) whence = 0;
            else
            {
                try
                {
                    offset = GoUnixAt.Lseek(Handle ?? throw GoErrno.Of(22), offset, (int)Math.Clamp(whence, -1, 1000));
                    if (_dirPath is not null) return offset;
                    whence = 0;
                }
                catch (GoErrno e)
                {
                    throw Error("seek", e);
                }
            }
        }
        if (_dirPath is null && !s_windows && _stream!.CanSeek)
        {
            var abs = whence switch { 0 => offset, 1 => _stream.Position + offset, _ => _stream.Length + offset };
            if (abs < 0) throw Error("seek", GoErrno.Of(22));
        }
        _dirBuf = null;
        _dirBufp = 0;
        _dirClass = GoWin.FileFullDirectoryRestartInfoClass;
        _unixNames = null;
        return SeekRaw(offset, whence, "seek");
    }

    /// <summary>File.Close; a second Close is "close &lt;name&gt;: file already closed".</summary>
    public void GoClose()
    {
        if (_closed) throw ClosedError("close");
        _closed = true;
        _stream?.Dispose();
        _handle?.Dispose();
    }

    /// <summary>File.Stat.</summary>
    public GoFileStat GoStat()
    {
        if (OperatingSystem.IsWindows())
        {
            if (_closed) throw Error("GetFileType", GoErrno.Of(6));
            return GoOs.StatHandle(Name, _handle!);
        }
        CheckOpen("stat");
        try
        {
            // by the handle: it may have another name by now, or none. A folder opened by its path alone has none
            return Handle is not { } h ? GoOs.UnixStatOf(new DirectoryInfo(_dirPath!), GoFilepath.Base(Name), null)
                : _dirPath is not null ? GoUnixAt.Fstat(h, Name)
                : GoOs.UnixStatOf(h, GoFilepath.Base(Name), _stream!.CanSeek);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw Error("stat", GoOs.UnixErrno(e, Name));
        }
    }

    /// <summary>File.Truncate.</summary>
    public unsafe void GoTruncate(long size)
    {
        CheckOpen("truncate");
        if (s_windows)
        {
            if (!GoWin.SetFileInformationByHandle(_handle!, GoWin.FileEndOfFileInfoClass, &size, 8))
                throw Error("truncate", GoErrno.Of(GoWin.LastError));
            return;
        }
        if (_dirPath is not null) throw Error("truncate", GoErrno.Of(22));
        if (size < 0 || !_stream!.CanWrite) throw Error("truncate", GoErrno.Of(22));
        try
        {
            // not the stream's SetLength, which moves a position that is past the new end
            RandomAccess.SetLength(Handle!, size);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            throw Error("truncate", e is NotSupportedException ? GoErrno.Of(22) : GoOs.UnixErrno(e, Name));
        }
    }

    /// <summary>File.Sync.</summary>
    public void GoSync()
    {
        CheckOpen("sync");
        if (s_windows)
        {
            if (!GoWin.FlushFileBuffers(_handle!)) throw Error("sync", GoErrno.Of(GoWin.LastError));
            return;
        }
        try
        {
            _stream?.Flush(flushToDisk: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw Error("sync", GoOs.UnixErrno(e, Name));
        }
    }

    /// <summary>File.Chmod: on Windows only the read-only attribute, as Go's Fchmod sets it.</summary>
    public unsafe void GoChmod(uint mode)
    {
        CheckOpen("chmod");
        if (OperatingSystem.IsWindows())
        {
            GoWin.ByHandleFileInformation d;
            if (!GoWin.GetFileInformationByHandle(_handle!, &d)) throw Error("chmod", GoErrno.Of(GoWin.LastError));
            var attrs = (mode & 0x80) != 0 ? d.FileAttributes & ~GoWin.FileAttributeReadonly : d.FileAttributes | GoWin.FileAttributeReadonly;
            if (attrs == d.FileAttributes) return;
            var info = new GoWin.FileBasicInfo { FileAttributes = attrs };
            if (!GoWin.SetFileInformationByHandle(_handle!, GoWin.FileBasicInfoClass, &info, (uint)sizeof(GoWin.FileBasicInfo)))
                throw Error("chmod", GoErrno.Of(GoWin.LastError));
            return;
        }
        try
        {
            if (Handle is { } h) File.SetUnixFileMode(h, UnixMode(mode));
            else File.SetUnixFileMode(_dirPath!, UnixMode(mode));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw Error("chmod", GoOs.UnixErrno(e, Name));
        }
    }

    /// <summary>syscallMode: Go's permission and setuid, setgid and sticky bits as the system's mode.</summary>
    internal static UnixFileMode UnixMode(uint mode)
    {
        var m = mode & 0x1FF;
        if ((mode & GoFileMode.ModeSetuid) != 0) m |= 0x800;
        if ((mode & GoFileMode.ModeSetgid) != 0) m |= 0x400;
        if ((mode & GoFileMode.ModeSticky) != 0) m |= 0x200;
        return (UnixFileMode)m;
    }

    // ---- directories -------------------------------------------------------------------------------------------------

    /// <summary>File.ReadDir(n).</summary>
    public List<GoDirEntry> ReadDirEntries(int n) => ReadDirCore(n).ConvertAll(s => new GoDirEntry(s));

    /// <summary>File.Readdir(n).</summary>
    public List<GoFileStat> ReadDirInfos(int n) => ReadDirCore(n);

    /// <summary>File.Readdirnames(n).</summary>
    public List<string> ReadDirNames(int n) => s_windows ? ReadDirWindows(n, namesOnly: true).Names : ReadDirUnix(n, namesOnly: true).Names;

    List<GoFileStat> ReadDirCore(int n) => s_windows ? ReadDirWindows(n, namesOnly: false).Infos : ReadDirUnix(n, namesOnly: false).Infos;

    unsafe (List<string> Names, List<GoFileStat> Infos) ReadDirWindows(int n, bool namesOnly)
    {
        var names = new List<string>();
        var infos = new List<GoFileStat>();
        if (_closed) throw Error("GetFileInformationByHandleEx", GoErrno.Of(6)); // the handle is invalid
        _dirBuf ??= new byte[64 * 1024];
        var wantAll = n <= 0;
        if (wantAll) n = -1;
        while (n != 0)
        {
            if (_dirBufp == 0)
            {
                bool ok;
                fixed (byte* p = _dirBuf) ok = GoWin.GetFileInformationByHandleEx(_handle!, _dirClass, p, (uint)_dirBuf.Length);
                if (!ok)
                {
                    var err = GoWin.LastError;
                    if (err == GoWin.ErrorNoMoreFiles) break;
                    if (err == GoWin.ErrorFileNotFound && _dirClass == GoWin.FileFullDirectoryRestartInfoClass) break;
                    GoFileStat? s = null;
                    try
                    {
                        s = GoStat();
                    }
                    catch (GoNetError)
                    {
                    }
                    if (s is not null && !s.IsDir()) throw Error("readdir", GoOs.ENotDir());
                    throw Error("GetFileInformationByHandleEx", GoErrno.Of(err));
                }
                if (_dirClass == GoWin.FileFullDirectoryRestartInfoClass) _dirClass = GoWin.FileFullDirectoryInfoClass;
            }
            var islast = false;
            while (n != 0 && !islast)
            {
                var entry = _dirBufp;
                var next = BitConverter.ToUInt32(_dirBuf, entry);
                var nameLength = (int)BitConverter.ToUInt32(_dirBuf, entry + 60);
                var name = System.Text.Encoding.Unicode.GetString(_dirBuf, entry + 68, nameLength);
                _dirBufp += (int)next;
                islast = next == 0;
                if (islast) _dirBufp = 0;
                if (name is "." or "..") continue;
                if (namesOnly) names.Add(name);
                else
                {
                    var end = BitConverter.ToInt64(_dirBuf, entry + 40);
                    infos.Add(new GoFileStat
                    {
                        Name = name,
                        FileAttributes = BitConverter.ToUInt32(_dirBuf, entry + 56),
                        CreationTime = GoFiletime.From(BitConverter.ToInt64(_dirBuf, entry + 8)),
                        LastAccessTime = GoFiletime.From(BitConverter.ToInt64(_dirBuf, entry + 16)),
                        LastWriteTime = GoFiletime.From(BitConverter.ToInt64(_dirBuf, entry + 24)),
                        FileSizeHigh = (uint)(end >> 32),
                        FileSizeLow = (uint)end,
                        ReparseTag = BitConverter.ToUInt32(_dirBuf, entry + 64),
                    });
                }
                n--;
            }
        }
        if (!wantAll && names.Count + infos.Count == 0) throw new GoEofError();
        return (names, infos);
    }

    (List<string> Names, List<GoFileStat> Infos) ReadDirUnix(int n, bool namesOnly)
    {
        // on a closed file no call is made, and macOS's error then names none
        if (_closed) throw Error(OperatingSystem.IsMacOS() ? "" : "readdirent", new GoNetError("use of closed file"));
        // the call that fails first: opening the folder's list on macOS, reading it on Linux
        var op = OperatingSystem.IsMacOS() ? "fdopendir" : "readdirent";
        if (_dirPath is null) throw Error(op, GoErrno.Of(20));
        if (_unixNames is null)
        {
            try
            {
                _unixNames = Directory.EnumerateFileSystemEntries(FolderPath).Select(Path.GetFileName).OfType<string>().ToList();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                throw Error(op, GoOs.UnixErrno(e, Name));
            }
            _unixNext = 0;
        }
        var names = new List<string>();
        var infos = new List<GoFileStat>();
        var wantAll = n <= 0;
        while (_unixNext < _unixNames.Count && (wantAll || names.Count + infos.Count < n))
        {
            var name = _unixNames[_unixNext++];
            if (namesOnly)
            {
                names.Add(name);
                continue;
            }
            try
            {
                var st = GoOs.LstatInfo(Path.Combine(FolderPath, name));
                st.Name = name;
                infos.Add(st);
            }
            catch (GoNetError e) when (GoOs.IsNotExist(e))
            {
                // removed since it was listed: skipped, as Go's ReadDir does
            }
        }
        if (!wantAll && names.Count + infos.Count == 0) throw new GoEofError();
        return (names, infos);
    }

    // ---- whole contents ----------------------------------------------------------------------------------------------

    /// <summary>readFileContents: every byte to the end, sized from Stat when it can be.</summary>
    public byte[] ReadAllContents()
    {
        long size = 0;
        try
        {
            size = GoStat().Size();
        }
        catch (GoNetError)
        {
        }
        var buf = new byte[Math.Clamp(size + 1, 512, int.MaxValue / 2)];
        var len = 0;
        while (true)
        {
            if (len == buf.Length) Array.Resize(ref buf, buf.Length * 2);
            var n = ReadSome(buf.AsSpan(len));
            if (n == 0) break;
            len += n;
        }
        return buf.AsSpan(0, len).ToArray();
    }

    // ---- Stream ------------------------------------------------------------------------------------------------------

    public override bool CanRead => true;
    public override bool CanSeek => _dirPath is null && (s_windows || _stream!.CanSeek);
    public override bool CanWrite => true;
    public override long Length => GoStat().Size();
    public override long Position { get => Position0(); set => GoSeek(value, 0); }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
    public override int Read(Span<byte> buffer) => ReadSome(buffer);
    public override long Seek(long offset, SeekOrigin origin) => GoSeek(offset, (long)origin);
    public override void SetLength(long value) => GoTruncate(value);
    public override void Write(byte[] buffer, int offset, int count) => GoWrite(buffer.AsSpan(offset, count));
    public override void Write(ReadOnlySpan<byte> buffer) => GoWrite(buffer);

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_closed)
        {
            _closed = true;
            _stream?.Dispose();
            _handle?.Dispose();
        }
        base.Dispose(disposing);
    }
}
