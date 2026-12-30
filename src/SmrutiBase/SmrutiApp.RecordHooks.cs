using Microsoft.Data.Sqlite;

namespace SmrutiBase;

// The system handlers behind every record save and delete, bound in the order and with the priorities PocketBase binds
// them (core/base.go registerBaseHooks, core/record_model.go registerRecordHooks, the auth-support model files and
// apis/realtime.go bindRealtimeEvents). Handlers with priority -99 run before a developer's handlers (priority 0), those
// with 99 after them, so for example a developer's OnRecordCreateExecute handler sees the checked record before its
// files are uploaded and the row is inserted.
public sealed partial class SmrutiApp
{
    /// <summary>The id of the handlers that connect the model hooks to the record hooks (PocketBase's systemHookIdRecord).</summary>
    internal const string SystemHookIdRecord = "__pbRecordSystemHook__";

    private void RegisterSystemHooks()
    {
        RegisterFilesManagerHooks();
        RegisterCronHooks();
        RegisterSettingsHooks();
        RegisterAutobackupHooks();
        RegisterCollectionHooks();
        RegisterRecordHooks();
        RegisterSuperuserHooks();
        RegisterAuthRefHooks();
        RegisterAuthCleanupJobs();
        RegisterRealtimeHooks();
        _onModelValidate.MarkBuiltIn();
        _onRecordValidate.MarkBuiltIn();
    }

    // ---- core/base.go: a deleted record or collection takes its storage folder with it ----

    private void RegisterFilesManagerHooks()
    {
        _onModelAfterDeleteSuccess.Bind(new()
        {
            Id = "__pbFilesManagerDelete__",
            Priority = -99,
            Func = e =>
            {
                if (e.Model is Rec rec)
                {
                    try { State.Files.DeleteRecordDir(rec.Collection, rec.Id); }
                    catch (Exception ex) { State.Logs.AddApp(8, "Failed to delete storage prefix (non critical error; usually could happen because of S3 api limits)", ("prefix", rec.Collection.Id + "/" + rec.Id + "/"), ("error", ex.Message)); }
                }
                else if (e.Model is Collection c)
                {
                    try { State.Files.DeleteCollectionDir(c); }
                    catch (Exception ex) { State.Logs.AddApp(8, "Failed to delete storage prefix (non critical error; usually could happen because of S3 api limits)", ("prefix", c.Id + "/"), ("error", ex.Message)); }
                }
                return e.Next();
            },
        });
    }

    // ---- core/record_model.go: the record view of each model hook, then the record work itself ----

    private void RegisterRecordHooks()
    {
        Proxy(_onModelValidate, _onRecordValidate);
        Proxy(_onModelCreate, _onRecordCreate);
        Proxy(_onModelCreateExecute, _onRecordCreateExecute);
        Proxy(_onModelAfterCreateSuccess, _onRecordAfterCreateSuccess);
        ProxyError(_onModelAfterCreateError, _onRecordAfterCreateError);
        Proxy(_onModelUpdate, _onRecordUpdate);
        Proxy(_onModelUpdateExecute, _onRecordUpdateExecute);
        Proxy(_onModelAfterUpdateSuccess, _onRecordAfterUpdateSuccess);
        ProxyError(_onModelAfterUpdateError, _onRecordAfterUpdateError);
        Proxy(_onModelDelete, _onRecordDelete);
        Proxy(_onModelDeleteExecute, _onRecordDeleteExecute);
        Proxy(_onModelAfterDeleteSuccess, _onRecordAfterDeleteSuccess);
        ProxyError(_onModelAfterDeleteError, _onRecordAfterDeleteError);

        // The fields' interceptors: text fields fill their autogenerate pattern before the checks (and on a create
        // without them), autodate and file fields work around the write, password fields forget the plain text after it.
        _onRecordValidate.Bind(new()
        {
            Id = SystemHookIdRecord,
            Priority = 99,
            Func = e =>
            {
                Autogenerate(e.Record);
                if (RecordValidation.Validate(State, e.Record) is { Count: > 0 } errors) throw new ValidationException(errors);
                return e.Next();
            },
        });
        _onRecordCreate.Bind(new()
        {
            Id = SystemHookIdRecord,
            Priority = -99,
            Func = e =>
            {
                Autogenerate(e.Record);
                return e.Next();
            },
        });
        _onRecordCreateExecute.Bind(new() { Id = SystemHookIdRecord, Priority = 99, Func = RecordSaveExecute });
        _onRecordUpdateExecute.Bind(new() { Id = SystemHookIdRecord, Priority = 99, Func = RecordSaveExecute });
        _onRecordAfterCreateSuccess.Bind(new() { Id = SystemHookIdRecord, Priority = -99, Func = RecordAfterSaveSuccess });
        _onRecordAfterUpdateSuccess.Bind(new() { Id = SystemHookIdRecord, Priority = -99, Func = RecordAfterSaveSuccess });
        _onRecordAfterCreateError.Bind(new() { Id = SystemHookIdRecord, Priority = -99, Func = RecordAfterSaveError });
        _onRecordAfterUpdateError.Bind(new() { Id = SystemHookIdRecord, Priority = -99, Func = RecordAfterSaveError });
        _onRecordDelete.Bind(new()
        {
            Id = SystemHookIdRecord,
            Priority = -99,
            Func = e => e.Record.Collection.IsView ? throw new InvalidOperationException("view records cannot be deleted") : e.Next(),
        });
        _onRecordDeleteExecute.Bind(new() { Id = SystemHookIdRecord, Priority = 99, Func = RecordDeleteExecute });
    }

    // A model hook's handler that runs the matching record hook for records, then the rest of the model hook's chain.
    private static void Proxy(Hook<ModelEvent> modelHook, Hook<RecordEvent> recordHook) => modelHook.Bind(new()
    {
        Id = SystemHookIdRecord,
        Priority = -99,
        Func = me => me.Model is Rec rec ? ProxyAsync(me, rec, recordHook) : me.Next(),
    });

    private static async Task ProxyAsync(ModelEvent me, Rec rec, Hook<RecordEvent> recordHook)
    {
        var re = new RecordEvent { App = me.App, Record = rec, Type = me.Type };
        try
        {
            await recordHook.Trigger(re, async x =>
            {
                me.App = x.App;
                me.Type = x.Type;
                try { await me.Next(); }
                finally
                {
                    x.App = me.App;
                    x.Type = me.Type;
                }
            });
        }
        finally
        {
            me.App = re.App;
            me.Type = re.Type;
        }
    }

    private static void ProxyError(Hook<ModelErrorEvent> modelHook, Hook<RecordErrorEvent> recordHook) => modelHook.Bind(new()
    {
        Id = SystemHookIdRecord,
        Priority = -99,
        Func = me => me.Model is Rec rec ? ProxyErrorAsync(me, rec, recordHook) : me.Next(),
    });

    private static async Task ProxyErrorAsync(ModelErrorEvent me, Rec rec, Hook<RecordErrorEvent> recordHook)
    {
        var re = new RecordErrorEvent { App = me.App, Record = rec, Type = me.Type, Error = me.Error };
        try
        {
            await recordHook.Trigger(re, async x =>
            {
                (me.App, me.Type, me.Error) = (x.App, x.Type, x.Error);
                try { await me.Next(); }
                finally { (x.App, x.Type, x.Error) = (me.App, me.Type, me.Error); }
            });
        }
        finally { (me.App, me.Type, me.Error) = (re.App, re.Type, re.Error); }
    }

    // TextField.Intercept: a new record's empty text field with an autogenerate pattern gets a random value; a pattern
    // that can't generate one fails the save with PocketBase's text.
    private static void Autogenerate(Rec rec)
    {
        if (!rec.IsNew) return;
        foreach (var f in rec.Collection.Columns)
            if (f.Type == "text") Autogenerate(rec, f);
    }

    private static void Autogenerate(Rec rec, Field f)
    {
        if (f.AutogeneratePattern.Length == 0 || rec.RawGet(f.Name) is not (null or "")) return;
        string value;
        try
        {
            value = GoRegexp.GoRandom.StringByRegex(f.AutogeneratePattern);
        }
        catch (Exception ex) when (ex is GoRegexp.GoRegexpException or InvalidOperationException)
        {
            throw new InvalidOperationException($"failed to autogenerate {Go.Quote(f.Name)} value: {ex.Message}", ex);
        }
        rec.RawSet(f.Name, value);
    }

    // AutodateField.Intercept: the date is set unless the code set another one itself.
    private static void SetAutodate(Rec rec, Field f, bool isCreate, string now)
    {
        if ((isCreate ? f.OnCreate : f.OnUpdate) && Equals(rec.RawGet(f.Name) ?? "", rec.StoredValue(f.Name) ?? "")) rec.RawSet(f.Name, now);
    }

    /// <summary>
    /// The create and update execute step of a record (priority 99): the autodate and file fields' interceptors around
    /// PocketBase's onRecordSaveExecute (the tokenKey and auth id checks), then the write at the end of the chain.
    /// </summary>
    private async Task RecordSaveExecute(RecordEvent e)
    {
        var s = State;
        var rec = e.Record;
        var c = rec.Collection;
        var isCreate = rec.IsNew;

        var now = Ids.Now();
        foreach (var f in c.Columns)
            if (f.Type == "autodate") SetAutodate(rec, f, isCreate, now);

        // FileField.Intercept: the new uploads are stored first; they go again if the write fails.
        var uploads = rec.FileChanges?.Values.SelectMany(v => v.OfType<PendingFile>()).ToList() ?? [];
        var oldNames = isCreate ? [] : FileNames(rec, stored: true);
        if (uploads.Count > 0)
        {
            try { CheckIdForFiles(rec); }
            catch (ValidationException taken)
            {
                // PocketBase's file fields run inside each other, the last one outermost, and each one joins what an inner one returns
                var last = c.Columns.Last(f => f.Type == "file").Name;
                taken.Joined = rec.FileChanges!.GetValueOrDefault(last)?.OfType<PendingFile>().Any() != true;
                throw;
            }
            await s.Files.SaveAsync(c, rec.Id, uploads.Select(u => u.File), isNew: isCreate);
        }
        var uploaded = uploads.Select(u => u.Name).ToList();
        try
        {
            // PasswordField: the hash of a new plain password (made here, outside the database lock, not when it is set).
            if (rec.PlainPasswords is { } plains)
                foreach (var (name, plain) in plains)
                    if (plain.Length > 0 && c.GetField(name) is { } pf) rec.RawSet(name, rec.CachedHash(name, plain) ?? Jwt.HashPassword(plain, pf.Cost));

            if (c.IsAuth)
            {
                // A changed password or email gets a new tokenKey (unless the save sets one), ending every earlier session.
                if (!isCreate && Equals(rec.StoredValue("tokenKey"), rec.RawGet("tokenKey")) &&
                    (!Equals(rec.StoredValue("password"), rec.RawGet("password")) || (rec.StoredValue("email") as string ?? "") != (rec.RawGet("email") as string ?? "")))
                    rec.RawSet("tokenKey", Ids.NewSecret());

                // Loosely check that the id is unique across all auth collections (mistakes in rules matter less).
                foreach (var other in s.Collections.All)
                    if (other.IsAuth && other.Id != c.Id && s.Records.FindById(other, rec.Id) is not null)
                        throw new ValidationException(new Dictionary<string, FieldError> { ["id"] = ("validation_invalid_auth_id", "Invalid or duplicated auth record id.") });
            }

            try { await e.Next(); }
            catch (DbQueryException ex) when (RecordStore.UniqueError(c, ex) is { } unique) { throw unique; }
        }
        catch (Exception ex)
        {
            if (uploaded.Count > 0) await DropFailedFilesAsync(rec, uploaded);
            if (ex is ValidationException invalid && c.Columns.Any(f => f.Type == "file")) invalid.Joined = true;
            throw;
        }
        if (uploaded.Count > 0) (rec.UploadedFiles ??= []).AddRange(uploaded);
        // the files the row held when it was written: another request may have changed them since the record was read
        var deleted = (rec.TakeReplacedFiles() ?? oldNames).Except(FileNames(rec, stored: false)).ToList();
        if (deleted.Count > 0) (rec.FilesToDelete ??= []).AddRange(deleted);
    }

    // The files stored for a write that failed (FileField's afterRecordExecuteFailure).
    private async Task DropFailedFilesAsync(Rec rec, List<string> uploaded)
    {
        try
        {
            CheckIdForFiles(rec);
            await State.Files.DeleteFilesAsync(rec.Collection, rec.Id, uploaded);
        }
        catch (Exception ex) { Logger().Warn("Failed to cleanup the new uploaded file after record db write failure", "error", ex, "failedToDelete", uploaded); }
    }

    // The files that a stored write replaced.
    private async Task DropReplacedFilesAsync(Rec rec, List<string> names)
    {
        if (names.Count == 0) return;
        CheckIdForFiles(rec);
        await State.Files.DeleteFilesAsync(rec.Collection, rec.Id, names);
    }

    /// <summary>
    /// PocketBase's validateRecordForFilesOP (its 0.43.2 security fix): a new record's id comes from the request and
    /// names the storage folder, so it must be a valid id that no stored record has before any file is written or
    /// deleted under it. Without this, a refused create whose id was "&lt;other record&gt;/&lt;file&gt;" deleted that
    /// file (tests/probe/file-ids-probe.mjs). Call it before every file operation on a record that may be new.
    /// </summary>
    private void CheckIdForFiles(Rec rec)
    {
        if (!rec.IsNew) return;
        if (IdErrorForFiles(rec) is { } error) throw InvalidId(error);
        if (State.Records.FindById(rec.Collection, rec.Id) is not null)
            throw InvalidId(new FieldError("validation_invalid_or_existing_id", "The model id is invalid or already exists.") { GoText = "The model id is invalid or already exists." });
    }

    // The part of the check that needs no database.
    private static FieldError? IdErrorForFiles(Rec rec)
    {
        if (rec.Id.Length == 0) return new FieldError("validation_missing_id", "The record id is missing.") { GoText = "The record id is missing." };
        if (rec.Collection.GetField("id") is not { Type: "text" } id) return new FieldError("", "expect TextField instance for the id field");
        return RecordValidation.PlainTextError(id, rec.Id);
    }

    private static ValidationException InvalidId(FieldError error) => new(new Dictionary<string, FieldError> { ["id"] = error });

    // PocketBase's deleteEmptyRecordDir: in a transaction, so no create with the same id runs between the check and the delete.
    private async Task DeleteEmptyRecordDirAsync(Rec rec)
    {
        try
        {
            if (IdErrorForFiles(rec) is { } error) throw InvalidId(error); // no need to wait for the writer
            await RunInTransactionAsync(async () =>
            {
                CheckIdForFiles(rec);
                await State.Files.DeleteEmptyRecordDirAsync(rec.Collection, rec.Id);
            });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger().Warn("Failed to delete empty dir after new record commit failure", "error", ex);
        }
    }

    private static List<string> FileNames(Rec rec, bool stored)
    {
        var names = new List<string>();
        foreach (var f in rec.Collection.Columns)
            if (f.Type == "file") names.AddRange(Rec.ListValue(stored ? rec.StoredValue(f.Name) : rec.RawGet(f.Name), f.IsMulti));
        return names;
    }

    // After a stored create or update: the replaced files go, the plain password is forgotten.
    private async Task RecordAfterSaveSuccess(RecordEvent e)
    {
        var rec = e.Record;
        rec.UploadedFiles = null;
        rec.ForgetPlainPasswords();
        if (rec.FilesToDelete is { Count: > 0 } toDelete)
        {
            var current = FileNames(rec, stored: false);
            rec.FilesToDelete = null;
            CheckIdForFiles(rec);
            await State.Files.DeleteFilesAsync(rec.Collection, rec.Id, toDelete.Except(current).Distinct().ToList());
        }
        await e.Next();
    }

    // After a failed create or update (any failure, a validation error too), or a rolled-back transaction: FileField's
    // interceptor, field by field: the files the save uploaded for the field go, and for a new record its folder if
    // nothing is left in it (deleteEmptyRecordDir, which lists the folder: on S3 a request per file field). Inside a
    // transaction nothing happens (the execute step already cleaned up).
    private async Task RecordAfterSaveError(RecordErrorEvent e)
    {
        var rec = e.Record;
        if (!State.Data.InTransaction)
        {
            foreach (var f in rec.Collection.Columns)
                if (f.Type == "file") await DropNewFilesAsync(rec, f);
            rec.UploadedFiles = null;
            rec.FilesToDelete = null;
        }
        await e.Next();
    }

    private async Task DropNewFilesAsync(Rec rec, Field f)
    {
        var uploaded = rec.UploadedFiles ?? [];
        var mine = Rec.ListValue(rec.RawGet(f.Name), f.IsMulti).Where(uploaded.Contains).Distinct().ToList();
        if (mine.Count > 0)
        {
            try
            {
                CheckIdForFiles(rec);
                await State.Files.DeleteFilesAsync(rec.Collection, rec.Id, mine);
            }
            catch (Exception ex)
            {
                Logger().Warn("Failed to cleanup all new files after record commit failure", "error", ex,
                    "failedToDelete", (ex as FileStorage.StoreException)?.FailedNames ?? mine);
            }
        }
        if (rec.IsNew) await DeleteEmptyRecordDirAsync(rec);
    }

    /// <summary>
    /// PocketBase's onRecordDeleteExecute (priority 99): the delete and the cascade over every relation that points at
    /// the record run in one transaction. Relations with cascadeDelete lose their record when it was their last value;
    /// a required relation left empty stops the delete; any other relation just drops the id (saved without checks).
    /// </summary>
    private Task RecordDeleteExecute(RecordEvent e)
    {
        var rec = e.Record;
        var refs = References(rec.Collection); // read outside the transaction, as PocketBase does
        return RunInTransactionAsync(async () =>
        {
            // The record goes first, so "A<->B" relations can't loop when the cascade deletes recursively.
            await e.Next();
            await CascadeDeleteAsync(rec, refs);
        });
    }

    // PocketBase's FindCachedCollectionReferences: every collection (this one too) with relation fields to c.
    private List<(Collection Collection, List<Field> Fields)> References(Collection c) =>
        State.Collections.All
            .Select(o => (o, o.Columns.Where(f => f.Type == "relation" && f.CollectionId == c.Id).ToList()))
            .Where(x => x.Item2.Count > 0)
            .OrderBy(x => x.o.Name, StringComparer.Ordinal)
            .ToList();

    private async Task CascadeDeleteAsync(Rec main, List<(Collection Collection, List<Field> Fields)> refs)
    {
        const int BatchSize = 8000;
        var s = State;
        foreach (var (refCollection, fields) in refs)
        {
            if (refCollection.IsView) continue;
            var table = Collection.Q(Go.Columnify(refCollection.Name));
            foreach (var field in fields)
            {
                var column = table + "." + Collection.Q(Go.Columnify(field.Name));
                var p = new SqlParams();
                var id = p.Add(main.Id);
                var where = field.IsMulti
                    ? $"EXISTS (SELECT 1 FROM {JsonEach(column)} `__je__` WHERE `__je__`.`value` = {id})"
                    : $"{column} = {id}";
                if (refCollection.Id == main.Collection.Id) where += $" AND NOT ({table}.`id` = {id})";
                var sql = $"SELECT {table}.`id` FROM {table} WHERE {where} LIMIT {BatchSize}";
                while (true)
                {
                    var refIds = new List<string>();
                    using (var lease = s.Data.Read())
                    using (var cmd = Db.Command(lease.Connection, null, sql))
                    {
                        p.Apply(cmd);
                        using var r = cmd.ExecuteReader();
                        while (r.Read()) refIds.Add(r.GetString(0));
                    }
                    if (refIds.Count == 0) break;
                    await DeleteRefRecordsAsync(main, refCollection, refIds, field);
                    if (refIds.Count < BatchSize) break;
                }
            }
        }
    }

    // PocketBase's deleteRefRecords.
    private async Task DeleteRefRecordsAsync(Rec main, Collection refCollection, List<string> refIds, Field field)
    {
        foreach (var refId in refIds)
        {
            if (State.Records.FindById(refCollection, refId) is not { } refRecord) continue; // already deleted
            var ids = Rec.ListValue(refRecord.RawGet(field.Name), field.IsMulti);
            var at = ids.LastIndexOf(main.Id);
            if (at >= 0) ids.RemoveAt(at);
            if (field.CascadeDelete && ids.Count == 0)
            {
                await DeleteAsync(refRecord);
                continue;
            }
            if (field.Required && ids.Count == 0)
                throw new InvalidOperationException($"the record cannot be deleted because it is part of a required reference in record {refRecord.Id} ({refCollection.Name} collection)");
            // Without checks: another relation of the record may still point at an earlier deleted record.
            refRecord.RawSet(field.Name, field.IsMulti ? Json.Write(w =>
            {
                w.WriteStartArray();
                foreach (var x in ids) w.WriteStringValue(x);
                w.WriteEndArray();
            }) : ids.FirstOrDefault() ?? "");
            await SaveNoValidateAsync(refRecord);
        }
    }

    // dbutils.JSONEach: a JSON array column, or any other value as a one-item array.
    private static string JsonEach(string column) =>
        $"json_each(CASE WHEN iif(json_valid({column}), json_type({column})='array', FALSE) THEN {column} ELSE json_array({column}) END)";

    // ---- core/record_model_superusers.go ----

    private void RegisterSuperuserHooks()
    {
        _onRecordDelete.Bind(new()
        {
            Id = "pbSuperusersRecordDelete",
            Priority = -99,
            Func = e => !e.Record.Collection.IsSuperusers ? e.Next() : RunInTransactionAsync(() =>
                State.Records.Count(e.Record.Collection, new SqlQuery()) == 1
                    ? throw ApiException.BadRequest("You can't delete the only existing superuser.")
                    : e.Next()),
        });
        var save = new HookHandler<RecordEvent>
        {
            Id = "pbSuperusersRecordSaveExec",
            Priority = -99,
            Func = async e =>
            {
                if (!e.Record.Collection.IsSuperusers)
                {
                    await e.Next();
                    return;
                }
                e.Record.RawSet("verified", 1L); // superusers are always verified
                await e.Next();
                // A new superuser other than the installer's replaces the installer superuser.
                if (e.Type != ModelEventType.Create || e.Record.Email() == DefaultInstallerEmail) return;
                Rec? installer;
                try { installer = RecordsApi.FindByEmail(State, e.Record.Collection, DefaultInstallerEmail); }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    e.App.Logger().Warn("Failed to fetch installer superuser", "error", ex.Message);
                    return;
                }
                if (installer is null) return; // already deleted
                try { await e.App.DeleteAsync(installer); }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    e.App.Logger().Warn("Failed to delete installer superuser", "error", ex.Message);
                }
            },
        };
        _onRecordCreateExecute.Bind(save);
        _onRecordUpdateExecute.Bind(new() { Id = save.Id, Priority = save.Priority, Func = save.Func });

        // No password reset emails to the installer superuser's made-up address.
        OnMailerRecordPasswordResetSend(Collection.SuperusersName).Bind(new()
        {
            Id = "pbSuperusersInstallerPasswordReset",
            Func = e => e.Record.Email() == DefaultInstallerEmail
                ? throw new InvalidOperationException("cannot reset the password for the installer superuser")
                : e.Next(),
        });

        // _superusers keeps its name and password sign-in, has no OAuth2 (a sign-in must never create a superuser),
        // and OTP only as a second factor, even when saved without validation.
        var collectionSave = new HookHandler<CollectionEvent>
        {
            Id = "pbSuperusersCollectionSaveExec",
            Priority = 99,
            Func = e =>
            {
                e.Collection.Name = "_superusers";
                e.Collection.Auth.ForceSuperuserRules();
                return e.Next();
            },
        };
        OnCollectionCreateExecute("_superusers").Bind(collectionSave);
        OnCollectionUpdateExecute("_superusers").Bind(new() { Id = collectionSave.Id, Priority = collectionSave.Priority, Func = collectionSave.Func });
    }

    // ---- The auth-support records (_externalAuths, _mfas, _otps, _authOrigins): their checks and clean-ups ----

    private void RegisterAuthRefHooks()
    {
        // core/external_auth_model.go
        RecordRefHooks(AuthRecords.ExternalAuthsId);
        _onRecordValidate.Bind(new()
        {
            Priority = 99,
            Func = e =>
            {
                if (e.Record.Collection.Id == AuthRecords.ExternalAuthsId)
                {
                    var provider = e.Record.RawGet("provider") as string ?? "";
                    if (provider.Length == 0) throw Invalid("provider", AuthOptions.Required);
                    if (!AuthOptions.ProviderNames.Contains(provider)) throw Invalid("provider", ("validation_in_invalid", "Must be a valid value."));
                }
                return e.Next();
            },
        });
        // A record that becomes verified loses its external auths (someone else may have linked them) and its sessions.
        _onRecordUpdateExecute.Bind(new()
        {
            Priority = 99,
            Func = e =>
            {
                var rec = e.Record;
                if (!rec.Collection.IsAuth || rec.Original().IsNew || IsTrue(rec.OriginalValue("verified")) || !IsTrue(rec.RawGet("verified")))
                    return e.Next();
                return RunInTransactionAsync(async () =>
                {
                    var links = RefRecords(AuthRecords.ExternalAuthsId, rec);
                    if (links.Count > 0)
                    {
                        foreach (var link in links) await DeleteAsync(link);
                        rec.RawSet("tokenKey", Ids.NewSecret());
                    }
                    await e.Next();
                });
            },
        });

        // core/mfa_model.go: a new password ends the record's MFA sessions.
        RecordRefHooks(AuthRecords.MfasId);
        _onRecordUpdate.Bind(new()
        {
            Priority = 99,
            Func = async e =>
            {
                await e.Next();
                var rec = e.Record;
                if (rec.Collection.IsAuth && !Equals(rec.OriginalValue("password"), rec.RawGet("password")))
                    await RunInTransactionAsync(async () =>
                    {
                        foreach (var mfa in RefRecords(AuthRecords.MfasId, rec)) await DeleteAsync(mfa);
                    });
            },
        });

        // core/otp_model.go: a new tokenKey ends the record's OTPs.
        RecordRefHooks(AuthRecords.OtpsId);
        _onRecordUpdateExecute.Bind(new()
        {
            Priority = 99,
            Func = async e =>
            {
                await e.Next();
                var rec = e.Record;
                if (rec.Collection.IsAuth && !rec.Original().IsNew && !Equals(rec.OriginalValue("tokenKey"), rec.RawGet("tokenKey")))
                    await RunInTransactionAsync(async () =>
                    {
                        foreach (var otp in RefRecords(AuthRecords.OtpsId, rec)) await DeleteAsync(otp);
                    });
            },
        });

        // core/auth_origin_model.go: a new password forgets the record's known devices (a failure is only logged).
        RecordRefHooks(AuthRecords.AuthOriginsId);
        _onRecordUpdate.Bind(new()
        {
            Priority = 99,
            Func = async e =>
            {
                await e.Next();
                var rec = e.Record;
                if (!rec.Collection.IsAuth || Equals(rec.OriginalValue("password"), rec.RawGet("password"))) return;
                try
                {
                    await RunInTransactionAsync(async () =>
                    {
                        foreach (var origin in RefRecords(AuthRecords.AuthOriginsId, rec)) await DeleteAsync(origin);
                    });
                }
                catch (Exception ex)
                {
                    State.Logs.AddApp(4, "Failed to delete all previous auth origin fingerprints", ("error", ex.Message), ("recordId", rec.Id), ("collectionId", rec.Collection.Id));
                }
            },
        });

        static bool IsTrue(object? v) => v is 1L or true;
    }

    private static ValidationException Invalid(string field, FieldError error) => new(new Dictionary<string, FieldError> { [field] = error });

    /// <summary>
    /// PocketBase's recordRefHooks for one auth-support collection: its collectionRef must name an auth collection and
    /// recordRef one of its records, and a deleted auth record or auth collection takes its entries with it (each
    /// deleted as a record, so with its hooks and realtime events).
    /// </summary>
    private void RecordRefHooks(string collectionId)
    {
        _onRecordValidate.Bind(new()
        {
            Priority = 99,
            Func = e =>
            {
                if (e.Record.Collection.Id != collectionId) return e.Next();
                var s = State;
                var collectionRef = e.Record.RawGet("collectionRef") as string ?? "";
                if (collectionRef.Length == 0) throw Invalid("collectionRef", AuthOptions.Required);
                var target = s.Collections.Find(collectionRef);
                if (target is null || target.Id != collectionRef) throw Invalid("collectionRef", ("validation_invalid_collection_id", "Missing or invalid collection."));
                if (!target.IsAuth) throw Invalid("collectionRef", ("validation_invalid_collection_type", "Invalid collection type - must be auth."));
                var recordRef = e.Record.RawGet("recordRef") as string ?? "";
                if (recordRef.Length == 0) throw Invalid("recordRef", AuthOptions.Required);
                if (s.Records.FindById(target, recordRef) is null) throw Invalid("recordRef", ("validation_invalid_record", "Missing or invalid record."));
                return e.Next();
            },
        });
        _onRecordDeleteExecute.Bind(new()
        {
            Priority = 99,
            Func = e =>
            {
                var rec = e.Record;
                if (rec.Collection.Id == collectionId || !rec.Collection.IsAuth) return e.Next();
                return RunInTransactionAsync(async () =>
                {
                    await e.Next();
                    foreach (var entry in RefRecords(collectionId, rec)) await DeleteAsync(entry);
                });
            },
        });
        _onCollectionDeleteExecute.Bind(new()
        {
            Priority = 99,
            Func = e =>
            {
                if (e.Collection.Id == collectionId || !e.Collection.IsAuth) return e.Next();
                return RunInTransactionAsync(async () =>
                {
                    await e.Next();
                    foreach (var entry in RefRecords(collectionId, e.Collection.Id, null)) await DeleteAsync(entry);
                });
            },
        });
    }

    // FindAllRecords(collection, {collectionRef, recordRef}).
    private List<Rec> RefRecords(string collectionId, Rec owner) => RefRecords(collectionId, owner.Collection.Id, owner.Id);

    // FindAllRecords(collection, {collectionRef}) or, with a record id, {collectionRef, recordRef}.
    private List<Rec> RefRecords(string collectionId, string collectionRef, string? recordRef)
    {
        var c = State.Collections.Get(collectionId);
        var q = new SqlQuery();
        q.Wheres.Add(Sql.Col(c.Name, "collectionRef") + " = " + q.P.Add(collectionRef));
        if (recordRef is not null) q.Wheres.Add(Sql.Col(c.Name, "recordRef") + " = " + q.P.Add(recordRef));
        return State.Records.Query(c, q, int.MaxValue, 0);
    }

    // ---- apis/realtime.go: the record events subscribers get, and the auth of signed-in subscribers ----

    private void RegisterRealtimeHooks()
    {
        // a new auth token secret signs every client of the collection out (their tokens no longer work)
        _onCollectionUpdate.Bind(new()
        {
            Priority = -99,
            Func = async e =>
            {
                if (!e.Collection.IsAuth)
                {
                    await e.Next();
                    return;
                }
                var oldSecret = State.Collections.Find(e.Collection.Id)?.Auth.AuthToken.Secret;
                await e.Next();
                if (oldSecret is not null && oldSecret != e.Collection.Auth.AuthToken.Secret) State.Realtime.UnsetClientsAuth(e.Collection);
            },
        });
        _onCollectionAfterDeleteSuccess.Bind(new()
        {
            Priority = -99,
            Func = e =>
            {
                if (e.Collection.IsAuth) State.Realtime.UnsetClientsAuth(e.Collection);
                return e.Next();
            },
        });
        _onModelAfterUpdateSuccess.Bind(new()
        {
            Priority = -99,
            Func = e =>
            {
                if (e.Model is Rec { Collection.IsAuth: true } rec) State.Realtime.UpdateClientsAuth(rec);
                return e.Next();
            },
        });
        _onModelAfterDeleteSuccess.Bind(new()
        {
            Priority = -99,
            Func = e =>
            {
                if (e.Model is Rec { Collection.IsAuth: true } rec) State.Realtime.UnsetClientsAuth(rec);
                return e.Next();
            },
        });
        _onModelAfterCreateSuccess.Bind(new() { Priority = -99, Func = e => Broadcast(e, ModelEventType.Create) });
        _onModelAfterUpdateSuccess.Bind(new() { Priority = -99, Func = e => Broadcast(e, ModelEventType.Update) });
        // A delete event is worked out while the row still exists (the rules may need it), against the committed data
        // (a record deleted by a cascade is still checked with its parent), and sent once the delete is stored.
        _onModelDelete.Bind(new()
        {
            Priority = 99,
            Func = async e =>
            {
                if (e.Model is Rec rec)
                {
                    try
                    {
                        using (State.Data.Detach()) rec.PendingDeleteEvent = await State.Realtime.PrepareAsync(rec, ModelEventType.Delete);
                    }
                    catch (Exception ex) { LogBroadcastError("Failed to dry cache record delete", rec, ex); }
                }
                await e.Next();
            },
        });
        _onModelAfterDeleteSuccess.Bind(new()
        {
            Priority = -99,
            Func = e =>
            {
                if (e.Model is Rec { PendingDeleteEvent: { } send } rec)
                {
                    rec.PendingDeleteEvent = null;
                    send();
                }
                return e.Next();
            },
        });
        _onModelAfterDeleteError.Bind(new()
        {
            Priority = -99,
            Func = e =>
            {
                if (e.Model is Rec rec) rec.PendingDeleteEvent = null;
                return e.Next();
            },
        });
    }

    private async Task Broadcast(ModelEvent e, string action)
    {
        if (e.Model is Rec rec)
        {
            try { await State.Realtime.BroadcastAsync(rec, action); }
            catch (Exception ex) { LogBroadcastError("Failed to broadcast record " + action, rec, ex); }
        }
        await e.Next();
    }

    // PocketBase logs these at debug level, which its default log settings don't keep.
    private static void LogBroadcastError(string message, Rec rec, Exception ex) =>
        Console.Error.WriteLine($"[debug] {message} {rec.Collection.Name}/{rec.Id}: {ex.Message}");
}
