using System.Runtime.CompilerServices;
using SmrutiBase;

namespace CustomServer.Migrations;

// A migration, as in PocketBase: `serve` applies the pending ones before it starts listening (the _migrations table
// records each by its file name, which also sets their order), and `custom-server migrate down` reverts the last one.
// `custom-server migrate create <name>` writes a new file like this one. Never change a migration once it has run
// somewhere: add a new one.
internal static class CreateMemos
{
    [ModuleInitializer]
    internal static void Register() => SmrutiBase.Migrations.Register(async app =>
    {
        var users = app.FindCollectionByNameOrId("users") ?? throw new InvalidOperationException("the users collection is missing");
        await app.SaveAsync(new Collection
        {
            Type = "base",
            Name = "memos",
            // Only signed-in users, each seeing and changing only their own memos.
            ListRule = "owner = @request.auth.id",
            ViewRule = "owner = @request.auth.id",
            CreateRule = "@request.auth.id != '' && owner = @request.auth.id",
            UpdateRule = "owner = @request.auth.id && @request.body.owner:isset = false",
            DeleteRule = "owner = @request.auth.id",
            Fields =
            [
                new Field { Name = "title", Type = "text", Required = true, Max = 200 },
                new Field { Name = "body", Type = "text" },
                new Field { Name = "words", Type = "number", OnlyInt = true },
                new Field { Name = "owner", Type = "relation", CollectionId = users.Id, MaxSelect = 1, Required = true, CascadeDelete = true },
                new Field { Name = "created", Type = "autodate", OnCreate = true },
                new Field { Name = "updated", Type = "autodate", OnCreate = true, OnUpdate = true },
            ],
        });
    }, async app =>
    {
        if (app.FindCollectionByNameOrId("memos") is { } memos) await app.DeleteAsync(memos);
    });
}
