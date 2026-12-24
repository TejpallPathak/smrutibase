#:property TargetFramework=net11.0
#:property PublishAot=false
#:property Nullable=enable
#:property InvariantGlobalization=true
#:package Microsoft.Data.Sqlite@11.0.1

// Request-log table benchmark (TASKS B27, decision D20): two SmrutiBase builds that differ in auxiliary.db's
// _logs table, compared in one run with interleaved rounds and medians.
// Each build first gets a data folder of its own whose logs table holds the same --rows entries (a request log spread
// over the 4.5 days before the run started, made with a fixed seed). Each round then works on a copy of it:
//   - start-up on the folder, and on a copy of the other build's folder (a build may rebuild a table it doesn't know);
//   - the admin UI's logs page: the stats and the first 50 entries (sort -@rowid), with no filter, errors only
//     (level > 0) and the last hour of the pre-filled log (created >= ...), 1 warm-up and --reads timed requests each;
//   - request-log writes, GET /api/health 32 at a time for --seconds, once with one message and once with every
//     message different (?r=<random>): at full speed, the requests answered and the share of them that reached the table
//     (since B29 a request waits while too many entries do, so the writer sets the pace); then paced at --rate requests
//     per second (spread evenly by one thread), below what either writer can store, the server's CPU per 1,000 requests,
//     latency and the share of the requests that reached the table. Each part sends its own URL, so its entries are
//     counted exactly. On Windows the CPU is the process's cycle count (QueryProcessCycleTime): its CPU time is charged
//     at the 15.6 ms timer ticks and misses short bursts;
//   - a settings save of logs.maxDays = 3, which deletes the entries older than 3 days (about a third of them);
//   - last, the paced load with logging off (logs.maxDays = 0), the CPU the requests cost without a log.
// Usage: dotnet run -c Release tests/bench/logsbench.cs -- --a=<exe> --b=<exe> [--names=A,B] [--rounds=3]
//        [--seconds=4] [--rate=10000] [--rows=300000] [--reads=15] [--out=logsbench-results.json]
//        [--envA=NAME=value] [--envB=NAME=value]   an environment variable for one of the servers
//        [--only=paced]   only the paced writes and the load with logging off (with a small --rate, what a usual server pays)
// The paced loads also report what the server wrote to disk per request (GetProcessIoCounters, /proc/<pid>/io), which
// doesn't depend on which core did the work: on a CPU with fast and slow cores the cycles do.
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

var opts = args.Where(a => a.StartsWith("--")).Select(a => a[2..].Split('=', 2)).ToDictionary(p => p[0], p => p.Length > 1 ? p[1] : "true");
var exes = new[] { Path.GetFullPath(opts["a"]), Path.GetFullPath(opts["b"]) };
var names = opts.GetValueOrDefault("names", "A,B").Split(',');
var rounds = int.Parse(opts.GetValueOrDefault("rounds", "3"), CultureInfo.InvariantCulture);
var seconds = double.Parse(opts.GetValueOrDefault("seconds", "4"), CultureInfo.InvariantCulture);
var rowCount = int.Parse(opts.GetValueOrDefault("rows", "300000"), CultureInfo.InvariantCulture);
var reads = int.Parse(opts.GetValueOrDefault("reads", "15"), CultureInfo.InvariantCulture);
var rate = int.Parse(opts.GetValueOrDefault("rate", "10000"), CultureInfo.InvariantCulture);
var pacedOnly = opts.GetValueOrDefault("only") == "paced";
var outPath = opts.GetValueOrDefault("out", "logsbench-results.json");

Console.WriteLine($"Machine: {Environment.ProcessorCount} logical CPUs, {System.Runtime.InteropServices.RuntimeInformation.OSDescription}");
for (var i = 0; i < 2; i++) Console.WriteLine($"{names[i]}: {exes[i]} ({new FileInfo(exes[i]).Length:N0} bytes)");

var email = "admin@example.test";
var password = "p" + Convert.ToHexString(RandomNumberGenerator.GetBytes(12));
var end = DateTime.UtcNow;
var lastHour = Ids.Format(end.AddHours(-1));
var templates = new string[2];
var temps = new List<string>();
using var http = new HttpClient(new SocketsHttpHandler
{
    MaxConnectionsPerServer = int.MaxValue, PooledConnectionLifetime = Timeout.InfiniteTimeSpan, UseProxy = false,
    AutomaticDecompression = DecompressionMethods.None,
}) { Timeout = TimeSpan.FromSeconds(120) };

try
{
    // ---- one data folder per build, each with the same log entries ----
    for (var i = 0; i < 2; i++)
    {
        var dir = NewTemp("logsbench-template-");
        var su = Process.RunAndCaptureText(exes[i], ["superuser", "create", email, password, $"--dir={dir}"], TimeSpan.FromSeconds(60));
        if (su.ExitStatus.ExitCode != 0) throw new Exception($"superuser create failed: {su.StandardError}{su.StandardOutput}");
        var (proc, _, url) = await Serve(i, dir); // creates auxiliary.db's table as this build does
        Stop(proc);
        var sw = Stopwatch.StartNew();
        Fill(Path.Combine(dir, "auxiliary.db"), rowCount, end);
        Console.WriteLine($"{names[i]}: {rowCount:N0} log entries written in {sw.Elapsed.TotalSeconds:F1} s; auxiliary.db {new FileInfo(Path.Combine(dir, "auxiliary.db")).Length / 1048576.0:F1} MB");
        templates[i] = dir;
    }

    var results = new List<Dictionary<string, double>>[] { [], [] };
    for (var r = 0; r < rounds; r++)
    {
        foreach (var i in r % 2 == 0 ? new[] { 0, 1 } : [1, 0])
        {
            Console.WriteLine($"\n=== Round {r + 1}: {names[i]} ===");
            var m = await RunRound(i);
            results[i].Add(m);
            foreach (var (k, v) in m) Console.WriteLine($"  {k,-70} {Fmt(v),12}");
        }
    }

    var keys = results[0][0].Keys.ToList();
    Console.WriteLine($"\n| Metric (median of {rounds}) | {names[0]} | {names[1]} | {names[1]} vs {names[0]} |\n|---|---|---|---|");
    var summary = new Dictionary<string, object>();
    foreach (var k in keys)
    {
        var a = Median(results[0].Select(x => x[k]));
        var b = Median(results[1].Select(x => x[k]));
        var lowerIsBetter = k.Contains(" ms") || k.Contains("CPU") || k.Contains("memory") || k.Contains("KB written");
        var ratio = a == 0 ? double.NaN : b / a;
        var verdict = k.Contains("deleted") || double.IsNaN(ratio) ? "" : Math.Abs(ratio - 1) < 0.005 ? "same"
            : lowerIsBetter ? (ratio < 1 ? $"{1 / ratio:F2}x better" : $"{ratio:F2}x worse") : (ratio > 1 ? $"{ratio:F2}x better" : $"{1 / ratio:F2}x worse");
        Console.WriteLine($"| {k} | {Fmt(a)} | {Fmt(b)} | {verdict} |");
        summary[k] = new { a, b };
    }
    await File.WriteAllTextAsync(outPath, JsonSerializer.Serialize(new { machine = Environment.ProcessorCount, rounds, seconds, rows = rowCount, names, results, summary }, new JsonSerializerOptions { WriteIndented = true }));
    Console.WriteLine($"\nWrote {outPath}");
}
finally
{
    foreach (var t in temps) TryDelete(t);
}
return;

async Task<Dictionary<string, double>> RunRound(int i)
{
    var m = new Dictionary<string, double>();
    // Start-up on a copy of the other build's folder (its table as the other build made it), then stopped.
    var other = Copy(templates[1 - i]);
    var (op, oms, _) = await Serve(i, other);
    m["start-up on the other build's folder ms"] = oms;
    Stop(op);
    TryDelete(other);

    var dir = Copy(templates[i]);
    var (proc, startMs, url) = await Serve(i, dir);
    m["start-up ms"] = startMs;
    try
    {
        var token = (await Json(HttpMethod.Post, url + "/api/collections/_superusers/auth-with-password",
            $$"""{"identity":"{{email}}","password":"{{password}}"}""", null)).GetProperty("token").GetString()!;

        // ---- the admin UI's logs page ----
        if (!pacedOnly) foreach (var (label, filter) in new[] { ("no filter", ""), ("errors only", "(level > 0)"), ("last hour", $"(created >= \"{lastHour}\")") })
        {
            var q = filter.Length == 0 ? "" : "filter=" + Uri.EscapeDataString(filter);
            m[$"logs stats, {label}: median ms"] = await TimedReads($"{url}/api/logs/stats?{q}", token);
            m[$"logs list 50, {label}: median ms"] = await TimedReads($"{url}/api/logs?page=1&perPage=50&sort=-%40rowid&{q}", token);
        }

        // ---- request-log writes ----
        foreach (var (label, unique) in new[] { ("one message", false), ("every message different", true) })
        {
            // Full speed (r), the paced warm-up (w) and the paced load (p) each send their own URL.
            string Path(string tag) => unique ? $"/api/health?{tag}={Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(6))}" : $"/api/health?{tag}";
            string Filter(string tag) => unique ? $"message ~ \"GET /api/health?{tag}=\"" : $"message = \"GET /api/health?{tag}\"";
            Func<Task<int>> Health(string tag) => () => Send(HttpMethod.Get, url + Path(tag), null, null);

            // Full speed: what the log writer stores per second while it can't keep up.
            if (!pacedOnly)
            {
                var full = await Load(32, Health("r"), TimeSpan.FromSeconds(seconds));
                m[$"full speed, {label}: req/s"] = full.Sent / full.Elapsed.TotalSeconds;
                var stored = await Settled(url, token, Filter("r"));
                m[$"full speed, {label}: entries stored per second"] = stored / full.Elapsed.TotalSeconds;
                m[$"full speed, {label}: requests logged %"] = 100.0 * stored / full.Sent;
                m[$"full speed, {label}: peak memory MB"] = PeakMemory(proc);
            }

            // Paced below that: every entry should be stored, so the CPU compares the same work.
            await Paced(Health("w"), TimeSpan.FromSeconds(0.7));
            await Task.Delay(3500); // the warm-up's entries are written
            var written = Written(proc);
            var cpu0 = Cpu(proc);
            var paced = await Paced(Health("p"), TimeSpan.FromSeconds(seconds));
            Report(m, $"{rate:N0} req/s, {label}", paced, Cpu(proc) - cpu0);
            m[$"{rate:N0} req/s, {label}: requests logged %"] = 100.0 * await Settled(url, token, Filter("p")) / paced.Sent;
            m[$"{rate:N0} req/s, {label}: KB written to disk per request"] = (Written(proc) - written) / 1024.0 / paced.Sent;
        }

        // ---- the clean-up a settings save runs ----
        var total0 = await Count(url, token, "");
        var sw = Stopwatch.StartNew();
        await Json(HttpMethod.Patch, url + "/api/settings", """{"logs":{"maxDays":3}}""", token);
        m["settings save deleting entries older than 3 days ms"] = sw.Elapsed.TotalMilliseconds;
        m["entries deleted by it"] = total0 - await Count(url, token, "");

        // ---- the same paced load with logging off ----
        await Json(HttpMethod.Patch, url + "/api/settings", """{"logs":{"maxDays":0}}""", token);
        await Paced(() => Send(HttpMethod.Get, url + "/api/health", null, null), TimeSpan.FromSeconds(0.7));
        var c0 = Cpu(proc);
        var off = await Paced(() => Send(HttpMethod.Get, url + "/api/health", null, null), TimeSpan.FromSeconds(seconds));
        Report(m, $"{rate:N0} req/s, logging off", off, Cpu(proc) - c0);
        return m;
    }
    finally
    {
        Stop(proc);
        TryDelete(dir);
    }
}

async Task<double> TimedReads(string url, string token)
{
    var times = new List<double>();
    for (var n = 0; n <= reads; n++)
    {
        var t0 = Stopwatch.GetTimestamp();
        var status = await Send(HttpMethod.Get, url, null, token);
        if (status != 200) throw new Exception($"GET {url} -> {status}");
        if (n > 0) times.Add(Stopwatch.GetElapsedTime(t0).TotalMilliseconds);
    }
    return Median(times);
}

static void Report(Dictionary<string, double> m, string label, (List<double> Lat, int Errors, int Sent, TimeSpan Elapsed) r, double cpu)
{
    r.Lat.Sort();
    m[$"{label}: req/s"] = r.Lat.Count / r.Elapsed.TotalSeconds;
    m[$"{label}: p50 latency ms"] = r.Lat[r.Lat.Count / 2];
    m[$"{label}: p99 latency ms"] = r.Lat[(int)(r.Lat.Count * 0.99)];
    m[$"{label}: server CPU {(OperatingSystem.IsWindows() ? "Mcycles" : "ms")} per 1k req"] = cpu / r.Lat.Count * 1000;
    if (r.Errors > 0) m[$"{label}: errors"] = r.Errors;
}

// The server's CPU so far: millions of cycles on Windows, milliseconds elsewhere.
static double Cpu(Process p) =>
    OperatingSystem.IsWindows() && Native.QueryProcessCycleTime(p.SafeHandle, out var cycles) ? cycles / 1e6 : p.TotalProcessorTime.TotalMilliseconds;

// The bytes the server has written so far (its files; the sockets count as "other" on Windows).
static double Written(Process p)
{
    if (OperatingSystem.IsWindows()) return Native.GetProcessIoCounters(p.SafeHandle, out var io) ? io.WriteBytes : 0;
    return File.ReadLines($"/proc/{p.Id}/io").Where(l => l.StartsWith("write_bytes:")).Select(l => double.Parse(l[12..])).FirstOrDefault();
}

// The logger writes a batch at 200 entries or 3 s after the last one: the count once it has stood still for longer than
// that (the last few entries of a load wait those 3 s).
async Task<long> Settled(string url, string token, string filter)
{
    long count = -1;
    for (int t = 0, still = 0; t < 120 && still < 4; t++)
    {
        await Task.Delay(1000);
        var c = await Count(url, token, filter);
        still = c == count ? still + 1 : 0;
        count = c;
    }
    return count;
}

async Task<long> Count(string url, string token, string filter)
{
    var q = filter.Length == 0 ? "" : "&filter=" + Uri.EscapeDataString(filter);
    return (await Json(HttpMethod.Get, $"{url}/api/logs?page=1&perPage=1{q}", null, token)).GetProperty("totalItems").GetInt64();
}

// Starts `serve` on a free port; its output goes to a file beside the folder. Returns the time to the first 200 of
// /api/health.
async Task<(Process Proc, double Ms, string Url)> Serve(int server, string dir)
{
    var exe = exes[server];
    var port = FreePort();
    var url = $"http://127.0.0.1:{port}";
    var logPath = dir + ".log";
    temps.Add(logPath);
    using var nul = File.OpenNullHandle();
    using var log = File.OpenHandle(logPath, FileMode.Create, FileAccess.Write);
    var psi = new ProcessStartInfo(exe, ["serve", $"--http=127.0.0.1:{port}", $"--dir={dir}", "--dev=false", "--automigrate=false",
        $"--hooksDir={Path.Combine(dir, "sb_hooks")}", $"--migrationsDir={Path.Combine(dir, "sb_migrations")}"])
    {
        StandardInputHandle = nul, StandardOutputHandle = log, StandardErrorHandle = log, InheritedHandles = [],
    };
    if (opts.TryGetValue(server == 0 ? "envA" : "envB", out var env)) psi.Environment[env.Split('=')[0]] = env[(env.IndexOf('=') + 1)..];
    var sw = Stopwatch.StartNew();
    var proc = Process.Start(psi)!;
    while (true)
    {
        if (proc.HasExited)
        {
            log.Dispose();
            throw new Exception($"{exe} exited during start-up: {File.ReadAllText(logPath)}");
        }
        try
        {
            using var res = await http.GetAsync(url + "/api/health");
            if (res.IsSuccessStatusCode) break;
        }
        catch (HttpRequestException) { }
        if (sw.Elapsed > TimeSpan.FromSeconds(300)) { Stop(proc); throw new Exception($"{exe} did not start"); }
        await Task.Delay(5);
    }
    return (proc, sw.Elapsed.TotalMilliseconds, url);
}

static double PeakMemory(Process p)
{
    p.Refresh();
    return p.PeakWorkingSet64 / 1048576.0;
}

static void Stop(Process proc)
{
    try { proc.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
    proc.WaitForExitStatus();
    proc.Dispose();
}

string NewTemp(string prefix)
{
    var dir = Directory.CreateTempSubdirectory(prefix).FullName;
    temps.Add(dir);
    return dir;
}

string Copy(string from)
{
    var dir = NewTemp("logsbench-");
    foreach (var f in Directory.EnumerateFiles(from)) File.Copy(f, Path.Combine(dir, Path.GetFileName(f)));
    return dir;
}

static void TryDelete(string path)
{
    for (var i = 0; i < 20; i++)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, true);
            else if (File.Exists(path)) File.Delete(path);
            return;
        }
        catch (IOException) { Thread.Sleep(100); }
        catch (UnauthorizedAccessException) { Thread.Sleep(100); }
    }
}

// A request log as SmrutiBase writes it, the same for both builds (fixed seed): mostly reads, some writes, 3% errors,
// spread evenly over the 4.5 days before `end` (logs.maxDays is 5, so a start-up deletes none of them).
static void Fill(string path, int rows, DateTime end)
{
    var rnd = new Random(27);
    string Id() => string.Create(15, rnd, (s, r) => { for (var k = 0; k < s.Length; k++) s[k] = "abcdefghijklmnopqrstuvwxyz0123456789"[r.Next(36)]; });
    var pool = Enumerable.Range(0, 5000).Select(_ => Id()).ToArray();
    string[] lists =
    [
        "/api/collections/notes/records?page=1&perPage=20&sort=-created", "/api/collections/notes/records?page=2&perPage=20&sort=-created",
        "/api/collections/notes/records?page=1&perPage=20&filter=done%3Dfalse", "/api/collections/posts/records?page=1&perPage=30",
        "/api/collections/posts/records?page=1&perPage=30&expand=author", "/api/collections/users/records?page=1&perPage=10",
        "/api/collections/tags/records?perPage=500&skipTotal=1", "/api/collections/notes/records?page=1&perPage=50&sort=title",
    ];
    const string agent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/140.0.0.0 Safari/537.36";
    var start = end.AddDays(-4.5);
    var step = TimeSpan.FromDays(4.5) / rows;
    using var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
    c.Open();
    using (var tx = c.BeginTransaction())
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO `_logs` (id, created, level, message, data) VALUES ($i, $c, $l, $m, $d)";
        var pi = cmd.Parameters.Add("$i", SqliteType.Text);
        var pc = cmd.Parameters.Add("$c", SqliteType.Text);
        var pl = cmd.Parameters.Add("$l", SqliteType.Integer);
        var pm = cmd.Parameters.Add("$m", SqliteType.Text);
        var pd = cmd.Parameters.Add("$d", SqliteType.Text);
        cmd.Prepare();
        for (var n = 0; n < rows; n++)
        {
            var k = rnd.Next(100);
            var (method, url) = k switch
            {
                < 35 => ("GET", lists[rnd.Next(lists.Length)]),
                < 65 => ("GET", "/api/collections/notes/records/" + pool[rnd.Next(pool.Length)]),
                < 80 => ("POST", "/api/collections/notes/records"),
                < 90 => ("PATCH", "/api/collections/notes/records/" + pool[rnd.Next(pool.Length)]),
                < 95 => ("POST", "/api/collections/users/auth-with-password"),
                _ => ("GET", "/api/realtime"),
            };
            var error = rnd.Next(100) < 3;
            var status = error ? (method == "GET" ? 404 : 400) : 200;
            var exec = (rnd.NextDouble() * 5).ToString("0.####", CultureInfo.InvariantCulture);
            var details = error ? (status == 404 ? "\"details\":\"sql: no rows in result set\",\"error\":\"The requested resource wasn't found.\","
                : "\"details\":\"title: cannot be blank.\",\"error\":\"Failed to create record.\",") : "";
            pi.Value = Id();
            pc.Value = Ids.Format(start + step * n);
            pl.Value = error ? 8 : 0;
            pm.Value = method + " " + url;
            pd.Value = $"{{\"auth\":\"users\",{details}\"execTime\":{exec},\"method\":\"{method}\",\"referer\":\"\",\"remoteIP\":\"127.0.0.1\"," +
                       $"\"status\":{status},\"type\":\"request\",\"url\":\"{url}\",\"userAgent\":\"{agent}\",\"userIP\":\"127.0.0.1\"}}";
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }
    using var cp = c.CreateCommand();
    cp.CommandText = "PRAGMA wal_checkpoint(TRUNCATE)";
    cp.ExecuteNonQuery();
}

// `concurrency` requests at a time, as fast as the server answers, for `duration`.
async Task<(List<double> Lat, int Errors, int Sent, TimeSpan Elapsed)> Load(int concurrency, Func<Task<int>> fn, TimeSpan duration)
{
    var lat = new List<double>[concurrency];
    var errors = 0;
    var sent = 0;
    var sw = Stopwatch.StartNew();
    var tasks = Enumerable.Range(0, concurrency).Select(async w =>
    {
        var list = lat[w] = new List<double>(65536);
        while (sw.Elapsed < duration)
        {
            Interlocked.Increment(ref sent);
            var t0 = Stopwatch.GetTimestamp();
            int status;
            try { status = await fn(); } catch (HttpRequestException) { status = 0; }
            if (status is >= 200 and < 300) list.Add(Stopwatch.GetElapsedTime(t0).TotalMilliseconds);
            else Interlocked.Increment(ref errors);
        }
    }).ToArray();
    await Task.WhenAll(tasks);
    return ([.. lat.SelectMany(x => x)], errors, sent, sw.Elapsed);
}

// --rate requests per second for `duration`: one thread starts request n at n / rate seconds, spinning in between,
// so they are spread evenly (not in bursts at the timer's ticks), with at most 64 waiting for an answer.
async Task<(List<double> Lat, int Errors, int Sent, TimeSpan Elapsed)> Paced(Func<Task<int>> fn, TimeSpan duration)
{
    var lat = new ConcurrentQueue<double>();
    var errors = 0;
    var sent = 0;
    using var slots = new SemaphoreSlim(64);
    var running = new List<Task>();
    var sw = Stopwatch.StartNew();
    await Task.Factory.StartNew(() =>
    {
        for (long n = 0; ; n++)
        {
            var due = TimeSpan.FromSeconds((double)n / rate);
            if (due >= duration) break;
            while (sw.Elapsed < due) Thread.SpinWait(20);
            slots.Wait();
            sent++;
            running.Add(One());
        }
    }, TaskCreationOptions.LongRunning);
    await Task.WhenAll(running);
    return ([.. lat], errors, sent, sw.Elapsed);

    async Task One()
    {
        var t0 = Stopwatch.GetTimestamp();
        try
        {
            if (await fn() is >= 200 and < 300) lat.Enqueue(Stopwatch.GetElapsedTime(t0).TotalMilliseconds);
            else Interlocked.Increment(ref errors);
        }
        catch (HttpRequestException) { Interlocked.Increment(ref errors); }
        finally { slots.Release(); }
    }
}

async Task<int> Send(HttpMethod method, string url, string? json, string? token)
{
    using var req = new HttpRequestMessage(method, url);
    if (json is not null) req.Content = new StringContent(json, Encoding.UTF8, "application/json");
    if (token is not null) req.Headers.TryAddWithoutValidation("Authorization", token);
    using var res = await http.SendAsync(req, HttpCompletionOption.ResponseContentRead);
    return (int)res.StatusCode;
}

async Task<JsonElement> Json(HttpMethod method, string url, string? json, string? token)
{
    using var req = new HttpRequestMessage(method, url);
    if (json is not null) req.Content = new StringContent(json, Encoding.UTF8, "application/json");
    if (token is not null) req.Headers.TryAddWithoutValidation("Authorization", token);
    using var res = await http.SendAsync(req);
    var text = await res.Content.ReadAsStringAsync();
    if (!res.IsSuccessStatusCode) throw new Exception($"{method} {url} -> {(int)res.StatusCode} {text}");
    return JsonDocument.Parse(text).RootElement.Clone();
}

static string Fmt(double v) => v.ToString(Math.Abs(v) >= 100 ? "F1" : Math.Abs(v) >= 1 ? "F2" : "F3", CultureInfo.InvariantCulture);

static double Median(IEnumerable<double> values)
{
    var a = values.Order().ToArray();
    return a.Length == 0 ? 0 : a.Length % 2 == 1 ? a[a.Length / 2] : (a[a.Length / 2 - 1] + a[a.Length / 2]) / 2;
}

static int FreePort()
{
    var l = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
    l.Start();
    var port = ((IPEndPoint)l.LocalEndpoint).Port;
    l.Stop();
    return port;
}

static class Native
{
    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    public static extern bool QueryProcessCycleTime(Microsoft.Win32.SafeHandles.SafeProcessHandle process, out ulong cycles);

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    public static extern bool GetProcessIoCounters(Microsoft.Win32.SafeHandles.SafeProcessHandle process, out IoCounters counters);

    public struct IoCounters { public ulong ReadOperations, WriteOperations, OtherOperations, ReadBytes, WriteBytes, OtherBytes; }
}

static class Ids
{
    // SmrutiBase's and PocketBase's stored date format.
    public static string Format(DateTime t) => t.ToString("yyyy-MM-dd HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
}
