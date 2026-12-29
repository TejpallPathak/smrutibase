using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using SmrutiBase.Blob;
using SmrutiBase.GoHttp;

namespace SmrutiBase;

/// <summary>
/// Backups in &lt;dataDir&gt;/backups, like PocketBase's: zip files of the whole data folder but the entries the
/// backup event excludes (the backups themselves, the temporary folder, ...), with copies of data.db and auxiliary.db.
/// One backup or restore runs at a time. Restore works in-process on every OS: the databases are copied into the
/// live connections with SQLite's backup API, the rest of the data folder is replaced by the backup's, and cached
/// collections and settings are reloaded. (PocketBase restarts its process instead, which it doesn't support on Windows.)
/// </summary>
internal sealed partial class BackupService
{
    /// <summary>
    /// PocketBase's StoreKeyActiveBackup: while a backup or restore runs, the app's store (<see cref="SmrutiApp.Store"/>)
    /// holds its name under this key, and no other may start.
    /// </summary>
    public const string ActiveBackupKey = "@activeBackup";

    /// <summary>The answer of POST /api/backups while a backup or restore runs (PocketBase writes it without the period).</summary>
    public const string BusyCreate = "Try again later - another backup/restore process has already been started";

    /// <summary>The answer of the restore route while a backup or restore runs.</summary>
    public const string Busy = "Try again later - another backup/restore process has already been started.";

    // The error of CreateAsync itself (PocketBase's CreateBackup), which the backup cron job logs and emails.
    private const string BusyRaw = "try again later - another backup/restore operation has already been started";

    private readonly AppState _s;
    private int _busy;

    public BackupService(AppState s) => _s = s;

    public string Dir => Path.Combine(_s.DataDir, "backups");

    // PocketBase's rule for names given to POST /api/backups.
    [GeneratedRegex("^[a-z0-9_-]+\\.zip\\z")]
    public static partial Regex NameRule();

    /// <summary>Whether a backup or restore runs (PocketBase's <c>Store().Has(StoreKeyActiveBackup)</c>).</summary>
    public bool IsActive => _s.App.Store().Has(ActiveBackupKey);

    /// <summary>
    /// PocketBase's generateBackupName: <paramref name="prefix"/>, the app name in snake_case cut to 50 characters, then
    /// the UTC time as yyyyMMddHHmmss and ".zip". Backups without a name get "sb_backup_..." (PocketBase: "pb_backup_"),
    /// the backup cron job's "@auto_sb_backup_...".
    /// </summary>
    public string GenerateName(string prefix)
    {
        var appName = SnakeCase(_s.Settings.Current.Meta.AppName);
        if (appName.Length > 50) appName = appName[..50]; // ASCII only, so characters are bytes, as Go cuts them
        return $"{prefix}{appName}_{DateTime.UtcNow:yyyyMMddHHmmss}.zip";
    }

    /// <summary>PocketBase's inflector.Snakecase: non-alphanumerics and camelCase boundaries become "_", lower case.</summary>
    public static string SnakeCase(string s)
    {
        var sb = new StringBuilder(s.Length + 8);
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (!char.IsAsciiLetterOrDigit(c)) { sb.Append('_'); continue; }
            if (char.IsAsciiLetterUpper(c) && i > 0 && (char.IsAsciiLetterLower(s[i - 1]) || char.IsAsciiDigit(s[i - 1]))) sb.Append('_');
            sb.Append(char.ToLowerInvariant(c));
        }
        return MultiUnderscore().Replace(sb.ToString(), "_").Trim('_');
    }

    [GeneratedRegex("_{2,}")]
    private static partial Regex MultiUnderscore();

    internal sealed record Item(string Key, long Size, DateTime Modified);

    /// <summary>
    /// PocketBase's app.NewBackupsFilesystem: the bucket of settings.backups.s3 when enabled, else the local backups
    /// folder (made when missing). Close it when done. Errors are the raw ones (Go's).
    /// </summary>
    internal Filesystem NewBackupsFilesystem()
    {
        var s3 = _s.Settings.Current.Backups.S3;
        return s3.Enabled
            ? Filesystem.NewS3(s3.Bucket, s3.Region, s3.Endpoint, s3.AccessKey, s3.Secret, s3.ForcePathStyle)
            : Filesystem.NewLocal(Dir);
    }

    // The routes' error when the filesystem can't be made: a 400 for the list, a 500 for the others.
    private Filesystem NewBackupsFilesystemOr(int status)
    {
        try { return NewBackupsFilesystem(); }
        catch (GoNetError ex) { throw new ApiException(status, "Failed to load backups filesystem.") { Details = ex.Message }; }
    }

    /// <summary>GET /api/backups: every object of the backups filesystem (PocketBase's backupsList).</summary>
    public async Task<List<Item>> ListAsync()
    {
        var fsys = NewBackupsFilesystemOr(400);
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            fsys.Context = timeout.Token;
            List<BlobListObject> objects;
            try { objects = await fsys.ListAsync(""); }
            catch (GoNetError ex) { throw ApiException.BadRequest(Go.Sentenize("Failed to retrieve backup items. Raw error: \n" + ex.Message)); }
            return [.. objects.Select(o => new Item(o.Key, o.Size, o.ModTime))];
        }
        finally { fsys.Close(); }
    }

    /// <summary>
    /// The unique-name check of create and upload: a failed check counts as "exists", as in PocketBase (a filesystem
    /// that can't be made is the raw error).
    /// </summary>
    public async Task<bool> ExistsAsync(string key)
    {
        var fsys = NewBackupsFilesystem();
        try
        {
            try { return await fsys.ExistsAsync(key); }
            catch (GoNetError) { return true; }
        }
        finally { fsys.Close(); }
    }

    /// <summary>The data folder's temporary folder (PocketBase's ".pb_temp_to_delete"), emptied at every start.</summary>
    internal const string TempDirName = ".sb_temp";

    /// <summary>The data folder entries a backup never holds (PocketBase's default BackupEvent.Exclude for a create).</summary>
    private static readonly string[] CreateExclude = ["backups", TempDirName, ".notify", ".autocert_cache", "lost+found"];

    /// <summary>The data folder entries a restore never replaces (PocketBase's default for a restore, without ".notify").</summary>
    private static readonly string[] RestoreExclude = ["backups", TempDirName, ".autocert_cache", "lost+found"];

    /// <summary>The database files, which a restore copies into the open databases instead of moving them.</summary>
    private static readonly string[] DbFiles = ["data.db", "data.db-wal", "data.db-shm", "auxiliary.db", "auxiliary.db-wal", "auxiliary.db-shm"];

    /// <summary>
    /// PocketBase's CreateBackup: fires OnBackupCreate, whose last step zips the data folder (CreateZip) into the
    /// temporary folder and then moves it into the backups folder (replacing a backup of that name) or uploads it to S3.
    /// An empty <paramref name="name"/> gets a generated one there. Errors are the raw ones (an S3 error names the key,
    /// "[key: ...] ..."); <c>POST /api/backups</c> answers them with "Failed to create backup.".
    /// </summary>
    public async Task CreateAsync(string name)
    {
        Enter(name, () => new InvalidOperationException(BusyRaw));
        try
        {
            var started = Stopwatch.GetTimestamp();
            await _s.App.OnBackupCreate().Trigger(new BackupEvent { App = _s.App, Name = name, Exclude = [.. CreateExclude] }, async e =>
            {
                if (e.Name.Length == 0) e.Name = GenerateName("sb_backup_");
                _s.App.Logger().Debug("[" + e.Name + "] zip archive started");

                var temp = Path.Combine(_s.DataDir, TempDirName, "sb_backup_" + Ids.NewId(6));
                try
                {
                    await Task.Run(() => CreateZip(e, temp));
                    var fsys = NewBackupsFilesystem();
                    try
                    {
                        // uploaded as PocketBase does (NewFileFromPath, then UploadFile): its type and original name in
                        // the attributes, written beside a local backup as its .attrs file
                        var file = FileUpload.FromPathGo(temp);
                        file.OriginalName = e.Name;
                        file.Name = file.OriginalName;
                        await fsys.UploadFileAsync(file, file.Name);
                    }
                    finally { fsys.Close(); }
                }
                finally
                {
                    if (File.Exists(temp)) File.Delete(temp);
                }
                _s.App.Logger().Debug("[" + e.Name + "] zip archive completed", "execTime", Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            });
        }
        finally { Exit(); }
    }

    /// <summary>
    /// PocketBase's createZip: data.db and auxiliary.db copied with SQLite's backup API, then every other file of the
    /// data folder but the excluded entries, as Go's fs.WalkDir lists them (names in byte order, "/" separators).
    /// A record file about to be deleted is put in the zip first, until the zip is complete: the copied data.db may
    /// still name it. (PocketBase stops this once data.db is copied, so a delete while the files are read makes its
    /// backup fail.) Record files written after data.db is copied are left out, as they aren't in it.
    /// </summary>
    private void CreateZip(BackupEvent be, string zipPath)
    {
        var logPrefix = "[" + be.Name + "] ";
        var logger = _s.App.Logger();
        var localTemp = Directory.CreateDirectory(Path.GetDirectoryName(zipPath)!).FullName;
        var files = _s.Files;
        // the databases are copied in on their own, whatever the event excludes
        string[] excluded = [.. be.Exclude.Concat(DbFiles).Select(NormalizeExclude)];
        var written = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);

        using var zipper = new ZipWriter(zipPath);
        try
        {
            files.BeforeDelete = key =>
            {
                var zipName = NormalizeName("storage/" + key);
                if (_s.Settings.Current.S3.Enabled || written.ContainsKey(zipName) || IsExcluded(excluded, zipName)) return;
                var localPath = Path.Combine(_s.DataDir, "storage", key.Replace('/', Path.DirectorySeparatorChar));
                // a folder (DeletePrefix removes the emptied ones) is skipped silently, as PocketBase's errIsDir
                if (Directory.Exists(localPath)) return;
                try
                {
                    zipper.CopyFile(localPath, zipName);
                    // its type and original name, which the local storage keeps beside it
                    if (File.Exists(localPath + FileBlobDriver.AttrsExt)) zipper.CopyFile(localPath + FileBlobDriver.AttrsExt, zipName + FileBlobDriver.AttrsExt);
                }
                catch (ZipClosedException)
                {
                    // The walk is over, and it had every file that was there: this one came later, so data.db doesn't name it.
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
                {
                    logger.Warn(logPrefix + "failed to copy file in backup zip before delete", "error", ex.Message, "file", key);
                    if (ex is not (FileNotFoundException or DirectoryNotFoundException)) zipper.Fail(ex);
                }
            };

            CopyDbToZip(zipper, _s.Data, Path.Combine(localTemp, "data.db"), "data.db", logPrefix);

            files.BeforeWrite = key =>
            {
                // left out even if the write fails (record files have random names)
                if (_s.Settings.Current.S3.Enabled) return;
                var zipName = NormalizeName("storage/" + key);
                written[zipName] = 0;
                written[zipName + FileBlobDriver.AttrsExt] = 0;
            };

            CopyDbToZip(zipper, _s.Aux, Path.Combine(localTemp, "auxiliary.db"), "auxiliary.db", logPrefix);

            // what the copies wrote to the WAL goes back into the database files (errors ignored, as in PocketBase)
            foreach (var db in new[] { _s.Data, _s.Aux })
            {
                try { db.Exec("PRAGMA wal_checkpoint(TRUNCATE)"); }
                catch (Microsoft.Data.Sqlite.SqliteException) { }
            }

            if (!IsExcluded(excluded, ".")) CopyDirToZip(zipper, _s.DataDir, "", excluded, written);
            zipper.Close();
            if (zipper.Failure is { } failure) throw new IOException("a file that was deleted meanwhile couldn't be kept: " + failure.Message, failure);
        }
        finally
        {
            files.BeforeDelete = null;
            files.BeforeWrite = null;
        }
    }

    // A database copied into the temporary folder, put in the zip under its own name, then removed.
    private void CopyDbToZip(ZipWriter zipper, Db db, string tempPath, string zipName, string logPrefix)
    {
        // The transaction that waits for this backup holds the writer, which the checkpoint below needs. PocketBase's
        // VACUUM INTO refuses it with this text.
        if (db.InTransaction) throw new InvalidOperationException("SQL logic error: cannot VACUUM from within a transaction (1)");
        var started = Stopwatch.GetTimestamp();
        if (File.Exists(tempPath)) File.Delete(tempPath);
        try
        {
            db.BackupTo(tempPath);
            _s.App.Logger().Debug(logPrefix + zipName + " copy completed", "execTime", Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            zipper.CopyFile(tempPath, zipName);
        }
        finally
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
        }
    }

    // Go's fs.WalkDir from the data folder: each folder's entries in name order, an excluded folder skipped whole. A
    // link to a folder can't be put in the zip and fails the backup, as in PocketBase: without a word, the backup would
    // lack what is behind it. A file that is gone by the time it is read is left out (PocketBase fails): a record file
    // is in the zip by then, through BeforeDelete.
    internal static void CopyDirToZip(ZipWriter zipper, string dir, string prefix, string[] excluded, ConcurrentDictionary<string, byte> written)
    {
        string[] entries;
        try { entries = WhenDeleted(() => Directory.GetFileSystemEntries(dir)); }
        catch (DirectoryNotFoundException) { return; }
        Array.Sort(entries, StringComparer.Ordinal);
        foreach (var path in entries)
        {
            var name = prefix + Path.GetFileName(path);
            FileAttributes attributes;
            try { attributes = WhenDeleted(() => File.GetAttributes(path)); }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { continue; }
            if (written.ContainsKey(name) || IsExcluded(excluded, name)) continue;
            if ((attributes & FileAttributes.Directory) != 0)
            {
                if ((attributes & FileAttributes.ReparsePoint) != 0 && !GoOs.LstatInfo(path).IsDir())
                    throw new GoPathError("read", path, GoErrno.Of(OperatingSystem.IsWindows() ? 1 : 21)); // what reading a folder as a file gives
                CopyDirToZip(zipper, path, name + "/", excluded, written);
                continue;
            }
            try { zipper.CopyFile(path, name); }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { }
        }
    }

    /// <summary>
    /// Asks for a file or folder that a request may delete at this moment. Windows refuses one with "access is denied"
    /// from its deletion until everybody who has it open lets it go, and it says the same of one that may not be read:
    /// only a wait tells them apart. The first is gone then (FileNotFoundException), the second is refused for good.
    /// </summary>
    private static T WhenDeleted<T>(Func<T> ask)
    {
        for (var started = Stopwatch.GetTimestamp(); ;)
        {
            try { return ask(); }
            catch (UnauthorizedAccessException) when (OperatingSystem.IsWindows() && Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(3))
            {
                Thread.Sleep(5);
            }
        }
    }

    private static string NormalizeName(string path) => MigrateCli.GoPathClean(path, '/');

    // PocketBase's normalizePathExclude: Go's path.Clean with a "/" at the end, so "storage" covers "storage/a.txt"
    // but not "storage2".
    private static string NormalizeExclude(string path) => NormalizeName(path) + "/";

    // The walk's check: an entry is left out when its normalized name starts with an excluded one.
    private static bool IsExcluded(string[] excluded, string name)
    {
        var check = NormalizeExclude(name);
        foreach (var prefix in excluded)
            if (check.StartsWith(prefix, StringComparison.Ordinal)) return true;
        return false;
    }

    /// <summary>
    /// PocketBase's zipWriter: one zip written from several threads (the walk and the delete watcher), each file deflated
    /// at the fastest level with its modification time, and on Linux and macOS its permissions. A name is written once:
    /// the walk and a delete can meet at the same file.
    /// </summary>
    internal sealed class ZipWriter(string path) : IDisposable
    {
        private readonly Lock _writing = new(); // one file at a time
        private readonly object _gate = new(); // the names, how many of them wait, and whether it is closed
        private readonly FileStream _file = File.Create(path);
        private readonly HashSet<string> _names = new(StringComparer.Ordinal);
        private ZipArchive? _zip;
        private int _waiting;
        private bool _closed;

        /// <summary>The first file that couldn't be written: the zip lacks it, or holds a part of it.</summary>
        public Exception? Failure { get; private set; }

        public void Fail(Exception ex)
        {
            lock (_gate) Failure ??= ex;
        }

        /// <summary>Whether a file is in the zip under this name, or open and waiting for its turn.</summary>
        public bool Has(string zipName)
        {
            lock (_gate) return _names.Contains(zipName);
        }

        public void CopyFile(string localPath, string zipName)
        {
            // Read while others may write or delete it, as Go's os.Open allows. One that is just being deleted is in the
            // zip already, by the request that deletes it, or the backup doesn't need it.
            using var source = WhenDeleted(() => Has(zipName) ? null : new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
            if (source is null) return;
            // Whoever took the name has the file open, so a delete needn't wait until it is copied. From here on the
            // file may be gone: everything about it is asked of the open file, never of its path.
            var modified = File.GetLastWriteTime(source.SafeFileHandle);
            var mode = OperatingSystem.IsWindows() ? 0 : File.GetUnixFileMode(source.SafeFileHandle);
            lock (_gate)
            {
                if (_names.Contains(zipName)) return;
                if (_closed) throw new ZipClosedException();
                _names.Add(zipName);
                _waiting++;
            }
            try
            {
                lock (_writing)
                {
                    _zip ??= new ZipArchive(_file, ZipArchiveMode.Create, leaveOpen: true);
                    var entry = _zip.CreateEntry(zipName, CompressionLevel.Fastest);
                    entry.LastWriteTime = modified.Year is < 1980 or > 2107 ? new DateTime(1980, 1, 1) : modified;
                    if (!OperatingSystem.IsWindows()) entry.ExternalAttributes = (int)((0x8000u | (uint)mode) << 16);
                    using var target = entry.Open();
                    source.CopyTo(target);
                }
            }
            catch (Exception ex)
            {
                Fail(ex);
                throw;
            }
            finally
            {
                lock (_gate)
                {
                    _waiting--;
                    Monitor.PulseAll(_gate);
                }
            }
        }

        /// <summary>Ends the zip, once every file that has its name in it is written: a delete may have gone on with that promise.</summary>
        public void Close()
        {
            lock (_gate)
            {
                if (_closed) return;
                _closed = true; // no new names from here on
                while (_waiting > 0) Monitor.Wait(_gate);
                (_zip ??= new ZipArchive(_file, ZipArchiveMode.Create, leaveOpen: true)).Dispose();
                _file.Dispose();
            }
        }

        public void Dispose() => Close();
    }

    /// <summary>A file came when the zip had all it needs and was closed.</summary>
    internal sealed class ZipClosedException() : InvalidOperationException("zip writer is already closed");

    /// <summary>DELETE /api/backups/{key} (PocketBase's backupDelete).</summary>
    public async Task DeleteAsync(string key)
    {
        var fsys = NewBackupsFilesystemOr(500);
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            fsys.Context = timeout.Token;
            if (key.Length > 0 && _s.App.Store().Get(ActiveBackupKey) is string active && active == key)
                throw ApiException.BadRequest("The backup is currently being used and cannot be deleted.");
            try { await fsys.DeleteAsync(key); }
            catch (GoNetError ex) { throw ApiException.BadRequest(Go.Sentenize("Invalid or already deleted backup file. Raw error: \n" + ex.Message)); }
        }
        finally { fsys.Close(); }
    }

    /// <summary>
    /// POST /api/backups/{key}/restore: the backup must exist (PocketBase's backupRestore), then it replaces the data
    /// folder's content after OnBackupRestore. Throws 400 if the key is unknown or the zip isn't a backup.
    /// </summary>
    public async Task RestoreAsync(string key)
    {
        if (IsActive) throw ApiException.BadRequest(Busy);
        // it replaces the databases, and the open transaction would wait for it for ever
        if (_s.Data.InTransaction || _s.Aux.InTransaction) throw new InvalidOperationException("a backup can't be restored from within a transaction");
        var fsys = NewBackupsFilesystemOr(500);
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            fsys.Context = timeout.Token;
            bool exists;
            try { exists = await fsys.ExistsAsync(key); }
            catch (GoNetError ex) { throw new ApiException(400, "Missing or invalid backup file.") { Details = ex.Message }; }
            if (!exists) throw ApiException.BadRequest("Missing or invalid backup file.");
        }
        finally { fsys.Close(); }

        Enter(key, () => ApiException.BadRequest(Busy));
        try
        {
            await _s.App.OnBackupRestore().Trigger(new BackupEvent { App = _s.App, Name = key, Exclude = [.. RestoreExclude] }, async e =>
            {
                // the last step restores the backup the request named (a handler can't redirect it, as in PocketBase)
                var temp = Path.Combine(_s.DataDir, TempDirName);
                try { Directory.CreateDirectory(temp); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    throw new IOException("failed to create a temp dir: " + ex.Message, ex);
                }
                var fsys = NewBackupsFilesystem();
                try
                {
                    bool exists;
                    try { exists = await fsys.ExistsAsync(key); }
                    catch (GoNetError) { exists = false; }
                    if (!exists) throw new InvalidOperationException($"missing or invalid backup file {GoStr.ToText(GoStr.Quote(GoStr.FromText(key)))} to restore");
                    if (!_s.Settings.Current.Backups.S3.Enabled)
                    {
                        // PocketBase reads the zip from the backups folder by the key's base name
                        var zipPath = Path.Combine(Dir, GoFilepath.Base(key));
                        await Task.Run(() => Restore(zipPath, e.Exclude));
                        return;
                    }
                    // downloaded to a temporary file first, as PocketBase does, then restored like a local backup
                    var zip = Path.Combine(temp, "sb_restore_zip" + Ids.NewId(10));
                    try
                    {
                        try
                        {
                            await using var reader = await fsys.GetReaderAsync(key);
                            await using var file = File.Create(zip);
                            await reader.CopyToAsync(file);
                        }
                        catch (GoNetError ex)
                        {
                            Console.Error.WriteLine($"[error] backup download: {ex.Message}");
                            throw ApiException.BadRequest("Missing or invalid backup file.");
                        }
                        await Task.Run(() => Restore(zip, e.Exclude));
                    }
                    finally
                    {
                        if (File.Exists(zip)) File.Delete(zip);
                    }
                }
                finally { fsys.Close(); }
            });
        }
        finally { Exit(); }
    }

    /// <summary>
    /// GET /api/backups/{key} (PocketBase's backupDownload, after its token check): served from the backups
    /// filesystem with the stored type and the key's base name, as a record file is. A missing local backup is a 404,
    /// any other read error a 400 (the router's answers for the error).
    /// </summary>
    public async Task ServeAsync(HttpContext ctx, string key)
    {
        var fsys = NewBackupsFilesystemOr(500);
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(10));
            fsys.Context = timeout.Token;
            await fsys.ServeAsync(ctx, key, GoFilepath.Base(key), r => FileStorage.ContentTypeAsync(fsys, key, r.ContentType));
        }
        finally { fsys.Close(); }
    }

    /// <summary>
    /// PocketBase's RestoreBackup, in-process: the zip is extracted into the temporary folder (it must hold data.db), the
    /// data folder's entries are moved aside and the backup's moved in (both but the excluded names, as PocketBase's
    /// MoveDirContent does), and the databases are copied into the open connections. A failure before data.db is
    /// replaced moves everything back.
    /// </summary>
    private void Restore(string zipPath, List<string> exclude)
    {
        var temp = Directory.CreateDirectory(Path.Combine(_s.DataDir, TempDirName)).FullName;
        var extracted = Path.Combine(temp, "sb_restore_" + Ids.NewId(8));
        var old = Path.Combine(temp, "old_sb_data_" + Ids.NewId(8));
        try
        {
            Directory.CreateDirectory(extracted);
            try { ExtractSafely(zipPath, extracted); }
            catch (InvalidDataException) { throw ApiException.BadRequest("Missing or invalid backup file."); }
            var data = Path.Combine(extracted, "data.db");
            if (!File.Exists(data)) throw ApiException.BadRequest("Missing or invalid backup file.");
            if (!exclude.Contains("data.db")) CheckDatabase(data);

            var skip = new HashSet<string>(exclude, StringComparer.Ordinal);
            skip.UnionWith(DbFiles); // open: copied in below
            var movedOut = MoveDirContent(_s.DataDir, old, skip);
            List<(string From, string To)> movedIn;
            try { movedIn = MoveDirContent(extracted, _s.DataDir, skip); }
            catch
            {
                MoveBack(movedOut);
                throw;
            }
            try
            {
                if (!exclude.Contains("data.db")) _s.Data.RestoreFrom(data);
            }
            catch
            {
                MoveBack(movedIn);
                MoveBack(movedOut);
                throw;
            }
            // The data is in place: logs that can't be read don't undo it (PocketBase wouldn't start with them).
            try { if (!exclude.Contains("auxiliary.db")) RestoreAux(Path.Combine(extracted, "auxiliary.db"), temp); }
            catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or IOException)
            {
                _s.Logs.EnsureSchema();
                _s.App.Logger().Error("Failed to restore the logs of the backup", "error", ex.Message);
            }

            // What PocketBase's restart does: the collections, the system migrations (an older backup may lack the
            // auth-support collections), then the settings through OnSettingsReload.
            // A backup made by an older SmrutiBase has the older _params and _collections tables (made again in
            // PocketBase's order, as at bootstrap).
            SystemTables.EnsureParams(_s.Data);
            SystemTables.EnsureCollections(_s.Data);
            _s.Collections.Reload();
            _s.Collections.EnsureSystemCollectionsAsync(_s.App).GetAwaiter().GetResult();
            _s.App.RunSystemMigrationsAsync().GetAwaiter().GetResult();
            _s.App.ReloadSettingsAsync().GetAwaiter().GetResult();
            _s.Realtime.DisconnectAll();
            // PocketBase restarts after a restore, which empties its in-memory store (the settings reload above already
            // dropped the rate limiters, when there were any).
            RateLimits.DestroyStore(_s.App);
            RecordsApi.ClearResendKeys();
            // The app's migrations that are newer than the backup, as serve applies them at PocketBase's restart.
            try { _s.App.RunAllMigrationsAsync().GetAwaiter().GetResult(); }
            catch (MigrationException ex)
            {
                throw new ApiException(400, "The backup is restored, but a migration that is newer than it failed.") { Details = ex.Message };
            }
        }
        finally
        {
            // left for the next start's clean-up when something in them is still open
            foreach (var dir in new[] { extracted, old })
            {
                try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    // What the server needs of a backup's data.db is read once before anything is replaced: PocketBase finds out when it
    // restarts, and stops (or starts empty, when there are no collections); here the server goes on with what it has.
    private void CheckDatabase(string data)
    {
        using var c = new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
        {
            DataSource = data, Mode = Microsoft.Data.Sqlite.SqliteOpenMode.ReadOnly, Pooling = false,
        }.ToString());
        try
        {
            c.Open();
            PocketBaseData.RefuseOld(c);
            CollectionStore.CheckReadable(c);
        }
        catch (OldPocketBaseException)
        {
            throw ApiException.BadRequest("The backup is from PocketBase 0.22 or older. Start a current PocketBase with its data once, then make a new backup there.");
        }
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or System.Text.Json.JsonException or InvalidOperationException or InvalidDataException or InvalidCastException or FormatException)
        {
            throw new ApiException(400, "Missing or invalid backup file.") { Details = "data.db: " + ex.Message };
        }
        try { _s.Settings.CheckReadable(c); }
        catch (Microsoft.Data.Sqlite.SqliteException ex)
        {
            throw new ApiException(400, "Missing or invalid backup file.") { Details = "data.db: " + ex.Message };
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or GoBase64Exception or System.Text.Json.JsonException or SettingsJson.LoadException)
        {
            throw new ApiException(400, "The backup's settings can't be read with this server's encryption key.") { Details = ex.Message };
        }
    }

    // A backup without auxiliary.db leaves empty logs, as PocketBase's restart creates a new auxiliary.db.
    private void RestoreAux(string aux, string temp)
    {
        if (File.Exists(aux))
        {
            _s.Aux.RestoreFrom(aux);
            _s.Logs.EnsureSchema(); // a backup made by an older SmrutiBase has the older _logs table
            return;
        }
        var empty = Path.Combine(temp, "empty_" + Ids.NewId(8) + ".db");
        try
        {
            using (var c = new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = empty, Pooling = false }.ToString()))
            {
                c.Open();
                using var cmd = c.CreateCommand();
                cmd.CommandText = "PRAGMA user_version = 0; VACUUM;";
                cmd.ExecuteNonQuery();
            }
            _s.Aux.RestoreFrom(empty);
            _s.Logs.EnsureSchema();
        }
        finally
        {
            if (File.Exists(empty)) File.Delete(empty);
        }
    }

    /// <summary>
    /// PocketBase's osutils.MoveDirContent: every entry of <paramref name="src"/> but the names in
    /// <paramref name="rootExclude"/> is moved into <paramref name="dest"/>; after a failure the ones moved go back.
    /// </summary>
    private static List<(string From, string To)> MoveDirContent(string src, string dest, HashSet<string> rootExclude)
    {
        Directory.CreateDirectory(dest);
        var moved = new List<(string From, string To)>();
        foreach (var path in Directory.GetFileSystemEntries(src))
        {
            var name = Path.GetFileName(path);
            if (rootExclude.Contains(name)) continue;
            var target = Path.Combine(dest, name);
            try
            {
                if (Directory.Exists(path)) Directory.Move(path, target);
                else File.Move(path, target);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                MoveBack(moved);
                throw new IOException($"failed to move {path} to {target}: {ex.Message}", ex);
            }
            moved.Add((path, target));
        }
        return moved;
    }

    private static void MoveBack(List<(string From, string To)> moved)
    {
        for (var i = moved.Count - 1; i >= 0; i--)
        {
            var (from, to) = moved[i];
            try
            {
                if (Directory.Exists(to)) Directory.Move(to, from);
                else File.Move(to, from);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine($"[error] restore: failed to move {to} back to {from}: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// PocketBase's archive.Extract: folders and regular files only (links are skipped), refusing entries that would
    /// land outside <paramref name="target"/> ("zip slip").
    /// </summary>
    private static void ExtractSafely(string zipPath, string target)
    {
        var root = Path.GetFullPath(target) + Path.DirectorySeparatorChar;
        using var zip = ZipFile.OpenRead(zipPath);
        foreach (var entry in zip.Entries)
        {
            var dest = Path.GetFullPath(target + "/" + entry.FullName); // "/a.txt" is a file of the target folder, as in Go
            if (!dest.StartsWith(root, StringComparison.Ordinal)) throw new InvalidDataException("zip entry outside the target folder");
            if (entry.FullName.EndsWith('/')) { Directory.CreateDirectory(dest); continue; }
            var unixType = (entry.ExternalAttributes >> 16) & 0xF000;
            if (unixType != 0 && unixType != 0x8000) continue; // a link, pipe or device written by a Unix zip tool
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            entry.ExtractToFile(dest, overwrite: true);
        }
    }

    /// <summary>
    /// POST /api/backups/upload (PocketBase's backupUpload): the upload is kept in the temporary folder, its type
    /// checked, then that the name is free, as PocketBase's form validates them; then it is uploaded under its
    /// original name with UploadFile. A filesystem that can't be made is the raw error.
    /// </summary>
    public async Task SaveUploadAsync(Stream content, string fileName, CancellationToken ct)
    {
        var fsys = NewBackupsFilesystem();
        var folder = Directory.CreateDirectory(Path.Combine(_s.DataDir, TempDirName)).FullName;
        var partial = Path.Combine(folder, "sb_upload_" + Ids.NewId(10));
        try
        {
            await using (var file = File.Create(partial)) await content.CopyToAsync(file, ct);
            var upload = FileUpload.FromPathGo(partial);
            upload.OriginalName = fileName;
            upload.Name = await Filesystem.NormalizeNameAsync(upload.Reader, fileName);
            // PocketBase's UploadedFileMimeType(["application/zip"]): the detected type or one of its aliases.
            var type = upload.DetectType();
            if (!type.Is("application/zip"))
                throw new ApiException(400, "An error occurred while validating the submitted data.", new Dictionary<string, FieldError>
                {
                    ["file"] = ("validation_invalid_mime_type", $"\"{upload.Name}\" mime type must be one of: application/zip."),
                });
            bool exists;
            try { exists = await fsys.ExistsAsync(fileName); }
            catch (GoNetError) { exists = true; }
            if (exists) throw NameExists();
            try { await fsys.UploadFileAsync(upload, upload.OriginalName); }
            catch (GoNetError ex) { throw new ApiException(400, "Failed to upload backup.") { Details = ex.Message }; }
        }
        finally
        {
            fsys.Close();
            if (File.Exists(partial)) File.Delete(partial);
        }
    }

    public static ApiException NameExists() => new(400, "An error occurred while validating the submitted data.",
        new Dictionary<string, FieldError> { ["file"] = ("validation_backup_name_exists", "Backup file with the specified name already exists.") });

    // PocketBase's check and set of StoreKeyActiveBackup; the flag makes the check and the set one step.
    private void Enter(string name, Func<Exception> busy)
    {
        var store = _s.App.Store();
        if (store.Has(ActiveBackupKey) || Interlocked.CompareExchange(ref _busy, 1, 0) != 0) throw busy();
        store.Set(ActiveBackupKey, name);
    }

    private void Exit()
    {
        _s.App.Store().Remove(ActiveBackupKey);
        Volatile.Write(ref _busy, 0);
    }
}
