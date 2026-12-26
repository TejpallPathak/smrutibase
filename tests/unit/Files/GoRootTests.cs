using System.Runtime.InteropServices;
using SmrutiBase.GoHttp;

namespace SmrutiBase.Tests.Files;

/// <summary>
/// Go's os.Root on the system's own calls (GoUnixAt on Linux and macOS, GoWinAt on Windows). What a wrong structure, a
/// wrong constant or a wrong calling rule would break on one system or CPU; os-root-js-probe.mjs compares every method
/// with PocketBase.
/// </summary>
public sealed class GoRootTests : IDisposable
{
    readonly TempDir _temp = new();
    readonly string _dir;
    readonly GoRoot _root;

    public GoRootTests()
    {
        _dir = Path.Combine(_temp.Path, "inside");
        Directory.CreateDirectory(Path.Combine(_dir, "sub"));
        Directory.CreateDirectory(Path.Combine(_temp.Path, "outside"));
        File.WriteAllText(Path.Combine(_dir, "a.txt"), "hello");
        File.WriteAllText(Path.Combine(_temp.Path, "outside", "secret.txt"), "secret");
        _root = GoRoot.OpenPath(_dir);
    }

    public void Dispose()
    {
        _root.Close();
        _temp.Dispose();
    }

    static string Error(Action action) => Assert.ThrowsAny<GoNetError>(action).Message;

    [Fact]
    public void A_file_is_made_with_its_mode_written_read_and_measured()
    {
        _root.WriteFile("new.txt", "some text"u8, 0x1A0); // 0640
        Assert.Equal("some text"u8, _root.ReadFile("new.txt"));
        var info = _root.Stat("new.txt");
        Assert.Equal(("new.txt", 9L, false), (info.Name, info.Size(), info.IsDir()));
        Assert.True((info.ModTime().Instant.ToDateTime() - DateTime.UtcNow).Duration() < TimeSpan.FromMinutes(5), info.ModTime().ToString());
        if (!OperatingSystem.IsWindows()) Assert.Equal((UnixFileMode)0x1A0, File.GetUnixFileMode(Path.Combine(_dir, "new.txt")) | (UnixFileMode)0x20); // the group's right may be masked
        Assert.True(_root.Stat("sub").IsDir());
        Assert.StartsWith("openat missing: ", Error(() => _root.Open("missing")));
    }

    [Fact]
    public void Times_and_modes_arrive_as_they_were_given()
    {
        var time = GoTime.From(new DateTime(1969, 12, 31, 23, 59, 58, 500, DateTimeKind.Utc)); // before 1970: a negative number with a fraction
        if (OperatingSystem.IsWindows()) time = GoTime.From(new DateTime(2024, 2, 3, 4, 5, 6, 500, DateTimeKind.Utc));
        _root.Chtimes("a.txt", time, time);
        Assert.Equal(time.UnixNano, _root.Stat("a.txt").ModTime().UnixNano);
        _root.Chtimes("a.txt", time, GoTime.In(GoInstant.Zero, GoLocation.Utc)); // Go's zero time leaves it as it is
        Assert.Equal(time.UnixNano, _root.Stat("a.txt").ModTime().UnixNano);
        _root.Chmod("a.txt", 0x124); // 0444
        Assert.Equal(0x124u, _root.Stat("a.txt").Mode().Value);
        _root.Chmod("a.txt", 0x1B6);
    }

    [Fact]
    public void A_second_name_is_the_same_file()
    {
        _root.Link("a.txt", "b.txt");
        _root.WriteFile("b.txt", "both"u8, 0x1B6);
        Assert.Equal("both"u8, _root.ReadFile("a.txt"));
        Assert.StartsWith("linkat a.txt b.txt: ", Error(() => _root.Link("a.txt", "b.txt")));
    }

    [Fact]
    public void A_link_to_a_folder_is_renamed_and_removed_and_never_the_folder()
    {
        if (OperatingSystem.IsWindows()) Assert.Skip("making links needs a right on Windows");
        _root.Symlink("sub", "link");
        _root.WriteFile("link/in.txt", "in"u8, 0x1B6);
        _root.Rename("link", "moved");
        Assert.Equal("sub", _root.Readlink("moved"));
        Assert.NotEqual(0u, _root.Lstat("moved").Mode().Value & GoFileMode.ModeSymlink);
        _root.RemoveAll("moved");
        Assert.Equal("in"u8, _root.ReadFile("sub/in.txt"));
    }

    [Fact]
    public void A_link_that_leads_out_is_never_followed()
    {
        if (OperatingSystem.IsWindows()) Assert.Skip("making links needs a right on Windows");
        _root.Symlink("../outside", "out");
        _root.Symlink("../outside/secret.txt", "secret");
        foreach (var error in new[]
        {
            Error(() => _root.ReadFile("out/secret.txt")), Error(() => _root.ReadFile("secret")), Error(() => _root.WriteFile("secret", "x"u8, 0x1B6)),
            Error(() => _root.Chmod("secret", 0)), Error(() => _root.Chtimes("secret", default, default)), Error(() => _root.OpenRoot("out")),
            Error(() => _root.Remove("out/secret.txt")), Error(() => _root.Mkdir("out/new", 0x1FF)), Error(() => _root.Rename("a.txt", "out/a.txt")),
        }) Assert.EndsWith("path escapes from parent", error);
        _root.RemoveAll("out");
        Assert.Equal("secret", File.ReadAllText(Path.Combine(_temp.Path, "outside", "secret.txt")));
        Assert.Single(Directory.GetFileSystemEntries(Path.Combine(_temp.Path, "outside")));
    }

    [Fact]
    public void An_open_folder_stays_the_same_whatever_its_name_becomes()
    {
        if (OperatingSystem.IsWindows()) Assert.Skip("Windows doesn't let an open folder be renamed");
        using var sub = _root.Open("sub");
        var inner = _root.OpenRoot("sub");
        Directory.Move(Path.Combine(_dir, "sub"), Path.Combine(_dir, "moved"));
        File.CreateSymbolicLink(Path.Combine(_dir, "sub"), Path.Combine(_temp.Path, "outside"));
        // what was opened before is still the old folder, by whatever name
        inner.WriteFile("late.txt", "late"u8, 0x1B6);
        inner.Close();
        Assert.True(File.Exists(Path.Combine(_dir, "moved", "late.txt")));
        Assert.Equal(["late.txt"], sub.ReadDirNames(-1));
        Assert.True(sub.GoStat().IsDir());
        Assert.EndsWith("path escapes from parent", Error(() => _root.ReadFile("sub/secret.txt")));
    }

    [Fact]
    public void A_link_has_the_rights_the_system_gives_it()
    {
        if (OperatingSystem.IsWindows()) Assert.Skip("making links needs a right on Windows");
        _root.Symlink("a.txt", "link");
        // on Linux a link has every right; on macOS it is made as a file is, without what the process masks
        var system = _root.Lstat("link");
        Assert.Equal(system.Mode().Value, GoOs.LstatInfo(Path.Combine(_dir, "link")).Mode().Value);
        Assert.Equal(("link", 5L), (system.Name, system.Size()));
        if (OperatingSystem.IsLinux()) Assert.Equal(GoFileMode.ModeSymlink | 0x1FFu, system.Mode().Value);
    }

    [Fact]
    public void Seek_takes_the_systems_own_numbers()
    {
        if (OperatingSystem.IsWindows()) Assert.Skip("Windows has none");
        var (data, hole) = OperatingSystem.IsMacOS() ? (4, 3) : (3, 4);
        using var file = _root.OpenFile("a.txt", GoOs.ORdonly, 0);
        Assert.Equal(5, file.GoSeek(0, hole));
        Assert.Equal(5, file.GoSeek(0, 1));
        Assert.Equal(0, file.GoSeek(0, data));
        Assert.Equal("hello"u8, file.ReadAllContents());
        Assert.EndsWith(OperatingSystem.IsMacOS() ? "device not configured" : "no such device or address", Error(() => file.GoSeek(100, data)));
        Assert.EndsWith("invalid argument", Error(() => file.GoSeek(0, -1)));
        Assert.EndsWith("invalid argument", Error(() => file.GoSeek(0, 99)));
    }

    [Fact]
    public void A_program_named_relative_to_its_folder_is_started_there()
    {
        if (OperatingSystem.IsWindows()) Assert.Skip("Windows looks for it from the folder of this process");
        var script = Path.Combine(_dir, "sub", "below");
        File.WriteAllText(script, "#!/bin/sh\npwd -P\n");
        _root.Chmod("sub/below", 0x1ED);
        var command = GoExec.Command("./below", []);
        command.Dir = Path.Combine(_dir, "sub");
        Assert.EndsWith("/inside/sub\n", System.Text.Encoding.UTF8.GetString(command.Output()));
        var folder = GoExec.Command(_dir, []);
        Assert.EndsWith(": permission denied", Error(() => folder.Run()));
    }

    [Fact]
    public void Folders_are_made_listed_and_removed()
    {
        _root.MkdirAll("x/y/z", 0x1ED);
        _root.WriteFile("x/y/f.txt", "f"u8, 0x1B6);
        using (var y = _root.Open("x/y")) Assert.Equal(["f.txt", "z"], y.ReadDirNames(-1).Order());
        Assert.StartsWith("removeat x: ", Error(() => _root.Remove("x"))); // not empty
        _root.Remove("x/y/z");
        _root.RemoveAll("x");
        Assert.False(Directory.Exists(Path.Combine(_dir, "x")));
        Assert.StartsWith("mkdirat sub: ", Error(() => _root.Mkdir("sub", 0x1FF)));
    }

    [Fact]
    public void A_name_with_a_zero_is_refused_by_every_call()
    {
        foreach (var call in new Action[]
        {
            () => _root.Open("a\0b"), () => _root.Stat("a\0b"), () => _root.Mkdir("a\0b", 0x1FF), () => _root.Remove("a\0b"), () => _root.Rename("a.txt", "a\0b"),
            () => _root.Link("a.txt", "a\0b"), () => _root.Chmod("a\0b", 0), () => _root.Readlink("a\0b"),
        }) Assert.EndsWith(": invalid argument", Error(call));
    }

    [Fact]
    public void Every_signal_that_NET_names_has_its_number()
    {
        if (!OperatingSystem.IsWindows())
        {
            foreach (var signal in Enum.GetValues<PosixSignal>()) Assert.True(Posix.SignalNumber(signal) > 0, signal.ToString());
            Assert.Equal(9, Posix.SignalNumber(PosixSignal.SIGKILL));
        }
        else Assert.Skip("Windows has no signals");
    }
}
