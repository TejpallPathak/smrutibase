using System.Text;

namespace SmrutiBase;

/// <summary>A Go base64.CorruptInputError: "illegal base64 data at input byte N" (N counts bytes of the UTF-8 input).</summary>
internal sealed class GoBase64Exception(long offset) : Exception("illegal base64 data at input byte " + offset)
{
    public long Offset { get; } = offset;
}

/// <summary>
/// Go's encoding/base64 decoder (<c>Encoding.DecodeString</c>), so a bad input fails at the byte Go names: the four
/// encodings PocketBase uses (standard and URL alphabets, padded or raw), not strict. Carriage returns and newlines
/// are skipped anywhere, as Go skips them; anything else outside the alphabet is an error.
/// </summary>
internal sealed class GoBase64
{
    public static readonly GoBase64 Std = new("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/", '=');
    public static readonly GoBase64 Url = new("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_", '=');
    public static readonly GoBase64 RawStd = new("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/", null);
    public static readonly GoBase64 RawUrl = new("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_", null);

    private readonly string _alphabet;
    private readonly byte[] _decodeMap = new byte[256];
    private readonly byte? _pad;

    private GoBase64(string alphabet, char? pad)
    {
        _alphabet = alphabet;
        _pad = pad is { } p ? (byte)p : null;
        Array.Fill(_decodeMap, (byte)0xff);
        for (var i = 0; i < alphabet.Length; i++) _decodeMap[alphabet[i]] = (byte)i;
    }

    /// <summary>EncodeToString.</summary>
    public string Encode(ReadOnlySpan<byte> src)
    {
        var sb = new StringBuilder((src.Length + 2) / 3 * 4);
        var i = 0;
        for (; i + 3 <= src.Length; i += 3)
        {
            var v = src[i] << 16 | src[i + 1] << 8 | src[i + 2];
            sb.Append(_alphabet[v >> 18 & 63]).Append(_alphabet[v >> 12 & 63]).Append(_alphabet[v >> 6 & 63]).Append(_alphabet[v & 63]);
        }
        var rest = src.Length - i;
        if (rest == 0) return sb.ToString();
        var w = src[i] << 16 | (rest == 2 ? src[i + 1] << 8 : 0);
        sb.Append(_alphabet[w >> 18 & 63]).Append(_alphabet[w >> 12 & 63]);
        if (rest == 2) sb.Append(_alphabet[w >> 6 & 63]);
        else if (_pad is { } p1) sb.Append((char)p1);
        if (_pad is { } p2) sb.Append((char)p2);
        return sb.ToString();
    }

    /// <summary>DecodeString: the bytes, or <see cref="GoBase64Exception"/> at the byte Go reports.</summary>
    public byte[] Decode(string s) => Decode(Encoding.UTF8.GetBytes(s));

    /// <summary>Decode: the bytes, or <see cref="GoBase64Exception"/> at the byte Go reports.</summary>
    public byte[] Decode(ReadOnlySpan<byte> src)
    {
        var dst = new byte[src.Length / 4 * 3 + 3];
        var n = 0;
        var si = 0;
        while (si < src.Length)
        {
            var (nsi, ninc, err) = DecodeQuantum(dst.AsSpan(n), src, si);
            si = nsi;
            n += ninc;
            if (err is { } offset) throw new GoBase64Exception(offset);
        }
        return dst.AsSpan(0, n).ToArray();
    }

    // decodeQuantum: one group of four characters (fewer at the end of raw input), newlines skipped.
    private (int Si, int N, long? Err) DecodeQuantum(Span<byte> dst, ReadOnlySpan<byte> src, int si)
    {
        Span<byte> dbuf = stackalloc byte[4];
        dbuf.Clear();
        var dlen = 4;
        long? err = null;
        for (var j = 0; j < dbuf.Length; j++)
        {
            if (src.Length == si)
            {
                if (j == 0) return (si, 0, null);
                if (j == 1 || _pad is not null) return (si, 0, si - j);
                dlen = j;
                break;
            }
            var input = src[si];
            si++;
            var output = _decodeMap[input];
            if (output != 0xff)
            {
                dbuf[j] = output;
                continue;
            }
            if (input is (byte)'\n' or (byte)'\r')
            {
                j--;
                continue;
            }
            if (_pad is not { } pad || input != pad) return (si, 0, si - 1);

            // We've reached the end and there's padding
            switch (j)
            {
                case 0:
                case 1:
                    return (si, 0, si - 1); // incorrect padding
                case 2:
                    // "==" is expected, the first "=" is already consumed; skip over newlines
                    while (si < src.Length && src[si] is (byte)'\n' or (byte)'\r') si++;
                    if (si == src.Length) return (si, 0, src.Length); // not enough padding
                    if (src[si] != pad) return (si, 0, si - 1); // incorrect padding
                    si++;
                    break;
            }
            // skip over newlines
            while (si < src.Length && src[si] is (byte)'\n' or (byte)'\r') si++;
            if (si < src.Length) err = si; // trailing garbage
            dlen = j;
            break;
        }

        var val = (uint)dbuf[0] << 18 | (uint)dbuf[1] << 12 | (uint)dbuf[2] << 6 | dbuf[3];
        byte b0 = (byte)(val >> 16), b1 = (byte)(val >> 8), b2 = (byte)val;
        switch (dlen)
        {
            case 4:
                dst[2] = b2;
                goto case 3;
            case 3:
                dst[1] = b1;
                goto case 2;
            case 2:
                dst[0] = b0;
                break;
        }
        return (si, dlen - 1, err);
    }
}
