using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace SmrutiBase.Acme;

/// <summary>A certificate with its key and chain, as it is stored and as a TLS connection uses it.</summary>
internal sealed class HostCertificate : IDisposable
{
    private readonly X509Certificate2 _pair;

    private HostCertificate(X509Certificate2 pair, X509Certificate2Collection chain, string pem)
    {
        _pair = pair;
        Pem = pem;
        // kept, because whoever waits for a renewal may ask after the server has stopped
        (NotBefore, NotAfter) = (pair.NotBefore, pair.NotAfter);
        // One context for the certificate's whole life: it is also what lets a visitor resume a TLS session.
        Tls = Options(SslStreamCertificateContext.Create(pair, chain, offline: true), [SslApplicationProtocol.Http2, SslApplicationProtocol.Http11]);
    }

    /// <summary>The key and the certificates, the domain's first, as autocert stores them.</summary>
    public string Pem { get; }

    public DateTimeOffset NotBefore { get; }
    public DateTimeOffset NotAfter { get; }

    /// <summary>What a connection for this domain is made with.</summary>
    public SslServerAuthenticationOptions Tls { get; }

    /// <summary>
    /// autocert's validCert, then the certificate ready for use: it must be for <paramref name="domain"/> and for the key,
    /// and valid at <paramref name="now"/>.
    /// </summary>
    public static HostCertificate Create(string domain, AcmeKey key, IReadOnlyList<byte[]> chain, DateTimeOffset now)
    {
        var all = new X509Certificate2Collection();
        try
        {
            foreach (var der in chain) all.Add(X509CertificateLoader.LoadCertificate(der));
        }
        catch (CryptographicException) { throw new AcmeException("acme/autocert: no public key found"); }
        if (all.Count == 0) throw new AcmeException("acme/autocert: no public key found");
        var leaf = all[0];
        if (now < leaf.NotBefore) throw new AcmeException("acme/autocert: certificate is not valid yet");
        if (now > leaf.NotAfter) throw new AcmeException("acme/autocert: expired certificate");
        if (!leaf.MatchesHostname(domain, allowCommonName: false)) throw new AcmeException($"acme/autocert: the certificate is not for {domain}");
        if (!key.Matches(leaf)) throw new AcmeException("acme/autocert: private key does not match public key");
        all.RemoveAt(0);
        var pem = new StringBuilder(key.ToPem());
        foreach (var der in chain) pem.Append(PemEncoding.Write("CERTIFICATE", der)).Append('\n');
        return new(key.Attach(leaf), all, pem.ToString());
    }

    /// <summary>autocert's cacheGet: a stored certificate, or null when it can't be used any more or is damaged.</summary>
    public static HostCertificate? FromPem(string domain, bool rsa, string pem, DateTimeOffset now)
    {
        using var key = AcmeKey.FromPem(pem);
        if (key is null || key.IsRsa != rsa || !PemEncoding.TryFind(pem, out var first)) return null;
        try { return Create(domain, key, AcmeClient.ReadChain(Encoding.Latin1.GetBytes(pem[first.Location.End..])), now); }
        catch (AcmeException) { return null; }
    }

    /// <summary>
    /// TLSALPN01ChallengeCert: the certificate that answers the authority's check over TLS (RFC 8737). It is signed by
    /// itself, and holds the hash of what the authority wants to see.
    /// </summary>
    public static SslServerAuthenticationOptions ForCheck(string domain, string answer, DateTimeOffset now)
    {
        const string acmeIdentifier = "1.3.6.1.5.5.7.1.31";
        using var key = AcmeKey.Generate();
        var request = key.Request(domain);
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, critical: true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], critical: false));
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, critical: true));
        // an octet string of 32 bytes
        byte[] hash = [0x04, 0x20, .. OAuth2.Signatures.Hash("SHA256", Encoding.ASCII.GetBytes(answer))];
        request.CertificateExtensions.Add(new X509Extension(acmeIdentifier, hash, critical: true));
        var certificate = key.Attach(request.CreateSelfSigned(now.AddHours(-1), now.AddDays(1)));
        return Options(SslStreamCertificateContext.Create(certificate, null, offline: true), [new SslApplicationProtocol(TlsHello.CheckProtocol.ToArray())]);
    }

    private static SslServerAuthenticationOptions Options(SslStreamCertificateContext context, List<SslApplicationProtocol> protocols) => new()
    {
        ServerCertificateContext = context,
        ApplicationProtocols = protocols,
        // TLS 1.2 at least, as PocketBase; macOS' own TLS has no 1.3 for servers
        EnabledSslProtocols = OperatingSystem.IsMacOS() ? SslProtocols.Tls12 : SslProtocols.Tls12 | SslProtocols.Tls13,
    };

    public void Dispose() => _pair.Dispose();
}
