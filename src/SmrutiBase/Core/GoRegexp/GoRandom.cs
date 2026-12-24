using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Text;

namespace SmrutiBase.GoRegexp;

/// <summary>
/// PocketBase's security.RandomStringByRegex: a random string for a text field's autogenerate pattern, made by walking
/// Go's parse tree of the pattern (the ported parser), with crypto-random choices. The trees are cached by pattern, as
/// every record create generates its id this way.
/// </summary>
internal static class GoRandom
{
    private const int DefaultMaxRepeat = 6, CacheLimit = 1000;
    private static readonly int[] AnyCharNotNLPairs = ['A', 'Z', 'a', 'z', '0', '9'];
    private static readonly ConcurrentDictionary<(string Pattern, ParseFlags Flags), object> Trees = new();

    /// <summary>Throws GoRegexpException for a pattern Go can't parse, InvalidOperationException (Go's text) for one
    /// with an operator the generator doesn't support (anchors, word boundaries, empty matches).</summary>
    public static string StringByRegex(string pattern) => StringByRegex(pattern, ParseFlags.Perl);

    /// <summary>The same with Go's parse flags (JavaScript's <c>$security.randomStringByRegex(pattern, ...flags)</c>: the
    /// flags given are ORed, none means Perl).</summary>
    public static string StringByRegex(string pattern, ParseFlags flags)
    {
        var tree = Parse(pattern, flags);
        var sb = new StringBuilder();
        var rng = new Rng();
        Write(tree, sb, ref rng);
        return sb.ToString();
    }

    /// <summary>The generated string, or "" when it can't be made (as PocketBase ignores that error in its setter).</summary>
    public static string TryStringByRegex(string pattern)
    {
        try
        {
            return StringByRegex(pattern);
        }
        catch (Exception ex) when (ex is GoRegexpException or InvalidOperationException)
        {
            return "";
        }
    }

    private static Regexp Parse(string pattern, ParseFlags flags)
    {
        if (!Trees.TryGetValue((pattern, flags), out var cached))
        {
            try
            {
                cached = GoRegexpParser.Parse(pattern, flags);
            }
            catch (GoRegexpException ex)
            {
                cached = ex;
            }
            if (Trees.Count >= CacheLimit) Trees.Clear();
            Trees[(pattern, flags)] = cached;
        }
        // a cached exception is thrown again with Go's same text
        return cached as Regexp ?? throw new GoRegexpException(((GoRegexpException)cached).Code, ((GoRegexpException)cached).Expr);
    }

    private static void Write(Regexp r, StringBuilder sb, ref Rng rng)
    {
        switch (r.Op)
        {
            case Op.CharClass:
                AppendRune(sb, RuneFromPairs(r.Rune, ref rng));
                return;
            case Op.AnyChar or Op.AnyCharNotNL:
                AppendRune(sb, RuneFromPairs(AnyCharNotNLPairs, ref rng));
                return;
            case Op.Alternate:
                Write(r.Sub[rng.Int(r.Sub.Count)], sb, ref rng);
                return;
            case Op.Concat:
                foreach (var sub in r.Sub) Write(sub, sb, ref rng);
                return;
            case Op.Repeat:
                Repeat(r.Sub[0], sb, r.Min, r.Max, ref rng);
                return;
            case Op.Quest:
                Repeat(r.Sub[0], sb, 0, 1, ref rng);
                return;
            case Op.Plus:
                Repeat(r.Sub[0], sb, 1, -1, ref rng);
                return;
            case Op.Star:
                Repeat(r.Sub[0], sb, 0, -1, ref rng);
                return;
            case Op.Capture:
                Write(r.Sub[0], sb, ref rng);
                return;
            case Op.Literal:
                foreach (var rune in r.Rune) AppendRune(sb, rune);
                return;
            default:
                throw new InvalidOperationException("unsupported pattern operator " + (int)r.Op);
        }
    }

    // repeatRandomStringByRegex: min plus a random number below max - min (so max itself is never reached)
    private static void Repeat(Regexp r, StringBuilder sb, int min, int max, ref Rng rng)
    {
        if (max < 0) max = DefaultMaxRepeat;
        if (max < min) max = min;
        var n = min;
        if (max != min) n += rng.Int(max - min);
        for (var i = 0; i < n; i++) Write(r, sb, ref rng);
    }

    // randomRuneFromPairs: a uniform choice over all the runes of the ranges
    private static int RuneFromPairs(IReadOnlyList<int> pairs, ref Rng rng)
    {
        var total = 0;
        for (var i = 0; i + 1 < pairs.Count; i += 2) total += pairs[i + 1] - pairs[i] + 1;
        if (total == 0) throw new InvalidOperationException("no runes to choose from");
        var n = rng.Int(total);
        for (var i = 0; i + 1 < pairs.Count; i += 2)
        {
            var size = pairs[i + 1] - pairs[i] + 1;
            if (n < size) return pairs[i] + n;
            n -= size;
        }
        throw new InvalidOperationException("unreachable: failed to find a rune");
    }

    // Go's strings.Builder.WriteRune: a surrogate code point (not a valid rune) is written as U+FFFD
    private static void AppendRune(StringBuilder sb, int rune)
    {
        if (rune is >= 0xD800 and <= 0xDFFF or < 0 or > 0x10FFFF) sb.Append('�');
        else if (rune < 0x10000) sb.Append((char)rune);
        else
        {
            rune -= 0x10000;
            sb.Append((char)(0xD800 + (rune >> 10))).Append((char)(0xDC00 + (rune & 0x3FF)));
        }
    }

    /// <summary>Uniform random numbers from Crypto.Fill, read 64 bytes at a time (Go's crypto/rand.Int, without the
    /// syscall per number).</summary>
    private struct Rng
    {
        private byte[]? _buf;
        private int _used;

        public int Int(int max)
        {
            if (max <= 0) throw new InvalidOperationException("crypto/rand: argument to Int is <= 0");
            var limit = uint.MaxValue - (uint.MaxValue % (uint)max + 1) % (uint)max;
            while (true)
            {
                if (_buf is null || _used + 4 > _buf.Length)
                {
                    _buf ??= new byte[64];
                    Crypto.Fill(_buf);
                    _used = 0;
                }
                var v = BinaryPrimitives.ReadUInt32LittleEndian(_buf.AsSpan(_used, 4));
                _used += 4;
                if (v <= limit) return (int)(v % (uint)max);
            }
        }
    }
}
