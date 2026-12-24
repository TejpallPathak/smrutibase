#:property TargetFramework=net11.0
#:property PublishAot=false
#:property Nullable=enable
#:property InvariantGlobalization=true

// Fair benchmark: identical HTTP traffic against PocketBase and the .NET prototype, interleaved rounds, medians.
// Usage: dotnet run tests/bench/bench.cs -- --pb=<pocketbase exe> --sb=<smrutibase exe> [--rounds=5] [--seconds=4] [--out=results.json]
//        [--names=A,B] relabels the two columns, e.g. to compare two SmrutiBase builds (SmrutiBase accepts PocketBase's flags).
//        [--only=text] runs only the scenarios whose name contains the text (realtime: --only=realtime); seeding always runs.
//        [--hooks=<dir>] gives both servers this JS hooks folder (--hooksDir), [--hooksA=<dir>] or [--hooksB=<dir>] only the
//        first or the second column. With hooks on both, two JS route scenarios run (tests/bench/hooks/bench.pb.js); with
//        hooks on either, "view own user record" runs on both, with that file's no-op onRecordViewRequest where given.
//        [--rateLimits=A|B|both] turns the rate limiter on in the first, the second or both columns, right after the
//        superuser signs in: PocketBase's 4 default rules, each allowing 1,000,000,000 requests, so the limiter runs on
//        every request and never refuses one. All requests come from 127.0.0.1, so they share one counter per rule.
//        [--memory] adds each scenario's own peak working set (and private bytes on Windows), to see which one sets the peak.
//        [--cpus=4] runs the servers on the first 4 logical CPUs only, as on a small server, and the load on the others
//        (the server sees that many processors). Windows and Linux.
//        [--envA=NAME=value[;NAME=value]] [--envB=...] environment variables for the first or the second column's server.
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

var opts = args.Where(a => a.StartsWith("--")).Select(a => a[2..].Split('=', 2)).ToDictionary(p => p[0], p => p.Length > 1 ? p[1] : "true");
var exes = new Dictionary<string, string> { ["PocketBase"] = Path.GetFullPath(opts["pb"]), [".NET"] = Path.GetFullPath(opts["sb"]) };
var rounds = int.Parse(opts.GetValueOrDefault("rounds", "5"));
var seconds = double.Parse(opts.GetValueOrDefault("seconds", "4"), System.Globalization.CultureInfo.InvariantCulture);
var seedNotes = int.Parse(opts.GetValueOrDefault("notes", "20000"));
var rtClients = int.Parse(opts.GetValueOrDefault("rtClients", "1000"));
var only = opts.GetValueOrDefault("only");
var outPath = opts.GetValueOrDefault("out", "bench-results.json");
var label = new Dictionary<string, string> { ["PocketBase"] = "PocketBase", [".NET"] = ".NET" };
if (opts.TryGetValue("names", out var names)) (label["PocketBase"], label[".NET"]) = (names.Split(',')[0], names.Split(',')[1]);
string? HooksOption(string key) => opts.TryGetValue(key, out var d) || opts.TryGetValue("hooks", out d) ? Path.GetFullPath(d) : null;
var hooks = new Dictionary<string, string?> { ["PocketBase"] = HooksOption("hooksA"), [".NET"] = HooksOption("hooksB") };
var anyHooks = hooks.Values.Any(h => h is not null);
var bothHooks = hooks.Values.All(h => h is not null);
foreach (var (k, v) in hooks) if (v is not null) Console.WriteLine($"{label[k]}: JS hooks from {v}");
var rateLimitsOpt = opts.GetValueOrDefault("rateLimits");
if (rateLimitsOpt is not (null or "A" or "B" or "both")) throw new ArgumentException("--rateLimits takes A, B or both");
var rateLimits = new Dictionary<string, bool> { ["PocketBase"] = rateLimitsOpt is "A" or "both", [".NET"] = rateLimitsOpt is "B" or "both" };
foreach (var (k, v) in rateLimits) if (v) Console.WriteLine($"{label[k]}: rate limits on (4 rules, never reached)");

var memory = opts.ContainsKey("memory");
var cpus = int.Parse(opts.GetValueOrDefault("cpus", "0"));
var allCpus = Environment.ProcessorCount;
if (cpus > 0) Console.WriteLine($"Servers limited to {cpus} logical CPUs");
Dictionary<string, string> EnvOption(string key) => opts.TryGetValue(key, out var v)
    ? v.Split(';', StringSplitOptions.RemoveEmptyEntries).Select(p => p.Split('=', 2)).ToDictionary(p => p[0], p => p[1]) : [];
var envs = new Dictionary<string, Dictionary<string, string>> { ["PocketBase"] = EnvOption("envA"), [".NET"] = EnvOption("envB") };
foreach (var (k, v) in envs) foreach (var (n, x) in v) Console.WriteLine($"{label[k]}: {n}={x}");

Console.WriteLine($"Machine: {Environment.ProcessorCount} logical CPUs, {System.Runtime.InteropServices.RuntimeInformation.OSDescription}, {System.Runtime.InteropServices.RuntimeInformation.OSArchitecture}");
foreach (var (k, v) in exes) Console.WriteLine($"{label[k]}: {v} ({new FileInfo(v).Length / 1048576.0:F1} MB)");

var all = new List<Dictionary<string, double>>();
var order = new List<string>();
for (var r = 0; r < rounds; r++)
    order.AddRange(r % 2 == 0 ? ["PocketBase", ".NET"] : [".NET", "PocketBase"]);
var results = new Dictionary<string, List<Dictionary<string, double>>> { ["PocketBase"] = [], [".NET"] = [] };
var round = 0;
foreach (var name in order)
{
    round++;
    Console.WriteLine($"\n=== Round {(round + 1) / 2}: {label[name]} ===");
    var m = await RunRound(name, exes[name]);
    results[name].Add(m);
    foreach (var (k, v) in m) Console.WriteLine($"  {k,-44} {v,12:F1}");
}

// Medians
var keys = results["PocketBase"][0].Keys.ToList();
Console.WriteLine($"\n| Metric (median of {rounds}) | {label["PocketBase"]} | {label[".NET"]} | {label[".NET"]} vs {label["PocketBase"]} |\n|---|---|---|---|");
var summary = new Dictionary<string, object>();
foreach (var k in keys)
{
    var pb = Median(results["PocketBase"].Select(x => x[k]));
    var sb = Median(results[".NET"].Select(x => x[k]));
    var lowerIsBetter = k.Contains("ms") || k.Contains("MB") || k.Contains("CPU") || k.Contains("latency");
    var ratio = pb == 0 ? double.NaN : sb / pb;
    var verdict = double.IsNaN(ratio) ? "" : Math.Abs(ratio - 1) < 0.005 ? "same"
        : lowerIsBetter ? (ratio < 1 ? $"{1 / ratio:F2}x better" : $"{ratio:F2}x worse") : (ratio > 1 ? $"{ratio:F2}x better" : $"{1 / ratio:F2}x worse");
    Console.WriteLine($"| {k} | {pb:F1} | {sb:F1} | {verdict} |");
    summary[k] = new { pb, sb };
}
await File.WriteAllTextAsync(outPath, JsonSerializer.Serialize(new { machine = Environment.ProcessorCount, os = System.Runtime.InteropServices.RuntimeInformation.OSDescription, rounds, seconds, results, summary }, new JsonSerializerOptions { WriteIndented = true }));
Console.WriteLine($"\nWrote {outPath}");
return;

static double Median(IEnumerable<double> values)
{
    var a = values.Order().ToArray();
    return a.Length == 0 ? 0 : a.Length % 2 == 1 ? a[a.Length / 2] : (a[a.Length / 2 - 1] + a[a.Length / 2]) / 2;
}

void SetCpus(bool server)
{
    if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("--cpus needs Windows or Linux");
    var few = (1L << cpus) - 1;
    using var self = Process.GetCurrentProcess();
    self.ProcessorAffinity = (nint)(server ? few : (Environment.ProcessorCount < 64 ? (1L << allCpus) - 1 : -1) & ~few);
}

async Task<Dictionary<string, double>> RunRound(string name, string exe)
{
    var m = new Dictionary<string, double>();
    var dataDir = Directory.CreateTempSubdirectory("bench-").FullName;
    var port = FreePort();
    var baseUrl = $"http://127.0.0.1:{port}";
    var email = "admin@example.test";
    var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(12));
    RunToEnd(exe, ["superuser", "create", email, password, $"--dir={dataDir}"]);

    var psi = new ProcessStartInfo(exe) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
    foreach (var a in new[] { "serve", $"--http=127.0.0.1:{port}", $"--dir={dataDir}", "--dev=false", "--automigrate=false" }) psi.ArgumentList.Add(a);
    // Both read hooks and migrations from folders inside the data folder (none there), unless hooks are given.
    var prefix = name == "PocketBase" ? "pb" : "sb";
    psi.ArgumentList.Add($"--hooksDir={hooks[name] ?? Path.Combine(dataDir, prefix + "_hooks")}");
    psi.ArgumentList.Add($"--migrationsDir={Path.Combine(dataDir, prefix + "_migrations")}");
    foreach (var (k, v) in envs[name]) psi.Environment[k] = v;
    var sw = Stopwatch.StartNew();
    // a child starts with its parent's CPUs, so the server's runtime sees only those from the start
    if (cpus > 0) SetCpus(true);
    using var proc = Process.Start(psi)!;
    if (cpus > 0) SetCpus(false);
    proc.OutputDataReceived += (_, _) => { };
    proc.ErrorDataReceived += (_, e) => { if (e.Data is { Length: > 0 } d && d.Contains("error", StringComparison.OrdinalIgnoreCase)) Console.Error.WriteLine($"  [{name}] {d}"); };
    proc.BeginOutputReadLine();
    proc.BeginErrorReadLine();

    using var http = new HttpClient(new SocketsHttpHandler { MaxConnectionsPerServer = int.MaxValue, PooledConnectionLifetime = Timeout.InfiniteTimeSpan, UseProxy = false, AutomaticDecompression = DecompressionMethods.None })
    { BaseAddress = new Uri(baseUrl), Timeout = TimeSpan.FromSeconds(60) };
    try
    {
        // Startup: process start -> first 200 from /api/health (polling the listener table avoids connect stalls on Windows).
        while (true)
        {
            if (proc.HasExited) throw new Exception($"{name} exited during startup");
            if (IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(e => e.Port == port))
            {
                try { if ((await http.GetAsync("/api/health")).IsSuccessStatusCode) break; } catch { }
            }
            if (sw.Elapsed > TimeSpan.FromSeconds(30)) throw new Exception($"{name} did not start");
            await Task.Delay(2);
        }
        m["startup ms"] = sw.Elapsed.TotalMilliseconds;
        await Task.Delay(1500);
        proc.Refresh();
        m["idle memory (fresh) MB"] = proc.WorkingSet64 / 1048576.0;
        if (OperatingSystem.IsWindows()) m["idle private bytes (fresh) MB"] = proc.PrivateMemorySize64 / 1048576.0;

        long peak = 0, part = 0, partPrivate = 0;
        // the peak since the last call, for --memory
        void Part(string what)
        {
            var (ws, bytes) = (Interlocked.Exchange(ref part, 0), Interlocked.Exchange(ref partPrivate, 0));
            if (!memory) return;
            m[$"{what}: peak working set MB"] = ws / 1048576.0;
            if (OperatingSystem.IsWindows()) m[$"{what}: peak private bytes MB"] = bytes / 1048576.0;
        }
        using var sampler = new CancellationTokenSource();
        var sampling = Task.Run(async () =>
        {
            while (!sampler.IsCancellationRequested)
            {
                try
                {
                    proc.Refresh();
                    var now = proc.WorkingSet64;
                    peak = Math.Max(peak, now);
                    part = Math.Max(part, now);
                    partPrivate = Math.Max(partPrivate, proc.PrivateMemorySize64);
                }
                catch { }
                await Task.Delay(50);
            }
        });

        // ---- setup: superuser, schema (same JSON as tests/lib/servers.mjs), users ----
        var su = await Json(http, HttpMethod.Post, "/api/collections/_superusers/auth-with-password", $$"""{"identity":"{{email}}","password":"{{password}}"}""", null);
        var suToken = su.GetProperty("token").GetString()!;
        if (rateLimits[name])
            await Json(http, HttpMethod.Patch, "/api/settings", """{"rateLimits":{"enabled":true,"rules":[""" +
                """{"label":"*:auth","maxRequests":1000000000,"duration":3},{"label":"*:create","maxRequests":1000000000,"duration":5},""" +
                """{"label":"/api/batch","maxRequests":1000000000,"duration":1},{"label":"/api/","maxRequests":1000000000,"duration":10}]}}""", suToken);
        var schemaJson = await File.ReadAllTextAsync(opts.GetValueOrDefault("schema", Path.Combine("tests", "lib", "schema.json")));
        using (var schema = JsonDocument.Parse(schemaJson))
            foreach (var c in schema.RootElement.EnumerateArray())
                await Json(http, HttpMethod.Post, "/api/collections", c.GetRawText(), suToken);

        const int users = 10;
        var tokens = new string[users];
        var ids = new string[users];
        for (var i = 0; i < users; i++)
        {
            await Json(http, HttpMethod.Post, "/api/collections/users/records", $$"""{"email":"u{{i}}@example.test","password":"Password-123","passwordConfirm":"Password-123","name":"User {{i}}"}""", null);
            var auth = await Json(http, HttpMethod.Post, "/api/collections/users/auth-with-password", $$"""{"identity":"u{{i}}@example.test","password":"Password-123"}""", null);
            tokens[i] = auth.GetProperty("token").GetString()!;
            ids[i] = auth.GetProperty("record").GetProperty("id").GetString()!;
        }

        // ---- authenticated create: rule check + relation check + insert + request log (also seeds the data) ----
        var cpu0 = proc.TotalProcessorTime;
        var seeded = 0;
        var createLat = await Load(http, Math.Min(32, seedNotes), int.MaxValue, seedNotes, async (client, n) =>
        {
            var u = n % users;
            var body = $$"""{"title":"Note {{n}}","body":"Some text for note {{n}}","owner":"{{ids[u]}}","priority":{{n % 6}},"done":{{(n % 3 == 0 ? "true" : "false")}},"tags":["{{(n % 2 == 0 ? "work" : "home")}}"]}""";
            var res = await Send(client, HttpMethod.Post, "/api/collections/notes/records", body, tokens[u]);
            Interlocked.Increment(ref seeded);
            return res;
        });
        Report(m, $"create note (auth, rule, relation) x{seedNotes}", createLat, proc.TotalProcessorTime - cpu0);
        Part($"create note (auth, rule, relation) x{seedNotes}");

        var anyNote = (await Json(http, HttpMethod.Get, "/api/collections/notes/records?perPage=1&sort=created", null, tokens[0])).GetProperty("items")[0].GetProperty("id").GetString()!;
        var postBody = $$"""{"title":"Hello","author":"{{ids[0]}}","views":1}""";
        var post = (await Json(http, HttpMethod.Post, "/api/collections/posts/records", postBody, tokens[0])).GetProperty("id").GetString()!;
        for (var i = 0; i < 99; i++) await Json(http, HttpMethod.Post, "/api/collections/posts/records", postBody, tokens[0]);

        // file upload once, then serve
        var png = MakePng(64, 48);
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("with file"), "title");
        form.Add(new StringContent(ids[0]), "owner");
        var fileContent = new ByteArrayContent(png);
        fileContent.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        form.Add(fileContent, "attachment", "photo.png");
        using var upReq = new HttpRequestMessage(HttpMethod.Post, "/api/collections/notes/records") { Content = form };
        upReq.Headers.TryAddWithoutValidation("Authorization", tokens[0]);
        using var upRes = await http.SendAsync(upReq);
        using var upDoc = JsonDocument.Parse(await upRes.Content.ReadAsStringAsync());
        var fileNote = upDoc.RootElement.GetProperty("id").GetString()!;
        var fileName = upDoc.RootElement.GetProperty("attachment").GetString()!;
        var notesCollectionId = upDoc.RootElement.GetProperty("collectionId").GetString()!;

        await Task.Delay(3500); // let both servers flush their request-log batches
        proc.Refresh();
        m["idle memory after seeding MB"] = proc.WorkingSet64 / 1048576.0;
        m["disk: data + logs after seeding MB"] = Directory.EnumerateFiles(dataDir, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length) / 1048576.0;

        Part("after seeding");
        var dur = TimeSpan.FromSeconds(seconds);
        async Task Scenario(string label, int conc, Func<HttpClient, int, Task<int>> fn)
        {
            if (only is not null && !label.Contains(only, StringComparison.OrdinalIgnoreCase)) return;
            await Load(http, conc, 1, 0, fn, TimeSpan.FromSeconds(0.7)); // warm-up
            var c0 = proc.TotalProcessorTime;
            var lat = await Load(http, conc, int.MaxValue, 0, fn, dur);
            Report(m, label, lat, proc.TotalProcessorTime - c0);
            Part(label);
        }

        await Scenario("health", 32, (c, _) => Send(c, HttpMethod.Get, "/api/health", null, null));
        await Scenario("public view (guest)", 32, (c, _) => Send(c, HttpMethod.Get, $"/api/collections/posts/records/{post}", null, null));
        await Scenario("health with user token (token check)", 32, (c, _) => Send(c, HttpMethod.Get, "/api/health", null, tokens[0]));
        await Scenario("public view with user token", 32, (c, _) => Send(c, HttpMethod.Get, $"/api/collections/posts/records/{post}", null, tokens[0]));
        await Scenario("public list 20 (guest)", 32, (c, _) => Send(c, HttpMethod.Get, "/api/collections/posts/records?perPage=20&sort=-created", null, null));
        await Scenario("auth view own note", 32, (c, _) => Send(c, HttpMethod.Get, $"/api/collections/notes/records/{anyNote}", null, tokens[0]));
        await Scenario("auth list: filter+sort, 20 of ~2000", 32, (c, n) => Send(c, HttpMethod.Get,
            "/api/collections/notes/records?perPage=20&sort=-created&filter=" + Uri.EscapeDataString("done = false && priority >= 2"), null, tokens[n % users]));
        await Scenario("auth list: skipTotal", 32, (c, n) => Send(c, HttpMethod.Get,
            "/api/collections/notes/records?perPage=20&skipTotal=1&sort=-created&filter=" + Uri.EscapeDataString("done = false && priority >= 2"), null, tokens[n % users]));
        await Scenario("auth list with expand=owner", 32, (c, n) => Send(c, HttpMethod.Get,
            "/api/collections/notes/records?perPage=20&sort=-created&expand=owner", null, tokens[n % users]));
        await Scenario("auth update own note", 32, (c, n) => Send(c, HttpMethod.Patch, $"/api/collections/notes/records/{anyNote}", $$"""{"priority":{{n % 6}}}""", tokens[0]));
        await Scenario("file download (64x48 png)", 32, (c, _) => Send(c, HttpMethod.Get, $"/api/files/{notesCollectionId}/{fileNote}/{fileName}", null, null));
        await Scenario("password login (bcrypt cost 10)", Environment.ProcessorCount, (c, n) => Send(c, HttpMethod.Post,
            "/api/collections/users/auth-with-password", $$"""{"identity":"u{{n % users}}@example.test","password":"Password-123"}""", null));

        // JS hooks. 8 at a time, fewer than the 15 prewarmed VMs both servers keep by default (--hooksPool), so no call
        // waits for a VM to be made.
        if (anyHooks)
            await Scenario("view own user record (no-op JS hook where given), c8", 8, (c, n) => Send(c, HttpMethod.Get,
                $"/api/collections/users/records/{ids[n % users]}", null, tokens[n % users]));
        if (bothHooks)
        {
            await Scenario("JS route: e.string, c8", 8, (c, _) => Send(c, HttpMethod.Get, "/bench/js/string", null, null));
            await Scenario("JS route: e.json, c8", 8, (c, _) => Send(c, HttpMethod.Get, "/bench/js/json", null, null));
            await Scenario("JS route: $app.findRecordById + e.json, c8", 8, (c, _) => Send(c, HttpMethod.Get, $"/bench/js/find/{post}", null, null));
            await Scenario("JS route: find, set and $app.save a record, c8", 8, (c, n) => Send(c, HttpMethod.Post, $"/bench/js/save/{anyNote}/{n % 6}", null, null));
        }

        if (only is null || "realtime".Contains(only, StringComparison.OrdinalIgnoreCase))
        {
            await WaitForFreePorts(rtClients);
            var c0 = proc.TotalProcessorTime;
            var (p50, p99, delivered, expected) = await RealtimeFanOut(baseUrl, tokens, ids, rtClients, "notes", users);
            var cpu = proc.TotalProcessorTime - c0;
            m[$"realtime auth rule: {rtClients} clients, p50 latency ms"] = p50;
            m[$"realtime auth rule: {rtClients} clients, p99 latency ms"] = p99;
            m[$"realtime auth rule: delivered %"] = 100.0 * delivered / expected;
            await WaitForFreePorts(rtClients);
            c0 = proc.TotalProcessorTime;
            var (q50, q99, d2, e2) = await RealtimeFanOut(baseUrl, tokens, ids, rtClients, "posts", users);
            cpu += proc.TotalProcessorTime - c0;
            m[$"realtime public: {rtClients} clients, p50 latency ms"] = q50;
            m[$"realtime public: {rtClients} clients, p99 latency ms"] = q99;
            m[$"realtime public: delivered %"] = 100.0 * d2 / e2;
            m["realtime: server CPU ms (both runs)"] = cpu.TotalMilliseconds;
            Part("realtime (both runs)");
        }

        sampler.Cancel();
        await sampling;
        m["peak memory (working set) MB"] = peak / 1048576.0;
        return m;
    }
    finally
    {
        try { proc.Kill(entireProcessTree: true); await proc.WaitForExitAsync(); } catch { }
        for (var i = 0; i < 20; i++) { try { Directory.Delete(dataDir, true); break; } catch { await Task.Delay(100); } }
    }
}

static void Report(Dictionary<string, double> m, string label, (List<double> Lat, int Errors, TimeSpan Elapsed) r, TimeSpan cpu)
{
    var lat = r.Lat;
    lat.Sort();
    var rps = lat.Count / r.Elapsed.TotalSeconds;
    m[$"{label}: req/s"] = rps;
    m[$"{label}: p50 latency ms"] = lat.Count > 0 ? lat[lat.Count / 2] : 0;
    m[$"{label}: p99 latency ms"] = lat.Count > 0 ? lat[(int)(lat.Count * 0.99)] : 0;
    m[$"{label}: server CPU ms per 1k req"] = lat.Count > 0 ? cpu.TotalMilliseconds / lat.Count * 1000 : 0;
    if (r.Errors > 0) m[$"{label}: errors"] = r.Errors;
}

static async Task<(List<double> Lat, int Errors, TimeSpan Elapsed)> Load(HttpClient http, int concurrency, int maxPerWorker, int totalCount,
    Func<HttpClient, int, Task<int>> fn, TimeSpan? duration = null)
{
    var lat = new List<double>[concurrency];
    var errors = 0;
    var counter = -1;
    var sw = Stopwatch.StartNew();
    var end = duration is null ? TimeSpan.MaxValue : duration.Value;
    var tasks = Enumerable.Range(0, concurrency).Select(async w =>
    {
        var list = lat[w] = new List<double>(4096);
        while (sw.Elapsed < end)
        {
            var n = Interlocked.Increment(ref counter);
            if (totalCount > 0 && n >= totalCount) break;
            var t0 = Stopwatch.GetTimestamp();
            int status;
            try { status = await fn(http, n); } catch { status = 0; }
            if (status is >= 200 and < 300) list.Add(Stopwatch.GetElapsedTime(t0).TotalMilliseconds);
            else Interlocked.Increment(ref errors);
        }
    }).ToArray();
    await Task.WhenAll(tasks);
    return ([.. lat.SelectMany(x => x)], errors, sw.Elapsed);
}

static async Task<int> Send(HttpClient http, HttpMethod method, string url, string? json, string? token)
{
    using var req = new HttpRequestMessage(method, url);
    if (json is not null) req.Content = new StringContent(json, Encoding.UTF8, "application/json");
    if (token is not null) req.Headers.TryAddWithoutValidation("Authorization", token);
    using var res = await http.SendAsync(req, HttpCompletionOption.ResponseContentRead);
    return (int)res.StatusCode;
}

static async Task<JsonElement> Json(HttpClient http, HttpMethod method, string url, string? json, string? token)
{
    using var req = new HttpRequestMessage(method, url);
    if (json is not null) req.Content = new StringContent(json, Encoding.UTF8, "application/json");
    if (token is not null) req.Headers.TryAddWithoutValidation("Authorization", token);
    using var res = await http.SendAsync(req);
    var text = await res.Content.ReadAsStringAsync();
    if (!res.IsSuccessStatusCode) throw new Exception($"{method} {url} -> {(int)res.StatusCode} {text}");
    return text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone();
}

// Each realtime run opens about two connections per client (the SSE stream and its subscribe request), and each one the
// client closes keeps its local port in TIME_WAIT for a while (about 2 minutes on Windows, out of 16,384 ephemeral ports).
// Realtime runs a few seconds apart (--only=realtime) used them all up, and clients then failed to connect ("Only one
// usage of each socket address ..."). So wait, before each run, until enough ports are free again.
static async Task WaitForFreePorts(int clients)
{
    static int TimeWait() => IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpConnections().Count(c => c.State == TcpState.TimeWait);
    var limit = 16384 - 3 * clients;
    var waited = Stopwatch.StartNew();
    var count = TimeWait();
    if (count <= limit) return;
    Console.Error.WriteLine($"  waiting for closed connections to free their ports ({count} in TIME_WAIT)");
    while (count > limit && waited.Elapsed < TimeSpan.FromSeconds(300))
    {
        await Task.Delay(1000);
        count = TimeWait();
    }
    Console.Error.WriteLine($"  waited {waited.Elapsed.TotalSeconds:0} s ({count} in TIME_WAIT)");
}

// Opens N SSE clients (spread over the users, or guests for the public collection), subscribes them to "<collection>/*",
// then creates 40 records owned by user 0 at 20/s and measures create->delivery latency on every client that should receive it.
static async Task<(double P50, double P99, long Delivered, long Expected)> RealtimeFanOut(string baseUrl, string[] tokens, string[] ids, int clients, string collection, int users)
{
    using var rtHttp = new HttpClient(new SocketsHttpHandler { MaxConnectionsPerServer = int.MaxValue, UseProxy = false }) { BaseAddress = new Uri(baseUrl), Timeout = Timeout.InfiniteTimeSpan };
    using var cts = new CancellationTokenSource();
    var latencies = new System.Collections.Concurrent.ConcurrentBag<double>();
    var failures = new System.Collections.Concurrent.ConcurrentDictionary<string, int>();
    var ready = 0;
    var publicRule = collection == "posts";
    var readers = Enumerable.Range(0, clients).Select(async i =>
    {
      try
      {
        var token = publicRule ? null : tokens[i % users];
        using var req = new HttpRequestMessage(HttpMethod.Get, "/api/realtime");
        req.Headers.Accept.ParseAdd("text/event-stream");
        using var res = await rtHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        using var reader = new StreamReader(await res.Content.ReadAsStreamAsync(cts.Token));
        string? id = null, evt = null;
        try
        {
            while (await reader.ReadLineAsync(cts.Token) is { } line)
            {
                if (line.StartsWith("id:")) id = line[3..];
                else if (line.StartsWith("event:")) evt = line[6..];
                else if (line.StartsWith("data:"))
                {
                    if (evt == "PB_CONNECT")
                    {
                        using var sub = new HttpRequestMessage(HttpMethod.Post, "/api/realtime")
                        { Content = new StringContent($$"""{"clientId":"{{id}}","subscriptions":["{{collection}}/*"]}""", Encoding.UTF8, "application/json") };
                        if (token is not null) sub.Headers.TryAddWithoutValidation("Authorization", token);
                        using var sr = await rtHttp.SendAsync(sub, cts.Token);
                        if (!sr.IsSuccessStatusCode) throw new Exception($"subscribe failed {(int)sr.StatusCode}");
                        Interlocked.Increment(ref ready);
                    }
                    else
                    {
                        var data = line[5..];
                        var marker = data.IndexOf("\"title\":\"rt-", StringComparison.Ordinal);
                        if (marker >= 0)
                        {
                            var start = marker + 12;
                            var stop = data.IndexOf('"', start);
                            var sent = long.Parse(data.AsSpan(start, stop - start));
                            latencies.Add(Stopwatch.GetElapsedTime(sent).TotalMilliseconds);
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
      }
      catch (Exception ex) when (!cts.IsCancellationRequested)
      {
          // Say why a client never subscribed: a server refusal, or the client side running out of local ports.
          var reason = (ex.InnerException ?? ex).Message;
          failures.AddOrUpdate(reason, 1, (_, n) => n + 1);
      }
    }).ToArray();

    var wait = Stopwatch.StartNew();
    while (Volatile.Read(ref ready) < clients && wait.Elapsed < TimeSpan.FromSeconds(60)) await Task.Delay(20);
    if (ready < clients)
    {
        Console.Error.WriteLine($"  only {ready}/{clients} realtime clients subscribed");
        foreach (var (reason, n) in failures.OrderByDescending(p => p.Value).Take(3)) Console.Error.WriteLine($"    {n} x {reason}");
    }
    await Task.Delay(300);

    const int events = 40;
    for (var e = 0; e < events; e++)
    {
        var sent = Stopwatch.GetTimestamp();
        var body = publicRule
            ? $$"""{"title":"rt-{{sent}}","author":"{{ids[0]}}"}"""
            : $$"""{"title":"rt-{{sent}}","owner":"{{ids[0]}}","priority":1}""";
        using var req = new HttpRequestMessage(HttpMethod.Post, $"/api/collections/{collection}/records") { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        req.Headers.TryAddWithoutValidation("Authorization", tokens[0]);
        using var res = await rtHttp.SendAsync(req);
        if (!res.IsSuccessStatusCode) throw new Exception($"realtime create failed {(int)res.StatusCode}");
        await Task.Delay(50);
    }
    await Task.Delay(2000);
    cts.Cancel();
    try { await Task.WhenAll(readers); } catch { }

    // Auth rule (owner = @request.auth.id): only user 0's clients may receive; public rule: every client.
    var receivers = publicRule ? clients : Enumerable.Range(0, clients).Count(i => i % users == 0);
    var lat = latencies.Order().ToArray();
    return (lat.Length > 0 ? lat[lat.Length / 2] : -1, lat.Length > 0 ? lat[(int)(lat.Length * 0.99)] : -1, lat.Length, (long)receivers * events);
}

static void RunToEnd(string exe, string[] arguments)
{
    var psi = new ProcessStartInfo(exe) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
    foreach (var a in arguments) psi.ArgumentList.Add(a);
    using var p = Process.Start(psi)!;
    var o = p.StandardOutput.ReadToEndAsync();
    var e = p.StandardError.ReadToEndAsync();
    if (!p.WaitForExit(60_000)) { p.Kill(true); throw new Exception($"{exe} {arguments[0]} timed out"); }
    if (p.ExitCode != 0) throw new Exception($"{exe} {arguments[0]} failed: {e.Result}{o.Result}");
}

static uint Crc32(byte[] data)
{
    var crc = 0xFFFFFFFFu;
    foreach (var b in data)
    {
        crc ^= b;
        for (var k = 0; k < 8; k++) crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
    }
    return ~crc;
}

static int FreePort()
{
    var l = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
    l.Start();
    var port = ((IPEndPoint)l.LocalEndpoint).Port;
    l.Stop();
    return port;
}

static byte[] MakePng(int w, int h)
{
    var raw = new byte[h * (1 + w * 3)];
    for (var y = 0; y < h; y++) for (var x = 0; x < w; x++) { var o = y * (1 + w * 3) + 1 + x * 3; raw[o] = (byte)(x * 4); raw[o + 1] = (byte)(y * 5); raw[o + 2] = 128; }
    using var ms = new MemoryStream();
    using (var z = new System.IO.Compression.ZLibStream(ms, System.IO.Compression.CompressionLevel.Optimal, true)) z.Write(raw);
    var idat = ms.ToArray();
    using var png = new MemoryStream();
    png.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
    void Chunk(string type, byte[] data)
    {
        var len = new byte[4]; System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(len, data.Length); png.Write(len);
        var td = Encoding.ASCII.GetBytes(type).Concat(data).ToArray(); png.Write(td);
        var crc = new byte[4]; System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(crc, Crc32(td)); png.Write(crc);
    }
    var ihdr = new byte[13];
    System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(ihdr, w);
    System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4), h);
    ihdr[8] = 8; ihdr[9] = 2;
    Chunk("IHDR", ihdr); Chunk("IDAT", idat); Chunk("IEND", []);
    return png.ToArray();
}
