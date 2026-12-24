using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SmrutiBase.Tests;

/// <summary>PocketBase's tests of its tools/picker package (the ?fields= option) on Core/Picker.cs.</summary>
public class PickerTests
{
    private static string Pick(string json, string fields)
    {
        var picker = Picker.Parse(fields);
        return picker is null ? json : Encoding.UTF8.GetString(Json.WriteBytes(w => picker.Write(w, Encoding.UTF8.GetBytes(json))));
    }

    // Go writes a map's keys sorted here.
    private static JsonNode? Sorted(JsonNode? node) => node switch
    {
        JsonObject o => new JsonObject(o.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => KeyValuePair.Create(p.Key, Sorted(p.Value)))),
        JsonArray a => new JsonArray([.. a.Select(Sorted)]),
        _ => node?.DeepClone(),
    };

    [Fact]
    public void PickFields() =>
        GoTable.Run("tools/picker/pick_test.go:TestPickFields", row =>
        {
            var data = row.GetProperty("data");
            // the table's own modifier, "broken", and a search.Result (its items are picked) are the test's, not the picker's
            // (a text that isn't UTF-8 can't reach it: SmrutiBase's texts are .NET strings)
            if (row.Text("fields").Contains("broken", StringComparison.Ordinal) || row.GetRawText().Contains("$bytes", StringComparison.Ordinal) || row.GetRawText().Contains("TotalItems", StringComparison.Ordinal)) return null;
            return GoTable.Fails(row.Flag("expectError"), () => Sorted(JsonNode.Parse(Pick(data.GetRawText(), row.Text("fields"))))?.ToJsonString() ?? "null",
                Sorted(row.Flag("expectError") ? null : JsonNode.Parse(row.Text("result")))?.ToJsonString() ?? "null");
        }, goCode: 1);

    [Fact]
    public void NewExcerptModifier() =>
        GoTable.Run("tools/picker/excerpt_modifier_test.go:TestNewExcerptModifier", row =>
        {
            var args = row.Texts("args");
            return GoTable.Fails(row.Flag("expectError"), () => Picker.Excerpt.New(args), row.Flag("expectError") ? null : new Picker.Excerpt(12, args.Count > 1 && args[1] == "t"));
        });

    private const string Html = " <script>var a = 123;</script>   <p>Hello</p><div id=\"test_id\">t   est<b>12\n\t3</b><span>456</span></div><span>word <b>7</b> 89<span>!<b>?</b><b> a </b><b>b </b>c</span>#<h1>title</h1>";
    private const string Plain = "Hello t est12 3456 word 7 89!? a b c# title";

    // TestExcerptModifierModify; its table is made of variables, so it is written here
    [Theory]
    [InlineData("excerpt(2)", Html, "He")]
    [InlineData("excerpt(43)", Html, Plain)]
    [InlineData("excerpt(48)", Html, Plain)]
    [InlineData("excerpt(2, t)", Html, "He...")]
    [InlineData("excerpt(43, t)", Html, Plain)]
    [InlineData("excerpt(48,t)", Html, Plain)]
    [InlineData("excerpt(4, t)", "аб\nв ", "аб в")]
    [InlineData("excerpt(3, t)", "аб\nв ", "аб...")]
    [InlineData("excerpt(3)", "😀😀😀😀", "😀😀😀")]
    [InlineData("excerpt(50)", "<p>a &amp; b</p><p>c</p>", "a & b c")]
    public void ExcerptModifierModify(string modifier, string value, string want)
    {
        Assert.Equal(43, Plain.Length);
        var json = new JsonObject { ["v"] = value }.ToJsonString();
        Assert.Equal(want, JsonNode.Parse(Pick(json, "v:" + modifier))!["v"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("a:nope", "missing or invalid modifier \"nope\"")]
    [InlineData("a:", "invalid or empty modifier expression \"\"")]
    [InlineData("a:excerpt", "max argument is required - expected (max, withEllipsis?)")]
    [InlineData("a:excerpt(1,true,3)", "too many arguments - expected (max, withEllipsis?)")]
    [InlineData("a:excerpt(0)", "max argument must be > 0")]
    [InlineData("a,(b", "unbalanced parenthesis or quoted expression: \"(b\"")]
    public void Refuses_what_PocketBase_refuses(string fields, string error) =>
        Assert.Equal(error, Assert.Throws<PickerException>(() => Picker.Parse(fields)).Message);

    [Theory]
    [InlineData("a,a.b", """{"a":{"b":1,"c":2}}""")]
    [InlineData("a.b", """{"a":{"b":1}}""")]
    [InlineData("*,a.c", """{"a":{"c":2},"d":[{"e":"text"},{"e":"x","f":3}],"g":["x"]}""")]
    [InlineData("d.e:excerpt(2),g.x", """{"d":[{"e":"te"},{"e":"x"}],"g":["x"]}""")]
    [InlineData("none", "{}")]
    public void Picks_paths(string fields, string want) =>
        Assert.Equal(want, Pick("""{"a":{"b":1,"c":2},"d":[{"e":"text"},{"e":"x","f":3}],"g":["x"]}""", fields));
}
