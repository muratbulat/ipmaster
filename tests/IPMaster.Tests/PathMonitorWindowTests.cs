using System.Net;
using IPMaster.Core.Scanning;
using IPMaster.Core.Tools;
using IPMaster.Desktop.Views;

namespace IPMaster.Tests;

/// <summary>Network Path &amp; MTU Monitor window (D-140) with a synthetic prober and resolver: nothing leaves the computer.</summary>
[Collection("Headless UI")]
public class PathMonitorWindowTests
{
    private static readonly IPAddress Dest = IPAddress.Parse("198.51.100.200");

    private sealed class FakeProber : IPathProber
    {
        public int Calls;

        public Task<PathRound> ProbeAsync(PathProbeRequest request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            HopProbe[] hops =
            [
                new(1, IPAddress.Parse("10.0.0.1"), 1, HopStatus.TimeExceeded),
                new(2, null, null, HopStatus.NoReply),
                new(3, request.Destination, 9, HopStatus.Destination),
            ];
            return Task.FromResult(new PathRound(DateTimeOffset.UtcNow, hops, hops[^1] with { Ttl = 0 }));
        }
    }

    private sealed class FakeResolver : IHostNameResolver
    {
        public Task<string?> ReverseLookupAsync(IPAddress address, CancellationToken cancellationToken) =>
            Task.FromResult<string?>(address.Equals(Dest) ? "server.example.test" : null);

        public Task<IPAddress[]> ForwardLookupAsync(string hostName, CancellationToken cancellationToken) => Task.FromResult(Array.Empty<IPAddress>());
    }

    private static async Task Settle(Func<bool> until)
    {
        for (var i = 0; i < 300 && !until(); i++)
        {
            UiDesignSystemTests.Dispatch();
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public Task Nothing_is_sent_until_start_then_hops_and_names_show_and_stop_ends_probing() => HeadlessUi.RunAsync(async () =>
    {
        var prober = new FakeProber();
        var w = new PathMonitorWindow(HeadlessUi.Vm, prober, new FakeResolver(), Path.GetTempPath(), Dest.ToString());
        w.Show();
        try
        {
            await Settle(() => false);
            Assert.Equal(0, prober.Calls);
            var target = Assert.Single(w.Targets).Target;
            w.StartTarget(target);
            await Settle(() => target.Snapshot is { Rounds: > 0 });
            w.Refresh();
            await Settle(() => { w.Refresh(); return w.Hops.Any(h => h.HostName == "server.example.test"); });
            Assert.Equal(["1", "2", "3", "End to end"], w.Hops.Select(h => h.Hop));
            Assert.Equal("*", w.Hops[1].Address);
            Assert.Equal("server.example.test", w.Hops[2].HostName);
            Assert.Equal("0 %", w.Hops[^1].Loss);
            target.Stop();
            await Settle(() => !target.IsRunning);
            Assert.False(target.IsRunning);
            var calls = prober.Calls;
            await Task.Delay(1200, TestContext.Current.CancellationToken);
            Assert.Equal(calls, prober.Calls);
        }
        finally
        {
            w.Close();
        }
    });

    [Fact]
    public Task Targets_are_bounded_and_a_loaded_snapshot_does_not_probe() => HeadlessUi.RunAsync(async () =>
    {
        var prober = new FakeProber();
        var w = new PathMonitorWindow(HeadlessUi.Vm, prober, new FakeResolver(), Path.GetTempPath());
        w.Show();
        try
        {
            foreach (var t in w.Targets.ToList()) w.Targets.Remove(t);
            for (var i = 1; i <= PathMonitorSettings.MaxTargets; i++) Assert.NotNull(w.AddTarget($"198.51.100.{i}"));
            Assert.Null(w.AddTarget("198.51.100.99"));
            Assert.Contains("At most", w.Status.Text, StringComparison.Ordinal);
            Assert.Empty(w.CurrentSettings().Validate());
            w.ShowSnapshot(new PathMonitor("198.51.100.1", Dest).Snapshot());
            Assert.Equal("saved session", w.Targets[0].Target.State);
            await Settle(() => false);
            Assert.Equal(0, prober.Calls);
        }
        finally
        {
            w.Close();
        }
    });
}
