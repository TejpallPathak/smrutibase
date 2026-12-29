using System.Text;
using Microsoft.AspNetCore.Routing.Patterns;

namespace SmrutiBase;

// A port of PocketBase's tools/router package (router.go, group.go, route.go). Routes use Go's ServeMux patterns
// ("GET /api/items/{id}", "{path...}" for the rest of the path, "{$}" for an exact trailing slash, a trailing "/" for
// a whole subtree). They are served through ASP.NET Core's endpoint routing, with Go's rules applied on top: literal
// segments match case-sensitively, a trailing slash must match, and a subtree root without its slash is redirected.

/// <summary>A group of routes with a shared path prefix and middlewares (PocketBase's <c>router.RouterGroup</c>).</summary>
public class RouterGroup
{
    private readonly List<object> _children = []; // RouterGroup or Route, in the order they were added
    internal HashSet<string>? Excluded;

    /// <summary>The path prefix every route in the group gets (for example "/api").</summary>
    public string Prefix { get; set; } = "";

    /// <summary>The group's middlewares, run for each of its routes (sorted by priority with the others).</summary>
    public List<HookHandler<RequestEvent>> Middlewares { get; } = [];

    internal IReadOnlyList<object> Children => _children;

    /// <summary>Adds a child group with its own prefix (appended to this group's).</summary>
    public RouterGroup Group(string prefix)
    {
        var group = new RouterGroup { Prefix = prefix };
        _children.Add(group);
        return group;
    }

    /// <summary>Adds middlewares with priority 0 and generated ids.</summary>
    public RouterGroup BindFunc(params Func<RequestEvent, Task>[] middlewares)
    {
        foreach (var m in middlewares) Middlewares.Add(new HookHandler<RequestEvent> { Func = m });
        return this;
    }

    /// <summary>Adds middlewares; one with an id that was unbound here before is allowed again.</summary>
    public RouterGroup Bind(params HookHandler<RequestEvent>[] middlewares)
    {
        Middlewares.AddRange(middlewares);
        if (Excluded is not null)
            foreach (var m in middlewares)
                if (!string.IsNullOrEmpty(m.Id)) Excluded.Remove(m.Id);
        return this;
    }

    /// <summary>
    /// Removes the middlewares with these ids from the group and everything in it, and keeps middlewares with these ids
    /// that parent groups bind from running for the group's routes.
    /// </summary>
    public RouterGroup Unbind(params string[] middlewareIds)
    {
        foreach (var id in middlewareIds)
        {
            if (string.IsNullOrEmpty(id)) continue;
            Middlewares.RemoveAll(m => m.Id == id);
            foreach (var child in _children)
            {
                if (child is RouterGroup g) g.Unbind(id);
                else ((Route)child).Unbind(id);
            }
            (Excluded ??= new HashSet<string>(StringComparer.Ordinal)).Add(id);
        }
        return this;
    }

    /// <summary>Adds a route; an empty <paramref name="method"/> matches every method.</summary>
    public Route Route(string method, string path, Func<RequestEvent, Task> action)
    {
        var route = new Route(method, path, action);
        _children.Add(route);
        return route;
    }

    /// <summary>A route for every method.</summary>
    public Route Any(string path, Func<RequestEvent, Task> action) => Route("", path, action);

    /// <summary>A GET route (it answers HEAD too).</summary>
    public Route Get(string path, Func<RequestEvent, Task> action) => Route("GET", path, action);
    public Route Post(string path, Func<RequestEvent, Task> action) => Route("POST", path, action);
    public Route Patch(string path, Func<RequestEvent, Task> action) => Route("PATCH", path, action);
    public Route Put(string path, Func<RequestEvent, Task> action) => Route("PUT", path, action);
    public Route Delete(string path, Func<RequestEvent, Task> action) => Route("DELETE", path, action);
    public Route Head(string path, Func<RequestEvent, Task> action) => Route("HEAD", path, action);
    public Route Options(string path, Func<RequestEvent, Task> action) => Route("OPTIONS", path, action);
    public Route Search(string path, Func<RequestEvent, Task> action) => Route("SEARCH", path, action);

    /// <summary>
    /// True when the group (or a group inside it) has a route for this method and path. A trailing "{name...}" wildcard
    /// matches any other trailing wildcard, as in PocketBase.
    /// </summary>
    public bool HasRoute(string method, string path)
    {
        var pattern = string.IsNullOrEmpty(method) ? path : method.ToUpperInvariant() + " " + path;
        return HasRoute(pattern, []);
    }

    private bool HasRoute(string pattern, List<RouterGroup> parents)
    {
        foreach (var child in _children)
        {
            if (child is RouterGroup g)
            {
                if (g.HasRoute(pattern, [.. parents, this])) return true;
                continue;
            }
            var r = (Route)child;
            var sb = new StringBuilder();
            if (r.Method.Length > 0) sb.Append(r.Method).Append(' ');
            foreach (var p in parents) sb.Append(p.Prefix);
            sb.Append(Prefix).Append(r.Path);
            var result = sb.ToString();
            if (result == pattern || StripWildcard(result) == StripWildcard(pattern)) return true;
        }
        return false;
    }

    // PocketBase's stripWildcard: `/{.+\.\.\.}$` becomes "/".
    private static string StripWildcard(string pattern)
    {
        if (!pattern.EndsWith("...}", StringComparison.Ordinal)) return pattern;
        var open = pattern.LastIndexOf("/{", StringComparison.Ordinal);
        return open >= 0 && pattern.Length - open > "/{...}".Length ? pattern[..open] + "/" : pattern;
    }
}

/// <summary>One route: a method, a path pattern, an action and its own middlewares (PocketBase's <c>router.Route</c>).</summary>
public sealed class Route
{
    internal HashSet<string>? Excluded;

    internal Route(string method, string path, Func<RequestEvent, Task> action)
    {
        Method = method;
        Path = path;
        Action = action;
    }

    public string Method { get; set; }

    public string Path { get; set; }

    public Func<RequestEvent, Task> Action { get; set; }

    public List<HookHandler<RequestEvent>> Middlewares { get; } = [];

    /// <summary>Adds middlewares with priority 0 and generated ids.</summary>
    public Route BindFunc(params Func<RequestEvent, Task>[] middlewares)
    {
        foreach (var m in middlewares) Middlewares.Add(new HookHandler<RequestEvent> { Func = m });
        return this;
    }

    /// <summary>Adds middlewares; one with an id that was unbound here before is allowed again.</summary>
    public Route Bind(params HookHandler<RequestEvent>[] middlewares)
    {
        Middlewares.AddRange(middlewares);
        if (Excluded is not null)
            foreach (var m in middlewares)
                if (!string.IsNullOrEmpty(m.Id)) Excluded.Remove(m.Id);
        return this;
    }

    /// <summary>Removes the route's middlewares with these ids, and keeps the groups' middlewares with these ids from running for it.</summary>
    public Route Unbind(params string[] middlewareIds)
    {
        foreach (var id in middlewareIds)
        {
            if (string.IsNullOrEmpty(id)) continue;
            Middlewares.RemoveAll(m => m.Id == id);
            (Excluded ??= new HashSet<string>(StringComparer.Ordinal)).Add(id);
        }
        return this;
    }
}

/// <summary>The app's router (PocketBase's <c>router.Router</c>): the root group. <c>Bind</c> on it adds global middlewares.</summary>
public sealed class Router : RouterGroup
{
    /// <summary>
    /// Maps every route onto <paramref name="endpoints"/> (PocketBase's BuildMux): each route runs its parent groups'
    /// middlewares, the group's and its own, sorted by priority, then its action. A catch-all "/" route answering 404
    /// is added when there is none.
    /// </summary>
    internal void Build(IEndpointRouteBuilder endpoints, SmrutiApp app)
    {
        if (!HasRoute("", "/")) Route("", "/", _ => throw ApiException.Create(404, ""));

        var entries = new List<RouteEntry>();
        Load(this, [], entries);

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var e in entries)
            if (!seen.Add(e.Pattern)) throw new InvalidOperationException($"pattern \"{e.Pattern}\" conflicts with pattern \"{e.Pattern}\"");

        var table = new RouteTable(app,
            entries.FirstOrDefault(e => e.IsRootMulti && e.Method == "GET"),
            entries.First(e => e.IsRootMulti && e.Method.Length == 0));
        foreach (var group in entries.GroupBy(e => (e.Template, e.Order)))
        {
            var routes = group.ToArray();
            var builder = endpoints.Map(RoutePatternFactory.Parse(group.Key.Template), ctx => table.Dispatch(ctx, routes));
            builder.Add(b => ((RouteEndpointBuilder)b).Order = group.Key.Order);
            var methods = routes.Select(r => r.Method).Where(m => m.Length > 0).Distinct().ToList();
            if (methods.Count > 0)
            {
                if (methods.Contains("GET") && !methods.Contains("HEAD")) methods.Add("HEAD");
                builder.WithMetadata(new HttpMethodMetadata(methods));
            }
        }
    }

    private void Load(RouterGroup group, List<RouterGroup> parents, List<RouteEntry> entries)
    {
        foreach (var child in group.Children)
        {
            if (child is RouterGroup g)
            {
                Load(g, [.. parents, group], entries);
                continue;
            }
            var route = (Route)child;
            var hook = new Hook<RequestEvent>();
            var path = new StringBuilder();
            // As in PocketBase: a parent's middleware is skipped when that parent, the route's own group or the route
            // unbinds its id (groups in between are not consulted).
            foreach (var p in parents)
            {
                path.Append(p.Prefix);
                foreach (var h in p.Middlewares)
                    if (!Has(p.Excluded, h.Id) && !Has(group.Excluded, h.Id) && !Has(route.Excluded, h.Id)) hook.Bind(h);
            }
            path.Append(group.Prefix);
            foreach (var h in group.Middlewares)
                if (!Has(group.Excluded, h.Id) && !Has(route.Excluded, h.Id)) hook.Bind(h);
            path.Append(route.Path);
            foreach (var h in route.Middlewares)
                if (!Has(route.Excluded, h.Id)) hook.Bind(h);

            entries.Add(new RouteEntry(route.Method, path.ToString(), [.. hook.Funcs, route.Action]));
        }

        static bool Has(HashSet<string>? set, string id) => set is not null && set.Contains(id);
    }
}

/// <summary>A route ready to serve: its pattern, the ASP.NET Core template it is served under and its handler chain.</summary>
internal sealed class RouteEntry
{
    private enum Kind { Literal, Param, Multi, Dollar }

    private readonly (Kind Kind, string Text)[] _segments;

    public RouteEntry(string method, string path, Func<RequestEvent, Task>[] chain)
    {
        if (path.Length == 0 || path[0] != '/') throw new InvalidOperationException($"invalid route pattern \"{path}\": it must start with \"/\"");
        Method = method;
        Pattern = method.Length > 0 ? method + " " + path : path;
        Chain = chain;

        // "/" and any path ending in "/" match the whole subtree, like "/{...}".
        var parts = path[1..].Split('/');
        var segments = new List<(Kind, string)>();
        for (var i = 0; i < parts.Length; i++)
        {
            var part = parts[i];
            var last = i == parts.Length - 1;
            if (last && part.Length == 0) segments.Add((Kind.Multi, ""));
            else if (last && part == "{$}") segments.Add((Kind.Dollar, ""));
            else if (part.StartsWith('{') && part.EndsWith('}'))
            {
                var name = part[1..^1];
                if (name.EndsWith("...", StringComparison.Ordinal))
                {
                    if (!last) throw new InvalidOperationException($"invalid route pattern \"{path}\": a \"...\" wildcard must be the last segment");
                    segments.Add((Kind.Multi, name[..^3]));
                }
                else segments.Add((Kind.Param, name));
            }
            // "/a%20b" is the path "/a b", as Go reads a pattern; the path of a request keeps an escaped slash
            else segments.Add((Kind.Literal, GoRequestPath.TryUnescape(part).Replace("/", "%2F")));
        }
        _segments = [.. segments];

        var template = new StringBuilder();
        foreach (var (kind, text) in _segments)
        {
            switch (kind)
            {
                case Kind.Literal: template.Append('/').Append(text.Replace("{", "{{").Replace("}", "}}")); break;
                case Kind.Param: template.Append("/{").Append(text).Append('}'); break;
                case Kind.Multi: template.Append("/{**").Append(text.Length > 0 ? text : "__sbrest").Append('}'); break;
                case Kind.Dollar: template.Append('/'); break;
            }
        }
        Template = template.Length == 0 ? "/" : template.ToString();
        IsRootMulti = _segments.Length == 1 && _segments[0].Kind == Kind.Multi;
        // Lower orders win in ASP.NET Core: the catch-alls at the root come last, and a route for one method comes
        // before a route for every method with the same path (Go's "more specific" rule).
        Order = (IsRootMulti ? 10 : 0) + (method.Length == 0 ? 1 : 0);
    }

    public string Method { get; }
    public string Pattern { get; }
    public string Template { get; }
    public int Order { get; }
    public bool IsRootMulti { get; }
    public Func<RequestEvent, Task>[] Chain { get; }

    /// <summary>
    /// The path values of a path with escapes, each decoded by itself as Go does: "x%2Fy" is the value "x/y" of one segment.
    /// </summary>
    public void SetPathValues(HttpContext ctx, string rawPath)
    {
        var pos = 1;
        foreach (var (kind, text) in _segments)
        {
            if (pos > rawPath.Length) return;
            var end = kind == Kind.Multi ? -1 : rawPath.IndexOf('/', pos);
            if (end < 0) end = rawPath.Length;
            if (kind is Kind.Param or Kind.Multi && text.Length > 0) ctx.Request.RouteValues[text] = GoRequestPath.Unescape(rawPath[pos..end]);
            pos = end + 1;
        }
    }

    /// <summary>
    /// Go's ServeMux matching for this pattern: literal segments compared exactly, trailing slashes significant. In
    /// <paramref name="emptyAt"/> are the segments that are only an escaped slash: Go takes one for a trailing slash, so it is no value.
    /// </summary>
    public bool Matches(string path, List<int>? emptyAt = null)
    {
        var pos = 1;
        for (var i = 0; i < _segments.Length; i++)
        {
            var (kind, text) = _segments[i];
            if (kind == Kind.Multi) return true;
            if (kind == Kind.Dollar) return pos == path.Length;
            if (pos > path.Length) return false;
            var end = path.IndexOf('/', pos);
            if (end < 0) end = path.Length;
            var segment = path.AsSpan(pos, end - pos);
            if (kind == Kind.Literal ? !segment.SequenceEqual(text) : segment.Length == 0 || emptyAt?.Contains(i) == true) return false;
            if (i == _segments.Length - 1) return end == path.Length;
            if (end == path.Length) return false;
            pos = end + 1;
        }
        return path.Length <= 1;
    }
}

/// <summary>Picks the route for a request among those ASP.NET Core matched, and runs it.</summary>
internal sealed class RouteTable(SmrutiApp app, RouteEntry? rootGet, RouteEntry rootAny)
{
    public Task Dispatch(HttpContext ctx, RouteEntry[] routes)
    {
        var path = ctx.Request.Path.Value is { Length: > 0 } p ? p : "/";
        var method = ctx.Request.Method;
        List<int>? emptyAt = null;
        if (GoRequestPath.Raw(ctx) is var raw && raw.Contains("/%2F", StringComparison.OrdinalIgnoreCase))
            emptyAt = [.. raw.Split('/').Skip(1).Index().Where(s => s.Item.Equals("%2F", StringComparison.OrdinalIgnoreCase)).Select(s => s.Index)];
        if (Select(routes, method, path, emptyAt) is { } hit) return Run(hit, ctx);
        // Go's ServeMux: a path that only matches with a trailing slash added is redirected there.
        if (!path.EndsWith('/') && Select(routes, method, path + "/", emptyAt) is not null) return GoRequestPath.Redirect(ctx, raw + "/" + (ctx.Request.QueryString.Value is "?" ? "" : ctx.Request.QueryString.Value));
        if (rootGet is not null && (method == "GET" || method == "HEAD")) return Run(rootGet, ctx);
        return Run(rootAny, ctx);
    }

    private static RouteEntry? Select(RouteEntry[] routes, string method, string path, List<int>? emptyAt)
    {
        RouteEntry? viaGet = null;
        foreach (var r in routes)
        {
            if (!r.Matches(path, emptyAt)) continue;
            if (r.Method.Length == 0 || r.Method == method) return r;
            if (viaGet is null && r.Method == "GET" && method == "HEAD") viaGet = r;
        }
        return viaGet;
    }

    private async Task Run(RouteEntry route, HttpContext ctx)
    {
        var e = new RequestEvent(app, ctx);
        e.State.Pattern = route.Pattern;
        if (GoRequestPath.Raw(ctx) is var raw && raw.Contains('%')) route.SetPathValues(ctx, raw);
        try
        {
            await e.RunChain(route.Chain);
        }
        catch (Exception ex)
        {
            await WriteErrorAsync(e, ex);
        }
        await e.CompleteAsync();
    }

    /// <summary>PocketBase's router.ErrorHandler: writes the error as JSON unless a response was already written.</summary>
    private static Task WriteErrorAsync(RequestEvent e, Exception ex)
    {
        var ctx = e.HttpContext;
        if (ctx.RequestAborted.IsCancellationRequested) return Task.CompletedTask; // the client is gone
        // An error after the answer (PocketBase's handlers that eagerly write 204 and then return an error) only goes
        // to the request log.
        if (e.Written) return Task.CompletedTask;
        return ErrorWriter.WriteAsync(ctx, Apis.ToApiError(ex, logUnexpected: true));
    }
}
