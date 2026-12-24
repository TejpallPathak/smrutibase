using System.Text;

namespace SmrutiBase;

/// <summary>cobra's error for an unknown command ("unknown command \"x\" for \"smrutibase\"", with its suggestions).</summary>
internal sealed class GoCommandException(string message) : Exception(message);

/// <summary>
/// A panic in a command's action (a script's <c>run</c> that throws): PocketBase's SafeWrap prints it and the program
/// ends with exit code 1, without the usage text.
/// </summary>
internal sealed class GoCommandPanicException(string message) : Exception(message);

/// <summary>
/// A port of the parts of spf13/cobra v1.10.2 that PocketBase's command line uses: the command tree, <c>Find</c> (the
/// command named by the first arguments that aren't flags or flag values, with "Did you mean this?" suggestions for an
/// unknown one), <c>execute</c> (the help and version flags, the parse, then help, version or the command's action), the
/// default help and usage texts, and the hidden <c>__complete</c> command that shell completion scripts call
/// (<c>completions.go</c>). Only the root command ignores unknown flags (PocketBase sets FParseErrWhitelist there);
/// persistent flags reach every command below the one that has them.
/// </summary>
internal sealed class GoCommand
{
    /// <summary>The usage line: the name, then what follows it ("serve [domain(s)]").</summary>
    public required string Use { get; set; }
    public string Short { get; set; } = "";
    public string Long { get; set; } = "";
    public string Example { get; set; } = "";
    /// <summary>Set on the root command only: adds the -v/--version flag.</summary>
    public string Version { get; set; } = "";
    public bool SilenceUsage { get; set; }
    public bool IgnoreUnknownFlags { get; set; }
    /// <summary>Other names the command is found by (cobra's Aliases).</summary>
    public string[] Aliases { get; set; } = [];
    /// <summary>Left out of help texts, suggestions and completions (cobra's Hidden).</summary>
    public bool Hidden { get; set; }
    /// <summary>The arguments go to <see cref="Run"/> as given, flags included (cobra's DisableFlagParsing).</summary>
    public bool DisableFlagParsing { get; set; }
    /// <summary>The usage line gets no " [flags]" (cobra's DisableFlagsInUseLine).</summary>
    public bool DisableFlagsInUseLine { get; set; }
    /// <summary>The fewest arguments the command takes (cobra's MinimumNArgs); 0 for any number.</summary>
    public int MinimumArgs { get; set; }
    /// <summary>The words shell completion offers for the first argument (cobra's ValidArgs).</summary>
    public string[] ValidArgs { get; set; } = [];
    /// <summary>
    /// The command's help command (cobra's helpCommand, set on the root): PocketBase sets a hidden one without a name,
    /// so "help" is an unknown command, and only shell completion lists it (as an empty word).
    /// </summary>
    public GoCommand? HelpCommand { get; set; }
    /// <summary>The name or alias the command was found by (cobra's CalledAs).</summary>
    public string CalledAs { get; private set; } = "";
    /// <summary>The command's action (cobra's RunE) with its parsed flags and the arguments that aren't flags; null for a
    /// command that only groups others (its help is printed instead).</summary>
    public Func<GoFlagSet, IReadOnlyList<string>, Task>? Run { get; set; }

    /// <summary>Set for a command that shouldn't be used any more (cobra's Deprecated): the text printed before it runs.</summary>
    public string Deprecated { get; set; } = "";

    /// <summary>cobra's Args: checks the arguments before anything runs, by throwing.</summary>
    public Func<GoCommand, IReadOnlyList<string>, Task>? CheckArgs { get; set; }

    // cobra's hooks around the action, each with the command that runs. The persistent ones also run for the commands
    // below; only the nearest one is run.
    public Func<GoCommand, IReadOnlyList<string>, Task>? PersistentPreRun { get; set; }
    public Func<GoCommand, IReadOnlyList<string>, Task>? PreRun { get; set; }
    public Func<GoCommand, IReadOnlyList<string>, Task>? PostRun { get; set; }
    public Func<GoCommand, IReadOnlyList<string>, Task>? PersistentPostRun { get; set; }

    /// <summary>The flags with the values of the run (cobra's c.Flags() once parsed); null before.</summary>
    public GoFlagSet? Parsed { get; private set; }

    /// <summary>What a script set on the command that has no counterpart here, read back as given.</summary>
    public Dictionary<string, object?> Extra { get; } = new(StringComparer.Ordinal);

    public GoCommand? Parent { get; private set; }
    public List<GoCommand> Commands { get; } = [];
    public List<GoFlagSet.Flag> PersistentFlags { get; } = [];
    private readonly List<GoFlagSet.Flag> _localFlags = [];

    /// <summary>The command's own flags (cobra's Flags(), without its parents' persistent ones).</summary>
    public List<GoFlagSet.Flag> OwnFlags => _localFlags;
    private int _commandsMaxNameLen;

    public bool Runnable => Run is not null;

    public string Name => Use.IndexOf(' ') is var i and >= 0 ? Use[..i] : Use;

    public string CommandPath => Parent is null ? Name : Parent.CommandPath + " " + Name;

    public GoCommand Root => Parent?.Root ?? this;

    public GoCommand Add(params GoCommand[] commands)
    {
        foreach (var c in commands)
        {
            c.Parent = this;
            Commands.Add(c);
            _commandsMaxNameLen = Math.Max(_commandsMaxNameLen, c.Name.Length);
        }
        return this;
    }

    public void Remove(GoCommand c)
    {
        Commands.Remove(c);
        c.Parent = null;
        _commandsMaxNameLen = Commands.Count == 0 ? 0 : Commands.Max(x => x.Name.Length);
    }

    // cobra's findNext: the subcommand with this name or alias (case-sensitive), which remembers how it was called.
    private GoCommand? FindNext(string next)
    {
        foreach (var c in Commands)
            if (c.Name == next || c.Aliases.Contains(next))
            {
                c.CalledAs = next;
                return c;
            }
        return null;
    }

    // The persistent flags of every parent, the nearest first (cobra's parentsPflags).
    private IEnumerable<GoFlagSet.Flag> ParentsFlags()
    {
        for (var p = Parent; p is not null; p = p.Parent)
            foreach (var f in p.PersistentFlags) yield return f;
    }

    /// <summary>cobra's c.Flags() after mergePersistentFlags: the command's own flags, then its parents' persistent ones.</summary>
    public GoFlagSet Flags()
    {
        var set = new GoFlagSet { IgnoreUnknown = IgnoreUnknownFlags };
        foreach (var f in _localFlags.Concat(PersistentFlags).Concat(ParentsFlags())) set.Add(f);
        return set;
    }

    private List<GoFlagSet.Flag> LocalFlags()
    {
        var local = new List<GoFlagSet.Flag>();
        foreach (var f in _localFlags.Concat(PersistentFlags))
            if (!local.Any(x => x.Name == f.Name)) local.Add(f);
        return local;
    }

    private List<GoFlagSet.Flag> InheritedFlags()
    {
        var local = LocalFlags();
        var inherited = new List<GoFlagSet.Flag>();
        foreach (var f in ParentsFlags())
            if (!local.Any(x => x.Name == f.Name) && !inherited.Any(x => x.Name == f.Name)) inherited.Add(f);
        return inherited;
    }

    // cobra's InitDefaultHelpFlag and InitDefaultVersionFlag, which execute calls on the command it runs.
    private void InitDefaultFlags()
    {
        var flags = Flags();
        if (!flags.Knows("help")) _localFlags.Add(new("help", GoFlagSet.Kind.Bool, "help for " + (Name.Length == 0 ? "this command" : Name), "false", 'h'));
        if (Version.Length > 0 && !flags.Knows("version"))
            _localFlags.Add(new("version", GoFlagSet.Kind.Bool, "version for " + (Name.Length == 0 ? "this command" : Name), "false", flags.KnowsShorthand('v') ? '\0' : 'v'));
    }

    public bool IsAvailableCommand => !Hidden && Deprecated.Length == 0 && Parent?.HelpCommand != this && (Runnable || HasAvailableSubCommands);

    private bool HasAvailableSubCommands => Commands.Any(c => c.IsAvailableCommand);

    /// <summary>
    /// cobra's Find on the root command: follows the arguments that aren't flags (nor values of flags that need one) down
    /// the tree and returns the command with the arguments left for it. An unknown first command is an error.
    /// </summary>
    public (GoCommand Command, List<string> Args) Find(IReadOnlyList<string> arguments)
    {
        var c = this;
        var args = arguments.ToList();
        while (true)
        {
            var withoutFlags = StripFlags(args, c);
            if (withoutFlags.Count == 0) break;
            var next = c.FindNext(withoutFlags[0]);
            if (next is null) break;
            args = ArgsMinusFirstX(args, withoutFlags[0], c);
            c = next;
        }
        // legacyArgs: the root command, which has subcommands, takes no arguments of its own
        if (c.Parent is null && c.Commands.Count > 0 && StripFlags(args, c) is [var first, ..])
            throw new GoCommandException($"unknown command {Go.Quote(first)} for {Go.Quote(c.CommandPath)}{c.FindSuggestions(first)}");
        return (c, args);
    }

    // A flag written without "=" whose value is the next argument (a bool flag takes none).
    private static bool TakesNextArg(string s, GoFlagSet flags) =>
        (s.StartsWith("--", StringComparison.Ordinal) && !s.Contains('=') && !flags.HasNoOptDefVal(s[2..]))
        || (s.StartsWith('-') && !s.Contains('=') && s.Length == 2 && !flags.ShortHasNoOptDefVal(s[1..]));

    // cobra's stripFlags: the arguments that aren't flags or their values, up to "--".
    private static List<string> StripFlags(List<string> args, GoCommand c)
    {
        var commands = new List<string>();
        var flags = c.Flags();
        for (var i = 0; i < args.Count;)
        {
            var s = args[i++];
            if (s == "--") break;
            if (TakesNextArg(s, flags))
            {
                if (args.Count - i <= 1) break;
                i++;
                continue;
            }
            if (s.Length > 0 && !s.StartsWith('-')) commands.Add(s);
        }
        return commands;
    }

    // cobra's argsMinusFirstX: the arguments without the first x that isn't a flag or a flag's value.
    private static List<string> ArgsMinusFirstX(List<string> args, string x, GoCommand c)
    {
        var flags = c.Flags();
        for (var pos = 0; pos < args.Count; pos++)
        {
            var s = args[pos];
            if (s == "--") break;
            if (TakesNextArg(s, flags))
            {
                pos++;
                continue;
            }
            if (!s.StartsWith('-') && s == x)
            {
                var rest = args.ToList();
                rest.RemoveAt(pos);
                return rest;
            }
        }
        return args;
    }

    // cobra's findSuggestions: commands within a Levenshtein distance of 2 (ignoring case) or starting with the text.
    private string FindSuggestions(string arg)
    {
        var sb = new StringBuilder();
        foreach (var cmd in Commands)
        {
            if (!cmd.IsAvailableCommand) continue;
            if (Levenshtein(arg.ToLowerInvariant(), cmd.Name.ToLowerInvariant()) <= 2
                || cmd.Name.ToLowerInvariant().StartsWith(arg.ToLowerInvariant(), StringComparison.Ordinal))
                sb.Append('\t').Append(cmd.Name).Append('\n');
        }
        return sb.Length == 0 ? "" : "\n\nDid you mean this?\n" + sb;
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

    /// <summary>
    /// cobra's ExecuteC on the root command: Find, then execute the command found. A flag error prints the usage to
    /// stderr first (unless the command or the root silences it) and is thrown; help and the version go to stdout.
    /// </summary>
    public async Task ExecuteAsync(IReadOnlyList<string> arguments)
    {
        InitCompleteCmd(arguments);
        var (cmd, args) = Find(arguments);
        if (cmd.Deprecated.Length > 0) Console.Error.Write($"Command {Go.Quote(cmd.Name)} is deprecated, {cmd.Deprecated}\n");
        cmd.InitDefaultFlags();
        var flags = cmd.Flags();
        try
        {
            // DisableFlagParsing: no help or version flag is read, the arguments go as given.
            if (!cmd.DisableFlagParsing)
            {
                try { flags.Parse(args); }
                catch (GoFlagHelpException) { } // can't happen: the command has its help flag now
                if (flags.GetBool("help"))
                {
                    Console.Out.Write(cmd.HelpString());
                    return;
                }
                if (cmd.Version.Length > 0 && flags.GetBool("version"))
                {
                    Console.Out.Write($"{cmd.Name} version {cmd.Version}\n");
                    return;
                }
                args = flags.Args;
            }
            if (cmd.Run is null)
            {
                Console.Out.Write(cmd.HelpString());
                return;
            }
            cmd.Parsed = flags;
            await cmd.RunHooksAsync(flags, args);
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or GoCommandPanicException))
        {
            if (!cmd.SilenceUsage && !Root.SilenceUsage) Console.Error.Write(cmd.UsageString() + "\n");
            throw;
        }
    }

    // cobra's execute after the parse: the argument check, the nearest persistent hook, the command's own hooks, the
    // required flags, the action, then the hooks after it.
    private async Task RunHooksAsync(GoFlagSet flags, List<string> args)
    {
        if (args.Count < MinimumArgs) throw new GoCommandException($"requires at least {MinimumArgs} arg(s), only received {args.Count}");
        if (CheckArgs is { } check) await check(this, args);
        if (Nearest(c => c.PersistentPreRun) is { } persistentPre) await persistentPre(this, args);
        if (PreRun is { } pre) await pre(this, args);
        if (!DisableFlagParsing)
        {
            var missing = flags.Missing();
            if (missing.Count > 0) throw new GoCommandException($"required flag(s) \"{string.Join("\", \"", missing)}\" not set");
        }
        await Run!(flags, args);
        if (PostRun is { } post) await post(this, args);
        if (Nearest(c => c.PersistentPostRun) is { } persistentPost) await persistentPost(this, args);
    }

    private Func<GoCommand, IReadOnlyList<string>, Task>? Nearest(Func<GoCommand, Func<GoCommand, IReadOnlyList<string>, Task>?> hook)
    {
        for (var c = this; c is not null; c = c.Parent)
            if (hook(c) is { } found) return found;
        return null;
    }

    /// <summary>cobra's default help text: the long (or short) description, then the usage.</summary>
    public string HelpString()
    {
        var sb = new StringBuilder();
        var text = (Long.Length > 0 ? Long : Short).TrimEnd();
        if (text.Length > 0) sb.Append(text).Append("\n\n");
        if (Runnable || Commands.Count > 0) sb.Append(UsageString());
        return sb.ToString();
    }

    /// <summary>cobra's default usage text.</summary>
    public string UsageString()
    {
        var sb = new StringBuilder("Usage:");
        if (Runnable) sb.Append("\n  ").Append(UseLine());
        if (HasAvailableSubCommands) sb.Append("\n  ").Append(CommandPath).Append(" [command]");
        if (Aliases.Length > 0) sb.Append("\n\nAliases:\n  ").Append(string.Join(", ", [Name, .. Aliases]));
        if (Example.Length > 0) sb.Append("\n\nExamples:\n").Append(Example);
        if (HasAvailableSubCommands)
        {
            sb.Append("\n\nAvailable Commands:");
            var padding = Math.Max(11, _commandsMaxNameLen);
            foreach (var c in Commands.OrderBy(c => c.Name, StringComparer.Ordinal))
                if (c.IsAvailableCommand || c.Name == "help") sb.Append("\n  ").Append(c.Name.PadRight(padding)).Append(' ').Append(c.Short);
        }
        if (LocalFlags() is { Count: > 0 } local) sb.Append("\n\nFlags:\n").Append(GoFlagSet.FlagUsages(local).TrimEnd());
        if (InheritedFlags() is { Count: > 0 } inherited) sb.Append("\n\nGlobal Flags:\n").Append(GoFlagSet.FlagUsages(inherited).TrimEnd());
        if (HasAvailableSubCommands) sb.Append("\n\nUse \"").Append(CommandPath).Append(" [command] --help\" for more information about a command.");
        return sb.Append('\n').ToString();
    }

    public string UseLine()
    {
        var line = Parent is null ? Use : Parent.CommandPath + " " + Use;
        return !DisableFlagsInUseLine && (LocalFlags().Count > 0 || InheritedFlags().Count > 0) && !line.Contains("[flags]", StringComparison.Ordinal) ? line + " [flags]" : line;
    }

    // ---- cobra's completions.go: the __complete command ----

    private const string ShellCompRequestCmd = "__complete", ShellCompNoDescRequestCmd = "__completeNoDesc";
    private const int DirectiveDefault = 0, DirectiveNoSpace = 2, DirectiveNoFileComp = 4;

    // cobra's initCompleteCmd: the hidden __complete command (alias __completeNoDesc), kept in the tree only when the
    // arguments call it. It prints the completions for the words typed so far, one per line, then ":<directive>"; an
    // error goes to stderr as "[Debug] [Error] ..." (cobra's CompErrorln). The closing "Completion ended with directive"
    // line goes to the command's error writer, which PocketBase silences (RootCmd.SetErr), so it is not written.
    private void InitCompleteCmd(IReadOnlyList<string> arguments)
    {
        GoCommand? complete = null;
        complete = new GoCommand
        {
            Use = ShellCompRequestCmd + " [command-line]",
            Aliases = [ShellCompNoDescRequestCmd],
            DisableFlagsInUseLine = true,
            Hidden = true,
            DisableFlagParsing = true,
            MinimumArgs = 1,
            Short = "Request shell completion choices for the specified command-line",
            Long = ShellCompRequestCmd + " is a special command that is used by the shell completion logic\nto request completion choices for the specified command-line.",
            Run = (_, args) =>
            {
                var (_, completions, directive, error) = complete!.GetCompletions(args);
                if (error is not null) Console.Error.Write("[Debug] [Error] " + error + "\n");
                var noDescriptions = complete.CalledAs == ShellCompNoDescRequestCmd;
                if (!noDescriptions && GoCast.ParseBool(GetEnvConfig("COMPLETION_DESCRIPTIONS")) is { } descriptions) noDescriptions = !descriptions;
                var sb = new StringBuilder();
                foreach (var c in completions)
                {
                    var comp = c;
                    if (noDescriptions) comp = comp.Split('\t', 2)[0];
                    // Only the first line, trimmed (no trailing tab when there is no description).
                    comp = comp.Split('\n', 2)[0].Trim();
                    sb.Append(comp).Append('\n');
                }
                sb.Append(':').Append(directive).Append('\n');
                Console.Out.Write(sb.ToString());
                return Task.CompletedTask;
            },
        };
        Add(complete);
        try
        {
            if (Find(arguments).Command == complete) return;
        }
        catch (GoCommandException) { }
        Remove(complete);
    }

    // cobra's getEnvConfig: <ROOT NAME>_<SUFFIX>, then COBRA_<SUFFIX>, with anything but A-Z, 0-9 and _ made "_".
    private string GetEnvConfig(string suffix)
    {
        static string Name(string prefix, string suffix)
        {
            var v = (prefix + "_" + suffix).ToUpperInvariant().ToCharArray();
            for (var i = 0; i < v.Length; i++) if (v[i] is not ((>= 'A' and <= 'Z') or (>= '0' and <= '9') or '_')) v[i] = '_';
            return new string(v);
        }
        var value = Environment.GetEnvironmentVariable(Name(Root.Name, suffix));
        return string.IsNullOrEmpty(value) ? Environment.GetEnvironmentVariable(Name("COBRA", suffix)) ?? "" : value;
    }

    // cobra's getCompletions, for the programs PocketBase's command line has: no completion functions, no required or
    // grouped flags, no flag annotations; only commands, flag names and ValidArgs.
    private (GoCommand Final, List<string> Completions, int Directive, string? Error) GetCompletions(IReadOnlyList<string> args)
    {
        var toComplete = args[^1];
        var trimmedArgs = args.Take(args.Count - 1).ToList();
        GoCommand finalCmd;
        List<string> finalArgs;
        try { (finalCmd, finalArgs) = Root.Find(trimmedArgs); }
        catch (GoCommandException) { return (this, [], DirectiveDefault, $"unable to find a command for arguments: {GoList(trimmedArgs)}"); }

        if (!finalCmd.DisableFlagParsing) finalCmd.InitDefaultFlags();
        var (flag, flagArgs, lastArg, flagErr) = CheckIfFlagCompletion(finalCmd, finalArgs, toComplete);
        finalArgs = flagArgs;
        toComplete = lastArg;

        // A "--" typed before (or interspersed flags off) ends the flags: no flag completion then.
        var flagCompletion = true;
        var newArgCount = 0;
        var parsed = finalCmd.Flags();
        if (!finalCmd.DisableFlagParsing)
        {
            var probe = finalCmd.Flags();
            try { probe.Parse([.. finalArgs, "--"]); } catch (Exception ex) when (ex is GoFlagException or GoFlagHelpException) { }
            newArgCount = probe.Args.Count;
            try { parsed.Parse(finalArgs); }
            catch (Exception ex) when (ex is GoFlagException or GoFlagHelpException)
            {
                return (finalCmd, [], DirectiveDefault, $"Error while parsing flags from args {GoList(finalArgs)}: {ex.Message}");
            }
            if (newArgCount > parsed.Args.Count) flagCompletion = false;
        }
        if (flagErr is not null && flagCompletion) return (finalCmd, [], DirectiveDefault, flagErr);

        // --help or --version given: nothing more to complete.
        if (!finalCmd.DisableFlagParsing && (parsed.Changed("help") || (finalCmd.Version.Length > 0 && parsed.Changed("version"))))
            return (finalCmd, [], DirectiveNoFileComp, null);
        if (!finalCmd.DisableFlagParsing) finalArgs = parsed.Args;

        var completions = new List<string>();
        int directive;
        if (flag is null && toComplete.Length > 0 && toComplete[0] == '-' && !toComplete.Contains('=') && flagCompletion)
        {
            // The flag names: the inherited ones, then the command's own, each sorted by name; a flag already given
            // only when it takes a list.
            static IEnumerable<GoFlagSet.Flag> Sorted(IEnumerable<GoFlagSet.Flag> flags) => flags.OrderBy(f => f.Name, StringComparer.Ordinal);
            foreach (var f in Sorted(finalCmd.InheritedFlags()).Concat(Sorted(finalCmd.LocalFlags())))
            {
                if (parsed.Changed(f.Name) && f.Type != GoFlagSet.Kind.StringSlice) continue;
                if (("--" + f.Name).StartsWith(toComplete, StringComparison.Ordinal)) completions.Add("--" + f.Name + "\t" + f.Usage);
                if (f.Shorthand != '\0' && ("-" + f.Shorthand).StartsWith(toComplete, StringComparison.Ordinal)) completions.Add("-" + f.Shorthand + "\t" + f.Usage);
            }
            directive = completions.Count == 1 && completions[0].EndsWith('=') ? DirectiveNoSpace : DirectiveNoFileComp;
            if (!finalCmd.DisableFlagParsing) return (finalCmd, completions, directive, null);
        }
        else
        {
            directive = DirectiveDefault;
            if (flag is null)
            {
                // A flag of the command's own (not persistent) given: no subcommands.
                var foundLocalNonPersistentFlag = finalCmd._localFlags.Any(f => parsed.Changed(f.Name));
                if (finalArgs.Count == 0 && !foundLocalNonPersistentFlag)
                {
                    foreach (var sub in finalCmd.Commands.OrderBy(c => c.Name, StringComparer.Ordinal))
                    {
                        if (!sub.IsAvailableCommand && sub != finalCmd.HelpCommand) continue;
                        if (sub.Name.StartsWith(toComplete, StringComparison.Ordinal)) completions.Add(sub.Name + "\t" + sub.Short);
                        directive = DirectiveNoFileComp;
                    }
                }
                if (finalCmd.ValidArgs.Length > 0)
                {
                    // ValidArgs are for the first argument only.
                    if (finalArgs.Count == 0)
                    {
                        foreach (var v in finalCmd.ValidArgs) if (v.StartsWith(toComplete, StringComparison.Ordinal)) completions.Add(v);
                        directive = DirectiveNoFileComp;
                    }
                    return (finalCmd, completions, directive, null);
                }
            }
        }
        return (finalCmd, completions, directive, null);
    }

    // cobra's checkIfFlagCompletion: whether the word being completed is the value of a flag ("--http=" or after
    // "--http"); a bool flag before it takes no value, so then it isn't.
    private static (GoFlagSet.Flag? Flag, List<string> Args, string LastArg, string? Error) CheckIfFlagCompletion(GoCommand finalCmd, List<string> args, string lastArg)
    {
        if (finalCmd.DisableFlagParsing) return (null, args, lastArg, null);
        var flagName = "";
        var trimmedArgs = args;
        var flagWithEqual = false;
        var orgLastArg = lastArg;
        if (lastArg.Length > 0 && lastArg[0] == '-')
        {
            var index = lastArg.IndexOf('=');
            if (index < 0) return (null, args, lastArg, null); // a flag name
            flagName = lastArg[..index].StartsWith("--", StringComparison.Ordinal) ? lastArg[2..index] : lastArg[(index - 1)..index];
            lastArg = lastArg[(index + 1)..];
            flagWithEqual = true;
        }
        if (flagName.Length == 0 && args.Count > 0)
        {
            var prevArg = args[^1];
            if (IsFlagArg(prevArg) && !prevArg.Contains('='))
            {
                flagName = prevArg.StartsWith("--", StringComparison.Ordinal) ? prevArg[2..] : prevArg[^1..];
                trimmedArgs = args[..^1];
            }
        }
        if (flagName.Length == 0) return (null, trimmedArgs, lastArg, null);
        var flag = FindFlag(finalCmd, flagName);
        if (flag is null) return (null, args, orgLastArg, $"Subcommand '{finalCmd.Name}' does not support flag '{flagName}'");
        if (!flagWithEqual && flag.Type == GoFlagSet.Kind.Bool)
        {
            trimmedArgs = args;
            flag = null;
        }
        return (flag, trimmedArgs, lastArg, null);
    }

    private static bool IsFlagArg(string arg) =>
        (arg.Length >= 3 && arg.StartsWith("--", StringComparison.Ordinal)) || (arg.Length >= 2 && arg[0] == '-' && arg[1] != '-');

    // cobra's findFlag: a one-letter name is a shorthand.
    private static GoFlagSet.Flag? FindFlag(GoCommand cmd, string name)
    {
        var all = cmd._localFlags.Concat(cmd.PersistentFlags).Concat(cmd.ParentsFlags()).ToList();
        if (name.Length == 1)
        {
            var shorthand = all.FirstOrDefault(f => f.Shorthand == name[0]);
            if (shorthand is null) return null;
            name = shorthand.Name;
        }
        return all.FirstOrDefault(f => f.Name == name);
    }

    // Go's %v of a []string: "[a b c]".
    private static string GoList(IEnumerable<string> items) => "[" + string.Join(' ', items) + "]";
}
