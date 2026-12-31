using SmrutiBase.Jsvm.QuickJs;
using SmrutiBase.Jsvm.Runtime;

namespace SmrutiBase.Jsvm.Binds;

using static GoStructs;

/// <summary>
/// PocketBase's BindForms (B9 phase 2 step 4, part 8): <c>AppleClientSecretCreateForm</c>, <c>RecordUpsertForm</c>,
/// <c>TestEmailSendForm</c> and <c>TestS3FilesystemForm</c>, each made by its factory (registerFactoryAsConstructor)
/// and shown as goja shows the Go struct: its exported fields (none for RecordUpsert) and its methods. The forms are
/// the library's (<c>Core/Forms.cs</c>), which the settings routes use too; a failed check throws the validation
/// errors as <c>$app.save</c> does, any other failure its Go error.
/// </summary>
internal static class FormsBinds
{
    static RecordUpsertForm U(object s) => (RecordUpsertForm)s;
    static TestEmailSendForm E(object s) => (TestEmailSendForm)s;
    static TestS3FilesystemForm S3(object s) => (TestS3FilesystemForm)s;
    static AppleClientSecretCreateForm A(object s) => (AppleClientSecretCreateForm)s;

    static JSValue Done(Action action)
    {
        action();
        return JSValue.Undefined;
    }

    static readonly GoType RecordUpsertType = new("RecordUpsert", [],
    [
        // deprecated in PocketBase: a dry save without hooks, taken back after the callback(txApp, record)
        new("drySubmit", 1, (vm, s, a) =>
        {
            var fn = JsVm.Arg(a, 0);
            var pump = new JsCallbackPump();
            pump.Wait(U(s).DrySubmitAsync(!vm.IsFunction(fn) ? null : (app, record) => pump.Invoke(() =>
            {
                var appValue = vm.ToJs(app);
                var recordValue = vm.ToJs(record);
                var result = JSValue.Undefined;
                try
                {
                    result = vm.CallBack(fn, JSValue.Undefined, appValue, recordValue);
                    if (vm.GetHost(result) is Exception error) throw error;
                }
                finally
                {
                    vm.Free(appValue);
                    vm.Free(recordValue);
                    vm.Free(result);
                }
            })));
            return JSValue.Undefined;
        }),
        new("grantManagerAccess", 0, (_, s, _) => Done(U(s).GrantManagerAccess)),
        new("grantSuperuserAccess", 0, (_, s, _) => Done(U(s).GrantSuperuserAccess)),
        new("hasManageAccess", 0, (_, s, _) => JSValue.Bool(U(s).HasManageAccess())),
        new("load", 1, (vm, s, a) =>
        {
            U(s).Load(Data(vm, JsVm.Arg(a, 0)));
            return JSValue.Undefined;
        }),
        new("resetAccess", 0, (_, s, _) => Done(U(s).ResetAccess)),
        new("setApp", 1, (vm, s, a) =>
        {
            U(s).App = Param<SmrutiApp>(vm, JsVm.Arg(a, 0), "core.App");
            return JSValue.Undefined;
        }),
        new("setRecord", 1, (vm, s, a) =>
        {
            // goja names the pointer's element type
            U(s).Record = Param<Rec>(vm, JsVm.Arg(a, 0), "core.Record");
            return JSValue.Undefined;
        }),
        new("submit", 0, (_, s, _) => Done(() => CoreBinds.Wait(U(s).SubmitAsync()))),
    ]);

    static readonly GoType TestEmailSendType = new("TestEmailSend",
    [
        new("email", (vm, s) => vm.NewString(E(s).Email), (vm, s, v) => E(s).Email = FilesystemBinds.Str(vm, v)),
        new("template", (vm, s) => vm.NewString(E(s).Template), (vm, s, v) => E(s).Template = FilesystemBinds.Str(vm, v)),
        new("collection", (vm, s) => vm.NewString(E(s).Collection), (vm, s, v) => E(s).Collection = FilesystemBinds.Str(vm, v)),
    ],
    [
        new("submit", 0, (_, s, _) => Done(() => CoreBinds.Wait(E(s).SubmitAsync()))),
        new("validate", 0, (_, s, _) => Done(E(s).Validate)),
    ]);

    static readonly GoType TestS3FilesystemType = new("TestS3Filesystem",
    [
        new("filesystem", (vm, s) => vm.NewString(S3(s).Filesystem), (vm, s, v) => S3(s).Filesystem = FilesystemBinds.Str(vm, v)),
    ],
    [
        new("submit", 0, (_, s, _) => Done(() => CoreBinds.Wait(S3(s).SubmitAsync()))),
        new("validate", 0, (_, s, _) => Done(S3(s).Validate)),
    ]);

    static readonly GoType AppleClientSecretCreateType = new("AppleClientSecretCreate",
    [
        new("clientId", (vm, s) => vm.NewString(A(s).ClientId), (vm, s, v) => A(s).ClientId = FilesystemBinds.Str(vm, v)),
        new("teamId", (vm, s) => vm.NewString(A(s).TeamId), (vm, s, v) => A(s).TeamId = FilesystemBinds.Str(vm, v)),
        new("keyId", (vm, s) => vm.NewString(A(s).KeyId), (vm, s, v) => A(s).KeyId = FilesystemBinds.Str(vm, v)),
        new("privateKey", (vm, s) => vm.NewString(A(s).PrivateKey), (vm, s, v) => A(s).PrivateKey = FilesystemBinds.Str(vm, v)),
        new("duration", (_, s) => JSValue.Number(A(s).Duration), (vm, s, v) => A(s).Duration = SecurityBinds.GoInt64(vm, v)),
    ],
    [
        new("submit", 0, (vm, s, _) => vm.NewString(A(s).Submit())),
        new("validate", 0, (_, s, _) => Done(A(s).Validate)),
    ]);

    static readonly JsClass<RecordUpsertForm> RecordUpsertClass = Struct<RecordUpsertForm>(RecordUpsertType);
    static readonly JsClass<TestEmailSendForm> TestEmailSendClass = Struct<TestEmailSendForm>(TestEmailSendType);
    static readonly JsClass<TestS3FilesystemForm> TestS3FilesystemClass = Struct<TestS3FilesystemForm>(TestS3FilesystemType);
    static readonly JsClass<AppleClientSecretCreateForm> AppleClientSecretCreateClass = Struct<AppleClientSecretCreateForm>(AppleClientSecretCreateType);

    public static void Bind(JsRuntime rt)
    {
        CoreBinds.Constructor(rt, "AppleClientSecretCreateForm", 0, AppleClientSecretCreateClass,
            (v, a) => new AppleClientSecretCreateForm(Factory<SmrutiApp>(v, JsVm.Arg(a, 0), "core.App")));
        CoreBinds.Constructor(rt, "RecordUpsertForm", 0, RecordUpsertClass,
            (v, a) => new RecordUpsertForm(Factory<SmrutiApp>(v, JsVm.Arg(a, 0), "core.App"), Factory<Rec>(v, JsVm.Arg(a, 1), "*core.Record")));
        CoreBinds.Constructor(rt, "TestEmailSendForm", 0, TestEmailSendClass,
            (v, a) => new TestEmailSendForm(Factory<SmrutiApp>(v, JsVm.Arg(a, 0), "core.App")));
        CoreBinds.Constructor(rt, "TestS3FilesystemForm", 0, TestS3FilesystemClass,
            (v, a) => new TestS3FilesystemForm(Factory<SmrutiApp>(v, JsVm.Arg(a, 0), "core.App")));
    }

    // registerFactoryAsConstructor: a nullish argument is the parameter's zero value (nil), and a value of another type
    // makes reflect's Call panic
    static T? Factory<T>(JsVm vm, JSValue v, string goType) where T : class
    {
        if (v.IsNullish) return null;
        if (vm.GetHost(v) is T host) return host;
        throw new GoPanicException("reflect: Call using " + ExportedType(vm, v) + " as type " + goType);
    }

    // a method's parameter: nil for nullish, goja's conversion error for another type
    static T? Param<T>(JsVm vm, JSValue v, string goType) where T : class
    {
        if (v.IsNullish) return null;
        if (vm.GetHost(v) is T host) return host;
        throw SecurityBinds.Param(0, "could not convert " + SecurityBinds.GoString(vm, v) + " to " + goType);
    }

    // Load's map[string]any: a plain object's entries in their order
    static Dictionary<string, object?> Data(JsVm vm, JSValue v)
    {
        if (v.IsNullish) return [];
        if (JsConvert.Export(vm, v) is Dictionary<string, object?> map) return map;
        throw SecurityBinds.Param(0, "could not convert " + SecurityBinds.GoString(vm, v) + " to map[string]interface {}");
    }

    // the Go type of what goja exports (an int64 the factory turns into an int)
    static string ExportedType(JsVm vm, JSValue v) => JsConvert.Export(vm, v) switch
    {
        string => "string",
        long => "int",
        double => "float64",
        bool => "bool",
        Dictionary<string, object?> => "map[string]interface {}",
        List<object?> => "[]interface {}",
        DateTime => "time.Time",
        Rec => "*core.Record",
        Collection => "*core.Collection",
        SmrutiApp => "*pocketbase.PocketBase",
        var o => "*" + o?.GetType().Name,
    };
}
