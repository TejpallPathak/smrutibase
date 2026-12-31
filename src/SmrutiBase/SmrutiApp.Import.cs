using System.Text.Json;

namespace SmrutiBase;

public sealed partial class SmrutiApp
{
    /// <summary>
    /// Imports collections in one transaction (PocketBase's <c>ImportCollections</c>): each item updates the collection
    /// with its id or name (its values decoded onto the stored collection, the stored fields it doesn't list kept) or
    /// creates a new one. With <paramref name="deleteMissing"/>, every non-system collection and every non-system field
    /// that the items don't list is deleted, records included. Collections are saved first, views last, then all of
    /// them are checked; a failed check throws a <see cref="ValidationException"/> under "collections", and nothing is
    /// kept.
    /// </summary>
    public Task ImportCollectionsAsync(IReadOnlyList<IReadOnlyDictionary<string, object?>> toImport, bool deleteMissing = false)
    {
        ArgumentNullException.ThrowIfNull(toImport);
        var items = new List<JsonElement>(toImport.Count);
        foreach (var data in toImport)
            items.Add(Json.Parse(GoJsonWriter.TryMarshal(data as IDictionary<string, object?> ?? new Dictionary<string, object?>(data, StringComparer.Ordinal)) ?? throw new ArgumentException("the import data can't be written as JSON", nameof(toImport))).RootElement);
        return ImportCollectionsAsync(items, deleteMissing);
    }

    /// <summary>
    /// <see cref="ImportCollectionsAsync(IReadOnlyList{IReadOnlyDictionary{string, object}}, bool)"/> with the items
    /// as a JSON array (PocketBase's <c>ImportCollectionsByMarshaledJSON</c>, used for exported collections).
    /// </summary>
    public Task ImportCollectionsByMarshaledJsonAsync(string json, bool deleteMissing = false)
    {
        ArgumentNullException.ThrowIfNull(json);
        using var doc = Json.Parse(json);
        if (ImportItems.Check(doc.RootElement) is { } error) throw new CollectionJsonException(error);
        List<JsonElement> items = doc.RootElement.ValueKind == JsonValueKind.Null ? [] : [.. doc.RootElement.EnumerateArray().Select(x => x.Clone())];
        return ImportCollectionsAsync(items, deleteMissing);
    }

    private static readonly GoShape ImportItems = GoShape.Slice(GoShape.MapAny);

    internal async Task ImportCollectionsAsync(IReadOnlyList<JsonElement> toImport, bool deleteMissing)
    {
        if (toImport.Count == 0) throw new InvalidOperationException("no collections to import"); // never all of them by accident

        var imported = new List<Collection>(toImport.Count);
        var mappedImported = new Dictionary<string, Collection>(StringComparer.Ordinal);
        foreach (var item in toImport)
        {
            // Go re-marshals each map, so its keys come sorted and a repeated key keeps its last value.
            // null is a map without keys.
            var data = Json.Parse(item.ValueKind == JsonValueKind.Null ? "{}" : GoJsonWriter.TryMarshal(item) ?? "{}").RootElement;
            var identifier = Identifier(data, "id") is { Length: > 0 } id ? id : Identifier(data, "name");
            var existing = identifier.Length > 0 ? FindByNameOrIdIgnoringCase(identifier) : null;
            Collection c;
            if (existing is not null)
            {
                c = existing.Clone(); // a deep copy, as PocketBase fetches it again
                // a missing (or null) field list clears the fields when the missing ones are deleted
                if (deleteMissing && (!data.TryGetProperty("fields", out var f) || f.ValueKind == JsonValueKind.Null))
                    data = WithEmptyFields(data);
                CollectionJson.Unmarshal(c, data);
                // the stored fields the import doesn't list are kept (system fields always); one with the same name and
                // type keeps its id, so its column isn't dropped and added again
                foreach (var old in existing.Fields)
                {
                    if (!old.System && deleteMissing) continue;
                    if (c.Fields.Any(x => x.Id == old.Id)) continue;
                    if (c.Fields.FirstOrDefault(x => x.Name == old.Name) is { } found && found.Type == old.Type) found.Id = old.Id;
                    CollectionJson.AddField(c.Fields, -1, old.Clone());
                }
                c.Prepare();
            }
            else
            {
                c = new Collection { Type = "" }; // blank: the item says what it becomes
                CollectionJson.Unmarshal(c, data);
            }
            c.IntegrityChecksDisabled = true;
            imported.Add(c);
            mappedImported[c.Id] = c;
        }

        // views last, as a view's query may read the other collections; then by creation and update time (new
        // collections have none yet, so they come first)
        var ordered = imported.Select((c, i) => (c, i))
            .OrderBy(x => x.c.IsView ? 1 : -1).ThenBy(x => x.c.Created, StringComparer.Ordinal).ThenBy(x => x.c.Updated, StringComparer.Ordinal).ThenBy(x => x.i)
            .Select(x => x.c).ToList();

        try
        {
            await RunInTransactionAsync(async () =>
            {
                var existingCollections = State.Collections.All.OrderBy(x => x.Updated, StringComparer.Ordinal).Select(x => x.Clone()).ToList();
                var mappedExisting = new Dictionary<string, Collection>(StringComparer.Ordinal);
                foreach (var existing in existingCollections)
                {
                    existing.IntegrityChecksDisabled = true;
                    mappedExisting[existing.Id] = existing;
                }

                // the old collections the import doesn't list go first, in case one of their names is reused
                if (deleteMissing)
                    foreach (var existing in existingCollections)
                        if (!mappedImported.ContainsKey(existing.Id) && !existing.System) await DeleteAsync(existing);

                foreach (var c in ordered)
                {
                    try { await SaveNoValidateAsync(c); }
                    catch (Exception ex) when (ex is not ValidationException) { throw new CollectionImportException($"failed to save collection {Go.Quote(c.Name)}: {ImportErrorText(ex)}", ex); }
                }

                foreach (var c in ordered)
                {
                    var original = mappedExisting.GetValueOrDefault(c.Id) ?? c;
                    var errors = await CollectionValidation.ValidateAsync(State, c, original);
                    if (errors.IsEmpty) continue;
                    var text = $"Data validations failed for collection {Go.Quote(c.Name)} ({c.Id}):\n{errors.ToIndentedMessages()}";
                    var tree = new ErrorTree();
                    tree.Add("collections", new FieldError("validation_collections_import_failure", Validators.Sentenize(text)) { GoText = text });
                    throw new ValidationException(tree);
                }
            });
        }
        catch
        {
            // the cache may hold what the rolled-back saves loaded
            ReloadCollections("Failed to reload collections cache");
            throw;
        }
    }

    /// <summary>Go's error text for a failed import step: SQLite errors as PocketBase's driver words them.</summary>
    internal static string ImportErrorText(Exception ex) => ex switch
    {
        Microsoft.Data.Sqlite.SqliteException se => Views.SqliteMessage(se),
        CollectionImportException or CollectionJsonException => ex.Message,
        _ when ex.InnerException is Microsoft.Data.Sqlite.SqliteException inner && ex.Message.Contains(inner.Message, StringComparison.Ordinal) => Views.SqliteMessage(inner),
        _ => GoErrorText.Of(ex),
    };

    // PocketBase's FindCollectionByNameOrId: the id exactly, or the name ignoring case (the other lookups still compare
    // names exactly, TASKS B21).
    private Collection? FindByNameOrIdIgnoringCase(string identifier) =>
        State.Collections.Find(identifier) is { } exact && exact.Id == identifier ? exact
            : State.Collections.All.FirstOrDefault(x => x.Id == identifier || x.Name.Equals(identifier, StringComparison.OrdinalIgnoreCase));

    // cast.ToString of the item's id or name.
    private static string Identifier(JsonElement data, string key) =>
        data.ValueKind == JsonValueKind.Object && data.TryGetProperty(key, out var v) ? OAuth2.Providers.CastString(v) : "";

    private static JsonElement WithEmptyFields(JsonElement data)
    {
        var map = (Dictionary<string, object?>)GoCast.Plain(data)!;
        map["fields"] = new List<object?>();
        return Json.Parse(GoJsonWriter.TryMarshal(map)!).RootElement;
    }
}

/// <summary>A collections import step that failed for a reason other than a check (Go's wrapped error text).</summary>
internal sealed class CollectionImportException(string message, Exception inner) : Exception(message, inner);
