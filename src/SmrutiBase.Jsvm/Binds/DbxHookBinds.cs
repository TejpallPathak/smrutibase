using SmrutiBase.Jsvm.QuickJs;
using SmrutiBase.Jsvm.Runtime;

namespace SmrutiBase.Jsvm.Binds;

/// <summary>
/// What a script can put into a dbx query (B9): its hooks (<c>withExecHook</c>, <c>withOneHook</c>, <c>withAllHook</c>,
/// a select's <c>withBuildHook</c>), its log functions (<c>logFunc</c>, <c>perfFunc</c>, <c>queryLogFunc</c>,
/// <c>execLogFunc</c>) and the name mappers it shows; and what a query's columns say about themselves
/// (<c>rows().columnTypes()</c>, as modernc's SQLite driver answers database/sql).
/// </summary>
internal static class DbxHookBinds
{
    const string OneHookType = "dbx.OneHookFunc", AllHookType = "dbx.AllHookFunc";

    public static JSValue WithExecHook(JsCall c, DbxQuery q)
    {
        var hook = CommandBinds.FunctionArg(c, 0, "dbx.ExecHookFunc");
        q.WithExecHook(hook is null ? null : (query, run) => Passed(query, () => hook.CallPlain(query, new ScriptCallback(0, (_, _, _) =>
        {
            run();
            return JSValue.Undefined;
        }))));
        return c.Vm.Dup(c.This);
    }

    public static JSValue WithOneHook(JsCall c, DbxQuery q)
    {
        q.OneHook = ScanHook(CommandBinds.FunctionArg(c, 0, OneHookType));
        return c.Vm.Dup(c.This);
    }

    public static JSValue WithAllHook(JsCall c, DbxQuery q)
    {
        q.AllHook = ScanHook(CommandBinds.FunctionArg(c, 0, AllHookType));
        return c.Vm.Dup(c.This);
    }

    // (q, target, op) => op(target): the array a slice is shown as is filled again after each op, as Go's slice is one value
    static Action<DbxQuery, object?, Action<object?>>? ScanHook(ScriptFunction? hook) => hook is null ? null : (query, target, scan) =>
        Passed(query, () => hook.CallPlain(query, target, new ScriptCallback(1, (vm, th, args) => DbxBinds.Fill(new JsCall(vm, th, args), scan))));

    // PocketBase's lock retry adds the query to every error, a script's too.
    static void Passed(DbxQuery query, Action call)
    {
        try
        {
            call();
        }
        catch (Exception e) when (query.LockRetry && e is not (DbxError or OperationCanceledException or GoPanicException or JsInterruptedException))
        {
            throw new DbxError(JsvmPlugin.ErrorText(e));
        }
    }

    /// <summary>dbx's WithBuildHook; a query has one, so PocketBase's own (the lock retry, the records) goes.</summary>
    public static JSValue WithBuildHook(JsCall c, DbxSelect q)
    {
        var hook = CommandBinds.FunctionArg(c, 0, "dbx.BuildHookFunc");
        q.BuildHook = hook is null ? null : built => hook.CallIgnoring(built);
        return c.Vm.Dup(c.This);
    }

    /// <summary>dbx's SelectQuery.Info with its BuildHook as a function.</summary>
    public static JSValue Info(JsCall c, DbxSelect q)
    {
        var info = c.Return(q.Info());
        var hook = q.BuildHook;
        c.Vm.Set(info, "buildHook", hook is null ? JSValue.Null : c.Vm.NewFunction("", 1, (vm, th, args) =>
        {
            hook(new JsCall(vm, th, args).Host<DbxQuery>(0) ?? throw new GoPanicException("runtime error: invalid memory address or nil pointer dereference"));
            return JSValue.Undefined;
        }));
        return info;
    }

    // ---- the function fields ----------------------------------------------------------------------------------------

    /// <summary>dbx's Query.FieldMapper and SelectQuery.FieldMapper: DefaultFieldMapFunc, or the function a script put there.</summary>
    public static JSValue FieldMapper(JsVm vm) => vm.NewFunction("github.com/pocketbase/dbx.DefaultFieldMapFunc", 1,
        (v, _, args) => v.NewString(DbxModel.DefaultFieldMapFunc(JsConvert.String(v, JsVm.Arg(args, 0)))));

    /// <summary>dbx's SelectQuery.TableMapper: GetTableName.</summary>
    public static JSValue TableMapper(JsVm vm) => vm.NewFunction("github.com/pocketbase/dbx.GetTableName", 1,
        (v, th, args) => v.NewString(DbxModel.TableName(new JsCall(v, th, args).Any(0))));

    /// <summary>The four log functions a query has, each null until a script sets it.</summary>
    public static JsClass<DbxQuery> LogFields(this JsClass<DbxQuery> cls)
    {
        Add("logFunc", "dbx.LogFunc", l => l.Log, (l, f) => l.Log = f);
        Add("perfFunc", "dbx.PerfFunc", l => l.Perf, (l, f) => l.Perf = f);
        Add("queryLogFunc", "dbx.QueryLogFunc", l => l.Query, (l, f) => l.Query = f);
        Add("execLogFunc", "dbx.ExecLogFunc", l => l.Exec, (l, f) => l.Exec = f);
        return cls;

        void Add(string name, string goType, Func<ScriptLogs, ScriptFunction?> get, Action<ScriptLogs, ScriptFunction?> set) => cls.Property(name,
            (vm, q) => q.Logs is ScriptLogs logs && get(logs) is { } f ? vm.Dup(f.Value(vm)) : JSValue.Null,
            (vm, q, v) =>
            {
                if (!v.IsNullish && !vm.IsFunction(v))
                {
                    FilesystemBinds.Fail(vm, "could not convert " + SecurityBinds.GoString(vm, v) + " to " + goType);
                    return;
                }
                q.Logs ??= new ScriptLogs();
                set((ScriptLogs)q.Logs, v.IsNullish ? null : new ScriptFunction(vm, v));
            });
    }

    sealed class ScriptLogs : DbxLogFuncs
    {
        public ScriptFunction? Log { get; set; }
        public ScriptFunction? Perf { get; set; }
        public ScriptFunction? Query { get; set; }
        public ScriptFunction? Exec { get; set; }

        public override void Write(DbxQuery query, string kind, TimeSpan took, string sql, object? result, DbxError? error)
        {
            var exec = kind == "Execute";
            var ns = took.Ticks * 100;
            var context = query.Context ?? GoContext.Background;
            (exec ? Exec : Query)?.CallIgnoring(context, new GoDurationValue(ns), sql, result, error is null ? null : ScriptFunction.ErrorValue(error));
            Log?.CallIgnoring("[%.2fms] " + kind + " SQL: %v", (double)(ns / 1_000_000), sql);
            Perf?.CallIgnoring(ns, sql, exec);
        }
    }

    // ---- column types -----------------------------------------------------------------------------------------------

    /// <summary>database/sql's Rows.ColumnTypes: each column as the driver describes it at the current row.</summary>
    public static JSValue ColumnTypes(JsCall c, DbxRows r)
    {
        if (r.Closed) throw new DbxError("sql: Rows are closed");
        var row = r.Data.Count == 0 ? null : r.Data[Math.Clamp(r.Position, 0, r.Data.Count - 1)];
        return c.Return(r.Columns.Select((name, i) => (object?)new ColumnType(name, i < r.DeclTypes.Length ? r.DeclTypes[i] : "", row?[i])).ToList());
    }

    // sql.ColumnType over modernc's rows: everything but the declared type comes from the value of the current row.
    sealed class ColumnType(string name, string declared, object? value)
    {
        public string Name { get; } = name;
        public string Declared { get; } = declared;
        public object? Value { get; } = value;

        // a DATE, DATETIME or TIMESTAMP column's text reaches the row as a time; the driver still answers for the text
        public bool HasLength => Value is string or byte[] or GoTime;

        public string? ScanType => Value switch
        {
            long => Declared.ToLowerInvariant() switch
            {
                "boolean" => "bool",
                "date" or "datetime" or "time" or "timestamp" => "time.Time",
                _ => "int64",
            },
            double => "float64",
            string or GoTime => "string",
            byte[] => "[]uint8",
            _ => null,
        };
    }

    // Go's reflect.Type, as far as a script reads it
    sealed class GoReflectType(string name)
    {
        public string Name { get; } = name;
    }

    static readonly JsClass<ColumnType> ColumnTypeClass = new JsClass<ColumnType>("ColumnType")
        .Method("name", 0, (c, t) => c.Vm.NewString(t.Name))
        .Method("databaseTypeName", 0, (c, t) => c.Vm.NewString(t.Declared))
        .Method("length", 0, (c, t) => c.Return(new List<object?> { t.HasLength ? long.MaxValue : 0L, t.HasLength }))
        .Method("nullable", 0, (c, _) => c.Return(new List<object?> { true, true }))
        .Method("decimalSize", 0, (c, _) => c.Return(new List<object?> { 0L, 0L, false }))
        .Method("scanType", 0, (c, t) => t.ScanType is { } scan ? c.Return(new GoReflectType(scan)) : JSValue.Null)
        .Json(_ => "{}");

    static readonly JsClass<GoReflectType> ReflectTypeClass = new JsClass<GoReflectType>("Type")
        .Method("name", 0, (c, t) => c.Vm.NewString(t.Name.StartsWith("[]", StringComparison.Ordinal) ? "" : t.Name[(t.Name.LastIndexOf('.') + 1)..]))
        .Method("string", 0, (c, t) => c.Vm.NewString(t.Name))
        .Json(_ => "{}")
        .Stringer(t => t.Name);

    /// <summary>Registers the classes of this file (their static fields).</summary>
    public static void Init() => _ = (ColumnTypeClass, ReflectTypeClass);
}
