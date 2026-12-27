namespace SmrutiBase.Tests.Database;

/// <summary>
/// What a column's value means to its field (B63). SQLite gives a json field's 5 back as an integer, and another program
/// can have written anything: the same rules as PocketBase, which tests/probe/scans-js-probe.mjs compares for each type.
/// </summary>
public class StoredValuesTests
{
    private static Field F(string type, int most = 1) => new() { Name = "f", Type = type, MaxSelect = most };

    [Theory]
    [InlineData("json", 5L, "5")]
    [InlineData("json", 1.5, "1.5")]
    [InlineData("json", "{\"a\":1}", "{\"a\":1}")]
    [InlineData("json", "", "\"\"")]
    [InlineData("json", "abc", "\"abc\"")]
    [InlineData("json", "[1,", "\"[1,\"")]
    [InlineData("json", "null", "null")]
    [InlineData("number", 5L, 5L)]
    [InlineData("number", 9007199254740993L, 9007199254740992.0)]
    [InlineData("number", "abc", 0.0)]
    [InlineData("number", "1.5", 1.5)]
    [InlineData("bool", 1L, 1L)]
    [InlineData("bool", 2L, 0L)]
    [InlineData("bool", "true", 1L)]
    [InlineData("bool", "yes", 0L)]
    [InlineData("date", "2024-02-28 03:04:05.678Z", "2024-02-28 03:04:05.678Z")]
    [InlineData("date", "2024-02-30 03:04:05.678Z", "")]
    [InlineData("date", "2024-02-29 03:04:05.678Z", "2024-02-29 03:04:05.678Z")]
    [InlineData("date", "2024-02-28", "2024-02-28 00:00:00.000Z")]
    [InlineData("date", "2024-02-28T03:04:05+02:00", "2024-02-28 01:04:05.000Z")]
    [InlineData("date", "0001-01-01 00:00:00.000Z", "")]
    [InlineData("date", "soon", "")]
    [InlineData("autodate", 0L, "")]
    [InlineData("text", 5L, "5")]
    [InlineData("text", "a", "a")]
    [InlineData("select", "a", "a")]
    [InlineData("select", "[\"a\",\"b\"]", "b")]
    [InlineData("relation", "[]", "")]
    [InlineData("geoPoint", "{\"lon\":1.5,\"lat\":-2}", "{\"lon\":1.5,\"lat\":-2}")]
    [InlineData("geoPoint", "{\"lat\":-2,\"lon\":1.50}", "{\"lon\":1.5,\"lat\":-2}")]
    [InlineData("geoPoint", "{\"lon\":0.05,\"lat\":1e2}", "{\"lon\":0.05,\"lat\":100}")]
    [InlineData("geoPoint", "", "{\"lon\":0,\"lat\":0}")]
    public void Reads_a_value_as_its_field_does(string type, object raw, object want) => Assert.Equal(want, StoredValues.Of(F(type), raw));

    [Theory]
    [InlineData("[]", "[]")]
    [InlineData("[\"a\",\"b\"]", "[\"a\",\"b\"]")]
    [InlineData("a", "[\"a\"]")]
    [InlineData("", "[]")]
    [InlineData("[\"a\",\"a\",\"\"]", "[\"a\"]")]
    [InlineData("[\"a\", \"b\"]", "[\"a\",\"b\"]")]
    [InlineData("[\"a\\u0062\"]", "[\"ab\"]")]
    [InlineData("[\"a\",5]", "[\"a\",\"[\\\"a\\\",5]\"]")]
    [InlineData("[\"a\"", "[\"a\",\"[\\\"a\\\"\"]")]
    [InlineData(5L, "[\"5\"]")]
    public void Reads_a_list(object raw, string want) => Assert.Equal(want, StoredValues.Of(F("select", 3), raw));

    [Fact]
    public void Leaves_what_the_field_wrote_as_it_is()
    {
        // the same object comes back: nothing is parsed and written again for a row that the server stored
        var many = "[" + string.Join(',', Enumerable.Range(100, 60).Select(i => $"\"item{i}\"")) + "]";
        foreach (var (field, raw) in new (Field, object)[]
        {
            (F("json"), "{\"a\":[1,2]}"), (F("number"), 1.5), (F("bool"), 1L), (F("date"), "2024-02-28 03:04:05.678Z"), (F("text"), "text"),
            (F("select"), "a"), (F("relation", 100), many), (F("geoPoint"), "{\"lon\":12.345678,\"lat\":-0.5}"),
        })
            Assert.Same(raw, StoredValues.Of(field, raw));
    }

    [Fact]
    public void Reads_a_blob_as_text_and_nothing_as_nothing()
    {
        Assert.Equal("a", StoredValues.Of(F("text"), "a"u8.ToArray()));
        Assert.Equal("{}", StoredValues.Of(F("json"), "{}"u8.ToArray()));
        Assert.All(new[] { "text", "number", "bool", "json", "date", "geoPoint", "select" }, type => Assert.Null(StoredValues.Of(F(type), null)));
    }

    [Theory]
    [InlineData(5L, "[GeoPoint] unable to scan value 5: json: cannot unmarshal JSON number into Go types.GeoPoint")]
    [InlineData("[1,2]", "[GeoPoint] unable to scan value [1,2]: json: cannot unmarshal JSON array into Go types.GeoPoint")]
    [InlineData("{\"lon\":", "[GeoPoint] unable to scan value {\"lon\":: jsontext: unexpected EOF within \"/lon\" after offset 7")]
    public void Refuses_a_record_whose_point_is_none(object raw, string error) => Assert.Equal(error, Assert.Throws<StoredValueException>(() => StoredValues.Of(F("geoPoint"), raw)).Message);
}
