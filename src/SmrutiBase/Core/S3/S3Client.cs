// Ported from PocketBase's lightweight S3 client (tools/filesystem/internal/s3blob/s3, MIT License, Copyright (c) 2022 -
// present, Gani Georgiev): the request URL, AWS Signature V4, the error text, the object calls and the uploader. Hashing
// goes through Crypto.cs, so plain-http S3 needs no OpenSSL; https uses .NET's TLS, loaded only when used (TASKS D9).
using System.Buffers;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using SmrutiBase.GoHttp;

namespace SmrutiBase.S3;

internal sealed record S3Config(string Bucket, string Region, string Endpoint, string AccessKey, string SecretKey, bool UsePathStyle);

/// <summary>
/// An S3 client error (PocketBase's s3.ResponseError or a failed request); <see cref="Exception.Message"/> is the text
/// PocketBase's Go error gives. The s3blob driver adds blob.ErrNotFound to a not-found answer.
/// </summary>
internal sealed class S3Exception(string message, bool notFound = false, Exception? inner = null) : GoNetError(GoStr.FromText(message), inner)
{
    /// <summary>A 404, NoSuchBucket, NoSuchKey or NotFound answer.</summary>
    public bool NotFound { get; } = notFound;

    public S3Exception Prefixed(string text) => new(text + Message, NotFound, this);
}

/// <summary>The headers of a GET or HEAD answer (PocketBase's HeadObjectResponse).</summary>
internal sealed record S3ObjectInfo(string ContentType, DateTime LastModified, long ContentLength, string ContentRange, string ETag,
    IReadOnlyDictionary<string, string> Metadata, string CacheControl, string ContentDisposition, string ContentEncoding,
    string ContentLanguage);

internal sealed record S3ListedObject(string Key, DateTime LastModified, long Size, string ETag);

internal sealed record S3ListResult(List<S3ListedObject> Contents, List<string> CommonPrefixes, string NextContinuationToken);

internal sealed class S3Client(S3Config cfg)
{
    private const string Algorithm = "AWS4-HMAC-SHA256";
    private const string MetadataPrefix = "x-amz-meta-";
    public const int MinPartSize = 6 << 20;
    private const int MaxConcurrency = 5;

    // Like Go's http.DefaultClient: no overall timeout (callers pass a CancellationToken), 30 s to connect, no decompression.
    private static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        ConnectTimeout = TimeSpan.FromSeconds(30),
        PooledConnectionIdleTimeout = TimeSpan.FromSeconds(90),
        AutomaticDecompression = DecompressionMethods.None,
        UseCookies = false,
    }) { Timeout = Timeout.InfiniteTimeSpan };

    public S3Config Config => cfg;

    // ---------------------------------------------------------------- URL

    /// <summary>s3.URL: the endpoint with or without a scheme (https by default), path-style or virtual-host style, the path escaped by AWS's rules.</summary>
    public string Url(string path)
    {
        var scheme = "https";
        var endpoint = cfg.Endpoint.TrimEnd('/');
        if (endpoint.StartsWith("https://", StringComparison.Ordinal)) endpoint = endpoint[8..];
        else if (endpoint.StartsWith("http://", StringComparison.Ordinal)) { endpoint = endpoint[7..]; scheme = "http"; }

        // To prevent double escaping, the path is first parsed (unescaped) like Go's url.Parse; if that fails it stays as is.
        if (GoUrl.TryParseRelative(path, out var plain, out var rawQuery)) path = EscapePath(plain) + (string.IsNullOrEmpty(rawQuery) ? "" : "?" + rawQuery);
        path = path.TrimStart('/');
        return cfg.UsePathStyle ? $"{scheme}://{endpoint}/{cfg.Bucket}/{path}" : $"{scheme}://{cfg.Bucket}.{endpoint}/{path}";
    }

    // ---------------------------------------------------------------- send

    /// <summary>SignAndSend: signs the request with AWS Signature V4 and sends it. 4xx/5xx answers become an <see cref="S3Exception"/>.</summary>
    public async Task<HttpResponseMessage> SendAsync(HttpMethod method, string url, HttpContent? content, IEnumerable<KeyValuePair<string, string>>? headers,
        CancellationToken ct, bool readBody = false)
    {
        Uri uri;
        string shown; // the address as Go's errors show it
        try
        {
            shown = GoStr.ToText(NetUrl.Parse(GoStr.FromText(url)).ToString());
            uri = new Uri(url, new UriCreationOptions { DangerousDisablePathAndQueryCanonicalization = true });
        }
        catch (GoNetError ex) { throw new S3Exception(ex.Message, inner: ex); } // http.NewRequest reads it first, and says what is wrong with it
        catch (UriFormatException ex) { throw new S3Exception($"{GoOp(method)} \"{url}\": {ex.Message}", inner: ex); }
        if (uri.Scheme == "https" && TlsProblem.Value is { } problem) throw new S3Exception($"{GoOp(method)} \"{shown}\": {problem}");

        using var req = new HttpRequestMessage(method, uri) { Content = content };
        var host = Authority(url);
        var amzDate = DateTime.UtcNow.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        var signed = new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            ["host"] = host,
            ["x-amz-content-sha256"] = "UNSIGNED-PAYLOAD",
            ["x-amz-date"] = amzDate,
        };
        req.Headers.TryAddWithoutValidation("Accept-Encoding", "identity");
        req.Headers.Host = host;
        if (headers is not null)
        {
            foreach (var (name, value) in headers)
            {
                var lower = name.ToLowerInvariant();
                if (lower == "content-type")
                {
                    req.Content ??= new ByteArrayContent([]);
                    req.Content.Headers.Remove("Content-Type");
                    req.Content.Headers.TryAddWithoutValidation("Content-Type", value);
                    signed["content-type"] = value;
                }
                else
                {
                    req.Headers.TryAddWithoutValidation(name, value);
                    if (lower.StartsWith("x-amz-", StringComparison.Ordinal)) signed[lower] = value;
                }
            }
        }
        req.Headers.TryAddWithoutValidation("x-amz-content-sha256", "UNSIGNED-PAYLOAD");
        req.Headers.TryAddWithoutValidation("x-amz-date", amzDate);
        req.Headers.TryAddWithoutValidation("authorization", Sign(method.Method, url, signed, amzDate));

        HttpResponseMessage res;
        try { res = await Http.SendAsync(req, readBody ? HttpCompletionOption.ResponseContentRead : HttpCompletionOption.ResponseHeadersRead, ct); }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException)
        {
            throw new S3Exception($"{GoOp(method)} \"{shown}\": {GoReason(ex, url, ct)}", inner: ex);
        }
        if ((int)res.StatusCode < 400) return res;

        using (res)
        {
            byte[] raw;
            try { raw = await res.Content.ReadAsByteArrayAsync(ct); }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException) { raw = []; }
            throw ResponseError((int)res.StatusCode, raw);
        }
    }

    /// <summary>The ResponseError text: "{status} {code}: {message}\n(RAW: {body})".</summary>
    private static S3Exception ResponseError(int status, byte[] raw)
    {
        string code = "", message = "", prefix = "";
        var rawText = Encoding.UTF8.GetString(raw);
        if (raw.Length > 0)
        {
            try
            {
                var root = MiniXml.Parse(rawText);
                if (root.Name != "Error") prefix = $"expected element type <Error> but have <{root.Name}>\n";
                else { code = root.Value("Code"); message = root.Value("Message"); }
            }
            catch (FormatException ex) { prefix = ex.Message + "\n"; }
        }
        var sb = new StringBuilder(prefix).Append(status.ToString(CultureInfo.InvariantCulture)).Append(' ')
            .Append(code.Length > 0 ? code : "S3ResponseError");
        if (message.Length > 0) sb.Append(": ").Append(message);
        if (raw.Length > 0) sb.Append("\n(RAW: ").Append(rawText).Append(')');
        var notFound = status == 404 || code is "NoSuchBucket" or "NoSuchKey" or "NotFound";
        return new S3Exception(sb.ToString(), notFound);
    }

    private string Sign(string method, string url, SortedDictionary<string, string> headers, string amzDate)
    {
        // 1. canonical request
        var afterScheme = url.IndexOf("://", StringComparison.Ordinal) + 3;
        var pathStart = url.IndexOf('/', afterScheme);
        var queryStart = url.IndexOf('?', afterScheme);
        if (pathStart < 0 || (queryStart >= 0 && queryStart < pathStart)) pathStart = queryStart < 0 ? url.Length : queryStart;
        var rawPath = url[pathStart..(queryStart < 0 ? url.Length : queryStart)];
        var path = GoUrl.TryUnescapePath(rawPath, out var bytes) ? EscapePath(bytes) : EscapePath(Encoding.UTF8.GetBytes(rawPath));
        var query = queryStart < 0 ? "" : EscapeQuery(url[(queryStart + 1)..]);

        var canonicalHeaders = new StringBuilder();
        foreach (var (name, value) in headers) canonicalHeaders.Append(name).Append(':').Append(value.Trim().Replace("  ", " ")).Append('\n');
        var signedHeaders = string.Join(';', headers.Keys);
        var canonical = string.Join('\n', method, path, query, canonicalHeaders.ToString(), signedHeaders, headers["x-amz-content-sha256"]);

        // 2-3. string to sign
        var date = amzDate[..8];
        var scope = $"{date}/{cfg.Region}/s3/aws4_request";
        var toSign = $"{Algorithm}\n{amzDate}\n{scope}\n{Sha256Hex(Encoding.UTF8.GetBytes(canonical))}";

        // 4-5. signing key and signature
        Span<byte> key = stackalloc byte[32];
        Crypto.HmacSha256(Encoding.UTF8.GetBytes("AWS4" + cfg.SecretKey), Encoding.UTF8.GetBytes(date), key);
        Crypto.HmacSha256(key, Encoding.UTF8.GetBytes(cfg.Region), key);
        Crypto.HmacSha256(key, "s3"u8, key);
        Crypto.HmacSha256(key, "aws4_request"u8, key);
        Span<byte> signature = stackalloc byte[32];
        Crypto.HmacSha256(key, Encoding.UTF8.GetBytes(toSign), signature);
        return $"{Algorithm} Credential={cfg.AccessKey}/{scope}, SignedHeaders={signedHeaders}, Signature={Convert.ToHexStringLower(signature)}";
    }

    private static string Sha256Hex(ReadOnlySpan<byte> data)
    {
        var sha = Sha256.ForThread;
        Span<byte> hash = stackalloc byte[Sha256.HashSize];
        sha.Reset();
        sha.Append(data);
        sha.Finish(hash);
        return Convert.ToHexStringLower(hash);
    }

    /// <summary>The host and port as written in the URL (Go's URL.Host), which is what is signed and sent.</summary>
    private static string Authority(string url)
    {
        var start = url.IndexOf("://", StringComparison.Ordinal) + 3;
        var end = url.IndexOfAny(['/', '?', '#'], start);
        return url[start..(end < 0 ? url.Length : end)];
    }

    // ---------------------------------------------------------------- escaping (AWS UriEncode)

    /// <summary>escapePath: every "/"-separated part escaped with <see cref="Escape"/>.</summary>
    public static string EscapePath(ReadOnlySpan<byte> path)
    {
        var sb = new StringBuilder(path.Length + 8);
        foreach (var b in path)
        {
            if (b == '/' || !ShouldEscape(b)) sb.Append((char)b);
            else sb.Append('%').Append("0123456789ABCDEF"[b >> 4]).Append("0123456789ABCDEF"[b & 15]);
        }
        return sb.ToString();
    }

    public static string EscapePath(string path) => EscapePath(Encoding.UTF8.GetBytes(path));

    public static string Escape(string s)
    {
        var sb = new StringBuilder(s.Length + 8);
        foreach (var b in Encoding.UTF8.GetBytes(s))
        {
            if (!ShouldEscape(b)) sb.Append((char)b);
            else sb.Append('%').Append("0123456789ABCDEF"[b >> 4]).Append("0123456789ABCDEF"[b & 15]);
        }
        return sb.ToString();
    }

    private static bool ShouldEscape(byte c) => !(char.IsAsciiLetterOrDigit((char)c) || c is (byte)'-' or (byte)'.' or (byte)'_' or (byte)'~');

    /// <summary>escapeQuery over Go's url.ParseQuery: keys sorted, values in order, both escaped with <see cref="Escape"/>.</summary>
    private static string EscapeQuery(string rawQuery)
    {
        var values = new SortedDictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var part in rawQuery.Split('&'))
        {
            if (part.Length == 0 || part.Contains(';')) continue; // Go's ParseQuery skips (and reports) these
            var eq = part.IndexOf('=');
            if (!GoUrl.TryQueryUnescape(eq < 0 ? part : part[..eq], out var k) || !GoUrl.TryQueryUnescape(eq < 0 ? "" : part[(eq + 1)..], out var v)) continue;
            if (!values.TryGetValue(k, out var list)) values[k] = list = [];
            list.Add(v);
        }
        var sb = new StringBuilder();
        foreach (var (k, list) in values)
            foreach (var v in list)
            {
                if (sb.Length > 0) sb.Append('&');
                sb.Append(Escape(k)).Append('=').Append(Escape(v));
            }
        return sb.ToString();
    }

    // ---------------------------------------------------------------- errors

    private static string GoOp(HttpMethod m) => m.Method.Length == 0 ? "" : m.Method[..1] + m.Method[1..].ToLowerInvariant();

    /// <summary>
    /// .NET can't make TLS connections on Linux without OpenSSL 3, and its OpenSSL loader aborts the process when the
    /// library is missing. So the library is looked for first, and its absence becomes an ordinary error (TASKS D9).
    /// </summary>
    internal static readonly Lazy<string?> TlsProblem = new(() =>
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsFreeBSD()) return null;
        if (NativeLibrary.TryLoad("libssl.so.3", out _)) return null;
        return "TLS is not available: OpenSSL 3 (libssl.so.3) was not found on this system; install it or use an http:// endpoint";
    });

    /// <summary>The cause of a failed request in the words Go's net package uses for the common cases.</summary>
    private static string GoReason(Exception ex, string url, CancellationToken ct)
    {
        if (ex is OperationCanceledException) return ct.IsCancellationRequested ? "context canceled" : "context deadline exceeded";
        var host = Authority(url);
        for (var e = ex; e is not null; e = e.InnerException)
        {
            if (e is SocketException se)
            {
                switch (se.SocketErrorCode)
                {
                    case SocketError.ConnectionRefused:
                        return OperatingSystem.IsWindows()
                            ? $"dial tcp {host}: connectex: No connection could be made because the target machine actively refused it."
                            : $"dial tcp {host}: connect: connection refused";
                    case SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain:
                        return $"dial tcp: lookup {host.Split(':')[0]}: no such host";
                    case SocketError.TimedOut:
                        return $"dial tcp {host}: i/o timeout";
                }
                return se.Message;
            }
            if (e.InnerException is null) return e.Message;
        }
        return ex.Message;
    }

    // ---------------------------------------------------------------- object calls

    public async Task<S3ObjectInfo> HeadObjectAsync(string key, CancellationToken ct)
    {
        using var res = await SendAsync(HttpMethod.Head, Url(key), null, null, ct, readBody: true);
        return Info(res);
    }

    /// <summary>GetObject; dispose the returned response when done with its body.</summary>
    public async Task<(HttpResponseMessage Response, S3ObjectInfo Info)> GetObjectAsync(string key, string? range, CancellationToken ct)
    {
        var res = await SendAsync(HttpMethod.Get, Url(key), null, range is null ? null : [new("Range", range)], ct);
        return (res, Info(res));
    }

    public async Task DeleteObjectAsync(string key, CancellationToken ct)
    {
        using var _ = await SendAsync(HttpMethod.Delete, Url(key), null, null, ct, readBody: true);
    }

    /// <summary>CopyObject: a PUT of <paramref name="dstKey"/> with x-amz-copy-source naming the bucket and <paramref name="srcKey"/>.</summary>
    public async Task CopyObjectAsync(string srcKey, string dstKey, CancellationToken ct)
    {
        var source = GoUrl.PathEscape(cfg.Bucket + "/" + srcKey.TrimStart('/'));
        using var res = await SendAsync(HttpMethod.Put, Url(dstKey), null, [new("x-amz-copy-source", source)], ct, readBody: true);
        var text = await res.Content.ReadAsStringAsync(ct);
        // xml.Decoder.Decode into CopyObjectResponse: any root element will do; no element at all is io.EOF.
        if (text.Trim().Length == 0) throw new S3Exception("EOF");
        try { MiniXml.Parse(text); }
        catch (FormatException ex) { throw new S3Exception(ex.Message); }
    }

    public async Task<S3ListResult> ListObjectsAsync(string prefix, string continuationToken, int maxKeys, CancellationToken ct, string delimiter = "")
    {
        // ListParams.Encode: url.Values.Encode, so sorted by key and escaped with QueryEscape.
        var q = new SortedDictionary<string, string>(StringComparer.Ordinal) { ["list-type"] = "2" };
        if (continuationToken.Length > 0) q["continuation-token"] = continuationToken;
        if (delimiter.Length > 0) q["delimiter"] = delimiter;
        if (prefix.Length > 0) q["prefix"] = prefix;
        if (maxKeys > 0) q["max-keys"] = maxKeys.ToString(CultureInfo.InvariantCulture);
        var query = string.Join('&', q.Select(kv => GoUrl.QueryEscape(kv.Key) + "=" + GoUrl.QueryEscape(kv.Value)));
        using var res = await SendAsync(HttpMethod.Get, Url("?" + query), null, null, ct);
        var text = await res.Content.ReadAsStringAsync(ct);
        XmlElement root;
        try { root = MiniXml.Parse(text); }
        catch (FormatException ex) { throw new S3Exception(ex.Message); }
        if (root.Name != "ListBucketResult") throw new S3Exception($"expected element type <ListBucketResult> but have <{root.Name}>");
        var contents = root.All("Contents").Select(c => new S3ListedObject(c.Value("Key"), ParseIsoTime(c.Value("LastModified")),
            long.TryParse(c.Value("Size"), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var size) ? size : 0,
            c.Value("ETag"))).ToList();
        var prefixes = root.All("CommonPrefixes").Select(p => p.Value("Prefix")).ToList();
        return new S3ListResult(contents, prefixes, root.Value("NextContinuationToken"));
    }

    private static DateTime ParseIsoTime(string s) =>
        DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var t) ? t : default;

    private static S3ObjectInfo Info(HttpResponseMessage res)
    {
        string H(string name) => Header(res, name);
        var meta = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, values) in res.Headers.NonValidated)
        {
            var lower = name.ToLowerInvariant();
            if (lower.StartsWith(MetadataPrefix, StringComparison.Ordinal) && values.Count > 0) meta[lower[MetadataPrefix.Length..]] = values.ToString();
        }
        return new S3ObjectInfo(H("Content-Type"), ParseRfc1123(H("Last-Modified")),
            long.TryParse(H("Content-Length"), NumberStyles.None, CultureInfo.InvariantCulture, out var len) ? len : 0,
            H("Content-Range"), H("ETag"), meta, H("Cache-Control"), H("Content-Disposition"), H("Content-Encoding"),
            H("Content-Language"));
    }

    /// <summary>The first value of a response or content header as received (Go's Header.Get), or "".</summary>
    private static string Header(HttpResponseMessage res, string name)
    {
        if (res.Headers.NonValidated.TryGetValues(name, out var v) || res.Content.Headers.NonValidated.TryGetValues(name, out v))
            foreach (var first in v) return first;
        return "";
    }

    /// <summary>Go's time.Parse(time.RFC1123, ...): "Mon, 02 Jan 2006 15:04:05 MST"; the zone name is taken as UTC. Zero time when invalid.</summary>
    private static DateTime ParseRfc1123(string s)
    {
        var space = s.LastIndexOf(' ');
        if (space < 0) return default;
        return DateTime.TryParseExact(s[..space], "ddd, dd MMM yyyy HH:mm:ss", CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var t) ? t : default;
    }

    // ---------------------------------------------------------------- uploads

    /// <summary>
    /// Uploader.Upload: a payload under 6 MB goes in one PUT, a larger one as a multipart upload with up to 5 parts in
    /// flight. <paramref name="headers"/> (Content-Type and the like) go on every request; metadata only on the PUT or init.
    /// </summary>
    public async Task UploadAsync(string key, Stream payload, IReadOnlyList<KeyValuePair<string, string>> headers,
        IReadOnlyDictionary<string, string> metadata, CancellationToken ct)
    {
        var first = await ReadPartAsync(payload, ct);
        var withMeta = headers.Concat(metadata.Select(m => new KeyValuePair<string, string>(MetadataPrefix + m.Key, m.Value))).ToList();
        if (first.Length < MinPartSize)
        {
            using var _ = await SendAsync(HttpMethod.Put, Url(key), new ByteArrayContent(first), withMeta, ct, readBody: true);
            return;
        }

        string uploadId;
        try
        {
            using var init = await SendAsync(HttpMethod.Post, Url(key + "?uploads"), null, withMeta, ct, readBody: true);
            var root = MiniXml.Parse(await init.Content.ReadAsStringAsync(ct));
            uploadId = root.Value("UploadId");
        }
        catch (S3Exception ex) { throw ex.Prefixed("multipart init error: "); }
        catch (FormatException ex) { throw new S3Exception("multipart init error: " + ex.Message); }

        var parts = new List<(int Number, string ETag)>();
        S3Exception? failure = null;
        try
        {
            using var gate = new SemaphoreSlim(MaxConcurrency);
            var running = new List<Task>();
            var data = first;
            for (var number = 1; data.Length > 0 && Volatile.Read(ref failure) is null; number++)
            {
                await gate.WaitAsync(ct);
                var (n, d) = (number, data);
                running.Add(Task.Run(async () =>
                {
                    try
                    {
                        var query = "partNumber=" + n.ToString(CultureInfo.InvariantCulture) + "&uploadId=" + GoUrl.QueryEscape(uploadId);
                        using var res = await SendAsync(HttpMethod.Put, Url(key + "?" + query), new ByteArrayContent(d), headers, ct, readBody: true);
                        var etag = Header(res, "ETag");
                        lock (parts) parts.Add((n, etag));
                    }
                    catch (S3Exception ex) { Interlocked.CompareExchange(ref failure, ex, null); }
                    finally { gate.Release(); }
                }, CancellationToken.None));
                if (d.Length < MinPartSize) break;
                data = await ReadPartAsync(payload, ct);
            }
            await Task.WhenAll(running);
            if (failure is not null) throw failure.Prefixed("multipart upload error: ");

            parts.Sort((a, b) => a.Number.CompareTo(b.Number));
            var xml = new StringBuilder("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<CompleteMultipartUpload>");
            foreach (var (n, etag) in parts)
                xml.Append("<Part><ETag>").Append(MiniXml.Escape(etag)).Append("</ETag><PartNumber>").Append(n.ToString(CultureInfo.InvariantCulture)).Append("</PartNumber></Part>");
            xml.Append("</CompleteMultipartUpload>");
            try
            {
                using var _ = await SendAsync(HttpMethod.Post, Url(key + "?uploadId=" + GoUrl.QueryEscape(uploadId)),
                    new ByteArrayContent(Encoding.UTF8.GetBytes(xml.ToString())), headers, ct, readBody: true);
            }
            catch (S3Exception ex) { throw ex.Prefixed("multipart complete error: "); }
        }
        catch (Exception ex) when (ex is S3Exception or OperationCanceledException)
        {
            // Abort with a working token, so the parts don't linger (they cost storage until aborted).
            try
            {
                using var _ = await SendAsync(HttpMethod.Delete, Url(key + "?uploadId=" + GoUrl.QueryEscape(uploadId)), null, headers,
                    ct.IsCancellationRequested ? CancellationToken.None : ct, readBody: true);
            }
            catch (S3Exception abort) when (ex is S3Exception s3) { throw new S3Exception(abort.Message + "\n" + s3.Message, s3.NotFound, s3); }
            catch (S3Exception) { /* cancelled: the cancellation is the error to report */ }
            throw;
        }
    }

    /// <summary>Up to <see cref="MinPartSize"/> bytes (io.ReadFull): shorter only at the end of the payload.</summary>
    private static async Task<byte[]> ReadPartAsync(Stream payload, CancellationToken ct)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(MinPartSize);
        try
        {
            var n = await payload.ReadAtLeastAsync(buffer.AsMemory(0, MinPartSize), MinPartSize, throwOnEndOfStream: false, ct);
            return buffer.AsSpan(0, n).ToArray();
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }
}

/// <summary>The parts of Go's net/url the S3 client relies on.</summary>
internal static class GoUrl
{
    /// <summary>
    /// url.Parse of a relative reference, as s3.URL uses it: the fragment is dropped (its raw form is only kept when it
    /// differs from the default escaping, which a plain name never does), the query kept raw, the path unescaped.
    /// False (keep the path as it is) where Go's parse fails or would see a scheme.
    /// </summary>
    public static bool TryParseRelative(string s, out byte[] path, out string? rawQuery)
    {
        path = [];
        rawQuery = null;
        var hash = s.IndexOf('#');
        if (hash >= 0)
        {
            if (!TryUnescape(s[(hash + 1)..], plusIsSpace: false, out _)) return false;
            s = s[..hash];
        }
        // A scheme ("letters:") would make it an absolute URL; keys never look like that, so it is left alone.
        var colon = s.IndexOf(':');
        if (colon > 0 && char.IsAsciiLetter(s[0]) && s[..colon].All(c => char.IsAsciiLetterOrDigit(c) || c is '+' or '-' or '.')) return false;
        var q = s.IndexOf('?');
        if (q >= 0) { rawQuery = s[(q + 1)..]; s = s[..q]; }
        if (s.Length > 0 && s[0] != '/')
        {
            var slash = s.IndexOf('/');
            if ((slash < 0 ? s : s[..slash]).Contains(':')) return false; // "first path segment in URL cannot contain colon"
        }
        if (!TryUnescape(s, plusIsSpace: false, out var bytes)) return false;
        path = bytes;
        return true;
    }

    public static bool TryUnescapePath(string s, out byte[] bytes) => TryUnescape(s, plusIsSpace: false, out bytes);

    public static bool TryQueryUnescape(string s, out string value)
    {
        var ok = TryUnescape(s, plusIsSpace: true, out var bytes);
        value = ok ? Encoding.UTF8.GetString(bytes) : "";
        return ok;
    }

    private static bool TryUnescape(string s, bool plusIsSpace, out byte[] bytes)
    {
        var input = Encoding.UTF8.GetBytes(s);
        var output = new List<byte>(input.Length);
        for (var i = 0; i < input.Length; i++)
        {
            var b = input[i];
            if (b == '%')
            {
                if (i + 2 >= input.Length || !Uri.IsHexDigit((char)input[i + 1]) || !Uri.IsHexDigit((char)input[i + 2])) { bytes = []; return false; }
                output.Add((byte)(Convert.ToInt32(((char)input[i + 1]).ToString(), 16) * 16 + Convert.ToInt32(((char)input[i + 2]).ToString(), 16)));
                i += 2;
            }
            else output.Add(plusIsSpace && b == '+' ? (byte)' ' : b);
        }
        bytes = [.. output];
        return true;
    }

    /// <summary>url.QueryEscape: space as "+", letters, digits and -_.~ kept, everything else %XX.</summary>
    public static string QueryEscape(string s) => EscapeWith(s, b => b == ' ' ? "+" : null, b => char.IsAsciiLetterOrDigit((char)b) || b is (byte)'-' or (byte)'_' or (byte)'.' or (byte)'~');

    /// <summary>url.PathEscape: also keeps $&amp;+:=@, escapes / ; , ? and spaces (as %20).</summary>
    public static string PathEscape(string s) => PathEscape(Encoding.UTF8.GetBytes(s));

    public static string PathEscape(ReadOnlySpan<byte> s) => EscapeWith(s, _ => null,
        b => char.IsAsciiLetterOrDigit((char)b) || b is (byte)'-' or (byte)'_' or (byte)'.' or (byte)'~' or (byte)'$' or (byte)'&' or (byte)'+' or (byte)':' or (byte)'=' or (byte)'@');

    private static string EscapeWith(string s, Func<byte, string?> special, Func<byte, bool> keep) => EscapeWith(Encoding.UTF8.GetBytes(s), special, keep);

    private static string EscapeWith(ReadOnlySpan<byte> bytes, Func<byte, string?> special, Func<byte, bool> keep)
    {
        var sb = new StringBuilder(bytes.Length + 8);
        foreach (var b in bytes)
        {
            if (special(b) is { } sp) sb.Append(sp);
            else if (keep(b)) sb.Append((char)b);
            else sb.Append('%').Append("0123456789ABCDEF"[b >> 4]).Append("0123456789ABCDEF"[b & 15]);
        }
        return sb.ToString();
    }
}
