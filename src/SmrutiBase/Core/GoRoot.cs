using Microsoft.Win32.SafeHandles;
using SmrutiBase.GoHttp;

namespace SmrutiBase;

/// <summary>
/// Go's <c>*os.Root</c> (Go 1.27.5): file operations that can't leave a folder. Each name is split into its parts,
/// "..", and symbolic links are followed inside the root by Go's <c>doInRoot</c> walk, so a name or a link that
/// leads out of it fails with "path escapes from parent". On Windows every step runs relative to a folder handle
/// (<see cref="GoWinAt"/>), as Go's does; elsewhere relative to the folder's path, with the walk checking each part.
/// </summary>
internal sealed class GoRoot
{
    static readonly bool s_windows = OperatingSystem.IsWindows();

    const int NoHandleTerminalSlash = 1, CreatingDirectory = 2, AlwaysResolveTerminalSlash = 4;
    const int RootMaxSymlinks = 8;

    /// <summary>A folder an operation starts from: a handle on Windows, a path elsewhere.</summary>
    internal sealed class Dir(SafeFileHandle? handle, string path) : IDisposable
    {
        public SafeFileHandle? Handle { get; } = handle;

        public string Path { get; } = path;

        public void Dispose() => Handle?.Dispose();
    }

    /// <summary>Go's errSymlink: a link to follow, never shown to a script.</summary>
    sealed class SymlinkError(string link) : GoNetError("errSymlink is not user-visible")
    {
        public string Link { get; } = link;
    }

    delegate T AtFunc<T>(Dir parent, string name, bool endsInSlash);

    readonly Lock _mu = new();
    readonly Dir _fd;
    int _refs;
    bool _closed;

    GoRoot(Dir fd, string name)
    {
        _fd = fd;
        Name = name;
    }

    /// <summary>Root.Name: the name it was opened with.</summary>
    public string Name { get; }

    public static GoNetError ErrPathEscapes() => new("path escapes from parent");

    static GoErrno ELoop() => GoErrno.Of(s_windows ? GoOs.WinELOOP : 40);

    static GoErrno ENameTooLong() => GoErrno.Of(s_windows ? GoOs.WinENAMETOOLONG : 36);

    static GoErrno EExist() => GoErrno.Of(s_windows ? GoOs.WinEEXIST : 17);

    static GoErrno ENotDirErr() => GoOs.ENotDir();

    // ---- opening and closing -------------------------------------------------------------------------------------------

    /// <summary>os.OpenRoot.</summary>
    public static GoRoot OpenPath(string name)
    {
        if (s_windows)
        {
            if (name.Length == 0) throw new GoPathError("open", name, GoErrno.Of(GoOs.WinFileNotFound));
            var h = GoFile.OpenWindowsHandle(name, GoOs.ORdonly, 0);
            return NewRoot(new Dir(h, name), name);
        }
        using (var f = GoFile.OpenUnix(name, GoOs.ORdonly, 0))
        {
            if (f.DirPath is null) throw new GoPathError("open", name, new GoNetError("not a directory"));
        }
        return new GoRoot(new Dir(null, Path.GetFullPath(name)), name);
    }

    /// <summary>os.OpenInRoot.</summary>
    public static GoFile OpenInRoot(string dir, string name)
    {
        var r = OpenPath(dir);
        try
        {
            return r.OpenFile(name, GoOs.ORdonly, 0);
        }
        finally
        {
            r.Close();
        }
    }

    static unsafe GoRoot NewRoot(Dir fd, string name)
    {
        if (fd.Handle is not null)
        {
            GoWin.ByHandleFileInformation fi;
            if (GoWin.GetFileInformationByHandle(fd.Handle, &fi) && (fi.FileAttributes & GoWin.FileAttributeDirectory) == 0)
            {
                fd.Dispose();
                throw new GoPathError("open", name, new GoNetError("not a directory"));
            }
        }
        return new GoRoot(fd, name);
    }

    /// <summary>Root.Close: later operations fail with "file already closed".</summary>
    public void Close()
    {
        lock (_mu)
        {
            if (!_closed && _refs == 0) _fd.Dispose();
            _closed = true;
        }
    }

    void IncRef()
    {
        lock (_mu)
        {
            if (_closed) throw GoOs.ErrClosed();
            _refs++;
        }
    }

    void DecRef()
    {
        lock (_mu)
        {
            _refs--;
            if (_closed && _refs == 0) _fd.Dispose();
        }
    }

    // os.joinPath
    static string JoinPath(string dir, string name) =>
        dir.Length > 0 && GoFilepath.IsSeparator(dir[^1]) ? dir + name : dir + GoFilepath.Separator + name;

    // ---- the walk ----------------------------------------------------------------------------------------------------

    /// <summary>os.splitPathInRoot: the parts of a name, with the link's prefix and suffix parts around it.</summary>
    static (List<string> Parts, bool EndsInSlash) SplitPathInRoot(string s, List<string>? prefix, List<string>? suffix)
    {
        if (s.Length == 0) throw new GoNetError("empty path");
        if (GoFilepath.IsSeparator(s[0])) throw ErrPathEscapes();
        if (s_windows)
        {
            s = RootCleanPath(s, prefix, suffix);
            prefix = null;
            suffix = null;
        }
        var parts = prefix is null ? new List<string>() : [.. prefix];
        var endsInSlash = false;
        int i = 0, j = 1;
        while (true)
        {
            if (j < s.Length && !GoFilepath.IsSeparator(s[j]))
            {
                j++;
                continue;
            }
            parts.Add(s[i..j]);
            var partEnd = j;
            while (j < s.Length && GoFilepath.IsSeparator(s[j])) j++;
            if (j == s.Length)
            {
                if (s.Length > partEnd) endsInSlash = true;
                break;
            }
            if (parts[^1] == ".") parts.RemoveAt(parts.Count - 1);
            i = j;
        }
        if (suffix is { Count: > 0 } && parts.Count > 0 && parts[^1] == ".") parts.RemoveAt(parts.Count - 1);
        if (suffix is not null) parts.AddRange(suffix);
        return (parts, endsInSlash);
    }

    // os.rootCleanPath (Windows): GetFullPathName under a fixed prefix, then IsLocal
    static string RootCleanPath(string s, List<string>? prefix, List<string>? suffix)
    {
        if (s.Contains('?')) throw GoErrno.Of(GoWin.ErrorInvalidName);
        const string fixedPrefix = @"\\?\?";
        var buf = new System.Text.StringBuilder(fixedPrefix);
        foreach (var p in prefix ?? []) buf.Append('\\').Append(p);
        buf.Append('\\').Append(s);
        foreach (var p in suffix ?? []) buf.Append('\\').Append(p);
        if (buf.ToString().Contains('\0')) throw GoOs.EInval();
        var full = GoWin.FullPath(buf.ToString(), out var error) ?? throw GoErrno.Of(error);
        if (!full.StartsWith(fixedPrefix, StringComparison.Ordinal)) throw ErrPathEscapes();
        full = full[fixedPrefix.Length..];
        if (full.StartsWith('\\')) full = full[1..];
        if (full.Length == 0) full = ".";
        if (!GoFilepath.IsLocal(full)) throw ErrPathEscapes();
        return full;
    }

    /// <summary>os.doInRoot: walks to the last part of the name and runs <paramref name="f"/> on it.</summary>
    T DoInRoot<T>(string name, int flags, Func<Dir, string, Dir>? openDirFunc, AtFunc<T> f)
    {
        IncRef();
        try
        {
            var (parts, endsInSlash) = SplitPathInRoot(name, null, null);
            openDirFunc ??= RootOpenDir;
            var rootfd = _fd;
            var dirfd = rootfd;
            try
            {
                const int maxSteps = 255, maxRestarts = 8;
                int i = 0, steps = 0, restarts = 0, symlinks = 0;
                while (true)
                {
                    steps++;
                    if (steps > maxSteps && restarts > maxRestarts) throw ENameTooLong();
                    if (parts[i] == "..")
                    {
                        restarts++;
                        var end = i + 1;
                        while (end < parts.Count && parts[end] == "..") end++;
                        var count = end - i;
                        if (count > i) throw ErrPathEscapes();
                        parts.RemoveRange(i - count, end - (i - count));
                        if (parts.Count == 0) parts.Add(".");
                        i = 0;
                        if (dirfd != rootfd) dirfd.Dispose();
                        dirfd = rootfd;
                        continue;
                    }
                    GoNetError? err = null;
                    if (i == parts.Count - 1)
                    {
                        if (endsInSlash && (flags & NoHandleTerminalSlash) == 0)
                        {
                            GoFileStat? fi = null;
                            try
                            {
                                fi = Lstatat(dirfd, parts[i]);
                            }
                            catch (GoNetError e)
                            {
                                err = e;
                            }
                            if (err is not null)
                            {
                                if (!(GoOs.IsNotExist(err) && (flags & CreatingDirectory) != 0)) throw err;
                                err = null;
                            }
                            else if (fi!.Mode().Type.Value == GoFileMode.ModeDir)
                            {
                            }
                            else if (IsLink(fi))
                            {
                                if (!s_windows || (flags & AlwaysResolveTerminalSlash) != 0) err = CheckSymlink(dirfd, parts[i], ENotDirErr());
                                else if (!IsDirectoryLink(fi)) err = ENotDirErr();
                            }
                            else
                            {
                                throw ENotDirErr();
                            }
                        }
                        if (err is null)
                        {
                            try
                            {
                                return f(dirfd, parts[i], endsInSlash);
                            }
                            catch (GoNetError e)
                            {
                                err = e;
                            }
                        }
                    }
                    else
                    {
                        try
                        {
                            var fd = openDirFunc(dirfd, parts[i]);
                            if (dirfd != rootfd) dirfd.Dispose();
                            dirfd = fd;
                        }
                        catch (GoNetError e)
                        {
                            err = e;
                        }
                    }
                    switch (err)
                    {
                        case null:
                            break;
                        case SymlinkError e:
                        {
                            symlinks++;
                            if (symlinks > RootMaxSymlinks) throw ELoop();
                            var lastPart = i == parts.Count - 1;
                            var (newparts, newEndsInSlash) = SplitPathInRoot(e.Link, parts.GetRange(0, i), parts.GetRange(i + 1, parts.Count - i - 1));
                            if (lastPart && newEndsInSlash) endsInSlash = true;
                            if (newparts.Count < i || !parts.Take(i).SequenceEqual(newparts.Take(i)))
                            {
                                i = 0;
                                if (dirfd != rootfd) dirfd.Dispose();
                                dirfd = rootfd;
                            }
                            parts = newparts;
                            continue;
                        }
                        case GoPathError pe:
                        {
                            var path = parts[0];
                            for (var k = 1; k <= i; k++) path += GoFilepath.Separator + parts[k];
                            throw new GoPathError(pe.Op, path, pe.Err);
                        }
                        default:
                            throw err;
                    }
                    i++;
                }
            }
            finally
            {
                if (dirfd != rootfd) dirfd.Dispose();
            }
        }
        finally
        {
            DecRef();
        }
    }

    static bool IsLink(GoFileStat fi) => s_windows ? fi.IsReparseTagNameSurrogate : (fi.Mode().Value & GoFileMode.ModeSymlink) != 0;

    static bool IsDirectoryLink(GoFileStat fi) => (fi.FileAttributes & GoWin.FileAttributeDirectory) != 0;

    // os.checkSymlink: the link to follow, or the original error when the name isn't a link
    static GoNetError CheckSymlink(Dir parent, string name, GoNetError origError)
    {
        try
        {
            return new SymlinkError(Readlinkat(parent, name));
        }
        catch (GoNetError)
        {
            return origError;
        }
    }

    // ---- the "at" primitives -----------------------------------------------------------------------------------------

    static string UnixPath(Dir parent, string name) => name == "." ? parent.Path : parent.Path == "/" ? "/" + name : parent.Path + "/" + name;

    static GoNetError UnixError(Exception e, string path) => e switch
    {
        GoPathError pe => pe.Err,
        GoLinkError le => le.Err,
        GoNetError ge => ge,
        _ => GoOs.UnixErrno(e, path),
    };

    static string? UnixLinkTarget(string path)
    {
        try
        {
            return new FileInfo(path).LinkTarget;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // os.openat (Windows) and unix.Openat with O_NOFOLLOW (elsewhere): a link in the last part is followed by the walk
    static GoFile OpenatFile(Dir parent, string name, long flag, uint perm, string fileName)
    {
        var appendMode = (flag & GoOs.OAppend) != 0;
        if (s_windows) return GoFile.FromWindowsHandle(OpenatHandle(parent, name, flag | GoWinAt.OCloexec | GoWinAt.ONofollowAny, perm), fileName, appendMode);
        var full = UnixPath(parent, name);
        var createExcl = (flag & (GoOs.OCreate | GoOs.OExcl)) == (GoOs.OCreate | GoOs.OExcl);
        if (UnixLinkTarget(full) is { } link)
        {
            if (createExcl) throw EExist();
            throw new SymlinkError(link);
        }
        try
        {
            var f = GoFile.OpenUnix(full, (int)flag, perm);
            return GoFile.FromUnix(fileName, f.UnixStream, f.DirPath, appendMode);
        }
        catch (GoNetError e)
        {
            throw UnixError(e, full);
        }
    }

    // os.openat on Windows: windows.Openat, and the link's target when the name is a link
    static SafeFileHandle OpenatHandle(Dir parent, string name, long flag, uint perm)
    {
        try
        {
            return GoWinAt.Openat(parent.Handle, name, flag, perm);
        }
        catch (GoErrno e) when (e.Code == GoOs.WinELOOP || e.Code == GoOs.WinPathNotFound)
        {
            string link;
            try
            {
                link = GoWinAt.ReadReparseLinkAt(parent.Handle, name);
            }
            catch (GoNetError)
            {
                throw e;
            }
            throw new SymlinkError(link);
        }
    }

    // os.rootOpenDir
    static Dir RootOpenDir(Dir parent, string name)
    {
        if (s_windows)
        {
            try
            {
                var h = OpenatHandle(parent, name, GoWinAt.ORdonly | GoWinAt.OCloexec | GoWinAt.ODirectory | GoWinAt.ONofollowAny, 0);
                return new Dir(h, name);
            }
            catch (GoErrno e) when (e.Code == GoOs.WinFileNotFound)
            {
                throw GoErrno.Of(GoOs.WinPathNotFound);
            }
        }
        var full = UnixPath(parent, name);
        if (UnixLinkTarget(full) is { } link) throw new SymlinkError(link);
        if (Directory.Exists(full)) return new Dir(null, full);
        throw GoErrno.Of(File.Exists(full) ? 20 : 2);
    }

    // os.lstatat
    static GoFileStat Lstatat(Dir parent, string name)
    {
        if (s_windows)
        {
            using var fd = OpenatHandle(parent, name, GoWinAt.OCloexec | GoWinAt.ONofollowAny | GoWinAt.OFileFlagOpenReparsePoint, 0);
            return GoOs.StatHandle(name, fd);
        }
        var full = UnixPath(parent, name);
        try
        {
            var st = GoOs.LstatInfo(full);
            st.Name = GoFilepath.Base(name);
            return st;
        }
        catch (GoNetError e)
        {
            throw UnixError(e, full);
        }
    }

    // os.readlinkat
    static string Readlinkat(Dir parent, string name)
    {
        if (s_windows)
        {
            using var fd = OpenatHandle(parent, name, GoWinAt.OCloexec | GoWinAt.ONofollowAny | GoWinAt.OFileFlagOpenReparsePoint, 0);
            return GoWinAt.ReadLinkHandle(fd);
        }
        var full = UnixPath(parent, name);
        if (UnixLinkTarget(full) is { } link) return link;
        throw GoErrno.Of(File.Exists(full) || Directory.Exists(full) ? 22 : 2);
    }

    static void Mkdirat(Dir parent, string name, uint perm)
    {
        if (OperatingSystem.IsWindows())
        {
            GoWinAt.Mkdirat(parent.Handle, name);
            return;
        }
        var full = UnixPath(parent, name);
        if (File.Exists(full) || Directory.Exists(full) || UnixLinkTarget(full) is not null) throw EExist();
        try
        {
            Directory.CreateDirectory(full, GoFile.UnixMode(perm));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw GoOs.UnixErrno(e, full);
        }
    }

    // windows.Deleteat with its options (0, FILE_NON_DIRECTORY_FILE, FILE_DIRECTORY_FILE); unlinkat elsewhere
    static void Removeat(Dir parent, string name, uint options)
    {
        if (s_windows)
        {
            GoWinAt.Deleteat(parent.Handle, name, options);
            return;
        }
        if (name == ".") throw GoErrno.Of(22);
        var full = UnixPath(parent, name);
        try
        {
            var isLink = UnixLinkTarget(full) is not null;
            if (!isLink && Directory.Exists(full))
            {
                if (options == 0x40) throw GoErrno.Of(21);
                Directory.Delete(full, false);
            }
            else if (isLink || File.Exists(full))
            {
                if (options == 0x1) throw GoErrno.Of(20);
                File.Delete(full);
            }
            else throw GoErrno.Of(2);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw Directory.Exists(full) && Directory.EnumerateFileSystemEntries(full).Any() ? GoErrno.Of(GoOs.ENotEmpty) : GoOs.UnixErrno(e, full);
        }
    }

    static void Renameat(Dir oldparent, string oldname, Dir newparent, string newname)
    {
        if (s_windows)
        {
            GoWinAt.Renameat(oldparent.Handle, oldname, newparent.Handle, newname);
            return;
        }
        var from = UnixPath(oldparent, oldname);
        var to = UnixPath(newparent, newname);
        try
        {
            GoOs.RenamePath(from, to);
        }
        catch (GoNetError e)
        {
            throw UnixError(e, from);
        }
    }

    static void Linkat(Dir oldparent, string oldname, Dir newparent, string newname)
    {
        if (s_windows)
        {
            GoWinAt.Linkat(oldparent.Handle, oldname, newparent.Handle, newname);
            return;
        }
        // .NET has no hard links: link(2) is refused as a file system without them would refuse it
        var from = UnixPath(oldparent, oldname);
        if (!File.Exists(from) && !Directory.Exists(from)) throw GoErrno.Of(2);
        throw GoErrno.Of(1);
    }

    static unsafe void Chmodat(Dir parent, string name, uint mode)
    {
        if (OperatingSystem.IsWindows())
        {
            using var h = GoWinAt.Openat(parent.Handle, name, GoWinAt.OCloexec | GoWinAt.OFileFlagOpenReparsePoint | GoWinAt.OWriteAttrs, 0);
            GoWin.ByHandleFileInformation d;
            if (!GoWin.GetFileInformationByHandle(h, &d)) throw GoErrno.Of(GoWin.LastError);
            var attrs = (mode & 0x80) != 0 ? d.FileAttributes & ~GoWin.FileAttributeReadonly : d.FileAttributes | GoWin.FileAttributeReadonly;
            if (attrs == d.FileAttributes) return;
            var fbi = new GoWin.FileBasicInfo { FileAttributes = attrs };
            if (!GoWin.SetFileInformationByHandle(h, GoWin.FileBasicInfoClass, &fbi, (uint)sizeof(GoWin.FileBasicInfo)))
                throw GoErrno.Of(GoWin.LastError);
            return;
        }
        var full = UnixPath(parent, name);
        if (UnixLinkTarget(full) is { } link) throw new SymlinkError(link);
        try
        {
            File.SetUnixFileMode(full, GoFile.UnixMode(mode));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw GoOs.UnixErrno(e, full);
        }
    }

    static void Chtimesat(Dir parent, string name, GoTime atime, GoTime mtime)
    {
        if (s_windows)
        {
            SafeFileHandle h;
            try
            {
                h = GoWinAt.Openat(parent.Handle, name, GoWinAt.OCloexec | GoWinAt.ONofollowAny | GoWinAt.OWriteAttrs, 0);
            }
            catch (GoErrno e) when (e.Code == GoOs.WinELOOP || e.Code == GoOs.WinPathNotFound)
            {
                string link;
                try
                {
                    link = GoWinAt.ReadReparseLinkAt(parent.Handle, name);
                }
                catch (GoNetError)
                {
                    throw e;
                }
                throw new SymlinkError(link);
            }
            using (h) GoWinAt.SetTimes(h, atime.IsZero ? 0 : NsecToFiletime(atime.UnixNano), mtime.IsZero ? 0 : NsecToFiletime(mtime.UnixNano));
            return;
        }
        var full = UnixPath(parent, name);
        if (UnixLinkTarget(full) is { } target) throw new SymlinkError(target);
        try
        {
            if (!atime.IsZero) File.SetLastAccessTimeUtc(full, DateTime.UnixEpoch.AddTicks(atime.UnixNano / 100));
            if (!mtime.IsZero) File.SetLastWriteTimeUtc(full, DateTime.UnixEpoch.AddTicks(mtime.UnixNano / 100));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw GoOs.UnixErrno(e, full);
        }
    }

    // syscall.NsecToFiletime
    static long NsecToFiletime(long nsec) => (long)(((Int128)nsec + (Int128)116444736000000000 * 100) / 100);

    // ---- Root's methods ----------------------------------------------------------------------------------------------

    /// <summary>Root.OpenFile.</summary>
    public GoFile OpenFile(string name, int flag, uint perm)
    {
        if ((perm & 0x1FF) != perm) throw new GoPathError("openat", name, new GoNetError("unsupported file mode"));
        try
        {
            return DoInRoot(name, s_windows || OperatingSystem.IsLinux() ? NoHandleTerminalSlash : 0, null, (parent, n, endsInSlash) =>
            {
                var fl = (long)flag;
                if (endsInSlash) fl |= (uint)GoOs.ODirectory;
                return OpenatFile(parent, n, fl, perm, JoinPath(Name, name));
            });
        }
        catch (GoNetError e) when (e is not SymlinkError)
        {
            throw new GoPathError("openat", name, e);
        }
    }

    /// <summary>Root.Open.</summary>
    public GoFile Open(string name) => OpenFile(name, GoOs.ORdonly, 0);

    /// <summary>Root.Create.</summary>
    public GoFile Create(string name) => OpenFile(name, GoOs.ORdwr | GoOs.OCreate | GoOs.OTrunc, 0x1B6);

    /// <summary>Root.OpenRoot.</summary>
    public GoRoot OpenRoot(string name)
    {
        Dir fd;
        try
        {
            fd = DoInRoot(name, 0, null, (parent, n, _) => RootOpenDir(parent, n));
        }
        catch (GoNetError e)
        {
            throw new GoPathError("openat", name, e);
        }
        var rootName = JoinPath(Name, name);
        return s_windows ? NewRoot(fd, rootName) : new GoRoot(new Dir(null, fd.Path), rootName);
    }

    /// <summary>Root.Chmod.</summary>
    public void Chmod(string name, uint mode) => Wrap("chmodat", name, () => DoInRoot(name, 0, null, (p, n, _) =>
    {
        Chmodat(p, n, mode);
        return 0;
    }));

    /// <summary>Root.Chown and Root.Lchown: not supported by Windows; elsewhere refused unless both ids are -1.</summary>
    public void Chown(string name, int uid, int gid, bool lchown) => Wrap(lchown ? "lchownat" : "chownat", name, () => DoInRoot(name, 0, null, (p, n, _) =>
    {
        if (s_windows) throw GoErrno.Of(GoOs.WinEWINDOWS);
        Lstatat(p, n);
        if (uid != -1 || gid != -1) throw GoErrno.Of(1);
        return 0;
    }));

    /// <summary>Root.Chtimes.</summary>
    public void Chtimes(string name, GoTime atime, GoTime mtime) => Wrap("chtimesat", name, () => DoInRoot(name, 0, null, (p, n, _) =>
    {
        Chtimesat(p, n, atime, mtime);
        return 0;
    }));

    static int MkdirFlags => CreatingDirectory | (s_windows || OperatingSystem.IsLinux() ? NoHandleTerminalSlash : 0);

    /// <summary>Root.Mkdir.</summary>
    public void Mkdir(string name, uint perm)
    {
        if ((perm & 0x1FF) != perm) throw new GoPathError("mkdirat", name, new GoNetError("unsupported file mode"));
        Wrap("mkdirat", name, () => DoInRoot(name, MkdirFlags, null, (p, n, _) =>
        {
            Mkdirat(p, n, perm);
            return 0;
        }));
    }

    /// <summary>Root.MkdirAll.</summary>
    public void MkdirAll(string fullname, uint perm)
    {
        if ((perm & 0x1FF) != perm) throw new GoPathError("mkdirat", fullname, new GoNetError("unsupported file mode"));
        Dir OpenDirFunc(Dir parent, string name)
        {
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    return RootOpenDir(parent, name);
                }
                catch (SymlinkError)
                {
                    throw;
                }
                catch (GoNetError err)
                {
                    if (attempt > 0 || !GoOs.IsNotExist(err)) throw new GoPathError("openat", "", err);
                }
                try
                {
                    Mkdirat(parent, name, perm);
                }
                catch (GoErrno e) when (e.Code == EExist().Code)
                {
                }
                catch (GoNetError e) when (e is not SymlinkError)
                {
                    throw new GoPathError("mkdirat", "", e);
                }
            }
        }
        int LastComponent(Dir parent, string name, bool endsInSlash)
        {
            GoNetError? err = null;
            try
            {
                Mkdirat(parent, name, perm);
            }
            catch (GoNetError e)
            {
                err = e;
            }
            if (err is GoErrno en && en.Code == EExist().Code)
            {
                GoFileStat? fi = null;
                try
                {
                    fi = Lstatat(parent, name);
                }
                catch (GoNetError)
                {
                }
                if (fi is not null)
                {
                    if (fi.Mode().IsDir) err = null;
                    else if (IsLink(fi))
                    {
                        try
                        {
                            var st = Stat(fullname);
                            err = st.Mode().IsDir ? null : ENotDirErr();
                        }
                        catch (GoNetError e2)
                        {
                            if (!GoOs.IsNotExist(e2)) err = e2;
                        }
                    }
                }
            }
            switch (err)
            {
                case null:
                    return 0;
                case SymlinkError:
                    throw err;
                default:
                    throw new GoPathError("mkdirat", "", err);
            }
        }
        try
        {
            DoInRoot<int>(fullname, MkdirFlags, OpenDirFunc, LastComponent);
        }
        catch (GoPathError)
        {
            throw;
        }
        catch (GoNetError e)
        {
            throw new GoPathError("mkdirat", fullname, e);
        }
    }

    /// <summary>Root.Remove.</summary>
    public void Remove(string name) => Wrap("removeat", name, () => DoInRoot(name, 0, null, (p, n, _) =>
    {
        Removeat(p, n, 0);
        return 0;
    }));

    /// <summary>Root.RemoveAll.</summary>
    public void RemoveAll(string name)
    {
        while (name.Length > 0 && GoFilepath.IsSeparator(name[^1])) name = name[..^1];
        if (GoOs.EndsWithDot(name)) throw new GoPathError("RemoveAll", name, GoOs.EInval());
        try
        {
            DoInRoot(name, 0, null, (p, n, _) =>
            {
                RemoveAllFrom(p, n);
                return 0;
            });
        }
        catch (GoNetError e)
        {
            if (GoOs.IsNotExist(e)) return;
            throw new GoPathError("RemoveAll", name, UnderlyingError(e));
        }
    }

    // os.underlyingError
    static GoNetError UnderlyingError(GoNetError e) => e switch
    {
        GoPathError pe => pe.Err,
        GoLinkError le => le.Err,
        _ => e,
    };

    // os.removeAllFrom
    static void RemoveAllFrom(Dir parentFd, string baseName)
    {
        const uint nonDirectory = 0x40, directory = 0x1;
        GoNetError uErr;
        try
        {
            Removeat(parentFd, baseName, nonDirectory);
            return;
        }
        catch (GoNetError err)
        {
            if (GoOs.IsNotExist(err)) return;
            var code = (err as GoErrno)?.Code;
            var isdir = s_windows ? GoOs.WinEISDIR : 21;
            var eperm = s_windows ? GoOs.WinEPERM : 1;
            var eacces = s_windows ? GoOs.WinEACCES : 13;
            if (code != isdir && code != eperm && code != eacces && code != 5) throw new GoPathError("unlinkat", baseName, err);
            uErr = err;
        }
        GoNetError? recurseErr = null;
        while (true)
        {
            const int reqSize = 1024;
            int respSize;
            Dir dir;
            try
            {
                dir = RootOpenDir(parentFd, baseName);
            }
            catch (GoNetError err)
            {
                if (GoOs.IsNotExist(err)) return;
                if (err is GoErrno { Code: var c } && c == ENotDirErr().Code) throw new GoPathError("unlinkat", baseName, uErr);
                recurseErr = new GoPathError("openfdat", baseName, err is SymlinkError ? uErr : err);
                break;
            }
            using (dir)
            {
                var file = s_windows ? GoFile.FromWindowsHandle(dir.Handle!, baseName, false) : GoFile.FromUnix(baseName, null, dir.Path, false);
                while (true)
                {
                    var numErr = 0;
                    List<string> names;
                    try
                    {
                        names = file.ReadDirNames(reqSize);
                    }
                    catch (GoEofError)
                    {
                        names = [];
                    }
                    catch (GoNetError readErr)
                    {
                        if (GoOs.IsNotExist(readErr)) return;
                        throw new GoPathError("readdirnames", baseName, readErr);
                    }
                    respSize = names.Count;
                    foreach (var n in names)
                    {
                        try
                        {
                            RemoveAllFrom(dir, n);
                        }
                        catch (GoNetError err)
                        {
                            var e2 = err is GoPathError pe ? new GoPathError(pe.Op, baseName + GoFilepath.Separator + pe.PathText, pe.Err) : err;
                            numErr++;
                            recurseErr ??= e2;
                        }
                    }
                    if (numErr != reqSize) break;
                }
            }
            if (respSize < reqSize) break;
        }
        try
        {
            Removeat(parentFd, baseName, directory);
            return;
        }
        catch (GoNetError unlinkError)
        {
            if (GoOs.IsNotExist(unlinkError)) return;
            if (recurseErr is not null) throw recurseErr;
            throw new GoPathError("unlinkat", baseName, unlinkError);
        }
    }

    /// <summary>Root.Stat.</summary>
    public GoFileStat Stat(string name) => RootStat(name, false);

    /// <summary>Root.Lstat.</summary>
    public GoFileStat Lstat(string name) => RootStat(name, true);

    GoFileStat RootStat(string name, bool lstat)
    {
        try
        {
            return DoInRoot(name, lstat ? AlwaysResolveTerminalSlash : 0, null, (parent, n, _) =>
            {
                if (s_windows)
                {
                    using var fd = OpenatHandle(parent, n, GoWinAt.OCloexec | GoWinAt.ONofollowAny | GoWinAt.OFileFlagOpenReparsePoint, 0);
                    var fi = GoOs.StatHandle(name, fd);
                    if (!lstat && fi.IsReparseTagNameSurrogate) throw new SymlinkError(GoWinAt.ReadLinkHandle(fd));
                    return fi;
                }
                var st = Lstatat(parent, n);
                st.Name = GoFilepath.Base(name);
                if (!lstat && (st.Mode().Value & GoFileMode.ModeSymlink) != 0) throw CheckSymlink(parent, n, ELoop());
                return st;
            });
        }
        catch (GoNetError e)
        {
            throw new GoPathError("statat", name, e);
        }
    }

    /// <summary>Root.Readlink.</summary>
    public string Readlink(string name)
    {
        try
        {
            return DoInRoot(name, 0, null, (p, n, _) => Readlinkat(p, n));
        }
        catch (GoNetError e)
        {
            throw new GoPathError("readlinkat", name, e);
        }
    }

    /// <summary>Root.Rename.</summary>
    public void Rename(string oldname, string newname)
    {
        try
        {
            DoInRoot(oldname, 0, null, (oldparent, oldn, _) => DoInRoot(newname, CreatingDirectory | (s_windows ? NoHandleTerminalSlash : 0), null, (newparent, newn, newEndsInSlash) =>
            {
                if (!s_windows && newEndsInSlash && !Lstatat(oldparent, oldn).Mode().IsDir) throw ENotDirErr();
                GoFileStat? fi = null;
                try
                {
                    fi = Lstatat(newparent, newn);
                }
                catch (GoNetError)
                {
                }
                if (fi is not null && fi.IsDir())
                {
                    var ofi = Lstatat(oldparent, oldn);
                    if (newn == oldn || !SameFile(fi, ofi, newparent, newn, oldparent, oldn)) throw EExist();
                }
                Renameat(oldparent, oldn, newparent, newn);
                return 0;
            }));
        }
        catch (GoNetError e)
        {
            throw new GoLinkError("renameat", oldname, newname, e);
        }
    }

    // os.SameFile: the same volume and file index on Windows (read through the handles), the same path elsewhere
    static unsafe bool SameFile(GoFileStat a, GoFileStat b, Dir pa, string na, Dir pb, string nb)
    {
        if (!s_windows) return Path.GetFullPath(UnixPath(pa, na)) == Path.GetFullPath(UnixPath(pb, nb));
        try
        {
            using var ha = OpenatHandle(pa, na, GoWinAt.OCloexec | GoWinAt.ONofollowAny | GoWinAt.OFileFlagOpenReparsePoint, 0);
            using var hb = OpenatHandle(pb, nb, GoWinAt.OCloexec | GoWinAt.ONofollowAny | GoWinAt.OFileFlagOpenReparsePoint, 0);
            GoWin.ByHandleFileInformation ia, ib;
            if (!GoWin.GetFileInformationByHandle(ha, &ia) || !GoWin.GetFileInformationByHandle(hb, &ib)) return false;
            return ia.VolumeSerialNumber == ib.VolumeSerialNumber && ia.FileIndexHigh == ib.FileIndexHigh && ia.FileIndexLow == ib.FileIndexLow;
        }
        catch (GoNetError)
        {
            return false;
        }
    }

    /// <summary>Root.Link.</summary>
    public void Link(string oldname, string newname)
    {
        try
        {
            DoInRoot(oldname, 0, null, (oldparent, oldn, _) => DoInRoot(newname, s_windows ? NoHandleTerminalSlash : 0, null, (newparent, newn, _) =>
            {
                Linkat(oldparent, oldn, newparent, newn);
                return 0;
            }));
        }
        catch (GoNetError e)
        {
            throw new GoLinkError("linkat", oldname, newname, e);
        }
    }

    /// <summary>Root.Symlink.</summary>
    public void Symlink(string oldname, string newname)
    {
        if (!s_windows)
        {
            try
            {
                DoInRoot(newname, 0, null, (parent, n, _) =>
                {
                    var full = UnixPath(parent, n);
                    if (File.Exists(full) || Directory.Exists(full) || UnixLinkTarget(full) is not null) throw EExist();
                    try
                    {
                        File.CreateSymbolicLink(full, oldname);
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                    {
                        throw GoOs.UnixErrno(e, full);
                    }
                    return 0;
                });
            }
            catch (GoNetError e)
            {
                throw new GoLinkError("symlinkat", oldname, newname, e);
            }
            return;
        }
        if (oldname.Length == 0) throw GoOs.EInval();
        oldname = GoFilepath.FromSlash(oldname);
        if (GoFilepath.VolumeNameLength(oldname) > 0 && !GoFilepath.IsAbs(oldname))
        {
            if (GoWin.FullPath(oldname, out _) is { } p) oldname = p;
        }
        uint flags = 0;
        if (GoFilepath.VolumeNameLength(oldname) == 0 && !GoFilepath.IsSeparator(oldname[0]))
        {
            var destPath = oldname;
            var dir = DirName(newname);
            if (dir != ".") destPath = dir + "\\" + oldname;
            try
            {
                if (Stat(destPath).IsDir()) flags |= GoWinAt.SymlinkatDirectory;
            }
            catch (GoNetError)
            {
            }
        }
        if (GoFilepath.VolumeNameLength(oldname) == 0) flags |= GoWinAt.SymlinkatRelative;
        var target = oldname;
        try
        {
            DoInRoot(newname, 0, null, (parent, n, _) =>
            {
                GoWinAt.Symlinkat(target, parent.Handle, n, flags);
                return 0;
            });
        }
        catch (GoNetError e)
        {
            throw new GoLinkError("symlinkat", oldname, newname, e);
        }
    }

    // os.dirname (Windows): the name up to its last separator, "." without one
    static string DirName(string name)
    {
        var vol = GoFilepath.VolumeName(name);
        var i = name.Length - 1;
        while (i >= vol.Length && !GoFilepath.IsSeparator(name[i])) i--;
        var dir = name[(vol.Length)..(i + 1)];
        if (dir.Length == 0) return vol + ".";
        while (dir.Length > 1 && GoFilepath.IsSeparator(dir[^1])) dir = dir[..^1];
        return vol + dir;
    }

    /// <summary>Root.ReadFile.</summary>
    public byte[] ReadFile(string name)
    {
        using var f = Open(name);
        return f.ReadAllContents();
    }

    /// <summary>Root.WriteFile.</summary>
    public void WriteFile(string name, ReadOnlySpan<byte> data, uint perm)
    {
        var f = OpenFile(name, GoOs.OWronly | GoOs.OCreate | GoOs.OTrunc, perm);
        GoNetError? err = null;
        try
        {
            f.GoWrite(data);
        }
        catch (GoNetError e)
        {
            err = e;
        }
        try
        {
            f.GoClose();
        }
        catch (GoNetError e)
        {
            err ??= e;
        }
        if (err is not null) throw err;
    }

    static void Wrap(string op, string name, Func<int> action)
    {
        try
        {
            action();
        }
        catch (GoNetError e)
        {
            throw new GoPathError(op, name, e);
        }
    }

    /// <summary>Root.FS.</summary>
    public GoRootFS FS() => new(this);
}

/// <summary>
/// The <c>fs.FS</c> views a script can get: <c>Root.FS()</c> (<see cref="GoRootFS"/>) and <c>os.DirFS</c>
/// (<see cref="GoDirFS"/>), both with Open, ReadFile, ReadDir, Stat, Lstat and ReadLink.
/// </summary>
internal interface IGoFS
{
    GoFile Open(string name);

    byte[] ReadFile(string name);

    List<GoDirEntry> ReadDir(string name);

    GoFileStat Stat(string name);

    GoFileStat Lstat(string name);

    string ReadLink(string name);
}

/// <summary>os's rootFS: the root's files by io/fs names (no backslashes on Windows).</summary>
internal sealed class GoRootFS(GoRoot root) : IGoFS
{
    public GoRoot Root { get; } = root;

    static bool Valid(string name) => GoFilepath.ValidPath(name) && !(OperatingSystem.IsWindows() && name.Contains('\\'));

    public GoFile Open(string name) => Valid(name) ? Root.Open(name) : throw new GoPathError("open", name, GoOs.ErrInvalid());

    public List<GoDirEntry> ReadDir(string name)
    {
        if (!Valid(name)) throw new GoPathError("readdir", name, GoOs.ErrInvalid());
        using var f = Root.Open(name);
        var dirs = f.ReadDirEntries(-1);
        dirs.Sort((a, b) => GoOs.CompareStrings(a.Name, b.Name));
        return dirs;
    }

    public byte[] ReadFile(string name)
    {
        if (!Valid(name)) throw new GoPathError("readfile", name, GoOs.ErrInvalid());
        using var f = Root.Open(name);
        return f.ReadAllContents();
    }

    public string ReadLink(string name) => Valid(name) ? Root.Readlink(name) : throw new GoPathError("readlink", name, GoOs.ErrInvalid());

    public GoFileStat Stat(string name) => Valid(name) ? Root.Stat(name) : throw new GoPathError("stat", name, GoOs.ErrInvalid());

    public GoFileStat Lstat(string name) => Valid(name) ? Root.Lstat(name) : throw new GoPathError("lstat", name, GoOs.ErrInvalid());
}

/// <summary>os.DirFS: a folder's files by io/fs names; errors name the file as given.</summary>
internal sealed class GoDirFS(string dir) : IGoFS
{
    /// <summary>The folder, as given (goja shows a dirFS as this string).</summary>
    public string Dir { get; } = dir;

    public override string ToString() => Dir;

    // dirFS.join
    string Join(string name)
    {
        if (Dir.Length == 0) throw new GoNetError("os: DirFS with empty root");
        try
        {
            name = GoFilepath.Localize(name);
        }
        catch (GoNetError)
        {
            throw GoOs.ErrInvalid();
        }
        return GoFilepath.IsSeparator(Dir[^1]) ? Dir + name : Dir + GoFilepath.Separator + name;
    }

    static T Renamed<T>(string name, Func<T> f)
    {
        try
        {
            return f();
        }
        catch (GoPathError e)
        {
            throw new GoPathError(e.Op, name, e.Err);
        }
    }

    string Full(string op, string name)
    {
        try
        {
            return Join(name);
        }
        catch (GoNetError e)
        {
            throw new GoPathError(op, name, e);
        }
    }

    public GoFile Open(string name)
    {
        var full = Full("open", name);
        return Renamed(name, () => GoOs.OpenRead(full));
    }

    public byte[] ReadFile(string name)
    {
        var full = Full("readfile", name);
        return Renamed(name, () => GoOs.ReadFile(full));
    }

    public List<GoDirEntry> ReadDir(string name)
    {
        var full = Full("readdir", name);
        return Renamed(name, () => GoOs.ReadDir(full));
    }

    public GoFileStat Stat(string name)
    {
        var full = Full("stat", name);
        return Renamed(name, () => GoOs.StatInfo(full));
    }

    public GoFileStat Lstat(string name)
    {
        var full = Full("lstat", name);
        return Renamed(name, () => GoOs.LstatInfo(full));
    }

    public string ReadLink(string name)
    {
        var full = Full("readlink", name);
        return Renamed(name, () => GoOs.Readlink(full));
    }
}
