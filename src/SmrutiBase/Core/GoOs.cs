using System.Runtime.InteropServices;
using System.Text;
using SmrutiBase.GoHttp;

namespace SmrutiBase;

/// <summary>
/// Go's <c>syscall.Errno</c>: an error number with Go's text for it. On Windows that is FormatMessage's English text
/// (Go asks for US English and falls back to the system's language); elsewhere Go's own table, which is the C library's
/// text in lower case. goja shows it as <c>{}</c>.
/// </summary>
internal sealed class GoErrno : GoNetError
{
    private GoErrno(int code, string text) : base(GoStr.FromText(text)) => Code = code;

    public int Code { get; }

    public static GoErrno Of(int code) => new(code, GoOs.ErrnoText(code));

    /// <summary>errors.Is(err, fs.ErrNotExist).</summary>
    public bool IsNotExist => OperatingSystem.IsWindows() ? Code is GoOs.WinFileNotFound or GoOs.WinPathNotFound or 53 : Code == 2;

    /// <summary>errors.Is(err, fs.ErrExist).</summary>
    public bool IsExist => OperatingSystem.IsWindows() ? Code is 80 or 145 or 183 : Code == 17 || Code == GoOs.ENotEmpty;
}

/// <summary>A Go error of its own text that errors.Is matches to fs.ErrNotExist (os.ErrNotExist itself, a missing .attrs).</summary>
internal sealed class GoNotExistError(string text) : GoNetError(text);

/// <summary>Go's <c>*fs.PathError</c>: "op path: err", shown by goja as <c>{"op","path","err"}</c>.</summary>
internal sealed class GoPathError : GoNetError
{
    public GoPathError(string op, string path, GoNetError err) : base(op + " " + GoStr.FromText(path) + ": " + err.GoText, err)
    {
        Op = op;
        PathText = path;
        Err = err;
    }

    public string Op { get; }

    public string PathText { get; }

    public GoNetError Err { get; }

    public override void WriteShape(StringBuilder sb)
    {
        sb.Append("{\"op\":");
        Quote(sb, Op);
        sb.Append(",\"path\":");
        Quote(sb, GoStr.FromText(PathText));
        sb.Append(",\"err\":");
        Err.WriteShape(sb);
        sb.Append('}');
    }
}

/// <summary>Go's <c>*os.LinkError</c>: "op old new: err".</summary>
internal sealed class GoLinkError : GoNetError
{
    public GoLinkError(string op, string oldPath, string newPath, GoNetError err)
        : base(op + " " + GoStr.FromText(oldPath) + " " + GoStr.FromText(newPath) + ": " + err.GoText, err)
    {
        Op = op;
        Old = oldPath;
        New = newPath;
        Err = err;
    }

    public string Op { get; }

    public string Old { get; }

    public string New { get; }

    public GoNetError Err { get; }

    public override void WriteShape(StringBuilder sb)
    {
        sb.Append("{\"op\":");
        Quote(sb, Op);
        sb.Append(",\"old\":");
        Quote(sb, GoStr.FromText(Old));
        sb.Append(",\"new\":");
        Quote(sb, GoStr.FromText(New));
        sb.Append(",\"err\":");
        Err.WriteShape(sb);
        sb.Append('}');
    }
}

/// <summary>What Go's <c>os.Stat</c> gives: <c>fs.FileInfo</c>.</summary>
internal sealed record GoFileInfo(string Name, long Size, DateTime ModTimeUtc, bool IsDir);

/// <summary>
/// Go's <c>os</c> file calls that PocketBase's storage makes, on .NET's file API, failing with Go's errors: the
/// operation Go names ("open", "remove", "GetFileAttributesEx" on Windows, "stat" elsewhere), the path as given and
/// Go's text for the error number. Paths are used as given (relative to the working directory), as Go uses them.
/// </summary>
internal static partial class GoOs
{
    internal const int WinFileNotFound = 2, WinPathNotFound = 3;

    private static readonly bool s_windows = OperatingSystem.IsWindows();

    /// <summary>ENOTEMPTY: 39 on Linux, 66 on macOS.</summary>
    internal static int ENotEmpty => OperatingSystem.IsMacOS() ? 66 : 39;

    /// <summary>What the file system gives as a folder's size, which grows with the number of names in it.</summary>
    internal static long FolderSize(string path) =>
        s_windows ? StatInfo(path).Size() : GoUnixStat.TryGet(path, out _, out var size) ? size : 0;

    /// <summary>The not-exist error number: ERROR_FILE_NOT_FOUND on Windows, ENOENT elsewhere.</summary>
    public static GoErrno NotExist() => GoErrno.Of(2);

    /// <summary>errors.Is(err, fs.ErrNotExist) for an error from these calls.</summary>
    public static bool IsNotExist(Exception? e) => e switch
    {
        GoErrno n => n.IsNotExist,
        GoNotExistError => true,
        GoPathError p => IsNotExist(p.Err),
        GoLinkError l => IsNotExist(l.Err),
        _ => false,
    };

    /// <summary>errors.Is(err, fs.ErrExist) for an error from these calls.</summary>
    public static bool IsExist(Exception? e) => e switch
    {
        GoErrno n => n.IsExist,
        GoPathError p => IsExist(p.Err),
        GoLinkError l => IsExist(l.Err),
        _ => false,
    };

    /// <summary>os.ErrClosed (fs.ErrClosed): an operation on a closed file.</summary>
    public static GoNetError ErrClosed() => new("file already closed");

    /// <summary>oserror.ErrInvalid (os.ErrInvalid).</summary>
    public static GoNetError ErrInvalid() => new("invalid argument");

    /// <summary>The error number behind a .NET file exception, as Go would have seen it, or a plain error with its message.</summary>
    public static GoNetError Errno(Exception e)
    {
        if (e is GoNetError g) return g;
        if (CodeOf(e) is { } code) return GoErrno.Of(code);
        return new GoNetError(GoStr.FromText(e.Message), e);
    }

    private static int? CodeOf(Exception e)
    {
        if (s_windows)
        {
            switch (e)
            {
                case FileNotFoundException: return WinFileNotFound;
                case DirectoryNotFoundException: return WinPathNotFound;
                case PathTooLongException: return 206;
                case UnauthorizedAccessException: return 5;
            }
            return (e.HResult & 0xFFFF0000) == unchecked((int)0x80070000) ? e.HResult & 0xFFFF : null;
        }
        switch (e)
        {
            case FileNotFoundException or DirectoryNotFoundException: return 2;
            case UnauthorizedAccessException: return 13;
            case PathTooLongException: return OperatingSystem.IsMacOS() ? 63 : 36;
        }
        // .NET gives an IOException the raw errno as its HResult on Unix.
        return e is IOException && e.HResult is > 0 and < 4096 ? e.HResult : null;
    }

    // ------------------------------------------------------------------ errno texts

    /// <summary>Go's <c>syscall.Errno.Error()</c> for <paramref name="code"/> on this OS.</summary>
    internal static string ErrnoText(int code)
    {
        if (s_windows)
        {
            var invented = code - ApplicationError;
            if (invented >= 0 && invented < WindowsInventedTexts.Length) return WindowsInventedTexts[invented];
            return WindowsErrnoText(code);
        }
        if (OperatingSystem.IsMacOS() ? DarwinTexts.TryGetValue(code, out var d) : LinuxTexts.TryGetValue(code, out d)) return d;
        var text = Marshal.GetPInvokeErrorMessage(code);
        if (string.IsNullOrEmpty(text)) return "errno " + code;
        return char.ToLowerInvariant(text[0]) + text[1..];
    }

    // Go's zerrors tables for the numbers file calls give (the C libraries word some of them differently, musl most).
    private static readonly Dictionary<int, string> LinuxTexts = new()
    {
        [1] = "operation not permitted", [2] = "no such file or directory", [5] = "input/output error",
        [9] = "bad file descriptor", [13] = "permission denied", [16] = "device or resource busy", [17] = "file exists",
        [18] = "invalid cross-device link", [20] = "not a directory", [21] = "is a directory", [22] = "invalid argument",
        [24] = "too many open files", [26] = "text file busy", [27] = "file too large", [28] = "no space left on device",
        [30] = "read-only file system", [31] = "too many links", [36] = "file name too long", [39] = "directory not empty",
        [40] = "too many levels of symbolic links", [122] = "disk quota exceeded",
        [10] = "no child processes", [11] = "resource temporarily unavailable", [12] = "cannot allocate memory",
        [38] = "function not implemented", [95] = "operation not supported", [6] = "no such device or address",
        [29] = "illegal seek", [32] = "broken pipe",
    };

    private static readonly Dictionary<int, string> DarwinTexts = new()
    {
        [1] = "operation not permitted", [2] = "no such file or directory", [5] = "input/output error",
        [9] = "bad file descriptor", [13] = "permission denied", [16] = "resource busy", [17] = "file exists",
        [18] = "cross-device link", [20] = "not a directory", [21] = "is a directory", [22] = "invalid argument",
        [24] = "too many open files", [26] = "text file busy", [27] = "file too large", [28] = "no space left on device",
        [30] = "read-only file system", [31] = "too many links", [62] = "too many levels of symbolic links",
        [63] = "file name too long", [66] = "directory not empty", [69] = "disc quota exceeded",
        [10] = "no child processes", [12] = "cannot allocate memory", [35] = "resource temporarily unavailable",
        [45] = "operation not supported", [78] = "function not implemented", [6] = "device not configured",
        [29] = "illegal seek", [32] = "broken pipe",
    };

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, string> WinTexts = new();

    private static string WindowsErrnoText(int code) => WinTexts.GetOrAdd(code, static c =>
    {
        const uint flags = 0x1000 | 0x2000 | 0x200; // FROM_SYSTEM | ARGUMENT_ARRAY | IGNORE_INSERTS
        var buf = new char[300];
        var n = FormatMessage(flags, 0, (uint)c, 0x0409, buf, (uint)buf.Length, 0);
        if (n == 0) n = FormatMessage(flags, 0, (uint)c, 0, buf, (uint)buf.Length, 0);
        if (n == 0) return "winapi error #" + c;
        while (n > 0 && buf[n - 1] is '\n' or '\r') n--;
        return new string(buf, 0, (int)n);
    });

    // syscall.ENOTDIR on Windows is ERROR_PATH_NOT_FOUND (zerrors_windows.go).
    internal const int ENotDirWindows = WinPathNotFound;

    [LibraryImport("kernel32.dll", EntryPoint = "FormatMessageW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint FormatMessage(uint flags, nint source, uint messageId, uint languageId,
        [Out] char[] buffer, uint size, nint arguments);

    // ------------------------------------------------------------------ calls

    /// <summary>os.Stat: GetFileAttributesEx's error for a missing file on Windows ("Stat" for an empty name), stat's elsewhere.</summary>
    public static GoFileInfo Stat(string name)
    {
        if (name.Length == 0)
            throw new GoPathError(s_windows ? "Stat" : "stat", name, GoErrno.Of(s_windows ? WinPathNotFound : 2));
        try
        {
            // one call to the system for a file, which is what a download asks for; Exists hides why it failed
            var info = new FileInfo(name);
            if (info.Exists) return new GoFileInfo(GoFilepath.Base(name), info.Length, info.LastWriteTimeUtc, false);
            var attrs = File.GetAttributes(name);
            if ((attrs & FileAttributes.Directory) != 0)
                return new GoFileInfo(GoFilepath.Base(name), FolderSize(name), Directory.GetLastWriteTimeUtc(name), true);
            info.Refresh();
            return new GoFileInfo(GoFilepath.Base(name), info.Length, info.LastWriteTimeUtc, false);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            var err = Errno(e);
            var op = s_windows ? (IsNotExist(err) ? "GetFileAttributesEx" : "CreateFile") : "stat";
            throw new GoPathError(op, name, err);
        }
    }

    /// <summary>
    /// os.Open: the file for reading. A directory opens as Go opens it; reading it fails as Go's does ("Incorrect
    /// function." on Windows, "is a directory" elsewhere).
    /// </summary>
    public static Stream Open(string name)
    {
        // syscall.Open refuses an empty name with ERROR_FILE_NOT_FOUND on Windows; open(2) gives ENOENT
        if (name.Length == 0) throw new GoPathError("open", name, GoErrno.Of(2));
        try
        {
            return new FileStream(name, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.None);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            if (Directory.Exists(name)) return new DirectoryReadStream(name);
            throw new GoPathError("open", name, Errno(e));
        }
    }

    /// <summary>os.Create: O_RDWR|O_CREATE|O_TRUNC.</summary>
    public static FileStream Create(string name) => OpenFile(name, FileMode.Create);

    /// <summary>os.OpenFile(name, O_RDWR|O_CREATE|O_EXCL): fails with ErrExist when the file is there.</summary>
    public static FileStream CreateExclusive(string name) => OpenFile(name, FileMode.CreateNew);

    private static FileStream OpenFile(string name, FileMode mode)
    {
        try
        {
            return new FileStream(name, mode, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.None);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new GoPathError("open", name, Errno(e));
        }
    }

    /// <summary>os.Remove: a file or an empty directory, with the error Go chooses when both fail.</summary>
    public static void Remove(string name)
    {
        try
        {
            if (File.Exists(name))
            {
                File.Delete(name);
                return;
            }
            if (Directory.Exists(name))
            {
                Directory.Delete(name, recursive: false);
                return;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new GoPathError("remove", name, Errno(e));
        }
        // Missing: ERROR_PATH_NOT_FOUND on Windows when the parent is missing too.
        var parent = GoFilepath.Dir(name);
        var code = s_windows && name.Length > 0 && !Directory.Exists(parent) ? WinPathNotFound : 2;
        throw new GoPathError("remove", name, GoErrno.Of(code));
    }

    /// <summary>os.Rename of a file, replacing <paramref name="newPath"/> (MoveFileEx's REPLACE_EXISTING on Windows).</summary>
    public static void Rename(string oldPath, string newPath)
    {
        try
        {
            File.Move(oldPath, newPath, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new GoLinkError("rename", oldPath, newPath, Errno(e));
        }
    }

    /// <summary>
    /// os.MkdirAll: nothing when it is a directory already, ENOTDIR when a file is in the way; otherwise the parent
    /// first, then this one (Go's slow path, so the error names the part that failed).
    /// </summary>
    public static void MkdirAll(string path)
    {
        if (path.Length > 0)
        {
            if (Directory.Exists(path)) return;
            if (File.Exists(path)) throw new GoPathError("mkdir", path, GoErrno.Of(s_windows ? ENotDirWindows : 20));
        }
        var i = path.Length - 1;
        while (i >= 0 && IsPathSeparator(path[i])) i--;
        while (i >= 0 && !IsPathSeparator(path[i])) i--;
        if (i < 0) i = 0;
        var parent = path[..i];
        if (parent.Length > GoFilepath.VolumeName(path).Length) MkdirAll(parent);
        // Mkdir: an empty name is ERROR_PATH_NOT_FOUND from CreateDirectory on Windows, ENOENT from mkdir(2)
        if (path.Length == 0) throw new GoPathError("mkdir", path, GoErrno.Of(s_windows ? WinPathNotFound : 2));
        try
        {
            Directory.CreateDirectory(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            if (Directory.Exists(path)) return;
            throw new GoPathError("mkdir", path, Errno(e));
        }
    }

    private static bool IsPathSeparator(char c) => c == '/' || (s_windows && c == '\\');

    /// <summary>Reading a file's bytes with Go's "read" error.</summary>
    public static int Read(Stream s, string name, Span<byte> buffer)
    {
        try
        {
            return s.Read(buffer);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new GoPathError("read", name, Errno(e));
        }
    }

    /// <summary>A directory opened with os.Open: reading it fails as Go's read on a directory handle does.</summary>
    private sealed class DirectoryReadStream(string name) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => 0;
        public override long Position { get; set; }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) =>
            throw new GoPathError("read", name, GoErrno.Of(s_windows ? 1 : 21));
        public override long Seek(long offset, SeekOrigin origin) => Position = 0;
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>Go's string order (bytes of UTF-8): UTF-16 order differs only between surrogates and U+E000 and up.</summary>
    public static int CompareStrings(string a, string b)
    {
        var n = Math.Min(a.Length, b.Length);
        for (var i = 0; i < n; i++)
        {
            int x = a[i], y = b[i];
            if (x == y) continue;
            // Code point order: surrogates (U+D800..U+DFFF, standing for U+10000 and up) sort after U+E000..U+FFFF.
            if (x >= 0xD800 && y >= 0xD800)
            {
                x = char.IsSurrogate((char)x) ? x + 0x10000 : x;
                y = char.IsSurrogate((char)y) ? y + 0x10000 : y;
            }
            return x < y ? -1 : 1;
        }
        return a.Length.CompareTo(b.Length);
    }

    public static readonly IComparer<string> StringOrder = Comparer<string>.Create(CompareStrings);
}
