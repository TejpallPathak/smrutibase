using System.Buffers.Binary;
using System.IO.Compression;

namespace SmrutiBase.GoHttp;

/// <summary>
/// The gzip reader Go's transport puts on a body it asked to be compressed. What comes out before a mistake counts:
/// Go hands over the text of a body whose checksum is wrong, and only then the error, which io.ReadAll's caller drops.
/// </summary>
internal static class GoGzip
{
    public static byte[] Decode(byte[] raw)
    {
        var output = new MemoryStream();
        try
        {
            using var gz = new GZipStream(new MemoryStream(raw), CompressionMode.Decompress);
            gz.CopyTo(output);
            return output.ToArray();
        }
        catch (Exception e) when (e is InvalidDataException or IOException)
        {
            // .NET gives nothing of a member it doubts
            return DecodeMembers(raw);
        }
    }

    // compress/gzip's Reader, member by member, up to the first mistake
    static byte[] DecodeMembers(byte[] raw)
    {
        var output = new MemoryStream();
        var at = 0;
        while (ReadHeader(raw, ref at))
        {
            var start = (int)output.Length;
            var source = new ByteByByte(raw, at);
            try
            {
                using var deflate = new DeflateStream(source, CompressionMode.Decompress, leaveOpen: true);
                var buf = new byte[16384];
                int n;
                while ((n = deflate.Read(buf)) > 0) output.Write(buf, 0, n);
            }
            catch (Exception e) when (e is InvalidDataException or IOException)
            {
                break;
            }
            at = source.At;
            if (raw.Length - at < 8) break;
            var text = output.GetBuffer().AsSpan(start, (int)output.Length - start);
            if (BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(at)) != Crc32(text) || BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(at + 4)) != (uint)text.Length) break;
            at += 8;
        }
        return output.ToArray();
    }

    // Reader.readHeader; false when there is no further member, or none that Go would read
    static bool ReadHeader(byte[] raw, ref int at)
    {
        const int hdrCrc = 2, extra = 4, name = 8, comment = 16;
        var start = at;
        if (raw.Length - at < 10 || raw[at] != 0x1f || raw[at + 1] != 0x8b || raw[at + 2] != 8) return false;
        var flags = raw[at + 3];
        at += 10;
        if ((flags & extra) != 0)
        {
            if (raw.Length - at < 2) return false;
            at += 2 + BinaryPrimitives.ReadUInt16LittleEndian(raw.AsSpan(at));
            if (at > raw.Length) return false;
        }
        foreach (var flag in (ReadOnlySpan<int>)[name, comment])
        {
            if ((flags & flag) == 0) continue;
            var end = Array.IndexOf(raw, (byte)0, at);
            if (end < 0 || end - at >= 512) return false;
            at = end + 1;
        }
        if ((flags & hdrCrc) != 0)
        {
            if (raw.Length - at < 2 || BinaryPrimitives.ReadUInt16LittleEndian(raw.AsSpan(at)) != (ushort)Crc32(raw.AsSpan(start, at - start))) return false;
            at += 2;
        }
        return true;
    }

    static readonly uint[] s_table = Table();

    static uint[] Table()
    {
        var t = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            var c = i;
            for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
            t[i] = c;
        }
        return t;
    }

    static uint Crc32(ReadOnlySpan<byte> data)
    {
        var c = 0xFFFFFFFF;
        foreach (var b in data) c = s_table[(byte)(c ^ b)] ^ (c >> 8);
        return ~c;
    }

    // One byte for each read, so that the position after a member is where its deflate data ends.
    sealed class ByteByByte(byte[] data, int at) : Stream
    {
        public int At { get; private set; } = at;

        public override int Read(Span<byte> buffer)
        {
            if (buffer.Length == 0 || At >= data.Length) return 0;
            buffer[0] = data[At++];
            return 1;
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
