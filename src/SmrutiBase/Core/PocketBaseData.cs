using Microsoft.Data.Sqlite;

namespace SmrutiBase;

/// <summary>
/// Data that PocketBase wrote: a stopped server's data folder, or a backup of it (B67). SmrutiBase keeps the same tables,
/// so what is left to do is what a current PocketBase does to an older one's data: the two system migrations that came
/// after version 0.23, under PocketBase's own names. The older ones made the tables that this data already has.
/// </summary>
internal static class PocketBaseData
{
    private const string Init = "1640988000_init.go";

    /// <summary>
    /// PocketBase's system migrations, as its <c>_migrations</c> table names them. SmrutiBase never removes these rows:
    /// without them PocketBase would try to make its tables again.
    /// </summary>
    internal static readonly string[] SystemFiles =
    [
        "1640988000_aux_init.go", Init, "1717233556_v0.23_migrate.go", "1717233557_v0.23_migrate2.go",
        "1717233558_v0.23_migrate3.go", "1717233559_v0.23_migrate4.go", "1763020353_update_default_auth_alert_templates.go",
        "1778828400_normalize_indexes.go",
    ];

    /// <summary>The migrations for data of an older PocketBase (0.23 and newer).</summary>
    internal static MigrationsList Migrations { get; } = CreateMigrations();

    private static MigrationsList CreateMigrations()
    {
        var list = new MigrationsList();
        list.Register(app => ReplaceAuthAlertBody(app, OldAuthAlertBody, NewAuthAlertBody), app => ReplaceAuthAlertBody(app, NewAuthAlertBody, OldAuthAlertBody), SystemFiles[^2]);
        list.Register(NormalizeIndexesAsync, null, SystemFiles[^1]);
        return list;
    }

    /// <summary>
    /// Throws for data of PocketBase 0.22 or older, whose tables have the same names and other columns. PocketBase 0.23
    /// and newer convert it when they start.
    /// </summary>
    internal static void RefuseOld(SqliteConnection c)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM pragma_table_info('_collections') WHERE name = 'schema'";
        if (cmd.ExecuteScalar() is not null) throw new OldPocketBaseException();
    }

    /// <summary>
    /// Writes PocketBase's system migrations down as applied in a database that SmrutiBase made: its tables are those they
    /// make, and without the rows PocketBase would try to make them again and refuse to start. So every data folder can go to
    /// PocketBase, not only one that came from there.
    /// </summary>
    internal static Task MarkAppliedAsync(SmrutiApp app) => app.State.Data.WriteAsync((c, tx) =>
    {
        using var cmd = Db.Command(c, tx, $"INSERT OR IGNORE INTO `{MigrationsRunner.DefaultTable}` (`applied`, `file`) VALUES ($a, $f)");
        cmd.Parameters.AddWithValue("$a", (DateTime.UtcNow - DateTime.UnixEpoch).Ticks / 10); // Go's time.Now().UnixMicro()
        var file = cmd.Parameters.AddWithValue("$f", "");
        foreach (var name in SystemFiles)
        {
            file.Value = name;
            cmd.ExecuteNonQuery();
        }
        return SystemFiles.Length;
    });

    /// <summary>Whether the database has PocketBase's tables as its first migration made them: PocketBase's data, or marked so.</summary>
    internal static bool MadeBy(SmrutiApp app)
    {
        using var r = app.State.Data.Read();
        using var cmd = Db.Command(r.Connection, null, $"SELECT 1 FROM `{MigrationsRunner.DefaultTable}` WHERE `file` = $f");
        cmd.Parameters.AddWithValue("$f", Init);
        return cmd.ExecuteScalar() is not null;
    }

    // ---------------------------------------------------------------- 1763020353_update_default_auth_alert_templates.go

    private const string OldAuthAlertBody =
        "<p>Hello,</p>\n<p>We noticed a login to your {APP_NAME} account from a new location.</p>\n"
        + "<p>If this was you, you may disregard this email.</p>\n"
        + "<p><strong>If this wasn't you, you should immediately change your {APP_NAME} account password to revoke access from all other locations.</strong></p>\n"
        + "<p>\n  Thanks,<br/>\n  {APP_NAME} team\n</p>";

    private static string NewAuthAlertBody => new AuthOptions().AuthAlertTemplate.Body;

    private static async Task ReplaceAuthAlertBody(SmrutiApp app, string old, string body)
    {
        foreach (var c in app.FindAllCollections("auth"))
        {
            if (c.Auth!.AuthAlertTemplate.Body != old) continue;
            c.Auth.AuthAlertTemplate.Body = body;
            await app.SaveAsync(c);
        }
    }

    // ---------------------------------------------------------------- 1778828400_normalize_indexes.go

    // Indexes that exist in the database and not in the collection's list are put into the list (dropped when the
    // collection has the same one under another name); the save makes them again in the normalised form.
    private static async Task NormalizeIndexesAsync(SmrutiApp app)
    {
        foreach (var c in app.FindAllCollections())
        {
            if (c.System || c.IsView) continue;
            var stored = await app.DB()
                .NewQuery("SELECT name, sql FROM sqlite_master WHERE type = 'index' AND tbl_name = {:table} AND sql IS NOT NULL AND name NOT LIKE 'sqlite_autoindex_%'")
                .Bind(new DbParams { ["table"] = c.Name }).AllAsync();
            if (stored.Count == 0 && c.Indexes.Count == 0) continue;

            foreach (var row in stored)
            {
                var missing = IndexDef.Parse((string)row["sql"]!);
                missing.SchemaName = "";
                missing.TableName = c.Name;
                if (c.Indexes.Any(raw => IndexDef.Parse(raw).IndexName is { Length: > 0 } name && name.Equals(missing.IndexName, StringComparison.OrdinalIgnoreCase))) continue;
                var sql = missing.Build();
                if (sql.Length == 0) throw new InvalidOperationException($"failed to build sqlite_master index: {row["sql"]}");
                await app.DB().NewQuery("DROP INDEX [[" + missing.IndexName + "]]").ExecuteAsync();
                // an auth collection always has these two of its own
                if (c.Type == "auth" && missing.Unique && missing.Columns.Count == 1 && missing.Columns[0].Name.ToLowerInvariant() is "tokenkey" or "email") continue;
                if (c.Indexes.Any(raw => SameUnderAnotherName(raw, missing, sql))) continue;
                c.Indexes.Add(sql);
            }
            await app.SaveAsync(c);
        }
    }

    private static bool SameUnderAnotherName(string raw, IndexDef missing, string sql)
    {
        var listed = IndexDef.Parse(raw);
        listed.IndexName = missing.IndexName;
        listed.SchemaName = missing.SchemaName;
        listed.TableName = missing.TableName;
        return listed.Build() == sql;
    }
}

/// <summary>Data of PocketBase 0.22 or older, which SmrutiBase can't read.</summary>
internal sealed class OldPocketBaseException() : InvalidOperationException(
    "the data is from PocketBase 0.22 or older: start a current PocketBase with it once, which converts it");
