using System.Runtime.CompilerServices;
using SmrutiBase;

// Case "downfail" of tests/migrations/migrations.mjs; ../../pb_migrations/1700000010_down_fails.js is the same migration for PocketBase.
internal static class Migration_1700000010_down_fails
{
    [ModuleInitializer]
    internal static void Register()
    {
        if (!Cases.Has("downfail")) return;
        Migrations.Register(async app =>
        {
            await app.SaveAsync(new Collection { Type = "base", Name = "mig_df" });
        }, async app =>
        {
            await app.SaveAsync(new Collection { Type = "base", Name = "mig_posts" });
        });
    }
}
