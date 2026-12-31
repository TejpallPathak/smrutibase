namespace SmrutiBase;

// The settings on the model layer, ported from PocketBase's core/settings_model.go (registerSettingsHooks) and
// core/settings_query.go (ReloadSettings): a save is a model save of the `_params` row "settings", checked in the
// OnModelValidate step, and a successful one reloads the settings, which fires OnSettingsReload.
public sealed partial class SmrutiApp
{
    /// <summary>The id of the settings' system handlers (PocketBase's systemHookIdSettings).</summary>
    internal const string SystemHookIdSettings = "__pbSettingsSystemHook__";

    private readonly Hook<SettingsReloadEvent> _onSettingsReload = new();

    /// <summary>
    /// Runs every time the settings are loaded from the database: at startup, after each save and after a restore.
    /// The new settings are in place once <c>e.Next()</c> returns.
    /// </summary>
    public Hook<SettingsReloadEvent> OnSettingsReload() => _onSettingsReload;

    /// <summary>Validates and saves the settings (PocketBase's <c>app.Save(settings)</c>); a saved copy becomes the current settings.</summary>
    public Task SaveAsync(AppSettings settings) => SaveModelAsync(settings, withValidations: true);

    /// <summary>Saves the settings without the validation step (PocketBase's <c>app.SaveNoValidate</c>).</summary>
    public Task SaveNoValidateAsync(AppSettings settings) => SaveModelAsync(settings, withValidations: false);

    /// <summary>Runs the settings' checks (PocketBase's <c>app.Validate</c>); throws <see cref="ValidationException"/>.</summary>
    public Task ValidateAsync(AppSettings settings) => ValidateModelAsync(settings);

    /// <summary>
    /// PocketBase's ReloadSettings: loads the stored settings through <see cref="OnSettingsReload"/>, or, when none are
    /// stored yet, saves the current ones (whose save then reloads them).
    /// </summary>
    public async Task ReloadSettingsAsync()
    {
        var asked = State.Settings.Ask();
        var stored = State.Settings.ReadStored();
        if (stored is null)
        {
            var settings = State.Settings.Current.Clone();
            settings.MarkAsNew(); // insert, even if the row was deleted by hand after the start
            await SaveAsync(settings);
            return;
        }
        await _onSettingsReload.Trigger(new SettingsReloadEvent { App = this }, e =>
        {
            e.App.State.Settings.Use(asked, stored);
            return Task.CompletedTask;
        });
    }

    private void RegisterSettingsHooks()
    {
        Task AfterSave(ModelEvent e) => e.Model is AppSettings ? AfterSaveAsync(e) : e.Next();
        async Task AfterSaveAsync(ModelEvent e)
        {
            await e.Next();
            // Reloaded from the database: the saved model may not be the app's own settings.
            await e.App.ReloadSettingsAsync();
        }
        _onModelAfterCreateSuccess.Bind(new() { Id = SystemHookIdSettings, Priority = -999, Func = AfterSave });
        _onModelAfterUpdateSuccess.Bind(new() { Id = SystemHookIdSettings, Priority = -999, Func = AfterSave });
        _onModelDelete.Bind(new()
        {
            Id = SystemHookIdSettings,
            Priority = -999,
            Func = e => e.Model is AppSettings ? throw new InvalidOperationException("the app params settings cannot be deleted") : e.Next(),
        });

        // A renamed collection keeps its rate limit rules ("posts:create" follows "posts").
        _onCollectionUpdate.Bind(new()
        {
            Id = SystemHookIdSettings,
            Priority = 99,
            Func = async e =>
            {
                var old = e.App.State.Collections.Find(e.Collection.Id)
                    ?? throw new InvalidOperationException("failed to retrieve old cached collection: sql: no rows in result set");
                await e.Next();
                if (old.Name == e.Collection.Name) return;
                var settings = e.App.State.Settings.Current.Clone();
                var changed = false;
                foreach (var rule in settings.RateLimits.Rules)
                    if (rule.Label.StartsWith(old.Name + ":", StringComparison.Ordinal))
                    {
                        rule.Label = e.Collection.Name + rule.Label[old.Name.Length..];
                        changed = true;
                    }
                if (changed) await e.App.SaveAsync(settings);
            },
        });

        // core/base.go: the log settings take effect at once (old and now unwanted entries go, and the space is
        // reclaimed when logging is off).
        _onSettingsReload.Bind(new()
        {
            Id = "__pbAppLoggerOnSettingsReload__",
            Func = async e =>
            {
                await e.Next();
                e.App.State.Logs.OnSettingsReload();
            },
        });
    }

    // Settings.PostValidate, the finalizer of OnModelValidate for the settings.
    private static Task ValidateSettings(AppSettings settings)
    {
        var errors = SettingsValidator.Validate(settings);
        return errors.IsEmpty ? Task.CompletedTask : throw new ValidationException(errors);
    }
}
