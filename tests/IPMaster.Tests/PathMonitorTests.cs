using System.Net;
using System.Net.Sockets;
using IPMaster.Core.Tools;
using IPMaster.Infrastructure.Monitoring;

namespace IPMaster.Tests;

/// <summary>D-140: the Network Path Monitor engine on synthetic rounds (documentation addresses only, no packets).</summary>
public class PathMonitorTests
{
    private static readonly IPAddress Dest = IPAddress.Parse("198.51.100.200");
    private static readonly DateTimeOffset T0 = new(2026, 12, 13, 10, 0, 0, TimeSpan.Zero);

    private static IPAddress R(int ttl, int variant = 1) => IPAddress.Parse($"10.{variant}.0.{ttl}");

    /// <summary>A round over <paramref name="hops"/> routers and the destination; <paramref name="tweak"/> changes single probes.</summary>
    internal static PathRound Round(int i, int hops = 4, Func<HopProbe, HopProbe>? tweak = null, int variant = 1, double rtt = 10)
    {
        var list = new List<HopProbe>();
        for (var ttl = 1; ttl <= hops; ttl++)
        {
            var p = ttl == hops ? new HopProbe(ttl, Dest, rtt + ttl, HopStatus.Destination) : new HopProbe(ttl, R(ttl, ttl >= 3 ? variant : 1), rtt + ttl, HopStatus.TimeExceeded);
            list.Add(tweak?.Invoke(p) ?? p);
        }

        var last = list[^1];
        return new PathRound(T0.AddSeconds(i), list, last.Status == HopStatus.Destination ? last with { Ttl = 0 } : new HopProbe(0, null, null, HopStatus.NoReply));
    }

    [Fact]
    public void Hop_statistics_cover_loss_extremes_median_95th_percentile_and_jitter()
    {
        var m = new PathMonitor("t", Dest);
        double[] rtts = [10, 20, 30, 40, 50, 60, 70, 80, 90, 100];
        for (var i = 0; i < rtts.Length; i++) m.Add(Round(i, 2, p => p.Ttl == 1 ? p with { RttMs = rtts[i] } : p));
        m.Add(Round(10, 2, p => p.Ttl == 1 ? p with { Address = null, RttMs = null, Status = HopStatus.NoReply } : p));
        var h = m.Snapshot().Hops[0];
        Assert.Equal((11, 10, 1), (h.Sent, h.Received, h.Lost));
        Assert.Equal(100.0 / 11, h.LossPercent, 6);
        Assert.Equal((10.0, 100.0, 55.0, 100.0), (h.MinMs!.Value, h.MaxMs!.Value, h.AverageMs!.Value, h.LastMs!.Value));
        Assert.Equal((50.0, 100.0, 10.0), (h.MedianMs!.Value, h.P95Ms!.Value, h.JitterMs!.Value)); // nearest rank; |Δ| always 10
    }

    [Fact]
    public void Errors_on_this_computer_unsupported_probes_and_cancellations_are_never_loss()
    {
        var m = new PathMonitor("t", Dest);
        m.Add(Round(0, 2));
        m.Add(Round(1, 2, p => p.Ttl == 1 ? new HopProbe(1, null, null, HopStatus.LocalError, "no route") : p));
        m.Add(Round(2, 2, p => p.Ttl == 1 ? new HopProbe(1, null, null, HopStatus.Unsupported) : p));
        m.Add(Round(3, 2, p => p.Ttl == 1 ? new HopProbe(1, null, null, HopStatus.Cancelled) : p));
        var h = m.Snapshot().Hops[0];
        Assert.Equal((1, 1, 0, 2), (h.Sent, h.Received, h.Lost, h.NotSent));
        Assert.Contains("2 probes not sent (error on this computer)", h.Note, StringComparison.Ordinal);
    }

    [Fact]
    public void A_silent_router_whose_later_hops_answer_is_filtering_not_loss_and_nothing_is_called_a_fault()
    {
        var m = new PathMonitor("t", Dest);
        for (var i = 0; i < 20; i++)
        {
            m.Add(Round(i, 5, p => p.Ttl switch
            {
                2 => p with { Address = null, RttMs = null, Status = HopStatus.NoReply },
                3 when i % 2 == 0 => p with { Address = null, RttMs = null, Status = HopStatus.NoReply },
                5 when i % 5 == 0 => p with { Address = null, RttMs = null, Status = HopStatus.NoReply },
                _ => p,
            }));
        }

        var s = m.Snapshot();
        Assert.Contains("does not answer (ICMP filtered or rate limited); later hops answer", s.Hops[1].Note, StringComparison.Ordinal);
        Assert.Contains("likely ICMP rate limiting at this router, not forwarding loss", s.Hops[2].Note, StringComparison.Ordinal);
        Assert.Contains("end-to-end loss", s.Hops[4].Note, StringComparison.Ordinal);
        Assert.Equal(20, s.EndToEnd.LossPercent, 6);
        Assert.DoesNotContain(s.Hops, h => h.Note.Contains("fault", StringComparison.OrdinalIgnoreCase) || h.Note.Contains("cause", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Load_balancing_while_learning_and_single_deviations_stay_one_route()
    {
        var m = new PathMonitor("t", Dest);
        for (var i = 0; i < 10; i++) m.Add(Round(i, 5, variant: i % 2 == 0 ? 1 : 2)); // ECMP at hops 3 and 4
        m.Add(Round(10, 5, variant: 7)); // one deviating round
        m.Add(Round(11, 5, variant: 1));
        var s = m.Snapshot();
        Assert.Equal((1, 0), (s.Epoch, s.Changes.Count));
        Assert.Equal(3, s.Hops[2].Addresses.Count); // variants 1, 2 and the transient 7
        Assert.Contains("3 addresses (load balancing)", s.Hops[2].Note, StringComparison.Ordinal);
        Assert.Equal(12, s.Hops[2].Sent);
    }

    [Fact]
    public void A_route_change_starts_a_new_route_and_never_mixes_statistics()
    {
        var m = new PathMonitor("t", Dest);
        for (var i = 0; i < 15; i++) m.Add(Round(i, 5, rtt: 10));
        for (var i = 15; i < 20; i++) m.Add(Round(i, 5, variant: 9, rtt: 100));
        var s = m.Snapshot();
        var change = Assert.Single(s.Changes);
        Assert.Equal((1, 2, 3, R(3), R(3, 9)), (change.FromEpoch, change.ToEpoch, change.Ttl, change.Before, change.After));
        Assert.Equal(T0.AddSeconds(15), change.At); // the first round of the new route, not the confirming one
        Assert.Equal(2, s.Epoch);
        Assert.Equal((5, 103.0), (s.Hops[2].Sent, s.Hops[2].MinMs!.Value)); // only the new route
        var old = s.Epochs[0];
        Assert.Equal((15, 13.0, 13.0), (old.Hops[2].Sent, old.Hops[2].MinMs!.Value, old.Hops[2].MaxMs!.Value));
        Assert.Equal(T0.AddSeconds(15), old.Ended);
        Assert.Equal(20, s.EndToEnd.Sent); // end to end spans both routes: the destination did not change
        Assert.Equal([1, 2], s.Timeline.Select(p => p.Epoch).Distinct());
    }

    [Fact]
    public void A_different_hop_count_is_a_route_change()
    {
        var m = new PathMonitor("t", Dest);
        for (var i = 0; i < 12; i++) m.Add(Round(i, 5));
        m.Add(Round(12, 4));
        m.Add(Round(13, 4));
        var change = Assert.Single(m.Snapshot().Changes);
        Assert.Contains("now 4 hops away (was 5)", change.Description, StringComparison.Ordinal);
        Assert.Equal(4, m.Snapshot().Hops.Count);
    }

    [Fact]
    public void Memory_is_bounded_by_the_limits()
    {
        var limits = new PathMonitorLimits { MaxTimeline = 50, MaxChanges = 3, MaxEpochs = 2, LearningRounds = 1, SamplesPerHop = 8 };
        var m = new PathMonitor("t", Dest, limits: limits);
        for (var i = 0; i < 400; i++) m.Add(Round(i, 4, variant: 10 + i / 2)); // a new route every two rounds
        var s = m.Snapshot();
        Assert.Equal(50, s.Timeline.Count);
        Assert.Equal(3, s.Changes.Count);
        Assert.Equal(3, s.Epochs.Count); // two closed and the current one
        Assert.Equal(400, s.Rounds);
    }

    [Fact]
    public void Alerts_are_raised_once_and_cleared_and_route_changes_alert()
    {
        var m = new PathMonitor("t", Dest);
        var state = new PathAlertState();
        var settings = new PathAlertSettings { LossPercent = 20, LatencyMs = 50, Window = 10 };
        var raised = new List<PathAlert>();
        for (var i = 0; i < 10; i++)
        {
            m.Add(Round(i, 3, p => i < 3 && p.Ttl == 3 ? p with { Address = null, RttMs = null, Status = HopStatus.NoReply } : p));
            raised.AddRange(state.Evaluate(m.Snapshot(), settings, T0.AddSeconds(i)));
        }

        var loss = Assert.Single(raised);
        Assert.Equal(("Loss", true), (loss.Kind, loss.Raised));
        Assert.StartsWith("End-to-end loss 60 % over the last 5 rounds", loss.Message, StringComparison.Ordinal); // judged from 5 rounds on
        for (var i = 10; i < 30; i++)
        {
            m.Add(Round(i, i >= 20 ? 4 : 3, rtt: i >= 20 ? 80 : 10)); // one hop longer from round 20: a route change
            raised.AddRange(state.Evaluate(m.Snapshot(), settings, T0.AddSeconds(i)));
        }

        Assert.Contains(raised, a => a is { Kind: "Loss", Raised: false });
        Assert.Contains(raised, a => a is { Kind: "Latency", Raised: true });
        Assert.Single(raised, a => a.Kind == "Route");
    }

    [Fact]
    public void Rounds_are_grouped_into_whole_minutes_for_the_history()
    {
        var agg = new PathMinuteAggregator("t");
        Assert.Empty(agg.Add(Round(0, 2)));
        Assert.Empty(agg.Add(Round(30, 2, p => p.Ttl == 1 ? p with { Address = null, RttMs = null, Status = HopStatus.NoReply } : p)));
        var minute = agg.Add(Round(61, 2)); // the next minute closes the first
        Assert.Equal([0, 1, 2], minute.Select(x => x.Ttl));
        var hop1 = minute.Single(x => x.Ttl == 1);
        Assert.Equal((T0, 2, 1, "10.1.0.1", 11.0), (hop1.Minute, hop1.Sent, hop1.Received, hop1.Address, hop1.AverageMs!.Value));
        Assert.Equal((2, 2), (minute[0].Sent, minute[0].Received)); // end to end
        Assert.Single(agg.Flush(), x => x.Ttl == 0 && x.Minute == T0.AddMinutes(1));
        Assert.Empty(agg.Flush());
    }

    [Fact]
    public void Reports_neutralise_formulas_escape_html_and_sessions_round_trip()
    {
        var m = new PathMonitor("=cmd|' /C calc'!A0", Dest, PathProbeProtocol.Tcp, 8443);
        for (var i = 0; i < 3; i++) m.Add(Round(i, 3, p => i == 1 && p.Ttl == 2 ? p with { Address = null, RttMs = null, Status = HopStatus.NoReply } : p));
        var s = m.Snapshot();
        var csv = PathReports.Csv([s], a => a.Equals(Dest) ? "<b>dest</b>" : null);
        Assert.StartsWith("target,destination,route,hop,address,host_name,sent,received,loss_pct", csv, StringComparison.Ordinal);
        Assert.Contains("'=cmd|", csv, StringComparison.Ordinal);
        var html = PathReports.Html([s], [new PathAlert(T0, s.Target, "Loss", "<script>x</script>", true)], a => "<img src=x>", T0);
        Assert.DoesNotContain("<script>x", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<img src=x>", html, StringComparison.Ordinal);
        Assert.Contains("default-src 'none'", html, StringComparison.Ordinal);
        Assert.Contains("TCP connection to port 8443", html, StringComparison.Ordinal);

        var json = PathReports.SaveSession(new PathMonitorSettings { Targets = ["example.test"], Protocol = PathProbeProtocol.Tcp }, [s], [], T0);
        var back = PathReports.LoadSession(json);
        var t = Assert.Single(back.Targets);
        Assert.Equal((s.Target, s.Destination, s.Rounds, s.Hops.Count, PathProbeProtocol.Tcp), (t.Target, t.Destination, t.Rounds, t.Hops.Count, back.Settings.Protocol));
        Assert.True(float.IsNaN(t.Timeline[1].Hop(2))); // no reply survives the file as null
        Assert.Equal(s.Hops[1].LossPercent, t.Hops[1].LossPercent, 6);
        Assert.Throws<FormatException>(() => PathReports.LoadSession("{\"version\":99}"));
        Assert.Throws<FormatException>(() => PathReports.LoadSession("not json"));
    }

    [Theory]
    [InlineData("""{"version":1,"settings":{},"targets":[{"target":"x","destination":"198.51.100.1","hops":[],"timeline":[]}]}""")] // no endToEnd, changes, epochs
    [InlineData("""{"version":1,"settings":{},"targets":[null]}""")]
    [InlineData("""{"version":1,"settings":{},"targets":[],"alerts":[null]}""")]
    public void Damaged_session_files_are_refused_not_shown(string json) =>
        Assert.Throws<FormatException>(() => PathReports.LoadSession(json));

    [Fact]
    public void A_lost_destination_echo_answered_one_ttl_later_is_not_a_longer_path()
    {
        var m = new PathMonitor("t", Dest);
        for (var i = 0; i < 12; i++) m.Add(Round(i));
        // parallel TTLs: the echo at TTL 4 is lost and the probe at TTL 5 reaches the destination, twice in a row
        for (var i = 12; i < 14; i++)
        {
            var r = Round(i);
            m.Add(r with { Hops = [.. r.Hops.Take(3), new HopProbe(4, null, null, HopStatus.NoReply), new HopProbe(5, Dest, 15, HopStatus.Destination)] });
        }

        Assert.Empty(m.Snapshot().Changes);
    }

    [Fact]
    public void Two_different_deviations_in_a_row_are_not_a_route_change()
    {
        var m = new PathMonitor("t", Dest);
        for (var i = 0; i < 12; i++) m.Add(Round(i, 5));
        m.Add(Round(12, 5, h => h.Ttl == 2 ? h with { Address = IPAddress.Parse("10.9.0.2") } : h)); // unseen load-balanced address at TTL 2
        m.Add(Round(13, 5, h => h.Ttl == 3 ? h with { Address = IPAddress.Parse("10.9.0.3") } : h)); // another one at TTL 3
        m.Add(Round(14, 5));
        var s = m.Snapshot();
        Assert.Empty(s.Changes);
        Assert.Equal(15, s.Rounds);
        Assert.Equal(15, s.Epochs.Single().Rounds); // every round kept in the one route
    }

    [Fact]
    public void Route_change_alerts_continue_after_the_change_list_is_full()
    {
        var m = new PathMonitor("t", Dest, limits: new PathMonitorLimits { MaxChanges = 2 });
        var alerts = new PathAlertState();
        var settings = new PathAlertSettings { LossPercent = 0 };
        var routes = 0;
        var i = 0;
        for (var variant = 1; variant <= 4; variant++)
        {
            for (var n = 0; n < 12; n++) routes += alerts.Evaluate(Snapshot(m, Round(i++, 5, variant: variant)), settings, T0).Count(a => a.Kind == "Route");
        }

        Assert.Equal(3, routes);
        Assert.Equal(2, m.Snapshot().Changes.Count);

        static PathSnapshot Snapshot(PathMonitor m, PathRound r)
        {
            m.Add(r);
            return m.Snapshot();
        }
    }

    [Fact]
    public void Settings_are_validated_with_field_names()
    {
        Assert.Empty(new PathMonitorSettings().Validate());
        var e = new PathMonitorSettings { IntervalMs = 99, RouteIntervalMs = 3_600_001, MtuMaxSize = 9217, MaxHops = 65, TimeoutMs = 50, Parallelism = 0, Protocol = PathProbeProtocol.Tcp, TcpPort = 0 }.Validate();
        Assert.Equal(["Interval", "Route trace interval", "Largest MTU to test", "Maximum hops", "Timeout", "Parallel probes", "TCP port"], e.Select(x => x[..x.IndexOf(':', StringComparison.Ordinal)]));
        Assert.Empty(new PathMonitorSettings { IntervalMs = 100 }.Validate());
        Assert.Empty(new PathMonitorSettings { IntervalMs = 1234, MtuMaxSize = 9000 }.Validate()); // a custom interval and jumbo frames
    }

    [Fact]
    public void Intervals_are_milliseconds_and_0_11_files_in_seconds_still_load()
    {
        Assert.Equal(1000, new PathMonitorSettings().IntervalMs); // the default is one second
        Assert.Equal(2000, new PathMonitorSettings { IntervalSeconds = 2 }.IntervalMs);
        // a 0.11 session file: the settings hold the interval in whole seconds
        const string old = """
            {"version":1,"saved":"2026-12-13T10:00:00+00:00","settings":{"targets":["a"],"protocol":"Icmp","tcpPort":443,"intervalSeconds":5,"maxHops":30,
             "timeoutMs":1000,"parallelism":8,"keepHistory":false,"retentionDays":30,"alerts":{"lossPercent":10,"latencyMs":0,"window":20,"routeChange":true}},
             "targets":[],"alerts":[]}
            """;
        var session = PathReports.LoadSession(old);
        Assert.Equal(5000, session.Settings.IntervalMs);
        Assert.Equal(1000, session.Settings.RouteIntervalMs); // absent in 0.11: the default
        // written back: milliseconds only, and the file loads again
        var saved = PathReports.SaveSession(session.Settings with { IntervalMs = 250 }, [], [], T0);
        Assert.Contains("\"intervalMs\":250", saved, StringComparison.Ordinal);
        Assert.DoesNotContain("intervalSeconds", saved, StringComparison.Ordinal);
        Assert.Equal(250, PathReports.LoadSession(saved).Settings.IntervalMs);
    }

    [Fact]
    public void Rounds_without_a_trace_add_end_to_end_statistics_only_and_keep_the_route()
    {
        var m = new PathMonitor("t", Dest);
        for (var i = 0; i < 12; i++) m.Add(Round(i));
        var e2eOnly = new PathRound(T0.AddSeconds(12), [], new HopProbe(0, Dest, 50, HopStatus.Destination));
        m.Add(e2eOnly);
        m.Add(e2eOnly with { At = T0.AddSeconds(13), EndToEnd = new HopProbe(0, null, null, HopStatus.NoReply) });
        var s = m.Snapshot();
        Assert.Equal(14, s.Rounds);
        Assert.Equal((14, 13), (s.EndToEnd.Sent, s.EndToEnd.Received));
        Assert.All(s.Hops, h => Assert.Equal(12, h.Sent)); // hops only from traces
        Assert.Equal(1, s.Epoch);
        Assert.Empty(s.Changes);
        Assert.Equal(14, s.Timeline.Count);
        Assert.False(s.Timeline[^1].Traced);
        Assert.True(float.IsNaN(s.Timeline[^1].EndToEndMs));
        Assert.Equal(TimelinePoint.NotSent, s.Timeline[^1].Hop(2)); // an untraced round has no hop values
    }

    [Fact]
    public void A_route_change_is_still_confirmed_by_two_traces_with_untraced_rounds_between()
    {
        var m = new PathMonitor("t", Dest, limits: new PathMonitorLimits { LearningRounds = 2 });
        for (var i = 0; i < 4; i++) m.Add(Round(i));
        m.Add(Round(4, variant: 2));
        for (var i = 0; i < 9; i++) m.Add(new PathRound(T0.AddSeconds(4.1 + i * 0.1), [], new HopProbe(0, Dest, 12, HopStatus.Destination)));
        Assert.Equal(1, m.Snapshot().Epoch); // one deviating trace decides nothing
        m.Add(Round(5, variant: 2));
        var s = m.Snapshot();
        Assert.Equal(2, s.Epoch);
        Assert.Single(s.Changes);
        Assert.Equal(s.Timeline.Select(p => p.At).Order(), s.Timeline.Select(p => p.At)); // the timeline stays in time order
    }

    [Fact]
    public void The_timeline_keeps_an_hour_at_100_ms_and_reports_the_measured_interval()
    {
        var m = new PathMonitor("t", Dest);
        for (var i = 0; i < 40_000; i++) m.Add(new PathRound(T0.AddMilliseconds(i * 100), [], new HopProbe(0, Dest, 5, HopStatus.Destination)));
        var s = m.Snapshot();
        Assert.Equal(36_000, s.Timeline.Count); // one hour of 100 ms rounds
        Assert.True(s.Timeline[^1].At - s.Timeline[0].At <= TimeSpan.FromHours(1));
        Assert.Equal(100, s.MeasuredIntervalMs!.Value, 3);
        var slow = new PathMonitor("t", Dest);
        for (var i = 0; i < 4000; i++) slow.Add(new PathRound(T0.AddSeconds(i * 2), [], new HopProbe(0, Dest, 5, HopStatus.Destination)));
        Assert.Equal(1801, slow.Snapshot().Timeline.Count); // two-second rounds: an hour is 1,801 points, not 36,000
    }

    [Fact]
    public void Alerts_from_the_monitor_match_alerts_from_a_snapshot()
    {
        var a = new PathAlertState();
        var b = new PathAlertState();
        var settings = new PathAlertSettings { LossPercent = 20, Window = 10 };
        var m = new PathMonitor("t", Dest, limits: new PathMonitorLimits { LearningRounds = 1 });
        for (var i = 0; i < 40; i++)
        {
            m.Add(i is > 15 and < 25 ? Round(i, tweak: p => p.Ttl == 4 ? p with { Address = null, RttMs = null, Status = HopStatus.NoReply } : p) : Round(i, variant: i > 30 ? 2 : 1));
            if (i % 3 == 0) m.Add(Round(i) with { EndToEnd = new HopProbe(0, null, null, HopStatus.Cancelled) }); // a trace beside the rounds
            var x = a.Evaluate(m, settings, T0.AddSeconds(i));
            var y = b.Evaluate(m.Snapshot(), settings, T0.AddSeconds(i));
            Assert.Equal(y.Select(r => (r.Kind, r.Message, r.Raised)), x.Select(r => (r.Kind, r.Message, r.Raised)));
        }

        Assert.Contains(m.RecentEndToEnd(30), float.IsNaN); // the ring holds the latest rounds: the loss of rounds 16 to 24
        Assert.DoesNotContain(m.RecentEndToEnd(10), float.IsNaN);
        Assert.Equal(10, m.RecentEndToEnd(10).Length);
    }

    [Fact]
    public void Rounds_start_on_a_fixed_cadence_without_bursts_and_traces_follow_their_own_interval()
    {
        var interval = TimeSpan.FromMilliseconds(100);
        Assert.Equal(T0.AddMilliseconds(100), PathSchedule.Next(T0, T0.AddMilliseconds(30), interval)); // on time
        Assert.Equal(T0.AddMilliseconds(100), PathSchedule.Next(T0, T0.AddMilliseconds(99), interval)); // late timer: no drift
        Assert.Equal(T0.AddMilliseconds(1000), PathSchedule.Next(T0, T0.AddMilliseconds(1000), interval)); // a 1 s round: next one now, no catch-up
        var every = TimeSpan.FromSeconds(1);
        Assert.True(PathSchedule.TraceDue(null, T0, every, interval)); // the first round traces
        Assert.False(PathSchedule.TraceDue(T0, T0.AddMilliseconds(900), every, interval));
        Assert.True(PathSchedule.TraceDue(T0, T0.AddMilliseconds(960), every, interval)); // due a little early: still traces
        // 100 ms rounds for 10 s: ten traces, the rest end to end only
        var traces = 0;
        DateTimeOffset? last = null;
        var due = T0;
        for (var i = 0; i < 100; i++)
        {
            if (PathSchedule.TraceDue(last, due, every, interval))
            {
                traces++;
                last = due;
            }

            due = PathSchedule.Next(due, due.AddMilliseconds(3), interval);
        }

        Assert.Equal(10, traces);
    }

    [Fact]
    public void A_trace_beside_the_rounds_is_not_a_round_and_not_a_missing_reply()
    {
        var m = new PathMonitor("t", Dest);
        m.Add(new PathRound(T0, [], new HopProbe(0, Dest, 5, HopStatus.Destination)));
        m.Add(Round(1) with { EndToEnd = new HopProbe(0, null, null, HopStatus.Cancelled) });
        m.Add(new PathRound(T0.AddSeconds(2), [], new HopProbe(0, null, null, HopStatus.LocalError)));
        var s = m.Snapshot();
        Assert.Equal(2, s.Rounds); // the trace is not counted
        Assert.Equal(2, s.Epochs[^1].Rounds);
        Assert.Equal(TimelinePoint.NotProbed, s.Timeline[1].EndToEndMs);
        Assert.False(s.Timeline[1].EndToEndRound);
        Assert.Equal(TimelinePoint.NotSent, s.Timeline[2].EndToEndMs); // a probe that could not be sent stays visible
        Assert.True(s.Timeline[2].EndToEndRound);
    }

    [Fact]
    public void An_hour_at_100_ms_with_full_traces_saves_well_under_the_load_limit()
    {
        var m = new PathMonitor("t", Dest);
        for (var i = 0; i < 36_000; i++)
        {
            var hops = Enumerable.Range(1, 30).Select(ttl => new HopProbe(ttl, ttl == 30 ? Dest : R(ttl), 10.123 + ttl, ttl == 30 ? HopStatus.Destination : HopStatus.TimeExceeded)).ToList();
            m.Add(new PathRound(T0.AddMilliseconds(i * 100), hops, hops[^1] with { Ttl = 0 }));
        }

        var json = PathReports.SaveSession(new PathMonitorSettings(), [m.Snapshot()], [], T0);
        Assert.True(json.Length * 10L < PathReports.MaxSessionBytes, $"{json.Length:N0} characters per target"); // ten targets fit
        Assert.DoesNotContain("\"traced\"", json, StringComparison.Ordinal);
        Assert.DoesNotContain("measuredIntervalMs", json, StringComparison.Ordinal);
        Assert.Equal(36_000, PathReports.LoadSession(json).Targets[0].Timeline.Count);
    }

    [Theory]
    [InlineData(105.0, 100, 1000, false)]
    [InlineData(1000.0, 100, 1000, true)]
    [InlineData(null, 100, 1000, false)]
    public void A_measured_interval_longer_than_requested_is_explained(double? measured, int requested, int timeout, bool limited)
    {
        var why = PathSchedule.Limited(measured, requested, timeout);
        Assert.Equal(limited, why is not null);
        if (limited) Assert.Contains("1 s timeout", why, StringComparison.Ordinal);
    }
}

/// <summary>D-140: the prober against this computer only (loopback ICMP and TCP); nothing leaves it.</summary>
public class PathProberTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(2);

    [Fact]
    public async Task Every_path_probe_waits_for_the_process_wide_limit()
    {
        var global = (SemaphoreSlim)typeof(RouteTracer).GetField("Global", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetValue(null)!;
        var held = 0;
        try
        {
            for (; held < RouteTracer.MaxInFlight; held++) Assert.True(await global.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken)); // every slot taken
            var tracer = new RouteTracer();
            var round = tracer.ProbeAsync(new PathProbeRequest(IPAddress.Loopback, 8, TimeSpan.FromSeconds(1), TraceHops: false), TestContext.Current.CancellationToken);
            var trace = tracer.ProbeAsync(new PathProbeRequest(IPAddress.Loopback, 8, TimeSpan.FromSeconds(1), EndToEnd: false), TestContext.Current.CancellationToken);
            await Task.Delay(300, TestContext.Current.CancellationToken);
            Assert.False(round.IsCompleted); // an endpoint round of any target waits for a slot
            Assert.False(trace.IsCompleted); // and so does every hop of a route trace
            global.Release(2);
            held -= 2;
            Assert.Equal(HopStatus.Destination, (await round.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken)).EndToEnd.Status);
            Assert.Equal(HopStatus.Destination, (await trace.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken)).Hops[^1].Status);
        }
        finally
        {
            if (held > 0) global.Release(held);
        }
    }

    [Fact]
    public async Task A_round_between_traces_probes_only_the_destination()
    {
        var round = await new RouteTracer().ProbeAsync(new PathProbeRequest(IPAddress.Loopback, 30, Timeout, TraceHops: false), TestContext.Current.CancellationToken);
        Assert.Empty(round.Hops);
        Assert.False(round.Traced);
        Assert.Equal(0, round.EndToEnd.Ttl);
        Assert.True(round.EndToEnd.Status is HopStatus.Destination or HopStatus.Unsupported, $"{round.EndToEnd.Status} {round.EndToEnd.Detail}");
    }

    [Fact]
    public async Task Loopback_is_one_hop_and_answers_end_to_end()
    {
        var round = await new RouteTracer().ProbeAsync(new PathProbeRequest(IPAddress.Loopback, 30, Timeout), TestContext.Current.CancellationToken);
        var hop = Assert.Single(round.Hops); // no TTL beyond the one the destination answered is kept
        Assert.Equal((HopStatus.Destination, IPAddress.Loopback), (hop.Status, hop.Address));
        Assert.Equal((0, HopStatus.Destination), (round.EndToEnd.Ttl, round.EndToEnd.Status));
    }

    [Fact]
    public async Task Ipv6_loopback_is_probed_too()
    {
        if (!Socket.OSSupportsIPv6) Assert.Skip("IPv6 is not available on this computer.");
        var round = await new RouteTracer().ProbeAsync(new PathProbeRequest(IPAddress.IPv6Loopback, 8, Timeout), TestContext.Current.CancellationToken);
        Assert.Equal(HopStatus.Destination, Assert.Single(round.Hops).Status);
    }

    [Fact]
    public async Task Tcp_end_to_end_tells_an_open_port_from_a_closed_one()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var open = ((IPEndPoint)listener.LocalEndpoint).Port;
        var round = await new RouteTracer().ProbeAsync(new PathProbeRequest(IPAddress.Loopback, 4, Timeout, PathProbeProtocol.Tcp, open), TestContext.Current.CancellationToken);
        Assert.Equal((HopStatus.Destination, $"port {open} open"), (round.EndToEnd.Status, round.EndToEnd.Detail));

        int closed;
        using (var probe = new TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            closed = ((IPEndPoint)probe.LocalEndpoint).Port;
        }

        // Windows retries a refused connection for about 2 s before reporting it (documented in the window and D-140)
        var refused = await RouteTracer.TcpAsync(IPAddress.Loopback, closed, TimeSpan.FromSeconds(6), TestContext.Current.CancellationToken);
        Assert.Equal(HopStatus.Destination, refused.Status); // a refusal is an answer from the host, not loss
        Assert.Contains("closed (the host answered)", refused.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_cancelled_round_reports_cancellation_not_loss()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var round = await new RouteTracer().ProbeAsync(new PathProbeRequest(IPAddress.Loopback, 5, Timeout), cts.Token);
        Assert.All(round.Hops, h => Assert.Equal(HopStatus.Cancelled, h.Status));
        Assert.Equal(HopStatus.Cancelled, round.EndToEnd.Status);
        var m = new PathMonitor("t", IPAddress.Loopback);
        m.Add(round);
        Assert.Equal(0, m.Snapshot().EndToEnd.Sent);
    }
}

/// <summary>D-140: the optional per-minute history in its own SQLite file.</summary>
public sealed class PathHistoryStoreTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("ipm-paths-").FullName;

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_dir, true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public void Minutes_and_changes_are_stored_merged_queried_and_expired()
    {
        var store = new PathHistoryStore(_dir);
        var t0 = new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);
        store.Write([new PathMinute("a.test", t0, 0, "198.51.100.1", 30, 29, 290, 8, 12), new PathMinute("a.test", t0, 1, "10.0.0.1", 30, 30, 30, 1, 1)],
            [new RouteChange(t0.AddSeconds(5), 1, 2, 3, IPAddress.Parse("10.0.0.3"), IPAddress.Parse("10.0.0.4"), "Route changed: hop 3")], "a.test");
        store.Write([new PathMinute("a.test", t0, 0, "198.51.100.1", 10, 10, 50, 5, 20)], [], "a.test"); // the same minute after a restart
        store.Write([new PathMinute("b.test", t0.AddDays(-40), 0, "", 1, 0, 0, null, null)], [], "b.test");

        Assert.Equal(["a.test", "b.test"], store.Targets());
        var e2e = store.Minutes("a.test", t0, t0.AddMinutes(1)).Single(m => m.Ttl == 0);
        Assert.Equal((40, 39, 340.0, 5.0, 20.0), (e2e.Sent, e2e.Received, e2e.SumMs, e2e.MinMs!.Value, e2e.MaxMs!.Value));
        Assert.Equal("Route changed: hop 3", Assert.Single(store.Changes("a.test", t0, t0.AddHours(1))).Description);
        Assert.Empty(store.Minutes("a.test", t0.AddMinutes(1), t0.AddMinutes(2)));

        Assert.Equal(1, store.Cleanup(30, t0));
        Assert.Equal(["a.test"], store.Targets());
    }
}
