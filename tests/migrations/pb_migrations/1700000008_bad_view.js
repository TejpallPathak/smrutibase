// Case "view" of tests/migrations/migrations.mjs; host/migrations/1700000008_bad_view.cs is the same migration in C#.
migrate((app) => {
  app.save(new Collection({ type: "view", name: "mig_view", viewQuery: "select nope" }));
}, null);
