
namespace SmrutiBase.Tests;

/// <summary>
/// PocketBase's own tests of its tools/hook package (hook_test.go, tagged_test.go, event_test.go; MIT License, Copyright
/// (c) 2022 - present, Gani Georgiev) on the port in Core/Hooks. Go handlers return an error; here they throw.
/// </summary>
public class HookTests
{
    [Fact]
    public async Task AddHandlerAndAdd()
    {
        var calls = "";
        var h = new Hook<HookEvent>();
        h.BindFunc(e => { calls += "1"; return e.Next(); });
        h.BindFunc(e => { calls += "2"; return e.Next(); });
        var h3Id = h.BindFunc(e => { calls += "3"; return e.Next(); });
        h.Bind(new HookHandler<HookEvent> { Id = h3Id, Func = e => { calls += "3'"; return e.Next(); } }); // replaces 3
        h.Bind(new HookHandler<HookEvent> { Func = e => { calls += "4"; return e.Next(); }, Priority = -2 });
        h.Bind(new HookHandler<HookEvent> { Func = e => { calls += "5"; return e.Next(); }, Priority = -1 });
        h.Bind(new HookHandler<HookEvent> { Func = e => { calls += "6"; return e.Next(); } });
        // An error after Next() doesn't stop the chain that already ran.
        h.Bind(new HookHandler<HookEvent> { Func = async e => { calls += "7"; await e.Next(); throw new InvalidOperationException("test"); } });
        try
        {
            await h.Trigger(new HookEvent(),
                e => { calls += "8"; return e.Next(); },
                e => { calls += "9"; return Task.CompletedTask; }, // skips next
                e => { calls += "10"; return e.Next(); });
        }
        catch (InvalidOperationException) { }
        Assert.True(h.Length == 7, $"AddHandlerAndAdd: expected 7 handlers, found {h.Length}");
        Assert.True(calls == "45123'6789", $"AddHandlerAndAdd: expected calls \"45123'6789\", got \"{calls}\"");
    }

    [Fact]
    public void Length()
    {
        var h = new Hook<HookEvent>();
        Assert.True(h.Length == 0, "Length: expected 0");
        h.BindFunc(e => e.Next());
        h.BindFunc(e => e.Next());
        Assert.True(h.Length == 2, $"Length: expected 2, got {h.Length}");
    }

    [Fact]
    public async Task Unbind()
    {
        var calls = "";
        var h = new Hook<HookEvent>();
        var id0 = h.BindFunc(e => { calls += "0"; return e.Next(); });
        var id1 = h.BindFunc(e => { calls += "1"; return e.Next(); });
        h.BindFunc(e => { calls += "2"; return e.Next(); });
        h.Bind(new HookHandler<HookEvent> { Func = e => { calls += "3"; return e.Next(); } });
        h.Unbind("missing"); // does nothing, doesn't throw
        Assert.True(h.Length == 4, $"Unbind: expected 4 handlers, got {h.Length}");
        h.Unbind(id1, id0);
        Assert.True(h.Length == 2, $"Unbind: expected 2 handlers, got {h.Length}");
        await h.Trigger(new HookEvent(), e => { calls += "4"; return e.Next(); });
        Assert.True(calls == "234", $"Unbind: expected calls \"234\", got \"{calls}\"");
    }

    [Fact]
    public void UnbindAll()
    {
        var h = new Hook<HookEvent>();
        h.UnbindAll(); // does nothing, doesn't throw
        h.BindFunc(_ => Task.CompletedTask);
        h.BindFunc(_ => Task.CompletedTask);
        Assert.True(h.Length == 2, $"UnbindAll: expected 2 handlers before, found {h.Length}");
        h.UnbindAll();
        Assert.True(h.Length == 0, $"UnbindAll: expected none after, found {h.Length}");
    }

    [Fact]
    public async Task TriggerErrorPropagation()
    {
        var err = new InvalidOperationException("test");
        var scenarios = new (string Name, Func<HookEvent, Task>[] Handlers, Exception? Expected)[]
        {
            ("without error", [e => e.Next(), e => e.Next()], null),
            ("with error", [e => e.Next(), async e => { await e.Next(); throw err; }, e => e.Next()], err),
        };
        foreach (var (name, handlers, expected) in scenarios)
        {
            var h = new Hook<HookEvent>();
            foreach (var handler in handlers) h.BindFunc(handler);
            Exception? result = null;
            try { await h.Trigger(new HookEvent()); }
            catch (Exception ex) { result = ex; }
            Assert.True(ReferenceEquals(result, expected), $"ErrorPropagation {name}: expected {expected?.Message ?? "none"}, got {result?.Message ?? "none"}");
        }
    }

    [Fact]
    public async Task TaggedHook()
    {
        var calls = "";
        var b = new Hook<TagsEvent>();
        b.BindFunc(e => { calls += "f0"; return e.Next(); });

        var hA = new TaggedHook<TagsEvent>(b);
        hA.BindFunc(e => { calls += "a1"; return e.Next(); });
        hA.Bind(new HookHandler<TagsEvent> { Func = e => { calls += "a2"; return e.Next(); }, Priority = -1 });

        var hB = new TaggedHook<TagsEvent>(b, "b1", "b2");
        hB.BindFunc(e => { calls += "b1"; return e.Next(); });
        hB.Bind(new HookHandler<TagsEvent> { Func = e => { calls += "b2"; return e.Next(); }, Priority = -2 });

        var hC = new TaggedHook<TagsEvent>(b, "c1", "c2");
        hC.BindFunc(e => { calls += "c1"; return e.Next(); });
        hC.Bind(new HookHandler<TagsEvent> { Func = e => { calls += "c2"; return e.Next(); }, Priority = -3 });

        var scenarios = new (string[] Tags, string Expected)[]
        {
            ([], "a2f0a1"),
            (["missing"], "a2f0a1"),
            (["b2"], "b2a2f0a1b1"),
            (["c1"], "c2a2f0a1c1"),
            (["b1", "c2"], "c2b2a2f0a1b1c1"),
        };
        foreach (var (tags, expected) in scenarios)
        {
            calls = "";
            await b.Trigger(new TagsEvent(tags));
            Assert.True(calls == expected, $"TaggedHook [{string.Join(",", tags)}]: expected \"{expected}\", got \"{calls}\"");
        }
    }

    [Fact]
    public async Task EventNext()
    {
        var calls = 0;
        var e = new HookEvent();
        Assert.True(e.NextFunc is null, "EventNext: expected no next function");
        e.NextFunc = () => { calls++; return Task.CompletedTask; };
        Assert.True(e.NextFunc is not null, "EventNext: expected a next function");
        await e.Next();
        await e.Next();
        Assert.True(calls == 2, $"EventNext: expected 2 calls, got {calls}");
    }

    [Fact]
    public async Task A_reused_event_starts_a_new_chain_and_ids_are_unique()
    {
        var calls = "";
        var h = new Hook<HookEvent>();
        h.BindFunc(e => { calls += "a"; return e.Next(); });
        var ev = new HookEvent();
        await h.Trigger(ev, e => { calls += "z"; return e.Next(); });
        await h.Trigger(ev, e => { calls += "y"; return e.Next(); });
        Assert.True(calls == "azay", $"reused event: expected \"azay\", got \"{calls}\"");
        var ids = Enumerable.Range(0, 200).Select(_ => h.BindFunc(e => e.Next())).ToList();
        Assert.True(ids.All(id => id.Length == 20) && ids.Distinct().Count() == 200 && h.Length == 201, "generated ids");
    }

    private sealed class TagsEvent(string[] tags) : HookEvent, IHookTagger
    {
        public IReadOnlyList<string> Tags => tags;
    }
}
