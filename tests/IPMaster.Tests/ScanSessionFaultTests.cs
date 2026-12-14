using IPMaster.Core.Scanning;

namespace IPMaster.Tests;

/// <summary>Audit 2026-11-29 (RT-6): a fault in the sink must still complete the session, so shutdown never waits forever.</summary>
public class ScanSessionFaultTests
{
    private sealed class FailingSink : IScanResultSink
    {
        public volatile bool Fail;

        public void OnDevice(DeviceResult result)
        {
            if (Fail) throw new InvalidOperationException("results view gone");
        }
    }

    private sealed class OnceFailingSink : IScanResultSink
    {
        private int _failed;

        public void OnDevice(DeviceResult result)
        {
            if (result.IsComplete && Interlocked.Exchange(ref _failed, 1) == 0) throw new InvalidOperationException("once");
        }
    }

    [Fact]
    public async Task A_sink_error_does_not_count_a_device_out_of_enrichment_twice()
    {
        // RT-9: the pending count was decremented before publishing, then again when the publish failed
        var icmp = new FakeIcmp();
        icmp.Alive.Add("10.0.0.1");
        using var s = new ScanEngine(icmp, new FakeArp(), new FakeDns()).Start(new ScanRequest
        {
            Plan = TestPlans.Plan("10.0.0.1"),
            Settings = new ScanSettings { PingTimeoutMs = 50, PingAttempts = 1, ResolveHostNames = true },
        }, new OnceFailingSink());
        await s.Completion.WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);
        Assert.Equal(0, s.Progress.PendingEnrichment);
    }

    [Fact]
    public async Task A_sink_that_throws_after_stop_still_completes_the_session()
    {
        var icmp = new FakeIcmp();
        for (var i = 1; i <= 120; i++) icmp.Alive.Add($"10.0.0.{i}");
        var sink = new FailingSink();
        var dns = new FakeDns { Delay = TimeSpan.FromSeconds(2) }; // enrichment is slow, so items are still queued at Stop
        using var s = new ScanEngine(icmp, new FakeArp(), dns).Start(new ScanRequest
        {
            Plan = TestPlans.Plan("10.0.0.1-10.0.0.120"),
            Settings = new ScanSettings { PingTimeoutMs = 50, PingAttempts = 1, ResolveHostNames = true },
        }, sink);
        // the precondition itself, not a fixed delay: a slow CI runner may not have queued anything after 300 ms
        for (var waited = 0; s.Progress.PendingEnrichment == 0 && waited < 10_000; waited += 20) await Task.Delay(20, TestContext.Current.CancellationToken);
        Assert.True(s.Progress.PendingEnrichment > 0);
        sink.Fail = true;
        s.Stop();
        var summary = await s.Completion.WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);
        Assert.Equal(ScanState.Faulted, summary.State);
        Assert.Contains("results view gone", summary.Error, StringComparison.Ordinal);
        Assert.Equal(0, s.Progress.PendingEnrichment); // every queued item finalised although each publish failed (review of D-121)
    }
}
