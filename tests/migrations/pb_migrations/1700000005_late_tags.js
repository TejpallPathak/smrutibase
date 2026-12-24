// Case "late" of tests/migrations/migrations.mjs; host/migrations/1700000005_late_tags.cs is the same migration in C#.
migrate((app) => {
  const r = new Record(app.findCollectionByNameOrId("mig_tags"));
  r.set("label", "late");
  app.save(r);
}, null);
