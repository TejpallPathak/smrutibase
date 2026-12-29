using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using SmrutiBase.GoHttp;

namespace SmrutiBase;

/// <summary>
/// The request's path as Go's server and its ServeMux read it, for paths that Kestrel gives in another form. Kestrel
/// decodes the path once, takes "." and ".." segments out (also "%2e%2e") and leaves "%2F"; Go refuses a broken escape,
/// sends a client that asks for a path with "//" or a dot segment to the clean one, and decodes each segment by itself.
/// Most paths have none of this and pass with one look at them.
/// </summary>
internal static class GoRequestPath
{
    /// <summary>The path as it was sent, without the query string.</summary>
    internal static string Raw(HttpContext ctx)
    {
        var target = ctx.Features.Get<IHttpRequestFeature>()?.RawTarget ?? "";
        if (target.Length == 0 || target[0] != '/') return ctx.Request.Path.ToUriComponent(); // "*", or a whole URL as a proxy is asked
        var query = target.IndexOf('?');
        return query < 0 ? target : target[..query];
    }

    /// <summary>Go's r.URL.Path: the whole path decoded, "%2F" too.</summary>
    internal static string Decoded(HttpContext ctx)
    {
        var path = ctx.Request.Path.Value is { Length: > 0 } p ? p : "/";
        return path.Contains('%') || Raw(ctx).Contains('%') ? Unescape(Raw(ctx)) : path;
    }

    /// <summary>The middleware before the routing: a broken escape is a 400, a path that isn't clean leads to the clean one.</summary>
    public static Task Handle(HttpContext ctx, RequestDelegate next)
    {
        GoQuery.Use(ctx);
        var target = ctx.Features.Get<IHttpRequestFeature>()?.RawTarget ?? "";
        var query = target.IndexOf('?');
        var raw = query < 0 ? target.AsSpan() : target.AsSpan(0, query);
        if (raw.Length == 0 || raw[0] != '/' || ctx.Request.Method == "CONNECT") return next(ctx);
        var escaped = raw.Contains('%');
        if (!escaped && raw.IndexOf("//") < 0 && raw.IndexOf("/.") < 0) return next(ctx);

        var path = raw.ToString();
        if (escaped && HasBrokenEscape(path)) return BadRequest(ctx);
        var clean = Clean(path);
        if (clean != path) return Redirect(ctx, clean + (query < 0 || query == target.Length - 1 ? "" : target[query..])); // an empty query isn't kept
        // "%2e%2e" is a segment like any other for Go
        if (escaped && path.Contains("%2e", StringComparison.OrdinalIgnoreCase))
            ctx.Request.Path = new PathString("/" + string.Join('/', path[1..].Split('/').Select(s => Unescape(s).Replace("/", "%2F"))));
        return next(ctx);
    }

    /// <summary>A path segment (or the rest of a path) decoded, as ServeMux decodes the parts it matched.</summary>
    internal static string Unescape(string escaped) => GoStr.ToText(NetUrl.Unescape(escaped, UrlEncoding.PathSegment));

    /// <summary>url.PathUnescape, or the text itself when an escape in it is broken.</summary>
    internal static string TryUnescape(string text) => text.Contains('%') && !HasBrokenEscape(text) ? Unescape(text) : text;

    private static bool HasBrokenEscape(string s)
    {
        for (var i = s.IndexOf('%'); i >= 0; i = s.IndexOf('%', i + 1))
            if (i + 2 >= s.Length || !char.IsAsciiHexDigit(s[i + 1]) || !char.IsAsciiHexDigit(s[i + 2])) return true;
        return false;
    }

    // net/http's cleanPath: path.Clean, with the slash at the end kept
    private static string Clean(string p)
    {
        var parts = new List<string>();
        foreach (var part in p.Split('/'))
        {
            if (part.Length == 0 || part == ".") continue;
            if (part != "..") parts.Add(part);
            else if (parts.Count > 0) parts.RemoveAt(parts.Count - 1);
        }
        var clean = "/" + string.Join('/', parts);
        return p[^1] == '/' && clean != "/" ? clean + "/" : clean;
    }

    // net/http's answer to a request it can't parse, after which it closes the connection
    private static Task BadRequest(HttpContext ctx)
    {
        ctx.Response.StatusCode = 400;
        ctx.Response.ContentType = "text/plain; charset=utf-8";
        ctx.Response.Headers.Connection = "close";
        return ctx.Response.WriteAsync("400 Bad Request");
    }

    /// <summary>Go's http.Redirect with 307, as ServeMux answers (no middlewares run).</summary>
    internal static Task Redirect(HttpContext ctx, string url)
    {
        ctx.Response.StatusCode = 307;
        ctx.Response.Headers.Location = url;
        if (!HttpMethods.IsGet(ctx.Request.Method) && !HttpMethods.IsHead(ctx.Request.Method)) return Task.CompletedTask;
        ctx.Response.ContentType = "text/html; charset=utf-8";
        // fmt.Fprintln adds a second newline; Go's htmlEscape replaces only & ' < > ".
        var escaped = url.Replace("&", "&amp;").Replace("'", "&#39;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&#34;");
        var body = Encoding.UTF8.GetBytes("<a href=\"" + escaped + "\">Temporary Redirect</a>.\n\n");
        ctx.Response.ContentLength = body.Length;
        return HttpMethods.IsHead(ctx.Request.Method) ? Task.CompletedTask : ctx.Response.Body.WriteAsync(body).AsTask();
    }
}
