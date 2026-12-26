using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SmrutiBase.GoHttp;

namespace SmrutiBase.Acme;

/// <summary>Why a certificate couldn't be had, in the words of Go's acme and autocert packages where they have some.</summary>
internal class AcmeException(string message) : Exception(message)
{
    /// <summary>How long the certificate authority asks to be left alone (Retry-After), or null.</summary>
    public TimeSpan? RetryAfter { get; init; }
}

/// <summary>The time for a certificate was over before the authority had finished.</summary>
internal sealed class AcmeTimeoutException(string message) : AcmeException(message);

/// <summary>The certificate authority couldn't be reached, or the connection broke.</summary>
internal sealed class AcmeConnectionException(string message) : AcmeException(message);

/// <summary>An error answer of the certificate authority (acme.Error, RFC 7807).</summary>
internal sealed class AcmeProblem(int status, string type, string detail, IReadOnlyList<string> subproblems) : AcmeException(Text(status, type, detail, subproblems))
{
    public int Status => status;
    public string Type => type;

    private static string Text(int status, string type, string detail, IReadOnlyList<string> subproblems) =>
        $"{status} {type}: {detail}" + (subproblems.Count == 0 ? "" : "; subproblems:" + string.Concat(subproblems.Select(s => "\n\t" + s)));
}

/// <summary>What one certificate may take: a token that ends it, and the time by which it must be there.</summary>
internal readonly record struct AcmeContext(CancellationToken Token, DateTimeOffset Deadline);

internal sealed record AcmeChallenge(string Url, string Type, string Token);

internal sealed record AcmeAuthorization(string Url, string Status, IReadOnlyList<AcmeChallenge> Challenges);

internal sealed record AcmeOrder(string Url, string Status, IReadOnlyList<string> Authorizations, string FinalizeUrl, string CertificateUrl);

/// <summary>
/// A client of a certificate authority that speaks ACME (RFC 8555), such as Let's Encrypt: a port of Go's
/// golang.org/x/crypto/acme as autocert uses it (v0.62.0), on the port of Go's HTTP client, so a proxy in the
/// environment works as it does for PocketBase.
/// </summary>
internal sealed class AcmeClient(AcmeKey key, string directoryUrl, TimeProvider time)
{
    public const string LetsEncryptUrl = "https://acme-v02.api.letsencrypt.org/directory";

    private const int MaxChain = 5, MaxNonces = 100;
    private const int MaxChainBytes = (1 << 20) * MaxChain;

    private readonly Lock _nonceLock = new();
    private readonly Stack<string> _nonces = new();
    private Directory? _directory;
    private string? _account;

    private sealed record Directory(string NewAccount, string NewOrder, string NewNonce, string Terms);

    private sealed record Answer(int Status, GoHeader Header, byte[] Body)
    {
        public JsonElement Json(string what)
        {
            try
            {
                using var document = SmrutiBase.Json.Parse(Body);
                if (document.RootElement.ValueKind == JsonValueKind.Object) return document.RootElement.Clone();
            }
            catch (JsonException) { }
            throw new AcmeException($"acme: {what}: the answer isn't a JSON object");
        }
    }

    // ---- the calls ---------------------------------------------------------------------------------------------------

    /// <summary>
    /// Client.Discover and Client.Register: the authority's addresses, then the account of this key, made when there is
    /// none. Its terms of service are accepted, as PocketBase does (autocert.AcceptTOS).
    /// </summary>
    public async Task RegisterAsync(AcmeContext ctx)
    {
        if (_account is not null) return;
        var directory = await DiscoverAsync(ctx);
        var payload = directory.Terms.Length > 0 ? """{"termsOfServiceAgreed":true}""" : "{}";
        // 200: the account was there already
        var answer = await PostAsync(directory.NewAccount, payload, ctx, asKey: true, 200, 201);
        var account = answer.Header.Get("Location");
        if (account.Length == 0) throw new AcmeException("acme: invalid account response: no Location header");
        _account = account;
    }

    /// <summary>Client.AuthorizeOrder for one domain.</summary>
    public async Task<AcmeOrder> OrderAsync(string domain, AcmeContext ctx)
    {
        var directory = await DiscoverAsync(ctx);
        var payload = Json.Write(w =>
        {
            w.WriteStartObject();
            w.WriteStartArray("identifiers");
            w.WriteStartObject();
            w.WriteString("type", "dns");
            w.WriteString("value", domain);
            w.WriteEndObject();
            w.WriteEndArray();
            w.WriteEndObject();
        });
        return ReadOrder(await PostAsync(directory.NewOrder, payload, ctx, false, 201), "");
    }

    /// <summary>Client.GetAuthorization.</summary>
    public async Task<AcmeAuthorization> AuthorizationAsync(string url, AcmeContext ctx)
    {
        var json = (await PostAsync(url, null, ctx, false, 200)).Json("invalid response");
        var challenges = new List<AcmeChallenge>();
        foreach (var c in Items(json, "challenges")) challenges.Add(new(Text(c, "url"), Text(c, "type"), Text(c, "token")));
        return new(url, Text(json, "status"), challenges);
    }

    /// <summary>Client.Accept: tells the authority to check now.</summary>
    public Task AcceptAsync(AcmeChallenge challenge, AcmeContext ctx) => PostAsync(challenge.Url, "{}", ctx, false, 200, 202);

    /// <summary>Client.RevokeAuthorization: takes back one that isn't needed any more, so it doesn't count as pending.</summary>
    public Task DeactivateAsync(string url, AcmeContext ctx) => PostAsync(url, """{"status":"deactivated"}""", ctx, false, 200);

    /// <summary>Client.WaitAuthorization: until the check has passed; a failed one throws what the authority saw.</summary>
    public async Task WaitAuthorizationAsync(string url, AcmeContext ctx)
    {
        while (true)
        {
            var answer = await PostAsync(url, null, ctx, false, 200, 202);
            var json = answer.Json("invalid response");
            switch (Text(json, "status"))
            {
                case "valid":
                    return;
                case "invalid":
                    var errors = new List<string>();
                    if (json.TryGetProperty("error", out var e) && ReadProblem(e, 0) is { } own) errors.Add(own.Message);
                    foreach (var c in Items(json, "challenges"))
                        if (c.ValueKind == JsonValueKind.Object && c.TryGetProperty("error", out var ce) && ReadProblem(ce, 0) is { } problem) errors.Add(problem.Message);
                    var name = json.TryGetProperty("identifier", out var id) ? Text(id, "value") : "";
                    throw new AcmeException($"acme: authorization error{(name.Length > 0 ? " for " + name : "")}: {string.Join("; ", errors)}");
            }
            await PauseAsync(answer, ctx, "acme: the certificate authority didn't finish its check in time");
        }
    }

    /// <summary>Client.WaitOrder: until the order is ready for its certificate, or has it.</summary>
    public async Task<AcmeOrder> WaitOrderAsync(string url, AcmeContext ctx)
    {
        while (true)
        {
            var answer = await PostAsync(url, null, ctx, false, 200);
            var order = ReadOrder(answer, url);
            if (order.Status is "ready" or "valid") return order;
            if (order.Status == "invalid") throw OrderError(answer, order);
            await PauseAsync(answer, ctx, "acme: the certificate authority didn't finish the order in time");
        }
    }

    /// <summary>
    /// Client.CreateCertFromOrder: sends the certificate request of a ready order and fetches the certificate with its
    /// chain, the certificate first.
    /// </summary>
    public async Task<List<byte[]>> CertificateAsync(AcmeOrder order, byte[] request, AcmeContext ctx)
    {
        if (order.Url.Length == 0) throw new AcmeException("acme: order URI is empty");
        if (order.FinalizeUrl.Length == 0) throw new AcmeException("acme: order finalize URL is empty");
        var answer = await PostAsync(order.FinalizeUrl, $$"""{"csr":"{{AcmeKey.Url64(request)}}"}""", ctx, false, 200);
        var done = ReadOrder(answer, order.Url);
        if (done.Status != "valid") done = await WaitOrderAsync(order.Url, ctx);
        if (done.Status != "valid") throw OrderError(answer, done);
        return ReadChain((await PostAsync(done.CertificateUrl, null, ctx, false, 200)).Body);
    }

    /// <summary>fetchCertRFC's reading of the chain.</summary>
    internal static List<byte[]> ReadChain(byte[] body)
    {
        if (body.Length > MaxChainBytes + MaxChainBytes / 33) throw new AcmeException("acme: certificate chain is too big");
        var chain = new List<byte[]>();
        var pem = Encoding.Latin1.GetString(body).AsSpan();
        while (PemEncoding.TryFind(pem, out var block))
        {
            var label = pem[block.Label];
            if (label is not "CERTIFICATE") throw new AcmeException($"acme: invalid PEM cert type \"{label}\"");
            chain.Add(Convert.FromBase64String(pem[block.Base64Data].ToString()));
            if (chain.Count > MaxChain) throw new AcmeException("acme: certificate chain is too long");
            pem = pem[block.Location.End..];
        }
        if (chain.Count == 0) throw new AcmeException("acme: certificate chain is empty");
        return chain;
    }

    // ---- what the answers hold ---------------------------------------------------------------------------------------

    private static string Text(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";

    private static IEnumerable<JsonElement> Items(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array ? v.EnumerateArray() : [];

    private static AcmeOrder ReadOrder(Answer answer, string url)
    {
        var json = answer.Json("error reading order");
        var location = answer.Header.Get("Location");
        return new(url.Length > 0 ? url : location, Text(json, "status"),
            [.. Items(json, "authorizations").Where(a => a.ValueKind == JsonValueKind.String).Select(a => a.GetString()!)],
            Text(json, "finalize"), Text(json, "certificate"));
    }

    private static AcmeException OrderError(Answer answer, AcmeOrder order)
    {
        var json = answer.Json("error reading order");
        var problem = json.TryGetProperty("error", out var e) ? ReadProblem(e, 0) : null;
        return new($"acme: order {order.Url} status: {order.Status}" + (problem is null ? "" : "; problem: " + problem.Message));
    }

    private static AcmeProblem? ReadProblem(JsonElement e, int status, TimeSpan? retryAfter = null)
    {
        if (e.ValueKind != JsonValueKind.Object) return null;
        if (e.TryGetProperty("status", out var s) && s.ValueKind == JsonValueKind.Number && s.TryGetInt32(out var own)) status = own;
        var under = new List<string>();
        foreach (var sub in Items(e, "subproblems"))
        {
            var about = sub.ValueKind == JsonValueKind.Object && sub.TryGetProperty("identifier", out var id) ? $"[{Text(id, "type")}: {Text(id, "value")}] " : "";
            under.Add($"{Text(sub, "type")}: {about}{Text(sub, "detail")}");
        }
        return new(status, Text(e, "type"), Text(e, "detail"), under) { RetryAfter = retryAfter };
    }

    /// <summary>responseError: an error answer, or its text when it isn't the JSON it should be.</summary>
    private AcmeProblem ResponseError(Answer answer)
    {
        var wait = RetryAfter(answer);
        try
        {
            using var document = Json.Parse(answer.Body);
            if (ReadProblem(document.RootElement, answer.Status, wait) is { } problem) return problem;
        }
        catch (JsonException) { }
        var text = Encoding.UTF8.GetString(answer.Body.AsSpan(0, Math.Min(answer.Body.Length, 1000)));
        return new(answer.Status, "", text.Length > 0 ? text : $"HTTP status {answer.Status}", []) { RetryAfter = wait };
    }

    // ---- requests ----------------------------------------------------------------------------------------------------

    private async Task<Directory> DiscoverAsync(AcmeContext ctx)
    {
        if (_directory is { } known) return known;
        for (var tries = 1; ; tries++)
        {
            var answer = await TrySendAsync("GET", directoryUrl, [], tries, ctx);
            if (answer is null) continue;
            if (answer.Status == 200)
            {
                KeepNonce(answer);
                var json = answer.Json("invalid directory");
                if (Text(json, "newOrder").Length == 0) throw new AcmeException("acme: server does not support the RFC 8555 version of ACME");
                var terms = json.TryGetProperty("meta", out var meta) ? Text(meta, "termsOfService") : "";
                return _directory = new(Text(json, "newAccount"), Text(json, "newOrder"), Text(json, "newNonce"), terms);
            }
            var error = ResponseError(answer);
            if (!IsRetriable(answer.Status) || !await BackoffAsync(tries, answer, ctx)) throw error;
        }
    }

    /// <summary>
    /// Client.post: a signed request, sent again while the authority is busy or refuses the nonce. The last answer's error
    /// is thrown when the time is over, or would be before the next try: Go waits until the end for nothing. A broken
    /// connection costs another try as well, where Go gives up: a request that did arrive has used its nonce, so it isn't
    /// taken twice.
    /// </summary>
    private async Task<Answer> PostAsync(string url, string? payload, AcmeContext ctx, bool asKey, params int[] want)
    {
        for (var tries = 1; ; tries++)
        {
            var nonce = await NonceAsync(ctx);
            var account = asKey ? null : _account ?? throw new AcmeException("acme: there is no account yet");
            var answer = await TrySendAsync("POST", url, key.SignRequest(payload, account, nonce, url), tries, ctx);
            if (answer is null) continue;
            KeepNonce(answer);
            if (want.Contains(answer.Status)) return answer;
            var error = ResponseError(answer);
            if (error.Type.EndsWith(":badNonce", StringComparison.OrdinalIgnoreCase))
            {
                lock (_nonceLock) _nonces.Clear();
            }
            else if (!IsRetriable(answer.Status)) throw error;
            if (!await BackoffAsync(tries, answer, ctx)) throw error;
        }
    }

    private static bool IsRetriable(int status) => status is <= 399 or >= 500 or 429;

    /// <summary>The answer, or null when the connection broke and it is worth another try (three in all).</summary>
    private async Task<Answer?> TrySendAsync(string method, string url, byte[] body, int tries, AcmeContext ctx)
    {
        try { return await SendAsync(method, url, body, ctx); }
        catch (AcmeConnectionException)
        {
            if (tries >= 3 || !await BackoffAsync(tries, null, ctx)) throw;
            return null;
        }
    }

    private async Task<Answer> SendAsync(string method, string url, byte[] body, AcmeContext ctx)
    {
        try
        {
            var request = GoHttpClient.NewRequest(method, GoStr.FromText(url), body);
            request.Header.Set("User-Agent", "SmrutiBase/" + SmrutiApp.AppVersion());
            if (method == "POST") request.Header.Set("Content-Type", "application/jose+json");
            var response = await GoHttpClient.DoAsync(request, ctx.Token);
            return new(response.StatusCode, response.Header, await response.ReadBodyAsync(ctx.Token));
        }
        catch (Exception e) when (e is GoNetError or OperationCanceledException)
        {
            if (ctx.Token.IsCancellationRequested) throw new AcmeTimeoutException($"acme: {method} {url}: the time for this certificate was over");
            throw new AcmeConnectionException("acme: " + e.Message);
        }
    }

    private void KeepNonce(Answer answer)
    {
        if (answer.Header.Get("Replay-Nonce") is not { Length: > 0 } nonce) return;
        lock (_nonceLock)
            if (_nonces.Count < MaxNonces) _nonces.Push(nonce);
    }

    /// <summary>popNonce and fetchNonce.</summary>
    private async Task<string> NonceAsync(AcmeContext ctx)
    {
        lock (_nonceLock)
            if (_nonces.TryPop(out var kept)) return kept;
        Answer? answer = null;
        for (var tries = 1; answer is null; tries++)
            answer = await TrySendAsync("HEAD", _directory is { NewNonce.Length: > 0 } d ? d.NewNonce : directoryUrl, [], tries, ctx);
        if (answer.Header.Get("Replay-Nonce") is { Length: > 0 } nonce) return nonce;
        throw answer.Status > 299 ? ResponseError(answer) : new AcmeException("acme: nonce not found");
    }

    /// <summary>defaultBackoff: 1, 2, 4, 8, then 10 seconds, or as long as the authority asks for; false when that is too long.</summary>
    private Task<bool> BackoffAsync(int tries, Answer? answer, AcmeContext ctx)
    {
        var jitter = TimeSpan.FromMilliseconds(Random.Shared.Next(1, 1001));
        var wait = (RetryAfter(answer) ?? TimeSpan.FromSeconds(Math.Min(10, 1 << Math.Clamp(tries - 1, 0, 30)))) + jitter;
        return WaitAsync(wait, ctx);
    }

    private async Task PauseAsync(Answer answer, AcmeContext ctx, string tooLong)
    {
        var wait = RetryAfter(answer) is { Ticks: > 0 } asked ? asked : TimeSpan.FromSeconds(1);
        if (!await WaitAsync(wait, ctx)) throw new AcmeTimeoutException(tooLong);
    }

    private async Task<bool> WaitAsync(TimeSpan wait, AcmeContext ctx)
    {
        if (time.GetUtcNow() + wait > ctx.Deadline) return false;
        try { await Task.Delay(wait > TimeSpan.Zero ? wait : TimeSpan.Zero, time, ctx.Token); }
        catch (OperationCanceledException) { return false; }
        return true;
    }

    /// <summary>The Retry-After header (seconds or a date), or null.</summary>
    private TimeSpan? RetryAfter(Answer? answer)
    {
        if (answer?.Header.Get("Retry-After") is not { Length: > 0 } value) return null;
        if (int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)) return TimeSpan.FromSeconds(seconds);
        return DateTimeOffset.TryParseExact(value, "r", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? at - time.GetUtcNow() : null;
    }
}
