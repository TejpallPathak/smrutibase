// Ported from PocketBase's tools/filesystem/internal/fileblob (fileblob.go, attrs.go; MIT License, Copyright (c)
// 2022 - present, Gani Georgiev), itself trimmed from gocloud.dev/blob/fileblob (Apache License 2.0, Copyright 2018 The
// Go Cloud Development Kit Authors).
using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using SmrutiBase.GoHttp;
using SmrutiBase.OAuth2;

namespace SmrutiBase.Blob;

/// <summary>fileblob.Options.</summary>
internal sealed class FileBlobOptions
{
    /// <summary>MetadataDontWrite: no .attrs files (PocketBase never sets it).</summary>
    public bool MetadataDontWrite { get; init; }

    /// <summary>Make the directory when it is missing.</summary>
    public bool CreateDir { get; init; }

    /// <summary>Write the temporary file beside the target instead of in the OS temp folder (PocketBase's NewLocal).</summary>
    public bool NoTempDir { get; init; }
}

/// <summary>
/// fileblob's driver: each key is a file under the bucket's folder (escaped for the OS), and its attributes (content
/// type, metadata, MD5) are kept beside it in a "&lt;file&gt;.attrs" JSON file, as PocketBase keeps them. A write goes to
/// a temporary file that is renamed over the target when it closes, so a reader never sees half a file.
/// </summary>
internal sealed class FileBlobDriver : IBlobDriver
{
    internal const string AttrsExt = ".attrs";
    private const int DefaultPageSize = 1000;

    private readonly FileBlobOptions _opts;

    private FileBlobDriver(string dir, FileBlobOptions opts)
    {
        Dir = dir;
        _opts = opts;
    }

    /// <summary>The bucket's folder, absolute and clean.</summary>
    public string Dir { get; }

    /// <summary>fileblob.New: the folder must exist (or be made with <see cref="FileBlobOptions.CreateDir"/>) and be a folder.</summary>
    public static FileBlobDriver New(string dir, FileBlobOptions? opts)
    {
        opts ??= new FileBlobOptions();
        string absdir;
        try
        {
            absdir = GoFilepath.Abs(dir);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new GoNetError("failed to convert " + GoStr.FromText(dir) + " into an absolute path: " + GoOs.Errno(e).GoText);
        }
        if (Directory.Exists(absdir)) return new FileBlobDriver(absdir, opts);
        GoFileInfo info;
        try
        {
            info = GoOs.Stat(absdir);
        }
        catch (GoNetError e) when (opts.CreateDir && GoOs.IsNotExist(e))
        {
            try
            {
                GoOs.MkdirAll(absdir, 0x1FF);
            }
            catch (GoNetError me)
            {
                throw new GoNetError("tried to create directory but failed: " + me.GoText);
            }
            info = GoOs.Stat(absdir);
        }
        if (!info.IsDir) throw new GoNetError(GoStr.FromText(absdir) + " is not a directory");
        return new FileBlobDriver(absdir, opts);
    }

    public void Close() { }

    /// <summary>A missing file is also blob.ErrNotFound.</summary>
    public GoNetError NormalizeError(GoNetError err) => GoOs.IsNotExist(err) ? new GoJoinError(err, new BlobNotFoundError()) : err;

    private bool IsEscapingPath(string path, bool isKey)
    {
        var sep = GoFilepath.Separator.ToString();
        var cleaned = GoFilepath.Clean(path) + sep;
        var root = Dir + sep;
        if (isKey && cleaned == root) return true;
        return Dir != sep && !cleaned.StartsWith(root, StringComparison.Ordinal);
    }

    private string PathOf(string key)
    {
        var path = GoFilepath.Join(Dir, EscapeKey(key));
        if (IsEscapingPath(path, true)) throw new GoNetError("fileblob: key " + GoStr.Quote(GoStr.FromText(key)) + " escapes bucket root");
        if (path.EndsWith(AttrsExt, StringComparison.Ordinal)) throw new GoNetError("file extension \".attrs\" is reserved");
        return path;
    }

    /// <summary>Whether the key's file has its .attrs (files stored by an older SmrutiBase build have none).</summary>
    internal bool HasAttrs(string key)
    {
        try
        {
            return File.Exists(PathOf(key) + AttrsExt);
        }
        catch (GoNetError)
        {
            return false;
        }
    }

    private (string Path, GoFileInfo Info, XAttrs Attrs) ForKey(string key)
    {
        var (path, info) = StatKey(key);
        return (path, info, GetAttrs(path));
    }

    private (string Path, GoFileInfo Info) StatKey(string key)
    {
        var path = PathOf(key);
        var info = GoOs.Stat(path);
        if (info.IsDir) throw new GoNotExistError("file does not exist");
        return (path, info);
    }

    // The types of files read before. Opening the .attrs for its type took a download longer than all the rest (on Windows
    // the virus scanner looks at each open), and a stored file practically never changes. A type counts as long as its file
    // keeps its time and size; a write or a delete here forgets it.
    private static readonly ConcurrentDictionary<string, (DateTime ModTime, long Size, string ContentType)> s_types = new(StringComparer.Ordinal);
    private const int MaxTypes = 10_000;

    private static string ContentTypeOf(string path, GoFileInfo info)
    {
        if (s_types.TryGetValue(path, out var known) && known.ModTime == info.ModTimeUtc && known.Size == info.Size) return known.ContentType;
        var type = GetAttrs(path).ContentType;
        // (this one may also mean that there is no .attrs, see FileStorage.ContentTypeAsync)
        if (type == "application/octet-stream") return type;
        if (s_types.Count >= MaxTypes) s_types.Clear();
        s_types[path] = (info.ModTimeUtc, info.Size, type);
        return type;
    }

    public Task<BlobListPage> ListPagedAsync(string prefix, string delimiter, int pageSize, string? pageToken, CancellationToken ct)
    {
        pageToken ??= "";
        if (pageSize == 0) pageSize = DefaultPageSize;
        string lastPrefix = "", lastKeyAdded = "";
        var root = Dir;
        var slash = prefix.LastIndexOf('/');
        if (slash > -1) root = GoFilepath.Join(root, prefix[..slash]);
        if (IsEscapingPath(root, false)) throw new GoNetError("fileblob: " + GoStr.Quote(GoStr.FromText(prefix)) + " prefix escapes bucket root");

        var result = new BlobListPage();
        var prefixBytes = Encoding.UTF8.GetByteCount(prefix);
        WalkDir(root, (path, entry) =>
        {
            if (path.EndsWith(AttrsExt, StringComparison.Ordinal)) return Walk.Continue;
            if (path == Dir) return Walk.Continue;
            var prefixLen = Dir.Length;
            if (Dir != "/") prefixLen++;
            var absPath = path;
            var key = UnescapeKey(path[prefixLen..]);
            if (entry.IsDir)
            {
                key += "/";
                if (Encoding.UTF8.GetByteCount(key) > prefixBytes && !key.StartsWith(prefix, StringComparison.Ordinal)) return Walk.SkipDir;
                if (lastPrefix.Length > 0 && key.StartsWith(lastPrefix, StringComparison.Ordinal)) return Walk.SkipDir;
                return Walk.Continue;
            }
            if (!key.StartsWith(prefix, StringComparison.Ordinal)) return Walk.Continue;

            byte[]? md5 = null;
            try
            {
                md5 = GetAttrs(absPath).MD5;
            }
            catch (GoNetError) { }

            var obj = new BlobListObject(key, entry.ModTimeUtc, entry.Size, md5, false);
            if (delimiter.Length > 0)
            {
                var keyWithoutPrefix = key[prefix.Length..];
                var idx = keyWithoutPrefix.IndexOf(delimiter, StringComparison.Ordinal);
                if (idx != -1)
                {
                    var p = prefix + keyWithoutPrefix[..(idx + delimiter.Length)];
                    if (p == lastPrefix) return Walk.Continue;
                    obj = new BlobListObject(p, default, 0, null, true);
                    lastPrefix = p;
                }
            }
            if (pageToken.Length > 0 && GoOs.CompareStrings(obj.Key, pageToken) <= 0) return Walk.Continue;
            if (result.Objects.Count == pageSize && !obj.IsDir)
            {
                result.NextPageToken = result.Objects[pageSize - 1].Key;
                return Walk.Stop;
            }
            result.Objects.Add(obj);
            if (result.Objects.Count > 1 && GoOs.CompareStrings(obj.Key, lastKeyAdded) < 0)
            {
                var i = result.Objects.Count - 1;
                (result.Objects[i - 1], result.Objects[i]) = (result.Objects[i], result.Objects[i - 1]);
                lastKeyAdded = result.Objects[i].Key;
            }
            else lastKeyAdded = obj.Key;
            return Walk.Continue;
        });
        if (result.Objects.Count > pageSize)
        {
            result.Objects.RemoveRange(pageSize, result.Objects.Count - pageSize);
            result.NextPageToken = result.Objects[pageSize - 1].Key;
        }
        return Task.FromResult(result);
    }

    public Task<BlobAttributes> AttributesAsync(string key, CancellationToken ct)
    {
        var (_, info, xa) = ForKey(key);
        return Task.FromResult(new BlobAttributes
        {
            CacheControl = xa.CacheControl, ContentDisposition = xa.ContentDisposition, ContentEncoding = xa.ContentEncoding,
            ContentLanguage = xa.ContentLanguage, ContentType = xa.ContentType, Metadata = xa.Metadata,
            ModTime = info.ModTimeUtc, Size = info.Size, MD5 = xa.MD5,
            ETag = "\"" + UnixNano(info.ModTimeUtc).ToString("x", CultureInfo.InvariantCulture) + "-" +
                info.Size.ToString("x", CultureInfo.InvariantCulture) + "\"",
        });
    }

    public Task<IBlobDriverReader> NewRangeReaderAsync(string key, long offset, long length, CancellationToken ct)
    {
        var (path, info) = StatKey(key);
        var type = ContentTypeOf(path, info);
        var f = GoOs.Open(path);
        if (offset > 0)
        {
            try
            {
                f.Seek(offset, SeekOrigin.Begin);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                f.Dispose();
                throw new GoPathError("seek", path, GoOs.Errno(e));
            }
        }
        IBlobDriverReader r = new Reader(f, path, length, new BlobReaderAttributes(type, info.ModTimeUtc, info.Size));
        return Task.FromResult(r);
    }

    /// <summary>
    /// createTemp: "&lt;path&gt;.&lt;hex nanoseconds&gt;.tmp" (or that name in the OS temp folder), made exclusively,
    /// trying again while the name is taken.
    /// </summary>
    private static (FileStream File, string Name) CreateTemp(string path, bool noTempDir)
    {
        var tries = 0;
        while (true)
        {
            var name = noTempDir ? path : GoFilepath.Join(Path.GetTempPath(), GoFilepath.Base(path));
            name += "." + UnixNano(DateTime.UtcNow).ToString("x", CultureInfo.InvariantCulture) + ".tmp";
            try
            {
                return (GoOs.CreateExclusive(name), name);
            }
            catch (GoNetError e) when (GoOs.IsExist(e))
            {
                if (++tries < 10000) continue;
                throw new GoPathError("createtemp", path + ".*.tmp", new GoNetError("file already exists"));
            }
        }
    }

    public Task<IBlobDriverWriter> NewTypedWriterAsync(string key, string contentType, BlobWriterOptions opts, CancellationToken ct)
    {
        var path = PathOf(key);
        GoOs.MkdirAll(GoFilepath.Dir(path), 0x1FF);
        var (f, name) = CreateTemp(path, _opts.NoTempDir);
        if (_opts.MetadataDontWrite)
        {
            IBlobDriverWriter plain = new Writer(f, name, path, null);
            return Task.FromResult(plain);
        }
        var attrs = new XAttrs
        {
            CacheControl = opts.CacheControl, ContentDisposition = opts.ContentDisposition, ContentEncoding = opts.ContentEncoding,
            ContentLanguage = opts.ContentLanguage, ContentType = contentType,
            Metadata = opts.Metadata is { Count: > 0 } ? opts.Metadata : null,
        };
        IBlobDriverWriter w = new Writer(f, name, path, attrs);
        return Task.FromResult(w);
    }

    public async Task CopyAsync(string dstKey, string srcKey, CancellationToken ct)
    {
        var (srcPath, _, xa) = ForKey(srcKey);
        using var f = GoOs.Open(srcPath);
        var wopts = new BlobWriterOptions
        {
            CacheControl = xa.CacheControl, ContentDisposition = xa.ContentDisposition, ContentEncoding = xa.ContentEncoding,
            ContentLanguage = xa.ContentLanguage, Metadata = xa.Metadata,
        };
        var w = await NewTypedWriterAsync(dstKey, xa.ContentType, wopts, ct);
        var buf = new byte[32 * 1024];
        try
        {
            while (true)
            {
                var n = GoOs.Read(f, srcPath, buf);
                if (n == 0) break;
                await w.WriteAsync(buf.AsMemory(0, n), ct);
            }
        }
        catch (Exception)
        {
            try { await w.CloseAsync(cancelled: true); }
            catch (GoNetError) { /* the copy's error is the one returned */ }
            throw;
        }
        await w.CloseAsync(cancelled: false);
    }

    public Task DeleteAsync(string key, CancellationToken ct)
    {
        var path = PathOf(key);
        s_types.TryRemove(path, out _);
        GoOs.RemovePath(path);
        try
        {
            GoOs.RemovePath(path + AttrsExt);
        }
        catch (GoNetError e) when (GoOs.IsNotExist(e)) { }
        return Task.CompletedTask;
    }

    private static long UnixNano(DateTime utc) => (utc.Ticks - DateTime.UnixEpoch.Ticks) * 100;

    // ------------------------------------------------------------------ the walk

    private enum Walk { Continue, SkipDir, Stop }

    private sealed record WalkEntry(string Name, bool IsDir, long Size, DateTime ModTimeUtc);

    /// <summary>
    /// filepath.WalkDir as the listing uses it: the root, then each folder's entries in Go's name order, depth first;
    /// unreadable entries are passed over (the listing ignores their errors). Iterative, so deep trees can't overflow
    /// the stack.
    /// </summary>
    private static void WalkDir(string root, Func<string, WalkEntry, Walk> fn)
    {
        WalkEntry rootEntry;
        try
        {
            var attrs = File.GetAttributes(root);
            rootEntry = Entry(GoFilepath.Base(root), root, attrs);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return; // fn(root, nil, err) returns nil for an error
        }
        var r = fn(root, rootEntry);
        if (r != Walk.Continue || !rootEntry.IsDir) return;
        var stack = new Stack<(string Dir, IEnumerator<WalkEntry> Entries)>();
        stack.Push((root, ReadDir(root).GetEnumerator()));
        while (stack.Count > 0)
        {
            var (dir, entries) = stack.Peek();
            if (!entries.MoveNext())
            {
                stack.Pop();
                continue;
            }
            var e = entries.Current;
            var path = GoFilepath.Join(dir, e.Name);
            r = fn(path, e);
            if (r == Walk.Stop) return;
            if (r == Walk.SkipDir)
            {
                if (!e.IsDir) stack.Pop(); // a file's SkipDir skips the rest of its folder
                continue;
            }
            if (e.IsDir) stack.Push((path, ReadDir(path).GetEnumerator()));
        }
    }

    // os.ReadDir: the entries sorted by name in Go's byte order; a folder that can't be read gives none.
    private static List<WalkEntry> ReadDir(string dir)
    {
        var list = new List<WalkEntry>();
        try
        {
            foreach (var fsi in new DirectoryInfo(dir).EnumerateFileSystemInfos())
                list.Add(Entry(fsi.Name, fsi.FullName, fsi.Attributes, fsi));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        list.Sort((a, b) => GoOs.CompareStrings(a.Name, b.Name));
        return list;
    }

    // A symbolic link is not a folder to WalkDir (its type comes from Lstat).
    private static WalkEntry Entry(string name, string path, FileAttributes attrs, FileSystemInfo? fsi = null)
    {
        var isDir = (attrs & FileAttributes.Directory) != 0 && (attrs & FileAttributes.ReparsePoint) == 0;
        if (isDir) return new WalkEntry(name, true, 0, default);
        long size = 0;
        DateTime mod = default;
        try
        {
            fsi ??= new FileInfo(path);
            if (fsi is FileInfo fi && (attrs & FileAttributes.Directory) == 0) size = fi.Length;
            mod = fsi.LastWriteTimeUtc;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return new WalkEntry(name, false, size, mod);
    }

    // ------------------------------------------------------------------ keys

    /// <summary>
    /// escapeKey: control characters, the OS separator if it isn't '/', "../", "//", a trailing '/' and, on Windows,
    /// the characters it doesn't allow in names become "__0x&lt;hex&gt;__"; '/' becomes the OS separator.
    /// </summary>
    internal static string EscapeKey(string s)
    {
        var windows = OperatingSystem.IsWindows();
        s = BlobHex.Escape(s, (r, i) =>
        {
            var c = r[i];
            if (c < 32) return true;
            if (windows && c == '\\') return true;
            if (i > 1 && c == '/' && r[i - 1] == '.' && r[i - 2] == '.') return true;
            if (i > 0 && c == '/' && r[i - 1] == '/') return true;
            if (c == '/' && i == r.Length - 1) return true;
            return windows && c is '>' or '<' or ':' or '"' or '|' or '?' or '*';
        });
        if (windows) s = s.Replace('/', '\\');
        return s;
    }

    internal static string UnescapeKey(string s)
    {
        if (OperatingSystem.IsWindows()) s = s.Replace('\\', '/');
        return BlobHex.Unescape(s);
    }

    // ------------------------------------------------------------------ attributes

    /// <summary>fileblob's xattrs, stored as JSON in "&lt;file&gt;.attrs".</summary>
    internal sealed class XAttrs
    {
        public string CacheControl { get; init; } = "";
        public string ContentDisposition { get; init; } = "";
        public string ContentEncoding { get; init; } = "";
        public string ContentLanguage { get; init; } = "";
        public string ContentType { get; init; } = "";
        public Dictionary<string, string>? Metadata { get; init; }
        public byte[]? MD5 { get; set; }

        /// <summary>json.Marshal (v2) of the struct: its fields in order, a nil map as {}, a nil MD5 as "".</summary>
        public string ToJson()
        {
            var sb = new StringBuilder(256);
            sb.Append("{\"user.cache_control\":").Append(GoJson.QuoteV2(CacheControl))
              .Append(",\"user.content_disposition\":").Append(GoJson.QuoteV2(ContentDisposition))
              .Append(",\"user.content_encoding\":").Append(GoJson.QuoteV2(ContentEncoding))
              .Append(",\"user.content_language\":").Append(GoJson.QuoteV2(ContentLanguage))
              .Append(",\"user.content_type\":").Append(GoJson.QuoteV2(ContentType))
              .Append(",\"user.metadata\":{");
            if (Metadata is not null)
            {
                var first = true;
                foreach (var k in Metadata.Keys.Order(GoOs.StringOrder))
                {
                    if (!first) sb.Append(',');
                    first = false;
                    sb.Append(GoJson.QuoteV2(k)).Append(':').Append(GoJson.QuoteV2(Metadata[k]));
                }
            }
            sb.Append("},\"md5\":\"").Append(MD5 is null ? "" : Convert.ToBase64String(MD5)).Append("\"}");
            return sb.ToString();
        }

        private static readonly GoShape Shape = GoShape.Struct("fileblob.xattrs",
            ("user.cache_control", GoShape.String), ("user.content_disposition", GoShape.String), ("user.content_encoding", GoShape.String),
            ("user.content_language", GoShape.String), ("user.content_type", GoShape.String), ("user.metadata", GoShape.Map(GoShape.String)),
            ("md5", GoShape.Custom("[]uint8", v =>
            {
                if (v.ValueKind == JsonValueKind.Null) return null;
                if (v.ValueKind != JsonValueKind.String) return "";
                var text = v.GetString()!;
                try { GoBase64.Std.Decode(text); }
                catch (GoBase64Exception e) { return e.Message; }
                var line = text.AsSpan().IndexOfAny('\r', '\n'); // Go's base64 skips them, its JSON doesn't
                return line < 0 ? null : $"illegal character '{(text[line] == '\r' ? "\\r" : "\\n")}' at offset {line}";
            })));

        /// <summary>json.Unmarshal (v2) of a side file, with Go's errors.</summary>
        public static XAttrs Parse(byte[] json)
        {
            if (GoJsonText.FirstError(json, whole: true) is { } broken) throw new GoNetError(GoStr.FromText(Shape.FirstError(broken, exactNames: true)));
            using var doc = Json.Parse(json);
            var root = doc.RootElement;
            if (Shape.Check(root, exactNames: true) is { } error) throw new GoNetError(GoStr.FromText(error));
            if (root.ValueKind != JsonValueKind.Object) return new XAttrs(); // null
            string Str(string name) => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
            Dictionary<string, string>? md = null;
            if (root.TryGetProperty("user.metadata", out var m) && m.ValueKind == JsonValueKind.Object)
            {
                md = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var p in m.EnumerateObject()) md[p.Name] = p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString()! : "";
            }
            byte[]? md5 = null;
            if (root.TryGetProperty("md5", out var h) && h.ValueKind == JsonValueKind.String)
            {
                var text = h.GetString()!;
                md5 = text.Length == 0 ? [] : GoBase64.Std.Decode(text);
            }
            return new XAttrs
            {
                CacheControl = Str("user.cache_control"), ContentDisposition = Str("user.content_disposition"),
                ContentEncoding = Str("user.content_encoding"), ContentLanguage = Str("user.content_language"),
                ContentType = Str("user.content_type"), Metadata = md, MD5 = md5,
            };
        }
    }

    /// <summary>getAttrs: the file's .attrs, or a content type of application/octet-stream when it has none.</summary>
    internal static XAttrs GetAttrs(string path)
    {
        var name = path + AttrsExt;
        byte[] data;
        try
        {
            data = File.ReadAllBytes(name);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            var err = GoOs.Errno(e);
            if (GoOs.IsNotExist(err)) return new XAttrs { ContentType = "application/octet-stream" };
            throw new GoPathError("open", name, err);
        }
        return XAttrs.Parse(data);
    }

    /// <summary>setAttrs: writes "&lt;path&gt;.attrs" (removed again if the write fails).</summary>
    internal static void SetAttrs(string path, XAttrs xa)
    {
        var name = path + AttrsExt;
        using var f = GoOs.Create(name);
        try
        {
            f.Write(Encoding.UTF8.GetBytes(xa.ToJson()));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            f.Dispose();
            try { File.Delete(name); } catch (IOException) { }
            throw new GoPathError("write", name, GoOs.Errno(e));
        }
    }

    // ------------------------------------------------------------------ reader and writer

    private sealed class Reader(Stream f, string path, long length, BlobReaderAttributes attrs) : IBlobDriverReader
    {
        private readonly bool _limited = length >= 0;
        private long _left = length; // io.LimitReader when length >= 0
        private bool _closed;

        public BlobReaderAttributes Attributes => attrs;

        public ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct)
        {
            // the *os.File after Close: "read <path>: file already closed"
            if (_closed) throw new GoPathError("read", path, GoOs.ErrClosed());
            if (_limited)
            {
                if (_left <= 0) return ValueTask.FromResult(0);
                if (buffer.Length > _left) buffer = buffer[..(int)_left];
            }
            var n = GoOs.Read(f, path, buffer.Span);
            if (_limited) _left -= n;
            return ValueTask.FromResult(n);
        }

        // os.File.Close: "close <path>: file already closed" the second time
        public void Dispose()
        {
            if (_closed) throw new GoPathError("close", path, GoOs.ErrClosed());
            _closed = true;
            f.Dispose();
        }
    }

    /// <summary>
    /// writerWithSidecar (or the plain writer when <paramref name="attrs"/> is null): writes the temporary file and its
    /// MD5; closing writes the .attrs and renames the temporary file over the target. A cancelled close leaves nothing.
    /// </summary>
    private sealed class Writer(FileStream f, string tempName, string path, XAttrs? attrs) : IBlobDriverWriter
    {
        private readonly Md5 _md5 = new();
        private bool _closed;

        public ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
        {
            // the temporary *os.File after Close: "write <temp>: file already closed"
            if (_closed) throw new GoPathError("write", tempName, GoOs.ErrClosed());
            try
            {
                f.Write(data.Span);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                throw new GoPathError("write", tempName, GoOs.Errno(e));
            }
            if (attrs is not null) _md5.Append(data.Span);
            return ValueTask.CompletedTask;
        }

        public Task CloseAsync(bool cancelled)
        {
            // writerWithSidecar.Close returns the file's Close error first: "close <temp>: file already closed"
            if (_closed) throw new GoPathError("close", tempName, GoOs.ErrClosed());
            _closed = true;
            try
            {
                f.Dispose();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                throw new GoPathError("close", tempName, GoOs.Errno(e));
            }
            try
            {
                if (cancelled) throw new GoNetError("context canceled");
                s_types.TryRemove(path, out _);
                if (attrs is not null)
                {
                    attrs.MD5 = _md5.Finish();
                    SetAttrs(path, attrs);
                }
                try
                {
                    GoOs.RenamePath(tempName, path);
                }
                catch (GoNetError)
                {
                    if (attrs is not null)
                    {
                        try { File.Delete(path + AttrsExt); } catch (IOException) { }
                    }
                    throw;
                }
            }
            finally
            {
                try { File.Delete(tempName); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
            return Task.CompletedTask;
        }
    }
}
