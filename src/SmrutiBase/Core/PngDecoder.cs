// Ported from Go 1.27.5's image/png, compress/zlib and compress/flate (BSD-3-Clause, Copyright 2009 The Go Authors): the PNG
// reader PocketBase's thumbnails use. It refuses what Go refuses (a file that is cut off, a wrong checksum, chunks out of
// order, pixels too few or too many), with Go's error texts.
using System.Buffers.Binary;

namespace SmrutiBase;

/// <summary>A PNG file that can't be read; the message is Go's.</summary>
internal sealed class PngException(string message) : Exception(message);

internal sealed class PngDecoder
{
    public const string UnexpectedEof = "unexpected EOF";
    private const int Gray = 0, Rgb = 2, Paletted = 3, GrayAlpha = 4, Rgba = 6;
    private enum Stage { Start, Ihdr, Plte, Trns, Idat, Iend }

    private static readonly (int XFactor, int YFactor, int X, int Y)[] Interlacing =
        [(8, 8, 0, 0), (8, 8, 4, 0), (4, 8, 0, 4), (4, 4, 2, 0), (2, 4, 0, 2), (2, 2, 1, 0), (1, 2, 0, 1)];

    private static readonly byte[] Magic = [0x89, (byte)'P', (byte)'N', (byte)'G', 13, 10, 26, 10];

    private readonly byte[] _file;
    private readonly byte[] _palette = new byte[256 * 4]; // RGBA; an index past the file's own colors is opaque black
    private int _at = Magic.Length, _crcFrom, _width, _height, _depth, _color;
    private long _idatLeft;
    private Stage _stage;
    private bool _interlaced;
    private byte[]? _transparent, _pixels;

    private PngDecoder(byte[] file) => _file = file;

    public static bool IsPng(ReadOnlySpan<byte> start) => start.StartsWith(Magic);

    /// <summary>DecodeConfig: the size; a file with a palette is read up to its colors.</summary>
    public static (int Width, int Height) ReadConfig(byte[] file)
    {
        var d = new PngDecoder(file);
        do d.Chunk(configOnly: true);
        while (d._stage < (d._color == Paletted ? Stage.Trns : Stage.Ihdr));
        return (d._width, d._height);
    }

    /// <summary>The picture as non-premultiplied RGBA, rows top to bottom (16 bits a color are cut to their upper 8).</summary>
    public static (byte[] Rgba, int Width, int Height) Decode(byte[] file)
    {
        var d = new PngDecoder(file);
        while (d._stage != Stage.Iend) d.Chunk(configOnly: false);
        return (d._pixels!, d._width, d._height);
    }

    private static PngException Bad(string message) => new("png: invalid format: " + message);
    private static PngException Unsupported(string message) => new("png: unsupported feature: " + message);

    private ReadOnlySpan<byte> Take(int count)
    {
        if (count > _file.Length - _at) throw new PngException(UnexpectedEof);
        _at += count;
        return _file.AsSpan(_at - count, count);
    }

    /// <summary>The checksum behind a chunk: over its type and its data, which start at <see cref="_crcFrom"/>.</summary>
    private void Checksum()
    {
        var crc = Thumbs.Png.Checksum(_file.AsSpan(_crcFrom.._at));
        if (BinaryPrimitives.ReadUInt32BigEndian(Take(4)) != crc) throw Bad("invalid checksum");
    }

    private (uint Length, string Type) Header()
    {
        var h = Take(8);
        _crcFrom = _at - 4;
        return (BinaryPrimitives.ReadUInt32BigEndian(h), System.Text.Encoding.Latin1.GetString(h[4..]));
    }

    private void Chunk(bool configOnly)
    {
        var (length, type) = Header();
        var order = Bad("chunk out of order");
        switch (type)
        {
            case "IHDR":
                if (_stage != Stage.Start) throw order;
                _stage = Stage.Ihdr;
                Ihdr(length);
                return;
            case "PLTE":
                if (_stage != Stage.Ihdr) throw order;
                _stage = Stage.Plte;
                Plte(length);
                return;
            case "tRNS":
                if (!(_color switch { Paletted => _stage == Stage.Plte, Rgb or Rgba => _stage is Stage.Ihdr or Stage.Plte, _ => _stage == Stage.Ihdr })) throw order;
                _stage = Stage.Trns;
                Trns(length);
                return;
            case "IDAT":
                if (_stage is < Stage.Ihdr or > Stage.Idat || (_stage == Stage.Ihdr && _color == Paletted)) throw order;
                if (_stage == Stage.Idat) break; // what comes after the picture's own data is left out
                _stage = Stage.Idat;
                if (configOnly) return;
                _idatLeft = length;
                Pixels();
                Checksum();
                return;
            case "IEND":
                if (_stage != Stage.Idat) throw order;
                _stage = Stage.Iend;
                if (length != 0) throw Bad("bad IEND length");
                Checksum();
                return;
        }
        if (length > 0x7fffffff) throw Bad($"Bad chunk length: {length}");
        Take((int)length);
        Checksum();
    }

    private void Ihdr(uint length)
    {
        if (length != 13) throw Bad("bad IHDR length");
        var h = Take(13);
        if (h[10] != 0) throw Unsupported("compression method");
        if (h[11] != 0) throw Unsupported("filter method");
        if (h[12] > 1) throw Bad("invalid interlace method");
        _interlaced = h[12] == 1;
        _width = BinaryPrimitives.ReadInt32BigEndian(h);
        _height = BinaryPrimitives.ReadInt32BigEndian(h[4..]);
        if (_width <= 0 || _height <= 0) throw Bad("non-positive dimension");
        if ((UInt128)_width * (uint)_height * 8 > long.MaxValue) throw Unsupported("dimension overflow");
        (_depth, _color) = (h[8], h[9]);
        if (!(_depth switch { 1 or 2 or 4 => _color is Gray or Paletted, 8 => _color is Gray or Rgb or Paletted or GrayAlpha or Rgba, 16 => _color is Gray or Rgb or GrayAlpha or Rgba, _ => false }))
            throw Unsupported($"bit depth {_depth}, color type {_color}");
        Checksum();
    }

    private void Plte(uint length)
    {
        var colors = length / 3;
        if (length % 3 != 0 || colors is 0 or > 256 || colors > 1u << _depth) throw Bad("bad PLTE length");
        var data = Take((int)length);
        if (_color is Gray or GrayAlpha) throw Bad("PLTE, color type mismatch");
        for (var i = 0; i < 256; i++)
        {
            if (i < colors) data.Slice(3 * i, 3).CopyTo(_palette.AsSpan(4 * i));
            _palette[4 * i + 3] = 0xff;
        }
        Checksum();
    }

    private void Trns(uint length)
    {
        if (_color is GrayAlpha or Rgba) throw Bad("tRNS, color type mismatch");
        if (_color == Paletted ? length > 256 : length != (_color == Gray ? 2 : 6)) throw Bad("bad tRNS length");
        var data = Take((int)length);
        if (_color == Paletted) for (var i = 0; i < data.Length; i++) _palette[4 * i + 3] = data[i];
        else _transparent = data.ToArray();
        Checksum();
    }

    /// <summary>The next bytes of the picture's compressed data, which may be in many chunks, as many at a time as Go's two buffers take.</summary>
    public ReadOnlySpan<byte> Fill()
    {
        while (_idatLeft == 0)
        {
            Checksum();
            var (length, type) = Header();
            if (type != "IDAT") throw Bad("not enough pixel data");
            _idatLeft = length;
        }
        var count = (int)Math.Min(Math.Min(_idatLeft, 4096 - _at % 4096), _file.Length - _at);
        if (count == 0) throw new PngException(UnexpectedEof);
        _idatLeft -= count;
        return Take(count);
    }

    private void Pixels()
    {
        var bits = _depth * _color switch { Rgb => 3, GrayAlpha => 2, Rgba => 4, _ => 1 };
        var passes = new List<(int W, int H, int Row, int XFactor, int YFactor, int X, int Y)>();
        long total = 0;
        foreach (var p in _interlaced ? Interlacing : [(1, 1, 0, 0)])
        {
            int w = (_width - p.Item3 + p.Item1 - 1) / p.Item1, h = (_height - p.Item4 + p.Item2 - 1) / p.Item2;
            if (w <= 0 || h <= 0) continue; // a small picture leaves passes out
            var row = 1 + ((long)bits * w + 7) / 8;
            total += row * h;
            if (total >= Array.MaxLength) throw Unsupported("dimension overflow");
            passes.Add((w, h, (int)row, p.Item1, p.Item2, p.Item3, p.Item4));
        }
        var raw = new byte[total + 1]; // with room for one byte too many: Go reads that far, and meets the mistakes on the way
        var zlib = new GoZlib();
        string? failed = null; // what stopped the reading: only the rows that need more than it gave fail because of it
        try { zlib.Read(this, raw); }
        catch (PngException e) when (zlib.Started) { failed = e.Message; }

        _pixels = new byte[checked(_width * _height * 4)];
        int at = 0, step = (bits + 7) / 8;
        foreach (var p in passes)
        {
            var above = new byte[p.Row - 1].AsSpan();
            for (var y = 0; y < p.H; y++, at += p.Row)
            {
                if (at + p.Row > zlib.Count) throw failed is null or UnexpectedEof ? Bad("not enough pixel data") : new PngException(failed);
                var line = raw.AsSpan(at + 1, p.Row - 1);
                Unfilter(raw[at], line, above, step);
                above = line;
                Row(line, p.W, _pixels.AsSpan(((y * p.YFactor + p.Y) * _width + p.X) * 4), p.XFactor * 4);
            }
        }
        if (zlib.More) throw Bad("too much pixel data");
        if (failed is not null) throw Bad(failed);
        if (zlib.Count > total || _idatLeft != 0) throw Bad("too much pixel data");
    }

    private static void Unfilter(byte filter, Span<byte> line, ReadOnlySpan<byte> above, int step)
    {
        switch (filter)
        {
            case 0: break;
            case 1:
                for (var i = step; i < line.Length; i++) line[i] += line[i - step];
                break;
            case 2:
                for (var i = 0; i < line.Length; i++) line[i] += above[i];
                break;
            case 3:
                for (var i = 0; i < line.Length; i++) line[i] += (byte)(((i < step ? 0 : line[i - step]) + above[i]) / 2);
                break;
            case 4:
                for (var i = 0; i < line.Length; i++)
                {
                    int a = i < step ? 0 : line[i - step], b = above[i], c = i < step ? 0 : above[i - step];
                    int pa = Math.Abs(b - c), pb = Math.Abs(a - c), pc = Math.Abs(a + b - 2 * c);
                    line[i] += (byte)(pa <= pb && pa <= pc ? a : pb <= pc ? b : c);
                }
                break;
            default: throw Bad("bad filter type");
        }
    }

    /// <summary>One row's colors into <paramref name="to"/>, <paramref name="step"/> bytes from one pixel to the next.</summary>
    private void Row(ReadOnlySpan<byte> line, int width, Span<byte> to, int step)
    {
        int wide = _depth == 16 ? 2 : 1, shade = 0xff / ((1 << Math.Min(_depth, 8)) - 1), samples = _color switch { Rgb => 3, GrayAlpha => 2, Rgba => 4, _ => 1 };
        for (int x = 0, o = 0; x < width; x++, o += step)
        {
            var p = to.Slice(o, 4);
            if (_depth < 8 || _color == Paletted)
            {
                var value = _depth == 8 ? line[x] : line[x * _depth / 8] >> (8 - _depth - x * _depth % 8) & (1 << _depth) - 1;
                if (_color == Paletted) { _palette.AsSpan(4 * value, 4).CopyTo(p); continue; }
                p[..3].Fill((byte)(value * shade));
                p[3] = _transparent is { } t && (byte)(t[1] * shade) == p[0] ? (byte)0 : (byte)0xff;
                continue;
            }
            var s = line.Slice(x * samples * wide, samples * wide);
            if (samples < 3) p[..3].Fill(s[0]);
            else (p[0], p[1], p[2]) = (s[0], s[wide], s[2 * wide]);
            p[3] = _color is GrayAlpha or Rgba ? s[(samples - 1) * wide] : _transparent is { } none && IsTransparent(s, none, wide) ? (byte)0 : (byte)0xff;
        }
    }

    private static bool IsTransparent(ReadOnlySpan<byte> sample, byte[] color, int wide)
    {
        if (wide == 2) return sample.SequenceEqual(color);
        for (var i = 0; i < sample.Length; i++) if (sample[i] != color[2 * i + 1]) return false;
        return true;
    }
}

/// <summary>compress/zlib's reader over compress/flate: a picture's data into an array of the size that the picture needs.</summary>
internal sealed class GoZlib
{
    private static readonly int[] CodeOrder = [16, 17, 18, 0, 8, 7, 9, 6, 10, 5, 11, 4, 12, 3, 13, 2, 14, 1, 15];
    private static readonly Huffman Fixed = MakeFixed();
    private PngDecoder? _png;
    private byte[] _buffer = [];
    private uint _bits;
    private int _at, _count;
    private long _offset;

    /// <summary>The header was right: what goes wrong from now on goes wrong in the data.</summary>
    public bool Started { get; private set; }

    /// <summary>How much of the array is filled.</summary>
    public int Count { get; private set; }

    /// <summary>There is more data than the array holds.</summary>
    public bool More { get; private set; }

    private byte Next()
    {
        if (_at == _buffer.Length)
        {
            _buffer = _png!.Fill().ToArray();
            _at = 0;
        }
        return _buffer[_at++];
    }

    public void Read(PngDecoder png, byte[] to)
    {
        _png = png;
        int first = Next(), second = Next();
        if ((first & 15) != 8 || first >> 4 > 7 || (first << 8 | second) % 31 != 0) throw new PngException("zlib: invalid header");
        if ((second & 0x20) != 0)
        {
            if ((Next(), Next(), Next(), Next()) is not (0, 0, 0, 1)) throw new PngException("zlib: invalid dictionary");
        }
        Started = true;
        for (var last = false; !last && !More;)
        {
            Need(3);
            last = (_bits & 1) == 1;
            var kind = _bits >> 1 & 3;
            Drop(3);
            switch (kind)
            {
                case 0: Stored(to); break;
                case 1: Block(to, Fixed, null); break;
                case 2:
                    var (literals, distances) = Trees();
                    Block(to, literals, distances);
                    break;
                default: throw Corrupt();
            }
        }
        if (More) return;
        var sum = (uint)(Next() << 24 | Next() << 16 | Next() << 8 | Next());
        if (sum != Adler32(to.AsSpan(0, Count))) throw new PngException("zlib: invalid checksum");
    }

    private PngException Corrupt() => new($"flate: corrupt input before offset {_offset}");

    private void Need(int bits)
    {
        while (_count < bits)
        {
            _bits |= (uint)Next() << _count;
            _offset++;
            _count += 8;
        }
    }

    private void Drop(int bits) { _bits >>= bits; _count -= bits; }

    private void Stored(byte[] to)
    {
        (_bits, _count) = (0, 0);
        int length = Next() | Next() << 8, check = Next() | Next() << 8;
        _offset += 4;
        if (check != (ushort)~length) throw Corrupt();
        for (; length > 0; length--)
        {
            var b = Next();
            _offset++;
            if (Count == to.Length) { More = true; return; }
            to[Count++] = b;
        }
    }

    private (Huffman Literals, Huffman Distances) Trees()
    {
        Need(14);
        int literals = (int)(_bits & 31) + 257, distances = (int)(_bits >> 5 & 31) + 1, codes = (int)(_bits >> 10 & 15) + 4;
        if (literals > 286 || distances > 30) throw Corrupt();
        Drop(14);
        var lengths = new int[19];
        for (var i = 0; i < codes; i++)
        {
            Need(3);
            lengths[CodeOrder[i]] = (int)(_bits & 7);
            Drop(3);
        }
        var tree = Huffman.Make(lengths) ?? throw Corrupt();
        var all = new int[literals + distances];
        for (var i = 0; i < all.Length;)
        {
            var x = Symbol(tree);
            if (x < 16) { all[i++] = x; continue; }
            if (x == 16 && i == 0) throw Corrupt();
            var (repeat, more, value) = x switch { 16 => (3, 2, all[i - 1]), 17 => (3, 3, 0), _ => (11, 7, 0) };
            Need(more);
            repeat += (int)(_bits & (1u << more) - 1);
            Drop(more);
            if (i + repeat > all.Length) throw Corrupt();
            all.AsSpan(i, repeat).Fill(value);
            i += repeat;
        }
        var l = Huffman.Make(all.AsSpan(0, literals)) ?? throw Corrupt();
        var d = Huffman.Make(all.AsSpan(literals)) ?? throw Corrupt();
        l.Min = Math.Max(l.Min, all[256]);
        return (l, d);
    }

    private void Block(byte[] to, Huffman literals, Huffman? distances)
    {
        while (true)
        {
            var v = Symbol(literals);
            if (v < 256)
            {
                if (Count == to.Length) { More = true; return; }
                to[Count++] = (byte)v;
                continue;
            }
            if (v == 256) return;
            if (v > 285) throw Corrupt();
            int extra = v is < 265 or 285 ? 0 : (v - 261) / 4, length = v == 285 ? 258 : extra == 0 ? v - 254 : ((v - 261) % 4 + 4 << extra) + 3;
            if (extra > 0)
            {
                Need(extra);
                length += (int)(_bits & (1u << extra) - 1);
                Drop(extra);
            }
            int distance;
            if (distances is null)
            {
                Need(5);
                distance = (int)((_bits & 1) << 4 | (_bits & 2) << 2 | (_bits & 4) | (_bits & 8) >> 2 | (_bits & 16) >> 4);
                Drop(5);
            }
            else distance = Symbol(distances);
            if (distance < 4) distance++;
            else if (distance < 30)
            {
                var more = distance - 2 >> 1;
                Need(more);
                distance = (1 << more + 1) + 1 + ((distance & 1) << more | (int)(_bits & (1u << more) - 1));
                Drop(more);
            }
            else throw Corrupt();
            if (distance > Count) throw Corrupt();
            for (; length > 0; length--, Count++)
            {
                if (Count == to.Length) { More = true; return; }
                to[Count] = to[Count - distance];
            }
        }
    }

    private int Symbol(Huffman h)
    {
        for (var n = h.Min; ;)
        {
            Need(n);
            var chunk = h.Chunks[_bits & 511];
            n = chunk & 15;
            if (n > 9)
            {
                chunk = h.Links[chunk >> 4][_bits >> 9 & h.LinkMask];
                n = chunk & 15;
            }
            if (n > _count) continue;
            if (n == 0) throw Corrupt();
            Drop(n);
            return chunk >> 4;
        }
    }

    private static Huffman MakeFixed()
    {
        var lengths = new int[288];
        for (var i = 0; i < 288; i++) lengths[i] = i < 144 ? 8 : i < 256 ? 9 : i < 280 ? 7 : 8;
        return Huffman.Make(lengths)!;
    }

    private static uint Adler32(ReadOnlySpan<byte> data)
    {
        uint a = 1, b = 0;
        while (!data.IsEmpty)
        {
            var part = data[..Math.Min(data.Length, 5552)]; // as many as fit before the sums overflow
            foreach (var x in part) b += a += x;
            (a, b) = (a % 65521, b % 65521);
            data = data[part.Length..];
        }
        return b << 16 | a;
    }

    /// <summary>huffmanDecoder: a table for the next nine bits, with further tables for longer codes. An entry holds the code's length and value.</summary>
    private sealed class Huffman
    {
        public int Min;
        public uint LinkMask;
        public readonly int[] Chunks = new int[512];
        public int[][] Links = [];

        /// <summary>null when the lengths make no code.</summary>
        public static Huffman? Make(ReadOnlySpan<int> lengths)
        {
            var h = new Huffman();
            Span<int> count = stackalloc int[16], next = stackalloc int[16];
            count.Clear();
            int min = 0, max = 0;
            foreach (var n in lengths)
            {
                if (n == 0) continue;
                if (min == 0 || n < min) min = n;
                max = Math.Max(max, n);
                count[n]++;
            }
            if (max == 0) return h; // no codes at all: an error only when one is needed
            var code = 0;
            for (var i = min; i <= max; i++) { code <<= 1; next[i] = code; code += count[i]; }
            if (code != 1 << max && !(code == 1 && max == 1)) return null;
            h.Min = min;
            if (max > 9)
            {
                h.LinkMask = (1u << max - 9) - 1;
                var link = next[10] >> 1;
                h.Links = new int[512 - link][];
                for (var j = link; j < 512; j++)
                {
                    h.Chunks[Reverse(j, 9)] = j - link << 4 | 10;
                    h.Links[j - link] = new int[1 << max - 9];
                }
            }
            for (var i = 0; i < lengths.Length; i++)
            {
                var n = lengths[i];
                if (n == 0) continue;
                int reverse = Reverse(next[n]++, n), chunk = i << 4 | n;
                if (n <= 9) for (var o = reverse; o < 512; o += 1 << n) h.Chunks[o] = chunk;
                else
                {
                    var table = h.Links[h.Chunks[reverse & 511] >> 4];
                    for (var o = reverse >> 9; o < table.Length; o += 1 << n - 9) table[o] = chunk;
                }
            }
            return h;
        }

        private static int Reverse(int code, int bits)
        {
            var r = 0;
            for (var i = 0; i < bits; i++) r |= (code >> i & 1) << bits - 1 - i;
            return r;
        }
    }
}
