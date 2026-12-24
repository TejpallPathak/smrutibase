using Microsoft.Data.Sqlite;

namespace SmrutiBase;

/// <summary>
/// The <c>_collections</c> and <c>_params</c> tables as PocketBase's init migration creates them (its statement text,
/// which SQLite keeps in <c>sqlite_master</c>, its column order and defaults, and <c>idx__collections_type</c>), and
/// auxiliary.db's <c>_logs</c> as its aux init migration does (with its three indexes), so a script's query, a model
/// insert of a new collection and the schema itself see what they see in PocketBase.
/// Databases made by SmrutiBase before 0.43.1's dbx port (or backups of them) had the tables without the defaults:
/// they are rebuilt once, in one transaction, keeping every row. A PocketBase database already has them as they are.
/// </summary>
internal static class SystemTables
{
    // PocketBase's text, tabs included, as its dbx query writes it ({{_collections}} and [[id]] quoted with backticks).
    private const string CollectionsTable =
        "CREATE TABLE `_collections` (\n"
        + "\t\t\t\t`id`         TEXT PRIMARY KEY DEFAULT ('r'||lower(hex(randomblob(7)))) NOT NULL,\n"
        + "\t\t\t\t`system`     BOOLEAN DEFAULT FALSE NOT NULL,\n"
        + "\t\t\t\t`type`       TEXT DEFAULT \"base\" NOT NULL,\n"
        + "\t\t\t\t`name`       TEXT UNIQUE NOT NULL,\n"
        + "\t\t\t\t`fields`     JSON DEFAULT \"[]\" NOT NULL,\n"
        + "\t\t\t\t`indexes`    JSON DEFAULT \"[]\" NOT NULL,\n"
        + "\t\t\t\t`listRule`   TEXT DEFAULT NULL,\n"
        + "\t\t\t\t`viewRule`   TEXT DEFAULT NULL,\n"
        + "\t\t\t\t`createRule` TEXT DEFAULT NULL,\n"
        + "\t\t\t\t`updateRule` TEXT DEFAULT NULL,\n"
        + "\t\t\t\t`deleteRule` TEXT DEFAULT NULL,\n"
        + "\t\t\t\t`options`    JSON DEFAULT \"{}\" NOT NULL,\n"
        + "\t\t\t\t`created`    TEXT DEFAULT (strftime('%Y-%m-%d %H:%M:%fZ')) NOT NULL,\n"
        + "\t\t\t\t`updated`    TEXT DEFAULT (strftime('%Y-%m-%d %H:%M:%fZ')) NOT NULL\n"
        + "\t\t\t)";

    private const string CollectionsColumns =
        "`id`, `system`, `type`, `name`, `fields`, `indexes`, `listRule`, `viewRule`, `createRule`, `updateRule`, "
        + "`deleteRule`, `options`, `created`, `updated`";

    // PocketBase's migrate2 adds it with IF NOT EXISTS; SQLite keeps the text without those words.
    private const string CollectionsTypeIndex = "CREATE INDEX IF NOT EXISTS idx__collections_type on `_collections` (`type`)";

    private const string ParamsTable =
        "CREATE TABLE `_params` (\n"
        + "\t\t\t`id`      TEXT PRIMARY KEY DEFAULT ('r'||lower(hex(randomblob(7)))) NOT NULL,\n"
        + "\t\t\t`value`   JSON DEFAULT NULL,\n"
        + "\t\t\t`created` TEXT DEFAULT (strftime('%Y-%m-%d %H:%M:%fZ')) NOT NULL,\n"
        + "\t\t\t`updated` TEXT DEFAULT (strftime('%Y-%m-%d %H:%M:%fZ')) NOT NULL\n"
        + "\t\t)";

    private const string ParamsColumns = "`id`, `value`, `created`, `updated`";

    // PocketBase's 1640988000_aux_init.go: the table, then its indexes (the stats group by the hour expression).
    private const string LogsTable =
        "CREATE TABLE `_logs` (\n"
        + "\t\t\t\t\t`id`      TEXT PRIMARY KEY DEFAULT ('r'||lower(hex(randomblob(7)))) NOT NULL,\n"
        + "\t\t\t\t\t`level`   INTEGER DEFAULT 0 NOT NULL,\n"
        + "\t\t\t\t\t`message` TEXT DEFAULT \"\" NOT NULL,\n"
        + "\t\t\t\t\t`data`    JSON DEFAULT \"{}\" NOT NULL,\n"
        + "\t\t\t\t\t`created` TEXT DEFAULT (strftime('%Y-%m-%d %H:%M:%fZ')) NOT NULL\n"
        + "\t\t\t\t)";

    private const string LogsColumns = "`id`, `level`, `message`, `data`, `created`";

    private static readonly string[] LogsIndexes =
    [
        "CREATE INDEX IF NOT EXISTS idx_logs_level on `_logs` (`level`)",
        "CREATE INDEX IF NOT EXISTS idx_logs_message on `_logs` (`message`)",
        "CREATE INDEX IF NOT EXISTS idx_logs_created_hour on `_logs` (strftime('%Y-%m-%d %H:00:00', `created`))",
    ];

    /// <summary>Creates <c>_collections</c> and its type index when missing, or rebuilds SmrutiBase's older table.</summary>
    public static void EnsureCollections(Db db) => db.Write((c, tx) =>
    {
        // SmrutiBase's older table had no default on `type`; PocketBase's has "base"
        switch (ColumnDefault(c, tx, "_collections", "type"))
        {
            case Missing.Table: Exec(c, tx, CollectionsTable); break;
            case null: Rebuild(c, tx, "_collections", CollectionsTable, CollectionsColumns); break;
        }
        Exec(c, tx, CollectionsTypeIndex);
    });

    /// <summary>Creates <c>_params</c> when missing, or rebuilds SmrutiBase's older table.</summary>
    public static void EnsureParams(Db db) => db.Write((c, tx) =>
    {
        // SmrutiBase's older table had '' as the dates' default; PocketBase's has strftime(...)
        switch (ColumnDefault(c, tx, "_params", "created"))
        {
            case Missing.Table: Exec(c, tx, ParamsTable); break;
            case "''": Rebuild(c, tx, "_params", ParamsTable, ParamsColumns); break;
        }
    });

    /// <summary>
    /// Creates auxiliary.db's <c>_logs</c> and its indexes when missing, or rebuilds SmrutiBase's older table (no id
    /// default, '' as the date's default, one index on <c>created</c>, which goes with the old table). The indexes are
    /// made after the rows are copied, which is faster than filling them row by row.
    /// </summary>
    public static void EnsureLogs(Db aux) => aux.Write((c, tx) =>
    {
        switch (ColumnDefault(c, tx, "_logs", "id"))
        {
            case Missing.Table: Exec(c, tx, LogsTable); break;
            case null: Rebuild(c, tx, "_logs", LogsTable, LogsColumns); break;
        }
        foreach (var index in LogsIndexes) Exec(c, tx, index);
    });

    private static class Missing
    {
        public const string Table = "\0no table";
    }

    // The column's default as SQLite keeps it (null for none), or Missing.Table when the table doesn't exist.
    private static string? ColumnDefault(SqliteConnection c, SqliteTransaction tx, string table, string column)
    {
        using var cmd = Db.Command(c, tx, "SELECT `name`, `dflt_value` FROM pragma_table_info(@t)", timed: false);
        cmd.Parameters.AddWithValue("@t", table);
        using var r = cmd.ExecuteReader();
        var any = false;
        string? found = null;
        while (r.Read())
        {
            any = true;
            if (r.GetString(0) == column) found = r.IsDBNull(1) ? null : r.GetString(1);
        }
        return any ? found : Missing.Table;
    }

    // The old table moves aside and the new one takes its rows. legacy_alter_table keeps the rename from rewriting the
    // views that read the table (a view collection over _collections keeps reading the new one) and from checking them.
    private static void Rebuild(SqliteConnection c, SqliteTransaction tx, string table, string create, string columns)
    {
        var old = "_sb_old" + table;
        Exec(c, tx, "PRAGMA legacy_alter_table = ON");
        try
        {
            Exec(c, tx, "ALTER TABLE `" + table + "` RENAME TO `" + old + "`");
            Exec(c, tx, create);
            Exec(c, tx, "INSERT INTO `" + table + "` (" + columns + ") SELECT " + columns + " FROM `" + old + "` ORDER BY rowid");
            Exec(c, tx, "DROP TABLE `" + old + "`");
        }
        finally
        {
            Exec(c, tx, "PRAGMA legacy_alter_table = OFF");
        }
    }

    private static void Exec(SqliteConnection c, SqliteTransaction tx, string sql)
    {
        using var cmd = Db.Command(c, tx, sql, timed: false);
        cmd.ExecuteNonQuery();
    }
}
