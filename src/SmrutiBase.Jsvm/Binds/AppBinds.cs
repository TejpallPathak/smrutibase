using System.Text;
using Microsoft.Data.Sqlite;
using SmrutiBase.GoHttp;
using SmrutiBase.Jsvm.QuickJs;
using SmrutiBase.Jsvm.Runtime;

namespace SmrutiBase.Jsvm.Binds;

using static GoStructs;

/// <summary>
/// The rest of PocketBase's app for scripts (B9 phase 2 step 4, part 10): counting and finding records with expressions,
/// tokens, expands, access checks, the MFA, OTP, sign-in origin and external auth finders, logs and the auxiliary
/// database, table and view helpers, imports, settings, contexts and transactions, the cron scheduler, the realtime
/// clients, backups and migrations. <see cref="ModelBinds.AppClass"/> has the finders and saves of step 3.
/// </summary>
internal static class AppBinds
{
    // ---- the values it hands out -------------------------------------------------------------------------------------

    /// <summary>A record of an auth-support collection with getters of its own (core.MFA, core.OTP, core.AuthOrigin).</summary>
    internal abstract class RecordProxy(Rec record) : IJsProxy, IGoJsonMarshaler
    {
        /// <summary>The record; a script can take it out (<c>setProxyRecord(null)</c>), and using the proxy is then Go's nil dereference.</summary>
        public Rec? Proxied { get; set; } = record;
        public Rec Record => Proxied ?? throw new GoPanicException(NilPanic);
        public object Target => Record;
        public string? MarshalGoJson() => GoJsonWriter.TryMarshal(Record);
    }

    internal sealed class Mfa(Rec record) : RecordProxy(record);
    internal sealed class Otp(Rec record) : RecordProxy(record);
    internal sealed class AuthOrigin(Rec record) : RecordProxy(record);

    /// <summary>core.TableInfoRow.</summary>
    internal sealed record TableInfoRow(long Pk, long Index, string Name, string Type, bool NotNull, string? Default) : IGoJsonMarshaler
    {
        // the struct has no json tags, so Go writes its own field names
        public string MarshalGoJson() => $"{{\"PK\":{Pk},\"Index\":{Index},\"Name\":{GoJsonWriter.TryMarshal(Name)},\"Type\":{GoJsonWriter.TryMarshal(Type)},"
            + $"\"NotNull\":{(NotNull ? "true" : "false")},\"DefaultValue\":{{\"String\":{GoJsonWriter.TryMarshal(Default ?? "")},\"Valid\":{(Default is null ? "false" : "true")}}}}}";
    }

    /// <summary>core.LogsStatsItem.</summary>
    internal sealed record LogsStatsItem(GoInstant Date, long Total) : IGoJsonMarshaler
    {
        public string MarshalGoJson() => $"{{\"date\":{GoJsonWriter.TryMarshal(Date)},\"total\":{Total}}}";
    }

    /// <summary><c>new TimeoutContext(seconds, parent)</c>: a context with its cancel function.</summary>
    internal sealed class TimeoutContext(GoContext context) : IJsProxy
    {
        public GoContext Context { get; } = context;
        public object Target => Context;
    }

    /// <summary>core.TxAppInfo of a transaction's app.</summary>
    internal sealed class TxInfo(SmrutiApp app)
    {
        public SmrutiApp App { get; } = app;
    }

    internal static JsClass<T> RefClass<T>(string name, string table) where T : RecordProxy => new JsClass<T>(name, ModelBinds.RecordClass)
        .Value("record", a => a.Proxied)
        .Method("proxyRecord", 0, (c, a) => c.Return(a.Proxied))
        .Action("setProxyRecord", 1, (c, a) => a.Proxied = c.Host<Rec>(0))
        .Action("preValidate", 1, (_, a) =>
        {
            if (a.Proxied?.Collection.Name != table) throw new GoError("missing or invalid " + (name.Length == 3 ? name.ToLowerInvariant() : name) + " ProxyRecord");
        })
        .Method("collectionRef", 0, (c, a) => c.Vm.NewString(a.Record.GetString("collectionRef")))
        .Action("setCollectionRef", 1, (c, a) => a.Record.Set("collectionRef", c.String(0)))
        .Method("recordRef", 0, (c, a) => c.Vm.NewString(a.Record.GetString("recordRef")))
        .Action("setRecordRef", 1, (c, a) => a.Record.Set("recordRef", c.String(0)))
        .Method("created", 0, (c, a) => c.Return(GoDate.ParseDateTime(a.Record.GoGet("created"))))
        .Method("updated", 0, (c, a) => c.Return(GoDate.ParseDateTime(a.Record.GoGet("updated"))))
        .Json(a => GoJsonWriter.TryMarshal(a.Record));

    static readonly JsClass<Mfa> MfaClass = RefClass<Mfa>("MFA", "_mfas")
        .Method("method", 0, (c, m) => c.Vm.NewString(m.Record.GetString("method")))
        .Action("setMethod", 1, (c, m) => m.Record.Set("method", c.String(0)))
        .Method("hasExpired", 1, (c, m) => JSValue.Bool(HasExpired(m.Record, c.Int(0))));

    static readonly JsClass<Otp> OtpClass = RefClass<Otp>("OTP", "_otps")
        .Method("sentTo", 0, (c, o) => c.Vm.NewString(o.Record.GetString("sentTo")))
        .Action("setSentTo", 1, (c, o) => o.Record.Set("sentTo", c.String(0)))
        .Method("hasExpired", 1, (c, o) => JSValue.Bool(HasExpired(o.Record, c.Int(0))));

    static readonly JsClass<AuthOrigin> AuthOriginClass = RefClass<AuthOrigin>("AuthOrigin", "_authOrigins")
        .Method("fingerprint", 0, (c, o) => c.Vm.NewString(o.Record.GetString("fingerprint")))
        .Action("setFingerprint", 1, (c, o) => o.Record.Set("fingerprint", c.String(0)));

    // time.Since(created) > maxElapsed, a time.Duration in nanoseconds
    static bool HasExpired(Rec record, long nanos)
    {
        var created = GoDate.ParseDateTime(record.GoGet("created"));
        var now = GoInstant.From(DateTime.UtcNow);
        return (Int128)(now.Sec - created.Sec) * 1_000_000_000 + (now.Nsec - created.Nsec) > nanos;
    }

    static readonly JsClass<TableInfoRow> TableInfoClass = Struct<TableInfoRow>(new("TableInfoRow",
    [
        ReadOnly("pk", (vm, s) => vm.ToJs(((TableInfoRow)s).Pk)),
        ReadOnly("index", (vm, s) => vm.ToJs(((TableInfoRow)s).Index)),
        ReadOnly("name", (vm, s) => vm.NewString(((TableInfoRow)s).Name)),
        ReadOnly("type", (vm, s) => vm.NewString(((TableInfoRow)s).Type)),
        ReadOnly("notNull", (vm, s) => JSValue.Bool(((TableInfoRow)s).NotNull)),
        // sql.NullString
        ReadOnly("defaultValue", (vm, s) => vm.ToJs(new Dictionary<string, object?>
        {
            ["string"] = ((TableInfoRow)s).Default ?? "", ["valid"] = ((TableInfoRow)s).Default is not null,
        })),
    ], []));

    static readonly JsClass<LogsStatsItem> LogsStatsClass = Struct<LogsStatsItem>(new("LogsStatsItem",
    [
        ReadOnly("date", (vm, s) => vm.ToJs(((LogsStatsItem)s).Date)),
        ReadOnly("total", (vm, s) => vm.ToJs(((LogsStatsItem)s).Total)),
    ], []));

    static LogEntry L(object s) => (LogEntry)s;

    static readonly GoField LogId = new("id", (vm, s) => vm.NewString(L(s).Id), (vm, s, v) => L(s).Id = JsConvert.String(vm, v));

    static readonly GoMethod[] LogModelMethods =
    [
        new("isNew", 0, (_, s, _) => JSValue.Bool(L(s).IsNew)),
        new("lastSavedPK", 0, (vm, s, _) => vm.NewString(L(s).LastSavedPK)),
        new("markAsNew", 0, (_, s, _) =>
        {
            L(s).MarkAsNew();
            return JSValue.Undefined;
        }),
        new("markAsNotNew", 0, (_, s, _) =>
        {
            L(s).MarkAsNotNew();
            return JSValue.Undefined;
        }),
        new("pk", 0, (vm, s, _) => vm.NewString(L(s).PK)),
        new("postScan", 0, (_, s, _) =>
        {
            L(s).MarkAsNotNew();
            return JSValue.Undefined;
        }),
    ];

    // the embedded core.BaseModel of a log
    sealed record LogModel(LogEntry Log);

    static readonly JsClass<LogModel> LogModelClass = Struct<LogModel>(new("BaseModel", [LogId with { Get = (vm, s) => LogId.Get(vm, ((LogModel)s).Log), Set = (vm, s, v) => LogId.Set(vm, ((LogModel)s).Log, v) }],
        [.. LogModelMethods.Select(m => m with { Body = (vm, s, a) => m.Body(vm, ((LogModel)s).Log, a) })]));

    static readonly JsClass<LogEntry> LogClass = Struct<LogEntry>(new("Log",
    [
        ReadOnly("baseModel", (vm, s) => vm.ToJs(new LogModel(L(s)))),
        LogId,
        new("created", (vm, s) => vm.ToJs(L(s).Created), (vm, s, v) => L(s).Created = GoDate.ParseDateTime(JsConvert.Export(vm, v))),
        new("data", (vm, s) => vm.ToJs(L(s).Data), (vm, s, v) => L(s).Data = DbxBinds.Norm(JsConvert.Export(vm, v)) switch
        {
            GoJsonMap m => m,
            Dictionary<string, object?> d => new GoJsonMap(d),
            null => new GoJsonMap(null),
            var other => throw new JsErrorException(JsErrorKind.TypeError, "could not convert " + GoTypes.NameOf(other, deref: false) + " to types.JSONMap[interface {}]"),
        }),
        new("message", (vm, s) => vm.NewString(L(s).Message), (vm, s, v) => L(s).Message = JsConvert.String(vm, v)),
        new("level", (vm, s) => vm.ToJs(L(s).Level), (vm, s, v) => L(s).Level = SecurityBinds.GoInt64(vm, v)),
    ],
    [
        new("dbExport", 1, (vm, s, a) => vm.ToJs(L(s).DbExport(((vm.GetHost(JsVm.Arg(a, 0)) as SmrutiApp) ?? throw new GoPanicException(NilPanic)).Settings().Logs.MaxDataSize))),
        .. LogModelMethods,
        new("tableName", 0, (vm, s, _) => vm.NewString(L(s).TableName)),
    ]));

    static GoField ReadOnly(string name, GoGet get) => new(name, get, (vm, _, _) =>
    {
        if (vm.CallerThrows) throw new JsErrorException(JsErrorKind.TypeError, "'" + name + "' is read-only");
    });

    // ---- contexts -----------------------------------------------------------------------------------------------------

    // Go's context.Context. Err is a Go error result, so goja throws it once the context is over.
    static readonly JsClass<GoContext> ContextClass = new JsClass<GoContext>("Context")
        .Method("string", 0, (c, x) => c.Vm.NewString(x.ToString()))
        .Method("value", 1, (c, x) => c.Return(x.Value(c.Any(0))))
        .Method("err", 0, (_, x) => x.Err() is { } error ? throw new GoError(error) : JSValue.Null)
        .Method("deadline", 0, (c, x) =>
        {
            var at = x.Deadline();
            return c.Return(new List<object?> { at ?? new GoTime(GoInstant.Zero, 0, "UTC", null), at is not null });
        })
        .Method("done", 0, (c, _) => c.Vm.NewObject()) // a Go channel: an empty object, which a script can't wait on
        .Json(_ => "{}");

    // context.valueCtx, which embeds its parent
    static readonly JsClass<GoContext> ValueContextClass = new JsClass<GoContext>("ValueContext", ContextClass, register: false)
        .Value("context", x => x.Parent);

    static readonly JsClass<TimeoutContext> TimeoutContextClass = new JsClass<TimeoutContext>("TimeoutContext", ContextClass)
        .Value("context", t => t.Context)
        .Action("cancel", 0, (_, t) => t.Context.Cancel());

    internal static GoContext? ContextOf(object? v) => (v is IJsProxy p ? p.Target : v) as GoContext;

    // ---- transactions -------------------------------------------------------------------------------------------------

    static readonly JsClass<TxInfo> TxInfoClass = new JsClass<TxInfo>("TxAppInfo")
        .Action("onComplete", 1, (c, t) =>
        {
            var vm = c.Vm;
            var fn = c[0];
            if (!vm.IsFunction(fn)) throw new GoPanicException(NilPanic);
            // While this VM waits for the transaction, the function runs in it once the transaction ends. In a hook
            // handler inside someone else's transaction this VM is free again by then, so the function runs in another
            // one from its source text, as every handler does.
            if (JsRuntime.Of(vm).TxCalls is { } calls) calls.Add(t.App, fn);
            else
            {
                var run = Background(vm, c.String(0));
                t.App.OnTxComplete(error =>
                {
                    run([ErrorValue(error)]);
                    return Task.CompletedTask;
                });
            }
        });

    /// <summary>A Go error as a value a script gets: its string form is its text, a JavaScript exception's with goja's stack lines after it.</summary>
    internal static object? ErrorValue(Exception? error) => error switch
    {
        null => null,
        JsException e when e.GojaText.StartsWith(e.Message + " at ", StringComparison.Ordinal) => Value(e.Message + "\n\tat " + e.GojaText[(e.Message.Length + 4)..] + "\n"),
        _ => Value(ErrorText(error)),
    };

    static GoErrorValue Value(string text) => new(new GoNetError(GoStr.FromText(text)));

    static string ErrorText(Exception error) => error is JsException e ? e.GojaText : error.Message;

    internal static Action<object?[]> Background(JsVm vm, string function) =>
        JsRuntime.Of(vm).Background?.Invoke(vm, function) ?? throw new NotSupportedYetException("a function that runs later, in a migration,");

    // ---- cron ---------------------------------------------------------------------------------------------------------

    // PocketBase's tools/cron. A job's function runs in a VM of its own from its source text, as cronAdd's does (goja
    // runs it in the VM that added it, at the same time as whatever that VM does then).
    static readonly JsClass<Cron> CronClass = new JsClass<Cron>("Cron")
        .Action("setInterval", 1, (c, cron) =>
        {
            var d = c.Int(0);
            if (d <= 0) throw new GoPanicException("non-positive interval for NewTicker");
            cron.SetInterval(TimeSpan.FromTicks(Math.Max(d / 100, 1)));
        })
        .Action("setTimezone", 1, (c, cron) => cron.SetTimezone(c.Host<GoLocation>(0) ?? throw new GoPanicException(NilPanic)))
        .Action("add", 3, (c, cron) => AddJob(c, cron))
        .Action("mustAdd", 3, (c, cron) =>
        {
            try
            {
                AddJob(c, cron);
            }
            catch (GoError e)
            {
                throw new GoPanicException(e.Message);
            }
        })
        .Action("remove", 1, (c, cron) => cron.Remove(c.String(0)))
        .Action("removeAll", 0, (_, cron) => cron.RemoveAll())
        .Method("total", 0, (_, cron) => JSValue.Int32(cron.Total()))
        .Method("jobs", 0, (c, cron) => c.Return(cron.Jobs()))
        .Action("stop", 0, (_, cron) => cron.Stop())
        .Action("start", 0, (_, cron) => cron.Start())
        .Method("hasStarted", 0, (_, cron) => JSValue.Bool(cron.HasStarted()));

    static readonly JsClass<CronJob> CronJobClass = new JsClass<CronJob>("Job")
        .Method("id", 0, (c, j) => c.Vm.NewString(j.Id))
        .Method("expression", 0, (c, j) => c.Vm.NewString(j.Expression))
        .Action("run", 0, (_, j) => CoreBinds.Wait(j.RunAsync()))
        .MarshalJson(j => GoJsonWriter.TryMarshal(j))
        .Json(j => GoJsonWriter.TryMarshal(j));

    static void AddJob(JsCall c, Cron cron)
    {
        Action? job = null;
        if (c.Vm.IsFunction(c[2]))
        {
            var run = Background(c.Vm, c.String(2));
            job = () => run([]);
        }
        try
        {
            cron.Add(c.String(0), c.String(1), job!);
        }
        catch (ArgumentException e)
        {
            throw new GoError(e.Message);
        }
    }

    // ---- realtime -----------------------------------------------------------------------------------------------------

    static readonly JsClass<Realtime> BrokerClass = new JsClass<Realtime>("Broker")
        .Method("clients", 0, (c, b) => c.Return(b.Clients().ToDictionary(x => x.Id, x => (object?)x, StringComparer.Ordinal)))
        .Method("chunkedClients", 1, (c, b) => c.Return(b.Clients().Chunk((int)Math.Clamp(c.Int(0), 1, int.MaxValue)).Select(l => l.ToList()).ToList()))
        .Method("totalClients", 0, (_, b) => JSValue.Int32(b.Count))
        .Method("clientById", 1, (c, b) =>
        {
            var id = c.String(0);
            return c.Return(b.ClientById(id) ?? throw new GoError("no client associated with connection ID " + Go.Quote(id)));
        })
        .Action("register", 1, (c, b) => b.Register(c.Host<RealtimeClient>(0) ?? throw new GoPanicException(NilPanic)))
        .Action("unregister", 1, (c, b) => b.Unregister(c.String(0)));

    static readonly JsClass<RealtimeClient> ClientClass = new JsClass<RealtimeClient>("Client")
        .Method("id", 0, (c, x) => c.Vm.NewString(x.Id))
        .Method("channel", 0, (c, _) => c.Vm.NewObject()) // a Go channel: an empty object, which a script can't read
        .Method("subscriptions", 1, (c, x) => c.Return(x.Subscriptions(c.Strings(0)).ToDictionary(p => p.Key, p => (object?)new Dictionary<string, object?>
        {
            ["query"] = TextMap(p.Value.Query), ["headers"] = TextMap(p.Value.Headers),
        }, StringComparer.Ordinal)))
        .Action("subscribe", 1, (c, x) => x.Subscribe(c.Strings(0)))
        .Action("unsubscribe", 1, (c, x) => x.Unsubscribe(c.Strings(0)))
        .Method("hasSubscription", 1, (c, x) => JSValue.Bool(x.HasSubscription(c.String(0))))
        .Method("get", 1, (c, x) => c.Return(x.Get(c.String(0))))
        .Action("set", 2, (c, x) => x.Set(c.String(0), c.Any(1) is IJsProxy { Target: Rec r } ? r : c.Any(1)))
        .Action("unset", 1, (c, x) => x.Unset(c.String(0)))
        .Action("discard", 0, (_, x) => x.Discard())
        .Method("isDiscarded", 0, (_, x) => JSValue.Bool(x.IsDiscarded))
        .Action("send", 1, (c, x) => x.Send(MessageArg(c, 0)));

    static Dictionary<string, object?> TextMap(IReadOnlyDictionary<string, string> map) =>
        map.ToDictionary(p => p.Key, p => (object?)p.Value, StringComparer.Ordinal);

    static readonly (string Js, string Go, string Type)[] MessageFields = [("name", "Name", "string"), ("data", "Data", "[]uint8")];

    // a subscriptions.Message argument: one, or an object with its fields
    static RealtimeMessage MessageArg(JsCall c, int index)
    {
        if (c.Host<RealtimeMessage>(index) is { } m) return m;
        var made = new RealtimeMessage("", []);
        if (c[index].IsNullish) return made;
        if (!c[index].IsObject) throw SecurityBinds.Param(index, "could not convert " + SecurityBinds.GoString(c.Vm, c[index]) + " to subscriptions.Message");
        return GoParts.Into(c.Vm, c[index], MessageFields, made) is { } error ? throw SecurityBinds.Param(index, error) : made;
    }

    // ---- the app's functions ------------------------------------------------------------------------------------------

    /// <summary>Adds the functions to the app's class.</summary>
    public static JsClass<SmrutiApp> AddTo(JsClass<SmrutiApp> cls)
    {
        Records(cls);
        AuthSupport(cls);
        Logs(cls);
        Tables(cls);
        Collections(cls);
        App(cls);
        HookBinds.AddTo(cls);
        return cls;
    }

    // ---- records --

    static void Records(JsClass<SmrutiApp> cls) => cls
        .Method("countRecords", 2, (c, app) => JSValue.Number(Count(c, DbxBinds.RecordQuery(app, c.Any(0)), 1)))
        .Method("findAllRecords", 2, (c, app) => c.Return(All(Filtered(c, DbxBinds.RecordQuery(app, c.Any(0)), 1))))
        .Method("findRecordById", 3, FindRecordById)
        .Method("findRecordsByIds", 3, FindRecordsByIds)
        .Method("findAuthRecordByToken", 2, (c, app) => c.Return(FindAuthRecordByToken(app, c.String(0), c.Strings(1))))
        .Method("findRecordByViewFile", 3, (c, app) =>
        {
            var view = ModelBinds.CollectionArg(app, c.Any(0));
            var (field, filename) = (c.String(1), c.String(2));
            app.CheckContext();
            return c.Return(Sql(() =>
            {
                var (source, original) = Views.FindFileSource(app.State.Collections, view, field);
                return app.State.Records.FindByFile(source, original, filename);
            }) ?? throw new GoError(ModelBinds.NoRows));
        })
        .Method("canAccessRecord", 3, (c, app) =>
        {
            var record = RecordArg(c, 0);
            var info = RequestInfoView.Argument(c, 1);
            if (info.Superuser) return JSValue.Bool(true);
            if (c[2].IsNullish) return JSValue.Bool(false);
            var rule = c.String(2);
            if (rule.Length == 0) return JSValue.Bool(true);
            app.CheckContext();
            return JSValue.Bool(Sql(() => app.State.Records.CanAccess(record, rule, info, app.State.Collections)));
        })
        .Method("expandRecord", 3, (c, app) => Expand(c, app, [RecordArg(c, 0)]))
        .Method("expandRecords", 3, (c, app) => Expand(c, app, RecordsOf(c.Any(0))));

    // The non-null expressions from index on, ANDed as PocketBase's CountRecords and FindAllRecords add them.
    static DbxSelect Filtered(JsCall c, DbxSelect q, int start)
    {
        foreach (var e in DbxBinds.Exprs(c, start))
            if (e is not null) q.AndWhere(e);
        return q;
    }

    static long Count(JsCall c, DbxSelect q, int start) => Total(Filtered(c, q.Select(["count(*)"]), start));

    static long Total(DbxSelect q)
    {
        var total = new GoPtr(DbxType.Int64, 0L);
        q.Row([total]);
        return total.Value is long n ? n : 0;
    }

    static List<Rec> All(DbxSelect q)
    {
        var list = new GoSlice(DbxType.PtrTo(DbxType.Record));
        q.All(list);
        return list.Items.ConvertAll(r => (Rec)r!);
    }

    static Rec One(DbxSelect q) => (Rec)q.Limit(1).One(DbxScan.BlankRecord())!;

    static DbxHashExp Hash(params (string Key, object? Value)[] items) => new(items.ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal));

    static JSValue FindRecordById(JsCall c, SmrutiApp app)
    {
        var collection = ModelBinds.CollectionArg(app, c.Any(0));
        var id = c.String(1);
        // without filter functions, the server's own lookup by id
        if (c.Count <= 2 && app.CustomContext is null)
            return c.Return(app.State.Records.FindById(collection, id) ?? throw new GoError(ModelBinds.NoRows));
        var q = DbxBinds.RecordQuery(app, collection).AndWhere(Hash((collection.Name + ".id", id)));
        RunFilters(c, 2, q);
        return c.Return(One(q));
    }

    static JSValue FindRecordsByIds(JsCall c, SmrutiApp app)
    {
        var collection = ModelBinds.CollectionArg(app, c.Any(0));
        var ids = CommandBinds.StringsArg(c, 1) ?? [];
        if (c.Count <= 2 && app.CustomContext is null) return c.Return(app.FindRecordsByIds(collection.Id, ids));
        var q = DbxBinds.RecordQuery(app, collection).AndWhere(new DbxInExp(collection.Name + ".id", [.. ids], not: false));
        RunFilters(c, 2, q);
        return c.Return(All(q));
    }

    // PocketBase's optFilters (func(q *dbx.SelectQuery) error): each function gets the query; its error is thrown on.
    static void RunFilters(JsCall c, int start, DbxSelect q)
    {
        var vm = c.Vm;
        for (var i = start; i < c.Count; i++)
        {
            if (c[i].IsNullish) continue;
            if (!vm.IsFunction(c[i])) throw SecurityBinds.Param(i, "could not convert " + SecurityBinds.GoString(vm, c[i]) + " to func(*dbx.SelectQuery) error");
            var arg = vm.ToJs(q);
            try
            {
                CallForError(vm, c[i], arg);
            }
            finally
            {
                vm.Free(arg);
            }
        }
    }

    /// <summary>
    /// Calls a JavaScript function that stands for a Go function returning an error: a thrown error goes on, a returned
    /// one is thrown, and goja can't convert any other result but undefined and null.
    /// </summary>
    internal static void CallForError(JsVm vm, JSValue function, JSValue arg)
    {
        JSValue result;
        try
        {
            result = vm.Call(function, JSValue.Undefined, arg);
        }
        catch (Exception e) when (ReferenceEquals(vm.ThrownValue, e))
        {
            throw new JsThrownException(e);
        }
        try
        {
            if (vm.GetHost(result) is Exception error) throw error;
            if (!result.IsNullish) throw new GoError("could not convert " + vm.ToNetString(result) + " to error");
        }
        finally
        {
            vm.Free(result);
        }
    }

    static Rec FindAuthRecordByToken(SmrutiApp app, string token, string[] validTypes)
    {
        if (token.Length == 0) throw new GoError("missing token");
        var claims = GoJwt.ParseUnverified(token).Claims;
        if (GoJwt.ValidationError(claims, verifyIat: true) is { } invalid) throw new GoError(invalid);
        var id = claims.GetValueOrDefault("id") as string ?? "";
        var collectionId = claims.GetValueOrDefault("collectionId") as string ?? "";
        var type = claims.GetValueOrDefault("type") as string ?? "";
        if (id.Length == 0 || collectionId.Length == 0 || type.Length == 0) throw new GoError("missing or invalid token claims");
        if (validTypes.Length > 0 && !validTypes.Contains(type, StringComparer.Ordinal))
            throw new GoError("invalid token type " + Go.Quote(type) + ", expects " + Go.Quote(string.Join(',', validTypes)));
        app.CheckContext();
        var record = app.State.Records.FindById(ModelBinds.CollectionArg(app, collectionId), id) ?? throw new GoError(ModelBinds.NoRows);
        if (!record.Collection.IsAuth) throw new GoError("the token is not associated to an auth collection record");
        var auth = record.Collection.Auth;
        var secret = type switch
        {
            "auth" => auth.AuthToken.Secret,
            "file" => auth.FileToken.Secret,
            "verification" => auth.VerificationToken.Secret,
            "passwordReset" => auth.PasswordResetToken.Secret,
            "emailChange" => auth.EmailChangeToken.Secret,
            _ => throw new GoError("unknown token type " + type),
        };
        GoJwt.ParseHs256(token, record.TokenKey() + secret);
        return record;
    }

    // expandRecord(s)(records, paths, fetch): the failed paths with their errors
    static JSValue Expand(JsCall c, SmrutiApp app, List<Rec> records)
    {
        var vm = c.Vm;
        var paths = DbxBinds.StringSlice(c, 1);
        var fn = c[2];
        Expander.Fetch fetch;
        if (fn.IsNullish)
            fetch = (field, ids) =>
            {
                app.CheckContext();
                return Task.FromResult(app.FindRecordsByIds(field.CollectionId ?? "", ids));
            };
        else if (vm.IsFunction(fn)) fetch = (field, ids) => Task.FromResult(CallFetch(vm, fn, field, ids));
        else throw SecurityBinds.Param(2, "could not convert " + SecurityBinds.GoString(vm, fn) + " to core.ExpandFetchFunc");
        // what a script expands keeps its hidden fields, also in an answer to a superuser (the enrich step shows them there)
        Expander.Fetch asStored = async (field, ids) =>
        {
            var found = await fetch(field, ids);
            foreach (var r in found) RecordsApi.HideAgain(r);
            return found;
        };
        var failed = CoreBinds.WaitFor(Expander.ExpandRecordsAsync(app.State, records, paths, asStored));
        return c.Return(failed.ToDictionary(f => f.Path, f => ErrorValue(f.Error), StringComparer.Ordinal));
    }

    static List<Rec> CallFetch(JsVm vm, JSValue fn, Field field, List<string> ids)
    {
        var fieldValue = vm.ToJs(field);
        var idsValue = JSValue.Undefined;
        var result = JSValue.Undefined;
        try
        {
            idsValue = vm.ToJs(ids);
            result = vm.Call(fn, JSValue.Undefined, fieldValue, idsValue);
            return RecordsOf(JsConvert.Export(vm, result));
        }
        finally
        {
            vm.Free(fieldValue);
            vm.Free(idsValue);
            vm.Free(result);
        }
    }

    // a []*core.Record value; nullish is a nil slice
    internal static List<Rec> RecordsOf(object? value) => value switch
    {
        null => [],
        List<Rec> list => list,
        List<object?> list => list.ConvertAll(x => (x is IJsProxy p ? p.Target : x) as Rec
            ?? throw new JsErrorException(JsErrorKind.TypeError, "could not convert " + GoTypes.NameOf(x, deref: false) + " to *core.Record")),
        _ => throw new JsErrorException(JsErrorKind.TypeError, "could not convert " + GoTypes.NameOf(value, deref: false) + " to []*core.Record"),
    };

    // a *core.Record argument; null is Go's nil, which panics once it is read
    internal static Rec RecordArg(JsCall c, int index) => (c.Any(index) is IJsProxy p ? p.Target : c.Any(index)) switch
    {
        Rec r => r,
        null => throw new GoPanicException(NilPanic),
        _ => throw SecurityBinds.Param(index, "could not convert " + SecurityBinds.GoString(c.Vm, c[index]) + " to core.Record"),
    };

    static Collection CollectionArg(JsCall c, int index) => c.Any(index) switch
    {
        Collection x => x,
        null => throw new GoPanicException(NilPanic),
        _ => throw SecurityBinds.Param(index, "could not convert " + SecurityBinds.GoString(c.Vm, c[index]) + " to core.Collection"),
    };

    // SQLite's and the view parser's errors with PocketBase's texts
    static T Sql<T>(Func<T> run)
    {
        try
        {
            return run();
        }
        catch (SqliteException e)
        {
            throw new GoError(Views.SqliteMessage(e));
        }
    }

    // ---- MFAs, OTPs, sign-in origins, external auths --

    static void AuthSupport(JsClass<SmrutiApp> cls)
    {
        Kind(cls, "MFA", "MFAs", "_mfas", r => new Mfa(r));
        Kind(cls, "OTP", "OTPs", "_otps", r => new Otp(r));
        Kind(cls, "AuthOrigin", "AuthOrigins", "_authOrigins", r => new AuthOrigin(r));
        cls
            .Method("findAuthOriginByRecordAndFingerprint", 2, (c, app) =>
            {
                var owner = RecordArg(c, 0);
                return c.Return(new AuthOrigin(One(DbxBinds.RecordQuery(app, "_authOrigins").AndWhere(
                    Hash(("collectionRef", owner.Collection.Id), ("recordRef", owner.Id), ("fingerprint", c.String(1)))))));
            })
            .Method("findAllExternalAuthsByRecord", 1, (c, app) => c.Return(ByRecord(app, "_externalAuths", RecordArg(c, 0)).ConvertAll(r => new ModelBinds.ExternalAuth(r))))
            .Method("findAllExternalAuthsByCollection", 1, (c, app) => c.Return(ByCollection(app, "_externalAuths", CollectionArg(c, 0)).ConvertAll(r => new ModelBinds.ExternalAuth(r))))
            .Method("findFirstExternalAuthByExpr", 1, (c, app) =>
                c.Return(new ModelBinds.ExternalAuth(One(DbxBinds.RecordQuery(app, "_externalAuths")
                    .AndWhere(new DbxNotExp(Hash(("providerId", "")))).AndWhere(DbxBinds.Expr(c, 0)).OrderBy(["created DESC"])))))
            .Action("deleteAllExternalAuthsByRecord", 1, (c, app) => DeleteAll(app, ByRecord(app, "_externalAuths", RecordArg(c, 0))))
            .Action("deleteExpiredMFAs", 0, (_, app) => CoreBinds.Wait(AuthRecords.DeleteExpiredMfasAsync(app.State)))
            .Action("deleteExpiredOTPs", 0, (_, app) => CoreBinds.Wait(AuthRecords.DeleteExpiredOtpsAsync(app.State)));
    }

    // findAll<Kind>sByRecord, findAll<Kind>sByCollection, find<Kind>ById, deleteAll<Kind>sByRecord
    static void Kind(JsClass<SmrutiApp> cls, string one, string many, string table, Func<Rec, RecordProxy> wrap) => cls
        .Method("findAll" + many + "ByRecord", 1, (c, app) => c.Return(ByRecord(app, table, RecordArg(c, 0)).ConvertAll(r => wrap(r))))
        .Method("findAll" + many + "ByCollection", 1, (c, app) => c.Return(ByCollection(app, table, CollectionArg(c, 0)).ConvertAll(r => wrap(r))))
        .Method("find" + one + "ById", 1, (c, app) => c.Return(wrap(One(DbxBinds.RecordQuery(app, table).AndWhere(Hash(("id", c.String(0))))))))
        .Action("deleteAll" + many + "ByRecord", 1, (c, app) => DeleteAll(app, ByRecord(app, table, RecordArg(c, 0))));

    static List<Rec> ByRecord(SmrutiApp app, string table, Rec owner) => All(DbxBinds.RecordQuery(app, table)
        .AndWhere(Hash(("collectionRef", owner.Collection.Id), ("recordRef", owner.Id))).OrderBy(["created DESC"]));

    static List<Rec> ByCollection(SmrutiApp app, string table, Collection owner) => All(DbxBinds.RecordQuery(app, table)
        .AndWhere(Hash(("collectionRef", owner.Id))).OrderBy(["created DESC"]));

    // every record is tried; the errors are joined (errors.Join)
    static void DeleteAll(SmrutiApp app, List<Rec> records)
    {
        var errors = new List<string>();
        foreach (var record in records)
        {
            try
            {
                CoreBinds.Wait(app.DeleteAsync(record));
            }
            catch (Exception e) when (e is not GoPanicException)
            {
                errors.Add(ErrorText(e));
            }
        }
        if (errors.Count > 0) throw new GoError(string.Join('\n', errors));
    }

    // ---- logs and the auxiliary database --

    static DbxSelect LogQuery(SmrutiApp app) => DbxBinds.ModelQuery(app, LogEntry.LogsTable, aux: true);

    static void Logs(JsClass<SmrutiApp> cls) => cls
        .Method("findLogById", 1, (c, app) =>
        {
            var row = new DbxNullStringMap();
            LogQuery(app).AndWhere(LogEntry.ById(c.String(0))).Limit(1).One(row);
            return c.Return(LogEntry.From(row));
        })
        .Method("countLogs", 1, (c, app) => JSValue.Number(Count(c, LogQuery(app), 0)))
        .Method("logsStats", 1, (c, app) =>
        {
            var q = LogQuery(app).Select(["count(id) as total", "strftime('%Y-%m-%d %H:00:00', created) as date"]).GroupBy(["date"]);
            if (DbxBinds.Expr(c, 0) is { } e) q.AndWhere(e);
            return c.Return(Rows(q.All).ConvertAll(r => new LogsStatsItem(GoDate.ParseDateTime(r["date"]), GoCast.ToInt64(r["total"]))));
        })
        .Action("deleteOldLogs", 1, (c, app) =>
        {
            var before = TimeBinds.TimeArg(c.Vm, c.Args, 0).Instant;
            DbxBinds.Builder(app, DbxRoute.Nonconcurrent, aux: true)
                .Delete(LogEntry.LogsTable, new DbxExp("[[created]] <= {:date}", new Dictionary<string, object?> { ["date"] = GoDate.Format(before) })).Execute();
        })
        .Action("auxSave", 1, (c, app) => CoreBinds.Wait(app.SaveModelAsync(ModelBinds.ModelArg(c.Any(0)), withValidations: true, aux: true)))
        .Action("auxSaveNoValidate", 1, (c, app) => CoreBinds.Wait(app.SaveModelAsync(ModelBinds.ModelArg(c.Any(0)), withValidations: false, aux: true)))
        .Action("auxDelete", 1, (c, app) => CoreBinds.Wait(app.DeleteModelAsync(ModelBinds.ModelArg(c.Any(0)), aux: true)))
        .Action("auxRunInTransaction", 1, (c, app) => ModelBinds.RunInTransaction(c, app, "auxRunInTransaction", app.AuxRunInTransactionAsync));

    static List<DbxNullStringMap> Rows(Action<object?> all)
    {
        var rows = new GoSlice(DbxType.NullStringMap);
        all(rows);
        return rows.Items.ConvertAll(r => (DbxNullStringMap)r!);
    }

    // ---- tables and views --

    static Dictionary<string, object?> P(string key, object? value) => new(StringComparer.Ordinal) { [key] = value };

    static void Tables(JsClass<SmrutiApp> cls) => cls
        .Method("tableColumns", 1, (c, app) =>
        {
            var names = new GoSlice(DbxType.String);
            DbxBinds.Builder(app, DbxRoute.Concurrent, aux: false).NewQuery("SELECT name FROM PRAGMA_TABLE_INFO({:tableName})").Bind(P("tableName", c.String(0))).Column(names);
            return c.Return(names.Items);
        })
        .Method("tableInfo", 1, (c, app) =>
        {
            var name = c.String(0);
            var rows = Rows(DbxBinds.Builder(app, DbxRoute.Concurrent, aux: false).NewQuery("SELECT * FROM PRAGMA_TABLE_INFO({:tableName})").Bind(P("tableName", name)).All);
            if (rows.Count == 0) throw new GoError("empty table info probably due to invalid or missing table " + name);
            return c.Return(rows.ConvertAll(r => new TableInfoRow(GoCast.ToInt64(r["pk"]), GoCast.ToInt64(r["cid"]), r["name"] ?? "", r["type"] ?? "", r["notnull"] == "1", r["dflt_value"])));
        })
        .Method("tableIndexes", 1, (c, app) => c.Return(Rows(DbxBinds.Builder(app, DbxRoute.Concurrent, aux: false).Select(["name", "sql"]).From(["sqlite_master"])
            .AndWhere(new DbxExp("sql is not null", null)).AndWhere(Hash(("type", "index"), ("tbl_name", c.String(0)))).All)
            .ToDictionary(r => r["name"] ?? "", r => (object?)r["sql"], StringComparer.Ordinal)))
        .Action("deleteTable", 1, (c, app) => DbxBinds.Builder(app, DbxRoute.Nonconcurrent, aux: false).NewQuery("DROP TABLE IF EXISTS {{" + c.String(0) + "}}").Execute())
        .Method("hasTable", 1, (c, app) => JSValue.Bool(HasTable(app, c.String(0), aux: false)))
        .Method("auxHasTable", 1, (c, app) => JSValue.Bool(HasTable(app, c.String(0), aux: true)))
        .Action("vacuum", 0, (_, app) => DbxBinds.Builder(app, DbxRoute.Nonconcurrent, aux: false).NewQuery("VACUUM").Execute())
        .Action("auxVacuum", 0, (_, app) => DbxBinds.Builder(app, DbxRoute.Nonconcurrent, aux: true).NewQuery("VACUUM").Execute())
        .Method("createViewFields", 1, (c, app) =>
        {
            var (fields, error) = CoreBinds.WaitFor(app.State.Collections.CreateViewFieldsAsync(c.String(0)));
            return error is null ? c.Return(fields) : throw new GoError(error);
        })
        .Method("dryRunView", 2, (c, app) =>
        {
            var (query, size) = (c.String(0), c.Int(1));
            var (fields, sample) = Sql(() => CoreBinds.WaitFor(app.State.Data.WriteAsync((conn, tx) => Views.DryRunSample(conn, tx, app.State.Collections, query, size))));
            return c.Return(new Dictionary<string, object?> { ["fields"] = fields, ["sample"] = sample });
        })
        .Action("saveView", 2, (c, app) =>
        {
            var (name, query) = (c.String(0), c.String(1));
            Sql(() => CoreBinds.WaitFor(app.State.Data.WriteAsync((conn, tx) =>
            {
                Views.Save(conn, tx, name, query);
                return 0;
            })));
        })
        .Action("deleteView", 1, (c, app) => DbxBinds.Builder(app, DbxRoute.Dual, aux: false).NewQuery("DROP VIEW IF EXISTS {{" + c.String(0) + "}}").Execute());

    static bool HasTable(SmrutiApp app, string name, bool aux)
    {
        try
        {
            return Total(DbxBinds.Builder(app, DbxRoute.Concurrent, aux).Select(["(1)"]).From(["sqlite_schema"])
                .AndWhere(Hash(("type", new List<object?> { "table", "view" })))
                .AndWhere(new DbxExp("LOWER([[name]])=LOWER({:tableName})", P("tableName", name))).Limit(1)) > 0;
        }
        catch (DbxError)
        {
            return false;
        }
    }

    // ---- collections --

    static void Collections(JsClass<SmrutiApp> cls) => cls
        .Method("isCollectionNameUnique", 2, (c, app) =>
        {
            var name = c.String(0);
            if (name.Length == 0) return JSValue.Bool(false);
            var q = DbxBinds.ModelQuery(app, "_collections", aux: false).Select(["count(*)"])
                .AndWhere(new DbxExp("LOWER([[name]])={:name}", P("name", name.ToLowerInvariant()))).Limit(1);
            var exclude = c.Strings(1).Where(id => id.Length > 0).Distinct(StringComparer.Ordinal).ToArray();
            if (exclude.Length > 0) q.AndWhere(new DbxInExp("id", exclude, not: true));
            try
            {
                return JSValue.Bool(Total(q) == 0);
            }
            catch (DbxError)
            {
                return JSValue.Bool(false);
            }
        })
        // Go's map[*core.Collection][]core.Field: goja shows a map whose keys aren't strings or numbers as an object
        // without properties, so a script can't read the references
        .Method("findCollectionReferences", 2, (c, _) => References(c))
        .Method("findCachedCollectionReferences", 2, (c, _) => References(c))
        .Action("reloadCachedCollections", 0, (_, app) => app.State.Collections.Reload())
        .Action("importCollections", 2, (c, app) =>
        {
            var items = c.Any(0) switch
            {
                null => [],
                List<object?> list => list.ConvertAll(x => (IReadOnlyDictionary<string, object?>)(x as Dictionary<string, object?>
                    ?? throw SecurityBinds.Param(0, "could not convert " + GoTypes.NameOf(x, deref: false) + " to map[string]interface {}"))),
                var other => throw SecurityBinds.Param(0, "could not convert " + GoTypes.NameOf(other, deref: false) + " to []map[string]interface {}"),
            };
            Import(app.ImportCollectionsAsync(items, c.Bool(1)));
        })
        .Action("importCollectionsByMarshaledJSON", 2, (c, app) =>
        {
            var json = SecurityBinds.Bytes(c.Vm, c.Args, 0);
            object? items = null;
            if (GoJsonText.Unmarshal(json, map: false, "[]map[string]interface {}", ref items) is { } error) throw new GoError(error);
            Import(app.ImportCollectionsByMarshaledJsonAsync(items is null ? "[]" : Encoding.UTF8.GetString(json), c.Bool(1)));
        })
        .Action("syncRecordTableSchema", 2, (c, app) =>
        {
            var collection = ModelBinds.Prepared(CollectionArg(c, 0));
            var old = c.Any(1) as Collection;
            Sql(() =>
            {
                CoreBinds.Wait(app.State.Collections.SyncRecordTableAsync(collection, old));
                return 0;
            });
        });

    static JSValue References(JsCall c)
    {
        CollectionArg(c, 0);
        return c.Vm.NewObject();
    }

    static void Import(Task import)
    {
        try
        {
            CoreBinds.Wait(import);
        }
        catch (Exception e) when (e is not (GoPanicException or JsException))
        {
            throw new GoError(SmrutiApp.ImportErrorText(e));
        }
    }

    // PocketBase.Execute() called by a script: it runs the program's command line again
    static void Execute(SmrutiApp app)
    {
        if (CoreBinds.WaitFor(app.ExecuteAsync()) is { } error) throw error is GoPanicException or GoError ? error : new GoError(error.Message);
    }

    // ---- the app itself --

    static void App(JsClass<SmrutiApp> cls) => cls
        .Value("rootCmd", app => app.RootCmd)
        .Method("isTransactional", 0, (_, app) => JSValue.Bool(app.IsTransactional))
        .Method("txInfo", 0, (c, app) => app.IsTransactional ? c.Return(new TxInfo(app)) : JSValue.Null)
        .Method("encryptionEnv", 0, (c, app) => c.Vm.NewString(app.EncryptionEnv))
        .Method("context", 0, (c, app) => c.Return(app.Context()))
        .Method("withContext", 1, (c, app) => c.Return(app.WithContext(ContextOf(c.Any(0)) ?? GoContext.Background)))
        .Method("unsafeWithoutHooks", 0, (c, app) => c.Return(app.UnsafeWithoutHooks()))
        .Method("cron", 0, (c, app) => c.Return(app.Cron()))
        .Method("subscriptionsBroker", 0, (c, app) => c.Return(app.State.Realtime))
        .Action("reloadSettings", 0, (_, app) => CoreBinds.Wait(app.ReloadSettingsAsync()))
        .Action("runSystemMigrations", 0, (_, app) => CoreBinds.Wait(app.RunSystemMigrationsAsync()))
        .Action("runAppMigrations", 0, (_, app) => CoreBinds.Wait(app.RunAppMigrationsAsync()))
        .Action("runAllMigrations", 0, (_, app) => CoreBinds.Wait(app.RunAllMigrationsAsync()))
        .Action("execute", 0, (_, app) => Execute(app))
        .Action("start", 0, (_, app) => Execute(app)) // Start adds the superuser and serve commands first, which are there already
        .Action("restart", 0, (_, app) => CoreBinds.Wait(app.RestartAsync()))
        .Action("bootstrap", 0, (_, app) => CoreBinds.Wait(app.BootstrapAsync()))
        .Action("clearBootstrap", 0, (_, app) => CoreBinds.Wait(app.ClearBootstrapAsync()))
        .Action("resetBootstrapState", 0, (_, app) => CoreBinds.Wait(app.ClearBootstrapAsync()))
        .Action("createBackup", 1, (c, app) => CoreBinds.Wait(app.State.Backups.CreateAsync(c.String(0))))
        .Action("restoreBackup", 1, (c, app) =>
        {
            try
            {
                CoreBinds.Wait(app.State.Backups.RestoreAsync(c.String(0)));
            }
            catch (ApiException e)
            {
                throw new GoError(e.Details ?? e.Message);
            }
        });

    // ---- registration and the constructors ----------------------------------------------------------------------------

    /// <summary>Makes sure the classes above are registered.</summary>
    public static void Init()
    {
        GC.KeepAlive(RequestInfoView.Class);
        GC.KeepAlive(MfaClass);
        GC.KeepAlive(OtpClass);
        GC.KeepAlive(AuthOriginClass);
        GC.KeepAlive(TableInfoClass);
        GC.KeepAlive(LogsStatsClass);
        GC.KeepAlive(LogClass);
        GC.KeepAlive(TimeoutContextClass);
        ContextClass.Variant = x => ((GoContext)x).HasValue ? ValueContextClass : null;
        GC.KeepAlive(TxInfoClass);
        GC.KeepAlive(CronClass);
        GC.KeepAlive(CronJobClass);
        GC.KeepAlive(BrokerClass);
        GC.KeepAlive(ClientClass);
    }

    /// <summary><c>RequestInfo</c>, <c>Context</c>, <c>TimeoutContext</c>, <c>Timezone</c> and <c>SubscriptionMessage</c>, in every VM.</summary>
    public static void Bind(JsRuntime rt)
    {
        RequestInfoView.Bind(rt);

        // new Context(parent, key, value): context.WithValue, or the parent itself without a key
        CoreBinds.Constructor(rt, "Context", 3, ValueContextClass, (vm, args) =>
        {
            var parent = ContextOf(JsConvert.Export(vm, JsVm.Arg(args, 0))) ?? GoContext.Background;
            return JsConvert.Export(vm, JsVm.Arg(args, 1)) is { } key ? parent.WithValue(key, JsConvert.Export(vm, JsVm.Arg(args, 2))) : parent;
        });

        // new TimeoutContext(seconds, parent): context.WithTimeout
        CoreBinds.Constructor(rt, "TimeoutContext", 2, TimeoutContextClass, (vm, args) =>
        {
            if (DbxBinds.Norm(JsConvert.Export(vm, JsVm.Arg(args, 0))) is not long seconds)
                throw new GoPanicException("ContextWithTimeout first argument must be a valid duration number in seconds");
            return new TimeoutContext((ContextOf(JsConvert.Export(vm, JsVm.Arg(args, 1))) ?? GoContext.Background).WithTimeout(seconds));
        });

        // new Timezone(name): time.LoadLocation, UTC when the name is unknown
        CoreBinds.Constructor(rt, "Timezone", 1, TimeBinds.LocationClass, (vm, args) =>
            GoLocation.Load(JsConvert.Export(vm, JsVm.Arg(args, 0)) as string ?? "") ?? GoLocation.Utc);

        CoreBinds.Constructor(rt, "SubscriptionMessage", 1, EventBinds.MessageClass, (vm, args) => GoParts.Fill(vm, new RealtimeMessage("", []), JsVm.Arg(args, 0)));
    }
}

/// <summary>
/// The functions a script gave to its transaction's <c>txInfo().onComplete</c>: they run on the VM's thread, through the
/// callback pump of the innermost transaction call the VM waits in, once their transaction ends.
/// </summary>
internal sealed class JsTxCalls(JsVm vm) : IDisposable
{
    readonly List<JSValue> _functions = [];
    readonly Stack<JsCallbackPump> _pumps = [];

    public void Enter(JsCallbackPump pump) => _pumps.Push(pump);

    public void Leave() => _pumps.Pop();

    public void Add(SmrutiApp app, JSValue function)
    {
        var fn = vm.Dup(function);
        _functions.Add(fn);
        app.OnTxComplete(error => _pumps.Peek().Invoke(() =>
        {
            var arg = vm.ToJs(AppBinds.ErrorValue(error));
            try
            {
                AppBinds.CallForError(vm, fn, arg);
            }
            finally
            {
                vm.Free(arg);
            }
        }));
    }

    public void Dispose()
    {
        foreach (var fn in _functions) vm.Free(fn);
        _functions.Clear();
    }
}
