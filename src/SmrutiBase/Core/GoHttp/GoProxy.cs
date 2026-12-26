namespace SmrutiBase.GoHttp;

/// <summary>
/// http.ProxyFromEnvironment (golang.org/x/net/http/httpproxy): HTTP_PROXY, HTTPS_PROXY and NO_PROXY (or their lower
/// case names), read once per process as Go reads them.
/// </summary>
internal static class GoProxy
{
    sealed class Config
    {
        public NetUrl? Http, Https;
        public bool Cgi, MatchAll;
        public readonly List<(NetIp Ip, int Bits)> Cidrs = [];
        public readonly List<(NetIp Ip, string Port)> Ips = [];
        public readonly List<(string Host, string Port, bool MatchHost)> Domains = [];
    }

    static readonly Lazy<Config> s_config = new(FromEnvironment);

    static string EnvAny(params string[] names)
    {
        foreach (var n in names)
            if (Environment.GetEnvironmentVariable(n) is { Length: > 0 } v) return v;
        return "";
    }

    static Config FromEnvironment()
    {
        var c = new Config
        {
            Http = ParseProxy(GoStr.FromText(EnvAny("HTTP_PROXY", "http_proxy"))),
            Https = ParseProxy(GoStr.FromText(EnvAny("HTTPS_PROXY", "https_proxy"))),
            Cgi = Environment.GetEnvironmentVariable("REQUEST_METHOD") is { Length: > 0 },
        };
        foreach (var raw in EnvAny("NO_PROXY", "no_proxy").Split(','))
        {
            var p = GoStr.FromText(raw.Trim().ToLowerInvariant());
            if (p.Length == 0) continue;
            if (p == "*")
            {
                c.MatchAll = true;
                return c;
            }
            if (TryParseCidr(p, out var cidr))
            {
                c.Cidrs.Add(cidr);
                continue;
            }
            string phost, pport = "";
            if (TrySplitHostPort(p, out var h, out var port))
            {
                if (h.Length == 0) continue;
                phost = h;
                pport = port;
                if (phost[0] == '[' && phost[^1] == ']') phost = phost[1..^1];
            }
            else phost = p;
            if (ParseIp(phost) is { } pip)
            {
                c.Ips.Add((pip, pport));
                continue;
            }
            if (phost.Length == 0) continue;
            if (phost.StartsWith("*.", StringComparison.Ordinal)) phost = phost[1..];
            var matchHost = false;
            if (phost[0] != '.')
            {
                matchHost = true;
                phost = "." + phost;
            }
            phost = GoHttpClient.IdnaAscii(phost);
            c.Domains.Add((phost, pport, matchHost));
        }
        return c;
    }

    /// <summary>httpproxy's parseProxy: a value that isn't an http, https or socks5 URL is tried again with "http://".</summary>
    static NetUrl? ParseProxy(string proxy)
    {
        if (proxy.Length == 0) return null;
        NetUrl? url = null;
        try
        {
            url = NetUrl.Parse(proxy);
        }
        catch (GoNetError)
        {
        }
        if (url is null || url.Scheme is not ("http" or "https" or "socks5"))
        {
            try
            {
                return NetUrl.Parse("http://" + proxy);
            }
            catch (GoNetError)
            {
            }
        }
        return url;
    }

    /// <summary>The proxy for a request URL, or null for none.</summary>
    public static NetUrl? ProxyFor(NetUrl reqUrl)
    {
        var cfg = s_config.Value;
        NetUrl? proxy = null;
        if (reqUrl.Scheme == "https") proxy = cfg.Https;
        else if (reqUrl.Scheme == "http")
        {
            proxy = cfg.Http;
            if (proxy is not null && cfg.Cgi)
                throw new GoNetError("refusing to use HTTP_PROXY value in CGI environment; see golang.org/s/cgihttpproxy");
        }
        if (proxy is null) return null;
        return UseProxy(cfg, GoHttpClient.CanonicalAddr(reqUrl)) ? proxy : null;
    }

    static bool UseProxy(Config cfg, string addr)
    {
        if (addr.Length == 0) return true;
        if (!TrySplitHostPort(addr, out var host, out var port)) return false;
        if (host == "localhost") return false;
        var ip = ParseIp(host);
        if (ip is { IsLoopback: true }) return false;
        if (cfg.MatchAll) return false;
        addr = host.Trim().ToLowerInvariant();
        if (ip is { } ipv)
        {
            foreach (var (net, bits) in cfg.Cidrs)
                if (Contains(net, bits, ipv)) return false;
            foreach (var (mip, mport) in cfg.Ips)
                if (mip.Bytes.AsSpan().SequenceEqual(ipv.Bytes) && (mport.Length == 0 || mport == port)) return false;
        }
        foreach (var (dhost, dport, matchHost) in cfg.Domains)
        {
            if (ip is not null) continue;
            if (addr.EndsWith(dhost, StringComparison.Ordinal) || (matchHost && addr == dhost[1..]))
                if (dport.Length == 0 || dport == port) return false;
        }
        return true;
    }

    /// <summary>net.ParseIP: an IPv4 or IPv6 address without a zone.</summary>
    static NetIp? ParseIp(string s) => NetIp.TryParse(s, out var ip) && ip.Zone.Length == 0 ? ip : null;

    static bool TryParseCidr(string s, out (NetIp Ip, int Bits) cidr)
    {
        cidr = default;
        var slash = s.IndexOf('/');
        if (slash < 0) return false;
        if (ParseIp(s[..slash]) is not { } ip) return false;
        var bitsText = s[(slash + 1)..];
        if (bitsText.Length is 0 or > 3 || bitsText.Any(c => c is < '0' or > '9')) return false;
        var bits = int.Parse(bitsText, System.Globalization.CultureInfo.InvariantCulture);
        if (bits > (ip.Is4 ? 32 : 128)) return false;
        cidr = (ip, bits);
        return true;
    }

    static bool Contains(NetIp net, int bits, NetIp ip)
    {
        int offset;
        if (net.Is4)
        {
            if (!ip.Is4) return false;
            offset = 12;
        }
        else offset = 0;
        for (var i = 0; i < bits; i++)
        {
            var b = offset + i / 8;
            var mask = 0x80 >> (i % 8);
            if ((net.Bytes[b] & mask) != (ip.Bytes[b] & mask)) return false;
        }
        return true;
    }

    /// <summary>net.SplitHostPort.</summary>
    static bool TrySplitHostPort(string hostport, out string host, out string port)
    {
        host = port = "";
        var i = hostport.LastIndexOf(':');
        if (i < 0) return false;
        if (hostport.StartsWith('['))
        {
            var end = hostport.IndexOf(']');
            if (end < 0) return false;
            if (end + 1 == hostport.Length || end + 1 != i) return false;
            host = hostport[1..end];
            if (host.Contains('[') || host.Contains(']')) return false;
        }
        else
        {
            host = hostport[..i];
            if (host.Contains(':') || host.Contains('[') || host.Contains(']')) return false;
        }
        port = hostport[(i + 1)..];
        return !port.Contains('[') && !port.Contains(']');
    }
}
