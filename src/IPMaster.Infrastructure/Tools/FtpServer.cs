using System.Net;
using System.Net.Sockets;
using System.Text;

namespace IPMaster.Infrastructure.Tools;

public sealed record FtpServerStats(long Connections, long Lists, long Transfers, long Errors, int Active);

/// <summary>
/// The FTP server (D-131): a minimal FTP server, like MobaXterm's FTP server. It listens on a TCP port, accepts a control
/// connection (USER/PASS/PASV/LIST/RETR), and serves files from a directory over a passive data connection. It lists the directory
/// (Unix LIST format) and downloads files (RETR). Nothing is sent until a client connects. Stopping closes every socket and
/// releases the port.
/// </summary>
public sealed class FtpServer : IAsyncDisposable
{
    private readonly string _root;
    private readonly CancellationTokenSource _cts = new();
    private readonly List<Task> _loops = [];
    private readonly object _gate = new();
    private readonly HashSet<TcpClient> _clients = [];
    private TcpListener? _tcp;
    private long _connections;
    private long _lists;
    private long _transfers;
    private long _errors;

    public FtpServerStats Stats
    {
        get
        {
            int active;
            lock (_gate) active = _clients.Count;
            return new FtpServerStats(Interlocked.Read(ref _connections), Interlocked.Read(ref _lists), Interlocked.Read(ref _transfers), Interlocked.Read(ref _errors), active);
        }
    }

    public int Port => (_tcp?.LocalEndpoint as IPEndPoint)?.Port ?? 0;

    /// <summary>Binds the FTP port and starts serving. Throws <see cref="SocketException"/> on bind failure.</summary>
    public static FtpServer Start(string root, int port = 21)
    {
        var s = new FtpServer(root);
        s._tcp = new TcpListener(IPAddress.Any, port) { ExclusiveAddressUse = OperatingSystem.IsWindows() };
        s._tcp.Start(16);
        s._loops.Add(Task.Run(s.AcceptLoopAsync));
        return s;
    }

    private FtpServer(string root) => _root = root;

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

            lock (_gate) _clients.Add(client);
            Interlocked.Increment(ref _connections);
            _ = Task.Run(() => ConnectionAsync(client));
        }
    }

    private async Task ConnectionAsync(TcpClient client)
    {
        var buffer = new byte[4096];
        // The passive data connection belongs to THIS control connection only. Keeping it a local (not an instance field)
        // prevents two simultaneous clients from overwriting each other's data socket.
        TcpClient? data = null;
        try
        {
            var stream = client.GetStream();
            await SendAsync(stream, "220 IPMaster FTP server ready\r\n").ConfigureAwait(false);
            var pending = new System.Text.StringBuilder();
            while (!_cts.IsCancellationRequested)
            {
                var n = await stream.ReadAsync(buffer, _cts.Token).ConfigureAwait(false);
                if (n == 0) break;
                // FTP commands are line-oriented; a single read can carry a partial line, one line, or several. Buffer the
                // bytes and process only the complete lines, keeping any trailing partial line for the next read.
                pending.Append(Encoding.ASCII.GetString(buffer, 0, n));
                var text = pending.ToString();
                var lastBreak = Math.Max(text.LastIndexOf("\r\n", StringComparison.Ordinal), text.LastIndexOf('\n'));
                if (lastBreak < 0) continue; // no complete line yet
                var complete = text[..lastBreak];
                var consumed = lastBreak + 1; // skip the line's final '\n'; a preceding '\r' stays in `complete` and is trimmed
                pending.Clear().Append(text[consumed..]);
                foreach (var raw in complete.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries))
                {
                    var command = raw.TrimEnd('\r', '\n');
                    if (command.Length == 0) continue;
                    var verb = command.Split(' ')[0].ToUpperInvariant();
                    var arg = command.Length > verb.Length + 1 ? command[(verb.Length + 1)..] : "";
                    switch (verb)
                    {
                        case "USER":
                            await SendAsync(stream, "331 Username ok, send password\r\n").ConfigureAwait(false);
                            break;
                        case "PASS":
                            await SendAsync(stream, "230 Login ok\r\n").ConfigureAwait(false);
                            break;
                        case "TYPE":
                            await SendAsync(stream, "200 Type set to I\r\n").ConfigureAwait(false);
                            break;
                        case "PWD":
                            await SendAsync(stream, "257 \"/\" is the current directory\r\n").ConfigureAwait(false);
                            break;
                        case "CWD":
                            await SendAsync(stream, arg.Length == 0 ? "250 Directory changed to /\r\n" : "550 No such directory\r\n").ConfigureAwait(false);
                            break;
                        case "PASV":
                            if (data is { } old) old.Close();
                            var passive = new TcpClient();
                            await passive.ConnectAsync(IPAddress.Loopback, 0).ConfigureAwait(false);
                            var dataPort = ((IPEndPoint)passive.Client.LocalEndPoint!).Port;
                            await SendAsync(stream, "227 Entering Passive Mode (127,0,0,1," + (dataPort / 256) + "," + (dataPort % 256) + ")\r\n").ConfigureAwait(false);
                            data = passive;
                            break;
                        case "LIST":
                            await ListDirectoryAsync(stream, data).ConfigureAwait(false);
                            break;
                        case "RETR":
                            await DownloadFileAsync(stream, arg, data).ConfigureAwait(false);
                            break;
                        case "QUIT":
                            await SendAsync(stream, "221 Goodbye\r\n").ConfigureAwait(false);
                            return;
                        default:
                            await SendAsync(stream, "502 Command not implemented\r\n").ConfigureAwait(false);
                            break;
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException or SocketException)
        {
        }
        finally
        {
            data?.Close();
            lock (_gate) _clients.Remove(client);
            client.Dispose();
        }
    }

    private async Task ListDirectoryAsync(Stream stream, TcpClient? data)
    {
        if (data is null)
        {
            await SendAsync(stream, "425 Use PASV first\r\n").ConfigureAwait(false);
            return;
        }

        var listing = new StringBuilder();
        try
        {
            foreach (var dir in Directory.GetDirectories(_root))
            {
                var name = Path.GetFileName(dir);
                listing.AppendLine("drwxr-xr-x   2 user     user         4096 Jan  1 00:00 " + name);
            }

            foreach (var file in Directory.GetFiles(_root))
            {
                var name = Path.GetFileName(file);
                var size = new FileInfo(file).Length;
                listing.AppendLine("-rw-r--r--   1 user     user       " + size.ToString("D", System.Globalization.CultureInfo.InvariantCulture) + " Jan  1 00:00 " + name);
            }
        }
        catch (Exception)
        {
            Interlocked.Increment(ref _errors);
            return;
        }

        try
        {
            var bytes = Encoding.ASCII.GetBytes(listing.ToString());
            await data.GetStream().WriteAsync(bytes).ConfigureAwait(false);
            Interlocked.Increment(ref _lists);
            await SendAsync(stream, "226 Directory send OK\r\n").ConfigureAwait(false);
        }
        catch (Exception)
        {
            Interlocked.Increment(ref _errors);
            await SendAsync(stream, "451 Transfer failed\r\n").ConfigureAwait(false);
        }
        finally
        {
            data.Close();
        }
    }

    private async Task DownloadFileAsync(Stream stream, string name, TcpClient? data)
    {
        if (data is null)
        {
            await SendAsync(stream, "425 Use PASV first\r\n").ConfigureAwait(false);
            return;
        }

        var path = SafePath(name);
        if (path.Length == 0 || !File.Exists(path))
        {
            await SendAsync(stream, "550 No such file\r\n").ConfigureAwait(false);
            return;
        }

        try
        {
            using var file = File.OpenRead(path);
            var buffer = new byte[8192];
            int read;
            while ((read = await file.ReadAsync(buffer).ConfigureAwait(false)) > 0)
                await data.GetStream().WriteAsync(buffer.AsMemory(0, read)).ConfigureAwait(false);
            Interlocked.Increment(ref _transfers);
            await SendAsync(stream, "226 Transfer complete\r\n").ConfigureAwait(false);
        }
        catch (Exception)
        {
            Interlocked.Increment(ref _errors);
            await SendAsync(stream, "451 Transfer failed\r\n").ConfigureAwait(false);
        }
        finally
        {
            data.Close();
        }
    }

    private string SafePath(string name)
    {
        var clean = name.Replace('\\', '/');
        var segments = new List<string>();
        foreach (var part in clean.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part is "..") return ""; // refuse traversal
            if (part is not ".") segments.Add(part);
        }

        var full = Path.GetFullPath(Path.Combine(_root, string.Join('/', segments)));
        var rootFull = Path.GetFullPath(_root).TrimEnd(Path.DirectorySeparatorChar);
        return full == rootFull || full.StartsWith(rootFull + Path.DirectorySeparatorChar, StringComparison.Ordinal) ? full : "";
    }

    private static async Task SendAsync(Stream stream, string text)
    {
        await stream.WriteAsync(Encoding.ASCII.GetBytes(text));
    }

    public async ValueTask DisposeAsync()
    {
        if (_cts.IsCancellationRequested) return;
        await _cts.CancelAsync().ConfigureAwait(false);
        _tcp?.Stop();
        Task[] loops;
        lock (_gate)
        {
            foreach (var c in _clients) c.Dispose();
            loops = [.. _loops];
        }

        await Task.WhenAll(loops).ConfigureAwait(false);
        _cts.Dispose();
    }
}