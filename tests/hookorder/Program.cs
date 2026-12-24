using SmrutiBase;

// Logs every model, record and collection hook in the same format as the pb_hooks file that tests/probe/hook-order-probe.mjs
// writes for PocketBase, so the two servers' hook order can be diffed. Each handler logs, then calls Next().
var app = new SmrutiApp(args);

Model("onModelValidate", app.OnModelValidate());
Model("onModelCreate", app.OnModelCreate());
Model("onModelCreateExecute", app.OnModelCreateExecute());
Model("onModelAfterCreateSuccess", app.OnModelAfterCreateSuccess());
ModelError("onModelAfterCreateError", app.OnModelAfterCreateError());
Model("onModelUpdate", app.OnModelUpdate());
Model("onModelUpdateExecute", app.OnModelUpdateExecute());
Model("onModelAfterUpdateSuccess", app.OnModelAfterUpdateSuccess());
ModelError("onModelAfterUpdateError", app.OnModelAfterUpdateError());
Model("onModelDelete", app.OnModelDelete());
Model("onModelDeleteExecute", app.OnModelDeleteExecute());
Model("onModelAfterDeleteSuccess", app.OnModelAfterDeleteSuccess());
ModelError("onModelAfterDeleteError", app.OnModelAfterDeleteError());

Record("onRecordValidate", app.OnRecordValidate());
Record("onRecordCreate", app.OnRecordCreate());
Record("onRecordCreateExecute", app.OnRecordCreateExecute());
Record("onRecordAfterCreateSuccess", app.OnRecordAfterCreateSuccess());
RecordError("onRecordAfterCreateError", app.OnRecordAfterCreateError());
Record("onRecordUpdate", app.OnRecordUpdate());
Record("onRecordUpdateExecute", app.OnRecordUpdateExecute());
Record("onRecordAfterUpdateSuccess", app.OnRecordAfterUpdateSuccess());
RecordError("onRecordAfterUpdateError", app.OnRecordAfterUpdateError());
Record("onRecordDelete", app.OnRecordDelete());
Record("onRecordDeleteExecute", app.OnRecordDeleteExecute());
Record("onRecordAfterDeleteSuccess", app.OnRecordAfterDeleteSuccess());
RecordError("onRecordAfterDeleteError", app.OnRecordAfterDeleteError());

Collection("onCollectionValidate", app.OnCollectionValidate());
Collection("onCollectionCreate", app.OnCollectionCreate());
Collection("onCollectionCreateExecute", app.OnCollectionCreateExecute());
Collection("onCollectionAfterCreateSuccess", app.OnCollectionAfterCreateSuccess());
CollectionError("onCollectionAfterCreateError", app.OnCollectionAfterCreateError());
Collection("onCollectionUpdate", app.OnCollectionUpdate());
Collection("onCollectionUpdateExecute", app.OnCollectionUpdateExecute());
Collection("onCollectionAfterUpdateSuccess", app.OnCollectionAfterUpdateSuccess());
CollectionError("onCollectionAfterUpdateError", app.OnCollectionAfterUpdateError());
Collection("onCollectionDelete", app.OnCollectionDelete());
Collection("onCollectionDeleteExecute", app.OnCollectionDeleteExecute());
Collection("onCollectionAfterDeleteSuccess", app.OnCollectionAfterDeleteSuccess());
CollectionError("onCollectionAfterDeleteError", app.OnCollectionAfterDeleteError());

app.OnSettingsReload().BindFunc(e =>
{
    Log("onSettingsReload settings reload");
    return e.Next();
});

app.OnBackupCreate().BindFunc(e =>
{
    // The temp folder is .sb_temp here and .pb_temp_to_delete in PocketBase: the probe prints both as <temp>.
    Log($"onBackupCreate backup named={New(e.Name.Length > 0)} exclude={string.Join(',', e.Exclude.Select(x => x == ".sb_temp" ? "<temp>" : x))}");
    return e.Next();
});
app.OnBackupRestore().BindFunc(e =>
{
    Log($"onBackupRestore backup named={New(e.Name.Length > 0)} exclude={string.Join(',', e.Exclude.Select(x => x == ".sb_temp" ? "<temp>" : x))}");
    return e.Next();
});
app.OnMailerSend().BindFunc(e =>
{
    Log($"onMailerSend mail to={e.Message.To.Count}");
    return e.Next();
});
Mail("onMailerRecordAuthAlertSend", app.OnMailerRecordAuthAlertSend());
Mail("onMailerRecordPasswordResetSend", app.OnMailerRecordPasswordResetSend());
Mail("onMailerRecordVerificationSend", app.OnMailerRecordVerificationSend());
Mail("onMailerRecordEmailChangeSend", app.OnMailerRecordEmailChangeSend());
Mail("onMailerRecordOTPSend", app.OnMailerRecordOTPSend());

return await app.StartAsync();

static void Log(string line) => Console.WriteLine("HOOK " + line);

static string New(bool isNew) => isNew ? "true" : "false";

static void Model(string name, TaggedHook<ModelEvent> hook) => hook.BindFunc(e =>
{
    Log($"{name} {e.Model.TableName} new={New(e.Model.IsNew)}");
    return e.Next();
});

static void ModelError(string name, TaggedHook<ModelErrorEvent> hook) => hook.BindFunc(e =>
{
    Log($"{name} {e.Model.TableName} new={New(e.Model.IsNew)} err");
    return e.Next();
});

static void Record(string name, TaggedHook<RecordEvent> hook) => hook.BindFunc(e =>
{
    Log($"{name} {e.Record.Collection.Name} new={New(e.Record.IsNew)}");
    return e.Next();
});

static void RecordError(string name, TaggedHook<RecordErrorEvent> hook) => hook.BindFunc(e =>
{
    Log($"{name} {e.Record.Collection.Name} new={New(e.Record.IsNew)} err");
    return e.Next();
});

static void Collection(string name, TaggedHook<CollectionEvent> hook) => hook.BindFunc(e =>
{
    Log($"{name} {e.Collection.Name} new={New(e.Collection.IsNew)}");
    return e.Next();
});

static void CollectionError(string name, TaggedHook<CollectionErrorEvent> hook) => hook.BindFunc(e =>
{
    Log($"{name} {e.Collection.Name} new={New(e.Collection.IsNew)} err");
    return e.Next();
});

static void Mail(string name, TaggedHook<MailerRecordEvent> hook) => hook.BindFunc(e =>
{
    Log($"{name} {e.Record.Collection.Name} meta={string.Join(",", e.Meta.Keys.Order(StringComparer.Ordinal))}");
    return e.Next();
});
