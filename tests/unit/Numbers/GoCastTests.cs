namespace SmrutiBase.Tests.Numbers;

/// <summary>
/// Go's int64(f) for numbers that don't fit, which differs by CPU: PocketBase's own answers on x64 and on ARM64
/// (tests/probe/values-js-probe.mjs, "numbers getters"). Each machine's probe sees only its own half.
/// </summary>
public class GoCastTests
{
    [Theory]
    [InlineData(9.3e18, long.MinValue, long.MaxValue)]
    [InlineData(1e21, long.MinValue, long.MaxValue)]
    [InlineData(-1e21, long.MinValue, long.MinValue)]
    [InlineData(9223372036854775808.0, long.MinValue, long.MaxValue)]
    [InlineData(-9223372036854775808.0, long.MinValue, long.MinValue)]
    [InlineData(double.PositiveInfinity, long.MinValue, long.MaxValue)]
    [InlineData(double.NaN, long.MinValue, 0L)]
    [InlineData(9223372036854774784.0, 9223372036854774784L, 9223372036854774784L)]
    [InlineData(-1.9, -1L, -1L)]
    [InlineData(1709168523000.7, 1709168523000L, 1709168523000L)]
    public void A_number_that_does_not_fit_becomes_what_the_CPU_makes_of_it(double value, long x64, long arm64)
    {
        Assert.Equal(x64, GoCast.Truncate(value, nearest: false));
        Assert.Equal(arm64, GoCast.Truncate(value, nearest: true));
    }

    // Go's uint8(f), by way of an int32 (tests/probe/structs-js-probe.mjs, "toBytes of the number")
    [Theory]
    [InlineData(255.9, 255, 255)]
    [InlineData(300.5, 44, 44)]
    [InlineData(2147483647.5, 255, 255)]
    [InlineData(2147483903.5, 0, 255)]
    [InlineData(4294967297.5, 0, 255)]
    [InlineData(1e20, 0, 255)]
    [InlineData(double.PositiveInfinity, 0, 255)]
    [InlineData(double.NaN, 0, 0)]
    public void A_byte_of_a_number_that_does_not_fit_is_what_the_CPU_makes_of_it(double value, int x64, int arm64)
    {
        Assert.Equal(x64, GoCast.ToByte(value, nearest: false));
        Assert.Equal(arm64, GoCast.ToByte(value, nearest: true));
    }

    // PocketBase's own answers for record.getStringSlice of a text field
    [Theory]
    [InlineData("a", "a")]
    [InlineData("""["a", "b", null, "", "a"]""", "a|b")]
    [InlineData("""["a", 5, "b"]""", """a|["a", 5, "b"]""")]
    [InlineData("""["a" """, """a|["a" """)]
    [InlineData("""["a"] x""", """a|["a"] x""")]
    [InlineData("""{"a": ["b"]}""", """{"a": ["b"]}""")]
    public void A_text_that_is_no_list_of_texts_gives_what_came_before_the_mistake_and_itself(string value, string expected) =>
        Assert.Equal(expected, string.Join('|', GoCast.ToUniqueStringSlice(value)));

    [Theory]
    [InlineData("""["a", 5, "b"]""", "a")]
    [InlineData("""["a", null, "b"]""", "a|b")]
    [InlineData("5", "")]
    public void A_JSON_value_gives_what_came_before_the_mistake(string json, string expected) =>
        Assert.Equal(expected, string.Join('|', GoCast.ToUniqueStringSlice(new GoJsonRaw(json))));
}
