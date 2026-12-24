using System.Text.Json;
using System.Text.Json.Nodes;

namespace SmrutiBase;

// The collection, settings, file, realtime and batch request events (PocketBase's core.*RequestEvent types in
// core/events.go and core/event_request_batch.go). Each one is fired inside its route after the route's own checks; the
// route's default action runs once the handlers call e.Next().

/// <summary>A collections list request (PocketBase's <c>core.CollectionsListRequestEvent</c>); the default action writes <see cref="Result"/>.</summary>
public sealed class CollectionsListRequestEvent : RequestEvent
{
    internal CollectionsListRequestEvent(RequestEvent request, List<Collection> collections, CollectionsListResult result) : base(request)
    {
        Collections = collections;
        Result = result;
    }

    /// <summary>The found collections (the same list as <c>Result.Items</c>).</summary>
    public List<Collection> Collections { get; set; }

    /// <summary>The answer: the page numbers and the items.</summary>
    public CollectionsListResult Result { get; set; }
}

/// <summary>A page of the collections list (PocketBase's <c>search.Result</c>).</summary>
public sealed class CollectionsListResult
{
    public int Page { get; set; }
    public int PerPage { get; set; }
    public long TotalItems { get; set; }
    public long TotalPages { get; set; }
    public required List<Collection> Items { get; set; }
}

/// <summary>
/// A request about one collection: view, create, update or delete (PocketBase's <c>core.CollectionRequestEvent</c>).
/// For create and update <see cref="Collection"/> already holds the submitted values; the default action saves it.
/// </summary>
public sealed class CollectionRequestEvent : RequestEvent
{
    internal CollectionRequestEvent(RequestEvent request, Collection collection) : base(request) => Collection = collection;

    public Collection Collection { get; set; }
}

/// <summary>
/// A collections import (PocketBase's <c>core.CollectionsImportRequestEvent</c>): <see cref="CollectionsData"/> holds
/// the submitted collections as decoded JSON (objects as dictionaries, arrays as lists, numbers as doubles). The default
/// action imports them with <see cref="SmrutiApp.ImportCollectionsAsync(IReadOnlyList{IReadOnlyDictionary{string, object}}, bool)"/>
/// and answers 204. As in PocketBase, it uses the request's own <c>deleteMissing</c> value, so changing
/// <see cref="DeleteMissing"/> has no effect on it.
/// </summary>
public sealed class CollectionsImportRequestEvent : RequestEvent
{
    internal CollectionsImportRequestEvent(RequestEvent request, List<Dictionary<string, object?>> collectionsData, bool deleteMissing) : base(request)
    {
        CollectionsData = collectionsData;
        DeleteMissing = deleteMissing;
    }

    /// <summary>The collections to import.</summary>
    public List<Dictionary<string, object?>> CollectionsData { get; set; }

    /// <summary>Whether the collections and fields the import doesn't list are deleted.</summary>
    public bool DeleteMissing { get; set; }
}

/// <summary>A settings request (PocketBase's <c>core.SettingsListRequestEvent</c>); <see cref="Settings"/> is a copy, written without secrets.</summary>
public sealed class SettingsListRequestEvent : RequestEvent
{
    internal SettingsListRequestEvent(RequestEvent request, AppSettings settings) : base(request) => Settings = settings;

    public AppSettings Settings { get; set; }
}

/// <summary>
/// A settings update (PocketBase's <c>core.SettingsUpdateRequestEvent</c>): <see cref="NewSettings"/> is a copy of the
/// current settings with the request applied. The default action saves it and writes the saved settings.
/// </summary>
public sealed class SettingsUpdateRequestEvent : RequestEvent
{
    internal SettingsUpdateRequestEvent(RequestEvent request, AppSettings oldSettings, AppSettings newSettings) : base(request)
    {
        OldSettings = oldSettings;
        NewSettings = newSettings;
    }

    public AppSettings OldSettings { get; set; }

    public AppSettings NewSettings { get; set; }
}

/// <summary>A file token request (PocketBase's <c>core.FileTokenRequestEvent</c>) by the signed-in <see cref="Record"/>; the default action writes <see cref="Token"/>.</summary>
public sealed class FileTokenRequestEvent : RequestEvent, IHookTagger
{
    internal FileTokenRequestEvent(RequestEvent request, Rec record, string token) : base(request)
    {
        Record = record;
        Token = token;
    }

    public Rec Record { get; set; }

    public string Token { get; set; }

    public IReadOnlyList<string> Tags => Record.Collection.HookTags;
}

/// <summary>
/// A file download (PocketBase's <c>core.FileDownloadRequestEvent</c>), fired after the access checks and the thumb.
/// <see cref="ServedPath"/> is the file's key in the storage ("collectionId/recordId/name", or the thumb's key under
/// "thumbs_name/"), <see cref="ServedName"/> the name the client gets. The default action serves that file.
/// </summary>
public sealed class FileDownloadRequestEvent : RequestEvent, IHookTagger
{
    internal FileDownloadRequestEvent(RequestEvent request, Collection collection, Rec record, Field fileField, string servedPath, string servedName)
        : base(request)
    {
        Collection = collection;
        Record = record;
        FileField = fileField;
        ServedPath = servedPath;
        ServedName = servedName;
    }

    public Collection Collection { get; set; }

    public Rec Record { get; set; }

    /// <summary>The file field that holds the file.</summary>
    public Field FileField { get; set; }

    public string ServedPath { get; set; }

    public string ServedName { get; set; }

    /// <summary>Why a requested thumb isn't served (the size or the file type isn't supported, or making it failed); the original is served then.</summary>
    public Exception? ThumbError { get; set; }

    public IReadOnlyList<string> Tags => Collection.HookTags;
}

/// <summary>
/// A realtime (SSE) connection (PocketBase's <c>core.RealtimeConnectRequestEvent</c>). The default action registers
/// <see cref="Client"/>, sends PB_CONNECT and then the client's messages until the connection ends.
/// </summary>
public sealed class RealtimeConnectRequestEvent : RequestEvent
{
    internal RealtimeConnectRequestEvent(RequestEvent request, RealtimeClient client) : base(request) => Client = client;

    public RealtimeClient Client { get; set; }

    /// <summary>How long to wait for a message before closing the connection (5 minutes). Changes after the connection starts have no effect.</summary>
    public TimeSpan IdleTimeout { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>How long the connection may stay open at most, messages or not (30 minutes); the SDK then reconnects. Changes after the connection starts have no effect.</summary>
    public TimeSpan MaxTimeout { get; set; } = TimeSpan.FromMinutes(30);
}

/// <summary>One message to a realtime client, PB_CONNECT included (PocketBase's <c>core.RealtimeMessageEvent</c>); the default action writes and flushes it.</summary>
public sealed class RealtimeMessageEvent : RequestEvent
{
    internal RealtimeMessageEvent(RequestEvent request, RealtimeClient client, RealtimeMessage message) : base(request)
    {
        Client = client;
        Message = message;
    }

    public RealtimeClient Client { get; set; }

    public RealtimeMessage Message { get; set; }
}

/// <summary>A realtime subscriptions update (PocketBase's <c>core.RealtimeSubscribeRequestEvent</c>); the default action replaces the client's subscriptions with <see cref="Subscriptions"/>.</summary>
public sealed class RealtimeSubscribeRequestEvent : RequestEvent
{
    internal RealtimeSubscribeRequestEvent(RequestEvent request, RealtimeClient client, List<string> subscriptions) : base(request)
    {
        Client = client;
        Subscriptions = subscriptions;
    }

    public RealtimeClient Client { get; set; }

    public List<string> Subscriptions { get; set; }
}

/// <summary>A realtime message: the SSE event name and its data (PocketBase's <c>subscriptions.Message</c>).</summary>
public sealed class RealtimeMessage(string name, byte[] data) : IGoJsonMarshaler
{
    public string Name { get; set; } = name;

    public byte[] Data { get; set; } = data;

    // Go writes a []byte as base64
    string? IGoJsonMarshaler.MarshalGoJson() => "{\"name\":" + GoJsonWriter.TryMarshal(Name) + ",\"data\":\"" + Convert.ToBase64String(Data) + "\"}";
}

/// <summary>
/// A batch request (PocketBase's <c>core.BatchRequestEvent</c>), fired once the items passed the form's checks. The
/// default action runs <see cref="Batch"/> in one transaction.
/// </summary>
public sealed class BatchRequestEvent : RequestEvent
{
    internal BatchRequestEvent(RequestEvent request, List<InternalRequest> batch) : base(request) => Batch = batch;

    public List<InternalRequest> Batch { get; set; }
}

/// <summary>One batch item (PocketBase's <c>core.InternalRequest</c>).</summary>
public sealed class InternalRequest
{
    private JsonElement _bodyRaw;
    private JsonObject? _body;
    private bool _bodyRead;

    public InternalRequest() { }

    internal InternalRequest(string method, string url, Dictionary<string, string> headers, JsonElement body, Dictionary<string, List<IFormFile>>? files)
    {
        Method = method;
        Url = url;
        Headers = headers;
        _bodyRaw = body;
        Files = files;
    }

    public string Method { get; set; } = "";

    public string Url { get; set; } = "";

    public Dictionary<string, string> Headers { get; set; } = new(StringComparer.Ordinal);

    /// <summary>The item's body (null when none was sent). Uploaded files aren't in it; they come from the multipart body.</summary>
    public JsonObject? Body
    {
        get
        {
            if (!_bodyRead) (_body, _bodyRead) = (_bodyRaw.ValueKind == JsonValueKind.Object ? JsonNode.Parse(_bodyRaw.GetRawText(), documentOptions: Json.DeepOptions)!.AsObject() : null, true);
            return _body;
        }
        set => (_body, _bodyRead) = (value, true);
    }

    /// <summary>The item's uploads ("requests.N.field" in a multipart body), by field name.</summary>
    internal Dictionary<string, List<IFormFile>>? Files { get; }

    // The body as the default action reads it: the request's own value, unless a handler read or set it.
    internal JsonElement BodyElement =>
        !_bodyRead ? _bodyRaw : _body is null ? default : Json.Parse(Json.Write(_body)).RootElement.Clone();
}
