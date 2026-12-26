using System.Collections.Frozen;
using System.IO.Compression;
using System.Reflection;
using Microsoft.AspNetCore.StaticFiles;

namespace SmrutiBase;

/// <summary>Serves the embedded admin UI at /_/ (files are stored brotli-compressed inside the binary).</summary>
internal sealed class AdminUi
{
    private static readonly FileExtensionContentTypeProvider ContentTypes = new();

    /// <summary>
    /// As PocketBase's admin route: only the UI's own scripts run, so nothing stored in a record can, not even in the rich
    /// text editor's frame, which inherits this. Pictures from other servers aren't loaded: they would tell those servers
    /// when a superuser looks. The map of a geoPoint field is the exception, once somebody opens it. The UI's build may have no inline script (angular.json, inlineCritical).
    /// </summary>
    private const string ContentSecurityPolicy =
        "default-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data: blob: https://tile.openstreetmap.org; connect-src 'self'; script-src 'self'; object-src 'none'; base-uri 'self'; form-action 'self'; frame-ancestors 'none'";

    private readonly Assembly _assembly = typeof(AdminUi).Assembly;
    private readonly FrozenDictionary<string, string> _files;

    public AdminUi()
    {
        _files = _assembly.GetManifestResourceNames()
            .Where(n => n.StartsWith("admin/", StringComparison.Ordinal) && n.EndsWith(".br", StringComparison.Ordinal))
            .ToFrozenDictionary(n => n["admin/".Length..^".br".Length].Replace('\\', '/'), n => n, StringComparer.Ordinal);
    }

    public bool Available => _files.ContainsKey("index.html");

    /// <summary>The admin UI's global stylesheet ("/_/styles-HASH.css"), or null when the UI isn't embedded (the OAuth2 pages link it).</summary>
    public string? StylesheetPath => _files.Keys.FirstOrDefault(k => k.StartsWith("styles-", StringComparison.Ordinal) && k.EndsWith(".css", StringComparison.Ordinal)) is { } f
        ? "/_/" + f : null;

    /// <summary>
    /// Serves one file of the UI. <paramref name="cache"/> false (dev mode, as PocketBase's admin route) sends no
    /// Cache-Control header.
    /// </summary>
    public async Task ServeAsync(HttpContext ctx, string? path, bool cache = true)
    {
        path = string.IsNullOrEmpty(path) ? "index.html" : path;
        if (!_files.TryGetValue(path, out var resource))
        {
            if (Path.HasExtension(path) || !_files.TryGetValue("index.html", out resource)) throw ApiException.NotFound();
            path = "index.html";
        }

        var res = ctx.Response;
        res.ContentType = ContentTypes.TryGetContentType(path, out var ct) ? ct : "application/octet-stream";
        if (cache) res.Headers.CacheControl = path == "index.html" ? "no-cache" : "public, max-age=31536000, immutable";
        res.Headers.Vary = "Accept-Encoding";
        if (res.Headers.ContentSecurityPolicy.Count == 0) res.Headers.ContentSecurityPolicy = ContentSecurityPolicy;
        await using var stream = _assembly.GetManifestResourceStream(resource)!;
        if (ctx.Request.Headers.AcceptEncoding.ToString().Contains("br", StringComparison.Ordinal))
        {
            res.Headers.ContentEncoding = "br";
            res.ContentLength = stream.Length;
            await stream.CopyToAsync(res.Body);
        }
        else
        {
            await using var brotli = new BrotliStream(stream, CompressionMode.Decompress);
            await brotli.CopyToAsync(res.Body);
        }
    }
}
