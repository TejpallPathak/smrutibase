// Case "downfail" of tests/migrations/migrations.mjs; host/migrations/1700000010_down_fails.cs is the same migration in C#.
migrate((app) => {
  app.save(new Collection({ type: "base", name: "mig_df" }));
}, (app) => {
  app.save(new Collection({ type: "base", name: "mig_posts" }));
});
