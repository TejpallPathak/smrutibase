// Ported from PocketBase's tools/filesystem (filesystem.go, file.go; MIT License, Copyright (c) 2022 - present, Gani
// Georgiev).
using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using SmrutiBase.Blob;
using SmrutiBase.GoHttp;
using SmrutiBase.MimeTypes;
using SmrutiBase.S3;

namespace SmrutiBase;

/// <summary>filesystem.FileReader: something a file's bytes can be read from, from the start, each time it is opened.</summary>
internal abstract class FileReader
{
    /// <summary>Open: a seekable stream at the start; Go's error when it can't be opened.</summary>
    public abstract Task<Stream> OpenAsync(CancellationToken ct = default);

    public Stream Open() => OpenAsync().GetAwaiter().GetResult();
}

/// <summary>filesystem.BytesReader.</summary>
internal sealed class BytesFileReader(byte[] bytes) : FileReader
{
    public byte[] Bytes { get; set; } = bytes;

    public override Task<Stream> OpenAsync(CancellationToken ct = default) => Task.FromResult<Stream>(new MemoryStream(Bytes, writable: false));
}

/// <summary>filesystem.PathReader: the file at <see cref="Path"/>, opened with os.Open.</summary>
internal sealed class PathFileReader(string path) : FileReader
{
    public string Path { get; set; } = path;

    public override Task<Stream> OpenAsync(CancellationToken ct = default) => Task.FromResult(GoOs.Open(Path));
}

/// <summary>Go's multipart.FileHeader: an uploaded file (its content) or one a script describes (no content).</summary>
internal sealed class GoFileHeader
{
    public GoFileHeader(IFormFile? content, string filename, long size)
    {
        Content = content;
        Filename = filename;
        Size = size;
        if (content is not null)
        {
            Header = new(StringComparer.Ordinal);
            foreach (var (k, v) in content.Headers) Header[GoHeader.CanonicalKey(k)] = [.. v.Select(x => x ?? "")];
        }
    }

    public IFormFile? Content { get; }

    public string Filename { get; set; }

    /// <summary>textproto.MIMEHeader: canonical keys to values (an upload's part header), or null (Go's nil map).</summary>
    public Dictionary<string, List<string>>? Header { get; set; }

    public long Size { get; set; }

    /// <summary>FileHeader.Open: the uploaded content, or os.Open of its (empty) temporary file name.</summary>
    public Stream Open() => Content?.OpenReadStream() ?? GoOs.Open("");
}

/// <summary>filesystem.MultipartReader.</summary>
internal sealed class MultipartFileReader(GoFileHeader header) : FileReader
{
    public GoFileHeader Header { get; set; } = header;

    public override Task<Stream> OpenAsync(CancellationToken ct = default) => Task.FromResult(Header.Open());
}

/// <summary>filesystem's openFuncAsReader: a function that opens the bytes (a stored file to upload again).</summary>
internal sealed class OpenFuncFileReader(Func<CancellationToken, Task<Stream>> open) : FileReader
{
    public override Task<Stream> OpenAsync(CancellationToken ct = default) => open(ct);
}

/// <summary>filesystem.DeleteEvent.</summary>
internal sealed class FilesystemDeleteEvent : HookEvent
{
    public required Filesystem Filesystem { get; init; }
    public required string FileKey { get; set; }
}

/// <summary>filesystem.NewWriterEvent: <see cref="Writer"/> is set once the handlers' chain reaches the default action.</summary>
internal sealed class FilesystemNewWriterEvent : HookEvent
{
    public required Filesystem Filesystem { get; init; }
    public required string FileKey { get; set; }
    public BlobWriterOptions? Options { get; set; }
    public BlobWriter? Writer { get; set; }
}

/// <summary>
/// PocketBase's filesystem.System: a bucket (the local folder or S3) with the calls PocketBase makes on it: uploads that
/// keep the detected type and the original name, prefix deletes, serving with PocketBase's headers and thumbnails.
/// </summary>
internal sealed partial class Filesystem
{
    public const string MetadataOriginalName = "original-filename";

    private readonly BlobBucket _bucket;
    private Hook<FilesystemDeleteEvent>? _onDelete;
    private Hook<FilesystemNewWriterEvent>? _onNewWriter;

    private Filesystem(IBlobDriver drv)
    {
        _bucket = new BlobBucket(drv);
        Driver = drv;
    }

    internal IBlobDriver Driver { get; }

    /// <summary>The context of the calls (SetContext); a cancelled one fails them.</summary>
    public CancellationToken Context { get; set; }

    /// <summary>filesystem.NewS3.</summary>
    public static Filesystem NewS3(string bucket, string region, string endpoint, string accessKey, string secretKey, bool forcePathStyle) =>
        new(S3BlobDriver.New(new S3Config(bucket, region, endpoint, accessKey, secretKey, forcePathStyle)));

    /// <summary>filesystem.NewLocal: the folder is made when missing; temporary files are written beside their targets.</summary>
    public static Filesystem NewLocal(string dirPath)
    {
        GoOs.MkdirAll(dirPath, 0x1FF);
        return new(FileBlobDriver.New(dirPath, new FileBlobOptions { NoTempDir = true }));
    }

    /// <summary>Close: unbinds the hooks, then closes the bucket (ErrClosed the second time).</summary>
    public void Close()
    {
        _onNewWriter?.UnbindAll();
        _onNewWriter = null;
        _onDelete?.UnbindAll();
        _onDelete = null;
        _bucket.Close();
    }

    public Hook<FilesystemNewWriterEvent> OnNewWriter() => _onNewWriter ??= new Hook<FilesystemNewWriterEvent>();

    public Hook<FilesystemDeleteEvent> OnDelete() => _onDelete ??= new Hook<FilesystemDeleteEvent>();

    public Task<bool> ExistsAsync(string fileKey) => _bucket.ExistsAsync(fileKey, Context);

    public Task<BlobAttributes> AttributesAsync(string fileKey) => _bucket.AttributesAsync(fileKey, Context);

    public Task<BlobReader> GetReaderAsync(string fileKey) => _bucket.NewReaderAsync(fileKey, Context);

    /// <summary>GetReuploadableFile: the stored file as a new upload (its original name from the metadata), read when uploaded.</summary>
    public async Task<FileUpload> GetReuploadableFileAsync(string fileKey, bool preserveName)
    {
        var attrs = await AttributesAsync(fileKey);
        var name = GoPathBase(fileKey);
        var originalName = attrs.Metadata?.GetValueOrDefault(MetadataOriginalName) ?? "";
        if (originalName.Length == 0) originalName = name;
        var reader = new OpenFuncFileReader(async _ => await GetReaderAsync(fileKey));
        var file = new FileUpload(reader, "", originalName, attrs.Size);
        file.Name = preserveName ? name : await NormalizeNameAsync(reader, originalName);
        return file;
    }

    public Task CopyAsync(string srcKey, string dstKey) => _bucket.CopyAsync(dstKey, srcKey, Context);

    /// <summary>List: every object under <paramref name="prefix"/>.</summary>
    public async Task<List<BlobListObject>> ListAsync(string prefix)
    {
        var files = new List<BlobListObject>();
        var iter = _bucket.List(prefix);
        while (await iter.NextAsync(Context) is { } obj) files.Add(obj);
        return files;
    }

    /// <summary>Upload: <paramref name="content"/> with its detected type.</summary>
    public async Task UploadAsync(byte[] content, string fileKey)
    {
        var opts = new BlobWriterOptions { ContentType = MimeDetector.Detect(content).Mime };
        var w = await NewWriterAsync(fileKey, opts);
        try
        {
            await w.WriteAsync(content, Context);
        }
        catch (GoNetError e)
        {
            try
            {
                await w.CloseAsync();
            }
            catch (GoNetError ce)
            {
                throw new GoJoinError(e, ce);
            }
            throw;
        }
        await w.CloseAsync();
    }

    /// <summary>UploadFile: the file's bytes with their detected type and the original name (first 255 bytes) as metadata.</summary>
    public async Task UploadFileAsync(FileUpload file, string fileKey)
    {
        await using var f = await file.Reader.OpenAsync(Context);
        await UploadStreamAsync(f, file.OriginalName, fileKey);
    }

    /// <summary>UploadMultipart: as UploadFile, from a multipart file header.</summary>
    public async Task UploadMultipartAsync(GoFileHeader fh, string fileKey)
    {
        await using var f = fh.Open();
        await UploadStreamAsync(f, fh.Filename, fileKey);
    }

    private async Task UploadStreamAsync(Stream f, string originalName, string fileKey)
    {
        MimeType mt;
        try
        {
            mt = await MimeDetector.DetectAsync(f, Context);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw GoOs.Errno(e);
        }
        try
        {
            f.Seek(0, SeekOrigin.Begin);
        }
        catch (Exception e) when (e is IOException or NotSupportedException or GoNetError)
        {
            throw new GoWrapError("failed to rewind: ", e as GoNetError ?? GoOs.Errno(e));
        }
        var opts = new BlobWriterOptions
        {
            ContentType = mt.Mime,
            Metadata = new Dictionary<string, string>(StringComparer.Ordinal) { [MetadataOriginalName] = CutUtf8(originalName, 255) },
        };
        var w = await NewWriterAsync(fileKey, opts);
        try
        {
            await w.ReadFromAsync(f, Context);
        }
        catch (Exception)
        {
            try { await w.CloseAsync(); }
            catch (GoNetError) { /* the copy's error is the one returned */ }
            throw;
        }
        await w.CloseAsync();
    }

    // Go's s[:255] on the UTF-8 bytes: a cut character is kept as its bytes (invalid UTF-8, refused later as metadata).
    private static string CutUtf8(string s, int max)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(s);
        return bytes.Length <= max ? s : System.Text.Encoding.UTF8.GetString(bytes, 0, max);
    }

    /// <summary>NewWriter: through the OnNewWriter handlers when there are any.</summary>
    public async Task<BlobWriter> NewWriterAsync(string fileKey, BlobWriterOptions? opts)
    {
        if (_onNewWriter is null) return await _bucket.NewWriterAsync(fileKey, opts, Context);
        var e = new FilesystemNewWriterEvent { Filesystem = this, FileKey = fileKey, Options = opts };
        await _onNewWriter.Trigger(e, async ev => ev.Writer = await ev.Filesystem._bucket.NewWriterAsync(ev.FileKey, ev.Options, ev.Filesystem.Context));
        return e.Writer!;
    }

    /// <summary>Delete: through the OnDelete handlers when there are any.</summary>
    public Task DeleteAsync(string fileKey)
    {
        if (_onDelete is null) return _bucket.DeleteAsync(fileKey, Context);
        var e = new FilesystemDeleteEvent { Filesystem = this, FileKey = fileKey };
        return _onDelete.Trigger(e, ev => ev.Filesystem._bucket.DeleteAsync(ev.FileKey, ev.Filesystem.Context));
    }

    /// <summary>
    /// DeletePrefix: deletes every object under <paramref name="prefix"/> while listing it; for a prefix ending in "/",
    /// then the folders that held them, deepest first (their errors ignored). Returns the failures.
    /// </summary>
    public async Task<List<GoNetError>> DeletePrefixAsync(string prefix)
    {
        var failed = new List<GoNetError>();
        if (prefix.Length == 0)
        {
            failed.Add(new GoNetError("prefix mustn't be empty"));
            return failed;
        }
        var dirs = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var isPrefixDir = prefix.EndsWith('/');
        if (isPrefixDir && seen.Add(prefix.TrimEnd('/'))) dirs.Add(prefix.TrimEnd('/'));
        var iter = _bucket.List(prefix);
        while (true)
        {
            BlobListObject? obj;
            try
            {
                obj = await iter.NextAsync(Context);
            }
            catch (GoNetError e)
            {
                failed.Add(e);
                break;
            }
            if (obj is null) break;
            try
            {
                await DeleteAsync(obj.Key);
                if (isPrefixDir)
                {
                    var slash = obj.Key.LastIndexOf('/');
                    if (slash > -1 && seen.Add(obj.Key[..slash])) dirs.Add(obj.Key[..slash]);
                }
            }
            catch (GoNetError e)
            {
                failed.Add(e);
            }
            catch (Exception e) when (e is not (OperationCanceledException or GoPanicException))
            {
                failed.Add(new GoNetError(GoStr.FromText(e.Message))); // an OnDelete handler's error
            }
        }
        // sort.SliceStable by the number of "/"-separated parts, deepest first (map order before it, so ties in any order).
        var sorted = dirs.Select((d, i) => (d, i)).OrderByDescending(x => x.d.Split('/').Length).ThenBy(x => x.i).Select(x => x.d);
        foreach (var d in sorted)
        {
            if (d.Length == 0) continue;
            try { await DeleteAsync(d); }
            catch (Exception e) when (e is not (OperationCanceledException or GoPanicException)) { /* the folders go only if empty; their errors are ignored */ }
        }
        return failed;
    }

    /// <summary>IsEmptyDir: true only when listing "dir/" ends without an object (a listing error is "not empty").</summary>
    public async Task<bool> IsEmptyDirAsync(string dir)
    {
        if (dir.Length > 0 && !dir.EndsWith('/')) dir += "/";
        try
        {
            return await _bucket.List(dir).NextAsync(Context) is null;
        }
        catch (GoNetError)
        {
            return false;
        }
    }

    // ------------------------------------------------------------------ serving

    /// <summary>Served inline unless ?download is true (PocketBase's inlineServeContentTypes).</summary>
    internal static readonly HashSet<string> InlineServeContentTypes = new(StringComparer.Ordinal)
    {
        "image/png", "image/jpg", "image/jpeg", "image/jxl", "image/gif", "image/webp", "image/x-icon", "image/bmp",
        "video/webm", "video/mp4", "video/3gpp", "video/quicktime", "video/x-ms-wmv",
        "audio/basic", "audio/aiff", "audio/mpeg", "audio/midi", "audio/mp3", "audio/wave",
        "audio/wav", "audio/x-wav", "audio/x-mpeg", "audio/x-m4a", "audio/aac",
        "application/pdf", "application/x-pdf",
    };

    /// <summary>Types sent by extension instead of the stored one (manualExtensionContentTypes; filepath.Ext is case-sensitive).</summary>
    internal static readonly Dictionary<string, string> ManualExtensionContentTypes = new(StringComparer.Ordinal)
    {
        [".svg"] = "image/svg+xml",
        [".css"] = "text/css",
        [".js"] = "text/javascript",
        [".mjs"] = "text/javascript",
        [".xlsx"] = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        [".docx"] = "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        [".pptx"] = "application/vnd.openxmlformats-officedocument.presentationml.presentation",
    };

    /// <summary>
    /// Serve: the file at <paramref name="fileKey"/> with PocketBase's headers (each only if the response doesn't have it
    /// yet), then Go's http.ServeContent. <paramref name="realContentType"/> replaces the stored type when given.
    /// </summary>
    public async Task ServeAsync(HttpContext ctx, string fileKey, string name, Func<BlobReader, Task<string>>? realContentType = null)
    {
        var br = await GetReaderAsync(fileKey);
        await using var _ = br;
        var raw = Req.First(ctx.Request.Query["download"]);
        var forceAttachment = raw.Length > 0 && raw is "1" or "t" or "T" or "TRUE" or "true" or "True";
        var real = realContentType is null ? br.ContentType : await realContentType(br);
        var disposition = !forceAttachment && InlineServeContentTypes.Contains(real) ? "inline" : "attachment";
        var extContentType = ManualExtensionContentTypes.TryGetValue(GoFilepath.Ext(fileKey), out var ct) ? ct : real;
        var h = ctx.Response.Headers;
        SetIfMissing(h, "Content-Disposition", disposition + "; filename=" + Mail.GoMime.Quote(name));
        SetIfMissing(h, "Content-Type", extContentType);
        SetIfMissing(h, "Content-Security-Policy", "default-src 'none'; media-src 'self'; style-src 'unsafe-inline'; sandbox");
        SetIfMissing(h, "Cache-Control", "max-age=2592000, stale-while-revalidate=86400");
        await ServeContent.ServeAsync(ctx, br, br.ModTime);
    }

    private static void SetIfMissing(IHeaderDictionary h, string key, string value)
    {
        if (!h.ContainsKey(key)) h[key] = value;
    }

    // ------------------------------------------------------------------ thumbs

    [GeneratedRegex(@"^([0-9]+)x([0-9]+)(t|b|f)?\z")]
    private static partial Regex ThumbSizeRegex();

    /// <summary>CreateThumb: the thumb of the image at <paramref name="originalKey"/>, stored at <paramref name="thumbKey"/>.</summary>
    public async Task CreateThumbAsync(string originalKey, string thumbKey, string thumbSize)
    {
        var m = ThumbSizeRegex().Match(thumbSize);
        if (!m.Success) throw new GoNetError("thumb size must be in WxH, WxHt, WxHb or WxHf format");
        // strconv.Atoi with the error ignored: a number past int64 reads as 0.
        int.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var width);
        int.TryParse(m.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var height);
        if (width == 0 && height == 0) throw new GoNetError("thumb width and height cannot be zero at the same time");

        byte[] bytes;
        string originalContentType;
        var r = await GetReaderAsync(originalKey);
        await using (r)
        {
            originalContentType = r.ContentType;
            // image.DecodeConfig reads the header first (through a bufio.Reader: what it needs, 4 KB at a time), then the
            // reader is rewound and the image read from the start, so on S3 the original is fetched twice, as in PocketBase
            try
            {
                var header = new HeaderStream(r);
                await header.FillAsync(Context);
                Thumbs.CheckConfig(header);
            }
            catch (Exception e) when (e is not (OperationCanceledException or GoNetError))
            {
                throw new GoNetError(GoStr.FromText(e.Message));
            }
            try
            {
                r.Seek(0, SeekOrigin.Begin);
            }
            catch (GoNetError e)
            {
                throw new GoWrapError("failed to rewind reader after config decode: ", e);
            }
            using var buffer = new MemoryStream();
            await r.CopyToAsync(buffer, Context);
            bytes = buffer.ToArray();
        }
        byte[] encoded;
        string thumbType;
        try
        {
            (encoded, thumbType) = Thumbs.Render(bytes, width, height, m.Groups[3].Value, originalContentType);
        }
        catch (Exception e) when (e is not (OperationCanceledException or GoNetError))
        {
            // a decoder failure of any kind is an error, as Go's decoders return one
            throw new GoNetError(GoStr.FromText(e.Message));
        }
        var w = await NewWriterAsync(thumbKey, new BlobWriterOptions { ContentType = thumbType });
        try
        {
            await w.WriteAsync(encoded, Context);
        }
        catch (GoNetError)
        {
            try { await w.CloseAsync(); }
            catch (GoNetError) { }
            throw;
        }
        await w.CloseAsync();
    }

    /// <summary>
    /// The bytes a header decoder reads, as a seekable stream over a reader that is read only as far as needed (Go's
    /// bufio.Reader in front of image.DecodeConfig): 4 KB first, then 4 KB more whenever the decoder reads past them.
    /// </summary>
    private sealed class HeaderStream(Stream source) : Stream
    {
        private const int Chunk = 4096;
        private readonly MemoryStream _buffered = new();
        private bool _eof;
        private long _position;

        public async Task FillAsync(CancellationToken ct)
        {
            var chunk = new byte[Chunk];
            var n = await source.ReadAtLeastAsync(chunk, 1, throwOnEndOfStream: false, ct);
            if (n == 0) _eof = true;
            else _buffered.Write(chunk, 0, n);
        }

        private void Fill(long upTo)
        {
            var chunk = new byte[Chunk];
            while (!_eof && _buffered.Length < upTo)
            {
                var n = source.Read(chunk, 0, chunk.Length);
                if (n == 0) _eof = true;
                else
                {
                    _buffered.Position = _buffered.Length;
                    _buffered.Write(chunk, 0, n);
                }
            }
        }

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;

        public override long Length
        {
            get
            {
                Fill(long.MaxValue);
                return _buffered.Length;
            }
        }

        public override long Position { get => _position; set => _position = value; }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (count == 0) return 0;
            Fill(_position + count);
            if (_position >= _buffered.Length) return 0;
            var n = (int)Math.Min(count, _buffered.Length - _position);
            Array.Copy(_buffered.GetBuffer(), _position, buffer, offset, n);
            _position += n;
            return n;
        }

        public override long Seek(long offset, SeekOrigin origin) => _position = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => _position + offset,
            _ => Length + offset,
        };

        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    // ------------------------------------------------------------------ names

    /// <summary>path.Base of a storage key ("/"-separated).</summary>
    internal static string GoPathBase(string p)
    {
        if (p.Length == 0) return ".";
        p = p.TrimEnd('/');
        if (p.Length == 0) return "/";
        var i = p.LastIndexOf('/');
        return i >= 0 ? p[(i + 1)..] : p;
    }

    /// <summary>normalizeName: the stored name, with the extension detected from the bytes when the name has none.</summary>
    internal static async Task<string> NormalizeNameAsync(FileReader fr, string name)
    {
        var ext = "";
        if (FileStorage.NeedsDetectedExtension(name))
        {
            try
            {
                await using var r = await fr.OpenAsync();
                ext = (await MimeDetector.DetectAsync(r)).Extension;
            }
            catch (Exception e) when (e is GoNetError or IOException or UnauthorizedAccessException)
            {
                // detectExtension's error is ignored: no extension.
            }
        }
        return FileStorage.NormalizeName(name, ext);
    }
}
