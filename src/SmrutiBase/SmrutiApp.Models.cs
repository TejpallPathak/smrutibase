namespace SmrutiBase;

// The model layer, ported from PocketBase's core/db.go and core/db_tx.go: every save, delete and validation goes through
// the model hooks in PocketBase's order. A save that validates runs
//   OnModelCreate (or Update) -> OnModelValidate -> OnModelCreateExecute (the INSERT) -> OnModelAfterCreateSuccess
// and a failure fires OnModelAfterCreateError. Inside a transaction the after-success and after-error hooks wait for
// its end. Each model hook triggers the matching record hook first (SmrutiApp.RecordHooks.cs), and the record work
// itself (field checks, file uploads, auth clean-ups, realtime events, cascade deletes) is bound to those hooks as
// system handlers, exactly where PocketBase binds it. Collections work the same way (SmrutiApp.CollectionHooks.cs).
public sealed partial class SmrutiApp
{
    private AppState? _state;

    /// <summary>The open data folder; set once a command bootstraps the app.</summary>
    internal AppState State => _state ?? throw new InvalidOperationException("The app isn't bootstrapped yet: its data folder opens when a command runs.");

    internal void Attach(AppState state) => _state = state;

    /// <summary>The collection with this name or id, or null (PocketBase's <c>FindCachedCollectionByNameOrId</c>).</summary>
    public Collection? FindCollectionByNameOrId(string nameOrId) => State.Collections.Find(nameOrId);

    /// <summary>The record with this id in the collection with this name or id, or null (PocketBase's <c>FindRecordById</c>).</summary>
    public Rec? FindRecordById(string collectionNameOrId, string id) =>
        State.Collections.Find(collectionNameOrId) is { } c ? State.Records.FindById(c, id) : null;

    /// <summary>
    /// The record of an auth collection with this email, or null (PocketBase's <c>FindAuthRecordByEmail</c>). The match
    /// ignores case when the email field's UNIQUE index is COLLATE NOCASE, as it is by default.
    /// </summary>
    public Rec? FindAuthRecordByEmail(string collectionNameOrId, string email) =>
        State.Collections.Find(collectionNameOrId) is { IsAuth: true } c ? RecordsApi.FindByEmail(State, c, email) : null;

    /// <summary>Validates and saves a record: creates a new one, updates an existing one (PocketBase's <c>app.Save</c>).
    /// A failed check throws <see cref="ValidationException"/>.</summary>
    public Task SaveAsync(Rec record) => SaveModelAsync(record, withValidations: true);

    /// <summary>
    /// Runs <paramref name="work"/> in one transaction on the auxiliary database (PocketBase's <c>app.AuxRunInTransaction</c>),
    /// as <see cref="RunInTransactionAsync"/> does on the data database.
    /// </summary>
    internal Task AuxRunInTransactionAsync(Func<Task> work) => State.Aux.TransactionAsync(async () =>
    {
        await work();
        return true;
    });

    /// <summary>Saves a record without the validation step (PocketBase's <c>app.SaveNoValidate</c>).</summary>
    public Task SaveNoValidateAsync(Rec record) => SaveModelAsync(record, withValidations: false);

    /// <summary>Deletes a stored record, its files and the records that cascade from it (PocketBase's <c>app.Delete</c>).</summary>
    public Task DeleteAsync(Rec record) => DeleteModelAsync(record);

    /// <summary>Runs the record's checks (PocketBase's <c>app.Validate</c>); throws <see cref="ValidationException"/>.</summary>
    public Task ValidateAsync(Rec record) => ValidateModelAsync(record);

    /// <summary>
    /// Validates and saves a collection: creates its table (or view), or applies the changes to it, and re-saves the
    /// views whose fields change as a result (PocketBase's <c>app.Save</c>). A failed check throws <see cref="ValidationException"/>.
    /// </summary>
    public Task SaveAsync(Collection collection) => SaveModelAsync(collection, withValidations: true);

    /// <summary>Saves a collection without the validation step (PocketBase's <c>app.SaveNoValidate</c>).</summary>
    public Task SaveNoValidateAsync(Collection collection) => SaveModelAsync(collection, withValidations: false);

    /// <summary>
    /// Deletes a collection with its table (or view) and files. System collections, collections that others reference
    /// and collections a view depends on can't be deleted (PocketBase's <c>app.Delete</c>).
    /// </summary>
    public Task DeleteAsync(Collection collection) => DeleteModelAsync(collection);

    /// <summary>Runs the collection's checks (PocketBase's <c>app.Validate</c>); throws <see cref="ValidationException"/>.</summary>
    public Task ValidateAsync(Collection collection) => ValidateModelAsync(collection);

    /// <summary>
    /// Runs <paramref name="work"/> in one transaction (PocketBase's <c>app.RunInTransaction</c>): every save, delete
    /// and read in it joins it, it commits when the work returns and rolls back when it throws. Nested calls join the
    /// outer transaction. Nothing in it may run in parallel on the database.
    /// </summary>
    public Task RunInTransactionAsync(Func<Task> work) => State.Data.TransactionAsync(async () =>
    {
        await work();
        return true;
    });

    /// <summary>
    /// Deletes every record of <paramref name="collection"/> through the model layer, so hooks, cascades, file clean-ups
    /// and realtime events run as for any delete (PocketBase's <c>app.TruncateCollection</c>): 500 records at a time, all
    /// in one transaction, so a delete that fails leaves every record in place. A view collection can't be truncated.
    /// </summary>
    public async Task TruncateCollectionAsync(Collection collection)
    {
        ArgumentNullException.ThrowIfNull(collection);
        if (collection.IsView) throw new InvalidOperationException("view collections cannot be truncated since they don't store their own records");
        await RunInTransactionAsync(async () =>
        {
            for (;;)
            {
                var records = State.Records.Query(collection, new SqlQuery(), 500, 0);
                if (records.Count == 0) return;
                foreach (var record in records) await DeleteAsync(record);
            }
        });
    }

    // aux: PocketBase's AuxSave, AuxSaveNoValidate and AuxDelete, the same steps with the final write on auxiliary.db.
    internal Task SaveModelAsync(IModel model, bool withValidations, bool aux = false) =>
        model.IsNew ? CreateModelAsync(model, withValidations, aux) : UpdateModelAsync(model, withValidations, aux);

    // The finalizer is PocketBase's PostValidator step: only the settings have one (records and collections are
    // checked by their own validate hooks' system handlers).
    internal Task ValidateModelAsync(IModel model) =>
        _onModelValidate.Trigger(new ModelEvent { App = InTransaction(), Model = model, Type = ModelEventType.Validate },
            e => e.Model is AppSettings settings ? ValidateSettings(settings) : Task.CompletedTask);

    private async Task CreateModelAsync(IModel model, bool withValidations, bool aux)
    {
        CheckContext();
        var app = InTransaction();
        var ev = new ModelEvent { App = app, Model = model, Type = ModelEventType.Create };
        try
        {
            await _onModelCreate.Trigger(ev, async e =>
            {
                if (withValidations) await ValidateModelAsync(e.Model);
                await _onModelCreateExecute.Trigger(e, async x =>
                {
                    await Worded(InsertAsync(x.Model, aux));
                    x.Model.MarkAsNotNew();
                });
            });
        }
        catch (Exception saveError)
        {
            model.MarkAsNew(); // reset the "new" state
            await app.AfterErrorAsync(_onModelAfterCreateError, ev, saveError);
            throw;
        }
        await app.AfterSaveAsync(ev, txError =>
        {
            if (txError is null) return _onModelAfterCreateSuccess.Trigger(ev);
            model.MarkAsNew();
            return _onModelAfterCreateError.Trigger(ErrorEvent(ev, txError));
        });
    }

    // PocketBase's end of a save or delete: the after hooks run now, or when the app's transaction ends, with the app the
    // transaction was started on.
    private Task AfterSaveAsync(ModelEvent ev, Func<Exception?, Task> after)
    {
        if (_tx is null) return after(null);
        OnTxComplete(txError =>
        {
            ev.App = _txParent!;
            return after(txError);
        });
        return Task.CompletedTask;
    }

    private async Task UpdateModelAsync(IModel model, bool withValidations, bool aux)
    {
        CheckContext();
        var app = InTransaction();
        var ev = new ModelEvent { App = app, Model = model, Type = ModelEventType.Update };
        try
        {
            await _onModelUpdate.Trigger(ev, async e =>
            {
                if (withValidations) await ValidateModelAsync(e.Model);
                await _onModelUpdateExecute.Trigger(e, x => Worded(UpdateAsync(x.Model, withValidations, aux)));
            });
        }
        catch (Exception saveError)
        {
            await app.AfterErrorAsync(_onModelAfterUpdateError, ev, saveError);
            throw;
        }
        await app.AfterSaveAsync(ev, txError => txError is null
            ? _onModelAfterUpdateSuccess.Trigger(ev)
            : _onModelAfterUpdateError.Trigger(ErrorEvent(ev, txError)));
    }

    internal async Task DeleteModelAsync(IModel model, bool aux = false)
    {
        CheckContext();
        var app = InTransaction();
        var ev = new ModelEvent { App = app, Model = model, Type = ModelEventType.Delete };
        try
        {
            await _onModelDelete.Trigger(ev, e =>
            {
                // the id it was read or saved with: a hook may have set another one
                if ((e.Model is Rec r ? r.LastSavedPK : e.Model.IsNew ? "" : e.Model.PK).Length == 0)
                    throw new InvalidOperationException("the model can be deleted only if it is existing and has a non-empty primary key");
                return _onModelDeleteExecute.Trigger(e, x => Worded(DeleteRowAsync(x.Model, aux)));
            });
        }
        catch (Exception deleteError)
        {
            await app.AfterErrorAsync(_onModelAfterDeleteError, ev, deleteError);
            throw;
        }
        await app.AfterSaveAsync(ev, txError => txError is null
            ? _onModelAfterDeleteSuccess.Trigger(ev)
            : _onModelAfterDeleteError.Trigger(ErrorEvent(ev, txError)));
    }

    private static ModelErrorEvent ErrorEvent(ModelEvent e, Exception error) =>
        new() { App = e.App, Model = e.Model, Type = e.Type, Error = error };

    // The after-error hook of a failed save; its own error is joined to the save's (Go's errors.Join).
    private async Task AfterErrorAsync(Hook<ModelErrorEvent> hook, ModelEvent ev, Exception error)
    {
        var errorEvent = ErrorEvent(ev, error);
        errorEvent.App = this; // the initial app, in case a hook changed it
        try { await hook.Trigger(errorEvent); }
        catch (Exception hookError) { throw new JoinedException(error, hookError); }
    }

    // ---- The database writes at the end of the execute hooks ----

    // What a hook, a program and the request log see of SQLite's error (an index, a trigger): the text of PocketBase's driver.
    private static async Task Worded(Task write)
    {
        try { await write; }
        catch (Microsoft.Data.Sqlite.SqliteException ex) { throw new DbQueryException(ex); }
    }

    private Task InsertAsync(IModel model, bool aux) => aux != (model is LogEntry) ? throw NoTable(model) : model switch
    {
        LogEntry log => WriteLog(log, insert: true),
        Rec rec => State.Records.InsertAsync(rec),
        Collection c => State.Collections.InsertRowAsync(c),
        AppSettings settings => State.Settings.WriteRowAsync(settings, insert: true),
        _ => throw new NotSupportedException($"Saving a {model.GetType().Name} isn't supported."),
    };

    private Task UpdateAsync(IModel model, bool withValidations, bool aux) => aux != (model is LogEntry) ? throw NoTable(model) : model switch
    {
        LogEntry log => WriteLog(log, insert: false),
        Rec rec => UpdateRecordAsync(rec, withValidations),
        Collection c => State.Collections.UpdateRowAsync(c),
        AppSettings settings => State.Settings.WriteRowAsync(settings, insert: false),
        _ => throw new NotSupportedException($"Saving a {model.GetType().Name} isn't supported."),
    };

    // When the row changed since the record was read, the built-in checks run again inside the write. A check the program
    // bound itself runs here, on the row's new values, and the write is tried again: each time one fails, another
    // update of the same record got through.
    private async Task UpdateRecordAsync(Rec rec, bool withValidations)
    {
        var recheck = withValidations && (_onModelValidate.HasOwnHandlers(rec.HookTags) || _onRecordValidate.HasOwnHandlers(rec.HookTags));
        while (!await State.Records.UpdateAsync(rec, withValidations, recheck)) await ValidateModelAsync(rec);
    }

    private Task DeleteRowAsync(IModel model, bool aux) => aux != (model is LogEntry) ? throw NoTable(model) : model switch
    {
        LogEntry log => Task.FromResult(AuxDb.Delete(LogEntry.LogsTable, LogEntry.ById(log.LastSavedPK)).Execute()),
        Rec rec => State.Records.DeleteAsync(rec),
        Collection c => State.Collections.DeleteRowAsync(c),
        _ => throw new NotSupportedException($"Deleting a {model.GetType().Name} isn't supported."),
    };

    // A model saved on the database that hasn't its table: SQLite's error as PocketBase's driver words it.
    private static DbxError NoTable(IModel model) => new($"SQL logic error: no such table: {model.TableName} (1)");

    private DbxDb AuxDb => new(State.Aux, DbxRoute.Nonconcurrent);

    private Task WriteLog(LogEntry log, bool insert)
    {
        var values = log.DbExport(Settings().Logs.MaxDataSize);
        if (insert) AuxDb.Insert(LogEntry.LogsTable, values).Execute();
        else AuxDb.Update(LogEntry.LogsTable, values, LogEntry.ById(log.LastSavedPK)).Execute();
        return Task.CompletedTask;
    }
}
