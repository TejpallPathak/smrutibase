using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using SmrutiBase.GoHttp;

namespace SmrutiBase;

/// <summary>
/// Go's os package file calls a script reaches through <c>$os</c>, <c>$filepath</c> and os.Root (Go 1.27.5), with Go's
/// errors: on Windows the same system calls Go makes (<see cref="GoWin"/>), so the error numbers and texts are Go's;
/// elsewhere .NET's file calls, with the error number read from .NET's exception (the common cases: missing files and
/// folders, a file where a folder should be, permissions, existing names, non-empty folders).
/// </summary>
internal static partial class GoOs
{
    // ---- open flags (the values of Go's os.O_* on this OS) -----------------------------------------------------------

    public static readonly int ORdonly = 0, OWronly = 1, ORdwr = 2;
    public static readonly int OCreate = OperatingSystem.IsMacOS() ? 0x200 : 0x40;
    public static readonly int OExcl = OperatingSystem.IsMacOS() ? 0x800 : 0x80;
    public static readonly int OTrunc = OperatingSystem.IsMacOS() ? 0x400 : 0x200;
    public static readonly int OAppend = OperatingSystem.IsMacOS() ? 0x8 : 0x400;
    public static readonly int OSync = OperatingSystem.IsWindows() ? 0x1000 : OperatingSystem.IsMacOS() ? 0x80 : 0x101000;
    // windows.O_DIRECTORY (internal to Go) and Unix's O_DIRECTORY
    internal static readonly int ODirectory = OperatingSystem.IsWindows() ? 0x4000 : OperatingSystem.IsMacOS() ? 0x100000
        : System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture == System.Runtime.InteropServices.Architecture.Arm64 ? 0x4000 : 0x10000;

    /// <summary>EINVAL as Go spells it on this OS (an invented number on Windows).</summary>
    public static GoErrno EInval() => GoErrno.Of(s_windows ? WinEINVAL : 22);

    /// <summary>ENOTDIR: ERROR_PATH_NOT_FOUND on Windows.</summary>
    public static GoErrno ENotDir() => GoErrno.Of(s_windows ? WinPathNotFound : 20);

    static GoErrno EExist() => GoErrno.Of(s_windows ? WinEEXIST : 17);

    static GoErrno EIsDir() => GoErrno.Of(s_windows ? WinEISDIR : 21);

    // ---- stat --------------------------------------------------------------------------------------------------------

    /// <summary>os.Stat.</summary>
    public static GoFileStat StatInfo(string name) => s_windows ? WinStat("Stat", name, true) : UnixStat("stat", name, true);

    /// <summary>os.Lstat.</summary>
    public static GoFileStat LstatInfo(string name)
    {
        if (!s_windows) return UnixStat("lstat", name, false);
        var follow = name.Length > 0 && IsPathSeparator(name[^1]);
        return WinStat("Lstat", name, follow);
    }

    static unsafe GoFileStat WinStat(string funcname, string name, bool followSurrogates)
    {
        if (name.Length == 0) throw new GoPathError(funcname, name, GoErrno.Of(WinPathNotFound));
        if (GoWin.HasNul(name)) throw new GoPathError(funcname, name, EInval());
        GoWin.FileAttributeData fa;
        var ok = GoWin.GetFileAttributesEx(name, 0, &fa);
        var err = ok ? 0 : GoWin.LastError;
        if (!ok && IsNotExistCode(err)) throw new GoPathError("GetFileAttributesEx", name, GoErrno.Of(err));
        if (ok && (fa.FileAttributes & GoWin.FileAttributeReparsePoint) == 0)
        {
            var fs = new GoFileStat
            {
                FileAttributes = fa.FileAttributes,
                CreationTime = GoFiletime.From(fa.CreationTime),
                LastAccessTime = GoFiletime.From(fa.LastAccessTime),
                LastWriteTime = GoFiletime.From(fa.LastWriteTime),
                FileSizeHigh = fa.FileSizeHigh,
                FileSizeLow = fa.FileSizeLow,
            };
            SaveInfoFromPath(fs, name);
            return fs;
        }
        if (err == GoWin.ErrorSharingViolation)
        {
            GoWin.FindData fd;
            var h = GoWin.FindFirstFile(name, &fd);
            if (h == -1) throw new GoPathError("FindFirstFile", name, GoErrno.Of(GoWin.LastError));
            GoWin.FindClose(h);
            if ((fd.FileAttributes & GoWin.FileAttributeReparsePoint) == 0)
            {
                var fs = new GoFileStat
                {
                    FileAttributes = fd.FileAttributes,
                    CreationTime = GoFiletime.From(fd.CreationTime),
                    LastAccessTime = GoFiletime.From(fd.LastAccessTime),
                    LastWriteTime = GoFiletime.From(fd.LastWriteTime),
                    FileSizeHigh = fd.FileSizeHigh,
                    FileSizeLow = fd.FileSizeLow,
                };
                SaveInfoFromPath(fs, name);
                return fs;
            }
        }
        const uint flags = GoWin.FileFlagBackupSemantics | GoWin.FileFlagOpenReparsePoint;
        var handle = GoWin.CreateFile(name, 0, 0, 0, GoWin.OpenExisting, flags, 0);
        if (handle.IsInvalid && GoWin.LastError == GoWin.ErrorInvalidParameter)
        {
            handle.Dispose();
            handle = GoWin.CreateFile(name, GoWin.GenericRead, 0, 0, GoWin.OpenExisting, flags, 0);
        }
        if (handle.IsInvalid)
        {
            var e = GoWin.LastError;
            handle.Dispose();
            throw new GoPathError("CreateFile", name, GoErrno.Of(e));
        }
        GoFileStat fi;
        using (handle) fi = StatHandle(name, handle);
        if (followSurrogates && fi.IsReparseTagNameSurrogate)
        {
            using var target = GoWin.CreateFile(name, 0, 0, 0, GoWin.OpenExisting, GoWin.FileFlagBackupSemantics, 0);
            if (target.IsInvalid) throw new GoPathError("CreateFile", name, GoErrno.Of(GoWin.LastError));
            return StatHandle(name, target);
        }
        return fi;
    }

    // ERROR_FILE_NOT_FOUND, ERROR_PATH_NOT_FOUND and ERROR_BAD_NETPATH: what errors.Is(err, fs.ErrNotExist) matches
    static bool IsNotExistCode(int code) => code is WinFileNotFound or WinPathNotFound or 53;

    static void SaveInfoFromPath(GoFileStat fs, string path) => fs.Name = GoFilepath.Base(path);

    /// <summary>Go's statHandle (Windows): the FileInfo of an open handle, named after <paramref name="name"/>'s last part.</summary>
    internal static unsafe GoFileStat StatHandle(string name, SafeFileHandle h)
    {
        var ft = GoWin.GetFileType(h);
        if (ft == 0 && GoWin.LastError != 0) throw new GoPathError("GetFileType", name, GoErrno.Of(GoWin.LastError));
        if (ft is 2 or 3) return new GoFileStat { Name = GoFilepath.Base(name), FileType = ft };
        GoWin.ByHandleFileInformation d;
        if (!GoWin.GetFileInformationByHandle(h, &d))
            throw new GoPathError("GetFileInformationByHandle", name, GoErrno.Of(GoWin.LastError));
        uint tag = 0;
        if ((d.FileAttributes & GoWin.FileAttributeReparsePoint) != 0)
        {
            var ti = stackalloc uint[2];
            if (!GoWin.GetFileInformationByHandleEx(h, GoWin.FileAttributeTagInfoClass, ti, 8))
                throw new GoPathError("GetFileInformationByHandleEx", name, GoErrno.Of(GoWin.LastError));
            tag = ti[1];
        }
        return new GoFileStat
        {
            Name = GoFilepath.Base(name),
            FileAttributes = d.FileAttributes,
            CreationTime = GoFiletime.From(d.CreationTime),
            LastAccessTime = GoFiletime.From(d.LastAccessTime),
            LastWriteTime = GoFiletime.From(d.LastWriteTime),
            FileSizeHigh = d.FileSizeHigh,
            FileSizeLow = d.FileSizeLow,
            ReparseTag = tag,
            FileType = ft,
        };
    }

    static GoFileStat UnixStat(string op, string name, bool follow)
    {
        if (name.Length == 0 || name.Contains('\0'))
            throw new GoPathError(op, name, GoErrno.Of(name.Length == 0 ? 2 : 22));
        FileSystemInfo info = new FileInfo(name);
        try
        {
            // .NET on Unix gives -1 for a missing path rather than throwing (FileStatus.GetAttributes)
            var attrs = info.Attributes;
            if ((int)attrs == -1) throw new GoPathError(op, name, GoErrno.Of(MissingErrno(name)));
            if ((attrs & FileAttributes.Directory) != 0) info = new DirectoryInfo(name);
            var link = info.LinkTarget;
            if (follow && link is not null)
            {
                var target = info.ResolveLinkTarget(returnFinalTarget: true);
                if (target is null || !target.Exists) throw new GoPathError(op, name, GoErrno.Of(2));
                info = target;
                link = null;
            }
            return UnixStatOf(info, GoFilepath.Base(name), link);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new GoPathError(op, name, UnixErrno(e, name));
        }
    }

    // The FileInfo of a .NET FileSystemInfo on Unix (link: the target when it is a symbolic link not followed).
    internal static GoFileStat UnixStatOf(FileSystemInfo info, string name, string? link)
    {
        uint mode = (uint)info.UnixFileMode;
        uint perm = mode & 0x1FF;
        uint m = perm;
        if ((mode & 0x800) != 0) m |= GoFileMode.ModeSetuid;
        if ((mode & 0x400) != 0) m |= GoFileMode.ModeSetgid;
        if ((mode & 0x200) != 0) m |= GoFileMode.ModeSticky;
        long size;
        if (link is not null)
        {
            m = GoFileMode.ModeSymlink | 0x1FF;
            size = System.Text.Encoding.UTF8.GetByteCount(link);
        }
        else if (info is DirectoryInfo)
        {
            m |= GoFileMode.ModeDir;
            size = 4096;
        }
        else
        {
            size = ((FileInfo)info).Length;
        }
        return new GoFileStat
        {
            Unix = true,
            Name = name,
            UnixMode = m,
            UnixSize = size,
            UnixModTime = GoInstant.From(info.LastWriteTimeUtc),
        };
    }

    /// <summary>The errno behind a .NET exception on Unix; a missing file is ENOTDIR when a file stands where a folder should.</summary>
    internal static GoErrno UnixErrno(Exception e, string path)
    {
        if (e is GoNetError { } g && g is GoErrno n) return n;
        if (e is FileNotFoundException or DirectoryNotFoundException) return GoErrno.Of(MissingErrno(path));
        return CodeOf(e) is { } code ? GoErrno.Of(code) : GoErrno.Of(5);
    }

    // ENOENT, or ENOTDIR when one of the path's folders is a file
    static int MissingErrno(string path)
    {
        var dir = GoFilepath.Dir(path);
        while (dir.Length > 0 && dir != "." && dir != "/")
        {
            if (File.Exists(dir)) return 20;
            if (Directory.Exists(dir)) break;
            var up = GoFilepath.Dir(dir);
            if (up == dir) break;
            dir = up;
        }
        return 2;
    }

    // ---- open --------------------------------------------------------------------------------------------------------

    /// <summary>os.OpenFile with Go's flags for this OS; <paramref name="perm"/> applies to a new file.</summary>
    public static GoFile OpenFile(string name, int flag, uint perm)
    {
        if (name.Length == 0) throw new GoPathError("open", name, GoErrno.Of(2));
        return s_windows ? GoFile.OpenWindows(name, flag, perm) : GoFile.OpenUnix(name, flag, perm);
    }

    /// <summary>os.Open: read only.</summary>
    public static GoFile OpenRead(string name) => OpenFile(name, ORdonly, 0);

    /// <summary>os.ReadFile.</summary>
    public static byte[] ReadFile(string name)
    {
        using var f = OpenRead(name);
        return f.ReadAllContents();
    }

    /// <summary>os.WriteFile.</summary>
    public static void WriteFile(string name, ReadOnlySpan<byte> data, uint perm)
    {
        var f = OpenFile(name, OWronly | OCreate | OTrunc, perm);
        Exception? error = null;
        try
        {
            f.GoWrite(data);
        }
        catch (GoNetError e)
        {
            error = e;
        }
        try
        {
            f.GoClose();
        }
        catch (GoNetError e)
        {
            error ??= e;
        }
        if (error is not null) throw error;
    }

    /// <summary>os.ReadDir: the folder's entries sorted by name.</summary>
    public static List<GoDirEntry> ReadDir(string name)
    {
        using var f = OpenFile(name, ORdonly | ODirectory, 0);
        var list = f.ReadDirEntries(-1);
        list.Sort((a, b) => CompareStrings(a.Name, b.Name));
        return list;
    }

    /// <summary>os.Truncate.</summary>
    public static void Truncate(string name, long size)
    {
        using var f = OpenFile(name, OWronly, 0x1B6);
        f.GoTruncate(size);
    }

    // ---- folders and names -------------------------------------------------------------------------------------------

    /// <summary>os.Mkdir.</summary>
    public static void Mkdir(string name, uint perm)
    {
        if (OperatingSystem.IsWindows())
        {
            if (GoWin.HasNul(name)) throw new GoPathError("mkdir", name, EInval());
            if (!GoWin.CreateDirectory(name, 0)) throw new GoPathError("mkdir", name, GoErrno.Of(GoWin.LastError));
            return;
        }
        if (name.Length == 0) throw new GoPathError("mkdir", name, GoErrno.Of(2));
        if (Path.Exists(name) || File.Exists(name) || Directory.Exists(name)) throw new GoPathError("mkdir", name, GoErrno.Of(17));
        var parent = GoFilepath.Dir(name);
        if (!Directory.Exists(parent))
            throw new GoPathError("mkdir", name, GoErrno.Of(File.Exists(parent) ? 20 : MissingErrno(name)));
        try
        {
            Directory.CreateDirectory(name, (UnixFileMode)(perm & 0xFFF));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new GoPathError("mkdir", name, UnixErrno(e, name));
        }
    }

    /// <summary>os.MkdirAll (Go 1.27): Stat first, then the parent, then Mkdir, with the Lstat double check.</summary>
    public static void MkdirAll(string path, uint perm)
    {
        GoFileStat? dir = null;
        try
        {
            dir = StatInfo(path);
        }
        catch (GoNetError)
        {
        }
        if (dir is not null)
        {
            if (dir.IsDir()) return;
            throw new GoPathError("mkdir", path, ENotDir());
        }
        var i = path.Length - 1;
        while (i >= 0 && IsPathSeparator(path[i])) i--;
        while (i >= 0 && !IsPathSeparator(path[i])) i--;
        if (i < 0) i = 0;
        var parent = path[..i];
        if (parent.Length > GoFilepath.VolumeName(path).Length) MkdirAll(parent, perm);
        try
        {
            Mkdir(path, perm);
        }
        catch (GoNetError)
        {
            try
            {
                if (LstatInfo(path).IsDir()) return;
            }
            catch (GoNetError)
            {
            }
            throw;
        }
    }

    /// <summary>os.Remove: a file or an empty folder, with the error Go picks when both calls fail.</summary>
    public static void RemovePath(string name)
    {
        if (s_windows)
        {
            if (GoWin.HasNul(name)) throw new GoPathError("remove", name, EInval());
            if (GoWin.DeleteFile(name)) return;
            var e = GoWin.LastError;
            if (GoWin.RemoveDirectory(name)) return;
            var e1 = GoWin.LastError;
            if (e1 != e)
            {
                var a = GoWin.GetFileAttributes(name);
                if (a == GoWin.InvalidFileAttributes) e = GoWin.LastError;
                else if ((a & GoWin.FileAttributeDirectory) != 0) e = e1;
                else if ((a & GoWin.FileAttributeReadonly) != 0)
                {
                    if (GoWin.SetFileAttributes(name, a & ~GoWin.FileAttributeReadonly))
                    {
                        if (GoWin.DeleteFile(name)) return;
                        e = GoWin.LastError;
                    }
                }
            }
            throw new GoPathError("remove", name, GoErrno.Of(e));
        }
        // unlink, then rmdir; rmdir's error unless it is ENOTDIR
        GoErrno unlinkErr, rmdirErr;
        if (name.Length == 0) throw new GoPathError("remove", name, GoErrno.Of(2));
        var isDir = Directory.Exists(name) && new DirectoryInfo(name).LinkTarget is null;
        if (!isDir && (File.Exists(name) || new FileInfo(name).LinkTarget is not null))
        {
            try
            {
                File.Delete(name);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new GoPathError("remove", name, UnixErrno(ex, name));
            }
        }
        unlinkErr = GoErrno.Of(isDir ? (OperatingSystem.IsMacOS() ? 1 : 21) : MissingErrno(name));
        if (!isDir)
        {
            rmdirErr = unlinkErr;
        }
        else
        {
            try
            {
                Directory.Delete(name, recursive: false);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                rmdirErr = UnixErrno(ex, name);
            }
        }
        throw new GoPathError("remove", name, rmdirErr.Code != 20 ? rmdirErr : unlinkErr);
    }

    /// <summary>os.RemoveAll (Go's removeall_at): nothing for "" or a missing path, EINVAL for a path ending in ".".</summary>
    public static void RemoveAll(string path)
    {
        if (path.Length == 0) return;
        if (EndsWithDot(path)) throw new GoPathError("RemoveAll", path, EInval());
        try
        {
            RemovePath(path);
            return;
        }
        catch (GoNetError e) when (IsNotExist(e))
        {
            return;
        }
        catch (GoNetError)
        {
        }
        RemoveTree(path);
    }

    // the children first, then the folder itself (removeAllFrom on the folder's entries)
    static void RemoveTree(string path)
    {
        GoFileStat st;
        try
        {
            st = LstatInfo(path);
        }
        catch (GoNetError e) when (IsNotExist(e))
        {
            return;
        }
        if (st.IsDir())
        {
            List<string> names;
            try
            {
                using var f = OpenFile(path, ORdonly | ODirectory, 0);
                names = f.ReadDirNames(-1);
            }
            catch (GoNetError e) when (IsNotExist(e))
            {
                return;
            }
            foreach (var n in names) RemoveTree(GoFilepath.Join(path, n));
        }
        try
        {
            RemovePath(path);
        }
        catch (GoNetError e) when (IsNotExist(e))
        {
        }
    }

    internal static bool EndsWithDot(string path) =>
        path == "." || (path.Length >= 2 && path[^1] == '.' && IsPathSeparator(path[^2]));

    /// <summary>os.Rename: files and folders, replacing a file at the new name (MoveFileEx's REPLACE_EXISTING on Windows).</summary>
    public static void RenamePath(string oldPath, string newPath)
    {
        if (s_windows)
        {
            if (GoWin.HasNul(oldPath) || GoWin.HasNul(newPath)) throw new GoLinkError("rename", oldPath, newPath, EInval());
            if (!GoWin.MoveFileEx(oldPath, newPath, GoWin.MoveFileReplaceExisting))
                throw new GoLinkError("rename", oldPath, newPath, GoErrno.Of(GoWin.LastError));
            return;
        }
        // Go's Unix rename refuses to replace a folder with a file or the other way round (EEXIST for a folder)
        try
        {
            if (Directory.Exists(oldPath) && new DirectoryInfo(oldPath).LinkTarget is null)
            {
                if (File.Exists(newPath)) throw new GoLinkError("rename", oldPath, newPath, GoErrno.Of(20));
                if (Directory.Exists(newPath))
                {
                    if (Directory.EnumerateFileSystemEntries(newPath).Any())
                        throw new GoLinkError("rename", oldPath, newPath, GoErrno.Of(ENotEmpty));
                    Directory.Delete(newPath);
                }
                Directory.Move(oldPath, newPath);
                return;
            }
            if (Directory.Exists(newPath)) throw new GoLinkError("rename", oldPath, newPath, EExist());
            if (!File.Exists(oldPath) && new FileInfo(oldPath).LinkTarget is null)
                throw new GoLinkError("rename", oldPath, newPath, GoErrno.Of(MissingErrno(oldPath)));
            File.Move(oldPath, newPath, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new GoLinkError("rename", oldPath, newPath, UnixErrno(e, oldPath));
        }
    }

    /// <summary>os.Readlink.</summary>
    public static unsafe string Readlink(string name)
    {
        if (!s_windows)
        {
            try
            {
                var info = new FileInfo(name);
                if ((int)info.Attributes == -1) throw new GoPathError("readlink", name, GoErrno.Of(MissingErrno(name)));
                return info.LinkTarget ?? throw new GoPathError("readlink", name, GoErrno.Of(22));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                throw new GoPathError("readlink", name, UnixErrno(e, name));
            }
        }
        if (GoWin.HasNul(name)) throw new GoPathError("readlink", name, EInval());
        using var h = GoWin.CreateFile(name, 0, 0, 0, GoWin.OpenExisting,
            GoWin.FileFlagOpenReparsePoint | GoWin.FileFlagBackupSemantics, 0);
        if (h.IsInvalid) throw new GoPathError("readlink", name, GoErrno.Of(GoWin.LastError));
        return ReadReparseLink(h) is { } link ? link : throw new GoPathError("readlink", name, GoErrno.Of(LastReparseError));
    }

    [ThreadStatic] internal static int LastReparseError;

    // readReparseLinkHandle: a symbolic link's or junction's target, normalised as Go does; null with the error set
    internal static unsafe string? ReadReparseLink(SafeFileHandle h)
    {
        const int size = 16 * 1024;
        var buf = new byte[size];
        uint returned;
        fixed (byte* p = buf)
        {
            if (!GoWin.DeviceIoControl(h, GoWin.FsctlGetReparsePoint, null, 0, p, size, &returned, 0))
            {
                LastReparseError = GoWin.LastError;
                return null;
            }
        }
        var tag = BitConverter.ToUInt32(buf, 0);
        // REPARSE_DATA_BUFFER: tag, length, reserved, then SubstituteNameOffset, SubstituteNameLength, PrintName..., (Flags), PathBuffer
        var subOff = BitConverter.ToUInt16(buf, 8);
        var subLen = BitConverter.ToUInt16(buf, 10);
        switch (tag)
        {
            case 0xA000000C: // IO_REPARSE_TAG_SYMLINK
            {
                var flags = BitConverter.ToUInt32(buf, 16);
                var s = System.Text.Encoding.Unicode.GetString(buf, 20 + subOff, subLen);
                return (flags & 1) != 0 ? s : NormaliseLinkPath(s);
            }
            case 0xA0000003: // IO_REPARSE_TAG_MOUNT_POINT
                return NormaliseLinkPath(System.Text.Encoding.Unicode.GetString(buf, 16 + subOff, subLen));
            default:
                LastReparseError = WinFileNotFound;
                return null;
        }
    }

    static string NormaliseLinkPath(string path)
    {
        if (path.Length < 4 || !path.StartsWith(@"\??\", StringComparison.Ordinal)) return path;
        var s = path[4..];
        if (s.Length >= 2 && s[1] == ':') return s;
        if (s.Length >= 4 && s.StartsWith(@"UNC\", StringComparison.Ordinal)) return @"\\" + s[4..];
        return path;
    }

    // ---- environment -------------------------------------------------------------------------------------------------

    /// <summary>os.Environ: every "key=value" of the environment, as Go reads it (on Windows the whole block, "=C:" entries included).</summary>
    public static unsafe List<string> Environ()
    {
        var list = new List<string>();
        if (s_windows)
        {
            var block = GoWin.GetEnvironmentStrings();
            if (block is null) return list;
            try
            {
                var p = block;
                while (*p != '\0')
                {
                    var start = p;
                    while (*p != '\0') p++;
                    list.Add(new string(start, 0, (int)(p - start)));
                    p++;
                }
            }
            finally
            {
                GoWin.FreeEnvironmentStrings(block);
            }
            return list;
        }
        foreach (System.Collections.DictionaryEntry e in Environment.GetEnvironmentVariables())
            list.Add(e.Key + "=" + e.Value);
        return list;
    }

    /// <summary>os.Getwd.</summary>
    public static string Getwd() => Directory.GetCurrentDirectory();
}
