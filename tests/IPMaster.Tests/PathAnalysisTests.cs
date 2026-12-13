using System.Net;
using IPMaster.Core.Tools;

namespace IPMaster.Tests;

/// <summary>Path MTU search (D-093). Synthetic probes only; the path statistics are in PathMonitorTests (D-140).</summary>
public class PathAnalysisTests
{
    private static Func<int, CancellationToken, Task<MtuProbe>> Path(int mtu, MtuProbe tooLarge, List<int>? sizes = null) => (size, _) =>
    {
        sizes?.Add(size);
        return Task.FromResult(size <= mtu ? MtuProbe.Reply : tooLarge);
    };

    [Fact]
    public async Task Mtu_is_found_by_binary_search_with_fragmentation_needed()
    {
        var sizes = new List<int>();
        var r = await PathMtu.DiscoverAsync(Path(1420, MtuProbe.TooBig, sizes), 1500, CancellationToken.None);
        Assert.Equal((1420, false), (r.Mtu, r.AtLeast));
        Assert.Contains("fragmentation needed", r.Evidence, StringComparison.Ordinal);
        Assert.Contains("payload 1392", r.Evidence, StringComparison.Ordinal);
        Assert.True(sizes.Count < 15, $"{sizes.Count} probes");
    }

    [Fact]
    public async Task Silent_drops_suggest_a_black_hole_and_full_mtu_is_a_lower_bound()
    {
        var hole = await PathMtu.DiscoverAsync(Path(1400, MtuProbe.NoReply), 1500, CancellationToken.None);
        Assert.Equal(1400, hole.Mtu);
        Assert.Contains("black hole", hole.Evidence, StringComparison.Ordinal);
        var full = await PathMtu.DiscoverAsync(Path(1500, MtuProbe.TooBig), 1500, CancellationToken.None);
        Assert.Equal((1500, true), (full.Mtu, full.AtLeast));
    }

    [Fact]
    public async Task Jumbo_frames_are_measured_up_to_the_largest_size_and_exact_is_told_from_a_lower_bound()
    {
        var jumbo = await PathMtu.DiscoverAsync(Path(9000, MtuProbe.TooBig), 9216, CancellationToken.None);
        Assert.Equal((9000, true, 9216, 8972), (jumbo.Mtu, jumbo.Exact, jumbo.MaxTested, jumbo.PayloadBytes)); // exact: 9,001 was refused
        Assert.True(jumbo.Probes < 20, $"{jumbo.Probes} probes");
        var bound = await PathMtu.DiscoverAsync(Path(9216, MtuProbe.TooBig), 9000, CancellationToken.None);
        Assert.Equal((9000, false, true, 9000), (bound.Mtu, bound.Exact, bound.AtLeast, bound.MaxTested)); // the largest size answered: at least
        var none = await PathMtu.DiscoverAsync((_, _) => Task.FromResult(MtuProbe.NoReply), 1500, CancellationToken.None);
        Assert.Equal((false, 1500), (none.Exact, none.MaxTested));
        Assert.Null(none.PayloadBytes);
    }

    [Fact]
    public async Task No_answer_at_all_is_unknown_not_a_number()
    {
        var r = await PathMtu.DiscoverAsync((_, _) => Task.FromResult(MtuProbe.NoReply), 1500, CancellationToken.None);
        Assert.Null(r.Mtu);
        Assert.Contains("does not answer pings", r.Evidence, StringComparison.Ordinal);
        var e = await PathMtu.DiscoverAsync((_, _) => Task.FromResult(MtuProbe.Error), 1500, CancellationToken.None);
        Assert.Null(e.Mtu);
    }

    [Fact]
    public void The_mtu_probe_payload_has_the_exact_length_and_is_never_all_zero()
    {
        // D-131: all-zero echo payloads went unanswered in bursts on a Windows host; the length is what the probe measures
        var p = IPMaster.Infrastructure.Tools.PathProbes.Payload(1472);
        Assert.Equal(1472, p.Length);
        Assert.Equal("abcdefghijklmnopqrstuvwab"u8.ToArray(), p[..25]);
        Assert.DoesNotContain((byte)0, p);
    }
    [Fact]
    public async Task Real_dont_fragment_ping_on_loopback()
    {
        // loopback only: nothing leaves the computer
        var r = await IPMaster.Infrastructure.Tools.PathProbes.MtuProbeAsync(IPAddress.Loopback, 1500, TimeSpan.FromSeconds(2), CancellationToken.None);
        if (r == MtuProbe.Error) return; // platform without raw ICMP (unprivileged Linux/macOS)
        Assert.Equal(MtuProbe.Reply, r);
        Assert.Equal(MtuProbe.Error, await IPMaster.Infrastructure.Tools.PathProbes.MtuProbeAsync(IPAddress.IPv6Loopback, 1500, TimeSpan.FromSeconds(2), CancellationToken.None));
    }

    [Fact]
    public async Task One_lost_probe_is_retried_and_does_not_shrink_the_mtu()
    {
        var lostOnce = new HashSet<int>();
        Task<MtuProbe> Flaky(int size, CancellationToken _)
        {
            if (size <= 1500 && size > 1000 && lostOnce.Add(size)) return Task.FromResult(MtuProbe.NoReply); // first try of each large size is lost
            return Task.FromResult(size <= 1500 ? MtuProbe.Reply : MtuProbe.TooBig);
        }

        Assert.Equal(1500, (await PathMtu.DiscoverAsync(Flaky, 1500, CancellationToken.None)).Mtu);
    }
}
