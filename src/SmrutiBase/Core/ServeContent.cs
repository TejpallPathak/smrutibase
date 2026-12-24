using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace SmrutiBase;

/// <summary>
/// A port of Go's net/http ServeContent, which PocketBase serves record files with: Last-Modified, the conditional
/// headers (If-Match, If-Unmodified-Since, If-None-Match, If-Modified-Since, If-Range) in RFC 7232 order, single and
/// multipart Range responses, and Go's plain-text errors. No ETag is sent, as PocketBase sends none.
/// </summary>
internal static partial class ServeContent
{
    private readonly record struct ByteRange(long Start, long Length)
    {
        public string ContentRange(long size) => $"bytes {Start}-{Start + Length - 1}/{size}";
    }

    private enum Cond { None, True, False }

    // mime.TypeByExtension (Go's own table, then the system's), else the first 512 bytes sniffed.
    private static async Task<string> ContentTypeAsync(string name, Stream content, CancellationToken ct)
    {
        if (Apis.MimeTypeByExtension(GoFilepath.Ext(name)) is { } type) return type;
        var head = new byte[512];
        var n = await content.ReadAtLeastAsync(head, head.Length, throwOnEndOfStream: false, ct);
        content.Seek(0, SeekOrigin.Begin);
        return GoSniff.DetectContentType(head.AsSpan(0, n));
    }

    /// <summary>
    /// Serves <paramref name="content"/> (seekable) with the headers already set on the response. Without a Content-Type,
    /// <paramref name="name"/>'s extension or the content's first bytes give it (Go's http.ServeContent), once the
    /// preconditions let the content through. The status is written here: the caller must not mark the answer written.
    /// </summary>
    public static async Task ServeAsync(HttpContext ctx, Stream content, DateTime modifiedUtc, string? name = null)
    {
        var req = ctx.Request;
        var res = ctx.Response;
        var h = res.Headers;
        if (!IsZeroTime(modifiedUtc)) h.LastModified = modifiedUtc.ToString("R", CultureInfo.InvariantCulture);

        // Preconditions.
        var ch = CheckIfMatch(req);
        if (ch == Cond.None) ch = CheckIfUnmodifiedSince(req, modifiedUtc);
        if (ch == Cond.False)
        {
            RequestEvent.WriteStatus(ctx, 412);
            res.ContentLength = 0;
            return;
        }
        switch (CheckIfNoneMatch(req))
        {
            case Cond.False:
                if (HttpMethods.IsGet(req.Method) || HttpMethods.IsHead(req.Method)) WriteNotModified(res);
                else { RequestEvent.WriteStatus(ctx, 412); res.ContentLength = 0; }
                return;
            case Cond.None when CheckIfModifiedSince(req, modifiedUtc) == Cond.False:
                WriteNotModified(res);
                return;
        }
        var rangeHeader = First(req, "Range");
        if (rangeHeader.Length > 0 && CheckIfRange(req, modifiedUtc) == Cond.False) rangeHeader = "";

        if (name is not null && h.ContentType.Count == 0) h.ContentType = await ContentTypeAsync(name, content, ctx.RequestAborted);
        var ctype = h.ContentType.ToString();
        var size = content.Length;
        List<ByteRange>? ranges;
        try { ranges = ParseRange(rangeHeader, size); }
        catch (NoOverlapException) when (size == 0)
        {
            // Some clients add a Range header to every request; an empty file is sent whole instead of a 416.
            ranges = null;
        }
        catch (NoOverlapException ex)
        {
            h.ContentRange = $"bytes */{size}";
            await ServeErrorAsync(res, ex.Message, 416);
            return;
        }
        catch (FormatException ex)
        {
            await ServeErrorAsync(res, ex.Message, 416);
            return;
        }

        // Ranges that add up to more than the file are probably an attack or a broken client: send the whole file.
        if (ranges is not null && ranges.Sum(r => r.Length) > size) ranges = null;

        var code = 200;
        var sendSize = size;
        string? boundary = null;
        if (ranges is { Count: 1 })
        {
            var ra = ranges[0];
            content.Seek(ra.Start, SeekOrigin.Begin);
            sendSize = ra.Length;
            code = 206;
            h.ContentRange = ra.ContentRange(size);
        }
        else if (ranges is { Count: > 1 })
        {
            Span<byte> random = stackalloc byte[30];
            Crypto.Fill(random);
            boundary = Convert.ToHexStringLower(random);
            sendSize = MultipartSize(ranges, ctype, size, boundary);
            code = 206;
            h.ContentType = "multipart/byteranges; boundary=" + boundary;
        }
        else content.Seek(0, SeekOrigin.Begin);

        h.AcceptRanges = "bytes";
        res.ContentLength = sendSize;
        RequestEvent.WriteStatus(ctx, code);
        if (HttpMethods.IsHead(req.Method)) return;

        if (boundary is null)
        {
            await CopyAsync(content, res.Body, sendSize, ctx.RequestAborted);
            return;
        }
        for (var i = 0; i < ranges!.Count; i++)
        {
            var ra = ranges[i];
            await res.Body.WriteAsync(Encoding.ASCII.GetBytes(PartHeader(i == 0, boundary, ra.ContentRange(size), ctype)), ctx.RequestAborted);
            content.Seek(ra.Start, SeekOrigin.Begin);
            await CopyAsync(content, res.Body, ra.Length, ctx.RequestAborted);
        }
        await res.Body.WriteAsync(Encoding.ASCII.GetBytes("\r\n--" + boundary + "--\r\n"), ctx.RequestAborted);
    }

    // Go's mime/multipart writer: the first part starts with "--b", later ones with "\r\n--b"; headers sorted by name.
    private static string PartHeader(bool first, string boundary, string contentRange, string contentType) =>
        (first ? "--" : "\r\n--") + boundary + "\r\nContent-Range: " + contentRange + "\r\nContent-Type: " + contentType + "\r\n\r\n";

    private static long MultipartSize(List<ByteRange> ranges, string ctype, long size, string boundary)
    {
        long total = 0;
        for (var i = 0; i < ranges.Count; i++)
            total += Encoding.ASCII.GetByteCount(PartHeader(i == 0, boundary, ranges[i].ContentRange(size), ctype)) + ranges[i].Length;
        return total + ("\r\n--" + boundary + "--\r\n").Length;
    }

    private static async Task CopyAsync(Stream from, Stream to, long count, CancellationToken ct)
    {
        var size = (int)Math.Clamp(count, 1, 64 * 1024);
        var buffer = ArrayPool<byte>.Shared.Rent(size);
        try
        {
            while (count > 0)
            {
                var n = await from.ReadAsync(buffer.AsMemory(0, (int)Math.Min(size, count)), ct);
                if (n == 0) break;
                await to.WriteAsync(buffer.AsMemory(0, n), ct);
                count -= n;
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    /// <summary>Go's serveError + http.Error: caching headers dropped, a text/plain body with a newline.</summary>
    private static Task ServeErrorAsync(HttpResponse res, string text, int code)
    {
        var h = res.Headers;
        h.Remove("Cache-Control");
        h.Remove("Content-Encoding");
        h.Remove("ETag");
        h.Remove("Last-Modified");
        var body = Encoding.UTF8.GetBytes(text + "\n");
        h.ContentType = "text/plain; charset=utf-8";
        h.XContentTypeOptions = "nosniff";
        RequestEvent.WriteStatus(res.HttpContext, code);
        res.ContentLength = body.Length;
        return res.Body.WriteAsync(body).AsTask();
    }

    private static void WriteNotModified(HttpResponse res)
    {
        var h = res.Headers;
        h.Remove("Content-Type");
        h.Remove("Content-Length");
        h.Remove("Content-Encoding");
        RequestEvent.WriteStatus(res.HttpContext, 304);
    }

    private static string First(HttpRequest req, string name) =>
        req.Headers.TryGetValue(name, out var v) && v.Count > 0 ? v[0] ?? "" : "";

    // ---------------------------------------------------------------- preconditions (no ETag is ever set)

    private static Cond CheckIfMatch(HttpRequest req)
    {
        var im = First(req, "If-Match");
        if (im.Length == 0) return Cond.None;
        while (true)
        {
            im = TrimString(im);
            if (im.Length == 0) break;
            if (im[0] == ',') { im = im[1..]; continue; }
            if (im[0] == '*') return Cond.True;
            var (etag, remain) = ScanETag(im);
            if (etag.Length == 0) break;
            im = remain; // a strong match against the (absent) ETag never succeeds
        }
        return Cond.False;
    }

    /// <summary>Go's isZeroTime: the zero time or the Unix epoch, which mean "unknown".</summary>
    private static bool IsZeroTime(DateTime t) => t == default || t == DateTime.UnixEpoch;

    private static Cond CheckIfUnmodifiedSince(HttpRequest req, DateTime modified)
    {
        var ius = First(req, "If-Unmodified-Since");
        if (ius.Length == 0 || IsZeroTime(modified) || !TryParseHttpTime(ius, out var t)) return Cond.None;
        return TruncateToSecond(modified) <= t ? Cond.True : Cond.False;
    }

    private static Cond CheckIfNoneMatch(HttpRequest req)
    {
        var buf = First(req, "If-None-Match");
        if (buf.Length == 0) return Cond.None;
        while (true)
        {
            buf = TrimString(buf);
            if (buf.Length == 0) break;
            if (buf[0] == ',') { buf = buf[1..]; continue; }
            if (buf[0] == '*') return Cond.False;
            var (etag, remain) = ScanETag(buf);
            if (etag.Length == 0) break;
            buf = remain; // a weak match against the (absent) ETag never succeeds
        }
        return Cond.True;
    }

    private static Cond CheckIfModifiedSince(HttpRequest req, DateTime modified)
    {
        if (!HttpMethods.IsGet(req.Method) && !HttpMethods.IsHead(req.Method)) return Cond.None;
        var ims = First(req, "If-Modified-Since");
        if (ims.Length == 0 || IsZeroTime(modified) || !TryParseHttpTime(ims, out var t)) return Cond.None;
        return TruncateToSecond(modified) <= t ? Cond.False : Cond.True;
    }

    private static Cond CheckIfRange(HttpRequest req, DateTime modified)
    {
        if (!HttpMethods.IsGet(req.Method) && !HttpMethods.IsHead(req.Method)) return Cond.None;
        var ir = First(req, "If-Range");
        if (ir.Length == 0) return Cond.None;
        if (ScanETag(ir).ETag.Length > 0) return Cond.False; // no ETag to match
        if (modified == default) return Cond.False;
        if (!TryParseHttpTime(ir, out var t)) return Cond.False;
        return UnixSeconds(t) == UnixSeconds(modified) ? Cond.True : Cond.False;
    }

    private static DateTime TruncateToSecond(DateTime t) => new(t.Ticks - t.Ticks % TimeSpan.TicksPerSecond, DateTimeKind.Utc);

    private static long UnixSeconds(DateTime t) => (long)Math.Floor((t - DateTime.UnixEpoch).TotalSeconds);

    /// <summary>Go's scanETag: W/"..." or "..." with the allowed characters; ("", "") when malformed.</summary>
    private static (string ETag, string Remain) ScanETag(string s)
    {
        s = TrimString(s);
        var start = s.StartsWith("W/", StringComparison.Ordinal) ? 2 : 0;
        if (s.Length - start < 2 || s[start] != '"') return ("", "");
        for (var i = start + 1; i < s.Length; i++)
        {
            var c = s[i];
            if (c == 0x21 || (c >= 0x23 && c <= 0x7E) || c >= 0x80) continue;
            if (c == '"') return (s[..(i + 1)], s[(i + 1)..]);
            return ("", "");
        }
        return ("", "");
    }

    /// <summary>textproto.TrimString: ASCII space, tab, CR and LF.</summary>
    private static string TrimString(string s) => s.Trim(' ', '\t', '\r', '\n');

    // ---------------------------------------------------------------- Range

    private sealed class NoOverlapException() : Exception("invalid range: failed to overlap");

    /// <summary>Go's parseRange: null without a header; FormatException("invalid range") or NoOverlapException.</summary>
    private static List<ByteRange>? ParseRange(string s, long size)
    {
        if (s.Length == 0) return null;
        const string prefix = "bytes=";
        if (!s.StartsWith(prefix, StringComparison.Ordinal)) throw Invalid();
        var ranges = new List<ByteRange>();
        var noOverlap = false;
        foreach (var part in s[prefix.Length..].Split(','))
        {
            var ra = TrimString(part);
            if (ra.Length == 0) continue;
            var dash = ra.IndexOf('-');
            if (dash < 0) throw Invalid();
            var start = TrimString(ra[..dash]);
            var end = TrimString(ra[(dash + 1)..]);
            if (start.Length == 0)
            {
                // A suffix length: the last N bytes.
                if (end.Length == 0 || end[0] == '-') throw Invalid();
                if (!GoParseInt(end, out var n) || n < 0) throw Invalid();
                if (n > size) n = size;
                ranges.Add(new ByteRange(size - n, n));
                continue;
            }
            if (!GoParseInt(start, out var first) || first < 0) throw Invalid();
            if (first >= size)
            {
                noOverlap = true;
                continue;
            }
            if (end.Length == 0)
            {
                ranges.Add(new ByteRange(first, size - first));
                continue;
            }
            if (!GoParseInt(end, out var last) || first > last) throw Invalid();
            if (last >= size) last = size - 1;
            ranges.Add(new ByteRange(first, last - first + 1));
        }
        if (noOverlap && ranges.Count == 0) throw new NoOverlapException();
        return ranges;

        static FormatException Invalid() => new("invalid range");
    }

    /// <summary>strconv.ParseInt(s, 10, 64): an optional sign, then decimal digits only.</summary>
    private static bool GoParseInt(string s, out long value) =>
        long.TryParse(s, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value);

    // ---------------------------------------------------------------- dates (http.ParseTime)

    [GeneratedRegex(@"^([A-Za-z]{3}), ([0-9]{2}) ([A-Za-z]{3}) ([0-9]{4}) ([0-9]{1,2}):([0-9]{2}):([0-9]{2}) GMT\z")]
    private static partial Regex Rfc1123();

    [GeneratedRegex(@"^([A-Za-z]+), ([0-9]{2})-([A-Za-z]{3})-([0-9]{2}) ([0-9]{1,2}):([0-9]{2}):([0-9]{2}) ([A-Z]{3,5}|[+-][0-9]{4})\z")]
    private static partial Regex Rfc850();

    [GeneratedRegex(@"^([A-Za-z]{3}) ([A-Za-z]{3}) ( [0-9]|[0-9]{1,2}) ([0-9]{1,2}):([0-9]{2}):([0-9]{2}) ([0-9]{4})\z")]
    private static partial Regex AnsiC();

    private static readonly string[] Months = ["jan", "feb", "mar", "apr", "may", "jun", "jul", "aug", "sep", "oct", "nov", "dec"];
    private static readonly string[] ShortDays = ["sun", "mon", "tue", "wed", "thu", "fri", "sat"];
    private static readonly string[] LongDays = ["sunday", "monday", "tuesday", "wednesday", "thursday", "friday", "saturday"];

    /// <summary>Go's http.ParseTime: RFC 1123 with GMT, RFC 850 or ANSI C. Like Go, the weekday must be a valid name but isn't checked against the date.</summary>
    public static bool TryParseHttpTime(string text, out DateTime utc)
    {
        utc = default;
        Match m;
        int year, month, day, hour, minute, second;
        if ((m = Rfc1123().Match(text)).Success)
        {
            if (!IsDay(m.Groups[1].Value, ShortDays)) return false;
            day = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
            month = MonthOf(m.Groups[3].Value);
            year = int.Parse(m.Groups[4].Value, CultureInfo.InvariantCulture);
            (hour, minute, second) = Clock(m, 5);
        }
        else if ((m = Rfc850().Match(text)).Success)
        {
            if (!IsDay(m.Groups[1].Value, LongDays)) return false;
            day = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
            month = MonthOf(m.Groups[3].Value);
            var yy = int.Parse(m.Groups[4].Value, CultureInfo.InvariantCulture);
            year = yy >= 69 ? 1900 + yy : 2000 + yy;
            (hour, minute, second) = Clock(m, 5);
        }
        else if ((m = AnsiC().Match(text)).Success)
        {
            if (!IsDay(m.Groups[1].Value, ShortDays)) return false;
            month = MonthOf(m.Groups[2].Value);
            day = int.Parse(m.Groups[3].Value.Trim(), CultureInfo.InvariantCulture);
            (hour, minute, second) = Clock(m, 4);
            year = int.Parse(m.Groups[7].Value, CultureInfo.InvariantCulture);
        }
        else return false;

        if (month == 0 || hour > 23 || minute > 59 || second > 59 || day < 1 || day > DateTime.DaysInMonth(Math.Max(year, 1), month))
            return false;
        utc = new DateTime(Math.Max(year, 1), month, day, hour, minute, second, DateTimeKind.Utc);
        return true;

        static bool IsDay(string s, string[] names) => Array.IndexOf(names, s.ToLowerInvariant()) >= 0;
        static int MonthOf(string s) => Array.IndexOf(Months, s.ToLowerInvariant()) + 1;
        static (int, int, int) Clock(Match m, int g) => (
            int.Parse(m.Groups[g].Value, CultureInfo.InvariantCulture),
            int.Parse(m.Groups[g + 1].Value, CultureInfo.InvariantCulture),
            int.Parse(m.Groups[g + 2].Value, CultureInfo.InvariantCulture));
    }
}
