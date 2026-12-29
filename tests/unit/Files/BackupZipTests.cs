using System.Collections.Concurrent;
using System.IO.Compression;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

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
                await Assert.ThrowsAsync<BackupService.ZipClosedException>(() => delete);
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

    // Windows refuses a file with "access is denied" from the moment somebody deletes it until everybody who has it open
    // lets it go. A backup that met this moment failed, about once in 25 on a busy computer.
    [Fact]
    public async Task A_file_or_folder_that_is_just_being_deleted_is_left_out()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("only Windows refuses a file that is being deleted");
            return;
        }
        using var dir = new TempDir();
        var data = Directory.CreateDirectory(dir.File("data")).FullName;
        foreach (var name in new[] { "a.txt", "b.txt", "z.txt" }) File.WriteAllText(Path.Combine(data, name), name);
        Directory.CreateDirectory(Path.Combine(data, "c"));
        using (var zip = new BackupService.ZipWriter(dir.File("backup.zip")))
        {
            var file = BeingDeleted(Path.Combine(data, "b.txt"));
            var folder = BeingDeleted(Path.Combine(data, "c"));
            Assert.Throws<UnauthorizedAccessException>(() => File.OpenRead(Path.Combine(data, "b.txt")));
            Assert.Throws<UnauthorizedAccessException>(() => Directory.GetFileSystemEntries(Path.Combine(data, "c")));
            var walk = Task.Run(() => BackupService.CopyDirToZip(zip, data, "", [], new ConcurrentDictionary<string, byte>()));
            SpinWait.SpinUntil(() => zip.Has("a.txt"));
            await Task.Delay(50);
            file.Dispose(); // gone now
            await Task.Delay(50);
            folder.Dispose();
            await walk;
            zip.Close();
            Assert.Null(zip.Failure);
        }
        using var read = ZipFile.OpenRead(dir.File("backup.zip"));
        Assert.Equal(["a.txt", "z.txt"], read.Entries.Select(e => e.FullName).Order());
    }

    [Fact]
    public void A_file_that_is_in_the_zip_already_may_be_in_the_middle_of_its_deletion()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("only Windows refuses a file that is being deleted");
            return;
        }
        using var dir = new TempDir();
        var path = dir.File("a.txt");
        File.WriteAllText(path, "a");
        using var zip = new BackupService.ZipWriter(dir.File("backup.zip"));
        zip.CopyFile(path, "a.txt"); // by the request that deletes it
        using (BeingDeleted(path)) zip.CopyFile(path, "a.txt"); // by the walk, or by a second request
        Assert.Null(zip.Failure);
    }

    [Fact]
    public void A_file_without_the_right_to_read_it_still_makes_the_backup_fail()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("the test takes the right away as Windows does");
            return;
        }
        using var dir = new TempDir();
        var path = dir.File("a.txt");
        File.WriteAllText(path, "a");
        using var zip = new BackupService.ZipWriter(dir.File("backup.zip"));
        using (BeingDeleted(path)) // for good: nobody lets it go
            Assert.Throws<UnauthorizedAccessException>(() => zip.CopyFile(path, "a.txt"));
    }

    /// <summary>Marks a file or an empty folder as deleted; it is gone when the handle is closed.</summary>
    private static SafeFileHandle BeingDeleted(string path)
    {
        const uint delete = 0x00010000, shareAll = 7, openExisting = 3, backupSemantics = 0x02000000;
        const int fileDispositionInfo = 4;
        var handle = CreateFile(path, delete, shareAll, 0, openExisting, backupSemantics, 0);
        Assert.False(handle.IsInvalid);
        byte yes = 1;
        Assert.True(SetFileInformationByHandle(handle, fileDispositionInfo, ref yes, 1));
        return handle;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFile(string name, uint access, uint share, nint security, uint disposition, uint flags, nint template);

    [DllImport("kernel32.dll")]
    private static extern bool SetFileInformationByHandle(SafeFileHandle file, int kind, ref byte info, uint size);
}
