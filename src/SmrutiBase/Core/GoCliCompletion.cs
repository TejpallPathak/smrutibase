using System.Globalization;
using System.Text;

namespace SmrutiBase;

/// <summary>
/// cobra v1.10.2's shell completion (completions.go, flag_groups.go, shell_completions.go and the script generators):
/// the hidden <c>__complete</c> command that the completion scripts call, the "completion" command that prints those
/// scripts, the flag groups, and the functions that complete an argument or a flag's value.
/// </summary>
internal sealed partial class GoCommand
{
    private const string ShellCompRequestCmd = "__complete", ShellCompNoDescRequestCmd = "__completeNoDesc";

    /// <summary>cobra's ShellCompDirective values.</summary>
    internal const long DirectiveDefault = 0, DirectiveError = 1, DirectiveNoSpace = 2, DirectiveNoFileComp = 4, DirectiveFilterFileExt = 8,
        DirectiveFilterDirs = 16, DirectiveKeepOrder = 32, DirectiveMax = 64;

    private const string FilenameExt = "cobra_annotation_bash_completion_filename_extensions", Custom = "cobra_annotation_bash_completion_custom",
        OneRequiredFlag = "cobra_annotation_bash_completion_one_required_flag", SubdirsInDir = "cobra_annotation_bash_completion_subdirs_in_dir";

    private const string RequiredTogether = "cobra_annotation_required_if_others_set", OneRequired = "cobra_annotation_one_required",
        MutuallyExclusive = "cobra_annotation_mutually_exclusive";

    private const string ActiveHelpMarker = "_activeHelp_ ";

    private static string DirectiveText(long d)
    {
        if (d >= DirectiveMax) return "ERROR: unexpected ShellCompDirective value: " + d.ToString(CultureInfo.InvariantCulture);
        var names = new List<string>();
        foreach (var (bit, name) in (ReadOnlySpan<(long, string)>)
                 [(DirectiveError, "Error"), (DirectiveNoSpace, "NoSpace"), (DirectiveNoFileComp, "NoFileComp"),
                  (DirectiveFilterFileExt, "FilterFileExt"), (DirectiveFilterDirs, "FilterDirs"), (DirectiveKeepOrder, "KeepOrder")])
            if ((d & bit) != 0) names.Add("ShellCompDirective" + name);
        return names.Count == 0 ? "ShellCompDirectiveDefault" : string.Join(", ", names);
    }

    // ---- completion functions of flags ----

    public void RegisterFlagCompletionFunc(string flagName, GoCompletionFunc? complete)
    {
        var flag = Flag(flagName) ?? throw new GoCommandException($"RegisterFlagCompletionFunc: flag '{flagName}' does not exist");
        if (flag.HasComplete) throw new GoCommandException($"RegisterFlagCompletionFunc: flag '{flagName}' already registered");
        flag.HasComplete = true;
        flag.Complete = complete;
    }

    public (GoCompletionFunc? Complete, bool Exists) FlagCompletionFunc(string flagName) =>
        Flag(flagName) is { HasComplete: true } flag ? (flag.Complete, true) : (null, false);

    // ---- marks of flags ----

    private static void Mark(GoFlagSet flags, string name, string annotation, List<string> values) => flags.SetAnnotation(name, annotation, values);

    public void MarkFlagRequired(string name) => Mark(Flags(), name, OneRequiredFlag, ["true"]);
    public void MarkPersistentFlagRequired(string name) => Mark(PersistentFlags(), name, OneRequiredFlag, ["true"]);
    public void MarkFlagFilename(string name, List<string> extensions) => Mark(Flags(), name, FilenameExt, extensions);
    public void MarkPersistentFlagFilename(string name, List<string> extensions) => Mark(PersistentFlags(), name, FilenameExt, extensions);
    public void MarkFlagCustom(string name, string function) => Mark(Flags(), name, Custom, [function]);
    public void MarkFlagDirname(string name) => Mark(Flags(), name, SubdirsInDir, []);
    public void MarkPersistentFlagDirname(string name) => Mark(PersistentFlags(), name, SubdirsInDir, []);

    // ---- flag groups ----

    public void MarkFlagsRequiredTogether(List<string> names) => MarkGroup(names, RequiredTogether, "being required in a flag group");
    public void MarkFlagsOneRequired(List<string> names) => MarkGroup(names, OneRequired, "being in a one-required flag group");
    public void MarkFlagsMutuallyExclusive(List<string> names) => MarkGroup(names, MutuallyExclusive, "being in a mutually exclusive flag group");

    private void MarkGroup(List<string> names, string annotation, string what)
    {
        MergePersistentFlags();
        foreach (var name in names)
        {
            var flag = Flags().Lookup(name) ?? throw new GoPanicException($"Failed to find flag {Go.Quote(name)} and mark it as {what}");
            Flags().SetAnnotation(name, annotation, [.. flag.Annotations?.GetValueOrDefault(annotation) ?? [], string.Join(' ', names)]);
        }
    }

    // The groups of one kind, each "a b c" with whether each of its flags was given.
    private SortedDictionary<string, SortedDictionary<string, bool>> FlagGroups(string annotation)
    {
        var groups = new SortedDictionary<string, SortedDictionary<string, bool>>(StringComparer.Ordinal);
        var flags = Flags();
        foreach (var flag in flags.All())
            foreach (var group in flag.Annotations?.GetValueOrDefault(annotation) ?? [])
            {
                if (!groups.TryGetValue(group, out var status))
                {
                    var names = group.Split(' ');
                    // a group with a flag that this command doesn't have is not checked
                    if (names.Any(n => flags.Lookup(n) is null)) continue;
                    groups[group] = status = new(StringComparer.Ordinal);
                    foreach (var name in names) status[name] = false;
                }
                status[flag.Name] = flag.Changed;
            }
        return groups;
    }

    /// <summary>Throws when the flags given break a flag group.</summary>
    public void ValidateFlagGroups()
    {
        if (DisableFlagParsing) return;
        foreach (var (group, status) in FlagGroups(RequiredTogether))
        {
            var unset = status.Where(f => !f.Value).Select(f => f.Key).ToList();
            if (unset.Count > 0 && unset.Count < status.Count)
                throw new GoCommandException($"if any flags in the group [{group}] are set they must all be set; missing {GoList(unset)}");
        }
        foreach (var (group, status) in FlagGroups(OneRequired))
            if (!status.ContainsValue(true)) throw new GoCommandException($"at least one of the flags in the group [{group}] is required");
        foreach (var (group, status) in FlagGroups(MutuallyExclusive))
        {
            var set = status.Where(f => f.Value).Select(f => f.Key).ToList();
            if (set.Count > 1)
                throw new GoCommandException($"if any flags in the group [{group}] are set none of the others can be; {GoList(set)} were all set");
        }
    }

    // cobra's enforceFlagGroupsForCompletion: what the groups ask for is offered as required, what they forbid is hidden.
    private void EnforceFlagGroupsForCompletion()
    {
        if (DisableFlagParsing) return;
        var (together, one, exclusive) = (FlagGroups(RequiredTogether), FlagGroups(OneRequired), FlagGroups(MutuallyExclusive));
        foreach (var (group, status) in together)
            if (status.ContainsValue(true))
                foreach (var name in group.Split(' ')) MarkFlagRequired(name);
        foreach (var (group, status) in one)
            if (!status.ContainsValue(true))
                foreach (var name in group.Split(' ')) MarkFlagRequired(name);
        foreach (var (group, status) in exclusive)
            foreach (var given in status.Where(f => f.Value))
                foreach (var name in group.Split(' '))
                    if (name != given.Key) Flags().Lookup(name)!.Hidden = true;
    }

    // ---- the __complete command ----

    // cobra's initCompleteCmd: the hidden __complete command (alias __completeNoDesc), kept in the tree only when the
    // arguments call it. It prints the completions for the words typed so far, one per line, then ":<directive>"; an
    // error goes to stderr as "[Debug] [Error] ...".
    private void InitCompleteCmd(IReadOnlyList<string> arguments)
    {
        var complete = new GoCommand
        {
            Use = ShellCompRequestCmd + " [command-line]",
            Aliases = [ShellCompNoDescRequestCmd],
            DisableFlagsInUseLine = true,
            Hidden = true,
            DisableFlagParsing = true,
            CheckArgs = MinimumArgs(1),
            Short = "Request shell completion choices for the specified command-line",
            Long = ShellCompRequestCmd + " is a special command that is used by the shell completion logic\nto request completion choices for the specified command-line.",
            Run = (cmd, args) =>
            {
                var (final, completions, directive, error) = cmd.GetCompletions(args);
                if (error is not null) CompDebug("[Error] " + error + "\n");
                var noDescriptions = cmd.CalledAs == ShellCompNoDescRequestCmd;
                if (!noDescriptions && GoCast.ParseBool(EnvConfig(cmd, "COMPLETION_DESCRIPTIONS")) is { } descriptions) noDescriptions = !descriptions;
                var noActiveHelp = Env("COBRA_ACTIVE_HELP") == "0" || Env(EnvName(final.Root.Name, "ACTIVE_HELP")) == "0";
                var sb = new StringBuilder();
                foreach (var c in completions)
                {
                    if (noActiveHelp && c.StartsWith(ActiveHelpMarker, StringComparison.Ordinal)) continue;
                    var comp = noDescriptions ? c.Split('\t', 2)[0] : c;
                    // Only the first line, trimmed (no trailing tab when there is no description).
                    sb.Append(comp.Split('\n', 2)[0].Trim()).Append('\n');
                }
                sb.Append(':').Append(directive).Append('\n');
                final.OutOrStdout.Write(sb.ToString());
                final.ErrOrStderr.Write("Completion ended with directive: " + DirectiveText(directive) + "\n");
                return Task.CompletedTask;
            },
        };
        Add(complete);
        var (found, _, failed) = TryFind(arguments);
        if (failed is not null || found.Name != ShellCompRequestCmd) Remove(complete);
    }

    private static string Env(string name) => Environment.GetEnvironmentVariable(name) ?? "";

    // cobra's configEnvVar: <NAME>_<SUFFIX> with anything but A-Z, 0-9 and _ made "_".
    private static string EnvName(string name, string suffix)
    {
        var v = (name + "_" + suffix).ToUpperInvariant().ToCharArray();
        for (var i = 0; i < v.Length; i++)
            if (v[i] is not ((>= 'A' and <= 'Z') or (>= '0' and <= '9') or '_')) v[i] = '_';
        return new string(v);
    }

    private static string EnvConfig(GoCommand c, string suffix) => Env(EnvName(c.Root.Name, suffix)) is { Length: > 0 } value ? value : Env(EnvName("COBRA", suffix));

    // cobra's CompDebug: to the file named by BASH_COMP_DEBUG_FILE, and to the program's stderr.
    private static void CompDebug(string message)
    {
        message = "[Debug] " + message;
        if (Env("BASH_COMP_DEBUG_FILE") is { Length: > 0 } path)
        {
            try { File.AppendAllText(path, message); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        Console.Error.Write(message);
    }

    // cobra's getCompletions.
    private (GoCommand Final, List<string> Completions, long Directive, string? Error) GetCompletions(IReadOnlyList<string> args)
    {
        var toComplete = args[^1];
        var trimmed = args.Take(args.Count - 1).ToList();
        GoCommand final;
        List<string> finalArgs;
        try
        {
            if (Root.TraverseChildren) (final, finalArgs) = Root.Traverse(trimmed);
            else
            {
                // a program without subcommands of its own: this command would make its arguments unknown commands
                var root = Root;
                if (root._commands.Count == 1) root.Remove(this);
                (final, finalArgs) = root.Find(trimmed);
            }
        }
        catch (Exception e) when (e is GoCommandException or GoFlagException or GoFlagHelpException)
        {
            return (this, [], DirectiveDefault, $"unable to find a command for arguments: {GoList(trimmed)}");
        }
        final.Context = Context;
        if (!final.DisableFlagParsing)
        {
            final.InitDefaultHelpFlag();
            final.InitDefaultVersionFlag();
        }
        (var flag, finalArgs, toComplete, var flagError) = CheckIfFlagCompletion(final, finalArgs, toComplete);

        // A "--" typed before (or interspersed flags off) ends the flags: no flag completion then.
        try { final.ParseFlags([.. finalArgs, "--"]); }
        catch (Exception e) when (e is GoFlagException or GoFlagHelpException) { }
        var newArgs = final.Flags().Args.Count;
        try { final.ParseFlags(finalArgs); }
        catch (Exception e) when (e is GoFlagException or GoFlagHelpException)
        {
            return (final, [], DirectiveDefault, $"Error while parsing flags from args {GoList(finalArgs)}: {e.Message}");
        }
        var flagCompletion = newArgs <= final.Flags().Args.Count;
        if (flagError is not null && flagCompletion) return (final, [], DirectiveDefault, flagError);
        if (final.HelpOrVersionGiven) return (final, [], DirectiveNoFileComp, null);
        if (!final.DisableFlagParsing) finalArgs = final.Flags().Args;

        if (flag is not null && flagCompletion)
        {
            if (flag.Annotations?.GetValueOrDefault(FilenameExt) is { Count: > 0 } extensions) return (final, extensions, DirectiveFilterFileExt, null);
            if (flag.Annotations?.GetValueOrDefault(SubdirsInDir) is { } dirs) return (final, dirs.Count == 1 ? dirs : [], DirectiveFilterDirs, null);
        }

        List<string> completions = [];
        long directive;
        final.EnforceFlagGroupsForCompletion();
        if (flag is null && toComplete.Length > 0 && toComplete[0] == '-' && !toComplete.Contains('=') && flagCompletion)
        {
            // The flag names: only the required ones while there are any, else those not given yet or that take a list.
            completions = RequiredFlagNames(final, toComplete);
            if (completions.Count == 0)
                foreach (var f in final.InheritedFlags().All().Concat(final.LocalFlags().All()))
                    if (!f.Changed || f.Value.IsList || f.Value.Type.Contains("Slice", StringComparison.Ordinal) || f.Value.Type.Contains("Array", StringComparison.Ordinal)
                        || f.Value.Type.StartsWith("stringTo", StringComparison.Ordinal))
                        completions.AddRange(FlagNames(f, toComplete));
            directive = completions is [var only] && only.EndsWith('=') ? DirectiveNoSpace : DirectiveNoFileComp;
            if (!final.DisableFlagParsing) return (final, completions, directive, null);
        }
        else
        {
            directive = DirectiveDefault;
            for (var c = final; c is not null; c = c.Parent)
                if (c.CompletionOptions.DefaultShellCompDirective is { } own)
                {
                    directive = own;
                    break;
                }
            if (flag is null)
            {
                // A flag of the command's own (not persistent) given: no subcommands.
                var ownFlagGiven = !final.Root.TraverseChildren && final.LocalNonPersistentFlags().All().Exists(f => f.Changed);
                if (finalArgs.Count == 0 && !ownFlagGiven)
                    foreach (var sub in final.Commands)
                    {
                        if (!sub.IsAvailableCommand && sub != final._helpCommand) continue;
                        if (sub.Name.StartsWith(toComplete, StringComparison.Ordinal)) completions.Add(sub.Name + "\t" + sub.Short);
                        directive = DirectiveNoFileComp;
                    }
                completions.AddRange(RequiredFlagNames(final, toComplete));
                if (final.ValidArgs.Count > 0)
                {
                    // ValidArgs are for the first argument only.
                    if (finalArgs.Count == 0)
                    {
                        completions.AddRange(final.ValidArgs.Where(a => a.StartsWith(toComplete, StringComparison.Ordinal)));
                        directive = DirectiveNoFileComp;
                        if (completions.Count == 0) completions.AddRange(final.ArgAliases.Where(a => a.StartsWith(toComplete, StringComparison.Ordinal)));
                    }
                    return (final, completions, directive, null);
                }
            }
        }

        if ((flag is not null && flagCompletion ? flag.Complete : final.ValidArgsFunction) is { } complete)
        {
            (var more, directive) = complete(final, finalArgs, toComplete);
            completions.AddRange(more);
        }
        return (final, completions, directive, null);
    }

    private bool HelpOrVersionGiven => Flags().Lookup("version") is { Changed: true, Annotations: { } v } && v.ContainsKey(SetByCobra)
        || Flags().Lookup(HelpFlagName) is { Changed: true, Annotations: { } h } && h.ContainsKey(SetByCobra);

    private static bool NonCompletable(GoFlag flag) => flag.Hidden || flag.Deprecated.Length > 0;

    private static List<string> FlagNames(GoFlag flag, string toComplete)
    {
        var names = new List<string>();
        if (NonCompletable(flag)) return names;
        if (("--" + flag.Name).StartsWith(toComplete, StringComparison.Ordinal)) names.Add($"--{flag.Name}\t{flag.Usage}");
        if (flag.Shorthand.Length > 0 && ("-" + flag.Shorthand).StartsWith(toComplete, StringComparison.Ordinal)) names.Add($"-{flag.Shorthand}\t{flag.Usage}");
        return names;
    }

    private static List<string> RequiredFlagNames(GoCommand final, string toComplete) =>
        [.. final.InheritedFlags().All().Concat(final.LocalFlags().All())
            .Where(f => !f.Changed && f.Annotations?.ContainsKey(OneRequiredFlag) == true).SelectMany(f => FlagNames(f, toComplete))];

    // cobra's checkIfFlagCompletion: whether the word being completed is the value of a flag ("--http=" or after
    // "--http"); a flag that needs no value takes none, so then it isn't.
    private static (GoFlag? Flag, List<string> Args, string LastArg, string? Error) CheckIfFlagCompletion(GoCommand final, List<string> args, string lastArg)
    {
        if (final.DisableFlagParsing) return (null, args, lastArg, null);
        var name = "";
        var trimmed = args;
        var withEqual = false;
        var original = lastArg;
        if (lastArg.Length > 0 && lastArg[0] == '-')
        {
            var index = lastArg.IndexOf('=');
            if (index < 0) return (null, args, lastArg, null); // a flag name
            name = lastArg[..index].StartsWith("--", StringComparison.Ordinal) ? lastArg[2..index] : lastArg[(index - 1)..index];
            lastArg = lastArg[(index + 1)..];
            withEqual = true;
        }
        if (name.Length == 0 && args is [.., var previous] && IsFlagArg(previous) && !previous.Contains('='))
        {
            name = previous.StartsWith("--", StringComparison.Ordinal) ? previous[2..] : previous[^1..];
            trimmed = args[..^1];
        }
        if (name.Length == 0) return (null, trimmed, lastArg, null);
        if (FindFlag(final, name) is not { } flag) return (null, args, original, $"Subcommand '{final.Name}' does not support flag '{name}'");
        return !withEqual && flag.NoOptDefVal.Length > 0 ? (null, args, lastArg, null) : (flag, trimmed, lastArg, null);
    }

    // cobra's findFlag: a one-letter name is a shorthand.
    private static GoFlag? FindFlag(GoCommand c, string name)
    {
        if (name.Length == 1)
        {
            if ((c.Flags().ShorthandLookup(name) ?? c.InheritedFlags().ShorthandLookup(name)) is not { } flag) return null;
            name = flag.Name;
        }
        return c.Flag(name);
    }

    // Go's %v of a []string: "[a b c]".
    private static string GoList(IEnumerable<string> items) => "[" + string.Join(' ', items) + "]";

    // ---- the completion command ----

    private const string CompletionCommandName = "completion";

    private static (List<string>, long) NoFileCompletions(GoCommand command, IReadOnlyList<string> args, string toComplete) => ([], DirectiveNoFileComp);

    /// <summary>
    /// cobra's InitDefaultCompletionCmd: adds the "completion" command, which prints the completion script of a shell, to
    /// a command with subcommands (or when the arguments call it).
    /// </summary>
    public void InitDefaultCompletionCmd(IReadOnlyList<string> args)
    {
        if (CompletionOptions.DisableDefaultCmd || _commands.Exists(c => c.Name == CompletionCommandName || c.HasAlias(CompletionCommandName))) return;
        var hasSubCommands = _commands.Exists(c => c.Name != ShellCompRequestCmd && c.Name != HelpCommandName);
        var name = Root.Name;
        var completion = new GoCommand
        {
            Use = CompletionCommandName,
            Short = "Generate the autocompletion script for the specified shell",
            Long = $"""
                Generate the autocompletion script for {name} for the specified shell.
                See each sub-command's help for details on how to use the generated script.

                """,
            CheckArgs = NoArgs,
            ValidArgsFunction = NoFileCompletions,
            Hidden = CompletionOptions.HiddenDefaultCmd,
            GroupId = _completionCommandGroupId,
        };
        Add(completion);
        if (!hasSubCommands)
        {
            var (found, rest, error) = TryFind(args);
            if (error is not null || (found.Name != CompletionCommandName && (found.Name != ShellCompRequestCmd || rest.Count <= 1 || rest[0] != CompletionCommandName)))
            {
                Remove(completion);
                return;
            }
        }
        var writer = OutOrStdout;
        var noDescriptions = new GoFlagVar(GoFlagKind.Bool) { Value = CompletionOptions.DisableDescriptions };
        var withFlag = !CompletionOptions.DisableNoDescFlag && !CompletionOptions.DisableDescriptions;
        void Shell(string shell, string help, bool flagsInUseLine, Action<GoCommand, bool> generate)
        {
            var command = new GoCommand
            {
                Use = shell,
                Short = "Generate the autocompletion script for " + shell,
                Long = help,
                CheckArgs = NoArgs,
                DisableFlagsInUseLine = !flagsInUseLine,
                ValidArgsFunction = NoFileCompletions,
                RunE = (cmd, _) =>
                {
                    generate(cmd.Root, !(bool)noDescriptions.Value!);
                    return Task.CompletedTask;
                },
            };
            if (withFlag)
            {
                noDescriptions.Value = false;
                command.Flags().Define(new GoFlagValue(noDescriptions), "no-descriptions", "", "disable completion descriptions");
            }
            completion.Add(command);
        }
        Shell("bash", $"""
            Generate the autocompletion script for the bash shell.

            This script depends on the 'bash-completion' package.
            If it is not installed already, you can install it via your OS's package manager.

            To load completions in your current shell session:

            	source <({name} completion bash)

            To load completions for every new session, execute once:

            #### Linux:

            	{name} completion bash > /etc/bash_completion.d/{name}

            #### macOS:

            	{name} completion bash > $(brew --prefix)/etc/bash_completion.d/{name}

            You will need to start a new shell for this setup to take effect.

            """, false, (root, descriptions) => root.GenBashCompletionV2(writer, descriptions));
        Shell("zsh", $$"""
            Generate the autocompletion script for the zsh shell.

            If shell completion is not already enabled in your environment you will need
            to enable it.  You can execute the following once:

            	echo "autoload -U compinit; compinit" >> ~/.zshrc

            To load completions in your current shell session:

            	source <({{name}} completion zsh)

            To load completions for every new session, execute once:

            #### Linux:

            	{{name}} completion zsh > "${fpath[1]}/_{{name}}"

            #### macOS:

            	{{name}} completion zsh > $(brew --prefix)/share/zsh/site-functions/_{{name}}

            You will need to start a new shell for this setup to take effect.

            """, true, (root, descriptions) => root.GenZshCompletion(writer, descriptions));
        Shell("fish", $"""
            Generate the autocompletion script for the fish shell.

            To load completions in your current shell session:

            	{name} completion fish | source

            To load completions for every new session, execute once:

            	{name} completion fish > ~/.config/fish/completions/{name}.fish

            You will need to start a new shell for this setup to take effect.

            """, true, (root, descriptions) => root.GenFishCompletion(writer, descriptions));
        Shell("powershell", $"""
            Generate the autocompletion script for powershell.

            To load completions in your current shell session:

            	{name} completion powershell | Out-String | Invoke-Expression

            To load completions for every new session, add the output of the above command
            to your powershell profile.

            """, true, (root, descriptions) => root.GenPowerShellCompletion(writer, descriptions));
    }

    // ---- the scripts ----

    private static string RequestCmd(bool descriptions) => descriptions ? ShellCompRequestCmd : ShellCompNoDescRequestCmd;

    private static string ActiveHelpEnv(string name) => EnvName(name, "ACTIVE_HELP");

    public void GenBashCompletionV2(GoWriter w, bool descriptions) => w.Write(Fill(GoCliScripts.BashV2, Name, RequestCmd(descriptions),
        DirectiveError, DirectiveNoSpace, DirectiveNoFileComp, DirectiveFilterFileExt, DirectiveFilterDirs, DirectiveKeepOrder, ActiveHelpMarker));

    public void GenZshCompletion(GoWriter w, bool descriptions) => w.Write(Fill(GoCliScripts.Zsh, Name, RequestCmd(descriptions),
        DirectiveError, DirectiveNoSpace, DirectiveNoFileComp, DirectiveFilterFileExt, DirectiveFilterDirs, DirectiveKeepOrder, ActiveHelpMarker));

    private static string VariableName(string name) => name.Replace('-', '_').Replace(':', '_');

    public void GenFishCompletion(GoWriter w, bool descriptions) => w.Write(
        Fill("# fish completion for %-36[1]s -*- shell-script -*-\n", Name)
        + Fill(GoCliScripts.Fish, VariableName(Name), Name, RequestCmd(descriptions), DirectiveError, DirectiveNoSpace, DirectiveNoFileComp,
            DirectiveFilterFileExt, DirectiveFilterDirs, DirectiveKeepOrder, ActiveHelpEnv(Name)));

    public void GenPowerShellCompletion(GoWriter w, bool descriptions) => w.Write(Fill(GoCliScripts.PowerShell, Name, VariableName(Name), RequestCmd(descriptions),
        DirectiveError, DirectiveNoSpace, DirectiveNoFileComp, DirectiveFilterFileExt, DirectiveFilterDirs, DirectiveKeepOrder, ActiveHelpEnv(Name)));

    // fmt.Sprintf with the verbs the templates use: %s in order, %[n]s and %[n]d, %-36[1]s and %%.
    private static string Fill(string format, params ReadOnlySpan<object> args)
    {
        var sb = new StringBuilder(format.Length + 1024);
        var next = 0;
        for (var i = 0; i < format.Length; i++)
        {
            if (format[i] != '%')
            {
                sb.Append(format[i]);
                continue;
            }
            i++;
            if (format[i] == '%')
            {
                sb.Append('%');
                continue;
            }
            var width = 0;
            if (format[i] == '-')
                for (i++; char.IsAsciiDigit(format[i]); i++) width = width * 10 + format[i] - '0';
            if (format[i] == '[')
            {
                next = 0;
                for (i++; format[i] != ']'; i++) next = next * 10 + format[i] - '0';
                next--;
                i++;
            }
            sb.Append(Rpad(args[next++] is long n ? n.ToString(CultureInfo.InvariantCulture) : (string)args[next - 1], width));
        }
        return sb.ToString();
    }

    /// <summary>cobra's first bash completion script, which holds every command and flag itself.</summary>
    public void GenBashCompletion(GoWriter w)
    {
        var sb = new StringBuilder();
        sb.Append(Fill("# bash completion for %-36[1]s -*- shell-script -*-\n", Name));
        sb.Append(Fill(GoCliScripts.BashPreamble, Name, ShellCompNoDescRequestCmd, DirectiveError, DirectiveNoSpace, DirectiveNoFileComp,
            DirectiveFilterFileExt, DirectiveFilterDirs, ActiveHelpEnv(Name)));
        if (BashCompletionFunction.Length > 0) sb.Append(BashCompletionFunction).Append('\n');
        BashCommand(sb, this);
        var name = Name.Replace(":", "__");
        sb.Append("__start_").Append(name).Append("()\n").Append(Fill(GoCliScripts.BashPostscript, name))
            .Append(Fill(GoCliScripts.BashComplete, name, name, name, name)).Append("# ex: ts=4 sw=4 et filetype=sh\n");
        w.Write(sb.ToString());
    }

    private static void BashCommand(StringBuilder sb, GoCommand c)
    {
        var subs = c.Commands.Where(s => s.IsAvailableCommand || s == c._helpCommand).ToList();
        foreach (var sub in subs) BashCommand(sb, sub);
        var name = c.CommandPath.Replace(" ", "_").Replace(":", "__");
        sb.Append(c.Root == c ? $"_{name}_root_command()\n{{\n" : $"_{name}()\n{{\n");
        sb.Append($"    last_command={Go.Quote(name)}\n\n    command_aliases=()\n\n");

        sb.Append("    commands=()\n");
        foreach (var sub in subs)
        {
            sb.Append($"    commands+=({Go.Quote(sub.Name)})\n");
            if (sub.Aliases.Count == 0) continue;
            sub.Aliases.Sort(StringComparer.Ordinal);
            sb.Append("    if [[ -z \"${BASH_VERSION:-}\" || \"${BASH_VERSINFO[0]:-}\" -gt 3 ]]; then\n");
            foreach (var alias in sub.Aliases)
                sb.Append($"        command_aliases+=({Go.Quote(alias)})\n        aliashash[{Go.Quote(alias)}]={Go.Quote(sub.Name)}\n");
            sb.Append("    fi\n");
        }
        sb.Append('\n');

        sb.Append(GoCliScripts.BashFlags);
        if (c.DisableFlagParsing) sb.Append("    flag_parsing_disabled=1\n");
        var own = c.LocalNonPersistentFlags();
        foreach (var f in c.LocalFlags().All())
        {
            if (NonCompletable(f)) continue;
            BashFlag(sb, f, c);
            if (own.Lookup(f.Name) is null || c.Root.TraverseChildren) continue;
            sb.Append($"    local_nonpersistent_flags+=(\"--{f.Name}\")\n");
            if (f.NoOptDefVal.Length == 0) sb.Append($"    local_nonpersistent_flags+=(\"--{f.Name}=\")\n");
            if (f.Shorthand.Length > 0) sb.Append($"    local_nonpersistent_flags+=(\"-{f.Shorthand}\")\n");
        }
        foreach (var f in c.InheritedFlags().All())
            if (!NonCompletable(f)) BashFlag(sb, f, c);
        sb.Append('\n');

        sb.Append("    must_have_one_flag=()\n");
        foreach (var f in c.LocalFlags().All())
        {
            if (NonCompletable(f) || f.Annotations?.ContainsKey(OneRequiredFlag) != true) continue;
            sb.Append($"    must_have_one_flag+=(\"--{f.Name}{(f.Value.Type == "bool" ? "" : "=")}\")\n");
            if (f.Shorthand.Length > 0) sb.Append($"    must_have_one_flag+=(\"-{f.Shorthand}\")\n");
        }

        sb.Append("    must_have_one_noun=()\n");
        c.ValidArgs.Sort(StringComparer.Ordinal);
        foreach (var value in c.ValidArgs) sb.Append($"    must_have_one_noun+=({Go.Quote(value.Split('\t', 2)[0])})\n");
        if (c.ValidArgsFunction is not null) sb.Append("    has_completion_function=1\n");
        sb.Append("    noun_aliases=()\n");
        c.ArgAliases.Sort(StringComparer.Ordinal);
        foreach (var value in c.ArgAliases) sb.Append($"    noun_aliases+=({Go.Quote(value)})\n");
        sb.Append("}\n\n");
    }

    private static void BashFlag(StringBuilder sb, GoFlag f, GoCommand c)
    {
        // a flag with a completion function calls the program for its values
        if (f.HasComplete) (f.Annotations ??= new(StringComparer.Ordinal))[Custom] = [$"__{c.Root.Name}_handle_go_custom_completion"];
        var needsValue = f.NoOptDefVal.Length == 0;
        sb.Append($"    flags+=(\"--{f.Name}{(needsValue ? "=" : "")}\")\n");
        if (needsValue) sb.Append($"    two_word_flags+=(\"--{f.Name}\")\n");
        BashFlagHandler(sb, "--" + f.Name, f, c);
        if (f.Shorthand.Length == 0) return;
        sb.Append($"    {(needsValue ? "two_word_" : "")}flags+=(\"-{f.Shorthand}\")\n");
        BashFlagHandler(sb, "-" + f.Shorthand, f, c);
    }

    private static void BashFlagHandler(StringBuilder sb, string name, GoFlag f, GoCommand c)
    {
        foreach (var (key, value) in f.Annotations ?? [])
        {
            var handler = key switch
            {
                FilenameExt => Go.Quote(value.Count > 0 ? $"__{c.Root.Name}_handle_filename_extension_flag {string.Join('|', value)}" : "_filedir"),
                Custom => value.Count > 0 ? Go.Quote(string.Join("; ", value)) : ":",
                SubdirsInDir => Go.Quote(value is [var dir] ? $"__{c.Root.Name}_handle_subdirs_in_dir_flag {dir}" : "_filedir -d"),
                _ => null,
            };
            if (handler is not null) sb.Append($"    flags_with_completion+=({Go.Quote(name)})\n    flags_completion+=({handler})\n");
        }
    }
}
