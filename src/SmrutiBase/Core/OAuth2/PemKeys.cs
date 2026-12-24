using System.Globalization;
using System.Numerics;
using System.Text;

namespace SmrutiBase.OAuth2;

/// <summary>A private key that couldn't be read; the message is the Go error PocketBase shows.</summary>
internal sealed class PemKeyException(string message) : Exception(message);

/// <summary>
/// golang-jwt's ParseECPrivateKeyFromPEM, which PocketBase uses for Apple's client secret: Go's pem.Decode, then
/// x509.ParseECPrivateKey (SEC 1), then x509.ParsePKCS8PrivateKey, with Go's error texts. The DER reading follows
/// Go's encoding/asn1 for these structures; its messages are copied for the usual failures (not DER, a wrong
/// outer tag, a truncated key) and the x509 ones exactly.
/// </summary>
internal static class PemKeys
{
    internal sealed record EcKey(string Curve, BigInteger D);

    /// <summary>The named curves Go knows: OID, name, order, key length in bytes.</summary>
    private static readonly (string Oid, string Name, BigInteger N, int Size)[] Curves =
    [
        ("1.3.132.0.33", "P-224", Hex("ffffffffffffffffffffffffffff16a2e0b8f03e13dd29455c5c2a3d"), 28),
        ("1.2.840.10045.3.1.7", "P-256", Hex("ffffffff00000000ffffffffffffffffbce6faada7179e84f3b9cac2fc632551"), 32),
        ("1.3.132.0.34", "P-384", Hex("ffffffffffffffffffffffffffffffffffffffffffffffffc7634d81f4372ddf581a0db248b0a77aecec196accc52973"), 48),
        ("1.3.132.0.35", "P-521", Hex("01fffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffa51868783bf2f966b7fcc0148f709a5d03bb5c9b8899c47aebb6fb71e91386409"), 66),
    ];

    public static BigInteger CurveOrder(string name) => Curves.First(c => c.Name == name).N;

    private static BigInteger Hex(string h) => BigInteger.Parse("0" + h, NumberStyles.HexNumber, CultureInfo.InvariantCulture);

    /// <summary>jwt.ParseECPrivateKeyFromPEM: the first PEM block, as SEC 1 or PKCS #8; any other key type is refused.</summary>
    public static EcKey ParseEcPrivateKeyFromPem(byte[] pem)
    {
        var der = Decode(pem) ?? throw new PemKeyException("invalid key: Key must be a PEM encoded PKCS1 or PKCS8 key");
        if (ParseSec1(der, null, out var key) is null) return key!;
        var (ec, error) = ParsePkcs8(der);
        if (error is not null) throw new PemKeyException(error);
        return ec ?? throw new PemKeyException("key is not a valid ECDSA private key");
    }

    // ---- encoding/pem ----

    /// <summary>pem.Decode: the bytes of the first well-formed block (headers ignored), or null.</summary>
    public static byte[]? Decode(byte[] data)
    {
        ReadOnlySpan<byte> pemStart = "\n-----BEGIN "u8, pemEnd = "\n-----END "u8, endOfLine = "-----"u8;
        ReadOnlySpan<byte> rest = data;
        while (true)
        {
            if (rest.StartsWith(pemStart[1..])) rest = rest[(pemStart.Length - 1)..];
            else if (rest.IndexOf(pemStart) is var at and >= 0) rest = rest[(at + pemStart.Length)..];
            else return null;

            var typeLine = GetLine(ref rest);
            if (!typeLine.EndsWith(endOfLine)) continue;
            typeLine = typeLine[..^endOfLine.Length];

            var headers = 0;
            var lost = false;
            while (true)
            {
                if (rest.Length == 0) { lost = true; break; }
                var next = rest;
                var line = GetLine(ref next);
                if (line.IndexOf((byte)':') < 0) break;
                headers++;
                rest = next;
            }
            if (lost) return null;

            int endIndex, endTrailerIndex;
            if (headers == 0 && rest.StartsWith(pemEnd[1..]))
            {
                endIndex = 0;
                endTrailerIndex = pemEnd.Length - 1;
            }
            else
            {
                endIndex = rest.IndexOf(pemEnd);
                endTrailerIndex = endIndex + pemEnd.Length;
            }
            if (endIndex < 0) continue;

            var endTrailer = rest[endTrailerIndex..];
            var endTrailerLen = typeLine.Length + endOfLine.Length;
            if (endTrailer.Length < endTrailerLen) continue;
            var restOfEndLine = endTrailer[endTrailerLen..];
            endTrailer = endTrailer[..endTrailerLen];
            if (!endTrailer.StartsWith(typeLine) || !endTrailer.EndsWith(endOfLine)) continue;
            if (GetLine(ref restOfEndLine).Length != 0) continue;

            // base64.StdEncoding.Decode: padded, ignores \r and \n; spaces and tabs were removed first
            var b64 = new StringBuilder();
            foreach (var b in rest[..endIndex])
                if (b is not ((byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')) b64.Append((char)b);
            if (b64.Length % 4 != 0 || !IsBase64(b64)) continue;
            try { return Convert.FromBase64String(b64.ToString()); }
            catch (FormatException) { continue; }
        }
    }

    private static bool IsBase64(StringBuilder s)
    {
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '+' or '/') continue;
            // '=' only as the last one or two characters
            if (c == '=' && (i == s.Length - 1 || (i == s.Length - 2 && s[^1] == '='))) continue;
            return false;
        }
        return true;
    }

    /// <summary>pem's getLine: up to \n (a \r before it dropped), trailing spaces and tabs trimmed; advances past the \n.</summary>
    private static ReadOnlySpan<byte> GetLine(ref ReadOnlySpan<byte> data)
    {
        var i = data.IndexOf((byte)'\n');
        int j;
        if (i < 0) { i = data.Length; j = i; }
        else
        {
            j = i + 1;
            if (i > 0 && data[i - 1] == '\r') i--;
        }
        var line = data[..i].TrimEnd(" \t"u8);
        data = data[j..];
        return line;
    }

    // ---- encoding/asn1 (DER) ----

    private readonly record struct Tlv(int Class, int Tag, bool Compound, int Length, int Start);

    private sealed class AsnException(string message) : Exception(message);

    private static AsnException Syntax(string msg) => new("asn1: syntax error: " + msg);
    private static AsnException Structure(string msg) => new("asn1: structure error: " + msg);

    /// <summary>parseTagAndLength, then the checks parseField makes for a field of the given universal tag.</summary>
    private static Tlv Field(ReadOnlySpan<byte> bytes, ref int offset, int tag, bool compound, string typeName, bool optional = false)
    {
        if (offset == bytes.Length)
        {
            if (optional) return default;
            throw Syntax("sequence truncated");
        }
        var start = offset;
        var t = TagAndLength(bytes, ref offset);
        if (t.Class != 0 || t.Tag != tag || t.Compound != compound)
        {
            if (optional) { offset = start; return default; }
            throw Structure($"tags don't match ({tag} vs {{class:{t.Class} tag:{t.Tag} length:{t.Length} isCompound:{(t.Compound ? "true" : "false")}}}) " +
                $"{{optional:false explicit:false application:false private:false defaultValue:<nil> tag:<nil> stringType:0 timeType:0 set:false omitEmpty:false}} {typeName} @{offset}");
        }
        if (offset + t.Length > bytes.Length || t.Length < 0) throw Syntax("data truncated");
        var tlv = t with { Start = offset };
        offset += t.Length;
        return tlv;
    }

    private static Tlv TagAndLength(ReadOnlySpan<byte> bytes, ref int offset)
    {
        if (offset >= bytes.Length) throw Syntax("data truncated");
        var b = bytes[offset++];
        int cls = b >> 6, tag = b & 0x1f;
        var compound = (b & 0x20) == 0x20;
        if (tag == 0x1f)
        {
            // high-tag-number form (base-128), as parseBase128Int
            tag = 0;
            var shifted = 0;
            while (true)
            {
                if (offset >= bytes.Length) throw Syntax("truncated base 128 integer");
                if (shifted == 5) throw Structure("base 128 integer too large");
                var c = bytes[offset++];
                if (shifted == 0 && c == 0x80) throw Syntax("integer is not minimally encoded");
                tag = (tag << 7) | (c & 0x7f);
                shifted++;
                if ((c & 0x80) == 0) break;
            }
            if (tag < 0x1f) throw Syntax("non-minimal tag");
        }
        if (offset >= bytes.Length) throw Syntax("data truncated");
        b = bytes[offset++];
        int length;
        if ((b & 0x80) == 0) length = b & 0x7f;
        else
        {
            var numBytes = b & 0x7f;
            if (numBytes == 0) throw Syntax("indefinite length found (not DER)");
            length = 0;
            for (var i = 0; i < numBytes; i++)
            {
                if (offset >= bytes.Length) throw Syntax("data truncated");
                b = bytes[offset++];
                if (length >= 1 << 23) throw Structure("length too large");
                length = (length << 8) | b;
                if (length == 0) throw Structure("superfluous leading zeros in length");
            }
            if (length < 0x80) throw Structure("non-minimal length");
        }
        return new Tlv(cls, tag, compound, length, 0);
    }

    /// <summary>parseInt64 into a Go int.</summary>
    private static long Int(ReadOnlySpan<byte> v)
    {
        if (v.Length == 0) throw Structure("empty integer");
        if (v.Length > 1 && ((v[0] == 0 && (v[1] & 0x80) == 0) || (v[0] == 0xff && (v[1] & 0x80) == 0x80))) throw Structure("integer not minimally-encoded");
        if (v.Length > 8) throw Structure("integer too large");
        long r = 0;
        foreach (var b in v) r = (r << 8) | b;
        // sign-extend
        return r << (64 - v.Length * 8) >> (64 - v.Length * 8);
    }

    private static string Oid(ReadOnlySpan<byte> v)
    {
        if (v.Length == 0) throw Syntax("zero length OBJECT IDENTIFIER");
        var parts = new List<BigInteger>();
        var offset = 0;
        while (offset < v.Length)
        {
            BigInteger n = 0;
            var first = true;
            while (true)
            {
                if (offset >= v.Length) throw Syntax("truncated base 128 integer");
                var c = v[offset++];
                if (first && c == 0x80) throw Syntax("integer is not minimally encoded");
                first = false;
                n = (n << 7) | (c & 0x7f);
                if ((c & 0x80) == 0) break;
            }
            if (parts.Count == 0)
            {
                if (n < 80) { parts.Add(n / 40); parts.Add(n % 40); }
                else { parts.Add(2); parts.Add(n - 80); }
            }
            else parts.Add(n);
        }
        return string.Join('.', parts);
    }

    /// <summary>x509's parseECPrivateKey: null when it worked, else the error.</summary>
    private static string? ParseSec1(ReadOnlySpan<byte> der, string? namedCurveOid, out EcKey? key)
    {
        key = null;
        long version;
        ReadOnlySpan<byte> priv;
        string? curveOid = null;
        try
        {
            var offset = 0;
            var seq = Field(der, ref offset, 16, true, "ecPrivateKey");
            var inner = der.Slice(seq.Start, seq.Length);
            var o = 0;
            var v = Field(inner, ref o, 2, false, "int");
            version = Int(inner.Slice(v.Start, v.Length));
            var p = Field(inner, ref o, 4, false, "");
            priv = inner.Slice(p.Start, p.Length);
            // [0] EXPLICIT OBJECT IDENTIFIER OPTIONAL
            if (o < inner.Length && inner[o] == 0xa0)
            {
                var t = TagAndLength(inner, ref o);
                var explicitContent = inner.Slice(o, Math.Min(t.Length, inner.Length - o));
                var eo = 0;
                var oid = Field(explicitContent, ref eo, 6, false, "ObjectIdentifier");
                curveOid = Oid(explicitContent.Slice(oid.Start, oid.Length));
            }
        }
        catch (AsnException ex)
        {
            if (Pkcs8Structure(der)) return "x509: failed to parse private key (use ParsePKCS8PrivateKey instead for this key format)";
            if (Pkcs1Structure(der)) return "x509: failed to parse private key (use ParsePKCS1PrivateKey instead for this key format)";
            return "x509: failed to parse EC private key: " + ex.Message;
        }
        if (version != 1) return $"x509: unknown EC private key version {version}";
        var curve = Curves.FirstOrDefault(c => c.Oid == (namedCurveOid ?? curveOid));
        if (curve.Name is null) return "x509: unknown elliptic curve";
        var d = new BigInteger(priv, isUnsigned: true, isBigEndian: true);
        if (d >= curve.N) return "x509: invalid elliptic curve private key value";
        while (priv.Length > curve.Size)
        {
            if (priv[0] != 0) return "x509: invalid private key length";
            priv = priv[1..];
        }
        key = new EcKey(curve.Name, d);
        return null;
    }

    /// <summary>x509.ParsePKCS8PrivateKey: an EC key, or null for another key type, or the error.</summary>
    private static (EcKey? Key, string? Error) ParsePkcs8(ReadOnlySpan<byte> der)
    {
        string algorithm;
        ReadOnlySpan<byte> parameters, priv;
        try
        {
            var offset = 0;
            var seq = Field(der, ref offset, 16, true, "pkcs8");
            var inner = der.Slice(seq.Start, seq.Length);
            var o = 0;
            var v = Field(inner, ref o, 2, false, "int");
            Int(inner.Slice(v.Start, v.Length));
            var algo = Field(inner, ref o, 16, true, "AlgorithmIdentifier");
            var a = inner.Slice(algo.Start, algo.Length);
            var ao = 0;
            var oid = Field(a, ref ao, 6, false, "ObjectIdentifier");
            algorithm = Oid(a.Slice(oid.Start, oid.Length));
            parameters = a[ao..];
            var p = Field(inner, ref o, 4, false, "");
            priv = inner.Slice(p.Start, p.Length);
        }
        catch (AsnException ex)
        {
            if (Sec1Structure(der)) return (null, "x509: failed to parse private key (use ParseECPrivateKey instead for this key format)");
            if (Pkcs1Structure(der)) return (null, "x509: failed to parse private key (use ParsePKCS1PrivateKey instead for this key format)");
            return (null, ex.Message);
        }
        switch (algorithm)
        {
            case "1.2.840.10045.2.1": // id-ecPublicKey: the parameters name the curve
                string? curveOid = null;
                try
                {
                    var po = 0;
                    var t = Field(parameters, ref po, 6, false, "ObjectIdentifier");
                    curveOid = Oid(parameters.Slice(t.Start, t.Length));
                }
                catch (AsnException) { }
                if (ParseSec1(priv, curveOid, out var key) is { } error) return (null, "x509: failed to parse EC private key embedded in PKCS#8: " + error);
                return (key, null);
            case "1.2.840.113549.1.1.1": // RSA
            case "1.3.101.112": // Ed25519
            case "1.3.101.110": // X25519
                return (null, null);
            default:
                return (null, "x509: PKCS#8 wrapping contained private key with unknown algorithm: " + algorithm);
        }
    }

    private static bool Sec1Structure(ReadOnlySpan<byte> der)
    {
        try
        {
            var offset = 0;
            var seq = Field(der, ref offset, 16, true, "ecPrivateKey");
            var inner = der.Slice(seq.Start, seq.Length);
            var o = 0;
            var v = Field(inner, ref o, 2, false, "int");
            Int(inner.Slice(v.Start, v.Length));
            Field(inner, ref o, 4, false, "");
            return true;
        }
        catch (AsnException) { return false; }
    }

    private static bool Pkcs8Structure(ReadOnlySpan<byte> der)
    {
        try
        {
            var offset = 0;
            var seq = Field(der, ref offset, 16, true, "pkcs8");
            var inner = der.Slice(seq.Start, seq.Length);
            var o = 0;
            var v = Field(inner, ref o, 2, false, "int");
            Int(inner.Slice(v.Start, v.Length));
            var algo = Field(inner, ref o, 16, true, "AlgorithmIdentifier");
            var a = inner.Slice(algo.Start, algo.Length);
            var ao = 0;
            var oid = Field(a, ref ao, 6, false, "ObjectIdentifier");
            Oid(a.Slice(oid.Start, oid.Length));
            Field(inner, ref o, 4, false, "");
            return true;
        }
        catch (AsnException) { return false; }
    }

    /// <summary>pkcs1PrivateKey: version, then N, E, D, P, Q as INTEGERs (E fits an int).</summary>
    private static bool Pkcs1Structure(ReadOnlySpan<byte> der)
    {
        try
        {
            var offset = 0;
            var seq = Field(der, ref offset, 16, true, "pkcs1PrivateKey");
            var inner = der.Slice(seq.Start, seq.Length);
            var o = 0;
            for (var i = 0; i < 6; i++)
            {
                var t = Field(inner, ref o, 2, false, i is 0 or 2 ? "int" : "Int");
                if (i is 0 or 2) Int(inner.Slice(t.Start, t.Length));
            }
            return true;
        }
        catch (AsnException) { return false; }
    }
}
