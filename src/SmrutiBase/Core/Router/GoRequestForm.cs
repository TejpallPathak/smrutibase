using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Primitives;
using Microsoft.Net.Http.Headers;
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

    private readonly RequestState? _state = StateOf(ctx);
    private GoMultipartForm? _multipart;

    public GoUrlValues? Form { get; private set; }
    public GoUrlValues? PostForm { get; private set; }

    /// <summary>The multipart body as the server's form reader read it.</summary>
    public IFormCollection? Parts { get; private set; }

    public static GoRequestForm Of(HttpContext ctx) => StateOf(ctx) is { } state ? state.Forms ??= new GoRequestForm(ctx) : new GoRequestForm(ctx);

    private static RequestState? StateOf(HttpContext ctx) => ctx.Items.TryGetValue(RequestEvent.StateKey, out var s) ? s as RequestState : null;

    /// <summary>r.MultipartForm; null until the body was parsed.</summary>
    public GoMultipartForm? Multipart
    {
        get
        {
            if (_multipart is not null || Parts is null) return _multipart;
            var form = new GoMultipartForm();
            foreach (var (key, list) in Parts) form.Value[key] = [.. list.Select(x => x ?? "")];
            foreach (var file in Parts.Files)
            {
                if (!form.File.TryGetValue(file.Name, out var headers)) form.File[file.Name] = headers = [];
                headers.Add(new GoFileHeader(file, FileStorage.OriginalName(file), file.Length));
            }
            return _multipart = form;
        }
    }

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
        if (!GoMediaType.TryParse(type, out var media, out _, out var typeError)) media = "";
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
        if (Parts is not null) return null;
        // multipartReader(false)
        var type = ctx.Request.Headers.ContentType is { Count: > 0 } sent ? sent[0] ?? "" : "";
        if (type.Length == 0 || !GoMediaType.TryParse(type, out var media, out var parameters, out var typeError) || typeError is not null ||
            media != "multipart/form-data")
            return new GoProtocolError(NotMultipart);
        if (!parameters.ContainsKey("boundary")) return new GoProtocolError("no multipart boundary param in Content-Type");
        if (!ctx.Request.HasFormContentType) return new GoProtocolError(NotMultipart);
        try
        {
            Parts = await ReadPartsAsync(ctx.RequestAborted);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ApiException or GoNetError)
        {
            return Error(ex);
        }
        foreach (var (key, list) in Parts)
        {
            Form!.Add(key, list.Select(x => x ?? ""));
            PostForm!.Add(key, list.Select(x => x ?? ""));
        }
        return formError;
    }

    private static Exception Error(Exception ex) => ex is ApiException or GoNetError ? ex : new GoNetError(GoStr.FromText(ex.Message), ex);

    // ASP.NET Core's FormFeature.InnerReadFormAsync for a multipart body, with two changes: the request's body limit in place
    // of its own smaller ones, and a quoted-printable part is decoded, as Go's reader does.
    private async Task<IFormCollection> ReadPartsAsync(CancellationToken ct)
    {
        var options = new FormOptions();
        var max = (_state is null ? Apis.DefaultMaxBodySize : _state.BodyLimit) ?? long.MaxValue;
        var values = new KeyValueAccumulator();
        FormFileCollection? files = null;
        if (ctx.Request.ContentLength != 0)
        {
            _ = MediaTypeHeaderValue.TryParse(ctx.Request.ContentType, out var type);
            var boundary = HeaderUtilities.RemoveQuotes(type?.Boundary ?? default);
            if (StringSegment.IsNullOrEmpty(boundary)) throw new InvalidDataException("Missing content-type boundary.");
            if (boundary.Length > options.MultipartBoundaryLengthLimit)
                throw new InvalidDataException($"Multipart boundary length limit {options.MultipartBoundaryLengthLimit} exceeded.");
            var reader = new MultipartReader(boundary.ToString(), ctx.Request.Body)
            {
                HeadersCountLimit = options.MultipartHeadersCountLimit,
                HeadersLengthLimit = options.MultipartHeadersLengthLimit,
                BodyLengthLimit = max,
            };
            while (await reader.ReadNextSectionAsync(ct) is { } section)
            {
                if (!ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var disposition))
                    throw new InvalidDataException("Form section has invalid Content-Disposition value: " + section.ContentDisposition);
                GoQuotedPrintable.Decode(section);
                if (disposition.IsFileDisposition())
                {
                    var part = new FileMultipartSection(section, disposition);
                    if (!section.Body.CanSeek)
                    {
                        // in memory, or in a temporary file once it is larger
                        section.Body = new FileBufferingReadStream(section.Body, options.MemoryBufferThreshold);
                        ctx.Response.RegisterForDispose(section.Body);
                    }
                    await section.Body.DrainAsync(ct);
                    // a piece of a body that is kept (a batch item's), or a buffer of its own
                    var file = section.BaseStreamOffset is { } offset
                        ? new FormFile(ctx.Request.Body, offset, section.Body.Length, part.Name, part.FileName)
                        : new FormFile(section.Body, 0, section.Body.Length, part.Name, part.FileName);
                    file.Headers = new HeaderDictionary(section.Headers);
                    (files ??= []).Add(file);
                }
                else if (disposition.IsFormDisposition())
                {
                    var part = new FormMultipartSection(section, disposition);
                    values.Append(part.Name, await part.GetValueAsync(ct));
                }
            }
        }
        if (ctx.Request.Body.CanSeek) ctx.Request.Body.Seek(0, SeekOrigin.Begin);
        var form = values.HasValues || files is not null ? new FormCollection(values.GetResults(), files) : FormCollection.Empty;
        // a program's own ctx.Request.Form finds them too
        ctx.Features.Set<IFormFeature>(new FormFeature(form));
        return form;
    }
}
