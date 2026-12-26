using System.Globalization;
using System.Net.Security;
using System.Security.Authentication;
using System.Text;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;

namespace SmrutiBase.Acme;

/// <summary>
/// The server's automatic HTTPS, which <c>serve example.com</c> turns on (PocketBase's apis.Serve with a domain, D31):
/// the HTTPS listener takes its certificates from the <see cref="CertManager"/>, and a small second server on the HTTP
/// address answers the certificate authority's checks and sends everybody else to HTTPS. None of it is touched by a plain
/// <c>serve</c>, so that needs no OpenSSL on Linux.
/// </summary>
internal sealed class HttpsFront : ICertReport
{
    /// <summary>The environment variable with another certificate authority's directory address.</summary>
    public const string DirectoryVariable = "SB_ACME_DIRECTORY";

    /// <summary>PocketBase's LocalAutocertCacheDirName, in the data folder.</summary>
    private const string FolderName = ".autocert_cache";

    private static readonly object HelloKey = new();

    private readonly SmrutiApp _app;
    private readonly string _http;
    private readonly IReadOnlyList<string> _domains;
    private readonly CertIssuer _issuer;
    private readonly CertManager _certificates;
    private WebApplication? _redirects;

    /// <param name="app">The application, for its log and its data folder.</param>
    /// <param name="http">The address of the second server.</param>
    /// <param name="domains">The domains from the command line, which get their certificate at the start.</param>
    /// <param name="hosts">Every name that may have a certificate, "www." ones included.</param>
    public HttpsFront(SmrutiApp app, string http, IReadOnlyList<string> domains, IEnumerable<string> hosts)
    {
        _app = app;
        _http = http;
        _domains = domains;
        var folder = Path.Combine(app.DataDir, FolderName);
        var directory = DirectoryUrl(Environment.GetEnvironmentVariable(DirectoryVariable));
        // Another authority's certificates have a folder of their own: after a practice run nobody wants to serve them on.
        if (directory != AcmeClient.LetsEncryptUrl) folder = Path.Combine(folder, new Uri(directory).Authority.Replace(':', '_'));
        var cache = new CertCache(folder);
        _issuer = new CertIssuer(cache, directory, TimeProvider.System);
        _certificates = new CertManager(hosts.ToHashSet(StringComparer.Ordinal), cache, _issuer.IssueAsync, this, TimeProvider.System);
    }

    // ---- the command line --------------------------------------------------------------------------------------------

    /// <summary>The authority to ask. Plain http is only for one on this computer, such as a test server.</summary>
    internal static string DirectoryUrl(string? variable)
    {
        if (string.IsNullOrEmpty(variable)) return AcmeClient.LetsEncryptUrl;
        if (Uri.TryCreate(variable, UriKind.Absolute, out var url) && (url.Scheme == "https" || (url.Scheme == "http" && url.IsLoopback))) return variable;
        throw new SmrutiApp.CommandException($"{DirectoryVariable} must be the https:// address of a certificate authority's ACME directory, not \"{variable}\"");
    }

    /// <summary>
    /// A domain as it stands in a certificate: lower case, with punycode for other letters. PocketBase starts with a name
    /// that can never have a certificate and then fails at every visit, so such a name is refused here.
    /// </summary>
    internal static string Domain(string name)
    {
        var ascii = ToAscii(name);
        if (ascii is not null && ascii.Contains('.') && !System.Net.IPAddress.TryParse(ascii, out _)) return ascii;
        var hint = name.Contains("://", StringComparison.Ordinal) ? "write it without https://"
            : name.StartsWith("*.", StringComparison.Ordinal) ? "wildcard certificates aren't supported; name each domain"
            : name.Contains(':') ? "give a port with --https, for example --https=0.0.0.0:8443"
            : "it must be a public domain name, such as example.com";
        throw new SmrutiApp.CommandException($"\"{name}\" can't have a certificate: {hint}");
    }

    /// <summary>idna.Lookup.ToASCII, or null for a name that isn't one.</summary>
    internal static string? ToAscii(string name)
    {
        if (!Ascii.IsValid(name))
        {
            try { name = new IdnMapping { UseStd3AsciiRules = true }.GetAscii(name); }
            catch (ArgumentException) { return null; }
        }
        name = name.ToLowerInvariant();
        if (name.EndsWith('.')) name = name[..^1];
        if (name.Length is 0 or > 253) return null;
        foreach (var label in name.Split('.'))
        {
            if (label.Length is 0 or > 63 || label[0] == '-' || label[^1] == '-') return null;
            foreach (var c in label)
                if (!char.IsAsciiLetterLower(c) && !char.IsAsciiDigit(c) && c != '-') return null;
        }
        return name;
    }

    /// <summary>Linux keeps the ports under 1024 for root, which is the usual reason why 443 can't be opened.</summary>
    internal static string PortHint(int port) => !OperatingSystem.IsLinux() || port >= 1024 || Environment.IsPrivilegedProcess ? ""
        : $"\nPort {port} needs a right on Linux: in a systemd service AmbientCapabilities=CAP_NET_BIND_SERVICE, " +
          "otherwise: sudo setcap cap_net_bind_service=+ep <the program>";

    // ---- HTTPS -------------------------------------------------------------------------------------------------------

    /// <summary>Makes <paramref name="listen"/> an HTTPS listener with HTTP/2 and HTTP/1.1.</summary>
    public void Use(ListenOptions listen)
    {
        // Go's server gives a visitor a minute until the handshake is done.
        var limit = TimeSpan.FromMinutes(1);
        listen.Protocols = HttpProtocols.Http1AndHttp2;
        listen.UseTlsClientHelloListener(static (connection, hello) =>
        {
            Span<byte> copy = hello.Length <= 4096 ? stackalloc byte[(int)hello.Length] : new byte[hello.Length];
            System.Buffers.BuffersExtensions.CopyTo(hello, copy);
            connection.Items[HelloKey] = TlsHello.Read(copy);
        }, limit);
        listen.UseHttps(new TlsHandshakeCallbackOptions { HandshakeTimeout = limit, OnConnection = ChooseAsync });
    }

    /// <summary>autocert's GetCertificate: which certificate this visitor gets.</summary>
    private async ValueTask<SslServerAuthenticationOptions> ChooseAsync(TlsHandshakeCallbackContext context)
    {
        try
        {
            var hello = context.Connection.Items.TryGetValue(HelloKey, out var h) ? (TlsHello)h! : TlsHello.Unknown;
            var name = context.ClientHelloInfo.ServerName;
            if (name.Length == 0) throw new AcmeException("acme/autocert: missing server name");
            if (!name.Trim('.').Contains('.')) throw new AcmeException("acme/autocert: server name component count invalid");
            if (ToAscii(name) is not { } domain) throw new AcmeException("acme/autocert: server name contains invalid character");
            if (hello.IsCheck) return _issuer.TlsAnswer(domain) ?? throw new AcmeException($"acme/autocert: no token cert for \"{domain}\"");
            return (await _certificates.GetAsync(domain, !hello.Ecdsa, context.CancellationToken)).Tls;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // net/http's error log, which PocketBase writes to its own log at the debug level
            _app.Logger().Debug($"http: TLS handshake error from {context.Connection.RemoteEndPoint}: {e.Message}");
            throw new AuthenticationException(e.Message, e);
        }
    }

    // ---- HTTP --------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Called once the HTTPS listener is open: starts the second server, then gets the certificates. When the HTTP address
    /// is taken the app still runs, as in PocketBase, but not without a word about it.
    /// </summary>
    public async Task StartAsync()
    {
        try
        {
            var listen = GoNet.ResolveListen(_http);
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(k =>
            {
                k.AddServerHeader = false;
                if (listen.Any) k.ListenAnyIP(listen.Port);
                else k.Listen(listen.Ip!, listen.Port);
            });
            builder.Services.AddSingleton<IHostLifetime, AppHost.AppLifetime>();
            var redirects = builder.Build();
            redirects.Run(AnswerHttpAsync);
            try { await redirects.StartAsync(); }
            catch (IOException e)
            {
                await redirects.DisposeAsync();
                throw new SmrutiApp.CommandException(GoNet.BindError(listen, e) + PortHint(listen.Port));
            }
            _redirects = redirects;
            _issuer.HttpCheck = true;
        }
        catch (SmrutiApp.CommandException e)
        {
            Say($"Visitors who come with http:// aren't sent to https://: {e.Message}");
            _app.Logger().Warn("Failed to start the HTTP redirects", "error", e.Message);
        }
        foreach (var domain in _domains) _certificates.Keep(domain);
    }

    /// <summary>autocert's HTTPHandler and handleHTTPRedirect.</summary>
    private Task AnswerHttpAsync(HttpContext ctx)
    {
        var host = ctx.Request.Host.Value ?? "";
        if (ctx.Request.Path.Value is { } path && path.StartsWith("/.well-known/acme-challenge/", StringComparison.Ordinal))
        {
            // Go compares the host with its port, which fails for a checker that comes to another port than 80.
            try { _certificates.Allow(GoNet.SplitHostPort(host) is { Error: null } parts ? parts.Host : host); }
            catch (AcmeException e) { return ErrorAsync(ctx, 403, e.Message); }
            return _issuer.HttpAnswer(path) is { } answer
                ? TextAsync(ctx, 200, "text/plain; charset=utf-8", answer)
                : ErrorAsync(ctx, 404, "acme/autocert: certificate cache miss");
        }
        if (!HttpMethods.IsGet(ctx.Request.Method) && !HttpMethods.IsHead(ctx.Request.Method)) return ErrorAsync(ctx, 400, "Use HTTPS");
        var (name, _, error) = GoNet.SplitHostPort(host);
        var url = "https://" + (error is null ? GoNet.JoinHostPort(name, "443") : host) + Target(ctx.Request);
        ctx.Response.Headers.Location = url;
        if (HttpMethods.IsHead(ctx.Request.Method))
        {
            // http.Redirect writes no body for it, so there is no length either
            ctx.Response.StatusCode = 302;
            ctx.Response.ContentType = "text/html; charset=utf-8";
            return Task.CompletedTask;
        }
        var escaped = url.Replace("&", "&amp;").Replace("'", "&#39;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&#34;");
        return TextAsync(ctx, 302, "text/html; charset=utf-8", $"<a href=\"{escaped}\">Found</a>.\n\n");

        static Task ErrorAsync(HttpContext ctx, int status, string message)
        {
            ctx.Response.Headers.XContentTypeOptions = "nosniff";
            return TextAsync(ctx, status, "text/plain; charset=utf-8", message + "\n");
        }

        static Task TextAsync(HttpContext ctx, int status, string type, string text)
        {
            var body = Encoding.UTF8.GetBytes(text);
            ctx.Response.StatusCode = status;
            ctx.Response.ContentType = type;
            ctx.Response.ContentLength = body.Length;
            return HttpMethods.IsHead(ctx.Request.Method) ? Task.CompletedTask : ctx.Response.Body.WriteAsync(body).AsTask();
        }
    }

    /// <summary>Go's URL.RequestURI of the request line: the path and the query as they were sent.</summary>
    internal static string Target(HttpRequest request)
    {
        var raw = request.HttpContext.Features.Get<IHttpRequestFeature>()?.RawTarget;
        return raw is ['/', ..] ? raw : (request.PathBase + request.Path).ToUriComponent() + request.QueryString;
    }

    /// <summary>
    /// PocketBase's wwwRedirect: a "www." name that nobody typed leads to the domain without it.
    /// </summary>
    public static HookHandler<RequestEvent> WwwRedirect(IReadOnlyCollection<string> hosts) => new()
    {
        Id = Apis.DefaultWWWRedirectMiddlewareId,
        Priority = Apis.DefaultWWWRedirectMiddlewarePriority,
        Func = e =>
        {
            var host = e.Request.Host.Value ?? "";
            return host.StartsWith("www.", StringComparison.Ordinal) && hosts.Contains(host)
                ? e.Redirect(307, (e.IsTls() ? "https://" : "http://") + host[4..] + Target(e.Request))
                : e.Next();
        },
    };

    public async Task StopAsync(CancellationToken ct)
    {
        _certificates.Dispose();
        if (_redirects is null) return;
        try { await _redirects.StopAsync(ct); }
        catch (OperationCanceledException) { }
    }

    // ---- what the person who runs the server sees --------------------------------------------------------------------

    private static void Say(string text) => Console.Error.Write($"{SmrutiApp.GoLogTime()} {text}\n");

    private static string Day(DateTimeOffset at) => at.ToUniversalTime().ToString("yyyy-MM-dd HH:mm'Z'", CultureInfo.InvariantCulture);

    void ICertReport.Obtained(string domain, DateTimeOffset until, bool renewed)
    {
        if (!renewed) Console.Out.Write($"> Certificate: {domain}, valid until {Day(until)}\n");
        _app.Logger().Info(renewed ? "Renewed a certificate" : "Obtained a certificate", "domain", domain, "validUntil", Day(until));
    }

    void ICertReport.Failed(string domain, string error, TimeSpan retry, DateTimeOffset? until)
    {
        var minutes = Math.Max(1, (long)Math.Ceiling(retry.TotalMinutes));
        var refused = error.Contains("acme: authorization error", StringComparison.Ordinal); // the authority came, and didn't find us
        Say($"{(until is null ? "No certificate for" : "Couldn't renew the certificate of")} {domain}: {error}\n"
            + (refused ? $"  Does {domain} lead to this server, with ports 80 and 443 open?" : " ")
            + (until is { } end ? $" The certificate in use is valid until {Day(end)}." : "")
            + $" Next try in {minutes} minute{(minutes == 1 ? "" : "s")}.");
        _app.Logger().Error(until is null ? "Failed to obtain a certificate" : "Failed to renew a certificate", "domain", domain, "error", error, "nextTryInMinutes", minutes);
    }

    void ICertReport.NotStored(string domain, string error)
    {
        Say($"The certificate of {domain} works, but couldn't be stored: {error}");
        _app.Logger().Error("Failed to store a certificate", "domain", domain, "error", error);
    }
}
