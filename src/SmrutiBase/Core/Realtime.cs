using System.Buffers;
using System.Collections.Concurrent;
using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.AspNetCore.Http.Features;

namespace SmrutiBase;

/// <summary>
/// A realtime (SSE) client, ported from PocketBase's <c>subscriptions.DefaultClient</c>: its id, subscriptions, a
/// key-value store and its outgoing messages. The store's "auth" key is the signed-in record (a <see cref="Rec"/>) and
/// "pbRealtimeClientIP" the IP it connected from, as in PocketBase.
/// </summary>
public sealed class RealtimeClient
{
    /// <summary>The store key of the client's signed-in record (PocketBase's <c>apis.RealtimeClientAuthKey</c>).</summary>
    public const string AuthKey = "auth";

    /// <summary>The store key of the IP the client connected from (PocketBase's <c>apis.RealtimeClientIPKey</c>).</summary>
    public const string IpKey = "pbRealtimeClientIP";

    private readonly Lock _gate = new();
    private Dictionary<string, object?>? _store;
    private volatile RealtimeSubscription[] _subscriptions = [];
    private readonly CancellationTokenSource _discarded = new();

    /// <summary>A new client with a random 40-character id.</summary>
    internal RealtimeClient() : this(Ids.NewSecret(40)) { }

    internal RealtimeClient(string id)
    {
        Id = id;
        IdLine = Encoding.UTF8.GetBytes("id:" + id + "\n");
    }

    public string Id { get; }

    internal byte[] IdLine { get; }

    /// <summary>The signed-in record and its collection (the store's "auth"), for the rules of the record events it gets.</summary>
    internal volatile AuthInfo? Auth;

    /// <summary>The IP the client connected from (the store's "pbRealtimeClientIP"), for the OAuth2 redirect check.</summary>
    internal string Ip = "";

    /// <summary>OAuth2 redirects waiting for a confirmation, by their key (see OAuth2Api); guarded by its own lock.</summary>
    internal readonly Dictionary<string, object> PendingOAuth2 = new(StringComparer.Ordinal);

    internal Channel<(string Event, byte[] Data)> Out { get; } = Channel.CreateBounded<(string, byte[])>(
        new BoundedChannelOptions(1024) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });

    internal CancellationToken DiscardedToken => _discarded.Token;

    /// <summary>The current subscriptions, in the order they were added.</summary>
    internal RealtimeSubscription[] Current => _subscriptions;

    /// <summary>The client's subscriptions by key, all of them or those whose key (with a "?" added) starts with one of <paramref name="prefixes"/>.</summary>
    public IReadOnlyDictionary<string, RealtimeSubscription> Subscriptions(params string[] prefixes)
    {
        var result = new Dictionary<string, RealtimeSubscription>(StringComparer.Ordinal);
        foreach (var sub in _subscriptions)
            if (prefixes.Length == 0 || Array.Exists(prefixes, p => sub.KeyQ.StartsWith(p, StringComparison.Ordinal))) result[sub.Key] = sub;
        return result;
    }

    /// <summary>Adds subscriptions ("posts/*", "posts/RECORD_ID?options={...}"); empty keys are skipped, a key already there gets its new options.</summary>
    public void Subscribe(params string[] subs)
    {
        lock (_gate)
        {
            var list = new List<RealtimeSubscription>(_subscriptions);
            foreach (var key in subs)
            {
                if (string.IsNullOrEmpty(key)) continue;
                var sub = Realtime.ParseSubscription(key);
                var at = list.FindIndex(x => x.Key == key);
                if (at >= 0) list[at] = sub;
                else list.Add(sub);
            }
            _subscriptions = [.. list];
        }
    }

    /// <summary>Removes the given subscriptions, or all of them when none is given.</summary>
    public void Unsubscribe(params string[] subs)
    {
        lock (_gate)
            _subscriptions = subs.Length == 0 ? [] : [.. _subscriptions.Where(x => Array.IndexOf(subs, x.Key) < 0)];
    }

    /// <summary>Whether the client subscribed to exactly this key ("@oauth2?options=..." isn't "@oauth2").</summary>
    public bool HasSubscription(string sub)
    {
        foreach (var x in _subscriptions) if (x.Key == sub) return true;
        return false;
    }

    /// <summary>A stored value ("auth" is the signed-in <see cref="Rec"/>, "pbRealtimeClientIP" the client's IP), or null.</summary>
    public object? Get(string key)
    {
        switch (key)
        {
            case AuthKey: return Auth?.Record;
            case IpKey: return Ip.Length == 0 ? null : Ip;
        }
        lock (_gate) return _store is not null && _store.TryGetValue(key, out var v) ? v : null;
    }

    /// <summary>Stores a value. "auth" takes the signed-in <see cref="Rec"/> (anything else is no auth); "pbRealtimeClientIP" an IP string.</summary>
    public void Set(string key, object? value)
    {
        switch (key)
        {
            case AuthKey: Auth = value is Rec rec ? new AuthInfo(rec.Collection, rec) : null; return;
            case IpKey: Ip = value as string ?? ""; return;
        }
        lock (_gate) (_store ??= new(StringComparer.Ordinal))[key] = value;
    }

    public void Unset(string key)
    {
        switch (key)
        {
            case AuthKey: Auth = null; return;
            case IpKey: Ip = ""; return;
        }
        lock (_gate) _store?.Remove(key);
    }

    /// <summary>Queues a message for the client (dropped once it is discarded).</summary>
    public void Send(RealtimeMessage m) => Send(m.Name, m.Data);

    internal void Send(string evt, byte[] data)
    {
        if (!IsDiscarded) Out.Writer.TryWrite((evt, data));
    }

    /// <summary>Ends the client: no more messages, and its connection closes.</summary>
    public void Discard()
    {
        if (_discarded.IsCancellationRequested) return;
        Out.Writer.TryComplete();
        try { _discarded.Cancel(); }
        catch (AggregateException) { /* a connection's own cancel callbacks; it is ending anyway */ }
    }

    public bool IsDiscarded => _discarded.IsCancellationRequested;
}

/// <summary>One subscription of a realtime client: the key as the SDK sent it ("posts/*?options={...}") with its decoded options (PocketBase's <c>subscriptions.SubscriptionOptions</c>).</summary>
public sealed class RealtimeSubscription
{
    internal RealtimeSubscription(string key, IReadOnlyDictionary<string, string> query, IReadOnlyDictionary<string, string> headers)
    {
        Key = key;
        KeyQ = key + "?";
        Query = query;
        Headers = headers;
    }

    public string Key { get; }

    /// <summary>The options' "query" values (expand, fields, filter, ...), as strings.</summary>
    public IReadOnlyDictionary<string, string> Query { get; }

    /// <summary>The options' "headers" values, names snake_cased ("X-Token" becomes "x_token").</summary>
    public IReadOnlyDictionary<string, string> Headers { get; }

    /// <summary>The key with a trailing "?", so "posts/*?" matches both "posts/*" and "posts/*?options=...".</summary>
    internal string KeyQ { get; }
}

/// <summary>
/// PocketBase's realtime protocol over Server-Sent Events:
/// GET /api/realtime -> "id:{clientId} event:PB_CONNECT"; POST /api/realtime {clientId, subscriptions};
/// events are named after the subscription key and carry {"action","record"}.
/// </summary>
internal sealed class Realtime
{
    // PocketBase checks its clients in chunks of 300, one goroutine for each. Each check of a rule is a query, so 300 in a
    // row took most of the time an event needed to arrive: with more CPUs the chunks are smaller (RESULTS section 3.7).
    // Public rules need no query, and splitting those checks up only cost CPU.
    private const int ChunkSize = 300, SmallestChunk = 30;

    private static int ChunkFor(int clients, Collection c) => string.IsNullOrEmpty(c.ListRule) && string.IsNullOrEmpty(c.ViewRule)
        ? ChunkSize
        : Math.Clamp(clients / Environment.ProcessorCount, SmallestChunk, ChunkSize);

    private readonly ConcurrentDictionary<string, RealtimeClient> _clients = new(StringComparer.Ordinal);
    private readonly AppState _app;

    public Realtime(AppState app) => _app = app;

    public int Count => _clients.Count;

    /// <summary>A connected client by its id (PocketBase's ClientById, minus discarded clients).</summary>
    internal RealtimeClient? FindClient(string id) => _clients.TryGetValue(id, out var c) && !c.IsDiscarded ? c : null;

    /// <summary>The connected clients (PocketBase's Broker.Clients).</summary>
    internal List<RealtimeClient> Clients() => [.. _clients.Values];

    /// <summary>A registered client by its id (PocketBase's Broker.ClientById), or null.</summary>
    internal RealtimeClient? ClientById(string id) => _clients.GetValueOrDefault(id);

    /// <summary>Adds a client, replacing one with its id (PocketBase's Broker.Register).</summary>
    internal void Register(RealtimeClient client) => _clients[client.Id] = client;

    /// <summary>Discards and removes a client, if there is one with this id (PocketBase's Broker.Unregister).</summary>
    internal void Unregister(string id)
    {
        if (_clients.TryRemove(id, out var client)) client.Discard();
    }

    /// <summary>Ends every SSE connection (after a restore); the SDK reconnects and subscribes again.</summary>
    public void DisconnectAll()
    {
        foreach (var c in _clients.Values) c.Discard();
    }

    /// <summary>
    /// GET /api/realtime (PocketBase's realtimeConnect): the SSE headers, then OnRealtimeConnectRequest, whose default
    /// action registers the client, sends PB_CONNECT and then its messages (each through OnRealtimeMessageSend) until the
    /// connection ends, is idle for <see cref="RealtimeConnectRequestEvent.IdleTimeout"/> or reaches its
    /// <see cref="RealtimeConnectRequestEvent.MaxTimeout"/>.
    /// </summary>
    public Task ConnectAsync(RequestEvent e)
    {
        var res = e.Response;
        res.ContentType = "text/event-stream";
        res.Headers.CacheControl = "no-store";
        res.Headers["X-Accel-Buffering"] = "no";
        // could be used as an optional cross-reference check in other API endpoints
        var client = new RealtimeClient { Ip = _app.Settings.RealIp(e.HttpContext) };
        return _app.App.RealtimeConnectRequestHook.Trigger(new RealtimeConnectRequestEvent(e, client), ServeConnectionAsync);
    }

    private async Task ServeConnectionAsync(RealtimeConnectRequestEvent ce)
    {
        var client = ce.Client;
        var ctx = ce.HttpContext;
        _clients[client.Id] = client;
        try
        {
            ctx.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
            var body = ctx.Response.BodyWriter;
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted, client.DiscardedToken);
            var token = cts.Token;
            var idleMs = Milliseconds(ce.IdleTimeout);
            var deadline = Environment.TickCount64 + Milliseconds(ce.MaxTimeout);
            Arm(cts, idleMs, deadline);
            try
            {
                var connect = new RealtimeMessage("PB_CONNECT", Encoding.UTF8.GetBytes("{\"clientId\":\"" + client.Id + "\"}"));
                if (!await DeliverAsync(ce, client, connect, body, token)) return;
                var reader = client.Out.Reader;
                while (await reader.WaitToReadAsync(token))
                {
                    if (_app.App.RealtimeMessageSendHook.Length > 0)
                    {
                        // each message through OnRealtimeMessageSend, flushed on its own, as PocketBase does
                        while (reader.TryRead(out var msg))
                            if (!await DeliverAsync(ce, client, new RealtimeMessage(msg.Event, msg.Data), body, token)) return;
                    }
                    else
                    {
                        while (reader.TryRead(out var msg)) Write(body, client, msg.Event, msg.Data);
                        await body.FlushAsync(token);
                    }
                    Arm(cts, idleMs, deadline);
                }
            }
            catch (OperationCanceledException)
            {
                // the client went away, was discarded, or a timeout ended the connection
            }
        }
        finally
        {
            _clients.TryRemove(new KeyValuePair<string, RealtimeClient>(client.Id, client));
            client.Discard();
        }
    }

    /// <summary>One message through OnRealtimeMessageSend (its default action writes and flushes it); false ends the connection.</summary>
    private async Task<bool> DeliverAsync(RealtimeConnectRequestEvent ce, RealtimeClient client, RealtimeMessage message, PipeWriter body, CancellationToken token)
    {
        try
        {
            await _app.App.RealtimeMessageSendHook.Trigger(new RealtimeMessageEvent(ce, client, message), async me =>
            {
                Write(body, me.Client, me.Message.Name, me.Message.Data);
                await body.FlushAsync(token);
            });
            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            // PocketBase logs "Realtime connection closed (failed to deliver ...)" at debug level and ends the connection
            return false;
        }
    }

    // The idle timer, re-armed after each write, never past the connection's maximum lifetime.
    private static void Arm(CancellationTokenSource cts, long idleMs, long deadline) =>
        cts.CancelAfter(TimeSpan.FromMilliseconds(Math.Clamp(Math.Min(idleMs, deadline - Environment.TickCount64), 0, uint.MaxValue - 1L)));

    private static long Milliseconds(TimeSpan t) => t <= TimeSpan.Zero ? 0 : (long)Math.Min(t.TotalMilliseconds, uint.MaxValue - 1L);

    private static void Write(PipeWriter body, RealtimeClient client, string evt, byte[] data)
    {
        body.Write(client.IdLine);
        body.Write("event:"u8);
        body.Write(Encoding.UTF8.GetBytes(evt));
        body.Write("\ndata:"u8);
        body.Write(data);
        body.Write("\n\n"u8);
    }

    /// <summary>
    /// POST /api/realtime (PocketBase's realtimeSetSubscriptions): a body that can't be bound, then the form's failed
    /// checks (clientId 1-255 characters, at most 1000 subscriptions of at most 2500 each), are plain 400s, the
    /// checks with their errors; only then is the client looked up. A guest client may sign in; any other change of
    /// its auth is refused. Then OnRealtimeSubscribeRequest, whose default action replaces the subscriptions.
    /// </summary>
    public async Task SubscribeAsync(RequestEvent e)
    {
        var ctx = e.HttpContext;
        var (clientId, topics) = await BindSubscribeFormAsync(ctx);
        var errors = new ErrorTree();
        if (RecordsApi.RequiredLength(clientId) is { } clientError) errors.Add("clientId", clientError);
        if (topics.Count > 1000)
            errors.Add("subscriptions", new FieldError("validation_length_too_long", "The length must be no more than 1000.", [new("max", 1000), new("min", 0)]));
        else
            for (var i = 0; i < topics.Count; i++)
                if (topics[i].EnumerateRunes().Count() > 2500)
                    errors.Child("subscriptions").Add(i.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        new FieldError("validation_length_too_long", "The length must be no more than 2500.", [new("max", 2500), new("min", 0)]));
        if (!errors.IsEmpty) throw new ApiException(400, ApiException.Generic, tree: errors);
        if (!_clients.TryGetValue(clientId, out var client))
            throw new ApiException(404, "Missing or invalid client id.") { Details = $"no client associated with connection ID {Payload.GoQuote(clientId)}" };

        // for now only guest -> auth upgrades are allowed; any other auth change is refused
        if (client.Auth is { } current && !SameAuth(current, Req.Auth(ctx)))
            throw ApiException.Forbidden("The current and the previous request authorization don't match.");

        await _app.App.RealtimeSubscribeRequestHook.Trigger(new RealtimeSubscribeRequestEvent(e, client, topics), se =>
        {
            se.Client.Auth = Req.Auth(se.HttpContext);
            se.Client.Unsubscribe();
            se.Client.Subscribe([.. se.Subscriptions]);
            return RecordsApi.WriteAfterSuccessTx(true, _app, () =>
            {
                RequestEvent.WriteStatus(ctx, 204);
                return Task.CompletedTask;
            });
        });
    }

    // PocketBase's realtimeSubscribeForm, as BindBody decodes a body into it.
    private static readonly GoShape SubscribeForm = GoShape.Struct("apis.realtimeSubscribeForm",
        ("clientId", GoShape.String), ("subscriptions", GoShape.Slice(GoShape.String)));

    // The clientId and subscriptions as Go binds them into realtimeSubscribeForm (a null topic is ""). The route
    // answers a body it can't bind with the plain 400, Go's error text going to the request log.
    private static async Task<(string ClientId, List<string> Topics)> BindSubscribeFormAsync(HttpContext ctx)
    {
        try
        {
            using var payload = await Payload.ReadAsync(ctx);
            payload.BindForm(SubscribeForm);
            var clientId = payload.String("clientId");
            var topics = new List<string>();
            if (payload.Struct("subscriptions", null, out var fromForm) is { ValueKind: JsonValueKind.Array or JsonValueKind.String } sent)
            {
                if (sent.ValueKind == JsonValueKind.String) topics.Add(sent.GetString()!); // one form value
                else
                    foreach (var item in sent.EnumerateArray())
                        topics.Add(item.ValueKind == JsonValueKind.String ? item.GetString()! : "");
            }
            return (clientId, topics);
        }
        catch (Exception ex) when (ex is BodyLoadException or ApiException or BodyReadException)
        {
            throw new ApiException(400, ApiException.Generic) { Details = (ex as BodyLoadException)?.MessageFor(SubscribeForm) ?? ex.Message };
        }
    }

    /// <summary>
    /// Reads the "options" query parameter of a subscription key, like PocketBase's subscriptions client:
    /// {"query": {...}, "headers": {...}}, values cast to strings, header names snake_cased ("X-Token" -> "x_token").
    /// </summary>
    internal static RealtimeSubscription ParseSubscription(string key)
    {
        var query = new Dictionary<string, string>(StringComparer.Ordinal);
        var headers = new Dictionary<string, string>(StringComparer.Ordinal);
        var q = key.IndexOf('?');
        string? raw = null;
        if (q >= 0)
        {
            var hash = key.IndexOf('#', q);
            var qs = hash < 0 ? key[(q + 1)..] : key[(q + 1)..hash];
            foreach (var pair in qs.Split('&'))
            {
                var eq = pair.IndexOf('=');
                var name = eq < 0 ? pair : pair[..eq];
                if (Unescape(name) != "options") continue;
                raw = Unescape(eq < 0 ? "" : pair[(eq + 1)..]);
                break;
            }
        }
        if (!string.IsNullOrEmpty(raw))
        {
            try
            {
                using var doc = Json.Parse(raw);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    if (doc.RootElement.TryGetProperty("query", out var qo) && qo.ValueKind == JsonValueKind.Object)
                        foreach (var p in qo.EnumerateObject()) query[p.Name] = CastString(p.Value);
                    if (doc.RootElement.TryGetProperty("headers", out var ho) && ho.ValueKind == JsonValueKind.Object)
                        foreach (var p in ho.EnumerateObject()) headers[Snakecase(p.Name)] = CastString(p.Value);
                }
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException) // the latter: half of a surrogate pair
            {
                // PocketBase ignores options it can't decode, but keeps those before the mistake
            }
        }
        return new RealtimeSubscription(key, query, headers);

        static string Unescape(string v)
        {
            try { return Uri.UnescapeDataString(v.Replace('+', ' ')); }
            catch (UriFormatException) { return v; }
        }
    }

    /// <summary>Go's cast.ToString for a decoded JSON value: strings as they are, numbers in shortest form, objects and arrays as "".</summary>
    private static string CastString(JsonElement v) => v.ValueKind switch
    {
        JsonValueKind.String => v.GetString() ?? "",
        JsonValueKind.Number => v.GetDouble().ToString("R", System.Globalization.CultureInfo.InvariantCulture),
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        _ => "",
    };

    /// <summary>PocketBase's inflector.Snakecase: split on non-word characters and underscores, then at lower-to-upper changes.</summary>
    internal static string Snakecase(string str)
    {
        var sb = new StringBuilder(str.Length + 4);
        foreach (var word in System.Text.RegularExpressions.Regex.Split(str, @"[\W_]+", System.Text.RegularExpressions.RegexOptions.ECMAScript))
        {
            if (word.Length == 0) continue;
            if (sb.Length > 0) sb.Append('_');
            for (var i = 0; i < word.Length; i++)
            {
                if (char.IsUpper(word[i]) && i > 0 && !char.IsUpper(word[i - 1])) sb.Append('_');
                sb.Append(word[i]);
            }
        }
        return sb.ToString().ToLowerInvariant();
    }

    // PocketBase's isSameAuth: the same record id in the same collection (by id: a saved collection is a new object here).
    private static bool SameAuth(AuthInfo? a, AuthInfo? b) =>
        a is null ? b is null : b is not null && a.Id == b.Id && a.Collection.Id == b.Collection.Id;

    /// <summary>Sends a record event to every client whose subscription, rule and filter allow it (waits, like PocketBase).</summary>
    public Task BroadcastAsync(Rec rec, string action)
    {
        if (_app.App.RecordEnrichHook.Length > 0) return SendAsync(PrepareEnrichedAsync(rec, action));
        Prepare(rec, action)?.Invoke();
        return Task.CompletedTask;

        static async Task SendAsync(Task<Action?> prepared) => (await prepared)?.Invoke();
    }

    /// <summary>
    /// PocketBase's realtimeUpdateClientsAuth, after an auth record is saved: clients signed in as it get the new
    /// record, or become guests when its tokenKey changed (their token no longer works).
    /// </summary>
    internal void UpdateClientsAuth(Rec rec)
    {
        foreach (var client in _clients.Values)
        {
            if (client.Auth is not { } a || a.Id != rec.Id || a.Collection.Name != rec.Collection.Name) continue;
            if (Equals(a.Record.RawGet("tokenKey"), rec.RawGet("tokenKey"))) client.Auth = new AuthInfo(rec.Collection, rec.Clone());
            else UnsetAuth(client);
        }
    }

    /// <summary>PocketBase's realtimeUnsetClientsAuthByRecordModelOrProxy: clients signed in as a deleted record become guests.</summary>
    internal void UnsetClientsAuth(Rec rec)
    {
        foreach (var client in _clients.Values)
            if (client.Auth is { } a && a.Id == rec.Id && a.Collection.Name == rec.Collection.Name) UnsetAuth(client);
    }

    // client.Unset(RealtimeClientAuthKey): the next subscription request may set any auth again.
    private static void UnsetAuth(RealtimeClient client) => client.Auth = null;

    /// <summary>
    /// PocketBase's realtimeUnsetClientsAuthByCollection: clients signed in to the collection become guests (after the
    /// auth collection is deleted, or its auth token secret changed).
    /// </summary>
    internal void UnsetClientsAuth(Collection c)
    {
        foreach (var client in _clients.Values)
            if (client.Auth is { } a && a.Collection.Name == c.Name) UnsetAuth(client);
    }

    /// <summary>
    /// Works out every client's messages now, against the current database state, and returns the action that sends
    /// them (null when nobody gets one). Deletes are prepared before the row goes, like PocketBase's "dry cache".
    /// </summary>
    public Task<Action?> PrepareAsync(Rec rec, string action) =>
        _app.App.RecordEnrichHook.Length == 0 ? Task.FromResult(Prepare(rec, action)) : PrepareEnrichedAsync(rec, action);

    // PocketBase's subscriptionRuleMap; "name?" is the deprecated form of "name/*".
    private static (string Prefix, string? Rule)[] RuleMap(Rec rec)
    {
        var c = rec.Collection;
        return
        [
            (c.Name + "/" + rec.Id + "?", c.ViewRule), (c.Id + "/" + rec.Id + "?", c.ViewRule),
            (c.Name + "/*?", c.ListRule), (c.Id + "/*?", c.ListRule),
            (c.Name + "?", c.ListRule), (c.Id + "?", c.ListRule),
        ];
    }

    // Whether the subscription is about the record, and the collection rule that applies.
    private static bool Matches(RealtimeSubscription sub, (string Prefix, string? Rule)[] rules, out string? rule)
    {
        foreach (var (prefix, r) in rules)
            if (sub.KeyQ.StartsWith(prefix, StringComparison.Ordinal))
            {
                rule = r;
                return true;
            }
        rule = null;
        return false;
    }

    private static RequestInfo SubscriptionScope(RealtimeClient client, RealtimeSubscription sub) =>
        new() { Auth = client.Auth, Context = "realtime", Method = "GET", Query = sub.Query, Headers = sub.Headers };

    private Action? Prepare(Rec rec, string action)
    {
        if (_clients.IsEmpty) return null;
        var c = rec.Collection;
        var rules = RuleMap(rec);
        var all = _clients.Values.ToArray();
        var messages = new List<(RealtimeClient Client, string Key, byte[] Data)>();
        var lockObj = new object();
        byte[]? guestJson = null, superJson = null;

        byte[] PayloadFor(RealtimeSubscription sub, RequestInfo info)
        {
            sub.Query.TryGetValue("expand", out var expand);
            sub.Query.TryGetValue("fields", out var fields);
            // A client the auth collection's manageRule allows sees the record's email (PocketBase checks it per client).
            var managed = c.IsAuth && !info.Superuser && info.Auth?.Id != rec.Id && !string.IsNullOrEmpty(c.Auth.ManageRule) &&
                          AuthAccess.CanAccessRecord(_app, rec, info, c.Auth.ManageRule);
            if (string.IsNullOrEmpty(expand) && string.IsNullOrEmpty(fields) && !managed)
            {
                if (c.IsAuth) return Build(rec, action, info.Auth, null);
                lock (lockObj)
                    return info.Superuser ? superJson ??= Build(rec, action, info.Auth, null) : guestJson ??= Build(rec, action, null, null);
            }
            var clean = rec.Clone();
            clean.ShowEmail = managed;
            // with no enrich handler the expand never waits (PrepareAsync sends the other case to PrepareEnrichedAsync)
            // PocketBase logs failed expands here at debug level only
            if (!string.IsNullOrEmpty(expand)) _ = Expander.ApplyAsync(_app, info, [clean], expand).GetAwaiter().GetResult();
            return BuildPicked(clean, action, info.Auth, sub, fields);
        }

        void Work(RealtimeClient[] chunk)
        {
            List<(RealtimeClient, string, byte[])>? found = null;
            foreach (var client in chunk)
            {
                foreach (var sub in client.Current)
                {
                    if (!Matches(sub, rules, out var rule)) continue;
                    var info = SubscriptionScope(client, sub);
                    if (!CanAccess(rec, rule, info)) continue;
                    (found ??= []).Add((client, sub.Key, PayloadFor(sub, info)));
                }
            }
            if (found is not null) lock (lockObj) messages.AddRange(found);
        }

        // Inside a batch transaction nothing may run in parallel on the database.
        var size = ChunkFor(all.Length, c);
        if (_app.Data.InTransaction || all.Length <= size) Work(all);
        else Parallel.ForEach(all.Chunk(size), Work);
        if (messages.Count == 0) return null;
        return () =>
        {
            foreach (var (client, key, data) in messages) client.Send(key, data);
        };
    }

    /// <summary>
    /// <see cref="Prepare"/> with an OnRecordEnrich handler bound (PocketBase's broadcastRecord): each subscription
    /// gets a fresh copy of the record, which goes through the enrich hooks (hidden fields already shown to superusers;
    /// ?expand and the email rule in their default action). A record a handler fails on isn't sent to that client.
    /// </summary>
    private async Task<Action?> PrepareEnrichedAsync(Rec rec, string action)
    {
        if (_clients.IsEmpty) return null;
        var rules = RuleMap(rec);
        var all = _clients.Values.ToArray();
        var messages = new List<(RealtimeClient Client, string Key, byte[] Data)>();

        async Task Work(RealtimeClient[] chunk)
        {
            List<(RealtimeClient, string, byte[])>? found = null;
            foreach (var client in chunk)
            {
                foreach (var sub in client.Current)
                {
                    if (!Matches(sub, rules, out var rule)) continue;
                    var info = SubscriptionScope(client, sub);
                    if (!CanAccess(rec, rule, info)) continue;
                    if (await EnrichedPayloadAsync(rec, action, sub, info) is { } data) (found ??= []).Add((client, sub.Key, data));
                }
            }
            if (found is not null) lock (messages) messages.AddRange(found);
        }

        // Inside a batch transaction nothing may run in parallel on the database.
        if (_app.Data.InTransaction || all.Length <= ChunkSize) foreach (var chunk in all.Chunk(ChunkSize)) await Work(chunk);
        else await Parallel.ForEachAsync(all.Chunk(ChunkSize), async (chunk, _) => await Work(chunk));
        if (messages.Count == 0) return null;
        return () =>
        {
            foreach (var (client, key, data) in messages) client.Send(key, data);
        };
    }

    private async Task<byte[]?> EnrichedPayloadAsync(Rec rec, string action, RealtimeSubscription sub, RequestInfo info)
    {
        var c = rec.Collection;
        var clean = rec.Fresh();
        sub.Query.TryGetValue("expand", out var expand);
        sub.Query.TryGetValue("fields", out var fields);
        try
        {
            await _app.App.TriggerRecordEnrichAsync(info, [clean], async () =>
            {
                if (!string.IsNullOrEmpty(expand)) _ = await Expander.ApplyAsync(_app, info, [clean], expand);
                // the auth record's owner, superusers and the clients its manageRule allows see the email
                if (c.IsAuth && (info.Superuser || (info.Auth is { } a && a.Id == clean.Id && a.Collection.Id == c.Id) ||
                                 (!string.IsNullOrEmpty(c.Auth.ManageRule) && AuthAccess.CanAccessRecord(_app, clean, info, c.Auth.ManageRule))))
                    clean.IgnoreEmailVisibility(true);
            });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // PocketBase logs "[broadcastRecord] record enrich error" at debug level and skips the client
            Console.Error.WriteLine($"[debug] realtime enrich error {c.Name}/{rec.Id} ({sub.Key}): {ex.Message}");
            return null;
        }
        return BuildPicked(clean, action, info.Auth, sub, fields);
    }

    /// <summary>PocketBase's realtimeCanAccessRecord: the collection rule on the stored row, then the subscription's own filter.</summary>
    private bool CanAccess(Rec rec, string? rule, RequestInfo info)
    {
        try
        {
            if (!info.Superuser)
            {
                if (rule is null) return false;
                if (rule.Length > 0 && !_app.Records.CanAccess(rec, rule, info, _app.Collections)) return false;
            }
            if (!info.Query.TryGetValue("filter", out var filter) || filter.Length == 0) return true;
            if (!info.Superuser)
                foreach (var param in (string[])["filter", "sort"])
                    if (info.Query.TryGetValue(param, out var v) && (v.Contains("@collection.", StringComparison.Ordinal) || v.Contains("@request.", StringComparison.Ordinal)))
                        return false;
            return _app.Records.CanAccess(rec, filter, info, _app.Collections, allowHidden: info.Superuser);
        }
        catch (Exception ex) when (ex is FilterException or StoredValueException or Microsoft.Data.Sqlite.SqliteException)
        {
            return false;
        }
    }

    // A ?fields= that can't be read, or a modifier that fails, leaves the record whole and is logged, as in PocketBase.
    private byte[] BuildPicked(Rec rec, string action, AuthInfo? viewer, RealtimeSubscription sub, string? fields)
    {
        try { return Build(rec, action, viewer, Picker.Parse(fields)); }
        catch (Exception ex) when (ex is PickerException or PickerDataException)
        {
            _app.App.Logger().Debug("[broadcastRecord] pick fields error", "id", rec.Id, "collectionName", rec.Collection.Name, "sub", sub.Key, "fields", fields, "error", ex.Message);
            return Build(rec, action, viewer, null);
        }
    }

    private static byte[] Build(Rec rec, string action, AuthInfo? viewer, Picker? picker) => Json.WriteBytes(w =>
    {
        w.WriteStartObject(); // PocketBase's recordData: "record" first, then "action"
        w.WritePropertyName("record");
        RecordJson.Write(w, rec, viewer, picker);
        w.WriteString("action", action);
        w.WriteEndObject();
    });
}
