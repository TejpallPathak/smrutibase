using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;

namespace SmrutiBase;

/// <summary>
/// The server's only cryptography: random bytes, HMAC-SHA256 (tokens) and bcrypt salts (plus <see cref="Sha512"/> and
/// <see cref="SmrutiBase.OAuth2.Signatures"/> for OAuth2 id_tokens). None of it needs OpenSSL.
/// On Linux, .NET implements HMAC, SHA and RandomNumberGenerator by loading libssl at run time. Minimal images
/// (debian:12-slim) have no libssl, and distros with OpenSSL 1.1 (Ubuntu 20.04, Debian 11, RHEL 8) aborted at
/// start-up in the distro tests. PocketBase needs no system libraries, so the server can't either.
/// </summary>
internal static class Crypto
{
    /// <summary>Cryptographically secure random bytes: /dev/urandom on Linux, the OS generator elsewhere.</summary>
    public static void Fill(Span<byte> dest)
    {
        if (OperatingSystem.IsLinux() || OperatingSystem.IsFreeBSD()) Urandom.Fill(dest);
        else RandomNumberGenerator.Fill(dest);
    }

    /// <summary>Uniformly random string over <paramref name="choices"/> (rejection sampling, no modulo bias).</summary>
    public static string RandomString(string choices, int length)
    {
        if (choices.Length is 0 or > 256) throw new ArgumentOutOfRangeException(nameof(choices));
        var limit = 256 - 256 % choices.Length;
        return string.Create(length, (choices, limit), static (chars, s) =>
        {
            Span<byte> buf = stackalloc byte[64];
            int used = buf.Length, i = 0;
            while (i < chars.Length)
            {
                if (used == buf.Length) { Fill(buf); used = 0; }
                var b = buf[used++];
                if (b < s.limit) chars[i++] = s.choices[b % s.choices.Length];
            }
        });
    }

    /// <summary>HMAC-SHA256 (RFC 2104) into <paramref name="dest"/> (32 bytes).</summary>
    public static void HmacSha256(ReadOnlySpan<byte> key, ReadOnlySpan<byte> data, Span<byte> dest)
    {
        var sha = Sha256.ForThread;
        Span<byte> k = stackalloc byte[Sha256.BlockSize];
        k.Clear();
        if (key.Length > Sha256.BlockSize) { sha.Reset(); sha.Append(key); sha.Finish(k[..Sha256.HashSize]); }
        else key.CopyTo(k);

        Span<byte> pad = stackalloc byte[Sha256.BlockSize];
        for (var i = 0; i < pad.Length; i++) pad[i] = (byte)(k[i] ^ 0x36);
        Span<byte> inner = stackalloc byte[Sha256.HashSize];
        sha.Reset(); sha.Append(pad); sha.Append(data); sha.Finish(inner);

        for (var i = 0; i < pad.Length; i++) pad[i] = (byte)(k[i] ^ 0x5c);
        sha.Reset(); sha.Append(pad); sha.Append(inner); sha.Finish(dest);
        CryptographicOperations.ZeroMemory(k);
        CryptographicOperations.ZeroMemory(pad);
    }

    /// <summary>HMAC-SHA512 (RFC 2104), 64 bytes.</summary>
    public static byte[] HmacSha512(ReadOnlySpan<byte> key, ReadOnlySpan<byte> data)
    {
        Span<byte> k = stackalloc byte[Sha512.BlockSize];
        k.Clear();
        if (key.Length > Sha512.BlockSize) Sha512.Hash512(key).CopyTo(k);
        else key.CopyTo(k);

        Span<byte> pad = stackalloc byte[Sha512.BlockSize];
        for (var i = 0; i < pad.Length; i++) pad[i] = (byte)(k[i] ^ 0x36);
        var sha = Sha512.Create512();
        sha.Append(pad);
        sha.Append(data);
        var inner = sha.Finish();

        for (var i = 0; i < pad.Length; i++) pad[i] = (byte)(k[i] ^ 0x5c);
        sha = Sha512.Create512();
        sha.Append(pad);
        sha.Append(inner);
        CryptographicOperations.ZeroMemory(k);
        CryptographicOperations.ZeroMemory(pad);
        return sha.Finish();
    }

    /// <summary>SHA-256 of <paramref name="data"/> as lower-case hex.</summary>
    public static string Sha256Hex(ReadOnlySpan<byte> data)
    {
        var sha = Sha256.ForThread;
        Span<byte> hash = stackalloc byte[Sha256.HashSize];
        sha.Reset();
        sha.Append(data);
        sha.Finish(hash);
        return Convert.ToHexStringLower(hash);
    }

    /// <summary>
    /// MD5 (RFC 1321) as lowercase hex. Only for PocketBase's non-secret fingerprints (the sign-in origin of a
    /// device), never for security; .NET's MD5 would load OpenSSL on Linux.
    /// </summary>
    public static string Md5Hex(ReadOnlySpan<byte> data)
    {
        var md5 = new Md5();
        md5.Append(data);
        Span<byte> digest = stackalloc byte[Md5.HashSize];
        md5.Finish(digest);
        return Convert.ToHexStringLower(digest);
    }

    /// <summary>A bcrypt salt string ("$2a$NN$" + 22 chars), from <see cref="Fill"/>, as Go's bcrypt writes them.</summary>
    public static string BcryptSalt(int workFactor)
    {
        Span<byte> raw = stackalloc byte[16];
        Fill(raw);
        const string A = "./ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";
        Span<char> out22 = stackalloc char[22];
        int o = 0, off = 0;
        while (off < raw.Length)
        {
            int c1 = raw[off++];
            out22[o++] = A[(c1 >> 2) & 0x3f];
            c1 = (c1 & 0x03) << 4;
            if (off >= raw.Length) { out22[o++] = A[c1 & 0x3f]; break; }
            int c2 = raw[off++];
            c1 |= (c2 >> 4) & 0x0f;
            out22[o++] = A[c1 & 0x3f];
            c1 = (c2 & 0x0f) << 2;
            if (off >= raw.Length) { out22[o++] = A[c1 & 0x3f]; break; }
            c2 = raw[off++];
            c1 |= (c2 >> 6) & 0x03;
            out22[o++] = A[c1 & 0x3f];
            out22[o++] = A[c2 & 0x3f];
        }
        return $"$2a${workFactor:D2}${out22[..o]}";
    }

    private static class Urandom
    {
        private static readonly Lock Gate = new();
        private static FileStream? _stream;

        public static void Fill(Span<byte> dest)
        {
            lock (Gate)
            {
                _stream ??= new FileStream("/dev/urandom", FileMode.Open, FileAccess.Read, FileShare.ReadWrite, bufferSize: 0);
                _stream.ReadExactly(dest);
            }
        }
    }
}

/// <summary>
/// MD5 (RFC 1321), incremental: PocketBase's non-secret checksums (a device fingerprint, the md5 a stored file's
/// attributes keep), never for security. .NET's MD5 would load OpenSSL on Linux.
/// </summary>
internal sealed class Md5
{
    public const int BlockSize = 64, HashSize = 16;

    private static readonly uint[] K = [.. Enumerable.Range(0, 64).Select(i => (uint)(long)Math.Floor(Math.Abs(Math.Sin(i + 1)) * 4294967296.0))];
    private static readonly int[] S = [7, 12, 17, 22, 5, 9, 14, 20, 4, 11, 16, 23, 6, 10, 15, 21];

    private readonly uint[] _h = new uint[4];
    private readonly byte[] _buffer = new byte[BlockSize];
    private int _buffered;
    private long _length;

    public Md5() => Reset();

    public void Reset()
    {
        _h[0] = 0x67452301; _h[1] = 0xefcdab89; _h[2] = 0x98badcfe; _h[3] = 0x10325476;
        _buffered = 0;
        _length = 0;
    }

    public void Append(ReadOnlySpan<byte> data)
    {
        _length += data.Length;
        if (_buffered > 0)
        {
            var take = Math.Min(BlockSize - _buffered, data.Length);
            data[..take].CopyTo(_buffer.AsSpan(_buffered));
            _buffered += take;
            data = data[take..];
            if (_buffered < BlockSize) return;
            Compress(_buffer);
            _buffered = 0;
        }
        while (data.Length >= BlockSize)
        {
            Compress(data[..BlockSize]);
            data = data[BlockSize..];
        }
        data.CopyTo(_buffer);
        _buffered = data.Length;
    }

    public void Finish(Span<byte> dest)
    {
        var bits = (ulong)_length * 8;
        Span<byte> tail = stackalloc byte[BlockSize * 2];
        tail.Clear();
        _buffer.AsSpan(0, _buffered).CopyTo(tail);
        tail[_buffered] = 0x80;
        var total = _buffered + 9 <= BlockSize ? BlockSize : BlockSize * 2;
        BinaryPrimitives.WriteUInt64LittleEndian(tail[(total - 8)..], bits);
        Compress(tail[..BlockSize]);
        if (total > BlockSize) Compress(tail[BlockSize..total]);
        for (var i = 0; i < 4; i++) BinaryPrimitives.WriteUInt32LittleEndian(dest[(i * 4)..], _h[i]);
    }

    public byte[] Finish()
    {
        var d = new byte[HashSize];
        Finish(d);
        return d;
    }

    private void Compress(ReadOnlySpan<byte> block)
    {
        Span<uint> m = stackalloc uint[16];
        for (var i = 0; i < 16; i++) m[i] = BinaryPrimitives.ReadUInt32LittleEndian(block[(i * 4)..]);
        uint a = _h[0], b = _h[1], c = _h[2], d = _h[3];
        for (var i = 0; i < 64; i++)
        {
            uint f;
            int g;
            switch (i / 16)
            {
                case 0: f = (b & c) | (~b & d); g = i; break;
                case 1: f = (d & b) | (~d & c); g = (5 * i + 1) % 16; break;
                case 2: f = b ^ c ^ d; g = (3 * i + 5) % 16; break;
                default: f = c ^ (b | ~d); g = 7 * i % 16; break;
            }
            f += a + K[i] + m[g];
            a = d; d = c; c = b;
            b += BitOperations.RotateLeft(f, S[i / 16 * 4 + i % 4]);
        }
        _h[0] += a; _h[1] += b; _h[2] += c; _h[3] += d;
    }
}

/// <summary>SHA-256 (FIPS 180-4), incremental. One instance per thread through <see cref="ForThread"/>.</summary>
internal sealed class Sha256
{
    public const int BlockSize = 64, HashSize = 32;

    private static readonly uint[] K =
    [
        0x428a2f98, 0x71374491, 0xb5c0fbcf, 0xe9b5dba5, 0x3956c25b, 0x59f111f1, 0x923f82a4, 0xab1c5ed5,
        0xd807aa98, 0x12835b01, 0x243185be, 0x550c7dc3, 0x72be5d74, 0x80deb1fe, 0x9bdc06a7, 0xc19bf174,
        0xe49b69c1, 0xefbe4786, 0x0fc19dc6, 0x240ca1cc, 0x2de92c6f, 0x4a7484aa, 0x5cb0a9dc, 0x76f988da,
        0x983e5152, 0xa831c66d, 0xb00327c8, 0xbf597fc7, 0xc6e00bf3, 0xd5a79147, 0x06ca6351, 0x14292967,
        0x27b70a85, 0x2e1b2138, 0x4d2c6dfc, 0x53380d13, 0x650a7354, 0x766a0abb, 0x81c2c92e, 0x92722c85,
        0xa2bfe8a1, 0xa81a664b, 0xc24b8b70, 0xc76c51a3, 0xd192e819, 0xd6990624, 0xf40e3585, 0x106aa070,
        0x19a4c116, 0x1e376c08, 0x2748774c, 0x34b0bcb5, 0x391c0cb3, 0x4ed8aa4a, 0x5b9cca4f, 0x682e6ff3,
        0x748f82ee, 0x78a5636f, 0x84c87814, 0x8cc70208, 0x90befffa, 0xa4506ceb, 0xbef9a3f7, 0xc67178f2,
    ];

    [ThreadStatic] private static Sha256? _forThread;
    public static Sha256 ForThread => _forThread ??= new Sha256();

    private readonly uint[] _h = new uint[8];
    private readonly byte[] _buffer = new byte[BlockSize];
    private int _buffered;
    private long _length;

    public Sha256() => Reset();

    public void Reset()
    {
        _h[0] = 0x6a09e667; _h[1] = 0xbb67ae85; _h[2] = 0x3c6ef372; _h[3] = 0xa54ff53a;
        _h[4] = 0x510e527f; _h[5] = 0x9b05688c; _h[6] = 0x1f83d9ab; _h[7] = 0x5be0cd19;
        _buffered = 0;
        _length = 0;
    }

    public void Append(ReadOnlySpan<byte> data)
    {
        _length += data.Length;
        if (_buffered > 0)
        {
            var take = Math.Min(BlockSize - _buffered, data.Length);
            data[..take].CopyTo(_buffer.AsSpan(_buffered));
            _buffered += take;
            data = data[take..];
            if (_buffered < BlockSize) return;
            Compress(_buffer);
            _buffered = 0;
        }
        while (data.Length >= BlockSize)
        {
            Compress(data[..BlockSize]);
            data = data[BlockSize..];
        }
        data.CopyTo(_buffer);
        _buffered = data.Length;
    }

    public void Finish(Span<byte> dest)
    {
        var bits = (ulong)_length * 8;
        Span<byte> tail = stackalloc byte[BlockSize * 2];
        tail.Clear();
        _buffer.AsSpan(0, _buffered).CopyTo(tail);
        tail[_buffered] = 0x80;
        var total = _buffered + 9 <= BlockSize ? BlockSize : BlockSize * 2;
        BinaryPrimitives.WriteUInt64BigEndian(tail[(total - 8)..], bits);
        Compress(tail[..BlockSize]);
        if (total > BlockSize) Compress(tail[BlockSize..total]);
        for (var i = 0; i < 8; i++) BinaryPrimitives.WriteUInt32BigEndian(dest[(i * 4)..], _h[i]);
    }

    private void Compress(ReadOnlySpan<byte> block)
    {
        Span<uint> w = stackalloc uint[64];
        for (var i = 0; i < 16; i++) w[i] = BinaryPrimitives.ReadUInt32BigEndian(block[(i * 4)..]);
        for (var i = 16; i < 64; i++)
        {
            uint s0 = BitOperations.RotateRight(w[i - 15], 7) ^ BitOperations.RotateRight(w[i - 15], 18) ^ (w[i - 15] >> 3);
            uint s1 = BitOperations.RotateRight(w[i - 2], 17) ^ BitOperations.RotateRight(w[i - 2], 19) ^ (w[i - 2] >> 10);
            w[i] = w[i - 16] + s0 + w[i - 7] + s1;
        }
        uint a = _h[0], b = _h[1], c = _h[2], d = _h[3], e = _h[4], f = _h[5], g = _h[6], h = _h[7];
        for (var i = 0; i < 64; i++)
        {
            uint S1 = BitOperations.RotateRight(e, 6) ^ BitOperations.RotateRight(e, 11) ^ BitOperations.RotateRight(e, 25);
            uint ch = (e & f) ^ (~e & g);
            uint t1 = h + S1 + ch + K[i] + w[i];
            uint S0 = BitOperations.RotateRight(a, 2) ^ BitOperations.RotateRight(a, 13) ^ BitOperations.RotateRight(a, 22);
            uint maj = (a & b) ^ (a & c) ^ (b & c);
            uint t2 = S0 + maj;
            h = g; g = f; f = e; e = d + t1; d = c; c = b; b = a; a = t1 + t2;
        }
        _h[0] += a; _h[1] += b; _h[2] += c; _h[3] += d; _h[4] += e; _h[5] += f; _h[6] += g; _h[7] += h;
    }
}

/// <summary>
/// SHA-512 and SHA-384 (FIPS 180-4), for verifying OAuth2 id_tokens (RS384/RS512/PS384/PS512 and Ed25519). Without
/// OpenSSL, like <see cref="Sha256"/>.
/// </summary>
internal sealed class Sha512
{
    public const int BlockSize = 128;

    private static readonly ulong[] K =
    [
        0x428a2f98d728ae22, 0x7137449123ef65cd, 0xb5c0fbcfec4d3b2f, 0xe9b5dba58189dbbc, 0x3956c25bf348b538, 0x59f111f1b605d019,
        0x923f82a4af194f9b, 0xab1c5ed5da6d8118, 0xd807aa98a3030242, 0x12835b0145706fbe, 0x243185be4ee4b28c, 0x550c7dc3d5ffb4e2,
        0x72be5d74f27b896f, 0x80deb1fe3b1696b1, 0x9bdc06a725c71235, 0xc19bf174cf692694, 0xe49b69c19ef14ad2, 0xefbe4786384f25e3,
        0x0fc19dc68b8cd5b5, 0x240ca1cc77ac9c65, 0x2de92c6f592b0275, 0x4a7484aa6ea6e483, 0x5cb0a9dcbd41fbd4, 0x76f988da831153b5,
        0x983e5152ee66dfab, 0xa831c66d2db43210, 0xb00327c898fb213f, 0xbf597fc7beef0ee4, 0xc6e00bf33da88fc2, 0xd5a79147930aa725,
        0x06ca6351e003826f, 0x142929670a0e6e70, 0x27b70a8546d22ffc, 0x2e1b21385c26c926, 0x4d2c6dfc5ac42aed, 0x53380d139d95b3df,
        0x650a73548baf63de, 0x766a0abb3c77b2a8, 0x81c2c92e47edaee6, 0x92722c851482353b, 0xa2bfe8a14cf10364, 0xa81a664bbc423001,
        0xc24b8b70d0f89791, 0xc76c51a30654be30, 0xd192e819d6ef5218, 0xd69906245565a910, 0xf40e35855771202a, 0x106aa07032bbd1b8,
        0x19a4c116b8d2d0c8, 0x1e376c085141ab53, 0x2748774cdf8eeb99, 0x34b0bcb5e19b48a8, 0x391c0cb3c5c95a63, 0x4ed8aa4ae3418acb,
        0x5b9cca4f7763e373, 0x682e6ff3d6b2b8a3, 0x748f82ee5defb2fc, 0x78a5636f43172f60, 0x84c87814a1f0ab72, 0x8cc702081a6439ec,
        0x90befffa23631e28, 0xa4506cebde82bde9, 0xbef9a3f7b2c67915, 0xc67178f2e372532b, 0xca273eceea26619c, 0xd186b8c721c0c207,
        0xeada7dd6cde0eb1e, 0xf57d4f7fee6ed178, 0x06f067aa72176fba, 0x0a637dc5a2c898a6, 0x113f9804bef90dae, 0x1b710b35131c471b,
        0x28db77f523047d84, 0x32caab7b40c72493, 0x3c9ebe0a15c9bebc, 0x431d67c49c100d4c, 0x4cc5d4becb3e42b6, 0x597f299cfc657e2a,
        0x5fcb6fab3ad6faec, 0x6c44198c4a475817,
    ];

    private readonly ulong[] _h = new ulong[8];
    private readonly byte[] _buffer = new byte[BlockSize];
    private readonly bool _is384;
    private int _buffered;
    private long _length;

    private Sha512(bool is384) { _is384 = is384; Reset(); }

    public static Sha512 Create512() => new(false);
    public static Sha512 Create384() => new(true);

    /// <summary>The digest size in bytes: 64, or 48 for SHA-384.</summary>
    public int HashSize => _is384 ? 48 : 64;

    public static byte[] Hash512(ReadOnlySpan<byte> data) { var s = Create512(); s.Append(data); return s.Finish(); }
    public static byte[] Hash384(ReadOnlySpan<byte> data) { var s = Create384(); s.Append(data); return s.Finish(); }

    public void Reset()
    {
        if (_is384)
        {
            _h[0] = 0xcbbb9d5dc1059ed8; _h[1] = 0x629a292a367cd507; _h[2] = 0x9159015a3070dd17; _h[3] = 0x152fecd8f70e5939;
            _h[4] = 0x67332667ffc00b31; _h[5] = 0x8eb44a8768581511; _h[6] = 0xdb0c2e0d64f98fa7; _h[7] = 0x47b5481dbefa4fa4;
        }
        else
        {
            _h[0] = 0x6a09e667f3bcc908; _h[1] = 0xbb67ae8584caa73b; _h[2] = 0x3c6ef372fe94f82b; _h[3] = 0xa54ff53a5f1d36f1;
            _h[4] = 0x510e527fade682d1; _h[5] = 0x9b05688c2b3e6c1f; _h[6] = 0x1f83d9abfb41bd6b; _h[7] = 0x5be0cd19137e2179;
        }
        _buffered = 0;
        _length = 0;
    }

    public void Append(ReadOnlySpan<byte> data)
    {
        _length += data.Length;
        if (_buffered > 0)
        {
            var take = Math.Min(BlockSize - _buffered, data.Length);
            data[..take].CopyTo(_buffer.AsSpan(_buffered));
            _buffered += take;
            data = data[take..];
            if (_buffered < BlockSize) return;
            Compress(_buffer);
            _buffered = 0;
        }
        while (data.Length >= BlockSize)
        {
            Compress(data[..BlockSize]);
            data = data[BlockSize..];
        }
        data.CopyTo(_buffer);
        _buffered = data.Length;
    }

    public byte[] Finish()
    {
        // The message length is a 128-bit big-endian bit count; messages here are far below 2^61 bytes.
        var bits = (ulong)_length * 8;
        Span<byte> tail = stackalloc byte[BlockSize * 2];
        tail.Clear();
        _buffer.AsSpan(0, _buffered).CopyTo(tail);
        tail[_buffered] = 0x80;
        var total = _buffered + 17 <= BlockSize ? BlockSize : BlockSize * 2;
        BinaryPrimitives.WriteUInt64BigEndian(tail[(total - 16)..], (ulong)_length >> 61);
        BinaryPrimitives.WriteUInt64BigEndian(tail[(total - 8)..], bits);
        Compress(tail[..BlockSize]);
        if (total > BlockSize) Compress(tail[BlockSize..total]);
        var full = new byte[64];
        for (var i = 0; i < 8; i++) BinaryPrimitives.WriteUInt64BigEndian(full.AsSpan(i * 8), _h[i]);
        return _is384 ? full[..48] : full;
    }

    private void Compress(ReadOnlySpan<byte> block)
    {
        Span<ulong> w = stackalloc ulong[80];
        for (var i = 0; i < 16; i++) w[i] = BinaryPrimitives.ReadUInt64BigEndian(block[(i * 8)..]);
        for (var i = 16; i < 80; i++)
        {
            ulong s0 = BitOperations.RotateRight(w[i - 15], 1) ^ BitOperations.RotateRight(w[i - 15], 8) ^ (w[i - 15] >> 7);
            ulong s1 = BitOperations.RotateRight(w[i - 2], 19) ^ BitOperations.RotateRight(w[i - 2], 61) ^ (w[i - 2] >> 6);
            w[i] = w[i - 16] + s0 + w[i - 7] + s1;
        }
        ulong a = _h[0], b = _h[1], c = _h[2], d = _h[3], e = _h[4], f = _h[5], g = _h[6], h = _h[7];
        for (var i = 0; i < 80; i++)
        {
            ulong S1 = BitOperations.RotateRight(e, 14) ^ BitOperations.RotateRight(e, 18) ^ BitOperations.RotateRight(e, 41);
            ulong ch = (e & f) ^ (~e & g);
            ulong t1 = h + S1 + ch + K[i] + w[i];
            ulong S0 = BitOperations.RotateRight(a, 28) ^ BitOperations.RotateRight(a, 34) ^ BitOperations.RotateRight(a, 39);
            ulong maj = (a & b) ^ (a & c) ^ (b & c);
            ulong t2 = S0 + maj;
            h = g; g = f; f = e; e = d + t1; d = c; c = b; b = a; a = t1 + t2;
        }
        _h[0] += a; _h[1] += b; _h[2] += c; _h[3] += d; _h[4] += e; _h[5] += f; _h[6] += g; _h[7] += h;
    }
}
