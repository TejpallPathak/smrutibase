using System.Text.Json;
using SmrutiBase.Jsvm.QuickJs;
using SmrutiBase.Jsvm.Runtime;

namespace SmrutiBase.Jsvm.Binds;

/// <summary>
/// PocketBase's <c>core.RequestInfo</c> as a script holds it (B9 phase 2 step 4, part 10): <c>e.requestInfo()</c>, an
/// enrich event's <c>requestInfo</c>, and <c>new RequestInfo({...})</c>. Its maps are live, as goja's wrapped Go maps
/// are: a script can change them, and <see cref="ToInfo"/> gives the rules what they then hold
/// (<c>$app.canAccessRecord</c>). A request has one view, so a second <c>e.requestInfo()</c> shows the changes. The
/// server's own rule checks keep the request as it was sent.
/// </summary>
internal sealed class RequestInfoView : IGoJsonMarshaler
{
    Dictionary<string, string>? _query, _headers;
    Dictionary<string, object?>? _body;
    bool _bodyRead;
    RequestInfo? _source;

    public RequestInfoView() { }

    public RequestInfoView(RequestInfo source)
    {
        _source = source;
        Auth = source.Auth?.Record;
        Method = source.Method;
        Context = source.Context;
    }

    public Rec? Auth { get; set; }
    public string Method { get; set; } = "";
    public string Context { get; set; } = "default";

    public Dictionary<string, string> Query
    {
        get => _query ??= Copy(_source?.Query);
        set => _query = value;
    }

    public Dictionary<string, string> Headers
    {
        get => _headers ??= Copy(_source?.Headers);
        set => _headers = value;
    }

    /// <summary>The body's values; null for a <c>new RequestInfo()</c> without one, an empty map for a request without one.</summary>
    public Dictionary<string, object?>? Body
    {
        get
        {
            if (_bodyRead) return _body;
            _bodyRead = true;
            return _body = _source is null ? null
                : _source.Body?.ToDictionary(p => p.Key, p => GoCast.Plain(p.Value), StringComparer.Ordinal) ?? new(StringComparer.Ordinal);
        }
        set
        {
            _bodyRead = true;
            _body = value;
        }
    }

    public bool HasSuperuserAuth => Auth?.IsSuperuser() == true;

    public string? MarshalGoJson() => "{\"query\":" + GoJsonWriter.TryMarshal(Query) + ",\"headers\":" + GoJsonWriter.TryMarshal(Headers)
        + ",\"body\":" + (GoJsonWriter.TryMarshal(Body) ?? "null") + ",\"auth\":" + GoJsonWriter.TryMarshal(Auth)
        + ",\"method\":" + GoJsonWriter.TryMarshal(Method) + ",\"context\":" + GoJsonWriter.TryMarshal(Context) + "}";

    static Dictionary<string, string> Copy(IReadOnlyDictionary<string, string>? map) =>
        map is null ? new(StringComparer.Ordinal) : new(map, StringComparer.Ordinal);

    /// <summary>PocketBase's Clone: the maps are copied one level deep, the auth record as PocketBase clones it (Fresh).</summary>
    public RequestInfoView Clone() => new()
    {
        Auth = Auth?.Fresh(), Method = Method, Context = Context, Query = Copy(Query), Headers = Copy(Headers),
        Body = Body is { } body ? new(body, StringComparer.Ordinal) : null,
    };

    /// <summary>What the rules read: the request's own info when the script changed nothing in it.</summary>
    public RequestInfo ToInfo()
    {
        var auth = Auth is null ? null : ReferenceEquals(_source?.Auth?.Record, Auth) ? _source!.Auth : new AuthInfo(Auth.Collection, Auth);
        IReadOnlyDictionary<string, JsonElement>? body = _source?.Body;
        if (_bodyRead)
        {
            body = null;
            if (_body is not null)
            {
                var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                foreach (var (key, value) in _body)
                    if (UtilBinds.GoValueJson(value, out _) is { } json) values[key] = json;
                body = values;
            }
        }
        return new RequestInfo
        {
            Auth = auth, Body = body, Method = Method, Context = Context,
            Query = _query ?? _source?.Query ?? new Dictionary<string, string>(),
            Headers = _headers ?? _source?.Headers ?? new Dictionary<string, string>(),
        };
    }

    // ---- the binding -------------------------------------------------------------------------------------------------

    internal static readonly JsClass<RequestInfoView> Class = new JsClass<RequestInfoView>("RequestInfo")
        .Property("query", (vm, i) => View(vm, i.Query), (vm, i, v) => Check(vm, GoParts.TextMap(vm, v, map => i.Query = map ?? new(StringComparer.Ordinal))))
        .Property("headers", (vm, i) => View(vm, i.Headers), (vm, i, v) => Check(vm, GoParts.TextMap(vm, v, map => i.Headers = map ?? new(StringComparer.Ordinal))))
        .Property("body", (vm, i) => View(vm, i.Body), (vm, i, v) => Check(vm, AnyMap(vm, v, map => i.Body = map)))
        .Property("auth", (vm, i) => vm.ToJs(i.Auth), (vm, i, v) => i.Auth = RecordOf(JsConvert.Export(vm, v)))
        .Text("method", i => i.Method, (i, v) => i.Method = v)
        .Text("context", i => i.Context, (i, v) => i.Context = v)
        .Method("hasSuperuserAuth", 0, (c, i) => JSValue.Bool(i.HasSuperuserAuth))
        .Method("clone", 0, (c, i) => c.Return(i.Clone()))
        // goja stringifies the Go struct: its fields in order
        .Method("toJSON", 1, (c, i) =>
        {
            var vm = c.Vm;
            var o = vm.NewObject();
            try
            {
                vm.Set(o, "query", View(vm, i.Query));
                vm.Set(o, "headers", View(vm, i.Headers));
                vm.Set(o, "body", View(vm, i.Body));
                vm.Set(o, "auth", vm.ToJs(i.Auth));
                vm.Set(o, "method", vm.NewString(i.Method));
                vm.Set(o, "context", vm.NewString(i.Context));
                return o;
            }
            catch
            {
                vm.Free(o);
                throw;
            }
        });

    static JSValue View(JsVm vm, System.Collections.IDictionary? map) => map is null ? JSValue.Null : MailBinds.NewMapView(JsRuntime.Of(vm), map);

    /// <summary><c>new RequestInfo(data)</c>: the context "default", then goja's struct constructor (each field by its name).</summary>
    public static void Bind(JsRuntime rt) => CoreBinds.Constructor(rt, "RequestInfo", 1, Class,
        (vm, args) => GoParts.Fill(vm, new RequestInfoView(), JsVm.Arg(args, 0), "auth"));

    static readonly (string Js, string Go, string Type)[] Fields =
    [
        ("query", "Query", "map[string]string"), ("headers", "Headers", "map[string]string"), ("body", "Body", "map[string]interface {}"),
        ("auth", "Auth", "*core.Record"), ("method", "Method", "string"), ("context", "Context", "string"),
    ];

    /// <summary>A *core.RequestInfo argument: one of these, or an object with its fields; null is Go's nil (a panic once it is read).</summary>
    internal static RequestInfo Argument(JsCall c, int index)
    {
        var (vm, v) = (c.Vm, c[index]);
        if (v.IsNullish) throw new GoPanicException(GoStructs.NilPanic);
        if (vm.GetHost(v) is RequestInfoView view) return view.ToInfo();
        if (!v.IsObject) throw SecurityBinds.Param(index, "could not convert " + SecurityBinds.GoString(vm, v) + " to core.RequestInfo");
        var made = new RequestInfoView { Context = "" };
        return GoParts.Into(vm, v, Fields, made) is { } error ? throw SecurityBinds.Param(index, error) : made.ToInfo();
    }

    /// <summary>The request's view, one per request, with the auth and context the request has now (as PocketBase refreshes its cached info).</summary>
    public static RequestInfoView Of(RequestEvent e)
    {
        var info = CoreBinds.WaitFor(e.RequestInfoAsync());
        var features = e.HttpContext.Features;
        if (features.Get<RequestInfoView>() is not { } view)
        {
            view = new RequestInfoView(info);
            features.Set(view);
            return view;
        }
        view._source = info;
        view.Auth = info.Auth?.Record;
        view.Context = info.Context;
        return view;
    }

    static Rec? RecordOf(object? v) => (v is IJsProxy p ? p.Target : v) switch
    {
        null => null,
        Rec r => r,
        var other => throw new JsErrorException(JsErrorKind.TypeError, "could not convert " + GoTypes.NameOf(other, deref: false) + " to *core.Record"),
    };

    internal static void Check(JsVm vm, string? error)
    {
        if (error is not null) FilesystemBinds.Fail(vm, error);
    }

    // a map[string]any: such a map itself, or a new one with the object's entries
    internal static string? AnyMap(JsVm vm, JSValue v, Action<Dictionary<string, object?>?> set)
    {
        if (v.IsNullish) set(null);
        else if (!v.IsObject) return "could not convert " + SecurityBinds.GoString(vm, v) + " to map[string]interface {}";
        else if (vm.ProxyGoValue(v) is Dictionary<string, object?> same) set(same);
        else
        {
            var map = new Dictionary<string, object?>(StringComparer.Ordinal);
            set(map);
            vm.ForEachEntry(v, (key, item) => map[SecurityBinds.GoString(vm, key)] = JsConvert.Export(vm, item));
        }
        return null;
    }
}
