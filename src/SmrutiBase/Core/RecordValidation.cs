using System.Globalization;
using System.Text.RegularExpressions;

namespace SmrutiBase;

/// <summary>
/// The field checks of a record save (PocketBase's onRecordValidate: each field's ValidateValue), run by the record
/// validate hook. One error per field: values that couldn't be set first, then each field in order.
/// </summary>
internal static class RecordValidation
{
    public const long DefaultMaxFileSize = 5 * 1024 * 1024;
    /// <summary>PocketBase's DefaultEditorFieldMaxSize (5 MB) and DefaultJSONFieldMaxSize (1 MB).</summary>
    public const long DefaultEditorMaxSize = 5 << 20, DefaultJsonMaxSize = 1 << 20;
    /// <summary>A text field's maximum length when its max is 0.</summary>
    private const int DefaultTextMax = 5000;
    /// <summary>PocketBase's defaultLowercaseRecordIdPattern: ids with it skip the extra primary key checks.</summary>
    internal const string DefaultIdPattern = "^[a-z0-9]+$";
    private static readonly string[] ForbiddenPkCharacters =
        [".", "/", "\\", "|", "\"", "'", "`", "<", ">", ":", "?", "*", "%", "$", "\0", "\t", "\n", "\r", " "];
    private static readonly string[] ReservedPks =
        ["CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
         "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"];

    public static Dictionary<string, FieldError> Validate(AppState s, Rec rec)
    {
        var errors = new Dictionary<string, FieldError>();
        if (rec.ValueErrors is { } valueErrors)
            foreach (var (name, error) in valueErrors) errors.TryAdd(name, error);
        var c = rec.Collection;
        foreach (var f in c.Columns)
            if (!errors.ContainsKey(f.Name) && FieldValueError(s, rec, f) is { } error) errors[f.Name] = error;
        return errors;
    }

    /// <summary>
    /// The checks of the fields whose value was worked out again because the row changed (<see cref="Rec.Rebase"/>).
    /// They run while the writer is held, so they don't read the database: added relations were looked up before.
    /// </summary>
    internal static Dictionary<string, FieldError> ValidateAgain(Rec rec)
    {
        var errors = new Dictionary<string, FieldError>();
        foreach (var f in rec.FieldsToCheckAgain())
            if (FieldValueError(null, rec, f) is { } error) errors[f.Name] = error;
        return errors;
    }

    /// <summary>A field's ValidateValue: what is wrong with the record's value of <paramref name="f"/>, or null.</summary>
    internal static FieldError? FieldValueError(AppState? s, Rec rec, Field f) => f.Type switch
    {
        "file" => FileError(rec, f)
            ?? (f.Required && Rec.ListValue(rec.RawGet(f.Name), f.IsMulti).Count == 0 ? new FieldError("validation_required", "Cannot be blank.") : null),
        "password" => PasswordError(rec, f),
        "autodate" => null,
        "text" => TextError(s!, rec, f),
        _ => ValueError(s, rec, f),
    };

    /// <summary>
    /// PocketBase's FileField.ValidateValue (the required check is the caller's): names must already be the record's,
    /// then the count, then each upload's size and type.
    /// </summary>
    private static FieldError? FileError(Rec rec, Field f)
    {
        List<object> value = rec.FileChanges?.TryGetValue(f.Name, out var changed) == true
            ? changed
            : [.. Rec.ListValue(rec.RawGet(f.Name), f.IsMulti)];
        var old = rec.IsNew ? [] : Rec.ListValue(rec.StoredValue(f.Name), f.IsMulti);
        var added = value.OfType<string>().Where(n => !old.Contains(n)).Select(n => CutUtf8(n, 250)).ToList();
        if (added.Count > 0)
            return new FieldError("validation_invalid_file", $"Invalid new files: [{string.Join(' ', added)}].", [new("invalidFiles", added)]);
        var maxSelect = Math.Max(f.MaxSelect, 1);
        if (value.Count > maxSelect)
            return FieldError.With("validation_too_many_files", $"The maximum allowed files is {maxSelect}.", "maxSelect", maxSelect);
        var maxSize = f.MaxSize > 0 ? f.MaxSize : DefaultMaxFileSize;
        foreach (var upload in value.OfType<PendingFile>())
        {
            if (upload.File.Size > maxSize)
            {
                var original = CutUtf8(upload.File.OriginalName, 300);
                return new FieldError("validation_file_size_limit",
                    $"Failed to upload {original} - the maximum allowed file size is {maxSize} bytes.", [new("file", original), new("maxSize", maxSize)]);
            }
            if (f.MimeTypes.Count > 0 && !f.MimeTypes.Any(t => upload.Type!.Is(t)))
                return ("validation_invalid_mime_type", $"\"{upload.Name}\" mime type must be one of: {string.Join(", ", f.MimeTypes)}.");
        }
        return null;
    }

    /// <summary>What Go's bcrypt says about a password of more than 72 bytes, which it doesn't hash.</summary>
    internal const string PasswordTooLong = "bcrypt: password length exceeds 72 bytes";

    /// <summary>Whether the field's new plain password has no hash (PasswordFieldValue.LastError): more than 72 bytes in UTF-8.</summary>
    internal static bool IsPasswordTooLong(Rec rec, Field f) =>
        rec.PlainPasswords?.GetValueOrDefault(f.Name) is { } plain && System.Text.Encoding.UTF8.GetByteCount(plain) > 72;

    /// <summary>
    /// PocketBase's PasswordField.ValidateValue: a required field needs a hash or a new password; a new password is
    /// checked for its length in characters (71 at most) and the field's pattern. The hash is made just before the write.
    /// </summary>
    private static FieldError? PasswordError(Rec rec, Field f)
    {
        var plain = rec.PlainPasswords?.GetValueOrDefault(f.Name) ?? "";
        if (plain.Length == 0)
            return f.Required && string.IsNullOrEmpty(rec.RawGet(f.Name) as string) ? AuthOptions.Required : null;
        if (IsPasswordTooLong(rec, f)) return new("validation_invalid_value", "Invalid value.") { GoText = PasswordTooLong };
        var length = plain.EnumerateRunes().Count();
        var min = (long)(f.Min ?? 0);
        var max = f.Max is > 0 ? (long)f.Max.Value : 71;
        // PocketBase writes these three without the final period its text field's errors have (GoText keeps that for
        // the request log), and its maximum as "less than".
        if (length < min) return new("validation_min_text_constraint", $"Must be at least {min} character(s).") { GoText = $"Must be at least {min} character(s)" };
        if (length > max) return new("validation_max_text_constraint", $"Must be less than {max} character(s).") { GoText = $"Must be less than {max} character(s)" };
        if (f.Pattern.Length > 0 && !GoRegexp.GoRegex.MatchString(f.Pattern, plain))
            return new("validation_invalid_format", "Invalid value format.") { GoText = "Invalid value format" };
        return null;
    }

    private static FieldError? ValueError(AppState? s, Rec rec, Field f)
    {
        var v = rec.RawGet(f.Name);
        if (f.Type == "geoPoint")
        {
            var (lon, lat) = GeoPoint.Read(v);
            if (lon == 0 && lat == 0) return f.Required ? ("validation_required", "Cannot be blank.") : null;
            if (lat is < -90 or > 90) return ("validation_invalid_latitude", "Latitude must be between -90 and 90 degrees.");
            if (lon is < -180 or > 180) return ("validation_invalid_longitude", "Longitude must be between -180 and 180 degrees.");
            return null;
        }
        // NumberField.ValidateValue checks this before anything else
        if (f.Type == "number" && !double.IsFinite(RecordsApi.ToDouble(v)))
            return ("validation_not_a_number", "The submitted number is not properly formatted.");
        var empty = v is null or "" || (v is "[]" && f.IsMulti) || (f.Type == "number" && RecordsApi.ToDouble(v) == 0) || (f.Type == "bool" && v is 0L);
        if (f.Required && empty) return ("validation_required", "Cannot be blank.");
        if (empty) return null;
        switch (f.Type)
        {
            case "editor":
                // EditorField.ValidateValue: the size in bytes
                var maxContent = f.MaxSize > 0 ? f.MaxSize : DefaultEditorMaxSize;
                if (System.Text.Encoding.UTF8.GetByteCount((string)v!) > maxContent)
                    return FieldError.With("validation_content_size_limit", $"The maximum allowed content size is {maxContent} bytes.", "maxSize", maxContent);
                return null;
            case "json":
                // JSONField.ValidateValue: the size of the stored JSON in bytes
                var maxJson = f.MaxSize > 0 ? f.MaxSize : DefaultJsonMaxSize;
                if (v is string raw && System.Text.Encoding.UTF8.GetByteCount(raw) > maxJson)
                    return FieldError.With("validation_json_size_limit", $"The maximum allowed JSON size is {maxJson} bytes.", "maxSize", maxJson);
                // text is made JSON when it is set; only bytes and a JSONRaw are taken as they are
                return v is string json && !Json.IsValid(json) ? ("validation_invalid_json", "Must be a valid json value.") : null;
            case "date":
                // DateField.ValidateValue: ozzo-validation's Min and Max on the times
                var date = GoDate.ParseDateTime(v);
                if (!f.DateMin.IsZero && date.CompareTo(f.DateMin) < 0)
                    return DateLimitError("validation_min_greater_equal_than_required", "Must be no less than", f.DateMin);
                if (!f.DateMax.IsZero && date.CompareTo(f.DateMax) > 0)
                    return DateLimitError("validation_max_less_equal_than_required", "Must be no greater than", f.DateMax);
                return null;
            case "number":
                var n = RecordsApi.ToDouble(v);
                if (f.OnlyInt && n != GoCast.Truncate(n)) return ("validation_only_int_constraint", "Decimal numbers are not allowed.");
                if (f.Min is { } nmin && n < nmin) return FieldError.With("validation_min_number_constraint", $"Must be greater or equal than {GoFloat.G(nmin)}.", "min", nmin);
                if (f.Max is { } nmax && n > nmax) return FieldError.With("validation_max_number_constraint", $"Must be less or equal than {GoFloat.G(nmax)}.", "max", nmax);
                return null;
            case "email":
                // EmailField.ValidateValue: is.EmailFormat, then the domain after the last "@", compared exactly
                var email = (string)v!;
                if (!Validators.IsEmailFormat(email)) return ("validation_is_email", "Must be a valid email address.");
                var domain = email[(email.LastIndexOf('@') + 1)..];
                if ((f.OnlyDomains.Count > 0 && !f.OnlyDomains.Contains(domain, StringComparer.Ordinal)) || f.ExceptDomains.Contains(domain, StringComparer.Ordinal))
                    return ("validation_email_domain_not_allowed", "Email domain is not allowed.");
                return null;
            case "url":
                // URLField.ValidateValue: is.URL, then url.Parse's host (with its port), compared exactly
                var url = (string)v!;
                if (!Validators.IsUrl(url)) return ("validation_invalid_url", "Must be a valid url.");
                var host = Validators.GoUrlParseHost(url);
                if ((f.OnlyDomains.Count > 0 && !f.OnlyDomains.Contains(host, StringComparer.Ordinal)) || f.ExceptDomains.Contains(host, StringComparer.Ordinal))
                    return ("validation_url_domain_not_allowed", "Url domain is not allowed.");
                return null;
            case "select":
                var picked = Rec.ListValue(v, f.IsMulti);
                // max(f.MaxSelect, 1), as PocketBase's select and relation checks
                if (picked.Count > Math.Max(f.MaxSelect, 1))
                    return FieldError.With("validation_too_many_values", $"Select no more than {Math.Max(f.MaxSelect, 1)}.", "maxSelect", Math.Max(f.MaxSelect, 1));
                // Go's text ("Invalid value " + value); the answer makes it a sentence, which trims it
                if (picked.FirstOrDefault(x => !f.Values.Contains(x)) is { } bad)
                    return new FieldError("validation_invalid_value", "Invalid value " + bad, [new("value", bad)]) { GoText = "Invalid value " + bad };
                return null;
            case "relation":
                var ids = Rec.ListValue(v, f.IsMulti).Distinct().ToList();
                if (ids.Count > Math.Max(f.MaxSelect, 1)) return FieldError.With("validation_too_many_values", $"Select no more than {Math.Max(f.MaxSelect, 1)}.", "maxSelect", Math.Max(f.MaxSelect, 1));
                if (ids.Count < f.MinSelect) return FieldError.With("validation_not_enough_values", $"Select at least {f.MinSelect}.", "minSelect", f.MinSelect);
                if (s is null) return null; // ValidateAgain
                var target = s.Collections.Find(f.CollectionId);
                if (target is null || s.Records.CountIds(target, ids) != ids.Count)
                    return ("validation_missing_rel_records", "Failed to find all relation records with the provided ids.");
                return null;
        }
        return null;
    }

    private static string Num(double d) => d.ToString(CultureInfo.InvariantCulture);

    /// <summary>ozzo-validation's Min/Max error for a time: Go's Time.String() in the message, its JSON in the params.</summary>
    private static FieldError DateLimitError(string code, string text, GoInstant threshold) =>
        new(code, $"{text} {GoDate.GoString(threshold)}.", [new("threshold", GoDate.Rfc3339Nano(threshold))]);

    /// <summary>
    /// PocketBase's TextField.ValidateValue: a primary key can't change (an existing id isn't checked again), a new one
    /// with a pattern other than the default must not exist in any letter case; then ValidatePlainValue.
    /// </summary>
    private static FieldError? TextError(AppState s, Rec rec, Field f)
    {
        var value = rec.RawGet(f.Name) as string ?? "";
        if (f.PrimaryKey)
        {
            if (!rec.IsNew)
            {
                var old = rec.StoredValue(f.Name) as string ?? "";
                if (old != value) return ("validation_pk_change", "The record primary key cannot be changed.");
                if (old.Length > 0) return null;
            }
            else if (f.Pattern != DefaultIdPattern && s.Records.IdExistsIgnoringCase(rec.Collection, value))
                return ("validation_pk_invalid", "The record primary key is invalid or already exists.");
        }
        return PlainTextError(f, value);
    }

    /// <summary>PocketBase's TextField.ValidatePlainValue (also used to check what an autogenerate pattern makes).</summary>
    internal static FieldError? PlainTextError(Field f, string value)
    {
        if ((f.Required || f.PrimaryKey) && value.Length == 0) return ("validation_required", "Cannot be blank.");
        if (value.Length == 0) return null;
        var length = value.EnumerateRunes().Count();
        if (f.Min is double min && min > 0 && length < min)
            return FieldError.With("validation_min_text_constraint", $"Must be at least {Num(min)} character(s).", "min", (long)min);
        var max = f.Max is double m && m != 0 ? m : DefaultTextMax;
        if (max > 0 && length > max)
            return FieldError.With("validation_max_text_constraint", $"Must be no more than {Num(max)} character(s).", "max", (long)max);
        if (f.Pattern.Length > 0 && !GoRegexp.GoRegex.MatchString(f.Pattern, value))
            return ("validation_invalid_format", "Invalid value format.");
        if (f.PrimaryKey && f.Pattern != DefaultIdPattern)
        {
            foreach (var ch in ForbiddenPkCharacters)
                if (value.Contains(ch, StringComparison.Ordinal))
                    return new FieldError("validation_forbidden_pk_character", $"'{ch}' is not a valid primary key character.", [new("ch", ch)]);
            if (length <= 4)
                foreach (var reserved in ReservedPks)
                    if (value.Equals(reserved, StringComparison.OrdinalIgnoreCase))
                        return new FieldError("validation_reserved_pk", $"The primary key '{reserved}' is reserved and cannot be used.", [new("reserved", reserved)]);
        }
        return null;
    }

    /// <summary>The first <paramref name="max"/> UTF-8 bytes, as Go slices a string.</summary>
    public static string CutUtf8(string s, int max)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(s);
        return bytes.Length <= max ? s : System.Text.Encoding.UTF8.GetString(bytes, 0, max);
    }
}
