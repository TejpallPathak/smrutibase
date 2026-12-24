using System.Text;
using SmrutiBase.GoRegexp;

namespace SmrutiBase;

/// <summary>Go's <c>strings</c> functions that have no .NET equivalent with the same meaning.</summary>
internal static class GoStrings
{
    /// <summary>
    /// Go's <c>strings.EqualFold</c>: equal under Unicode simple case folding (no culture, no full folding such as
    /// "ß" to "ss"). A lone surrogate reads as U+FFFD, as it does once the text is a Go string.
    /// </summary>
    public static bool EqualFold(string s, string t)
    {
        var i = 0;
        var j = 0;
        while (i < s.Length)
        {
            if (j >= t.Length) return false;
            Rune.DecodeFromUtf16(s.AsSpan(i), out var a, out var na);
            Rune.DecodeFromUtf16(t.AsSpan(j), out var b, out var nb);
            i += na;
            j += nb;
            int sr = a.Value, tr = b.Value;
            if (tr == sr) continue;
            if (tr < sr) (tr, sr) = (sr, tr);
            if (tr < 0x80)
            {
                if (sr is >= 'A' and <= 'Z' && tr == sr + 'a' - 'A') continue;
                return false;
            }
            var r = GoUnicode.SimpleFold(sr);
            while (r != sr && r < tr) r = GoUnicode.SimpleFold(r);
            if (r == tr) continue;
            return false;
        }
        return j == t.Length;
    }
}
