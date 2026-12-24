namespace SmrutiBase.WebP;

/// <summary>
/// Lossless WebP (VP8L), a port of golang.org/x/image v0.49.0's vp8l package (BSD-3-Clause): the bit stream, the Huffman
/// trees with their look-up tables, backward references, the colour cache and the four transforms.
/// </summary>
internal sealed class Vp8lDecoder
{
    private const int LiteralCodes = 256, LengthCodes = 24, DistanceCodes = 40;
    private const int Green = 0, Red = 1, Blue = 2, Alpha = 3, Distance = 4;
    private const uint ColorCacheMultiplier = 0x1e35a7bd;

    private readonly byte[] _data;
    private int _at;
    private uint _bits;
    private int _bitCount;

    private Vp8lDecoder(byte[] data) => _data = data;

    public static (int Width, int Height) DecodeConfig(byte[] data) => new Vp8lDecoder(data).ReadHeader();

    /// <summary>vp8l.Decode: the image as non-premultiplied RGBA.</summary>
    public static (byte[] Rgba, int Width, int Height) Decode(byte[] data)
    {
        var d = new Vp8lDecoder(data);
        var (width, height) = d.ReadHeader();
        var transforms = new List<Transform>(4);
        var w = width;
        while (d.Read(1) != 0)
        {
            var t = d.ReadTransform(ref w, height);
            if (transforms.Exists(o => o.Type == t.Type)) throw new WebpException("vp8l: repeated transform");
            transforms.Add(t);
        }
        var pix = d.DecodePix(w, height, 0, topLevel: true);
        for (var i = transforms.Count - 1; i >= 0; i--) pix = transforms[i].Invert(pix, height);
        return (pix, width, height);
    }

    private (int Width, int Height) ReadHeader()
    {
        if (Read(8) != 0x2f) throw new WebpException("vp8l: invalid header");
        var width = (int)Read(14) + 1;
        var height = (int)Read(14) + 1;
        Read(1); // the alpha hint
        if (Read(3) != 0) throw new WebpException("vp8l: invalid version");
        return (width, height);
    }

    private uint Read(int n)
    {
        while (_bitCount < n)
        {
            if (_at >= _data.Length) throw WebpException.UnexpectedEof();
            _bits |= (uint)_data[_at++] << _bitCount;
            _bitCount += 8;
        }
        var u = _bits & ((1u << n) - 1);
        _bits >>= n;
        _bitCount -= n;
        return u;
    }

    private static int Tiles(int size, int bits) => (size + (1 << bits) - 1) >> bits;

    private Transform ReadTransform(ref int w, int h)
    {
        var type = (int)Read(2);
        var oldWidth = w;
        switch (type)
        {
            case Transform.Predictor or Transform.CrossColor:
            {
                var bits = (int)Read(3) + 2;
                return new Transform(type, oldWidth, bits, DecodePix(Tiles(w, bits), Tiles(h, bits), 0, topLevel: false));
            }
            case Transform.ColorIndexing:
            {
                var colors = (int)Read(8) + 1;
                var bits = colors <= 2 ? 3 : colors <= 4 ? 2 : colors <= 16 ? 1 : 0;
                w = Tiles(w, bits);
                // an index past the table is transparent black, so the table always has 256 entries
                var pix = DecodePix(colors, 1, 4 * 256, topLevel: false);
                for (var p = 4; p < 4 * colors; p++) pix[p] += pix[p - 4];
                return new Transform(type, oldWidth, bits, pix);
            }
            default:
                return new Transform(type, oldWidth, 0, []);
        }
    }

    private static ReadOnlySpan<byte> CodeLengthCodeOrder => [17, 18, 0, 1, 2, 3, 4, 5, 16, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15];
    private static ReadOnlySpan<byte> RepeatBits => [2, 3, 7];
    private static ReadOnlySpan<byte> RepeatOffsets => [3, 3, 11];
    private static WebpException InvalidCodeLengths() => new("vp8l: invalid code lengths");

    private void DecodeCodeLengths(Span<uint> dst, ReadOnlySpan<uint> codeLengthCodeLengths)
    {
        var h = new HuffmanTree();
        h.Build(codeLengthCodeLengths);
        var maxSymbol = dst.Length;
        if (Read(1) != 0)
        {
            var n = 2 + 2 * (int)Read(3);
            maxSymbol = (int)Read(n) + 2;
            if (maxSymbol > dst.Length) throw InvalidCodeLengths();
        }
        var previous = 8u; // repeated when no other length came before
        for (var symbol = 0; symbol < dst.Length && maxSymbol != 0;)
        {
            maxSymbol--;
            var length = Next(h);
            if (length < 16)
            {
                dst[symbol++] = length;
                if (length != 0) previous = length;
                continue;
            }
            var repeat = (int)Read(RepeatBits[(int)length - 16]) + RepeatOffsets[(int)length - 16];
            if (symbol + repeat > dst.Length) throw InvalidCodeLengths();
            dst.Slice(symbol, repeat).Fill(length == 16 ? previous : 0);
            symbol += repeat;
        }
    }

    /// <summary>Reads one tree into <paramref name="h"/>, or past it when that is null.</summary>
    private void DecodeHuffmanTree(HuffmanTree? h, int alphabetSize)
    {
        if (Read(1) != 0)
        {
            var symbols = (int)Read(1) + 1;
            var firstLength = 7 * (int)Read(1) + 1;
            var first = Read(firstLength);
            var second = symbols == 2 ? Read(8) : 0;
            h?.BuildSimple(symbols, first, second, alphabetSize);
            return;
        }
        var codes = (int)Read(4) + 4;
        if (codes > CodeLengthCodeOrder.Length) throw HuffmanTree.Invalid();
        Span<uint> codeLengthCodeLengths = stackalloc uint[19];
        codeLengthCodeLengths.Clear();
        for (var i = 0; i < codes; i++) codeLengthCodeLengths[CodeLengthCodeOrder[i]] = Read(3);
        var lengths = new uint[alphabetSize];
        DecodeCodeLengths(lengths, codeLengthCodeLengths);
        h?.Build(lengths);
    }

    /// <summary>
    /// The groups of 5 trees that decode the pixels. With more than one group, Pix maps tiles of 1 &lt;&lt; Bits pixels to them.
    /// </summary>
    private (HuffmanTree[][] Groups, byte[] Pix, int Bits) DecodeHuffmanGroups(int w, int h, bool topLevel, int cacheBits)
    {
        byte[] map = [];
        var bits = 0;
        short[]? mapping = null; // of a group to its place, -1 for one that no tile uses
        int maxIndex = 0, count = 1;
        if (topLevel && Read(1) != 0)
        {
            bits = (int)Read(3) + 2;
            int tileW = Tiles(w, bits), tileH = Tiles(h, bits);
            map = DecodePix(tileW, tileH, 0, topLevel: false);
            for (var p = 0; p < map.Length; p += 4) maxIndex = Math.Max(maxIndex, map[p] << 8 | map[p + 1]);
            // libwebp writes at most 2,600 groups; all 65,536 of them would take gigabytes
            if (maxIndex >= 2600) throw new WebpException("vp8l: too many Huffman trees");
            if (maxIndex >= 1000 || maxIndex >= tileW * tileH)
            {
                mapping = new short[maxIndex + 1];
                Array.Fill(mapping, (short)-1);
                count = 0;
                for (var p = 0; p < map.Length; p += 4)
                {
                    var i = map[p] << 8 | map[p + 1];
                    if (mapping[i] == -1) mapping[i] = (short)count++;
                    map[p] = (byte)(mapping[i] >> 8);
                    map[p + 1] = (byte)mapping[i];
                }
            }
            else count = maxIndex + 1;
        }

        var groups = new HuffmanTree[count][];
        for (var i = 0; i < count; i++) groups[i] = [new(), new(), new(), new(), new()];
        ReadOnlySpan<int> alphabets = [LiteralCodes + LengthCodes + (cacheBits > 0 ? 1 << cacheBits : 0), LiteralCodes, LiteralCodes, LiteralCodes, DistanceCodes];
        for (var i = 0; i <= maxIndex; i++)
        {
            var group = mapping is null ? groups[i] : mapping[i] != -1 ? groups[mapping[i]] : null;
            for (var j = 0; j < alphabets.Length; j++) DecodeHuffmanTree(group?[j], alphabets[j]);
        }
        return (groups, map, bits);
    }

    /// <summary>decodePix: w x h pixels as RGBA, in an array of at least <paramref name="minLength"/> bytes.</summary>
    private byte[] DecodePix(int w, int h, int minLength, bool topLevel)
    {
        int cacheBits = 0, cacheShift = 0;
        uint[] cache = [];
        if (Read(1) != 0)
        {
            cacheBits = (int)Read(4);
            if (cacheBits is < 1 or > 11) throw new WebpException("vp8l: invalid color cache parameters");
            cacheShift = 32 - cacheBits;
            cache = new uint[1 << cacheBits];
        }
        var (groups, map, tileBits) = DecodeHuffmanGroups(w, h, topLevel, cacheBits);
        var mask = tileBits == 0 ? 0 : (1 << tileBits) - 1;
        var tilesPerRow = tileBits == 0 ? 0 : Tiles(w, tileBits);

        var end = checked(4 * w * h);
        var pix = new byte[Math.Max(end, minLength)];
        int p = 0, cached = 0, x = 0, y = 0;
        var group = groups[0];
        var lookup = mask != 0;
        while (p < end)
        {
            if (lookup)
            {
                var i = 4 * (tilesPerRow * (y >> tileBits) + (x >> tileBits));
                group = groups[map[i] << 8 | map[i + 1]];
            }
            var green = Next(group[Green]);
            if (green is >= LiteralCodes and < LiteralCodes + LengthCodes)
            {
                // a backward reference
                var length = (int)ReadLz77(green - LiteralCodes);
                var distance = MapDistance(w, (int)ReadLz77(Next(group[Distance])));
                int stop = p + 4 * length, q = p - 4 * distance;
                if (stop > end || q < 0) throw new WebpException("vp8l: invalid LZ77 parameters");
                for (; p < stop; p++, q++) pix[p] = pix[q];
                x += length;
                while (x >= w)
                {
                    x -= w;
                    y++;
                }
                lookup = mask != 0;
                continue;
            }
            if (green < LiteralCodes)
            {
                var red = Next(group[Red]);
                var blue = Next(group[Blue]);
                var alpha = Next(group[Alpha]);
                pix[p] = (byte)red;
                pix[p + 1] = (byte)green;
                pix[p + 2] = (byte)blue;
                pix[p + 3] = (byte)alpha;
            }
            else
            {
                // the colour cache, after the pixels since the last look-up went in
                for (; cached < p; cached += 4)
                {
                    var color = (uint)pix[cached] << 16 | (uint)pix[cached + 1] << 8 | pix[cached + 2] | (uint)pix[cached + 3] << 24;
                    cache[(color * ColorCacheMultiplier) >> cacheShift] = color;
                }
                green -= LiteralCodes + LengthCodes;
                if (green >= cache.Length) throw new WebpException("vp8l: invalid color cache index");
                var argb = cache[green];
                pix[p] = (byte)(argb >> 16);
                pix[p + 1] = (byte)(argb >> 8);
                pix[p + 2] = (byte)argb;
                pix[p + 3] = (byte)(argb >> 24);
            }
            p += 4;
            if (++x == w)
            {
                x = 0;
                y++;
            }
            lookup = mask != 0 && (x & mask) == 0;
        }
        return pix;
    }

    private uint ReadLz77(uint symbol)
    {
        if (symbol < 4) return symbol + 1;
        var extra = (int)(symbol - 2) >> 1;
        return ((2 + (symbol & 1)) << extra) + Read(extra) + 1;
    }

    private static int MapDistance(int w, int code)
    {
        var table = WebpTables.DistanceMap;
        if (code > table.Length) return code - table.Length;
        int packed = table[code - 1], distance = (packed >> 4) * w + 8 - (packed & 0xf);
        return Math.Max(distance, 1);
    }

    /// <summary>hTree.next: the next symbol, from the look-up table when its code has 7 bits or fewer.</summary>
    private uint Next(HuffmanTree h)
    {
        uint n = 0;
        if (_bitCount >= HuffmanTree.LutSize || _at < _data.Length)
        {
            if (_bitCount < HuffmanTree.LutSize)
            {
                _bits |= (uint)_data[_at++] << _bitCount;
                _bitCount += 8;
            }
            n = h.Lut[_bits & HuffmanTree.LutMask];
            var length = (int)(n & 0xff);
            n >>= 8;
            if (length != 0)
            {
                _bits >>= length - 1;
                _bitCount -= length - 1;
                return n;
            }
            _bits >>= HuffmanTree.LutSize;
            _bitCount -= HuffmanTree.LutSize;
        }
        while (h.Nodes[n].Children != HuffmanTree.Leaf)
        {
            if (_bitCount == 0)
            {
                if (_at >= _data.Length) throw WebpException.UnexpectedEof();
                _bits = _data[_at++];
                _bitCount = 8;
            }
            n = (uint)h.Nodes[n].Children + (_bits & 1);
            _bits >>= 1;
            _bitCount--;
        }
        return h.Nodes[n].Symbol;
    }

    /// <summary>A canonical Huffman tree (huffman.go).</summary>
    private sealed class HuffmanTree
    {
        public const int LutSize = 7, LutMask = (1 << LutSize) - 1, Leaf = -1;
        private const int MaxCodeLength = 15;

        /// <summary>Children: the index of the first of a node's two children, 0 for one not made yet, -1 for a leaf.</summary>
        public (uint Symbol, int Children)[] Nodes = [];

        /// <summary>
        /// By the next 7 bits: the symbol &lt;&lt; 8 with 1 + its code's length, or for a longer code the node to go on from
        /// &lt;&lt; 8 with 0.
        /// </summary>
        public readonly uint[] Lut = new uint[1 << LutSize];

        private int _count;

        public static WebpException Invalid() => new("vp8l: invalid Huffman tree");

        private static uint Reverse(uint b)
        {
            b = (b & 0xf0) >> 4 | (b & 0x0f) << 4;
            b = (b & 0xcc) >> 2 | (b & 0x33) << 2;
            return (b & 0xaa) >> 1 | (b & 0x55) << 1;
        }

        private void Start(int symbols)
        {
            Nodes = new (uint, int)[2 * symbols - 1];
            _count = 1;
        }

        private void Insert(uint symbol, uint code, int length)
        {
            if (symbol > 0xffff || length > 0xfe) throw Invalid();
            uint baseCode;
            if (length > LutSize) baseCode = Reverse(code >> (length - LutSize) & 0xff) >> (8 - LutSize);
            else
            {
                baseCode = Reverse(code & 0xff) >> (8 - length);
                for (var i = 0u; i < 1u << (LutSize - length); i++) Lut[baseCode | i << length] = symbol << 8 | (uint)(length + 1);
            }
            var n = 0;
            for (var jump = LutSize; length > 0;)
            {
                length--;
                switch (Nodes[n].Children)
                {
                    case Leaf:
                        throw Invalid();
                    case 0:
                        if (_count == Nodes.Length) throw Invalid();
                        Nodes[n].Children = _count;
                        _count += 2;
                        break;
                }
                n = Nodes[n].Children + (int)(code >> length & 1);
                if (--jump == 0 && Lut[baseCode] == 0) Lut[baseCode] = (uint)n << 8;
            }
            if (Nodes[n].Children is not (Leaf or 0)) throw Invalid();
            Nodes[n] = (symbol, Leaf);
        }

        /// <summary>The tree of the canonical codes these lengths imply.</summary>
        public void Build(ReadOnlySpan<uint> lengths)
        {
            int symbols = 0, last = 0;
            Span<uint> histogram = stackalloc uint[MaxCodeLength + 1], next = stackalloc uint[MaxCodeLength + 1];
            histogram.Clear();
            var tooLong = false;
            for (var i = 0; i < lengths.Length; i++)
            {
                if (lengths[i] > MaxCodeLength) tooLong = true;
                else histogram[(int)lengths[i]]++;
                if (lengths[i] == 0) continue;
                symbols++;
                last = i;
            }
            if (symbols == 0) throw Invalid();
            Start(symbols);
            if (symbols == 1)
            {
                Insert((uint)last, 0, 0);
                return;
            }
            if (tooLong) throw Invalid();
            // as Go counts them: symbols without a code are counted too, and the shift drops them again
            var code = 0u;
            next[0] = 0;
            for (var length = 1; length <= MaxCodeLength; length++) next[length] = code = (code + histogram[length - 1]) << 1;
            for (var i = 0; i < lengths.Length; i++)
                if (lengths[i] > 0) Insert((uint)i, next[(int)lengths[i]]++, (int)lengths[i]);
        }

        public void BuildSimple(int symbols, uint first, uint second, int alphabetSize)
        {
            Start(symbols);
            for (var i = 0; i < symbols; i++)
            {
                var symbol = i == 0 ? first : second;
                if (symbol >= alphabetSize) throw Invalid();
                Insert(symbol, (uint)i, symbols - 1);
            }
        }
    }

    /// <summary>
    /// A transform to undo (transform.go). OldWidth is the image's width after undoing it; Pix the tiles' values, or the
    /// colour table.
    /// </summary>
    private sealed record Transform(int Type, int OldWidth, int Bits, byte[] Pix)
    {
        public const int Predictor = 0, CrossColor = 1, SubtractGreen = 2, ColorIndexing = 3;

        public byte[] Invert(byte[] pix, int h)
        {
            switch (Type)
            {
                case Predictor:
                    InvertPredictor(pix, h);
                    return pix;
                case CrossColor:
                    InvertCrossColor(pix, h);
                    return pix;
                case SubtractGreen:
                    for (var p = 0; p < pix.Length; p += 4)
                    {
                        pix[p] += pix[p + 1];
                        pix[p + 2] += pix[p + 1];
                    }
                    return pix;
                default:
                    return InvertColorIndexing(pix, h);
            }
        }

        private void InvertPredictor(byte[] pix, int h)
        {
            if (OldWidth == 0 || h == 0) return;
            pix[3] += 0xff; // the first pixel: opaque black
            int p = 4, mask = (1 << Bits) - 1;
            for (; p < 4 * OldWidth; p++) pix[p] += pix[p - 4]; // the rest of the first row: L
            int top = 0, tilesPerRow = Tiles(OldWidth, Bits);
            for (var y = 1; y < h; y++)
            {
                for (var i = 0; i < 4; i++) pix[p + i] += pix[top + i]; // the first column: T
                p += 4;
                top += 4;
                var q = 4 * (y >> Bits) * tilesPerRow;
                var mode = Pix[q + 1] & 0xf;
                q += 4;
                for (var x = 1; x < OldWidth; x++, p += 4, top += 4)
                {
                    if ((x & mask) == 0)
                    {
                        mode = Pix[q + 1] & 0xf;
                        q += 4;
                    }
                    if (mode == 0)
                    {
                        pix[p + 3] += 0xff;
                        continue;
                    }
                    if (mode == 11)
                    {
                        int l = 0, t = 0;
                        for (var i = 0; i < 4; i++)
                        {
                            l += Math.Abs(pix[top - 4 + i] - pix[top + i]);
                            t += Math.Abs(pix[top - 4 + i] - pix[p - 4 + i]);
                        }
                        var from = l < t ? p - 4 : top;
                        for (var i = 0; i < 4; i++) pix[p + i] += pix[from + i];
                        continue;
                    }
                    for (var i = 0; i < 4; i++)
                    {
                        int l = pix[p - 4 + i], t = pix[top + i], tl = pix[top - 4 + i], tr = pix[top + 4 + i];
                        pix[p + i] += (byte)(mode switch
                        {
                            1 => l,
                            2 => t,
                            3 => tr,
                            4 => tl,
                            5 => ((l + tr) / 2 + t) / 2,
                            6 => (l + tl) / 2,
                            7 => (l + t) / 2,
                            8 => (tl + t) / 2,
                            9 => (t + tr) / 2,
                            10 => ((l + tl) / 2 + (t + tr) / 2) / 2,
                            12 => Math.Clamp(l + t - tl, 0, 255),
                            13 => Math.Clamp((l + t) / 2 + ((l + t) / 2 - tl) / 2, 0, 255),
                            _ => 0,
                        });
                    }
                }
            }
        }

        private void InvertCrossColor(byte[] pix, int h)
        {
            int greenToRed = 0, greenToBlue = 0, redToBlue = 0;
            int p = 0, mask = (1 << Bits) - 1, tilesPerRow = Tiles(OldWidth, Bits);
            for (var y = 0; y < h; y++)
            {
                var q = 4 * (y >> Bits) * tilesPerRow;
                for (var x = 0; x < OldWidth; x++, p += 4)
                {
                    if ((x & mask) == 0)
                    {
                        redToBlue = (sbyte)Pix[q];
                        greenToBlue = (sbyte)Pix[q + 1];
                        greenToRed = (sbyte)Pix[q + 2];
                        q += 4;
                    }
                    var green = (sbyte)pix[p + 1];
                    var red = (byte)(pix[p] + (greenToRed * green >> 5));
                    pix[p] = red;
                    pix[p + 2] = (byte)(pix[p + 2] + (greenToBlue * green >> 5) + (redToBlue * (sbyte)red >> 5));
                }
            }
        }

        private byte[] InvertColorIndexing(byte[] pix, int h)
        {
            if (Bits == 0)
            {
                for (var p = 0; p < pix.Length; p += 4) Pix.AsSpan(4 * pix[p + 1], 4).CopyTo(pix.AsSpan(p));
                return pix;
            }
            // several indexes in one green value
            int perIndex = 8 >> Bits, indexMask = (1 << perIndex) - 1, xMask = (1 << Bits) - 1;
            var dst = new byte[checked(4 * OldWidth * h)];
            for (int y = 0, d = 0, p = 0; y < h; y++)
            {
                var v = 0;
                for (var x = 0; x < OldWidth; x++, d += 4)
                {
                    if ((x & xMask) == 0)
                    {
                        v = pix[p + 1];
                        p += 4;
                    }
                    Pix.AsSpan(4 * (v & indexMask), 4).CopyTo(dst.AsSpan(d));
                    v >>= perIndex;
                }
            }
            return dst;
        }
    }
}
