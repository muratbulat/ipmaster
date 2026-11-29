using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace IPMaster.Core.Tools;

/// <summary>One file or directory in an FTP listing (the parsed LIST row).</summary>
public sealed record FtpEntry(string Name, bool IsDirectory, long Size, string Modified)
{
    public string SizeText => IsDirectory ? "-" : Size.ToString("N0", CultureInfo.InvariantCulture);
}

/// <summary>
/// The FTP client (D-126): connects to an FTP server and lists and downloads files, like the file-transfer half of MobaXterm's
/// FTP feature. A minimal FTP implementation: a control connection (USER/PASS/PASV/LIST/RETR) and a passive data connection for the
/// listing and the file. Listings are parsed from the Unix LIST format; a row that does not parse is kept as a bare name. Nothing is
/// sent until the user connects.
/// </summary>
public sealed class FtpClient : IAsyncDisposable
{
    private TcpClient? _control;
    private readonly NetworkCredential _cred;
    private readonly bool _secure;

    public FtpClient(string user, string pass, bool secure)
    {
        _cred = new NetworkCredential(user, pass);
        _secure = secure;
    }

    /// <summary>Connect to the server and log in. Returns the server's greeting and any error.</summary>
    public async Task<(string Greeting, string Error)> ConnectAsync(string host, int port)
    {
        try
        {
            _control = new TcpClient();
            await _control.ConnectAsync(host, port);
            var greeting = await ReadResponseAsync();
            var userResp = await CommandAsync("USER " + _cred.UserName);
            if (!userResp.StartsWith('3'))
            {
                // some servers accept USER without a password (anonymous); continue
            }
            else if (_cred.Password.Length > 0)
            {
                var passResp = await CommandAsync("PASS " + _cred.Password);
                if (!passResp.StartsWith('2')) return (greeting, "login rejected: " + passResp);
            }

            await CommandAsync("TYPE I");
            return (greeting, "");
        }
        catch (Exception ex)
        {
            return ("", ex.Message);
        }
    }

    /// <summary>List a directory (passive mode). Returns the entries and any error.</summary>
    public async Task<(IReadOnlyList<FtpEntry> Entries, string Error)> ListAsync(string path)
    {
        if (_control is null) return ([], "not connected");
        try
        {
            await CommandAsync("CWD " + (path.Length > 0 ? path : "/"));
            var data = await OpenPassiveAsync();
            try
            {
                var resp = await CommandAsync("LIST");
                if (!resp.StartsWith('1') && !resp.StartsWith('2'))
                    return ([], "LIST rejected: " + resp);
                using var reader = new StreamReader(data.GetStream(), Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
                var entries = new List<FtpEntry>();
                string? line;
                while ((line = await reader.ReadLineAsync()) is not null)
                {
                    var e = ParseListLine(line);
                    if (e is not null) entries.Add(e);
                }

                await ReadResponseAsync(); // the final 226 after the transfer
                return (entries, "");
            }
            finally
            {
                data.Dispose();
            }
        }
        catch (Exception ex)
        {
            return ([], ex.Message);
        }
    }

    /// <summary>Download one file (passive mode) to a stream. Returns the bytes read and any error.</summary>
    public async Task<(long Bytes, string Error)> DownloadAsync(string remote, Stream dest)
    {
        if (_control is null) return (0, "not connected");
        var dir = Path.GetDirectoryName(remote) ?? "/";
        var name = Path.GetFileName(remote);
        try
        {
            if (dir != "/" && dir.Length > 0) await CommandAsync("CWD " + dir);
            var data = await OpenPassiveAsync();
            try
            {
                var resp = await CommandAsync("RETR " + name);
                if (!resp.StartsWith('1') && !resp.StartsWith('2'))
                    return (0, "RETR rejected: " + resp);
                long n = 0;
                var buf = new byte[8192];
                var dataStream = data.GetStream();
                int read;
                while ((read = await dataStream.ReadAsync(buf)) > 0)
                {
                    await dest.WriteAsync(buf.AsMemory(0, read));
                    n += read;
                }
                await ReadResponseAsync();
                return (n, "");
            }
            finally
            {
                data.Dispose();
            }
        }
        catch (Exception ex)
        {
            return (0, ex.Message);
        }
    }

    /// <summary>Open a passive data connection: send PASV, parse the host:port, and connect. Returns the connected data client.</summary>
    private async Task<TcpClient> OpenPassiveAsync()
    {
        var resp = await CommandAsync("PASV");
        if (!resp.StartsWith('2')) throw new InvalidOperationException("PASV rejected: " + resp);
        var m = System.Text.RegularExpressions.Regex.Match(resp, @"\((\d{1,3}),(\d{1,3}),(\d{1,3}),(\d{1,3}),(\d{1,2}),(\d{1,2})\)");
        if (!m.Success) throw new InvalidOperationException("cannot parse PASV address: " + resp);
        var host = m.Groups[1].Value + "." + m.Groups[2].Value + "." + m.Groups[3].Value + "." + m.Groups[4].Value;
        var port = int.Parse(m.Groups[5].Value, CultureInfo.InvariantCulture) * 256 + int.Parse(m.Groups[6].Value, CultureInfo.InvariantCulture);
        var data = new TcpClient();
        await data.ConnectAsync(host, port);
        return data;
    }

    /// <summary>Send one control command and read its (possibly multi-line) response.</summary>
    private async Task<string> CommandAsync(string command)
    {
        var s = _control!.GetStream();
        var bytes = Encoding.ASCII.GetBytes(command + "\r\n");
        await s.WriteAsync(bytes);
        await s.FlushAsync();
        return await ReadResponseAsync();
    }

    /// <summary>Read one FTP response (a single line, or a multi-line response whose last line has a space in the 4th column).</summary>
    private async Task<string> ReadResponseAsync()
    {
        var s = _control!.GetStream();
        using var reader = new StreamReader(s, Encoding.ASCII, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
        string? first = await reader.ReadLineAsync();
        if (first is null) throw new InvalidOperationException("the server closed the control connection");
        if (first.Length < 4 || first[3] != '-') return first; // a single-line response
        var start = first[..3];
        var lines = new List<string> { first };
        string? line;
        while ((line = await reader.ReadLineAsync()) is not null)
        {
            lines.Add(line);
            if (line.Length >= 4 && line[..3] == start && line[3] == ' ') break;
        }

        return string.Join("\r\n", lines);
    }

    /// <summary>Parse one Unix-style LIST row into an entry; null when the row is empty. The size and modified fields are best-effort.</summary>
    public static FtpEntry? ParseListLine(string line)
    {
        if (string.IsNullOrWhiteSpace(line)) return null;
        var f = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (f.Length < 9) return new FtpEntry(line.Trim(), line.TrimStart('d').StartsWith('d'), 0, "");
        var isDir = f[0].StartsWith('d');
        var size = long.TryParse(f[4], NumberStyles.None, CultureInfo.InvariantCulture, out var s) ? s : 0;
        var modified = f.Length >= 8 ? f[5] + " " + f[6] + " " + f[7] : "";
        var name = string.Join(' ', f[8..]);
        return new FtpEntry(name, isDir, size, modified);
    }

    public async ValueTask DisposeAsync()
    {
        if (_control is { } c)
        {
            try
            {
                await c.GetStream().WriteAsync(Encoding.ASCII.GetBytes("QUIT\r\n"));
            }
            catch (Exception)
            {
            }

            c.Dispose();
        }
    }
}