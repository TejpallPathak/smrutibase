using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace SmrutiBase;

/// <summary>
/// Thumbnails as PocketBase makes them (filesystem.CreateThumb with github.com/disintegration/imaging v1.6.2, MIT):
/// the EXIF orientation of JPEGs applied, then Resize / Fit / Fill with the Linear filter, encoded as the original's
/// format (JPEG quality 95, GIF with the Plan 9 palette and Floyd-Steinberg dithering, PNG for everything else).
/// Decoding and the JPEG encoder are the pure-managed StbImageSharp/StbImageWriteSharp, so no native library ships;
/// the geometry, resampling, orientation and the GIF and PNG encoders are ports of the Go code (PNG with .NET's zlib).
/// WebP goes through a port of Go's decoder (<see cref="WebP.Webp"/>); its thumbs are PNG, as PocketBase's are.
/// </summary>
internal static class Thumbs
{
    /// <summary>A thumb that can't be made, with the text PocketBase's createThumb gives.</summary>
    internal sealed class ThumbException(string message) : Exception(message);

    /// <summary>
    /// The largest source PocketBase decodes: PB_THUMBS_MAX_SOURCE_PIXELS (read as spf13/cast reads it), 100 &lt;&lt; 20
    /// when unset or not positive.
    /// </summary>
    internal static long MaxSourcePixels()
    {
        var v = GoCast.ToInt64(Environment.GetEnvironmentVariable("PB_THUMBS_MAX_SOURCE_PIXELS") ?? "");
        return v <= 0 ? 100L << 20 : v;
    }

    /// <summary>
    /// PocketBase's createThumb after the size is parsed: the image's headers, the pixel limit, the decode, the resize,
    /// then the encode in the original's format (JPEG, GIF, BMP; TIFF and everything else as PNG). Returns the encoded
    /// thumb and its content type.
    /// </summary>
    /// <summary>
    /// image.DecodeConfig and the size check after it: the header read from <paramref name="header"/> (a seekable
    /// stream), then the pixel count against PB_THUMBS_MAX_SOURCE_PIXELS. Errors are PocketBase's texts.
    /// </summary>
    public static void CheckConfig(Stream header)
    {
        var (width, height) = ReadSize(header);
        var maxPixels = MaxSourcePixels();
        if ((long)width * height > maxPixels)
            throw new ThumbException($"the original image is too large ({width}x{height}) and exceeds the total max allowed {maxPixels} pixels (you can set the env 'PB_THUMBS_MAX_SOURCE_PIXELS=max' to change the limit)");
    }

    private static (int Width, int Height) ReadSize(Stream header)
    {
        Span<byte> start = stackalloc byte[15];
        var n = header.ReadAtLeast(start, start.Length, throwOnEndOfStream: false);
        header.Position = 0;
        if (WebP.Webp.IsWebp(start[..n]))
        {
            try
            {
                return WebP.Webp.DecodeConfig(header);
            }
            catch (WebP.WebpException e)
            {
                throw new ThumbException("image headers decoding failed: " + e.Message);
            }
        }
        if (BmpDecoder.IsBmp(start[..n]))
        {
            // the longest header and 256 colors
            var head = new byte[14 + 124 + 1024];
            var read = header.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
            try
            {
                var bmp = BmpDecoder.ReadConfig(head.AsSpan(0, read));
                return (bmp.Width, bmp.Height);
            }
            catch (BmpException e)
            {
                throw new ThumbException("image headers decoding failed: " + e.Message);
            }
        }
        if (PngDecoder.IsPng(start[..n]))
        {
            // the size is in the first bytes; only a file with a palette may have much before its colors
            for (var size = 4096; ; size *= 4)
            {
                var head = new byte[size];
                header.Position = 0;
                var read = header.ReadAtLeast(head, size, throwOnEndOfStream: false);
                try
                {
                    return PngDecoder.ReadConfig(head[..read]);
                }
                catch (PngException e)
                {
                    if (read < size || e.Message != PngDecoder.UnexpectedEof) throw new ThumbException("image headers decoding failed: " + e.Message);
                }
            }
        }
        var info = StbImageSharp.ImageInfo.FromStream(header);
        if (info is null) throw new ThumbException("image headers decoding failed: image: unknown format");
        return (info.Value.Width, info.Value.Height);
    }

    public static (byte[] Encoded, string ContentType) Render(byte[] bytes, int width, int height, string mode, string originalMime)
    {
        using (var ms = new MemoryStream(bytes, writable: false)) CheckConfig(ms);
        Image img;
        try
        {
            if (WebP.Webp.IsWebp(bytes))
            {
                var (rgba, w, h) = WebP.Webp.Decode(bytes);
                img = new Image(w, h, rgba);
            }
            else if (BmpDecoder.IsBmp(bytes))
            {
                var (rgba, w, h) = BmpDecoder.Decode(bytes);
                img = new Image(w, h, rgba);
            }
            else if (PngDecoder.IsPng(bytes))
            {
                var (rgba, w, h) = PngDecoder.Decode(bytes);
                img = new Image(w, h, rgba);
            }
            else
            {
                var decoded = StbImageSharp.ImageResult.FromMemory(bytes, StbImageSharp.ColorComponents.RedGreenBlueAlpha);
                img = FixOrientation(new Image(decoded.Width, decoded.Height, decoded.Data), ReadOrientation(bytes));
            }
        }
        catch (Exception e) when (e is WebP.WebpException or BmpException or PngException or InvalidOperationException or ArgumentException or IndexOutOfRangeException)
        {
            throw new ThumbException(e.Message);
        }

        var thumb = width == 0 || height == 0 ? Resize(img, width, height)
            : mode switch
            {
                "f" => Fit(img, width, height),
                "t" => Fill(img, width, height, Anchor.Top),
                "b" => Fill(img, width, height, Anchor.Bottom),
                _ => Fill(img, width, height, Anchor.Center),
            };

        var encoded = new MemoryStream();
        var type = originalMime;
        switch (originalMime)
        {
            case "image/jpeg":
                if (thumb.W == 0 || thumb.H == 0) throw new ThumbException("jpeg: image is too large to encode");
                new StbImageWriteSharp.ImageWriter().WriteJpg(thumb.Pix, thumb.W, thumb.H, StbImageWriteSharp.ColorComponents.RedGreenBlueAlpha, encoded, 95);
                break;
            case "image/gif":
                Gif.Encode(thumb, encoded);
                break;
            case "image/bmp":
                Bmp.Encode(thumb, encoded);
                break;
            default:
                // TIFF too: StbImageSharp can't decode TIFF, so a TIFF original fails above (PocketBase makes a TIFF thumb).
                type = "image/png";
                Png.Encode(thumb, encoded);
                break;
        }
        return (encoded.ToArray(), type);
    }

    /// <summary>Non-premultiplied 8-bit RGBA, rows top to bottom (Go's image.NRGBA with Min at 0,0).</summary>
    internal sealed class Image(int w, int h, byte[] pix)
    {
        public readonly int W = w, H = h;
        public readonly byte[] Pix = pix;

        public static Image New(int w, int h) => new(w, h, new byte[checked(w * h * 4)]);

        public bool Opaque()
        {
            for (var i = 3; i < Pix.Length; i += 4) if (Pix[i] != 0xff) return false;
            return true;
        }
    }

    internal enum Anchor { Center, Top, Bottom }

    // ---------------------------------------------------------------- EXIF orientation (imaging's io.go)

    /// <summary>The EXIF orientation tag of a JPEG's APP1 segment (1-8), or 0 when there is none or the data is malformed.</summary>
    internal static int ReadOrientation(byte[] b)
    {
        const ushort markerSOI = 0xffd8, markerAPP1 = 0xffe1, orientationTag = 0x0112;
        var p = 0;
        var little = false;
        bool Has(int n) => p + n <= b.Length;
        bool Skip(int n) => (p += n) <= b.Length;
        ushort U16Be() { var v = BinaryPrimitives.ReadUInt16BigEndian(b.AsSpan(p)); p += 2; return v; }
        ushort U16() { var v = little ? BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(p)) : BinaryPrimitives.ReadUInt16BigEndian(b.AsSpan(p)); p += 2; return v; }
        uint U32() { var v = little ? BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(p)) : BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(p)); p += 4; return v; }

        if (!Has(2) || U16Be() != markerSOI) return 0;
        while (true)
        {
            if (!Has(4)) return 0;
            var marker = U16Be();
            var size = U16Be();
            if (marker >> 8 != 0xff) return 0;
            if (marker == markerAPP1) break;
            if (size < 2 || !Skip(size - 2)) return 0;
        }
        if (!Has(4) || BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(p)) != 0x45786966) return 0; // "Exif"
        p += 4;
        if (!Skip(2) || !Has(2)) return 0;
        var order = U16Be();
        if (order == 0x4d4d) little = false;
        else if (order == 0x4949) little = true;
        else return 0;
        if (!Skip(2) || !Has(4)) return 0;
        var offset = U32();
        if (offset < 8 || offset - 8 > int.MaxValue || !Skip((int)(offset - 8)) || !Has(2)) return 0;
        var numTags = U16();
        for (var i = 0; i < numTags; i++)
        {
            if (!Has(2)) return 0;
            if (U16() != orientationTag)
            {
                if (!Skip(10)) return 0;
                continue;
            }
            if (!Skip(6) || !Has(2)) return 0;
            var val = U16();
            return val is < 1 or > 8 ? 0 : val;
        }
        return 0;
    }

    internal static Image FixOrientation(Image img, int orientation) => orientation switch
    {
        2 => Map(img, img.W, img.H, (x, y) => (img.W - 1 - x, y)),                 // FlipH
        3 => Map(img, img.W, img.H, (x, y) => (img.W - 1 - x, img.H - 1 - y)),     // Rotate180
        4 => Map(img, img.W, img.H, (x, y) => (x, img.H - 1 - y)),                 // FlipV
        5 => Map(img, img.H, img.W, (x, y) => (y, x)),                             // Transpose
        6 => Map(img, img.H, img.W, (x, y) => (y, img.H - 1 - x)),                 // Rotate270 (90 clockwise)
        7 => Map(img, img.H, img.W, (x, y) => (img.W - 1 - y, img.H - 1 - x)),     // Transverse
        8 => Map(img, img.H, img.W, (x, y) => (img.W - 1 - y, x)),                 // Rotate90 (90 counter-clockwise)
        _ => img,
    };

    /// <summary>A new image of dstW x dstH whose pixel (x, y) is the source pixel at <paramref name="from"/>(x, y).</summary>
    private static Image Map(Image src, int dstW, int dstH, Func<int, int, (int X, int Y)> from)
    {
        var dst = Image.New(dstW, dstH);
        for (var y = 0; y < dstH; y++)
        for (var x = 0; x < dstW; x++)
        {
            var (sx, sy) = from(x, y);
            Buffer.BlockCopy(src.Pix, (sy * src.W + sx) * 4, dst.Pix, (y * dstW + x) * 4, 4);
        }
        return dst;
    }

    // ---------------------------------------------------------------- imaging's resize.go and tools.go

    private static Image Clone(Image img) => new(img.W, img.H, (byte[])img.Pix.Clone());

    /// <summary>
    /// Whether PocketBase's program for this CPU joins a multiplication and the addition after it into one step, which
    /// rounds once instead of twice: Go's compiler does on ARM64 (FMADDD in its ARM64.rules) and doesn't on x64, so a
    /// few pixels of a thumb differ by a shade between the two.
    /// </summary>
    private static readonly bool FusedByGo = RuntimeInformation.ProcessArchitecture == Architecture.Arm64;

    /// <summary>x * y + z, rounded as Go's compiler rounds it.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double MulAdd(double x, double y, double z, bool fused) => fused ? Math.FusedMultiplyAdd(x, y, z) : x * y + z;

    internal static Image Resize(Image img, int dstW, int dstH, bool? fused = null)
    {
        if (dstW < 0 || dstH < 0 || (dstW == 0 && dstH == 0) || img.W <= 0 || img.H <= 0) return Image.New(0, 0);
        if (dstW == 0) dstW = (int)Math.Max(1.0, Math.Floor((double)dstH * img.W / img.H + 0.5));
        if (dstH == 0) dstH = (int)Math.Max(1.0, Math.Floor((double)dstW * img.H / img.W + 0.5));
        var f = fused ?? FusedByGo;
        if (img.W != dstW && img.H != dstH) return ResizeVertical(ResizeHorizontal(img, dstW, f), dstH, f);
        if (img.W != dstW) return ResizeHorizontal(img, dstW, f);
        if (img.H != dstH) return ResizeVertical(img, dstH, f);
        return Clone(img);
    }

    internal static Image Fit(Image img, int maxW, int maxH)
    {
        if (maxW <= 0 || maxH <= 0 || img.W <= 0 || img.H <= 0) return Image.New(0, 0);
        if (img.W <= maxW && img.H <= maxH) return Clone(img);
        var srcAspect = (double)img.W / img.H;
        var maxAspect = (double)maxW / maxH;
        int newW, newH;
        if (srcAspect > maxAspect)
        {
            newW = maxW;
            newH = (int)(newW / srcAspect);
        }
        else
        {
            newH = maxH;
            newW = (int)(newH * srcAspect);
        }
        return Resize(img, newW, newH);
    }

    internal static Image Fill(Image img, int dstW, int dstH, Anchor anchor, bool? fused = null)
    {
        if (dstW <= 0 || dstH <= 0 || img.W <= 0 || img.H <= 0) return Image.New(0, 0);
        if (img.W == dstW && img.H == dstH) return Clone(img);
        var srcAspect = (double)img.W / img.H;
        var dstAspect = (double)dstW / dstH;
        if (img.W >= 100 && img.H >= 100)
        {
            // Crop to the target aspect ratio, then scale.
            Image tmp;
            if (srcAspect < dstAspect)
                tmp = CropAnchor(img, img.W, (int)(Math.Max(1, (double)img.W * dstH / dstW) + 0.5), anchor);
            else
                tmp = CropAnchor(img, (int)(Math.Max(1, (double)img.H * dstW / dstH) + 0.5), img.H, anchor);
            return Resize(tmp, dstW, dstH, fused);
        }
        // Small sources: scale to cover, then crop.
        var scaled = srcAspect < dstAspect ? Resize(img, dstW, 0, fused) : Resize(img, 0, dstH, fused);
        return CropAnchor(scaled, dstW, dstH, anchor);
    }

    private static Image CropAnchor(Image img, int w, int h, Anchor anchor)
    {
        var x = (img.W - w) / 2;
        var y = anchor switch { Anchor.Top => 0, Anchor.Bottom => img.H - h, _ => (img.H - h) / 2 };
        // The rectangle intersected with the image bounds.
        int x0 = Math.Max(x, 0), y0 = Math.Max(y, 0), x1 = Math.Min(x + w, img.W), y1 = Math.Min(y + h, img.H);
        if (x1 <= x0 || y1 <= y0) return Image.New(0, 0);
        var dst = Image.New(x1 - x0, y1 - y0);
        for (var row = y0; row < y1; row++)
            Buffer.BlockCopy(img.Pix, (row * img.W + x0) * 4, dst.Pix, (row - y0) * dst.W * 4, dst.W * 4);
        return dst;
    }

    private readonly record struct Weight(int Index, double Value);

    /// <summary>imaging's precomputeWeights with the Linear filter (support 1, kernel 1-|x|).</summary>
    private static Weight[][] PrecomputeWeights(int dstSize, int srcSize, bool fused)
    {
        var du = (double)srcSize / dstSize;
        var scale = du < 1.0 ? 1.0 : du;
        var ru = Math.Ceiling(scale * 1.0);
        var result = new Weight[dstSize][];
        var tmp = new List<Weight>();
        for (var v = 0; v < dstSize; v++)
        {
            var fu = MulAdd(v + 0.5, du, -0.5, fused);
            var begin = Math.Max((int)Math.Ceiling(fu - ru), 0);
            var end = Math.Min((int)Math.Floor(fu + ru), srcSize - 1);
            double sum = 0;
            tmp.Clear();
            for (var u = begin; u <= end; u++)
            {
                var x = Math.Abs((u - fu) / scale);
                var w = x < 1.0 ? 1.0 - x : 0;
                if (w != 0)
                {
                    sum += w;
                    tmp.Add(new Weight(u, w));
                }
            }
            if (sum != 0)
                for (var i = 0; i < tmp.Count; i++) tmp[i] = tmp[i] with { Value = tmp[i].Value / sum };
            result[v] = [.. tmp];
        }
        return result;
    }

    private static Image ResizeHorizontal(Image src, int width, bool fused)
    {
        var dst = Image.New(width, src.H);
        var weights = PrecomputeWeights(width, src.W, fused);
        Parallel.For(0, src.H, y => Resample(src.Pix, y * src.W * 4, 4, weights, dst.Pix, y * width * 4, 4, fused));
        return dst;
    }

    private static Image ResizeVertical(Image src, int height, bool fused)
    {
        var dst = Image.New(src.W, height);
        var weights = PrecomputeWeights(height, src.H, fused);
        Parallel.For(0, src.W, x => Resample(src.Pix, x * 4, src.W * 4, weights, dst.Pix, x * 4, src.W * 4, fused));
        return dst;
    }

    /// <summary>One row or column: alpha-weighted sums, divided by the alpha sum (imaging's resizeHorizontal/Vertical).</summary>
    private static void Resample(byte[] src, int srcOffset, int srcStep, Weight[][] weights, byte[] dst, int dstOffset, int dstStep, bool fused)
    {
        for (var i = 0; i < weights.Length; i++)
        {
            double r = 0, g = 0, b = 0, a = 0;
            foreach (var w in weights[i])
            {
                var s = srcOffset + w.Index * srcStep;
                var aw = src[s + 3] * w.Value;
                r = MulAdd(src[s], aw, r, fused);
                g = MulAdd(src[s + 1], aw, g, fused);
                b = MulAdd(src[s + 2], aw, b, fused);
                a = MulAdd(src[s + 3], w.Value, a, fused);
            }
            if (a == 0) continue;
            var aInv = 1 / a;
            var d = dstOffset + i * dstStep;
            dst[d] = Clamp(MulAdd(r, aInv, 0.5, fused));
            dst[d + 1] = Clamp(MulAdd(g, aInv, 0.5, fused));
            dst[d + 2] = Clamp(MulAdd(b, aInv, 0.5, fused));
            dst[d + 3] = Clamp(a + 0.5);
        }
    }

    /// <summary>imaging's clamp: round half up (the 0.5 is added by the caller), then clamp to a byte.</summary>
    private static byte Clamp(double x)
    {
        var v = (long)x;
        return v > 255 ? (byte)255 : v > 0 ? (byte)v : (byte)0;
    }

    // ---------------------------------------------------------------- Go's image/gif encoder

    /// <summary>
    /// Go's gif.Encode for a non-paletted image: the Plan 9 palette, draw.FloydSteinberg, then GIF89a with one frame and a
    /// global color table, LZW-compressed (compress/lzw, LSB order) in 255-byte sub-blocks.
    /// </summary>
    internal static class Gif
    {
        private static readonly byte[] Plan9 = BuildPlan9();

        /// <summary>image/color/palette's gen.go.</summary>
        private static byte[] BuildPlan9()
        {
            var p = new byte[256 * 3];
            for (int r = 0, i = 0; r != 4; r++)
            for (var v = 0; v != 4; v++, i += 16)
            for (int g = 0, j = v - r; g != 4; g++)
            for (var b = 0; b != 4; b++, j++)
            {
                var den = Math.Max(r, Math.Max(g, b));
                int cr, cg, cb;
                if (den == 0) cr = cg = cb = 0x11 * v;
                else
                {
                    var num = 17 * (4 * den + v);
                    cr = r * num / den;
                    cg = g * num / den;
                    cb = b * num / den;
                }
                var k = (i + (j & 0x0f)) * 3;
                p[k] = (byte)cr;
                p[k + 1] = (byte)cg;
                p[k + 2] = (byte)cb;
            }
            return p;
        }

        public static void Encode(Image img, Stream output)
        {
            if (img.W >= 1 << 16 || img.H >= 1 << 16) throw new InvalidDataException("gif: image is too large to encode");
            var indexes = Dither(img);

            var header = new byte[13];
            "GIF89a"u8.CopyTo(header);
            BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(6), (ushort)img.W);
            BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(8), (ushort)img.H);
            header[10] = 0x80 | 7; // a global color table of 2^(7+1) entries
            output.Write(header);
            output.Write(Plan9);

            // No graphic control extension: the palette has no transparent entry and there is no delay.
            Span<byte> descriptor = stackalloc byte[11];
            descriptor[0] = 0x2C;
            BinaryPrimitives.WriteUInt16LittleEndian(descriptor[5..], (ushort)img.W);
            BinaryPrimitives.WriteUInt16LittleEndian(descriptor[7..], (ushort)img.H);
            descriptor[9] = 0x00; // the global color table, not interlaced
            descriptor[10] = 8;   // LZW minimum code size
            output.Write(descriptor);

            var blocks = new BlockWriter(output);
            var lzw = new LzwWriter(blocks, 8);
            lzw.Write(indexes);
            lzw.Close();
            blocks.Close();
            output.WriteByte(0x3B);
        }

        /// <summary>draw.FloydSteinberg onto the Plan 9 palette (Go's drawPaletted, in 16-bit premultiplied color).</summary>
        private static byte[] Dither(Image img)
        {
            var palette = new int[256 * 4];
            for (var i = 0; i < 256; i++)
            {
                palette[i * 4] = Plan9[i * 3] * 0x101;
                palette[i * 4 + 1] = Plan9[i * 3 + 1] * 0x101;
                palette[i * 4 + 2] = Plan9[i * 3 + 2] * 0x101;
                palette[i * 4 + 3] = 0xffff;
            }
            var pix = new byte[img.W * img.H];
            var curr = new int[(img.W + 2) * 4];
            var next = new int[(img.W + 2) * 4];
            for (var y = 0; y < img.H; y++)
            {
                for (var x = 0; x < img.W; x++)
                {
                    // color.NRGBA.RGBA(): 16-bit, premultiplied.
                    var s = (y * img.W + x) * 4;
                    uint a8 = img.Pix[s + 3];
                    uint sr = img.Pix[s], sg = img.Pix[s + 1], sb = img.Pix[s + 2];
                    sr = (sr | sr << 8) * a8 / 0xff;
                    sg = (sg | sg << 8) * a8 / 0xff;
                    sb = (sb | sb << 8) * a8 / 0xff;
                    var sa = a8 | a8 << 8;

                    var q = (x + 1) * 4;
                    var er = Clamp16((int)sr + curr[q] / 16);
                    var eg = Clamp16((int)sg + curr[q + 1] / 16);
                    var eb = Clamp16((int)sb + curr[q + 2] / 16);
                    var ea = Clamp16((int)sa + curr[q + 3] / 16);

                    int best = 0;
                    var bestSum = uint.MaxValue;
                    for (var i = 0; i < 256; i++)
                    {
                        var p = i * 4;
                        var sum = SqDiff(er, palette[p]) + SqDiff(eg, palette[p + 1]) + SqDiff(eb, palette[p + 2]) + SqDiff(ea, palette[p + 3]);
                        if (sum < bestSum)
                        {
                            best = i;
                            bestSum = sum;
                            if (sum == 0) break;
                        }
                    }
                    pix[y * img.W + x] = (byte)best;

                    er -= palette[best * 4];
                    eg -= palette[best * 4 + 1];
                    eb -= palette[best * 4 + 2];
                    ea -= palette[best * 4 + 3];

                    var n = x * 4;
                    next[n] += er * 3; next[n + 1] += eg * 3; next[n + 2] += eb * 3; next[n + 3] += ea * 3;
                    next[n + 4] += er * 5; next[n + 5] += eg * 5; next[n + 6] += eb * 5; next[n + 7] += ea * 5;
                    next[n + 8] += er; next[n + 9] += eg; next[n + 10] += eb; next[n + 11] += ea;
                    curr[n + 8] += er * 7; curr[n + 9] += eg * 7; curr[n + 10] += eb * 7; curr[n + 11] += ea * 7;
                }
                (curr, next) = (next, curr);
                Array.Clear(next);
            }
            return pix;

            static int Clamp16(int i) => i < 0 ? 0 : i > 0xffff ? 0xffff : i;
            static uint SqDiff(int x, int y)
            {
                var d = (uint)(x - y);
                return d * d >> 2;
            }
        }

        /// <summary>Go's gif blockWriter: data sub-blocks of up to 255 bytes, then the 0 terminator.</summary>
        private sealed class BlockWriter(Stream output)
        {
            private readonly byte[] _buf = new byte[257];

            public void WriteByte(byte c)
            {
                _buf[0]++;
                _buf[_buf[0]] = c;
                if (_buf[0] < 255) return;
                output.Write(_buf, 0, 256);
                _buf[0] = 0;
            }

            public void Close()
            {
                if (_buf[0] == 0)
                {
                    output.WriteByte(0);
                    return;
                }
                var n = _buf[0];
                _buf[n + 1] = 0;
                output.Write(_buf, 0, n + 2);
            }
        }

        /// <summary>Go's compress/lzw Writer in LSB order (the GIF flavour), with its hash table and code-width rules.</summary>
        private sealed class LzwWriter(BlockWriter output, int litWidth)
        {
            private const uint MaxCode = (1 << 12) - 1;
            private const uint InvalidCode = uint.MaxValue;
            private const int TableSize = 4 * (1 << 12);
            private const uint TableMask = TableSize - 1;

            private readonly uint[] _table = new uint[TableSize];
            private int _width = litWidth + 1;
            private int _nBits;
            private uint _bits;
            private uint _hi = (1u << litWidth) + 1;
            private uint _overflow = 1u << (litWidth + 1);
            private uint _savedCode = InvalidCode;

            private void Emit(uint c)
            {
                _bits |= c << _nBits;
                _nBits += _width;
                while (_nBits >= 8)
                {
                    output.WriteByte((byte)_bits);
                    _bits >>= 8;
                    _nBits -= 8;
                }
            }

            /// <summary>False when the codes ran out and the table was reset (after sending a clear code).</summary>
            private bool IncHi()
            {
                _hi++;
                if (_hi == _overflow)
                {
                    _width++;
                    _overflow <<= 1;
                }
                if (_hi != MaxCode) return true;
                var clear = 1u << litWidth;
                Emit(clear);
                _width = litWidth + 1;
                _hi = clear + 1;
                _overflow = clear << 1;
                Array.Clear(_table);
                return false;
            }

            public void Write(ReadOnlySpan<byte> p)
            {
                if (p.Length == 0) return;
                var code = _savedCode;
                if (code == InvalidCode)
                {
                    Emit(1u << litWidth); // a clear code first
                    code = p[0];
                    p = p[1..];
                }
                foreach (var x in p)
                {
                    var literal = (uint)x;
                    var key = code << 8 | literal;
                    var hash = (key >> 12 ^ key) & TableMask;
                    var found = false;
                    for (uint h = hash, t = _table[hash]; t != 0;)
                    {
                        if (key == t >> 12)
                        {
                            code = t & MaxCode;
                            found = true;
                            break;
                        }
                        h = (h + 1) & TableMask;
                        t = _table[h];
                    }
                    if (found) continue;
                    Emit(code);
                    code = literal;
                    if (!IncHi()) continue;
                    while (true)
                    {
                        if (_table[hash] == 0)
                        {
                            _table[hash] = key << 12 | _hi;
                            break;
                        }
                        hash = (hash + 1) & TableMask;
                    }
                }
                _savedCode = code;
            }

            public void Close()
            {
                if (_savedCode != InvalidCode)
                {
                    Emit(_savedCode);
                    IncHi();
                }
                else Emit(1u << litWidth);
                Emit((1u << litWidth) + 1); // end of information
                if (_nBits > 0) output.WriteByte((byte)_bits);
            }
        }
    }

    // ---------------------------------------------------------------- PNG (Go's image/png writer)

    /// <summary>
    /// Go's png.Encode for an NRGBA image: RGB when every pixel is opaque, RGBA otherwise, 8 bits, no interlace; each row
    /// gets the filter with the smallest sum of absolute values (tried in Go's order, with its early exits), then the
    /// rows are compressed at zlib's default level. The deflate output is .NET's, not Go's compress/flate, so the bytes
    /// differ slightly while the size stays close.
    /// </summary>
    /// <summary>golang.org/x/image/bmp's Encode (v0.48.0) of an NRGBA image: 24-bit when every pixel is opaque, else 32-bit.</summary>
    internal static class Bmp
    {
        public static void Encode(Image img, Stream output)
        {
            int dx = img.W, dy = img.H;
            var opaque = true;
            for (var i = 3; i < img.Pix.Length && opaque; i += 4) opaque = img.Pix[i] == 0xff;
            var step = opaque ? (3 * dx + 3) & ~3 : 4 * dx;
            var header = new byte[54];
            header[0] = (byte)'B';
            header[1] = (byte)'M';
            var imageSize = (uint)(dy * step);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(2), 14 + 40 + imageSize);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(10), 14 + 40);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(14), 40);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(18), (uint)dx);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(22), (uint)dy);
            BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(26), 1);
            BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(28), (ushort)(opaque ? 24 : 32));
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(34), imageSize);
            output.Write(header);
            if (dx == 0 || dy == 0) return;
            var buf = new byte[step];
            var stride = dx * 4;
            for (var y = dy - 1; y >= 0; y--)
            {
                var off = 0;
                for (int i = y * stride, max = y * stride + dx * 4; i < max; i += 4)
                {
                    buf[off + 2] = img.Pix[i];
                    buf[off + 1] = img.Pix[i + 1];
                    buf[off] = img.Pix[i + 2];
                    if (opaque) off += 3;
                    else
                    {
                        buf[off + 3] = img.Pix[i + 3];
                        off += 4;
                    }
                }
                output.Write(buf);
            }
        }
    }

    internal static class Png
    {
        private const int FtNone = 0, FtSub = 1, FtUp = 2, FtAverage = 3, FtPaeth = 4;
        private static readonly uint[] CrcTable = BuildCrcTable();

        public static void Encode(Image img, Stream output)
        {
            var opaque = img.Opaque();
            var bpp = opaque ? 3 : 4;
            output.Write([0x89, (byte)'P', (byte)'N', (byte)'G', 0x0d, 0x0a, 0x1a, 0x0a]);

            Span<byte> ihdr = stackalloc byte[13];
            BinaryPrimitives.WriteUInt32BigEndian(ihdr, (uint)img.W);
            BinaryPrimitives.WriteUInt32BigEndian(ihdr[4..], (uint)img.H);
            ihdr[8] = 8;                     // bit depth
            ihdr[9] = (byte)(opaque ? 2 : 6); // truecolor, or truecolor with alpha
            WriteChunk(output, "IHDR", ihdr);

            using (var idat = new ChunkStream(output, "IDAT"))
            {
                using (var z = new System.IO.Compression.ZLibStream(idat, System.IO.Compression.CompressionLevel.Optimal, leaveOpen: true))
                    WriteRows(img, bpp, z);
            }
            WriteChunk(output, "IEND", []);
        }

        /// <summary>png's writeImage: each row as its filter byte and the filtered bytes; the previous row starts as zeros.</summary>
        private static void WriteRows(Image img, int bpp, Stream z)
        {
            var n = img.W * bpp;
            var cr = new byte[5][];
            for (var i = 0; i < cr.Length; i++) cr[i] = new byte[n + 1];
            var pr = new byte[n + 1];
            for (int y = 0, src = 0; y < img.H; y++)
            {
                var row = cr[0].AsSpan(1);
                if (bpp == 4)
                {
                    img.Pix.AsSpan(src, n).CopyTo(row);
                    src += n;
                }
                else
                    for (var x = 0; x < n; x += 3, src += 4)
                    {
                        row[x] = img.Pix[src];
                        row[x + 1] = img.Pix[src + 1];
                        row[x + 2] = img.Pix[src + 2];
                    }
                var f = Filter(cr, pr, bpp);
                cr[f][0] = (byte)f;
                z.Write(cr[f]);
                (pr, cr[0]) = (cr[0], pr); // this row becomes the previous one
            }
        }

        /// <summary>png's filter: Up, Paeth, None, Sub, Average, keeping the smallest sum of absolute differences.</summary>
        private static int Filter(byte[][] cr, byte[] prow, int bpp)
        {
            var c = cr[0].AsSpan(1);
            var p = prow.AsSpan(1);
            int n = c.Length, sum;

            var up = cr[FtUp].AsSpan(1);
            sum = 0;
            for (var i = 0; i < n; i++)
            {
                up[i] = (byte)(c[i] - p[i]);
                sum += Abs8(up[i]);
            }
            var best = sum;
            var filter = FtUp;

            var paeth = cr[FtPaeth].AsSpan(1);
            sum = 0;
            for (var i = 0; i < bpp; i++)
            {
                paeth[i] = (byte)(c[i] - p[i]);
                sum += Abs8(paeth[i]);
            }
            for (var i = bpp; i < n; i++)
            {
                paeth[i] = (byte)(c[i] - Paeth(c[i - bpp], p[i], p[i - bpp]));
                sum += Abs8(paeth[i]);
                if (sum >= best) break;
            }
            if (sum < best) { best = sum; filter = FtPaeth; }

            sum = 0;
            for (var i = 0; i < n; i++)
            {
                sum += Abs8(c[i]);
                if (sum >= best) break;
            }
            if (sum < best) { best = sum; filter = FtNone; }

            var sub = cr[FtSub].AsSpan(1);
            sum = 0;
            for (var i = 0; i < bpp; i++)
            {
                sub[i] = c[i];
                sum += Abs8(sub[i]);
            }
            for (var i = bpp; i < n; i++)
            {
                sub[i] = (byte)(c[i] - c[i - bpp]);
                sum += Abs8(sub[i]);
                if (sum >= best) break;
            }
            if (sum < best) { best = sum; filter = FtSub; }

            var avg = cr[FtAverage].AsSpan(1);
            sum = 0;
            for (var i = 0; i < bpp; i++)
            {
                avg[i] = (byte)(c[i] - p[i] / 2);
                sum += Abs8(avg[i]);
            }
            for (var i = bpp; i < n; i++)
            {
                avg[i] = (byte)(c[i] - (c[i - bpp] + p[i]) / 2);
                sum += Abs8(avg[i]);
                if (sum >= best) break;
            }
            if (sum < best) filter = FtAverage;
            return filter;
        }

        private static int Abs8(byte d) => d < 128 ? d : 256 - d;

        private static byte Paeth(byte a, byte b, byte c)
        {
            int pa = b - c, pb = a - c;
            var pc = Math.Abs(pa + pb);
            pa = Math.Abs(pa);
            pb = Math.Abs(pb);
            return pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
        }

        private static void WriteChunk(Stream output, string type, ReadOnlySpan<byte> data)
        {
            Span<byte> head = stackalloc byte[8];
            BinaryPrimitives.WriteUInt32BigEndian(head, (uint)data.Length);
            for (var i = 0; i < 4; i++) head[4 + i] = (byte)type[i];
            output.Write(head);
            output.Write(data);
            var crc = Crc(Crc(0xffffffffu, head[4..]), data) ^ 0xffffffffu;
            Span<byte> tail = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(tail, crc);
            output.Write(tail);
        }

        /// <summary>A chunk's checksum, over its type and its data.</summary>
        internal static uint Checksum(ReadOnlySpan<byte> chunk) => Crc(0xffffffffu, chunk) ^ 0xffffffffu;

        private static uint Crc(uint crc, ReadOnlySpan<byte> data)
        {
            foreach (var b in data) crc = CrcTable[(crc ^ b) & 0xff] ^ (crc >> 8);
            return crc;
        }

        private static uint[] BuildCrcTable()
        {
            var table = new uint[256];
            for (uint n = 0; n < 256; n++)
            {
                var c = n;
                for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xedb88320u ^ (c >> 1) : c >> 1;
                table[n] = c;
            }
            return table;
        }

        /// <summary>Collects the zlib stream into IDAT chunks of up to 32 KB, as Go's bufio.Writer in front of writeChunk does.</summary>
        private sealed class ChunkStream(Stream output, string type) : Stream
        {
            private readonly byte[] _buffer = new byte[1 << 15];
            private int _length;

            public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

            public override void Write(ReadOnlySpan<byte> data)
            {
                while (data.Length > 0)
                {
                    var take = Math.Min(data.Length, _buffer.Length - _length);
                    data[..take].CopyTo(_buffer.AsSpan(_length));
                    _length += take;
                    data = data[take..];
                    if (_length == _buffer.Length) Flush();
                }
            }

            public override void Flush()
            {
                if (_length == 0) return;
                WriteChunk(output, type, _buffer.AsSpan(0, _length));
                _length = 0;
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing) Flush();
                base.Dispose(disposing);
            }

            public override bool CanRead => false;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
        }
    }
}
