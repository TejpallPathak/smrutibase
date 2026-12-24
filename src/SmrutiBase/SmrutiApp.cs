using System.Globalization;

namespace SmrutiBase;

/// <summary>
/// The SmrutiBase application: its command line (<c>serve</c>, <c>superuser</c>, <c>migrate</c>) and the server. A program built on the
/// library starts it the way PocketBase's Go programs call <c>app.Start()</c>:
/// <code>return await new SmrutiApp(args).StartAsync();</code>
/// </summary>
/// <remarks>
/// The command line is PocketBase's (cobra and pflag, ported in <c>Core/GoCli.cs</c> and <c>Core/GoFlags.cs</c>): flags
/// as "--name=value" or "--name value", anywhere among the arguments; <c>smrutibase --help</c> lists the commands and
/// flags. Without the JavaScript plugin its flags are accepted and have no effect; <c>serve --https</c> and domain
/// arguments to <c>serve</c> are refused with an error.
/// </remarks>
public sealed partial class SmrutiApp
{
    private readonly string[] args;
    private readonly GoCommand rootCmd;

    /// <summary>The program's root command (PocketBase's RootCmd), to which the JavaScript plugin lets scripts add commands.</summary>
    internal GoCommand RootCmd => rootCmd;

    // The --migrationsDir that "migrate create" writes to (empty: beside the data folder). PocketBase's migratecmd plugin
    // takes it when it is registered, after main.go's own parse of the root flags.
    private readonly string migrationsDir;

    /// <summary>
    /// The language of the files <c>migrate create</c> writes: "cs" (C#), or "js" once the JavaScript plugin is
    /// registered (PocketBase's migratecmd <c>TemplateLang</c>, which its main.go sets to JavaScript).
    /// </summary>
    internal string MigrationsTemplateLang { get; set; } = "cs";

    /// <summary>
    /// The root flags as PocketBase's main.go parses them before it registers its plugins (unknown flags skipped,
    /// errors ignored): the JavaScript plugin takes <c>--hooksDir</c>, <c>--hooksWatch</c>, <c>--hooksPool</c> and
    /// <c>--migrationsDir</c> from here.
    /// </summary>
    internal GoFlagSet RootFlagValues { get; }

    /// <summary>
    /// A new app for these command-line arguments. As PocketBase's <c>New</c>, it reads <c>--dir</c> (and
    /// <c>--encryptionEnv</c>) at once, so <see cref="DataDir"/> is known before <see cref="StartAsync"/>. Bind hooks on it,
    /// then call <see cref="StartAsync"/>.
    /// </summary>
    public SmrutiApp(string[] args)
    {
        this.args = args;
        RegisterSystemHooks();
        rootCmd = BuildCommands();

        // PocketBase's eagerParseFlags: its own four root flags, unknown ones skipped, errors ignored (the parse stops at
        // the first one, keeping what came before it).
        var eager = ParseRootFlags(RootFlags().Take(4));
        DataDir = eager.Get("dir");
        EncryptionEnv = eager.Get("encryptionEnv");
        isDev = eager.GetBool("dev");
        // PocketBase's NewBaseApp: a timeout of 0 or less is the default 30 seconds.
        var timeout = eager.GetInt("queryTimeout");
        QueryTimeout = TimeSpan.FromSeconds(timeout > 0 && timeout <= int.MaxValue ? timeout : DefaultQueryTimeoutSeconds);
        // main.go's ParseFlags after adding its plugin flags, errors ignored too.
        RootFlagValues = ParseRootFlags(RootFlags());
        migrationsDir = RootFlagValues.Get("migrationsDir");
    }

    /// <summary>
    /// Replaces a root flag's help text: a plugin that gives a flag its meaning (the JavaScript hooks) describes it, as
    /// PocketBase's main.go declares the flags of the plugins it registers.
    /// </summary>
    internal void DescribeRootFlag(string name, string usage)
    {
        var i = rootCmd.PersistentFlags.FindIndex(f => f.Name == name);
        if (i >= 0) rootCmd.PersistentFlags[i] = rootCmd.PersistentFlags[i] with { Usage = usage };
    }

    private GoFlagSet ParseRootFlags(IEnumerable<GoFlagSet.Flag> flags)
    {
        var set = new GoFlagSet { IgnoreUnknown = true };
        foreach (var f in flags) set.Add(f);
        try { set.Parse(args); }
        catch (Exception ex) when (ex is GoFlagException or GoFlagHelpException) { /* the full parse reports it */ }
        return set;
    }

    private const int DefaultQueryTimeoutSeconds = 30;

    /// <summary>The email of the superuser the installer makes when there is none (PocketBase's <c>core.DefaultInstallerEmail</c>).</summary>
    public const string DefaultInstallerEmail = "__pbinstaller@example.com";
    private readonly bool isDev;

    /// <summary>
    /// Whether the app is in dev mode (<c>--dev</c>, PocketBase's <c>IsDev()</c>): every log entry, SQL statement and
    /// sent email is printed to the console, the admin UI is sent without cache headers, and the OTP request limit is off.
    /// </summary>
    public bool IsDev() => isDev;

    /// <summary>
    /// The time limit of a read query (<c>--queryTimeout</c> in seconds, 30 by default; PocketBase's query timeout).
    /// A query that runs longer is stopped with "context deadline exceeded".
    /// </summary>
    internal TimeSpan QueryTimeout { get; }

    /// <summary>
    /// The name of the environment variable given with <c>--encryptionEnv</c>. When it holds a key (32 characters), the
    /// stored settings, with the SMTP password and the S3 secrets, are encrypted with it, as PocketBase does.
    /// </summary>
    public string EncryptionEnv { get; private set; } = "";

    /// <summary>Runs the command given on the command line; returns the process exit code.</summary>
    public async Task<int> StartAsync()
    {
        // Redirected output is UTF-8 on every OS, as Go writes it (Windows would otherwise use the console code page
        // and turn the "├─" tree lines into "?").
        if (Console.IsOutputRedirected) Console.SetOut(new StreamWriter(Console.OpenStandardOutput(), new System.Text.UTF8Encoding(false)) { AutoFlush = true });
        if (Console.IsErrorRedirected) Console.SetError(new StreamWriter(Console.OpenStandardError(), new System.Text.UTF8Encoding(false)) { AutoFlush = true });
        // Go ends its lines with "\n" on every OS (.NET's WriteLine writes "\r\n" on Windows).
        Console.Out.NewLine = "\n";
        Console.Error.NewLine = "\n";

        // PocketBase's Execute: bootstrap (not for an unknown command, nor with a help or version flag), run the command
        // until it ends or the process gets SIGINT or SIGTERM, then OnTerminate, whose default action clears the bootstrap
        // state.
        if (!SkipBootstrap())
        {
            try { await BootstrapAsync(); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogFatal(ex.Message);
                return 1;
            }
        }

        var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnSignal(System.Runtime.InteropServices.PosixSignalContext c)
        {
            c.Cancel = true;
            signal.TrySetResult();
        }
        using var sigint = System.Runtime.InteropServices.PosixSignalRegistration.Create(System.Runtime.InteropServices.PosixSignal.SIGINT, OnSignal);
        using var sigterm = System.Runtime.InteropServices.PosixSignalRegistration.Create(System.Runtime.InteropServices.PosixSignal.SIGTERM, OnSignal);
        // On Windows, Go turns Ctrl+Break into SIGINT and closing the console window into SIGTERM; .NET reports them as
        // SIGQUIT and SIGHUP.
        using var sigquit = OperatingSystem.IsWindows() ? System.Runtime.InteropServices.PosixSignalRegistration.Create(System.Runtime.InteropServices.PosixSignal.SIGQUIT, OnSignal) : null;
        using var sighup = OperatingSystem.IsWindows() ? System.Runtime.InteropServices.PosixSignalRegistration.Create(System.Runtime.InteropServices.PosixSignal.SIGHUP, OnSignal) : null;

        var run = rootCmd.ExecuteAsync(args);
        await Task.WhenAny(run, signal.Task);
        // The command's error goes to OnTerminate's default action, which returns it (with any error from clearing the
        // bootstrap), so a handler's e.Next() throws it too; Go's log.Fatal prints it in main.
        var failed = run.IsFaulted ? run.Exception!.InnerException : null;
        try { await TerminateAsync(failed); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // a panic was printed by PocketBase's SafeWrap where it happened
            if (failed is GoCommandPanicException) Console.Error.Write("[SafeWrap] recovered from panic: " + failed.Message + "\n");
            else LogFatal(ex.Message);
            return 1;
        }
        return 0;
    }

    // PocketBase's skipBootstrap: already bootstrapped, an unknown command, or an exact -h, --help, -v or --version that
    // the command doesn't define as a flag of its own (cobra adds the help and version flags only when it runs one).
    private bool SkipBootstrap()
    {
        if (IsBootstrapped()) return true;
        GoCommand cmd;
        try { cmd = rootCmd.Find(args).Command; }
        catch (GoCommandException) { return true; }
        var flags = cmd.Flags();
        foreach (var arg in args)
        {
            if (arg is not ("-h" or "--help" or "-v" or "--version")) continue;
            var trimmed = arg.TrimStart('-');
            if (trimmed.Length > 1 ? !flags.Knows(trimmed) : !flags.KnowsShorthand(trimmed[0])) return true;
        }
        return false;
    }

    /// <summary>A command's error (cobra's RunE result in PocketBase), printed after OnTerminate with Go's log prefix.</summary>
    internal sealed class CommandException(string message) : Exception(message);

    // Go's log.Fatal in PocketBase's main: the log prefix, the message, and a new line unless it ends with one.
    private static void LogFatal(string message) => Console.Error.Write(GoLogTime() + " " + message + (message.EndsWith('\n') ? "" : "\n"));

    /// <summary>The program's name in cobra's messages: the base name of the path it was started with, as Go's os.Args[0].</summary>
    internal static string ExecutableName() => Path.GetFileName(Environment.GetCommandLineArgs()[0]);

    /// <summary>Go's log prefix: "2006/01/02 15:04:05", local time.</summary>
    internal static string GoLogTime() => DateTime.Now.ToString("yyyy/MM/dd HH:mm:ss", CultureInfo.InvariantCulture);

    /// <summary>
    /// The version printed by <c>--version</c>: the program's informational version (its <c>Version</c> property) without
    /// the build metadata after "+", or PocketBase's "(untracked)" when it has none.
    /// </summary>
    internal static string AppVersion()
    {
        var v = System.Reflection.CustomAttributeExtensions.GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>(
            System.Reflection.Assembly.GetEntryAssembly() ?? typeof(SmrutiApp).Assembly)?.InformationalVersion;
        if (string.IsNullOrEmpty(v)) return "(untracked)";
        var plus = v.IndexOf('+');
        return plus < 0 ? v : v[..plus];
    }

    // The root command's persistent flags: PocketBase's own four first (its eager parse reads only those), then the ones
    // its main.go adds.
    private static List<GoFlagSet.Flag> RootFlags()
    {
        const GoFlagSet.Kind String = GoFlagSet.Kind.String, Bool = GoFlagSet.Kind.Bool, Int = GoFlagSet.Kind.Int;
        // Programs without the JavaScript plugin (SmrutiBase.Jsvm) accept its flags; the plugin describes them.
        const string NoHooks = " (accepted for PocketBase compatibility; this program has no JavaScript hooks)";
        return
        [
            new("dir", String, "the SmrutiBase data directory", Path.Combine(AppContext.BaseDirectory, "sb_data")),
            new("encryptionEnv", String, "the env variable whose value of 32 characters will be used \nas encryption key for the app settings (default none)"),
            new("dev", Bool, "enable dev mode, aka. printing logs and sql statements to the console", "false"),
            new("queryTimeout", Int, "the default SELECT queries timeout in seconds", "30"),
            new("hooksDir", String, "the directory with the JS app hooks" + NoHooks),
            new("hooksWatch", Bool, "auto restart the app on hooks file change" + NoHooks, "true"),
            new("hooksPool", Int, "the total prewarmed runtimes for the JS app hooks execution" + NoHooks, "15"),
            new("migrationsDir", String, "the directory \"migrate create\" writes new migrations to \n(default \"migrations\" beside the data directory)"),
            new("automigrate", Bool, "accepted for PocketBase compatibility (C# migrations are compiled in and apply at serve)", "true"),
            new("publicDir", String, "the directory to serve static files", Path.Combine(AppContext.BaseDirectory, "sb_public")),
            new("indexFallback", Bool, "fallback the request to index.html on missing static path, e.g. when pretty urls are used with SPA", "true"),
        ];
    }

    // PocketBase's command tree: the root (not runnable, so it prints its help) with migrate, superuser (whose own
    // commands do the work) and serve, in the order PocketBase adds them (its "Did you mean this?" lists follow it).
    private GoCommand BuildCommands()
    {
        var root = new GoCommand
        {
            Use = ExecutableName(),
            Short = ExecutableName() + " CLI",
            Version = AppVersion(),
            IgnoreUnknownFlags = true,
        };
        root.PersistentFlags.AddRange(RootFlags());

        var migrate = new GoCommand
        {
            Use = "migrate",
            Short = "Executes app DB migration scripts",
            Long = MigrateCli.Description,
            // What shell completion offers for the first argument (PocketBase's migratecmd ValidArgs).
            ValidArgs = ["up", "down", "create", "collections"],
            SilenceUsage = true,
            Run = (_, a) => MigrateCli.RunAsync(this, a, migrationsDir.Length > 0 ? migrationsDir : null),
        };

        var superuser = new GoCommand { Use = "superuser", Short = "Manage superusers" };
        GoCommand Sub(string name, string example, string shortText) => new()
        {
            Use = name,
            Example = "superuser " + example,
            Short = shortText,
            SilenceUsage = true,
            Run = (_, a) => SuperuserCli.RunAsync(this, [name, .. a]),
        };
        superuser.Add(
            Sub("upsert", "upsert test@example.com 1234567890", "Creates, or updates if email exists, a single superuser"),
            Sub("create", "create test@example.com 1234567890", "Creates a new superuser"),
            Sub("update", "update test@example.com 1234567890", "Changes the password of a single superuser"),
            Sub("delete", "delete test@example.com", "Deletes an existing superuser"),
            Sub("otp", "otp test@example.com", "Creates a new OTP for the specified superuser"),
            Sub("ips", "ips 127.0.0.1 10.0.0.0/24", "Updates the superuser IPs whitelist setting (the IPs/subnets arguments must be space separated; leave empty to clear the whitelist restriction)"));

        var serve = new GoCommand
        {
            Use = "serve",
            Short = "Starts the web server (default to 127.0.0.1:8090)",
            SilenceUsage = true,
            Run = ServeAsync,
        };
        serve.PersistentFlags.AddRange(
        [
            new("origins", GoFlagSet.Kind.StringSlice, "CORS allowed domain origins list", "[*]"),
            new("http", GoFlagSet.Kind.String, "TCP address to listen for the HTTP server (default to 127.0.0.1:8090)"),
            new("https", GoFlagSet.Kind.String, "not supported: SmrutiBase has no built-in TLS; end TLS at a reverse proxy (nginx, Caddy) \nthat forwards to the --http address"),
        ]);

        root.Add(migrate, superuser, serve);
        // PocketBase's SetHelpCommand(&cobra.Command{Hidden: true}): "help" is no command, and shell completion lists
        // this one as an empty word.
        root.HelpCommand = new GoCommand { Use = "", Hidden = true };
        root.Add(root.HelpCommand);
        return root;
    }

    // PocketBase's serverAddrToHost: the address the start banner and the installer link use.
    internal static string ServeBaseUrl(string http) =>
        "http://" + (http.Length == 0 || http.EndsWith(":http", StringComparison.Ordinal) || http.EndsWith(":https", StringComparison.Ordinal) ? "127.0.0.1" : http);

    // PocketBase's serve command: apis.Serve with the --http address and the --origins list. Domain arguments and
    // --https ask for its automatic TLS certificates, which SmrutiBase leaves to a reverse proxy.
    private async Task ServeAsync(GoFlagSet flags, IReadOnlyList<string> domains)
    {
        if (domains.Count > 0 || flags.Get("https").Length > 0)
            throw new CommandException("serve with domain arguments or --https needs built-in TLS, which SmrutiBase doesn't have: " +
                "run it behind a reverse proxy (nginx, Caddy) that ends TLS and forwards to the --http address");
        var http = flags.Get("http") is { Length: > 0 } h ? h : "127.0.0.1:8090";
        var options = new ServeOptions(
            Http: http,
            DataDir: DataDir,
            PublicDir: flags.Get("publicDir"),
            IndexFallback: flags.GetBool("indexFallback"),
            Origins: flags.GetStrings("origins"));
        var state = State;
        // PocketBase's apis.Serve: the pending migrations first; a failed one stops the command with its error
        await RunAllMigrationsAsync();
        var app = await AppHost.StartAsync(options, state);
        // PocketBase 0.43's start banner (tests/probe/cors-probe.mjs prints it): bold green with the addresses in cyan on a
        // terminal, plain text otherwise; the dashboard line only when the admin UI is embedded.
        var baseUrl = ServeBaseUrl(http);
        var color = !Console.IsOutputRedirected && Environment.GetEnvironmentVariable("TERM") != "dumb";
        string Cyan(string s) => color ? $"\u001b[36m{s}\u001b[0m" : s;
        Console.Out.Write(color ? $"\u001b[1;32m{GoLogTime()} Server started at {Cyan(baseUrl)}\n\u001b[0m" : $"{GoLogTime()} Server started at {baseUrl}\n");
        if (state.Admin.Available) Console.Out.Write($"> Dashboard: {Cyan(baseUrl + "/_/")}\n");
        Console.Out.Write($"> REST API:  {Cyan(baseUrl + "/api/")}\n");
        // The server runs until OnTerminate's pbGracefulShutdown handler stops it.
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        app.Lifetime.ApplicationStopped.Register(() => stopped.TrySetResult());
        await stopped.Task;
        // Stopped for a restart (RestartAsync): wait up to 3 seconds for execve, as PocketBase's Serve does.
        if (StoppingForRestart) await Task.Delay(TimeSpan.FromSeconds(3));
    }
}
