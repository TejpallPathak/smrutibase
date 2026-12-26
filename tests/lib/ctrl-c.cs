// Stops a console program on Windows the way a user does in its terminal, with Ctrl+C or Ctrl+Break.
//   start <exe> [args...]   starts the program in a hidden console of its own, with Ctrl+C handling switched on (a
//                           process inherits "ignore Ctrl+C" from the one that started it), and prints its process id
//   send <pid> c|break      leaves this program's console, attaches to the target's, ignores both events itself (a
//                           handler that returns TRUE; the "ignore" flag covers only Ctrl+C) and raises CTRL_C_EVENT or
//                           CTRL_BREAK_EVENT for the processes on that console
// tests/probe/terminate-probe.mjs uses both.
// Usage: dotnet run tests/lib/ctrl-c.cs -- start <exe> [args...] | send <pid> c|break (the probe builds a copy first)
using System.Runtime.InteropServices;
using System.Text;

if (args is ["start", var exe, .. var rest])
{
    // Clear the inherited "ignore Ctrl+C" flag; the new process gets this process's flag.
    SetConsoleCtrlHandler(IntPtr.Zero, false);
    var commandLine = new StringBuilder(Quote(exe));
    foreach (var a in rest) commandLine.Append(' ').Append(Quote(a));
    var si = new STARTUPINFOW { cb = Marshal.SizeOf<STARTUPINFOW>(), dwFlags = 0x1 /* STARTF_USESHOWWINDOW */, wShowWindow = 0 /* SW_HIDE */ };
    if (!CreateProcessW(null, commandLine, IntPtr.Zero, IntPtr.Zero, false, 0x10 /* CREATE_NEW_CONSOLE */ | 0x400 /* CREATE_UNICODE_ENVIRONMENT */,
            IntPtr.Zero, null, ref si, out var pi))
    {
        Console.Error.WriteLine($"CreateProcess failed: error {Marshal.GetLastPInvokeError()}");
        return 1;
    }
    CloseHandle(pi.hThread);
    CloseHandle(pi.hProcess);
    Console.WriteLine(pi.dwProcessId);
    return 0;
}

if (args is ["send", var target, var which and ("c" or "break")] && uint.TryParse(target, out var pid))
{
    FreeConsole();
    // On a busy machine the new console isn't ready yet when the program in it already answers.
    for (var tries = 1; !AttachConsole(pid); tries++)
    {
        if (tries == 100)
        {
            Console.Error.WriteLine($"AttachConsole({pid}) failed: error {Marshal.GetLastPInvokeError()}");
            return 1;
        }
        Thread.Sleep(100);
    }
    ConsoleCtrlHandler ignore = _ => true;
    SetConsoleCtrlRoutine(ignore, true);
    if (!GenerateConsoleCtrlEvent(which == "c" ? 0u /* CTRL_C_EVENT */ : 1u /* CTRL_BREAK_EVENT */, 0))
    {
        Console.Error.WriteLine($"GenerateConsoleCtrlEvent failed: error {Marshal.GetLastPInvokeError()}");
        return 1;
    }
    // The event reaches each process on a thread of its own; stay attached until it has gone out.
    Thread.Sleep(500);
    FreeConsole();
    GC.KeepAlive(ignore);
    return 0;
}

Console.Error.WriteLine("usage: dotnet run tests/lib/ctrl-c.cs -- start <exe> [args...] | send <pid> c|break");
return 2;

// The Windows command-line quoting that CommandLineToArgvW and the C runtime undo.
static string Quote(string arg)
{
    if (arg.Length > 0 && arg.IndexOfAny([' ', '\t', '\n', '\v', '"']) < 0) return arg;
    var sb = new StringBuilder("\"");
    for (var i = 0; i < arg.Length; i++)
    {
        var slashes = 0;
        while (i < arg.Length && arg[i] == '\\') { slashes++; i++; }
        if (i == arg.Length) { sb.Append('\\', slashes * 2); break; }
        if (arg[i] == '"') sb.Append('\\', slashes * 2 + 1).Append('"');
        else sb.Append('\\', slashes).Append(arg[i]);
    }
    return sb.Append('"').ToString();
}

[DllImport("kernel32.dll", SetLastError = true)]
static extern bool FreeConsole();

[DllImport("kernel32.dll", SetLastError = true)]
static extern bool AttachConsole(uint processId);

[DllImport("kernel32.dll", SetLastError = true)]
static extern bool SetConsoleCtrlHandler(IntPtr handler, bool add);

[DllImport("kernel32.dll", SetLastError = true, EntryPoint = "SetConsoleCtrlHandler")]
static extern bool SetConsoleCtrlRoutine(ConsoleCtrlHandler handler, bool add);

[DllImport("kernel32.dll", SetLastError = true)]
static extern bool GenerateConsoleCtrlEvent(uint ctrlEvent, uint processGroupId);

[DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
static extern bool CreateProcessW(string? applicationName, StringBuilder commandLine, IntPtr processAttributes, IntPtr threadAttributes,
    bool inheritHandles, uint creationFlags, IntPtr environment, string? currentDirectory, ref STARTUPINFOW startupInfo,
    out PROCESS_INFORMATION processInformation);

[DllImport("kernel32.dll", SetLastError = true)]
static extern bool CloseHandle(IntPtr handle);

delegate bool ConsoleCtrlHandler(uint ctrlType);

[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
struct STARTUPINFOW
{
    public int cb;
    public string? lpReserved;
    public string? lpDesktop;
    public string? lpTitle;
    public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
    public short wShowWindow, cbReserved2;
    public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
}

[StructLayout(LayoutKind.Sequential)]
struct PROCESS_INFORMATION
{
    public IntPtr hProcess, hThread;
    public uint dwProcessId, dwThreadId;
}
