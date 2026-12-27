using System.Text;
using SmrutiBase.GoHttp;

namespace SmrutiBase;

/// <summary>Go's <c>fs.FileMode</c>: the type bits, the permission bits and Go's String() ("drwxr-xr-x").</summary>
internal readonly record struct GoFileMode(uint Value) : IGoNamedNumber
{
    long IGoNamedNumber.Number => Value;
    string IGoNamedNumber.Text => ToString();
    string IGoNamedNumber.GoType => "fs.FileMode";

    public const uint ModeDir = 1u << 31, ModeAppend = 1u << 30, ModeExclusive = 1u << 29, ModeTemporary = 1u << 28,
        ModeSymlink = 1u << 27, ModeDevice = 1u << 26, ModeNamedPipe = 1u << 25, ModeSocket = 1u << 24,
        ModeSetuid = 1u << 23, ModeSetgid = 1u << 22, ModeCharDevice = 1u << 21, ModeSticky = 1u << 20,
        ModeIrregular = 1u << 19;

    public const uint ModeType = ModeDir | ModeSymlink | ModeNamedPipe | ModeSocket | ModeDevice | ModeCharDevice | ModeIrregular;

    public const uint ModePerm = 0x1FF;

    public bool IsDir => (Value & ModeDir) != 0;

    public bool IsRegular => (Value & ModeType) == 0;

    public GoFileMode Perm => new(Value & ModePerm);

    public GoFileMode Type => new(Value & ModeType);

    public override string ToString()
    {
        const string str = "dalTLDpSugct?";
        var sb = new StringBuilder(32);
        for (var i = 0; i < str.Length; i++)
            if ((Value & (1u << (31 - i))) != 0) sb.Append(str[i]);
        if (sb.Length == 0) sb.Append('-');
        const string rwx = "rwxrwxrwx";
        for (var i = 0; i < 9; i++) sb.Append((Value & (1u << (8 - i))) != 0 ? rwx[i] : '-');
        return sb.ToString();
    }
}

/// <summary>Go's <c>syscall.Filetime</c> (Windows): 100-nanosecond intervals since 1601 in two halves.</summary>
internal sealed class GoFiletime
{
    public uint LowDateTime;
    public uint HighDateTime;

    public static GoFiletime From(long value) => new() { LowDateTime = (uint)value, HighDateTime = (uint)(value >> 32) };

    public GoFiletime Copy() => new() { LowDateTime = LowDateTime, HighDateTime = HighDateTime };

    /// <summary>Nanoseconds since the Unix epoch, as Go's Filetime.Nanoseconds computes them.</summary>
    public long Nanoseconds()
    {
        var nsec = unchecked(((long)HighDateTime << 32) + LowDateTime);
        nsec -= 116444736000000000;
        return unchecked(nsec * 100);
    }
}

/// <summary>Go's <c>sync.Mutex</c> as a script can use it: Lock waits, TryLock doesn't, Unlock of an unlocked one is Go's fatal error.</summary>
internal sealed class GoMutex
{
    readonly SemaphoreSlim _sem = new(1, 1);

    public void Lock() => _sem.Wait();

    public bool TryLock() => _sem.Wait(0);

    public void Unlock()
    {
        if (_sem.CurrentCount != 0) throw new GoNetError("fatal error: sync: unlock of unlocked mutex");
        _sem.Release();
    }
}

/// <summary>
/// Go's <c>*os.fileStat</c>, the FileInfo os.Stat, Lstat and the directory readers give. On Windows it has Go's
/// exported fields (FileAttributes, the three Filetimes, the size halves, ReparseTag and the embedded sync.Mutex), which a
/// script can read and change, and Mode, Size, IsDir and ModTime are computed from them as Go does. Elsewhere it holds
/// the size, mode and modification time, all unexported in Go.
/// </summary>
internal sealed class GoFileStat
{
    public string Name = "";

    // Windows (exported in Go)
    public uint FileAttributes;
    public GoFiletime CreationTime = new();
    public GoFiletime LastAccessTime = new();
    public GoFiletime LastWriteTime = new();
    public uint FileSizeHigh;
    public uint FileSizeLow;
    public uint ReparseTag;
    public GoMutex Mutex = new();

    // Windows (unexported): GetFileType's answer
    public uint FileType;

    // elsewhere
    public bool Unix;
    public long UnixSize;
    public uint UnixMode;
    public GoInstant UnixModTime;
    /// <summary>The device and inode numbers os.SameFile compares; both 0 when they weren't asked for.</summary>
    public (ulong Device, ulong Inode) UnixFile;

    const uint FileAttributeReadonly = 0x1, FileAttributeDirectory = 0x10, FileAttributeReparsePoint = 0x400;
    const uint FileTypeChar = 2, FileTypePipe = 3;
    const uint TagSymlink = 0xA000000C, TagAfUnix = 0x80000023, TagDedup = 0x80000013;

    public bool IsReparseTagNameSurrogate => (FileAttributes & FileAttributeReparsePoint) != 0 && (ReparseTag & 0x20000000) != 0;

    public GoFileMode Mode()
    {
        if (Unix) return new GoFileMode(UnixMode);
        uint m = (FileAttributes & FileAttributeReadonly) != 0 ? 0x124u : 0x1B6u; // 0444 or 0666
        if (!IsReparseTagNameSurrogate)
        {
            if ((FileAttributes & FileAttributeDirectory) != 0) m |= GoFileMode.ModeDir | 0x49; // 0111
            switch (FileType)
            {
                case FileTypePipe: m |= GoFileMode.ModeNamedPipe; break;
                case FileTypeChar: m |= GoFileMode.ModeDevice | GoFileMode.ModeCharDevice; break;
            }
        }
        if ((FileAttributes & FileAttributeReparsePoint) != 0)
        {
            switch (ReparseTag)
            {
                case TagSymlink: m |= GoFileMode.ModeSymlink; break;
                case TagAfUnix: m |= GoFileMode.ModeSocket; break;
                case TagDedup: break;
                default: m |= GoFileMode.ModeIrregular; break;
            }
        }
        return new GoFileMode(m);
    }

    public long Size() => Unix ? UnixSize : ((long)FileSizeHigh << 32) + FileSizeLow;

    public bool IsDir() => Mode().IsDir;

    /// <summary>ModTime(): time.Unix(0, LastWriteTime.Nanoseconds()) on Windows, in the local zone.</summary>
    public GoTime ModTime()
    {
        if (Unix) return GoTime.In(UnixModTime, GoLocation.Local);
        var ns = LastWriteTime.Nanoseconds();
        var sec = Math.DivRem(ns, 1_000_000_000, out var rest);
        if (rest < 0)
        {
            sec--;
            rest += 1_000_000_000;
        }
        return GoTime.In(new GoInstant(sec, (int)rest), GoLocation.Local);
    }

    /// <summary>Sys() on Windows: a new <c>syscall.Win32FileAttributeData</c> with copies of the fields.</summary>
    public GoWin32FileAttributeData Sys() => new()
    {
        FileAttributes = FileAttributes,
        CreationTime = CreationTime.Copy(),
        LastAccessTime = LastAccessTime.Copy(),
        LastWriteTime = LastWriteTime.Copy(),
        FileSizeHigh = FileSizeHigh,
        FileSizeLow = FileSizeLow,
    };
}

/// <summary>Go's <c>syscall.Win32FileAttributeData</c>.</summary>
internal sealed class GoWin32FileAttributeData
{
    public uint FileAttributes;
    public GoFiletime CreationTime = new();
    public GoFiletime LastAccessTime = new();
    public GoFiletime LastWriteTime = new();
    public uint FileSizeHigh;
    public uint FileSizeLow;
}

/// <summary>
/// Go's <c>fs.DirEntry</c> as os.ReadDir and filepath.WalkDir give it (os.dirEntry, or fs.FileInfoToDirEntry for a
/// walk's root): Name, IsDir, Type, Info and String ("d name/", "- name").
/// </summary>
internal sealed class GoDirEntry(GoFileStat info)
{
    public GoFileStat Stat { get; } = info;

    public string Name => Stat.Name;

    public bool IsDir => Stat.IsDir();

    public GoFileMode Type => Stat.Mode().Type;

    /// <summary>fs.FormatDirEntry.</summary>
    public override string ToString()
    {
        var name = Name;
        var mode = Type.ToString();
        var sb = new StringBuilder(mode.Length + name.Length + 2);
        sb.Append(mode, 0, mode.Length - 9).Append(' ').Append(name);
        if (IsDir) sb.Append('/');
        return sb.ToString();
    }
}
