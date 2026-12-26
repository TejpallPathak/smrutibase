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
}
