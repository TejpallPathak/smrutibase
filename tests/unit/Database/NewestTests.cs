namespace SmrutiBase.Tests;

/// <summary>
/// The collections and the settings in memory (Newest): two reads of them that overlap. What it does to a server is in
/// tests/probe/concurrent-collections-probe.mjs.
/// </summary>
public class NewestTests
{
    [Fact]
    public void A_read_that_began_earlier_and_ends_later_does_not_replace_the_newer_value()
    {
        var newest = new Newest<string>("start");
        var first = newest.Ask();
        var second = newest.Ask();
        newest.Use(second, "new");
        newest.Use(first, "old");
        Assert.Equal("new", newest.Value);
        newest.Use(newest.Ask(), "newer");
        Assert.Equal("newer", newest.Value);
    }

    [Fact]
    public void Reads_that_end_in_their_order_are_all_used()
    {
        var newest = new Newest<string>("start");
        long first = newest.Ask(), second = newest.Ask();
        Assert.Equal("start", newest.Value);
        newest.Use(first, "one");
        Assert.Equal("one", newest.Value);
        newest.Use(second, "two");
        Assert.Equal("two", newest.Value);
    }

    [Fact]
    public async Task What_waits_for_the_commit_once_runs_once_and_not_after_a_rollback()
    {
        using var dir = new TempDir();
        using var db = new Db(dir.File("live.db"));
        var ran = new List<string>();
        db.AfterCommitOnce("a", () => ran.Add("outside"));
        Assert.Empty(ran);
        await db.TransactionAsync(async () =>
        {
            db.AfterCommitOnce("a", () => ran.Add("a"));
            await db.TransactionAsync(() => { db.AfterCommitOnce("a", () => ran.Add("a again")); return Task.FromResult(true); });
            db.AfterCommitOnce("b", () => ran.Add("b"));
            Assert.Empty(ran);
            return true;
        });
        Assert.Equal(["a", "b"], ran);
        await Assert.ThrowsAsync<InvalidOperationException>(() => db.TransactionAsync<bool>(() =>
        {
            db.AfterCommitOnce("a", () => ran.Add("rolled back"));
            throw new InvalidOperationException();
        }));
        Assert.Equal(["a", "b"], ran);
    }
}
