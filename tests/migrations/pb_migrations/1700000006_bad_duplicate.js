// Case "dup" of tests/migrations/migrations.mjs; host/migrations/1700000006_bad_duplicate.cs is the same migration in C#.
migrate((app) => {
  app.save(new Collection({ type: "base", name: "mig_tmp" }));
  app.save(new Collection({ type: "base", name: "mig_posts" }));
}, null);
