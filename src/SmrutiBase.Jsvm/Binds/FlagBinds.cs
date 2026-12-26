using System.Globalization;
using System.Runtime.CompilerServices;
using SmrutiBase.Jsvm.QuickJs;
using SmrutiBase.Jsvm.Runtime;

namespace SmrutiBase.Jsvm.Binds;

using static CommandBinds;
using static GoStructs;

/// <summary>
/// A command's flags (<c>cmd.flags()</c>, <c>cmd.persistentFlags()</c>): spf13/pflag's *pflag.FlagSet, *pflag.Flag and their values
/// as goja shows them, on the port in Core/GoFlags.cs. <c>flags.string("name", "value", "usage")</c> gives the Go pointer:
/// a value that changes when the command line is parsed.
/// </summary>
internal static class FlagBinds
{
    static GoFlag F(object s) => (GoFlag)s;

    // ---- values both ways ---------------------------------------------------------------------------------------------------

    static JSValue ToJs(JsVm vm, GoFlagKind kind, object? value)
    {
        if (kind == GoFlagKind.Duration) return vm.ToJs(new GoDurationValue((long)value!));
        if (kind == GoFlagKind.DurationSlice) return vm.ToJs(((List<object?>)value!).ConvertAll<object?>(x => new GoDurationValue((long)x!)));
        return value switch
        {
            byte[] bytes => vm.NewByteSlice(bytes),
            ulong u => JSValue.Number(u),
            List<object?> list => vm.ToJs(list.ConvertAll(Number)),
            _ => vm.ToJs(value),
        };
    }

    static object? Number(object? v) => v is ulong u ? u <= long.MaxValue ? (long)u : (double)u : v;

    static readonly Dictionary<GoFlagKind, int> Widths = new()
    {
        [GoFlagKind.Int8] = 8, [GoFlagKind.Int16] = 16, [GoFlagKind.Int32] = 32, [GoFlagKind.Uint8] = 8, [GoFlagKind.Uint16] = 16, [GoFlagKind.Uint32] = 32,
    };

    // a scalar as goja converts it to the Go type: the lowest bits of a number that doesn't fit
    static object Scalar(JsVm vm, GoFlagKind kind, JSValue v)
    {
        if (kind == GoFlagKind.Bool) return vm.ToBoolean(v);
        if (kind == GoFlagKind.String) return v.IsNullish ? "" : SecurityBinds.GoString(vm, v);
        if (kind == GoFlagKind.Float64) return v.IsNullish ? 0d : vm.ToNumber(v);
        if (kind == GoFlagKind.Float32) return v.IsNullish ? 0d : (double)(float)vm.ToNumber(v);
        var n = SecurityBinds.GoInt64(vm, v);
        // goja takes JavaScript's own rule for these two, which counts past 64 bits
        if ((kind == GoFlagKind.Int32 || kind == GoFlagKind.Uint32) && !v.IsNullish && vm.ToNumber(v) is var d && double.IsFinite(d)) n = (long)(Math.Truncate(d) % 4294967296d);
        if (Widths.TryGetValue(kind, out var bits)) n = kind.Zero() is ulong ? n & ((1L << bits) - 1) : n << (64 - bits) >> (64 - bits);
        return kind.Zero() is ulong ? unchecked((ulong)n) : n;
    }

    static GoFlagKind ItemKind(GoFlagKind list) =>
        list == GoFlagKind.StringSlice || list == GoFlagKind.StringArray ? GoFlagKind.String
        : list == GoFlagKind.IntSlice || list == GoFlagKind.Int64Slice || list == GoFlagKind.DurationSlice ? GoFlagKind.Int64
        : list == GoFlagKind.Int32Slice ? GoFlagKind.Int32
        : list == GoFlagKind.UintSlice ? GoFlagKind.Uint
        : list == GoFlagKind.Float32Slice ? GoFlagKind.Float32
        : list == GoFlagKind.Float64Slice ? GoFlagKind.Float64
        : GoFlagKind.Bool;

    static string GoType(GoFlagKind kind)
    {
        if (kind == GoFlagKind.BytesHex || kind == GoFlagKind.BytesBase64) return "[]uint8";
        if (kind == GoFlagKind.Duration) return "time.Duration";
        if (kind == GoFlagKind.Time) return "time.Time";
        if (kind == GoFlagKind.Count) return "int";
        if (kind == GoFlagKind.StringToString) return "map[string]string";
        if (kind == GoFlagKind.StringToInt) return "map[string]int";
        if (kind == GoFlagKind.StringToInt64) return "map[string]int64";
        if (kind == GoFlagKind.DurationSlice) return "[]time.Duration";
        return kind.Zero() is List<object?> ? "[]" + kind.Name.Replace("Slice", "").Replace("Array", "") : kind.Name;
    }

    // the default value parameter of a flag
    static object ValueArg(JsCall c, int index, GoFlagKind kind)
    {
        var (vm, v) = (c.Vm, c[index]);
        if (kind == GoFlagKind.Time) return v.IsNullish ? kind.Zero()! : (object)TimeBinds.TimeArg(vm, c.Args, index);
        switch (kind.Zero())
        {
            case byte[]:
                return SecurityBinds.Bytes(vm, c.Args, index);
            case List<object?> list:
                if (v.IsNullish) return list;
                var item = ItemKind(kind);
                return DbxBinds.EachElement(vm, v, GoType(kind), (x, _) => list.Add(Scalar(vm, item, x))) is { } error ? throw SecurityBinds.Param(index, error) : list;
            case Dictionary<string, object?> map:
                if (v.IsNullish) return map;
                if (!v.IsObject) throw Wrong();
                vm.ForEachEntry(v, (key, x) => map[SecurityBinds.GoString(vm, key)] = Scalar(vm, kind == GoFlagKind.StringToString ? GoFlagKind.String : GoFlagKind.Int64, x));
                return map;
            default:
                return Scalar(vm, kind, v);
        }

        JsErrorException Wrong() => SecurityBinds.Param(index, "could not convert " + SecurityBinds.GoString(vm, v) + " to " + GoType(kind));
    }

    // ---- pointers -----------------------------------------------------------------------------------------------------------

    // a list or map pointer is a live view of its container, which finds its variable again when it is passed back
    static readonly ConditionalWeakTable<object, GoFlagVar> Variables = new();

    static JSValue PointerValue(JsVm vm, GoFlagVar variable)
    {
        switch (variable.Value)
        {
            case List<object?> or Dictionary<string, object?>:
                Variables.AddOrUpdate(variable.Value, variable);
                return variable.Value is List<object?> list ? LiveViews.NewList(vm, list, variable.Kind == GoFlagKind.DurationSlice ? DurationPointer : SliceKind.AnyPointer) : LiveViews.ToJs(vm, variable.Value);
            case byte[]:
                var bytes = variable.WatchBytes();
                Variables.AddOrUpdate(bytes, variable);
                return LiveViews.NewList(vm, bytes, SliceKind.AnyPointer);
            case GoTime:
                return ToJs(vm, variable.Kind, variable.Value);
            default:
                return vm.ToJs(variable);
        }
    }

    static readonly SliceKind DurationPointer = SliceKind.AnyPointer with { GoType = "*[]time.Duration", ToJs = (vm, x) => vm.ToJs(new GoDurationValue((long)x!)) };

    // The pointer parameter of stringVar and the rest: a pointer another flag gave shares its variable; any other value
    // goja converts to a new variable, which nothing else sees.
    static GoFlagVar PointerArg(JsCall c, int index, GoFlagKind kind)
    {
        var (vm, v) = (c.Vm, c[index]);
        if (v.IsNullish) throw new GoPanicException(NilPanic);
        var host = vm.GetHost(v) ?? vm.GetGoValue(v) ?? vm.ProxyGoValue(v);
        var variable = host as GoFlagVar ?? (host is not null && Variables.TryGetValue(host, out var found) ? found : null);
        if (variable is not null && GoType(variable.Kind) == GoType(kind))
            return variable.Kind == kind ? variable : new GoFlagVar(kind, variable);
        if (kind.Zero() is List<object?> or Dictionary<string, object?>) ValueArg(c, index, kind);
        return new GoFlagVar(kind);
    }

    static object Primitive(GoFlagVar p) => Number(p.Value)!;

    static readonly JsClass<GoFlagVar> PointerClass = new JsClass<GoFlagVar>("Pointer")
        .Method("valueOf", 0, (c, p) => c.Return(Primitive(p)))
        .Method("toJSON", 1, (c, p) => c.Return(Primitive(p)))
        .Stringer(p => p.Kind.Print(p.Value));

    // ---- pflag.Value -------------------------------------------------------------------------------------------------------

    static readonly GoMethod ValueSet = Action<GoFlagValue>("set", 1, (c, v) => v.Set(Str(c, 0)));
    static readonly GoMethod ValueString = Method<GoFlagValue>("string", 0, (c, v) => c.Vm.NewString(v.ToString()));
    static readonly GoMethod ValueType = Method<GoFlagValue>("type", 0, (c, v) => c.Vm.NewString(v.Type));

    static readonly JsClass<GoFlagValue> ListValueClass = Named(Struct<GoFlagValue>(new("pflag.sliceValue", [],
    [
        Action<GoFlagValue>("append", 1, (c, v) => v.Append(Str(c, 0))),
        Method<GoFlagValue>("getSlice", 0, (c, v) => v.IsNil ? JSValue.Null : c.Return(v.GetSlice())),
        Action<GoFlagValue>("replace", 1, (c, v) => v.Replace(StringsArg(c, 0))),
        ValueSet, ValueString, ValueType,
    ]), register: false), list: true);

    // goja shows a func flag's value, a Go function, as a function: it has no members
    static readonly JsClass<GoFlagValue> FuncValueClass = Named(Struct<GoFlagValue>(new("pflag.funcValue", [], []), register: false), list: true);

    static readonly JsClass<GoFlagValue> ValueClass = Named(Struct<GoFlagValue>(new("pflag.Value", [], [ValueSet, ValueString, ValueType])), list: false);

    static JsClass<GoFlagValue> Named(JsClass<GoFlagValue> cls, bool list)
    {
        cls.Stringer(v => v.ToString());
        if (!list) cls.Method("valueOf", 0, (c, v) => v.Var.Value is List<object?> or Dictionary<string, object?> or byte[] or GoTime ? c.Vm.Dup(c.This) : c.Return(Number(v.Var.Value)));
        if (!list) cls.Method("toJSON", 1, (c, v) => v.Var.Value is List<object?> or Dictionary<string, object?> ? c.Vm.NewObject() : ToJs(c.Vm, v.Kind, v.Var.Value));
        return cls;
    }

    // ---- pflag.Flag --------------------------------------------------------------------------------------------------------

    static GoField TextField(string name, Func<GoFlag, string> get, Action<GoFlag, string> set) =>
        new(name, (vm, s) => vm.NewString(get(F(s))), (vm, s, v) => set(F(s), FilesystemBinds.Str(vm, v)));

    static GoField Switch(string name, Func<GoFlag, bool> get, Action<GoFlag, bool> set) =>
        new(name, (_, s) => JSValue.Bool(get(F(s))), (vm, s, v) => set(F(s), vm.ToBoolean(v)));

    static readonly JsClass<GoFlag> FlagClass = Struct<GoFlag>(new("pflag.Flag",
    [
        TextField("name", f => f.Name, (f, v) => f.Name = v),
        TextField("shorthand", f => f.Shorthand, (f, v) => f.Shorthand = v),
        TextField("usage", f => f.Usage, (f, v) => f.Usage = v),
        // a func flag's value is a Go function
        new("value", (vm, s) => F(s).Value is { Call: { } call } ? Function(vm, "github.com/spf13/pflag.funcValue", 1, (c, _) =>
        {
            call(Str(c, 0));
            return JSValue.Undefined;
        }) : vm.ToJs(F(s).Value), (vm, s, v) =>
        {
            if (v.IsNullish) F(s).Value = null!;
            else if (vm.GetHost(v) is GoFlagValue value) F(s).Value = value;
            else FilesystemBinds.Fail(vm, "could not convert " + SecurityBinds.GoString(vm, v) + " to pflag.Value");
        }),
        TextField("defValue", f => f.DefValue, (f, v) => f.DefValue = v),
        Switch("changed", f => f.Changed, (f, v) => f.Changed = v),
        TextField("noOptDefVal", f => f.NoOptDefVal, (f, v) => f.NoOptDefVal = v),
        TextField("deprecated", f => f.Deprecated, (f, v) => f.Deprecated = v),
        Switch("hidden", f => f.Hidden, (f, v) => f.Hidden = v),
        TextField("shorthandDeprecated", f => f.ShorthandDeprecated, (f, v) => f.ShorthandDeprecated = v),
        new("annotations", (vm, s) => vm.ToJs((F(s).Annotations ?? []).ToDictionary(p => p.Key, p => (object?)p.Value)), (vm, s, v) =>
        {
            if (!v.IsObject)
            {
                if (v.IsNullish) F(s).Annotations = null;
                else FilesystemBinds.Fail(vm, "could not convert " + SecurityBinds.GoString(vm, v) + " to map[string][]string");
                return;
            }
            // up to the first value that is no list
            var map = F(s).Annotations = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            string? failed = null;
            vm.ForEachEntry(v, (key, item) =>
            {
                if (failed is not null) return;
                var name = SecurityBinds.GoString(vm, key);
                var list = Strings(vm, item, out var error);
                if (error is null) map[name] = list ?? [];
                else failed = "could not convert map value " + SecurityBinds.GoString(vm, item) + " to map[string][]string at key " + name + ": " + error;
            });
            if (failed is not null) FilesystemBinds.Fail(vm, failed);
        }),
    ], []));

    // ---- pflag.ParseErrorsAllowlist, which is also cobra.FParseErrWhitelist ----

    internal static readonly GoField[] AllowlistFields =
    [
        new("unknownFlags", (_, s) => JSValue.Bool(((GoFlagAllowlist)s).UnknownFlags), (vm, s, v) => ((GoFlagAllowlist)s).UnknownFlags = vm.ToBoolean(v)),
        new("unknownFlagsHandling", (vm, s) => vm.ToJs(((GoFlagAllowlist)s).UnknownFlagsHandling), (vm, s, v) => ((GoFlagAllowlist)s).UnknownFlagsHandling = SecurityBinds.GoInt64(vm, v)),
    ];

    static readonly JsClass<GoFlagAllowlist> AllowlistClass = Struct<GoFlagAllowlist>(new("pflag.ParseErrorsAllowlist", AllowlistFields, []));

    static GoField AllowlistField(string name, Func<GoFlagSet, GoFlagAllowlist> get) => new(name, (vm, s) => vm.ToJs(get((GoFlagSet)s)), (vm, s, v) =>
    {
        if (!v.IsObject)
        {
            if (v.IsNullish) (get((GoFlagSet)s).UnknownFlags, get((GoFlagSet)s).UnknownFlagsHandling) = (false, 0);
            else FilesystemBinds.Fail(vm, "could not convert " + SecurityBinds.GoString(vm, v) + " to pflag.ParseErrorsAllowlist");
            return;
        }
        foreach (var field in AllowlistFields)
        {
            var value = vm.Get(v, field.Name);
            if (!value.IsUndefined) field.Set(vm, get((GoFlagSet)s), value);
            vm.Free(value);
        }
    });

    // ---- name normalization ----

    const string NormalizeType = "func(*pflag.FlagSet, string) pflag.NormalizedName";

    internal static Func<GoFlagSet, string, string>? Normalize(JsCall c, int index) => FunctionArg(c, index, NormalizeType) is not { } f ? null
        : (flags, name) => f.CallOrPanic((vm, r) => r.IsNullish ? "" : SecurityBinds.GoString(vm, r), flags, name);

    internal static JSValue NormalizeValue(JsVm vm, Func<GoFlagSet, string, string>? normalize) => normalize is null ? JSValue.Null
        : Function(vm, "github.com/spf13/pflag.(*FlagSet).GetNormalizeFunc.func1", 2, (c, _) =>
            c.Vm.NewString(normalize(c.Host<GoFlagSet>(0) ?? new GoFlagSet(""), Str(c, 1))));

    // ---- pflag.FlagSet -----------------------------------------------------------------------------------------------------

    static GoFlag FlagArg(JsCall c, int index) => c.Host<GoFlag>(index)
        ?? throw (c[index].IsNullish ? new GoPanicException(NilPanic) : SecurityBinds.Param(index, "could not convert " + SecurityBinds.GoString(c.Vm, c[index]) + " to pflag.Flag"));

    static GoFlagValue PValueArg(JsCall c, int index) => c.Host<GoFlagValue>(index)
        ?? throw (c[index].IsNullish ? new GoPanicException(NilPanic) : SecurityBinds.Param(index, "could not convert " + SecurityBinds.GoString(c.Vm, c[index]) + " to pflag.Value"));

    // A flag set of Go's own flag package, which no script can get: null is all it can pass.
    static bool IsNil(JsCall c, int index, string goType) => c[index].IsNullish ? true
        : throw SecurityBinds.Param(index, "could not convert " + SecurityBinds.GoString(c.Vm, c[index]) + " to " + goType);

    static readonly GoType SetType = new("pflag.FlagSet",
    [
        new("usage", (vm, s) => ((GoFlagSet)s).Usage is { } usage ? Function(vm, "reflect.makeFuncStub", 0, (_, _) =>
        {
            usage();
            return JSValue.Undefined;
        }) : JSValue.Null, (vm, s, v) => FieldFunction(vm, v, "func()", f => ((GoFlagSet)s).Usage = f is null ? null : () => f.CallOrPanic())),
        new("sortFlags", (_, s) => JSValue.Bool(((GoFlagSet)s).SortFlags), (vm, s, v) => ((GoFlagSet)s).SortFlags = vm.ToBoolean(v)),
        AllowlistField("parseErrorsAllowlist", s => s.Allowlist),
        AllowlistField("parseErrorsWhitelist", s => s.Whitelist),
    ], Methods());

    static GoMethod[] Methods()
    {
        // each with its Go name, by which goja sorts them
        var methods = new List<(string Go, GoMethod Method)>();
        void M(string name, int length, JsMember<GoFlagSet> body, string? go = null) =>
            methods.Add((go ?? char.ToUpperInvariant(name[0]) + name[1..], Method(name, length, body)));
        void A(string name, int length, Action<JsCall, GoFlagSet> body) => M(name, length, (c, f) =>
        {
            body(c, f);
            return JSValue.Undefined;
        });

        foreach (var (name, kind) in GoFlagKind.All.Append(("time", GoFlagKind.Time)))
        {
            // flags.string(name, value, usage), stringP(name, shorthand, value, usage), stringVar(pointer, name, value, usage) and
            // stringVarP; a time flag has its layouts before the usage
            var more = kind == GoFlagKind.Time ? 1 : 0;
            JSValue Define(JsCall c, GoFlagSet f, bool pointer, bool shorthand)
            {
                var at = pointer ? 1 : 0;
                var variable = pointer ? PointerArg(c, 0, kind) : new GoFlagVar(kind);
                var flagName = Str(c, at++);
                var letter = shorthand ? Str(c, at++) : "";
                var isNil = c[at].IsNullish;
                variable.Assign(ValueArg(c, at++, kind));
                var value = new GoFlagValue(variable) { Formats = more == 0 ? [] : [.. StringsArg(c, at++) ?? []], IsNil = isNil };
                f.Define(value, flagName, letter, Str(c, at));
                return pointer ? JSValue.Undefined : PointerValue(c.Vm, variable);
            }
            M(name, 3 + more, (c, f) => Define(c, f, false, false));
            M(name + "P", 4 + more, (c, f) => Define(c, f, false, true));
            M(name + "Var", 4 + more, (c, f) => Define(c, f, true, false));
            M(name + "VarP", 5 + more, (c, f) => Define(c, f, true, true));
            M("get" + char.ToUpperInvariant(name[0]) + name[1..], 1, (c, f) =>
            {
                var value = f.Get(Str(c, 0), kind);
                return kind == GoFlagKind.StringToString && f.Lookup(Str(c, 0)) is { Value.IsNil: true } ? JSValue.Null : ToJs(c.Vm, kind, value);
            });
        }

        JSValue Count(JsCall c, GoFlagSet f, bool pointer, bool shorthand)
        {
            var at = pointer ? 1 : 0;
            var variable = pointer ? PointerArg(c, 0, GoFlagKind.Count) : new GoFlagVar(GoFlagKind.Count);
            variable.Assign(0L);
            var flagName = Str(c, at++);
            var letter = shorthand ? Str(c, at++) : "";
            f.Define(new GoFlagValue(variable), flagName, letter, Str(c, at)).NoOptDefVal = "+1";
            return pointer ? JSValue.Undefined : PointerValue(c.Vm, variable);
        }
        M("count", 2, (c, f) => Count(c, f, false, false));
        M("countP", 3, (c, f) => Count(c, f, false, true));
        M("countVar", 3, (c, f) => Count(c, f, true, false));
        M("countVarP", 4, (c, f) => Count(c, f, true, true));
        M("getCount", 1, (c, f) => c.Return(f.Get(Str(c, 0), GoFlagKind.Count)));

        void Func(string name, GoFlagKind kind)
        {
            void Define(JsCall c, GoFlagSet f, string letter, int at)
            {
                var call = FunctionArg(c, at + 1, "func(string) error");
                f.Define(new GoFlagValue(new GoFlagVar(kind))
                {
                    Call = text =>
                    {
                        if (call is null) throw new GoPanicException(NilPanic);
                        try
                        {
                            call.CallForError(text);
                        }
                        catch (GoCommandException e)
                        {
                            throw new GoFlagCauseException(e.Message, e.InnerException);
                        }
                    },
                }, Str(c, 0), letter, Str(c, at));
            }
            A(name, 3, (c, f) => Define(c, f, "", 1));
            A(name + "P", 4, (c, f) => Define(c, f, Str(c, 1), 2));
        }
        Func("func", GoFlagKind.Func);
        Func("boolFunc", GoFlagKind.BoolFunc);

        A("addFlag", 1, (c, f) => f.Add(FlagArg(c, 0)));
        A("addFlagSet", 1, (c, f) => f.AddSet(c[0].IsNullish ? null : c.Host<GoFlagSet>(0)
            ?? throw SecurityBinds.Param(0, "could not convert " + SecurityBinds.GoString(c.Vm, c[0]) + " to pflag.FlagSet")));
        A("addGoFlag", 1, (c, _) => throw (IsNil(c, 0, "flag.Flag") ? new GoPanicException(NilPanic) : null!));
        A("addGoFlagSet", 1, (c, _) => IsNil(c, 0, "flag.FlagSet"));
        A("copyToGoFlagSet", 1, (c, f) =>
        {
            if (IsNil(c, 0, "flag.FlagSet") && f.HasFlags) throw new GoPanicException(NilPanic);
        });
        M("arg", 1, (c, f) => c.Vm.NewString(c.Int(0) is var i and >= 0 && i < f.Args.Count ? f.Args[(int)i] : ""));
        M("args", 0, (c, f) => c.Return(f.Args.ToList()));
        M("argsLenAtDash", 0, (_, f) => JSValue.Int32(f.ArgsLenAtDash));
        M("changed", 1, (c, f) => JSValue.Bool(f.Changed(Str(c, 0))));
        M("flagUsages", 0, (c, f) => c.Vm.NewString(f.FlagUsages()));
        M("flagUsagesWrapped", 1, (c, f) => c.Vm.NewString(f.FlagUsages((int)Math.Clamp(c.Int(0), int.MinValue, int.MaxValue))));
        M("getNormalizeFunc", 0, (c, f) => NormalizeValue(c.Vm, f.NormalizeFunc));
        M("hasAvailableFlags", 0, (_, f) => JSValue.Bool(f.HasAvailableFlags));
        M("hasFlags", 0, (_, f) => JSValue.Bool(f.HasFlags));
        A("init", 2, (c, f) => f.Init(Str(c, 0)));
        M("lookup", 1, (c, f) => c.Return(f.Lookup(Str(c, 0))));
        A("markDeprecated", 2, (c, f) => f.MarkDeprecated(Str(c, 0), Str(c, 1)));
        A("markHidden", 1, (c, f) => f.MarkHidden(Str(c, 0)));
        A("markShorthandDeprecated", 2, (c, f) => f.MarkShorthandDeprecated(Str(c, 0), Str(c, 1)));
        M("nArg", 0, (_, f) => JSValue.Int32(f.Args.Count));
        M("nFlag", 0, (_, f) => JSValue.Int32(f.Given));
        M("name", 0, (c, f) => c.Vm.NewString(f.Name));
        M("output", 0, (c, f) => WriterValue(c.Vm, f.Output));
        A("parse", 1, (c, f) => f.Parse(StringsArg(c, 0) ?? []));
        A("parseAll", 2, (c, f) =>
        {
            var fn = FunctionArg(c, 1, "func(*pflag.Flag, string) error");
            f.ParseAll(StringsArg(c, 0) ?? [], (flag, value) => (fn ?? throw new GoPanicException(NilPanic)).CallForError(flag, value));
        });
        M("parsed", 0, (_, f) => JSValue.Bool(f.Parsed));
        A("printDefaults", 0, (_, f) => f.PrintDefaults());
        A("set", 2, (c, f) => f.SetValue(Str(c, 0), Str(c, 1)));
        A("setAnnotation", 3, (c, f) => f.SetAnnotation(Str(c, 0), Str(c, 1), StringsArg(c, 2) ?? []));
        A("setInterspersed", 1, (c, f) => f.SetInterspersed(c.Bool(0)));
        A("setNormalizeFunc", 1, (c, f) => f.SetNormalizeFunc(Normalize(c, 0)));
        A("setOutput", 1, (c, f) => f.SetOutput(WriterArg(c, 0)));
        M("shorthandLookup", 1, (c, f) => c.Return(f.ShorthandLookup(Str(c, 0))));
        A("var", 3, (c, f) => f.Define(PValueArg(c, 0), Str(c, 1), "", Str(c, 2)));
        A("varP", 4, (c, f) => f.Define(PValueArg(c, 0), Str(c, 1), Str(c, 2), Str(c, 3)));
        M("varPF", 4, (c, f) => c.Return(f.Define(PValueArg(c, 0), Str(c, 1), Str(c, 2), Str(c, 3))));
        void Visit(string name, Func<GoFlagSet, List<GoFlag>> which) => A(name, 1, (c, f) =>
        {
            var fn = FunctionArg(c, 0, "func(*pflag.Flag)");
            foreach (var flag in which(f)) (fn ?? throw new GoPanicException(NilPanic)).CallOrPanic(flag);
        });
        Visit("visit", f => f.Visited());
        Visit("visitAll", f => f.All());

        // net's and encoding's types, which scripts have no use for
        foreach (var (name, go) in ((string, string)[])[("ip", "IP"), ("ipMask", "IPMask"), ("ipNet", "IPNet"), ("ipNetSlice", "IPNetSlice"), ("ipSlice", "IPSlice")])
        {
            Later(name, 3, go);
            Later(name == "ip" ? "ipp" : name + "P", 4, go + "P");
            Later(name + "Var", 4, go + "Var");
            Later(name + "VarP", 5, go + "VarP");
            Later("get" + (name == "ipMask" ? "IPv4Mask" : go), 1, "Get" + (name == "ipMask" ? "IPv4Mask" : go));
        }
        Later("textVar", 4, "TextVar");
        Later("textVarP", 5, "TextVarP");
        Later("getText", 2, "GetText");
        void Later(string name, int length, string go) => methods.Add((go, GoStructs.Later("FlagSet", name, length)));

        return [.. methods.OrderBy(m => m.Go, StringComparer.Ordinal).Select(m => m.Method)];
    }

    static readonly JsClass<GoFlagSet> SetClass = Struct<GoFlagSet>(SetType);

    public static void Init()
    {
        GC.KeepAlive(PointerClass);
        GC.KeepAlive(FlagClass);
        GC.KeepAlive(AllowlistClass);
        GC.KeepAlive(SetClass);
        ValueClass.Variant = v => ((GoFlagValue)v) switch
        {
            { IsList: true } => ListValueClass,
            { Call: not null } => FuncValueClass,
            _ => null,
        };
    }
}
