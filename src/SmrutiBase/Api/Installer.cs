namespace SmrutiBase;

// PocketBase's apis/installer.go: the first superuser, made in the browser.
public static partial class Apis
{
    /// <summary>
    /// PocketBase's DefaultInstallerFunc: opens the admin UI's installer page (<c>/_/#/pbinstall/&lt;token&gt;</c>, with a
    /// 30-minute auth token of <paramref name="systemSuperuser"/>) in the browser and prints its address, so the first
    /// superuser can be created there. Without the admin UI it prints the command that creates one.
    /// </summary>
    public static Task DefaultInstallerFunc(SmrutiApp app, Rec systemSuperuser, string baseUrl)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(systemSuperuser);
        ArgumentNullException.ThrowIfNull(baseUrl);
        var exe = Environment.GetCommandLineArgs()[0];
        if (!app.State.Admin.Available)
        {
            Console.Out.Write(GoColor.Paint("35", $"You can create your first superuser by running: {exe} superuser upsert EMAIL PASS\n"));
            return Task.CompletedTask;
        }
        var token = systemSuperuser.NewStaticAuthToken(TimeSpan.FromMinutes(30));
        var url = $"{baseUrl.TrimEnd('/')}/_/#/pbinstall/{token}";
        // Errors are ignored: the text below is the fallback.
        try { GoExec.LaunchUrl(url); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { }
        Console.Out.Write(
            GoColor.Paint("35", "\n(!) Launch the URL below in the browser if it hasn't been open already to create your first superuser account:\n")
            + GoColor.Paint("1;36", url + "\n")
            + GoColor.Paint("90;3", $"(you can also create your first superuser by running: {exe} superuser upsert EMAIL PASS)\n\n"));
        return Task.CompletedTask;
    }

    // PocketBase's loadInstaller: nothing to do with no installer function or when a superuser exists.
    internal static async Task LoadInstallerAsync(SmrutiApp app, string baseUrl, Func<SmrutiApp, Rec, string, Task>? installerFunc)
    {
        if (installerFunc is null || !NeedInstallerSuperuser(app)) return;
        var superuser = await FindOrCreateInstallerSuperuserAsync(app);
        await installerFunc(app, superuser, baseUrl);
    }

    // needInstallerSuperuser: no superuser but the installer's own (a failed count means no installer).
    private static bool NeedInstallerSuperuser(SmrutiApp app)
    {
        try
        {
            var s = app.State;
            var c = s.Collections.Get(Collection.SuperusersName);
            var q = new SqlQuery();
            q.Wheres.Add($"NOT ({c.Quoted}.`email`={q.P.Add(SmrutiApp.DefaultInstallerEmail)})");
            return s.Records.Count(c, q) == 0;
        }
        catch (Exception ex) when (ex is ApiException or Microsoft.Data.Sqlite.SqliteException)
        {
            return false;
        }
    }

    // findOrCreateInstallerSuperuser: the installer superuser, made with a random password when it is missing.
    private static async Task<Rec> FindOrCreateInstallerSuperuserAsync(SmrutiApp app)
    {
        var s = app.State;
        var col = s.Collections.Find(Collection.SuperusersName) ?? throw new InvalidOperationException("sql: no rows in result set");
        if (RecordsApi.FindByEmail(s, col, SmrutiApp.DefaultInstallerEmail) is { } existing) return existing;
        var record = Rec.New(col);
        record.SetEmail(SmrutiApp.DefaultInstallerEmail);
        record.SetRandomPassword();
        await app.SaveAsync(record);
        return record;
    }
}
