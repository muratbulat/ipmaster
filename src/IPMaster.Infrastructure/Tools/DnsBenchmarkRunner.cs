using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using IPMaster.Core.Tools;

namespace IPMaster.Infrastructure.Tools;

/// <summary>
/// One DNS Benchmark run (D-148). Every query goes straight to the resolver (never through the OS resolver), is sent once and
/// timed with the monotonic clock from the first byte sent to the last byte received; the rate limiter's wait is never part of a
/// sample. Bounded: one turn per resolver in flight, at most <see cref="DnsBenchmarkSettings.Concurrency"/> resolvers at once,
/// a global query rate, and samples kept only up to the plan's size. Nothing touches the system's DNS settings.
/// The UI polls <see cref="Snapshot"/>; the runner never calls back per response.
/// </summary>
public sealed class DnsBenchmarkRun
{
    private readonly DnsBenchmarkSettings _settings;
    private readonly IReadOnlyList<DnsBenchResolver> _resolvers;
    private readonly State[] _state;
    private readonly Stopwatch _clock = new();
    private readonly object _pace = new();
    private long _nextSend;
    private int _completed;
    private int _started;
    private volatile bool _running;
    private volatile bool _cancelled;

    /// <summary>Tests only: accepts the loopback fixtures' self-signed certificates (production keeps the system's validation).</summary>
    internal static RemoteCertificateValidationCallback? CertificateValidationOverride { get; set; }

    public DnsBenchmarkRun(DnsBenchmarkSettings settings, IReadOnlyList<DnsBenchResolver> resolvers, int seed = 0)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(resolvers);
        if (settings.Validate() is { Count: > 0 } invalid) throw new ArgumentException(string.Join(" ", invalid), nameof(settings));
        if (resolvers.Count is 0 or > DnsBenchmarkSettings.MaxResolvers) throw new ArgumentException($"1 to {DnsBenchmarkSettings.MaxResolvers} resolvers.", nameof(resolvers));
        foreach (var r in resolvers)
        {
            if (r.Validate() is { Count: > 0 } bad) throw new ArgumentException($"{r.Endpoint}: {bad[0]}", nameof(resolvers));
        }
        _settings = settings;
        _resolvers = resolvers;
        Seed = seed != 0 ? seed : settings.Seed != 0 ? settings.Seed : Random.Shared.Next(1, int.MaxValue);
        Plan = DnsBenchPlan.Build(resolvers.Count, settings, Seed);
        var planned = resolvers.Select(_ => Enum.GetValues<DnsBenchKind>().ToDictionary(k => k, _ => 0)).ToArray();
        foreach (var q in Plan.Rounds.SelectMany(round => round).SelectMany(turn => turn)) planned[q.Resolver][q.Kind]++;
        _state = [.. planned.Select(p => new State(p))];
    }

    /// <summary>A resolver that never answered is sidelined after this many timeouts in a row (its remaining queries are not sent).</summary>
    public const int SidelineAfter = 3;

    public int Seed { get; }

    public DnsBenchPlan Plan { get; }

    public DateTimeOffset Started { get; private set; }

    private sealed class State(Dictionary<DnsBenchKind, int> planned)
    {
        public readonly Dictionary<DnsBenchKind, int> Planned = planned;
        public readonly List<DnsBenchSample> Samples = new(planned.Values.Sum());
        public readonly List<DnsBenchSample> SetUps = [];
        public string LastError = "";
        public string? Fatal;
        public DnsBenchOutcome FatalOutcome;
        public int SilentInARow;
        public bool Answered;
        public bool Testing;
    }

    /// <summary>Runs the plan once; returns when it is done or cancelled (partial results stay in <see cref="Snapshot"/>).</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        if (Interlocked.Exchange(ref _started, 1) != 0) throw new InvalidOperationException("A run starts once.");
        _running = true;
        Started = DateTimeOffset.Now;
        _clock.Start();
        var transports = new List<BenchTransport>(_resolvers.Count);
        var options = new ParallelOptions { MaxDegreeOfParallelism = Math.Min(_settings.Concurrency, _resolvers.Count), CancellationToken = ct };
        try
        {
            foreach (var r in _resolvers) transports.Add(Transport(r)); // inside the try: whatever was built is disposed
            // warm-up (not measured): the repeated name is asked once, and encrypted resolvers open their connection (a set-up sample)
            await Parallel.ForEachAsync(Enumerable.Range(0, _resolvers.Count), options, async (i, token) =>
            {
                var warm = await ExchangeAsync(transports[i], DnsBenchKind.Repeated, DnsBenchmark.Normalize(_settings.RepeatedName), token).ConfigureAwait(false);
                Record(i, warm, countsAsQuery: false);
            }).ConfigureAwait(false);
            foreach (var round in Plan.Rounds)
            {
                await Parallel.ForEachAsync(round, options, async (turn, token) =>
                {
                    foreach (var q in turn)
                    {
                        var st = _state[q.Resolver];
                        var sample = st.Fatal is { } fatal
                            ? new DnsBenchSample(q.Kind, DnsBenchOutcome.Skipped, 0, -1, 0, false, fatal, Queries: 0) // not sent: refused certificate or sidelined
                            : await ExchangeAsync(transports[q.Resolver], q.Kind, q.Name, token).ConfigureAwait(false);
                        Record(q.Resolver, sample, countsAsQuery: true);
                        if (sample.Outcome == DnsBenchOutcome.Cancelled) return;
                    }
                }).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _cancelled = true;
        }
        finally
        {
            foreach (var t in transports) await t.DisposeAsync().ConfigureAwait(false);
            _clock.Stop();
            foreach (var s in _state)
            {
                lock (s) s.Testing = false;
            }

            _running = false;
        }
    }

    private void Record(int i, DnsBenchSample sample, bool countsAsQuery)
    {
        var st = _state[i];
        lock (st)
        {
            st.Testing = true;
            if (sample.Outcome == DnsBenchOutcome.Cancelled) return; // the user stopped: neither a failure nor a sample
            if (sample.SetUp) st.SetUps.Add(sample);
            if (!sample.Valid && sample.Detail.Length > 0 && st.Fatal is null) st.LastError = sample.Detail;
            if (sample.Outcome == DnsBenchOutcome.TlsError && st.Fatal is null) (st.Fatal, st.FatalOutcome, st.LastError) = (sample.Detail, DnsBenchOutcome.TlsError, "TLS: " + sample.Detail);
            st.Answered |= sample.Outcome == DnsBenchOutcome.Answer;
            st.SilentInARow = sample.Outcome == DnsBenchOutcome.Timeout && sample.Queries > 0 ? st.SilentInARow + 1 : 0;
            if (!st.Answered && st.SilentInARow >= SidelineAfter && st.Fatal is null)
                (st.Fatal, st.FatalOutcome) = ($"Not sent: no reply to {SidelineAfter} queries in a row.", DnsBenchOutcome.Timeout); // a dead resolver costs 3 timeouts, not every round
            if (!countsAsQuery) return;
            if (st.Samples.Count < st.Samples.Capacity) st.Samples.Add(sample);
        }

        Interlocked.Increment(ref _completed);
    }

    public DnsBenchSnapshot Snapshot()
    {
        var results = new List<DnsBenchResolverResult>(_resolvers.Count);
        for (var i = 0; i < _resolvers.Count; i++)
        {
            var st = _state[i];
            lock (st)
            {
                var stats = st.Planned.ToDictionary(p => p.Key, p => DnsBenchmark.Stats(p.Value, st.Samples.Where(s => s.Kind == p.Key).ToList()));
                // set-up latency counts every new connection that answered, valid answer or not
                var setUp = DnsBenchmark.Stats(st.SetUps.Count, [.. st.SetUps.Select(s => s with { Valid = s.Outcome == DnsBenchOutcome.Answer, SetUp = false })]);
                var verdict = st.Fatal is not null && st.FatalOutcome == DnsBenchOutcome.TlsError ? DnsBenchVerdict.TlsFailed : st.Testing ? DnsBenchVerdict.Testing : DnsBenchVerdict.Waiting;
                results.Add(new DnsBenchResolverResult(i, _resolvers[i], stats, setUp, verdict, null, st.Fatal is not null && st.FatalOutcome == DnsBenchOutcome.TlsError ? "TLS failed" : "", st.LastError));
            }
        }

        var running = _running;
        return new DnsBenchSnapshot(_settings, Seed, Started, _clock.Elapsed, Volatile.Read(ref _completed), Plan.Total, running, _cancelled, DnsBenchmark.Judge(results, running));
    }

    // ---------------- one measured transaction ----------------

    /// <summary>Waits for the next send slot of the global query rate (outside every measured time).</summary>
    private async ValueTask PaceAsync(CancellationToken ct)
    {
        long wait;
        lock (_pace)
        {
            var now = Stopwatch.GetTimestamp();
            var slot = Math.Max(now, _nextSend);
            _nextSend = slot + (Stopwatch.Frequency / _settings.QueriesPerSecond);
            wait = slot - now;
        }

        if (wait > 0) await Task.Delay(TimeSpan.FromSeconds((double)wait / Stopwatch.Frequency), ct).ConfigureAwait(false);
    }

    /// <summary>The query and, when the answer stops at an alias, the rest of the chain (at most 8 follow-ups, loops stopped).</summary>
    private async Task<DnsBenchSample> ExchangeAsync(BenchTransport t, DnsBenchKind kind, string name, CancellationToken ct)
    {
        var type = (ushort)_settings.QueryType;
        var timeout = TimeSpan.FromMilliseconds(_settings.TimeoutMs);
        double ms = 0;
        var queries = 0;
        var fallback = false;
        var setUp = false;
        var seen = new HashSet<string>(StringComparer.Ordinal) { name };
        var current = name;
        for (var hop = 0; ; hop++)
        {
            Exchange x;
            try
            {
                x = await t.ExchangeAsync(current, type, timeout, PaceAsync, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return new DnsBenchSample(kind, DnsBenchOutcome.Cancelled, ms, -1, 0, false, "");
            }

            ms += x.Ms;
            queries += x.Queries;
            fallback |= x.TcpFallback;
            setUp |= x.SetUp;
            if (x.Outcome != DnsBenchOutcome.Answer) return new DnsBenchSample(kind, x.Outcome, ms, -1, 0, false, x.Detail, queries, fallback, setUp, CnameFollowUps: hop);
            var m = x.Message!;
            var (records, alias) = DnsBenchmark.Answer(m, current, type);
            if (m.Rcode == 0 && records == 0 && alias is not null && kind != DnsBenchKind.Negative)
            {
                if (hop >= DnsWireLimits.MaxCnameHops || !seen.Add(alias))
                    return new DnsBenchSample(kind, DnsBenchOutcome.Answer, ms, 2, 0, false, hop >= DnsWireLimits.MaxCnameHops ? "CNAME chain too long." : "CNAME loop.", queries, fallback, setUp, CnameFollowUps: hop);
                current = alias; // a partial chain: resolve its end, timed as part of this lookup
                continue;
            }

            var (valid, rewritten) = DnsBenchmark.Classify(kind, m.Rcode, records);
            return new DnsBenchSample(kind, DnsBenchOutcome.Answer, ms, m.Rcode, records, valid, valid ? "" : DnsWire.RcodeName(m.Rcode) + (rewritten ? " expected, got addresses" : ""),
                queries, fallback, setUp, rewritten, hop);
        }
    }

    private static BenchTransport Transport(DnsBenchResolver r) => r.Protocol switch
    {
        DnsBenchProtocol.Udp => new UdpTransport(r),
        DnsBenchProtocol.Tcp => new TcpTransport(r),
        DnsBenchProtocol.Tls => new TlsTransport(r),
        _ => new HttpsTransport(r),
    };

    internal readonly record struct Exchange(DnsBenchOutcome Outcome, DnsMessage? Message, double Ms, int Queries, bool TcpFallback, bool SetUp, string Detail);

    internal abstract class BenchTransport(DnsBenchResolver r) : IAsyncDisposable
    {
        protected IPEndPoint EndPoint { get; } = new(IPAddress.Parse(r.Address), r.EffectivePort);

        protected DnsBenchResolver Resolver { get; } = r;

        protected static double Ms(long start) => Stopwatch.GetElapsedTime(start).TotalMilliseconds;

        protected static ushort NewId() => (ushort)Random.Shared.Next(1, 65536);

        public abstract Task<Exchange> ExchangeAsync(string name, ushort type, TimeSpan timeout, Func<CancellationToken, ValueTask> pace, CancellationToken ct);

        public abstract ValueTask DisposeAsync();

        /// <summary>Maps a failure of one wire query; user cancellation propagates.</summary>
        protected static Exchange Fail(Exception ex, double ms, int queries, bool setUp, TimeSpan timeout, CancellationToken ct)
        {
            if (ex is OperationCanceledException && ct.IsCancellationRequested) throw ex;
            return ex switch
            {
                OperationCanceledException or TimeoutException => new(DnsBenchOutcome.Timeout, null, ms, queries, false, setUp, $"No reply within {timeout.TotalMilliseconds:0} ms."),
                AuthenticationException a => new(DnsBenchOutcome.TlsError, null, ms, queries, false, setUp, a.Message),
                HttpRequestException { InnerException: AuthenticationException a } => new(DnsBenchOutcome.TlsError, null, ms, queries, false, setUp, a.Message),
                HttpRequestException { InnerException: OperationCanceledException or TimeoutException } => new(DnsBenchOutcome.Timeout, null, ms, queries, false, setUp, $"No reply within {timeout.TotalMilliseconds:0} ms."),
                FormatException f => new(DnsBenchOutcome.Malformed, null, ms, queries, false, setUp, f.Message),
                SocketException s => new(DnsBenchOutcome.NetworkError, null, ms, queries, false, setUp, $"{s.SocketErrorCode}: {s.Message}"),
                _ => new(DnsBenchOutcome.NetworkError, null, ms, queries, false, setUp, ex.InnerException?.Message ?? ex.Message),
            };
        }

        protected static Exchange Check(DnsMessage m, ushort id, string name, ushort type, double ms, int queries, bool fallback, bool setUp) =>
            DnsBenchmark.Mismatch(m, id, name, type) is { } why
                ? new(DnsBenchOutcome.Mismatch, null, ms, queries, fallback, setUp, why)
                : new(DnsBenchOutcome.Answer, m, ms, queries, fallback, setUp, "");

        protected static byte[] Framed(byte[] query)
        {
            var framed = new byte[query.Length + 2];
            BinaryPrimitives.WriteUInt16BigEndian(framed, (ushort)query.Length);
            query.CopyTo(framed, 2);
            return framed;
        }

        protected static async Task<byte[]> ReadFramedAsync(Stream s, CancellationToken ct)
        {
            var len = new byte[2];
            await s.ReadExactlyAsync(len, ct).ConfigureAwait(false);
            var body = new byte[BinaryPrimitives.ReadUInt16BigEndian(len)];
            await s.ReadExactlyAsync(body, ct).ConfigureAwait(false);
            return body;
        }

        protected SslClientAuthenticationOptions TlsOptions() => new()
        {
            TargetHost = Resolver.TlsName.Trim().TrimEnd('.'), // SNI and the name the certificate must be valid for
            RemoteCertificateValidationCallback = CertificateValidationOverride,
        };
    }

    /// <summary>UDP, one attempt, a fresh socket (and source port) per query. A truncated reply is asked again once over TCP, timed and recorded.</summary>
    private sealed class UdpTransport(DnsBenchResolver r) : BenchTransport(r)
    {
        public override async Task<Exchange> ExchangeAsync(string name, ushort type, TimeSpan timeout, Func<CancellationToken, ValueTask> pace, CancellationToken ct)
        {
            await pace(ct).ConfigureAwait(false);
            var id = NewId();
            var query = DnsWire.BuildQuery(id, name, type, true);
            var start = Stopwatch.GetTimestamp();
            DnsMessage m;
            try
            {
                using var socket = new Socket(EndPoint.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
                await socket.ConnectAsync(EndPoint, ct).ConfigureAwait(false);
                await socket.SendAsync(query, SocketFlags.None, ct).ConfigureAwait(false);
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(timeout);
                var buffer = new byte[4096];
                while (true)
                {
                    int n;
                    try
                    {
                        n = await socket.ReceiveAsync(buffer, SocketFlags.None, cts.Token).ConfigureAwait(false);
                    }
                    catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionReset)
                    {
                        throw new SocketException((int)SocketError.ConnectionRefused); // ICMP port unreachable
                    }

                    // a reply with another ID or question is not ours (late or spoofed): keep waiting, as a stub resolver does
                    if (DnsWire.TryParse(buffer.AsSpan(0, n), out var reply, out _) && DnsBenchmark.Mismatch(reply, id, name, type) is null)
                    {
                        m = reply;
                        break;
                    }
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException)
            {
                return Fail(ex, Ms(start), 1, false, timeout, ct);
            }

            var udpMs = Ms(start);
            if (!m.Truncated) return new(DnsBenchOutcome.Answer, m, udpMs, 1, false, false, "");
            await pace(ct).ConfigureAwait(false);
            var tcp = await TcpTransport.QueryAsync(EndPoint, name, type, timeout, ct).ConfigureAwait(false);
            return tcp with { Ms = udpMs + tcp.Ms, Queries = 2, TcpFallback = true };
        }

        public override ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>DNS over TCP: a new connection per query, its handshake included in the time (as most stub resolvers use it).</summary>
    private sealed class TcpTransport(DnsBenchResolver r) : BenchTransport(r)
    {
        public override async Task<Exchange> ExchangeAsync(string name, ushort type, TimeSpan timeout, Func<CancellationToken, ValueTask> pace, CancellationToken ct)
        {
            await pace(ct).ConfigureAwait(false);
            return await QueryAsync(EndPoint, name, type, timeout, ct).ConfigureAwait(false);
        }

        public override ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public static async Task<Exchange> QueryAsync(IPEndPoint ep, string name, ushort type, TimeSpan timeout, CancellationToken ct)
        {
            var id = NewId();
            var query = DnsWire.BuildQuery(id, name, type, true);
            var start = Stopwatch.GetTimestamp();
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(timeout);
                using var socket = new Socket(ep.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                await socket.ConnectAsync(ep, cts.Token).ConfigureAwait(false);
                await using var stream = new NetworkStream(socket, ownsSocket: false);
                await stream.WriteAsync(Framed(query), cts.Token).ConfigureAwait(false);
                var m = DnsWire.Parse(await ReadFramedAsync(stream, cts.Token).ConfigureAwait(false));
                return Check(m, id, name, type, Ms(start), 1, false, false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or IOException or FormatException)
            {
                return Fail(ex, Ms(start), 1, false, timeout, ct);
            }
        }
    }

    /// <summary>
    /// DNS over TLS (RFC 7858): one connection, reused for every query. The query that opens it (TCP, TLS handshake with the
    /// system's certificate validation for <see cref="DnsBenchResolver.TlsName"/>, then the answer) is a set-up sample. A reused
    /// connection the server closed is opened again once; that query is recorded as two queries and as set-up.
    /// </summary>
    private sealed class TlsTransport(DnsBenchResolver r) : BenchTransport(r)
    {
        private Socket? _socket;
        private SslStream? _tls;

        public override async Task<Exchange> ExchangeAsync(string name, ushort type, TimeSpan timeout, Func<CancellationToken, ValueTask> pace, CancellationToken ct)
        {
            await pace(ct).ConfigureAwait(false);
            var id = NewId();
            var framed = Framed(DnsWire.BuildQuery(id, name, type, true));
            var start = Stopwatch.GetTimestamp();
            var queries = 0;
            var setUp = false;
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeout);
            while (true)
            {
                queries++;
                var reused = _tls is not null;
                try
                {
                    if (_tls is null)
                    {
                        setUp = true;
                        _socket = new Socket(EndPoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                        await _socket.ConnectAsync(EndPoint, cts.Token).ConfigureAwait(false);
                        _tls = new SslStream(new NetworkStream(_socket, ownsSocket: true));
                        await _tls.AuthenticateAsClientAsync(TlsOptions(), cts.Token).ConfigureAwait(false);
                    }

                    await _tls.WriteAsync(framed, cts.Token).ConfigureAwait(false);
                    var m = DnsWire.Parse(await ReadFramedAsync(_tls, cts.Token).ConfigureAwait(false));
                    return Check(m, id, name, type, Ms(start), queries, false, setUp);
                }
                catch (Exception ex) when (ex is IOException or SocketException && reused && queries == 1 && !cts.IsCancellationRequested)
                {
                    await CloseAsync().ConfigureAwait(false); // the server closed an idle connection: open a new one
                }
                catch (Exception ex) when (ex is OperationCanceledException or SocketException or IOException or FormatException or AuthenticationException)
                {
                    await CloseAsync().ConfigureAwait(false); // a timed-out or failed connection is never reused
                    return Fail(ex, Ms(start), queries, setUp, timeout, ct);
                }
            }
        }

        private async ValueTask CloseAsync()
        {
            if (_tls is not null) await _tls.DisposeAsync().ConfigureAwait(false);
            _socket?.Dispose();
            (_tls, _socket) = (null, null);
        }

        public override ValueTask DisposeAsync() => CloseAsync();
    }

    /// <summary>
    /// DNS over HTTPS (RFC 8484): POST application/dns-message to https://TlsName/path, connected to the configured address (no
    /// lookup of the host name), HTTP/2 when the server offers it, no proxy, no redirects, one pooled connection. A query that had to
    /// open the connection is a set-up sample. Message ID 0, as RFC 8484 recommends.
    /// </summary>
    private sealed class HttpsTransport : BenchTransport
    {
        private readonly HttpClient _http;
        private readonly Uri _uri;
        private int _connects;

        public HttpsTransport(DnsBenchResolver r) : base(r)
        {
            var ep = EndPoint;
            var handler = new SocketsHttpHandler
            {
                UseProxy = false, AllowAutoRedirect = false, UseCookies = false, MaxConnectionsPerServer = 1, PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
                AutomaticDecompression = DecompressionMethods.None,
                SslOptions = new SslClientAuthenticationOptions { RemoteCertificateValidationCallback = CertificateValidationOverride },
                ConnectCallback = async (_, token) =>
                {
                    Interlocked.Increment(ref _connects);
                    var s = new Socket(ep.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                    try
                    {
                        await s.ConnectAsync(ep, token).ConfigureAwait(false);
                        return new NetworkStream(s, ownsSocket: true);
                    }
                    catch
                    {
                        s.Dispose();
                        throw;
                    }
                },
            };
            _http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan, MaxResponseContentBufferSize = 65_535 };
            var port = r.EffectivePort == 443 ? "" : ":" + r.EffectivePort.ToString(System.Globalization.CultureInfo.InvariantCulture);
            _uri = new Uri($"https://{r.TlsName.Trim().TrimEnd('.')}{port}{r.EffectivePath}");
        }

        public override async Task<Exchange> ExchangeAsync(string name, ushort type, TimeSpan timeout, Func<CancellationToken, ValueTask> pace, CancellationToken ct)
        {
            await pace(ct).ConfigureAwait(false);
            var query = DnsWire.BuildQuery(0, name, type, true);
            var connects = Volatile.Read(ref _connects);
            var start = Stopwatch.GetTimestamp();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeout);
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, _uri)
                {
                    Version = HttpVersion.Version20, VersionPolicy = HttpVersionPolicy.RequestVersionOrLower, Content = new ByteArrayContent(query),
                };
                request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/dns-message");
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/dns-message"));
                using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead, cts.Token).ConfigureAwait(false);
                var body = await response.Content.ReadAsByteArrayAsync(cts.Token).ConfigureAwait(false);
                var ms = Ms(start);
                var setUp = Volatile.Read(ref _connects) != connects;
                if (!response.IsSuccessStatusCode) return new(DnsBenchOutcome.HttpError, null, ms, 1, false, setUp, $"HTTP {(int)response.StatusCode} {response.ReasonPhrase}");
                if (response.Content.Headers.ContentType?.MediaType != "application/dns-message")
                    return new(DnsBenchOutcome.HttpError, null, ms, 1, false, setUp, $"Reply is {response.Content.Headers.ContentType?.MediaType ?? "untyped"}, not application/dns-message.");
                return Check(DnsWire.Parse(body), 0, name, type, ms, 1, false, setUp);
            }
            catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException or SocketException or IOException or FormatException or AuthenticationException)
            {
                return Fail(ex, Ms(start), 1, Volatile.Read(ref _connects) != connects, timeout, ct);
            }
        }

        public override ValueTask DisposeAsync()
        {
            _http.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
