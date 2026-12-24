// Case "tags" of tests/migrations/migrations.mjs; host/migrations/1700000004_create_tags.cs is the same migration in C#.
migrate((app) => {
  app.save(new Collection({ type: "base", name: "mig_tags", fields: [{ name: "label", type: "text" }] }));
}, (app) => {
  app.delete(app.findCollectionByNameOrId("mig_tags"));
});
