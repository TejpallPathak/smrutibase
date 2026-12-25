// Ported from golang.org/x/image/bmp v0.49.0 (BSD-3-Clause, Copyright 2009 The Go Authors): the BMP reader PocketBase's
// thumbnails use. It refuses what Go refuses (compressed and 16-bit files, unusual headers), with Go's error texts.
using System.Buffers.Binary;

namespace SmrutiBase;

/// <summary>A BMP file that can't be read; the message is Go's.</summary>
internal sealed class BmpException(string message) : Exception(message);

internal static class BmpDecoder
{
    private const string Unsupported = "bmp: unsupported BMP image", UnexpectedEof = "unexpected EOF";
    private const int FileHeader = 14, InfoHeader = 40, V4Header = 108, V5Header = 124;

    internal readonly record struct Config(int Width, int Height, int Bits, bool TopDown, bool Alpha, int Colors, int PixelOffset);

    /// <summary>The format's magic in Go's image registry: "BM????\0\0\0\0".</summary>
    public static bool IsBmp(ReadOnlySpan<byte> start) =>
        start.Length >= 10 && start[0] == 'B' && start[1] == 'M' && start[6..10].IndexOfAnyExcept((byte)0) < 0;

    /// <summary>decodeConfig: the header of a file whose first bytes (all of them, or the header and its colors) are <paramref name="b"/>.</summary>
    public static Config ReadConfig(ReadOnlySpan<byte> b)
    {
        if (b.Length < FileHeader + 4) throw new BmpException(UnexpectedEof);
        var offset = U32(b, 10);
        var info = U32(b, 14);
        if (info is not (InfoHeader or V4Header or V5Header)) throw new BmpException(Unsupported);
        if (b.Length < FileHeader + (int)info) throw new BmpException(UnexpectedEof);
        long width = (int)U32(b, 18), height = (int)U32(b, 22);
        var topDown = height < 0;
        if (topDown) height = -height;
        if (width < 0 || (width == 0) != (height == 0) || (UInt128)(ulong)width * (ulong)height * 4 > long.MaxValue) throw new BmpException(Unsupported);
        int planes = BinaryPrimitives.ReadUInt16LittleEndian(b[26..]), bits = BinaryPrimitives.ReadUInt16LittleEndian(b[28..]);
        var compression = U32(b, 30);
        // bit fields with the default masks are the same as no compression
        if (compression == 3 && info > InfoHeader && U32(b, 54) == 0xff0000 && U32(b, 58) == 0xff00 && U32(b, 62) == 0xff && U32(b, 66) == 0xff000000) compression = 0;
        if (planes != 1 || compression != 0 || bits is not (1 or 2 or 4 or 8 or 24 or 32)) throw new BmpException(Unsupported);
        var colors = U32(b, 46);
        if (bits <= 8 && colors == 0) colors = 1u << bits;
        if (colors > (bits <= 8 ? 1u << bits : 256)) throw new BmpException(Unsupported);
        var pixels = FileHeader + info + colors * 4;
        if (offset != pixels) throw new BmpException(Unsupported);
        if (b.Length < pixels) throw new BmpException(b.Length == FileHeader + info ? "EOF" : UnexpectedEof);
        // an old header's fourth byte is padding, not transparency
        return new((int)width, (int)Math.Min(height, int.MaxValue), bits, topDown, bits == 32 && info > InfoHeader, (int)colors, (int)pixels);
    }

    /// <summary>The image as non-premultiplied RGBA, rows top to bottom.</summary>
    public static (byte[] Rgba, int Width, int Height) Decode(ReadOnlySpan<byte> file)
    {
        var c = ReadConfig(file);
        var rgba = new byte[checked(c.Width * c.Height * 4)];
        if (rgba.Length == 0) return (rgba, c.Width, c.Height);
        var perByte = 8 / Math.Min(c.Bits, 8);
        var row = c.Bits switch
        {
            24 => (3 * c.Width + 3) & ~3,
            32 => 4 * c.Width,
            _ => ((c.Width + perByte - 1) / perByte + 3) & ~3,
        };
        var palette = file[(c.PixelOffset - 4 * c.Colors)..c.PixelOffset];
        var data = file[c.PixelOffset..];
        for (var i = 0; i < c.Height; i++)
        {
            if (data.Length < row) throw new BmpException(data.IsEmpty ? "EOF" : UnexpectedEof);
            var from = data[..row];
            data = data[row..];
            var to = rgba.AsSpan((c.TopDown ? i : c.Height - 1 - i) * c.Width * 4, c.Width * 4);
            for (var x = 0; x < c.Width; x++)
            {
                ReadOnlySpan<byte> bgr;
                byte alpha = 0xff;
                if (c.Bits >= 24)
                {
                    bgr = from[(x * (c.Bits / 8))..];
                    if (c.Alpha) alpha = bgr[3];
                }
                else
                {
                    var index = from[x / perByte] >> (8 - c.Bits * (x % perByte + 1)) & ((1 << c.Bits) - 1);
                    if (index >= c.Colors) throw new BmpException("bmp: invalid palette index");
                    bgr = palette[(4 * index)..];
                }
                var p = to[(4 * x)..];
                (p[0], p[1], p[2], p[3]) = (bgr[2], bgr[1], bgr[0], alpha);
            }
        }
        return (rgba, c.Width, c.Height);
    }

    private static uint U32(ReadOnlySpan<byte> b, int i) => BinaryPrimitives.ReadUInt32LittleEndian(b[i..]);
}
