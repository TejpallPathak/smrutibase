using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Primitives;
using SmrutiBase.GoHttp;

namespace SmrutiBase;

/// <summary>Go's url.Values: each key's values in order.</summary>
internal sealed class GoUrlValues
{
    // url.go's defaultMaxParams
    private const int MaxParams = 10_000;

    public Dictionary<string, List<string>> Values { get; } = new(StringComparer.Ordinal);

    public void Add(string key, IEnumerable<string> values)
    {
        if (!Values.TryGetValue(key, out var list)) Values[key] = list = [];
        list.AddRange(values);
    }

    public void Add(GoUrlValues other)
    {
        foreach (var (key, list) in other.Values) Add(key, list);
    }

    /// <summary>
    /// Go's url.ParseQuery of a byte string (<see cref="GoStr"/>): a pair with ';' or a bad escape is left out and
    /// reported in <paramref name="error"/>, the others are kept.
    /// </summary>
    public static GoUrlValues ParseQuery(string query, out GoNetError? error)
    {
        error = null;
        var result = new GoUrlValues();
        if (query.AsSpan().Count('&') + 1 > MaxParams)
        {
            error = new GoNetError("number of URL query parameters exceeded limit");
            return result;
        }
        foreach (var range in query.AsSpan().Split('&'))
        {
            var pair = query[range];
            if (pair.Contains(';'))
            {
                error = new GoNetError("invalid semicolon separator in query");
                continue;
            }
            if (pair.Length == 0) continue;
            var eq = pair.IndexOf('=', StringComparison.Ordinal);
            try
            {
                var key = NetUrl.Unescape(eq < 0 ? pair : pair[..eq], UrlEncoding.QueryComponent);
                var value = NetUrl.Unescape(eq < 0 ? "" : pair[(eq + 1)..], UrlEncoding.QueryComponent);
                result.Add(GoStr.ToText(key), [GoStr.ToText(value)]);
            }
            catch (GoNetError ex)
            {
                error ??= ex;
            }
        }
        return result;
    }
}

/// <summary>mime/multipart's Form: the values and files of a multipart body.</summary>
internal sealed class GoMultipartForm
{
    public Dictionary<string, List<string>> Value { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, List<GoFileHeader>> File { get; } = new(StringComparer.Ordinal);

    /// <summary>The files in the order they were sent, as ASP.NET Core gives them.</summary>
    public FormFileCollection Files { get; } = [];
}

/// <summary>
/// A request's forms as Go's net/http parses and keeps them (r.Form, r.PostForm, r.MultipartForm): what BindBody and
/// RequestInfo bind a form body from, and what a script sees. Each part is parsed once for the request; Go sets
/// r.Form also when the body can't be read, so ParseForm fails only the first time.
/// </summary>
internal sealed class GoRequestForm(HttpContext ctx)
{
    // request.go's limit for a URL-encoded body
    private const int MaxFormSize = 10 << 20;
    private const string NotMultipart = "request Content-Type isn't multipart/form-data";
    // PocketBase's router.DefaultMaxMemory
    private const long MaxMemory = 16 << 20;

    private readonly RequestState? _state = StateOf(ctx);

    public GoUrlValues? Form { get; private set; }
    public GoUrlValues? PostForm { get; private set; }

    /// <summary>r.MultipartForm; null until the body was parsed.</summary>
    public GoMultipartForm? Multipart { get; private set; }

    public static GoRequestForm Of(HttpContext ctx) => StateOf(ctx) is { } state ? state.Forms ??= new GoRequestForm(ctx) : new GoRequestForm(ctx);

    private static RequestState? StateOf(HttpContext ctx) => ctx.Items.TryGetValue(RequestEvent.StateKey, out var s) ? s as RequestState : null;

    /// <summary>
    /// Request.ParseForm: the URL-encoded body of a POST, PUT or PATCH, then the query's values after it. Returns Go's
    /// error: a <see cref="GoNetError"/>, or the body limit's 413 (<see cref="ApiException"/>).
    /// </summary>
    public async Task<Exception?> ParseFormAsync()
    {
        Exception? err = null;
        if (PostForm is null)
        {
            var method = ctx.Request.Method;
            if (HttpMethods.IsPost(method) || HttpMethods.IsPut(method) || HttpMethods.IsPatch(method)) (PostForm, err) = await ParsePostFormAsync();
            PostForm ??= new GoUrlValues();
        }
        if (Form is null)
        {
            Form = new GoUrlValues();
            Form.Add(PostForm);
            var query = ctx.Request.QueryString;
            if (query.HasValue)
            {
                Form.Add(GoUrlValues.ParseQuery(GoStr.FromText(query.Value![1..]), out var queryError));
                err ??= queryError;
            }
        }
        return err;
    }

    private async Task<(GoUrlValues?, Exception?)> ParsePostFormAsync()
    {
        var type = ctx.Request.Headers.ContentType is { Count: > 0 } sent ? sent[0] ?? "" : "";
        if (type.Length == 0) type = "application/octet-stream";
        // a mistake in the parameters is an error, but the body is read all the same
        if (GoMediaType.Parse(type, out var media, out var parameters, out var typeError)) typeError = GoMediaType.ParseParams(parameters);
        Exception? err = typeError is null ? null : new GoNetError(GoStr.FromText(typeError));
        if (media != "application/x-www-form-urlencoded") return (null, err);
        try
        {
            var body = await ReadAsync(ctx.Request.Body, ctx.RequestAborted);
            if (body is null) return (null, new GoNetError("http: POST too large"));
            var values = GoUrlValues.ParseQuery(body, out var queryError);
            // a program's own ctx.Request.Form still finds the values: the body can't be read again
            ctx.Features.Set<IFormFeature>(new FormFeature(new FormCollection(values.Values.ToDictionary(x => x.Key, x => new StringValues([.. x.Value])))));
            return (values, err ?? queryError);
        }
        catch (Exception ex) when (ex is IOException or ApiException)
        {
            return (null, err ?? Error(ex));
        }
    }

    // The body as a byte string; null when it is over Go's limit.
    private static async Task<string?> ReadAsync(Stream body, CancellationToken ct)
    {
        var all = new MemoryStream();
        var buffer = new byte[4096];
        while (true)
        {
            var n = await body.ReadAsync(buffer, ct);
            if (n == 0) return GoStr.FromBytes(all.GetBuffer().AsSpan(0, (int)all.Length));
            all.Write(buffer, 0, n);
            if (all.Length > MaxFormSize) return null;
        }
    }

    /// <summary>
    /// Request.ParseMultipartForm: ParseForm first (its error is returned last), then the multipart body's values join
    /// r.Form and r.PostForm.
    /// </summary>
    public async Task<Exception?> ParseMultipartFormAsync()
    {
        Exception? formError = null;
        if (Form is null) formError = await ParseFormAsync();
        if (Multipart is not null) return null;
        GoMultipartForm form;
        try
        {
            form = await NewMultipartReader(ctx.Request, ctx.Request.Body, allowMixed: false).ReadFormAsync(MaxMemory, ctx.RequestAborted, ctx.Response.RegisterForDispose);
        }
        catch (GoNetError ex)
        {
            return ex.InnerException as ApiException ?? (Exception)ex; // the body limit's 413
        }
        foreach (var (key, values) in form.Value)
        {
            Form!.Add(key, values);
            PostForm!.Add(key, values);
        }
        // a program's own ctx.Request.Form finds them too: the body can't be read again
        ctx.Features.Set<IFormFeature>(new FormFeature(new FormCollection(form.Value.ToDictionary(x => x.Key, x => new StringValues([.. x.Value])), form.Files)));
        Multipart = form;
        return formError;
    }

    /// <summary>Request.multipartReader: the reader for a multipart body, or Go's error for any other request.</summary>
    public static GoMultipartReader NewMultipartReader(HttpRequest request, Stream body, bool allowMixed)
    {
        var type = request.Headers.ContentType is { Count: > 0 } sent ? sent[0] ?? "" : "";
        var boundary = new GoMediaType.Param("boundary");
        if (type.Length == 0 || !GoMediaType.Parse(type, out var media, out var parameters, out _)
            || media != "multipart/form-data" && !(allowMixed && media == "multipart/mixed")
            || GoMediaType.ParseParams(parameters, boundary) is not null)
            throw new GoProtocolError(NotMultipart);
        if (!boundary.IsSet) throw new GoProtocolError("no multipart boundary param in Content-Type");
        return new GoMultipartReader(body, boundary.Value);
    }

    private static Exception Error(Exception ex) => ex is ApiException ? ex : new GoNetError(GoStr.FromText(ex.Message), ex);
}
