using System.Runtime.CompilerServices;
using SmrutiBase;

// Case "name" of tests/migrations/migrations.mjs; ../../pb_migrations/1700000009_bad_name.js is the same migration for PocketBase.
internal static class Migration_1700000009_bad_name
{
    [ModuleInitializer]
    internal static void Register()
    {
        if (!Cases.Has("name")) return;
        Migrations.Register(async app =>
        {
            await app.SaveAsync(new Collection { Type = "base", Name = "mig bad" });
        }, null);
    }
}
