using System.Diagnostics;
using System.Formats.Tar;
using System.Globalization;
using System.IO.Compression;
using System.Reflection;
using System.Text;
using SmrutiBase.GoHttp;

namespace SmrutiBase.Server;

/// <summary>
/// <c>smrutibase update</c>: replaces this program with the one of the latest release, as PocketBase's update plugin does,
/// with its questions and texts. Safer than there: the downloaded archive must match the release's checksums.txt, the new
/// program must start here and give its version, and the backup is made before anything is replaced. Whatever fails, the
/// program that ran stays in its place. Only the prebuilt program has the command: a server built on the library would
/// be replaced by this one.
/// </summary>
internal static class UpdateCommand
{
    private const string Repository = "TejpallPathak/smrutibase", Program = "smrutibase", StageName = ".smrutibase-update";

    /// <summary>GitHub's API, or another address with the same answers (a mirror; the tests' own server).</summary>
    private const string UrlVariable = "SB_UPDATE_URL";

    private sealed class UpdateException(string message) : Exception(message);

    private sealed record Release(string Tag, string Url, string Notes, List<(string Name, string Url)> Files)
    {
        public string Version => Tag.StartsWith('v') ? Tag[1..] : Tag;
        public string UrlOf(string name) => Files.Find(f => f.Name == name).Url
            ?? throw new UpdateException($"release {Tag} has no {name}" + (name == "checksums.txt" ? "" : ": there is no program for this system in it"));
    }

    public static void Register(SmrutiApp app)
    {
        var command = new GoCommand
        {
            Use = "update",
            Short = "Automatically updates the current app executable with the latest available version",
            SilenceUsage = true,
            RunE = (cmd, _) => RunAsync(app, cmd.Flags().GetBool("backup")),
        };
        command.PersistentFlags().Define(GoFlagKind.Bool, "backup", true, "Creates an sb_data backup before the executable is replaced");
        app.RootCmd.Add(command);
    }

    private static async Task RunAsync(SmrutiApp app, bool withBackup)
    {
        string[]? notes =
            File.Exists("/.dockerenv") ? ["NB! It seems that you are in a Docker container.", "The update command may not work as expected in this context because usually the version of the app is managed by the container image itself."] :
            File.Exists("/etc/NIXOS") ? ["NB! It seems that you are in a NixOS.", "Due to the non-standard filesystem implementation of the environment, the update command may not work as expected."] : null;
        if (notes is not null)
        {
            foreach (var note in notes) Say("33", note);
            if (!MigrationsRunner.YesNoPrompt("Do you want to proceed with the update?", false))
            {
                Console.WriteLine("The command has been cancelled.");
                return;
            }
        }
        await UpdateAsync(app, withBackup);
    }

    private static async Task UpdateAsync(SmrutiApp app, bool withBackup)
    {
        Say("33", "Fetching release information...");
        var current = SmrutiApp.AppVersion();
        var latest = await FetchLatestAsync();
        if (CompareVersions(current, latest.Version) <= 0)
        {
            Say("32", $"You already have the latest version {current}.");
            return;
        }
        var rid = typeof(UpdateCommand).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == "RuntimeIdentifier")?.Value ?? "";
        var archive = $"{Program}-{latest.Version}-{rid}{(rid.StartsWith("win-", StringComparison.Ordinal) ? ".zip" : ".tar.gz")}";
        var (archiveUrl, checksumsUrl) = (latest.UrlOf(archive), latest.UrlOf("checksums.txt"));

        var target = CurrentProgram();
        var folder = Path.GetDirectoryName(target)!;
        // beside the program, so that the new one is moved into its place on the same disk, by whoever may write there
        var stage = Path.Combine(folder, StageName);
        try
        {
            if (Directory.Exists(stage)) Directory.Delete(stage, recursive: true); // of an update that was killed
            Directory.CreateDirectory(stage);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new UpdateException($"the folder of the executable can't be written to, so run the command as the user who owns it: {ex.Message}");
        }
        try
        {
            Say("33", $"Downloading {archive}...");
            var checksums = Encoding.UTF8.GetString(await GetAsync(checksumsUrl, "download checksums.txt", TimeSpan.FromMinutes(1)));
            var bytes = await GetAsync(archiveUrl, "download " + archive, TimeSpan.FromMinutes(30));
            Verify(archive, bytes, checksums);

            Say("33", $"Extracting {archive}...");
            var files = Extract(archive, bytes, stage);
            var name = Path.GetExtension(archive) == ".zip" ? Program + ".exe" : Program;
            if (!files.Contains(name)) throw new UpdateException($"{archive} has no {name}");
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(Path.Combine(stage, name), File.GetUnixFileMode(target) | UnixFileMode.UserRead | UnixFileMode.UserExecute);
            await TryAsync(Path.Combine(stage, name), latest.Version);

            if (withBackup)
            {
                Say("33", "Creating sb_data backup...");
                await app.State.Backups.CreateAsync($"@update_{latest.Tag}.zip");
            }

            Say("33", "Replacing the executable...");
            // the libraries first (macOS has SQLite's beside the program), the program last
            Replace([.. files.Where(f => f != name).Select(f => (Path.Combine(stage, f), Path.Combine(folder, f))), (Path.Combine(stage, name), target)]);
        }
        finally
        {
            try { Directory.Delete(stage, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { app.Logger().Debug("Failed to delete the update's folder", "folder", stage, "error", ex.Message); }
        }

        if (latest.Notes.Trim() is { Length: > 0 } text)
        {
            Console.WriteLine();
            Say("36", $"{latest.Tag} release notes:");
            Say("36", text.ReplaceLineEndings("\n"));
        }
        Console.WriteLine();
        Say("90", "---");
        Console.WriteLine();
        Say("32", "Update completed successfully! You can start the executable as usual.");
        Console.WriteLine("A server that still runs keeps the old version until you restart it.");
        if (File.Exists(target + ".old")) Console.WriteLine($"Windows can't delete a program that runs, so the old one is still there as {Path.GetFileName(target)}.old. You can delete it.");
        Console.WriteLine();
    }

    private static void Say(string color, string text) => Console.WriteLine(GoColor.Paint(color, text));

    /// <summary>The file this program runs from, behind any links.</summary>
    private static string CurrentProgram()
    {
        var path = Environment.ProcessPath ?? throw new UpdateException("the path of the executable is unknown");
        path = File.ResolveLinkTarget(path, returnFinalTarget: true)?.FullName ?? path;
        return Path.GetFileNameWithoutExtension(path) != "dotnet" ? path : throw new UpdateException("this isn't the released program: it runs with \"dotnet\"");
    }

    // ---- the release ---------------------------------------------------------------------------------------------------

    private static async Task<Release> FetchLatestAsync()
    {
        var api = Environment.GetEnvironmentVariable(UrlVariable) is { Length: > 0 } other ? other.TrimEnd('/') : "https://api.github.com";
        using var doc = Json.Parse(await GetAsync($"{api}/repos/{Repository}/releases/latest", "fetch the latest release", TimeSpan.FromMinutes(1), "application/vnd.github+json"));
        var root = doc.RootElement;
        var files = new List<(string, string)>();
        if (root.ValueKind == System.Text.Json.JsonValueKind.Object && root.TryGetProperty("assets", out var assets) && assets.ValueKind == System.Text.Json.JsonValueKind.Array)
            foreach (var a in assets.EnumerateArray()) files.Add((Text(a, "name"), Text(a, "browser_download_url")));
        var tag = Text(root, "tag_name");
        return tag.Length > 0 ? new Release(tag, Text(root, "html_url"), Text(root, "body"), files) : throw new UpdateException("no releases found");

        static string Text(System.Text.Json.JsonElement e, string key) =>
            e.ValueKind == System.Text.Json.JsonValueKind.Object && e.TryGetProperty(key, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.String ? v.GetString()! : "";
    }

    private static async Task<byte[]> GetAsync(string url, string what, TimeSpan timeout, string accept = "*/*")
    {
        using var end = new CancellationTokenSource(timeout);
        try
        {
            var request = GoHttpClient.NewRequest("GET", url, []);
            request.Header.Set("User-Agent", Program); // GitHub's API answers nobody without one
            request.Header.Set("Accept", accept);
            var response = await GoHttpClient.DoAsync(request, end.Token);
            var body = await response.ReadBodyAsync(end.Token);
            return response.StatusCode < 400 ? body : throw new UpdateException($"({response.StatusCode}) failed to {what}" + (body.Length is > 0 and < 4000 ? ":\n" + Encoding.UTF8.GetString(body) : ""));
        }
        catch (GoNetError ex) { throw new UpdateException($"failed to {what}: {ex.Message}"); }
        catch (OperationCanceledException) { throw new UpdateException($"failed to {what}: it took more than {timeout.TotalMinutes.ToString(CultureInfo.InvariantCulture)} minute(s)"); }
    }

    /// <summary>PocketBase's compareVersions: 1 when <paramref name="b"/> is newer, -1 when <paramref name="a"/> is.</summary>
    private static int CompareVersions(string a, string b)
    {
        var (x, y) = (a.TrimStart('v').Split('.'), b.TrimStart('v').Split('.'));
        for (var i = 0; i < Math.Max(x.Length, y.Length); i++)
        {
            var order = Number(y, i).CompareTo(Number(x, i));
            if (order != 0) return order;
        }
        return 0;
        static int Number(string[] parts, int i) => i < parts.Length && int.TryParse(parts[i], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n) ? n : 0;
    }

    /// <summary>The archive is the one that the release's checksums.txt names ("&lt;sha-256&gt;  &lt;file&gt;" lines).</summary>
    private static void Verify(string name, byte[] bytes, string checksums)
    {
        var expected = checksums.Split('\n').Select(line => line.Split(' ', 2, StringSplitOptions.TrimEntries)).FirstOrDefault(p => p.Length == 2 && p[1].TrimStart('*') == name)?[0]
            ?? throw new UpdateException($"checksums.txt doesn't name {name}. Nothing was changed.");
        if (!string.Equals(Crypto.Sha256Hex(bytes), expected, StringComparison.OrdinalIgnoreCase))
            throw new UpdateException($"{name} doesn't match its checksum: the download is damaged or was changed. Nothing was changed.");
    }

    // ---- the files -----------------------------------------------------------------------------------------------------

    /// <summary>Writes the program and the libraries beside it into <paramref name="to"/>. The archive has one folder with everything in it.</summary>
    private static List<string> Extract(string archive, byte[] bytes, string to)
    {
        var files = new List<string>();
        void Take(string path, Func<Stream> open)
        {
            var parts = path.TrimStart('.', '/').Split('/');
            if (parts.Length != 2 || !(parts[1] is Program or Program + ".exe" || Path.GetExtension(parts[1]) is ".dylib" or ".so" or ".dll") || parts[1].AsSpan().ContainsAny('\\', ':')) return;
            using (var from = open())
            using (var file = File.Create(Path.Combine(to, parts[1]))) from.CopyTo(file);
            files.Add(parts[1]);
        }
        try
        {
            using var memory = new MemoryStream(bytes, writable: false);
            if (archive.EndsWith(".zip", StringComparison.Ordinal))
            {
                using var zip = new ZipArchive(memory, ZipArchiveMode.Read);
                foreach (var entry in zip.Entries) Take(entry.FullName, entry.Open);
            }
            else
            {
                using var tar = new TarReader(new GZipStream(memory, CompressionMode.Decompress));
                while (tar.GetNextEntry() is { } entry)
                    if (entry is { EntryType: TarEntryType.RegularFile or TarEntryType.V7RegularFile, DataStream: { } data }) Take(entry.Name, () => data);
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException) { throw new UpdateException($"{archive} can't be read: {ex.Message}"); }
        return files;
    }

    /// <summary>Starts the new program once: a wrong CPU, an old C library or a virus scanner shows before anything is replaced.</summary>
    private static async Task TryAsync(string program, string version)
    {
        string output;
        try
        {
            using var process = Process.Start(new ProcessStartInfo(program, ["--version"]) { RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true })!;
            process.StandardInput.Close();
            var texts = Task.WhenAll(process.StandardOutput.ReadToEndAsync(), process.StandardError.ReadToEndAsync());
            using var end = new CancellationTokenSource(TimeSpan.FromMinutes(1));
            try { await process.WaitForExitAsync(end.Token); }
            catch (OperationCanceledException) { process.Kill(entireProcessTree: true); throw new UpdateException("the new program doesn't answer on this system. Nothing was changed."); }
            output = string.Concat(await texts).Trim();
            if (process.ExitCode == 0 && output.EndsWith(" version " + version, StringComparison.Ordinal)) return;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException) { output = ex.Message; }
        throw new UpdateException($"the new program doesn't start on this system. Nothing was changed.\n{output}");
    }

    /// <summary>Moves each new file into its place, the present one beside it as ".old" until all are there. A failure puts everything back.</summary>
    private static void Replace(List<(string New, string Target)> files)
    {
        var moved = new List<(string Target, bool HadOld)>();
        try
        {
            foreach (var (fresh, target) in files)
            {
                var hadOld = File.Exists(target);
                if (hadOld) Move(target, target + ".old", "rename the current executable");
                moved.Add((target, hadOld));
                Move(fresh, target, "replace the executable");
            }
        }
        catch
        {
            foreach (var (target, hadOld) in Enumerable.Reverse(moved))
                if (hadOld) Move(target + ".old", target, "put the current executable back");
                else File.Delete(target);
            throw;
        }
        foreach (var (target, _) in moved)
            try { File.Delete(target + ".old"); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* Windows: it still runs */ }
    }

    // A virus scanner can hold a new program for a moment.
    private static void Move(string from, string to, string what)
    {
        for (var tries = 1; ; tries++)
            try { File.Move(from, to, overwrite: true); return; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (tries == 20) throw new UpdateException($"failed to {what}: {ex.Message}");
                Thread.Sleep(100);
            }
    }
}
