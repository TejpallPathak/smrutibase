using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace SmrutiBase.GoHttp;

/// <summary>
/// What Go's crypto/tls and crypto/x509 say when a TLS connection can't be made, for the clients that stand on .NET's
/// SslStream ($http.send and the mailer): the certificate's error and the alert a server sends instead of a handshake.
/// </summary>
internal static class GoTls
{
    const string UnknownAuthority = "x509: certificate signed by unknown authority";

    /// <summary>
    /// Go's words for a certificate .NET refused, in the order each system's Go looks: Windows judges the chain before the
    /// name, macOS the dates, the chain, then the name, Linux the dates, the name, then the chain. Called while the handshake runs, because the certificate is
    /// gone afterwards.
    /// </summary>
    public static string CertificateError(X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors, string host)
    {
        if (certificate is null) return UnknownAuthority;
        using var c = X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
        var wrongName = errors.HasFlag(SslPolicyErrors.RemoteCertificateNameMismatch);
        if (OperatingSystem.IsWindows())
        {
            if (errors.HasFlag(SslPolicyErrors.RemoteCertificateChainErrors))
            {
                var status = X509ChainStatusFlags.NoError;
                foreach (var s in chain?.ChainStatus ?? []) status |= s.Status;
                return status switch
                {
                    X509ChainStatusFlags.NotTimeValid => Expired(""),
                    X509ChainStatusFlags.NotValidForUsage => "x509: certificate specifies an incompatible key usage",
                    _ => UnknownAuthority,
                };
            }
            return HostnameError(c, host);
        }
        var now = DateTime.Now;
        if (OperatingSystem.IsMacOS())
        {
            if (now > c.NotAfter) return Expired("\u201c" + c.GetNameInfo(X509NameType.SimpleName, false) + "\u201d certificate is expired");
            return wrongName && !errors.HasFlag(SslPolicyErrors.RemoteCertificateChainErrors) ? HostnameError(c, host) : UnknownAuthority;
        }
        if (now < c.NotBefore) return Expired("current time " + Rfc3339(now) + " is before " + Rfc3339(c.NotBefore.ToUniversalTime()));
        if (now > c.NotAfter) return Expired("current time " + Rfc3339(now) + " is after " + Rfc3339(c.NotAfter.ToUniversalTime()));
        return wrongName ? HostnameError(c, host) : UnknownAuthority;
    }

    static string Expired(string detail) => "x509: certificate has expired or is not yet valid: " + detail;

    static string Rfc3339(DateTime t) => t.ToString("yyyy-MM-dd'T'HH:mm:ssK", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>x509.HostnameError's text.</summary>
    static string HostnameError(X509Certificate2 cert, string host)
    {
        const int maxNames = 100;
        var dns = new List<string>();
        var ips = new List<string>();
        var hasNames = false;
        foreach (var ext in cert.Extensions)
        {
            if (ext is not X509SubjectAlternativeNameExtension san) continue;
            hasNames = true;
            dns.AddRange(san.EnumerateDnsNames());
            ips.AddRange(san.EnumerateIPAddresses().Select(a => a.ToString()));
        }
        if (!hasNames && Matches(cert.GetNameInfo(X509NameType.SimpleName, false), host)) return "x509: certificate relies on legacy Common Name field, use SANs instead";
        string valid;
        if (NetIp.TryParse(host, out _))
        {
            if (ips.Count == 0) return "x509: cannot validate certificate for " + host + " because it doesn't contain any IP SANs";
            if (ips.Count >= maxNames) return "x509: certificate is valid for " + ips.Count + " IP SANs, but none matched " + host;
            valid = string.Join(", ", ips);
        }
        else
        {
            if (dns.Count >= maxNames) return "x509: certificate is valid for " + dns.Count + " names, but none matched " + host;
            valid = string.Join(", ", dns);
        }
        if (valid.Length == 0) return "x509: certificate is not valid for any names, but wanted to match " + host;
        return "x509: certificate is valid for " + valid + ", not " + host;
    }

    // matchHostnames: the same labels, and "*" for the first one
    static bool Matches(string pattern, string host)
    {
        var p = pattern.TrimEnd('.').Split('.');
        var h = host.TrimEnd('.').Split('.');
        if (pattern.Length == 0 || p.Length != h.Length) return false;
        for (var i = 0; i < p.Length; i++)
            if (!(i == 0 && p[i] == "*") && !p[i].Equals(h[i], StringComparison.OrdinalIgnoreCase)) return false;
        return true;
    }

    /// <summary>
    /// The alert in the first record of a server that refuses the handshake ("tls: handshake failure"), or null when the
    /// record is another one or only a warning. <paramref name="start"/> is the record's header and its first two bytes.
    /// </summary>
    public static string? AlertError(ReadOnlySpan<byte> start)
    {
        const byte alertRecord = 21, fatal = 2;
        if (start.Length < 7 || start[0] != alertRecord || start[5] != fatal) return null;
        return "tls: " + (start[6] switch
        {
            0 => "close notify",
            10 => "unexpected message",
            20 => "bad record MAC",
            21 => "decryption failed",
            22 => "record overflow",
            30 => "decompression failure",
            40 => "handshake failure",
            42 => "bad certificate",
            43 => "unsupported certificate",
            44 => "revoked certificate",
            45 => "expired certificate",
            46 => "unknown certificate",
            47 => "illegal parameter",
            48 => "unknown certificate authority",
            49 => "access denied",
            50 => "error decoding message",
            51 => "error decrypting message",
            60 => "export restriction",
            70 => "protocol version not supported",
            71 => "insufficient security level",
            80 => "internal error",
            86 => "inappropriate fallback",
            90 => "user canceled",
            100 => "no renegotiation",
            109 => "missing extension",
            110 => "unsupported extension",
            111 => "certificate unobtainable",
            112 => "unrecognized name",
            113 => "bad certificate status response",
            114 => "bad certificate hash value",
            115 => "unknown PSK identity",
            116 => "certificate required",
            120 => "no application protocol",
            121 => "encrypted client hello required",
            var other => "alert(" + other + ")",
        });
    }
}
