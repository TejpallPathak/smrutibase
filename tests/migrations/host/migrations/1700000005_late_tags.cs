using System.Runtime.CompilerServices;
using SmrutiBase;

// Case "late" of tests/migrations/migrations.mjs; ../../pb_migrations/1700000005_late_tags.js is the same migration for PocketBase.
internal static class Migration_1700000005_late_tags
{
    [ModuleInitializer]
    internal static void Register()
    {
        if (!Cases.Has("late")) return;
        Migrations.Register(async app =>
        {
            var r = Rec.New(Cases.Find(app, "mig_tags"));
            r.Set("label", "late");
            await app.SaveAsync(r);
        }, null);
    }
}
