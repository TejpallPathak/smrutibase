using System.Text;
using SmrutiBase.Mail;

namespace SmrutiBase;

/// <summary>
/// Named values for a filter's <c>{:name}</c> placeholders and for <see cref="DbQuery.Bind"/> (PocketBase's dbx.Params):
/// <c>new DbParams { ["title"] = "lorem", ["visible"] = true }</c>.
/// </summary>
public sealed class DbParams : Dictionary<string, object?>
{
    public DbParams() : base(StringComparer.Ordinal) { }
}

// The app's finders, settings and logger, ported from PocketBase's core/record_query.go, core_collection_query.go,
// core/external_auth_query.go and core/base.go.
public sealed partial class SmrutiApp
{
    private AppLogger? _logger;

    /// <summary>
    /// The app's settings (PocketBase's <c>app.Settings()</c>): the live object, so a change shows at once; store it
    /// with <see cref="SaveAsync(AppSettings)"/>.
    /// </summary>
    public AppSettings Settings() => State.Settings.Current;

    /// <summary>
    /// A mail client with the current mail settings (PocketBase's <c>app.NewMailClient()</c>): SMTP when smtp.enabled,
    /// otherwise the system's sendmail. Its sends fire <see cref="OnMailerSend"/>.
    /// </summary>
    public MailClient NewMailClient()
    {
        var smtp = Settings().Smtp;
        return new MailClient(this, !smtp.Enabled ? null : new SmtpSettings
        {
            Enabled = true, Host = smtp.Host, Port = smtp.Port, Username = smtp.Username, Password = smtp.Password,
            Tls = smtp.Tls, AuthMethod = smtp.AuthMethod, LocalName = smtp.LocalName,
        });
    }

    /// <summary>
    /// Raw SQL on the app's database (PocketBase's <c>app.DB()</c>): <c>app.DB().NewQuery("SELECT ... WHERE x = {:x}")
    /// .Bind(new DbParams { ["x"] = 1 }).AllAsync()</c>. Writes made here skip the record hooks and realtime events.
    /// </summary>
    public AppDb DB() => new(State.Data);

    /// <summary>The app's logger (PocketBase's <c>app.Logger()</c>): entries go to the logs, which the admin UI shows.</summary>
    public AppLogger Logger() => _logger ??= new AppLogger(this);

    /// <summary>
    /// The records matching a filter, in the API's filter syntax (PocketBase's <c>FindRecordsByFilter</c>). Hidden fields
    /// can be used. <paramref name="sort"/> is the API's sort syntax ("-created,title"); a <paramref name="limit"/> of 0
    /// or less returns every match. Put untrusted values in <paramref name="parameters"/> and refer to them as
    /// <c>{:name}</c> in the filter: each is written into it as a quoted value. Throws <see cref="FilterException"/> for a
    /// filter or sort that can't be read, <see cref="KeyNotFoundException"/> for an unknown collection.
    /// </summary>
    // PocketBase's finders take a collection or its name with the same optional arguments; both forms here change together.
#pragma warning disable RS0026 // Do not add multiple public overloads with optional parameters
    public List<Rec> FindRecordsByFilter(string collectionNameOrId, string filter, string sort = "", int limit = 0, int offset = 0,
        IReadOnlyDictionary<string, object?>? parameters = null) =>
        FindRecordsByFilter(CollectionOrThrow(collectionNameOrId), filter, sort, limit, offset, parameters);

    /// <inheritdoc cref="FindRecordsByFilter(string, string, string, int, int, IReadOnlyDictionary{string, object?}?)"/>
    public List<Rec> FindRecordsByFilter(Collection collection, string filter, string sort = "", int limit = 0, int offset = 0,
        IReadOnlyDictionary<string, object?>? parameters = null)
    {
        ArgumentNullException.ThrowIfNull(collection);
        var q = new SqlQuery();
        var resolver = new RecordResolver(State.Collections, collection, info: null, allowHidden: true, q.P);
        if (!string.IsNullOrEmpty(filter))
        {
            try
            {
                q.Wheres.Add(FilterBuilder.BuildExpr(parameters is null ? filter : ReplacePlaceholders(filter, parameters), resolver));
            }
            catch (FilterException ex)
            {
                throw new FilterException("invalid filter expression: " + ex.Message);
            }
        }
        if (!string.IsNullOrEmpty(sort))
        {
            foreach (var (name, direction) in FilterBuilder.ParseSort(sort))
                q.Orders.Add(FilterBuilder.SortExpr(name, direction, resolver));
        }
        resolver.UpdateQuery(q);
        return State.Records.Query(collection, q, limit > 0 ? limit : -1, Math.Max(offset, 0));
    }

    /// <summary>The first record matching a filter, or null (PocketBase's <c>FindFirstRecordByFilter</c>; see <see cref="FindRecordsByFilter(string, string, string, int, int, IReadOnlyDictionary{string, object?}?)"/>).</summary>
    public Rec? FindFirstRecordByFilter(string collectionNameOrId, string filter, IReadOnlyDictionary<string, object?>? parameters = null) =>
        FindRecordsByFilter(collectionNameOrId, filter, "", 1, 0, parameters).FirstOrDefault();

    /// <inheritdoc cref="FindFirstRecordByFilter(string, string, IReadOnlyDictionary{string, object?}?)"/>
    public Rec? FindFirstRecordByFilter(Collection collection, string filter, IReadOnlyDictionary<string, object?>? parameters = null) =>
        FindRecordsByFilter(collection, filter, "", 1, 0, parameters).FirstOrDefault();
#pragma warning restore RS0026

    /// <summary>The records with these ids, in no set order (PocketBase's <c>FindRecordsByIds</c>).</summary>
    public List<Rec> FindRecordsByIds(string collectionNameOrId, IEnumerable<string> ids)
    {
        var c = CollectionOrThrow(collectionNameOrId);
        var q = new SqlQuery();
        var names = ids.Select(id => q.P.Add(id)).ToList();
        q.Wheres.Add(names.Count == 0 ? "0=1" : Sql.Col(c.Name, "id") + " IN (" + string.Join(", ", names) + ")");
        return State.Records.Query(c, q, -1, 0);
    }

    /// <summary>
    /// The first record whose field <paramref name="key"/> equals <paramref name="value"/>, or null (PocketBase's
    /// <c>FindFirstRecordByData</c>): null matches an empty column, a list matches any of its values. Throws for a key
    /// that isn't a field.
    /// </summary>
    public Rec? FindFirstRecordByData(string collectionNameOrId, string key, object? value)
    {
        var c = CollectionOrThrow(collectionNameOrId);
        if (c.GetField(key) is null) throw new ArgumentException("invalid or missing field " + key);
        var q = new SqlQuery();
        q.Wheres.Add(HashExp(q.P, Sql.Q(Go.Columnify(key)), value));
        return State.Records.Query(c, q, 1, 0).FirstOrDefault();
    }

    /// <summary>The external (OAuth2) auths linked to an auth record, newest first (PocketBase's <c>FindAllExternalAuthsByRecord</c>).</summary>
    public List<Rec> FindAllExternalAuthsByRecord(Rec authRecord)
    {
        ArgumentNullException.ThrowIfNull(authRecord);
        var c = CollectionOrThrow(AuthRecords.ExternalAuthsId);
        var q = new SqlQuery();
        q.Wheres.Add("`collectionRef` = " + q.P.Add(authRecord.Collection.Id));
        q.Wheres.Add("`recordRef` = " + q.P.Add(authRecord.Id));
        q.Orders.Add("`created` DESC");
        return State.Records.Query(c, q, -1, 0);
    }

    /// <summary>
    /// Every collection, or those of the given types ("base", "auth", "view"), in the order they were created
    /// (PocketBase's <c>FindAllCollections</c>). Each is a copy: change it and save it to apply a change.
    /// </summary>
    public List<Collection> FindAllCollections(params string[] types)
    {
        var wanted = types.Where(t => t.Length > 0).ToHashSet(StringComparer.Ordinal);
        var result = new List<Collection>();
        using var lease = State.Data.Read();
        using var cmd = Db.Command(lease.Connection, null, "SELECT `id` FROM `_collections` ORDER BY `rowid` ASC");
        using var r = cmd.ExecuteReader();
        while (r.Read())
            if (State.Collections.Find(r.GetString(0)) is { } c && (wanted.Count == 0 || wanted.Contains(c.Type))) result.Add(c.Clone());
        return result;
    }

    private Collection CollectionOrThrow(string nameOrId) =>
        State.Collections.Find(nameOrId) ?? throw new KeyNotFoundException("sql: no rows in result set");

    // dbx.HashExp for one column: IS NULL for null, IN for a list (0=1 when empty), = otherwise.
    internal static string HashExp(SqlParams p, string column, object? value)
    {
        value = GoCast.Plain(value);
        switch (value)
        {
            case null: return column + " IS NULL";
            case string or byte[]: return column + "=" + p.Add(value);
            // a date as the date fields store it
            case GoInstant or DateTime or DateTimeOffset: return column + "=" + p.Add(GoDate.Format(GoDate.ParseDateTime(value)));
            case System.Collections.IEnumerable items:
                var names = new List<string>();
                foreach (var item in items) names.Add(p.Add(GoCast.Plain(item)));
                return names.Count == 0 ? "0=1" : names.Count == 1 ? column + "=" + names[0] : column + " IN (" + string.Join(", ", names) + ")";
            default: return column + "=" + p.Add(value);
        }
    }

    /// <summary>
    /// search.FilterData's placeholder step: each <c>{:name}</c> becomes its value, in one pass. Numbers and bools are
    /// written as they are, null as null, anything else as a quoted text (cast.ToString, or JSON when that fails).
    /// </summary>
    internal static string ReplacePlaceholders(string raw, IReadOnlyDictionary<string, object?> parameters)
    {
        if (parameters.Count == 0) return raw;
        var replacements = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in parameters) replacements["{:" + key + "}"] = Replacement(key, value);
        var sb = new StringBuilder(raw.Length);
        for (var i = 0; i < raw.Length;)
        {
            if (raw[i] == '{' && i + 1 < raw.Length && raw[i + 1] == ':' && Match(raw, i) is { } m)
            {
                sb.Append(replacements[m]);
                i += m.Length;
                continue;
            }
            sb.Append(raw[i]);
            i++;
        }
        return sb.ToString();

        // the placeholder that starts here (the shortest, when one key holds "}")
        string? Match(string s, int at)
        {
            for (var end = s.IndexOf('}', at); end >= 0; end = s.IndexOf('}', end + 1))
                if (replacements.ContainsKey(s[at..(end + 1)])) return s[at..(end + 1)];
            return null;
        }
    }

    private static string Replacement(string key, object? value)
    {
        value = GoCast.Plain(value);
        switch (value)
        {
            case null: return "null";
            case bool or double or float or long or int or short or sbyte or ulong or uint or ushort or byte: return GoCast.ToString(value);
        }
        if (!GoCast.TryToString(value, out var text))
            text = GoJsonWriter.TryMarshal(value) ?? throw new FilterException($"failed to serialize param {Go.Quote(key)}");
        return GoMime.Quote(text);
    }
}
