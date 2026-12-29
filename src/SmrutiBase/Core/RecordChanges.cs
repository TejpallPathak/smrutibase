namespace SmrutiBase;

// What was set on a record since it was read from its table, so that two updates at the same time don't undo each other
// (TASKS C7). PocketBase writes every column back, so an update that started a moment earlier puts back the old value of
// a field it never touched, and of two "count+" updates that read the same value one is lost. Here an update writes the
// fields that were set, and a modifier's change is applied again when the stored value has moved
// (RecordStore.UpdateAsync). A record that wasn't read whole from its table (a new one, one a script made or read with
// its own query) isn't tracked: a save writes every column, as PocketBase does.
public sealed partial class Rec
{
    private bool _tracked;
    // A bit for each column that was set; null when none was.
    private ulong[]? _set;
    // The columns changed only with modifiers, with those modifiers in order: they can be applied to another value.
    private Dictionary<int, List<(string Key, object? Value)>>? _steps;

    /// <summary>Whether the values were the stored row's when the record was read or last saved.</summary>
    internal bool IsTracked => _tracked;

    /// <summary>Whether a save writes this column: it was set, or the record isn't tracked.</summary>
    internal bool IsSet(int column) => !_tracked || (_set is not null && (_set[column >> 6] & (1UL << column)) != 0);

    /// <summary>The names of the files this save took off the record: those the row held in the file fields it wrote.</summary>
    internal List<string>? ReplacedFiles { get; private set; }

    private void MarkSet(int column)
    {
        if (!_tracked) return;
        (_set ??= new ulong[(Values.Length + 63) >> 6])[column >> 6] |= 1UL << column;
        _steps?.Remove(column);
    }

    /// <summary>
    /// The json fields that a program set to something no JSON is, such as a text with a control character (JsonFieldValue). A
    /// save refuses them; until then Go's json fails with them, and an answer with them would be broken.
    /// </summary>
    internal IEnumerable<int> BrokenJson()
    {
        for (var i = 0; i < Collection.Columns.Length; i++)
            if (Collection.Columns[i].Type == "json" && IsSet(i) && Values[i] is string { Length: > 0 } json && !IsValidJson(json)) yield return i;
    }

    internal void RefuseBrokenJson()
    {
        if (_tracked && _set is null) return; // as it was read
        foreach (var i in BrokenJson())
        {
            var error = GoJsonText.FirstError(System.Text.Encoding.UTF8.GetBytes((string)Values[i]!), whole: true)?.Error ?? "invalid JSON";
            var at = error.LastIndexOf(" after offset ", StringComparison.Ordinal);
            throw new NotSupportedException("json: cannot marshal from Go types.JSONRaw: " + (at < 0 ? error : error[..at]).Replace("jsontext: ", "", StringComparison.Ordinal) + " within \"/" + Collection.Columns[i].Name + "\"");
        }
    }

    /// <summary>From now on the values are the stored row's, and what is set is noted.</summary>
    internal void TrackChanges()
    {
        _tracked = true;
        _set = null;
        _steps = null;
    }

    internal void StopTracking()
    {
        _tracked = false;
        _set = null;
        _steps = null;
    }

    private Rec WithChangesOf(Rec other)
    {
        _tracked = other._tracked;
        _set = (ulong[]?)other._set?.Clone();
        _steps = other._steps?.ToDictionary(x => x.Key, x => x.Value.ToList());
        _places = other._places is null ? null : new(other._places, StringComparer.Ordinal);
        return this;
    }

    // The modifiers the column was changed with so far (an empty list when it wasn't set), or null when it has a value of
    // its own, which no stored value changes.
    private List<(string Key, object? Value)>? StepsOf(int column) =>
        !_tracked ? null : _steps?.GetValueOrDefault(column) is { } steps ? steps : IsSet(column) ? null : [];

    private void SetSteps(int column, List<(string Key, object? Value)> steps) => (_steps ??= [])[column] = steps;

    /// <summary>A field modifier's setter ("count+", "+tags", "docs-"), noted so that it can run again on another value.</summary>
    private void Modify(int column, string key, object? value, Action<object?> setter)
    {
        var steps = StepsOf(column);
        setter(value);
        if (steps is null) return;
        steps.Add((key, value));
        SetSteps(column, steps);
    }

    /// <summary>
    /// What the row must still hold for the record's values to be the right ones to write: what each field had that
    /// wasn't set (the answer and the hooks show it), that was changed with modifiers, or that holds files (the replaced
    /// ones are deleted). With <paramref name="all"/> every column.
    /// </summary>
    internal List<(int Column, object? Value)> StartedFrom(bool all)
    {
        var list = new List<(int, object?)>();
        if (!_tracked) return list;
        var id = Collection.ColumnIndex["id"];
        var stored = _saved ?? _original ?? Values;
        for (var i = 0; i < Values.Length; i++)
            if (i != id && (all || !IsSet(i) || _steps?.ContainsKey(i) == true || Collection.Columns[i].Type == "file")) list.Add((i, stored[i]));
        return list;
    }

    /// <summary>Whether <paramref name="row"/> differs from the row the record started from.</summary>
    internal bool IsOtherRow(object?[] row)
    {
        var stored = _saved ?? _original ?? Values;
        for (var i = 0; i < row.Length; i++)
            if (row[i] is byte[] a && stored[i] is byte[] b ? !a.AsSpan().SequenceEqual(b) : !Equals(row[i], stored[i])) return true;
        return false;
    }

    /// <summary>
    /// Puts the record on the row's values of now: the fields that weren't set take them, a field changed with modifiers
    /// takes them and is changed again, and a field that was set keeps its value.
    /// </summary>
    internal void Rebase(object?[] row)
    {
        _original ??= (object?[])Values.Clone();
        _saved = row;
        for (var i = 0; i < Values.Length; i++)
            if (!IsSet(i)) Values[i] = row[i];
        if (_steps is null) return;
        foreach (var (i, steps) in _steps.ToList())
        {
            var f = Collection.Columns[i];
            Values[i] = row[i];
            FileChanges?.Remove(f.Name);
            foreach (var (key, value) in steps) FindSetter(f, key)!(value);
            SetSteps(i, steps); // the setters counted as values of their own
        }
    }

    /// <summary>The columns to check again after <see cref="Rebase"/>.</summary>
    internal IEnumerable<Field> FieldsToCheckAgain() =>
        Collection.Columns.Where((f, i) => IsSet(i) && (_steps?.ContainsKey(i) == true || f.Type == "file"));

    // Called once the row is written, while the record still knows what it held before.
    internal void KeepReplacedFiles()
    {
        ReplacedFiles = [];
        for (var i = 0; i < Values.Length; i++)
            if (Collection.Columns[i].Type == "file" && IsSet(i)) ReplacedFiles.AddRange(ListValue((_saved ?? _original ?? Values)[i], Collection.Columns[i].IsMulti));
    }

    internal List<string>? TakeReplacedFiles()
    {
        var names = ReplacedFiles;
        ReplacedFiles = null;
        return names;
    }
}
