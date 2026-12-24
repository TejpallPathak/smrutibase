using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace SmrutiBase.GoHttp;

/// <summary>An outgoing request, as net/http's Request as far as PocketBase's $http.send fills it.</summary>
internal sealed class GoHttpRequest
{
    public string Method = "GET";
    public NetUrl Url = null!;
    public string Host = "";
    public GoHeader Header = new();

    /// <summary>The body, or null for none (Go's NoBody: PocketBase's empty body).</summary>
    public byte[]? Body;

    public GoHttpRequest Clone() => (GoHttpRequest)MemberwiseClone();
}

/// <summary>A response: the status, the header and the body still to read.</summary>
internal sealed class GoHttpResponse
{
    public int StatusCode;
    public string Status = "", Proto = "";
    public int ProtoMajor, ProtoMinor;
    public GoHeader Header = new();
    public long ContentLength;
    public bool Close;
    public GoHttpRequest Request = null!;
    internal GoBody Body = null!;

    /// <summary>io.ReadAll of the body: what could be read (a failure ends it without an error, as PocketBase ignores it).</summary>
    public Task<byte[]> ReadBodyAsync(CancellationToken ct) => Body.ReadAllAsync(ct);

    /// <summary>The cookies of the Set-Cookie headers (Response.Cookies).</summary>
    public List<GoCookie> Cookies() => GoCookie.ReadSetCookies(Header);
}

/// <summary>
/// A port of Go's net/http client as http.DefaultClient uses it (Go 1.27): Client.Do with its redirects, the default
/// Transport (HTTP/1.1, keep-alive connections in a pool, gzip, the proxy from the environment, retries on a reused
/// connection) and the dialer (happy eyeballs, Go's errors). It answers what PocketBase's $http.send answers.
/// </summary>
internal static class GoHttpClient
{
    const string DefaultUserAgent = "Go-http-client/1.1";

    // ---- the request ---------------------------------------------------------------------------------------------------

    /// <summary>http.NewRequestWithContext with a body that is known in memory.</summary>
    public static GoHttpRequest NewRequest(string method, string url, byte[] body)
    {
        if (method.Length == 0) method = "GET";
        if (!ValidMethod(method)) throw new GoNetError("net/http: invalid method " + GoStr.Quote(method));
        var u = NetUrl.Parse(url);
        u.Host = RemoveEmptyPort(u.Host);
        return new GoHttpRequest { Method = method, Url = u, Host = u.Host, Body = body.Length == 0 ? null : body };
    }

    static bool ValidMethod(string method)
    {
        if (method.Length == 0) return false;
        foreach (var c in method)
            if (!GoHeader.IsTokenChar(c)) return false;
        return true;
    }

    static string RemoveEmptyPort(string host) =>
        host.LastIndexOf(':') > host.LastIndexOf(']') && host.EndsWith(':') ? host[..^1] : host;

    // ---- Client.Do -----------------------------------------------------------------------------------------------------

    /// <summary>
    /// Client.Do: the request and its redirects (at most 10). The response's body is still to be read. A failure is a
    /// *url.Error; the context's end is "context deadline exceeded".
    /// </summary>
    public static async Task<GoHttpResponse> DoAsync(GoHttpRequest req, CancellationToken ct)
    {
        var reqs = new List<GoHttpRequest>();
        GoHttpResponse? resp = null;
        var ireqHeader = req.Header.Clone();
        var redirectMethod = "";
        var includeBody = true;
        var stripSensitive = false;

        GoUrlError Uerr(GoNetError err)
        {
            var url = resp is not null ? resp.Request.Url.StripPassword() : req.Url.StripPassword();
            return new GoUrlError(UrlErrorOp(reqs[0].Method), url, err);
        }

        while (true)
        {
            if (reqs.Count > 0)
            {
                var loc = resp!.Header.Get("Location");
                if (loc.Length == 0) return resp;
                NetUrl u;
                try
                {
                    u = req.Url.ParseRef(loc);
                }
                catch (GoNetError e)
                {
                    await resp.Body.CloseAsync();
                    throw Uerr(new GoNetError("failed to parse Location header " + GoStr.Quote(loc) + ": " + e.GoText));
                }
                var ireq = reqs[0];
                var next = new GoHttpRequest { Method = redirectMethod, Url = u, Header = new GoHeader() };
                if (includeBody) next.Body = ireq.Body;
                if (!stripSensitive && reqs[0].Url.Host != next.Url.Host && !ShouldCopyHeaderOnRedirect(reqs[0].Url, next.Url))
                    stripSensitive = true;
                foreach (var (k, vv) in ireqHeader.Entries)
                {
                    var key = GoHeader.CanonicalKey(k);
                    var sensitive = key is "Authorization" or "Www-Authenticate" or "Cookie" or "Cookie2" or "Proxy-Authorization" or "Proxy-Authenticate";
                    var bodyHeader = key is "Content-Encoding" or "Content-Language" or "Content-Location" or "Content-Type";
                    if (!(sensitive && stripSensitive) && !(bodyHeader && !includeBody)) next.Header.SetValues(k, vv);
                }
                var reference = RefererForUrl(reqs[^1].Url, next.Url, next.Header.Get("Referer"));
                if (reference.Length > 0) next.Header.Set("Referer", reference);
                req = next;

                // the previous body: a small one is read so its connection can be used again
                const int maxBodySlurpSize = 2 << 10;
                if (resp.ContentLength == -1 || resp.ContentLength <= maxBodySlurpSize) await resp.Body.SlurpAsync(maxBodySlurpSize, ct);
                await resp.Body.CloseAsync();
                if (reqs.Count >= 10)
                {
                    var ue = Uerr(new GoNetError("stopped after 10 redirects"));
                    throw new GoUrlError(UrlErrorOp(reqs[0].Method), loc, ue.Err);
                }
            }

            reqs.Add(req);
            try
            {
                resp = await SendAsync(req, ct);
            }
            catch (GoNetError e)
            {
                resp = null;
                throw Uerr(e);
            }

            var (method, shouldRedirect, includeOnHop) = RedirectBehavior(req.Method, resp, reqs[0]);
            redirectMethod = method;
            if (!shouldRedirect) return resp;
            if (!includeOnHop) includeBody = false;
        }
    }

    static string UrlErrorOp(string method)
    {
        if (method.Length == 0) return "Get";
        if (GoStr.TryAsciiLower(method, out var lower)) return method[..1] + lower[1..];
        return method;
    }

    static (string Method, bool ShouldRedirect, bool IncludeBody) RedirectBehavior(string reqMethod, GoHttpResponse resp, GoHttpRequest ireq)
    {
        switch (resp.StatusCode)
        {
            case 301 or 302 or 303:
                return (reqMethod is "GET" or "HEAD" ? reqMethod : "GET", true, false);
            case 307 or 308:
                return (reqMethod, true, true);
        }
        return ("", false, false);
    }

    static bool ShouldCopyHeaderOnRedirect(NetUrl initial, NetUrl dest)
    {
        var ihost = IdnaAscii(initial.Hostname()).ToLowerInvariant();
        var dhost = IdnaAscii(dest.Hostname()).ToLowerInvariant();
        return IsDomainOrSubdomain(dhost, ihost);
    }

    static bool IsDomainOrSubdomain(string sub, string parent)
    {
        if (sub == parent) return true;
        if (sub.Contains(':') || sub.Contains('%')) return false;
        if (!sub.EndsWith(parent, StringComparison.Ordinal)) return false;
        return sub.Length > parent.Length && sub[sub.Length - parent.Length - 1] == '.';
    }

    static string RefererForUrl(NetUrl last, NetUrl next, string explicitRef)
    {
        if (last.Scheme == "https" && next.Scheme == "http") return "";
        if (explicitRef.Length > 0) return explicitRef;
        var referer = last.ToString();
        if (last.User is { } user)
        {
            var auth = user + "@";
            var i = referer.IndexOf(auth, StringComparison.Ordinal);
            if (i >= 0) referer = referer[..i] + referer[(i + auth.Length)..];
        }
        return referer;
    }

    /// <summary>The client's send: the URL's user info as Basic auth, then the transport.</summary>
    static async Task<GoHttpResponse> SendAsync(GoHttpRequest ireq, CancellationToken ct)
    {
        var req = ireq;
        if (req.Url.User is { } user && req.Header.Get("Authorization").Length == 0)
        {
            req = ireq.Clone();
            req.Header = ireq.Header.Clone();
            req.Header.Set("Authorization", "Basic " + BasicAuth(user.Username, user.Password));
        }
        try
        {
            var resp = await RoundTripAsync(req, ct);
            resp.Request = req;
            return resp;
        }
        catch (GoTlsHeaderError e) when (e.LooksLikeHttp)
        {
            throw new GoNetError("http: server gave HTTP response to HTTPS client");
        }
    }

    static string BasicAuth(string username, string password) => Convert.ToBase64String(GoStr.Bytes(username + ":" + password));

    // ---- Transport.roundTrip -------------------------------------------------------------------------------------------

    sealed class ConnectMethod
    {
        public NetUrl? Proxy;
        public string TargetScheme = "", TargetAddr = "";

        public string Key()
        {
            var proxy = "";
            var target = TargetAddr;
            if (Proxy is not null)
            {
                proxy = Proxy.ToString();
                if (Proxy.Scheme is "http" or "https" && TargetScheme == "http") target = "";
            }
            return proxy + "|" + TargetScheme + "|" + target;
        }

        public string Addr() => Proxy is not null ? CanonicalAddr(Proxy) : TargetAddr;

        public string ProxyAuth()
        {
            if (Proxy?.User is not { } user) return "";
            return "Basic " + BasicAuth(user.Username, user.Password);
        }

        public string TlsHost()
        {
            var h = TargetAddr;
            var colon = h.LastIndexOf(':');
            if (colon > h.LastIndexOf(']')) h = h[..colon];
            return h;
        }
    }

    static async Task<GoHttpResponse> RoundTripAsync(GoHttpRequest req, CancellationToken ct)
    {
        var scheme = req.Url.Scheme;
        var isHttp = scheme is "http" or "https";
        if (isHttp)
        {
            foreach (var (k, vv) in req.Header.Entries)
            {
                if (!GoHeader.ValidFieldName(k)) throw new GoNetError("net/http: invalid header field name " + GoStr.Quote(k));
                foreach (var v in vv)
                    if (!GoHeader.ValidFieldValue(v)) throw new GoNetError("net/http: invalid header field value for " + GoStr.Quote(k));
            }
        }
        if (!isHttp) throw new GoNetError("unsupported protocol scheme " + GoStr.Quote(scheme));
        if (req.Method.Length > 0 && !ValidMethod(req.Method)) throw new GoNetError("net/http: invalid method " + GoStr.Quote(req.Method));
        if (req.Url.Host.Length == 0) throw new GoNetError("http: no Host in request URL");

        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var cm = new ConnectMethod
                {
                    TargetScheme = scheme,
                    TargetAddr = CanonicalAddr(req.Url),
                    Proxy = GoProxy.ProxyFor(req.Url),
                };
                var conn = await GetConnAsync(cm, ct);
                try
                {
                    return await conn.RoundTripAsync(req, ct);
                }
                catch (GoTransportError e)
                {
                    if (!ShouldRetry(conn, req, e)) throw e.Unwrapped();
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw GoNetError.DeadlineExceeded();
        }
    }

    static bool ShouldRetry(GoConn conn, GoHttpRequest req, GoTransportError e)
    {
        if (!conn.Reused) return false;
        if (e.NothingWritten) return true; // the body is in memory: Go's GetBody is always set
        if (!IsReplayable(req)) return false;
        return e.FromServerRead;
    }

    static bool IsReplayable(GoHttpRequest req) =>
        req.Method is "" or "GET" or "HEAD" or "OPTIONS" or "TRACE" || req.Header.Has("Idempotency-Key") || req.Header.Has("X-Idempotency-Key");

    internal static string CanonicalAddr(NetUrl url)
    {
        var port = url.Port();
        if (port.Length == 0) port = url.Scheme switch { "http" => "80", "https" => "443", "socks5" => "1080", _ => "" };
        return GoHttpText.JoinHostPort(IdnaAscii(url.Hostname()), port);
    }

    /// <summary>idnaASCII: an ASCII host as it is, otherwise its punycode form (the host as it is when that fails).</summary>
    internal static string IdnaAscii(string host)
    {
        if (GoStr.IsAscii(host)) return host;
        try
        {
            return new IdnMapping().GetAscii(GoStr.ToText(host));
        }
        catch (Exception)
        {
            return host;
        }
    }

    // ---- the connection pool -------------------------------------------------------------------------------------------

    const int MaxIdleConnsPerHost = 2, MaxIdleConns = 100;
    static readonly TimeSpan IdleConnTimeout = TimeSpan.FromSeconds(90);
    static readonly object s_poolLock = new();
    static readonly Dictionary<string, List<GoConn>> s_idle = new(StringComparer.Ordinal);
    static readonly LinkedList<GoConn> s_idleLru = new();

    static async Task<GoConn> GetConnAsync(ConnectMethod cm, CancellationToken ct)
    {
        var key = cm.Key();
        if (TakeIdle(key) is { } idle) return idle;
        var conn = await DialConnAsync(cm, ct);
        conn.Key = key;
        return conn;
    }

    static GoConn? TakeIdle(string key)
    {
        lock (s_poolLock)
        {
            if (!s_idle.TryGetValue(key, out var list)) return null;
            while (list.Count > 0)
            {
                var c = list[^1];
                list.RemoveAt(list.Count - 1);
                s_idleLru.Remove(c);
                if (DateTime.UtcNow - c.IdleSince > IdleConnTimeout || !c.IdleUsable())
                {
                    c.Close();
                    continue;
                }
                c.Reused = true;
                return c;
            }
            return null;
        }
    }

    internal static void PutIdle(GoConn c)
    {
        lock (s_poolLock)
        {
            var now = DateTime.UtcNow;
            for (var node = s_idleLru.First; node is not null;)
            {
                var nextNode = node.Next;
                if (now - node.Value.IdleSince > IdleConnTimeout) RemoveIdle(node.Value);
                node = nextNode;
            }
            if (!s_idle.TryGetValue(c.Key, out var list)) s_idle[c.Key] = list = [];
            if (list.Count >= MaxIdleConnsPerHost)
            {
                c.Close();
                return;
            }
            c.IdleSince = now;
            list.Add(c);
            s_idleLru.AddLast(c);
            if (s_idleLru.Count > MaxIdleConns) RemoveIdle(s_idleLru.First!.Value);
        }
    }

    static void RemoveIdle(GoConn c)
    {
        s_idleLru.Remove(c);
        if (s_idle.TryGetValue(c.Key, out var list)) list.Remove(c);
        c.Close();
    }

    // ---- dialing -------------------------------------------------------------------------------------------------------

    static async Task<GoConn> DialConnAsync(ConnectMethod cm, CancellationToken ct)
    {
        GoConn conn;
        try
        {
            conn = await DialTcpAsync(cm.Addr(), ct);
        }
        catch (GoNetError e) when (cm.Proxy is not null)
        {
            throw new GoOpError("proxyconnect", "tcp", null, null, e);
        }
        try
        {
            var proxyScheme = cm.Proxy?.Scheme;
            if (proxyScheme is "socks5" or "socks5h") throw new GoNetError("socks5 proxies are not supported");
            if ((cm.Proxy is null && cm.TargetScheme == "https") || proxyScheme == "https")
            {
                var name = cm.Proxy is null ? cm.TlsHost() : cm.Proxy.Hostname();
                await conn.AddTlsAsync(name, ct);
            }
            if (cm.Proxy is not null && cm.TargetScheme == "http") conn.IsProxy = true;
            if (cm.Proxy is not null && cm.TargetScheme == "https")
            {
                await ConnectThroughProxyAsync(conn, cm, ct);
                await conn.AddTlsAsync(cm.TlsHost(), ct);
            }
            conn.ProxyAuth = cm.Proxy is not null && cm.TargetScheme == "http" ? cm.ProxyAuth() : "";
            return conn;
        }
        catch
        {
            conn.Close();
            throw;
        }
    }

    /// <summary>The CONNECT request an https request through a proxy starts with (a minute at most).</summary>
    static async Task ConnectThroughProxyAsync(GoConn conn, ConnectMethod cm, CancellationToken ct)
    {
        var header = new GoHeader();
        if (cm.ProxyAuth() is { Length: > 0 } pa) header.Set("Proxy-Authorization", pa);
        var connectReq = new GoHttpRequest
        {
            Method = "CONNECT",
            Url = new NetUrl { Opaque = cm.TargetAddr },
            Host = cm.TargetAddr,
            Header = header,
        };
        using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        connectCts.CancelAfter(TimeSpan.FromMinutes(1));
        GoHttpResponse resp;
        try
        {
            await conn.WriteAsync(WriteRequest(connectReq, usingProxy: false, extra: null), connectCts.Token);
            var br = new GoBufReader(conn.Stream, conn.MapReadError) { Limit = GoBufReader.MaxHeaderBytes };
            resp = await ReadResponseAsync(br, conn, connectReq, connectCts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw GoNetError.DeadlineExceeded();
        }
        if (resp.StatusCode != 200)
        {
            var sp = resp.Status.IndexOf(' ');
            if (sp < 0) throw new GoNetError("unknown status code");
            throw new GoNetError(resp.Status[(sp + 1)..]);
        }
    }

    /// <summary>net.Dialer.DialContext("tcp", addr) with the default transport's 30 second timeout.</summary>
    static async Task<GoConn> DialTcpAsync(string addr, CancellationToken ct)
    {
        var colon = addr.LastIndexOf(':');
        var host = addr[..colon];
        var portText = addr[(colon + 1)..];
        if (host.StartsWith('[') && host.EndsWith(']')) host = host[1..^1];
        if (!int.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out var port) || port > 65535)
            throw new GoOpError("dial", "tcp", null, null, new GoAddrError("invalid port", portText));

        var deadline = DateTime.UtcNow.AddSeconds(30);
        List<IPAddress> addrs;
        var resolved = false;
        var zone = host.IndexOf('%');
        if (IPAddress.TryParse(host, out var literal) && (zone >= 0 || NetIp.TryParse(host, out _)))
            addrs = [literal];
        else if (host.Length == 0) addrs = [IPAddress.Loopback];
        else
        {
            resolved = true;
            try
            {
                addrs = [.. await Dns.GetHostAddressesAsync(GoStr.ToText(host), ct)];
            }
            catch (SocketException e)
            {
                throw new GoOpError("dial", "tcp", null, null, e.SocketErrorCode switch
                {
                    SocketError.HostNotFound or SocketError.NoData => GoDnsError.NotFound(host),
                    SocketError.TryAgain => new GoDnsError(e.Message, host, false, true, false),
                    _ => new GoDnsError(e.Message, host, false, false, false),
                });
            }
            catch (ArgumentException)
            {
                throw new GoOpError("dial", "tcp", null, null, GoDnsError.NotFound(host));
            }
            if (addrs.Count == 0) throw new GoOpError("dial", "tcp", null, null, GoDnsError.NotFound(host));
        }

        var firstFamily = addrs[0].AddressFamily;
        var primaries = addrs.Where(a => a.AddressFamily == firstFamily).ToList();
        var fallbacks = addrs.Where(a => a.AddressFamily != firstFamily).ToList();
        var (socket, remote) = fallbacks.Count == 0
            ? await DialSerialAsync(primaries, port, resolved, deadline, ct)
            : await DialParallelAsync(primaries, fallbacks, port, resolved, deadline, ct);
        var local = GoTcpAddr.From((IPEndPoint)socket.LocalEndPoint!) with { FourBytes = true };
        return new GoConn(socket, new NetworkStream(socket, ownsSocket: true), local, remote with { FourBytes = true });
    }

    /// <summary>dialParallel: the first address family first; the other after 300 ms, or at once when the first fails.</summary>
    static async Task<(Socket, GoTcpAddr)> DialParallelAsync(List<IPAddress> primaries, List<IPAddress> fallbacks, int port, bool resolved, DateTime deadline, CancellationToken ct)
    {
        using var primaryCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var fallbackCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var primary = DialSerialAsync(primaries, port, resolved, deadline, primaryCts.Token);
        var timer = Task.Delay(300, ct);
        if (await Task.WhenAny(primary, timer) == primary && primary.IsCompletedSuccessfully) return primary.Result;
        ct.ThrowIfCancellationRequested();
        var fallback = DialSerialAsync(fallbacks, port, resolved, deadline, fallbackCts.Token);
        var pending = new List<Task<(Socket, GoTcpAddr)>> { primary, fallback };
        while (pending.Count > 0)
        {
            var done = await Task.WhenAny(pending);
            pending.Remove(done);
            if (done.IsCompletedSuccessfully)
            {
                (done == primary ? fallbackCts : primaryCts).Cancel();
                foreach (var loser in pending) DisposeLater(loser);
                return done.Result;
            }
        }
        ct.ThrowIfCancellationRequested();
        return await primary;
    }

    static void DisposeLater(Task<(Socket, GoTcpAddr)>? loser) =>
        loser?.ContinueWith(t =>
        {
            if (t.IsCompletedSuccessfully) t.Result.Item1.Dispose();
        }, TaskScheduler.Default);

    /// <summary>dialSerial: each address in turn with its share of the time left; the first error.</summary>
    static async Task<(Socket, GoTcpAddr)> DialSerialAsync(List<IPAddress> addrs, int port, bool resolved, DateTime deadline, CancellationToken ct)
    {
        GoNetError? first = null;
        for (var i = 0; i < addrs.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var endpoint = new IPEndPoint(addrs[i], port);
            var addr = GoTcpAddr.From(endpoint) with { FourBytes = resolved };
            var remaining = deadline - DateTime.UtcNow;
            if (remaining <= TimeSpan.Zero)
            {
                first ??= new GoOpError("dial", "tcp", null, addr, new GoNetError("i/o timeout"));
                break;
            }
            var timeout = remaining / (addrs.Count - i);
            var saneMinimum = TimeSpan.FromSeconds(2);
            if (timeout < saneMinimum) timeout = remaining < saneMinimum ? remaining : saneMinimum;
            var socket = new Socket(addrs[i].AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeout);
            try
            {
                socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
                await socket.ConnectAsync(endpoint, cts.Token);
                return (socket, addr);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                socket.Dispose();
                first ??= new GoOpError("dial", "tcp", null, addr, new GoNetError("i/o timeout"));
            }
            catch (SocketException e)
            {
                socket.Dispose();
                first ??= new GoOpError("dial", "tcp", null, addr,
                    new GoSyscallError(OperatingSystem.IsWindows() ? "connectex" : "connect", GoConn.ErrnoText(e)));
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }
        throw first!;
    }

    // ---- writing a request ---------------------------------------------------------------------------------------------

    static readonly HashSet<string> ReqWriteExclude = new(StringComparer.Ordinal) { "Host", "User-Agent", "Content-Length", "Transfer-Encoding", "Trailer" };

    /// <summary>Request.write: the request line, Host, User-Agent, Content-Length, the header sorted by key, the extra header, the body.</summary>
    internal static byte[] WriteRequest(GoHttpRequest r, bool usingProxy, GoHeader? extra)
    {
        var head = WriteRequestHead(r, usingProxy, extra, r.Body?.Length ?? 0);
        return r.Body is null ? head : [.. head, .. r.Body];
    }

    /// <summary>Request.write up to the body, whose length is <paramref name="length"/> (-1: sent in chunks).</summary>
    internal static byte[] WriteRequestHead(GoHttpRequest r, bool usingProxy, GoHeader? extra, long length)
    {
        var host = r.Host.Length > 0 ? r.Host : r.Url.Host;
        host = PunycodeHostPort(host);
        if (!ValidHostHeader(host))
        {
            if (usingProxy) throw new GoNetError("http: invalid Host header");
            host = "";
        }
        host = RemoveZone(host);
        var ruri = r.Url.RequestUri();
        if (usingProxy && r.Url.Scheme.Length > 0 && r.Url.Opaque.Length == 0) ruri = r.Url.Scheme + "://" + host + ruri;
        else if (r.Method == "CONNECT" && r.Url.Path.Length == 0) ruri = r.Url.Opaque.Length > 0 ? r.Url.Opaque : host;
        if (NetUrl.ContainsCtl(ruri)) throw new GoNetError("net/http: can't write control character in Request.URL");

        var method = r.Method.Length > 0 ? r.Method : "GET";
        var sb = new StringBuilder();
        sb.Append(method).Append(' ').Append(ruri).Append(" HTTP/1.1\r\n");
        sb.Append("Host: ").Append(host).Append("\r\n");
        var userAgent = DefaultUserAgent;
        if (r.Header.Has("User-Agent")) userAgent = r.Header.Get("User-Agent");
        if (userAgent.Length > 0) sb.Append("User-Agent: ").Append(CleanValue(userAgent)).Append("\r\n");
        if (length < 0) sb.Append("Transfer-Encoding: chunked\r\n");
        else if (ShouldSendContentLength(method, length)) sb.Append("Content-Length: ").Append(length.ToString(CultureInfo.InvariantCulture)).Append("\r\n");
        WriteSubset(sb, r.Header, ReqWriteExclude);
        if (extra is not null) WriteSubset(sb, extra, null);
        sb.Append("\r\n");
        return GoStr.Bytes(sb.ToString());
    }

    /// <summary>Header.WriteSubset's text.</summary>
    internal static string HeaderLines(GoHeader h, HashSet<string>? exclude)
    {
        var sb = new StringBuilder();
        WriteSubset(sb, h, exclude);
        return sb.ToString();
    }

    static string CleanValue(string v) => GoStr.TrimString(v.Replace('\n', ' ').Replace('\r', ' '));

    static void WriteSubset(StringBuilder sb, GoHeader h, HashSet<string>? exclude)
    {
        var keys = h.Keys.Where(k => exclude is null || !exclude.Contains(k)).ToList();
        keys.Sort(StringComparer.Ordinal);
        foreach (var k in keys)
        {
            if (!GoHeader.ValidFieldName(k)) continue;
            foreach (var v in h.Values(k)!) sb.Append(k).Append(": ").Append(CleanValue(v)).Append("\r\n");
        }
    }

    static bool ShouldSendContentLength(string method, long length) =>
        length > 0 || method is "POST" or "PUT" or "PATCH";

    static string PunycodeHostPort(string v)
    {
        if (GoStr.IsAscii(v)) return v;
        var host = v;
        var port = "";
        var colon = v.LastIndexOf(':');
        if (colon >= 0 && colon > v.LastIndexOf(']'))
        {
            host = v[..colon];
            port = v[(colon + 1)..];
            if (host.StartsWith('[') && host.EndsWith(']')) host = host[1..^1];
        }
        host = IdnaAscii(host);
        return port.Length == 0 && colon < 0 ? host : GoHttpText.JoinHostPort(host, port);
    }

    static bool ValidHostHeader(string h)
    {
        foreach (var c in h)
        {
            if (c is >= '0' and <= '9' or >= 'a' and <= 'z' or >= 'A' and <= 'Z') continue;
            if (c is '!' or '$' or '%' or '&' or '(' or ')' or '*' or '+' or ',' or '-' or '.' or ':' or ';' or '=' or '[' or '\'' or ']' or '_' or '~') continue;
            return false;
        }
        return true;
    }

    static string RemoveZone(string host)
    {
        if (!host.StartsWith('[')) return host;
        var i = host.LastIndexOf(']');
        if (i < 0) return host;
        var j = host.LastIndexOf('%', i);
        if (j < 0) return host;
        return host[..j] + host[i..];
    }

    // ---- reading a response --------------------------------------------------------------------------------------------

    /// <summary>http.ReadResponse: the status line, the header and the body's framing (readTransfer).</summary>
    internal static async Task<GoHttpResponse> ReadResponseAsync(GoBufReader br, GoConn conn, GoHttpRequest req, CancellationToken ct)
    {
        var line = await br.ReadLineAsync(-1, ct) ?? throw GoNetError.UnexpectedEof();
        var sp = line.IndexOf(' ');
        if (sp < 0) throw new GoNetError("malformed HTTP response " + GoStr.Quote(line));
        var resp = new GoHttpResponse { Request = req, Proto = line[..sp], Status = line[(sp + 1)..].TrimStart(' ') };
        var codeEnd = resp.Status.IndexOf(' ');
        var code = codeEnd < 0 ? resp.Status : resp.Status[..codeEnd];
        if (code.Length != 3 || !GoHttpText.Atoi(code, out var statusCode) || statusCode < 0)
            throw new GoNetError("malformed HTTP status code " + GoStr.Quote(code));
        resp.StatusCode = (int)statusCode;
        if (!ParseHttpVersion(resp.Proto, out resp.ProtoMajor, out resp.ProtoMinor))
            throw new GoNetError("malformed HTTP version " + GoStr.Quote(resp.Proto));
        try
        {
            resp.Header = await GoHeader.ReadMimeHeaderAsync(br, ct);
        }
        catch (GoEofError)
        {
            throw GoNetError.UnexpectedEof();
        }
        if (resp.Header.Values("Pragma") is [ "no-cache", .. ] && resp.Header.Values("Cache-Control") is null)
            resp.Header.SetValues("Cache-Control", ["no-cache"]);
        ReadTransfer(resp, br, conn, req.Method);
        return resp;
    }

    static bool ParseHttpVersion(string vers, out int major, out int minor)
    {
        major = minor = 0;
        switch (vers)
        {
            case "HTTP/1.1":
                major = minor = 1;
                return true;
            case "HTTP/1.0":
                major = 1;
                return true;
        }
        if (!vers.StartsWith("HTTP/", StringComparison.Ordinal) || vers.Length != 8 || vers[6] != '.') return false;
        if (vers[5] is < '0' or > '9' || vers[7] is < '0' or > '9') return false;
        major = vers[5] - '0';
        minor = vers[7] - '0';
        return true;
    }

    static bool BodyAllowedForStatus(int status) => !(status is >= 100 and <= 199 or 204 or 304);

    /// <summary>readTransfer for a response: Transfer-Encoding, Content-Length, the trailer and the body's reader.</summary>
    static void ReadTransfer(GoHttpResponse resp, GoBufReader br, GoConn conn, string requestMethod)
    {
        var h = resp.Header;
        var close = ShouldClose(resp.ProtoMajor, resp.ProtoMinor, h);
        var protoAtLeast11 = resp.ProtoMajor > 1 || (resp.ProtoMajor == 1 && resp.ProtoMinor >= 1);

        var chunked = false;
        if (h.Values("Transfer-Encoding") is { } te)
        {
            h.Del("Transfer-Encoding");
            if (protoAtLeast11)
            {
                if (te.Count != 1) throw new GoNetError("too many transfer encodings: " + QuoteList(te));
                if (!string.Equals(te[0], "chunked", StringComparison.OrdinalIgnoreCase))
                    throw new GoNetError("unsupported transfer encoding: " + GoStr.Quote(te[0]));
                chunked = true;
            }
        }

        var realLength = FixLength(resp.StatusCode, requestMethod, h, chunked);
        resp.ContentLength = requestMethod == "HEAD" ? ParseContentLength(h.Values("Content-Length")) : realLength;

        if (h.Values("Trailer") is { } trailer && chunked)
        {
            h.Del("Trailer");
            foreach (var v in trailer)
                foreach (var part in v.Split(','))
                {
                    var key = GoHeader.CanonicalKey(GoStr.TrimString(part));
                    if (key is "Transfer-Encoding" or "Trailer" or "Content-Length") throw new GoNetError("bad trailer key " + GoStr.Quote(key));
                }
        }

        if (realLength == -1 && !chunked && BodyAllowedForStatus(resp.StatusCode)) close = true;
        resp.Close = close;

        GoBody.Framing framing;
        if (chunked) framing = requestMethod == "HEAD" || !BodyAllowedForStatus(resp.StatusCode) ? GoBody.Framing.None : GoBody.Framing.Chunked;
        else if (realLength == 0) framing = GoBody.Framing.None;
        else if (realLength > 0) framing = GoBody.Framing.Length;
        else framing = close ? GoBody.Framing.UntilClose : GoBody.Framing.None;
        resp.Body = new GoBody(conn, br, framing, realLength);
    }

    static string QuoteList(List<string> values) => "[" + string.Join(' ', values.Select(GoStr.Quote)) + "]";

    static bool ShouldClose(int major, int minor, GoHeader h)
    {
        if (major < 1) return true;
        var conv = h.Values("Connection");
        var hasClose = GoHeader.ValuesContainToken(conv, "close");
        if (major == 1 && minor == 0) return hasClose || !GoHeader.ValuesContainToken(conv, "keep-alive");
        if (hasClose) h.Del("Connection");
        return hasClose;
    }

    static long FixLength(int status, string requestMethod, GoHeader h, bool chunked)
    {
        var contentLens = h.Values("Content-Length");
        if (contentLens is { Count: > 1 })
        {
            var first = GoStr.TrimString(contentLens[0]);
            foreach (var ct in contentLens.Skip(1))
                if (first != GoStr.TrimString(ct))
                    throw new GoNetError("http: message cannot contain multiple Content-Length headers; got " + QuoteList(contentLens));
            h.Del("Content-Length");
            h.Add("Content-Length", first);
            contentLens = h.Values("Content-Length");
        }
        long n = 0;
        if (contentLens is { Count: > 0 }) n = ParseContentLength(contentLens);
        if (requestMethod == "HEAD") return 0;
        if (status / 100 == 1) return 0;
        if (status is 204 or 304) return 0;
        if (chunked)
        {
            h.Del("Content-Length");
            return -1;
        }
        if (contentLens is { Count: > 0 }) return n;
        h.Del("Content-Length");
        return -1;
    }

    static long ParseContentLength(List<string>? values)
    {
        if (values is not { Count: > 0 }) return -1;
        var cl = GoStr.TrimString(values[0]);
        if (cl.Length == 0) throw new GoNetError("invalid empty Content-Length " + GoStr.Quote(cl));
        if (cl.Length > 19 || cl.Any(c => c is < '0' or > '9') ||
            !long.TryParse(cl, NumberStyles.None, CultureInfo.InvariantCulture, out var n))
            throw new GoNetError("bad Content-Length " + GoStr.Quote(cl));
        return n;
    }

    // ---- gzip ----------------------------------------------------------------------------------------------------------

    /// <summary>The gzip reader the transport puts on a body it asked to be compressed: what decodes before an error.</summary>
    internal static byte[] Gunzip(byte[] raw, out bool failed)
    {
        failed = false;
        var output = new MemoryStream();
        try
        {
            using var gz = new GZipStream(new MemoryStream(raw), CompressionMode.Decompress);
            var buf = new byte[16384];
            int n;
            while ((n = gz.Read(buf)) > 0) output.Write(buf, 0, n);
        }
        catch (Exception e) when (e is InvalidDataException or IOException)
        {
            failed = true;
        }
        return output.ToArray();
    }
}

/// <summary>A transport failure with what decides whether the request is tried again on a new connection.</summary>
internal sealed class GoTransportError(GoNetError err, bool fromServerRead, bool nothingWritten) : Exception(err.Message, err)
{
    public GoNetError Err { get; } = err;
    public bool FromServerRead { get; } = fromServerRead;
    public bool NothingWritten { get; } = nothingWritten;

    public GoNetError Unwrapped() => Err;
}

/// <summary>tls.RecordHeaderError: the server's first bytes weren't a TLS record.</summary>
internal sealed class GoTlsHeaderError(string text, bool looksLikeHttp) : GoNetError(text)
{
    public bool LooksLikeHttp { get; } = looksLikeHttp;
}

/// <summary>A connection (persistConn) with its reader.</summary>
internal sealed class GoConn
{
    public GoConn(Socket socket, Stream stream, GoTcpAddr local, GoTcpAddr remote)
    {
        Socket = socket;
        Stream = stream;
        Local = local;
        Remote = remote;
        Reader = new GoBufReader(stream, MapReadError);
    }

    public Socket Socket { get; }
    public Stream Stream { get; private set; }
    public GoBufReader Reader { get; private set; }
    public GoTcpAddr Local { get; }
    public GoTcpAddr Remote { get; }
    public string Key = "";
    public bool Reused, IsProxy, Closed;
    public string ProxyAuth = "";
    public DateTime IdleSince;
    bool _tls;

    public void Close()
    {
        if (Closed) return;
        Closed = true;
        try
        {
            Stream.Dispose();
        }
        catch (Exception)
        {
        }
        try
        {
            Socket.Dispose();
        }
        catch (Exception)
        {
        }
    }

    /// <summary>An idle connection can be used again while the server hasn't closed it or sent anything on it.</summary>
    public bool IdleUsable()
    {
        if (Closed || Reader.Buffered > 0) return false;
        try
        {
            return !Socket.Poll(0, SelectMode.SelectRead);
        }
        catch (Exception)
        {
            return false;
        }
    }

    public GoNetError MapReadError(Exception e) => MapIoError(e, "read");

    /// <summary>A failed read or write as Go's net.OpError ("read tcp a->b: wsarecv: ...").</summary>
    public GoNetError MapIoError(Exception e, string op)
    {
        for (var x = e; x is not null; x = x.InnerException)
        {
            if (x is GoNetError g) return g;
            if (x is SocketException se)
            {
                var syscall = OperatingSystem.IsWindows() ? (op == "read" ? "wsarecv" : "wsasend") : op;
                return new GoOpError(op, "tcp", Local, Remote, new GoSyscallError(syscall, ErrnoText(se)));
            }
            if (x is ObjectDisposedException) return new GoOpError(op, "tcp", Local, Remote, new GoNetError("use of closed network connection"));
        }
        if (_tls && e is IOException) return GoNetError.Eof();
        return new GoNetError(e.Message);
    }

    /// <summary>The text Go gives a socket error (FormatMessage's on Windows, strerror's elsewhere).</summary>
    internal static string ErrnoText(SocketException se)
    {
        var win = OperatingSystem.IsWindows();
        return se.SocketErrorCode switch
        {
            SocketError.ConnectionRefused => win ? "No connection could be made because the target machine actively refused it." : "connection refused",
            SocketError.TimedOut => win
                ? "A connection attempt failed because the connected party did not properly respond after a period of time, or established connection failed because connected host has failed to respond."
                : OperatingSystem.IsMacOS() ? "operation timed out" : "connection timed out",
            SocketError.NetworkUnreachable => win ? "A socket operation was attempted to an unreachable network." : "network is unreachable",
            SocketError.HostUnreachable => win ? "A socket operation was attempted to an unreachable host." : "no route to host",
            SocketError.ConnectionReset => win ? "An existing connection was forcibly closed by the remote host." : "connection reset by peer",
            SocketError.ConnectionAborted => win ? "An established connection was aborted by the software in your host machine." : "software caused connection abort",
            SocketError.Shutdown => win ? "A request to send or receive data was disallowed because the socket had already been shut down in that direction with a previous shutdown call." : "broken pipe",
            SocketError.AddressNotAvailable => win ? "The requested address is not valid in its context." : "cannot assign requested address",
            SocketError.AccessDenied => win ? "An attempt was made to access a socket in a way forbidden by its access permissions." : "permission denied",
            _ => se.Message,
        };
    }

    public async Task WriteAsync(byte[] data, CancellationToken ct)
    {
        try
        {
            await Stream.WriteAsync(data, ct);
            await Stream.FlushAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e)
        {
            throw MapIoError(e, "write");
        }
    }

    /// <summary>addTLS: the handshake for <paramref name="serverName"/>, at most 10 seconds.</summary>
    public async Task AddTlsAsync(string serverName, CancellationToken ct)
    {
        if (S3.S3Client.TlsProblem.Value is { } problem) throw new GoNetError(problem);
        if (serverName.StartsWith('[') && serverName.EndsWith(']')) serverName = serverName[1..^1];
        var errors = SslPolicyErrors.None;
        X509Certificate2? certificate = null;
        var head = new Mail.SmtpTransport.RecordHeaderStream(Stream);
        var ssl = new SslStream(head, leaveInnerStreamOpen: false, (_, cert, _, e) =>
        {
            certificate = cert as X509Certificate2 ?? (cert is null ? null : X509CertificateLoader.LoadCertificate(cert.GetRawCertData()));
            errors = e;
            return e == SslPolicyErrors.None;
        });
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = GoStr.ToText(serverName),
                ApplicationProtocols = [SslApplicationProtocol.Http11],
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
            }, timeout.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            Close();
            throw new GoNetError("net/http: TLS handshake timeout");
        }
        catch (Exception ex) when (ex is AuthenticationException or IOException or System.ComponentModel.Win32Exception)
        {
            Close();
            if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);
            if (head.GoHeaderError() is { } headerError)
                throw new GoTlsHeaderError("tls: " + headerError, head.StartsWithHttp());
            if (errors.HasFlag(SslPolicyErrors.RemoteCertificateNameMismatch) && certificate is not null)
                throw new GoNetError("tls: failed to verify certificate: " + HostnameError(certificate, serverName));
            if (errors != SslPolicyErrors.None)
                throw new GoNetError("tls: failed to verify certificate: x509: certificate signed by unknown authority");
            for (var x = ex.InnerException; x is not null; x = x.InnerException)
                if (x is SocketException) throw MapIoError(x, "read");
            throw GoNetError.Eof();
        }
        Stream = ssl;
        Reader = new GoBufReader(ssl, MapReadError);
        _tls = true;
    }

    /// <summary>x509.HostnameError's text.</summary>
    static string HostnameError(X509Certificate2 cert, string host)
    {
        var dns = new List<string>();
        var ips = new List<string>();
        foreach (var ext in cert.Extensions)
        {
            if (ext is X509SubjectAlternativeNameExtension san)
            {
                dns.AddRange(san.EnumerateDnsNames());
                ips.AddRange(san.EnumerateIPAddresses().Select(a => a.ToString()));
            }
        }
        string valid;
        if (NetIp.TryParse(host, out _))
        {
            if (ips.Count == 0) return "x509: cannot validate certificate for " + host + " because it doesn't contain any IP SANs";
            valid = string.Join(", ", ips);
        }
        else valid = string.Join(", ", dns);
        if (valid.Length == 0) return "x509: certificate is not valid for any names, but wanted to match " + host;
        return "x509: certificate is valid for " + valid + ", not " + host;
    }

    /// <summary>persistConn.roundTrip: the request written while the response is read.</summary>
    public async Task<GoHttpResponse> RoundTripAsync(GoHttpRequest req, CancellationToken ct)
    {
        var extra = new GoHeader();
        var requestedGzip = false;
        if (req.Header.Get("Accept-Encoding").Length == 0 && req.Header.Get("Range").Length == 0 && req.Method != "HEAD")
        {
            requestedGzip = true;
            extra.Set("Accept-Encoding", "gzip");
        }
        if (ProxyAuth.Length > 0) extra.Set("Proxy-Authorization", ProxyAuth);

        byte[] bytes;
        try
        {
            bytes = GoHttpClient.WriteRequest(req, IsProxy, extra.Count > 0 ? extra : null);
        }
        catch (GoNetError e)
        {
            Close();
            throw new GoTransportError(new GoNetError("net/http: HTTP/1.x transport connection broken: " + e.GoText), false, false);
        }

        using var reg = ct.Register(Close);
        var write = WriteAsync(bytes, ct);
        var peek = Reader.PeekByteAsync(ct).AsTask();
        var first = await Task.WhenAny(write, peek);
        if (first == write && write.IsFaulted && !ct.IsCancellationRequested)
        {
            Close();
            await Task.WhenAny(peek);
            if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);
            var err = write.Exception!.InnerException as GoNetError ?? new GoNetError(write.Exception.InnerException!.Message);
            throw new GoTransportError(err, false, true);
        }
        int b;
        try
        {
            b = await peek;
        }
        catch (GoNetError e)
        {
            Close();
            await Task.WhenAny(write);
            if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);
            throw new GoTransportError(e, true, false);
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            Close();
            ct.ThrowIfCancellationRequested();
            throw;
        }
        if (b < 0)
        {
            Close();
            await Task.WhenAny(write);
            ct.ThrowIfCancellationRequested();
            throw new GoTransportError(GoNetError.Eof(), true, false);
        }

        GoHttpResponse resp;
        while (true)
        {
            Reader.Limit = GoBufReader.MaxHeaderBytes;
            try
            {
                resp = await GoHttpClient.ReadResponseAsync(Reader, this, req, ct);
            }
            catch (GoNetError e)
            {
                var exceeded = Reader.Limit == 0;
                Close();
                await Task.WhenAny(write);
                ct.ThrowIfCancellationRequested();
                if (exceeded) throw new GoTransportError(new GoNetError("net/http: server response headers exceeded " + GoBufReader.MaxHeaderBytes + " bytes; aborted"), false, false);
                throw new GoTransportError(new GoNetError("net/http: HTTP/1.x transport connection broken: " + e.GoText), false, false);
            }
            catch (Exception) when (ct.IsCancellationRequested)
            {
                Close();
                throw new OperationCanceledException(ct);
            }
            if (resp.StatusCode is >= 100 and <= 199 && resp.StatusCode != 101) continue;
            break;
        }
        Reader.Limit = -1;

        var hasBody = req.Method != "HEAD" && resp.ContentLength != 0;
        var alive = !(resp.Close || resp.StatusCode <= 199);
        if (resp.StatusCode == 101) resp.Body = new GoBody(this, Reader, GoBody.Framing.UntilClose, -1);
        if (hasBody && requestedGzip && string.Equals(resp.Header.Get("Content-Encoding"), "gzip", StringComparison.OrdinalIgnoreCase))
        {
            resp.Header.Del("Content-Encoding");
            resp.Header.Del("Content-Length");
            resp.ContentLength = -1;
            resp.Body.Gzip = true;
        }
        resp.Body.Start(alive, write);
        return resp;
    }
}

/// <summary>A response body on its connection: read whole (or partly before a redirect), then the connection goes back to the pool or is closed.</summary>
internal sealed class GoBody(GoConn conn, GoBufReader br, GoBody.Framing framing, long length)
{
    public enum Framing { None, Length, Chunked, UntilClose }

    public bool Gzip;
    bool _alive, _finished;
    Task _write = Task.CompletedTask;

    internal void Start(bool alive, Task write)
    {
        _alive = alive;
        _write = write;
        if (framing == Framing.None) _ = FinishAsync(true);
    }

    /// <summary>io.ReadAll of the body (gzip decoded when the transport asked for it); errors end it quietly.</summary>
    public async Task<byte[]> ReadAllAsync(CancellationToken ct)
    {
        var output = new MemoryStream();
        await ReadRawAsync(output, long.MaxValue, ct);
        var raw = output.ToArray();
        if (!Gzip) return raw;
        return GoHttpClient.Gunzip(raw, out _);
    }

    /// <summary>Reads up to <paramref name="max"/> bytes (io.CopyN before a redirect).</summary>
    public async Task SlurpAsync(int max, CancellationToken ct)
    {
        try
        {
            await ReadRawAsync(Stream.Null, max, ct);
        }
        catch (OperationCanceledException)
        {
        }
    }

    public async Task CloseAsync()
    {
        if (_finished) return;
        _finished = true;
        conn.Close();
        await Task.CompletedTask;
    }

    long _remaining = length;
    ulong _chunkLeft;
    bool _checkEnd, _done;
    long _excess;

    /// <summary>The raw body into <paramref name="output"/>, at most <paramref name="max"/> bytes; true when it ended cleanly.</summary>
    async Task<bool> ReadRawAsync(Stream output, long max, CancellationToken ct)
    {
        if (_finished || _done) return _done;
        var buf = new byte[16384];
        long taken = 0;
        try
        {
            using var reg = ct.Register(conn.Close);
            while (taken < max)
            {
                var want = (int)Math.Min(buf.Length, max - taken);
                var n = framing switch
                {
                    Framing.Length => await ReadLengthAsync(buf.AsMemory(0, want), ct),
                    Framing.Chunked => await ReadChunkedAsync(buf.AsMemory(0, want), ct),
                    Framing.UntilClose => await br.ReadAsync(buf.AsMemory(0, want), ct),
                    _ => 0,
                };
                if (n == 0)
                {
                    _done = true;
                    await FinishAsync(true);
                    return true;
                }
                output.Write(buf, 0, n);
                taken += n;
            }
            return false;
        }
        catch (Exception)
        {
            await FinishAsync(false);
            return false;
        }
    }

    async Task<int> ReadLengthAsync(Memory<byte> dst, CancellationToken ct)
    {
        if (_remaining <= 0) return 0;
        if (dst.Length > _remaining) dst = dst[..(int)_remaining];
        var n = await br.ReadAsync(dst, ct);
        if (n == 0) throw GoNetError.UnexpectedEof();
        _remaining -= n;
        return n;
    }

    /// <summary>net/http/internal's chunkedReader, then the trailer.</summary>
    async Task<int> ReadChunkedAsync(Memory<byte> dst, CancellationToken ct)
    {
        while (true)
        {
            if (_checkEnd)
            {
                var two = await br.PeekAsync(2, ct);
                if (two.Length < 2) throw GoNetError.UnexpectedEof();
                if (two[0] != '\r' || two[1] != '\n') throw new GoNetError("malformed chunked encoding");
                br.Discard(2);
                _checkEnd = false;
            }
            if (_chunkLeft == 0)
            {
                if (!await BeginChunkAsync(ct))
                {
                    await ReadTrailerAsync(ct);
                    return 0;
                }
                continue;
            }
            var want = dst.Length;
            if ((ulong)want > _chunkLeft) want = (int)_chunkLeft;
            var n = await br.ReadAsync(dst[..want], ct);
            if (n == 0) throw GoNetError.UnexpectedEof();
            _chunkLeft -= (ulong)n;
            if (_chunkLeft == 0) _checkEnd = true;
            return n;
        }
    }

    async Task<bool> BeginChunkAsync(CancellationToken ct)
    {
        var p = await br.ReadSliceLineAsync(ct);
        var cr = Array.IndexOf(p, (byte)'\r');
        if (cr == -1) throw new GoNetError("chunked line ends with bare LF");
        if (cr != p.Length - 2) throw new GoNetError("invalid CR in chunked line");
        var line = p.AsSpan(0, p.Length - 2);
        if (line.Length >= 4096) throw new GoNetError("header line too long");
        _excess += line.Length + 2;
        while (line.Length > 0 && line[^1] is (byte)' ' or (byte)'\t' or (byte)'\n' or (byte)'\r') line = line[..^1];
        var semi = line.IndexOf((byte)';');
        if (semi >= 0) line = line[..semi];
        if (line.Length == 0) throw new GoNetError("empty hex number for chunk length");
        ulong n = 0;
        for (var i = 0; i < line.Length; i++)
        {
            var b = line[i];
            int d;
            if (b is >= (byte)'0' and <= (byte)'9') d = b - '0';
            else if (b is >= (byte)'a' and <= (byte)'f') d = b - 'a' + 10;
            else if (b is >= (byte)'A' and <= (byte)'F') d = b - 'A' + 10;
            else throw new GoNetError("invalid byte in chunk length");
            if (i == 16) throw new GoNetError("http chunk length too large");
            n = (n << 4) | (uint)d;
        }
        _excess -= 16 + (long)Math.Min(2 * n, long.MaxValue / 2);
        if (_excess < 0) _excess = 0;
        if (_excess > 16 * 1024) throw new GoNetError("chunked encoding contains too much non-data");
        _chunkLeft = n;
        return n != 0;
    }

    async Task ReadTrailerAsync(CancellationToken ct)
    {
        var two = await br.PeekAsync(2, ct);
        if (two is [(byte)'\r', (byte)'\n'])
        {
            br.Discard(2);
            return;
        }
        if (two.Length < 2) throw new GoNetError("http: unexpected EOF reading trailer");
        try
        {
            await GoHeader.ReadMimeHeaderAsync(br, ct);
        }
        catch (GoEofError)
        {
            throw new GoNetError("http: unexpected EOF reading trailer");
        }
    }

    async Task FinishAsync(bool cleanEof)
    {
        if (_finished) return;
        _finished = true;
        var reuse = _alive && cleanEof && !br.SawEof && !conn.Closed;
        if (reuse && !_write.IsCompleted) await Task.WhenAny(_write, Task.Delay(50));
        if (reuse && _write.IsCompletedSuccessfully) GoHttpClient.PutIdle(conn);
        else conn.Close();
    }
}
