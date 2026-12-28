using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace SmrutiBase;

/// <summary>
/// The system calls Go's os.Root makes on Linux and macOS (os/root_unix.go, internal/syscall/unix): each works on a name
/// inside an open folder, and each error is the system's own. .NET has no counterpart: its file calls take whole paths and
/// word errors in their own way.
/// The functions are looked up in the program itself, as <see cref="Posix"/> does. Never called on Windows.
/// </summary>
internal static unsafe class GoUnixAt
{
    private static readonly bool s_mac = OperatingSystem.IsMacOS();
    private static readonly bool s_arm64 = RuntimeInformation.ProcessArchitecture == Architecture.Arm64;
    // Intel Macs keep the functions with 32-bit inode numbers under the plain names
    private static readonly string s_stat = s_mac && !s_arm64 ? "$INODE64" : "";

    /// <summary>O_NOFOLLOW: opening a link fails instead of leading somewhere else.</summary>
    public static readonly int ONofollow = s_mac ? 0x100 : s_arm64 ? 0x8000 : 0x20000;

    private static readonly int OCloexec = s_mac ? 0x1000000 : 0x80000;
    private const int LinuxOPath = 0x200000;
    private static readonly int AtFdcwd = s_mac ? -2 : -100;
    private static readonly int AtSymlinkNofollow = s_mac ? 0x20 : 0x100;
    private static readonly int AtRemovedir = s_mac ? 0x80 : 0x200;
    private const int EINTR = 4;

    private static readonly nint s_openat = Posix.Export("openat");
    private static readonly nint s_mkdirat = Posix.Export("mkdirat");
    private static readonly nint s_unlinkat = Posix.Export("unlinkat");
    private static readonly nint s_renameat = Posix.Export("renameat");
    private static readonly nint s_linkat = Posix.Export("linkat");
    private static readonly nint s_symlinkat = Posix.Export("symlinkat");
    private static readonly nint s_readlinkat = Posix.Export("readlinkat");
    private static readonly nint s_fchmodat = Posix.Export("fchmodat");
    private static readonly nint s_fchownat = Posix.Export("fchownat");
    private static readonly nint s_utimensat = Posix.Export("utimensat");
    private static readonly nint s_fstatat = s_mac ? Posix.Export("fstatat" + s_stat) : 0;
    private static readonly nint s_fstat = s_mac ? Posix.Export("fstat" + s_stat) : 0;
    private static readonly nint s_fcntl = s_mac ? Posix.Export("fcntl") : 0;
    private static readonly nint s_syscall = s_mac ? 0 : Posix.Export("syscall");
    private static readonly nint s_lseek = Posix.Export("lseek");

    // A name as C takes it. One with a zero in it is refused as Go's BytePtrFromString refuses it.
    private static byte[] Name(string name)
    {
        if (name.Contains('\0')) throw GoErrno.Of(22);
        return Encoding.UTF8.GetBytes(name + "\0");
    }

    private static int Fd(SafeFileHandle? folder) => folder is null ? AtFdcwd : (int)folder.DangerousGetHandle();

    // After a call that failed: its error, or nothing when a signal interrupted it and it is to be made again.
    private static void Failed()
    {
        var error = Marshal.GetLastSystemError();
        if (error != EINTR) throw GoErrno.Of(error);
    }

    /// <summary>openat, closed in child processes. <paramref name="folder"/> null: from the working folder.</summary>
    public static SafeFileHandle Openat(SafeFileHandle? folder, string name, int flags, uint mode)
    {
        fixed (byte* p = Name(name))
        {
            while (true)
            {
                Marshal.SetLastSystemError(0);
                // The mode is a variable argument in C. Apple's ARM64 rules put those on the stack: behind eight others.
                var fd = s_mac && s_arm64
                    ? ((delegate* unmanaged<int, byte*, int, nint, nint, nint, nint, nint, nint, int>)s_openat)(Fd(folder), p, flags | OCloexec, 0, 0, 0, 0, 0, (nint)mode)
                    : ((delegate* unmanaged<int, byte*, int, uint, int>)s_openat)(Fd(folder), p, flags | OCloexec, mode);
                if (fd >= 0) return new SafeFileHandle(fd, ownsHandle: true);
                Failed();
            }
        }
    }

    public static void Mkdirat(SafeFileHandle? folder, string name, uint mode)
    {
        fixed (byte* p = Name(name))
        {
            while (true)
            {
                Marshal.SetLastSystemError(0);
                if (((delegate* unmanaged<int, byte*, uint, int>)s_mkdirat)(Fd(folder), p, mode) == 0) return;
                Failed();
            }
        }
    }

    /// <summary>unlinkat for a file or a link, or with <paramref name="isFolder"/> for an empty folder.</summary>
    public static void Unlinkat(SafeFileHandle? folder, string name, bool isFolder)
    {
        fixed (byte* p = Name(name))
        {
            while (true)
            {
                Marshal.SetLastSystemError(0);
                if (((delegate* unmanaged<int, byte*, int, int>)s_unlinkat)(Fd(folder), p, isFolder ? AtRemovedir : 0) == 0) return;
                Failed();
            }
        }
    }

    public static void Renameat(SafeFileHandle? from, string oldName, SafeFileHandle? to, string newName)
    {
        fixed (byte* a = Name(oldName), b = Name(newName))
        {
            while (true)
            {
                Marshal.SetLastSystemError(0);
                if (((delegate* unmanaged<int, byte*, int, byte*, int>)s_renameat)(Fd(from), a, Fd(to), b) == 0) return;
                Failed();
            }
        }
    }

    /// <summary>linkat: a second name for a file; for a link the link itself, not what it leads to.</summary>
    public static void Linkat(SafeFileHandle from, string oldName, SafeFileHandle to, string newName)
    {
        fixed (byte* a = Name(oldName), b = Name(newName))
        {
            while (true)
            {
                Marshal.SetLastSystemError(0);
                if (((delegate* unmanaged<int, byte*, int, byte*, int, int>)s_linkat)(Fd(from), a, Fd(to), b, 0) == 0) return;
                Failed();
            }
        }
    }

    public static void Symlinkat(string target, SafeFileHandle folder, string name)
    {
        fixed (byte* a = Name(target), b = Name(name))
        {
            while (true)
            {
                Marshal.SetLastSystemError(0);
                if (((delegate* unmanaged<byte*, int, byte*, int>)s_symlinkat)(a, Fd(folder), b) == 0) return;
                Failed();
            }
        }
    }

    /// <summary>readlinkat: what a link holds; EINVAL when the name is no link.</summary>
    public static string Readlinkat(SafeFileHandle? folder, string name)
    {
        var buffer = new byte[256];
        fixed (byte* p = Name(name))
        {
            while (true)
            {
                nint n;
                Marshal.SetLastSystemError(0);
                fixed (byte* b = buffer) n = ((delegate* unmanaged<int, byte*, byte*, nint, nint>)s_readlinkat)(Fd(folder), p, b, buffer.Length);
                if (n < 0) Failed();
                else if (n < buffer.Length) return Encoding.UTF8.GetString(buffer, 0, (int)n);
                else buffer = new byte[buffer.Length * 2]; // perhaps cut off
            }
        }
    }

    /// <summary>
    /// fchmodat for a name that is no link, with AT_SYMLINK_NOFOLLOW as Go calls it. C libraries on Linux before glibc 2.32
    /// don't know that flag: there the file is opened first and changed through its descriptor.
    /// </summary>
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public static void Fchmodat(SafeFileHandle folder, string name, uint mode)
    {
        fixed (byte* p = Name(name))
        {
            while (true)
            {
                Marshal.SetLastSystemError(0);
                if (((delegate* unmanaged<int, byte*, uint, int, int>)s_fchmodat)(Fd(folder), p, mode, AtSymlinkNofollow) == 0) return;
                if (!s_mac && Marshal.GetLastSystemError() is 95 or 38) break; // EOPNOTSUPP, ENOSYS
                Failed();
            }
        }
        using var file = Openat(folder, name, LinuxOPath | ONofollow, 0);
        try
        {
            File.SetUnixFileMode(ProcPath(file), (UnixFileMode)mode);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw GoOs.UnixErrno(e, name);
        }
    }

    /// <summary>fchownat for the name itself, a link included; -1 leaves an id as it is.</summary>
    public static void Fchownat(SafeFileHandle folder, string name, int uid, int gid)
    {
        fixed (byte* p = Name(name))
        {
            while (true)
            {
                Marshal.SetLastSystemError(0);
                if (((delegate* unmanaged<int, byte*, int, int, int, int>)s_fchownat)(Fd(folder), p, uid, gid, AtSymlinkNofollow) == 0) return;
                Failed();
            }
        }
    }

    /// <summary>utimensat for the name itself; a zero time leaves that time as it is.</summary>
    public static void Utimensat(SafeFileHandle folder, string name, GoTime accessed, GoTime modified)
    {
        var times = stackalloc long[4];
        Timespec(accessed, times);
        Timespec(modified, times + 2);
        fixed (byte* p = Name(name))
        {
            while (true)
            {
                Marshal.SetLastSystemError(0);
                if (((delegate* unmanaged<int, byte*, long*, int, int>)s_utimensat)(Fd(folder), p, times, AtSymlinkNofollow) == 0) return;
                Failed();
            }
        }
    }

    private static void Timespec(GoTime t, long* spec)
    {
        var omit = s_mac ? -2L : 0x3FFFFFFE; // UTIME_OMIT
        if (t.IsZero)
        {
            (spec[0], spec[1]) = (0, omit);
            return;
        }
        var (seconds, rest) = Math.DivRem(t.UnixNano, 1_000_000_000L);
        (spec[0], spec[1]) = rest < 0 ? (seconds - 1, rest + 1_000_000_000) : (seconds, rest); // syscall.NsecToTimespec
    }

    /// <summary>lseek, also with the numbers past 2 that each system reads in its own way (the next data, the next hole).</summary>
    public static long Lseek(SafeFileHandle file, long offset, int whence)
    {
        Marshal.SetLastSystemError(0);
        var position = ((delegate* unmanaged<int, long, int, long>)s_lseek)((int)file.DangerousGetHandle(), offset, whence);
        return position >= 0 ? position : throw GoErrno.Of(Marshal.GetLastSystemError());
    }

    /// <summary>
    /// fstatat of the name itself (a link isn't followed), as os.Lstat's FileInfo named <paramref name="shown"/>.
    /// <paramref name="folder"/> null: from the working folder.
    /// </summary>
    public static GoFileStat Lstatat(SafeFileHandle? folder, string name, string shown)
    {
        try
        {
            fixed (byte* p = Name(name)) return Stat(Fd(folder), p, AtSymlinkNofollow, shown);
        }
        catch (GoErrno e) when (NoStatx(e))
        {
            var info = GoOs.LstatInfo(folder is null ? name : ProcPath(folder) + "/" + name);
            info.Name = GoFilepath.Base(shown);
            return info;
        }
    }

    // An old container runtime can refuse statx, which it doesn't know (EPERM), and so can an old kernel (ENOSYS)
    private static bool NoStatx(GoErrno e) => !s_mac && e.Code is 1 or 38;

    /// <summary>fstat: the FileInfo of an open file or folder.</summary>
    public static GoFileStat Fstat(SafeFileHandle file, string shown)
    {
        byte none = 0;
        try
        {
            return Stat((int)file.DangerousGetHandle(), s_mac ? null : &none, 0x1000, shown); // Linux: AT_EMPTY_PATH
        }
        catch (GoErrno e) when (NoStatx(e))
        {
            var info = GoOs.StatInfo(ProcPath(file));
            info.Name = GoFilepath.Base(shown);
            return info;
        }
    }

    private static GoFileStat Stat(int fd, byte* name, int flags, string shown)
    {
        if (!s_mac && GoUnixStat.Statx == 0) throw GoErrno.Of(38);
        // struct statx is 256 bytes and the same on every CPU, macOS's struct stat 144
        var b = stackalloc byte[256];
        while (true)
        {
            new Span<byte>(b, 256).Clear();
            Marshal.SetLastSystemError(0);
            if (s_mac)
            {
                var r = name == null ? ((delegate* unmanaged<int, byte*, int>)s_fstat)(fd, b)
                    : ((delegate* unmanaged<int, byte*, byte*, int, int>)s_fstatat)(fd, name, b, flags);
                if (r == 0)
                    return Info(shown, *(ushort*)(b + 4), *(long*)(b + 96), *(long*)(b + 48), (int)*(long*)(b + 56), *(uint*)b, *(ulong*)(b + 8));
            }
            else
            {
                const long basicStats = 0x7FF;
                if (((delegate* unmanaged<long, long, byte*, long, long, byte*, long>)s_syscall)(GoUnixStat.Statx, fd, name, flags, basicStats, b) == 0)
                    return Info(shown, *(ushort*)(b + 28), *(long*)(b + 40), *(long*)(b + 112), (int)*(uint*)(b + 120), ((ulong)*(uint*)(b + 136) << 32) | *(uint*)(b + 140), *(ulong*)(b + 32));
            }
            Failed();
        }
    }

    // fillFileStatFromSys: the system's mode as Go's FileMode, with the type bits
    private static GoFileStat Info(string name, uint mode, long size, long seconds, int nanoseconds, ulong device, ulong inode) => new()
    {
        Unix = true,
        Name = GoFilepath.Base(name),
        UnixMode = GoOs.GoModeOf((UnixFileMode)(mode & 0xFFF)) | ((mode & 0xF000) switch
        {
            0x4000 => GoFileMode.ModeDir,
            0xA000 => GoFileMode.ModeSymlink,
            0x1000 => GoFileMode.ModeNamedPipe,
            0xC000 => GoFileMode.ModeSocket,
            0x2000 => GoFileMode.ModeDevice | GoFileMode.ModeCharDevice,
            0x6000 => GoFileMode.ModeDevice,
            _ => 0,
        }),
        UnixSize = size,
        UnixModTime = new GoInstant(seconds, nanoseconds),
        UnixFile = (device, inode),
    };

    private static string ProcPath(SafeFileHandle file) => "/proc/self/fd/" + file.DangerousGetHandle().ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// A path that leads to an open folder now, whatever its name is by now, for .NET's calls that take one: through /proc
    /// on Linux, the folder's present path on macOS. Null when the system gives none.
    /// </summary>
    public static string? PathOf(SafeFileHandle folder)
    {
        if (!s_mac)
        {
            var proc = ProcPath(folder);
            return Directory.Exists(proc) ? proc : null;
        }
        const int getPath = 50; // F_GETPATH, into a buffer of MAXPATHLEN
        var path = stackalloc byte[1025];
        new Span<byte>(path, 1025).Clear();
        var fd = (int)folder.DangerousGetHandle();
        // the buffer is a variable argument, as openat's mode
        var r = s_arm64 ? ((delegate* unmanaged<int, int, nint, nint, nint, nint, nint, nint, byte*, int>)s_fcntl)(fd, getPath, 0, 0, 0, 0, 0, 0, path)
            : ((delegate* unmanaged<int, int, byte*, int>)s_fcntl)(fd, getPath, path);
        return r == -1 ? null : Marshal.PtrToStringUTF8((nint)path);
    }
}
