using System.Runtime.CompilerServices;
using SmrutiBase;

// Case "tags" of tests/migrations/migrations.mjs; ../../pb_migrations/1700000004_create_tags.js is the same migration for PocketBase.
internal static class Migration_1700000004_create_tags
{
    [ModuleInitializer]
    internal static void Register()
    {
        if (!Cases.Has("tags")) return;
        Migrations.Register(async app =>
        {
            await app.SaveAsync(new Collection { Type = "base", Name = "mig_tags", Fields = [new Field { Name = "label", Type = "text" }] });
        }, async app =>
        {
            await app.DeleteAsync(Cases.Find(app, "mig_tags"));
        });
    }
}
