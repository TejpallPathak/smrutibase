// Verifies SmrutiBase.Crypto: SHA-256, SHA-384 and SHA-512 (FIPS 180-4 vectors), HMAC-SHA256 (RFC 4231 vectors),
// MD5 (RFC 1321), all against the platform implementation on random inputs, bcrypt salts (format + BCrypt.Net round
// trip), random strings; and the OAuth2 id_token signature checks (Core/OAuth2/Signatures.cs): RSA PKCS#1 v1.5 and
// PSS against signatures made by the platform, Ed25519 against the RFC 8032 vectors; and Apple's client secret: ES256
// signatures (verified by the platform's ECDsa), the P-256 constants, and PEM keys exported by the platform (PemKeys.cs).
// For $security (B9 phase 2 step 4): HMAC-SHA512 (RFC 4231), AES-GCM (Core/AesGcm.cs) against the test vectors of the
// GCM specification and the platform's AES-GCM, and Go's base64 encoder (Core/GoBase64.cs) against .NET's.
using System.Diagnostics;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using SmrutiBase;
using SmrutiBase.OAuth2;

var failures = 0;
void Check(bool ok, string what) { if (!ok) { failures++; Console.WriteLine("FAIL " + what); } }
static byte[] Hex(string h) => Convert.FromHexString(h);

// SHA-256 vectors (FIPS 180-4 examples).
string Sha(byte[] data) { var s = new Sha256(); s.Append(data); var d = new byte[32]; s.Finish(d); return Convert.ToHexStringLower(d); }
Check(Sha([]) == "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855", "sha256 empty");
Check(Sha("abc"u8.ToArray()) == "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad", "sha256 abc");
Check(Sha("abcdbcdecdefdefgefghfghighijhijkijkljklmklmnlmnomnopnopq"u8.ToArray()) == "248d6a61d20638b8e5c026930c3e6039a33ce45964ff2167f6ecedd419db06c1", "sha256 448-bit");
Check(Sha(Enumerable.Repeat((byte)'a', 1_000_000).ToArray()) == "cdc76e5c9914fb9281a1c7e284d73e67f1809a48a497200e046d39ccc7112cd0", "sha256 million a");

// HMAC-SHA256: RFC 4231 test cases 1-4, 6, 7.
string Hmac(byte[] k, byte[] d) { var o = new byte[32]; Crypto.HmacSha256(k, d, o); return Convert.ToHexStringLower(o); }
Check(Hmac(Enumerable.Repeat((byte)0x0b, 20).ToArray(), "Hi There"u8.ToArray()) == "b0344c61d8db38535ca8afceaf0bf12b881dc200c9833da726e9376c2e32cff7", "rfc4231 #1");
Check(Hmac("Jefe"u8.ToArray(), "what do ya want for nothing?"u8.ToArray()) == "5bdcc146bf60754e6a042426089575c75a003f089d2739839dec58b964ec3843", "rfc4231 #2");
Check(Hmac(Enumerable.Repeat((byte)0xaa, 20).ToArray(), Enumerable.Repeat((byte)0xdd, 50).ToArray()) == "773ea91e36800e46854db8ebd09181a72959098b3ef8c122d9635514ced565fe", "rfc4231 #3");
Check(Hmac(Hex("0102030405060708090a0b0c0d0e0f10111213141516171819"), Enumerable.Repeat((byte)0xcd, 50).ToArray()) == "82558a389a443c0ea4cc819899f2083a85f0faa3e578f8077a2e3ff46729665b", "rfc4231 #4");
Check(Hmac(Enumerable.Repeat((byte)0xaa, 131).ToArray(), "Test Using Larger Than Block-Size Key - Hash Key First"u8.ToArray()) == "60e431591ee0b67f0d8a26aacbf5b77f8e0bc6213728c5140546040f0ee37f54", "rfc4231 #6");
Check(Hmac(Enumerable.Repeat((byte)0xaa, 131).ToArray(), "This is a test using a larger than block-size key and a larger than block-size data. The key needs to be hashed before being used by the HMAC algorithm."u8.ToArray()) == "9b09ffa71b942fcb27635fbcd5b0e944bfdc63644f0713938a7f51535c3a35e2", "rfc4231 #7");

// MD5 (RFC 1321 appendix A.5), used only for PocketBase's sign-in origin fingerprints.
string Md5(string text) => Crypto.Md5Hex(System.Text.Encoding.ASCII.GetBytes(text));
Check(Md5("") == "d41d8cd98f00b204e9800998ecf8427e", "md5 empty");
Check(Md5("a") == "0cc175b9c0f1b6a831c399e269772661", "md5 a");
Check(Md5("abc") == "900150983cd24fb0d6963f7d28e17f72", "md5 abc");
Check(Md5("message digest") == "f96b697d7cb7938d525a2f31aaf161d0", "md5 message digest");
Check(Md5("abcdefghijklmnopqrstuvwxyz") == "c3fcd3d76192e4007dfb496cca67e13b", "md5 alphabet");
Check(Md5("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789") == "d174ab98d277d9f5a5611c2c9f419d9f", "md5 alphanumeric");
Check(Md5("12345678901234567890123456789012345678901234567890123456789012345678901234567890") == "57edf4a22be3c955ac49da2e2107b67a", "md5 80 digits");

// Against the platform implementation (CNG / CommonCrypto / OpenSSL) on random sizes around block edges.
var rnd = new Random(42);
for (var i = 0; i < 5000; i++)
{
    var key = new byte[rnd.Next(0, 200)]; rnd.NextBytes(key);
    var data = new byte[rnd.Next(0, 400)]; rnd.NextBytes(data);
    Check(Hmac(key, data) == Convert.ToHexStringLower(HMACSHA256.HashData(key, data)), $"hmac random #{i} key {key.Length} data {data.Length}");
    Check(Sha(data) == Convert.ToHexStringLower(SHA256.HashData(data)), $"sha random #{i} data {data.Length}");
    Check(Crypto.Md5Hex(data) == Convert.ToHexStringLower(MD5.HashData(data)), $"md5 random #{i} data {data.Length}");
    Check(Convert.ToHexStringLower(Sha512.Hash512(data)) == Convert.ToHexStringLower(SHA512.HashData(data)), $"sha512 random #{i} data {data.Length}");
    Check(Convert.ToHexStringLower(Sha512.Hash384(data)) == Convert.ToHexStringLower(SHA384.HashData(data)), $"sha384 random #{i} data {data.Length}");
}

// The incremental MD5 the blob writers use (a file's MD5 in its attributes): fed in random pieces, then reused after Reset.
var md5 = new Md5();
for (var i = 0; i < 2000; i++)
{
    var data = new byte[rnd.Next(0, 1000)]; rnd.NextBytes(data);
    md5.Reset();
    for (var at = 0; at < data.Length;)
    {
        var n = Math.Min(rnd.Next(0, 130), data.Length - at);
        md5.Append(data.AsSpan(at, n));
        at += n;
    }
    Check(Convert.ToHexStringLower(md5.Finish()) == Convert.ToHexStringLower(MD5.HashData(data)), $"md5 pieces #{i} data {data.Length}");
}

// SHA-512 and SHA-384 vectors (FIPS 180-4 examples), also fed in pieces.
string S512(byte[] d) => Convert.ToHexStringLower(Sha512.Hash512(d));
string S384(byte[] d) => Convert.ToHexStringLower(Sha512.Hash384(d));
var long896 = "abcdefghbcdefghicdefghijdefghijkefghijklfghijklmghijklmnhijklmnoijklmnopjklmnopqklmnopqrlmnopqrsmnopqrstnopqrstu"u8.ToArray();
var millionA = Enumerable.Repeat((byte)'a', 1_000_000).ToArray();
Check(S512([]) == "cf83e1357eefb8bdf1542850d66d8007d620e4050b5715dc83f4a921d36ce9ce47d0d13c5d85f2b0ff8318d2877eec2f63b931bd47417a81a538327af927da3e", "sha512 empty");
Check(S512("abc"u8.ToArray()) == "ddaf35a193617abacc417349ae20413112e6fa4e89a97ea20a9eeee64b55d39a2192992a274fc1a836ba3c23a3feebbd454d4423643ce80e2a9ac94fa54ca49f", "sha512 abc");
Check(S512(long896) == "8e959b75dae313da8cf4f72814fc143f8f7779c6eb9f7fa17299aeadb6889018501d289e4900f7e4331b99dec4b5433ac7d329eeb6dd26545e96e55b874be909", "sha512 896-bit");
Check(S512(millionA) == "e718483d0ce769644e2e42c7bc15b4638e1f98b13b2044285632a803afa973ebde0ff244877ea60a4cb0432ce577c31beb009c5c2c49aa2e4eadb217ad8cc09b", "sha512 million a");
Check(S384([]) == "38b060a751ac96384cd9327eb1b1e36a21fdb71114be07434c0cc7bf63f6e1da274edebfe76f65fbd51ad2f14898b95b", "sha384 empty");
Check(S384("abc"u8.ToArray()) == "cb00753f45a35e8bb5a03d699ac65007272c32ab0eded1631a8b605a43ff5bed8086072ba1e7cc2358baeca134c825a7", "sha384 abc");
Check(S384(long896) == "09330c33f71147e83d192fc782cd1b4753111b173b3b05d22fa08086e3b0f712fcc7c71a557e2db966c3e9fa91746039", "sha384 896-bit");
Check(S384(millionA) == "9d0e1809716474cb086e834e310a4a1ced149e9c00f248527972cec5704c2a5b07b8b3dc38ecc4ebae97ddd87f3d8985", "sha384 million a");
{
    var pieces = Sha512.Create512();
    for (var i = 0; i < millionA.Length; i += 997) pieces.Append(millionA.AsSpan(i, Math.Min(997, millionA.Length - i)));
    Check(Convert.ToHexStringLower(pieces.Finish()) == S512(millionA), "sha512 in pieces");
}

// RSA: signatures made by the platform (PKCS#1 v1.5, and PSS with the hash-length salt) verify; altered ones don't.
foreach (var bits in new[] { 1024, 2048, 3072, 4096 })
{
    using var rsa = RSA.Create(bits);
    var pub = rsa.ExportParameters(false);
    var key = new Signatures.RsaKey(new BigInteger(pub.Modulus, isUnsigned: true, isBigEndian: true), new BigInteger(pub.Exponent, isUnsigned: true, isBigEndian: true));
    foreach (var (name, alg) in new[] { ("SHA256", HashAlgorithmName.SHA256), ("SHA384", HashAlgorithmName.SHA384), ("SHA512", HashAlgorithmName.SHA512) })
    {
        var data = new byte[rnd.Next(0, 300)]; rnd.NextBytes(data);
        var pkcs1 = rsa.SignData(data, alg, RSASignaturePadding.Pkcs1);
        Check(Signatures.VerifyPkcs1(key, name, data, pkcs1) is null, $"rsa {bits} {name} pkcs1 verifies");
        var other = data.Append((byte)1).ToArray();
        Check(Signatures.VerifyPkcs1(key, name, other, pkcs1) is not null, $"rsa {bits} {name} pkcs1 other data");
        pkcs1[^1] ^= 1;
        Check(Signatures.VerifyPkcs1(key, name, data, pkcs1) is not null, $"rsa {bits} {name} pkcs1 altered");
        // PSS with a hash-length salt needs a key of at least 2 * hash + 2 bytes (not SHA-512 on 1024 bits)
        if (bits / 8 < 2 * Signatures.Hash(name, []).Length + 2) continue;
        var pss = rsa.SignData(data, alg, RSASignaturePadding.Pss);
        Check(Signatures.VerifyPss(key, name, data, pss) is null, $"rsa {bits} {name} pss verifies");
        Check(Signatures.VerifyPkcs1(key, name, data, pss) is not null, $"rsa {bits} {name} pss is not pkcs1");
        Check(Signatures.VerifyPss(key, name, other, pss) is not null, $"rsa {bits} {name} pss other data");
        pss[^1] ^= 1;
        Check(Signatures.VerifyPss(key, name, data, pss) is not null, $"rsa {bits} {name} pss altered");
    }
}

// Ed25519: RFC 8032 section 7.1 tests 1-3 verify; another message, an altered signature or S >= L don't.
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
    Check(Signatures.VerifyEd25519(pk1, m, sig) is null, $"ed25519 rfc8032 {pk[..8]} verifies");
    Check(Signatures.VerifyEd25519(pk1, [.. m, 0], sig) is not null, $"ed25519 rfc8032 {pk[..8]} other message");
    var bad = (byte[])sig.Clone(); bad[5] ^= 4;
    Check(Signatures.VerifyEd25519(pk1, m, bad) is not null, $"ed25519 rfc8032 {pk[..8]} altered R");
    // S + L encodes the same scalar but must be refused (non-canonical S)
    var l = BigInteger.Pow(2, 252) + BigInteger.Parse("27742317777372353535851937790883648493");
    var sPlusL = new BigInteger(sig.AsSpan(32), isUnsigned: true) + l;
    var big = (byte[])sig.Clone();
    var sBytes = sPlusL.ToByteArray(isUnsigned: true);
    if (sBytes.Length <= 32) { Array.Clear(big, 32, 32); sBytes.CopyTo(big, 32); Check(Signatures.VerifyEd25519(pk1, m, big) is not null, $"ed25519 rfc8032 {pk[..8]} S + L"); }
}

// P-256 constants and the curve orders PemKeys knows match the published values (FIPS 186-4, SEC 2) and, where the
// platform can export a named curve's explicit parameters, the platform's curves. Apple's crypto can't
// (PlatformNotSupportedException: "Only named curves are supported on this platform"), so macOS checks the published
// values only.
static BigInteger Big(byte[]? b) => new(b, isUnsigned: true, isBigEndian: true);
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
Check(p256Prime == Signatures.P256.Prime && p256B == Signatures.P256.B && p256N == Signatures.P256.N
      && p256Gx == Signatures.P256.Gx && p256Gy == Signatures.P256.Gy, "p-256 constants");
var platformCurves = 0;
if (ExplicitCurve(ECCurve.NamedCurves.nistP256) is { } p256)
{
    platformCurves++;
    Check(Big(p256.Prime) == p256Prime && Big(p256.B) == p256B && Big(p256.Order) == p256N
          && Big(p256.G.X) == p256Gx && Big(p256.G.Y) == p256Gy, "p-256 constants match the platform");
}
foreach (var (name, order, curve) in new[]
{
    ("P-256", p256N, ECCurve.NamedCurves.nistP256),
    ("P-384", HexBig("ffffffffffffffffffffffffffffffffffffffffffffffffc7634d81f4372ddf581a0db248b0a77aecec196accc52973"), ECCurve.NamedCurves.nistP384),
    ("P-521", HexBig("01fffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffa51868783bf2f966b7fcc0148f709a5d03bb5c9b8899c47aebb6fb71e91386409"), ECCurve.NamedCurves.nistP521),
})
{
    Check(PemKeys.CurveOrder(name) == order, $"{name} order");
    if (ExplicitCurve(curve) is { } c) { platformCurves++; Check(Big(c.Order) == order, $"{name} order matches the platform"); }
}
Console.WriteLine($"curve constants also checked against the platform's explicit curves: {(platformCurves > 0 ? "yes" : "no (not supported here)")}");

// ES256 (Apple's client secret): keys exported by the platform as PKCS #8 and SEC 1 PEM parse to the same scalar and
// public point; our signatures verify with the platform's ECDsa; altered ones and other data don't.
for (var i = 0; i < 20; i++)
{
    using var ec = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    var ps = ec.ExportParameters(true);
    var key = PemKeys.ParseEcPrivateKeyFromPem(Encoding.ASCII.GetBytes(ec.ExportPkcs8PrivateKeyPem()));
    var sec1 = PemKeys.ParseEcPrivateKeyFromPem(Encoding.ASCII.GetBytes(ec.ExportECPrivateKeyPem()));
    Check(key.Curve == "P-256" && key.D == Big(ps.D) && sec1.D == key.D, $"es256 #{i} pem parse");
    var (x, y) = Signatures.P256PublicKey(key.D);
    Check(x.AsSpan().SequenceEqual(ps.Q.X) && y.AsSpan().SequenceEqual(ps.Q.Y), $"es256 #{i} public key");
    var data = new byte[1 + i * 37];
    Crypto.Fill(data);
    var sig = Signatures.SignEs256(key.D, data);
    Check(sig.Length == 64 && ec.VerifyData(data, sig, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation), $"es256 #{i} verifies");
    Check(!ec.VerifyData((byte[])[.. data, 0], sig, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation), $"es256 #{i} other data");
    sig[^1] ^= 1;
    Check(!ec.VerifyData(data, sig, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation), $"es256 #{i} altered");
}
using (var ec384 = ECDsa.Create(ECCurve.NamedCurves.nistP384))
    Check(PemKeys.ParseEcPrivateKeyFromPem(Encoding.ASCII.GetBytes(ec384.ExportPkcs8PrivateKeyPem())).Curve == "P-384", "p-384 pem parse");
using (var rsaKey = RSA.Create(2048))
{
    try { PemKeys.ParseEcPrivateKeyFromPem(Encoding.ASCII.GetBytes(rsaKey.ExportPkcs8PrivateKeyPem())); Check(false, "rsa pem refused"); }
    catch (PemKeyException ex) { Check(ex.Message == "key is not a valid ECDSA private key", "rsa pem refused: " + ex.Message); }
}

// bcrypt salts: format, uniqueness, and a full hash/verify round trip through BCrypt.Net.
var salts = Enumerable.Range(0, 200).Select(_ => Crypto.BcryptSalt(10)).ToList();
Check(salts.All(s => System.Text.RegularExpressions.Regex.IsMatch(s, @"^\$2a\$10\$[./A-Za-z0-9]{22}$")), "bcrypt salt format");
Check(salts.Distinct().Count() == salts.Count, "bcrypt salts unique");
var hash = BCrypt.Net.BCrypt.HashPassword("correct horse", Crypto.BcryptSalt(10));
Check(BCrypt.Net.BCrypt.Verify("correct horse", hash) && !BCrypt.Net.BCrypt.Verify("wrong horse", hash), "bcrypt round trip");
// A published $2a$ vector (crypt_blowfish test suite) must verify too.
Check(BCrypt.Net.BCrypt.Verify("U*U", "$2a$05$CCCCCCCCCCCCCCCCCCCCC.E5YPO9kmyuRGyh0XouQYb4YMJKvyOeW"), "verifies the crypt_blowfish $2a$ vector");

// Random strings: alphabet only, and roughly uniform (chi-square over 36 symbols, 360k draws).
const string Lower = "abcdefghijklmnopqrstuvwxyz0123456789";
var counts = new int[36];
for (var i = 0; i < 24_000; i++) foreach (var ch in Crypto.RandomString(Lower, 15)) counts[Lower.IndexOf(ch)]++;
double expected = 24_000 * 15 / 36.0, chi = counts.Sum(c => (c - expected) * (c - expected) / expected);
Check(counts.All(c => c > 0) && chi < 80, $"random string uniformity (chi-square {chi:F1}, 35 dof; < 80 expected)");

// HMAC-SHA512: RFC 4231 test cases 1, 2, 6, 7, and the platform on random sizes.
string Hmac512(byte[] k, byte[] d) => Convert.ToHexStringLower(Crypto.HmacSha512(k, d));
Check(Hmac512(Enumerable.Repeat((byte)0x0b, 20).ToArray(), "Hi There"u8.ToArray()) == "87aa7cdea5ef619d4ff0b4241a1d6cb02379f4e2ce4ec2787ad0b30545e17cdedaa833b7d6b8a702038b274eaea3f4e4be9d914eeb61f1702e696c203a126854", "hmac512 rfc4231 #1");
Check(Hmac512("Jefe"u8.ToArray(), "what do ya want for nothing?"u8.ToArray()) == "164b7a7bfcf819e2e395fbe73b56e0a387bd64222e831fd610270cd7ea2505549758bf75c05a994a6d034f65f8f0e6fdcaeab1a34d4a6b4b636e070a38bce737", "hmac512 rfc4231 #2");
Check(Hmac512(Enumerable.Repeat((byte)0xaa, 131).ToArray(), "Test Using Larger Than Block-Size Key - Hash Key First"u8.ToArray()) == "80b24263c7c1a3ebb71493c1dd7be8b49b46d1f41b4aeec1121b013783f8f3526b56d037e05f2598bd0fd2215d6a1e5295e64f73f63f0aec8b915a985d786598", "hmac512 rfc4231 #6");
Check(Hmac512(Enumerable.Repeat((byte)0xaa, 131).ToArray(), "This is a test using a larger than block-size key and a larger than block-size data. The key needs to be hashed before being used by the HMAC algorithm."u8.ToArray()) == "e37b6a775dc87dbaa4dfa9f96e5e3ffddebd71f8867289865df5a32d20cdc944b6022cac3c4982b10d5eeb55c3e4de15134676fb6de0446065c97440fa8c6a58", "hmac512 rfc4231 #7");
var rng512 = new Random(512);
for (var i = 0; i < 300; i++)
{
    var key = new byte[rng512.Next(0, 300)]; rng512.NextBytes(key);
    var data = new byte[rng512.Next(0, 600)]; rng512.NextBytes(data);
    Check(Hmac512(key, data) == Convert.ToHexStringLower(HMACSHA512.HashData(key, data)), $"hmac512 random #{i} key {key.Length} data {data.Length}");
}

// AES-GCM: the test cases of the GCM specification (McGrew and Viega, appendix B) for 128, 192 and 256-bit keys.
const string GcmP = "d9313225f88406e5a55909c5aff5269a86a7a9531534f7da2e4c303d8a318a721c3c0c95956809532fcf0e2449a6b525b16aedf5aa0de657ba637b391aafd255";
const string GcmK = "feffe9928665731c6d6a8f9467308308feffe9928665731c6d6a8f9467308308";
const string GcmIv = "cafebabefacedbaddecaf888", GcmA = "feedfacedeadbeeffeedfacedeadbeefabaddad2";
(string Name, string K, string P, string Iv, string A, string C, string T)[] gcmCases =
[
    ("1", new string('0', 32), "", new string('0', 24), "", "", "58e2fccefa7e3061367f1d57a4e7455a"),
    ("2", new string('0', 32), new string('0', 32), new string('0', 24), "", "0388dace60b6a392f328c2b971b2fe78", "ab6e47d42cec13bdf53a67b21257bddf"),
    ("3", GcmK[..32], GcmP, GcmIv, "", "42831ec2217774244b7221b784d0d49ce3aa212f2c02a4e035c17e2329aca12e21d514b25466931c7d8f6a5aac84aa051ba30b396a0aac973d58e091473f5985", "4d5c2af327cd64a62cf35abd2ba6fab4"),
    ("4", GcmK[..32], GcmP[..120], GcmIv, GcmA, "42831ec2217774244b7221b784d0d49ce3aa212f2c02a4e035c17e2329aca12e21d514b25466931c7d8f6a5aac84aa051ba30b396a0aac973d58e091", "5bc94fbc3221a5db94fae95ae7121a47"),
    ("7", new string('0', 48), "", new string('0', 24), "", "", "cd33b28ac773f74ba00ed1f312572435"),
    ("8", new string('0', 48), new string('0', 32), new string('0', 24), "", "98e7247c07f0fe411c267e4384b0f600", "2ff58d80033927ab8ef4d4587514f0fb"),
    ("9", GcmK[..48], GcmP, GcmIv, "", "3980ca0b3c00e841eb06fac4872a2757859e1ceaa6efd984628593b40ca1e19c7d773d00c144c525ac619d18c84a3f4718e2448b2fe324d9ccda2710acade256", "9924a7c8587336bfb118024db8674a14"),
    ("13", new string('0', 64), "", new string('0', 24), "", "", "530f8afbc74536b9a963b4f1c4cb738b"),
    ("14", new string('0', 64), new string('0', 32), new string('0', 24), "", "cea7403d4d606b6e074ec5d3baf39d18", "d0d1c8a799996bf0265b98b5d48ab919"),
    ("15", GcmK, GcmP, GcmIv, "", "522dc1f099567d07f47f37a32a84427d643a8cdcbfe5c0c97598a2bd2555d1aa8cb08e48590dbb3da7b08b1056828838c5f61e6393ba7a0abcc9f662898015ad", "b094dac5d93471bdec1a502270e3cc6c"),
];
foreach (var c in gcmCases)
{
    var gcm = new ManagedAesGcm(Hex(c.K));
    var sealedData = gcm.Seal(Hex(c.Iv), Hex(c.P), Hex(c.A));
    Check(Convert.ToHexStringLower(sealedData) == c.C + c.T, $"aes-gcm test case {c.Name} seal");
    Check(gcm.Open(Hex(c.Iv), sealedData, Hex(c.A)) is { } opened && Convert.ToHexStringLower(opened) == c.P, $"aes-gcm test case {c.Name} open");
    var tampered = (byte[])sealedData.Clone();
    tampered[^1] ^= 1;
    Check(gcm.Open(Hex(c.Iv), tampered, Hex(c.A)) is null, $"aes-gcm test case {c.Name} tampered tag refused");
}
foreach (var size in (int[])[0, 1, 15, 17, 31, 33, 128])
{
    try { _ = new ManagedAesGcm(new byte[size]); Check(false, $"aes key size {size} refused"); }
    catch (ArgumentException ex) { Check(ex.Message == "crypto/aes: invalid key size " + size, $"aes key size {size}: {ex.Message}"); }
}
Check(new ManagedAesGcm(new byte[16]).Open(new byte[12], new byte[15], default) is null, "aes-gcm input shorter than the tag refused");

// Against the platform's AES-GCM on random keys, nonces, sizes (around the 64-byte batches) and associated data.
if (AesGcm.IsSupported)
{
    var rngGcm = new Random(7);
    for (var i = 0; i < 600; i++)
    {
        var key = new byte[(i % 3) switch { 0 => 16, 1 => 24, _ => 32 }]; rngGcm.NextBytes(key);
        var nonce = new byte[12]; rngGcm.NextBytes(nonce);
        var plain = new byte[i < 200 ? i : rngGcm.Next(0, 5000)]; rngGcm.NextBytes(plain);
        var aad = new byte[i % 5 == 0 ? rngGcm.Next(0, 100) : 0]; rngGcm.NextBytes(aad);
        var cipher = new byte[plain.Length];
        var tag = new byte[16];
        using (var platformGcm = new AesGcm(key, 16)) platformGcm.Encrypt(nonce, plain, cipher, tag, aad);
        var managed = new ManagedAesGcm(key);
        var sealedData = managed.Seal(nonce, plain, aad);
        Check(sealedData.AsSpan().SequenceEqual([.. cipher, .. tag]), $"aes-gcm random #{i} key {key.Length * 8} data {plain.Length} aad {aad.Length} matches the platform");
        Check(managed.Open(nonce, sealedData, aad) is { } back && back.AsSpan().SequenceEqual(plain), $"aes-gcm random #{i} opens");
    }
}
else Console.WriteLine("note: the platform has no AES-GCM; checked against the specification's vectors only");

// Go's base64 encoder and decoder against .NET's on random data, padded and raw, standard and URL alphabets.
var rng64 = new Random(64);
for (var i = 0; i < 300; i++)
{
    var data = new byte[i < 100 ? i : rng64.Next(0, 3000)]; rng64.NextBytes(data);
    var std = Convert.ToBase64String(data);
    var url = std.Replace('+', '-').Replace('/', '_');
    Check(GoBase64.Std.Encode(data) == std && GoBase64.Url.Encode(data) == url && GoBase64.RawStd.Encode(data) == std.TrimEnd('=') && GoBase64.RawUrl.Encode(data) == url.TrimEnd('='), $"base64 encode #{i}");
    Check(GoBase64.Std.Decode(std).AsSpan().SequenceEqual(data) && GoBase64.RawUrl.Decode(url.TrimEnd('=')).AsSpan().SequenceEqual(data), $"base64 decode #{i}");
}
// Go's errors: the byte offset of the first bad character; a missing pad; newlines skipped.
string B64Error(GoBase64 enc, string s) { try { enc.Decode(s); return "ok"; } catch (GoBase64Exception ex) { return ex.Message; } }
Check(B64Error(GoBase64.Std, "not base64!") == "illegal base64 data at input byte 3", "base64 error at a space");
Check(B64Error(GoBase64.Std, "AAA") == "illegal base64 data at input byte 0", "base64 error for a missing pad");
Check(B64Error(GoBase64.Std, "AA\r\nAA") == "ok" && GoBase64.Std.Decode("AA\r\nAA").Length == 3, "base64 newlines skipped");
Check(B64Error(GoBase64.RawUrl, "a") == "illegal base64 data at input byte 0", "raw base64 of one character");

// Speed: one JWT-sized HMAC, versus the platform's.
var k32 = new byte[40]; var msg = new byte[220]; var dst = new byte[32];
var sw = Stopwatch.StartNew();
for (var i = 0; i < 200_000; i++) Crypto.HmacSha256(k32, msg, dst);
var mine = sw.Elapsed.TotalMicroseconds / 200_000;
sw.Restart();
for (var i = 0; i < 200_000; i++) HMACSHA256.HashData(k32, msg, dst);
var platform = sw.Elapsed.TotalMicroseconds / 200_000;

Console.WriteLine($"{System.Runtime.InteropServices.RuntimeInformation.RuntimeIdentifier}: {(failures == 0 ? "all checks passed" : failures + " FAILED")}; " +
                  $"HMAC of a 220-byte token: {mine:F2} µs (managed) vs {platform:F2} µs (platform)");
return failures == 0 ? 0 : 1;
