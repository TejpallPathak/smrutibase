// Case "posts" of tests/migrations/migrations.mjs; host/migrations/1700000001_create_posts.cs is the same migration in C#.
migrate((app) => {
  app.save(new Collection({ type: "base", name: "mig_posts", fields: [{ name: "title", type: "text" }, { name: "views", type: "number" }] }));
}, (app) => {
  app.delete(app.findCollectionByNameOrId("mig_posts"));
});
