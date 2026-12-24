using System.Text;

namespace SmrutiBase;

/// <summary>
/// Go's utf8.DecodeRune over bytes that may not be valid UTF-8: each byte that doesn't start a valid sequence
/// (overlong forms, surrogates, sequences cut short, stray continuation bytes) becomes one U+FFFD. This is how a Go
/// string reaches JavaScript through goja and how Go's encoders read one; .NET's UTF-8 decoder replaces a whole cut
/// sequence with a single U+FFFD instead.
/// </summary>
internal static class GoUtf8
{
    public static string Decode(ReadOnlySpan<byte> s)
    {
        var i = 0;
        while (i < s.Length && s[i] < 0x80) i++;
        if (i == s.Length) return Encoding.ASCII.GetString(s);
        var sb = new StringBuilder(s.Length);
        sb.Append(Encoding.ASCII.GetString(s[..i]));
        while (i < s.Length)
        {
            var (rune, size) = DecodeRune(s[i..]);
            sb.Append(char.ConvertFromUtf32(rune));
            i += size;
        }
        return sb.ToString();
    }

    /// <summary>utf8.DecodeRune: the rune and its width; (U+FFFD, 1) for an invalid sequence, (U+FFFD, 0) for none.</summary>
    public static (int Rune, int Size) DecodeRune(ReadOnlySpan<byte> p)
    {
        if (p.Length == 0) return (0xFFFD, 0);
        var b0 = p[0];
        if (b0 < 0x80) return (b0, 1);
        // the accepted range of the second byte and the sequence length, from Go's "first" and "acceptRanges" tables
        (byte lo, byte hi, int size) = b0 switch
        {
            >= 0xC2 and <= 0xDF => ((byte)0x80, (byte)0xBF, 2),
            0xE0 => ((byte)0xA0, (byte)0xBF, 3),
            >= 0xE1 and <= 0xEC => ((byte)0x80, (byte)0xBF, 3),
            0xED => ((byte)0x80, (byte)0x9F, 3),
            >= 0xEE and <= 0xEF => ((byte)0x80, (byte)0xBF, 3),
            0xF0 => ((byte)0x90, (byte)0xBF, 4),
            >= 0xF1 and <= 0xF3 => ((byte)0x80, (byte)0xBF, 4),
            0xF4 => ((byte)0x80, (byte)0x8F, 4),
            _ => ((byte)0, (byte)0, 0),
        };
        if (size == 0 || p.Length < size) return (0xFFFD, 1);
        var b1 = p[1];
        if (b1 < lo || b1 > hi) return (0xFFFD, 1);
        if (size == 2) return ((b0 & 0x1F) << 6 | (b1 & 0x3F), 2);
        var b2 = p[2];
        if (b2 is < 0x80 or > 0xBF) return (0xFFFD, 1);
        if (size == 3) return ((b0 & 0x0F) << 12 | (b1 & 0x3F) << 6 | (b2 & 0x3F), 3);
        var b3 = p[3];
        if (b3 is < 0x80 or > 0xBF) return (0xFFFD, 1);
        return ((b0 & 0x07) << 18 | (b1 & 0x3F) << 12 | (b2 & 0x3F) << 6 | (b3 & 0x3F), 4);
    }
}
