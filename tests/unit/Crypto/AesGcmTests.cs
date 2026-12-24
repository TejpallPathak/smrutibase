using System.Security.Cryptography;

namespace SmrutiBase.Tests;

/// <summary>AES-GCM without OpenSSL (Core/AesGcm.cs): the specification's test cases, and the platform's on random input.</summary>
public class AesGcmTests
{
    private static byte[] Hex(string h) => Convert.FromHexString(h);

    [Fact]
    public void Gives_the_specification_s_test_cases_and_refuses_a_changed_tag()
    {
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
            Assert.True(Convert.ToHexStringLower(sealedData) == c.C + c.T, $"aes-gcm test case {c.Name} seal");
            Assert.True(gcm.Open(Hex(c.Iv), sealedData, Hex(c.A)) is { } opened && Convert.ToHexStringLower(opened) == c.P, $"aes-gcm test case {c.Name} open");
            var tampered = (byte[])sealedData.Clone();
            tampered[^1] ^= 1;
            Assert.True(gcm.Open(Hex(c.Iv), tampered, Hex(c.A)) is null, $"aes-gcm test case {c.Name} tampered tag refused");
        }
    }

    [Fact]
    public void Refuses_other_key_sizes_and_input_shorter_than_the_tag()
    {
        foreach (var size in (int[])[0, 1, 15, 17, 31, 33, 128])
            Assert.Equal("crypto/aes: invalid key size " + size, Assert.Throws<ArgumentException>(() => new ManagedAesGcm(new byte[size])).Message);
        Assert.True(new ManagedAesGcm(new byte[16]).Open(new byte[12], new byte[15], default) is null, "aes-gcm input shorter than the tag refused");
    }

    [Fact]
    public void Matches_the_platform_on_random_input()
    {
        Assert.SkipUnless(AesGcm.IsSupported, "the platform has no AES-GCM; the specification's vectors are checked");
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
            Assert.True(sealedData.AsSpan().SequenceEqual([.. cipher, .. tag]), $"aes-gcm random #{i} key {key.Length * 8} data {plain.Length} aad {aad.Length} matches the platform");
            Assert.True(managed.Open(nonce, sealedData, aad) is { } back && back.AsSpan().SequenceEqual(plain), $"aes-gcm random #{i} opens");
        }
    }
}
