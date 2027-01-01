using System.Buffers;
using System.Text.Json;

namespace SmrutiBase;

/// <summary>
/// One field's validation error: {"code","message","params"?} as PocketBase writes it. Answers make the message a
/// sentence, as PocketBase's <c>inflector.Sentenize</c> does; the request log and Go-style error texts use it as
/// written for a program's own codes (<see cref="GoErrorText"/>).
/// </summary>
public sealed record FieldError(string Code, string Message, IReadOnlyList<KeyValuePair<string, object>>? Params = null)
{
    /// <summary>
    /// The exact Go text where one of PocketBase's codes has two forms (the password field writes "Must be at least 8
    /// character(s)" without the period the text field's error has); null to use <see cref="GoErrorText.Raw"/>'s rule.
    /// </summary>
    internal string? GoText { get; init; }

    /// <summary>
    /// Puts <see cref="Params"/> into <see cref="Message"/>. In Go a message is a template of its params
    /// (<c>"at most {{.max}}"</c>); a script's messages are read that way, by the plugin that has Go's templates.
    /// </summary>
    internal Func<FieldError, string>? Render { get; init; }

    /// <summary>The message with its params in it: ozzo-validation's <c>Error()</c>.</summary>
    internal string Text => Render is not null && Params is { Count: > 0 } ? Render(this) : Message;

    public static implicit operator FieldError((string Code, string Message) t) => new(t.Code, t.Message);

    internal static FieldError With(string code, string message, string param, object value) => new(code, message, [new(param, value)]);
}

/// <summary>
/// Nested validation errors, as PocketBase returns them for settings:
/// {"meta":{"appName":{code,message}},"rateLimits":{"rules":{"0":{"label":{...}}}}}.
/// Keys are written sorted (like Go's map encoding); empty branches are left out; the first error per key wins.
/// </summary>
public sealed class ErrorTree
{
    private readonly SortedDictionary<string, object> _items = new(StringComparer.Ordinal);

    public bool IsEmpty => _items.Values.All(v => v is ErrorTree { IsEmpty: true });

    public void Add(string key, FieldError error) => _items.TryAdd(key, error);

    /// <summary>An error item with its own shape (the batch API's {"code","message","response":{...}}), written by <paramref name="write"/> as the value; <paramref name="text"/> is the error as text.</summary>
    internal void AddRaw(string key, string text, Action<Utf8JsonWriter> write) => _items.TryAdd(key, new RawItem(text, write));

    private sealed record RawItem(string Text, Action<Utf8JsonWriter> Write);

    public ErrorTree Child(string key)
    {
        if (_items.TryGetValue(key, out var v) && v is ErrorTree t) return t;
        var child = new ErrorTree();
        _items.TryAdd(key, child);
        return child;
    }

    public bool Has(string key) => _items.TryGetValue(key, out var v) && v is not ErrorTree { IsEmpty: true };

    /// <summary>Adds every error of <paramref name="other"/> (nested branches merge; an existing error per key wins).</summary>
    public void Merge(ErrorTree other)
    {
        foreach (var (key, value) in other._items)
        {
            if (value is ErrorTree t) { if (!t.IsEmpty) Child(key).Merge(t); }
            else _items.TryAdd(key, value);
        }
    }

    /// <summary>The errors as ozzo-validation's <c>Errors.Error()</c> writes them: "key: message; other: (nested)."</summary>
    public override string ToString()
    {
        var parts = new List<string>();
        foreach (var (key, value) in _items)
        {
            if (value is ErrorTree t) { if (!t.IsEmpty) parts.Add(key + ": (" + t + ")"); }
            else parts.Add(key + ": " + (value is RawItem raw ? raw.Text : GoErrorText.Raw((FieldError)value)));
        }
        return parts.Count == 0 ? "" : string.Join("; ", parts) + ".";
    }

    /// <summary>
    /// The errors as ozzo-validation marshals them for the request log: each error's own text under its key ("cannot be
    /// blank", not the answer's "Cannot be blank."; <see cref="GoErrorText.Raw"/>), nested errors as objects.
    /// </summary>
    internal void WriteMessages(Utf8JsonWriter w)
    {
        foreach (var (key, value) in _items)
        {
            if (value is ErrorTree t)
            {
                if (t.IsEmpty) continue;
                w.WriteStartObject(key);
                t.WriteMessages(w);
                w.WriteEndObject();
            }
            else if (value is RawItem raw)
            {
                w.WritePropertyName(key);
                raw.Write(w);
            }
            else w.WriteString(key, GoErrorText.Raw((FieldError)value));
        }
    }

    /// <summary>
    /// The messages of <see cref="WriteMessages"/> as Go's json v2 writes them with a two-space indent (the collections
    /// import puts a collection's errors in its message this way).
    /// </summary>
    internal string ToIndentedMessages()
    {
        var sb = new System.Text.StringBuilder();
        Indented(sb, 0);
        return sb.ToString();
    }

    private void Indented(System.Text.StringBuilder sb, int depth)
    {
        var entries = _items.Where(x => x.Value is not ErrorTree { IsEmpty: true }).ToList();
        if (entries.Count == 0) { sb.Append("{}"); return; }
        sb.Append('{');
        var pad = new string(' ', (depth + 1) * 2);
        for (var i = 0; i < entries.Count; i++)
        {
            var (key, value) = entries[i];
            sb.Append(i == 0 ? "\n" : ",\n").Append(pad).Append(OAuth2.GoJson.QuoteV2(key)).Append(": ");
            switch (value)
            {
                case ErrorTree t: t.Indented(sb, depth + 1); break;
                case FieldError f: sb.Append(OAuth2.GoJson.QuoteV2(GoErrorText.Raw(f))); break;
                default: sb.Append("null"); break;
            }
        }
        sb.Append('\n').Append(' ', depth * 2).Append('}');
    }

    internal void WriteContent(Utf8JsonWriter w)
    {
        foreach (var (key, value) in _items)
        {
            if (value is ErrorTree t)
            {
                if (t.IsEmpty) continue;
                w.WriteStartObject(key);
                t.WriteContent(w);
                w.WriteEndObject();
            }
            else if (value is RawItem raw)
            {
                w.WritePropertyName(key);
                raw.Write(w);
            }
            else ErrorWriter.WriteField(w, key, (FieldError)value);
        }
    }
}

/// <summary>
/// An error a handler raises after it has already answered, as PocketBase's handlers eagerly write a 204 (or a dummy
/// 200) against email enumeration and then return a plain Go error: nothing more is written, and the request log
/// records the message as the error, with no details.
/// </summary>
internal sealed class AnsweredException(string message) : Exception(message);

/// <summary>
/// An error thrown by a script (the JavaScript plugin's hooks and routes). <see cref="GoText"/> is the text PocketBase
/// prints and logs for it (goja's <c>Exception.Error()</c>: the thrown value and where it was thrown). It is the
/// script's own error, not SmrutiBase's, so the error handler doesn't print it to the console as an unexpected error.
/// </summary>
internal abstract class ScriptException(string message) : Exception(message)
{
    internal abstract string GoText { get; }

    const string PassedKey = "smrutibase.script";

    /// <summary>Marks a .NET exception that a script let through (an error of <c>e.next()</c> it didn't catch).</summary>
    internal static void MarkPassedThrough(Exception ex)
    {
        if (ex is not ScriptException && !ex.Data.IsReadOnly) ex.Data[PassedKey] = true;
    }

    /// <summary>True for a script's own error and for an error a script let through: the script's to handle, as in PocketBase.</summary>
    internal static bool CameFromScript(Exception ex) => ex is ScriptException || ex.Data.Contains(PassedKey);
}

/// <summary>
/// A Go panic where PocketBase's code panics instead of returning an error (the JavaScript plugin's loader functions,
/// such as <c>cronAdd</c> with a bad expression, called from a handler): the pbPanicRecover middleware answers it with
/// a 500, as PocketBase recovers it.
/// </summary>
internal class GoPanicException(string message) : Exception(message);

/// <summary>An error with PocketBase's JSON shape: {"data":{field:{code,message}},"message":"...","status":N}.</summary>
public sealed class ApiException(int status, string message, IReadOnlyDictionary<string, FieldError>? fields = null, ErrorTree? tree = null)
    : Exception(message), IGoJsonMarshaler
{
    /// <summary>The JSON of PocketBase's ApiError, for a hook that answers with the error it caught: e.json(400, err).</summary>
    string? IGoJsonMarshaler.MarshalGoJson() => Json.Write(w => ErrorWriter.WriteBody(w, this));

    internal const string Generic = "Something went wrong while processing your request.";

    public int Status { get; internal set; } = status;

    // A hook may change an error before it throws it on: its status, its message and the answer's data, a field of each.
    private string? _message;

    public override string Message => _message ?? base.Message;

    internal void SetMessage(string text) => _message = text;

    /// <summary>
    /// The answer's data as a script reads and changes it in place; it is then what the answer says, and
    /// <see cref="Fields"/> and <see cref="Tree"/> no longer. Null until a script reads it.
    /// </summary>
    internal Dictionary<string, object?>? LiveData { get; private set; }

    /// <summary>True once <see cref="LiveData"/> counts, also when a script took all data away.</summary>
    internal bool HasLiveData { get; private set; }

    internal void SetLiveData(Dictionary<string, object?>? data) => (LiveData, HasLiveData) = (data, true);

    public IReadOnlyDictionary<string, FieldError>? Fields { get; } = fields;
    public ErrorTree? Tree { get; } = tree;

    public static ApiException BadRequest(string message = Generic, IReadOnlyDictionary<string, FieldError>? fields = null) => new(400, message, fields);

    internal static ApiException Validation(string message, string field, FieldError error) =>
        new(400, message, new Dictionary<string, FieldError> { [field] = error });

    public static ApiException NotFound(string message = "The requested resource wasn't found.") => new(404, message);

    /// <summary>A 404 for a collection that wasn't found: PocketBase passes the finder's sql.ErrNoRows, which the request log keeps.</summary>
    internal static ApiException CollectionNotFound(string message = "The requested resource wasn't found.") =>
        new(404, message) { Details = "sql: no rows in result set" };

    /// <summary>A 404 for a record that wasn't found, or whose rule doesn't let the request see it; the log keeps the finder's error.</summary>
    internal static ApiException RecordNotFound(string details = "sql: no rows in result set") => new(404, "The requested resource wasn't found.") { Details = details };
    public static ApiException Forbidden(string message = "Only superusers can perform this action.") => new(403, message);
    public static ApiException Unauthorized(string message = "The request requires valid record authorization token.") => new(401, message);

    /// <summary>
    /// PocketBase's NewApiError and its New*Error helpers: an empty message becomes the status's default one, and the
    /// message is made a sentence (capital first letter, final period).
    /// </summary>
    public static ApiException Create(int status, string? message, IReadOnlyDictionary<string, FieldError>? fields = null)
    {
        if (string.IsNullOrEmpty(message))
            message = status switch
            {
                400 or 500 => Generic,
                401 => "Missing or invalid authentication.",
                403 => "You are not allowed to perform this request.",
                404 => "The requested resource wasn't found.",
                429 => "Too Many Requests.",
                _ => Microsoft.AspNetCore.WebUtilities.ReasonPhrases.GetReasonPhrase(status),
            };
        return new ApiException(status, Inflector.Sentenize(message).Trim(), fields);
    }

    /// <summary>The underlying error's text, written to the request log as "details" (PocketBase's RawData).</summary>
    internal string? Details { get; init; }

    /// <summary>
    /// The raw data as JSON, for errors a script made with data that isn't only validation errors
    /// (<c>new ApiError(418, "x", {a: "b"})</c>): PocketBase logs the data as it was given.
    /// </summary>
    internal string? DetailsJson { get; set; }

    /// <summary>
    /// The text of the error that the failed checks came in, when there was one around them (several errors joined, or
    /// <see cref="ValidationException.Joined"/>): the log then has the checks as "data", beside this text as "raw".
    /// </summary>
    internal string? Raw { get; init; }

    /// <summary>
    /// The error's raw data as PocketBase's request log keeps it ("details"): the underlying error's text, or the
    /// failed checks as ozzo-validation writes them ({field: the validator's own text}, nested for nested errors), or null.
    /// </summary>
    internal void WriteLogDetails(Utf8JsonWriter w, string key)
    {
        if (Details is not null) w.WriteString(key, Details);
        else if (DetailsJson is not null)
        {
            w.WritePropertyName(key);
            w.WriteRawValue(DetailsJson, skipInputValidation: true);
        }
        else if (Fields is { Count: > 0 } || Tree is { IsEmpty: false })
        {
            w.WriteStartObject(key);
            if (Raw is not null) w.WriteStartObject("data");
            if (Fields is { Count: > 0 })
                foreach (var (name, error) in Fields.OrderBy(x => x.Key, StringComparer.Ordinal)) w.WriteString(name, GoErrorText.Raw(error));
            else Tree!.WriteMessages(w);
            if (Raw is not null)
            {
                w.WriteEndObject();
                w.WriteString("raw", Raw);
            }
            w.WriteEndObject();
        }
        else w.WriteNull(key);
    }

    /// <summary>
    /// PocketBase's firstApiError(err, BadRequestError(message, err)), and with the generic message its ToApiError:
    /// an API error anywhere in <paramref name="error"/> (also inside joined errors) is the answer as it is; failed
    /// checks are a 400 with <paramref name="message"/> and one error per field; anything else is a 400 with only
    /// the message. Returns null for an error of the last kind, so the caller can log it.
    /// </summary>
    public static ApiException? From(Exception error, string message = Generic)
    {
        if (Find<ApiException>(error) is { } api) return api;
        if (Find<ValidationException>(error) is { } invalid)
        {
            var raw = invalid.Joined || error is AggregateException ? GoErrorText.Of(error) : null;
            return invalid.Tree is { } tree ? new ApiException(400, message, tree: tree) { Raw = raw } : new ApiException(400, message, invalid.Errors) { Raw = raw };
        }
        return null;

        static T? Find<T>(Exception e) where T : Exception => e switch
        {
            T found => found,
            BodyReadException { InnerException: { } inner } => Find<T>(inner),
            AggregateException all => all.InnerExceptions.Select(Find<T>).FirstOrDefault(x => x is not null),
            _ => null,
        };
    }
}

internal static class ErrorWriter
{
    public static Task WriteAsync(HttpContext ctx, ApiException ex)
    {
        if (ctx.Response.HasStarted) return Task.CompletedTask;
        ctx.Response.StatusCode = ex.Status;
        ctx.Response.ContentType = "application/json";
        var buffer = new ArrayBufferWriter<byte>(256);
        try
        {
            using var w = new Utf8JsonWriter(buffer, GoJsonEncoder.Options);
            WriteBody(w, ex);
        }
        catch (ParamException)
        {
            buffer.ResetWrittenCount(); // the status went out before Go's encoder met the value
        }
        ctx.Response.ContentLength = buffer.WrittenCount;
        return HeldAnswer.WriteAsync(ctx.Response, buffer.WrittenMemory);
    }

    /// <summary>The error object itself: {"data":{...},"message":"...","status":N}.</summary>
    public static void WriteBody(Utf8JsonWriter w, ApiException ex)
    {
        w.WriteStartObject();
        if (ex.HasLiveData)
        {
            var json = GoJsonWriter.TryMarshal(ex.LiveData ?? [], null, null, out var problem) ?? throw new ParamException(problem);
            w.WritePropertyName("data");
            w.WriteRawValue(json, skipInputValidation: true);
        }
        else
        {
            w.WriteStartObject("data");
            WriteData(w, ex);
            w.WriteEndObject();
        }
        w.WriteString("message", ex.Message);
        w.WriteNumber("status", ex.Status);
        w.WriteEndObject();
    }

    /// <summary>The members of the error's data, as the checks gave them.</summary>
    public static void WriteData(Utf8JsonWriter w, ApiException ex)
    {
        if (ex.Tree != null) ex.Tree.WriteContent(w);
        else if (ex.Fields != null)
            foreach (var (name, error) in ex.Fields.OrderBy(f => f.Key, StringComparer.Ordinal))
                WriteField(w, name, error);
    }

    /// <summary>PocketBase's resolveSafeErrorItem: the code, the message made a sentence, and the params if any.</summary>
    public static void WriteField(Utf8JsonWriter w, string name, FieldError error)
    {
        w.WriteStartObject(name);
        w.WriteString("code", error.Code);
        w.WriteString("message", Inflector.Sentenize(error.Text));
        if (error.Params is { Count: > 0 })
        {
            w.WriteStartObject("params");
            foreach (var (k, v) in error.Params)
            {
                switch (v)
                {
                    case string s: w.WriteString(k, s); break;
                    case double d: GoFloat.Write(w, k, d); break;
                    case int i: w.WriteNumber(k, i); break;
                    case long l: w.WriteNumber(k, l); break;
                    case IEnumerable<string> list:
                        w.WriteStartArray(k);
                        foreach (var item in list) w.WriteStringValue(item);
                        w.WriteEndArray();
                        break;
                    default: // null, true, a list, a map, a date
                        var json = GoJsonWriter.TryMarshal(v, null, null, out var problem) ?? throw new ParamException(problem);
                        w.WritePropertyName(k);
                        w.WriteRawValue(json, skipInputValidation: true);
                        break;
                }
            }
            w.WriteEndObject();
        }
        w.WriteEndObject();
    }

    // A param or a value of the data that has no JSON, such as a function
    private sealed class ParamException(string? message) : Exception(message);
}
