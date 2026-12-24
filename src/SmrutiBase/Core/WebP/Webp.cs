using System.Buffers.Binary;

namespace SmrutiBase.WebP;

/// <summary>A WebP image that can't be decoded, with the text Go's decoder gives.</summary>
internal sealed class WebpException(string message) : Exception(message)
{
    public static WebpException InvalidFormat() => new("webp: invalid format");
    public static WebpException UnexpectedEof() => new("unexpected EOF");
    public static WebpException Eof() => new("EOF");
}

/// <summary>
/// WebP decoding, a port of golang.org/x/image v0.49.0's webp and riff packages (BSD-3-Clause), which PocketBase makes its
/// thumbs of WebP files with: lossy (VP8, <see cref="Vp8Decoder"/>), lossless (VP8L, <see cref="Vp8lDecoder"/>) and lossy
/// with an alpha channel. An animation is refused, as in Go. <see cref="Decode(byte[])"/> gives the pixels as imaging's scanner
/// reads Go's image: non-premultiplied RGBA.
/// </summary>
internal static class Webp
{
    /// <summary>image.RegisterFormat("webp", "RIFF????WEBPVP8", ...).</summary>
    public static bool IsWebp(ReadOnlySpan<byte> start) =>
        start.Length >= 15 && start[..4].SequenceEqual("RIFF"u8) && start.Slice(8, 7).SequenceEqual("WEBPVP8"u8);

    /// <summary>webp.DecodeConfig: the image's size from its first chunks.</summary>
    public static (int Width, int Height) DecodeConfig(Stream stream)
    {
        var (_, width, height) = Decode(stream, configOnly: true);
        return (width, height);
    }

    /// <summary>webp.Decode, then the pixels as RGBA, rows top to bottom.</summary>
    public static (byte[] Rgba, int Width, int Height) Decode(byte[] bytes)
    {
        var (rgba, width, height) = Decode(new MemoryStream(bytes, writable: false), configOnly: false);
        return (rgba!, width, height);
    }

    private static uint FourCc(ReadOnlySpan<byte> name) => BinaryPrimitives.ReadUInt32LittleEndian(name);

    private static (byte[]? Rgba, int Width, int Height) Decode(Stream stream, bool configOnly)
    {
        var riff = new RiffReader(stream);
        if (riff.FormType != FourCc("WEBP"u8)) throw WebpException.InvalidFormat();

        byte[]? alpha = null;
        bool wantAlpha = false, seenVp8X = false;
        uint widthMinusOne = 0, heightMinusOne = 0;
        Span<byte> buf = stackalloc byte[10];
        while (true)
        {
            if (!riff.Next(out var id, out var length)) throw WebpException.InvalidFormat();
            if (id == FourCc("ALPH"u8))
            {
                if (!wantAlpha) throw WebpException.InvalidFormat();
                wantAlpha = false;
                // the Pre-processing | Filter | Compression byte
                if (riff.Read(buf[..1]) == 0) throw WebpException.InvalidFormat();
                alpha = ReadAlpha(riff, widthMinusOne, heightMinusOne, buf[0] & 3);
                UnfilterAlpha(alpha, (int)widthMinusOne + 1, (buf[0] >> 2) & 3);
            }
            else if (id == FourCc("VP8 "u8))
            {
                if (wantAlpha || (int)length < 0) throw WebpException.InvalidFormat();
                var d = new Vp8Decoder(riff, (int)length);
                d.DecodeFrameHeader();
                if (seenVp8X && (d.Width != (int)widthMinusOne + 1 || d.Height != (int)heightMinusOne + 1)) throw WebpException.InvalidFormat();
                if (configOnly) return (null, d.Width, d.Height);
                d.DecodeFrame();
                return (alpha is null ? d.ToRgba() : d.ToRgba(alpha, (int)widthMinusOne + 1), d.Width, d.Height);
            }
            else if (id == FourCc("VP8L"u8))
            {
                if (alpha is not null) throw WebpException.InvalidFormat();
                if (configOnly)
                {
                    var (width, height) = Vp8lDecoder.DecodeConfig(buf[..riff.Read(buf[..5])].ToArray());
                    return (null, width, height);
                }
                var data = riff.ReadRest();
                if (seenVp8X)
                {
                    if (data.Length < 5) throw WebpException.InvalidFormat();
                    var (w, h) = Vp8lDecoder.DecodeConfig(data);
                    // before the pixels: a small VP8X header may be followed by a huge VP8L chunk
                    if (w != (int)widthMinusOne + 1 || h != (int)heightMinusOne + 1) throw WebpException.InvalidFormat();
                }
                return Vp8lDecoder.Decode(data);
            }
            else if (id == FourCc("VP8X"u8))
            {
                if (seenVp8X) throw WebpException.InvalidFormat();
                seenVp8X = true;
                if (length != 10) throw WebpException.InvalidFormat();
                riff.ReadFull(buf);
                wantAlpha = (buf[0] & (1 << 4)) != 0;
                widthMinusOne = buf[4] | (uint)buf[5] << 8 | (uint)buf[6] << 16;
                heightMinusOne = buf[7] | (uint)buf[8] << 8 | (uint)buf[9] << 16;
                if (((ulong)widthMinusOne + 1) * ((ulong)heightMinusOne + 1) > int.MaxValue) throw WebpException.InvalidFormat();
                if (configOnly) return (null, (int)widthMinusOne + 1, (int)heightMinusOne + 1);
            }
        }
    }

    private static byte[] ReadAlpha(RiffReader riff, uint widthMinusOne, uint heightMinusOne, int compression)
    {
        switch (compression)
        {
            case 0:
                var alpha = new byte[checked(((int)widthMinusOne + 1) * ((int)heightMinusOne + 1))];
                riff.ReadFull(alpha);
                return alpha;
            case 1:
                // the alpha values are the green values of a VP8L image without its 5-byte header
                if (widthMinusOne > 0x3fff || heightMinusOne > 0x3fff) throw WebpException.InvalidFormat();
                var rest = riff.ReadRest();
                var data = new byte[5 + rest.Length];
                data[0] = 0x2f;
                data[1] = (byte)widthMinusOne;
                data[2] = (byte)(widthMinusOne >> 8 | heightMinusOne << 6);
                data[3] = (byte)(heightMinusOne >> 2);
                data[4] = (byte)(heightMinusOne >> 10);
                rest.CopyTo(data, 5);
                var (pix, _, _) = Vp8lDecoder.Decode(data);
                var green = new byte[pix.Length / 4];
                for (var i = 0; i < green.Length; i++) green[i] = pix[4 * i + 1];
                return green;
            default:
                throw WebpException.InvalidFormat();
        }
    }

    private static void UnfilterAlpha(byte[] alpha, int stride, int filter)
    {
        if (alpha.Length == 0 || stride == 0 || filter == 0) return;
        // every filter predicts the first row from the left
        for (var i = 1; i < stride; i++) alpha[i] += alpha[i - 1];
        switch (filter)
        {
            case 1: // horizontal; the first column from above
                for (var i = stride; i < alpha.Length; i += stride)
                {
                    alpha[i] += alpha[i - stride];
                    for (var j = 1; j < stride; j++) alpha[i + j] += alpha[i + j - 1];
                }
                break;
            case 2: // vertical
                for (var i = stride; i < alpha.Length; i++) alpha[i] += alpha[i - stride];
                break;
            case 3: // gradient; the first column from above
                for (var i = stride; i < alpha.Length; i += stride)
                {
                    alpha[i] += alpha[i - stride];
                    for (var j = 1; j < stride; j++)
                    {
                        int c = alpha[i + j - stride - 1], b = alpha[i + j - stride], a = alpha[i + j - 1];
                        alpha[i + j] += (byte)Math.Clamp(a + b - c, 0, 255);
                    }
                }
                break;
        }
    }
}

/// <summary>golang.org/x/image/riff's Reader: the chunks of a RIFF file, one after another.</summary>
internal sealed class RiffReader
{
    private readonly Stream _stream;
    private uint _totalLeft;
    private uint _chunkLeft;
    private bool _padded;

    /// <summary>riff.NewReader: the file's header and form type.</summary>
    public RiffReader(Stream stream)
    {
        _stream = stream;
        Span<byte> buf = stackalloc byte[8];
        if (Fill(buf) < 8 || !buf[..4].SequenceEqual("RIFF"u8)) throw new WebpException("riff: missing RIFF chunk header");
        var length = BinaryPrimitives.ReadUInt32LittleEndian(buf[4..]);
        if (length < 4 || Fill(buf[..4]) < 4) throw new WebpException("riff: short chunk data");
        _totalLeft = length - 4;
        FormType = BinaryPrimitives.ReadUInt32LittleEndian(buf);
    }

    public uint FormType { get; }

    /// <summary>The next chunk, past what is left of the current one; false at the end of the file.</summary>
    public bool Next(out uint id, out uint length)
    {
        Span<byte> buf = stackalloc byte[8];
        if (_chunkLeft != 0)
        {
            var left = _chunkLeft;
            if (Skip() != left) throw new WebpException("riff: short chunk data");
        }
        id = length = 0;
        if (_padded)
        {
            if (_totalLeft == 0) throw new WebpException("riff: list subchunk too long");
            _totalLeft--;
            if (Fill(buf[..1]) == 0) throw new WebpException("riff: missing padding byte");
        }
        if (_totalLeft == 0) return false;
        if (_totalLeft < 8) throw new WebpException("riff: short chunk header");
        _totalLeft -= 8;
        if (Fill(buf) < 8) throw new WebpException("riff: short chunk header");
        id = BinaryPrimitives.ReadUInt32LittleEndian(buf);
        length = _chunkLeft = BinaryPrimitives.ReadUInt32LittleEndian(buf[4..]);
        if (_chunkLeft > _totalLeft) throw new WebpException("riff: list subchunk too long");
        _padded = (_chunkLeft & 1) == 1;
        return true;
    }

    /// <summary>Up to <paramref name="to"/>'s length of the current chunk; less at the chunk's or the file's end.</summary>
    public int Read(Span<byte> to)
    {
        if ((uint)to.Length > _chunkLeft) to = to[..(int)_chunkLeft];
        var n = Fill(to);
        _chunkLeft -= (uint)n;
        _totalLeft -= (uint)n;
        return n;
    }

    /// <summary>io.ReadFull of the current chunk, with its two errors.</summary>
    public void ReadFull(Span<byte> to)
    {
        var n = Read(to);
        if (n < to.Length) throw n == 0 ? WebpException.Eof() : WebpException.UnexpectedEof();
    }

    /// <summary>What is left of the current chunk, or of the file when it ends before the chunk does.</summary>
    public byte[] ReadRest()
    {
        var data = new MemoryStream();
        var buf = new byte[8192];
        for (int n; (n = Read(buf)) > 0;) data.Write(buf, 0, n);
        return data.ToArray();
    }

    private uint Skip()
    {
        uint got = 0;
        Span<byte> buf = stackalloc byte[4096];
        for (int n; (n = Read(buf)) > 0;) got += (uint)n;
        return got;
    }

    private int Fill(Span<byte> to) => _stream.ReadAtLeast(to, to.Length, throwOnEndOfStream: false);
}
