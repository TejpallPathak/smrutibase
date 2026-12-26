using System.Buffers.Binary;

namespace SmrutiBase.Acme;

/// <summary>
/// What a visitor's first TLS message says and .NET doesn't pass on: whether it is the certificate authority's own check
/// (autocert's wantsTokenCert), and whether the visitor can use a certificate with an ECDSA key (supportsECDSA).
/// </summary>
internal sealed record TlsHello(bool IsCheck, bool Ecdsa)
{
    /// <summary>For a message that can't be read: an ordinary visitor.</summary>
    public static readonly TlsHello Unknown = new(false, true);

    /// <summary>The name of the check over TLS ("tls-alpn-01", RFC 8737) in the protocol list.</summary>
    public static ReadOnlySpan<byte> CheckProtocol => "acme-tls/1"u8;

    /// <summary>Reads a ClientHello, still in its TLS record.</summary>
    public static TlsHello Read(ReadOnlySpan<byte> record)
    {
        var r = new Reader(record);
        if (r.Byte() != 22) return Unknown; // a handshake record: type, version, length
        r.Skip(4);
        if (r.Byte() != 1) return Unknown; // a ClientHello: type, length, version, random
        r.Skip(3 + 2 + 32);
        r.Take(r.Byte()); // session id
        var suites = r.Take(r.Short());
        r.Take(r.Byte()); // compression methods
        var extensions = new Reader(r.Take(r.Short()));
        if (r.Failed) return Unknown;

        ReadOnlySpan<byte> schemes = default, groups = default, protocols = default;
        bool hasSchemes = false, hasGroups = false;
        while (!extensions.Failed && extensions.Left > 0)
        {
            var type = extensions.Short();
            var body = new Reader(extensions.Take(extensions.Short()));
            switch (type)
            {
                case 10: groups = body.Take(body.Short()); hasGroups = true; break;
                case 13: schemes = body.Take(body.Short()); hasSchemes = true; break;
                case 16: protocols = body.Take(body.Short()); break;
            }
        }
        if (extensions.Failed) return Unknown;

        var check = protocols.Length == CheckProtocol.Length + 1 && protocols[0] == CheckProtocol.Length && protocols[1..].SequenceEqual(CheckProtocol);
        // ECDSA with SHA-1, P-256, P-384 or P-521; the curve P-256; and a cipher for it. Go's list has only the ciphers of
        // TLS 1.2 (0xC0.., 0xCCA9). Those of TLS 1.3 (0x13..) work with every key.
        var ecdsa = (!hasSchemes || Has(schemes, 0x0203, 0x0403, 0x0503, 0x0603))
            && (!hasGroups || Has(groups, 23))
            && Has(suites, 0xC007, 0xC009, 0xC00A, 0xC023, 0xC02B, 0xC02C, 0xCCA9, 0x1301, 0x1302, 0x1303);
        return new(check, ecdsa);
    }

    private static bool Has(ReadOnlySpan<byte> list, params ReadOnlySpan<ushort> any)
    {
        for (; list.Length >= 2; list = list[2..])
            if (any.Contains(BinaryPrimitives.ReadUInt16BigEndian(list))) return true;
        return false;
    }

    /// <summary>Reads on until something is missing, then gives zeros and remembers it.</summary>
    private ref struct Reader(ReadOnlySpan<byte> data)
    {
        private ReadOnlySpan<byte> _data = data;
        public bool Failed { get; private set; }
        public readonly int Left => _data.Length;

        public ReadOnlySpan<byte> Take(int count)
        {
            if (count > _data.Length)
            {
                Failed = true;
                _data = default;
                return default;
            }
            var taken = _data[..count];
            _data = _data[count..];
            return taken;
        }

        public void Skip(int count) => Take(count);
        public int Byte() => Take(1) is { Length: 1 } b ? b[0] : 0;
        public int Short() => Take(2) is { Length: 2 } b ? BinaryPrimitives.ReadUInt16BigEndian(b) : 0;
    }
}
