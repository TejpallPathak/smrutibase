using System.Runtime.CompilerServices;
using SmrutiBase.Jsvm.QuickJs;
using SmrutiBase.Jsvm.Runtime;
using SmrutiBase.Jsvm.Template;
using static SmrutiBase.Jsvm.Binds.GoStructs;

namespace SmrutiBase.Jsvm.Binds;

/// <summary>
/// PocketBase's tools/template Registry: html/template sets made from files, a string or a file system, cached by what
/// they were made from (parse errors included), with the "raw" func and the funcs a script adds.
/// </summary>
internal sealed class TemplateRegistry
{
    readonly Lock _lock = new();
    readonly Dictionary<string, TemplateRenderer> _cache = new(StringComparer.Ordinal);
    readonly Dictionary<string, GoValue> _funcs = new(StringComparer.Ordinal);

    static readonly GoTType RawType = GoTType.Func([GoTType.String], [GoTType.Html], variadic: false);

    public TemplateRegistry()
    {
        _funcs["raw"] = GoValue.Of(RawType, new GoFunc(RawType, args => GoValue.Of(GoTType.Html, args[0].Str)));
    }

    public void AddFunc(string name, GoValue fn)
    {
        lock (_lock) _funcs[name] = fn;
    }

    KeyValuePair<string, GoValue>[] Funcs()
    {
        lock (_lock) return [.. _funcs];
    }

    TemplateRenderer Cached(string key, Func<TemplateRenderer> make)
    {
        lock (_lock)
            if (_cache.TryGetValue(key, out var found)) return found;
        var made = make();
        lock (_lock) _cache[key] = made;
        return made;
    }

    // template.New(name).Funcs(r.funcs): a bad func panics, as Go's addValueFuncs does
    HtmlTemplate NewTemplate(string name)
    {
        try
        {
            return HtmlTemplate.New(name).Funcs(Funcs());
        }
        catch (TemplateFuncPanic e)
        {
            throw new GoPanicException(e.Message);
        }
    }

    static TemplateRenderer Load(Func<HtmlTemplate> parse)
    {
        try
        {
            return new TemplateRenderer(parse(), null);
        }
        catch (GoPanicException)
        {
            throw;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            return new TemplateRenderer(null, e);
        }
    }

    public TemplateRenderer LoadFiles(string[] filenames) => Cached(string.Join(',', filenames), () =>
    {
        if (filenames.Length == 0) throw new GoPanicException("runtime error: index out of range [0] with length 0");
        var tmpl = NewTemplate(GoFilepath.Base(filenames[0]));
        return Load(() => tmpl.ParseFiles(filenames));
    });

    public TemplateRenderer LoadString(string text) => Cached(text, () =>
    {
        var tmpl = NewTemplate("");
        return Load(() => tmpl.Parse(text));
    });

    public TemplateRenderer LoadFS(IGoFS fsys, string[] globPatterns)
    {
        // fmt's %v of the file system and the patterns: os.DirFS prints its folder, a root's FS its address
        var fsText = fsys is GoDirFS d ? d.Dir : "&{0x" + RuntimeHelpers.GetHashCode(fsys).ToString("x", System.Globalization.CultureInfo.InvariantCulture) + "}";
        var key = fsText + "[" + string.Join(' ', globPatterns) + "]";
        return Cached(key, () =>
        {
            var firstFilename = "";
            if (globPatterns.Length > 0)
            {
                try
                {
                    var list = HtmlTemplate.FsGlob(fsys, globPatterns[0]);
                    if (list.Count > 0) firstFilename = GoFilepath.Base(list[0]);
                }
                catch (SmrutiBase.GoHttp.GoNetError)
                {
                    // fs.Glob's error is ignored here; ParseFS reports it
                }
            }
            var tmpl = NewTemplate(firstFilename);
            return Load(() => tmpl.ParseFS(fsys, globPatterns));
        });
    }
}

/// <summary>PocketBase's tools/template Renderer: a parsed template set, or the error parsing it gave.</summary>
internal sealed class TemplateRenderer(HtmlTemplate? template, Exception? parseError)
{
    public string Render(GoValue data, IGoHostResolver hosts)
    {
        if (parseError is not null) throw parseError;
        if (template is null) throw new HtmlTemplateException("invalid or nil template");
        return template.Execute(data, hosts);
    }
}

/// <summary>
/// Host objects in template data as Go values: methods and fields are read through the calling VM under goja's names
/// (Go's name lower-camelled), and a method takes and returns any values.
/// </summary>
internal sealed class VmHostResolver(JsVm vm) : IGoHostResolver
{
    static readonly GoTType MethodType = GoTType.Func([GoTType.SliceAny], [GoTType.EmptyInterface], variadic: true);
    static readonly GoTType NoArgsType = GoTType.Func([], [GoTType.EmptyInterface], variadic: false);

    // the same type each time: a template compares two values of one type
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, GoTType> Pointers = new(StringComparer.Ordinal);
    static readonly GoTType DateTimeType = new("types.DateTime", SmrutiBase.Jsvm.Template.GoKind.Struct), PointType = new("types.GeoPoint", SmrutiBase.Jsvm.Template.GoKind.Struct);

    public GoTType TypeOf(object host) => host switch
    {
        GoInstant => DateTimeType,
        GeoPoint => PointType,
        _ => Pointers.GetOrAdd(PointerName(host), name => new(name, SmrutiBase.Jsvm.Template.GoKind.Pointer)),
    };

    static string PointerName(object host) => host switch
    {
        Rec => "*core.Record",
        Collection => "*core.Collection",
        SmrutiApp => "*pocketbase.PocketBase",
        GoCommand => "*cobra.Command",
        GoCommandGroup => "*cobra.Group",
        GoFlagSet => "*pflag.FlagSet",
        GoFlag => "*pflag.Flag",
        ApiException => "*router.ApiError",
        SmtpSettings or S3Settings or BackupsSettings or MetaSettings or RateLimitsSettings or RateLimitRule or TrustedProxySettings or BatchSettings or LogsSettings
            or TokenConfig or EmailTemplate or OAuth2Provider => "*core." + JsClass.Find(host.GetType())!.Name,
        _ => "*" + host.GetType().Name,
    };

    public GoFunc? Method(object host, string goName)
    {
        var name = DbxBinds.JsName(goName);
        var obj = vm.ToJs(host);
        var type = MethodType;
        try
        {
            var fn = vm.Get(obj, name);
            try
            {
                if (!vm.IsFunction(fn)) return null;
                var length = vm.Get(fn, "length"); // which counts a list of arguments as one, as Go does
                if (length is { Kind: JSValue.TagInt, AsInt32: 0 }) type = NoArgsType;
                vm.Free(length);
            }
            finally
            {
                vm.Free(fn);
            }
        }
        finally
        {
            vm.Free(obj);
        }
        return new GoFunc(type, args => Call(host, name, args));
    }

    /// <summary>Calls a function of the bindings that a script gave a template, in this VM.</summary>
    public GoValue Call(HostFunction f, GoValue[] args)
    {
        var self = f.Self is null ? JSValue.Undefined : vm.ToJs(f.Self);
        var fn = JSValue.Undefined;
        try
        {
            fn = vm.NewFunction("", f.Length, f.Body);
            return Call(fn, self, args, r => GoFuncs.Result(f, GoValue.FromExport(vm.ExportWithFunctions(r), this)));
        }
        finally
        {
            vm.Free(fn);
            vm.Free(self);
        }
    }

    GoValue Call(object host, string name, GoValue[] args)
    {
        var obj = vm.ToJs(host);
        var fn = JSValue.Undefined;
        try
        {
            fn = vm.Get(obj, name);
            return Call(fn, obj, args, r =>
            {
                // a Go method's result has its declared type: Get and GetRaw return any, the others a concrete type
                var result = Typed(host, name, args, GoValue.FromExport(vm.ExportWithFunctions(r), this));
                return result.IsValid && name is not ("get" or "getRaw") ? result : GoValue.Iface(GoTType.EmptyInterface, result);
            });
        }
        finally
        {
            vm.Free(fn);
            vm.Free(obj);
        }
    }

    // a Go error, a refused argument and a panic are all "error calling x: ..." in a template
    GoValue Call(JSValue fn, JSValue self, GoValue[] args, Func<JSValue, GoValue> read)
    {
        var jsArgs = new JSValue[args.Length];
        try
        {
            for (var i = 0; i < args.Length; i++) jsArgs[i] = vm.ToJs(ArgOf(args[i]));
            JSValue r;
            try
            {
                r = vm.Call(fn, self, jsArgs);
            }
            catch (Exception e) when (e is not (JsInterruptedException or OutOfMemoryException))
            {
                throw new GoCallError(e.Message);
            }
            try
            {
                return read(r);
            }
            finally
            {
                vm.Free(r);
            }
        }
        finally
        {
            foreach (var a in jsArgs) vm.Free(a);
        }
    }

    // A number read through the VM has lost its Go type when it is whole: a record's number field, a geo point and a
    // query's float column are float64 ("%.2f" formats them), and cobra's and pflag's numbers are ints, which the
    // usage template's rpad takes.
    static GoValue Typed(object host, string name, GoValue[] args, GoValue value)
    {
        if (value is not { IsValid: true, Data: long n } || value.Type != GoTType.Int64) return value;
        return host switch
        {
            GoCommand or GoCommandGroup or GoFlagSet or GoFlag => GoValue.Of(GoTType.Int, n),
            Rec r => name switch
            {
                "getInt" => GoValue.Of(GoTType.Int, n),
                "getFloat" => Float(),
                "get" or "getRaw" when args is [var key] && ArgOf(key) is string field && r.Get(field) is double => Float(),
                _ => value,
            },
            GeoPoint => Float(),
            GoDurationValue when name is "hours" or "minutes" or "seconds" => Float(),
            DbxStruct row when Array.Exists(row.Shape.Fields, f => f.GoName == name && f.Type == DbxType.Float64) => Float(),
            _ => value,
        };

        GoValue Float() => GoValue.Of(GoTType.Float64, (double)n);
    }

    // a method's argument as the script gets it: Go's time values as the bound Go values, the rest as goja exports them
    static object? ArgOf(GoValue v)
    {
        while (v.IsValid && v.Kind == SmrutiBase.Jsvm.Template.GoKind.Interface) v = v.Elem();
        if (!v.IsValid) return null;
        if (v.Data is GoTime t) return t;
        if (v.Type == MonthType || v.Type == WeekdayType || v.Type == DurationType) return Named(v);
        if (v.Kind == SmrutiBase.Jsvm.Template.GoKind.Pointer && v.Data is { } host && host is not GoErrorValue) return host;
        return GoHtmlEscapers.ToRaw(v);
    }

    static object? Named(GoValue v) =>
        v.Type == MonthType ? new GoMonthValue((int)v.Int)
        : v.Type == WeekdayType ? new GoWeekdayValue((int)v.Int)
        : v.Type == DurationType ? new GoDurationValue(v.Int)
        : v.Type == FileModeType ? new GoFileMode((uint)v.Int)
        : v.Type == GoTType.JsonRaw ? new GoJsonRaw(v.Type.StringOf!(v))
        : null;

    public object? HostOf(GoValue value) => Named(value);

    public bool Field(object host, string goName, out GoValue value)
    {
        value = GoValue.Invalid;
        var obj = vm.ToJs(host);
        try
        {
            // a NULL in a nullable column: a nil pointer, which prints as <nil> and is false
            if (host is DbxStruct row && Array.FindIndex(row.Shape.Fields, f => f.GoName == goName) is var i and >= 0 && row.Values[i] is null && row.Shape.Fields[i].Type is { Elem: { } elem } type && type.Name.StartsWith('*'))
            {
                value = GoValue.PointerTo(elem.Name, GoValue.Invalid);
                return true;
            }
            var v = vm.Get(obj, DbxBinds.JsName(goName));
            try
            {
                if (v.IsUndefined || vm.IsFunction(v)) return false;
                value = Typed(host, goName, [], GoValue.FromExport(vm.ExportWithFunctions(v), this));
                return true;
            }
            finally
            {
                vm.Free(v);
            }
        }
        finally
        {
            vm.Free(obj);
        }
    }

    static readonly GoTType MonthType = new("time.Month", SmrutiBase.Jsvm.Template.GoKind.Int) { IsStringer = true, StringOf = v => TimeBinds.MonthName((int)v.Int) };
    static readonly GoTType WeekdayType = new("time.Weekday", SmrutiBase.Jsvm.Template.GoKind.Int) { IsStringer = true, StringOf = v => TimeBinds.DayName((int)v.Int) };
    static readonly GoTType DurationType = new("time.Duration", SmrutiBase.Jsvm.Template.GoKind.Int64) { IsStringer = true, StringOf = v => GoDuration.String(v.Int) };

    static readonly GoTType FileModeType = new("fs.FileMode", SmrutiBase.Jsvm.Template.GoKind.Int64) { IsStringer = true, StringOf = v => new GoFileMode((uint)v.Int).ToString() };

    // the values that aren't pointers to a struct in Go: number types with a String() method, JSON types, slices
    public bool TryValue(object host, out GoValue value)
    {
        value = host switch
        {
            GoMonthValue m => GoValue.Of(MonthType, (long)m.Month),
            GoWeekdayValue d => GoValue.Of(WeekdayType, (long)d.Day),
            GoDurationValue d => GoValue.Of(DurationType, d.Ns),
            GoFileMode m => GoValue.Of(FileModeType, (long)m.Value),
            // a json field's value, and what a query filled: rows (arrayOf), JSON columns, a nullable column
            GoJsonRaw j => GoValue.Of(GoTType.JsonRaw, System.Text.Encoding.UTF8.GetBytes(j.ToString())),
            GoJsonMap m => GoValue.Of(GoTType.JsonMap, m.Map is null ? null : new ExportedMap(m.Map, this)),
            GoJsonArray a => GoValue.Of(GoTType.JsonArray, a.Items is null ? null : new ExportedSlice(a.Items, this)),
            GoSlice s => GoValue.Of(new("*[]" + s.Elem.Name, SmrutiBase.Jsvm.Template.GoKind.Slice) { Elem = GoTType.EmptyInterface }, new ExportedSlice(s.Items, this)),
            GoPtr p => GoValue.PointerTo(p.Elem.Name, GoValue.FromExport(p.Value, this)),
            _ => GoValue.Invalid,
        };
        return value.IsValid;
    }

    public string? Text(object host) => host switch
    {
        GoErrorValue e => e.Text,
        GoInstant t => GoDate.Format(t),
        GeoPoint p => p.ToString(),
        Exception e => e.Message,
        _ => null,
    };
}

/// <summary><c>$template</c>: PocketBase's template Registry and its Renderer as Go struct objects.</summary>
internal static class TemplateBinds
{
    static TemplateRegistry Reg(object s) => (TemplateRegistry)s;

    static readonly GoType RegistryType = new("Registry", [],
    [
        new("addFuncs", 1, (vm, s, a) =>
        {
            var arg = JsVm.Arg(a, 0);
            if (arg.IsObject && vm.ExportWithFunctions(arg) is Dictionary<string, object?> funcs)
                foreach (var (name, fn) in funcs) Reg(s).AddFunc(name, GoValue.FromExport(fn, null));
            return vm.ToJs(s);
        }),
        new("loadFS", 2, (vm, s, a) =>
        {
            var fsys = vm.GetHost(JsVm.Arg(a, 0)) as IGoFS
                ?? throw new JsErrorException(JsErrorKind.TypeError, "could not convert " + JsConvert.String(vm, JsVm.Arg(a, 0)) + " to fs.FS");
            return vm.ToJs(Reg(s).LoadFS(fsys, new JsCall(vm, default, a).Strings(1)));
        }),
        new("loadFiles", 1, (vm, s, a) =>
        {
            // the cache is shared with loadString and loadFS, so no names finds a cached loadString("")
            return vm.ToJs(Reg(s).LoadFiles(new JsCall(vm, default, a).Strings(0)));
        }),
        new("loadString", 1, (vm, s, a) => vm.ToJs(Reg(s).LoadString(JsConvert.String(vm, JsVm.Arg(a, 0))))),
    ]);

    static readonly GoType RendererType = new("Renderer", [],
    [
        new("render", 1, (vm, s, a) =>
        {
            var hosts = new VmHostResolver(vm);
            var data = GoValue.FromExport(vm.ExportWithFunctions(JsVm.Arg(a, 0)), hosts);
            return vm.NewString(((TemplateRenderer)s).Render(data, hosts));
        }),
    ]);

    static readonly JsClass<TemplateRegistry> RegistryClass = Struct<TemplateRegistry>(RegistryType);
    static readonly JsClass<TemplateRenderer> RendererClass = Struct<TemplateRenderer>(RendererType);

    /// <summary><c>$template</c>: the registry shared by the VMs of one hooks load, or of the migrations.</summary>
    public static void Bind(JsRuntime rt, TemplateRegistry registry)
    {
        GC.KeepAlive(RegistryClass);
        GC.KeepAlive(RendererClass);
        rt.SetGlobal("$template", registry);
    }
}
