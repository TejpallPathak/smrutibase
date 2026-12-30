using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http.Features;

namespace SmrutiBase;

/// <summary>
/// POST /api/batch: record creates, upserts, updates and deletes in one transaction, as PocketBase's apis/batch.go.
/// Off unless <c>batch.enabled</c>; limited by <c>batch.maxRequests</c>, <c>batch.timeout</c> and <c>batch.maxBodySize</c>.
/// Each item runs through the normal record handlers with the caller's auth and <c>@request.context = "batch"</c>;
/// later items see earlier items' changes, and any failure rolls back all of them.
/// </summary>
internal static partial class BatchApi
{
    private const long DefaultMaxBodySize = 128L << 20; // PocketBase: 128 MB when batch.maxBodySize is 0
    private const int DefaultTimeoutSeconds = 3;
    private const int MaxUrlLength = 2000;
    private static readonly string[] Methods = ["GET", "POST", "PUT", "PATCH", "DELETE"];

    // PocketBase's ValidBatchActions. \z, not $: Go's $ doesn't match before a trailing newline.
    [GeneratedRegex(@"^(?<method>PUT|POST) /api/collections/(?<collection>[^/?]+)/records(?<query>\?.*)?\z", RegexOptions.CultureInvariant)]
    private static partial Regex CollectionAction();

    [GeneratedRegex(@"^(?<method>PATCH|DELETE) /api/collections/(?<collection>[^/?]+)/records/(?<id>[^/?]+)(?<query>\?.*)?\z", RegexOptions.CultureInvariant)]
    private static partial Regex RecordAction();

    // The batch route has its own body limit (batch.maxBodySize) instead of the default one.
    internal static void Map(RouterGroup api, AppState s) =>
        api.Post("/batch", e => Handle(e, s)).Unbind(Apis.DefaultBodyLimitMiddlewareId);

    private sealed class Item
    {
        public bool IsNull; // a JSON null in "requests"
        public string Method = "";
        public string Url = "";
        public JsonElement Body; // Undefined when absent or null
        public Dictionary<string, string> Headers = new(StringComparer.Ordinal);
        public Dictionary<string, List<IFormFile>>? Files;

        public InternalRequest ToRequest() => new(Method, Url, Headers, Body, Files);

        public static Item From(InternalRequest r) =>
            new() { Method = r.Method, Url = r.Url, Headers = r.Headers ?? new(StringComparer.Ordinal), Body = r.BodyJson.Element, Files = r.Files };
    }

    private const string Failed = "Batch transaction failed.";

    /// <summary>A batch item failed: <paramref name="error"/> becomes its "response" (PocketBase's BatchResponseError).</summary>
    private static ValidationException ItemFailed(int index, ApiException error)
    {
        var tree = new ErrorTree();
        tree.Child("requests").AddRaw(index.ToString(CultureInfo.InvariantCulture), "Batch request failed.", w =>
        {
            w.WriteStartObject();
            w.WriteString("code", "batch_request_failed");
            w.WriteString("message", "Batch request failed.");
            w.WritePropertyName("response");
            ErrorWriter.WriteBody(w, error);
            w.WriteEndObject();
        });
        return new ValidationException(tree);
    }

    /// <summary>The item's method and URL match no batch action (PocketBase: a plain error, not an API error).</summary>
    private sealed class UnknownAction() : Exception("unknown batch request action");

    private static ApiException ReadError(string? details = null) => new(400, "Failed to read the submitted batch data.") { Details = details };

    // PocketBase's batchRequestsForm, as BindBody decodes a body into it.
    private static readonly GoShape BatchForm = GoShape.Struct("apis.batchRequestsForm",
        ("requests", GoShape.Slice(GoShape.Struct("core.InternalRequest",
            ("method", GoShape.String), ("url", GoShape.String),
            ("headers", GoShape.Map(GoShape.String)), ("body", GoShape.MapAny)), "[]*core.InternalRequest")));

    /// <summary>
    /// POST /api/batch (PocketBase's batchTransaction): the body limit, the form and its checks, then OnBatchRequest,
    /// whose default action runs <see cref="BatchRequestEvent.Batch"/> in one transaction and writes the results.
    /// </summary>
    private static async Task Handle(RequestEvent e, AppState s)
    {
        var ctx = e.HttpContext;
        var cfg = s.Settings.Current.Batch;
        if (!cfg.Enabled || cfg.MaxRequests <= 0) throw ApiException.Forbidden("Batch requests are not allowed.");
        var timeout = TimeSpan.FromSeconds(cfg.Timeout > 0 ? cfg.Timeout : DefaultTimeoutSeconds);
        var maxBody = cfg.MaxBodySize > 0 ? cfg.MaxBodySize : DefaultMaxBodySize;

        // The batch route has its own body limit instead of the server-wide one.
        Apis.LimitBody(ctx, maxBody);
        e.State.BodyLimit = maxBody;

        JsonDocument? doc = null;
        try
        {
            (doc, var items) = await ReadAsync(ctx);
            Validate(items, cfg.MaxRequests);
            await s.App.BatchRequestHook.Trigger(new BatchRequestEvent(e, [.. items.Select(x => x.ToRequest())]), async be =>
            {
                var results = await RunAllAsync(ctx, s, [.. be.Batch.Select(Item.From)], timeout);
                await Respond.Json(ctx, 200, w =>
                {
                    w.WriteStartArray();
                    foreach (var (status, body) in results)
                    {
                        w.WriteStartObject();
                        if (body.Length == 0) w.WriteNull("body");
                        else
                        {
                            w.WritePropertyName("body");
                            w.WriteRawValue(body, skipInputValidation: true);
                        }
                        w.WriteNumber("status", status);
                        w.WriteEndObject();
                    }
                    w.WriteEndArray();
                });
            });
        }
        finally
        {
            doc?.Dispose();
        }
    }

    /// <summary>
    /// The body: JSON, or multipart with the JSON in @jsonPayload (as the JS SDK sends it) and each item's files
    /// under "requests.N.field" or "requests[N].field".
    /// </summary>
    private static async Task<(JsonDocument? Doc, List<Item> Items)> ReadAsync(HttpContext ctx)
    {
        // PocketBase's BindBody (Payload.ParseFirstValue): the Content-Type compared as sent, JSON's first value only,
        // duplicate names refused; @jsonPayload is decoded whole.
        JsonDocument? doc = null;
        GoRequestForm? form = null;
        var type = ctx.Request.ContentType ?? "";
        try
        {
            if (ctx.Request.ContentLength is 0 || ctx.Features.Get<IHttpRequestBodyDetectionFeature>()?.CanHaveBody == false) { }
            else if (type.StartsWith("application/json", StringComparison.Ordinal))
            {
                var buffer = new MemoryStream();
                await ctx.Request.Body.CopyToAsync(buffer, ctx.RequestAborted);
                doc = Payload.ParseFirstValue(buffer.GetBuffer().AsMemory(0, (int)buffer.Length));
            }
            else if (type.StartsWith("multipart/form-data", StringComparison.Ordinal) || type.StartsWith("application/x-www-form-urlencoded", StringComparison.Ordinal))
            {
                form = GoRequestForm.Of(ctx);
                var error = type.StartsWith("multipart/form-data", StringComparison.Ordinal) ? await form.ParseMultipartFormAsync() : await form.ParseFormAsync();
                if (error is not null) throw error is ApiException ? error : new BodyLoadException(error.Message);
                // a slice of structs can't be read from plain values
                if (form.Form!.Values.ContainsKey("requests")) throw new BodyLoadException("unknown value type struct");
                // each @jsonPayload is decoded over the ones before it: the last one with "requests" is the one that counts
                foreach (var payload in form.Form.Values.TryGetValue("@jsonPayload", out var payloads) ? payloads : [])
                {
                    var next = Payload.ParseFirstValue(System.Text.Encoding.UTF8.GetBytes(payload), whole: true);
                    if (BatchForm.Check(next.RootElement, exactNames: true, Payload.Offset(System.Text.Encoding.UTF8.GetBytes(payload))) is { } error2)
                    {
                        next.Dispose();
                        throw new BodyLoadException(error2);
                    }
                    if (doc is not null && (next.RootElement.ValueKind != JsonValueKind.Object || !next.RootElement.TryGetProperty("requests", out _)))
                    {
                        next.Dispose();
                        continue;
                    }
                    doc?.Dispose();
                    doc = next;
                }
            }
            else throw ReadError();
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or BodyLoadException or ApiException { Status: 413 })
        {
            doc?.Dispose();
            throw ReadError(ex switch
            {
                ApiException tooLarge => new BodyReadException(type, tooLarge).Message,
                BodyLoadException broken => broken.MessageFor(BatchForm),
                _ => ex.Message,
            });
        }
        // A JSON body's names match ignoring case, '_' and '-'; @jsonPayload's only exactly (json v2's defaults).
        var exact = form is not null;
        if (doc is not null && BatchForm.Check(doc.RootElement, exact) is { } bindError)
        {
            doc.Dispose();
            throw ReadError(bindError);
        }

        var items = new List<Item>();
        try
        {
            if (doc is not null && doc.RootElement.ValueKind != JsonValueKind.Null)
            {
                if (doc.RootElement.ValueKind != JsonValueKind.Object) throw ReadError();
                if (Prop(doc.RootElement, "requests", exact) is { ValueKind: not JsonValueKind.Null } list)
                {
                    if (list.ValueKind != JsonValueKind.Array) throw ReadError();
                    foreach (var e in list.EnumerateArray()) items.Add(ParseItem(e, exact));
                }
            }
        }
        catch
        {
            doc?.Dispose();
            throw;
        }

        if (form?.Multipart is { } parts) AttachFiles(parts.Files, items);
        return (doc, items);
    }

    /// <summary>
    /// The member decoded into the field <paramref name="name"/>: the exact name, else (unless <paramref name="exact"/>)
    /// a name that folds the same, as json v2's MatchCaseInsensitiveNames does. BatchForm has refused two members for
    /// one field.
    /// </summary>
    private static JsonElement? Prop(JsonElement obj, string name, bool exact)
    {
        foreach (var p in obj.EnumerateObject())
            if (p.NameEquals(name)) return p.Value;
        if (exact) return null;
        var folded = Payload.Fold(name);
        foreach (var p in obj.EnumerateObject())
            if (Payload.Fold(p.Name) == folded) return p.Value;
        return null;
    }

    private static Item ParseItem(JsonElement e, bool exact)
    {
        var item = new Item();
        if (e.ValueKind == JsonValueKind.Null) { item.IsNull = true; return item; }
        if (e.ValueKind != JsonValueKind.Object) throw ReadError();
        foreach (var p in e.EnumerateObject())
        {
            var v = p.Value;
            // core.InternalRequest's fields: method, url, headers, body.
            switch (exact ? p.Name : Payload.Fold(p.Name).ToLowerInvariant())
            {
                case "method": item.Method = Str(v); break;
                case "url": item.Url = Str(v); break;
                case "body":
                    if (v.ValueKind is not (JsonValueKind.Object or JsonValueKind.Null)) throw ReadError();
                    item.Body = v.ValueKind == JsonValueKind.Object ? v : default;
                    break;
                case "headers":
                    if (v.ValueKind == JsonValueKind.Null) break;
                    if (v.ValueKind != JsonValueKind.Object) throw ReadError();
                    foreach (var h in v.EnumerateObject()) item.Headers[h.Name] = Str(h.Value);
                    break;
            }
        }
        return item;

        static string Str(JsonElement v) => v.ValueKind switch
        {
            JsonValueKind.String => v.GetString()!,
            JsonValueKind.Null => "",
            _ => throw ReadError(),
        };
    }

    private static void AttachFiles(IFormFileCollection files, List<Item> items)
    {
        for (var i = 0; i < items.Count; i++)
        {
            var dot = $"requests.{i}.";
            var bracket = $"requests[{i}].";
            foreach (var file in files)
            {
                var key = file.Name.StartsWith(dot, StringComparison.Ordinal) ? file.Name[dot.Length..]
                    : file.Name.StartsWith(bracket, StringComparison.Ordinal) ? file.Name[bracket.Length..]
                    : null;
                if (key is null) continue;
                items[i].Files ??= new(StringComparer.Ordinal);
                if (!items[i].Files!.TryGetValue(key, out var list)) items[i].Files![key] = list = [];
                // PocketBase names the upload once when it reads the batch and again when the record saves it,
                // so batch files are stored as name_<random>_<random>.ext.
                list.Add(new RenamedFile(file, FileStorage.NormalizeName(file, detect: false).Name));
            }
        }
    }

    private sealed class RenamedFile(IFormFile inner, string fileName) : IFormFile
    {
        public string FileName { get; } = fileName;
        public string ContentType => inner.ContentType;
        public string ContentDisposition => inner.ContentDisposition;
        public IHeaderDictionary Headers => inner.Headers;
        public long Length => inner.Length;
        public string Name => inner.Name;
        public Stream OpenReadStream() => inner.OpenReadStream();
        public void CopyTo(Stream target) => inner.CopyTo(target);
        public Task CopyToAsync(Stream target, CancellationToken cancellationToken = default) => inner.CopyToAsync(target, cancellationToken);
    }

    private static void Validate(List<Item> items, long maxRequests)
    {
        var tree = new ErrorTree();
        if (items.Count == 0)
            tree.Add("requests", ("validation_required", "Cannot be blank."));
        else if (items.Count > maxRequests)
            tree.Add("requests", TooLong(maxRequests));
        else if (items.Any(x => x.IsNull))
            // PocketBase validates each item through a pointer; a null one panics and its router answers 500.
            throw new ApiException(500, ApiException.Generic);
        else
        {
            var list = tree.Child("requests");
            for (var i = 0; i < items.Count; i++) CheckItem(list.Child(i.ToString(CultureInfo.InvariantCulture)), items[i].Method, items[i].Url);
        }
        if (!tree.IsEmpty) throw new ApiException(400, "Invalid batch request data.", tree: tree);
    }

    /// <summary>PocketBase's InternalRequest.Validate.</summary>
    internal static void CheckItem(ErrorTree item, string method, string url)
    {
        if (method.Length == 0) item.Add("method", ("validation_required", "Cannot be blank."));
        else if (!Methods.Contains(method, StringComparer.Ordinal)) item.Add("method", ("validation_in_invalid", "Must be a valid value."));
        if (url.Length == 0) item.Add("url", ("validation_required", "Cannot be blank."));
        else if (Validators.RuneLength(url) > MaxUrlLength) item.Add("url", TooLong(MaxUrlLength));
    }

    private static FieldError TooLong(long max) =>
        new("validation_length_too_long", $"The length must be no more than {max}.", [new("max", max), new("min", 0L)]);

    private static async Task<List<(int Status, byte[] Body)>> RunAllAsync(HttpContext ctx, AppState s, List<Item> items, TimeSpan timeout)
    {
        var results = new List<(int, byte[])>(items.Count);
        try
        {
            await s.Data.TransactionAsync(async () =>
            {
                var clock = Stopwatch.StartNew();
                for (var i = 0; i < items.Count; i++)
                {
                    ctx.RequestAborted.ThrowIfCancellationRequested();
                    results.Add(await RunOneAsync(ctx, s, items[i], i));
                    // PocketBase stops waiting once the timeout passes and rolls everything back.
                    if (clock.Elapsed > timeout) throw new TimeoutException("batch transaction timeout");
                }
                return true;
            });
            return results;
        }
        catch (TimeoutException late)
        {
            throw new ApiException(400, Failed) { Details = late.Message };
        }
        catch (Exception ex) when (ex is ValidationException or AggregateException)
        {
            // an API error of a hook that ran when the transaction ended is the answer, before the item's own error
            throw RecordsApi.SaveError(Failed, ex);
        }
    }

    private static async Task<(int, byte[])> RunOneAsync(HttpContext ctx, AppState s, Item item, int index)
    {
        try
        {
            var full = item.Method.ToUpperInvariant() + " " + item.Url;
            var m = CollectionAction().Match(full);
            if (!m.Success) m = RecordAction().Match(full);
            if (!m.Success) throw new UnknownAction();

            var method = m.Groups["method"].Value;
            var collection = m.Groups["collection"].Value;
            var id = m.Groups["id"].Value;
            var query = m.Groups["query"].Value;

            using var payload = Payload.From(item.Body, item.Files);
            // An uploaded file replaces a body value with the same key (PocketBase sets body[key] = files).
            foreach (var key in payload.Files.Keys) payload.Fields.Remove(key);

            if (method == "PUT")
            {
                // Upsert: update when the body's id exists in the collection (no rule check here), else create.
                var upsertId = IdOf(item.Body);
                var c = upsertId.Length > 0 ? s.Collections.Find(collection) : null;
                if (c is not null && s.Records.FindById(c, upsertId) is not null) { method = "PATCH"; id = upsertId; }
                else method = "POST";
            }

            var path = $"/api/collections/{collection}/records" + (id.Length > 0 ? "/" + id : "");
            var sub = SubContext(ctx, method, path, query, item.Headers);
            // Each item runs as its own request through the records API, so the record request hooks fire for it,
            // and its answer is written at once (not after the batch's commit).
            var e = new RequestEvent(s.App, sub);
            switch (method)
            {
                case "POST": await RecordsApi.Create(e, s, collection, payload, writeAfterTx: false); break;
                case "PATCH": await RecordsApi.Update(e, s, collection, id, payload, writeAfterTx: false); break;
                default: await RecordsApi.Delete(e, s, collection, id, payload, writeAfterTx: false); break;
            }
            return (sub.Response.StatusCode, ((MemoryStream)sub.Response.Body).ToArray());
        }
        catch (ApiException ex)
        {
            throw ItemFailed(index, ex);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (ex is not UnknownAction) Console.Error.WriteLine($"[error] batch item {index}: {ex}");
            // A plain error becomes a generic 400 for the first item. For later items, PocketBase passes the error
            // back through the earlier items' handlers, and the first of them wraps it as a 500.
            throw ItemFailed(index, new ApiException(index == 0 ? 400 : 500, ApiException.Generic));
        }
    }

    /// <summary>body.id as PocketBase's cast.ToString reads it: strings as they are, numbers and booleans as text.</summary>
    private static string IdOf(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object || !body.TryGetProperty("id", out var v)) return "";
        return v.ValueKind switch
        {
            JsonValueKind.String => v.GetString()!,
            JsonValueKind.Number => v.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => "",
        };
    }

    /// <summary>
    /// The request one batch item runs as: the batch request's headers, address and auth, plus the item's own headers
    /// (except Authorization, which has no effect in PocketBase either), its path and query, and a response buffer.
    /// </summary>
    private static DefaultHttpContext SubContext(HttpContext ctx, string method, string path, string query, Dictionary<string, string> headers)
    {
        var sub = new DefaultHttpContext();
        var r = sub.Request;
        r.Method = method;
        r.Scheme = ctx.Request.Scheme;
        r.Host = ctx.Request.Host;
        r.Path = PathString.FromUriComponent(path);
        r.QueryString = new QueryString(query);
        foreach (var (name, value) in ctx.Request.Headers) r.Headers[name] = value;
        foreach (var (name, value) in headers)
            if (!name.Equals("authorization", StringComparison.OrdinalIgnoreCase)) r.Headers[name] = value;
        sub.Connection.RemoteIpAddress = ctx.Connection.RemoteIpAddress;
        sub.Connection.RemotePort = ctx.Connection.RemotePort;
        sub.Items[Req.AuthKey] = Req.Auth(ctx);
        sub.Items[Req.ContextKey] = "batch";
        sub.RequestAborted = ctx.RequestAborted;
        sub.Response.Body = new MemoryStream();
        return sub;
    }
}
