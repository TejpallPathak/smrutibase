using System.Diagnostics;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.StaticFiles;

namespace SmrutiBase;

/// <summary>
/// PocketBase's middlewares (apis/middlewares*.go) with its ids and priorities, for routes and groups:
/// <code>se.Router.Get("/hello", e => e.String(200, "hi")).Bind(Apis.RequireAuth("users"));</code>
/// The global ones (CORS, the request log, the auth token, the superuser IP list, the security headers and the body
/// limit) are bound on every route; unbind one by its id.
/// </summary>
public static partial class Apis
{
    public const string DefaultWWWRedirectMiddlewareId = "pbWWWRedirect";
    public const int DefaultWWWRedirectMiddlewarePriority = -99999;
    public const int DefaultRateLimitMiddlewarePriority = -1000;
    public const string DefaultCorsMiddlewareId = "pbCors";
    public const int DefaultCorsMiddlewarePriority = DefaultActivityLoggerMiddlewarePriority - 1;
    public const string DefaultActivityLoggerMiddlewareId = "pbActivityLogger";
    public const int DefaultActivityLoggerMiddlewarePriority = DefaultRateLimitMiddlewarePriority - 40;
    public const string DefaultSkipSuccessActivityLogMiddlewareId = "pbSkipSuccessActivityLog";
    public const string DefaultPanicRecoverMiddlewareId = "pbPanicRecover";
    public const int DefaultPanicRecoverMiddlewarePriority = DefaultRateLimitMiddlewarePriority - 30;
    public const string DefaultLoadAuthTokenMiddlewareId = "pbLoadAuthToken";
    public const int DefaultLoadAuthTokenMiddlewarePriority = DefaultRateLimitMiddlewarePriority - 20;
    public const string DefaultSuperuserIPsWhitelistMiddlewareId = "pbSuperuserIPsWhitelist";
    public const int DefaultSuperuserIPsWhitelistMiddlewarePriority = DefaultLoadAuthTokenMiddlewarePriority + 5;
    public const string DefaultSecurityHeadersMiddlewareId = "pbSecurityHeaders";
    public const int DefaultSecurityHeadersMiddlewarePriority = DefaultRateLimitMiddlewarePriority - 10;
    public const string DefaultBodyLimitMiddlewareId = "pbBodyLimit";
    public const int DefaultBodyLimitMiddlewarePriority = DefaultRateLimitMiddlewarePriority + 10;
    public const string DefaultRequireGuestOnlyMiddlewareId = "pbRequireGuestOnly";
    public const string DefaultRequireAuthMiddlewareId = "pbRequireAuth";
    public const string DefaultRequireSuperuserAuthMiddlewareId = "pbRequireSuperuserAuth";
    public const string DefaultRequireSuperuserOrOwnerAuthMiddlewareId = "pbRequireSuperuserOrOwnerAuth";
    public const string DefaultRequireSameCollectionContextAuthMiddlewareId = "pbRequireSameCollectionContextAuth";

    /// <summary>
    /// SmrutiBase's id for the check that refuses a request whose Authorization token is invalid, expired or revoked
    /// (401). PocketBase 0.43 runs that check after every middleware up to priority 9998 and before its action; this
    /// handler sits at 9999, bound before any of yours.
    /// </summary>
    public const string DefaultAuthTokenCheckMiddlewareId = "sbAuthTokenCheck";
    public const int DefaultAuthTokenCheckMiddlewarePriority = 9999;

    /// <summary>The default request body limit: 32 MB.</summary>
    public const long DefaultMaxBodySize = 32L << 20;

    /// <summary>The request log's store key for extra data (PocketBase's <c>RequestEventKeyLogMeta</c>).</summary>
    public const string RequestEventKeyLogMeta = "pbLogMeta";

    internal const string SkipSuccessActivityLogKey = "__skipSuccessActivityLogger";

    /// <summary>Only requests without a valid auth token (400 "The request can be accessed only by guests." otherwise).</summary>
    public static HookHandler<RequestEvent> RequireGuestOnly() => new()
    {
        Id = DefaultRequireGuestOnlyMiddlewareId,
        Func = e => e.Auth is not null ? throw ApiException.Create(400, "The request can be accessed only by guests.") : e.Next(),
    };

    /// <summary>A signed-in record, from any auth collection or only from the ones named.</summary>
    public static HookHandler<RequestEvent> RequireAuth(params string[] collectionNames) => new()
    {
        Id = DefaultRequireAuthMiddlewareId,
        Func = RequireAuthFunc(collectionNames),
    };

    /// <summary>A signed-in superuser.</summary>
    public static HookHandler<RequestEvent> RequireSuperuserAuth() => new()
    {
        Id = DefaultRequireSuperuserAuthMiddlewareId,
        Func = RequireAuthFunc([Collection.SuperusersName]),
    };

    /// <summary>A superuser, or the record whose id is the path parameter <paramref name="ownerIdPathParam"/> ("id" when empty).</summary>
    public static HookHandler<RequestEvent> RequireSuperuserOrOwnerAuth(string ownerIdPathParam = "") => new()
    {
        Id = DefaultRequireSuperuserOrOwnerAuthMiddlewareId,
        Func = e =>
        {
            var auth = e.Auth ?? throw ApiException.Create(401, "The request requires superuser or record authorization token.");
            if (auth.Collection.IsSuperusers) return e.Next();
            var ownerId = e.PathValue(string.IsNullOrEmpty(ownerIdPathParam) ? "id" : ownerIdPathParam);
            return auth.Id != ownerId ? throw ApiException.Create(403, "You are not allowed to perform this request.") : e.Next();
        },
    };

    /// <summary>A signed-in record from the collection named by the path parameter <paramref name="collectionPathParam"/> ("collection" when empty).</summary>
    public static HookHandler<RequestEvent> RequireSameCollectionContextAuth(string collectionPathParam = "") => new()
    {
        Id = DefaultRequireSameCollectionContextAuthMiddlewareId,
        Func = e =>
        {
            var auth = e.Auth ?? throw ApiException.Create(401, "The request requires valid record authorization token.");
            var c = e.App.State.Collections.Find(e.PathValue(string.IsNullOrEmpty(collectionPathParam) ? "collection" : collectionPathParam));
            return c is null || auth.Collection.Id != c.Id
                ? throw ApiException.Create(403, $"The request requires auth record from {auth.Collection.Name} collection.")
                : e.Next();
        },
    };

    /// <summary>Logs the request only when it fails (PocketBase uses it for the logs API and realtime connections).</summary>
    public static HookHandler<RequestEvent> SkipSuccessActivityLog() => new()
    {
        Id = DefaultSkipSuccessActivityLogMiddlewareId,
        Func = e =>
        {
            e.Set(SkipSuccessActivityLogKey, true);
            return e.Next();
        },
    };

    /// <summary>Limits the request body to <paramref name="limitBytes"/> (413 above it); 0 or less means no limit.</summary>
    public static HookHandler<RequestEvent> BodyLimit(long limitBytes) => new()
    {
        Id = DefaultBodyLimitMiddlewareId,
        Priority = DefaultBodyLimitMiddlewarePriority,
        Func = e =>
        {
            ApplyBodyLimit(e, limitBytes);
            return e.Next();
        },
    };

    // PocketBase's dynamicCollectionBodyLimit: 32 MB plus what each field may hold (its MaxBodySizeCalculator fields: a
    // file field's maxSize x maxSelect, an editor's or JSON field's maxSize); 32 MB for a view.
    internal static HookHandler<RequestEvent> DynamicCollectionBodyLimit() => new()
    {
        Id = DefaultBodyLimitMiddlewareId,
        Priority = DefaultBodyLimitMiddlewarePriority,
        Func = e =>
        {
            var c = e.App.State.Collections.Find(e.PathValue("collection")) ?? throw ApiException.CollectionNotFound("Missing or invalid collection context.");
            var limit = DefaultMaxBodySize;
            if (!c.IsView)
                foreach (var f in c.Columns) limit += MaxBodySize(f);
            ApplyBodyLimit(e, limit);
            return e.Next();
        },
    };

    /// <summary>What a field's value may add to a request body (PocketBase's CalculateMaxBodySize); 0 for a field without a size of its own.</summary>
    internal static long MaxBodySize(Field f) => f.Type switch
    {
        "file" => (f.MaxSize > 0 ? f.MaxSize : RecordValidation.DefaultMaxFileSize) * Math.Max(f.MaxSelect, 1),
        "editor" => f.MaxSize > 0 ? f.MaxSize : RecordValidation.DefaultEditorMaxSize,
        "json" => f.MaxSize > 0 ? f.MaxSize : RecordValidation.DefaultJsonMaxSize,
        _ => 0,
    };

    /// <summary>The id of <see cref="Gzip"/> (PocketBase's <c>apis.DefaultGzipMiddlewareId</c>).</summary>
    public const string DefaultGzipMiddlewareId = "pbGzip";

    /// <summary>
    /// Compresses the answers of a route or group with gzip for clients that accept it (PocketBase's
    /// <c>apis.Gzip()</c>). Leave it off where a reverse proxy compresses already.
    /// </summary>
    public static HookHandler<RequestEvent> Gzip() => new()
    {
        Id = DefaultGzipMiddlewareId,
        Func = async e =>
        {
            e.Response.Headers.Append("Vary", "Accept-Encoding");
            var accepted = e.Request.Headers.AcceptEncoding;
            if (accepted.Count == 0 || accepted[0]?.Contains("gzip", StringComparison.Ordinal) != true)
            {
                await e.Next();
                return;
            }
            var features = e.HttpContext.Features;
            var inner = features.GetRequiredFeature<Microsoft.AspNetCore.Http.Features.IHttpResponseBodyFeature>();
            var body = new GzipBody(e.HttpContext, inner);
            features.Set<Microsoft.AspNetCore.Http.Features.IHttpResponseBodyFeature>(body);
            try
            {
                await e.Next();
                await e.CompleteAsync(); // a small streamed answer is held until the route ends
            }
            finally
            {
                await body.FinishAsync();
                features.Set(inner);
            }
        },
    };

    private static void ApplyBodyLimit(RequestEvent e, long limitBytes)
    {
        if (limitBytes <= 0)
        {
            e.State.BodyLimit = null;
            return;
        }
        LimitBody(e.HttpContext, limitBytes);
        e.State.BodyLimit = limitBytes;
    }

    /// <summary>
    /// PocketBase's applyBodyLimit: a Content-Length over the limit is refused at once, and a body without a length
    /// (chunked) once more than <paramref name="limitBytes"/> of it were read. Kestrel's own limit isn't used: it counts
    /// the chunks' framing too, so it refused bodies a little under the limit.
    /// </summary>
    internal static void LimitBody(HttpContext ctx, long limitBytes)
    {
        var request = ctx.Request;
        if (request.ContentLength > limitBytes) throw TooLarge();
        if (request.ContentLength is null && ctx.Features.Get<IHttpRequestBodyDetectionFeature>()?.CanHaveBody != false)
            request.Body = new LimitedBody(request.Body, limitBytes);
    }

    internal static ApiException TooLarge() => new(413, "Request entity too large.");

    public const string DefaultRateLimitMiddlewareId = "pbRateLimit";

    /// <summary>
    /// PocketBase's global rate limit middleware (rateLimit): the first rule matching the request's "METHOD /path" or
    /// "/path" (or a prefix of it) for its audience, counted per rule and client IP. Superusers, the excluded IPs and
    /// everyone while the rate limits are off pass.
    /// </summary>
    internal static HookHandler<RequestEvent> RateLimit() => new()
    {
        Id = DefaultRateLimitMiddlewareId,
        Priority = DefaultRateLimitMiddlewarePriority,
        Func = e =>
        {
            if (!RateLimits.Skip(e) &&
                e.App.State.Settings.Current.RateLimits.FindRateLimitRule(RateLimits.DefaultLabels(e), RateLimits.DefaultAudience(e)) is { } rule)
                RateLimits.Check(e, rule.Label + rule.Audience, rule);
            return e.Next();
        },
    };

    /// <summary>
    /// PocketBase's collectionPathRateLimit, bound on the auth and file routes in place of the global one: a collection
    /// in the path that doesn't exist gets 404, then the collection's tags ("users:auth", "*:file") are checked before
    /// the request's own labels.
    /// </summary>
    internal static HookHandler<RequestEvent> CollectionPathRateLimit(string collectionPathParam = "", params string[] baseTags) => new()
    {
        Id = DefaultRateLimitMiddlewareId,
        Priority = DefaultRateLimitMiddlewarePriority,
        Func = e =>
        {
            var collection = e.App.State.Collections.Find(e.PathValue(collectionPathParam.Length > 0 ? collectionPathParam : "collection"))
                ?? throw ApiException.CollectionNotFound("Missing or invalid collection context.");
            RateLimits.CheckCollection(e, collection, baseTags);
            return e.Next();
        },
    };

    private static Func<RequestEvent, Task> RequireAuthFunc(string[] collectionNames) => e =>
    {
        var auth = e.Auth ?? throw ApiException.Create(401, "The request requires valid record authorization token.");
        if (collectionNames.Length > 0 && Array.IndexOf(collectionNames, auth.Collection.Name) < 0)
            throw ApiException.Create(403, "The authorized record is not allowed to perform this action.");
        return e.Next();
    };

    // ---- the global middlewares, bound on the router by the app ----

    internal static void BindDefaults(Router router)
    {
        router.Bind(ActivityLogger());
        router.Bind(PanicRecover());
        router.Bind(RateLimit());
        router.Bind(LoadAuthToken());
        router.Bind(AuthTokenCheck());
        router.Bind(SuperuserIpsWhitelist());
        router.Bind(SecurityHeaders());
        router.Bind(BodyLimit(DefaultMaxBodySize));
    }

    // PocketBase's CORS middleware (apis.CORS) as its serve command binds it: the allowed origins (--origins, every one
    // by default) and its default methods. An origin is allowed when it is "*", equals the Origin header, matches it
    // with "*" standing for whole parts of the host ("https://*.example.com"), or matches it as a pattern ("*" any text,
    // "?" one character).
    internal static HookHandler<RequestEvent> Cors(IReadOnlyList<string>? origins = null)
    {
        var allowOrigins = origins is { Count: > 0 } ? origins.ToArray() : ["*"];
        var patterns = allowOrigins.Where(o => o != "*")
            .Select(o => new System.Text.RegularExpressions.Regex(
                "^" + System.Text.RegularExpressions.Regex.Escape(o).Replace(@"\*", ".*").Replace(@"\?", ".") + @"\z",
                System.Text.RegularExpressions.RegexOptions.CultureInvariant))
            .ToArray();
        return new()
        {
            Id = DefaultCorsMiddlewareId,
            Priority = DefaultCorsMiddlewarePriority,
            Func = e =>
            {
                var req = e.Request;
                var h = e.Response.Headers;
                var origin = req.Headers.Origin.ToString();
                h.Append("Vary", "Origin");
                var preflight = HttpMethods.IsOptions(req.Method);
                if (origin.Length == 0) return preflight ? e.NoContent(204) : e.Next();
                var allowOrigin = "";
                foreach (var o in allowOrigins)
                {
                    if (o == "*" || o == origin)
                    {
                        allowOrigin = o;
                        break;
                    }
                    if (ExactWildcardMatch(origin, o))
                    {
                        allowOrigin = origin;
                        break;
                    }
                }
                if (allowOrigin.Length == 0 && origin.Length <= 253 + 3 + 5 && origin.Contains("://", StringComparison.Ordinal))
                    if (patterns.Any(p => p.IsMatch(origin))) allowOrigin = origin;
                if (allowOrigin.Length == 0) return preflight ? e.NoContent(204) : e.Next();
                h.AccessControlAllowOrigin = allowOrigin;
                if (!preflight) return e.Next();
                h.Append("Vary", "Access-Control-Request-Method");
                h.Append("Vary", "Access-Control-Request-Headers");
                h.AccessControlAllowMethods = "GET,HEAD,PUT,PATCH,POST,DELETE";
                if (req.Headers.AccessControlRequestHeaders.ToString() is { Length: > 0 } requested) h.AccessControlAllowHeaders = requested;
                return e.NoContent(204);
            },
        };
    }

    // PocketBase's exactWildcardMatch: same scheme, and the host parts compared from the end, "*" matching any one part.
    private static bool ExactWildcardMatch(string domain, string pattern)
    {
        var didx = domain.IndexOf(':');
        var pidx = pattern.IndexOf(':');
        if (didx < 0 || pidx < 0 || domain[..didx] != pattern[..pidx]) return false;
        didx = domain.IndexOf("://", StringComparison.Ordinal);
        pidx = pattern.IndexOf("://", StringComparison.Ordinal);
        if (didx < 0 || pidx < 0) return false;
        var domAuth = domain[(didx + 3)..];
        if (System.Text.Encoding.UTF8.GetByteCount(domAuth) > 253) return false;
        var domComp = domAuth.Split('.');
        var patComp = pattern[(pidx + 3)..].Split('.');
        if (domComp.Length != patComp.Length) return false;
        for (var i = 0; i < domComp.Length; i++)
            if (patComp[i] != "*" && patComp[i] != domComp[i]) return false;
        return true;
    }

    private static HookHandler<RequestEvent> ActivityLogger() => new()
    {
        Id = DefaultActivityLoggerMiddlewareId,
        Priority = DefaultActivityLoggerMiddlewarePriority,
        Func = async e =>
        {
            var start = Stopwatch.GetTimestamp();
            e.State.ExecStart = DateTime.Now;
            Exception? error = null;
            try
            {
                await e.Next();
            }
            catch (Exception ex)
            {
                error = ex;
                throw;
            }
            finally
            {
                // an answer of 400 or more is logged there too, also one that was written without an error
                if (error is not null || e.Get(SkipSuccessActivityLogKey) is null || e.Status is < 200 or >= 400) await e.App.State.Logs.AddAsync(e, start, error);
            }
        },
    };

    // PocketBase's panicRecover: a Go panic in a later handler (SmrutiBase's GoPanicException, which the JavaScript
    // plugin throws where goja's native functions panic) becomes a 500 whose logged details are "[PANIC RECOVER]", the
    // panic's text and the stack (Go's goroutine dump there, the .NET stack trace here).
    private static HookHandler<RequestEvent> PanicRecover() => new()
    {
        Id = DefaultPanicRecoverMiddlewareId,
        Priority = DefaultPanicRecoverMiddlewarePriority,
        Func = async e =>
        {
            try
            {
                await e.Next();
            }
            catch (GoPanicException panic)
            {
                throw new ApiException(500, ApiException.Generic) { Details = "[PANIC RECOVER] " + panic.Message + " " + panic.StackTrace };
            }
        },
    };

    // Loads the record behind the Authorization token ("Bearer " is optional). An invalid, expired or revoked token
    // is noted here and refused later, after the other middlewares (PocketBase 0.43's order).
    private static HookHandler<RequestEvent> LoadAuthToken() => new()
    {
        Id = DefaultLoadAuthTokenMiddlewareId,
        Priority = DefaultLoadAuthTokenMiddlewarePriority,
        Func = e =>
        {
            if (e.Auth is null && e.Request.Headers.Authorization.ToString() is { Length: > 0 } token)
            {
                if (Jwt.Load(e.App.State, token) is { } auth) e.HttpContext.Items[Req.AuthKey] = auth;
                else e.State.TokenError = "unknown authorization token";
            }
            return e.Next();
        },
    };

    private static HookHandler<RequestEvent> AuthTokenCheck() => new()
    {
        Id = DefaultAuthTokenCheckMiddlewareId,
        Priority = DefaultAuthTokenCheckMiddlewarePriority,
        Func = e => e.State.TokenError is { } error && e.Auth is null
            ? throw new ApiException(401, "Missing or invalid authentication.") { Details = error }
            : e.Next(),
    };

    private static HookHandler<RequestEvent> SuperuserIpsWhitelist() => new()
    {
        Id = DefaultSuperuserIPsWhitelistMiddlewareId,
        Priority = DefaultSuperuserIPsWhitelistMiddlewarePriority,
        Func = e =>
        {
            if (e.HasSuperuserAuth() && !e.App.State.Settings.SuperuserIpAllowed(e.HttpContext))
                throw new ApiException(403, "You are not allowed to perform this request.") { Details = "superuser IP is not whitelisted" };
            return e.Next();
        },
    };

    private static HookHandler<RequestEvent> SecurityHeaders() => new()
    {
        Id = DefaultSecurityHeadersMiddlewareId,
        Priority = DefaultSecurityHeadersMiddlewarePriority,
        Func = e =>
        {
            var h = e.Response.Headers;
            h["X-XSS-Protection"] = "1; mode=block";
            h.XContentTypeOptions = "nosniff";
            h.XFrameOptions = "SAMEORIGIN";
            h["Cross-Origin-Opener-Policy"] = "same-origin";
            return e.Next();
        },
    };

    /// <summary>
    /// PocketBase's ToApiError: an API error (also inside joined errors) as it is, failed checks as a 400 with one error
    /// per field, a body that couldn't be read as "Failed to load the submitted data.", anything else as a plain 400.
    /// </summary>
    internal static ApiException ToApiError(Exception ex, bool logUnexpected = false)
    {
        if (ApiException.From(ex) is { } api) return api;
        if (ex is BadHttpRequestException bad)
            return bad.StatusCode == 413 ? TooLarge() : new ApiException(bad.StatusCode, "Failed to load the submitted data.");
        // PocketBase's ToApiError: an error that is fs.ErrNotExist is a 404 (a missing local file served through the
        // filesystem, for example)
        if (Blob.GoErrors.IsNotExist(ex) || IsNoRows(ex)) return new ApiException(404, "The requested resource wasn't found.") { Details = ex.Message };
        if (logUnexpected && ex is not (BodyLoadException or PickerException) && !ScriptException.CameFromScript(ex)) Console.Error.WriteLine($"[error] {ex}");
        return new ApiException(400, ApiException.Generic) { Details = ex is ScriptException script ? script.GoText : ex.Message };
    }

    /// <summary>
    /// errors.Is(err, sql.ErrNoRows): a finder found nothing and the route didn't handle it, alone or wrapped in Go's
    /// "text: %w". A script's own error with the same text is not one.
    /// </summary>
    private static bool IsNoRows(Exception ex) => ex switch
    {
        IGoError or DbxError or KeyNotFoundException => ex.Message == DbxError.NoRowsText || ex.Message.EndsWith(": " + DbxError.NoRowsText, StringComparison.Ordinal),
        AggregateException all => all.InnerExceptions.Any(IsNoRows),
        _ => false,
    };

    // ---- static files ----

    private static readonly FileExtensionContentTypeProvider ContentTypes = new();

    /// <summary>
    /// Go's mime.TypeByExtension: Go's own table, then the usual types (a text/ type gets "; charset=utf-8", as Go's
    /// setExtensionType adds it); null for an extension neither knows, whose content is sniffed.
    /// </summary>
    internal static string? MimeTypeByExtension(string ext)
    {
        if (ext.Length == 0) return null;
        if (GoMimeTypes.TryGetValue(ext, out var goType)) return goType;
        if (!ContentTypes.TryGetContentType(ext, out var type)) return null;
        return type.StartsWith("text/", StringComparison.Ordinal) && !type.Contains("charset=", StringComparison.OrdinalIgnoreCase) ? type + "; charset=utf-8" : type;
    }

    // Go's built-in mime table, which wins over the system's on every OS.
    private static readonly Dictionary<string, string> GoMimeTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        [".avif"] = "image/avif", [".css"] = "text/css; charset=utf-8", [".gif"] = "image/gif",
        [".htm"] = "text/html; charset=utf-8", [".html"] = "text/html; charset=utf-8", [".jpeg"] = "image/jpeg",
        [".jpg"] = "image/jpeg", [".js"] = "text/javascript; charset=utf-8", [".json"] = "application/json",
        [".mjs"] = "text/javascript; charset=utf-8", [".pdf"] = "application/pdf", [".png"] = "image/png",
        [".svg"] = "image/svg+xml", [".wasm"] = "application/wasm", [".webp"] = "image/webp", [".xml"] = "text/xml; charset=utf-8",
    };

    /// <summary>
    /// Serves files from <paramref name="directory"/> for a route with a <c>{path...}</c> wildcard (PocketBase's
    /// <c>apis.Static</c>): directories redirect to their trailing slash and serve their index.html, and with
    /// <paramref name="indexFallback"/> a missing file serves the root index.html (for single-page apps).
    /// </summary>
    public static Func<RequestEvent, Task> Static(string directory, bool indexFallback)
    {
        var root = Path.GetFullPath(directory);
        return e =>
        {
            SkipActivityLogUnlessSet(e);
            var filename = CleanPath(e.PathValue("path").TrimStart('/'));
            if (filename.Length > 2 && filename[0] == '.' && filename[1] == '.' && filename[2] is '/' or '\\')
                return indexFallback && filename != "index.html" ? ServeFileAsync(e, root, "index.html") : throw FileNotFound();

            var full = Path.GetFullPath(Path.Combine(root, filename));
            var isDir = Directory.Exists(full);
            if (!isDir && !File.Exists(full))
                return indexFallback && filename != "index.html" ? ServeFileAsync(e, root, "index.html") : throw FileNotFound();

            var urlPath = GoRequestPath.Decoded(e.HttpContext);
            if (isDir)
            {
                if (!urlPath.EndsWith('/')) return e.Redirect(301, SafeRedirectPath(urlPath + "/"));
            }
            else if (urlPath.EndsWith('/'))
            {
                urlPath = urlPath.TrimEnd('/');
                if (urlPath.Length > 0) return e.Redirect(301, SafeRedirectPath(urlPath));
            }
            else if (urlPath.EndsWith("index.html", StringComparison.Ordinal))
            {
                return e.Redirect(301, SafeRedirectPath(urlPath[..^"index.html".Length]));
            }
            return ServeOrFallback(e, root, filename, indexFallback);
        };

        static async Task ServeOrFallback(RequestEvent e, string root, string filename, bool indexFallback)
        {
            try { await ServeFileAsync(e, root, filename); }
            catch (ApiException ex) when (ex.Status == 404 && indexFallback && filename != "index.html")
            {
                await ServeFileAsync(e, root, "index.html");
            }
        }
    }

    internal static ApiException FileNotFound() => ApiException.NotFound("File not found.");

    // the activity log would fill with every asset of a page
    internal static void SkipActivityLogUnlessSet(RequestEvent e)
    {
        if (e.Get(SkipSuccessActivityLogKey) is null) e.Set(SkipSuccessActivityLogKey, true);
    }

    // Go's filepath.ToSlash(filepath.Clean(name)), on a name without a leading slash.
    internal static string CleanPath(string name)
    {
        var parts = new List<string>();
        var dotDots = 0;
        foreach (var part in name.Replace('\\', '/').Split('/'))
        {
            if (part.Length == 0 || part == ".") continue;
            if (part == "..")
            {
                if (parts.Count > 0) parts.RemoveAt(parts.Count - 1);
                else dotDots++;
                continue;
            }
            parts.Add(part);
        }
        var cleaned = string.Join('/', Enumerable.Repeat("..", dotDots).Concat(parts));
        return cleaned.Length == 0 ? "." : cleaned;
    }

    internal static string SafeRedirectPath(string path) =>
        path.Length > 1 && path[0] is '/' or '\\' && path[1] is '/' or '\\' ? "/" + path.TrimStart('/', '\\') : path;

    // PocketBase's Event.FileFS: a directory serves its index.html; the file goes through Go's http.ServeContent.
    private static async Task ServeFileAsync(RequestEvent e, string root, string filename)
    {
        var full = Path.GetFullPath(Path.Combine(root, filename));
        if (full != root && !full.StartsWith(Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar, StringComparison.Ordinal)) throw FileNotFound();
        if (Directory.Exists(full)) full = Path.Combine(full, "index.html");
        var info = new FileInfo(full);
        if (!info.Exists) throw FileNotFound();
        await using var stream = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.Asynchronous);
        await ServeContent.ServeAsync(e.HttpContext, stream, info.LastWriteTimeUtc, info.Name);
    }
}
