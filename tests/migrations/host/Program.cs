using SmrutiBase;

// The migrations suite's SmrutiBase program: the migrations in migrations/*.cs register themselves from module
// initializers, as a developer's would. MIG_CASES (a comma list) turns on the optional ones, as the suite copies the
// matching .js files into PocketBase's migrations folder. Keep migrations/*.cs and ../pb_migrations/*.js in step.
return await new SmrutiApp(args).StartAsync();

internal static class Cases
{
    private static readonly HashSet<string> On =
        [.. (Environment.GetEnvironmentVariable("MIG_CASES") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];

    /// <summary>Whether the optional migration <paramref name="name"/> is in this run.</summary>
    public static bool Has(string name) => On.Contains(name);

    /// <summary>PocketBase's findCollectionByNameOrId, which fails when the collection is missing.</summary>
    public static Collection Find(SmrutiApp app, string nameOrId) =>
        app.FindCollectionByNameOrId(nameOrId) ?? throw new InvalidOperationException("sql: no rows in result set");
}
