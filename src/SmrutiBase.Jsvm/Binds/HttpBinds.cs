using System.Globalization;
using System.Net;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using SmrutiBase.Jsvm.QuickJs;
using SmrutiBase.Jsvm.Runtime;

namespace SmrutiBase.Jsvm.Binds;

/// <summary>
/// Go's <c>*http.Request</c>, <c>*url.URL</c>, <c>url.Values</c>, <c>http.Header</c> and <c>http.ResponseWriter</c> as a
/// PocketBase route sees them through <c>e.request</c> and <c>e.response</c>, and PocketBase's <c>RequestInfo</c> (B9 phase
/// 2 step 3). A server request's URL has only its path and query (Go fills no scheme or host for one), and its headers
/// have no Host (Go moves it to <c>request.host</c>).
/// </summary>
internal static class HttpBinds
{
    /// <summary>The request of a route or middleware; a copy made by withContext or clone has its own context and headers.</summary>
    internal sealed class HttpRequestView(RequestEvent e) : IGoPart
    {
        public RequestEvent Event { get; } = e;
        public HttpRequest Request => Event.Request;
        public GoContext Context { get; init; } = GoContext.Background;
        public HeaderView? Headers { get; init; }
        public GoHttp.NetUrl? Url { get; init; }

        // the event's own request, or a copy with a context or headers of its own
        object IGoPart.Whole => Headers is null && Url is null && ReferenceEquals(Context, GoContext.Background) ? Event : this;
    }

    static readonly object UrlKey = new();

    /// <summary>Go's Request.URL: parsed from the request line once, and the same (changeable) URL for every handler.</summary>
    internal static GoHttp.NetUrl UrlOf(HttpRequestView r)
    {
        if (r.Url is not null) return r.Url;
        var items = r.Request.HttpContext.Items;
        if (items.TryGetValue(UrlKey, out var known) && known is GoHttp.NetUrl url) return url;
        var target = GoHttp.GoStr.FromText(RawTarget(r.Request));
        try
        {
            url = GoHttp.NetUrl.ParseRequestUri(target);
        }
        catch (GoHttp.GoNetError)
        {
            // Go's server refuses such a request line; Kestrel let it through
            url = new GoHttp.NetUrl { Path = target };
        }
        items[UrlKey] = url;
        return url;
    }

    /// <summary>Go's http.Header over a request's or response's headers.</summary>
    internal sealed class HeaderView(IHeaderDictionary headers, bool request)
    {
        public IHeaderDictionary Headers { get; } = headers;

        // Go moves a request's Host header to Request.Host.
        public bool Hidden(string key) => request && string.Equals(key, "Host", StringComparison.OrdinalIgnoreCase);

        // Go's server leaves out a header whose name isn't a token, and makes line breaks in a value spaces; .NET refuses both.
        public bool Takes(string key) => !Headers.IsReadOnly && (request || (key.Length > 0 && key.AsSpan().IndexOfAnyExcept(Token) < 0));
        public string Value(string value) => request ? value : RequestEvent.HeaderValue(value);
        private static readonly System.Buffers.SearchValues<char> Token = System.Buffers.SearchValues.Create("!#$%&'*+-.^_`|~0123456789abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ");
    }

    internal sealed class ResponseView(RequestEvent e) : IGoPart
    {
        public RequestEvent Event { get; } = e;
        object IGoPart.Whole => Event;
    }

    internal static readonly JsClass<HttpRequestView> RequestClass = new JsClass<HttpRequestView>("Request")
        .Value("method", r => r.Request.Method)
        .Value("url", UrlOf)
        .Value("proto", r => r.Request.Protocol == "HTTP/2" ? "HTTP/2.0" : r.Request.Protocol) // as Go writes it
        .Value("protoMajor", r => (long)(r.Request.Protocol.StartsWith("HTTP/2", StringComparison.Ordinal) ? 2 : r.Request.Protocol.StartsWith("HTTP/3", StringComparison.Ordinal) ? 3 : 1))
        .Value("protoMinor", r => (long)(r.Request.Protocol == "HTTP/1.1" ? 1 : 0))
        .Value("header", r => r.Headers ?? new HeaderView(r.Request.Headers, request: true))
        .Value("contentLength", r => r.Request.ContentLength ?? (UnknownLength(r.Request) ? -1L : 0L))
        .Value("host", r => r.Request.Host.Value ?? "")
        .Value("remoteAddr", r => RemoteAddr(r.Request.HttpContext))
        .Value("requestURI", r => RawTarget(r.Request))
        .Value("pattern", r => r.Event.State.Pattern)
        .Method("pathValue", 1, (c, r) => c.Vm.NewString(r.Event.PathValue(c.String(0))))
        .Action("setPathValue", 2, (c, r) => r.Request.RouteValues[c.String(0)] = c.String(1))
        .Method("userAgent", 0, (c, r) => c.Vm.NewString(First(r.Request.Headers.UserAgent)))
        .Method("referer", 0, (c, r) => c.Vm.NewString(First(r.Request.Headers.Referer)))
        .Property("body", (vm, r) => vm.ToJs(r.Event.GoBody()))
        .Value("form", r => RequestBinds.FormOf(r.Event, post: false))
        .Value("postForm", r => RequestBinds.FormOf(r.Event, post: true))
        .Value("multipartForm", r => RequestBinds.MultipartOf(r.Event))
        .Method("cookie", 1, (c, r) => RequestBinds.Cookie(c, r.Event))
        .Method("cookies", 0, (c, r) => RequestBinds.Cookies(c, r.Event, named: false))
        .Method("cookiesNamed", 1, (c, r) => RequestBinds.Cookies(c, r.Event, named: true))
        .Action("addCookie", 1, (c, r) => RequestBinds.AddCookie(c, r.Event))
        .Method("formValue", 1, (c, r) => RequestBinds.FormValue(c, r.Event, post: false))
        .Method("postFormValue", 1, (c, r) => RequestBinds.FormValue(c, r.Event, post: true))
        .Method("formFile", 1, (c, r) => RequestBinds.FormFile(c, r.Event))
        .Action("parseForm", 0, (c, r) => RequestBinds.ParseFormOrThrow(r.Event))
        .Action("parseMultipartForm", 1, (c, r) => RequestBinds.ParseMultipartFormOrThrow(r.Event))
        .Method("basicAuth", 0, (c, r) => RequestBinds.BasicAuth(c, r.Event))
        .Action("setBasicAuth", 2, (c, r) => RequestBinds.SetBasicAuth(c, r.Event))
        .Method("protoAtLeast", 2, (c, r) => RequestBinds.ProtoAtLeast(c, r.Event))
        // what net/http leaves empty on a server's request over plain HTTP
        .Value("close", r => r.Request.Headers.Connection.Any(v => string.Equals(v, "close", StringComparison.OrdinalIgnoreCase)))
        .Value("transferEncoding", r => r.Request.Headers.TransferEncoding.Select(x => (object?)x).ToList())
        .Value("trailer", _ => new HeaderView(new HeaderDictionary(), request: false))
        .Value("tls", _ => null)
        .Value("response", _ => null)
        .Property("cancel", (vm, _) => vm.NewObject()) // Go's nil channel
        .Value("getBody", _ => null)
        .Method("context", 0, (c, r) => c.Return(r.Context))
        .Method("withContext", 1, (c, r) => c.Return(new HttpRequestView(r.Event) { Context = ContextArg(c), Headers = r.Headers, Url = r.Url }))
        .Method("clone", 1, (c, r) => c.Return(new HttpRequestView(r.Event)
        {
            Context = ContextArg(c), Url = UrlOf(r).Clone(), Headers = Copy(r.Headers ?? new HeaderView(r.Request.Headers, request: true)),
        }))
        .Method("multipartReader", 0, (c, r) => RequestBinds.MultipartReader(c, r.Event))
        .Action("write", 1, (c, r) => RequestBinds.WriteRequest(c, r, proxy: false))
        .Action("writeProxy", 1, (c, r) => RequestBinds.WriteRequest(c, r, proxy: true));

    static GoContext ContextArg(JsCall c) => AppBinds.ContextOf(c.Any(0)) ?? throw new GoPanicException("nil context");

    static HeaderView Copy(HeaderView h)
    {
        var copy = new HeaderDictionary();
        foreach (var (key, value) in h.Headers)
            if (!h.Hidden(key)) copy[key] = value;
        return new HeaderView(copy, request: false);
    }

    static string Text(string goString) => GoHttp.GoStr.ToText(goString);

    static string GoText(object? v) => GoHttp.GoStr.FromText(GoCast.ToString(v));

    internal static readonly JsClass<GoHttp.NetUserinfo> UserinfoClass = new JsClass<GoHttp.NetUserinfo>("Userinfo")
        .Method("username", 0, (c, u) => c.Vm.NewString(Text(u.Username)))
        .Method("password", 0, (c, u) => c.Return(new List<object?> { Text(u.Password), u.PasswordSet }))
        .Method("string", 0, (c, u) => c.Vm.NewString(u.ToString()))
        .Stringer(u => u.ToString());

    internal static readonly JsClass<GoHttp.NetUrl> UrlClass = new JsClass<GoHttp.NetUrl>("URL")
        .Text("scheme", u => Text(u.Scheme), (u, v) => u.Scheme = GoHttp.GoStr.FromText(v))
        .Text("opaque", u => Text(u.Opaque), (u, v) => u.Opaque = GoHttp.GoStr.FromText(v))
        .Value("user", u => u.User, (u, v) => u.User = v as GoHttp.NetUserinfo)
        .Text("host", u => Text(u.Host), (u, v) => u.Host = GoHttp.GoStr.FromText(v))
        .Text("path", u => Text(u.Path), (u, v) => u.Path = GoHttp.GoStr.FromText(v))
        .Text("rawPath", u => Text(u.RawPath), (u, v) => u.RawPath = GoHttp.GoStr.FromText(v))
        .Flag("omitHost", u => u.OmitHost, (u, v) => u.OmitHost = v)
        .Flag("forceQuery", u => u.ForceQuery, (u, v) => u.ForceQuery = v)
        .Text("rawQuery", u => Text(u.RawQuery), (u, v) => u.RawQuery = GoHttp.GoStr.FromText(v))
        .Text("fragment", u => Text(u.Fragment), (u, v) => u.Fragment = GoHttp.GoStr.FromText(v))
        .Text("rawFragment", u => Text(u.RawFragment), (u, v) => u.RawFragment = GoHttp.GoStr.FromText(v))
        .Method("query", 0, (c, u) => c.Return(GoUrlValues.ParseQuery(u.RawQuery, out _)))
        .Method("string", 0, (c, u) => c.Vm.NewString(Text(u.ToString())))
        .Method("escapedPath", 0, (c, u) => c.Vm.NewString(Text(u.EscapedPath())))
        .Method("escapedFragment", 0, (c, u) => c.Vm.NewString(Text(u.EscapedFragment())))
        .Method("hostname", 0, (c, u) => c.Vm.NewString(Text(u.Hostname())))
        .Method("port", 0, (c, u) => c.Vm.NewString(Text(u.Port())))
        .Method("isAbs", 0, (_, u) => JSValue.Bool(u.Scheme.Length > 0))
        .Method("requestURI", 0, (c, u) => c.Vm.NewString(Text(u.RequestUri())))
        // Go's Redacted: a password shown as xxxxx
        .Method("redacted", 0, (c, u) =>
        {
            var shown = u.Clone();
            if (u.User is { PasswordSet: true } user) shown.User = new GoHttp.NetUserinfo(user.Username, "xxxxx", true);
            return c.Vm.NewString(Text(shown.ToString()));
        })
        .Method("clone", 0, (c, u) => c.Return(u.Clone()))
        .Method("joinPath", 0, (c, u) => c.Return(u.JoinPath(c.Strings(0).Select(GoHttp.GoStr.FromText))))
        .Method("parse", 1, (c, u) => c.Return(u.ParseRef(GoHttp.GoStr.FromText(c.String(0)))))
        .Method("resolveReference", 1, (c, u) => c.Return(u.ResolveReference(c.Host<GoHttp.NetUrl>(0) ?? throw new GoPanicException(GoStructs.NilPanic))))
        .Method("marshalBinary", 0, (c, u) => c.Vm.NewByteSlice(GoHttp.GoStr.Bytes(u.ToString())))
        .Method("appendBinary", 1, (c, u) => c.Vm.NewByteSlice([.. SecurityBinds.Bytes(c.Vm, c.Args, 0), .. GoHttp.GoStr.Bytes(u.ToString())]))
        .Action("unmarshalBinary", 1, (c, u) => u.Assign(GoHttp.NetUrl.Parse(GoHttp.GoStr.FromBytes(SecurityBinds.Bytes(c.Vm, c.Args, 0)))))
        .Stringer(u => Text(u.ToString()));

    internal static readonly JsClass<GoUrlValues> UrlValuesClass = new JsClass<GoUrlValues>("Values")
        .Method("get", 1, (c, v) => c.Vm.NewString(v.Values.TryGetValue(c.String(0), out var list) && list.Count > 0 ? list[0] : ""))
        .Action("set", 2, (c, v) => v.Values[c.String(0)] = [c.String(1)])
        .Action("add", 2, (c, v) =>
        {
            var key = c.String(0);
            if (!v.Values.TryGetValue(key, out var list)) v.Values[key] = list = [];
            list.Add(c.String(1));
        })
        .Action("del", 1, (c, v) => v.Values.Remove(c.String(0)))
        .Method("has", 1, (c, v) => JSValue.Bool(v.Values.ContainsKey(c.String(0))))
        .Method("clone", 0, (c, v) =>
        {
            var copy = new GoUrlValues();
            copy.Add(v);
            return c.Return(copy);
        })
        .Method("encode", 0, (c, v) => c.Vm.NewString(Encode(v)));

    internal static readonly JsClass<HeaderView> HeaderClass = new JsClass<HeaderView>("Header")
        .Method("get", 1, (c, h) =>
        {
            var key = c.String(0);
            return c.Vm.NewString(h.Hidden(key) ? "" : First(h.Headers[key]));
        })
        .Method("values", 1, (c, h) =>
        {
            var key = c.String(0);
            return h.Hidden(key) || h.Headers[key].Count == 0 ? JSValue.Null : c.Return(h.Headers[key].Select(x => x ?? "").ToList()); // a nil slice
        })
        // a response's headers can't change once it started (Go ignores the change after WriteHeader)
        .Action("set", 2, (c, h) =>
        {
            var (key, value) = (c.String(0), c.String(1));
            if (h.Takes(key)) h.Headers[key] = h.Value(value);
        })
        .Action("add", 2, (c, h) =>
        {
            var (key, value) = (c.String(0), c.String(1));
            if (h.Takes(key)) h.Headers.Append(key, h.Value(value));
        })
        .Action("del", 1, (c, h) =>
        {
            if (!h.Headers.IsReadOnly) h.Headers.Remove(c.String(0));
        })
        .Method("clone", 0, (c, h) => c.Return(Copy(h)))
        .Action("write", 1, (c, h) => RequestBinds.WriteHeader(c, h, subset: false))
        .Action("writeSubset", 2, (c, h) => RequestBinds.WriteHeader(c, h, subset: true));

    internal static readonly JsClass<ResponseView> ResponseClass = new JsClass<ResponseView>("ResponseWriter")
        .Method("header", 0, (c, r) => c.Return(new HeaderView(r.Event.Response.Headers, request: false)))
        .Action("writeHeader", 1, (c, r) => RequestEvent.WriteStatus(r.Event.HttpContext, (int)c.Int(0)))
        .Method("write", 1, (c, r) =>
        {
            var bytes = c.Any(0) switch
            {
                byte[] b => b,
                string s => Encoding.UTF8.GetBytes(s),
                List<object?> l => l.Select(x => unchecked((byte)GoCast.ToInt64(x))).ToArray(),
                _ => [],
            };
            CoreBinds.Wait(r.Event.WriteRaw(bytes));
            return JSValue.Number(bytes.Length);
        })
        .Action("flush", 0, (c, r) => CoreBinds.Wait(r.Event.Flush()))
        .Action("flushError", 0, (c, r) => CoreBinds.Wait(r.Event.Flush()))
        .Method("written", 0, (_, r) => JSValue.Bool(r.Event.Written))
        .Method("status", 0, (_, r) => JSValue.Int32(r.Event.Status))
        // the writer PocketBase's wraps: the same answer
        .Embedded("responseWriter", () => HttpResponseClass!)
        .Method("unwrap", 0, (c, r) => c.Return(new ResponseView(r.Event)))
        .Method("readFrom", 1, (c, r) =>
        {
            var reader = FilesystemBinds.Reader(c.Vm, c.Args, 0);
            var buffer = new byte[32 * 1024];
            long total = 0;
            for (int n; (n = reader.Read(buffer, 0, buffer.Length)) > 0; total += n) CoreBinds.Wait(r.Event.WriteRaw(buffer.AsMemory(0, n)));
            return JSValue.Number(total);
        })
        // HTTP/2 server push: Go's http.ErrNotSupported over HTTP/1.1
        .Action("push", 2, (_, _) => throw new GoHttp.GoNetError("feature not supported"))
        .UnsupportedMethods("hijack");

    static readonly JsClass<ResponseView> HttpResponseClass = ResponseClass.View("HttpResponse");

    /// <summary>Makes sure the classes above are registered.</summary>
    public static void Init() => GC.KeepAlive(RequestClass);

    // ---- helpers ------------------------------------------------------------------------------------------------------

    static string First(Microsoft.Extensions.Primitives.StringValues values) => values.Count > 0 ? values[0] ?? "" : "";

    /// <summary>Whether the request has a body whose length nobody said: a chunked one, or one over HTTP/2 without the header.</summary>
    internal static bool UnknownLength(HttpRequest request) => request.ContentLength is null
        && (request.Headers.TransferEncoding.Count > 0
            || (request.Protocol == "HTTP/2" && request.HttpContext.Features.Get<IHttpRequestBodyDetectionFeature>()?.CanHaveBody == true));

    static string RawTarget(HttpRequest request)
    {
        var raw = request.HttpContext.Features.Get<IHttpRequestFeature>()?.RawTarget;
        return string.IsNullOrEmpty(raw) ? request.PathBase + request.Path + request.QueryString : raw;
    }

    // Go's RemoteAddr: "ip:port", with an IPv6 address in brackets.
    static string RemoteAddr(HttpContext ctx)
    {
        var ip = ctx.Connection.RemoteIpAddress;
        if (ip is null) return "";
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        var port = ctx.Connection.RemotePort.ToString(CultureInfo.InvariantCulture);
        return ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? "[" + ip + "]:" + port : ip + ":" + port;
    }

    // Go's url.QueryEscape: letters, digits and -_.~ stay, a space becomes +, every other byte of the UTF-8 text %XX.
    static string QueryEscape(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var b in Encoding.UTF8.GetBytes(s))
        {
            if (b is (>= (byte)'A' and <= (byte)'Z') or (>= (byte)'a' and <= (byte)'z') or (>= (byte)'0' and <= (byte)'9')
                or (byte)'-' or (byte)'_' or (byte)'.' or (byte)'~')
                sb.Append((char)b);
            else if (b == (byte)' ') sb.Append('+');
            else sb.Append('%').Append(b.ToString("X2", CultureInfo.InvariantCulture));
        }
        return sb.ToString();
    }

    // Go's Values.Encode: keys sorted, each value as key=value with QueryEscape.
    static string Encode(GoUrlValues v)
    {
        var sb = new StringBuilder();
        foreach (var key in v.Values.Keys.Order(StringComparer.Ordinal))
            foreach (var value in v.Values[key])
            {
                if (sb.Length > 0) sb.Append('&');
                sb.Append(QueryEscape(key)).Append('=').Append(QueryEscape(value));
            }
        return sb.ToString();
    }
}
