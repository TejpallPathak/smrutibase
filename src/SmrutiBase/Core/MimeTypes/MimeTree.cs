// Ported from github.com/gabriel-vasile/mimetype v1.4.16 (MIT License, Copyright (c) 2018 Gabriel Vasile):
// mime.go, mimetype.go and tree.go. PocketBase uses this library to type uploaded files, so SmrutiBase follows it exactly.
namespace SmrutiBase.MimeTypes;

/// <summary>A detected file type: its MIME string (with a charset for text), its usual extension and its aliases.</summary>
internal sealed class MimeType
{
    private readonly Detector? _detector;
    private MimeType[] _children = [];

    internal MimeType(string mime, string extension, Detector? detector)
    {
        Mime = mime;
        Extension = extension;
        _detector = detector;
    }

    /// <summary>For example "image/png" or "text/plain; charset=utf-8".</summary>
    public string Mime { get; }

    /// <summary>With the leading dot, or "" when the type has none.</summary>
    public string Extension { get; }

    public IReadOnlyList<string> Aliases { get; private set; } = [];

    public override string ToString() => Mime;

    internal MimeType Alias(params string[] aliases)
    {
        Aliases = aliases;
        return this;
    }

    internal MimeType With(params MimeType[] children)
    {
        _children = children;
        return this;
    }

    /// <summary>mimetype's MIME.Is: the media types match (parameters ignored), or <paramref name="expected"/> is an alias.</summary>
    public bool Is(string expected)
    {
        expected = MimeDetector.ParseMediaType(expected);
        return expected == MimeDetector.ParseMediaType(Mime) || Aliases.Contains(expected);
    }

    internal MimeType Match(ReadOnlySpan<byte> input, uint readLimit)
    {
        foreach (var c in _children)
            if (c._detector!(input, readLimit)) return c.Match(input, readLimit);
        var head = input[..Math.Min(input.Length, 1024)];
        var charset = Mime switch
        {
            "text/plain" => Charset.FromPlain(head),
            "text/html" => Charset.FromHTML(head),
            "text/xml" => Charset.FromXML(head),
            _ => "",
        };
        if (ReferenceEquals(this, MimeDetector.Root) || charset.Length == 0) return this;
        return new MimeType(Mime + "; charset=" + charset, Extension, null) { Aliases = Aliases };
    }
}

/// <summary>Detects a file's type from its first 4096 bytes, as PocketBase does (the client's Content-Type is never trusted).</summary>
internal static class MimeDetector
{
    public const int ReadLimit = 4096;

    public static MimeType Detect(ReadOnlySpan<byte> input)
    {
        if (input.Length > ReadLimit) input = input[..ReadLimit];
        return Root.Match(input, ReadLimit);
    }

    /// <summary>Reads up to <see cref="ReadLimit"/> bytes from the current position.</summary>
    public static async Task<MimeType> DetectAsync(Stream stream, CancellationToken ct = default)
    {
        var buf = System.Buffers.ArrayPool<byte>.Shared.Rent(ReadLimit);
        try
        {
            var n = await stream.ReadAtLeastAsync(buf.AsMemory(0, ReadLimit), ReadLimit, throwOnEndOfStream: false, ct);
            return Detect(buf.AsSpan(0, n));
        }
        finally { System.Buffers.ArrayPool<byte>.Shared.Return(buf); }
    }

    /// <summary>Go's mime.ParseMediaType, media type only: lower-cased "type/subtype" without parameters, or "" when invalid.</summary>
    public static string ParseMediaType(string v)
    {
        var semi = v.IndexOf(';');
        var mt = (semi >= 0 ? v[..semi] : v).ToLowerInvariant().Trim();
        var i = 0;
        while (i < mt.Length && IsTokenChar(mt[i])) i++;
        if (i == 0) return "";
        if (i == mt.Length) return mt;
        if (mt[i] != '/') return "";
        var j = i + 1;
        while (j < mt.Length && IsTokenChar(mt[j])) j++;
        return j == i + 1 || j != mt.Length ? "" : mt;
    }

    private static bool IsTokenChar(char c) => c is > ' ' and < (char)0x7f && "()<>@,;:\\\"/[]?=".IndexOf(c) < 0;

    // ---- tree.go: children are tried in order, so the order below matters ----

    private static MimeType N(string mime, string ext, Detector d) => new(mime, ext, d);

    private static readonly MimeType Xz = N("application/x-xz", ".xz", Magic.Xz);
    private static readonly MimeType Gzip = N("application/gzip", ".gz", Magic.Gzip).Alias(
        "application/x-gzip", "application/x-gunzip", "application/gzipped", "application/gzip-compressed",
        "application/x-gzip-compressed", "gzip/document");
    private static readonly MimeType SevenZ = N("application/x-7z-compressed", ".7z", Magic.SevenZ);
    private static readonly MimeType Xlsx = N("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", ".xlsx", Magic.Xlsx);
    private static readonly MimeType Docx = N("application/vnd.openxmlformats-officedocument.wordprocessingml.document", ".docx", Magic.Docx);
    private static readonly MimeType Pptx = N("application/vnd.openxmlformats-officedocument.presentationml.presentation", ".pptx", Magic.Pptx);
    private static readonly MimeType Visio = N("application/vnd.ms-visio.drawing.main+xml", ".vsdx", Magic.Visio);
    private static readonly MimeType Epub = N("application/epub+zip", ".epub", Magic.Epub);
    private static readonly MimeType Jar = N("application/java-archive", ".jar", Magic.Jar)
        .Alias("application/jar", "application/jar-archive", "application/x-java-archive");
    private static readonly MimeType Apk = N("application/vnd.android.package-archive", ".apk", Magic.Apk);
    private static readonly MimeType Ott = N("application/vnd.oasis.opendocument.text-template", ".ott", Magic.Ott)
        .Alias("application/x-vnd.oasis.opendocument.text-template");
    private static readonly MimeType Odt = N("application/vnd.oasis.opendocument.text", ".odt", Magic.Odt).With(Ott)
        .Alias("application/x-vnd.oasis.opendocument.text");
    private static readonly MimeType Ots = N("application/vnd.oasis.opendocument.spreadsheet-template", ".ots", Magic.Ots)
        .Alias("application/x-vnd.oasis.opendocument.spreadsheet-template");
    private static readonly MimeType Ods = N("application/vnd.oasis.opendocument.spreadsheet", ".ods", Magic.Ods).With(Ots)
        .Alias("application/x-vnd.oasis.opendocument.spreadsheet");
    private static readonly MimeType Otp = N("application/vnd.oasis.opendocument.presentation-template", ".otp", Magic.Otp)
        .Alias("application/x-vnd.oasis.opendocument.presentation-template");
    private static readonly MimeType Odp = N("application/vnd.oasis.opendocument.presentation", ".odp", Magic.Odp).With(Otp)
        .Alias("application/x-vnd.oasis.opendocument.presentation");
    private static readonly MimeType Otg = N("application/vnd.oasis.opendocument.graphics-template", ".otg", Magic.Otg)
        .Alias("application/x-vnd.oasis.opendocument.graphics-template");
    private static readonly MimeType Odg = N("application/vnd.oasis.opendocument.graphics", ".odg", Magic.Odg).With(Otg)
        .Alias("application/x-vnd.oasis.opendocument.graphics");
    private static readonly MimeType Odf = N("application/vnd.oasis.opendocument.formula", ".odf", Magic.Odf)
        .Alias("application/x-vnd.oasis.opendocument.formula");
    private static readonly MimeType Odc = N("application/vnd.oasis.opendocument.chart", ".odc", Magic.Odc)
        .Alias("application/x-vnd.oasis.opendocument.chart");
    private static readonly MimeType Sxc = N("application/vnd.sun.xml.calc", ".sxc", Magic.Sxc);
    private static readonly MimeType Kmz = N("application/vnd.google-earth.kmz", ".kmz", Magic.Kmz);
    private static readonly MimeType Zip = N("application/zip", ".zip", Magic.Zip)
        .With(Docx, Pptx, Xlsx, Epub, Apk, Jar, Odt, Ods, Odp, Odg, Odf, Odc, Sxc, Kmz, Visio)
        .Alias("application/x-zip", "application/x-zip-compressed");
    private static readonly MimeType Tar = N("application/x-tar", ".tar", Magic.Tar);
    private static readonly MimeType Xar = N("application/x-xar", ".xar", Magic.Xar);
    private static readonly MimeType Bz2 = N("application/x-bzip2", ".bz2", Magic.Bz2);
    private static readonly MimeType Pdf = N("application/pdf", ".pdf", Magic.Pdf).Alias("application/x-pdf");
    private static readonly MimeType Fdf = N("application/vnd.fdf", ".fdf", Magic.Fdf);
    private static readonly MimeType Msi = N("application/x-ms-installer", ".msi", Magic.Msi)
        .Alias("application/x-windows-installer", "application/x-msi");
    private static readonly MimeType Doc = N("application/msword", ".doc", Magic.Doc).Alias("application/vnd.ms-word");
    private static readonly MimeType Ppt = N("application/vnd.ms-powerpoint", ".ppt", Magic.Ppt).Alias("application/mspowerpoint");
    private static readonly MimeType Pub = N("application/vnd.ms-publisher", ".pub", Magic.Pub);
    private static readonly MimeType Xls = N("application/vnd.ms-excel", ".xls", Magic.Xls).Alias("application/msexcel");
    private static readonly MimeType Msg = N("application/vnd.ms-outlook", ".msg", Magic.Msg);
    private static readonly MimeType Ole = N("application/x-ole-storage", "", Magic.Ole).With(Msi, Msg, Xls, Pub, Ppt, Doc);
    private static readonly MimeType Ps = N("application/postscript", ".ps", Magic.Ps);
    private static readonly MimeType Fits = N("application/fits", ".fits", Magic.Fits).Alias("image/fits");
    private static readonly MimeType OggAudio = N("audio/ogg", ".oga", Magic.OggAudio);
    private static readonly MimeType OggVideo = N("video/ogg", ".ogv", Magic.OggVideo);
    private static readonly MimeType Ogg = N("application/ogg", ".ogg", Magic.Ogg).With(OggAudio, OggVideo).Alias("application/x-ogg");

    private static readonly MimeType XHtml = N("application/xhtml+xml", ".html", Magic.XHtml);
    private static readonly MimeType Har = N("application/json", ".har", Magic.Har);
    private static readonly MimeType Csv = N("text/csv", ".csv", Magic.Csv);
    private static readonly MimeType Tsv = N("text/tab-separated-values", ".tsv", Magic.Tsv);
    private static readonly MimeType GeoJson = N("application/geo+json", ".geojson", Magic.GeoJson);
    private static readonly MimeType NdJson = N("application/x-ndjson", ".ndjson", Magic.NdJson);
    private static readonly MimeType CdxJson = N("application/vnd.cyclonedx+json", ".json", Magic.CdxJson);
    private static readonly MimeType Gltf = N("model/gltf+json", ".gltf", Magic.Gltf);
    private static readonly MimeType Json = N("application/json", ".json", Magic.Json).With(GeoJson, Har, Gltf, CdxJson);
    private static readonly MimeType Html = N("text/html", ".html", Magic.Html);
    private static readonly MimeType Php = N("text/x-php", ".php", Magic.Php);
    private static readonly MimeType Rtf = N("text/rtf", ".rtf", Magic.Rtf).Alias("application/rtf");
    private static readonly MimeType Js = N("text/javascript", ".js", Magic.Js).Alias("application/x-javascript", "application/javascript");
    private static readonly MimeType Srt = N("application/x-subrip", ".srt", Magic.Srt).Alias("application/x-srt", "text/x-srt");
    private static readonly MimeType Vtt = N("text/vtt", ".vtt", Magic.Vtt);
    private static readonly MimeType Lua = N("text/x-lua", ".lua", Magic.Lua);
    private static readonly MimeType Perl = N("text/x-perl", ".pl", Magic.Perl);
    private static readonly MimeType Python = N("text/x-python", ".py", Magic.Python).Alias("text/x-script.python", "application/x-python");
    private static readonly MimeType Pyc = N("application/x-bytecode.python", ".pyc", Magic.Pyc);
    private static readonly MimeType Ruby = N("text/x-ruby", ".rb", Magic.Ruby).Alias("application/x-ruby");
    private static readonly MimeType Shell = N("text/x-shellscript", ".sh", Magic.Shell)
        .Alias("text/x-sh", "application/x-shellscript", "application/x-sh");
    private static readonly MimeType Tcl = N("text/x-tcl", ".tcl", Magic.Tcl).Alias("application/x-tcl");
    private static readonly MimeType VCard = N("text/vcard", ".vcf", Magic.VCard);
    private static readonly MimeType ICalendar = N("text/calendar", ".ics", Magic.ICalendar);
    private static readonly MimeType Svg = N("image/svg+xml", ".svg", Magic.Svg);
    private static readonly MimeType Rss = N("application/rss+xml", ".rss", Magic.Rss).Alias("text/rss");
    private static readonly MimeType Owl2 = N("application/owl+xml", ".owl", Magic.Owl2);
    private static readonly MimeType Atom = N("application/atom+xml", ".atom", Magic.Atom);
    private static readonly MimeType X3d = N("model/x3d+xml", ".x3d", Magic.X3d);
    private static readonly MimeType Kml = N("application/vnd.google-earth.kml+xml", ".kml", Magic.Kml);
    private static readonly MimeType Xliff = N("application/x-xliff+xml", ".xlf", Magic.Xliff);
    private static readonly MimeType Collada = N("model/vnd.collada+xml", ".dae", Magic.Collada);
    private static readonly MimeType Gml = N("application/gml+xml", ".gml", Magic.Gml);
    private static readonly MimeType Gpx = N("application/gpx+xml", ".gpx", Magic.Gpx);
    private static readonly MimeType Tcx = N("application/vnd.garmin.tcx+xml", ".tcx", Magic.Tcx);
    private static readonly MimeType Amf = N("application/x-amf", ".amf", Magic.Amf);
    private static readonly MimeType Threemf = N("application/vnd.ms-package.3dmanufacturing-3dmodel+xml", ".3mf", Magic.Threemf);
    private static readonly MimeType Xfdf = N("application/vnd.adobe.xfdf", ".xfdf", Magic.Xfdf);
    private static readonly MimeType CdxXml = N("application/vnd.cyclonedx+xml", ".xml", Magic.CdxXml);
    private static readonly MimeType Xml = N("text/xml", ".xml", Magic.XmlType)
        .With(Rss, Atom, X3d, Kml, Xliff, Collada, Gml, Gpx, Tcx, Amf, Threemf, Xfdf, Owl2, XHtml, CdxXml)
        .Alias("application/xml");
    private static readonly MimeType Warc = N("application/warc", ".warc", Magic.Warc);
    private static readonly MimeType NetPbm = N("image/x-portable-bitmap", ".pbm", Magic.NetPbm);
    private static readonly MimeType NetPgm = N("image/x-portable-graymap", ".pgm", Magic.NetPgm);
    private static readonly MimeType NetPpm = N("image/x-portable-pixmap", ".ppm", Magic.NetPpm);
    private static readonly MimeType NetPam = N("image/x-portable-arbitrarymap", ".pam", Magic.NetPam);
    private static readonly MimeType Rfc822 = N("message/rfc822", ".eml", Magic.Rfc822);
    private static readonly MimeType Gedcom = N("text/vnd.familysearch.gedcom", ".ged", Magic.Gedcom);
    private static readonly MimeType Text = N("text/plain", ".txt", Magic.Text).With(
        Svg, Html, Xml, Php, Js, Lua, Perl, Python, Ruby, Json, NdJson, Rtf, Srt, Tcl, Csv, Tsv, VCard, ICalendar, Warc, Vtt, Shell,
        NetPbm, NetPgm, NetPpm, NetPam, Rfc822, Gedcom);

    private static readonly MimeType Apng = N("image/apng", ".apng", Magic.Apng).Alias("image/vnd.mozilla.apng");
    private static readonly MimeType Png = N("image/png", ".png", Magic.Png).With(Apng);
    private static readonly MimeType Jpg = N("image/jpeg", ".jpg", Magic.Jpg);
    private static readonly MimeType Jxl = N("image/jxl", ".jxl", Magic.Jxl);
    private static readonly MimeType Jp2 = N("image/jp2", ".jp2", Magic.Jp2);
    private static readonly MimeType Jpx = N("image/jpx", ".jpf", Magic.Jpx);
    private static readonly MimeType Jpm = N("image/jpm", ".jpm", Magic.Jpm).Alias("video/jpm");
    private static readonly MimeType Jxs = N("image/jxs", ".jxs", Magic.Jxs);
    private static readonly MimeType Xpm = N("image/x-xpixmap", ".xpm", Magic.Xpm);
    private static readonly MimeType Bpg = N("image/bpg", ".bpg", Magic.Bpg);
    private static readonly MimeType Gif = N("image/gif", ".gif", Magic.Gif);
    private static readonly MimeType Webp = N("image/webp", ".webp", Magic.Webp);
    private static readonly MimeType Tiff = N("image/tiff", ".tiff", Magic.Tiff);
    private static readonly MimeType Bmp = N("image/bmp", ".bmp", Magic.Bmp).Alias("image/x-bmp", "image/x-ms-bmp");
    private static readonly MimeType Lotus = N("application/vnd.lotus-1-2-3", ".123", Magic.Lotus123);
    private static readonly MimeType Ico = N("image/x-icon", ".ico", Magic.Ico);
    private static readonly MimeType Icns = N("image/x-icns", ".icns", Magic.Icns);
    private static readonly MimeType Psd = N("image/vnd.adobe.photoshop", ".psd", Magic.Psd).Alias("image/x-psd", "application/photoshop");
    private static readonly MimeType Heic = N("image/heic", ".heic", Magic.Heic);
    private static readonly MimeType HeicSeq = N("image/heic-sequence", ".heic", Magic.HeicSequence);
    private static readonly MimeType Heif = N("image/heif", ".heif", Magic.Heif);
    private static readonly MimeType HeifSeq = N("image/heif-sequence", ".heif", Magic.HeifSequence);
    private static readonly MimeType Hdr = N("image/vnd.radiance", ".hdr", Magic.Hdr);
    private static readonly MimeType Avif = N("image/avif", ".avif", Magic.Avif);
    private static readonly MimeType Mp3 = N("audio/mpeg", ".mp3", Magic.Mp3).Alias("audio/x-mpeg", "audio/mp3");
    private static readonly MimeType Flac = N("audio/flac", ".flac", Magic.Flac);
    private static readonly MimeType Midi = N("audio/midi", ".midi", Magic.Midi).Alias("audio/mid", "audio/sp-midi", "audio/x-mid", "audio/x-midi");
    private static readonly MimeType Ape = N("audio/ape", ".ape", Magic.Ape);
    private static readonly MimeType MusePack = N("audio/musepack", ".mpc", Magic.MusePack);
    private static readonly MimeType Wav = N("audio/wav", ".wav", Magic.Wav).Alias("audio/x-wav", "audio/vnd.wave", "audio/wave");
    private static readonly MimeType Aiff = N("audio/aiff", ".aiff", Magic.Aiff).Alias("audio/x-aiff");
    private static readonly MimeType Au = N("audio/basic", ".au", Magic.Au);
    private static readonly MimeType Amr = N("audio/amr", ".amr", Magic.Amr).Alias("audio/amr-nb");
    private static readonly MimeType Aac = N("audio/aac", ".aac", Magic.Aac);
    private static readonly MimeType Voc = N("audio/x-unknown", ".voc", Magic.Voc);
    private static readonly MimeType AMp4 = N("audio/mp4", ".mp4", Magic.AMp4).Alias("audio/x-mp4a");
    private static readonly MimeType M4a = N("audio/x-m4a", ".m4a", Magic.M4a);
    private static readonly MimeType M3u = N("application/vnd.apple.mpegurl", ".m3u", Magic.M3u).Alias("audio/mpegurl", "application/x-mpegurl");
    private static readonly MimeType M4v = N("video/x-m4v", ".m4v", Magic.M4v);
    private static readonly MimeType Mj2 = N("video/mj2", ".mj2", Magic.Mj2);
    private static readonly MimeType Dvb = N("video/vnd.dvb.file", ".dvb", Magic.Dvb);
    private static readonly MimeType Mqv = N("video/quicktime", ".mqv", Magic.Mqv);
    private static readonly MimeType ThreeGp = N("video/3gpp", ".3gp", Magic.ThreeGp).Alias("video/3gp", "audio/3gpp");
    private static readonly MimeType ThreeG2 = N("video/3gpp2", ".3g2", Magic.ThreeG2).Alias("video/3g2", "audio/3gpp2");
    private static readonly MimeType Mp4 = N("video/mp4", ".mp4", Magic.Mp4)
        .With(Avif, ThreeGp, ThreeG2, AMp4, Mqv, M4a, M4v, Heic, HeicSeq, Heif, HeifSeq, Mj2, Dvb);
    private static readonly MimeType WebM = N("video/webm", ".webm", Magic.WebM).Alias("audio/webm");
    private static readonly MimeType Mpeg = N("video/mpeg", ".mpeg", Magic.Mpeg);
    private static readonly MimeType QuickTime = N("video/quicktime", ".mov", Magic.QuickTime);
    private static readonly MimeType Avi = N("video/x-msvideo", ".avi", Magic.Avi).Alias("video/avi", "video/msvideo");
    private static readonly MimeType Flv = N("video/x-flv", ".flv", Magic.Flv);
    private static readonly MimeType Mkv = N("video/matroska", ".mkv", Magic.Mkv).Alias("video/x-matroska");
    private static readonly MimeType Asf = N("video/x-ms-asf", ".asf", Magic.Asf).Alias("video/asf", "video/x-ms-wmv");
    private static readonly MimeType Rmvb = N("application/vnd.rn-realmedia-vbr", ".rmvb", Magic.Rmvb);
    private static readonly MimeType Class = N("application/x-java-applet", ".class", Magic.Class);
    private static readonly MimeType Swf = N("application/x-shockwave-flash", ".swf", Magic.Swf);
    private static readonly MimeType Crx = N("application/x-chrome-extension", ".crx", Magic.Crx);
    private static readonly MimeType Ttf = N("font/ttf", ".ttf", Magic.Ttf).Alias("font/sfnt", "application/x-font-ttf", "application/font-sfnt");
    private static readonly MimeType Woff = N("font/woff", ".woff", Magic.Woff);
    private static readonly MimeType Woff2 = N("font/woff2", ".woff2", Magic.Woff2);
    private static readonly MimeType Otf = N("font/otf", ".otf", Magic.Otf);
    private static readonly MimeType Ttc = N("font/collection", ".ttc", Magic.Ttc);
    private static readonly MimeType Eot = N("application/vnd.ms-fontobject", ".eot", Magic.Eot);
    private static readonly MimeType Wasm = N("application/wasm", ".wasm", Magic.Wasm);
    private static readonly MimeType Shp = N("application/vnd.shp", ".shp", Magic.Shp);
    private static readonly MimeType Shx = N("application/vnd.shx", ".shx", Magic.Shx).With(Shp);
    private static readonly MimeType Dbf = N("application/x-dbf", ".dbf", Magic.Dbf);
    private static readonly MimeType Exe = N("application/vnd.microsoft.portable-executable", ".exe", Magic.Exe);
    private static readonly MimeType ElfObj = N("application/x-object", "", Magic.ElfObj);
    private static readonly MimeType ElfExe = N("application/x-executable", "", Magic.ElfExe);
    private static readonly MimeType ElfLib = N("application/x-sharedlib", ".so", Magic.ElfLib);
    private static readonly MimeType ElfDump = N("application/x-coredump", "", Magic.ElfDump);
    private static readonly MimeType Elf = N("application/x-elf", "", Magic.Elf).With(ElfObj, ElfExe, ElfLib, ElfDump);
    private static readonly MimeType Deb = N("application/vnd.debian.binary-package", ".deb", Magic.Deb);
    private static readonly MimeType Ar = N("application/x-archive", ".a", Magic.Ar).With(Deb).Alias("application/x-unix-archive");
    private static readonly MimeType Rpm = N("application/x-rpm", ".rpm", Magic.Rpm);
    private static readonly MimeType Dcm = N("application/dicom", ".dcm", Magic.Dcm);
    private static readonly MimeType Rar = N("application/vnd.rar", ".rar", Magic.Rar).Alias("application/x-rar-compressed", "application/x-rar");
    private static readonly MimeType DjVu = N("image/vnd.djvu", ".djvu", Magic.DjVu);
    private static readonly MimeType Mobi = N("application/x-mobipocket-ebook", ".mobi", Magic.Mobi);
    private static readonly MimeType Lit = N("application/x-ms-reader", ".lit", Magic.Lit);
    private static readonly MimeType Sqlite3 = N("application/vnd.sqlite3", ".sqlite", Magic.Sqlite).Alias("application/x-sqlite3");
    private static readonly MimeType Dwg = N("image/vnd.dwg", ".dwg", Magic.Dwg).Alias(
        "image/x-dwg", "application/acad", "application/x-acad", "application/autocad_dwg", "application/dwg", "application/x-dwg",
        "application/x-autocad", "drawing/dwg");
    private static readonly MimeType Nes = N("application/vnd.nintendo.snes.rom", ".nes", Magic.Nes);
    private static readonly MimeType Lnk = N("application/x-ms-shortcut", ".lnk", Magic.Lnk);
    private static readonly MimeType MachO = N("application/x-mach-binary", ".macho", Magic.MachO);
    private static readonly MimeType Qcp = N("audio/qcelp", ".qcp", Magic.Qcp);
    private static readonly MimeType Mrc = N("application/marc", ".mrc", Magic.Marc);
    private static readonly MimeType Mdb = N("application/x-msaccess", ".mdb", Magic.MsAccessMdb);
    private static readonly MimeType Accdb = N("application/x-msaccess", ".accdb", Magic.MsAccessAce);
    private static readonly MimeType Zstd = N("application/zstd", ".zst", Magic.Zstd);
    private static readonly MimeType Cab = N("application/vnd.ms-cab-compressed", ".cab", Magic.Cab);
    private static readonly MimeType CabIs = N("application/x-installshield", ".cab", Magic.InstallShieldCab);
    private static readonly MimeType Lzip = N("application/lzip", ".lz", Magic.Lzip).Alias("application/x-lzip");
    private static readonly MimeType Torrent = N("application/x-bittorrent", ".torrent", Magic.Torrent);
    private static readonly MimeType Cpio = N("application/x-cpio", ".cpio", Magic.Cpio);
    private static readonly MimeType TzIf = N("application/tzif", "", Magic.TzIf);
    private static readonly MimeType P7s = N("application/pkcs7-signature", ".p7s", Magic.P7s);
    private static readonly MimeType Xcf = N("image/x-xcf", ".xcf", Magic.Xcf);
    private static readonly MimeType Pat = N("image/x-gimp-pat", ".pat", Magic.Pat);
    private static readonly MimeType Gbr = N("image/x-gimp-gbr", ".gbr", Magic.Gbr);
    private static readonly MimeType Glb = N("model/gltf-binary", ".glb", Magic.Glb);
    private static readonly MimeType Jxr = N("image/jxr", ".jxr", Magic.Jxr).Alias("image/vnd.ms-photo");
    private static readonly MimeType Parquet = N("application/vnd.apache.parquet", ".parquet", Magic.Par1).Alias("application/x-parquet");
    private static readonly MimeType Cbor = N("application/cbor", ".cbor", Magic.Cbor);
    private static readonly MimeType OneNote = N("application/onenote", ".one", Magic.One);
    private static readonly MimeType Chm = N("application/vnd.ms-htmlhelp", ".chm", Magic.Chm);
    private static readonly MimeType Wpd = N("application/vnd.wordperfect", ".wpd", Magic.Wpd);
    private static readonly MimeType Dxf = N("image/vnd.dxf", ".dxf", Magic.Dxf);
    private static readonly MimeType Grib = N("application/grib", ".grb", Magic.Grib);
    private static readonly MimeType Zlib = N("application/zlib", "", Magic.Zlib);
    private static readonly MimeType Inf = N("application/x-os2-inf", ".inf", Magic.Inf);
    private static readonly MimeType Hlp = N("application/x-os2-hlp", ".hlp", Magic.Hlp);
    private static readonly MimeType Fm = N("application/vnd.framemaker", ".fm", Magic.FrameMaker);
    private static readonly MimeType Bufr = N("application/bufr", ".bufr", Magic.Bufr);
    private static readonly MimeType Pcap = N("application/vnd.tcpdump.pcap", ".pcap", Magic.Pcap);

    internal static readonly MimeType Root = N("application/octet-stream", "", static (_, _) => true).With(
        Xpm, SevenZ, Zip, Pdf, Fdf, Ole, Ps, Psd, P7s, Ogg, Png, Jpg, Jxl, Jp2, Jpx, Jpm, Jxs, Gif, Webp, Exe, Elf, Ar, Tar, Xar, Bz2, Fits,
        Tiff, Bmp, Lotus, Ico, Flac, Midi, Ape, MusePack, Amr, Wav, Aiff, Au, Mpeg, QuickTime, Mp4, WebM, Avi, Flv, Mkv, Asf, Aac, Voc,
        M3u, Rmvb, Gzip, Class, Swf, Crx, Ttf, Woff, Woff2, Otf, Ttc, Eot, Wasm, Shx, Dbf, Dcm, Rar, DjVu, Mobi, Lit, Bpg, Cbor, Sqlite3,
        Dwg, Nes, Lnk, MachO, Qcp, Icns, Hdr, Mrc, Mdb, Accdb, Zstd, Cab, Rpm, Xz, Lzip, Torrent, Cpio, TzIf, Xcf, Pat, Gbr, Glb, CabIs,
        Jxr, Parquet, OneNote, Chm, Wpd, Dxf, Grib, Zlib, Inf, Hlp, Fm, Bufr, Pyc, Pcap, Mp3, Text);
}
