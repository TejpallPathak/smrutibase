using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace SmrutiBase;

/// <summary>
/// The Windows calls Go's os package makes, called directly so a script sees the error numbers Go sees (.NET's file
/// classes choose their own calls and turn the errors into exceptions).
/// </summary>
internal static unsafe partial class GoWin
{
    public const uint GenericRead = 0x80000000, GenericWrite = 0x40000000;
    public const uint FileShareRead = 1, FileShareWrite = 2, FileShareDelete = 4;
    public const uint CreateNew = 1, CreateAlways = 2, OpenExisting = 3, OpenAlways = 4;
    public const uint FileAttributeReadonly = 0x1, FileAttributeDirectory = 0x10, FileAttributeNormal = 0x80, FileAttributeReparsePoint = 0x400;
    public const uint FileFlagBackupSemantics = 0x02000000, FileFlagOpenReparsePoint = 0x00200000, FileFlagWriteThrough = 0x80000000;
    public const uint FileAppendData = 4, FileWriteAttributes = 0x100, FileWriteEa = 0x10, StandardRightsWrite = 0x20000, Synchronize = 0x100000;
    public const uint InvalidFileAttributes = 0xFFFFFFFF;
    public const int ErrorFileNotFound = 2, ErrorPathNotFound = 3, ErrorAccessDenied = 5, ErrorInvalidFunction = 1,
        ErrorSharingViolation = 32, ErrorHandleEof = 38, ErrorInvalidParameter = 87, ErrorBrokenPipe = 109,
        ErrorDirNotEmpty = 145, ErrorAlreadyExists = 183, ErrorNoMoreFiles = 18, ErrorNotAReparsePoint = 4390,
        ErrorInvalidName = 123, ErrorNegativeSeek = 131;
    public const uint MoveFileReplaceExisting = 1;
    public const int FileBasicInfoClass = 0, FileEndOfFileInfoClass = 6, FileAttributeTagInfoClass = 9,
        FileFullDirectoryInfoClass = 14, FileFullDirectoryRestartInfoClass = 15;
    public const uint FsctlGetReparsePoint = 0x000900A8;

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    public struct FileAttributeData
    {
        public uint FileAttributes;
        public long CreationTime;
        public long LastAccessTime;
        public long LastWriteTime;
        public uint FileSizeHigh;
        public uint FileSizeLow;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    public struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public long CreationTime;
        public long LastAccessTime;
        public long LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct FileBasicInfo
    {
        public long CreationTime;
        public long LastAccessTime;
        public long LastWriteTime;
        public long ChangeTime;
        public uint FileAttributes;
    }

    // WIN32_FIND_DATAW (only the fields used; the names follow it)
    [StructLayout(LayoutKind.Sequential, Pack = 4, CharSet = CharSet.Unicode)]
    public struct FindData
    {
        public uint FileAttributes;
        public long CreationTime;
        public long LastAccessTime;
        public long LastWriteTime;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint Reserved0;
        public uint Reserved1;
        public fixed char FileName[260];
        public fixed char AlternateFileName[14];
    }

    /// <summary>The thread's last Win32 error after a failed call.</summary>
    public static int LastError => Marshal.GetLastPInvokeError();

    // ------------------------------------------------------------------ long paths

    /// <summary>
    /// A path as these calls need it: from 248 characters on (counted with the current folder for a relative one) in the
    /// extended form, "\\?\C:\...", or Windows refuses it. Go asks Windows to take long paths in the whole process, and
    /// does this where it can't (os.addExtendedPrefix).
    /// </summary>
    internal static string Long(string path)
    {
        static bool Sep(char c) => c is '\\' or '/';
        if (path.Length >= 4 && (path.StartsWith(@"\??\", StringComparison.Ordinal) || (Sep(path[0]) && Sep(path[1]) && path[2] == '?' && Sep(path[3])))) return path;
        if (path.Length < 248 && (GoFilepath.IsAbs(path) || path.Length + 1 + GoOs.Getwd().Length < 248)) return path;
        if (path.Length == 0 || HasNul(path)) return path;
        var unc = path.Length >= 2 && Sep(path[0]) && Sep(path[1]);
        if (unc && path.Length >= 4 && path[2] == '.' && Sep(path[3])) return path; // a device
        var buffer = new char[path.Length + 1024];
        while (true)
        {
            uint n;
            fixed (char* b = buffer) n = GetFullPathName(path, (uint)buffer.Length, b, 0);
            if (n == 0) return path;
            if (n > buffer.Length)
            {
                buffer = new char[n];
                continue;
            }
            var full = new string(buffer, 0, (int)n);
            return unc ? @"\\?\UNC\" + full[2..] : @"\\?\" + full;
        }
    }

    [LibraryImport("kernel32.dll", EntryPoint = "GetFileAttributesExW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetFileAttributesExW(string name, int level, FileAttributeData* data);

    public static bool GetFileAttributesEx(string name, int level, FileAttributeData* data) => GetFileAttributesExW(Long(name), level, data);

    [LibraryImport("kernel32.dll", EntryPoint = "GetFileAttributesW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint GetFileAttributesW(string name);

    public static uint GetFileAttributes(string name) => GetFileAttributesW(Long(name));

    [LibraryImport("kernel32.dll", EntryPoint = "SetFileAttributesW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetFileAttributesW(string name, uint attributes);

    public static bool SetFileAttributes(string name, uint attributes) => SetFileAttributesW(Long(name), attributes);

    [LibraryImport("kernel32.dll", EntryPoint = "FindFirstFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint FindFirstFileW(string name, FindData* data);

    public static nint FindFirstFile(string name, FindData* data) => FindFirstFileW(Long(name), data);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool FindClose(nint find);

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFileW(string name, uint access, uint share, nint security, uint creation, uint flags, nint template);

    public static SafeFileHandle CreateFile(string name, uint access, uint share, nint security, uint creation, uint flags, nint template) =>
        CreateFileW(Long(name), access, share, security, creation, flags, template);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetFileInformationByHandle(SafeFileHandle handle, ByHandleFileInformation* info);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetFileInformationByHandleEx(SafeFileHandle handle, int infoClass, void* buffer, uint size);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool SetFileInformationByHandle(SafeFileHandle handle, int infoClass, void* buffer, uint size);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    public static partial uint GetFileType(SafeFileHandle handle);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool ReadFile(SafeFileHandle handle, byte* buffer, uint count, uint* read, nint overlapped);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool WriteFile(SafeFileHandle handle, byte* buffer, uint count, uint* written, nint overlapped);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool SetFilePointerEx(SafeFileHandle handle, long distance, long* newPosition, uint method);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool FlushFileBuffers(SafeFileHandle handle);

    [LibraryImport("kernel32.dll", EntryPoint = "CreateDirectoryW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreateDirectoryW(string name, nint security);

    public static bool CreateDirectory(string name, nint security) => CreateDirectoryW(Long(name), security);

    [LibraryImport("kernel32.dll", EntryPoint = "RemoveDirectoryW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool RemoveDirectoryW(string name);

    public static bool RemoveDirectory(string name) => RemoveDirectoryW(Long(name));

    [LibraryImport("kernel32.dll", EntryPoint = "DeleteFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeleteFileW(string name);

    public static bool DeleteFile(string name) => DeleteFileW(Long(name));

    [LibraryImport("kernel32.dll", EntryPoint = "MoveFileExW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool MoveFileExW(string from, string to, uint flags);

    public static bool MoveFileEx(string from, string to, uint flags) => MoveFileExW(Long(from), Long(to), flags);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool DeviceIoControl(SafeFileHandle handle, uint code, void* input, uint inputSize, void* output, uint outputSize, uint* returned, nint overlapped);

    [LibraryImport("kernel32.dll", EntryPoint = "GetEnvironmentStringsW")]
    public static partial char* GetEnvironmentStrings();

    [LibraryImport("kernel32.dll", EntryPoint = "FreeEnvironmentStringsW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool FreeEnvironmentStrings(char* block);

    [LibraryImport("kernel32.dll", EntryPoint = "GetFullPathNameW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    public static partial uint GetFullPathName(string name, uint size, char* buffer, nint filePart);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetProcessTimes(nint process, long* creation, long* exit, long* kernel, long* user);

    /// <summary>Go's UTF16PtrFromString check: a NUL in the name is EINVAL.</summary>
    public static bool HasNul(string s) => s.Contains('\0');

    [LibraryImport("kernel32.dll", EntryPoint = "GetCurrentDirectoryW", SetLastError = true)]
    private static partial uint GetCurrentDirectory(uint size, char* buffer);

    /// <summary>Go's syscall.Getwd: the current folder as the process was given it; null when the call fails.</summary>
    public static string? CurrentDirectory()
    {
        var size = 300u;
        while (true)
        {
            var buffer = new char[size];
            uint n;
            fixed (char* p = buffer) n = GetCurrentDirectory(size, p);
            if (n == 0) return null;
            if (n < size) return new string(buffer, 0, (int)n);
            size = n; // the length it needs, with the final zero
        }
    }

    /// <summary>Go's syscall.FullPath: GetFullPathNameW of the name.</summary>
    public static string? FullPath(string name, out int error)
    {
        error = 0;
        var buf = stackalloc char[300];
        var n = GetFullPathName(name, 300, buf, 0);
        if (n == 0)
        {
            error = LastError;
            return null;
        }
        if (n < 300) return new string(buf, 0, (int)n); // the length; when the buffer is too small, the size it needs
        var big = new char[n];
        fixed (char* p = big)
        {
            var m = GetFullPathName(name, n, p, 0);
            if (m == 0)
            {
                error = LastError;
                return null;
            }
            return new string(p, 0, (int)m);
        }
    }
}
