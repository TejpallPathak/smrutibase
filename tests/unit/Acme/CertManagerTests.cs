using System.Collections.Concurrent;
using System.Security.Cryptography.X509Certificates;
using SmrutiBase.Acme;

namespace SmrutiBase.Tests.Acme;

/// <summary>The certificates over time, without a certificate authority and without waiting: pauses, renewals, stored files.</summary>
public sealed class CertManagerTests : IDisposable
{
    private const string Domain = "example.test";
    private static readonly DateTimeOffset Start = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    private readonly TempDir _dir = new();
    private readonly ManualTime _time = new(Start);
    private readonly Report _report = new();
    private readonly CertCache _cache;
    private readonly ConcurrentQueue<(string Domain, bool Rsa, DateTimeOffset At)> _asked = new();
    private Func<string, bool, Task<HostCertificate>> _issue;
    private readonly CertManager _manager;

    public CertManagerTests()
    {
        _cache = new CertCache(_dir.File("certificates"));
        _issue = (domain, rsa) => Task.FromResult(Make(domain, _time.GetUtcNow(), TimeSpan.FromDays(90), rsa));
        _manager = new CertManager(new HashSet<string> { Domain, "www." + Domain }, _cache, (domain, rsa, _) =>
        {
            _asked.Enqueue((domain, rsa, _time.GetUtcNow()));
            return _issue(domain, rsa);
        }, _report, _time);
    }

    public void Dispose()
    {
        _manager.Dispose();
        _dir.Dispose();
    }

    private sealed class Report : ICertReport
    {
        public readonly BlockingCollection<string> Lines = [];
        public void Obtained(string domain, DateTimeOffset until, bool renewed) => Lines.Add($"{(renewed ? "renewed" : "obtained")} {domain} until {until.ToUniversalTime():yyyy-MM-dd}");
        public void Failed(string domain, string error, TimeSpan retry, DateTimeOffset? until) => Lines.Add($"failed {domain}: {error}; {(until is null ? "none" : "one")} in use; again in {retry.TotalMinutes:0} min");
        public void NotStored(string domain, string error) => Lines.Add($"not stored {domain}");
        public string Next() => Lines.TryTake(out var line, 20_000) ? line : throw new TimeoutException("nothing was reported");
    }

    // Moves the clock just past a moment. What happens then goes on in other threads: wait for its report, and only then
    // move the clock again, or a slow machine is a step behind.
    private async Task PassAsync(DateTimeOffset moment)
    {
        while (_time.GetUtcNow() <= moment) await _time.NextAsync();
    }

    private static HostCertificate Make(string domain, DateTimeOffset from, TimeSpan life, bool rsa = false)
    {
        using var key = AcmeKey.Generate(rsa);
        using var certificate = key.Request(domain).CreateSelfSigned(from, from + life);
        return HostCertificate.Create(domain, key, [certificate.RawData], from);
    }

    [Fact]
    public async Task ThePausesAfterAFailureGrow()
    {
        _issue = (_, _) => throw new AcmeException("no");
        _manager.Keep(Domain);
        foreach (var minutes in new[] { 1, 5, 30, 60, 60 })
        {
            Assert.Equal($"failed {Domain}: no; none in use; again in {minutes} min", _report.Next());
            var waited = TimeSpan.Zero;
            while (waited < TimeSpan.FromMinutes(minutes)) waited += await _time.NextAsync();
            Assert.Equal(TimeSpan.FromMinutes(minutes), waited);
        }
        _report.Next();
        Assert.Equal(6, _asked.Count);
    }

    [Theory]
    [InlineData(1, null, 1)]
    [InlineData(2, 60, 5)]
    [InlineData(2, 7200, 120)]
    [InlineData(4, null, 60)]
    [InlineData(100, null, 60)]
    public void TheAuthoritysOwnPauseCountsWhenItIsLonger(int failures, int? askedSeconds, int minutes) =>
        Assert.Equal(TimeSpan.FromMinutes(minutes), CertManager.Pause(failures, askedSeconds is { } s ? TimeSpan.FromSeconds(s) : null));

    [Fact]
    public async Task DuringAPauseEverybodyGetsTheErrorAndNobodyIsAsked()
    {
        _issue = (_, _) => throw new AcmeException("the reason");
        await Assert.ThrowsAsync<AcmeException>(() => _manager.GetAsync(Domain, false, default));
        for (var i = 0; i < 20; i++)
            Assert.Equal("the reason", (await Assert.ThrowsAsync<AcmeException>(async () => await _manager.GetAsync(Domain, false, default))).Message);
        Assert.Single(_asked);
    }

    [Fact]
    public async Task VisitorsWaitForTheSameCertificate()
    {
        var ready = new TaskCompletionSource<HostCertificate>();
        _issue = (_, _) => ready.Task;
        var visitors = Enumerable.Range(0, 50).Select(_ => _manager.GetAsync(Domain, false, default)).ToArray();
        ready.SetResult(Make(Domain, Start, TimeSpan.FromDays(90)));
        var got = await Task.WhenAll(visitors);
        Assert.Single(got.Distinct());
        Assert.Single(_asked);
        Assert.Equal($"obtained {Domain} until 2027-03-01", _report.Next());
    }

    [Fact]
    public async Task AVisitorWhoLeavesDoesNotEndIt()
    {
        var ready = new TaskCompletionSource<HostCertificate>();
        _issue = (_, _) => ready.Task;
        using var leaves = new CancellationTokenSource();
        var visitor = _manager.GetAsync(Domain, false, leaves.Token);
        leaves.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => visitor);
        ready.SetResult(Make(Domain, Start, TimeSpan.FromDays(90)));
        await _manager.GetAsync(Domain, false, default);
        Assert.Single(_asked);
    }

    [Fact]
    public async Task OnlyOurNamesAreAskedFor()
    {
        foreach (var name in new[] { "other.test", "sub.example.test", "", "example.test.", "EXAMPLE.TEST" })
            await Assert.ThrowsAsync<AcmeException>(async () => await _manager.GetAsync(name, false, default));
        Assert.Empty(_asked);
    }

    [Fact]
    public async Task ARenewalComesWhenAThirdOfTheLifeIsLeftAndIsTriedAgain()
    {
        var first = await _manager.GetAsync(Domain, false, default);
        _report.Next();
        var made = 0;
        _issue = (domain, _) => ++made <= 2 ? throw new AcmeException("busy") : Task.FromResult(Make(domain, _time.GetUtcNow(), TimeSpan.FromDays(60)));

        await PassAsync(Start.AddDays(60));
        for (var i = 0; i < 2; i++)
        {
            Assert.Matches($"^failed {Domain}: busy; one in use; again in (3\\d|4\\d|5\\d|60) min$", _report.Next());
            Assert.Equal(2 + i, _asked.Count);
            if (i == 0) Assert.InRange(_asked.Last().At - Start, TimeSpan.FromDays(60), TimeSpan.FromDays(60) + TimeSpan.FromHours(1));
            Assert.Same(first, await _manager.GetAsync(Domain, false, default));
            await _time.NextAsync();
        }
        Assert.StartsWith($"renewed {Domain} until ", _report.Next());
        // it is in use a moment after it is reported
        HostCertificate second;
        for (var end = Environment.TickCount64 + 20_000; (second = await _manager.GetAsync(Domain, false, default)) == first && Environment.TickCount64 < end;) await Task.Delay(1);
        Assert.NotSame(first, second);
        Assert.Equal(second.Pem, _cache.Read(Domain));

        // and once more, 40 days later: the new one lasts 60
        var renewed = _asked.Last().At;
        await PassAsync(renewed.AddDays(40));
        Assert.StartsWith($"renewed {Domain} until ", _report.Next());
        Assert.Equal(5, _asked.Count);
        Assert.InRange(_asked.Last().At - renewed, TimeSpan.FromDays(40), TimeSpan.FromDays(40) + TimeSpan.FromHours(1));
    }

    [Fact]
    public async Task ANewerCertificateInTheFolderIsTakenInstead()
    {
        await _manager.GetAsync(Domain, false, default);
        _report.Next();
        var newer = Make(Domain, Start.AddDays(50), TimeSpan.FromDays(90));
        _cache.Write(Domain, newer.Pem);
        while ((await _manager.GetAsync(Domain, false, default)).Pem != newer.Pem) await _time.NextAsync();
        Assert.Single(_asked);
    }

    [Fact]
    public async Task AStoredCertificateIsUsedWithoutAsking()
    {
        var stored = Make(Domain, Start.AddDays(-10), TimeSpan.FromDays(90));
        _cache.Write(Domain, stored.Pem);
        Assert.Equal(stored.Pem, (await _manager.GetAsync(Domain, false, default)).Pem);
        Assert.Empty(_asked);
        Assert.Empty(_report.Lines);
    }

    public static TheoryData<string> Unusable => ["expired", "not yet valid", "another domain", "another key", "an RSA key", "damaged", "empty", "no certificate"];

    [Theory]
    [MemberData(nameof(Unusable))]
    public async Task AStoredCertificateThatCannotBeUsedIsReplaced(string what)
    {
        var life = TimeSpan.FromDays(90);
        var good = Make(Domain, Start, life).Pem;
        var keyEnd = good.IndexOf("-----BEGIN CERTIFICATE", StringComparison.Ordinal);
        _cache.Write(Domain, what switch
        {
            "expired" => Make(Domain, Start - life - TimeSpan.FromMinutes(1), life).Pem,
            "not yet valid" => Make(Domain, Start.AddHours(1), life).Pem,
            "another domain" => Make("www." + Domain, Start, life).Pem,
            "another key" => good[..keyEnd] + Make(Domain, Start, life).Pem[keyEnd..],
            "an RSA key" => Make(Domain, Start, life, rsa: true).Pem,
            "damaged" => good[..(good.Length - 200)],
            "empty" => "",
            _ => good[..keyEnd],
        });
        await _manager.GetAsync(Domain, false, default);
        Assert.Single(_asked);
        Assert.NotEqual(good, _cache.Read(Domain));
    }

    [Fact]
    public async Task ACertificateThatCannotBeStoredIsStillUsed()
    {
        File.WriteAllText(_dir.File("certificates"), "a file where the folder should be");
        await _manager.GetAsync(Domain, true, default);
        Assert.Equal($"not stored {Domain}", _report.Next());
        Assert.StartsWith("obtained", _report.Next());
    }

    [Fact]
    public void OnlyTheProgramsUserCanReadTheFiles()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows has no such modes");
        _cache.Write(Domain, "secret");
#pragma warning disable CA1416 // skipped on Windows
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(_dir.File("certificates/" + Domain)));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(_dir.File("certificates")));
#pragma warning restore CA1416
    }

    [Theory]
    [InlineData(90, 60)] // Let's Encrypt until February 2027
    [InlineData(64, 42.667)]
    [InlineData(45, 30)] // and from February 2028
    [InlineData(6, 4)]
    [InlineData(365, 335)] // 30 days before the end at most
    public void WhenACertificateIsRenewed(double life, double after)
    {
        var early = CertManager.UntilRenewal(Start, Start.AddDays(life), Start, 0);
        var late = CertManager.UntilRenewal(Start, Start.AddDays(life), Start, 1);
        Assert.Equal(after, early.TotalDays, 0.001);
        Assert.Equal(TimeSpan.FromHours(1), late - early);
        Assert.Equal(TimeSpan.Zero, CertManager.UntilRenewal(Start, Start.AddDays(life), Start.AddDays(life + 1), 0));
    }
}
