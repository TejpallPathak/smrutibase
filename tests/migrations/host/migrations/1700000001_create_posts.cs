using System.Runtime.CompilerServices;
using SmrutiBase;

// Case "posts" of tests/migrations/migrations.mjs; ../../pb_migrations/1700000001_create_posts.js is the same migration for PocketBase.
internal static class Migration_1700000001_create_posts
{
    [ModuleInitializer]
    internal static void Register()
    {
        if (!Cases.Has("posts")) return;
        Migrations.Register(async app =>
        {
            await app.SaveAsync(new Collection { Type = "base", Name = "mig_posts", Fields = [new Field { Name = "title", Type = "text" }, new Field { Name = "views", Type = "number" }] });
        }, async app =>
        {
            await app.DeleteAsync(Cases.Find(app, "mig_posts"));
        });
    }
}
