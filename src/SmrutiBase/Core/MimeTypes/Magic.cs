// Ported from github.com/gabriel-vasile/mimetype v1.4.16 (MIT License, Copyright (c) 2018 Gabriel Vasile),
// package internal/magic: one detector per file type. Each takes the first bytes of the file (at most the read limit).
using System.Buffers.Binary;
using System.Globalization;

namespace SmrutiBase.MimeTypes;

internal delegate bool Detector(ReadOnlySpan<byte> raw, uint limit);

internal static class Magic
{
    // ---- shared helpers (magic.go) ----

    private static bool Offset(ReadOnlySpan<byte> raw, ReadOnlySpan<byte> sig, int offset) =>
        raw.Length > offset && raw[offset..].StartsWith(sig);

    private static bool CiCheck(ReadOnlySpan<byte> sig, ReadOnlySpan<byte> raw)
    {
        if (raw.Length < sig.Length + 1) return false;
        for (var i = 0; i < sig.Length; i++)
        {
            var b = sig[i];
            var db = raw[i];
            if (b is >= (byte)'A' and <= (byte)'Z') db &= 0xDF;
            if (b != db) return false;
        }
        return true;
    }

    private static bool CiPrefix(ReadOnlySpan<byte> raw, params ReadOnlySpan<byte[]> sigs)
    {
        foreach (var s in sigs) if (CiCheck(s, raw)) return true;
        return false;
    }

    private readonly record struct XmlSig(byte[] LocalName, byte[] Xmlns);

    private static XmlSig X(string localName, string xmlns) => new(B(localName), B(xmlns));

    private static byte[] B(string s) => System.Text.Encoding.Latin1.GetBytes(s);

    private static bool Xml(ReadOnlySpan<byte> b, params ReadOnlySpan<XmlSig> sigs)
    {
        Scan.TrimLWS(ref b);
        if (b.Length == 0) return false;
        foreach (var s in sigs) if (XmlCheck(s, b)) return true;
        return false;
    }

    private static bool XmlCheck(XmlSig sig, ReadOnlySpan<byte> raw)
    {
        raw = raw[..Math.Min(raw.Length, 512)];
        if (sig.LocalName.Length == 0) return raw.IndexOf(sig.Xmlns) > 0;
        if (sig.Xmlns.Length == 0) return raw.IndexOf(sig.LocalName) > 0;
        var localNameIndex = raw.IndexOf(sig.LocalName);
        return localNameIndex != -1 && localNameIndex < raw.IndexOf(sig.Xmlns);
    }

    private static bool Markup(ReadOnlySpan<byte> b, params ReadOnlySpan<byte[]> sigs)
    {
        if (b.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF])) Scan.Advance(ref b, 3);
        Scan.TrimLWS(ref b);
        if (b.Length == 0) return false;
        foreach (var s in sigs) if (MarkupCheck(s, b)) return true;
        return false;
    }

    private static bool MarkupCheck(ReadOnlySpan<byte> sig, ReadOnlySpan<byte> raw)
    {
        if (!CiCheck(sig, raw)) return false;
        var db = raw[sig.Length];
        return Scan.ByteIsWS(db) || db == '>';
    }

    private static bool Ftyp(ReadOnlySpan<byte> raw, params ReadOnlySpan<string> sigs)
    {
        if (raw.Length < 12) return false;
        foreach (var s in sigs)
            if (raw[8] == s[0] && raw[9] == s[1] && raw[10] == s[2] && raw[11] == s[3]) return true;
        return false;
    }

    private readonly record struct ShebangSig(byte[] Sig, int Flags);

    private const int SNone = 0, Scws = Scan.CompactWS, Sfw = Scan.FullWord, ScwsFw = Scan.CompactWS | Scan.FullWord;

    private static ShebangSig Sh(string sig, int flags) => new(B(sig), flags);

    private static bool Shebang(ReadOnlySpan<byte> b, params ReadOnlySpan<ShebangSig> sigs)
    {
        var line = Scan.Line(ref b);
        if (line.Length < 2 || line[0] != '#' || line[1] != '!') return false;
        line = line[2..];
        Scan.TrimLWS(ref line);
        foreach (var s in sigs) if (Scan.Match(line, s.Sig, s.Flags) != -1) return true;
        return false;
    }

    private static bool Iff(ReadOnlySpan<byte> raw, ReadOnlySpan<byte> container, ReadOnlySpan<byte> format) =>
        raw.Length > 12 && raw[..4].SequenceEqual(container) && raw[8..12].SequenceEqual(format);

    private static uint U32le(ReadOnlySpan<byte> b) => BinaryPrimitives.ReadUInt32LittleEndian(b);
    private static uint U32be(ReadOnlySpan<byte> b) => BinaryPrimitives.ReadUInt32BigEndian(b);
    private static ushort U16le(ReadOnlySpan<byte> b) => BinaryPrimitives.ReadUInt16LittleEndian(b);
    private static ushort U16be(ReadOnlySpan<byte> b) => BinaryPrimitives.ReadUInt16BigEndian(b);

    // ---- text.go ----

    private static readonly byte[][] HtmlSigs = [.. new[]
    {
        "<!DOCTYPE HTML", "<HTML", "<HEAD", "<SCRIPT", "<IFRAME", "<H1", "<DIV", "<FONT", "<TABLE", "<A", "<STYLE",
        "<TITLE", "<B", "<BODY", "<BR", "<P", "<!--",
    }.Select(B)];

    public static bool Html(ReadOnlySpan<byte> raw, uint _) => Markup(raw, HtmlSigs);
    public static bool XmlType(ReadOnlySpan<byte> raw, uint _) => Markup(raw, B("<?XML"));
    public static bool Owl2(ReadOnlySpan<byte> raw, uint _) => Xml(raw, X("<Ontology", "xmlns=\"http://www.w3.org/2002/07/owl#\""));
    public static bool Rss(ReadOnlySpan<byte> raw, uint _) => Xml(raw, X("<rss", ""));
    public static bool Atom(ReadOnlySpan<byte> raw, uint _) => Xml(raw, X("<feed", "xmlns=\"http://www.w3.org/2005/Atom\""));

    public static bool Kml(ReadOnlySpan<byte> raw, uint _) => Xml(raw,
        X("<kml", "xmlns=\"http://www.opengis.net/kml/2.2\""),
        X("<kml", "xmlns=\"http://earth.google.com/kml/2.0\""),
        X("<kml", "xmlns=\"http://earth.google.com/kml/2.1\""),
        X("<kml", "xmlns=\"http://earth.google.com/kml/2.2\""));

    public static bool Xliff(ReadOnlySpan<byte> raw, uint _) => Xml(raw, X("<xliff", "xmlns=\"urn:oasis:names:tc:xliff:document:1.2\""));
    public static bool Collada(ReadOnlySpan<byte> raw, uint _) => Xml(raw, X("<COLLADA", "xmlns=\"http://www.collada.org/2005/11/COLLADASchema\""));

    public static bool Gml(ReadOnlySpan<byte> raw, uint _) => Xml(raw,
        X("", "xmlns:gml=\"http://www.opengis.net/gml\""),
        X("", "xmlns:gml=\"http://www.opengis.net/gml/3.2\""),
        X("", "xmlns:gml=\"http://www.opengis.net/gml/3.3/exr\""));

    public static bool Gpx(ReadOnlySpan<byte> raw, uint _) => Xml(raw, X("<gpx", "xmlns=\"http://www.topografix.com/GPX/1/1\""));
    public static bool Tcx(ReadOnlySpan<byte> raw, uint _) => Xml(raw, X("<TrainingCenterDatabase", "xmlns=\"http://www.garmin.com/xmlschemas/TrainingCenterDatabase/v2\""));
    public static bool X3d(ReadOnlySpan<byte> raw, uint _) => Xml(raw, X("<X3D", "xmlns:xsd=\"http://www.w3.org/2001/XMLSchema-instance\""));
    public static bool Amf(ReadOnlySpan<byte> raw, uint _) => Xml(raw, X("<amf", ""));
    public static bool Threemf(ReadOnlySpan<byte> raw, uint _) => Xml(raw, X("<model", "xmlns=\"http://schemas.microsoft.com/3dmanufacturing/core/2015/02\""));
    public static bool Xfdf(ReadOnlySpan<byte> raw, uint _) => Xml(raw, X("<xfdf", "xmlns=\"http://ns.adobe.com/xfdf/\""));
    public static bool CdxXml(ReadOnlySpan<byte> raw, uint _) => Xml(raw, X("<bom", "xmlns=\"http://cyclonedx.org/schema/bom/"));
    public static bool VCard(ReadOnlySpan<byte> raw, uint _) => CiPrefix(raw, B("BEGIN:VCARD\n"), B("BEGIN:VCARD\r\n"));
    public static bool ICalendar(ReadOnlySpan<byte> raw, uint _) => CiPrefix(raw, B("BEGIN:VCALENDAR\n"), B("BEGIN:VCALENDAR\r\n"));

    private static bool PhpPage(ReadOnlySpan<byte> raw) => CiPrefix(raw, B("<?PHP"), B("<?\n"), B("<?\r"), B("<? "));

    private static readonly ShebangSig[] PhpShebangs =
        [Sh("/usr/local/bin/php", SNone), Sh("/usr/bin/php", SNone), Sh("/usr/bin/env php", Scws), Sh("/usr/bin/env -S php", Scws)];

    public static bool Php(ReadOnlySpan<byte> raw, uint _) => PhpPage(raw) || Shebang(raw, PhpShebangs);

    private static readonly ShebangSig[] JsShebangs =
    [
        Sh("/bin/node", SNone), Sh("/usr/bin/node", SNone), Sh("/bin/nodejs", SNone), Sh("/usr/bin/nodejs", SNone),
        Sh("/usr/bin/env node", Scws), Sh("/usr/bin/env -S node", Scws), Sh("/usr/bin/env nodejs", Scws), Sh("/usr/bin/env -S nodejs", Scws),
    ];

    public static bool Js(ReadOnlySpan<byte> raw, uint _) => Shebang(raw, JsShebangs);

    private static readonly ShebangSig[] LuaShebangs =
        [Sh("/usr/bin/lua", Sfw), Sh("/usr/local/bin/lua", Sfw), Sh("/usr/bin/env lua", ScwsFw), Sh("/usr/bin/env -S lua", ScwsFw)];

    public static bool Lua(ReadOnlySpan<byte> raw, uint _) => Shebang(raw, LuaShebangs);

    private static readonly ShebangSig[] PerlShebangs =
        [Sh("/usr/bin/perl", Sfw), Sh("/usr/bin/env perl", ScwsFw), Sh("/usr/bin/env -S perl", ScwsFw)];

    public static bool Perl(ReadOnlySpan<byte> raw, uint _) => Shebang(raw, PerlShebangs);

    private static readonly ShebangSig[] PythonShebangs =
    [
        Sh("/usr/bin/python", SNone), Sh("/usr/local/bin/python", SNone), Sh("/usr/bin/env python", Scws), Sh("/usr/bin/env -S python", Scws),
        Sh("/usr/bin/python2", SNone), Sh("/usr/local/bin/python2", SNone), Sh("/usr/bin/env python2", Scws), Sh("/usr/bin/env -S python2", Scws),
        Sh("/usr/bin/python3", SNone), Sh("/usr/local/bin/python3", SNone), Sh("/usr/bin/env python3", Scws), Sh("/usr/bin/env -S python3", Scws),
    ];

    public static bool Python(ReadOnlySpan<byte> raw, uint _) => Shebang(raw, PythonShebangs);

    private static readonly ShebangSig[] RubyShebangs =
        [Sh("/usr/bin/ruby", SNone), Sh("/usr/local/bin/ruby", SNone), Sh("/usr/bin/env ruby", Scws), Sh("/usr/bin/env -S ruby", Scws)];

    public static bool Ruby(ReadOnlySpan<byte> raw, uint _) => Shebang(raw, RubyShebangs);

    private static readonly ShebangSig[] TclShebangs =
    [
        Sh("/usr/bin/tcl", SNone), Sh("/usr/local/bin/tcl", SNone), Sh("/usr/bin/env tcl", Scws), Sh("/usr/bin/env -S tcl", Scws),
        Sh("/usr/bin/tclsh", SNone), Sh("/usr/local/bin/tclsh", SNone), Sh("/usr/bin/env tclsh", Scws), Sh("/usr/bin/env -S tclsh", Scws),
        Sh("/usr/bin/wish", SNone), Sh("/usr/local/bin/wish", SNone), Sh("/usr/bin/env wish", Scws), Sh("/usr/bin/env -S wish", Scws),
    ];

    public static bool Tcl(ReadOnlySpan<byte> raw, uint _) => Shebang(raw, TclShebangs);

    public static bool Rtf(ReadOnlySpan<byte> raw, uint _) => raw.StartsWith("{\\rtf"u8);

    private static readonly ShebangSig[] ShellShebangs =
    [
        Sh("/bin/sh", Sfw), Sh("/bin/bash", Sfw), Sh("/usr/local/bin/bash", Sfw), Sh("/usr/bin/env bash", ScwsFw), Sh("/usr/bin/env -S bash", ScwsFw),
        Sh("/bin/csh", Sfw), Sh("/usr/local/bin/csh", Sfw), Sh("/usr/bin/env csh", ScwsFw), Sh("/usr/bin/env -S csh", ScwsFw),
        Sh("/bin/dash", Sfw), Sh("/usr/local/bin/dash", Sfw), Sh("/usr/bin/env dash", ScwsFw), Sh("/usr/bin/env -S dash", ScwsFw),
        Sh("/bin/ksh", Sfw), Sh("/usr/local/bin/ksh", Sfw), Sh("/usr/bin/env ksh", ScwsFw), Sh("/usr/bin/env -S ksh", ScwsFw),
        Sh("/bin/tcsh", Sfw), Sh("/usr/local/bin/tcsh", Sfw), Sh("/usr/bin/env tcsh", ScwsFw), Sh("/usr/bin/env -S tcsh", ScwsFw),
        Sh("/bin/zsh", Sfw), Sh("/usr/local/bin/zsh", Sfw), Sh("/usr/bin/env zsh", ScwsFw), Sh("/usr/bin/env -S zsh", ScwsFw),
    ];

    public static bool Shell(ReadOnlySpan<byte> raw, uint _) => Shebang(raw, ShellShebangs);

    public static bool Text(ReadOnlySpan<byte> raw, uint _)
    {
        if (Charset.FromBOM(raw).Length > 0) return true;
        var n = Math.Min(raw.Length, 4096);
        for (var i = 0; i < n; i++)
        {
            var b = raw[i];
            if (b <= 0x08 || b == 0x0B || b is >= 0x0E and <= 0x1A || b is >= 0x1C and <= 0x1F) return false;
        }
        return true;
    }

    public static bool XHtml(ReadOnlySpan<byte> raw, uint _)
    {
        raw = raw[..Math.Min(raw.Length, 1024)];
        if (Scan.Search(raw, "<!DOCTYPE HTML"u8, Scan.CompactWS | Scan.IgnoreCase).Index != -1) return true;
        return Scan.Search(raw, "<HTML XMLNS="u8, Scan.CompactWS | Scan.IgnoreCase).Index != -1;
    }

    public static bool Json(ReadOnlySpan<byte> raw, uint limit) => JsonHelper(raw, limit, JsonScan.QueryNone, JsonScan.TokObject | JsonScan.TokArray);
    public static bool GeoJson(ReadOnlySpan<byte> raw, uint limit) => JsonHelper(raw, limit, JsonScan.QueryGeo, JsonScan.TokObject);
    public static bool Har(ReadOnlySpan<byte> raw, uint limit) => JsonHelper(raw, limit, JsonScan.QueryHAR, JsonScan.TokObject);
    public static bool Gltf(ReadOnlySpan<byte> raw, uint limit) => JsonHelper(raw, limit, JsonScan.QueryGLTF, JsonScan.TokObject);
    public static bool CdxJson(ReadOnlySpan<byte> raw, uint limit) => JsonHelper(raw, limit, JsonScan.QueryCDX, JsonScan.TokObject);

    private static bool JsonHelper(ReadOnlySpan<byte> raw, uint limit, string q, int wantToks)
    {
        var firstNonWS = Scan.FirstNonWS(raw);
        var hasTargetTok = ((wantToks & JsonScan.TokArray) > 0 && firstNonWS == '[') || ((wantToks & JsonScan.TokObject) > 0 && firstNonWS == '{');
        if (!hasTargetTok) return false;
        var lraw = raw.Length;
        var (parsed, inspected, _, querySatisfied) = JsonScan.Parse(q, raw);
        if (!querySatisfied) return false;
        if (limit == 0 || lraw < (int)limit) return parsed == lraw;
        return inspected == lraw && lraw > 0;
    }

    public static bool NdJson(ReadOnlySpan<byte> raw, uint _)
    {
        int lCount = 0, objOrArr = 0;
        var s = raw;
        while (s.Length != 0)
        {
            var l = Scan.Line(ref s);
            var (parsed, inspected, firstToken, _) = JsonScan.Parse(JsonScan.QueryNone, l);
            if (s.Length == 0)
            {
                if (inspected != l.Length) return false;
            }
            else if (parsed != l.Length) return false;
            if (firstToken is JsonScan.TokArray or JsonScan.TokObject) objOrArr++;
            lCount++;
        }
        return lCount > 1 && objOrArr > 0;
    }

    public static bool Svg(ReadOnlySpan<byte> raw, uint _) => SvgWithoutXmlDeclaration(raw) || SvgWithXmlDeclaration(raw);

    private static bool SvgWithoutXmlDeclaration(ReadOnlySpan<byte> s)
    {
        while (Scan.ByteIsWS(Scan.Peek(s))) Scan.Advance(ref s, 1);
        while (MimeTypes.Markup.SkipAComment(ref s)) { }
        if (!s.StartsWith("<svg"u8)) return false;
        var hasMore = true;
        while (hasMore)
        {
            hasMore = MimeTypes.Markup.GetAnAttribute(ref s, out var aName, out var aVal);
            if (aName.SequenceEqual("xmlns"u8) && aVal.SequenceEqual("http://www.w3.org/2000/svg"u8)) return true;
            if (!hasMore) return false;
        }
        return false;
    }

    private static bool SvgWithXmlDeclaration(ReadOnlySpan<byte> s)
    {
        while (Scan.ByteIsWS(Scan.Peek(s))) Scan.Advance(ref s, 1);
        if (!s.StartsWith("<?xml"u8)) return false;
        var hasVersion = false;
        var hasMore = true;
        while (hasMore)
        {
            hasMore = MimeTypes.Markup.GetAnAttribute(ref s, out var aName, out _);
            if (aName.SequenceEqual("version"u8))
            {
                hasVersion = true;
                break;
            }
            if (!hasMore) break;
        }
        if (s.Length > 4096) s = s[..4096];
        return hasVersion && s.IndexOf("<svg"u8) >= 0;
    }

    public static bool Srt(ReadOnlySpan<byte> raw, uint _)
    {
        var s = raw;
        var line = Scan.Line(ref s);
        if (line.Length != 1 || line[0] != '1') return false;
        line = Scan.Line(ref s);
        if (line.Length != 29) return false;
        if (line.IndexOf((byte)'.') != -1) return false;
        ReadOnlySpan<byte> sep = " --> "u8;
        var i = line.IndexOf(sep);
        if (i == -1) return false;
        if (!SrtTime(line[..i], out var t0) || !SrtTime(line[(i + sep.Length)..], out var t1)) return false;
        if (t0 > t1) return false;
        line = Scan.Line(ref s);
        return line.Length != 0;
    }

    /// <summary>Go's time.Parse with the layout "15:04:05,000".</summary>
    private static bool SrtTime(ReadOnlySpan<byte> v, out long ms)
    {
        ms = 0;
        static bool Dig(ReadOnlySpan<byte> s, int i) => i < s.Length && s[i] is >= (byte)'0' and <= (byte)'9';
        if (!Dig(v, 0)) return false;
        int h, i;
        if (Dig(v, 1)) { h = (v[0] - '0') * 10 + v[1] - '0'; i = 2; }
        else { h = v[0] - '0'; i = 1; }
        if (h >= 24 || i >= v.Length || v[i] != ':') return false;
        i++;
        if (!Dig(v, i) || !Dig(v, i + 1)) return false;
        var m = (v[i] - '0') * 10 + v[i + 1] - '0';
        i += 2;
        if (m >= 60 || i >= v.Length || v[i] != ':') return false;
        i++;
        if (!Dig(v, i) || !Dig(v, i + 1)) return false;
        var sec = (v[i] - '0') * 10 + v[i + 1] - '0';
        i += 2;
        if (sec >= 60 || v.Length - i < 4 || v[i] is not ((byte)',' or (byte)'.')) return false;
        if (!Dig(v, i + 1) || !Dig(v, i + 2) || !Dig(v, i + 3)) return false;
        var frac = (v[i + 1] - '0') * 100 + (v[i + 2] - '0') * 10 + v[i + 3] - '0';
        if (i + 4 != v.Length) return false;
        ms = ((h * 60L + m) * 60 + sec) * 1000 + frac;
        return true;
    }

    private static readonly byte[][] VttPrefixes =
    [
        [0xEF, 0xBB, 0xBF, 0x57, 0x45, 0x42, 0x56, 0x54, 0x54, 0x0A],
        [0xEF, 0xBB, 0xBF, 0x57, 0x45, 0x42, 0x56, 0x54, 0x54, 0x0D],
        [0xEF, 0xBB, 0xBF, 0x57, 0x45, 0x42, 0x56, 0x54, 0x54, 0x20],
        [0xEF, 0xBB, 0xBF, 0x57, 0x45, 0x42, 0x56, 0x54, 0x54, 0x09],
        [0x57, 0x45, 0x42, 0x56, 0x54, 0x54, 0x0A],
        [0x57, 0x45, 0x42, 0x56, 0x54, 0x54, 0x0D],
        [0x57, 0x45, 0x42, 0x56, 0x54, 0x54, 0x20],
        [0x57, 0x45, 0x42, 0x56, 0x54, 0x54, 0x09],
    ];

    public static bool Vtt(ReadOnlySpan<byte> raw, uint _)
    {
        foreach (var p in VttPrefixes) if (raw.StartsWith(p)) return true;
        return raw.SequenceEqual((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF, 0x57, 0x45, 0x42, 0x56, 0x54, 0x54]) ||
               raw.SequenceEqual("WEBVTT"u8);
    }

    private static readonly (byte[] H, int Flags)[] Rfc822Hints =
    [
        (B("Message-ID: "), Scan.IgnoreCase), (B("From: "), 0), (B("To: "), 0), (B("CC: "), Scan.IgnoreCase), (B("Date: "), 0),
        (B("Subject: "), 0), (B("Received: "), 0), (B("Relay-Version: "), 0), (B("#! rnews"), 0), (B("N#! rnews"), 0),
        (B("Forward to"), 0), (B("Pipe to"), 0), (B("DELIVERED-TO: "), Scan.IgnoreCase), (B("RETURN-PATH: "), Scan.IgnoreCase),
        (B("Content-Type: "), 0), (B("Content-Transfer-Encoding: "), 0),
    ];

    public static bool Rfc822(ReadOnlySpan<byte> raw, uint _)
    {
        var b = raw;
        if (!LineHasRfc822Hint(Scan.Line(ref b))) return false;
        for (var i = 0; i < 20; i++)
            if (LineHasRfc822Hint(Scan.Line(ref b))) return true;
        return false;
    }

    private static bool LineHasRfc822Hint(ReadOnlySpan<byte> b)
    {
        foreach (var (h, flags) in Rfc822Hints) if (Scan.Match(b, h, flags) > -1) return true;
        return false;
    }

    public static bool Gedcom(ReadOnlySpan<byte> raw, uint _)
    {
        if (raw.Length == 0) return false;
        var b = raw[..Math.Min(raw.Length, 4096)];
        if (b.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF])) Scan.Advance(ref b, 3);
        else if (b.StartsWith((ReadOnlySpan<byte>)[0xFE, 0xFF]) || b.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xFE])) Scan.Advance(ref b, 2);
        Scan.TrimLWS(ref b);
        if (!Scan.Line(ref b).SequenceEqual("0 HEAD"u8)) return false;
        for (var i = 0; i < 10; i++)
            if (Scan.Line(ref b).SequenceEqual("1 GEDC"u8)) return true;
        return false;
    }

    // ---- text_csv.go ----

    public static bool Csv(ReadOnlySpan<byte> raw, uint limit) => Sv(raw, (byte)',', limit);
    public static bool Tsv(ReadOnlySpan<byte> raw, uint limit) => Sv(raw, (byte)'\t', limit);

    private static bool Sv(ReadOnlySpan<byte> input, byte comma, uint limit)
    {
        var r = new CsvParser(comma, (byte)'#', input);
        var headerFields = r.CountFields(null, out var hasMore);
        if (headerFields < 2 || !hasMore) return false;
        var csvLines = 1;
        while (true)
        {
            var fields = r.CountFields(null, out hasMore);
            if (!hasMore && fields == 0) break;
            if (fields == headerFields) csvLines++;
            else
            {
                var maybeTruncated = limit > 0 && (ulong)input.Length >= limit;
                if (maybeTruncated && fields < headerFields && r.S.Length == 0) break;
                return false;
            }
            if (csvLines >= 10) return true;
        }
        return csvLines >= 2;
    }

    // ---- image.go ----

    public static bool Png(ReadOnlySpan<byte> raw, uint _) => raw.StartsWith((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);

    public static bool Apng(ReadOnlySpan<byte> raw, uint _)
    {
        var b = raw;
        Scan.Advance(ref b, 8);
        for (var i = 0; i < 32 && b.Length > 0; i++)
        {
            Scan.Uint32be(ref b, out var sz);
            if (b.StartsWith("acTL"u8)) return true;
            if (b.StartsWith("IDAT"u8)) return false;
            if (!Scan.Advance(ref b, unchecked((int)(sz + 8u)))) return false;
        }
        return false;
    }

    public static bool Jpg(ReadOnlySpan<byte> raw, uint _) => raw.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF]);
    public static bool Jp2(ReadOnlySpan<byte> raw, uint _) => Jpeg2k(raw, [0x6a, 0x70, 0x32, 0x20]);
    public static bool Jpx(ReadOnlySpan<byte> raw, uint _) => Jpeg2k(raw, [0x6a, 0x70, 0x78, 0x20]);
    public static bool Jpm(ReadOnlySpan<byte> raw, uint _) => Jpeg2k(raw, [0x6a, 0x70, 0x6D, 0x20]);
    public static bool Gif(ReadOnlySpan<byte> raw, uint _) => raw.StartsWith("GIF87a"u8) || raw.StartsWith("GIF89a"u8);

    public static bool Bmp(ReadOnlySpan<byte> raw, uint _)
    {
        if (raw.Length < 18 || raw[0] != 'B' || raw[1] != 'M') return false;
        return U32le(raw[14..]) is 48 or 24 or 16 or 64 or 52 or 56 or 40 or 124 or 108;
    }

    public static bool Ps(ReadOnlySpan<byte> raw, uint _) => raw.StartsWith("%!PS-Adobe-"u8);
    public static bool Psd(ReadOnlySpan<byte> raw, uint _) => raw.StartsWith("8BPS"u8);
    public static bool Ico(ReadOnlySpan<byte> raw, uint _) => raw.StartsWith((ReadOnlySpan<byte>)[0x00, 0x00, 0x01, 0x00]) || raw.StartsWith((ReadOnlySpan<byte>)[0x00, 0x00, 0x02, 0x00]);
    public static bool Icns(ReadOnlySpan<byte> raw, uint _) => raw.StartsWith("icns"u8);
    public static bool Tiff(ReadOnlySpan<byte> raw, uint _) => raw.StartsWith((ReadOnlySpan<byte>)[0x49, 0x49, 0x2A, 0x00]) || raw.StartsWith((ReadOnlySpan<byte>)[0x4D, 0x4D, 0x00, 0x2A]);
    public static bool Bpg(ReadOnlySpan<byte> raw, uint _) => raw.StartsWith((ReadOnlySpan<byte>)[0x42, 0x50, 0x47, 0xFB]);
    public static bool Xcf(ReadOnlySpan<byte> raw, uint _) => raw.StartsWith("gimp xcf"u8);
    public static bool Pat(ReadOnlySpan<byte> raw, uint _) => Offset(raw, "GPAT"u8, 20);
    public static bool Gbr(ReadOnlySpan<byte> raw, uint _) => Offset(raw, "GIMP"u8, 20);
    public static bool Hdr(ReadOnlySpan<byte> raw, uint _) => raw.StartsWith("#?RADIANCE\n"u8);
    public static bool Xpm(ReadOnlySpan<byte> raw, uint _) => raw.StartsWith((ReadOnlySpan<byte>)[0x2F, 0x2A, 0x20, 0x58, 0x50, 0x4D, 0x20, 0x2A, 0x2F]);
    public static bool Jxs(ReadOnlySpan<byte> raw, uint _) => raw.StartsWith((ReadOnlySpan<byte>)[0x00, 0x00, 0x00, 0x0C, 0x4A, 0x58, 0x53, 0x20, 0x0D, 0x0A, 0x87, 0x0A]);
    public static bool Jxr(ReadOnlySpan<byte> raw, uint _) => raw.StartsWith((ReadOnlySpan<byte>)[0x49, 0x49, 0xBC, 0x01]);

    private static bool Jpeg2k(ReadOnlySpan<byte> raw, ReadOnlySpan<byte> sig)
    {
        if (raw.Length < 24) return false;
        if (!raw[4..8].SequenceEqual((ReadOnlySpan<byte>)[0x6A, 0x50, 0x20, 0x20]) && !raw[4..8].SequenceEqual((ReadOnlySpan<byte>)[0x6A, 0x50, 0x32, 0x20])) return false;
        return raw[20..24].SequenceEqual(sig);
    }

    public static bool Webp(ReadOnlySpan<byte> raw, uint _) => Iff(raw, "RIFF"u8, "WEBP"u8);

    private static readonly byte[][] DwgVersions =
    [
        [0x31, 0x2E, 0x34, 0x30], [0x31, 0x2E, 0x35, 0x30], [0x32, 0x2E, 0x31, 0x30], [0x31, 0x30, 0x30, 0x32], [0x31, 0x30, 0x30, 0x33],
        [0x31, 0x30, 0x30, 0x34], [0x31, 0x30, 0x30, 0x36], [0x31, 0x30, 0x30, 0x39], [0x31, 0x30, 0x31, 0x32], [0x31, 0x30, 0x31, 0x34],
        [0x31, 0x30, 0x31, 0x35], [0x31, 0x30, 0x31, 0x38], [0x31, 0x30, 0x32, 0x31], [0x31, 0x30, 0x32, 0x34], [0x31, 0x30, 0x33, 0x32],
    ];

    public static bool Dwg(ReadOnlySpan<byte> raw, uint _)
    {
        if (raw.Length < 6 || raw[0] != 0x41 || raw[1] != 0x43) return false;
        foreach (var d in DwgVersions) if (raw[2..6].SequenceEqual(d)) return true;
        return false;
    }

    public static bool Jxl(ReadOnlySpan<byte> raw, uint _) =>
        raw.StartsWith((ReadOnlySpan<byte>)[0xFF, 0x0A]) || raw.StartsWith((ReadOnlySpan<byte>)[0, 0, 0, 0x0c, (byte)'J', (byte)'X', (byte)'L', 0x20, 0x0d, 0x0a, 0x87, 0x0a]);

    public static bool Dxf(ReadOnlySpan<byte> raw, uint _) =>
        raw.StartsWith("  0\nSECTION\n"u8) || raw.StartsWith("  0\r\nSECTION\r\n"u8) || raw.StartsWith("0\nSECTION\n"u8) || raw.StartsWith("0\r\nSECTION\r\n"u8);

    // ---- archive.go ----

    public static bool SevenZ(ReadOnlySpan<byte> raw, uint _) => raw.StartsWith((ReadOnlySpan<byte>)[0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C]);
    public static bool Gzip(ReadOnlySpan<byte> raw, uint _) => raw.StartsWith((ReadOnlySpan<byte>)[0x1f, 0x8b]);
    // "SIMPLE  =", 20 spaces, "T".
    private static readonly byte[] FitsSig = [.. "SIMPLE  ="u8.ToArray(), .. Enumerable.Repeat((byte)' ', 20), (byte)'T'];
    public static bool Fits(ReadOnlySpan<byte> raw, uint _) => raw.StartsWith(FitsSig);
    public static bool Xar(ReadOnlySpan<byte> raw, uint _) => raw.StartsWith("xar!"u8);
    public static bool Bz2(ReadOnlySpan<byte> raw, uint _) => raw.StartsWith("BZh"u8);
    public static bool Ar(ReadOnlySpan<byte> raw, uint _) => raw.StartsWith("!<arch>"u8);
    public static bool Deb(ReadOnlySpan<byte> raw, uint _) => Offset(raw, "debian-binary"u8, 8);
    public static bool Warc(ReadOnlySpan<byte> raw, uint _) => raw.StartsWith("WARC/1.0"u8) || raw.StartsWith("WARC/1.1"u8);
    public static bool Cab(ReadOnlySpan<byte> raw, uint _) => raw.StartsWith("MSCF\0\0\0\0"u8);
    public static bool Xz(ReadOnlySpan<byte> raw, uint _) => raw.StartsWith((ReadOnlySpan<byte>)[0xFD, 0x37, 0x7A, 0x58, 0x5A, 0x00]);
    public static bool Lzip(ReadOnlySpan<byte> raw, uint _) => raw.StartsWith("LZIP"u8);
    public static bool Rpm(ReadOnlySpan<byte> raw, uint _) => raw.StartsWith((ReadOnlySpan<byte>)[0xed, 0xab, 0xee, 0xdb]) || raw.StartsWith("drpm"u8);
    public static bool Rar(ReadOnlySpan<byte> raw, uint _) => raw.StartsWith("Rar!\x1A\x07\0"u8) || raw.StartsWith("Rar!\x1A\x07\x01\0"u8);

    public static bool InstallShieldCab(ReadOnlySpan<byte> raw, uint _) =>
        raw.Length > 7 && raw[..4].SequenceEqual("ISc("u8) && raw[6] == 0 && raw[7] is 1 or 2 or 4;

    public static bool Zstd(ReadOnlySpan<byte> raw, uint _)
    {
        if (raw.Length < 4) return false;
        var sig = U32le(raw);
        return sig is >= 0xFD2FB522 and <= 0xFD2FB528 || sig is >= 0x184D2A50 and <= 0x184D2A5F;
    }

    public static bool Crx(ReadOnlySpan<byte> raw, uint limit)
    {
        const int minHeaderLen = 16;
        if (raw.Length < minHeaderLen || !raw.StartsWith("Cr24"u8)) return false;
        long pubkeyLen = U32le(raw[8..12]), sigLen = U32le(raw[12..16]);
        var zipOffset = minHeaderLen + pubkeyLen + sigLen;
        if (zipOffset < 0 || raw.Length < zipOffset) return false;
        return Zip(raw[(int)zipOffset..], limit);
    }

    public static bool Cpio(ReadOnlySpan<byte> raw, uint _)
    {
        if (raw.Length < 6) return false;
        return U16le(raw) == 0x71C7 /* 070707 octal */ || raw.StartsWith("070707"u8) || raw.StartsWith("070701"u8) || raw.StartsWith("070702"u8);
    }

    public static bool Tar(ReadOnlySpan<byte> raw, uint _)
    {
        const int sizeRecord = 512;
        if (raw.Length < sizeRecord) return false;
        raw = raw[..sizeRecord];
        if (raw[..100].IndexOf("/gpkg-1\0"u8) >= 0) return false;
        var recsum = TarParseOctal(raw[148..156]);
        if (recsum == -1) return false;
        var (sum1, sum2) = TarChksum(raw);
        return recsum == sum1 || recsum == sum2;
    }

    private static long TarParseOctal(ReadOnlySpan<byte> b)
    {
        b = b.Trim((ReadOnlySpan<byte>)[(byte)' ', 0]);
        if (b.Length == 0) return -1;
        var ret = 0L;
        foreach (var c in b)
        {
            if (c == 0) break;
            if (c is < (byte)'0' or > (byte)'7') return -1;
            ret = (ret << 3) | (long)(c - '0');
        }
        return ret;
    }

    private static (long Unsigned, long Signed) TarChksum(ReadOnlySpan<byte> b)
    {
        long u = 0, s = 0;
        for (var i = 0; i < b.Length; i++)
        {
            var c = i is >= 148 and < 156 ? (byte)' ' : b[i];
            u += c;
            s += (sbyte)c;
        }
        return (u, s);
    }

    public static bool Zlib(ReadOnlySpan<byte> raw, uint _)
    {
        var zlib = raw.Length > 1 && raw[0] == 'x' && U16be(raw) % 31 == 0;
        return zlib && !Text(raw, 0);
    }

    // ---- zip.go ----

    public static bool Odt(ReadOnlySpan<byte> raw, uint _) => Offset(raw, "mimetypeapplication/vnd.oasis.opendocument.text"u8, 30);
    public static bool Ott(ReadOnlySpan<byte> raw, uint _) => Offset(raw, "mimetypeapplication/vnd.oasis.opendocument.text-template"u8, 30);
    public static bool Ods(ReadOnlySpan<byte> raw, uint _) => Offset(raw, "mimetypeapplication/vnd.oasis.opendocument.spreadsheet"u8, 30);
    public static bool Ots(ReadOnlySpan<byte> raw, uint _) => Offset(raw, "mimetypeapplication/vnd.oasis.opendocument.spreadsheet-template"u8, 30);
    public static bool Odp(ReadOnlySpan<byte> raw, uint _) => Offset(raw, "mimetypeapplication/vnd.oasis.opendocument.presentation"u8, 30);
    public static bool Otp(ReadOnlySpan<byte> raw, uint _) => Offset(raw, "mimetypeapplication/vnd.oasis.opendocument.presentation-template"u8, 30);
    public static bool Odg(ReadOnlySpan<byte> raw, uint _) => Offset(raw, "mimetypeapplication/vnd.oasis.opendocument.graphics"u8, 30);
    public static bool Otg(ReadOnlySpan<byte> raw, uint _) => Offset(raw, "mimetypeapplication/vnd.oasis.opendocument.graphics-template"u8, 30);
    public static bool Odf(ReadOnlySpan<byte> raw, uint _) => Offset(raw, "mimetypeapplication/vnd.oasis.opendocument.formula"u8, 30);
    public static bool Odc(ReadOnlySpan<byte> raw, uint _) => Offset(raw, "mimetypeapplication/vnd.oasis.opendocument.chart"u8, 30);
    public static bool Epub(ReadOnlySpan<byte> raw, uint _) => Offset(raw, "mimetypeapplication/epub+zip"u8, 30);
    public static bool Sxc(ReadOnlySpan<byte> raw, uint _) => Offset(raw, "mimetypeapplication/vnd.sun.xml.calc"u8, 30);

    public static bool Zip(ReadOnlySpan<byte> raw, uint _) =>
        raw.Length > 3 && raw[0] == 0x50 && raw[1] == 0x4B && raw[2] is 0x3 or 0x5 or 0x7 && raw[3] is 0x4 or 0x6 or 0x8;

    private readonly record struct ZipEntry(byte[] Name, bool Dir);

    private static ZipEntry Ze(string name, bool dir = false) => new(B(name), dir);

    private static readonly ZipEntry[] JarEntries = [Ze("META-INF/"), Ze("META-INF/MANIFEST.MF")];
    private static readonly ZipEntry[] KmzEntries = [Ze("doc.kml")];

    public static bool Jar(ReadOnlySpan<byte> raw, uint _) => ExecutableJar(raw) || ZipHas(raw, JarEntries, 1);
    public static bool Kmz(ReadOnlySpan<byte> raw, uint _) => ZipHas(raw, KmzEntries, 100);

    private static bool ExecutableJar(ReadOnlySpan<byte> b)
    {
        Scan.Advance(ref b, 0x1A);
        if (!Scan.Uint16(ref b, out var offset)) return false;
        Scan.Advance(ref b, offset + 2);
        return Scan.Uint16(ref b, out var cafe) && cafe == 0xCAFE;
    }

    private static bool ZipMatch(ReadOnlySpan<ZipEntry> entries, ReadOnlySpan<byte> file)
    {
        foreach (var e in entries)
        {
            if (e.Dir ? file.StartsWith(e.Name) : file.SequenceEqual(e.Name)) return true;
        }
        return false;
    }

    private static bool ZipHas(ReadOnlySpan<byte> raw, ReadOnlySpan<ZipEntry> searchFor, int stopAfter)
    {
        var it = raw;
        for (var i = 0; i < stopAfter; i++)
        {
            var f = ZipNext(ref it);
            if (f.Length == 0) break;
            if (ZipMatch(searchFor, f)) return true;
        }
        return false;
    }

    private static bool MsoXml(ReadOnlySpan<byte> raw, ReadOnlySpan<ZipEntry> searchFor, int stopAfter)
    {
        var it = raw;
        for (var i = 0; i < stopAfter; i++)
        {
            var f = ZipNext(ref it);
            if (f.Length == 0) break;
            if (ZipMatch(searchFor, f)) return true;
            if (i == 0 && !f.SequenceEqual("[Content_Types].xml"u8) && !f.StartsWith("_rels/"u8) && !f.StartsWith("docProps/"u8) &&
                !f.StartsWith("customXml/"u8) && !f.StartsWith("[trash]/"u8)) return false;
        }
        return false;
    }

    private static ReadOnlySpan<byte> ZipNext(ref ReadOnlySpan<byte> b)
    {
        var n = b.IndexOf("PK\x03\x04"u8);
        if (n == -1) return default;
        Scan.Advance(ref b, n);
        if (!Scan.Advance(ref b, 0x1A)) return default;
        if (!Scan.Uint16(ref b, out var l)) return default;
        if (!Scan.Advance(ref b, 0x02)) return default;
        if (b.Length < l) return default;
        return b[..l];
    }

    private static bool SkipZipflingerEntry(ref ReadOnlySpan<byte> it)
    {
        var b = it;
        if (it.IndexOf("PK\x03\x04"u8) == -1) return false;
        if (!Scan.Advance(ref b, 0x08)) return false;
        if (!Scan.Uint16(ref b, out var cm) || cm != 0) return false;
        if (!Scan.Advance(ref b, 0x04)) return false;
        if (!Scan.Uint32(ref b, out var crc32) || crc32 != 0) return false;
        if (!Scan.Uint32(ref b, out var compressedSize) || compressedSize != 0) return false;
        if (!Scan.Uint32(ref b, out var uncompressedSize) || uncompressedSize != 0) return false;
        if (!Scan.Uint16(ref b, out var nameLen) || nameLen != 0) return false;
        if (!Scan.Uint16(ref b, out var extraLen)) return false;
        if (!Scan.Advance(ref b, extraLen)) return false;
        it = b;
        return true;
    }

    private static readonly ZipEntry[] ApkEntries =
    [
        Ze("AndroidManifest.xml"), Ze("META-INF/com/android/build/gradle/app-metadata.properties"), Ze("classes.dex"),
        Ze("resources.arsc"), Ze("res/drawable"),
    ];

    public static bool Apk(ReadOnlySpan<byte> raw, uint _)
    {
        var it = raw;
        if (SkipZipflingerEntry(ref it)) return true;
        return ZipHas(it, ApkEntries, 100);
    }

    // ---- ms_office.go ----

    private static readonly ZipEntry[] XlsxEntries = [Ze("xl/", true)];
    private static readonly ZipEntry[] DocxEntries = [Ze("word/", true)];
    private static readonly ZipEntry[] PptxEntries = [Ze("ppt/", true)];
    private static readonly ZipEntry[] VisioEntries = [Ze("visio/", true)];

    public static bool Xlsx(ReadOnlySpan<byte> raw, uint _) => MsoXml(raw, XlsxEntries, 100);
    public static bool Docx(ReadOnlySpan<byte> raw, uint _) => MsoXml(raw, DocxEntries, 100);
    public static bool Pptx(ReadOnlySpan<byte> raw, uint _) => MsoXml(raw, PptxEntries, 100);
    public static bool Visio(ReadOnlySpan<byte> raw, uint _) => MsoXml(raw, VisioEntries, 100);
    public static bool Ole(ReadOnlySpan<byte> raw, uint _) => raw.StartsWith((ReadOnlySpan<byte>)[0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1]);

    private static bool CdfOrClsid(ReadOnlySpan<byte> raw, Cdf.Kind want, params ReadOnlySpan<byte[]> clsids)
    {
        var fromParsing = Cdf.Detect(raw);
        if (fromParsing == want) return true;
        if (fromParsing != Cdf.Kind.Generic) return false;
        foreach (var clsid in clsids) if (MatchOleClsid(raw, clsid)) return true;
        return false;
    }

    public static bool Doc(ReadOnlySpan<byte> raw, uint _) => CdfOrClsid(raw, Cdf.Kind.Doc,
        [0x06, 0x09, 0x02, 0x00, 0x00, 0x00, 0x00, 0x00, 0xc0, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x46],
        [0x00, 0x09, 0x02, 0x00, 0x00, 0x00, 0x00, 0x00, 0xc0, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x46],
        [0x07, 0x09, 0x02, 0x00, 0x00, 0x00, 0x00, 0x00, 0xc0, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x46]);

    public static bool Ppt(ReadOnlySpan<byte> raw, uint _)
    {
        if (CdfOrClsid(raw, Cdf.Kind.Ppt,
                [0x10, 0x8d, 0x81, 0x64, 0x9b, 0x4f, 0xcf, 0x11, 0x86, 0xea, 0x00, 0xaa, 0x00, 0xb9, 0x29, 0xe8],
                [0x70, 0xae, 0x7b, 0xea, 0x3b, 0xfb, 0xcd, 0x11, 0xa9, 0x03, 0x00, 0xaa, 0x00, 0x51, 0x0e, 0xa3])) return true;
        var lin = raw.Length;
        if (lin < 520) return false;
        if (raw[512..].StartsWith((ReadOnlySpan<byte>)[0xA0, 0x46, 0x1D, 0xF0]) || raw[512..].StartsWith((ReadOnlySpan<byte>)[0x00, 0x6E, 0x1E, 0xF0]) ||
            raw[512..].StartsWith((ReadOnlySpan<byte>)[0x0F, 0x00, 0xE8, 0x03])) return true;
        return lin > 1152 && raw[1152..Math.Min(4096, lin)].IndexOf("P\0o\0w\0e\0r\0P\0o\0i\0n\0t\0 D\0o\0c\0u\0m\0e\0n\0t"u8) >= 0;
    }

    public static bool Xls(ReadOnlySpan<byte> raw, uint _)
    {
        if (CdfOrClsid(raw, Cdf.Kind.Xls,
                [0x10, 0x08, 0x02, 0x00, 0x00, 0x00, 0x00, 0x00],
                [0x20, 0x08, 0x02, 0x00, 0x00, 0x00, 0x00, 0x00])) return true;
        var lin = raw.Length;
        if (lin < 520) return false;
        var at = raw[512..];
        if (at.StartsWith((ReadOnlySpan<byte>)[0x09, 0x08, 0x10, 0x00, 0x00, 0x06, 0x05, 0x00]) ||
            at.StartsWith((ReadOnlySpan<byte>)[0xFD, 0xFF, 0xFF, 0xFF, 0x10]) || at.StartsWith((ReadOnlySpan<byte>)[0xFD, 0xFF, 0xFF, 0xFF, 0x1F]) ||
            at.StartsWith((ReadOnlySpan<byte>)[0xFD, 0xFF, 0xFF, 0xFF, 0x22]) || at.StartsWith((ReadOnlySpan<byte>)[0xFD, 0xFF, 0xFF, 0xFF, 0x23]) ||
            at.StartsWith((ReadOnlySpan<byte>)[0xFD, 0xFF, 0xFF, 0xFF, 0x28]) || at.StartsWith((ReadOnlySpan<byte>)[0xFD, 0xFF, 0xFF, 0xFF, 0x29])) return true;
        return lin > 1152 && raw[1152..Math.Min(4096, lin)].IndexOf("W\0k\0s\0S\0S\0W\0o\0r\0k\0B\0o\0o\0k"u8) >= 0;
    }

    public static bool Pub(ReadOnlySpan<byte> raw, uint _) =>
        MatchOleClsid(raw, [0x01, 0x12, 0x02, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0xC0, 0x00, 0x00, 0x00, 0x00, 0x00, 0x46]);

    public static bool Msg(ReadOnlySpan<byte> raw, uint _) => CdfOrClsid(raw, Cdf.Kind.Msg,
        [0x0B, 0x0D, 0x02, 0x00, 0x00, 0x00, 0x00, 0x00, 0xC0, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x46]);

    public static bool Msi(ReadOnlySpan<byte> raw, uint _) => Cdf.Detect(raw) == Cdf.Kind.Installer;

    public static bool One(ReadOnlySpan<byte> raw, uint _) =>
        raw.StartsWith((ReadOnlySpan<byte>)[0xe4, 0x52, 0x5c, 0x7b, 0x8c, 0xd8, 0xa7, 0x4d, 0xae, 0xb1, 0x53, 0x78, 0xd0, 0x29, 0x96, 0xd3]);

    private static bool MatchOleClsid(ReadOnlySpan<byte> input, ReadOnlySpan<byte> clsid)
    {
        var sectorLength = 512L;
        if (input.Length < sectorLength) return false;
        if (input[26] == 0x04 && input[27] == 0x00) sectorLength = 4096;
        long firstSecId = U32le(input[48..52]);
        var clsidOffset = sectorLength * (1 + firstSecId) + 80;
        if (input.Length <= clsidOffset + 16 || clsidOffset < 0) return false;
        return input[(int)clsidOffset..].StartsWith(clsid);
    }

    public static bool Wpd(ReadOnlySpan<byte> raw, uint _) =>
        raw.Length >= 10 && raw.StartsWith((ReadOnlySpan<byte>)[0xff, (byte)'W', (byte)'P', (byte)'C']) && raw[8] == 1 && raw[9] == 10;

    // ---- binary.go ----

    public static bool Lnk(ReadOnlySpan<byte> raw, uint _) => raw.StartsWith((ReadOnlySpan<byte>)[0x4C, 0x00, 0x00, 0x00, 0x01, 0x14, 0x02, 0x00]);
    public static bool Wasm(ReadOnlySpan<byte> raw, uint _) => raw.StartsWith((ReadOnlySpan<byte>)[0x00, 0x61, 0x73, 0x6D]);
    public static bool Exe(ReadOnlySpan<byte> raw, uint _) => raw.Length > 1 && raw[0] == 0x4D && raw[1] == 0x5A;
    public static bool Elf(ReadOnlySpan<byte> raw, uint _) => raw.StartsWith((ReadOnlySpan<byte>)[0x7F, 0x45, 0x4C, 0x46]);
    public static bool Nes(ReadOnlySpan<byte> raw, uint _) => raw.StartsWith((ReadOnlySpan<byte>)[0x4E, 0x45, 0x53, 0x1A]);
    public static bool Swf(ReadOnlySpan<byte> raw, uint _) => raw.StartsWith("CWS"u8) || raw.StartsWith("FWS"u8) || raw.StartsWith("ZWS"u8);
    public static bool Torrent(ReadOnlySpan<byte> raw, uint _) => raw.StartsWith("d8:announce"u8);
    public static bool Par1(ReadOnlySpan<byte> raw, uint _) => raw.StartsWith("PAR1"u8);
    public static bool Cbor(ReadOnlySpan<byte> raw, uint _) => raw.StartsWith((ReadOnlySpan<byte>)[0xD9, 0xD9, 0xF7]);

    private const uint MachoMagicFat = 0xcafebabe, MachoMagic32 = 0xfeedface, MachoMagic64 = 0xfeedfacf;

    private static bool ClassOrMachOFat(ReadOnlySpan<byte> input) => input.Length >= 8 && U32be(input) == MachoMagicFat;

    public static bool Class(ReadOnlySpan<byte> raw, uint _) => ClassOrMachOFat(raw) && raw[7] > 30;

    public static bool MachO(ReadOnlySpan<byte> raw, uint _)
    {
        if (ClassOrMachOFat(raw) && raw[7] < 0x14) return true;
        if (raw.Length < 4) return false;
        uint be = U32be(raw), le = U32le(raw);
        return be == MachoMagic32 || le == MachoMagic32 || be == MachoMagic64 || le == MachoMagic64;
    }

    public static bool Dbf(ReadOnlySpan<byte> raw, uint _)
    {
        if (raw.Length < 68) return false;
        if (raw[2] == 0 || raw[2] > 12 || raw[3] == 0 || raw[3] > 31) return false;
        if (raw[12] != 0 || raw[13] != 0 || raw[30] != 0 || raw[31] != 0) return false;
        if (raw[28] > 0x01) return false;
        return raw[0] is 0x02 or 0x03 or 0x04 or 0x05 or 0x30 or 0x31 or 0x32 or 0x42 or 0x62 or 0x7B or 0x82 or
            0x83 or 0x87 or 0x8A or 0x8B or 0x8E or 0xB3 or 0xCB or 0xE5 or 0xF5 or 0xF4 or 0xFB;
    }

    private static bool ElfType(ReadOnlySpan<byte> raw, byte t) =>
        raw.Length > 17 && ((raw[16] == t && raw[17] == 0x00) || (raw[16] == 0x00 && raw[17] == t));

    public static bool ElfObj(ReadOnlySpan<byte> raw, uint _) => ElfType(raw, 0x01);
    public static bool ElfExe(ReadOnlySpan<byte> raw, uint _) => ElfType(raw, 0x02);
    public static bool ElfLib(ReadOnlySpan<byte> raw, uint _) => ElfType(raw, 0x03);
    public static bool ElfDump(ReadOnlySpan<byte> raw, uint _) => ElfType(raw, 0x04);

    public static bool Dcm(ReadOnlySpan<byte> raw, uint _) => raw.Length > 131 && raw[128..132].SequenceEqual("DICM"u8);

    public static bool Marc(ReadOnlySpan<byte> raw, uint _)
    {
        if (raw.Length < 24 || !raw[20..24].SequenceEqual("4500"u8)) return false;
        for (var i = 0; i < 5; i++) if (raw[i] is < (byte)'0' or > (byte)'9') return false;
        return raw[..Math.Min(2048, raw.Length)].IndexOf((byte)0x1E) >= 0;
    }

    public static bool Glb(ReadOnlySpan<byte> raw, uint _) =>
        raw.StartsWith((ReadOnlySpan<byte>)[0x67, 0x6C, 0x54, 0x46, 0x02, 0x00, 0x00, 0x00]) || raw.StartsWith((ReadOnlySpan<byte>)[0x67, 0x6C, 0x54, 0x46, 0x01, 0x00, 0x00, 0x00]);

    public static bool TzIf(ReadOnlySpan<byte> raw, uint _)
    {
        if (raw.Length < 44 || !raw.StartsWith("TZif"u8)) return false;
        if (U32be(raw[36..40]) == 0) return false;
        return raw[4] is 0x00 or 0x32 or 0x33;
    }

    private static readonly HashSet<uint> PycMagic =
    [
        0x02099900, 0x03099900, 0x892e0d0a, 0x04170d0a, 0x994e0d0a, 0xfcc40d0a,
        0xfdc40d0a, 0x87c60d0a, 0x88c60d0a, 0x2aeb0d0a, 0x2beb0d0a, 0x2ded0d0a,
        0x2eed0d0a, 0x3bf20d0a, 0x3cf20d0a, 0x45f20d0a, 0x59f20d0a, 0x63f20d0a,
        0x6df20d0a, 0x6ef20d0a, 0x77f20d0a, 0x81f20d0a, 0x8bf20d0a, 0x8cf20d0a,
        0x95f20d0a, 0x9ff20d0a, 0xa9f20d0a, 0xb3f20d0a, 0xb4f20d0a, 0xc7f20d0a,
        0xd1f20d0a, 0xd2f20d0a, 0xdbf20d0a, 0xe5f20d0a, 0xeff20d0a, 0xf9f20d0a,
        0x03f30d0a, 0x04f30d0a, 0x0af30d0a, 0xb80b0d0a, 0xc20b0d0a, 0xcc0b0d0a,
        0xd60b0d0a, 0xe00b0d0a, 0xea0b0d0a, 0xf40b0d0a, 0xf50b0d0a, 0xff0b0d0a,
        0x090c0d0a, 0x130c0d0a, 0x1d0c0d0a, 0x1f0c0d0a, 0x270c0d0a, 0x3b0c0d0a,
        0x450c0d0a, 0x4f0c0d0a, 0x580c0d0a, 0x620c0d0a, 0x6c0c0d0a, 0x760c0d0a,
        0x800c0d0a, 0x8a0c0d0a, 0x940c0d0a, 0x9e0c0d0a, 0xb20c0d0a, 0xbc0c0d0a,
        0xc60c0d0a, 0xd00c0d0a, 0xda0c0d0a, 0xe40c0d0a, 0xee0c0d0a, 0xf80c0d0a,
        0x020d0d0a, 0x0c0d0d0a, 0x160d0d0a, 0x170d0d0a, 0x200d0d0a, 0x210d0d0a,
        0x2a0d0d0a, 0x2b0d0d0a, 0x2c0d0d0a, 0x2d0d0d0a, 0x2f0d0d0a, 0x300d0d0a,
        0x310d0d0a, 0x320d0d0a, 0x330d0d0a, 0x3e0d0d0a, 0x3f0d0d0a,
    ];

    public static bool Pyc(ReadOnlySpan<byte> raw, uint _)
    {
        if (raw.Length < 8) return false;
        if (PycMagic.Contains(U32be(raw))) return true;
        if (raw[2] == 0x0d && raw[3] == 0x0a)
        {
            if (U32le(raw[4..]) > 3) return false;
            if (raw[1] is 0x0d or 0x0e) return true;
            return U16le(raw) is 240 or 256 or 336 or 384 or 416;
        }
        return false;
    }

    public static bool Pcap(ReadOnlySpan<byte> raw, uint _)
    {
        if (raw.Length < 4) return false;
        uint be = U32be(raw), le = U32le(raw);
        return be is 0xa1b2c3d4 or 0xa1b23c4d || le is 0xa1b2c3d4 or 0xa1b23c4d;
    }

    // ---- audio.go ----

    public static bool Flac(ReadOnlySpan<byte> raw, uint _) => raw.StartsWith("fLaC\0\0\0\x22"u8);
    public static bool Midi(ReadOnlySpan<byte> raw, uint _) => raw.StartsWith("MThd"u8);
    public static bool Ape(ReadOnlySpan<byte> raw, uint _) =>
        raw.StartsWith((ReadOnlySpan<byte>)[0x4D, 0x41, 0x43, 0x20, 0x96, 0x0F, 0x00, 0x00, 0x34, 0x00, 0x00, 0x00, 0x18, 0x00, 0x00, 0x00, 0x90, 0xE3]);
    public static bool MusePack(ReadOnlySpan<byte> raw, uint _) => raw.StartsWith("MPCK"u8);
    public static bool Au(ReadOnlySpan<byte> raw, uint _) => raw.StartsWith(".snd"u8);
    public static bool Amr(ReadOnlySpan<byte> raw, uint _) => raw.StartsWith("#!AMR"u8);
    public static bool Voc(ReadOnlySpan<byte> raw, uint _) => raw.StartsWith("Creative Voice File"u8);
    public static bool M3u(ReadOnlySpan<byte> raw, uint _) => raw.StartsWith("#EXTM3U\n"u8) || raw.StartsWith("#EXTM3U\r\n"u8);
    public static bool Aac(ReadOnlySpan<byte> raw, uint _) => raw.Length > 1 && raw[0] == 0xFF && raw[1] is 0xF1 or 0xF9;

    public static bool Mp3(ReadOnlySpan<byte> raw, uint _)
    {
        if (raw.Length < 3) return false;
        if (Id3v2(raw)) return true;
        switch (U16be(raw) & 0xFFFE)
        {
            case 0xFFFA or 0xFFF2 or 0xFFE2 or 0xFFFC or 0xFFF4 or 0xFFF5:
                return true;
        }
        if (raw.StartsWith("MO3"u8)) return false;
        if (raw.StartsWith((ReadOnlySpan<byte>)[0x00, 0x00, 0x01, 0x40, 0x00, 0x00, 0x00, 0x03, 0x00, 0x00])) return false;
        return Mp3Frame.Extract(raw).Size > 0;
    }

    private static bool Id3v2(ReadOnlySpan<byte> raw)
    {
        if (raw.Length < 10 || !raw.StartsWith("ID3"u8)) return false;
        if (raw[3] < 2 || raw[3] > 4) return false;
        if (raw[4] != 0) return false;
        if ((raw[5] & 0b1111) != 0) return false;
        if (((raw[6] | raw[7] | raw[8] | raw[9]) & 0x80) != 0) return false;
        var size = (uint)raw[6] << 21 | (uint)raw[7] << 14 | (uint)raw[8] << 7 | raw[9];
        return size > 0;
    }

    public static bool Wav(ReadOnlySpan<byte> raw, uint _) => Iff(raw, "RIFF"u8, "WAVE"u8);
    public static bool Aiff(ReadOnlySpan<byte> raw, uint _) => Iff(raw, "FORM"u8, "AIFF"u8);
    public static bool Qcp(ReadOnlySpan<byte> raw, uint _) => Iff(raw, "RIFF"u8, "QLCM"u8);

    // ---- video.go ----

    public static bool Flv(ReadOnlySpan<byte> raw, uint _) => raw.StartsWith("FLV\x01"u8);
    public static bool Asf(ReadOnlySpan<byte> raw, uint _) =>
        raw.StartsWith((ReadOnlySpan<byte>)[0x30, 0x26, 0xB2, 0x75, 0x8E, 0x66, 0xCF, 0x11, 0xA6, 0xD9, 0x00, 0xAA, 0x00, 0x62, 0xCE, 0x6C]);
    public static bool Rmvb(ReadOnlySpan<byte> raw, uint _) => raw.StartsWith(".RMF"u8);
    public static bool WebM(ReadOnlySpan<byte> raw, uint _) => IsMatroska(raw, "webm"u8);
    public static bool Mkv(ReadOnlySpan<byte> raw, uint _) => IsMatroska(raw, "matroska"u8);

    private static bool IsMatroska(ReadOnlySpan<byte> input, ReadOnlySpan<byte> flType)
    {
        if (!input.StartsWith((ReadOnlySpan<byte>)[0x1A, 0x45, 0xDF, 0xA3])) return false;
        var lenIn = input.Length;
        var ind = input[..Math.Min(4096, lenIn)].IndexOf((ReadOnlySpan<byte>)[0x42, 0x82]);
        if (ind > 0 && lenIn > ind + 2)
        {
            ind += 2;
            var n = VintWidth(input[ind]);
            if (lenIn > ind + n) return input[(ind + n)..].StartsWith(flType);
        }
        return false;
    }

    private static int VintWidth(int v)
    {
        int mask = 128, num = 1;
        while (num < 8 && (v & mask) == 0)
        {
            mask >>= 1;
            num++;
        }
        return num;
    }

    public static bool Mpeg(ReadOnlySpan<byte> raw, uint _) => raw.Length > 3 && raw.StartsWith((ReadOnlySpan<byte>)[0x00, 0x00, 0x01]) && raw[3] is >= 0xB0 and <= 0xBF;
    public static bool Avi(ReadOnlySpan<byte> raw, uint _) => raw.Length > 16 && raw[..4].SequenceEqual("RIFF"u8) && raw[8..16].SequenceEqual("AVI LIST"u8);

    // ---- ftyp.go ----

    public static bool Avif(ReadOnlySpan<byte> raw, uint _) => Ftyp(raw, "avif", "avis");
    public static bool ThreeGp(ReadOnlySpan<byte> raw, uint _) => Ftyp(raw, "3gp1", "3gp2", "3gp3", "3gp4", "3gp5", "3gp6", "3gp7", "3gs7", "3ge6", "3ge7", "3gg6");
    public static bool ThreeG2(ReadOnlySpan<byte> raw, uint _) => Ftyp(raw, "3g24", "3g25", "3g26", "3g2a", "3g2b", "3g2c", "KDDI");
    public static bool AMp4(ReadOnlySpan<byte> raw, uint _) => Ftyp(raw, "F4A ", "F4B ", "M4B ", "M4P ", "MSNV", "NDAS");
    public static bool Mqv(ReadOnlySpan<byte> raw, uint _) => Ftyp(raw, "mqt ");
    public static bool M4a(ReadOnlySpan<byte> raw, uint _) => Ftyp(raw, "M4A ");
    public static bool M4v(ReadOnlySpan<byte> raw, uint _) => Ftyp(raw, "M4V ", "M4VH", "M4VP");
    public static bool Heic(ReadOnlySpan<byte> raw, uint _) => Ftyp(raw, "heic", "heix");
    public static bool HeicSequence(ReadOnlySpan<byte> raw, uint _) => Ftyp(raw, "hevc", "hevx");
    public static bool Heif(ReadOnlySpan<byte> raw, uint _) => Ftyp(raw, "mif1", "heim", "heis", "avic");
    public static bool HeifSequence(ReadOnlySpan<byte> raw, uint _) => Ftyp(raw, "msf1", "hevm", "hevs", "avcs");
    public static bool Mj2(ReadOnlySpan<byte> raw, uint _) => Ftyp(raw, "mj2s", "mjp2", "MFSM", "MGSV");

    public static bool Dvb(ReadOnlySpan<byte> raw, uint _) => Ftyp(raw,
        "dby1", "dsms", "dts1", "dts2", "dts3", "dxo ", "dmb1", "dmpf", "drc1", "dv1a", "dv1b", "dv2a", "dv2b", "dv3a", "dv3b", "dvr1", "dvt1", "emsg");

    public static bool QuickTime(ReadOnlySpan<byte> raw, uint _)
    {
        if (raw.Length < 12) return false;
        if (raw[4..12].SequenceEqual("ftypqt  "u8) || raw[4..12].SequenceEqual("ftypmoov"u8)) return raw[0] == 0x00;
        var a = raw[4..9];
        if (a.SequenceEqual("moov\0"u8) || a.SequenceEqual("mdat\0"u8) || a.SequenceEqual("free\0"u8) || a.SequenceEqual("skip\0"u8) ||
            a.SequenceEqual("pnot\0"u8)) return true;
        return raw[..8].SequenceEqual("\0\0\0\x08wide"u8);
    }

    public static bool Mp4(ReadOnlySpan<byte> raw, uint _) => raw.Length >= 12 && raw[0] == 0 && raw[4..8].SequenceEqual("ftyp"u8);

    // ---- document.go ----

    public static bool Pdf(ReadOnlySpan<byte> raw, uint _) => raw[..Math.Min(raw.Length, 1024)].IndexOf("%PDF-"u8) >= 0;
    public static bool Fdf(ReadOnlySpan<byte> raw, uint _) => raw.StartsWith("%FDF"u8);
    public static bool Mobi(ReadOnlySpan<byte> raw, uint _) => Offset(raw, "BOOKMOBI"u8, 60);
    public static bool Lit(ReadOnlySpan<byte> raw, uint _) => raw.StartsWith("ITOLITLS"u8);

    public static bool DjVu(ReadOnlySpan<byte> raw, uint _)
    {
        if (raw.Length < 12 || !raw.StartsWith("AT&TFORM"u8)) return false;
        var r = raw[12..];
        return r.StartsWith("DJVM"u8) || r.StartsWith("DJVU"u8) || r.StartsWith("DJVI"u8) || r.StartsWith("THUM"u8);
    }

    public static bool P7s(ReadOnlySpan<byte> raw, uint _)
    {
        if (raw.StartsWith("-----BEGIN PKCS7"u8)) return true;
        if (raw.Length < 20) return false;
        ReadOnlySpan<byte> signedDataMatch = [0x06, 0x09, 0x2A, 0x86, 0x48, 0x86, 0xF7, 0x0D, 0x01, 0x07];
        for (var i = 0; i < 5; i++)
        {
            // Matches mimetype's loop, which offsets by the header's index (a quirk kept for parity).
            if (raw[0] == 0x30 && raw[1] == 0x80 + i && raw[(i + 2)..].StartsWith(signedDataMatch)) return true;
        }
        return false;
    }

    public static bool Lotus123(ReadOnlySpan<byte> raw, uint _)
    {
        if (raw.Length <= 20) return false;
        var version = U32be(raw);
        if (version == 0x00000200) return raw[6] != 0 && raw[7] == 0;
        return version == 0x00001a00 && raw[20] > 0 && raw[20] < 32;
    }

    public static bool Chm(ReadOnlySpan<byte> raw, uint _) => raw.StartsWith("ITSF\x03\0\0\0\x60\0\0\0"u8);
    public static bool Inf(ReadOnlySpan<byte> raw, uint _) => raw.StartsWith((ReadOnlySpan<byte>)[(byte)'H', (byte)'S', (byte)'P', 0x01, 0x9b, 0x00]);
    public static bool Hlp(ReadOnlySpan<byte> raw, uint _) => raw.StartsWith((ReadOnlySpan<byte>)[(byte)'H', (byte)'S', (byte)'P', 0x10, 0x9b, 0x00]);

    public static bool FrameMaker(ReadOnlySpan<byte> raw, uint _)
    {
        if (!raw.StartsWith("<MakerFile"u8) && !raw.StartsWith("<MakerDictionary"u8) && Scan.Match(raw, "<BOOKFILE"u8, Scan.IgnoreCase) == -1) return false;
        return raw[..Math.Min(raw.Length, 512)].IndexOf((byte)0) != -1;
    }

    // ---- font.go ----

    public static bool Woff(ReadOnlySpan<byte> raw, uint _) => raw.StartsWith("wOFF"u8);
    public static bool Woff2(ReadOnlySpan<byte> raw, uint _) => raw.StartsWith("wOF2"u8);
    public static bool Otf(ReadOnlySpan<byte> raw, uint _) => raw.Length > 48 && raw.StartsWith("OTTO\0"u8) && raw[12..48].IndexOf("CFF "u8) >= 0;

    public static bool Ttf(ReadOnlySpan<byte> raw, uint _) => raw.StartsWith((ReadOnlySpan<byte>)[0x00, 0x01, 0x00, 0x00]) && HasSfntTable(raw);

    private static readonly HashSet<uint> SfntTables =
    [
        0x61636e74, 0x616e6b72, 0x61766172, 0x62646174, 0x62686564, 0x626c6f63, 0x62736c6e, 0x636d6170, 0x63766172, 0x63767420,
        0x45425343, 0x66647363, 0x66656174, 0x666d7478, 0x666f6e64, 0x6670676d, 0x66766172, 0x67617370, 0x67636964, 0x676c7966,
        0x67766172, 0x68646d78, 0x68656164, 0x68686561, 0x686d7478, 0x6876676c, 0x6876706d, 0x6a757374, 0x6b65726e, 0x6b657278,
        0x6c636172, 0x6c6f6361, 0x6c746167, 0x6d617870, 0x6d657461, 0x6d6f7274, 0x6d6f7278, 0x6e616d65, 0x6f706264, 0x4f532f32,
        0x47535542, 0x47504f53, 0x42415345, 0x4a535446, 0x47444546, 0x4d415448, 0x43424454, 0x43424c43, 0x43464620, 0x43464632,
        0x434f4c52, 0x4350414c, 0x44534947, 0x45424454, 0x45424c43, 0x48564152, 0x4c545348, 0x4d455247, 0x4d564152, 0x50434c54,
        0x706f7374, 0x70726570, 0x73626978, 0x53544154, 0x53564720, 0x56444d58, 0x76686561, 0x766d7478, 0x564f5247, 0x56564152,
    ];

    private static bool HasSfntTable(ReadOnlySpan<byte> raw) => raw.Length >= 16 && SfntTables.Contains(U32be(raw[12..16]));

    public static bool Eot(ReadOnlySpan<byte> raw, uint _) =>
        raw.Length > 35 && raw[34] == 0x4C && raw[35] == 0x50 &&
        (raw[8..11].SequenceEqual((ReadOnlySpan<byte>)[0x02, 0x00, 0x01]) || raw[8..11].SequenceEqual((ReadOnlySpan<byte>)[0x01, 0x00, 0x00]) ||
         raw[8..11].SequenceEqual((ReadOnlySpan<byte>)[0x02, 0x00, 0x02]));

    public static bool Ttc(ReadOnlySpan<byte> raw, uint _) =>
        raw.Length > 7 && raw.StartsWith("ttcf"u8) &&
        (raw[4..8].SequenceEqual((ReadOnlySpan<byte>)[0x00, 0x01, 0x00, 0x00]) || raw[4..8].SequenceEqual((ReadOnlySpan<byte>)[0x00, 0x02, 0x00, 0x00]));

    // ---- ogg.go ----

    public static bool Ogg(ReadOnlySpan<byte> raw, uint _) => raw.StartsWith("OggS\0"u8);

    public static bool OggAudio(ReadOnlySpan<byte> raw, uint _) =>
        raw.Length >= 37 && (raw[28..].StartsWith((ReadOnlySpan<byte>)[0x7f, (byte)'F', (byte)'L', (byte)'A', (byte)'C']) || raw[28..].StartsWith("\x01vorbis"u8) ||
                             raw[28..].StartsWith("OpusHead"u8) || raw[28..].StartsWith("Speex   "u8));

    public static bool OggVideo(ReadOnlySpan<byte> raw, uint _) =>
        raw.Length >= 37 && (raw[28..].StartsWith((ReadOnlySpan<byte>)[0x80, (byte)'t', (byte)'h', (byte)'e', (byte)'o', (byte)'r', (byte)'a']) ||
                             raw[28..].StartsWith("fishead\0"u8) || raw[28..].StartsWith("\x01video\0\0\0"u8));

    // ---- netpbm.go ----

    public static bool NetPbm(ReadOnlySpan<byte> raw, uint _) => NetP(raw, "P1\n"u8, "P4\n"u8);
    public static bool NetPgm(ReadOnlySpan<byte> raw, uint _) => NetP(raw, "P2\n"u8, "P5\n"u8);
    public static bool NetPpm(ReadOnlySpan<byte> raw, uint _) => NetP(raw, "P3\n"u8, "P6\n"u8);

    public static bool NetPam(ReadOnlySpan<byte> raw, uint _)
    {
        if (!raw.StartsWith("P7\n"u8)) return false;
        bool w = false, h = false, d = false, m = false, e = false;
        var s = raw;
        for (var i = 0; i < 128; i++)
        {
            var l = Scan.Line(ref s);
            if (l.Length == 0 || Scan.Peek(l) == '#')
            {
                if (s.Length == 0) return false;
                continue;
            }
            if (l.StartsWith("TUPLTYPE"u8)) continue;
            if (l.StartsWith("WIDTH "u8)) w = true;
            else if (l.StartsWith("HEIGHT "u8)) h = true;
            else if (l.StartsWith("DEPTH "u8)) d = true;
            else if (l.StartsWith("MAXVAL "u8)) m = true;
            else if (l.StartsWith("ENDHDR"u8)) e = true;
            if (e) return w && h && d && m;
        }
        return false;
    }

    private static bool NetP(ReadOnlySpan<byte> s, ReadOnlySpan<byte> p1, ReadOnlySpan<byte> p2)
    {
        var found = 0;
        if (s.StartsWith(p1)) found = p1.Length;
        if (s.StartsWith(p2)) found = p2.Length;
        if (found == 0) return false;
        Scan.Advance(ref s, found);
        ReadOnlySpan<byte> l = default;
        for (var i = 0; i < 128; i++)
        {
            l = Scan.Line(ref s);
            if (Scan.Peek(l) == '#') continue;
            while (Scan.ByteIsWS(Scan.Peek(l))) Scan.Advance(ref l, 1);
            if (s.Length == 0 || l.Length > 0) break;
        }
        ReadOnlySpan<byte> spaces = [(byte)' ', (byte)'\r', (byte)'\n', 0x0c, (byte)'\t'];
        var width = Scan.PopUntil(ref l, spaces);
        while (Scan.ByteIsWS(Scan.Peek(l))) Scan.Advance(ref l, 1);
        var height = Scan.PopUntil(ref l, spaces);
        return ParseInt64(width, out var wv) && ParseInt64(height, out var hv) && wv > 0 && hv > 0;
    }

    /// <summary>Go's strconv.ParseInt(s, 10, 64).</summary>
    private static bool ParseInt64(ReadOnlySpan<byte> s, out long v) =>
        long.TryParse(s, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out v);

    // ---- geo.go ----

    public static bool Shp(ReadOnlySpan<byte> raw, uint _)
    {
        if (raw.Length < 112) return false;
        if (U32be(raw[0..4]) != 9994 || U32be(raw[4..8]) != 0 || U32be(raw[8..12]) != 0 || U32be(raw[12..16]) != 0 ||
            U32be(raw[16..20]) != 0 || U32be(raw[20..24]) != 0 || U32le(raw[28..32]) != 1000) return false;
        return U32le(raw[108..112]) is 0 or 1 or 3 or 5 or 8 or 11 or 13 or 15 or 18 or 21 or 23 or 25 or 28 or 31;
    }

    public static bool Shx(ReadOnlySpan<byte> raw, uint _) => raw.StartsWith((ReadOnlySpan<byte>)[0x00, 0x00, 0x27, 0x0A]);

    // ---- database.go ----

    public static bool Sqlite(ReadOnlySpan<byte> raw, uint _) => raw.StartsWith("SQLite format 3\0"u8);
    public static bool MsAccessAce(ReadOnlySpan<byte> raw, uint _) => Offset(raw, "Standard ACE DB"u8, 4);
    public static bool MsAccessMdb(ReadOnlySpan<byte> raw, uint _) => Offset(raw, "Standard Jet DB"u8, 4);

    // ---- meteo.go ----

    public static bool Grib(ReadOnlySpan<byte> raw, uint _) => raw.Length > 7 && raw.StartsWith("GRIB"u8) && raw[7] is 1 or 2;
    public static bool Bufr(ReadOnlySpan<byte> raw, uint _) => raw.Length > 7 && raw.StartsWith("BUFR"u8) && raw[7] is 0x03 or 0x04;
}
