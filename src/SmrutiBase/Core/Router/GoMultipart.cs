using System.Text;
using Microsoft.AspNetCore.WebUtilities;
using SmrutiBase.GoHttp;

namespace SmrutiBase;

/// <summary>
/// Go's mime/multipart Reader: a multipart body read part by part from the network, without keeping it. The server's forms
/// (<see cref="GoRequestForm"/>) and a backup's upload are read with it, and <c>e.request.multipartReader()</c> gives it to a
/// script.
/// </summary>
internal sealed class GoMultipartReader
{
    private const int PeekBufferSize = 4096;
    private const long MaxFormMemory = 10 << 20, MaxHeaderMemory = 10 << 20;
    private const int MaxHeaders = 10_000, MaxParts = 1000;
    private const string TooLarge = "multipart: message too large";
    // what a file may take in memory; a larger one goes to a temporary file
    private const int FileInMemory = 64 << 10;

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
    public Task<GoMultipartPart> NextPartAsync(bool raw, CancellationToken ct) => NextPartAsync(raw, MaxHeaderMemory, MaxHeaders, ct);

    private async Task<GoMultipartPart> NextPartAsync(bool raw, long maxHeaderMemory, long maxHeaders, CancellationToken ct)
    {
        if (_current is not null) await _current.SkipAsync(ct);
        if (_dashBoundary.Length == 2) throw new GoNetError("multipart: boundary is empty");
        var expectNewPart = false;
        while (true)
        {
            byte[] line;
            bool eof;
            try
            {
                (line, eof) = await _reader.TakeLineAsync(ct);
            }
            catch (GoNetError e)
            {
                throw new GoNetError("multipart: NextPart: " + e.GoText, e.InnerException ?? e);
            }
            if (eof && IsFinalBoundary(line)) throw new GoEofError();
            if (eof) throw new GoNetError("multipart: NextPart: EOF");
            if (IsBoundaryLine(line))
            {
                _partsRead++;
                return _current = await GoMultipartPart.ReadAsync(this, raw, maxHeaderMemory, maxHeaders, ct);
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

    /// <summary>
    /// Reader.ReadForm: every part that has a name, the values and the files. The files may take <paramref name="maxMemory"/>
    /// bytes, everything else 10 MB more, and there may be 1,000 parts. With <paramref name="onDispose"/>, a file that is large
    /// goes to a temporary file, which lives until the stream it gets is disposed.
    /// </summary>
    public async Task<GoMultipartForm> ReadFormAsync(long maxMemory, CancellationToken ct, Action<IDisposable>? onDispose = null)
    {
        const int mapEntryOverhead = 200, fileHeaderSize = 100;
        var form = new GoMultipartForm();
        maxMemory = Math.Max(maxMemory, 0);
        var files = Math.Min(maxMemory, long.MaxValue - 1);
        var left = maxMemory > long.MaxValue - MaxFormMemory ? long.MaxValue : maxMemory + MaxFormMemory;
        long headers = MaxHeaders;
        for (var parts = MaxParts; ; parts--)
        {
            GoMultipartPart part;
            try
            {
                part = await NextPartAsync(raw: false, left, headers, ct);
            }
            catch (GoEofError)
            {
                return form;
            }
            if (parts <= 0) throw new GoNetError(TooLarge);
            var name = part.FormName();
            if (name.Length == 0) continue;
            var file = part.FileName();
            left -= Encoding.UTF8.GetByteCount(name) + mapEntryOverhead;
            if (left < 0) throw new GoNetError(TooLarge);
            if (file.Length == 0)
            {
                var value = new MemoryStream();
                var buffer = new byte[PeekBufferSize];
                for (int n; (n = await part.ReadAsync(buffer, ct)) > 0;)
                {
                    if ((left -= n) < 0) throw new GoNetError(TooLarge);
                    value.Write(buffer, 0, n);
                }
                if (!form.Value.TryGetValue(name, out var values)) form.Value[name] = values = [];
                values.Add(GoStr.ToText(GoStr.FromBytes(value.GetBuffer().AsSpan(0, (int)value.Length))));
                continue;
            }
            var header = new HeaderDictionary();
            left -= 400 + mapEntryOverhead + fileHeaderSize; // mimeHeaderSize and the file's own
            foreach (var (k, list) in part.Header.Header!)
            {
                header[k] = list.ToArray();
                left -= k.Length + mapEntryOverhead + list.Sum(v => (long)Encoding.UTF8.GetByteCount(v));
                headers -= list.Count;
            }
            if (left < 0) throw new GoNetError(TooLarge);
            Stream content;
            if (onDispose is null)
            {
                content = new MemoryStream();
                await part.CopyToAsync(content, ct);
            }
            else
            {
                content = new FileBufferingReadStream(part, FileInMemory);
                onDispose(content);
                await content.DrainAsync(ct);
            }
            if (content.Length <= files)
            {
                files -= content.Length;
                left -= content.Length;
            }
            if (!form.File.TryGetValue(name, out var sent)) form.File[name] = sent = [];
            var upload = new FormFile(content, 0, content.Length, name, file) { Headers = header };
            form.Files.Add(upload);
            sent.Add(new GoFileHeader(upload, file, content.Length));
        }
    }
}

/// <summary>mime/multipart's Part: its header and its content, read as a stream until the next boundary.</summary>
internal sealed class GoMultipartPart : Stream
{
    private readonly GoMultipartReader _owner;
    private long _total;
    private bool _ended, _endSeen;
    private GoQuotedPrintable? _decoder;
    private string? _disposition;
    private string _name = "", _fileName = "";

    private GoMultipartPart(GoMultipartReader owner) => _owner = owner;

    /// <summary>The part's header (textproto.MIMEHeader), as a file header holds one.</summary>
    public GoFileHeader Header { get; } = new(null, "", 0) { Header = new(StringComparer.Ordinal) };

    internal static async Task<GoMultipartPart> ReadAsync(GoMultipartReader owner, bool raw, long maxHeaderMemory, long maxHeaders, CancellationToken ct)
    {
        var part = new GoMultipartPart(owner);
        GoHeader header;
        try
        {
            header = await GoHeader.ReadMimeHeaderAsync(owner.Reader, ct, maxHeaderMemory, maxHeaders);
        }
        catch (GoNetError e) when (e.GoText == "message too large")
        {
            throw new GoNetError("multipart: message too large");
        }
        foreach (var (k, list) in header.Entries) part.Header.Header![GoStr.ToText(k)] = list.ConvertAll(GoStr.ToText);
        if (!raw && GoQuotedPrintable.Is(header.Get("Content-Transfer-Encoding")))
        {
            part.Header.Header!.Remove("Content-Transfer-Encoding");
            part._decoder = new GoQuotedPrintable(part.ReadRawAsync, part.AtEndAsync);
        }
        return part;
    }

    /// <summary>Part.FormName: the name of a "form-data" disposition, or "".</summary>
    public string FormName() => Disposition() == "form-data" ? _name : "";

    /// <summary>Part.FileName: the disposition's file name without its folders.</summary>
    public string FileName()
    {
        Disposition();
        return _fileName.Length > 0 ? GoFilepath.Base(_fileName) : "";
    }

    private string Disposition()
    {
        if (_disposition is not null) return _disposition;
        var value = Header.Header!.TryGetValue("Content-Disposition", out var list) && list.Count > 0 ? list[0] : "";
        GoMediaType.Param name = new("name"), fileName = new("filename", allowExt: true);
        if (!GoMediaType.Parse(value, out var type, out var parameters, out _) || GoMediaType.ParseParams(parameters, name, fileName) is not null)
            return _disposition = "";
        (_name, _fileName) = (name.Value, fileName.Value);
        return _disposition = type;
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
                var held = n;
                n = await reader.ReadAsync(buffer[..Math.Min(n, buffer.Length)], ct);
                _total += n;
                _endSeen = end && n == held;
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

    /// <summary>
    /// Part.Read with what Go returns beside the count: the last bytes come with io.EOF when the boundary after them has
    /// been read already, and a decoder's error with the bytes before it.
    /// </summary>
    public async Task<(int Count, bool Eof)> GoReadAsync(Memory<byte> buffer, CancellationToken ct)
    {
        _endSeen = false;
        var n = await ReadAsync(buffer, ct);
        if (_decoder is null) return (n, _endSeen || (n == 0 && buffer.Length > 0));
        return (n, n < buffer.Length && await ReadAsync(buffer[n..], ct) == 0);
    }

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
