// Ported from PocketBase's tools/filesystem/blob (bucket.go, reader.go, writer.go, hex.go, driver.go; MIT License,
// Copyright (c) 2022 - present, Gani Georgiev), itself trimmed from gocloud.dev/blob (Apache License 2.0, Copyright 2018
// The Go Cloud Development Kit Authors).
using System.Globalization;
using System.Text;
using SmrutiBase.GoHttp;

namespace SmrutiBase.Blob;

/// <summary>blob.ErrNotFound: "resource not found".</summary>
internal sealed class BlobNotFoundError() : GoNetError("resource not found");

/// <summary>blob.ErrClosed.</summary>
internal sealed class BlobClosedError() : GoNetError("bucket or blob is closed");

/// <summary>errors.Join(a, b): both texts on their own lines.</summary>
internal sealed class GoJoinError(GoNetError first, GoNetError second) : GoNetError(first.GoText + "\n" + second.GoText, first)
{
    public GoNetError First { get; } = first;
    public GoNetError Second { get; } = second;
}

/// <summary>fmt.Errorf("prefix%w", err): the prefix and the error's text; errors.Is looks through it.</summary>
internal sealed class GoWrapError(string prefix, GoNetError inner) : GoNetError(prefix + inner.GoText, inner)
{
    public GoNetError Inner { get; } = inner;
}

/// <summary>errors.Is through the Go errors made here.</summary>
internal static class GoErrors
{
    public static bool Is(Exception? e, Func<Exception, bool> match)
    {
        var stack = new Stack<Exception>();
        if (e is not null) stack.Push(e);
        while (stack.Count > 0)
        {
            var x = stack.Pop();
            if (match(x)) return true;
            switch (x)
            {
                case GoJoinError j: stack.Push(j.Second); stack.Push(j.First); break;
                case GoWrapError w: stack.Push(w.Inner); break;
                case GoPathError p: stack.Push(p.Err); break;
                case GoLinkError l: stack.Push(l.Err); break;
            }
        }
        return false;
    }

    /// <summary>errors.Is(err, blob.ErrNotFound).</summary>
    public static bool IsNotFound(Exception? e) => Is(e, x => x is BlobNotFoundError);

    /// <summary>errors.Is(err, fs.ErrNotExist).</summary>
    public static bool IsNotExist(Exception? e) => Is(e, x => x is GoErrno { IsNotExist: true } or GoNotExistError);

    /// <summary>The Go error of an exception: itself, or its message as a plain error.</summary>
    public static GoNetError Of(Exception e) => e as GoNetError ?? new GoNetError(GoStr.FromText(e.Message), e);
}

/// <summary>blob.HexEscape and HexUnescape: a rune as "__0x&lt;hex&gt;__".</summary>
internal static class BlobHex
{
    public static string Escape(string s, Func<int[], int, bool> shouldEscape)
    {
        var runes = Runes(s);
        var any = false;
        for (var i = 0; i < runes.Length && !any; i++) any = shouldEscape(runes, i);
        if (!any) return s;
        var sb = new StringBuilder(s.Length + 16);
        for (var i = 0; i < runes.Length; i++)
        {
            if (shouldEscape(runes, i)) sb.Append("__0x").Append(runes[i].ToString("x", CultureInfo.InvariantCulture)).Append("__");
            else Append(sb, runes[i]);
        }
        return sb.ToString();
    }

    public static string Unescape(string s)
    {
        if (!s.Contains("__0x", StringComparison.Ordinal)) return s;
        var runes = Runes(s);
        StringBuilder? sb = null;
        for (var i = 0; i < runes.Length; i++)
        {
            if (TryUnescape(runes, i, out var r, out var next))
            {
                if (sb is null)
                {
                    sb = new StringBuilder(s.Length);
                    for (var k = 0; k < i; k++) Append(sb, runes[k]);
                }
                Append(sb, r);
                i = next;
            }
            else sb?.Append(char.ConvertFromUtf32(runes[i]));
        }
        return sb?.ToString() ?? s;
    }

    // []rune(s): lone surrogates become U+FFFD, as Go decodes the UTF-8 a .NET string becomes.
    private static int[] Runes(string s)
    {
        var list = new List<int>(s.Length);
        foreach (var r in s.EnumerateRunes()) list.Add(r.Value);
        return [.. list];
    }

    // string(rune): an invalid code point is U+FFFD.
    private static void Append(StringBuilder sb, int r) =>
        sb.Append(r is < 0 or > 0x10FFFF or (>= 0xD800 and <= 0xDFFF) ? "\uFFFD" : char.ConvertFromUtf32(r));

    private static bool TryUnescape(int[] r, int i, out int value, out int next)
    {
        value = 0;
        next = i;
        if (r[i] != '_') return false;
        if (++i >= r.Length || r[i] != '_') return false;
        if (++i >= r.Length || r[i] != '0') return false;
        if (++i >= r.Length || r[i] != 'x') return false;
        i++;
        var hex = new StringBuilder();
        for (; i < r.Length && r[i] != '_'; i++) hex.Append(char.ConvertFromUtf32(r[i] is >= 0xD800 and <= 0xDFFF ? 0xFFFD : r[i]));
        if (i >= r.Length || r[i] != '_') return false;
        if (++i >= r.Length || r[i] != '_') return false;
        // strconv.ParseInt(hex, 16, 32): an optional sign, hex digits, within int32.
        var text = hex.ToString();
        var neg = false;
        if (text.Length > 0 && text[0] is '+' or '-')
        {
            neg = text[0] == '-';
            text = text[1..];
        }
        if (text.Length == 0) return false;
        long v = 0;
        foreach (var c in text)
        {
            if (!char.IsAsciiHexDigit(c)) return false;
            v = v * 16 + Convert.ToInt32(c.ToString(), 16);
            if (v > (neg ? 1L << 31 : int.MaxValue)) return false;
        }
        value = (int)(neg ? -v : v);
        next = i;
        return true;
    }
}

/// <summary>blob.Attributes: an object's metadata (the JSON goja shows names them in lower camel case).</summary>
internal sealed class BlobAttributes
{
    public string CacheControl { get; init; } = "";
    public string ContentDisposition { get; init; } = "";
    public string ContentEncoding { get; init; } = "";
    public string ContentLanguage { get; init; } = "";
    public string ContentType { get; init; } = "";
    /// <summary>Null when the object has none (a nil map in Go).</summary>
    public Dictionary<string, string>? Metadata { get; init; }
    /// <summary>Go's zero time when unknown (both drivers leave it so).</summary>
    public DateTime CreateTime { get; init; }
    public DateTime ModTime { get; init; }
    public long Size { get; init; }
    /// <summary>Null when unknown.</summary>
    public byte[]? MD5 { get; init; }
    public string ETag { get; init; } = "";
}

/// <summary>blob.ListObject.</summary>
internal sealed record BlobListObject(string Key, DateTime ModTime, long Size, byte[]? MD5, bool IsDir);

/// <summary>blob.ListPage.</summary>
internal sealed class BlobListPage
{
    public List<BlobListObject> Objects { get; } = [];
    public string? NextPageToken { get; set; }
}

/// <summary>blob.WriterOptions.</summary>
internal sealed class BlobWriterOptions
{
    public long BufferSize { get; set; }
    public long MaxConcurrency { get; set; }
    public string CacheControl { get; set; } = "";
    public string ContentDisposition { get; set; } = "";
    public string ContentEncoding { get; set; } = "";
    public string ContentLanguage { get; set; } = "";
    public string ContentType { get; set; } = "";
    public bool DisableContentTypeDetection { get; set; }
    public byte[]? ContentMD5 { get; set; }
    public Dictionary<string, string>? Metadata { get; set; }
}

/// <summary>blob.ReaderAttributes.</summary>
internal sealed record BlobReaderAttributes(string ContentType, DateTime ModTime, long Size);

/// <summary>blob.DriverReader: an open object body with its attributes.</summary>
internal interface IBlobDriverReader : IDisposable
{
    ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct);
    BlobReaderAttributes Attributes { get; }
}

/// <summary>blob.DriverWriter. <see cref="CloseAsync"/> with <c>cancelled</c> abandons the write (a cancelled context).</summary>
internal interface IBlobDriverWriter
{
    ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct);
    Task CloseAsync(bool cancelled);
}

/// <summary>blob.Driver.</summary>
internal interface IBlobDriver
{
    GoNetError NormalizeError(GoNetError err);
    Task<BlobAttributes> AttributesAsync(string key, CancellationToken ct);
    Task<BlobListPage> ListPagedAsync(string prefix, string delimiter, int pageSize, string? pageToken, CancellationToken ct);
    Task<IBlobDriverReader> NewRangeReaderAsync(string key, long offset, long length, CancellationToken ct);
    Task<IBlobDriverWriter> NewTypedWriterAsync(string key, string contentType, BlobWriterOptions opts, CancellationToken ct);
    Task CopyAsync(string dstKey, string srcKey, CancellationToken ct);
    Task DeleteAsync(string key, CancellationToken ct);
    void Close();
}

/// <summary>blob.Bucket: a driver behind PocketBase's checks and error wrapping ("[key: ...] ...").</summary>
internal sealed class BlobBucket(IBlobDriver drv)
{
    private volatile bool _closed;

    internal IBlobDriver Driver => drv;

    /// <summary>bucket.List: an iterator over the objects under <paramref name="prefix"/>, a page at a time.</summary>
    public BlobListIterator List(string prefix, string delimiter = "") => new(this, prefix, delimiter);

    /// <summary>bucket.Attributes, metadata keys in lower case.</summary>
    public async Task<BlobAttributes> AttributesAsync(string key, CancellationToken ct = default)
    {
        CheckKey("Attributes key", key);
        if (_closed) throw new BlobClosedError();
        BlobAttributes a;
        try
        {
            a = await drv.AttributesAsync(key, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            throw Wrap(e, key);
        }
        Dictionary<string, string>? md = null;
        if (a.Metadata is { Count: > 0 })
        {
            md = new Dictionary<string, string>(a.Metadata.Count, StringComparer.Ordinal);
            foreach (var (k, v) in a.Metadata) md[k.ToLowerInvariant()] = v;
        }
        return new BlobAttributes
        {
            CacheControl = a.CacheControl, ContentDisposition = a.ContentDisposition, ContentEncoding = a.ContentEncoding,
            ContentLanguage = a.ContentLanguage, ContentType = a.ContentType, Metadata = md, CreateTime = a.CreateTime,
            ModTime = a.ModTime, Size = a.Size, MD5 = a.MD5, ETag = a.ETag,
        };
    }

    /// <summary>bucket.Exists: false for a missing object, the error for anything else.</summary>
    public async Task<bool> ExistsAsync(string key, CancellationToken ct = default)
    {
        try
        {
            await AttributesAsync(key, ct);
            return true;
        }
        catch (GoNetError e) when (GoErrors.IsNotFound(e))
        {
            return false;
        }
    }

    public Task<BlobReader> NewReaderAsync(string key, CancellationToken ct = default) => NewRangeReaderAsync(key, 0, -1, ct);

    public async Task<BlobReader> NewRangeReaderAsync(string key, long offset, long length, CancellationToken ct = default)
    {
        if (_closed) throw new BlobClosedError();
        if (offset < 0) throw new GoNetError("NewRangeReader offset must be non-negative (" + offset.ToString(CultureInfo.InvariantCulture) + ")");
        CheckKey("NewRangeReader key", key);
        IBlobDriverReader r;
        try
        {
            r = await drv.NewRangeReaderAsync(key, offset, length, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            throw Wrap(e, key);
        }
        return new BlobReader(this, r, key, offset, length);
    }

    /// <summary>
    /// bucket.NewWriter: with a content type (or detection turned off) the driver's writer opens now; otherwise the first
    /// 512 bytes are held to sniff one (http.DetectContentType).
    /// </summary>
    public async Task<BlobWriter> NewWriterAsync(string key, BlobWriterOptions? opts, CancellationToken ct = default)
    {
        CheckKey("NewWriter key", key);
        opts ??= new BlobWriterOptions();
        var dopts = new BlobWriterOptions
        {
            CacheControl = opts.CacheControl, ContentDisposition = opts.ContentDisposition, ContentEncoding = opts.ContentEncoding,
            ContentLanguage = opts.ContentLanguage, ContentMD5 = opts.ContentMD5, BufferSize = opts.BufferSize,
            MaxConcurrency = opts.MaxConcurrency, DisableContentTypeDetection = opts.DisableContentTypeDetection,
        };
        if (opts.Metadata is { Count: > 0 })
        {
            var md = new Dictionary<string, string>(opts.Metadata.Count, StringComparer.Ordinal);
            foreach (var (k, v) in opts.Metadata)
            {
                if (k.Length == 0) throw new GoNetError("WriterOptions.Metadata keys may not be empty strings");
                if (!ValidUtf16(k)) throw new GoNetError("WriterOptions.Metadata keys must be valid UTF-8 strings: " + GoStr.Quote(GoStr.FromText(k)));
                if (!ValidUtf16(v)) throw new GoNetError("WriterOptions.Metadata values must be valid UTF-8 strings: " + GoStr.Quote(GoStr.FromText(v)));
                var lower = k.ToLowerInvariant();
                if (!md.TryAdd(lower, v))
                    throw new GoNetError("WriterOptions.Metadata has a duplicate case-insensitive metadata key: " + GoStr.Quote(GoStr.FromText(lower)));
            }
            dopts.Metadata = md;
        }
        if (_closed) throw new BlobClosedError();
        var w = new BlobWriter(this, key, opts.ContentMD5);
        if (opts.ContentType.Length > 0 || opts.DisableContentTypeDetection)
        {
            var type = "";
            if (opts.ContentType.Length > 0)
            {
                if (!GoMediaType.TryParse(opts.ContentType, out var mediaType, out var parameters, out var error))
                    throw new GoNetError(error!);
                type = GoMediaType.Format(mediaType, parameters);
            }
            try
            {
                w.Open(await drv.NewTypedWriterAsync(key, type, dopts, ct));
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                throw Wrap(e, key);
            }
        }
        else w.Defer(dopts);
        return w;
    }

    /// <summary>bucket.Copy, errors keyed "src -> dst".</summary>
    public async Task CopyAsync(string dstKey, string srcKey, CancellationToken ct = default)
    {
        CheckKey("Copy srcKey", srcKey);
        CheckKey("Copy dstKey", dstKey);
        if (_closed) throw new BlobClosedError();
        try
        {
            await drv.CopyAsync(dstKey, srcKey, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            throw Wrap(e, srcKey + " -> " + dstKey);
        }
    }

    public async Task DeleteAsync(string key, CancellationToken ct = default)
    {
        CheckKey("Delete key", key);
        if (_closed) throw new BlobClosedError();
        try
        {
            await drv.DeleteAsync(key, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            throw Wrap(e, key);
        }
    }

    /// <summary>bucket.Close: ErrClosed the second time.</summary>
    public void Close()
    {
        lock (this)
        {
            if (_closed) throw new BlobClosedError();
            _closed = true;
        }
        drv.Close();
    }

    internal bool Closed => _closed;

    /// <summary>wrapError: the driver's normalized error, keyed when there is a key.</summary>
    internal GoNetError Wrap(Exception e, string key)
    {
        var err = drv.NormalizeError(GoErrors.Of(e));
        return key.Length > 0 ? new GoWrapError("[key: " + GoStr.FromText(key) + "] ", err) : err;
    }

    private static void CheckKey(string what, string key)
    {
        if (!ValidUtf16(key)) throw new GoNetError(what + " must be a valid UTF-8 string: " + GoStr.Quote(GoStr.FromText(key)));
    }

    private static bool ValidUtf16(string s)
    {
        for (var i = 0; i < s.Length; i++)
        {
            if (!char.IsSurrogate(s[i])) continue;
            if (char.IsHighSurrogate(s[i]) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1])) i++;
            else return false;
        }
        return true;
    }
}

/// <summary>blob.ListIterator: <see cref="NextAsync"/> gives null at the end (io.EOF).</summary>
internal sealed class BlobListIterator(BlobBucket bucket, string prefix, string delimiter)
{
    private BlobListPage? _page;
    private int _next;
    private string? _token;

    public async Task<BlobListObject?> NextAsync(CancellationToken ct = default)
    {
        while (true)
        {
            if (_page is not null)
            {
                if (_next < _page.Objects.Count) return _page.Objects[_next++];
                if (string.IsNullOrEmpty(_page.NextPageToken)) return null;
                _token = _page.NextPageToken;
            }
            if (bucket.Closed) throw new BlobClosedError();
            try
            {
                _page = await bucket.Driver.ListPagedAsync(prefix, delimiter, 0, _token, ct);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                throw bucket.Wrap(e, "");
            }
            _next = 0;
        }
    }
}

/// <summary>
/// blob.Reader, an io.ReadSeekCloser: a seek only records the offset, and the next read reopens the object from there
/// (a new range reader), as PocketBase's does.
/// </summary>
internal sealed class BlobReader : Stream
{
    private readonly BlobBucket _bucket;
    private IBlobDriverReader _r;
    private readonly long _baseOffset, _baseLength;
    private long _relative;
    private long _saved = -1;
    private bool _closed;

    internal BlobReader(BlobBucket bucket, IBlobDriverReader r, string key, long baseOffset, long baseLength)
    {
        _bucket = bucket;
        _r = r;
        Key = key;
        _baseOffset = baseOffset;
        _baseLength = baseLength;
    }

    public string Key { get; }

    public string ContentType => _r.Attributes.ContentType;

    public DateTime ModTime => _r.Attributes.ModTime;

    public long Size => _r.Attributes.Size;

    public bool IsClosed => _closed;

    /// <summary>Whether the times are a local file's (os.Stat gives them in the local zone; S3's are UTC).</summary>
    internal bool LocalTimes => _bucket.Driver is FileBlobDriver;

    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;
    public override long Length => Size;
    public override long Position { get => _relative; set => Seek(value, SeekOrigin.Begin); }

    /// <summary>Read; 0 at the end (io.EOF), Go's wrapped error otherwise.</summary>
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        if (_saved != -1)
        {
            if (_relative == _saved) _saved = -1;
            else
            {
                var length = _baseLength;
                if (length >= 0)
                {
                    length -= _relative;
                    if (length < 0)
                        throw new GoNetError("invalid Seek (base length " + _baseLength.ToString(CultureInfo.InvariantCulture) +
                            ", relative offset " + _relative.ToString(CultureInfo.InvariantCulture) + ")");
                }
                IBlobDriverReader next;
                try
                {
                    next = await _bucket.Driver.NewRangeReaderAsync(Key, _baseOffset + _relative, length, ct);
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    throw _bucket.Wrap(e, Key);
                }
                _r.Dispose();
                _saved = -1;
                _r = next;
            }
        }
        int n;
        try
        {
            n = await _r.ReadAsync(buffer, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            throw _bucket.Wrap(e, Key);
        }
        _relative += n;
        return n;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
        ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        var tmp = new byte[buffer.Length];
        var n = ReadAsync(tmp.AsMemory()).AsTask().GetAwaiter().GetResult();
        tmp.AsSpan(0, n).CopyTo(buffer);
        return n;
    }

    /// <summary>reader.Seek: a negative result is an error (the offset becomes 0); past the end is clamped, as Go logs and clamps.</summary>
    public override long Seek(long offset, SeekOrigin origin)
    {
        if (_saved == -1) _saved = _relative;
        var max = Size - _baseOffset;
        if (_baseLength >= 0 && _baseLength < max) max = _baseLength;
        _relative = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => _relative + offset,
            _ => max + offset,
        };
        if (_relative < 0)
        {
            var invalid = _relative;
            _relative = 0;
            throw new GoNetError("Seek resulted in invalid offset " + invalid.ToString(CultureInfo.InvariantCulture) + ", using 0");
        }
        if (_relative > max) _relative = max;
        return _relative;
    }

    /// <summary>reader.Close.</summary>
    public void CloseReader()
    {
        _closed = true;
        try
        {
            _r.Dispose();
        }
        catch (Exception e)
        {
            throw _bucket.Wrap(e, Key);
        }
    }

    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_closed)
        {
            _closed = true;
            try { _r.Dispose(); }
            catch (IOException) { }
        }
        base.Dispose(disposing);
    }
}

/// <summary>
/// blob.Writer, an io.WriteCloser: without a content type it holds the first 512 bytes, sniffs a type from them, then
/// opens the driver's writer. <see cref="CloseAsync"/> finishes the object; until then nothing is visible.
/// </summary>
internal sealed class BlobWriter
{
    private readonly BlobBucket _bucket;
    private readonly byte[]? _contentMD5;
    private readonly Md5? _md5;
    private IBlobDriverWriter? _w;
    private BlobWriterOptions? _opts;
    private MemoryStream? _buf;
    private bool _cancelled;

    internal BlobWriter(BlobBucket bucket, string key, byte[]? contentMD5)
    {
        _bucket = bucket;
        Key = key;
        _contentMD5 = contentMD5 is { Length: > 0 } ? contentMD5 : null;
        if (_contentMD5 is not null) _md5 = new Md5();
    }

    public string Key { get; }

    public bool IsClosed { get; private set; }

    internal void Open(IBlobDriverWriter w) => _w = w;

    internal void Defer(BlobWriterOptions opts)
    {
        _opts = opts;
        _buf = new MemoryStream();
    }

    public async ValueTask<int> WriteAsync(ReadOnlyMemory<byte> p, CancellationToken ct = default)
    {
        _md5?.Append(p.Span);
        if (_w is not null) return await WriteThroughAsync(p, ct);
        if (_buf!.Length == 0 && p.Length >= GoSniff.SniffLen) return await OpenAsync(p, ct);
        _buf.Write(p.Span);
        if (_buf.Length >= GoSniff.SniffLen) await OpenAsync(_buf.ToArray(), ct);
        return p.Length;
    }

    /// <summary>writer.ReadFrom: copies <paramref name="r"/> through in 4 KB reads, as readFromWriteTo does.</summary>
    public async Task<long> ReadFromAsync(Stream r, CancellationToken ct = default)
    {
        var buf = new byte[4096];
        long total = 0;
        while (true)
        {
            var n = await r.ReadAsync(buf, ct);
            if (n == 0) return total;
            total += n;
            await WriteAsync(buf.AsMemory(0, n), ct);
        }
    }

    /// <summary>writer.Close: checks the expected MD5, then finishes the object (opening the writer first if it never filled 512 bytes).</summary>
    public async Task CloseAsync()
    {
        IsClosed = true;
        if (_contentMD5 is not null)
        {
            var sum = _md5!.Finish();
            if (!sum.AsSpan().SequenceEqual(_contentMD5))
            {
                _cancelled = true;
                if (_w is not null) await _w.CloseAsync(cancelled: true);
                throw new GoNetError("the WriterOptions.ContentMD5 you specified (" + Convert.ToHexString(_contentMD5) +
                    ") did not match what was written (" + Convert.ToHexString(sum) + ")");
            }
        }
        if (_w is null) await OpenAsync(_buf!.ToArray(), CancellationToken.None);
        try
        {
            await _w!.CloseAsync(_cancelled);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            throw _bucket.Wrap(e, Key);
        }
    }

    /// <summary>Abandons the write (Go cancels its context before Close).</summary>
    public async Task AbortAsync()
    {
        IsClosed = true;
        _cancelled = true;
        if (_w is not null)
        {
            try { await _w.CloseAsync(cancelled: true); }
            catch (Exception) { /* the cancellation is what matters */ }
        }
    }

    private async ValueTask<int> OpenAsync(ReadOnlyMemory<byte> p, CancellationToken ct)
    {
        var type = GoSniff.DetectContentType(p.Span);
        try
        {
            _w = await _bucket.Driver.NewTypedWriterAsync(Key, type, _opts!, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            throw _bucket.Wrap(e, Key);
        }
        _buf = null;
        _opts = null;
        return await WriteThroughAsync(p, ct);
    }

    private async ValueTask<int> WriteThroughAsync(ReadOnlyMemory<byte> p, CancellationToken ct)
    {
        try
        {
            await _w!.WriteAsync(p, ct);
            return p.Length;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            throw _bucket.Wrap(e, Key);
        }
    }
}
