namespace SmrutiBase;

// The app's cron scheduler and PocketBase's system jobs (core/base.go, core/backup.go, core/mfa_model.go,
// core/otp_model.go): the scheduler starts when the app serves and stops when its bootstrap is cleared, and the jobs
// keep PocketBase's ids and schedules, so GET /api/crons lists the same ones.
public sealed partial class SmrutiApp
{
    private readonly Cron _cron = new();

    /// <summary>The id of the backup job, which exists while settings.backups.cron is set.</summary>
    internal const string AutobackupJobId = "__pbAutoBackup__";

    /// <summary>
    /// The app's cron scheduler (PocketBase's <c>app.Cron()</c>): add a job with
    /// <c>app.Cron().Add("id", "0 * * * *", () => ...)</c>, for example in an <see cref="OnBootstrap"/> handler after
    /// <c>e.Next()</c>. Jobs run only while the app serves (the scheduler starts in <see cref="OnServe"/>), each in the
    /// background. The system jobs' ids start with "__pb".
    /// </summary>
    public Cron Cron() => _cron;

    // registerBaseHooks: start the scheduler with the server, stop it with the bootstrap, and the database job.
    private void RegisterCronHooks()
    {
        OnServe().Bind(new HookHandler<ServeEvent>
        {
            Id = "__pbCronStart__",
            Priority = 999,
            Func = e =>
            {
                e.App.Cron().Start();
                return e.Next();
            },
        });
        _onBootstrapClear.Bind(new HookHandler<BootstrapEvent>
        {
            Id = "__pbCronStop__",
            Priority = 999,
            Func = e =>
            {
                e.App.Cron().Stop();
                return e.Next();
            },
        });

        // Twice a day: the WAL files are checkpointed and truncated, and SQLite's query planner statistics refreshed.
        _cron.Add("__pbDBOptimize__", "0 */12 * * *", () =>
        {
            var s = State;
            try { s.Data.Exec("PRAGMA wal_checkpoint(TRUNCATE)"); }
            catch (Exception ex) { s.Logs.AddApp(4, "Failed to run periodic PRAGMA wal_checkpoint for the main DB", ("error", ex.Message)); }
            try { s.Aux.Exec("PRAGMA wal_checkpoint(TRUNCATE)"); }
            catch (Exception ex) { s.Logs.AddApp(4, "Failed to run periodic PRAGMA wal_checkpoint for the auxiliary DB", ("error", ex.Message)); }
            // the default mask 0xfffe + 0x10000: every table is checked, not just the ones queried lately
            try { s.Data.Exec("PRAGMA optimize=0x1fffe"); }
            catch (Exception ex) { s.Logs.AddApp(4, "Failed to run periodic PRAGMA optimize for the main DB", ("error", ex.Message)); }
            try { s.Aux.Exec("PRAGMA optimize=0x1fffe"); }
            catch (Exception ex) { s.Logs.AddApp(4, "Failed to run periodic PRAGMA optimize for the auxiliary DB", ("error", ex.Message)); }
        });
    }

    // initLogger: every 6 hours, the logs older than logs.maxDays go. Added at each bootstrap, once the logs are open.
    internal void AddLogsCleanupJob() => _cron.Add("__pbLogsCleanup__", "0 */6 * * *", async () =>
    {
        var s = State;
        try { await s.Logs.DeleteOldAsync(); }
        catch (Exception ex) { s.Logs.AddApp(4, "Failed to delete old logs", ("error", ex.Message)); }
        // the delete and the vacuum leave a large WAL file
        try { s.Aux.Exec("PRAGMA wal_checkpoint(TRUNCATE)"); }
        catch (Exception ex) { s.Logs.AddApp(4, "Failed to run PRAGMA wal_checkpoint after logs cleanup", ("error", ex.Message)); }
    });

    // registerMFAHooks and registerOTPHooks: every hour, the expired MFA sessions and one-time passwords go.
    private void RegisterAuthCleanupJobs()
    {
        _cron.Add("__pbMFACleanup__", "0 * * * *", async () =>
        {
            var s = State;
            try { await AuthRecords.DeleteExpiredMfasAsync(s); }
            catch (Exception ex) { s.Logs.AddApp(4, "Failed to delete expired MFA sessions", ("error", ex.Message)); }
        });
        _cron.Add("__pbOTPCleanup__", "0 * * * *", async () =>
        {
            var s = State;
            try { await AuthRecords.DeleteExpiredOtpsAsync(s); }
            catch (Exception ex) { s.Logs.AddApp(4, "Failed to delete expired OTP sessions", ("error", ex.Message)); }
        });
    }

    // registerAutobackupHooks: the backup job follows settings.backups.cron, after every bootstrap and settings reload.
    private void RegisterAutobackupHooks()
    {
        _onBootstrap.BindFunc(async e =>
        {
            await e.Next();
            LoadAutobackupJob();
        });
        _onSettingsReload.BindFunc(async e =>
        {
            await e.Next();
            LoadAutobackupJob();
        });
    }

    private void LoadAutobackupJob()
    {
        var rawSchedule = State.Settings.Current.Backups.Cron;
        if (rawSchedule.Length == 0)
        {
            _cron.Remove(AutobackupJobId);
            return;
        }
        // The settings validate the expression, so this doesn't fail; PocketBase ignores the error if it does.
        try { _cron.Add(AutobackupJobId, rawSchedule, RunAutobackupAsync); }
        catch (ArgumentException) { /* an invalid expression: no job */ }
    }

    /// <summary>
    /// The backup job: a backup named "@auto_sb_backup_&lt;app name&gt;_&lt;time&gt;.zip"; when it fails, an error log
    /// and an alert e-mail to every superuser. Then, with backups.cronMaxKeep set, only that many of the newest
    /// "@auto_sb_backup_" backups are kept (manual backups are never removed).
    /// </summary>
    private async Task RunAutobackupAsync()
    {
        const string AutoPrefix = "@auto_sb_backup_";
        var s = State;
        var name = s.Backups.GenerateName(AutoPrefix);
        try { await s.Backups.CreateAsync(name); }
        catch (Exception ex)
        {
            s.Logs.AddApp(8, "[Backup cron] Failed to create backup", ("name", name), ("error", ex.Message));
            try { await Mailer.SendSystemAlertToAllSuperusersAsync(s, "Autobackup failure", "Failed to create/upload automated backup. Raw error:\n" + ex.Message); }
            catch (Exception alertError) { s.Logs.AddApp(4, "[Backup cron] Failed to send backup error alerts", ("name", name), ("error", alertError.Message)); }
        }

        var maxKeep = s.Settings.Current.Backups.CronMaxKeep;
        if (maxKeep == 0) return; // no explicit limit

        Filesystem fsys;
        try { fsys = s.Backups.NewBackupsFilesystem(); }
        catch (Exception ex)
        {
            s.Logs.AddApp(8, "[Backup cron] Failed to initialize the backup filesystem", ("error", ex.Message));
            return;
        }
        try
        {
            List<Blob.BlobListObject> files;
            try { files = await fsys.ListAsync(AutoPrefix); }
            catch (Exception ex)
            {
                s.Logs.AddApp(8, "[Backup cron] Failed to list autogenerated backups", ("error", ex.Message));
                return;
            }
            if (maxKeep >= files.Count) return; // nothing to remove

            // newest first; only the newest maxKeep stay
            files = [.. files.OrderByDescending(f => f.ModTime)];
            foreach (var f in files.Skip((int)maxKeep))
            {
                try { await fsys.DeleteAsync(f.Key); }
                catch (Exception ex) { s.Logs.AddApp(8, "[Backup cron] Failed to remove old autogenerated backup", ("key", f.Key), ("error", ex.Message)); }
            }
        }
        finally { fsys.Close(); }
    }
}
