using System.Globalization;
using System.Text;
using System.Web;

namespace IPMaster.Core.Tools;

/// <summary>
/// One HTTP request received by the HTTP server tool: the request line (method, target, version), the headers in order and
/// the Content-Length body. The body is kept as bytes; <see cref="BodyText"/> is a UTF-8 view (lossy for binary payloads).
/// </summary>
public sealed record HttpRequestReceived(
    DateTime ReceivedUtc,
    string Client,
    string Method,
    string Target,
    string Version,
    IReadOnlyList<(string Name, string Value)> Headers,
    byte[] Body)
{
    public int Size => Body.Length;

    public bool HasBody => Body.Length > 0;

    public string BodyText => Encoding.UTF8.GetString(Body);

    public string? ContentType => Header("Content-Type");

    public string? ContentLength => Header("Content-Length");

    /// <summary>The value of the first header with this name (case-insensitive), or null.</summary>
    public string? Header(string name)
    {
        foreach (var (n, v) in Headers)
            if (string.Equals(n, name, StringComparison.OrdinalIgnoreCase)) return v;
        return null;
    }
}

/// <summary>Interprets the raw bytes of one HTTP request (request line + headers + body) as an <see cref="HttpRequestReceived"/>.</summary>
public static class HttpRequestParser
{
    public static HttpRequestReceived Parse(ReadOnlySpan<byte> raw, DateTime receivedUtc, string client)
    {
        var text = raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF ? raw[3..] : raw;
        var headEnd = EndOfHeaders(text);
        var head = Encoding.UTF8.GetString(text[..headEnd]);
        var body = text[headEnd..].ToArray();
        var lines = head.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0) return new HttpRequestReceived(receivedUtc, client, "?", "?", "?", [], body);
        var requestLine = lines[0].Split(' ', 3);
        var method = requestLine.Length > 0 ? requestLine[0] : "?";
        var target = requestLine.Length > 1 ? requestLine[1] : "?";
        var version = requestLine.Length > 2 ? requestLine[2] : "?";
        var headers = new List<(string, string)>(lines.Length - 1);
        for (var i = 1; i < lines.Length; i++)
        {
            var idx = lines[i].IndexOf(':');
            if (idx <= 0) continue;
            headers.Add((lines[i][..idx].Trim(), lines[i][(idx + 1)..].Trim()));
        }

        return new HttpRequestReceived(receivedUtc, client, method, target, version, headers, body);
    }

    /// <summary>The offset just past the first end-of-headers marker (blank line), or the end when the request is headers only.</summary>
    private static int EndOfHeaders(ReadOnlySpan<byte> text)
    {
        var c = text.IndexOf("\r\n\r\n"u8);
        if (c >= 0) return c + 4;
        var l = text.IndexOf("\n\n"u8);
        return l >= 0 ? l + 2 : text.Length;
    }
}

/// <summary>
/// Splits a TCP byte stream into whole HTTP requests: a request is its request line and headers (up to the first blank line)
/// plus its Content-Length body. Keep-alive streams several requests. A request whose body exceeds the bound, or whose headers
/// exceed 64 KB, is skipped and counted. Chunked bodies are not parsed (the request is then treated as headers only).
/// </summary>
public sealed class HttpRequestDecoder(int maxBodyBytes = 1024 * 1024)
{
    private enum State
    {
        Start,
        Head,
        Body,
        SkipBody,
    }

    private readonly List<byte> _head = [];
    private readonly List<byte> _body = [];
    private State _state;
    private int _bodyNeeded;
    private int _skipNeeded;

    public int MaxBodyBytes { get; } = maxBodyBytes;

    /// <summary>Requests skipped because their body exceeded <see cref="MaxBodyBytes"/> (or their headers 64 KB).</summary>
    public int Oversized { get; private set; }

    /// <summary>Bytes held for an incomplete request (bounded by the head and body limits).</summary>
    public int Pending => _head.Count + _body.Count;

    public List<byte[]> Push(ReadOnlySpan<byte> data)
    {
        var frames = new List<byte[]>();
        foreach (var b in data)
        {
            switch (_state)
            {
                case State.Start:
                    _head.Add(b);
                    _state = State.Head;
                    break;
                case State.Head:
                    _head.Add(b);
                    if (_head.Count > 64 * 1024)
                    {
                        Oversized++;
                        _head.Clear();
                        _state = State.Start;
                        break;
                    }

                    if (!EndOfHeaders(_head)) break;
                    var len = ContentLengthOf(_head);
                    if (len > 0 && len <= MaxBodyBytes)
                    {
                        _state = State.Body;
                        _bodyNeeded = len;
                    }
                    else if (len > MaxBodyBytes)
                    {
                        Oversized++;
                        _head.Clear();
                        _state = State.SkipBody;
                        _skipNeeded = len;
                    }
                    else Emit(frames); // absent or zero Content-Length: no body
                    break;
                case State.Body:
                    _body.Add(b);
                    if (_body.Count == _bodyNeeded) Emit(frames);
                    break;
                case State.SkipBody:
                    if (--_skipNeeded == 0) _state = State.Start;
                    break;
            }
        }

        return frames;
    }

    private void Emit(List<byte[]> frames)
    {
        var raw = new byte[_head.Count + _body.Count];
        _head.CopyTo(raw, 0);
        _body.CopyTo(raw, _head.Count);
        frames.Add(raw);
        _head.Clear();
        _body.Clear();
        _state = State.Start;
    }

    private static bool EndOfHeaders(List<byte> head)
    {
        var n = head.Count;
        if (n >= 4 && head[n - 4] == '\r' && head[n - 3] == '\n' && head[n - 2] == '\r' && head[n - 1] == '\n') return true;
        return n >= 2 && head[n - 2] == '\n' && head[n - 1] == '\n';
    }

    private static int ContentLengthOf(List<byte> head)
    {
        var s = Encoding.UTF8.GetString(head.ToArray());
        var i = s.IndexOf("Content-Length:", StringComparison.OrdinalIgnoreCase);
        if (i < 0) return -1;
        var start = i + "Content-Length:".Length;
        var end = s.IndexOfAny(['\r', '\n'], start);
        if (end < 0) end = s.Length;
        var value = s[start..end].Trim();
        return int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : -1;
    }
}

/// <summary>
/// One response produced by the HTTP file server: the status line, the response headers (in order) and the body bytes.
/// </summary>
public sealed record HttpFileResponse(int Status, string Reason, IReadOnlyList<(string Name, string Value)> Headers, byte[] Body);

/// <summary>The options of the HTTP file server (what MobaXterm's HTTP server does: serve a directory over HTTP).</summary>
public sealed record HttpFileServerOptions
{
    public string RootDirectory { get; init; } = "";

    public int Port { get; init; } = 8080;

    /// <summary>GET on a directory renders an index.html if present, otherwise a directory listing.</summary>
    public bool AllowDirectoryListing { get; init; } = true;

    /// <summary>Serve only over the loopback address (127.0.0.1) so other computers cannot reach it.</summary>
    public bool LoopbackOnly { get; init; }

    /// <summary>The server stops itself after this many idle minutes; 0 = run until stopped.</summary>
    public int AutoStopAfterMinutes { get; init; }

    /// <summary>The largest file served; larger requests get a 413 and are counted. Streaming means this is a safety bound, not a memory limit.</summary>
    public long MaxFileBytes { get; init; } = 1L * 1024 * 1024 * 1024 * 1024; // 1 TB
}

/// <summary>
/// The HTTP file server (D-124): serves <see cref="HttpFileServerOptions.RootDirectory"/> over HTTP, exactly like MobaXterm's
/// built-in HTTP server. A GET is resolved to a file (with directory-traversal protection) or a directory (index.html, then a
/// generated listing when allowed). Only GET and HEAD are answered; everything else is a 405. Paths are URL-decoded; a request
/// that escapes the root is a 403. The response carries Content-Length and the correct Content-Type.
/// </summary>
public static class HttpFileServer
{
    public static readonly string ServerToken = "IPMaster/0.9";

    public static readonly (int Status, string Reason)[] ReasonByStatus =
    [
        (200, "OK"), (206, "Partial Content"), (301, "Moved Permanently"), (302, "Found"), (304, "Not Modified"),
        (400, "Bad Request"), (403, "Forbidden"), (404, "Not Found"), (405, "Method Not Allowed"),
        (413, "Payload Too Large"), (414, "URI Too Long"), (416, "Range Not Satisfiable"),
        (500, "Internal Server Error"), (501, "Not Implemented"),
    ];

    public static (int Status, string Reason) ReasonFor(int status) => ReasonByStatus.FirstOrDefault(r => r.Status == status) is { } r && r.Status == status ? r : (500, "Internal Server Error");

    /// <summary>Resolve a request target to a file inside the root. Returns the path and whether it is a directory; null escapes the root.</summary>
    public static (string Path, bool IsDirectory)? Resolve(string root, string target)
    {
        if (target.Length == 0 || target[0] != '/') return null;
        var raw = target.Split('?', 2)[0].Split('#', 2)[0];
        var path = HttpUtility.UrlDecode(raw, Encoding.UTF8);
        if (path.Contains('\0')) return null;
        // normalize: collapse ./ and ../ segments, keeping absolute form
        var segments = new List<string>();
        foreach (var part in path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            switch (part)
            {
                case ".": break;
                case "..":
                    if (segments.Count == 0) return null; // climbed above the root
                    segments.RemoveAt(segments.Count - 1);
                    break;
                default: segments.Add(part); break;
            }
        }

        var joined = "/" + string.Join('/', segments);
        var full = Path.GetFullPath(Path.Combine(root, joined.TrimStart('/')));
        var rootFull = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar);
        if (full != rootFull && !full.StartsWith(rootFull + Path.DirectorySeparatorChar, StringComparison.Ordinal)) return null;
        return (full, Directory.Exists(full));
    }

    /// <summary>The Content-Type for a file extension (a small fixed table; unknown extensions are application/octet-stream).</summary>
    public static string ContentType(string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        return ext switch
        {
            ".html" or ".htm" => "text/html; charset=utf-8",
            ".css" => "text/css; charset=utf-8",
            ".js" or ".mjs" => "text/javascript; charset=utf-8",
            ".json" => "application/json; charset=utf-8",
            ".xml" => "application/xml; charset=utf-8",
            ".txt" or ".log" or ".md" or ".csv" => "text/plain; charset=utf-8",
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".gif" => "image/gif",
            ".svg" => "image/svg+xml",
            ".ico" => "image/x-icon",
            ".pdf" => "application/pdf",
            ".zip" => "application/zip",
            ".gz" => "application/gzip",
            ".tar" => "application/x-tar",
            ".mp3" => "audio/mpeg",
            ".mp4" => "video/mp4",
            ".woff" => "font/woff",
            ".woff2" => "font/woff2",
            _ => "application/octet-stream",
        };
    }

    /// <summary>Render a directory listing (HTML) for the generated index page.</summary>
    public static string DirectoryListing(string displayPath, IEnumerable<(string Name, bool IsDirectory, long Size, DateTime ModifiedUtc)> entries)
    {
        var sb = new StringBuilder();
        sb.Append("<!DOCTYPE html><html><head><meta charset=\"utf-8\"><title>Index of ");
        sb.Append(Escape(displayPath));
        sb.Append("</title></head><body><h1>Index of ");
        sb.Append(Escape(displayPath));
        sb.AppendLine("</h1><table border=\"0\"><tr><th>Name</th><th>Size</th><th>Modified</th></tr>");
        foreach (var e in entries)
        {
            sb.Append("<tr><td><a href=\"");
            sb.Append(Escape(e.Name + (e.IsDirectory ? "/" : "")));
            sb.Append("\">");
            sb.Append(Escape(e.Name + (e.IsDirectory ? "/" : "")));
            sb.Append("</a></td><td>");
            sb.Append(e.IsDirectory ? "-" : e.Size.ToString("N0", CultureInfo.InvariantCulture));
            sb.Append("</td><td>");
            sb.Append(e.ModifiedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture));
            sb.AppendLine("</td></tr>");
        }

        sb.Append("</table><hr><p>");
        sb.Append(ServerToken);
        sb.AppendLine("</p></body></html>");
        return sb.ToString();
    }

    private static string Escape(string s) => s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");

    /// <summary>Build the HTTP header bytes (status line + headers + CRLF + blank line) for a response, without the body.</summary>
    public static byte[] BuildHeaders(HttpFileResponse r)
    {
        // Explicit CRLF line endings: AppendLine would add Environment.NewLine, which is "\r\n" on Windows and would
        // double the carriage return ("\r\r\n"), malforming every response on that platform.
        var head = new StringBuilder();
        head.Append("HTTP/1.1 ");
        head.Append(r.Status.ToString(CultureInfo.InvariantCulture));
        head.Append(' ');
        head.Append(r.Reason);
        head.Append("\r\n");
        foreach (var (n, v) in r.Headers)
        {
            head.Append(n);
            head.Append(": ");
            head.Append(v);
            head.Append("\r\n");
        }

        head.Append("\r\n");
        return Encoding.ASCII.GetBytes(head.ToString());
    }

    /// <summary>Build the full HTTP response bytes (headers + body) for a served listing or error.</summary>
    public static byte[] BuildResponse(HttpFileResponse r)
    {
        var headBytes = BuildHeaders(r);
        var full = new byte[headBytes.Length + r.Body.Length];
        Buffer.BlockCopy(headBytes, 0, full, 0, headBytes.Length);
        Buffer.BlockCopy(r.Body, 0, full, headBytes.Length, r.Body.Length);
        return full;
    }
}