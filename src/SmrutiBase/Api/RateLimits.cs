using System.Net;

namespace SmrutiBase;

/// <summary>
/// PocketBase's rate limiting (apis/middlewares_rate_limit.go): the rule match, the limiters kept in the app store
/// (one per rule and route, each counting requests per client IP in fixed windows), the clean-up cron job and the
/// reset on every settings reload. The middlewares are <see cref="Apis"/>' <c>RateLimit</c> and
/// <c>CollectionPathRateLimit</c>.
/// </summary>
internal static class RateLimits
{
    internal const string StoreKey = "__pbRateLimiters__";
    internal const string CronKey = "__pbRateLimitersCleanup__";
    internal const string SettingsHookId = "__pbRateLimitersSettingsHook__";

    /// <summary>The extra limit on OTP checks (record_auth_with_otp.go): 5 attempts per 180 s, per record and client IP.</summary>
    internal static readonly RateLimitRule OtpRule = new() { MaxRequests = 5, Duration = 180 };

    /// <summary>How often one OAuth2 sign-in can be confirmed, whatever the settings say.</summary>
    internal static readonly RateLimitRule OAuth2ConfirmRule = new() { MaxRequests = 3, Duration = 180 };

    /// <summary>The failed-search limit behind the list timing throttle (record_crud.go's listTimingRateLimitRule).</summary>
    internal static readonly RateLimitRule ListTimingRule = new() { MaxRequests = 3, Duration = 3 };

    private static readonly string[] AuthAudience = [RateLimitRule.AudienceAll, RateLimitRule.AudienceAuth];
    private static readonly string[] GuestAudience = [RateLimitRule.AudienceAll, RateLimitRule.AudienceGuest];

    /// <summary>skipRateLimit: off, a superuser, or a client IP in excludedIPs.</summary>
    internal static bool Skip(RequestEvent e)
    {
        var settings = e.App.State.Settings.Current.RateLimits;
        return !settings.Enabled || e.HasSuperuserAuth() || (settings.ExcludedIPs.Count > 0 && IsIpInList(settings.ExcludedIPs, e.RealIp()));
    }

    internal static string[] DefaultAudience(RequestEvent e) => e.Auth is not null ? AuthAudience : GuestAudience;

    /// <summary>The request's own labels: "METHOD /path" and "/path".</summary>
    internal static string[] DefaultLabels(RequestEvent e)
    {
        var path = GoRequestPath.Decoded(e.HttpContext);
        return [e.Request.Method + " " + path, path];
    }

    /// <summary>
    /// checkCollectionRateLimit: the collection's own tags ("posts:create"), then the wildcard ones ("*:create"), then
    /// the request's labels; a limiter for each collection, route and tag list.
    /// </summary>
    internal static void CheckCollection(RequestEvent e, Collection collection, params string[] baseTags)
    {
        if (Skip(e)) return;
        var labels = new List<string>(2 + baseTags.Length * 2);
        var rtId = collection.Id + e.State.Pattern;
        foreach (var tag in baseTags)
        {
            rtId += tag;
            labels.Add(collection.Name + ":" + tag);
        }
        foreach (var tag in baseTags) labels.Add("*:" + tag);
        labels.AddRange(DefaultLabels(e));
        if (e.App.State.Settings.Current.RateLimits.FindRateLimitRule(labels, DefaultAudience(e)) is { } rule)
            Check(e, rtId + rule.Audience, rule);
    }

    /// <summary>
    /// checkRateLimit: counts the request against the limiter <paramref name="rtId"/> (made with the rule's limits on
    /// first use) for the client IP, and throws PocketBase's 429 once the window's requests are used up. It doesn't look
    /// at the settings' switch, so the OTP and list timing checks run even with the rate limits off.
    /// </summary>
    internal static void Check(RequestEvent e, string rtId, RateLimitRule rule)
    {
        if (!Allowed(e, rtId, rule))
            throw new ApiException(429, "Too Many Requests.") { Details = "triggered rate limit rule: " + rule };
    }

    /// <summary>The check without the error: false when the request is over the rule's limit.</summary>
    internal static bool Allowed(RequestEvent e, string rtId, RateLimitRule rule)
    {
        switch (rule.Audience)
        {
            case RateLimitRule.AudienceGuest when e.Auth is not null: return true;
            case RateLimitRule.AudienceAuth when e.Auth is null: return true;
        }
        var app = e.App;
        // (both are there but for the first request, and a function for GetOrSet is an object of its own)
        if ((app.Store().Get(StoreKey) ?? FirstStore(app)) is not Store<string, Limiter> limiters)
        {
            app.Logger().Warn("Failed to retrieve app rate limiters store");
            return true;
        }
        var limiter = limiters.Get(rtId) ?? FirstLimiter(limiters, rtId, rule);
        var key = e.RealIp();
        if (key.Length == 0)
        {
            app.Logger().Warn("Empty rate limit client key");
            return true;
        }
        return limiter.IsAllowed(key);
    }

    private static object? FirstStore(SmrutiApp app) => app.Store().GetOrSet(StoreKey, () => InitStore(app));

    private static Limiter FirstLimiter(Store<string, Limiter> limiters, string rtId, RateLimitRule rule) =>
        limiters.GetOrSet(rtId, () => new Limiter(rule.MaxRequests, rule.Duration, 1800));

    /// <summary>destroyRateLimitersStore: the settings hook, the clean-up job and the limiters go.</summary>
    internal static void DestroyStore(SmrutiApp app)
    {
        app.OnSettingsReload().Unbind(SettingsHookId);
        app.Cron().Remove(CronKey);
        app.Store().Remove(StoreKey);
    }

    private static Store<string, Limiter> InitStore(SmrutiApp app)
    {
        // At minute 2 of every hour: PocketBase offsets it a little, as many clean-up jobs run at minute 0.
        app.Cron().Add(CronKey, "2 * * * *", () =>
        {
            if (app.Store().Get(StoreKey) is not Store<string, Limiter> limiters) return;
            foreach (var limiter in limiters.Values()) limiter.Clean();
        });
        app.OnSettingsReload().Bind(new()
        {
            Id = SettingsHookId,
            Func = async e =>
            {
                await e.Next();
                DestroyStore(e.App);
            },
        });
        return new Store<string, Limiter>();
    }

    /// <summary>
    /// isIPInList: netip's rules, so an address matches an entry of the same family only (an IPv4-mapped IPv6 address
    /// isn't an IPv4 one), and an address with a zone matches no subnet.
    /// </summary>
    internal static bool IsIpInList(IReadOnlyList<string> ipsOrSubnets, string ip)
    {
        if (ipsOrSubnets.Count == 0 || ip.Length == 0) return false;
        if (!Validators.TryParseAddr(ip, out var search, out var searchZone)) return false;
        foreach (var item in ipsOrSubnets)
        {
            if (Validators.TryParsePrefix(item, out var network, out var bits))
            {
                if (searchZone.Length == 0 && InPrefix(search, network, bits)) return true;
                continue;
            }
            if (Validators.TryParseAddr(item, out var addr, out var zone) && SameAddress(addr, search) && zone == searchZone) return true;
        }
        return false;
    }

    private static bool SameAddress(IPAddress a, IPAddress b)
    {
        if (a.AddressFamily != b.AddressFamily) return false;
        Span<byte> x = stackalloc byte[16], y = stackalloc byte[16];
        a.TryWriteBytes(x, out var lx);
        b.TryWriteBytes(y, out var ly);
        return x[..lx].SequenceEqual(y[..ly]);
    }

    private static bool InPrefix(IPAddress ip, IPAddress network, int bits)
    {
        if (ip.AddressFamily != network.AddressFamily) return false;
        Span<byte> a = stackalloc byte[16], b = stackalloc byte[16];
        ip.TryWriteBytes(a, out var len);
        network.TryWriteBytes(b, out _);
        for (var i = 0; i < len && bits > 0; i++, bits -= 8)
        {
            var mask = bits >= 8 ? 0xFF : (byte)(0xFF << (8 - bits));
            if ((a[i] & mask) != (b[i] & mask)) return false;
        }
        return true;
    }

    /// <summary>PocketBase's rateLimiter: a fixed-window counter per client key.</summary>
    internal sealed class Limiter(long maxAllowed, long interval, long minDeleteInterval)
    {
        private readonly Lock _lock = new();
        private Dictionary<string, Client> _clients = new(StringComparer.Ordinal);
        private long _totalDeleted;

        public bool IsAllowed(string key)
        {
            Client? client;
            lock (_lock)
            {
                if (!_clients.TryGetValue(key, out client)) _clients[key] = client = new Client(maxAllowed, interval);
            }
            return client.Consume();
        }

        /// <summary>Drops the clients idle for longer than the minimum delete interval.</summary>
        public void Clean()
        {
            lock (_lock)
            {
                var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                foreach (var (key, client) in _clients.ToList())
                {
                    if (!client.HasExpired(now, minDeleteInterval)) continue;
                    _clients.Remove(key);
                    _totalDeleted++;
                }
                // Go's maps never shrink, so PocketBase copies the map after many deletions; so does this.
                if (_totalDeleted >= 300)
                {
                    _clients = new Dictionary<string, Client>(_clients, StringComparer.Ordinal);
                    _totalDeleted = 0;
                }
            }
        }
    }

    /// <summary>PocketBase's rateClient: the fixed window, in whole Unix seconds.</summary>
    internal sealed class Client(long maxAllowed, long interval)
    {
        private readonly Lock _lock = new();
        private long _available;
        private long _start;

        public bool HasExpired(long relativeNow, long minElapsed)
        {
            lock (_lock) return relativeNow - (_start + interval) > minElapsed;
        }

        public bool Consume()
        {
            lock (_lock)
            {
                var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                if (now - _start >= interval)
                {
                    _available = maxAllowed;
                    _start = now;
                }
                if (_available <= 0) return false;
                _available--;
                return true;
            }
        }
    }
}
