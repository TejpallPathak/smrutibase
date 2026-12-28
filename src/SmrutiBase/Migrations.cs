using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

namespace SmrutiBase;

/// <summary>One migration (PocketBase's <c>core.Migration</c>): its file name, and what it does and undoes.</summary>
internal sealed class Migration
{
    /// <summary>The name it is recorded under in the <c>_migrations</c> table; the list runs in this name's order.</summary>
    public required string File { get; init; }

    /// <summary>Applies the migration, inside the transaction of the whole run; null does nothing.</summary>
    public Func<SmrutiApp, Task>? Up { get; init; }

    /// <summary>Reverts it, inside the transaction of the whole run; null does nothing.</summary>
    public Func<SmrutiApp, Task>? Down { get; init; }

    /// <summary>For an applied migration: whether to run it again (its record is removed first). Not kept by <see cref="MigrationsList.Copy"/>, as in PocketBase.</summary>
    public Func<SmrutiApp, MigrationsRunner, string, Task<bool>>? ReapplyCondition { get; init; }
}

/// <summary>A list of migrations kept in file-name order (PocketBase's <c>core.MigrationsList</c>).</summary>
internal sealed class MigrationsList
{
    private readonly Lock _lock = new();
    private List<Migration> _list = [];

    /// <summary>The migrations, sorted by file name (a stable sort, so equal names keep their order).</summary>
    public IReadOnlyList<Migration> Items()
    {
        lock (_lock) return _list;
    }

    /// <summary>Adds a migration. Without a file name, the name of the calling source file is used.</summary>
    public void Add(Migration migration, [CallerFilePath] string callerFile = "")
    {
        if (migration.File.Length == 0) migration = new Migration { File = BaseName(callerFile), Up = migration.Up, Down = migration.Down, ReapplyCondition = migration.ReapplyCondition };
        lock (_lock) _list = [.. _list.Append(migration).OrderBy(m => m.File, StringComparer.Ordinal)];
    }

    /// <summary>
    /// Registers a migration (PocketBase's <c>Register(up, down, optFilename)</c>). Its file name is the name of the
    /// source file that calls this, as Go's <c>runtime.Caller</c> gives it: <c>1700000000_create_orders.cs</c>. Pass
    /// <paramref name="file"/> to choose another name.
    /// </summary>
    public void Register(Func<SmrutiApp, Task>? up, Func<SmrutiApp, Task>? down = null, [CallerFilePath] string file = "") =>
        Add(new Migration { File = BaseName(file), Up = up, Down = down });

    /// <summary>Registers every migration of <paramref name="other"/> (their reapply conditions are not kept, as in PocketBase).</summary>
    public void Copy(MigrationsList other)
    {
        foreach (var m in other.Items()) Register(m.Up, m.Down, m.File);
    }

    // The base name of a source path compiled on any OS (CallerFilePath keeps the compiling machine's separators).
    private static string BaseName(string path) => path[(path.LastIndexOfAny(['/', '\\']) + 1)..];
}

/// <summary>
/// The app's migrations (PocketBase's <c>core.AppMigrations</c>). Register each in a module initializer, as a Go
/// migration does in its <c>init()</c>; <c>smrutibase migrate create &lt;name&gt;</c> writes such a file:
/// <code>
/// [ModuleInitializer]
/// internal static void Register() => Migrations.Register(async app => { ... }, async app => { ... });
/// </code>
/// <c>serve</c> applies the pending ones before it starts listening, all in one transaction; the <c>migrate</c>
/// command applies, reverts and lists them.
/// </summary>
public static class Migrations
{
    /// <summary>The app's own migrations.</summary>
    internal static MigrationsList App { get; } = new();

    /// <summary>
    /// SmrutiBase's own schema changes (PocketBase's <c>core.SystemMigrations</c>), applied at every bootstrap. None
    /// yet: the data folder's schema is created when it opens (PocketBase records its 8 system migrations here).
    /// </summary>
    internal static MigrationsList System { get; } = new();

    /// <summary>Registers an app migration; see <see cref="MigrationsList.Register"/>.</summary>
    public static void Register(Func<SmrutiApp, Task>? up, Func<SmrutiApp, Task>? down = null, [CallerFilePath] string file = "") =>
        App.Register(up, down, file);
}

/// <summary>A failed migration run (Go's wrapped error: "failed to apply migration x: ...").</summary>
internal sealed class MigrationException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// Applies and reverts the migrations of a list and keeps the <c>_migrations</c> table (file, applied time in Unix
/// microseconds), a port of PocketBase's <c>core.MigrationsRunner</c>.
/// </summary>
internal sealed partial class MigrationsRunner(SmrutiApp app, MigrationsList migrationsList)
{
    /// <summary>PocketBase's <c>core.DefaultMigrationsTable</c>.</summary>
    public const string DefaultTable = "_migrations";

    private readonly string _table = DefaultTable;
    private bool _inited;

    /// <summary>
    /// Runs a command, as <c>smrutibase migrate</c> does: <c>up</c> (the default) applies the pending migrations,
    /// <c>down [n]</c> reverts the last n (1; a negative n reverts them all) after a yes/no prompt on the console, and
    /// <c>history-sync</c> forgets applied migrations that are no longer in the list.
    /// </summary>
    public async Task RunAsync(params IReadOnlyList<string> args)
    {
        await InitTableAsync();
        var cmd = args.Count > 0 ? args[0] : "up";
        switch (cmd)
        {
            case "up":
            {
                var applied = await UpAsync();
                if (applied.Count == 0) SuperuserCli.Green("No new migrations to apply.");
                else foreach (var file in applied) SuperuserCli.Green("Applied " + file);
                return;
            }
            case "down":
            {
                long toRevertCount = 1;
                if (args.Count > 1)
                {
                    toRevertCount = CastToInt(args[1]);
                    if (toRevertCount < 0) toRevertCount = migrationsList.Items().Count; // revert all applied migrations
                }
                var names = LastAppliedMigrations(toRevertCount);
                var confirm = YesNoPrompt($"\n{string.Join("\n", names)}\nDo you really want to revert the last {toRevertCount} applied migration(s)?", false);
                if (!confirm)
                {
                    Console.WriteLine("The command has been cancelled");
                    return;
                }
                var reverted = await DownAsync(toRevertCount);
                if (reverted.Count == 0) SuperuserCli.Green("No migrations to revert.");
                else foreach (var file in reverted) SuperuserCli.Green("Reverted " + file);
                return;
            }
            case "history-sync":
                await RemoveMissingAppliedMigrationsAsync();
                SuperuserCli.Green($"The {_table} table was synced with the available migrations.");
                return;
            default:
                throw new MigrationException($"unsupported command: {Go.Quote(cmd)}");
        }
    }

    /// <summary>Applies every migration not applied yet, in file-name order and in one transaction; returns their file names.</summary>
    public async Task<IReadOnlyList<string>> UpAsync()
    {
        await InitTableAsync();
        var applied = new List<string>();
        // PocketBase also wraps the run in a transaction on auxiliary.db; SmrutiBase writes logs there through its own
        // queue, outside any transaction, so app migrations never change that database.
        await app.RunInTransactionAsync(async () =>
        {
            foreach (var m in migrationsList.Items())
            {
                if (IsMigrationApplied(m.File))
                {
                    if (m.ReapplyCondition is null) continue; // no need to reapply
                    if (!await m.ReapplyCondition(app, this, m.File)) continue;
                    // the record is written again after the migration runs
                    await SaveRevertedMigrationAsync(m.File);
                }
                if (m.Up is not null)
                {
                    try { await m.Up(app); }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        throw new MigrationException($"failed to apply migration {m.File}: {GoErrorText.Of(ex)}", ex);
                    }
                }
                try { await SaveAppliedMigrationAsync(app, m.File); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    throw new MigrationException($"failed to save applied migration info for {m.File}: {GoErrorText.Of(ex)}", ex);
                }
                applied.Add(m.File);
            }
        });
        return applied;
    }

    /// <summary>Reverts the last <paramref name="toRevertCount"/> applied migrations, newest first, in one transaction; returns their file names.</summary>
    public async Task<IReadOnlyList<string>> DownAsync(long toRevertCount)
    {
        await InitTableAsync();
        var reverted = new List<string>();
        var names = LastAppliedMigrations(toRevertCount);
        await app.RunInTransactionAsync(async () =>
        {
            foreach (var name in names)
                foreach (var m in migrationsList.Items())
                {
                    if (m.File != name) continue;
                    if (toRevertCount - reverted.Count <= 0) return; // revert limit reached
                    if (m.Down is not null)
                    {
                        try { await m.Down(app); }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            throw new MigrationException($"failed to revert migration {m.File}: {GoErrorText.Of(ex)}", ex);
                        }
                    }
                    try { await SaveRevertedMigrationAsync(m.File); }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        throw new MigrationException($"failed to save reverted migration info for {m.File}: {GoErrorText.Of(ex)}", ex);
                    }
                    reverted.Add(m.File);
                }
        });
        return reverted;
    }

    /// <summary>Removes the records of applied migrations that are not in the list (PocketBase's own stay: it needs them).</summary>
    public async Task RemoveMissingAppliedMigrationsAsync()
    {
        var names = migrationsList.Items().Select(m => m.File).Union(PocketBaseData.SystemFiles).ToList();
        await app.State.Data.WriteAsync((c, tx) =>
        {
            // dbx writes an empty IN list as 0=1, so NOT(...) removes every record.
            using var cmd = Db.Command(c, tx, $"DELETE FROM `{_table}` WHERE NOT ({InList("file", names.Count)})");
            AddNames(cmd, names);
            return cmd.ExecuteNonQuery();
        });
    }

    private async Task InitTableAsync()
    {
        if (_inited) return;
        await app.State.Data.WriteAsync((c, tx) =>
        {
            using var cmd = Db.Command(c, tx, $"CREATE TABLE IF NOT EXISTS `{_table}` (file VARCHAR(255) PRIMARY KEY NOT NULL, applied INTEGER NOT NULL)");
            return cmd.ExecuteNonQuery();
        });
        _inited = true;
    }

    private bool IsMigrationApplied(string file)
    {
        using var r = app.State.Data.Read();
        using var cmd = Db.Command(r.Connection, null, $"SELECT (1) FROM `{_table}` WHERE `file`=$f LIMIT 1");
        cmd.Parameters.AddWithValue("$f", file);
        return cmd.ExecuteScalar() is long exists && exists > 0;
    }

    /// <summary>Records a migration as applied now.</summary>
    internal static Task SaveAppliedMigrationAsync(SmrutiApp app, string file) => app.State.Data.WriteAsync((c, tx) =>
    {
        using var cmd = Db.Command(c, tx, $"INSERT INTO `{DefaultTable}` (`applied`, `file`) VALUES ($a, $f)");
        cmd.Parameters.AddWithValue("$a", (DateTime.UtcNow - DateTime.UnixEpoch).Ticks / 10); // Go's time.Now().UnixMicro()
        cmd.Parameters.AddWithValue("$f", file);
        return cmd.ExecuteNonQuery();
    });

    private Task SaveRevertedMigrationAsync(string file) => app.State.Data.WriteAsync((c, tx) =>
    {
        using var cmd = Db.Command(c, tx, $"DELETE FROM `{_table}` WHERE `file`=$f");
        cmd.Parameters.AddWithValue("$f", file);
        return cmd.ExecuteNonQuery();
    });

    // The applied migrations of this list, newest first (seconds and microseconds compared alike, for old records).
    private List<string> LastAppliedMigrations(long limit)
    {
        var names = migrationsList.Items().Select(m => m.File).ToList();
        var files = new List<string>();
        using var r = app.State.Data.Read();
        using var cmd = Db.Command(r.Connection, null,
            $"SELECT `file` FROM `{_table}` WHERE (NOT (`applied` IS NULL)) AND ({InList("file", names.Count)}) " +
            "ORDER BY substr(applied||'0000000000000000', 0, 17) DESC, `file` DESC" + (limit >= 0 ? " LIMIT " + limit : ""));
        AddNames(cmd, names);
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) files.Add(reader.GetString(0));
        return files;
    }

    // dbx's HashExp{"file": names}: an IN list, or 0=1 when it is empty.
    private static string InList(string column, int count) =>
        count == 0 ? "0=1" : $"`{column}` IN (" + string.Join(", ", Enumerable.Range(0, count).Select(i => "$n" + i)) + ")";

    private static void AddNames(Microsoft.Data.Sqlite.SqliteCommand cmd, List<string> names)
    {
        for (var i = 0; i < names.Count; i++) cmd.Parameters.AddWithValue("$n" + i, names[i]);
    }

    /// <summary>
    /// PocketBase's <c>osutils.YesNoPrompt</c>: asks on stderr until the answer is y, yes, n or no (any case); an empty
    /// answer or the end of the input gives <paramref name="fallback"/>.
    /// </summary>
    internal static bool YesNoPrompt(string message, bool fallback)
    {
        var options = fallback ? "Y/n" : "y/N";
        while (true)
        {
            Console.Error.Write($"{message} ({options}) ");
            Console.Error.Flush();
            var s = (Console.In.ReadLine() ?? "").Trim().ToLowerInvariant();
            switch (s)
            {
                case "": return fallback;
                case "y" or "yes": return true;
                case "n" or "no": return false;
            }
        }
    }

    /// <summary>
    /// spf13/cast v1.10's ToInt for a string, as PocketBase reads <c>migrate down [n]</c>: "" is 0, a decimal part is
    /// cut off ("2.5" is 2), then Go's <c>strconv.ParseInt(s, 0, 0)</c> (0x, 0o, 0b and leading-0 octal prefixes,
    /// '_' between digits); anything it can't read is 0.
    /// </summary>
    internal static long CastToInt(string s)
    {
        if (s.Length == 0) return 0;
        if (s.Contains('.') && StringNumber().Match(s) is { Success: true } m)
        {
            s = m.Groups[1].Value;
            if (s is "-" or "+") s += "0";
            else if (s.Length == 0) s = "0";
        }
        return GoShape.ParseFormInt(s, out var v) is null ? v : 0;
    }

    // cast's stringNumberRe (RE2's \d is ASCII only).
    [GeneratedRegex(@"^([-+]?[0-9]*)(\.[0-9]*)?\z")]
    private static partial Regex StringNumber();
}
