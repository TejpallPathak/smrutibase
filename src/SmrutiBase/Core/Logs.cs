using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace SmrutiBase;

/// <summary>
/// Request log like PocketBase's activity logger: every entry is queued and written in batches to a separate auxiliary
/// database, so logging never blocks data writes. A batch is written 3 s after the last one, or once 200 entries wait,
/// but not more often than every <see cref="MinPauseMs"/> unless a lot waits: each transaction writes the index pages it
/// touches, so a few large ones cost far less than many of 200 entries (RESULTS section 3.4). No entry is ever dropped. When requests come
/// faster than the disk takes their entries and <see cref="MaxWaitingBytes"/> of them wait, a request waits for room
/// before it ends (PocketBase lets its memory grow instead; decision D21, docs/TASKS.md).
/// </summary>
internal sealed class ActivityLog : IAsyncDisposable
{
    internal readonly record struct Entry(string Id, string Created, int Level, string Message, string Data);

    private readonly Db _aux;
    private readonly SettingsStore _settings;
    private readonly LogQueue _queue = new();
    private readonly SemaphoreSlim _wake = new(0); // a batch is due, or the server stops
    private readonly Task _worker;
    private volatile bool _stopped;

    /// <summary>What may wait for the writer before requests wait too: about 250,000 plain requests.</summary>
    internal const long MaxWaitingBytes = 64 << 20;

    // PocketBase's batch size and interval; the pause between two batches while less than Much waits (an entry still shows
    // sooner than on a quiet server); and the most one transaction takes (about 30,000 entries, a fifth of a second).
    private const int BatchSize = 200, FlushMs = 3_000, MinPauseMs = 1_000;
    private const long Much = 4 << 20, MaxBatchBytes = 8 << 20;

    // BatchHandler.SetLevel: a level a script set, until the settings are loaded again
    private sealed record SetLevelOf(AppSettings Settings, long Level);
    private volatile SetLevelOf? _setLevel;
    private volatile bool _writeNow;

    /// <summary>The lowest level that is kept: the settings' logs.minLevel, or the one a script gave the logger's handler.</summary>
    internal long MinLevel
    {
        get
        {
            var settings = _settings.Current;
            return _setLevel is { } set && ReferenceEquals(set.Settings, settings) ? set.Level : settings.Logs.MinLevel;
        }
        set => _setLevel = new SetLevelOf(_settings.Current, value);
    }

    /// <summary>BatchHandler.WriteAll: what waits is written now, in the background.</summary>
    internal void WriteSoon()
    {
        _writeNow = true;
        _wake.Release();
    }

    private readonly Lock _roomGate = new();
    private TaskCompletionSource? _room; // completed once there is room again

    /// <summary>Dev mode: every entry is printed to stdout as it is logged, whatever its level (PocketBase's printLog).</summary>
    public bool PrintToConsole { get; init; }

    public ActivityLog(Db aux, SettingsStore settings)
    {
        _aux = aux;
        _settings = settings;
        EnsureSchema();
        _worker = Task.Run(RunAsync);
    }

    /// <summary>
    /// Creates the logs table in auxiliary.db as PocketBase does when it is missing, or rebuilds an older build's (at
    /// start, and after a restore).
    /// </summary>
    public void EnsureSchema() => SystemTables.EnsureLogs(_aux);

    /// <summary>
    /// PocketBase's __pbLogsCleanup__ job (every 6 hours): DeleteOldLogs with the time logs.maxDays ago, which deletes
    /// the entries created then or before (all of them when it is 0). Once 50,000 have gone, the file gives the space back.
    /// </summary>
    internal async Task DeleteOldAsync()
    {
        var days = _settings.Current.Logs.MaxDays;
        if (days > 365_000) return; // nothing is that old; also keeps AddDays in range
        _deletedSinceVacuum += await _aux.WriteAsync((conn, tx) =>
        {
            using var cmd = Db.Command(conn, tx, "DELETE FROM `_logs` WHERE `created` <= $before");
            cmd.Parameters.AddWithValue("$before", Ids.Format(DateTime.UtcNow.AddDays(-days)));
            return cmd.ExecuteNonQuery();
        });
        if (_deletedSinceVacuum < 50_000) return;
        _deletedSinceVacuum = 0;
        _aux.Exec("VACUUM");
    }

    /// <summary>
    /// PocketBase's logsTruncate (<c>DELETE /api/logs</c>): every stored entry goes at once, without hooks, and the file
    /// gives the space back. Entries that still wait to be stored are stored after it, as in PocketBase.
    /// </summary>
    internal async Task TruncateAsync(RequestEvent e)
    {
        try { _aux.Exec("DELETE FROM `_logs`"); }
        catch (SqliteException ex)
        {
            throw new ApiException(500, "Failed to truncate all logs.") { Details = Views.SqliteMessage(ex) };
        }
        try { _aux.Exec("VACUUM"); }
        catch (SqliteException ex) { e.App.Logger().Warn("Failed to VACUUM aux database", "error", Views.SqliteMessage(ex)); }
        await e.NoContent(204);
    }

    private long _deletedSinceVacuum; // only the clean-up job, which doesn't run twice at once, uses it

    /// <summary>
    /// PocketBase's __pbAppLoggerOnSettingsReload__ handler: entries older than logs.maxDays or below logs.minLevel go
    /// at once, and the space is reclaimed when logging is off.
    /// </summary>
    internal void OnSettingsReload()
    {
        var logs = _settings.Current.Logs;
        // Nothing is older than about 1,000 years (this also keeps AddDays in range).
        var before = logs.MaxDays > 365_000 ? "" : Ids.Format(DateTime.UtcNow.AddDays(-logs.MaxDays));
        _aux.Exec($"DELETE FROM `_logs` WHERE `created` <= '{before}' OR `level` < {logs.MinLevel.ToString(System.Globalization.CultureInfo.InvariantCulture)}");
        if (logs.MaxDays == 0) _aux.Exec("VACUUM");
    }

    /// <summary>
    /// PocketBase's logRequest: a failed request (one that ended with an error) is logged at ERROR (8) with the error's
    /// message and details, any other at INFO (0). The status is the written one, else the error's.
    /// </summary>
    internal Task AddAsync(RequestEvent e, long startTimestamp, Exception? error)
    {
        var options = _settings.Current.Logs;
        if (options.MaxDays == 0) return Task.CompletedTask;
        var ctx = e.HttpContext;
        var api = error is null ? null : ApiException.From(error);
        var status = e.Status is > 0 and var written ? written : api?.Status ?? 0;
        // PocketBase 0.43 logs an error, an answer of 400 or more, and a request that wrote nothing as errors.
        var level = error is not null || status == 0 || status >= 400 ? 8 : 0;
        if (level < MinLevel && !PrintToConsole) return Task.CompletedTask;
        var req = ctx.Request;
        var execMs = Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds;
        var auth = Req.Auth(ctx);
        var url = req.Path.Value + req.QueryString.Value;
        var remoteIp = options.LogIP ? SettingsStore.RemoteIp(ctx) : "";
        var meta = e.Get(Apis.RequestEventKeyLogMeta) as System.Text.Json.Nodes.JsonNode;
        var text = EntryText.ForThread;
        text.Message(req.Method, " ", url);
        var w = text.Data();
        // Keys in alphabetical order, as PocketBase stores them.
        w.WriteStartObject();
        w.WriteString("auth", auth?.Collection.Name ?? "");
        if (options.LogAuthId && auth is not null) w.WriteString("authId", auth.Record.Id);
        if (api is not null) api.WriteLogDetails(w, "details");
        // A script's own error as goja writes it (with where it was thrown).
        if (error is not null) w.WriteString("error", api?.Message ?? (error is ScriptException script ? script.GoText : error.Message));
        w.WriteNumber("execTime", Math.Round(execMs, 4));
        if (meta is not null)
        {
            w.WritePropertyName("meta");
            meta.WriteTo(w);
        }
        w.WriteString("method", req.Method);
        w.WriteString("referer", req.Headers.Referer.ToString());
        if (options.LogIP) w.WriteString("remoteIP", remoteIp);
        w.WriteNumber("status", status);
        w.WriteString("type", "request");
        w.WriteString("url", url);
        w.WriteString("userAgent", req.Headers.UserAgent.ToString());
        if (options.LogIP) w.WriteString("userIP", _settings.RealIp(ctx, remoteIp));
        w.WriteEndObject();
        if (_queue.Bytes >= MaxWaitingBytes) return EnqueueWhenRoomAsync(level, text.MessageBytes.ToArray(), text.DataBytes.ToArray());
        Enqueue(level, text.MessageBytes, text.DataBytes);
        return Task.CompletedTask;
    }

    /// <summary>A thread's buffer for the entry it is writing: the message, then the data's JSON.</summary>
    private sealed class EntryText
    {
        [ThreadStatic] private static EntryText? t_current;

        private ArrayBufferWriter<byte> _buffer = new(1024);
        private Utf8JsonWriter? _json;
        private int _message;

        public static EntryText ForThread => t_current ??= new();

        public void Message(params ReadOnlySpan<string?> parts)
        {
            if (_buffer.Capacity > 1 << 16) (_buffer, _json) = (new(1024), null); // a rare large entry's
            _buffer.ResetWrittenCount();
            foreach (var part in parts) Encoding.UTF8.GetBytes(part, _buffer);
            _message = _buffer.WrittenCount;
        }

        /// <summary>Writes the data's JSON, after the message.</summary>
        public Utf8JsonWriter Data()
        {
            if (_json is null) _json = new Utf8JsonWriter(_buffer, GoJsonEncoder.Options);
            else _json.Reset(_buffer);
            return _json;
        }

        public ReadOnlySpan<byte> MessageBytes => _buffer.WrittenSpan[.._message];

        public ReadOnlySpan<byte> DataBytes
        {
            get
            {
                _json!.Flush();
                return _buffer.WrittenSpan[_message..];
            }
        }
    }

    // Only a request waits (it holds no lock here). An app's own entry goes in at once: it may be logged inside a
    // transaction on auxiliary.db, which the writer needs to make room.
    private async Task EnqueueWhenRoomAsync(int level, byte[] message, byte[] data)
    {
        while (true)
        {
            Task room;
            lock (_roomGate)
            {
                if (_queue.Bytes < MaxWaitingBytes) break;
                room = (_room ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
            }
            await room;
        }
        Enqueue(level, message, data);
    }

    // The writer is done with a block's entries, stored or not.
    private void Release(LogQueue.Block block)
    {
        _queue.Free(block);
        if (_queue.Bytes >= MaxWaitingBytes) return;
        TaskCompletionSource? room;
        lock (_roomGate) (room, _room) = (_room, null);
        room?.TrySetResult();
    }

    // Dev mode prints every entry; the table keeps those at logs.minLevel or above, while logs.maxDays isn't 0.
    private void Enqueue(int level, ReadOnlySpan<byte> message, ReadOnlySpan<byte> data)
    {
        if (PrintToConsole) Print(level, Encoding.UTF8.GetString(message), Encoding.UTF8.GetString(data));
        var options = _settings.Current.Logs;
        if (options.MaxDays == 0 || level < MinLevel) return;
        var (count, bytes) = _queue.Add(level, message, data);
        // the writer sleeps until one of these is reached
        if (count == BatchSize || (bytes >= Much && bytes - message.Length - data.Length - 64 < Much)) _wake.Release();
    }

    private void Enqueue(int level, string message, string data)
    {
        var text = EntryText.ForThread;
        text.Message(message);
        text.Data().WriteRawValue(data, skipInputValidation: true);
        Enqueue(level, text.MessageBytes, text.DataBytes);
    }

    /// <summary>
    /// PocketBase's printLog (dev mode): the level and the message, then for a request its error and details (Go's %v
    /// of each), for any other entry its data as JSON.
    /// </summary>
    private static void Print(int level, string message, string data)
    {
        var (label, labelColor, color) = level switch
        {
            -4 => ("DEBUG ", "1;90", "37"),
            0 => ("INFO ", "1;37", "37"),
            4 => ("WARN ", "1;33", "33"),
            8 => ("ERROR ", "1;31", "31"),
            _ => ($"[{level.ToString(System.Globalization.CultureInfo.InvariantCulture)}] ", "1;36", "36"),
        };
        var sb = new System.Text.StringBuilder();
        sb.Append(GoColor.Paint(labelColor, label)).Append(GoColor.Paint(color, message)).Append('\n');
        using var doc = Json.Parse(data);
        var root = doc.RootElement;
        if (root.TryGetProperty("type", out var type) && type.ValueKind == System.Text.Json.JsonValueKind.String && type.GetString() == "request")
        {
            var padding = 0;
            foreach (var key in (ReadOnlySpan<string>)["error", "details"])
            {
                if (!root.TryGetProperty(key, out var v) || v.ValueKind == System.Text.Json.JsonValueKind.Null) continue;
                sb.Append(GoColor.Paint("91", new string(' ', padding) + "└─ " + GoValue(v))).Append('\n');
                padding += 3;
            }
        }
        else if (root.ValueKind == System.Text.Json.JsonValueKind.Object && root.EnumerateObject().Any())
        {
            sb.Append(GoColor.Paint("90", "└─ " + data)).Append('\n');
        }
        Console.Out.Write(sb.ToString());
    }

    // Go's %v of a decoded JSON value: a map as "map[k:v ...]" with sorted keys, a list as "[a b]", null as "<nil>".
    private static string GoValue(System.Text.Json.JsonElement v) => v.ValueKind switch
    {
        System.Text.Json.JsonValueKind.String => v.GetString()!,
        System.Text.Json.JsonValueKind.Object => "map[" + string.Join(' ', v.EnumerateObject()
            .OrderBy(p => p.Name, StringComparer.Ordinal).Select(p => p.Name + ":" + GoValue(p.Value))) + "]",
        System.Text.Json.JsonValueKind.Array => "[" + string.Join(' ', v.EnumerateArray().Select(GoValue)) + "]",
        System.Text.Json.JsonValueKind.Null => "<nil>",
        _ => v.GetRawText(),
    };

    /// <summary>
    /// An application log entry, as PocketBase's app.Logger() writes one: level -4 debug, 0 info, 4 warn, 8 error, and
    /// the attributes as the data object (keys sorted, as Go writes a map).
    /// </summary>
    public void AddApp(int level, string message, params (string Key, string Value)[] data)
    {
        var options = _settings.Current.Logs;
        if ((options.MaxDays == 0 || level < MinLevel) && !PrintToConsole) return;
        var json = Json.Write(w =>
        {
            w.WriteStartObject();
            foreach (var (key, value) in data.OrderBy(x => x.Key, StringComparer.Ordinal)) w.WriteString(key, value);
            w.WriteEndObject();
        });
        Enqueue(level, message, json);
    }

    /// <summary>An app log entry with its data object already written (<see cref="AppLogger"/>).</summary>
    internal void AddAppJson(int level, string message, string data) => Enqueue(level, message, data);

    /// <summary>
    /// BatchHandler.Handle: an entry of any level (dev mode keeps only those at the minimum or above), with a time of its
    /// own; without one its <c>created</c> is empty, as Go's zero time.
    /// </summary>
    internal void AddRecord(int level, string message, string data, DateTime? created)
    {
        if (PrintToConsole)
        {
            Print(level, message, data);
            if (level < MinLevel) return;
        }
        if (_settings.Current.Logs.MaxDays == 0) return;
        var (count, _) = _queue.Add(level, Encoding.UTF8.GetBytes(message), Encoding.UTF8.GetBytes(data), created?.Ticks ?? 0);
        if (count == BatchSize) _wake.Release();
    }

    /// <summary>
    /// An app log entry whose one data value is a map of texts, as Go's slog writes a map[string]error: an object of
    /// the error texts, keys sorted.
    /// </summary>
    public void AddAppMap(int level, string message, string key, IEnumerable<(string Key, string Value)> map)
    {
        var options = _settings.Current.Logs;
        if ((options.MaxDays == 0 || level < MinLevel) && !PrintToConsole) return;
        var json = Json.Write(w =>
        {
            w.WriteStartObject();
            w.WriteStartObject(key);
            foreach (var (k, v) in map.OrderBy(x => x.Key, StringComparer.Ordinal)) w.WriteString(k, v);
            w.WriteEndObject();
            w.WriteEndObject();
        });
        Enqueue(level, message, json);
    }

    // How long until the next batch is written, in milliseconds.
    private long Due(long lastWrite)
    {
        if (_stopped || _writeNow || _queue.Bytes >= Much) return 0;
        return lastWrite + (_queue.Count >= BatchSize ? MinPauseMs : FlushMs) - Environment.TickCount64;
    }

    /// <summary>
    /// PocketBase's batch log handler, with a pause between two batches. A write that fails (a full disk) loses its
    /// entries, as in PocketBase, and the next one is tried.
    /// </summary>
    private async Task RunAsync()
    {
        var lastWrite = Environment.TickCount64;
        while (true)
        {
            // Asleep until a batch is due, not woken for each entry.
            while (Due(lastWrite) is > 0 and var wait) await _wake.WaitAsync((int)wait);
            var stopping = _stopped; // read before the queue: what was queued before the stop is written
            _writeNow = false;
            if (_queue.Count > 0) await WriteAsync();
            if (stopping && _queue.Count == 0) return;
            lastWrite = Environment.TickCount64;
        }
    }

    // One transaction with the entries that wait now, up to MaxBatchBytes.
    private async Task WriteAsync()
    {
        var taken = 0;
        try
        {
            await _aux.WriteAsync((conn, tx) =>
            {
                using var insert = new Insert(conn, tx);
                var off = _settings.Current.Logs.MaxDays == 0; // logging was switched off while these waited
                for (long bytes = 0; bytes < MaxBatchBytes && _queue.Take() is { } block;)
                {
                    bytes += block.Length;
                    taken += block.Count;
                    try
                    {
                        for (var at = 0; !off && LogQueue.Next(block, ref at, out var e);) insert.Run(e);
                    }
                    finally
                    {
                        Release(block); // SQLite has its own copy
                    }
                }
                return 0;
            });
        }
        catch (Exception ex)
        {
            // nothing was taken when the transaction or its statement couldn't start: that batch is given up too, or it
            // would be tried for ever
            for (long bytes = taken > 0 ? MaxBatchBytes : 0; bytes < MaxBatchBytes && _queue.Take() is { } block;)
            {
                bytes += block.Length;
                taken += block.Count;
                Release(block);
            }
            Console.Error.Write($"{SmrutiApp.GoLogTime()} Failed to write {taken} log entries: {ex.Message}\n");
        }
    }

    // The INSERT, with the texts bound as they are. In dev mode it goes through a command, which prints it.
    private sealed class Insert : IDisposable
    {
        private const string Sql = "INSERT INTO `_logs` (id, created, level, message, data) VALUES ($i, $c, $l, $m, $d)";
        private readonly Microsoft.Data.Sqlite.SqliteConnection _conn;
        private readonly Microsoft.Data.Sqlite.SqliteTransaction _tx;
        private readonly SQLitePCL.sqlite3_stmt? _statement;
        private readonly byte[] _id = new byte[15], _created = new byte[24];
        private long _createdMs = -1;
        private static int s_sequence;

        public Insert(Microsoft.Data.Sqlite.SqliteConnection conn, Microsoft.Data.Sqlite.SqliteTransaction tx)
        {
            (_conn, _tx) = (conn, tx);
            Encoding.ASCII.GetBytes(Ids.NewId(3), _id.AsSpan(12));
            if (!Db.PrintSql) Check(SQLitePCL.raw.sqlite3_prepare_v2(conn.Handle, Sql, out _statement));
        }

        public void Run(in LogQueue.Entry e)
        {
            var time = e.Created > 0 ? e.Created : DateTime.UtcNow.Ticks;
            if (time / TimeSpan.TicksPerMillisecond != _createdMs)
            {
                _createdMs = time / TimeSpan.TicksPerMillisecond;
                var created = new DateTime(time, DateTimeKind.Utc);
                Encoding.ASCII.GetBytes(Ids.Format(created), _created);
                Base36(new DateTimeOffset(created).ToUnixTimeMilliseconds(), _id.AsSpan(0, 9));
            }
            Base36(s_sequence = (s_sequence + 1) % (36 * 36 * 36), _id.AsSpan(9, 3));
            if (_statement is null)
            {
                using var cmd = Db.Command(_conn, _tx, Sql);
                cmd.Parameters.AddWithValue("$i", Encoding.ASCII.GetString(_id));
                cmd.Parameters.AddWithValue("$c", e.Created > 0 ? Encoding.ASCII.GetString(_created) : "");
                cmd.Parameters.AddWithValue("$l", e.Level);
                cmd.Parameters.AddWithValue("$m", Encoding.UTF8.GetString(e.Message));
                cmd.Parameters.AddWithValue("$d", Encoding.UTF8.GetString(e.Data));
                cmd.ExecuteNonQuery();
                return;
            }
            Check(SQLitePCL.raw.sqlite3_bind_text(_statement, 1, _id));
            Check(SQLitePCL.raw.sqlite3_bind_text(_statement, 2, e.Created > 0 ? _created : []));
            Check(SQLitePCL.raw.sqlite3_bind_int(_statement, 3, e.Level));
            Check(SQLitePCL.raw.sqlite3_bind_text(_statement, 4, e.Message));
            Check(SQLitePCL.raw.sqlite3_bind_text(_statement, 5, e.Data));
            var result = SQLitePCL.raw.sqlite3_step(_statement);
            if (result != SQLitePCL.raw.SQLITE_DONE) Check(result == SQLitePCL.raw.SQLITE_ROW ? SQLitePCL.raw.SQLITE_ERROR : result);
            Check(SQLitePCL.raw.sqlite3_reset(_statement));
        }

        // An entry's id has the length and the letters of PocketBase's, but starts with its time: 9 characters of
        // milliseconds, 3 of a sequence (so no two entries of a millisecond are the same) and 3 random ones for each
        // batch. New ids go to the end of the id's index; random ones each change another page of it, which cost most of
        // the time and the disk writes of an entry (RESULTS section 3.4).
        private static void Base36(long value, Span<byte> to)
        {
            for (var i = to.Length - 1; i >= 0; i--, value /= 36) to[i] = "0123456789abcdefghijklmnopqrstuvwxyz"u8[(int)(value % 36)];
        }

        private void Check(int result)
        {
            if (result != SQLitePCL.raw.SQLITE_OK) Microsoft.Data.Sqlite.SqliteException.ThrowExceptionForRC(result, _conn.Handle);
        }

        public void Dispose()
        {
            if (_statement is not null) SQLitePCL.raw.sqlite3_finalize(_statement);
        }
    }

    /// <summary>The fields a logs filter or sort may use (PocketBase's logFilterFields).</summary>
    private static readonly string[] LogFilterFields = ["id", "created", "level", "message", "data", @"^data\.[\w\.\:]*\w+$"];

    private static string Where(HttpContext ctx, SqlParams p, out string orderBy)
    {
        var q = new SqlQuery(p);
        try
        {
            FilterBuilder.ApplyListQuery(q, new SimpleFieldResolver(p, LogFilterFields),
                Req.First(ctx.Request.Query["filter"]), Req.First(ctx.Request.Query["sort"]), "_logs");
        }
        catch (FilterException)
        {
            throw ApiException.BadRequest();
        }
        orderBy = q.OrderSql;
        return q.WhereSql;
    }

    private static void WriteEntry(System.Text.Json.Utf8JsonWriter w, Entry e)
    {
        w.WriteStartObject();
        w.WriteString("created", e.Created);
        w.WritePropertyName("data");
        w.WriteRawValue(e.Data, skipInputValidation: true);
        w.WriteString("id", e.Id);
        w.WriteNumber("level", e.Level);
        w.WriteString("message", e.Message);
        w.WriteEndObject();
    }

    public async Task WriteListAsync(HttpContext ctx)
    {
        Req.RequireSuperuser(ctx);
        var page = Math.Max(1, Req.Int(Req.First(ctx.Request.Query["page"]), 1));
        var perPage = Math.Clamp(Req.Int(Req.First(ctx.Request.Query["perPage"]), 30), 1, 1000);
        var p = new SqlParams();
        var where = Where(ctx, p, out var orderBy);
        var items = new List<Entry>();
        long total;
        using (var lease = _aux.Read())
        {
            using (var cmd = Db.Command(lease.Connection, null,
                       "SELECT id, created, level, message, data FROM `_logs`" + where + (orderBy.Length > 0 ? orderBy : " ORDER BY rowid ASC") + " LIMIT $l OFFSET $o"))
            {
                p.Apply(cmd);
                cmd.Parameters.AddWithValue("$l", perPage);
                cmd.Parameters.AddWithValue("$o", (page - 1) * perPage);
                using var r = cmd.ExecuteReader();
                while (r.Read()) items.Add(new Entry(r.GetString(0), r.GetString(1), r.GetInt32(2), r.GetString(3), r.GetString(4)));
            }
            using var count = Db.Command(lease.Connection, null, "SELECT COUNT(*) FROM `_logs`" + where);
            p.Apply(count);
            total = (long)count.ExecuteScalar()!;
        }
        await Respond.SearchResult(ctx, w =>
        {
            w.WriteStartObject();
            w.WriteStartArray("items");
            foreach (var e in items) WriteEntry(w, e);
            w.WriteEndArray();
            w.WriteNumber("page", page);
            w.WriteNumber("perPage", perPage);
            w.WriteNumber("totalItems", total);
            w.WriteNumber("totalPages", (total + perPage - 1) / perPage);
            w.WriteEndObject();
        });
    }

    public Task WriteOneAsync(HttpContext ctx, string id)
    {
        Req.RequireSuperuser(ctx);
        using var lease = _aux.Read();
        using var cmd = Db.Command(lease.Connection, null, "SELECT id, created, level, message, data FROM `_logs` WHERE id = $id");
        cmd.Parameters.AddWithValue("$id", id);
        using var r = cmd.ExecuteReader();
        if (!r.Read()) throw ApiException.NotFound();
        var e = new Entry(r.GetString(0), r.GetString(1), r.GetInt32(2), r.GetString(3), r.GetString(4));
        return Respond.Json(ctx, 200, w => WriteEntry(w, e));
    }

    /// <summary>
    /// GET /api/logs/stats: request counts per hour, as the dashboard chart uses them. PocketBase's LogsStats groups by
    /// <c>strftime('%Y-%m-%d %H:00:00', created)</c>, the expression of its idx_logs_created_hour index, and writes each
    /// hour as a DateTime (a created value SQLite can't read gives NULL, which a DateTime writes as "").
    /// </summary>
    public Task WriteStatsAsync(HttpContext ctx)
    {
        Req.RequireSuperuser(ctx);
        var p = new SqlParams();
        var where = Where(ctx, p, out _);
        var rows = new List<(string Date, long Total)>();
        using (var lease = _aux.Read())
        using (var cmd = Db.Command(lease.Connection, null,
                   "SELECT strftime('%Y-%m-%d %H:00:00', `created`) AS date, COUNT(*) FROM `_logs`" + where + " GROUP BY date ORDER BY date"))
        {
            p.Apply(cmd);
            using var r = cmd.ExecuteReader();
            while (r.Read()) rows.Add((r.IsDBNull(0) ? "" : r.GetString(0) + ".000Z", r.GetInt64(1)));
        }
        return Respond.Json(ctx, 200, w =>
        {
            w.WriteStartArray();
            foreach (var (date, total) in rows)
            {
                w.WriteStartObject();
                w.WriteString("date", date);
                w.WriteNumber("total", total);
                w.WriteEndObject();
            }
            w.WriteEndArray();
        });
    }

    public async ValueTask DisposeAsync()
    {
        _stopped = true;
        _wake.Release();
        // a full queue takes a few seconds to write
        await _worker.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        if (_worker.IsCompleted) _queue.Dispose();
    }
}
