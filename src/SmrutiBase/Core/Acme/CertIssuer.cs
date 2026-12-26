using System.Collections.Concurrent;
using System.Net.Security;

namespace SmrutiBase.Acme;

/// <summary>
/// Gets a certificate from the authority (autocert's authorizedCert and verifyRFC): the account, an order for the domain,
/// the proof that the domain leads here, then the certificate. The authority proves it by a TLS connection to port 443
/// ("tls-alpn-01") or, when that fails, by a request to port 80 ("http-01"); this class holds the answers to both.
/// </summary>
internal sealed class CertIssuer(CertCache cache, string directoryUrl, TimeProvider time)
{
    private const string AccountName = "acme_account+key";
    private const string PathPrefix = "/.well-known/acme-challenge/";

    private readonly ConcurrentDictionary<string, SslServerAuthenticationOptions> _tls = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _http = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _clientLock = new(1);
    private AcmeKey? _key;
    private AcmeClient? _client;

    /// <summary>Whether port 80 is ours, so that a check can come there too (autocert's tryHTTP01).</summary>
    public bool HttpCheck { get; set; }

    /// <summary>What a check over TLS is answered with, or null.</summary>
    public SslServerAuthenticationOptions? TlsAnswer(string domain) => _tls.GetValueOrDefault(domain);

    /// <summary>What a check over HTTP is answered with, or null.</summary>
    public string? HttpAnswer(string path) => _http.GetValueOrDefault(path);

    public async Task<HostCertificate> IssueAsync(string domain, bool rsa, AcmeContext ctx)
    {
        var client = await ClientAsync(ctx);
        var pending = new List<string>();
        try
        {
            var order = await ProveAsync(client, domain, pending, ctx);
            // A new key for each certificate. (autocert keeps the old one when it renews.)
            using var key = AcmeKey.Generate(rsa);
            var chain = await client.CertificateAsync(order, key.Request(domain).CreateSigningRequest(), ctx);
            return HostCertificate.Create(domain, key, chain, time.GetUtcNow());
        }
        finally
        {
            if (pending.Count > 0) Routine.FireAndForget(() => TakeBackAsync(client, pending));
        }
    }

    /// <summary>autocert's acmeClient: the account key from the folder, or a new one, and its account.</summary>
    private async Task<AcmeClient> ClientAsync(AcmeContext ctx)
    {
        try { await _clientLock.WaitAsync(ctx.Token); }
        catch (OperationCanceledException) { throw new AcmeTimeoutException("acme: the time for this certificate was over"); }
        try
        {
            if (_client is { } ready) return ready;
            if (_key is null)
            {
                // A key that can't be read is replaced: it only means a new account, where autocert would fail for ever.
                var key = cache.Read(AccountName) is { } stored ? AcmeKey.FromPem(stored) : null;
                if (key is null)
                {
                    key = AcmeKey.Generate();
                    cache.Write(AccountName, key.ToPem());
                }
                _key = key;
            }
            var client = new AcmeClient(_key, directoryUrl, time);
            await client.RegisterAsync(ctx);
            return _client = client;
        }
        finally { _clientLock.Release(); }
    }

    /// <summary>
    /// verifyRFC: an order whose checks have passed. A failed check ends its order, so the next kind of check gets a new
    /// one. When none is left, the error says what the authority saw each time; autocert forgets that.
    /// </summary>
    private async Task<AcmeOrder> ProveAsync(AcmeClient client, string domain, List<string> pending, AcmeContext ctx)
    {
        string[] kinds = HttpCheck ? ["tls-alpn-01", "http-01"] : ["tls-alpn-01"];
        var next = 0;
        var seen = new List<string>();
        for (var orders = 0; orders < kinds.Length + 2; orders++)
        {
            var order = await client.OrderAsync(domain, ctx);
            if (order.Status == "ready") return order;
            if (order.Status != "pending") throw new AcmeException($"acme/autocert: invalid new order status \"{order.Status}\"; order URL: \"{order.Url}\"");
            var failed = false;
            foreach (var url in order.Authorizations)
            {
                var authorization = await client.AuthorizationAsync(url, ctx);
                if (authorization.Status != "pending") continue;
                AcmeChallenge? challenge = null;
                while (challenge is null && next < kinds.Length)
                {
                    var kind = kinds[next++];
                    challenge = authorization.Challenges.FirstOrDefault(c => c.Type == kind);
                }
                if (challenge is null)
                {
                    pending.Add(url);
                    throw new AcmeException(seen.Count > 0 ? string.Join("; ", seen)
                        : $"acme/autocert: unable to satisfy \"{url}\" for domain \"{domain}\": no viable challenge type found");
                }
                try
                {
                    await CheckAsync(client, domain, url, challenge, ctx);
                }
                catch (AcmeException e) when (e is not AcmeTimeoutException)
                {
                    seen.Add($"{challenge.Type}: {e.Message}");
                    failed = true;
                    break;
                }
            }
            if (failed) continue;
            try { return await client.WaitOrderAsync(order.Url, ctx); }
            catch (AcmeException e) when (e is not AcmeTimeoutException) { seen.Add(e.Message); }
        }
        throw new AcmeException(string.Join("; ", seen));
    }

    /// <summary>autocert's fulfill, with Accept and WaitAuthorization: the answer is there only while the check runs.</summary>
    private async Task CheckAsync(AcmeClient client, string domain, string url, AcmeChallenge challenge, AcmeContext ctx)
    {
        var answer = $"{challenge.Token}.{_key!.Thumbprint()}";
        var path = PathPrefix + challenge.Token;
        if (challenge.Type == "http-01") _http[path] = answer;
        else _tls[domain] = HostCertificate.ForCheck(domain, answer, time.GetUtcNow());
        try
        {
            await client.AcceptAsync(challenge, ctx);
            await client.WaitAuthorizationAsync(url, ctx);
        }
        finally
        {
            _http.TryRemove(path, out _);
            if (challenge.Type != "http-01") _tls.TryRemove(domain, out _);
        }
    }

    /// <summary>autocert's deactivatePendingAuthz.</summary>
    private async Task TakeBackAsync(AcmeClient client, List<string> urls)
    {
        using var end = new CancellationTokenSource(TimeSpan.FromMinutes(5), time);
        var ctx = new AcmeContext(end.Token, time.GetUtcNow() + TimeSpan.FromMinutes(5));
        foreach (var url in urls)
        {
            try
            {
                if ((await client.AuthorizationAsync(url, ctx)).Status == "pending") await client.DeactivateAsync(url, ctx);
            }
            catch (AcmeException) { } // it ends by itself after some days
        }
    }
}
