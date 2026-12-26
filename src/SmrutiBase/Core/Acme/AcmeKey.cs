using System.Buffers.Text;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace SmrutiBase.Acme;

/// <summary>
/// A private key of the automatic HTTPS: the account's, or a certificate's. It signs requests to the certificate
/// authority as Go's acme package does (jws.go), and is written as Go's autocert writes it, so a folder of PocketBase's
/// certificates works here and the other way round. This is one of the few places that use .NET's own keys, which need
/// OpenSSL on Linux: HTTPS needs it anyway, and <c>serve</c> looks for it first (D31).
/// </summary>
internal sealed class AcmeKey : IDisposable
{
    private readonly ECDsa? _ec;
    private readonly RSA? _rsa;

    private AcmeKey(ECDsa ec) => _ec = ec;
    private AcmeKey(RSA rsa) => _rsa = rsa;

    public bool IsRsa => _rsa is not null;

    /// <summary>A new key: P-256, or RSA with 2048 bits for the visitors whose programs know nothing newer.</summary>
    public static AcmeKey Generate(bool rsa = false) => rsa ? new(RSA.Create(2048)) : new(ECDsa.Create(ECCurve.NamedCurves.nistP256));

    /// <summary>
    /// The first key in a PEM text, or null when there is none that can be read. As Go's parsePrivateKey does, it goes by
    /// what is in the block and not by its name.
    /// </summary>
    public static AcmeKey? FromPem(string pem)
    {
        if (!PemEncoding.TryFind(pem, out var block) || !pem.AsSpan(block.Label).Contains("PRIVATE", StringComparison.Ordinal)) return null;
        var der = Convert.FromBase64String(pem[block.Base64Data]);
        try
        {
            return Ec((k) => k.ImportECPrivateKey(der, out _)) ?? Rsa(k => k.ImportRSAPrivateKey(der, out _))
                ?? Ec((k) => k.ImportPkcs8PrivateKey(der, out _)) ?? Rsa(k => k.ImportPkcs8PrivateKey(der, out _));
        }
        finally { CryptographicOperations.ZeroMemory(der); }

        static AcmeKey? Ec(Action<ECDsa> import)
        {
            var key = ECDsa.Create();
            try { import(key); return new(key); }
            catch (CryptographicException) { key.Dispose(); return null; }
        }
        static AcmeKey? Rsa(Action<RSA> import)
        {
            var key = RSA.Create();
            try { import(key); return new(key); }
            catch (CryptographicException) { key.Dispose(); return null; }
        }
    }

    /// <summary>The key as autocert stores it ("EC PRIVATE KEY" or "RSA PRIVATE KEY").</summary>
    public string ToPem() => (_ec is not null
        ? PemEncoding.WriteString("EC PRIVATE KEY", _ec.ExportECPrivateKey())
        : PemEncoding.WriteString("RSA PRIVATE KEY", _rsa!.ExportRSAPrivateKey())) + "\n";

    /// <summary>jwsHasher's algorithm name.</summary>
    public string Algorithm => _ec?.KeySize switch
    {
        null => "RS256",
        256 => "ES256",
        384 => "ES384",
        521 => "ES512",
        _ => throw new AcmeException("acme: unknown key type; only RSA and ECDSA are supported"),
    };

    /// <summary>jwkEncode: the public key as JSON, its members in the order the thumbprint needs.</summary>
    public string Jwk()
    {
        if (_ec is not null)
        {
            var p = _ec.ExportParameters(false);
            return $$"""{"crv":"P-{{_ec.KeySize}}","kty":"EC","x":"{{Url64(p.Q.X)}}","y":"{{Url64(p.Q.Y)}}"}""";
        }
        var r = _rsa!.ExportParameters(false);
        return $$"""{"e":"{{Url64(r.Exponent)}}","kty":"RSA","n":"{{Url64(r.Modulus)}}"}""";
    }

    /// <summary>JWKThumbprint (RFC 7638).</summary>
    public string Thumbprint() => Url64(OAuth2.Signatures.Hash("SHA256", Encoding.UTF8.GetBytes(Jwk())));

    /// <summary>
    /// jwsEncodeJSON: a request's body. <paramref name="payload"/> null stands for an empty one ("POST as GET"), and
    /// <paramref name="account"/> null puts the public key in place of the account's address.
    /// </summary>
    public byte[] SignRequest(string? payload, string? account, string nonce, string url)
    {
        var algorithm = Algorithm;
        var head = Url64(Json.WriteBytes(w =>
        {
            w.WriteStartObject();
            w.WriteString("alg", algorithm);
            if (account is null)
            {
                w.WritePropertyName("jwk");
                w.WriteRawValue(Jwk());
            }
            else w.WriteString("kid", account);
            if (nonce.Length > 0) w.WriteString("nonce", nonce);
            w.WriteString("url", url);
            w.WriteEndObject();
        }));
        var body = payload is null ? "" : Url64(Encoding.UTF8.GetBytes(payload));
        var signature = Sign(Encoding.ASCII.GetBytes(head + "." + body));
        return Json.WriteBytes(w =>
        {
            w.WriteStartObject();
            w.WriteString("protected", head);
            w.WriteString("payload", body);
            w.WriteString("signature", Url64(signature));
            w.WriteEndObject();
        });
    }

    private byte[] Sign(byte[] data)
    {
        if (_rsa is not null) return _rsa.SignData(data, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var hash = _ec!.KeySize switch { 384 => HashAlgorithmName.SHA384, 521 => HashAlgorithmName.SHA512, _ => HashAlgorithmName.SHA256 };
        return _ec.SignData(data, hash); // the two numbers one after the other, as a JWS wants them
    }

    /// <summary>
    /// A request for a certificate for <paramref name="domain"/> (autocert's certRequest). A name of more than 64
    /// characters stands only among the alternative names, where every program looks for it: the subject has no room.
    /// </summary>
    public CertificateRequest Request(string domain)
    {
        var name = new X500DistinguishedNameBuilder();
        if (domain.Length <= 64) name.AddCommonName(domain);
        var request = _ec is not null
            ? new CertificateRequest(name.Build(), _ec, HashAlgorithmName.SHA256)
            : new CertificateRequest(name.Build(), _rsa!, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName(domain);
        request.CertificateExtensions.Add(names.Build());
        return request;
    }

    /// <summary>Whether <paramref name="certificate"/> was made for this key.</summary>
    public bool Matches(X509Certificate2 certificate)
    {
        var mine = _ec is not null ? _ec.ExportSubjectPublicKeyInfo() : _rsa!.ExportSubjectPublicKeyInfo();
        return certificate.PublicKey.ExportSubjectPublicKeyInfo().AsSpan().SequenceEqual(mine);
    }

    /// <summary>
    /// <paramref name="certificate"/> with this key, ready for a TLS connection. Windows' TLS can't use a key that is only
    /// in the program's memory, so there the pair goes through a PKCS #12 text once, as Kestrel does it.
    /// </summary>
    public X509Certificate2 Attach(X509Certificate2 certificate)
    {
        var pair = certificate.HasPrivateKey ? certificate : TryAgain(OperatingSystem.IsMacOS() ? 5 : 1, 100,
            () => _ec is not null ? certificate.CopyWithPrivateKey(_ec) : certificate.CopyWithPrivateKey(_rsa!));
        if (!OperatingSystem.IsWindows()) return pair;
        var pfx = pair.Export(X509ContentType.Pkcs12);
        try { return X509CertificateLoader.LoadPkcs12(pfx, null); }
        finally
        {
            CryptographicOperations.ZeroMemory(pfx);
            pair.Dispose();
        }
    }

    /// <summary>
    /// macOS keeps a pair in a key store of its own, whose service refuses now and then while it is busy ("An internal
    /// error has occurred"). The certificate is there already, and the authority gives only a few for a domain: so it is
    /// tried again, after a pause that doubles, before the certificate is given up.
    /// </summary>
    internal static T TryAgain<T>(int tries, int pause, Func<T> make)
    {
        for (; ; tries--, pause *= 2)
        {
            try { return make(); }
            catch (CryptographicException) when (tries > 1) { Thread.Sleep(pause); }
        }
    }

    public void Dispose()
    {
        _ec?.Dispose();
        _rsa?.Dispose();
    }

    internal static string Url64(ReadOnlySpan<byte> data) => Base64Url.EncodeToString(data);
}
