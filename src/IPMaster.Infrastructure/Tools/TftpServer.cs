using System.Net;
using System.Net.Sockets;
using System.Text;

namespace IPMaster.Infrastructure.Tools;

public sealed record TftpServerStats(long Reads, long Writes, long Errors);

/// <summary>
/// The TFTP server (D-128): a Trivial File Transfer Protocol server on UDP port 69, like MobaXterm's TFTP server. It serves files
/// (RRQ) from a directory and accepts writes (WRQ) into it. Each transfer uses a new ephemeral port for the data; the control port
/// (69) stays bound. Block size is 512 bytes (the standard); a zero-length block ends the transfer. Nothing is sent until a client
/// connects. Stopping closes the socket and releases the port.
/// </summary>
public sealed class TftpServer : IAsyncDisposable
{
    private readonly string _root;
    private readonly CancellationTokenSource _cts = new();
    private Task? _loop;
    private UdpClient? _udp;
    private long _reads;
    private long _writes;
    private long _errors;

    public TftpServerStats Stats => new(Interlocked.Read(ref _reads), Interlocked.Read(ref _writes), Interlocked.Read(ref _errors));

    public int Port => (_udp?.Client.LocalEndPoint as IPEndPoint)?.Port ?? 0;

    /// <summary>Binds the TFTP control port and starts serving. Throws <see cref="SocketException"/> on bind failure.</summary>
    public static TftpServer Start(string root, int port = 69)
    {
        var s = new TftpServer(root);
        s._udp = new UdpClient(port);
        s._loop = Task.Run(() => s.ReceiveLoopAsync());
        return s;
    }

    private TftpServer(string root) => _root = root;

    private async Task ReceiveLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            UdpReceiveResult result;
            try
            {
                result = await _udp!.ReceiveAsync(_cts.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
            {
                return;
            }

            var packet = result.Buffer;
            if (packet.Length < 2) continue;
            var op = (packet[0] << 8) | packet[1];
            if (op is 1 or 2)
            {
                var filename = Encoding.ASCII.GetString(packet, 2, packet.Length - 2).Split('\0')[0];
                var client = result.RemoteEndPoint as IPEndPoint;
                if (client is null) continue;
                var data = new UdpClient();
                try
                {
                    if (op == 1) await ReadFileAsync(data, client, filename).ConfigureAwait(false);
                    else await WriteFileAsync(data, client, filename, packet).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    Interlocked.Increment(ref _errors);
                }
                finally
                {
                    data.Close();
                }
            }
        }
    }

    private static string SafePath(string root, string filename)
    {
        var name = filename.Replace('\\', '/');
        var segments = new List<string>();
        foreach (var part in name.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part is "..") return ""; // refuse traversal
            if (part is not ".") segments.Add(part);
        }

        var full = System.IO.Path.GetFullPath(System.IO.Path.Combine(root, string.Join('/', segments)));
        var rootFull = System.IO.Path.GetFullPath(root).TrimEnd(System.IO.Path.DirectorySeparatorChar);
        return full == rootFull || full.StartsWith(rootFull + System.IO.Path.DirectorySeparatorChar, StringComparison.Ordinal) ? full : "";
    }

    private async Task ReadFileAsync(UdpClient data, IPEndPoint client, string filename)
    {
        var path = SafePath(_root, filename);
        if (path.Length == 0 || !System.IO.File.Exists(path))
        {
            await SendErrorAsync(data, client, 2, "File not found").ConfigureAwait(false);
            Interlocked.Increment(ref _errors);
            return;
        }

        var bytes = System.IO.File.ReadAllBytes(path);
        var block = 1;
        while (true)
        {
            var start = (block - 1) * 512;
            if (start >= bytes.Length)
            {
                // All real data is sent. A file whose size is a multiple of 512 (including zero) needs one final empty
                // block to terminate the transfer.
                if (bytes.Length % 512 == 0)
                {
                    await data.SendAsync([0, 2, (byte)(block >> 8), (byte)block], 4, client).ConfigureAwait(false);
                    if (!await AckOfAsync(data, block).ConfigureAwait(false)) break; // client error
                }

                break;
            }

            var count = Math.Min(512, bytes.Length - start);
            var packet = new byte[4 + count];
            packet[0] = 0; packet[1] = 2; // DATA
            packet[2] = (byte)(block >> 8); packet[3] = (byte)block;
            Buffer.BlockCopy(bytes, start, packet, 4, count);

            // TFTP is stop-and-wait: send the block, then wait for the client's ACK of THIS block before the next. A
            // duplicate or out-of-order ACK means the client wants this block again, so retransmit it.
            var acked = false;
            while (!acked)
            {
                await data.SendAsync(packet, packet.Length, client).ConfigureAwait(false);
                var resp = (await data.ReceiveAsync().ConfigureAwait(false)).Buffer;
                if (resp.Length < 4) continue; // spurious short packet: retransmit
                var op = (resp[0] << 8) | resp[1];
                if (op == 5) return; // client ERROR: abort the transfer
                if (op == 4 && ((resp[2] << 8) | resp[3]) == block) acked = true;
                // else: duplicate/out-of-order ACK -> the loop retransmits this block
            }

            block++;
        }

        Interlocked.Increment(ref _reads);
    }

    /// <summary>Wait for the client's ACK of <paramref name="block"/> after the final empty block; false on a client ERROR.</summary>
    private static async Task<bool> AckOfAsync(UdpClient data, int block)
    {
        while (true)
        {
            var resp = (await data.ReceiveAsync().ConfigureAwait(false)).Buffer;
            if (resp.Length < 4) continue;
            var op = (resp[0] << 8) | resp[1];
            if (op == 5) return false; // client ERROR
            if (op == 4 && ((resp[2] << 8) | resp[3]) == block) return true;
            return false; // not the ACK we are waiting for
        }
    }

    private async Task WriteFileAsync(UdpClient data, IPEndPoint client, string filename, byte[] request)
    {
        var path = SafePath(_root, filename);
        if (path.Length == 0)
        {
            await SendErrorAsync(data, client, 2, "File not found").ConfigureAwait(false);
            Interlocked.Increment(ref _errors);
            return;
        }

        var dir = System.IO.Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) System.IO.Directory.CreateDirectory(dir);
        await data.SendAsync(BitConverter.GetBytes((short)4), 2, client).ConfigureAwait(false); // ACK 0
        var file = new System.IO.FileStream(path, System.IO.FileMode.Create, System.IO.FileAccess.Write);
        try
        {
            while (true)
            {
                var packet = (await data.ReceiveAsync().ConfigureAwait(false)).Buffer;
                if (packet.Length < 4) break;
                var op = (packet[0] << 8) | packet[1];
                if (op == 4) // ACK
                {
                    var ackBlock = (packet[2] << 8) | packet[3];
                    if (ackBlock == 0) break; // first ACK ends the write
                    break;
                }

                if (op == 2) // DATA
                {
                    var dataBlock = (packet[2] << 8) | packet[3];
                    if (dataBlock == 0) break; // zero-length block ends the transfer
                    await file.WriteAsync(packet.AsMemory(4, packet.Length - 4)).ConfigureAwait(false);
                    var ack = new byte[4];
                    ack[0] = 0; ack[1] = 4; // ACK
                    ack[2] = (byte)(dataBlock >> 8); ack[3] = (byte)dataBlock;
                    await data.SendAsync(ack, ack.Length, client).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            file.Dispose();
        }

        Interlocked.Increment(ref _writes);
    }

    private static Task SendErrorAsync(UdpClient data, IPEndPoint client, int code, string message)
    {
        var msg = Encoding.ASCII.GetBytes(message + "\0");
        var packet = new byte[4 + msg.Length];
        packet[0] = 0; packet[1] = 5; // ERROR
        packet[2] = (byte)(code >> 8); packet[3] = (byte)code;
        Buffer.BlockCopy(msg, 0, packet, 4, msg.Length);
        return data.SendAsync(packet, packet.Length, client);
    }

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync().ConfigureAwait(false);
        _udp?.Close();
        try
        {
            if (_loop is { } loop) await loop.ConfigureAwait(false);
        }
        catch (Exception)
        {
        }
    }
}