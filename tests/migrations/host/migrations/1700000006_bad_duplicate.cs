using System.Runtime.CompilerServices;
using SmrutiBase;

// Case "dup" of tests/migrations/migrations.mjs; ../../pb_migrations/1700000006_bad_duplicate.js is the same migration for PocketBase.
internal static class Migration_1700000006_bad_duplicate
{
    [ModuleInitializer]
    internal static void Register()
    {
        if (!Cases.Has("dup")) return;
        Migrations.Register(async app =>
        {
            await app.SaveAsync(new Collection { Type = "base", Name = "mig_tmp" });
            await app.SaveAsync(new Collection { Type = "base", Name = "mig_posts" });
        }, null);
    }
}
