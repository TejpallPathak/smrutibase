using System.Net.Security;
using System.Security.Cryptography;
using System.Text;
using SmrutiBase.Acme;

namespace SmrutiBase.Tests.Acme;

/// <summary>The parts of automatic HTTPS that read what somebody else wrote: the command line, a visitor, the authority.</summary>
public class HttpsTests
{
    [Theory]
    [InlineData("example.com", "example.com")]
    [InlineData("Example.COM", "example.com")]
    [InlineData("example.com.", "example.com")]
    [InlineData("a-b.x1.example.com", "a-b.x1.example.com")]
    [InlineData("bücher.example.com", "xn--bcher-kva.example.com")]
    [InlineData("xn--bcher-kva.example.com", "xn--bcher-kva.example.com")]
    public void ADomainIsWrittenAsInItsCertificate(string name, string expected) => Assert.Equal(expected, HttpsFront.Domain(name));

    [Theory]
    [InlineData("https://example.com", "write it without https://")]
    [InlineData("example.com:443", "give a port with --https")]
    [InlineData("*.example.com", "wildcard certificates aren't supported")]
    [InlineData("localhost", "it must be a public domain name")]
    [InlineData("127.0.0.1", "it must be a public domain name")]
    [InlineData("::1", "give a port with --https")]
    [InlineData("", "it must be a public domain name")]
    [InlineData("example..com", "it must be a public domain name")]
    [InlineData("-a.example.com", "it must be a public domain name")]
    [InlineData("a_b.example.com", "it must be a public domain name")]
    [InlineData("../../etc/passwd.x", "it must be a public domain name")]
    [InlineData("..\\..\\x.y", "it must be a public domain name")]
    [InlineData("a b.example.com", "it must be a public domain name")]
    public void ANameThatCannotHaveACertificateIsRefused(string name, string why) =>
        Assert.Contains(why, Assert.Throws<SmrutiApp.CommandException>(() => HttpsFront.Domain(name)).Message);

    [Theory]
    [InlineData(null, "https://acme-v02.api.letsencrypt.org/directory")]
    [InlineData("", "https://acme-v02.api.letsencrypt.org/directory")]
    [InlineData("https://ca.example.com/acme/directory", "https://ca.example.com/acme/directory")]
    [InlineData("http://127.0.0.1:14000/dir", "http://127.0.0.1:14000/dir")]
    [InlineData("http://localhost:14000/dir", "http://localhost:14000/dir")]
    [InlineData("http://ca.example.com/dir", null)]
    [InlineData("ca.example.com", null)]
    [InlineData("file:///etc/passwd", null)]
    public void TheAuthorityIsAskedOverHttps(string? variable, string? expected)
    {
        if (expected is null) Assert.Throws<SmrutiApp.CommandException>(() => HttpsFront.DirectoryUrl(variable));
        else Assert.Equal(expected, HttpsFront.DirectoryUrl(variable));
    }

    // ---- a visitor's first message -----------------------------------------------------------------------------------

    /// <summary>What .NET's own TLS client sends first.</summary>
    private static async Task<byte[]> HelloAsync(params string[] protocols)
    {
        var sent = new Sent();
        await using var ssl = new SslStream(sent);
        try
        {
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = "example.test",
                ApplicationProtocols = [.. protocols.Select(p => new SslApplicationProtocol(p))],
            });
        }
        catch (Exception e) when (e is IOException or System.Security.Authentication.AuthenticationException) { }
        return sent.First.ToArray();
    }

    /// <summary>A stream that keeps what is written and has nothing to read.</summary>
    private sealed class Sent : Stream
    {
        public readonly MemoryStream First = new();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => 0;
        public override long Position { get => 0; set { } }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => 0;
        public override long Seek(long offset, SeekOrigin origin) => 0;
        public override void SetLength(long value) { }
        public override void Write(byte[] buffer, int offset, int count) => First.Write(buffer, offset, count);
    }

    [Fact]
    public async Task TheAuthoritysCheckIsKnownByItsOnlyProtocol()
    {
        Assert.Equal(new TlsHello(true, true), TlsHello.Read(await HelloAsync("acme-tls/1")));
        Assert.Equal(new TlsHello(false, true), TlsHello.Read(await HelloAsync("h2", "http/1.1")));
        Assert.Equal(new TlsHello(false, true), TlsHello.Read(await HelloAsync("acme-tls/1", "h2")));
        Assert.Equal(new TlsHello(false, true), TlsHello.Read(await HelloAsync()));
    }

    [Fact]
    public async Task ABrokenMessageIsAnOrdinaryVisitor()
    {
        var hello = await HelloAsync("acme-tls/1");
        for (var length = 0; length < hello.Length; length++) Assert.Equal(TlsHello.Unknown, TlsHello.Read(hello.AsSpan(0, length)));
        var random = new Random(1);
        for (var i = 0; i < 20_000; i++)
        {
            var copy = hello.ToArray();
            for (var n = 0; n < 3; n++) copy[random.Next(copy.Length)] = (byte)random.Next(256);
            TlsHello.Read(copy); // reads whatever it is
        }
        Assert.Equal(TlsHello.Unknown, TlsHello.Read(Encoding.ASCII.GetBytes("GET / HTTP/1.1\r\nHost: example.test\r\n\r\n")));
    }

    /// <summary>autocert's TestSupportsECDSA, and one more.</summary>
    [Theory]
    [InlineData(new[] { 0xC02F }, null, null, false)]
    [InlineData(new[] { 0xC02F, 0xC02B }, null, null, true)]
    [InlineData(new[] { 0xC02F }, new[] { 0x0401, 0x0403 }, null, false)]
    [InlineData(new[] { 0xC02F, 0xC02B }, new[] { 0x0401 }, null, false)]
    [InlineData(new[] { 0xC02F, 0xC02B }, new[] { 0x0401, 0x0403 }, null, true)]
    [InlineData(new[] { 0xC02F, 0xC02B }, new[] { 0x0401, 0x0403 }, new[] { 25 }, false)]
    [InlineData(new[] { 0xC02F, 0xC02B }, new[] { 0x0401, 0x0403 }, new[] { 23, 25 }, true)]
    // TLS 1.3 alone: its ciphers work with every key, but Go's list doesn't have them, and it makes an RSA certificate
    [InlineData(new[] { 0x1301, 0x1302 }, new[] { 0x0804, 0x0403 }, new[] { 29, 23 }, true)]
    public void WhoGetsAnRsaCertificate(int[] suites, int[]? schemes, int[]? groups, bool ecdsa)
    {
        static byte[] Pair(int n) => [(byte)(n >> 8), (byte)n];
        static byte[] List(IEnumerable<int> items) { var b = items.SelectMany(Pair).ToArray(); return [.. Pair(b.Length), .. b]; }
        static byte[] Extension(int type, byte[] body) => [.. Pair(type), .. Pair(body.Length), .. body];
        byte[] extensions = [.. schemes is null ? [] : Extension(13, List(schemes)), .. groups is null ? [] : Extension(10, List(groups))];
        byte[] body = [3, 3, .. new byte[32], 0, .. List(suites), 1, 0, .. Pair(extensions.Length), .. extensions];
        byte[] message = [1, 0, .. Pair(body.Length), .. body];
        Assert.Equal(new TlsHello(false, ecdsa), TlsHello.Read([22, 3, 1, .. Pair(message.Length), .. message]));
    }

    // ---- the authority's answers -------------------------------------------------------------------------------------

    private static string Pem(string label, int size = 10) => PemEncoding.WriteString(label, new byte[size]) + "\n";

    [Fact]
    public void AChainHasACertificateAndFiveAtMost()
    {
        static List<byte[]> Read(string text) => AcmeClient.ReadChain(Encoding.ASCII.GetBytes(text));
        Assert.Equal([1, 2], Read(Pem("CERTIFICATE", 1) + "some text\n" + Pem("CERTIFICATE", 2)).Select(c => c.Length));
        Assert.Equal(5, Read(string.Concat(Enumerable.Repeat(Pem("CERTIFICATE"), 5))).Count);
        Assert.Equal("acme: certificate chain is too long", Assert.Throws<AcmeException>(() => Read(string.Concat(Enumerable.Repeat(Pem("CERTIFICATE"), 6)))).Message);
        Assert.Equal("acme: certificate chain is empty", Assert.Throws<AcmeException>(() => Read("")).Message);
        Assert.Equal("acme: invalid PEM cert type \"PRIVATE KEY\"", Assert.Throws<AcmeException>(() => Read(Pem("CERTIFICATE") + Pem("PRIVATE KEY"))).Message);
        Assert.Equal("acme: certificate chain is too big", Assert.Throws<AcmeException>(() => AcmeClient.ReadChain(new byte[6 << 20])).Message);
    }
}
