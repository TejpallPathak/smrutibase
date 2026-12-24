
namespace SmrutiBase.Tests;

/// <summary>Go's encoding/base64 (Core/GoBase64.cs).</summary>
public class GoBase64Tests
{
    [Fact]
    public void Encodes_and_decodes_as_dotnet_does()
    {
        var rng64 = new Random(64);
        for (var i = 0; i < 300; i++)
        {
            var data = new byte[i < 100 ? i : rng64.Next(0, 3000)]; rng64.NextBytes(data);
            var std = Convert.ToBase64String(data);
            var url = std.Replace('+', '-').Replace('/', '_');
            Assert.True(GoBase64.Std.Encode(data) == std && GoBase64.Url.Encode(data) == url && GoBase64.RawStd.Encode(data) == std.TrimEnd('=') && GoBase64.RawUrl.Encode(data) == url.TrimEnd('='), $"base64 encode #{i}");
            Assert.True(GoBase64.Std.Decode(std).AsSpan().SequenceEqual(data) && GoBase64.RawUrl.Decode(url.TrimEnd('=')).AsSpan().SequenceEqual(data), $"base64 decode #{i}");
        }
    }

    [Fact]
    public void Gives_Go_s_errors()
    {
        string B64Error(GoBase64 enc, string s) { try { enc.Decode(s); return "ok"; } catch (GoBase64Exception ex) { return ex.Message; } }
        Assert.Equal("illegal base64 data at input byte 3", B64Error(GoBase64.Std, "not base64!"));
        Assert.Equal("illegal base64 data at input byte 0", B64Error(GoBase64.Std, "AAA"));
        Assert.True(B64Error(GoBase64.Std, "AA\r\nAA") == "ok" && GoBase64.Std.Decode("AA\r\nAA").Length == 3, "base64 newlines skipped");
        Assert.Equal("illegal base64 data at input byte 0", B64Error(GoBase64.RawUrl, "a"));
    }
}
