using System.Diagnostics;
using System.Globalization;
using System.Net;
using IPMaster.Core.Tools;

/// <summary>
/// Path monitoring engine benchmark (IPM-PERF-002): SYNTHETIC rounds, no packets. Targets × rounds of a 30-hop path with
/// 2 % reply loss at hop 7, ECMP at hop 4 and one route change; each round is added and the hop table read back, as the
/// window does once per round.
/// </summary>
internal static class PathBench
{
    public static int Run(string[] args)
    {
        var targets = args.Length > 0 ? int.Parse(args[0], CultureInfo.InvariantCulture) : 10;
        var rounds = args.Length > 1 ? int.Parse(args[1], CultureInfo.InvariantCulture) : 3600;
        const int hops = 30;
        Console.WriteLine($"IPMaster path engine benchmark — SYNTHETIC rounds, no network traffic");
        Console.WriteLine($"Runtime {Environment.Version}, {Environment.ProcessorCount} logical CPUs; targets={targets} rounds={rounds} hops={hops}");
        var rnd = new Random(42);
        var destination = IPAddress.Parse("198.51.100.200");
        IPAddress Router(int ttl, int variant) => new([10, (byte)variant, 0, (byte)ttl]);

        GC.Collect();
        var allocBefore = GC.GetTotalAllocatedBytes(true);
        var sw = Stopwatch.StartNew();
        var readMs = 0.0;
        long cells = 0;
        var start = DateTimeOffset.UnixEpoch;
        for (var t = 0; t < targets; t++)
        {
            var engine = new PathMonitor("bench", destination);
            for (var r = 0; r < rounds; r++)
            {
                var variant = r < rounds / 2 ? 1 : 2; // a route change halfway
                var trace = new List<HopProbe>(hops);
                for (var ttl = 1; ttl <= hops; ttl++)
                {
                    var lost = ttl == 7 && rnd.NextDouble() < 0.02;
                    var address = ttl == hops ? destination : ttl == 4 ? Router(ttl, r % 2 == 0 ? 3 : 4) : Router(ttl, ttl > 10 ? variant : 1);
                    trace.Add(lost
                        ? new HopProbe(ttl, null, null, HopStatus.NoReply)
                        : new HopProbe(ttl, address, 1 + ttl * 0.8 + rnd.NextDouble(), ttl == hops ? HopStatus.Destination : HopStatus.TimeExceeded));
                }

                engine.Add(new PathRound(start.AddSeconds(r), trace, trace[^1] with { Ttl = 0 }));
                var read = Stopwatch.GetTimestamp();
                cells += engine.Snapshot().Hops.Count;
                readMs += Stopwatch.GetElapsedTime(read).TotalMilliseconds;
            }
        }

        sw.Stop();
        var alloc = GC.GetTotalAllocatedBytes(true) - allocBefore;
        using var proc = Process.GetCurrentProcess();
        var total = targets * rounds;
        Console.WriteLine($"engine: PathMonitor (snapshot with median and 95th percentile per hop); rounds: {total:N0} in {sw.Elapsed.TotalMilliseconds:0} ms ({total / sw.Elapsed.TotalSeconds:N0} rounds/s, {sw.Elapsed.TotalMilliseconds * 1000 / total:0.0} µs per round incl. table read)");
        Console.WriteLine($"table reads: {readMs:0} ms total ({readMs * 1000 / total:0.0} µs each), {cells:N0} hop rows");
        Console.WriteLine($"managed allocations: {alloc / 1048576.0:0.0} MB ({alloc / (double)total / 1024:0.0} KB per round); working set {proc.WorkingSet64 / 1048576.0:0.0} MB");
        return 0;
    }
}
