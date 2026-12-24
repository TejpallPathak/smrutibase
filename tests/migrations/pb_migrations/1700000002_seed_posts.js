// Case "seed" of tests/migrations/migrations.mjs; host/migrations/1700000002_seed_posts.cs is the same migration in C#.
migrate((app) => {
  const r = new Record(app.findCollectionByNameOrId("mig_posts"));
  r.set("title", "hello");
  r.set("views", 1);
  app.save(r);
}, null);
