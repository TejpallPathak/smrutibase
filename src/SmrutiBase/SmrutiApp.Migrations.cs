namespace SmrutiBase;

// PocketBase's RunSystemMigrations, RunAppMigrations and RunAllMigrations (core/base.go).
public sealed partial class SmrutiApp
{
    /// <summary>Applies the pending system migrations (<see cref="Migrations.System"/>); every bootstrap does this.</summary>
    public async Task RunSystemMigrationsAsync()
    {
        await new MigrationsRunner(this, Migrations.System).UpAsync();
        if (PocketBaseData.MadeBy(this)) await new MigrationsRunner(this, PocketBaseData.Migrations).UpAsync();
        else await PocketBaseData.MarkAppliedAsync(this);
    }

    /// <summary>Applies the pending app migrations (<see cref="Migrations.App"/>).</summary>
    public Task RunAppMigrationsAsync() => new MigrationsRunner(this, Migrations.App).UpAsync();

    /// <summary>Applies the pending system and app migrations in one run; <c>serve</c> does this before it listens.</summary>
    public Task RunAllMigrationsAsync() => new MigrationsRunner(this, AllMigrations()).UpAsync();

    // The system migrations, then the app's (copies, so their reapply conditions are dropped, as in PocketBase).
    internal static MigrationsList AllMigrations()
    {
        var list = new MigrationsList();
        list.Copy(Migrations.System);
        list.Copy(Migrations.App);
        return list;
    }
}
