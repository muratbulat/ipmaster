using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using IPMaster.Core.Tools;

namespace IPMaster.Infrastructure.Tools;

/// <summary>The result of serving one request: which status was produced (for the counters).</summary>
public enum HttpFileServeOutcome
{
    Served,
    NotFound,
    Forbidden,
    MethodNotAllowed,
    PayloadTooLarge,
}

public sealed record HttpFileServerStats(long Requests, long Served, long NotFound, long Forbidden, long MethodNotAllowed, long PayloadTooLarge, int Connections);

/// <summary>One request the file server handled: when, from where, for what target, and the outcome (for the server-output log).</summary>
public sealed record HttpFileServeRecord(DateTime AtUtc, string Client, string Target, HttpFileServeOutcome Outcome);

/// <summary>
/// The HTTP file server listener: a TCP listener that accepts clients, reads each GET/HEAD request line, resolves the target to a
/// file inside the root (directory-traversal protected) and answers with the file bytes (or a directory listing). Stopping closes
/// every socket so the port is released immediately. Only GET and HEAD are answered; other methods are a 405.
/// </summary>
public sealed class HttpFileServerReceiver : IAsyncDisposable
{
    private readonly HttpFileServerOptions _o;
    private readonly CancellationTokenSource _cts = new();
    private readonly List<Task> _loops = [];
    private readonly Dictionary<TcpClient, Task?> _clients = [];
    private readonly Lock _gate = new();
    private readonly System.Threading.Channels.Channel<HttpFileServeRecord> _log;
    private TcpListener? _tcp;
    private long _requests;
    private long _served;
    private long _notFound;
    private long _forbidden;
    private long _methodNotAllowed;
    private long _payloadTooLarge;

    private HttpFileServerReceiver(HttpFileServerOptions o)
    {
        _o = o;
        _log = System.Threading.Channels.Channel.CreateBounded<HttpFileServeRecord>(new System.Threading.Channels.BoundedChannelOptions(4096) { SingleReader = true, FullMode = System.Threading.Channels.BoundedChannelFullMode.DropOldest });
    }

    /// <summary>The server-output log: one record per handled request, bounded (oldest dropped when the consumer falls behind).</summary>
    public System.Threading.Channels.ChannelReader<HttpFileServeRecord> Log => _log.Reader;

    public int Port => (_tcp?.LocalEndpoint as IPEndPoint)?.Port ?? 0;

    public HttpFileServerStats Stats
    {
        get
        {
            int connections;
            lock (_gate) connections = _clients.Count;
            return new HttpFileServerStats(Interlocked.Read(ref _requests), Interlocked.Read(ref _served), Interlocked.Read(ref _notFound), Interlocked.Read(ref _forbidden), Interlocked.Read(ref _methodNotAllowed), Interlocked.Read(ref _payloadTooLarge), connections);
        }
    }

    /// <summary>Binds the listener; throws <see cref="SocketException"/> (e.g. AddressAlreadyInUse, AccessDenied) with nothing left bound.</summary>
    public static HttpFileServerReceiver Start(HttpFileServerOptions o)
    {
        ArgumentNullException.ThrowIfNull(o);
        var r = new HttpFileServerReceiver(o);
        try
        {
            var addr = o.LoopbackOnly ? IPAddress.Loopback : IPAddress.Any;
            r._tcp = new TcpListener(addr, o.Port) { ExclusiveAddressUse = OperatingSystem.IsWindows() };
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

    /// <summary>The outcome of serving one request: the status, the header bytes, an inline body (listings/errors), and a file to stream.</summary>
    public sealed record ServeResult(HttpFileServeOutcome Outcome, byte[] HeaderBytes, byte[] InlineBody, string? FileToStream);

    /// <summary>
    /// Serve one request: resolve the target to a file inside the root and produce the response headers. A file is streamed
    /// (not read into memory) so multi-GB files are served without a large allocation. A pure function (no counters), so it is
    /// testable; the caller updates the stats from the returned <see cref="HttpFileServeOutcome"/>.
    /// </summary>
    public static ServeResult Serve(HttpFileServerOptions o, string root, HttpRequestReceived req)
    {
        var head = string.Equals(req.Method, "HEAD", StringComparison.OrdinalIgnoreCase);
        if (!string.Equals(req.Method, "GET", StringComparison.OrdinalIgnoreCase) && !head)
            return ErrorResult(req, 405, allow: "GET, HEAD");

        var resolved = HttpFileServer.Resolve(root, req.Target);
        if (resolved is null) return ErrorResult(req, 403);

        var (full, isDirectory) = resolved.Value;
        if (isDirectory)
        {
            var index = Path.Combine(full, "index.html");
            if (File.Exists(index)) full = index;
            else if (!o.AllowDirectoryListing) return ErrorResult(req, 403);
            else return ListingResult(full, req, head);
        }

        if (!File.Exists(full)) return ErrorResult(req, 404);
        var info = new FileInfo(full);
        if (info.Length > o.MaxFileBytes) return ErrorResult(req, 413);

        var headers = new (string, string)[]
        {
            ("Content-Type", HttpFileServer.ContentType(full)),
            ("Content-Length", info.Length.ToString(CultureInfo.InvariantCulture)),
            ("Server", HttpFileServer.ServerToken),
            ("Date", DateTime.UtcNow.ToString("R", CultureInfo.InvariantCulture)),
        };
        var headerBytes = HttpFileServer.BuildHeaders(new HttpFileResponse(200, "OK", headers, []));
        // A GET streams the file; a HEAD sends the headers (with Content-Length) and no body.
        return new ServeResult(HttpFileServeOutcome.Served, headerBytes, [], head ? null : full);
    }

    private static ServeResult ListingResult(string dir, HttpRequestReceived req, bool head)
    {
        var entries = new List<(string Name, bool IsDirectory, long Size, DateTime ModifiedUtc)>();
        foreach (var d in Directory.GetDirectories(dir))
        {
            var n = new DirectoryInfo(d);
            entries.Add((n.Name, true, 0, n.LastWriteTimeUtc));
        }

        foreach (var f in Directory.GetFiles(dir))
        {
            var n = new FileInfo(f);
            entries.Add((n.Name, false, n.Length, n.LastWriteTimeUtc));
        }

        entries.Sort((a, b) => a.IsDirectory == b.IsDirectory ? string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase) : a.IsDirectory ? -1 : 1);
        var display = "/" + dir.TrimEnd(Path.DirectorySeparatorChar).Replace(Path.DirectorySeparatorChar, '/').Replace('\\', '/');
        var html = HttpFileServer.DirectoryListing(display, entries);
        var body = head ? [] : Encoding.UTF8.GetBytes(html);
        var headers = new (string, string)[]
        {
            ("Content-Type", "text/html; charset=utf-8"),
            ("Content-Length", body.Length.ToString(CultureInfo.InvariantCulture)),
            ("Server", HttpFileServer.ServerToken),
            ("Date", DateTime.UtcNow.ToString("R", CultureInfo.InvariantCulture)),
        };
        var headerBytes = HttpFileServer.BuildHeaders(new HttpFileResponse(200, "OK", headers, []));
        return new ServeResult(HttpFileServeOutcome.Served, headerBytes, body, null);
    }

    private static ServeResult ErrorResult(HttpRequestReceived req, int status, string? allow = null)
    {
        var (s, reason) = HttpFileServer.ReasonByStatus.FirstOrDefault(r => r.Status == status) is { } r && r.Status == status ? (r.Status, r.Item2) : (500, "Internal Server Error");
        var headers = new List<(string, string)>
        {
            ("Content-Type", "text/plain; charset=utf-8"),
            ("Server", HttpFileServer.ServerToken),
            ("Date", DateTime.UtcNow.ToString("R", CultureInfo.InvariantCulture)),
        };
        if (allow is not null) headers.Add(("Allow", allow));
        var head = string.Equals(req.Method, "HEAD", StringComparison.OrdinalIgnoreCase);
        var body = head ? [] : Encoding.ASCII.GetBytes($"{status} {reason}\r\n");
        headers.Add(("Content-Length", body.Length.ToString(CultureInfo.InvariantCulture)));
        var headerBytes = HttpFileServer.BuildHeaders(new HttpFileResponse(s, reason, headers, []));
        return new ServeResult(
            status switch
            {
                404 => HttpFileServeOutcome.NotFound,
                405 => HttpFileServeOutcome.MethodNotAllowed,
                413 => HttpFileServeOutcome.PayloadTooLarge,
                _ => HttpFileServeOutcome.Forbidden,
            },
            headerBytes, body, null);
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
            var task = Task.Run(() => ConnectionAsync(client));
            lock (_gate)
            {
                if (_clients.ContainsKey(client)) _clients[client] = task;
            }
        }
    }

    private async Task ConnectionAsync(TcpClient client)
    {
        var decoder = new HttpRequestDecoder();
        var buffer = new byte[16 * 1024];
        try
        {
            var stream = client.GetStream();
            while (!_cts.IsCancellationRequested)
            {
                using var idle = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                idle.CancelAfter(TimeSpan.FromMinutes(2));
                var n = await stream.ReadAsync(buffer, idle.Token).ConfigureAwait(false);
                if (n == 0) break;
                foreach (var frame in decoder.Push(buffer.AsSpan(0, n)))
                {
                    var req = HttpRequestParser.Parse(frame, DateTime.UtcNow, ClientString(client));
                    var result = Serve(_o, _o.RootDirectory, req);
                    switch (result.Outcome)
                    {
                        case HttpFileServeOutcome.Served: Interlocked.Increment(ref _served); break;
                        case HttpFileServeOutcome.NotFound: Interlocked.Increment(ref _notFound); break;
                        case HttpFileServeOutcome.Forbidden: Interlocked.Increment(ref _forbidden); break;
                        case HttpFileServeOutcome.MethodNotAllowed: Interlocked.Increment(ref _methodNotAllowed); break;
                        case HttpFileServeOutcome.PayloadTooLarge: Interlocked.Increment(ref _payloadTooLarge); break;
                    }

                    Interlocked.Increment(ref _requests);
                    _log.Writer.TryWrite(new HttpFileServeRecord(DateTime.UtcNow, ClientString(client), req.Target, result.Outcome));
                    await stream.WriteAsync(result.HeaderBytes, _cts.Token).ConfigureAwait(false);
                    if (result.InlineBody.Length > 0) await stream.WriteAsync(result.InlineBody, _cts.Token).ConfigureAwait(false);
                    else if (result.FileToStream is { } file)
                    {
                        // Stream the file to the client in chunks; never load the whole file into memory.
                        using var fs = File.OpenRead(file);
                        await fs.CopyToAsync(stream, _cts.Token).ConfigureAwait(false);
                    }
                }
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

    private static string ClientString(TcpClient client)
    {
        var a = (client.Client?.RemoteEndPoint as IPEndPoint)?.Address;
        return a is null ? "?" : (a.IsIPv4MappedToIPv6 ? a.MapToIPv4().ToString() : a.ToString());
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
        _cts.Dispose();
    }
}