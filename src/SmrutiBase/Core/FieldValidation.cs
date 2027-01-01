using System.Globalization;
using System.Text.RegularExpressions;

namespace SmrutiBase;

/// <summary>
/// PocketBase's field settings checks (each field type's <c>ValidateSettings</c> in core/field_*.go), run by the
/// collection validator for every field of a base or auth collection. As ozzo-validation's ValidateStruct does, every
/// option is checked and keeps its first error; a rule other than "required" skips an empty value (0, "", false).
/// </summary>
internal static partial class FieldValidation
{
    /// <summary>PocketBase's maxSafeJSONInt (2^53-1).</summary>
    private const long MaxSafeJsonInt = (1L << 53) - 1;

    // PocketBase's excludeNames: JSON literals, SQLite's rowid and the names a record answer adds itself.
    private static readonly string[] ExcludedNames = ["null", "true", "false", "_rowid_", "collectionId", "collectionName", "expand"];
    private static readonly string[] ExcludedThumbs = ["0x0", "0x0t", "0x0b", "0x0f"];

    [GeneratedRegex(@"^[A-Za-z0-9_]+\z", RegexOptions.CultureInvariant)]
    private static partial Regex FieldName();

    [GeneratedRegex(@"^([0-9]+)x([0-9]+)(t|b|f)?\z", RegexOptions.CultureInvariant)]
    private static partial Regex ThumbSize();

    // ozzo-validation's is.Domain (PocketBase's fork): at most 255 bytes.
    [GeneratedRegex(@"^(?:[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-z0-9])?\.)+(?:[a-zA-Z]{1,63}| xn--[a-z0-9]{1,59})\z", RegexOptions.CultureInvariant)]
    private static partial Regex Domain();

    /// <summary>The errors of field <paramref name="f"/> of <paramref name="c"/>, keyed by option name (empty when none).</summary>
    public static ErrorTree Validate(AppState s, Field f, Collection c, Collection? original)
    {
        var e = new ErrorTree();
        AddIf(e, "id", Required(f.Id) ?? Length(f.Id, 1, 100));
        AddIf(e, "name", NameError(f.Name) ?? (f.Type == "text" && f.PrimaryKey && f.Name != "id"
            ? new FieldError("validation_in_invalid", "The primary key must be named \"id\".") : null));
        if (f.Type != "autodate") AddIf(e, "help", Length(f.Help, 1, 300));
        switch (f.Type)
        {
            case "text":
                if (f.PrimaryKey && c.Fields.Count(x => x.Type == "text" && x.PrimaryKey) > 1)
                    e.Add("primaryKey", ("validation_unsupported_composite_pk", "Composite PKs are not supported and the collection must have only 1 PK."));
                var tmin = (long)(f.Min ?? 0);
                var tmax = (long)(f.Max ?? 0);
                AddIf(e, "min", Min(tmin, 0) ?? Max(tmin, MaxSafeJsonInt));
                AddIf(e, "max", Min(tmax, tmin) ?? Max(tmax, MaxSafeJsonInt));
                AddIf(e, "pattern", (f.PrimaryKey ? Required(f.Pattern) : null) ?? RegexError(f.Pattern));
                if (f.PrimaryKey && f.Hidden) e.Add("hidden", ("validation_empty", "Must be blank."));
                if (f.PrimaryKey && !f.Required) e.Add("required", AuthOptions.Required);
                AddIf(e, "autogeneratePattern", RegexError(f.AutogeneratePattern) ?? AutogenerateError(f));
                break;
            case "number":
                AddIf(e, "min", f.Min is { } nmin ? OnlyInt(f, nmin) : null);
                AddIf(e, "max", f.Max is { } nmax ? OnlyInt(f, nmax) ?? (f.Min is { } lo && nmax < lo
                    ? FieldError.With("validation_min_number_constraint", $"Must be greater or equal than {GoFloat.G(lo)}.", "min", lo) : null) : null);
                break;
            case "select":
                if (f.Values.Count == 0) e.Add("values", AuthOptions.Required);
                AddIf(e, "maxSelect", Min(f.MaxSelect, 0) ?? Max(f.MaxSelect, Math.Max(f.Values.Count, 1)));
                break;
            case "file":
                AddIf(e, "maxSelect", Min(f.MaxSelect, 0) ?? Max(f.MaxSelect, MaxSafeJsonInt));
                AddIf(e, "maxSize", Min(f.MaxSize, 0) ?? Max(f.MaxSize, MaxSafeJsonInt));
                for (var i = 0; i < f.Thumbs.Count; i++)
                {
                    var thumb = f.Thumbs[i];
                    FieldError? thumbError = thumb.Length == 0 ? null
                        : ExcludedThumbs.Contains(thumb) ? ("validation_not_in_invalid", "Must not be in list.")
                        : !ThumbSize().IsMatch(thumb) ? ("validation_match_invalid", "Must be in a valid format.") : null;
                    if (thumbError is not null) e.Child("thumbs").Add(Index(i), thumbError);
                }
                break;
            case "relation":
                AddIf(e, "collectionId", Required(f.CollectionId) ?? RelationCollectionError(s, f, c, original));
                AddIf(e, "minSelect", Min(f.MinSelect, 0));
                AddIf(e, "maxSelect", (f.MinSelect > 0 && f.MaxSelect == 0 ? AuthOptions.Required : null) ?? Min(f.MaxSelect, f.MinSelect));
                break;
            case "password":
                var pmin = (long)(f.Min ?? 0);
                var pmax = (long)(f.Max ?? 0);
                AddIf(e, "min", Min(pmin, 1) ?? Max(pmin, 71));
                AddIf(e, "max", Min(pmax, pmin) ?? Max(pmax, 71));
                AddIf(e, "cost", Min(f.Cost, 4) ?? Max(f.Cost, 31));
                AddIf(e, "pattern", RegexError(f.Pattern));
                break;
            case "autodate":
                var old = original?.Fields.FirstOrDefault(x => x.Id == f.Id && x.Type == "autodate");
                var (oldOnCreate, oldOnUpdate) = old is null ? (f.OnCreate, f.OnUpdate) : (old.OnCreate, old.OnUpdate);
                const string either = "Either onCreate or onUpdate must be enabled.";
                AddIf(e, "onCreate", (f.System && f.OnCreate != oldOnCreate ? ValuesMismatch : null)
                    ?? (!f.OnUpdate && !f.OnCreate ? new FieldError("validation_required", either) { GoText = "either onCreate or onUpdate must be enabled" } : null));
                AddIf(e, "onUpdate", (f.System && f.OnUpdate != oldOnUpdate ? ValuesMismatch : null)
                    ?? (!f.OnCreate && !f.OnUpdate ? new FieldError("validation_required", either) { GoText = "either onCreate or onUpdate must be enabled" } : null));
                break;
            case "date":
                // DateField.checkRange calls ozzo's DateRule.Min and Max, which return a changed copy that it drops, so
                // only the max's own layout is checked, and its string form always matches: a min after the max passes.
                break;
            case "json" or "editor":
                AddIf(e, "maxSize", Min(f.MaxSize, 0) ?? Max(f.MaxSize, MaxSafeJsonInt));
                break;
            case "email" or "url":
                DomainsError(e, "exceptDomains", f.ExceptDomains, f.OnlyDomains.Count > 0);
                DomainsError(e, "onlyDomains", f.OnlyDomains, f.ExceptDomains.Count > 0);
                break;
        }
        return e;
    }

    private static readonly FieldError ValuesMismatch = ("validation_values_mismatch", "Values don't match.");

    private static void AddIf(ErrorTree e, string key, FieldError? error)
    {
        if (error is not null) e.Add(key, error);
    }

    private static string Index(int i) => i.ToString(CultureInfo.InvariantCulture);

    // PocketBase's DefaultFieldNameValidationRule: required, 1 to 100 characters, word characters only, not a reserved
    // name, no "_via_".
    private static FieldError? NameError(string name) =>
        Required(name) ?? Length(name, 1, 100)
        ?? (!FieldName().IsMatch(name) ? new FieldError("validation_match_invalid", "Must be in a valid format.") : null)
        ?? (ExcludedNames.Contains(name) ? new FieldError("validation_not_in_invalid", "Must not be in list.") : null)
        ?? (name.ToLowerInvariant().Contains("_via_", StringComparison.Ordinal) ? new FieldError("validation_found_via", "The value cannot contain \"_via_\".") : null);

    private static FieldError? Required(string value) => value.Length == 0 ? AuthOptions.Required : null;

    // ozzo-validation's Length (in characters; an empty value passes)
    private static FieldError? Length(string value, int min, int max)
    {
        if (value.Length == 0) return null;
        var n = value.EnumerateRunes().Count();
        return n < min || n > max
            ? new FieldError("validation_length_out_of_range", $"The length must be between {min} and {max}.", [new("max", max), new("min", min)])
            : null;
    }

    // ozzo-validation's Min and Max on integers (0 passes, as an empty value)
    private static FieldError? Min(long value, long threshold) =>
        value != 0 && value < threshold ? FieldError.With("validation_min_greater_equal_than_required", $"Must be no less than {threshold}.", "threshold", threshold) : null;

    private static FieldError? Max(long value, long threshold) =>
        value != 0 && value > threshold ? FieldError.With("validation_max_less_equal_than_required", $"Must be no greater than {threshold}.", "threshold", threshold) : null;

    private static FieldError? OnlyInt(Field f, double v) =>
        f.OnlyInt && v != GoCast.Truncate(v) ? ("validation_only_int_constraint", "Decimal numbers are not allowed.") : null;

    /// <summary>
    /// PocketBase's validators.IsRegex: the pattern must compile with Go's regexp (the ported parser), and Go's error
    /// text is the message.
    /// </summary>
    private static FieldError? RegexError(string pattern)
    {
        if (pattern.Length == 0) return null;
        return GoRegexp.GoRegex.CompileError(pattern) is { } error
            ? new FieldError("validation_invalid_regex", Inflector.Sentenize(error)) { GoText = error }
            : null;
    }

    // TextField.checkAutogeneratePattern: the pattern must generate (Go's parse error, or the generator's own for an
    // operator it doesn't support), and 10 generated values must pass the field's own value checks.
    private static FieldError? AutogenerateError(Field f)
    {
        if (f.AutogeneratePattern.Length == 0) return null;
        for (var i = 0; i < 10; i++)
        {
            string generated;
            try
            {
                generated = GoRegexp.GoRandom.StringByRegex(f.AutogeneratePattern);
            }
            catch (Exception ex) when (ex is GoRegexp.GoRegexpException or InvalidOperationException)
            {
                return new FieldError("validation_invalid_autogenerate_pattern", Inflector.Sentenize(ex.Message)) { GoText = ex.Message };
            }
            if (RecordValidation.PlainTextError(f, generated) is not null)
                return new FieldError("validation_invalid_autogenerate_pattern_value",
                    $"The provided autogenerate pattern could produce invalid field values, ex.: {Go.Quote(generated)}.");
        }
        return null;
    }

    // RelationField.checkCollectionId: a stored relation field keeps its collection; the collection must exist (found by
    // name or id, but given by its id); only a view may point at a view.
    private static FieldError? RelationCollectionError(AppState s, Field f, Collection c, Collection? original)
    {
        if (original?.Fields.FirstOrDefault(x => x.Id == f.Id && x.Type == "relation") is { } old && old.CollectionId != f.CollectionId)
            return ("validation_field_relation_change", "The relation collection cannot be changed.");
        var target = s.Collections.Find(f.CollectionId);
        if (target is null || target.Id != f.CollectionId)
            return ("validation_field_relation_missing_collection", "The relation collection doesn't exist.");
        if (!c.IsView && target.IsView)
            return ("validation_relation_field_non_view_base_collection", "Only view collections are allowed to have relations to other views.");
        return null;
    }

    // EmailField and URLField: one domain list must be empty when the other isn't, else each entry must be a domain.
    private static void DomainsError(ErrorTree e, string key, List<string> list, bool otherSet)
    {
        if (otherSet)
        {
            if (list.Count > 0) e.Add(key, ("validation_empty", "Must be blank."));
            return;
        }
        for (var i = 0; i < list.Count; i++)
            if (list[i].Length > 0 && (System.Text.Encoding.UTF8.GetByteCount(list[i]) > 255 || !Domain().IsMatch(list[i])))
                e.Child(key).Add(Index(i), ("validation_is_domain", "Must be a valid domain."));
    }
}
