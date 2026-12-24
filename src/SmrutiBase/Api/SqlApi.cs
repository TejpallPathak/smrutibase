using System.Diagnostics;
using Microsoft.Data.Sqlite;

namespace SmrutiBase;

/// <summary>
/// <c>POST /api/sql</c> (superusers only), PocketBase's SQL console: runs the text it gets on the data database. A text
/// that starts with a known write keyword runs in one transaction and answers how many rows changed; any other one runs
/// on a reading connection and answers its columns and up to 1,000 rows, every value as text.
/// </summary>
internal static class SqlApi
{
    private const int MaxRows = 1000, TimeoutSeconds = 180;

    private static readonly string[] WritePrefixes = ["INSERT", "CREATE", "UPDATE", "DELETE", "DROP", "DETACH", "ALTER", "REPLACE"];

    private static readonly GoShape Form = GoShape.Struct("apis.runSQLForm", ("query", GoShape.String));

    internal static void Map(RouterGroup api, AppState s) =>
        api.Group("/sql").Bind(Apis.RequireSuperuserAuth()).Post("", e => Run(e, s));

    /// <summary>The body's <c>query</c>: required, at most 5,000 bytes (the view dry run takes the same form).</summary>
    internal static async Task<string> ReadQueryAsync(RequestEvent e, GoShape form)
    {
        using var payload = await RecordsApi.BindFormAsync(e.HttpContext, form);
        var query = payload.String("query");
        if ((query.Length == 0 ? AuthOptions.Required : Forms.LengthError(query, 0, 5000)) is { } error)
            throw ApiException.Validation("An error occurred while validating the submitted data.", "query", error);
        return query;
    }

    private static async Task Run(RequestEvent e, AppState s)
    {
        Req.RequireSuperuser(e.HttpContext);
        var text = await ReadQueryAsync(e, Form);
        var started = Stopwatch.GetTimestamp();
        long affected = 0;
        DbxRows? rows = null;
        try
        {
            // strings.TrimSpace; an empty text is an error of its own
            var query = text.Trim();
            if (query.Length == 0) throw new DbxError("empty query");
            // Not tied to the request: a statement outside a transaction isn't stopped half way when the client leaves.
            var context = GoContext.Background.WithTimeout(TimeoutSeconds);
            if (Array.Exists(WritePrefixes, p => query.StartsWith(p, StringComparison.OrdinalIgnoreCase)))
            {
                await s.App.RunInTransactionAsync(() =>
                {
                    affected = new DbxDb(s.Data, DbxRoute.Nonconcurrent, data: true, context).NewQuery(query).Execute()!.RowsAffected;
                    return Task.CompletedTask;
                });
            }
            else
            {
                // One row more than the answer takes, as PocketBase's loop asks for it before it stops.
                var q = new DbxDb(s.Data, DbxRoute.Concurrent, data: true, context).NewQuery(query);
                q.EndsTransactions = true;
                rows = q.Rows(MaxRows + 1);
                if (rows.IterError is { } error && rows.Data.Count <= MaxRows) throw new DbxError(error);
            }
        }
        catch (Exception ex) when (ex is DbxError or SqliteException)
        {
            throw ApiException.Create(400, "Failed to execute query. Raw error:\n" + (ex is SqliteException sqlite ? Views.SqliteMessage(sqlite) : ex.Message));
        }
        var ms = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        await Respond.Json(e.HttpContext, 200, w =>
        {
            w.WriteStartObject();
            w.WriteNumber("execTime", ms);
            w.WriteNumber("affectedRows", affected);
            w.WriteStartArray("columns");
            for (var i = 0; i < rows?.Columns.Length; i++)
            {
                w.WriteStartObject();
                w.WriteString("name", rows.Columns[i]);
                w.WriteString("type", rows.DeclTypes[i]);
                w.WriteBoolean("nullable", true); // the driver answers true for every column
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteStartArray("rows");
            for (var r = 0; r < Math.Min(rows?.Data.Count ?? 0, MaxRows); r++)
            {
                w.WriteStartArray();
                foreach (var value in rows!.Data[r])
                {
                    if (value is null) w.WriteNullValue();
                    else w.WriteStringValue(value is GoTime t ? t.Rfc3339Nano() : DbxScan.AsString(value)); // Scan into a *string
                }
                w.WriteEndArray();
            }
            w.WriteEndArray();
            w.WriteEndObject();
        });
    }
}
