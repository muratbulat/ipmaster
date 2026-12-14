using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Reflection;
using IPMaster.Core.Tools;
using IPMaster.Desktop.Views;

namespace IPMaster.Tests;

/// <summary>
/// Path monitor cadence benchmark (IPM-PERF-002, D-144): SYNTHETIC probes, no packets. Skipped unless IPMASTER_BENCH_PATH names an
/// output file. Each configuration runs 1 or 10 targets at a requested interval for IPMASTER_BENCH_SECONDS (default 10) and
/// records the achieved interval (p50/p95 of the gaps between endpoint samples), endpoint samples, route traces, CPU, allocations,
/// GC counts, working set and the time from Stop to every loop having ended. The prober answers the endpoint after 2 ms and a
/// 30-hop trace after 20 ms and stamps each round when it completes, so the gaps include the timer jitter of that synthetic
/// delay (about 15 ms on Windows) on top of the scheduler's. The cadence test uses reflection for the 0.11 API (whole-second
/// interval, every round a trace), so a copy of it with the name cache soak removed runs on 0.11 for the before numbers.
/// </summary>
[Collection("Headless UI")]
public class PathCadenceBenchmark
{
    private static readonly IPAddress Dest = IPAddress.Parse("198.51.100.200");

    private sealed class SyntheticProber : IPathProber
    {
        private static readonly PropertyInfo? TraceHops = typeof(PathProbeRequest).GetProperty("TraceHops");
        private static readonly PropertyInfo? EndToEnd = typeof(PathProbeRequest).GetProperty("EndToEnd");
        public int Traces;
        public int Endpoints;

        public async Task<PathRound> ProbeAsync(PathProbeRequest request, CancellationToken cancellationToken)
        {
            var trace = TraceHops?.GetValue(request) is not false;
            var endToEnd = EndToEnd?.GetValue(request) is not false;
            if (trace) Interlocked.Increment(ref Traces);
            if (endToEnd) Interlocked.Increment(ref Endpoints);
            try
            {
                await Task.Delay(trace ? 20 : 2, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                return new PathRound(DateTimeOffset.UtcNow, [], new HopProbe(0, null, null, HopStatus.Cancelled));
            }

            var end = new HopProbe(0, request.Destination, 2, HopStatus.Destination);
            if (!trace) return new PathRound(DateTimeOffset.UtcNow, [], end);
            var hops = Enumerable.Range(1, 30).Select(t => t == 30 ? new HopProbe(t, request.Destination, 20, HopStatus.Destination) : new HopProbe(t, new IPAddress([10, 0, 0, (byte)t]), t * 0.6, HopStatus.TimeExceeded)).ToList();
            return new PathRound(DateTimeOffset.UtcNow, hops, endToEnd ? end : new HopProbe(0, null, null, HopStatus.Cancelled));
        }
    }

    private sealed class NoNames : IPMaster.Core.Scanning.IHostNameResolver
    {
        public Task<string?> ReverseLookupAsync(IPAddress address, CancellationToken cancellationToken) => Task.FromResult<string?>(null);

        public Task<IPAddress[]> ForwardLookupAsync(string hostName, CancellationToken cancellationToken) => Task.FromResult(Array.Empty<IPAddress>());
    }

    [Fact]
    public Task Measure_cadence_at_100_250_500_and_1000_ms_with_1_and_10_targets() => HeadlessUi.RunAsync(async () =>
    {
        if (Environment.GetEnvironmentVariable("IPMASTER_BENCH_PATH") is not { Length: > 0 } output)
        {
            Assert.Skip("Set IPMASTER_BENCH_PATH to an output file to run the path cadence benchmark.");
            return;
        }

        var seconds = int.TryParse(Environment.GetEnvironmentVariable("IPMASTER_BENCH_SECONDS"), CultureInfo.InvariantCulture, out var s) ? s : 10;
        var lines = new List<string>
        {
            $"# path cadence benchmark, SYNTHETIC probes; {DateTimeOffset.UtcNow:u}; runtime {Environment.Version}; {Environment.ProcessorCount} logical CPUs; {Environment.OSVersion}; {seconds} s per configuration",
            "requested_ms\ttargets\tsupported\tp50_ms\tp95_ms\tendpoint_samples\troute_traces\tcpu_pct_one_core\talloc_mb\tgc0\tgc1\tgc2\tworking_set_mb\tstop_ms",
        };
        var settingsType = typeof(PathMonitorSettings);
        var intervalMs = settingsType.GetProperty("IntervalMs");
        foreach (var targets in new[] { 1, 10 })
        {
            foreach (var ms in new[] { 100, 250, 500, 1000 })
            {
                var settings = new PathMonitorSettings { KeepHistory = false };
                if (intervalMs is not null)
                {
                    intervalMs.SetValue(settings, ms);
                }
                else if (ms % 1000 == 0)
                {
                    settingsType.GetProperty("IntervalSeconds")!.SetValue(settings, ms / 1000); // 0.11: whole seconds only
                }
                else
                {
                    lines.Add($"{ms}\t{targets}\tno (whole seconds only)\t\t\t\t\t\t\t\t\t\t\t");
                    continue;
                }

                lines.Add(await RunAsync(settings, ms, targets, seconds));
            }
        }

        await File.WriteAllLinesAsync(output, lines, TestContext.Current.CancellationToken);
    });

    private static async Task<string> RunAsync(PathMonitorSettings settings, int ms, int count, int seconds)
    {
        var prober = new SyntheticProber();
        var w = new PathMonitorWindow(HeadlessUi.Vm, prober, new NoNames(), Path.GetTempPath());
        var targets = Enumerable.Range(1, count).Select(i => new PathTarget($"198.51.100.{i}", w)).ToList();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        using var proc = Process.GetCurrentProcess();
        var cpu = proc.TotalProcessorTime;
        var alloc = GC.GetTotalAllocatedBytes(true);
        var (g0, g1, g2) = (GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2));
        var sw = Stopwatch.StartNew();
        foreach (var t in targets) t.Start(settings, prober, null);
        await Task.Delay(TimeSpan.FromSeconds(seconds));
        var elapsed = sw.Elapsed;
        proc.Refresh();
        var cpuPct = (proc.TotalProcessorTime - cpu).TotalMilliseconds / elapsed.TotalMilliseconds * 100;
        var allocMb = (GC.GetTotalAllocatedBytes(true) - alloc) / 1048576.0;
        var ws = proc.WorkingSet64 / 1048576.0;
        var (d0, d1, d2) = (GC.CollectionCount(0) - g0, GC.CollectionCount(1) - g1, GC.CollectionCount(2) - g2);
        var stop = Stopwatch.StartNew();
        foreach (var t in targets) t.Stop();
        await Task.WhenAll(targets.Select(t => t.Running)).WaitAsync(TimeSpan.FromSeconds(30));
        var stopMs = stop.Elapsed.TotalMilliseconds;

        var endpoint = typeof(TimelinePoint).GetProperty("EndToEndRound");
        var gaps = new List<double>();
        foreach (var t in targets)
        {
            var points = t.Snapshot!.Timeline.Where(p => endpoint?.GetValue(p) is not false).Select(p => p.At).ToList();
            for (var i = 1; i < points.Count; i++) gaps.Add((points[i] - points[i - 1]).TotalMilliseconds);
        }

        gaps.Sort();
        double P(double q) => gaps.Count == 0 ? double.NaN : gaps[Math.Min(gaps.Count - 1, (int)Math.Ceiling(q * gaps.Count) - 1)];
        w.Close();
        var c = CultureInfo.InvariantCulture;
        return string.Create(c, $"{ms}\t{count}\tyes\t{P(0.5):0.0}\t{P(0.95):0.0}\t{prober.Endpoints}\t{prober.Traces}\t{cpuPct:0.0}\t{allocMb:0.0}\t{d0}\t{d1}\t{d2}\t{ws:0}\t{stopMs:0}");
    }

    private sealed class ChurningProber : IPathProber
    {
        private int _next;

        public async Task<PathRound> ProbeAsync(PathProbeRequest request, CancellationToken cancellationToken)
        {
            try
            {
                await Task.Delay(2, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                return new PathRound(DateTimeOffset.UtcNow, [], new HopProbe(0, null, null, HopStatus.Cancelled));
            }

            var end = new HopProbe(0, request.Destination, 2, HopStatus.Destination);
            if (!request.TraceHops) return new PathRound(DateTimeOffset.UtcNow, [], end);
            // worst churn the window shows: hop 5 moves to a new address every 3 traces, so each move is a confirmed route change
            // and the new address appears in the hop table (one-off addresses never become a route and are never looked up)
            var n = Interlocked.Increment(ref _next) / 3;
            var hops = Enumerable.Range(1, 12).Select(t => t == 12 ? new HopProbe(t, request.Destination, 12, HopStatus.Destination)
                : new HopProbe(t, t == 5 ? new IPAddress([100, 64, (byte)(n >> 8), (byte)n]) : new IPAddress([10, 0, 0, (byte)t]), t, HopStatus.TimeExceeded)).ToList();
            return new PathRound(DateTimeOffset.UtcNow, hops, request.EndToEnd ? end : new HopProbe(0, null, null, HopStatus.Cancelled));
        }
    }

    private sealed class SlowNames(bool answers = true) : IPMaster.Core.Scanning.IHostNameResolver
    {
        public async Task<string?> ReverseLookupAsync(IPAddress address, CancellationToken cancellationToken)
        {
            await Task.Delay(answers ? 50 : Timeout.Infinite, cancellationToken); // not answering: the window's 3 s lookup timeout ends it
            return "pool-" + address.ToString().Replace('.', '-') + ".example.test";
        }

        public Task<IPAddress[]> ForwardLookupAsync(string hostName, CancellationToken cancellationToken) => Task.FromResult(Array.Empty<IPAddress>());
    }

    /// <summary>
    /// Name cache soak (IPM-DR-005): one shown target at 100 ms with the route traced every 250 ms while hop 5 moves to a new address
    /// every 3 traces, for IPMASTER_BENCH_SECONDS; then the cost of one cache entry from 100,000 direct lookups. Skipped unless
    /// IPMASTER_BENCH_NAMES names an output file.
    /// </summary>
    [Fact]
    public Task Measure_the_host_name_cache_under_route_churn() => HeadlessUi.RunAsync(async () =>
    {
        if (Environment.GetEnvironmentVariable("IPMASTER_BENCH_NAMES") is not { Length: > 0 } output)
        {
            Assert.Skip("Set IPMASTER_BENCH_NAMES to an output file to run the host name cache soak.");
            return;
        }

        var seconds = int.TryParse(Environment.GetEnvironmentVariable("IPMASTER_BENCH_SECONDS"), CultureInfo.InvariantCulture, out var s) ? s : 60;
        var names = typeof(PathMonitorWindow).GetField("_names", BindingFlags.NonPublic | BindingFlags.Instance)!;
        int Entries(PathMonitorWindow w) => ((System.Collections.ICollection)names.GetValue(w)!).Count;
        var lines = new List<string> { $"# host name cache soak, SYNTHETIC; {DateTimeOffset.UtcNow:u}; runtime {Environment.Version}; {seconds} s" };

        int Waiting(PathMonitorWindow w)
        {
            var d = (System.Collections.Generic.Dictionary<IPAddress, string?>)names.GetValue(w)!;
            lock (d) return d.Values.Count(v => v == "…");
        }

        foreach (var answers in new[] { true, false })
        {
            var prober = new ChurningProber();
            var w = new PathMonitorWindow(HeadlessUi.Vm, prober, new SlowNames(answers), Path.GetTempPath());
            w.Show();
            var target = w.AddTarget(Dest.ToString())!;
            GC.Collect();
            var heap = GC.GetTotalMemory(true);
            target.Start(new PathMonitorSettings { IntervalMs = 100, RouteIntervalMs = 250, KeepHistory = false }, prober, null);
            var sw = Stopwatch.StartNew();
            var samples = new List<string>();
            while (sw.Elapsed < TimeSpan.FromSeconds(seconds))
            {
                UiDesignSystemTests.Dispatch();
                await Task.Delay(50);
                if (sw.ElapsedMilliseconds / 10_000 > samples.Count) samples.Add($"{sw.Elapsed.TotalSeconds:0}s={Entries(w)}/{Waiting(w)}");
            }

            target.Stop();
            await target.Running.WaitAsync(TimeSpan.FromSeconds(10));
            var entries = Entries(w);
            var waiting = Waiting(w);
            var grown = GC.GetTotalMemory(true) - heap;
            lines.Add(string.Create(CultureInfo.InvariantCulture, $"churn, DNS {(answers ? "answers in 50 ms" : "never answers (3 s timeout)")}: {entries} entries after {sw.Elapsed.TotalSeconds:0} s ({entries / sw.Elapsed.TotalSeconds:0.00}/s), {waiting} lookups still waiting; samples entries/waiting: {string.Join(' ', samples)}; managed heap +{grown / 1024.0:0} KB including the timeline and statistics"));
            w.Close();
        }

        var w2 = new PathMonitorWindow(HeadlessUi.Vm, new ChurningProber(), new NoNames(), Path.GetTempPath());
        var keys = Enumerable.Range(0, 100_000).Select(i => new IPAddress([100, (byte)(i >> 16), (byte)(i >> 8), (byte)i])).ToList(); // the addresses exist anyway (hop data)
        for (var i = 0; i < 3; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        var before = GC.GetTotalMemory(true);
        foreach (var k in keys) w2.HostName(k);
        for (var i = 0; i < 200 && Entries(w2) < 100_000; i++) await Task.Delay(50);
        await Task.Delay(500);
        var per = (GC.GetTotalMemory(true) - before) / (double)Entries(w2);
        lines.Add(string.Create(CultureInfo.InvariantCulture, $"entry cost: {Entries(w2)} entries, {per:0} bytes each for the dictionary slot (the address object is the hop data's own; the value is an empty or short name)"));
        GC.KeepAlive(keys);
        w2.Close();
        await File.WriteAllLinesAsync(output, lines, TestContext.Current.CancellationToken);
    });
}