// Case "name" of tests/migrations/migrations.mjs; host/migrations/1700000009_bad_name.cs is the same migration in C#.
migrate((app) => {
  app.save(new Collection({ type: "base", name: "mig bad" }));
}, null);
