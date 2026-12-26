using System.IO.Compression;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using SmrutiBase.GoHttp;

namespace SmrutiBase.Tests.Http;

/// <summary>What $http.send does with odd answers, where tests/probe/http-answers-js-probe.mjs sees only the result.</summary>
public class GoHttpTests
{
    private static byte[] Gzip(string text)
    {
        var output = new MemoryStream();
        using (var gz = new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true)) gz.Write(Encoding.UTF8.GetBytes(text));
        return output.ToArray();
    }

    private static string Decoded(byte[] raw) => Encoding.UTF8.GetString(GoGzip.Decode(raw));

    [Fact]
    public void Gzip_members_after_each_other_are_one_text() => Assert.Equal("first second", Decoded([.. Gzip("first "), .. Gzip("second")]));

    [Fact]
    public void Text_with_a_wrong_checksum_is_kept()
    {
        var raw = Gzip("the whole text");
        raw[^8] ^= 0xff;
        Assert.Equal("the whole text", Decoded(raw));
    }

    [Fact]
    public void Text_before_a_broken_member_is_kept()
    {
        var second = Gzip("second");
        second[^1] ^= 0xff; // its length
        Assert.Equal("first second", Decoded([.. Gzip("first "), .. second, .. Gzip("third")]));
        Assert.Equal("first ", Decoded([.. Gzip("first "), .. "no gzip at all"u8]));
    }

    [Theory]
    [InlineData("")]
    [InlineData("plain text, not compressed")]
    public void What_is_no_gzip_gives_nothing(string text) => Assert.Equal("", Decoded(Encoding.UTF8.GetBytes(text)));

    [Theory]
    [InlineData("0.0.0.0", "127.0.0.1")]
    [InlineData("::", "127.0.0.1")]
    [InlineData("192.0.2.1", "192.0.2.1")]
    [InlineData("::1", "::1")]
    public void Every_address_of_this_machine_can_be_dialled_on_Windows(string address, string onWindows)
    {
        var target = GoTcpAddr.DialTarget(new IPEndPoint(IPAddress.Parse(address), 8090));
        Assert.Equal(OperatingSystem.IsWindows() ? onWindows : address, target.Address.ToString());
        Assert.Equal(8090, target.Port);
    }

    // A server that refuses a request early may answer and break the connection. Windows then forgets what nobody was
    // waiting for, so the client listens before it sends, as Go does. (With a real connection this would be chance: the
    // server's system may throw its own answer away.)
    [Fact]
    public async Task The_client_listens_before_it_sends()
    {
        var ct = TestContext.Current.CancellationToken;
        var stream = new Watched("HTTP/1.1 413 Too Large\r\nConnection: close\r\nContent-Length: 2\r\n\r\nno"u8.ToArray());
        Assert.True(NetIp.TryParse("127.0.0.1", out var ip));
        var here = new GoTcpAddr(ip, 1);
        var connection = new GoConn(new Socket(SocketType.Stream, ProtocolType.Tcp), stream, here, here);
        var response = await connection.RoundTripAsync(GoHttpClient.NewRequest("POST", "http://example.test/", "body"u8.ToArray()), ct);
        Assert.True(stream.ListenedFirst);
        Assert.Equal(413, response.StatusCode);
        Assert.Equal("no", Encoding.UTF8.GetString(await response.Body.ReadAllAsync(ct)));
    }

    // A connection whose answer comes with the first write, and which remembers whether somebody was reading then
    private sealed class Watched(byte[] answer) : Stream
    {
        private readonly TaskCompletionSource _asked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool _reading, _answered;

        public bool ListenedFirst { get; private set; }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            _reading = true;
            await _asked.Task.WaitAsync(cancellationToken);
            if (_answered) return 0;
            _answered = true;
            answer.CopyTo(buffer);
            return answer.Length;
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ListenedFirst = _reading;
            _asked.TrySetResult();
            return ValueTask.CompletedTask;
        }

        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    // PocketBase's own words on each system, for a certificate nobody vouches for that is also for another name
    [Theory]
    [InlineData("example.test", "x509: certificate is valid for example.test, not other.test")]
    [InlineData(null, "x509: certificate is not valid for any names, but wanted to match other.test")]
    public void A_wrong_certificate_is_judged_in_the_order_of_the_system(string? name, string wrongName)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=test", key, HashAlgorithmName.SHA256);
        var names = new SubjectAlternativeNameBuilder();
        if (name is null) names.AddIpAddress(IPAddress.Loopback);
        else names.AddDnsName(name);
        request.CertificateExtensions.Add(names.Build());
        using var certificate = request.CreateSelfSigned(DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddDays(1));
        const SslPolicyErrors both = SslPolicyErrors.RemoteCertificateChainErrors | SslPolicyErrors.RemoteCertificateNameMismatch;
        const string untrusted = "x509: certificate signed by unknown authority";
        Assert.Equal(OperatingSystem.IsLinux() ? wrongName : untrusted, GoTls.CertificateError(certificate, null, both, "other.test"));
        Assert.Equal(wrongName, GoTls.CertificateError(certificate, null, SslPolicyErrors.RemoteCertificateNameMismatch, "other.test"));
        Assert.Equal(untrusted, GoTls.CertificateError(certificate, null, SslPolicyErrors.RemoteCertificateChainErrors, "example.test"));
    }

    [Theory]
    [InlineData(new byte[] { 21, 3, 3, 0, 2, 2, 40 }, "tls: handshake failure")]
    [InlineData(new byte[] { 21, 3, 3, 0, 2, 1, 40 }, null)] // a warning
    [InlineData(new byte[] { 22, 3, 3, 0, 2, 2, 40 }, null)] // no alert
    [InlineData(new byte[] { 21, 3, 3, 0, 2, 2 }, null)] // cut short
    public void A_server_that_refuses_TLS_is_named_with_its_reason(byte[] start, string? error) => Assert.Equal(error, GoTls.AlertError(start));
}
