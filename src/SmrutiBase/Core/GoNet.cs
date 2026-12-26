using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace SmrutiBase;

/// <summary>
/// How Go's <c>net.Listen("tcp", address)</c> reads a listen address, which is what PocketBase's <c>serve --http</c> gets:
/// <c>SplitHostPort</c>, the port (a number, or a service name such as "http"), then the host (empty, "0.0.0.0" or
/// "::" for every interface; an IP; or a name, whose first IPv4 address is used). Errors carry Go's texts
/// ("listen tcp: address 8090: missing port in address").
/// </summary>
internal static class GoNet
{
    /// <summary>
    /// The address to listen on: <see cref="Any"/> for every interface (IPv4 and IPv6, as Go listens on an empty,
    /// "0.0.0.0" or "::" host), else <see cref="Ip"/>.
    /// </summary>
    internal readonly record struct ListenAddress(IPAddress? Ip, int Port)
    {
        public bool Any => Ip is null || Ip.Equals(IPAddress.Any) || Ip.Equals(IPAddress.IPv6Any);

        /// <summary>Go's TCPAddr.String: ":8090" for an empty host, "[::1]:8090" for IPv6.</summary>
        public override string ToString() => JoinHostPort(Ip?.ToString() ?? "", Port.ToString(CultureInfo.InvariantCulture));
    }

    /// <summary>Resolves <paramref name="address"/> as Go's net.Listen("tcp", ...) does; throws its error text.</summary>
    public static ListenAddress ResolveListen(string address)
    {
        if (address.Length == 0) address = ":http"; // net/http's fallback for an empty address
        var (host, service, error) = SplitHostPort(address);
        if (error is not null) throw new SmrutiApp.CommandException($"listen tcp: address {address}: {error}");
        var port = LookupPort(service);
        if (host.Length == 0) return new(null, port);
        if (IsIpLiteral(host) && IPAddress.TryParse(host, out var ip)) return new(ip, port);
        IPAddress[] found;
        try { found = Dns.GetHostAddresses(host); }
        catch (SocketException ex) when (ex.SocketErrorCode is SocketError.HostNotFound or SocketError.NoData)
        {
            throw new SmrutiApp.CommandException($"listen tcp: lookup {host}: no such host");
        }
        catch (SocketException ex) { throw new SmrutiApp.CommandException($"listen tcp: lookup {host}: {ex.Message}"); }
        if (found.Length == 0) throw new SmrutiApp.CommandException($"listen tcp: lookup {host}: no such host");
        return new(found.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork) ?? found[0], port);
    }

    // .NET also reads "1.2" or "0x1.2.3.4" as IPv4; Go's ParseAddr doesn't, so those are host names there.
    private static bool IsIpLiteral(string host) =>
        host.Contains(':') || (host.Split('.') is { Length: 4 } parts && parts.All(p => p.Length is > 0 and <= 3 && p.All(char.IsAsciiDigit) && (p.Length == 1 || p[0] != '0')));

    /// <summary>Go's net.SplitHostPort, with its error texts.</summary>
    public static (string Host, string Port, string? Error) SplitHostPort(string hostport)
    {
        const string MissingPort = "missing port in address", TooManyColons = "too many colons in address";
        var i = hostport.LastIndexOf(':');
        if (i < 0) return ("", "", MissingPort);
        string host;
        int j = 0, k = 0;
        if (hostport[0] == '[')
        {
            var end = hostport.IndexOf(']');
            if (end < 0) return ("", "", "missing ']' in address");
            if (end + 1 == hostport.Length) return ("", "", MissingPort);
            if (end + 1 != i) return ("", "", hostport[end + 1] == ':' ? TooManyColons : MissingPort);
            host = hostport[1..end];
            j = 1;
            k = end + 1;
        }
        else
        {
            host = hostport[..i];
            if (host.Contains(':')) return ("", "", TooManyColons);
        }
        if (hostport.IndexOf('[', j) >= 0) return ("", "", "unexpected '[' in address");
        if (hostport.IndexOf(']', k) >= 0) return ("", "", "unexpected ']' in address");
        return (host, hostport[(i + 1)..], null);
    }

    internal static string JoinHostPort(string host, string port) => host.Contains(':') ? $"[{host}]:{port}" : $"{host}:{port}";

    // Go's LookupPort for "tcp": a decimal number (signed, saturating), or a service name from the table Go falls back to.
    private static int LookupPort(string service)
    {
        int port;
        if (service.Length == 0) port = 0;
        else if (ParsePort(service) is { } n) port = n;
        else if (Services.TryGetValue(service.ToLowerInvariant(), out var known)) port = known;
        else throw new SmrutiApp.CommandException($"listen tcp: lookup tcp/{service}: unknown port");
        if (port is < 0 or > 65535) throw new SmrutiApp.CommandException($"listen tcp: address {service}: invalid port");
        return port;
    }

    private static int? ParsePort(string service)
    {
        const long Cutoff = 1 << 30;
        var s = service;
        var negative = false;
        if (s[0] == '+') s = s[1..];
        else if (s[0] == '-') { negative = true; s = s[1..]; }
        long n = 0;
        foreach (var ch in s)
        {
            if (!char.IsAsciiDigit(ch)) return null;
            if (n >= Cutoff) // saturated: the rest isn't read
            {
                n = uint.MaxValue;
                break;
            }
            n = n * 10 + (ch - '0');
        }
        var port = !negative && n >= Cutoff ? Cutoff - 1 : negative && n > Cutoff ? Cutoff : n;
        return (int)(negative ? -port : port);
    }

    // Go's own service names for tcp (net/lookup.go), which it uses when the system has none.
    private static readonly Dictionary<string, int> Services = new(StringComparer.Ordinal)
    {
        ["ftp"] = 21, ["ftps"] = 990, ["gopher"] = 70, ["http"] = 80, ["https"] = 443, ["imap2"] = 143, ["imap3"] = 220,
        ["imaps"] = 993, ["pop3"] = 110, ["pop3s"] = 995, ["smtp"] = 25, ["submissions"] = 465, ["ssh"] = 22, ["telnet"] = 23,
    };

    /// <summary>Go's text for a failed bind ("listen tcp 127.0.0.1:8090: bind: address already in use").</summary>
    public static string BindError(ListenAddress address, Exception ex)
    {
        var socket = ex as SocketException ?? ex.InnerException as SocketException ?? ex.InnerException?.InnerException as SocketException;
        var message = socket?.Message ?? ex.Message;
        // Go's errno texts start in lower case on Unix ("address already in use"); Windows' come from the system as here.
        if (!OperatingSystem.IsWindows() && message.Length > 0) message = char.ToLowerInvariant(message[0]) + message[1..];
        return $"listen tcp {address}: bind: {message}";
    }
}
