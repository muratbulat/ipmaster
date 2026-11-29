using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;
using IPMaster.Core.Tools;

namespace IPMaster.Infrastructure.Tools;

public sealed record HttpServerListenOptions
{
    public IPAddress Address { get; init; } = IPAddress.Any;

    /// <summary>0 = any free port (tests).</summary>
    public int Port { get; init; } = 8080;

    public int QueueCapacity { get; init; } = 10_000;

    public int MaxConnections { get; init; } = 64;

    /// <summary>The largest Content-Length body kept; larger requests are skipped and counted.</summary>
    public int MaxRequestBytes { get; init; } = 1024 * 1024;

    /// <summary>A connection that sends nothing for this long is closed.</summary>
    public TimeSpan IdleTimeout { get; init; } = TimeSpan.FromMinutes(10);
}

public sealed record HttpServerStats(long Received, long Dropped, long Oversized, int Connections, long RejectedConnections);

/// <summary>
/// HTTP server: a TCP listener that accepts clients, splits each stream into whole requests (request line, headers and the
/// Content-Length body) and feeds them to one bounded queue; when the consumer falls behind, new requests are dropped and
/// counted. Nothing is answered, stored or forwarded. Stopping closes every socket so the port is released immediately.
/// </summary>
public sealed class HttpServerReceiver : IAsyncDisposable
{
    private readonly HttpServerListenOptions _o;
    private readonly Channel<HttpRequestReceived> _queue;
    private readonly CancellationTokenSource _cts = new();
    private readonly List<Task> _loops = [];
    private readonly Dictionary<TcpClient, Task?> _clients = [];
    private readonly Lock _gate = new();
    private TcpListener? _tcp;
    private long _received;
    private long _dropped;
    private long _oversized;
    private long _rejected;

    private HttpServerReceiver(HttpServerListenOptions o)
    {
        _o = o;
        _queue = Channel.CreateBounded<HttpRequestReceived>(new BoundedChannelOptions(Math.Max(1, o.QueueCapacity)) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
    }

    public ChannelReader<HttpRequestReceived> Requests => _queue.Reader;

    public int Port => (_tcp?.LocalEndpoint as IPEndPoint)?.Port ?? 0;

    public HttpServerStats Stats
    {
        get
        {
            int connections;
            lock (_gate) connections = _clients.Count;
            return new HttpServerStats(Interlocked.Read(ref _received), Interlocked.Read(ref _dropped), Interlocked.Read(ref _oversized), connections, Interlocked.Read(ref _rejected));
        }
    }

    /// <summary>Binds the listener; throws <see cref="SocketException"/> (e.g. AddressAlreadyInUse, AccessDenied) with nothing left bound.</summary>
    public static HttpServerReceiver Start(HttpServerListenOptions o)
    {
        ArgumentNullException.ThrowIfNull(o);
        var r = new HttpServerReceiver(o);
        try
        {
            r._tcp = new TcpListener(o.Address, o.Port) { ExclusiveAddressUse = OperatingSystem.IsWindows() };
            if (o.Address.Equals(IPAddress.IPv6Any)) r._tcp.Server.DualMode = true;
            r._tcp.Start(16);
            r._loops.Add(Task.Run(r.AcceptLoopAsync));
            return r;
        }
        catch
        {
            r._tcp?.Stop();
            throw;
        }
    }

    private void Enqueue(ReadOnlySpan<byte> raw, EndPoint? from)
    {
        Interlocked.Increment(ref _received);
        var client = from is IPEndPoint ep ? (ep.Address.IsIPv4MappedToIPv6 ? ep.Address.MapToIPv4() : ep.Address).ToString() : "?";
        var req = HttpRequestParser.Parse(raw, DateTime.UtcNow, client);
        if (!_queue.Writer.TryWrite(req)) Interlocked.Increment(ref _dropped);
    }

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _tcp!.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
            {
                return;
            }

            lock (_gate)
            {
                if (_clients.Count >= _o.MaxConnections)
                {
                    Interlocked.Increment(ref _rejected);
                    client.Dispose();
                    continue;
                }

                _clients.Add(client, null);
            }

            var task = Task.Run(() => ConnectionAsync(client));
            lock (_gate)
            {
                if (_clients.ContainsKey(client)) _clients[client] = task; // removed again when the connection ends: the set stays bounded
            }
        }
    }

    private async Task ConnectionAsync(TcpClient client)
    {
        var decoder = new HttpRequestDecoder(_o.MaxRequestBytes);
        var buffer = new byte[16 * 1024];
        try
        {
            // inside the try: shutdown can dispose the client before this task starts (Client is then null)
            var from = client.Client?.RemoteEndPoint ?? throw new ObjectDisposedException(nameof(TcpClient));
            var stream = client.GetStream();
            while (!_cts.IsCancellationRequested)
            {
                using var idle = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                idle.CancelAfter(_o.IdleTimeout);
                var n = await stream.ReadAsync(buffer, idle.Token).ConfigureAwait(false);
                if (n == 0) break;
                var before = decoder.Oversized;
                foreach (var frame in decoder.Push(buffer.AsSpan(0, n))) Enqueue(frame, from);
                Interlocked.Add(ref _oversized, decoder.Oversized - before);
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException or SocketException)
        {
        }
        finally
        {
            lock (_gate) _clients.Remove(client);
            client.Dispose();
        }
    }

    /// <summary>Stops the listener, closes all connections and waits for every loop; the port is free when this returns.</summary>
    public async ValueTask DisposeAsync()
    {
        if (_cts.IsCancellationRequested) return;
        await _cts.CancelAsync().ConfigureAwait(false);
        _tcp?.Stop();
        Task[] loops;
        lock (_gate)
        {
            foreach (var c in _clients.Keys) c.Dispose();
            loops = [.. _loops, .. _clients.Values.OfType<Task>()];
        }

        await Task.WhenAll(loops).ConfigureAwait(false);
        _queue.Writer.TryComplete();
        _cts.Dispose();
    }
}