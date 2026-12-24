using System.Runtime.CompilerServices;
using SmrutiBase;

// Case "view" of tests/migrations/migrations.mjs; ../../pb_migrations/1700000008_bad_view.js is the same migration for PocketBase.
internal static class Migration_1700000008_bad_view
{
    [ModuleInitializer]
    internal static void Register()
    {
        if (!Cases.Has("view")) return;
        Migrations.Register(async app =>
        {
            await app.SaveAsync(new Collection { Type = "view", Name = "mig_view", ViewQuery = "select nope" });
        }, null);
    }
}
