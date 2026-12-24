// Case "record" of tests/migrations/migrations.mjs; host/migrations/1700000007_bad_record.cs is the same migration in C#.
migrate((app) => {
  const c = new Collection({ type: "base", name: "mig_people", fields: [{ name: "e", type: "email" }, { name: "t", type: "text", required: true }] });
  app.save(c);
  const r = new Record(c);
  r.set("e", "x");
  app.save(r);
}, null);
