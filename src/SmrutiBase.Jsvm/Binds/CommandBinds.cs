using System.Text;
using SmrutiBase.Jsvm.QuickJs;
using SmrutiBase.Jsvm.Runtime;
using SmrutiBase.Jsvm.Template;

namespace SmrutiBase.Jsvm.Binds;

using static GoStructs;
using GoKind = SmrutiBase.Jsvm.Template.GoKind;

/// <summary>What a script gave a command to write to: an *os.File, a blob writer or the response.</summary>
internal sealed class ScriptWriter(object original, Func<ReadOnlyMemory<byte>, int> write) : GoWriter
{
    public object Original { get; } = original;

    public override void Write(string text) => write(Encoding.UTF8.GetBytes(text));
}

/// <summary>
/// Console commands (B9): <c>$app.rootCmd</c> and <c>new Command({ use, run, ... })</c>, spf13/cobra's *cobra.Command as goja
/// shows it, with all its fields and methods, on the port in Core/GoCli.cs. A command's functions run in the VM that made
/// the command (the one that loaded the hooks files stays alive for them), so they see their file's variables. The flags
/// are in FlagBinds.cs.
/// </summary>
internal static class CommandBinds
{
    const string FuncStub = "reflect.makeFuncStub", Pkg = "github.com/spf13/cobra.(*Command).";

    // ---- helpers ---------------------------------------------------------------------------------------------------------

    static GoCommand C(object s) => (GoCommand)s;

    /// <summary>A Go method; what a script's own function threw inside it is thrown on as it was.</summary>
    internal static GoMethod Method<T>(string name, int length, JsMember<T> body) => new(name, length, (vm, self, args) =>
    {
        try
        {
            return body(new JsCall(vm, JSValue.Undefined, args), (T)self);
        }
        catch (Exception e) when (ScriptFunction.Thrown(e) is { } thrown)
        {
            throw thrown;
        }
    });

    internal static GoMethod Action<T>(string name, int length, Action<JsCall, T> body) => Method<T>(name, length, (c, self) =>
    {
        body(c, self);
        return JSValue.Undefined;
    });

    static GoMethod M(string name, int length, JsMember<GoCommand> body) => Method(name, length, body);
    static GoMethod A(string name, int length, Action<JsCall, GoCommand> body) => Action(name, length, body);
    static GoMethod Is(string name, Func<GoCommand, bool> body) => M(name, 0, (_, c) => JSValue.Bool(body(c)));
    static GoMethod Text(string name, Func<GoCommand, string> body) => M(name, 0, (x, c) => x.Vm.NewString(body(c)));

    /// <summary>A function for a script, unwrapping what another script function threw.</summary>
    internal static JSValue Function(JsVm vm, string name, int length, JsMember<object?> body) => vm.NewFunction(name, length, (v, _, args) =>
    {
        try
        {
            return body(new JsCall(v, JSValue.Undefined, args), null);
        }
        catch (Exception e) when (ScriptFunction.Thrown(e) is { } thrown)
        {
            throw thrown;
        }
    });

    internal static string Str(JsCall c, int index) => OsBinds.Str(c.Vm, c.Args, index);

    /// <summary>A Go <c>[]string</c> from an array (null and undefined: none), or why it isn't one.</summary>
    internal static List<string>? Strings(JsVm vm, JSValue v, out string? error)
    {
        error = null;
        if (v.IsNullish) return null;
        if (!vm.IsArray(v))
        {
            error = "could not convert " + SecurityBinds.GoString(vm, v) + " to []string";
            return null;
        }
        var list = new List<string>();
        var n = vm.Length(v);
        for (uint i = 0; i < n; i++)
        {
            var item = vm.GetIndex(v, i);
            try
            {
                list.Add(item.IsNullish ? "" : SecurityBinds.GoString(vm, item));
            }
            finally
            {
                vm.Free(item);
            }
        }
        return list;
    }

    /// <summary>A <c>[]string</c> parameter.</summary>
    internal static List<string>? StringsArg(JsCall c, int index)
    {
        var list = Strings(c.Vm, c[index], out var error);
        return error is null ? list : throw SecurityBinds.Param(index, error);
    }

    /// <summary>A function parameter, or null; anything else is goja's TypeError with the Go type.</summary>
    internal static ScriptFunction? FunctionArg(JsCall c, int index, string goType)
    {
        if (c[index].IsNullish) return null;
        return c.Vm.IsFunction(c[index]) ? new ScriptFunction(c.Vm, c[index])
            : throw SecurityBinds.Param(index, "could not convert " + SecurityBinds.GoString(c.Vm, c[index]) + " to " + goType);
    }

    // ---- writers and readers -----------------------------------------------------------------------------------------------

    static GoFile? s_stdin, s_stdout, s_stderr;

    static GoFile Stdin => s_stdin ??= GoFile.FromHandle(Console.OpenStandardInputHandle(), "/dev/stdin", write: false);
    static GoFile Stdout => s_stdout ??= GoFile.FromHandle(Console.OpenStandardOutputHandle(), "/dev/stdout", write: true);
    static GoFile Stderr => s_stderr ??= GoFile.FromHandle(Console.OpenStandardErrorHandle(), "/dev/stderr", write: true);

    /// <summary>A writer as a script sees it: what it gave, or the program's *os.File.</summary>
    internal static JSValue WriterValue(JsVm vm, GoWriter writer) => vm.ToJs(writer switch
    {
        ScriptWriter w => w.Original,
        _ when writer == GoWriter.Stdout => Stdout,
        _ when writer == GoWriter.Stderr => Stderr,
        _ => writer,
    });

    /// <summary>An io.Writer parameter; null for null.</summary>
    internal static GoWriter? WriterArg(JsCall c, int index)
    {
        if (c[index].IsNullish) return null;
        return c.Vm.GetHost(c[index]) switch
        {
            GoWriter w => w,
            GoFile f when f == s_stdout => GoWriter.Stdout,
            GoFile f when f == s_stderr => GoWriter.Stderr,
            { } host and (GoFile or Blob.BlobWriter or HttpBinds.ResponseView) => new ScriptWriter(host, FilesystemBinds.Writer(c.Vm, c.Args, index)),
            _ => throw SecurityBinds.Param(index, "could not convert " + SecurityBinds.GoString(c.Vm, c[index]) + " to io.Writer"),
        };
    }

    static GoWriter Writer(JsCall c, int index) => WriterArg(c, index) ?? throw new GoPanicException(NilPanic);

    static object? ReaderArg(JsCall c, int index) => c[index].IsNullish ? null : FilesystemBinds.Reader(c.Vm, c.Args, index);

    static readonly JsClass<GoTextBuffer> BufferClass = Struct<GoTextBuffer>(new("bytes.Buffer", [],
    [
        Method<GoTextBuffer>("len", 0, (_, b) => JSValue.Int32(Encoding.UTF8.GetByteCount(b.ToString()))),
        Method<GoTextBuffer>("string", 0, (c, b) => c.Vm.NewString(b.ToString())),
        Method<GoTextBuffer>("writeString", 1, (c, b) =>
        {
            var text = Str(c, 0);
            b.Write(text);
            return JSValue.Int32(Encoding.UTF8.GetByteCount(text));
        }),
    ]));

    // PocketBase's nopWrite, the root command's error writer
    static readonly JsClass<GoWriter> WriterClass = Struct<GoWriter>(new("pocketbase.nopWrite", [],
        [Method<GoWriter>("write", 1, (_, _) => JSValue.Int32(0))]));

    // ---- a command's functions ----------------------------------------------------------------------------------------------

    static string FuncType(bool error) => "func(*cobra.Command, []string)" + (error ? " error" : "");

    static GoField Hook(string name, bool error, Func<GoCommand, GoCommandFunc?> get, Action<GoCommand, GoCommandFunc?> set) => new(name,
        (vm, s) => get(C(s)) is not { } f ? JSValue.Null : Function(vm, FuncStub, 2, (c, _) =>
        {
            var command = CommandArg(c, 0);
            var args = StringsArg(c, 1) ?? [];
            ThreadPump.Run(() => f(command, args));
            return JSValue.Undefined;
        }),
        (vm, s, v) => FieldFunction(vm, v, FuncType(error), f => set(C(s), f is null ? null : error
            ? (command, args) =>
            {
                f.CallForError(command, args.ToList());
                return Task.CompletedTask;
            }
            : (command, args) =>
            {
                f.CallOrPanic(command, args.ToList());
                return Task.CompletedTask;
            })));

    /// <summary>Sets a function field: null or undefined clears it, anything but a function is goja's conversion error.</summary>
    internal static void FieldFunction(JsVm vm, JSValue v, string goType, Action<ScriptFunction?> set)
    {
        if (v.IsNullish) set(null);
        else if (vm.IsFunction(v)) set(new ScriptFunction(vm, v));
        else FilesystemBinds.Fail(vm, "could not convert " + SecurityBinds.GoString(vm, v) + " to " + goType);
    }

    const string CompletionType = "func(*cobra.Command, []string, string) ([]string, cobra.ShellCompDirective)";

    static JSValue CompletionValue(JsVm vm, GoCompletionFunc? f) => f is null ? JSValue.Null : Function(vm, FuncStub, 3, (c, _) =>
    {
        var (completions, directive) = f(CommandArg(c, 0), StringsArg(c, 1) ?? [], Str(c, 2));
        return c.Return(new List<object?> { completions, directive });
    });

    // goja converts only the first of a Go function's results from what a script returns, so the whole value a script
    // returns is the choices, and the directive is always 0.
    static GoCompletionFunc? Completion(ScriptFunction? f) => f is null ? null : (command, args, toComplete) =>
        (f.CallOrPanic((vm, r) => Strings(vm, r, out var error) is var list && error is not null ? throw new GoPanicException(error) : list ?? [], command, args.ToList(), toComplete),
            GoCommand.DirectiveDefault);

    /// <summary>A *cobra.Command parameter: a command, or one made from a plain object's fields.</summary>
    static GoCommand CommandArg(JsCall c, int index)
    {
        if (c.Host<GoCommand>(index) is { } command) return command;
        if (c[index].IsNullish) throw new GoPanicException(NilPanic);
        if (c.Vm.GetHost(c[index]) is not null || !c[index].IsObject || c.Vm.IsFunction(c[index]) || c.Vm.IsArray(c[index]))
            throw SecurityBinds.Param(index, "could not convert " + SecurityBinds.GoString(c.Vm, c[index]) + " to cobra.Command");
        return FromObject(c.Vm, c[index]);
    }

    static GoCommand[] CommandArgs(JsCall c)
    {
        var commands = new GoCommand[c.Count];
        for (var i = 0; i < commands.Length; i++) commands[i] = CommandArg(c, i);
        return commands;
    }

    static GoCommand FromObject(JsVm vm, JSValue data)
    {
        var command = new GoCommand();
        SetFields(vm, data, command, CommandType.Fields);
        return command;
    }

    // the fields a plain object has, set as goja's Object.Set does (a value that doesn't fit is left out)
    static void SetFields(JsVm vm, JSValue data, object target, GoField[] fields)
    {
        if (!data.IsObject) return;
        foreach (var name in vm.Keys(data))
        {
            if (Array.Find(fields, f => f.Name == name) is not { } field) continue;
            var value = vm.Get(data, name);
            try
            {
                field.Set(vm, target, value);
            }
            catch (JsErrorException) { }
            finally
            {
                vm.Free(value);
            }
        }
    }

    // ---- the fields -------------------------------------------------------------------------------------------------------

    static GoField TextField(string name, Func<GoCommand, string> get, Action<GoCommand, string> set) =>
        new(name, (vm, s) => vm.NewString(get(C(s))), (vm, s, v) => set(C(s), FilesystemBinds.Str(vm, v)));

    static GoField Switch(string name, Func<GoCommand, bool> get, Action<GoCommand, bool> set) =>
        new(name, (_, s) => JSValue.Bool(get(C(s))), (vm, s, v) => set(C(s), vm.ToBoolean(v)));

    static GoField Words(string name, Func<GoCommand, List<string>> get, Action<GoCommand, List<string>> set) =>
        new(name, (vm, s) => LiveViews.NewList(vm, new SliceField(get(C(s))), SliceKind.Strings), (vm, s, v) =>
        {
            var list = Strings(vm, v, out var error);
            if (error is null) set(C(s), list ?? []);
            else FilesystemBinds.Fail(vm, error);
        });

    static readonly GoField[] OptionFields =
    [
        Option("disableDefaultCmd", o => o.DisableDefaultCmd, (o, v) => o.DisableDefaultCmd = v),
        Option("disableNoDescFlag", o => o.DisableNoDescFlag, (o, v) => o.DisableNoDescFlag = v),
        Option("disableDescriptions", o => o.DisableDescriptions, (o, v) => o.DisableDescriptions = v),
        Option("hiddenDefaultCmd", o => o.HiddenDefaultCmd, (o, v) => o.HiddenDefaultCmd = v),
        new("defaultShellCompDirective", (vm, s) => ((GoCompletionOptions)s).DefaultShellCompDirective is { } d ? vm.ToJs(d) : JSValue.Null,
            (vm, s, v) => ((GoCompletionOptions)s).DefaultShellCompDirective = v.IsNullish ? null : SecurityBinds.GoInt64(vm, v)),
    ];

    static GoField Option(string name, Func<GoCompletionOptions, bool> get, Action<GoCompletionOptions, bool> set) =>
        new(name, (_, s) => JSValue.Bool(get((GoCompletionOptions)s)), (vm, s, v) => set((GoCompletionOptions)s, vm.ToBoolean(v)));

    static readonly JsClass<GoCompletionOptions> OptionsClass = Struct<GoCompletionOptions>(new("cobra.CompletionOptions", OptionFields,
        [Action<GoCompletionOptions>("setDefaultShellCompDirective", 1, (c, o) => o.DefaultShellCompDirective = SecurityBinds.GoInt64(c.Vm, c[0]))]));

    static readonly GoField[] GroupFields =
    [
        new("id", (vm, s) => vm.NewString(((GoCommandGroup)s).Id), (vm, s, v) => ((GoCommandGroup)s).Id = FilesystemBinds.Str(vm, v)),
        new("title", (vm, s) => vm.NewString(((GoCommandGroup)s).Title), (vm, s, v) => ((GoCommandGroup)s).Title = FilesystemBinds.Str(vm, v)),
    ];

    static readonly JsClass<GoCommandGroup> GroupClass = Struct<GoCommandGroup>(new("cobra.Group", GroupFields, []));

    // a struct field set from a plain object: its fields go into the struct there is, as goja converts it
    static GoField StructField(string name, Func<GoCommand, object> get, GoField[] fields) =>
        new(name, (vm, s) => vm.ToJs(get(C(s))), (vm, s, v) =>
        {
            if (vm.GetHost(v) is { } host && host.GetType() == get(C(s)).GetType())
            {
                foreach (var f in fields)
                {
                    var value = f.Get(vm, host);
                    f.Set(vm, get(C(s)), value);
                    vm.Free(value);
                }
            }
            else if (v.IsObject) SetFields(vm, v, get(C(s)), fields);
            else if (!v.IsNullish) FilesystemBinds.Fail(vm, "could not convert " + SecurityBinds.GoString(vm, v) + " to struct");
        });

    static readonly GoType CommandType = new("cobra.Command",
    [
        TextField("use", c => c.Use, (c, v) => c.Use = v),
        Words("aliases", c => c.Aliases, (c, v) => c.Aliases = v),
        Words("suggestFor", c => c.SuggestFor, (c, v) => c.SuggestFor = v),
        TextField("short", c => c.Short, (c, v) => c.Short = v),
        TextField("groupID", c => c.GroupId, (c, v) => c.GroupId = v),
        TextField("long", c => c.Long, (c, v) => c.Long = v),
        TextField("example", c => c.Example, (c, v) => c.Example = v),
        Words("validArgs", c => c.ValidArgs, (c, v) => c.ValidArgs = v),
        new("validArgsFunction", (vm, s) => CompletionValue(vm, C(s).ValidArgsFunction),
            (vm, s, v) => FieldFunction(vm, v, CompletionType, f => C(s).ValidArgsFunction = Completion(f))),
        Hook("args", true, c => c.CheckArgs, (c, f) => c.CheckArgs = f),
        Words("argAliases", c => c.ArgAliases, (c, v) => c.ArgAliases = v),
        TextField("bashCompletionFunction", c => c.BashCompletionFunction, (c, v) => c.BashCompletionFunction = v),
        TextField("deprecated", c => c.Deprecated, (c, v) => c.Deprecated = v),
        new("annotations", (vm, s) => MailBinds.NewMapView(JsRuntime.Of(vm), C(s).Annotations), (vm, s, v) =>
        {
            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            if (v.IsObject && JsConvert.Export(vm, v) is Dictionary<string, object?> given)
                foreach (var (key, value) in given) map[key] = GoCast.ToString(value);
            else if (!v.IsNullish)
            {
                FilesystemBinds.Fail(vm, "could not convert " + SecurityBinds.GoString(vm, v) + " to map[string]string");
                return;
            }
            C(s).Annotations = map;
        }),
        TextField("version", c => c.Version, (c, v) => c.Version = v),
        Hook("persistentPreRun", false, c => c.PersistentPreRun, (c, f) => c.PersistentPreRun = f),
        Hook("persistentPreRunE", true, c => c.PersistentPreRunE, (c, f) => c.PersistentPreRunE = f),
        Hook("preRun", false, c => c.PreRun, (c, f) => c.PreRun = f),
        Hook("preRunE", true, c => c.PreRunE, (c, f) => c.PreRunE = f),
        Hook("run", false, c => c.Run, (c, f) => c.Run = f),
        Hook("runE", true, c => c.RunE, (c, f) => c.RunE = f),
        Hook("postRun", false, c => c.PostRun, (c, f) => c.PostRun = f),
        Hook("postRunE", true, c => c.PostRunE, (c, f) => c.PostRunE = f),
        Hook("persistentPostRun", false, c => c.PersistentPostRun, (c, f) => c.PersistentPostRun = f),
        Hook("persistentPostRunE", true, c => c.PersistentPostRunE, (c, f) => c.PersistentPostRunE = f),
        StructField("fParseErrWhitelist", c => c.FlagErrors, FlagBinds.AllowlistFields),
        StructField("completionOptions", c => c.CompletionOptions, OptionFields),
        Switch("traverseChildren", c => c.TraverseChildren, (c, v) => c.TraverseChildren = v),
        Switch("hidden", c => c.Hidden, (c, v) => c.Hidden = v),
        Switch("silenceErrors", c => c.SilenceErrors, (c, v) => c.SilenceErrors = v),
        Switch("silenceUsage", c => c.SilenceUsage, (c, v) => c.SilenceUsage = v),
        Switch("disableFlagParsing", c => c.DisableFlagParsing, (c, v) => c.DisableFlagParsing = v),
        Switch("disableAutoGenTag", c => c.DisableAutoGenTag, (c, v) => c.DisableAutoGenTag = v),
        Switch("disableFlagsInUseLine", c => c.DisableFlagsInUseLine, (c, v) => c.DisableFlagsInUseLine = v),
        Switch("disableSuggestions", c => c.DisableSuggestions, (c, v) => c.DisableSuggestions = v),
        new("suggestionsMinimumDistance", (vm, s) => vm.ToJs(C(s).SuggestionsMinimumDistance), (vm, s, v) => C(s).SuggestionsMinimumDistance = SecurityBinds.GoInt64(vm, v)),
    ],
    [
        // ---- the methods, in Go's name order ----
        A("addCommand", 1, (x, c) => c.Add(CommandArgs(x))),
        A("addGroup", 1, (x, c) =>
        {
            for (var i = 0; i < x.Count; i++)
            {
                var group = x.Host<GoCommandGroup>(i);
                if (group is null)
                {
                    if (x[i].IsNullish) throw new GoPanicException(NilPanic);
                    if (!x[i].IsObject) throw SecurityBinds.Param(i, "could not convert " + SecurityBinds.GoString(x.Vm, x[i]) + " to cobra.Group");
                    SetFields(x.Vm, x[i], group = new GoCommandGroup(), GroupFields);
                }
                c.AddGroup(group);
            }
        }),
        Is("allChildCommandsHaveGroup", c => c.AllChildCommandsHaveGroup),
        M("argsLenAtDash", 0, (_, c) => JSValue.Int32(c.Flags().ArgsLenAtDash)),
        Text("calledAs", c => c.CalledAs),
        Text("commandPath", c => c.CommandPath),
        M("commandPathPadding", 0, (_, c) => JSValue.Int32(c.CommandPathPadding)),
        M("commands", 0, (x, c) => x.Return(c.Commands.ToList())),
        M("containsGroup", 1, (x, c) => JSValue.Bool(c.ContainsGroup(Str(x, 0)))),
        M("context", 0, (x, c) => x.Return(c.Context)),
        A("debugFlags", 0, (_, c) => c.DebugFlags()),
        Text("displayName", c => c.DisplayName),
        M("errOrStderr", 0, (x, c) => WriterValue(x.Vm, c.ErrOrStderr)),
        Text("errPrefix", c => c.ErrPrefix),
        A("execute", 0, (_, c) => Execute(c)),
        M("executeC", 0, (x, c) => x.Return(Execute(c))),
        A("executeContext", 1, (x, c) =>
        {
            c.Context = ContextArg(x);
            Execute(c);
        }),
        M("executeContextC", 1, (x, c) =>
        {
            c.Context = ContextArg(x);
            return x.Return(Execute(c));
        }),
        M("find", 1, (x, c) =>
        {
            var (command, args) = c.Find(StringsArg(x, 0) ?? []);
            return x.Return(new List<object?> { command, args });
        }),
        M("flag", 1, (x, c) => x.Return(c.Flag(Str(x, 0)))),
        M("flagErrorFunc", 0, (x, c) => Function(x.Vm, c.FlagErrorFunc == GoCommand.DefaultFlagErrorFunc ? Pkg + "FlagErrorFunc.func1" : FuncStub, 2, (y, _) =>
        {
            var error = y[1].IsNullish ? null : ErrorArg(y, 1);
            if (error is null || c.FlagErrorFunc(CommandArg(y, 0), error) is not { } changed) return JSValue.Undefined;
            throw changed;
        })),
        M("flags", 0, (x, c) => x.Return(c.Flags())),
        A("genBashCompletion", 1, (x, c) => c.GenBashCompletion(Writer(x, 0))),
        A("genBashCompletionFile", 1, (x, c) => ToFile(x, c.GenBashCompletion)),
        A("genBashCompletionFileV2", 2, (x, c) =>
        {
            var descriptions = x.Bool(1);
            ToFile(x, w => c.GenBashCompletionV2(w, descriptions));
        }),
        A("genBashCompletionV2", 2, (x, c) => c.GenBashCompletionV2(Writer(x, 0), x.Bool(1))),
        A("genFishCompletion", 2, (x, c) => c.GenFishCompletion(Writer(x, 0), x.Bool(1))),
        A("genFishCompletionFile", 2, (x, c) =>
        {
            var descriptions = x.Bool(1);
            ToFile(x, w => c.GenFishCompletion(w, descriptions));
        }),
        A("genPowerShellCompletion", 1, (x, c) => c.GenPowerShellCompletion(Writer(x, 0), false)),
        A("genPowerShellCompletionFile", 1, (x, c) => ToFile(x, w => c.GenPowerShellCompletion(w, false))),
        A("genPowerShellCompletionFileWithDesc", 1, (x, c) => ToFile(x, w => c.GenPowerShellCompletion(w, true))),
        A("genPowerShellCompletionWithDesc", 1, (x, c) => c.GenPowerShellCompletion(Writer(x, 0), true)),
        A("genZshCompletion", 1, (x, c) => c.GenZshCompletion(Writer(x, 0), true)),
        A("genZshCompletionFile", 1, (x, c) => ToFile(x, w => c.GenZshCompletion(w, true))),
        A("genZshCompletionFileNoDesc", 1, (x, c) => ToFile(x, w => c.GenZshCompletion(w, false))),
        A("genZshCompletionNoDesc", 1, (x, c) => c.GenZshCompletion(Writer(x, 0), false)),
        M("getFlagCompletionFunc", 1, (x, c) =>
        {
            var (complete, exists) = c.FlagCompletionFunc(Str(x, 0));
            var pair = x.Vm.NewArray();
            x.Vm.SetIndex(pair, 0, CompletionValue(x.Vm, complete));
            x.Vm.SetIndex(pair, 1, JSValue.Bool(exists));
            return pair;
        }),
        M("globalNormalizationFunc", 0, (x, c) => FlagBinds.NormalizeValue(x.Vm, c.GlobalNormalizationFunc)),
        M("groups", 0, (x, c) => x.Return(c.Groups.ToList())),
        M("hasAlias", 1, (x, c) => JSValue.Bool(c.HasAlias(Str(x, 0)))),
        Is("hasAvailableFlags", c => c.HasAvailableFlags),
        Is("hasAvailableInheritedFlags", c => c.HasAvailableInheritedFlags),
        Is("hasAvailableLocalFlags", c => c.HasAvailableLocalFlags),
        Is("hasAvailablePersistentFlags", c => c.HasAvailablePersistentFlags),
        Is("hasAvailableSubCommands", c => c.HasAvailableSubCommands),
        Is("hasExample", c => c.HasExample),
        Is("hasFlags", c => c.HasFlags),
        Is("hasHelpSubCommands", c => c.HasHelpSubCommands),
        Is("hasInheritedFlags", c => c.HasInheritedFlags),
        Is("hasLocalFlags", c => c.HasLocalFlags),
        Is("hasParent", c => c.HasParent),
        Is("hasPersistentFlags", c => c.HasPersistentFlags),
        Is("hasSubCommands", c => c.HasSubCommands),
        A("help", 0, (_, c) => c.Help()),
        M("helpFunc", 0, (x, c) => Function(x.Vm, c.HelpFunc == GoCommand.DefaultHelpFunc ? Pkg + "HelpFunc.func1" : FuncStub, 2, (y, _) =>
        {
            c.HelpFunc(CommandArg(y, 0), StringsArg(y, 1) ?? []);
            return JSValue.Undefined;
        })),
        Text("helpTemplate", c => c.HelpTemplate),
        M("inOrStdin", 0, (x, c) => x.Return(c.InOrStdin ?? Stdin)),
        M("inheritedFlags", 0, (x, c) => x.Return(c.InheritedFlags())),
        A("initDefaultCompletionCmd", 1, (x, c) => c.InitDefaultCompletionCmd(x.Strings(0))),
        A("initDefaultHelpCmd", 0, (_, c) => c.InitDefaultHelpCmd()),
        A("initDefaultHelpFlag", 0, (_, c) => c.InitDefaultHelpFlag()),
        A("initDefaultVersionFlag", 0, (_, c) => c.InitDefaultVersionFlag()),
        Is("isAdditionalHelpTopicCommand", c => c.IsAdditionalHelpTopicCommand),
        Is("isAvailableCommand", c => c.IsAvailableCommand),
        M("localFlags", 0, (x, c) => x.Return(c.LocalFlags())),
        M("localNonPersistentFlags", 0, (x, c) => x.Return(c.LocalNonPersistentFlags())),
        A("markFlagCustom", 2, (x, c) => c.MarkFlagCustom(Str(x, 0), Str(x, 1))),
        A("markFlagDirname", 1, (x, c) => c.MarkFlagDirname(Str(x, 0))),
        A("markFlagFilename", 2, (x, c) => c.MarkFlagFilename(Str(x, 0), [.. x.Strings(1)])),
        A("markFlagRequired", 1, (x, c) => c.MarkFlagRequired(Str(x, 0))),
        A("markFlagsMutuallyExclusive", 1, (x, c) => c.MarkFlagsMutuallyExclusive([.. x.Strings(0)])),
        A("markFlagsOneRequired", 1, (x, c) => c.MarkFlagsOneRequired([.. x.Strings(0)])),
        A("markFlagsRequiredTogether", 1, (x, c) => c.MarkFlagsRequiredTogether([.. x.Strings(0)])),
        A("markPersistentFlagDirname", 1, (x, c) => c.MarkPersistentFlagDirname(Str(x, 0))),
        A("markPersistentFlagFilename", 2, (x, c) => c.MarkPersistentFlagFilename(Str(x, 0), [.. x.Strings(1)])),
        A("markPersistentFlagRequired", 1, (x, c) => c.MarkPersistentFlagRequired(Str(x, 0))),
        // cobra keeps these two for old programs; they do nothing
        A("markZshCompPositionalArgumentFile", 2, (_, _) => { }),
        A("markZshCompPositionalArgumentWords", 2, (_, _) => { }),
        Text("name", c => c.Name),
        Text("nameAndAliases", c => c.NameAndAliases),
        M("namePadding", 0, (_, c) => JSValue.Int32(c.NamePadding)),
        M("nonInheritedFlags", 0, (x, c) => x.Return(c.LocalFlags())),
        M("outOrStderr", 0, (x, c) => WriterValue(x.Vm, c.OutOrStderr)),
        M("outOrStdout", 0, (x, c) => WriterValue(x.Vm, c.OutOrStdout)),
        M("parent", 0, (x, c) => x.Return(c.Parent)),
        A("parseFlags", 1, (x, c) => c.ParseFlags(StringsArg(x, 0) ?? [])),
        M("persistentFlags", 0, (x, c) => x.Return(c.PersistentFlags())),
        A("print", 1, (x, c) => c.Print(Sprint(x))),
        A("printErr", 1, (x, c) => c.PrintErr(Sprint(x))),
        A("printErrf", 2, (x, c) => c.PrintErr(Sprintf(x))),
        A("printErrln", 1, (x, c) => c.PrintErr(Sprintln(x))),
        A("printf", 2, (x, c) => c.Print(Sprintf(x))),
        A("println", 1, (x, c) => c.Print(Sprintln(x))),
        A("registerFlagCompletionFunc", 2, (x, c) => c.RegisterFlagCompletionFunc(Str(x, 0), Completion(FunctionArg(x, 1, CompletionType)))),
        A("removeCommand", 1, (x, c) => c.Remove(CommandArgs(x))),
        A("resetCommands", 0, (_, c) => c.ResetCommands()),
        A("resetFlags", 0, (_, c) => c.ResetFlags()),
        M("root", 0, (x, c) => x.Return(c.Root)),
        Is("runnable", c => c.Runnable),
        A("setArgs", 1, (x, c) => c.SetArgs(StringsArg(x, 0))),
        A("setCompletionCommandGroupID", 1, (x, c) => c.SetCompletionCommandGroupId(Str(x, 0))),
        A("setContext", 1, (x, c) => c.Context = ContextArg(x)),
        A("setErr", 1, (x, c) => c.Err = WriterArg(x, 0)),
        A("setErrPrefix", 1, (x, c) => c.ErrPrefix = Str(x, 0)),
        A("setFlagErrorFunc", 1, (x, c) =>
        {
            var f = FunctionArg(x, 0, "func(*cobra.Command, error) error");
            c.OwnFlagErrorFunc = f is null ? null : (command, error) =>
            {
                var shown = ScriptFunction.ErrorValue(error);
                try
                {
                    f.CallForError(command, shown);
                    return null;
                }
                catch (GoCommandException e)
                {
                    return e.InnerException == shown.Error ? error : e;
                }
            };
        }),
        A("setGlobalNormalizationFunc", 1, (x, c) => c.SetGlobalNormalizationFunc(FlagBinds.Normalize(x, 0))),
        A("setHelpCommand", 1, (x, c) => c.SetHelpCommand(x[0].IsNullish ? null : CommandArg(x, 0))),
        A("setHelpCommandGroupID", 1, (x, c) => c.SetHelpCommandGroupId(Str(x, 0))),
        A("setHelpFunc", 1, (x, c) =>
        {
            var f = FunctionArg(x, 0, "func(*cobra.Command, []string)");
            c.OwnHelpFunc = f is null ? null : (command, args) => f.CallOrPanic(command, args.ToList());
        }),
        A("setHelpTemplate", 1, (x, c) => c.SetHelpTemplate(Template(x))),
        A("setIn", 1, (x, c) => c.In = ReaderArg(x, 0)),
        A("setOut", 1, (x, c) => c.Out = WriterArg(x, 0)),
        A("setOutput", 1, (x, c) => c.Out = c.Err = WriterArg(x, 0)),
        A("setUsageFunc", 1, (x, c) =>
        {
            var f = FunctionArg(x, 0, "func(*cobra.Command) error");
            c.OwnUsageFunc = f is null ? null : command => f.CallForError(command);
        }),
        A("setUsageTemplate", 1, (x, c) => c.SetUsageTemplate(Template(x))),
        A("setVersionTemplate", 1, (x, c) => c.SetVersionTemplate(Template(x))),
        M("suggestionsFor", 1, (x, c) => x.Return(c.SuggestionsFor(Str(x, 0)))),
        M("traverse", 1, (x, c) =>
        {
            var (command, args) = c.Traverse(StringsArg(x, 0) ?? []);
            return x.Return(new List<object?> { command, args });
        }),
        A("usage", 0, (_, c) => c.Usage()),
        M("usageFunc", 0, (x, c) => Function(x.Vm, c.UsageFunc == GoCommand.DefaultUsageFunc ? Pkg + "UsageFunc.func1" : FuncStub, 1, (y, _) =>
        {
            c.UsageFunc(CommandArg(y, 0));
            return JSValue.Undefined;
        })),
        M("usagePadding", 0, (_, c) => JSValue.Int32(c.UsagePadding)),
        Text("usageString", c => c.UsageString()),
        Text("usageTemplate", c => c.UsageTemplate),
        Text("useLine", c => c.UseLine),
        A("validateArgs", 1, (x, c) => c.ValidateArgs(StringsArg(x, 0) ?? [])),
        A("validateFlagGroups", 0, (_, c) => c.ValidateFlagGroups()),
        A("validateRequiredFlags", 0, (_, c) => c.ValidateRequiredFlags()),
        Text("versionTemplate", c => c.VersionTemplate),
        A("visitParents", 1, (x, c) =>
        {
            var f = FunctionArg(x, 0, "func(*cobra.Command)");
            c.VisitParents(p => (f ?? throw new GoPanicException(NilPanic)).CallOrPanic(p));
        }),
    ]);

    // Runs a command from a script, throwing its error.
    static GoCommand Execute(GoCommand c)
    {
        var (command, error) = ThreadPump.Run(c.ExecuteAsync);
        return error is null ? command : throw error;
    }

    static GoContext? ContextArg(JsCall c) => c[0].IsNullish ? null : AppBinds.ContextOf(c.Any(0))
        ?? throw SecurityBinds.Param(0, "could not convert " + SecurityBinds.GoString(c.Vm, c[0]) + " to context.Context");

    static Exception ErrorArg(JsCall c, int index) => ScriptFunction.ErrorResult(c.Vm, c[index]) switch
    {
        GoError { Message: var m } when c.Vm.GetHost(c[index]) is not (Exception or GoErrorValue) && m.StartsWith("could not convert ", StringComparison.Ordinal) => throw SecurityBinds.Param(index, m),
        var e => e!,
    };

    // cobra's gen...File methods: os.Create, then the script
    static void ToFile(JsCall c, Action<GoWriter> generate)
    {
        var text = new GoTextBuffer();
        generate(text);
        GoOs.WriteFile(Str(c, 0), Encoding.UTF8.GetBytes(text.ToString()), 0x1B6);
    }

    // ---- fmt -----------------------------------------------------------------------------------------------------------------

    static GoValue[] Values(JsCall c, int start)
    {
        var hosts = new VmHostResolver(c.Vm);
        var values = new GoValue[Math.Max(0, c.Count - start)];
        for (var i = 0; i < values.Length; i++) values[i] = GoValue.FromExport(c.Vm.Export(c[start + i], markFunctions: true), hosts);
        return values;
    }

    static string Sprint(JsCall c) => GoFmt.Sprint(Values(c, 0), new VmHostResolver(c.Vm));
    static string Sprintln(JsCall c) => GoFmt.Sprintln(Values(c, 0), new VmHostResolver(c.Vm));
    /// <summary>fmt.Sprintf over the call's arguments from <paramref name="start"/> on.</summary>
    internal static string Sprintf(string format, JsCall c, int start) => GoFmt.Sprintf(format, Values(c, start), new VmHostResolver(c.Vm));
    static string Sprintf(JsCall c) => GoFmt.Sprintf(Str(c, 0), Values(c, 1), new VmHostResolver(c.Vm));

    // ---- templates -----------------------------------------------------------------------------------------------------------

    // cobra's tmpl: parsed each time it is used, so a text that doesn't parse panics then (template.Must).
    static GoCommandTemplate? Template(JsCall c)
    {
        var text = Str(c, 0);
        if (text.Length == 0) return null;
        var vm = c.Vm;
        return new GoCommandTemplate(text, (writer, command) =>
        {
            lock (vm)
            {
                var hosts = new VmHostResolver(vm);
                TextTemplate template;
                try
                {
                    template = TextTemplate.New("top").Funcs(TemplateFuncs).Parse(text);
                }
                catch (TemplateParseException e)
                {
                    throw new GoPanicException(e.Message);
                }
                var output = new StringBuilder();
                try
                {
                    template.Execute(GoValue.FromExport(command, hosts), hosts, output);
                }
                catch (TemplateExecException e)
                {
                    writer.Write(output.ToString());
                    throw new GoCommandException(e.Message);
                }
                writer.Write(output.ToString());
            }
        });
    }

    static readonly Dictionary<string, GoValue> TemplateFuncs = new(StringComparer.Ordinal)
    {
        ["trim"] = TextFunc(1, a => GoCommand.TrimSpace(a[0])),
        ["trimRightSpace"] = TextFunc(1, a => GoCommand.TrimRightSpace(a[0])),
        ["trimTrailingWhitespaces"] = TextFunc(1, a => GoCommand.TrimRightSpace(a[0])),
        ["appendIfNotPresent"] = TextFunc(2, a => a[0].Contains(a[1], StringComparison.Ordinal) ? a[0] : a[0] + " " + a[1]),
        ["rpad"] = Func([GoTType.String, GoTType.Int], GoTType.String, a => GoValue.FromString(GoCommand.Rpad((string)Plain(a[0]).Data!, Plain(a[1]).Int))),
        ["gt"] = Func([GoTType.EmptyInterface, GoTType.EmptyInterface], GoTType.Bool, a => GoValue.FromBool(Number(a[0]) > Number(a[1]))),
        ["eq"] = Func([GoTType.EmptyInterface, GoTType.EmptyInterface], GoTType.Bool, a => GoValue.FromBool(Same(a[0], a[1]))),
    };

    static GoValue Func(GoTType[] parameters, GoTType result, Func<GoValue[], GoValue> call)
    {
        var type = GoTType.Func(parameters, [result], variadic: false);
        return GoValue.Of(type, new GoFunc(type, call));
    }

    static GoValue TextFunc(int count, Func<string[], string> call) =>
        Func([.. Enumerable.Repeat(GoTType.String, count)], GoTType.String, a => GoValue.FromString(call([.. a.Select(x => (string)Plain(x).Data!)])));

    static GoValue Plain(GoValue v)
    {
        while (v.IsValid && v.Kind == GoKind.Interface) v = v.Elem();
        return v;
    }

    static bool IsInt(GoValue v) => v.Kind is GoKind.Int or GoKind.Int8 or GoKind.Int16 or GoKind.Int32 or GoKind.Int64;

    // cobra's Gt: a list's or map's length, an int, or a text's number (0 when it isn't one)
    static long Number(GoValue v)
    {
        v = Plain(v);
        if (!v.IsValid) return 0;
        if (IsInt(v)) return v.Int;
        return v.Kind switch
        {
            GoKind.Slice or GoKind.Map => v.Len,
            GoKind.String => long.TryParse((string)v.Data!, System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out var n) ? n : 0,
            _ => 0,
        };
    }

    // cobra's Eq: ints and texts only (reflect panics when the kinds differ)
    static bool Same(GoValue a, GoValue b)
    {
        (a, b) = (Plain(a), Plain(b));
        if (!a.IsValid) return false;
        if (IsInt(a)) return b.IsValid && IsInt(b) ? a.Int == b.Int : throw new GoCallError("reflect: call of reflect.Value.Int on " + KindName(b) + " Value");
        if (a.Kind == GoKind.String) return b.IsValid && b.Kind == GoKind.String && (string)a.Data! == (string)b.Data!;
        return a.Kind is GoKind.Slice or GoKind.Map ? throw new GoCallError("Eq called on unsupported type") : false;
    }

    static string KindName(GoValue v) => v.IsValid ? v.Kind.ToString().ToLowerInvariant() : "zero";

    // ---- registration ----------------------------------------------------------------------------------------------------------

    static readonly JsClass<GoCommand> CommandClass = Struct<GoCommand>(CommandType);

    public static void Init()
    {
        GC.KeepAlive(CommandClass);
        GC.KeepAlive(OptionsClass);
        GC.KeepAlive(GroupClass);
        GC.KeepAlive(BufferClass);
        GC.KeepAlive(WriterClass);
        FlagBinds.Init();
    }

    /// <summary><c>new Command(data)</c>, in every VM.</summary>
    public static void Bind(JsRuntime rt) => CoreBinds.Constructor(rt, "Command", 1, CommandClass, (vm, args) => FromObject(vm, JsVm.Arg(args, 0)));
}
