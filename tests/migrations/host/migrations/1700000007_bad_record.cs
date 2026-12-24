using System.Runtime.CompilerServices;
using SmrutiBase;

// Case "record" of tests/migrations/migrations.mjs; ../../pb_migrations/1700000007_bad_record.js is the same migration for PocketBase.
internal static class Migration_1700000007_bad_record
{
    [ModuleInitializer]
    internal static void Register()
    {
        if (!Cases.Has("record")) return;
        Migrations.Register(async app =>
        {
            var c = new Collection { Type = "base", Name = "mig_people", Fields = [new Field { Name = "e", Type = "email" }, new Field { Name = "t", Type = "text", Required = true }] };
            await app.SaveAsync(c);
            var r = Rec.New(Cases.Find(app, "mig_people"));
            r.Set("e", "x");
            await app.SaveAsync(r);
        }, null);
    }
}
