using System.Net;
using System.Net.Sockets;
using System.Text;
using IPMaster.Core.Tools;
using IPMaster.Infrastructure.Tools;

namespace IPMaster.Tests;

public class NetToolsHttpServerParserTests
{
    private static readonly DateTime Received = new(2026, 11, 29, 9, 0, 0, DateTimeKind.Utc);

    private static HttpRequestReceived P(string raw) => HttpRequestParser.Parse(Encoding.UTF8.GetBytes(raw), Received, "192.0.2.10");

    [Fact]
    public void Get_with_headers_and_no_body()
    {
        var r = P("GET /api?q=1 HTTP/1.1\r\nHost: example.com\r\nAccept: */*\r\nX-Trace: abc\r\n\r\n");
        Assert.Equal(("GET", "/api?q=1", "HTTP/1.1"), (r.Method, r.Target, r.Version));
        Assert.Equal("example.com", r.Header("Host"));
        Assert.Equal("abc", r.Header("X-Trace"));
        Assert.False(r.HasBody);
        Assert.Equal(0, r.Size);
        Assert.Equal(3, r.Headers.Count);
    }

    [Fact]
    public void Post_with_content_length_body_kept_as_bytes()
    {
        var r = P("POST /f HTTP/1.1\r\nHost: x\r\nContent-Type: application/json\r\nContent-Length: 11\r\n\r\n{\"a\":1,\"b\"}");
        Assert.Equal(("POST", "/f"), (r.Method, r.Target));
        Assert.True(r.HasBody);
        Assert.Equal(11, r.Size);
        Assert.Equal("{\"a\":1,\"b\"}", r.BodyText);
        Assert.Equal("application/json", r.ContentType);
        Assert.Equal("11", r.ContentLength);
    }

    [Fact]
    public void Lf_line_endings_and_bom_are_handled()
    {
        var r = HttpRequestParser.Parse(Encoding.UTF8.GetBytes("﻿GET / HTTP/1.0\nHost: y\n\n"), Received, "c");
        Assert.Equal(("GET", "/", "HTTP/1.0"), (r.Method, r.Target, r.Version));
        Assert.Equal("y", r.Header("Host"));
        Assert.False(r.HasBody);
    }

    [Fact]
    public void Missing_request_line_fields_become_question_marks()
    {
        var r2 = P("POST HTTP/1.1\r\n\r\n");   // two fields: the second fills the target, version is missing
        Assert.Equal(("POST", "HTTP/1.1", "?"), (r2.Method, r2.Target, r2.Version));
        var r3 = P("POST /x\r\n\r\n");          // method + target, no version
        Assert.Equal(("POST", "/x", "?"), (r3.Method, r3.Target, r3.Version));
        var r4 = P("POST\r\n\r\n");             // only the method
        Assert.Equal(("POST", "?", "?"), (r4.Method, r4.Target, r4.Version));
    }

    [Fact]
    public void Header_lookup_is_case_insensitive_and_first_wins()
    {
        var r = P("GET / HTTP/1.1\r\nhost: a\r\nHOST: b\r\n\r\n");
        Assert.Equal("a", r.Header("Host"));
    }
}

public class NetToolsHttpServerFramingTests
{
    private static List<string> Feed(HttpRequestDecoder d, params string[] chunks) =>
        chunks.SelectMany(c => d.Push(Encoding.UTF8.GetBytes(c))).Select(s => Encoding.UTF8.GetString(s)).ToList();

    [Fact]
    public void Keep_alive_streams_several_requests_across_chunk_boundaries()
    {
        var d = new HttpRequestDecoder();
        Assert.Equal(
            ["GET /a HTTP/1.1\r\nHost: x\r\n\r\n", "POST /b HTTP/1.1\r\nHost: x\r\nContent-Length: 3\r\n\r\nhi!", "GET /c HTTP/1.1\r\nHost: x\r\n\r\n"],
            Feed(d, "GET /a HTTP/1.1\r\nHost: x\r\n\r\nPOS", "T /b HTTP/1.1\r\nHost: x\r\nContent-Length: 3\r\n\r\nhi", "!GET /c HTTP/1.1\r\nHost: x\r\n\r\n"));
        Assert.Equal(0, d.Pending);
    }

    [Fact]
    public void Content_length_body_is_read_exactly_and_not_confused_with_the_next_request()
    {
        var d = new HttpRequestDecoder();
        var frames = Feed(d, "POST / HTTP/1.1\r\nHost: x\r\nContent-Length: 2\r\n\r\nhiGET /n HTTP/1.1\r\nHost: x\r\n\r\n");
        Assert.Equal(2, frames.Count);
        Assert.EndsWith("hi", frames[0], StringComparison.Ordinal);
        Assert.Equal("GET /n HTTP/1.1\r\nHost: x\r\n\r\n", frames[1]);
    }

    [Fact]
    public void Oversized_bodies_and_headers_are_skipped_and_counted()
    {
        var d = new HttpRequestDecoder(maxBodyBytes: 5);
        var input = "POST / HTTP/1.1\r\nHost: x\r\nContent-Length: 99\r\n\r\n" + new string('0', 99) + "GET /ok HTTP/1.1\r\nHost: x\r\n\r\n";
        Assert.Equal(["GET /ok HTTP/1.1\r\nHost: x\r\n\r\n"], Feed(d, input));
        Assert.Equal(1, d.Oversized);
        Assert.True(d.Pending <= 64 * 1024);

        var h = new HttpRequestDecoder();
        var longHeader = "A:" + new string('x', 70 * 1024);
        h.Push(Encoding.UTF8.GetBytes("GET / HTTP/1.1\r\n" + longHeader + "\r\n\r\n"));
        Assert.Equal(1, h.Oversized); // headers over 64 KB
    }
}

public class NetToolsHttpServerReceiverTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static HttpServerListenOptions Loopback(int capacity = 1000) => new() { Address = IPAddress.Loopback, Port = 0, QueueCapacity = capacity };

    private static async Task<List<HttpRequestReceived>> Take(HttpServerReceiver r, int count)
    {
        var list = new List<HttpRequestReceived>();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        cts.CancelAfter(TimeSpan.FromSeconds(5));
        while (list.Count < count) list.Add(await r.Requests.ReadAsync(cts.Token));
        return list;
    }

    private static async Task SendAsync(HttpServerReceiver r, string request)
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, r.Port, Ct);
        var s = tcp.GetStream();
        await s.WriteAsync(Encoding.UTF8.GetBytes(request), Ct);
    }

    [Fact]
    public async Task Get_and_post_arrive_parsed_with_client_and_body()
    {
        await using var r = HttpServerReceiver.Start(Loopback());
        await SendAsync(r, "GET /one HTTP/1.1\r\nHost: a\r\n\r\n");
        await SendAsync(r, "POST /two HTTP/1.1\r\nHost: a\r\nContent-Length: 4\r\n\r\nbody");
        var got = await Take(r, 2);
        Assert.Contains(got, q => q is { Method: "GET", Target: "/one", Client: "127.0.0.1", Version: "HTTP/1.1" });
        Assert.Contains(got, q => q is { Method: "POST", Target: "/two", HasBody: true } && q.BodyText == "body");
        Assert.Equal(2, r.Stats.Received);
    }

    [Fact]
    public async Task Full_queue_drops_and_counts_instead_of_growing()
    {
        await using var r = HttpServerReceiver.Start(Loopback(capacity: 5));
        for (var i = 0; i < 20; i++) await SendAsync(r, $"GET /{i} HTTP/1.1\r\nHost: a\r\n\r\n");
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (r.Stats.Received < 20 && DateTime.UtcNow < deadline) await Task.Delay(20, Ct);
        Assert.Equal(20, r.Stats.Received);
        Assert.Equal(15, r.Stats.Dropped);
        Assert.Equal(5, r.Requests.Count);
    }

    [Fact]
    public async Task Stop_releases_the_port_immediately()
    {
        var r = HttpServerReceiver.Start(Loopback());
        var p = r.Port;
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, p, Ct); // an open connection must not keep the port
        await r.DisposeAsync();
        await using var again = HttpServerReceiver.Start(new HttpServerListenOptions { Address = IPAddress.Loopback, Port = p });
        Assert.Equal(p, again.Port);
    }

    [Fact]
    public async Task Port_in_use_fails_with_nothing_left_bound()
    {
        var blocker = new TcpListener(IPAddress.Loopback, 0);
        blocker.Start();
        var port = ((IPEndPoint)blocker.LocalEndpoint).Port;
        var ex = Assert.Throws<SocketException>(() => HttpServerReceiver.Start(new HttpServerListenOptions { Address = IPAddress.Loopback, Port = port }));
        Assert.Equal(SocketError.AddressAlreadyInUse, ex.SocketErrorCode);
        blocker.Stop();
        await using var ok = HttpServerReceiver.Start(new HttpServerListenOptions { Address = IPAddress.Loopback, Port = port }); // not left bound
        Assert.Equal(port, ok.Port);
    }

    [Fact]
    public async Task Connections_beyond_the_limit_are_rejected()
    {
        await using var r = HttpServerReceiver.Start(Loopback() with { MaxConnections = 2 });
        var clients = new List<TcpClient>();
        try
        {
            for (var i = 0; i < 4; i++)
            {
                var c = new TcpClient();
                await c.ConnectAsync(IPAddress.Loopback, r.Port, Ct);
                clients.Add(c);
            }

            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (r.Stats.RejectedConnections < 2 && DateTime.UtcNow < deadline) await Task.Delay(20, Ct);
            Assert.Equal(2, r.Stats.RejectedConnections);
            Assert.Equal(2, r.Stats.Connections);
        }
        finally
        {
            clients.ForEach(c => c.Dispose());
        }
    }
}