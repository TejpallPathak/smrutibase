// Verifies SmrutiBase.MimeTypes, the C# port of github.com/gabriel-vasile/mimetype v1.4.16 that PocketBase uses to type
// uploads. vectors.json holds the library's own test table (mimetype_test.go, MIT License, Copyright (c) 2018 Gabriel Vasile):
// each case's bytes (the first 4096, base64) and the exact type string the Go library returns, charset included.
using System.Text.Json;
using SmrutiBase.MimeTypes;

var failures = 0;
void Check(bool ok, string what) { if (!ok) { failures++; Console.WriteLine("FAIL " + what); } }

var path = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "vectors.json");
if (!File.Exists(path)) path = "vectors.json";
using var doc = JsonDocument.Parse(File.ReadAllBytes(path));
var count = 0;
foreach (var c in doc.RootElement.EnumerateArray())
{
    var name = c.GetProperty("name").GetString()!;
    var data = Convert.FromBase64String(c.GetProperty("data").GetString()!);
    var want = c.GetProperty("mime").GetString()!;
    var got = MimeDetector.Detect(data).Mime;
    Check(got == want, $"{name}: want {want}, got {got}");
    var fromStream = (await MimeDetector.DetectAsync(new MemoryStream(data))).Mime;
    Check(fromStream == want, $"{name} (stream): want {want}, got {fromStream}");
    count++;
}

// MIME.Is: parameters are ignored, case doesn't matter, aliases count (mimetype's TestIs cases plus PocketBase's usage).
var png = MimeDetector.Detect([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
Check(png.Is("image/png") && png.Is("IMAGE/PNG") && png.Is("image/png; charset=utf-8") && !png.Is("image/jpeg"), "Is png");
var txt = MimeDetector.Detect("hello"u8);
Check(txt.Mime == "text/plain; charset=utf-8" && txt.Is("text/plain") && txt.Extension == ".txt", "Is text/plain with charset");
var gz = MimeDetector.Detect([0x1f, 0x8b, 0x08]);
Check(gz.Is("application/x-gzip") && gz.Extension == ".gz", "Is gzip alias");
Check(!png.Is("image/*") && !png.Is(""), "Is has no wildcards");
Check(MimeDetector.ParseMediaType(" Text/HTML ; charset=x") == "text/html" && MimeDetector.ParseMediaType("a b/c") == "" &&
      MimeDetector.ParseMediaType("image") == "image" && MimeDetector.ParseMediaType("image/") == "", "ParseMediaType");

Console.WriteLine(failures == 0 ? $"all checks passed ({count} detection cases)" : $"{failures} check(s) failed");
return failures == 0 ? 0 : 1;
