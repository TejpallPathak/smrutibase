using System.Text.Json;

namespace SmrutiBase.Tests.Http;

/// <summary>
/// Go's own test tables for mime.ParseMediaType and mime.FormatMediaType (src/mime/mediatype_test.go, BSD License,
/// Copyright (c) 2010 The Go Authors), in vectors/mediatype.json.
/// </summary>
public class GoMediaTypeTests
{
    private static Dictionary<string, string> Params(JsonElement e) => e.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString()!);

    private static string Text(Dictionary<string, string> p) => string.Join("; ", p.OrderBy(x => x.Key, StringComparer.Ordinal).Select(x => x.Key + "=" + x.Value));

    [Fact]
    public void Reads_what_Go_reads()
    {
        using var doc = Vectors.Read("mediatype.json");
        var cases = doc.RootElement.GetProperty("parse").EnumerateArray().ToList();
        Assert.Equal(83, cases.Count);
        Assert.All(cases, c =>
        {
            var (type, param) = (c.GetProperty("type").GetString()!, Params(c.GetProperty("params")));
            var read = GoMediaType.TryParse(c.GetProperty("in").GetString()!, out var gotType, out var got, out var error);
            Assert.Equal(type.Length > 0, read); // Go's table names no type for a value with a mistake
            if (!read) Assert.NotNull(error);
            else Assert.Equal(type + "; " + Text(param), gotType + "; " + Text(got));
        });
    }

    [Fact]
    public void Refuses_what_Go_refuses_with_its_words()
    {
        using var doc = Vectors.Read("mediatype.json");
        var cases = doc.RootElement.GetProperty("bad").EnumerateArray().ToList();
        Assert.Equal(13, cases.Count);
        Assert.All(cases, c =>
        {
            var want = c.GetProperty("error").GetString();
            Assert.False(GoMediaType.TryParse(c.GetProperty("in").GetString()!, out var type, out var param, out var error));
            Assert.Equal(want, error);
            Assert.Empty(param);
            Assert.Equal(want == "mime: invalid media parameter" ? c.GetProperty("type").GetString() : "", type);
        });
    }

    [Fact]
    public void Writes_what_Go_writes_and_reads_it_back()
    {
        using var doc = Vectors.Read("mediatype.json");
        var cases = doc.RootElement.GetProperty("format").EnumerateArray().ToList();
        Assert.Equal(19, cases.Count);
        Assert.All(cases, c =>
        {
            var (type, param, want) = (c.GetProperty("type").GetString()!, Params(c.GetProperty("params")), c.GetProperty("want").GetString()!);
            var got = GoMediaType.Format(type, param);
            Assert.Equal(want, got);
            if (got.Length == 0) return;
            Assert.True(GoMediaType.TryParse(got, out var readType, out var read, out _));
            Assert.Equal(type.ToLowerInvariant() + "; " + Text(param).ToLowerInvariant(), readType + "; " + Text(read).ToLowerInvariant());
        });
    }
}
