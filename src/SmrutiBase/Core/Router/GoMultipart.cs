using System.Text;
using SmrutiBase.GoHttp;

namespace SmrutiBase;

/// <summary>
/// Go's mime/multipart Reader, which <c>e.request.multipartReader()</c> gives a script: a multipart body read part by
/// part from the network, without keeping it (the server's own forms go through <see cref="GoRequestForm"/>).
/// </summary>
internal sealed class GoMultipartReader
{
    private const int PeekBufferSize = 4096;
    private const long MaxFormMemory = 10 << 20;

    private readonly GoBufReader _reader;
    private readonly byte[] _dashBoundary, _dashBoundaryDash;
    private byte[] _nl = "\r\n"u8.ToArray();
    private byte[] _nlDashBoundary;
    private GoMultipartPart? _current;
    private int _partsRead;

    public GoMultipartReader(Stream body, string boundary)
    {
        _reader = new GoBufReader(body, e => e is GoNetError go ? go : new GoNetError(GoStr.FromText(e.Message), e), PeekBufferSize);
        _dashBoundary = GoStr.Bytes("--" + boundary);
        _dashBoundaryDash = GoStr.Bytes("--" + boundary + "--");
        _nlDashBoundary = GoStr.Bytes("\r\n--" + boundary);
    }

    internal GoBufReader Reader => _reader;

    /// <summary>
    /// Reader.NextPart and NextRawPart: the next part, or io.EOF after the last one. What is left of the part before is
    /// skipped. <paramref name="raw"/>: a quoted-printable part is given as it was sent.
    /// </summary>
    public async Task<GoMultipartPart> NextPartAsync(bool raw, CancellationToken ct)
    {
        if (_current is not null) await _current.SkipAsync(ct);
        if (_dashBoundary.Length == 2) throw new GoNetError("multipart: boundary is empty");
        var expectNewPart = false;
        while (true)
        {
            var (line, eof) = await _reader.TakeLineAsync(ct);
            if (eof && IsFinalBoundary(line)) throw new GoEofError();
            if (eof) throw new GoNetError("multipart: NextPart: EOF");
            if (IsBoundaryLine(line))
            {
                _partsRead++;
                return _current = await GoMultipartPart.ReadAsync(this, raw, ct);
            }
            if (IsFinalBoundary(line)) throw new GoEofError();
            if (expectNewPart) throw new GoNetError("multipart: expecting a new Part; got line " + GoStr.Quote(GoStr.FromBytes(line)));
            if (_partsRead == 0) continue; // the preamble
            if (line.AsSpan().SequenceEqual(_nl))
            {
                expectNewPart = true;
                continue;
            }
            throw new GoNetError("multipart: unexpected line in Next(): " + GoStr.Quote(GoStr.FromBytes(line)));
        }
    }

    private bool IsFinalBoundary(ReadOnlySpan<byte> line)
    {
        if (!line.StartsWith(_dashBoundaryDash)) return false;
        var rest = SkipSpace(line[_dashBoundaryDash.Length..]);
        return rest.Length == 0 || rest.SequenceEqual(_nl);
    }

    private bool IsBoundaryLine(ReadOnlySpan<byte> line)
    {
        if (!line.StartsWith(_dashBoundary)) return false;
        var rest = SkipSpace(line[_dashBoundary.Length..]);
        // a body that ends its lines with "\n" alone
        if (_partsRead == 0 && rest.Length == 1 && rest[0] == '\n')
        {
            _nl = _nl[1..];
            _nlDashBoundary = _nlDashBoundary[1..];
        }
        return rest.SequenceEqual(_nl);
    }

    private static ReadOnlySpan<byte> SkipSpace(ReadOnlySpan<byte> b) => b.TrimStart(" \t"u8);

    /// <summary>
    /// scanUntilBoundary: how many of the buffered bytes belong to the part (0: more must be read first), and whether the
    /// part ends after them.
    /// </summary>
    internal (int Count, bool End) Scan(long total, bool streamEnded)
    {
        var buf = _reader.Held;
        if (total == 0)
        {
            // at the start of a part's body, the boundary needs no line break before it
            if (buf.StartsWith(_dashBoundary))
            {
                switch (AfterPrefix(buf, _dashBoundary, streamEnded))
                {
                    case -1: return (_dashBoundary.Length, false);
                    case 0: return (0, false);
                    default: return (0, true);
                }
            }
            if (_dashBoundary.AsSpan().StartsWith(buf)) return (0, false);
        }
        var i = buf.IndexOf(_nlDashBoundary);
        if (i >= 0)
        {
            switch (AfterPrefix(buf[i..], _nlDashBoundary, streamEnded))
            {
                case -1: return (i + _nlDashBoundary.Length, false);
                case 0: return (i, false);
                default: return (i, true);
            }
        }
        if (_nlDashBoundary.AsSpan().StartsWith(buf)) return (0, false);
        // everything up to the last line break can't be part of the boundary
        i = buf.LastIndexOf(_nlDashBoundary[0]);
        if (i >= 0 && _nlDashBoundary.AsSpan().StartsWith(buf[i..])) return (i, false);
        return (buf.Length, false);
    }

    // matchAfterPrefix: 1 a boundary, -1 not one, 0 more must be read to tell
    private static int AfterPrefix(ReadOnlySpan<byte> buf, ReadOnlySpan<byte> prefix, bool streamEnded)
    {
        if (buf.Length == prefix.Length) return streamEnded ? 1 : 0;
        var c = buf[prefix.Length];
        if (c is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n') return 1;
        if (c == '-')
        {
            if (buf.Length == prefix.Length + 1) return streamEnded ? -1 : 0;
            if (buf[prefix.Length + 1] == '-') return 1;
        }
        return -1;
    }

    /// <summary>Reader.ReadForm: every part, the values and the files under their names; the values may take 10 MB more than <paramref name="maxMemory"/>.</summary>
    public async Task<GoMultipartForm> ReadFormAsync(long maxMemory, CancellationToken ct)
    {
        var form = new GoMultipartForm();
        var left = maxMemory > long.MaxValue - MaxFormMemory ? long.MaxValue : maxMemory + MaxFormMemory;
        while (true)
        {
            GoMultipartPart part;
            try
            {
                part = await NextPartAsync(raw: false, ct);
            }
            catch (GoEofError)
            {
                return form;
            }
            var name = part.FormName();
            if (name.Length == 0) continue;
            var content = new MemoryStream();
            var buffer = new byte[PeekBufferSize];
            var file = part.FileName();
            for (int n; (n = await part.ReadAsync(buffer, ct)) > 0;)
            {
                content.Write(buffer, 0, n);
                if (file.Length == 0 && (left -= n) < 0) throw new GoNetError("multipart: message too large");
            }
            var key = GoStr.ToText(name);
            if (file.Length == 0)
            {
                if (!form.Value.TryGetValue(key, out var values)) form.Value[key] = values = [];
                values.Add(GoStr.ToText(GoStr.FromBytes(content.GetBuffer().AsSpan(0, (int)content.Length))));
                continue;
            }
            if (!form.File.TryGetValue(key, out var files)) form.File[key] = files = [];
            var shown = GoStr.ToText(file);
            var headers = new HeaderDictionary();
            foreach (var (k, list) in part.Header.Header!) headers[k] = list.ToArray();
            files.Add(new GoFileHeader(new FormFile(content, 0, content.Length, key, shown) { Headers = headers }, shown, content.Length));
        }
    }
}

/// <summary>mime/multipart's Part: its header and its content, read as a stream until the next boundary.</summary>
internal sealed class GoMultipartPart : Stream
{
    private readonly GoMultipartReader _owner;
    private long _total;
    private bool _ended;
    private GoQuotedPrintable? _decoder;
    private string? _disposition;
    private Dictionary<string, string>? _parameters;

    private GoMultipartPart(GoMultipartReader owner) => _owner = owner;

    /// <summary>The part's header (textproto.MIMEHeader), as a file header holds one.</summary>
    public GoFileHeader Header { get; } = new(null, "", 0) { Header = new(StringComparer.Ordinal) };

    internal static async Task<GoMultipartPart> ReadAsync(GoMultipartReader owner, bool raw, CancellationToken ct)
    {
        var part = new GoMultipartPart(owner);
        var header = await GoHeader.ReadMimeHeaderAsync(owner.Reader, ct);
        foreach (var (k, list) in header.Entries) part.Header.Header![GoStr.ToText(k)] = list.ConvertAll(GoStr.ToText);
        if (!raw && GoQuotedPrintable.Is(header.Get("Content-Transfer-Encoding")))
        {
            part.Header.Header!.Remove("Content-Transfer-Encoding");
            part._decoder = new GoQuotedPrintable(part.ReadRawAsync, part.AtEndAsync);
        }
        return part;
    }

    /// <summary>Part.FormName: the name of a "form-data" disposition, or "".</summary>
    public string FormName() => Disposition() == "form-data" ? _parameters!.GetValueOrDefault("name", "") : "";

    /// <summary>Part.FileName: the disposition's file name without its folders.</summary>
    public string FileName()
    {
        Disposition();
        return _parameters!.GetValueOrDefault("filename", "") is { Length: > 0 } name ? GoFilepath.Base(name) : "";
    }

    private string Disposition()
    {
        if (_disposition is not null) return _disposition;
        var value = Header.Header!.TryGetValue("Content-Disposition", out var list) && list.Count > 0 ? list[0] : "";
        if (GoMediaType.TryParse(value, out var type, out var parameters, out _)) (_disposition, _parameters) = (type, parameters);
        else (_disposition, _parameters) = ("", []);
        return _disposition;
    }

    private async ValueTask<int> ReadRawAsync(Memory<byte> buffer, CancellationToken ct)
    {
        if (_ended || buffer.Length == 0) return 0;
        var reader = _owner.Reader;
        while (true)
        {
            var (n, end) = _owner.Scan(_total, reader.SawEof);
            if (n > 0)
            {
                n = await reader.ReadAsync(buffer[..Math.Min(n, buffer.Length)], ct);
                _total += n;
                return n;
            }
            if (end)
            {
                _ended = true;
                return 0;
            }
            // the body stopped inside the part
            if (reader.SawEof) throw GoNetError.UnexpectedEof();
            await reader.PeekAsync(reader.Buffered + 1, ct);
        }
    }

    // whether the part's content has been read, without reading on
    private async ValueTask<bool> AtEndAsync(CancellationToken ct)
    {
        while (!_ended)
        {
            var (n, end) = _owner.Scan(_total, _owner.Reader.SawEof);
            if (n > 0 || (!end && _owner.Reader.SawEof)) return false;
            if (end) return true;
            await _owner.Reader.PeekAsync(_owner.Reader.Buffered + 1, ct);
        }
        return true;
    }

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
        _decoder is { } d ? d.ReadAsync(buffer, cancellationToken) : ReadRawAsync(buffer, cancellationToken);

    /// <summary>Part.Close: reads the rest of the part, decoded: after an error of the decoder the rest stays, as in Go.</summary>
    public async Task SkipAsync(CancellationToken ct)
    {
        var buffer = new byte[4096];
        try
        {
            while (await ReadAsync(buffer.AsMemory(), ct) > 0)
            {
            }
        }
        catch (GoNetError)
        {
            // io.Copy's error is dropped, as in Go: the next part finds the end of the body
        }
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    // Scripts read on the request's thread, as goja's Go calls block their goroutine.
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
