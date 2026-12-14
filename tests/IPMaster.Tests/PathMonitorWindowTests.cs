using System.Net;
using IPMaster.Core.Scanning;
using IPMaster.Core.Tools;
using Avalonia;
using Avalonia.Controls;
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
        public int Active;
        public int PeakActive;
        public int Cancelled;
        public readonly System.Collections.Concurrent.ConcurrentQueue<PathProbeRequest> Requests = new();
        private readonly System.Collections.Concurrent.ConcurrentDictionary<(IPAddress, bool), int> _inFlight = new();
        private readonly System.Collections.Concurrent.ConcurrentDictionary<(IPAddress, bool), int> _peak = new();

        /// <summary>The most rounds (trace = false) or traces (trace = true) of one destination that were ever in flight together.</summary>
        public int PeakPerTarget(bool trace) => _peak.Where(p => p.Key.Item2 == trace).Select(p => p.Value).DefaultIfEmpty().Max();

        /// <summary>How long an end-to-end probe takes (Timeout.InfiniteTimeSpan: until cancelled).</summary>
        public TimeSpan EndToEndDelay { get; set; }

        public async Task<PathRound> ProbeAsync(PathProbeRequest request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            Requests.Enqueue(request);
            var key = (request.Destination, request.TraceHops);
            lock (_peak)
            {
                var n = _inFlight.AddOrUpdate(key, 1, (_, v) => v + 1);
                _peak.AddOrUpdate(key, n, (_, v) => Math.Max(v, n));
            }

            var now = Interlocked.Increment(ref Active);
            for (var peak = Volatile.Read(ref PeakActive); now > peak && Interlocked.CompareExchange(ref PeakActive, now, peak) != peak; peak = Volatile.Read(ref PeakActive))
            {
            }

            try
            {
                if (!request.TraceHops && EndToEndDelay != TimeSpan.Zero)
                {
                    try
                    {
                        await Task.Delay(EndToEndDelay, cancellationToken);
                    }
                    catch (OperationCanceledException)
                    {
                        Interlocked.Increment(ref Cancelled);
                        return new PathRound(DateTimeOffset.UtcNow, [], new HopProbe(0, null, null, HopStatus.Cancelled));
                    }
                }

                return Round(request);
            }
            finally
            {
                Interlocked.Decrement(ref Active);
                lock (_peak) _inFlight.AddOrUpdate(key, 0, (_, v) => v - 1);
            }
        }

        private static PathRound Round(PathProbeRequest request)
        {
            if (!request.TraceHops) return new PathRound(DateTimeOffset.UtcNow, [], new HopProbe(0, request.Destination, 9, HopStatus.Destination));
            HopProbe[] hops =
            [
                new(1, IPAddress.Parse("10.0.0.1"), 1, HopStatus.TimeExceeded),
                new(2, null, null, HopStatus.NoReply),
                new(3, request.Destination, 9, HopStatus.Destination),
            ];
            return new PathRound(DateTimeOffset.UtcNow, hops, request.EndToEnd ? hops[^1] with { Ttl = 0 } : new HopProbe(0, null, null, HopStatus.Cancelled));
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

    /// <summary>Like Settle, but the condition must hold in the end. A precondition: up to 10 s of wall time, because a busy
    /// thread pool during the full suite can delay the probes' start (a passing run returns as soon as it holds).</summary>
    private static async Task Reach(Func<bool> until, string what)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!until() && sw.Elapsed < TimeSpan.FromSeconds(10))
        {
            UiDesignSystemTests.Dispatch();
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }

        Assert.True(until(), "not reached in 10 s: " + what);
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

    [Fact]
    public Task A_short_interval_probes_the_destination_often_and_traces_the_route_beside_it() => HeadlessUi.RunAsync(async () =>
    {
        var prober = new FakeProber();
        var w = new PathMonitorWindow(HeadlessUi.Vm, prober, new FakeResolver(), Path.GetTempPath(), Dest.ToString());
        w.Show();
        try
        {
            w.SetInterval(100);
            Assert.Equal("100 ms", w.IntervalBox.SelectedItem);
            var target = Assert.Single(w.Targets).Target;
            w.StartTarget(target);
            Assert.Equal(100, target.IntervalMs);
            await Task.Delay(1500, TestContext.Current.CancellationToken);
            target.Stop();
            await Settle(() => !target.IsRunning);
            var requests = prober.Requests.ToList();
            var rounds = requests.Count(r => !r.TraceHops);
            var traces = requests.Count(r => r.TraceHops);
            Assert.InRange(rounds, 8, 16); // about one every 100 ms for 1.5 s, and no burst
            Assert.InRange(traces, 1, 3); // the route once a second (the default route interval)
            Assert.All(requests.Where(r => r.TraceHops), r => Assert.False(r.EndToEnd)); // the destination is not measured twice
            var s = target.Snapshot!;
            Assert.Equal(rounds, s.EndToEnd.Sent);
            Assert.Equal(rounds, s.Rounds); // traces beside the rounds are not rounds
            Assert.Equal(traces, s.Hops[0].Sent);
            Assert.InRange(s.MeasuredIntervalMs!.Value, 80, 200);
            w.Refresh();
            Assert.Equal("100 ms", w.SamplingValue.Text);
            // a slow runner may measure over 120 ms (still in the range above): the window then explains why instead
            Assert.StartsWith(s.MeasuredIntervalMs > 120 ? "⚠ one round every" : "measured", w.SamplingDetail.Text, StringComparison.Ordinal);
            Assert.NotEmpty(w.Chart.Points);
            Assert.NotEmpty(w.HopChart.Points); // the first hop is chosen
        }
        finally
        {
            w.SetInterval(1000); // the shared settings return to the default
            w.Close();
        }
    });

    [Fact]
    public Task Custom_intervals_and_the_settings_dialog_keep_milliseconds() => HeadlessUi.Run(() =>
    {
        var w = new PathMonitorWindow(HeadlessUi.Vm, new FakeProber(), new FakeResolver(), Path.GetTempPath());
        w.SetInterval(1500);
        Assert.Equal(["100 ms", "250 ms", "500 ms", "1 s", "2 s", "5 s", "1.5 s (custom)", "Custom…"], w.IntervalBox.ItemsSource!.Cast<string>());
        Assert.Equal(1500, w.CurrentSettings().IntervalMs);
        w.SetInterval(1000);
        Assert.Equal("1 s", w.IntervalBox.SelectedItem);
        Assert.Equal(7, w.IntervalBox.ItemCount); // the custom entry goes with it
        var dialog = new PathMonitorSettingsWindow(new PathMonitorSettings { RouteIntervalMs = 5000 });
        Assert.False(dialog.Errors.IsVisible);
        w.Close();
    });

    [Fact]
    public Task Path_mtu_tells_an_exact_value_from_a_lower_bound() => HeadlessUi.Run(() =>
    {
        var w = new PathMonitorWindow(HeadlessUi.Vm, new FakeProber(), new FakeResolver(), Path.GetTempPath());
        w.ShowMtu(Dest, new PathMtuResult(1420, false, 11, "Path MTU 1420 bytes.", 1500));
        Assert.Equal(1420.ToString("N0", System.Globalization.CultureInfo.CurrentCulture) + " bytes", w.MtuValue.Text);
        Assert.Contains("success", w.MtuKind.Classes);
        Assert.StartsWith("Exact", ((TextBlock)w.MtuKind.Child!).Text, StringComparison.Ordinal);
        Assert.Equal("11", w.MtuProbes.Text);
        Assert.StartsWith(1392.ToString("N0", System.Globalization.CultureInfo.CurrentCulture) + " bytes", w.MtuPayload.Text, StringComparison.Ordinal);
        w.ShowMtu(Dest, new PathMtuResult(9000, true, 1, "at least", 9000));
        Assert.StartsWith("≥ ", w.MtuValue.Text, StringComparison.Ordinal);
        Assert.Contains("info", w.MtuKind.Classes);
        Assert.DoesNotContain("success", w.MtuKind.Classes);
        Assert.StartsWith("Lower bound", ((TextBlock)w.MtuKind.Child!).Text, StringComparison.Ordinal);
        w.ShowMtu(Dest, new PathMtuResult(null, false, 2, "no answer", 1500));
        Assert.Equal("Unknown", w.MtuValue.Text);
        Assert.Contains("warning", w.MtuKind.Classes);
        w.Close();
    });

    [Fact]
    public Task The_target_list_collapses_and_comes_back() => HeadlessUi.Run(() =>
    {
        var w = new PathMonitorWindow(HeadlessUi.Vm, new FakeProber(), new FakeResolver(), Path.GetTempPath());
        w.Show();
        UiDesignSystemTests.Dispatch();
        Assert.True(w.TargetGrid.IsEffectivelyVisible);
        w.SidebarToggle.IsChecked = false;
        UiDesignSystemTests.Dispatch();
        Assert.False(w.TargetGrid.IsEffectivelyVisible);
        w.SidebarToggle.IsChecked = true;
        UiDesignSystemTests.Dispatch();
        Assert.True(w.TargetGrid.IsEffectivelyVisible);
        w.Close();
    });

    [Fact]
    public Task A_shorter_interval_applies_without_waiting_out_the_longer_one() => HeadlessUi.RunAsync(async () =>
    {
        var prober = new FakeProber();
        var w = new PathMonitorWindow(HeadlessUi.Vm, prober, new FakeResolver(), Path.GetTempPath(), Dest.ToString());
        w.Show();
        try
        {
            w.SetInterval(3_600_000);
            var target = Assert.Single(w.Targets).Target;
            w.StartTarget(target);
            await Settle(() => target.Snapshot is { Rounds: > 0 });
            var before = prober.Calls;
            w.SetInterval(100);
            await Task.Delay(600, TestContext.Current.CancellationToken);
            Assert.True(prober.Calls > before, "no round within 600 ms of choosing 100 ms after a one-hour interval");
        }
        finally
        {
            foreach (var r in w.Targets) r.Target.Stop();
            w.SetInterval(1000);
            w.Close();
        }
    });

    [Fact]
    public Task Zooming_one_chart_zooms_the_other() => HeadlessUi.Run(() =>
    {
        var w = new PathMonitorWindow(HeadlessUi.Vm, new FakeProber(), new FakeResolver(), Path.GetTempPath());
        (DateTimeOffset, DateTimeOffset)? seen = null;
        w.Chart.ZoomChanged += z => seen = z;
        var range = (DateTimeOffset.UtcNow.AddMinutes(-2), DateTimeOffset.UtcNow);
        w.Show();
        w.Width = 1240;
        w.Height = 840;
        UiDesignSystemTests.Dispatch();
        var chart = w.Chart;
        chart.Points = [(range.Item1, 5f), (range.Item2, 6f)];
        w.HopChart.Points = chart.Points;
        UiDesignSystemTests.Dispatch();
        // a wheel step over the end-to-end chart
        var center = new Avalonia.Point(chart.Bounds.Width / 2, chart.Bounds.Height / 2);
        var topLevelPoint = chart.TranslatePoint(center, w)!.Value;
        Avalonia.Headless.HeadlessWindowExtensions.MouseWheel(w, topLevelPoint, new Avalonia.Vector(0, 1));
        UiDesignSystemTests.Dispatch();
        Assert.NotNull(seen); // the zoom is announced, so the hop chart follows
        w.Close();
    });

    private static PathMonitorSettings Run(int intervalMs, int routeMs = 1000) => new() { IntervalMs = intervalMs, RouteIntervalMs = routeMs, KeepHistory = false };

    private static int Rounds(FakeProber p) => p.Requests.Count(r => r.EndToEnd); // endpoint samples: rounds, or full traces when the route interval is not longer

    private static int Traces(FakeProber p) => p.Requests.Count(r => r.TraceHops);

    [Theory]
    [InlineData(100)]
    [InlineData(250)]
    [InlineData(500)]
    [InlineData(1000)]
    public Task Each_preset_interval_is_achieved_and_reported(int ms) => HeadlessUi.RunAsync(async () =>
    {
        var prober = new FakeProber();
        var w = new PathMonitorWindow(HeadlessUi.Vm, prober, new FakeResolver(), Path.GetTempPath());
        var target = new PathTarget(Dest.ToString(), w);
        var run = Math.Max(1500, ms * 3);
        try
        {
            target.Start(Run(ms), prober, null);
            await Task.Delay(run, TestContext.Current.CancellationToken);
            target.Stop();
            await target.Running.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            var expected = run / ms;
            Assert.InRange(Rounds(prober), expected * 6 / 10, expected + 2); // one per interval, never more (no burst)
            var s = target.Snapshot!;
            Assert.InRange(s.EndToEnd.Sent, Rounds(prober) - 1, Rounds(prober)); // a round in flight when Stop came is cancelled, not sent
            Assert.InRange(s.MeasuredIntervalMs!.Value, ms * 0.8, ms * 1.5); // the achieved interval is measured, not the requested one echoed
        }
        finally
        {
            target.Stop();
            w.Close();
        }
    });

    [Fact]
    public Task A_probe_slower_than_its_interval_stretches_the_cadence_without_catching_up() => HeadlessUi.RunAsync(async () =>
    {
        var prober = new FakeProber { EndToEndDelay = TimeSpan.FromMilliseconds(300) };
        var w = new PathMonitorWindow(HeadlessUi.Vm, prober, new FakeResolver(), Path.GetTempPath());
        var target = new PathTarget(Dest.ToString(), w);
        try
        {
            target.Start(Run(100, routeMs: 100_000), prober, null);
            await Task.Delay(2000, TestContext.Current.CancellationToken);
            var slow = Rounds(prober);
            Assert.InRange(slow, 4, 8); // about 2 s / 300 ms: each round waits for the previous one
            Assert.Equal(1, prober.PeakPerTarget(trace: false)); // never two rounds of one target at once
            Assert.True(prober.PeakPerTarget(trace: true) <= 1);
            Assert.InRange(target.Snapshot!.MeasuredIntervalMs!.Value, 280, 450);

            prober.EndToEndDelay = TimeSpan.Zero; // fast again: the missed rounds are skipped, not fired in a burst
            var before = Rounds(prober);
            await Task.Delay(500, TestContext.Current.CancellationToken);
            Assert.InRange(Rounds(prober) - before, 1, 7); // a burst would be about 13
        }
        finally
        {
            target.Stop();
            w.Close();
        }
    });

    [Theory]
    [InlineData(250, 3, 9)]
    [InlineData(1000, 1, 3)]
    public Task Route_traces_follow_their_own_interval_whatever_the_sampling_rate(int routeMs, int minTraces, int maxTraces) => HeadlessUi.RunAsync(async () =>
    {
        var prober = new FakeProber();
        var w = new PathMonitorWindow(HeadlessUi.Vm, prober, new FakeResolver(), Path.GetTempPath());
        var target = new PathTarget(Dest.ToString(), w);
        try
        {
            target.Start(Run(100, routeMs), prober, null);
            await Task.Delay(1500, TestContext.Current.CancellationToken);
            target.Stop();
            await target.Running.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.InRange(Rounds(prober), 9, 17); // the same endpoint samples either way
            Assert.InRange(Traces(prober), minTraces, maxTraces);
            Assert.InRange(target.Snapshot!.Rounds, Rounds(prober) - 1, Rounds(prober)); // a round in flight when Stop came is cancelled
        }
        finally
        {
            target.Stop();
            w.Close();
        }
    });

    [Fact]
    public Task Stop_and_closing_the_window_cancel_blocked_probes_promptly() => HeadlessUi.RunAsync(async () =>
    {
        var prober = new FakeProber { EndToEndDelay = Timeout.InfiniteTimeSpan };
        var w = new PathMonitorWindow(HeadlessUi.Vm, prober, new FakeResolver(), Path.GetTempPath());
        w.Show();
        try
        {
            var one = new PathTarget(Dest.ToString(), w);
            one.Start(Run(100), prober, null);
            await Reach(() => Volatile.Read(ref prober.Active) > 0, "a probe in flight");
            var sw = System.Diagnostics.Stopwatch.StartNew();
            one.Stop();
            await one.Running.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
            Assert.True(sw.ElapsedMilliseconds < 1000, $"stop took {sw.ElapsedMilliseconds} ms");
            Assert.Equal(0, Volatile.Read(ref prober.Active));

            var targets = new[] { "198.51.100.1", "198.51.100.2", "198.51.100.3" }.Select(n => w.AddTarget(n)!).ToList();
            foreach (var t in targets) t.Start(Run(100), prober, null);
            await Reach(() => Volatile.Read(ref prober.Active) >= 3, "three probes in flight");
            sw.Restart();
            w.Close();
            await Task.WhenAll(targets.Select(t => t.Running)).WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
            Assert.True(sw.ElapsedMilliseconds < 2000, $"closing took {sw.ElapsedMilliseconds} ms");
            Assert.Equal(0, Volatile.Read(ref prober.Active)); // no probe left running after the window closed
            Assert.All(targets, t => Assert.False(t.IsRunning));
            Assert.True(prober.Cancelled >= 4);
        }
        finally
        {
            w.Close(); // a second close after the measured one is harmless; after a failed assertion it stops the blocked probes
        }
    });

    [Fact]
    public Task Ten_targets_at_100_ms_each_keep_one_round_and_at_most_one_trace_in_flight() => HeadlessUi.RunAsync(async () =>
    {
        var prober = new FakeProber { EndToEndDelay = TimeSpan.FromMilliseconds(250) }; // slower than the interval: overlap would show
        var w = new PathMonitorWindow(HeadlessUi.Vm, prober, new FakeResolver(), Path.GetTempPath());
        var targets = Enumerable.Range(1, PathMonitorSettings.MaxTargets).Select(i => new PathTarget($"198.51.100.{i}", w)).ToList();
        try
        {
            foreach (var t in targets) t.Start(Run(100, 500), prober, null);
            await Task.Delay(1500, TestContext.Current.CancellationToken);
            foreach (var t in targets) t.Stop();
            await Task.WhenAll(targets.Select(t => t.Running)).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.Equal(1, prober.PeakPerTarget(trace: false)); // each target: one round at a time, however slow
            Assert.True(prober.PeakPerTarget(trace: true) <= 1); // and at most one trace beside it
            Assert.InRange(prober.PeakActive, PathMonitorSettings.MaxTargets, 2 * PathMonitorSettings.MaxTargets);
            Assert.All(targets, t => Assert.InRange(t.Snapshot!.EndToEnd.Sent, 3, 8)); // about 1.5 s / 250 ms each
        }
        finally
        {
            foreach (var t in targets) t.Stop();
            w.Close();
        }
    });
}