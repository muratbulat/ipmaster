using System.Net;
using System.Net.Sockets;
using System.Text;

namespace IPMaster.Infrastructure.Tools;

public sealed record TelnetServerStats(long Connections, long BytesRead, int Active);

/// <summary>
/// The Telnet server (D-129): a simple Telnet server, like MobaXterm's Telnet server. It listens on a TCP port, sends a banner on
/// each connection, and reads the client's input (echoing a prompt). It is a basic shell-less server: it does not run commands, it
/// only reports the connection and the received text. Stopping closes every socket and releases the port.
/// </summary>
public sealed class TelnetServer : IAsyncDisposable
{
    private readonly string _banner;
    private readonly CancellationTokenSource _cts = new();
    private readonly List<Task> _loops = [];
    private readonly Dictionary<TcpClient, Task?> _clients = [];
    private readonly Lock _gate = new();
    private TcpListener? _tcp;
    private long _connections;
    private long _bytesRead;

    public TelnetServerStats Stats
    {
        get
        {
            int active;
            lock (_gate) active = _clients.Count;
            return new TelnetServerStats(Interlocked.Read(ref _connections), Interlocked.Read(ref _bytesRead), active);
        }
    }

    public int Port => (_tcp?.LocalEndpoint as IPEndPoint)?.Port ?? 0;

    /// <summary>Binds the Telnet port and starts serving. Throws <see cref="SocketException"/> on bind failure.</summary>
    public static TelnetServer Start(string banner, int port = 23)
    {
        var s = new TelnetServer(banner);
        try
        {
            s._tcp = new TcpListener(IPAddress.Any, port) { ExclusiveAddressUse = OperatingSystem.IsWindows() };
            s._tcp.Start(16);
            s._loops.Add(Task.Run(s.AcceptLoopAsync));
            return s;
        }
        catch
        {
            s._tcp?.Stop();
            throw;
        }
    }

    private TelnetServer(string banner)
    {
        _banner = banner;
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

            lock (_gate) _clients.Add(client, null);
            Interlocked.Increment(ref _connections);
            var task = Task.Run(() => ConnectionAsync(client));
            lock (_gate)
            {
                if (_clients.ContainsKey(client)) _clients[client] = task;
            }
        }
    }

    private async Task ConnectionAsync(TcpClient client)
    {
        var buffer = new byte[4096];
        try
        {
            var stream = client.GetStream();
            var banner = Encoding.ASCII.GetBytes(_banner + "\r\n");
            await stream.WriteAsync(banner, _cts.Token).ConfigureAwait(false);
            while (!_cts.IsCancellationRequested)
            {
                var n = await stream.ReadAsync(buffer, _cts.Token).ConfigureAwait(false);
                if (n == 0) break;
                Interlocked.Add(ref _bytesRead, n);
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
        _cts.Dispose();
    }
}