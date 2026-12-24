using T = SmrutiBase.WebP.WebpTables;

namespace SmrutiBase.WebP;

/// <summary>
/// Lossy WebP (one VP8 key frame, RFC 6386), a port of golang.org/x/image v0.49.0's vp8 package (BSD-3-Clause): the
/// headers and partitions, the predictor modes, the residuals, the reconstruction of each macroblock and the two loop
/// filters. The planes are 4:2:0 and whole macroblocks wide.
/// </summary>
internal sealed class Vp8Decoder(RiffReader input, int length)
{
    private const byte Uniform = 128;
    private const int Segments = 4;
    // the token planes
    private const int Y1WithY2 = 0, Y2 = 1, Uv = 2, Y1SansY2 = 3;
    // the predictor modes
    private const byte Dc = 0, Tm = 1, Ve = 2, He = 3, Rd = 4, Vr = 5, Ld = 6, Vl = 7, Hd = 8, Hu = 9, DcTop = 10, DcLeft = 11, DcTopLeft = 12;
    // where the coefficients of the blue, red and WHT blocks start
    private const int CbCoeff = 256, CrCoeff = 320, WhtCoeff = 384;

    private int _left = length;

    public int Width { get; private set; }
    public int Height { get; private set; }
    private bool _keyFrame;
    private int _firstPartitionLength;
    private int _mbw, _mbh;

    private bool _useSegment, _updateMap, _relativeDelta;
    private readonly sbyte[] _segmentQuantizer = new sbyte[Segments], _segmentStrength = new sbyte[Segments];
    private readonly byte[] _segmentProb = [0xff, 0xff, 0xff];

    private bool _simpleFilter, _useLfDelta;
    private sbyte _filterLevel;
    private int _sharpness;
    private readonly sbyte[] _refLfDelta = new sbyte[4], _modeLfDelta = new sbyte[4];

    private Partition _first = new(ReadOnlyMemory<byte>.Empty);
    private Partition[] _others = [];
    private readonly Quant[] _quant = new Quant[Segments];
    private readonly byte[] _tokenProb = T.DefaultTokenProb.ToArray();
    private bool _useSkipProb;
    private byte _skipProb;
    private readonly FilterParam[] _filterParams = new FilterParam[Segments * 2];
    private FilterParam[] _macroblockFilter = [];

    // the planes
    private byte[] _y = [], _cb = [], _cr = [];
    private int _yStride, _cStride;

    // the macroblock being decoded, the one to its left and the row above
    private int _segment;
    private Macroblock _leftMb;
    private Macroblock[] _upMb = [];
    private uint _dcMask, _acMask; // the 4x4 regions with coefficients
    private bool _predictY16;
    private byte _modeY16, _modeC8;
    private readonly byte[] _modesY4 = new byte[16];
    private readonly short[] _coeff = new short[400];

    /// <summary>
    /// The workspace of a macroblock, 26 rows of 32 (reconstruct.go draws it): luma at row 1, column 8; blue at row 18,
    /// column 8; red at row 18, column 24; the pixels above and to the left around them.
    /// </summary>
    private readonly byte[] _ybr = new byte[26 * 32];

    private struct Macroblock
    {
        /// <summary>The modes of the 4 bottom or right 4x4 luma regions, one byte each.</summary>
        public uint Modes;
        /// <summary>The bottom or right regions with coefficients: 4 bits of luma, 2 + 2 of chroma.</summary>
        public byte NonZero;
        /// <summary>1 when it used 16x16 prediction and had coefficients.</summary>
        public byte NonZeroY16;

        public readonly byte Mode(int i) => (byte)(Modes >> 8 * i);
        public void SetMode(int i, byte mode) => Modes = Modes & ~(0xffu << 8 * i) | (uint)mode << 8 * i;
    }

    private struct Quant
    {
        public int Y1Dc, Y1Ac, Y2Dc, Y2Ac, UvDc, UvAc;
    }

    private struct FilterParam
    {
        public byte Level, InnerLevel, HighEdgeLevel;
        public bool Inner;
    }

    private void ReadFull(Span<byte> to)
    {
        if (to.Length > _left) throw WebpException.UnexpectedEof();
        input.ReadFull(to);
        _left -= to.Length;
    }

    // ---------------------------------------------------------------- the headers (decode.go, quant.go, token.go)

    public void DecodeFrameHeader()
    {
        Span<byte> b = stackalloc byte[7];
        ReadFull(b[..3]);
        _keyFrame = (b[0] & 1) == 0;
        _firstPartitionLength = b[0] >> 5 | b[1] << 3 | b[2] << 11;
        if (!_keyFrame) return;
        ReadFull(b);
        if (b[0] != 0x9d || b[1] != 0x01 || b[2] != 0x2a) throw new WebpException("vp8: invalid format");
        Width = (b[4] & 0x3f) << 8 | b[3];
        Height = (b[6] & 0x3f) << 8 | b[5];
        _mbw = (Width + 15) >> 4;
        _mbh = (Height + 15) >> 4;
    }

    private void ReadSegmentHeader()
    {
        _useSegment = _first.ReadBit(Uniform);
        if (!_useSegment) return;
        _updateMap = _first.ReadBit(Uniform);
        if (_first.ReadBit(Uniform))
        {
            _relativeDelta = !_first.ReadBit(Uniform);
            for (var i = 0; i < Segments; i++) _segmentQuantizer[i] = (sbyte)_first.ReadOptionalInt(7);
            for (var i = 0; i < Segments; i++) _segmentStrength[i] = (sbyte)_first.ReadOptionalInt(6);
        }
        if (!_updateMap) return;
        for (var i = 0; i < _segmentProb.Length; i++) _segmentProb[i] = _first.ReadBit(Uniform) ? (byte)_first.ReadUint(Uniform, 8) : (byte)0xff;
    }

    private void ReadFilterHeader()
    {
        _simpleFilter = _first.ReadBit(Uniform);
        _filterLevel = (sbyte)_first.ReadUint(Uniform, 6);
        _sharpness = (int)_first.ReadUint(Uniform, 3);
        _useLfDelta = _first.ReadBit(Uniform);
        if (_useLfDelta && _first.ReadBit(Uniform))
        {
            for (var i = 0; i < 4; i++) _refLfDelta[i] = (sbyte)_first.ReadOptionalInt(6);
            for (var i = 0; i < 4; i++) _modeLfDelta[i] = (sbyte)_first.ReadOptionalInt(6);
        }
        if (_filterLevel != 0) ComputeFilterParams();
    }

    private void ComputeFilterParams()
    {
        for (var i = 0; i < Segments; i++)
        {
            var baseLevel = _filterLevel;
            if (_useSegment)
            {
                baseLevel = _segmentStrength[i];
                if (_relativeDelta) baseLevel = (sbyte)(baseLevel + _filterLevel);
            }
            for (var j = 0; j < 2; j++)
            {
                ref var p = ref _filterParams[2 * i + j];
                p.Inner = j != 0;
                var level = baseLevel;
                if (_useLfDelta)
                {
                    level = (sbyte)(level + _refLfDelta[0]);
                    if (j != 0) level = (sbyte)(level + _modeLfDelta[0]);
                }
                if (level <= 0)
                {
                    p.Level = 0;
                    continue;
                }
                if (level > 63) level = 63;
                int inner = level;
                if (_sharpness > 0)
                {
                    inner >>= _sharpness > 4 ? 2 : 1;
                    inner = Math.Min(inner, 9 - _sharpness);
                }
                inner = Math.Max(inner, 1);
                p.InnerLevel = (byte)inner;
                p.Level = (byte)(2 * level + inner);
                p.HighEdgeLevel = level < 15 ? (byte)0 : level < 40 ? (byte)1 : (byte)2; // of a key frame
            }
        }
    }

    private void ReadOtherPartitions()
    {
        var count = 1 << (int)_first.ReadUint(Uniform, 2);
        // the last one's length is what the others leave
        var n = 3 * (count - 1);
        var last = _left - n;
        if (last < 0) throw WebpException.UnexpectedEof();
        var lengths = new int[count];
        if (n > 0)
        {
            var buf = new byte[n];
            ReadFull(buf);
            for (var i = 0; i < count - 1; i++)
            {
                lengths[i] = buf[3 * i] | buf[3 * i + 1] << 8 | buf[3 * i + 2] << 16;
                if (lengths[i] > last) throw WebpException.UnexpectedEof();
                last -= lengths[i];
            }
        }
        if (last >= 1 << 24) throw new WebpException("vp8: too much data to decode");
        lengths[count - 1] = last;
        _others = new Partition[count];
        var data = new byte[_left];
        ReadFull(data);
        for (int i = 0, from = 0; i < count; from += lengths[i++]) _others[i] = new Partition(data.AsMemory(from, lengths[i]));
    }

    private void ReadQuant()
    {
        var baseQ = (int)_first.ReadUint(Uniform, 7);
        int y1Dc = _first.ReadOptionalInt(4), y2Dc = _first.ReadOptionalInt(4), y2Ac = _first.ReadOptionalInt(4);
        int uvDc = _first.ReadOptionalInt(4), uvAc = _first.ReadOptionalInt(4);
        for (var i = 0; i < Segments; i++)
        {
            var q = !_useSegment ? baseQ : _relativeDelta ? baseQ + _segmentQuantizer[i] : _segmentQuantizer[i];
            _quant[i] = new Quant
            {
                Y1Dc = T.DequantDc[Math.Clamp(q + y1Dc, 0, 127)],
                Y1Ac = T.DequantAc[Math.Clamp(q, 0, 127)],
                Y2Dc = T.DequantDc[Math.Clamp(q + y2Dc, 0, 127)] * 2,
                Y2Ac = Math.Max(T.DequantAc[Math.Clamp(q + y2Ac, 0, 127)] * 155 / 100, 8),
                UvDc = T.DequantDc[Math.Clamp(q + uvDc, 0, 117)], // 117 isn't a typo: the specification stops at 132, its value
                UvAc = T.DequantAc[Math.Clamp(q + uvAc, 0, 127)],
            };
        }
    }

    private void ReadOtherHeaders()
    {
        var first = new byte[_firstPartitionLength];
        ReadFull(first);
        _first = new Partition(first);
        if (_keyFrame)
        {
            _first.ReadBit(Uniform); // the colour space
            _first.ReadBit(Uniform); // clamping
        }
        ReadSegmentHeader();
        ReadFilterHeader();
        ReadOtherPartitions();
        ReadQuant();
        if (!_keyFrame) throw new WebpException("vp8: Golden / AltRef frames are not implemented");
        _first.ReadBit(Uniform); // refreshLastFrameBuffer, for video
        var update = T.TokenProbUpdateProb;
        for (var i = 0; i < update.Length; i++) if (_first.ReadBit(update[i])) _tokenProb[i] = (byte)_first.ReadUint(Uniform, 8);
        _useSkipProb = _first.ReadBit(Uniform);
        if (_useSkipProb) _skipProb = (byte)_first.ReadUint(Uniform, 8);
        if (_first.UnexpectedEof) throw WebpException.UnexpectedEof();
    }

    public void DecodeFrame()
    {
        _yStride = 16 * _mbw;
        _cStride = 8 * _mbw;
        _y = new byte[checked(_yStride * 16 * _mbh)];
        _cb = new byte[_cStride * 8 * _mbh];
        _cr = new byte[_cStride * 8 * _mbh];
        _macroblockFilter = new FilterParam[_mbw * _mbh];
        _upMb = new Macroblock[_mbw];
        ReadOtherHeaders();
        for (var mby = 0; mby < _mbh; mby++)
        {
            _leftMb = default;
            for (var mbx = 0; mbx < _mbw; mbx++)
            {
                var skip = Reconstruct(mbx, mby);
                var filter = _filterParams[2 * _segment + (_predictY16 ? 0 : 1)];
                filter.Inner |= !skip;
                _macroblockFilter[_mbw * mby + mbx] = filter;
            }
        }
        if (_first.UnexpectedEof || Array.Exists(_others, p => p.UnexpectedEof)) throw WebpException.UnexpectedEof();
        // a level of 0 in the frame header means no filter at all, whatever the segments say
        if (_filterLevel == 0) return;
        if (_simpleFilter) SimpleFilter();
        else NormalFilter();
    }

    // ---------------------------------------------------------------- the predictor modes (pred.go)

    private void ReadModeY16(int mbx)
    {
        _modeY16 = !_first.ReadBit(156) ? !_first.ReadBit(163) ? Dc : Ve : !_first.ReadBit(128) ? He : Tm;
        _upMb[mbx].Modes = _leftMb.Modes = _modeY16 * 0x01010101u;
    }

    private void ReadModeC8() =>
        _modeC8 = !_first.ReadBit(142) ? Dc : !_first.ReadBit(114) ? Ve : !_first.ReadBit(183) ? He : Tm;

    private void ReadModesY4(int mbx)
    {
        for (var j = 0; j < 4; j++)
        {
            var mode = _leftMb.Mode(j);
            for (var i = 0; i < 4; i++)
            {
                var prob = T.PredProb.Slice(90 * _upMb[mbx].Mode(i) + 9 * mode, 9);
                mode = !_first.ReadBit(prob[0]) ? Dc
                    : !_first.ReadBit(prob[1]) ? Tm
                    : !_first.ReadBit(prob[2]) ? Ve
                    : !_first.ReadBit(prob[3]) ? !_first.ReadBit(prob[4]) ? He : !_first.ReadBit(prob[5]) ? Rd : Vr
                    : !_first.ReadBit(prob[6]) ? Ld
                    : !_first.ReadBit(prob[7]) ? Vl
                    : !_first.ReadBit(prob[8]) ? Hd : Hu;
                _modesY4[4 * j + i] = mode;
                _upMb[mbx].SetMode(i, mode);
            }
            _leftMb.SetMode(j, mode);
        }
    }

    // ---------------------------------------------------------------- the residuals (reconstruct.go)

    /// <summary>A 4x4 region's coefficients; 1 when there are any.</summary>
    private int ReadResiduals4(Partition r, int plane, int context, int dc, int ac, bool skipFirst, int at)
    {
        ReadOnlySpan<byte> prob = _tokenProb.AsSpan(plane * 264, 264), bands = T.Bands;
        var n = skipFirst ? 1 : 0;
        var p = prob.Slice(33 * bands[n] + 11 * context, 11);
        if (!r.ReadBit(p[0])) return 0;
        while (n != 16)
        {
            n++;
            if (!r.ReadBit(p[1]))
            {
                p = prob.Slice(33 * bands[n], 11);
                continue;
            }
            int v;
            if (!r.ReadBit(p[2]))
            {
                v = 1;
                p = prob.Slice(33 * bands[n] + 11, 11);
            }
            else
            {
                if (!r.ReadBit(p[3])) v = !r.ReadBit(p[4]) ? 2 : 3 + (int)r.ReadUint(p[5], 1);
                else if (!r.ReadBit(p[6]))
                {
                    if (!r.ReadBit(p[7])) v = 5 + (int)r.ReadUint(159, 1);
                    else
                    {
                        v = 7 + 2 * (int)r.ReadUint(165, 1);
                        v += (int)r.ReadUint(145, 1);
                    }
                }
                else
                {
                    var b1 = (int)r.ReadUint(p[8], 1);
                    var category = 2 * b1 + (int)r.ReadUint(p[9 + b1], 1);
                    v = 0;
                    var extra = T.Cat3456.Slice(12 * category, 12);
                    for (var i = 0; extra[i] != 0; i++) v = 2 * v + (int)r.ReadUint(extra[i], 1);
                    v += 3 + (8 << category);
                }
                p = prob.Slice(33 * bands[n] + 22, 11);
            }
            var z = T.Zigzag[n - 1];
            var c = v * (z > 0 ? ac : dc);
            _coeff[at + z] = (short)(r.ReadBit(Uniform) ? -c : c);
            if (n == 16 || !r.ReadBit(p[0])) return 1;
        }
        return 1;
    }

    /// <summary>A macroblock's coefficients; true when it has none, so its inner edges need no filter.</summary>
    private bool ReadResiduals(int mbx, int mby)
    {
        var r = _others[mby & (_others.Length - 1)];
        ref var up = ref _upMb[mbx];
        ref var quant = ref _quant[_segment];
        var plane = Y1SansY2;
        if (_predictY16)
        {
            var nz = ReadResiduals4(r, Y2, _leftMb.NonZeroY16 + up.NonZeroY16, quant.Y2Dc, quant.Y2Ac, false, WhtCoeff);
            _leftMb.NonZeroY16 = up.NonZeroY16 = (byte)nz;
            InverseWht16();
            plane = Y1WithY2;
        }

        int left = _leftMb.NonZero, above = up.NonZero, at = 0;
        uint dcMask = 0, acMask = 0;
        for (var y = 0; y < 4; y++)
        {
            var nz = left >> y & 1;
            for (var x = 0; x < 4; x++, at += 16)
            {
                nz = ReadResiduals4(r, plane, nz + (above >> x & 1), quant.Y1Dc, quant.Y1Ac, _predictY16, at);
                above = above & ~(1 << x) | nz << x;
                acMask |= (uint)nz << 4 * y + x;
                if (_coeff[at] != 0) dcMask |= 1u << 4 * y + x;
            }
            left = left & ~(1 << y) | nz << y;
        }
        for (var c = 0; c < 4; c += 2)
        for (var y = 0; y < 2; y++)
        {
            var nz = left >> 4 + y + c & 1;
            for (var x = 0; x < 2; x++, at += 16)
            {
                nz = ReadResiduals4(r, Uv, nz + (above >> 4 + x + c & 1), quant.UvDc, quant.UvAc, false, at);
                above = above & ~(1 << 4 + x + c) | nz << 4 + x + c;
                acMask |= (uint)nz << 16 + 2 * c + 2 * y + x;
                if (_coeff[at] != 0) dcMask |= 1u << 16 + 2 * c + 2 * y + x;
            }
            left = left & ~(1 << 4 + y + c) | nz << 4 + y + c;
        }
        _leftMb.NonZero = (byte)left;
        up.NonZero = (byte)above;
        _dcMask = dcMask;
        _acMask = acMask;
        return dcMask == 0 && acMask == 0;
    }

    // ---------------------------------------------------------------- the inverse transforms (idct.go)

    private static byte Clip8(int v) => (uint)v <= 255 ? (byte)v : v < 0 ? (byte)0 : (byte)255;

    private void InverseDct4(int o, int at)
    {
        const int c1 = 85627, c2 = 35468; // 65536 * cos(pi/8) * sqrt(2) and 65536 * sin(pi/8) * sqrt(2)
        Span<int> m = stackalloc int[16];
        for (var i = 0; i < 4; i++, at++)
        {
            int a = _coeff[at] + _coeff[at + 8], b = _coeff[at] - _coeff[at + 8];
            var c = (_coeff[at + 4] * c2 >> 16) - (_coeff[at + 12] * c1 >> 16);
            var d = (_coeff[at + 4] * c1 >> 16) + (_coeff[at + 12] * c2 >> 16);
            m[4 * i] = a + d;
            m[4 * i + 1] = b + c;
            m[4 * i + 2] = b - c;
            m[4 * i + 3] = a - d;
        }
        for (var j = 0; j < 4; j++, o += 32)
        {
            int dc = m[j] + 4, a = dc + m[8 + j], b = dc - m[8 + j];
            var c = (m[4 + j] * c2 >> 16) - (m[12 + j] * c1 >> 16);
            var d = (m[4 + j] * c1 >> 16) + (m[12 + j] * c2 >> 16);
            var row = _ybr.AsSpan(o, 4);
            row[0] = Clip8(row[0] + (a + d >> 3));
            row[1] = Clip8(row[1] + (b + c >> 3));
            row[2] = Clip8(row[2] + (b - c >> 3));
            row[3] = Clip8(row[3] + (a - d >> 3));
        }
    }

    private void InverseDct4DcOnly(int o, int at)
    {
        var dc = _coeff[at] + 4 >> 3;
        for (var j = 0; j < 4; j++, o += 32)
        for (var i = 0; i < 4; i++) _ybr[o + i] = Clip8(_ybr[o + i] + dc);
    }

    private void InverseDct8(int o, int at, uint mask)
    {
        if ((_acMask & mask) != 0)
        {
            InverseDct4(o, at);
            InverseDct4(o + 4, at + 16);
            InverseDct4(o + 128, at + 32);
            InverseDct4(o + 132, at + 48);
        }
        else if ((_dcMask & mask) != 0)
        {
            InverseDct4DcOnly(o, at);
            InverseDct4DcOnly(o + 4, at + 16);
            InverseDct4DcOnly(o + 128, at + 32);
            InverseDct4DcOnly(o + 132, at + 48);
        }
    }

    private void InverseWht16()
    {
        Span<int> m = stackalloc int[16];
        for (var i = 0; i < 4; i++)
        {
            int c0 = _coeff[WhtCoeff + i], c4 = _coeff[WhtCoeff + 4 + i], c8 = _coeff[WhtCoeff + 8 + i], c12 = _coeff[WhtCoeff + 12 + i];
            int a0 = c0 + c12, a1 = c4 + c8, a2 = c4 - c8, a3 = c0 - c12;
            m[i] = a0 + a1;
            m[8 + i] = a0 - a1;
            m[4 + i] = a3 + a2;
            m[12 + i] = a3 - a2;
        }
        for (var i = 0; i < 4; i++)
        {
            var dc = m[4 * i] + 3;
            int a0 = dc + m[4 * i + 3], a1 = m[4 * i + 1] + m[4 * i + 2], a2 = m[4 * i + 1] - m[4 * i + 2], a3 = dc - m[4 * i + 3];
            _coeff[64 * i] = (short)(a0 + a1 >> 3);
            _coeff[64 * i + 16] = (short)(a3 + a2 >> 3);
            _coeff[64 * i + 32] = (short)(a0 - a1 >> 3);
            _coeff[64 * i + 48] = (short)(a3 - a2 >> 3);
        }
    }

    // ---------------------------------------------------------------- the reconstruction (reconstruct.go)

    /// <summary>The pixels around the macroblock in the workspace.</summary>
    private void PrepareWorkspace(int mbx, int mby)
    {
        for (var y = 0; y < 26; y++)
        {
            var row = _ybr.AsSpan(32 * y, 32);
            if (mbx == 0)
            {
                row[7] = 0x81;
                if (y >= 17) row[23] = 0x81;
            }
            else if (y < 17) row[7] = row[23];
            else
            {
                row[7] = row[15];
                row[23] = row[31];
            }
        }
        if (mby == 0)
        {
            _ybr.AsSpan(7, 21).Fill(0x7f);
            _ybr.AsSpan(17 * 32 + 7, 9).Fill(0x7f);
            _ybr.AsSpan(17 * 32 + 23, 9).Fill(0x7f);
        }
        else
        {
            var above = (16 * mby - 1) * _yStride + 16 * mbx;
            var aboveC = (8 * mby - 1) * _cStride + 8 * mbx;
            _y.AsSpan(above, 16).CopyTo(_ybr.AsSpan(8));
            _cb.AsSpan(aboveC, 8).CopyTo(_ybr.AsSpan(17 * 32 + 8));
            _cr.AsSpan(aboveC, 8).CopyTo(_ybr.AsSpan(17 * 32 + 24));
            if (mbx == _mbw - 1) _ybr.AsSpan(24, 4).Fill(_y[above + 15]);
            else _y.AsSpan(above + 16, 4).CopyTo(_ybr.AsSpan(24));
        }
        // the pixels above and to the right of the 4x4 regions of the last column
        for (var y = 4; y < 16; y += 4) _ybr.AsSpan(24, 4).CopyTo(_ybr.AsSpan(32 * y + 24));
    }

    /// <summary>Decodes a macroblock into the planes; true when its inner edges need no filter.</summary>
    private bool Reconstruct(int mbx, int mby)
    {
        if (_updateMap)
            _segment = !_first.ReadBit(_segmentProb[0]) ? (int)_first.ReadUint(_segmentProb[1], 1) : (int)_first.ReadUint(_segmentProb[2], 1) + 2;
        var skip = _useSkipProb && _first.ReadBit(_skipProb);
        Array.Clear(_coeff);
        PrepareWorkspace(mbx, mby);
        _predictY16 = _first.ReadBit(145);
        if (_predictY16) ReadModeY16(mbx);
        else ReadModesY4(mbx);
        ReadModeC8();
        if (!skip) skip = ReadResiduals(mbx, mby);
        else
        {
            if (_predictY16) _leftMb.NonZeroY16 = _upMb[mbx].NonZeroY16 = 0;
            _leftMb.NonZero = _upMb[mbx].NonZero = 0;
            _dcMask = _acMask = 0;
        }

        if (_predictY16) Predict(EdgeMode(mbx, mby, _modeY16), 1 * 32 + 8, 16);
        for (var n = 0; n < 16; n++)
        {
            var o = (4 * (n >> 2) + 1) * 32 + 4 * (n & 3) + 8;
            if (!_predictY16) Predict4(_modesY4[n], o);
            if ((_acMask & 1u << n) != 0) InverseDct4(o, 16 * n);
            else if ((_dcMask & 1u << n) != 0) InverseDct4DcOnly(o, 16 * n);
        }
        var mode = EdgeMode(mbx, mby, _modeC8);
        Predict(mode, 18 * 32 + 8, 8);
        InverseDct8(18 * 32 + 8, CbCoeff, 0x0f0000);
        Predict(mode, 18 * 32 + 24, 8);
        InverseDct8(18 * 32 + 24, CrCoeff, 0xf00000);

        for (var y = 0; y < 16; y++) _ybr.AsSpan((1 + y) * 32 + 8, 16).CopyTo(_y.AsSpan((16 * mby + y) * _yStride + 16 * mbx));
        for (var y = 0; y < 8; y++)
        {
            _ybr.AsSpan((18 + y) * 32 + 8, 8).CopyTo(_cb.AsSpan((8 * mby + y) * _cStride + 8 * mbx));
            _ybr.AsSpan((18 + y) * 32 + 24, 8).CopyTo(_cr.AsSpan((8 * mby + y) * _cStride + 8 * mbx));
        }
        return skip;
    }

    // ---------------------------------------------------------------- the predictors (predfunc.go)

    /// <summary>The DC mode of a macroblock in the first row or column.</summary>
    private static byte EdgeMode(int mbx, int mby, byte mode) =>
        mode != Dc ? mode : mbx == 0 ? mby == 0 ? DcTopLeft : DcLeft : mby == 0 ? DcTop : Dc;

    /// <summary>A 16x16 or 8x8 region at <paramref name="o"/> from the pixels above it and to its left.</summary>
    private void Predict(byte mode, int o, int size)
    {
        var b = _ybr;
        switch (mode)
        {
            case Tm:
                for (var j = 0; j < size; j++)
                {
                    var delta = b[o + 32 * j - 1] - b[o - 33];
                    for (var i = 0; i < size; i++) b[o + 32 * j + i] = Clip8(delta + b[o - 32 + i]);
                }
                return;
            case Ve:
                for (var j = 0; j < size; j++) b.AsSpan(o - 32, size).CopyTo(b.AsSpan(o + 32 * j));
                return;
            case He:
                for (var j = 0; j < size; j++) b.AsSpan(o + 32 * j, size).Fill(b[o + 32 * j - 1]);
                return;
        }
        // DC: the average of the edges there are (DcTop has no row above, DcLeft no column to the left)
        int above = 0, left = 0;
        for (var i = 0; i < size; i++)
        {
            above += b[o - 32 + i];
            left += b[o + 32 * i - 1];
        }
        var average = mode switch
        {
            Dc => (above + left + size) / (2 * size),
            DcTop => (left + size / 2) / size,
            DcLeft => (above + size / 2) / size,
            _ => 0x80,
        };
        for (var j = 0; j < size; j++) b.AsSpan(o + 32 * j, size).Fill((byte)average);
    }

    private static int Avg2(int a, int b) => (a + b + 1) / 2;
    private static int Avg3(int a, int b, int c) => (a + 2 * b + c + 2) / 4;

    /// <summary>
    /// A 4x4 region. The pixels around it, as predfunc.go names them: a b c d e f g h above (a to the left of the region,
    /// f g h to its right), p q r s to its left.
    /// </summary>
    private void Predict4(byte mode, int o)
    {
        var y = _ybr;
        int a = y[o - 33], b = y[o - 32], c = y[o - 31], d = y[o - 30], e = y[o - 29], f = y[o - 28], g = y[o - 27], h = y[o - 26];
        int p = y[o - 1], q = y[o + 31], r = y[o + 63], s = y[o + 95];
        switch (mode)
        {
            case Dc:
                var average = (b + c + d + e + p + q + r + s + 4) / 8;
                for (var j = 0; j < 4; j++) y.AsSpan(o + 32 * j, 4).Fill((byte)average);
                break;
            case Tm:
                for (var j = 0; j < 4; j++)
                {
                    var delta = y[o + 32 * j - 1] - a;
                    for (var i = 0; i < 4; i++) y[o + 32 * j + i] = Clip8(delta + y[o - 32 + i]);
                }
                break;
            case Ve:
                for (var j = 0; j < 4; j++) Row(j, Avg3(a, b, c), Avg3(b, c, d), Avg3(c, d, e), Avg3(d, e, f));
                break;
            case He:
                Row(0, Avg3(a, p, q), Avg3(a, p, q), Avg3(a, p, q), Avg3(a, p, q));
                Row(1, Avg3(r, q, p), Avg3(r, q, p), Avg3(r, q, p), Avg3(r, q, p));
                Row(2, Avg3(s, r, q), Avg3(s, r, q), Avg3(s, r, q), Avg3(s, r, q));
                Row(3, Avg3(s, s, r), Avg3(s, s, r), Avg3(s, s, r), Avg3(s, s, r));
                break;
            case Rd:
            {
                int srq = Avg3(s, r, q), rqp = Avg3(r, q, p), qpa = Avg3(q, p, a), pab = Avg3(p, a, b), abc = Avg3(a, b, c), bcd = Avg3(b, c, d), cde = Avg3(c, d, e);
                Row(0, pab, abc, bcd, cde);
                Row(1, qpa, pab, abc, bcd);
                Row(2, rqp, qpa, pab, abc);
                Row(3, srq, rqp, qpa, pab);
                break;
            }
            case Vr:
            {
                int ab = Avg2(a, b), bc = Avg2(b, c), cd = Avg2(c, d), de = Avg2(d, e);
                int rqp = Avg3(r, q, p), qpa = Avg3(q, p, a), pab = Avg3(p, a, b), abc = Avg3(a, b, c), bcd = Avg3(b, c, d), cde = Avg3(c, d, e);
                Row(0, ab, bc, cd, de);
                Row(1, pab, abc, bcd, cde);
                Row(2, qpa, ab, bc, cd);
                Row(3, rqp, pab, abc, bcd);
                break;
            }
            case Ld: // the row above from here on: b c d e f g h and the pixel after h
            {
                int i = y[o - 25];
                int bcd = Avg3(b, c, d), cde = Avg3(c, d, e), def = Avg3(d, e, f), efg = Avg3(e, f, g), fgh = Avg3(f, g, h), ghi = Avg3(g, h, i), hii = Avg3(h, i, i);
                Row(0, bcd, cde, def, efg);
                Row(1, cde, def, efg, fgh);
                Row(2, def, efg, fgh, ghi);
                Row(3, efg, fgh, ghi, hii);
                break;
            }
            case Vl:
            {
                int i = y[o - 25];
                int bc = Avg2(b, c), cd = Avg2(c, d), de = Avg2(d, e), ef = Avg2(e, f);
                int bcd = Avg3(b, c, d), cde = Avg3(c, d, e), def = Avg3(d, e, f), efg = Avg3(e, f, g), fgh = Avg3(f, g, h), ghi = Avg3(g, h, i);
                Row(0, bc, cd, de, ef);
                Row(1, bcd, cde, def, efg);
                Row(2, cd, de, ef, fgh);
                Row(3, cde, def, efg, ghi);
                break;
            }
            case Hd:
            {
                int sr = Avg2(s, r), rq = Avg2(r, q), qp = Avg2(q, p), pa = Avg2(p, a);
                int srq = Avg3(s, r, q), rqp = Avg3(r, q, p), qpa = Avg3(q, p, a), pab = Avg3(p, a, b), abc = Avg3(a, b, c), bcd = Avg3(b, c, d);
                Row(0, pa, pab, abc, bcd);
                Row(1, qp, qpa, pa, pab);
                Row(2, rq, rqp, qp, qpa);
                Row(3, sr, srq, rq, rqp);
                break;
            }
            case Hu:
            {
                int pq = Avg2(p, q), qr = Avg2(q, r), rs = Avg2(r, s), pqr = Avg3(p, q, r), qrs = Avg3(q, r, s), rss = Avg3(r, s, s);
                Row(0, pq, pqr, qr, qrs);
                Row(1, qr, qrs, rs, rss);
                Row(2, rs, rss, s, s);
                Row(3, s, s, s, s);
                break;
            }
        }

        void Row(int j, int v0, int v1, int v2, int v3)
        {
            var row = y.AsSpan(o + 32 * j, 4);
            row[0] = (byte)v0;
            row[1] = (byte)v1;
            row[2] = (byte)v2;
            row[3] = (byte)v3;
        }
    }

    // ---------------------------------------------------------------- the loop filters (filter.go)

    private static int Clamp15(int v) => Math.Clamp(v, -16, 15);
    private static int Clamp127(int v) => Math.Clamp(v, -128, 127);

    /// <summary>Smooths the 2 pixels at an edge, 16 times along it.</summary>
    private static void Filter2(byte[] pix, int level, int at, int along, int across)
    {
        for (var n = 16; n > 0; n--, at += along)
        {
            int p1 = pix[at - 2 * across], p0 = pix[at - across], q0 = pix[at], q1 = pix[at + across];
            if ((Math.Abs(p0 - q0) << 1) + (Math.Abs(p1 - q1) >> 1) > level) continue;
            var a = 3 * (q0 - p0) + Clamp127(p1 - q1);
            pix[at - across] = Clip8(p0 + Clamp15(a + 3 >> 3));
            pix[at] = Clip8(q0 - Clamp15(a + 4 >> 3));
        }
    }

    /// <summary>Smooths 2, 4 or 6 pixels at an edge, <paramref name="n"/> times along it.</summary>
    private static void Filter246(byte[] pix, int n, int level, int inner, int high, int at, int along, int across, bool fourNotSix)
    {
        for (; n > 0; n--, at += along)
        {
            int p3 = pix[at - 4 * across], p2 = pix[at - 3 * across], p1 = pix[at - 2 * across], p0 = pix[at - across];
            int q0 = pix[at], q1 = pix[at + across], q2 = pix[at + 2 * across], q3 = pix[at + 3 * across];
            if ((Math.Abs(p0 - q0) << 1) + (Math.Abs(p1 - q1) >> 1) > level) continue;
            if (Math.Abs(p3 - p2) > inner || Math.Abs(p2 - p1) > inner || Math.Abs(p1 - p0) > inner
                || Math.Abs(q1 - q0) > inner || Math.Abs(q2 - q1) > inner || Math.Abs(q3 - q2) > inner) continue;
            if (Math.Abs(p1 - p0) > high || Math.Abs(q1 - q0) > high)
            {
                var a = 3 * (q0 - p0) + Clamp127(p1 - q1);
                pix[at - across] = Clip8(p0 + Clamp15(a + 3 >> 3));
                pix[at] = Clip8(q0 - Clamp15(a + 4 >> 3));
            }
            else if (fourNotSix)
            {
                var a = 3 * (q0 - p0);
                int a1 = Clamp15(a + 4 >> 3), a2 = Clamp15(a + 3 >> 3), a3 = a1 + 1 >> 1;
                pix[at - 2 * across] = Clip8(p1 + a3);
                pix[at - across] = Clip8(p0 + a2);
                pix[at] = Clip8(q0 - a1);
                pix[at + across] = Clip8(q1 - a3);
            }
            else
            {
                var a = Clamp127(3 * (q0 - p0) + Clamp127(p1 - q1));
                int a1 = 27 * a + 63 >> 7, a2 = 18 * a + 63 >> 7, a3 = 9 * a + 63 >> 7;
                pix[at - 3 * across] = Clip8(p2 + a3);
                pix[at - 2 * across] = Clip8(p1 + a2);
                pix[at - across] = Clip8(p0 + a1);
                pix[at] = Clip8(q0 - a1);
                pix[at + across] = Clip8(q1 - a2);
                pix[at + 2 * across] = Clip8(q2 - a3);
            }
        }
    }

    private void SimpleFilter()
    {
        for (var mby = 0; mby < _mbh; mby++)
        for (var mbx = 0; mbx < _mbw; mbx++)
        {
            var f = _macroblockFilter[_mbw * mby + mbx];
            if (f.Level == 0) continue;
            var at = (mby * _yStride + mbx) * 16;
            if (mbx > 0) Filter2(_y, f.Level + 4, at, _yStride, 1);
            if (f.Inner) for (var i = 4; i < 16; i += 4) Filter2(_y, f.Level, at + i, _yStride, 1);
            if (mby > 0) Filter2(_y, f.Level + 4, at, 1, _yStride);
            if (f.Inner) for (var i = 4; i < 16; i += 4) Filter2(_y, f.Level, at + _yStride * i, 1, _yStride);
        }
    }

    private void NormalFilter()
    {
        for (var mby = 0; mby < _mbh; mby++)
        for (var mbx = 0; mbx < _mbw; mbx++)
        {
            var f = _macroblockFilter[_mbw * mby + mbx];
            if (f.Level == 0) continue;
            int l = f.Level, il = f.InnerLevel, hl = f.HighEdgeLevel;
            int at = (mby * _yStride + mbx) * 16, atC = (mby * _cStride + mbx) * 8;
            if (mbx > 0)
            {
                Filter246(_y, 16, l + 4, il, hl, at, _yStride, 1, false);
                Filter246(_cb, 8, l + 4, il, hl, atC, _cStride, 1, false);
                Filter246(_cr, 8, l + 4, il, hl, atC, _cStride, 1, false);
            }
            if (f.Inner)
            {
                for (var i = 4; i < 16; i += 4) Filter246(_y, 16, l, il, hl, at + i, _yStride, 1, true);
                Filter246(_cb, 8, l, il, hl, atC + 4, _cStride, 1, true);
                Filter246(_cr, 8, l, il, hl, atC + 4, _cStride, 1, true);
            }
            if (mby > 0)
            {
                Filter246(_y, 16, l + 4, il, hl, at, 1, _yStride, false);
                Filter246(_cb, 8, l + 4, il, hl, atC, 1, _cStride, false);
                Filter246(_cr, 8, l + 4, il, hl, atC, 1, _cStride, false);
            }
            if (f.Inner)
            {
                for (var i = 4; i < 16; i += 4) Filter246(_y, 16, l, il, hl, at + _yStride * i, 1, _yStride, true);
                Filter246(_cb, 8, l, il, hl, atC + _cStride * 4, 1, _cStride, true);
                Filter246(_cr, 8, l, il, hl, atC + _cStride * 4, 1, _cStride, true);
            }
        }
    }

    // ---------------------------------------------------------------- the pixels

    /// <summary>The frame as RGBA: imaging's scanner on an image.YCbCr.</summary>
    public byte[] ToRgba()
    {
        var rgba = new byte[checked(4 * Width * Height)];
        for (int y = 0, d = 0; y < Height; y++)
        for (var x = 0; x < Width; x++, d += 4)
        {
            var (r, g, b) = Convert(x, y);
            rgba[d] = Clip8(r >> 16);
            rgba[d + 1] = Clip8(g >> 16);
            rgba[d + 2] = Clip8(b >> 16);
            rgba[d + 3] = 0xff;
        }
        return rgba;
    }

    /// <summary>
    /// The frame with an alpha channel as RGBA: imaging's scanner on an image.NYCbCrA, which reads each pixel through
    /// color.RGBA, so the colours are multiplied by the alpha in 16 bits and divided by it again.
    /// </summary>
    public byte[] ToRgba(byte[] alpha, int alphaStride)
    {
        var rgba = new byte[checked(4 * Width * Height)];
        for (int y = 0, d = 0; y < Height; y++)
        for (var x = 0; x < Width; x++, d += 4)
        {
            var a = alpha[y * alphaStride + x] * 0x101u;
            if (a == 0) continue;
            var (r, g, b) = Convert(x, y);
            rgba[d] = Scale(r, a);
            rgba[d + 1] = Scale(g, a);
            rgba[d + 2] = Scale(b, a);
            rgba[d + 3] = (byte)(a >> 8);
        }
        return rgba;

        static byte Scale(int v, uint a)
        {
            var c = (uint)Math.Clamp(v >> 8, 0, 0xffff) * a / 0xffff;
            return (byte)(a == 0xffff ? c >> 8 : c * 0xffff / a >> 8);
        }
    }

    /// <summary>A pixel's colour in 16.16 fixed point, not clipped (color.YCbCrToRGB).</summary>
    private (int R, int G, int B) Convert(int x, int y)
    {
        var c = (y >> 1) * _cStride + (x >> 1);
        int yy = _y[y * _yStride + x] * 0x10101, cb = _cb[c] - 128, cr = _cr[c] - 128;
        return (yy + 91881 * cr, yy - 22554 * cb - 46802 * cr, yy + 116130 * cb);
    }

    /// <summary>Arithmetic-coded bits (partition.go).</summary>
    private sealed class Partition(ReadOnlyMemory<byte> data)
    {
        private int _at;
        private uint _rangeM1 = 254; // the range minus 1
        private uint _bits;
        private int _bitCount;

        /// <summary>Whether a read went past the end; the bits read there are 0.</summary>
        public bool UnexpectedEof { get; private set; }

        public bool ReadBit(byte prob)
        {
            if (_bitCount < 8)
            {
                if (_at >= data.Length)
                {
                    UnexpectedEof = true;
                    return false;
                }
                _bits |= (uint)data.Span[_at++] << (8 - _bitCount);
                _bitCount += 8;
            }
            var split = (_rangeM1 * prob >> 8) + 1;
            var bit = _bits >= split << 8;
            if (bit)
            {
                _rangeM1 -= split;
                _bits -= split << 8;
            }
            else _rangeM1 = split - 1;
            if (_rangeM1 < 127)
            {
                var shift = T.LutShift[(int)_rangeM1];
                _rangeM1 = T.LutRangeM1[(int)_rangeM1];
                _bits <<= shift;
                _bitCount -= shift;
            }
            return bit;
        }

        public uint ReadUint(byte prob, int n)
        {
            var u = 0u;
            while (n > 0)
            {
                n--;
                if (ReadBit(prob)) u |= 1u << n;
            }
            return u;
        }

        /// <summary>An n-bit integer with its sign, or 0 when it isn't there.</summary>
        public int ReadOptionalInt(int n)
        {
            if (!ReadBit(Uniform)) return 0;
            var u = (int)ReadUint(Uniform, n);
            return ReadBit(Uniform) ? -u : u;
        }
    }
}
