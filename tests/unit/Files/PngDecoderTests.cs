using System.IO.Compression;

namespace SmrutiBase.Tests.Files;

/// <summary>The zlib reader of the PNG port against .NET's writer (tests/probe/png-files-js-probe.mjs has the pictures and the mistakes).</summary>
public class PngDecoderTests
{
    static byte[] Picture(int width, int height, byte[] rows, CompressionLevel level)
    {
        var data = new MemoryStream();
        using (var z = new ZLibStream(data, level, leaveOpen: true)) z.Write(rows);
        var file = new MemoryStream();
        file.Write([0x89, (byte)'P', (byte)'N', (byte)'G', 13, 10, 26, 10]);
        Chunk("IHDR", [0, 0, (byte)(width >> 8), (byte)width, 0, 0, (byte)(height >> 8), (byte)height, 8, 2, 0, 0, 0]);
        foreach (var part in data.ToArray().Chunk(1000)) Chunk("IDAT", part);
        Chunk("IEND", []);
        return file.ToArray();

        void Chunk(string type, byte[] content)
        {
            byte[] body = [.. System.Text.Encoding.ASCII.GetBytes(type), .. content];
            Span<byte> number = stackalloc byte[4];
            System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(number, content.Length);
            file.Write(number);
            file.Write(body);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(number, Thumbs.Png.Checksum(body));
            file.Write(number);
        }
    }

    [Theory]
    [InlineData(CompressionLevel.SmallestSize)]
    [InlineData(CompressionLevel.Fastest)]
    [InlineData(CompressionLevel.NoCompression)]
    public void Every_pixel_comes_back(CompressionLevel level)
    {
        const int width = 700, height = 300;
        var random = new Random(3);
        var rows = new byte[height * (1 + 3 * width)];
        // parts that repeat and parts that don't, so that every kind of block and long distances come up
        for (var i = 0; i < rows.Length; i++) rows[i] = i % 5000 < 2500 ? (byte)random.Next(256) : (byte)(i / 7);
        for (var y = 0; y < height; y++) rows[y * (1 + 3 * width)] = 0;

        var (rgba, w, h) = PngDecoder.Decode(Picture(width, height, rows, level));

        Assert.Equal((width, height), (w, h));
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
                for (var c = 0; c < 4; c++)
                    if (rgba[4 * (y * width + x) + c] != (c == 3 ? 255 : rows[y * (1 + 3 * width) + 1 + 3 * x + c])) Assert.Fail($"pixel {x},{y}, colour {c}");
    }

    [Fact]
    public void A_file_that_is_cut_off_is_refused()
    {
        var file = Picture(3, 2, new byte[20], CompressionLevel.Optimal);
        Assert.Equal((3, 2), PngDecoder.ReadConfig(file));
        Assert.Equal("unexpected EOF", Assert.Throws<PngException>(() => PngDecoder.Decode(file[..^1])).Message);
        file[^1] ^= 1;
        Assert.Equal("png: invalid format: invalid checksum", Assert.Throws<PngException>(() => PngDecoder.Decode(file)).Message);
    }
}
