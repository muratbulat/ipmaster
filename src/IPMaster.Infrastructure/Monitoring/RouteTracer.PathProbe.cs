using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using IPMaster.Core.Tools;

namespace IPMaster.Infrastructure.Monitoring;

/// <summary>
/// Network Path Monitor probes (D-140). Hops: ICMP echo with increasing TTL (IPv4 TTL, IPv6 hop limit), several TTLs in flight at
/// once (<see cref="PathProbeRequest.Parallelism"/>, and at most <see cref="MaxInFlight"/> for the whole process); no TTL beyond one
/// that the destination answered is started. End to end: the destination's echo reply, or a TCP connection to a port. Every
/// outcome is typed: a timeout is not an error, and an error on this computer is not loss.
/// </summary>
public sealed partial class RouteTracer : IPathProber
{
    /// <summary>Probes in flight across every target and window.</summary>
    public const int MaxInFlight = 64;

    private static readonly SemaphoreSlim Global = new(MaxInFlight, MaxInFlight);

    public async Task<PathRound> ProbeAsync(PathProbeRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var at = DateTimeOffset.UtcNow;
        if (!request.TraceHops) return new PathRound(at, [], await EndToEndAsync(request, cancellationToken).ConfigureAwait(false));
        var maxHops = Math.Clamp(request.MaxHops, 1, 64);
        var results = new HopProbe?[maxHops + 1];
        var reached = int.MaxValue; // lowest TTL the destination answered
        using var local = new SemaphoreSlim(Math.Clamp(request.Parallelism, 1, 32));
        var tasks = new List<Task>(maxHops);
        for (var ttl = 1; ttl <= maxHops; ttl++)
        {
            try
            {
                await local.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            if (ttl > Volatile.Read(ref reached))
            {
                local.Release();
                break;
            }

            var t = ttl;
            tasks.Add(Task.Run(async () =>
            {
                try
                {
                    var p = await IcmpAsync(request.Destination, t, request.Timeout, cancellationToken).ConfigureAwait(false);
                    results[t] = p;
                    if (p.Status == HopStatus.Destination)
                    {
                        int seen;
                        while (t < (seen = Volatile.Read(ref reached)) && Interlocked.CompareExchange(ref reached, t, seen) != seen)
                        {
                        }
                    }
                }
                finally
                {
                    local.Release();
                }
            }, CancellationToken.None));
        }

        await Task.WhenAll(tasks).ConfigureAwait(false);
        var last = reached == int.MaxValue ? maxHops : reached;
        var hops = Enumerable.Range(1, last).Select(t => results[t] ?? new HopProbe(t, null, null, HopStatus.Cancelled)).ToList();
        // nothing could be sent (no network, unsupported platform): end to end is not sent either, never loss
        var endToEnd = !request.EndToEnd
            ? new HopProbe(0, null, null, HopStatus.Cancelled, "not probed in this trace: the end-to-end rounds measure the destination")
            : hops.Count > 0 && hops.All(h => h.Status is HopStatus.LocalError or HopStatus.Unsupported)
            ? hops[0] with { Ttl = 0 }
            : request.Protocol == PathProbeProtocol.Tcp
            ? await TcpAsync(request.Destination, request.TcpPort, request.Timeout, cancellationToken).ConfigureAwait(false)
            : reached != int.MaxValue
                ? hops[reached - 1] with { Ttl = 0 }
                : new HopProbe(0, null, null, cancellationToken.IsCancellationRequested ? HopStatus.Cancelled : HopStatus.NoReply,
                    $"no echo reply within {maxHops} {(maxHops == 1 ? "hop" : "hops")}");
        return new PathRound(at, hops, endToEnd);
    }

    /// <summary>
    /// A round between route traces (D-144): one probe to the destination only. ICMP: an echo with the usual hop limit (128);
    /// an answer from a router instead (time exceeded, unreachable) means the destination did not answer, which is loss.
    /// </summary>
    private static async Task<HopProbe> EndToEndAsync(PathProbeRequest request, CancellationToken ct)
    {
        if (request.Protocol == PathProbeProtocol.Tcp) return await TcpAsync(request.Destination, request.TcpPort, request.Timeout, ct).ConfigureAwait(false);
        var p = await IcmpAsync(request.Destination, 128, request.Timeout, ct).ConfigureAwait(false);
        return p.Status is HopStatus.TimeExceeded or HopStatus.Unreachable
            ? new HopProbe(0, null, null, HopStatus.NoReply, $"answered by {p.Address?.ToString() ?? "a router"} instead of the destination ({p.Status})")
            : p with { Ttl = 0 };
    }

    internal static async Task<HopProbe> IcmpAsync(IPAddress destination, int ttl, TimeSpan timeout, CancellationToken ct)
    {
        try
        {
            await Global.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return new HopProbe(ttl, null, null, HopStatus.Cancelled);
        }

        try
        {
            using var ping = new Ping();
            // default payload: the only one the system ping utility (unprivileged Linux/macOS) can send (D-067)
            var reply = await ping.SendPingAsync(destination, timeout, null, new PingOptions(ttl, false), ct).ConfigureAwait(false);
            var from = reply.Address is { } a && !a.Equals(IPAddress.Any) && !a.Equals(IPAddress.IPv6Any) ? a : null;
            double? rtt = reply.Status == IPStatus.Success || from is not null ? reply.RoundtripTime : null;
            // shortcut: the ping-utility fallback (unprivileged Linux/macOS) reports 0 ms for time-exceeded replies; treated as unknown, verify on a Linux run
            if (!OperatingSystem.IsWindows() && reply.Status != IPStatus.Success && rtt == 0) rtt = null;
            if (from is not null && reply.Status != IPStatus.Success && IsLocal(from)) from = null; // "unreachable" generated by this computer's own stack
            return reply.Status switch
            {
                IPStatus.Success => new HopProbe(ttl, from ?? destination, rtt, HopStatus.Destination),
                IPStatus.TtlExpired or IPStatus.TimeExceeded or IPStatus.TtlReassemblyTimeExceeded => new HopProbe(ttl, from, rtt, HopStatus.TimeExceeded),
                IPStatus.TimedOut => new HopProbe(ttl, null, null, HopStatus.NoReply),
                IPStatus.DestinationHostUnreachable or IPStatus.DestinationNetworkUnreachable or IPStatus.DestinationProtocolUnreachable or IPStatus.DestinationPortUnreachable
                    or IPStatus.DestinationScopeMismatch or IPStatus.DestinationUnreachable =>
                    from is not null
                        ? new HopProbe(ttl, from, rtt, HopStatus.Unreachable, reply.Status.ToString())
                        : new HopProbe(ttl, null, null, HopStatus.LocalError, reply.Status.ToString()), // reported by this computer's stack
                _ => new HopProbe(ttl, from, null, HopStatus.LocalError, reply.Status.ToString()),
            };
        }
        catch (OperationCanceledException)
        {
            return new HopProbe(ttl, null, null, HopStatus.Cancelled);
        }
        catch (PlatformNotSupportedException ex)
        {
            return new HopProbe(ttl, null, null, HopStatus.Unsupported, ex.Message);
        }
        catch (PingException ex)
        {
            return new HopProbe(ttl, null, null, HopStatus.LocalError, ex.InnerException?.Message ?? ex.Message);
        }
        catch (InvalidOperationException ex)
        {
            return new HopProbe(ttl, null, null, HopStatus.LocalError, ex.Message);
        }
        finally
        {
            Global.Release();
        }
    }

    private static (DateTime At, HashSet<IPAddress> Addresses) _local = (DateTime.MinValue, []);

    /// <summary>An address of this computer (cached for 30 s): an error it reports is a local error, not a router's answer.</summary>
    private static bool IsLocal(IPAddress address)
    {
        var cache = _local;
        if (DateTime.UtcNow - cache.At > TimeSpan.FromSeconds(30))
        {
            var set = new HashSet<IPAddress>();
            try
            {
                foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
                {
                    foreach (var u in nic.GetIPProperties().UnicastAddresses) set.Add(u.Address);
                }
            }
            catch (NetworkInformationException)
            {
                // unknown: nothing is treated as local
            }

            _local = cache = (DateTime.UtcNow, set);
        }

        return cache.Addresses.Contains(address) && !IPAddress.IsLoopback(address);
    }

    /// <summary>A TCP connection: accepted or refused both mean the destination answered; it is closed at once (nothing is sent).</summary>
    internal static async Task<HopProbe> TcpAsync(IPAddress destination, int port, TimeSpan timeout, CancellationToken ct)
    {
        using var socket = new Socket(destination.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout);
        var watch = Stopwatch.StartNew();
        try
        {
            await socket.ConnectAsync(new IPEndPoint(destination, port), limit.Token).ConfigureAwait(false);
            return new HopProbe(0, destination, watch.Elapsed.TotalMilliseconds, HopStatus.Destination, $"port {port} open");
        }
        catch (OperationCanceledException)
        {
            return ct.IsCancellationRequested ? new HopProbe(0, null, null, HopStatus.Cancelled) : new HopProbe(0, null, null, HopStatus.NoReply, $"no answer on port {port}");
        }
        catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionRefused)
        {
            return new HopProbe(0, destination, watch.Elapsed.TotalMilliseconds, HopStatus.Destination, $"port {port} closed (the host answered)");
        }
        catch (SocketException ex) when (ex.SocketErrorCode is SocketError.TimedOut)
        {
            return new HopProbe(0, null, null, HopStatus.NoReply, $"no answer on port {port}");
        }
        catch (SocketException ex) when (ex.SocketErrorCode is SocketError.HostUnreachable or SocketError.NetworkUnreachable)
        {
            return new HopProbe(0, null, null, HopStatus.NoReply, "host or network unreachable: " + ex.Message); // the destination did not answer: loss
        }
        catch (SocketException ex)
        {
            return new HopProbe(0, null, null, HopStatus.LocalError, ex.Message);
        }
    }
}
