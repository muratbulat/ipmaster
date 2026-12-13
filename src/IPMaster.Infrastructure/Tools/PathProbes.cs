using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using IPMaster.Core.Tools;

namespace IPMaster.Infrastructure.Tools;

/// <summary>Don't-fragment ICMP echo for path MTU discovery (D-093). IPv4 only; on platforms where .NET can only use the
/// system ping utility with its default payload (unprivileged Linux/macOS, D-067) the probe reports <see cref="MtuProbe.Error"/>.</summary>
public static class PathProbes
{
    /// <summary>
    /// The echo payload: the repeating "abcdefghijklmnopqrstuvw" of the system ping utility, not zeros. Measured on a Windows 11
    /// host (D-131): all-zero 1,472-byte payloads to 127.0.0.1 went unanswered in bursts (59 of 1,200, while the patterned
    /// payload sent a millisecond later in the same pair was answered: 0 of 1,500 lost), so a zero payload could report a
    /// false "no reply" and a wrong path MTU. The length — what the MTU probe measures — is unchanged.
    /// </summary>
    internal static byte[] Payload(int length)
    {
        var buffer = new byte[length];
        for (var i = 0; i < buffer.Length; i++) buffer[i] = (byte)('a' + (i % 23));
        return buffer;
    }

    public static async Task<MtuProbe> MtuProbeAsync(IPAddress destination, int packetSize, TimeSpan timeout, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(destination);
        if (destination.AddressFamily != AddressFamily.InterNetwork || packetSize < PathMtu.IcmpOverhead) return MtuProbe.Error;
        using var ping = new Ping();
        try
        {
            var reply = await ping.SendPingAsync(destination, timeout, Payload(packetSize - PathMtu.IcmpOverhead), new PingOptions(128, dontFragment: true), ct).ConfigureAwait(false);
            return reply.Status switch
            {
                IPStatus.Success => MtuProbe.Reply,
                IPStatus.PacketTooBig => MtuProbe.TooBig,
                _ => MtuProbe.NoReply,
            };
        }
        catch (Exception ex) when (ex is PingException or PlatformNotSupportedException or InvalidOperationException)
        {
            return MtuProbe.Error;
        }
    }
}
