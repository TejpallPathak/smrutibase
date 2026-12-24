using System.Globalization;
using System.Text;

namespace SmrutiBase.Mail;

/// <summary>
/// Ports of the pieces of Go's standard library that shape PocketBase's e-mails byte for byte: mime.QEncoding
/// (encoded words in headers), mime/quotedprintable's Writer (message bodies) and strconv.Quote (the %q in SMTP
/// error texts).
/// </summary>
internal static class GoMime
{
    private const string UpperHex = "0123456789ABCDEF";

    /// <summary>
    /// mime.QEncoding.Encode(charset, s): unchanged unless a character is outside printable ASCII (tab allowed),
    /// otherwise "=?charset?q?...?=" words of at most 63 encoded bytes, split between characters (UTF-8 only).
    /// </summary>
    public static string QEncode(string charset, string s)
    {
        if (!NeedsEncoding(s)) return s;
        var b = new StringBuilder(48);
        b.Append("=?").Append(charset).Append("?q?");
        var bytes = Encoding.UTF8.GetBytes(s);
        const int maxContentLen = 75 - 10 - 2; // maxEncodedWordLen - len("=?UTF-8?q?") - len("?=")
        var utf8 = charset.Equals("utf-8", StringComparison.OrdinalIgnoreCase);
        int currentLen = 0, runeLen;
        for (var i = 0; i < bytes.Length; i += runeLen)
        {
            var c = bytes[i];
            int encLen;
            if (c is >= (byte)' ' and <= (byte)'~' and not (byte)'=' and not (byte)'?' and not (byte)'_') { runeLen = 1; encLen = 1; }
            else
            {
                runeLen = utf8 ? Utf8RuneLength(bytes, i) : 1;
                encLen = 3 * runeLen;
            }
            if (utf8 && currentLen + encLen > maxContentLen)
            {
                b.Append("?= =?").Append(charset).Append("?q?");
                currentLen = 0;
            }
            for (var j = i; j < i + runeLen; j++) WriteQByte(b, bytes[j]);
            currentLen += encLen;
        }
        return b.Append("?=").ToString();
    }

    private static bool NeedsEncoding(string s)
    {
        foreach (var r in s.EnumerateRunes())
            if ((r.Value < ' ' || r.Value > '~') && r.Value != '\t') return true;
        return false;
    }

    private static int Utf8RuneLength(byte[] s, int i) =>
        System.Text.Rune.DecodeFromUtf8(s.AsSpan(i), out _, out var consumed) == System.Buffers.OperationStatus.Done ? consumed : 1;

    private static void WriteQByte(StringBuilder b, byte c)
    {
        if (c == ' ') b.Append('_');
        else if (c is >= (byte)'!' and <= (byte)'~' and not (byte)'=' and not (byte)'?' and not (byte)'_') b.Append((char)c);
        else b.Append('=').Append(UpperHex[c >> 4]).Append(UpperHex[c & 0x0f]);
    }

    /// <summary>
    /// mime/quotedprintable's Writer (text mode) over the whole input, then Close: lines of at most 76 characters with
    /// "=" soft breaks, CR, LF and CRLF all written as CRLF, and a space or tab before a line break encoded.
    /// </summary>
    public static byte[] QuotedPrintable(ReadOnlySpan<byte> p)
    {
        const int lineMaxLen = 76;
        var output = new MemoryStream(p.Length + p.Length / 8 + 16);
        Span<byte> line = stackalloc byte[78];
        var i = 0;
        var cr = false;

        foreach (var b in p)
        {
            if (b is >= (byte)'!' and <= (byte)'~' and not (byte)'=' || b is (byte)' ' or (byte)'\t' or (byte)'\n' or (byte)'\r')
            {
                // Writer.write
                if (b is (byte)'\n' or (byte)'\r')
                {
                    // If the previous byte was \r, the CRLF has already been inserted.
                    if (cr && b == '\n') { cr = false; continue; }
                    if (b == '\r') cr = true;
                    CheckLastByte(line, ref i, output);
                    InsertCrlf(line, ref i, output);
                    continue;
                }
                if (i == lineMaxLen - 1) InsertSoftLineBreak(line, ref i, output);
                line[i++] = b;
                cr = false;
            }
            else Encode(line, ref i, b, output); // as in Go, this doesn't reset cr
        }
        CheckLastByte(line, ref i, output);
        output.Write(line[..i]);
        return output.ToArray();

        static void Encode(Span<byte> line, ref int i, byte b, MemoryStream output)
        {
            if (lineMaxLen - 1 - i < 3) InsertSoftLineBreak(line, ref i, output);
            line[i] = (byte)'=';
            line[i + 1] = (byte)UpperHex[b >> 4];
            line[i + 2] = (byte)UpperHex[b & 0x0f];
            i += 3;
        }

        static void CheckLastByte(Span<byte> line, ref int i, MemoryStream output)
        {
            if (i == 0) return;
            var b = line[i - 1];
            if (b is (byte)' ' or (byte)'\t')
            {
                i--;
                Encode(line, ref i, b, output);
            }
        }

        static void InsertSoftLineBreak(Span<byte> line, ref int i, MemoryStream output)
        {
            line[i++] = (byte)'=';
            InsertCrlf(line, ref i, output);
        }

        static void InsertCrlf(Span<byte> line, ref int i, MemoryStream output)
        {
            line[i] = (byte)'\r';
            line[i + 1] = (byte)'\n';
            i += 2;
            output.Write(line[..i]);
            i = 0;
        }
    }

    /// <summary>
    /// strconv.Quote: a double-quoted Go string literal, with Go's escapes for quotes, backslashes, control characters
    /// and anything unicode.IsPrint rejects.
    /// </summary>
    public static string Quote(string s)
    {
        var b = new StringBuilder(s.Length + 2).Append('"');
        foreach (var r in s.EnumerateRunes())
        {
            var v = r.Value;
            if (v is '"' or '\\') { b.Append('\\').Append((char)v); continue; }
            if (IsPrint(r)) { b.Append(r.ToString()); continue; }
            switch (v)
            {
                case '\a': b.Append(@"\a"); break;
                case '\b': b.Append(@"\b"); break;
                case '\f': b.Append(@"\f"); break;
                case '\n': b.Append(@"\n"); break;
                case '\r': b.Append(@"\r"); break;
                case '\t': b.Append(@"\t"); break;
                case '\v': b.Append(@"\v"); break;
                default:
                    if (v < ' ' || v == 0x7f) b.Append(@"\x").Append(v.ToString("x2", CultureInfo.InvariantCulture));
                    else if (v < 0x10000) b.Append(@"\u").Append(v.ToString("x4", CultureInfo.InvariantCulture));
                    else b.Append(@"\U").Append(v.ToString("x8", CultureInfo.InvariantCulture));
                    break;
            }
        }
        return b.Append('"').ToString();
    }

    /// <summary>unicode.IsPrint: letters, marks, numbers, punctuation, symbols and the ASCII space.</summary>
    private static bool IsPrint(System.Text.Rune r)
    {
        if (r.Value == ' ') return true;
        return System.Text.Rune.GetUnicodeCategory(r) switch
        {
            UnicodeCategory.UppercaseLetter or UnicodeCategory.LowercaseLetter or UnicodeCategory.TitlecaseLetter
                or UnicodeCategory.ModifierLetter or UnicodeCategory.OtherLetter
                or UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark
                or UnicodeCategory.DecimalDigitNumber or UnicodeCategory.LetterNumber or UnicodeCategory.OtherNumber
                or UnicodeCategory.ConnectorPunctuation or UnicodeCategory.DashPunctuation or UnicodeCategory.OpenPunctuation
                or UnicodeCategory.ClosePunctuation or UnicodeCategory.InitialQuotePunctuation or UnicodeCategory.FinalQuotePunctuation
                or UnicodeCategory.OtherPunctuation
                or UnicodeCategory.MathSymbol or UnicodeCategory.CurrencySymbol or UnicodeCategory.ModifierSymbol or UnicodeCategory.OtherSymbol => true,
            _ => false,
        };
    }
}
