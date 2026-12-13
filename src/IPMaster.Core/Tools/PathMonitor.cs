using System.Net;

namespace IPMaster.Core.Tools;

/// <summary>How the end-to-end probe reaches the destination. Hops are always discovered with ICMP (D-140): TCP or UDP hop
/// discovery needs raw sockets, which an unprivileged process does not have on every platform.</summary>
public enum PathProbeProtocol
{
    Icmp,
    Tcp,
}

/// <summary>What happened to one probe. Only <see cref="NoReply"/> counts as loss; errors on this computer, unsupported
/// probes and cancellations are never counted as sent (D-140).</summary>
public enum HopStatus
{
    /// <summary>A router answered "time exceeded".</summary>
    TimeExceeded,

    /// <summary>The destination answered (echo reply, or a TCP connection accepted or refused).</summary>
    Destination,

    /// <summary>No answer within the timeout: lost, filtered or rate limited.</summary>
    NoReply,

    /// <summary>A router or the destination answered "unreachable" (network, host, port or prohibited).</summary>
    Unreachable,

    /// <summary>The probe could not be sent from this computer (no route, no resources, an adapter error).</summary>
    LocalError,

    /// <summary>The platform cannot send this probe.</summary>
    Unsupported,

    /// <summary>Stopped before an answer could arrive.</summary>
    Cancelled,
}

public sealed record HopProbe(int Ttl, IPAddress? Address, double? RttMs, HopStatus Status, string Detail = "")
{
    /// <summary>A completed probe: it was sent and either answered or timed out.</summary>
    public bool Counts => Status is HopStatus.TimeExceeded or HopStatus.Destination or HopStatus.Unreachable or HopStatus.NoReply;

    public bool Answered => Status is HopStatus.TimeExceeded or HopStatus.Destination or HopStatus.Unreachable;
}

/// <summary>One round: the hops up to the destination (or the maximum) and the end-to-end probe. A round that probed only the
/// destination (<see cref="PathProbeRequest.TraceHops"/> false, D-144) has no hops.</summary>
public sealed record PathRound(DateTimeOffset At, IReadOnlyList<HopProbe> Hops, HopProbe EndToEnd)
{
    public bool Traced => Hops.Count > 0;
}

/// <param name="TraceHops">Probe every hop (a route trace); false: only the destination (D-144).</param>
/// <param name="EndToEnd">Measure the destination too; false for a trace that runs beside the end-to-end rounds (its end-to-end probe is then <see cref="HopStatus.Cancelled"/>, so nothing is counted twice).</param>
public sealed record PathProbeRequest(IPAddress Destination, int MaxHops, TimeSpan Timeout, PathProbeProtocol Protocol = PathProbeProtocol.Icmp, int TcpPort = 443,
    int Parallelism = 8, bool TraceHops = true, bool EndToEnd = true);

/// <summary>One round of probes to a destination (Infrastructure: ICMP with increasing TTL in parallel, TCP connect).</summary>
public interface IPathProber
{
    Task<PathRound> ProbeAsync(PathProbeRequest request, CancellationToken cancellationToken);
}

/// <summary>Statistics of one hop (or of the end-to-end probe, <see cref="Ttl"/> 0) within one route.</summary>
public sealed record HopSummary(int Ttl, IPAddress? Address, IReadOnlyList<IPAddress> Addresses, int Sent, int Received, int NotSent, double? LastMs, double? MinMs,
    double? AverageMs, double? MaxMs, double? MedianMs, double? P95Ms, double? JitterMs, string Note)
{
    public int Lost => Sent - Received;

    public double LossPercent => Sent == 0 ? 0 : 100.0 * Lost / Sent;
}

/// <summary>A route between two changes, with the statistics measured on it only (D-140: route changes never mix statistics).</summary>
public sealed record RouteEpoch(int Number, DateTimeOffset Started, DateTimeOffset? Ended, int Rounds, IReadOnlyList<HopSummary> Hops)
{
    public string Route => string.Join(" → ", Hops.Select(h => h.Address?.ToString() ?? "*"));
}

public sealed record RouteChange(DateTimeOffset At, int FromEpoch, int ToEpoch, int Ttl, IPAddress? Before, IPAddress? After, string Description);

/// <summary>One round for the timeline: the round trip per TTL (index TTL − 1; NaN = no reply, negative = not sent) and end to end.
/// <see cref="HopMs"/> is empty for a round that probed only the destination.</summary>
public sealed record TimelinePoint(DateTimeOffset At, int Epoch, float EndToEndMs, float[] HopMs)
{
    public const float NoReply = float.NaN;
    public const float NotSent = -1;

    /// <summary>The end-to-end value of a trace that ran beside the end-to-end rounds (D-144): not probed, unlike <see cref="NotSent"/>.</summary>
    public const float NotProbed = -2;

    [System.Text.Json.Serialization.JsonIgnore]
    public bool Traced => HopMs.Length > 0;

    /// <summary>A trace beside the end-to-end rounds has no end-to-end value of its own: the end-to-end chart and the measured interval skip it.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool EndToEndRound => EndToEndMs != NotProbed;

    public float Hop(int ttl) => ttl == 0 ? EndToEndMs : ttl >= 1 && ttl <= HopMs.Length ? HopMs[ttl - 1] : NotSent;
}

/// <summary>Everything the window shows of one target, for a live monitor or a loaded session.</summary>
public sealed record PathSnapshot(string Target, IPAddress Destination, PathProbeProtocol Protocol, int TcpPort, DateTimeOffset? Started, DateTimeOffset? LastRound,
    int Rounds, HopSummary EndToEnd, int Epoch, IReadOnlyList<HopSummary> Hops, IReadOnlyList<RouteEpoch> Epochs, IReadOnlyList<RouteChange> Changes,
    IReadOnlyList<TimelinePoint> Timeline, double? IntervalMs = null)
{
    /// <summary>The measured time between rounds (median of the recent ones), or null before two rounds.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public double? MeasuredIntervalMs => IntervalMs;
}

public sealed record PathMonitorLimits
{
    public int MaxHops { get; init; } = 64;

    /// <summary>Rounds kept for the timeline: one hour at 100 ms, the shortest interval (D-144); <see cref="TimelineSpan"/> also applies.</summary>
    public int MaxTimeline { get; init; } = 36_000;

    /// <summary>The timeline keeps this much time, whatever the interval.</summary>
    public TimeSpan TimelineSpan { get; init; } = TimeSpan.FromHours(1);

    /// <summary>Round trips kept per hop for the median and 95th percentile (hops are traced at most once a second by default).</summary>
    public int SamplesPerHop { get; init; } = 1000;

    /// <summary>End-to-end round trips kept for the median and 95th percentile: ten minutes at 100 ms.</summary>
    public int EndToEndSamples { get; init; } = 6000;

    /// <summary>Recent end-to-end results kept for alerts (the largest alert window).</summary>
    public int RecentRounds { get; init; } = 3600;

    public int MaxAddressesPerHop { get; init; } = 16;

    public int MaxEpochs { get; init; } = 50;

    public int MaxChanges { get; init; } = 1000;

    /// <summary>Rounds at the start of a route in which new addresses are learnt as load balancing (ECMP), not reported as changes.</summary>
    public int LearningRounds { get; init; } = 10;
}

/// <summary>
/// Continuous path statistics for one destination (D-140, successor of the D-093 PathTracker). Bounded by
/// <see cref="PathMonitorLimits"/>. Statistics belong to a route ("epoch"): an address that a TTL has not shown before, or a
/// different hop count, seen in two consecutive rounds after the learning rounds, starts a new epoch; a single deviating round
/// is load balancing or a transient answer and joins the current route. Loss is counted only from probes that were sent and
/// not answered; a router that does not answer while later hops do is reported as filtering or rate limiting, never as a fault.
/// </summary>
public sealed class PathMonitor
{
    private readonly object _lock = new();
    private readonly List<RouteEpoch> _closed = [];
    private readonly List<RouteChange> _changes = [];
    private readonly Queue<TimelinePoint> _timeline = new();
    private readonly float[] _recent; // end-to-end results of the last rounds (a ring), for alerts without a snapshot
    private int _recentCount;
    private int _recentNext;
    private readonly HopStats _endToEnd;
    private Epoch _epoch;
    private PathRound? _pending;
    private DateTimeOffset? _started;
    private DateTimeOffset? _last;

    public PathMonitor(string target, IPAddress destination, PathProbeProtocol protocol = PathProbeProtocol.Icmp, int tcpPort = 443, PathMonitorLimits? limits = null)
    {
        Target = target ?? throw new ArgumentNullException(nameof(target));
        Destination = destination ?? throw new ArgumentNullException(nameof(destination));
        Protocol = protocol;
        TcpPort = tcpPort;
        Limits = limits ?? new PathMonitorLimits();
        _endToEnd = new HopStats(Limits, Limits.EndToEndSamples);
        _recent = new float[Math.Max(1, Limits.RecentRounds)];
        _epoch = new Epoch(1, Limits);
    }

    public string Target { get; }

    public IPAddress Destination { get; }

    public PathProbeProtocol Protocol { get; }

    public int TcpPort { get; }

    public PathMonitorLimits Limits { get; }

    public int Rounds { get; private set; }

    public void Add(PathRound round)
    {
        ArgumentNullException.ThrowIfNull(round);
        lock (_lock)
        {
            if (round.EndToEnd.Status != HopStatus.Cancelled) Rounds++; // a trace beside the rounds is not a round of its own
            _started ??= round.At;
            _last = round.At;
            _endToEnd.Add(round.EndToEnd);
            Timeline(round);
            if (!round.Traced)
            {
                _epoch.Count(round.At); // the route's round count; its hops wait for the next trace (and a pending change for the next trace too)
                return;
            }

            if (_epoch.Traces >= Limits.LearningRounds && Deviation(round) is { } deviation)
            {
                if (_pending is null || _pendingWhy is not { } why || why.Ttl != deviation.Ttl || !Equals(why.After, deviation.After) || why.Text != deviation.Text)
                {
                    if (_pending is { } other) Record(other); // a different deviation: neither is confirmed (load balancing not seen while learning)
                    _pending = round; // decided by the next round: the same deviation again is a change
                    _pendingWhy = deviation;
                    return;
                }

                StartEpoch(_pending.At, deviation);
                var first = _pending;
                _pending = null;
                Record(first);
                Record(round);
                return;
            }

            if (_pending is { } p)
            {
                _pending = null;
                Record(p); // one round only: load balancing or a transient answer, part of this route
            }

            Record(round);
        }
    }

    private (int Ttl, IPAddress? Before, IPAddress? After, string Text)? _pendingWhy;

    /// <summary>The hop statistics of a trace (a deviating trace waits for the next one to decide its route).</summary>
    private void Record(PathRound round) => _epoch.Add(round);

    /// <summary>Every round goes on the timeline when it arrives, in time order; a trace that later starts a new route keeps the
    /// route number it arrived under (only the timeline's colouring of that one round).</summary>
    private void Timeline(PathRound round)
    {
        var hops = new float[Math.Min(round.Hops.Count == 0 ? 0 : round.Hops.Max(h => h.Ttl), Limits.MaxHops)];
        Array.Fill(hops, TimelinePoint.NotSent);
        foreach (var h in round.Hops.Where(h => h.Ttl >= 1 && h.Ttl <= hops.Length)) hops[h.Ttl - 1] = Ms(h);
        var e2e = round.EndToEnd.Status == HopStatus.Cancelled && round.Traced ? TimelinePoint.NotProbed : Ms(round.EndToEnd);
        _timeline.Enqueue(new TimelinePoint(round.At, _epoch.Number, e2e, hops));
        while (_timeline.Count > Limits.MaxTimeline || (_timeline.Count > 1 && round.At - _timeline.Peek().At > Limits.TimelineSpan)) _timeline.Dequeue();
        if (round.EndToEnd.Status == HopStatus.Cancelled) return; // a trace beside the end-to-end rounds: not an end-to-end result
        _recent[_recentNext] = e2e;
        _recentNext = (_recentNext + 1) % _recent.Length;
        _recentCount = Math.Min(_recentCount + 1, _recent.Length);
    }

    /// <summary>The route currently measured (1 = the first).</summary>
    public int CurrentRoute
    {
        get
        {
            lock (_lock) return _epoch.Number;
        }
    }

    /// <summary>The end-to-end result of the last <paramref name="count"/> rounds, oldest first (NaN = no reply, negative = not sent): alerts read this every round instead of a snapshot.</summary>
    public float[] RecentEndToEnd(int count)
    {
        lock (_lock)
        {
            var n = Math.Clamp(count, 0, _recentCount);
            var result = new float[n];
            for (var i = 0; i < n; i++) result[i] = _recent[(_recentNext - n + i + _recent.Length) % _recent.Length];
            return result;
        }
    }

    /// <summary>Route changes that started a route after <paramref name="epoch"/>.</summary>
    public IReadOnlyList<RouteChange> ChangesAfter(int epoch)
    {
        lock (_lock) return _epoch.Number <= epoch ? [] : [.. _changes.Where(c => c.ToEpoch > epoch)];
    }

    /// <summary>The median time between the last rounds (up to 20 gaps), from the timeline.</summary>
    private double? MeasuredInterval()
    {
        var recent = _timeline.Reverse().Where(p => p.EndToEndRound).Take(21).Select(p => p.At).ToList();
        if (recent.Count < 2) return null;
        var gaps = recent.Zip(recent.Skip(1), (a, b) => (a - b).TotalMilliseconds).Order().ToList();
        return gaps[gaps.Count / 2];
    }

    private static float Ms(HopProbe p) => p.Answered && p.RttMs is { } ms ? (float)ms : p.Status == HopStatus.NoReply ? TimelinePoint.NoReply : TimelinePoint.NotSent;

    /// <summary>The first difference between the round and the current route: a new address at a TTL, or a different hop count.</summary>
    private (int Ttl, IPAddress? Before, IPAddress? After, string Text)? Deviation(PathRound round)
    {
        var reached = round.Hops.FirstOrDefault(h => h.Status == HopStatus.Destination)?.Ttl;
        // the destination one hop further away only counts when a router now answers at its old TTL: with parallel TTLs a lost
        // echo at that TTL is answered by the next probe, which is loss, not a longer path
        if (reached is { } r && _epoch.DestinationTtl is { } d && (r < d || round.Hops.Any(h => h.Ttl == d && h.Status == HopStatus.TimeExceeded)))
        {
            return (Math.Min(r, d), null, Destination, $"the destination is now {r} {(r == 1 ? "hop" : "hops")} away (was {d})");
        }

        foreach (var h in round.Hops.Where(h => h.Answered && h.Address is not null && h.Status != HopStatus.Destination && h.Ttl <= Limits.MaxHops).OrderBy(h => h.Ttl))
        {
            if (!_epoch.Knows(h.Ttl, h.Address!)) return (h.Ttl, _epoch.Primary(h.Ttl), h.Address, $"hop {h.Ttl}: {_epoch.Primary(h.Ttl)?.ToString() ?? "*"} → {h.Address}");
        }

        return null;
    }

    private void StartEpoch(DateTimeOffset at, (int Ttl, IPAddress? Before, IPAddress? After, string Text) why)
    {
        var old = _epoch;
        _closed.Add(old.Summary(at, Destination));
        if (_closed.Count > Limits.MaxEpochs) _closed.RemoveAt(0);
        _epoch = new Epoch(old.Number + 1, Limits);
        if (_changes.Count >= Limits.MaxChanges) _changes.RemoveAt(0);
        _changes.Add(new RouteChange(at, old.Number, _epoch.Number, why.Ttl, why.Before, why.After, "Route changed: " + why.Text));
    }

    public PathSnapshot Snapshot()
    {
        lock (_lock)
        {
            var current = _epoch.Summary(null, Destination);
            return new PathSnapshot(Target, Destination, Protocol, TcpPort, _started, _last, Rounds, _endToEnd.Summary(0, Destination, EndToEndNote()), _epoch.Number,
                current.Hops, [.. _closed, current], [.. _changes], [.. _timeline], MeasuredInterval());
        }
    }

    private string EndToEndNote() => Protocol == PathProbeProtocol.Tcp ? $"TCP connection to port {TcpPort}" : "ICMP echo to the destination";

    /// <summary>One route's per-TTL statistics.</summary>
    private sealed class Epoch(int number, PathMonitorLimits limits)
    {
        private readonly SortedDictionary<int, HopStats> _hops = [];

        public int Number { get; } = number;

        public DateTimeOffset? Started { get; private set; }

        public int Rounds { get; private set; }

        /// <summary>Route traces in this route (rounds that probed every hop).</summary>
        public int Traces { get; private set; }

        public int? DestinationTtl { get; private set; }

        /// <summary>A round that probed only the destination.</summary>
        public void Count(DateTimeOffset at)
        {
            Started ??= at;
            Rounds++;
        }

        public bool Knows(int ttl, IPAddress a) => _hops.TryGetValue(ttl, out var h) && h.Has(a);

        public IPAddress? Primary(int ttl) => _hops.TryGetValue(ttl, out var h) ? h.Primary : null;

        public void Add(PathRound round)
        {
            Started ??= round.At;
            if (round.EndToEnd.Status != HopStatus.Cancelled) Rounds++;
            Traces++;
            var reached = round.Hops.FirstOrDefault(h => h.Status == HopStatus.Destination)?.Ttl;
            if (reached is { } r && (DestinationTtl is null || Traces <= limits.LearningRounds && r < DestinationTtl)) DestinationTtl = r;
            foreach (var h in round.Hops.Where(h => h.Ttl >= 1 && h.Ttl <= limits.MaxHops && (DestinationTtl is null || h.Ttl <= DestinationTtl)))
            {
                if (!_hops.TryGetValue(h.Ttl, out var s)) _hops[h.Ttl] = s = new HopStats(limits);
                s.Add(h);
            }
        }

        public RouteEpoch Summary(DateTimeOffset? ended, IPAddress destination)
        {
            var rows = _hops.Where(kv => DestinationTtl is null || kv.Key <= DestinationTtl).ToList();
            var loss = rows.Select(kv => kv.Value.LossPercent).ToList();
            var hops = rows.Select((kv, i) => kv.Value.Summary(kv.Key, destination, Note(i, loss, kv.Key, kv.Value, destination))).ToList();
            return new RouteEpoch(Number, Started ?? ended ?? DateTimeOffset.MinValue, ended, Rounds, hops);
        }

        private string Note(int i, List<double> loss, int ttl, HopStats h, IPAddress destination)
        {
            var parts = new List<string>();
            if (h.AddressCount > 1) parts.Add($"{h.AddressCount} addresses (load balancing)");
            if (h.Unreachable > 0) parts.Add($"{h.Unreachable} unreachable {(h.Unreachable == 1 ? "reply" : "replies")}");
            if (h.NotSent > 0) parts.Add($"{h.NotSent} {(h.NotSent == 1 ? "probe" : "probes")} not sent (error on this computer)");
            if (h.Sent == 0 || loss[i] < 1) return string.Join("; ", parts);
            var later = loss.Skip(i + 1).ToList();
            var isDestination = ttl == DestinationTtl || destination.Equals(h.Primary);
            if (isDestination) parts.Add("no reply from the destination in some rounds (end-to-end loss)");
            else if (h.Received == 0 && later.Count > 0 && later.Min() < 100) parts.Add("this router does not answer (ICMP filtered or rate limited); later hops answer, so traffic passes it");
            else if (later.Count > 0 && later.Min() < loss[i] - 5) parts.Add("replies missing here only: likely ICMP rate limiting at this router, not forwarding loss");
            else if (later.Count > 0) parts.Add("missing replies continue at later hops: possible loss at or after this hop");
            else parts.Add("no reply beyond this hop");
            return string.Join("; ", parts);
        }
    }

    /// <summary>Counters, extremes, jitter and a bounded window of round trips for the median and 95th percentile.</summary>
    private sealed class HopStats(PathMonitorLimits limits, int samples = 0)
    {
        private readonly double[] _window = new double[Math.Max(1, samples > 0 ? samples : limits.SamplesPerHop)];
        private readonly double[] _sorted = new double[Math.Max(1, samples > 0 ? samples : limits.SamplesPerHop)]; // the same values, kept sorted on insert
        private readonly Dictionary<IPAddress, int> _addresses = [];
        private int _windowCount;
        private int _windowNext;
        private double _sum;
        private double? _min;
        private double? _max;
        private double? _last;
        private double _jitterSum;
        private int _jitterCount;
        private int _timed;

        public int Sent { get; private set; }

        public int Received { get; private set; }

        public int NotSent { get; private set; }

        public int Unreachable { get; private set; }

        public int AddressCount => _addresses.Count;

        public double LossPercent => Sent == 0 ? 0 : 100.0 * (Sent - Received) / Sent;

        public IPAddress? Primary { get; private set; }

        public bool Has(IPAddress a) => _addresses.ContainsKey(a);

        public void Add(HopProbe p)
        {
            if (p.Status == HopStatus.Cancelled) return; // neither sent nor lost
            if (!p.Counts)
            {
                NotSent++;
                return;
            }

            Sent++;
            if (!p.Answered) return;
            Received++;
            if (p.Status == HopStatus.Unreachable) Unreachable++;
            if (p.Address is { } a && (_addresses.ContainsKey(a) || _addresses.Count < limits.MaxAddressesPerHop))
            {
                _addresses[a] = _addresses.GetValueOrDefault(a) + 1;
                if (Primary is null || _addresses[a] > _addresses[Primary]) Primary = a;
            }

            if (p.RttMs is not { } ms) return;
            if (_last is { } prev)
            {
                _jitterSum += Math.Abs(ms - prev);
                _jitterCount++;
            }

            _last = ms;
            _sum += ms;
            _timed++;
            _min = _min is { } mn ? Math.Min(mn, ms) : ms;
            _max = _max is { } mx ? Math.Max(mx, ms) : ms;
            if (_windowCount == _window.Length)
            {
                // the oldest value leaves the window: remove it from the sorted copy
                var gone = Array.BinarySearch(_sorted, 0, _windowCount, _window[_windowNext]);
                Array.Copy(_sorted, gone + 1, _sorted, gone, _windowCount - gone - 1);
                _windowCount--;
            }

            var at = Array.BinarySearch(_sorted, 0, _windowCount, ms);
            if (at < 0) at = ~at;
            Array.Copy(_sorted, at, _sorted, at + 1, _windowCount - at);
            _sorted[at] = ms;
            _windowCount++;
            _window[_windowNext] = ms;
            _windowNext = (_windowNext + 1) % _window.Length;
        }

        public HopSummary Summary(int ttl, IPAddress? destination, string note)
        {
            double? median = _windowCount > 0 ? Percentile(50) : null, p95 = _windowCount > 0 ? Percentile(95) : null;

            return new HopSummary(ttl, ttl == 0 ? destination : Primary, [.. _addresses.OrderByDescending(kv => kv.Value).Select(kv => kv.Key)], Sent, Received, NotSent, _last,
                _min, _timed > 0 ? _sum / _timed : null, _max, median, p95, _jitterCount > 0 ? _jitterSum / _jitterCount : null, note);
        }

        /// <summary>Nearest-rank percentile of sorted values.</summary>
        private double Percentile(int p) => _sorted[Math.Clamp((int)Math.Ceiling(p / 100.0 * _windowCount) - 1, 0, _windowCount - 1)];
    }
}
