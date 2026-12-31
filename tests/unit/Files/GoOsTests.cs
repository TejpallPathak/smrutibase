using System.Diagnostics;
using System.Runtime.InteropServices;
using SmrutiBase.GoHttp;

namespace SmrutiBase.Tests.Files;

/// <summary>Go's file functions ($os, $filepath and the storage run on them): what they do, and the error texts Go gives
/// on each system. The probe os-js-probe.mjs compares many more cases with PocketBase.</summary>
public sealed class GoOsTests : IDisposable
{
    readonly TempDir _temp = new();
    readonly string _dir;

    public GoOsTests() => _dir = _temp.Path.Replace('\\', '/');

    public void Dispose() => _temp.Dispose();

    string At(string name) => _dir + "/" + name;

    string File_(string name, string text = "x")
    {
        Directory.CreateDirectory(Path.GetDirectoryName(At(name))!);
        File.WriteAllText(At(name), text);
        return At(name);
    }

    string Folder(string name) => Directory.CreateDirectory(At(name)).FullName.Replace('\\', '/');

    // the text of the error, with the test's folder as <W>
    string Error(Action run) => Assert.ThrowsAny<GoNetError>(run).Message.Replace(_dir, "<W>");

    static string On(string windows, string unix) => OperatingSystem.IsWindows() ? windows : unix;

    [Fact]
    public void The_error_of_a_dotnet_file_call_has_the_systems_own_text()
    {
        // the numbers behind an IOException: Windows' in its HResult, elsewhere errno itself
        static string Text(int windows, int unix) => GoOs.Errno(new IOException("what .NET says", OperatingSystem.IsWindows() ? unchecked((int)0x80070000) | windows : unix)).Message;
        Assert.Equal(On("The process cannot access the file because it is being used by another process.", "text file busy"), Text(32, 26));
        Assert.Equal(On("There is not enough space on the disk.", "no space left on device"), Text(112, 28));
        Assert.Equal("what .NET says", GoOs.Errno(new IOException("what .NET says")).Message); // no number of the system

        // a real one: a folder that isn't empty
        File_("full/x.txt");
        var ex = Assert.ThrowsAny<IOException>(() => Directory.Delete(At("full")));
        Assert.Equal(On("The directory is not empty.", "directory not empty"), GoOs.Errno(ex).Message);
    }

    [Fact]
    public void Removing_a_folder_leaves_only_what_cannot_be_removed()
    {
        for (var i = 0; i < 30; i++) File_($"full/{i:00}/a.txt");
        var held = File_("full/15/held.txt");
        File.SetAttributes(File_("full/20/read-only.txt"), FileAttributes.ReadOnly);
        if (OperatingSystem.IsWindows())
        {
            using (new FileStream(held, FileMode.Open, FileAccess.Read, FileShare.None))
                Assert.Equal(@"unlinkat <W>\full\15\held.txt: The process cannot access the file because it is being used by another process.", Error(() => GoOs.RemoveAll(At("full"))));
            // Go goes on after a file it can't remove: everything else is gone
            Assert.Equal(["15", @"15\held.txt"], Directory.EnumerateFileSystemEntries(At("full"), "*", SearchOption.AllDirectories).Select(x => Path.GetRelativePath(At("full"), x)).Order(StringComparer.Ordinal));
        }
        GoOs.RemoveAll(At("full"));
        Assert.False(Directory.Exists(At("full")));

        // more entries than one read of the folder gives, a path with a slash at its end, and a name past 260 characters
        for (var i = 0; i < 1100; i++) File_($"many/{i}");
        GoOs.RemoveAll(At("many/"));
        Assert.False(Directory.Exists(At("many")));
        var deep = At(string.Join('/', Enumerable.Repeat(new string('d', 60), 6)));
        GoOs.MkdirAll(deep, 0x1FF);
        GoOs.RemoveAll(At(new string('d', 60)));
        Assert.Empty(Directory.EnumerateFileSystemEntries(_dir));
        GoOs.RemoveAll(At("none/at/all"));
    }

    [Fact]
    public void A_windows_path_is_split_where_Go_splits_it()
    {
        if (!OperatingSystem.IsWindows()) return;
        foreach (var (path, parent, name) in new[]
                 {
                     (@"c:\a\b", @"c:\a", "b"), ("c:/a/b//", "c:/a", "b"), (@"c:\a", @"c:\", "a"), (@"c:\", @"c:\", "."), ("c:a", "c:", "a"), (@"\a", @"\", "a"), ("a", ".", "a"),
                     (@"a\\b", "a", "b"), (@"\\server\share\x\y", @"\\server\share\x", "y"),
                 })
            Assert.Equal((parent, name), GoOs.WindowsSplitPath(path));
    }

    [Fact]
    public void Names_that_the_system_refuses_give_its_own_error()
    {
        var longName = At(new string('x', 300));
        var tooLong = On("The filename, directory name, or volume label syntax is incorrect.", "file name too long");
        Assert.Equal($"mkdir <W>/{longName[(_dir.Length + 1)..]}: {tooLong}", Error(() => GoOs.Mkdir(longName, 0x1FF)));
        Assert.Equal($"remove <W>/{longName[(_dir.Length + 1)..]}: {tooLong}", Error(() => GoOs.RemovePath(longName)));
        Assert.EndsWith(": " + tooLong, Error(() => GoOs.RenamePath(File_("short.txt"), longName)));
        Assert.EndsWith(": " + tooLong, Error(() => GoOs.StatInfo(longName)));
        Assert.EndsWith(": " + On("The system cannot find the path specified.", "not a directory"), Error(() => GoOs.StatInfo(At("short.txt/a"))));
        foreach (var call in new Action[] { () => GoOs.Mkdir(At("a\0b"), 0x1FF), () => GoOs.MkdirAll(At("a\0b"), 0x1FF), () => GoOs.RemovePath(At("a\0b")), () => GoOs.RenamePath(At("short.txt"), At("a\0b")) })
            Assert.EndsWith(": invalid argument", Error(call));
        Assert.Equal("mkdir <W>/none/a: " + On("The system cannot find the path specified.", "no such file or directory"), Error(() => GoOs.Mkdir(At("none/a"), 0x1FF)));
        Assert.Equal("mkdir <W>/short.txt: " + On("Cannot create a file when that file already exists.", "file exists"), Error(() => GoOs.Mkdir(At("short.txt"), 0x1FF)));
        Assert.Equal("mkdir <W>/short.txt/a: " + On("The system cannot find the path specified.", "not a directory"), Error(() => GoOs.Mkdir(At("short.txt/a"), 0x1FF)));
    }

    [Fact]
    public void Every_call_takes_a_path_beyond_the_260_characters_of_Windows()
    {
        var deep = _dir + string.Concat(Enumerable.Range(0, 12).Select(i => $"/a-folder-with-a-long-name-{i:00}"));
        Assert.True(deep.Length > 320);
        GoOs.MkdirAll(deep, 0x1FF);
        Assert.True(GoOs.StatInfo(deep).IsDir());
        Assert.True(GoOs.LstatInfo(deep).IsDir());
        File.WriteAllText(deep + "/a.txt", "text");
        Assert.Equal(4, GoOs.StatInfo(deep + "/a.txt").Size());
        GoOs.RenamePath(deep + "/a.txt", deep + "/b.txt");
        Assert.Equal(["b.txt"], GoOs.ReadDir(deep).Select(e => e.Name));
        GoOs.Truncate(deep + "/b.txt", 2);
        Assert.Equal("te", File.ReadAllText(deep + "/b.txt"));
        GoOs.RemovePath(deep + "/b.txt");
        GoOs.Mkdir(deep + "/c", 0x1FF);
        GoOs.RemovePath(deep + "/c");
        Assert.Empty(GoOs.ReadDir(deep));
        Assert.Equal(On("GetFileAttributesEx", "stat") + " <W>" + deep[_dir.Length..] + "/none: " + On("The system cannot find the file specified.", "no such file or directory"), Error(() => GoOs.StatInfo(deep + "/none")));
        // a relative path counts with the current folder
        var relative = Path.GetRelativePath(Directory.GetCurrentDirectory(), deep);
        if (!Path.IsPathRooted(relative)) Assert.True(GoOs.StatInfo(relative).IsDir());
        File.WriteAllText(deep + "/d.txt", "text");
        GoOs.RemoveAll(At("a-folder-with-a-long-name-00"));
        Assert.False(Directory.Exists(At("a-folder-with-a-long-name-00")));
    }

    [Fact]
    public void Rename_moves_files_and_folders_and_replaces_a_file()
    {
        GoOs.RenamePath(File_("a.txt", "new"), File_("b.txt", "old"));
        Assert.Equal("new", File.ReadAllText(At("b.txt")));
        File_("sub/c.txt");
        GoOs.RenamePath(At("sub"), At("moved"));
        Assert.True(File.Exists(At("moved/c.txt")));
        Assert.False(Directory.Exists(At("sub")));
    }

    [Fact]
    public void Rename_never_replaces_a_folder()
    {
        Folder("empty");
        Assert.Equal(On("rename <W>/a.txt <W>/empty: Access is denied.", "rename <W>/a.txt <W>/empty: file exists"),
            Error(() => GoOs.RenamePath(File_("a.txt"), At("empty"))));
        Folder("other");
        Assert.Equal(On("rename <W>/other <W>/empty: Access is denied.", "rename <W>/other <W>/empty: file exists"),
            Error(() => GoOs.RenamePath(At("other"), At("empty"))));
        Assert.True(Directory.Exists(At("other")) && Directory.Exists(At("empty")));
    }

    [Theory]
    [InlineData("missing", "x", "The system cannot find the file specified.", "no such file or directory")]
    [InlineData("missing", "folder", "The system cannot find the file specified.", "no such file or directory")]
    [InlineData("a.txt", "missing/x", "The system cannot find the path specified.", "no such file or directory")]
    [InlineData("a.txt/x", "y", "The system cannot find the path specified.", "not a directory")]
    public void Rename_says_what_is_wrong(string from, string to, string windows, string unix)
    {
        File_("a.txt");
        Folder("folder");
        Assert.Equal($"rename <W>/{from} <W>/{to}: {On(windows, unix)}", Error(() => GoOs.RenamePath(At(from), At(to))));
    }

    [Fact]
    public void An_empty_name_is_a_missing_file_and_never_an_error_of_NET()
    {
        var missing = On("The system cannot find the path specified.", "no such file or directory");
        Assert.Equal($"rename  <W>/x: {missing}", Error(() => GoOs.RenamePath("", At("x"))));
        Assert.EndsWith(On("The system cannot find the file specified.", "no such file or directory"), Error(() => GoOs.OpenRead("")));
        Assert.StartsWith("open : ", Error(() => GoRoot.OpenPath("")));
        Assert.StartsWith("readlink : ", Error(() => GoOs.Readlink("")));
        Assert.StartsWith("remove : ", Error(() => GoOs.RemovePath("")));
        Assert.StartsWith("mkdir : ", Error(() => GoOs.Mkdir("", 0x1FF)));
        Assert.StartsWith(On("Stat : ", "stat : "), Error(() => GoOs.StatInfo("")));
        GoOs.RemoveAll(""); // nothing, as in Go
    }

    [Fact]
    public void Truncate_shortens_and_lengthens_and_names_itself_on_Unix()
    {
        GoOs.Truncate(File_("t.txt", "hello world"), 5);
        Assert.Equal("hello", File.ReadAllText(At("t.txt")));
        GoOs.Truncate(At("t.txt"), 7);
        Assert.Equal("hello\0\0", File.ReadAllText(At("t.txt")));
        Assert.Equal(On("open <W>/missing: The system cannot find the file specified.", "truncate <W>/missing: no such file or directory"),
            Error(() => GoOs.Truncate(At("missing"), 1)));
    }

    [Fact]
    public void RemoveAll_removes_a_tree_and_nothing_beside_it()
    {
        File_("tree/a/b/c.txt");
        File_("tree/d.txt");
        Folder("tree/empty");
        File_("beside.txt");
        GoOs.RemoveAll(At("tree") + "/");
        Assert.False(Directory.Exists(At("tree")));
        Assert.True(File.Exists(At("beside.txt")));
        GoOs.RemoveAll(At("beside.txt"));
        Assert.False(File.Exists(At("beside.txt")));
        GoOs.RemoveAll(At("missing/x")); // nothing to do
        Assert.Equal("RemoveAll .: invalid argument", Error(() => GoOs.RemoveAll(".")));
    }

    [Fact]
    public void RemoveAll_removes_a_link_and_not_what_it_points_to()
    {
        File_("target/keep.txt");
        Folder("tree");
        try
        {
            Directory.CreateSymbolicLink(At("tree/link"), At("target"));
        }
        catch (IOException) when (OperatingSystem.IsWindows())
        {
            return; // Windows lets only an administrator or developer mode make links
        }
        GoOs.RemoveAll(At("tree"));
        Assert.False(Directory.Exists(At("tree")));
        Assert.True(File.Exists(At("target/keep.txt")));
    }

    [Fact]
    public void RemoveAll_below_a_file_says_so_on_Unix()
    {
        File_("a.txt");
        if (OperatingSystem.IsWindows()) GoOs.RemoveAll(At("a.txt/x")); // a missing path there
        else Assert.Equal("unlinkat <W>/a.txt/x: not a directory", Error(() => GoOs.RemoveAll(At("a.txt/x"))));
        Assert.True(File.Exists(At("a.txt")));
    }

    [Theory]
    [InlineData("a", ".", "a")]
    [InlineData("a/b", "a", "b")]
    [InlineData("/a", "/", "a")]
    [InlineData("//a//", "/", "a")]
    [InlineData("a/b/c/", "a/b", "c")]
    [InlineData("/", ".", "/")]
    public void SplitPath_splits_as_removeall_at_does(string path, string parent, string name) => Assert.Equal((parent, name), GoOs.SplitPath(path));

    [Fact]
    public void A_folder_has_the_size_stat_gives_it()
    {
        var folder = Folder("sub");
        for (var i = 0; i < 40; i++) File_($"sub/file-{i}.txt");
        var size = GoOs.Stat(folder).Size;
        Assert.True(size > 0);
        Assert.Equal(size, GoOs.StatInfo(folder).Size());
        if (!OperatingSystem.IsWindows())
        {
            string[] args = OperatingSystem.IsMacOS() ? ["-f", "%z", folder] : ["-c", "%s", folder];
            using var stat = Process.Start(new ProcessStartInfo("stat", args) { RedirectStandardOutput = true })!;
            Assert.Equal(long.Parse(stat.StandardOutput.ReadToEnd()), size);
        }
    }

    [Fact]
    public void A_file_has_no_names_to_list()
    {
        using var file = GoOs.OpenFile(File_("a.txt"), 0, 0);
        Assert.Equal(OperatingSystem.IsMacOS() ? "fdopendir <W>/a.txt: not a directory" : On("readdir <W>/a.txt: The system cannot find the path specified.", "readdirent <W>/a.txt: not a directory"),
            Error(() => file.ReadDirNames(-1)));
    }
}

/// <summary>os.Getwd. The current folder is the whole process's, so nothing runs beside these tests.</summary>
[Collection(Timing.Alone)]
public sealed class WorkingFolderTests : IDisposable
{
    readonly TempDir _temp = new();
    readonly string _before = Directory.GetCurrentDirectory();
    readonly string? _pwd = Environment.GetEnvironmentVariable("PWD");

    public void Dispose()
    {
        Directory.SetCurrentDirectory(_before);
        Environment.SetEnvironmentVariable("PWD", _pwd);
        _temp.Dispose();
    }

    [Fact]
    public void A_short_name_stays_short_on_Windows()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "short 8.3 names exist on Windows only");
        var folder = Directory.CreateDirectory(_temp.File("a folder with a long name")).FullName;
        var buffer = new char[300];
        var name = new string(buffer, 0, (int)GetShortPathName(folder, buffer, buffer.Length));
        Assert.SkipUnless(name.Contains('~'), "this drive makes no short names");
        Assert.True(SetCurrentDirectory(name)); // .NET's own SetCurrentDirectory makes the name long first
        Assert.Equal(name, GoOs.Getwd());
        Assert.Equal(name + "\\x.txt", GoFilepath.Abs("x.txt"));
    }

    [Fact]
    public void PWD_names_the_folder_while_it_is_the_current_one()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Go doesn't read PWD on Windows");
        var folder = Directory.CreateDirectory(_temp.File("real")).FullName;
        var link = _temp.File("link");
        Directory.CreateSymbolicLink(link, folder);
        Directory.SetCurrentDirectory(link);
        var real = Directory.GetCurrentDirectory();
        Assert.NotEqual(link, real);

        Environment.SetEnvironmentVariable("PWD", link);
        Assert.Equal(link, GoOs.Getwd());
        Assert.Equal(link + "/x.txt", GoFilepath.Abs("x.txt"));
        foreach (var other in new[] { null, "", "real", _temp.Path, link + "/missing" })
        {
            Environment.SetEnvironmentVariable("PWD", other);
            Assert.Equal(real, GoOs.Getwd());
        }
    }

    [DllImport("kernel32.dll", EntryPoint = "GetShortPathNameW", CharSet = CharSet.Unicode)]
    private static extern uint GetShortPathName(string name, [Out] char[] buffer, int size);

    [DllImport("kernel32.dll", EntryPoint = "SetCurrentDirectoryW", CharSet = CharSet.Unicode)]
    private static extern bool SetCurrentDirectory(string name);
}

/// <summary>What Go's own resolver, which PocketBase has on Linux, says about a name it can't find.</summary>
public class GoResolverTests
{
    [Theory]
    [InlineData("nameserver 10.0.0.2\nnameserver 10.0.0.3\n", "10.0.0.2:53")]
    [InlineData("# a comment\n; another\nsearch example.test\nnameserver\t127.0.0.53\noptions edns0\n", "127.0.0.53:53")]
    [InlineData("nameserver not-an-address\nnameserver 2001:db8::1", "[2001:db8::1]:53")]
    [InlineData("search example.test\n", "127.0.0.1:53")]
    [InlineData("", "127.0.0.1:53")]
    public void The_first_server_of_resolv_conf(string text, string server) => Assert.Equal(server, GoResolver.FirstServer(text));

    [Theory]
    [InlineData("example.test", true)]
    [InlineData("example.test.", true)]
    [InlineData("a_b-c.test", true)]
    [InlineData("localhost", true)]
    [InlineData("", false)]
    [InlineData("1.2.3", false)]
    [InlineData("-a.test", false)]
    [InlineData("a-.test", false)]
    [InlineData("a..test", false)]
    [InlineData("a b.test", false)]
    public void Which_names_are_asked_for(string name, bool asked) => Assert.Equal(asked, GoResolver.IsDomainName(name));

    [Fact]
    public void The_server_is_in_the_error_on_Linux_only()
    {
        var server = GoResolver.Server();
        Assert.Equal(OperatingSystem.IsLinux(), server.Length > 0);
        Assert.Equal(server.Length > 0 ? $"lookup nothing.test on {server}: no such host" : "lookup nothing.test: no such host", GoDnsError.NotFound("nothing.test").Message);
        Assert.Equal("lookup a b: no such host", GoDnsError.NotFound("a b").Message);
    }
}

/// <summary>The name of the machine's time zone, as Go's initLocal picks it on Unix.</summary>
public class LocalZoneNameTests
{
    [Theory]
    [InlineData(null, "Local")]
    [InlineData("", "UTC")]
    [InlineData(":", "UTC")]
    [InlineData("UTC", "UTC")]
    [InlineData("Europe/Sofia", "Europe/Sofia")]
    [InlineData(":Europe/Sofia", "Europe/Sofia")]
    [InlineData("No/Zone", "UTC")]
    [InlineData("/etc/localtime", "Local")]
    [InlineData("/zones/x", "/zones/x")]
    [InlineData("/zones/missing", "UTC")]
    public void TZ_decides(string? tz, string name) =>
        Assert.Equal(name, GoZoneInfo.LocalName(tz, path => path is "/etc/localtime" or "/zones/x", zone => zone == "Europe/Sofia"));

    [Fact]
    public void No_zone_file_is_UTC() => Assert.Equal("UTC", GoZoneInfo.LocalName(null, _ => false, _ => false));
}
