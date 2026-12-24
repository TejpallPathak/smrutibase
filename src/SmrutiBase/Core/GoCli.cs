using System.Runtime.ExceptionServices;
using System.Text;

namespace SmrutiBase;

/// <summary>
/// An error of the command line with Go's text ("unknown command \"x\" for \"smrutibase\""). <paramref name="cause"/> is
/// what a script threw, for the script that ran the command.
/// </summary>
internal sealed class GoCommandException(string message, Exception? cause = null) : Exception(message, cause);

/// <summary>
/// A panic in a command's action (a script's <c>run</c> that throws): PocketBase's SafeWrap prints it and the program
/// ends with exit code 1, without the usage text.
/// </summary>
internal sealed class GoCommandPanicException(string message, Exception? cause = null) : Exception(message, cause);

/// <summary>A command's action or hook: the command that runs and its arguments (cobra's Run, PreRun, Args, ...).</summary>
internal delegate Task GoCommandFunc(GoCommand command, IReadOnlyList<string> args);

/// <summary>Completes an argument or a flag's value (cobra's CompletionFunc): the choices and the shell directive.</summary>
internal delegate (List<string> Completions, long Directive) GoCompletionFunc(GoCommand command, IReadOnlyList<string> args, string toComplete);

/// <summary>cobra's Group: a heading for some of a command's subcommands in its help text.</summary>
internal sealed class GoCommandGroup
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
}

/// <summary>cobra's CompletionOptions: what the "completion" command offers.</summary>
internal sealed class GoCompletionOptions
{
    public bool DisableDefaultCmd { get; set; }
    public bool DisableNoDescFlag { get; set; }
    public bool DisableDescriptions { get; set; }
    public bool HiddenDefaultCmd { get; set; }
    public long? DefaultShellCompDirective { get; set; }
}

/// <summary>A usage, help or version template (cobra's tmplFunc): its text and what writes it for a command.</summary>
internal sealed record GoCommandTemplate(string Text, Action<GoWriter, GoCommand> Write);

/// <summary>
/// A port of spf13/cobra v1.10.2's Command, the version PocketBase 0.43 is built with: the command tree with its
/// groups, the flag sets of a command (its own, the persistent ones, the inherited ones), <c>Find</c> and
/// <c>Traverse</c>, suggestions for an unknown command, <c>Execute</c> with the hooks around the action, the help, usage
/// and version texts and their templates, and the writers. Shell completion is in GoCliCompletion.cs.
/// <para>PocketBase's root command ignores unknown flags, prints no errors itself (its error writer drops everything)
/// and has a hidden help command without a name.</para>
/// Go's errors are thrown (<see cref="GoCommandException"/>, <see cref="GoFlagException"/>), its panics too
/// (<see cref="GoPanicException"/>).
/// </summary>
internal sealed partial class GoCommand
{
    // ---- cobra's fields ----

    /// <summary>The usage line: the name, then what follows it ("serve [domain(s)]").</summary>
    public string Use { get; set; } = "";
    /// <summary>Other names the command is found by.</summary>
    public List<string> Aliases { get; set; } = [];
    /// <summary>Words the command is suggested for.</summary>
    public List<string> SuggestFor { get; set; } = [];
    public string Short { get; set; } = "";
    public string GroupId { get; set; } = "";
    public string Long { get; set; } = "";
    public string Example { get; set; } = "";
    /// <summary>The words shell completion offers for the first argument.</summary>
    public List<string> ValidArgs { get; set; } = [];
    public GoCompletionFunc? ValidArgsFunction { get; set; }
    /// <summary>Checks the arguments before anything runs, by throwing; null for any arguments.</summary>
    public GoCommandFunc? CheckArgs { get; set; }
    public List<string> ArgAliases { get; set; } = [];
    public string BashCompletionFunction { get; set; } = "";
    /// <summary>For a command that shouldn't be used any more: the text printed before it runs.</summary>
    public string Deprecated { get; set; } = "";
    public Dictionary<string, string> Annotations { get; set; } = new(StringComparer.Ordinal);
    /// <summary>Adds the -v/--version flag.</summary>
    public string Version { get; set; } = "";

    // The hooks around the action. Those ending in E are the ones whose Go function returns an error; where both are
    // set, only that one runs. The persistent ones also run for the commands below, only the nearest of them.
    public GoCommandFunc? PersistentPreRun { get; set; }
    public GoCommandFunc? PersistentPreRunE { get; set; }
    public GoCommandFunc? PreRun { get; set; }
    public GoCommandFunc? PreRunE { get; set; }
    /// <summary>The action; without one (nor <see cref="RunE"/>) the command only groups others and prints its help.</summary>
    public GoCommandFunc? Run { get; set; }
    public GoCommandFunc? RunE { get; set; }
    public GoCommandFunc? PostRun { get; set; }
    public GoCommandFunc? PostRunE { get; set; }
    public GoCommandFunc? PersistentPostRun { get; set; }
    public GoCommandFunc? PersistentPostRunE { get; set; }

    public GoFlagAllowlist FlagErrors { get; set; } = new();
    public GoCompletionOptions CompletionOptions { get; set; } = new();
    /// <summary>Parses the flags of every parent on the way to the command.</summary>
    public bool TraverseChildren { get; set; }
    /// <summary>Left out of help texts, suggestions and completions.</summary>
    public bool Hidden { get; set; }
    public bool SilenceErrors { get; set; }
    public bool SilenceUsage { get; set; }
    /// <summary>The arguments go to the action as given, flags included.</summary>
    public bool DisableFlagParsing { get; set; }
    public bool DisableAutoGenTag { get; set; }
    /// <summary>The usage line gets no " [flags]".</summary>
    public bool DisableFlagsInUseLine { get; set; }
    public bool DisableSuggestions { get; set; }
    /// <summary>The largest Levenshtein distance of a suggestion; 2 when not set.</summary>
    public long SuggestionsMinimumDistance { get; set; }

    // ---- state ----

    private readonly List<GoCommandGroup> _groups = [];
    private List<string>? _args;
    private GoTextBuffer _flagErrors = new();
    private GoFlagSet? _flags, _persistent, _local, _inherited, _parents;
    private Func<GoFlagSet, string, string>? _normalize;
    private GoCommandTemplate? _usageTemplate, _helpTemplate, _versionTemplate;
    private GoCommand? _helpCommand;
    private string _helpCommandGroupId = "", _completionCommandGroupId = "", _errPrefix = "";
    private List<GoCommand> _commands = [];
    private bool _sorted;
    private string _calledAs = "";
    private bool _called;
    private int _maxUse, _maxPath, _maxName;

    /// <summary>What the command's functions read as their context (cobra's Context).</summary>
    public GoContext? Context { get; set; }

    public void SetArgs(List<string>? args) => _args = args;

    // ---- writers ----

    public GoWriter? Out { get; set; }
    public GoWriter? Err { get; set; }
    /// <summary>The reader a script set (cobra's inReader), which nothing here reads.</summary>
    public object? In { get; set; }

    private GoWriter Writer(Func<GoCommand, GoWriter?> own, GoWriter otherwise)
    {
        for (var c = this; c is not null; c = c.Parent)
            if (own(c) is { } writer) return writer;
        return otherwise;
    }

    public GoWriter OutOrStdout => Writer(c => c.Out, GoWriter.Stdout);
    public GoWriter OutOrStderr => Writer(c => c.Out, GoWriter.Stderr);
    public GoWriter ErrOrStderr => Writer(c => c.Err, GoWriter.Stderr);
    public object? InOrStdin => Nearest(c => c.In);

    // The nearest command, from this one up, that has something set.
    private T? Nearest<T>(Func<GoCommand, T?> own) where T : class
    {
        for (var c = this; c is not null; c = c.Parent)
            if (own(c) is { } found) return found;
        return null;
    }

    /// <summary>cobra's Print and Printf: to the output, or stderr when none is set.</summary>
    public void Print(string text) => OutOrStderr.Write(text);

    public void PrintErr(string text) => ErrOrStderr.Write(text);

    // ---- help, usage and version ----

    /// <summary>Writes the usage text in place of the templates (cobra's SetUsageFunc); throws to fail.</summary>
    public Action<GoCommand>? OwnUsageFunc { get; set; }
    public Action<GoCommand, IReadOnlyList<string>>? OwnHelpFunc { get; set; }
    /// <summary>Changes the error of a flag that can't be parsed: returns the error to use, null for none.</summary>
    public Func<GoCommand, Exception, Exception?>? OwnFlagErrorFunc { get; set; }

    public void SetUsageTemplate(GoCommandTemplate? template) => _usageTemplate = template;
    public void SetHelpTemplate(GoCommandTemplate? template) => _helpTemplate = template;
    public void SetVersionTemplate(GoCommandTemplate? template) => _versionTemplate = template;

    public string UsageTemplate => Nearest(c => c._usageTemplate)?.Text ?? DefaultUsageTemplate;
    public string HelpTemplate => Nearest(c => c._helpTemplate)?.Text ?? DefaultHelpTemplate;
    public string VersionTemplate => Nearest(c => c._versionTemplate)?.Text ?? DefaultVersionTemplate;

    public string ErrPrefix
    {
        get => Nearest(c => c._errPrefix.Length > 0 ? c._errPrefix : null) ?? "Error:";
        set => _errPrefix = value;
    }

    /// <summary>cobra's UsageFunc: a script's, or the usage template (an error of it is printed and thrown).</summary>
    public Action<GoCommand> UsageFunc => Nearest(c => c.OwnUsageFunc) ?? DefaultUsageFunc;

    public Action<GoCommand, IReadOnlyList<string>> HelpFunc => Nearest(c => c.OwnHelpFunc) ?? DefaultHelpFunc;

    public Func<GoCommand, Exception, Exception?> FlagErrorFunc => Nearest(c => c.OwnFlagErrorFunc) ?? DefaultFlagErrorFunc;

    public static readonly Func<GoCommand, Exception, Exception?> DefaultFlagErrorFunc = (_, e) => e;

    public static readonly Action<GoCommand> DefaultUsageFunc = c =>
    {
        c.MergePersistentFlags();
        c.WriteTemplate(c.Nearest(x => x._usageTemplate)?.Write ?? DefaultUsage, c.OutOrStderr, c.PrintErr);
    };

    public static readonly Action<GoCommand, IReadOnlyList<string>> DefaultHelpFunc = (c, _) =>
    {
        c.MergePersistentFlags();
        try
        {
            c.WriteTemplate(c.Nearest(x => x._helpTemplate)?.Write ?? DefaultHelp, c.OutOrStdout, c.PrintErr);
        }
        catch (GoCommandException) { } // printed
    };

    private void WriteTemplate(Action<GoWriter, GoCommand> write, GoWriter to, Action<string> printError)
    {
        try
        {
            write(to, this);
        }
        catch (GoCommandException e)
        {
            printError(e.Message + "\n");
            throw;
        }
    }

    /// <summary>Prints the usage (cobra's Usage).</summary>
    public void Usage() => UsageFunc(this);

    /// <summary>Prints the help (cobra's Help).</summary>
    public void Help() => HelpFunc(this, []);

    /// <summary>
    /// The usage as text. A template that fails would end the program in cobra (its CheckErr calls os.Exit); here it is a
    /// panic, so a script can't stop a running server by it.
    /// </summary>
    public string UsageString()
    {
        var (o, e) = (Out, Err);
        var text = new GoTextBuffer();
        (Out, Err) = (text, text);
        try
        {
            CheckErr(Usage);
        }
        finally
        {
            (Out, Err) = (o, e);
        }
        return text.ToString();
    }

    private static void CheckErr(Action action)
    {
        try
        {
            action();
        }
        catch (GoCommandException e)
        {
            throw new GoPanicException(e.Message);
        }
    }

    private static void DefaultUsage(GoWriter w, GoCommand c)
    {
        var sb = new StringBuilder("Usage:");
        if (c.Runnable) sb.Append("\n  ").Append(c.UseLine);
        if (c.HasAvailableSubCommands) sb.Append("\n  ").Append(c.CommandPath).Append(" [command]");
        if (c.Aliases.Count > 0) sb.Append("\n\nAliases:\n  ").Append(c.NameAndAliases);
        if (c.HasExample) sb.Append("\n\nExamples:\n").Append(c.Example);
        if (c.HasAvailableSubCommands)
        {
            void Section(string title, Func<GoCommand, bool> which)
            {
                sb.Append("\n\n").Append(title);
                foreach (var sub in c.Commands)
                    if (which(sub) && (sub.IsAvailableCommand || sub.Name == HelpCommandName))
                        sb.Append("\n  ").Append(Rpad(sub.Name, sub.NamePadding)).Append(' ').Append(sub.Short);
            }
            if (c._groups.Count == 0) Section("Available Commands:", _ => true);
            else
            {
                foreach (var group in c._groups) Section(group.Title, sub => sub.GroupId == group.Id);
                if (!c.AllChildCommandsHaveGroup) Section("Additional Commands:", sub => sub.GroupId.Length == 0);
            }
        }
        if (c.HasAvailableLocalFlags) sb.Append("\n\nFlags:\n").Append(TrimRightSpace(c.LocalFlags().FlagUsages()));
        if (c.HasAvailableInheritedFlags) sb.Append("\n\nGlobal Flags:\n").Append(TrimRightSpace(c.InheritedFlags().FlagUsages()));
        if (c.HasHelpSubCommands)
        {
            sb.Append("\n\nAdditional help topics:");
            foreach (var sub in c.Commands)
                if (sub.IsAdditionalHelpTopicCommand) sb.Append("\n  ").Append(Rpad(sub.CommandPath, sub.CommandPathPadding)).Append(' ').Append(sub.Short);
        }
        if (c.HasAvailableSubCommands) sb.Append("\n\nUse \"").Append(c.CommandPath).Append(" [command] --help\" for more information about a command.");
        w.Write(sb.Append('\n').ToString());
    }

    private static void DefaultHelp(GoWriter w, GoCommand c)
    {
        var usage = TrimRightSpace(c.Long.Length > 0 ? c.Long : c.Short);
        if (usage.Length > 0) w.Write(usage + "\n\n");
        if (c.Runnable || c.HasSubCommands) w.Write(c.UsageString());
    }

    private static void DefaultVersion(GoWriter w, GoCommand c) => w.Write($"{c.DisplayName} version {c.Version}\n");

    // cobra's template functions, which its default texts use too

    /// <summary>strings.TrimRightFunc(s, unicode.IsSpace).</summary>
    internal static string TrimRightSpace(string s) => s.TrimEnd(Spaces);

    /// <summary>strings.TrimSpace.</summary>
    internal static string TrimSpace(string s) => s.Trim(Spaces);

    // unicode.IsSpace
    private static readonly char[] Spaces = "\t\n\v\f\r \u0085\u00A0\u1680\u2000\u2001\u2002\u2003\u2004\u2005\u2006\u2007\u2008\u2009\u200A\u2028\u2029\u202F\u205F\u3000".ToCharArray();

    /// <summary>fmt's "%-Ns", which counts code points.</summary>
    internal static string Rpad(string s, long padding)
    {
        var width = 0;
        foreach (var _ in s.EnumerateRunes()) width++;
        return padding > width ? s + new string(' ', (int)Math.Min(padding, 1_000_000) - width) : s;
    }

    private const string DefaultUsageTemplate = """
        Usage:{{if .Runnable}}
          {{.UseLine}}{{end}}{{if .HasAvailableSubCommands}}
          {{.CommandPath}} [command]{{end}}{{if gt (len .Aliases) 0}}

        Aliases:
          {{.NameAndAliases}}{{end}}{{if .HasExample}}

        Examples:
        {{.Example}}{{end}}{{if .HasAvailableSubCommands}}{{$cmds := .Commands}}{{if eq (len .Groups) 0}}

        Available Commands:{{range $cmds}}{{if (or .IsAvailableCommand (eq .Name "help"))}}
          {{rpad .Name .NamePadding }} {{.Short}}{{end}}{{end}}{{else}}{{range $group := .Groups}}

        {{.Title}}{{range $cmds}}{{if (and (eq .GroupID $group.ID) (or .IsAvailableCommand (eq .Name "help")))}}
          {{rpad .Name .NamePadding }} {{.Short}}{{end}}{{end}}{{end}}{{if not .AllChildCommandsHaveGroup}}

        Additional Commands:{{range $cmds}}{{if (and (eq .GroupID "") (or .IsAvailableCommand (eq .Name "help")))}}
          {{rpad .Name .NamePadding }} {{.Short}}{{end}}{{end}}{{end}}{{end}}{{end}}{{if .HasAvailableLocalFlags}}

        Flags:
        {{.LocalFlags.FlagUsages | trimTrailingWhitespaces}}{{end}}{{if .HasAvailableInheritedFlags}}

        Global Flags:
        {{.InheritedFlags.FlagUsages | trimTrailingWhitespaces}}{{end}}{{if .HasHelpSubCommands}}

        Additional help topics:{{range .Commands}}{{if .IsAdditionalHelpTopicCommand}}
          {{rpad .CommandPath .CommandPathPadding}} {{.Short}}{{end}}{{end}}{{end}}{{if .HasAvailableSubCommands}}

        Use "{{.CommandPath}} [command] --help" for more information about a command.{{end}}

        """;

    private const string DefaultHelpTemplate = """
        {{with (or .Long .Short)}}{{. | trimTrailingWhitespaces}}

        {{end}}{{if or .Runnable .HasSubCommands}}{{.UsageString}}{{end}}
        """;

    private const string DefaultVersionTemplate = """
        {{with .DisplayName}}{{printf "%s " .}}{{end}}{{printf "version %s" .Version}}

        """;

    // ---- the tree ----

    public GoCommand? Parent { get; private set; }

    public bool HasParent => Parent is not null;

    public GoCommand Root => Parent?.Root ?? this;

    /// <summary>The subcommands, sorted by name (cobra's Commands).</summary>
    public List<GoCommand> Commands
    {
        get
        {
            if (!_sorted)
            {
                _commands = [.. _commands.OrderBy(c => c.Name, StringComparer.Ordinal)];
                _sorted = true;
            }
            return _commands;
        }
    }

    public GoCommand Add(params ReadOnlySpan<GoCommand> commands)
    {
        foreach (var x in commands)
        {
            if (x == this) throw new GoPanicException("Command can't be a child of itself");
            x.Parent = this;
            Measure(x);
            if (_normalize is not null) x.SetGlobalNormalizationFunc(_normalize);
            _commands.Add(x);
            _sorted = false;
        }
        return this;
    }

    public void Remove(params ReadOnlySpan<GoCommand> commands)
    {
        var kept = new List<GoCommand>();
        foreach (var c in _commands)
        {
            if (commands.Contains(c)) c.Parent = null;
            else kept.Add(c);
        }
        _commands = kept;
        (_maxUse, _maxPath, _maxName) = (0, 0, 0);
        foreach (var c in _commands) Measure(c);
    }

    private void Measure(GoCommand c)
    {
        _maxUse = Math.Max(_maxUse, Encoding.UTF8.GetByteCount(c.Use));
        _maxPath = Math.Max(_maxPath, Encoding.UTF8.GetByteCount(c.CommandPath));
        _maxName = Math.Max(_maxName, Encoding.UTF8.GetByteCount(c.Name));
    }

    public void ResetCommands() => (Parent, _commands, _helpCommand, _parents) = (null, [], null, null);

    /// <summary>Calls <paramref name="fn"/> with each parent, the nearest first.</summary>
    public void VisitParents(Action<GoCommand> fn)
    {
        for (var p = Parent; p is not null; p = p.Parent) fn(p);
    }

    public IReadOnlyList<GoCommandGroup> Groups => _groups;

    public void AddGroup(params ReadOnlySpan<GoCommandGroup> groups) => _groups.AddRange(groups);

    public bool ContainsGroup(string id) => _groups.Exists(g => g.Id == id);

    public bool AllChildCommandsHaveGroup => _commands.TrueForAll(c => !((c.IsAvailableCommand || c == _helpCommand) && c.GroupId.Length == 0));

    public void SetHelpCommand(GoCommand? command) => _helpCommand = command;

    public void SetHelpCommandGroupId(string id)
    {
        _helpCommand?.GroupId = id;
        _helpCommandGroupId = id;
    }

    public void SetCompletionCommandGroupId(string id) => Root._completionCommandGroupId = id;

    private void CheckCommandGroups()
    {
        foreach (var sub in _commands)
        {
            if (sub.GroupId.Length > 0 && !ContainsGroup(sub.GroupId))
                throw new GoPanicException($"group id '{sub.GroupId}' is not defined for subcommand '{sub.CommandPath}'");
            sub.CheckCommandGroups();
        }
    }

    // ---- names ----

    private const string HelpFlagName = "help", HelpCommandName = "help", SetByCobra = "cobra_annotation_flag_set_by_cobra";
    private const string DisplayNameAnnotation = "cobra_annotation_command_display_name";

    public string Name => Use.IndexOf(' ') is var i and >= 0 ? Use[..i] : Use;

    public string DisplayName => Annotations.GetValueOrDefault(DisplayNameAnnotation) ?? Name;

    public string CommandPath => Parent is null ? DisplayName : Parent.CommandPath + " " + Name;

    public string UseLine
    {
        get
        {
            var at = Use.IndexOf(Name, StringComparison.Ordinal);
            var use = Use[..at] + DisplayName + Use[(at + Name.Length)..];
            if (Parent is not null) use = Parent.CommandPath + " " + use;
            return !DisableFlagsInUseLine && Flags().HasAvailableFlags && !use.Contains("[flags]", StringComparison.Ordinal) ? use + " [flags]" : use;
        }
    }

    public string NameAndAliases => string.Join(", ", [Name, .. Aliases]);

    public bool HasAlias(string name) => Aliases.Contains(name);

    /// <summary>The name or alias the command was called by; empty when it wasn't.</summary>
    public string CalledAs => _called ? _calledAs : "";

    public int UsagePadding => Math.Max(25, Parent?._maxUse ?? 0);
    public int CommandPathPadding => Math.Max(11, Parent?._maxPath ?? 0);
    public int NamePadding => Math.Max(11, Parent?._maxName ?? 0);

    public bool HasExample => Example.Length > 0;
    public bool Runnable => Run is not null || RunE is not null;
    public bool HasSubCommands => _commands.Count > 0;
    public bool IsAvailableCommand => Deprecated.Length == 0 && !Hidden && !(Parent is { } p && p._helpCommand == this) && (Runnable || HasAvailableSubCommands);
    public bool IsAdditionalHelpTopicCommand => !Runnable && Deprecated.Length == 0 && !Hidden && _commands.TrueForAll(c => c.IsAdditionalHelpTopicCommand);
    public bool HasHelpSubCommands => _commands.Exists(c => c.IsAdditionalHelpTopicCommand);
    public bool HasAvailableSubCommands => _commands.Exists(c => c.IsAvailableCommand);

    // ---- flags ----

    private GoFlagSet NewSet()
    {
        var set = new GoFlagSet(DisplayName);
        set.SetOutput(_flagErrors);
        return set;
    }

    /// <summary>All the command's flags: its own, and after a merge the persistent ones of its parents too.</summary>
    public GoFlagSet Flags() => _flags ??= NewSet();

    /// <summary>The flags that also reach every command below.</summary>
    public GoFlagSet PersistentFlags() => _persistent ??= NewSet();

    /// <summary>The flags defined on this command.</summary>
    public GoFlagSet LocalFlags()
    {
        MergePersistentFlags();
        _local ??= NewSet();
        _local.SortFlags = Flags().SortFlags;
        if (_normalize is not null) _local.SetNormalizeFunc(_normalize);
        foreach (var f in Flags().All().Concat(PersistentFlags().All()))
            if (_local.Lookup(f.Name) is null && f != _parents!.Lookup(f.Name)) _local.Add(f);
        return _local;
    }

    public GoFlagSet LocalNonPersistentFlags()
    {
        var persistent = PersistentFlags();
        var set = new GoFlagSet(DisplayName);
        foreach (var f in LocalFlags().All())
            if (persistent.Lookup(f.Name) is null) set.Add(f);
        return set;
    }

    /// <summary>The persistent flags of the parents that the command doesn't define itself.</summary>
    public GoFlagSet InheritedFlags()
    {
        MergePersistentFlags();
        _inherited ??= NewSet();
        var local = LocalFlags();
        if (_normalize is not null) _inherited.SetNormalizeFunc(_normalize);
        foreach (var f in _parents!.All())
            if (_inherited.Lookup(f.Name) is null && local.Lookup(f.Name) is null) _inherited.Add(f);
        return _inherited;
    }

    public void ResetFlags()
    {
        _flagErrors = new();
        (_flags, _persistent, _local, _inherited, _parents) = (NewSet(), NewSet(), NewSet(), NewSet(), NewSet());
        _parents.SortFlags = false;
    }

    private void MergePersistentFlags()
    {
        UpdateParentsFlags();
        Flags().AddSet(PersistentFlags());
        Flags().AddSet(_parents);
    }

    private void UpdateParentsFlags()
    {
        if (_parents is null)
        {
            _parents = NewSet();
            _parents.SortFlags = false;
        }
        if (_normalize is not null) _parents.SetNormalizeFunc(_normalize);
        VisitParents(p => _parents.AddSet(p.PersistentFlags()));
    }

    public bool HasFlags => Flags().HasFlags;
    public bool HasPersistentFlags => PersistentFlags().HasFlags;
    public bool HasLocalFlags => LocalFlags().HasFlags;
    public bool HasInheritedFlags => InheritedFlags().HasFlags;
    public bool HasAvailableFlags => Flags().HasAvailableFlags;
    public bool HasAvailablePersistentFlags => PersistentFlags().HasAvailableFlags;
    public bool HasAvailableLocalFlags => LocalFlags().HasAvailableFlags;
    public bool HasAvailableInheritedFlags => InheritedFlags().HasAvailableFlags;

    /// <summary>The flag of that name, the command's own or a persistent one of it or its parents (cobra's Flag).</summary>
    public GoFlag? Flag(string name) => Flags().Lookup(name) ?? PersistentFlag(name);

    private GoFlag? PersistentFlag(string name)
    {
        if (HasPersistentFlags && PersistentFlags().Lookup(name) is { } flag) return flag;
        UpdateParentsFlags();
        return _parents!.Lookup(name);
    }

    public Func<GoFlagSet, string, string>? GlobalNormalizationFunc => _normalize;

    public void SetGlobalNormalizationFunc(Func<GoFlagSet, string, string>? normalize)
    {
        Flags().SetNormalizeFunc(normalize);
        PersistentFlags().SetNormalizeFunc(normalize);
        _normalize = normalize;
        foreach (var c in _commands) c.SetGlobalNormalizationFunc(normalize);
    }

    /// <summary>cobra's ParseFlags: reads the flags of the command and the persistent ones of its parents.</summary>
    public void ParseFlags(IReadOnlyList<string> args)
    {
        if (DisableFlagParsing) return;
        var before = _flagErrors.Length;
        MergePersistentFlags();
        Flags().Allowlist = FlagErrors.Copy();
        Flags().Parse(args);
        // the warnings about deprecated flags
        if (_flagErrors.Length > before) Print(_flagErrors.ToString());
    }

    // ---- finding the command ----

    // A flag written without "=" whose value is the next argument (a flag with a value of its own takes none).
    private static bool TakesNextArg(string s, GoFlagSet flags) => !s.Contains('=')
        && ((s.StartsWith("--", StringComparison.Ordinal) && !HasNoOptDefVal(s[2..], flags)) || (s.StartsWith('-') && s.Length == 2 && !ShortHasNoOptDefVal(s[1..], flags)));

    private static bool HasNoOptDefVal(string name, GoFlagSet flags) => flags.Lookup(name)?.NoOptDefVal.Length > 0;

    private static bool ShortHasNoOptDefVal(string name, GoFlagSet flags) => name.Length > 0 && flags.ShorthandLookup(name[..1])?.NoOptDefVal.Length > 0;

    // cobra's stripFlags: the arguments that aren't flags or their values, up to "--".
    private static List<string> StripFlags(IReadOnlyList<string> args, GoCommand c)
    {
        var commands = new List<string>();
        if (args.Count == 0) return commands;
        c.MergePersistentFlags();
        var flags = c.Flags();
        for (var i = 0; i < args.Count;)
        {
            var s = args[i++];
            if (s == "--") break;
            if (TakesNextArg(s, flags))
            {
                if (args.Count - i <= 1) break;
                i++;
            }
            else if (s.Length > 0 && !s.StartsWith('-')) commands.Add(s);
        }
        return commands;
    }

    // cobra's argsMinusFirstX: the arguments without the first x that isn't a flag or a flag's value.
    private List<string> ArgsMinusFirstX(List<string> args, string x)
    {
        if (args.Count == 0) return args;
        MergePersistentFlags();
        var flags = Flags();
        for (var pos = 0; pos < args.Count; pos++)
        {
            var s = args[pos];
            if (s == "--") break;
            if (TakesNextArg(s, flags)) pos++;
            else if (!s.StartsWith('-') && s == x) return [.. args[..pos], .. args[(pos + 1)..]];
        }
        return args;
    }

    // cobra's findNext: the subcommand with this name or alias, which remembers how it was called.
    private GoCommand? FindNext(string next)
    {
        foreach (var c in _commands)
            if (c.Name == next || c.HasAlias(next))
            {
                c._calledAs = next;
                return c;
            }
        return null;
    }

    /// <summary>
    /// cobra's Find: follows the arguments that aren't flags (nor values of flags that need one) down the tree and gives
    /// the command, the arguments left for it, and an error for an unknown first command.
    /// </summary>
    public (GoCommand Command, List<string> Args, GoCommandException? Error) TryFind(IReadOnlyList<string> arguments)
    {
        var c = this;
        var args = arguments.ToList();
        while (StripFlags(args, c) is [var next, ..] && c.FindNext(next) is { } sub)
        {
            args = c.ArgsMinusFirstX(args, next);
            c = sub;
        }
        // cobra's legacyArgs: a root command that has subcommands takes no arguments of its own
        var error = c.CheckArgs is null && c.HasSubCommands && !c.HasParent && StripFlags(args, c) is [var first, ..]
            ? new GoCommandException($"unknown command {Go.Quote(first)} for {Go.Quote(c.CommandPath)}{c.FindSuggestions(first)}")
            : null;
        return (c, args, error);
    }

    /// <summary>As <see cref="TryFind"/>, throwing the error.</summary>
    public (GoCommand Command, List<string> Args) Find(IReadOnlyList<string> arguments)
    {
        var (command, args, error) = TryFind(arguments);
        return error is null ? (command, args) : throw error;
    }

    /// <summary>cobra's Traverse: as Find, parsing each parent's flags on the way.</summary>
    public (GoCommand Command, List<string> Args) Traverse(IReadOnlyList<string> args)
    {
        var flags = new List<string>();
        var inFlag = false;
        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            var bare = !arg.Contains('=');
            if (arg.StartsWith("--", StringComparison.Ordinal) && bare)
            {
                inFlag = !HasNoOptDefVal(arg[2..], Flags());
                flags.Add(arg);
            }
            else if (arg.StartsWith('-') && bare && arg.Length == 2 && !ShortHasNoOptDefVal(arg[1..], Flags()))
            {
                inFlag = true;
                flags.Add(arg);
            }
            else if (inFlag)
            {
                inFlag = false;
                flags.Add(arg);
            }
            else if (IsFlagArg(arg)) flags.Add(arg);
            else
            {
                if (FindNext(arg) is not { } sub) break;
                ParseFlags(flags);
                return sub.Traverse([.. args.Skip(i + 1)]);
            }
        }
        return (this, [.. args]);
    }

    private static bool IsFlagArg(string arg) =>
        (arg.Length >= 3 && arg.StartsWith("--", StringComparison.Ordinal)) || (arg.Length >= 2 && arg[0] == '-' && arg[1] != '-');

    private string FindSuggestions(string arg)
    {
        if (DisableSuggestions) return "";
        if (SuggestionsMinimumDistance <= 0) SuggestionsMinimumDistance = 2;
        var names = SuggestionsFor(arg);
        return names.Count == 0 ? "" : "\n\nDid you mean this?\n" + string.Concat(names.Select(n => "\t" + n + "\n"));
    }

    /// <summary>The subcommands whose name is near the typed one, starts with it, or that ask to be suggested for it.</summary>
    public List<string> SuggestionsFor(string typed)
    {
        var suggestions = new List<string>();
        foreach (var c in _commands)
        {
            if (!c.IsAvailableCommand) continue;
            var (name, text) = (c.Name.ToLowerInvariant(), typed.ToLowerInvariant());
            if (Levenshtein(text, name) <= SuggestionsMinimumDistance || name.StartsWith(text, StringComparison.Ordinal)) suggestions.Add(c.Name);
            foreach (var word in c.SuggestFor)
                if (string.Equals(typed, word, StringComparison.OrdinalIgnoreCase)) suggestions.Add(c.Name);
        }
        return suggestions;
    }

    // cobra's ld, on UTF-8 bytes as Go's strings are.
    private static int Levenshtein(string a, string b)
    {
        var s = Encoding.UTF8.GetBytes(a);
        var t = Encoding.UTF8.GetBytes(b);
        var d = new int[s.Length + 1, t.Length + 1];
        for (var i = 0; i <= s.Length; i++) d[i, 0] = i;
        for (var j = 0; j <= t.Length; j++) d[0, j] = j;
        for (var j = 1; j <= t.Length; j++)
            for (var i = 1; i <= s.Length; i++)
                d[i, j] = s[i - 1] == t[j - 1] ? d[i - 1, j - 1] : Math.Min(Math.Min(d[i - 1, j], d[i, j - 1]), d[i - 1, j - 1]) + 1;
        return d[s.Length, t.Length];
    }

    // ---- running ----

    /// <summary>The arguments of the program, for a command that was given none (Go's os.Args[1:]).</summary>
    public static IReadOnlyList<string> ProgramArgs { get; set; } = Environment.GetCommandLineArgs()[1..];

    /// <summary>
    /// cobra's ExecuteC on the root command: finds the command the arguments name and runs it. An error is printed with
    /// the usage text (unless a command silences them) and thrown.
    /// </summary>
    /// <returns>The command that ran, and its error.</returns>
    public async Task<(GoCommand Command, Exception? Error)> ExecuteAsync()
    {
        Context ??= GoContext.Background;
        if (Parent is not null) return await Root.ExecuteAsync();
        InitDefaultHelpCmd();
        var args = _args ?? ProgramArgs;
        InitCompleteCmd(args);
        InitDefaultCompletionCmd(args);
        CheckCommandGroups();

        GoCommand cmd;
        List<string> rest;
        Exception? error = null;
        try
        {
            if (TraverseChildren) (cmd, rest) = Traverse(args);
            else (cmd, rest, error) = TryFind(args);
        }
        catch (Exception e) when (e is GoFlagException or GoFlagHelpException)
        {
            (cmd, rest, error) = (this, [], e);
        }
        if (error is not null)
        {
            if (!cmd.SilenceErrors)
            {
                cmd.PrintErr(cmd.ErrPrefix + " " + error.Message + "\n");
                cmd.PrintErr($"Run '{cmd.CommandPath} --help' for usage.\n");
            }
            return (cmd, error);
        }
        cmd._called = true;
        if (cmd._calledAs.Length == 0) cmd._calledAs = cmd.Name;
        cmd.Context ??= Context;
        try
        {
            await cmd.ExecuteFoundAsync(rest);
        }
        catch (GoFlagHelpException)
        {
            cmd.HelpFunc(cmd, args);
        }
        catch (Exception e) when (e is not (OperationCanceledException or GoCommandPanicException or GoPanicException))
        {
            if (!cmd.SilenceErrors && !SilenceErrors) PrintErr(cmd.ErrPrefix + " " + e.Message + "\n");
            if (!cmd.SilenceUsage && !SilenceUsage) Print(cmd.UsageString() + "\n");
            return (cmd, e);
        }
        return (cmd, null);
    }

    /// <summary>Runs the command line of the program (cobra's SetArgs and Execute), throwing its error.</summary>
    public async Task ExecuteAsync(IReadOnlyList<string> arguments)
    {
        SetArgs([.. arguments]);
        if ((await ExecuteAsync()).Error is { } error) ExceptionDispatchInfo.Throw(error);
    }

    // cobra's execute: the flags, the help and version flags, the argument check, then the hooks around the action.
    // GoFlagHelpException asks for the help text.
    private async Task ExecuteFoundAsync(List<string> a)
    {
        if (Deprecated.Length > 0) Print($"Command {Go.Quote(Name)} is deprecated, {Deprecated}\n");
        InitDefaultHelpFlag();
        InitDefaultVersionFlag();
        try
        {
            ParseFlags(a);
        }
        catch (Exception e) when (e is GoFlagException or GoFlagHelpException)
        {
            if (FlagErrorFunc(this, e) is not { } changed) return;
            if (changed == e) throw;
            ExceptionDispatchInfo.Throw(changed);
        }
        if (BoolFlag(HelpFlagName)) throw new GoFlagHelpException();
        if (Version.Length > 0 && BoolFlag("version"))
        {
            WriteTemplate(Nearest(c => c._versionTemplate)?.Write ?? DefaultVersion, OutOrStdout, Print);
            return;
        }
        if (!Runnable) throw new GoFlagHelpException();

        var args = DisableFlagParsing ? a : Flags().Args;
        if (CheckArgs is { } check) await check(this, args);
        for (var p = this; p is not null; p = p.Parent)
            if ((p.PersistentPreRunE ?? p.PersistentPreRun) is { } hook)
            {
                await hook(this, args);
                break;
            }
        if ((PreRunE ?? PreRun) is { } pre) await pre(this, args);
        ValidateRequiredFlags();
        ValidateFlagGroups();
        await (RunE ?? Run)!(this, args);
        if ((PostRunE ?? PostRun) is { } post) await post(this, args);
        for (var p = this; p is not null; p = p.Parent)
            if ((p.PersistentPostRunE ?? p.PersistentPostRun) is { } hook)
            {
                await hook(this, args);
                break;
            }
    }

    private bool BoolFlag(string name)
    {
        try
        {
            return Flags().GetBool(name);
        }
        catch (GoFlagException)
        {
            Print($"\"{name}\" flag declared as non-bool. Please correct your code\n");
            throw;
        }
    }

    /// <summary>cobra's ValidateArgs, for a script.</summary>
    public void ValidateArgs(IReadOnlyList<string> args) => CheckArgs?.Invoke(this, args).GetAwaiter().GetResult();

    /// <summary>Throws for a flag marked required that wasn't given.</summary>
    public void ValidateRequiredFlags()
    {
        if (DisableFlagParsing) return;
        var missing = Flags().All().Where(f => !f.Changed && f.Annotations?.GetValueOrDefault(OneRequiredFlag) is ["true", ..]).Select(f => f.Name).ToList();
        if (missing.Count > 0) throw new GoCommandException($"required flag(s) \"{string.Join("\", \"", missing)}\" not set");
    }

    public void InitDefaultHelpFlag()
    {
        MergePersistentFlags();
        if (Flags().Lookup(HelpFlagName) is not null) return;
        Flags().Define(GoFlagKind.Bool, HelpFlagName, false, "help for " + (DisplayName.Length == 0 ? "this command" : DisplayName), "h");
        Flags().SetAnnotation(HelpFlagName, SetByCobra, ["true"]);
    }

    public void InitDefaultVersionFlag()
    {
        if (Version.Length == 0) return;
        MergePersistentFlags();
        if (Flags().Lookup("version") is not null) return;
        Flags().Define(GoFlagKind.Bool, "version", false, "version for " + (Name.Length == 0 ? "this command" : DisplayName), Flags().ShorthandLookup("v") is null ? "v" : "");
        Flags().SetAnnotation("version", SetByCobra, ["true"]);
    }

    /// <summary>Adds the "help" command to a command with subcommands, unless it was given another one.</summary>
    public void InitDefaultHelpCmd()
    {
        if (!HasSubCommands) return;
        _helpCommand ??= new GoCommand
        {
            Use = "help [command]",
            Short = "Help about any command",
            Long = $"Help provides help for any command in the application.\nSimply type {DisplayName} help [path to command] for full details.",
            GroupId = _helpCommandGroupId,
            ValidArgsFunction = (c, args, toComplete) =>
            {
                var (cmd, _, error) = c.Root.TryFind(args);
                if (error is not null) return ([], DirectiveNoFileComp);
                return (cmd.Commands.Where(s => (s.IsAvailableCommand || s == cmd._helpCommand) && s.Name.StartsWith(toComplete, StringComparison.Ordinal))
                    .Select(s => s.Name + "\t" + s.Short).ToList(), DirectiveNoFileComp);
            },
            Run = (c, args) =>
            {
                var (cmd, _, error) = c.Root.TryFind(args);
                if (error is not null)
                {
                    c.Print($"Unknown help topic [{string.Join(' ', args.Select(a => a.Contains('`') || a.Any(char.IsControl) ? Go.Quote(a) : "`" + a + "`"))}]\n");
                    CheckErr(c.Root.Usage);
                    return Task.CompletedTask;
                }
                cmd.Context ??= c.Context;
                cmd.InitDefaultHelpFlag(); // so the help text shows them
                cmd.InitDefaultVersionFlag();
                cmd.Help();
                return Task.CompletedTask;
            },
        };
        Remove(_helpCommand);
        Add(_helpCommand);
    }

    /// <summary>cobra's MinimumNArgs.</summary>
    public static GoCommandFunc MinimumArgs(int n) => (_, args) => args.Count >= n ? Task.CompletedTask
        : throw new GoCommandException($"requires at least {n} arg(s), only received {args.Count}");

    /// <summary>cobra's NoArgs.</summary>
    public static Task NoArgs(GoCommand command, IReadOnlyList<string> args) => args.Count == 0 ? Task.CompletedTask
        : throw new GoCommandException($"unknown command {Go.Quote(args[0])} for {Go.Quote(command.CommandPath)}");

    /// <summary>Prints the flags of the command and those below it (cobra's DebugFlags).</summary>
    public void DebugFlags()
    {
        Print($"DebugFlags called on {Name}\n");
        void Line(GoFlag f, string kind) => Print($"  -{f.Shorthand}, --{f.Name} [{f.DefValue}]  {f.Value}   [{kind}]\n");
        void Debug(GoCommand x)
        {
            if (x.HasFlags || x.HasPersistentFlags) Print(x.Name + "\n");
            foreach (var f in x.Flags().All()) Line(f, x.HasPersistentFlags && x.PersistentFlag(f.Name) is not null ? "LP" : "L");
            foreach (var f in x.PersistentFlags().All())
                if (x.Flags().Lookup(f.Name) is null) Line(f, "P");
            Print(x._flagErrors + "\n");
            foreach (var y in x._commands) Debug(y);
        }
        Debug(this);
    }
}
