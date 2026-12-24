using System.Runtime.CompilerServices;
using SmrutiBase;

// Case "nullup" of tests/migrations/migrations.mjs; ../../pb_migrations/1700000003_null_up.js is the same migration for PocketBase.
internal static class Migration_1700000003_null_up
{
    [ModuleInitializer]
    internal static void Register()
    {
        if (!Cases.Has("nullup")) return;
        Migrations.Register(null, null);
    }
}
