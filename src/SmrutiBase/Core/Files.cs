using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using SmrutiBase.Blob;
using SmrutiBase.GoHttp;
using SmrutiBase.MimeTypes;

namespace SmrutiBase;

/// <summary>
/// Record files: storage/{collectionId}/{recordId}/{name}, thumbnails in thumbs_{name}/, the stored upload names and
/// GET/HEAD /api/files/... - each a port of PocketBase's filesystem and file API code.
/// </summary>
internal sealed partial class FileStorage(string root, SettingsStore settings)
{
    /// <summary>
    /// A backup's watchers on the local storage (PocketBase's onFilesystemDelete and onFilesystemNewWriter), set only
    /// while it makes the zip: each is called with a file's storage key, before the file is deleted or before a new one
    /// is written.
    /// </summary>
    internal volatile Action<string>? BeforeDelete, BeforeWrite;

    /// <summary>Record files that couldn't be stored or deleted; the records API answers with its generic 400.</summary>
    internal sealed class StoreException(string message, Exception? inner = null) : Exception(message, inner)
    {
        /// <summary>The names a delete couldn't remove.</summary>
        public List<string> FailedNames { get; init; } = [];
    }

    // ---------------------------------------------------------------- upload names

    private const string RandomAlphabet = "abcdefghijklmnopqrstuvwxyz0123456789";

    // Go's \w is ASCII only, so the class is spelled out.
    [GeneratedRegex(@"[^0-9A-Za-z_.*\-+=#]+")]
    private static partial Regex ExtInvalidChars();

    /// <summary>The original name of an upload as Go's multipart reader gives it: the last element of the sent path (filepath.Base).</summary>
    public static string OriginalName(IFormFile file) => GoBase(file.FileName);

    /// <summary>
    /// The stored name of an upload (PocketBase's normalizeName) and, when <paramref name="detect"/> is set or the name has no
    /// extension, its detected type. The form is already buffered, so the first 4 KB are read synchronously.
    /// </summary>
    public static (string Name, MimeType? Type) NormalizeName(IFormFile file, bool detect)
    {
        var name = OriginalName(file);
        MimeType? type = null;
        if (detect || NeedsDetectedExtension(name))
        {
            using var stream = file.OpenReadStream();
            var head = new byte[MimeDetector.ReadLimit];
            type = MimeDetector.Detect(head.AsSpan(0, stream.ReadAtLeast(head, head.Length, throwOnEndOfStream: false)));
        }
        return (NormalizeName(name, type?.Extension ?? ""), type);
    }

    internal static bool NeedsDetectedExtension(string name) =>
        "." + ExtInvalidChars().Replace(ExtractExtension(CutStart(name, 300)), "").Trim('.') == ".";

    /// <summary>
    /// snake_case name (3-100 characters) + "_" + 10 random characters + the cleaned extension. Double extensions such as
    /// .tar.gz are kept; the extension keeps its case and at most its last 20 characters.
    /// </summary>
    public static string NormalizeName(string name, string detectedExtension)
    {
        name = CutStart(name, 300);
        var originalExt = ExtractExtension(name);
        var cleanExt = "." + ExtInvalidChars().Replace(originalExt, "").Trim('.');
        if (cleanExt == ".") cleanExt = detectedExtension;
        if (cleanExt.Length > 20) cleanExt = "." + cleanExt[^20..].Trim('.');

        var stem = name.EndsWith(originalExt, StringComparison.Ordinal) ? name[..^originalExt.Length] : name;
        var cleanName = Snakecase(stem.Trim('.'));
        if (cleanName.Length < 3) cleanName += Crypto.RandomString(RandomAlphabet, 10);
        else if (cleanName.Length > 100) cleanName = cleanName[..100];
        return cleanName + "_" + Crypto.RandomString(RandomAlphabet, 10) + cleanExt;
    }

    /// <summary>Keeps the last <paramref name="max"/> UTF-8 bytes, as Go slices a string. A cut character becomes U+FFFD, which (like every non-ASCII character) is dropped later.</summary>
    private static string CutStart(string s, int max)
    {
        var bytes = Encoding.UTF8.GetBytes(s);
        return bytes.Length <= max ? s : Encoding.UTF8.GetString(bytes, bytes.Length - max, max);
    }

    /// <summary>The extension with its dot, including a second one (".tar.gz"); "" without a dot.</summary>
    private static string ExtractExtension(string name)
    {
        var primary = name.LastIndexOf('.');
        if (primary < 0) return "";
        var secondary = primary > 0 ? name.LastIndexOf('.', primary - 1) : -1;
        return name[(secondary >= 0 ? secondary : primary)..];
    }

    /// <summary>PocketBase's inflector.Snakecase: split at runs of non-[A-Za-z0-9], "_" before an upper-case letter that follows a non-upper-case one, lower-cased.</summary>
    public static string Snakecase(string s)
    {
        var result = new StringBuilder(s.Length + 8);
        var start = -1;
        for (var i = 0; i <= s.Length; i++)
        {
            if (i < s.Length && char.IsAsciiLetterOrDigit(s[i]))
            {
                if (start < 0) start = i;
                continue;
            }
            if (start < 0) continue;
            if (result.Length > 0) result.Append('_');
            for (var j = start; j < i; j++)
            {
                if (char.IsAsciiLetterUpper(s[j]) && j > start && !char.IsAsciiLetterUpper(s[j - 1])) result.Append('_');
                result.Append(s[j]);
            }
            start = -1;
        }
        return result.ToString().ToLowerInvariant();
    }

    /// <summary>Go's filepath.Base: on Windows both separators count and a drive letter is dropped; elsewhere only "/".</summary>
    private static string GoBase(string path)
    {
        if (path.Length == 0) return "";
        var windows = OperatingSystem.IsWindows();
        if (windows && path.Length >= 2 && path[1] == ':' && char.IsAsciiLetter(path[0])) path = path[2..];
        bool Sep(char c) => c == '/' || (windows && c == '\\');
        var end = path.Length;
        while (end > 0 && Sep(path[end - 1])) end--;
        if (end == 0) return path.Length > 0 ? (windows ? "\\" : "/") : ".";
        var start = end;
        while (start > 0 && !Sep(path[start - 1])) start--;
        return path[start..end];
    }

    // ---------------------------------------------------------------- the filesystem

    /// <summary>Where the app's warnings go (the logs table), as PocketBase's app.Logger().</summary>
    internal ActivityLog? Logs { get; set; }

    /// <summary>
    /// PocketBase's app.NewFilesystem: the S3 bucket when settings.s3 is enabled, else the local storage folder, with the
    /// backup's watchers bound while it makes a zip (onFilesystemDelete, onFilesystemNewWriter). Close it when done.
    /// </summary>
    internal Filesystem NewFilesystem()
    {
        var s3 = settings.Current.S3;
        var fsys = s3.Enabled
            ? Filesystem.NewS3(s3.Bucket, s3.Region, s3.Endpoint, s3.AccessKey, s3.Secret, s3.ForcePathStyle)
            : Filesystem.NewLocal(root);
        // bound when a backup watches at creation time, and the watcher read when the event fires, as PocketBase binds
        // its app hooks (whose handlers can be gone by then)
        if (BeforeDelete is not null)
            fsys.OnDelete().Bind(new HookHandler<FilesystemDeleteEvent> { Priority = -99, Func = e => { BeforeDelete?.Invoke(e.FileKey); return e.Next(); } });
        if (BeforeWrite is not null)
            fsys.OnNewWriter().Bind(new HookHandler<FilesystemNewWriterEvent> { Priority = -99, Func = e => { BeforeWrite?.Invoke(e.FileKey); return e.Next(); } });
        return fsys;
    }

    private void Warn(string message, params (string Key, string Value)[] data) => Logs?.AddApp(4, message, data);

    // ---------------------------------------------------------------- storage

    /// <summary>
    /// Stores a record's new uploads (PocketBase's processFilesToUpload): each through UploadFile (its detected type and
    /// original name kept with it); the first failure removes the ones already stored and throws
    /// <see cref="StoreException"/> with PocketBase's text.
    /// </summary>
    public async Task SaveAsync(Collection c, string recordId, IEnumerable<FileUpload> files, bool isNew = false)
    {
        var list = files.ToList();
        if (list.Count == 0) return;
        Filesystem fsys;
        try { fsys = NewFilesystem(); }
        catch (GoNetError ex) { throw new StoreException(ex.Message, ex); }
        try
        {
            var baseKey = c.Id + "/" + recordId;
            var succeeded = new List<string>();
            foreach (var upload in list)
            {
                try
                {
                    await fsys.UploadFileAsync(upload, baseKey + "/" + upload.Name);
                    succeeded.Add(upload.Name);
                }
                catch (GoNetError ex)
                {
                    GoNetError failed = new GoWrapError(GoStr.Quote(GoStr.FromText(upload.Name)) + ": ", ex);
                    var (_, cleanupErr) = await DeleteFilesByNamesAsync(fsys, baseKey, succeeded);
                    if (cleanupErr is not null) failed = new GoJoinError(failed, cleanupErr);
                    throw new StoreException("failed to upload all files: " + GoStr.ToText(failed.GoText), failed);
                }
            }
        }
        finally
        {
            fsys.Close();
        }
    }

    /// <summary>
    /// Removes record files and their thumbs (PocketBase's deleteFilesByNamesList). PocketBase does this inside the
    /// request, before it answers, so callers wait for it. A failure throws <see cref="StoreException"/> with the names
    /// left.
    /// </summary>
    public async Task DeleteFilesAsync(Collection c, string recordId, IEnumerable<string> names)
    {
        var list = names.ToList();
        if (list.Count == 0) return;
        Filesystem fsys;
        try { fsys = NewFilesystem(); }
        catch (GoNetError ex) { throw new StoreException(ex.Message, ex) { FailedNames = list }; }
        try
        {
            var (failed, err) = await DeleteFilesByNamesAsync(fsys, c.Id + "/" + recordId, list);
            if (err is not null) throw new StoreException(err.Message, err) { FailedNames = failed };
        }
        finally
        {
            fsys.Close();
        }
    }

    /// <summary>
    /// PocketBase's deleteEmptyRecordDir, after a new record's failed write: the record's folder goes when nothing is
    /// in it (a listing that fails counts as not empty). The caller has checked the id (SmrutiApp's CheckIdForFiles).
    /// </summary>
    public async Task DeleteEmptyRecordDirAsync(Collection c, string recordId)
    {
        var fsys = NewFilesystem();
        try
        {
            var dir = c.Id + "/" + recordId;
            if (!await fsys.IsEmptyDirAsync(dir)) return;
            try { await fsys.DeleteAsync(dir); }
            catch (GoNetError ex) when (GoErrors.IsNotFound(ex)) { /* a folder that was never made is fine */ }
        }
        finally
        {
            fsys.Close();
        }
    }

    // deleteFilesByNamesList: last to first; a missing file counts as deleted; the thumbs of each deleted file go too.
    private async Task<(List<string> Failed, GoNetError? Error)> DeleteFilesByNamesAsync(Filesystem fsys, string baseKey, List<string> filenames)
    {
        var remaining = new List<string>(filenames);
        if (remaining.Count == 0) return ([], null);
        var failures = new List<GoNetError>();
        for (var i = remaining.Count - 1; i >= 0; i--)
        {
            var filename = remaining[i];
            if (filename.Length == 0 || filename.Contains('/') || filename.Contains('\\')) continue;
            try
            {
                await fsys.DeleteAsync(baseKey + "/" + filename);
            }
            catch (GoNetError ex) when (GoErrors.IsNotFound(ex)) { /* gone already */ }
            catch (GoNetError ex)
            {
                failures.Add(new GoWrapError("file " + i.ToString(System.Globalization.CultureInfo.InvariantCulture) + " (" + GoStr.Quote(GoStr.FromText(filename)) + "): ", ex));
                continue;
            }
            remaining.RemoveAt(i);
            var thumbsErr = await fsys.DeletePrefixAsync(baseKey + "/thumbs_" + filename + "/");
            if (thumbsErr.Count > 0) Warn("Failed to delete file thumbs", ("error", JoinText(thumbsErr)));
        }
        if (failures.Count == 0) return ([], null);
        return (remaining, new GoNetError("failed to delete all files: " + string.Join("\n", failures.Select(f => f.GoText))));
    }

    private static string JoinText(List<GoNetError> errors) => GoStr.ToText(string.Join("\n", errors.Select(e => e.GoText)));

    /// <summary>Removes a deleted record's files, in the background, as PocketBase does.</summary>
    public void DeleteRecordDir(Collection c, string recordId)
    {
        if (HasFileField(c)) DeletePrefixInBackground(c.Id + "/" + recordId + "/");
    }

    /// <summary>Removes the files of a deleted collection (PocketBase deletes the collection's storage prefix).</summary>
    public void DeleteCollectionDir(Collection c)
    {
        if (HasFileField(c)) DeletePrefixInBackground(c.Id + "/");
    }

    /// <summary>PocketBase's supportFiles: only collections with a file field have storage to clean up.</summary>
    private static bool HasFileField(Collection c) => c.Columns.Any(f => f.Type == "file");

    // PB_FILES_DELETE_MAX_WORKERS (default 2000) prefix deletes at once.
    private static readonly SemaphoreSlim DeleteSem = new((int)Math.Clamp(EnvInt("PB_FILES_DELETE_MAX_WORKERS", 2000), 1, int.MaxValue));

    private static long EnvInt(string name, long fallback)
    {
        var v = GoCast.ToInt64(Environment.GetEnvironmentVariable(name) ?? "");
        return v <= 0 ? fallback : v;
    }

    // The __pbFilesManagerDelete__ handler's work: the whole prefix, in the background, errors logged.
    private void DeletePrefixInBackground(string prefix)
    {
        DeleteSem.Wait();
        Routine.FireAndForget(async () =>
        {
            try
            {
                Filesystem fsys;
                try { fsys = NewFilesystem(); }
                catch (GoNetError ex) { LogPrefixError(prefix, ex.Message); return; }
                try
                {
                    var failed = await fsys.DeletePrefixAsync(prefix);
                    if (failed.Count > 0) LogPrefixError(prefix, "failed to delete the files at " + prefix);
                }
                finally
                {
                    fsys.Close();
                }
            }
            finally
            {
                DeleteSem.Release();
            }
        });
    }

    private void LogPrefixError(string prefix, string error) =>
        Logs?.AddApp(8, "Failed to delete storage prefix (non critical error; usually could happen because of S3 api limits)", ("prefix", prefix), ("error", error));

    // ---------------------------------------------------------------- serving

    /// <summary>Thumbnails are made only from these stored types (PocketBase's imageContentTypes).</summary>
    private static readonly string[] ThumbSourceTypes = ["image/png", "image/jpg", "image/jpeg", "image/gif", "image/webp"];

    private const string DefaultThumbSize = "100x100";

    private readonly ConcurrentDictionary<string, Task> _thumbJobs = new(StringComparer.Ordinal);
    // PB_THUMBS_MAX_WORKERS (default CPUs+2) thumbs at once; PB_THUMBS_MAX_WAIT seconds (default 60) to get a slot.
    private readonly SemaphoreSlim _thumbSlots = new((int)Math.Clamp(EnvInt("PB_THUMBS_MAX_WORKERS", Environment.ProcessorCount + 2), 1, int.MaxValue));
    private static readonly TimeSpan ThumbMaxWait = TimeSpan.FromSeconds(Math.Min(EnvInt("PB_THUMBS_MAX_WAIT", 60), int.MaxValue / 1000));

    /// <summary>
    /// GET/HEAD /api/files/{collection}/{recordId}/{filename}[?thumb=WxH][&amp;download=1][&amp;token=...] (PocketBase's
    /// fileApi.download): the checks, the thumb (made when missing), then OnFileDownloadRequest, whose default action
    /// serves <see cref="FileDownloadRequestEvent.ServedPath"/>.
    /// </summary>
    public async Task ServeAsync(RequestEvent e, AppState s, string collection, string recordId, string filename)
    {
        var ctx = e.HttpContext;
        // PocketBase's body-limit middleware on this route looks the collection up first, with its own message.
        var c = s.Collections.Find(collection) ?? throw ApiException.CollectionNotFound("Missing or invalid collection context.");
        var rec = s.Records.FindById(c, recordId) ?? throw ApiException.RecordNotFound();
        var field = c.Columns.FirstOrDefault(f => f.Type == "file" && Rec.ListValue(rec.RawGet(f.Name), f.IsMulti).Contains(filename))
            ?? throw ApiException.NotFound();
        if (filename.Contains('/') || filename.Contains('\\') || filename is "." or "..") throw ApiException.NotFound();

        if (field.Protected && !CanReadProtected(ctx, s, rec)) throw ApiException.RecordNotFound("insufficient permissions to access the file resource");

        // A view's files live with the source record (PocketBase's FindRecordByViewFile).
        var (dirCollection, dirRecord) = (c, recordId);
        if (c.IsView)
        {
            var source = Views.FileSource(s.Collections, c, field.Name) ?? throw ApiException.NotFound();
            var owner = s.Records.FindByFile(source.Collection, source.Field, filename)
                ?? throw ApiException.RecordNotFound("failed to fetch view file field record: sql: no rows in result set");
            (dirCollection, dirRecord) = (source.Collection, owner.Id);
        }

        Filesystem fsys;
        try { fsys = NewFilesystem(); }
        catch (GoNetError) { throw new ApiException(500, "Filesystem initialization failure."); }
        try
        {
            // Paths are storage keys, as in PocketBase: {collectionId}/{recordId}/{name}, thumbs in thumbs_{name}/.
            var baseKey = dirCollection.Id + "/" + dirRecord;
            var originalKey = baseKey + "/" + filename;
            var ev = new FileDownloadRequestEvent(e, c, rec, field, originalKey, filename);

            var thumb = Req.First(ctx.Request.Query["thumb"]);
            if (thumb.Length > 0 && (thumb == DefaultThumbSize || field.Thumbs.Contains(thumb)))
            {
                string originalType;
                try { originalType = await ContentTypeAsync(fsys, originalKey, (await fsys.AttributesAsync(originalKey)).ContentType); }
                catch (GoNetError) { throw ApiException.NotFound(); }
                if (Array.IndexOf(ThumbSourceTypes, originalType) >= 0)
                {
                    ev.ServedName = thumb + "_" + filename;
                    ev.ServedPath = baseKey + "/thumbs_" + filename + "/" + ev.ServedName;
                    bool exists;
                    try { exists = await fsys.ExistsAsync(ev.ServedPath); }
                    catch (GoNetError) { exists = false; }
                    if (!exists && await CreateThumbAsync(fsys, originalKey, ev.ServedPath, thumb, ctx.RequestAborted) is { } thumbError)
                    {
                        s.App.Logger().Warn("Fallback to original - failed to create thumb " + ev.ServedName,
                            "error", thumbError.Message, "original", originalKey, "thumb", ev.ServedPath);
                        ev.ThumbError = thumbError;
                        ev.ServedName = filename;
                        ev.ServedPath = originalKey;
                    }
                }
            }
            if (thumb.Length > 0 && ev.ThumbError is null && ev.ServedPath == originalKey)
                ev.ThumbError = new InvalidOperationException("the thumb size " + Mail.GoMime.Quote(thumb) + " or the original file format are not supported");

            // PocketBase lets files be framed: the security middleware's X-Frame-Options goes for this response only
            // (before the hook, so a handler can set it again).
            ctx.Response.Headers.Remove("X-Frame-Options");

            await s.App.FileDownloadRequestHook.Trigger(ev, async de =>
            {
                try
                {
                    await RecordsApi.WriteAfterSuccessTx(true, s, () =>
                        fsys.ServeAsync(ctx, de.ServedPath, de.ServedName, r => ContentTypeAsync(fsys, de.ServedPath, r.ContentType)));
                }
                catch (GoNetError ex) { throw ApiException.RecordNotFound(GoStr.ToText(ex.GoText)); }
            });
        }
        finally
        {
            fsys.Close();
        }
    }

    /// <summary>
    /// The stored type of a file, or for a local file stored by an older SmrutiBase build (no .attrs beside it) the type
    /// detected from its bytes, as that build served it.
    /// </summary>
    internal static async Task<string> ContentTypeAsync(Filesystem fsys, string key, string stored)
    {
        if (stored != "application/octet-stream" || fsys.Driver is not FileBlobDriver local || local.HasAttrs(key)) return stored;
        await using var r = await fsys.GetReaderAsync(key);
        return (await MimeDetector.DetectAsync(r)).Mime;
    }

    /// <summary>
    /// The ?token= file token's record against the collection's view rule, in the "protectedFile" context. The request's
    /// Authorization header doesn't count. A superuser token from an IP outside settings.superuserIPs counts as no token.
    /// </summary>
    private static bool CanReadProtected(HttpContext ctx, AppState s, Rec rec)
    {
        var token = Req.First(ctx.Request.Query["token"]);
        var auth = token.Length > 0 ? Jwt.LoadFile(s, token) : null;
        if (auth is { IsSuperuser: true } && !s.Settings.SuperuserIpAllowed(ctx)) auth = null;
        if (auth is { IsSuperuser: true }) return true;
        var rule = rec.Collection.ViewRule;
        if (rule is null) return false;
        if (rule.Length == 0) return true;
        var info = RequestInfo.From(ctx) with { Context = "protectedFile", Auth = auth };
        try { return s.Records.CanAccess(rec, rule, info, s.Collections); }
        catch (Exception ex) when (ex is FilterException or StoredValueException or SqliteException) { return false; }
    }

    /// <summary>
    /// fileApi.createThumb: one generation per thumb path at a time (singleflight), at most PB_THUMBS_MAX_WORKERS at once,
    /// waiting up to PB_THUMBS_MAX_WAIT seconds (or until the request ends) for a slot. Returns why it failed, or null.
    /// </summary>
    private async Task<Exception?> CreateThumbAsync(Filesystem fsys, string originalKey, string thumbKey, string size, CancellationToken requestAborted)
    {
        var job = _thumbJobs.GetOrAdd(thumbKey, _ => Task.Run(async () =>
        {
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
            wait.CancelAfter(ThumbMaxWait);
            try
            {
                await _thumbSlots.WaitAsync(wait.Token);
            }
            catch (OperationCanceledException)
            {
                throw new GoNetError(requestAborted.IsCancellationRequested ? "context canceled" : "context deadline exceeded");
            }
            try
            {
                await fsys.CreateThumbAsync(originalKey, thumbKey, size);
            }
            finally
            {
                _thumbSlots.Release();
            }
        }));
        try
        {
            await job;
            return null;
        }
        catch (Exception ex)
        {
            return ex;
        }
        finally
        {
            _thumbJobs.TryRemove(new KeyValuePair<string, Task>(thumbKey, job));
        }
    }
}
