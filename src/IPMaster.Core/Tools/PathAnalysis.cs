using System.Net;

namespace IPMaster.Core.Tools;

public enum MtuProbe
{
    /// <summary>The packet arrived and was answered.</summary>
    Reply,

    /// <summary>"Fragmentation needed" (DF set, packet too big), locally or from a router.</summary>
    TooBig,

    /// <summary>No answer within the timeout.</summary>
    NoReply,

    /// <summary>The probe could not be sent (unsupported platform, local error).</summary>
    Error,
}

public sealed record PathMtuResult(int? Mtu, bool AtLeast, int Probes, string Evidence);

/// <summary>
/// Path MTU discovery with "don't fragment" pings (D-093): binary search on the IPv4 packet size between
/// <see cref="Minimum"/> and the start size. "Fragmentation needed" is evidence; silent loss of only the large packets
/// suggests a PMTU black hole (the router's ICMP message is filtered). No reply at any size: unknown, never guessed.
/// </summary>
public static class PathMtu
{
    public const int Minimum = 576;
    public const int IcmpOverhead = 28; // IPv4 header 20 + ICMP echo header 8

    public static async Task<PathMtuResult> DiscoverAsync(Func<int, CancellationToken, Task<MtuProbe>> probe, int startSize, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(probe);
        var probes = 0;
        var tooBig = false;
        var silent = false;

        async Task<MtuProbe> Try(int size)
        {
            // one retry on silence: a single lost ping must not shrink the MTU
            for (var attempt = 0; ; attempt++)
            {
                probes++;
                var r = await probe(size, ct).ConfigureAwait(false);
                if (r != MtuProbe.NoReply || attempt == 1) return r;
            }
        }

        var high = Math.Max(startSize, Minimum);
        var first = await Try(high).ConfigureAwait(false);
        if (first == MtuProbe.Error) return new(null, false, probes, "The probe could not be sent (don't-fragment pings are not supported here).");
        if (first == MtuProbe.Reply) return new(high, true, probes, $"A {high}-byte packet with don't-fragment set was answered: the path MTU is at least {high} bytes (the largest size tested).");
        var low = Minimum;
        var small = await Try(low).ConfigureAwait(false);
        if (small != MtuProbe.Reply)
        {
            return new(null, false, probes, small == MtuProbe.TooBig
                ? $"Even {low}-byte packets were refused as too big: check the local interface."
                : "The destination does not answer pings (even small ones): the path MTU cannot be measured with ICMP.");
        }

        tooBig |= first == MtuProbe.TooBig;
        silent |= first == MtuProbe.NoReply;
        while (high - low > 1)
        {
            var mid = (low + high) / 2;
            var r = await Try(mid).ConfigureAwait(false);
            if (r == MtuProbe.Reply) low = mid;
            else
            {
                high = mid;
                tooBig |= r == MtuProbe.TooBig;
                silent |= r == MtuProbe.NoReply;
            }
        }

        var evidence = tooBig && !silent
            ? "Larger packets were refused with 'fragmentation needed'."
            : silent && !tooBig
                ? "Larger packets were dropped silently (no 'fragmentation needed' message): a possible PMTU black hole, or a firewall dropping large ICMP."
                : "Larger packets were refused or dropped.";
        return new(low, false, probes, $"Path MTU {low} bytes (largest don't-fragment packet answered; ping payload {low - IcmpOverhead} bytes). {evidence}");
    }
}
