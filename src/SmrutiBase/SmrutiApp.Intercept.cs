namespace SmrutiBase;

// PocketBase's field interceptors (core.RecordInterceptor: text, autodate, password and file fields) called one by one, as
// a script's field.intercept(app, record, action, next) does. A save runs the same steps for all fields at once, in
// SmrutiApp.RecordHooks.cs.
public sealed partial class SmrutiApp
{
    /// <summary>
    /// The part of field <paramref name="f"/> in the step <paramref name="action"/> of a save (PocketBase's
    /// InterceptorAction names), around <paramref name="next"/>.
    /// </summary>
    internal async Task InterceptAsync(Field f, Rec rec, string action, Func<Task> next)
    {
        switch (f.Type, action)
        {
            case ("text", "validate" or "create"):
                if (rec.IsNew) Autogenerate(rec, f);
                break;
            case ("autodate", "createExecute" or "updateExecute"):
                SetAutodate(rec, f, isCreate: action == "createExecute", Ids.Now());
                break;
            case ("password", "afterCreate" or "afterUpdate"):
                if (rec.PlainPasswords?.ContainsKey(f.Name) != true) break;
                var hash = rec.GetString(f.Name + ":hash"); // Go hashes it when it is set, SmrutiBase when it is needed
                rec.PlainPasswords.Remove(f.Name);
                rec.RawSet(f.Name, hash);
                break;
            case ("file", "createExecute" or "updateExecute"):
                await InterceptFileWriteAsync(f, rec, next);
                return;
            case ("file", "afterCreateFailure" or "afterUpdateError") when !IsTransactional:
                await DropNewFilesAsync(rec, f);
                foreach (var name in Rec.ListValue(rec.RawGet(f.Name), f.IsMulti)) rec.UploadedFiles?.Remove(name);
                break;
            case ("file", "afterCreate" or "afterUpdate"):
                var current = Rec.ListValue(rec.RawGet(f.Name), f.IsMulti);
                foreach (var name in current) rec.UploadedFiles?.Remove(name);
                await DropReplacedFilesAsync(rec, rec.FilesToDelete?.Except(current).ToList() ?? []);
                rec.FilesToDelete = null;
                break;
        }
        await next();
    }

    // the new files are stored before the write, and deleted when it fails
    private async Task InterceptFileWriteAsync(Field f, Rec rec, Func<Task> next)
    {
        var uploads = rec.FileChanges?.GetValueOrDefault(f.Name)?.OfType<PendingFile>().ToList() ?? [];
        var before = rec.IsNew ? [] : Rec.ListValue(rec.StoredValue(f.Name), f.IsMulti);
        if (uploads.Count > 0)
        {
            CheckIdForFiles(rec);
            await State.Files.SaveAsync(rec.Collection, rec.Id, uploads.Select(u => u.File), isNew: rec.IsNew);
        }
        var names = uploads.ConvertAll(u => u.Name);
        try
        {
            await next();
        }
        catch when (names.Count > 0)
        {
            await DropFailedFilesAsync(rec, names);
            throw;
        }
        if (names.Count > 0)
        {
            rec.FileChanges!.Remove(f.Name);
            (rec.UploadedFiles ??= []).AddRange(names);
        }
        if (before.Except(Rec.ListValue(rec.RawGet(f.Name), f.IsMulti)).ToList() is { Count: > 0 } replaced) (rec.FilesToDelete ??= []).AddRange(replaced);
    }
}
