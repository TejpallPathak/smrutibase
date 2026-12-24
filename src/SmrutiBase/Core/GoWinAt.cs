using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using SmrutiBase.GoHttp;

namespace SmrutiBase;

/// <summary>
/// Go's <c>internal/syscall/windows</c> "at" functions (Go 1.27.5): files opened, made, deleted, renamed and linked
/// relative to a folder handle with NtCreateFile, NtOpenFile and NtSetInformationFile, which os.Root runs on. Errors
/// are Go's: NTSTATUS turned into a Windows error number with RtlNtStatusToDosErrorNoTeb, and Go's own errnos for
/// a name collision, a folder where a file was wanted, a file where a folder was wanted and a reparse point met
/// while O_NOFOLLOW_ANY is set.
/// </summary>
internal static unsafe partial class GoWinAt
{
    // the os package's flags Openat reads (syscall's invented values and windows.O_*)
    public const long ORdonly = 0, OWronly = 1, ORdwr = 2, OCreat = 0x40, OExcl = 0x80, OTrunc = 0x200, OAppend = 0x400,
        OSync = 0x1000, ODirectory = 0x4000, OCloexec = 0x80000, ONofollowAny = 0x200000000, OWriteAttrs = 0x800000000;

    public const uint OFileFlagOpenNoRecall = 0x00100000, OFileFlagOpenReparsePoint = 0x00200000, OFileFlagSessionAware = 0x00800000,
        OFileFlagPosixSemantics = 0x01000000, OFileFlagBackupSemantics = 0x02000000, OFileFlagDeleteOnClose = 0x04000000,
        OFileFlagSequentialScan = 0x08000000, OFileFlagRandomAccess = 0x10000000, OFileFlagNoBuffering = 0x20000000,
        OFileFlagOverlapped = 0x40000000, OFileFlagWriteThrough = 0x80000000;

    const uint FileFlagsMask = 0xFFF00000;
    const uint ValidFileFlagsMask = OFileFlagOpenNoRecall | OFileFlagOpenReparsePoint | OFileFlagSessionAware | OFileFlagPosixSemantics
        | OFileFlagBackupSemantics | OFileFlagDeleteOnClose | OFileFlagSequentialScan | OFileFlagRandomAccess | OFileFlagNoBuffering
        | OFileFlagOverlapped | OFileFlagWriteThrough;

    const uint FileReadData = 0x1, FileReadAttributes = 0x80, FileReadEa = 0x8, FileWriteData = 0x2, FileWriteAttributes = 0x100,
        FileWriteEa = 0x10, FileAppendData = 0x4, FileListDirectory = 0x1, Delete = 0x10000, ReadControl = 0x20000,
        Synchronize = 0x100000, StandardRightsRead = ReadControl, StandardRightsWrite = ReadControl;

    const uint FileGenericRead = StandardRightsRead | FileReadData | FileReadAttributes | FileReadEa | Synchronize;
    const uint FileGenericWrite = StandardRightsWrite | FileWriteData | FileWriteAttributes | FileWriteEa | FileAppendData | Synchronize;

    const uint FileShareRead = 1, FileShareWrite = 2, FileShareDelete = 4;
    const uint FileAttributeNormal = 0x80, FileAttributeReadonly = 0x1, FileAttributeReparsePoint = 0x400;

    const uint ObjInherit = 0x2, ObjCaseInsensitive = 0x40, ObjDontReparse = 0x1000;

    const uint FileOpen = 1, FileCreate = 2, FileOpenIf = 3;

    const uint FileDirectoryFile = 0x1, FileWriteThrough = 0x2, FileSequentialOnly = 0x4, FileNoIntermediateBuffering = 0x8,
        FileSynchronousIoNonalert = 0x20, FileNonDirectoryFile = 0x40, FileRandomAccess = 0x800, FileDeleteOnClose = 0x1000,
        FileOpenForBackupIntent = 0x4000, FileSessionAware = 0x40000, FileOpenReparsePoint = 0x200000, FileOpenNoRecall = 0x400000;

    const int StatusObjectNameCollision = unchecked((int)0xC0000035), StatusFileIsADirectory = unchecked((int)0xC00000BA),
        StatusNotADirectory = unchecked((int)0xC0000103), StatusReparsePointEncountered = unchecked((int)0xC000050B),
        StatusNotSupported = unchecked((int)0xC00000BB), StatusInvalidParameter = unchecked((int)0xC000000D),
        StatusInvalidInfoClass = unchecked((int)0xC0000003), StatusAccessDenied = unchecked((int)0xC0000022);

    const int FileDispositionInformation = 13, FileDispositionInformationEx = 64, FileRenameInformation = 10,
        FileRenameInformationEx = 65, FileLinkInformation = 11;

    const uint FileDispositionDelete = 1, FileDispositionPosixSemantics = 2, FileDispositionIgnoreReadonlyAttribute = 0x10;
    const uint FileRenameReplaceIfExists = 1, FileRenamePosixSemantics = 2;
    const int MaxPath = 260;

    [StructLayout(LayoutKind.Sequential)]
    struct UnicodeString
    {
        public ushort Length, MaximumLength;
        public char* Buffer;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct ObjectAttributes
    {
        public uint Length;
        public nint RootDirectory;
        public UnicodeString* ObjectName;
        public uint Attributes;
        public nint SecurityDescriptor, SecurityQoS;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct IoStatusBlock
    {
        public nint Status, Information;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct RenameInformationEx
    {
        public uint Flags;
        public nint RootDirectory;
        public uint FileNameLength;
        public fixed char FileName[MaxPath];
    }

    // FILE_RENAME_INFORMATION and FILE_LINK_INFORMATION have the same layout
    [StructLayout(LayoutKind.Sequential)]
    struct RenameInformation
    {
        public byte ReplaceIfExists;
        public nint RootDirectory;
        public uint FileNameLength;
        public fixed char FileName[MaxPath];
    }

    [StructLayout(LayoutKind.Sequential)]
    struct Filetime
    {
        public uint Low, High;
    }

    /// <summary>An NTSTATUS as Go's NTStatus.Errno() gives it.</summary>
    public static GoErrno StatusErrno(int status) => GoErrno.Of((int)RtlNtStatusToDosErrorNoTeb(status));

    // windows.ntCreateFileError
    static GoNetError CreateError(int status, long flag) => status switch
    {
        StatusReparsePointEncountered => GoErrno.Of(GoOs.WinELOOP),
        StatusNotADirectory when (flag & ODirectory) != 0 => GoOs.ENotDir(),
        StatusFileIsADirectory => GoErrno.Of(GoOs.WinEISDIR),
        StatusObjectNameCollision => GoErrno.Of(GoOs.WinEEXIST),
        _ => StatusErrno(status),
    };

    // NewNTUnicodeString and OBJECT_ATTRIBUTES.init: "." names the folder itself; a NUL or a name too long is EINVAL
    static void CheckName(string name)
    {
        if (name.Contains('\0') || (name.Length + 1) * 2 > 0xFFFF) throw GoOs.EInval();
    }

    static ObjectAttributes Attributes(SafeFileHandle? root, UnicodeString* objectName, char* buffer, string name)
    {
        objectName->Buffer = buffer;
        objectName->Length = (ushort)(name.Length * 2);
        objectName->MaximumLength = (ushort)(name.Length * 2 + 2);
        return new ObjectAttributes
        {
            Length = (uint)sizeof(ObjectAttributes),
            RootDirectory = root is null ? 0 : root.DangerousGetHandle(),
            ObjectName = objectName,
        };
    }

    /// <summary>windows.Openat.</summary>
    public static SafeFileHandle Openat(SafeFileHandle? dirfd, string name, long flag, uint perm)
    {
        if (name.Length == 0) throw GoErrno.Of(GoOs.WinFileNotFound);
        uint access = 0, options = 0;
        var fileFlags = (uint)flag & FileFlagsMask;
        if ((fileFlags & ~ValidFileFlagsMask) != 0) throw GoOs.ErrInvalid();
        if ((fileFlags & OFileFlagOverlapped) == 0) options |= FileSynchronousIoNonalert;
        if ((fileFlags & OFileFlagDeleteOnClose) != 0) access |= Delete;
        void SetOption(uint ntFlag, uint win32Flag)
        {
            if ((fileFlags & win32Flag) != 0) options |= ntFlag;
        }
        SetOption(FileNoIntermediateBuffering, OFileFlagNoBuffering);
        SetOption(FileWriteThrough, OFileFlagWriteThrough);
        SetOption(FileSequentialOnly, OFileFlagSequentialScan);
        SetOption(FileRandomAccess, OFileFlagRandomAccess);
        SetOption(FileOpenForBackupIntent, OFileFlagBackupSemantics);
        SetOption(FileSessionAware, OFileFlagSessionAware);
        SetOption(FileDeleteOnClose, OFileFlagDeleteOnClose);
        SetOption(FileOpenNoRecall, OFileFlagOpenNoRecall);
        SetOption(FileOpenReparsePoint, OFileFlagOpenReparsePoint);
        switch (flag & 3)
        {
            case ORdonly:
                access |= FileGenericRead;
                break;
            case OWronly:
                access |= FileGenericWrite;
                options |= FileNonDirectoryFile;
                break;
            case ORdwr:
                access |= FileGenericRead | FileGenericWrite;
                options |= FileNonDirectoryFile;
                break;
            default:
                access |= Synchronize;
                break;
        }
        if ((flag & OCreat) != 0) access |= FileGenericWrite;
        if ((fileFlags & OFileFlagNoBuffering) != 0) access &= ~FileAppendData;
        if ((flag & OAppend) != 0)
        {
            access |= FileAppendData;
            if ((flag & OTrunc) == 0) access &= ~FileWriteData;
        }
        if ((flag & ODirectory) != 0)
        {
            options |= FileDirectoryFile;
            access |= FileListDirectory;
        }
        if ((flag & OSync) != 0) options |= FileWriteThrough;
        if ((flag & OWriteAttrs) != 0) access |= FileWriteAttributes;
        access |= StandardRightsRead | FileReadAttributes | FileReadEa;
        uint attributes = 0;
        if ((flag & ONofollowAny) != 0) attributes |= ObjDontReparse;
        if ((flag & OCloexec) == 0) attributes |= ObjInherit;
        if ((fileFlags & OFileFlagPosixSemantics) == 0) attributes |= ObjCaseInsensitive;
        if (name == ".") name = "";
        CheckName(name);
        uint disposition;
        if ((flag & (OCreat | OExcl)) == (OCreat | OExcl))
        {
            disposition = FileCreate;
            options |= FileOpenReparsePoint;
        }
        else if ((flag & OCreat) != 0) disposition = FileOpenIf;
        else disposition = FileOpen;
        var fileAttrs = (perm & 0x80) == 0 ? FileAttributeReadonly : FileAttributeNormal;
        nint h = 0;
        int status;
        fixed (char* p = name)
        {
            UnicodeString us;
            var oa = Attributes(dirfd, &us, p, name);
            oa.Attributes = attributes;
            IoStatusBlock iosb;
            status = NtCreateFile(&h, Synchronize | access, &oa, &iosb, null, fileAttrs, FileShareRead | FileShareWrite | FileShareDelete,
                disposition, FileOpenForBackupIntent | options, null, 0);
            if (status == StatusInvalidParameter && (flag & ONofollowAny) != 0)
                status = OpenatFallback(name, Synchronize | access, oa, fileAttrs, disposition, FileOpenForBackupIntent | options, out h);
        }
        if (status != 0) throw CreateError(status, flag);
        var handle = new SafeFileHandle(h, true);
        if ((flag & OTrunc) != 0)
        {
            long zero = 0;
            if (!GoWin.SetFileInformationByHandle(handle, GoWin.FileEndOfFileInfoClass, &zero, 8))
            {
                var e = GoWin.LastError;
                var t = GoWin.GetFileType(handle);
                if (!(e == GoWin.ErrorInvalidParameter && t is 2 or 3))
                {
                    handle.Dispose();
                    throw GoErrno.Of(e);
                }
            }
        }
        return handle;
    }

    // windows.openatFallback: for systems without OBJ_DONT_REPARSE, one name at a time
    static int OpenatFallback(string name, uint access, ObjectAttributes attrs, uint fileAttrs, uint disposition, uint options, out nint handle)
    {
        handle = 0;
        if (attrs.RootDirectory == 0 || name == ".." || name.AsSpan().IndexOfAny("\\/:") >= 0) return StatusInvalidParameter;
        attrs.Attributes &= ~ObjDontReparse;
        nint h;
        IoStatusBlock iosb;
        var status = NtCreateFile(&h, access, &attrs, &iosb, null, fileAttrs, FileShareRead | FileShareWrite | FileShareDelete, disposition,
            (options | FileOpenReparsePoint) & ~FileDeleteOnClose, null, 0);
        if (status != 0) return status;
        var sh = new SafeFileHandle(h, true);
        if ((options & FileOpenReparsePoint) == 0)
        {
            GoWin.ByHandleFileInformation info;
            if (GoWin.GetFileInformationByHandle(sh, &info) && (info.FileAttributes & FileAttributeReparsePoint) != 0)
            {
                sh.Dispose();
                return StatusReparsePointEncountered;
            }
        }
        if ((options & FileDeleteOnClose) == 0)
        {
            sh.SetHandleAsInvalid();
            handle = h;
            return 0;
        }
        using (sh)
        {
            UnicodeString empty = default;
            attrs.RootDirectory = h;
            attrs.ObjectName = &empty;
            nint dh;
            status = NtOpenFile(&dh, access, &attrs, &iosb, FileShareRead | FileShareWrite | FileShareDelete, options | FileOpenReparsePoint);
            if (status != 0) return status;
            handle = dh;
            return 0;
        }
    }

    /// <summary>os.readReparseLinkAt: the target of a symbolic link or junction named relative to a folder.</summary>
    public static string ReadReparseLinkAt(SafeFileHandle? dirfd, string name)
    {
        CheckName(name);
        nint h;
        int status;
        fixed (char* p = name)
        {
            UnicodeString us;
            var oa = Attributes(dirfd, &us, p, name);
            IoStatusBlock iosb;
            status = NtCreateFile(&h, FileGenericRead, &oa, &iosb, null, FileAttributeNormal, FileShareRead | FileShareWrite | FileShareDelete,
                FileOpen, FileSynchronousIoNonalert | FileOpenReparsePoint, null, 0);
        }
        if (status != 0) throw StatusErrno(status);
        using var handle = new SafeFileHandle(h, true);
        return ReadLinkHandle(handle);
    }

    /// <summary>os.readReparseLinkHandle.</summary>
    public static string ReadLinkHandle(SafeFileHandle h) => GoOs.ReadReparseLink(h) ?? throw GoErrno.Of(GoOs.LastReparseError);

    /// <summary>windows.Mkdirat.</summary>
    public static void Mkdirat(SafeFileHandle? dirfd, string name)
    {
        if (name == ".") name = "";
        CheckName(name);
        nint h;
        int status;
        fixed (char* p = name)
        {
            UnicodeString us;
            var oa = Attributes(dirfd, &us, p, name);
            IoStatusBlock iosb;
            status = NtCreateFile(&h, FileGenericRead, &oa, &iosb, null, FileAttributeNormal, FileShareRead | FileShareWrite | FileShareDelete,
                FileCreate, FileDirectoryFile | FileOpenReparsePoint, null, 0);
        }
        if (status != 0) throw CreateError(status, 0);
        new SafeFileHandle(h, true).Dispose();
    }

    /// <summary>windows.Deleteat (options: 0, FILE_NON_DIRECTORY_FILE or FILE_DIRECTORY_FILE).</summary>
    public static void Deleteat(SafeFileHandle? dirfd, string name, uint options)
    {
        if (name == ".") throw GoOs.EInval();
        CheckName(name);
        nint h;
        int status;
        fixed (char* p = name)
        {
            UnicodeString us;
            var oa = Attributes(dirfd, &us, p, name);
            IoStatusBlock iosb;
            status = NtOpenFile(&h, FileReadAttributes | Delete, &oa, &iosb, FileShareDelete | FileShareRead | FileShareWrite,
                FileOpenReparsePoint | FileOpenForBackupIntent | options);
            if (status != 0)
            {
                if (status != StatusAccessDenied) throw CreateError(status, 0);
                status = NtOpenFile(&h, Delete, &oa, &iosb, FileShareDelete | FileShareRead | FileShareWrite,
                    FileOpenReparsePoint | FileOpenForBackupIntent | options);
                if (status != 0) throw CreateError(status, 0);
            }
        }
        using var handle = new SafeFileHandle(h, true);
        var flags = FileDispositionDelete | FileDispositionPosixSemantics | FileDispositionIgnoreReadonlyAttribute;
        IoStatusBlock iosb2;
        status = NtSetInformationFile(handle, &iosb2, &flags, 4, FileDispositionInformationEx);
        switch (status)
        {
            case 0:
                return;
            case StatusInvalidInfoClass or StatusInvalidParameter or StatusNotSupported:
                DeleteatFallback(handle);
                return;
            default:
                throw StatusErrno(status);
        }
    }

    // windows.deleteatFallback: clear the read-only attribute, then FILE_DISPOSITION_INFO
    static void DeleteatFallback(SafeFileHandle h)
    {
        GoWin.ByHandleFileInformation data;
        if (GoWin.GetFileInformationByHandle(h, &data) && (data.FileAttributes & FileAttributeReadonly) != 0)
        {
            using var wh = ReOpenFile(h, FileWriteAttributes, FileShareRead | FileShareWrite | FileShareDelete,
                GoWin.FileFlagOpenReparsePoint | GoWin.FileFlagBackupSemantics);
            if (wh.IsInvalid) throw GoErrno.Of(GoWin.LastError);
            var info = new GoWin.FileBasicInfo { FileAttributes = data.FileAttributes & ~FileAttributeReadonly };
            if (!GoWin.SetFileInformationByHandle(wh, GoWin.FileBasicInfoClass, &info, (uint)sizeof(GoWin.FileBasicInfo)))
                throw GoErrno.Of(GoWin.LastError);
        }
        byte delete = 1;
        if (!GoWin.SetFileInformationByHandle(h, 4 /* FileDispositionInfo */, &delete, 1)) throw GoErrno.Of(GoWin.LastError);
    }

    /// <summary>windows.Renameat.</summary>
    public static void Renameat(SafeFileHandle? olddirfd, string oldpath, SafeFileHandle? newdirfd, string newpath)
    {
        if (oldpath == ".") oldpath = "";
        CheckName(oldpath);
        nint h;
        int status;
        fixed (char* p = oldpath)
        {
            UnicodeString us;
            var oa = Attributes(olddirfd, &us, p, oldpath);
            IoStatusBlock iosb;
            status = NtOpenFile(&h, Synchronize | Delete, &oa, &iosb, FileShareDelete | FileShareRead | FileShareWrite,
                FileOpenReparsePoint | FileOpenForBackupIntent | FileSynchronousIoNonalert);
        }
        if (status != 0) throw CreateError(status, 0);
        using var handle = new SafeFileHandle(h, true);
        if (newpath.Contains('\0')) throw GoOs.EInval();
        if (newpath.Length + 1 > MaxPath) throw GoOs.EInval();
        var root = newdirfd is null ? 0 : newdirfd.DangerousGetHandle();
        var ex = new RenameInformationEx { Flags = FileRenameReplaceIfExists | FileRenamePosixSemantics, RootDirectory = root };
        for (var i = 0; i < newpath.Length; i++) ex.FileName[i] = newpath[i];
        ex.FileNameLength = (uint)(newpath.Length * 2);
        IoStatusBlock iosb2;
        status = NtSetInformationFile(handle, &iosb2, &ex, (uint)sizeof(RenameInformationEx), FileRenameInformationEx);
        if (status == 0) return;
        var info = new RenameInformation { ReplaceIfExists = 1, RootDirectory = root, FileNameLength = ex.FileNameLength };
        for (var i = 0; i < newpath.Length; i++) info.FileName[i] = newpath[i];
        status = NtSetInformationFile(handle, &iosb2, &info, (uint)sizeof(RenameInformation), FileRenameInformation);
        if (status != 0) throw StatusErrno(status);
    }

    /// <summary>windows.Linkat.</summary>
    public static void Linkat(SafeFileHandle? olddirfd, string oldpath, SafeFileHandle? newdirfd, string newpath)
    {
        if (oldpath == ".") oldpath = "";
        CheckName(oldpath);
        nint h;
        int status;
        fixed (char* p = oldpath)
        {
            UnicodeString us;
            var oa = Attributes(olddirfd, &us, p, oldpath);
            IoStatusBlock iosb;
            status = NtOpenFile(&h, Synchronize | FileWriteAttributes, &oa, &iosb, FileShareDelete | FileShareRead | FileShareWrite,
                FileOpenReparsePoint | FileOpenForBackupIntent | FileSynchronousIoNonalert);
        }
        if (status != 0) throw CreateError(status, 0);
        using var handle = new SafeFileHandle(h, true);
        if (newpath.Contains('\0') || newpath.Length + 1 > MaxPath) throw GoOs.EInval();
        var info = new RenameInformation { RootDirectory = newdirfd is null ? 0 : newdirfd.DangerousGetHandle(), FileNameLength = (uint)(newpath.Length * 2) };
        for (var i = 0; i < newpath.Length; i++) info.FileName[i] = newpath[i];
        IoStatusBlock iosb2;
        status = NtSetInformationFile(handle, &iosb2, &info, (uint)sizeof(RenameInformation), FileLinkInformation);
        if (status != 0) throw StatusErrno(status);
    }

    public const uint SymlinkatDirectory = 1, SymlinkatRelative = 2;

    /// <summary>windows.Symlinkat: with SeCreateSymbolicLinkPrivilege enabled when the process may enable it.</summary>
    public static void Symlinkat(string oldname, SafeFileHandle? newdirfd, string newname, uint flags) =>
        WithPrivilege("SeCreateSymbolicLinkPrivilege", () => SymlinkatCore(oldname, newdirfd, newname, flags));

    static void SymlinkatCore(string oldname, SafeFileHandle? newdirfd, string newname, uint flags)
    {
        if (oldname.Contains('\0')) throw GoOs.EInval();
        var options = (flags & SymlinkatDirectory) != 0 ? FileDirectoryFile : FileNonDirectoryFile;
        if (newname == ".") newname = "";
        CheckName(newname);
        nint h;
        int status;
        fixed (char* p = newname)
        {
            UnicodeString us;
            var oa = Attributes(newdirfd, &us, p, newname);
            IoStatusBlock iosb;
            status = NtCreateFile(&h, Synchronize | FileWriteAttributes | Delete, &oa, &iosb, null, FileAttributeNormal, 0, FileCreate,
                FileOpenReparsePoint | FileOpenForBackupIntent | FileSynchronousIoNonalert | options, null, 0);
        }
        if (status != 0) throw CreateError(status, 0);
        using var handle = new SafeFileHandle(h, true);
        // REPARSE_DATA_BUFFER for a symbolic link: tag, data length, reserved, the name offsets and lengths, flags, names
        const int bufferSize = 20;
        var nameBytes = oldname.Length * 2;
        var buf = new byte[bufferSize + nameBytes];
        BitConverter.TryWriteBytes(buf.AsSpan(0), 0xA000000Cu);
        BitConverter.TryWriteBytes(buf.AsSpan(4), (ushort)(buf.Length - 8));
        BitConverter.TryWriteBytes(buf.AsSpan(8), (ushort)0);
        BitConverter.TryWriteBytes(buf.AsSpan(10), (ushort)nameBytes);
        BitConverter.TryWriteBytes(buf.AsSpan(12), (ushort)0);
        BitConverter.TryWriteBytes(buf.AsSpan(14), (ushort)nameBytes);
        BitConverter.TryWriteBytes(buf.AsSpan(16), (flags & SymlinkatRelative) != 0 ? 1u : 0u);
        System.Text.Encoding.Unicode.GetBytes(oldname, buf.AsSpan(bufferSize));
        uint returned;
        bool ok;
        fixed (byte* b = buf) ok = GoWin.DeviceIoControl(handle, 0x000900A4 /* FSCTL_SET_REPARSE_POINT */, b, (uint)buf.Length, null, 0, &returned, 0);
        if (!ok)
        {
            var err = GoWin.LastError;
            byte delete = 1;
            IoStatusBlock iosb3;
            NtSetInformationFile(handle, &iosb3, &delete, 1, FileDispositionInformation);
            throw GoErrno.Of(err);
        }
    }

    // windows.withPrivilege: enable the privilege on an impersonation token of this thread for the call
    static void WithPrivilege(string privilege, Action f)
    {
        if (!ImpersonateSelf(2 /* SecurityImpersonation */))
        {
            f();
            return;
        }
        try
        {
            if (!OpenThreadToken(GetCurrentThread(), 0x8 | 0x20 /* TOKEN_QUERY | TOKEN_ADJUST_PRIVILEGES */, false, out var token))
            {
                f();
                return;
            }
            using (token)
            {
                TokenPrivileges tp;
                if (LookupPrivilegeValueW(null, privilege, &tp.Luid))
                {
                    tp.PrivilegeCount = 1;
                    tp.Attributes = 2; // SE_PRIVILEGE_ENABLED
                    AdjustTokenPrivileges(token, false, &tp, 0, null, null);
                }
                f();
            }
        }
        finally
        {
            RevertToSelf();
        }
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    struct TokenPrivileges
    {
        public uint PrivilegeCount;
        public long Luid;
        public uint Attributes;
    }

    /// <summary>syscall.SetFileTime with Go's NsecToFiletime values (zero leaves a time as it is).</summary>
    public static void SetTimes(SafeFileHandle h, long accessFiletime, long writeFiletime)
    {
        var a = new Filetime { Low = (uint)accessFiletime, High = (uint)(accessFiletime >> 32) };
        var w = new Filetime { Low = (uint)writeFiletime, High = (uint)(writeFiletime >> 32) };
        if (!SetFileTime(h, null, &a, &w)) throw GoErrno.Of(GoWin.LastError);
    }

    [LibraryImport("ntdll.dll")]
    private static partial int NtCreateFile(nint* handle, uint access, ObjectAttributes* oa, IoStatusBlock* iosb, long* allocationSize,
        uint attributes, uint share, uint disposition, uint options, void* eaBuffer, uint eaLength);

    [LibraryImport("ntdll.dll")]
    private static partial int NtOpenFile(nint* handle, uint access, ObjectAttributes* oa, IoStatusBlock* iosb, uint share, uint options);

    [LibraryImport("ntdll.dll")]
    private static partial int NtSetInformationFile(SafeFileHandle handle, IoStatusBlock* iosb, void* info, uint length, int infoClass);

    [LibraryImport("ntdll.dll")]
    private static partial uint RtlNtStatusToDosErrorNoTeb(int status);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial SafeFileHandle ReOpenFile(SafeFileHandle original, uint access, uint share, uint flags);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetFileTime(SafeFileHandle h, Filetime* creation, Filetime* access, Filetime* write);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ImpersonateSelf(int level);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool RevertToSelf();

    [LibraryImport("kernel32.dll")]
    private static partial nint GetCurrentThread();

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool OpenThreadToken(nint thread, uint access, [MarshalAs(UnmanagedType.Bool)] bool openAsSelf, out SafeFileHandle token);

    [LibraryImport("advapi32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool LookupPrivilegeValueW(string? systemName, string name, long* luid);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AdjustTokenPrivileges(SafeFileHandle token, [MarshalAs(UnmanagedType.Bool)] bool disableAll, TokenPrivileges* state,
        uint length, TokenPrivileges* previous, uint* returnLength);
}
