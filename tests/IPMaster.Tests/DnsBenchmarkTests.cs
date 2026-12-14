using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using IPMaster.Core.Tools;
using IPMaster.Infrastructure.Tools;

namespace IPMaster.Tests;

/// <summary>
/// Scripted DNS over TLS (RFC 7858) or DNS over HTTPS (RFC 8484, HTTP/1.1 keep-alive) server on 127.0.0.1 with a self-signed
/// certificate for <see cref="Name"/>. Test-only.
/// </summary>
internal sealed class TlsDnsFixture : IAsyncDisposable
{
    public const string Name = "dns.fixture.test";
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loop;
    private readonly bool _https;

    public TlsDnsFixture(bool https, DnsFixture.Responder respond)
    {
        _https = https;
        Respond = respond;
        Certificate = CreateCertificate();
        _listener.Start();
        _loop = Task.Run(AcceptAsync);
    }

    public DnsFixture.Responder Respond { get; }

    public X509Certificate2 Certificate { get; }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public int Connections;
    public int Handshakes;
    public int Queries;

    /// <summary>Closes each connection after this many queries (0 = keep it open): an idle-timeout on the server side.</summary>
    public int QueriesPerConnection;

    public int HttpStatus = 200;

    /// <summary>Accepts exactly this fixture's certificate; the name must still match (a wrong TLS name fails).</summary>
    public RemoteCertificateValidationCallback TrustThisCertificate => (_, cert, _, errors) =>
        cert is not null && cert.GetCertHashString() == Certificate.GetCertHashString() && (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) == SslPolicyErrors.None;

    public DnsBenchResolver Resolver(string tlsName = Name) =>
        new() { Name = _https ? "DoH fixture" : "DoT fixture", Address = "127.0.0.1", Port = Port, Protocol = _https ? DnsBenchProtocol.Https : DnsBenchProtocol.Tls, TlsName = tlsName };

    private static X509Certificate2 CreateCertificate()
    {
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest("CN=" + Name, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName(Name);
        req.CertificateExtensions.Add(san.Build());
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        return X509CertificateLoader.LoadPkcs12(cert.Export(X509ContentType.Pkcs12), null);
    }

    private async Task AcceptAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient c;
            try
            {
                c = await _listener.AcceptTcpClientAsync(_cts.Token);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
            {
                return;
            }

            Interlocked.Increment(ref Connections);
            _ = Task.Run(() => ServeAsync(c));
        }
    }

    private async Task ServeAsync(TcpClient c)
    {
        using (c)
        {
            try
            {
                await using var tls = new SslStream(c.GetStream());
                await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = Certificate }, _cts.Token);
                Interlocked.Increment(ref Handshakes);
                for (var served = 0; QueriesPerConnection == 0 || served < QueriesPerConnection; served++)
                {
                    var query = _https ? await ReadHttpAsync(tls) : await ReadFramedAsync(tls);
                    if (query is null) return;
                    Interlocked.Increment(ref Queries);
                    var (id, name, type) = DnsFixture.ParseQuery(query);
                    var reply = Respond(id, name, type, true) ?? [];
                    if (_https)
                    {
                        var head = Encoding.ASCII.GetBytes($"HTTP/1.1 {HttpStatus} {(HttpStatus == 200 ? "OK" : "Error")}\r\nContent-Type: application/dns-message\r\nContent-Length: {reply.Length}\r\n\r\n");
                        await tls.WriteAsync(head.Concat(reply).ToArray(), _cts.Token);
                    }
                    else
                    {
                        var framed = new byte[reply.Length + 2];
                        BinaryPrimitives.WriteUInt16BigEndian(framed, (ushort)reply.Length);
                        reply.CopyTo(framed, 2);
                        await tls.WriteAsync(framed, _cts.Token);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or System.Security.Authentication.AuthenticationException or ObjectDisposedException)
            {
            }
        }
    }

    private async Task<byte[]?> ReadFramedAsync(Stream s)
    {
        var len = new byte[2];
        if (await s.ReadAtLeastAsync(len, 2, throwOnEndOfStream: false, _cts.Token) < 2) return null;
        var body = new byte[BinaryPrimitives.ReadUInt16BigEndian(len)];
        await s.ReadExactlyAsync(body, _cts.Token);
        return body;
    }

    /// <summary>A POST with Content-Length (what HttpClient sends for a byte array body).</summary>
    private async Task<byte[]?> ReadHttpAsync(Stream s)
    {
        var head = new List<byte>();
        var one = new byte[1];
        while (head.Count < 4 || head[^4] != '\r' || head[^3] != '\n' || head[^2] != '\r' || head[^1] != '\n')
        {
            if (await s.ReadAsync(one, _cts.Token) == 0) return null;
            head.Add(one[0]);
        }

        var lines = Encoding.ASCII.GetString([.. head]).Split("\r\n");
        Assert.StartsWith("POST /dns-query HTTP/1.1", lines[0], StringComparison.Ordinal);
        Assert.Contains(lines, l => l.Equals("Content-Type: application/dns-message", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(lines, l => l.StartsWith("Host: " + Name, StringComparison.OrdinalIgnoreCase));
        var length = int.Parse(lines.Single(l => l.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))[15..].Trim(), System.Globalization.CultureInfo.InvariantCulture);
        var body = new byte[length];
        await s.ReadExactlyAsync(body, _cts.Token);
        return body;
    }

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync();
        _listener.Stop();
        await _loop;
        Certificate.Dispose();
    }
}

/// <summary>DNS Benchmark (D-148): plan, statistics, validation, ranking and the runner against loopback fixtures only.</summary>
public class DnsBenchmarkTests
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;

    // generous default: a loaded CI machine must not turn a loopback reply into a timeout; timeout tests pass their own
    private static DnsBenchmarkSettings Settings(int rounds = 3, int timeoutMs = 5000, int qps = 200, int concurrency = 4) => new DnsBenchmarkSettings
    {
        Rounds = rounds, TimeoutMs = timeoutMs, QueriesPerSecond = qps, Concurrency = concurrency, RepeatedName = "www.lab.test", NegativeDomain = "lab.test",
        Domains = ["a.lab.test", "b.lab.test", "c.lab.test", "d.lab.test"],
    };

    /// <summary>An address for every A query; NXDOMAIN for random negative-test names.</summary>
    private static byte[]? Lab(ushort id, string n, ushort t, bool tcp) =>
        n.StartsWith("ipm-", StringComparison.Ordinal) ? DnsFixture.Reply(id, n, t, 3, false) : DnsFixture.Reply(id, n, t, 0, false, (1, 60, [192, 0, 2, 7]));

    private static DnsBenchResolver Udp(DnsFixture f, string name = "lab") => new() { Name = name, Address = "127.0.0.1", Port = f.EndPoint.Port, Protocol = DnsBenchProtocol.Udp };

    private static async Task<DnsBenchSnapshot> RunAsync(DnsBenchmarkSettings s, params DnsBenchResolver[] r)
    {
        var run = new DnsBenchmarkRun(s, r, seed: 42);
        await run.RunAsync(Ct).WaitAsync(TimeSpan.FromSeconds(60), Ct);
        return run.Snapshot();
    }

    // ---------------- plan ----------------

    [Fact]
    public void Every_resolver_gets_the_same_workload_in_a_reproducible_interleaved_order()
    {
        var s = Settings(rounds: 6);
        var a = DnsBenchPlan.Build(5, s, 7);
        Assert.Equal(a.Rounds.Select(r => r.Select(t => t[0].Resolver)), DnsBenchPlan.Build(5, s, 7).Rounds.Select(r => r.Select(t => t[0].Resolver))); // same seed, same order
        Assert.NotEqual(a.Rounds.Select(r => string.Join(",", r.Select(t => t[0].Resolver))), DnsBenchPlan.Build(5, s, 8).Rounds.Select(r => string.Join(",", r.Select(t => t[0].Resolver))));
        Assert.True(a.Rounds.Select(r => r[0][0].Resolver).Distinct().Count() > 1); // the first resolver of a round changes
        for (var i = 0; i < 5; i++)
        {
            Assert.Equal(6, a.Queries.Count(q => q.Resolver == i && q.Kind == DnsBenchKind.Repeated));
            Assert.Equal(6, a.Queries.Count(q => q.Resolver == i && q.Kind == DnsBenchKind.Negative));
            Assert.Equal(4, a.Queries.Count(q => q.Resolver == i && q.Kind == DnsBenchKind.Lookup)); // each name once: rounds beyond the list have no lookup
        }

        foreach (var round in a.Rounds)
        {
            Assert.Equal(5, round.Count); // one turn per resolver
            var lookups = round.SelectMany(t => t).Where(q => q.Kind == DnsBenchKind.Lookup).ToList();
            Assert.True(lookups.Count is 0 or 5);
            Assert.True(lookups.Select(q => q.Name).Distinct().Count() <= 1); // the same name for everyone
        }

        var negatives = a.Queries.Where(q => q.Kind == DnsBenchKind.Negative).Select(q => q.Name).ToList();
        Assert.Equal(negatives.Count, negatives.Distinct().Count());
        Assert.All(negatives, n => Assert.Matches("^ipm-[a-z0-9]{12}\\.lab\\.test$", n));
        Assert.Equal(4, a.LookupNames.Count);
    }

    // ---------------- statistics and ranking ----------------

    private static DnsBenchSample Ok(double ms, DnsBenchKind k = DnsBenchKind.Lookup) => new(k, DnsBenchOutcome.Answer, ms, 0, 1, true, "");

    [Fact]
    public void Median_and_p95_use_valid_answers_only()
    {
        var samples = Enumerable.Range(1, 20).Select(i => Ok(i)).Concat([new DnsBenchSample(DnsBenchKind.Lookup, DnsBenchOutcome.Answer, 0.1, 2, 0, false, "SERVFAIL"),
            new DnsBenchSample(DnsBenchKind.Lookup, DnsBenchOutcome.Timeout, 2000, -1, 0, false, "t"), new DnsBenchSample(DnsBenchKind.Lookup, DnsBenchOutcome.Cancelled, 5, -1, 0, false, "")]).ToList();
        var s = DnsBenchmark.Stats(23, samples);
        Assert.Equal(10.5, s.MedianMs);
        Assert.Equal(19, s.P95Ms); // nearest rank: ceil(0.95 × 20) = 19th
        Assert.Equal(1, s.MinMs);
        Assert.Equal(22, s.Completed); // the cancelled query is not counted
        Assert.Equal(20, s.Valid);
        Assert.Equal(1, s.Timeouts);
        Assert.Equal(1, s.Errors);
        Assert.Equal(3, DnsBenchmark.Percentile([1, 2, 3, 4, 5], 0.5));
        Assert.Null(DnsBenchmark.Percentile([], 0.95));
    }

    private static DnsBenchResolverResult Result(int i, double lookupMs, int valid, int completed, int planned, int rewritten = 0, int negativeValid = 1, int nx = -1)
    {
        nx = nx < 0 ? negativeValid : nx; // a valid negative answer is NXDOMAIN unless the test says it was an empty NOERROR
        var lookup = new DnsBenchStats(planned, completed, valid, 0, completed - valid, lookupMs, lookupMs, lookupMs, lookupMs, lookupMs, 0, 0, 0, 0);
        var neg = new DnsBenchStats(1, 1, negativeValid, 0, 1 - negativeValid, 1, 1, 1, 1, 1, 0, rewritten, 0, 0, NxDomain: nx);
        return new DnsBenchResolverResult(i, new DnsBenchResolver { Name = "r" + i, Address = "192.0.2." + (i + 1) },
            new Dictionary<DnsBenchKind, DnsBenchStats> { [DnsBenchKind.Lookup] = lookup, [DnsBenchKind.Negative] = neg }, DnsBenchStats.Empty, DnsBenchVerdict.Testing, null, "", "");
    }

    [Fact]
    public void Fast_failures_incomplete_runs_and_rewriters_are_never_ranked()
    {
        var judged = DnsBenchmark.Judge(
        [
            Result(0, 40, 20, 20, 20),
            Result(1, 1, 10, 20, 20), // fast but half the answers invalid
            Result(2, 2, 10, 10, 20), // fast but stopped half way
            Result(3, 30, 20, 20, 20),
            Result(4, 5, 20, 20, 20, rewritten: 1, negativeValid: 0), // answers made-up addresses for a name that does not exist
        ], running: false);
        Assert.Equal(2, judged[0].Rank);
        Assert.Equal(1, judged[3].Rank);
        Assert.Equal(DnsBenchVerdict.Unreliable, judged[1].Verdict);
        Assert.Equal(DnsBenchVerdict.Incomplete, judged[2].Verdict);
        Assert.Equal(DnsBenchVerdict.RewritesNxDomain, judged[4].Verdict);
        Assert.All(judged.Where(r => r.Rank is null), r => Assert.NotEmpty(r.StatusText)); // the reason is written out, never colour only
        // a wildcard in the test domain (nobody answers NXDOMAIN) flags nobody
        Assert.All(DnsBenchmark.Judge([Result(0, 5, 20, 20, 20, 1, 0), Result(1, 6, 20, 20, 20, 1, 0)], false), r => Assert.Equal(DnsBenchVerdict.Ranked, r.Verdict));
        Assert.All(DnsBenchmark.Judge([Result(0, 5, 20, 20, 20)], running: true), r => Assert.Null(r.Rank)); // nothing is ranked while running
        // an empty NOERROR (no NXDOMAIN anywhere) is no evidence that addresses for a nonexistent name are rewritten
        Assert.All(DnsBenchmark.Judge([Result(0, 5, 20, 20, 20, nx: 0), Result(1, 6, 20, 20, 20, 1, 0)], false), r => Assert.NotEqual(DnsBenchVerdict.RewritesNxDomain, r.Verdict));
    }

    [Fact]
    public void Replies_must_repeat_the_id_flags_and_question()
    {
        DnsMessage M(ushort id, string name, ushort type, int flags = 0x8180) => DnsWire.Parse(Patch(DnsFixture.Reply(id, name, type, 0, false), flags));
        static byte[] Patch(byte[] b, int flags)
        {
            BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(2), (ushort)flags);
            return b;
        }

        Assert.Null(DnsBenchmark.Mismatch(M(7, "WWW.Lab.Test", 1), 7, "www.lab.test.", 1)); // case and trailing dot do not matter
        Assert.Contains("ID", DnsBenchmark.Mismatch(M(8, "www.lab.test", 1), 7, "www.lab.test", 1), StringComparison.Ordinal);
        Assert.Contains("QR", DnsBenchmark.Mismatch(M(7, "www.lab.test", 1, 0x0100), 7, "www.lab.test", 1), StringComparison.Ordinal);
        Assert.Contains("opcode", DnsBenchmark.Mismatch(M(7, "www.lab.test", 1, 0x8980), 7, "www.lab.test", 1), StringComparison.Ordinal);
        Assert.Contains("question", DnsBenchmark.Mismatch(M(7, "other.lab.test", 1), 7, "www.lab.test", 1), StringComparison.Ordinal);
        Assert.Contains("question", DnsBenchmark.Mismatch(M(7, "www.lab.test", 28), 7, "www.lab.test", 1), StringComparison.Ordinal);
        Assert.Equal((true, false), DnsBenchmark.Classify(DnsBenchKind.Negative, 3, 0));
        Assert.Equal((false, true), DnsBenchmark.Classify(DnsBenchKind.Negative, 0, 2));
        Assert.Equal((true, false), DnsBenchmark.Classify(DnsBenchKind.Lookup, 0, 0)); // no AAAA is a legitimate answer
        Assert.Equal((false, false), DnsBenchmark.Classify(DnsBenchKind.Lookup, 2, 0));
    }

    // ---------------- runner over UDP and TCP ----------------

    [Fact]
    public async Task Resolvers_are_measured_once_per_query_and_ranked_by_lookup_time()
    {
        await using var fast = new DnsFixture(Lab);
        await using var slow = new DnsFixture(Lab) { DelayMs = 40 };
        var s = await RunAsync(Settings(), Udp(fast, "fast"), Udp(slow, "slow"));
        Assert.False(s.Running);
        Assert.Equal(s.PlannedQueries, s.CompletedQueries);
        Assert.Equal(1 + 9, fast.UdpQueries); // warm-up + 3 rounds × (repeated, lookup, negative); never a retry
        Assert.Equal(1, s.Resolvers[0].Rank);
        Assert.Equal(2, s.Resolvers[1].Rank);
        Assert.True(s.Resolvers[1][DnsBenchKind.Lookup].MedianMs >= 35);
        Assert.All(s.Resolvers, r => Assert.Equal(3, r[DnsBenchKind.Repeated].Valid));
        Assert.All(s.Resolvers, r => Assert.Equal(3, r[DnsBenchKind.Negative].Valid)); // NXDOMAIN is the right answer there
        Assert.Equal(0, fast.TcpQueries);
    }

    [Fact]
    public async Task A_truncated_reply_is_asked_again_over_tcp_and_recorded()
    {
        await using var f = new DnsFixture((id, n, t, tcp) => tcp ? Lab(id, n, t, tcp) : DnsFixture.Reply(id, n, t, 0, true));
        var s = await RunAsync(Settings(rounds: 1), Udp(f));
        var r = s.Resolvers[0];
        Assert.Equal(1, r[DnsBenchKind.Lookup].TcpFallbacks);
        Assert.Equal(1, r[DnsBenchKind.Lookup].Valid);
        Assert.Equal(4, f.TcpQueries); // warm-up and the three measured queries
        Assert.Equal(DnsBenchVerdict.Ranked, r.Verdict);
    }

    [Fact]
    public async Task Explicit_tcp_opens_a_connection_per_query()
    {
        await using var f = new DnsFixture(Lab);
        var s = await RunAsync(Settings(rounds: 2), new DnsBenchResolver { Address = "127.0.0.1", Port = f.EndPoint.Port, Protocol = DnsBenchProtocol.Tcp });
        Assert.Equal(0, f.UdpQueries);
        Assert.Equal(1 + 6, f.TcpQueries);
        Assert.Equal(1, s.Resolvers[0].Rank);
    }

    [Fact]
    public async Task A_partial_cname_chain_is_resolved_to_its_end()
    {
        await using var f = new DnsFixture((id, n, t, _) => n switch
        {
            "a.lab.test" => DnsFixture.Reply(id, n, t, 0, false, (5, 60, DnsFixture.Name("edge.cdn.test"))),
            "edge.cdn.test" => DnsFixture.Reply(id, n, t, 0, false, (1, 60, [192, 0, 2, 9])),
            _ => Lab(id, n, t, false),
        });
        var s = await RunAsync(Settings(rounds: 1) with { Domains = ["a.lab.test"] }, Udp(f));
        var lookup = s.Resolvers[0][DnsBenchKind.Lookup];
        Assert.Equal(1, lookup.Valid);
        Assert.Equal(1, lookup.CnameFollowUps);
        Assert.Equal(1 + 3 + 1, f.UdpQueries);
    }

    [Fact]
    public async Task A_silent_resolver_times_out_once_per_query_and_is_reported_as_no_reply()
    {
        await using var f = new DnsFixture((_, _, _, _) => null);
        await using var spoof = new DnsFixture((id, n, t, _) => DnsFixture.Reply((ushort)(id ^ 0xFFFF), n, t, 0, false, (1, 1, [10, 0, 0, 1]))); // wrong ID: ignored
        var s = await RunAsync(Settings(rounds: 1, timeoutMs: 200), Udp(f, "silent"), Udp(spoof, "spoof"));
        Assert.All(s.Resolvers, r =>
        {
            Assert.Equal(DnsBenchVerdict.Unreachable, r.Verdict);
            Assert.Equal("No reply", r.StatusText);
            Assert.Null(r.Rank);
            // warm-up + 2 measured timeouts sideline it; the third query is skipped, not a timeout that never happened
            Assert.Equal(2, r.Stats.Values.Sum(x => x.Timeouts));
            Assert.Equal(1, r.Stats.Values.Sum(x => x.Skipped));
            Assert.Equal(0, r.Stats.Values.Sum(x => x.Errors));
        });
        Assert.Equal(DnsBenchmarkRun.SidelineAfter, f.UdpQueries); // single attempts, no hidden retry; sidelined after 3 timeouts in a row
        Assert.Equal(s.PlannedQueries, s.CompletedQueries); // the skipped ones are accounted for
    }

    [Fact]
    public async Task The_query_rate_and_concurrency_are_bounded()
    {
        await using var f = new DnsFixture(Lab);
        var sw = Stopwatch.StartNew();
        await RunAsync(Settings(rounds: 3, qps: 20), Udp(f));
        Assert.True(sw.Elapsed >= TimeSpan.FromSeconds((10 - 1) / 20.0 * 0.95), $"10 queries at 20 per second took {sw.Elapsed.TotalMilliseconds:0} ms");

        // four resolvers that each take 100 ms: one at a time takes the sum, four at a time about a quarter
        var slow = new List<DnsFixture>();
        for (var i = 0; i < 4; i++) slow.Add(new DnsFixture(Lab) { DelayMs = 100 });
        try
        {
            sw.Restart();
            await RunAsync(Settings(rounds: 1, concurrency: 1), [.. slow.Select(x => Udp(x))]);
            var serial = sw.Elapsed;
            Assert.True(serial >= TimeSpan.FromMilliseconds(4 * 4 * 100 * 0.95), $"serial {serial.TotalMilliseconds:0} ms");
            sw.Restart();
            await RunAsync(Settings(rounds: 1, concurrency: 4), [.. slow.Select(x => Udp(x))]);
            Assert.True(sw.Elapsed < serial * 0.6, $"parallel {sw.Elapsed.TotalMilliseconds:0} ms vs serial {serial.TotalMilliseconds:0} ms");
        }
        finally
        {
            foreach (var x in slow) await x.DisposeAsync();
        }
    }

    [Fact]
    public async Task Stop_cancels_promptly_keeps_partial_results_and_counts_no_failure()
    {
        await using var fast = new DnsFixture(Lab);
        await using var silent = new DnsFixture((_, _, _, _) => null);
        var run = new DnsBenchmarkRun(Settings(rounds: 50, timeoutMs: 2000), [Udp(fast), Udp(silent)], seed: 1);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var task = run.RunAsync(cts.Token);
        // the silent warm-up takes the 2 s timeout; stop once the fast resolver has its first round, while the silent one waits
        for (var i = 0; i < 100 && run.Snapshot().Resolvers[0].Stats.Values.Sum(x => x.Valid) < 3; i++) await Task.Delay(50, Ct);
        await Task.Delay(100, Ct);
        Assert.True(run.Snapshot().Running);
        var sw = Stopwatch.StartNew();
        await cts.CancelAsync();
        await task.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(1), $"stop took {sw.Elapsed.TotalMilliseconds:0} ms");
        var s = run.Snapshot();
        Assert.True(s.Cancelled);
        Assert.False(s.Running);
        Assert.True(s.CompletedQueries < s.PlannedQueries);
        Assert.All(s.Resolvers, r => Assert.Null(r.Rank)); // an incomplete run has no winner
        Assert.Equal(0, s.Resolvers[1].Stats.Values.Sum(x => x.Completed)); // the query cut short by Stop is not a timeout
        Assert.True(s.Resolvers[0].Stats.Values.Sum(x => x.Valid) > 0); // what was measured is kept
        Assert.Equal(DnsBenchVerdict.Incomplete, s.Resolvers[0].Verdict);
        await Assert.ThrowsAsync<InvalidOperationException>(() => run.RunAsync(Ct)); // a run is used once
    }

    // ---------------- DoT and DoH ----------------

    [Fact]
    public async Task Dot_reuses_one_validated_connection_and_times_its_set_up_separately()
    {
        await using var f = new TlsDnsFixture(https: false, Lab);
        DnsBenchmarkRun.CertificateValidationOverride = f.TrustThisCertificate;
        try
        {
            var s = await RunAsync(Settings(rounds: 3), f.Resolver());
            var r = s.Resolvers[0];
            Assert.Equal(1, f.Handshakes);
            Assert.Equal(1 + 9, f.Queries);
            Assert.Equal(1, r.SetUp.Completed); // the warm-up query that opened the connection
            Assert.Equal(9, r.Stats.Values.Sum(x => x.Valid));
            Assert.Equal(1, r.Rank);
        }
        finally
        {
            DnsBenchmarkRun.CertificateValidationOverride = null;
        }
    }

    [Fact]
    public async Task A_connection_the_server_closes_is_reopened_and_recorded_as_set_up()
    {
        await using var f = new TlsDnsFixture(https: false, Lab) { QueriesPerConnection = 4 };
        DnsBenchmarkRun.CertificateValidationOverride = f.TrustThisCertificate;
        try
        {
            var s = await RunAsync(Settings(rounds: 3), f.Resolver());
            var r = s.Resolvers[0];
            Assert.Equal(9, r.Stats.Values.Sum(x => x.Valid));
            Assert.True(f.Handshakes >= 3, $"{f.Handshakes} handshakes");
            Assert.Equal(f.Handshakes, r.SetUp.Completed);
        }
        finally
        {
            DnsBenchmarkRun.CertificateValidationOverride = null;
        }
    }

    [Fact]
    public async Task An_untrusted_or_wrong_name_certificate_fails_and_stops_that_resolver()
    {
        await using var f = new TlsDnsFixture(https: false, Lab);
        var s = await RunAsync(Settings(rounds: 3), f.Resolver()); // the system does not trust the fixture's certificate
        Assert.Equal(DnsBenchVerdict.TlsFailed, s.Resolvers[0].Verdict);
        Assert.Equal("TLS failed", s.Resolvers[0].StatusText);
        Assert.StartsWith("TLS: ", s.Resolvers[0].LastError, StringComparison.Ordinal); // the reason, for the details
        Assert.Equal(0, f.Queries); // nothing is sent over a connection that failed validation
        Assert.Equal(s.PlannedQueries, s.CompletedQueries); // the rest is skipped, not left hanging

        DnsBenchmarkRun.CertificateValidationOverride = f.TrustThisCertificate;
        try
        {
            var wrong = await RunAsync(Settings(rounds: 1), f.Resolver("other.fixture.test"));
            Assert.Equal(DnsBenchVerdict.TlsFailed, wrong.Resolvers[0].Verdict);
            Assert.Equal(0, f.Queries);
        }
        finally
        {
            DnsBenchmarkRun.CertificateValidationOverride = null;
        }
    }

    [Fact]
    public async Task Doh_posts_dns_messages_on_one_connection_and_reports_http_errors()
    {
        await using var f = new TlsDnsFixture(https: true, (id, n, t, tcp) =>
        {
            Assert.Equal(0, id); // RFC 8484: ID 0
            return Lab(id, n, t, tcp);
        });
        DnsBenchmarkRun.CertificateValidationOverride = f.TrustThisCertificate;
        try
        {
            var s = await RunAsync(Settings(rounds: 3), f.Resolver());
            Assert.Equal(1, f.Connections);
            Assert.Equal(1 + 9, f.Queries);
            Assert.Equal(1, s.Resolvers[0].SetUp.Completed);
            Assert.Equal(1, s.Resolvers[0].Rank);

            f.HttpStatus = 500;
            var failed = await RunAsync(Settings(rounds: 1), f.Resolver());
            Assert.Null(failed.Resolvers[0].Rank);
            Assert.Contains("HTTP 500", failed.Resolvers[0].LastError, StringComparison.Ordinal);
        }
        finally
        {
            DnsBenchmarkRun.CertificateValidationOverride = null;
        }

        var untrusted = await RunAsync(Settings(rounds: 1), f.Resolver());
        Assert.Equal(DnsBenchVerdict.TlsFailed, untrusted.Resolvers[0].Verdict);
    }

    // ---------------- lists and exports ----------------

    [Fact]
    public void Resolver_lists_round_trip_and_duplicates_are_merged()
    {
        var (list, errors) = DnsBenchmark.ParseList("""
            # comment
            1.1.1.1 Cloudflare
            tcp 192.0.2.53:5353 Lab TCP
            tls 9.9.9.9 dns.quad9.net Quad9
            https [2001:db8::53]:8443 https://doh.lab.test/q Lab DoH
            https 8.8.8.8 https://dns.google/dns-query
            udp nonsense
            tls 192.0.2.1
            """);
        Assert.Equal(5, list.Count);
        Assert.Equal(2, errors.Count);
        Assert.Equal(("Cloudflare", DnsBenchProtocol.Udp, 53), (list[0].Name, list[0].Protocol, list[0].EffectivePort));
        Assert.Equal((5353, "Lab TCP"), (list[1].Port, list[1].Name));
        Assert.Equal(("dns.quad9.net", 853), (list[2].TlsName, list[2].EffectivePort));
        Assert.Equal(("doh.lab.test", "/q", 8443, true), (list[3].TlsName, list[3].EffectivePath, list[3].EffectivePort, list[3].IsIpv6));
        Assert.Equal("/dns-query", list[4].EffectivePath);
        var (again, none) = DnsBenchmark.ParseList(DnsBenchmark.FormatList(list));
        Assert.Empty(none);
        Assert.Equal(list.Select(r => r.Key), again.Select(r => r.Key));
        Assert.Equal(list.Select(r => r.Name), again.Select(r => r.Name));
        var merged = DnsBenchmark.Merge(list, [new DnsBenchResolver { Address = "1.1.1.1" }, new DnsBenchResolver { Address = "1.1.1.1", Protocol = DnsBenchProtocol.Tcp }]);
        Assert.Equal(6, merged.Count); // UDP 1.1.1.1 was there; TCP is another endpoint
        Assert.All(DnsBenchmark.Presets.SelectMany(g => g.Resolvers), r => Assert.Empty(r.Validate()));
        Assert.Equal(DnsBenchmark.Presets.SelectMany(g => g.Resolvers).Count(), DnsBenchmark.Merge([], DnsBenchmark.Presets.SelectMany(g => g.Resolvers)).Count);
    }

    [Fact]
    public async Task Exports_carry_the_results_and_the_run_parameters()
    {
        await using var f = new DnsFixture(Lab);
        var s = await RunAsync(Settings(rounds: 2), Udp(f, "Lab, \"quoted\""));
        var csv = DnsBenchmark.Csv(s);
        var lines = csv.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.StartsWith("rank,status,name,protocol", lines[0], StringComparison.Ordinal);
        Assert.Equal(1 + 3, lines.Length); // one row per workload
        Assert.Contains("\"Lab, \"\"quoted\"\"\"", lines[1], StringComparison.Ordinal);
        Assert.Contains(",42,2,5000,200,4,A,", lines[1], StringComparison.Ordinal); // seed, rounds, timeout, rate, concurrency, type
        var json = System.Text.Json.JsonDocument.Parse(DnsBenchmark.Json(s)).RootElement;
        Assert.Equal(42, json.GetProperty("parameters").GetProperty("seed").GetInt32());
        Assert.Equal("www.lab.test", json.GetProperty("parameters").GetProperty("repeatedName").GetString());
        Assert.Equal(2, json.GetProperty("resolvers")[0].GetProperty("tests").GetProperty("Repeated").GetProperty("Valid").GetInt32());
        // the same seed reproduces the same order
        Assert.Equal(DnsBenchPlan.Build(1, s.Settings, 42).Queries.Select(q => q.Kind), new DnsBenchmarkRun(s.Settings, [Udp(f)], 42).Plan.Queries.Select(q => q.Kind));
    }
}
