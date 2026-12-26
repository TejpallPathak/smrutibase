namespace SmrutiBase.Acme;

/// <summary>What the certificate manager tells the person who runs the server.</summary>
internal interface ICertReport
{
    void Obtained(string domain, DateTimeOffset until, bool renewed);

    /// <summary><paramref name="until"/>: the end of the certificate that is still in use, or null when there is none.</summary>
    void Failed(string domain, string error, TimeSpan retry, DateTimeOffset? until);

    /// <summary>The certificate works, but couldn't be stored: the next start has to ask for another one.</summary>
    void NotStored(string domain, string error);
}

/// <summary>
/// The certificates of the server's domains (a port of Go's autocert.Manager, v0.62.0): from the folder, else from the
/// certificate authority, and renewed when a third of their life is left. Three things differ from it (D31): the domains
/// of the command line get their certificate at the start (<see cref="Keep"/>) and not at the first visit, the pause after
/// a failure grows from a minute to an hour, and a damaged file is replaced.
/// </summary>
internal sealed class CertManager(
    IReadOnlySet<string> hosts, CertCache cache, Func<string, bool, AcmeContext, Task<HostCertificate>> issue, ICertReport report, TimeProvider time) : IDisposable
{
    private static readonly TimeSpan[] Pauses = [TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(30), TimeSpan.FromHours(1)];

    private sealed class Entry
    {
        public HostCertificate? Certificate;
        public Task<HostCertificate>? Making;
        public string Error = "";
        public DateTimeOffset RetryAt;
        public int Failures;
    }

    private readonly Lock _lock = new();
    private readonly Dictionary<(string Domain, bool Rsa), Entry> _entries = [];
    private readonly CancellationTokenSource _stop = new();

    /// <summary>autocert's HostWhitelist: throws for a name that isn't one of ours.</summary>
    public void Allow(string host)
    {
        if (!hosts.Contains(host)) throw new AcmeException($"acme/autocert: host \"{host}\" not configured in HostWhitelist");
    }

    /// <summary>
    /// GetCertificate: the certificate of <paramref name="domain"/>, made now when there is none yet. Everybody who asks
    /// meanwhile waits for the same one, and after a failure everybody gets its error until the pause is over.
    /// </summary>
    public Task<HostCertificate> GetAsync(string domain, bool rsa, CancellationToken ct)
    {
        Allow(domain);
        Task<HostCertificate> making;
        lock (_lock)
        {
            if (!_entries.TryGetValue((domain, rsa), out var entry)) _entries[(domain, rsa)] = entry = new();
            if (entry.Certificate is { } ready) return Task.FromResult(ready);
            if (entry.Making is null)
            {
                if (time.GetUtcNow() < entry.RetryAt) throw new AcmeException(entry.Error);
                entry.Making = Task.Run(() => MakeAsync(domain, rsa, entry), CancellationToken.None);
            }
            making = entry.Making;
        }
        return making.WaitAsync(ct);
    }

    /// <summary>Gets the certificate of <paramref name="domain"/> in the background, and tries again after each pause.</summary>
    public void Keep(string domain) => Routine.FireAndForget(async () =>
    {
        while (true)
        {
            try
            {
                await GetAsync(domain, false, _stop.Token);
                return;
            }
            catch (Exception) // reported by MakeAsync, unless the server stops
            {
                if (_stop.IsCancellationRequested) return;
            }
            DateTimeOffset at;
            lock (_lock) at = _entries[(domain, false)].RetryAt;
            if (!await SleepUntilAsync(at)) return;
        }
    });

    private async Task<HostCertificate> MakeAsync(string domain, bool rsa, Entry entry)
    {
        try
        {
            var stored = Stored(domain, rsa);
            var certificate = stored ?? await IssueAsync(domain, rsa, TimeSpan.FromMinutes(5));
            lock (_lock)
            {
                entry.Certificate = certificate;
                entry.Making = null;
                entry.Failures = 0;
            }
            if (stored is null) report.Obtained(domain, certificate.NotAfter, renewed: false);
            Routine.FireAndForget(() => RenewAsync(domain, rsa, entry, certificate));
            return certificate;
        }
        catch (Exception e)
        {
            TimeSpan pause;
            lock (_lock)
            {
                pause = Pause(++entry.Failures, (e as AcmeException)?.RetryAfter);
                entry.Error = e.Message;
                entry.RetryAt = time.GetUtcNow() + pause;
                entry.Making = null;
            }
            if (!_stop.IsCancellationRequested) report.Failed(domain, e.Message, pause, null);
            throw;
        }
    }

    /// <summary>The pause after the given number of failures, or longer when the authority asks for it.</summary>
    internal static TimeSpan Pause(int failures, TimeSpan? asked)
    {
        var pause = Pauses[Math.Min(failures, Pauses.Length) - 1];
        return asked > pause ? asked.Value : pause;
    }

    /// <summary>A certificate from the authority, stored for the next start.</summary>
    private async Task<HostCertificate> IssueAsync(string domain, bool rsa, TimeSpan limit)
    {
        using var end = new CancellationTokenSource(limit, time);
        using var both = CancellationTokenSource.CreateLinkedTokenSource(end.Token, _stop.Token);
        var certificate = await issue(domain, rsa, new(both.Token, time.GetUtcNow() + limit));
        try { cache.Write(FileName(domain, rsa), certificate.Pem); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { report.NotStored(domain, e.Message); }
        return certificate;
    }

    private HostCertificate? Stored(string domain, bool rsa) =>
        cache.Read(FileName(domain, rsa)) is { } pem ? HostCertificate.FromPem(domain, rsa, pem, time.GetUtcNow()) : null;

    /// <summary>certKey.String.</summary>
    private static string FileName(string domain, bool rsa) => rsa ? domain + "+rsa" : domain;

    /// <summary>
    /// autocert's domainRenewal: waits until the certificate has to be renewed, takes a newer one from the folder when
    /// somebody put it there, else asks the authority. The old certificate stays in use until then. After a failure the
    /// next try comes in 30 to 60 minutes.
    /// </summary>
    private async Task RenewAsync(string domain, bool rsa, Entry entry, HostCertificate current)
    {
        var at = time.GetUtcNow() + UntilRenewal(current.NotBefore, current.NotAfter, time.GetUtcNow(), Random.Shared.NextDouble());
        while (await SleepUntilAsync(at))
        {
            try
            {
                var now = time.GetUtcNow();
                var next = Stored(domain, rsa);
                if (next is null || UntilRenewal(next.NotBefore, next.NotAfter, now, 0) <= TimeSpan.Zero)
                {
                    next = await IssueAsync(domain, rsa, TimeSpan.FromMinutes(10));
                    report.Obtained(domain, next.NotAfter, renewed: true);
                }
                lock (_lock) entry.Certificate = current = next;
                now = time.GetUtcNow();
                at = now + UntilRenewal(current.NotBefore, current.NotAfter, now, Random.Shared.NextDouble());
            }
            catch (Exception e)
            {
                if (_stop.IsCancellationRequested) return;
                var pause = TimeSpan.FromMinutes(30 + Random.Shared.Next(0, 31));
                if ((e as AcmeException)?.RetryAfter is { } asked && asked > pause) pause = asked;
                at = time.GetUtcNow() + pause;
                report.Failed(domain, e.Message, pause, current.NotAfter);
            }
        }
    }

    /// <summary>
    /// domainRenewal.next: a third of the certificate's life before its end, 30 days at most, and up to an hour later so
    /// that not everybody asks at once. <paramref name="spread"/> is from 0 to 1.
    /// </summary>
    internal static TimeSpan UntilRenewal(DateTimeOffset notBefore, DateTimeOffset notAfter, DateTimeOffset now, double spread)
    {
        var early = Min((notAfter - notBefore) / 3, TimeSpan.FromDays(30));
        var later = Min(early / 10, TimeSpan.FromHours(1)) * spread;
        var wait = notAfter - (early - later) - now;
        return wait > TimeSpan.Zero ? wait : TimeSpan.Zero;

        static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;
    }

    /// <summary>
    /// Waits by the clock on the wall, in parts of an hour: a computer that slept, or whose clock was set, isn't months
    /// late. False when the server stops.
    /// </summary>
    private async Task<bool> SleepUntilAsync(DateTimeOffset at)
    {
        try
        {
            // whole milliseconds, rounded up: Task.Delay takes a part of one for no wait at all
            for (TimeSpan left; (left = at - time.GetUtcNow()) > TimeSpan.Zero;)
                await Task.Delay(TimeSpan.FromMilliseconds(Math.Ceiling(Math.Min(left.TotalMilliseconds, 3_600_000))), time, _stop.Token);
        }
        catch (OperationCanceledException) { }
        return !_stop.IsCancellationRequested;
    }

    /// <summary>Ends the waiting and the open orders. The keys go too: on Windows each has a file while it is in use.</summary>
    public void Dispose()
    {
        _stop.Cancel();
        lock (_lock)
            foreach (var entry in _entries.Values) entry.Certificate?.Dispose();
    }
}
