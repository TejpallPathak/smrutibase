using System.Text;
using SmrutiBase.GoHttp;
using SmrutiBase.Jsvm.QuickJs;
using SmrutiBase.Jsvm.Runtime;

namespace SmrutiBase.Jsvm.Binds;

/// <summary>
/// PocketBase's BindHTTP for JavaScript (B9 phase 2 step 4): the <c>FormData</c> constructor and <c>$http.send</c>, in
/// every VM, on a port of Go's HTTP client (<c>SmrutiBase.GoHttp</c>). The values are shown as goja shows the Go values:
/// a FormData is a Go map type with methods, so its object has only the methods as own properties (its entries can't be
/// read or added as properties); the send result is a *sendResult struct and each cookie an *http.Cookie, Go struct
/// objects whose fields are own accessors and which refuse other properties. A failed request throws the Go error
/// (a GoError whose <c>value</c> shows the error's exported fields, as goja shows a *url.Error).
/// </summary>
internal static class HttpClientBinds
{
    const string FormDataFunction = "ganigeorgiev.com/pocketbase/pocketbase/plugins/jsvm.BindHTTP.func1";
    const string SendFunction = "ganigeorgiev.com/pocketbase/pocketbase/plugins/jsvm.BindHTTP.func2";

    // ---- the classes ----------------------------------------------------------------------------------------------

    /// <summary>PocketBase's FormData (a map[string][]any), its keys kept in the order they were added.</summary>
    internal sealed class FormData
    {
        public readonly OrderedDictionary<string, List<object?>> Entries = new(StringComparer.Ordinal);
    }

    /// <summary>PocketBase's sendResult.</summary>
    internal sealed class SendResult
    {
        public object? Json;
        public List<KeyValuePair<string, List<string>>> Headers = [];
        public OrderedDictionary<string, GoCookie> Cookies = new(StringComparer.Ordinal);
        public string Raw = "";
        public byte[] Body = [];
        public long StatusCode;
    }

    internal static readonly JsClass<FormData> FormDataClass = GoStruct(new JsClass<FormData>("FormData"), DecorateFormData);

    internal static readonly JsClass<SendResult> ResultClass = GoStruct(new JsClass<SendResult>("sendResult"), DecorateResult);

    internal static readonly JsClass<GoCookie> CookieClass = GoStruct(new JsClass<GoCookie>("Cookie"), DecorateCookie).Stringer(c => GoStr.ToText(c.ToString()));

    /// <summary>An http.SameSite, a Go int with a name of its own.</summary>
    sealed record SameSiteValue(long Value) : IGoNamedNumber
    {
        long IGoNamedNumber.Number => Value;
        string? IGoNamedNumber.Text => null;
        string IGoNamedNumber.GoType => "http.SameSite";
    }

    static readonly JsClass<SameSiteValue> SameSiteClass = GoStructs.Number<SameSiteValue>(new("http.SameSite", [], []), s => s.Value, null);

    // The Go errors of the client: the error value's exported fields as goja shows them (JSON.stringify(err.value)).
    internal static readonly JsClass<GoNetError> ErrorClass = new JsClass<GoNetError>("netError")
        .Method("error", 0, (c, e) => c.Vm.NewString(e.Message))
        .Stringer(e => e.Message)
        .Json(e => e.ShapeJson);

    static JsClass<T> GoStruct<T>(JsClass<T> c, Action<JsRuntime, JSValue, object> decorate)
    {
        c.GoStruct = true;
        c.Decorate = decorate;
        return c;
    }

    /// <summary>Makes sure the classes above are registered.</summary>
    public static void Init()
    {
        GC.KeepAlive(FormDataClass);
        GC.KeepAlive(ResultClass);
        GC.KeepAlive(CookieClass);
        GC.KeepAlive(SameSiteClass);
        GC.KeepAlive(ErrorClass);
    }

    // sendResult's and http.Cookie's fields (the JavaScript names), in the structs' order.
    static readonly string[] ResultFields = ["json", "headers", "cookies", "raw", "body", "statusCode"];

    static readonly string[] CookieFields =
    [
        "name", "value", "quoted", "path", "domain", "expires", "rawExpires", "maxAge", "secure", "httpOnly", "sameSite",
        "partitioned", "raw", "unparsed",
    ];

    // ---- the globals -------------------------------------------------------------------------------------------------

    /// <summary>PocketBase's BindHTTP: <c>FormData</c> and <c>$http</c>.</summary>
    public static void Bind(JsRuntime rt)
    {
        var vm = rt.Vm;
        // goja's ConstructorCall: a new FormData whatever the arguments, with the prototype of new.target (subclasses).
        CoreBinds.Constructor(rt, "FormData", 0, FormDataClass, (_, _) => new FormData(), FormDataFunction);

        var http = vm.NewObject();
        try
        {
            vm.Define(http, "send", vm.NewFunction(SendFunction, 1, (v, _, args) => v.ToJs(Send(v, JsVm.Arg(args, 0)))));
        }
        catch
        {
            vm.Free(http);
            throw;
        }
        rt.SetGlobal("$http", http);
    }

    // ---- FormData ------------------------------------------------------------------------------------------------------

    // FormData's methods as own enumerable properties (goja's objectGoReflect of a map type with methods), each bound to
    // its map as goja's method values are.
    static void DecorateFormData(JsRuntime rt, JSValue obj, object value)
    {
        var vm = rt.Vm;
        var fd = (FormData)value;
        Method(vm, obj, "append", 2, (v, args) =>
        {
            var key = JsConvert.String(v, JsVm.Arg(args, 0));
            var item = JsConvert.Export(v, JsVm.Arg(args, 1));
            if (fd.Entries.TryGetValue(key, out var list)) list.Add(item);
            else fd.Entries[key] = [item];
            return JSValue.Undefined;
        });
        Method(vm, obj, "delete", 1, (v, args) =>
        {
            fd.Entries.Remove(JsConvert.String(v, JsVm.Arg(args, 0)));
            return JSValue.Undefined;
        });
        Method(vm, obj, "entries", 0, (v, _) =>
        {
            var r = new List<object?>();
            foreach (var (k, list) in fd.Entries)
                foreach (var item in list) r.Add(new List<object?> { k, item });
            return v.ToJs(r);
        });
        Method(vm, obj, "get", 1, (v, args) =>
            fd.Entries.TryGetValue(JsConvert.String(v, JsVm.Arg(args, 0)), out var list) && list.Count > 0 ? v.ToJs(list[0]) : JSValue.Null);
        Method(vm, obj, "getAll", 1, (v, args) =>
            v.ToJs(fd.Entries.TryGetValue(JsConvert.String(v, JsVm.Arg(args, 0)), out var list) ? list : new List<object?>()));
        Method(vm, obj, "has", 1, (v, args) =>
            JSValue.Bool(fd.Entries.TryGetValue(JsConvert.String(v, JsVm.Arg(args, 0)), out var list) && list.Count > 0));
        Method(vm, obj, "keys", 0, (v, _) => v.ToJs(new List<object?>(fd.Entries.Keys)));
        Method(vm, obj, "set", 2, (v, args) =>
        {
            fd.Entries[JsConvert.String(v, JsVm.Arg(args, 0))] = [JsConvert.Export(v, JsVm.Arg(args, 1))];
            return JSValue.Undefined;
        });
        Method(vm, obj, "values", 0, (v, _) =>
        {
            var r = new List<object?>();
            foreach (var list in fd.Entries.Values) r.AddRange(list);
            return v.ToJs(r);
        });
    }

    delegate JSValue Body(JsVm vm, ReadOnlySpan<JSValue> args);

    static void Method(JsVm vm, JSValue obj, string name, int length, Body body) =>
        vm.Define(obj, name, vm.NewFunction(name, length, (v, _, args) => body(v, args)));

    // FormData.toMultipart: mime/multipart's Writer with a form field per value (cast.ToString of it). Go's map order is
    // random; the entries are written in the order they were added.
    static (byte[] Body, string ContentType) Multipart(FormData fd)
    {
        Span<byte> random = stackalloc byte[30];
        Crypto.Fill(random);
        var boundary = Convert.ToHexStringLower(random);
        var ms = new MemoryStream();
        var first = true;
        foreach (var (key, values) in fd.Entries)
            foreach (var value in values)
            {
                Write(ms, (first ? "--" : "\r\n--") + boundary + "\r\n");
                first = false;
                if (value is FileUpload file)
                {
                    // CreateFormFile with the original name, then the reader's bytes (a nil reader is Go's nil panic)
                    Write(ms, "Content-Disposition: form-data; name=\"" + EscapeQuotes(key) + "\"; filename=\"" + EscapeQuotes(file.OriginalName) +
                        "\"\r\nContent-Type: application/octet-stream\r\n\r\n");
                    if (file.Reader is null) throw new GoPanicException("runtime error: invalid memory address or nil pointer dereference");
                    using var content = file.Reader.Open();
                    content.CopyTo(ms);
                    continue;
                }
                Write(ms, "Content-Disposition: form-data; name=\"" + EscapeQuotes(key) + "\"\r\n\r\n");
                Write(ms, GoCast.ToString(value));
            }
        Write(ms, "\r\n--" + boundary + "--\r\n");
        return (ms.ToArray(), "multipart/form-data; boundary=" + boundary);
    }

    static void Write(MemoryStream ms, string text) => ms.Write(Encoding.UTF8.GetBytes(text));

    // mime/multipart's escapeQuotes (Go 1.27): backslashes and quotes escaped, CR and LF percent-encoded.
    static string EscapeQuotes(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var c in s)
            sb.Append(c switch
            {
                '\\' => "\\\\",
                '"' => "\\\"",
                '\r' => "%0D",
                '\n' => "%0A",
                _ => c.ToString(),
            });
        return sb.ToString();
    }

    // ---- $http.send ------------------------------------------------------------------------------------------------------

    // The send function: params as goja converts an argument for a map[string]any parameter (nullish is nil, any object
    // its own enumerable keys with their exported values, anything else an error), then PocketBase's send.
    static SendResult Send(JsVm vm, JSValue arg)
    {
        var p = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (arg.IsObject)
        {
            foreach (var key in vm.Keys(arg))
            {
                var value = vm.Get(arg, key);
                try
                {
                    p[key] = JsConvert.Export(vm, value);
                }
                finally
                {
                    vm.Free(value);
                }
            }
        }
        else if (!arg.IsNullish)
            throw new JsErrorException(JsErrorKind.TypeError,
                "could not convert function call parameter 0: could not convert " + SecurityBinds.GoString(vm, arg) + " to map[string]interface {}");

        var data = p.TryGetValue("data", out var d) ? ToStringMap(d) : null;
        p.TryGetValue("body", out var body);
        var headers = p.TryGetValue("headers", out var h) ? ToStringMapString(h) : [];
        var method = p.TryGetValue("method", out var m) ? GoCast.ToString(m) : "GET";
        var url = p.TryGetValue("url", out var u) ? GoCast.ToString(u) : "";
        var timeout = p.TryGetValue("timeout", out var t) ? GoCast.ToInt64(t) : 0;
        if (timeout <= 0) timeout = 120;

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(Math.Min(timeout, int.MaxValue / 1000)));

        byte[] payload;
        var contentType = "";
        if (data is { Count: > 0 })
        {
            // json.Marshal of the legacy data: Go's json v2 encoder, as e.json uses it.
            var json = GoJsonWriter.TryMarshal(data, CoreBinds.GoFuncType, null, out var error);
            if (json is null) throw new GoNetError(GoStr.FromText(error ?? ""));
            payload = Encoding.UTF8.GetBytes(json);
        }
        else if (body is FormData fd) (payload, contentType) = Multipart(fd);
        else payload = Encoding.UTF8.GetBytes(GoCast.ToString(body));

        var req = GoHttpClient.NewRequest(GoStr.FromText(method.ToUpperInvariant()), GoStr.FromText(url), payload);
        foreach (var (k, v) in headers) req.Header.Add(GoStr.FromText(k), GoStr.FromText(v));
        if (contentType.Length > 0) req.Header.Set("content-type", contentType);

        var res = CoreBinds.WaitFor(GoHttpClient.DoAsync(req, cts.Token));
        var raw = CoreBinds.WaitFor(res.ReadBodyAsync(cts.Token));

        var result = new SendResult
        {
            StatusCode = res.StatusCode,
            Raw = GoStr.ToText(GoStr.FromBytes(raw)),
            Body = raw,
        };
        foreach (var (k, vv) in res.Header.Entries)
            result.Headers.Add(new(GoStr.ToText(k), vv.ConvertAll(GoStr.ToText)));
        foreach (var c in res.Cookies())
        {
            var name = GoStr.ToText(c.Name);
            result.Cookies.Remove(name);
            result.Cookies[name] = c;
        }
        if (raw.Length > 0)
        {
            // try as a map, then as a slice (json v2 into the any field holding them)
            object? target = new Dictionary<string, object?>(StringComparer.Ordinal);
            if (GoJsonText.Unmarshal(raw, map: true, "map[string]interface {}", ref target) is null) result.Json = target;
            else
            {
                target = new List<object?>();
                if (GoJsonText.Unmarshal(raw, map: false, "[]interface {}", ref target) is null) result.Json = target;
            }
        }
        return result;
    }

    // cast.ToStringMap: a map as it is, a JSON text decoded (an error gives an empty map), anything else an empty map.
    static Dictionary<string, object?> ToStringMap(object? v)
    {
        switch (v)
        {
            case Dictionary<string, object?> map:
                return map;
            case string s:
                try
                {
                    return GoJsonV1.Unmarshal(Encoding.UTF8.GetBytes(s), "map[string]interface {}") ?? [];
                }
                catch (GoJsonV1Exception)
                {
                    return [];
                }
            default:
                return [];
        }
    }

    // cast.ToStringMapString: a map's values through cast.ToString; a JSON text decoded into a map[string]string (a
    // value that isn't a string is left "", as json v1 leaves an element it can't decode); anything else an empty map.
    static List<KeyValuePair<string, string>> ToStringMapString(object? v)
    {
        var r = new List<KeyValuePair<string, string>>();
        switch (v)
        {
            case Dictionary<string, object?> map:
                foreach (var (k, item) in map) r.Add(new(k, GoCast.ToString(item)));
                break;
            case string s:
                Dictionary<string, object?>? decoded;
                try
                {
                    decoded = GoJsonV1.Unmarshal(Encoding.UTF8.GetBytes(s), "map[string]interface {}");
                }
                catch (GoJsonV1Exception)
                {
                    decoded = null;
                }
                if (decoded is not null)
                    foreach (var (k, item) in decoded) r.Add(new(k, item as string ?? ""));
                break;
        }
        return r;
    }

    // ---- the result and cookie objects ----------------------------------------------------------------------------------

    static void DecorateResult(JsRuntime rt, JSValue obj, object value)
    {
        var st = State(rt);
        foreach (var name in ResultFields)
        {
            var (get, set) = st.Accessor("result." + name);
            rt.Vm.DefineAccessor(obj, name, get, set, enumerable: true, configurable: false);
        }
    }

    static void DecorateCookie(JsRuntime rt, JSValue obj, object value)
    {
        var vm = rt.Vm;
        var st = State(rt);
        foreach (var name in CookieFields)
        {
            var (get, set) = st.Accessor("cookie." + name);
            vm.DefineAccessor(obj, name, get, set, enumerable: true, configurable: false);
        }
        var c = (GoCookie)value;
        vm.Define(obj, "string", vm.NewFunction("string", 0, (v, _, _) => v.NewString(GoStr.ToText(c.ToString()))), writable: false, configurable: false);
        vm.Define(obj, "valid", vm.NewFunction("valid", 0, (_, _, _) => c.Valid() is { } error ? throw error : JSValue.Undefined), writable: false, configurable: false);
    }

    static JSValue GetResultField(JsVm vm, JSValue self, string name)
    {
        if (vm.GetHost(self) is not SendResult r) return JSValue.Undefined;
        var rt = JsRuntime.Of(vm);
        switch (name)
        {
            case "json":
                return r.Json is null ? JSValue.Null : MailBinds.Cached(rt, self, name, () => vm.ToJs(r.Json));
            case "headers":
                return MailBinds.Cached(rt, self, name, () =>
                {
                    var o = vm.NewObject();
                    foreach (var (k, vv) in r.Headers) vm.Set(o, k, vm.ToJs(vv));
                    return o;
                });
            case "cookies":
                return MailBinds.Cached(rt, self, name, () =>
                {
                    var o = vm.NewObject();
                    foreach (var (k, c) in r.Cookies) vm.Set(o, k, vm.ToJs(c));
                    return o;
                });
            case "raw":
                return vm.NewString(r.Raw);
            case "body":
                return MailBinds.Cached(rt, self, name, () => vm.NewByteSlice(r.Body));
            default:
                return vm.ToJs(r.StatusCode);
        }
    }

    // goja's objectGoReflect._put on a sendResult field: the value converted to the field's type; a value that can't be
    // is a TypeError where goja throws one (strict-mode code), and ignored otherwise.
    static void SetResultField(JsVm vm, JSValue self, string name, JSValue v)
    {
        if (vm.GetHost(self) is not SendResult r) return;
        var rt = JsRuntime.Of(vm);
        switch (name)
        {
            case "json":
                r.Json = JsConvert.Export(vm, v);
                MailBinds.Uncache(rt, self, name);
                break;
            case "headers" or "cookies":
                if (v.IsNullish || v.IsObject) MailBinds.SetCached(rt, self, name, v.IsNullish ? vm.NewObject() : vm.Dup(v));
                else Fail(vm, "could not convert " + SecurityBinds.GoString(vm, v) + (name == "headers" ? " to map[string][]string" : " to map[string]*http.Cookie"));
                break;
            case "raw":
                r.Raw = Str(vm, v);
                break;
            case "body":
                if (Bytes(JsConvert.Export(vm, v)) is { } bytes)
                {
                    r.Body = bytes;
                    MailBinds.Uncache(rt, self, name);
                }
                else Fail(vm, "could not convert " + SecurityBinds.GoString(vm, v) + " to []uint8");
                break;
            default:
                r.StatusCode = JsConvert.Int(vm, v);
                break;
        }
    }

    static JSValue GetCookieField(JsVm vm, JSValue self, string name)
    {
        if (vm.GetHost(self) is not GoCookie c) return JSValue.Undefined;
        return name switch
        {
            "name" => vm.NewString(GoStr.ToText(c.Name)),
            "value" => vm.NewString(GoStr.ToText(c.Value)),
            "quoted" => JSValue.Bool(c.Quoted),
            "path" => vm.NewString(GoStr.ToText(c.Path)),
            "domain" => vm.NewString(GoStr.ToText(c.Domain)),
            "expires" => MailBinds.Cached(JsRuntime.Of(vm), self, name, () => vm.ToJs(c.Expires)),
            "rawExpires" => vm.NewString(GoStr.ToText(c.RawExpires)),
            "maxAge" => vm.ToJs(c.MaxAge),
            "secure" => JSValue.Bool(c.Secure),
            "httpOnly" => JSValue.Bool(c.HttpOnly),
            "sameSite" => vm.ToJs(new SameSiteValue(c.SameSite)),
            "partitioned" => JSValue.Bool(c.Partitioned),
            "raw" => vm.NewString(GoStr.ToText(c.Raw)),
            _ => MailBinds.Cached(JsRuntime.Of(vm), self, name, () => vm.ToJs(c.Unparsed.ConvertAll(GoStr.ToText))),
        };
    }

    static void SetCookieField(JsVm vm, JSValue self, string name, JSValue v)
    {
        if (vm.GetHost(self) is not GoCookie c) return;
        switch (name)
        {
            case "name": c.Name = GoStr.FromText(Str(vm, v)); break;
            case "value": c.Value = GoStr.FromText(Str(vm, v)); break;
            case "quoted": c.Quoted = vm.ToBoolean(v); break;
            case "path": c.Path = GoStr.FromText(Str(vm, v)); break;
            case "domain": c.Domain = GoStr.FromText(Str(vm, v)); break;
            case "expires":
                TimeBinds.SetTime(vm, v, c.Expires, t => c.Expires = t);
                MailBinds.Uncache(JsRuntime.Of(vm), self, name);
                break;
            case "rawExpires": c.RawExpires = GoStr.FromText(Str(vm, v)); break;
            case "maxAge": c.MaxAge = JsConvert.Int(vm, v); break;
            case "secure": c.Secure = vm.ToBoolean(v); break;
            case "httpOnly": c.HttpOnly = vm.ToBoolean(v); break;
            case "sameSite": c.SameSite = JsConvert.Int(vm, v); break;
            case "partitioned": c.Partitioned = vm.ToBoolean(v); break;
            case "raw": c.Raw = GoStr.FromText(Str(vm, v)); break;
            default:
                var items = CommandBinds.Strings(vm, v, out var error);
                if (error is not null)
                {
                    Fail(vm, error);
                    return;
                }
                c.Unparsed = (items ?? []).ConvertAll(GoStr.FromText);
                MailBinds.Uncache(JsRuntime.Of(vm), self, name);
                break;
        }
    }

    // A []byte from an exported value: bytes as they are, an array element by element (each as a uint8).
    static byte[]? Bytes(object? v)
    {
        switch (v)
        {
            case null: return [];
            case byte[] b: return b;
            case List<object?> list:
                var r = new byte[list.Count];
                for (var i = 0; i < list.Count; i++) r[i] = unchecked((byte)GoCast.ToInt64(list[i]));
                return r;
            default: return null;
        }
    }

    // A Go string field's value: nullish is "", a symbol its description, anything else String(value).
    static string Str(JsVm vm, JSValue v)
    {
        if (v.IsNullish) return "";
        if (v.IsSymbol)
        {
            var description = vm.Get(v, "description");
            try
            {
                return description.IsUndefined ? "" : vm.ToNetString(description);
            }
            finally
            {
                vm.Free(description);
            }
        }
        return vm.ToNetString(v);
    }

    static void Fail(JsVm vm, string message)
    {
        if (vm.CallerThrows) throw new JsErrorException(JsErrorKind.TypeError, "Go struct conversion error: " + message);
    }

    // ---- per VM ------------------------------------------------------------------------------------------------------

    static VmState State(JsRuntime rt) => rt.Item("http", () => new VmState(rt.Vm));

    // The field accessors shared by every result and cookie object in the VM.
    sealed class VmState(JsVm vm) : IDisposable
    {
        readonly Dictionary<string, (JSValue Get, JSValue Set)> _accessors = new(StringComparer.Ordinal);

        public (JSValue Get, JSValue Set) Accessor(string key)
        {
            if (_accessors.TryGetValue(key, out var pair)) return pair;
            var dot = key.IndexOf('.');
            var (kind, name) = (key[..dot], key[(dot + 1)..]);
            JsHostFunction getter = kind == "result"
                ? (v, th, _) => GetResultField(v, th, name)
                : (v, th, _) => GetCookieField(v, th, name);
            JsHostFunction setter = kind == "result"
                ? (v, th, args) =>
                {
                    SetResultField(v, th, name, JsVm.Arg(args, 0));
                    return JSValue.Undefined;
                }
                : (v, th, args) =>
                {
                    SetCookieField(v, th, name, JsVm.Arg(args, 0));
                    return JSValue.Undefined;
                };
            var get = vm.NewFunction("get " + name, 0, getter);
            JSValue set;
            try
            {
                set = vm.NewFunction("set " + name, 1, setter);
            }
            catch
            {
                vm.Free(get);
                throw;
            }
            _accessors[key] = (get, set);
            return (get, set);
        }

        public void Dispose()
        {
            foreach (var (get, set) in _accessors.Values)
            {
                vm.Free(get);
                vm.Free(set);
            }
            _accessors.Clear();
        }
    }
}
