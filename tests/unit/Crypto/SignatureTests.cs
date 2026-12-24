using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using SmrutiBase.OAuth2;

namespace SmrutiBase.Tests;

/// <summary>
/// The OAuth2 id_token signature checks and Apple's client secret (Core/OAuth2/Signatures.cs, PemKeys.cs): signatures and
/// keys the platform made, and the RFC 8032 vectors.
/// </summary>
public class SignatureTests
{
    private static byte[] Hex(string h) => Convert.FromHexString(h);
    private static BigInteger Big(byte[]? b) => new(b, isUnsigned: true, isBigEndian: true);

    [Fact]
    public void Rsa_signatures_made_by_the_platform_verify_and_altered_ones_do_not()
    {
        var rnd = new Random(44);
        foreach (var bits in new[] { 1024, 2048, 3072, 4096 })
        {
            using var rsa = RSA.Create(bits);
            var pub = rsa.ExportParameters(false);
            var key = new Signatures.RsaKey(new BigInteger(pub.Modulus, isUnsigned: true, isBigEndian: true), new BigInteger(pub.Exponent, isUnsigned: true, isBigEndian: true));
            foreach (var (name, alg) in new[] { ("SHA256", HashAlgorithmName.SHA256), ("SHA384", HashAlgorithmName.SHA384), ("SHA512", HashAlgorithmName.SHA512) })
            {
                var data = new byte[rnd.Next(0, 300)]; rnd.NextBytes(data);
                var pkcs1 = rsa.SignData(data, alg, RSASignaturePadding.Pkcs1);
                Assert.True(Signatures.VerifyPkcs1(key, name, data, pkcs1) is null, $"rsa {bits} {name} pkcs1 verifies");
                var other = data.Append((byte)1).ToArray();
                Assert.True(Signatures.VerifyPkcs1(key, name, other, pkcs1) is not null, $"rsa {bits} {name} pkcs1 other data");
                pkcs1[^1] ^= 1;
                Assert.True(Signatures.VerifyPkcs1(key, name, data, pkcs1) is not null, $"rsa {bits} {name} pkcs1 altered");
                // PSS with a hash-length salt needs a key of at least 2 * hash + 2 bytes (not SHA-512 on 1024 bits)
                if (bits / 8 < 2 * Signatures.Hash(name, []).Length + 2) continue;
                var pss = rsa.SignData(data, alg, RSASignaturePadding.Pss);
                Assert.True(Signatures.VerifyPss(key, name, data, pss) is null, $"rsa {bits} {name} pss verifies");
                Assert.True(Signatures.VerifyPkcs1(key, name, data, pss) is not null, $"rsa {bits} {name} pss is not pkcs1");
                Assert.True(Signatures.VerifyPss(key, name, other, pss) is not null, $"rsa {bits} {name} pss other data");
                pss[^1] ^= 1;
                Assert.True(Signatures.VerifyPss(key, name, data, pss) is not null, $"rsa {bits} {name} pss altered");
            }
        }
    }

    [Fact]
    public void Ed25519_gives_the_RFC_8032_vectors()
    {
        foreach (var (pk, msgHex, sigHex) in new[]
        {
            ("d75a980182b10ab7d54bfed3c964073a0ee172f3daa62325af021a68f707511a", "",
             "e5564300c360ac729086e2cc806e828a84877f1eb8e5d974d873e065224901555fb8821590a33bacc61e39701cf9b46bd25bf5f0595bbe24655141438e7a100b"),
            ("3d4017c3e843895a92b70aa74d1b7ebc9c982ccf2ec4968cc0cd55f12af4660c", "72",
             "92a009a9f0d4cab8720e820b5f642540a2b27b5416503f8fb3762223ebdb69da085ac1e43e15996e458f3613d0f11d8c387b2eaeb4302aeeb00d291612bb0c00"),
            ("fc51cd8e6218a1a38da47ed00230f0580816ed13ba3303ac5deb911548908025", "af82",
             "6291d657deec24024827e69c3abe01a30ce548a284743a445e3680d7db5ac3ac18ff9b538d16f290ae67f760984dc6594a7c15e9716ed28dc027beceea1ec40a"),
        })
        {
            byte[] pk1 = Hex(pk), m = Hex(msgHex), sig = Hex(sigHex);
            Assert.True(Signatures.VerifyEd25519(pk1, m, sig) is null, $"ed25519 rfc8032 {pk[..8]} verifies");
            Assert.True(Signatures.VerifyEd25519(pk1, [.. m, 0], sig) is not null, $"ed25519 rfc8032 {pk[..8]} other message");
            var bad = (byte[])sig.Clone(); bad[5] ^= 4;
            Assert.True(Signatures.VerifyEd25519(pk1, m, bad) is not null, $"ed25519 rfc8032 {pk[..8]} altered R");
            // S + L encodes the same scalar but must be refused (non-canonical S)
            var l = BigInteger.Pow(2, 252) + BigInteger.Parse("27742317777372353535851937790883648493");
            var sPlusL = new BigInteger(sig.AsSpan(32), isUnsigned: true) + l;
            var big = (byte[])sig.Clone();
            var sBytes = sPlusL.ToByteArray(isUnsigned: true);
            if (sBytes.Length <= 32) { Array.Clear(big, 32, 32); sBytes.CopyTo(big, 32); Assert.True(Signatures.VerifyEd25519(pk1, m, big) is not null, $"ed25519 rfc8032 {pk[..8]} S + L"); }
        }
    }

    [Fact]
    public void Curve_constants_are_the_published_ones()
    {
        // P-256 constants and the curve orders PemKeys knows match the published values (FIPS 186-4, SEC 2) and, where the
        // platform can export a named curve's explicit parameters, the platform's curves. Apple's crypto can't
        // (PlatformNotSupportedException: "Only named curves are supported on this platform"), so macOS checks the published
        // values only.
        static BigInteger HexBig(string h) => BigInteger.Parse("0" + h, System.Globalization.NumberStyles.HexNumber);
        static ECCurve? ExplicitCurve(ECCurve named)
        {
            try { return ECDsa.Create(named).ExportExplicitParameters(false).Curve; }
            catch (PlatformNotSupportedException) { return null; }
        }
        var p256Prime = HexBig("ffffffff00000001000000000000000000000000ffffffffffffffffffffffff");
        var p256B = HexBig("5ac635d8aa3a93e7b3ebbd55769886bc651d06b0cc53b0f63bce3c3e27d2604b");
        var p256N = HexBig("ffffffff00000000ffffffffffffffffbce6faada7179e84f3b9cac2fc632551");
        var p256Gx = HexBig("6b17d1f2e12c4247f8bce6e563a440f277037d812deb33a0f4a13945d898c296");
        var p256Gy = HexBig("4fe342e2fe1a7f9b8ee7eb4a7c0f9e162bce33576b315ececbb6406837bf51f5");
        Assert.True(p256Prime == Signatures.P256.Prime && p256B == Signatures.P256.B && p256N == Signatures.P256.N
              && p256Gx == Signatures.P256.Gx && p256Gy == Signatures.P256.Gy, "p-256 constants");
        if (ExplicitCurve(ECCurve.NamedCurves.nistP256) is { } p256)
        {
            Assert.True(Big(p256.Prime) == p256Prime && Big(p256.B) == p256B && Big(p256.Order) == p256N
                  && Big(p256.G.X) == p256Gx && Big(p256.G.Y) == p256Gy, "p-256 constants match the platform");
        }
        foreach (var (name, order, curve) in new[]
        {
            ("P-256", p256N, ECCurve.NamedCurves.nistP256),
            ("P-384", HexBig("ffffffffffffffffffffffffffffffffffffffffffffffffc7634d81f4372ddf581a0db248b0a77aecec196accc52973"), ECCurve.NamedCurves.nistP384),
            ("P-521", HexBig("01fffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffa51868783bf2f966b7fcc0148f709a5d03bb5c9b8899c47aebb6fb71e91386409"), ECCurve.NamedCurves.nistP521),
        })
        {
            Assert.True(PemKeys.CurveOrder(name) == order, $"{name} order");
            if (ExplicitCurve(curve) is { } c) Assert.True(Big(c.Order) == order, $"{name} order matches the platform");
        }
    }

    [Fact]
    public void Es256_reads_the_platform_s_keys_and_the_platform_verifies_it()
    {
        for (var i = 0; i < 20; i++)
        {
            using var ec = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var ps = ec.ExportParameters(true);
            var key = PemKeys.ParseEcPrivateKeyFromPem(Encoding.ASCII.GetBytes(ec.ExportPkcs8PrivateKeyPem()));
            var sec1 = PemKeys.ParseEcPrivateKeyFromPem(Encoding.ASCII.GetBytes(ec.ExportECPrivateKeyPem()));
            Assert.True(key.Curve == "P-256" && key.D == Big(ps.D) && sec1.D == key.D, $"es256 #{i} pem parse");
            var (x, y) = Signatures.P256PublicKey(key.D);
            Assert.True(x.AsSpan().SequenceEqual(ps.Q.X) && y.AsSpan().SequenceEqual(ps.Q.Y), $"es256 #{i} public key");
            var data = new byte[1 + i * 37];
            Crypto.Fill(data);
            var sig = Signatures.SignEs256(key.D, data);
            Assert.True(sig.Length == 64 && ec.VerifyData(data, sig, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation), $"es256 #{i} verifies");
            Assert.True(!ec.VerifyData((byte[])[.. data, 0], sig, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation), $"es256 #{i} other data");
            sig[^1] ^= 1;
            Assert.True(!ec.VerifyData(data, sig, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation), $"es256 #{i} altered");
        }
        using (var ec384 = ECDsa.Create(ECCurve.NamedCurves.nistP384))
            Assert.True(PemKeys.ParseEcPrivateKeyFromPem(Encoding.ASCII.GetBytes(ec384.ExportPkcs8PrivateKeyPem())).Curve == "P-384", "p-384 pem parse");
        using (var rsaKey = RSA.Create(2048))
        {
            var refused = Assert.Throws<PemKeyException>(() => PemKeys.ParseEcPrivateKeyFromPem(Encoding.ASCII.GetBytes(rsaKey.ExportPkcs8PrivateKeyPem())));
            Assert.Equal("key is not a valid ECDSA private key", refused.Message);
        }
    }
}
