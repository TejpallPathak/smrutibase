using Microsoft.Data.Sqlite;

namespace SmrutiBase.Tests;

/// <summary>
/// The copies behind a backup and a restore (Db.BackupTo, Db.RestoreFrom). What a backup and a restore do to a server
/// is in tests/probe/backups-safety-probe.mjs.
/// </summary>
public class DbCopyTests
{
    private static long Count(Db db)
    {
        using var lease = db.Read();
        using var cmd = Db.Command(lease.Connection, null, "SELECT COUNT(*) FROM t");
        return (long)cmd.ExecuteScalar()!;
    }

    private static T Query<T>(string path, string sql)
    {
        using var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        return (T)cmd.ExecuteScalar()!;
    }

    [Fact]
    public async Task A_backup_does_not_wait_for_a_write_and_holds_what_is_committed()
    {
        using var dir = new TempDir();
        using var db = new Db(dir.File("live.db"));
        db.Exec("CREATE TABLE t (id INTEGER PRIMARY KEY); INSERT INTO t VALUES (1), (2)");
        var copy = dir.File("copy.db");
        await db.TransactionAsync(async () =>
        {
            await db.WriteAsync((c, tx) =>
            {
                using var cmd = Db.Command(c, tx, "INSERT INTO t VALUES (3)");
                return cmd.ExecuteNonQuery();
            });
            // the open transaction holds the writer: a copy that needed it would never end
            Task copying;
            using (ExecutionContext.SuppressFlow()) copying = Task.Run(() => db.BackupTo(copy));
            await copying.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            return 0;
        });
        Assert.Equal(2, Query<long>(copy, "SELECT COUNT(*) FROM t"));
        Assert.Equal(3, Count(db));
    }

    [Theory]
    [InlineData(1024)]
    [InlineData(4096)]
    [InlineData(16384)]
    public void A_database_of_any_page_size_is_restored(int pageSize)
    {
        using var dir = new TempDir();
        var backup = dir.File("backup.db");
        using (var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = backup, Pooling = false }.ToString()))
        {
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = $"PRAGMA page_size={pageSize}; PRAGMA journal_mode=WAL; CREATE TABLE t (id INTEGER PRIMARY KEY); INSERT INTO t VALUES (7), (8), (9)";
            cmd.ExecuteNonQuery();
        }
        Assert.Equal(pageSize, Query<long>(backup, "PRAGMA page_size"));
        using var db = new Db(dir.File("live.db"));
        db.Exec("CREATE TABLE t (id INTEGER PRIMARY KEY); INSERT INTO t VALUES (1)");
        Assert.Equal(1, Count(db));
        db.RestoreFrom(backup);
        Assert.Equal(3, Count(db));
        db.Exec("INSERT INTO t VALUES (10)");
        Assert.Equal(4, Count(db));
        Assert.Equal("wal", Query<string>(dir.File("live.db"), "PRAGMA journal_mode"));
    }
}
