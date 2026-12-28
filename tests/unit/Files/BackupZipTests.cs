using System.IO.Compression;

namespace SmrutiBase.Tests;

/// <summary>
/// The zip of a backup (BackupService.ZipWriter), which the walk through the data folder and the requests that delete
/// files write together. The whole backup is in tests/probe/backups-safety-probe.mjs.
/// </summary>
public class BackupZipTests
{
    [Fact]
    public async Task A_file_deleted_while_it_waits_for_its_turn_is_copied_whole()
    {
        using var dir = new TempDir();
        var large = dir.File("large.bin");
        await File.WriteAllBytesAsync(large, Random.Shared.GetItems<byte>([1, 2, 3, 4, 5, 6, 7, 8, 9], 30_000_000), TestContext.Current.CancellationToken);
        var time = new DateTime(2024, 5, 6, 7, 8, 10, DateTimeKind.Local);
        var met = false;
        for (var round = 0; round < 50 && !met; round++)
        {
            var small = dir.File($"small{round}.txt");
            File.WriteAllText(small, "the content");
            File.SetLastWriteTime(small, time);
            var path = dir.File($"backup{round}.zip");
            using (var zip = new BackupService.ZipWriter(path))
            {
                // the large file keeps the zip busy, the walk has the small one open and waits; then it is deleted
                var busy = Task.Run(() => zip.CopyFile(large, "large.bin"), TestContext.Current.CancellationToken);
                SpinWait.SpinUntil(() => zip.Has("large.bin"));
                var walk = Task.Run(() => zip.CopyFile(small, "small.txt"), TestContext.Current.CancellationToken);
                SpinWait.SpinUntil(() => zip.Has("small.txt") || walk.IsFaulted);
                zip.CopyFile(small, "small.txt"); // what a delete does first: the walk has it, so it returns at once
                File.Delete(small);
                met = !busy.IsCompleted;
                await Task.WhenAll(busy, walk);
            }
            using var read = ZipFile.OpenRead(path);
            Assert.Equal(["large.bin", "small.txt"], read.Entries.Select(e => e.FullName).Order());
            var entry = read.GetEntry("small.txt")!;
            using var text = new StreamReader(entry.Open());
            Assert.Equal("the content", text.ReadToEnd());
            Assert.Equal(time, entry.LastWriteTime.DateTime);
            if (!OperatingSystem.IsWindows()) Assert.Equal(0x8000, (entry.ExternalAttributes >>> 16) & 0xF000);
        }
        Assert.True(met, "the file was never deleted while it waited");
    }

    [Fact]
    public async Task The_zip_is_closed_only_when_every_waiting_file_is_in_it()
    {
        using var dir = new TempDir();
        var large = dir.File("large.bin");
        await File.WriteAllBytesAsync(large, Random.Shared.GetItems<byte>([1, 2, 3, 4, 5, 6, 7, 8, 9], 5_000_000), TestContext.Current.CancellationToken);
        var small = dir.File("small.txt");
        File.WriteAllText(small, "the content");
        var met = 0;
        for (var round = 0; round < 200 && met < 5; round++)
        {
            var path = dir.File($"backup{round}.zip");
            var zip = new BackupService.ZipWriter(path);
            // the walk's last file, after which it closes the zip at once, faster than a waiting thread wakes up
            var walk = Task.Run(() => { zip.CopyFile(large, "large.bin"); zip.Close(); }, TestContext.Current.CancellationToken);
            SpinWait.SpinUntil(() => zip.Has("large.bin"));
            var delete = Task.Run(() => zip.CopyFile(small, "small.txt"), TestContext.Current.CancellationToken);
            // on a slow machine the zip can be closed before the file asks for its place, which is then refused
            SpinWait.SpinUntil(() => zip.Has("small.txt") || delete.IsCompleted);
            if (!zip.Has("small.txt"))
            {
                await Assert.ThrowsAsync<InvalidOperationException>(() => delete);
                await walk;
                continue;
            }
            if (!walk.IsCompleted) met++;
            await Task.WhenAll(walk, delete);
            using var read = ZipFile.OpenRead(path);
            using var text = new StreamReader(read.GetEntry("small.txt")!.Open());
            Assert.Equal("the content", text.ReadToEnd());
        }
        Assert.True(met >= 5, "the file never waited for its turn");
    }

    [Fact]
    public void A_file_that_cannot_be_read_makes_the_backup_fail()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("only Windows refuses to read a locked part of a file");
            return;
        }
        using var dir = new TempDir();
        File.WriteAllText(dir.File("good.txt"), "good");
        File.WriteAllText(dir.File("locked.txt"), "locked");
        using var zip = new BackupService.ZipWriter(dir.File("backup.zip"));
        zip.CopyFile(dir.File("good.txt"), "good.txt");
        Assert.Null(zip.Failure);
        using (var locked = new FileStream(dir.File("locked.txt"), FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
        {
            locked.Lock(0, 6);
            Assert.ThrowsAny<IOException>(() => zip.CopyFile(dir.File("locked.txt"), "locked.txt"));
        }
        zip.Close();
        Assert.NotNull(zip.Failure);
    }
}
