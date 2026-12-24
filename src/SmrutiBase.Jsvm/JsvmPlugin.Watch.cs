using SmrutiBase.Jsvm.Runtime;

namespace SmrutiBase.Jsvm;

// PocketBase's watchHooks: restart the app when anything in the hooks folder changes.
public sealed partial class JsvmPlugin
{
    readonly Lock _watchLock = new();
    readonly List<FileSystemWatcher> _watchers = [];
    Timer? _debounce;

    /// <summary>
    /// Watches the hooks folder and its subfolders (not hidden ones nor node_modules; folders made later aren't added,
    /// as with fsnotify). 50 ms after the last change it restarts the app (PocketBase's <c>app.Restart()</c>, which
    /// replaces the process with a new run of the same command); on Windows, where that isn't supported, it prints a
    /// message instead. Does nothing when the folder is missing.
    /// </summary>
    void WatchHooks()
    {
        var watchDir = _config.HooksDir;
        FileSystemInfo info = new DirectoryInfo(watchDir);
        if (!info.Exists)
        {
            if (!File.Exists(watchDir)) return; // no hooks folder to watch
            info = new FileInfo(watchDir);
        }
        if (info.LinkTarget is not null)
            watchDir = GoFilepath.EvalSymlinks(watchDir) ?? throw new IOException("failed to resolve hooksDir symlink: lstat " + watchDir + ": no such file or directory");

        _app.OnTerminate().BindFunc(e =>
        {
            CloseWatchers();
            return e.Next();
        });

        try
        {
            AddWatchDirs(watchDir, root: true);
        }
        catch
        {
            CloseWatchers();
            throw;
        }
    }

    // filepath.WalkDir over the folder: every directory, skipping hidden ones and node_modules (the root too, by name).
    void AddWatchDirs(string dir, bool root)
    {
        var name = root ? GoFilepath.Base(dir) : Path.GetFileName(dir);
        if (name.StartsWith('.') || name == "node_modules") return;
        if (!Directory.Exists(dir)) return; // a file given as the hooks folder: fsnotify watches nothing useful
        var w = new FileSystemWatcher(dir)
        {
            IncludeSubdirectories = false,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size
                | NotifyFilters.Attributes | NotifyFilters.CreationTime | NotifyFilters.Security,
            InternalBufferSize = 64 * 1024,
        };
        w.Changed += (_, e) => OnChange(GoFilepath.Join(dir, e.Name ?? ""));
        w.Created += (_, e) => OnChange(GoFilepath.Join(dir, e.Name ?? ""));
        w.Deleted += (_, e) => OnChange(GoFilepath.Join(dir, e.Name ?? ""));
        w.Renamed += (_, e) => OnChange(GoFilepath.Join(dir, e.Name ?? ""));
        w.Error += (_, e) => ColorPrintExtra(Red, "Watch error:", e.GetException());
        lock (_watchLock) _watchers.Add(w);
        w.EnableRaisingEvents = true;
        IEnumerable<string> subdirs;
        try
        {
            subdirs = Directory.EnumerateDirectories(dir).OrderBy(d => d, StringComparer.Ordinal).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return; // WalkDir ignores folders it can't read
        }
        foreach (var sub in subdirs) AddWatchDirs(sub, root: false);
    }

    void OnChange(string path)
    {
        lock (_watchLock)
        {
            _debounce?.Dispose();
            _debounce = new Timer(_ => Changed(path), null, 50, Timeout.Infinite);
        }
    }

    void Changed(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            ColorPrint(Yellow, "File " + path + " changed, please restart the app manually");
            return;
        }
        ColorPrint(Yellow, "File " + path + " changed, restarting...");
        try
        {
            _app.RestartAsync().GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            ColorPrintExtra(Red, "Failed to restart the app:", ex);
        }
    }

    void CloseWatchers()
    {
        lock (_watchLock)
        {
            foreach (var w in _watchers) w.Dispose();
            _watchers.Clear();
            _debounce?.Dispose();
            _debounce = null;
        }
    }
}
