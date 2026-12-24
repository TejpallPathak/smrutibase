using SmrutiBase.Jsvm.Binds;
using SmrutiBase.Jsvm.QuickJs;
using SmrutiBase.Jsvm.Runtime;

namespace SmrutiBase.Jsvm;

public sealed partial class JsvmPlugin
{
    // The migration files' VMs: each stays alive with the functions its migrate() registered, as goja's VM stays
    // referenced by the Go closures PocketBase registers.
    readonly List<JsRuntime> _migrationVms = [];

    /// <summary>
    /// PocketBase's registerMigrations: every file of the migrations folder (by name) runs once, now, in a VM of its
    /// own with PocketBase's BindCore and <c>__hooks</c>, but no <c>$app</c>, <c>$apis</c> or API error classes. Its
    /// <c>migrate(up, down)</c> registers the two functions as an app migration named after the file; <c>migrate
    /// up</c>, <c>migrate down</c> and <c>serve</c> call them later with the transaction's app.
    /// </summary>
    void RegisterMigrations()
    {
        var files = FilesContent(_config.MigrationsDir, _config.MigrationsFilesPattern);
        if (files.Count == 0) return;

        var absHooksDir = GoFilepath.Abs(_config.HooksDir);
        var registry = new RequireRegistry(); // shared by the migration VMs, as PocketBase shares its registry
        NodeModules.Register(registry);
        var templateRegistry = new TemplateRegistry(); // $template, one for all the migration VMs

        foreach (var (file, content) in files)
        {
            var rt = new JsRuntime(s_vmOptions);
            _migrationVms.Add(rt);
            registry.Enable(rt);
            NodeModules.Enable(rt);
            CoreBinds.BindCore(rt, templateRegistry);
            rt.SetGlobal("__hooks", absHooksDir);
            rt.SetFunction("migrate", 2, (vm, _, args) =>
            {
                var up = MigrationFunction(rt, JsVm.Arg(args, 0));
                var down = MigrationFunction(rt, JsVm.Arg(args, 1));
                Migrations.App.Register(up, down, file);
                return JSValue.Undefined;
            });
            _config.OnInit?.Invoke(rt);

            if (RunScript(rt, content) is { } failed)
                throw new MigrationLoadException("failed to run migration " + file + ": " + failed.Text, failed.Error);
        }
    }

    // goja's conversion of a JS function to func(txApp core.App) error: null or undefined is no function (the
    // migration does nothing that way); a thrown error is the migration's error, as is a returned Go error.
    static Func<SmrutiApp, Task>? MigrationFunction(JsRuntime rt, JSValue value)
    {
        var vm = rt.Vm;
        if (value.IsNullish) return null;
        if (!vm.IsFunction(value))
            throw new JsErrorException(JsErrorKind.TypeError, "could not convert function call parameter " + vm.ToNetString(value) + " to func(core.App) error");
        var fn = vm.Dup(value);
        return txApp =>
        {
            var app = vm.ToJs(txApp);
            try
            {
                var result = vm.Call(fn, JSValue.Undefined, app);
                try
                {
                    if (vm.GetHost(result) is Exception error) throw error;
                }
                finally
                {
                    vm.Free(result);
                }
            }
            finally
            {
                vm.Free(app);
            }
            return Task.CompletedTask;
        };
    }
}

/// <summary>A migration file that failed to run when the plugin registered it.</summary>
internal sealed class MigrationLoadException(string message, Exception inner) : Exception(message, inner);
