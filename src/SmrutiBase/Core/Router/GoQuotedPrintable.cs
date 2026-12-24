using System.Globalization;
using Microsoft.AspNetCore.WebUtilities;
using SmrutiBase.GoHttp;

namespace SmrutiBase;

/// <summary>
/// Go's mime/quotedprintable Reader. mime/multipart puts it in front of every part sent with "Content-Transfer-Encoding:
/// quoted-printable", so PocketBase stores a form's value or file decoded: the forms (<see cref="GoRequestForm"/>), a backup's
/// upload and a script's multipartReader do the same. It keeps Go's leniency (an "=" without two hexadecimal digits is an "=")
/// and its limit: a line of more than 4,096 bytes is an error, so a part never has to be kept in memory.
/// </summary>
/// <param name="source">Reads what was sent.</param>
/// <param name="atEnd">Whether nothing follows, asked without reading on; without it, a byte is read to find out.</param>
internal sealed class GoQuotedPrintable(Func<Memory<byte>, CancellationToken, ValueTask<int>> source, Func<CancellationToken, ValueTask<bool>>? atEnd = null) : Stream
{
    private const string Header = "Content-Transfer-Encoding";

    // bufio.Reader's buffer, which holds one line at most
    private readonly byte[] _buffer = new byte[4096];
    private int _start, _end;
    private bool _sourceEnded;

    private byte[] _line = [];
    private int _at;

    // what follows the line: null for another line, or the end (io.EOF) or an error for the reads after it
    private bool _ended;
    private Exception? _error;

    /// <summary>Whether a part with this header is sent as quoted-printable (strings.EqualFold).</summary>
    public static bool Is(string encoding) => encoding.Equals("quoted-printable", StringComparison.OrdinalIgnoreCase);

    /// <summary>Makes a part of ASP.NET Core's reader give its decoded content, and takes the header away as Go does.</summary>
    public static bool Decode(MultipartSection section)
    {
        if (section.Headers is not { } headers || !headers.TryGetValue(Header, out var value) || value.Count == 0 || !Is(value[0] ?? "")) return false;
        headers.Remove(Header);
        section.Body = new GoQuotedPrintable(section.Body.ReadAsync);
        section.BaseStreamOffset = null; // a file is no longer a piece of the request's body
        return true;
    }

    // bufio.Reader.ReadSlice('\n'): the next line with its end, or what is left with io.EOF, or a full buffer with an error
    private async ValueTask ReadLineAsync(CancellationToken ct)
    {
        var seen = _start;
        while (true)
        {
            var i = _buffer.AsSpan(seen, _end - seen).IndexOf((byte)'\n');
            if (i >= 0)
            {
                Take(seen + i + 1);
                return;
            }
            if (_sourceEnded)
            {
                _ended = true;
                Take(_end);
                return;
            }
            if (_end - _start == _buffer.Length)
            {
                // a last line that fills the buffer is a whole one: Go's part gives its end with its last bytes
                _sourceEnded = atEnd is not null ? await atEnd(ct) : await source(new byte[1], ct) == 0;
                if (_sourceEnded) continue;
                _error = new GoNetError("bufio: buffer full");
                Take(_end);
                return;
            }
            if (_start > 0)
            {
                _buffer.AsSpan(_start, _end - _start).CopyTo(_buffer);
                (_start, _end) = (0, _end - _start);
            }
            seen = _end;
            var n = await source(_buffer.AsMemory(_end), ct);
            if (n == 0) _sourceEnded = true;
            _end += n;
        }
    }

    private void Take(int end)
    {
        var whole = _buffer.AsSpan(_start, end - _start);
        _start = end;
        var text = whole.TrimEnd("\n\r \t"u8);
        if (text.EndsWith("="u8))
        {
            // a soft line break
            var after = whole[text.Length..].TrimStart(" \t"u8);
            text = text[..^1];
            if (!after.StartsWith("\n"u8) && !after.StartsWith("\r\n"u8) && !(after.Length == 0 && text.Length > 0 && _ended))
            {
                _error = new GoNetError("quotedprintable: invalid bytes after =: " + GoStr.Quote(GoStr.FromBytes(after)));
                _ended = false;
            }
            _line = text.ToArray();
        }
        else if (whole.EndsWith("\n"u8)) _line = [.. text, .. whole.EndsWith("\r\n"u8) ? "\r\n"u8 : "\n"u8];
        else _line = text.ToArray();
        _at = 0;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var n = 0;
        while (n < buffer.Length)
        {
            if (_at == _line.Length)
            {
                if (_error is not null) return n > 0 ? n : throw _error;
                if (_ended) return n;
                await ReadLineAsync(cancellationToken);
                continue;
            }
            var b = _line[_at];
            if (b == '=')
            {
                var rest = _line.AsSpan(_at + 1);
                var (high, low) = (rest.Length > 0 ? Hex(rest[0]) : -1, rest.Length > 1 ? Hex(rest[1]) : -1);
                if (high >= 0 && low >= 0)
                {
                    b = (byte)(high << 4 | low);
                    _at += 2;
                }
                else if (rest.Length == 0 || rest[0] is (byte)'\r' or (byte)'\n')
                {
                    // the "=" is what the line ends with, and no line break follows it
                    if (n > 0) return n;
                    throw rest.Length < 2 ? GoNetError.UnexpectedEof() : new GoNetError("quotedprintable: invalid hex byte 0x" + rest[0].ToString("x2", CultureInfo.InvariantCulture));
                }
            }
            else if (b is < (byte)' ' and not ((byte)'\t' or (byte)'\r' or (byte)'\n') or 0x7f)
            {
                if (n > 0) return n;
                throw new GoNetError("quotedprintable: invalid unescaped byte 0x" + b.ToString("x2", CultureInfo.InvariantCulture) + " in body");
            }
            buffer.Span[n++] = b;
            _at++;
        }
        return n;
    }

    private static int Hex(byte b) => b switch
    {
        >= (byte)'0' and <= (byte)'9' => b - '0',
        >= (byte)'A' and <= (byte)'F' => b - 'A' + 10,
        >= (byte)'a' and <= (byte)'f' => b - 'a' + 10,
        _ => -1,
    };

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
