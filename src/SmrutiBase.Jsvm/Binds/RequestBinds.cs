using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using SmrutiBase.GoHttp;
using SmrutiBase.Jsvm.QuickJs;
using SmrutiBase.Jsvm.Runtime;
using SmrutiBase.Jsvm.Template;

namespace SmrutiBase.Jsvm.Binds;

using static GoStructs;

/// <summary>
/// The request and response helpers of a route's event (B9 phase 2 step 4, part 9), as Go's net/http and PocketBase's
/// router give them: the request's body (<see cref="GoRequestBody"/>), cookies, forms (r.Form, r.PostForm,
/// r.MultipartForm, parsed as Go parses them and kept for the request), basic auth and protoAtLeast; the event's
/// <c>bindBody</c>, <c>setCookie</c>, <c>xml</c>, <c>stream</c>, <c>flush</c> and <c>fileFS</c>; and the
/// <c>Cookie</c> constructor. Forms are read through the server's own form reader, so what a script parses is what
/// the request's data is bound from.
/// </summary>
internal static class RequestBinds
{
    // ---- Go's parsed forms, kept for the request ----------------------------------------------------------------

    static GoRequestForm Forms(RequestEvent e) => GoRequestForm.Of(e.HttpContext);

    static Exception? ParseForm(RequestEvent e) => CoreBinds.WaitFor(Forms(e).ParseFormAsync());

    static Exception? ParseMultipartForm(RequestEvent e) => CoreBinds.WaitFor(Forms(e).ParseMultipartFormAsync());

    static string First(Microsoft.Extensions.Primitives.StringValues values) => values.Count > 0 ? values[0] ?? "" : "";

    // ---- e.request's methods ------------------------------------------------------------------------------------

    public static JSValue FormValue(JsCall c, RequestEvent e, bool post)
    {
        var f = Forms(e);
        if ((post ? f.PostForm : f.Form) is null) ParseMultipartForm(e);
        var values = (post ? f.PostForm : f.Form)?.Values;
        return c.Vm.NewString(values is not null && values.TryGetValue(c.String(0), out var list) && list.Count > 0 ? list[0] : "");
    }

    public static void ParseFormOrThrow(RequestEvent e)
    {
        if (ParseForm(e) is { } err) throw err;
    }

    public static void ParseMultipartFormOrThrow(RequestEvent e)
    {
        if (ParseMultipartForm(e) is { } err) throw err;
    }

    // r.Form and r.PostForm: nil until parsed, which goja still shows as the url.Values type
    public static GoUrlValues FormOf(RequestEvent e, bool post) => (post ? Forms(e).PostForm : Forms(e).Form) ?? new GoUrlValues();

    public static GoMultipartForm? MultipartOf(RequestEvent e) => Forms(e).Multipart;

    /// <summary>Request.FormFile: the first file of the key as [file, header].</summary>
    public static JSValue FormFile(JsCall c, RequestEvent e)
    {
        var f = Forms(e);
        if (f.Multipart is null && ParseMultipartForm(e) is { } err) throw err;
        if (f.Multipart is not null && f.Multipart.File.TryGetValue(c.String(0), out var headers) && headers.Count > 0)
        {
            var fh = headers[0];
            return c.Return(new List<object?> { FilesystemBinds.OpenHeader(fh), fh });
        }
        throw new GoNetError("http: no such file");
    }

    // Go's readCookies over the request's Cookie header lines
    static List<GoCookie> ReadCookies(RequestEvent e, string filter) =>
        GoCookie.ReadCookies([.. e.Request.Headers.Cookie.Select(x => x ?? "")], filter);

    public static JSValue Cookie(JsCall c, RequestEvent e)
    {
        var name = GoStr.FromText(c.String(0));
        if (name.Length > 0 && ReadCookies(e, name) is [var first, ..]) return c.Return(first);
        throw new GoNetError("http: named cookie not present");
    }

    public static JSValue Cookies(JsCall c, RequestEvent e, bool named)
    {
        var name = named ? GoStr.FromText(c.String(0)) : "";
        if (named && name.Length == 0) return c.Return(new List<object?>());
        return c.Return(ReadCookies(e, name).ConvertAll(x => (object?)x));
    }

    public static void AddCookie(JsCall c, RequestEvent e)
    {
        var cookie = CookieArg(c.Vm, c[0], 0);
        var pair = cookie.RequestPair();
        var existing = First(e.Request.Headers.Cookie);
        e.Request.Headers.Cookie = existing.Length > 0 ? existing + "; " + pair : pair;
    }

    static GoCookie CookieArg(JsVm vm, JSValue v, int index)
    {
        if (v.IsNullish) throw new GoPanicException(NilPanic);
        return vm.GetHost(v) as GoCookie ?? throw SecurityBinds.Param(index, "could not convert " + SecurityBinds.GoString(vm, v) + " to *http.Cookie");
    }

    /// <summary>Request.BasicAuth: [username, password, ok].</summary>
    public static JSValue BasicAuth(JsCall c, RequestEvent e)
    {
        var auth = First(e.Request.Headers.Authorization);
        string user = "", password = "";
        var ok = false;
        const string prefix = "Basic ";
        if (auth.Length >= prefix.Length && auth[..prefix.Length].Equals(prefix, StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var decoded = GoStr.FromBytes(GoBase64.Std.Decode(auth[prefix.Length..]));
                var colon = decoded.IndexOf(':');
                if (colon >= 0)
                {
                    user = decoded[..colon];
                    password = decoded[(colon + 1)..];
                    ok = true;
                }
            }
            catch (GoBase64Exception)
            {
            }
        }
        return c.Return(new List<object?> { GoStr.ToText(user), GoStr.ToText(password), ok });
    }

    public static void SetBasicAuth(JsCall c, RequestEvent e) =>
        e.Request.Headers.Authorization = "Basic " + GoBase64.Std.Encode(Encoding.UTF8.GetBytes(c.String(0) + ":" + c.String(1)));

    public static JSValue ProtoAtLeast(JsCall c, RequestEvent e)
    {
        var protocol = e.Request.Protocol;
        var major = protocol.StartsWith("HTTP/2", StringComparison.Ordinal) ? 2 : protocol.StartsWith("HTTP/3", StringComparison.Ordinal) ? 3 : 1;
        var minor = protocol == "HTTP/1.1" ? 1 : 0;
        var wantMajor = c.Int(0);
        return JSValue.Bool(major > wantMajor || (major == wantMajor && minor >= c.Int(1)));
    }

    // ---- e.request.body -------------------------------------------------------------------------------------------

    // PocketBase's body reader under the body limit (*apis.maxBytesReader): its methods
    static readonly GoType BodyType = new("maxBytesReader", [new("readCloser", (vm, s) => vm.ToJs(new BodyReader((GoRequestBody)s)), (_, _, _) => { })],
    [
        new("close", 0, (_, s, _) =>
        {
            ((GoRequestBody)s).Close();
            return JSValue.Undefined;
        }),
        new("read", 1, (vm, s, a) => SecurityBinds.Read(vm, a, b =>
        {
            var (n, eof) = CoreBinds.WaitFor(((GoRequestBody)s).GoReadAsync(b).AsTask());
            return eof ? throw new GoEofError() : n;
        })),
        new("reread", 0, (_, s, _) =>
        {
            ((GoRequestBody)s).Reread();
            return JSValue.Undefined;
        }),
    ]);

    // the embedded io.ReadCloser
    sealed record BodyReader(GoRequestBody Body);

    static readonly JsClass<BodyReader> BodyReaderClass = Struct<BodyReader>(new("ReadCloser", [], [.. BodyType.Methods.Select(m => m with { Body = (vm, s, a) => m.Body(vm, ((BodyReader)s).Body, a) })]));

    static readonly JsClass<GoRequestBody> BodyClass = Struct<GoRequestBody>(BodyType);

    // ---- e.request.multipartReader() ------------------------------------------------------------------------------

    static readonly object ReaderKey = new();

    /// <summary>Request.MultipartReader: the parts of the body one by one, in place of ParseMultipartForm.</summary>
    public static JSValue MultipartReader(JsCall c, RequestEvent e)
    {
        var items = e.HttpContext.Items;
        if (items.ContainsKey(ReaderKey)) throw new GoNetError("http: MultipartReader called twice");
        if (Forms(e).Multipart is not null) throw new GoNetError("http: multipart handled by ParseMultipartForm");
        items[ReaderKey] = true;
        return c.Return(GoRequestForm.NewMultipartReader(e.Request, e.GoBody(), allowMixed: true));
    }

    static JSValue Part(JsVm vm, object reader, bool raw) => vm.ToJs(CoreBinds.WaitFor(((GoMultipartReader)reader).NextPartAsync(raw, CancellationToken.None)));

    static readonly GoType MultipartReaderType = new("multipart.Reader", [],
    [
        new("nextPart", 0, (vm, s, _) => Part(vm, s, raw: false)),
        new("nextRawPart", 0, (vm, s, _) => Part(vm, s, raw: true)),
        new("readForm", 1, (vm, s, a) => vm.ToJs(CoreBinds.WaitFor(((GoMultipartReader)s).ReadFormAsync(SecurityBinds.GoInt64(vm, JsVm.Arg(a, 0)), CancellationToken.None)))),
    ]);

    static readonly JsClass<GoMultipartReader> MultipartReaderClass = Struct<GoMultipartReader>(MultipartReaderType);

    static readonly GoType PartType = new("multipart.Part",
    [
        new("header", (vm, s) => vm.ToJs(new GoMimeHeaderView(((GoMultipartPart)s).Header)), (_, _, _) => { }),
    ],
    [
        new("close", 0, (_, s, _) =>
        {
            CoreBinds.Wait(((GoMultipartPart)s).SkipAsync(CancellationToken.None));
            return JSValue.Undefined;
        }),
        new("fileName", 0, (vm, s, _) => vm.NewString(((GoMultipartPart)s).FileName())),
        new("formName", 0, (vm, s, _) => vm.NewString(((GoMultipartPart)s).FormName())),
        new("read", 1, (vm, s, a) => SecurityBinds.Read(vm, a, buffer =>
        {
            var (n, eof) = CoreBinds.WaitFor(((GoMultipartPart)s).GoReadAsync(buffer, CancellationToken.None));
            return eof ? throw new GoEofError() : n;
        })),
    ]);

    static readonly JsClass<GoMultipartPart> PartClass = Struct<GoMultipartPart>(PartType);

    /// <summary>
    /// Request.Write and WriteProxy: the request line, the headers and the body that is left, to a writer. A body that
    /// was read before is shorter than its Content-Length, which is Go's error after the headers are written.
    /// </summary>
    public static void WriteRequest(JsCall c, HttpBinds.HttpRequestView r, bool proxy)
    {
        var write = FilesystemBinds.Writer(c.Vm, c.Args, 0);
        var length = r.Request.ContentLength;
        var chunked = HttpBinds.UnknownLength(r.Request);
        var headers = GoHeaderOf(r.Headers ?? new HttpBinds.HeaderView(r.Request.Headers, request: true));
        var request = new GoHttpRequest { Method = r.Request.Method, Url = HttpBinds.UrlOf(r), Host = GoStr.FromText(r.Request.Host.Value ?? ""), Header = headers };
        write(GoHttpClient.WriteRequestHead(request, proxy, null, chunked ? -1 : length ?? 0));
        if (length is null or 0 && !chunked) return;
        var body = CoreBinds.WaitFor(r.Event.GoBody().ReadAllAsync(r.Request.HttpContext.RequestAborted));
        if (chunked)
        {
            if (body.Length > 0) write(GoStr.Bytes(body.Length.ToString("x", CultureInfo.InvariantCulture) + "\r\n" + GoStr.FromBytes(body) + "\r\n"));
            write("0\r\n\r\n"u8.ToArray());
            return;
        }
        if (body.Length > 0) write(body);
        if (body.Length != length)
            throw new GoNetError("http: ContentLength=" + length!.Value.ToString(CultureInfo.InvariantCulture) + " with Body length " + body.Length.ToString(CultureInfo.InvariantCulture));
    }

    static GoHeader GoHeaderOf(HttpBinds.HeaderView view)
    {
        var headers = new GoHeader();
        foreach (var (key, values) in view.Headers)
            if (!view.Hidden(key))
                foreach (var v in values) headers.Add(GoStr.FromText(key), GoStr.FromText(v ?? ""));
        return headers;
    }

    /// <summary>Header.Write and WriteSubset: "Key: value" lines sorted by key, without those that <paramref name="exclude"/> maps to true.</summary>
    public static void WriteHeader(JsCall c, HttpBinds.HeaderView view, bool subset)
    {
        var write = FilesystemBinds.Writer(c.Vm, c.Args, 0);
        HashSet<string>? exclude = null;
        if (subset && !c[1].IsNullish)
        {
            if (c.Any(1) is not Dictionary<string, object?> map)
                throw SecurityBinds.Param(1, "could not convert " + SecurityBinds.GoString(c.Vm, c[1]) + " to map[string]bool");
            exclude = new(map.Where(p => GoCast.ToBool(p.Value)).Select(p => p.Key), StringComparer.Ordinal);
        }
        var lines = GoHttpClient.HeaderLines(GoHeaderOf(view), exclude);
        if (lines.Length > 0) write(GoStr.Bytes(lines));
    }

    static readonly GoType MultipartFormType = new("multipart.Form",
    [
        new("value", (vm, s) =>
        {
            var map = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var (k, list) in ((GoMultipartForm)s).Value) map[k] = list.ConvertAll(x => (object?)x);
            return vm.ToJs(map);
        }, (_, _, _) => { }),
        new("file", (vm, s) =>
        {
            var map = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var (k, list) in ((GoMultipartForm)s).File) map[k] = list.ConvertAll(x => (object?)x);
            return vm.ToJs(map);
        }, (_, _, _) => { }),
    ],
    [
        new("removeAll", 0, (_, _, _) => JSValue.Undefined),
    ]);

    static readonly JsClass<GoMultipartForm> MultipartFormClass = Struct<GoMultipartForm>(MultipartFormType);

    public static void Init()
    {
        GC.KeepAlive(BodyClass);
        GC.KeepAlive(MultipartFormClass);
        GC.KeepAlive(MultipartReaderClass);
        GC.KeepAlive(PartClass);
    }

    // ---- the event's answers ------------------------------------------------------------------------------------

    /// <summary>
    /// The Cookie constructor (PocketBase's structConstructor): an *http.Cookie with the given object's fields set; a
    /// key that isn't a field, or a value of the wrong type, is ignored.
    /// </summary>
    public static void BindCookie(JsRuntime rt) =>
        CoreBinds.Constructor(rt, "Cookie", 0, HttpClientBinds.CookieClass, (vm, args) => GoParts.Fill(vm, new GoCookie(), JsVm.Arg(args, 0)));

    /// <summary>Event.SetCookie: http.SetCookie, so a cookie with an invalid name adds nothing.</summary>
    public static void SetCookie(JsCall c, RequestEvent e)
    {
        var text = CookieArg(c.Vm, c[0], 0).ToString();
        if (text.Length > 0 && !e.Response.HasStarted) e.Response.Headers.Append("Set-Cookie", text);
    }

    /// <summary>Event.Stream: the Content-Type as given (even empty), the status, then the reader copied.</summary>
    public static void Stream(JsCall c, RequestEvent e)
    {
        var status = (int)c.Int(0);
        var contentType = c.String(1);
        var reader = FilesystemBinds.Reader(c.Vm, c.Args, 2);
        CoreBinds.Wait(e.Stream(status, contentType, reader));
    }

    /// <summary>Event.XML: xml.Header and the value as encoding/xml writes it; a value it can't write is an error after the header.</summary>
    public static void Xml(JsCall c, RequestEvent e)
    {
        var status = (int)c.Int(0);
        var value = c.Any(1);
        var sb = new StringBuilder("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n");
        var error = GoXml.Marshal(sb, value);
        if (error is null)
        {
            CoreBinds.Wait(e.Blob(status, "application/xml; charset=utf-8", Encoding.UTF8.GetBytes(sb.ToString())));
            return;
        }
        CoreBinds.Wait(e.WriteHeld(status, "application/xml; charset=utf-8", "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n"u8.ToArray()));
        throw new GoNetError(error);
    }

    /// <summary>
    /// Event.FileFS: the file (a folder's index.html) through http.ServeContent, its type from the extension or sniffed
    /// from its content; a file that can't be opened is the 404 "File not found.".
    /// </summary>
    public static void FileFS(JsCall c, RequestEvent e)
    {
        var vm = c.Vm;
        var fsys = vm.GetHost(c[0]) as IGoFS ?? throw SecurityBinds.Param(0, "could not convert " + SecurityBinds.GoString(vm, c[0]) + " to fs.FS");
        ServeFs(e, fsys, c.String(1));
    }

    /// <summary>PocketBase's apis.Static over a file system ($os.dirFS(dir), root.fs()), as <see cref="Apis.Static"/> over a folder.</summary>
    public static Func<RequestEvent, Task> Static(IGoFS fsys, bool indexFallback) => e =>
    {
        const string Index = "index.html";
        Apis.SkipActivityLogUnlessSet(e);
        var filename = Apis.CleanPath(e.PathValue("path").TrimStart('/'));
        var fallback = indexFallback && filename != Index;
        bool isDir;
        try
        {
            if (filename.StartsWith("../", StringComparison.Ordinal)) throw Apis.FileNotFound();
            var stat = OpenOrNotFound(fsys, filename);
            try
            {
                isDir = stat.GoStat().IsDir();
            }
            finally
            {
                stat.GoClose();
            }
        }
        catch (ApiException) when (fallback)
        {
            ServeFs(e, fsys, Index);
            return Task.CompletedTask;
        }

        var path = GoRequestPath.Decoded(e.HttpContext);
        if (isDir)
        {
            if (!path.EndsWith('/')) return e.Redirect(301, Apis.SafeRedirectPath(path + "/"));
        }
        else if (path.EndsWith('/'))
        {
            path = path.TrimEnd('/');
            if (path.Length > 0) return e.Redirect(301, Apis.SafeRedirectPath(path));
        }
        else if (path.EndsWith(Index, StringComparison.Ordinal)) return e.Redirect(301, Apis.SafeRedirectPath(path[..^Index.Length]));

        try
        {
            ServeFs(e, fsys, filename);
        }
        catch (ApiException ex) when (ex.Status == 404 && fallback)
        {
            ServeFs(e, fsys, Index);
        }
        return Task.CompletedTask;
    };

    static void ServeFs(RequestEvent e, IGoFS fsys, string filename)
    {
        var f = OpenOrNotFound(fsys, filename);
        try
        {
            var fi = f.GoStat();
            if (fi.IsDir())
            {
                var index = OpenOrNotFound(fsys, GoFilepath.ToSlash(GoFilepath.Join(filename, "index.html")));
                f.GoClose();
                f = index;
                fi = f.GoStat();
            }
            CoreBinds.Wait(ServeContent.ServeAsync(e.HttpContext, f, fi.ModTime().Instant.ToDateTime(), fi.Name));
        }
        finally
        {
            f.GoClose();
        }
    }

    // fs.FS's Open; any failure is PocketBase's ErrFileNotFound
    static GoFile OpenOrNotFound(IGoFS fsys, string name)
    {
        try
        {
            return fsys.Open(name);
        }
        catch (Exception ex) when (ex is not (GoPanicException or OperationCanceledException or JsException))
        {
            throw ApiException.NotFound("File not found.");
        }
    }

    // ---- e.bindBody ---------------------------------------------------------------------------------------------

    /// <summary>
    /// PocketBase's Event.BindBody into a DynamicModel (or a record): JSON decoded as json v2 decodes it with
    /// case-insensitive names (then the body is rewound), a form's values as router.UnmarshalRequestData sets them.
    /// An empty body binds nothing; another Content-Type is "Unsupported Content-Type.".
    /// </summary>
    public static void BindBody(JsCall c, RequestEvent e)
    {
        var vm = c.Vm;
        var arg = c[0];
        var dst = JsConvert.Export(vm, arg);
        if (dst is IJsProxy proxy) dst = proxy.Target;
        var hostTarget = vm.GetHost(arg);
        if (hostTarget is DbxStruct or Rec) dst = hostTarget;
        else if (hostTarget is IJsProxy { Target: Rec rec }) dst = rec;
        var request = e.Request;
        if (request.ContentLength == 0 || (request.ContentLength is null && e.HttpContext.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpRequestBodyDetectionFeature>()?.CanHaveBody == false)) return;
        var ct = First(request.Headers.ContentType);
        if (ct.StartsWith("application/json", StringComparison.Ordinal))
        {
            var model = dst is DbxStruct or Rec;
            if (!model && !UtilBinds.IsModel(dst))
                throw new GoNetError("json: cannot unmarshal" + (dst is null ? "" : " into Go " + GoTypes.NameOf(dst, deref: false)) +
                    ": value must be passed as a non-nil pointer reference");
            var body = e.GoBody();
            try
            {
                var text = CoreBinds.WaitFor(body.ReadAllAsync(e.HttpContext.RequestAborted));
                if (model) DecodeText(dst!, text, whole: false);
                else // a list (arrayOf), a nullString() and the like, a collection, the settings
                    try { using var doc = Payload.ParseFirstValue(text); UtilBinds.UnmarshalJson(vm, doc.RootElement, dst, exact: false); }
                    catch (BodyLoadException ex) { throw new GoNetError(GoStr.FromText(ex.Broken?.Error ?? ex.Message)); }
            }
            catch (ApiException ex)
            {
                throw new BodyReadException(ct, ex);
            }
            body.Reread();
            return;
        }
        Exception? err;
        if (ct.StartsWith("multipart/form-data", StringComparison.Ordinal)) err = ParseMultipartForm(e);
        else if (ct.StartsWith("application/x-www-form-urlencoded", StringComparison.Ordinal)) err = ParseForm(e);
        else if (ct.StartsWith("text/xml", StringComparison.Ordinal) || ct.StartsWith("application/xml", StringComparison.Ordinal))
        {
            XmlBinds.Decode(CoreBinds.WaitFor(e.GoBody().ReadAllAsync(e.HttpContext.RequestAborted)), dst);
            return;
        }
        else throw ApiException.Create(400, "Unsupported Content-Type");
        if (err is not null) throw err;
        UnmarshalRequestData(Forms(e).Form!.Values, dst);
    }

    /// <summary>
    /// json v2's decoding of a text (<paramref name="whole"/>: json.Unmarshal, with exact names): a struct gets the
    /// members before a mistake, and the first error in the text is the one thrown.
    /// </summary>
    static void DecodeText(object dst, byte[] text, bool whole)
    {
        JsonDocument doc;
        try
        {
            doc = Payload.ParseFirstValue(text, whole);
        }
        catch (BodyLoadException ex)
        {
            if (dst is DbxStruct s && ex.Broken is { Prefix: { } prefix, Open: var open })
            {
                using var read = Json.Parse(prefix);
                DecodeStruct(s, read.RootElement, "", exact: whole, open: open);
            }
            // a record has an UnmarshalJSON, which gets the whole value: only its syntax counts
            throw new GoNetError(GoStr.FromText(ex.Broken?.Error ?? ex.Message));
        }
        using (doc) DecodeJson(dst, doc.RootElement, exact: whole, Payload.Offset(text));
    }

    internal static void DecodeJson(object dst, JsonElement root, bool exact, int offset = 0)
    {
        switch (dst)
        {
            case DbxStruct s:
                DecodeStruct(s, root, "", exact, offset);
                break;
            case Rec r:
                if (root.ValueKind == JsonValueKind.Null) return;
                if (GoCast.Plain(root) is not Dictionary<string, object?> map)
                    throw new GoNetError("json: cannot unmarshal JSON " + GoShape.KindName(root.ValueKind) + " into Go map[string]interface {}");
                r.Load(map);
                break;
        }
    }

    // json v2 into a struct: members in order, each matched to a field (exactly, or folded with case-insensitive
    // names), decoded or refused with Go's error; the fields before an error keep what they got.
    static void DecodeStruct(DbxStruct s, JsonElement e, string pointer, bool exact, int offset = 0, int open = 0)
    {
        if (e.ValueKind == JsonValueKind.Null)
        {
            for (var i = 0; i < s.Values.Length; i++) s.Values[i] = s.Shape.Fields[i].Type.Zero();
            return;
        }
        if (e.ValueKind != JsonValueKind.Object)
            throw new GoNetError("json: cannot unmarshal JSON " + GoShape.KindName(e.ValueKind) + " into Go " + GoJsonText.TypeName(s.Shape.Type.Name) + GoJsonText.Within(pointer)
                + (pointer.Length == 0 && offset > 0 ? " after offset " + offset.ToString(CultureInfo.InvariantCulture) : ""));
        var fields = s.Shape.Fields;
        var taken = new bool[fields.Length];
        var left = open > 1 ? e.GetPropertyCount() : 0;
        foreach (var p in e.EnumerateObject())
        {
            var unfinished = --left == 0 ? open - 1 : 0;
            var i = FieldIndex(fields, p.Name, exact);
            if (i < 0) continue;
            var at = pointer + "/" + GoShape.Escape(p.Name);
            if (taken[i]) throw new GoNetError(GoStr.FromText("jsontext: duplicate object member name " + Payload.GoQuote(p.Name) + GoJsonText.Within(pointer)));
            taken[i] = true;
            if (ShapeOf(fields[i].Type).CheckAt(p.Value, at, exact, unfinished) is { } error) throw new GoNetError(GoStr.FromText(error));
            if (unfinished > 0) continue;
            s.Values[i] = Convert(fields[i].Type, p.Value, s.Values[i], at, exact);
        }
    }

    static int FieldIndex(DbxField[] fields, string name, bool exact)
    {
        for (var i = 0; i < fields.Length; i++)
            if (fields[i].Key == name) return i;
        if (exact) return -1;
        var folded = Payload.Fold(name);
        for (var i = 0; i < fields.Length; i++)
            if (Payload.Fold(fields[i].Key) == folded) return i;
        return -1;
    }

    /// <summary>
    /// json.Unmarshal into what <c>arrayOf</c> gives: the slice's elements replaced, with those before a mistake kept and
    /// Go's error.
    /// </summary>
    internal static void DecodeSlice(GoSlice slice, JsonElement json, bool exact = true)
    {
        var shape = ShapeOf(slice.Elem);
        if (json.ValueKind != JsonValueKind.Array)
            throw new GoError("json: cannot unmarshal JSON " + GoShape.KindName(json.ValueKind) + " into Go " + GoJsonText.TypeName("[]" + slice.Elem.Name));
        slice.Items.Clear();
        foreach (var item in json.EnumerateArray())
        {
            var at = "/" + slice.Items.Count.ToString(CultureInfo.InvariantCulture);
            var error = shape.CheckAt(item, at, exactNames: exact);
            slice.Items.Add(error is null ? Convert(slice.Elem, item, null, at, exact)
                : slice.Elem is { Kind: GoKind.Ptr, Elem: { Kind: GoKind.Struct, Shape: { } made } } ? DbxStruct.Zero(made)
                : slice.Elem.Zero());
            if (error is not null) throw new GoError(error);
        }
    }

    /// <summary>json.Unmarshal into what a null helper such as <c>nullString()</c> gives.</summary>
    internal static void DecodePointer(GoPtr pointer, JsonElement json)
    {
        if (ShapeOf(pointer.Elem).Check(json, exactNames: true) is { } error) throw new GoError(error);
        pointer.Value = Convert(pointer.Elem, json, pointer.Value, "", exact: true);
    }

    static readonly GoShape TimeShape = GoShape.Custom("time.Time", v =>
    {
        if (v.ValueKind != JsonValueKind.String) return v.ValueKind == JsonValueKind.Null ? null : "";
        try
        {
            TimeBinds.ParseStrict(Encoding.UTF8.GetBytes(v.GetString()!));
            return null;
        }
        catch (GoNetError e)
        {
            return e.Message;
        }
    });

    // The Go type's decoding checks (Go's error texts)
    static GoShape ShapeOf(DbxType t) => t.Kind switch
    {
        GoKind.String => GoShape.String,
        GoKind.Int64 => GoShape.Int64,
        GoKind.Float64 => GoShape.Float64,
        GoKind.Bool => GoShape.Bool,
        GoKind.DateTime => GoShape.String, // its UnmarshalJSON reads a string; a text that is no date is the zero time
        GoKind.Time => TimeShape,
        GoKind.GeoPoint => GeoPoint.Shape,
        GoKind.Map => GoShape.MapAny,
        GoKind.JsonMap => GoShape.Map(GoShape.Any, t.Name),
        GoKind.JsonArray => GoShape.Slice(GoShape.Any, t.Name),
        GoKind.Slice when t.Elem is { } el => GoShape.Slice(ShapeOf(el), t.Name),
        GoKind.Ptr when t.Elem is { } el => ShapeOf(el),
        GoKind.Struct when t.Shape is { } sh => GoShape.Struct(t.Name, [.. sh.Fields.Select(f => (f.Key, ShapeOf(f.Type)))]),
        _ => GoShape.Any,
    };

    static object? Convert(DbxType t, JsonElement v, object? existing, string pointer, bool exact)
    {
        if (v.ValueKind == JsonValueKind.Null) return t.Zero();
        switch (t.Kind)
        {
            case GoKind.String: return v.GetString();
            case GoKind.Int64: return v.GetInt64();
            case GoKind.Float64: return v.GetDouble();
            case GoKind.Bool: return v.GetBoolean();
            case GoKind.DateTime: return GoDate.ParseDateTime(v.GetString());
            case GoKind.GeoPoint: return (existing is GeoPoint point ? point : default).With(v);
            case GoKind.Time: return TimeBinds.ParseStrict(Encoding.UTF8.GetBytes(v.GetString()!));
            case GoKind.Map:
            case GoKind.JsonMap:
                var map = (existing as Dictionary<string, object?>) ?? (existing as GoJsonMap)?.Map ?? new Dictionary<string, object?>(StringComparer.Ordinal);
                foreach (var p in v.EnumerateObject()) map[p.Name] = GoCast.Plain(p.Value);
                return t.Kind == GoKind.JsonMap ? new GoJsonMap(map) : map;
            case GoKind.JsonArray:
                return new GoJsonArray([.. v.EnumerateArray().Select(x => GoCast.Plain(x))]);
            case GoKind.Slice when t.Elem is { } el:
                var items = new List<object?>();
                var index = 0;
                foreach (var item in v.EnumerateArray())
                    items.Add(Convert(el, item, null, pointer + "/" + (index++).ToString(CultureInfo.InvariantCulture), exact));
                if (t == DbxType.AnySlice || el.Kind == GoKind.Interface) return items;
                var slice = new GoSlice(el) { Items = items };
                return slice;
            case GoKind.Ptr when t.Elem is { } el:
                var inner = Convert(el, v, existing is GoPtr gp ? gp.Value : null, pointer, exact);
                return el.Kind is GoKind.Struct or GoKind.Slice ? inner : new GoPtr(el, inner);
            case GoKind.Struct:
                var s = existing as DbxStruct ?? DbxStruct.Zero(t.Shape!);
                DecodeStruct(s, v, pointer, exact);
                return s;
            default:
                return GoCast.Plain(v);
        }
    }

    // router.UnmarshalRequestData into a struct (the "form" tags, which a DynamicModel's fields have as their keys),
    // then each @jsonPayload decoded over it
    static void UnmarshalRequestData(Dictionary<string, List<string>> data, object? dst)
    {
        if (data.Count == 0) return;
        switch (dst)
        {
            case DbxStruct s:
                UnmarshalStruct(data, s, "");
                break;
            case Rec:
                break; // a record's fields are unexported: only @jsonPayload reaches it
            default:
                throw new GoNetError(dst is GoSlice ? "dst must be a map[string]any or struct" : "dst must be a pointer");
        }
        if (data.TryGetValue("@jsonPayload", out var payloads))
            foreach (var payload in payloads) DecodeText(dst!, Encoding.UTF8.GetBytes(payload), whole: true);
    }

    static void UnmarshalStruct(Dictionary<string, List<string>> data, DbxStruct s, string prefix)
    {
        var fields = s.Shape.Fields;
        for (var i = 0; i < fields.Length; i++)
        {
            var field = fields[i];
            var ft = field.Type;
            Action<object?> set = x => s.Values[i] = x;
            if (ft.Kind == GoKind.Ptr && ft.Elem is not null)
            {
                ft = ft.Elem;
                // as Go does, a pointer is made for every field, sent or not
                if (ft.Kind is GoKind.Struct or GoKind.Slice) s.Values[i] ??= ft.Zero();
                else
                {
                    var pointer = s.Values[i] as GoPtr ?? new GoPtr(ft, ft.Zero());
                    s.Values[i] = pointer;
                    set = x => pointer.Value = x;
                }
            }
            var isList = ft.Kind == GoKind.JsonArray;
            var isSlice = ft.Kind is GoKind.Slice or GoKind.JsonArray;
            if (isSlice) ft = ft.Elem ?? DbxType.Interface;
            var name = field.Key;
            if (prefix.Length > 0) name = prefix + "." + name;
            if (ft.Kind == GoKind.Time)
            {
                if (!data.TryGetValue(name, out var tv) || tv.Count == 0) continue;
                // TextUnmarshaler
                if (isSlice) set(tv.ConvertAll(x => (object?)TimeBinds.ParseText(x)));
                else set(TimeBinds.ParseText(tv[0]));
                continue;
            }
            if (ft.Kind == GoKind.DateTime)
            {
                // no TextUnmarshaler but a struct, whose only field Go can't see: a form can't set it, and its name becomes the
                // prefix of the fields after it, as below
                if (!isSlice) prefix = field.Key;
                continue;
            }
            if (ft.Kind is not (GoKind.Struct or GoKind.GeoPoint))
            {
                if (!data.TryGetValue(name, out var values) || values.Count == 0) continue;
                if (isSlice)
                {
                    var list = new List<object?>(values.Count);
                    foreach (var v in values) list.Add(SetRegular(ft, v));
                    set(isList ? new GoJsonArray(list)
                        : field.Type == DbxType.AnySlice || ft.Kind == GoKind.Interface ? list
                        : new GoSlice(ft) { Items = list });
                }
                else set(SetRegular(ft, values[0]));
                continue;
            }
            if (isSlice) continue;
            if (ft.Kind == GoKind.GeoPoint)
            {
                prefix = field.Key;
                var point = (GeoPoint)s.Values[i]!;
                if (data.TryGetValue(prefix + ".lon", out var lon) && lon.Count > 0) point = point with { Lon = (double)SetRegular(DbxType.Float64, lon[0])! };
                if (data.TryGetValue(prefix + ".lat", out var lat) && lat.Count > 0) point = point with { Lat = (double)SetRegular(DbxType.Float64, lat[0])! };
                set(point);
                continue;
            }
            // as Go does, the struct's tag becomes the prefix of the fields after it too
            prefix = field.Key;
            var nested = s.Values[i] as DbxStruct ?? DbxStruct.Zero(ft.Shape!);
            s.Values[i] = nested;
            UnmarshalStruct(data, nested, prefix);
        }
    }

    // router's setRegularReflectedValue
    static object? SetRegular(DbxType t, string value)
    {
        switch (t.Kind)
        {
            case GoKind.String:
                return value;
            case GoKind.Bool:
                if (value.Length == 0) value = "f";
                return GoCast.ParseBool(value) ?? throw new GoNetError("strconv.ParseBool: parsing " + Payload.GoQuote(value) + ": invalid syntax");
            case GoKind.Int64:
                return GoShape.ParseFormInt(value, out var n) is { } error ? throw new GoNetError(error) : n;
            case GoKind.Float64:
                if (value.Length == 0) value = "0";
                var d = GoCast.ParseFloat(value, out var outOfRange);
                if (d is null || outOfRange)
                    throw new GoNetError("strconv.ParseFloat: parsing " + Payload.GoQuote(value) + (outOfRange ? ": value out of range" : ": invalid syntax"));
                return d.Value;
            case GoKind.Interface:
                return Payload.InferValue(value);
            default:
                throw new GoNetError("unknown value type " + t.KindName);
        }
    }
}

/// <summary>
/// encoding/xml's Encoder.Encode for what a script can pass (goja's exports): strings, numbers and booleans as an
/// element named after their Go type, slices element by element, nil as nothing; a map, a []byte or an anonymous struct
/// (a DynamicModel) can't be written ("xml: unsupported type: ...").
/// </summary>
internal static class GoXml
{
    // Go's encoder recurses without a limit, so a list that holds itself ends the whole process there; here it is an error.
    const int MaxDepth = 10_000;

    public static string? Marshal(StringBuilder sb, object? root)
    {
        var stack = new Stack<(object? Value, int Depth)>();
        stack.Push((root, 0));
        while (stack.Count > 0)
        {
            var (v, depth) = stack.Pop();
            if (depth > MaxDepth) return "xml: exceeded max depth";
            if (v is IJsProxy p) v = p.Target;
            switch (v)
            {
                case null:
                    continue;
                case List<object?> list:
                    for (var i = list.Count - 1; i >= 0; i--) stack.Push((list[i], depth + 1));
                    continue;
                case GoSlice slice:
                    for (var i = slice.Items.Count - 1; i >= 0; i--) stack.Push((slice.Items[i], depth + 1));
                    continue;
                case GoPtr ptr:
                    stack.Push((ptr.Value, depth + 1));
                    continue;
                case string s:
                    Element(sb, "string", s);
                    continue;
                case long n:
                    Element(sb, "int64", n.ToString(CultureInfo.InvariantCulture));
                    continue;
                case double d:
                    Element(sb, "float64", GoStrconv.FormatFloat(d, 'g', -1, 64));
                    continue;
                case bool b:
                    Element(sb, "bool", b ? "true" : "false");
                    continue;
                case DateTime dt:
                    Element(sb, "Time", GoTime.From(dt).Format("2006-01-02T15:04:05.999999999Z07:00"));
                    continue;
                case GoTime t:
                    Element(sb, "Time", t.Format("2006-01-02T15:04:05.999999999Z07:00"));
                    continue;
                default:
                    return "xml: unsupported type: " + GoTypes.NameOf(v, deref: true);
            }
        }
        return null;
    }

    static void Element(StringBuilder sb, string name, string text)
    {
        sb.Append('<').Append(name).Append('>');
        Escape(sb, text);
        sb.Append("</").Append(name).Append('>');
    }

    // xml's EscapeString: the five XML characters, tab and line breaks as references, and characters outside XML's
    // range as U+FFFD
    static void Escape(StringBuilder sb, string s)
    {
        for (var i = 0; i < s.Length; i++)
        {
            var ch = s[i];
            switch (ch)
            {
                case '"': sb.Append("&#34;"); continue;
                case '\'': sb.Append("&#39;"); continue;
                case '&': sb.Append("&amp;"); continue;
                case '<': sb.Append("&lt;"); continue;
                case '>': sb.Append("&gt;"); continue;
                case '\t': sb.Append("&#x9;"); continue;
                case '\n': sb.Append("&#xA;"); continue;
                case '\r': sb.Append("&#xD;"); continue;
            }
            if (char.IsHighSurrogate(ch) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]))
            {
                sb.Append(ch).Append(s[++i]);
                continue;
            }
            var inRange = ch is >= (char)0x20 and <= (char)0xD7FF or >= (char)0xE000 and <= (char)0xFFFD;
            sb.Append(inRange ? ch : '\uFFFD');
        }
    }
}
