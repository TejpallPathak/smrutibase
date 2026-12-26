using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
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

    // A server that refuses a request early may answer and reset the connection. Windows then forgets what nobody was
    // waiting for, so the client has to listen before it sends.
    [Fact]
    public async Task An_answer_counts_although_the_server_breaks_the_connection_after_it()
    {
        var ct = TestContext.Current.CancellationToken;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var server = new Thread(() =>
        {
            var buffer = new byte[4096];
            try
            {
                while (true)
                {
                    using var socket = listener.AcceptSocket();
                    socket.LingerState = new LingerOption(true, 0); // Dispose resets the connection
                    socket.Receive(buffer);
                    socket.Send("HTTP/1.1 413 Too Large\r\nConnection: close\r\nContent-Length: 2\r\n\r\nno"u8);
                }
            }
            catch (SocketException)
            {
                // the listener is closed: the test is over
            }
        }) { IsBackground = true };
        server.Start();
        for (var i = 0; i < 1000; i++)
        {
            var response = await GoHttpClient.DoAsync(GoHttpClient.NewRequest("GET", "http://" + listener.LocalEndpoint, []), ct);
            Assert.Equal(413, response.StatusCode);
            Assert.Equal("no", Encoding.UTF8.GetString(await response.Body.ReadAllAsync(ct)));
        }
        listener.Stop();
    }

    [Theory]
    [InlineData(new byte[] { 21, 3, 3, 0, 2, 2, 40 }, "tls: handshake failure")]
    [InlineData(new byte[] { 21, 3, 3, 0, 2, 1, 40 }, null)] // a warning
    [InlineData(new byte[] { 22, 3, 3, 0, 2, 2, 40 }, null)] // no alert
    [InlineData(new byte[] { 21, 3, 3, 0, 2, 2 }, null)] // cut short
    public void A_server_that_refuses_TLS_is_named_with_its_reason(byte[] start, string? error) => Assert.Equal(error, GoTls.AlertError(start));
}
