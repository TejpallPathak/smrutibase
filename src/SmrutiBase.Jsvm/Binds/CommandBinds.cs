using SmrutiBase.Jsvm.QuickJs;
using SmrutiBase.Jsvm.Runtime;

namespace SmrutiBase.Jsvm.Binds;

/// <summary>
/// Console commands from a hooks file (B9 phase 2 step 4, part 11): <c>$app.rootCmd</c>, <c>new Command({ use, run, ... })</c>
/// and its flags, PocketBase's cobra.Command and pflag.FlagSet as goja shows them. A command's functions run in the VM
/// that loaded the hooks files, which stays alive for them, so they see their file's variables, as in PocketBase.
/// </summary>
internal static class CommandBinds
{
    /// <summary>A command's flags: its own (<c>cmd.flags()</c>) or the ones for the commands below too (<c>cmd.persistentFlags()</c>).</summary>
    internal sealed class FlagSetView(GoCommand command, bool persistent)
    {
        public GoCommand Command { get; } = command;
        public List<GoFlagSet.Flag> Defined => persistent ? Command.PersistentFlags : Command.OwnFlags;
        public GoFlagSet Values => Command.Parsed ?? Command.Flags();
    }

    // ---- cobra.Command -------------------------------------------------------------------------------------------------

    static readonly (string Name, Func<GoCommand, string> Get, Action<GoCommand, string> Set)[] Texts =
    [
        ("use", c => c.Use, (c, v) => c.Use = v), ("short", c => c.Short, (c, v) => c.Short = v), ("long", c => c.Long, (c, v) => c.Long = v),
        ("example", c => c.Example, (c, v) => c.Example = v), ("version", c => c.Version, (c, v) => c.Version = v),
        ("deprecated", c => c.Deprecated, (c, v) => c.Deprecated = v),
    ];

    static readonly (string Name, Func<GoCommand, bool> Get, Action<GoCommand, bool> Set)[] Switches =
    [
        ("hidden", c => c.Hidden, (c, v) => c.Hidden = v), ("silenceUsage", c => c.SilenceUsage, (c, v) => c.SilenceUsage = v),
        ("disableFlagParsing", c => c.DisableFlagParsing, (c, v) => c.DisableFlagParsing = v),
        ("disableFlagsInUseLine", c => c.DisableFlagsInUseLine, (c, v) => c.DisableFlagsInUseLine = v),
    ];

    // The functions, each with whether Go's returns an error (a throw is then the command's error, else a panic).
    static readonly (string Name, bool Error, Action<GoCommand, Func<GoCommand, IReadOnlyList<string>, Task>?> Set)[] Functions =
    [
        ("args", true, (c, f) => c.CheckArgs = f),
        ("persistentPreRun", false, (c, f) => c.PersistentPreRun = f), ("persistentPreRunE", true, (c, f) => c.PersistentPreRun = f),
        ("preRun", false, (c, f) => c.PreRun = f), ("preRunE", true, (c, f) => c.PreRun = f),
        ("run", false, SetRun), ("runE", true, SetRun),
        ("postRun", false, (c, f) => c.PostRun = f), ("postRunE", true, (c, f) => c.PostRun = f),
        ("persistentPostRun", false, (c, f) => c.PersistentPostRun = f), ("persistentPostRunE", true, (c, f) => c.PersistentPostRun = f),
    ];

    static void SetRun(GoCommand c, Func<GoCommand, IReadOnlyList<string>, Task>? f) => c.Run = f is null ? null : (_, args) => f(c, args);

    // cobra's fields without an effect here, kept as they were set
    static readonly string[] Others =
        ["suggestFor", "groupID", "validArgsFunction", "argAliases", "bashCompletionFunction", "annotations", "silenceErrors",
         "disableAutoGenTag", "disableSuggestions", "suggestionsMinimumDistance", "traverseChildren"];

    static readonly JsClass<GoCommand> CommandClass = Members(new JsClass<GoCommand>("Command"));

    static JsClass<GoCommand> Members(JsClass<GoCommand> cls)
    {
        foreach (var (name, get, set) in Texts) cls.Property(name, (vm, c) => vm.NewString(get(c)), (vm, c, v) => set(c, JsConvert.String(vm, v)));
        foreach (var (name, get, set) in Switches) cls.Property(name, (_, c) => JSValue.Bool(get(c)), (vm, c, v) => set(c, vm.ToBoolean(v)));
        foreach (var (name, _, _) in Functions) cls.Property(name, (vm, c) => vm.ToJs(c.Extra.GetValueOrDefault(name)), (vm, c, v) => SetField(vm, c, name, v));
        foreach (var name in Others) cls.Property(name, (vm, c) => vm.ToJs(c.Extra.GetValueOrDefault(name)), (vm, c, v) => SetField(vm, c, name, v));
        return cls
            .Property("aliases", (vm, c) => vm.ToJs(c.Aliases.ToList()), (vm, c, v) => SetField(vm, c, "aliases", v))
            .Property("validArgs", (vm, c) => vm.ToJs(c.ValidArgs.ToList()), (vm, c, v) => SetField(vm, c, "validArgs", v))
            .Method("name", 0, (c, x) => c.Vm.NewString(x.Name))
            .Method("calledAs", 0, (c, x) => c.Vm.NewString(x.CalledAs))
            .Method("commandPath", 0, (c, x) => c.Vm.NewString(x.CommandPath))
            .Method("useLine", 0, (c, x) => c.Vm.NewString(x.UseLine()))
            .Method("usageString", 0, (c, x) => c.Vm.NewString(x.UsageString()))
            .Action("help", 0, (_, x) => Console.Out.Write(x.HelpString()))
            .Action("usage", 0, (_, x) => Console.Error.Write(x.UsageString()))
            .Method("parent", 0, (c, x) => c.Return(x.Parent))
            .Method("root", 0, (c, x) => c.Return(x.Root))
            .Method("hasParent", 0, (_, x) => JSValue.Bool(x.Parent is not null))
            .Method("hasSubCommands", 0, (_, x) => JSValue.Bool(x.Commands.Count > 0))
            .Method("hasAvailableSubCommands", 0, (_, x) => JSValue.Bool(x.Commands.Any(s => s.IsAvailableCommand)))
            .Method("isAvailableCommand", 0, (_, x) => JSValue.Bool(x.IsAvailableCommand))
            .Method("runnable", 0, (_, x) => JSValue.Bool(x.Runnable))
            .Method("hasAlias", 1, (c, x) => JSValue.Bool(x.Aliases.Contains(c.String(0), StringComparer.Ordinal)))
            .Method("commands", 0, (c, x) => c.Return(x.Commands.OrderBy(s => s.Name, StringComparer.Ordinal).ToList()))
            .Action("addCommand", 1, (c, x) =>
            {
                for (var i = 0; i < c.Count; i++)
                {
                    var command = CommandArg(c, i);
                    if (ReferenceEquals(command, x)) throw new GoPanicException("Command can't be a child of itself");
                    x.Add(command);
                }
            })
            .Action("removeCommand", 1, (c, x) =>
            {
                for (var i = 0; i < c.Count; i++)
                    if (CommandArg(c, i) is var command && x.Commands.Contains(command)) x.Remove(command);
            })
            .Method("flags", 0, (c, x) => c.Return(new FlagSetView(x, persistent: false)))
            .Method("persistentFlags", 0, (c, x) => c.Return(new FlagSetView(x, persistent: true)))
            .Action("markFlagRequired", 1, (c, x) => Require(x.OwnFlags, c.String(0)))
            .Action("markPersistentFlagRequired", 1, (c, x) => Require(x.PersistentFlags, c.String(0)))
            .Method("context", 0, (c, _) => c.Return(GoContext.Background))
            .UnsupportedMethods("execute", "executeC", "executeContext", "find", "traverse", "setArgs", "setOut", "setErr", "setIn",
                "setHelpFunc", "setUsageFunc", "setHelpTemplate", "setUsageTemplate", "setVersionTemplate", "setHelpCommand", "localFlags",
                "inheritedFlags", "registerFlagCompletionFunc", "markFlagsMutuallyExclusive", "markFlagsRequiredTogether",
                "markFlagsOneRequired", "addGroup", "print", "println", "printf", "printErr", "printErrln", "printErrf")
            .Json(_ => "{}");
    }

    static GoCommand CommandArg(JsCall c, int index) => c.Host<GoCommand>(index)
        ?? (c[index].IsNullish ? throw new GoPanicException(GoStructs.NilPanic)
            : throw SecurityBinds.Param(index, "could not convert " + SecurityBinds.GoString(c.Vm, c[index]) + " to cobra.Command"));

    static void Require(List<GoFlagSet.Flag> flags, string name)
    {
        var i = flags.FindIndex(f => f.Name == name);
        if (i < 0) throw new GoError("no such flag -" + name);
        flags[i] = flags[i] with { Required = true };
    }

    static void SetField(JsVm vm, GoCommand c, string name, JSValue v)
    {
        if (Array.Find(Texts, t => t.Name == name) is { Name: not null } text) text.Set(c, JsConvert.String(vm, v));
        else if (Array.Find(Switches, t => t.Name == name) is { Name: not null } flag) flag.Set(c, vm.ToBoolean(v));
        else if (name == "aliases") c.Aliases = Strings(vm, v);
        else if (name == "validArgs") c.ValidArgs = Strings(vm, v);
        else if (Array.Find(Functions, f => f.Name == name) is { Name: not null } function)
        {
            if (v.IsNullish)
            {
                c.Extra.Remove(name);
                function.Set(c, null);
                return;
            }
            if (!vm.IsFunction(v)) throw new JsErrorException(JsErrorKind.TypeError, "could not convert " + SecurityBinds.GoString(vm, v) + " to func(*cobra.Command, []string)");
            var fn = JsRuntime.Of(vm).Keep(v);
            c.Extra[name] = new JsValueBox(fn);
            function.Set(c, (cmd, args) =>
            {
                Call(vm, fn, cmd, args, function.Error);
                return Task.CompletedTask;
            });
        }
        else if (Array.IndexOf(Others, name) >= 0) c.Extra[name] = JsConvert.Export(vm, v);
    }

    static string[] Strings(JsVm vm, JSValue v) =>
        JsConvert.Export(vm, v) is System.Collections.IEnumerable items and not string ? [.. items.Cast<object?>().Select(GoCast.ToString)] : [];

    // fn(cmd, args). Where Go's function returns an error, a throw or a returned error is the command's; elsewhere goja
    // panics with the exception.
    static void Call(JsVm vm, JSValue fn, GoCommand command, IReadOnlyList<string> args, bool error)
    {
        var cmd = vm.ToJs(command);
        var list = vm.ToJs(args.ToList());
        var result = JSValue.Undefined;
        try
        {
            result = vm.Call(fn, JSValue.Undefined, cmd, list);
            if (error && vm.GetHost(result) is Exception returned) throw returned;
        }
        catch (Exception e) when (e is not (OperationCanceledException or GoCommandPanicException))
        {
            var text = JsvmPlugin.ErrorText(e);
            throw error && e is not GoPanicException ? new GoCommandException(text) : new GoCommandPanicException(text);
        }
        finally
        {
            vm.Free(cmd);
            vm.Free(list);
            vm.Free(result);
        }
    }

    // ---- pflag.FlagSet -------------------------------------------------------------------------------------------------

    static readonly JsClass<FlagSetView> FlagSetClass = FlagMembers(new JsClass<FlagSetView>("FlagSet"));

    static JsClass<FlagSetView> FlagMembers(JsClass<FlagSetView> cls)
    {
        foreach (var (name, kind) in ((string, GoFlagSet.Kind)[])
                 [("string", GoFlagSet.Kind.String), ("bool", GoFlagSet.Kind.Bool), ("int", GoFlagSet.Kind.Int), ("stringSlice", GoFlagSet.Kind.StringSlice)])
        {
            // flags.string(name, value, usage) and flags.stringP(name, shorthand, value, usage)
            cls.Action(name, 3, (c, f) => Define(c, f, kind, "", 1));
            cls.Action(name + "P", 4, (c, f) => Define(c, f, kind, c.String(1), 2));
        }
        return cls
            .Method("getString", 1, (c, f) => c.Vm.NewString(Value(f, c.String(0), GoFlagSet.Kind.String).Get(c.String(0))))
            .Method("getBool", 1, (c, f) => JSValue.Bool(Value(f, c.String(0), GoFlagSet.Kind.Bool).GetBool(c.String(0))))
            .Method("getInt", 1, (c, f) => JSValue.Number(Value(f, c.String(0), GoFlagSet.Kind.Int).GetInt(c.String(0))))
            .Method("getStringSlice", 1, (c, f) => c.Return(Value(f, c.String(0), GoFlagSet.Kind.StringSlice).GetStrings(c.String(0)).ToList()))
            .Method("changed", 1, (c, f) => JSValue.Bool(f.Values.Changed(c.String(0))))
            .Action("set", 2, (c, f) => f.Values.SetValue(c.String(0), c.String(1)))
            .Method("args", 0, (c, f) => c.Return(f.Values.Args.ToList()))
            .Method("arg", 1, (c, f) => c.Vm.NewString(c.Int(0) is var i and >= 0 && i < f.Values.Args.Count ? f.Values.Args[(int)i] : ""))
            .Method("nArg", 0, (_, f) => JSValue.Int32(f.Values.Args.Count))
            .Method("nFlag", 0, (_, f) => JSValue.Int32(f.Values.Given))
            .Method("parsed", 0, (_, f) => JSValue.Bool(f.Command.Parsed is not null))
            .Method("hasFlags", 0, (_, f) => JSValue.Bool(f.Defined.Count > 0))
            .Method("lookup", 1, (c, f) => f.Values.Lookup(c.String(0)) is not { } flag ? JSValue.Null : c.Return(new Dictionary<string, object?>
            {
                ["name"] = flag.Name, ["shorthand"] = flag.Shorthand == '\0' ? "" : flag.Shorthand.ToString(), ["usage"] = flag.Usage,
                ["defValue"] = flag.DefValue, ["changed"] = f.Values.Changed(flag.Name),
            }))
            .UnsupportedMethods("float64", "float64P", "getFloat64", "int64", "int64P", "getInt64", "uint", "uintP", "getUint", "duration", "durationP",
                "getDuration", "stringArray", "stringArrayP", "getStringArray", "intSlice", "intSliceP", "getIntSlice", "count", "countP", "getCount",
                "stringVar", "stringVarP", "boolVar", "boolVarP", "intVar", "intVarP", "var", "varP", "parse", "parseAll", "visit", "visitAll",
                "markHidden", "markDeprecated", "markShorthandDeprecated", "shorthandLookup", "addFlag", "addFlagSet", "setInterspersed", "sortFlags")
            .Json(_ => "{}");
    }

    static void Define(JsCall c, FlagSetView f, GoFlagSet.Kind kind, string shorthand, int at)
    {
        var name = c.String(0);
        if (f.Defined.Any(x => x.Name == name)) throw new GoPanicException(f.Command.Name + " flag redefined: " + name);
        if (shorthand.Length > 1) throw new GoPanicException(Go.Quote(shorthand) + " shorthand is more than one ASCII character");
        var value = kind switch
        {
            GoFlagSet.Kind.Bool => c.Bool(at) ? "true" : "false",
            GoFlagSet.Kind.Int => c.Int(at).ToString(System.Globalization.CultureInfo.InvariantCulture),
            GoFlagSet.Kind.StringSlice => "[" + string.Join(',', Strings(c.Vm, c[at])) + "]",
            _ => c.String(at),
        };
        f.Defined.Add(new(name, kind, c.String(at + 1), value, shorthand.Length == 0 ? '\0' : shorthand[0]));
    }

    static GoFlagSet Value(FlagSetView f, string name, GoFlagSet.Kind kind)
    {
        var values = f.Values;
        var flag = values.Lookup(name) ?? throw new GoError("flag accessed but not defined: " + name);
        return flag.Type == kind ? values : throw new GoError($"trying to get {TypeName(kind)} value of flag of type {TypeName(flag.Type)}");
    }

    static string TypeName(GoFlagSet.Kind kind) => kind switch
    {
        GoFlagSet.Kind.Bool => "bool",
        GoFlagSet.Kind.Int => "int",
        GoFlagSet.Kind.StringSlice => "stringSlice",
        _ => "string",
    };

    // ---- registration --------------------------------------------------------------------------------------------------

    public static void Init()
    {
        GC.KeepAlive(CommandClass);
        GC.KeepAlive(FlagSetClass);
    }

    /// <summary><c>new Command(data)</c>, in every VM.</summary>
    public static void Bind(JsRuntime rt) => CoreBinds.Constructor(rt, "Command", 1, CommandClass, (vm, args) =>
    {
        var command = new GoCommand { Use = "" };
        var data = JsVm.Arg(args, 0);
        if (!data.IsObject) return command;
        foreach (var name in vm.Keys(data))
        {
            var value = vm.Get(data, name);
            try
            {
                SetField(vm, command, name, value);
            }
            finally
            {
                vm.Free(value);
            }
        }
        return command;
    });
}
