using System.Collections.Concurrent;

namespace SmrutiBase.GoRegexp;

/// <summary>
/// The parts of Go's unicode package that its regexp/syntax parser uses: the category, script and fold tables
/// (generated into GoUnicodeTables.cs, Unicode as of the Go release that built the pinned PocketBase) and SimpleFold.
/// </summary>
internal static partial class GoUnicode
{
    internal const int MaxRune = 0x10FFFF;
    private const int UpperLower = MaxRune + 1;
    private const int UpperCase = 0, LowerCase = 1;

    /// <summary>A unicode.RangeTable: its ranges as (lo, hi, stride), R16 then R32, ascending.</summary>
    internal sealed class RangeTable(int[] ranges)
    {
        public readonly int[] Ranges = ranges;
    }

    private static readonly ConcurrentDictionary<int, RangeTable> Decoded = new();

    private static RangeTable Decode((int Offset, int Count) at) => Decoded.GetOrAdd(at.Offset, _ =>
    {
        var data = RangeData;
        var pos = at.Offset;
        var ranges = new int[at.Count * 3];
        var prev = 0;
        for (var i = 0; i < at.Count; i++)
        {
            var lo = prev + Varint(data, ref pos);
            var hi = lo + Varint(data, ref pos);
            ranges[i * 3] = lo;
            ranges[i * 3 + 1] = hi;
            ranges[i * 3 + 2] = Varint(data, ref pos);
            prev = hi;
        }
        return new RangeTable(ranges);
    });

    private static int Varint(ReadOnlySpan<byte> data, ref int pos)
    {
        int n = 0, shift = 0;
        while (true)
        {
            var b = data[pos++];
            n |= (b & 0x7f) << shift;
            if ((b & 0x80) == 0) return n;
            shift += 7;
        }
    }

    internal static RangeTable? Category(string name) => Categories.TryGetValue(name, out var at) ? Decode(at) : null;

    internal static RangeTable? Script(string name) => Scripts.TryGetValue(name, out var at) ? Decode(at) : null;

    internal static RangeTable? FoldCategory(string name) => FoldCategories.TryGetValue(name, out var at) ? Decode(at) : null;

    internal static RangeTable? FoldScript(string name) => FoldScripts.TryGetValue(name, out var at) ? Decode(at) : null;

    internal static IEnumerable<string> ScriptNames => Scripts.Keys;

    /// <summary>unicode.SimpleFold: the next rune of r's case-folding orbit (r itself if it has none).</summary>
    internal static int SimpleFold(int r)
    {
        if (r < 0 || r > MaxRune) return r;
        if (r < AsciiFold.Length) return AsciiFold[r];
        var orbit = CaseOrbitData;
        int lo = 0, hi = orbit.Length / 2;
        while (lo < hi)
        {
            var m = (int)((uint)(lo + hi) >> 1);
            if (orbit[m * 2] < r) lo = m + 1;
            else hi = m;
        }
        if (lo < orbit.Length / 2 && orbit[lo * 2] == r) return orbit[lo * 2 + 1];
        // no folding given: a one- or two-rune class of r and its lower or upper case
        var cr = LookupCaseRange(r);
        if (cr < 0) return r;
        var l = ConvertCase(LowerCase, r, cr);
        return l != r ? l : ConvertCase(UpperCase, r, cr);
    }

    /// <summary>unicode.ToUpper: one code point for another, without a language's own rules.</summary>
    internal static int ToUpper(int r) =>
        r < 0x80 ? r is >= 'a' and <= 'z' ? r - 32 : r : LookupCaseRange(r) is >= 0 and var cr ? ConvertCase(UpperCase, r, cr) : r;

    /// <summary>unicode.ToLower.</summary>
    internal static int ToLower(int r) =>
        r < 0x80 ? r is >= 'A' and <= 'Z' ? r + 32 : r : LookupCaseRange(r) is >= 0 and var cr ? ConvertCase(LowerCase, r, cr) : r;

    /// <summary>
    /// unicode.IsPrint: the Latin-1 table (printable ASCII and U+00A1–U+00FF but U+00AD), then categories L, M, N, P
    /// and S.
    /// </summary>
    internal static bool IsPrint(int r)
    {
        if ((uint)r <= 0xFF) return r is >= 0x20 and <= 0x7E || r >= 0xA1 && r != 0xAD;
        foreach (var name in PrintCategories)
            if (In(Category(name)!, r)) return true;
        return false;
    }

    private static readonly string[] PrintCategories = ["L", "M", "N", "P", "S"];

    /// <summary>unicode.IsSpace: the Latin-1 spaces, then the White_Space property.</summary>
    internal static bool IsSpace(int r) => r switch
    {
        '\t' or '\n' or '\v' or '\f' or '\r' or ' ' or 0x85 or 0xA0 => true,
        0x1680 or >= 0x2000 and <= 0x200A or 0x2028 or 0x2029 or 0x202F or 0x205F or 0x3000 => true,
        _ => false,
    };

    /// <summary>unicode.Is: whether a range table holds r.</summary>
    internal static bool In(RangeTable table, int r)
    {
        var ranges = table.Ranges;
        for (var i = 0; i < ranges.Length; i += 3)
        {
            if (r < ranges[i]) return false;
            if (r <= ranges[i + 1]) return (r - ranges[i]) % ranges[i + 2] == 0;
        }
        return false;
    }

    private static int LookupCaseRange(int r)
    {
        var data = CaseRangeData;
        int lo = 0, hi = data.Length / 5;
        while (lo < hi)
        {
            var m = (int)((uint)(lo + hi) >> 1);
            if (data[m * 5] <= r && r <= data[m * 5 + 1]) return m;
            if (r < data[m * 5]) hi = m;
            else lo = m + 1;
        }
        return -1;
    }

    private static int ConvertCase(int which, int r, int cr)
    {
        var data = CaseRangeData;
        var delta = data[cr * 5 + 2 + which];
        if (delta > MaxRune)
        {
            // an Upper-Lower sequence: upper case at even offsets from its start, lower case at odd ones
            var start = data[cr * 5];
            return start + (((r - start) & ~1) | (which & 1));
        }
        return r + delta;
    }
}
