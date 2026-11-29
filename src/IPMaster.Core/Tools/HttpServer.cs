using System.Globalization;
using System.Text;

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