using System.Collections;
using System.Text;

namespace SmrutiBase;

/// <summary>One log attribute (Go's slog.Attr): a key and a value, or a group of attributes.</summary>
public readonly record struct LogAttr(string Key, object? Value)
{
    /// <summary>A group of attributes under one key (slog.Group): it is logged as an object, and left out when empty.</summary>
    public static LogAttr Group(string key, params object?[] args) => new(key, new LogGroup(LogAttrs.From(args)));
}

// The attributes of a group value.
internal sealed record LogGroup(List<LogAttr> Attrs);

/// <summary>
/// The app's logger (PocketBase's app.Logger(), a Go slog.Logger over its batch handler): entries go to the logs
/// (<c>_logs</c> in auxiliary.db, shown in the admin UI) in batches, below the settings' logs.minLevel they are dropped,
/// and nothing is kept while logs.maxDays is 0. Levels: -4 debug, 0 info, 4 warn, 8 error. The arguments are slog's:
/// key and value pairs, or <see cref="LogAttr"/> values; they become the entry's data object.
/// </summary>
public sealed class AppLogger
{
    /// <summary>The level numbers PocketBase uses.</summary>
    public const int LevelDebug = -4, LevelInfo = 0, LevelWarn = 4, LevelError = 8;

    private readonly SmrutiApp _app;
    private readonly AppLogger? _parent;
    private readonly List<LogAttr>? _attrs;
    private readonly string? _group;

    internal AppLogger(SmrutiApp app, AppLogger? parent = null, List<LogAttr>? attrs = null, string? group = null)
    {
        _app = app;
        _parent = parent;
        _attrs = attrs;
        _group = group;
    }

    /// <summary>Logs at debug level (-4).</summary>
    public void Debug(string message, params object?[] args) => Log(LevelDebug, message, args);

    /// <summary>Logs at info level (0).</summary>
    public void Info(string message, params object?[] args) => Log(LevelInfo, message, args);

    /// <summary>Logs at warn level (4).</summary>
    public void Warn(string message, params object?[] args) => Log(LevelWarn, message, args);

    /// <summary>Logs at error level (8).</summary>
    public void Error(string message, params object?[] args) => Log(LevelError, message, args);

    /// <summary>
    /// Whether an entry at <paramref name="level"/> is handled: at the settings' logs.minLevel or above, or any level in
    /// dev mode (the entry is printed then, and kept only at logs.minLevel or above).
    /// </summary>
    public bool Enabled(int level) => _app.IsBootstrapped() && (_app.IsDev() || level >= _app.State.Logs.MinLevel);

    /// <summary>Logs at any level.</summary>
    public void Log(int level, string message, params object?[] args)
    {
        if (!Enabled(level)) return;
        Handle(level, message, LogAttrs.From(args));
    }

    /// <summary>A logger that adds these attributes to every entry (slog's Logger.With).</summary>
    public AppLogger With(params object?[] args)
    {
        var attrs = LogAttrs.From(args);
        return attrs.Count == 0 ? this : new AppLogger(_app, this, attrs);
    }

    /// <summary>slog's Handler.WithAttrs.</summary>
    internal AppLogger WithAttrs(List<LogAttr> attrs) => attrs.Count == 0 ? this : new AppLogger(_app, this, attrs);

    /// <summary>BatchHandler.Handle of a slog.Record: whatever its level, with its own time (Go's zero time when null).</summary>
    internal void HandleRecord(int level, string message, List<LogAttr> attrs, DateTime? time) => Handle(level, message, attrs, json => _app.State.Logs.AddRecord(level, message, json, time));

    internal ActivityLog Queue => _app.State.Logs;

    /// <summary>A logger that puts every entry's attributes under <paramref name="name"/> (slog's Logger.WithGroup).</summary>
    public AppLogger WithGroup(string name) => name.Length == 0 ? this : new AppLogger(_app, this, group: name);

    // BatchHandler.Handle: a group wraps the attributes gathered so far, With adds its own after the entry's.
    private void Handle(int level, string message, List<LogAttr> attrs, Action<string>? add = null)
    {
        if (_group is not null) attrs = [new LogAttr(_group, new LogGroup([.. _attrs ?? [], .. attrs]))];
        else if (_attrs is not null) attrs = [.. attrs, .. _attrs];
        if (_parent is not null)
        {
            _parent.Handle(level, message, attrs, add);
            return;
        }
        var data = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var a in attrs) LogAttrs.Resolve(data, a);
        if (!_app.IsBootstrapped()) return;
        if (GoJsonWriter.TryMarshal(data) is not { } json) return; // a value Go can't write loses the entry
        if (add is null) _app.State.Logs.AddAppJson(level, message, json);
        else add(json);
    }
}

internal static class LogAttrs
{
    private const string BadKey = "!BADKEY";

    // slog's argsToAttrSlice: "key", value pairs; a LogAttr as it is; a key without a value, or any other value, under !BADKEY.
    public static List<LogAttr> From(object?[]? args)
    {
        var attrs = new List<LogAttr>();
        if (args is null) return attrs;
        for (var i = 0; i < args.Length;)
        {
            switch (args[i])
            {
                case string key when i + 1 < args.Length:
                    attrs.Add(new LogAttr(key, args[i + 1]));
                    i += 2;
                    break;
                case LogAttr a:
                    attrs.Add(a);
                    i++;
                    break;
                default:
                    attrs.Add(new LogAttr(BadKey, args[i]));
                    i++;
                    break;
            }
        }
        return attrs;
    }

    // BatchHandler.resolveAttr: empty attributes and empty groups are left out; errors become their text.
    public static void Resolve(Dictionary<string, object?> data, LogAttr a)
    {
        if (a.Key.Length == 0 && a.Value is null) return;
        if (a.Value is LogGroup g)
        {
            if (g.Attrs.Count == 0) return;
            var sub = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var s in g.Attrs) Resolve(sub, s);
            if (sub.Count > 0) data[a.Key] = sub;
            return;
        }
        data[a.Key] = Normalize(a.Value);
    }

    // normalizeLogAttrValue: maps are walked (from a list of open maps, not by recursion), errors become their text (a
    // record's failed checks: field to message). A value nested past Go's JSON limit is left as it is: a cyclic map from
    // a JS hook, which the JSON writer then refuses, so the entry is lost (PocketBase's walk never ends there).
    private static object? Normalize(object? v)
    {
        var result = One(v, out var first);
        if (first is null) return result;
        var open = new List<(IDictionaryEnumerator Source, Dictionary<string, object?> Target)> { first.Value };
        while (open.Count > 0)
        {
            var (source, target) = open[^1];
            if (!source.MoveNext())
            {
                open.RemoveAt(open.Count - 1);
                continue;
            }
            var key = GoCast.ToString(source.Key);
            if (open.Count > 10000)
            {
                target[key] = source.Value;
                continue;
            }
            target[key] = One(source.Value, out var next);
            if (next is { } n) open.Add(n);
        }
        return result;

        static object? One(object? v, out (IDictionaryEnumerator, Dictionary<string, object?>)? open)
        {
            open = null;
            switch (v)
            {
                case ValidationException { Tree: null } ve:
                    return ve.Errors.ToDictionary(x => x.Key, x => (object?)GoErrorText.Raw(x.Value), StringComparer.Ordinal);
                case ScriptException script:
                    return script.GoText; // with the place it was thrown at
                case Exception ex:
                    return GoErrorText.Of(ex);
                case IDictionary dict:
                    var map = new Dictionary<string, object?>(StringComparer.Ordinal);
                    open = (dict.GetEnumerator(), map);
                    return map;
                default:
                    return v;
            }
        }
    }
}
