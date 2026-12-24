using System.Text;
using System.Text.Json;

namespace SmrutiBase;

/// <summary>
/// PocketBase's core.Log, one row of the logs table in auxiliary.db, as a program or script reads, changes and saves it
/// (<c>$app.findLogById</c>, <c>$app.auxSave</c>). The server writes its own entries in batches (<see cref="ActivityLog"/>).
/// </summary>
internal sealed class LogEntry : IModel, IGoJsonMarshaler
{
    public const string LogsTable = "_logs";
    private const int DefaultMaxDataSize = 16 << 10, MaxMessageSize = 8000;

    public string Id { get; set; } = "";
    public GoInstant Created { get; set; } = GoInstant.Zero;
    public GoJsonMap Data { get; set; } = new(null);
    public string Message { get; set; } = "";
    public long Level { get; set; }

    /// <summary>The id the row was last read or saved with (PocketBase's BaseModel.LastSavedPK); empty for a new one.</summary>
    public string LastSavedPK { get; private set; } = "";

    public string TableName => LogsTable;
    public string PK => Id;
    public bool IsNew => LastSavedPK.Length == 0;
    public void MarkAsNew() => LastSavedPK = "";
    public void MarkAsNotNew() => LastSavedPK = Id;
    public IReadOnlyList<string> HookTags => [LogsTable];

    /// <summary>A row as dbx scans it into the struct.</summary>
    public static LogEntry From(DbxNullStringMap row)
    {
        var log = new LogEntry
        {
            Id = row.GetValueOrDefault("id") ?? "",
            Created = GoDate.ParseDateTime(row.GetValueOrDefault("created") ?? ""),
            Message = row.GetValueOrDefault("message") ?? "",
            Level = GoCast.ToInt64(row.GetValueOrDefault("level") ?? ""),
        };
        object? data = null;
        if (row.GetValueOrDefault("data") is { Length: > 0 } json
            && GoJsonText.Unmarshal(Encoding.UTF8.GetBytes(json), map: true, DbxType.JsonMap.Name, ref data) is { } error)
            throw new DbxError(error);
        log.Data = new GoJsonMap(data as Dictionary<string, object?>);
        log.MarkAsNotNew();
        return log;
    }

    /// <summary>Go's JSON of the struct (its embedded BaseModel's id first).</summary>
    public string MarshalGoJson() => "{\"id\":" + GoJsonWriter.TryMarshal(Id) + ",\"created\":" + GoJsonWriter.TryMarshal(Created) + ",\"data\":" + Data.Json()
        + ",\"message\":" + GoJsonWriter.TryMarshal(Message) + ",\"level\":" + GoJsonWriter.TryMarshal(Level) + "}";

    public static DbxHashExp ById(string id) => new(new Dictionary<string, object?>(StringComparer.Ordinal) { ["id"] = id });

    /// <summary>
    /// PocketBase's Log.DBExport: the columns, with a message over 8,000 bytes cut and data over
    /// <paramref name="maxDataSize"/> bytes (logs.maxDataSize; 0: 16 KB) cut to the members before the limit, marked
    /// with <c>__pb_truncated__</c>.
    /// </summary>
    public Dictionary<string, object?> DbExport(long maxDataSize)
    {
        if (maxDataSize == 0) maxDataSize = DefaultMaxDataSize;
        var message = Encoding.UTF8.GetByteCount(Message) > MaxMessageSize
            ? Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(Message).AsSpan(0, MaxMessageSize))
            : Message;
        var data = Data.Json();
        var raw = Encoding.UTF8.GetBytes(data);
        if (raw.Length > maxDataSize)
        {
            var kept = Members(raw.AsSpan(0, (int)maxDataSize));
            kept["__pb_truncated__"] = true;
            data = new GoJsonMap(kept).Json();
        }
        return new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["id"] = Id, ["created"] = Created, ["level"] = Level, ["message"] = message, ["data"] = data,
        };
    }

    // The members of a JSON object that end before its text was cut.
    private static Dictionary<string, object?> Members(ReadOnlySpan<byte> cut)
    {
        var members = new Dictionary<string, object?>(StringComparer.Ordinal);
        var r = new Utf8JsonReader(cut, isFinalBlock: false, new JsonReaderState(new JsonReaderOptions { MaxDepth = 10_000 }));
        if (!r.Read()) return members;
        while (r.Read() && r.TokenType == JsonTokenType.PropertyName)
        {
            var name = r.GetString()!;
            if (!r.Read()) break;
            var start = (int)r.TokenStartIndex;
            if (!r.TrySkip()) break;
            using var doc = JsonDocument.Parse(cut[start..(int)r.BytesConsumed].ToArray(), new JsonDocumentOptions { MaxDepth = 10_000 });
            members[name] = GoCast.Plain(doc.RootElement);
        }
        return members;
    }
}
