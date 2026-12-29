using System.Text;

namespace SmrutiBase;

/// <summary>
/// <c>smrutibase migrate up|down [n]|create name|collections|history-sync</c>: PocketBase's migratecmd plugin
/// (plugins/migratecmd), with C# templates where a Go program gets Go ones. Without a known argument the migrations
/// runner gets the arguments (<see cref="MigrationsRunner.RunAsync"/>), so <c>migrate</c> alone applies the pending
/// migrations and an unknown argument is its "unsupported command" error. <c>collections</c> writes
/// every collection into a new migration file (<see cref="MigrationTemplates"/>).
/// </summary>
internal static class MigrateCli
{
    public static async Task RunAsync(SmrutiApp app, IReadOnlyList<string> args, string? migrationsDir)
    {
        var cmd = args.Count > 0 ? args[0] : "";
        switch (cmd)
        {
            case "create":
                Create(app, args.Skip(1).ToList(), migrationsDir);
                return;
            case "collections":
                Collections(app, migrationsDir);
                return;
            default:
                // the system migrations ran in the bootstrap; the list holds them too, as PocketBase's does
                await new MigrationsRunner(app, SmrutiApp.AllMigrations()).RunAsync(args);
                return;
        }
    }

    /// <summary>The migrations folder: <c>--migrationsDir</c>, or PocketBase's default beside the data folder.</summary>
    private static string Dir(SmrutiApp app, string? migrationsDir) =>
        // Go's default: filepath.Join(dataDir, "../pb_migrations") for JavaScript templates, "../migrations" otherwise
        migrationsDir ?? GoJoin(app.DataDir, app.MigrationsTemplateLang == "js" ? "../sb_migrations" : "../migrations");

    // PocketBase's migrateCollectionsHandler: a migration file that imports every collection, the oldest first.
    private static void Collections(SmrutiApp app, string? migrationsDir)
    {
        var collections = app.State.Collections.InTableOrder.OrderBy(c => c.Created, StringComparer.Ordinal).ToList();
        Create(app, ["collections_snapshot"], migrationsDir, name => app.MigrationsTemplateLang == "js"
            ? MigrationTemplates.JsSnapshot(collections)
            : MigrationTemplates.CsSnapshot(name, collections));
    }

    // PocketBase's migrateCreateHandler: <unix seconds>_<snake_case name>.js (or .cs) in the migrations folder, after a prompt.
    private static void Create(SmrutiApp app, List<string> args, string? migrationsDir, Func<string, string>? template = null)
    {
        if (args.Count < 1) throw new MigrationException("missing migration file name");
        var js = app.MigrationsTemplateLang == "js";
        var dir = Dir(app, migrationsDir);
        var name = $"{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}_{FileStorage.Snakecase(args[0])}";
        var resultFilePath = PathJoin(dir, name + (js ? ".js" : ".cs"));
        if (!MigrationsRunner.YesNoPrompt($"Do you really want to create migration {Go.Quote(resultFilePath)}?", false))
        {
            Console.WriteLine("The command has been cancelled");
            return;
        }
        Directory.CreateDirectory(dir);
        var text = template?.Invoke(name) ?? (js ? MigrationTemplates.JsBlank : MigrationTemplates.CsBlank(name));
        try { File.WriteAllText(resultFilePath, text); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new MigrationException($"failed to save migration file {Go.Quote(resultFilePath)}: {ex.Message}", ex);
        }
        Console.WriteLine($"Successfully created file {Go.Quote(resultFilePath)}");
    }

    /// <summary>
    /// <c>--automigrate</c> (PocketBase's automigrateOnCollectionChange): a collection created, changed or deleted
    /// through the API or the admin UI writes a JavaScript migration that makes the same change, already recorded as
    /// applied here, so another copy of the app gets it from the file.
    /// </summary>
    internal static void BindAutomigrate(SmrutiApp app, string migrationsDir)
    {
        long last = 0; // the number of the file written last
        app.OnCollectionCreateRequest().BindFunc(OnChange);
        app.OnCollectionUpdateRequest().BindFunc(OnChange);
        app.OnCollectionDeleteRequest().BindFunc(OnChange);

        async Task OnChange(CollectionRequestEvent e)
        {
            var id = e.Collection.Id;
            MigrationTemplates.State? old = null;
            if (!e.Collection.IsNew)
                old = MigrationTemplates.State.Of(e.App.FindCollectionByNameOrId(id) ?? throw new ApiException(500, "") { Details = "sql: no rows in result set" });

            await e.Next();

            var now = app.FindCollectionByNameOrId(e.Collection.Id) is { } saved ? MigrationTemplates.State.Of(saved) : null;
            if (MigrationTemplates.JsDiff(now, old) is not { } template) return; // no changes

            var action = now is null ? "deleted_" + FileName(old!.Name) : old is null ? "created_" + FileName(now.Name) : "updated_" + FileName(old.Name);
            await app.RunInTransactionAsync(async () =>
            {
                // Better than PocketBase on purpose (D34): there two changes of a collection within one second have the same
                // file name, so the second is lost, and files of one second run in the order of their names. Here each has a
                // number of its own, in the order they were made (one transaction runs at a time).
                last = Math.Max(DateTimeOffset.UtcNow.ToUnixTimeSeconds(), last + 1);
                var name = $"{last}_{action}.js";
                await MigrationsRunner.SaveAppliedMigrationAsync(app, name);
                try { GoOs.MkdirAll(migrationsDir, 0x1FF); }
                catch (Exception ex) when (ex is not OperationCanceledException) { throw new MigrationException("failed to create migration dir: " + ex.Message, ex); }
                try { GoOs.WriteFile(GoFilepath.Join(migrationsDir, name), Encoding.UTF8.GetBytes(template), 0x1A4); }
                catch (Exception ex) when (ex is not OperationCanceledException) { throw new MigrationException("failed to save automigrate file: " + ex.Message, ex); }
            });
        }
    }

    // normalizeCollectionName: Go skips files that end in _test, so such a name gets one more "_".
    private static string FileName(string collection) => collection.EndsWith("test", StringComparison.OrdinalIgnoreCase) ? collection + "_" : collection;

    // Go's path.Join(dir, file): joined with "/" and cleaned lexically (a Windows folder keeps its backslashes).
    private static string PathJoin(string dir, string file) => dir.Length == 0 ? file : GoPathClean(dir + "/" + file, '/');

    // Go's filepath.Join: the OS separator, cleaned lexically (relative stays relative).
    private static string GoJoin(string a, string b)
    {
        var sep = Path.DirectorySeparatorChar;
        var joined = a.Length == 0 ? b : a + sep + b;
        if (sep == '\\') joined = joined.Replace('/', '\\');
        return GoPathClean(joined, sep);
    }

    // Go's path.Clean / filepath.Clean: drops "." and empty parts, resolves ".." lexically, keeps a rooted start.
    internal static string GoPathClean(string path, char sep)
    {
        if (path.Length == 0) return ".";
        var volume = "";
        if (sep == '\\' && path.Length >= 2 && path[1] == ':') { volume = path[..2]; path = path[2..]; }
        var rooted = path.Length > 0 && (path[0] == sep || sep == '\\' && path[0] == '/');
        var parts = new List<string>();
        foreach (var part in path.Split(sep == '\\' ? ['\\', '/'] : ['/']))
        {
            if (part.Length == 0 || part == ".") continue;
            if (part == "..")
            {
                if (parts.Count > 0 && parts[^1] != "..") parts.RemoveAt(parts.Count - 1);
                else if (!rooted) parts.Add("..");
                continue;
            }
            parts.Add(part);
        }
        var cleaned = (rooted ? sep.ToString() : "") + string.Join(sep, parts);
        return volume + (cleaned.Length == 0 ? "." : cleaned);
    }

    /// <summary>The migrate command's help text (PocketBase's).</summary>
    internal const string Description = """
        Supported arguments are:
        - up            - runs all available migrations
        - down [number] - reverts the last [number] applied migrations
        - create name   - creates new blank migration template file
        - collections   - creates new migration file with snapshot of the local collections configuration
        - history-sync  - ensures that the _migrations history table doesn't have references to deleted migration files
        """;
}
