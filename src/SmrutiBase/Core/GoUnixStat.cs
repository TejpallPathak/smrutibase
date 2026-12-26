using System.Runtime.InteropServices;

namespace SmrutiBase;

/// <summary>
/// The parts of stat(2) that .NET's file API leaves out on Linux and macOS: a folder's size, and the device and inode
/// numbers Go's os.SameFile compares. Linux is asked with the statx system call, whose structure is the same on every
/// CPU, through the C library's syscall function: older musl versions have no statx function of their own. The functions
/// are looked up in the program itself, as SmrutiApp.Restart does with execve.
/// </summary>
internal static unsafe class GoUnixStat
{
    /// <summary>The number of Linux's statx call on this CPU, 0 when it isn't known.</summary>
    internal static readonly long Statx = RuntimeInformation.ProcessArchitecture switch
    {
        Architecture.X64 => 332,
        Architecture.Arm64 or Architecture.RiscV64 or Architecture.LoongArch64 => 291,
        _ => 0,
    };

    private static readonly nint s_function = Find();

    private static nint Find()
    {
        // Intel Macs keep the function with 32-bit inode numbers under the plain name
        var name = OperatingSystem.IsLinux() && Statx != 0 ? "syscall"
            : !OperatingSystem.IsMacOS() ? null
            : RuntimeInformation.ProcessArchitecture == Architecture.X64 ? "stat$INODE64" : "stat";
        return name is not null && NativeLibrary.TryGetExport(NativeLibrary.GetMainProgramHandle(), name, out var f) ? f : 0;
    }

    /// <summary>The device, inode and size of what <paramref name="path"/> leads to; false when the system gives none.</summary>
    public static bool TryGet(string path, out (ulong Device, ulong Inode) file, out long size)
    {
        file = default;
        size = 0;
        if (s_function == 0) return false;
        var name = Marshal.StringToCoTaskMemUTF8(path);
        try
        {
            // struct statx is 256 bytes, macOS's struct stat 144
            var buffer = stackalloc byte[256];
            new Span<byte>(buffer, 256).Clear();
            if (OperatingSystem.IsMacOS())
            {
                if (((delegate* unmanaged<byte*, byte*, int>)s_function)((byte*)name, buffer) != 0) return false;
                file = (*(uint*)buffer, *(ulong*)(buffer + 8));
                size = *(long*)(buffer + 96);
                return true;
            }
            const long atCurrentFolder = -100, inodeAndSize = 0x100 | 0x200;
            var statx = (delegate* unmanaged<long, long, byte*, long, long, byte*, long>)s_function;
            if (statx(Statx, atCurrentFolder, (byte*)name, 0, inodeAndSize, buffer) != 0) return false;
            file = (((ulong)*(uint*)(buffer + 136) << 32) | *(uint*)(buffer + 140), *(ulong*)(buffer + 32));
            size = *(long*)(buffer + 40);
            return true;
        }
        finally
        {
            Marshal.FreeCoTaskMem(name);
        }
    }
}
