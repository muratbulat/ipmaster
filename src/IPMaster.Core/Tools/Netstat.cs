using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace IPMaster.Core.Tools;

/// <summary>The protocol of one socket (TCP or UDP).</summary>
public enum NetstatProtocol
{
    Tcp,
    Udp,
}

/// <summary>The state of a TCP socket (UDP sockets have no state and report <see cref="NetstatState.None"/>).</summary>
public enum NetstatState
{
    None,
    Listen,
    Established,
    SynSent,
    SynReceived,
    FinWait1,
    FinWait2,
    TimeWait,
    Close,
    CloseWait,
    LastAck,
    Closing,
}

/// <summary>One socket as the connection inspector sees it: protocol, local and remote endpoint, and the TCP state (for TCP).</summary>
public sealed record NetstatSocket(NetstatProtocol Protocol, string LocalAddress, int LocalPort, string? RemoteAddress, int? RemotePort, NetstatState State)
{
    public string Endpoint => LocalAddress + ":" + LocalPort;

    public string Peer => RemoteAddress is null || RemotePort is null ? "-" : RemoteAddress + ":" + RemotePort;

    public bool IsListening => State == NetstatState.Listen;

    public bool IsEstablished => State == NetstatState.Established;
}

/// <summary>
/// The connection inspector (D-125): lists the sockets of this computer, like MobaXterm's netstat tool. It reads the active TCP
/// listeners, the established TCP connections, and the active UDP endpoints from the operating system's network statistics
/// (IPGlobalProperties). Nothing is sent or changed; it is a read-only view. Local addresses are shown as IPv4 (IPv4-mapped IPv6
/// is unmapped); loopback is 127.0.0.1. The remote address of a listening socket is shown as "-" (it has no peer).
/// </summary>
public static class Netstat
{
    /// <summary>Read the active TCP and UDP sockets of this computer (listeners, established connections, UDP endpoints).</summary>
    public static IReadOnlyList<NetstatSocket> GetSockets()
    {
        var list = new List<NetstatSocket>();
        var global = IPGlobalProperties.GetIPGlobalProperties();
        foreach (var ep in global.GetActiveTcpListeners()) list.Add(new NetstatSocket(NetstatProtocol.Tcp, Addr(ep.Address), ep.Port, null, null, NetstatState.Listen));
        foreach (var ep in global.GetActiveUdpListeners()) list.Add(new NetstatSocket(NetstatProtocol.Udp, Addr(ep.Address), ep.Port, null, null, NetstatState.None));
        foreach (var c in global.GetActiveTcpConnections())
        {
            list.Add(new NetstatSocket(NetstatProtocol.Tcp, Addr(c.LocalEndPoint.Address), c.LocalEndPoint.Port, Addr(c.RemoteEndPoint.Address), c.RemoteEndPoint.Port, NetstatState.Established));
        }

        return list;
    }

    private static string Addr(IPAddress a) => a.IsIPv4MappedToIPv6 ? a.MapToIPv4().ToString() : a.ToString();

    /// <summary>The human-readable name of a TCP state (for the UI).</summary>
    public static string StateName(NetstatState s) => s.ToString();

    /// <summary>Group sockets into the three views: listening, established, and UDP endpoints.</summary>
    public static (IReadOnlyList<NetstatSocket> Listening, IReadOnlyList<NetstatSocket> Established, IReadOnlyList<NetstatSocket> Udp) Group(IReadOnlyList<NetstatSocket> sockets)
    {
        var listening = sockets.Where(s => s.IsListening).ToList();
        var established = sockets.Where(s => s.IsEstablished).ToList();
        var udp = sockets.Where(s => s.Protocol == NetstatProtocol.Udp).ToList();
        return (listening, established, udp);
    }
}