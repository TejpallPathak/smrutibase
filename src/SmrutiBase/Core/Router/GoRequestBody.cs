namespace SmrutiBase;

/// <summary>
/// A chunked body under a body limit (<see cref="Apis.LimitBody"/>): PocketBase's maxBytesReader without its rereads.
/// A read past the limit gives the bytes up to it, and every read after that throws the 413.
/// </summary>
internal sealed class LimitedBody(Stream inner, long limit) : Stream
{
    private long _remaining = limit;
    private bool _tooLarge;

    public Stream Inner => inner;

    /// <summary>Whether something has read from it: until then <see cref="GoRequestBody"/> can take its place.</summary>
    public bool Used { get; private set; }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (_tooLarge) throw Apis.TooLarge();
        if (buffer.Length == 0) return 0;
        Used = true;
        // one byte more than the limit allows is enough to know the body is over it
        if (buffer.Length - 1 > _remaining) buffer = buffer[..(int)(_remaining + 1)];
        var n = await inner.ReadAsync(buffer, cancellationToken);
        if (n <= _remaining)
        {
            _remaining -= n;
            return n;
        }
        n = (int)_remaining;
        _remaining = 0;
        _tooLarge = true;
        return n > 0 ? n : throw Apis.TooLarge();
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

/// <summary>
/// A request's body as PocketBase's routes read it (B9 phase 2 step 4, part 9): router.RereadableReadCloser over the
/// network body (every byte read is copied, and at the end of the body the copy becomes the body, so it can be read
/// again), under the body-limit middleware's maxBytesReader (which remembers the end of the body until something
/// calls <see cref="Reread"/>). So a plain read uses the body up, and BindBody and RequestInfo, which call
/// <see cref="Reread"/> after decoding JSON, leave it to be read once more. Made on first use (a script's
/// <c>e.request.body</c> or <c>e.bindBody</c>) by <see cref="RequestEvent.GoBody"/>, which also makes it the request's
/// body, so the server's own body reading goes through it from then on.
/// </summary>
internal sealed class GoRequestBody : Stream
{
    private Stream _src;
    private bool _srcIsNet;
    // The bytes left by the Content-Length: Go's body returns the end of the body with its last bytes.
    private long _netLeft;
    private MemoryStream? _copy;
    private readonly long? _limit;
    private long _remaining;
    private bool _stickyEof, _tooLarge, _pendingEof, _closed;

    /// <summary>A body still to be read from the network.</summary>
    public GoRequestBody(Stream net, long? contentLength, long? limit)
    {
        _src = net;
        _srcIsNet = true;
        _netLeft = contentLength ?? -1;
        _limit = limit;
        _remaining = limit ?? 0;
    }

    /// <summary>
    /// A body the server has already read: <paramref name="rewound"/> holds it when what read it called Reread (a
    /// JSON body decoded without an error); otherwise it is used up.
    /// </summary>
    public static GoRequestBody After(byte[]? rewound, long? limit)
    {
        var body = new GoRequestBody(Null, 0, limit);
        if (rewound is not null)
        {
            body._src = new MemoryStream(rewound, writable: false);
            body._srcIsNet = false;
        }
        else if (limit is not null) body._stickyEof = true;
        return body;
    }

    /// <summary>
    /// One Go Read: the count read, and whether it ended the body (Go may return the end with the last bytes, as a
    /// Content-Length body does).
    /// </summary>
    public async ValueTask<(int Count, bool Eof)> GoReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        if (_closed) throw new IOException("http: invalid Read on closed Body");
        if (_limit is not null)
        {
            if (_tooLarge) throw Apis.TooLarge();
            if (_stickyEof) return (0, true);
        }
        if (buffer.Length == 0) return (0, false);
        if (_limit is not null && buffer.Length - 1 > _remaining) buffer = buffer[..(int)(_remaining + 1)];

        // RereadableReadCloser.Read
        var n = await _src.ReadAsync(buffer, ct);
        bool eof;
        if (_srcIsNet)
        {
            if (_netLeft > 0) _netLeft -= n;
            eof = n == 0 || _netLeft == 0;
        }
        else eof = n == 0;
        if (n > 0) (_copy ??= new MemoryStream()).Write(buffer.Span[..n]);
        if (eof) RereadInner();

        // maxBytesReader.Read
        if (_limit is null) return (n, eof);
        if (n <= _remaining)
        {
            _remaining -= n;
            _stickyEof = eof;
            return (n, eof);
        }
        n = (int)_remaining;
        _remaining = 0;
        _tooLarge = true;
        return (n, true);
    }

    /// <summary>
    /// Go's Rereader on the outer reader: the copy of what was read becomes the body (if the end wasn't reached), and
    /// the body limit starts again.
    /// </summary>
    public void Reread()
    {
        RereadInner();
        if (_limit is null) return;
        _remaining = _limit.Value;
        _stickyEof = false;
        _tooLarge = false;
    }

    private void RereadInner()
    {
        if (_copy is null) return;
        _src = new MemoryStream(_copy.GetBuffer(), 0, (int)_copy.Length, writable: false);
        _srcIsNet = false;
        _copy = null;
    }

    /// <summary>Go's io.ReadAll on the body.</summary>
    public async Task<byte[]> ReadAllAsync(CancellationToken ct = default)
    {
        var all = new MemoryStream();
        var buffer = new byte[4096];
        while (true)
        {
            var (n, eof) = await GoReadAsync(buffer, ct);
            all.Write(buffer, 0, n);
            if (_tooLarge) throw Apis.TooLarge();
            if (eof) return all.ToArray();
        }
    }

    // ---- Stream: a read that ended the body returns its bytes, and the next read 0 ----

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (_pendingEof)
        {
            _pendingEof = false;
            return 0;
        }
        var (n, eof) = await GoReadAsync(buffer, cancellationToken);
        // Go returns the bytes up to the limit with the error; a .NET reader gets them, then the error, never an end
        if (n == 0 && _tooLarge) throw Apis.TooLarge();
        if (eof && n > 0 && _limit is null) _pendingEof = true;
        return n;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    // Scripts read on the request's thread, as goja's Go calls block their goroutine.
    public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    public override void Close()
    {
        _closed = true;
        base.Close();
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
