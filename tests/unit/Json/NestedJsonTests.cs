using System.Text;
using System.Text.Json;
using SmrutiBase.OAuth2;

namespace SmrutiBase.Tests.JsonText;

/// <summary>JSON may be nested 10,000 levels deep, as in Go. Each walk over it runs here on a thread with a 256 KB stack
/// (a server's threads have 1.5 MB or more): one that called itself for each level would end the test run.</summary>
public class NestedJsonTests
{
    const int Depth = Json.MaxDepth - 1;

    static readonly string Objects = Nest("{\"a\":", "1", "}", Depth), Arrays = Nest("[", "1", "]", Depth);

    static string Nest(string open, string value, string close, int depth) =>
        new StringBuilder().Insert(0, open, depth).Append(value).Insert(open.Length * depth + value.Length, close, depth).ToString();

    static T OnSmallStack<T>(Func<T> work)
    {
        var result = work(); // once on an ordinary stack, so that little is left to compile on the small one
        Exception? error = null;
        var thread = new Thread(() => { try { result = work(); } catch (Exception ex) { error = ex; } }, 256 * 1024);
        thread.Start();
        thread.Join();
        return error is null ? result : throw new InvalidOperationException(error.Message, error);
    }

    static string Rewritten(string json) => OnSmallStack(() =>
    {
        using var doc = Json.Parse(json);
        return Json.Write(w => GoJson.WriteValue(w, doc.RootElement));
    });

    [Fact]
    public void Written_back_as_Go_writes_it()
    {
        Assert.Equal(Objects, Rewritten(Objects));
        Assert.Equal(Arrays, Rewritten(Arrays));
    }

    [Fact]
    public void Merged_into_the_value_already_there() => Assert.Equal(Nest("{\"a\":", "2", "}", Depth), OnSmallStack(() => Merge(Objects, Nest("{\"a\":", "2", "}", Depth))));

    [Fact]
    public void Checked_for_duplicate_names()
    {
        var inside = Nest("{\"a\":", "{\"b\":1,\"b\":2}", "}", Depth - 1);
        Assert.Equal("jsontext: duplicate object member name \"b\"", Duplicate(inside));
        Assert.Null(Duplicate(Objects));
        Assert.Null(Duplicate(Arrays));
    }

    [Fact]
    public void Picked_from_with_a_path_as_deep()
    {
        const int depth = 2_000; // each level of the path costs the picker a copy of the rest
        var json = Nest("{\"b\":0,\"a\":", "1", "}", depth);
        var picker = Picker.Parse(string.Join('.', Enumerable.Repeat("a", depth)))!;
        Assert.Equal(Nest("{\"a\":", "1", "}", depth), OnSmallStack(() => Json.Write(w => picker.Write(w, Encoding.UTF8.GetBytes(json)))));
        // a path that ends sooner keeps the rest whole
        Assert.Equal("{\"a\":" + Objects + "}", OnSmallStack(() => Json.Write(w => Picker.Parse("a")!.Write(w, Encoding.UTF8.GetBytes("{\"b\":" + Arrays + ",\"a\":" + Objects + "}")))));
    }

    /// <summary>.NET's parser looks back over every token of a container when it ends. What that costs is counted first.</summary>
    [Theory]
    [InlineData("[]", 1, 1)]
    [InlineData("[[]]", 4, 2)]
    [InlineData("[1,2]", 3, 1)]
    [InlineData("{\"a\":{\"b\":[1]}}", 15, 3)]
    [InlineData("\"[[\\\"[[\"", 0, 0)]
    [InlineData("{\"[[\\\\\":[\"]\"]}", 7, 2)]
    public void The_cost_of_a_text_is_counted(string json, long cost, int depth)
    {
        Assert.Equal(cost, Json.Cost(Encoding.UTF8.GetBytes(json)));
        Assert.Equal(depth, Json.Depth<char>(json));
        Assert.Equal(depth, Json.Depth<byte>(Encoding.UTF8.GetBytes(json)));
    }

    [Fact]
    public void A_text_that_would_take_minutes_is_refused_at_once()
    {
        var many = "[" + string.Join(',', Enumerable.Repeat(Arrays, 50)) + "]";
        var wide = Nest("[", string.Join(',', Enumerable.Repeat("1", 200_000)), "]", 5_000);
        foreach (var json in new[] { many, wide })
        {
            var time = System.Diagnostics.Stopwatch.StartNew();
            Assert.Equal("exceeded max depth", Assert.ThrowsAny<JsonException>(() => Json.Parse(json)).Message);
            Assert.Equal("exceeded max depth", Assert.ThrowsAny<JsonException>(() => Json.Parse(Encoding.UTF8.GetBytes(json))).Message);
            Assert.True(time.ElapsedMilliseconds < 2_000, $"{time.ElapsedMilliseconds} ms");
        }
    }

    [Fact]
    public void Large_values_of_an_ordinary_depth_are_not()
    {
        var rows = "[" + string.Join(',', Enumerable.Repeat("{\"a\":[1,{\"b\":\"x\"}]}", 300_000)) + "]";
        using var flat = Json.Parse(rows);
        using var nested = Json.Parse(Nest("[", rows, "]", 60));
        Assert.Equal(300_000, flat.RootElement.GetArrayLength());
    }

    [Theory]
    [InlineData("""{"b":1,"a":{"d":[3,{"y":1,"x":2}],"c":null}}""", """{"a":{"c":null,"d":[3,{"x":2,"y":1}]},"b":1}""")]
    [InlineData("""[1.0,1e3,1e21,0.0000001,-0,12345678901234567890]""", """[1,1000,1e+21,1e-7,-0,12345678901234567000]""")]
    [InlineData("""{"a":1,"a":2}""", """{"a":2}""")]
    [InlineData("""{}""", """{}""")]
    [InlineData("""[]""", """[]""")]
    [InlineData("""[[],{},[{}]]""", """[[],{},[{}]]""")]
    [InlineData("\"<é&\\u0001\"", "\"<é&\\u0001\"")]
    public void Sorted_with_Go_numbers(string json, string expected) => Assert.Equal(expected, Rewritten(json));

    [Theory]
    [InlineData("""{"a":1,"b":{"c":1,"d":2}}""", """{"b":{"d":3,"e":4},"f":5}""", """{"a":1,"b":{"c":1,"d":3,"e":4},"f":5}""")]
    [InlineData("""{"a":[1,2],"b":true}""", """{"a":[3],"b":false}""", """{"a":[3],"b":false}""")]
    [InlineData("""{"a":{"b":1}}""", """{"a":null}""", """{"a":null}""")]
    [InlineData("""{"a":null}""", """{"a":{"b":1}}""", """{"a":{"b":1}}""")]
    [InlineData("""{"a":1}""", """{}""", """{"a":1}""")]
    [InlineData("""{"a":1}""", """{"a":"x"}""", "json: cannot unmarshal JSON string into Go number")]
    [InlineData("""{"a":{"b":1}}""", """{"a":[1]}""", "json: cannot unmarshal JSON array into Go object")]
    public void Merged_as_Go_decodes_into_a_map(string current, string value, string expected) => Assert.Equal(expected, Merge(current, value));

    static string Merge(string current, string value)
    {
        using var old = Json.Parse(current);
        using var doc = Json.Parse(value);
        try { return Json.Write(w => GoJson.WriteMerged(w, old.RootElement, doc.RootElement)); }
        catch (GoJsonException ex) { return ex.Message; }
    }

    static string? Duplicate(string json) => OnSmallStack(() =>
    {
        using var doc = Json.Parse(json);
        try { GoJson.CheckDuplicates(doc.RootElement); return null; }
        catch (GoJsonException ex) { return ex.Message; }
    });
}
