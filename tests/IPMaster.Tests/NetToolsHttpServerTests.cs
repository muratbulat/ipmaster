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

/// <summary>The HTTP file server core (D-124): path resolution with traversal protection, content types, directory listings.</summary>
public class NetToolsHttpFileServerTests
{
    [Fact]
    public void Resolve_maps_targets_inside_the_root()
    {
        var root = Path.GetTempPath();
        var r = HttpFileServer.Resolve(root, "/a/b.txt");
        Assert.NotNull(r);
        Assert.False(r!.Value.IsDirectory);
        Assert.EndsWith(Path.Combine("a", "b.txt"), r.Value.Path);
    }

    [Fact]
    public void Resolve_refuses_paths_that_climb_above_the_root()
    {
        var root = Path.Combine(Path.GetTempPath(), "ipmaster-http-test-root");
        Directory.CreateDirectory(root);
        try
        {
            Assert.Null(HttpFileServer.Resolve(root, "/../../etc/passwd"));
            Assert.Null(HttpFileServer.Resolve(root, "/a/../../../etc/passwd"));
            Assert.Null(HttpFileServer.Resolve(root, ""));
            Assert.Null(HttpFileServer.Resolve(root, "no-leading-slash"));
            // a normal subdirectory is fine
            Assert.NotNull(HttpFileServer.Resolve(root, "/"));
            Assert.True(HttpFileServer.Resolve(root, "/")!.Value.IsDirectory);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void Resolve_collapses_dot_and_dotdot_segments()
    {
        var root = Path.Combine(Path.GetTempPath(), "ipmaster-http-test-root2");
        Directory.CreateDirectory(Path.Combine(root, "a", "b"));
        try
        {
            var r = HttpFileServer.Resolve(root, "/a/b/../c.txt");
            Assert.NotNull(r);
            Assert.EndsWith(Path.Combine("a", "c.txt"), r!.Value.Path);
            // .. that climbs out of the root is refused
            Assert.Null(HttpFileServer.Resolve(root, "/a/../.."));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Theory]
    [InlineData("/x.html", "text/html; charset=utf-8")]
    [InlineData("/x.css", "text/css; charset=utf-8")]
    [InlineData("/x.png", "image/png")]
    [InlineData("/x.json", "application/json; charset=utf-8")]
    [InlineData("/x.zip", "application/zip")]
    [InlineData("/x.unknownext", "application/octet-stream")]
    public void ContentType_maps_known_extensions(string path, string expected) =>
        Assert.Equal(expected, HttpFileServer.ContentType(path));

    [Fact]
    public void Directory_listing_renders_entries_as_html()
    {
        var html = HttpFileServer.DirectoryListing("/docs",
            [("sub/", true, 0, DateTime.UtcNow), ("readme.txt", false, 123, DateTime.UtcNow)]);
        Assert.Contains("Index of /docs", html);
        Assert.Contains("sub/", html);
        Assert.Contains("readme.txt", html);
        Assert.Contains("123", html);
    }
}

/// <summary>Serving one request (the pure Serve function): files, listings, and the 404/403/405 errors.</summary>
public class NetToolsHttpFileServeTests
{
    private static HttpRequestReceived Req(string method, string target) =>
        HttpRequestParser.Parse(Encoding.UTF8.GetBytes($"{method} {target} HTTP/1.1\r\nHost: a\r\n\r\n"), DateTime.UtcNow, "127.0.0.1");

    private static (HttpFileServerOptions O, string Root) Fixture()
    {
        var root = Path.Combine(Path.GetTempPath(), "ipmaster-http-serve-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "hello.txt"), "hello world");
        Directory.CreateDirectory(Path.Combine(root, "sub"));
        File.WriteAllText(Path.Combine(root, "sub", "index.html"), "<h1>sub index</h1>");
        var o = new HttpFileServerOptions { RootDirectory = root, Port = 0, AllowDirectoryListing = true };
        return (o, root);
    }

    private static void Cleanup(string root)
    {
        if (Directory.Exists(root)) Directory.Delete(root, true);
    }

    /// <summary>Serve a request and rebuild the full response bytes (headers + inline body, or headers + the file that would be streamed).</summary>
    private static (byte[] Response, HttpFileServeOutcome Outcome) ServeFull(HttpFileServerOptions o, string root, HttpRequestReceived req)
    {
        var r = HttpFileServerReceiver.Serve(o, root, req);
        var body = r.InlineBody.Length > 0 ? r.InlineBody : r.FileToStream is { } f ? File.ReadAllBytes(f) : [];
        var full = new byte[r.HeaderBytes.Length + body.Length];
        Buffer.BlockCopy(r.HeaderBytes, 0, full, 0, r.HeaderBytes.Length);
        Buffer.BlockCopy(body, 0, full, r.HeaderBytes.Length, body.Length);
        return (full, r.Outcome);
    }

    [Fact]
    public void Get_serves_a_file_with_content_type_and_length()
    {
        var (o, root) = Fixture();
        try
        {
            var (response, outcome) = ServeFull(o, root, Req("GET", "/hello.txt"));
            Assert.Equal(HttpFileServeOutcome.Served, outcome);
            var text = Encoding.ASCII.GetString(response);
            Assert.StartsWith("HTTP/1.1 200 OK", text);
            Assert.Contains("Content-Type: text/plain; charset=utf-8", text);
            Assert.Contains("Content-Length: 11", text);
            Assert.Contains("hello world", text);
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public void Head_serves_headers_without_a_body()
    {
        var (o, root) = Fixture();
        try
        {
            var (response, outcome) = ServeFull(o, root, Req("HEAD", "/hello.txt"));
            Assert.Equal(HttpFileServeOutcome.Served, outcome);
            var text = Encoding.ASCII.GetString(response);
            Assert.StartsWith("HTTP/1.1 200 OK", text);
            Assert.Contains("Content-Length: 11", text);
            // the body is empty for HEAD: nothing after the blank line
            Assert.EndsWith("\r\n\r\n", text);
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public void Get_on_a_directory_serves_index_html_when_present()
    {
        var (o, root) = Fixture();
        try
        {
            var (response, outcome) = ServeFull(o, root, Req("GET", "/sub/"));
            Assert.Equal(HttpFileServeOutcome.Served, outcome);
            var text = Encoding.UTF8.GetString(response);
            Assert.Contains("sub index", text);
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public void Get_on_a_directory_without_index_renders_a_listing()
    {
        var (o, root) = Fixture();
        try
        {
            var (response, outcome) = ServeFull(o, root, Req("GET", "/"));
            Assert.Equal(HttpFileServeOutcome.Served, outcome);
            var text = Encoding.UTF8.GetString(response);
            Assert.Contains("hello.txt", text);
            Assert.Contains("Index of", text);
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public void Listing_disabled_returns_403_for_a_bare_directory()
    {
        var (o, root) = Fixture();
        try
        {
            var noList = o with { AllowDirectoryListing = false };
            var (_, outcome) = ServeFull(noList, root, Req("GET", "/"));
            Assert.Equal(HttpFileServeOutcome.Forbidden, outcome);
            // but index.html is still served when present
            var (_, ok) = ServeFull(noList, root, Req("GET", "/sub/"));
            Assert.Equal(HttpFileServeOutcome.Served, ok);
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public void Missing_file_is_404()
    {
        var (o, root) = Fixture();
        try
        {
            var (response, outcome) = ServeFull(o, root, Req("GET", "/nope.txt"));
            Assert.Equal(HttpFileServeOutcome.NotFound, outcome);
            Assert.StartsWith("HTTP/1.1 404 Not Found", Encoding.ASCII.GetString(response));
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public void Traversal_above_the_root_is_403()
    {
        var (o, root) = Fixture();
        try
        {
            var (response, outcome) = ServeFull(o, root, Req("GET", "/../../etc/passwd"));
            Assert.Equal(HttpFileServeOutcome.Forbidden, outcome);
            Assert.StartsWith("HTTP/1.1 403 Forbidden", Encoding.ASCII.GetString(response));
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public void Non_get_methods_are_405_with_an_allow_header()
    {
        var (o, root) = Fixture();
        try
        {
            var (response, outcome) = ServeFull(o, root, Req("POST", "/hello.txt"));
            Assert.Equal(HttpFileServeOutcome.MethodNotAllowed, outcome);
            var text = Encoding.ASCII.GetString(response);
            Assert.StartsWith("HTTP/1.1 405 Method Not Allowed", text);
            Assert.Contains("Allow: GET, HEAD", text);
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public void File_over_the_cap_is_413_not_a_generic_500()
    {
        var (o, root) = Fixture();
        try
        {
            // cap the server well below the file size to exercise the 413 path
            var capped = o with { MaxFileBytes = 5 };
            var (response, outcome) = ServeFull(capped, root, Req("GET", "/hello.txt"));
            Assert.Equal(HttpFileServeOutcome.PayloadTooLarge, outcome);
            var text = Encoding.ASCII.GetString(response);
            Assert.StartsWith("HTTP/1.1 413 Payload Too Large", text);
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public void File_at_or_under_the_cap_is_served_and_streamed()
    {
        var (o, root) = Fixture();
        try
        {
            // exactly at the cap is allowed (only strictly larger is 413)
            var atCap = o with { MaxFileBytes = 11 };
            var r = HttpFileServerReceiver.Serve(atCap, root, Req("GET", "/hello.txt"));
            Assert.Equal(HttpFileServeOutcome.Served, r.Outcome);
            // a served file is streamed (FileToStream set) rather than read inline
            Assert.NotNull(r.FileToStream);
            Assert.Empty(r.InlineBody);
        }
        finally
        {
            Cleanup(root);
        }
    }
}

/// <summary>The file server listener over loopback: serving, counting, and releasing the port.</summary>
public class NetToolsHttpFileServerReceiverTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<string> GetAsync(int port, string path)
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, port, Ct);
        var s = tcp.GetStream();
        await s.WriteAsync(Encoding.UTF8.GetBytes($"GET {path} HTTP/1.1\r\nHost: a\r\n\r\n"), Ct);
        using var ms = new MemoryStream();
        var buf = new byte[65536];
        long? contentLength = null;
        long headerEnd = -1;
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            var n = await s.ReadAsync(buf, Ct);
            if (n == 0) break;
            ms.Write(buf, 0, n);
            if (headerEnd < 0 && ms.Length > 0 && Encoding.ASCII.GetString(ms.ToArray()).Contains("\r\n\r\n", StringComparison.Ordinal))
            {
                headerEnd = ms.Length;
                // the body (if any) is streamed in a later segment; read until Content-Length is met
                var text = Encoding.ASCII.GetString(ms.ToArray());
                var i = text.IndexOf("Content-Length: ", StringComparison.Ordinal);
                if (i >= 0)
                {
                    var j = i + "Content-Length: ".Length;
                    var k = j;
                    while (k < text.Length && char.IsDigit(text[k])) k++;
                    if (k > j && long.TryParse(text[j..k], out var parsed)) contentLength = parsed;
                }
            }

            if (headerEnd >= 0 && contentLength is { } cl)
            {
                var bodyReceived = ms.Length - headerEnd;
                if (bodyReceived >= cl) break;
            }
        }

        return Encoding.UTF8.GetString(ms.ToArray());
    }

    [Fact]
    public async Task Get_serves_a_file_over_loopback()
    {
        var root = Path.Combine(Path.GetTempPath(), "ipmaster-http-loop-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "hi.txt"), "loopback body");
        try
        {
            await using var r = HttpFileServerReceiver.Start(new HttpFileServerOptions { RootDirectory = root, Port = 0, LoopbackOnly = true });
            var resp = await GetAsync(r.Port, "/hi.txt");
            Assert.StartsWith("HTTP/1.1 200 OK", resp);
            Assert.Contains("loopback body", resp);
            Assert.Equal(1, r.Stats.Served);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task Stop_releases_the_port_immediately()
    {
        var root = Path.Combine(Path.GetTempPath(), "ipmaster-http-loop2-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var r = HttpFileServerReceiver.Start(new HttpFileServerOptions { RootDirectory = root, Port = 0, LoopbackOnly = true });
            var p = r.Port;
            await r.DisposeAsync();
            await using var again = HttpFileServerReceiver.Start(new HttpFileServerOptions { RootDirectory = root, Port = p, LoopbackOnly = true });
            Assert.Equal(p, again.Port);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task Port_in_use_fails_with_nothing_left_bound()
    {
        var root = Path.Combine(Path.GetTempPath(), "ipmaster-http-loop3-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var blocker = new TcpListener(IPAddress.Loopback, 0);
            blocker.Start();
            var port = ((IPEndPoint)blocker.LocalEndpoint).Port;
            var ex = Assert.Throws<SocketException>(() => HttpFileServerReceiver.Start(new HttpFileServerOptions { RootDirectory = root, Port = port, LoopbackOnly = true }));
            Assert.Equal(SocketError.AddressAlreadyInUse, ex.SocketErrorCode);
            blocker.Stop();
            await using var ok = HttpFileServerReceiver.Start(new HttpFileServerOptions { RootDirectory = root, Port = port, LoopbackOnly = true });
            Assert.Equal(port, ok.Port);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }
}