using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using IPMaster.Core.Results;

namespace IPMaster.Core.Tools;

/// <summary>How the benchmark reaches a resolver (D-148). <see cref="Udp"/> falls back to TCP only for a truncated reply.</summary>
public enum DnsBenchProtocol
{
    Udp,
    Tcp,
    Tls,
    Https,
}

/// <summary>The three workloads (D-148). None of them is presented as an uncached positive lookup.</summary>
public enum DnsBenchKind
{
    /// <summary>The same name every round after a warm-up query: what the resolver answers from its cache, usually.</summary>
    Repeated,

    /// <summary>Each name of the domain list once per resolver: the first time this run asks for it (the resolver may still have it cached).</summary>
    Lookup,

    /// <summary>A random name under the negative-test domain: a negative answer (NXDOMAIN), possibly cached by aggressive NSEC use.</summary>
    Negative,
}

public enum DnsBenchProfile
{
    Quick,
    Standard,
    Thorough,
    Custom,
}

/// <summary>One resolver endpoint. Persisted model: set accessors (D-016).</summary>
public sealed record DnsBenchResolver
{
    public string Name { get; set; } = "";

    /// <summary>The IP address that is queried. Encrypted resolvers are reached at this address too: nothing is looked up to find them.</summary>
    public string Address { get; set; } = "";

    public int Port { get; set; }

    public DnsBenchProtocol Protocol { get; set; }

    /// <summary>DoT and DoH: the name the certificate must be valid for (SNI and validation), and the DoH host.</summary>
    public string TlsName { get; set; } = "";

    /// <summary>DoH: the URL path (RFC 8484), "/dns-query" by default.</summary>
    public string Path { get; set; } = "";

    public bool Enabled { get; set; } = true;

    public bool Pinned { get; set; }

    /// <summary>One of this computer's DNS servers (detected when the window opens); shown as System.</summary>
    [JsonIgnore]
    public bool IsSystem { get; set; }

    /// <summary>Listed only because it was detected (not a saved entry): never saved or exported as part of the list.</summary>
    [JsonIgnore]
    public bool DetectedOnly { get; set; }

    public int EffectivePort => Port > 0 ? Port : DnsBenchmark.DefaultPort(Protocol);

    public string EffectivePath => Path.Length > 0 ? Path : "/dns-query";

    /// <summary>Identity for de-duplication: protocol, normalised address, port, TLS name and DoH path.</summary>
    public string Key => string.Create(CultureInfo.InvariantCulture,
        $"{Protocol}|{(IPAddress.TryParse(Address, out var ip) ? ip.ToString() : Address.Trim().ToLowerInvariant())}|{EffectivePort}|{(Protocol is DnsBenchProtocol.Tls or DnsBenchProtocol.Https ? TlsName.Trim().TrimEnd('.').ToLowerInvariant() : "")}|{(Protocol == DnsBenchProtocol.Https ? EffectivePath : "")}");

    public bool IsIpv6 => IPAddress.TryParse(Address, out var ip) && ip.AddressFamily == AddressFamily.InterNetworkV6 && !ip.IsIPv4MappedToIPv6;

    /// <summary>"9.9.9.9", "[2620:fe::fe]:853", "https://dns.quad9.net/dns-query (9.9.9.9)".</summary>
    public string Endpoint
    {
        get
        {
            var host = IsIpv6 ? $"[{Address}]" : Address;
            var port = EffectivePort == DnsBenchmark.DefaultPort(Protocol) ? "" : ":" + EffectivePort.ToString(CultureInfo.InvariantCulture);
            return Protocol switch
            {
                DnsBenchProtocol.Https => $"https://{TlsName}{port}{EffectivePath} ({Address})",
                DnsBenchProtocol.Tls => $"{TlsName}{port} ({Address})",
                _ => host + port,
            };
        }
    }

    public string ProtocolName => DnsBenchmark.ProtocolName(Protocol);

    /// <summary>Field errors; empty when the resolver can be queried.</summary>
    public IReadOnlyList<string> Validate()
    {
        var e = new List<string>();
        if (!IPAddress.TryParse(Address, out var ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any)) e.Add("Address: an IPv4 or IPv6 address.");
        if (Port is < 0 or > 65535) e.Add("Port: 1 to 65,535.");
        if (Protocol is DnsBenchProtocol.Tls or DnsBenchProtocol.Https && Uri.CheckHostName(TlsName.Trim()) is UriHostNameType.Unknown or UriHostNameType.Basic)
            e.Add("TLS name: the host name the certificate is issued for.");
        if (Protocol == DnsBenchProtocol.Https && (!EffectivePath.StartsWith('/') || EffectivePath.Contains('?', StringComparison.Ordinal) || EffectivePath.Any(char.IsWhiteSpace)))
            e.Add("Path: starts with / and has no query string.");
        return e;
    }
}

/// <summary>Saved DNS Benchmark preferences (Tools → DNS Tools → Benchmark, D-148). Persisted model: set accessors (D-016).</summary>
public sealed record DnsBenchmarkSettings
{
    public const int MaxResolvers = 100;
    public const int MaxDomains = 200;

    public DnsBenchProfile Profile { get; set; } = DnsBenchProfile.Standard;

    /// <summary>Measured rounds; every resolver gets the same queries in each round.</summary>
    public int Rounds { get; set; } = 20;

    public int TimeoutMs { get; set; } = 2000;

    /// <summary>DNS queries sent per second over all resolvers (every wire query, CNAME follow-ups included).</summary>
    public int QueriesPerSecond { get; set; } = 25;

    /// <summary>Resolvers tested at the same time; each resolver has at most one query in flight.</summary>
    public int Concurrency { get; set; } = 4;

    /// <summary>A (1) or AAAA (28).</summary>
    public int QueryType { get; set; } = (int)DnsType.A;

    public bool Udp { get; set; } = true;

    public bool Tcp { get; set; } = true;

    public bool Tls { get; set; } = true;

    public bool Https { get; set; } = true;

    public bool Ipv4 { get; set; } = true;

    public bool Ipv6 { get; set; } = true;

    public string RepeatedName { get; set; } = "www.example.com";

    public IReadOnlyList<string> Domains { get; set; } = DnsBenchmark.DefaultDomains;

    public string NegativeDomain { get; set; } = "example.com";

    /// <summary>Randomised order seed; 0 picks a new one per run (the one used is in the export).</summary>
    public int Seed { get; set; }

    /// <summary>Resolvers added by the user or from the presets, with their enabled and pinned state. System resolvers are detected, not saved here.</summary>
    public IReadOnlyList<DnsBenchResolver>? Resolvers { get; set; }

    /// <summary>Keys of detected system resolvers the user pinned or turned off.</summary>
    public IReadOnlyList<string> PinnedSystem { get; set; } = [];

    public IReadOnlyList<string> DisabledSystem { get; set; } = [];

    public DnsBenchmarkSettings WithProfile(DnsBenchProfile p) => p switch
    {
        DnsBenchProfile.Quick => this with { Profile = p, Rounds = 5, TimeoutMs = 1500, QueriesPerSecond = 40, Concurrency = 6 },
        DnsBenchProfile.Standard => this with { Profile = p, Rounds = 20, TimeoutMs = 2000, QueriesPerSecond = 25, Concurrency = 4 },
        DnsBenchProfile.Thorough => this with { Profile = p, Rounds = 60, TimeoutMs = 3000, QueriesPerSecond = 15, Concurrency = 2 },
        _ => this with { Profile = DnsBenchProfile.Custom },
    };

    public bool Includes(DnsBenchResolver r)
    {
        ArgumentNullException.ThrowIfNull(r);
        var protocol = r.Protocol switch { DnsBenchProtocol.Udp => Udp, DnsBenchProtocol.Tcp => Tcp, DnsBenchProtocol.Tls => Tls, _ => Https };
        return protocol && (r.IsIpv6 ? Ipv6 : Ipv4);
    }

    public IReadOnlyList<string> Validate()
    {
        var e = new List<string>();
        if (Rounds is < 1 or > 500) e.Add("Rounds: 1 to 500.");
        if (TimeoutMs is < 100 or > 10_000) e.Add("Timeout: 100 to 10,000 ms.");
        if (QueriesPerSecond is < 1 or > 200) e.Add("Query rate: 1 to 200 per second.");
        if (Concurrency is < 1 or > 16) e.Add("Resolvers at once: 1 to 16.");
        if (QueryType is not ((int)DnsType.A or (int)DnsType.AAAA)) e.Add("Query type: A or AAAA.");
        if (!(Udp || Tcp || Tls || Https)) e.Add("Protocols: choose at least one.");
        if (!(Ipv4 || Ipv6)) e.Add("Address families: choose IPv4, IPv6 or both.");
        if (!DnsBenchmark.IsName(RepeatedName)) e.Add("Repeated query name: a DNS name such as www.example.com.");
        if (!DnsBenchmark.IsName(NegativeDomain)) e.Add("Negative test domain: a DNS name such as example.com.");
        if (Domains.Count is 0 or > MaxDomains) e.Add($"Lookup names: 1 to {MaxDomains}.");
        else if (Domains.FirstOrDefault(d => !DnsBenchmark.IsName(d)) is { } bad) e.Add($"Lookup names: '{bad}' is not a DNS name.");
        return e;
    }
}

/// <summary>One query of a round: the resolver index, workload and name, in the order it is sent.</summary>
public sealed record DnsBenchQuery(int Resolver, DnsBenchKind Kind, string Name);

/// <summary>
/// The schedule (D-148): the same workload for every resolver, rounds interleaved so every resolver is measured over the same
/// period, and a reproducible random order (resolvers in each round, workloads within a resolver's turn) from one seed.
/// </summary>
public sealed record DnsBenchPlan(int Seed, IReadOnlyList<string> LookupNames, IReadOnlyList<IReadOnlyList<IReadOnlyList<DnsBenchQuery>>> Rounds)
{
    /// <summary>Measured queries per resolver (the warm-up query and connection set-up are not counted).</summary>
    public int PerResolver(int resolver) => Queries.Count(q => q.Resolver == resolver);

    public int Total { get; } = Rounds.Sum(round => round.Sum(turn => turn.Count)); // read on every UI refresh: computed once

    public IEnumerable<DnsBenchQuery> Queries => Rounds.SelectMany(round => round).SelectMany(turn => turn);

    /// <remarks>The seed fixes the order and the lookup names; negative names are new on every build, so a saved seed never repeats
    /// names a resolver has already cached as NXDOMAIN.</remarks>
    public static DnsBenchPlan Build(int resolverCount, DnsBenchmarkSettings s, int seed)
    {
        ArgumentNullException.ThrowIfNull(s);
        var rng = new Random(seed);
        var fresh = new Random();
        var names = s.Domains.Select(DnsBenchmark.Normalize).Distinct(StringComparer.Ordinal).ToArray();
        rng.Shuffle(names);
        var rounds = new List<IReadOnlyList<IReadOnlyList<DnsBenchQuery>>>(s.Rounds);
        for (var round = 0; round < s.Rounds; round++)
        {
            var order = Enumerable.Range(0, resolverCount).ToArray();
            rng.Shuffle(order);
            var turns = new List<IReadOnlyList<DnsBenchQuery>>(resolverCount);
            foreach (var r in order)
            {
                var kinds = new List<DnsBenchKind> { DnsBenchKind.Repeated, DnsBenchKind.Negative };
                if (round < names.Length) kinds.Add(DnsBenchKind.Lookup);
                var k = kinds.ToArray();
                rng.Shuffle(k);
                turns.Add([.. k.Select(kind => new DnsBenchQuery(r, kind, kind switch
                {
                    DnsBenchKind.Repeated => DnsBenchmark.Normalize(s.RepeatedName),
                    DnsBenchKind.Lookup => names[round], // the same name for every resolver in this round
                    _ => DnsBenchmark.RandomLabel(fresh) + "." + DnsBenchmark.Normalize(s.NegativeDomain), // its own name: anycast siblings share caches
                }))]);
            }

            rounds.Add(turns);
        }

        return new DnsBenchPlan(seed, names, rounds);
    }
}

/// <summary>The outcome of one measured transaction.</summary>
public enum DnsBenchOutcome
{
    /// <summary>A reply that passed validation; <see cref="DnsBenchSample.Valid"/> tells whether it is the expected kind of answer.</summary>
    Answer,
    Timeout,
    NetworkError,
    TlsError,
    HttpError,
    Malformed,
    Mismatch,
    Cancelled,

    /// <summary>Not sent: the resolver was sidelined or refused its certificate earlier (neither a timeout nor an error).</summary>
    Skipped,
}

/// <summary>
/// One measured transaction. <see cref="Ms"/> is the monotonic time from the first byte sent to the last answer received, CNAME
/// follow-ups and a TCP retry after a truncated UDP reply included. <see cref="SetUp"/>: a new encrypted connection was opened.
/// </summary>
public sealed record DnsBenchSample(DnsBenchKind Kind, DnsBenchOutcome Outcome, double Ms, int Rcode, int Records, bool Valid, string Detail,
    int Queries = 1, bool TcpFallback = false, bool SetUp = false, bool Rewritten = false, int CnameFollowUps = 0);

/// <summary>Median, 95th percentile and counts of one workload of one resolver. Completed counts sent queries; Skipped ones were never sent.</summary>
public sealed record DnsBenchStats(int Planned, int Completed, int Valid, int Timeouts, int Errors, double? MedianMs, double? P95Ms, double? MinMs, double? MaxMs,
    double? MeanMs, int NoData, int Rewritten, int TcpFallbacks, int CnameFollowUps, int Skipped = 0, int NxDomain = 0)
{
    public static readonly DnsBenchStats Empty = new(0, 0, 0, 0, 0, null, null, null, null, null, 0, 0, 0, 0);

    public double? ValidRate => Completed == 0 ? null : (double)Valid / Completed;
}

/// <summary>Why a resolver is or is not ranked. The text is shown with it: the state never depends on colour.</summary>
public enum DnsBenchVerdict
{
    NotTested,
    Waiting,
    Testing,
    Ranked,
    Incomplete,
    Unreliable,
    Unreachable,
    TlsFailed,
    RewritesNxDomain,
}

public sealed record DnsBenchResolverResult(int Index, DnsBenchResolver Resolver, IReadOnlyDictionary<DnsBenchKind, DnsBenchStats> Stats, DnsBenchStats SetUp,
    DnsBenchVerdict Verdict, int? Rank, string StatusText, string LastError)
{
    public DnsBenchStats this[DnsBenchKind k] => Stats.TryGetValue(k, out var s) ? s : DnsBenchStats.Empty;

    /// <summary>Valid answers of every measured workload over the completed ones.</summary>
    public double? ValidRate
    {
        get
        {
            var completed = Stats.Values.Sum(s => s.Completed);
            return completed == 0 ? null : (double)Stats.Values.Sum(s => s.Valid) / completed;
        }
    }
}

/// <summary>A point-in-time view of a run: what the table, footer and exports show.</summary>
public sealed record DnsBenchSnapshot(DnsBenchmarkSettings Settings, int Seed, DateTimeOffset Started, TimeSpan Elapsed, int CompletedQueries, int PlannedQueries,
    bool Running, bool Cancelled, IReadOnlyList<DnsBenchResolverResult> Resolvers)
{
    public TimeSpan? Remaining => !Running || CompletedQueries == 0 ? null
        : TimeSpan.FromTicks((long)(Elapsed.Ticks * (double)(PlannedQueries - CompletedQueries) / CompletedQueries));
}

/// <summary>Pure DNS benchmark logic (D-148): validation, classification, statistics, ranking, list files and exports.</summary>
public static class DnsBenchmark
{
    /// <summary>Lookup names: widely used domains with stable, well-run DNS. Their answers differ between resolvers (CDNs); that is never a failure.</summary>
    public static readonly IReadOnlyList<string> DefaultDomains =
    [
        "wikipedia.org", "github.com", "microsoft.com", "apple.com", "amazon.com", "cloudflare.com", "mozilla.org", "ietf.org", "iana.org", "debian.org",
        "python.org", "stackoverflow.com", "linkedin.com", "bbc.co.uk", "nytimes.com", "reddit.com", "yahoo.com", "office.com", "zoom.us", "dropbox.com",
    ];

    public static int DefaultPort(DnsBenchProtocol p) => p switch { DnsBenchProtocol.Tls => 853, DnsBenchProtocol.Https => 443, _ => 53 };

    public static string ProtocolName(DnsBenchProtocol p) => p switch
    {
        DnsBenchProtocol.Udp => "UDP",
        DnsBenchProtocol.Tcp => "TCP",
        DnsBenchProtocol.Tls => "DoT",
        _ => "DoH",
    };

    public static string KindName(DnsBenchKind k) => k switch
    {
        DnsBenchKind.Repeated => "Repeated",
        DnsBenchKind.Lookup => "Lookup",
        _ => "Negative",
    };

    /// <summary>Lower case, no trailing dot: the form queries are sent in and replies are compared with.</summary>
    public static string Normalize(string name) => (name ?? "").Trim().TrimEnd('.').ToLowerInvariant();

    public static bool IsName(string? name)
    {
        var n = Normalize(name ?? "");
        return n.Length is > 0 and <= 253 && n.Split('.').All(l => l.Length is > 0 and <= 63 && l.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'));
    }

    private const string LabelChars = "abcdefghijklmnopqrstuvwxyz0123456789";

    /// <summary>"ipm-" and 12 random characters: a name nobody has asked for before (not cryptographic).</summary>
    public static string RandomLabel(Random rng)
    {
        ArgumentNullException.ThrowIfNull(rng);
        return string.Create(16, rng, (span, r) =>
        {
            "ipm-".CopyTo(span);
            for (var i = 4; i < span.Length; i++) span[i] = LabelChars[r.Next(LabelChars.Length)];
        });
    }

    /// <summary>
    /// The same checks on every transport: the reply has our ID, is a response to a standard query, and repeats our question (name
    /// case-insensitively, type and class IN). Null when it matches; otherwise why not.
    /// </summary>
    public static string? Mismatch(DnsMessage m, ushort id, string name, ushort type)
    {
        ArgumentNullException.ThrowIfNull(m);
        if (m.Id != id) return "Reply with another query ID.";
        if (!m.IsResponse) return "Not a response (QR flag clear).";
        if (m.Opcode != 0) return "Reply with another opcode.";
        if (m.Questions.Count != 1) return "Reply without exactly one question.";
        var q = m.Questions[0];
        if (!string.Equals(Normalize(q.Name), Normalize(name), StringComparison.Ordinal) || q.Type != type || q.Class != 1) return "Reply to another question.";
        return null;
    }

    /// <summary>Answers of the requested type, and the alias to follow when the answer stops at a CNAME.</summary>
    public static (int Records, string? Alias) Answer(DnsMessage m, string name, ushort type)
    {
        ArgumentNullException.ThrowIfNull(m);
        var records = m.Answers.Count(a => a.Type == type);
        if (records > 0 || type == (ushort)DnsType.CNAME) return (records, null);
        // walk the chain from the question name: the last alias whose target has no record here is still unresolved
        var current = Normalize(name);
        for (var i = 0; i <= DnsWireLimits.MaxCnameHops; i++)
        {
            var next = m.Answers.FirstOrDefault(a => a.Type == (ushort)DnsType.CNAME && Normalize(a.Name) == current);
            if (next is null) break;
            current = Normalize(next.Data);
        }

        return (0, current == Normalize(name) ? null : current);
    }

    /// <summary>Whether a reply is the expected kind of answer for its workload, and whether it rewrote a negative answer.</summary>
    public static (bool Valid, bool Rewritten) Classify(DnsBenchKind kind, int rcode, int records) => kind == DnsBenchKind.Negative
        ? (rcode == 3 || (rcode == 0 && records == 0), rcode == 0 && records > 0)
        : (rcode == 0, false); // NOERROR with no data is a legitimate answer (a name without AAAA); SERVFAIL, REFUSED and NXDOMAIN are not

    public static DnsBenchStats Stats(int planned, IReadOnlyCollection<DnsBenchSample> samples)
    {
        ArgumentNullException.ThrowIfNull(samples);
        var done = samples.Where(s => s.Outcome is not (DnsBenchOutcome.Cancelled or DnsBenchOutcome.Skipped)).ToList();
        // latency of valid answers only: a fast error never makes a resolver look fast; a reconnecting query counts as set-up
        var ms = done.Where(s => s.Valid && !s.SetUp).Select(s => s.Ms).Order().ToArray();
        return new DnsBenchStats(planned, done.Count, done.Count(s => s.Valid), done.Count(s => s.Outcome == DnsBenchOutcome.Timeout),
            done.Count(s => s.Outcome != DnsBenchOutcome.Timeout && !s.Valid), Percentile(ms, 0.5), Percentile(ms, 0.95), ms.Length > 0 ? ms[0] : null,
            ms.Length > 0 ? ms[^1] : null, ms.Length > 0 ? ms.Average() : null, done.Count(s => s.Valid && s.Records == 0 && s.Kind != DnsBenchKind.Negative),
            done.Count(s => s.Rewritten), done.Count(s => s.TcpFallback), done.Sum(s => s.CnameFollowUps), samples.Count(s => s.Outcome == DnsBenchOutcome.Skipped),
            done.Count(s => s.Outcome == DnsBenchOutcome.Answer && s.Rcode == 3));
    }

    /// <summary>Median (average of the middle two) and nearest-rank percentiles of sorted values.</summary>
    public static double? Percentile(IReadOnlyList<double> sorted, double p)
    {
        ArgumentNullException.ThrowIfNull(sorted);
        if (sorted.Count == 0) return null;
        if (p == 0.5) return sorted.Count % 2 == 1 ? sorted[sorted.Count / 2] : (sorted[(sorted.Count / 2) - 1] + sorted[sorted.Count / 2]) / 2;
        return sorted[Math.Clamp((int)Math.Ceiling(p * sorted.Count) - 1, 0, sorted.Count - 1)];
    }

    /// <summary>Valid answers needed for a ranking, over every measured workload.</summary>
    public const double RankedValidRate = 0.95;

    /// <summary>
    /// Verdicts and ranks once the samples are in. Only a resolver that completed every planned query, answered at least
    /// <see cref="RankedValidRate"/> of them validly and did not rewrite negative answers is ranked, by lookup median, then the
    /// repeated-query median. A negative answer rewritten to an address counts only when another resolver answered NXDOMAIN
    /// (a wildcard in the test domain would otherwise flag everyone).
    /// </summary>
    public static IReadOnlyList<DnsBenchResolverResult> Judge(IReadOnlyList<DnsBenchResolverResult> results, bool running)
    {
        ArgumentNullException.ThrowIfNull(results);
        var someoneSaidNx = results.Any(r => r[DnsBenchKind.Negative].NxDomain > 0); // NXDOMAIN itself, not an empty NOERROR
        var judged = results.Select(r =>
        {
            var planned = r.Stats.Values.Sum(s => s.Planned);
            var completed = r.Stats.Values.Sum(s => s.Completed + s.Skipped); // every planned query accounted for, sent or not
            var (verdict, text) = r.Verdict switch
            {
                DnsBenchVerdict.NotTested => (DnsBenchVerdict.NotTested, r.StatusText),
                DnsBenchVerdict.TlsFailed => (DnsBenchVerdict.TlsFailed, r.StatusText),
                _ when completed == 0 && running => (r.Verdict == DnsBenchVerdict.Testing ? DnsBenchVerdict.Testing : DnsBenchVerdict.Waiting, r.Verdict == DnsBenchVerdict.Testing ? "Testing" : "Waiting"),
                _ when completed > 0 && r.Stats.Values.Sum(s => s.Valid) == 0 && r.Stats.Values.Sum(s => s.Timeouts) == r.Stats.Values.Sum(s => s.Completed) => (DnsBenchVerdict.Unreachable, "No reply"),
                _ when someoneSaidNx && r[DnsBenchKind.Negative].Rewritten > 0 => (DnsBenchVerdict.RewritesNxDomain, "Rewrites NXDOMAIN"),
                _ when running => (DnsBenchVerdict.Testing, "Testing"),
                _ when completed < planned => (DnsBenchVerdict.Incomplete, "Incomplete"), // the counts are in the details; the table stays narrow
                _ when (r.ValidRate ?? 0) < RankedValidRate => (DnsBenchVerdict.Unreliable, "Unreliable"), // the valid share is the Success column
                _ when r[DnsBenchKind.Lookup].MedianMs is null && r[DnsBenchKind.Repeated].MedianMs is null => (DnsBenchVerdict.Unreliable, "No valid answers"),
                _ => (DnsBenchVerdict.Ranked, ""),
            };
            return r with { Verdict = verdict, StatusText = text, Rank = null };
        }).ToList();
        var ranked = judged.Where(r => r.Verdict == DnsBenchVerdict.Ranked)
            .OrderBy(r => r[DnsBenchKind.Lookup].MedianMs ?? double.MaxValue).ThenBy(r => r[DnsBenchKind.Repeated].MedianMs ?? double.MaxValue).ThenBy(r => r.Index).ToList();
        for (var i = 0; i < ranked.Count; i++)
        {
            var at = judged.IndexOf(ranked[i]);
            judged[at] = ranked[i] with { Rank = i + 1, StatusText = string.Create(CultureInfo.InvariantCulture, $"Ranked {i + 1}") };
        }

        return judged;
    }

    // ---------------- resolver lists ----------------

    private static DnsBenchResolver R(string name, string address, DnsBenchProtocol p, string tls = "", string path = "") =>
        new() { Name = name, Address = address, Protocol = p, TlsName = tls, Path = path };

    /// <summary>
    /// Public resolvers as their operators document them (checked 2026-12-13 against developers.cloudflare.com, developers.google.com,
    /// quad9.net, opendns.com and adguard-dns.io; D-148). Values not stated on an official page are left out.
    /// </summary>
    public static IReadOnlyList<(string Group, IReadOnlyList<DnsBenchResolver> Resolvers)> Presets { get; } =
    [
        ("Cloudflare", [R("Cloudflare", "1.1.1.1", DnsBenchProtocol.Udp), R("Cloudflare", "1.0.0.1", DnsBenchProtocol.Udp), R("Cloudflare", "2606:4700:4700::1111", DnsBenchProtocol.Udp),
            R("Cloudflare", "2606:4700:4700::1001", DnsBenchProtocol.Udp), R("Cloudflare", "1.1.1.1", DnsBenchProtocol.Tls, "one.one.one.one")]),
        ("Google Public DNS", [R("Google", "8.8.8.8", DnsBenchProtocol.Udp), R("Google", "8.8.4.4", DnsBenchProtocol.Udp), R("Google", "2001:4860:4860::8888", DnsBenchProtocol.Udp),
            R("Google", "2001:4860:4860::8844", DnsBenchProtocol.Udp), R("Google", "8.8.8.8", DnsBenchProtocol.Tls, "dns.google"), R("Google", "8.8.8.8", DnsBenchProtocol.Https, "dns.google")]),
        ("Quad9", [R("Quad9", "9.9.9.9", DnsBenchProtocol.Udp), R("Quad9", "149.112.112.112", DnsBenchProtocol.Udp), R("Quad9", "2620:fe::fe", DnsBenchProtocol.Udp),
            R("Quad9", "2620:fe::9", DnsBenchProtocol.Udp), R("Quad9", "9.9.9.9", DnsBenchProtocol.Tls, "dns.quad9.net"), R("Quad9", "9.9.9.9", DnsBenchProtocol.Https, "dns.quad9.net")]),
        ("Cisco OpenDNS", [R("OpenDNS", "208.67.222.222", DnsBenchProtocol.Udp), R("OpenDNS", "208.67.220.220", DnsBenchProtocol.Udp)]),
        ("AdGuard DNS (filtering)", [R("AdGuard", "94.140.14.14", DnsBenchProtocol.Udp), R("AdGuard", "94.140.15.15", DnsBenchProtocol.Udp), R("AdGuard", "2a10:50c0::ad1:ff", DnsBenchProtocol.Udp),
            R("AdGuard", "94.140.14.14", DnsBenchProtocol.Tls, "dns.adguard-dns.com"), R("AdGuard", "94.140.14.14", DnsBenchProtocol.Https, "dns.adguard-dns.com")]),
        ("AdGuard DNS (non-filtering)", [R("AdGuard unfiltered", "94.140.14.140", DnsBenchProtocol.Udp), R("AdGuard unfiltered", "94.140.14.141", DnsBenchProtocol.Udp),
            R("AdGuard unfiltered", "2a10:50c0::1:ff", DnsBenchProtocol.Udp)]),
    ];

    /// <summary>The list a new user starts with: one IPv4 and one IPv6 address of the large public resolvers, plus their DoT and DoH.</summary>
    public static IReadOnlyList<DnsBenchResolver> DefaultResolvers() =>
    [
        .. Presets.Take(3).SelectMany(g => g.Resolvers.Where((r, i) => i is 0 or 2 || r.Protocol != DnsBenchProtocol.Udp)),
    ];

    /// <summary>Adds what is not there yet (by <see cref="DnsBenchResolver.Key"/>); the first entry of a key wins.</summary>
    public static List<DnsBenchResolver> Merge(IEnumerable<DnsBenchResolver> existing, IEnumerable<DnsBenchResolver> added)
    {
        var list = new List<DnsBenchResolver>();
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var r in existing.Concat(added))
        {
            if (keys.Add(r.Key) && list.Count < DnsBenchmarkSettings.MaxResolvers) list.Add(r);
        }

        return list;
    }

    /// <summary>
    /// A resolver list file, one per line: <c>protocol address[:port] [tls-name] [name…]</c>, or a bare address with an optional
    /// name (UDP). Protocols: udp, tcp, tls (DoT), https (DoH: the TLS name may be a URL, its path is used). # starts a comment.
    /// </summary>
    public static (List<DnsBenchResolver> Resolvers, List<string> Errors) ParseList(string text)
    {
        var list = new List<DnsBenchResolver>();
        var errors = new List<string>();
        var n = 0;
        foreach (var raw in (text ?? "").Split('\n'))
        {
            n++;
            var line = raw.Split('#')[0].Trim();
            if (line.Length == 0) continue;
            var t = line.Split([' ', '\t', ','], StringSplitOptions.RemoveEmptyEntries);
            var protocol = t[0].ToLowerInvariant() switch
            {
                "udp" or "dns" => DnsBenchProtocol.Udp,
                "tcp" => DnsBenchProtocol.Tcp,
                "tls" or "dot" => DnsBenchProtocol.Tls,
                "https" or "doh" => DnsBenchProtocol.Https,
                _ => (DnsBenchProtocol?)null,
            };
            var at = protocol is null ? 0 : 1;
            if (at >= t.Length || !TryEndpoint(t[at], out var address, out var port))
            {
                errors.Add(string.Create(CultureInfo.InvariantCulture, $"Line {n}: '{line}' has no address."));
                continue;
            }

            var r = new DnsBenchResolver { Protocol = protocol ?? DnsBenchProtocol.Udp, Address = address, Port = port };
            at++;
            if (r.Protocol is DnsBenchProtocol.Tls or DnsBenchProtocol.Https && at < t.Length)
            {
                if (Uri.TryCreate(t[at], UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps)
                {
                    r.TlsName = u.Host;
                    r.Path = u.AbsolutePath == "/dns-query" ? "" : u.AbsolutePath;
                    if (!u.IsDefaultPort && port == 0) r.Port = u.Port;
                }
                else r.TlsName = t[at];

                at++;
            }

            r.Name = string.Join(' ', t.Skip(at));
            if (r.Validate() is { Count: > 0 } invalid) errors.Add(string.Create(CultureInfo.InvariantCulture, $"Line {n}: {invalid[0]}"));
            else list.Add(r);
        }

        return (list, errors);
    }

    private static bool TryEndpoint(string s, out string address, out int port)
    {
        port = 0;
        address = "";
        if (IPAddress.TryParse(s, out var ip) && !s.StartsWith('['))
        {
            address = ip.ToString();
            return true;
        }

        if (IPEndPoint.TryParse(s, out var ep))
        {
            address = ep.Address.ToString();
            port = ep.Port;
            return true;
        }

        return false;
    }

    public static string FormatList(IEnumerable<DnsBenchResolver> resolvers)
    {
        var sb = new StringBuilder("# IPMaster DNS Benchmark resolvers: protocol address[:port] [tls-name or DoH URL] [name]\n");
        foreach (var r in resolvers)
        {
            var host = r.IsIpv6 ? $"[{r.Address}]" : r.Address;
            var ep = r.Port > 0 && r.Port != DefaultPort(r.Protocol) ? $"{host}:{r.Port}" : r.Address;
            var tls = r.Protocol switch
            {
                DnsBenchProtocol.Https => $" https://{r.TlsName}{r.EffectivePath}",
                DnsBenchProtocol.Tls => " " + r.TlsName,
                _ => "",
            };
            sb.Append(CultureInfo.InvariantCulture, $"{r.Protocol.ToString().ToLowerInvariant()} {ep}{tls}{(r.Name.Length > 0 ? " " + r.Name : "")}\n");
        }

        return sb.ToString();
    }

    // ---------------- exports ----------------

    private static string Ms(double? v) => v is { } x ? x.ToString("0.###", CultureInfo.InvariantCulture) : "";

    /// <summary>One row per resolver and workload, with the run parameters on every row (a file on its own reproduces the run).</summary>
    public static string Csv(DnsBenchSnapshot s)
    {
        ArgumentNullException.ThrowIfNull(s);
        using var w = new StringWriter(CultureInfo.InvariantCulture);
        CsvExporter.WriteRow(w, ["rank", "status", "name", "protocol", "address", "port", "tls_name", "system", "test", "planned", "completed", "valid", "timeouts", "errors", "skipped",
            "median_ms", "p95_ms", "min_ms", "max_ms", "mean_ms", "no_data", "rewritten", "tcp_fallbacks", "cname_follow_ups", "seed", "rounds", "timeout_ms", "queries_per_second",
            "concurrency", "query_type", "started", "cancelled"], ',', true);
        foreach (var r in s.Resolvers)
        {
            foreach (var (kind, st) in r.Stats.OrderBy(k => k.Key).Append(new KeyValuePair<DnsBenchKind, DnsBenchStats>((DnsBenchKind)(-1), r.SetUp)))
            {
                var test = (int)kind == -1 ? "SetUp" : kind.ToString();
                if ((int)kind == -1 && st.Completed == 0) continue;
                CsvExporter.WriteRow(w, [r.Rank?.ToString(CultureInfo.InvariantCulture) ?? "", r.Verdict.ToString(), r.Resolver.Name, r.Resolver.ProtocolName, r.Resolver.Address,
                    r.Resolver.EffectivePort.ToString(CultureInfo.InvariantCulture), r.Resolver.TlsName, r.Resolver.IsSystem ? "true" : "false", test,
                    st.Planned.ToString(CultureInfo.InvariantCulture), st.Completed.ToString(CultureInfo.InvariantCulture), st.Valid.ToString(CultureInfo.InvariantCulture),
                    st.Timeouts.ToString(CultureInfo.InvariantCulture), st.Errors.ToString(CultureInfo.InvariantCulture), st.Skipped.ToString(CultureInfo.InvariantCulture), Ms(st.MedianMs), Ms(st.P95Ms), Ms(st.MinMs), Ms(st.MaxMs), Ms(st.MeanMs),
                    st.NoData.ToString(CultureInfo.InvariantCulture), st.Rewritten.ToString(CultureInfo.InvariantCulture), st.TcpFallbacks.ToString(CultureInfo.InvariantCulture),
                    st.CnameFollowUps.ToString(CultureInfo.InvariantCulture), s.Seed.ToString(CultureInfo.InvariantCulture), s.Settings.Rounds.ToString(CultureInfo.InvariantCulture),
                    s.Settings.TimeoutMs.ToString(CultureInfo.InvariantCulture), s.Settings.QueriesPerSecond.ToString(CultureInfo.InvariantCulture),
                    s.Settings.Concurrency.ToString(CultureInfo.InvariantCulture), DnsWire.TypeName((ushort)s.Settings.QueryType), s.Started.ToString("O", CultureInfo.InvariantCulture),
                    s.Cancelled ? "true" : "false"], ',', true);
            }
        }

        return w.ToString();
    }

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };

    /// <summary>Run parameters (seed, names, limits, resolvers) and every statistic.</summary>
    public static string Json(DnsBenchSnapshot s)
    {
        ArgumentNullException.ThrowIfNull(s);
        var doc = new
        {
            tool = "IPMaster DNS Benchmark",
            started = s.Started,
            elapsedMs = Math.Round(s.Elapsed.TotalMilliseconds),
            cancelled = s.Cancelled,
            parameters = new
            {
                seed = s.Seed,
                s.Settings.Rounds,
                s.Settings.TimeoutMs,
                s.Settings.QueriesPerSecond,
                s.Settings.Concurrency,
                queryType = DnsWire.TypeName((ushort)s.Settings.QueryType),
                repeatedName = Normalize(s.Settings.RepeatedName),
                lookupNames = s.Settings.Domains.Select(Normalize).Distinct(StringComparer.Ordinal),
                negativeDomain = Normalize(s.Settings.NegativeDomain),
                singleAttempt = true,
                udpTruncationFallback = "TCP",
            },
            completedQueries = s.CompletedQueries,
            plannedQueries = s.PlannedQueries,
            resolvers = s.Resolvers.Select(r => new
            {
                r.Rank,
                verdict = r.Verdict,
                status = r.StatusText,
                r.Resolver.Name,
                protocol = r.Resolver.ProtocolName,
                r.Resolver.Address,
                port = r.Resolver.EffectivePort,
                tlsName = r.Resolver.TlsName.Length > 0 ? r.Resolver.TlsName : null,
                path = r.Resolver.Protocol == DnsBenchProtocol.Https ? r.Resolver.EffectivePath : null,
                system = r.Resolver.IsSystem,
                tests = r.Stats.ToDictionary(k => k.Key.ToString(), k => k.Value),
                setUp = r.SetUp.Completed > 0 ? r.SetUp : null,
                lastError = r.LastError.Length > 0 ? r.LastError : null,
            }),
        };
        return JsonSerializer.Serialize(doc, JsonOptions);
    }
}

/// <summary>CNAME chain limit shared with <c>DnsClient</c>.</summary>
public static class DnsWireLimits
{
    public const int MaxCnameHops = 8;
}
