namespace SmrutiBase;

/// <summary>The app is bootstrapped, or its bootstrap state is cleared (PocketBase's <c>core.BootstrapEvent</c>).</summary>
public sealed class BootstrapEvent : HookEvent
{
    public required SmrutiApp App { get; set; }
}

/// <summary>
/// The app is terminating (PocketBase's <c>core.TerminateEvent</c>): its command ended, or the process got SIGINT
/// (Ctrl+C) or SIGTERM, or <see cref="SmrutiApp.RestartAsync"/> is replacing the process (<see cref="IsRestart"/>; the
/// JavaScript plugin restarts the app when a hooks file changes, on Linux and macOS). A restore from a backup runs in the
/// process and fires no terminate event.
/// </summary>
public sealed class TerminateEvent : HookEvent
{
    public required SmrutiApp App { get; set; }

    public bool IsRestart { get; set; }
}

// PocketBase's Bootstrap, ClearBootstrap and the terminate step of its Execute (core/base.go, pocketbase.go).
public sealed partial class SmrutiApp
{
    private readonly Hook<BootstrapEvent> _onBootstrap = new();
    private readonly Hook<BootstrapEvent> _onBootstrapClear = new();
    private readonly Hook<TerminateEvent> _onTerminate = new();
    private readonly Store<string, object?> _store = new();

    /// <summary>
    /// Fires when the app opens its data folder, before any command runs. The default action (run by <c>e.Next()</c>)
    /// clears an earlier bootstrap, creates the data folder, opens data.db and auxiliary.db and the logs, creates the
    /// system collections, loads the collections and the settings, and removes the temporary folder.
    /// </summary>
    public Hook<BootstrapEvent> OnBootstrap() => _onBootstrap;

    /// <summary>
    /// Fires when the bootstrap state is cleared: a system handler (id "__pbCronStop__", priority 999) stops the cron
    /// scheduler, and the default action closes the logs and the databases.
    /// </summary>
    public Hook<BootstrapEvent> OnBootstrapClear() => _onBootstrapClear;

    /// <summary>
    /// Fires once the command has ended or on SIGINT/SIGTERM. The serve command's handler (id "pbGracefulShutdown",
    /// priority -9999) stops the server first; the default action clears the bootstrap state.
    /// </summary>
    public Hook<TerminateEvent> OnTerminate() => _onTerminate;

    /// <summary>The app's shared in-memory key-value store (PocketBase's <c>app.Store()</c>), for handlers and routes.</summary>
    public Store<string, object?> Store() => _store;

    /// <summary>The data folder: <c>--dir</c>, by default <c>sb_data</c> beside the executable.</summary>
    public string DataDir { get; private set; } = Path.Combine(AppContext.BaseDirectory, "sb_data");

    /// <summary>Whether the data folder is open (PocketBase's <c>IsBootstrapped</c>).</summary>
    public bool IsBootstrapped() => _state is not null;

    /// <summary>Opens the data folder through <see cref="OnBootstrap"/> (PocketBase's <c>Bootstrap</c>), clearing an earlier bootstrap first.</summary>
    public async Task BootstrapAsync()
    {
        await _onBootstrap.Trigger(new BootstrapEvent { App = this }, async e =>
        {
            await ClearBootstrapAsync();
            AppState.Open(DataDir, this);
            // PocketBase's Bootstrap applies the pending system migrations (and creates the _migrations table)
            await RunSystemMigrationsAsync();
            // what a crashed backup may have left behind (PocketBase removes its pb_data temp folder here)
            try { Directory.Delete(Path.Combine(DataDir, ".sb_temp"), recursive: true); }
            catch (Exception ex) when (ex is DirectoryNotFoundException or IOException or UnauthorizedAccessException) { /* nothing to remove */ }
        });
        if (!IsBootstrapped()) Console.Error.WriteLine("OnBootstrap hook didn't fail but the app is still not bootstrapped - maybe missing e.Next()?");
    }

    /// <summary>
    /// Closes what the bootstrap opened, through <see cref="OnBootstrapClear"/> (PocketBase's <c>ClearBootstrap</c>):
    /// the cron scheduler stops, the queued logs are written, and the databases close. Nothing happens when the app
    /// isn't bootstrapped.
    /// </summary>
    public async Task ClearBootstrapAsync()
    {
        if (!IsBootstrapped()) return;
        await _onBootstrapClear.Trigger(new BootstrapEvent { App = this }, async e =>
        {
            if (_state is not { } s) return;
            _state = null;
            await s.Logs.DisposeAsync();
            s.Data.Dispose();
            s.Aux.Dispose();
        });
    }

    /// <summary>
    /// PocketBase's Execute after the command: <see cref="OnTerminate"/> with the default action that clears the
    /// bootstrap state and then returns the command's error, joined after any error from the clearing as Go's
    /// <c>errors.Join</c> does. So a handler's <c>e.Next()</c> throws the command's error.
    /// </summary>
    private Task TerminateAsync(Exception? commandError) =>
        _onTerminate.Trigger(new TerminateEvent { App = this }, async e =>
        {
            Exception? cleared = null;
            try { await e.App.ClearBootstrapAsync(); }
            catch (Exception ex) when (ex is not OperationCanceledException) { cleared = ex; }
            if (cleared is not null && commandError is not null) throw new InvalidOperationException(cleared.Message + "\n" + commandError.Message);
            if ((cleared ?? commandError) is { } failed) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failed);
        });
}
