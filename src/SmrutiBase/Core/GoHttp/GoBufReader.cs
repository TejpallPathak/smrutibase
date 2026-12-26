using System.Text;

namespace SmrutiBase.GoHttp;

/// <summary>
/// Go's bufio.Reader over a connection, as net/http's transport reads with it: a 4 KB buffer, lines as textproto reads
/// them, and the read limit the transport puts on a response's header.
/// </summary>
internal sealed class GoBufReader(Stream stream, Func<Exception, GoNetError> mapError, int size = 4096)
{
    public const long MaxHeaderBytes = 10 << 20;

    readonly byte[] _buf = new byte[size];
    int _r, _w;
    bool _eof;
    GoNetError? _failed;

    /// <summary>The bytes the reader may still take from the stream (persistConn.readLimit), or -1 for no limit.</summary>
    public long Limit = -1;

    /// <summary>The stream has ended (persistConn.sawEOF).</summary>
    public bool SawEof => _eof;

    public int Buffered => _w - _r;

    async ValueTask<bool> FillAsync(CancellationToken ct)
    {
        if (_eof) return false;
        if (_failed is { } earlier)
        {
            _failed = null;
            throw earlier;
        }
        if (_r > 0)
        {
            Buffer.BlockCopy(_buf, _r, _buf, 0, _w - _r);
            _w -= _r;
            _r = 0;
        }
        var room = _buf.Length - _w;
        if (Limit >= 0)
        {
            if (Limit == 0) throw new GoNetError("read limit of " + MaxHeaderBytes + " bytes exhausted");
            room = (int)Math.Min(room, Limit);
        }
        int n;
        try
        {
            n = await stream.ReadAsync(_buf.AsMemory(_w, room), ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (GoNetError)
        {
            throw;
        }
        catch (Exception e)
        {
            throw mapError(e);
        }
        if (Limit >= 0) Limit -= n;
        if (n == 0)
        {
            _eof = true;
            return false;
        }
        _w += n;
        return true;
    }

    // bufio keeps an error until the next read when there is something to give out first
    async ValueTask<bool> TryFillAsync(CancellationToken ct)
    {
        try
        {
            return await FillAsync(ct);
        }
        catch (GoNetError e)
        {
            _failed = e;
            return false;
        }
    }

    /// <summary>The next byte without taking it; -1 at the end of the stream, and on an error, which the next read gives.</summary>
    public async ValueTask<int> PeekByteQuietlyAsync(CancellationToken ct) => _r == _w && !await TryFillAsync(ct) ? -1 : _buf[_r];

    /// <summary>The next byte without taking it, or -1 at the end of the stream.</summary>
    public async ValueTask<int> PeekByteAsync(CancellationToken ct)
    {
        if (_r == _w && !await FillAsync(ct)) return -1;
        return _buf[_r];
    }

    public async ValueTask<int> ReadByteAsync(CancellationToken ct)
    {
        if (_r == _w && !await FillAsync(ct)) return -1;
        return _buf[_r++];
    }

    /// <summary>bufio.Peek(n): up to n bytes (fewer at the end of the stream).</summary>
    public async ValueTask<byte[]> PeekAsync(int n, CancellationToken ct)
    {
        while (_w - _r < n && await FillAsync(ct))
        {
        }
        return _buf.AsSpan(_r, Math.Min(n, _w - _r)).ToArray();
    }

    public void Discard(int n) => _r += Math.Min(n, _w - _r);

    /// <summary>
    /// textproto's readLineSlice on bufio.ReadLine: the line without its "\n" (and a "\r" before it), a last line
    /// without "\n" as it is, null at the end of the stream; "message too large" past <paramref name="limit"/> bytes.
    /// </summary>
    public async ValueTask<string?> ReadLineAsync(long limit, CancellationToken ct)
    {
        var sb = new StringBuilder();
        var any = false;
        while (true)
        {
            if (_r == _w && !(any ? await TryFillAsync(ct) : await FillAsync(ct)))
            {
                if (!any) return null;
                return sb.ToString();
            }
            any = true;
            var i = Array.IndexOf(_buf, (byte)'\n', _r, _w - _r);
            var end = i >= 0 ? i : _w;
            if (limit >= 0 && sb.Length + (end - _r) > limit) throw new GoNetError("message too large");
            for (var k = _r; k < end; k++) sb.Append((char)_buf[k]);
            _r = i >= 0 ? i + 1 : _w;
            if (i >= 0)
            {
                if (sb.Length > 0 && sb[^1] == '\r') sb.Length--;
                return sb.ToString();
            }
        }
    }

    /// <summary>
    /// bufio.ReadSlice('\n') as the chunked reader's readChunkLine uses it: the line with its "\n"; "header line too long"
    /// when it doesn't fit the buffer, "unexpected EOF" when the stream ends first.
    /// </summary>
    public async ValueTask<byte[]> ReadSliceLineAsync(CancellationToken ct)
    {
        var searched = 0;
        while (true)
        {
            var i = Array.IndexOf(_buf, (byte)'\n', _r + searched, _w - _r - searched);
            if (i >= 0)
            {
                var line = _buf[_r..(i + 1)];
                _r = i + 1;
                return line;
            }
            searched = _w - _r;
            if (_w - _r == _buf.Length) throw new GoNetError("header line too long");
            if (!await FillAsync(ct)) throw GoNetError.UnexpectedEof();
        }
    }

    /// <summary>bufio.ReadSlice('\n'): the line with its "\n", or what was left when the stream ended first; "bufio: buffer full" for a longer one.</summary>
    public async ValueTask<(byte[] Line, bool Eof)> TakeLineAsync(CancellationToken ct)
    {
        var searched = 0;
        while (true)
        {
            var i = Array.IndexOf(_buf, (byte)'\n', _r + searched, _w - _r - searched);
            var end = i >= 0 ? i + 1 : _w;
            if (i < 0)
            {
                searched = _w - _r;
                if (searched == _buf.Length) throw new GoNetError("bufio: buffer full");
                if (await FillAsync(ct)) continue;
                end = _w;
            }
            var line = _buf[_r..end];
            _r = end;
            return (line, i < 0);
        }
    }

    /// <summary>What the buffer holds now (bufio.Peek(Buffered())), without a read.</summary>
    public ReadOnlySpan<byte> Held => _buf.AsSpan(_r, _w - _r);

    /// <summary>Read: from the buffer, refilling it when empty; 0 at the end of the stream.</summary>
    public async ValueTask<int> ReadAsync(Memory<byte> dst, CancellationToken ct)
    {
        if (dst.Length == 0) return 0;
        if (_r == _w && !await FillAsync(ct)) return 0;
        var n = Math.Min(dst.Length, _w - _r);
        _buf.AsMemory(_r, n).CopyTo(dst);
        _r += n;
        return n;
    }
}
