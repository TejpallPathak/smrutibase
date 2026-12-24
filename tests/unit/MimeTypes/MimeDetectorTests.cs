using SmrutiBase.MimeTypes;

namespace SmrutiBase.Tests;

/// <summary>
/// File types by content (Core/MimeTypes), the port of github.com/gabriel-vasile/mimetype v1.4.16 that PocketBase types
/// uploads with. vectors/mimetype.json holds the library's own test table (mimetype_test.go, MIT License, Copyright (c)
/// 2018 Gabriel Vasile): each case's bytes (the first 4096) and the exact type the Go library returns.
/// </summary>
public class MimeDetectorTests
{
    public static TheoryData<string, string, string> Cases()
    {
        var data = new TheoryData<string, string, string>();
        using var doc = Vectors.Read("mimetype.json");
        foreach (var c in doc.RootElement.EnumerateArray())
            data.Add(c.GetProperty("name").GetString()!, c.GetProperty("mime").GetString()!, c.GetProperty("data").GetString()!);
        return data;
    }

    [Fact]
    public async Task Detects_every_type_of_the_Go_library_s_table()
    {
        var cases = Cases();
        Assert.Equal(278, cases.Count);
        var wrong = new List<string>();
        foreach (var row in cases)
        {
            var (name, want, base64) = row.Data;
            var bytes = Convert.FromBase64String(base64);
            var got = MimeDetector.Detect(bytes).Mime;
            var fromStream = (await MimeDetector.DetectAsync(new MemoryStream(bytes))).Mime;
            if (got != want || fromStream != want) wrong.Add($"{name}: want {want}, got {got}, from a stream {fromStream}");
        }
        Assert.Empty(wrong);
    }

    [Fact]
    public void Is_ignores_parameters_and_case_and_knows_aliases()
    {
        var png = MimeDetector.Detect([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        Assert.True(png.Is("image/png") && png.Is("IMAGE/PNG") && png.Is("image/png; charset=utf-8") && !png.Is("image/jpeg"));
        Assert.True(!png.Is("image/*") && !png.Is(""), "Is has no wildcards");
        var txt = MimeDetector.Detect("hello"u8);
        Assert.Equal("text/plain; charset=utf-8", txt.Mime);
        Assert.True(txt.Is("text/plain") && txt.Extension == ".txt");
        var gz = MimeDetector.Detect([0x1f, 0x8b, 0x08]);
        Assert.True(gz.Is("application/x-gzip") && gz.Extension == ".gz");
    }

    [Theory]
    [InlineData(" Text/HTML ; charset=x", "text/html")]
    [InlineData("a b/c", "")]
    [InlineData("image", "image")]
    [InlineData("image/", "")]
    public void ParseMediaType(string text, string want) => Assert.Equal(want, MimeDetector.ParseMediaType(text));
}
