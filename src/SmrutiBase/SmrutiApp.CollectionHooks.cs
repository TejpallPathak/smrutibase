namespace SmrutiBase;

// The system handlers behind every collection save and delete, ported from PocketBase's core/collection_model.go
// (registerCollectionHooks) with its ids and priorities: each model hook triggers the matching collection hook for
// collections, the defaults are filled in before the checks (OnCollectionCreate/Update, -99), the validator runs last
// in OnCollectionValidate (99), and the table work happens around the row write in the execute hooks (99), so a
// developer's handlers (priority 0) see the checked collection before anything is written.
public sealed partial class SmrutiApp
{
    /// <summary>The id of the handlers that connect the model hooks to the collection hooks (PocketBase's systemHookIdCollection).</summary>
    internal const string SystemHookIdCollection = "__pbCollectionSystemHook__";

    private void RegisterCollectionHooks()
    {
        CollectionProxy(_onModelValidate, _onCollectionValidate);
        CollectionProxy(_onModelCreate, _onCollectionCreate);
        CollectionProxy(_onModelCreateExecute, _onCollectionCreateExecute);
        CollectionProxy(_onModelAfterCreateSuccess, _onCollectionAfterCreateSuccess);
        CollectionProxyError(_onModelAfterCreateError, _onCollectionAfterCreateError);
        CollectionProxy(_onModelUpdate, _onCollectionUpdate);
        CollectionProxy(_onModelUpdateExecute, _onCollectionUpdateExecute);
        CollectionProxy(_onModelAfterUpdateSuccess, _onCollectionAfterUpdateSuccess);
        CollectionProxyError(_onModelAfterUpdateError, _onCollectionAfterUpdateError);
        CollectionProxy(_onModelDelete, _onCollectionDelete);
        CollectionProxy(_onModelDeleteExecute, _onCollectionDeleteExecute);
        CollectionProxy(_onModelAfterDeleteSuccess, _onCollectionAfterDeleteSuccess);
        CollectionProxyError(_onModelAfterDeleteError, _onCollectionAfterDeleteError);

        _onCollectionValidate.Bind(new() { Id = SystemHookIdCollection, Priority = 99, Func = CollectionValidate });
        _onCollectionCreate.Bind(new() { Id = SystemHookIdCollection, Priority = -99, Func = CollectionSave });
        _onCollectionUpdate.Bind(new() { Id = SystemHookIdCollection, Priority = -99, Func = CollectionSave });
        // As late as possible, next to the database work, to keep the transaction short.
        _onCollectionCreateExecute.Bind(new() { Id = SystemHookIdCollection, Priority = 99, Func = CollectionSaveExecute });
        _onCollectionUpdateExecute.Bind(new() { Id = SystemHookIdCollection, Priority = 99, Func = CollectionSaveExecute });
        _onCollectionDeleteExecute.Bind(new() { Id = SystemHookIdCollection, Priority = 99, Func = CollectionDeleteExecute });

        // A failed change (or a rolled-back transaction) may have left the cache ahead of the database.
        Task OnError(CollectionErrorEvent e)
        {
            ReloadCollections("Failed to reload collections cache after collection change error");
            return e.Next();
        }
        _onCollectionAfterCreateError.Bind(new() { Id = SystemHookIdCollection, Priority = -99, Func = OnError });
        _onCollectionAfterUpdateError.Bind(new() { Id = SystemHookIdCollection, Priority = -99, Func = OnError });
        _onCollectionAfterDeleteError.Bind(new() { Id = SystemHookIdCollection, Priority = -99, Func = OnError });
    }

    // A model hook's handler that runs the matching collection hook for collections, then the rest of the model hook's chain.
    private static void CollectionProxy(Hook<ModelEvent> modelHook, Hook<CollectionEvent> collectionHook) => modelHook.Bind(new()
    {
        Id = SystemHookIdCollection,
        Priority = -99,
        Func = me => me.Model is Collection c ? CollectionProxyAsync(me, c, collectionHook) : me.Next(),
    });

    private static async Task CollectionProxyAsync(ModelEvent me, Collection c, Hook<CollectionEvent> collectionHook)
    {
        var ce = new CollectionEvent { App = me.App, Collection = c, Type = me.Type };
        try
        {
            await collectionHook.Trigger(ce, async x =>
            {
                (me.App, me.Type, me.Model) = (x.App, x.Type, x.Collection);
                try { await me.Next(); }
                finally
                {
                    (x.App, x.Type) = (me.App, me.Type);
                    if (me.Model is Collection changed) x.Collection = changed;
                }
            });
        }
        finally { (me.App, me.Type, me.Model) = (ce.App, ce.Type, ce.Collection); }
    }

    private static void CollectionProxyError(Hook<ModelErrorEvent> modelHook, Hook<CollectionErrorEvent> collectionHook) => modelHook.Bind(new()
    {
        Id = SystemHookIdCollection,
        Priority = -99,
        Func = me => me.Model is Collection c ? CollectionProxyErrorAsync(me, c, collectionHook) : me.Next(),
    });

    private static async Task CollectionProxyErrorAsync(ModelErrorEvent me, Collection c, Hook<CollectionErrorEvent> collectionHook)
    {
        var ce = new CollectionErrorEvent { App = me.App, Collection = c, Type = me.Type, Error = me.Error };
        try
        {
            await collectionHook.Trigger(ce, async x =>
            {
                (me.App, me.Type, me.Model, me.Error) = (x.App, x.Type, x.Collection, x.Error);
                try { await me.Next(); }
                finally
                {
                    (x.App, x.Type, x.Error) = (me.App, me.Type, me.Error);
                    if (me.Model is Collection changed) x.Collection = changed;
                }
            });
        }
        finally { (me.App, me.Type, me.Model, me.Error) = (ce.App, ce.Type, ce.Collection, ce.Error); }
    }

    // onCollectionValidate: the validator, against the stored state of the collection.
    private async Task CollectionValidate(CollectionEvent e)
    {
        Collection? original = null;
        e.Collection.UpdateGeneratedIdIfExists(State.Collections); // as PocketBase's validator does first
        if (!e.Collection.IsNew)
            original = State.Collections.Find(e.Collection.Id)
                ?? throw new InvalidOperationException("failed to fetch old collection state: sql: no rows in result set");
        var errors = await CollectionValidation.ValidateAsync(State, e.Collection, original);
        if (!errors.IsEmpty) throw new ValidationException(errors);
        await e.Next();
    }

    // onCollectionSave: the defaults, before the checks. The id comes from the type and name; the system fields and
    // the auth indexes are added, index table names follow the collection's name, and OAuth2 mappings to fields that
    // no longer exist are dropped. A creation time set beforehand is kept (the system collections are created one
    // millisecond apart, so the list keeps PocketBase's order).
    private Task CollectionSave(CollectionEvent e)
    {
        var c = e.Collection;
        if (c.Type.Length == 0) c.Type = "base";
        if (c.IsNew)
        {
            if (c.Id.Length == 0) c.Id = State.Collections.NewId(c.Type, c.Name);
            else c.UpdateGeneratedIdIfExists(State.Collections);
            if (c.Created.Length == 0) c.Created = Ids.Now();
            c.Updated = c.Created;
        }
        else c.Updated = Ids.Now();
        if (!c.IsView)
        {
            // PocketBase's FieldsList.add gives a field without an id its type plus the CRC32 of its name (fields
            // built in code, as a migration does; fields read from JSON already have one).
            foreach (var f in c.Fields)
                if (f.Id.Length == 0) f.Id = f.Name.Length > 0 ? f.Type + Field.Crc32(f.Name) : f.Type + Ids.NewSecret(5);
            c.EnsureSystemFields();
            c.EnsureAuthIndexes();
            c.NormalizeIndexTables();
            if (c.IsAuth) c.Auth.UnsetMissingMappedFields(c);
        }
        return e.Next();
    }

    // onCollectionSaveExecute: a changed auth rule gets a new token secret (tokens issued under the old rule stop
    // working; null and "" count as equal), then in one transaction the view and its fields (for a view collection),
    // the row and the records table (Core/Collections.cs, SyncRecordTableAsync). Afterwards the cache is reloaded and
    // the views whose fields changed are saved again; their errors are only logged, so a broken view can still be
    // fixed from the UI.
    private async Task CollectionSaveExecute(CollectionEvent e)
    {
        var c = e.Collection;
        Collection? old = null;
        if (!c.IsNew)
        {
            old = State.Collections.Find(c.Id) ?? throw new InvalidOperationException("sql: no rows in result set");
            if ((old.Auth.AuthRule ?? "") != (c.Auth.AuthRule ?? "")) c.Auth.AuthToken.Secret = Ids.NewSecret();
        }
        try
        {
            await RunInTransactionAsync(async () =>
            {
                c.Prepare();
                if (c.IsView)
                {
                    // a view's fields come from its query here too, so a save without the checks (an import) gets them
                    var (viewFields, viewError) = await State.Collections.CreateViewFieldsAsync(c.ViewQuery);
                    if (viewError is not null) throw new InvalidOperationException(viewError);
                    await State.Collections.SaveViewAsync(c, old);
                    c.Fields = viewFields;
                    c.Prepare();
                }
                await e.Next(); // the row
                c.Prepare();
                if (!c.IsView)
                {
                    await State.Collections.SyncRecordTableAsync(c, old);
                    // as SQLite recommends after a schema change
                    try { await State.Data.WriteAsync((conn, tx) => { using var cmd = Db.Command(conn, tx, "PRAGMA optimize"); return cmd.ExecuteNonQuery(); }); }
                    catch (Microsoft.Data.Sqlite.SqliteException ex) { State.Logs.AddApp(4, "Failed to run PRAGMA optimize after record table sync", ("error", Views.SqliteMessage(ex))); }
                }
            });
        }
        finally
        {
            // The view inference reads the cache, so it must hold this change before the dependent views are checked.
            ReloadCollections("Failed to reload collections cache");
        }
        try { await ResaveViewsAsync(c.Id); }
        catch (Exception ex)
        {
            State.Logs.AddApp(4, "Dependent view collection(s) may need to be updated after " + c.Name + " collection change", ("error", ex.Message));
        }
    }

    // onCollectionDeleteExecute: system collections and collections other collections reference can't be deleted;
    // the table (or view) is dropped, every other view is checked again, then the row is deleted, all in one
    // transaction, so a view that depends on the collection stops the delete.
    private async Task CollectionDeleteExecute(CollectionEvent e)
    {
        var c = e.Collection;
        if (c.System) throw new InvalidOperationException($"[{c.Name}] system collections cannot be deleted");
        try
        {
            if (!c.IntegrityChecksDisabled && State.Collections.References(c) is { Count: > 0 } refs)
                throw new InvalidOperationException($"[{c.Name}] failed to delete due to existing relation references: {string.Join(", ", refs.Select(r => r.Name))}");
            await RunInTransactionAsync(async () =>
            {
                await State.Collections.DropAsync(c);
                if (!c.IntegrityChecksDisabled)
                {
                    try { await ResaveViewsAsync(c.Id); }
                    catch (Exception ex) { throw new InvalidOperationException($"[{c.Name}] failed to delete due to existing view dependency: {GoErrorText.Of(ex)}", ex); }
                }
                await e.Next(); // the row
            });
        }
        finally { ReloadCollections("Failed to reload collections cache"); }
    }

    /// <summary>
    /// PocketBase's resaveViewsWithChangedFields: every other view whose inferred fields changed is saved again, with
    /// its hooks, in one transaction. A view that can't be rebuilt fails the whole transaction.
    /// </summary>
    private async Task ResaveViewsAsync(string excludeId)
    {
        var views = State.Collections.All.Where(v => v.IsView && v.Id != excludeId).ToList();
        if (views.Count == 0) return;
        await RunInTransactionAsync(async () =>
        {
            var errors = new List<Exception>();
            foreach (var view in views)
            {
                try
                {
                    var (fields, error) = await State.Collections.CreateViewFieldsAsync(view.ViewQuery);
                    if (error is not null) throw new InvalidOperationException(error);
                    if (string.Equals(CollectionStore.FieldsJsonWithoutIds(fields), CollectionStore.FieldsJsonWithoutIds(view.Fields), StringComparison.OrdinalIgnoreCase))
                        continue;
                    await SaveAsync(view.CopyWithFields([.. view.Fields]));
                }
                catch (Exception ex)
                {
                    errors.Add(new InvalidOperationException($"[{view.Name}] {ex.Message}", ex));
                }
            }
            if (errors.Count > 0) throw new JoinedException([.. errors]);
        });
    }

    // In a transaction that goes on (an import, a script's runInTransaction) the cache holds what isn't committed yet. A
    // request that has nothing to do with it may read the old state again meanwhile, so it is read once more after the commit.
    private void ReloadCollections(string warning)
    {
        State.Data.AfterCommitOnce(nameof(ReloadCollections), () => ReloadCollections(warning));
        try { State.Collections.Reload(); }
        catch (Exception ex) { State.Logs.AddApp(4, warning, ("error", ex.Message)); }
    }
}
