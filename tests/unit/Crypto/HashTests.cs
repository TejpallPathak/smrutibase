using System.Security.Cryptography;
using System.Text;

namespace SmrutiBase.Tests;

/// <summary>
/// The server's own hashes (Core/Crypto.cs; it uses no OpenSSL): the published vectors, then random inputs around the
/// block sizes against the platform's implementation.
/// </summary>
public class HashTests
{
    private static string Sha(byte[] data) { var s = new Sha256(); s.Append(data); var d = new byte[32]; s.Finish(d); return Convert.ToHexStringLower(d); }
    private static string Hmac(byte[] k, byte[] d) { var o = new byte[32]; Crypto.HmacSha256(k, d, o); return Convert.ToHexStringLower(o); }
    private static string Hmac512(byte[] k, byte[] d) => Convert.ToHexStringLower(Crypto.HmacSha512(k, d));
    private static string Md5Of(string text) => Crypto.Md5Hex(Encoding.ASCII.GetBytes(text));
    private static string S512(byte[] d) => Convert.ToHexStringLower(Sha512.Hash512(d));
    private static string S384(byte[] d) => Convert.ToHexStringLower(Sha512.Hash384(d));
    private static byte[] Hex(string h) => Convert.FromHexString(h);
    private static byte[] Repeat(byte b, int n) => Enumerable.Repeat(b, n).ToArray();

    [Fact]
    public void Sha256_gives_the_FIPS_180_4_vectors()
    {
        Assert.Equal("e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855", Sha([]));
        Assert.Equal("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad", Sha("abc"u8.ToArray()));
        Assert.Equal("248d6a61d20638b8e5c026930c3e6039a33ce45964ff2167f6ecedd419db06c1", Sha("abcdbcdecdefdefgefghfghighijhijkijkljklmklmnlmnomnopnopq"u8.ToArray()));
        Assert.Equal("cdc76e5c9914fb9281a1c7e284d73e67f1809a48a497200e046d39ccc7112cd0", Sha(Repeat((byte)'a', 1_000_000)));
    }

    [Fact]
    public void Sha512_and_Sha384_give_the_FIPS_180_4_vectors()
    {
        var long896 = "abcdefghbcdefghicdefghijdefghijkefghijklfghijklmghijklmnhijklmnoijklmnopjklmnopqklmnopqrlmnopqrsmnopqrstnopqrstu"u8.ToArray();
        var millionA = Repeat((byte)'a', 1_000_000);
        Assert.Equal("cf83e1357eefb8bdf1542850d66d8007d620e4050b5715dc83f4a921d36ce9ce47d0d13c5d85f2b0ff8318d2877eec2f63b931bd47417a81a538327af927da3e", S512([]));
        Assert.Equal("ddaf35a193617abacc417349ae20413112e6fa4e89a97ea20a9eeee64b55d39a2192992a274fc1a836ba3c23a3feebbd454d4423643ce80e2a9ac94fa54ca49f", S512("abc"u8.ToArray()));
        Assert.Equal("8e959b75dae313da8cf4f72814fc143f8f7779c6eb9f7fa17299aeadb6889018501d289e4900f7e4331b99dec4b5433ac7d329eeb6dd26545e96e55b874be909", S512(long896));
        Assert.Equal("e718483d0ce769644e2e42c7bc15b4638e1f98b13b2044285632a803afa973ebde0ff244877ea60a4cb0432ce577c31beb009c5c2c49aa2e4eadb217ad8cc09b", S512(millionA));
        Assert.Equal("38b060a751ac96384cd9327eb1b1e36a21fdb71114be07434c0cc7bf63f6e1da274edebfe76f65fbd51ad2f14898b95b", S384([]));
        Assert.Equal("cb00753f45a35e8bb5a03d699ac65007272c32ab0eded1631a8b605a43ff5bed8086072ba1e7cc2358baeca134c825a7", S384("abc"u8.ToArray()));
        Assert.Equal("09330c33f71147e83d192fc782cd1b4753111b173b3b05d22fa08086e3b0f712fcc7c71a557e2db966c3e9fa91746039", S384(long896));
        Assert.Equal("9d0e1809716474cb086e834e310a4a1ced149e9c00f248527972cec5704c2a5b07b8b3dc38ecc4ebae97ddd87f3d8985", S384(millionA));
    }

    [Fact]
    public void Sha512_can_be_fed_in_pieces()
    {
        var millionA = Repeat((byte)'a', 1_000_000);
        var pieces = Sha512.Create512();
        for (var i = 0; i < millionA.Length; i += 997) pieces.Append(millionA.AsSpan(i, Math.Min(997, millionA.Length - i)));
        Assert.True(Convert.ToHexStringLower(pieces.Finish()) == S512(millionA), "sha512 in pieces");
    }

    [Fact]
    public void Md5_gives_the_RFC_1321_vectors()
    {
        Assert.Equal("d41d8cd98f00b204e9800998ecf8427e", Md5Of(""));
        Assert.Equal("0cc175b9c0f1b6a831c399e269772661", Md5Of("a"));
        Assert.Equal("900150983cd24fb0d6963f7d28e17f72", Md5Of("abc"));
        Assert.Equal("f96b697d7cb7938d525a2f31aaf161d0", Md5Of("message digest"));
        Assert.Equal("c3fcd3d76192e4007dfb496cca67e13b", Md5Of("abcdefghijklmnopqrstuvwxyz"));
        Assert.Equal("d174ab98d277d9f5a5611c2c9f419d9f", Md5Of("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789"));
        Assert.Equal("57edf4a22be3c955ac49da2e2107b67a", Md5Of("12345678901234567890123456789012345678901234567890123456789012345678901234567890"));
    }

    [Fact]
    public void Md5_fed_in_pieces_and_reset_matches_the_platform()
    {
        var rnd = new Random(43);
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
            Assert.True(Convert.ToHexStringLower(md5.Finish()) == Convert.ToHexStringLower(MD5.HashData(data)), $"md5 pieces #{i} data {data.Length}");
        }
    }

    [Fact]
    public void HmacSha256_gives_the_RFC_4231_vectors()
    {
        Assert.Equal("b0344c61d8db38535ca8afceaf0bf12b881dc200c9833da726e9376c2e32cff7", Hmac(Repeat(0x0b, 20), "Hi There"u8.ToArray()));
        Assert.Equal("5bdcc146bf60754e6a042426089575c75a003f089d2739839dec58b964ec3843", Hmac("Jefe"u8.ToArray(), "what do ya want for nothing?"u8.ToArray()));
        Assert.Equal("773ea91e36800e46854db8ebd09181a72959098b3ef8c122d9635514ced565fe", Hmac(Repeat(0xaa, 20), Repeat(0xdd, 50)));
        Assert.Equal("82558a389a443c0ea4cc819899f2083a85f0faa3e578f8077a2e3ff46729665b", Hmac(Hex("0102030405060708090a0b0c0d0e0f10111213141516171819"), Repeat(0xcd, 50)));
        Assert.Equal("60e431591ee0b67f0d8a26aacbf5b77f8e0bc6213728c5140546040f0ee37f54", Hmac(Repeat(0xaa, 131), "Test Using Larger Than Block-Size Key - Hash Key First"u8.ToArray()));
        Assert.Equal("9b09ffa71b942fcb27635fbcd5b0e944bfdc63644f0713938a7f51535c3a35e2", Hmac(Repeat(0xaa, 131), "This is a test using a larger than block-size key and a larger than block-size data. The key needs to be hashed before being used by the HMAC algorithm."u8.ToArray()));
    }

    [Fact]
    public void HmacSha512_gives_the_RFC_4231_vectors_and_matches_the_platform()
    {
        Assert.Equal("87aa7cdea5ef619d4ff0b4241a1d6cb02379f4e2ce4ec2787ad0b30545e17cdedaa833b7d6b8a702038b274eaea3f4e4be9d914eeb61f1702e696c203a126854", Hmac512(Repeat(0x0b, 20), "Hi There"u8.ToArray()));
        Assert.Equal("164b7a7bfcf819e2e395fbe73b56e0a387bd64222e831fd610270cd7ea2505549758bf75c05a994a6d034f65f8f0e6fdcaeab1a34d4a6b4b636e070a38bce737", Hmac512("Jefe"u8.ToArray(), "what do ya want for nothing?"u8.ToArray()));
        Assert.Equal("80b24263c7c1a3ebb71493c1dd7be8b49b46d1f41b4aeec1121b013783f8f3526b56d037e05f2598bd0fd2215d6a1e5295e64f73f63f0aec8b915a985d786598", Hmac512(Repeat(0xaa, 131), "Test Using Larger Than Block-Size Key - Hash Key First"u8.ToArray()));
        Assert.Equal("e37b6a775dc87dbaa4dfa9f96e5e3ffddebd71f8867289865df5a32d20cdc944b6022cac3c4982b10d5eeb55c3e4de15134676fb6de0446065c97440fa8c6a58", Hmac512(Repeat(0xaa, 131), "This is a test using a larger than block-size key and a larger than block-size data. The key needs to be hashed before being used by the HMAC algorithm."u8.ToArray()));
        var rng512 = new Random(512);
        for (var i = 0; i < 300; i++)
        {
            var key = new byte[rng512.Next(0, 300)]; rng512.NextBytes(key);
            var data = new byte[rng512.Next(0, 600)]; rng512.NextBytes(data);
            Assert.True(Hmac512(key, data) == Convert.ToHexStringLower(HMACSHA512.HashData(key, data)), $"hmac512 random #{i} key {key.Length} data {data.Length}");
        }
    }

    [Fact]
    public void Every_hash_matches_the_platform_on_random_input()
    {
        var rnd = new Random(42);
        for (var i = 0; i < 5000; i++)
        {
            var key = new byte[rnd.Next(0, 200)]; rnd.NextBytes(key);
            var data = new byte[rnd.Next(0, 400)]; rnd.NextBytes(data);
            Assert.True(Hmac(key, data) == Convert.ToHexStringLower(HMACSHA256.HashData(key, data)), $"hmac random #{i} key {key.Length} data {data.Length}");
            Assert.True(Sha(data) == Convert.ToHexStringLower(SHA256.HashData(data)), $"sha random #{i} data {data.Length}");
            Assert.True(Crypto.Md5Hex(data) == Convert.ToHexStringLower(MD5.HashData(data)), $"md5 random #{i} data {data.Length}");
            Assert.True(Convert.ToHexStringLower(Sha512.Hash512(data)) == Convert.ToHexStringLower(SHA512.HashData(data)), $"sha512 random #{i} data {data.Length}");
            Assert.True(Convert.ToHexStringLower(Sha512.Hash384(data)) == Convert.ToHexStringLower(SHA384.HashData(data)), $"sha384 random #{i} data {data.Length}");
        }
    }
}
