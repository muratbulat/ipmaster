using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using IPMaster.Core.Scanning;
using IPMaster.Core.Targets;

// Synthetic scheduler benchmark (NFR-03). Probes are simulated: by default 20 % of addresses answer after 2-10 ms (argument 4:
// the live percentage, 0-100), the rest stay silent until the ping timeout. DNS answers after 5-50 ms, or not in time
// (argument 5 "silent": the resolver gives up after 1.5 s, so every lookup runs into the scan's 1 s DNS timeout, as on a
// network whose DNS server does not answer). Argument 6: reverse-DNS concurrency (default 32). No packets are sent.
if (args.Length > 0 && args[0] == "results") return await ResultsBench.RunAsync(args[1..]);
if (args.Length > 0 && args[0] == "path") return PathBench.Run(args[1..]);

var targets = args.Length > 0 ? args[0] : "10.0.0.0/18";      // 16,382 hosts
var concurrency = args.Length > 1 ? int.Parse(args[1], CultureInfo.InvariantCulture) : 256;
var timeoutMs = args.Length > 2 ? int.Parse(args[2], CultureInfo.InvariantCulture) : 200;
var livePercent = args.Length > 3 ? Math.Clamp(int.Parse(args[3], CultureInfo.InvariantCulture), 0, 100) : 20;
var silentDns = args.Length > 4 && args[4] == "silent";
var dnsConcurrency = args.Length > 5 ? int.Parse(args[5], CultureInfo.InvariantCulture) : new ScanSettings().DnsConcurrency;

Console.WriteLine($"IPMaster scheduler benchmark — SYNTHETIC probes, no network traffic");
Console.WriteLine($"Runtime {Environment.Version}, {Environment.ProcessorCount} logical CPUs, {Environment.OSVersion}");
Console.WriteLine($"targets={targets} concurrency={concurrency} pingTimeout={timeoutMs} ms live={livePercent} % dns={(silentDns ? "no answer before the 1 s timeout" : "answers in 5-50 ms")} dnsConcurrency={dnsConcurrency}");

if (!TargetParser.TryParse(targets, out var spec, out var err)) { Console.Error.WriteLine(err); return 1; }
var plan = (await TargetPlanBuilder.BuildAsync([spec], new PlanOptions { Confirmed = true, Limits = new PlanLimits { MaxTargets = 1UL << 26 } }, null)).Plan;
var sw = Stopwatch.StartNew();
var count = plan.CountExact();
Console.WriteLine($"plan: {count:N0} addresses, exact count in {sw.ElapsedMilliseconds} ms");

GC.Collect();
var allocBefore = GC.GetTotalAllocatedBytes(true);
var sink = new Sink();
var engine = new ScanEngine(new SyntheticIcmp(livePercent), new NoArp(), new SyntheticDns(silentDns));
sw.Restart();
using var session = engine.Start(new ScanRequest
{
    Plan = plan,
    ExactCount = count,
    Settings = new ScanSettings { MaxConcurrency = concurrency, PingTimeoutMs = timeoutMs, PingAttempts = 1, DnsTimeoutMs = 1000, DeviceDeadlineSeconds = 10, DnsConcurrency = dnsConcurrency },
}, sink);

long peakWs = 0;
var maxWorkers = 0;
while (!session.Completion.IsCompleted)
{
    await Task.WhenAny(session.Completion, Task.Delay(100));
    using var proc = Process.GetCurrentProcess();
    peakWs = Math.Max(peakWs, proc.WorkingSet64);
    maxWorkers = Math.Max(maxWorkers, session.Progress.ActiveWorkers);
}

var summary = await session.Completion;
sw.Stop();
var alloc = GC.GetTotalAllocatedBytes(true) - allocBefore;
var ideal = Math.Ceiling((double)count * (100 - livePercent) / 100.0 / concurrency) * timeoutMs / 1000.0;
Console.WriteLine($"result: {summary.State}, {summary.Processed:N0} processed, {summary.Online:N0} online, {sink.Updates:N0} sink updates");
Console.WriteLine($"elapsed: {sw.Elapsed.TotalSeconds:0.00} s  throughput: {summary.Processed / sw.Elapsed.TotalSeconds:N0} addr/s  (lower bound from silent hosts ≈ {ideal:0.0} s)");
Console.WriteLine($"peak active workers: {maxWorkers} (limit {concurrency})");
Console.WriteLine($"peak working set: {peakWs / 1048576.0:0.0} MB  managed allocations during scan: {alloc / 1048576.0:0.0} MB");

// Stop latency: a second scan of the same plan, stopped after 2 s, timed until every worker has finished
using (var stopped = engine.Start(new ScanRequest
{
    Plan = plan,
    ExactCount = count,
    Settings = new ScanSettings { MaxConcurrency = concurrency, PingTimeoutMs = timeoutMs, PingAttempts = 1, DnsTimeoutMs = 1000, DeviceDeadlineSeconds = 10, DnsConcurrency = dnsConcurrency },
}, new Sink()))
{
    await Task.WhenAny(stopped.Completion, Task.Delay(2000));
    sw.Restart();
    stopped.Stop();
    var s2 = await stopped.Completion;
    Console.WriteLine($"stop after 2 s: {s2.State} in {sw.ElapsedMilliseconds} ms ({s2.Processed:N0} processed)");
}

// Lazy enumeration check on a 16M-address plan
var big = (await TargetPlanBuilder.BuildAsync([Parse("2001:db8::/104")], new PlanOptions { Confirmed = true }, null)).Plan;
var before = GC.GetAllocatedBytesForCurrentThread();
sw.Restart();
ulong n = 0;
foreach (var _ in big.Enumerate(randomOrder: true, seed: 1)) { if (++n == 1_000_000) break; }
Console.WriteLine($"lazy IPv6 /104 plan (16.8M raw): first 1M random-order addresses in {sw.ElapsedMilliseconds} ms, {(GC.GetAllocatedBytesForCurrentThread() - before) / 1024.0:0} KB allocated");
return 0;

static TargetSpec Parse(string s) => TargetParser.TryParse(s, out var t, out _) ? t : throw new ArgumentException(s);

sealed class SyntheticIcmp(int livePercent) : IIcmpProbe
{
    public CapabilityStatus Capability { get; } = CapabilityStatus.Yes("synthetic");

    public async Task<ProbeReply> PingAsync(IPAddress address, TimeSpan timeout, CancellationToken ct)
    {
        var h = (uint)address.GetHashCode();
        if (livePercent == 20 ? h % 5 == 0 : h % 100 < (uint)livePercent) // the default keeps the recorded baseline's exact host set
        {
            var ms = 2 + (int)(h % 9);
            await Task.Delay(ms, ct);
            return new ProbeReply(ObservationState.Success, TimeSpan.FromMilliseconds(ms), 64);
        }

        await Task.Delay(timeout, ct);
        return new ProbeReply(ObservationState.NoResponse);
    }
}

sealed class NoArp : IArpProbe
{
    public CapabilityStatus Capability { get; } = CapabilityStatus.No("synthetic");
    public Task<ProbeReply> ArpAsync(IPAddress a, TimeSpan t, CancellationToken c) => Task.FromResult(new ProbeReply(ObservationState.Unsupported));
}

sealed class SyntheticDns(bool silent) : IHostNameResolver
{
    public async Task<string?> ReverseLookupAsync(IPAddress address, CancellationToken ct)
    {
        if (silent)
        {
            await Task.Delay(1500, ct); // no answer in time: the scan's 1 s DNS timeout ends the wait; the lookup itself gives up later
            return null;
        }

        await Task.Delay(5 + (int)((uint)address.GetHashCode() % 45), ct);
        return "host-" + address.ToString().Replace('.', '-') + ".bench.invalid";
    }

    public Task<IPAddress[]> ForwardLookupAsync(string hostName, CancellationToken ct) => Task.FromResult(Array.Empty<IPAddress>());
}

sealed class Sink : IScanResultSink
{
    private readonly ConcurrentDictionary<AddressKey, DeviceResult> _d = new();
    private long _updates;
    public long Updates => Interlocked.Read(ref _updates);
    public void OnDevice(DeviceResult r) { Interlocked.Increment(ref _updates); _d[r.Key] = r; }
}
