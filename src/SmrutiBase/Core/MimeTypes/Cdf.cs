// Ported from github.com/gabriel-vasile/mimetype v1.4.16 (MIT License, Copyright (c) 2018 Gabriel Vasile),
// package internal/cdf: reads the directory of a Compound File (old Office formats, MSI) to tell them apart.
using System.Buffers.Binary;

namespace SmrutiBase.MimeTypes;

internal sealed class Cdf
{
    internal enum Kind { Generic, Installer, Doc, Ppt, Xls, Msg }

    private const ulong CdfMagic = 0xE11AB1A1E011CFD0;
    private const int DirTypeUserStorage = 1, DirTypeUserStream = 2, DirTypeRootStorage = 5;
    private const int DirEntrySize = 128, MasterSatSize = 109;

    private static readonly byte[] MsiClsid = [0x84, 0x10, 0x0c, 0x00, 0x00, 0x00, 0x00, 0x00, 0xc0, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x46];

    private byte[] _data = [];
    private int _secSize, _shortSecSize;
    private uint _minStdStream;
    private int[] _satSecs = [];
    private int _satEntries;
    private int _firstSsat;
    private int[] _ssatSecs = [];
    private byte[] _dirRaw = [];
    private byte[]? _sst;
    private bool _sstBuilt;
    private int _rootStreamFirst = -1;
    private uint _rootStreamSize;
    private int _rootChild = -1;
    private readonly byte[] _rootStorageUuid = new byte[16];

    private struct DirEntry
    {
        public byte[] Name;
        public byte Typ;
        public int Left, Right, Child, StreamFirst;
        public uint Size;
    }

    public static Kind Detect(ReadOnlySpan<byte> raw)
    {
        if (raw.Length < 512) return Kind.Generic;
        var c = new Cdf();
        try
        {
            return c.Parse(raw) ? c.DetectKind() : Kind.Generic;
        }
        catch (Exception e) when (e is IndexOutOfRangeException or ArgumentOutOfRangeException)
        {
            return Kind.Generic; // a malformed file must never fail the request
        }
    }

    private static int I32(ReadOnlySpan<byte> b) => BinaryPrimitives.ReadInt32LittleEndian(b);
    private static uint U32(ReadOnlySpan<byte> b) => BinaryPrimitives.ReadUInt32LittleEndian(b);
    private static ushort U16(ReadOnlySpan<byte> b) => BinaryPrimitives.ReadUInt16LittleEndian(b);

    private bool Parse(ReadOnlySpan<byte> raw)
    {
        if (raw.Length < 512 || BinaryPrimitives.ReadUInt64LittleEndian(raw) != CdfMagic) return false;
        var secP2 = U16(raw[30..]);
        var shortP2 = U16(raw[32..]);
        if (secP2 > 20 || shortP2 > 20) return false;
        _data = raw.ToArray();
        _secSize = 1 << secP2;
        _shortSecSize = 1 << shortP2;
        _minStdStream = U32(raw[56..]);
        if (_secSize < DirEntrySize) return false;
        var firstDirSec = I32(raw[48..]);
        _firstSsat = I32(raw[60..]);
        var firstMsat = I32(raw[68..]);
        var nMsat = U32(raw[72..]);
        var masterSat = new int[MasterSatSize];
        for (var i = 0; i < MasterSatSize; i++) masterSat[i] = I32(raw[(76 + 4 * i)..]);
        BuildSat(masterSat, firstMsat, nMsat);
        BuildSsat();
        _dirRaw = ReadLong(firstDirSec, 0) ?? [];
        _rootStreamFirst = -1;
        _rootChild = -1;
        for (int i = 0, n = DirLen; i < n; i++)
        {
            var d = DirAt(i, out var uuid);
            if (d.Typ != DirTypeRootStorage) continue;
            uuid.CopyTo(_rootStorageUuid);
            _rootChild = d.Child;
            if (d.StreamFirst >= 0)
            {
                _rootStreamFirst = d.StreamFirst;
                _rootStreamSize = d.Size;
            }
            break;
        }
        return true;
    }

    private IEnumerable<DirEntry> RootChildren()
    {
        var n = DirLen;
        if (_rootChild < 0 || _rootChild >= n)
        {
            for (var i = 0; i < n; i++) yield return DirAt(i, out _);
            yield break;
        }
        var stack = new int[64];
        var sp = 1;
        stack[0] = _rootChild;
        var visited = 0;
        while (sp > 0)
        {
            sp--;
            var id = stack[sp];
            if (id < 0 || id >= n) continue;
            if (++visited > n) yield break; // cyclic sibling pointers in a malformed directory
            var d = DirAt(id, out _);
            foreach (var sib in (ReadOnlySpan<int>)[d.Left, d.Right])
                if (sib >= 0 && sp < stack.Length) stack[sp++] = sib;
            yield return d;
        }
    }

    private Kind DetectKind()
    {
        // \u0005, not \x05: C# would read \x05D as one character
        foreach (var name in (ReadOnlySpan<string>)["\u0005SummaryInformation", "\u0005DocumentSummaryInformation"])
            if (DetectFromSummary(name, out var t)) return t;
        foreach (var d in RootChildren())
            if (LookupSection(d.Name, d.Typ, out var t)) return t;
        return Kind.Generic;
    }

    private bool DetectFromSummary(string streamName, out Kind t)
    {
        t = Kind.Generic;
        if (_rootStorageUuid.AsSpan().SequenceEqual(MsiClsid))
        {
            t = Kind.Installer;
            return true;
        }
        var raw = UserStream(streamName);
        if (raw is null) return false;
        var app = SummaryAppName(raw);
        if (app is { Length: > 0 } && LookupSubstring(app, App2Type, out t)) return true;
        foreach (var d in RootChildren())
        {
            if (d.Name.Length == 0) continue;
            if (LookupSubstring(d.Name, Name2Type, out t)) return true;
        }
        t = Kind.Generic;
        return true;
    }

    private void BuildSsat()
    {
        var maxIds = _data.Length / _secSize + 1;
        var buf = new List<int>();
        for (var sid = _firstSsat; sid >= 0;)
        {
            if (sid >= _satEntries) break; // SAT is truncated
            if (!Sector(sid, out _)) break;
            buf.Add(sid);
            if (buf.Count > maxIds) break; // cyclic SAT chain
            sid = SatAt(sid);
        }
        _ssatSecs = [.. buf];
    }

    private int SsatAt(int i)
    {
        if (i < 0) return -1;
        var perSec = _secSize / 4;
        var secIdx = i / perSec;
        if (secIdx >= _ssatSecs.Length) return -1;
        if (!Sector(_ssatSecs[secIdx], out var buf)) return -1;
        var entryIdx = i % perSec;
        if (entryIdx >= buf.Length / 4) return -1;
        return I32(buf[(4 * entryIdx)..]);
    }

    private byte[]? ShortStream()
    {
        if (!_sstBuilt)
        {
            _sstBuilt = true;
            if (_rootStreamFirst >= 0) _sst = ReadLong(_rootStreamFirst, _rootStreamSize);
        }
        return _sst;
    }

    private int SatAt(int i)
    {
        var perSec = _secSize / 4;
        var secIdx = i / perSec;
        var entryIdx = i % perSec;
        var secId = _satSecs[secIdx];
        var off = (long)_secSize * (1 + (long)secId) + 4 * entryIdx;
        return I32(_data.AsSpan((int)off));
    }

    private bool Sector(int secid, out ReadOnlySpan<byte> sector)
    {
        sector = default;
        if (secid < 0) return false;
        var off = (long)_secSize * (1 + (long)secid);
        if (off >= _data.Length) return false;
        var end = Math.Min(off + _secSize, _data.Length);
        if (end - off < 4) return false;
        sector = _data.AsSpan((int)off, (int)(end - off));
        return true;
    }

    private void BuildSat(int[] masterSat, int firstMsat, uint nMsat)
    {
        if (firstMsat < 0 || nMsat == 0)
        {
            _satSecs = masterSat;
            _satEntries = ComputeSatLen();
            return;
        }
        var maxIds = _data.Length / _secSize + 1;
        var buf = new List<int>();
        foreach (var id in masterSat)
        {
            if (id < 0) break;
            buf.Add(id);
        }
        var perSec = _secSize / 4 - 1;
        var mid = firstMsat;
        for (var j = 0u; j < nMsat && mid >= 0; j++)
        {
            if (!Sector(mid, out var msa)) break;
            var msaLen = msa.Length / 4;
            var stop = false;
            for (var k = 0; k < perSec; k++)
            {
                if (k >= msaLen || I32(msa[(4 * k)..]) < 0) { stop = true; break; }
                buf.Add(I32(msa[(4 * k)..]));
                if (buf.Count > maxIds) { stop = true; break; } // cyclic MSAT chain
            }
            if (stop || perSec >= msaLen) break;
            mid = I32(msa[(4 * perSec)..]);
        }
        _satSecs = [.. buf];
        _satEntries = ComputeSatLen();
    }

    private int ComputeSatLen()
    {
        var perSec = _secSize / 4;
        var total = 0;
        foreach (var sec in _satSecs)
        {
            if (sec < 0) break;
            var off = (long)_secSize * (1 + (long)sec);
            if (off >= _data.Length) break;
            var avail = _data.Length - off;
            if (avail >= _secSize)
            {
                total += perSec;
                continue;
            }
            total += (int)(avail / 4);
            break;
        }
        return total;
    }

    /// <summary>null stands for Go's nil slice (the chain starts past the end of the data).</summary>
    private byte[]? ReadLong(int sid, uint length)
    {
        if (sid >= 0)
        {
            var maxSec = _data.Length / _secSize + 1;
            int n = 0, s = sid;
            var contiguous = true;
            while (s >= 0)
            {
                if (s >= _satEntries) break; // SAT truncated; what remains is still contiguous
                n++;
                if (n > maxSec)
                {
                    contiguous = false;
                    break;
                }
                var next = SatAt(s);
                if (next >= 0 && next != (long)s + 1)
                {
                    contiguous = false;
                    break;
                }
                s = next;
            }
            if (contiguous)
            {
                var off64 = (long)_secSize * (1 + (long)sid);
                if (off64 >= _data.Length) return null;
                var end64 = Math.Min(off64 + (long)n * _secSize, _data.Length);
                var outSpan = _data.AsSpan((int)off64, (int)(end64 - off64));
                if (length > 0 && length < outSpan.Length) outSpan = outSpan[..(int)length];
                return outSpan.ToArray();
            }
        }
        var maxBytes = _data.Length;
        var result = new List<byte>(_secSize);
        while (sid >= 0)
        {
            if (sid >= _satEntries) break;
            if (!Sector(sid, out var buf)) break;
            result.AddRange(buf);
            if (result.Count >= maxBytes) break; // cyclic SAT
            sid = SatAt(sid);
        }
        if (length > 0 && length < result.Count) result.RemoveRange((int)length, result.Count - (int)length);
        return [.. result];
    }

    private byte[]? ReadShort(int sid, uint length)
    {
        var sst = ShortStream();
        if (sst is null) return null;
        var result = new List<byte>(_shortSecSize);
        while (sid >= 0)
        {
            var off64 = (long)sid * _shortSecSize;
            if (off64 + _shortSecSize > sst.Length) break;
            result.AddRange(sst.AsSpan((int)off64, _shortSecSize));
            if (length > 0 && result.Count >= length) break;
            if (result.Count >= sst.Length) break; // cyclic SSAT
            sid = SsatAt(sid);
        }
        if (length > 0 && length < result.Count) result.RemoveRange((int)length, result.Count - (int)length);
        return [.. result];
    }

    private byte[]? ReadChain(int sid, uint length) =>
        length < _minStdStream && _rootStreamFirst >= 0 ? ReadShort(sid, length) : ReadLong(sid, length);

    private int DirLen => _dirRaw.Length / DirEntrySize;

    private DirEntry DirAt(int i, out ReadOnlySpan<byte> storageUuid)
    {
        ReadOnlySpan<byte> raw = _dirRaw.AsSpan(i * DirEntrySize);
        var nameLen = Math.Min((int)U16(raw[64..]), 64);
        Span<byte> name = stackalloc byte[32];
        var k = 0;
        for (var j = 0; j < nameLen / 2; j++)
        {
            byte lo = raw[2 * j], hi = raw[2 * j + 1];
            if (lo == 0 && hi == 0) break;
            name[k++] = lo;
        }
        storageUuid = raw[80..96];
        return new DirEntry
        {
            Name = name[..k].ToArray(),
            Typ = raw[66],
            Left = I32(raw[68..]),
            Right = I32(raw[72..]),
            Child = I32(raw[76..]),
            StreamFirst = I32(raw[116..]),
            Size = U32(raw[120..]),
        };
    }

    private byte[]? UserStream(string name)
    {
        foreach (var d in RootChildren())
        {
            if (d.Typ == DirTypeUserStream && Latin1Equals(d.Name, name)) return ReadChain(d.StreamFirst, d.Size);
        }
        return null;
    }

    private static bool Latin1Equals(byte[] b, string s)
    {
        if (b.Length != s.Length) return false;
        for (var i = 0; i < b.Length; i++) if (b[i] != s[i]) return false;
        return true;
    }

    private const uint PropIdNameOfApplication = 0x12, TypeMask = 0x0fff, TypeVector = 0x1000, TypeStringAscii = 0x1e, TypeStringWide = 0x1f;
    private const int SectionDeclOffset = 0x1c;

    private static byte[]? SummaryAppName(byte[] stream)
    {
        if (stream.Length < SectionDeclOffset + 20) return null;
        var sdOff = U32(stream.AsSpan(SectionDeclOffset + 16));
        if ((ulong)sdOff + 8 > (ulong)stream.Length) return null;
        ReadOnlySpan<byte> section = stream.AsSpan((int)sdOff);
        var shLen = U32(section);
        var nProps = U32(section[4..]);
        if (shLen > section.Length || nProps > 1 << 16 || 8 + 8 * nProps > shLen) return null;
        for (var i = 0u; i < nProps; i++)
        {
            var b = (int)(8 + 8 * i);
            if (U32(section[b..]) != PropIdNameOfApplication) continue;
            var off = U32(section[(b + 4)..]);
            if ((ulong)off + 8 > shLen) return null;
            var typ = U32(section[(int)off..]);
            if ((typ & TypeVector) != 0) return null;
            int step;
            switch (typ & TypeMask)
            {
                case TypeStringAscii: step = 1; break;
                case TypeStringWide: step = 2; break;
                default: return null;
            }
            var slen = U32(section[((int)off + 4)..]);
            var start = (ulong)off + 8;
            var end = start + (ulong)slen * (ulong)step;
            if (end > shLen) return null;
            return PrintableLowBytes(section[(int)start..(int)end], step);
        }
        return null;
    }

    private static byte[] PrintableLowBytes(ReadOnlySpan<byte> b, int step)
    {
        var result = new List<byte>(b.Length / step);
        for (var i = 0; i + step <= b.Length; i += step)
        {
            var c = b[i];
            if (c == 0) break;
            if (c is >= 0x20 and < 0x7f) result.Add(c);
        }
        return [.. result];
    }

    private static readonly (byte[] Needle, Kind Typ)[] App2Type =
    [
        ("WORD"u8.ToArray(), Kind.Doc), ("EXCEL"u8.ToArray(), Kind.Xls), ("POWERPOINT"u8.ToArray(), Kind.Ppt),
        ("ADVANCED INSTALLER"u8.ToArray(), Kind.Installer), ("INSTALLSHIELD"u8.ToArray(), Kind.Installer),
        ("MICROSOFT PATCH COMPILER"u8.ToArray(), Kind.Installer), ("NANT"u8.ToArray(), Kind.Installer),
        ("WINDOWS INSTALLER"u8.ToArray(), Kind.Installer),
    ];

    private static readonly (byte[] Needle, Kind Typ)[] Name2Type =
    [
        ("BOOK"u8.ToArray(), Kind.Xls), ("WORKBOOK"u8.ToArray(), Kind.Xls), ("WORDDOCUMENT"u8.ToArray(), Kind.Doc),
        ("POWERPOINT"u8.ToArray(), Kind.Ppt), ("DIGITALSIGNATURE"u8.ToArray(), Kind.Installer),
    ];

    private static bool LookupSubstring(byte[] v, (byte[] Needle, Kind Typ)[] table, out Kind t)
    {
        foreach (var (needle, typ) in table)
        {
            if (Scan.Search(v, needle, Scan.IgnoreCase).Index != -1)
            {
                t = typ;
                return true;
            }
        }
        t = Kind.Generic;
        return false;
    }

    private static readonly (string Name, byte Typ, Kind Cdf)[] SectionTypes =
    [
        ("Book", DirTypeUserStream, Kind.Xls), ("Workbook", DirTypeUserStream, Kind.Xls), ("WordDocument", DirTypeUserStream, Kind.Doc),
        ("PowerPoint Document", DirTypeUserStream, Kind.Ppt), ("__properties_version1.0", DirTypeUserStream, Kind.Msg),
        ("__recip_version1.0_#00000000", DirTypeUserStorage, Kind.Msg),
    ];

    private static bool LookupSection(byte[] name, byte typ, out Kind t)
    {
        foreach (var s in SectionTypes)
        {
            if (s.Typ == typ && Latin1Equals(name, s.Name))
            {
                t = s.Cdf;
                return true;
            }
        }
        t = Kind.Generic;
        return false;
    }
}
