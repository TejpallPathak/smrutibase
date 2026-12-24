namespace SmrutiBase.Tests.Api;

/// <summary>PocketBase's rate limiter (Api/RateLimits.cs): a fixed window for each client. Its rules are compared over
/// HTTP by tests/probe/ratelimit-probe.mjs.</summary>
public class RateLimitTests
{
    [Fact]
    public void A_client_has_its_own_window()
    {
        var limiter = new RateLimits.Limiter(maxAllowed: 2, interval: 3600, minDeleteInterval: 60);
        Assert.Equal([true, true, false, false], [limiter.IsAllowed("a"), limiter.IsAllowed("a"), limiter.IsAllowed("a"), limiter.IsAllowed("a")]);
        Assert.True(limiter.IsAllowed("b"));
    }

    [Fact]
    public async Task A_new_window_starts_when_the_old_one_ends()
    {
        var limiter = new RateLimits.Limiter(maxAllowed: 1, interval: 1, minDeleteInterval: 60);
        Assert.True(limiter.IsAllowed("a"));
        await Task.Delay(1_100);
        Assert.True(limiter.IsAllowed("a"));
    }

    [Theory]
    [InlineData(-3_700, true)] // the window plus this has passed: forgotten, so it may ask again
    [InlineData(60, false)] // still within it: the refusal stands
    public void Cleaning_forgets_only_the_clients_idle_for_long(long minDeleteInterval, bool allowedAgain)
    {
        var limiter = new RateLimits.Limiter(maxAllowed: 1, interval: 3600, minDeleteInterval);
        for (var i = 0; i < 400; i++) Assert.True(limiter.IsAllowed("client " + i));
        limiter.Clean();
        for (var i = 0; i < 400; i++) Assert.Equal(allowedAgain, limiter.IsAllowed("client " + i));
    }

    [Theory]
    [InlineData("10.1.2.3", "10.1.2.3", true)]
    [InlineData("10.1.2.3", "10.1.2.4", false)]
    [InlineData("10.1.2.0/24", "10.1.2.255", true)]
    [InlineData("10.1.2.0/24", "10.1.3.0", false)]
    [InlineData("10.1.2.128/25", "10.1.2.127", false)]
    [InlineData("0.0.0.0/0", "203.0.113.9", true)]
    [InlineData("0.0.0.0/0", "::1", false)]
    [InlineData("10.1.2.3", "::ffff:10.1.2.3", false)]
    [InlineData("2001:db8::/33", "2001:db8:7fff::1", true)]
    [InlineData("2001:db8::/33", "2001:db8:8000::1", false)]
    [InlineData("fe80::/10", "fe80::1%eth0", false)]
    [InlineData("fe80::1%eth0", "fe80::1%eth0", true)]
    [InlineData("10.1.2.3", "", false)]
    [InlineData("10.1.2.3", "not an address", false)]
    public void An_address_is_in_a_list(string entry, string ip, bool expected) => Assert.Equal(expected, RateLimits.IsIpInList(["192.0.2.1", entry], ip));
}
