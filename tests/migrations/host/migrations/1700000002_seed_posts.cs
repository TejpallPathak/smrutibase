using System.Runtime.CompilerServices;
using SmrutiBase;

// Case "seed" of tests/migrations/migrations.mjs; ../../pb_migrations/1700000002_seed_posts.js is the same migration for PocketBase.
internal static class Migration_1700000002_seed_posts
{
    [ModuleInitializer]
    internal static void Register()
    {
        if (!Cases.Has("seed")) return;
        Migrations.Register(async app =>
        {
            var r = Rec.New(Cases.Find(app, "mig_posts"));
            r.Set("title", "hello");
            r.Set("views", 1);
            await app.SaveAsync(r);
        }, null);
    }
}
