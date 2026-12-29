using System.Text.Json;
using Microsoft.Extensions.Primitives;
using SmrutiBase.MimeTypes;

namespace SmrutiBase;

/// <summary>
/// A record's values as PocketBase's core.Record has them for a program: <see cref="Set"/> runs the field's setter (the
/// value normalised for the field type, and the modifiers such as "views+" or "tags-"), <see cref="Get"/> gives the typed
/// value, and the getters convert as Go's spf13/cast does. Inside, the record keeps its stored values (<see cref="RawGet"/>).
/// </summary>
public sealed partial class Rec
{
    // Bcrypt hashes worked out for a pending plain password (Get("password:hash"), ValidatePassword), reused by the write.
    private Dictionary<string, (string Plain, string Hash)>? _hashes;

    /// <summary>
    /// The value of a field or a custom key, as PocketBase's Record.Get gives it: a string for text, email, url, editor,
    /// password (the plain password set since the record was loaded, "" otherwise; "name:hash" gives the hash), and a single
    /// select, relation or file; a <see cref="double"/> for number; a <see cref="bool"/> for bool; the date text
    /// ("2006-01-02 15:04:05.000Z", or "") for date and autodate; a <see cref="List{T}"/> of strings for a multiple select,
    /// relation or file; the raw JSON text (null when empty) for json; a <see cref="GeoPoint"/> for geoPoint.
    /// "name:unsaved" on a file field gives its new uploads; "expand" gives the expanded relations.
    /// </summary>
    public object? Get(string key) => GoGet(key) switch
    {
        GoInstant t => GoDate.Format(t),
        GoJsonRaw j => string.IsNullOrEmpty(j.Raw) ? null : j.Raw,
        var v => v,
    };

    /// <summary>
    /// Sets a field (PocketBase's Record.Set): the value is normalised for the field's type (text: any value as text;
    /// number: as a number, with "name+" and "name-" adding and subtracting; bool; date: a <see cref="DateTime"/> or a date
    /// text; select, relation and file: one value or a list, with "+name", "name+" and "name-" to prepend, append and
    /// remove; json: any value; password: the plain password; text "name:autogenerate": the value plus a generated part).
    /// An autodate field can't be set. A key that isn't a field is kept as custom data.
    /// </summary>
    public void Set(string key, object? value)
    {
        if (key == "expand")
        {
            SetExpand(value);
            return;
        }
        if (!SetIfFieldExists(key, value)) RawSet(key, value);
    }

    /// <summary>Sets every key and value (PocketBase's Record.Load).</summary>
    public void Load(IEnumerable<KeyValuePair<string, object?>> data)
    {
        foreach (var (key, value) in data) Set(key, value);
    }

    /// <summary>Like <see cref="Set"/>, but only for a field name or a field modifier; returns whether the key was one (PocketBase's SetIfFieldExists).</summary>
    public bool SetIfFieldExists(string key, object? value)
    {
        if (FieldForKey(key) is not { } f) return false;
        SetField(f, key, value);
        return true;
    }

    /// <summary>The value as a bool (cast.ToBool of <see cref="Get"/>).</summary>
    public bool GetBool(string key) => GoCast.ToBool(GoGet(key));

    /// <summary>The value as text (cast.ToString of <see cref="Get"/>; a json field gives its JSON, "null" when empty).</summary>
    public string GetString(string key) => GoCast.ToString(GoGet(key));

    /// <summary>The value as an integer (cast.ToInt: decimals are cut off, numeric text is read).</summary>
    public int GetInt(string key) => unchecked((int)GoCast.ToInt64(GoGet(key)));

    /// <summary>The value as a 64-bit integer (cast.ToInt64).</summary>
    public long GetInt64(string key) => GoCast.ToInt64(GoGet(key));

    /// <summary>The value as a number (cast.ToFloat64).</summary>
    public double GetFloat(string key) => GoCast.ToFloat64(GoGet(key));

    /// <summary>The value as a UTC date (types.ParseDateTime); <see cref="DateTime.MinValue"/> when it is empty or can't be read.</summary>
    public DateTime GetDateTime(string key) => GoDate.ParseDateTime(GoGet(key)).ToDateTime();

    /// <summary>The value as a point (GeoPoint.Scan); 0,0 when it can't be read.</summary>
    public GeoPoint GetGeoPoint(string key) => GoGet(key) switch
    {
        GeoPoint p => p,
        null => default,
        var v => GeoPoint.FromStored(PrepareGeoPoint(v)),
    };

    /// <summary>The value as a list of non-empty, unique strings (list.ToUniqueStringSlice).</summary>
    public List<string> GetStringSlice(string key) => GoCast.ToUniqueStringSlice(GoGet(key));

    /// <summary>The files set on a file field and not stored yet (PocketBase's GetUnsavedFiles).</summary>
    public List<FileUpload> GetUnsavedFiles(string key) =>
        GoGet(key.EndsWith(":unsaved", StringComparison.Ordinal) ? key : key + ":unsaved") as List<FileUpload> ?? [];

    // ---- auth records (PocketBase's record_model_auth.go) ----

    /// <summary>The auth record's email.</summary>
    public string Email() => GetString("email");

    /// <summary>Sets the auth record's email.</summary>
    public void SetEmail(string email) => Set("email", email);

    /// <summary>Whether the email is shown to other users.</summary>
    public bool EmailVisibility() => GetBool("emailVisibility");

    /// <summary>Sets whether the email is shown to other users.</summary>
    public void SetEmailVisibility(bool visible) => Set("emailVisibility", visible);

    /// <summary>Whether the auth record is verified.</summary>
    public bool Verified() => GetBool("verified");

    /// <summary>Sets whether the auth record is verified.</summary>
    public void SetVerified(bool verified) => Set("verified", verified);

    /// <summary>The auth record's token key (part of every token's signing secret).</summary>
    public string TokenKey() => GetString("tokenKey");

    /// <summary>Sets the auth record's token key.</summary>
    public void SetTokenKey(string key) => Set("tokenKey", key);

    /// <summary>Gives the auth record a new random token key, which ends every session signed with the old one.</summary>
    public void RefreshTokenKey() => Set("tokenKey:autogenerate", "");

    /// <summary>Sets the auth record's password (hashed with bcrypt when the record is saved).</summary>
    public void SetPassword(string password) => Set("password", password);

    /// <summary>
    /// A non-refreshable auth token for this auth record (PocketBase's <c>NewStaticAuthToken</c>); a zero or negative
    /// <paramref name="duration"/> means the collection's auth token duration.
    /// </summary>
    public string NewStaticAuthToken(TimeSpan duration)
    {
        if (!Collection.IsAuth) throw new InvalidOperationException("not an auth collection record");
        return Jwt.CreateStatic(Collection, this, (long)duration.TotalSeconds);
    }

    /// <summary>Sets a random 30-character password and a new token key, and returns the password (PocketBase's SetRandomPassword).</summary>
    public string SetRandomPassword()
    {
        var pass = Ids.NewSecret(30);
        Set("password", pass);
        RefreshTokenKey();
        // PocketBase clears the plain text and keeps the hash: the save stores it without a length check.
        if (Collection.GetField("password") is { Type: "password" } f)
        {
            var hash = PasswordHash(f);
            PlainPasswords?.Remove(f.Name);
            _hashes?.Remove(f.Name);
            RawSet(f.Name, hash);
        }
        return pass;
    }

    /// <summary>Whether <paramref name="password"/> matches the auth record's password (the one set since it was loaded, or the stored one).</summary>
    public bool ValidatePassword(string password)
    {
        if (Collection.GetField("password") is not { Type: "password" } f) return false;
        var hash = PasswordHash(f);
        return hash.Length > 0 && Jwt.CheckPassword(password, hash);
    }

    /// <summary>Whether this is a superuser (a record of the _superusers collection).</summary>
    public bool IsSuperuser() => Collection.Name == Collection.SuperusersName;

    // ---- the raw values a script reads and sets (PocketBase's GetRaw, SetRaw and their relatives) ----

    // Values set with SetRaw as they were given, until the field is set again.
    private Dictionary<string, object?>? _raw;

    /// <summary>
    /// PocketBase's GetRaw: the value as the record holds it, without a field's getter: what <see cref="SetRaw"/> was
    /// given, a password's parts, else the typed value.
    /// </summary>
    internal object? GetRaw(string key)
    {
        if (key == "id") return Id;
        if (_raw is not null && _raw.TryGetValue(key, out var set)) return set;
        if (!Collection.ColumnIndex.TryGetValue(key, out var i)) return Custom?.GetValueOrDefault(key);
        if (Collection.Columns[i] is { Type: "password" } f)
            return new Dictionary<string, object?>(StringComparer.Ordinal) { ["lastError"] = null, ["hash"] = PasswordHash(f), ["plain"] = PlainPasswords?.GetValueOrDefault(f.Name) ?? "" };
        return GoGet(key);
    }

    /// <summary>
    /// PocketBase's SetRaw: the value without a field's setter, so a script can set an autodate field too. The record
    /// stores it as the field prepares values.
    /// </summary>
    internal void SetRaw(string key, object? value)
    {
        if (!Collection.ColumnIndex.TryGetValue(key, out var i))
        {
            RawSet(key, value);
            return;
        }
        var f = Collection.Columns[i];
        if (f.Type == "autodate") RawSet(key, GoDate.Format(GoDate.ParseDateTime(value)));
        else SetField(f, key, value);
        (_raw ??= new(StringComparer.Ordinal))[key] = value;
    }

    /// <summary>
    /// PocketBase's ReplaceModifiers: the data with each field modifier ("n+", "tags-") replaced by the value the field
    /// would get, worked out on a copy; empty data comes back as it is.
    /// </summary>
    internal Dictionary<string, object?> ReplaceModifiers(Dictionary<string, object?> data)
    {
        if (data.Count == 0) return data;
        var result = new Dictionary<string, object?>(data, StringComparer.Ordinal);
        var copy = Fresh();
        // shortest first, so a field's own value is set before its modifiers
        foreach (var key in data.Keys.OrderBy(k => k.Length))
        {
            if (copy.FieldForKey(key) is not { } f) continue;
            result.Remove(key);
            copy.SetField(f, key, data[key]);
            result[f.Name] = copy.GoGet(f.Name);
        }
        return result;
    }

    /// <summary>PocketBase's PostScan: the record counts as read from the database with its current values.</summary>
    internal void PostScan()
    {
        if (Id.Length == 0) throw new DbxError("missing record primary key");
        _original = null;
        _saved = null;
        StopTracking();
        MarkAsNotNew();
    }

    // ---- internals ----

    /// <summary>The value as Go has it, for the getters (<see cref="GoInstant"/> for dates, <see cref="GoJsonRaw"/> for json).</summary>
    internal object? GoGet(string key)
    {
        if (key == "expand") return Expand is null ? new Dictionary<string, object>(StringComparer.Ordinal) : new Dictionary<string, object>(Expand, StringComparer.Ordinal);
        foreach (var f in Collection.Columns)
        {
            if (f.Type == "password")
            {
                if (key == f.Name) return PlainPasswords?.GetValueOrDefault(f.Name) ?? "";
                if (IsSuffixed(key, f.Name, ":hash")) return PasswordHash(f);
            }
            else if (f.Type == "file")
            {
                if (IsSuffixed(key, f.Name, ":unsaved") || IsSuffixed(key, f.Name, ":uploaded"))
                    return FileChanges?.GetValueOrDefault(f.Name) is { } changes ? [.. changes.OfType<PendingFile>().Select(p => p.File)] : new List<FileUpload>();
                // with uploads set, the value holds both kept names and the new files, as PocketBase's raw value does
                if (key == f.Name && FileChanges?.GetValueOrDefault(f.Name) is { } items)
                {
                    var mixed = items.Select(x => x is PendingFile p ? p.File : x).ToList();
                    return f.IsMulti ? mixed : mixed.Count > 0 ? mixed[^1] : "";
                }
            }
        }
        if (!Collection.ColumnIndex.TryGetValue(key, out var i)) return Custom is not null && Custom.TryGetValue(key, out var custom) ? custom : null;
        var field = Collection.Columns[i];
        var raw = Values[i];
        return field.Type switch
        {
            "number" => raw switch { double d => d, long l => (double)l, _ => GoCast.ToFloat64(raw) },
            "bool" => raw switch { long l => l != 0, bool b => b, _ => GoCast.ToBool(raw) },
            "date" => InPlace(key, raw as string ?? ""),
            "autodate" => GoDate.ParseDateTime(raw as string ?? ""),
            "json" => new GoJsonRaw(raw as string),
            "geoPoint" => GeoPoint.FromStored(raw),
            _ when field.IsMulti => ListValue(raw, true),
            _ => raw as string ?? GoCast.ToString(raw),
        };
    }

    // The bcrypt hash of the pending plain password, or the stored hash (PasswordFieldValue.Hash).
    internal string PasswordHash(Field f)
    {
        if (PlainPasswords?.GetValueOrDefault(f.Name) is not { Length: > 0 } plain) return RawGet(f.Name) as string ?? "";
        if (_hashes?.GetValueOrDefault(f.Name) is { } cached && cached.Plain == plain) return cached.Hash;
        if (System.Text.Encoding.UTF8.GetByteCount(plain) > 72) return ""; // Go's bcrypt refuses it (ErrPasswordTooLong)
        var hash = Jwt.HashPassword(plain, f.Cost);
        (_hashes ??= new(StringComparer.Ordinal))[f.Name] = (plain, hash);
        return hash;
    }

    /// <summary>Forgets the plain passwords and their hashes once they are stored.</summary>
    internal void ForgetPlainPasswords()
    {
        PlainPasswords = null;
        _hashes = null;
    }

    /// <summary>The hash already made for this plain password by <see cref="Get"/> or <see cref="ValidatePassword"/>, if any.</summary>
    internal string? CachedHash(string field, string plain) =>
        _hashes?.GetValueOrDefault(field) is { } cached && cached.Plain == plain ? cached.Hash : null;

    // SetExpand(cast.ToStringMap(value)): a map (or a JSON object text) becomes the expand data; anything else empties it.
    private void SetExpand(object? value)
    {
        var expand = new Dictionary<string, object>(StringComparer.Ordinal);
        var map = GoCast.Plain(value is string s ? ParseJsonObject(s) : value) as System.Collections.IDictionary;
        if (map is not null)
            foreach (System.Collections.DictionaryEntry entry in map)
                expand[GoCast.ToString(entry.Key)] = entry.Value!; // null stays: the JSON shows it
        Expand = expand;

        static object? ParseJsonObject(string text)
        {
            try
            {
                using var doc = Json.Parse(text);
                return doc.RootElement.ValueKind == JsonValueKind.Object ? GoCast.Plain(doc.RootElement) : null;
            }
            catch (JsonException)
            {
                return null;
            }
        }
    }

    /// <summary>
    /// The field whose name or modifier <paramref name="key"/> is ("tags", "tags+", "+tags", "count-", "code:autogenerate"),
    /// or null. Field names are word characters only, so a key names at most one field.
    /// </summary>
    internal Field? FieldForKey(string key)
    {
        var index = Collection.ColumnIndex;
        if (index.TryGetValue(key, out var i)) return Collection.Columns[i];
        var name = key.Length > 1 && key[0] == '+' ? key[1..]
            : key.Length > 1 && key[^1] is '+' or '-' ? key[..^1]
            : key.EndsWith(Autogenerate, StringComparison.Ordinal) ? key[..^Autogenerate.Length]
            : null;
        return name is not null && index.TryGetValue(name, out i) && FindSetter(Collection.Columns[i], key) is not null ? Collection.Columns[i] : null;
    }

    // The time zone a date was set with, until the record is read again: PocketBase's DateTime keeps it, and the column holds UTC.
    // With the text it belongs to, because library code can set another one.
    private Dictionary<string, (string Text, GoLocation Place)>? _places;

    private GoInstant InPlace(string name, string text)
    {
        var t = GoDate.ParseDateTime(text);
        return _places is not null && _places.TryGetValue(name, out var set) && set.Text == text ? t with { Location = set.Place } : t;
    }

    private void SetDate(Field f, object? value)
    {
        var t = GoDate.ParseWithPlace(value);
        var text = GoDate.Format(t);
        if (t.Location is { } place) (_places ??= new(StringComparer.Ordinal))[f.Name] = (text, place);
        else _places?.Remove(f.Name);
        RawSet(f.Name, text);
    }

    /// <summary>Runs the setter of field <paramref name="f"/> for <paramref name="key"/> (its name or one of its modifiers).</summary>
    internal void SetField(Field f, string key, object? value)
    {
        if (f.Type == "date") SetDate(f, value);
        else if (FindSetter(f, key) is not { } setter) RawSet(f.Name, PrepareValue(f, value));
        else if (key.Length == f.Name.Length || f.Type == "text") setter(value);
        else Modify(Collection.ColumnIndex[f.Name], key, value, setter);
    }

    private const string Autogenerate = ":autogenerate";

    // key == name + suffix and key == "+" + name, without building the strings
    private static bool IsSuffixed(string key, string name, string suffix) =>
        key.Length == name.Length + suffix.Length && key.StartsWith(name, StringComparison.Ordinal) && key.EndsWith(suffix, StringComparison.Ordinal);

    private static bool IsPrepend(string key, string name) => key.Length == name.Length + 1 && key[0] == '+' && key.AsSpan(1).SequenceEqual(name);

    // The field's FindSetter: the setter for a key that is the field's name or one of its modifiers, or null.
    private Action<object?>? FindSetter(Field f, string key)
    {
        switch (f.Type)
        {
            case "text":
                if (key == f.Name) return v => RawSet(f.Name, GoCast.ToString(v));
                if (IsSuffixed(key, f.Name, Autogenerate))
                    return v => RawSet(f.Name, GoCast.ToString(v) + (f.AutogeneratePattern.Length > 0 ? GoRegexp.GoRandom.TryStringByRegex(f.AutogeneratePattern) : ""));
                return null;
            case "number":
                if (key == f.Name) return v => RawSet(f.Name, GoCast.ToFloat64(v));
                if (IsSuffixed(key, f.Name, "+")) return v => RawSet(f.Name, GoCast.ToFloat64(RawGet(f.Name)) + GoCast.ToFloat64(v));
                if (IsSuffixed(key, f.Name, "-")) return v => RawSet(f.Name, GoCast.ToFloat64(RawGet(f.Name)) - GoCast.ToFloat64(v));
                return null;
            case "autodate":
                return key == f.Name ? _ => { } : null; // can't be set with Set
            case "password":
                return key == f.Name ? v => SetPasswordValue(f, GoCast.ToString(v)) : null;
            case "select" or "relation":
                if (key == f.Name) return v => SetList(f, GoCast.ToUniqueStringSlice(v));
                if (IsPrepend(key, f.Name)) return v => SetList(f, [.. GoCast.ToUniqueStringSlice(v), .. CurrentList(f)]);
                if (IsSuffixed(key, f.Name, "+")) return v => SetList(f, [.. CurrentList(f), .. GoCast.ToUniqueStringSlice(v)]);
                if (IsSuffixed(key, f.Name, "-"))
                    return v =>
                    {
                        var drop = GoCast.ToUniqueStringSlice(v);
                        SetList(f, [.. CurrentList(f).Where(x => !drop.Contains(x))]);
                    };
                return null;
            case "file":
                if (key == f.Name) return v => SetFiles(f, FileItems(f, v));
                if (IsPrepend(key, f.Name)) return v => SetFiles(f, [.. FileItems(f, v), .. CurrentFiles(f)]);
                if (IsSuffixed(key, f.Name, "+")) return v => SetFiles(f, [.. CurrentFiles(f), .. FileItems(f, v)]);
                if (IsSuffixed(key, f.Name, "-"))
                    return v =>
                    {
                        var drop = FileItems(f, v).Select(FileName).ToHashSet(StringComparer.Ordinal);
                        SetFiles(f, [.. CurrentFiles(f).Where(x => !drop.Contains(FileName(x)))]);
                    };
                return null;
        }
        return null;
    }

    // The field's PrepareValue, as the stored value.
    private static object? PrepareValue(Field f, object? value) => f.Type switch
    {
        "number" => GoCast.ToFloat64(value),
        "bool" => GoCast.ToBool(value) ? 1L : 0L,
        "json" => PrepareJson(value),
        "geoPoint" => PrepareGeoPoint(value),
        _ => GoCast.ToString(value), // text, email, url, editor
    };

    // JSONField.PrepareValue: a string is normalised (valid JSON stays, other text becomes a JSON string), anything else
    // is written as JSON (json v2, map keys sorted). Null, and a value that can't be written, leave the field empty.
    private static string? PrepareJson(object? value)
    {
        value = GoCast.Plain(value);
        return value switch
        {
            string s => JsonFieldValue(s),
            GoJsonRaw j => string.IsNullOrEmpty(j.Raw) ? null : j.Raw,
            byte[] b => b.Length == 0 ? null : GoUtf8.Decode(b),
            null => null,
            _ => GoJsonWriter.TryMarshal(value),
        };
    }

    // GeoPoint.Scan as PrepareValue uses it (errors ignored): a point, JSON text, or any value written as JSON first.
    private static string PrepareGeoPoint(object? value)
    {
        value = GoCast.Plain(value);
        switch (value)
        {
            case null: return GeoPoint.ZeroText;
            case GeoPoint p: return p.ToString();
            case GoJsonRaw j: value = j.Raw ?? ""; break;
            case byte[] b: value = GoUtf8.Decode(b); break;
        }
        var text = value as string ?? GoJsonWriter.TryMarshal(value);
        if (string.IsNullOrEmpty(text)) return GeoPoint.ZeroText;
        try
        {
            using var doc = Json.Parse(text);
            return GeoPoint.ScanObject(doc.RootElement); // json.Unmarshal into the point: anything but an object leaves 0,0
        }
        catch (JsonException)
        {
            return GeoPoint.ZeroText;
        }
    }

    // PasswordField's setter: a new plain password (hashed at the save); an empty one clears the hash.
    private void SetPasswordValue(Field f, string plain)
    {
        _hashes?.Remove(f.Name);
        if (plain.Length == 0)
        {
            PlainPasswords?.Remove(f.Name);
            RawSet(f.Name, "");
            return;
        }
        SetPassword(f.Name, plain);
    }

    private List<string> CurrentList(Field f) => GoCast.ToUniqueStringSlice(RawGet(f.Name));

    // SelectField/RelationField normalizeValue: a list for a multiple field, else the last value (or "").
    private void SetList(Field f, List<string> values)
    {
        var unique = GoCast.ToUniqueStringSlice(values);
        RawSet(f.Name, f.IsMulti ? JsonList(unique) : unique.Count > 0 ? unique[^1] : "");
    }

    internal static string JsonList(IEnumerable<string> items) => Json.Write(w =>
    {
        w.WriteStartArray();
        foreach (var i in items) w.WriteStringValue(i);
        w.WriteEndArray();
    });

    // The file field's current items: kept names and pending uploads.
    private List<object> CurrentFiles(Field f) =>
        FileChanges?.GetValueOrDefault(f.Name) is { } changes ? [.. changes] : [.. ListValue(RawGet(f.Name), f.IsMulti)];

    // FileField.toSliceValue: names and uploads, unique by name.
    private static List<object> FileItems(Field f, object? value)
    {
        var items = new List<object>();
        Collect(value);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        return [.. items.Where(x => seen.Add(FileName(x)))];

        void Collect(object? v)
        {
            switch (v)
            {
                case null: return;
                case FileUpload u: items.Add(u.ToPending(f)); return;
                case PendingFile p: items.Add(p); return;
                case IEnumerable<FileUpload> uploads:
                    foreach (var u in uploads) items.Add(u.ToPending(f));
                    return;
                case string or IEnumerable<string>:
                    items.AddRange(GoCast.ToUniqueStringSlice(v));
                    return;
                case System.Collections.IEnumerable list and not System.Collections.IDictionary:
                    foreach (var item in list)
                    {
                        // a []any item counts only when it gives exactly one file or name
                        var before = items.Count;
                        Collect(item);
                        if (items.Count - before != 1) items.RemoveRange(before, items.Count - before);
                    }
                    return;
                default:
                    items.AddRange(GoCast.ToUniqueStringSlice(v));
                    return;
            }
        }
    }

    private static string FileName(object item) => item switch { string s => s, PendingFile p => p.Name, _ => "" };

    // FileField.normalizeValue: a multiple field keeps the list, a single one its last item.
    private void SetFiles(Field f, List<object> items)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        items = [.. items.Where(x => seen.Add(FileName(x)))];
        if (!f.IsMulti && items.Count > 1) items = [items[^1]];
        var names = items.Select(FileName).ToList();
        RawSet(f.Name, f.IsMulti ? JsonList(names) : names.FirstOrDefault() ?? "");
        (FileChanges ??= new(StringComparer.Ordinal))[f.Name] = items;
    }
}

/// <summary>
/// A file for a record's file field (PocketBase's filesystem.File): set it with
/// <c>record.Set("documents+", FileUpload.FromBytes(data, "report.pdf"))</c>; it is stored when the record is saved.
/// <see cref="Name"/> is the stored name, made from the original name as PocketBase makes it (snake_case, a random part,
/// the extension). The bytes are read from where the file was made from (memory, a path, an upload) when it is stored.
/// </summary>
public sealed class FileUpload
{
    internal FileUpload(FileReader reader, string name, string originalName, long size)
    {
        Reader = reader;
        Name = name;
        OriginalName = originalName;
        Size = size;
    }

    /// <summary>Where the bytes are read from.</summary>
    internal FileReader Reader { get; set; }

    // The detected type, once a field with allowed types has checked it.
    private MimeType? _type;

    /// <summary>The stored name.</summary>
    public string Name { get; set; }

    /// <summary>The name it was made with.</summary>
    public string OriginalName { get; set; }

    /// <summary>The size in bytes.</summary>
    public long Size { get; set; }

    /// <summary>A file holding <paramref name="data"/> (PocketBase's NewFileFromBytes); empty data is refused.</summary>
    public static FileUpload FromBytes(byte[] data, string name)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (data.Length == 0) throw new ArgumentException("cannot create an empty file", nameof(data));
        return FromBytesGo(data, name);
    }

    /// <summary>NewFileFromBytes with Go's error (for the JS binding).</summary>
    internal static FileUpload FromBytesGo(byte[] data, string name)
    {
        if (data.Length == 0) throw new GoHttp.GoNetError("cannot create an empty file");
        var reader = new BytesFileReader(data);
        return new FileUpload(reader, Filesystem.NormalizeNameAsync(reader, name).GetAwaiter().GetResult(), name, data.Length);
    }

    /// <summary>A file read from <paramref name="path"/> when the record is saved (PocketBase's NewFileFromPath).</summary>
    public static FileUpload FromPath(string path)
    {
        try
        {
            return FromPathGo(path);
        }
        catch (GoHttp.GoNetError e) when (GoOs.IsNotExist(e))
        {
            throw new FileNotFoundException(e.Message, path);
        }
        catch (GoHttp.GoNetError e)
        {
            throw new IOException(e.Message, e);
        }
    }

    /// <summary>NewFileFromPath with Go's errors (os.Stat's).</summary>
    internal static FileUpload FromPathGo(string path)
    {
        var info = GoOs.Stat(path);
        var reader = new PathFileReader(path);
        return new FileUpload(reader, Filesystem.NormalizeNameAsync(reader, info.Name).GetAwaiter().GetResult(), info.Name, info.Size);
    }

    /// <summary>NewFileFromMultipart: an uploaded file (or a header a script made).</summary>
    internal static FileUpload FromMultipart(GoFileHeader header, string? name = null)
    {
        var reader = new MultipartFileReader(header);
        return new FileUpload(reader, name ?? Filesystem.NormalizeNameAsync(reader, header.Filename).GetAwaiter().GetResult(), header.Filename, header.Size);
    }

    /// <summary>A request's upload with its stored name and detected type (the records API's own path).</summary>
    internal static FileUpload FromForm(IFormFile file, string name, MimeType? type) =>
        new(new MultipartFileReader(new GoFileHeader(file, FileStorage.OriginalName(file), file.Length)), name, FileStorage.OriginalName(file), file.Length)
        {
            _type = type,
        };

    /// <summary>The detected type of the bytes (read once).</summary>
    internal MimeType DetectType()
    {
        if (_type is not null) return _type;
        using var r = Reader.Open();
        var head = new byte[MimeDetector.ReadLimit];
        return _type = MimeDetector.Detect(head.AsSpan(0, r.ReadAtLeast(head, head.Length, throwOnEndOfStream: false)));
    }

    // As a field's new upload: the type is detected now when the field checks types.
    internal PendingFile ToPending(Field f)
    {
        if (f.MimeTypes.Count > 0) DetectType();
        return new PendingFile(this, _type);
    }
}
