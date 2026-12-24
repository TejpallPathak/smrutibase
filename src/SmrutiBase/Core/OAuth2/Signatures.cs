using System.Numerics;
using System.Security.Cryptography;

namespace SmrutiBase.OAuth2;

/// <summary>
/// Signature checks for OAuth2 id_tokens, following Go's crypto/rsa and crypto/ed25519 (what PocketBase uses through
/// golang-jwt): RSA PKCS#1 v1.5 and PSS (salt length detected) with SHA-256/384/512, and Ed25519 (cofactorless, the
/// encoded R compared byte for byte, S must be canonical, non-canonical public keys accepted). Managed code on
/// BigInteger: no OpenSSL, as for the rest of <see cref="Crypto"/>. Only public data is checked, so constant time
/// isn't needed.
/// </summary>
internal static class Signatures
{
    internal sealed record RsaKey(BigInteger N, BigInteger E)
    {
        public int Size => (int)((N.GetBitLength() + 7) / 8);
    }

    public static byte[] Hash(string name, ReadOnlySpan<byte> data) => name switch
    {
        "SHA256" => Sha256Of(data),
        "SHA384" => Sha512.Hash384(data),
        _ => Sha512.Hash512(data),
    };

    private static byte[] Sha256Of(ReadOnlySpan<byte> data)
    {
        var s = new Sha256();
        s.Append(data);
        var d = new byte[32];
        s.Finish(d);
        return d;
    }

    /// <summary>Go's checks on an RSA public key before any operation (crypto/rsa, Go 1.24+).</summary>
    private static string? CheckKey(RsaKey key)
    {
        if (key.N.Sign <= 0) return "crypto/rsa: missing public modulus";
        if (key.N.IsEven) return "crypto/rsa: public modulus is even";
        if (key.N.GetBitLength() < 1024) return $"crypto/rsa: {key.N.GetBitLength()}-bit keys are insecure (see https://go.dev/pkg/crypto/rsa#hdr-Minimum_key_size)";
        if (key.E < 2) return "crypto/rsa: public exponent too small";
        if (key.E.IsEven) return "crypto/rsa: public exponent is even";
        if (key.E > int.MaxValue) return "crypto/rsa: public exponent too large";
        return null;
    }

    /// <summary>sig^e mod n as k big-endian bytes, or null when the signature doesn't fit the key.</summary>
    private static byte[]? Encrypt(RsaKey key, byte[] sig)
    {
        var k = key.Size;
        if (sig.Length != k) return null;
        var c = new BigInteger(sig, isUnsigned: true, isBigEndian: true);
        if (c >= key.N) return null;
        var m = BigInteger.ModPow(c, key.E, key.N).ToByteArray(isUnsigned: true, isBigEndian: true);
        var em = new byte[k];
        m.CopyTo(em, k - m.Length);
        return em;
    }

    private static readonly Dictionary<string, byte[]> DigestInfo = new()
    {
        ["SHA256"] = [0x30, 0x31, 0x30, 0x0d, 0x06, 0x09, 0x60, 0x86, 0x48, 0x01, 0x65, 0x03, 0x04, 0x02, 0x01, 0x05, 0x00, 0x04, 0x20],
        ["SHA384"] = [0x30, 0x41, 0x30, 0x0d, 0x06, 0x09, 0x60, 0x86, 0x48, 0x01, 0x65, 0x03, 0x04, 0x02, 0x02, 0x05, 0x00, 0x04, 0x30],
        ["SHA512"] = [0x30, 0x51, 0x30, 0x0d, 0x06, 0x09, 0x60, 0x86, 0x48, 0x01, 0x65, 0x03, 0x04, 0x02, 0x03, 0x05, 0x00, 0x04, 0x40],
    };

    /// <summary>rsa.VerifyPKCS1v15: null when valid, else the error.</summary>
    public static string? VerifyPkcs1(RsaKey key, string hash, byte[] signed, byte[] sig)
    {
        if (CheckKey(key) is { } keyError) return keyError;
        var digest = Hash(hash, signed);
        var prefix = DigestInfo[hash];
        var k = key.Size;
        var tLen = prefix.Length + digest.Length;
        if (k < tLen + 11) return "crypto/rsa: verification error";
        if (Encrypt(key, sig) is not { } em) return "crypto/rsa: verification error";
        var expected = new byte[k];
        expected[1] = 1;
        for (var i = 2; i < k - tLen - 1; i++) expected[i] = 0xff;
        prefix.CopyTo(expected, k - tLen);
        digest.CopyTo(expected, k - digest.Length);
        return CryptographicOperations.FixedTimeEquals(em, expected) ? null : "crypto/rsa: verification error";
    }

    /// <summary>rsa.VerifyPSS with PSSSaltLengthAuto and MGF1 over the same hash: null when valid, else the error.</summary>
    public static string? VerifyPss(RsaKey key, string hash, byte[] signed, byte[] sig)
    {
        const string Fail = "crypto/rsa: verification error";
        if (CheckKey(key) is { } keyError) return keyError;
        var mHash = Hash(hash, signed);
        var hLen = mHash.Length;
        if (Encrypt(key, sig) is not { } full) return Fail;
        var emBits = (int)key.N.GetBitLength() - 1;
        var emLen = (emBits + 7) / 8;
        // The encrypted value has k bytes; when emBits is a multiple of 8 the first one must be zero.
        if (full.Length > emLen)
        {
            if (full[0] != 0) return Fail;
            full = full[1..];
        }
        var em = full;
        if (emLen < hLen + 2) return Fail;
        if (em[emLen - 1] != 0xbc) return Fail;
        var db = em[..(emLen - hLen - 1)];
        var h = em[(emLen - hLen - 1)..(emLen - 1)];
        var bitMask = (byte)(0xff >> (8 * emLen - emBits));
        if ((em[0] & ~bitMask) != 0) return Fail;
        var mask = Mgf1(hash, h, db.Length);
        for (var i = 0; i < db.Length; i++) db[i] ^= mask[i];
        db[0] &= bitMask;
        var psLen = Array.IndexOf(db, (byte)1);
        if (psLen < 0) return Fail;
        var sLen = db.Length - psLen - 1;
        for (var i = 0; i < psLen; i++) if (db[i] != 0) return Fail;
        var mPrime = new byte[8 + hLen + sLen];
        mHash.CopyTo(mPrime, 8);
        db.AsSpan(db.Length - sLen).CopyTo(mPrime.AsSpan(8 + hLen));
        return Hash(hash, mPrime).AsSpan().SequenceEqual(h) ? null : Fail;
    }

    private static byte[] Mgf1(string hash, byte[] seed, int length)
    {
        var output = new byte[length];
        var input = new byte[seed.Length + 4];
        seed.CopyTo(input, 0);
        var done = 0;
        for (uint counter = 0; done < length; counter++)
        {
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(input.AsSpan(seed.Length), counter);
            var block = Hash(hash, input);
            var take = Math.Min(block.Length, length - done);
            block.AsSpan(0, take).CopyTo(output.AsSpan(done));
            done += take;
        }
        return output;
    }

    // ---- Ed25519 (RFC 8032 verification, as Go's crypto/ed25519 does it) ----

    private static readonly BigInteger P = BigInteger.Pow(2, 255) - 19;
    private static readonly BigInteger L = BigInteger.Pow(2, 252) + BigInteger.Parse("27742317777372353535851937790883648493");
    private static readonly BigInteger D = Mod(-121665 * Inv(121666));
    private static readonly BigInteger D2 = Mod(2 * D);
    private static readonly BigInteger SqrtM1 = BigInteger.ModPow(2, (P - 1) / 4, P);
    private static readonly Point Base = Affine(
        BigInteger.Parse("15112221349535400772501151409588531511454012693041857206046113283949847762202"),
        BigInteger.Parse("46316835694926478169428394003475163141307993866256225615783033603165251855960"));
    private static readonly Point Identity = new(0, 1, 1, 0);

    private readonly record struct Point(BigInteger X, BigInteger Y, BigInteger Z, BigInteger T);

    private static BigInteger Mod(BigInteger a) { var r = a % P; return r.Sign < 0 ? r + P : r; }
    private static BigInteger Inv(BigInteger a) => BigInteger.ModPow(Mod(a), P - 2, P);
    private static Point Affine(BigInteger x, BigInteger y) => new(x, y, 1, Mod(x * y));

    // The unified addition for a = -1 (RFC 8032 section 5.1.4); it also doubles.
    private static Point Add(Point p, Point q)
    {
        var a = Mod((p.Y - p.X) * (q.Y - q.X));
        var b = Mod((p.Y + p.X) * (q.Y + q.X));
        var c = Mod(p.T * D2 * q.T);
        var d = Mod(p.Z * 2 * q.Z);
        BigInteger e = b - a, f = d - c, g = d + c, h = b + a;
        return new Point(Mod(e * f), Mod(g * h), Mod(f * g), Mod(e * h));
    }

    private static Point Mul(BigInteger s, Point p)
    {
        var r = Identity;
        for (var i = (int)s.GetBitLength() - 1; i >= 0; i--)
        {
            r = Add(r, r);
            if (!(s >> i).IsEven) r = Add(r, p);
        }
        return r;
    }

    private static Point Negate(Point p) => new(Mod(-p.X), p.Y, p.Z, Mod(-p.T));

    private static byte[] Encode(Point p)
    {
        var zi = Inv(p.Z);
        var x = Mod(p.X * zi);
        var y = Mod(p.Y * zi);
        var bytes = new byte[32];
        y.ToByteArray(isUnsigned: true, isBigEndian: false).CopyTo(bytes, 0);
        if (!x.IsEven) bytes[31] |= 0x80;
        return bytes;
    }

    /// <summary>Go's edwards25519 Point.SetBytes: the top bit is x's sign, y is reduced (non-canonical accepted).</summary>
    private static Point? Decode(ReadOnlySpan<byte> s)
    {
        var raw = s.ToArray();
        var sign = raw[31] >> 7;
        raw[31] &= 0x7f;
        var y = Mod(new BigInteger(raw, isUnsigned: true, isBigEndian: false));
        var y2 = Mod(y * y);
        var u = Mod(y2 - 1);
        var v = Mod(D * y2 + 1);
        var v3 = Mod(v * v * v);
        var x = Mod(u * v3 * BigInteger.ModPow(Mod(u * v3 * v3 * v), (P - 5) / 8, P));
        var vx2 = Mod(v * x * x);
        if (vx2 == u) { }
        else if (vx2 == Mod(-u)) x = Mod(x * SqrtM1);
        else return null;
        if ((int)(x % 2) != sign) x = Mod(-x);
        return Affine(x, y);
    }

    /// <summary>ed25519.Verify: null when valid, else the error.</summary>
    public static string? VerifyEd25519(byte[] publicKey, byte[] signed, byte[] sig)
    {
        const string Fail = "ed25519: verification error";
        if (publicKey.Length != 32) return "ed25519: bad public key length: " + publicKey.Length;
        if (sig.Length != 64 || (sig[63] & 224) != 0) return Fail;
        if (Decode(publicKey) is not { } a) return Fail;
        var s = new BigInteger(sig.AsSpan(32), isUnsigned: true, isBigEndian: false);
        if (s >= L) return Fail;
        var h = Sha512.Create512();
        h.Append(sig.AsSpan(0, 32));
        h.Append(publicKey);
        h.Append(signed);
        var k = new BigInteger(h.Finish(), isUnsigned: true, isBigEndian: false) % L;
        var r = Add(Mul(s, Base), Mul(k, Negate(a)));
        return Encode(r).AsSpan().SequenceEqual(sig.AsSpan(0, 32)) ? null : Fail;
    }

    /// <summary>
    /// ES256 as golang-jwt signs it (Apple's client secret): ECDSA on P-256 over SHA-256, a fresh random nonce
    /// from <see cref="Crypto.Fill"/>, r and s as 32 big-endian bytes each. The arithmetic isn't constant time; it
    /// signs only with a key the superuser has just sent, once per request.
    /// </summary>
    public static byte[] SignEs256(BigInteger d, ReadOnlySpan<byte> data)
    {
        if (d.Sign <= 0 || d >= P256.N) throw new ArgumentException("crypto/ecdsa: invalid private key");
        var e = new BigInteger(Sha256Of(data), isUnsigned: true, isBigEndian: true);
        Span<byte> random = stackalloc byte[32];
        while (true)
        {
            Crypto.Fill(random);
            var k = new BigInteger(random, isUnsigned: true, isBigEndian: true);
            if (k.IsZero || k >= P256.N) continue;
            var (x, _) = P256.Affine(P256.Mul(k, P256.G));
            var r = x % P256.N;
            if (r.IsZero) continue;
            var s = BigInteger.ModPow(k, P256.N - 2, P256.N) * (e + r * d) % P256.N;
            if (s.IsZero) continue;
            var sig = new byte[64];
            var rb = r.ToByteArray(isUnsigned: true, isBigEndian: true);
            var sb = s.ToByteArray(isUnsigned: true, isBigEndian: true);
            rb.CopyTo(sig, 32 - rb.Length);
            sb.CopyTo(sig, 64 - sb.Length);
            return sig;
        }
    }

    /// <summary>The public point of a P-256 private key, as 32-byte big-endian x and y.</summary>
    public static (byte[] X, byte[] Y) P256PublicKey(BigInteger d)
    {
        var (x, y) = P256.Affine(P256.Mul(d, P256.G));
        static byte[] Fixed(BigInteger v) { var b = v.ToByteArray(isUnsigned: true, isBigEndian: true); var o = new byte[32]; b.CopyTo(o, 32 - b.Length); return o; }
        return (Fixed(x), Fixed(y));
    }

    /// <summary>NIST P-256 (a = -3) in Jacobian coordinates; Z = 0 is the point at infinity.</summary>
    internal static class P256
    {
        public static readonly BigInteger Prime = Hex("ffffffff00000001000000000000000000000000ffffffffffffffffffffffff");
        public static readonly BigInteger N = Hex("ffffffff00000000ffffffffffffffffbce6faada7179e84f3b9cac2fc632551");
        public static readonly BigInteger B = Hex("5ac635d8aa3a93e7b3ebbd55769886bc651d06b0cc53b0f63bce3c3e27d2604b");
        public static readonly BigInteger Gx = Hex("6b17d1f2e12c4247f8bce6e563a440f277037d812deb33a0f4a13945d898c296");
        public static readonly BigInteger Gy = Hex("4fe342e2fe1a7f9b8ee7eb4a7c0f9e162bce33576b315ececbb6406837bf51f5");
        public static readonly (BigInteger X, BigInteger Y, BigInteger Z) G = (Gx, Gy, 1);

        private static BigInteger Hex(string h) => BigInteger.Parse("0" + h, System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture);
        private static BigInteger M(BigInteger a) { var r = a % Prime; return r.Sign < 0 ? r + Prime : r; }

        // dbl-2001-b
        public static (BigInteger X, BigInteger Y, BigInteger Z) Double((BigInteger X, BigInteger Y, BigInteger Z) p)
        {
            if (p.Z.IsZero || p.Y.IsZero) return (0, 1, 0);
            var delta = M(p.Z * p.Z);
            var gamma = M(p.Y * p.Y);
            var beta = M(p.X * gamma);
            var alpha = M(3 * (p.X - delta) * (p.X + delta));
            var x3 = M(alpha * alpha - 8 * beta);
            var z3 = M((p.Y + p.Z) * (p.Y + p.Z) - gamma - delta);
            var y3 = M(alpha * (4 * beta - x3) - 8 * gamma * gamma);
            return (x3, y3, z3);
        }

        // add-2007-bl
        public static (BigInteger X, BigInteger Y, BigInteger Z) Add((BigInteger X, BigInteger Y, BigInteger Z) p, (BigInteger X, BigInteger Y, BigInteger Z) q)
        {
            if (p.Z.IsZero) return q;
            if (q.Z.IsZero) return p;
            var z1z1 = M(p.Z * p.Z);
            var z2z2 = M(q.Z * q.Z);
            var u1 = M(p.X * z2z2);
            var u2 = M(q.X * z1z1);
            var s1 = M(p.Y * q.Z * z2z2);
            var s2 = M(q.Y * p.Z * z1z1);
            var h = M(u2 - u1);
            var r = M(2 * (s2 - s1));
            if (h.IsZero) return r.IsZero ? Double(p) : (0, 1, 0);
            var i = M(4 * h * h);
            var j = M(h * i);
            var v = M(u1 * i);
            var x3 = M(r * r - j - 2 * v);
            var y3 = M(r * (v - x3) - 2 * s1 * j);
            var z3 = M(((p.Z + q.Z) * (p.Z + q.Z) - z1z1 - z2z2) * h);
            return (x3, y3, z3);
        }

        public static (BigInteger X, BigInteger Y, BigInteger Z) Mul(BigInteger k, (BigInteger X, BigInteger Y, BigInteger Z) p)
        {
            (BigInteger X, BigInteger Y, BigInteger Z) r = (0, 1, 0);
            for (var i = (int)k.GetBitLength() - 1; i >= 0; i--)
            {
                r = Double(r);
                if (!(k >> i).IsEven) r = Add(r, p);
            }
            return r;
        }

        public static (BigInteger X, BigInteger Y) Affine((BigInteger X, BigInteger Y, BigInteger Z) p)
        {
            var zi = BigInteger.ModPow(p.Z, Prime - 2, Prime);
            var zi2 = M(zi * zi);
            return (M(p.X * zi2), M(p.Y * zi2 * zi));
        }
    }
}
