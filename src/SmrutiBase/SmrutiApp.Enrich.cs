namespace SmrutiBase;

/// <summary>
/// A record about to be written in an answer (PocketBase's <c>core.RecordEnrichEvent</c>): a record of a list, view,
/// create, update or sign-in answer, an expanded relation, or the record of a realtime message. A handler can change
/// what the answer shows with <see cref="Rec.Hide"/>, <see cref="Rec.Unhide"/>, <see cref="Rec.WithCustomData"/> and
/// <see cref="Rec.Set"/>; the default action (after <c>e.Next()</c>) applies the visibility rules and ?expand.
/// </summary>
public sealed class RecordEnrichEvent : HookEvent, IHookTagger
{
    public required SmrutiApp App { get; set; }

    public required Rec Record { get; set; }

    /// <summary>The request data the record is written for. Its Context is "default", "expand" (an expanded relation) or "realtime".</summary>
    public required RequestInfo RequestInfo { get; set; }

    public IReadOnlyList<string> Tags => Record.HookTags;
}

// OnRecordEnrich: fired for every record an answer writes. With no handler bound, the answers skip it entirely.
public sealed partial class SmrutiApp
{
    private readonly Hook<RecordEnrichEvent> _onRecordEnrich = new();

    internal Hook<RecordEnrichEvent> RecordEnrichHook => _onRecordEnrich;

    /// <summary>
    /// Runs for each record written in an answer, before it is written (list, view, create, update and sign-in answers,
    /// expanded relations, realtime messages). Tags: the record's collection id or name.
    /// </summary>
    public TaggedHook<RecordEnrichEvent> OnRecordEnrich(params string[] tags) => new(_onRecordEnrich, tags);

    /// <summary>
    /// PocketBase's triggerRecordEnrichHooks: the hook runs for the first record, its default action runs it for the
    /// next one, and so on; the last one's default action runs <paramref name="finalizer"/> (the visibility rules and
    /// ?expand of the whole list). No records: nothing runs.
    /// </summary>
    internal Task TriggerRecordEnrichAsync(RequestInfo info, IReadOnlyList<Rec> records, Func<Task>? finalizer)
    {
        if (records.Count == 0) return Task.CompletedTask;
        var index = 1;
        return Iterate(this, records[0]);

        Task Iterate(SmrutiApp app, Rec record) =>
            _onRecordEnrich.Trigger(new RecordEnrichEvent { App = app, Record = record, RequestInfo = info }, ee =>
            {
                if (index >= records.Count) return finalizer?.Invoke() ?? Task.CompletedTask;
                // the next record gets the App this one ended with (a handler may have replaced it)
                return Iterate(ee.App, records[index++]);
            });
    }

    /// <summary>
    /// PocketBase's autoResolveRecordsFlags as the enrich hooks' default action applies it: a superuser sees the hidden
    /// fields and every email; the signed-in record and the records its auth collection's manageRule allows show their
    /// email. Settings a handler made before <c>e.Next()</c> give way to these; settings made after it stay.
    /// </summary>
    internal void ResolveRecordFlags(RequestInfo info, IReadOnlyList<Rec> records)
    {
        if (records.Count == 0) return;
        if (info.Superuser)
            foreach (var r in records)
            {
                // Unhide(all fields): a superuser's default, so an explicit choice for a field is dropped
                if (r.Visibility is { } vis)
                    foreach (var f in r.Collection.Columns) vis.Remove(f.Name);
                if (r.EmailVisibilityOverride is not null) r.EmailVisibilityOverride = true;
            }
        if (!records[0].Collection.IsAuth) return;
        if (info.Auth is { } auth)
            foreach (var r in records)
                if (r.Id == auth.Id && r.EmailVisibilityOverride is not null) r.EmailVisibilityOverride = true;
        AuthAccess.ResolveEmailVisibility(State, info, records);
        foreach (var r in records)
            if (r.ShowEmail && r.EmailVisibilityOverride is not null) r.EmailVisibilityOverride = true;
    }
}
