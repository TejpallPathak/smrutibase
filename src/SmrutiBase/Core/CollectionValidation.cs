namespace SmrutiBase;

/// <summary>
/// PocketBase's collection validator (core/collection_validate.go), bound to <c>OnCollectionValidate</c> as its system
/// handler: the id, the system flag, the type, the name, the fields (with each field's own settings checks,
/// <see cref="FieldValidation"/>), a view's query, the rules, the indexes and the auth options. Every failing key is
/// reported together, each with its first error, as PocketBase's ValidateStruct does.
/// </summary>
internal static class CollectionValidation
{
    /// <summary>The errors of <paramref name="c"/>; <paramref name="original"/> is its stored state, null for a new collection.</summary>
    public static async Task<ErrorTree> ValidateAsync(AppState s, Collection c, Collection? original)
    {
        var errors = new ErrorTree();
        // A new collection's id: 1 to 100 word characters (DefaultIdRegex) and not taken (validators.UniqueId).
        if (original is null)
        {
            if (c.Id.Length == 0)
                errors.Add("id", AuthOptions.Required);
            else if (c.Id.Length > 100)
                errors.Add("id", new FieldError("validation_length_out_of_range", "The length must be between 1 and 100.", [new("max", 100), new("min", 1)]));
            else if (!c.Id.All(ch => char.IsAsciiLetterOrDigit(ch) || ch == '_'))
                errors.Add("id", ("validation_match_invalid", "Must be in a valid format."));
            else if (s.Collections.Find(c.Id) is { } taken && taken.Id == c.Id)
                errors.Add("id", ("validation_invalid_or_existing_id", "The model id is invalid or already exists."));
        }
        else
        {
            if (c.Id.Length == 0) errors.Add("id", AuthOptions.Required);
            else if (c.Id != original.Id) errors.Add("id", ("validation_values_mismatch", "Values don't match."));
            if (c.System != original.System) errors.Add("system", ("validation_collection_system_flag_change", "System collection state cannot be changed."));
        }
        if (NameError(s, c, original) is { } nameError) errors.Add("name", nameError);
        // A changed type is checked with its own rules before it is refused.
        if (c.Type is not ("base" or "auth" or "view"))
            errors.Add("type", ("validation_in_invalid", "Must be a valid value."));
        else if (original is not null && c.Type != original.Type)
            errors.Add("type", ("validation_collection_type_change", "Collection type cannot be changed."));
        if (c.IsView) await ValidateView(s, c, errors);
        else
        {
            AddKey(errors, "fields", FieldsError(s, c, original));
            AddKey(errors, "indexes", IndexesError(s, c, original));
        }
        ValidateRules(s, c, original, errors);
        return errors;
    }

    /// <summary>
    /// The fields' rules, the first failing one reported: checkFieldDuplicates, checkMinFields, ensureNoSystemFieldsChange,
    /// ensureNoFieldsTypeChange, checkReservedAuthKeys, then checkFieldValidators (every field's settings).
    /// </summary>
    private static object? FieldsError(AppState s, Collection c, Collection? original)
    {
        var tree = new ErrorTree();
        var fields = c.Fields;
        // checkFieldDuplicates: ids exactly, names ignoring case (they are columns)
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var names = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < fields.Count; i++)
        {
            var f = fields[i];
            if (!ids.Add(f.Id))
            {
                tree.Child(Index(i)).Add("id", new FieldError("validation_duplicated_field_id", $"Duplicated or invalid field id {Go.Quote(f.Id)}."));
                return tree;
            }
            if (!names.Add(f.Name.ToLowerInvariant()))
            {
                tree.Child(Index(i)).Add("name", new FieldError("validation_duplicated_field_name", $"Duplicated or invalid field name {f.Name}.", [new("fieldName", f.Name)]));
                return tree;
            }
        }
        // checkMinFields
        if (fields.Count == 0) return Err(AuthOptions.Required);
        if (fields.FirstOrDefault(f => f.Name == "id") is not { Type: "text", PrimaryKey: true })
            return Err(("validation_missing_primary_key", "Missing or invalid \"id\" PK field."));
        if (c.IsAuth)
            foreach (var (name, type, hidden, code) in new[]
                     {
                         ("tokenKey", "text", true, "validation_missing_tokenKey_field"), ("password", "password", true, "validation_missing_password_field"),
                         ("email", "email", false, "validation_missing_email_field"), ("emailVisibility", "bool", false, "validation_missing_emailVisibility_field"),
                         ("verified", "bool", false, "validation_missing_verified_field"),
                     })
            {
                var f = fields.FirstOrDefault(x => x.Name == name);
                if (f is null || f.Type != type) return Err((code, $"System \"{name}\" field is required."));
                if (hidden && (!f.Hidden || !f.System))
                {
                    tree.Add(name, ("validation_must_be_system_and_hidden", "The field must be marked as \"System\" and \"Hidden\"."));
                    return tree;
                }
                if (!hidden && !f.System)
                {
                    tree.Add(name, ("validation_must_be_system", "The field must be marked as \"System\"."));
                    return tree;
                }
            }
        if (original is not null)
        {
            // ensureNoSystemFieldsChange
            foreach (var old in original.Fields.Where(f => f.System))
                if (fields.FirstOrDefault(f => f.Id == old.Id) is not { } kept || kept.Name != old.Name)
                    return Err(("validation_system_field_change", "System fields cannot be deleted or renamed."));
        }
        // ensureNoFieldsTypeChange: a new collection is compared with the fields every collection of its type starts with
        List<Field> before = original?.Fields ?? (c.IsAuth ? [Collection.IdField(), .. Collection.AuthSystemFields()] : c.Type == "base" ? [Collection.IdField()] : []);
        for (var i = 0; i < fields.Count; i++)
            if (before.FirstOrDefault(f => f.Id == fields[i].Id) is { } old && old.Type != fields[i].Type)
                tree.Add(Index(i), ("validation_field_type_change", "Field type cannot be changed."));
        if (!tree.IsEmpty) return tree;
        // checkReservedAuthKeys
        if (c.IsAuth)
        {
            for (var i = 0; i < fields.Count; i++)
                if (fields[i].Name is "passwordConfirm" or "oldPassword" or Rec.TokenKeyChangedKey)
                    tree.Child(Index(i)).Add("name", ("validation_reserved_field_name", "The field name is reserved and cannot be used."));
            if (!tree.IsEmpty) return tree;
        }
        // checkFieldValidators
        for (var i = 0; i < fields.Count; i++)
            if (FieldValidation.Validate(s, fields[i], c, original) is { IsEmpty: false } fieldErrors)
                tree.Child(Index(i)).Merge(fieldErrors);
        return tree.IsEmpty ? null : tree;
    }

    // A rule's result is an error for the whole key (FieldError) or errors under it (ErrorTree).
    private static FieldError Err(FieldError error) => error;

    private static void AddKey(ErrorTree errors, string key, object? result)
    {
        if (result is FieldError error) errors.Add(key, error);
        else if (result is ErrorTree { IsEmpty: false } tree) errors.Child(key).Merge(tree);
    }

    /// <summary>
    /// PocketBase's checkIndexes, the first failing one reported: each index must parse, with a name not used twice
    /// (any case) nor by another table's index and a definition not used twice; a stored unique index on a system field
    /// must stay; an auth collection needs its unique tokenKey and email indexes.
    /// </summary>
    private static object? IndexesError(AppState s, Collection c, Collection? original)
    {
        var tree = new ErrorTree();
        var names = new HashSet<string>(StringComparer.Ordinal);
        var definitions = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < c.Indexes.Count; i++)
        {
            var parsed = IndexDef.Parse(c.Indexes[i]);
            parsed.TableName = "validator";
            if (!parsed.IsValid)
            {
                tree.Add(Index(i), ("validation_invalid_index_expression", "Invalid CREATE INDEX expression."));
                return tree;
            }
            if (!names.Add(parsed.IndexName.ToLowerInvariant()))
            {
                tree.Add(Index(i), ("validation_duplicated_index_name", "The index name already exists."));
                return tree;
            }
            if (IndexTable(s, parsed.IndexName, original?.Name ?? "", c.Name) is { } usedTable)
            {
                tree.Add(Index(i), new FieldError("validation_existing_index_name", $"The index name is already used in {usedTable} collection.", [new("usedTableName", usedTable)]));
                return tree;
            }
            parsed.SchemaName = "validator";
            parsed.IndexName = "validator";
            if (!definitions.Add(parsed.Build()))
            {
                tree.Add(Index(i), ("validation_duplicated_index_definition", "The index definition already exists."));
                return tree;
            }
        }
        if (original is not null)
            foreach (var oldIndex in original.Indexes)
            {
                var oldParsed = IndexDef.Parse(oldIndex);
                if (!oldParsed.Unique) continue;
                oldParsed.Columns = [.. oldParsed.Columns.Select(x => x with { Collate = "", Sort = "" })];
                var oldBuilt = oldParsed.Build();
                var systemField = oldParsed.Columns
                    .Select(col => original.Fields.FirstOrDefault(f => f.System && f.Name.Equals(col.Name, StringComparison.OrdinalIgnoreCase)))
                    .FirstOrDefault(f => f is not null);
                if (systemField is null) continue;
                var kept = c.Indexes.Any(raw =>
                {
                    var p = IndexDef.Parse(raw);
                    p.SchemaName = oldParsed.SchemaName;
                    p.IndexName = oldParsed.IndexName;
                    p.TableName = oldParsed.TableName;
                    p.Where = oldParsed.Where;
                    p.Columns = [.. p.Columns.Select(x => x with { Collate = "", Sort = "" })];
                    return p.Build() == oldBuilt;
                });
                if (!kept)
                    return Err(new FieldError("validation_invalid_unique_system_field_index",
                        $"Unique index definition on system fields ({systemField.Name}) is invalid or missing.", [new("fieldName", systemField.Name)]));
            }
        if (c.IsAuth)
            foreach (var name in new[] { "tokenKey", "email" })
                if (IndexDef.FindSingleColumnUnique(c.Indexes, name) is null)
                    return Err(new FieldError("validation_missing_required_unique_index", $"Missing required unique index for field \"{name}\".", [new("fieldName", name)]));
        return null;
    }

    // The table of another collection that has an index of this name (any case), as PocketBase looks it up in sqlite_master.
    private static string? IndexTable(AppState s, string indexName, string oldName, string newName)
    {
        using var r = s.Data.Read();
        using var cmd = Db.Command(r.Connection, null,
            "SELECT tbl_name FROM sqlite_master WHERE type = 'index' AND LOWER(tbl_name) != LOWER($old) AND LOWER(tbl_name) != LOWER($new) AND LOWER(name) = LOWER($index) LIMIT 1");
        cmd.Parameters.AddWithValue("$old", oldName);
        cmd.Parameters.AddWithValue("$new", newName);
        cmd.Parameters.AddWithValue("$index", indexName);
        return cmd.ExecuteScalar() as string is { Length: > 0 } table ? table : null;
    }

    private static string Index(int i) => i.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// PocketBase's name rules, in its order, the first failing one reported: required, 1 to 255 characters (runes),
    /// no "_via_" in any case (checkForVia), word characters only (Go's ASCII <c>^\w+$</c>), a system collection keeps
    /// its name, and checkUniqueName: no other collection with the name in any case, no collection with it as its id,
    /// and, when the name changes, no table or view of that name (any case) that isn't a collection's.
    /// </summary>
    private static FieldError? NameError(AppState s, Collection c, Collection? original)
    {
        var name = c.Name;
        if (name.Length == 0) return AuthOptions.Required;
        var runes = name.EnumerateRunes().Count();
        if (runes is < 1 or > 255)
            return new FieldError("validation_length_out_of_range", "The length must be between 1 and 255.", [new("max", 255), new("min", 1)]);
        if (name.ToLowerInvariant().Contains("_via_", StringComparison.Ordinal))
            return ("validation_found_via", "The value cannot contain \"_via_\".");
        if (!name.All(ch => char.IsAsciiLetterOrDigit(ch) || ch == '_'))
            return ("validation_match_invalid", "Must be in a valid format.");
        if (original is { System: true } && name != original.Name)
            return ("validation_collection_system_name_change", "System collection name cannot be changed.");
        if (!IsNameUnique(s, name, original?.Id))
            return ("validation_collection_name_exists", "Collection name must be unique (case insensitive).");
        if (s.Collections.All.Any(x => x.Id == name))
            return ("validation_collection_name_id_duplicate", "The name must not match an existing collection id.");
        if (name != (original?.Name ?? "") && IsNameUnique(s, name, null) && HasTable(s, name))
            return ("validation_collection_name_invalid", "The name shouldn't match with an existing internal table.");
        return null;
    }

    // PocketBase's IsCollectionNameUnique: no collection but excludeId has the name, compared with SQLite's LOWER()
    // (ASCII letters only).
    private static bool IsNameUnique(AppState s, string name, string? excludeId) =>
        !s.Collections.All.Any(x => x.Id != excludeId && AsciiLower(x.Name) == AsciiLower(name));

    private static string AsciiLower(string v) => string.Create(v.Length, v, (span, src) =>
    {
        for (var i = 0; i < src.Length; i++) span[i] = char.IsAsciiLetterUpper(src[i]) ? (char)(src[i] | 0x20) : src[i];
    });

    // PocketBase's HasTable: a table or view of that name in any case (SQLite's LOWER()).
    private static bool HasTable(AppState s, string name)
    {
        using var r = s.Data.Read();
        using var cmd = Db.Command(r.Connection, null,
            "SELECT (1) FROM sqlite_schema WHERE type IN ('table', 'view') AND LOWER(name)=LOWER($name) LIMIT 1");
        cmd.Parameters.AddWithValue("$name", name);
        return cmd.ExecuteScalar() is long exists && exists > 0;
    }

    /// <summary>
    /// A view's part of the validator: the fields come from the query (anything sent is ignored), create/update/delete
    /// rules must stay null, indexes aren't allowed, and the query must pass a dry run.
    /// </summary>
    private static async Task ValidateView(AppState s, Collection c, ErrorTree errors)
    {
        var (fields, _, queryError) = c.ViewQuery.Length > 0
            ? await s.Collections.InspectViewAsync(c.ViewQuery)
            : ([], null, null);
        c.Fields = fields;
        if (fields.Count == 0) errors.Add("fields", ("validation_required", "Cannot be blank."));
        else if (fields.FirstOrDefault(f => f.Name == "id") is not { Type: "text", PrimaryKey: true })
            errors.Add("fields", ("validation_missing_primary_key", "Missing or invalid \"id\" PK field."));
        else
            for (var i = 0; i < fields.Count; i++)
                if (Views.FieldNameError(fields[i].Name) is { } e)
                    errors.Child("fields").Child(i.ToString(System.Globalization.CultureInfo.InvariantCulture)).Add("name", e.Error);
        foreach (var (key, rule) in new[] { ("createRule", c.CreateRule), ("updateRule", c.UpdateRule), ("deleteRule", c.DeleteRule) })
            if (rule is not null) errors.Add(key, ("validation_nil", "Must be blank."));
        if (c.Indexes.Count > 0) errors.Add("indexes", ("validation_indexes_not_supported", "View collections don't support indexes."));
        if (c.ViewQuery.Length == 0) errors.Add("viewQuery", ("validation_required", "Cannot be blank."));
        else if (queryError is not null)
            errors.Add("viewQuery", WithText("validation_invalid_view_query", "Invalid query - " + RecordValidation.CutUtf8(queryError, 500)));
    }

    /// <summary>
    /// Adds an error for every rule that doesn't parse or references unknown fields, or that changes a rule of a system
    /// collection, then the auth options' checks.
    /// </summary>
    private static void ValidateRules(AppState s, Collection c, Collection? original, ErrorTree errors)
    {
        c.Prepare();
        foreach (var (key, rule, before) in new[]
                 {
                     ("listRule", c.ListRule, original?.ListRule), ("viewRule", c.ViewRule, original?.ViewRule),
                     ("createRule", c.CreateRule, original?.CreateRule), ("updateRule", c.UpdateRule, original?.UpdateRule),
                     ("deleteRule", c.DeleteRule, original?.DeleteRule),
                 })
        {
            if (errors.Has(key)) continue;
            if (CheckRule(s, c, rule) is { } error) errors.Add(key, error);
            else if (original is { System: true } && rule != before) errors.Add(key, AuthOptions.RuleChange);
        }
        if (c.IsAuth) c.Auth.Validate(c, original, rule => CheckRule(s, c, rule), errors);
    }

    // An error whose text holds another error's: the answer makes it a sentence, an import and the log show it as it is.
    private static FieldError WithText(string code, string text) => new(code, Inflector.Sentenize(text)) { GoText = text };

    /// <summary>PocketBase's checkRule: the rule must build with an empty request and hidden fields allowed.</summary>
    private static FieldError? CheckRule(AppState s, Collection c, string? rule)
    {
        if (string.IsNullOrEmpty(rule)) return null;
        try
        {
            FilterBuilder.BuildExpr(rule, new RecordResolver(s.Collections, c, new RequestInfo(), allowHidden: true, new SqlParams()));
            return null;
        }
        catch (FilterException ex)
        {
            return WithText("validation_invalid_rule", "Invalid rule. Raw error: " + ex.Message);
        }
    }
}
