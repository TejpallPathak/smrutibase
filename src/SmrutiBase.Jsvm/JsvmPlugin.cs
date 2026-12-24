using System.Text;
using System.Text.RegularExpressions;
using SmrutiBase.Jsvm.Binds;
using SmrutiBase.Jsvm.QuickJs;
using SmrutiBase.Jsvm.Runtime;

namespace SmrutiBase.Jsvm;

/// <summary>The JavaScript plugin's settings (PocketBase's <c>jsvm.Config</c>).</summary>
public sealed class JsvmConfig
{
    /// <summary>Called for every VM after the bindings, to add a program's own globals.</summary>
    internal Action<JsRuntime>? OnInit { get; set; }

    /// <summary>Restart the app when a file in the hooks folder changes (not supported on Windows, where it prints a
    /// message instead), and print a failing hooks file's error instead of stopping.</summary>
    public bool HooksWatch { get; set; }

    /// <summary>The hooks folder; by default <c>sb_hooks</c> beside the data folder.</summary>
    public string HooksDir { get; set; } = "";

    /// <summary>The hook files' name pattern; by default <c>^.*(\.pb\.js|\.pb\.ts)$</c>.</summary>
    public string HooksFilesPattern { get; set; } = "";

    /// <summary>How many VMs to make in advance for running handlers; 0 or less makes one for every call.</summary>
    public int HooksPoolSize { get; set; }

    /// <summary>The JavaScript migrations folder; by default <c>sb_migrations</c> beside the data folder.</summary>
    public string MigrationsDir { get; set; } = "";

    public string MigrationsFilesPattern { get; set; } = "";

    /// <summary>
    /// Write a JavaScript migration for every collection change made through the API or the admin UI (PocketBase's
    /// <c>migratecmd.Config.Automigrate</c>, which its main.go sets from <c>--automigrate</c>, on by default).
    /// </summary>
    public bool Automigrate { get; set; }

    /// <summary>Where the TypeScript declarations file goes; by default the data folder.</summary>
    public string TypesDir { get; set; } = "";

    /// <summary>
    /// The settings PocketBase's main.go passes from its root flags: <c>--hooksDir</c>, <c>--hooksWatch</c>,
    /// <c>--hooksPool</c>, <c>--migrationsDir</c> and <c>--automigrate</c>, read as its <c>ParseFlags</c> reads them (unknown flags skipped,
    /// errors ignored).
    /// </summary>
    public static JsvmConfig FromCommandLine(SmrutiApp app)
    {
        var flags = app.RootFlags;
        return new JsvmConfig
        {
            HooksDir = flags.GetString("hooksDir"),
            HooksWatch = flags.GetBool("hooksWatch"),
            HooksPoolSize = (int)Math.Clamp(flags.GetInt("hooksPool"), int.MinValue, int.MaxValue),
            MigrationsDir = flags.GetString("migrationsDir"),
            Automigrate = flags.GetBool("automigrate"),
        };
    }
}

/// <summary>
/// Thrown where PocketBase's Go code panics while the plugin registers (a hooks file fails with <c>--hooksWatch</c>
/// off): the program prints <see cref="Exception.Message"/> to stderr and exits with code 2, as Go does.
/// </summary>
public sealed class JsvmPanicException : Exception
{
    internal JsvmPanicException(string message) : base(message) { }

    /// <summary>What Go prints for the panic (without its goroutine trace): "panic: ", the panic it recovered, then the new one.</summary>
    public string PanicText => Message;
}

/// <summary>
/// SmrutiBase's counterpart of PocketBase's <c>plugins/jsvm</c> (B9 phase 2): loads the <c>*.pb.js</c> files of the
/// hooks folder into a loader VM, where <c>onX(handler, ...tags)</c>, <c>routerAdd</c>, <c>routerUse</c>,
/// <c>cronAdd</c> and <c>cronRemove</c> bind handlers. A handler is kept as its source text and runs in a VM from the
/// pool each time, so it sees none of its file's variables (helpers come from <c>require(`${__hooks}/lib.js`)</c>), as
/// in PocketBase. Handlers run on the calling thread and wait for the .NET work they start (<c>e.next()</c>,
/// <c>$app.save()</c>), as goja's calls run on the calling goroutine.
/// </summary>
public sealed partial class JsvmPlugin
{
    // PocketBase's defaultScriptPath: "pb.js" in the working directory, the name of every hooks script and handler.
    static readonly string s_defaultScriptPath = InitDefaultScriptPath();

    // goja keeps its call stack on the heap, so a PocketBase hook can recurse more than 100,000 levels. QuickJS-ng
    // recurses on the thread's own stack: JavaScript here may use all of it but the reserve JsVm keeps for .NET, and the
    // threads are made big enough for deep recursion (16 MB, set by build/SmrutiBase.Jsvm.targets). The cap only applies where a thread's stack can't be read.
    static readonly JsVmOptions s_vmOptions = new() { MaxStackSize = 1 << 30 };

    static string InitDefaultScriptPath()
    {
        try
        {
            return GoFilepath.Join(Directory.GetCurrentDirectory(), "pb.js");
        }
        catch (Exception ex)
        {
            ColorPrint(Yellow, "Failed to retrieve the current working directory: " + ex.Message);
            return "pb.js";
        }
    }

    internal static string DefaultScriptPath => s_defaultScriptPath;

    readonly SmrutiApp _app;
    readonly JsvmConfig _config;

    JsvmPlugin(SmrutiApp app, JsvmConfig config)
    {
        _app = app;
        _config = config;
    }

    /// <summary>The pool that runs handlers, once hooks are loaded (null when the hooks folder has no hook files).</summary>
    internal VmPool? Executors { get; private set; }

    /// <summary>
    /// Registers the plugin (PocketBase's <c>jsvm.MustRegister</c>): fills the defaults, then loads the hooks folder's
    /// files, which bind their handlers on <paramref name="app"/>. Call it before <see cref="SmrutiApp.StartAsync"/>.
    /// Throws <see cref="JsvmPanicException"/> where PocketBase panics.
    /// </summary>
    public static JsvmPlugin MustRegister(SmrutiApp app, JsvmConfig config)
    {
        CoreBinds.Init();
        // PocketBase's main.go declares these flags with the plugin; the library accepts them without it.
        app.DescribeRootFlag("hooksDir", "the directory with the JS app hooks (default \"sb_hooks\" beside the data directory)");
        app.DescribeRootFlag("hooksWatch", "auto restart the app on sb_hooks file change; it has no effect on Windows");
        app.DescribeRootFlag("hooksPool", "the total prewarmed JavaScript runtimes for the JS app hooks execution");
        app.DescribeRootFlag("migrationsDir", "the directory with the user defined migrations \n(default \"sb_migrations\" beside the data directory)");
        app.DescribeRootFlag("automigrate", "enable/disable auto migrations");
        app.MigrationsTemplateLang = "js"; // PocketBase's main.go registers migratecmd with TemplateLangJS
        var p = new JsvmPlugin(app, config);
        if (config.HooksDir.Length == 0) config.HooksDir = GoFilepath.Join(app.DataDir, "../sb_hooks");
        if (config.MigrationsDir.Length == 0) config.MigrationsDir = GoFilepath.Join(app.DataDir, "../sb_migrations");
        if (config.HooksFilesPattern.Length == 0) config.HooksFilesPattern = @"^.*(\.pb\.js|\.pb\.ts)$";
        if (config.MigrationsFilesPattern.Length == 0) config.MigrationsFilesPattern = @"^.*(\.js|\.ts)$";
        if (config.TypesDir.Length == 0) config.TypesDir = app.DataDir;
        app.OnBootstrap().BindFunc(async e =>
        {
            await e.Next();
            try
            {
                p.RefreshTypesFile(); // the latest declarations for the user's editor
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                ColorPrint(Yellow, "Unable to refresh app types file: " + ex.Message);
            }
        });
        try
        {
            p.RegisterMigrations();
        }
        catch (Exception ex)
        {
            throw new JsvmPanicException("panic: " + GoIndent("registerMigrations: " + ErrorText(ex)));
        }
        try
        {
            p.RegisterHooks();
        }
        catch (JsvmPanicException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new JsvmPanicException("panic: " + GoIndent("registerHooks: " + ErrorText(ex)));
        }
        // after the hooks files, as PocketBase's main.go registers migratecmd after jsvm
        if (config.Automigrate) MigrateCli.BindAutomigrate(app, config.MigrationsDir);
        return p;
    }

    // ---- loading the hooks --------------------------------------------------------------------------------------

    void RegisterHooks()
    {
        var files = FilesContent(_config.HooksDir, _config.HooksFilesPattern);

        foreach (var (name, content) in files)
        {
            if (content.Length > 0) continue;
            try
            {
                PrependTypesReference(name);
            }
            catch (Exception ex)
            {
                ColorPrint(Yellow, "Unable to prepend the types reference: " + ex.Message);
            }
        }

        if (_config.HooksWatch)
        {
            try
            {
                WatchHooks();
            }
            catch (Exception ex)
            {
                ColorPrint(Yellow, "Unable to init hooks watcher: " + ex.Message);
            }
        }

        if (files.Count == 0) return; // no entry files: no VMs are needed

        var absHooksDir = GoFilepath.Abs(_config.HooksDir);

        // Shared by every VM: the require registry with the core modules.
        var requireRegistry = new RequireRegistry();
        NodeModules.Register(requireRegistry);
        var templateRegistry = new TemplateRegistry(); // $template, one for all the hooks VMs as in PocketBase

        void SharedBinds(JsRuntime rt)
        {
            requireRegistry.Enable(rt);
            NodeModules.Enable(rt);
            CoreBinds.Bind(rt, _app, absHooksDir, templateRegistry);
            _config.OnInit?.Invoke(rt);
        }

        var executors = new VmPool(_config.HooksPoolSize, () =>
        {
            var rt = new JsRuntime(s_vmOptions);
            SharedBinds(rt);
            return rt;
        });
        Executors = executors;

        var loader = new JsRuntime(s_vmOptions) { Shared = true };
        try
        {
            SharedBinds(loader);
            HooksBinds(loader, executors);
            CronBinds(loader, executors);
            RouterBinds(loader, executors);

            foreach (var (file, content) in files)
            {
                if (RunScript(loader, content) is { } failed)
                {
                    var (ex, text) = failed;
                    var message = "failed to execute " + file + ":\n - " + text;
                    if (_config.HooksWatch) ColorPrint(Red, message);
                    // Go prints the panic it recovered (the script's error, or a native function's panic, which goja
                    // recovers and panics again), then the new one.
                    else throw new JsvmPanicException("panic: " + GoIndent(text) + (ex is JsPanic ? " [recovered, repanicked]" : " [recovered]") + "\n\tpanic: " + GoIndent(message));
                }
            }
        }
        finally
        {
            // the console commands of the hooks files run their functions in this VM
            if (!loader.HasKept) loader.Dispose();
        }
    }

    /// <summary>
    /// goja's RunScript of a whole file: compile, then run. On failure, the error and its text as goja gives it: its
    /// Runtime.compile throws the compiler's error as a SyntaxError whose message is the compiler's whole text, so the
    /// name is written twice ("SyntaxError: SyntaxError: file: Line 3:1 message").
    /// </summary>
    static (Exception Error, string Text)? RunScript(JsRuntime rt, byte[] content)
    {
        var compiling = true;
        try
        {
            var bytecode = rt.Vm.Compile(Encoding.UTF8.GetString(content), s_defaultScriptPath, strict: false);
            compiling = false;
            try
            {
                rt.Vm.Free(rt.Vm.RunCompiled(bytecode));
            }
            finally
            {
                rt.Vm.Free(bytecode);
            }
            return null;
        }
        catch (Exception ex)
        {
            return (ex, compiling && ex is JsException { CompileError: true } ? "SyntaxError: " + ErrorText(ex) : ErrorText(ex));
        }
    }

    // Go's printpanicval: the lines of a panic value after its first are indented with a tab.
    static string GoIndent(string text) => text.Replace("\n", "\n\t");

    /// <summary>An error's text as PocketBase prints it (%v of the Go error, or of goja's exception).</summary>
    internal static string ErrorText(Exception ex) => ex switch
    {
        JsException js => js.GojaText,
        _ => ex.Message,
    };

    /// <summary>
    /// PocketBase's filesContent: the files directly in <paramref name="dirPath"/> whose names match the pattern, by
    /// name (PocketBase reads them into a Go map, so its order is random; here it is the names' order). A missing
    /// folder gives none.
    /// </summary>
    internal static List<(string Name, byte[] Content)> FilesContent(string dirPath, string pattern)
    {
        if (!Directory.Exists(dirPath))
        {
            if (File.Exists(dirPath)) throw new IOException("readdirent " + dirPath + ": not a directory");
            return [];
        }
        // regexp.Compile: Go's syntax, and its error text when the pattern is invalid
        var exp = pattern.Length > 0 ? SmrutiBase.GoRegexp.GoRegex.Compile(pattern) : null;
        var result = new List<(string, byte[])>();
        foreach (var entry in new DirectoryInfo(dirPath).EnumerateFileSystemInfos().OrderBy(e => e.Name, StringComparer.Ordinal))
        {
            if (entry is DirectoryInfo || (exp is not null && !exp.IsMatch(entry.Name))) continue;
            result.Add((entry.Name, File.ReadAllBytes(Path.Combine(dirPath, entry.Name))));
        }
        return result;
    }

    // ---- running handlers ---------------------------------------------------------------------------------------

    /// <summary>
    /// Runs a compiled handler with <c>__args</c> set to [<paramref name="e"/>] (and <c>$app</c> to the event's app
    /// when <paramref name="setApp"/> is given), then restores both, as PocketBase's executors do. A thrown error comes
    /// back as the .NET exception it carries; a returned error value is the handler's error.
    /// </summary>
    internal static void RunHandler(VmPool executors, JsProgram program, HookEvent e, SmrutiApp? setApp, SmrutiApp logTo)
    {
        executors.Run(rt =>
        {
            var vm = rt.Vm;
            var oldApp = rt.GetGlobal("$app");
            try
            {
                if (setApp is not null) rt.SetGlobal("$app", setApp);
                var args = vm.NewArray();
                vm.SetIndex(args, 0, vm.ToJs(e));
                rt.SetGlobal("__args", args);
                JSValue res;
                try
                {
                    res = rt.Run(program);
                }
                catch (Exception ex)
                {
                    // An error the handler didn't catch (one of e.next(), say) is the script's to handle, as in
                    // PocketBase, which prints nothing for it.
                    ScriptException.MarkPassedThrough(ex);
                    throw;
                }
                finally
                {
                    rt.SetGlobal("__args", JSValue.Undefined);
                    rt.SetGlobal("$app", vm.Dup(oldApp));
                }
                try
                {
                    CheckValueForError(rt, logTo, res);
                }
                finally
                {
                    vm.Free(res);
                }
            }
            finally
            {
                vm.Free(oldApp);
            }
            return 0;
        });
    }

    // PocketBase's checkGojaValueForError: a returned error is the handler's error; a returned Promise is logged as a
    // misuse, and a promise that settled with an error value gives that error.
    static void CheckValueForError(JsRuntime rt, SmrutiApp app, JSValue value)
    {
        var vm = rt.Vm;
        if (vm.GetHost(value) is Exception error) throw error;
        if (!vm.IsPromise(value)) return;
        app.Logger().Warn("the handler must a non-async function and not return a Promise");
        if (vm.PromiseState(value) is not (1 or 2)) return;
        var result = vm.PromiseResult(value);
        try
        {
            if (vm.GetHost(result) is Exception promiseError) throw promiseError;
        }
        finally
        {
            vm.Free(result);
        }
    }

    /// <summary>Compiles a handler program once in the loader, so a syntax error fails the hooks file (goja's MustCompile).</summary>
    static JsProgram Compile(JsRuntime loader, string source)
    {
        var program = new JsProgram(source, s_defaultScriptPath, true);
        try
        {
            loader.Vm.Free(loader.Vm.Compile(program.Source, program.FileName, program.Strict));
        }
        catch (JsException ex)
        {
            throw new JsPanic(ex.GojaText);
        }
        return program;
    }

    /// <summary>
    /// A Go panic inside a loader function: it ends the hooks file, and JavaScript can't catch it. In a handler (cronAdd
    /// with a bad expression) the pbPanicRecover middleware answers it with a 500.
    /// </summary>
    internal sealed class JsPanic(string message) : GoPanicException(message);

    // Runs a loader function's body; a panic is thrown uncatchable, any other error as a Go error.
    static JSValue Loader(JsVm vm, Func<JSValue> body)
    {
        try
        {
            return body();
        }
        catch (JsPanic panic)
        {
            return vm.ThrowPanic(panic);
        }
    }

    delegate JSValue LoaderBody(JsVm vm, ReadOnlySpan<JSValue> args);

    // The same, for a body that reads the call's arguments.
    static JSValue Loader(JsVm vm, ReadOnlySpan<JSValue> args, LoaderBody body)
    {
        try
        {
            return body(vm, args);
        }
        catch (JsPanic panic)
        {
            return vm.ThrowPanic(panic);
        }
    }

    // ---- printing -----------------------------------------------------------------------------------------------

    const string Yellow = "\u001b[33m", Red = "\u001b[31m";

    /// <summary>fatih/color's Yellow and Red: to stdout with a new line added, coloured only on a terminal.</summary>
    internal static void ColorPrint(string color, string text)
    {
        if (!text.EndsWith('\n')) text += "\n";
        ColorWrite(color, text);
    }

    /// <summary>
    /// fatih/color's <c>Red("text:", err)</c>, a format with no verb for its argument: the new line goes after the
    /// format, then Go's fmt adds "%!(EXTRA type=value)" with no new line after it.
    /// </summary>
    internal static void ColorPrintExtra(string color, string format, Exception error)
    {
        var type = error is SmrutiApp.GoErrnoException ? "syscall.Errno" : "*errors.errorString";
        ColorWrite(color, format + "\n%!(EXTRA " + type + "=" + error.Message + ")");
    }

    static void ColorWrite(string color, string text)
    {
        var useColor = !Console.IsOutputRedirected && Environment.GetEnvironmentVariable("TERM") != "dumb"
            && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("NO_COLOR"));
        Console.Out.Write(useColor ? color + text + "\u001b[0m" : text);
    }
}
