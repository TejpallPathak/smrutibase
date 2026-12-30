using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;

namespace SmrutiBase;

/// <summary>
/// One HTTP request as the router's middlewares and actions see it: PocketBase's <c>core.RequestEvent</c> with its
/// embedded <c>router.Event</c>. Its state (the auth record, the store, the parsed body) lives with the request, so the
/// events built from it (<see cref="RecordRequestEvent"/> and the rest) share it.
/// </summary>
public class RequestEvent : HookEvent
{
    internal const string StateKey = "sb.request";

    private readonly RequestState _state;
    private Func<RequestEvent, Task>[]? _chain;
    private int _index;

    internal RequestEvent(SmrutiApp app, HttpContext ctx)
    {
        App = app;
        HttpContext = ctx;
        _state = ctx.Items.TryGetValue(StateKey, out var s) && s is RequestState found ? found : new RequestState();
        ctx.Items[StateKey] = _state;
    }

    /// <summary>A new event for the same request (the base of the record, collection and other request events).</summary>
    private protected RequestEvent(RequestEvent request)
    {
        ArgumentNullException.ThrowIfNull(request);
        App = request.App;
        HttpContext = request.HttpContext;
        _state = request._state;
    }

    public SmrutiApp App { get; }

    public HttpContext HttpContext { get; }

    public HttpRequest Request => HttpContext.Request;

    public HttpResponse Response => HttpContext.Response;

    /// <summary>The signed-in record, or null for a guest. A middleware can set it, as PocketBase's loadAuthToken does.</summary>
    public Rec? Auth
    {
        get => Req.Auth(HttpContext)?.Record;
        set
        {
            if (value is null) HttpContext.Items.Remove(Req.AuthKey);
            else HttpContext.Items[Req.AuthKey] = new AuthInfo(value.Collection, value);
        }
    }

    /// <summary>A path parameter of the matched route ("" when missing), like Go's <c>Request.PathValue</c>.</summary>
    public string PathValue(string name) => Request.RouteValues.TryGetValue(name, out var v) ? v as string ?? "" : "";

    /// <summary>True when the request is signed in as a superuser.</summary>
    public bool HasSuperuserAuth() => Req.Auth(HttpContext)?.IsSuperuser == true;

    /// <summary>The client's IP, read from the trusted proxy headers in the settings, else the connection's address.</summary>
    public string RealIp() => App.State.Settings.RealIp(HttpContext);

    /// <summary>The connection's IP address.</summary>
    public string RemoteIp() => SettingsStore.RemoteIp(HttpContext);

    public bool IsTls() => Request.IsHttps;

    // PocketBase's activity logger stores when the request started under this key (a time.Time); SmrutiBase keeps it
    // in the request state and shows it here, so a request doesn't pay for a store it may never use.
    internal const string ExecStartKey = "__execStart";

    /// <summary>A value from the request's store (null when missing).</summary>
    public object? Get(string key)
    {
        if (_state.Store is { } s && s.TryGetValue(key, out var v)) return v;
        return key == ExecStartKey && _state.ExecStart is { } started ? started : null;
    }

    /// <summary>Stores a value for the rest of the request (middlewares use it to pass data to later handlers).</summary>
    public void Set(string key, object? value) => (_state.Store ??= new Dictionary<string, object?>(StringComparer.Ordinal))[key] = value;

    /// <summary>A copy of the whole store.</summary>
    public Dictionary<string, object?> GetAll()
    {
        var all = _state.Store is { } s ? new Dictionary<string, object?>(s, StringComparer.Ordinal) : new Dictionary<string, object?>(StringComparer.Ordinal);
        if (_state.ExecStart is { } started) all.TryAdd(ExecStartKey, started);
        return all;
    }

    /// <summary>Sets every value of <paramref name="values"/> in the store.</summary>
    public void SetAll(IEnumerable<KeyValuePair<string, object?>> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        foreach (var (k, v) in values) Set(k, v);
    }

    /// <summary>True once a response has been written.</summary>
    public bool Written => _state.Written || Response.HasStarted;

    /// <summary>
    /// The written status code, or 0 when nothing has been written yet. As in PocketBase it stays 0 when the answer
    /// began with a <see cref="Flush"/>: the client gets 200, but no status was ever recorded.
    /// </summary>
    public int Status => Written && !_state.FlushedFirst ? Response.StatusCode : 0;

    /// <summary>
    /// The request data that rules see as <c>@request.*</c> (PocketBase's <c>RequestInfo</c>): query, headers, the
    /// parsed body, the auth record, the method and the context. The body is read once and kept for the request; a
    /// body that can't be read throws <see cref="BodyLoadException"/> (a plain 400 unless the handler catches it).
    /// </summary>
    public async Task<RequestInfo> RequestInfoAsync()
    {
        if (_state.Info is null)
        {
            var payload = await ReadPayloadAsync();
            return _state.Info ??= RequestInfo.From(HttpContext, payload.BindMap());
        }
        // Cached, with the current auth and context (a middleware may have changed them), as PocketBase refreshes them.
        var auth = Req.Auth(HttpContext);
        var context = Req.Context(HttpContext);
        if (!ReferenceEquals(_state.Info.Auth, auth) || _state.Info.Context != context) _state.Info = _state.Info with { Auth = auth, Context = context };
        return _state.Info;
    }

    /// <summary>The parsed body (JSON, form or multipart), read once for the request within its body limit.</summary>
    internal Task<Payload> ReadPayloadAsync() => Payload.ReadAsync(HttpContext);

    /// <summary>
    /// The body as PocketBase's routes read it (<see cref="GoRequestBody"/>), made on first use. Before anything read
    /// the body it wraps the network body and becomes the request's body; after the server read it, it is what Go's
    /// readers would have left: the JSON body rewound by RequestInfo, or nothing.
    /// </summary>
    internal GoRequestBody GoBody()
    {
        if (_state.GoBody is { } body) return body;
        var limit = _state.BodyLimit is > 0 ? _state.BodyLimit : null;
        if (_state.Payload is { } payload) body = GoRequestBody.After(payload.RawJson(), limit);
        else if (HttpContext.Features.Get<Microsoft.AspNetCore.Http.Features.IFormFeature>()?.Form is not null) body = GoRequestBody.After(null, limit);
        else
        {
            var request = HttpContext.Request;
            var empty = request.ContentLength == 0 || HttpContext.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpRequestBodyDetectionFeature>()?.CanHaveBody == false;
            // it counts the limit itself, and starts it again on a reread
            var net = request.Body is LimitedBody { Used: false } limited ? limited.Inner : request.Body;
            body = new GoRequestBody(net, empty ? 0 : request.ContentLength, limit);
            request.Body = body;
        }
        return _state.GoBody = body;
    }

    /// <summary>
    /// PocketBase's FindUploadedFiles: the files of a multipart body's <paramref name="key"/>, as files to upload.
    /// Go's errors: a body that isn't multipart/form-data (net/http's ErrNotMultipart and ErrMissingBoundary) and
    /// no file under the key (ErrMissingFile, "http: no such file").
    /// </summary>
    internal async Task<List<FileUpload>> FindUploadedFilesAsync(string key)
    {
        var forms = GoRequestForm.Of(HttpContext);
        if (forms.Multipart is null && await forms.ParseMultipartFormAsync() is { } error) throw error;
        if (!forms.Multipart!.File.TryGetValue(key, out var files) || files.Count == 0) throw new GoHttp.GoNetError("http: no such file");
        var result = new List<FileUpload>(files.Count);
        foreach (var file in files) result.Add(FileUpload.FromMultipart(new GoFileHeader(file.Content, file.Filename, file.Size)));
        return result;
    }

    /// <summary>Writes <paramref name="data"/> as JSON. For a 2xx answer, <c>?fields=</c> picks the fields to keep.</summary>
    public Task Json(int status, JsonNode? data) =>
        Json(status, w => { if (data is null) w.WriteNullValue(); else data.WriteTo(w); });

    /// <summary>Writes <paramref name="data"/> as JSON with source-generated metadata (Native AOT safe).</summary>
    public Task Json<T>(int status, T data, JsonTypeInfo<T> typeInfo) =>
        Json(status, w => JsonSerializer.Serialize(w, data, typeInfo));

    /// <summary>Writes the JSON that <paramref name="write"/> produces. For a 2xx answer, <c>?fields=</c> picks the fields to keep.</summary>
    public Task Json(int status, Action<Utf8JsonWriter> write)
    {
        ArgumentNullException.ThrowIfNull(write);
        var picker = status is >= 200 and <= 299 ? Picker.FromQuery(Request.Query) : null;
        var buffer = new ArrayBufferWriter<byte>(512);
        using (var w = new Utf8JsonWriter(buffer, GoJsonEncoder.Options)) write(w);
        if (picker is not null)
        {
            var picked = new ArrayBufferWriter<byte>(512);
            try
            {
                using (var w = new Utf8JsonWriter(picked, GoJsonEncoder.Options)) picker.Write(w, buffer.WrittenSpan);
                buffer = picked;
            }
            catch (PickerDataException) { } // the whole value, as PocketBase answers
        }
        SetHeaderIfEmpty("Content-Type", "application/json");
        return WriteBody(status, buffer.WrittenMemory);
    }

    /// <summary>Writes plain text (<c>text/plain; charset=utf-8</c> unless a Content-Type is already set).</summary>
    public Task String(int status, string data)
    {
        SetHeaderIfEmpty("Content-Type", "text/plain; charset=utf-8");
        return WriteBody(status, Encoding.UTF8.GetBytes(data ?? ""));
    }

    /// <summary>Writes HTML (<c>text/html; charset=utf-8</c> unless a Content-Type is already set).</summary>
    public Task Html(int status, string data)
    {
        SetHeaderIfEmpty("Content-Type", "text/html; charset=utf-8");
        return WriteBody(status, Encoding.UTF8.GetBytes(data ?? ""));
    }

    /// <summary>Writes bytes with the given Content-Type.</summary>
    public Task Blob(int status, string contentType, ReadOnlyMemory<byte> data)
    {
        SetHeaderIfEmpty("Content-Type", contentType);
        return WriteBody(status, data);
    }

    /// <summary>
    /// Copies <paramref name="data"/> to the response with the given Content-Type (set even when empty, as Go sets
    /// it). Like Go's server, which holds the first 2 KB of an answer, a body that ends within them is sent with its
    /// length; a longer one is sent as it is read.
    /// </summary>
    public async Task Stream(int status, string contentType, Stream data)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (!Response.HasStarted) Response.Headers.ContentType = contentType;
        MarkWritten(status);
        var ct = HttpContext.RequestAborted;
        var head = new byte[GoBufferSize];
        var n = 0;
        while (n < head.Length)
        {
            var read = await data.ReadAsync(head.AsMemory(n), ct);
            if (read == 0) break;
            n += read;
        }
        if (n < head.Length && !Response.HasStarted)
        {
            await WriteBody(status, head.AsMemory(0, n));
            return;
        }
        await SendPendingAsync();
        await Response.Body.WriteAsync(head.AsMemory(0, n), ct);
        await data.CopyToAsync(Response.Body, ct);
    }

    // Go's http server buffers this much of an answer before it starts chunking (bufferBeforeChunkingSize).
    private const int GoBufferSize = 2048;

    /// <summary>Writes only a status code (for example 204).</summary>
    public Task NoContent(int status)
    {
        MarkWritten(status);
        return Task.CompletedTask;
    }

    /// <summary>Redirects to <paramref name="url"/>; the status must be 3xx ("Invalid redirect status code." otherwise).</summary>
    public Task Redirect(int status, string url)
    {
        if (status is < 300 or > 399) throw new ApiException(500, "Invalid redirect status code.");
        if (!Response.HasStarted) Response.Headers.Location = HeaderValue(url);
        MarkWritten(status);
        return Task.CompletedTask;
    }

    /// <summary>Flushes what has been written so far (server-sent events, for example).</summary>
    public async Task Flush()
    {
        if (!Written) _state.FlushedFirst = true;
        _state.Written = true;
        await SendPendingAsync();
        await Response.Body.FlushAsync(HttpContext.RequestAborted);
    }

    /// <summary>
    /// Writes <paramref name="data"/> as Go's server holds a small answer it hasn't sent yet: with the status and
    /// Content-Type, but without a length, so whatever the route writes next is added after it (e.xml's header before
    /// its encoding error, for example). What is still held when the route ends goes out with its length.
    /// </summary>
    internal Task WriteHeld(int status, string contentType, ReadOnlyMemory<byte> data)
    {
        SetHeaderIfEmpty("Content-Type", contentType);
        MarkWritten(status);
        if (Response.HasStarted) return NoBody ? Task.CompletedTask : Response.Body.WriteAsync(data, HttpContext.RequestAborted).AsTask();
        _state.Held = [.. _state.Held ?? [], .. data.Span];
        return Task.CompletedTask;
    }

    /// <summary>
    /// Writes raw bytes after what the route wrote before (Go's ResponseWriter.Write): the first ones decide a missing
    /// Content-Type, and an answer of up to 2 KB is held until the route ends, so it goes out with its length.
    /// </summary>
    internal async Task WriteRaw(ReadOnlyMemory<byte> data)
    {
        MarkWritten(200);
        if (!Response.HasStarted && !data.IsEmpty && Response.ContentLength is null)
        {
            if (string.IsNullOrEmpty(Response.Headers.ContentEncoding)) SetHeaderIfEmpty("Content-Type", GoSniff.DetectContentType(data.Span));
            if ((_state.Held?.Length ?? 0) + data.Length <= GoBufferSize)
            {
                _state.Held = [.. _state.Held ?? [], .. data.Span];
                return;
            }
        }
        await SendPendingAsync();
        if (!NoBody) await Response.Body.WriteAsync(data, HttpContext.RequestAborted);
    }

    // Sends the held bytes without a length: the answer goes on after them.
    private async Task SendPendingAsync()
    {
        if (_state.Held is not { } held) return;
        _state.Held = null;
        if (!NoBody) await Response.Body.WriteAsync(held, HttpContext.RequestAborted);
    }

    /// <summary>The route has ended: held bytes go out with their length, as Go sends a small answer.</summary>
    internal Task CompleteAsync()
    {
        if (_state.Held is null) return Task.CompletedTask;
        return WriteBody(Response.StatusCode, ReadOnlyMemory<byte>.Empty);
    }

    // PocketBase's error helpers, for handlers that prefer them to the ApiException factories.
    public ApiException BadRequestError(string message = "", IReadOnlyDictionary<string, FieldError>? data = null) => ApiException.Create(400, message, data);
    public ApiException NotFoundError(string message = "") => ApiException.Create(404, message);
    public ApiException ForbiddenError(string message = "") => ApiException.Create(403, message);
    public ApiException UnauthorizedError(string message = "") => ApiException.Create(401, message);
    public ApiException TooManyRequestsError(string message = "") => ApiException.Create(429, message);
    public ApiException InternalServerError(string message = "") => ApiException.Create(500, message);

    // Like Go's ResponseWriter, a header set after the response has started is ignored.
    private void SetHeaderIfEmpty(string name, string value)
    {
        if (!Response.HasStarted && string.IsNullOrEmpty(Response.Headers[name])) Response.Headers[name] = value;
    }

    // The first body goes out with its length. A later body (a second answer in the same request) is appended, as Go
    // appends it, unless the first one was sent with a Content-Length, which the extra bytes can't exceed: then it is
    // dropped (Go buffers small answers and sets the length at the end, so it can append there).
    private Task WriteBody(int status, ReadOnlyMemory<byte> body)
    {
        MarkWritten(status);
        if (_state.Held is { } held && !Response.HasStarted)
        {
            _state.Held = null;
            Announce(held.Length + body.Length);
            return NoBody ? Task.CompletedTask : WriteBoth(held, body);
        }
        if (!Response.HasStarted) Announce(body.Length);
        else if (Response.ContentLength is not null) return Task.CompletedTask;
        return NoBody ? Task.CompletedTask : HeldAnswer.WriteAsync(Response, body, HttpContext.RequestAborted);
    }

    private async Task WriteBoth(byte[] first, ReadOnlyMemory<byte> second)
    {
        await HeldAnswer.WriteAsync(Response, first, HttpContext.RequestAborted);
        if (!second.IsEmpty) await HeldAnswer.WriteAsync(Response, second, HttpContext.RequestAborted);
    }

    // 205 too: .NET refuses to send one there
    private bool NoBodyStatus => _state.NoBody || Response.StatusCode is 204 or 205 or 304 or (>= 100 and < 200);

    // The request or the status allows no body: what a route writes is dropped, as Go's server drops it.
    private bool NoBody => HttpMethods.IsHead(Request.Method) || NoBodyStatus;

    // The headers that say how long the body is: none for a 204, and a 304 has no Content-Type either. An answer to HEAD says what
    // the one to GET would.
    private void Announce(long length)
    {
        if (NoBodyStatus)
        {
            Response.Headers.ContentLength = null;
            if (Response.StatusCode == 304) Response.Headers.Remove("Content-Type");
            return;
        }
        Response.ContentLength = length;
        if (length > 0 && HttpMethods.IsHead(Request.Method) && HttpContext.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpResponseBodyFeature>() is GzipBody gzip) gzip.Announce();
    }

    /// <summary>
    /// A header's value as Go's server sends it: a line break is a space, so that a value can't add a header of its own, and no
    /// space is at either end. Other control characters, which Go sends and .NET refuses, are spaces too.
    /// </summary>
    internal static string HeaderValue(string value)
    {
        value ??= "";
        if (value.AsSpan().IndexOfAnyInRange('\0', '\u001f') < 0 && !value.Contains('\u007f')) return value.Trim(' ');
        return string.Create(value.Length, value, static (to, from) => { for (var i = 0; i < to.Length; i++) to[i] = from[i] is (< ' ' and not '\t') or '\u007f' ? ' ' : from[i]; }).Trim(' ', '\t');
    }

    private void MarkWritten(int status)
    {
        // Like Go's ResponseWriter: only the first status counts.
        if (Written) return;
        _state.Written = true;
        Response.StatusCode = Status200(status);
        _state.NoBody = status is < 100 or > 999;
    }

    // A status that HTTP doesn't have (e.json(0, ...)) makes Go's server give up on the answer: an empty 200 goes out.
    private static int Status200(int status) => status is < 100 or > 999 ? 200 : status;

    /// <summary>
    /// Writes the status code of the request in <paramref name="ctx"/>, for code that has only the HttpContext (an
    /// event's <see cref="NoContent"/> and the other writers do this themselves). Like Go's ResponseWriter, only the
    /// first status counts, and the request log reads it even when no body follows (a 204, a 304, a HEAD answer).
    /// </summary>
    internal static void WriteStatus(HttpContext ctx, int status)
    {
        if (ctx.Response.HasStarted) return;
        if (ctx.Items.TryGetValue(StateKey, out var s) && s is RequestState state)
        {
            if (state.Written) return;
            state.Written = true;
        }
        ctx.Response.StatusCode = Status200(status);
    }

    // ---- the route chain ----
    // Runs a route's middlewares and its action with an index instead of PocketBase's closures: the same order and the
    // same Next() semantics, without allocating per handler.

    internal Task RunChain(Func<RequestEvent, Task>[] chain)
    {
        _chain = chain;
        _index = 0;
        NextFunc = RunNext;
        return RunNext();
    }

    private Task RunNext()
    {
        var chain = _chain!;
        return _index < chain.Length ? chain[_index++](this) : Task.CompletedTask;
    }

    internal RequestState State => _state;
}

/// <summary>What a request carries between its middlewares and the events built from it.</summary>
internal sealed class RequestState
{
    public Dictionary<string, object?>? Store;
    /// <summary>When the activity logger started the request (the store's "__execStart", local time).</summary>
    public DateTime? ExecStart;
    public bool Written;
    /// <summary>Nothing more is sent: the route gave a status that HTTP doesn't have.</summary>
    public bool NoBody;
    public RequestInfo? Info;
    public Payload? Payload;
    /// <summary>The body as PocketBase's routes read it, once a script used it (<see cref="RequestEvent.GoBody"/>).</summary>
    public GoRequestBody? GoBody;
    /// <summary>Go's parsed forms of the request (r.Form, r.PostForm, r.MultipartForm).</summary>
    public GoRequestForm? Forms;
    /// <summary>The body limit set by the pbBodyLimit middleware (null: no limit).</summary>
    public long? BodyLimit;
    /// <summary>Bytes written but not sent yet (<see cref="RequestEvent.WriteHeld"/>).</summary>
    public byte[]? Held;
    /// <summary>The answer began with a flush, before any status was written.</summary>
    public bool FlushedFirst;
    /// <summary>Why the Authorization header's token was refused, when it was (the 401 comes after the middlewares).</summary>
    public string? TokenError;
    /// <summary>The matched route's pattern ("GET /api/health"), as Go's Request.Pattern; "" for a batch item.</summary>
    public string Pattern = "";
}

/// <summary>Fired when the server starts (PocketBase's <c>core.ServeEvent</c>): add routes and middlewares to <see cref="Router"/>.</summary>
public sealed class ServeEvent : HookEvent
{
    public required SmrutiApp App { get; init; }

    /// <summary>The router: add routes with <c>e.Router.Get(...)</c>, middlewares with <c>e.Router.Bind(...)</c>.</summary>
    public required Router Router { get; init; }

    /// <summary>The ASP.NET Core application the routes are served by (it starts listening once <c>e.Next()</c> runs).</summary>
    public required WebApplication Server { get; init; }

    /// <summary>
    /// What runs, in the background once the server listens, when there is no superuser yet (PocketBase's
    /// <c>ServeEvent.InstallerFunc</c>): it gets the app, the installer superuser (<see cref="SmrutiApp.DefaultInstallerEmail"/>)
    /// and the server's base address. <see cref="Apis.DefaultInstallerFunc"/> by default; set it to null to turn the
    /// installer off.
    /// </summary>
    public Func<SmrutiApp, Rec, string, Task>? InstallerFunc { get; set; } = Apis.DefaultInstallerFunc;

    /// <summary>What prints the start banner, given the server's base address (PocketBase's <c>ServeEvent.StartBannerFunc</c>); null: nothing.</summary>
    internal Action<string>? StartBannerFunc { get; set; }
}

/// <summary>A request about one record: view, create, update or delete (PocketBase's <c>core.RecordRequestEvent</c>).</summary>
public sealed class RecordRequestEvent : RequestEvent, IHookTagger
{
    internal RecordRequestEvent(RequestEvent request, Collection collection, Rec record) : base(request)
    {
        Collection = collection;
        Record = record;
    }

    public Collection Collection { get; set; }

    public Rec Record { get; set; }

    public IReadOnlyList<string> Tags => Collection.HookTags;
}

/// <summary>A records list request (PocketBase's <c>core.RecordsListRequestEvent</c>).</summary>
public sealed class RecordsListRequestEvent : RequestEvent, IHookTagger
{
    internal RecordsListRequestEvent(RequestEvent request, Collection collection, List<Rec> records, RecordsListResult result) : base(request)
    {
        Collection = collection;
        Records = records;
        Result = result;
    }

    public Collection Collection { get; set; }

    /// <summary>The found records (the same list as <c>Result.Items</c>).</summary>
    public List<Rec> Records { get; set; }

    /// <summary>The answer: the page numbers and the items.</summary>
    public RecordsListResult Result { get; set; }

    public IReadOnlyList<string> Tags => Collection.HookTags;
}

/// <summary>A page of a list answer (PocketBase's <c>search.Result</c>).</summary>
public sealed class RecordsListResult
{
    public int Page { get; set; }
    public int PerPage { get; set; }
    public long TotalItems { get; set; }
    public long TotalPages { get; set; }
    public required List<Rec> Items { get; set; }
}
