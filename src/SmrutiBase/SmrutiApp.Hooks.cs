namespace SmrutiBase;

// The model, record and collection hooks (PocketBase's OnModel*, OnRecord* and OnCollection* hooks in core/app.go).
// Each accessor returns a view of the hook that runs its handlers only for the given tags (a collection's name or id),
// or for everything without tags:
//
//     app.OnRecordCreate("orders").BindFunc(async e => { e.Record.Set("status", "new"); await e.Next(); });
//
// The record and collection hooks are fired through the model hooks, as in PocketBase: a handler-free server pays one
// check each.
public sealed partial class SmrutiApp
{
    private readonly Hook<ModelEvent> _onModelValidate = new();
    private readonly Hook<ModelEvent> _onModelCreate = new();
    private readonly Hook<ModelEvent> _onModelCreateExecute = new();
    private readonly Hook<ModelEvent> _onModelAfterCreateSuccess = new();
    private readonly Hook<ModelErrorEvent> _onModelAfterCreateError = new();
    private readonly Hook<ModelEvent> _onModelUpdate = new();
    private readonly Hook<ModelEvent> _onModelUpdateExecute = new();
    private readonly Hook<ModelEvent> _onModelAfterUpdateSuccess = new();
    private readonly Hook<ModelErrorEvent> _onModelAfterUpdateError = new();
    private readonly Hook<ModelEvent> _onModelDelete = new();
    private readonly Hook<ModelEvent> _onModelDeleteExecute = new();
    private readonly Hook<ModelEvent> _onModelAfterDeleteSuccess = new();
    private readonly Hook<ModelErrorEvent> _onModelAfterDeleteError = new();

    private readonly Hook<RecordEvent> _onRecordValidate = new();
    private readonly Hook<RecordEvent> _onRecordCreate = new();
    private readonly Hook<RecordEvent> _onRecordCreateExecute = new();
    private readonly Hook<RecordEvent> _onRecordAfterCreateSuccess = new();
    private readonly Hook<RecordErrorEvent> _onRecordAfterCreateError = new();
    private readonly Hook<RecordEvent> _onRecordUpdate = new();
    private readonly Hook<RecordEvent> _onRecordUpdateExecute = new();
    private readonly Hook<RecordEvent> _onRecordAfterUpdateSuccess = new();
    private readonly Hook<RecordErrorEvent> _onRecordAfterUpdateError = new();
    private readonly Hook<RecordEvent> _onRecordDelete = new();
    private readonly Hook<RecordEvent> _onRecordDeleteExecute = new();
    private readonly Hook<RecordEvent> _onRecordAfterDeleteSuccess = new();
    private readonly Hook<RecordErrorEvent> _onRecordAfterDeleteError = new();

    private readonly Hook<CollectionEvent> _onCollectionValidate = new();
    private readonly Hook<CollectionEvent> _onCollectionCreate = new();
    private readonly Hook<CollectionEvent> _onCollectionCreateExecute = new();
    private readonly Hook<CollectionEvent> _onCollectionAfterCreateSuccess = new();
    private readonly Hook<CollectionErrorEvent> _onCollectionAfterCreateError = new();
    private readonly Hook<CollectionEvent> _onCollectionUpdate = new();
    private readonly Hook<CollectionEvent> _onCollectionUpdateExecute = new();
    private readonly Hook<CollectionEvent> _onCollectionAfterUpdateSuccess = new();
    private readonly Hook<CollectionErrorEvent> _onCollectionAfterUpdateError = new();
    private readonly Hook<CollectionEvent> _onCollectionDelete = new();
    private readonly Hook<CollectionEvent> _onCollectionDeleteExecute = new();
    private readonly Hook<CollectionEvent> _onCollectionAfterDeleteSuccess = new();
    private readonly Hook<CollectionErrorEvent> _onCollectionAfterDeleteError = new();

    /// <summary>Runs before a model is checked (the ValidateAsync methods run the checks, and so does every save that validates).</summary>
    public TaggedHook<ModelEvent> OnModelValidate(params string[] tags) => new(_onModelValidate, tags);

    /// <summary>Runs when a new model is saved, before its checks and the database write.</summary>
    public TaggedHook<ModelEvent> OnModelCreate(params string[] tags) => new(_onModelCreate, tags);

    /// <summary>Runs after the checks of a new model, around its database insert.</summary>
    public TaggedHook<ModelEvent> OnModelCreateExecute(params string[] tags) => new(_onModelCreateExecute, tags);

    /// <summary>Runs after a new model is stored (inside a transaction: after the commit).</summary>
    public TaggedHook<ModelEvent> OnModelAfterCreateSuccess(params string[] tags) => new(_onModelAfterCreateSuccess, tags);

    /// <summary>Runs when creating a model fails, or its transaction is rolled back.</summary>
    public TaggedHook<ModelErrorEvent> OnModelAfterCreateError(params string[] tags) => new(_onModelAfterCreateError, tags);

    /// <summary>Runs when an existing model is saved, before its checks and the database write.</summary>
    public TaggedHook<ModelEvent> OnModelUpdate(params string[] tags) => new(_onModelUpdate, tags);

    /// <summary>Runs after the checks of an existing model, around its database update.</summary>
    public TaggedHook<ModelEvent> OnModelUpdateExecute(params string[] tags) => new(_onModelUpdateExecute, tags);

    /// <summary>Runs after a model change is stored (inside a transaction: after the commit).</summary>
    public TaggedHook<ModelEvent> OnModelAfterUpdateSuccess(params string[] tags) => new(_onModelAfterUpdateSuccess, tags);

    /// <summary>Runs when updating a model fails, or its transaction is rolled back.</summary>
    public TaggedHook<ModelErrorEvent> OnModelAfterUpdateError(params string[] tags) => new(_onModelAfterUpdateError, tags);

    /// <summary>Runs when a model is deleted, before the database delete.</summary>
    public TaggedHook<ModelEvent> OnModelDelete(params string[] tags) => new(_onModelDelete, tags);

    /// <summary>Runs around the database delete of a model.</summary>
    public TaggedHook<ModelEvent> OnModelDeleteExecute(params string[] tags) => new(_onModelDeleteExecute, tags);

    /// <summary>Runs after a model is deleted (inside a transaction: after the commit).</summary>
    public TaggedHook<ModelEvent> OnModelAfterDeleteSuccess(params string[] tags) => new(_onModelAfterDeleteSuccess, tags);

    /// <summary>Runs when deleting a model fails, or its transaction is rolled back.</summary>
    public TaggedHook<ModelErrorEvent> OnModelAfterDeleteError(params string[] tags) => new(_onModelAfterDeleteError, tags);

    /// <summary>The record view of <see cref="OnModelValidate"/>: runs before a record is checked (the ValidateAsync methods run the checks, and so does every save that validates).</summary>
    public TaggedHook<RecordEvent> OnRecordValidate(params string[] tags) => new(_onRecordValidate, tags);

    /// <summary>The record view of <see cref="OnModelCreate"/>: runs when a new record is saved, before its checks and the database write.</summary>
    public TaggedHook<RecordEvent> OnRecordCreate(params string[] tags) => new(_onRecordCreate, tags);

    /// <summary>The record view of <see cref="OnModelCreateExecute"/>: runs after the checks of a new record, around its database insert.</summary>
    public TaggedHook<RecordEvent> OnRecordCreateExecute(params string[] tags) => new(_onRecordCreateExecute, tags);

    /// <summary>The record view of <see cref="OnModelAfterCreateSuccess"/>: runs after a new record is stored (inside a transaction: after the commit).</summary>
    public TaggedHook<RecordEvent> OnRecordAfterCreateSuccess(params string[] tags) => new(_onRecordAfterCreateSuccess, tags);

    /// <summary>The record view of <see cref="OnModelAfterCreateError"/>: runs when creating a record fails, or its transaction is rolled back.</summary>
    public TaggedHook<RecordErrorEvent> OnRecordAfterCreateError(params string[] tags) => new(_onRecordAfterCreateError, tags);

    /// <summary>The record view of <see cref="OnModelUpdate"/>: runs when an existing record is saved, before its checks and the database write.</summary>
    public TaggedHook<RecordEvent> OnRecordUpdate(params string[] tags) => new(_onRecordUpdate, tags);

    /// <summary>The record view of <see cref="OnModelUpdateExecute"/>: runs after the checks of an existing record, around its database update.</summary>
    public TaggedHook<RecordEvent> OnRecordUpdateExecute(params string[] tags) => new(_onRecordUpdateExecute, tags);

    /// <summary>The record view of <see cref="OnModelAfterUpdateSuccess"/>: runs after a record change is stored (inside a transaction: after the commit).</summary>
    public TaggedHook<RecordEvent> OnRecordAfterUpdateSuccess(params string[] tags) => new(_onRecordAfterUpdateSuccess, tags);

    /// <summary>The record view of <see cref="OnModelAfterUpdateError"/>: runs when updating a record fails, or its transaction is rolled back.</summary>
    public TaggedHook<RecordErrorEvent> OnRecordAfterUpdateError(params string[] tags) => new(_onRecordAfterUpdateError, tags);

    /// <summary>The record view of <see cref="OnModelDelete"/>: runs when a record is deleted, before the database delete.</summary>
    public TaggedHook<RecordEvent> OnRecordDelete(params string[] tags) => new(_onRecordDelete, tags);

    /// <summary>The record view of <see cref="OnModelDeleteExecute"/>: runs around the database delete of a record.</summary>
    public TaggedHook<RecordEvent> OnRecordDeleteExecute(params string[] tags) => new(_onRecordDeleteExecute, tags);

    /// <summary>The record view of <see cref="OnModelAfterDeleteSuccess"/>: runs after a record is deleted (inside a transaction: after the commit).</summary>
    public TaggedHook<RecordEvent> OnRecordAfterDeleteSuccess(params string[] tags) => new(_onRecordAfterDeleteSuccess, tags);

    /// <summary>The record view of <see cref="OnModelAfterDeleteError"/>: runs when deleting a record fails, or its transaction is rolled back.</summary>
    public TaggedHook<RecordErrorEvent> OnRecordAfterDeleteError(params string[] tags) => new(_onRecordAfterDeleteError, tags);

    /// <summary>The collection view of <see cref="OnModelValidate"/>: runs before a collection is checked. Tags: the collection's id or name.</summary>
    public TaggedHook<CollectionEvent> OnCollectionValidate(params string[] tags) => new(_onCollectionValidate, tags);

    /// <summary>The collection view of <see cref="OnModelCreate"/>: runs when a new collection is saved, before its checks and the database write. Tags: the collection's id or name.</summary>
    public TaggedHook<CollectionEvent> OnCollectionCreate(params string[] tags) => new(_onCollectionCreate, tags);

    /// <summary>The collection view of <see cref="OnModelCreateExecute"/>: runs after the checks of a new collection, around the creation of its row and table. Tags: the collection's id or name.</summary>
    public TaggedHook<CollectionEvent> OnCollectionCreateExecute(params string[] tags) => new(_onCollectionCreateExecute, tags);

    /// <summary>The collection view of <see cref="OnModelAfterCreateSuccess"/>: runs after a new collection is stored (inside a transaction: after the commit). Tags: the collection's id or name.</summary>
    public TaggedHook<CollectionEvent> OnCollectionAfterCreateSuccess(params string[] tags) => new(_onCollectionAfterCreateSuccess, tags);

    /// <summary>The collection view of <see cref="OnModelAfterCreateError"/>: runs when creating a collection fails, or its transaction is rolled back. Tags: the collection's id or name.</summary>
    public TaggedHook<CollectionErrorEvent> OnCollectionAfterCreateError(params string[] tags) => new(_onCollectionAfterCreateError, tags);

    /// <summary>The collection view of <see cref="OnModelUpdate"/>: runs when an existing collection is saved, before its checks and the database write. Tags: the collection's id or name.</summary>
    public TaggedHook<CollectionEvent> OnCollectionUpdate(params string[] tags) => new(_onCollectionUpdate, tags);

    /// <summary>The collection view of <see cref="OnModelUpdateExecute"/>: runs after the checks of an existing collection, around the update of its row and table. Tags: the collection's id or name.</summary>
    public TaggedHook<CollectionEvent> OnCollectionUpdateExecute(params string[] tags) => new(_onCollectionUpdateExecute, tags);

    /// <summary>The collection view of <see cref="OnModelAfterUpdateSuccess"/>: runs after a collection change is stored (inside a transaction: after the commit). Tags: the collection's id or name.</summary>
    public TaggedHook<CollectionEvent> OnCollectionAfterUpdateSuccess(params string[] tags) => new(_onCollectionAfterUpdateSuccess, tags);

    /// <summary>The collection view of <see cref="OnModelAfterUpdateError"/>: runs when updating a collection fails, or its transaction is rolled back. Tags: the collection's id or name.</summary>
    public TaggedHook<CollectionErrorEvent> OnCollectionAfterUpdateError(params string[] tags) => new(_onCollectionAfterUpdateError, tags);

    /// <summary>The collection view of <see cref="OnModelDelete"/>: runs when a collection is deleted, before the database delete. Tags: the collection's id or name.</summary>
    public TaggedHook<CollectionEvent> OnCollectionDelete(params string[] tags) => new(_onCollectionDelete, tags);

    /// <summary>The collection view of <see cref="OnModelDeleteExecute"/>: runs around the deletion of a collection's row and table. Tags: the collection's id or name.</summary>
    public TaggedHook<CollectionEvent> OnCollectionDeleteExecute(params string[] tags) => new(_onCollectionDeleteExecute, tags);

    /// <summary>The collection view of <see cref="OnModelAfterDeleteSuccess"/>: runs after a collection is deleted (inside a transaction: after the commit). Tags: the collection's id or name.</summary>
    public TaggedHook<CollectionEvent> OnCollectionAfterDeleteSuccess(params string[] tags) => new(_onCollectionAfterDeleteSuccess, tags);

    /// <summary>The collection view of <see cref="OnModelAfterDeleteError"/>: runs when deleting a collection fails, or its transaction is rolled back. Tags: the collection's id or name.</summary>
    public TaggedHook<CollectionErrorEvent> OnCollectionAfterDeleteError(params string[] tags) => new(_onCollectionAfterDeleteError, tags);
}
