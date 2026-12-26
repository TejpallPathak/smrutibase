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
/// flags. Without the JavaScript plugin its flags are accepted and have no effect. <c>serve example.com</c> turns on
/// automatic HTTPS.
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
    /// The root flags: once the app is made, as PocketBase's main.go parses them before it registers its plugins (unknown
    /// flags skipped, errors ignored). The JavaScript plugin takes <c>--hooksDir</c>, <c>--hooksWatch</c>,
    /// <c>--hooksPool</c> and <c>--migrationsDir</c> from here.
    /// </summary>
    internal GoFlagSet RootFlags => rootCmd.PersistentFlags();

    /// <summary>
    /// A new app for these command-line arguments. As PocketBase's <c>New</c>, it reads <c>--dir</c> (and
    /// <c>--encryptionEnv</c>) at once, so <see cref="DataDir"/> is known before <see cref="StartAsync"/>. Bind hooks on it,
    /// then call <see cref="StartAsync"/>.
    /// </summary>
    public SmrutiApp(string[] args)
    {
        this.args = args;
        RegisterSystemHooks();
        // PocketBase's NewWithConfig. Its error writer drops cobra's own error lines: the error is printed once, by main.
        rootCmd = new GoCommand
        {
            Use = ExecutableName(),
            Short = ExecutableName() + " CLI",
            Version = AppVersion(),
            FlagErrors = new() { UnknownFlags = true },
            CompletionOptions = new() { DisableDefaultCmd = true },
            Err = GoWriter.Discard,
        };

        // PocketBase's eagerParseFlags: its own four root flags, unknown ones skipped, errors ignored (the parse stops at
        // the first one, keeping what came before it).
        AddAppFlags();
        ParseRootFlags();
        DataDir = RootFlags.GetString("dir");
        EncryptionEnv = RootFlags.GetString("encryptionEnv");
        isDev = RootFlags.GetBool("dev");
        // PocketBase's NewBaseApp: a timeout of 0 or less is the default 30 seconds.
        var timeout = RootFlags.GetInt("queryTimeout");
        QueryTimeout = TimeSpan.FromSeconds(timeout > 0 && timeout <= int.MaxValue ? timeout : DefaultQueryTimeoutSeconds);
        // main.go's ParseFlags after adding its plugin flags, errors ignored too.
        AddPluginFlags();
        ParseRootFlags();
        migrationsDir = RootFlags.GetString("migrationsDir");
        AddCommands();
    }

    /// <summary>
    /// Replaces a root flag's help text: a plugin that gives a flag its meaning (the JavaScript hooks) describes it, as
    /// PocketBase's main.go declares the flags of the plugins it registers.
    /// </summary>
    internal void DescribeRootFlag(string name, string usage) => RootFlags.Lookup(name)?.Usage = usage;

    private void ParseRootFlags()
    {
        try { rootCmd.ParseFlags(args); }
        catch (Exception ex) when (ex is GoFlagException or GoFlagHelpException) { /* the full parse reports it */ }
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

        if (await ExecuteAsync() is not { } error) return 0;
        // a panic was printed by PocketBase's SafeWrap where it happened
        if (error is GoCommandPanicException or GoPanicException) Console.Error.Write("[SafeWrap] recovered from panic: " + error.Message + "\n");
        else LogFatal(error.Message);
        return 1;
    }

    /// <summary>
    /// PocketBase's Execute: bootstrap (not for an unknown command, nor with a help or version flag), run the command
    /// until it ends or the process gets SIGINT or SIGTERM, then OnTerminate, whose default action clears the bootstrap
    /// state. Returns the error, if any.
    /// </summary>
    internal async Task<Exception?> ExecuteAsync()
    {
        if (!SkipBootstrap())
        {
            try { await BootstrapAsync(); }
            catch (Exception ex) when (ex is not OperationCanceledException) { return ex; }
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
        catch (Exception ex) when (ex is not OperationCanceledException) { return failed is GoCommandPanicException or GoPanicException ? failed : ex; }
        return null;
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
            if ((trimmed.Length > 1 ? flags.Lookup(trimmed) : flags.ShorthandLookup(trimmed)) is null) return true;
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

    // PocketBase's own root flags, which its eager parse reads.
    private void AddAppFlags()
    {
        RootFlags.Define(GoFlagKind.String, "dir", Path.Combine(AppContext.BaseDirectory, "sb_data"), "the SmrutiBase data directory");
        RootFlags.Define(GoFlagKind.String, "encryptionEnv", "", "the env variable whose value of 32 characters will be used \nas encryption key for the app settings (default none)");
        RootFlags.Define(GoFlagKind.Bool, "dev", false, "enable dev mode, aka. printing logs and sql statements to the console");
        RootFlags.Define(GoFlagKind.Int, "queryTimeout", (long)DefaultQueryTimeoutSeconds, "the default SELECT queries timeout in seconds");
    }

    // The root flags PocketBase's main.go adds. Programs without the JavaScript plugin (SmrutiBase.Jsvm) accept its
    // flags; the plugin describes them.
    private void AddPluginFlags()
    {
        const string NoHooks = " (accepted for PocketBase compatibility; this program has no JavaScript hooks)";
        RootFlags.Define(GoFlagKind.String, "hooksDir", "", "the directory with the JS app hooks" + NoHooks);
        RootFlags.Define(GoFlagKind.Bool, "hooksWatch", true, "auto restart the app on hooks file change" + NoHooks);
        RootFlags.Define(GoFlagKind.Int, "hooksPool", 15L, "the total prewarmed runtimes for the JS app hooks execution" + NoHooks);
        RootFlags.Define(GoFlagKind.String, "migrationsDir", "", "the directory \"migrate create\" writes new migrations to \n(default \"migrations\" beside the data directory)");
        RootFlags.Define(GoFlagKind.Bool, "automigrate", true, "accepted for PocketBase compatibility (C# migrations are compiled in and apply at serve)");
        RootFlags.Define(GoFlagKind.String, "publicDir", Path.Combine(AppContext.BaseDirectory, "sb_public"), "the directory to serve static files");
        RootFlags.Define(GoFlagKind.Bool, "indexFallback", true, "fallback the request to index.html on missing static path, e.g. when pretty urls are used with SPA");
    }

    // PocketBase's command tree: the root (not runnable, so it prints its help) with migrate, superuser (whose own
    // commands do the work) and serve, in the order PocketBase adds them (its "Did you mean this?" lists follow it).
    private void AddCommands()
    {
        var migrate = new GoCommand
        {
            Use = "migrate",
            Short = "Executes app DB migration scripts",
            Long = MigrateCli.Description,
            // What shell completion offers for the first argument (PocketBase's migratecmd ValidArgs).
            ValidArgs = ["up", "down", "create", "collections"],
            SilenceUsage = true,
            RunE = (_, a) => MigrateCli.RunAsync(this, a, migrationsDir.Length > 0 ? migrationsDir : null),
        };

        var superuser = new GoCommand { Use = "superuser", Short = "Manage superusers" };
        GoCommand Sub(string name, string example, string shortText) => new()
        {
            Use = name,
            Example = "superuser " + example,
            Short = shortText,
            SilenceUsage = true,
            RunE = (_, a) => SuperuserCli.RunAsync(this, [name, .. a]),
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
            Use = "serve [domain(s)]",
            Short = "Starts the web server (default to 127.0.0.1:8090 if no domain is specified)",
            SilenceUsage = true,
            RunE = (cmd, a) => ServeAsync(cmd.Flags(), a),
        };
        var flags = serve.PersistentFlags();
        flags.Define(GoFlagKind.StringSlice, "origins", new List<object?> { "*" }, "CORS allowed domain origins list");
        flags.Define(GoFlagKind.String, "http", "", "TCP address to listen for the HTTP server\n(if domain args are specified - default to 0.0.0.0:80, otherwise - default to 127.0.0.1:8090)");
        flags.Define(GoFlagKind.String, "https", "", "TCP address to listen for the HTTPS server\n(if domain args are specified - default to 0.0.0.0:443, otherwise - default to empty string, aka. no TLS)\nThe incoming HTTP traffic also will be auto redirected to the HTTPS version");

        rootCmd.Add(migrate, superuser, serve);
        // PocketBase's SetHelpCommand(&cobra.Command{Hidden: true}): "help" is no command, and shell completion lists
        // this one as an empty word.
        rootCmd.SetHelpCommand(new GoCommand { Hidden = true });
    }

    // PocketBase's serverAddrToHost: the address the start banner and the installer link use.
    internal static string ServeBaseUrl(string http) =>
        "http://" + (http.Length == 0 || http.EndsWith(":http", StringComparison.Ordinal) || http.EndsWith(":https", StringComparison.Ordinal) ? "127.0.0.1" : http);

    // PocketBase's serve command: apis.Serve with the --http address and the --origins list. Domain arguments and
    // --https turn on automatic HTTPS (Core/Acme/HttpsFront.cs, D31).
    private async Task ServeAsync(GoFlagSet flags, IReadOnlyList<string> args)
    {
        string http = flags.GetString("http"), https = flags.GetString("https");
        if (http.Length == 0) http = args.Count > 0 ? "0.0.0.0:80" : "127.0.0.1:8090";
        if (https.Length == 0 && args.Count > 0) https = "0.0.0.0:443";
        IReadOnlyList<string> typed = args.Count > 0 || https.Length == 0 ? args : [GoNet.SplitHostPort(https).Host];
        string[]? domains = null;
        if (https.Length > 0)
        {
            domains = [.. typed.Select(Acme.HttpsFront.Domain).Distinct()];
            // On Linux .NET's TLS needs the system's OpenSSL, and ends the whole program when it isn't there (D9).
            if (S3.S3Client.TlsProblem.Value is not null)
                throw new CommandException("HTTPS needs OpenSSL 3 (libssl.so.3), which was not found on this system: install it, " +
                    "or run without a domain behind a reverse proxy (nginx, Caddy) that ends TLS and forwards to the --http address");
        }
        var options = new ServeOptions(
            Http: http,
            Https: https,
            Domains: domains,
            FirstDomain: typed.FirstOrDefault() ?? "",
            DataDir: DataDir,
            PublicDir: flags.GetString("publicDir"),
            IndexFallback: flags.GetBool("indexFallback"),
            Origins: flags.GetStrings("origins"));
        var state = State;
        // PocketBase's apis.Serve: the pending migrations first; a failed one stops the command with its error
        await RunAllMigrationsAsync();
        var (app, front) = await AppHost.StartAsync(options, state);
        StartBanner?.Invoke(options.BaseUrl);
        if (front is not null) await front.StartAsync();
        // The server runs until OnTerminate's pbGracefulShutdown handler stops it.
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        app.Lifetime.ApplicationStopped.Register(() => stopped.TrySetResult());
        await stopped.Task;
        // Stopped for a restart (RestartAsync): wait up to 3 seconds for execve, as PocketBase's Serve does.
        if (StoppingForRestart) await Task.Delay(TimeSpan.FromSeconds(3));
    }

    /// <summary>What prints the banner once the server listens (the serve event's StartBannerFunc).</summary>
    internal Action<string>? StartBanner { get; set; }

    // PocketBase 0.43's start banner (tests/probe/cors-probe.mjs prints it): bold green with the addresses in cyan on a
    // terminal, plain text otherwise; the dashboard line only when the admin UI is embedded.
    internal void PrintStartBanner(string baseUrl)
    {
        var color = !Console.IsOutputRedirected && Environment.GetEnvironmentVariable("TERM") != "dumb";
        string Cyan(string s) => color ? $"\u001b[36m{s}\u001b[0m" : s;
        Console.Out.Write(color ? $"\u001b[1;32m{GoLogTime()} Server started at {Cyan(baseUrl)}\n\u001b[0m" : $"{GoLogTime()} Server started at {baseUrl}\n");
        if (State.Admin.Available) Console.Out.Write($"> Dashboard: {Cyan(baseUrl + "/_/")}\n");
        Console.Out.Write($"> REST API:  {Cyan(baseUrl + "/api/")}\n");
    }
}
