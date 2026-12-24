using System.Buffers.Binary;

namespace SmrutiBase;

/// <summary>
/// Go's <c>http.DetectContentType</c> (net/http/internal/sniff.go, Go 1.27): the WHATWG MIME sniffing algorithm over the
/// first 512 bytes, "application/octet-stream" when nothing matches. PocketBase's blob writer types a file with it when
/// it is written without a content type.
/// </summary>
internal static class GoSniff
{
    public const int SniffLen = 512;

    private abstract class Sig
    {
        public abstract string? Match(ReadOnlySpan<byte> data, int firstNonWs);
    }

    private sealed class Exact(byte[] sig, string ct) : Sig
    {
        public override string? Match(ReadOnlySpan<byte> data, int firstNonWs) => data.StartsWith(sig) ? ct : null;
    }

    private sealed class Masked(byte[] mask, byte[] pat, string ct, bool skipWs = false) : Sig
    {
        public override string? Match(ReadOnlySpan<byte> data, int firstNonWs)
        {
            if (skipWs) data = data[firstNonWs..];
            if (pat.Length != mask.Length || data.Length < pat.Length) return null;
            for (var i = 0; i < pat.Length; i++)
                if ((data[i] & mask[i]) != pat[i]) return null;
            return ct;
        }
    }

    private sealed class Html(string h) : Sig
    {
        public override string? Match(ReadOnlySpan<byte> data, int firstNonWs)
        {
            data = data[firstNonWs..];
            if (data.Length < h.Length + 1) return null;
            for (var i = 0; i < h.Length; i++)
            {
                var b = (byte)h[i];
                var db = data[i];
                if (b is >= (byte)'A' and <= (byte)'Z') db &= 0xDF;
                if (b != db) return null;
            }
            return data[h.Length] is (byte)' ' or (byte)'>' ? "text/html; charset=utf-8" : null;
        }
    }

    private sealed class Mp4 : Sig
    {
        public override string? Match(ReadOnlySpan<byte> data, int firstNonWs)
        {
            if (data.Length < 12) return null;
            var boxSize = (long)BinaryPrimitives.ReadUInt32BigEndian(data);
            if (data.Length < boxSize || boxSize % 4 != 0) return null;
            if (!data[4..8].SequenceEqual("ftyp"u8)) return null;
            for (var st = 8; st < boxSize; st += 4)
            {
                if (st == 12) continue; // the major brand's version number
                if (data.Slice(st, 3).SequenceEqual("mp4"u8)) return "video/mp4";
            }
            return null;
        }
    }

    private sealed class Text : Sig
    {
        public override string? Match(ReadOnlySpan<byte> data, int firstNonWs)
        {
            foreach (var b in data[firstNonWs..])
                if (b <= 0x08 || b == 0x0B || b is >= 0x0E and <= 0x1A || b is >= 0x1C and <= 0x1F) return null;
            return "text/plain; charset=utf-8";
        }
    }

    private static byte[] H(string hex) => Convert.FromHexString(hex);

    private static readonly Sig[] Signatures =
    [
        new Html("<!DOCTYPE HTML"), new Html("<HTML"), new Html("<HEAD"), new Html("<SCRIPT"), new Html("<IFRAME"),
        new Html("<H1"), new Html("<DIV"), new Html("<FONT"), new Html("<TABLE"), new Html("<A"), new Html("<STYLE"),
        new Html("<TITLE"), new Html("<B"), new Html("<BODY"), new Html("<BR"), new Html("<P"), new Html("<!--"),
        new Masked(H("ffffffffff"), H("3c3f786d6c"), "text/xml; charset=utf-8", skipWs: true),
        new Exact(H("255044462d"), "application/pdf"),
        new Exact(H("252150532d41646f62652d"), "application/postscript"),
        new Masked(H("ffff0000"), H("feff0000"), "text/plain; charset=utf-16be"),
        new Masked(H("ffff0000"), H("fffe0000"), "text/plain; charset=utf-16le"),
        new Masked(H("ffffff00"), H("efbbbf00"), "text/plain; charset=utf-8"),
        new Exact(H("00000100"), "image/x-icon"),
        new Exact(H("00000200"), "image/x-icon"),
        new Exact(H("424d"), "image/bmp"),
        new Exact(H("474946383761"), "image/gif"),
        new Exact(H("474946383961"), "image/gif"),
        new Masked(H("ffffffff00000000ffffffffffff"), H("5249464600000000574542505650"), "image/webp"),
        new Exact(H("89504e470d0a1a0a"), "image/png"),
        new Exact(H("ffd8ff"), "image/jpeg"),
        new Masked(H("ffffffff00000000ffffffff"), H("464f524d0000000041494646"), "audio/aiff"),
        new Masked(H("ffffff"), H("494433"), "audio/mpeg"),
        new Masked(H("ffffffffff"), H("4f67675300"), "application/ogg"),
        new Masked(H("ffffffffffffffff"), H("4d54686400000006"), "audio/midi"),
        new Masked(H("ffffffff00000000ffffffff"), H("524946460000000041564920"), "video/avi"),
        new Masked(H("ffffffff00000000ffffffff"), H("524946460000000057415645"), "audio/wave"),
        new Mp4(),
        new Exact(H("1a45dfa3"), "video/webm"),
        new Masked(H(new string('0', 68) + "ffff"), H(new string('0', 68) + "4c50"), "application/vnd.ms-fontobject"),
        new Exact(H("00010000"), "font/ttf"),
        new Exact(H("4f54544f"), "font/otf"),
        new Exact(H("74746366"), "font/collection"),
        new Exact(H("774f4646"), "font/woff"),
        new Exact(H("774f4632"), "font/woff2"),
        new Exact(H("1f8b08"), "application/x-gzip"),
        new Exact(H("504b0304"), "application/zip"),
        new Exact(H("526172211a0700"), "application/x-rar-compressed"),
        new Exact(H("526172211a070100"), "application/x-rar-compressed"),
        new Exact(H("0061736d"), "application/wasm"),
        new Text(),
    ];

    /// <summary>http.DetectContentType.</summary>
    public static string DetectContentType(ReadOnlySpan<byte> data)
    {
        if (data.Length > SniffLen) data = data[..SniffLen];
        var firstNonWs = 0;
        while (firstNonWs < data.Length && data[firstNonWs] is (byte)'\t' or (byte)'\n' or 0x0C or (byte)'\r' or (byte)' ') firstNonWs++;
        foreach (var sig in Signatures)
            if (sig.Match(data, firstNonWs) is { } ct) return ct;
        return "application/octet-stream";
    }
}
