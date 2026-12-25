using System.Text;
using SmrutiBase.GoHttp;

namespace SmrutiBase.Jsvm.Binds;

// The readers a script gets from a file's reader.open() (B9 phase 2 step 4, $filesystem), ported from Go 1.27: a
// bytes.Reader in PocketBase's bytesReadSeekCloser, an *os.File, and the sectionReadCloser mime/multipart gives for an
// uploaded file. Each is a .NET Stream too, so anything that takes an io.Reader (toString, a mail attachment, an
// upload) reads it; the Go methods keep Go's errors (io.EOF at the end, errors.New texts) where the Stream calls return
// 0 at the end.

/// <summary>
/// bytes.Reader (Go 1.27) as PocketBase's bytesReadSeekCloser: a byte slice with a read position that may move past
/// the end, and the position of the last ReadRune for UnreadRune.
/// </summary>
internal sealed class GoBytesReader(byte[] s) : Stream
{
    byte[] _s = s;
    long _i;
    long _prevRune = -1;

    public long GoLen() => _i >= _s.Length ? 0 : _s.Length - _i;

    public long GoSize() => _s.Length;

    public int GoRead(Span<byte> b)
    {
        if (_i >= _s.Length) throw new GoEofError();
        _prevRune = -1;
        var n = (int)Math.Min(b.Length, _s.Length - _i);
        _s.AsSpan((int)_i, n).CopyTo(b);
        _i += n;
        return n;
    }

    /// <summary>ReadAt: io.EOF with the count when fewer bytes than asked were left (goja then throws the error).</summary>
    public int GoReadAt(Span<byte> b, long off)
    {
        if (off < 0) throw new GoNetError("bytes.Reader.ReadAt: negative offset");
        if (off >= _s.Length) throw new GoEofError();
        var n = (int)Math.Min(b.Length, _s.Length - off);
        _s.AsSpan((int)off, n).CopyTo(b);
        if (n < b.Length) throw new GoEofError();
        return n;
    }

    public byte GoReadByte()
    {
        _prevRune = -1;
        if (_i >= _s.Length) throw new GoEofError();
        return _s[_i++];
    }

    public void GoUnreadByte()
    {
        if (_i <= 0) throw new GoNetError("bytes.Reader.UnreadByte: at beginning of slice");
        _prevRune = -1;
        _i--;
    }

    /// <summary>ReadRune: the rune and its size; an invalid UTF-8 sequence gives U+FFFD and 1, as utf8.DecodeRune.</summary>
    public (int Rune, int Size) GoReadRune()
    {
        if (_i >= _s.Length)
        {
            _prevRune = -1;
            throw new GoEofError();
        }
        _prevRune = _i;
        var c = _s[_i];
        if (c < 0x80)
        {
            _i++;
            return (c, 1);
        }
        var (rune, size) = DecodeRune(_s.AsSpan((int)_i));
        _i += size;
        return (rune, size);
    }

    // utf8.DecodeRune: one U+FFFD per bad byte
    static (int Rune, int Size) DecodeRune(ReadOnlySpan<byte> p) =>
        System.Text.Rune.DecodeFromUtf8(p, out var r, out var consumed) == System.Buffers.OperationStatus.Done ? (r.Value, consumed) : (0xFFFD, 1);

    public void GoUnreadRune()
    {
        if (_i <= 0) throw new GoNetError("bytes.Reader.UnreadRune: at beginning of slice");
        if (_prevRune < 0) throw new GoNetError("bytes.Reader.UnreadRune: previous operation was not ReadRune");
        _i = _prevRune;
        _prevRune = -1;
    }

    public long GoSeek(long offset, long whence)
    {
        _prevRune = -1;
        var abs = whence switch
        {
            0 => offset,
            1 => _i + offset,
            2 => _s.Length + offset,
            _ => throw new GoNetError("bytes.Reader.Seek: invalid whence"),
        };
        if (abs < 0) throw new GoNetError("bytes.Reader.Seek: negative position");
        _i = abs;
        return abs;
    }

    /// <summary>WriteTo: the rest of the bytes written to <paramref name="write"/> (which returns the count written).</summary>
    public long GoWriteTo(Func<ReadOnlyMemory<byte>, int> write)
    {
        _prevRune = -1;
        if (_i >= _s.Length) return 0;
        var b = _s.AsMemory((int)_i);
        var m = write(b);
        _i += m;
        if (m != b.Length) throw new GoNetError("short write");
        return m;
    }

    public void GoReset(byte[] b)
    {
        _s = b;
        _i = 0;
        _prevRune = -1;
    }

    // ---- Stream ----------------------------------------------------------------------------------------------------

    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;
    public override long Length => _s.Length;
    public override long Position { get => _i; set => GoSeek(value, 0); }
    public override void Flush() { }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer) => _i >= _s.Length ? 0 : GoRead(buffer);

    public override long Seek(long offset, SeekOrigin origin) => GoSeek(offset, (long)origin);

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

/// <summary>The *bytes.Reader embedded in a bytesReadSeekCloser (its <c>reader</c> field): the same reader without Close.</summary>
internal sealed class GoBytesReaderView(GoBytesReader reader) : Stream
{
    public GoBytesReader Reader { get; } = reader;

    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;
    public override long Length => Reader.Length;
    public override long Position { get => Reader.Position; set => Reader.Position = value; }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => Reader.Read(buffer, offset, count);
    public override int Read(Span<byte> buffer) => Reader.Read(buffer);
    public override long Seek(long offset, SeekOrigin origin) => Reader.Seek(offset, origin);
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

/// <summary>
/// mime/multipart's sectionReadCloser for an uploaded file (Go keeps an upload of up to 32 MB in memory): an
/// io.SectionReader over the content, with no Closer. Reads go to the request's buffered form file.
/// </summary>
internal sealed class GoSectionReader(Stream content, long size) : Stream
{
    long _off;
    readonly long _limit = size;

    public long GoSize() => _limit;

    public int GoRead(Span<byte> p)
    {
        if (_off >= _limit) throw new GoEofError();
        var max = _limit - _off;
        if (p.Length > max) p = p[..(int)max];
        var n = ReadContent(p, _off);
        _off += n;
        return n;
    }

    public int GoReadAt(Span<byte> p, long off)
    {
        if (off < 0 || off >= _limit) throw new GoEofError();
        var max = _limit - off;
        if (p.Length > max)
        {
            ReadContent(p[..(int)max], off);
            throw new GoEofError();
        }
        return ReadContent(p, off);
    }

    public long GoSeek(long offset, long whence)
    {
        offset = whence switch
        {
            0 => offset,
            1 => offset + _off,
            2 => offset + _limit,
            _ => throw new GoNetError("Seek: invalid whence"),
        };
        if (offset < 0) throw new GoNetError("Seek: invalid offset");
        _off = offset;
        return offset;
    }

    // bytes.Reader.ReadAt within the content
    int ReadContent(Span<byte> p, long off)
    {
        content.Position = off;
        var n = 0;
        while (n < p.Length)
        {
            var m = content.Read(p[n..]);
            if (m == 0) break;
            n += m;
        }
        return n;
    }

    // ---- Stream ----------------------------------------------------------------------------------------------------

    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;
    public override long Length => _limit;
    public override long Position { get => _off; set => GoSeek(value, 0); }
    public override void Flush() { }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer) => _off >= _limit ? 0 : GoRead(buffer);

    public override long Seek(long offset, SeekOrigin origin) => GoSeek(offset, (long)origin);

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing) content.Dispose();
        base.Dispose(disposing);
    }
}

/// <summary>The *io.SectionReader embedded in a sectionReadCloser (its <c>sectionReader</c> field).</summary>
internal sealed class GoSectionReaderView(GoSectionReader reader) : Stream
{
    public GoSectionReader Reader { get; } = reader;

    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;
    public override long Length => Reader.Length;
    public override long Position { get => Reader.Position; set => Reader.Position = value; }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => Reader.Read(buffer, offset, count);
    public override int Read(Span<byte> buffer) => Reader.Read(buffer);
    public override long Seek(long offset, SeekOrigin origin) => Reader.Seek(offset, origin);
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

/// <summary>An error value in a Go slice of errors (deletePrefix's result): goja shows it with its Error method.</summary>
internal sealed class GoErrorValue(GoNetError error)
{
    public GoNetError Error { get; } = error;

    public string Text => GoStr.ToText(Error.GoText);
}

/// <summary>textproto.MIMEHeader of a multipart.FileHeader: a Go map type with methods, shown as only its methods.</summary>
internal sealed class GoMimeHeaderView(GoFileHeader header) : IGoJsonMarshaler
{
    public GoFileHeader Header { get; } = header;

    string? IGoJsonMarshaler.MarshalGoJson() => Header.Header is null ? "{}" : GoJsonWriter.TryMarshal(Header.Header);
}

/// <summary>blob.Attributes as a script sees it: a copy whose fields it may change (the stored file stays as it is).</summary>
internal sealed class GoAttributesView
{
    public string CacheControl = "", ContentDisposition = "", ContentEncoding = "", ContentLanguage = "", ContentType = "";
    public Dictionary<string, string>? Metadata;
    public GoTime CreateTime, ModTime;
    public long Size;
    public byte[]? Md5;
    public string ETag = "";
}

/// <summary>blob.ListObject as a script sees it.</summary>
internal sealed class GoListObjectView
{
    public string Key = "";
    public GoTime ModTime;
    public long Size;
    public byte[]? Md5;
    public bool IsDir;
}
