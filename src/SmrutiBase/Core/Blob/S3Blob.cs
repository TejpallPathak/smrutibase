// Ported from PocketBase's tools/filesystem/internal/s3blob (s3blob.go; MIT License, Copyright (c) 2022 - present,
// Gani Georgiev), itself trimmed from gocloud.dev/blob/s3blob (Apache License 2.0, Copyright 2018 The Go Cloud
// Development Kit Authors).
using System.Globalization;
using System.IO.Pipelines;
using System.Text;
using SmrutiBase.GoHttp;
using SmrutiBase.S3;

namespace SmrutiBase.Blob;

/// <summary>
/// s3blob's driver on PocketBase's own S3 client (<see cref="S3Client"/>): keys escaped as PocketBase escapes them,
/// metadata URL-escaped into x-amz-meta-* headers, writes streamed into the uploader (one PUT, or a multipart upload
/// past 6 MB).
/// </summary>
internal sealed class S3BlobDriver : IBlobDriver
{
    private const int DefaultPageSize = 1000;

    private readonly S3Client _s3;

    private S3BlobDriver(S3Client s3) => _s3 = s3;

    /// <summary>s3blob.New: the bucket, endpoint and region are required.</summary>
    public static S3BlobDriver New(S3Config cfg)
    {
        if (cfg.Bucket.Length == 0) throw new GoNetError("s3blob.New: missing bucket name");
        if (cfg.Endpoint.Length == 0) throw new GoNetError("s3blob.New: missing endpoint");
        if (cfg.Region.Length == 0) throw new GoNetError("s3blob.New: missing region");
        return new S3BlobDriver(new S3Client(cfg));
    }

    public void Close() { }

    /// <summary>A 404 or a NoSuchBucket, NoSuchKey or NotFound answer is also blob.ErrNotFound.</summary>
    public GoNetError NormalizeError(GoNetError err)
    {
        if (GoErrors.IsNotFound(err)) return err;
        return GoErrors.Is(err, e => e is S3Exception { NotFound: true }) ? new GoJoinError(err, new BlobNotFoundError()) : err;
    }

    public async Task<BlobListPage> ListPagedAsync(string prefix, string delimiter, int pageSize, string? pageToken, CancellationToken ct)
    {
        if (pageSize == 0) pageSize = DefaultPageSize;
        var resp = await _s3.ListObjectsAsync(prefix.Length > 0 ? EscapeKey(prefix) : "", pageToken ?? "", pageSize, ct,
            delimiter.Length > 0 ? EscapeKey(delimiter) : "");
        var page = new BlobListPage();
        if (resp.NextContinuationToken.Length > 0) page.NextPageToken = resp.NextContinuationToken;
        foreach (var o in resp.Contents) page.Objects.Add(new BlobListObject(UnescapeKey(o.Key), o.LastModified, o.Size, ETagToMD5(o.ETag), false));
        foreach (var p in resp.CommonPrefixes) page.Objects.Add(new BlobListObject(UnescapeKey(p), default, 0, null, true));
        // sort.Slice (not stable) by key; the keys of one page are distinct, so any sort gives the same order.
        if (resp.Contents.Count > 0 && resp.CommonPrefixes.Count > 0) page.Objects.Sort((a, b) => GoOs.CompareStrings(a.Key, b.Key));
        return page;
    }

    public async Task<BlobAttributes> AttributesAsync(string key, CancellationToken ct)
    {
        var info = await _s3.HeadObjectAsync(EscapeKey(key), ct);
        var md = new Dictionary<string, string>(info.Metadata.Count, StringComparer.Ordinal);
        foreach (var (k, v) in info.Metadata) md[BlobHex.Unescape(UrlUnescape(k))] = UrlUnescape(v);
        return new BlobAttributes
        {
            CacheControl = info.CacheControl, ContentDisposition = info.ContentDisposition, ContentEncoding = info.ContentEncoding,
            ContentLanguage = info.ContentLanguage, ContentType = info.ContentType, Metadata = md, ModTime = info.LastModified,
            Size = info.ContentLength, MD5 = ETagToMD5(info.ETag), ETag = info.ETag,
        };
    }

    public async Task<IBlobDriverReader> NewRangeReaderAsync(string key, long offset, long length, CancellationToken ct)
    {
        string? range = null;
        if (offset > 0 && length < 0) range = "bytes=" + offset.ToString(CultureInfo.InvariantCulture) + "-";
        else if (length == 0) range = "bytes=" + offset.ToString(CultureInfo.InvariantCulture) + "-" + offset.ToString(CultureInfo.InvariantCulture);
        else if (length >= 0) range = "bytes=" + offset.ToString(CultureInfo.InvariantCulture) + "-" + (offset + length - 1).ToString(CultureInfo.InvariantCulture);
        var (res, info) = await _s3.GetObjectAsync(EscapeKey(key), range, ct);
        return new Reader(res, length == 0, new BlobReaderAttributes(info.ContentType, info.LastModified, GetSize(info.ContentLength, info.ContentRange)));
    }

    public Task<IBlobDriverWriter> NewTypedWriterAsync(string key, string contentType, BlobWriterOptions opts, CancellationToken ct)
    {
        var md = new Dictionary<string, string>(StringComparer.Ordinal);
        if (opts.Metadata is not null)
        {
            foreach (var (k, v) in opts.Metadata)
                md[BlobHex.Escape(GoUrl.PathEscape(k), (r, i) => r[i] is '@' or ':' or '=')] = GoUrl.PathEscape(v);
        }
        var headers = new List<KeyValuePair<string, string>> { new("Content-Type", contentType) };
        if (opts.CacheControl.Length > 0) headers.Add(new("Cache-Control", opts.CacheControl));
        if (opts.ContentDisposition.Length > 0) headers.Add(new("Content-Disposition", opts.ContentDisposition));
        if (opts.ContentEncoding.Length > 0) headers.Add(new("Content-Encoding", opts.ContentEncoding));
        if (opts.ContentLanguage.Length > 0) headers.Add(new("Content-Language", opts.ContentLanguage));
        if (opts.ContentMD5 is { Length: > 0 }) headers.Add(new("Content-MD5", Convert.ToBase64String(opts.ContentMD5)));
        IBlobDriverWriter w = new Writer(_s3, EscapeKey(key), headers, md);
        return Task.FromResult(w);
    }

    public Task CopyAsync(string dstKey, string srcKey, CancellationToken ct) =>
        _s3.CopyObjectAsync(EscapeKey(srcKey), EscapeKey(dstKey), ct);

    public Task DeleteAsync(string key, CancellationToken ct) => _s3.DeleteObjectAsync(EscapeKey(key), ct);

    // ------------------------------------------------------------------ helpers

    /// <summary>eTagToMD5: the MD5 a quoted hex ETag holds (not a multipart upload's "hex-N").</summary>
    internal static byte[]? ETagToMD5(string etag)
    {
        if (etag.Length < 2 || etag[0] != '"' || etag[^1] != '"') return null;
        var unquoted = etag[1..^1];
        if (unquoted.Length % 2 != 0) return null;
        foreach (var c in unquoted)
            if (!char.IsAsciiHexDigit(c)) return null;
        return Convert.FromHexString(unquoted);
    }

    /// <summary>getSize: a partial answer's whole size is after the "/" of its Content-Range.</summary>
    private static long GetSize(long contentLength, string contentRange)
    {
        var size = contentLength;
        if (contentRange.Length > 0)
        {
            var parts = contentRange.Split('/');
            if (parts.Length == 2 && long.TryParse(parts[1], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var full)) size = full;
        }
        return size;
    }

    /// <summary>s3blob's escapeKey: control characters and the "/" of "../".</summary>
    internal static string EscapeKey(string key) => BlobHex.Escape(key, (r, i) =>
    {
        var c = r[i];
        if (c < 32) return true;
        return i > 1 && c == '/' && r[i - 1] == '.' && r[i - 2] == '.';
    });

    internal static string UnescapeKey(string key) => BlobHex.Unescape(key);

    // url.PathUnescape, or the text as it is when that fails.
    private static string UrlUnescape(string s) => GoUrl.TryUnescapePath(s, out var bytes) ? Encoding.UTF8.GetString(bytes) : s;

    // ------------------------------------------------------------------ reader and writer

    private sealed class Reader(HttpResponseMessage res, bool empty, BlobReaderAttributes attrs) : IBlobDriverReader
    {
        private Stream? _body;

        public BlobReaderAttributes Attributes => attrs;

        public async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct)
        {
            if (empty) return 0; // http.NoBody for a zero-length range
            _body ??= await res.Content.ReadAsStreamAsync(ct);
            try
            {
                return await _body.ReadAsync(buffer, ct);
            }
            catch (Exception e) when (e is IOException or HttpRequestException)
            {
                throw new GoNetError(GoStr.FromText(e.Message), e);
            }
        }

        public void Dispose()
        {
            _body?.Dispose();
            res.Dispose();
        }
    }

    /// <summary>
    /// s3blob's writer: the first write starts the upload in the background, fed through a pipe; closing ends the pipe
    /// and waits for the upload. With no write at all, closing uploads an empty object. A cancelled close stops it.
    /// </summary>
    private sealed class Writer(S3Client s3, string key, List<KeyValuePair<string, string>> headers, Dictionary<string, string> md) : IBlobDriverWriter
    {
        private Pipe? _pipe;
        private Task? _upload;
        private Exception? _err;
        private readonly CancellationTokenSource _cts = new();

        private void Open(Stream payload) => _upload = Task.Run(async () =>
        {
            try
            {
                await s3.UploadAsync(key, payload, headers, md, _cts.Token);
            }
            catch (Exception e)
            {
                _err = e;
                _pipe?.Reader.Complete(e);
            }
        });

        public async ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
        {
            if (data.Length == 0) return;
            if (_pipe is null)
            {
                _pipe = new Pipe();
                Open(_pipe.Reader.AsStream());
            }
            if (_err is not null) throw Error(_err);
            var r = await _pipe.Writer.WriteAsync(data, ct);
            if (r.IsCompleted && _err is not null) throw Error(_err);
        }

        public async Task CloseAsync(bool cancelled)
        {
            if (cancelled) _cts.Cancel();
            if (_pipe is null) Open(Stream.Null);
            else await _pipe.Writer.CompleteAsync(cancelled ? new OperationCanceledException("context canceled") : null);
            await _upload!;
            _cts.Dispose();
            if (cancelled) throw new GoNetError("context canceled");
            if (_err is not null) throw Error(_err);
        }

        private static GoNetError Error(Exception e) => e as GoNetError ?? (e is OperationCanceledException
            ? new GoNetError("context canceled")
            : new GoNetError(GoStr.FromText(e.Message), e));
    }
}
