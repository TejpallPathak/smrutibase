namespace SmrutiBase;

// The model and record events, ported from PocketBase's core/events.go. Every save and delete goes through
// SmrutiApp.SaveAsync / DeleteAsync, which fire them in PocketBase's order (see SmrutiApp.Models.cs).

/// <summary>Something the model layer saves and deletes (PocketBase's <c>core.Model</c>): records, collections and the settings.</summary>
public interface IModel
{
    /// <summary>The table the model lives in.</summary>
    string TableName { get; }

    /// <summary>The primary key (the id).</summary>
    string PK { get; }

    /// <summary>True until the model is first written (PocketBase's <c>IsNew()</c>).</summary>
    bool IsNew { get; }

    void MarkAsNew();

    void MarkAsNotNew();

    /// <summary>The tags a model event's <see cref="TaggedHook{T}"/> matches: a record's collection name and id, otherwise the table name.</summary>
    IReadOnlyList<string> HookTags { get; }
}

/// <summary>The values of <see cref="ModelEvent.Type"/> (PocketBase's <c>ModelEventType*</c> constants).</summary>
public static class ModelEventType
{
    public const string Create = "create";
    public const string Update = "update";
    public const string Delete = "delete";
    public const string Validate = "validate";
}

/// <summary>An event about any model (PocketBase's <c>core.ModelEvent</c>).</summary>
public class ModelEvent : HookEvent, IHookTagger
{
    public required SmrutiApp App { get; set; }

    public required IModel Model { get; set; }

    /// <summary>One of the <see cref="ModelEventType"/> values.</summary>
    public required string Type { get; set; }

    public IReadOnlyList<string> Tags => Model.HookTags;
}

/// <summary>A failed save or delete, or a rolled-back transaction (PocketBase's <c>core.ModelErrorEvent</c>).</summary>
public sealed class ModelErrorEvent : ModelEvent
{
    public required Exception Error { get; set; }
}

/// <summary>An event about a record (PocketBase's <c>core.RecordEvent</c>), the record view of a <see cref="ModelEvent"/>.</summary>
public class RecordEvent : HookEvent, IHookTagger
{
    public required SmrutiApp App { get; set; }

    public required Rec Record { get; set; }

    /// <summary>One of the <see cref="ModelEventType"/> values.</summary>
    public required string Type { get; set; }

    public IReadOnlyList<string> Tags => Record.HookTags;
}

/// <summary>A failed record save or delete (PocketBase's <c>core.RecordErrorEvent</c>).</summary>
public sealed class RecordErrorEvent : RecordEvent
{
    public required Exception Error { get; set; }
}

/// <summary>An event about a collection (PocketBase's <c>core.CollectionEvent</c>), the collection view of a <see cref="ModelEvent"/>.</summary>
public class CollectionEvent : HookEvent, IHookTagger
{
    public required SmrutiApp App { get; set; }

    public required Collection Collection { get; set; }

    /// <summary>One of the <see cref="ModelEventType"/> values.</summary>
    public required string Type { get; set; }

    /// <summary>The collection's id and name, as PocketBase tags collection events.</summary>
    public IReadOnlyList<string> Tags => Collection.EventTags();
}

/// <summary>A failed collection save or delete (PocketBase's <c>core.CollectionErrorEvent</c>).</summary>
public sealed class CollectionErrorEvent : CollectionEvent
{
    public required Exception Error { get; set; }
}

/// <summary>
/// A model failed its checks (PocketBase's <c>validation.Errors</c>): one error per field, or a tree of them (a
/// collection's <c>fields.0.name</c>). A request handler answers it with a 400 and its own message ("Failed to create
/// record."), the errors as the response's data.
/// </summary>
public sealed class ValidationException : Exception
{
    public ValidationException(IReadOnlyDictionary<string, FieldError> errors)
        : base(GoErrorText.Join(errors))
    {
        Errors = errors;
    }

    public ValidationException(ErrorTree tree) : base(tree.ToString())
    {
        Errors = new Dictionary<string, FieldError>();
        Tree = tree;
    }

    /// <summary>The errors of a flat model (a record); empty when <see cref="Tree"/> holds them.</summary>
    public IReadOnlyDictionary<string, FieldError> Errors { get; }

    /// <summary>Nested errors (a collection's), or null.</summary>
    public ErrorTree? Tree { get; }

    /// <summary>
    /// The error came out of the write of a record with a file field: PocketBase's FileField joins such an error with its
    /// own clean-up's (errors.Join), so the request log sees another error around it.
    /// </summary>
    internal bool Joined { get; set; }
}
