
namespace SmrutiBase.Tests;

/// <summary>Password salts and random strings (Core/Crypto.cs).</summary>
public class PasswordAndRandomTests
{
    [Fact]
    public void Bcrypt_salts_are_valid_unique_and_verify()
    {
        var salts = Enumerable.Range(0, 200).Select(_ => Crypto.BcryptSalt(10)).ToList();
        Assert.True(salts.All(s => System.Text.RegularExpressions.Regex.IsMatch(s, @"^\$2a\$10\$[./A-Za-z0-9]{22}$")), "bcrypt salt format");
        Assert.True(salts.Distinct().Count() == salts.Count, "bcrypt salts unique");
        var hash = BCrypt.Net.BCrypt.HashPassword("correct horse", Crypto.BcryptSalt(10));
        Assert.True(BCrypt.Net.BCrypt.Verify("correct horse", hash) && !BCrypt.Net.BCrypt.Verify("wrong horse", hash), "bcrypt round trip");
        // A published $2a$ vector (crypt_blowfish test suite) must verify too.
        Assert.True(BCrypt.Net.BCrypt.Verify("U*U", "$2a$05$CCCCCCCCCCCCCCCCCCCCC.E5YPO9kmyuRGyh0XouQYb4YMJKvyOeW"), "verifies the crypt_blowfish $2a$ vector");
    }

    [Fact]
    public void Random_strings_use_the_whole_alphabet_evenly()
    {
        const string Lower = "abcdefghijklmnopqrstuvwxyz0123456789";
        var counts = new int[36];
        for (var i = 0; i < 24_000; i++) foreach (var ch in Crypto.RandomString(Lower, 15)) counts[Lower.IndexOf(ch)]++;
        double expected = 24_000 * 15 / 36.0, chi = counts.Sum(c => (c - expected) * (c - expected) / expected);
        Assert.True(counts.All(c => c > 0) && chi < 80, $"random string uniformity (chi-square {chi:F1}, 35 dof; < 80 expected)");
    }
}
