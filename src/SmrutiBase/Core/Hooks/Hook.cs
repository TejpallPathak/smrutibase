namespace SmrutiBase;

// A port of PocketBase's tools/hook package (hook.go, tagged.go, event.go). Go handlers return an error; here they
// return a Task and fail by throwing, so an error travels back through the handlers that awaited Next(), exactly as
// a Go error is returned through their `return e.Next()`.

/// <summary>
/// The base of every hook event (PocketBase's <c>hook.Event</c>). A handler calls <see cref="Next"/> to run the rest
/// of the hook's chain; a handler that doesn't call it stops the chain there.
/// </summary>
public class HookEvent
{
    /// <summary>Runs the next handler in the hook's chain, if there is one.</summary>
    public Task Next() => NextFunc is null ? Task.CompletedTask : NextFunc();

    /// <summary>Any data the handlers of one event pass to each other (PocketBase's <c>Event.Extra</c>).</summary>
    public Dictionary<string, object?>? Extra { get; set; }

    internal Func<Task>? NextFunc { get; set; }
}

/// <summary>An event with tags (PocketBase's <c>hook.Tagger</c>), for example a record's collection id and name.</summary>
public interface IHookTagger
{
    /// <summary>The event's tags; a <see cref="TaggedHook{T}"/> runs its handlers only when one of them matches.</summary>
    IReadOnlyList<string> Tags { get; }
}

/// <summary>One handler of a hook (PocketBase's <c>hook.Handler</c>).</summary>
public sealed class HookHandler<T> where T : HookEvent
{
    /// <summary>The handler. It must await <c>e.Next()</c> for the chain to go on.</summary>
    public required Func<T, Task> Func { get; set; }

    /// <summary>The handler's id, for <see cref="Hook{T}.Unbind"/>. Generated when empty; binding a handler with an
    /// id that is already bound replaces that handler.</summary>
    public string Id { get; set; } = "";

    /// <summary>Lower runs earlier. Handlers with the same priority run in the order they were bound.</summary>
    public int Priority { get; set; }

    internal bool BuiltIn { get; set; }

    /// <summary>The tags of the <see cref="TaggedHook{T}"/> it was bound with; empty: it runs for every event.</summary>
    internal string[] Tags { get; set; } = [];
}

/// <summary>A list of handlers run in order for one kind of event (PocketBase's <c>hook.Hook</c>). Safe to use from
/// several threads; binding while an event runs affects only later events.</summary>
public sealed class Hook<T> where T : HookEvent
{
    private readonly Lock _lock = new();
    private volatile HookHandler<T>[] _handlers = [];

    /// <summary>Adds a handler, or replaces the bound handler with the same id. Returns the handler's id.</summary>
    public string Bind(HookHandler<T> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        lock (_lock)
        {
            var list = new List<HookHandler<T>>(_handlers);
            var exists = false;
            if (string.IsNullOrEmpty(handler.Id))
            {
                do handler.Id = NewHandlerId();
                while (list.Exists(h => h.Id == handler.Id));
            }
            else
            {
                var i = list.FindIndex(h => h.Id == handler.Id);
                if (i >= 0)
                {
                    list[i] = handler;
                    exists = true;
                }
            }
            if (!exists) list.Add(handler);
            // A stable sort by priority, keeping the bind order of equal priorities (Go's sort.SliceStable).
            _handlers = [.. list.OrderBy(h => h.Priority)];
            return handler.Id;
        }
    }

    /// <summary>Adds a handler with priority 0 and a generated id. Returns the id.</summary>
    public string BindFunc(Func<T, Task> func) => Bind(new HookHandler<T> { Func = func });

    /// <summary>Removes the handlers with these ids; unknown ids are ignored.</summary>
    public void Unbind(params ReadOnlySpan<string> ids)
    {
        lock (_lock)
        {
            var list = new List<HookHandler<T>>(_handlers);
            foreach (var id in ids)
            {
                var i = list.FindLastIndex(h => h.Id == id);
                if (i >= 0) list.RemoveAt(i);
            }
            _handlers = [.. list];
        }
    }

    /// <summary>Removes every handler.</summary>
    public void UnbindAll()
    {
        lock (_lock) _handlers = [];
    }

    /// <summary>The number of bound handlers.</summary>
    public int Length => _handlers.Length;

    /// <summary>The handlers bound so far are the server's own.</summary>
    internal void MarkBuiltIn()
    {
        foreach (var h in _handlers) h.BuiltIn = true;
    }

    /// <summary>Whether the program or a hooks file bound a handler that runs for an event with these tags.</summary>
    internal bool HasOwnHandlers(IReadOnlyList<string> tags)
    {
        foreach (var h in _handlers)
            if (!h.BuiltIn && (h.Tags.Length == 0 || tags.Any(t => Array.IndexOf(h.Tags, t) >= 0))) return true;
        return false;
    }

    /// <summary>The bound handlers' functions in run order (the router builds each route's chain from them).</summary>
    internal Func<T, Task>[] Funcs => [.. _handlers.Select(h => h.Func)];

    /// <summary>
    /// Runs the bound handlers in order, then the <paramref name="finalizers"/> (one-off handlers for this event only,
    /// usually the default action). Each handler must call <c>e.Next()</c> for the chain to go on.
    /// </summary>
    public Task Trigger(T e, params ReadOnlySpan<Func<T, Task>> finalizers)
    {
        ArgumentNullException.ThrowIfNull(e);
        var handlers = _handlers;
        e.NextFunc = null; // the event may be reused
        if (handlers.Length == 0)
        {
            // The common case on a server without hooks: no chain to build.
            if (finalizers.Length == 0) return Task.CompletedTask;
            if (finalizers.Length == 1) return finalizers[0](e);
        }

        var funcs = new Func<T, Task>[handlers.Length + finalizers.Length];
        for (var i = 0; i < handlers.Length; i++) funcs[i] = handlers[i].Func;
        finalizers.CopyTo(funcs.AsSpan(handlers.Length));
        for (var i = funcs.Length - 1; i >= 0; i--)
        {
            var func = funcs[i];
            var old = e.NextFunc;
            e.NextFunc = () =>
            {
                e.NextFunc = old;
                return func(e);
            };
        }
        return e.Next();
    }

    // PocketBase: security.PseudorandomString(20).
    private static string NewHandlerId() => Ids.NewSecret(20);
}

/// <summary>
/// A view of a hook whose handlers run only for events with at least one of its tags, or for every event when it has
/// none (PocketBase's <c>hook.TaggedHook</c>). Unbinding, counting and triggering act on the whole underlying hook,
/// as in PocketBase.
/// </summary>
public sealed class TaggedHook<T> where T : HookEvent, IHookTagger
{
    private readonly Hook<T> _main;
    private readonly string[] _tags;

    public TaggedHook(Hook<T> main, params string[] tags)
    {
        _main = main;
        _tags = tags;
    }

    /// <summary>True when the hook has no tags or shares at least one tag with <paramref name="tags"/>.</summary>
    public bool CanTriggerOn(IReadOnlyList<string> tags)
    {
        if (_tags.Length == 0) return true;
        foreach (var t in tags)
            if (Array.IndexOf(_tags, t) >= 0) return true;
        return false;
    }

    /// <summary>Like <see cref="Hook{T}.Bind"/>, but the handler runs only when the event's tags match.</summary>
    public string Bind(HookHandler<T> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        var func = handler.Func;
        handler.Func = e => CanTriggerOn(e.Tags) ? func(e) : e.Next();
        handler.Tags = _tags;
        return _main.Bind(handler);
    }

    /// <summary>Like <see cref="Hook{T}.BindFunc"/>, but the handler runs only when the event's tags match.</summary>
    public string BindFunc(Func<T, Task> func) => Bind(new HookHandler<T> { Func = func });

    public void Unbind(params ReadOnlySpan<string> ids) => _main.Unbind(ids);

    public void UnbindAll() => _main.UnbindAll();

    public int Length => _main.Length;

    public Task Trigger(T e, params ReadOnlySpan<Func<T, Task>> finalizers) => _main.Trigger(e, finalizers);
}
