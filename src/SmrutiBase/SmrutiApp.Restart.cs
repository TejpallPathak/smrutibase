using System.Runtime.InteropServices;

namespace SmrutiBase;

// PocketBase's BaseApp.Restart (core/base.go): the running process replaces itself with a new start of the same
// executable, arguments and environment (execve), after OnTerminate with IsRestart set.
public sealed partial class SmrutiApp
{
    // Set by the serve command's pbGracefulShutdown handler when it stops the server for a restart: the serve command
    // then waits up to 3 seconds before it returns, so execve replaces the process before the command's end terminates
    // it (PocketBase's time.AfterFunc(3*time.Second, wg.Done)).
    internal volatile bool StoppingForRestart;

    /// <summary>
    /// Restarts the running process (PocketBase's <c>app.Restart()</c>): <see cref="OnTerminate"/> fires with
    /// <see cref="TerminateEvent.IsRestart"/> set (the serve command's handler stops the server), and its default action
    /// clears the bootstrap state and replaces the process with a new start of the same executable, with the same
    /// arguments and environment. If that fails, the app is bootstrapped again and the error is thrown. Not supported
    /// on Windows, which has no execve: it throws "restart is not supported on windows".
    /// </summary>
    public Task RestartAsync()
    {
        if (OperatingSystem.IsWindows()) return Task.FromException(new InvalidOperationException("restart is not supported on windows"));

        // Go's os.Executable
        var execPath = Environment.ProcessPath;
        if (string.IsNullOrEmpty(execPath)) return Task.FromException(new InvalidOperationException("executable path not available"));

        return _onTerminate.Trigger(new TerminateEvent { App = this, IsRestart = true }, async e =>
        {
            try { await e.App.ClearBootstrapAsync(); }
            catch (Exception ex) when (ex is not OperationCanceledException) { /* PocketBase ignores the clearing's error here */ }
            try
            {
                Execve(execPath, Environment.GetCommandLineArgs(), EnvironmentList());
            }
            finally
            {
                // execve returned, so it failed: PocketBase bootstraps again in case the process goes on
                try { await e.App.BootstrapAsync(); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Logger().Error("Failed to rebootstrap the application after failed app.Restart()", "error", ex.Message);
                }
            }
        });
    }

    // Go's os.Environ: "KEY=value" for every variable of the process.
    private static List<string> EnvironmentList()
    {
        var list = new List<string>();
        foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
            list.Add(entry.Key + "=" + entry.Value);
        return list;
    }

    // Go's syscall.Exec: execve(2) through the C library the program is linked with. On success it doesn't return; on
    // failure it throws Go's text of the error number.
    private static unsafe void Execve(string path, string[] argv, List<string> envp)
    {
        var main = NativeLibrary.GetMainProgramHandle();
        var execve = (delegate* unmanaged<byte*, byte**, byte**, int>)NativeLibrary.GetExport(main, "execve");
        var sigmask = (delegate* unmanaged<int, byte*, byte*, int>)NativeLibrary.GetExport(main, "pthread_sigmask");

        var strings = new List<IntPtr>();
        byte* Utf8(string s)
        {
            var p = (byte*)Marshal.StringToCoTaskMemUTF8(s);
            strings.Add((IntPtr)p);
            return p;
        }
        try
        {
            var pathPtr = Utf8(path);
            var args = stackalloc byte*[argv.Length + 1];
            for (var i = 0; i < argv.Length; i++) args[i] = Utf8(argv[i]);
            args[argv.Length] = null;
            var env = (byte**)NativeMemory.Alloc((nuint)(envp.Count + 1), (nuint)sizeof(byte*));
            try
            {
                for (var i = 0; i < envp.Count; i++) env[i] = Utf8(envp[i]);
                env[envp.Count] = null;

                // The new program starts with the calling thread's signal mask: clear it, as a Go thread has none
                // blocked. SIG_SETMASK is 2 on Linux and 3 on macOS; an empty set is all zero bytes on both (sigset_t
                // is 128 bytes with glibc and musl, 4 on macOS).
                var empty = stackalloc byte[128];
                new Span<byte>(empty, 128).Clear();
                _ = sigmask(OperatingSystem.IsMacOS() ? 3 : 2, empty, null);

                _ = execve(pathPtr, args, env);
                var errno = Marshal.GetLastSystemError();
                throw new GoErrnoException(GoErrnoText(errno));
            }
            finally
            {
                NativeMemory.Free(env);
            }
        }
        finally
        {
            foreach (var p in strings) Marshal.FreeCoTaskMem(p);
        }
    }

    /// <summary>A failed system call, as Go's <c>syscall.Errno</c> (its message is Go's text of the error number).</summary>
    internal sealed class GoErrnoException(string message) : InvalidOperationException(message);

    // Go's syscall.Errno.Error(): the C library's text with a lower-case first letter ("no such file or directory").
    private static string GoErrnoText(int errno)
    {
        var text = Marshal.GetPInvokeErrorMessage(errno);
        if (string.IsNullOrEmpty(text)) return "errno " + errno;
        return char.ToLowerInvariant(text[0]) + text[1..];
    }
}
